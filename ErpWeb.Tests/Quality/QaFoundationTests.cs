using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Settings;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Tests.Infrastructure.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Quality;

[Trait(TestCategories.Name, TestCategories.Quality)]
public class QaFoundationTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly Mock<IInventoryTenantContext> _tenant = new();
    private readonly Mock<IAccessRightService> _access = new();
    private InventoryTenantScope _scope = Scope("tester");

    public QaFoundationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _factory = new TestDbContextFactory(options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
        BindTenant();
        _access
            .Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _connection.DisposeAsync();
    }

    [Fact]
    public void Catalogue_receipt_inspection_flag_stays_off_and_unwired()
    {
        Assert.Equal("false", AppSettingCatalogue.QaRequireInspectionOnReceipt.DefaultValue);
        Assert.Contains(
            "does not block",
            AppSettingCatalogue.QaRequireInspectionOnReceipt.Description,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Policy_defaults_all_posting_gates_off()
    {
        var result = await CreatePolicyService().GetAsync();
        Assert.True(result.Succeeded);
        Assert.False(result.Policy!.Enabled);
        Assert.False(result.Policy.IncomingInspectionEnabled);
        Assert.False(result.Policy.FinalFgInspectionEnabled);
        Assert.False(result.Policy.LogicalHoldEnabled);
        Assert.False(result.Policy.PhysicalHoldEnabled);
        Assert.False(result.Policy.NonGoodEnabled);
        Assert.False(result.Policy.InspectorApproverSeparation);
    }

    [Fact]
    public async Task Policy_single_company_toggle_enables_all_qa_workflows_together_and_disables_when_no_obligations()
    {
        var policies = CreatePolicyService();
        var enabled = await policies.SaveAsync(new QaPolicySaveCommand
        {
            InspectorApproverSeparation = true,
            Enabled = true
        });
        Assert.True(enabled.Succeeded, enabled.ErrorMessage);
        Assert.True(enabled.Policy!.Enabled);
        Assert.True(enabled.Policy.IncomingInspectionEnabled);
        Assert.True(enabled.Policy.FinalFgInspectionEnabled);
        Assert.True(enabled.Policy.LogicalHoldEnabled);
        Assert.True(enabled.Policy.PhysicalHoldEnabled);
        Assert.True(enabled.Policy.NonGoodEnabled);

        // Turning off succeeds when no posted QA allocations or active holds exist.
        var disabled = await policies.SaveAsync(new QaPolicySaveCommand
        {
            InspectorApproverSeparation = true,
            Enabled = false,
            RowVersion = enabled.Policy.RowVersion
        });
        Assert.True(disabled.Succeeded, disabled.ErrorMessage);
        Assert.False(disabled.Policy!.Enabled);
        Assert.False(disabled.Policy.IncomingInspectionEnabled);
        Assert.False(disabled.Policy.FinalFgInspectionEnabled);
        Assert.False(disabled.Policy.LogicalHoldEnabled);
        Assert.False(disabled.Policy.PhysicalHoldEnabled);
        Assert.False(disabled.Policy.NonGoodEnabled);
    }

    [Fact]
    public async Task Policy_refuses_to_turn_off_while_active_holds_or_posted_allocations_exist()
    {
        var policies = CreatePolicyService();
        var enabled = await policies.SaveAsync(new QaPolicySaveCommand
        {
            InspectorApproverSeparation = true,
            Enabled = true
        });
        Assert.True(enabled.Succeeded, enabled.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            db.QaPhysicalHolds.Add(new ErpWeb.Model.Entities.Quality.QaPhysicalHold
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CaseId = 1,
                CaseLineId = 1,
                BalLocId = 10,
                ItemCode = "A100",
                WarehouseCode = "MAIN",
                LocationCode = "BIN1",
                LotNo = "LOT-1",
                ItemStatus = IvItemStatuses.Active,
                ReservedBaseQty = 5m,
                Status = QaLogicalHoldStatuses.Active,
                Cause = QaLogicalHoldCauses.KeepHold,
                CreatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var turnOff = await policies.SaveAsync(new QaPolicySaveCommand
        {
            InspectorApproverSeparation = true,
            Enabled = false,
            RowVersion = enabled.Policy!.RowVersion
        });
        Assert.False(turnOff.Succeeded);
        Assert.Equal(QaReadinessMessages.CannotTurnOffWithObligations, turnOff.ErrorMessage);
    }

    [Fact]
    public async Task Policy_refuses_to_enable_when_posting_schema_is_incomplete()
    {
        await using var partialConn = new SqliteConnection("DataSource=:memory:");
        await partialConn.OpenAsync();
        var partialOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(partialConn).Options;
        IDbContextFactory<AppDbContext> partialFactory = new TestDbContextFactory(partialOptions);
        await using (var db = await partialFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlRawAsync("DROP TABLE QaReceiptBatchLink;");
        }

        var partialPolicies = new QaPolicyService(partialFactory, _tenant.Object, _access.Object);
        var result = await partialPolicies.SaveAsync(new QaPolicySaveCommand
        {
            InspectorApproverSeparation = true,
            Enabled = true
        });
        Assert.False(result.Succeeded);
        Assert.Contains("incomplete", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Policy_rejects_stale_row_version_and_isolates_non_qa_companies()
    {
        var policies = CreatePolicyService();
        var first = await policies.SaveAsync(new QaPolicySaveCommand
        {
            InspectorApproverSeparation = true,
            Enabled = true
        });
        Assert.True(first.Succeeded, first.ErrorMessage);

        // Stamp a non-empty RowVersion (SQLite does not auto-generate SQL Server rowversion)
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE QaPolicy SET RowVersion = X'01020304' WHERE CompanyCode = 'DEMO';");
        }

        var stale = await policies.SaveAsync(new QaPolicySaveCommand
        {
            InspectorApproverSeparation = false,
            Enabled = true,
            RowVersion = [9, 9, 9, 9]
        });
        Assert.False(stale.Succeeded);
        Assert.Equal(QaCaseMessages.PolicyChangedReload, stale.ErrorMessage);

        // A different company remains completely unaffected (QA off by default).
        _scope = new InventoryTenantScope { CompanyCode = "OTHER", BranchCode = "HQ", UserId = "tester" };
        BindTenant();
        var otherPolicy = await policies.GetAsync();
        Assert.True(otherPolicy.Succeeded, otherPolicy.ErrorMessage);
        Assert.False(otherPolicy.Policy!.Enabled);
        Assert.False(otherPolicy.Policy.IncomingInspectionEnabled);
        Assert.False(otherPolicy.Policy.FinalFgInspectionEnabled);
        Assert.False(otherPolicy.Policy.LogicalHoldEnabled);
        Assert.False(otherPolicy.Policy.PhysicalHoldEnabled);
        Assert.False(otherPolicy.Policy.NonGoodEnabled);
    }

    [Fact]
    public async Task Policy_can_save_inspector_separation_without_enabling_gates()
    {
        var result = await CreatePolicyService().SaveAsync(new QaPolicySaveCommand
        {
            InspectorApproverSeparation = false
        });
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.False(result.Policy!.Enabled);
        Assert.False(result.Policy.InspectorApproverSeparation);
        Assert.True(result.Policy.IsPublished);
    }

    [Fact]
    public async Task Draft_submit_inspect_approve_does_not_mutate_stock_or_wip()
    {
        var cases = CreateCaseService();
        var saved = await cases.SaveDraftAsync(GoodDraft());
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var submitted = await cases.SubmitAsync(Review(saved.Case!));
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);
        var started = await cases.StartInspectionAsync(Review(submitted.Case!));
        Assert.True(started.Succeeded, started.ErrorMessage);
        var inspected = await cases.SaveInspectionAsync(PassInspection(started.Case!));
        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(Review(inspected.Case!));
        Assert.True(review.Succeeded, review.ErrorMessage);

        _scope = Scope("approver");
        BindTenant();
        var approved = await cases.ApproveAsync(Review(review.Case!));
        Assert.True(approved.Succeeded, approved.ErrorMessage);
        Assert.Equal(QaCaseStatuses.Approved, approved.Case!.Status);
        Assert.Contains(approved.Case.Audit, x => x.EventType == QaAuditEvents.Approved);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(0, await db.IvBalLocs.CountAsync());
            Assert.Equal(0, await db.ProductionBalLots.CountAsync());
            Assert.Equal(0, await db.IvTrxBatches.CountAsync());
            Assert.Equal(0, await db.StockPostings.CountAsync());
        }
    }

    [Fact]
    public async Task Incoming_approve_is_record_only_without_grant_stock_or_vendor_return()
    {
        await SeedPoAsync("PO1", rel: 0, line: 1, item: "A100", qty: 100m);
        var cases = CreateCaseService();
        var saved = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.IncomingPreGrn,
            PoNo = "PO1",
            PoRelNo = 0,
            DeliveryNote = "DN-1",
            SupplierCode = "SUP01",
            Lines =
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "A100",
                    Uom = "EA",
                    Qty = 100m,
                    PoLineNo = 1
                }
            ]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.NotNull(saved.Case!.DeliveryInstanceId);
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
                    Result = QaInspectionResults.Conditional,
                    InspectedQty = 100m,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 85m },
                        new QaDispositionDto { Kind = QaDispositionKinds.Reject, Qty = 15m }
                    ]
                }
            ]
        });
        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(Review(inspected.Case!));
        _scope = Scope("approver");
        BindTenant();
        var approved = await cases.ApproveAsync(Review(review.Case!));
        Assert.True(approved.Succeeded, approved.ErrorMessage);
        Assert.Equal(85m, approved.Case!.AcceptedQty);
        Assert.Equal(15m, approved.Case.RejectedQty);
        Assert.Equal(85m, approved.Case.RemainingQty);
        Assert.Equal(0m, approved.Case.PostedQty);
        Assert.DoesNotContain(approved.Case.Audit, x => x.EventType == QaAuditEvents.GrantIssued);
        Assert.Equal(QaEligibilityNotes.IncomingPreGrn, approved.Case.EligibilityNote);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await db.QaReceiptGrants.CountAsync());
        Assert.Equal(0, await db.QaReceiptAllocations.CountAsync());
        Assert.Equal(0, await db.IvBalLocs.CountAsync());
        Assert.Equal(0, await db.IvTrxBatches.CountAsync());
        Assert.Equal(0, await db.PoCdns.CountAsync());
    }

    [Fact]
    public async Task Fg_staging_approve_is_record_only_without_grant_stock_or_padj()
    {
        var lotId = await SeedFgLotAsync(10m);
        var cases = CreateCaseService();
        var saved = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.FgStagingLot,
            WorkOrderNo = "WO-FG",
            ProductionBalLotId = lotId,
            Lines =
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "FG1",
                    Uom = "EA",
                    Qty = 10m,
                    LotNo = "PROD-1"
                }
            ]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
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
                    Result = QaInspectionResults.Conditional,
                    InspectedQty = 10m,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 8m },
                        new QaDispositionDto { Kind = QaDispositionKinds.Reject, Qty = 2m }
                    ]
                }
            ]
        });
        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(Review(inspected.Case!));
        _scope = Scope("approver");
        BindTenant();
        var approved = await cases.ApproveAsync(Review(review.Case!));
        Assert.True(approved.Succeeded, approved.ErrorMessage);
        Assert.Equal(8m, approved.Case!.AcceptedQty);
        Assert.Equal(2m, approved.Case.RejectedQty);
        Assert.Equal(8m, approved.Case.RemainingQty);
        Assert.Equal(0m, approved.Case.PostedQty);
        Assert.DoesNotContain(approved.Case.Audit, x => x.EventType == QaAuditEvents.GrantIssued);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await db.QaFgGrants.CountAsync());
        Assert.Equal(0, await db.QaFgAllocations.CountAsync());
        var lot = await db.ProductionBalLots.SingleAsync();
        Assert.Equal(10m, lot.BaseQty);
        Assert.Equal(0, await db.IvBalLocs.CountAsync());
    }

    [Fact]
    public async Task Inspector_cannot_approve_when_separation_is_on()
    {
        await CreatePolicyService().SaveAsync(new QaPolicySaveCommand { InspectorApproverSeparation = true });
        var cases = CreateCaseService();
        var saved = await cases.SaveDraftAsync(GoodDraft());
        var submitted = await cases.SubmitAsync(Review(saved.Case!));
        var started = await cases.StartInspectionAsync(Review(submitted.Case!));
        var inspected = await cases.SaveInspectionAsync(PassInspection(started.Case!));
        var review = await cases.SubmitForReviewAsync(Review(inspected.Case!));
        var approved = await cases.ApproveAsync(Review(review.Case!));
        Assert.False(approved.Succeeded);
        Assert.Contains("inspector cannot approve", approved.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Incoming_draft_requires_po_or_delivery_note()
    {
        var result = await CreateCaseService().SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.IncomingPreGrn,
            Lines =
            [
                new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "RM1", Uom = "PCS", Qty = 1m }
            ]
        });
        Assert.False(result.Succeeded);
        Assert.Contains("delivery note", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Inspection_rejects_disposition_that_does_not_balance()
    {
        var cases = CreateCaseService();
        var saved = await cases.SaveDraftAsync(GoodDraft());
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
                    Result = QaInspectionResults.Fail,
                    InspectedQty = 5m,
                    Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Reject, Qty = 1m }]
                }
            ]
        });
        Assert.False(inspected.Succeeded);
        Assert.Contains("equal the inspected quantity", inspected.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Access_is_denied_without_permission()
    {
        _access.Reset();
        _access
            .Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var result = await CreateCaseService().SearchAsync(new QaListQuery());
        Assert.False(result.Succeeded);
        Assert.Equal("Not authorized.", result.ErrorMessage);
    }

    private IQaPolicyService CreatePolicyService() =>
        new QaPolicyService(_factory, _tenant.Object, _access.Object);

    private IQaCaseService CreateCaseService() =>
        new QaCaseService(_factory, _tenant.Object, _access.Object, new RunningNumberService());

    private void BindTenant()
    {
        _tenant.Setup(x => x.TryCompanyScope()).Returns(_scope);
        _tenant.Setup(x => x.TryBranchScope()).Returns(_scope);
        _tenant.Setup(x => x.TryWriteScope()).Returns(_scope);
    }

    private static InventoryTenantScope Scope(string user) => new()
    {
        CompanyCode = "DEMO",
        BranchCode = "HQ",
        UserId = user
    };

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
            VendCode = "SUP01",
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

    private async Task<long> SeedFgLotAsync(decimal qty)
    {
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        var location = new ProductionLocation
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Code = "FG",
            Description = "FG staging"
        };
        db.ProductionLocations.Add(location);
        await db.SaveChangesAsync();
        var lot = new ProductionBalLot
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Kind = ProductionBalLotKinds.Wip,
            ItemCode = "FG1",
            Qty = qty,
            Uom = "EA",
            BaseQty = qty,
            BaseUom = "EA",
            ConversionFactorToBase = 1m,
            WorkOrderId = 1,
            WorkOrderNo = "WO-FG",
            WarehouseCode = "MAIN",
            LocationCode = "SITE",
            LotNo = "PROD-1",
            BalanceStage = "FG_STAGING",
            ProductionLocationId = location.Id,
            StockStatusCode = "AVAILABLE",
            OriginType = "PRODUCED"
        };
        db.ProductionBalLots.Add(lot);
        await db.SaveChangesAsync();
        return lot.Uid;
    }

    private static QaCaseSaveCommand GoodDraft() => new()
    {
        CaseDate = DateTime.Today,
        SourceType = QaSourceTypes.IncomingPreGrn,
        DeliveryNote = "DN-TEST",
        SourceDocNo = "DN-TEST",
        Lines =
        [
            new QaCaseLineSaveCommand
            {
                LineNo = 1,
                ItemCode = "FG1",
                ItemName = "Finished",
                Uom = "PCS",
                Qty = 5m
            }
        ]
    };

    private static QaReviewCommand Review(QaCaseDto value) => new()
    {
        CaseNo = value.CaseNo,
        RowVersion = value.RowVersion
    };

    private static QaInspectionSaveCommand PassInspection(QaCaseDto value) => new()
    {
        CaseNo = value.CaseNo,
        RowVersion = value.RowVersion,
        Lines =
        [
            new QaInspectionLineCommand
            {
                LineNo = 1,
                Result = QaInspectionResults.Pass,
                InspectedQty = 5m,
                Dispositions =
                [
                    new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 5m }
                ]
            }
        ]
    };
}
