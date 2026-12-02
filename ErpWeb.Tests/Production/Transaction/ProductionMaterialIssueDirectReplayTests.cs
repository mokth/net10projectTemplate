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
using ErpWeb.Model.Repositories.Purchase;
using ErpWeb.Tests.Infrastructure.Fakes;
using ErpWeb.Tests.Inventory.Transaction;
using ErpWeb.Tests.Procurement.Transaction;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Production.Transaction;

[Trait(TestCategories.Name, TestCategories.Production)]
public sealed class ProductionMaterialIssueDirectReplayTests : IAsyncDisposable
{
    private readonly SqliteConnection? _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public ProductionMaterialIssueDirectReplayTests()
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

    private ProductionMaterialIssueDirectReplayTests(IDbContextFactory<AppDbContext> factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Direct_backdated_production_material_issue_replays_later_issue_and_repeats_rollback(string method)
    {
        await ExerciseDirectBackdatedIssueAsync(method, sqlServer: false);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Period_close_reopen_direct_ip_replay_and_rollback_reconcile_wip_and_inventory(string method)
    {
        var businessDate = new DateTime(2026, 11, 15);
        var periodFrom = new DateTime(2026, 10, 1);
        var periodTo = new DateTime(2026, 10, 31);
        var wo = await SeedMasterAndWorkOrderAsync(method, $"WO-IP-CLOSE-{method}");
        await PostMiscReceiptAsync(new DateTime(2026, 10, 1, 9, 0, 0), 10m, 10m, businessDate);
        await PostMiscReceiptAsync(new DateTime(2026, 10, 4, 9, 0, 0), 5m, 22m, businessDate);
        var binId = await GetBinAIdAsync();
        var qty = method == StockCostMethods.Fifo ? 6m : 5m;
        var laterIssue = await PostMiscIssueAsync(new DateTime(2026, 10, 5, 9, 0, 0), binId, qty, businessDate);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = AllowAll();
        var reconciliation = new IvInventoryReconciliationService(_factory, tenant, access);
        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(businessDate), reconciliation,
            NullLogger<IvPeriodCloseService>.Instance);
        var issue = CreateIssueService(businessDate, enableReplay: true);

        async Task CloseAsync()
        {
            var result = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = periodFrom, PeriodTo = periodTo });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }

        async Task ReopenAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == periodFrom);
            var result = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify Production IP replay"
            });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }

        async Task AssertSnapshotAsync(int revision, decimal inventoryQty, decimal inventoryValue, decimal wipQty)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var physical = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-10" && h.Revision == revision);
            Assert.Equal(inventoryQty, physical.Lines.Where(l => l.LedgerArea == "INVENTORY" && l.ItemCode == "RM001").Sum(l => l.BaseQty));
            Assert.Equal(wipQty, physical.Lines.Where(l => l.LedgerArea == "PRODUCTION" && l.ItemCode == "RM001").Sum(l => l.BaseQty));
            var valuation = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-10" && h.Revision == revision);
            var line = Assert.Single(valuation.Lines, l => l.ItemCode == "RM001");
            Assert.Equal(method, line.CostMethod);
            Assert.Equal(inventoryQty, line.ClosingQty);
            Assert.Equal(inventoryValue, line.ClosingValue);
        }

        var beforeQty = method == StockCostMethods.Fifo ? 9m : 10m;
        var beforeValue = method switch { StockCostMethods.MovingAverage => 140m, StockCostMethods.Standard => 120m, _ => 150m };
        var afterQty = method == StockCostMethods.Fifo ? 3m : 5m;
        var afterValue = method switch { StockCostMethods.MovingAverage => 80m, StockCostMethods.Standard => 60m, _ => 66m };
        var issueValue = method == StockCostMethods.Standard ? 60m : method == StockCostMethods.Fifo ? 60m : 50m;
        var laterCost = method == StockCostMethods.MovingAverage ? 80m : method == StockCostMethods.Standard ? 60m : 84m;
        var originalLaterCost = method == StockCostMethods.MovingAverage ? 70m : 60m;

        await CloseAsync();
        await AssertSnapshotAsync(1, beforeQty, beforeValue, 0m);
        await ReopenAsync();

        var draft = await issue.CreateAsync(BuildIssueRequest(wo, binId, qty, new DateTime(2026, 10, 3, 9, 0, 0)));
        Assert.True(draft.Succeeded, draft.Message);
        var batchNo = draft.Data!.BatchNo;
        var posted = await issue.PostAsync([batchNo]);
        Assert.True(posted.Succeeded && posted.Data!.SucceededCount == 1, posted.Data?.Batches.SingleOrDefault()?.Message ?? posted.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "RM001");
            Assert.Equal(afterQty, state.OnHandBaseQty);
            Assert.Equal(afterValue, state.InventoryValue);
            Assert.Equal(afterQty, (await db.IvBalLocs.SingleAsync(b => b.Id == binId)).StdQty);
            var movement = await db.ProductionMaterialMovements.SingleAsync(m => m.InventoryBatchNo == batchNo && m.MovementType == ProductionMaterialMovementTypes.Issue);
            Assert.Equal(qty, movement.BaseQty);
            Assert.Equal(issueValue, movement.TotalCost);
            var lot = await db.ProductionBalLots.SingleAsync(l => l.OriginalIssueMovementId == movement.Uid);
            var pool = await db.ProductionPoolValuationRows.SingleAsync(p => p.ProductionBalLotId == lot.Uid);
            Assert.Equal(qty, lot.BaseQty);
            Assert.Equal(issueValue, lot.TotalCost);
            Assert.Equal(ProductionPoolValuationService.Verified, pool.Status);
            Assert.Equal(qty, pool.TrackedBaseQty);
            Assert.Equal(issueValue, pool.TrackedValue);
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == laterIssue && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(laterCost, active.Sum(f => f.CostAmount));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "RM001").ToListAsync();
                Assert.Equal(afterQty, layers.Sum(l => l.RemainingQty));
                Assert.Equal(afterValue, layers.Sum(l => l.RemainingValue));
            }
        }

        await CloseAsync();
        await AssertSnapshotAsync(2, afterQty, afterValue, qty);
        var closedRollback = await issue.RollbackAsync(new ProductionMaterialIssueRollbackRequest
        {
            InventoryBatchNo = batchNo, PostingRequestId = Guid.NewGuid().ToString("N"), Reason = "Closed period must refuse"
        });
        Assert.False(closedRollback.Succeeded);
        await AssertSnapshotAsync(2, afterQty, afterValue, qty);

        await ReopenAsync();
        var rollback = await issue.RollbackAsync(new ProductionMaterialIssueRollbackRequest
        {
            InventoryBatchNo = batchNo, PostingRequestId = Guid.NewGuid().ToString("N"), Reason = "Reopened period correction"
        });
        Assert.True(rollback.Succeeded, rollback.Message);
        var deleted = await issue.DeleteAsync([batchNo]);
        Assert.True(deleted.Succeeded && deleted.Data!.SucceededCount == 1, deleted.Data?.Batches.SingleOrDefault()?.Message ?? deleted.Message);
        await CloseAsync();
        await AssertSnapshotAsync(1, beforeQty, beforeValue, 0m);
        await AssertSnapshotAsync(2, afterQty, afterValue, qty);
        await AssertSnapshotAsync(3, beforeQty, beforeValue, 0m);

        await using var final = await _factory.CreateDbContextAsync();
        var restored = await final.StockCostStates.SingleAsync(s => s.ItemCode == "RM001");
        Assert.Equal(beforeQty, restored.OnHandBaseQty);
        Assert.Equal(beforeValue, restored.InventoryValue);
        Assert.Equal(beforeQty, (await final.IvBalLocs.SingleAsync(b => b.Id == binId)).StdQty);
        Assert.Equal(0m, (await final.ProductionWorkOrderMaterials.SingleAsync(m => m.Uid == wo.MaterialId)).IssuedQty);
        var restoredLot = await final.ProductionBalLots.SingleAsync(l => l.WorkOrderId == wo.OrderId);
        var restoredPool = await final.ProductionPoolValuationRows.SingleAsync(p => p.ProductionBalLotId == restoredLot.Uid);
        Assert.Equal(0m, restoredLot.BaseQty);
        Assert.Equal(0m, restoredLot.TotalCost);
        Assert.Equal(0m, restoredPool.TrackedBaseQty);
        Assert.Equal(0m, restoredPool.TrackedValue);
        var finalHistory = await final.IvTrxHistories.SingleAsync(h => h.BatchNo == laterIssue && h.EntryRole == "ORIGINAL");
        var restoredIssue = (await StockReplayValuationGenerationResolver.ResolveAsync(final, "DEMO", "HQ", [finalHistory]))[finalHistory.Id];
        Assert.Equal(originalLaterCost, restoredIssue.Sum(f => f.CostAmount));
        if (method == StockCostMethods.Fifo)
        {
            var layers = await final.StockFifoLayers.Where(l => l.ItemCode == "RM001").ToListAsync();
            Assert.Equal(beforeQty, layers.Sum(l => l.RemainingQty));
            Assert.Equal(beforeValue, layers.Sum(l => l.RemainingValue));
        }
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("cross-month")]
    [InlineData("shortage")]
    [InlineData("later-count")]
    [InlineData("qa-physical-hold")]
    [InlineData("qa-logical-hold-rollback")]
    [InlineData("later-output-rollback")]
    public async Task Direct_backdated_production_material_issue_rejects_disabled_or_unsupported_tail_atomically(string mode)
    {
        var day1 = new DateTime(2026, 10, 1, 9, 0, 0);
        var day3 = new DateTime(2026, 10, 3, 9, 0, 0);
        var day4 = new DateTime(2026, 10, 4, 9, 0, 0);
        var day5 = mode == "cross-month"
            ? new DateTime(2026, 11, 2, 9, 0, 0)
            : new DateTime(2026, 10, 5, 9, 0, 0);
        var businessDate = mode == "cross-month" ? new DateTime(2026, 11, 5) : new DateTime(2026, 10, 10);

        var wo = await SeedMasterAndWorkOrderAsync(StockCostMethods.MovingAverage, "WO-IP-REFUSE");

        var mr1Qty = mode == "shortage" ? 4m : 10m;
        var mr2Qty = mode == "shortage" ? 10m : 5m;
        await PostMiscReceiptAsync(day1, mr1Qty, 10m, businessDate);
        if (mode != "later-count")
            await PostMiscReceiptAsync(day4, mr2Qty, 22m, businessDate);

        var binAId = await GetBinAIdAsync();
        if (mode == "later-count")
        {
            await PostStockCountAsync(day4.Date, binAId, countedQty: 9m, businessDate);
        }
        else
        {
            var miQty = mode == "shortage" ? 2m : 5m;
            await PostMiscIssueAsync(day5, binAId, miQty, businessDate);
        }

        if (mode == "qa-physical-hold")
            await SeedQaPhysicalHoldAsync(binAId, 8m);

        var replayEnabled = mode != "disabled";
        var qaPhysical = mode == "qa-physical-hold" ? new QaPhysicalHoldAuthorizationService() : null;
        var issueSvc = CreateIssueService(businessDate, enableReplay: replayEnabled, qaPhysical: qaPhysical);

        if (mode == "shortage")
        {
            var draftFail = await issueSvc.CreateAsync(BuildIssueRequest(wo, binAId, issueQty: 5m, day3));
            Assert.False(draftFail.Succeeded);
            Assert.Contains("Insufficient", draftFail.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            return;
        }

        var draft = await issueSvc.CreateAsync(BuildIssueRequest(wo, binAId, issueQty: 5m, day3));
        Assert.True(draft.Succeeded, draft.Message);
        var ipBatchNo = draft.Data!.BatchNo;

        if (mode is "qa-logical-hold-rollback" or "later-output-rollback")
        {
            var post = await issueSvc.PostAsync([ipBatchNo]);
            Assert.True(post.Succeeded && post.Data!.SucceededCount == 1, post.Data?.Batches.SingleOrDefault()?.Message ?? post.Message);

            if (mode == "qa-logical-hold-rollback")
            {
                await SeedQaLogicalHoldForMaterialIssueAsync(ipBatchNo, 2m);
            }
            else
            {
                await PostDailyOutputAsync(wo, ipBatchNo, day4);
            }

            var beforeRb = await CaptureSnapshotAsync(binAId, ipBatchNo);
            var rb = await issueSvc.RollbackAsync(new ProductionMaterialIssueRollbackRequest
            {
                InventoryBatchNo = ipBatchNo,
                PostingRequestId = Guid.NewGuid().ToString("N"),
                Reason = "should be blocked"
            });
            Assert.False(rb.Succeeded);
            Assert.Equal(IvMasterErrorCode.InUse, rb.ErrorCode);
            Assert.Equal(beforeRb, await CaptureSnapshotAsync(binAId, ipBatchNo));
            return;
        }

        var beforePost = await CaptureSnapshotAsync(binAId, ipBatchNo);
        var failedPost = await issueSvc.PostAsync([ipBatchNo]);
        Assert.True(failedPost.Succeeded);
        Assert.Equal(0, failedPost.Data!.SucceededCount);
        Assert.Equal(1, failedPost.Data.FailedCount);
        Assert.False(failedPost.Data.Batches.Single().Succeeded);
        Assert.Equal(beforePost, await CaptureSnapshotAsync(binAId, ipBatchNo));
    }

    [Fact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_wac_backdated_production_material_issue_replays_later_issue_atomically()
    {
        await RunSqlServerDirectIpReplayAsync(StockCostMethods.MovingAverage);
    }

    [Fact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_standard_backdated_production_material_issue_replays_later_issue_atomically()
    {
        await RunSqlServerDirectIpReplayAsync(StockCostMethods.Standard);
    }

    [Fact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_fifo_backdated_production_material_issue_replays_later_issue_atomically()
    {
        await RunSqlServerDirectIpReplayAsync(StockCostMethods.Fifo);
    }

    private static async Task RunSqlServerDirectIpReplayAsync(string method)
    {
        var connectionString = Environment.GetEnvironmentVariable("ERPWEB_MULTI_WAC_SQL_TEST_CONNECTION");
        if (string.IsNullOrWhiteSpace(connectionString))
            return;
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString).Options;
        IDbContextFactory<AppDbContext> factory = new TestDbContextFactory(options);
        await using (var init = await factory.CreateDbContextAsync())
            await init.Database.EnsureCreatedAsync();
        await using var fixture = new ProductionMaterialIssueDirectReplayTests(factory);
        await fixture.ExerciseDirectBackdatedIssueAsync(method, sqlServer: true);
    }

    private async Task ExerciseDirectBackdatedIssueAsync(string method, bool sqlServer)
    {
        var day1 = new DateTime(2026, 10, 1, 9, 0, 0);
        var day3 = new DateTime(2026, 10, 3, 9, 0, 0);
        var day4 = new DateTime(2026, 10, 4, 9, 0, 0);
        var day5 = new DateTime(2026, 10, 5, 9, 0, 0);
        var businessDate = new DateTime(2026, 10, 10);

        var wo = await SeedMasterAndWorkOrderAsync(method, $"WO-IP-{method}");
        var issueQty = method == StockCostMethods.Fifo ? 6m : 5m;
        var laterMiQty = method == StockCostMethods.Fifo ? 6m : 5m;

        // Day 1: MR +10 @ $10; Day 4: MR +5 @ $22; Day 5: MI -5 (WAC/Std) or -6 (FIFO)
        await PostMiscReceiptAsync(day1, 10m, 10m, businessDate);
        await PostMiscReceiptAsync(day4, 5m, 22m, businessDate);
        var binAId = await GetBinAIdAsync();
        var laterMiBatchNo = await PostMiscIssueAsync(day5, binAId, laterMiQty, businessDate);

        // Expected pre-IP / post-rollback values
        var expectedPreIpQty = method == StockCostMethods.Fifo ? 9m : 10m;
        var expectedPreIpValue = method switch
        {
            StockCostMethods.MovingAverage => 140m,
            StockCostMethods.Standard => 120m,
            _ => 150m
        };
        var expectedPreMiCost = method switch
        {
            StockCostMethods.MovingAverage => 70m,
            StockCostMethods.Standard => 60m,
            _ => 60m
        };

        // Expected post-IP values
        var expectedPostIpQty = method == StockCostMethods.Fifo ? 3m : 5m;
        var expectedPostIpValue = method switch
        {
            StockCostMethods.MovingAverage => 80m,
            StockCostMethods.Standard => 60m,
            _ => 66m
        };
        var expectedIpCost = method switch
        {
            StockCostMethods.MovingAverage => 50m,
            StockCostMethods.Standard => 60m,
            _ => 60m
        };
        var expectedPostMiCost = method switch
        {
            StockCostMethods.MovingAverage => 80m,
            StockCostMethods.Standard => 60m,
            _ => 84m
        };

        // Create backdated Day 3 IP draft
        var issueSvc = CreateIssueService(businessDate, enableReplay: true);
        var saved = await issueSvc.CreateAsync(BuildIssueRequest(wo, binAId, issueQty, day3));
        Assert.True(saved.Succeeded, saved.Message);
        var ipBatchNo = saved.Data!.BatchNo;

        for (var cycle = 1; cycle <= 2; cycle++)
        {
            if (sqlServer && cycle == 1)
            {
                await AssertSqlServerSealFailureAtomicAsync(binAId, ipBatchNo, async () =>
                {
                    var svc = CreateIssueService(businessDate, enableReplay: true);
                    var r = await svc.PostAsync([ipBatchNo]);
                    return r.Succeeded && r.Data!.SucceededCount == 1;
                });

                var concurrentPosts = await Task.WhenAll(
                    CreateIssueService(businessDate, enableReplay: true).PostAsync([ipBatchNo]),
                    CreateIssueService(businessDate, enableReplay: true).PostAsync([ipBatchNo]));
                Assert.Equal(1, concurrentPosts.Count(r => r.Succeeded && r.Data!.SucceededCount == 1));
                Assert.Equal(1, concurrentPosts.Count(r => !r.Succeeded || r.Data!.FailedCount == 1));
            }
            else
            {
                var posted = await CreateIssueService(businessDate, enableReplay: true).PostAsync([ipBatchNo]);
                Assert.True(posted.Succeeded && posted.Data!.SucceededCount == 1,
                    posted.Data?.Batches.SingleOrDefault()?.Message ?? posted.Message);
            }

            await AssertPostedStateAsync(
                method, wo, binAId, ipBatchNo, laterMiBatchNo,
                issueQty, expectedIpCost, expectedPostIpQty, expectedPostIpValue, expectedPostMiCost);

            if (sqlServer && cycle == 1)
            {
                await AssertSqlServerSealFailureAtomicAsync(binAId, ipBatchNo, async () =>
                {
                    var svc = CreateIssueService(businessDate, enableReplay: true);
                    var r = await svc.RollbackAsync(new ProductionMaterialIssueRollbackRequest
                    {
                        InventoryBatchNo = ipBatchNo,
                        PostingRequestId = Guid.NewGuid().ToString("N"),
                        Reason = "seal failure check"
                    });
                    return r.Succeeded;
                });

                var concurrentRollbacks = await Task.WhenAll(
                    CreateIssueService(businessDate, enableReplay: true).RollbackAsync(new ProductionMaterialIssueRollbackRequest
                    {
                        InventoryBatchNo = ipBatchNo,
                        PostingRequestId = Guid.NewGuid().ToString("N"),
                        Reason = "race rollback 1"
                    }),
                    CreateIssueService(businessDate, enableReplay: true).RollbackAsync(new ProductionMaterialIssueRollbackRequest
                    {
                        InventoryBatchNo = ipBatchNo,
                        PostingRequestId = Guid.NewGuid().ToString("N"),
                        Reason = "race rollback 2"
                    }));
                Assert.Equal(1, concurrentRollbacks.Count(r => r.Succeeded));
                Assert.Equal(1, concurrentRollbacks.Count(r => !r.Succeeded));
            }
            else
            {
                var rolledBack = await CreateIssueService(businessDate, enableReplay: true).RollbackAsync(
                    new ProductionMaterialIssueRollbackRequest
                    {
                        InventoryBatchNo = ipBatchNo,
                        PostingRequestId = Guid.NewGuid().ToString("N"),
                        Reason = $"cycle {cycle} rollback"
                    });
                Assert.True(rolledBack.Succeeded, rolledBack.Message);
            }

            await AssertRolledBackStateAsync(
                method, wo, binAId, ipBatchNo, laterMiBatchNo, cycle,
                expectedPreIpQty, expectedPreIpValue, expectedPreMiCost);
        }
    }

    private async Task AssertPostedStateAsync(
        string method,
        WorkOrderGraph wo,
        int binAId,
        int ipBatchNo,
        int laterMiBatchNo,
        decimal issueQty,
        decimal expectedIpCost,
        decimal expectedEndQty,
        decimal expectedEndValue,
        decimal expectedMiCost)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "RM001");
        Assert.Equal(expectedEndQty, state.OnHandBaseQty);
        Assert.Equal(expectedEndValue, state.InventoryValue);
        Assert.Equal(expectedEndQty, (await db.IvBalLocs.SingleAsync(b => b.Id == binAId)).StdQty);

        var ipBatch = await db.IvTrxBatches.SingleAsync(b => b.BatchNo == ipBatchNo);
        Assert.Equal(IvBatchStatuses.Posted, ipBatch.BatchStatus);

        var material = await db.ProductionWorkOrderMaterials.SingleAsync(m => m.Uid == wo.MaterialId);
        Assert.Equal(issueQty, material.IssuedQty);

        var order = await db.ProductionWorkOrders.SingleAsync(o => o.Uid == wo.OrderId);
        Assert.Equal(ProductionWorkOrderStatuses.InProgress, order.Status);

        var latestMovement = await db.ProductionMaterialMovements
            .Where(m => m.InventoryBatchNo == ipBatchNo && m.MovementType == ProductionMaterialMovementTypes.Issue)
            .OrderByDescending(m => m.Uid)
            .FirstAsync();
        Assert.Equal(issueQty, latestMovement.BaseQty);
        Assert.Equal(expectedIpCost, latestMovement.TotalCost);
        Assert.Equal(StockLedgerPrecision.Money(expectedIpCost / issueQty), latestMovement.UnitCost);
        Assert.NotNull(latestMovement.StockPostingId);
        Assert.NotNull(latestMovement.InventoryHistoryId);

        var ipFacts = await db.StockValuationFacts.AsNoTracking()
            .Where(f => f.StockPostingId == latestMovement.StockPostingId
                && f.InventoryHistoryId == latestMovement.InventoryHistoryId
                && f.Direction < 0
                && f.MovementCode == "PRODUCTION_MATERIAL_OUT"
                && f.ValuationStatus == StockValuationStatuses.Valued)
            .ToListAsync();
        Assert.NotEmpty(ipFacts);
        Assert.Equal(issueQty, ipFacts.Sum(f => f.BaseQty));
        Assert.Equal(expectedIpCost, ipFacts.Sum(f => f.CostAmount));
        Assert.All(ipFacts, f =>
        {
            Assert.Equal(method, f.CostMethod);
            Assert.Equal(latestMovement.PostingLinkId, f.ProductionPostingLinkId);
            Assert.Equal(latestMovement.Uid, f.ProductionMovementId);
            Assert.Equal(wo.OrderId, f.WorkOrderId);
            Assert.Equal(wo.OperationId, f.WorkOrderOperationId);
        });

        var lot = await db.ProductionBalLots.SingleAsync(l => l.OriginalIssueMovementId == latestMovement.Uid);
        Assert.Equal(issueQty, lot.BaseQty);
        Assert.Equal(expectedIpCost, lot.TotalCost);
        var pool = await db.ProductionPoolValuationRows.SingleAsync(p => p.ProductionBalLotId == lot.Uid);
        Assert.Equal(ProductionPoolValuationService.Verified, pool.Status);
        Assert.Equal(issueQty, pool.TrackedBaseQty);
        Assert.Equal(expectedIpCost, pool.TrackedValue);
        var evidence = await db.ProductionValuationEvidenceRows.SingleAsync(e => e.MovementId == latestMovement.ProductionBalLotMovementId);
        Assert.Equal(ProductionPoolValuationService.Verified, evidence.Status);
        Assert.Equal($"STOCK_VALUATION:{method}", evidence.Basis);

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
            Assert.Equal(2, layers.Length);
            Assert.Equal(0m, layers[0].RemainingQty);
            Assert.Equal(StockFifoLayerStatuses.Closed, layers[0].Status);
            Assert.Equal(3m, layers[1].RemainingQty);
            Assert.Equal(66m, layers[1].RemainingValue);
            Assert.Equal(StockFifoLayerStatuses.Open, layers[1].Status);
            Assert.Equal(2, activeMiFacts.Count);
        }

        var snapshotDiff = await StockValuationSnapshotBuilder.AppendAsync(
            db, "DEMO", "HQ", new DateTime(2026, 10, 1), new DateTime(2026, 10, 31), "tester", CancellationToken.None);
        Assert.Null(snapshotDiff);
    }

    private async Task AssertRolledBackStateAsync(
        string method,
        WorkOrderGraph wo,
        int binAId,
        int ipBatchNo,
        int laterMiBatchNo,
        int cycle,
        decimal expectedEndQty,
        decimal expectedEndValue,
        decimal expectedMiCost)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "RM001");
        Assert.Equal(expectedEndQty, state.OnHandBaseQty);
        Assert.Equal(expectedEndValue, state.InventoryValue);
        Assert.Equal(expectedEndQty, (await db.IvBalLocs.SingleAsync(b => b.Id == binAId)).StdQty);

        var ipBatch = await db.IvTrxBatches.SingleAsync(b => b.BatchNo == ipBatchNo);
        Assert.Equal(IvBatchStatuses.New, ipBatch.BatchStatus);
        var ipDetail = await db.IvTrxBatchDetails.SingleAsync(d => d.BatchId == ipBatch.Id);
        Assert.Equal(cycle + 1, ipDetail.DocumentRevision);

        var material = await db.ProductionWorkOrderMaterials.SingleAsync(m => m.Uid == wo.MaterialId);
        Assert.Equal(0m, material.IssuedQty);

        var lots = await db.ProductionBalLots
            .Where(l => l.WorkOrderId == wo.OrderId && l.WorkOrderMaterialId == wo.MaterialId)
            .ToListAsync();
        Assert.Equal(cycle, lots.Count);
        Assert.All(lots, l =>
        {
            Assert.Equal(0m, l.BaseQty);
            Assert.Equal(0m, l.TotalCost);
        });
        foreach (var lot in lots)
        {
            var pool = await db.ProductionPoolValuationRows.SingleAsync(p => p.ProductionBalLotId == lot.Uid);
            Assert.Equal(0m, pool.TrackedBaseQty);
            Assert.Equal(0m, pool.TrackedValue);
        }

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
            Assert.Equal(2, layers.Length);
            Assert.Equal(4m, layers[0].RemainingQty);
            Assert.Equal(40m, layers[0].RemainingValue);
            Assert.Equal(StockFifoLayerStatuses.Open, layers[0].Status);
            Assert.Equal(5m, layers[1].RemainingQty);
            Assert.Equal(110m, layers[1].RemainingValue);
            Assert.Equal(StockFifoLayerStatuses.Open, layers[1].Status);
            Assert.Single(activeMiFacts);
        }

        var snapshotDiff = await StockValuationSnapshotBuilder.AppendAsync(
            db, "DEMO", "HQ", new DateTime(2026, 10, 1), new DateTime(2026, 10, 31), "tester", CancellationToken.None);
        Assert.Null(snapshotDiff);
    }

    private async Task AssertSqlServerSealFailureAtomicAsync(int binAId, int ipBatchNo, Func<Task<bool>> action)
    {
        var before = await CaptureSnapshotAsync(binAId, ipBatchNo);
        const string constraint = "TestRejectProductionIpSeal";
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync(
                $"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'IP' OR [SealedAtUtc] IS NULL)");
        try
        {
            var succeeded = false;
            var error = await Record.ExceptionAsync(async () => succeeded = await action());
            Assert.True(error is not null || !succeeded, "An injected seal failure must abort the IP replay.");
        }
        finally
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] DROP CONSTRAINT [{constraint}]");
        }

        Assert.Equal(before, await CaptureSnapshotAsync(binAId, ipBatchNo));
        await using var check = await _factory.CreateDbContextAsync();
        await check.Database.OpenConnectionAsync();
        await using var command = check.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
        Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
    }

    private async Task<DbSnapshot> CaptureSnapshotAsync(int binAId, int ipBatchNo)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var state = await db.StockCostStates.AsNoTracking().SingleAsync(s => s.ItemCode == "RM001");
        var bal = await db.IvBalLocs.AsNoTracking().SingleAsync(b => b.Id == binAId);
        var batch = await db.IvTrxBatches.AsNoTracking().SingleAsync(b => b.BatchNo == ipBatchNo);
        return new DbSnapshot(
            await db.StockPostings.CountAsync(),
            await db.StockValuationFacts.CountAsync(),
            await db.IvTrxHistories.CountAsync(),
            await db.ProductionMaterialMovements.CountAsync(),
            await db.ProductionBalLots.CountAsync(),
            await db.ProductionBalLotMovements.CountAsync(),
            await db.ProductionPostingLinks.CountAsync(),
            state.OnHandBaseQty,
            state.InventoryValue,
            bal.StdQty,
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

    private async Task PostDailyOutputAsync(WorkOrderGraph wo, int ipBatchNo, DateTime outputDate)
    {
        var outputSvc = ProductionLedgerTestFixture.CreateProductionOutputService(_factory, businessDate: outputDate);
        var draft = await outputSvc.CreateAsync(new ProductionOutputCreateRequest
        {
            WorkOrderOperationId = wo.OperationId,
            CreateRequestId = Guid.NewGuid().ToString("N"),
            ProductionDate = outputDate,
            GoodQty = 2m,
            OutputLotNo = "WIP-LOT-1"
        });
        Assert.True(draft.Succeeded, draft.Message);
        var posted = await outputSvc.PostAsync(draft.Data!.Uid);
        Assert.True(posted.Succeeded, posted.Message);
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
            CaseNo = "QA-IP-PHYS-HOLD",
            CaseDate = new DateTime(2026, 10, 3),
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

    private async Task SeedQaLogicalHoldForMaterialIssueAsync(int ipBatchNo, decimal quantity)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var movement = await db.ProductionMaterialMovements.AsNoTracking()
            .SingleAsync(m => m.InventoryBatchNo == ipBatchNo && m.MovementType == ProductionMaterialMovementTypes.Issue);
        var lot = await db.ProductionBalLots.AsNoTracking()
            .SingleAsync(l => l.OriginalIssueMovementId == movement.Uid);
        db.QaPolicies.Add(new QaPolicy
        {
            CompanyCode = "DEMO",
            Version = 1,
            Enabled = true,
            IsPublished = true,
            LogicalHoldEnabled = true,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester"
        });
        var line = new QaCaseLine { LineNo = 1, ItemCode = lot.ItemCode, Uom = lot.BaseUom, Qty = quantity };
        var qaCase = new QaCase
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            CaseNo = "QA-IP-LOGICAL-HOLD",
            CaseDate = new DateTime(2026, 10, 3),
            Status = QaCaseStatuses.Approved,
            SourceType = QaSourceTypes.FgStagingLot,
            ProductionBalLotId = lot.Uid,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester",
            Lines = [line]
        };
        db.QaCases.Add(qaCase);
        await db.SaveChangesAsync();
        db.QaLogicalHolds.Add(new QaLogicalHold
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            CaseId = qaCase.Uid,
            CaseLineId = line.Uid,
            ProductionBalLotId = lot.Uid,
            ReservedBaseQty = quantity,
            Status = QaLogicalHoldStatuses.Active,
            Cause = QaLogicalHoldCauses.KeepHold,
            CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private static ProductionMaterialIssueSaveRequest BuildIssueRequest(
        WorkOrderGraph wo, int fromBalLocId, decimal issueQty, DateTime trxDate) => new()
    {
        WorkOrderNo = wo.WorkOrderNo,
        WorkOrderOperationId = wo.OperationId,
        SnapshotRevision = wo.SnapshotRevision,
        SnapshotHash = wo.SnapshotHash,
        ProductionQtyThisIssue = issueQty,
        TrxDateTime = trxDate,
        RefNo = "AUTO",
        Remark = "Backdated IP replay test",
        Lines =
        [
            new ProductionMaterialIssueLineRequest
            {
                WorkOrderMaterialId = wo.MaterialId,
                IssueQty = issueQty,
                Allocations =
                [
                    new ProductionMaterialIssueAllocationRequest
                    {
                        FromBalLocId = fromBalLocId,
                        BaseQty = issueQty
                    }
                ]
            }
        ]
    };

    private ProductionMaterialIssueService CreateIssueService(
        DateTime businessDate,
        bool enableReplay,
        IQaPhysicalHoldAuthorization? qaPhysical = null)
    {
        var access = AllowAll();
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var clock = new FixedCurrentDateService(businessDate);
        var allocation = new ProductionMaterialAllocationService(_factory, tenant, access, clock);
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: enableReplay, qaPhysical: qaPhysical);
        return new ProductionMaterialIssueService(
            _factory, tenant, access, clock, allocation,
            new RunningNumberService(), new IvStockPostingRepository(), posting);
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
        int ProductionLots, int ProductionLotMovements, int PostingLinks,
        decimal OnHandQty, decimal InventoryValue, decimal BinAQty, string BatchStatus);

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
