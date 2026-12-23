using System.Globalization;
using System.Data.Common;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Production;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;

namespace ErpWeb.Tests.Production.Transaction;

[Trait(TestCategories.Name, TestCategories.Production)]
public sealed class FinishedGoodReceiptMathTests
{
    [Fact]
    public void Average_pool_transfers_72_and_retains_48()
    {
        var value = FinishedGoodReceiptMath.AllocateValue(10, 120, [(1, 6)]);
        Assert.Equal(72, value[1]); Assert.Equal(48, 120 - value[1]);
    }
    [Fact]
    public void Final_depletion_and_many_lines_conserve_exact_value()
    {
        var value = FinishedGoodReceiptMath.AllocateValue(3, 10, [(9, 1), (1, 1), (2, 1)]);
        Assert.Equal(10, value.Values.Sum()); Assert.Equal(3.333334m, value[9]);
    }
    [Fact]
    public void Tiny_values_do_not_create_negative_remainders()
    {
        var value = FinishedGoodReceiptMath.AllocateValue(4, .0002m, [(1, 1), (2, 1), (3, 1), (4, 1)]);
        Assert.Equal(.0002m, value.Values.Sum()); Assert.All(value.Values, x => Assert.True(x >= 0));
    }
    [Fact]
    public void Conversion_conserves_base_and_rejects_loss()
    {
        Assert.Equal((3m, 1.5m), FinishedGoodReceiptMath.Convert(1, 3, 2));
        Assert.Throws<InvalidOperationException>(() => FinishedGoodReceiptMath.Convert(.0001m, .0001m, 1));
        Assert.Throws<InvalidOperationException>(() => FinishedGoodReceiptMath.Convert(1, 1, 3));
    }
}

[Trait(TestCategories.Name, TestCategories.Production)]
public sealed class FinishedGoodReceiptSqliteReplayBoundaryTests
{
    [Fact]
    public async Task Missing_legacy_production_location_is_not_ready_and_cannot_post()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection).AddInterceptors(new SqliteUnicodeLiteralInterceptor()).Options);
        var fixture = await FinishedGoodReceiptSqlServerTests.CreateFixtureAsync(factory);
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            // Model an imported legacy inconsistency that SQL Server's V2 check now forbids.
            await db.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints = ON;");
            var lot = await db.ProductionBalLots.SingleAsync(x => x.Uid == fixture.PoolId);
            lot.ProductionLocationId = null;
            await db.SaveChangesAsync();
        }
        var search = await fixture.Service.SearchSourcesAsync(new());
        Assert.True(search.Succeeded, search.Message);
        var row = Assert.Single(search.Data!.Rows, x => x.Id == fixture.PoolId);
        Assert.Contains("production location", row.Readiness, StringComparison.OrdinalIgnoreCase);

        var draft = await fixture.Service.SaveAsync(fixture.Draft(1));
        Assert.True(draft.Succeeded, draft.Message);
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE PrFinishedGoodReceipt SET RowVersion = X'01' WHERE BatchId = {draft.Data!.Id};");
        var current = await fixture.Service.GetAsync(draft.Data!.Id);
        var posted = await fixture.Service.PostAsync(new(draft.Data.Id, current.Data!.RowVersion, Guid.NewGuid()));
        Assert.False(posted.Succeeded);
        Assert.Contains("production location", posted.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cost_trace_refuses_ambiguous_or_inactive_ledger_epochs()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new SqliteUnicodeLiteralInterceptor())
            .Options);
        await VerifyReceiptEpochVisibilityAsync(factory);
    }

    internal static async Task VerifyReceiptEpochVisibilityAsync(TestDbContextFactory factory)
    {
        var fixture = await FinishedGoodReceiptSqlServerTests.CreateFixtureAsync(factory, valueInventory: true);
        var saved = await fixture.Service.SaveAsync(fixture.Draft(6m));
        Assert.True(saved.Succeeded, saved.Message);
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
            if (db.Database.IsSqlite())
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE PrFinishedGoodReceipt SET RowVersion = X'01' WHERE BatchId = {saved.Data!.Id};");
        var draft = await fixture.Service.GetAsync(saved.Data!.Id);
        Assert.True(draft.Succeeded, draft.Message);
        var postRequest = new FinishedGoodReceiptCommand(saved.Data!.Id, draft.Data!.RowVersion, Guid.NewGuid());
        var posted = await fixture.Service.PostAsync(postRequest);
        Assert.True(posted.Succeeded, posted.Message);
        var sourceId = Assert.Single(posted.Data!.Lines).SourceId;

        long retiredEpochId;
        long activeEpochId;
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            activeEpochId = await db.StockLedgerEpochs.AsNoTracking()
                .Where(x => x.CompanyCode == fixture.Company && x.BranchCode == "HQ"
                    && x.Status == StockLedgerEpochStatuses.Active)
                .Select(x => x.Id)
                .SingleAsync();
            // An empty retired epoch must not block a healthy active ledger trace.
            var retired = new StockLedgerEpoch
            {
                CompanyCode = fixture.Company, BranchCode = "HQ", EffectiveFrom = new DateTime(2026, 8, 1),
                Version = 2, Status = StockLedgerEpochStatuses.Retired,
                MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('E', 64)
            };
            db.StockLedgerEpochs.Add(retired);
            await db.SaveChangesAsync();
            retiredEpochId = retired.Id;
        }

        var healthy = await fixture.Service.GetCostTraceAsync(saved.Data.Id, sourceId);
        Assert.True(healthy.Succeeded, healthy.Message);
        Assert.Equal(72m, healthy.Data!.ExactPostedValue);
        var healthyDetail = await fixture.Service.GetAsync(saved.Data.Id);
        Assert.True(healthyDetail.Succeeded, healthyDetail.Message);
        Assert.Equal(72m, Assert.Single(healthyDetail.Data!.Lines).TotalValue);
        fixture.CanViewCost = false;
        var restricted = await fixture.Service.GetAsync(saved.Data.Id);
        Assert.True(restricted.Succeeded, restricted.Message);
        Assert.False(restricted.Data!.CanViewCost);
        Assert.Null(Assert.Single(restricted.Data.Lines).TotalValue);
        fixture.CanViewCost = true;

        // A masked amount must not turn a document with missing posting identity into a successful retry.
        var postingId = posted.Data.PostingId;
        Assert.NotNull(postingId);
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
            await db.ProductionFinishedGoodReceiptRows.Where(x => x.BatchId == saved.Data.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.PostingId, (long?)null));
        var missingOwner = await fixture.Service.GetAsync(saved.Data.Id);
        Assert.False(missingOwner.Succeeded);
        Assert.Contains("posting identity", missingOwner.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var missingOwnerRetry = await fixture.Service.PostAsync(postRequest);
        Assert.False(missingOwnerRetry.Succeeded);
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
            await db.ProductionFinishedGoodReceiptRows.Where(x => x.BatchId == saved.Data.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.PostingId, postingId));

        DateTime? originalSeal;
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            var owner = await db.StockPostings.SingleAsync(x => x.Id == posted.Data.PostingId);
            originalSeal = owner.SealedAtUtc;
            owner.SealedAtUtc = null;
            await db.SaveChangesAsync();
        }
        var unsealedDetail = await fixture.Service.GetAsync(saved.Data.Id);
        Assert.True(unsealedDetail.Succeeded, unsealedDetail.Message);
        Assert.Null(Assert.Single(unsealedDetail.Data!.Lines).TotalValue);
        Assert.Contains(unsealedDetail.Data.Warnings, x => x.Contains("ledger", StringComparison.OrdinalIgnoreCase));
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            (await db.StockPostings.SingleAsync(x => x.Id == posted.Data.PostingId)).SealedAtUtc = originalSeal;
            await db.SaveChangesAsync();
        }

        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            var seq = (await db.StockPostings.AsNoTracking()
                .Where(x => x.CompanyCode == fixture.Company && x.BranchCode == "HQ")
                .MaxAsync(x => (long?)x.PostingSequence) ?? 0L) + 1L;
            var now = DateTime.UtcNow;
            var day = new DateTime(2026, 9, 5);
            var retiredPosting = new StockPosting
            {
                CompanyCode = fixture.Company, BranchCode = "HQ", LedgerEpochId = retiredEpochId,
                PostingSequence = seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                RequestFingerprint = new string('A', 64), SourceModule = "INVENTORY",
                SourceDocumentType = "MR", SourceDocumentId = "RET-FG", SourceDocumentNo = "RET-FG",
                DocumentRevision = 1, PostingRole = "PRIMARY", SourceSnapshotJson = "{}",
                SourceSnapshotHash = new string('B', 64), EffectiveAt = day, BusinessDate = day,
                PeriodKey = "2026-09", PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
            };
            db.StockPostings.Add(retiredPosting);
            await db.SaveChangesAsync();
            db.StockValuationFacts.Add(new StockValuationFact
            {
                CompanyCode = fixture.Company, BranchCode = "HQ", LedgerEpochId = retiredEpochId,
                StockPostingId = retiredPosting.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                SourceDocumentType = "MR", SourceDocumentId = "RET-FG", SourceDocumentNo = "RET-FG",
                EffectiveAt = day, BusinessDate = day, PeriodKey = "2026-09",
                ItemCode = "FG-1", BaseUom = "EA", MovementCode = "MR", Direction = 1, BaseQty = 1m,
                CostMethod = StockCostMethods.MovingAverage, UnitCost = 10m, CostAmount = 10m, BaseCostAmount = 10m,
                ValuationSource = StockValuationSources.MovingAverage, ValuationStatus = StockValuationStatuses.Valued,
                CreatedAtUtc = now, CreatedBy = "tester"
            });
            await db.SaveChangesAsync();
        }

        var crossEpoch = await fixture.Service.GetCostTraceAsync(saved.Data.Id, sourceId);
        Assert.False(crossEpoch.Succeeded);
        Assert.Null(crossEpoch.Data);
        Assert.Contains("epoch", crossEpoch.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var crossEpochDetail = await fixture.Service.GetAsync(saved.Data.Id);
        Assert.True(crossEpochDetail.Succeeded, crossEpochDetail.Message);
        Assert.Null(Assert.Single(crossEpochDetail.Data!.Lines).TotalValue);
        Assert.Contains(crossEpochDetail.Data.Warnings, x => x.Contains("ledger", StringComparison.OrdinalIgnoreCase));
        int postingsBeforeRetry;
        decimal poolQuantityBeforeRetry;
        decimal poolValueBeforeRetry;
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            postingsBeforeRetry = await db.StockPostings.CountAsync(x => x.CompanyCode == fixture.Company);
            var pool = await db.ProductionBalLots.SingleAsync(x => x.Uid == fixture.PoolId);
            poolQuantityBeforeRetry = pool.BaseQty;
            poolValueBeforeRetry = pool.TotalCost;
        }
        var replay = await fixture.Service.PostAsync(postRequest);
        Assert.True(replay.Succeeded, replay.Message);
        Assert.Equal(posted.Data.PostingId, replay.Data!.PostingId);
        Assert.Null(Assert.Single(replay.Data.Lines).TotalValue);
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            Assert.Equal(postingsBeforeRetry, await db.StockPostings.CountAsync(x => x.CompanyCode == fixture.Company));
            var pool = await db.ProductionBalLots.SingleAsync(x => x.Uid == fixture.PoolId);
            Assert.Equal((poolQuantityBeforeRetry, poolValueBeforeRetry), (pool.BaseQty, pool.TotalCost));
        }

        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            await db.StockLedgerEpochs.Where(x => x.Id == activeEpochId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, StockLedgerEpochStatuses.Retired));
        }
        var noActive = await fixture.Service.GetCostTraceAsync(saved.Data.Id, sourceId);
        Assert.False(noActive.Succeeded);
        Assert.Null(noActive.Data);
        Assert.Contains("epoch", noActive.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var noActiveDetail = await fixture.Service.GetAsync(saved.Data.Id);
        Assert.True(noActiveDetail.Succeeded, noActiveDetail.Message);
        Assert.Null(Assert.Single(noActiveDetail.Data!.Lines).TotalValue);
        Assert.Contains(noActiveDetail.Data.Warnings, x => x.Contains("ledger", StringComparison.OrdinalIgnoreCase));
        var noActiveReplay = await fixture.Service.PostAsync(postRequest);
        Assert.True(noActiveReplay.Succeeded, noActiveReplay.Message);
        Assert.Equal(posted.Data.PostingId, noActiveReplay.Data!.PostingId);
        Assert.Null(Assert.Single(noActiveReplay.Data.Lines).TotalValue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Posted_detail_reads_effective_cost_and_legacy_rollback_rejects_restatement(
        bool restateProduction)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new SqliteUnicodeLiteralInterceptor())
            .Options);
        var fixture = await FinishedGoodReceiptSqlServerTests.CreateFixtureAsync(factory,
            valueInventory: true);
        var saved = await fixture.Service.SaveAsync(fixture.Draft(6m));
        Assert.True(saved.Succeeded, saved.Message);
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE PrFinishedGoodReceipt SET RowVersion = X'01' WHERE BatchId = {saved.Data!.Id};");
        var draft = await fixture.Service.GetAsync(saved.Data!.Id);
        Assert.True(draft.Succeeded, draft.Message);
        var posted = await fixture.Service.PostAsync(new(saved.Data!.Id,
            draft.Data!.RowVersion, Guid.NewGuid()));
        Assert.True(posted.Succeeded, posted.Message);
        var originalValue = Assert.Single(posted.Data!.Lines).TotalValue!.Value;

        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var fact = await db.ProductionFinishedGoodFactRows.SingleAsync(x =>
                x.BatchId == saved.Data.Id && x.ReversesFactId == null);
            var movement = await db.ProductionBalLotMovements.SingleAsync(x =>
                x.Uid == fact.ProductionMovementId);
            var owner = await db.StockPostings.SingleAsync(x => x.Id == fact.StockPostingId);
            var context = await BeginReplayRootAsync(db, fixture.Company, owner);
            var correctedValue = originalValue + 1m;
            if (restateProduction)
            {
                var current = (await ProductionEffectiveCostResolver.ResolveAsync(db,
                    fixture.Company, "HQ", [movement.Uid]))[movement.Uid];
                await ProductionCostRestatementWriter.AppendWithinRootAsync(context,
                    current, correctedValue,
                    StockLedgerPrecision.Money(correctedValue / movement.BaseQty));
            }
            else
            {
                var receiptFact = await db.StockValuationFacts.AsNoTracking()
                    .SingleAsync(x => x.InventoryHistoryId == fact.InventoryHistoryId
                        && x.StockPostingId == owner.Id
                        && x.ReversesValuationFactId == null);
                var correction = await StockReplayWacReceiptRestatementWriter.AppendAsync(
                    context, fact.InventoryHistoryId, receiptFact.Id, correctedValue,
                    StockValuationSources.ProductionActual, 10, 11);
                Assert.NotNull(correction?.ActiveDelta);
            }
            context.Posting.SealedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        var detail = await fixture.Service.GetAsync(saved.Data.Id);
        Assert.True(detail.Succeeded, detail.Message);
        Assert.Equal(restateProduction ? originalValue + 1m : originalValue,
            Assert.Single(detail.Data!.Lines).TotalValue);
        var rollback = await fixture.Service.RollbackAsync(new(saved.Data.Id,
            detail.Data.RowVersion, Guid.NewGuid(), "Corrected cost requires replay-aware rollback"));
        Assert.False(rollback.Succeeded);
        Assert.Contains(restateProduction ? "corrected Production cost"
            : "corrected Inventory valuation", rollback.Message,
            StringComparison.OrdinalIgnoreCase);
        await using var verify = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync();
        Assert.Equal(originalValue, (await verify.ProductionFinishedGoodFactRows.AsNoTracking()
            .SingleAsync(x => x.BatchId == saved.Data.Id && x.ReversesFactId == null)).TotalValue);
        Assert.False(await verify.ProductionFinishedGoodFactRows.AsNoTracking()
            .AnyAsync(x => x.BatchId == saved.Data.Id && x.ReversesFactId != null));
    }

    [Theory]
    [InlineData(130, 6, 0)]
    [InlineData(110, 6, 0)]
    [InlineData(130, 10, 0)]
    [InlineData(130, 6, 1)]
    [InlineData(130, 6, 2)]
    [InlineData(130, 6, 3)]
    public async Task Corrected_terminal_wac_receipt_rolls_back_only_with_owned_matching_values(
        decimal correctedSourceValue, decimal finishedQty, int refusalCase)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection).AddInterceptors(new SqliteUnicodeLiteralInterceptor()).Options);
        var fixture = await FinishedGoodReceiptSqlServerTests.CreateFixtureAsync(factory,
            valueInventory: true, singleContribution: true);
        var saved = await fixture.Service.SaveAsync(fixture.Draft(finishedQty));
        Assert.True(saved.Succeeded, saved.Message);
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE PrFinishedGoodReceipt SET RowVersion = X'01' WHERE BatchId = {saved.Data!.Id};");
        var draft = await fixture.Service.GetAsync(saved.Data!.Id);
        var posted = await fixture.Service.PostAsync(new(saved.Data.Id,
            draft.Data!.RowVersion, Guid.NewGuid()));
        Assert.True(posted.Succeeded, posted.Message);

        long originalReceiptId;
        long deltaId;
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var fact = await db.ProductionFinishedGoodFactRows.AsNoTracking()
                .SingleAsync(f => f.BatchId == saved.Data.Id && f.ReversesFactId == null);
            var outbound = await db.ProductionBalLotMovements.AsNoTracking()
                .SingleAsync(m => m.Uid == fact.ProductionMovementId);
            var inbound = await db.ProductionBalLotMovements.AsNoTracking().SingleAsync(m =>
                m.ProductionBalLotId == outbound.ProductionBalLotId
                && m.MovementType == ProductionBalLotMovementTypes.Produce);
            var owner = await db.StockPostings.AsNoTracking().SingleAsync(p => p.Id == fact.StockPostingId);
            var context = await BeginReplayRootAsync(db, fixture.Company, owner, inventoryRoot: refusalCase != 3);
            var currentInbound = (await ProductionEffectiveCostResolver.ResolveAsync(db,
                fixture.Company, "HQ", [inbound.Uid]))[inbound.Uid];
            await ProductionCostRestatementWriter.AppendWithinRootAsync(context,
                currentInbound, correctedSourceValue, correctedSourceValue / 10m);
            var projection = await ProductionFinishedGoodSourceCostAuthority.ReadWithinRootAsync(
                context, saved.Data.Id);
            var statePlan = await ProductionFinishedGoodTerminalWacStatePlanner.PrepareWithinRootAsync(
                context, saved.Data.Id);
            var corrected = await ProductionFinishedGoodWacReceiptCorrection.AppendWithinRootAsync(
                context, fact.InventoryHistoryId, projection.OriginalInventoryValuationFactId,
                correctedSourceValue * finishedQty / 10m, 20, 21);
            Assert.NotNull(corrected?.ActiveDelta);
            originalReceiptId = projection.OriginalInventoryValuationFactId;
            deltaId = corrected.ActiveDelta!.Id;
            var expectedFg = (await ProductionEffectiveCostResolver.ResolveAsync(db,
                fixture.Company, "HQ", [outbound.Uid]))[outbound.Uid];
            await ProductionFinishedGoodCostCorrectionWriter.AppendWithinRootAsync(
                context, saved.Data.Id, expectedFg);
            await ProductionFinishedGoodTerminalWacStatePlanner.ApplyWithinRootAsync(context, statePlan);
            context.Posting.SealedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
            if (refusalCase == 1)
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"DELETE FROM StockReplayEffect WHERE AffectedEntityType = {StockReplayEffectTypes.StockValuationFact} AND AffectedEntityId = {deltaId};");
            await transaction.CommitAsync();
        }

        if (refusalCase == 2)
        {
            await using var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync();
            db.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
            {
                CompanyCode = fixture.Company, BranchCode = "HQ", Status = IvPeriodCloseStatuses.Closed,
                PeriodFrom = new DateTime(2026, 10, 1), PeriodTo = new DateTime(2026, 10, 31)
            });
            await db.SaveChangesAsync();
            fixture.Now = new DateTime(2026, 11, 1, 10, 0, 0);
        }

        var detail = await fixture.Service.GetAsync(saved.Data.Id);
        var correctedFinishedValue = correctedSourceValue * finishedQty / 10m;
        var originalFinishedValue = 120m * finishedQty / 10m;
        Assert.Equal(correctedFinishedValue, Assert.Single(detail.Data!.Lines).TotalValue);
        var request = new FinishedGoodReceiptCommand(saved.Data.Id, detail.Data.RowVersion,
            Guid.NewGuid(), "Reverse corrected finished goods");
        var rollback = await fixture.Service.RollbackAsync(request);
        await using var verify = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync();
        var stockState = await verify.StockCostStates.AsNoTracking().SingleAsync(s =>
            s.CompanyCode == fixture.Company && s.BranchCode == "HQ" && s.ItemCode == "FG");
        var pool = await verify.ProductionBalLots.AsNoTracking().SingleAsync(p => p.Uid == fixture.PoolId);
        if (refusalCase != 0)
        {
            Assert.False(rollback.Succeeded);
            Assert.Equal(finishedQty, stockState.OnHandBaseQty);
            Assert.Equal(correctedFinishedValue, stockState.InventoryValue);
            Assert.Equal(correctedSourceValue - correctedFinishedValue, pool.TotalCost);
            Assert.False(await verify.ProductionFinishedGoodFactRows.AsNoTracking()
                .AnyAsync(f => f.BatchId == saved.Data.Id && f.ReversesFactId != null));
            return;
        }
        Assert.True(rollback.Succeeded, rollback.Message);
        Assert.Equal(IvBatchStatuses.New, rollback.Data!.Status);
        Assert.Equal(0m, stockState.OnHandBaseQty);
        Assert.Equal(0m, stockState.InventoryValue);
        Assert.Equal(10m, pool.BaseQty);
        Assert.Equal(correctedSourceValue, pool.TotalCost);
        var reverseFact = await verify.ProductionFinishedGoodFactRows.AsNoTracking()
            .SingleAsync(f => f.BatchId == saved.Data.Id && f.ReversesFactId != null);
        Assert.Equal(correctedFinishedValue, reverseFact.TotalValue);
        var reversal = await verify.StockValuationFacts.AsNoTracking()
            .SingleAsync(f => f.ReversesValuationFactId == deltaId);
        Assert.Equal(originalFinishedValue - correctedFinishedValue, reversal.SignedValue);
        Assert.Equal(originalReceiptId, reversal.OriginalValuationFactId);
        Assert.True(await verify.StockReplayEffects.AsNoTracking().AnyAsync(e =>
            e.AffectedEntityType == StockReplayEffectTypes.StockValuationFact
            && e.AffectedEntityId == reversal.Id && e.OriginalEntityId == originalReceiptId));
        var retry = await fixture.Service.RollbackAsync(request);
        Assert.True(retry.Succeeded, retry.Message);
        Assert.Equal(IvBatchStatuses.New, retry.Data!.Status);
    }

    [Fact]
    public async Task Uncorrected_valued_receipt_can_still_roll_back()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new SqliteUnicodeLiteralInterceptor())
            .Options);
        var fixture = await FinishedGoodReceiptSqlServerTests.CreateFixtureAsync(factory,
            valueInventory: true);
        var saved = await fixture.Service.SaveAsync(fixture.Draft(6m));
        Assert.True(saved.Succeeded, saved.Message);
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE PrFinishedGoodReceipt SET RowVersion = X'01' WHERE BatchId = {saved.Data!.Id};");
        var draft = await fixture.Service.GetAsync(saved.Data!.Id);
        Assert.True(draft.Succeeded, draft.Message);
        var posted = await fixture.Service.PostAsync(new(saved.Data.Id,
            draft.Data!.RowVersion, Guid.NewGuid()));
        Assert.True(posted.Succeeded, posted.Message);
        var rolledBack = await fixture.Service.RollbackAsync(new(saved.Data.Id,
            posted.Data!.RowVersion, Guid.NewGuid(), "Unchanged receipt"));
        Assert.True(rolledBack.Succeeded, rolledBack.Message);
        Assert.Equal(IvBatchStatuses.New, rolledBack.Data!.Status);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Isolated_finished_good_value_follows_exact_corrected_wip_source(
        bool singleContribution, bool laterContribution)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new SqliteUnicodeLiteralInterceptor())
            .Options);
        var fixture = await FinishedGoodReceiptSqlServerTests.CreateFixtureAsync(factory,
            valueInventory: true, singleContribution: singleContribution);
        var saved = await fixture.Service.SaveAsync(fixture.Draft(6m));
        Assert.True(saved.Succeeded, saved.Message);
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE PrFinishedGoodReceipt SET RowVersion = X'01' WHERE BatchId = {saved.Data!.Id};");
        var draft = await fixture.Service.GetAsync(saved.Data!.Id);
        Assert.True(draft.Succeeded, draft.Message);
        var posted = await fixture.Service.PostAsync(new(saved.Data.Id,
            draft.Data!.RowVersion, Guid.NewGuid()));
        Assert.True(posted.Succeeded, posted.Message);
        Assert.Equal(72m, Assert.Single(posted.Data!.Lines).TotalValue);
        if (laterContribution)
            await fixture.AddContribution(2m, 14m, new DateTime(2026, 10, 4, 10, 0, 0));

        await using var replayDb = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync();
        await using var transaction = await replayDb.Database.BeginTransactionAsync();
        var fact = await replayDb.ProductionFinishedGoodFactRows.AsNoTracking()
            .SingleAsync(x => x.BatchId == saved.Data.Id && x.ReversesFactId == null);
        var outbound = await replayDb.ProductionBalLotMovements.AsNoTracking()
            .SingleAsync(x => x.Uid == fact.ProductionMovementId);
        var inbounds = await replayDb.ProductionBalLotMovements.AsNoTracking()
            .Where(x => x.ProductionBalLotId == outbound.ProductionBalLotId
                && x.MovementType == ProductionBalLotMovementTypes.Produce)
            .OrderBy(x => x.Uid).ToArrayAsync();
        var inbound = inbounds[laterContribution ? ^2 : ^1];
        var owner = await replayDb.StockPostings.AsNoTracking()
            .SingleAsync(x => x.Id == fact.StockPostingId);
        var context = await BeginReplayRootAsync(replayDb, fixture.Company, owner);
        var original = await ProductionFinishedGoodSourceCostAuthority.ReadWithinRootAsync(
            context, saved.Data.Id);
        Assert.Equal(singleContribution ? 1 : 3, original.SourceMovementIds.Count);
        Assert.Equal(72m, original.CorrectedFinishedGoodValue);
        Assert.Equal(laterContribution ? 62m : 48m,
            original.ProjectedRemainingPoolValue);
        Assert.Equal(fact.InventoryHistoryId, original.InventoryHistoryId);

        var current = (await ProductionEffectiveCostResolver.ResolveAsync(replayDb,
            fixture.Company, "HQ", [inbound.Uid]))[inbound.Uid];
        await ProductionCostRestatementWriter.AppendWithinRootAsync(context,
            current, current.TotalCost + 10m,
            StockLedgerPrecision.Money((current.TotalCost + 10m) / inbound.BaseQty));
        var corrected = await ProductionFinishedGoodSourceCostAuthority.ReadWithinRootAsync(
            context, saved.Data.Id);
        Assert.Contains(inbound.Uid, corrected.SourceMovementIds);
        Assert.Equal(130m, corrected.CorrectedSourceValue);
        Assert.Equal(78m, corrected.CorrectedFinishedGoodValue);
        Assert.Equal(laterContribution ? 66m : 52m,
            corrected.ProjectedRemainingPoolValue);

        if (laterContribution)
        {
            await transaction.CreateSavepointAsync("before_later_fg_source_correction");
            var later = inbounds[^1];
            var currentLater = (await ProductionEffectiveCostResolver.ResolveAsync(replayDb,
                fixture.Company, "HQ", [later.Uid]))[later.Uid];
            await ProductionCostRestatementWriter.AppendWithinRootAsync(context,
                currentLater, currentLater.TotalCost + 1m,
                StockLedgerPrecision.Money((currentLater.TotalCost + 1m)
                    / later.BaseQty));
            var mixed = await Assert.ThrowsAsync<StockLedgerException>(() =>
                ProductionFinishedGoodSourceCostAuthority.ReadWithinRootAsync(
                    context, saved.Data.Id));
            Assert.Equal(StockLedgerErrorCodes.LedgerMismatch, mixed.Error.Code);
            await transaction.RollbackToSavepointAsync(
                "before_later_fg_source_correction");
            replayDb.ChangeTracker.Clear();
        }

        await transaction.CreateSavepointAsync("before_missing_fg_edge");
        var allocation = await replayDb.ProductionMovementAllocations.FirstAsync(x =>
            x.OutboundMovementId == outbound.Uid && x.ReversesAllocationId == null);
        replayDb.ProductionMovementAllocations.Remove(allocation);
        await replayDb.SaveChangesAsync();
        var missingEdge = await Assert.ThrowsAsync<StockLedgerException>(() =>
            ProductionFinishedGoodSourceCostAuthority.ReadWithinRootAsync(
                context, saved.Data.Id));
        Assert.Equal(StockLedgerErrorCodes.LedgerMismatch, missingEdge.Error.Code);
        await transaction.RollbackToSavepointAsync("before_missing_fg_edge");
        replayDb.ChangeTracker.Clear();

        var expectedFg = (await ProductionEffectiveCostResolver.ResolveAsync(replayDb,
            fixture.Company, "HQ", [outbound.Uid]))[outbound.Uid];
        var missingReceipt = await Assert.ThrowsAsync<StockLedgerException>(() =>
            ProductionFinishedGoodCostCorrectionWriter.AppendWithinRootAsync(
                context, saved.Data.Id, expectedFg));
        Assert.Equal(StockLedgerErrorCodes.LedgerMismatch, missingReceipt.Error.Code);
        await transaction.CreateSavepointAsync("before_wrong_fg_receipt_value");
        var wrongReceipt = await StockReplayWacReceiptRestatementWriter.AppendAsync(
            context, fact.InventoryHistoryId, corrected.OriginalInventoryValuationFactId,
            corrected.CorrectedFinishedGoodValue + 1m,
            StockValuationSources.ProductionActual, 20, 21);
        Assert.NotNull(wrongReceipt?.ActiveDelta);
        await replayDb.SaveChangesAsync();
        var wrongValue = await Assert.ThrowsAsync<StockLedgerException>(() =>
            ProductionFinishedGoodCostCorrectionWriter.AppendWithinRootAsync(
                context, saved.Data.Id, expectedFg));
        Assert.Equal(StockLedgerErrorCodes.LedgerMismatch, wrongValue.Error.Code);
        Assert.False(await replayDb.ProductionCostRestatementFacts.AsNoTracking()
            .AnyAsync(x => x.ProductionBalLotMovementId == outbound.Uid));
        await transaction.RollbackToSavepointAsync("before_wrong_fg_receipt_value");
        replayDb.ChangeTracker.Clear();
        var statePlan = await ProductionFinishedGoodTerminalWacStatePlanner
            .PrepareWithinRootAsync(context, saved.Data.Id);
        var receiptCorrection = await StockReplayWacReceiptRestatementWriter.AppendAsync(
            context, fact.InventoryHistoryId, corrected.OriginalInventoryValuationFactId,
            corrected.CorrectedFinishedGoodValue,
            StockValuationSources.ProductionActual, 20, 21);
        Assert.NotNull(receiptCorrection?.ActiveDelta);
        await replayDb.SaveChangesAsync();
        var missingProductionCorrection = await Assert.ThrowsAsync<StockLedgerException>(() =>
            ProductionFinishedGoodTerminalWacStatePlanner.ApplyWithinRootAsync(
                context, statePlan));
        Assert.Equal(StockLedgerErrorCodes.LedgerMismatch,
            missingProductionCorrection.Error.Code);
        var write = await ProductionFinishedGoodCostCorrectionWriter.AppendWithinRootAsync(
            context, saved.Data.Id, expectedFg);
        Assert.NotNull(write.FinishedGoodCost.Replacement);
        Assert.Equal(78m, write.CorrectedFinishedGoodValue);
        Assert.Equal(laterContribution ? 66m : 52m, write.RemainingPoolValue);
        Assert.Equal(78m, (await ProductionEffectiveCostResolver.ResolveAsync(replayDb,
            fixture.Company, "HQ", [outbound.Uid]))[outbound.Uid].TotalCost);
        var remaining = await replayDb.ProductionBalLots.AsNoTracking()
            .SingleAsync(x => x.Uid == fixture.PoolId);
        Assert.Equal(laterContribution ? 66m : 52m, remaining.TotalCost);
        Assert.Equal(laterContribution ? 66m : 52m,
            (await replayDb.ProductionPoolValuationRows.AsNoTracking()
            .SingleAsync(x => x.ProductionBalLotId == fixture.PoolId)).TrackedValue);
        var retry = await ProductionFinishedGoodCostCorrectionWriter.AppendWithinRootAsync(
            context, saved.Data.Id, expectedFg);
        Assert.Null(retry.FinishedGoodCost.Replacement);
        var priorState = await replayDb.StockCostStates.AsNoTracking().SingleAsync(x =>
            x.CompanyCode == fixture.Company && x.BranchCode == "HQ"
                && x.ItemCode == statePlan.Permit.ItemCode);
        Assert.Equal(72m, priorState.InventoryValue);
        await ProductionFinishedGoodTerminalWacStatePlanner.ApplyWithinRootAsync(
            context, statePlan);
        var correctedState = await replayDb.StockCostStates.AsNoTracking().SingleAsync(x =>
            x.CompanyCode == fixture.Company && x.BranchCode == "HQ"
                && x.ItemCode == statePlan.Permit.ItemCode);
        Assert.Equal(6m, correctedState.OnHandBaseQty);
        Assert.Equal(78m, correctedState.InventoryValue);
        Assert.Equal(13m, correctedState.AverageUnitCost);
        Assert.Equal(13m, correctedState.CurrentUnitCost);
        Assert.Equal(receiptCorrection.ActiveDelta!.Id,
            correctedState.LastValuationFactId);
        await ProductionFinishedGoodTerminalWacStatePlanner.ApplyWithinRootAsync(
            context, statePlan);
        Assert.Equal(78m, (await replayDb.StockCostStates.AsNoTracking()
            .SingleAsync(x => x.CompanyCode == fixture.Company && x.BranchCode == "HQ"
                && x.ItemCode == statePlan.Permit.ItemCode)).InventoryValue);
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task Sub_precision_finished_good_delta_stays_in_wip_without_inventory_delta()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new SqliteUnicodeLiteralInterceptor())
            .Options);
        var fixture = await FinishedGoodReceiptSqlServerTests.CreateFixtureAsync(factory,
            valueInventory: true, singleContribution: true,
            singleContributionQty: 10_000_000m,
            singleContributionValue: 120_000_000m);
        var saved = await fixture.Service.SaveAsync(fixture.Draft(1m));
        Assert.True(saved.Succeeded, saved.Message);
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE PrFinishedGoodReceipt SET RowVersion = X'01' WHERE BatchId = {saved.Data!.Id};");
        var draft = await fixture.Service.GetAsync(saved.Data!.Id);
        Assert.True(draft.Succeeded, draft.Message);
        var posted = await fixture.Service.PostAsync(new(saved.Data.Id,
            draft.Data!.RowVersion, Guid.NewGuid()));
        Assert.True(posted.Succeeded, posted.Message);
        Assert.Equal(12m, Assert.Single(posted.Data!.Lines).TotalValue);

        await using var replayDb = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync();
        await using var transaction = await replayDb.Database.BeginTransactionAsync();
        var fact = await replayDb.ProductionFinishedGoodFactRows.AsNoTracking()
            .SingleAsync(x => x.BatchId == saved.Data.Id && x.ReversesFactId == null);
        var outbound = await replayDb.ProductionBalLotMovements.AsNoTracking()
            .SingleAsync(x => x.Uid == fact.ProductionMovementId);
        var inbound = await replayDb.ProductionBalLotMovements.AsNoTracking()
            .SingleAsync(x => x.ProductionBalLotId == outbound.ProductionBalLotId
                && x.MovementType == ProductionBalLotMovementTypes.Produce);
        var owner = await replayDb.StockPostings.AsNoTracking()
            .SingleAsync(x => x.Id == fact.StockPostingId);
        var context = await BeginReplayRootAsync(replayDb, fixture.Company, owner);
        var currentSource = (await ProductionEffectiveCostResolver.ResolveAsync(replayDb,
            fixture.Company, "HQ", [inbound.Uid]))[inbound.Uid];
        await ProductionCostRestatementWriter.AppendWithinRootAsync(context,
            currentSource, 120_000_001m,
            StockLedgerPrecision.Money(120_000_001m / inbound.BaseQty));
        var projection = await ProductionFinishedGoodSourceCostAuthority.ReadWithinRootAsync(
            context, saved.Data.Id);
        Assert.Equal(12m, projection.CorrectedFinishedGoodValue);
        Assert.Equal(119_999_989m, projection.ProjectedRemainingPoolValue);
        var statePlan = await ProductionFinishedGoodTerminalWacStatePlanner
            .PrepareWithinRootAsync(context, saved.Data.Id);
        var expectedFg = (await ProductionEffectiveCostResolver.ResolveAsync(replayDb,
            fixture.Company, "HQ", [outbound.Uid]))[outbound.Uid];
        var write = await ProductionFinishedGoodCostCorrectionWriter.AppendWithinRootAsync(
            context, saved.Data.Id, expectedFg);
        Assert.Null(write.FinishedGoodCost.Replacement);
        Assert.Equal(119_999_989m, write.RemainingPoolValue);
        Assert.Equal(119_999_989m, (await replayDb.ProductionBalLots.AsNoTracking()
            .SingleAsync(x => x.Uid == fixture.PoolId)).TotalCost);
        Assert.Equal(119_999_989m,
            (await ProductionFinishedGoodSourceCostAuthority.ReadWithinRootAsync(
                context, saved.Data.Id)).ProjectedRemainingPoolValue);
        var retry = await ProductionFinishedGoodCostCorrectionWriter.AppendWithinRootAsync(
            context, saved.Data.Id, expectedFg);
        Assert.Null(retry.FinishedGoodCost.Replacement);
        await ProductionFinishedGoodTerminalWacStatePlanner.ApplyWithinRootAsync(
            context, statePlan);
        Assert.False(await replayDb.StockValuationFacts.AsNoTracking().AnyAsync(x =>
            x.StockPostingId == context.Posting.Id
                && x.OriginalValuationFactId == projection.OriginalInventoryValuationFactId));
        var state = await replayDb.StockCostStates.AsNoTracking().SingleAsync(x =>
            x.CompanyCode == fixture.Company && x.BranchCode == "HQ"
                && x.ItemCode == statePlan.Permit.ItemCode);
        Assert.Equal(1m, state.OnHandBaseQty);
        Assert.Equal(12m, state.InventoryValue);
        await transaction.RollbackAsync();
    }

    private static async Task<StockPostingContext> BeginReplayRootAsync(
        AppDbContext db, string company, StockPosting owner, bool inventoryRoot = false)
    {
        var epoch = await db.StockLedgerEpochs.SingleAsync();
        var counter = await db.StockPostingBranchSequences.SingleAsync();
        var rootAt = owner.EffectiveAt.AddHours(-2);
        var root = new StockPosting
        {
            CompanyCode = company, BranchCode = "HQ", LedgerEpochId = epoch.Id,
            PostingSequence = ++counter.LastSequence, RequestId = Guid.NewGuid(),
            CommandType = "FG_RESTATEMENT_TEST", RequestFingerprint = new string('C', 64),
            SourceModule = inventoryRoot ? "INVENTORY" : "PRODUCTION",
            SourceDocumentType = inventoryRoot ? IvTrxTypes.MiscellaneousReceipt : "TEST",
            SourceDocumentId = "FG-COST", SourceDocumentNo = "FG-COST",
            DocumentRevision = 1, SourceSnapshotJson = "{}",
            SourceSnapshotHash = new string('D', 64), EffectiveAt = rootAt,
            BusinessDate = rootAt.Date, PeriodKey = "2026-10",
            PostedAtUtc = DateTime.UtcNow, PostedBy = "test"
        };
        db.StockPostings.Add(root);
        await db.SaveChangesAsync();
        db.StockReplayRuns.Add(new StockReplayRun
        {
            CompanyCode = company, BranchCode = "HQ",
            RootStockPostingId = root.Id, RootRequestId = root.RequestId,
            RootDocumentType = root.SourceDocumentType,
            RootDocumentId = root.SourceDocumentId,
            EarliestEffectiveAt = rootAt, LatestEffectiveAt = owner.EffectiveAt,
            PlanHash = new string('E', 64), CreatedAtUtc = DateTime.UtcNow,
            CreatedBy = "test"
        });
        await db.SaveChangesAsync();
        return new StockPostingContext(db, epoch, root, "test");
    }

    private sealed class SqliteUnicodeLiteralInterceptor : DbCommandInterceptor
    {
        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            command.CommandText = command.CommandText.Replace("N'", "'", StringComparison.Ordinal);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            command.CommandText = command.CommandText.Replace("N'", "'", StringComparison.Ordinal);
            return ValueTask.FromResult(result);
        }
    }
}

[Trait(TestCategories.Name, TestCategories.Production)]
[Trait(TestCategories.Name, TestCategories.SqlServer)]
public sealed class FinishedGoodReceiptSqlServerTests
{
    private static readonly DateTime BusinessDate = new(2026, 10, 4, 10, 0, 0);
    private static async Task<Fixture?> CreateAsync(bool lotControlled = false, string? existingCompany = null, string branch = "HQ")
    {
        var cs = Environment.GetEnvironmentVariable("ConnectionStrings__SqlServerTestConnection");
        if (string.IsNullOrWhiteSpace(cs))
        {
            Assert.False(Environment.GetEnvironmentVariable("ERPWEB_REQUIRE_SQLSERVER_TESTS") == "1", "FG tests require an isolated SQL Server test connection.");
            return null;
        }
        Assert.Contains("test", new SqlConnectionStringBuilder(cs).InitialCatalog, StringComparison.OrdinalIgnoreCase);
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(cs).Options);
        return await CreateFixtureAsync(factory, lotControlled, existingCompany, branch, valueInventory: true);
    }

    internal static async Task<Fixture> CreateFixtureAsync(TestDbContextFactory factory,
        bool lotControlled = false, string? existingCompany = null, string branch = "HQ",
        bool valueInventory = false, bool singleContribution = false,
        decimal singleContributionQty = 10m,
        decimal singleContributionValue = 120m,
        IQaFgAuthorization? qaFg = null,
        IQaLogicalHoldAuthorization? qaHold = null,
        IQaPhysicalHoldAuthorization? qaPhysical = null)
    {
        await using var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync(); await db.Database.EnsureCreatedAsync();
        var company = existingCompany;
        if (company is null)
        {
            do
            {
                company = "F" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
            }
            while (await db.ProductionWorkOrders.AnyAsync(x => x.CompanyCode == company)
                || await db.IvWarehouses.AnyAsync(x => x.CompanyCode == company));
        }
        var order = new ProductionWorkOrder { CompanyCode = company, BranchCode = branch, WorkOrderNo = "WO-FG-" + branch, Status = "COMPLETED",
            ProductCode = "FG", PlannedQty = 10, OutputUom = "EA", CreatedBy = "TEST" };
        var bom = await db.PrBomHdrs.FirstOrDefaultAsync(x => x.CompanyCode == company && x.ProdCode == "FG");
        if (bom is null) { bom = new PrBomHdr { CompanyCode = company, ProdCode = "FG", DefinitionCode = "FG", BaseQty = 1, BaseUom = "EA" }; db.PrBomHdrs.Add(bom); await db.SaveChangesAsync(); }
        order.SourceBomHdrId = bom.Uid;
        db.ProductionWorkOrders.Add(order);
        if (!await db.IvStockMasters.AnyAsync(x => x.CompanyCode == company && x.ICode == "FG")) db.IvStockMasters.Add(new() { CompanyCode = company, ICode = "FG", StdUom = "EA", StockControl = true, LotControl = lotControlled });
        db.IvWarehouses.Add(new() { CompanyCode = company, BranchCode = branch, WarehouseCode = "WH" });
        var location = new ProductionLocation { CompanyCode = company, BranchCode = branch, Code = "FG", Description = "FG staging" };
        db.ProductionLocations.Add(location);
        await db.SaveChangesAsync();
        var route = new ProductionWorkOrderRouteStep { WorkOrderId = order.Uid, StageSequence = 1, WorkCentreCode = "WC", OutputItemCode = "FG", OutputUom = "EA", OutputType = "FINISHED_GOODS", OutputBaseUom = "EA", OutputConversionFactorToBase = 1 };
        db.ProductionWorkOrderRouteSteps.Add(route); await db.SaveChangesAsync();
        var operation = new ProductionWorkOrderOperation { WorkOrderId = order.Uid, RouteStepId = route.Uid, ProcessSequence = 1, IsFinalOperation = true,
            OperationCode = "PACK", WorkCentreCode = "WC", ProcessType = "MANUAL", PlannedOutputQty = 10, PlannedOutputUom = "EA" };
        db.ProductionWorkOrderOperations.Add(operation); await db.SaveChangesAsync();
        var pool = new ProductionBalLot { CompanyCode = company, BranchCode = branch, Kind = "WIP", ItemCode = "FG", Uom = "EA", BaseUom = "EA",
            ConversionFactorToBase = 1, WorkOrderId = order.Uid, WorkOrderNo = order.WorkOrderNo, ProducingRouteStepId = route.Uid,
            WorkOrderOperationId = operation.Uid, OutputType = "FINISHED_GOODS", BalanceStage = "FG_STAGING", StockStatusCode = "AVAILABLE",
            OriginType = "PRODUCED", PhysicalLotNo = "PROD-1", LotNo = "PROD-1", WorkCentreCode = "WC", ProcessCode = "PACK",
            ProductionLocationId = location.Id };
        db.ProductionBalLots.Add(pool); await db.SaveChangesAsync();
        db.StockLedgerEpochs.Add(new() { CompanyCode = company, BranchCode = branch, Version = 2, Status = "ACTIVE",
            EffectiveFrom = BusinessDate.AddDays(-1), MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('A', 64) });
        if (valueInventory) db.StockCostPolicyRevisions.Add(new()
        {
            CompanyCode = company, BranchCode = branch,
            CostMethod = StockCostMethods.MovingAverage,
            EffectiveFrom = BusinessDate.AddDays(-1).Date,
            Status = StockCostPolicyStatuses.Active,
            ApprovedBy = "TEST", ApprovedAtUtc = DateTime.UtcNow,
            CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
        });
        await db.SaveChangesAsync();
        var fixture = new Fixture(factory, company, order.Uid, pool.Uid, route.Uid,
            operation.Uid, branch, valueInventory, qaFg, qaHold, qaPhysical);
        // The third contributor remains unused by FIFO for a six-unit receipt, but it must
        // still be retained as a pooled-value dependency.
        if (singleContribution)
            await fixture.AddContribution(singleContributionQty, singleContributionValue);
        else
        {
            await fixture.AddContribution(3, 30);
            await fixture.AddContribution(3, 42);
            await fixture.AddContribution(4, 48);
        }
        return fixture;
    }

    [Fact]
    public async Task Partial_receipt_reopens_same_document_and_reposts_as_new_generation()
    {
        var f = await CreateAsync(); if (f is null) return;
        var saved = await f.Service.SaveAsync(f.Draft(6)); Assert.True(saved.Succeeded, saved.Message);
        var request = new FinishedGoodReceiptCommand(saved.Data!.Id, saved.Data.RowVersion, Guid.NewGuid());

        f.CanPostAccess = false;
        var deniedPost = await f.Service.PostAsync(request);
        Assert.False(deniedPost.Succeeded);
        Assert.Contains("Access denied", deniedPost.Message, StringComparison.OrdinalIgnoreCase);
        f.CanPostAccess = true;

        var newRollback = await f.Service.RollbackAsync(request with { Reason = "Cannot reverse a draft" });
        Assert.False(newRollback.Succeeded);
        Assert.Contains("Only POSTED FG receipts", newRollback.Message, StringComparison.OrdinalIgnoreCase);

        var posted = await f.Service.PostAsync(request); Assert.True(posted.Succeeded, posted.Message);
        Assert.Equal(72, posted.Data!.Lines.Single().TotalValue);
        var replay = await f.Service.PostAsync(request); Assert.True(replay.Succeeded, replay.Message); Assert.Equal(posted.Data.PostingId, replay.Data!.PostingId);
        f.CanViewCost = false;
        var restrictedReplay = await f.Service.PostAsync(request);
        Assert.True(restrictedReplay.Succeeded, restrictedReplay.Message); Assert.Null(restrictedReplay.Data!.Lines[0].TotalValue);
        f.CanViewCost = true;
        var postedAgain = await f.Service.PostAsync(request with { ExpectedVersion = posted.Data.RowVersion, RequestId = Guid.NewGuid() });
        Assert.False(postedAgain.Succeeded);
        Assert.Contains("Only NEW FG receipts", postedAgain.Message, StringComparison.OrdinalIgnoreCase);
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            var pool = await db.ProductionBalLots.SingleAsync(x => x.Uid == f.PoolId);
            Assert.Equal(4, pool.BaseQty); Assert.Equal(48, pool.TotalCost);
            var history = await db.IvTrxHistories.SingleAsync(x => x.CompanyCode == f.Company);
            Assert.Equal(72, history.ExactTransferredValue);
            Assert.Equal(3, await db.ProductionPoolDependencyRows.CountAsync(x => x.ConsumerMovementId == db.ProductionFinishedGoodFactRows.Where(y => y.BatchId == saved.Data.Id).Select(y => y.ProductionMovementId).Single()));
        }
        var reverseRequest = new FinishedGoodReceiptCommand(posted.Data.Id, posted.Data.RowVersion, Guid.NewGuid(), "Correction");
        f.CanRollbackAccess = false;
        var deniedRollback = await f.Service.RollbackAsync(reverseRequest);
        Assert.False(deniedRollback.Succeeded);
        Assert.Contains("Access denied", deniedRollback.Message, StringComparison.OrdinalIgnoreCase);
        f.CanRollbackAccess = true;
        var rolledBack = await f.Service.RollbackAsync(reverseRequest); Assert.True(rolledBack.Succeeded, rolledBack.Message);
        Assert.Equal("NEW", rolledBack.Data!.Status);
        Assert.Equal(2, rolledBack.Data.Revision);
        Assert.Equal(posted.Data.PostingId, rolledBack.Data.PostingId);
        Assert.NotNull(rolledBack.Data.ReversalPostingId);
        Assert.True((await f.Service.RollbackAsync(reverseRequest)).Succeeded);
        Assert.Equal(posted.Data.PostingId, (await f.Service.PostAsync(request)).Data!.PostingId);

        var repostRequest = new FinishedGoodReceiptCommand(
            saved.Data.Id, rolledBack.Data.RowVersion, Guid.NewGuid());
        var reposted = await f.Service.PostAsync(repostRequest);
        Assert.True(reposted.Succeeded, reposted.Message);
        Assert.Equal("POSTED", reposted.Data!.Status);
        Assert.Equal(2, reposted.Data.Revision);
        Assert.NotEqual(posted.Data.PostingId, reposted.Data.PostingId);
        Assert.Null(reposted.Data.ReversalPostingId);

        await using var verify = await f.Factory.CreateDbContextAsync();
        Assert.Equal(48, (await verify.ProductionBalLots.SingleAsync(x => x.Uid == f.PoolId)).TotalCost);
        Assert.Equal(6, (await verify.IvBalLocs.SingleAsync(x => x.CompanyCode == f.Company)).StdQty);
        var generations = await verify.ProductionPostingLinks
            .Where(x => x.CompanyCode == f.Company && x.BranchCode == "HQ"
                && x.InventoryBatchNo == saved.Data.BatchNo
                && x.CommandType == ProductionPostingCommandTypes.FinishedGoodReceiptPost)
            .OrderBy(x => x.DocumentRevision).ToListAsync();
        Assert.Equal([1, 2], generations.Select(x => x.DocumentRevision));
        Assert.All(generations, x => Assert.Equal(ProductionPostingLinkStatuses.Succeeded, x.Status));
    }

    [Fact]
    public async Task Cost_trace_replays_frozen_value_and_preserves_original_trace_after_reversal()
    {
        var f = await CreateAsync(); if (f is null) return;
        var saved = await f.Service.SaveAsync(f.Draft(6)); Assert.True(saved.Succeeded, saved.Message);
        var posted = await f.Service.PostAsync(new(saved.Data!.Id, saved.Data.RowVersion, Guid.NewGuid()));
        Assert.True(posted.Succeeded, posted.Message);

        var sourceId = posted.Data!.Lines.Single().SourceId;
        var trace = await f.Service.GetCostTraceAsync(saved.Data.Id, sourceId);
        Assert.True(trace.Succeeded, trace.Message);
        Assert.Equal("VERIFIED_WITH_UNCLASSIFIED", trace.Data!.TraceStatus);
        Assert.Equal(72, trace.Data.ExactPostedValue);
        Assert.Equal(10, trace.Data.PoolBaseQtyBeforePosting);
        Assert.Equal(120, trace.Data.PoolValueBeforePosting);
        Assert.Equal(72, trace.Data.Components.Sum(x => x.Amount));
        Assert.Equal(3, trace.Data.Details.Count);

        f.CanViewCost = false;
        var denied = await f.Service.GetCostTraceAsync(saved.Data.Id, sourceId);
        Assert.False(denied.Succeeded);
        f.CanViewCost = true;

        var reversed = await f.Service.RollbackAsync(new(posted.Data.Id, posted.Data.RowVersion, Guid.NewGuid(), "Trace test"));
        Assert.True(reversed.Succeeded, reversed.Message);
        Assert.Equal("NEW", reversed.Data!.Status);
        var reversedTrace = await f.Service.GetCostTraceAsync(saved.Data.Id, sourceId);
        Assert.True(reversedTrace.Succeeded, reversedTrace.Message);
        Assert.Equal(72, reversedTrace.Data!.ExactPostedValue);
        Assert.Equal("REVERSED", reversedTrace.Data.DocumentStatus);
        Assert.Equal(reversed.Data.ReversalPostingId, reversedTrace.Data.ReversalPostingId);
    }

    [Fact]
    public async Task All_draft_edits_invalidate_stale_clients_and_restrict_costs()
    {
        var f = await CreateAsync(); if (f is null) return;
        var first = await f.Service.SaveAsync(f.Draft(4)); Assert.True(first.Succeeded, first.Message);
        var update = f.Draft(4); update.Id = first.Data!.Id; update.ExpectedVersion = first.Data.RowVersion; update.RefNo = "Changed header";
        var second = await f.Service.SaveAsync(update); Assert.True(second.Succeeded, second.Message);
        Assert.False(first.Data.RowVersion.SequenceEqual(second.Data!.RowVersion));
        var stalePost = await f.Service.PostAsync(new(first.Data.Id, first.Data.RowVersion, Guid.NewGuid()));
        Assert.False(stalePost.Succeeded);
        Assert.Contains("changed", stalePost.Message, StringComparison.OrdinalIgnoreCase);
        var lineUpdate = f.Draft(3);
        lineUpdate.Id = second.Data.Id;
        lineUpdate.ExpectedVersion = second.Data.RowVersion;
        lineUpdate.RefNo = "Changed header";
        var third = await f.Service.SaveAsync(lineUpdate);
        Assert.True(third.Succeeded, third.Message);
        Assert.False(second.Data.RowVersion.SequenceEqual(third.Data!.RowVersion));
        var staleLinePost = await f.Service.PostAsync(new(second.Data.Id, second.Data.RowVersion, Guid.NewGuid()));
        Assert.False(staleLinePost.Succeeded);
        Assert.Contains("changed", staleLinePost.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3m, Assert.Single(third.Data.Lines).Quantity);
        Assert.False((await f.Service.DeleteAsync(first.Data.Id, first.Data.RowVersion)).Succeeded);
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            var genericWrite = await db.IvTrxBatches.SingleAsync(x => x.Id == first.Data.Id);
            genericWrite.RefNo = "Bypass";
            var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Contains("FG service", blocked.Message, StringComparison.OrdinalIgnoreCase);
        }
        f.CanViewCost = false; var restricted = await f.Service.GetAsync(first.Data.Id); Assert.Null(restricted.Data!.Lines[0].TotalValue);
        f.AllowAccess = false; Assert.False((await f.Service.GetAsync(first.Data.Id)).Succeeded);
    }

    [Fact]
    public async Task Concurrent_source_competition_and_lost_response_duplicate_requests()
    {
        var f = await CreateAsync(); if (f is null) return;
        var a = await f.Service.SaveAsync(f.Draft(6)); var b = await f.Service.SaveAsync(f.Draft(6));
        Assert.True(a.Succeeded, a.Message); Assert.True(b.Succeeded, b.Message);
        var outcomes = await Task.WhenAll(f.Service.PostAsync(new(a.Data!.Id, a.Data.RowVersion, Guid.NewGuid())), f.Service.PostAsync(new(b.Data!.Id, b.Data.RowVersion, Guid.NewGuid())));
        Assert.Single(outcomes.Where(x => x.Succeeded));
        var remaining = await f.Service.SaveAsync(f.Draft(4)); Assert.True(remaining.Succeeded, remaining.Message);
        var command = new FinishedGoodReceiptCommand(remaining.Data!.Id, remaining.Data.RowVersion, Guid.NewGuid());
        var duplicates = await Task.WhenAll(f.Service.PostAsync(command), f.Service.PostAsync(command));
        Assert.All(duplicates, x => Assert.True(x.Succeeded, x.Message)); Assert.Equal(duplicates[0].Data!.PostingId, duplicates[1].Data!.PostingId);
        await using var db = await f.Factory.CreateDbContextAsync(); var pool = await db.ProductionBalLots.SingleAsync(x => x.Uid == f.PoolId);
        Assert.Equal(0, pool.BaseQty); Assert.Equal(0, pool.TotalCost);
    }

    [Fact]
    public async Task Matching_lot_topups_inherit_expiry_and_ordered_reversals_restore_price()
    {
        var f = await CreateAsync(true); if (f is null) return;
        var draft = f.Draft(4); draft.Lines[0].ExpiryDate = BusinessDate.AddMonths(1);
        var a = await f.Service.SaveAsync(draft); Assert.True(a.Succeeded, a.Message);
        var ap = await f.Service.PostAsync(new(a.Data!.Id, a.Data.RowVersion, Guid.NewGuid())); Assert.True(ap.Succeeded, ap.Message);
        var b = await f.Service.SaveAsync(f.Draft(6)); var bp = await f.Service.PostAsync(new(b.Data!.Id, b.Data.RowVersion, Guid.NewGuid())); Assert.True(bp.Succeeded, bp.Message);
        Assert.Equal(draft.Lines[0].ExpiryDate!.Value.Date, bp.Data!.Lines[0].ExpiryDate);
        Assert.False((await f.Service.RollbackAsync(new(ap.Data!.Id, ap.Data.RowVersion, Guid.NewGuid(), "Too early"))).Succeeded);
        Assert.True((await f.Service.RollbackAsync(new(bp.Data.Id, bp.Data.RowVersion, Guid.NewGuid(), "Last first"))).Succeeded);
        Assert.True((await f.Service.RollbackAsync(new(ap.Data.Id, ap.Data.RowVersion, Guid.NewGuid(), "Original"))).Succeeded);
        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Single(await db.ProductionFinishedGoodLotOriginRows.Where(x => x.CompanyCode == f.Company).ToListAsync());
    }

    [Fact]
    public async Task Unknown_pool_cannot_be_cleansed_by_verified_replenishment()
    {
        var f = await CreateAsync(); if (f is null) return;
        await using (var db = await f.Factory.CreateDbContextAsync())
        { var pool = await db.ProductionPoolValuationRows.SingleAsync(x => x.ProductionBalLotId == f.PoolId); pool.Status = "UNVALUED"; await db.SaveChangesAsync(); }
        await f.AddContribution(2, 0);
        var draft = await f.Service.SaveAsync(f.Draft(1)); Assert.True(draft.Succeeded, draft.Message);
        Assert.False((await f.Service.PostAsync(new(draft.Data!.Id, draft.Data.RowVersion, Guid.NewGuid()))).Succeeded);
    }

    [Fact]
    public async Task SqlServer_rejects_missing_location_for_v2_production_source()
    {
        var f = await CreateAsync(); if (f is null) return;
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            var lot = await db.ProductionBalLots.SingleAsync(x => x.Uid == f.PoolId);
            lot.ProductionLocationId = null;
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Contains("CK_PrProductionBalLot_V2", error.InnerException?.Message,
                StringComparison.OrdinalIgnoreCase);
        }
        await using var verify = await f.Factory.CreateDbContextAsync();
        Assert.NotNull((await verify.ProductionBalLots.SingleAsync(x => x.Uid == f.PoolId)).ProductionLocationId);
    }

    private sealed class FailureWriter(Func<bool> fail, IQaLogicalHoldAuthorization? qaHold = null) : IProductionStockWriter
    {
        public async Task<IReadOnlyList<ProductionBalLotMovement>> ApplyAsync(StockPostingContext context, IReadOnlyCollection<ProductionStockLeg> legs, CancellationToken cancellationToken = default)
        {
            var result = await new ProductionStockWriter(new StockMovementRegistry(), qaHold).ApplyAsync(context, legs, cancellationToken);
            if (fail()) throw new InvalidOperationException("Injected failure after stock legs");
            return result;
        }
    }

    [Fact]
    public async Task Failure_after_both_stock_legs_leaves_no_partial_facts_or_lot_ownership()
    {
        var f = await CreateAsync(true); if (f is null) return;
        var saved = await f.Service.SaveAsync(f.Draft(6)); Assert.True(saved.Succeeded, saved.Message);
        f.FailAfterProduction = true;
        var command = new FinishedGoodReceiptCommand(saved.Data!.Id, saved.Data.RowVersion, Guid.NewGuid());
        var failed = await f.Service.PostAsync(command); Assert.False(failed.Succeeded);
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            Assert.Equal(10, (await db.ProductionBalLots.SingleAsync(x => x.Uid == f.PoolId)).BaseQty);
            Assert.Empty(await db.IvTrxHistories.Where(x => x.CompanyCode == f.Company).ToListAsync());
            Assert.Empty(await db.IvLots.Where(x => x.CompanyCode == f.Company).ToListAsync());
            Assert.Empty(await db.StockPostings.Where(x => x.RequestId == command.RequestId).ToListAsync());
            Assert.Equal("NEW", (await db.IvTrxBatches.SingleAsync(x => x.Id == saved.Data.Id)).BatchStatus);
        }
        f.FailAfterProduction = false; Assert.True((await f.Service.PostAsync(command)).Succeeded);
    }

    [Fact]
    public async Task Cross_branch_creation_serializes_company_wide_lot_identity()
    {
        var a = await CreateAsync(true); if (a is null) return;
        var b = await CreateAsync(true, a.Company, "B2"); Assert.NotNull(b);
        var da = a.Draft(4); da.Lines[0].LotNo = "SHARED";
        var db = b.Draft(4); db.Lines[0].LotNo = "SHARED";
        var sa = await a.Service.SaveAsync(da); var sb = await b.Service.SaveAsync(db);
        Assert.True(sa.Succeeded, sa.Message); Assert.True(sb.Succeeded, sb.Message);
        var results = await Task.WhenAll(a.Service.PostAsync(new(sa.Data!.Id, sa.Data.RowVersion, Guid.NewGuid())), b.Service.PostAsync(new(sb.Data!.Id, sb.Data.RowVersion, Guid.NewGuid())));
        Assert.Single(results.Where(x => x.Succeeded));
        await using var verify = await a.Factory.CreateDbContextAsync();
        Assert.Single(await verify.IvLots.Where(x => x.CompanyCode == a.Company && x.LotNo == "SHARED").ToListAsync());
        Assert.Single(await verify.ProductionFinishedGoodLotOriginRows.Where(x => x.CompanyCode == a.Company).ToListAsync());
    }

    [Fact]
    public async Task Period_close_and_post_share_the_branch_lock()
    {
        var f = await CreateAsync(); if (f is null) return;
        var saved = await f.Service.SaveAsync(f.Draft(4)); Assert.True(saved.Succeeded, saved.Message);
        await using var db = await f.Factory.CreateDbContextAsync(); await using var tx = await db.Database.BeginTransactionAsync();
        await new BranchStockTransactionLock().AcquireAsync(db, f.Company, "HQ");
        var post = f.Service.PostAsync(new(saved.Data!.Id, saved.Data.RowVersion, Guid.NewGuid()));
        await Task.Delay(150); Assert.False(post.IsCompleted);
        db.IvPeriodCloseHdrs.Add(new() { CompanyCode = f.Company, BranchCode = "HQ", PeriodFrom = BusinessDate.Date, PeriodTo = BusinessDate.Date, Status = "CLOSED" });
        await db.SaveChangesAsync(); await tx.CommitAsync();
        var result = await post; Assert.False(result.Succeeded); Assert.Contains("closed", result.Message!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Source_filter_options_and_exact_search_use_eligible_sources_only()
    {
        var f = await CreateAsync(); if (f is null) return;
        var options = await f.Service.GetSourceFilterOptionsAsync();
        Assert.True(options.Succeeded, options.Message);
        Assert.Contains(options.Data!.WorkOrders, x => x.Code == "WO-FG-HQ");
        Assert.Contains(options.Data.WorkCentres, x => x.Code == "WC");
        Assert.Contains(options.Data.Processes, x => x.Code == "PACK");
        Assert.Contains(options.Data.Items, x => x.Code == "FG");
        Assert.Equal(options.Data.WorkOrders.Count, options.Data.WorkOrders.DistinctBy(x => x.Code, StringComparer.OrdinalIgnoreCase).Count());

        var byPhysical = await f.Service.SearchSourcesAsync(new() { SearchText = "PROD-1" });
        Assert.True(byPhysical.Succeeded, byPhysical.Message);
        Assert.Contains(byPhysical.Data!.Rows, x => x.Id == f.PoolId && !x.LotControl);

        var exact = await f.Service.SearchSourcesAsync(new() { WorkOrderNo = "WO-FG-HQ", WorkCentreCode = "WC", ProcessCode = "PACK", ItemCode = "FG" });
        Assert.Contains(exact.Data!.Rows, x => x.Id == f.PoolId);
        var miss = await f.Service.SearchSourcesAsync(new() { WorkOrderNo = "WO-FG-HQ", ItemCode = "OTHER" });
        Assert.Empty(miss.Data!.Rows);

        var paged = await f.Service.SearchSourcesAsync(new() { Take = 1 });
        Assert.True(paged.Succeeded, paged.Message);
        Assert.Single(paged.Data!.Rows);
        Assert.True(paged.Data.TotalCount >= 1);
        var clamped = await f.Service.SearchSourcesAsync(new() { Take = 0 });
        Assert.True(clamped.Data!.Rows.Count <= 20);

        await using var db = await f.Factory.CreateDbContextAsync();
        var cancelled = await db.ProductionWorkOrders.SingleAsync(x => x.Uid == f.OrderId);
        cancelled.Status = ProductionWorkOrderStatuses.Cancelled;
        await db.SaveChangesAsync();
        var after = await f.Service.GetSourceFilterOptionsAsync();
        Assert.DoesNotContain(after.Data!.WorkOrders, x => x.Code == "WO-FG-HQ");
    }

    [Fact]
    public async Task Source_filter_options_can_scope_to_a_locked_work_order()
    {
        var f = await CreateAsync(); if (f is null) return;
        var secondOrderId = await SeedSecondEligibleWorkOrderAsync(f);

        var unscoped = await f.Service.GetSourceFilterOptionsAsync();
        Assert.True(unscoped.Succeeded, unscoped.Message);
        Assert.Contains(unscoped.Data!.WorkOrders, x => x.Code == "WO-FG-HQ");
        Assert.Contains(unscoped.Data.WorkOrders, x => x.Code == "WO-FG2-HQ");
        Assert.Contains(unscoped.Data.WorkCentres, x => x.Code == "WC");
        Assert.Contains(unscoped.Data.WorkCentres, x => x.Code == "WC2");
        Assert.Contains(unscoped.Data.Processes, x => x.Code == "PACK");
        Assert.Contains(unscoped.Data.Processes, x => x.Code == "ASSEMBLE");
        Assert.Contains(unscoped.Data.Items, x => x.Code == "FG");
        Assert.Contains(unscoped.Data.Items, x => x.Code == "FG2");

        var scoped = await f.Service.GetSourceFilterOptionsAsync(f.OrderId);
        Assert.True(scoped.Succeeded, scoped.Message);
        Assert.Contains(scoped.Data!.WorkOrders, x => x.Code == "WO-FG-HQ");
        Assert.DoesNotContain(scoped.Data.WorkOrders, x => x.Code == "WO-FG2-HQ");
        Assert.Contains(scoped.Data.WorkCentres, x => x.Code == "WC");
        Assert.DoesNotContain(scoped.Data.WorkCentres, x => x.Code == "WC2");
        Assert.Contains(scoped.Data.Processes, x => x.Code == "PACK");
        Assert.DoesNotContain(scoped.Data.Processes, x => x.Code == "ASSEMBLE");
        Assert.Contains(scoped.Data.Items, x => x.Code == "FG");
        Assert.DoesNotContain(scoped.Data.Items, x => x.Code == "FG2");

        var secondScoped = await f.Service.GetSourceFilterOptionsAsync(secondOrderId);
        Assert.True(secondScoped.Succeeded, secondScoped.Message);
        Assert.Contains(secondScoped.Data!.WorkCentres, x => x.Code == "WC2");
        Assert.DoesNotContain(secondScoped.Data.WorkCentres, x => x.Code == "WC");

        await using var db = await f.Factory.CreateDbContextAsync();
        var first = await db.ProductionWorkOrders.SingleAsync(x => x.Uid == f.OrderId);
        first.Status = ProductionWorkOrderStatuses.Cancelled;
        await db.SaveChangesAsync();
        var afterCancel = await f.Service.GetSourceFilterOptionsAsync();
        Assert.DoesNotContain(afterCancel.Data!.WorkOrders, x => x.Code == "WO-FG-HQ");
        Assert.Contains(afterCancel.Data.WorkOrders, x => x.Code == "WO-FG2-HQ");
        Assert.DoesNotContain((await f.Service.GetSourceFilterOptionsAsync(f.OrderId)).Data!.WorkCentres, x => x.Code == "WC");
    }

    private static async Task<long> SeedSecondEligibleWorkOrderAsync(Fixture f)
    {
        await using var db = await f.Factory.CreateDbContextAsync();
        var bom = await db.PrBomHdrs.FirstOrDefaultAsync(x => x.CompanyCode == f.Company && x.ProdCode == "FG2");
        if (bom is null)
        {
            bom = new PrBomHdr { CompanyCode = f.Company, ProdCode = "FG2", DefinitionCode = "FG2", BaseQty = 1, BaseUom = "EA" };
            db.PrBomHdrs.Add(bom);
            await db.SaveChangesAsync();
        }

        if (!await db.IvStockMasters.AnyAsync(x => x.CompanyCode == f.Company && x.ICode == "FG2"))
            db.IvStockMasters.Add(new() { CompanyCode = f.Company, ICode = "FG2", StdUom = "EA", StockControl = true });

        var location = await db.ProductionLocations.SingleAsync(x => x.CompanyCode == f.Company && x.Code == "FG");
        var order = new ProductionWorkOrder
        {
            CompanyCode = f.Company,
            BranchCode = "HQ",
            WorkOrderNo = "WO-FG2-HQ",
            Status = "COMPLETED",
            ProductCode = "FG2",
            PlannedQty = 10,
            OutputUom = "EA",
            CreatedBy = "TEST",
            SourceBomHdrId = bom.Uid
        };
        db.ProductionWorkOrders.Add(order);
        await db.SaveChangesAsync();

        var route = new ProductionWorkOrderRouteStep
        {
            WorkOrderId = order.Uid,
            StageSequence = 1,
            WorkCentreCode = "WC2",
            OutputItemCode = "FG2",
            OutputUom = "EA",
            OutputType = "FINISHED_GOODS",
            OutputBaseUom = "EA",
            OutputConversionFactorToBase = 1
        };
        db.ProductionWorkOrderRouteSteps.Add(route);
        await db.SaveChangesAsync();

        var operation = new ProductionWorkOrderOperation
        {
            WorkOrderId = order.Uid,
            RouteStepId = route.Uid,
            ProcessSequence = 1,
            IsFinalOperation = true,
            OperationCode = "ASSEMBLE",
            WorkCentreCode = "WC2",
            ProcessType = "MANUAL",
            PlannedOutputQty = 10,
            PlannedOutputUom = "EA"
        };
        db.ProductionWorkOrderOperations.Add(operation);
        await db.SaveChangesAsync();

        db.ProductionBalLots.Add(new()
        {
            CompanyCode = f.Company,
            BranchCode = "HQ",
            Kind = "WIP",
            ItemCode = "FG2",
            Uom = "EA",
            Qty = 10,
            BaseQty = 10,
            BaseUom = "EA",
            ConversionFactorToBase = 1,
            WorkOrderId = order.Uid,
            WorkOrderNo = order.WorkOrderNo,
            ProducingRouteStepId = route.Uid,
            WorkOrderOperationId = operation.Uid,
            OutputType = "FINISHED_GOODS",
            BalanceStage = "FG_STAGING",
            StockStatusCode = "AVAILABLE",
            OriginType = "PRODUCED",
            PhysicalLotNo = "PROD-2",
            LotNo = "PROD-2",
            WorkCentreCode = "WC2",
            ProcessCode = "ASSEMBLE",
            ProductionLocationId = location.Id
        });
        await db.SaveChangesAsync();
        return order.Uid;
    }

    [Fact]
    public async Task Save_maps_product_codes_grouped_qty_and_non_lot_expiry()
    {
        var f = await CreateAsync(); if (f is null) return;
        var ok = f.Draft(6);
        ok.Lines =
        [
            new() { ProductionBalLotId = f.PoolId, Quantity = 4, Warehouse = "WH" },
            new() { ProductionBalLotId = f.PoolId, Quantity = 2, Warehouse = "WH" }
        ];
        var saved = await f.Service.SaveAsync(ok);
        Assert.True(saved.Succeeded, saved.Message);
        Assert.False(saved.Data!.Lines[0].LotControl);

        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            var details = await db.IvTrxBatchDetails.Where(x => x.BatchId == saved.Data.Id).ToListAsync();
            Assert.All(details, x =>
            {
                Assert.Equal("FG", x.ProdCode);
                Assert.Equal("", x.ToLotNo);
                Assert.Null(x.ExpiryDate);
            });
        }

        var over = f.Draft(1);
        over.Lines =
        [
            new() { ProductionBalLotId = f.PoolId, Quantity = 7, Warehouse = "WH", LotNo = "PROD-1", ExpiryDate = BusinessDate.AddYears(1) },
            new() { ProductionBalLotId = f.PoolId, Quantity = 6, Warehouse = "WH", LotNo = "PROD-1", ExpiryDate = BusinessDate.AddYears(1) }
        ];
        Assert.False((await f.Service.SaveAsync(over)).Succeeded);

        var ignored = f.Draft(2);
        ignored.Lines = [new() { ProductionBalLotId = f.PoolId, Quantity = 2, Warehouse = "WH", LotNo = "PROD-1", ExpiryDate = BusinessDate.AddYears(1) }];
        var cleared = await f.Service.SaveAsync(ignored);
        Assert.True(cleared.Succeeded, cleared.Message);
        await using var verify = await f.Factory.CreateDbContextAsync();
        var detail = await verify.IvTrxBatchDetails.SingleAsync(x => x.BatchId == cleared.Data!.Id);
        Assert.Equal("", detail.ToLotNo);
        Assert.Null(detail.ExpiryDate);
    }

    [Fact]
    public async Task Blank_reference_defaults_to_batch_number()
    {
        var f = await CreateAsync(); if (f is null) return;
        var saved = await f.Service.SaveAsync(f.Draft(1));

        Assert.True(saved.Succeeded, saved.Message);
        var expected = saved.Data!.BatchNo.ToString(CultureInfo.InvariantCulture);
        Assert.Equal(expected, saved.Data.RefNo);
        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Equal(expected, (await db.IvTrxBatches.SingleAsync(x => x.Id == saved.Data.Id)).RefNo);
    }

    [Fact]
    public async Task Whitespace_reference_defaults_to_batch_number()
    {
        var f = await CreateAsync(); if (f is null) return;
        var draft = f.Draft(1);
        draft.RefNo = "   ";
        var saved = await f.Service.SaveAsync(draft);

        Assert.True(saved.Succeeded, saved.Message);
        Assert.Equal(saved.Data!.BatchNo.ToString(CultureInfo.InvariantCulture), saved.Data.RefNo);
    }

    [Fact]
    public async Task Manual_reference_is_trimmed_and_preserved()
    {
        var f = await CreateAsync(); if (f is null) return;
        var draft = f.Draft(1);
        draft.RefNo = "  MANUAL-REF  ";
        var saved = await f.Service.SaveAsync(draft);

        Assert.True(saved.Succeeded, saved.Message);
        Assert.Equal("MANUAL-REF", saved.Data!.RefNo);
        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Equal("MANUAL-REF", (await db.IvTrxBatches.SingleAsync(x => x.Id == saved.Data.Id)).RefNo);
    }

    [Fact]
    public async Task Lot_controlled_source_defaults_and_keeps_destination_lot()
    {
        var f = await CreateAsync(true); if (f is null) return;
        var sources = await f.Service.SearchSourcesAsync(new());
        Assert.Contains(sources.Data!.Rows, x => x.Id == f.PoolId && x.LotControl);
        var saved = await f.Service.SaveAsync(f.Draft(4));
        Assert.True(saved.Succeeded, saved.Message);
        Assert.True(saved.Data!.Lines[0].LotControl);
        Assert.Equal("PROD-1", saved.Data.Lines[0].LotNo);
        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Equal("PROD-1", (await db.IvTrxBatchDetails.SingleAsync(x => x.BatchId == saved.Data.Id)).ToLotNo);
    }

    [Fact]
    public async Task List_search_summary_is_document_owned()
    {
        var f = await CreateAsync(); if (f is null) return;
        var first = f.Draft(4);
        first.RefNo = "REF-A";
        first.Lines =
        [
            new() { ProductionBalLotId = f.PoolId, Quantity = 2, Warehouse = "WH" },
            new() { ProductionBalLotId = f.PoolId, Quantity = 2, Warehouse = "WH2" }
        ];
        await using (var setup = await f.Factory.CreateDbContextAsync())
        {
            setup.IvWarehouses.Add(new() { CompanyCode = f.Company, BranchCode = "HQ", WarehouseCode = "WH2" });
            await setup.SaveChangesAsync();
        }
        var saved = await f.Service.SaveAsync(first);
        Assert.True(saved.Succeeded, saved.Message);

        var byBatch = await f.Service.SearchAsync(new() { SearchText = saved.Data!.BatchNo.ToString() });
        Assert.Contains(byBatch.Data!.Rows, x => x.Id == saved.Data.Id);
        var byWo = await f.Service.SearchAsync(new() { WorkOrderNo = "WO-FG-HQ", Status = "NEW" });
        Assert.Contains(byWo.Data!.Rows, x => x.Id == saved.Data.Id);
        var row = byWo.Data!.Rows.Single(x => x.Id == saved.Data.Id);
        Assert.Equal("FG", row.ItemSummary);
        Assert.Equal("—", row.LotSummary);
        Assert.Equal("4.0000 EA", row.QtySummary);
        Assert.Equal("Multiple", row.WarehouseSummary);

        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            var pool = await db.ProductionBalLots.SingleAsync(x => x.Uid == f.PoolId);
            pool.Qty = 1; pool.BaseQty = 1;
            await db.SaveChangesAsync();
        }
        var after = await f.Service.SearchAsync(new() { SearchText = "REF-A" });
        Assert.Equal("4.0000 EA", after.Data!.Rows.Single(x => x.Id == saved.Data.Id).QtySummary);

    }

    [Fact]
    public async Task Destination_location_is_branch_scoped()
    {
        var a = await CreateAsync(); if (a is null) return;
        var b = await CreateAsync(existingCompany: a.Company, branch: "B2");
        Assert.NotNull(b);
        await using (var db = await a.Factory.CreateDbContextAsync())
        {
            db.IvWarehouses.Add(new() { CompanyCode = a.Company, BranchCode = "HQ", WarehouseCode = "WH2" });
            db.IvLocations.Add(new() { CompanyCode = a.Company, BranchCode = "HQ", WarehouseCode = "WH", LocCode = "BIN" });
            db.IvLocations.Add(new() { CompanyCode = a.Company, BranchCode = "HQ", WarehouseCode = "WH2", LocCode = "OTHERWH" });
            db.IvLocations.Add(new() { CompanyCode = a.Company, BranchCode = "B2", WarehouseCode = "WH", LocCode = "BIN" });
            db.IvLocations.Add(new() { CompanyCode = a.Company, BranchCode = "B2", WarehouseCode = "WH", LocCode = "B2ONLY" });
            await db.SaveChangesAsync();
        }
        var home = a.Draft(2); home.Lines[0].Location = "BIN";
        Assert.True((await a.Service.SaveAsync(home)).Succeeded);
        var blank = a.Draft(1); blank.Lines[0].Location = "";
        Assert.True((await a.Service.SaveAsync(blank)).Succeeded);
        var cross = a.Draft(1); cross.Lines[0].Location = "B2ONLY";
        Assert.False((await a.Service.SaveAsync(cross)).Succeeded);
        var unknown = a.Draft(1); unknown.Lines[0].Warehouse = "NOPE";
        Assert.False((await a.Service.SaveAsync(unknown)).Succeeded);
        var wrongWh = a.Draft(1); wrongWh.Lines[0].Location = "OTHERWH";
        Assert.False((await a.Service.SaveAsync(wrongWh)).Succeeded);
    }

    [Fact]
    public async Task Inactive_saved_destination_is_rejected_until_replaced()
    {
        var f = await CreateAsync(); if (f is null) return;
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.IvLocations.Add(new() { CompanyCode = f.Company, BranchCode = "HQ", WarehouseCode = "WH", LocCode = "BIN01" });
            db.IvLocations.Add(new() { CompanyCode = f.Company, BranchCode = "HQ", WarehouseCode = "WH", LocCode = "BIN02" });
            await db.SaveChangesAsync();
        }
        var first = f.Draft(2); first.Lines[0].Location = "BIN01";
        var saved = await f.Service.SaveAsync(first);
        Assert.True(saved.Succeeded, saved.Message);
        Assert.Equal("BIN01", saved.Data!.Lines[0].Location);

        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            var bin = await db.IvLocations.SingleAsync(x => x.CompanyCode == f.Company && x.LocCode == "BIN01");
            bin.IsActive = false;
            await db.SaveChangesAsync();
        }

        var loaded = await f.Service.GetAsync(saved.Data.Id);
        Assert.Equal("BIN01", loaded.Data!.Lines[0].Location);
        var unchanged = new FinishedGoodReceiptSaveRequest
        {
            Id = loaded.Data.Id,
            ExpectedVersion = loaded.Data.RowVersion,
            WorkOrderId = loaded.Data.WorkOrderId,
            EffectiveDate = loaded.Data.EffectiveDate,
            Lines = [new() { ProductionBalLotId = f.PoolId, Quantity = 2, Warehouse = "WH", Location = "BIN01" }]
        };
        Assert.False((await f.Service.SaveAsync(unchanged)).Succeeded);

        unchanged.Lines[0].Location = "BIN02";
        var replaced = await f.Service.SaveAsync(unchanged);
        Assert.True(replaced.Succeeded, replaced.Message);
        Assert.Equal("BIN02", replaced.Data!.Lines[0].Location);
    }

    [Fact]
    public async Task Separate_drafts_do_not_reserve_the_same_source()
    {
        var f = await CreateAsync(); if (f is null) return;
        Assert.True((await f.Service.SaveAsync(f.Draft(6))).Succeeded);
        Assert.True((await f.Service.SaveAsync(f.Draft(6))).Succeeded);
    }

    internal sealed class Fixture
    {
        public IDbContextFactory<AppDbContext> Factory { get; }
        public string Company { get; }
        public long OrderId { get; }
        public long PoolId { get; }
        private readonly long _route, _operation;
        private readonly string _branch;
        public bool FailAfterProduction;
        public DateTime Now = BusinessDate;
        public bool CanViewCost = true, AllowAccess = true, CanPostAccess = true, CanRollbackAccess = true;
        public ProductionFinishedGoodReceiptService Service { get; }
        private readonly StockPostingCoordinator _coordinator;
        public Fixture(TestDbContextFactory factory, string company, long order, long pool,
            long route, long operation, string branch = "HQ", bool valueInventory = false,
            IQaFgAuthorization? qaFg = null,
            IQaLogicalHoldAuthorization? qaHold = null,
            IQaPhysicalHoldAuthorization? qaPhysical = null)
        {
            _branch = branch;
            Factory = factory; Company = company; OrderId = order; PoolId = pool; _route = route; _operation = operation;
            var tenant = InventoryTenantTestHelper.CreateTenantContext(company: company, branch: branch);
            var access = new Mock<IAccessRightService>(); access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string _, string permission, CancellationToken _) => Task.FromResult(AllowAccess
                    && (permission != PermissionCodes.ViewCost || CanViewCost)
                    && (permission != PermissionCodes.Post || CanPostAccess)
                    && (permission != PermissionCodes.Rollback || CanRollbackAccess)));
            var numbers = new Mock<IRunningNumberService>(); var next = 0;
            numbers.Setup(x => x.GetNextAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => Interlocked.Increment(ref next));
            var clock = new Mock<ICurrentDateService>(); clock.SetupGet(x => x.Now).Returns(() => Now);
            clock.SetupGet(x => x.Today).Returns(() => Now.Date);
            _coordinator = new(factory, tenant, new BranchStockTransactionLock(), new StockPeriodGuard(),
                new NoActiveStockFreezeGuard(),
                valueInventory ? new InventoryValuationService() : null);
            Service = new(factory, tenant, access.Object, clock.Object, numbers.Object, new BranchStockTransactionLock(), _coordinator,
                new IvStockPostingRepository(), new FailureWriter(() => FailAfterProduction, qaHold), new IvInventoryHistoryWriter(),
                null, qaFg, qaPhysical: qaPhysical);
        }
        public FinishedGoodReceiptSaveRequest Draft(decimal qty) => new() { WorkOrderId = OrderId, EffectiveDate = BusinessDate,
            Lines = [new() { ProductionBalLotId = PoolId, Quantity = qty, Warehouse = "WH" }] };
        public async Task AddContribution(decimal qty, decimal value,
            DateTime? effectiveAt = null)
        {
            var request = Guid.NewGuid();
            var command = new StockPostingCommand { RequestId = request, CommandType = "FG_TEST_SEED", SourceModule = "TEST", SourceDocumentType = "SEED",
                SourceDocumentId = request.ToString(), SourceDocumentNo = "SEED",
                DocumentRevision = 1, EffectiveAt = effectiveAt ?? BusinessDate.AddHours(-1),
                Evidence = StockPostingFingerprint.Create(new { qty, value }, new { qty, value }) };
            var result = await _coordinator.ExecuteAsync(command, async (context, ct) => {
                var db = context.Db; var lot = await db.ProductionBalLots.SingleAsync(x => x.Uid == PoolId, ct);
                var link = new ProductionPostingLink { CompanyCode = Company, BranchCode = _branch, WorkOrderId = OrderId, CommandType = "TEST", PostingRequestId = request.ToString(), CreatedBy = "TEST", CreatedDate = BusinessDate };
                db.ProductionPostingLinks.Add(link); await db.SaveChangesAsync(ct);
                var movements = await new ProductionStockWriter(new StockMovementRegistry()).ApplyAsync(context,
                    [new(lot, "PRODUCE", qty, qty, OrderId, null, _operation, _route, link.Uid, "SEED", "SEED", request.ToString(), 0, ExactTotalValue: value, ValuationStatus: "VERIFIED")], ct);
                await db.SaveChangesAsync(ct);
                // Explicit fixture evidence represents upstream verification; runtime never upgrades sealed history.
                var projection = await db.ProductionPoolValuationRows.SingleOrDefaultAsync(x => x.ProductionBalLotId == PoolId, ct);
                if (projection is null) { projection = new() { ProductionBalLotId = PoolId, Status = "VERIFIED" }; db.ProductionPoolValuationRows.Add(projection); }
                projection.TrackedBaseQty = lot.BaseQty; projection.TrackedValue = lot.TotalCost;
                db.ProductionValuationEvidenceRows.Add(new() { MovementId = movements[0].Uid, ProductionBalLotId = PoolId, Generation = projection.Generation, Status = "VERIFIED", Basis = "TEST_EXPLICIT" });
                return true;
            });
            Assert.True(result.Succeeded, result.Error?.Message);
        }
    }
}
