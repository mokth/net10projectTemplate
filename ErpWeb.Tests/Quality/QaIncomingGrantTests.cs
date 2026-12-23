using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Quality;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Tests.Infrastructure.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Quality;

[Trait(TestCategories.Name, TestCategories.Quality)]
public class QaIncomingGrantTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public QaIncomingGrantTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _factory = new TestDbContextFactory(options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    public async Task InitializeAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.IvStockMasters.AddRange(
            new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "A100",
                IDesc = "Stock A",
                StdUom = "EA",
                PurUom = "EA",
                StockControl = true,
                IsActive = true
            },
            new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "B200",
                IDesc = "Stock B",
                StdUom = "EA",
                PurUom = "EA",
                StockControl = true,
                IsActive = true
            },
            new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "CHEM1",
                IDesc = "Chemical Drum",
                StdUom = "TON",
                PurUom = "DRUM",
                PurStdPackSize = 0.3333m,
                StockControl = true,
                IsActive = true
            },
            new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "NS100",
                IDesc = "Non-Stock Consumable",
                StdUom = "EA",
                PurUom = "EA",
                StockControl = false,
                IsActive = true
            });
        db.PoOrders.AddRange(
            new PoOrder
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                PoNo = "PO1",
                PoRelNo = 1,
                Status = PoOrderStatuses.New,
                VendCode = "SUP1",
                Details =
                [
                    new PoOrderDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        PoNo = "PO1",
                        PoRelNo = 1,
                        Line = 1,
                        ICode = "A100",
                        PoPurQty = 100m,
                        PoQty = 100m,
                        BalanceQty = 100m,
                        PurchaseUom = "EA",
                        StdUom = "EA",
                        PackSz = 1m
                    },
                    new PoOrderDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        PoNo = "PO1",
                        PoRelNo = 1,
                        Line = 2,
                        ICode = "CHEM1",
                        PoPurQty = 5m,
                        PoQty = PoOrderCalc.ComputeStdQty(5m, 0.3333m),
                        BalanceQty = 5m,
                        PurchaseUom = "DRUM",
                        StdUom = "TON",
                        PackSz = 0.3333m
                    }
                ]
            },
            new PoOrder
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                PoNo = "PO2",
                PoRelNo = 1,
                Status = PoOrderStatuses.New,
                VendCode = "SUP1",
                Details =
                [
                    new PoOrderDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        PoNo = "PO2",
                        PoRelNo = 1,
                        Line = 1,
                        ICode = "B200",
                        PoPurQty = 50m,
                        PoQty = 50m,
                        BalanceQty = 50m,
                        PurchaseUom = "EA",
                        StdUom = "EA",
                        PackSz = 1m
                    }
                ]
            },
            new PoOrder
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                PoNo = "PO-OTHER-SUP",
                PoRelNo = 1,
                Status = PoOrderStatuses.New,
                VendCode = "SUP2",
                Details =
                [
                    new PoOrderDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        PoNo = "PO-OTHER-SUP",
                        PoRelNo = 1,
                        Line = 1,
                        ICode = "B200",
                        PoPurQty = 20m,
                        PoQty = 20m,
                        BalanceQty = 20m,
                        PurchaseUom = "EA",
                        StdUom = "EA",
                        PackSz = 1m
                    }
                ]
            });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task Claim_is_noop_when_incoming_gate_is_off()
    {
        var (batch, details) = await SeedReceiptAsync(qty: 4m);
        await using var db = await _factory.CreateDbContextAsync();
        var error = await new QaReceiptAuthorizationService().ClaimGoodsReceiptAsync(
            db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, batch, details);
        Assert.Null(error);
        Assert.Equal(0, await db.QaReceiptAllocations.CountAsync());
    }

    [Fact]
    public async Task Non_stock_goods_receipt_does_not_require_a_grant()
    {
        await EnableIncomingAsync();
        var (batch, details) = await SeedReceiptAsync(qty: 4m, trxType: IvTrxTypes.NonStockGoodsReceive);
        await using var db = await _factory.CreateDbContextAsync();
        var error = await new QaReceiptAuthorizationService().ClaimGoodsReceiptAsync(
            db, "DEMO", "HQ", IvTrxTypes.NonStockGoodsReceive, batch, details);
        Assert.Null(error);
        Assert.Equal(0, await db.QaReceiptAllocations.CountAsync());
    }

    [Fact]
    public async Task Non_stock_control_item_on_stock_gr_batch_is_exempt()
    {
        await EnableIncomingAsync();
        var (batch, details) = await SeedReceiptAsync(qty: 4m, itemCode: "NS100");
        await using var db = await _factory.CreateDbContextAsync();
        var error = await new QaReceiptAuthorizationService().ClaimGoodsReceiptAsync(
            db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, batch, details);
        Assert.Null(error);
        Assert.Equal(0, await db.QaReceiptAllocations.CountAsync());
    }

    [Fact]
    public async Task Claim_fails_closed_when_gate_is_on_and_batch_has_no_qa_delivery_link()
    {
        await EnableIncomingAsync();
        await SeedGrantAsync("QC00000001", accepted: 10m, rejected: 0m);
        var (batch, details) = await SeedReceiptAsync(qty: 4m, deliveryNote: "DN-1");
        await using var db = await _factory.CreateDbContextAsync();
        var error = await new QaReceiptAuthorizationService().ClaimGoodsReceiptAsync(
            db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, batch, details);
        Assert.NotNull(error);
        Assert.Contains("linked to an approved incoming quality", error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await db.QaReceiptAllocations.CountAsync());
    }

    [Fact]
    public async Task Claim_refuses_wrong_delivery_on_same_po_line()
    {
        await EnableIncomingAsync();
        var deliveryA = await SeedGrantAsync("QC-DEL-A", accepted: 10m, rejected: 0m);
        var deliveryB = await SeedGrantAsync("QC-DEL-B", accepted: 2m, rejected: 8m);
        var (batch, details) = await SeedReceiptAsync(qty: 5m, batchNo: 10, deliveryNote: "DN-1");
        await LinkBatchAsync(batch.BatchNo, deliveryB.CaseId, deliveryB.DeliveryId);

        await using var db = await _factory.CreateDbContextAsync();
        var error = await new QaReceiptAuthorizationService().ClaimGoodsReceiptAsync(
            db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, batch, details);
        Assert.NotNull(error);
        Assert.Contains("QC-DEL-B", error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await db.QaReceiptAllocations.CountAsync());

        // Linking to Delivery A (accepted 10) succeeds without touching Delivery B.
        await LinkBatchAsync(batch.BatchNo, deliveryA.CaseId, deliveryA.DeliveryId);
        await using var db2 = await _factory.CreateDbContextAsync();
        Assert.Null(await new QaReceiptAuthorizationService().ClaimGoodsReceiptAsync(
            db2, "DEMO", "HQ", IvTrxTypes.GoodsReceive, batch, details));
        await db2.SaveChangesAsync();

        var alloc = Assert.Single(await db2.QaReceiptAllocations.Include(x => x.Grant).ToListAsync());
        Assert.Equal(deliveryA.DeliveryId, alloc.Grant.DeliveryInstanceId);
        Assert.Equal(5m, alloc.Qty);
    }

    [Fact]
    public async Task Claim_authorizes_partial_receipts_reverses_by_revision_and_rejects_overclaim()
    {
        await EnableIncomingAsync();
        var grantInfo = await SeedGrantAsync("QC-PARTIAL", accepted: 10m, rejected: 2m);
        var first = await SeedReceiptAsync(qty: 6m, batchNo: 11, documentRevision: 0);
        var second = await SeedReceiptAsync(qty: 4m, batchNo: 12, documentRevision: 0);
        var excess = await SeedReceiptAsync(qty: 0.0001m, batchNo: 13, documentRevision: 0);
        await LinkBatchAsync(first.Batch.BatchNo, grantInfo.CaseId, grantInfo.DeliveryId);
        await LinkBatchAsync(second.Batch.BatchNo, grantInfo.CaseId, grantInfo.DeliveryId);
        await LinkBatchAsync(excess.Batch.BatchNo, grantInfo.CaseId, grantInfo.DeliveryId);

        var auth = new QaReceiptAuthorizationService();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Null(await auth.ClaimGoodsReceiptAsync(db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, first.Batch, first.Details));
            await db.SaveChangesAsync();
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Null(await auth.ClaimGoodsReceiptAsync(db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, second.Batch, second.Details));
            await db.SaveChangesAsync();
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var err = await auth.ClaimGoodsReceiptAsync(db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, excess.Batch, excess.Details);
            Assert.NotNull(err);
            Assert.Contains("short 0.0001", err, StringComparison.OrdinalIgnoreCase);
        }

        // Rollback first batch (rev 0), repost rev 1, and confirm stale rev 0 restore leaves rev 1 intact.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Null(await auth.RestoreGoodsReceiptAsync(db, "DEMO", "HQ", first.Batch.BatchNo, first.Details));
            await db.SaveChangesAsync();
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var detail = await db.IvTrxBatchDetails.SingleAsync(x => x.BatchNo == first.Batch.BatchNo);
            detail.DocumentRevision = 1;
            await db.SaveChangesAsync();
            var batch = await db.IvTrxBatches.SingleAsync(x => x.BatchNo == first.Batch.BatchNo);
            Assert.Null(await auth.ClaimGoodsReceiptAsync(db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, batch, [detail]));
            await db.SaveChangesAsync();
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // Passing stale rev 0 detail must NOT reverse rev 1 allocation.
            Assert.Null(await auth.RestoreGoodsReceiptAsync(db, "DEMO", "HQ", first.Batch.BatchNo, first.Details));
            await db.SaveChangesAsync();
            var postedForFirst = await db.QaReceiptAllocations
                .Where(x => x.BatchNo == first.Batch.BatchNo && x.Status == QaReceiptAllocationStatuses.Posted)
                .ToListAsync();
            var single = Assert.Single(postedForFirst);
            Assert.Equal(1, single.DocumentRevision);
            Assert.Equal(6m, single.Qty);
        }
    }

    [Fact]
    public async Task Claim_reconciles_fractional_pack_size_rounding_explicitly_and_rejects_genuine_overclaim()
    {
        await EnableIncomingAsync();
        var grantInfo = await SeedGrantAsync(
            "QC-ROUND",
            accepted: 0.3333m,
            rejected: 0m,
            itemCode: "CHEM1",
            poLineNo: 2,
            stdUom: "TON",
            sourceUom: "DRUM",
            sourceAcceptedQty: 1m,
            conversionFactor: 0.3333m);

        var first = await SeedReceiptAsync(
            qty: 0.5m,
            stdQty: PoOrderCalc.ComputeStdQty(0.5m, 0.3333m), // 0.1667
            batchNo: 21,
            itemCode: "CHEM1",
            poLineNo: 2,
            purUom: "DRUM",
            stdUom: "TON");
        var second = await SeedReceiptAsync(
            qty: 0.5m,
            stdQty: PoOrderCalc.ComputeStdQty(0.5m, 0.3333m), // 0.1667
            batchNo: 22,
            itemCode: "CHEM1",
            poLineNo: 2,
            purUom: "DRUM",
            stdUom: "TON");
        var overclaim = await SeedReceiptAsync(
            qty: 0.0001m,
            stdQty: PoOrderCalc.ComputeStdQty(0.0001m, 0.3333m),
            batchNo: 23,
            itemCode: "CHEM1",
            poLineNo: 2,
            purUom: "DRUM",
            stdUom: "TON");
        var tampered = await SeedReceiptAsync(
            qty: 0.5m,
            stdQty: 0.2500m,
            batchNo: 24,
            itemCode: "CHEM1",
            poLineNo: 2,
            purUom: "DRUM",
            stdUom: "TON");
        await LinkBatchAsync(first.Batch.BatchNo, grantInfo.CaseId, grantInfo.DeliveryId);
        await LinkBatchAsync(second.Batch.BatchNo, grantInfo.CaseId, grantInfo.DeliveryId);
        await LinkBatchAsync(overclaim.Batch.BatchNo, grantInfo.CaseId, grantInfo.DeliveryId);
        await LinkBatchAsync(tampered.Batch.BatchNo, grantInfo.CaseId, grantInfo.DeliveryId);

        var auth = new QaReceiptAuthorizationService();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Null(await auth.ClaimGoodsReceiptAsync(db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, first.Batch, first.Details));
            await db.SaveChangesAsync();
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // Tampered base qty must be rejected even while 0.5 DRUM remains.
            var tamperErr = await auth.ClaimGoodsReceiptAsync(db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, tampered.Batch, tampered.Details);
            Assert.NotNull(tamperErr);
            Assert.Contains("conversion factor", tamperErr, StringComparison.OrdinalIgnoreCase);
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Null(await auth.ClaimGoodsReceiptAsync(db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, second.Batch, second.Details));
            await db.SaveChangesAsync();
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var allocs = await db.QaReceiptAllocations.OrderBy(x => x.BatchNo).ToListAsync();
            Assert.Equal(2, allocs.Count);
            Assert.Equal((0.1667m, 0.5m, 0m), (allocs[0].Qty, allocs[0].SourceQty, allocs[0].RoundingDeltaQty));
            Assert.Equal((0.1667m, 0.5m, 0.0001m), (allocs[1].Qty, allocs[1].SourceQty, allocs[1].RoundingDeltaQty));
            Assert.Equal(0.3334m, allocs.Sum(x => x.Qty));
            Assert.Equal(0.0001m, allocs.Sum(x => x.RoundingDeltaQty));

            var overErr = await auth.ClaimGoodsReceiptAsync(db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, overclaim.Batch, overclaim.Details);
            Assert.NotNull(overErr);
        }

        // Rollback first partial receipt (0.5 DRUM) and repost a replacement 0.5 DRUM -> delta stays +0.0001.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Null(await auth.RestoreGoodsReceiptAsync(db, "DEMO", "HQ", first.Batch.BatchNo, first.Details));
            await db.SaveChangesAsync();
        }
        var replacement = await SeedReceiptAsync(
            qty: 0.5m,
            stdQty: PoOrderCalc.ComputeStdQty(0.5m, 0.3333m),
            batchNo: 25,
            itemCode: "CHEM1",
            poLineNo: 2,
            purUom: "DRUM",
            stdUom: "TON");
        await LinkBatchAsync(replacement.Batch.BatchNo, grantInfo.CaseId, grantInfo.DeliveryId);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Null(await auth.ClaimGoodsReceiptAsync(db, "DEMO", "HQ", IvTrxTypes.GoodsReceive, replacement.Batch, replacement.Details));
            await db.SaveChangesAsync();

            var active = await db.QaReceiptAllocations
                .Where(x => x.Status == QaReceiptAllocationStatuses.Posted)
                .OrderBy(x => x.BatchNo)
                .ToListAsync();
            Assert.Equal(2, active.Count);
            Assert.Equal(0.3334m, active.Sum(x => x.Qty));
            Assert.Equal(0.0001m, active.Sum(x => x.RoundingDeltaQty));
        }
    }

    [Fact]
    public async Task Approve_issues_base_uom_grants_with_line_level_pos_when_incoming_gate_is_on()
    {
        await EnableIncomingAsync();
        var tenant = new Mock<IInventoryTenantContext>();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        void SetUser(string user)
        {
            var scope = new InventoryTenantScope { CompanyCode = "DEMO", BranchCode = "HQ", UserId = user };
            tenant.Setup(x => x.TryCompanyScope()).Returns(scope);
            tenant.Setup(x => x.TryBranchScope()).Returns(scope);
            tenant.Setup(x => x.TryWriteScope()).Returns(scope);
        }

        var cases = new QaCaseService(
            _factory,
            tenant.Object,
            access.Object,
            new RunningNumberService(),
            new BranchStockTransactionLock());

        SetUser("inspector");
        var draft = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.IncomingPreGrn,
            SupplierCode = "SUP1",
            DeliveryNote = "DN-MULTI",
            PoNo = "PO1",
            PoRelNo = 1,
            Lines =
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "CHEM1",
                    Uom = "DRUM",
                    Qty = 2m,
                    PoNo = "PO1",
                    PoRelNo = 1,
                    PoLineNo = 2
                },
                new QaCaseLineSaveCommand
                {
                    LineNo = 2,
                    ItemCode = "B200",
                    Uom = "EA",
                    Qty = 10m,
                    PoNo = "PO2",
                    PoRelNo = 1,
                    PoLineNo = 1
                }
            ]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var submitted = await cases.SubmitAsync(new QaReviewCommand { CaseNo = draft.Case!.CaseNo, RowVersion = draft.Case.RowVersion });
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);
        var started = await cases.StartInspectionAsync(new QaReviewCommand { CaseNo = submitted.Case!.CaseNo, RowVersion = submitted.Case.RowVersion });
        Assert.True(started.Succeeded, started.ErrorMessage);
        var inspected = await cases.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = started.Case!.CaseNo,
            RowVersion = started.Case.RowVersion,
            Lines =
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = QaInspectionResults.Conditional,
                    InspectedQty = 2m,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 1m },
                        new QaDispositionDto { Kind = QaDispositionKinds.Reject, Qty = 1m }
                    ]
                },
                new QaInspectionLineCommand
                {
                    LineNo = 2,
                    Result = QaInspectionResults.Pass,
                    InspectedQty = 10m,
                    Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 10m }]
                }
            ]
        });
        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(new QaReviewCommand { CaseNo = inspected.Case!.CaseNo, RowVersion = inspected.Case.RowVersion });
        Assert.True(review.Succeeded, review.ErrorMessage);

        SetUser("approver");
        var approved = await cases.ApproveAsync(new QaReviewCommand { CaseNo = review.Case!.CaseNo, RowVersion = review.Case.RowVersion });
        Assert.True(approved.Succeeded, approved.ErrorMessage);
        Assert.Equal(QaEligibilityNotes.IncomingGrant, approved.Case!.EligibilityNote);
        Assert.Contains(approved.Case.Audit, x => x.EventType == QaAuditEvents.GrantIssued);

        await using var db = await _factory.CreateDbContextAsync();
        var grants = await db.QaReceiptGrants.OrderBy(x => x.LineKey).ToListAsync();
        Assert.Equal(2, grants.Count);

        Assert.Equal("PO1", grants[0].PoNo);
        Assert.Equal((short)1, grants[0].PoRelNo);
        Assert.Equal((short)2, grants[0].PoLineNo);
        Assert.Equal("TON", grants[0].Uom);
        Assert.Equal(0.3333m, grants[0].AcceptedQty);
        Assert.Equal(0.3333m, grants[0].RejectedQty);
        Assert.Equal("DRUM", grants[0].SourceUom);
        Assert.Equal(1m, grants[0].SourceAcceptedQty);
        Assert.Equal(0.3333m, grants[0].ConversionFactor);

        Assert.Equal("PO2", grants[1].PoNo);
        Assert.Equal((short)1, grants[1].PoRelNo);
        Assert.Equal((short)1, grants[1].PoLineNo);
        Assert.Equal("EA", grants[1].Uom);
        Assert.Equal(10m, grants[1].AcceptedQty);
        Assert.Equal("EA", grants[1].SourceUom);
        Assert.Equal(10m, grants[1].SourceAcceptedQty);
        Assert.Equal(1m, grants[1].ConversionFactor);
    }

    [Fact]
    public async Task Restore_reverses_posted_allocation_even_when_gate_is_off()
    {
        await SeedGrantAsync("QC-RESTORE", accepted: 85m, rejected: 15m);
        var receipt = await SeedReceiptAsync(qty: 85m, deliveryNote: "DN-1");
        await using var db = await _factory.CreateDbContextAsync();
        var grant = await db.QaReceiptGrants.SingleAsync();
        db.QaReceiptAllocations.Add(new QaReceiptAllocation
        {
            GrantId = grant.Uid,
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Qty = 85m,
            Status = QaReceiptAllocationStatuses.Posted,
            BatchNo = receipt.Batch.BatchNo,
            BatchDetailId = receipt.Details[0].Id,
            DocumentRevision = receipt.Details[0].DocumentRevision,
            PostedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var auth = new QaReceiptAuthorizationService();
        Assert.Null(await auth.RestoreGoodsReceiptAsync(
            db, "DEMO", "HQ", receipt.Batch.BatchNo, receipt.Details));
        await db.SaveChangesAsync();

        var allocation = Assert.Single(await db.QaReceiptAllocations.ToListAsync());
        Assert.Equal(QaReceiptAllocationStatuses.Reversed, allocation.Status);
        Assert.NotNull(allocation.ReversedAtUtc);
    }

    private async Task EnableIncomingAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.QaPolicies.Add(new QaPolicy
        {
            CompanyCode = "DEMO",
            Version = 1,
            Enabled = true,
            IncomingInspectionEnabled = true,
            IsPublished = true,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester"
        });
        await db.SaveChangesAsync();
    }

    private async Task<(long CaseId, Guid DeliveryId)> SeedGrantAsync(
        string caseNo,
        decimal accepted,
        decimal rejected,
        string poNo = "PO1",
        short poRelNo = 1,
        short poLineNo = 1,
        string itemCode = "A100",
        string stdUom = "EA",
        string? sourceUom = "EA",
        decimal? sourceAcceptedQty = null,
        decimal? conversionFactor = 1m,
        string supplierCode = "SUP1")
    {
        await using var db = await _factory.CreateDbContextAsync();
        var deliveryId = Guid.NewGuid();
        var qaCase = new QaCase
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            CaseNo = caseNo,
            CaseDate = DateTime.Today,
            Status = QaCaseStatuses.Approved,
            SourceType = QaSourceTypes.IncomingPreGrn,
            SupplierCode = supplierCode,
            DeliveryNote = "DN-1",
            DeliveryInstanceId = deliveryId,
            PoNo = poNo,
            PoRelNo = poRelNo,
            EligibilityNote = QaEligibilityNotes.IncomingGrant,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester"
        };
        var line = new QaCaseLine
        {
            LineNo = 1,
            ItemCode = itemCode,
            Uom = sourceUom ?? stdUom,
            Qty = sourceAcceptedQty ?? (accepted + rejected),
            PoNo = poNo,
            PoRelNo = poRelNo,
            PoLineNo = poLineNo
        };
        qaCase.Lines.Add(line);
        qaCase.Grants.Add(new QaReceiptGrant
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Case = qaCase,
            CaseLine = line,
            DeliveryInstanceId = deliveryId,
            LineKey = 1,
            PoNo = poNo,
            PoRelNo = poRelNo,
            PoLineNo = poLineNo,
            SupplierCode = supplierCode,
            DeliveryNote = "DN-1",
            ItemCode = itemCode,
            Uom = stdUom,
            SourceUom = sourceUom,
            SourceAcceptedQty = sourceAcceptedQty ?? accepted,
            ConversionFactor = conversionFactor,
            AcceptedQty = accepted,
            RejectedQty = rejected,
            Status = QaReceiptGrantStatuses.Open,
            ApprovedAtUtc = DateTime.UtcNow
        });
        db.QaCases.Add(qaCase);
        await db.SaveChangesAsync();
        return (qaCase.Uid, deliveryId);
    }

    private async Task LinkBatchAsync(int batchNo, long caseId, Guid deliveryId)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var existing = await db.QaReceiptBatchLinks.SingleOrDefaultAsync(
            x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.BatchNo == batchNo);
        if (existing is null)
        {
            db.QaReceiptBatchLinks.Add(new QaReceiptBatchLink
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = batchNo,
                CaseId = caseId,
                DeliveryInstanceId = deliveryId,
                LinkedAtUtc = DateTime.UtcNow,
                LinkedBy = "tester"
            });
        }
        else
        {
            existing.CaseId = caseId;
            existing.DeliveryInstanceId = deliveryId;
        }
        await db.SaveChangesAsync();
    }

    private async Task<(IvTrxBatch Batch, IReadOnlyList<IvTrxBatchDetail> Details)> SeedReceiptAsync(
        decimal qty,
        decimal? stdQty = null,
        int batchNo = 1,
        string deliveryNote = "DN-1",
        string trxType = IvTrxTypes.GoodsReceive,
        string poNo = "PO1",
        short poRelNo = 1,
        short poLineNo = 1,
        string itemCode = "A100",
        string purUom = "EA",
        string stdUom = "EA",
        int documentRevision = 0)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var batch = new IvTrxBatch
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = batchNo,
            TrxDtTime = DateTime.Today,
            TrxType = trxType,
            BatchStatus = IvBatchStatuses.New,
            RefNo = deliveryNote
        };
        batch.Details.Add(new IvTrxBatchDetail
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = batchNo,
            TrxLineNo = 1,
            TrxType = trxType,
            ICode = itemCode,
            ToPurQty = qty,
            ToStdQty = stdQty ?? qty,
            ToPurUom = purUom,
            ToStdUom = stdUom,
            PoNo = poNo,
            PoRelNo = poRelNo,
            PoLineNo = poLineNo,
            DocumentRevision = documentRevision
        });
        db.IvTrxBatches.Add(batch);
        await db.SaveChangesAsync();
        return (batch, batch.Details.ToList());
    }
}
