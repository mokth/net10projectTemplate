using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Quality;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Tests.Infrastructure.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Quality;

[Trait(TestCategories.Name, TestCategories.Quality)]
public class QaWorkflowRedesignTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly Mock<IInventoryTenantContext> _tenant = new();
    private readonly Mock<IAccessRightService> _access = new();
    private InventoryTenantScope _scope = Scope("DEMO", "HQ", "inspector1");

    public QaWorkflowRedesignTests()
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
        AllowAllPermissions();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task CreateAndSubmitAsync_creates_submitted_case_atomically_and_checks_permissions()
    {
        var cases = CreateCaseService();

        // Missing Submit permission must fail
        _access.Reset();
        _access.Setup(x => x.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Add, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _access.Setup(x => x.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Submit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var denied = await cases.CreateAndSubmitAsync(IncomingCommand("DN-100", 10m));
        Assert.False(denied.Succeeded);
        Assert.Equal("Not authorized.", denied.ErrorMessage);

        // With Add + Submit permission, creates directly in SUBMITTED with CREATED + SUBMITTED audit
        AllowAllPermissions();
        var created = await cases.CreateAndSubmitAsync(IncomingCommand("DN-100", 10m, remarks: "Urgent lot"));
        Assert.True(created.Succeeded, created.ErrorMessage);
        Assert.Equal(QaCaseStatuses.Submitted, created.Case!.Status);
        Assert.Equal("inspector1", created.Case.SubmittedBy);
        Assert.Equal("Urgent lot", created.Case.Remarks);
        Assert.Contains(created.Case.Audit, x => x.EventType == QaAuditEvents.Created);
        Assert.Contains(created.Case.Audit, x => x.EventType == QaAuditEvents.Submitted);
    }

    [Fact]
    public async Task CompleteInspectionAsync_succeeds_with_edit_and_submit_when_separation_off_and_mutates_no_stock()
    {
        await SeedPileAsync(50m);
        var before = await SnapshotStockAsync();

        var cases = CreateCaseService();
        var created = await cases.CreateAndSubmitAsync(IncomingCommand("DN-200", 10m));
        Assert.True(created.Succeeded, created.ErrorMessage);

        // Inspector has Edit + Submit ONLY (no Approve permission) — allowed when Separate Approval is OFF (default)
        _access.Reset();
        _access.Setup(x => x.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Edit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _access.Setup(x => x.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Submit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _access.Setup(x => x.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Approve, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _access.Setup(x => x.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Reject, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var completed = await cases.CompleteInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = created.Case!.CaseNo,
            RowVersion = created.Case.RowVersion,
            Lines =
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = QaInspectionResults.Conditional,
                    InspectedQty = 10m,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 7m },
                        new QaDispositionDto { Kind = QaDispositionKinds.Reject, Qty = 3m }
                    ]
                }
            ]
        });

        Assert.True(completed.Succeeded, completed.ErrorMessage);
        Assert.Equal(QaCaseStatuses.Approved, completed.Case!.Status);
        Assert.Equal(7m, completed.Case.AcceptedQty);
        Assert.Equal(3m, completed.Case.RejectedQty);
        Assert.Contains(completed.Case.Actions, x => x.ActionType == QaActionTypes.Reject && x.Qty == 3m);
        Assert.Contains(completed.Case.Audit, x => x.EventType == QaAuditEvents.Inspected);
        Assert.Contains(completed.Case.Audit, x => x.EventType == QaAuditEvents.Approved);

        var after = await SnapshotStockAsync();
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task CompleteInspectionAsync_is_blocked_when_separate_approval_is_on()
    {
        await CreatePolicyService().SaveAsync(new QaPolicySaveCommand { InspectorApproverSeparation = true });
        var cases = CreateCaseService();
        var created = await cases.CreateAndSubmitAsync(IncomingCommand("DN-300", 5m));
        Assert.True(created.Succeeded, created.ErrorMessage);

        var blocked = await cases.CompleteInspectionAsync(PassInspectionCommand(created.Case!, 5m));
        Assert.False(blocked.Succeeded);
        Assert.Contains("Separate QC approval is required", blocked.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SaveInspectionAndSubmitForReviewAsync_validates_full_qty_and_transitions_atomically()
    {
        var cases = CreateCaseService();
        var created = await cases.CreateAndSubmitAsync(IncomingCommand("DN-400", 10m));
        Assert.True(created.Succeeded, created.ErrorMessage);

        // Partial evaluated qty must fail
        var partial = await cases.SaveInspectionAndSubmitForReviewAsync(new QaInspectionSaveCommand
        {
            CaseNo = created.Case!.CaseNo,
            RowVersion = created.Case.RowVersion,
            Lines =
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = QaInspectionResults.Pass,
                    InspectedQty = 6m,
                    Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 6m }]
                }
            ]
        });
        Assert.False(partial.Succeeded);
        Assert.Equal(QaCaseMessages.InspectFullQuantity, partial.ErrorMessage);

        // Full evaluated qty succeeds and transitions straight to PENDING_REVIEW
        var submitted = await cases.SaveInspectionAndSubmitForReviewAsync(PassInspectionCommand(created.Case, 10m));
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);
        Assert.Equal(QaCaseStatuses.PendingReview, submitted.Case!.Status);
        Assert.Contains(submitted.Case.Audit, x => x.EventType == QaAuditEvents.Inspected);
        Assert.Contains(submitted.Case.Audit, x => x.EventType == QaAuditEvents.ReviewSubmitted);
    }

    [Fact]
    public async Task Withdraw_and_ReturnToInspector_enforce_status_reason_sod_and_rowversion()
    {
        await CreatePolicyService().SaveAsync(new QaPolicySaveCommand { InspectorApproverSeparation = true });
        var cases = CreateCaseService();
        var created = await cases.CreateAndSubmitAsync(IncomingCommand("DN-500", 8m));
        var pending = await cases.SaveInspectionAndSubmitForReviewAsync(PassInspectionCommand(created.Case!, 8m));
        Assert.True(pending.Succeeded, pending.ErrorMessage);

        // Inspector withdraws back to IN_INSPECTION
        var withdrawn = await cases.WithdrawForInspectionAsync(new QaReviewCommand
        {
            CaseNo = pending.Case!.CaseNo,
            RowVersion = pending.Case.RowVersion
        });
        Assert.True(withdrawn.Succeeded, withdrawn.ErrorMessage);
        Assert.Equal(QaCaseStatuses.InInspection, withdrawn.Case!.Status);
        Assert.Contains(withdrawn.Case.Audit, x => x.EventType == QaAuditEvents.Withdrawn);

        // Re-submit for approval
        var pending2 = await cases.SaveInspectionAndSubmitForReviewAsync(PassInspectionCommand(withdrawn.Case, 8m));
        Assert.True(pending2.Succeeded, pending2.ErrorMessage);

        // Inspector cannot ReturnToInspector when SoD is ON
        var selfReturn = await cases.ReturnToInspectorAsync(new QaReviewCommand
        {
            CaseNo = pending2.Case!.CaseNo,
            RowVersion = pending2.Case.RowVersion,
            Remarks = "Self return"
        });
        Assert.False(selfReturn.Succeeded);
        Assert.Contains("inspector cannot return", selfReturn.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // Different reviewer must provide a reason
        _scope = Scope("DEMO", "HQ", "reviewer1");
        BindTenant();
        var missingReason = await cases.ReturnToInspectorAsync(new QaReviewCommand
        {
            CaseNo = pending2.Case.CaseNo,
            RowVersion = pending2.Case.RowVersion,
            Remarks = "   "
        });
        Assert.False(missingReason.Succeeded);
        Assert.Contains("reason", missingReason.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // Different reviewer returns with reason -> back to IN_INSPECTION
        var returned = await cases.ReturnToInspectorAsync(new QaReviewCommand
        {
            CaseNo = pending2.Case.CaseNo,
            RowVersion = pending2.Case.RowVersion,
            Remarks = "Please recheck lot label."
        });
        Assert.True(returned.Succeeded, returned.ErrorMessage);
        Assert.Equal(QaCaseStatuses.InInspection, returned.Case!.Status);
        Assert.Equal("Please recheck lot label.", returned.Case.ReviewRemarks);
        Assert.Contains(returned.Case.Audit, x => x.EventType == QaAuditEvents.ReturnedToInspector);
    }

    [Fact]
    public async Task ListBySource_and_ListByLots_enforce_tenant_isolation_and_return_dispositions_and_line_ids()
    {
        var (batchId, lineId) = await SeedPostedGrnAsync(batchNo: 5001, qty: 20m);
        var lotId = await SeedFgLotAsync(qty: 12m);
        var cases = CreateCaseService();

        var grnQa = await cases.CreateAndSubmitAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.PostedGrn,
            SourceDocType = IvTrxTypes.GoodsReceive,
            SourceDocNo = "5001",
            SourceHeaderId = batchId,
            Remarks = "Check carton seals",
            Lines =
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "A100",
                    Uom = "EA",
                    Qty = 20m,
                    SourceLineId = lineId
                }
            ]
        });
        Assert.True(grnQa.Succeeded, grnQa.ErrorMessage);
        var grnDone = await cases.CompleteInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = grnQa.Case!.CaseNo,
            RowVersion = grnQa.Case.RowVersion,
            Lines =
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = QaInspectionResults.Conditional,
                    InspectedQty = 20m,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 16m },
                        new QaDispositionDto { Kind = QaDispositionKinds.Reject, Qty = 4m }
                    ]
                }
            ]
        });
        Assert.True(grnDone.Succeeded, grnDone.ErrorMessage);

        var fgQa = await cases.CreateAndSubmitAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.FgStagingLot,
            WorkOrderNo = "WO-9",
            ProductionBalLotId = lotId,
            Lines =
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "FG1",
                    Uom = "EA",
                    Qty = 12m,
                    LotNo = "FG-LOT-1"
                }
            ]
        });
        Assert.True(fgQa.Succeeded, fgQa.ErrorMessage);

        var byGrn = await cases.ListBySourceAsync(QaSourceTypes.PostedGrn, batchId);
        Assert.True(byGrn.Succeeded, byGrn.ErrorMessage);
        var grnRow = Assert.Single(byGrn.ListPage!.Rows);
        Assert.Equal(grnQa.Case.CaseNo, grnRow.CaseNo);
        Assert.Equal(16m, grnRow.AcceptedQty);
        Assert.Equal(4m, grnRow.RejectedQty);
        Assert.Equal("Check carton seals", grnRow.Remarks);
        Assert.Contains(lineId, grnRow.SourceLineIds);

        var byLot = await cases.ListByLotsAsync(QaSourceTypes.FgStagingLot, [lotId]);
        Assert.True(byLot.Succeeded, byLot.ErrorMessage);
        var fgRow = Assert.Single(byLot.ListPage!.Rows);
        Assert.Equal(fgQa.Case!.CaseNo, fgRow.CaseNo);
        Assert.Equal(lotId, fgRow.ProductionBalLotId);

        // Multi-status SearchAsync queue filter
        var toInspect = await cases.SearchAsync(new QaListQuery
        {
            Statuses = [QaCaseStatuses.Submitted, QaCaseStatuses.InInspection]
        });
        Assert.True(toInspect.Succeeded, toInspect.ErrorMessage);
        Assert.Single(toInspect.ListPage!.Rows);
        Assert.Equal(fgQa.Case.CaseNo, toInspect.ListPage.Rows[0].CaseNo);

        // Tenant isolation: another branch must see 0 rows
        _scope = Scope("DEMO", "BR2", "inspector1");
        BindTenant();
        var otherBranch = await cases.ListBySourceAsync(QaSourceTypes.PostedGrn, batchId);
        Assert.True(otherBranch.Succeeded, otherBranch.ErrorMessage);
        Assert.Empty(otherBranch.ListPage!.Rows);
    }

    [Fact]
    public async Task ListBySource_returns_empty_gracefully_when_qa_schema_not_installed()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF;");
            foreach (var table in QaSchemaReadiness.AllowlistedTables.Reverse())
            {
                await db.Database.ExecuteSqlRawAsync($"DROP TABLE IF EXISTS {table};");
            }
        }

        var result = await CreateCaseService().ListBySourceAsync(QaSourceTypes.PostedGrn, 1);
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Empty(result.ListPage!.Rows);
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

    private void AllowAllPermissions()
    {
        _access.Reset();
        _access
            .Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    private static InventoryTenantScope Scope(string company, string branch, string user) => new()
    {
        CompanyCode = company,
        BranchCode = branch,
        UserId = user
    };

    private static QaCaseSaveCommand IncomingCommand(string dn, decimal qty, string? remarks = null) => new()
    {
        CaseDate = DateTime.Today,
        SourceType = QaSourceTypes.IncomingPreGrn,
        DeliveryNote = dn,
        SourceDocNo = dn,
        Remarks = remarks,
        Lines =
        [
            new QaCaseLineSaveCommand
            {
                LineNo = 1,
                ItemCode = "RM1",
                Uom = "PCS",
                Qty = qty
            }
        ]
    };

    private static QaInspectionSaveCommand PassInspectionCommand(QaCaseDto value, decimal qty) => new()
    {
        CaseNo = value.CaseNo,
        RowVersion = value.RowVersion,
        Lines =
        [
            new QaInspectionLineCommand
            {
                LineNo = 1,
                Result = QaInspectionResults.Pass,
                InspectedQty = qty,
                Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = qty }]
            }
        ]
    };

    private async Task<(int BatchId, int LineId)> SeedPostedGrnAsync(int batchNo, decimal qty)
    {
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        var batch = new IvTrxBatch
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = batchNo,
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDtTime = DateTime.Today,
            BatchStatus = IvBatchStatuses.Posted,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester"
        };
        var detail = new IvTrxBatchDetail
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Batch = batch,
            BatchNo = batchNo,
            TrxLineNo = 1,
            TrxType = IvTrxTypes.GoodsReceive,
            ICode = "A100",
            IDesc = "Test Item",
            ToPurUom = "EA",
            ToPurQty = qty,
            ToStdUom = "EA",
            ToStdQty = qty,
            ToWarehouse = "MAIN",
            ToLocation = "BIN1",
            ToLotNo = "LOT-1",
            IStatus = IvItemStatuses.Active
        };
        batch.Details.Add(detail);
        db.IvTrxBatches.Add(batch);
        await db.SaveChangesAsync();
        return (batch.Id, detail.Id);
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
            WorkOrderNo = "WO-9",
            WarehouseCode = "MAIN",
            LocationCode = "SITE",
            LotNo = "FG-LOT-1",
            BalanceStage = "FG_STAGING",
            ProductionLocationId = location.Id,
            StockStatusCode = "AVAILABLE",
            OriginType = "PRODUCED"
        };
        db.ProductionBalLots.Add(lot);
        await db.SaveChangesAsync();
        return lot.Uid;
    }

    private async Task SeedPileAsync(decimal qty)
    {
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        db.IvBalLocs.Add(new IvBalLoc
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            ICode = "RM1",
            WhCode = "MAIN",
            LocCode = "BIN1",
            LotNo = "LOT-1",
            IStatus = IvItemStatuses.Active,
            StdQty = qty,
            StdUom = "PCS",
            TransDate = DateTime.Today
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task CompleteInspectionAsync_issues_fg_grant_and_physical_hold_when_company_qa_is_enabled()
    {
        var enabled = await CreatePolicyService().SaveAsync(new QaPolicySaveCommand
        {
            Enabled = true,
            InspectorApproverSeparation = false
        });
        Assert.True(enabled.Succeeded, enabled.ErrorMessage);

        var cases = new QaCaseService(
            _factory,
            _tenant.Object,
            _access.Object,
            new RunningNumberService(),
            new BranchStockTransactionLock(),
            logicalHolds: new QaLogicalHoldAuthorizationService(),
            physicalHolds: new QaPhysicalHoldAuthorizationService());

        // 1. 1-click FG staging completion issues base-UOM QaFgGrant
        var fgLotId = await SeedFgLotAsync(10m);
        var fgCase = await cases.CreateAndSubmitAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.FgStagingLot,
            WorkOrderNo = "WO-9",
            ProductionBalLotId = fgLotId,
            Lines =
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "FG1",
                    Uom = "EA",
                    Qty = 10m,
                    LotNo = "FG-LOT-1"
                }
            ]
        });
        Assert.True(fgCase.Succeeded, fgCase.ErrorMessage);

        var fgCompleted = await cases.CompleteInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = fgCase.Case!.CaseNo,
            RowVersion = fgCase.Case.RowVersion,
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
        Assert.True(fgCompleted.Succeeded, fgCompleted.ErrorMessage);
        Assert.Equal(QaCaseStatuses.Approved, fgCompleted.Case!.Status);
        Assert.Equal(QaEligibilityNotes.FgGrant, fgCompleted.Case.EligibilityNote);

        // 2. 1-click InventoryStock completion places active QaPhysicalHold without mutating stock
        await SeedPileAsync(50m);
        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            pileId = (await db.IvBalLocs.SingleAsync()).Id;
        }

        var holdCase = await cases.CreateAndSubmitAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.InventoryStock,
            SourceDocNo = pileId.ToString(),
            Lines =
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "RM1",
                    Uom = "PCS",
                    Qty = 50m,
                    WarehouseCode = "MAIN",
                    LocationCode = "BIN1",
                    LotNo = "LOT-1",
                    ItemStatus = IvItemStatuses.Active
                }
            ]
        });
        Assert.True(holdCase.Succeeded, holdCase.ErrorMessage);

        var holdCompleted = await cases.CompleteInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = holdCase.Case!.CaseNo,
            RowVersion = holdCase.Case.RowVersion,
            Lines =
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = QaInspectionResults.Conditional,
                    InspectedQty = 50m,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 35m },
                        new QaDispositionDto { Kind = QaDispositionKinds.Hold, Qty = 15m }
                    ]
                }
            ]
        });
        Assert.True(holdCompleted.Succeeded, holdCompleted.ErrorMessage);
        Assert.Equal(15m, holdCompleted.Case!.PhysicalHeldQty);

        await using var verify = await _factory.CreateDbContextAsync();
        var grant = Assert.Single(await verify.QaFgGrants.ToListAsync());
        Assert.Equal(8m, grant.AcceptedQty);
        var hold = Assert.Single(await verify.QaPhysicalHolds.ToListAsync());
        Assert.Equal(15m, hold.ReservedBaseQty);
        Assert.Equal(QaLogicalHoldStatuses.Active, hold.Status);
    }

    private async Task<(int BalCount, decimal BalQty, int HistCount, int BatchCount, int CostCount, int WipCount, int MoveCount)> SnapshotStockAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return (
            await db.IvBalLocs.CountAsync(),
            await db.IvBalLocs.SumAsync(x => (decimal?)x.StdQty) ?? 0m,
            await db.IvTrxHistories.CountAsync(),
            await db.IvTrxBatches.CountAsync(),
            await db.StockCostStates.CountAsync(),
            await db.ProductionBalLots.CountAsync(),
            await db.ProductionBalLotMovements.CountAsync());
    }
}
