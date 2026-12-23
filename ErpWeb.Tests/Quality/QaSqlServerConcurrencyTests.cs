using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Production;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Tests.Infrastructure.Helpers;
using ErpWeb.Tests.Inventory.Transaction;
using ErpWeb.Tests.Procurement.Transaction;
using ErpWeb.Tests.Production.Transaction;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Quality;

/// <summary>
/// Phase 5 SQL Server two-session proof for record-only QA.
/// Runs only against <c>ConnectionStrings:SqlServerTestConnection</c> when the catalog name
/// contains "test". Set <c>ERPWEB_REQUIRE_SQLSERVER_TESTS=1</c> so a missing scratch database
/// fails instead of silently returning.
/// Never uses DefaultConnection / live ERPWeb.
/// </summary>
[Collection("QaSqlServer")]
[Trait(TestCategories.Name, TestCategories.Quality)]
[Trait(TestCategories.Name, TestCategories.SqlServer)]
public class QaSqlServerConcurrencyTests : IAsyncLifetime
{
    private sealed class SignalingBranchLock : IBranchStockTransactionLock
    {
        private readonly BranchStockTransactionLock _inner = new();
        private readonly TaskCompletionSource<bool> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => _entered.Task;

        public Task AcquireAsync(AppDbContext db, string companyCode, string branchCode, CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult(true);
            return _inner.AcquireAsync(db, companyCode, branchCode, cancellationToken);
        }
    }

    internal const string TestConnectionKey = "SqlServerTestConnection";
    private const string Company = "QA5T";
    private const string Branch = "HQ";

    private string? _connectionString;
    private IDbContextFactory<AppDbContext>? _factory;

    private static bool RequireSqlServer =>
        string.Equals(
            Environment.GetEnvironmentVariable("ERPWEB_REQUIRE_SQLSERVER_TESTS"),
            "1",
            StringComparison.Ordinal);

    public async Task InitializeAsync()
    {
        _connectionString = GetSqlServerConnectionString();
        if (_connectionString is null
            || !IsScratchDatabase(_connectionString)
            || !CanConnect(_connectionString))
        {
            return;
        }

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(_connectionString)
            .Options;
        _factory = new TestDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Two_connections_allocate_distinct_case_numbers()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }

        var first = CreateCaseService("tester");
        var second = CreateCaseService("tester");
        var results = await Task.WhenAll(
            first.SaveDraftAsync(Incoming("DN-A")),
            second.SaveDraftAsync(Incoming("DN-B")));

        Assert.All(results, r => Assert.True(r.Succeeded, r.ErrorMessage));
        Assert.Equal(2, results.Select(r => r.Case!.CaseNo).Distinct().Count());
    }

    [Fact]
    public async Task Two_connections_cannot_both_approve_the_same_rowversion()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }

        var inspector = CreateCaseService("tester");
        var pending = await ReadyForReviewAsync(inspector, "DN-RACE");
        var command = Review(pending.Case!);
        var left = CreateCaseService("approver");
        var right = CreateCaseService("approver");

        var results = await Task.WhenAll(
            left.ApproveAsync(command),
            right.ApproveAsync(command));

        Assert.Equal(1, results.Count(r => r.Succeeded));
        var loser = Assert.Single(results.Where(r => !r.Succeeded));
        Assert.Equal(QaCaseMessages.ChangedReload, loser.ErrorMessage);

        await using var db = await _factory!.CreateDbContextAsync();
        var stored = await db.QaCases.SingleAsync(x => x.CaseNo == pending.Case!.CaseNo);
        Assert.Equal(QaCaseStatuses.Approved, stored.Status);
    }

    [Fact]
    public async Task Unique_case_no_index_rejects_a_second_writer()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }

        var caseNo = $"QC{Guid.NewGuid():N}"[..20];
        await using (var first = await _factory!.CreateDbContextAsync())
        {
            first.QaCases.Add(MinimalCase(caseNo));
            await first.SaveChangesAsync();
        }

        await using var second = await _factory.CreateDbContextAsync();
        second.QaCases.Add(MinimalCase(caseNo));
        await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
    }

    [Fact]
    public async Task Unique_action_no_index_rejects_a_second_writer()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }

        var approved = await ApproveWithRejectAsync("DN-ACT");
        await using var db = await _factory!.CreateDbContextAsync();
        var entity = await db.QaCases
            .Include(x => x.Lines)
            .Include(x => x.CorrectiveActions)
            .SingleAsync(x => x.CaseNo == approved.Case!.CaseNo);
        var line = entity.Lines.Single();
        var duplicateNo = entity.CorrectiveActions.Max(x => x.ActionNo);
        db.QaCorrectiveActions.Add(new QaCorrectiveAction
        {
            CaseId = entity.Uid,
            CaseLineId = line.Uid,
            ActionNo = duplicateNo,
            ActionType = QaActionTypes.FollowUp,
            Qty = 0m,
            Status = QaActionStatuses.Open,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester"
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Follow_up_script_is_idempotent_and_rebuilds_dropped_tables()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }

        try
        {
            await using (var db = await _factory!.CreateDbContextAsync())
            {
                await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS dbo.QaInspectionAttempt;");
                await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS dbo.QaCorrectiveAction;");
            }

            await using (var missing = await _factory.CreateDbContextAsync())
            {
                var before = await QaSchemaReadiness.EvaluateAsync(missing);
                Assert.False(before.FollowUp.IsReady);
                Assert.True(before.CanQueryCaseGraph);
            }

            await ExecuteFollowUpScriptAsync();
            await ExecuteFollowUpScriptAsync();

            await using var readyDb = await _factory.CreateDbContextAsync();
            var ready = await QaSchemaReadiness.EvaluateAsync(readyDb);
            Assert.False(ready.ProbeFailed);
            Assert.True(ready.FollowUp.IsReady);
            Assert.True(ready.CanQueryFollowUp);
            Assert.True(ready.CanQueryCaseGraph);
        }
        finally
        {
            try
            {
                await ExecuteFollowUpScriptAsync();
            }
            catch
            {
                // Best-effort restore so later tests in this collection still see follow-up tables.
            }
        }
    }

    [Fact]
    public async Task Schema_probe_enlists_in_the_current_transaction()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }

        await using var db = await _factory!.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        var ready = await QaSchemaReadiness.EvaluateAsync(db);
        Assert.False(ready.ProbeFailed);
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task Record_only_workflow_does_not_mutate_stock_cost_or_wip()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }

        var before = await SnapshotAsync();
        var approved = await ApproveWithRejectAsync("DN-ND");
        Assert.True(approved.Succeeded, approved.ErrorMessage);
        Assert.Contains(approved.Case!.Actions, x => x.ActionType == QaActionTypes.Reject);

        var after = await SnapshotAsync();
        Assert.Equal(before.BalLocCount, after.BalLocCount);
        Assert.Equal(before.HistoryCount, after.HistoryCount);
        Assert.Equal(before.BatchCount, after.BatchCount);
        Assert.Equal(before.CostStateCount, after.CostStateCount);
        Assert.Equal(before.WipLotCount, after.WipLotCount);
        Assert.Equal(before.WipMoveCount, after.WipMoveCount);
        Assert.Equal(before.CaseCount + 1, after.CaseCount);
        Assert.True(after.ActionCount > before.ActionCount);
        Assert.True(after.AttemptCount > before.AttemptCount);
    }

    [Fact]
    public async Task Approval_waiting_for_branch_lock_rejects_a_case_rejected_by_another_user()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }
        QaReviewCommand command = Review((await ReadyForReviewAsync(CreateCaseService("tester", "QL01"), "DN-LOCK-CASE")).Case);
        SignalingBranchLock signalingLock = new SignalingBranchLock();
        await using AppDbContext holder = await _factory.CreateDbContextAsync();
        await using IDbContextTransaction transaction = await holder.Database.BeginTransactionAsync();
        await new BranchStockTransactionLock().AcquireAsync(holder, "QL01", "HQ");
        using CancellationTokenSource cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30L));
        Task<QaResult> approval = CreateCaseService("approver", "QL01", signalingLock).ApproveAsync(command, cancellation.Token);
        try
        {
            await signalingLock.Entered.WaitAsync(TimeSpan.FromSeconds(10L));
            Assert.False(approval.IsCompleted);
            QaResult rejected = await CreateCaseService("reviewer", "QL01").RejectAsync(command, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(10L));
            Assert.True(rejected.Succeeded, rejected.ErrorMessage);
            await transaction.CommitAsync();
            QaResult result = await approval.WaitAsync(TimeSpan.FromSeconds(10L));
            Assert.False(result.Succeeded);
            Assert.Equal("This QA case changed; reload.", result.ErrorMessage);
            await using AppDbContext verify = await _factory.CreateDbContextAsync();
            QaCase stored = await verify.QaCases.SingleAsync((QaCase x) => x.CompanyCode == "QL01" && x.CaseNo == command.CaseNo);
            Assert.Equal("REJECTED", stored.Status);
            Assert.Equal(1, await verify.QaAuditEvents.CountAsync((QaAuditEvent x) => x.CaseId == stored.Uid && x.EventType == "REJECTED"));
            Assert.Equal(0, await verify.QaAuditEvents.CountAsync((QaAuditEvent x) => x.CaseId == stored.Uid && x.EventType == "APPROVED"));
            Assert.Equal(0, await verify.QaCorrectiveActions.CountAsync((QaCorrectiveAction x) => x.CaseId == stored.Uid));
        }
        finally
        {
            cancellation.Cancel();
        }
    }

    [Fact]
    public async Task Approval_waiting_for_branch_lock_re_reads_updated_policy_after_acquiring_lock()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }
        IQaPolicyService policies = CreatePolicyService("settings", "QL02");
        QaResult initial = await policies.SaveAsync(new QaPolicySaveCommand
        {
            InspectorApproverSeparation = false
        });
        Assert.True(initial.Succeeded, initial.ErrorMessage);
        QaReviewCommand command = Review((await ReadyForReviewAsync(CreateCaseService("tester", "QL02"), "DN-LOCK-POLICY")).Case);
        SignalingBranchLock signalingLock = new SignalingBranchLock();
        await using AppDbContext holder = await _factory.CreateDbContextAsync();
        await using IDbContextTransaction transaction = await holder.Database.BeginTransactionAsync();
        await new BranchStockTransactionLock().AcquireAsync(holder, "QL02", "HQ");
        using CancellationTokenSource cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30L));
        Task<QaResult> approval = CreateCaseService("tester", "QL02", signalingLock).ApproveAsync(command, cancellation.Token);
        try
        {
            await signalingLock.Entered.WaitAsync(TimeSpan.FromSeconds(10L));
            Assert.False(approval.IsCompleted);
            QaResult changed = await policies.SaveAsync(new QaPolicySaveCommand
            {
                InspectorApproverSeparation = true,
                RowVersion = initial.Policy.RowVersion
            }, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(10L));
            Assert.True(changed.Succeeded, changed.ErrorMessage);
            await transaction.CommitAsync();
            QaResult result = await approval.WaitAsync(TimeSpan.FromSeconds(10L));
            Assert.False(result.Succeeded);
            Assert.Contains("inspector cannot approve", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await using AppDbContext verify = await _factory.CreateDbContextAsync();
            QaPolicy policy = await verify.QaPolicies.SingleAsync((QaPolicy x) => x.CompanyCode == "QL02" && x.IsPublished);
            QaCase stored = await verify.QaCases.SingleAsync((QaCase x) => x.CompanyCode == "QL02" && x.CaseNo == command.CaseNo);
            Assert.True(policy.InspectorApproverSeparation);
            Assert.Equal("PENDING_REVIEW", stored.Status);
            Assert.Equal(0, await verify.QaAuditEvents.CountAsync((QaAuditEvent x) => x.CaseId == stored.Uid && x.EventType == "APPROVED"));
        }
        finally
        {
            cancellation.Cancel();
        }
    }

    [Fact]
    public async Task Schema_probe_rejects_missing_nonunique_and_disabled_required_indexes()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }
        string caseNo = $"QM{Guid.NewGuid():N}".Substring(0, 20);
        bool indexWasDropped = false;
        await using AppDbContext schema = await _factory.CreateDbContextAsync();
        await using AppDbContext missingContext = await _factory.CreateDbContextAsync();
        try
        {
            await schema.Database.ExecuteSqlRawAsync("DROP INDEX [UX_QaCase_Company_Branch_No] ON [dbo].[QaCase]");
            indexWasDropped = true;
            QaSchemaReadinessResult missing = await QaSchemaReadiness.EvaluateAsync(missingContext);
            Assert.False(missing.ProbeFailed);
            Assert.False(missing.ShouldSkipAllQaQueries);
            Assert.False(missing.Foundation.IsReady);
            Assert.False(missing.CanQueryPolicy);
            Assert.NotNull(missing.ForFeature(missing.Incoming).Error);
            Assert.False((await CreatePolicyService("settings", "QM01").GetAsync()).Succeeded);
            await schema.Database.ExecuteSqlRawAsync("CREATE INDEX [UX_QaCase_Company_Branch_No] ON [dbo].[QaCase] ([CompanyCode], [BranchCode], [CaseNo])");
            await using (AppDbContext malformedContext = await _factory.CreateDbContextAsync())
            {
                QaSchemaReadinessResult malformed = await QaSchemaReadiness.EvaluateAsync(malformedContext);
                Assert.False(malformed.Foundation.IsReady);
                Assert.False(malformed.CanQueryCaseGraph);
                Assert.NotNull(malformed.ForFeature(malformed.Incoming).Error);
            }
            Assert.False((await CreatePolicyService("settings", "QM01").GetAsync()).Succeeded);
            schema.QaCases.AddRange(MinimalCase(caseNo), MinimalCase(caseNo));
            await schema.SaveChangesAsync();
            Assert.Equal(2, await schema.QaCases.CountAsync((QaCase x) => x.CompanyCode == "QA5T" && x.CaseNo == caseNo));
            await schema.QaCases.Where((QaCase x) => x.CompanyCode == "QA5T" && x.BranchCode == "HQ" && x.CaseNo == caseNo).ExecuteDeleteAsync();
            await schema.Database.ExecuteSqlRawAsync("DROP INDEX [UX_QaCase_Company_Branch_No] ON [dbo].[QaCase]; CREATE UNIQUE INDEX [UX_QaCase_Company_Branch_No] ON [dbo].[QaCase] ([CompanyCode], [BranchCode], [CaseNo]); ALTER INDEX [UX_QaCase_Company_Branch_No] ON [dbo].[QaCase] DISABLE;");
            await using AppDbContext disabledContext = await _factory.CreateDbContextAsync();
            QaSchemaReadinessResult disabled = await QaSchemaReadiness.EvaluateAsync(disabledContext);
            Assert.False(disabled.Foundation.IsReady);
            Assert.False(disabled.CanQueryPolicy);
        }
        finally
        {
            if (indexWasDropped)
            {
                await using AppDbContext cleanup = await _factory.CreateDbContextAsync();
                await cleanup.QaCases.Where((QaCase x) => x.CompanyCode == "QA5T" && x.BranchCode == "HQ" && x.CaseNo == caseNo).ExecuteDeleteAsync();
                await cleanup.Database.ExecuteSqlRawAsync("DROP INDEX IF EXISTS [UX_QaCase_Company_Branch_No] ON [dbo].[QaCase]; CREATE UNIQUE INDEX [UX_QaCase_Company_Branch_No] ON [dbo].[QaCase] ([CompanyCode], [BranchCode], [CaseNo]);");
            }
        }
        Assert.False((await QaSchemaReadiness.EvaluateAsync(missingContext)).Foundation.IsReady);
        await using AppDbContext restoredContext = await _factory.CreateDbContextAsync();
        Assert.True((await QaSchemaReadiness.EvaluateAsync(restoredContext)).Foundation.IsReady);
    }

    [Fact]
    public async Task Schema_probe_fails_closed_without_view_definition_and_fresh_context_recovers_after_grant()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }
        await using AppDbContext administrator = await _factory.CreateDbContextAsync();
        await administrator.Database.ExecuteSqlRawAsync("CREATE USER [QaPhase0ReadinessProbe] WITHOUT LOGIN; DENY VIEW DEFINITION ON SCHEMA::[dbo] TO [QaPhase0ReadinessProbe];");
        try
        {
            await using AppDbContext restricted = await _factory.CreateDbContextAsync();
            await restricted.Database.OpenConnectionAsync();
            await restricted.Database.ExecuteSqlRawAsync("EXECUTE AS USER = N'QaPhase0ReadinessProbe';");
            try
            {
                QaSchemaReadinessResult denied = await QaSchemaReadiness.EvaluateAsync(restricted);
                Assert.True(denied.ProbeFailed);
                Assert.False(denied.ShouldSkipAllQaQueries);
                Assert.False(denied.CanQueryPolicy);
                Assert.NotNull(denied.ForFeature(denied.Incoming).Error);
                await administrator.Database.ExecuteSqlRawAsync("REVOKE VIEW DEFINITION ON SCHEMA::[dbo] TO [QaPhase0ReadinessProbe]; GRANT VIEW DEFINITION ON SCHEMA::[dbo] TO [QaPhase0ReadinessProbe];");
                Assert.True((await QaSchemaReadiness.EvaluateAsync(restricted)).ProbeFailed);
                await using AppDbContext recovered = await _factory.CreateDbContextAsync();
                await recovered.Database.OpenConnectionAsync();
                await recovered.Database.ExecuteSqlRawAsync("EXECUTE AS USER = N'QaPhase0ReadinessProbe';");
                try
                {
                    QaSchemaReadinessResult ready = await QaSchemaReadiness.EvaluateAsync(recovered);
                    Assert.False(ready.ProbeFailed);
                    Assert.True(ready.Foundation.IsReady);
                    Assert.True(ready.CanQueryCaseGraph);
                }
                finally
                {
                    await recovered.Database.ExecuteSqlRawAsync("REVERT;");
                }
            }
            finally
            {
                await restricted.Database.ExecuteSqlRawAsync("REVERT;");
            }
        }
        finally
        {
            await administrator.Database.ExecuteSqlRawAsync("DROP USER [QaPhase0ReadinessProbe];");
        }
    }

    [Fact]
    public async Task Schema_probe_rejects_a_required_index_without_its_filter()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }
        bool indexWasDropped = false;
        await using AppDbContext db = await _factory.CreateDbContextAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("DROP INDEX [UX_QaFgAllocation_Posted_Grant_Source] ON [dbo].[QaFgAllocation];");
            indexWasDropped = true;
            await db.Database.ExecuteSqlRawAsync("CREATE UNIQUE INDEX [UX_QaFgAllocation_Posted_Grant_Source] ON [dbo].[QaFgAllocation] ([GrantId], [SourceId]);");
            await using AppDbContext probe = await _factory.CreateDbContextAsync();
            QaSchemaReadinessResult readiness = await QaSchemaReadiness.EvaluateAsync(probe);
            Assert.True(readiness.Foundation.IsReady);
            Assert.False(readiness.FinalFg.IsReady);
            Assert.False(readiness.CanQueryCaseGraph);
            Assert.NotNull(readiness.ForFeature(readiness.FinalFg).Error);
        }
        finally
        {
            if (indexWasDropped)
            {
                await using AppDbContext cleanup = await _factory.CreateDbContextAsync();
                await cleanup.Database.ExecuteSqlRawAsync("DROP INDEX IF EXISTS [UX_QaFgAllocation_Posted_Grant_Source] ON [dbo].[QaFgAllocation]; CREATE UNIQUE INDEX [UX_QaFgAllocation_Posted_Grant_Source] ON [dbo].[QaFgAllocation] ([GrantId], [SourceId]) WHERE [Status] = 'POSTED';");
            }
        }
        await using AppDbContext restored = await _factory.CreateDbContextAsync();
        Assert.True((await QaSchemaReadiness.EvaluateAsync(restored)).FinalFg.IsReady);
    }

    [Fact]
    public async Task Follow_up_refuses_requests_when_its_unique_request_index_is_missing()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }
        QaResult pending = await ReadyForReviewAsync(CreateCaseService("tester"), "DN-MISSING-FOLLOWUP");
        bool indexWasDropped = false;
        await using AppDbContext db = await _factory.CreateDbContextAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("DROP INDEX [UX_QaCorrectiveAction_RequestId] ON [dbo].[QaCorrectiveAction];");
            indexWasDropped = true;
            await using AppDbContext probe = await _factory.CreateDbContextAsync();
            QaSchemaReadinessResult readiness = await QaSchemaReadiness.EvaluateAsync(probe);
            Assert.True(readiness.CanQueryCaseGraph);
            Assert.False(readiness.CanQueryFollowUp);
            QaResult result = await CreateCaseService("tester").SaveActionAsync(new QaActionSaveCommand
            {
                CaseNo = "QA-NOT-USED",
                RequestId = Guid.NewGuid()
            });
            Assert.False(result.Succeeded);
            Assert.Equal("Follow-up tracking is not installed on this database. Inspection records still save. Attachments stay deferred.", result.ErrorMessage);
            QaResult approval = await CreateCaseService("approver").ApproveAsync(Review(pending.Case));
            Assert.False(approval.Succeeded);
            Assert.Equal("Follow-up tracking is not installed on this database. Inspection records still save. Attachments stay deferred.", approval.ErrorMessage);
            await using AppDbContext verify = await _factory.CreateDbContextAsync();
            QaCase stored = await verify.QaCases.SingleAsync((QaCase x) => x.CompanyCode == "QA5T" && x.CaseNo == pending.Case.CaseNo);
            Assert.Equal("PENDING_REVIEW", stored.Status);
            Assert.False(await verify.QaAuditEvents.AnyAsync((QaAuditEvent x) => x.CaseId == stored.Uid && x.EventType == "APPROVED"));
        }
        finally
        {
            if (indexWasDropped)
            {
                await using AppDbContext cleanup = await _factory.CreateDbContextAsync();
                await cleanup.Database.ExecuteSqlRawAsync("CREATE UNIQUE INDEX [UX_QaCorrectiveAction_RequestId] ON [dbo].[QaCorrectiveAction] ([RequestId]) WHERE [RequestId] IS NOT NULL;");
            }
        }
        await using AppDbContext restored = await _factory.CreateDbContextAsync();
        Assert.True((await QaSchemaReadiness.EvaluateAsync(restored)).CanQueryFollowUp);
        QaResult approved = await CreateCaseService("approver").ApproveAsync(Review(pending.Case));
        Assert.True(approved.Succeeded, approved.ErrorMessage);
        Assert.Contains(approved.Case.Actions, (QaActionDto x) => x.ActionType == "REJECT");
    }

    [Fact]
    public async Task Multi_po_case_can_be_saved_and_found_by_either_order_on_sql_server()
    {
        if (SkipWithoutSqlServer()) return;
        var token = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var firstPo = $"QP{token}A";
        var secondPo = $"QP{token}B";
        await using (var setup = await _factory!.CreateDbContextAsync())
        {
            setup.PoOrders.AddRange(PurchaseOrder(firstPo, "A100"), PurchaseOrder(secondPo, "B200"));
            await setup.SaveChangesAsync();
        }
        var cases = CreateCaseService("tester");
        var lookup = await cases.SearchSourcesAsync(new QaSourceQuery { SourceType = QaSourceTypes.IncomingPreGrn, SearchText = token });
        Assert.True(lookup.Succeeded, lookup.ErrorMessage);
        Assert.Equal(2, lookup.SourcePage!.Rows.Count);
        var saved = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = DateTime.Today,
            SourceType = QaSourceTypes.IncomingPreGrn,
            SupplierCode = "SUP-1",
            PoNo = firstPo,
            PoRelNo = 1,
            Lines = [
                new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 1m, PoNo = firstPo, PoRelNo = 1, PoLineNo = 1 },
                new QaCaseLineSaveCommand { LineNo = 2, ItemCode = "B200", Uom = "EA", Qty = 1m, PoNo = secondPo, PoRelNo = 1, PoLineNo = 1 }
            ]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var inquiry = await cases.GetInquiryAsync(new QaInquiryQuery { PoNo = secondPo });
        Assert.True(inquiry.Succeeded, inquiry.ErrorMessage);
        Assert.Contains(inquiry.InquiryPage!.Rows, x => x.CaseNo == saved.Case!.CaseNo);
        var search = await cases.SearchAsync(new QaListQuery { SearchText = secondPo });
        Assert.True(search.Succeeded, search.ErrorMessage);
        Assert.Contains(search.ListPage!.Rows, x => x.CaseNo == saved.Case!.CaseNo);
        await using var verify = await _factory!.CreateDbContextAsync();
        var stored = await verify.QaCases.Include(x => x.Lines).SingleAsync(x => x.CaseNo == saved.Case!.CaseNo);
        Assert.Equal(new[] { firstPo, secondPo }, stored.Lines.OrderBy(x => x.LineNo).Select(x => x.PoNo));

        static PoOrder PurchaseOrder(string po, string item) => new()
        {
            CompanyCode = Company, BranchCode = Branch, PoNo = po, PoRelNo = 1, Status = "OPEN", VendCode = "SUP-1",
            Details = [new PoOrderDetail
            {
                CompanyCode = Company, BranchCode = Branch, PoNo = po, PoRelNo = 1,
                Line = 1, ICode = item, PoQty = 10m, PurchaseUom = "EA", StdUom = "EA"
            }]
        };
    }

    [Fact]
    public async Task Qa_line_po_upgrade_is_idempotent_and_preserves_legacy_cases()
    {
        if (SkipWithoutSqlServer()) return;
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "scripts", "upgrade-qa-case-line-po.sql");
        Assert.True(File.Exists(scriptPath), scriptPath);
        var script = await File.ReadAllTextAsync(scriptPath);
        var caseNo = $"QLEG{Guid.NewGuid():N}"[..20];
        await using (var setup = await _factory!.CreateDbContextAsync())
        {
            var legacy = MinimalCase(caseNo);
            legacy.PoNo = "LEGACY-PO";
            legacy.PoRelNo = 1;
            legacy.Lines.Add(new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 1m, PoLineNo = 1 });
            setup.QaCases.Add(legacy);
            await setup.SaveChangesAsync();
        }

        var dropped = false;
        try
        {
            await using (var schema = await _factory!.CreateDbContextAsync())
            {
                await schema.Database.ExecuteSqlRawAsync("ALTER TABLE dbo.QaCaseLine DROP COLUMN PoNo, PoRelNo;");
                dropped = true;
            }
            await using (var before = await _factory.CreateDbContextAsync())
            {
                var readiness = await QaSchemaReadiness.EvaluateAsync(before);
                Assert.False(readiness.ProbeFailed);
                Assert.False(readiness.Foundation.IsReady);
            }
            var unavailable = await CreateCaseService("tester").GetAsync(caseNo);
            Assert.False(unavailable.Succeeded);

            await using (var upgrade = await _factory.CreateDbContextAsync())
            {
                await upgrade.Database.ExecuteSqlRawAsync(script);
                await upgrade.Database.ExecuteSqlRawAsync(script);
            }
            await using var verify = await _factory.CreateDbContextAsync();
            Assert.True((await QaSchemaReadiness.EvaluateAsync(verify)).CanQueryCaseGraph);
            var stored = await verify.QaCases.Include(x => x.Lines).SingleAsync(x => x.CaseNo == caseNo);
            Assert.Equal("LEGACY-PO", stored.PoNo);
            Assert.Equal((short)1, stored.PoRelNo);
            var line = Assert.Single(stored.Lines);
            Assert.Null(line.PoNo);
            Assert.Null(line.PoRelNo);
            Assert.Equal((short)1, line.PoLineNo);
            Assert.True((await CreateCaseService("tester").GetAsync(caseNo)).Succeeded);
        }
        finally
        {
            if (dropped)
            {
                await using var cleanup = await _factory!.CreateDbContextAsync();
                await cleanup.Database.ExecuteSqlRawAsync(script);
            }
        }
    }

    [Fact]
    public async Task Phase1_to_4_upgrade_script_is_idempotent_and_readiness_detects_missing_phase1_objects()
    {
        if (SkipWithoutSqlServer()) return;
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "scripts", "upgrade-qa-posting-phase1-4.sql");
        Assert.True(File.Exists(scriptPath), scriptPath);
        var script = await File.ReadAllTextAsync(scriptPath);

        var dropped = false;
        try
        {
            await using (var schema = await _factory!.CreateDbContextAsync())
            {
                await schema.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS dbo.QaReceiptBatchLink;");
                await schema.Database.ExecuteSqlRawAsync("DROP INDEX IF EXISTS [IX_QaReceiptAllocation_Batch_Rev] ON [dbo].[QaReceiptAllocation];");
                dropped = true;
            }

            await using (var missing = await _factory.CreateDbContextAsync())
            {
                var readiness = await QaSchemaReadiness.EvaluateAsync(missing);
                Assert.False(readiness.ProbeFailed);
                Assert.True(readiness.Foundation.IsReady);
                Assert.False(readiness.Incoming.IsReady);
                Assert.False(readiness.CanQueryCaseGraph);
            }

            await using (var upgrade = await _factory.CreateDbContextAsync())
            {
                foreach (var batch in SplitGoBatches(script))
                {
                    await upgrade.Database.ExecuteSqlRawAsync(batch);
                }
                foreach (var batch in SplitGoBatches(script))
                {
                    await upgrade.Database.ExecuteSqlRawAsync(batch);
                }
            }

            await using var verify = await _factory.CreateDbContextAsync();
            var ready = await QaSchemaReadiness.EvaluateAsync(verify);
            Assert.False(ready.ProbeFailed);
            Assert.True(ready.Incoming.IsReady);
            Assert.True(ready.CanQueryCaseGraph);
        }
        finally
        {
            if (dropped)
            {
                await using var cleanup = await _factory!.CreateDbContextAsync();
                foreach (var batch in SplitGoBatches(script))
                {
                    await cleanup.Database.ExecuteSqlRawAsync(batch);
                }
            }
        }
    }

    [Fact]
    public async Task Two_concurrent_goods_receipts_cannot_overclaim_same_qa_grant_on_sql_server()
    {
        if (SkipWithoutSqlServer()) return;
        var company = $"Q{Guid.NewGuid():N}"[..5].ToUpperInvariant();
        var today = new DateTime(2026, 4, 15);
        await using (var setup = await _factory!.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(setup, company);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(setup, company, Branch);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(setup, company, Branch);
            setup.MsUoms.Add(new MsUom { CompanyCode = company, UomCode = "EA", IsActive = true });
            setup.IvClasses.Add(new IvClass { CompanyCode = company, IClassCode = "RAW", IsActive = true });
            setup.IvStatuses.Add(new IvStatus { CompanyCode = company, IStatus = IvItemStatuses.Active, IsActive = true });
            setup.IvWarehouses.Add(new IvWarehouse { CompanyCode = company, BranchCode = Branch, WarehouseCode = "MAIN", IsActive = true, RowVersion = [1] });
            setup.IvLocations.Add(new IvLocation { CompanyCode = company, BranchCode = Branch, WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true, RowVersion = [1] });
            setup.PoSuppliers.Add(new PoSupplier
            {
                CompanyCode = company,
                BranchCode = Branch,
                SuppCode = "SUP1",
                SuppName = "Supplier One",
                Currency = "MYR",
                GlCode = "AP001",
                IsActive = true,
                RowVersion = Guid.NewGuid().ToByteArray()
            });
            setup.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = company,
                ICode = "A100",
                IDesc = "Concurrent Stock A",
                IClassCode = "RAW",
                StdUom = "EA",
                PurUom = "EA",
                PurStdPackSize = 1m,
                StockControl = true,
                IsActive = true
            });
            setup.PoOrders.Add(new PoOrder
            {
                CompanyCode = company,
                BranchCode = Branch,
                PoNo = "PO-RACE-1",
                PoRelNo = 1,
                PoDate = today,
                Status = PoOrderStatuses.New,
                VendCode = "SUP1",
                VendName = "Supplier One",
                Details =
                [
                    new PoOrderDetail
                    {
                        CompanyCode = company,
                        BranchCode = Branch,
                        PoNo = "PO-RACE-1",
                        PoRelNo = 1,
                        Line = 1,
                        ICode = "A100",
                        IDesc = "Concurrent Stock A",
                        PoPurQty = 10m,
                        PoQty = 10m,
                        BalanceQty = 10m,
                        PurchaseUom = "EA",
                        StdUom = "EA",
                        PackSz = 1m,
                        PoUnitPrice = 10m,
                        NetAmount = 100m,
                        ToWarehouse = "MAIN"
                    }
                ]
            });
            setup.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = company,
                Version = 1,
                Enabled = true,
                IncomingInspectionEnabled = true,
                InspectorApproverSeparation = true,
                IsPublished = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST"
            });
            await setup.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(setup, "A100", 0m, 0m, StockCostMethods.MovingAverage, company, Branch);
        }

        // Approve QA case accepting 6 of 10 EA.
        var inspector = CreateCaseService("tester", company, new BranchStockTransactionLock());
        var draftQa = await inspector.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = today,
            SourceType = QaSourceTypes.IncomingPreGrn,
            SupplierCode = "SUP1",
            DeliveryNote = "DN-RACE-GR",
            PoNo = "PO-RACE-1",
            PoRelNo = 1,
            Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 10m, PoNo = "PO-RACE-1", PoRelNo = 1, PoLineNo = 1 }]
        });
        Assert.True(draftQa.Succeeded, draftQa.ErrorMessage);
        var subQa = await inspector.SubmitAsync(Review(draftQa.Case!));
        var startQa = await inspector.StartInspectionAsync(Review(subQa.Case!));
        var inspQa = await inspector.SaveInspectionAsync(Inspect(startQa.Case!, accept: 6m, reject: 4m));
        var revQa = await inspector.SubmitForReviewAsync(Review(inspQa.Case!));
        var approver = CreateCaseService("approver", company, new BranchStockTransactionLock());
        var appQa = await approver.ApproveAsync(Review(revQa.Case!));
        Assert.True(appQa.Succeeded, appQa.ErrorMessage);

        IvGoodsReceiptService CreateSqlGr(string user)
        {
            var tenant = InventoryTenantTestHelper.CreateTenantContext(company: company, branch: Branch, location: "MAIN", userId: user);
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var posting = InventoryLedgerTestFixture.CreateInventoryPosting(
                _factory!,
                company: company,
                branch: Branch,
                qaReceipt: new QaReceiptAuthorizationService());
            return new IvGoodsReceiptService(
                _factory!,
                tenant,
                access.Object,
                new RunningNumberService(),
                new FixedCurrentDateService(today),
                new IvStockMasterRepository(_factory!),
                new IvStockCommonRepository(_factory!),
                new IvStockTransactionRepository(),
                new IvStockPostingRepository(),
                posting,
                NullLogger<IvGoodsReceiptService>.Instance,
                approval: TestDisabledProcurementApprovalGuard.Instance);
        }

        IvGoodsReceiptSaveRequest DraftRequest() => new()
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = today,
            RefNo = "DN-RACE-GR",
            QaCaseNo = appQa.Case!.CaseNo,
            QaDeliveryInstanceId = appQa.Case.DeliveryInstanceId,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = "PO-RACE-1",
                    PoRelNo = 1,
                    PoLineNo = 1,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToRecvQty = 5m,
                    IStatus = IvItemStatuses.Active
                }
            ]
        };

        var gr1 = await CreateSqlGr("user1").SaveNewAsync(DraftRequest());
        var gr2 = await CreateSqlGr("user2").SaveNewAsync(DraftRequest());
        Assert.True(gr1.Succeeded, gr1.ErrorMessage);
        Assert.True(gr2.Succeeded, gr2.ErrorMessage);

        var results = await Task.WhenAll(
            CreateSqlGr("user1").PostAsync([gr1.BatchNo]),
            CreateSqlGr("user2").PostAsync([gr2.BatchNo]));

        var diag = string.Join(" | ", results.Select(r =>
            $"{r.Succeeded}:{r.ErrorMessage}:{r.Posting?.ErrorMessage}"));
        Assert.True(results.Count(r => r.Succeeded) == 1, $"Expected exactly 1 success. Actual: {diag}");
        Assert.Equal(1, results.Count(r => !r.Succeeded));

        await using var verify = await _factory!.CreateDbContextAsync();
        Assert.Equal(5m, (await verify.PoOrderDetails.SingleAsync(x => x.CompanyCode == company && x.PoNo == "PO-RACE-1")).RecvQty);
        Assert.Equal(5m, (await verify.IvBalLocs.SingleAsync(x => x.CompanyCode == company && x.ICode == "A100")).StdQty);
        var state = await verify.StockCostStates.SingleAsync(x => x.CompanyCode == company && x.ItemCode == "A100");
        Assert.Equal((5m, 50m), (state.OnHandBaseQty, state.InventoryValue));
        var postedAllocs = await verify.QaReceiptAllocations
            .Where(x => x.CompanyCode == company && x.Status == QaReceiptAllocationStatuses.Posted)
            .ToListAsync();
        var singleAlloc = Assert.Single(postedAllocs);
        Assert.Equal(5m, singleAlloc.Qty);
    }

    [Fact]
    public async Task Two_concurrent_fg_receipts_cannot_overclaim_same_fg_qa_grant_on_sql_server()
    {
        if (SkipWithoutSqlServer()) return;
        var fixture = await FinishedGoodReceiptSqlServerTests.CreateFixtureAsync(
            (TestDbContextFactory)_factory!,
            valueInventory: true,
            qaFg: new QaFgAuthorizationService());
        await using (var setup = await _factory!.CreateDbContextAsync())
        {
            setup.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = fixture.Company,
                Version = 1,
                Enabled = true,
                FinalFgInspectionEnabled = true,
                InspectorApproverSeparation = true,
                IsPublished = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST"
            });
            await setup.SaveChangesAsync();
        }

        // Approve QA case accepting 6 of 10 on the FG_STAGING lot.
        var inspector = CreateCaseService("tester", fixture.Company, new BranchStockTransactionLock());
        var draftQa = await inspector.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = new DateTime(2026, 10, 4),
            SourceType = QaSourceTypes.FgStagingLot,
            WorkOrderNo = "WO-FG-HQ",
            ProductionBalLotId = fixture.PoolId,
            Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "FG", Uom = "EA", Qty = 10m, LotNo = "PROD-1" }]
        });
        Assert.True(draftQa.Succeeded, draftQa.ErrorMessage);
        var sub = await inspector.SubmitAsync(Review(draftQa.Case!));
        var start = await inspector.StartInspectionAsync(Review(sub.Case!));
        var insp = await inspector.SaveInspectionAsync(Inspect(start.Case!, accept: 6m, reject: 4m));
        var rev = await inspector.SubmitForReviewAsync(Review(insp.Case!));
        var app = await CreateCaseService("approver", fixture.Company, new BranchStockTransactionLock()).ApproveAsync(Review(rev.Case!));
        Assert.True(app.Succeeded, app.ErrorMessage);

        var fg1 = await fixture.Service.SaveAsync(fixture.Draft(5m));
        var fg2 = await fixture.Service.SaveAsync(fixture.Draft(5m));
        Assert.True(fg1.Succeeded, fg1.Message);
        Assert.True(fg2.Succeeded, fg2.Message);

        var results = await Task.WhenAll(
            fixture.Service.PostAsync(new(fg1.Data!.Id, fg1.Data.RowVersion, Guid.NewGuid())),
            fixture.Service.PostAsync(new(fg2.Data!.Id, fg2.Data.RowVersion, Guid.NewGuid())));

        Assert.Equal(1, results.Count(r => r.Succeeded));
        Assert.Equal(1, results.Count(r => !r.Succeeded));

        await using var verify = await _factory!.CreateDbContextAsync();
        var pool = await verify.ProductionBalLots.SingleAsync(x => x.Uid == fixture.PoolId);
        Assert.Equal(5m, pool.BaseQty);
        Assert.Equal(5m, (await verify.IvBalLocs.SingleAsync(x => x.CompanyCode == fixture.Company && x.ICode == "FG")).StdQty);
        var activeAlloc = Assert.Single(await verify.QaFgAllocations
            .Where(x => x.CompanyCode == fixture.Company && x.Status == QaReceiptAllocationStatuses.Posted)
            .ToListAsync());
        Assert.Equal(5m, activeAlloc.Qty);
    }

    [Fact]
    public async Task Two_concurrent_nongood_daily_production_posts_cannot_double_claim_on_sql_server()
    {
        if (SkipWithoutSqlServer()) return;
        var company = $"N{Guid.NewGuid():N}"[..5].ToUpperInvariant();
        var today = new DateTime(2026, 4, 15);
        long opId;
        await using (var setup = await _factory!.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(setup, company);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(setup, company, Branch);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(setup, company, Branch);
            setup.MsUoms.Add(new MsUom { CompanyCode = company, UomCode = "EA", IsActive = true });
            setup.IvClasses.Add(new IvClass { CompanyCode = company, IClassCode = "RAW", IsActive = true });
            setup.IvStatuses.Add(new IvStatus { CompanyCode = company, IStatus = IvItemStatuses.Active, IsActive = true });
            setup.IvWarehouses.Add(new IvWarehouse { CompanyCode = company, BranchCode = Branch, WarehouseCode = "WH01", IsActive = true });
            setup.IvLocations.Add(new IvLocation { CompanyCode = company, BranchCode = Branch, WarehouseCode = "WH01", LocCode = "BIN-A", IsActive = true });
            setup.ProductionLocations.Add(new ProductionLocation { CompanyCode = company, BranchCode = Branch, Code = "FG", Description = "FG staging" });
            setup.IvStockMasters.AddRange(
                new IvStockMaster { CompanyCode = company, ICode = "RM001", IDesc = "Raw", IClassCode = "RAW", StdUom = "EA", StockControl = true, IsActive = true },
                new IvStockMaster { CompanyCode = company, ICode = "FG001", IDesc = "Finished", IClassCode = "RAW", StdUom = "EA", StockControl = true, IsActive = true });
            var bom = new PrBomHdr { CompanyCode = company, ProdCode = "FG001", DefinitionCode = "FG001", BaseQty = 1m, BaseUom = "EA" };
            setup.PrBomHdrs.Add(bom);
            await setup.SaveChangesAsync();

            var order = new ProductionWorkOrder
            {
                CompanyCode = company,
                BranchCode = Branch,
                WorkOrderNo = "WO-NG-SQL",
                ProductCode = "FG001",
                OutputUom = "EA",
                SourceBomHdrId = bom.Uid,
                Status = ProductionWorkOrderStatuses.Released,
                PlannedQty = 100m,
                RemainingQty = 100m,
                SnapshotRevision = 1,
                SnapshotHash = new string('A', 64),
                SnapshotHashVersion = ProductionSnapshotHashVersions.Current,
                SnapshotFormatVersion = ProductionSnapshotFormatVersions.Current,
                IsLegacySnapshot = false,
                DefinitionEffectiveDate = today.AddDays(-5),
                PlannedStartDateTime = today.AddDays(-5),
                PlannedCompletionDateTime = today.AddDays(5)
            };
            var route = new ProductionWorkOrderRouteStep
            {
                WorkOrder = order,
                StageSequence = 10,
                WorkCentreCode = "WC10",
                OutputItemCode = "FG001",
                OutputType = PrRouteOutputTypes.FinishedGoods,
                YieldPercent = 100m,
                OutputUom = "EA",
                OutputBaseUom = "EA",
                OutputConversionFactorToBase = 1m
            };
            var op = new ProductionWorkOrderOperation
            {
                WorkOrder = order,
                RouteStep = route,
                OperationCode = "OP1",
                WorkCentreCode = "WC10",
                ProcessSequence = 10,
                ProcessType = "MANUAL",
                PlannedOutputQty = 100m,
                PlannedInputUom = "EA",
                PlannedOutputUom = "EA",
                IsFinalOperation = true,
                RemainingQty = 100m
            };
            var mat = new ProductionWorkOrderMaterial
            {
                WorkOrder = order,
                WorkOrderOperation = op,
                LineNo = 1,
                ComponentCode = "RM001",
                ComponentDescription = "Raw",
                IssueMethod = PrMaterialIssueMethods.Manual,
                SupplySource = PrMaterialSupplySources.Purchased,
                RequiredQty = 100m,
                RequiredUom = "EA",
                RequiredBaseQty = 100m,
                BaseUom = "EA",
                ConversionFactorToBase = 1m,
                WarehouseCode = "WH01",
                LocationCode = "BIN-A"
            };
            route.Operations.Add(op);
            order.RouteSteps.Add(route);
            order.Operations.Add(op);
            setup.ProductionWorkOrders.Add(order);
            setup.ProductionWorkOrderMaterials.Add(mat);
            setup.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = company,
                Version = 1,
                Enabled = true,
                NonGoodEnabled = true,
                InspectorApproverSeparation = true,
                IsPublished = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST"
            });
            await setup.SaveChangesAsync();
            opId = op.Uid;

            var locId = (await setup.ProductionLocations.SingleAsync(x => x.CompanyCode == company && x.Code == "FG")).Id;
            var wip = new ProductionBalLot
            {
                CompanyCode = company,
                BranchCode = Branch,
                Kind = ProductionBalLotKinds.MaterialIn,
                ItemCode = "RM001",
                Uom = "EA",
                BaseUom = "EA",
                ConversionFactorToBase = 1m,
                WorkOrderId = order.Uid,
                WorkOrderNo = order.WorkOrderNo,
                WorkOrderMaterialId = mat.Uid,
                WorkOrderOperationId = op.Uid,
                BalanceStage = "PROCESS_WIP",
                StockStatusCode = "AVAILABLE",
                OriginType = "ISSUED",
                LotNo = "ISS-SQL",
                PhysicalLotNo = "ISS-SQL",
                ProductionLocationId = locId,
                Qty = 20m,
                BaseQty = 20m,
                TotalCost = 200m,
                LastMovementDate = today.AddDays(-1),
                LastStockEventEffectiveAt = today.AddDays(-1)
            };
            setup.ProductionBalLots.Add(wip);
            await setup.SaveChangesAsync();
            setup.ProductionPoolValuationRows.Add(new ProductionPoolValuation
            {
                ProductionBalLotId = wip.Uid,
                Status = ProductionPoolValuationService.Verified,
                TrackedBaseQty = 20m,
                TrackedValue = 200m
            });
            await setup.SaveChangesAsync();
        }

        ProductionOutputService CreateSqlOutput(string user)
        {
            var tenant = InventoryTenantTestHelper.CreateTenantContext(company: company, branch: Branch, location: "MAIN", userId: user);
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            return new ProductionOutputService(
                _factory!,
                tenant,
                access.Object,
                new FixedCurrentDateService(today),
                new RunningNumberService(),
                InventoryLedgerTestFixture.CreateCoordinator(_factory!, company, Branch),
                qaNonGood: new QaNonGoodAuthorizationService());
        }

        var draft = await CreateSqlOutput("user1").CreateAsync(new ProductionOutputCreateRequest
        {
            WorkOrderOperationId = opId,
            CreateRequestId = Guid.NewGuid().ToString("N"),
            ProductionDate = today,
            GoodQty = 6m,
            ScrapQty = 2m,
            RejectQty = 1m,
            HoldQty = 1m,
            OutputLotNo = "NG-SQL-1"
        });
        Assert.True(draft.Succeeded, draft.Message);

        var inspector = CreateCaseService("tester", company, new BranchStockTransactionLock());
        var qaDraft = await inspector.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = today,
            SourceType = QaSourceTypes.ProductionOutputNonGood,
            SourceDocType = "WI",
            SourceDocNo = draft.Data!.DocumentNo,
            SourceHeaderId = draft.Data.Uid,
            SourceDocumentRevision = 1,
            WorkOrderNo = "WO-NG-SQL",
            Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "FG001", Uom = "EA", Qty = 4m, LotNo = "NG-SQL-1" }]
        });
        Assert.True(qaDraft.Succeeded, qaDraft.ErrorMessage);
        var qaSub = await inspector.SubmitAsync(Review(qaDraft.Case!));
        var qaStart = await inspector.StartInspectionAsync(Review(qaSub.Case!));
        var qaInsp = await inspector.SaveInspectionAsync(Inspect(qaStart.Case!, accept: 4m, reject: 0m));
        var qaRev = await inspector.SubmitForReviewAsync(Review(qaInsp.Case!));
        var qaApp = await CreateCaseService("approver", company, new BranchStockTransactionLock()).ApproveAsync(Review(qaRev.Case!));
        Assert.True(qaApp.Succeeded, qaApp.ErrorMessage);

        var results = await Task.WhenAll(
            CreateSqlOutput("user1").PostAsync(draft.Data.Uid),
            CreateSqlOutput("user2").PostAsync(draft.Data.Uid));

        Assert.All(results, r => Assert.True(r.Succeeded, r.Message));
        await using var verify = await _factory!.CreateDbContextAsync();
        var alloc = Assert.Single(await verify.QaNonGoodAllocations
            .Where(x => x.CompanyCode == company && x.Status == QaReceiptAllocationStatuses.Posted)
            .ToListAsync());
        Assert.Equal(4m, alloc.Qty);
        Assert.Equal(1, alloc.DocumentRevision);
        var opAfter = await verify.ProductionWorkOrderOperations.SingleAsync(x => x.Uid == opId);
        Assert.Equal((6m, 2m, 1m, 1m), (opAfter.GoodQty, opAfter.ScrapQty, opAfter.RejectQty, opAfter.HoldQty));
    }

    private bool SkipWithoutSqlServer()
    {
        if (_factory is not null)
        {
            return false;
        }

        if (RequireSqlServer)
        {
            Assert.Fail(
                "QA SQL Server suite requires ConnectionStrings__SqlServerTestConnection pointing at a "
                + "catalog whose name contains 'test'.");
        }

        return true;
    }

    private IQaCaseService CreateCaseService(string user, string company = Company, IBranchStockTransactionLock? branchLock = null)
    {
        var tenant = new Mock<IInventoryTenantContext>();
        var access = new Mock<IAccessRightService>();
        var scope = new InventoryTenantScope
        {
            CompanyCode = company,
            BranchCode = Branch,
            UserId = user
        };
        tenant.Setup(x => x.TryCompanyScope()).Returns(scope);
        tenant.Setup(x => x.TryBranchScope()).Returns(scope);
        tenant.Setup(x => x.TryWriteScope()).Returns(scope);
        access
            .Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return new QaCaseService(
            _factory!,
            tenant.Object,
            access.Object,
            new RunningNumberService(),
            branchLock,
            logicalHolds: new QaLogicalHoldAuthorizationService(),
            physicalHolds: new QaPhysicalHoldAuthorizationService());
    }

    [Fact]
    public async Task Concurrent_physical_hold_approval_and_misc_issue_preserve_balance_covers_hold_invariant()
    {
        if (SkipWithoutSqlServer()) return;
        var company = $"H{Guid.NewGuid():N}"[..5].ToUpperInvariant();
        var today = new DateTime(2026, 4, 15);
        await using (var setup = await _factory!.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(setup, company);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(setup, company, Branch);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(setup, company, Branch);
            setup.MsUoms.Add(new MsUom { CompanyCode = company, UomCode = "EA", IsActive = true });
            setup.IvClasses.Add(new IvClass { CompanyCode = company, IClassCode = "RAW", IsActive = true });
            setup.IvStatuses.Add(new IvStatus { CompanyCode = company, IStatus = IvItemStatuses.Active, IsActive = true });
            setup.IvWarehouses.Add(new IvWarehouse { CompanyCode = company, BranchCode = Branch, WarehouseCode = "MAIN", IsActive = true, RowVersion = [1] });
            setup.IvLocations.Add(new IvLocation { CompanyCode = company, BranchCode = Branch, WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true, RowVersion = [1] });
            setup.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = company,
                ICode = "A100",
                IDesc = "Hold Race Stock",
                IClassCode = "RAW",
                StdUom = "EA",
                PurUom = "EA",
                PurStdPackSize = 1m,
                StockControl = true,
                LotControl = true,
                IsActive = true
            });
            setup.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = company,
                Version = 1,
                Enabled = true,
                PhysicalHoldEnabled = true,
                InspectorApproverSeparation = true,
                IsPublished = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST"
            });
            await setup.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(setup, "A100", 0m, 0m, StockCostMethods.MovingAverage, company, Branch);
        }

        var qaPhysical = new QaPhysicalHoldAuthorizationService();
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory!, today, company, Branch, qaPhysical: qaPhysical);
        var mrSaved = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = today,
            RefNo = "MR-SQL-HOLD",
            Lines =
            [
                new IvMiscReceiptLineRequest
                {
                    ICode = "A100",
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToLotNo = "LOT-1",
                    Quantity = 10m,
                    Uom = "EA",
                    IClassCode = "RAW",
                    IStatus = IvItemStatuses.Active,
                    PriceConfirmed = true,
                    UnitPrice = 10m,
                    CostEvidenceType = "MANUAL_APPROVED",
                    CostOverrideReason = "QA hold SQL test",
                    ExpiryDate = today.AddMonths(6),
                    Reason = "QA_TEST"
                }
            ]
        });
        Assert.True(mrSaved.Succeeded, mrSaved.ErrorMessage);
        Assert.True((await mr.PostAsync([mrSaved.BatchNo])).Succeeded);

        int pileId;
        await using (var db = await _factory!.CreateDbContextAsync())
        {
            pileId = (await db.IvBalLocs.SingleAsync(x => x.CompanyCode == company && x.ICode == "A100")).Id;
        }

        // Prepare QA physical hold case for 6 EA (PendingReview) and MI draft for 6 EA (NEW).
        var inspector = CreateCaseService("tester", company, new BranchStockTransactionLock());
        var qaDraft = await inspector.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = today,
            SourceType = QaSourceTypes.InventoryStock,
            SourceDocNo = pileId.ToString(),
            Lines =
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "A100",
                    Uom = "EA",
                    Qty = 10m,
                    WarehouseCode = "MAIN",
                    LocationCode = "BIN1",
                    LotNo = "LOT-1",
                    ItemStatus = IvItemStatuses.Active
                }
            ]
        });
        Assert.True(qaDraft.Succeeded, qaDraft.ErrorMessage);
        var sub = await inspector.SubmitAsync(Review(qaDraft.Case!));
        var start = await inspector.StartInspectionAsync(Review(sub.Case!));
        var insp = await inspector.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = start.Case!.CaseNo,
            RowVersion = start.Case.RowVersion,
            Lines =
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = QaInspectionResults.Conditional,
                    InspectedQty = 10m,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 4m },
                        new QaDispositionDto { Kind = QaDispositionKinds.Hold, Qty = 6m }
                    ]
                }
            ]
        });
        Assert.True(insp.Succeeded, insp.ErrorMessage);
        var rev = await inspector.SubmitForReviewAsync(Review(insp.Case!));
        Assert.True(rev.Succeeded, rev.ErrorMessage);

        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory!, today, company, Branch, qaPhysical: qaPhysical);
        var miDraft = await mi.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = today,
            RefNo = "MI-SQL-RACE",
            Lines =
            [
                new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId,
                    ICode = "A100",
                    FrWarehouse = "MAIN",
                    FrLocation = "BIN1",
                    FrLotNo = "LOT-1",
                    Quantity = 6m,
                    Uom = "EA",
                    IClassCode = "RAW",
                    IStatus = IvItemStatuses.Active,
                    Reason = "QA_TEST"
                }
            ]
        });
        Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);

        var approver = CreateCaseService("approver", company, new BranchStockTransactionLock());
        var holdTask = approver.ApproveAsync(Review(rev.Case!));
        var issueTask = mi.PostAsync([miDraft.BatchNo]);
        await Task.WhenAll(holdTask, issueTask);

        // 6 held + 6 issued = 12 > 10 on-hand: exactly one must win under BranchStockTransactionLock.
        var holdResult = await holdTask;
        var issueResult = await issueTask;
        Assert.Equal(1, (holdResult.Succeeded ? 1 : 0) + (issueResult.Succeeded ? 1 : 0));

        await using var verify = await _factory!.CreateDbContextAsync();
        var pile = await verify.IvBalLocs.SingleAsync(x => x.Id == pileId);
        var activeHold = await verify.QaPhysicalHolds
            .Where(x => x.CompanyCode == company && x.BalLocId == pileId && x.Status == QaLogicalHoldStatuses.Active)
            .SumAsync(x => x.ReservedBaseQty);
        Assert.True(pile.StdQty >= activeHold, $"OnHand {pile.StdQty} fell below active physical hold {activeHold}.");
        Assert.Equal(IvItemStatuses.Active, pile.IStatus);
    }

    [Fact]
    public async Task Concurrent_logical_hold_approval_and_fg_receipt_preserve_pool_covers_hold_invariant()
    {
        if (SkipWithoutSqlServer()) return;
        var fixture = await FinishedGoodReceiptSqlServerTests.CreateFixtureAsync(
            (TestDbContextFactory)_factory!,
            valueInventory: true,
            qaHold: new QaLogicalHoldAuthorizationService(),
            qaPhysical: new QaPhysicalHoldAuthorizationService());

        await using (var setup = await _factory!.CreateDbContextAsync())
        {
            setup.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = fixture.Company,
                Version = 1,
                Enabled = true,
                LogicalHoldEnabled = true,
                InspectorApproverSeparation = true,
                IsPublished = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST"
            });
            await setup.SaveChangesAsync();
        }

        // Prepare QA logical hold for 6 of 10 EA on FG_STAGING lot and FG receipt draft for 6 EA.
        var inspector = CreateCaseService("tester", fixture.Company, new BranchStockTransactionLock());
        var qaDraft = await inspector.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = new DateTime(2026, 10, 4),
            SourceType = QaSourceTypes.FgStagingLot,
            WorkOrderNo = "WO-FG-HQ",
            ProductionBalLotId = fixture.PoolId,
            Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "FG", Uom = "EA", Qty = 10m, LotNo = "PROD-1" }]
        });
        Assert.True(qaDraft.Succeeded, qaDraft.ErrorMessage);
        var sub = await inspector.SubmitAsync(Review(qaDraft.Case!));
        var start = await inspector.StartInspectionAsync(Review(sub.Case!));
        var insp = await inspector.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = start.Case!.CaseNo,
            RowVersion = start.Case.RowVersion,
            Lines =
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = QaInspectionResults.Conditional,
                    InspectedQty = 10m,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = 4m },
                        new QaDispositionDto { Kind = QaDispositionKinds.Hold, Qty = 6m }
                    ]
                }
            ]
        });
        Assert.True(insp.Succeeded, insp.ErrorMessage);
        var rev = await inspector.SubmitForReviewAsync(Review(insp.Case!));
        Assert.True(rev.Succeeded, rev.ErrorMessage);

        var fgDraft = await fixture.Service.SaveAsync(fixture.Draft(6m));
        Assert.True(fgDraft.Succeeded, fgDraft.Message);

        var approver = CreateCaseService("approver", fixture.Company, new BranchStockTransactionLock());
        var holdTask = approver.ApproveAsync(Review(rev.Case!));
        var fgTask = fixture.Service.PostAsync(new(fgDraft.Data!.Id, fgDraft.Data.RowVersion, Guid.NewGuid()));
        await Task.WhenAll(holdTask, fgTask);

        // 6 held + 6 FG receipt = 12 > 10 pool balance: exactly one must succeed.
        var holdResult = await holdTask;
        var fgResult = await fgTask;
        Assert.Equal(1, (holdResult.Succeeded ? 1 : 0) + (fgResult.Succeeded ? 1 : 0));

        await using var verify = await _factory!.CreateDbContextAsync();
        var pool = await verify.ProductionBalLots.SingleAsync(x => x.Uid == fixture.PoolId);
        var activeHold = await verify.QaLogicalHolds
            .Where(x => x.CompanyCode == fixture.Company && x.ProductionBalLotId == fixture.PoolId && x.Status == QaLogicalHoldStatuses.Active)
            .SumAsync(x => x.ReservedBaseQty);
        Assert.True(pool.BaseQty >= activeHold, $"Pool BaseQty {pool.BaseQty} fell below active logical hold {activeHold}.");
    }

    private IQaPolicyService CreatePolicyService(string user, string company)
    {
        var tenant = new Mock<IInventoryTenantContext>();
        var access = new Mock<IAccessRightService>();
        var scope = new InventoryTenantScope { CompanyCode = company, BranchCode = Branch, UserId = user };
        tenant.Setup(x => x.TryCompanyScope()).Returns(scope);
        tenant.Setup(x => x.TryWriteScope()).Returns(scope);
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        return new QaPolicyService(_factory!, tenant.Object, access.Object);
    }

    private async Task<QaResult> ReadyForReviewAsync(IQaCaseService cases, string deliveryNote)
    {
        var saved = await cases.SaveDraftAsync(Incoming(deliveryNote));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var submitted = await cases.SubmitAsync(Review(saved.Case!));
        Assert.True(submitted.Succeeded, submitted.ErrorMessage);
        var started = await cases.StartInspectionAsync(Review(submitted.Case!));
        Assert.True(started.Succeeded, started.ErrorMessage);
        var inspected = await cases.SaveInspectionAsync(Inspect(started.Case!, accept: 6m, reject: 4m));
        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(Review(inspected.Case!));
        Assert.True(review.Succeeded, review.ErrorMessage);
        return review;
    }

    private async Task<QaResult> ApproveWithRejectAsync(string deliveryNote)
    {
        var inspector = CreateCaseService("tester");
        var pending = await ReadyForReviewAsync(inspector, deliveryNote);
        var approver = CreateCaseService("approver");
        var approved = await approver.ApproveAsync(Review(pending.Case!));
        Assert.True(approved.Succeeded, approved.ErrorMessage);
        return approved;
    }

    private async Task<StockSnapshot> SnapshotAsync()
    {
        await using var db = await _factory!.CreateDbContextAsync();
        return new StockSnapshot(
            await db.IvBalLocs.CountAsync(),
            await db.IvTrxHistories.CountAsync(),
            await db.IvTrxBatches.CountAsync(),
            await db.StockCostStates.CountAsync(),
            await db.ProductionBalLots.CountAsync(),
            await db.ProductionBalLotMovements.CountAsync(),
            await db.QaCases.CountAsync(),
            await db.QaCorrectiveActions.CountAsync(),
            await db.QaInspectionAttempts.CountAsync());
    }

    private async Task ExecuteFollowUpScriptAsync()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "scripts", "create-qa-followup.sql");
        Assert.True(File.Exists(path), path);
        var sql = await File.ReadAllTextAsync(path);
        await using var db = await _factory!.CreateDbContextAsync();
        foreach (var batch in SplitGoBatches(sql))
        {
            await db.Database.ExecuteSqlRawAsync(batch);
        }
    }

    private static IEnumerable<string> SplitGoBatches(string sql)
    {
        var current = new System.Text.StringBuilder();
        foreach (var line in sql.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                var batch = current.ToString().Trim();
                if (batch.Length > 0)
                {
                    yield return batch;
                }

                current.Clear();
                continue;
            }

            current.AppendLine(line);
        }

        var last = current.ToString().Trim();
        if (last.Length > 0)
        {
            yield return last;
        }
    }

    private static QaCaseSaveCommand Incoming(string deliveryNote) => new()
    {
        CaseDate = DateTime.Today,
        SourceType = QaSourceTypes.IncomingPreGrn,
        DeliveryNote = deliveryNote,
        Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "RM1", Uom = "PCS", Qty = 10m }]
    };

    private static QaReviewCommand Review(QaCaseDto value) => new()
    {
        CaseNo = value.CaseNo,
        RowVersion = value.RowVersion
    };

    private static QaInspectionSaveCommand Inspect(QaCaseDto value, decimal accept, decimal reject) => new()
    {
        CaseNo = value.CaseNo,
        RowVersion = value.RowVersion,
        Lines =
        [
            new QaInspectionLineCommand
            {
                LineNo = 1,
                Result = reject > 0m ? QaInspectionResults.Fail : QaInspectionResults.Pass,
                InspectedQty = accept + reject,
                Dispositions =
                [
                    new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = accept },
                    new QaDispositionDto { Kind = QaDispositionKinds.Reject, Qty = reject }
                ]
            }
        ]
    };

    private static QaCase MinimalCase(string caseNo) => new()
    {
        CompanyCode = Company,
        BranchCode = Branch,
        CaseNo = caseNo,
        CaseDate = DateTime.Today,
        Status = QaCaseStatuses.Draft,
        SourceType = QaSourceTypes.IncomingPreGrn,
        EligibilityNote = QaEligibilityNotes.RecordOnly,
        CreatedDate = DateTime.UtcNow,
        CreatedBy = "tester"
    };

    private static string? GetSqlServerConnectionString()
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("../ErpWeb/appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
        var cs = config.GetConnectionString(TestConnectionKey);
        return string.IsNullOrWhiteSpace(cs) ? null : cs;
    }

    private static bool IsScratchDatabase(string connectionString)
    {
        try
        {
            var name = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString).InitialCatalog;
            return name.Contains("test", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool CanConnect(string connectionString)
    {
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString).Options;
            using var db = new AppDbContext(options);
            return db.Database.IsSqlServer() && db.Database.CanConnect();
        }
        catch
        {
            return false;
        }
    }

    private sealed record StockSnapshot(
        int BalLocCount,
        int HistoryCount,
        int BatchCount,
        int CostStateCount,
        int WipLotCount,
        int WipMoveCount,
        int CaseCount,
        int ActionCount,
        int AttemptCount);
}

[CollectionDefinition("QaSqlServer", DisableParallelization = true)]
public sealed class QaSqlServerCollectionDefinition;
