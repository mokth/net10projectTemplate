using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Quality;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Tests.Infrastructure.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Quality;

[Trait(TestCategories.Name, TestCategories.Quality)]
public class QaPerTransactionAndPeriodLockTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly Mock<IInventoryTenantContext> _tenant = new();
    private readonly Mock<IAccessRightService> _access = new();
    private InventoryTenantScope _scope = Scope("DEMO", "HQ", "qcuser");

    public QaPerTransactionAndPeriodLockTests()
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
    public async Task Policy_save_grn_only_persists_exact_flags_and_reports_source_awareness()
    {
        var policies = CreatePolicyService();

        var saved = await policies.SaveAsync(new QaPolicySaveCommand
        {
            Enabled = true,
            IncomingInspectionEnabled = true,
            FinalFgInspectionEnabled = false,
            NonGoodEnabled = false,
            LogicalHoldEnabled = false,
            PhysicalHoldEnabled = false
        });

        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.NotNull(saved.Policy);
        Assert.True(saved.Policy!.Enabled);
        Assert.True(saved.Policy.IncomingInspectionEnabled);
        Assert.False(saved.Policy.FinalFgInspectionEnabled);
        Assert.False(saved.Policy.NonGoodEnabled);
        Assert.False(saved.Policy.LogicalHoldEnabled);
        Assert.False(saved.Policy.PhysicalHoldEnabled);
        Assert.Equal(1, saved.Policy.ActiveGateCount);
        Assert.True(saved.Policy.IsControlActiveForSource(QaSourceTypes.IncomingPreGrn));
        Assert.False(saved.Policy.IsControlActiveForSource(QaSourceTypes.FgStagingLot));
        Assert.False(saved.Policy.IsControlActiveForSource(QaSourceTypes.PostedGrn));
        Assert.False(saved.Policy.IsControlActiveForSource(QaSourceTypes.ProductionWipLot));
        Assert.False(saved.Policy.IsControlActiveForSource(QaSourceTypes.ProductionOutputNonGood));
    }

    [Fact]
    public async Task Policy_save_wip_only_and_unchecking_last_switch_turns_all_off_even_with_stale_enabled()
    {
        var policies = CreatePolicyService();

        var wipOnly = await policies.SaveAsync(new QaPolicySaveCommand
        {
            Enabled = true,
            IncomingInspectionEnabled = false,
            FinalFgInspectionEnabled = false,
            NonGoodEnabled = false,
            LogicalHoldEnabled = true,
            PhysicalHoldEnabled = false
        });

        Assert.True(wipOnly.Succeeded, wipOnly.ErrorMessage);
        Assert.True(wipOnly.Policy!.Enabled);
        Assert.True(wipOnly.Policy.LogicalHoldEnabled);
        Assert.False(wipOnly.Policy.IncomingInspectionEnabled);
        Assert.False(wipOnly.Policy.FinalFgInspectionEnabled);
        Assert.False(wipOnly.Policy.NonGoodEnabled);
        Assert.False(wipOnly.Policy.PhysicalHoldEnabled);

        // Unchecking the last switch with all 5 explicit false must turn QA completely OFF even if Enabled=true is stale.
        var allOff = await policies.SaveAsync(new QaPolicySaveCommand
        {
            Enabled = true,
            IncomingInspectionEnabled = false,
            FinalFgInspectionEnabled = false,
            NonGoodEnabled = false,
            LogicalHoldEnabled = false,
            PhysicalHoldEnabled = false,
            RowVersion = wipOnly.Policy.RowVersion
        });

        Assert.True(allOff.Succeeded, allOff.ErrorMessage);
        Assert.False(allOff.Policy!.Enabled);
        Assert.Equal(0, allOff.Policy.ActiveGateCount);
        Assert.False(allOff.Policy.LogicalHoldEnabled);
    }

    [Fact]
    public async Task Policy_save_legacy_enabled_true_without_individual_flags_enables_all_five_gates()
    {
        var policies = CreatePolicyService();

        var allOn = await policies.SaveAsync(new QaPolicySaveCommand { Enabled = true });
        Assert.True(allOn.Succeeded, allOn.ErrorMessage);
        Assert.True(allOn.Policy!.Enabled);
        Assert.True(allOn.Policy.IncomingInspectionEnabled);
        Assert.True(allOn.Policy.FinalFgInspectionEnabled);
        Assert.True(allOn.Policy.NonGoodEnabled);
        Assert.True(allOn.Policy.LogicalHoldEnabled);
        Assert.True(allOn.Policy.PhysicalHoldEnabled);
        Assert.Equal(5, allOn.Policy.ActiveGateCount);
    }

    [Fact]
    public async Task Policy_turn_off_obligations_are_scoped_per_gate()
    {
        var policies = CreatePolicyService();
        var enabledAll = await policies.SaveAsync(new QaPolicySaveCommand { Enabled = true });
        Assert.True(enabledAll.Succeeded, enabledAll.ErrorMessage);

        // Seed a posted GRN receipt allocation (Incoming obligation ONLY).
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var qaCase = new QaCase
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CaseNo = "QC00000099",
                CaseDate = new DateTime(2026, 9, 10),
                Status = QaCaseStatuses.Approved,
                SourceType = QaSourceTypes.IncomingPreGrn,
                DeliveryInstanceId = Guid.NewGuid(),
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "qcuser"
            };
            var line = new QaCaseLine
            {
                Case = qaCase,
                LineNo = 1,
                ItemCode = "RM001",
                Uom = "PCS",
                Qty = 10m,
                InspectedQty = 10m,
                PoNo = "PO001",
                PoRelNo = 0,
                PoLineNo = 1
            };
            var grant = new QaReceiptGrant
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                Case = qaCase,
                CaseLine = line,
                DeliveryInstanceId = qaCase.DeliveryInstanceId.Value,
                LineKey = 1,
                PoNo = "PO001",
                PoRelNo = 0,
                PoLineNo = 1,
                ItemCode = "RM001",
                Uom = "PCS",
                AcceptedQty = 10m,
                PolicyVersion = 1,
                Status = "OPEN",
                ApprovedAtUtc = DateTime.UtcNow
            };
            grant.Allocations.Add(new QaReceiptAllocation
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                Grant = grant,
                BatchNo = 1001,
                BatchDetailId = 1,
                Qty = 5m,
                Status = QaReceiptAllocationStatuses.Posted,
                PostedAtUtc = DateTime.UtcNow
            });
            db.QaCases.Add(qaCase);
            db.QaReceiptGrants.Add(grant);
            await db.SaveChangesAsync();
        }

        // Turning OFF FinalFg (which has no allocations) while keeping Incoming ON must SUCCEED.
        var fgOff = await policies.SaveAsync(new QaPolicySaveCommand
        {
            Enabled = true,
            IncomingInspectionEnabled = true,
            FinalFgInspectionEnabled = false,
            NonGoodEnabled = true,
            LogicalHoldEnabled = true,
            PhysicalHoldEnabled = true,
            RowVersion = enabledAll.Policy!.RowVersion
        });
        Assert.True(fgOff.Succeeded, fgOff.ErrorMessage);
        Assert.True(fgOff.Policy!.IncomingInspectionEnabled);
        Assert.False(fgOff.Policy.FinalFgInspectionEnabled);

        // Turning OFF Incoming (which has a posted allocation) must be BLOCKED.
        var incomingOff = await policies.SaveAsync(new QaPolicySaveCommand
        {
            Enabled = true,
            IncomingInspectionEnabled = false,
            FinalFgInspectionEnabled = false,
            NonGoodEnabled = true,
            LogicalHoldEnabled = true,
            PhysicalHoldEnabled = true,
            RowVersion = fgOff.Policy.RowVersion
        });
        Assert.False(incomingOff.Succeeded);
        Assert.Contains("Incoming Goods Receipt", incomingOff.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(QaReadinessMessages.CannotTurnOffWithObligations, incomingOff.ErrorMessage!);
    }

    [Fact]
    public async Task GetEffectivePolicyAsync_allows_warehouse_clerk_without_quality_permissions()
    {
        var policies = CreatePolicyService();
        var saved = await policies.SaveAsync(new QaPolicySaveCommand
        {
            IncomingInspectionEnabled = true,
            FinalFgInspectionEnabled = false,
            NonGoodEnabled = false,
            LogicalHoldEnabled = false,
            PhysicalHoldEnabled = false
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);

        // Revoke ALL Quality menu permissions (simulating a warehouse GRN clerk).
        _access.Reset();
        _access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _access.Setup(x => x.CanAsync(MenuCodes.InventoryGoodsReceipt, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var adminGet = await policies.GetAsync();
        Assert.False(adminGet.Succeeded);

        var effective = await policies.GetEffectivePolicyAsync();
        Assert.True(effective.Succeeded, effective.ErrorMessage);
        Assert.NotNull(effective.Policy);
        Assert.True(effective.Policy!.IncomingInspectionEnabled);
        Assert.False(effective.Policy.FinalFgInspectionEnabled);
        Assert.Empty(effective.Policy.RowVersion);
    }

    [Fact]
    public async Task Closed_period_blocks_case_and_inspection_mutations_on_closed_case_date()
    {
        var augDate = new DateTime(2026, 8, 20);
        var cases = CreateCaseService();

        // Create two August cases before period closes: one Submitted, one Approved.
        var augSubmitted = await cases.CreateAndSubmitAsync(IncomingCommand("DN-AUG-1", 5m, augDate));
        Assert.True(augSubmitted.Succeeded, augSubmitted.ErrorMessage);

        var augApproved = await cases.CreateAndSubmitAsync(IncomingCommand("DN-AUG-2", 5m, augDate));
        Assert.True(augApproved.Succeeded, augApproved.ErrorMessage);
        var augCompleted = await cases.CompleteInspectionAsync(PassInspection(augApproved.Case!, 5m));
        Assert.True(augCompleted.Succeeded, augCompleted.ErrorMessage);

        // Close August 2026 inventory period for DEMO / HQ.
        await ClosePeriodAsync(new DateTime(2026, 8, 1), new DateTime(2026, 8, 31));

        // 1. New Draft or CreateAndSubmit dated in August must be blocked.
        var newDraftClosed = await cases.SaveDraftAsync(IncomingCommand("DN-AUG-NEW", 3m, augDate));
        Assert.False(newDraftClosed.Succeeded);
        Assert.Contains("closed", newDraftClosed.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        var newSubmitClosed = await cases.CreateAndSubmitAsync(IncomingCommand("DN-AUG-SUB", 3m, augDate));
        Assert.False(newSubmitClosed.Succeeded);
        Assert.Contains("closed", newSubmitClosed.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // 2. SaveInspection & CompleteInspection on August Submitted case must be blocked.
        var inspectClosed = await cases.SaveInspectionAsync(PassInspection(augSubmitted.Case!, 5m));
        Assert.False(inspectClosed.Succeeded);
        Assert.Contains("closed", inspectClosed.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        var completeClosed = await cases.CompleteInspectionAsync(PassInspection(augSubmitted.Case!, 5m));
        Assert.False(completeClosed.Succeeded);
        Assert.Contains("closed", completeClosed.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // 3. Reinspect on August Approved case must be blocked.
        var reinspectClosed = await cases.ReinspectAsync(new QaReviewCommand
        {
            CaseNo = augCompleted.Case!.CaseNo,
            RowVersion = augCompleted.Case.RowVersion,
            Remarks = "Trying to reopen closed August case"
        });
        Assert.False(reinspectClosed.Succeeded);
        Assert.Contains("closed", reinspectClosed.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Closed_period_preserves_month_end_escape_hatches_and_september_reinspect_of_august_grn()
    {
        var augDate = new DateTime(2026, 8, 25);
        var sepDate = new DateTime(2026, 9, 5);
        var cases = CreateCaseService();

        // 1. Seed an August Draft (to roll forward to September), an August Submitted (to cancel),
        //    an August Approved case with reject action (to complete follow-up + close),
        //    and an August Posted GRN batch inspected in September.
        var augDraft = await cases.SaveDraftAsync(IncomingCommand("DN-ROLL", 4m, augDate));
        Assert.True(augDraft.Succeeded, augDraft.ErrorMessage);

        var augSubmitted = await cases.CreateAndSubmitAsync(IncomingCommand("DN-ZOMBIE", 4m, augDate));
        Assert.True(augSubmitted.Succeeded, augSubmitted.ErrorMessage);

        var augWithReject = await cases.CreateAndSubmitAsync(IncomingCommand("DN-ACTION", 4m, augDate));
        Assert.True(augWithReject.Succeeded, augWithReject.ErrorMessage);
        var augRejectedDone = await cases.CompleteInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = augWithReject.Case!.CaseNo,
            RowVersion = augWithReject.Case.RowVersion,
            Lines =
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = QaInspectionResults.Conditional,
                    InspectedQty = 4m,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 3m },
                        new QaDispositionDto { Kind = QaDispositionKinds.Reject, Qty = 1m }
                    ]
                }
            ]
        });
        Assert.True(augRejectedDone.Succeeded, augRejectedDone.ErrorMessage);

        // Seed an August posted GRN batch and create a September QA case against it.
        var grnBatchId = await SeedPostedGrnAsync(augDate, batchNo: 6001);
        var sepGrnCase = await cases.CreateAndSubmitAsync(new QaCaseSaveCommand
        {
            CaseDate = sepDate,
            SourceType = QaSourceTypes.PostedGrn,
            SourceDocType = IvTrxTypes.GoodsReceive,
            SourceDocNo = "6001",
            SourceHeaderId = grnBatchId,
            Lines =
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "RM001",
                    Uom = "PCS",
                    Qty = 3m,
                    WarehouseCode = "WH1",
                    SourceLineId = 1
                }
            ]
        });
        Assert.True(sepGrnCase.Succeeded, sepGrnCase.ErrorMessage);
        var sepGrnApproved = await cases.CompleteInspectionAsync(PassInspection(sepGrnCase.Case!, 3m));
        Assert.True(sepGrnApproved.Succeeded, sepGrnApproved.ErrorMessage);

        // Now close August 2026!
        await ClosePeriodAsync(new DateTime(2026, 8, 1), new DateTime(2026, 8, 31));

        // Escape hatch A: Roll August Draft's CaseDate forward to September -> ALLOWED.
        var rolledCmd = IncomingCommand("DN-ROLL", 4m, sepDate);
        var rolled = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseNo = augDraft.Case!.CaseNo,
            RowVersion = augDraft.Case.RowVersion,
            CaseDate = sepDate,
            SourceType = rolledCmd.SourceType,
            DeliveryNote = rolledCmd.DeliveryNote,
            Lines = rolledCmd.Lines
        });
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        Assert.Equal(sepDate, rolled.Case!.CaseDate.Date);

        // Escape hatch B: Cancel August non-finalized Submitted case -> ALLOWED.
        var cancelled = await cases.CancelAsync(new QaReviewCommand
        {
            CaseNo = augSubmitted.Case!.CaseNo,
            RowVersion = augSubmitted.Case.RowVersion,
            Remarks = "Cancelled after month-end"
        });
        Assert.True(cancelled.Succeeded, cancelled.ErrorMessage);
        Assert.Equal(QaCaseStatuses.Cancelled, cancelled.Case!.Status);

        // Escape hatch C: Complete follow-up action and Close August Approved case in September -> ALLOWED.
        var actionNo = augRejectedDone.Case!.Actions.Single().ActionNo;
        var doneAction = await cases.CompleteActionAsync(new QaActionUpdateCommand
        {
            CaseNo = augRejectedDone.Case.CaseNo,
            RowVersion = augRejectedDone.Case.RowVersion,
            ActionNo = actionNo,
            CompletionEvidence = "Vendor return posted in September"
        });
        Assert.True(doneAction.Succeeded, doneAction.ErrorMessage);

        var closedCase = await cases.CloseAsync(new QaReviewCommand
        {
            CaseNo = doneAction.Case!.CaseNo,
            RowVersion = doneAction.Case.RowVersion
        });
        Assert.True(closedCase.Succeeded, closedCase.ErrorMessage);
        Assert.Equal(QaCaseStatuses.Closed, closedCase.Case!.Status);

        // Escape hatch D: Reinspect September QA case linked to August GRN -> ALLOWED (anchored strictly on CaseDate).
        var sepReinspect = await cases.ReinspectAsync(new QaReviewCommand
        {
            CaseNo = sepGrnApproved.Case!.CaseNo,
            RowVersion = sepGrnApproved.Case.RowVersion,
            Remarks = "Re-check in September open period"
        });
        Assert.True(sepReinspect.Succeeded, sepReinspect.ErrorMessage);
        Assert.Equal(QaCaseStatuses.InInspection, sepReinspect.Case!.Status);
    }

    [Fact]
    public async Task Reinspect_is_blocked_when_followup_action_is_in_progress_or_done()
    {
        var cases = CreateCaseService();
        var created = await cases.CreateAndSubmitAsync(IncomingCommand("DN-ACT-LOCK", 3m, new DateTime(2026, 9, 10)));
        Assert.True(created.Succeeded, created.ErrorMessage);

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
                    InspectedQty = 3m,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 2m },
                        new QaDispositionDto { Kind = QaDispositionKinds.Reject, Qty = 1m }
                    ]
                }
            ]
        });
        Assert.True(completed.Succeeded, completed.ErrorMessage);
        var actionNo = completed.Case!.Actions.Single().ActionNo;

        // Start follow-up action -> IN_PROGRESS must block Reinspect (verified via fresh service/DbContext call).
        var started = await cases.StartActionAsync(new QaActionUpdateCommand
        {
            CaseNo = completed.Case.CaseNo,
            RowVersion = completed.Case.RowVersion,
            ActionNo = actionNo
        });
        Assert.True(started.Succeeded, started.ErrorMessage);

        var blockedInProgress = await CreateCaseService().ReinspectAsync(new QaReviewCommand
        {
            CaseNo = started.Case!.CaseNo,
            RowVersion = started.Case.RowVersion,
            Remarks = "Should fail while action in progress"
        });
        Assert.False(blockedInProgress.Succeeded);
        Assert.Contains("follow-up actions", blockedInProgress.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // Complete follow-up action -> DONE must also block Reinspect.
        var finished = await cases.CompleteActionAsync(new QaActionUpdateCommand
        {
            CaseNo = started.Case.CaseNo,
            RowVersion = started.Case.RowVersion,
            ActionNo = actionNo,
            CompletionEvidence = "Scrapped 1 pc"
        });
        Assert.True(finished.Succeeded, finished.ErrorMessage);

        var blockedDone = await CreateCaseService().ReinspectAsync(new QaReviewCommand
        {
            CaseNo = finished.Case!.CaseNo,
            RowVersion = finished.Case.RowVersion,
            Remarks = "Should fail once action done"
        });
        Assert.False(blockedDone.Succeeded);
        Assert.Contains("follow-up actions", blockedDone.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    private IQaPolicyService CreatePolicyService() =>
        new QaPolicyService(_factory, _tenant.Object, _access.Object);

    private IQaCaseService CreateCaseService() =>
        new QaCaseService(_factory, _tenant.Object, _access.Object, new RunningNumberService());

    private async Task ClosePeriodAsync(DateTime from, DateTime to)
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            PeriodFrom = from.Date,
            PeriodTo = to.Date,
            Status = IvPeriodCloseStatuses.Closed,
            ClosedBy = "admin",
            ClosedOn = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private async Task<int> SeedPostedGrnAsync(DateTime trxDate, int batchNo)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var batch = new IvTrxBatch
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = batchNo,
            TrxType = IvTrxTypes.GoodsReceive,
            BatchStatus = IvBatchStatuses.Posted,
            TrxDtTime = trxDate.Date,
            RefNo = $"GR{batchNo}",
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "clerk"
        };
        db.IvTrxBatches.Add(batch);
        await db.SaveChangesAsync();

        db.IvTrxBatchDetails.Add(new IvTrxBatchDetail
        {
            BatchId = batch.Id,
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = batchNo,
            TrxLineNo = 1,
            TrxType = IvTrxTypes.GoodsReceive,
            ICode = "RM001",
            IDesc = "Raw mat 001",
            ToWarehouse = "WH1",
            ToPurQty = 3m,
            ToStdQty = 3m,
            ToStdUom = "PCS",
            ToPurUom = "PCS",
            UnitPrice = 10m
        });
        await db.SaveChangesAsync();
        return batch.Id;
    }

    private static QaCaseSaveCommand IncomingCommand(string deliveryNote, decimal qty, DateTime? caseDate = null) => new()
    {
        CaseDate = (caseDate ?? DateTime.Today).Date,
        SourceType = QaSourceTypes.IncomingPreGrn,
        DeliveryNote = deliveryNote,
        Lines =
        [
            new QaCaseLineSaveCommand
            {
                LineNo = 1,
                ItemCode = "RM001",
                ItemName = "Raw mat 001",
                Uom = "PCS",
                Qty = qty
            }
        ]
    };

    private static QaInspectionSaveCommand PassInspection(QaCaseDto qaCase, decimal qty) => new()
    {
        CaseNo = qaCase.CaseNo,
        RowVersion = qaCase.RowVersion,
        Lines =
        [
            new QaInspectionLineCommand
            {
                LineNo = 1,
                Result = QaInspectionResults.Pass,
                InspectedQty = qty,
                Dispositions =
                [
                    new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = qty }
                ]
            }
        ]
    };

    private void BindTenant()
    {
        _tenant.Setup(x => x.TryCompanyScope()).Returns(() => _scope);
        _tenant.Setup(x => x.TryBranchScope()).Returns(() => _scope);
        _tenant.Setup(x => x.TryWriteScope()).Returns(() => _scope);
    }

    private void AllowAllPermissions()
    {
        _access.Reset();
        _access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    private static InventoryTenantScope Scope(string company, string branch, string user) => new()
    {
        CompanyCode = company,
        BranchCode = branch,
        UserId = user
    };

    private sealed class TestDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}
