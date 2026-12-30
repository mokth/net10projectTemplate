using System.Data;
using System.Text;
using System.Text.RegularExpressions;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Production;
using ErpWeb.Core.Reporting;
using ErpWeb.Core.Reporting.Providers;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Report.Reporting;
using ErpWeb.Tests.Inventory.Transaction;
using ErpWeb.Tests.Production.Transaction;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Tests.Planning.Transaction;

public sealed partial class ProductionWorkOrderSqlServerConcurrencyTests
{
    [Theory]
    [InlineData(StockCostMethods.MovingAverage, false, 12, false)]
    [InlineData(StockCostMethods.Fifo, false, 12, false)]
    [InlineData(StockCostMethods.Standard, false, 12, false)]
    [InlineData(StockCostMethods.MovingAverage, true, 12, false)]
    [InlineData(StockCostMethods.Fifo, true, 12, false)]
    [InlineData(StockCostMethods.Standard, true, 12, false)]
    [InlineData(StockCostMethods.MovingAverage, false, 10, false)]
    [InlineData(StockCostMethods.Fifo, false, 10, false)]
    [InlineData(StockCostMethods.Standard, false, 10, false)]
    [InlineData(StockCostMethods.MovingAverage, false, 10, true)]
    public async Task Remaining_material_cutover_reconciles_real_issue_and_production_across_the_change(
        string costMethod, bool sameBalance, int alternateTenths, bool returnedBeforeCutover)
    {
        var cs = TryResolveScratch();
        if (cs is null) return;
        var database = new SqlConnectionStringBuilder(cs) { InitialCatalog = $"WincomMaterialTest_{Guid.NewGuid():N}" };
        await using var host = await Host.CreateAsync(database.ConnectionString);
        var date = new DateTime(2026, 10, 1, 9, 0, 0);
        var alternatePerUnit = alternateTenths / 10m;
        var alternateRequired = 60m * alternatePerUnit;
        var alternateIssueQty = alternateRequired / 2m;
        var materialValue = 80m + alternateRequired * 3m;
        var outputValue = materialValue + 25m;
        var checkReportsAndDates = costMethod == StockCostMethods.MovingAverage && !sameBalance
            && alternateTenths == 12 && !returnedBeforeCutover;
        var replacementCode = $"ALT{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        long replacementLine;
        int stockId;
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            var original = await db.PrDefBOMs.SingleAsync(x => x.BomHdrId == host.BomHdrId);
            original.AlternateGroupCode = "MATERIAL";
            db.PrBomLabourRequirements.Add(new PrBomLabourRequirement
            {
                OperationId = original.OperationId!.Value, LabourCode = "PACK", CostBasis = PrLabourCostBases.PerOutputUnit,
                CostRate = 0.25m
            });
            var alternative = new PrDefBOM
            {
                CompanyCode = Company, BranchCode = Branch, LocationCode = "SITE", BomHdrId = original.BomHdrId,
                ProdCode = original.ProdCode, OperationId = original.OperationId, OperationKey = original.OperationKey,
                ICode = replacementCode, StdQty = alternatePerUnit, StdUom = "PCS", Warehouse = "WH01", SeqNo = 2,
                AlternateGroupCode = original.AlternateGroupCode, BomDefault = false
            };
            db.PrDefBOMs.Add(alternative);
            var originalMaster = await db.IvStockMasters.SingleAsync(x => x.CompanyCode == Company && x.ICode == original.ICode);
            originalMaster.StockControl = true;
            var product = await db.IvStockMasters.SingleAsync(x => x.CompanyCode == Company && x.ICode == original.ProdCode);
            product.StockControl = true;
            db.IvLocations.AddRange(new[] { "SITE", "BIN2" }.Select(location => new IvLocation
            {
                CompanyCode = Company, BranchCode = Branch, WarehouseCode = "WH01", LocCode = location, LocationCode = "SITE"
            }));
            db.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = Company, ICode = replacementCode, StdUom = "PCS", DefWarehouse = "WH01",
                StockControl = true, IsActive = true, MfgType = PrMfgTypes.Buy
            });
            var stock = new IvBalLoc
            {
                CompanyCode = Company, BranchCode = Branch, ICode = original.ICode, WhCode = "WH01", LocCode = "SITE",
                IStatus = IvItemStatuses.Active, StdQty = 100m, StdUom = "PCS", LotNo = string.Empty,
                UnitPrice = 2m, PriceEvidence = ProductionLedgerTestFixture.TestPriceEvidence, TransDate = date.AddDays(-1)
            };
            db.IvBalLocs.Add(stock);
            await db.SaveChangesAsync();
            await ProductionLedgerTestFixture.SeedActiveEpochAsync(db, company: Company, branch: Branch);
            (await db.StockCostPolicyRevisions.SingleAsync(policy => policy.CompanyCode == Company && policy.BranchCode == Branch)).CostMethod = costMethod;
            await SeedValueAsync(db, original.ICode, 100m, 2m);
            if (costMethod == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, product.ICode, 3m, company: Company, branch: Branch);
            replacementLine = alternative.Uid;
            stockId = stock.Id;
        }

        var workOrders = host.CreateService(remainingMaterialEnabled: true);
        var draft = host.DraftRequest();
        draft.PlannedQty = 100m;
        var released = await workOrders.CreateAndReleaseAsync(draft);
        Assert.True(released.Succeeded, released.Message);
        var order = released.Data!;
        var material = Assert.Single(order.Materials);
        var operation = Assert.Single(order.Operations);
        var authorizedDetail = await workOrders.GetAsync(order.WorkOrderNo);
        Assert.True(authorizedDetail.Data!.CanViewCost);
        Assert.Equal(0.25m, Assert.Single(Assert.Single(authorizedDetail.Data.Operations).Labours).Rate);
        var readOnlyDetail = await host.CreateService(canViewCost: false).GetAsync(order.WorkOrderNo);
        Assert.True(readOnlyDetail.Succeeded, readOnlyDetail.Message);
        Assert.False(readOnlyDetail.Data!.CanViewCost);
        Assert.Equal(0m, Assert.Single(Assert.Single(readOnlyDetail.Data.Operations).Labours).Rate);
        Assert.Equal(0m, Assert.Single(Assert.Single(Assert.Single(readOnlyDetail.Data.RouteSteps).Operations).Labours).Rate);
        var tenant = InventoryTenantTestHelper.CreateTenantContext(branch: Branch, location: "SITE");
        var access = ProductionLedgerTestFixture.Allow(MenuCodes.PlanningMaterialIssue);
        var clock = new FixedCurrentDateService(date.Date.AddDays(1), date);
        var issues = new ProductionMaterialIssueService(host.Factory, tenant, access, clock,
            new ProductionMaterialAllocationService(host.Factory, tenant, access, clock), new RunningNumberService(),
            new IvStockPostingRepository(), ProductionLedgerTestFixture.CreateInventoryPosting(host.Factory, enableBackdatedReplay: sameBalance));
        var issue = await issues.CreateAsync(new ProductionMaterialIssueSaveRequest
        {
            WorkOrderNo = order.WorkOrderNo, WorkOrderOperationId = operation.Uid, SnapshotRevision = order.SnapshotRevision,
            SnapshotHash = order.SnapshotHash, ProductionQtyThisIssue = 40m, TrxDateTime = date, RefNo = "AUTO",
            Lines = [new() { WorkOrderMaterialId = material.Uid, IssueQty = 40m,
                Allocations = [new() { FromBalLocId = stockId, BaseQty = 40m }] }]
        });
        Assert.True(issue.Succeeded, issue.Message);
        var postedIssue = await issues.PostAsync([issue.Data!.BatchNo]);
        Assert.True(postedIssue.Succeeded, postedIssue.Message);
        var issueBatch = Assert.Single(postedIssue.Data!.Batches);
        Assert.True(issueBatch.Succeeded, issueBatch.Message);
        var beforeProduction = await workOrders.PreviewRemainingMaterialAsync(new(order.WorkOrderNo, material.Uid, replacementLine));
        Assert.True(beforeProduction.Succeeded, beforeProduction.Message);
        Assert.Equal((0m, 40m, alternateRequired), (beforeProduction.Data!.ProcessedOutputQty, beforeProduction.Data.OriginalQtyOnFloor,
            beforeProduction.Data.ReplacementRequiredQty));

        var outputs = ProductionLedgerTestFixture.CreateProductionOutputService(host.Factory,
            businessDate: date.Date.AddDays(1), startingSequence: Random.Shared.Next(10_000, 900_000));
        var run = await outputs.CreateAsync(new ProductionOutputCreateRequest
        {
            ProductionDate = date.AddHours(1), WorkOrderOperationId = operation.Uid, GoodQty = 30m,
            CreateRequestId = Guid.NewGuid().ToString("N")
        });
        Assert.True(run.Succeeded, run.Message);
        var postedRun = await outputs.PostAsync(run.Data!.Uid);
        Assert.True(postedRun.Succeeded, postedRun.Message);

        if (returnedBeforeCutover)
        {
            await using var returnDb = await host.Factory.CreateDbContextAsync();
            returnDb.IvStatuses.Add(new IvStatus { CompanyCode = Company, IStatus = IvItemStatuses.Active, IsActive = true });
            await returnDb.SaveChangesAsync();
            var poolId = await returnDb.ProductionBalLots.Where(lot => lot.WorkOrderMaterialId == material.Uid
                && lot.Kind == ProductionBalLotKinds.MaterialIn && lot.BaseQty > 0m).Select(lot => lot.Uid).SingleAsync();
            var returns = new ProductionStockReturnService(host.Factory, tenant, access,
                new FixedCurrentDateService(date.Date.AddDays(1), date.Date.AddHours(12)), new RunningNumberService(),
                new BranchStockTransactionLock(), ProductionLedgerTestFixture.CreateCoordinator(host.Factory),
                new IvStockPostingRepository(), new ProductionStockWriter(new StockMovementRegistry()), new IvInventoryHistoryWriter(),
                ProductionLedgerTestFixture.CreateInventoryPosting(host.Factory));
            var draftReturn = await returns.SaveAsync(new ProductionStockReturnSaveRequest
            {
                WorkOrderId = order.Uid, SnapshotRevision = order.SnapshotRevision, SnapshotHash = order.SnapshotHash,
                EffectiveDate = date.AddHours(1.5),
                Lines = [new() { ProductionBalLotId = poolId, Quantity = 10m, Reason = ProductionStockReturnReasons.Excess }]
            });
            Assert.True(draftReturn.Succeeded, draftReturn.Message);
            var postedReturn = await returns.PostAsync(new(draftReturn.Data!.Id, draftReturn.Data.RowVersion, Guid.NewGuid()));
            Assert.True(postedReturn.Succeeded, postedReturn.Message);
            var adjusted = await workOrders.PreviewRemainingMaterialAsync(new(order.WorkOrderNo, material.Uid, replacementLine));
            Assert.True(adjusted.Succeeded, adjusted.Message);
            Assert.Equal((30m, 0m, 70m, 70m), (adjusted.Data!.CutoverOutputQty, adjusted.Data.OriginalQtyOnFloor,
                adjusted.Data.OutstandingOriginalQty, adjusted.Data.ReplacementRequiredQty));
            return;
        }

        await using (var changedDefinition = await host.Factory.CreateDbContextAsync())
        {
            var alternate = await changedDefinition.PrDefBOMs.SingleAsync(line => line.Uid == replacementLine);
            alternate.StdQty = alternatePerUnit + 0.1m;
            await changedDefinition.SaveChangesAsync();
            var staleDefinition = await workOrders.PreviewRemainingMaterialAsync(new(order.WorkOrderNo, material.Uid, replacementLine));
            Assert.False(staleDefinition.Succeeded);
            Assert.Contains("production setup has changed", staleDefinition.Message);
            alternate.StdQty = alternatePerUnit;
            await changedDefinition.SaveChangesAsync();
        }

        var result = await workOrders.PreviewRemainingMaterialAsync(new(order.WorkOrderNo, material.Uid, replacementLine));
        Assert.True(result.Succeeded, result.Message);
        var preview = result.Data!;
        Assert.Equal((40m, 10m, 60m, alternateRequired, alternateRequired), (preview.CutoverOutputQty, preview.OriginalQtyOnFloor,
            preview.OutstandingOriginalQty, preview.ReplacementRequiredQty, preview.ReplacementRequiredBaseQty));
        await using var verify = await host.Factory.CreateDbContextAsync();
        Assert.False(await verify.ProductionChangeOrders.AnyAsync(x => x.WorkOrderId == order.Uid));
        Assert.Single(await verify.ProductionWorkOrderMaterials.Where(x => x.WorkOrderId == order.Uid).ToListAsync());
        var snapshot = await verify.ProductionWorkOrders.AsNoTracking().SingleAsync(x => x.Uid == order.Uid);
        Assert.Equal((order.SnapshotRevision, order.SnapshotHash), (snapshot.SnapshotRevision, snapshot.SnapshotHash));

        var request = new ProductionWorkOrderRemainingMaterialCommand(Guid.NewGuid(),
            new(order.WorkOrderNo, material.Uid, replacementLine), preview.ReviewToken, "Original material shortage");
        var staleRequest = await workOrders.RequestRemainingMaterialAsync(request with
        {
            CommandId = Guid.NewGuid(), ReviewToken = new string('0', 64)
        });
        Assert.False(staleRequest.Succeeded);
        Assert.False(await verify.ProductionChangeOrders.AnyAsync(x => x.WorkOrderId == order.Uid));
        var requested = await workOrders.RequestRemainingMaterialAsync(request);
        Assert.True(requested.Succeeded, requested.Message);
        Assert.Equal(ProductionChangeOrderStatuses.Requested, requested.Data!.Status);
        var pending = await workOrders.GetPendingRemainingMaterialAsync(order.WorkOrderNo, material.Uid);
        Assert.True(pending.Succeeded, pending.Message);
        Assert.Equal(request, pending.Data!.Command);
        var approvals = await Task.WhenAll(workOrders.ApproveRemainingMaterialAsync(request),
            workOrders.ApproveRemainingMaterialAsync(request));
        var applied = approvals[0];
        Assert.True(applied.Succeeded, applied.Message);
        Assert.Equal(ProductionChangeOrderStatuses.Applied, applied.Data!.Status);
        var replayed = approvals[1];
        Assert.True(replayed.Succeeded, replayed.Message);
        Assert.Equal(applied.Data, replayed.Data);
        var tampered = await workOrders.ApproveRemainingMaterialAsync(request with
        {
            Target = request.Target with { WorkOrderMaterialId = long.MaxValue }
        });
        Assert.False(tampered.Succeeded);
        var rows = await verify.ProductionWorkOrderMaterials.AsNoTracking().Where(x => x.WorkOrderId == order.Uid).ToListAsync();
        Assert.Equal(100m, Assert.Single(rows, x => x.Uid == material.Uid).RequiredQty);
        var replacement = Assert.Single(rows, x => x.ComponentCode == replacementCode);
        Assert.Equal(alternateRequired, replacement.RequiredQty);
        var revised = await verify.ProductionWorkOrders.AsNoTracking().SingleAsync(x => x.Uid == order.Uid);
        Assert.Equal(order.SnapshotRevision + 1, revised.SnapshotRevision);
        Assert.NotEqual(order.SnapshotHash, revised.SnapshotHash);
        if (checkReportsAndDates)
        {
            var script = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "scripts", "alter-wo-remaining-material-report-views.sql"));
            foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                if (!string.IsNullOrWhiteSpace(batch)) await verify.Database.ExecuteSqlRawAsync(batch);

            using var workOrderReport = await CheckReportAsync(ReportDocTypes.WorkOrder,
                new(order.WorkOrderNo), new PrWorkOrderReportDataProvider(workOrders, host.Factory), "work-order-after-cutover");
            var reportedRequirements = workOrderReport.Tables["Lines"]!.Rows.Cast<DataRow>()
                .ToDictionary(row => (string)row["ICode"], row => (decimal)row["RequiredQty"]);
            Assert.Equal(40m, reportedRequirements[material.ComponentCode]);
            Assert.Equal(alternateRequired, reportedRequirements[replacementCode]);

            using var issueReport = await CheckReportAsync(ReportDocTypes.MaterialIssue,
                new(issue.Data.BatchNo.ToString()), new PrMaterialIssueReportDataProvider(issues, host.Factory), "issue-before-cutover");
            var issueLine = Assert.Single(issueReport.Tables["Lines"]!.Rows.Cast<DataRow>());
            Assert.Equal((material.ComponentCode, 40m), ((string)issueLine["ICode"], (decimal)issueLine["Qty"]));

            using var originalOutputReport = await CheckReportAsync(ReportDocTypes.DailyProduction,
                new(string.Empty, RecordId: run.Data.Uid), new PrDailyProductionReportDataProvider(outputs, host.Factory), "output-before-cutover");
            var originalOutputLine = Assert.Single(originalOutputReport.Tables["Lines"]!.Rows.Cast<DataRow>());
            Assert.Equal((material.ComponentCode, 30m),
                ((string)originalOutputLine["ICode"], (decimal)originalOutputLine["ConsumeQty"]));
        }
        var changedWorkspace = await issues.GetWorkspaceAsync(order.WorkOrderNo, operation.Uid);
        Assert.True(changedWorkspace.Succeeded, changedWorkspace.Message);
        var changedRequirements = changedWorkspace.Data!.Materials.ToDictionary(line => line.WorkOrderMaterialId);
        Assert.Equal((40m, 0m), (changedRequirements[material.Uid].RequiredQty, changedRequirements[material.Uid].OutstandingQty));
        Assert.Equal((alternateRequired, alternateRequired),
            (changedRequirements[replacement.Uid].RequiredQty, changedRequirements[replacement.Uid].OutstandingQty));
        var backdated = await issues.GetBomPreviewAsync(operation.Uid, 30m, date.AddHours(2));
        Assert.False(backdated.Succeeded);
        Assert.Contains("before the approved material cutover", backdated.Message);

        var alternateStock = new IvBalLoc
        {
            CompanyCode = Company, BranchCode = Branch, ICode = replacementCode, WhCode = "WH01", LocCode = "SITE",
            IStatus = IvItemStatuses.Active, StdQty = sameBalance ? alternateRequired : alternateIssueQty, StdUom = "PCS", LotNo = string.Empty,
            UnitPrice = 3m, PriceEvidence = ProductionLedgerTestFixture.TestPriceEvidence, TransDate = date.AddDays(-1)
        };
        var secondAlternateStock = new IvBalLoc
        {
            CompanyCode = Company, BranchCode = Branch, ICode = replacementCode, WhCode = "WH01", LocCode = "BIN2",
            IStatus = IvItemStatuses.Active, StdQty = alternateIssueQty, StdUom = "PCS", LotNo = string.Empty,
            UnitPrice = 3m, PriceEvidence = ProductionLedgerTestFixture.TestPriceEvidence, TransDate = date.AddDays(-1)
        };
        verify.IvBalLocs.Add(alternateStock);
        if (!sameBalance)
            verify.IvBalLocs.Add(secondAlternateStock);
        await verify.SaveChangesAsync();
        await SeedValueAsync(verify, replacementCode, alternateRequired, 3m);
        if (checkReportsAndDates)
        {
            var futureDraft = await issues.CreateAsync(new ProductionMaterialIssueSaveRequest
            {
                WorkOrderNo = order.WorkOrderNo, WorkOrderOperationId = operation.Uid, SnapshotRevision = revised.SnapshotRevision,
                SnapshotHash = revised.SnapshotHash, ProductionQtyThisIssue = 30m, TrxDateTime = date.Date.AddDays(2), RefNo = "AUTO",
                Lines = [new() { WorkOrderMaterialId = replacement.Uid, IssueQty = alternateIssueQty,
                    Allocations = [new() { FromBalLocId = alternateStock.Id, BaseQty = alternateIssueQty }] }]
            });
            Assert.True(futureDraft.Succeeded, futureDraft.Message);
            var movementCount = await verify.ProductionMaterialMovements.CountAsync();
            var futurePost = await issues.PostAsync([futureDraft.Data!.BatchNo]);
            Assert.False(Assert.Single(futurePost.Data!.Batches).Succeeded);
            Assert.Contains("after the business date", Assert.Single(futurePost.Data.Batches).Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(movementCount, await verify.ProductionMaterialMovements.CountAsync());
            Assert.Equal(alternateIssueQty, await verify.IvBalLocs.AsNoTracking().Where(x => x.Id == alternateStock.Id).Select(x => x.StdQty).SingleAsync());
            var removedFuture = await issues.DeleteAsync([futureDraft.Data.BatchNo]);
            Assert.True(Assert.Single(removedFuture.Data!.Batches).Succeeded);
        }
        var replacementBatches = new List<int>();
        foreach (var (hour, balanceId) in new[] { (13, alternateStock.Id), (14, sameBalance ? alternateStock.Id : secondAlternateStock.Id) })
        {
            var issueRequest = new ProductionMaterialIssueSaveRequest
            {
                WorkOrderNo = order.WorkOrderNo, WorkOrderOperationId = operation.Uid, SnapshotRevision = revised.SnapshotRevision,
                SnapshotHash = revised.SnapshotHash, ProductionQtyThisIssue = 30m, TrxDateTime = date.Date.AddHours(hour), RefNo = "AUTO",
                Lines = [new() { WorkOrderMaterialId = replacement.Uid, IssueQty = alternateIssueQty,
                    Allocations = [new() { FromBalLocId = balanceId, BaseQty = alternateIssueQty }] }]
            };
            var laterIssue = await issues.CreateAsync(issueRequest);
            Assert.True(laterIssue.Succeeded, laterIssue.Message);
            if (hour == 13)
            {
                var overlappingIssue = await issues.CreateAsync(issueRequest);
                Assert.False(overlappingIssue.Succeeded);
                Assert.Contains("existing material issue draft", overlappingIssue.Message);
                if (checkReportsAndDates)
                {
                    var period = new IvPeriodCloseHdr
                    {
                        CompanyCode = Company, BranchCode = Branch, PeriodFrom = date.Date,
                        PeriodTo = new DateTime(2026, 10, 31), Status = IvPeriodCloseStatuses.Closed, RowVersion = [1]
                    };
                    verify.IvPeriodCloseHdrs.Add(period);
                    await verify.SaveChangesAsync();
                    var movementCount = await verify.ProductionMaterialMovements.CountAsync();
                    var closedPost = await issues.PostAsync([laterIssue.Data!.BatchNo]);
                    Assert.False(Assert.Single(closedPost.Data!.Batches).Succeeded);
                    Assert.Contains("closed", Assert.Single(closedPost.Data.Batches).Message, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(movementCount, await verify.ProductionMaterialMovements.CountAsync());
                    Assert.Equal(alternateIssueQty, await verify.IvBalLocs.AsNoTracking().Where(x => x.Id == balanceId).Select(x => x.StdQty).SingleAsync());
                    period.Status = IvPeriodCloseStatuses.Reopened;
                    await verify.SaveChangesAsync();
                }
            }
            var posting = await issues.PostAsync([laterIssue.Data!.BatchNo]);
            var batch = Assert.Single(posting.Data!.Batches);
            Assert.True(batch.Succeeded, batch.Message);
            replacementBatches.Add(laterIssue.Data.BatchNo);
            if (checkReportsAndDates && hour == 13)
            {
                issueRequest.TrxDateTime = date.Date.AddHours(12.5);
                var earlierIssue = await issues.CreateAsync(issueRequest);
                Assert.False(earlierIssue.Succeeded);
                Assert.Contains("precedes an active issue", earlierIssue.Message);
            }
        }

        var crossing = await outputs.CreateAsync(new ProductionOutputCreateRequest
        {
            ProductionDate = date.Date.AddHours(15), WorkOrderOperationId = operation.Uid, GoodQty = 20m,
            CreateRequestId = Guid.NewGuid().ToString("N")
        });
        Assert.True(crossing.Succeeded, crossing.Message);
        var overlappingRun = await outputs.CreateAsync(new ProductionOutputCreateRequest
        {
            ProductionDate = date.Date.AddHours(15), WorkOrderOperationId = operation.Uid, GoodQty = 1m,
            CreateRequestId = Guid.NewGuid().ToString("N")
        });
        Assert.False(overlappingRun.Succeeded);
        Assert.Contains("existing Daily Production draft", overlappingRun.Message);
        var crossingPost = await outputs.PostAsync(crossing.Data!.Uid);
        Assert.True(crossingPost.Succeeded, crossingPost.Message);
        var facts = await verify.ProductionOutputMaterials.AsNoTracking().Where(x => x.ProductionOutputId == crossing.Data.Uid)
            .ToDictionaryAsync(x => x.WorkOrderMaterialId!.Value, x => x.ConsumeQty);
        Assert.Equal(10m, facts[material.Uid]);
        Assert.Equal(10m * alternatePerUnit, facts[replacement.Uid]);
        if (checkReportsAndDates)
        {
            using var crossingReport = await CheckReportAsync(ReportDocTypes.DailyProduction,
                new(string.Empty, RecordId: crossing.Data.Uid), new PrDailyProductionReportDataProvider(outputs, host.Factory), "output-across-cutover");
            var reportedConsumption = crossingReport.Tables["Lines"]!.Rows.Cast<DataRow>()
                .ToDictionary(row => (string)row["ICode"], row => (decimal)row["ConsumeQty"]);
            Assert.Equal(10m, reportedConsumption[material.ComponentCode]);
            Assert.Equal(10m * alternatePerUnit, reportedConsumption[replacementCode]);
        }
        var final = await outputs.CreateAsync(new ProductionOutputCreateRequest
        {
            ProductionDate = date.Date.AddHours(16), WorkOrderOperationId = operation.Uid, GoodQty = 50m,
            CreateRequestId = Guid.NewGuid().ToString("N")
        });
        Assert.True(final.Succeeded, final.Message);
        var finalPost = await outputs.PostAsync(final.Data!.Uid);
        Assert.True(finalPost.Succeeded, finalPost.Message);
        var pools = await verify.ProductionBalLots.AsNoTracking().Where(x => x.WorkOrderId == order.Uid).ToListAsync();
        var finished = pools.Where(x => x.BalanceStage == "FG_STAGING").ToList();
        Assert.Equal((100m, outputValue), (finished.Sum(x => x.BaseQty), finished.Sum(x => x.TotalCost)));
        if (alternateTenths == 10)
            Assert.Equal(260m, materialValue);
        Assert.Equal(25m, (await verify.ProductionConversionCostFacts.AsNoTracking().Where(fact => fact.WorkOrderOperationId == operation.Uid)
            .ToListAsync()).Sum(fact => fact.CostAmount));

        var nextDay = date.Date.AddDays(1);
        var receipts = new ProductionFinishedGoodReceiptService(host.Factory, tenant, access,
            new FixedCurrentDateService(nextDay), new RunningNumberService(),
            new BranchStockTransactionLock(), ProductionLedgerTestFixture.CreateCoordinator(host.Factory),
            new IvStockPostingRepository(), new ProductionStockWriter(new StockMovementRegistry()), new IvInventoryHistoryWriter());
        var receipt = await PostReceiptAsync(date.Date.AddHours(17), finished, outputValue);
        var blockedOutput = await outputs.RollbackAsync(new ProductionOutputRollbackRequest
        {
            OutputId = final.Data.Uid, PostingRequestId = Guid.NewGuid().ToString("N"), Reason = "Check receipt dependency"
        });
        Assert.False(blockedOutput.Succeeded);
        var reversedReceipt = await receipts.RollbackAsync(new(receipt.Id, receipt.RowVersion, Guid.NewGuid(), "Correct substitute receipt"));
        Assert.True(reversedReceipt.Succeeded, reversedReceipt.Message);
        var removedReceiptDraft = await receipts.DeleteAsync(reversedReceipt.Data!.Id, reversedReceipt.Data.RowVersion);
        Assert.True(removedReceiptDraft.Succeeded, removedReceiptDraft.Message);

        var used = await workOrders.GetAsync(order.WorkOrderNo);
        Assert.True(used.Succeeded, used.Message);
        var restoration = new ProductionWorkOrderRestoreMaterialCommand(Guid.NewGuid(), applied.Data.ChangeOrderId,
            used.Data!.RowVersion, "Restore the original after correcting the replacement");
        var blockedRestore = await workOrders.RestoreRemainingMaterialAsync(restoration);
        Assert.False(blockedRestore.Succeeded);

        foreach (var outputId in new[] { final.Data.Uid, crossing.Data.Uid })
        {
            var reversal = await outputs.RollbackAsync(new ProductionOutputRollbackRequest
            {
                OutputId = outputId, PostingRequestId = Guid.NewGuid().ToString("N"), Reason = "Reverse the substitute output"
            });
            Assert.True(reversal.Succeeded, reversal.Message);
            if (checkReportsAndDates && outputId == crossing.Data.Uid)
            {
                using var reversedReport = await CheckReportAsync(ReportDocTypes.DailyProduction,
                    new(string.Empty, RecordId: outputId), new PrDailyProductionReportDataProvider(outputs, host.Factory), "output-after-rollback");
                Assert.Equal(2, reversedReport.Tables["Lines"]!.Rows.Count);
            }
            var deleted = await outputs.DeleteAsync(reversal.Data!.Uid);
            Assert.True(deleted.Succeeded, deleted.Message);
        }

        foreach (var batchNo in replacementBatches.AsEnumerable().Reverse())
        {
            var reversal = await issues.RollbackAsync(new ProductionMaterialIssueRollbackRequest
            {
                InventoryBatchNo = batchNo, PostingRequestId = Guid.NewGuid().ToString("N"), Reason = "Reverse the substitute issue"
            });
            Assert.True(reversal.Succeeded, reversal.Message);
            if (checkReportsAndDates)
            {
                using var reversedIssueReport = await CheckReportAsync(ReportDocTypes.MaterialIssue,
                    new(batchNo.ToString()), new PrMaterialIssueReportDataProvider(issues, host.Factory), $"issue-{batchNo}-after-rollback");
                Assert.Single(reversedIssueReport.Tables["Lines"]!.Rows.Cast<DataRow>());
            }
            var deleted = await issues.DeleteAsync([reversal.Data!.BatchNo]);
            Assert.True(deleted.Succeeded, deleted.Message);
            Assert.True(Assert.Single(deleted.Data!.Batches).Succeeded, Assert.Single(deleted.Data.Batches).Message);
        }

        var corrected = await workOrders.GetAsync(order.WorkOrderNo);
        Assert.True(corrected.Succeeded, corrected.Message);
        restoration = restoration with { ExpectedWorkOrderRowVersion = corrected.Data!.RowVersion };
        var restored = await workOrders.RestoreRemainingMaterialAsync(restoration);
        Assert.True(restored.Succeeded, restored.Message);
        var replayedRestoration = await workOrders.RestoreRemainingMaterialAsync(restoration);
        Assert.True(replayedRestoration.Succeeded, replayedRestoration.Message);
        Assert.Equal(restored.Data, replayedRestoration.Data);
        var workspace = await issues.GetWorkspaceAsync(order.WorkOrderNo, operation.Uid);
        Assert.True(workspace.Succeeded, workspace.Message);
        var requirements = workspace.Data!.Materials.ToDictionary(line => line.WorkOrderMaterialId, line => line.RequiredQty);
        Assert.Equal(100m, requirements[material.Uid]);
        Assert.Equal(0m, requirements[replacement.Uid]);
        if (checkReportsAndDates)
        {
            using var restoredReport = await CheckReportAsync(ReportDocTypes.WorkOrder,
                new(order.WorkOrderNo), new PrWorkOrderReportDataProvider(workOrders, host.Factory), "work-order-after-restore");
            var reportedRequirements = restoredReport.Tables["Lines"]!.Rows.Cast<DataRow>()
                .ToDictionary(row => (string)row["ICode"], row => (decimal)row["RequiredQty"]);
            Assert.Equal(100m, reportedRequirements[material.ComponentCode]);
            Assert.Equal(0m, reportedRequirements[replacementCode]);
        }

        var reissued = await issues.CreateAsync(new ProductionMaterialIssueSaveRequest
        {
            WorkOrderNo = order.WorkOrderNo, WorkOrderOperationId = operation.Uid, SnapshotRevision = workspace.Data.SnapshotRevision,
            SnapshotHash = workspace.Data.SnapshotHash, ProductionQtyThisIssue = 60m, TrxDateTime = nextDay.AddHours(1), RefNo = "AUTO",
            Lines = [new() { WorkOrderMaterialId = material.Uid, IssueQty = 60m,
                Allocations = [new() { FromBalLocId = stockId, BaseQty = 60m }] }]
        });
        Assert.True(reissued.Succeeded, reissued.Message);
        var repostedIssue = await issues.PostAsync([reissued.Data!.BatchNo]);
        Assert.True(repostedIssue.Succeeded, repostedIssue.Message);
        var reissuedBatch = Assert.Single(repostedIssue.Data!.Batches);
        Assert.True(reissuedBatch.Succeeded, reissuedBatch.Message);
        var correctedRun = await outputs.CreateAsync(new ProductionOutputCreateRequest
        {
            ProductionDate = nextDay.AddHours(2), WorkOrderOperationId = operation.Uid, GoodQty = 70m,
            CreateRequestId = Guid.NewGuid().ToString("N")
        });
        Assert.True(correctedRun.Succeeded, correctedRun.Message);
        var postedCorrection = await outputs.PostAsync(correctedRun.Data!.Uid);
        Assert.True(postedCorrection.Succeeded, postedCorrection.Message);
        var correctedPools = await verify.ProductionBalLots.AsNoTracking().Where(x => x.WorkOrderId == order.Uid
            && x.BalanceStage == "FG_STAGING" && x.BaseQty > 0m).ToListAsync();
        await PostReceiptAsync(nextDay.AddHours(3), correctedPools, 225m);
        Assert.False(await verify.ProductionBalLots.AnyAsync(x => x.WorkOrderId == order.Uid && (x.BaseQty != 0m || x.TotalCost != 0m)));
        var ready = await workOrders.GetAsync(order.WorkOrderNo);
        Assert.True(ready.Succeeded, ready.Message);
        var completed = await workOrders.CompleteAsync(new() { WorkOrderNo = order.WorkOrderNo, RowVersion = ready.Data!.RowVersion });
        Assert.True(completed.Succeeded, completed.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Completed, completed.Data!.Status);

        async Task<DataSet> CheckReportAsync(string docType, ReportDocumentKey key, IReportDataProvider provider, string proofName)
        {
            Assert.True(ReportRegistry.TryResolve(ReportModules.Production, docType, out var descriptor));
            var reportRequest = new ReportDataRequest
            {
                Descriptor = descriptor, Actor = new ReportAuthorizedActor(1, "TEST", Company, Branch), Key = key
            };
            var serviceResult = await provider.LoadAsync(reportRequest);
            Assert.True(serviceResult.Succeeded, serviceResult.ErrorMessage);
            using var serviceData = serviceResult.DataSet!;
            var viewResult = await new SqlViewReportDataLoader(host.Factory).TryLoadFromViewAsync(reportRequest);
            Assert.True(viewResult?.Succeeded, viewResult?.ErrorMessage);
            var viewData = viewResult!.DataSet!;
            ProductionReportDataConsistency.Verify(descriptor, serviceData, viewData);

            using var changedView = viewData.Copy();
            changedView.Tables["Lines"]!.Columns["ICode"]!.ReadOnly = false;
            changedView.Tables["Lines"]!.Rows[0]["ICode"] = "INCORRECT";
            Assert.Throws<InvalidDataException>(() => ProductionReportDataConsistency.Verify(descriptor, serviceData, changedView));

            var templatePath = Path.Combine(RepositoryRoot(), "ErpWeb", "Reports", "Production", docType, $"{docType}.repx");
            var template = new ResolvedReportTemplate(ReportModules.Production, docType, docType, false, null, templatePath);
            var renderer = new DevExpressReportRenderService();
            foreach (var (name, source) in new[] { ("view", viewData), ("fallback", serviceData) })
            {
                using var renderData = source.Copy();
                var pdf = await renderer.RenderPdfAsync(template, renderData, "Lines");
                Assert.Equal("%PDF-", Encoding.ASCII.GetString(pdf.PdfBytes, 0, 5));
                var proofDirectory = Environment.GetEnvironmentVariable("WINCOM_REPORT_PROOF_DIR");
                if (!string.IsNullOrWhiteSpace(proofDirectory))
                {
                    Directory.CreateDirectory(proofDirectory);
                    await File.WriteAllBytesAsync(Path.Combine(proofDirectory, $"{proofName}-{name}.pdf"), pdf.PdfBytes);
                }
            }
            return viewData;
        }

        static string RepositoryRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ErpWeb.slnx")))
                directory = directory.Parent;
            return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
        }

        async Task SeedValueAsync(AppDbContext db, string itemCode, decimal qty, decimal unitCost)
        {
            if (costMethod == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, itemCode, [new(qty, unitCost, date.AddDays(-1))],
                    company: Company, branch: Branch, baseUom: "PCS");
            else
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, itemCode, qty, unitCost, costMethod, Company, Branch);
            if (costMethod == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, itemCode, unitCost, company: Company, branch: Branch);
        }

        async Task<FinishedGoodReceiptDocument> PostReceiptAsync(DateTime receiptDate,
            IReadOnlyCollection<ProductionBalLot> staging, decimal expectedValue)
        {
            var saved = await receipts.SaveAsync(new FinishedGoodReceiptSaveRequest
            {
                WorkOrderId = order.Uid, EffectiveDate = receiptDate,
                Lines = staging.Where(lot => lot.Qty > 0m).Select(lot => new FinishedGoodReceiptLineInput
                    { ProductionBalLotId = lot.Uid, Quantity = lot.Qty, Warehouse = "WH01", Location = "SITE" }).ToList()
            });
            Assert.True(saved.Succeeded, saved.Message);
            var posted = await receipts.PostAsync(new(saved.Data!.Id, saved.Data.RowVersion, Guid.NewGuid()));
            Assert.True(posted.Succeeded, posted.Message);
            Assert.Equal(expectedValue, posted.Data!.Lines.Sum(line => line.TotalValue));
            var receiptId = posted.Data.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var valuation = await verify.StockValuationFacts.AsNoTracking().Where(fact => fact.CompanyCode == Company
                && fact.BranchCode == Branch && fact.SourceDocumentType == ProductionDocumentTypes.FinishedGoodReceipt
                && fact.SourceDocumentId == receiptId && fact.InventoryHistoryId.HasValue && fact.Direction == 1).ToListAsync();
            Assert.NotEmpty(valuation);
            Assert.All(valuation, fact => Assert.Equal(costMethod, fact.CostMethod));
            Assert.Equal(100m, valuation.Sum(fact => fact.BaseQty));
            if (costMethod == StockCostMethods.Standard)
            {
                Assert.Equal(300m, valuation.Sum(fact => fact.CostAmount));
                var postingIds = valuation.Select(fact => fact.StockPostingId).ToArray();
                var variances = await verify.ProductionStandardCostVariances.AsNoTracking()
                    .Where(variance => postingIds.Contains(variance.StockPostingId)).ToListAsync();
                Assert.Equal(expectedValue - 300m, variances.Sum(variance => variance.VarianceAmount));
            }
            else
                Assert.Equal(expectedValue, valuation.Sum(fact => fact.CostAmount));
            return posted.Data;
        }
    }
}
