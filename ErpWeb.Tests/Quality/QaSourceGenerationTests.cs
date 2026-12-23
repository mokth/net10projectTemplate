using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Quality;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Tests.Infrastructure.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Quality;

[Trait(TestCategories.Name, TestCategories.Quality)]
public class QaSourceGenerationTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly Mock<IInventoryTenantContext> _tenant = new();
    private readonly Mock<IAccessRightService> _access = new();

    public QaSourceGenerationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _factory = new TestDbContextFactory(options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
        var scope = new InventoryTenantScope { CompanyCode = "DEMO", BranchCode = "HQ", UserId = "tester" };
        _tenant.Setup(x => x.TryCompanyScope()).Returns(scope);
        _tenant.Setup(x => x.TryBranchScope()).Returns(scope);
        _tenant.Setup(x => x.TryWriteScope()).Returns(scope);
        _access
            .Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task Incoming_unknown_po_is_rejected()
    {
        var result = await CreateCaseService().SaveDraftAsync(Incoming("MISSING", rel: 0, poLine: 1, qty: 1m));
        Assert.False(result.Succeeded);
        Assert.Equal(QaSourceMessages.PoNotFound, result.ErrorMessage);
    }

    [Fact]
    public async Task Incoming_injected_po_line_is_rejected()
    {
        await SeedPoAsync("PO-1", rel: 1, line: 1, item: "A100", qty: 10m);
        var result = await CreateCaseService().SaveDraftAsync(Incoming("PO-1", rel: 1, poLine: 9, qty: 1m));
        Assert.False(result.Succeeded);
        Assert.Equal(QaSourceMessages.Injected(1), result.ErrorMessage);
    }

    [Fact]
    public async Task Incoming_line_from_another_release_is_rejected()
    {
        await SeedPoAsync("PO-1", rel: 1, line: 1, item: "A100", qty: 10m);
        await SeedPoAsync("PO-1", rel: 2, line: 2, item: "A100", qty: 10m);
        var result = await CreateCaseService().SaveDraftAsync(Incoming("PO-1", rel: 1, poLine: 1, qty: 10m, extraLine: 2));
        Assert.False(result.Succeeded);
        Assert.Equal(QaSourceMessages.Injected(2), result.ErrorMessage);
    }

    [Fact]
    public async Task Incoming_qty_above_po_is_stale()
    {
        await SeedPoAsync("PO-1", rel: 1, line: 1, item: "A100", qty: 10m);
        var result = await CreateCaseService().SaveDraftAsync(Incoming("PO-1", rel: 1, poLine: 1, qty: 11m));
        Assert.False(result.Succeeded);
        Assert.Equal(QaSourceMessages.StaleQty(1), result.ErrorMessage);
    }

    [Fact]
    public async Task Incoming_duplicate_po_lines_are_rejected()
    {
        var result = await CreateCaseService().SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.IncomingPreGrn,
            PoNo = "PO-1",
            PoRelNo = 1,
            Lines =
            [
                new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 1m, PoLineNo = 1 },
                new QaCaseLineSaveCommand { LineNo = 2, ItemCode = "A100", Uom = "EA", Qty = 1m, PoLineNo = 1 }
            ]
        });
        Assert.False(result.Succeeded);
        Assert.Equal(QaSourceMessages.DuplicatePoLine, result.ErrorMessage);
    }

    [Fact]
    public async Task Forged_fg_lot_is_rejected()
    {
        var result = await CreateCaseService().SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.FgStagingLot,
            WorkOrderNo = "WO-FG",
            ProductionBalLotId = 44,
            Lines =
            [
                new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "FG1", Uom = "EA", Qty = 10m, LotNo = "PROD-1" }
            ]
        });
        Assert.False(result.Succeeded);
        Assert.Equal(QaSourceMessages.LotNotFound, result.ErrorMessage);
    }

    [Fact]
    public async Task Mixed_lots_on_a_wip_case_are_rejected()
    {
        var lotId = await SeedLotAsync("PROCESS_WIP", "WIP-1", 100m);
        var result = await CreateCaseService().SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.ProductionWipLot,
            WorkOrderNo = "WO-WIP",
            ProductionBalLotId = lotId,
            Lines =
            [
                new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "WIP1", Uom = "EA", Qty = 10m, LotNo = "WIP-1" },
                new QaCaseLineSaveCommand { LineNo = 2, ItemCode = "WIP1", Uom = "EA", Qty = 10m, LotNo = "WIP-2" }
            ]
        });
        Assert.False(result.Succeeded);
        Assert.Equal(QaSourceMessages.MixedLot, result.ErrorMessage);
    }

    [Fact]
    public async Task Stale_inspection_qty_is_rejected_when_the_lot_is_smaller()
    {
        var lotId = await SeedLotAsync("PROCESS_WIP", "WIP-1", 10m);
        var cases = CreateCaseService();
        var saved = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.ProductionWipLot,
            WorkOrderNo = "WO-WIP",
            ProductionBalLotId = lotId,
            Lines =
            [
                new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "WIP1", Uom = "EA", Qty = 10m, LotNo = "WIP-1" }
            ]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        await ShrinkLotAsync(lotId, 4m);
        var submitted = await cases.SubmitAsync(Review(saved.Case!));
        var started = await cases.StartInspectionAsync(Review(submitted.Case!));
        var inspected = await cases.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = started.Case!.CaseNo,
            RowVersion = started.Case.RowVersion,
            Lines =
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = QaInspectionResults.Pass,
                    InspectedQty = 10m,
                    Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 10m }]
                }
            ]
        });
        Assert.False(inspected.Succeeded);
        Assert.Equal(QaSourceMessages.StaleQty(1), inspected.ErrorMessage);
    }

    [Fact]
    public async Task Forged_daily_production_id_is_rejected()
    {
        var result = await CreateCaseService().SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.ProductionOutputNonGood,
            SourceHeaderId = 99,
            Lines =
            [
                new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "FG1", Uom = "PCS", Qty = 4m }
            ]
        });
        Assert.False(result.Succeeded);
        Assert.Equal(QaSourceMessages.OutputNotFound, result.ErrorMessage);
    }

    [Fact]
    public async Task Incoming_matching_po_stays_record_only()
    {
        await SeedPoAsync("PO-1", rel: 1, line: 1, item: "A100", qty: 10m);
        var cases = CreateCaseService();
        var saved = await cases.SaveDraftAsync(Incoming("PO-1", rel: 1, poLine: 1, qty: 10m));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.NotNull(saved.Case!.DeliveryInstanceId);
        var inquiry = await cases.GetInquiryAsync(new QaInquiryQuery { PoNo = "PO-1" });
        Assert.True(inquiry.Succeeded, inquiry.ErrorMessage);
        Assert.Contains(inquiry.InquiryPage!.Rows, x => x.CaseNo == saved.Case.CaseNo);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await db.QaReceiptGrants.CountAsync());
    }

    [Theory]
    [InlineData(new object[] { 20, true })]
    [InlineData(new object[] { 21, false })]
    public async Task Incoming_supplier_code_is_not_silently_truncated(int length, bool allowed)
    {
        string supplierCode = new string('S', length);
        await SeedPoAsync("PO-1", 1, 1, "A100", 10m);
        await using (AppDbContext db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync((PoOrder x) => x.PoNo == "PO-1")).VendCode = supplierCode;
            await db.SaveChangesAsync();
        }
        QaResult result = await CreateCaseService().SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = "INCOMING_PRE_GRN",
            SupplierCode = supplierCode,
            PoNo = "PO-1",
            PoRelNo = (short)1,
            Lines = [new QaCaseLineSaveCommand
            {
                LineNo = 1,
                ItemCode = "A100",
                Uom = "EA",
                Qty = 1m,
                PoLineNo = (short)1
            }]
        });
        Assert.Equal(allowed, result.Succeeded);
        if (allowed)
        {
            Assert.Equal(supplierCode, result.Case.SupplierCode);
            return;
        }
        Assert.Equal(QaCaseMessages.SupplierCodeTooLong, result.ErrorMessage);
        await using AppDbContext verify = await _factory.CreateDbContextAsync();
        Assert.Empty(await verify.QaCases.ToListAsync());
    }

    [Fact]
    public async Task Incoming_purchase_uom_uses_po_purchase_qty_not_base_qty()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PoOrders.AddRange(
                new PoOrder
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    PoNo = "PO-BOX",
                    PoRelNo = 1,
                    VendCode = "SUP01",
                    VendName = "Supplier 1",
                    Status = "OPEN",
                    Details =
                    [
                        new PoOrderDetail
                        {
                            CompanyCode = "DEMO",
                            BranchCode = "HQ",
                            PoNo = "PO-BOX",
                            PoRelNo = 1,
                            Line = 1,
                            ICode = "A100",
                            PoPurQty = 10m,
                            PoQty = 120m,
                            PackSz = 12m,
                            PurchaseUom = "BOX",
                            StdUom = "PCS"
                        }
                    ]
                },
                new PoOrder
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    PoNo = "PO-DRUM",
                    PoRelNo = 1,
                    VendCode = "SUP01",
                    VendName = "Supplier 1",
                    Status = "OPEN",
                    Details =
                    [
                        new PoOrderDetail
                        {
                            CompanyCode = "DEMO",
                            BranchCode = "HQ",
                            PoNo = "PO-DRUM",
                            PoRelNo = 1,
                            Line = 1,
                            ICode = "CHEM1",
                            PoPurQty = 1m,
                            PoQty = 0.3333m,
                            PackSz = 0.3333m,
                            PurchaseUom = "DRUM",
                            StdUom = "TON"
                        }
                    ]
                });
            await db.SaveChangesAsync();
        }

        var cases = CreateCaseService();
        var boxSearch = await cases.SearchSourcesAsync(new QaSourceQuery
        {
            SourceType = QaSourceTypes.IncomingPreGrn,
            SearchText = "PO-BOX"
        });
        Assert.True(boxSearch.Succeeded, boxSearch.ErrorMessage);
        var boxRow = Assert.Single(boxSearch.SourcePage!.Rows);
        Assert.Equal("BOX", boxRow.Uom);
        Assert.Equal(10m, boxRow.Qty);

        var drumSearch = await cases.SearchSourcesAsync(new QaSourceQuery
        {
            SourceType = QaSourceTypes.IncomingPreGrn,
            SearchText = "PO-DRUM"
        });
        Assert.True(drumSearch.Succeeded, drumSearch.ErrorMessage);
        var drumRow = Assert.Single(drumSearch.SourcePage!.Rows);
        Assert.Equal("DRUM", drumRow.Uom);
        Assert.Equal(1m, drumRow.Qty);

        var overBox = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.IncomingPreGrn,
            SupplierCode = "SUP01",
            PoNo = "PO-BOX",
            PoRelNo = 1,
            Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "BOX", Qty = 11m, PoNo = "PO-BOX", PoRelNo = 1, PoLineNo = 1 }]
        });
        Assert.False(overBox.Succeeded);
        Assert.Equal(QaSourceMessages.StaleQty(1), overBox.ErrorMessage);

        var exactBox = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.IncomingPreGrn,
            SupplierCode = "SUP01",
            PoNo = "PO-BOX",
            PoRelNo = 1,
            Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "BOX", Qty = 10m, PoNo = "PO-BOX", PoRelNo = 1, PoLineNo = 1 }]
        });
        Assert.True(exactBox.Succeeded, exactBox.ErrorMessage);

        var exactPcs = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.IncomingPreGrn,
            SupplierCode = "SUP01",
            PoNo = "PO-BOX",
            PoRelNo = 1,
            Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "PCS", Qty = 120m, PoNo = "PO-BOX", PoRelNo = 1, PoLineNo = 1 }]
        });
        Assert.True(exactPcs.Succeeded, exactPcs.ErrorMessage);

        var exactDrum = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.IncomingPreGrn,
            SupplierCode = "SUP01",
            PoNo = "PO-DRUM",
            PoRelNo = 1,
            Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "CHEM1", Uom = "DRUM", Qty = 1m, PoNo = "PO-DRUM", PoRelNo = 1, PoLineNo = 1 }]
        });
        Assert.True(exactDrum.Succeeded, exactDrum.ErrorMessage);
    }

    [Fact]
    public async Task One_delivery_can_be_inspected_from_two_purchase_orders_with_the_same_line_number()
    {
        await SeedTwoPurchaseOrdersAsync();
        var cases = CreateCaseService();
        var lookup = await cases.SearchSourcesAsync(new QaSourceQuery { SourceType = QaSourceTypes.IncomingPreGrn });
        Assert.True(lookup.Succeeded, lookup.ErrorMessage);
        Assert.Contains(lookup.SourcePage!.Rows, x => x.PoNo == "PO-1" && x.PoRelNo == 1 && x.PoLineNo == 1);
        Assert.Contains(lookup.SourcePage.Rows, x => x.PoNo == "PO-2" && x.PoRelNo == 1 && x.PoLineNo == 1);
        var saved = await cases.SaveDraftAsync(TwoPurchaseOrders());
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.Equal(new[] { "PO-1", "PO-2" }, saved.Case!.Lines.Select(x => x.PoNo));
        Assert.All(saved.Case.Lines, x => Assert.Equal((short)1, x.PoRelNo));

        var submitted = await cases.SubmitAsync(Review(saved.Case));
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);
        var started = await cases.StartInspectionAsync(Review(submitted.Case!));
        Assert.True(started.Succeeded, started.ErrorMessage);
        var inspected = await cases.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = started.Case!.CaseNo,
            RowVersion = started.Case.RowVersion,
            Lines = [
                new QaInspectionLineCommand { LineNo = 1, Result = QaInspectionResults.Pass, InspectedQty = 1m,
                    Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 1m }] },
                new QaInspectionLineCommand { LineNo = 2, Result = QaInspectionResults.Pass, InspectedQty = 1m,
                    Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 1m }] }
            ]
        });
        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(Review(inspected.Case!));
        Assert.True(review.Succeeded, review.ErrorMessage);
        UseApprover();
        var approved = await cases.ApproveAsync(Review(review.Case!));
        Assert.True(approved.Succeeded, approved.ErrorMessage);

        var inquiry = await cases.GetInquiryAsync(new QaInquiryQuery { PoNo = "PO-2" });
        Assert.True(inquiry.Succeeded, inquiry.ErrorMessage);
        Assert.Contains(inquiry.InquiryPage!.Rows, x => x.CaseNo == saved.Case.CaseNo);
        var inquiryText = await cases.GetInquiryAsync(new QaInquiryQuery { SearchText = "PO-2" });
        Assert.True(inquiryText.Succeeded, inquiryText.ErrorMessage);
        Assert.Contains(inquiryText.InquiryPage!.Rows, x => x.CaseNo == saved.Case.CaseNo);
        var search = await cases.SearchAsync(new QaListQuery { SearchText = "PO-2" });
        Assert.True(search.Succeeded, search.ErrorMessage);
        Assert.Contains(search.ListPage!.Rows, x => x.CaseNo == saved.Case.CaseNo);

        await using var verify = await _factory.CreateDbContextAsync();
        var lines = await verify.QaCaseLines.OrderBy(x => x.LineNo).ToListAsync();
        Assert.Equal(new[] { "PO-1", "PO-2" }, lines.Select(x => x.PoNo));
        Assert.All(lines, x => Assert.Equal((short)1, x.PoRelNo));
        Assert.Empty(await verify.QaReceiptGrants.ToListAsync());
        Assert.Empty(await verify.IvBalLocs.ToListAsync());
        Assert.Empty(await verify.StockPostings.ToListAsync());
        Assert.Empty(await verify.StockCostStates.ToListAsync());
    }

    [Theory]
    [InlineData("supplier")]
    [InlineData("line")]
    [InlineData("duplicate")]
    [InlineData("partial")]
    public async Task Multiple_purchase_orders_reject_invalid_source_lines(string invalid)
    {
        await SeedTwoPurchaseOrdersAsync(invalid == "supplier" ? "SUP-2" : "SUP-1");
        var command = TwoPurchaseOrders(
            secondPo: invalid == "duplicate" ? "PO-1" : "PO-2",
            secondRelease: invalid == "partial" ? null : (short)1,
            secondPoLine: invalid == "line" ? (short)9 : (short)1,
            secondItem: invalid == "duplicate" ? "A100" : "B200");
        var result = await CreateCaseService().SaveDraftAsync(command);
        Assert.False(result.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Empty(await verify.QaCases.ToListAsync());
        Assert.Empty(await verify.StockPostings.ToListAsync());
    }

    [Theory]
    [InlineData("inspection")]
    [InlineData("approval")]
    public async Task A_changed_supplier_on_the_second_po_blocks_inspection_and_approval(string stage)
    {
        await SeedTwoPurchaseOrdersAsync();
        var cases = CreateCaseService();
        var saved = await cases.SaveDraftAsync(TwoPurchaseOrders());
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var submitted = await cases.SubmitAsync(Review(saved.Case!));
        var started = await cases.StartInspectionAsync(Review(submitted.Case!));
        if (stage == "inspection") await ChangeSecondSupplierAsync();
        var inspected = await cases.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = started.Case!.CaseNo,
            RowVersion = started.Case.RowVersion,
            Lines = [
                new QaInspectionLineCommand { LineNo = 1, Result = QaInspectionResults.Pass, InspectedQty = 1m,
                    Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 1m }] },
                new QaInspectionLineCommand { LineNo = 2, Result = QaInspectionResults.Pass, InspectedQty = 1m,
                    Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 1m }] }
            ]
        });
        if (stage == "inspection")
        {
            Assert.False(inspected.Succeeded);
            Assert.Equal(QaSourceMessages.SupplierMismatch, inspected.ErrorMessage);
            return;
        }

        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(Review(inspected.Case!));
        Assert.True(review.Succeeded, review.ErrorMessage);
        await ChangeSecondSupplierAsync();
        UseApprover();
        var approved = await cases.ApproveAsync(Review(review.Case!));
        Assert.False(approved.Succeeded);
        Assert.Equal(QaSourceMessages.SupplierMismatch, approved.ErrorMessage);

        async Task ChangeSecondSupplierAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            (await db.PoOrders.SingleAsync(x => x.PoNo == "PO-2")).VendCode = "SUP-2";
            await db.SaveChangesAsync();
        }
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("inspection")]
    [InlineData("approval")]
    public async Task Incoming_supplier_must_match_the_current_purchase_order(string stage)
    {
        await SeedPoAsync("PO-1", 1, 1, "A100", 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).VendCode = "SUP-1";
            await db.SaveChangesAsync();
        }

        var cases = CreateCaseService();
        var saved = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.IncomingPreGrn,
            SupplierCode = stage == "draft" ? "SUP-2" : "  sup-1  ",
            PoNo = "PO-1",
            PoRelNo = 1,
            Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 1m, PoLineNo = 1 }]
        });
        if (stage == "draft")
        {
            Assert.False(saved.Succeeded);
            Assert.Equal(QaSourceMessages.SupplierMismatch, saved.ErrorMessage);
            await using var verify = await _factory.CreateDbContextAsync();
            Assert.Empty(await verify.QaCases.ToListAsync());
            return;
        }

        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var submitted = await cases.SubmitAsync(Review(saved.Case!));
        var started = await cases.StartInspectionAsync(Review(submitted.Case!));
        if (stage == "inspection")
        {
            await ChangePoSupplierAsync();
        }

        var inspected = await cases.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = started.Case!.CaseNo,
            RowVersion = started.Case.RowVersion,
            Lines = [new QaInspectionLineCommand
            {
                LineNo = 1, Result = QaInspectionResults.Pass, InspectedQty = 1m,
                Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 1m }]
            }]
        });
        if (stage == "inspection")
        {
            Assert.False(inspected.Succeeded);
            Assert.Equal(QaSourceMessages.SupplierMismatch, inspected.ErrorMessage);
            await using var verify = await _factory.CreateDbContextAsync();
            Assert.Empty(await verify.QaInspections.ToListAsync());
            return;
        }

        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(Review(inspected.Case!));
        Assert.True(review.Succeeded, review.ErrorMessage);
        await ChangePoSupplierAsync();
        var approver = new InventoryTenantScope { CompanyCode = "DEMO", BranchCode = "HQ", UserId = "approver" };
        _tenant.Setup(x => x.TryCompanyScope()).Returns(approver);
        _tenant.Setup(x => x.TryBranchScope()).Returns(approver);
        _tenant.Setup(x => x.TryWriteScope()).Returns(approver);
        var approval = await cases.ApproveAsync(Review(review.Case!));
        Assert.False(approval.Succeeded);
        Assert.Equal(QaSourceMessages.SupplierMismatch, approval.ErrorMessage);
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(QaCaseStatuses.PendingReview, (await verify.QaCases.SingleAsync()).Status);
            Assert.Empty(await verify.StockPostings.ToListAsync());
        }

        async Task ChangePoSupplierAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            (await db.PoOrders.SingleAsync()).VendCode = "SUP-2";
            await db.SaveChangesAsync();
        }
    }

    private async Task SeedTwoPurchaseOrdersAsync(string secondSupplier = "SUP-1")
    {
        await SeedPoAsync("PO-1", 1, 1, "A100", 10m);
        await SeedPoAsync("PO-2", 1, 1, "B200", 10m);
        await using var db = await _factory.CreateDbContextAsync();
        foreach (var po in await db.PoOrders.ToListAsync())
            po.VendCode = po.PoNo == "PO-2" ? secondSupplier : "SUP-1";
        await db.SaveChangesAsync();
    }

    private static QaCaseSaveCommand TwoPurchaseOrders(
        string? secondPo = "PO-2", short? secondRelease = 1, short secondPoLine = 1, string secondItem = "B200") => new()
    {
        CaseDate = DateTime.Today,
        SourceType = QaSourceTypes.IncomingPreGrn,
        SupplierCode = "SUP-1",
        PoNo = "PO-1",
        PoRelNo = 1,
        Lines = [
            new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 1m, PoNo = "PO-1", PoRelNo = 1, PoLineNo = 1 },
            new QaCaseLineSaveCommand { LineNo = 2, ItemCode = secondItem, Uom = "EA", Qty = 1m, PoNo = secondPo, PoRelNo = secondRelease, PoLineNo = secondPoLine }
        ]
    };

    private void UseApprover()
    {
        var approver = new InventoryTenantScope { CompanyCode = "DEMO", BranchCode = "HQ", UserId = "approver" };
        _tenant.Setup(x => x.TryCompanyScope()).Returns(approver);
        _tenant.Setup(x => x.TryBranchScope()).Returns(approver);
        _tenant.Setup(x => x.TryWriteScope()).Returns(approver);
    }

    private IQaCaseService CreateCaseService() =>
        new QaCaseService(_factory, _tenant.Object, _access.Object, new RunningNumberService());

    private static QaCaseSaveCommand Incoming(string poNo, short rel, short poLine, decimal qty, short? extraLine = null)
    {
        var lines = new List<QaCaseLineSaveCommand>
        {
            new() { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = qty, PoLineNo = poLine }
        };
        if (extraLine is short second)
        {
            lines.Add(new QaCaseLineSaveCommand
            {
                LineNo = 2,
                ItemCode = "A100",
                Uom = "EA",
                Qty = 1m,
                PoLineNo = second
            });
        }

        return new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.IncomingPreGrn,
            PoNo = poNo,
            PoRelNo = rel,
            Lines = lines
        };
    }

    private async Task SeedPoAsync(string poNo, short rel, short line, string item, decimal qty)
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.PoOrders.Add(new PoOrder
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            PoNo = poNo,
            PoRelNo = rel,
            Status = "OPEN",
            Details =
            [
                new PoOrderDetail
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    PoNo = poNo,
                    PoRelNo = rel,
                    Line = line,
                    ICode = item,
                    PoQty = qty,
                    PurchaseUom = "EA",
                    StdUom = "EA"
                }
            ]
        });
        await db.SaveChangesAsync();
    }

    private async Task<long> SeedLotAsync(string stage, string lotNo, decimal qty)
    {
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        var location = new ProductionLocation
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Code = "WIP",
            Description = "WIP floor"
        };
        db.ProductionLocations.Add(location);
        await db.SaveChangesAsync();
        var lot = new ProductionBalLot
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Kind = ProductionBalLotKinds.Wip,
            ItemCode = "WIP1",
            Qty = qty,
            Uom = "EA",
            BaseQty = qty,
            BaseUom = "EA",
            ConversionFactorToBase = 1m,
            WorkOrderId = 1,
            WorkOrderNo = "WO-WIP",
            WarehouseCode = "MAIN",
            LocationCode = "SITE",
            LotNo = lotNo,
            BalanceStage = stage,
            ProductionLocationId = location.Id,
            StockStatusCode = "AVAILABLE",
            OriginType = "PRODUCED"
        };
        db.ProductionBalLots.Add(lot);
        await db.SaveChangesAsync();
        return lot.Uid;
    }

    private async Task ShrinkLotAsync(long lotId, decimal qty)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var lot = await db.ProductionBalLots.SingleAsync(x => x.Uid == lotId);
        lot.Qty = qty;
        lot.BaseQty = qty;
        await db.SaveChangesAsync();
    }

    private static QaReviewCommand Review(QaCaseDto value) => new()
    {
        CaseNo = value.CaseNo,
        RowVersion = value.RowVersion
    };
}
