using System.Data.Common;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Production;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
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
public class QaPhase2And3ProductionCertificationTests
{
    private static readonly DateTime FixedToday = new(2026, 4, 15);
    private static readonly DateTime FgBusinessDate = new(2026, 10, 4, 10, 0, 0);

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Fifo)]
    [InlineData(StockCostMethods.Standard)]
    public async Task Phase2_fg_paired_costing_and_wip_parity_matches_qa_off_across_partial_rollback_repost_and_retry(
        string costMethod)
    {
        var baseline = await RunPairedFgScenarioAsync(costMethod, enableQa: false);
        var withQa = await RunPairedFgScenarioAsync(costMethod, enableQa: true);

        Assert.Equal(baseline.StagingPoolQty, withQa.StagingPoolQty);
        Assert.Equal(baseline.StagingPoolValue, withQa.StagingPoolValue);
        Assert.Equal(baseline.Balances, withQa.Balances);
        Assert.Equal(baseline.CostStates, withQa.CostStates);
        Assert.Equal(baseline.ValuationFacts, withQa.ValuationFacts);
        Assert.Equal(baseline.FifoLayers, withQa.FifoLayers);
        Assert.Null(baseline.SnapshotDiff);
        Assert.Null(withQa.SnapshotDiff);
        Assert.Equal(0, baseline.ActiveQaAllocations);
        Assert.Equal(2, withQa.ActiveQaAllocations);
    }

    [Fact]
    public async Task Phase2_fg_approval_caps_grants_to_staging_lot_balance_and_blocks_overclaim()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var factory = CreateSqliteFactory(conn);
        var fixture = await FinishedGoodReceiptSqlServerTests.CreateFixtureAsync(
            factory, valueInventory: true, qaFg: new QaFgAuthorizationService());
        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            db.QaPolicies.Add(new QaPolicy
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
            await db.SaveChangesAsync();
        }

        // First QA case accepts 6 of 10 on the staging lot.
        var first = await ApproveFgCaseAsync(factory, fixture.Company, fixture.PoolId, inspectedQty: 10m, acceptQty: 6m);
        Assert.True(first.Succeeded, first.ErrorMessage);
        Assert.Equal(QaEligibilityNotes.FgGrant, first.Case!.EligibilityNote);

        // Second QA case attempting to accept another 5 (6 + 5 = 11 > 10 balance) must be refused at approval!
        var second = await ApproveFgCaseAsync(factory, fixture.Company, fixture.PoolId, inspectedQty: 5m, acceptQty: 5m);
        Assert.False(second.Succeeded);
        Assert.Contains("exceeds staging lot balance", second.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // FG receipt for 7 exceeds the 6 accepted -> refused atomically with zero WIP/inventory mutation.
        var overDraft = await fixture.Service.SaveAsync(fixture.Draft(7m));
        Assert.True(overDraft.Succeeded, overDraft.Message);
        await StampFgRowVersionAsync(factory, overDraft.Data!.Id);
        var loaded = await fixture.Service.GetAsync(overDraft.Data.Id);
        var posted = await fixture.Service.PostAsync(new(loaded.Data!.Id, loaded.Data.RowVersion, Guid.NewGuid()));
        Assert.False(posted.Succeeded);
        Assert.Contains("short 1", posted.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        await using var verify = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync();
        var pool = await verify.ProductionBalLots.SingleAsync(x => x.Uid == fixture.PoolId);
        Assert.Equal((10m, 120m), (pool.BaseQty, pool.TotalCost));
        Assert.Equal(0, await verify.QaFgAllocations.CountAsync());
        Assert.Equal(0, await verify.IvBalLocs.CountAsync(x => x.CompanyCode == fixture.Company));
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Fifo)]
    [InlineData(StockCostMethods.Standard)]
    public async Task Phase3_nongood_daily_production_paired_costing_and_wip_parity_plus_rollback_and_exempt_good_only(
        string costMethod)
    {
        var baseline = await RunPairedNonGoodScenarioAsync(costMethod, enableQa: false);
        var withQa = await RunPairedNonGoodScenarioAsync(costMethod, enableQa: true);

        Assert.Equal(baseline.Pools, withQa.Pools);
        Assert.Equal(baseline.OperationCounters, withQa.OperationCounters);
        Assert.Equal(baseline.ValuationFacts, withQa.ValuationFacts);
        Assert.Equal(0, baseline.ActiveQaAllocations);
        Assert.Equal(1, withQa.ActiveQaAllocations);
    }

    private static async Task<FgParityOutcome> RunPairedFgScenarioAsync(string costMethod, bool enableQa)
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var factory = CreateSqliteFactory(conn);
        var fixture = await FinishedGoodReceiptSqlServerTests.CreateFixtureAsync(
            factory, valueInventory: true, qaFg: new QaFgAuthorizationService());

        await using (var db = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync())
        {
            var policy = await db.StockCostPolicyRevisions.SingleAsync(x => x.CompanyCode == fixture.Company);
            policy.CostMethod = costMethod;
            if (costMethod == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "FG", 11m, fixture.Company, "HQ",
                    FgBusinessDate.AddDays(-2));
            }
            if (enableQa)
            {
                db.QaPolicies.Add(new QaPolicy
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
            }
            await db.SaveChangesAsync();
        }

        if (enableQa)
        {
            var approved = await ApproveFgCaseAsync(factory, fixture.Company, fixture.PoolId, inspectedQty: 10m, acceptQty: 6m);
            Assert.True(approved.Succeeded, approved.ErrorMessage);
        }

        // Partial 1: 4 units
        var fg1 = await fixture.Service.SaveAsync(fixture.Draft(4m));
        Assert.True(fg1.Succeeded, fg1.Message);
        await StampFgRowVersionAsync(factory, fg1.Data!.Id);
        var fg1Loaded = await fixture.Service.GetAsync(fg1.Data.Id);
        var fg1ReqId = Guid.NewGuid();
        var fg1Post = await fixture.Service.PostAsync(new(fg1Loaded.Data!.Id, fg1Loaded.Data.RowVersion, fg1ReqId));
        Assert.True(fg1Post.Succeeded, fg1Post.Message);

        // Lost-response retry with same RequestId must return sealed success without double-claiming QA.
        var fg1Retry = await fixture.Service.PostAsync(new(fg1Loaded.Data.Id, fg1Loaded.Data.RowVersion, fg1ReqId));
        Assert.True(fg1Retry.Succeeded, fg1Retry.Message);

        // Partial 2: 2 units -> post -> rollback -> repost
        var fg2 = await fixture.Service.SaveAsync(fixture.Draft(2m));
        Assert.True(fg2.Succeeded, fg2.Message);
        await StampFgRowVersionAsync(factory, fg2.Data!.Id);
        var fg2Loaded = await fixture.Service.GetAsync(fg2.Data.Id);
        var fg2Post = await fixture.Service.PostAsync(new(fg2Loaded.Data!.Id, fg2Loaded.Data.RowVersion, Guid.NewGuid()));
        Assert.True(fg2Post.Succeeded, fg2Post.Message);

        var fg2Rollback = await fixture.Service.RollbackAsync(new(fg2Post.Data!.Id, fg2Post.Data.RowVersion, Guid.NewGuid(), "FG rollback parity"));
        Assert.True(fg2Rollback.Succeeded, fg2Rollback.Message);

        await StampFgRowVersionAsync(factory, fg2Rollback.Data!.Id);
        var fg2Next = await fixture.Service.GetAsync(fg2Rollback.Data.Id);
        var fg2Repost = await fixture.Service.PostAsync(new(fg2Next.Data!.Id, fg2Next.Data.RowVersion, Guid.NewGuid()));
        Assert.True(fg2Repost.Succeeded, fg2Repost.Message);

        await using var verify = await ((IDbContextFactory<AppDbContext>)factory).CreateDbContextAsync();
        var pool = await verify.ProductionBalLots.AsNoTracking().SingleAsync(x => x.Uid == fixture.PoolId);
        var balances = await verify.IvBalLocs.AsNoTracking()
            .Where(x => x.CompanyCode == fixture.Company)
            .OrderBy(x => x.ICode)
            .Select(x => $"{x.ICode}:{x.StdQty:0.####}")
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
        var diff = await StockValuationSnapshotBuilder.AppendAsync(
            verify,
            fixture.Company,
            "HQ",
            new DateTime(2026, 10, 1),
            new DateTime(2026, 10, 31),
            "TEST",
            CancellationToken.None);
        var activeAllocs = await verify.QaFgAllocations
            .CountAsync(x => x.CompanyCode == fixture.Company && x.Status == QaReceiptAllocationStatuses.Posted);

        return new FgParityOutcome(pool.BaseQty, pool.TotalCost, balances, costStates, facts, layers, diff, activeAllocs);
    }

    private static async Task<NonGoodParityOutcome> RunPairedNonGoodScenarioAsync(string costMethod, bool enableQa)
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        IDbContextFactory<AppDbContext> factory = CreateSqliteFactory(conn);
        var (woId, opId) = await SeedDailyProductionWorldAsync(factory, costMethod, enableQa);

        var outputSvc = CreateOutputService(factory);
        var created = await outputSvc.CreateAsync(new ProductionOutputCreateRequest
        {
            WorkOrderOperationId = opId,
            CreateRequestId = Guid.NewGuid().ToString("N"),
            ProductionDate = FixedToday,
            GoodQty = 6m,
            ScrapQty = 1m,
            RejectQty = 1m,
            HoldQty = 2m,
            OutputLotNo = "NG-LOT-1"
        });
        Assert.True(created.Succeeded, created.Message);
        var outputId = created.Data!.Uid;

        // Good-only Daily Production must always succeed (and remain exempt when NonGoodEnabled == true).
        var goodOnly = await outputSvc.CreateAsync(new ProductionOutputCreateRequest
        {
            WorkOrderOperationId = opId,
            CreateRequestId = Guid.NewGuid().ToString("N"),
            ProductionDate = FixedToday,
            GoodQty = 2m,
            ScrapQty = 0m,
            RejectQty = 0m,
            HoldQty = 0m,
            OutputLotNo = "GOOD-EXEMPT"
        });
        Assert.True(goodOnly.Succeeded, goodOnly.Message);
        var goodPost = await outputSvc.PostAsync(goodOnly.Data!.Uid);
        Assert.True(goodPost.Succeeded, goodPost.Message);
        var goodRb = await outputSvc.RollbackAsync(new ProductionOutputRollbackRequest
        {
            OutputId = goodOnly.Data.Uid,
            PostingRequestId = Guid.NewGuid().ToString("N"),
            Reason = "Restore before paired comparison"
        });
        Assert.True(goodRb.Succeeded, goodRb.Message);

        if (enableQa)
        {
            // Unapproved non-good Daily Production must fail closed atomically.
            var unapproved = await outputSvc.PostAsync(outputId);
            Assert.False(unapproved.Succeeded);
            Assert.Contains("approved non-good quality inspection", unapproved.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // Approve QA case for Revision 1 (Scrap=1, Reject=1, Hold=2 -> total 4).
            var qaRev1 = await ApproveNonGoodCaseAsync(factory, "DEMO", outputId, created.Data.DocumentNo, revision: 1, qty: 4m, lotNo: "NG-LOT-1");
            Assert.True(qaRev1.Succeeded, qaRev1.ErrorMessage);
        }

        // Post Rev 1 -> Rollback Rev 1 (advances to Rev 2).
        var post1 = await outputSvc.PostAsync(outputId);
        Assert.True(post1.Succeeded, post1.Message);

        var rb1 = await outputSvc.RollbackAsync(new ProductionOutputRollbackRequest
        {
            OutputId = outputId,
            PostingRequestId = Guid.NewGuid().ToString("N"),
            Reason = "Cycle 1 rollback"
        });
        Assert.True(rb1.Succeeded, rb1.Message);

        if (enableQa)
        {
            // Rev 2 cannot reuse Rev 1's grant without fresh approval.
            var staleRepost = await outputSvc.PostAsync(outputId);
            Assert.False(staleRepost.Succeeded);
            Assert.Contains("no longer match", staleRepost.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var qaRev2 = await ApproveNonGoodCaseAsync(factory, "DEMO", outputId, created.Data.DocumentNo, revision: 2, qty: 4m, lotNo: "NG-LOT-1");
            Assert.True(qaRev2.Succeeded, qaRev2.ErrorMessage);
        }

        var post2 = await outputSvc.PostAsync(outputId);
        Assert.True(post2.Succeeded, post2.Message);

        await using var verify = await factory.CreateDbContextAsync();
        var pools = await verify.ProductionBalLots.AsNoTracking()
            .Where(x => x.WorkOrderId == woId)
            .OrderBy(x => x.BalanceStage).ThenBy(x => x.ItemCode).ThenBy(x => x.LotNo)
            .Select(x => $"{x.BalanceStage}:{x.ItemCode}:{x.LotNo}:{x.BaseQty:0.####}:{x.TotalCost:0.######}")
            .ToArrayAsync();
        var op = await verify.ProductionWorkOrderOperations.AsNoTracking().SingleAsync(x => x.Uid == opId);
        var opCounters = $"{op.GoodQty:0.####}/{op.ScrapQty:0.####}/{op.RejectQty:0.####}/{op.HoldQty:0.####}";
        var facts = await verify.StockValuationFacts.AsNoTracking()
            .Where(x => x.CompanyCode == "DEMO")
            .OrderBy(x => x.ItemCode).ThenBy(x => x.Direction).ThenBy(x => x.BaseQty).ThenBy(x => x.CostAmount)
            .Select(x => $"{x.ItemCode}:{x.Direction}:{x.BaseQty:0.####}:{x.CostAmount:0.######}:{x.ReversesValuationFactId != null}")
            .ToArrayAsync();
        var activeAllocs = await verify.QaNonGoodAllocations
            .CountAsync(x => x.CompanyCode == "DEMO" && x.Status == QaReceiptAllocationStatuses.Posted);

        // Verify non-good counters never created a separate valued lot.
        Assert.Equal(0, await verify.ProductionBalLots.CountAsync(x => x.WorkOrderId == woId && x.BaseQty == 4m));

        return new NonGoodParityOutcome(pools, opCounters, facts, activeAllocs);
    }

    private static async Task<(long WorkOrderId, long OperationId)> SeedDailyProductionWorldAsync(
        IDbContextFactory<AppDbContext> factory,
        string costMethod,
        bool enableQa)
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");

        await InventoryLedgerTestFixture.SeedCompanyAsync(db);
        await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
        await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, costMethod);

        db.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true });
        db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
        db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = IvItemStatuses.Active, IsActive = true });
        db.IvWarehouses.Add(new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "WH01", IsActive = true, RowVersion = [1] });
        db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "WH01", LocCode = "BIN-A", IsActive = true, RowVersion = [1] });
        db.ProductionLocations.Add(new ProductionLocation { CompanyCode = "DEMO", BranchCode = "HQ", Code = "FG", Description = "FG staging" });
        db.IvStockMasters.AddRange(
            new IvStockMaster { CompanyCode = "DEMO", ICode = "RM001", IDesc = "Raw", IClassCode = "RAW", StdUom = "EA", StockControl = true, IsActive = true, RowVersion = [1] },
            new IvStockMaster { CompanyCode = "DEMO", ICode = "FG001", IDesc = "Finished", IClassCode = "RAW", StdUom = "EA", StockControl = true, IsActive = true, RowVersion = [1] });
        await db.SaveChangesAsync();

        if (costMethod == StockCostMethods.Standard)
        {
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "RM001", 10m);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "FG001", 10m);
        }

        var order = new ProductionWorkOrder
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            WorkOrderNo = "WO-NG-1",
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
            DefinitionEffectiveDate = FixedToday.AddDays(-5),
            PlannedStartDateTime = FixedToday.AddDays(-5),
            PlannedCompletionDateTime = FixedToday.AddDays(5),
            RowVersion = [1]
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
            OutputConversionFactorToBase = 1m,
            RowVersion = [1]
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
            RemainingQty = 100m,
            RowVersion = [1]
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
            LocationCode = "BIN-A",
            RowVersion = [1]
        };
        route.Operations.Add(op);
        order.RouteSteps.Add(route);
        order.Operations.Add(op);
        db.ProductionWorkOrders.Add(order);
        db.ProductionWorkOrderMaterials.Add(mat);

        if (enableQa)
        {
            db.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = "DEMO",
                Version = 1,
                Enabled = true,
                NonGoodEnabled = true,
                InspectorApproverSeparation = true,
                IsPublished = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST"
            });
        }

        await db.SaveChangesAsync();

        var prodLocId = (await db.ProductionLocations.SingleAsync(x => x.Code == "FG")).Id;
        var wipPool = new ProductionBalLot
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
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
            LotNo = "ISS-1",
            PhysicalLotNo = "ISS-1",
            ProductionLocationId = prodLocId,
            Qty = 20m,
            BaseQty = 20m,
            TotalCost = 200m,
            LastMovementDate = FixedToday.AddDays(-1),
            LastStockEventEffectiveAt = FixedToday.AddDays(-1)
        };
        db.ProductionBalLots.Add(wipPool);
        await db.SaveChangesAsync();

        db.ProductionPoolValuationRows.Add(new ProductionPoolValuation
        {
            ProductionBalLotId = wipPool.Uid,
            Status = ProductionPoolValuationService.Verified,
            TrackedBaseQty = 20m,
            TrackedValue = 200m
        });
        await db.SaveChangesAsync();

        return (order.Uid, op.Uid);
    }

    private static ProductionOutputService CreateOutputService(IDbContextFactory<AppDbContext> factory)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        return new ProductionOutputService(
            factory,
            tenant,
            access.Object,
            new FixedCurrentDateService(FixedToday),
            new RunningNumberService(),
            ProductionLedgerTestFixture.CreateCoordinator(factory),
            qaNonGood: new QaNonGoodAuthorizationService());
    }

    private static async Task<QaResult> ApproveFgCaseAsync(
        IDbContextFactory<AppDbContext> factory,
        string company,
        long poolId,
        decimal inspectedQty,
        decimal acceptQty)
    {
        var (cases, setUser) = CreateQaCaseService(factory, company);
        setUser("inspector");
        var draft = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = FixedToday,
            SourceType = QaSourceTypes.FgStagingLot,
            WorkOrderNo = "WO-FG-HQ",
            ProductionBalLotId = poolId,
            Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "FG", Uom = "EA", Qty = inspectedQty, LotNo = "PROD-1" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var submitted = await cases.SubmitAsync(new QaReviewCommand { CaseNo = draft.Case!.CaseNo, RowVersion = draft.Case.RowVersion });
        var started = await cases.StartInspectionAsync(new QaReviewCommand { CaseNo = submitted.Case!.CaseNo, RowVersion = submitted.Case.RowVersion });
        var rejectQty = IvQty.Round(inspectedQty - acceptQty);
        var dispositions = rejectQty > 0m
            ? new List<QaDispositionDto>
            {
                new() { Kind = QaDispositionKinds.Accept, Qty = acceptQty },
                new() { Kind = QaDispositionKinds.Reject, Qty = rejectQty }
            }
            : new List<QaDispositionDto> { new() { Kind = QaDispositionKinds.Accept, Qty = acceptQty } };
        var inspected = await cases.SaveInspectionAsync(new QaInspectionSaveCommand
        {
            CaseNo = started.Case!.CaseNo,
            RowVersion = started.Case.RowVersion,
            Lines =
            [
                new QaInspectionLineCommand
                {
                    LineNo = 1,
                    Result = rejectQty > 0m ? QaInspectionResults.Conditional : QaInspectionResults.Pass,
                    InspectedQty = inspectedQty,
                    Dispositions = dispositions
                }
            ]
        });
        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(new QaReviewCommand { CaseNo = inspected.Case!.CaseNo, RowVersion = inspected.Case.RowVersion });
        setUser("approver");
        return await cases.ApproveAsync(new QaReviewCommand { CaseNo = review.Case!.CaseNo, RowVersion = review.Case.RowVersion });
    }

    private static async Task<QaResult> ApproveNonGoodCaseAsync(
        IDbContextFactory<AppDbContext> factory,
        string company,
        long outputId,
        string documentNo,
        int revision,
        decimal qty,
        string lotNo)
    {
        var (cases, setUser) = CreateQaCaseService(factory, company);
        setUser("inspector");
        var draft = await cases.SaveDraftAsync(new QaCaseSaveCommand
        {
            CaseDate = FixedToday,
            SourceType = QaSourceTypes.ProductionOutputNonGood,
            SourceDocType = "WI",
            SourceDocNo = documentNo,
            SourceHeaderId = outputId,
            SourceDocumentRevision = revision,
            WorkOrderNo = "WO-NG-1",
            Lines = [new QaCaseLineSaveCommand { LineNo = 1, ItemCode = "FG001", Uom = "EA", Qty = qty, LotNo = lotNo }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var submitted = await cases.SubmitAsync(new QaReviewCommand { CaseNo = draft.Case!.CaseNo, RowVersion = draft.Case.RowVersion });
        var started = await cases.StartInspectionAsync(new QaReviewCommand { CaseNo = submitted.Case!.CaseNo, RowVersion = submitted.Case.RowVersion });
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
                    InspectedQty = qty,
                    Dispositions = [new QaDispositionDto { Kind = QaDispositionKinds.Accept, Qty = qty }]
                }
            ]
        });
        Assert.True(inspected.Succeeded, inspected.ErrorMessage);
        var review = await cases.SubmitForReviewAsync(new QaReviewCommand { CaseNo = inspected.Case!.CaseNo, RowVersion = inspected.Case.RowVersion });
        setUser("approver");
        return await cases.ApproveAsync(new QaReviewCommand { CaseNo = review.Case!.CaseNo, RowVersion = review.Case.RowVersion });
    }

    private static (IQaCaseService Cases, Action<string> SetUser) CreateQaCaseService(
        IDbContextFactory<AppDbContext> factory,
        string company)
    {
        var tenant = new Mock<IInventoryTenantContext>();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        void SetUser(string user)
        {
            var scope = new InventoryTenantScope { CompanyCode = company, BranchCode = "HQ", UserId = user };
            tenant.Setup(x => x.TryCompanyScope()).Returns(scope);
            tenant.Setup(x => x.TryBranchScope()).Returns(scope);
            tenant.Setup(x => x.TryWriteScope()).Returns(scope);
        }

        SetUser("inspector");
        return (new QaCaseService(factory, tenant.Object, access.Object, new RunningNumberService(), new BranchStockTransactionLock()), SetUser);
    }

    private static TestDbContextFactory CreateSqliteFactory(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new SqliteUnicodeLiteralInterceptor())
            .Options);

    private static async Task StampFgRowVersionAsync(IDbContextFactory<AppDbContext> factory, int batchId)
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE PrFinishedGoodReceipt SET RowVersion = X'01' WHERE BatchId = {batchId};");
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

    private sealed record FgParityOutcome(
        decimal StagingPoolQty,
        decimal StagingPoolValue,
        string[] Balances,
        string[] CostStates,
        string[] ValuationFacts,
        string[] FifoLayers,
        string? SnapshotDiff,
        int ActiveQaAllocations);

    private sealed record NonGoodParityOutcome(
        string[] Pools,
        string OperationCounters,
        string[] ValuationFacts,
        int ActiveQaAllocations);
}
