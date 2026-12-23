using System.Data.Common;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Tests.Infrastructure.Helpers;
using ErpWeb.Tests.Inventory.Transaction;
using ErpWeb.Tests.Production.Transaction;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;

namespace ErpWeb.Tests.Quality;

[Trait(TestCategories.Name, TestCategories.Quality)]
public class QaPhase4HoldCertificationTests
{
    private static readonly DateTime FixedToday = new(2026, 4, 15);
    private static readonly DateTime FgBusinessDate = new(2026, 10, 4, 10, 0, 0);

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Fifo)]
    [InlineData(StockCostMethods.Standard)]
    public async Task Phase4_logical_wip_hold_blocks_fg_overdraw_and_preserves_paired_costing_and_wip_parity(
        string costMethod)
    {
        var baseline = await RunLogicalHoldFgScenarioAsync(costMethod, enableQaHold: false);
        var withQa = await RunLogicalHoldFgScenarioAsync(costMethod, enableQaHold: true);

        Assert.Equal(baseline.StagingPoolQty, withQa.StagingPoolQty);
        Assert.Equal(baseline.StagingPoolValue, withQa.StagingPoolValue);
        Assert.Equal(baseline.Balances, withQa.Balances);
        Assert.Equal(baseline.CostStates, withQa.CostStates);
        Assert.Equal(baseline.ValuationFacts, withQa.ValuationFacts);
        Assert.Equal(baseline.FifoLayers, withQa.FifoLayers);
        Assert.Null(baseline.SnapshotDiff);
        Assert.Null(withQa.SnapshotDiff);
        Assert.Equal(0, baseline.ReleasedHoldCount);
        Assert.Equal(1, withQa.ReleasedHoldCount);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Fifo)]
    [InlineData(StockCostMethods.Standard)]
    public async Task Phase4_physical_warehouse_hold_blocks_mi_tr_adj_mr_rollback_and_preserves_paired_costing_parity(
        string costMethod)
    {
        var baseline = await RunPhysicalHoldInventoryScenarioAsync(costMethod, enableQaHold: false);
        var withQa = await RunPhysicalHoldInventoryScenarioAsync(costMethod, enableQaHold: true);

        Assert.Equal(baseline.Balances, withQa.Balances);
        Assert.Equal(baseline.CostStates, withQa.CostStates);
        Assert.Equal(baseline.ValuationFacts, withQa.ValuationFacts);
        Assert.Equal(baseline.FifoLayers, withQa.FifoLayers);
        Assert.Null(baseline.SnapshotDiff);
        Assert.Null(withQa.SnapshotDiff);
        Assert.Equal(0, baseline.ReleasedHoldCount);
        Assert.Equal(1, withQa.ReleasedHoldCount);
    }

    [Fact]
    public async Task Phase4_physical_restore_stock_out_is_cycle_scoped_and_supports_legacy_zero_revision()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        IDbContextFactory<AppDbContext> factory = CreateSqliteFactory(conn);
        await using (var init = await factory.CreateDbContextAsync())
        {
            await init.Database.EnsureCreatedAsync();
            await init.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            var c = new QaCase
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CaseNo = "QCRESTORE1",
                CaseDate = FixedToday,
                Status = QaCaseStatuses.Approved,
                SourceType = QaSourceTypes.InventoryStock,
                EligibilityNote = QaEligibilityNotes.PhysicalReserved,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST"
            };
            var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 10m };
            c.Lines.Add(line);
            init.QaCases.Add(c);
            await init.SaveChangesAsync();

            var hold = new QaPhysicalHold
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CaseId = c.Uid,
                CaseLineId = line.Uid,
                BalLocId = 101,
                ItemCode = "A100",
                WarehouseCode = "MAIN",
                LocationCode = "BIN1",
                LotNo = "LOT-1",
                ItemStatus = IvItemStatuses.Active,
                ReservedBaseQty = 10m,
                Status = QaLogicalHoldStatuses.Active,
                Cause = QaLogicalHoldCauses.KeepHold,
                CreatedAtUtc = DateTime.UtcNow
            };
            init.QaPhysicalHolds.Add(hold);
            await init.SaveChangesAsync();

            init.QaPhysicalAllocations.AddRange(
                new QaPhysicalAllocation
                {
                    HoldId = hold.Uid,
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    Qty = 2m,
                    Status = QaReceiptAllocationStatuses.Posted,
                    TrxType = IvTrxTypes.MiscellaneousIssue,
                    BatchNo = 500,
                    BatchDetailId = 1,
                    DocumentRevision = 0, // legacy untagged
                    PostedAtUtc = DateTime.UtcNow
                },
                new QaPhysicalAllocation
                {
                    HoldId = hold.Uid,
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    Qty = 3m,
                    Status = QaReceiptAllocationStatuses.Posted,
                    TrxType = IvTrxTypes.MiscellaneousIssue,
                    BatchNo = 500,
                    BatchDetailId = 2,
                    DocumentRevision = 1,
                    PostedAtUtc = DateTime.UtcNow
                },
                new QaPhysicalAllocation
                {
                    HoldId = hold.Uid,
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    Qty = 4m,
                    Status = QaReceiptAllocationStatuses.Posted,
                    TrxType = IvTrxTypes.MiscellaneousIssue,
                    BatchNo = 500,
                    BatchDetailId = 3,
                    DocumentRevision = 2,
                    PostedAtUtc = DateTime.UtcNow
                });
            await init.SaveChangesAsync();
        }

        await using (var db = await factory.CreateDbContextAsync())
        {
            var err = await new QaPhysicalHoldAuthorizationService().RestoreStockOutAsync(
                db, "DEMO", "HQ", batchNo: 500, documentRevision: 1);
            Assert.Null(err);
            await db.SaveChangesAsync();

            var rows = await db.QaPhysicalAllocations.OrderBy(x => x.DocumentRevision).ToListAsync();
            Assert.Equal(QaReceiptAllocationStatuses.Reversed, rows[0].Status); // rev 0 legacy reversed
            Assert.Equal(QaReceiptAllocationStatuses.Reversed, rows[1].Status); // rev 1 reversed
            Assert.Equal(QaReceiptAllocationStatuses.Posted, rows[2].Status);   // rev 2 untouched
        }
    }

    private static async Task<LogicalHoldOutcome> RunLogicalHoldFgScenarioAsync(string costMethod, bool enableQaHold)
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var factory = CreateSqliteFactory(conn);
        var fixture = await FinishedGoodReceiptSqlServerTests.CreateFixtureAsync(
            factory,
            valueInventory: true,
            qaHold: new QaLogicalHoldAuthorizationService(),
            qaPhysical: new QaPhysicalHoldAuthorizationService());

        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            var policy = await db.StockCostPolicyRevisions.SingleAsync(x => x.CompanyCode == fixture.Company);
            policy.CostMethod = costMethod;
            if (costMethod == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardCostAsync(
                    db, "FG", 11m, fixture.Company, "HQ", FgBusinessDate.AddDays(-2));
            }

            if (enableQaHold)
            {
                db.QaPolicies.Add(new QaPolicy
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
            }

            await db.SaveChangesAsync();
        }

        QaCaseDto? holdCase = null;
        if (enableQaHold)
        {
            var approved = await ApproveLogicalHoldAsync(factory, fixture.Company, fixture.PoolId, inspected: 10m, holdQty: 4m);
            Assert.True(approved.Succeeded, approved.ErrorMessage);
            holdCase = approved.Case!;
            Assert.Equal(4m, holdCase.HeldQty);

            // Attempt FG receipt of 7 (exceeds 6 unheld) -> blocked atomically with zero mutation.
            var blockedDraft = await fixture.Service.SaveAsync(fixture.Draft(7m));
            Assert.True(blockedDraft.Succeeded, blockedDraft.Message);
            await StampFgRowVersionAsync(factory, blockedDraft.Data!.Id);
            var blockedLoaded = await fixture.Service.GetAsync(blockedDraft.Data.Id);
            var blockedPost = await fixture.Service.PostAsync(new(blockedLoaded.Data!.Id, blockedLoaded.Data.RowVersion, Guid.NewGuid()));
            Assert.False(blockedPost.Succeeded);
            Assert.Contains("reservation", blockedPost.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            await using var afterBlock = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync();
            var poolAfterBlock = await afterBlock.ProductionBalLots.SingleAsync(x => x.Uid == fixture.PoolId);
            Assert.Equal((10m, 120m), (poolAfterBlock.BaseQty, poolAfterBlock.TotalCost));
            Assert.Equal(0, await afterBlock.IvBalLocs.CountAsync(x => x.CompanyCode == fixture.Company));
        }

        // First FG receipt of 6 (unheld quantity) succeeds in both runs.
        var fg1 = await fixture.Service.SaveAsync(fixture.Draft(6m));
        Assert.True(fg1.Succeeded, fg1.Message);
        await StampFgRowVersionAsync(factory, fg1.Data!.Id);
        var fg1Loaded = await fixture.Service.GetAsync(fg1.Data.Id);
        var fg1Post = await fixture.Service.PostAsync(new(fg1Loaded.Data!.Id, fg1Loaded.Data.RowVersion, Guid.NewGuid()));
        Assert.True(fg1Post.Succeeded, fg1Post.Message);

        if (enableQaHold)
        {
            // Remaining 4 is held -> FG receipt of 1 is blocked until release.
            var fgOver = await fixture.Service.SaveAsync(fixture.Draft(1m));
            Assert.True(fgOver.Succeeded, fgOver.Message);
            await StampFgRowVersionAsync(factory, fgOver.Data!.Id);
            var fgOverLoaded = await fixture.Service.GetAsync(fgOver.Data.Id);
            var fgOverPost = await fixture.Service.PostAsync(new(fgOverLoaded.Data!.Id, fgOverLoaded.Data.RowVersion, Guid.NewGuid()));
            Assert.False(fgOverPost.Succeeded);
            Assert.Contains("reservation", fgOverPost.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // Release logical hold -> no stock/WIP/cost mutation; remaining 4 becomes available.
            var released = await CreateCaseService(factory, fixture.Company, "approver").ReleaseHoldAsync(new QaReviewCommand
            {
                CaseNo = holdCase!.CaseNo,
                RowVersion = holdCase.RowVersion
            });
            Assert.True(released.Succeeded, released.ErrorMessage);
            Assert.Equal(0m, released.Case!.HeldQty);
        }

        // Second FG receipt of 4 succeeds in both runs.
        var fg2 = await fixture.Service.SaveAsync(fixture.Draft(4m));
        Assert.True(fg2.Succeeded, fg2.Message);
        await StampFgRowVersionAsync(factory, fg2.Data!.Id);
        var fg2Loaded = await fixture.Service.GetAsync(fg2.Data.Id);
        var fg2Post = await fixture.Service.PostAsync(new(fg2Loaded.Data!.Id, fg2Loaded.Data.RowVersion, Guid.NewGuid()));
        Assert.True(fg2Post.Succeeded, fg2Post.Message);

        await using var verify = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync();
        var pool = await verify.ProductionBalLots.SingleAsync(x => x.Uid == fixture.PoolId);
        var balances = await verify.IvBalLocs.AsNoTracking()
            .Where(x => x.CompanyCode == fixture.Company)
            .OrderBy(x => x.ICode).ThenBy(x => x.WhCode).ThenBy(x => x.LocCode).ThenBy(x => x.LotNo)
            .Select(x => $"{x.ICode}|{x.WhCode}|{x.LocCode}|{x.LotNo}|{x.IStatus}|{x.StdQty:0.####}|{x.Cost:0.####}")
            .ToArrayAsync();
        var costStates = await verify.StockCostStates.AsNoTracking()
            .Where(x => x.CompanyCode == fixture.Company)
            .OrderBy(x => x.ItemCode)
            .Select(x => $"{x.ItemCode}:{x.OnHandBaseQty:0.####}:{x.InventoryValue:0.######}:{x.AverageUnitCost:0.######}")
            .ToArrayAsync();
        var facts = await verify.StockValuationFacts.AsNoTracking()
            .Where(x => x.CompanyCode == fixture.Company)
            .OrderBy(x => x.ItemCode).ThenBy(x => x.Direction).ThenBy(x => x.BaseQty).ThenBy(x => x.CostAmount)
            .Select(x => $"{x.ItemCode}:{x.Direction}:{x.BaseQty:0.####}:{x.CostAmount:0.######}:{x.ReversesValuationFactId != null}")
            .ToArrayAsync();
        var layers = await verify.StockFifoLayers.AsNoTracking()
            .Where(x => x.CompanyCode == fixture.Company)
            .OrderBy(x => x.Id)
            .Select(x => $"{x.ItemCode}:{x.OriginalQty:0.####}:{x.RemainingQty:0.####}:{x.RemainingValue:0.######}:{x.Status}")
            .ToArrayAsync();
        var releasedCount = await verify.QaLogicalHolds.CountAsync(
            x => x.CompanyCode == fixture.Company && x.Status == QaLogicalHoldStatuses.Released);
        var snapshotDiff = await StockValuationSnapshotBuilder.AppendAsync(
            verify,
            fixture.Company,
            "HQ",
            new DateTime(2026, 10, 1),
            new DateTime(2026, 10, 31),
            "TEST",
            CancellationToken.None);

        return new LogicalHoldOutcome(pool.BaseQty, pool.TotalCost, balances, costStates, facts, layers, snapshotDiff, releasedCount);
    }

    private static async Task<PhysicalHoldOutcome> RunPhysicalHoldInventoryScenarioAsync(string costMethod, bool enableQaHold)
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        IDbContextFactory<AppDbContext> factory = InventoryLedgerTestFixture.CreateSqliteFactory(conn);

        await using (var init = await factory.CreateDbContextAsync())
        {
            await init.Database.EnsureCreatedAsync();
            await InventoryLedgerTestFixture.SeedCompanyAsync(init, "DEMO");
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(init, "DEMO", "HQ");
            await SeedCostPolicyAsync(init, costMethod);
            init.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true });
            init.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
            init.IvStatuses.AddRange(
                new IvStatus { CompanyCode = "DEMO", IStatus = IvItemStatuses.Active, IsActive = true },
                new IvStatus { CompanyCode = "DEMO", IStatus = IvItemStatuses.QcHold, IsActive = true });
            init.IvWarehouses.AddRange(
                new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", IsActive = true, RowVersion = [1] },
                new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "WH2", IsActive = true, RowVersion = [1] });
            init.IvLocations.AddRange(
                new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true, RowVersion = [1] },
                new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "WH2", LocCode = "BIN2", IsActive = true, RowVersion = [1] });
            init.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "A100",
                IDesc = "Held Stock Item",
                IClassCode = "RAW",
                StdUom = "EA",
                PurUom = "EA",
                PurStdPackSize = 1m,
                StockControl = true,
                LotControl = true,
                IsActive = true
            });
            if (enableQaHold)
            {
                init.QaPolicies.Add(new QaPolicy
                {
                    CompanyCode = "DEMO",
                    Version = 1,
                    Enabled = true,
                    PhysicalHoldEnabled = true,
                    InspectorApproverSeparation = true,
                    IsPublished = true,
                    CreatedDate = DateTime.UtcNow,
                    CreatedBy = "TEST"
                });
            }

            await init.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(init, "A100", 0m, 0m, costMethod);
        }

        var qaPhysical = new QaPhysicalHoldAuthorizationService();
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(factory, FixedToday, qaPhysical: qaPhysical);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(factory, FixedToday, qaPhysical: qaPhysical);
        var tr = InventoryLedgerTestFixture.CreateStockTransfer(factory, FixedToday, qaPhysical: qaPhysical);
        var adj = InventoryLedgerTestFixture.CreateStockAdjustment(factory, FixedToday, qaPhysical: qaPhysical);

        // 1. Receive 10 EA at $10/EA into MAIN / BIN1 / LOT-1 (ACTIVE).
        var mrSaved = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday,
            RefNo = "MR-HOLD-1",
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
                    CostOverrideReason = "QA hold test",
                    ExpiryDate = FixedToday.AddMonths(6),
                    Reason = "QA_TEST"
                }
            ]
        });
        Assert.True(mrSaved.Succeeded, mrSaved.ErrorMessage);
        var mrPosted = await mr.PostAsync([mrSaved.BatchNo]);
        Assert.True(mrPosted.Succeeded, mrPosted.ErrorMessage);

        int pileId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            pileId = (await db.IvBalLocs.SingleAsync(x => x.ICode == "A100" && x.LocCode == "BIN1")).Id;
        }

        QaCaseDto? holdCase = null;
        if (enableQaHold)
        {
            var approved = await ApprovePhysicalHoldAsync(factory, "DEMO", pileId, inspected: 10m, holdQty: 4m);
            Assert.True(approved.Succeeded, approved.ErrorMessage);
            holdCase = approved.Case!;
            Assert.Equal(4m, holdCase.PhysicalHeldQty);

            // MR rollback must be refused while 4 EA is held.
            var mrRollback = await mr.RollbackAsync([mrSaved.BatchNo]);
            Assert.False(mrRollback.Succeeded);
            Assert.Contains("reservation", mrRollback.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // TR transfer of reserved pile must be refused ("not a quality release").
            var trBlocked = await tr.SaveNewAsync(new IvStockTransferSaveRequest
            {
                TrxDate = FixedToday,
                RefNo = "TR-BLOCKED",
                Lines =
                [
                    new IvStockTransferLineRequest
                    {
                        FromBalLocId = pileId,
                        ICode = "A100",
                        FrWarehouse = "MAIN",
                        FrLocation = "BIN1",
                        FrLotNo = "LOT-1",
                        ToWarehouse = "WH2",
                        ToLocation = "BIN2",
                        ToLotNo = "LOT-1-TR",
                        Quantity = 2m,
                        Uom = "EA",
                        IClassCode = "RAW",
                        IStatus = IvItemStatuses.Active
                    }
                ]
            });
            Assert.True(trBlocked.Succeeded, trBlocked.ErrorMessage);
            var trBlockedPost = await tr.PostAsync([trBlocked.BatchNo]);
            Assert.False(trBlockedPost.Succeeded);
            Assert.Contains("not a quality release", trBlockedPost.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // Negative ADJ of -7 (leaves 3 < 4 held) must be refused.
            var adjBlocked = await adj.SaveNewAsync(new IvStockAdjustmentSaveRequest
            {
                TrxDate = FixedToday,
                RefNo = "ADJ-BLOCKED",
                Lines =
                [
                    new IvStockAdjustmentLineRequest
                    {
                        BalLocId = pileId,
                        ICode = "A100",
                        Warehouse = "MAIN",
                        Location = "BIN1",
                        LotNo = "LOT-1",
                        AdjustQty = -7m,
                        Uom = "EA",
                        IClassCode = "RAW",
                        IStatus = IvItemStatuses.Active,
                        Reason = IvAdjustmentReasons.Other,
                        Remarks = "QA hold test"
                    }
                ]
            });
            Assert.True(adjBlocked.Succeeded, adjBlocked.ErrorMessage);
            var adjBlockedPost = await adj.PostAsync([adjBlocked.BatchNo]);
            Assert.False(adjBlockedPost.Succeeded);
            Assert.Contains("reservation", adjBlockedPost.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // MI of 7 (leaves 3 < 4 held) must be refused.
            var miBlocked = await mi.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday,
                RefNo = "MI-BLOCKED",
                Lines =
                [
                    new IvMiscIssueLineRequest
                    {
                        FromBalLocId = pileId,
                        ICode = "A100",
                        FrWarehouse = "MAIN",
                        FrLocation = "BIN1",
                        FrLotNo = "LOT-1",
                        Quantity = 7m,
                        Uom = "EA",
                        IClassCode = "RAW",
                        IStatus = IvItemStatuses.Active,
                        Reason = "QA_TEST"
                    }
                ]
            });
            Assert.True(miBlocked.Succeeded, miBlocked.ErrorMessage);
            var miBlockedPost = await mi.PostAsync([miBlocked.BatchNo]);
            Assert.False(miBlockedPost.Succeeded);
            Assert.Contains("reservation", miBlockedPost.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        // 2. MI of 6 EA (unheld) succeeds in both runs.
        var mi1 = await mi.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            RefNo = "MI-OK-1",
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
        Assert.True(mi1.Succeeded, mi1.ErrorMessage);
        var mi1Post = await mi.PostAsync([mi1.BatchNo]);
        Assert.True(mi1Post.Succeeded, mi1Post.ErrorMessage);

        if (enableQaHold)
        {
            // MI of 1 EA is still blocked while 4 EA hold is active.
            var miBlocked2 = await mi.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday,
                RefNo = "MI-BLOCKED-2",
                Lines =
                [
                    new IvMiscIssueLineRequest
                    {
                        FromBalLocId = pileId,
                        ICode = "A100",
                        FrWarehouse = "MAIN",
                        FrLocation = "BIN1",
                        FrLotNo = "LOT-1",
                        Quantity = 1m,
                        Uom = "EA",
                        IClassCode = "RAW",
                        IStatus = IvItemStatuses.Active,
                        Reason = "QA_TEST"
                    }
                ]
            });
            Assert.True(miBlocked2.Succeeded, miBlocked2.ErrorMessage);
            var miBlocked2Post = await mi.PostAsync([miBlocked2.BatchNo]);
            Assert.False(miBlocked2Post.Succeeded);
            Assert.Contains("reservation", miBlocked2Post.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // Release physical hold -> stock remains ACTIVE and unmutated; remaining 4 EA is unlocked.
            var released = await CreateCaseService(factory, "DEMO", "approver").ReleaseHoldAsync(new QaReviewCommand
            {
                CaseNo = holdCase!.CaseNo,
                RowVersion = holdCase.RowVersion
            });
            Assert.True(released.Succeeded, released.ErrorMessage);
            Assert.Equal(0m, released.Case!.PhysicalHeldQty);
        }

        // 3. MI of 2 EA and TR of 2 EA to BIN2 succeed in both runs.
        var mi2 = await mi.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            RefNo = "MI-OK-2",
            Lines =
            [
                new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId,
                    ICode = "A100",
                    FrWarehouse = "MAIN",
                    FrLocation = "BIN1",
                    FrLotNo = "LOT-1",
                    Quantity = 2m,
                    Uom = "EA",
                    IClassCode = "RAW",
                    IStatus = IvItemStatuses.Active,
                    Reason = "QA_TEST"
                }
            ]
        });
        Assert.True(mi2.Succeeded, mi2.ErrorMessage);
        Assert.True((await mi.PostAsync([mi2.BatchNo])).Succeeded);

        var trOk = await tr.SaveNewAsync(new IvStockTransferSaveRequest
        {
            TrxDate = FixedToday,
            RefNo = "TR-OK-1",
            Lines =
            [
                new IvStockTransferLineRequest
                {
                    FromBalLocId = pileId,
                    ICode = "A100",
                    FrWarehouse = "MAIN",
                    FrLocation = "BIN1",
                    FrLotNo = "LOT-1",
                    ToWarehouse = "WH2",
                    ToLocation = "BIN2",
                    ToLotNo = "LOT-1-TR",
                    Quantity = 2m,
                    Uom = "EA",
                    IClassCode = "RAW",
                    IStatus = IvItemStatuses.Active
                }
            ]
        });
        Assert.True(trOk.Succeeded, trOk.ErrorMessage);
        Assert.True((await tr.PostAsync([trOk.BatchNo])).Succeeded);

        await using var verify = await factory.CreateDbContextAsync();
        var balances = await verify.IvBalLocs.AsNoTracking()
            .OrderBy(x => x.ICode).ThenBy(x => x.WhCode).ThenBy(x => x.LocCode).ThenBy(x => x.LotNo)
            .Select(x => $"{x.ICode}|{x.WhCode}|{x.LocCode}|{x.LotNo}|{x.IStatus}|{x.StdQty:0.####}|{x.Cost:0.####}")
            .ToArrayAsync();
        Assert.DoesNotContain(balances, b => b.Contains(IvItemStatuses.QcHold, StringComparison.OrdinalIgnoreCase));
        var costStates = await verify.StockCostStates.AsNoTracking()
            .OrderBy(x => x.ItemCode)
            .Select(x => $"{x.ItemCode}:{x.OnHandBaseQty:0.####}:{x.InventoryValue:0.######}:{x.AverageUnitCost:0.######}")
            .ToArrayAsync();
        var facts = await verify.StockValuationFacts.AsNoTracking()
            .OrderBy(x => x.ItemCode).ThenBy(x => x.Direction).ThenBy(x => x.BaseQty).ThenBy(x => x.CostAmount)
            .Select(x => $"{x.ItemCode}:{x.Direction}:{x.BaseQty:0.####}:{x.CostAmount:0.######}:{x.ReversesValuationFactId != null}")
            .ToArrayAsync();
        var layers = await verify.StockFifoLayers.AsNoTracking()
            .OrderBy(x => x.Id)
            .Select(x => $"{x.ItemCode}:{x.OriginalQty:0.####}:{x.RemainingQty:0.####}:{x.RemainingValue:0.######}:{x.Status}")
            .ToArrayAsync();
        var releasedCount = await verify.QaPhysicalHolds.CountAsync(
            x => x.CompanyCode == "DEMO" && x.Status == QaLogicalHoldStatuses.Released);
        var snapshotDiff = await StockValuationSnapshotBuilder.AppendAsync(
            verify,
            "DEMO",
            "HQ",
            new DateTime(2026, 4, 1),
            new DateTime(2026, 4, 30),
            "TEST",
            CancellationToken.None);

        return new PhysicalHoldOutcome(balances, costStates, facts, layers, snapshotDiff, releasedCount);
    }

    private static async Task<QaResult> ApproveLogicalHoldAsync(
        IDbContextFactory<AppDbContext> factory,
        string company,
        long poolId,
        decimal inspected,
        decimal holdQty)
    {
        var inspector = CreateCaseService(factory, company, "tester");
        var draft = await inspector.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = FgBusinessDate.Date,
            SourceType = QaSourceTypes.FgStagingLot,
            WorkOrderNo = "WO-FG-HQ",
            ProductionBalLotId = poolId,
            Lines =
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "FG",
                    Uom = "EA",
                    Qty = inspected,
                    LotNo = "PROD-1"
                }
            ]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var sub = await inspector.SubmitAsync(Review(draft.Case!));
        var start = await inspector.StartInspectionAsync(Review(sub.Case!));
        var acceptQty = IvQty.Round(inspected - holdQty);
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
                    InspectedQty = inspected,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = acceptQty },
                        new QaDispositionDto { Kind = QaDispositionKinds.Hold, Qty = holdQty }
                    ]
                }
            ]
        });
        Assert.True(insp.Succeeded, insp.ErrorMessage);
        var rev = await inspector.SubmitForReviewAsync(Review(insp.Case!));
        return await CreateCaseService(factory, company, "approver").ApproveAsync(Review(rev.Case!));
    }

    private static async Task<QaResult> ApprovePhysicalHoldAsync(
        IDbContextFactory<AppDbContext> factory,
        string company,
        int pileId,
        decimal inspected,
        decimal holdQty)
    {
        var inspector = CreateCaseService(factory, company, "tester");
        var draft = await inspector.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = FixedToday,
            SourceType = QaSourceTypes.InventoryStock,
            SourceDocNo = pileId.ToString(),
            Lines =
            [
                new QaCaseLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "A100",
                    Uom = "EA",
                    Qty = inspected,
                    WarehouseCode = "MAIN",
                    LocationCode = "BIN1",
                    LotNo = "LOT-1",
                    ItemStatus = IvItemStatuses.Active
                }
            ]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var sub = await inspector.SubmitAsync(Review(draft.Case!));
        var start = await inspector.StartInspectionAsync(Review(sub.Case!));
        var acceptQty = IvQty.Round(inspected - holdQty);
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
                    InspectedQty = inspected,
                    Dispositions =
                    [
                        new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = acceptQty },
                        new QaDispositionDto { Kind = QaDispositionKinds.Hold, Qty = holdQty }
                    ]
                }
            ]
        });
        Assert.True(insp.Succeeded, insp.ErrorMessage);
        var rev = await inspector.SubmitForReviewAsync(Review(insp.Case!));
        return await CreateCaseService(factory, company, "approver").ApproveAsync(Review(rev.Case!));
    }

    private static QaCaseService CreateCaseService(
        IDbContextFactory<AppDbContext> factory,
        string company,
        string user)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: company, branch: "HQ", location: "MAIN", userId: user);
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return new QaCaseService(
            factory,
            tenant,
            access.Object,
            new RunningNumberService(),
            new BranchStockTransactionLock(),
            logicalHolds: new QaLogicalHoldAuthorizationService(),
            physicalHolds: new QaPhysicalHoldAuthorizationService());
    }

    private static QaReviewCommand Review(QaCaseDto value) => new()
    {
        CaseNo = value.CaseNo,
        RowVersion = value.RowVersion
    };

    private static async Task SeedCostPolicyAsync(AppDbContext db, string costMethod)
    {
        if (costMethod == StockCostMethods.MovingAverage)
        {
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db, "DEMO", "HQ");
        }
        else if (costMethod == StockCostMethods.Fifo)
        {
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db, "DEMO", "HQ");
        }
        else
        {
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db, "DEMO", "HQ");
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 9m, "DEMO", "HQ", FixedToday.AddDays(-2));
        }
    }

    private static async Task StampFgRowVersionAsync(IDbContextFactory<AppDbContext> factory, int batchId)
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE PrFinishedGoodReceipt SET RowVersion = X'01' WHERE BatchId = {batchId};");
    }

    private static TestDbContextFactory CreateSqliteFactory(SqliteConnection conn) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(conn)
            .AddInterceptors(new SqliteFkOffInterceptor())
            .Options);

    private sealed class SqliteFkOffInterceptor : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys = OFF;";
            cmd.ExecuteNonQuery();
        }

        public override async Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys = OFF;";
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private sealed record LogicalHoldOutcome(
        decimal StagingPoolQty,
        decimal StagingPoolValue,
        string[] Balances,
        string[] CostStates,
        string[] ValuationFacts,
        string[] FifoLayers,
        string? SnapshotDiff,
        int ReleasedHoldCount);

    private sealed record PhysicalHoldOutcome(
        string[] Balances,
        string[] CostStates,
        string[] ValuationFacts,
        string[] FifoLayers,
        string? SnapshotDiff,
        int ReleasedHoldCount);
}
