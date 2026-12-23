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
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Tests.Infrastructure.Fakes;
using ErpWeb.Tests.Inventory.Transaction;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Production.Transaction;

[Trait(TestCategories.Name, TestCategories.Production)]
public sealed class ProductionStockReturnDirectReplayTests : IAsyncDisposable
{
    private readonly SqliteConnection? _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public ProductionStockReturnDirectReplayTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(new SqliteUnicodeLiteralInterceptor())
            .Options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    private ProductionStockReturnDirectReplayTests(IDbContextFactory<AppDbContext> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Ordinary_production_stock_return_rollback_blocks_when_remaining_drops_below_active_physical_quality_hold()
    {
        var today = new DateTime(2026, 12, 15);
        var wo = await SeedMasterAndWorkOrderAsync(StockCostMethods.MovingAverage, "WO-PRTN-QA-GAP");
        await PostMiscReceiptAsync(new DateTime(2026, 10, 1, 9, 0, 0), 10m, 10m, today);
        var binAId = await GetBinAIdAsync();
        var poolId = await PostMaterialIssueAsync(wo, binAId, 6m, new DateTime(2026, 10, 2, 9, 0, 0), today);

        var returnService = CreateReturnService(today, enableReplay: false, qaPhysical: new QaPhysicalHoldAuthorizationService());
        var draft = await SaveReturnDraftAsync(returnService, wo, poolId, 4m, new DateTime(2026, 10, 3, 9, 0, 0));
        var posted = await returnService.PostAsync(new ProductionStockReturnCommand(draft.Id, draft.RowVersion, Guid.NewGuid()));
        Assert.True(posted.Succeeded, posted.Message);

        // BinA now has 8 units (10 - 6 + 4). Place an active physical QA hold of 6 units on BinA.
        // Rolling back 4 units would leave 4 < 6 held and must fail closed.
        await SeedQaPhysicalHoldAsync(binAId, 6m);

        var loaded = await returnService.GetAsync(draft.Id);
        Assert.True(loaded.Succeeded, loaded.Message);
        var rollback = await returnService.RollbackAsync(new ProductionStockReturnCommand(
            loaded.Data!.Id, loaded.Data.RowVersion, Guid.NewGuid(), "Ordinary PRTN rollback must respect active physical QA hold"));

        Assert.False(rollback.Succeeded);
        Assert.Contains("reservation", rollback.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using var db = await _factory.CreateDbContextAsync();
        var binA = await db.IvBalLocs.SingleAsync(x => x.Id == binAId);
        var hold = await db.QaPhysicalHolds.SingleAsync();
        var batch = await db.IvTrxBatches.SingleAsync(x => x.BatchNo == draft.BatchNo);
        Assert.Equal(8m, binA.StdQty);
        Assert.Equal(6m, hold.ReservedBaseQty);
        Assert.Equal(QaLogicalHoldStatuses.Active, hold.Status);
        Assert.Equal(IvBatchStatuses.Posted, batch.BatchStatus);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Direct_backdated_production_stock_return_replays_later_issue_and_repeats_rollback(string method)
    {
        await ExerciseDirectBackdatedReturnAsync(method, sqlServer: false);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage, false)]
    [InlineData(StockCostMethods.MovingAverage, true)]
    [InlineData(StockCostMethods.Standard, false)]
    [InlineData(StockCostMethods.Standard, true)]
    [InlineData(StockCostMethods.Fifo, false)]
    [InlineData(StockCostMethods.Fifo, true)]
    public Task Production_month_close_uses_period_end_wip_after_later_issue_or_return(string method, bool issueAfterClose)
        => ExerciseProductionMonthEndAsync(method, issueAfterClose);

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public Task Production_month_close_refuses_mismatched_verified_wip_value_atomically(string method) =>
        ExerciseVerifiedWipValueCloseAsync(method);

    private async Task ExerciseVerifiedWipValueCloseAsync(
        string method, bool concurrent = false, FailAfterCloseSaveInterceptor? failure = null)
    {
        var today = new DateTime(2026, 12, 15);
        var wo = await SeedMasterAndWorkOrderAsync(method, "WO-WIP-BAD-VALUE");
        await PostMiscReceiptAsync(new DateTime(2026, 10, 1, 9, 0, 0), 10m, 10m, today);
        var poolId = await PostMaterialIssueAsync(wo, await GetBinAIdAsync(), 6m, new DateTime(2026, 10, 2, 9, 0, 0), today);
        var expectedValue = method == StockCostMethods.Standard ? 72m : 60m;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var valuation = await db.ProductionPoolValuationRows.SingleAsync(x => x.ProductionBalLotId == poolId);
            Assert.Equal(ProductionPoolValuationService.Verified, valuation.Status);
            Assert.Equal((6m, expectedValue), (valuation.TrackedBaseQty, valuation.TrackedValue));
            valuation.TrackedValue += 1m;
            await db.SaveChangesAsync();
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = AllowAll();
        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(today), new IvInventoryReconciliationService(_factory, tenant, access),
            NullLogger<IvPeriodCloseService>.Instance);
        IvPeriodCloseRequest Request() => new()
        {
            PeriodFrom = new DateTime(2026, 10, 1), PeriodTo = new DateTime(2026, 10, 31)
        };
        var attempts = concurrent
            ? await Task.WhenAll(close.CloseAsync(Request()), close.CloseAsync(Request()))
            : new[] { await close.CloseAsync(Request()) };
        Assert.All(attempts, result =>
        {
            Assert.False(result.Succeeded);
            Assert.Contains("quantity/value reconciliation failed", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        });

        async Task AssertNoCloseAsync(bool expectOriginalLot = true)
        {
            await using var check = await _factory.CreateDbContextAsync();
            Assert.Empty(await check.IvPeriodCloseHdrs.ToArrayAsync());
            Assert.Empty(await check.StockPeriodSnapshotHdrs.ToArrayAsync());
            Assert.Empty(await check.StockValuationPeriodSnapshotHdrs.ToArrayAsync());
            if (expectOriginalLot)
            {
                var lot = await check.ProductionBalLots.SingleAsync(x => x.Uid == poolId);
                Assert.Equal((6m, expectedValue), (lot.BaseQty, lot.TotalCost));
            }
        }
        await AssertNoCloseAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.ProductionPoolValuationRows.SingleAsync(x => x.ProductionBalLotId == poolId)).TrackedValue = expectedValue;
            await db.SaveChangesAsync();
        }
        if (method == StockCostMethods.MovingAverage)
        {
            // An earlier receipt reprices the already posted Production issue.
            // Closing must compare with its active replay cost, not its original cost.
            await PostMiscReceiptAsync(new DateTime(2026, 10, 1, 12, 0, 0), 10m, 20m, today);
            expectedValue = 90m;
            await using var db = await _factory.CreateDbContextAsync();
            var movement = await db.ProductionBalLotMovements.SingleAsync(x => x.ProductionBalLotId == poolId);
            var correction = Assert.Single(await db.ProductionCostRestatementFacts
                .Where(x => x.ProductionBalLotMovementId == movement.Uid).ToArrayAsync());
            Assert.Equal((60m, expectedValue), (movement.TotalCost, correction.CorrectedEffectiveTotalCost));
            Assert.Equal(expectedValue, (await db.ProductionPoolValuationRows.SingleAsync(x => x.ProductionBalLotId == poolId)).TrackedValue);
        }
        // Matching live and projected values are still wrong if they disagree with
        // the sealed movements that created this verified Production pool.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var lot = await db.ProductionBalLots.SingleAsync(x => x.Uid == poolId);
            lot.TotalCost = expectedValue + 1m;
            lot.AverageUnitCost = StockLedgerPrecision.Money(lot.TotalCost / lot.BaseQty);
            (await db.ProductionPoolValuationRows.SingleAsync(x => x.ProductionBalLotId == poolId)).TrackedValue = lot.TotalCost;
            await db.SaveChangesAsync();
        }
        var mismatchedLedger = await close.CloseAsync(Request());
        Assert.False(mismatchedLedger.Succeeded);
        Assert.Contains("sealed movement costs", mismatchedLedger.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await AssertNoCloseAsync(expectOriginalLot: false);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var lot = await db.ProductionBalLots.SingleAsync(x => x.Uid == poolId);
            lot.TotalCost = expectedValue;
            lot.AverageUnitCost = expectedValue / 6m;
            (await db.ProductionPoolValuationRows.SingleAsync(x => x.ProductionBalLotId == poolId)).TrackedValue = expectedValue;
            await db.SaveChangesAsync();
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var lot = await db.ProductionBalLots.SingleAsync(x => x.Uid == poolId);
            lot.Qty = 0m;
            lot.BaseQty = 0m;
            lot.TotalCost = 0m;
            lot.AverageUnitCost = 0m;
            await db.SaveChangesAsync();
        }
        var missingLivePool = await close.CloseAsync(Request());
        Assert.False(missingLivePool.Succeeded);
        Assert.Contains("quantity/value reconciliation failed", missingLivePool.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await AssertNoCloseAsync(expectOriginalLot: false);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var lot = await db.ProductionBalLots.SingleAsync(x => x.Uid == poolId);
            lot.Qty = 6m;
            lot.BaseQty = 6m;
            lot.TotalCost = expectedValue;
            lot.AverageUnitCost = expectedValue / 6m;
            await db.SaveChangesAsync();
        }
        if (failure is not null)
        {
            failure.Arm();
            var error = await Assert.ThrowsAnyAsync<Exception>(() => close.CloseAsync(Request()));
            Assert.Contains("Injected close-save failure", error.ToString());
            await AssertNoCloseAsync();
        }
        var closed = await close.CloseAsync(Request());
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        var header = Assert.Single((await close.ListAsync()).ListPage!.Headers);
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify WIP value guard"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        var reclosed = await close.CloseAsync(Request());
        Assert.True(reclosed.Succeeded, reclosed.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        var snapshots = await final.StockPeriodSnapshotHdrs.Include(x => x.Lines)
            .Where(x => x.PeriodKey == "2026-10").OrderBy(x => x.Revision).ToArrayAsync();
        Assert.Equal(2, snapshots.Length);
        Assert.All(snapshots, s => Assert.Equal(6m, Assert.Single(s.Lines,
            l => l.LedgerArea == "PRODUCTION" && l.StockIdentity == poolId.ToString()).BaseQty));
        var pool = await final.ProductionPoolValuationRows.SingleAsync(x => x.ProductionBalLotId == poolId);
        Assert.Equal((6m, expectedValue), (pool.TrackedBaseQty, pool.TrackedValue));
    }

    [Fact]
    public async Task Production_month_close_does_not_block_for_pool_created_after_the_period()
    {
        var today = new DateTime(2026, 12, 15);
        var wo = await SeedMasterAndWorkOrderAsync(StockCostMethods.MovingAverage, "WO-WIP-LATER-VALUE");
        await PostMiscReceiptAsync(new DateTime(2026, 10, 1, 9, 0, 0), 10m, 10m, today);
        var poolId = await PostMaterialIssueAsync(wo, await GetBinAIdAsync(), 6m, new DateTime(2026, 11, 2, 9, 0, 0), today);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.ProductionPoolValuationRows.SingleAsync(x => x.ProductionBalLotId == poolId)).TrackedValue += 1m;
            await db.SaveChangesAsync();
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = AllowAll();
        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(today), new IvInventoryReconciliationService(_factory, tenant, access),
            NullLogger<IvPeriodCloseService>.Instance);
        var result = await close.CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = new DateTime(2026, 10, 1), PeriodTo = new DateTime(2026, 10, 31)
        });
        Assert.True(result.Succeeded, result.ErrorMessage);
        await using var check = await _factory.CreateDbContextAsync();
        var snapshot = await check.StockPeriodSnapshotHdrs.Include(x => x.Lines).SingleAsync();
        Assert.DoesNotContain(snapshot.Lines, l => l.LedgerArea == "PRODUCTION" && l.StockIdentity == poolId.ToString());
    }

    [Fact]
    public async Task Production_month_close_refuses_inconsistent_later_pool_history_atomically()
    {
        var today = new DateTime(2026, 12, 15);
        var wo = await SeedMasterAndWorkOrderAsync(StockCostMethods.MovingAverage, "WO-WIP-BAD-EVIDENCE");
        await PostMiscReceiptAsync(new DateTime(2026, 10, 1, 9, 0, 0), 10m, 10m, today);
        var binId = await GetBinAIdAsync();
        var poolId = await PostMaterialIssueAsync(wo, binId, 6m, new DateTime(2026, 11, 2, 9, 0, 0), today);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var pool = await db.ProductionBalLots.SingleAsync(x => x.Uid == poolId);
            pool.BaseQty = 5m; // Simulate damaged live balance; the sealed movement still records six.
            await db.SaveChangesAsync();
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = AllowAll();
        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(today), new IvInventoryReconciliationService(_factory, tenant, access),
            NullLogger<IvPeriodCloseService>.Instance);
        var result = await close.CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = new DateTime(2026, 10, 1), PeriodTo = new DateTime(2026, 10, 31)
        });
        Assert.False(result.Succeeded);
        Assert.Contains("Production pool", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(5m, (await check.ProductionBalLots.SingleAsync(x => x.Uid == poolId)).BaseQty);
        Assert.Empty(await check.IvPeriodCloseHdrs.ToArrayAsync());
        Assert.Empty(await check.StockPeriodSnapshotHdrs.ToArrayAsync());
        Assert.Empty(await check.StockValuationPeriodSnapshotHdrs.ToArrayAsync());
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_production_month_close_uses_period_end_wip_after_later_return()
    {
        var factory = await CreateSqlScratchFactoryAsync();
        await using var fixture = new ProductionStockReturnDirectReplayTests(factory);
        await fixture.ExerciseProductionMonthEndAsync(StockCostMethods.MovingAverage, issueAfterClose: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_production_month_close_refuses_mismatched_verified_wip_value_atomically()
    {
        var failure = new FailAfterCloseSaveInterceptor();
        var factory = await CreateSqlScratchFactoryAsync(failure);
        await using var fixture = new ProductionStockReturnDirectReplayTests(factory);
        await fixture.ExerciseVerifiedWipValueCloseAsync(StockCostMethods.MovingAverage, concurrent: true, failure: failure);
    }

    private static async Task<IDbContextFactory<AppDbContext>> CreateSqlScratchFactoryAsync(
        SaveChangesInterceptor? interceptor = null)
    {
        var connectionString = Environment.GetEnvironmentVariable("ERPWEB_MULTI_WAC_SQL_TEST_CONNECTION")
            ?? throw new InvalidOperationException("An isolated SQL Server connection is required.");
        var info = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
        if (!string.Equals(info.DataSource, @".\SQLEXPRESS", StringComparison.OrdinalIgnoreCase)
            || !System.Text.RegularExpressions.Regex.IsMatch(info.InitialCatalog,
                @"\ACodex_ReplayNeutral_Test_[0-9a-f]{12}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new InvalidOperationException("The SQL test requires a dedicated SQLEXPRESS scratch database.");
        await using (var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT CASE WHEN DB_NAME() = @name THEN COUNT(*) ELSE -1 END FROM sys.tables";
            command.Parameters.AddWithValue("@name", info.InitialCatalog);
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) != 0)
                throw new InvalidOperationException("The identity-checked scratch database must be empty.");
        }
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString);
        if (interceptor is not null) options.AddInterceptors(interceptor);
        IDbContextFactory<AppDbContext> factory = new TestDbContextFactory(options.Options);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();
        return factory;
    }

    private sealed class FailAfterCloseSaveInterceptor : SaveChangesInterceptor
    {
        private int _armed;
        public void Arm() => Interlocked.Exchange(ref _armed, 1);
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
                throw new InvalidOperationException("Injected close-save failure");
            return ValueTask.FromResult(result);
        }
    }

    private async Task ExerciseProductionMonthEndAsync(string method, bool issueAfterClose)
    {
        var today = new DateTime(2026, 12, 15);
        var octoberFrom = new DateTime(2026, 10, 1);
        var octoberTo = new DateTime(2026, 10, 31);
        var wo = await SeedMasterAndWorkOrderAsync(method, $"WO-WIP-CLOSE-{method}");
        await PostMiscReceiptAsync(new DateTime(2026, 10, 1, 9, 0, 0), 10m, 10m, today);
        var binId = await GetBinAIdAsync();
        var poolId = await PostMaterialIssueAsync(wo, binId, 6m,
            issueAfterClose ? new DateTime(2026, 11, 2, 9, 0, 0) : new DateTime(2026, 10, 2, 9, 0, 0), today);
        var returnService = CreateReturnService(today, enableReplay: false);
        ProductionStockReturnDocument? returned = null;
        if (!issueAfterClose)
        {
            var draft = await SaveReturnDraftAsync(returnService, wo, poolId, 6m, new DateTime(2026, 11, 3, 9, 0, 0));
            var posted = await returnService.PostAsync(new ProductionStockReturnCommand(draft.Id, draft.RowVersion, Guid.NewGuid()));
            Assert.True(posted.Succeeded, posted.Message);
            returned = posted.Data!;
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = AllowAll();
        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(today), new IvInventoryReconciliationService(_factory, tenant, access),
            NullLogger<IvPeriodCloseService>.Instance);
        async Task CloseOctoberAsync()
        {
            var result = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = octoberFrom, PeriodTo = octoberTo });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        async Task AssertOctoberAsync(int revision)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var physical = await db.StockPeriodSnapshotHdrs.Include(x => x.Lines)
                .SingleAsync(x => x.PeriodKey == "2026-10" && x.Revision == revision);
            var stock = physical.Lines.Where(x => x.LedgerArea == "INVENTORY" && x.ItemCode == "RM001").Sum(x => x.BaseQty);
            var production = physical.Lines.Where(x => x.LedgerArea == "PRODUCTION" && x.StockIdentity == poolId.ToString()).ToArray();
            Assert.Equal(issueAfterClose ? 10m : 4m, stock);
            if (issueAfterClose)
                Assert.Empty(production);
            else
                Assert.Equal(6m, Assert.Single(production).BaseQty);
            var valuation = await db.StockValuationPeriodSnapshotHdrs.Include(x => x.Lines)
                .SingleAsync(x => x.PeriodKey == "2026-10" && x.Revision == revision);
            var cost = Assert.Single(valuation.Lines, x => x.ItemCode == "RM001");
            var expectedQty = issueAfterClose ? 10m : 4m;
            Assert.Equal(expectedQty, cost.ClosingQty);
            Assert.Equal(expectedQty * (method == StockCostMethods.Standard ? 12m : 10m), cost.ClosingValue);
        }

        await CloseOctoberAsync();
        await AssertOctoberAsync(1);
        var list = await close.ListAsync();
        var header = Assert.Single(list.ListPage!.Headers, x => x.PeriodFrom == octoberFrom);
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify WIP month-end cutoff"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);

        if (issueAfterClose)
        {
            int batchNo;
            await using (var db = await _factory.CreateDbContextAsync())
                batchNo = (await db.ProductionMaterialMovements.SingleAsync(x => x.ProductionBalLotId == poolId
                    && x.MovementType == ProductionMaterialMovementTypes.Issue)).InventoryBatchNo!.Value;
            var issue = CreateIssueService(today, enableReplay: false);
            var rollback = await issue.RollbackAsync(new ProductionMaterialIssueRollbackRequest
            {
                InventoryBatchNo = batchNo, PostingRequestId = Guid.NewGuid().ToString("N"), Reason = "Verify month-end cutoff"
            });
            Assert.True(rollback.Succeeded, rollback.Message);
            var deleted = await issue.DeleteAsync([batchNo]);
            Assert.True(deleted.Succeeded && deleted.Data!.SucceededCount == 1, deleted.Message);
        }
        else
        {
            var rollback = await returnService.RollbackAsync(new ProductionStockReturnCommand(
                returned!.Id, returned.RowVersion, Guid.NewGuid(), "Verify month-end cutoff"));
            Assert.True(rollback.Succeeded, rollback.Message);
            var deleted = await returnService.DeleteAsync(rollback.Data!.Id, rollback.Data.RowVersion);
            Assert.True(deleted.Succeeded, deleted.Message);
        }
        await CloseOctoberAsync();
        await AssertOctoberAsync(1);
        await AssertOctoberAsync(2);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Period_close_reopen_direct_prtn_replay_and_rollback_reconcile_wip_and_inventory(string method)
    {
        var businessDate = new DateTime(2026, 11, 15);
        var from = new DateTime(2026, 10, 1);
        var to = new DateTime(2026, 10, 31);
        var wo = await SeedMasterAndWorkOrderAsync(method, $"WO-PRTN-CLOSE-{method}");
        await PostMiscReceiptAsync(new DateTime(2026, 10, 1, 9, 0, 0), 10m, 10m, businessDate);
        var binId = await GetBinAIdAsync();
        var poolId = await PostMaterialIssueAsync(wo, binId, 6m, new DateTime(2026, 10, 1, 11, 0, 0), businessDate);
        await PostMiscReceiptAsync(new DateTime(2026, 10, 4, 9, 0, 0), 2m, 25m, businessDate);
        var laterIssue = await PostMiscIssueAsync(new DateTime(2026, 10, 5, 9, 0, 0), binId, 5m, businessDate);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = AllowAll();
        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(businessDate),
            new IvInventoryReconciliationService(_factory, tenant, access),
            NullLogger<IvPeriodCloseService>.Instance);
        var service = CreateReturnService(businessDate, enableReplay: true);

        async Task CloseAsync()
        {
            var result = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = from, PeriodTo = to });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }

        async Task ReopenAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == from);
            var result = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify Production return replay"
            });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }

        async Task AssertSnapshotAsync(int revision, decimal qty, decimal value, decimal wipQty)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var physical = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-10" && h.Revision == revision);
            Assert.Equal(qty, physical.Lines.Where(l => l.LedgerArea == "INVENTORY" && l.ItemCode == "RM001").Sum(l => l.BaseQty));
            Assert.Equal(wipQty, physical.Lines.Where(l => l.LedgerArea == "PRODUCTION" && l.ItemCode == "RM001").Sum(l => l.BaseQty));
            var valuation = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-10" && h.Revision == revision);
            var line = Assert.Single(valuation.Lines, l => l.ItemCode == "RM001");
            Assert.Equal(method, line.CostMethod);
            Assert.Equal(qty, line.ClosingQty);
            Assert.Equal(value, line.ClosingValue);
        }

        async Task AssertCurrentAsync(decimal qty, decimal value, decimal wipQty, decimal wipValue, decimal laterCost)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "RM001");
            Assert.Equal(qty, state.OnHandBaseQty);
            Assert.Equal(value, state.InventoryValue);
            Assert.Equal(qty, (await db.IvBalLocs.SingleAsync(b => b.Id == binId)).StdQty);
            var lot = await db.ProductionBalLots.SingleAsync(l => l.Uid == poolId);
            var pool = await db.ProductionPoolValuationRows.SingleAsync(p => p.ProductionBalLotId == poolId);
            Assert.Equal(wipQty, lot.BaseQty);
            Assert.Equal(wipValue, lot.TotalCost);
            Assert.Equal(ProductionPoolValuationService.Verified, pool.Status);
            Assert.Equal(wipQty, pool.TrackedBaseQty);
            Assert.Equal(wipValue, pool.TrackedValue);
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == laterIssue && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(laterCost, active.Sum(f => f.CostAmount));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "RM001").ToListAsync();
                Assert.Equal(qty, layers.Sum(l => l.RemainingQty));
                Assert.Equal(value, layers.Sum(l => l.RemainingValue));
            }
        }

        var beforeValue = method switch { StockCostMethods.MovingAverage => 15m, StockCostMethods.Standard => 12m, _ => 25m };
        var afterValue = method switch { StockCostMethods.MovingAverage => 65m, StockCostMethods.Standard => 60m, _ => 80m };
        var beforeWip = method == StockCostMethods.Standard ? 72m : 60m;
        var afterWip = method == StockCostMethods.Standard ? 24m : 20m;
        var beforeIssue = method switch { StockCostMethods.MovingAverage => 75m, StockCostMethods.Standard => 60m, _ => 65m };
        var afterIssue = method switch { StockCostMethods.MovingAverage => 65m, StockCostMethods.Standard => 60m, _ => 50m };

        await CloseAsync();
        await AssertSnapshotAsync(1, 1m, beforeValue, 6m);
        await AssertCurrentAsync(1m, beforeValue, 6m, beforeWip, beforeIssue);
        await ReopenAsync();
        var draft = await SaveReturnDraftAsync(service, wo, poolId, 4m, new DateTime(2026, 10, 3, 9, 0, 0));
        var post = await service.PostAsync(new ProductionStockReturnCommand(draft.Id, draft.RowVersion, Guid.NewGuid()));
        Assert.True(post.Succeeded, post.Message);
        var document = post.Data!;
        await CloseAsync();
        await AssertSnapshotAsync(2, 5m, afterValue, 2m);
        await AssertCurrentAsync(5m, afterValue, 2m, afterWip, afterIssue);
        var blocked = await service.RollbackAsync(new ProductionStockReturnCommand(document.Id, document.RowVersion, Guid.NewGuid(), "Closed period must refuse"));
        Assert.False(blocked.Succeeded);
        await AssertCurrentAsync(5m, afterValue, 2m, afterWip, afterIssue);

        await ReopenAsync();
        var rollback = await service.RollbackAsync(new ProductionStockReturnCommand(document.Id, document.RowVersion, Guid.NewGuid(), "Reopened period correction"));
        Assert.True(rollback.Succeeded, rollback.Message);
        document = rollback.Data!;
        var deleted = await service.DeleteAsync(document.Id, document.RowVersion);
        Assert.True(deleted.Succeeded, deleted.Message);
        await CloseAsync();
        await AssertSnapshotAsync(1, 1m, beforeValue, 6m);
        await AssertSnapshotAsync(2, 5m, afterValue, 2m);
        await AssertSnapshotAsync(3, 1m, beforeValue, 6m);
        await AssertCurrentAsync(1m, beforeValue, 6m, beforeWip, beforeIssue);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("cross-month")]
    [InlineData("later-count")]
    [InlineData("earlier-than-issue")]
    [InlineData("rollback-shortage")]
    [InlineData("rollback-qa-physical-hold")]
    public async Task Direct_backdated_production_stock_return_rejects_disabled_or_unsupported_tail_atomically(string mode)
    {
        var day1Receipt = new DateTime(2026, 10, 1, 9, 0, 0);
        var day1Issue = new DateTime(2026, 10, 1, 11, 0, 0);
        var returnDate = mode == "earlier-than-issue"
            ? new DateTime(2026, 10, 1, 8, 0, 0)
            : new DateTime(2026, 10, 3, 9, 0, 0);
        var day4 = new DateTime(2026, 10, 4, 9, 0, 0);
        var day5 = mode == "cross-month"
            ? new DateTime(2026, 11, 2, 9, 0, 0)
            : new DateTime(2026, 10, 5, 9, 0, 0);
        var businessDate = mode == "cross-month" ? new DateTime(2026, 11, 5) : new DateTime(2026, 10, 10);

        var wo = await SeedMasterAndWorkOrderAsync(StockCostMethods.MovingAverage, "WO-PRTN-REFUSE");

        // Day 1: MR +10 @ $10, then IP -6 -> Pool has 6 @ $10 ($60); Inventory has 4 @ $10 ($40)
        await PostMiscReceiptAsync(day1Receipt, 10m, 10m, businessDate);
        var binAId = await GetBinAIdAsync();
        var poolId = await PostMaterialIssueAsync(wo, binAId, 6m, day1Issue, businessDate);

        if (mode is "rollback-shortage" or "rollback-qa-physical-hold")
        {
            // Post Day 3 PRTN +4 first, then Day 4 MR +2, then Day 5 MI (-7 for shortage or -5 for QA hold)
            var qaPhysical = mode == "rollback-qa-physical-hold" ? new QaPhysicalHoldAuthorizationService() : null;
            var prtnSvc = CreateReturnService(businessDate, enableReplay: true, qaPhysical: qaPhysical);
            var doc = await SaveReturnDraftAsync(prtnSvc, wo, poolId, 4m, returnDate);

            var posted = await prtnSvc.PostAsync(new ProductionStockReturnCommand(doc.Id, doc.RowVersion, Guid.NewGuid()));
            Assert.True(posted.Succeeded, posted.Message);
            doc = posted.Data!;

            await PostMiscReceiptAsync(day4, 2m, 25m, businessDate);
            var miQty = mode == "rollback-shortage" ? 7m : 5m;
            await PostMiscIssueAsync(day5, binAId, miQty, businessDate);

            if (mode == "rollback-qa-physical-hold")
                await SeedQaPhysicalHoldAsync(binAId, 2m); // Final qty without PRTN would be 1 < 2 held

            var beforeRb = await CaptureSnapshotAsync(binAId, doc.BatchNo, poolId);
            var rb = await prtnSvc.RollbackAsync(new ProductionStockReturnCommand(
                doc.Id, doc.RowVersion, Guid.NewGuid(), "should be rejected atomically"));
            Assert.False(rb.Succeeded);
            Assert.NotEqual(IvMasterErrorCode.Concurrency, rb.ErrorCode);
            if (mode == "rollback-qa-physical-hold")
                Assert.Contains("hold", rb.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            else
                Assert.True(
                    (rb.Message ?? string.Empty).Contains("negative", StringComparison.OrdinalIgnoreCase)
                    || (rb.Message ?? string.Empty).Contains("shortage", StringComparison.OrdinalIgnoreCase)
                    || (rb.Message ?? string.Empty).Contains("insufficient", StringComparison.OrdinalIgnoreCase),
                    $"Unexpected rollback-shortage message: {rb.Message}");
            Assert.Equal(beforeRb, await CaptureSnapshotAsync(binAId, doc.BatchNo, poolId));
            return;
        }

        if (mode == "later-count")
        {
            await PostStockCountAsync(day4.Date, binAId, countedQty: 3m, businessDate);
        }
        else
        {
            await PostMiscReceiptAsync(day4, 2m, 25m, businessDate);
            await PostMiscIssueAsync(day5, binAId, 5m, businessDate);
        }

        var replayEnabled = mode != "disabled";
        var svc = CreateReturnService(businessDate, enableReplay: replayEnabled);
        var savedDoc = await SaveReturnDraftAsync(svc, wo, poolId, 4m, returnDate);

        var beforePost = await CaptureSnapshotAsync(binAId, savedDoc.BatchNo, poolId);
        var failedPost = await svc.PostAsync(new ProductionStockReturnCommand(
            savedDoc.Id, savedDoc.RowVersion, Guid.NewGuid()));
        Assert.False(failedPost.Succeeded);
        Assert.NotEqual(IvMasterErrorCode.Concurrency, failedPost.ErrorCode);
        if (mode == "later-count")
            Assert.Contains("count", failedPost.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        else if (mode == "earlier-than-issue")
            Assert.Contains("precedes", failedPost.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        else if (mode == "cross-month")
            Assert.True(
                (failedPost.Message ?? string.Empty).Contains("month", StringComparison.OrdinalIgnoreCase)
                || (failedPost.Message ?? string.Empty).Contains("period", StringComparison.OrdinalIgnoreCase),
                $"Unexpected cross-month message: {failedPost.Message}");
        else if (mode == "disabled")
            Assert.Contains("historical", failedPost.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforePost, await CaptureSnapshotAsync(binAId, savedDoc.BatchNo, poolId));
    }

    [Fact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_wac_backdated_production_stock_return_replays_later_issue_atomically()
    {
        await RunSqlServerDirectPrtnReplayAsync(StockCostMethods.MovingAverage);
    }

    [Fact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_standard_backdated_production_stock_return_replays_later_issue_atomically()
    {
        await RunSqlServerDirectPrtnReplayAsync(StockCostMethods.Standard);
    }

    [Fact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_fifo_backdated_production_stock_return_replays_later_issue_atomically()
    {
        await RunSqlServerDirectPrtnReplayAsync(StockCostMethods.Fifo);
    }

    private static async Task RunSqlServerDirectPrtnReplayAsync(string method)
    {
        var connectionString = Environment.GetEnvironmentVariable("ERPWEB_MULTI_WAC_SQL_TEST_CONNECTION");
        if (string.IsNullOrWhiteSpace(connectionString))
            return;
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString).Options;
        IDbContextFactory<AppDbContext> factory = new TestDbContextFactory(options);
        await using (var init = await factory.CreateDbContextAsync())
            await init.Database.EnsureCreatedAsync();
        await using var fixture = new ProductionStockReturnDirectReplayTests(factory);
        await fixture.ExerciseDirectBackdatedReturnAsync(method, sqlServer: true);
    }

    private async Task ExerciseDirectBackdatedReturnAsync(string method, bool sqlServer)
    {
        var day1Receipt = new DateTime(2026, 10, 1, 9, 0, 0);
        var day1Issue = new DateTime(2026, 10, 1, 11, 0, 0);
        var day3Return = new DateTime(2026, 10, 3, 9, 0, 0);
        var day4Receipt = new DateTime(2026, 10, 4, 9, 0, 0);
        var day5Issue = new DateTime(2026, 10, 5, 9, 0, 0);
        var businessDate = new DateTime(2026, 10, 10);

        var wo = await SeedMasterAndWorkOrderAsync(method, $"WO-PRTN-{method}");

        // Day 1: MR1 +10 @ $10, IP -6 -> Inventory: 4 EA ($40 WAC/FIFO, $48 Std); Pool: 6 EA ($60 WAC/FIFO, $72 Std)
        // Day 4: MR2 +2 @ $25 -> Inventory: 6 EA ($90 WAC/FIFO, $72 Std)
        // Day 5: MI -5 -> Pre-PRTN Inventory: 1 EA ($15 WAC, $25 FIFO, $12 Std); MI cost: $75 WAC, $65 FIFO, $60 Std
        await PostMiscReceiptAsync(day1Receipt, 10m, 10m, businessDate);
        var binAId = await GetBinAIdAsync();
        var poolId = await PostMaterialIssueAsync(wo, binAId, 6m, day1Issue, businessDate);
        await PostMiscReceiptAsync(day4Receipt, 2m, 25m, businessDate);
        var laterMiBatchNo = await PostMiscIssueAsync(day5Issue, binAId, 5m, businessDate);

        const decimal returnQty = 4m;
        var expectedReturnValue = method == StockCostMethods.Standard ? 48m : 40m;
        var expectedPoolBeforeValue = method == StockCostMethods.Standard ? 72m : 60m;
        var expectedPoolAfterValue = method == StockCostMethods.Standard ? 24m : 20m;

        var expectedPreValue = method switch
        {
            StockCostMethods.MovingAverage => 15m,
            StockCostMethods.Standard => 12m,
            _ => 25m
        };
        var expectedPreMiCost = method switch
        {
            StockCostMethods.MovingAverage => 75m,
            StockCostMethods.Standard => 60m,
            _ => 65m
        };

        var expectedPostValue = method switch
        {
            StockCostMethods.MovingAverage => 65m,
            StockCostMethods.Standard => 60m,
            _ => 80m
        };
        var expectedPostMiCost = method switch
        {
            StockCostMethods.MovingAverage => 65m,
            StockCostMethods.Standard => 60m,
            _ => 50m
        };

        // Save backdated Day 3 PRTN draft (+4 EA from pool back into BIN-A)
        var doc = await SaveReturnDraftAsync(
            CreateReturnService(businessDate, enableReplay: true), wo, poolId, returnQty, day3Return);

        for (var cycle = 1; cycle <= 2; cycle++)
        {
            if (sqlServer && cycle == 1)
            {
                await AssertSqlServerSealFailureAtomicAsync(binAId, doc.BatchNo, poolId, async () =>
                {
                    var svc = CreateReturnService(businessDate, enableReplay: true);
                    var r = await svc.PostAsync(new ProductionStockReturnCommand(doc.Id, doc.RowVersion, Guid.NewGuid()));
                    return r.Succeeded;
                });

                var concurrentPosts = await Task.WhenAll(
                    CreateReturnService(businessDate, enableReplay: true).PostAsync(
                        new ProductionStockReturnCommand(doc.Id, doc.RowVersion, Guid.NewGuid())),
                    CreateReturnService(businessDate, enableReplay: true).PostAsync(
                        new ProductionStockReturnCommand(doc.Id, doc.RowVersion, Guid.NewGuid())));
                Assert.Equal(1, concurrentPosts.Count(r => r.Succeeded));
                Assert.Equal(1, concurrentPosts.Count(r => !r.Succeeded));
                doc = concurrentPosts.Single(r => r.Succeeded).Data!;
            }
            else
            {
                var posted = await CreateReturnService(businessDate, enableReplay: true)
                    .PostAsync(new ProductionStockReturnCommand(doc.Id, doc.RowVersion, Guid.NewGuid()));
                Assert.True(posted.Succeeded, posted.Message);
                doc = posted.Data!;
            }

            await AssertPostedStateAsync(
                method, doc, binAId, poolId, laterMiBatchNo, cycle,
                returnQty, expectedReturnValue, expectedPoolAfterValue,
                expectedPostValue, expectedPostMiCost);

            if (sqlServer && cycle == 1)
            {
                await AssertSqlServerSealFailureAtomicAsync(binAId, doc.BatchNo, poolId, async () =>
                {
                    var svc = CreateReturnService(businessDate, enableReplay: true);
                    var r = await svc.RollbackAsync(new ProductionStockReturnCommand(
                        doc.Id, doc.RowVersion, Guid.NewGuid(), "seal failure check"));
                    return r.Succeeded;
                });

                var concurrentRollbacks = await Task.WhenAll(
                    CreateReturnService(businessDate, enableReplay: true).RollbackAsync(
                        new ProductionStockReturnCommand(doc.Id, doc.RowVersion, Guid.NewGuid(), "race rollback 1")),
                    CreateReturnService(businessDate, enableReplay: true).RollbackAsync(
                        new ProductionStockReturnCommand(doc.Id, doc.RowVersion, Guid.NewGuid(), "race rollback 2")));
                Assert.Equal(1, concurrentRollbacks.Count(r => r.Succeeded));
                Assert.Equal(1, concurrentRollbacks.Count(r => !r.Succeeded));
                doc = concurrentRollbacks.Single(r => r.Succeeded).Data!;
            }
            else
            {
                var rolledBack = await CreateReturnService(businessDate, enableReplay: true)
                    .RollbackAsync(new ProductionStockReturnCommand(
                        doc.Id, doc.RowVersion, Guid.NewGuid(), $"cycle {cycle} rollback"));
                Assert.True(rolledBack.Succeeded, rolledBack.Message);
                doc = rolledBack.Data!;
            }

            await AssertRolledBackStateAsync(
                method, doc, binAId, poolId, laterMiBatchNo, cycle,
                expectedPoolBeforeValue, expectedPreValue, expectedPreMiCost);
        }
    }

    private async Task AssertPostedStateAsync(
        string method,
        ProductionStockReturnDocument doc,
        int binAId,
        long poolId,
        int laterMiBatchNo,
        int cycle,
        decimal returnQty,
        decimal expectedReturnValue,
        decimal expectedPoolAfterValue,
        decimal expectedEndValue,
        decimal expectedMiCost)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "RM001");
        Assert.Equal(5m, state.OnHandBaseQty);
        Assert.Equal(expectedEndValue, state.InventoryValue);
        Assert.Equal(5m, (await db.IvBalLocs.SingleAsync(b => b.Id == binAId)).StdQty);

        var batch = await db.IvTrxBatches.SingleAsync(b => b.BatchNo == doc.BatchNo);
        Assert.Equal(IvBatchStatuses.Posted, batch.BatchStatus);
        var ret = await db.ProductionStockReturns.SingleAsync(r => r.BatchId == doc.Id);
        Assert.Equal(cycle, ret.DocumentRevision);
        Assert.NotNull(ret.PostingId);

        var returnFact = await db.ProductionStockReturnFacts.SingleAsync(f =>
            f.BatchId == doc.Id && f.StockPostingId == ret.PostingId && f.ReversesFactId == null);
        Assert.Equal(returnQty, returnFact.BaseQty);
        Assert.Equal(expectedReturnValue, returnFact.TotalValue);

        var invFacts = await db.StockValuationFacts.AsNoTracking()
            .Where(f => f.StockPostingId == ret.PostingId
                && f.InventoryHistoryId == returnFact.InventoryHistoryId
                && f.Direction > 0
                && f.MovementCode == "PRODUCTION_STOCK_RETURN_IN"
                && f.ValuationStatus == StockValuationStatuses.Valued)
            .ToListAsync();
        var invFact = Assert.Single(invFacts);
        Assert.Equal(method, invFact.CostMethod);
        Assert.Equal(returnQty, invFact.BaseQty);
        Assert.Equal(expectedReturnValue, invFact.CostAmount);
        Assert.NotNull(invFact.ProductionPostingLinkId);

        if (method == StockCostMethods.Standard)
        {
            var variance = await db.ProductionStandardCostVariances.AsNoTracking()
                .SingleAsync(v => v.InventoryValuationFactId == invFact.Id && v.ReversesVarianceId == null);
            Assert.Equal(returnQty, variance.BaseQty);
            Assert.Equal(expectedReturnValue, variance.ActualProductionValue);
            Assert.Equal(expectedReturnValue, variance.StandardInventoryValue);
            Assert.Equal(0m, variance.VarianceAmount);
        }

        var pool = await db.ProductionBalLots.SingleAsync(p => p.Uid == poolId);
        Assert.Equal(2m, pool.BaseQty);
        Assert.Equal(expectedPoolAfterValue, pool.TotalCost);
        var poolVal = await db.ProductionPoolValuationRows.SingleAsync(p => p.ProductionBalLotId == poolId);
        Assert.Equal(ProductionPoolValuationService.Verified, poolVal.Status);
        Assert.Equal(2m, poolVal.TrackedBaseQty);
        Assert.Equal(expectedPoolAfterValue, poolVal.TrackedValue);

        var miHist = await db.IvTrxHistories.AsNoTracking()
            .SingleAsync(h => h.BatchNo == laterMiBatchNo && h.EntryRole == "ORIGINAL");
        var activeMiFacts = (await StockReplayValuationGenerationResolver.ResolveAsync(
            db, "DEMO", "HQ", [miHist]))[miHist.Id];
        Assert.Equal(expectedMiCost, StockLedgerPrecision.Money(activeMiFacts.Sum(f => f.CostAmount)));

        if (method == StockCostMethods.Fifo)
        {
            var layers = await db.StockFifoLayers.AsNoTracking()
                .Where(l => l.ItemCode == "RM001")
                .OrderBy(l => l.Id)
                .ToArrayAsync();
            // Layer 0 = MR1 (closed), Layer 1 = MR2 (2 @ $25 = $50 Open), latest PRTN layer = 3 @ $10 = $30 Open
            Assert.Equal(2 + cycle, layers.Length);
            Assert.Equal(0m, layers[0].RemainingQty);
            Assert.Equal(StockFifoLayerStatuses.Closed, layers[0].Status);
            Assert.Equal(2m, layers[1].RemainingQty);
            Assert.Equal(50m, layers[1].RemainingValue);
            Assert.Equal(StockFifoLayerStatuses.Open, layers[1].Status);
            var activePrtnLayer = layers[^1];
            Assert.Equal(ProductionDocumentTypes.ProductionStockReturn, activePrtnLayer.SourceDocumentType);
            Assert.Equal(3m, activePrtnLayer.RemainingQty);
            Assert.Equal(30m, activePrtnLayer.RemainingValue);
            Assert.Equal(StockFifoLayerStatuses.Open, activePrtnLayer.Status);
            Assert.Equal(2, activeMiFacts.Count);
        }

        var snapshotDiff = await StockValuationSnapshotBuilder.AppendAsync(
            db, "DEMO", "HQ", new DateTime(2026, 10, 1), new DateTime(2026, 10, 31), "tester", CancellationToken.None);
        Assert.Null(snapshotDiff);
    }

    private async Task AssertRolledBackStateAsync(
        string method,
        ProductionStockReturnDocument doc,
        int binAId,
        long poolId,
        int laterMiBatchNo,
        int cycle,
        decimal expectedPoolBeforeValue,
        decimal expectedEndValue,
        decimal expectedMiCost)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "RM001");
        Assert.Equal(1m, state.OnHandBaseQty);
        Assert.Equal(expectedEndValue, state.InventoryValue);
        Assert.Equal(1m, (await db.IvBalLocs.SingleAsync(b => b.Id == binAId)).StdQty);

        var batch = await db.IvTrxBatches.SingleAsync(b => b.BatchNo == doc.BatchNo);
        Assert.Equal(IvBatchStatuses.New, batch.BatchStatus);
        var ret = await db.ProductionStockReturns.SingleAsync(r => r.BatchId == doc.Id);
        Assert.Equal(cycle + 1, ret.DocumentRevision);
        Assert.NotNull(ret.ReversalPostingId);

        var pool = await db.ProductionBalLots.SingleAsync(p => p.Uid == poolId);
        Assert.Equal(6m, pool.BaseQty);
        Assert.Equal(expectedPoolBeforeValue, pool.TotalCost);
        var poolVal = await db.ProductionPoolValuationRows.SingleAsync(p => p.ProductionBalLotId == poolId);
        Assert.Equal(ProductionPoolValuationService.Verified, poolVal.Status);
        Assert.Equal(6m, poolVal.TrackedBaseQty);
        Assert.Equal(expectedPoolBeforeValue, poolVal.TrackedValue);

        var miHist = await db.IvTrxHistories.AsNoTracking()
            .SingleAsync(h => h.BatchNo == laterMiBatchNo && h.EntryRole == "ORIGINAL");
        var activeMiFacts = (await StockReplayValuationGenerationResolver.ResolveAsync(
            db, "DEMO", "HQ", [miHist]))[miHist.Id];
        Assert.Equal(expectedMiCost, StockLedgerPrecision.Money(activeMiFacts.Sum(f => f.CostAmount)));

        if (method == StockCostMethods.Fifo)
        {
            var layers = await db.StockFifoLayers.AsNoTracking()
                .Where(l => l.ItemCode == "RM001")
                .OrderBy(l => l.Id)
                .ToArrayAsync();
            Assert.Equal(2 + cycle, layers.Length);
            Assert.Equal(0m, layers[0].RemainingQty);
            Assert.Equal(StockFifoLayerStatuses.Closed, layers[0].Status);
            Assert.Equal(1m, layers[1].RemainingQty);
            Assert.Equal(25m, layers[1].RemainingValue);
            Assert.Equal(StockFifoLayerStatuses.Open, layers[1].Status);
            foreach (var prtnLayer in layers.Skip(2))
            {
                Assert.Equal(0m, prtnLayer.RemainingQty);
                Assert.Equal(0m, prtnLayer.RemainingValue);
                Assert.Equal(StockFifoLayerStatuses.Closed, prtnLayer.Status);
            }
            Assert.Equal(2, activeMiFacts.Count);
        }

        if (method == StockCostMethods.Standard)
        {
            var variances = await db.ProductionStandardCostVariances.AsNoTracking()
                .Where(v => v.ItemCode == "RM001")
                .ToArrayAsync();
            Assert.Equal(2 * cycle, variances.Length);
            Assert.Equal(0m, variances.Sum(v => v.VarianceAmount));
            Assert.Equal(0m, variances.Sum(v => v.ActualProductionValue));
            Assert.Equal(0m, variances.Sum(v => v.StandardInventoryValue));
        }

        var snapshotDiff = await StockValuationSnapshotBuilder.AppendAsync(
            db, "DEMO", "HQ", new DateTime(2026, 10, 1), new DateTime(2026, 10, 31), "tester", CancellationToken.None);
        Assert.Null(snapshotDiff);
    }

    private async Task AssertSqlServerSealFailureAtomicAsync(int binAId, int batchNo, long poolId, Func<Task<bool>> action)
    {
        var before = await CaptureSnapshotAsync(binAId, batchNo, poolId);
        const string constraint = "TestRejectProductionPrtnSeal";
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync(
                $"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'PRODUCTION_STOCK_RETURN' OR [SealedAtUtc] IS NULL)");
        try
        {
            var succeeded = false;
            var error = await Record.ExceptionAsync(async () => succeeded = await action());
            Assert.True(error is not null || !succeeded, "An injected seal failure must abort the PRTN replay.");
        }
        finally
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] DROP CONSTRAINT [{constraint}]");
        }

        Assert.Equal(before, await CaptureSnapshotAsync(binAId, batchNo, poolId));
        await using var check = await _factory.CreateDbContextAsync();
        await check.Database.OpenConnectionAsync();
        await using var command = check.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
        Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
    }

    private async Task<DbSnapshot> CaptureSnapshotAsync(int binAId, int batchNo, long poolId)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var state = await db.StockCostStates.AsNoTracking().SingleAsync(s => s.ItemCode == "RM001");
        var bal = await db.IvBalLocs.AsNoTracking().SingleAsync(b => b.Id == binAId);
        var batch = await db.IvTrxBatches.AsNoTracking().SingleAsync(b => b.BatchNo == batchNo);
        var pool = await db.ProductionBalLots.AsNoTracking().SingleAsync(p => p.Uid == poolId);
        return new DbSnapshot(
            await db.StockPostings.CountAsync(),
            await db.StockValuationFacts.CountAsync(),
            await db.IvTrxHistories.CountAsync(),
            await db.ProductionMaterialMovements.CountAsync(),
            await db.ProductionBalLotMovements.CountAsync(),
            await db.ProductionStockReturnFacts.CountAsync(),
            await db.ProductionPostingLinks.CountAsync(),
            state.OnHandBaseQty,
            state.InventoryValue,
            bal.StdQty,
            pool.BaseQty,
            pool.TotalCost,
            batch.BatchStatus);
    }

    private async Task<WorkOrderGraph> SeedMasterAndWorkOrderAsync(string method, string workOrderNo)
    {
        await using var db = await _factory.CreateDbContextAsync();
        if (db.Database.IsSqlite())
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");

        db.Companies.Add(new Company
        {
            CompanyCode = "DEMO",
            CompanyName = "Demo Company",
            CurrencyCode = "MYR",
            IsActive = true
        });
        db.StockLedgerEpochs.Add(new StockLedgerEpoch
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            EffectiveFrom = new DateTime(2026, 9, 1),
            Version = 2,
            Status = StockLedgerEpochStatuses.Active,
            MigrationBatchId = Guid.NewGuid(),
            ReconciliationManifestHash = new string('A', 64),
            ActivatedAtUtc = DateTime.UtcNow,
            ActivatedBy = "TEST"
        });
        db.StockCostPolicyRevisions.Add(new StockCostPolicyRevision
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            CostMethod = method,
            EffectiveFrom = new DateTime(2026, 9, 1),
            Status = StockCostPolicyStatuses.Active,
            ApprovedBy = "TEST",
            ApprovedAtUtc = DateTime.UtcNow,
            CreatedAtUtc = DateTime.UtcNow,
            CreatedBy = "TEST"
        });
        if (method == StockCostMethods.Standard)
        {
            db.ItemStandardCostRevisions.Add(new ItemStandardCostRevision
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                ItemCode = "RM001",
                EffectiveFrom = new DateTime(2026, 9, 1),
                MaterialCost = 12m,
                TotalStandardCost = 12m,
                Status = ItemStandardCostRevisionStatuses.Approved,
                Revision = 1,
                ApprovedBy = "TEST",
                ApprovedAtUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow,
                CreatedBy = "TEST"
            });
        }
        db.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true });
        db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
        db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "ACTIVE", IsActive = true });
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "RM001",
            IDesc = "Raw material",
            IClassCode = "RAW",
            StdUom = "EA",
            StockControl = true,
            LotControl = false,
            IsActive = true,
            RowVersion = [1]
        });
        db.IvWarehouses.Add(new IvWarehouse
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            WarehouseCode = "WH01",
            IsActive = true,
            RowVersion = [1]
        });
        db.IvLocations.Add(new IvLocation
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            WarehouseCode = "WH01",
            LocCode = "BIN-A",
            IsActive = true,
            RowVersion = [1]
        });
        await db.SaveChangesAsync();

        var order = new ProductionWorkOrder
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            WorkOrderNo = workOrderNo,
            ProductCode = "FG001",
            OutputUom = "EA",
            Status = ProductionWorkOrderStatuses.Released,
            PlannedQty = 100m,
            RemainingQty = 100m,
            SnapshotRevision = 1,
            SnapshotHash = new string('A', 64),
            SnapshotHashVersion = ProductionSnapshotHashVersions.Current,
            SnapshotFormatVersion = ProductionSnapshotFormatVersions.Current,
            IsLegacySnapshot = false,
            DefinitionEffectiveDate = new DateTime(2026, 10, 1),
            PlannedStartDateTime = new DateTime(2026, 10, 1),
            PlannedCompletionDateTime = new DateTime(2026, 10, 31),
            RowVersion = [1]
        };
        if (db.Database.IsSqlServer())
        {
            var bom = new PrBomHdr
            {
                CompanyCode = "DEMO",
                ProdCode = "FG001",
                DefinitionCode = "FG001",
                BaseQty = 1m,
                BaseUom = "EA"
            };
            db.PrBomHdrs.Add(bom);
            await db.SaveChangesAsync();
            order.SourceBomHdrId = bom.Uid;
        }
        var route = new ProductionWorkOrderRouteStep
        {
            WorkOrder = order,
            StageSequence = 10,
            WorkCentreCode = "WC10",
            OutputItemCode = "WIP-OUT",
            OutputType = PrRouteOutputTypes.WipStocked,
            YieldPercent = 100m,
            OutputUom = "EA",
            OutputBaseUom = "EA",
            OutputConversionFactorToBase = 1m,
            RowVersion = [1]
        };
        var op = new ProductionWorkOrderOperation
        {
            WorkOrder = order,
            RouteStep = route,
            OperationCode = "P1",
            WorkCentreCode = "WC10",
            ProcessSequence = 10,
            ProcessType = "MANUAL",
            PlannedOutputQty = 100m,
            PlannedInputUom = "EA",
            PlannedOutputUom = "EA",
            IsFinalOperation = true,
            RemainingQty = 100m,
            RowVersion = [1]
        };
        var material = new ProductionWorkOrderMaterial
        {
            WorkOrder = order,
            WorkOrderOperation = op,
            LineNo = 1,
            ComponentCode = "RM001",
            ComponentDescription = "Raw material",
            IssueMethod = PrMaterialIssueMethods.Manual,
            SupplySource = PrMaterialSupplySources.Purchased,
            RequiredQty = 100m,
            RequiredUom = "EA",
            RequiredBaseQty = 100m,
            BaseUom = "EA",
            ConversionFactorToBase = 1m,
            WarehouseCode = "WH01",
            LocationCode = "BIN-A",
            RowVersion = [1]
        };
        route.Operations.Add(op);
        order.RouteSteps.Add(route);
        order.Operations.Add(op);
        db.ProductionWorkOrders.Add(order);
        db.ProductionWorkOrderMaterials.Add(material);
        await db.SaveChangesAsync();

        if (db.Database.IsSqlite())
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");

        return new WorkOrderGraph(workOrderNo, order.Uid, route.Uid, op.Uid, material.Uid, order.SnapshotRevision, order.SnapshotHash);
    }

    private async Task<int> GetBinAIdAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        var balance = await db.IvBalLocs
            .SingleAsync(b => b.ICode == "RM001" && b.WhCode == "WH01" && b.LocCode == "BIN-A");
        if (string.IsNullOrWhiteSpace(balance.PriceEvidence))
        {
            balance.UnitPrice ??= 10m;
            balance.Cost ??= 10m;
            balance.PriceEvidence = ProductionLedgerTestFixture.TestPriceEvidence;
            await db.SaveChangesAsync();
        }
        return balance.Id;
    }

    private async Task<long> PostMaterialIssueAsync(WorkOrderGraph wo, int fromBalLocId, decimal qty, DateTime trxDate, DateTime businessDate)
    {
        var issueSvc = CreateIssueService(businessDate, enableReplay: true);
        var draft = await issueSvc.CreateAsync(new ProductionMaterialIssueSaveRequest
        {
            WorkOrderNo = wo.WorkOrderNo,
            WorkOrderOperationId = wo.OperationId,
            SnapshotRevision = wo.SnapshotRevision,
            SnapshotHash = wo.SnapshotHash,
            ProductionQtyThisIssue = qty,
            TrxDateTime = trxDate,
            RefNo = "AUTO",
            Remark = "Seed IP for PRTN replay test",
            Lines =
            [
                new ProductionMaterialIssueLineRequest
                {
                    WorkOrderMaterialId = wo.MaterialId,
                    IssueQty = qty,
                    Allocations =
                    [
                        new ProductionMaterialIssueAllocationRequest
                        {
                            FromBalLocId = fromBalLocId,
                            BaseQty = qty
                        }
                    ]
                }
            ]
        });
        Assert.True(draft.Succeeded, draft.Message);
        var posted = await issueSvc.PostAsync([draft.Data!.BatchNo]);
        Assert.True(posted.Succeeded && posted.Data!.SucceededCount == 1,
            posted.Data?.Batches.SingleOrDefault()?.Message ?? posted.Message);

        await using var db = await _factory.CreateDbContextAsync();
        var pool = await db.ProductionBalLots.AsNoTracking()
            .SingleAsync(p => p.WorkOrderId == wo.OrderId && p.WorkOrderMaterialId == wo.MaterialId);
        return pool.Uid;
    }

    private async Task<int> PostMiscReceiptAsync(DateTime trxDate, decimal qty, decimal unitPrice, DateTime businessDate)
    {
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, businessDate, enableBackdatedReplay: true);
        var saved = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = trxDate,
            Lines =
            [
                new IvMiscReceiptLineRequest
                {
                    ICode = "RM001",
                    ToWarehouse = "WH01",
                    ToLocation = "BIN-A",
                    Quantity = qty,
                    UnitPrice = unitPrice,
                    PriceConfirmed = true,
                    Uom = "EA",
                    IClassCode = "RAW",
                    IStatus = "ACTIVE",
                    Reason = "ADJ"
                }
            ]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await mr.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        return saved.BatchNo;
    }

    private async Task<int> PostMiscIssueAsync(DateTime trxDate, int fromBalLocId, decimal qty, DateTime businessDate)
    {
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, businessDate, enableBackdatedReplay: true);
        var saved = await mi.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = trxDate,
            Lines =
            [
                new IvMiscIssueLineRequest
                {
                    ICode = "RM001",
                    FromBalLocId = fromBalLocId,
                    FrWarehouse = "WH01",
                    FrLocation = "BIN-A",
                    Quantity = qty,
                    Uom = "EA",
                    IClassCode = "RAW",
                    IStatus = "ACTIVE",
                    UnitPrice = 10m
                }
            ]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await mi.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        return saved.BatchNo;
    }

    private async Task PostStockCountAsync(DateTime countDate, int balLocId, decimal countedQty, DateTime businessDate)
    {
        var countSvc = InventoryLedgerTestFixture.CreateStockCount(_factory, countDate, enableBackdatedReplay: true);
        var savedCount = await countSvc.SaveAsync(new IvStockCountSaveRequest
        {
            CountDate = countDate,
            WHCode = "WH01",
            IncludeZeroQty = true
        });
        Assert.True(savedCount.Succeeded, savedCount.ErrorMessage);
        var generated = await countSvc.GenerateAsync(savedCount.Id, discardCounts: false);
        Assert.True(generated.Succeeded, generated.ErrorMessage);
        var counted = await countSvc.SaveCountsAsync(
            savedCount.Id,
            [new IvStockCountLineCountRequest { BalLocId = balLocId, PhysicalQty = countedQty }],
            null);
        Assert.True(counted.Succeeded, counted.ErrorMessage);
        var posted = await countSvc.PostAsync(savedCount.Id);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
    }

    private async Task SeedQaPhysicalHoldAsync(int balanceId, decimal quantity)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var balance = await db.IvBalLocs.SingleAsync(b => b.Id == balanceId);
        db.QaPolicies.Add(new QaPolicy
        {
            CompanyCode = "DEMO",
            Version = 1,
            Enabled = true,
            IsPublished = true,
            PhysicalHoldEnabled = true,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester"
        });
        var line = new QaCaseLine { LineNo = 1, ItemCode = balance.ICode, Uom = "EA", Qty = quantity };
        var qaCase = new QaCase
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            CaseNo = "QA-PRTN-PHYS-HOLD",
            CaseDate = new DateTime(2026, 10, 5),
            Status = QaCaseStatuses.Approved,
            SourceType = QaSourceTypes.InventoryStock,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester",
            Lines = [line]
        };
        qaCase.PhysicalHolds.Add(new QaPhysicalHold
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            CaseLine = line,
            BalLocId = balance.Id,
            ItemCode = balance.ICode,
            WarehouseCode = balance.WhCode,
            LocationCode = balance.LocCode,
            LotNo = balance.LotNo ?? string.Empty,
            ItemStatus = balance.IStatus,
            ReservedBaseQty = quantity,
            Status = QaLogicalHoldStatuses.Active,
            Cause = QaLogicalHoldCauses.KeepHold,
            CreatedAtUtc = DateTime.UtcNow
        });
        db.QaCases.Add(qaCase);
        await db.SaveChangesAsync();
    }

    private async Task<ProductionStockReturnDocument> SaveReturnDraftAsync(
        ProductionStockReturnService service, WorkOrderGraph wo, long poolId, decimal qty, DateTime effectiveDate)
    {
        var saved = await service.SaveAsync(BuildReturnRequest(wo, poolId, qty, effectiveDate));
        Assert.True(saved.Succeeded, saved.Message);
        await using var db = await _factory.CreateDbContextAsync();
        if (db.Database.IsSqlite())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE PrProductionStockReturn SET RowVersion = X'01' WHERE BatchId = {saved.Data!.Id};");
            var loaded = await service.GetAsync(saved.Data.Id);
            Assert.True(loaded.Succeeded, loaded.Message);
            return loaded.Data!;
        }
        return saved.Data!;
    }

    private static ProductionStockReturnSaveRequest BuildReturnRequest(
        WorkOrderGraph wo, long poolId, decimal qty, DateTime effectiveDate) => new()
    {
        WorkOrderId = wo.OrderId,
        SnapshotRevision = wo.SnapshotRevision,
        SnapshotHash = wo.SnapshotHash,
        EffectiveDate = effectiveDate,
        RefNo = "PRTN-REPLAY",
        Remarks = "Backdated PRTN replay test",
        Lines =
        [
            new ProductionStockReturnLineInput
            {
                ProductionBalLotId = poolId,
                Quantity = qty,
                Reason = ProductionStockReturnReasons.Other,
                Remarks = "Return excess material"
            }
        ]
    };

    private ProductionMaterialIssueService CreateIssueService(DateTime businessDate, bool enableReplay)
    {
        var access = AllowAll();
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var clock = new FixedCurrentDateService(businessDate);
        var allocation = new ProductionMaterialAllocationService(_factory, tenant, access, clock);
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: enableReplay);
        return new ProductionMaterialIssueService(
            _factory, tenant, access, clock, allocation,
            new RunningNumberService(), new IvStockPostingRepository(), posting);
    }

    private ProductionStockReturnService CreateReturnService(
        DateTime businessDate,
        bool enableReplay,
        IQaPhysicalHoldAuthorization? qaPhysical = null)
    {
        var access = AllowAll();
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var clock = new FixedCurrentDateService(businessDate);
        var coordinator = ProductionLedgerTestFixture.CreateCoordinator(_factory);
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: enableReplay, qaPhysical: qaPhysical);
        return new ProductionStockReturnService(
            _factory, tenant, access, clock,
            new RunningNumberService(), new BranchStockTransactionLock(),
            coordinator, new IvStockPostingRepository(), new ProductionStockWriter(new StockMovementRegistry()),
            new IvInventoryHistoryWriter(), posting, qaPhysical: qaPhysical);
    }

    private static IAccessRightService AllowAll()
    {
        var mock = new Mock<IAccessRightService>();
        mock.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return mock.Object;
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
            await _connection.DisposeAsync();
    }

    private readonly record struct WorkOrderGraph(
        string WorkOrderNo, long OrderId, long RouteStepId, long OperationId, long MaterialId,
        int SnapshotRevision, string SnapshotHash);

    private readonly record struct DbSnapshot(
        int Postings, int Facts, int Histories, int MaterialMovements,
        int ProductionLotMovements, int ReturnFacts, int PostingLinks,
        decimal OnHandQty, decimal InventoryValue, decimal BinAQty,
        decimal PoolQty, decimal PoolValue, string BatchStatus);

    private sealed class SqliteUnicodeLiteralInterceptor : DbCommandInterceptor
    {
        private static string NormalizeSql(string sql) => sql
            .Replace("N'", "'", StringComparison.Ordinal)
            .Replace("[DeltaCost] = [CorrectedEffectiveTotalCost] - [PriorEffectiveTotalCost]",
                "ROUND([DeltaCost], 6) = ROUND([CorrectedEffectiveTotalCost] - [PriorEffectiveTotalCost], 6)",
                StringComparison.Ordinal);

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            command.CommandText = NormalizeSql(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            command.CommandText = NormalizeSql(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
