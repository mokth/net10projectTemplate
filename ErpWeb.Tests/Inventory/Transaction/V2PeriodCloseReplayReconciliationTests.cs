using ErpWeb.Core.Costing;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Model.Repositories.Purchase;
using ErpWeb.Tests.Procurement.Transaction;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Data.Common;

namespace ErpWeb.Tests.Inventory.Transaction;

/// <summary>
/// End-to-end V2 period close, reopen, backdated replay, negative historical stock guard,
/// snapshot revisioning, and reclose/carry-forward tests across Inventory and Production.
/// </summary>
[Trait(TestCategories.Name, TestCategories.Inventory)]
[Trait(TestCategories.Name, TestCategories.InventoryPeriodClose)]
public sealed class V2PeriodCloseReplayReconciliationTests : IAsyncLifetime
{
    private static readonly DateTime AugFrom = new(2026, 8, 1);
    private static readonly DateTime AugTo = new(2026, 8, 31);
    private static readonly DateTime SepFrom = new(2026, 9, 1);
    private static readonly DateTime SepTo = new(2026, 9, 30);
    private static readonly DateTime TodayOct = new(2026, 10, 15);

    private readonly SqliteConnection _connection;
    private IDbContextFactory<AppDbContext> _factory;

    public V2PeriodCloseReplayReconciliationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _factory = InventoryLedgerTestFixture.CreateSqliteFactory(_connection);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    public async Task InitializeAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        await InventoryLedgerTestFixture.SeedCompanyAsync(db);
        db.IvWarehouses.Add(new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", IsActive = true });
        db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true });
        db.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true });
        db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
        db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "ACTIVE", IsActive = true });
        db.IvStockMasters.AddRange(
            new IvStockMaster
            {
                CompanyCode = "DEMO", ICode = "WAC-PC", IDesc = "WAC Period Close Item",
                IClassCode = "RAW", StdUom = "EA", StockControl = true, LotControl = false,
                IsActive = true, PurchasePrice = 10m
            },
            new IvStockMaster
            {
                CompanyCode = "DEMO", ICode = "FIFO-PC", IDesc = "FIFO Period Close Item",
                IClassCode = "RAW", StdUom = "EA", StockControl = true, LotControl = false,
                IsActive = true, PurchasePrice = 10m
            },
            new IvStockMaster
            {
                CompanyCode = "DEMO", ICode = "STD-PC", IDesc = "Standard Period Close Item",
                IClassCode = "RAW", StdUom = "EA", StockControl = true, LotControl = false,
                IsActive = true, PurchasePrice = 10m
            });
        await db.SaveChangesAsync();
        await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task Inventory_value_refuses_unproven_cross_epoch_totals()
    {
        await SeedUnresolvedCrossEpochAsync();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var service = new IvStockSummaryService(new IvStockInquiryRepository(_factory),
            InventoryTenantTestHelper.CreateTenantContext(), access.Object,
            new StockValuationReportService(_factory, new InventoryAsOfStockService()));
        var query = new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = SepTo };

        var search = await service.SearchAsync(MenuCodes.InventoryStockValue, query);
        Assert.False(search.Succeeded);
        Assert.Contains("epoch", search.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False((await service.GetSummaryAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        Assert.False((await service.ExportRowsAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
    }

    [Fact]
    public async Task Stock_as_of_query_refuses_unproven_cross_epoch_totals()
    {
        await SeedUnresolvedCrossEpochAsync();
        var service = new StockValuationQueryService(_factory, InventoryTenantTestHelper.CreateTenantContext());
        var error = await Assert.ThrowsAsync<StockLedgerException>(() => service.GetAsOfAsync(SepTo));
        Assert.Contains("epoch", error.Error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(StockLedgerEpochStatuses.Prepared, true)]
    [InlineData(StockLedgerEpochStatuses.Prepared, false)]
    [InlineData(StockLedgerEpochStatuses.Retired, false)]
    public async Task Inactive_epoch_with_sealed_facts_cannot_contaminate_valuation_or_close(
        string inactiveStatus, bool activeHasFacts)
    {
        await SeedUnresolvedCrossEpochAsync(activeHasFacts);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var old = await db.StockLedgerEpochs.SingleAsync(x => x.Status == StockLedgerEpochStatuses.Retired);
            old.Status = inactiveStatus;
            await db.SaveChangesAsync();
        }

        var queryService = new StockValuationQueryService(_factory, InventoryTenantTestHelper.CreateTenantContext());
        var error = await Assert.ThrowsAsync<StockLedgerException>(() => queryService.GetAsOfAsync(SepTo));
        Assert.Contains("epoch", error.Error.Message, StringComparison.OrdinalIgnoreCase);

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var health = await new CostingDiagnosticService(_factory, tenant, access.Object)
            .SearchAsync(new CostingHealthQuery("WAC-PC"));
        Assert.Equal(CostingEpochCoverage.UnresolvedCrossEpoch, health.EpochCoverage);
        var traceService = new CostingTraceService(_factory, tenant, access.Object);
        var trace = await traceService.GetItemTimelineAsync(new CostingTraceQuery("WAC-PC"));
        Assert.Equal(CostingEpochCoverage.UnresolvedCrossEpoch, trace.EpochCoverage);
        Assert.Empty(trace.Lines);
        var impact = await traceService.GetBackdateImpactAsync("WAC-PC", SepFrom);
        Assert.Contains("epoch", impact.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(impact.Blockers);
        var plan = await new CostingStateRepairPlanner(_factory, tenant, access.Object)
            .PlanAsync("WAC-PC", StockCostMethods.MovingAverage, null);
        Assert.False(plan.CanRepair);
        Assert.Contains("epoch", plan.BlockingReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var repair = await new CostingStateRepairService(_factory, tenant, access.Object, new BranchStockTransactionLock())
            .ExecuteAsync("WAC-PC", StockCostMethods.MovingAverage, plan.PreviewHash, "Verify inactive ledger refusal");
        Assert.False(repair.Succeeded);
        long samplePostingId;
        await using (var lookup = await _factory.CreateDbContextAsync())
            samplePostingId = await lookup.StockPostings.AsNoTracking()
                .Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.PostingRole == "PRIMARY" && x.SealedAtUtc != null)
                .OrderBy(x => x.Id)
                .Select(x => x.Id)
                .FirstAsync();
        var postingPlanner = new CostingRepairPlanner(
            _factory, tenant, access.Object, new CostingRepairOwnershipResolver(_factory, tenant), []);
        var postingPlan = await postingPlanner.PlanAsync(samplePostingId);
        Assert.False(postingPlan.CanRepair);
        Assert.Contains("epoch", postingPlan.BlockingReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var service = new IvStockSummaryService(new IvStockInquiryRepository(_factory),
            tenant, access.Object,
            new StockValuationReportService(_factory, new InventoryAsOfStockService()));
        var query = new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = SepTo };
        Assert.False((await service.SearchAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        Assert.False((await service.GetSummaryAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        Assert.False((await service.ExportRowsAsync(MenuCodes.InventoryStockValue, query)).Succeeded);

        var closed = await CreatePeriodCloseService(TodayOct).CloseAsync(
            new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.False(closed.Succeeded);
        Assert.Contains("epoch", closed.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Empty(await check.IvPeriodCloseHdrs.ToArrayAsync());
        Assert.Empty(await check.StockValuationPeriodSnapshotHdrs.ToArrayAsync());
        Assert.Empty(await check.CostingRepairCases.ToArrayAsync());
        var state = await check.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
        Assert.Equal(activeHasFacts ? (10m, 100m) : (5m, 50m), (state.OnHandBaseQty, state.InventoryValue));
    }

    [Theory]
    [InlineData(StockLedgerEpochStatuses.Retired)]
    [InlineData(StockLedgerEpochStatuses.Prepared)]
    public async Task No_active_epoch_with_sealed_inactive_facts_cannot_close_or_report_valuation(
        string inactiveStatus)
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 10), 5m, 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var epoch = await db.StockLedgerEpochs.SingleAsync(x => x.Status == StockLedgerEpochStatuses.Active);
            var invoice = new SaInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-NOACTIVE", DoNo = "INV-NOACTIVE",
                CustCode = "CUST-1", InvDate = SepFrom, Status = "POSTED", CurrRate = 1m
            };
            invoice.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-NOACTIVE", Line = 1,
                ICode = "WAC-PC", Qty = 2m, StdQty = 2m, StdUom = "EA", StockControl = true,
                LinkDo = false, DoNo = string.Empty, SoNo = string.Empty, NetAmount = 20m, LocalAmount = 20m
            });
            invoice.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-NOACTIVE", Line = 2,
                ICode = "SERVICE", Qty = 1m, StdQty = 1m, StdUom = "EA", StockControl = false,
                LinkDo = false, DoNo = string.Empty, SoNo = string.Empty, NetAmount = 8m, LocalAmount = 8m
            });
            db.SaInvoices.Add(invoice);
            var posting = new StockPosting
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                PostingSequence = await db.StockPostings.MaxAsync(x => x.PostingSequence) + 1,
                RequestId = Guid.NewGuid(), CommandType = "SA_INVOICE", RequestFingerprint = new string('E', 64),
                SourceModule = "SALES", SourceDocumentType = "SA_INVOICE", SourceDocumentId = "INV-NOACTIVE",
                SourceDocumentNo = "INV-NOACTIVE", DocumentRevision = 1, PostingRole = "PRIMARY",
                SourceSnapshotJson = "{}", SourceSnapshotHash = new string('F', 64),
                EffectiveAt = SepFrom, BusinessDate = SepFrom, PeriodKey = "2026-09",
                PostedAtUtc = DateTime.UtcNow, PostedBy = "tester", SealedAtUtc = DateTime.UtcNow
            };
            db.StockPostings.Add(posting);
            await db.SaveChangesAsync();
            db.StockValuationFacts.Add(new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                StockPostingId = posting.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                SourceDocumentType = "SA_INVOICE", SourceDocumentId = "INV-NOACTIVE", SourceDocumentNo = "INV-NOACTIVE",
                SourceDocumentLine = "1", EffectiveAt = SepFrom, BusinessDate = SepFrom, PeriodKey = "2026-09",
                ItemCode = "WAC-PC", BaseUom = "EA", MovementCode = "SA_INVOICE", Direction = -1, BaseQty = 2m,
                CostMethod = StockCostMethods.MovingAverage, UnitCost = 3m, CostAmount = 6m, BaseCostAmount = 6m,
                ValuationSource = StockValuationSources.MovingAverage, ValuationStatus = StockValuationStatuses.Valued,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "tester"
            });
            epoch.Status = inactiveStatus;
            await db.SaveChangesAsync();
        }

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var queryService = new StockValuationQueryService(_factory, tenant);
        var error = await Assert.ThrowsAsync<StockLedgerException>(() => queryService.GetAsOfAsync(SepTo));
        Assert.Contains("epoch", error.Error.Message, StringComparison.OrdinalIgnoreCase);

        var summary = new IvStockSummaryService(new IvStockInquiryRepository(_factory),
            tenant, access.Object, new StockValuationReportService(_factory, new InventoryAsOfStockService()));
        var query = new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = SepTo };
        Assert.False((await summary.SearchAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        Assert.False((await summary.GetSummaryAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        Assert.False((await summary.ExportRowsAsync(MenuCodes.InventoryStockValue, query)).Succeeded);

        var invoiceCogs = await queryService.GetInvoiceCogsAsync("INV-NOACTIVE");
        Assert.False(invoiceCogs.IsFullyResolved);
        Assert.Equal(0m, invoiceCogs.TotalCogs);
        Assert.False(Assert.Single(invoiceCogs.Lines).IsResolved);

        var profit = await new SalesGrossProfitInquiryService(_factory, tenant)
            .SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = "INV-NOACTIVE" });
        var stockLine = Assert.Single(profit.Rows, x => x.InvoiceLine == 1);
        Assert.False(stockLine.CogsResolved);
        Assert.Null(stockLine.Cogs);
        Assert.Null(stockLine.GrossProfit);
        Assert.True(Assert.Single(profit.Rows, x => x.InvoiceLine == 2).CogsResolved);

        var diagnostics = new CostingDiagnosticService(_factory, tenant, access.Object);
        var proof = await diagnostics.ProveInvoiceCogsAsync("INV-NOACTIVE");
        Assert.False(proof.IsFullyProven);
        Assert.Contains("epoch", proof.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(proof.Lines);

        var readiness = await diagnostics.CheckReplayReadinessAsync();
        Assert.False(readiness.IsReadyForReplay);
        Assert.Contains(readiness.Findings, x => x.Code == ReplayPreflightFindingCodes.NoActiveEpoch);
        Assert.Contains(readiness.Findings, x => x.Code == ReplayPreflightFindingCodes.UnresolvedCrossEpoch);

        var closed = await CreatePeriodCloseService(TodayOct).CloseAsync(
            new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.False(closed.Succeeded);
        Assert.Contains("epoch", closed.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        await using var check = await _factory.CreateDbContextAsync();
        Assert.Empty(await check.IvPeriodCloseHdrs.ToArrayAsync());
        Assert.Empty(await check.StockPeriodSnapshotHdrs.ToArrayAsync());
        Assert.Empty(await check.StockValuationPeriodSnapshotHdrs.ToArrayAsync());
        var state = await check.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
        Assert.Equal((5m, 50m), (state.OnHandBaseQty, state.InventoryValue));
    }

    [Fact]
    public async Task Closed_report_withholds_values_when_sole_active_epoch_is_retired()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 10), 5m, 10m);
        var close = CreatePeriodCloseService(TodayOct);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closed.Succeeded, closed.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var epoch = await db.StockLedgerEpochs.SingleAsync(x => x.Status == StockLedgerEpochStatuses.Active);
            epoch.Status = StockLedgerEpochStatuses.Retired;
            await db.SaveChangesAsync();
        }

        var result = await close.GetAsync(closed.Id);
        Assert.True(result.Succeeded, result.ErrorMessage);
        var header = result.Document!.Header;
        Assert.False(header.HasAuthoritativeValuation);
        Assert.Null(header.TotalOpeningValue);
        Assert.Null(header.TotalInValue);
        Assert.Null(header.TotalOutValue);
        Assert.Null(header.TotalAdjustmentValue);
        Assert.Null(header.TotalClosingValue);
        Assert.Null(header.LastReopenClosingValue);
        var docLine = Assert.Single(result.Document.Lines);
        Assert.Equal(5m, docLine.ClosingQty);
        Assert.Null(docLine.UnitPrice);
        Assert.Null(docLine.ClosingValue);

        var inquiry = await close.InquiryAsync(closed.Id);
        Assert.True(inquiry.Succeeded, inquiry.ErrorMessage);
        Assert.False(inquiry.InquiryPage!.Header.HasAuthoritativeValuation);
        Assert.Null(inquiry.InquiryPage.Header.TotalClosingValue);
        var inqLine = Assert.Single(inquiry.InquiryPage.Lines);
        Assert.Equal(5m, inqLine.ClosingQty);
        Assert.Null(inqLine.UnitPrice);
        Assert.Null(inqLine.ClosingValue);
    }

    [Fact]
    public async Task Period_close_refuses_multiple_active_epochs_without_throwing()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 10), 5m, 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("DROP INDEX IF EXISTS \"UQ_StockLedgerEpoch_ActiveBranch\";");
            db.StockLedgerEpochs.Add(new StockLedgerEpoch
            {
                CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = SepFrom,
                Version = 2, Status = StockLedgerEpochStatuses.Active,
                MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('C', 64),
                ActivatedAtUtc = DateTime.UtcNow, ActivatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }

        var close = CreatePeriodCloseService(TodayOct);
        var result = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.False(result.Succeeded);
        Assert.Contains("epoch", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var readiness = await new CostingDiagnosticService(
            _factory, InventoryTenantTestHelper.CreateTenantContext(), access.Object).CheckReplayReadinessAsync();
        Assert.False(readiness.IsReadyForReplay);
        Assert.Contains(readiness.Findings, x => x.Code == ReplayPreflightFindingCodes.NoActiveEpoch);
        Assert.Contains(readiness.Findings, x => x.Code == ReplayPreflightFindingCodes.UnresolvedCrossEpoch);

        await using var check = await _factory.CreateDbContextAsync();
        Assert.Empty(await check.IvPeriodCloseHdrs.ToArrayAsync());
        Assert.Empty(await check.StockPeriodSnapshotHdrs.ToArrayAsync());
        Assert.Empty(await check.StockValuationPeriodSnapshotHdrs.ToArrayAsync());
    }

    [Fact]
    public async Task Legacy_branch_without_active_epoch_and_without_sealed_facts_still_closes()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var epoch = await db.StockLedgerEpochs.SingleAsync(x => x.Status == StockLedgerEpochStatuses.Active);
            epoch.Status = StockLedgerEpochStatuses.Retired;
            await db.SaveChangesAsync();
        }

        var close = CreatePeriodCloseService(TodayOct);
        var result = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(result.Succeeded, result.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.IvPeriodCloseHdrs.Where(h => h.Id == result.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(h => h.TotalOpeningValue, 999m));
        }
        var legacyHeader = Assert.Single((await close.ListAsync()).ListPage!.Headers, h => h.Id == result.Id);
        Assert.False(legacyHeader.HasAuthoritativeValuation);
        Assert.Null(legacyHeader.TotalAdjustmentValue);
        Assert.Equal(999m, legacyHeader.TotalOpeningValue);

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var readiness = await new CostingDiagnosticService(
            _factory, InventoryTenantTestHelper.CreateTenantContext(), access.Object).CheckReplayReadinessAsync();
        Assert.False(readiness.IsReadyForReplay);
        Assert.Contains(readiness.Findings, x => x.Code == ReplayPreflightFindingCodes.NoActiveEpoch);
        Assert.DoesNotContain(readiness.Findings, x => x.Code == ReplayPreflightFindingCodes.UnresolvedCrossEpoch);
    }

    [Fact]
    public async Task Closed_report_withholds_a_previously_saved_cross_epoch_snapshot()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 10), 5m, 10m);
        var close = CreatePeriodCloseService(TodayOct);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closed.Succeeded, closed.ErrorMessage);

        // The historical snapshot was valid when closed. A later epoch with additional
        // sealed facts makes the relationship ambiguous and its values must be hidden.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var old = await db.StockLedgerEpochs.SingleAsync(x => x.Status == StockLedgerEpochStatuses.Active);
            old.Status = StockLedgerEpochStatuses.Retired;
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
        }
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 10, 5), 5m, 10m);

        var result = await close.GetAsync(closed.Id);
        Assert.True(result.Succeeded, result.ErrorMessage);
        var header = result.Document!.Header;
        Assert.False(header.HasAuthoritativeValuation);
        Assert.Null(header.TotalOpeningValue);
        Assert.Null(header.TotalInValue);
        Assert.Null(header.TotalOutValue);
        Assert.Null(header.TotalAdjustmentValue);
        Assert.Null(header.TotalClosingValue);
        Assert.Null(header.LastReopenClosingValue);
        var docLine = Assert.Single(result.Document.Lines);
        Assert.Equal(5m, docLine.ClosingQty);
        Assert.Null(docLine.UnitPrice);
        Assert.Null(docLine.ClosingValue);

        var inquiry = await close.InquiryAsync(closed.Id);
        Assert.True(inquiry.Succeeded, inquiry.ErrorMessage);
        Assert.False(inquiry.InquiryPage!.Header.HasAuthoritativeValuation);
        Assert.Null(inquiry.InquiryPage.Header.TotalClosingValue);
        var inqLine = Assert.Single(inquiry.InquiryPage.Lines);
        Assert.Equal(5m, inqLine.ClosingQty);
        Assert.Null(inqLine.UnitPrice);
        Assert.Null(inqLine.ClosingValue);
    }

    [Fact]
    public async Task Valuation_report_ignores_sealed_snapshot_from_inactive_epoch()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 10), 5m, 10m);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var retired = new StockLedgerEpoch
            {
                CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = SepFrom,
                Version = 2, Status = StockLedgerEpochStatuses.Retired,
                MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('R', 64),
                ActivatedAtUtc = DateTime.UtcNow.AddDays(-2), ActivatedBy = "TEST"
            };
            db.StockLedgerEpochs.Add(retired);
            await db.SaveChangesAsync();

            var retiredSnapshot = new StockValuationPeriodSnapshotHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = retired.Id,
                PeriodKey = "2026-09", Revision = 9, PostingSequenceWatermark = 999,
                ValuationStatus = "SEALED", CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST",
                Lines =
                [
                    new StockValuationPeriodSnapshotLine
                    {
                        ItemCode = "WAC-PC", BaseUom = "EA", CostMethod = StockCostMethods.MovingAverage,
                        OpeningQty = 0m, OpeningValue = 0m, InQty = 99m, InValue = 990m,
                        OutQty = 0m, OutValue = 0m, AdjustmentQty = 0m, AdjustmentValue = 0m,
                        ClosingQty = 99m, ClosingValue = 990m
                    }
                ]
            };
            retiredSnapshot.SourceDataHash = StockValuationSnapshotBuilder.ComputeBoundSourceDataHash(
                retiredSnapshot, SepFrom, SepTo);
            db.StockValuationPeriodSnapshotHdrs.Add(retiredSnapshot);
            await db.SaveChangesAsync();
        }

        var report = new StockValuationReportService(_factory, new InventoryAsOfStockService());
        var query = new IvStockSummaryQuery { AsOfDate = SepTo, GroupBy = IvStockSummaryGroupBys.Item, Take = 50 };
        var search = await report.SearchAsync("DEMO", "HQ", query);
        var row = Assert.Single(search.Rows, x => x.ICode == "WAC-PC");
        Assert.Equal(5m, row.TotalQty);
        Assert.Equal(50m, row.InventoryValue);
        Assert.Equal("RESOLVED", row.ValuationStatus);

        var summary = await report.SummariseAsync("DEMO", "HQ", query);
        Assert.Equal(5m, summary.TotalQty);
        Assert.Equal(50m, summary.TotalValue);
        Assert.Equal(0, summary.UnresolvedCount);

        var exported = await report.ExportAsync("DEMO", "HQ", query);
        var exportRow = Assert.Single(exported.Rows, x => x.ICode == "WAC-PC");
        Assert.Equal(5m, exportRow.TotalQty);
        Assert.Equal(50m, exportRow.InventoryValue);

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var summaryService = new IvStockSummaryService(
            new Mock<IIvStockInquiryRepository>().Object,
            InventoryTenantTestHelper.CreateTenantContext(),
            access.Object,
            report);
        var uiSummary = await summaryService.GetSummaryAsync(MenuCodes.InventoryStockValue, query);
        Assert.True(uiSummary.Succeeded);
        Assert.Equal(50m, uiSummary.Data!.TotalValue);
    }

    [Fact]
    public async Task Valuation_report_ignores_orphaned_retired_snapshot_without_active_epoch()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var epoch = await db.StockLedgerEpochs.SingleAsync(x => x.Status == StockLedgerEpochStatuses.Active);
            epoch.Status = StockLedgerEpochStatuses.Retired;
            await db.SaveChangesAsync();

            var retiredSnapshot = new StockValuationPeriodSnapshotHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                PeriodKey = "2026-09", Revision = 1, PostingSequenceWatermark = 10,
                ValuationStatus = "SEALED", CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST",
                Lines =
                [
                    new StockValuationPeriodSnapshotLine
                    {
                        ItemCode = "WAC-PC", BaseUom = "EA", CostMethod = StockCostMethods.MovingAverage,
                        OpeningQty = 0m, OpeningValue = 0m, InQty = 99m, InValue = 990m,
                        OutQty = 0m, OutValue = 0m, AdjustmentQty = 0m, AdjustmentValue = 0m,
                        ClosingQty = 99m, ClosingValue = 990m
                    }
                ]
            };
            retiredSnapshot.SourceDataHash = StockValuationSnapshotBuilder.ComputeBoundSourceDataHash(
                retiredSnapshot, SepFrom, SepTo);
            db.StockValuationPeriodSnapshotHdrs.Add(retiredSnapshot);
            await db.SaveChangesAsync();
        }

        var report = new StockValuationReportService(_factory, new InventoryAsOfStockService());
        var query = new IvStockSummaryQuery { AsOfDate = SepTo, GroupBy = IvStockSummaryGroupBys.Item, Take = 50 };
        var search = await report.SearchAsync("DEMO", "HQ", query);
        Assert.Empty(search.Rows);
        var summary = await report.SummariseAsync("DEMO", "HQ", query);
        Assert.Equal(0m, summary.TotalQty);
        Assert.Equal(0m, summary.TotalValue);
    }

    [Fact]
    public async Task Period_close_refuses_unproven_cross_epoch_totals_atomically()
    {
        await SeedUnresolvedCrossEpochAsync();
        var close = CreatePeriodCloseService(TodayOct);
        var result = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });

        Assert.False(result.Succeeded);
        Assert.Contains("epoch", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.IvPeriodCloseHdrs.ToArrayAsync());
        Assert.Empty(await db.StockPeriodSnapshotHdrs.ToArrayAsync());
        Assert.Empty(await db.StockValuationPeriodSnapshotHdrs.ToArrayAsync());
        var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
        Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
    }

    [Fact]
    public Task Empty_retired_epoch_does_not_block_active_valuation_or_close() =>
        ExerciseEmptyInactiveEpochAsync(StockLedgerEpochStatuses.Retired);

    [Fact]
    public Task Empty_prepared_epoch_does_not_block_active_valuation_or_close() =>
        ExerciseEmptyInactiveEpochAsync(StockLedgerEpochStatuses.Prepared);

    private async Task ExerciseEmptyInactiveEpochAsync(string inactiveStatus)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            db.StockLedgerEpochs.Add(new StockLedgerEpoch
            {
                CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = AugFrom,
                Status = inactiveStatus, Version = 2, MigrationBatchId = Guid.NewGuid(),
                ReconciliationManifestHash = new string('B', 64), ActivatedAtUtc = DateTime.UtcNow, ActivatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 10), 5m, 10m);
        var report = new StockValuationReportService(_factory, new InventoryAsOfStockService());
        var page = await report.SearchAsync("DEMO", "HQ", new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = SepTo });
        var row = Assert.Single(page.Rows);
        Assert.Equal((5m, 50m, "RESOLVED"), (row.TotalQty, row.InventoryValue, row.ValuationStatus));

        var closed = await CreatePeriodCloseService(TodayOct).CloseAsync(
            new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        await using var check = await _factory.CreateDbContextAsync();
        var snapshot = await check.StockValuationPeriodSnapshotHdrs.Include(x => x.Lines).SingleAsync();
        var line = Assert.Single(snapshot.Lines, x => x.ItemCode == "WAC-PC");
        Assert.Equal((5m, 50m), (line.ClosingQty, line.ClosingValue));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_cross_epoch_valuation_and_competing_closes_refuse_atomically()
    {
        await PrepareSqlScratchAsync();
        await SeedUnresolvedCrossEpochAsync();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var replayFindings = await ReadSqlReplayPreflightFindingsAsync();
        Assert.Contains(replayFindings, finding => finding == ("DEMO", "HQ", "UNRESOLVED_CROSS_EPOCH"));
        var replayReadiness = await new CostingDiagnosticService(_factory,
            InventoryTenantTestHelper.CreateTenantContext(), access.Object).CheckReplayReadinessAsync();
        Assert.False(replayReadiness.IsReadyForReplay);
        Assert.Contains(replayReadiness.Findings, finding => finding.Code == ReplayPreflightFindingCodes.UnresolvedCrossEpoch);
        var service = new IvStockSummaryService(new IvStockInquiryRepository(_factory),
            InventoryTenantTestHelper.CreateTenantContext(), access.Object,
            new StockValuationReportService(_factory, new InventoryAsOfStockService()));
        var query = new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = SepTo };
        Assert.False((await service.SearchAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        Assert.False((await service.GetSummaryAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        Assert.False((await service.ExportRowsAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        var queryService = new StockValuationQueryService(_factory, InventoryTenantTestHelper.CreateTenantContext());
        await Assert.ThrowsAsync<StockLedgerException>(() => queryService.GetAsOfAsync(SepTo));

        var close = CreatePeriodCloseService(TodayOct);
        var results = await Task.WhenAll(
            close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo }),
            close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo }));
        Assert.All(results, result =>
        {
            Assert.False(result.Succeeded);
            Assert.Contains("epoch", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        });
        await using (var change = await _factory.CreateDbContextAsync())
        {
            var old = await change.StockLedgerEpochs.SingleAsync(x => x.Status == StockLedgerEpochStatuses.Retired);
            old.Status = StockLedgerEpochStatuses.Prepared;
            await change.SaveChangesAsync();

            // Synthetic historical sales evidence deliberately belongs to the inactive epoch.
            var invoice = new SaInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-EPOCH", DoNo = "INV-EPOCH",
                CustCode = "CUST-1", InvDate = SepFrom, Status = "POSTED", CurrRate = 1m
            };
            invoice.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-EPOCH", Line = 1,
                ICode = "WAC-PC", Qty = 2m, StdQty = 2m, StdUom = "EA", StockControl = true,
                LinkDo = false, DoNo = string.Empty, SoNo = string.Empty, NetAmount = 20m, LocalAmount = 20m
            });
            invoice.Details.Add(new SaInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", InvNo = "INV-EPOCH", Line = 2,
                ICode = "SERVICE", Qty = 1m, StdQty = 1m, StdUom = "EA", StockControl = false,
                LinkDo = false, DoNo = string.Empty, SoNo = string.Empty, NetAmount = 8m, LocalAmount = 8m
            });
            change.SaInvoices.Add(invoice);
            var posting = new StockPosting
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = old.Id,
                PostingSequence = await change.StockPostings.MaxAsync(x => x.PostingSequence) + 1,
                RequestId = Guid.NewGuid(), CommandType = "SA_INVOICE", RequestFingerprint = new string('C', 64),
                SourceModule = "SALES", SourceDocumentType = "SA_INVOICE", SourceDocumentId = "INV-EPOCH",
                SourceDocumentNo = "INV-EPOCH", DocumentRevision = 1, PostingRole = "PRIMARY",
                SourceSnapshotJson = "{}", SourceSnapshotHash = new string('D', 64),
                EffectiveAt = SepFrom, BusinessDate = SepFrom, PeriodKey = "2026-09",
                PostedAtUtc = DateTime.UtcNow, PostedBy = "tester", SealedAtUtc = DateTime.UtcNow
            };
            change.StockPostings.Add(posting);
            await change.SaveChangesAsync();
            change.StockValuationFacts.Add(new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = old.Id,
                StockPostingId = posting.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                SourceDocumentType = "SA_INVOICE", SourceDocumentId = "INV-EPOCH", SourceDocumentNo = "INV-EPOCH",
                SourceDocumentLine = "1", EffectiveAt = SepFrom, BusinessDate = SepFrom, PeriodKey = "2026-09",
                ItemCode = "WAC-PC", BaseUom = "EA", MovementCode = "SA_INVOICE", Direction = -1, BaseQty = 2m,
                CostMethod = StockCostMethods.MovingAverage, UnitCost = 3m, CostAmount = 6m, BaseCostAmount = 6m,
                ValuationSource = StockValuationSources.MovingAverage, ValuationStatus = StockValuationStatuses.Valued,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "tester"
            });
            await change.SaveChangesAsync();
        }
        Assert.False((await service.SearchAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        Assert.False((await service.GetSummaryAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        Assert.False((await service.ExportRowsAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        await Assert.ThrowsAsync<StockLedgerException>(() => queryService.GetAsOfAsync(SepTo));
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        Assert.Contains(await ReadSqlReplayPreflightFindingsAsync(),
            finding => finding == ("DEMO", "HQ", "UNRESOLVED_CROSS_EPOCH"));
        var preparedReadiness = await new CostingDiagnosticService(_factory, tenant, access.Object)
            .CheckReplayReadinessAsync();
        Assert.False(preparedReadiness.IsReadyForReplay);
        Assert.Contains(preparedReadiness.Findings, finding => finding.Code == ReplayPreflightFindingCodes.UnresolvedCrossEpoch);
        var invoiceCogs = await queryService.GetInvoiceCogsAsync("INV-EPOCH");
        Assert.False(invoiceCogs.IsFullyResolved);
        Assert.Equal(0m, invoiceCogs.TotalCogs);
        Assert.False(Assert.Single(invoiceCogs.Lines).IsResolved);
        var profit = await new SalesGrossProfitInquiryService(_factory, tenant)
            .SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = "INV-EPOCH" });
        var stockLine = Assert.Single(profit.Rows, x => x.InvoiceLine == 1);
        Assert.False(stockLine.CogsResolved);
        Assert.Null(stockLine.Cogs);
        Assert.Null(stockLine.GrossProfit);
        Assert.True(Assert.Single(profit.Rows, x => x.InvoiceLine == 2).CogsResolved);
        var proof = await new CostingDiagnosticService(_factory, tenant, access.Object).ProveInvoiceCogsAsync("INV-EPOCH");
        Assert.False(proof.IsFullyProven);
        Assert.Contains("epoch", proof.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(proof.Lines);
        var health = await new CostingDiagnosticService(_factory, tenant, access.Object)
            .SearchAsync(new CostingHealthQuery("WAC-PC"));
        Assert.Equal(CostingEpochCoverage.UnresolvedCrossEpoch, health.EpochCoverage);
        var traceService = new CostingTraceService(_factory, tenant, access.Object);
        var trace = await traceService.GetItemTimelineAsync(new CostingTraceQuery("WAC-PC"));
        Assert.Equal(CostingEpochCoverage.UnresolvedCrossEpoch, trace.EpochCoverage);
        var impact = await traceService.GetBackdateImpactAsync("WAC-PC", SepFrom);
        Assert.Contains("epoch", impact.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var plan = await new CostingStateRepairPlanner(_factory, tenant, access.Object)
            .PlanAsync("WAC-PC", StockCostMethods.MovingAverage, null);
        Assert.False(plan.CanRepair);
        Assert.Contains("epoch", plan.BlockingReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var repair = await new CostingStateRepairService(_factory, tenant, access.Object, new BranchStockTransactionLock())
            .ExecuteAsync("WAC-PC", StockCostMethods.MovingAverage, plan.PreviewHash, "Verify inactive ledger refusal");
        Assert.False(repair.Succeeded);
        long samplePostingId;
        await using (var lookup = await _factory.CreateDbContextAsync())
            samplePostingId = await lookup.StockPostings.AsNoTracking()
                .Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.PostingRole == "PRIMARY" && x.SealedAtUtc != null)
                .OrderBy(x => x.Id)
                .Select(x => x.Id)
                .FirstAsync();
        var postingPlanner = new CostingRepairPlanner(
            _factory, tenant, access.Object, new CostingRepairOwnershipResolver(_factory, tenant), []);
        var postingPlan = await postingPlanner.PlanAsync(samplePostingId);
        Assert.False(postingPlan.CanRepair);
        Assert.Contains("epoch", postingPlan.BlockingReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var preparedResults = await Task.WhenAll(
            close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo }),
            close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo }));
        Assert.All(preparedResults, result =>
        {
            Assert.False(result.Succeeded);
            Assert.Contains("epoch", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        });

        // Retire the active epoch as well so zero active epochs remain while sealed facts exist.
        await using (var retire = await _factory.CreateDbContextAsync())
        {
            var active = await retire.StockLedgerEpochs.SingleAsync(x => x.Status == StockLedgerEpochStatuses.Active);
            active.Status = StockLedgerEpochStatuses.Retired;
            await retire.SaveChangesAsync();
        }
        Assert.Contains(await ReadSqlReplayPreflightFindingsAsync(),
            finding => finding == ("DEMO", "HQ", "UNRESOLVED_CROSS_EPOCH"));
        var noActiveReadiness = await new CostingDiagnosticService(_factory, tenant, access.Object)
            .CheckReplayReadinessAsync();
        Assert.False(noActiveReadiness.IsReadyForReplay);
        Assert.Contains(noActiveReadiness.Findings, finding => finding.Code == ReplayPreflightFindingCodes.NoActiveEpoch);
        Assert.Contains(noActiveReadiness.Findings, finding => finding.Code == ReplayPreflightFindingCodes.UnresolvedCrossEpoch);
        Assert.False((await service.SearchAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        Assert.False((await service.GetSummaryAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        Assert.False((await service.ExportRowsAsync(MenuCodes.InventoryStockValue, query)).Succeeded);
        await Assert.ThrowsAsync<StockLedgerException>(() => queryService.GetAsOfAsync(SepTo));
        var noActiveCogs = await queryService.GetInvoiceCogsAsync("INV-EPOCH");
        Assert.False(noActiveCogs.IsFullyResolved);
        Assert.Equal(0m, noActiveCogs.TotalCogs);
        var noActiveProfit = await new SalesGrossProfitInquiryService(_factory, tenant)
            .SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = "INV-EPOCH" });
        var noActiveStockLine = Assert.Single(noActiveProfit.Rows, x => x.InvoiceLine == 1);
        Assert.False(noActiveStockLine.CogsResolved);
        Assert.Null(noActiveStockLine.Cogs);
        Assert.Null(noActiveStockLine.GrossProfit);
        Assert.True(Assert.Single(noActiveProfit.Rows, x => x.InvoiceLine == 2).CogsResolved);
        var noActiveProof = await new CostingDiagnosticService(_factory, tenant, access.Object)
            .ProveInvoiceCogsAsync("INV-EPOCH");
        Assert.False(noActiveProof.IsFullyProven);
        Assert.Contains("epoch", noActiveProof.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var noActiveCloseResults = await Task.WhenAll(
            close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo }),
            close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo }));
        Assert.All(noActiveCloseResults, result =>
        {
            Assert.False(result.Succeeded);
            Assert.Contains("epoch", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        });

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.IvPeriodCloseHdrs.ToArrayAsync());
        Assert.Empty(await db.StockPeriodSnapshotHdrs.ToArrayAsync());
        Assert.Empty(await db.StockValuationPeriodSnapshotHdrs.ToArrayAsync());
        Assert.Empty(await db.CostingRepairCases.ToArrayAsync());
        var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
        Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));

        await ErpWeb.Tests.Production.Transaction.FinishedGoodReceiptSqliteReplayBoundaryTests
            .VerifyReceiptEpochVisibilityAsync((TestDbContextFactory)_factory);
    }

    private async Task<IReadOnlyList<(string Company, string Branch, string Code)>> ReadSqlReplayPreflightFindingsAsync()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        string? path = null;
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "scripts", "preflight-open-period-backdated-replay.sql");
            if (File.Exists(candidate)) { path = candidate; break; }
            directory = directory.Parent;
        }
        Assert.NotNull(path);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = await File.ReadAllTextAsync(path);
        await using var reader = await command.ExecuteReaderAsync();
        var findings = new List<(string Company, string Branch, string Code)>();
        while (await reader.ReadAsync())
            findings.Add((reader.GetString(0), reader.GetString(1), reader.GetString(4)));
        return findings;
    }

    private async Task SeedUnresolvedCrossEpochAsync(bool activeHasFacts = true)
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 10), 5m, 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var epoch = await db.StockLedgerEpochs.SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ");
            epoch.Status = StockLedgerEpochStatuses.Retired;
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
        }
        if (activeHasFacts)
            await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 11), 5m, 10m);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public Task Stock_valuation_includes_selected_day_stock_count(string method) =>
        ExerciseValuationCountBoundaryAsync(method);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_stock_valuation_includes_selected_day_stock_count()
    {
        await PrepareSqlScratchAsync();
        await ExerciseValuationCountBoundaryAsync(StockCostMethods.MovingAverage);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_misc_receipt_drafts_serialize_with_period_close()
    {
        var barrier = new CloseReconciliationBarrier();
        var failure = new FailReceiptInsertInterceptor();
        await PrepareSqlScratchAsync(barrier, failure);
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 5), 10m, 10m);
        var future = await receipt.SaveNewAsync(MiscReceiptDraft(new DateTime(2026, 10, 5)));
        Assert.True(future.Succeeded, future.ErrorMessage);

        var close = CreatePeriodCloseService(TodayOct);
        barrier.Arm();
        var closeTask = close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Task<IvMiscReceiptOperationResult>? createTask = null;
        Task<IvMiscReceiptOperationResult>? updateTask = null;
        var bothWaited = false;
        try
        {
            // This query is reached after close has checked for NEW batches while holding its branch lock.
            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(30));
            createTask = receipt.SaveNewAsync(MiscReceiptDraft(new DateTime(2026, 9, 6)));
            updateTask = receipt.UpdateAsync(future.BatchNo, MiscReceiptDraft(new DateTime(2026, 9, 7)));
            await Task.Delay(1000);
            bothWaited = !createTask.IsCompleted && !updateTask.IsCompleted;
            if (bothWaited)
            {
                // Waiting requests must not hold the receipt row or company-wide batch number.
                await using var probe = await _factory.CreateDbContextAsync();
                await using var probeTx = await probe.Database.BeginTransactionAsync();
                await probe.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT [BatchNo] FROM dbo.[IvTrxBatch] WITH (UPDLOCK, ROWLOCK, NOWAIT) WHERE [CompanyCode] = N'DEMO' AND [BranchCode] = N'HQ' AND [BatchNo] = {future.BatchNo}");
                await probe.Database.ExecuteSqlRawAsync(
                    "SELECT [LastNo] FROM dbo.[MsRunningNo] WITH (UPDLOCK, ROWLOCK, NOWAIT) WHERE [CompanyCode] = N'DEMO' AND [DocKey] = N'IV_BATCH'");
                await probeTx.RollbackAsync();
            }
        }
        finally
        {
            barrier.Release();
        }

        var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
        var created = await createTask!.WaitAsync(TimeSpan.FromSeconds(30));
        var updated = await updateTask!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var stranded = await db.IvTrxBatches.AsNoTracking()
                .Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ"
                    && x.BatchStatus == IvBatchStatuses.New && x.TrxDtTime >= SepFrom && x.TrxDtTime < SepTo.AddDays(1))
                .Select(x => x.BatchNo).ToArrayAsync();
            Assert.True(stranded.Length == 0, $"Close committed with NEW batches dated in the closed period: {string.Join(", ", stranded)}.");
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        }
        Assert.True(bothWaited, "Receipt create and update must wait for the close transaction's branch lock.");
        Assert.False(created.Succeeded);
        Assert.False(updated.Succeeded);
        Assert.Contains("closed", created.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("closed", updated.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await ExerciseReceiptDraftReopenAsync(close, receipt, future.BatchNo, failure);
        await AssertMissingSourcesAfterManyValidBatchesAsync();
        await AssertBrokenReversalsAndBackdateBlockersAfterInitialRecordsAsync();
        await AssertStagingHealthPreflightAsync();
    }

    private async Task AssertBrokenReversalsAndBackdateBlockersAfterInitialRecordsAsync()
    {
        // Synthetic read-only diagnostic records on a dedicated item leave WAC-PC stock/cost untouched.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var epoch = await db.StockLedgerEpochs.AsNoTracking()
                .SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ"
                    && x.Status == StockLedgerEpochStatuses.Active);
            var seq = (await db.StockPostings.AsNoTracking()
                .Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ")
                .MaxAsync(x => (long?)x.PostingSequence) ?? 0L) + 1000L;
            var now = DateTime.UtcNow;

            var openPost = new StockPosting
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                PostingSequence = ++seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                RequestFingerprint = new string('A', 64), SourceModule = "INVENTORY",
                SourceDocumentType = "MR", SourceDocumentId = "DIAG-OPEN", SourceDocumentNo = "DIAG-OPEN",
                DocumentRevision = 1, PostingRole = "PRIMARY", SourceSnapshotJson = "{}",
                SourceSnapshotHash = new string('B', 64), EffectiveAt = TodayOct.AddDays(1),
                BusinessDate = TodayOct.AddDays(1), PeriodKey = "2026-10",
                PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
            };
            db.StockPostings.Add(openPost);
            await db.SaveChangesAsync();
            db.StockValuationFacts.Add(new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                StockPostingId = openPost.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                SourceDocumentType = "MR", SourceDocumentId = "DIAG-OPEN", SourceDocumentNo = "DIAG-OPEN",
                EffectiveAt = TodayOct.AddDays(1), BusinessDate = TodayOct.AddDays(1), PeriodKey = "2026-10",
                ItemCode = "DIAG-ITEM", BaseUom = "EA", MovementCode = "MR", Direction = 1, BaseQty = 1m,
                CostMethod = StockCostMethods.MovingAverage, UnitCost = 5m, CostAmount = 5m, BaseCostAmount = 5m,
                ValuationSource = StockValuationSources.MovingAverage,
                ValuationStatus = StockValuationStatuses.Valued, CreatedAtUtc = now, CreatedBy = "tester"
            });

            for (var i = 0; i < 105; i++)
            {
                var when = TodayOct.AddDays(2).AddMinutes(i);
                var origPost = new StockPosting
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                    PostingSequence = ++seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                    RequestFingerprint = new string('A', 64), SourceModule = "INVENTORY",
                    SourceDocumentType = "MR", SourceDocumentId = $"DIAG-V{i}", SourceDocumentNo = $"DIAG-V{i}",
                    DocumentRevision = 1, PostingRole = "PRIMARY", SourceSnapshotJson = "{}",
                    SourceSnapshotHash = new string('B', 64), EffectiveAt = when, BusinessDate = when.Date,
                    PeriodKey = "2026-10", PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
                };
                db.StockPostings.Add(origPost);
                await db.SaveChangesAsync();
                var revPost = new StockPosting
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                    PostingSequence = ++seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                    RequestFingerprint = new string('A', 64), SourceModule = "INVENTORY",
                    SourceDocumentType = "MR", SourceDocumentId = $"DIAG-V{i}", SourceDocumentNo = $"DIAG-V{i}",
                    DocumentRevision = 1, PostingRole = "REVERSAL", ReversesPostingId = origPost.Id,
                    SourceSnapshotJson = "{}", SourceSnapshotHash = new string('B', 64),
                    EffectiveAt = when, BusinessDate = when.Date, PeriodKey = "2026-10",
                    PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
                };
                db.StockPostings.Add(revPost);
                await db.SaveChangesAsync();

                var origFact = new StockValuationFact
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                    StockPostingId = origPost.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                    SourceDocumentType = "MR", SourceDocumentId = $"DIAG-V{i}", SourceDocumentNo = $"DIAG-V{i}",
                    EffectiveAt = when, BusinessDate = when.Date, PeriodKey = "2026-10",
                    ItemCode = "DIAG-ITEM", BaseUom = "EA", MovementCode = "MR", Direction = 1, BaseQty = 2m,
                    CostMethod = StockCostMethods.MovingAverage, UnitCost = 5m, CostAmount = 10m, BaseCostAmount = 10m,
                    ValuationSource = StockValuationSources.MovingAverage,
                    ValuationStatus = StockValuationStatuses.Valued, CreatedAtUtc = now, CreatedBy = "tester"
                };
                db.StockValuationFacts.Add(origFact);
                await db.SaveChangesAsync();

                db.StockValuationFacts.Add(new StockValuationFact
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                    StockPostingId = revPost.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                    SourceDocumentType = "MR", SourceDocumentId = $"DIAG-V{i}", SourceDocumentNo = $"DIAG-V{i}",
                    EffectiveAt = when, BusinessDate = when.Date, PeriodKey = "2026-10",
                    ItemCode = "DIAG-ITEM", BaseUom = "EA", MovementCode = "MR", Direction = -1, BaseQty = 2m,
                    CostMethod = StockCostMethods.MovingAverage, UnitCost = 5m, CostAmount = 10m, BaseCostAmount = 10m,
                    ValuationSource = StockValuationSources.MovingAverage,
                    ValuationStatus = StockValuationStatuses.Reversed,
                    ReversesValuationFactId = origFact.Id, CreatedAtUtc = now, CreatedBy = "tester"
                });
            }

            var brokenOrigPost = new StockPosting
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                PostingSequence = ++seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                RequestFingerprint = new string('A', 64), SourceModule = "INVENTORY",
                SourceDocumentType = "MR", SourceDocumentId = "DIAG-BROKEN", SourceDocumentNo = "DIAG-BROKEN",
                DocumentRevision = 1, PostingRole = "PRIMARY", SourceSnapshotJson = "{}",
                SourceSnapshotHash = new string('B', 64), EffectiveAt = TodayOct.AddDays(3),
                BusinessDate = TodayOct.AddDays(3), PeriodKey = "2026-10",
                PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
            };
            db.StockPostings.Add(brokenOrigPost);
            await db.SaveChangesAsync();
            var brokenRevPost = new StockPosting
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                PostingSequence = ++seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                RequestFingerprint = new string('A', 64), SourceModule = "INVENTORY",
                SourceDocumentType = "MR", SourceDocumentId = "DIAG-BROKEN", SourceDocumentNo = "DIAG-BROKEN",
                DocumentRevision = 1, PostingRole = "REVERSAL", ReversesPostingId = brokenOrigPost.Id,
                SourceSnapshotJson = "{}", SourceSnapshotHash = new string('B', 64),
                EffectiveAt = TodayOct.AddDays(3).AddHours(14), BusinessDate = TodayOct.AddDays(3), PeriodKey = "2026-10",
                PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
            };
            db.StockPostings.Add(brokenRevPost);
            await db.SaveChangesAsync();
            var brokenOrigFact = new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                StockPostingId = brokenOrigPost.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                SourceDocumentType = "MR", SourceDocumentId = "DIAG-BROKEN", SourceDocumentNo = "DIAG-BROKEN",
                EffectiveAt = TodayOct.AddDays(3).AddHours(14), BusinessDate = TodayOct.AddDays(3), PeriodKey = "2026-10",
                ItemCode = "DIAG-ITEM", BaseUom = "EA", MovementCode = "MR", Direction = 1, BaseQty = 2m,
                CostMethod = StockCostMethods.MovingAverage, UnitCost = 5m, CostAmount = 10m, BaseCostAmount = 10m,
                ValuationSource = StockValuationSources.MovingAverage,
                ValuationStatus = StockValuationStatuses.Valued, CreatedAtUtc = now, CreatedBy = "tester"
            };
            db.StockValuationFacts.Add(brokenOrigFact);
            await db.SaveChangesAsync();
            db.StockValuationFacts.Add(new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                StockPostingId = brokenRevPost.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                SourceDocumentType = "MR", SourceDocumentId = "DIAG-BROKEN", SourceDocumentNo = "DIAG-BROKEN",
                EffectiveAt = TodayOct.AddDays(3).AddHours(14), BusinessDate = TodayOct.AddDays(3), PeriodKey = "2026-10",
                ItemCode = "DIAG-ITEM", BaseUom = "EA", MovementCode = "MR", Direction = -1, BaseQty = 2m,
                CostMethod = StockCostMethods.MovingAverage, UnitCost = 4m, CostAmount = 8m, BaseCostAmount = 8m,
                ValuationSource = StockValuationSources.MovingAverage,
                ValuationStatus = StockValuationStatuses.Reversed,
                ReversesValuationFactId = brokenOrigFact.Id, CreatedAtUtc = now, CreatedBy = "tester"
            });

            // Out-of-sequence effective dates + same-day timestamps for Costing Center trace check.
            var traceSpecs = new[]
            {
                ("TRACE-IN", new DateTime(2026, 10, 15, 14, 30, 0), 4m, 40m),
                ("TRACE-AFTER", new DateTime(2026, 10, 20, 10, 0, 0), 2m, 20m),
                ("TRACE-BEFORE", new DateTime(2026, 10, 5, 10, 0, 0), 5m, 50m)
            };
            foreach (var (docNo, when, qty, cost) in traceSpecs)
            {
                var p = new StockPosting
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                    PostingSequence = ++seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                    RequestFingerprint = new string('A', 64), SourceModule = "INVENTORY",
                    SourceDocumentType = "MR", SourceDocumentId = docNo, SourceDocumentNo = docNo,
                    DocumentRevision = 1, PostingRole = "PRIMARY",
                    SourceSnapshotJson = "{}", SourceSnapshotHash = new string('B', 64),
                    EffectiveAt = when, BusinessDate = when.Date, PeriodKey = "2026-10",
                    PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
                };
                db.StockPostings.Add(p);
                await db.SaveChangesAsync();
                db.StockValuationFacts.Add(new StockValuationFact
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id,
                    StockPostingId = p.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                    SourceDocumentType = "MR", SourceDocumentId = docNo, SourceDocumentNo = docNo,
                    EffectiveAt = when, BusinessDate = when.Date, PeriodKey = "2026-10",
                    ItemCode = "TRACE-ITEM", BaseUom = "EA", MovementCode = "MR", Direction = 1, BaseQty = qty,
                    CostMethod = StockCostMethods.MovingAverage, UnitCost = 10m, CostAmount = cost, BaseCostAmount = cost,
                    ValuationSource = StockValuationSources.MovingAverage,
                    ValuationStatus = StockValuationStatuses.Valued, CreatedAtUtc = now, CreatedBy = "tester"
                });
            }
            await db.SaveChangesAsync();
        }

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var health = await new CostingDiagnosticService(_factory, tenant, access.Object)
            .SearchAsync(new CostingHealthQuery(
                ItemCode: "DIAG-ITEM",
                From: TodayOct.AddDays(3),
                To: TodayOct.AddDays(3),
                FindingCode: CostingFindingCodes.ReversalLineageBroken));
        Assert.Equal("DIAG-BROKEN", Assert.Single(health.Findings).SourceDocumentNo);

        var trace = await new CostingTraceService(_factory, tenant, access.Object)
            .GetItemTimelineAsync(new CostingTraceQuery(
                "TRACE-ITEM", From: new DateTime(2026, 10, 10), To: new DateTime(2026, 10, 15)));
        Assert.Equal(5m, trace.Anchor.OpeningQty);
        Assert.Equal(50m, trace.Anchor.OpeningValue);
        var traceLine = Assert.Single(trace.Lines);
        Assert.Equal("TRACE-IN", traceLine.SourceDocumentNo);
        Assert.Equal(9m, traceLine.QuantityAfter);
        Assert.Equal(90m, traceLine.InventoryValueAfter);

        var impact = await new CostingTraceService(_factory, tenant, access.Object)
            .GetBackdateImpactAsync("DIAG-ITEM", TodayOct);
        Assert.Equal("DIAG-OPEN", Assert.Single(impact.Blockers, x => !x.AlreadyReversed).SourceDocumentNo);

        await using var verify = await _factory.CreateDbContextAsync();
        var state = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
        Assert.Equal((14m, 140m), (state.OnHandBaseQty, state.InventoryValue));
    }

    private async Task AssertStagingHealthPreflightAsync()
    {
        // Simulated historical defects exist only in the disposable SQL database.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            db.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PeriodFrom = AugFrom, PeriodTo = AugTo,
                Status = "CLOSED", ClosedBy = "tester", ClosedOn = TodayOct
            });
            foreach (var (batchNo, branch, status, when, deleted) in new[]
            {
                (99100, "HQ", "NEW", SepTo.AddHours(23), false),
                (99101, "HQ", "NEW", SepFrom, true),
                (99102, "HQ", "NEW", TodayOct, false),
                (99103, "OTHER", "NEW", SepFrom, false),
                (99104, "HQ", "POSTED", SepFrom, false)
            })
                db.IvTrxBatches.Add(new IvTrxBatch
                {
                    CompanyCode = "DEMO", BranchCode = branch, BatchNo = batchNo, TrxType = "MR",
                    BatchStatus = status, TrxDtTime = when, DeletedAtUtc = deleted ? DateTime.UtcNow : null
                });

            SaInvoice Invoice(string no, string branch, decimal net, decimal local, decimal rate,
                bool archived = false, string status = "POSTED")
            {
                var invoice = new SaInvoice
                {
                    CompanyCode = "DEMO", BranchCode = branch, InvNo = no, DoNo = no, CustCode = "CUST",
                    InvDate = TodayOct, Status = status, Currency = "USD", CurrRate = rate,
                    DeletedAtUtc = archived ? DateTime.UtcNow : null
                };
                invoice.Details.Add(new SaInvoiceDetail
                {
                    CompanyCode = "DEMO", BranchCode = branch, InvNo = no, Line = 1, ICode = "SERVICE",
                    Qty = 1m, StdQty = 1m, StdUom = "EA", StockControl = false,
                    DoNo = string.Empty, SoNo = string.Empty, NetAmount = net, LocalAmount = local
                });
                return invoice;
            }
            db.SaInvoices.AddRange(
                Invoice("INV-FX-BAD", "HQ", 10m, 29.99m, 3m),
                Invoice("INV-FX-OK", "HQ", 10m, 33.33m, 3.333333m),
                Invoice("INV-FX-ROUND", "HQ", 0.01m, 0.02m, 1.5m),
                Invoice("INV-FX-NEG", "HQ", -0.01m, -0.02m, 1.5m),
                Invoice("INV-FX-DRAFT", "HQ", 10m, 1m, 3m, status: "NEW"),
                Invoice("INV-FX-ARCH", "HQ", 10m, 1m, 3m, archived: true),
                Invoice("INV-FX-OTHER", "OTHER", 10m, 1m, 3m));

            var order = new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-DIAG", PoRelNo = 1,
                CurCode = "EUR", VendCode = "VEND", Status = "APPROVED"
            };
            order.Details.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-DIAG", PoRelNo = 1,
                Line = 1, ICode = "ITEM", CurCode = "USD"
            });
            order.Details.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-DIAG", PoRelNo = 1,
                Line = 2, ICode = "ITEM", CurCode = null
            });
            var baseOrder = new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-BASE", PoRelNo = 1,
                CurCode = null, VendCode = "VEND", Status = "APPROVED"
            };
            baseOrder.Details.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-BASE", PoRelNo = 1,
                Line = 1, ICode = "ITEM", CurCode = null
            });
            db.PoOrders.AddRange(order, baseOrder);
            PoInvoice Purchase(string no, string? currency, short poLine, string poNo = "PO-DIAG", bool archived = false)
            {
                var invoice = new PoInvoice
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", DocNo = no, DocDate = TodayOct,
                    Status = "POSTED", Type = "INV", VendorCode = "VEND", Currency = currency, CurrRate = 1m,
                    DeletedAtUtc = archived ? DateTime.UtcNow : null
                };
                invoice.Details.Add(new PoInvoiceDetail
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", DocNo = no, Line = 1, ICode = "ITEM",
                    Qty = 1m, StdQty = 1m, PoNo = poNo, PoRelNo = 1, PoLineNo = poLine
                });
                return invoice;
            }
            db.PoInvoices.AddRange(
                Purchase("PI-CUR-BAD", "MYR", 1), Purchase("PI-CUR-OK", "USD", 1),
                Purchase("PI-CUR-PAD", "USD", 1, poNo: "  PO-DIAG  "),
                Purchase("PI-CUR-HDR", "EUR", 2), Purchase("PI-CUR-UNKNOWN", null, 2),
                Purchase("PI-CUR-BASE", "MYR", 1, poNo: "PO-BASE"),
                Purchase("PI-CUR-BASE-BAD", "USD", 1, poNo: "PO-BASE"),
                Purchase("PI-CUR-MISS", "USD", 1, poNo: "PO-MISSING"),
                Purchase("PI-CUR-ARCH", "MYR", 1, archived: true));
            var woId = await db.ProductionWorkOrders.Where(x => x.WorkOrderNo == "WO-DIAG").Select(x => x.Uid).SingleAsync();
            foreach (var (batchNo, status) in new[] { (99777, "DRAFT"), (99778, "CANCELLED") })
                db.ProductionPostingLinks.Add(new ProductionPostingLink
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", CommandType = "MATERIAL_ISSUE_POST",
                    PostingRequestId = $"diag-{batchNo}", WorkOrderId = woId, InventoryBatchNo = batchNo,
                    Status = status, CreatedDate = DateTime.UtcNow, CreatedBy = "tester"
                });
            var inactive = new StockLedgerEpoch
            {
                CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = SepFrom,
                Status = StockLedgerEpochStatuses.Prepared, Version = 2,
                MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('B', 64)
            };
            db.StockLedgerEpochs.Add(inactive);
            await db.SaveChangesAsync();
        }

        var noScopeError = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(
            () => ReadStagingHealthPreflightAsync(includeScope: false));
        Assert.Equal(51622, noScopeError.Number);
        var schemaChecks = new List<(string Code, string Name, string Status)>();
        var before = await ReadStagingHealthPreflightAsync(schemaChecks: schemaChecks);
        Assert.DoesNotContain(before, x => x.Code == "STAGING_EPOCH_REVIEW");
        Assert.Equal(13, schemaChecks.Count);
        Assert.Contains(("STAGING_SCHEMA_INDEX", "IX_SaCurrRate_CurrCode_Dates", "METADATA_MATCH"), schemaChecks);
        Assert.Contains(("STAGING_SCHEMA_INDEX", "UQ_StockLedgerEpoch_ActiveBranch", "METADATA_MATCH"), schemaChecks);
        Assert.Contains(("STAGING_SCHEMA_INDEX", "UQ_AdSmParam_Key", "METADATA_MATCH"), schemaChecks);
        // EnsureCreated has the key but not the INCLUDE columns from the deployment script.
        Assert.Contains(("STAGING_SCHEMA_INDEX", "UQ_SaDocApplication_TargetLine", "REVIEW"), schemaChecks);
        Assert.Contains(("STAGING_SCHEMA_TRIGGER", "TR_StockValuationFact_Immutable", "MISSING_OR_NOT_VISIBLE"), schemaChecks);
        Assert.Contains(("STAGING_SCHEMA_CONSTRAINT", "CK_PrWorkOrder_SnapshotFormat", "COMPARE_DEFINITION"), schemaChecks);

        // Alter only the expected metadata in the in-memory SQL text; no schema is changed.
        var wrongKeys = new List<(string Code, string Name, string Status)>();
        await ReadStagingHealthPreflightAsync(schemaChecks: wrongKeys, schemaSimulation: "wrong-keys");
        Assert.Contains(("STAGING_SCHEMA_INDEX", "IX_IvTrxBatch_Company_Branch_TrxType_RefNo", "REVIEW"), wrongKeys);
        var missingIndex = new List<(string Code, string Name, string Status)>();
        await ReadStagingHealthPreflightAsync(schemaChecks: missingIndex, schemaSimulation: "missing-index");
        Assert.Contains(("STAGING_SCHEMA_INDEX", "IX_TEST_MISSING_HINT", "MISSING_OR_NOT_VISIBLE"), missingIndex);
        var otherBranch = await ReadStagingHealthPreflightAsync(branch: "OTHER");
        Assert.Contains(("STAGING_EPOCH_REVIEW", "DEMO/OTHER"), otherBranch);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inactive = await db.StockLedgerEpochs.SingleAsync(x => x.Status == StockLedgerEpochStatuses.Prepared);
            var posting = new StockPosting
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = inactive.Id,
                PostingSequence = await db.StockPostings.MaxAsync(x => x.PostingSequence) + 1,
                RequestId = Guid.NewGuid(), CommandType = "MR", RequestFingerprint = new string('C', 64),
                SourceModule = "INVENTORY", SourceDocumentType = "MR", SourceDocumentId = "DIAG",
                SourceDocumentNo = "DIAG", DocumentRevision = 1, PostingRole = "PRIMARY",
                SourceSnapshotJson = "{}", SourceSnapshotHash = new string('D', 64),
                EffectiveAt = SepFrom, BusinessDate = SepFrom, PeriodKey = "2026-09",
                PostedAtUtc = DateTime.UtcNow, PostedBy = "tester", SealedAtUtc = DateTime.UtcNow
            };
            db.StockPostings.Add(posting);
            await db.SaveChangesAsync();
            db.StockValuationFacts.Add(new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = inactive.Id,
                StockPostingId = posting.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                SourceDocumentType = "MR", SourceDocumentId = "DIAG", SourceDocumentNo = "DIAG", SourceDocumentLine = "1",
                EffectiveAt = SepFrom, BusinessDate = SepFrom, PeriodKey = "2026-09", ItemCode = "WAC-PC",
                BaseUom = "EA", MovementCode = "MR", Direction = 1, BaseQty = 1m,
                CostMethod = StockCostMethods.MovingAverage, UnitCost = 1m, CostAmount = 1m, BaseCostAmount = 1m,
                ValuationSource = StockValuationSources.MovingAverage, ValuationStatus = StockValuationStatuses.Valued,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "tester"
            });
            await db.SaveChangesAsync();
        }

        (int batches, int histories, int links, int postings, int facts, int sales, int purchases) countsBefore;
        await using (var db = await _factory.CreateDbContextAsync())
            countsBefore = (await db.IvTrxBatches.CountAsync(), await db.IvTrxHistories.CountAsync(),
                await db.ProductionPostingLinks.CountAsync(), await db.StockPostings.CountAsync(),
                await db.StockValuationFacts.CountAsync(), await db.SaInvoices.CountAsync(), await db.PoInvoices.CountAsync());
        var results = await ReadStagingHealthPreflightAsync();
        Assert.Contains(("STAGING_CLOSED_DRAFT_BATCH", "99100"), results);
        Assert.DoesNotContain(results, x => x.Code == "STAGING_CLOSED_DRAFT_BATCH" && x.Reference != "99100");
        Assert.Contains(("STAGING_ORPHAN_INVENTORY_SOURCE", "88050"), results);
        Assert.Contains(("STAGING_ORPHAN_PRODUCTION_SOURCE", "99050"), results);
        Assert.DoesNotContain(results, x => x.Code == "STAGING_ORPHAN_PRODUCTION_SOURCE" && (x.Reference is "99777" or "99778"));
        Assert.DoesNotContain(("STAGING_ORPHAN_INVENTORY_SOURCE", "88000"), results);
        Assert.Contains(("STAGING_SALES_FX_MISMATCH", "INV-FX-BAD:1"), results);
        Assert.DoesNotContain(results, x => x.Code == "STAGING_SALES_FX_MISMATCH" && x.Reference != "INV-FX-BAD:1");
        Assert.Contains(("STAGING_PURCHASE_CURRENCY_MISMATCH", "PI-CUR-BAD:1"), results);
        Assert.Contains(("STAGING_PURCHASE_CURRENCY_MISMATCH", "PI-CUR-BASE-BAD:1"), results);
        Assert.Contains(("STAGING_PURCHASE_CURRENCY_UNKNOWN", "PI-CUR-UNKNOWN:1"), results);
        Assert.Contains(("STAGING_PURCHASE_PO_SOURCE", "PI-CUR-MISS:1"), results);
        Assert.DoesNotContain(results, x => x.Reference is "PI-CUR-OK:1" or "PI-CUR-PAD:1" or "PI-CUR-HDR:1" or "PI-CUR-BASE:1" or "PI-CUR-ARCH:1");
        Assert.Contains(("STAGING_EPOCH_REVIEW", "DEMO/HQ"), results);
        Assert.Contains(("STAGING_SNAPSHOT_REVIEW", "2026-08"), results);
        Assert.DoesNotContain(("STAGING_SNAPSHOT_REVIEW", "2026-09"), results);
        await using var verify = await _factory.CreateDbContextAsync();
        var countsAfter = (await verify.IvTrxBatches.CountAsync(), await verify.IvTrxHistories.CountAsync(),
            await verify.ProductionPostingLinks.CountAsync(), await verify.StockPostings.CountAsync(),
            await verify.StockValuationFacts.CountAsync(), await verify.SaInvoices.CountAsync(), await verify.PoInvoices.CountAsync());
        Assert.Equal(countsBefore, countsAfter);
        var state = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
        Assert.Equal((14m, 140m), (state.OnHandBaseQty, state.InventoryValue));
    }

    private async Task<IReadOnlyList<(string Code, string Reference)>> ReadStagingHealthPreflightAsync(
        string company = "DEMO", string branch = "HQ", bool includeScope = true,
        List<(string Code, string Name, string Status)>? schemaChecks = null, string? schemaSimulation = null)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        string? path = null;
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "scripts", "inventory_stock_integrity_cutover_preflight.sql");
            if (File.Exists(candidate)) { path = candidate; break; }
            directory = directory.Parent;
        }
        Assert.NotNull(path);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        var script = await File.ReadAllTextAsync(path);
        if (includeScope)
        {
            const string companyDeclaration = "DECLARE @Company nvarchar(5) = NULL;";
            const string branchDeclaration = "DECLARE @Branch  nvarchar(5) = NULL;";
            Assert.Contains(companyDeclaration, script);
            Assert.Contains(branchDeclaration, script);
            script = script.Replace(companyDeclaration, $"DECLARE @Company nvarchar(5) = N'{company.Replace("'", "''")}';", StringComparison.Ordinal)
                .Replace(branchDeclaration, $"DECLARE @Branch  nvarchar(5) = N'{branch.Replace("'", "''")}';", StringComparison.Ordinal);
        }
        if (schemaSimulation == "wrong-keys")
        {
            const string correct = "N'CompanyCode,BranchCode,TrxType,RefNo', 0, N'', N'NONE'";
            Assert.Contains(correct, script);
            script = script.Replace(correct, "N'CompanyCode,TrxType,BranchCode,RefNo', 0, N'', N'NONE'", StringComparison.Ordinal);
        }
        else if (schemaSimulation == "missing-index")
        {
            const string name = "N'IX_IvTrxBatch_Company_Branch_TrxType_RefNo'";
            Assert.Contains(name, script);
            script = script.Replace(name, "N'IX_TEST_MISSING_HINT'", StringComparison.Ordinal);
        }
        command.CommandText = script;
        await using var reader = await command.ExecuteReaderAsync();
        var findings = new List<(string Code, string Reference)>();
        do
        {
            if (reader.FieldCount < 2 || !string.Equals(reader.GetName(0), "Finding", StringComparison.OrdinalIgnoreCase))
                continue;
            while (await reader.ReadAsync())
            {
                var code = reader.GetString(0);
                if (code.StartsWith("STAGING_", StringComparison.Ordinal))
                {
                    findings.Add((code, reader.GetString(1)));
                    if (schemaChecks is not null && code.StartsWith("STAGING_SCHEMA_", StringComparison.Ordinal))
                        schemaChecks.Add((code, reader.GetString(1), reader.GetString(2)));
                }
            }
        } while (await reader.NextResultAsync());
        return findings;
    }

    private async Task AssertMissingSourcesAfterManyValidBatchesAsync()
    {
        // Synthetic history and Production links exercise only the read-only health check.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var bom = new ErpWeb.Model.Entities.Planning.PrBomHdr
            {
                CompanyCode = "DEMO", ProdCode = "FG-DIAG", DefinitionCode = "STD",
                Status = ErpWeb.Model.Entities.Planning.PrBomStatuses.Active, Version = 1, IsDefaultDefinition = true
            };
            db.PrBomHdrs.Add(bom);
            await db.SaveChangesAsync();
            var wo = new ProductionWorkOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", WorkOrderNo = "WO-DIAG",
                SourceBomHdrId = bom.Uid, ProductCode = "FG-DIAG", OutputUom = "EA",
                Status = ProductionWorkOrderStatuses.InProgress, PlannedQty = 1m, RemainingQty = 1m,
                SnapshotRevision = 1, SnapshotHash = new string('A', 64),
                SnapshotHashVersion = ProductionSnapshotHashVersions.Current,
                SnapshotFormatVersion = ProductionSnapshotFormatVersions.Current,
                DefinitionEffectiveDate = SepFrom, PlannedStartDateTime = SepFrom, PlannedCompletionDateTime = SepTo
            };
            db.ProductionWorkOrders.Add(wo);
            await db.SaveChangesAsync();
            for (var i = 0; i < 50; i++)
            {
                var batchNo = 88000 + i;
                db.IvTrxBatches.Add(new IvTrxBatch
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = batchNo,
                    TrxType = "MR", BatchStatus = "POSTED", TrxDtTime = TodayOct,
                    DeletedAtUtc = i == 0 ? DateTime.UtcNow : null
                });
                db.IvTrxHistories.Add(new IvTrxHistory
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = batchNo,
                    TrxType = "MR", BatchStatus = "POSTED", ICode = "WAC-PC", TrxDtTime = TodayOct
                });
                db.ProductionPostingLinks.Add(new ProductionPostingLink
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", CommandType = "MATERIAL_ISSUE_POST",
                    PostingRequestId = $"diag-{batchNo}", WorkOrderId = wo.Uid, InventoryBatchNo = batchNo,
                    Status = ProductionPostingLinkStatuses.Succeeded, CreatedDate = DateTime.UtcNow, CreatedBy = "tester"
                });
            }
            db.IvTrxHistories.Add(new IvTrxHistory
            {
                CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = 88050,
                TrxType = "MR", BatchStatus = "POSTED", ICode = "WAC-PC", TrxDtTime = TodayOct
            });
            db.ProductionPostingLinks.Add(new ProductionPostingLink
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CommandType = "MATERIAL_ISSUE_POST",
                PostingRequestId = "diag-99050", WorkOrderId = wo.Uid, InventoryBatchNo = 99050,
                Status = ProductionPostingLinkStatuses.Succeeded, CreatedDate = DateTime.UtcNow, CreatedBy = "tester"
            });
            foreach (var batchNo in new[] { 88050, 99050 })
                db.IvTrxBatches.Add(new IvTrxBatch
                {
                    CompanyCode = "DEMO", BranchCode = "OTHER", BatchNo = batchNo,
                    TrxType = "MR", BatchStatus = "POSTED", TrxDtTime = TodayOct
                });
            await db.SaveChangesAsync();
        }

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var page = await new CostingDiagnosticService(_factory, InventoryTenantTestHelper.CreateTenantContext(), access.Object)
            .SearchAsync(new CostingHealthQuery(FindingCode: CostingFindingCodes.SourceDocumentMissing));
        Assert.Equal(new[] { "88050", "99050" }, page.Findings.Select(x => x.SourceDocumentNo).OrderBy(x => x).ToArray());
        await using var verify = await _factory.CreateDbContextAsync();
        var state = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
        Assert.Equal((14m, 140m), (state.OnHandBaseQty, state.InventoryValue));
    }

    [Fact]
    public async Task Misc_receipt_drafts_respect_close_and_reopen_post_rollback_repost()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 5), 10m, 10m);
        var future = await receipt.SaveNewAsync(MiscReceiptDraft(new DateTime(2026, 10, 5)));
        Assert.True(future.Succeeded, future.ErrorMessage);

        var close = CreatePeriodCloseService(TodayOct);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        var created = await receipt.SaveNewAsync(MiscReceiptDraft(new DateTime(2026, 9, 6)));
        var updated = await receipt.UpdateAsync(future.BatchNo, MiscReceiptDraft(new DateTime(2026, 9, 7)));
        Assert.False(created.Succeeded);
        Assert.False(updated.Succeeded);
        Assert.Contains("closed", created.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("closed", updated.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await ExerciseReceiptDraftReopenAsync(close, receipt, future.BatchNo, null);
    }

    private async Task ExerciseReceiptDraftReopenAsync(
        IvPeriodCloseService close, IvMiscReceiptService receipt, int futureBatchNo, FailReceiptInsertInterceptor? failure)
    {
        var list = await close.ListAsync();
        Assert.True(list.Succeeded, list.ErrorMessage);
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == SepFrom);
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Correct receipt drafts"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);

        if (failure is not null)
        {
            int priorNumber;
            int priorBatches;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                priorNumber = await db.MsRunningNos.Where(x => x.CompanyCode == "DEMO" && x.DocKey == RunningNumberKeys.IvBatch)
                    .Select(x => x.LastNo).SingleAsync();
                priorBatches = await db.IvTrxBatches.CountAsync();
            }
            failure.Arm();
            await Assert.ThrowsAsync<InvalidOperationException>(() => receipt.SaveNewAsync(MiscReceiptDraft(new DateTime(2026, 9, 6))));
            await using var verifyDb = await _factory.CreateDbContextAsync();
            Assert.Equal(priorNumber, await verifyDb.MsRunningNos.Where(x => x.CompanyCode == "DEMO" && x.DocKey == RunningNumberKeys.IvBatch)
                .Select(x => x.LastNo).SingleAsync());
            Assert.Equal(priorBatches, await verifyDb.IvTrxBatches.CountAsync());
            var state = await verifyDb.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        }

        var created = await receipt.SaveNewAsync(MiscReceiptDraft(new DateTime(2026, 9, 6)));
        Assert.True(created.Succeeded, created.ErrorMessage);
        // Replay is off: same-day receipts can be reversed and reposted without crossing a later day.
        var updated = await receipt.UpdateAsync(futureBatchNo, MiscReceiptDraft(new DateTime(2026, 9, 6)));
        Assert.True(updated.Succeeded, updated.ErrorMessage);
        foreach (var no in new[] { created.BatchNo, futureBatchNo })
        {
            var posted = await receipt.PostAsync([no]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        foreach (var no in new[] { futureBatchNo, created.BatchNo })
        {
            var rolledBack = await receipt.RollbackAsync([no]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        }
        foreach (var no in new[] { created.BatchNo, futureBatchNo })
        {
            var reposted = await receipt.PostAsync([no]);
            Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        }
        var reclosed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(reclosed.Succeeded, reclosed.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
            Assert.Equal((14m, 140m), (state.OnHandBaseQty, state.InventoryValue));
            var snapshot = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .Where(h => h.PeriodKey == "2026-09").OrderByDescending(h => h.Revision).FirstAsync();
            var line = Assert.Single(snapshot.Lines, l => l.ItemCode == "WAC-PC");
            Assert.Equal((14m, 140m), (line.ClosingQty, line.ClosingValue));
        }
    }

    [Fact]
    public async Task Misc_issue_drafts_respect_close_and_reopen_post_rollback_repost()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 5), 10m, 10m);
        var pileId = await GetWacPcPileIdAsync();
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct);
        var future = await issue.SaveNewAsync(MiscIssueDraft(pileId, new DateTime(2026, 10, 5)));
        Assert.True(future.Succeeded, future.ErrorMessage);

        var close = CreatePeriodCloseService(TodayOct);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        var created = await issue.SaveNewAsync(MiscIssueDraft(pileId, new DateTime(2026, 9, 6)));
        var updated = await issue.UpdateAsync(future.BatchNo, MiscIssueDraft(pileId, new DateTime(2026, 9, 7)));
        Assert.False(created.Succeeded);
        Assert.False(updated.Succeeded);
        Assert.Contains("closed", created.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("closed", updated.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await ExerciseIssueDraftReopenAsync(close, issue, pileId, future.BatchNo, null);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_misc_issue_drafts_serialize_with_period_close()
    {
        var barrier = new CloseReconciliationBarrier();
        var failure = new FailReceiptInsertInterceptor();
        await PrepareSqlScratchAsync(barrier, failure);
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 5), 10m, 10m);
        var pileId = await GetWacPcPileIdAsync();
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct);
        var future = await issue.SaveNewAsync(MiscIssueDraft(pileId, new DateTime(2026, 10, 5)));
        Assert.True(future.Succeeded, future.ErrorMessage);

        var close = CreatePeriodCloseService(TodayOct);
        barrier.Arm();
        var closeTask = close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Task<IvMiscIssueOperationResult>? createTask = null;
        Task<IvMiscIssueOperationResult>? updateTask = null;
        var bothWaited = false;
        try
        {
            // Reached after close has checked for NEW batches while holding its branch lock.
            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(30));
            createTask = issue.SaveNewAsync(MiscIssueDraft(pileId, new DateTime(2026, 9, 6)));
            updateTask = issue.UpdateAsync(future.BatchNo, MiscIssueDraft(pileId, new DateTime(2026, 9, 7)));
            await Task.Delay(1000);
            bothWaited = !createTask.IsCompleted && !updateTask.IsCompleted;
            if (bothWaited)
            {
                // Waiting requests must not hold the receipt row or the branch batch number.
                await using var probe = await _factory.CreateDbContextAsync();
                await using var probeTx = await probe.Database.BeginTransactionAsync();
                await probe.Database.ExecuteSqlRawAsync(
                    "SELECT [LastNo] FROM dbo.[MsRunningNo] WITH (UPDLOCK, ROWLOCK, NOWAIT) WHERE [CompanyCode] = N'DEMO' AND [DocKey] = N'IV_BATCH'");
                await probe.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT [BatchNo] FROM dbo.[IvTrxBatch] WITH (UPDLOCK, ROWLOCK, NOWAIT) WHERE [CompanyCode] = N'DEMO' AND [BranchCode] = N'HQ' AND [BatchNo] = {future.BatchNo}");
                await probeTx.RollbackAsync();
            }
        }
        finally
        {
            barrier.Release();
        }

        var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
        var created = await createTask!.WaitAsync(TimeSpan.FromSeconds(30));
        var updated = await updateTask!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var stranded = await db.IvTrxBatches.AsNoTracking()
                .Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ"
                    && x.BatchStatus == IvBatchStatuses.New && x.TrxDtTime >= SepFrom && x.TrxDtTime < SepTo.AddDays(1))
                .Select(x => x.BatchNo).ToArrayAsync();
            Assert.True(stranded.Length == 0, $"Close committed with NEW batches dated in the closed period: {string.Join(", ", stranded)}.");
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        }
        Assert.True(bothWaited, "Miscellaneous issue create and update must wait for the close transaction's branch lock.");
        Assert.False(created.Succeeded);
        Assert.False(updated.Succeeded);
        Assert.Contains("closed", created.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("closed", updated.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await ExerciseIssueDraftReopenAsync(close, issue, pileId, future.BatchNo, failure);
    }

    private async Task ExerciseIssueDraftReopenAsync(
        IvPeriodCloseService close, IvMiscIssueService issue, int pileId, int futureBatchNo,
        FailReceiptInsertInterceptor? failure)
    {
        var list = await close.ListAsync();
        Assert.True(list.Succeeded, list.ErrorMessage);
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == SepFrom);
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Correct issue drafts"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);

        if (failure is not null)
        {
            int priorNumber;
            int priorBatches;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                priorNumber = await db.MsRunningNos.Where(x => x.CompanyCode == "DEMO" && x.DocKey == RunningNumberKeys.IvBatch)
                    .Select(x => x.LastNo).SingleAsync();
                priorBatches = await db.IvTrxBatches.CountAsync();
            }
            failure.Arm();
            await Assert.ThrowsAsync<InvalidOperationException>(() => issue.SaveNewAsync(MiscIssueDraft(pileId, new DateTime(2026, 9, 6))));
            await using var verifyDb = await _factory.CreateDbContextAsync();
            Assert.Equal(priorNumber, await verifyDb.MsRunningNos.Where(x => x.CompanyCode == "DEMO" && x.DocKey == RunningNumberKeys.IvBatch)
                .Select(x => x.LastNo).SingleAsync());
            Assert.Equal(priorBatches, await verifyDb.IvTrxBatches.CountAsync());
            var state = await verifyDb.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        }

        var created = await issue.SaveNewAsync(MiscIssueDraft(pileId, new DateTime(2026, 9, 6)));
        Assert.True(created.Succeeded, created.ErrorMessage);
        // Replay is off: same-day issues can be reversed and reposted without crossing a later day.
        var updated = await issue.UpdateAsync(futureBatchNo, MiscIssueDraft(pileId, new DateTime(2026, 9, 6)));
        Assert.True(updated.Succeeded, updated.ErrorMessage);
        foreach (var no in new[] { created.BatchNo, futureBatchNo })
        {
            var posted = await issue.PostAsync([no]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        foreach (var no in new[] { futureBatchNo, created.BatchNo })
        {
            var rolledBack = await issue.RollbackAsync([no]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        }
        foreach (var no in new[] { created.BatchNo, futureBatchNo })
        {
            var reposted = await issue.PostAsync([no]);
            Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        }
        var reclosed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(reclosed.Succeeded, reclosed.ErrorMessage);
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            var state = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
            Assert.Equal((6m, 60m), (state.OnHandBaseQty, state.InventoryValue));
            var snapshot = await verify.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .Where(h => h.PeriodKey == "2026-09").OrderByDescending(h => h.Revision).FirstAsync();
            var line = Assert.Single(snapshot.Lines, l => l.ItemCode == "WAC-PC");
            Assert.Equal((6m, 60m), (line.ClosingQty, line.ClosingValue));
        }
    }

    [Fact]
    public async Task Scrap_drafts_respect_close_and_reopen()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 5), 10m, 10m);
        var pileId = await GetWacPcPileIdAsync();
        var scrap = InventoryLedgerTestFixture.CreateScrap(_factory, TodayOct);
        await AssertDraftCloseRefusesClosedPeriodAsync(
            async date =>
            {
                var result = await scrap.SaveNewAsync(ScrapDraft(pileId, date));
                return (result.Succeeded, result.BatchNo, result.ErrorMessage);
            },
            async (no, date) =>
            {
                var result = await scrap.UpdateAsync(no, ScrapDraft(pileId, date));
                return (result.Succeeded, result.ErrorMessage);
            });
    }

    [Fact]
    public async Task Stock_adjustment_drafts_respect_close_and_reopen()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 5), 10m, 10m);
        var pileId = await GetWacPcPileIdAsync();
        var adjustment = InventoryLedgerTestFixture.CreateStockAdjustment(_factory, TodayOct);
        await AssertDraftCloseRefusesClosedPeriodAsync(
            async date =>
            {
                var result = await adjustment.SaveNewAsync(AdjustmentDraft(pileId, date));
                return (result.Succeeded, result.BatchNo, result.ErrorMessage);
            },
            async (no, date) =>
            {
                var result = await adjustment.UpdateAsync(no, AdjustmentDraft(pileId, date));
                return (result.Succeeded, result.ErrorMessage);
            });
    }

    [Fact]
    public async Task Stock_transfer_drafts_respect_close_and_reopen()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            db.IvLocations.Add(new IvLocation
            {
                CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN2", IsActive = true
            });
            await db.SaveChangesAsync();
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 5), 10m, 10m);
        var pileId = await GetWacPcPileIdAsync();
        var transfer = InventoryLedgerTestFixture.CreateStockTransfer(_factory, TodayOct);
        await AssertDraftCloseRefusesClosedPeriodAsync(
            async date =>
            {
                var result = await transfer.SaveNewAsync(TransferDraft(pileId, date));
                return (result.Succeeded, result.BatchNo, result.ErrorMessage);
            },
            async (no, date) =>
            {
                var result = await transfer.UpdateAsync(no, TransferDraft(pileId, date));
                return (result.Succeeded, result.ErrorMessage);
            });
    }

    private async Task AssertDraftCloseRefusesClosedPeriodAsync(
        Func<DateTime, Task<(bool Succeeded, int BatchNo, string? Error)>> saveNew,
        Func<int, DateTime, Task<(bool Succeeded, string? Error)>> update)
    {
        var future = await saveNew(new DateTime(2026, 10, 5));
        Assert.True(future.Succeeded, future.Error);

        var close = CreatePeriodCloseService(TodayOct);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closed.Succeeded, closed.ErrorMessage);

        var created = await saveNew(new DateTime(2026, 9, 6));
        var updated = await update(future.BatchNo, new DateTime(2026, 9, 7));
        Assert.False(created.Succeeded);
        Assert.False(updated.Succeeded);
        Assert.Contains("closed", created.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("closed", updated.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var stranded = await db.IvTrxBatches.AsNoTracking()
                .Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ"
                    && x.BatchStatus == IvBatchStatuses.New && x.TrxDtTime >= SepFrom && x.TrxDtTime < SepTo.AddDays(1))
                .Select(x => x.BatchNo).ToArrayAsync();
            Assert.Empty(stranded);
        }

        var list = await close.ListAsync();
        Assert.True(list.Succeeded, list.ErrorMessage);
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == SepFrom);
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Correct draft"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);

        var recreated = await saveNew(new DateTime(2026, 9, 6));
        var reupdated = await update(future.BatchNo, new DateTime(2026, 9, 6));
        Assert.True(recreated.Succeeded, recreated.Error);
        Assert.True(reupdated.Succeeded, reupdated.Error);
    }

    private async Task<int> GetWacPcPileIdAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.IvBalLocs
            .Where(b => b.ICode == "WAC-PC" && b.WhCode == "MAIN" && b.IStatus == "ACTIVE")
            .Select(b => b.Id).SingleAsync();
    }

    private static IvMiscIssueSaveRequest MiscIssueDraft(int balLocId, DateTime date) => new()
    {
        TrxDate = date,
        Lines =
        [
            new IvMiscIssueLineRequest
            {
                FromBalLocId = balLocId, ICode = "WAC-PC", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "PC_TEST"
            }
        ]
    };

    private static IvScrapSaveRequest ScrapDraft(int balLocId, DateTime date) => new()
    {
        TrxDate = date,
        Lines =
        [
            new IvScrapLineRequest
            {
                FromBalLocId = balLocId, ICode = "WAC-PC", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "DAMAGED"
            }
        ]
    };

    private static IvStockAdjustmentSaveRequest AdjustmentDraft(int balLocId, DateTime date) => new()
    {
        TrxDate = date,
        Lines =
        [
            new IvStockAdjustmentLineRequest
            {
                BalLocId = balLocId, ICode = "WAC-PC", Warehouse = "MAIN", Location = "BIN1",
                AdjustQty = -1m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "SHRINKAGE"
            }
        ]
    };

    private static IvStockTransferSaveRequest TransferDraft(int balLocId, DateTime date) => new()
    {
        TrxDate = date,
        Lines =
        [
            new IvStockTransferLineRequest
            {
                FromBalLocId = balLocId, ICode = "WAC-PC", FrWarehouse = "MAIN", FrLocation = "BIN1",
                ToWarehouse = "MAIN", ToLocation = "BIN2", LineNo = 1,
                Quantity = 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE"
            }
        ]
    };

    [Fact]
    public Task Zero_variance_stock_count_rollback_is_blocked_in_closed_period() =>
        ExerciseZeroVarianceStockCountPeriodCloseAsync(checkSqlRace: false);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_zero_variance_stock_count_serializes_with_period_close()
    {
        await PrepareSqlScratchAsync();
        await ExerciseZeroVarianceStockCountPeriodCloseAsync(checkSqlRace: true);
    }

    private async Task ExerciseZeroVarianceStockCountPeriodCloseAsync(bool checkSqlRace)
    {
        var countDate = new DateTime(2026, 9, 10);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (db.Database.IsSqlite())
                await db.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints=ON;");
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", countDate, 10m, 10m);
        var count = InventoryLedgerTestFixture.CreateStockCount(_factory, countDate, enableBackdatedReplay: false);
        var saved = await count.SaveAsync(new IvStockCountSaveRequest
        {
            CountDate = countDate, WHCode = "MAIN", IncludeZeroQty = true
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.True((await count.GenerateAsync(saved.Id, discardCounts: false)).Succeeded);
        var doc = await count.GetAsync(saved.CountNo!);
        Assert.True(doc.Succeeded, doc.ErrorMessage);
        var line = Assert.Single(doc.Document!.Lines);
        Assert.True((await count.SaveCountsAsync(saved.Id,
            [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = 10m }], null)).Succeeded);

        var close = CreatePeriodCloseService(TodayOct);
        async Task ReopenSeptemberAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == SepFrom);
            var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify stock count close"
            });
            Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        }

        if (checkSqlRace)
        {
            async Task CloseWhileCountWaitsAsync(bool postingCount)
            {
                var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var closeTask = Task.Run(async () =>
                {
                    using var observe = BranchStockTransactionLock.Observe(_ =>
                    {
                        acquired.TrySetResult();
                        if (!release.Task.Wait(TimeSpan.FromSeconds(30)))
                            throw new TimeoutException("The stock-count period-close test was not released.");
                    });
                    return await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
                });
                Task<IvStockCountOperationResult>? countTask = null;
                var waited = false;
                try
                {
                    await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    countTask = postingCount
                        ? count.PostAsync(saved.Id)
                        : count.RollbackAsync(saved.Id, "Concurrent closed-period rollback");
                    await Task.Delay(500);
                    waited = !countTask.IsCompleted;
                }
                finally
                {
                    release.TrySetResult();
                }

                var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(closed.Succeeded, closed.ErrorMessage);
                var result = await countTask!.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(waited, "The zero-variance stock count must wait for an in-progress close.");
                Assert.False(result.Succeeded);
                Assert.Contains("closed", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await using var db = await _factory.CreateDbContextAsync();
                var hdr = await db.IvStockCountHdrs.SingleAsync(h => h.Id == saved.Id);
                Assert.Equal(postingCount ? IvStockCountStatuses.Counted : IvStockCountStatuses.Posted, hdr.Status);
                Assert.Null(hdr.PostedBatchNo);
            }

            await CloseWhileCountWaitsAsync(postingCount: true);
            await ReopenSeptemberAsync();
            var postedOpen = await count.PostAsync(saved.Id);
            Assert.True(postedOpen.Succeeded, postedOpen.ErrorMessage);
            Assert.Null(postedOpen.PostedBatchNo);
            await CloseWhileCountWaitsAsync(postingCount: false);
            await ReopenSeptemberAsync();
            Assert.True((await count.RollbackAsync(saved.Id, "Reopened rollback")).Succeeded);
            Assert.True((await count.PostAsync(saved.Id)).Succeeded);
            var finalClose = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
            Assert.True(finalClose.Succeeded, finalClose.ErrorMessage);
            await using var finalDb = await _factory.CreateDbContextAsync();
            var snap = await finalDb.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .OrderByDescending(h => h.Revision).FirstAsync(h => h.PeriodKey == "2026-09");
            var snapLine = Assert.Single(snap.Lines, l => l.ItemCode == "WAC-PC");
            Assert.Equal((10m, 100m), (snapLine.ClosingQty, snapLine.ClosingValue));
            return;
        }

        var posted = await count.PostAsync(saved.Id);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        Assert.Null(posted.PostedBatchNo);

        var closeResult = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closeResult.Succeeded, closeResult.ErrorMessage);

        var blocked = await count.RollbackAsync(saved.Id, "Attempt closed-period rollback");
        Assert.False(blocked.Succeeded, "A zero-variance stock count must not roll back in a closed period.");
        Assert.Contains("closed", blocked.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var hdr = await db.IvStockCountHdrs.SingleAsync(h => h.Id == saved.Id);
            Assert.Equal(IvStockCountStatuses.Posted, hdr.Status);
            Assert.Null(hdr.RolledBackBy);
        }

        await ReopenSeptemberAsync();
        var rolledBack = await count.RollbackAsync(saved.Id, "Reopened period rollback");
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(IvStockCountStatuses.Counted, (await db.IvStockCountHdrs.SingleAsync(h => h.Id == saved.Id)).Status);

        var reposted = await count.PostAsync(saved.Id);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(IvStockCountStatuses.Posted, (await db.IvStockCountHdrs.SingleAsync(h => h.Id == saved.Id)).Status);
    }

    private async Task ExerciseValuationCountBoundaryAsync(string method)
    {
        var countDate = new DateTime(2026, 9, 10);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // SQLite stores decimals as text; these SQL Server numeric checks are exercised by the SQL case.
            if (db.Database.IsSqlite())
                await db.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints=ON;");
            if (method == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            else if (method == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "WAC-PC", 10m);
            }
            else
                await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "WAC-PC", countDate, 10m, 10m);
        var count = InventoryLedgerTestFixture.CreateStockCount(_factory, countDate, enableBackdatedReplay: true);
        var saved = await count.SaveAsync(new IvStockCountSaveRequest
        {
            CountDate = countDate, WHCode = "MAIN", IncludeZeroQty = true
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var generated = await count.GenerateAsync(saved.Id, discardCounts: false);
        Assert.True(generated.Succeeded, generated.ErrorMessage);
        var document = await count.GetAsync(saved.CountNo!);
        Assert.True(document.Succeeded, document.ErrorMessage);
        var line = Assert.Single(document.Document!.Lines);
        var counted = await count.SaveCountsAsync(saved.Id,
            [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = 6m }], null);
        Assert.True(counted.Succeeded, counted.ErrorMessage);
        var posted = await count.PostAsync(saved.Id);
        Assert.True(posted.Succeeded, posted.ErrorMessage);

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var service = new IvStockSummaryService(new IvStockInquiryRepository(_factory),
            InventoryTenantTestHelper.CreateTenantContext(), access.Object,
            new StockValuationReportService(_factory, new InventoryAsOfStockService()));

        async Task AssertReportAsync(DateTime date, decimal qty, decimal value)
        {
            var query = new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = date };
            var report = await service.SearchAsync(MenuCodes.InventoryStockValue, query);
            Assert.True(report.Succeeded, report.Message);
            var row = Assert.Single(report.Data!.Rows);
            Assert.Equal((qty, value, "RESOLVED"), (row.TotalQty, row.InventoryValue, row.ValuationStatus));
            var summary = await service.GetSummaryAsync(MenuCodes.InventoryStockValue, query);
            Assert.True(summary.Succeeded, summary.Message);
            Assert.Equal((value, 0), (summary.Data!.TotalValue, summary.Data.UnresolvedCount));
            var export = await service.ExportRowsAsync(MenuCodes.InventoryStockValue, query);
            Assert.True(export.Succeeded, export.Message);
            var exported = Assert.Single(export.Data!.Rows);
            Assert.Equal((qty, value), (exported.TotalQty, exported.InventoryValue));
        }

        await AssertReportAsync(countDate, 6m, 60m);
        var rolledBack = await count.RollbackAsync(saved.Id, "Verify count valuation");
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await AssertReportAsync(countDate, 10m, 100m);
        var reposted = await count.PostAsync(saved.Id);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await AssertReportAsync(countDate, 6m, 60m);
        var nextDate = countDate.AddDays(1);
        await PostMrAsync(receipt, "WAC-PC", nextDate, 2m, 20m);
        var nextValue = method == StockCostMethods.Standard ? 80m : 100m;
        await AssertReportAsync(countDate, 6m, 60m);
        await AssertReportAsync(nextDate, 8m, nextValue);

        var close = CreatePeriodCloseService(TodayOct);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        await AssertReportAsync(countDate, 6m, 60m);
        await AssertReportAsync(nextDate, 8m, nextValue);
        await AssertReportAsync(SepTo, 8m, nextValue);
    }

    [Fact]
    public Task Partial_close_refusal_keeps_backdated_receipt_and_rollback_open() =>
        ExercisePartialCloseAndReceiptAsync(null);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_partial_close_keeps_receipt_open_and_full_close_is_atomic()
    {
        var failure = new FailAfterCloseSaveInterceptor();
        await PrepareSqlScratchAsync(failure);
        await ExercisePartialCloseAndReceiptAsync(failure);
    }

    private async Task ExercisePartialCloseAndReceiptAsync(FailAfterCloseSaveInterceptor? failure)
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var today = new DateTime(2026, 9, 24);
        var premature = CreatePeriodCloseService(today);
        IvPeriodCloseRequest PartialClose() => new() { PeriodFrom = SepFrom, PeriodTo = new DateTime(2026, 9, 15) };
        var attempts = failure is null
            ? new[] { await premature.CloseAsync(PartialClose()) }
            : await Task.WhenAll(premature.CloseAsync(PartialClose()), premature.CloseAsync(PartialClose()));
        Assert.All(attempts, result => Assert.False(result.Succeeded));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Empty(await db.IvPeriodCloseHdrs.ToArrayAsync());
            Assert.Empty(await db.StockPeriodSnapshotHdrs.ToArrayAsync());
            Assert.Empty(await db.StockValuationPeriodSnapshotHdrs.ToArrayAsync());
        }

        // The earlier date is still open: post, roll back and repost a real WAC receipt.
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, today);
        var batch = await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 10), 10m, 10m);
        var rolledBack = await receipt.RollbackAsync([batch]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        var reposted = await receipt.PostAsync([batch]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);

        var close = CreatePeriodCloseService(TodayOct);
        IvPeriodCloseRequest FullClose() => new() { PeriodFrom = SepFrom, PeriodTo = SepTo };
        if (failure is not null)
        {
            failure.Arm();
            var error = await Assert.ThrowsAnyAsync<Exception>(() => close.CloseAsync(FullClose()));
            Assert.Contains("Injected close-save failure", error.ToString());
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Empty(await unchanged.IvPeriodCloseHdrs.ToArrayAsync());
            Assert.Empty(await unchanged.StockPeriodSnapshotHdrs.ToArrayAsync());
            Assert.Empty(await unchanged.StockValuationPeriodSnapshotHdrs.ToArrayAsync());
        }

        var closes = failure is null
            ? new[] { await close.CloseAsync(FullClose()) }
            : await Task.WhenAll(close.CloseAsync(FullClose()), close.CloseAsync(FullClose()));
        var closed = Assert.Single(closes, x => x.Succeeded);
        if (failure is not null)
            Assert.Single(closes, x => !x.Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var snapshot = await db.StockValuationPeriodSnapshotHdrs.Include(x => x.Lines)
                .SingleAsync(x => x.PeriodKey == "2026-09");
            var line = Assert.Single(snapshot.Lines, x => x.ItemCode == "WAC-PC");
            Assert.Equal(10m, line.ClosingQty);
            Assert.Equal(100m, line.ClosingValue);
        }
        var blocked = await receipt.RollbackAsync([batch]);
        Assert.False(blocked.Succeeded);
        Assert.Contains("closed", blocked.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        var header = (await close.GetAsync(closed.Id)).Document!.Header;
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = closed.Id, RowVersion = header.RowVersion, ReopenReason = "Correct receipt"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        var reversed = await receipt.RollbackAsync([batch]);
        Assert.True(reversed.Succeeded, reversed.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
            Assert.Equal(0m, state.OnHandBaseQty);
            Assert.Equal(0m, state.InventoryValue);
        }
    }

    [Fact]
    public async Task Reclose_order_protects_wac_valuation_and_snapshot_revisions()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var close = CreatePeriodCloseService(TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 8, 5), 10m, 10m);
        var august = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo });
        Assert.True(august.Succeeded, august.ErrorMessage);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 5), 5m, 20m);
        var september = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(september.Succeeded, september.ErrorMessage);

        async Task ReopenAsync(int id)
        {
            var header = (await close.GetAsync(id)).Document!.Header;
            var result = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = id, RowVersion = header.RowVersion, ReopenReason = "Correct both months"
            });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        await ReopenAsync(september.Id);
        await ReopenAsync(august.Id);
        var refused = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.False(refused.Succeeded);
        Assert.Contains("earlier", refused.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(2, await db.StockPeriodSnapshotHdrs.CountAsync());
            Assert.Equal(2, await db.StockValuationPeriodSnapshotHdrs.CountAsync());
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
            Assert.Equal(15m, state.OnHandBaseQty);
            Assert.Equal(200m, state.InventoryValue);
            Assert.All(await db.IvPeriodCloseHdrs.ToArrayAsync(), h => Assert.Equal(IvPeriodCloseStatuses.Reopened, h.Status));
        }

        var augustAgain = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo });
        Assert.True(augustAgain.Succeeded, augustAgain.ErrorMessage);
        var septemberAgain = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(septemberAgain.Succeeded, septemberAgain.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        var snapshots = await verify.StockValuationPeriodSnapshotHdrs.Include(x => x.Lines)
            .Where(x => x.Revision == 2).ToArrayAsync();
        Assert.Equal(2, snapshots.Length);
        Assert.Equal(100m, Assert.Single(Assert.Single(snapshots, x => x.PeriodKey == "2026-08").Lines).ClosingValue);
        Assert.Equal(200m, Assert.Single(Assert.Single(snapshots, x => x.PeriodKey == "2026-09").Lines).ClosingValue);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_reclose_order_serializes_and_save_failure_is_atomic()
    {
        var failure = new FailAfterCloseSaveInterceptor();
        await PrepareSqlScratchAsync(failure);
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var close = CreatePeriodCloseService(TodayOct);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 8, 5), 10m, 10m);
        var august = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo });
        Assert.True(august.Succeeded, august.ErrorMessage);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 9, 5), 5m, 20m);
        var september = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(september.Succeeded, september.ErrorMessage);
        foreach (var id in new[] { september.Id, august.Id })
        {
            var header = (await close.GetAsync(id)).Document!.Header;
            var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = id, RowVersion = header.RowVersion, ReopenReason = "Correct both months"
            });
            Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        }

        IvPeriodCloseRequest AugustClose() => new() { PeriodFrom = AugFrom, PeriodTo = AugTo };
        IvPeriodCloseRequest SeptemberClose() => new() { PeriodFrom = SepFrom, PeriodTo = SepTo };
        var refused = await close.CloseAsync(SeptemberClose());
        Assert.False(refused.Succeeded);
        Assert.Contains("earlier", refused.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        failure.Arm();
        var error = await Assert.ThrowsAnyAsync<Exception>(() => close.CloseAsync(AugustClose()));
        Assert.Contains("Injected close-save failure", error.ToString());
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.All(await db.IvPeriodCloseHdrs.ToArrayAsync(), h => Assert.Equal(IvPeriodCloseStatuses.Reopened, h.Status));
            Assert.Equal(2, await db.StockValuationPeriodSnapshotHdrs.CountAsync());
            Assert.Equal(2, await db.StockPeriodSnapshotHdrs.CountAsync());
        }

        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlier = Task.Run(async () =>
        {
            using var observer = BranchStockTransactionLock.Observe(_ =>
            {
                acquired.TrySetResult();
                if (!release.Task.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Earlier close was not released.");
            });
            return await close.CloseAsync(AugustClose());
        });
        Task<IvPeriodCloseResult>? later = null;
        var waited = false;
        try
        {
            await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
            later = close.CloseAsync(SeptemberClose());
            await Task.Delay(500);
            waited = !later.IsCompleted;
        }
        finally { release.TrySetResult(); }
        var earlierResult = await earlier.WaitAsync(TimeSpan.FromSeconds(45));
        Assert.True(earlierResult.Succeeded, earlierResult.ErrorMessage);
        Assert.True(waited, "The later close must wait for the earlier close's branch lock.");
        Assert.NotNull(later);
        var laterResult = await later.WaitAsync(TimeSpan.FromSeconds(45));
        Assert.True(laterResult.Succeeded, laterResult.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var snapshots = await db.StockValuationPeriodSnapshotHdrs.Include(x => x.Lines)
                .Where(x => x.Revision == 2).ToArrayAsync();
            Assert.Equal(2, snapshots.Length);
            Assert.Equal(100m, Assert.Single(Assert.Single(snapshots, x => x.PeriodKey == "2026-08").Lines).ClosingValue);
            Assert.Equal(200m, Assert.Single(Assert.Single(snapshots, x => x.PeriodKey == "2026-09").Lines).ClosingValue);
        }
    }

    [Fact]
    public async Task Wac_close_blocks_replay_until_reopen_rejects_negative_historical_then_reclose_and_next_close_reconcile()
    {
        await using (var seedDb = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(seedDb);

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);
        var closeSvc = CreatePeriodCloseService(TodayOct);

        // Aug 5: Receipt 10 @ 10 = 100; Aug 15: Issue 6 @ 10 = 60 -> Ending = 4 qty, 40 value
        var r1 = await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 8, 5, 9, 0, 0), 10m, 10m);
        var i1 = await PostMiAsync(mi, "WAC-PC", new DateTime(2026, 8, 15, 9, 0, 0), 6m);

        var closeAug1 = await closeSvc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo });
        Assert.True(closeAug1.Succeeded, closeAug1.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var qtySnap1 = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-08" && h.Revision == 1);
            var valSnap1 = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-08" && h.Revision == 1);
            Assert.Equal(4m, Assert.Single(qtySnap1.Lines, l => l.LedgerArea == "INVENTORY" && l.ItemCode == "WAC-PC").BaseQty);
            var vLine1 = Assert.Single(valSnap1.Lines, l => l.ItemCode == "WAC-PC");
            Assert.Equal(4m, vLine1.ClosingQty);
            Assert.Equal(40m, vLine1.ClosingValue);
        }

        // Closed August blocks both backdated MR creation and MI rollback atomically
        var closedMrDraft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = new DateTime(2026, 8, 3, 9, 0, 0),
            Lines = [new() { ICode = "WAC-PC", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m, Uom = "EA", UnitPrice = 20m, PriceConfirmed = true, IClassCode = "RAW", IStatus = "ACTIVE", Reason = "REPLAY" }]
        });
        Assert.False(closedMrDraft.Succeeded);
        Assert.Contains("closed inventory period", closedMrDraft.ErrorMessage);

        var closedRb = await mi.RollbackAsync([i1]);
        Assert.False(closedRb.Succeeded);
        Assert.Contains("closed inventory period", closedRb.ErrorMessage);

        // Reopen August
        var list = await closeSvc.ListAsync();
        Assert.True(list.Succeeded);
        var augHdr = Assert.Single(list.ListPage!.Headers);
        var reopen = await closeSvc.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = augHdr.Id,
            RowVersion = augHdr.RowVersion,
            ReopenReason = "Admit late August receipt"
        });
        Assert.True(reopen.Succeeded, reopen.ErrorMessage);

        // Negative historical stock attempt while reopened: live balance is +4, but Aug 3 had 0 -> MI -3 must fail atomically
        int wacBalId;
        await using (var balDb = await _factory.CreateDbContextAsync())
            wacBalId = await balDb.IvBalLocs.Where(b => b.ICode == "WAC-PC").Select(b => b.Id).SingleAsync();
        var negMiDraft = await mi.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = new DateTime(2026, 8, 3, 8, 0, 0),
            Lines = [new() { FromBalLocId = wacBalId, ICode = "WAC-PC", FrWarehouse = "MAIN", FrLocation = "BIN1", Quantity = 3m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "HIST_NEG" }]
        });
        Assert.True(negMiDraft.Succeeded, negMiDraft.ErrorMessage);
        var negMiPost = await mi.PostAsync([negMiDraft.BatchNo]);
        Assert.False(negMiPost.Succeeded);
        await using (var checkDb = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(4m, await checkDb.IvBalLocs.Where(b => b.ICode == "WAC-PC").SumAsync(b => b.StdQty));
            var st = await checkDb.StockCostStates.SingleAsync(s => s.ItemCode == "WAC-PC" && s.CostMethod == StockCostMethods.MovingAverage);
            Assert.Equal(4m, st.OnHandBaseQty);
            Assert.Equal(40m, st.InventoryValue);
            // Delete unposted draft so reclose can proceed
            var bNeg = await checkDb.IvTrxBatches.SingleAsync(b => b.BatchNo == negMiDraft.BatchNo);
            checkDb.IvTrxBatchDetails.RemoveRange(checkDb.IvTrxBatchDetails.Where(d => d.BatchId == bNeg.Id));
            checkDb.IvTrxBatches.Remove(bNeg);
            await checkDb.SaveChangesAsync();
        }

        // Valid backdated MR on Aug 3 (+10 @ 20 = 200): before Aug 5 (+10 @ 10 = 100) and Aug 15 (-6)
        // New WAC before Aug 15 = 300 / 20 = 15.00 -> Aug 15 MI repriced to -90 -> Ending = 14 qty, 210 value
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 8, 3, 9, 0, 0), 10m, 20m);

        // Reclose August -> must append Revision = 2 physical & valuation snapshots with updated totals
        var recloseAug = await closeSvc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo });
        Assert.True(recloseAug.Succeeded, recloseAug.ErrorMessage);

        // Close contiguous September (no new movements; verifies carry-forward from reclosed August)
        var closeSep = await closeSvc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closeSep.Succeeded, closeSep.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var st = await db.StockCostStates.SingleAsync(s => s.ItemCode == "WAC-PC" && s.CostMethod == StockCostMethods.MovingAverage);
            Assert.Equal(14m, st.OnHandBaseQty);
            Assert.Equal(210m, st.InventoryValue);

            var qtySnap2 = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-08" && h.Revision == 2);
            Assert.Equal(14m, Assert.Single(qtySnap2.Lines, l => l.LedgerArea == "INVENTORY" && l.ItemCode == "WAC-PC").BaseQty);

            var valSnap2 = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-08" && h.Revision == 2);
            var augLine2 = Assert.Single(valSnap2.Lines, l => l.ItemCode == "WAC-PC");
            Assert.Equal(14m, augLine2.ClosingQty);
            Assert.Equal(210m, augLine2.ClosingValue);

            var sepCloseLine = await db.IvPeriodCloseBals
                .Include(b => b.Header)
                .SingleAsync(b => b.Header.PeriodFrom == SepFrom && b.ICode == "WAC-PC");
            Assert.Equal(14m, sepCloseLine.OpeningQty);
            Assert.Equal(0m, sepCloseLine.OpeningAdjustQty);
            Assert.Equal(14m, sepCloseLine.ClosingQty);
            Assert.True(sepCloseLine.CarryForwardOk);

            var sepValSnap = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == 1);
            var sepLine = Assert.Single(sepValSnap.Lines, l => l.ItemCode == "WAC-PC");
            Assert.Equal(14m, sepLine.OpeningQty);
            Assert.Equal(210m, sepLine.OpeningValue);
            Assert.Equal(14m, sepLine.ClosingQty);
            Assert.Equal(210m, sepLine.ClosingValue);
        }
    }

    [Fact]
    public async Task Wac_closed_august_allows_open_september_backdated_replay_without_mutating_august()
    {
        await using (var seedDb = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(seedDb);

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);
        var closeSvc = CreatePeriodCloseService(TodayOct);

        // Aug 10: +10 @ 10; Aug 20: -6 -> Aug closing = 4 qty, 40 value
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 8, 10, 9, 0, 0), 10m, 10m);
        await PostMiAsync(mi, "WAC-PC", new DateTime(2026, 8, 20, 9, 0, 0), 6m);
        Assert.True((await closeSvc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo })).Succeeded);

        // Open September: Sep 5 +6 @ 20 (total 10 qty, 160 val), Sep 12 -5 (cost 80 -> 5 qty, 80 val),
        // then backdated Sep 3 +10 @ 25 -> total before Sep 12 = 40+250+120 = 410 / 20 = 20.50 -> Sep 12 -102.50 -> ending 15 qty, 307.50 value
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 5, 9, 0, 0), 6m, 20m);
        await PostMiAsync(mi, "WAC-PC", new DateTime(2026, 9, 12, 9, 0, 0), 5m);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 3, 9, 0, 0), 10m, 25m);

        var closeSep = await closeSvc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closeSep.Succeeded, closeSep.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var augSnap = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
            .SingleAsync(h => h.PeriodKey == "2026-08" && h.Revision == 1);
        var augLine = Assert.Single(augSnap.Lines, l => l.ItemCode == "WAC-PC");
        Assert.Equal(4m, augLine.ClosingQty);
        Assert.Equal(40m, augLine.ClosingValue);

        var sepSnap = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
            .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == 1);
        var sepLine = Assert.Single(sepSnap.Lines, l => l.ItemCode == "WAC-PC");
        Assert.Equal(4m, sepLine.OpeningQty);
        Assert.Equal(40m, sepLine.OpeningValue);
        Assert.Equal(15m, sepLine.ClosingQty);
        Assert.Equal(307.50m, sepLine.ClosingValue);
        var closeHeader = await db.IvPeriodCloseHdrs.SingleAsync(h => h.PeriodFrom == SepFrom);
        Assert.Equal((sepLine.OpeningValue, sepLine.InValue, sepLine.OutValue, sepLine.ClosingValue),
            (closeHeader.TotalOpeningValue, closeHeader.TotalInValue,
                closeHeader.TotalOutValue, closeHeader.TotalClosingValue));

        // Older close headers can contain the former estimates. All public readers must use the
        // sealed generation without rewriting those stored historical rows.
        await db.IvPeriodCloseHdrs.Where(h => h.Id == closeHeader.Id).ExecuteUpdateAsync(s => s
            .SetProperty(h => h.TotalOpeningValue, 999m)
            .SetProperty(h => h.TotalInValue, 999m)
            .SetProperty(h => h.TotalOutValue, 999m)
            .SetProperty(h => h.TotalClosingValue, 999m));
        void AssertReported(IvPeriodCloseHeaderRow row)
        {
            Assert.True(row.HasAuthoritativeValuation);
            Assert.Equal(sepLine.AdjustmentValue, row.TotalAdjustmentValue);
            Assert.Equal((sepLine.OpeningValue, sepLine.InValue, sepLine.OutValue, sepLine.ClosingValue),
                (row.TotalOpeningValue, row.TotalInValue, row.TotalOutValue, row.TotalClosingValue));
            Assert.Equal(row.TotalClosingValue, row.TotalOpeningValue + row.TotalInValue
                + row.TotalAdjustmentValue - row.TotalOutValue);
        }
        AssertReported(Assert.Single((await closeSvc.ListAsync()).ListPage!.Headers, h => h.Id == closeHeader.Id));
        AssertReported((await closeSvc.GetAsync(closeHeader.Id)).Document!.Header);
        AssertReported((await closeSvc.InquiryAsync(closeHeader.Id)).InquiryPage!.Header);
        AssertReported(Assert.Single((await closeSvc.ListInquiryPeriodsAsync()).ListPage!.Headers, h => h.Id == closeHeader.Id));
        var restricted = CreatePeriodCloseService(TodayOct, denyPrice: true);
        var restrictedDocument = (await restricted.GetAsync(closeHeader.Id)).Document!;
        var restrictedInquiry = (await restricted.InquiryAsync(closeHeader.Id)).InquiryPage!;
        var restrictedHeaders = new[]
        {
            Assert.Single((await restricted.ListAsync()).ListPage!.Headers, h => h.Id == closeHeader.Id),
            Assert.Single((await restricted.ListInquiryPeriodsAsync()).ListPage!.Headers, h => h.Id == closeHeader.Id),
            restrictedDocument.Header, restrictedInquiry.Header
        };
        Assert.All(restrictedHeaders, h =>
        {
            Assert.Null(h.TotalOpeningValue);
            Assert.Null(h.TotalInValue);
            Assert.Null(h.TotalOutValue);
            Assert.Null(h.TotalAdjustmentValue);
            Assert.Null(h.TotalClosingValue);
            Assert.Null(h.LastReopenClosingValue);
        });
        Assert.All(restrictedDocument.Lines.Concat(restrictedInquiry.Lines), line =>
        {
            Assert.Null(line.UnitPrice);
            Assert.Null(line.ClosingValue);
        });
        Assert.Equal(15m, Assert.Single(restrictedInquiry.Lines).ClosingQty);
        Assert.Equal(999m, await db.IvPeriodCloseHdrs.AsNoTracking().Where(h => h.Id == closeHeader.Id)
            .Select(h => h.TotalOpeningValue).SingleAsync());
        await db.StockLedgerEpochs.Where(e => e.Status == StockLedgerEpochStatuses.Active)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, StockLedgerEpochStatuses.Retired));
        // Retiring a populated V2 epoch leaves sealed valuation history outside any active ledger,
        // so stored close-header estimates are withheld rather than shown as authoritative.
        var withoutActiveEpoch = Assert.Single((await closeSvc.ListAsync()).ListPage!.Headers, h => h.Id == closeHeader.Id);
        Assert.False(withoutActiveEpoch.HasAuthoritativeValuation);
        Assert.Null(withoutActiveEpoch.TotalAdjustmentValue);
        Assert.Null(withoutActiveEpoch.TotalOpeningValue);
        Assert.Null(withoutActiveEpoch.TotalClosingValue);
        var withoutActiveDoc = (await closeSvc.GetAsync(closeHeader.Id)).Document!;
        var withoutActiveInquiry = (await closeSvc.InquiryAsync(closeHeader.Id)).InquiryPage!;
        Assert.Null(withoutActiveDoc.Header.TotalClosingValue);
        Assert.Null(withoutActiveInquiry.Header.TotalClosingValue);
        Assert.All(withoutActiveDoc.Lines.Concat(withoutActiveInquiry.Lines), line =>
        {
            Assert.Equal(15m, line.ClosingQty);
            Assert.Null(line.UnitPrice);
            Assert.Null(line.ClosingValue);
        });
        await db.StockLedgerEpochs.Where(e => e.Status == StockLedgerEpochStatuses.Retired)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, StockLedgerEpochStatuses.Active));
        AssertReported(Assert.Single((await closeSvc.ListAsync()).ListPage!.Headers, h => h.Id == closeHeader.Id));
        var restoredInquiryLine = Assert.Single((await closeSvc.InquiryAsync(closeHeader.Id)).InquiryPage!.Lines);
        Assert.NotNull(restoredInquiryLine.UnitPrice);
        Assert.NotNull(restoredInquiryLine.ClosingValue);

        var st = await db.StockCostStates.SingleAsync(s => s.ItemCode == "WAC-PC" && s.CostMethod == StockCostMethods.MovingAverage);
        Assert.Equal(15m, st.OnHandBaseQty);
        Assert.Equal(307.50m, st.InventoryValue);
    }

    [Fact]
    public async Task Wac_close_report_includes_movements_of_fully_consumed_stock()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 5), 10m, 10m);
        await PostMiAsync(mi, "WAC-PC", new DateTime(2026, 9, 10), 10m);
        var close = CreatePeriodCloseService(TodayOct);
        var result = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(result.Succeeded, result.ErrorMessage);
        var document = (await close.GetAsync(result.Id)).Document!;
        Assert.Empty(document.Lines); // The physical inquiry intentionally omits zero closers.
        Assert.True(document.Header.HasAuthoritativeValuation);
        Assert.Equal((0m, 100m, 100m, 0m), (document.Header.TotalOpeningValue,
            document.Header.TotalInValue, document.Header.TotalOutValue, document.Header.TotalClosingValue));
    }


    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public Task Valuation_report_includes_later_dated_movements_below_snapshot_watermark(string method) =>
        ExerciseValuationSnapshotWatermarkAsync(method);

    private async Task ExerciseValuationSnapshotWatermarkAsync(string method)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (method == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            else if (method == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "WAC-PC", 10m);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "FIFO-PC", 10m);
            }
            else
                await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        }

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 5, 9, 0, 0), 10m, 10m);
        var octoberReceipt = await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 10, 5, 9, 0, 0), 4m, 20m);
        // A different item is posted in September after the October receipt. Its higher
        // sequence belongs in September's snapshot; the October receipt does not.
        var laterSeptemberReceipt = await PostMrAsync(mr, "FIFO-PC", new DateTime(2026, 9, 10, 9, 0, 0), 5m, 10m);
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var service = new IvStockSummaryService(new IvStockInquiryRepository(_factory),
            InventoryTenantTestHelper.CreateTenantContext(), access.Object,
            new StockValuationReportService(_factory, new InventoryAsOfStockService()));

        async Task AssertReportAsync(DateTime date, decimal qty, decimal value, string item = "WAC-PC")
        {
            var query = new IvStockSummaryQuery { ICode = item, AsOfDate = date, IncludeZeroQty = qty == 0m };
            var result = await service.SearchAsync(MenuCodes.InventoryStockValue, query);
            Assert.True(result.Succeeded, result.Message);
            var row = Assert.Single(result.Data!.Rows);
            Assert.Equal((qty, value, "RESOLVED"), (row.TotalQty, row.InventoryValue, row.ValuationStatus));
            var summary = await service.GetSummaryAsync(MenuCodes.InventoryStockValue, query);
            Assert.True(summary.Succeeded, summary.Message);
            Assert.Equal((value, 0), (summary.Data!.TotalValue, summary.Data.UnresolvedCount));
            var export = await service.ExportRowsAsync(MenuCodes.InventoryStockValue, query);
            Assert.True(export.Succeeded, export.Message);
            Assert.Equal((qty, value), (Assert.Single(export.Data!.Rows).TotalQty, export.Data.Rows[0].InventoryValue));
        }

        var octoberValue = method == StockCostMethods.Standard ? 140m : 180m;
        await AssertReportAsync(new DateTime(2026, 10, 6), 14m, octoberValue);
        var close = CreatePeriodCloseService(TodayOct);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var postingId = await db.IvTrxHistories.Where(h => h.BatchNo == octoberReceipt && h.EntryRole == "ORIGINAL")
                .Select(h => h.StockPostingId).SingleAsync();
            var octoberSequence = await db.StockPostings.Where(p => p.Id == postingId).Select(p => p.PostingSequence).SingleAsync();
            var snapshot = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == 1);
            Assert.True(octoberSequence < snapshot.PostingSequenceWatermark);
            var septemberLine = Assert.Single(snapshot.Lines, l => l.ItemCode == "WAC-PC");
            Assert.Equal((10m, 100m), (septemberLine.ClosingQty, septemberLine.ClosingValue));
        }
        await AssertReportAsync(SepTo, 10m, 100m);
        await AssertReportAsync(new DateTime(2026, 10, 6), 14m, octoberValue);

        var header = Assert.Single((await close.ListAsync()).ListPage!.Headers, h => h.PeriodFrom == SepFrom);
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify valuation snapshot"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        var rolledBack = await mr.RollbackAsync([laterSeptemberReceipt]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await AssertReportAsync(new DateTime(2026, 10, 6), 14m, octoberValue);
        await AssertReportAsync(new DateTime(2026, 10, 6), 0m, 0m, "FIFO-PC");
        var reposted = await mr.PostAsync([laterSeptemberReceipt]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await AssertReportAsync(new DateTime(2026, 10, 6), 5m, 50m, "FIFO-PC");
        var reclosed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(reclosed.Succeeded, reclosed.ErrorMessage);
        await AssertReportAsync(new DateTime(2026, 10, 6), 14m, octoberValue);

        // A movement posted after the snapshot must be added exactly once as well.
        var nextReceipt = await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 10, 8, 9, 0, 0), 3m, 10m);
        await AssertReportAsync(new DateTime(2026, 10, 6), 14m, octoberValue);
        await AssertReportAsync(new DateTime(2026, 10, 10), 17m, octoberValue + 30m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "WAC-PC" && s.CostMethod == method);
            Assert.Equal((17m, octoberValue + 30m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(17m, await db.IvBalLocs.Where(b => b.ICode == "WAC-PC").SumAsync(b => b.StdQty));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "WAC-PC").ToArrayAsync();
                Assert.Equal((17m, octoberValue + 30m), (layers.Sum(l => l.RemainingQty), layers.Sum(l => l.RemainingValue)));
            }
        }
        var undoOctober = await mr.RollbackAsync([nextReceipt]);
        Assert.True(undoOctober.Succeeded, undoOctober.ErrorMessage);
        await AssertReportAsync(new DateTime(2026, 10, 10), 14m, octoberValue);
        var redoOctober = await mr.PostAsync([nextReceipt]);
        Assert.True(redoOctober.Succeeded, redoOctober.ErrorMessage);
        await AssertReportAsync(new DateTime(2026, 10, 10), 17m, octoberValue + 30m);
        await AssertReportAsync(SepTo, 10m, 100m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_wac_valuation_snapshot_includes_earlier_sequence_later_movement()
    {
        await PrepareSqlScratchAsync();
        await ExerciseValuationSnapshotWatermarkAsync(StockCostMethods.MovingAverage);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_standard_valuation_snapshot_includes_earlier_sequence_later_movement()
    {
        await PrepareSqlScratchAsync();
        await ExerciseValuationSnapshotWatermarkAsync(StockCostMethods.Standard);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_fifo_valuation_snapshot_includes_earlier_sequence_later_movement()
    {
        await PrepareSqlScratchAsync();
        await ExerciseValuationSnapshotWatermarkAsync(StockCostMethods.Fifo);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Inventory_receipt_refuses_new_batch_with_unreversed_posting(string method)
    {
        await ExerciseUnreversedInventoryPostingAsync(method, concurrent: false);
    }

    private async Task ExerciseUnreversedInventoryPostingAsync(string method, bool concurrent)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (method == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            else if (method == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "WAC-PC", 10m);
            }
            else
                await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        var batch = await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 10, 5, 9, 0, 0), 4m, 10m);
        var posted = await CaptureInventoryLedgerStateAsync(batch);
        var retry = await receipt.PostAsync([batch]);
        Assert.True(retry.Succeeded, retry.ErrorMessage);
        Assert.Equal(posted, await CaptureInventoryLedgerStateAsync(batch));

        // Simulate inconsistent document status without changing the sealed original posting.
        int revision;
        (decimal Qty, decimal Value) layers;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var header = await db.IvTrxBatches.SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.BatchNo == batch);
            revision = await db.IvTrxBatchDetails.Where(x => x.BatchId == header.Id).Select(x => x.DocumentRevision).SingleAsync();
            var fifo = await db.StockFifoLayers.ToArrayAsync();
            layers = (fifo.Sum(x => x.RemainingQty), fifo.Sum(x => x.RemainingValue));
            header.BatchStatus = IvBatchStatuses.New;
            await db.SaveChangesAsync();
        }
        var before = await CaptureInventoryLedgerStateAsync(batch);
        var attempts = concurrent
            ? await Task.WhenAll(receipt.PostAsync([batch]), receipt.PostAsync([batch]))
            : [await receipt.PostAsync([batch])];
        Assert.All(attempts, result =>
        {
            Assert.False(result.Succeeded, result.ErrorMessage);
            Assert.Contains("reconciliation", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal(before, await CaptureInventoryLedgerStateAsync(batch));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var header = await db.IvTrxBatches.SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.BatchNo == batch);
            Assert.Equal(revision, await db.IvTrxBatchDetails.Where(x => x.BatchId == header.Id).Select(x => x.DocumentRevision).SingleAsync());
            var fifo = await db.StockFifoLayers.ToArrayAsync();
            Assert.Equal(layers, (fifo.Sum(x => x.RemainingQty), fifo.Sum(x => x.RemainingValue)));
            header.BatchStatus = IvBatchStatuses.Posted;
            await db.SaveChangesAsync();
        }

        // Once the test restores the matching status, a real rollback and repost remain valid.
        var rollback = await receipt.RollbackAsync([batch]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        var afterRollback = await CaptureInventoryLedgerStateAsync(batch);
        Assert.Equal((0m, 0m, 0m), (afterRollback.Qty, afterRollback.CostQty, afterRollback.Value));
        var repost = await receipt.PostAsync([batch]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        var afterRepost = await CaptureInventoryLedgerStateAsync(batch);
        Assert.Equal((posted.Qty, posted.CostQty, posted.Value), (afterRepost.Qty, afterRepost.CostQty, afterRepost.Value));
    }

    [Fact]
    public async Task Inventory_receipt_refuses_orphaned_sealed_posting_without_history()
    {
        await ExerciseOrphanedInventoryPostingAsync(concurrent: false);
    }

    private async Task ExerciseOrphanedInventoryPostingAsync(bool concurrent)
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        var date = new DateTime(2026, 10, 5, 9, 0, 0);
        var draft = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = date,
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "WAC-PC", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 4m,
                Uom = "EA", UnitPrice = 10m, PriceConfirmed = true, IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ORPHAN_TEST"
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        // Construct an inconsistent sealed root with no inventory history. Production must not
        // invent a new revision and assume that an unknown prior effect is safe to repeat.
        await using (var db = await _factory.CreateDbContextAsync())
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var coordinator = InventoryLedgerTestFixture.CreateCoordinator(_factory);
            var command = await InventoryStockPostingCommandFactory.CreateAsync(
                db, "DEMO", "HQ", draft.BatchNo, reversal: false, date, CancellationToken.None);
            var begin = await coordinator.BeginInTransactionAsync(db, command);
            Assert.Null(begin.Error);
            Assert.NotNull(begin.Context);
            await coordinator.CompleteInTransactionAsync(begin.Context!);
            await tx.CommitAsync();
        }
        var before = await CaptureInventoryLedgerStateAsync(draft.BatchNo);
        Assert.Equal((0m, 0m, 0m, 0, 1, 0),
            (before.Qty, before.CostQty, before.Value, before.Histories, before.Postings, before.Facts));
        var attempts = concurrent
            ? await Task.WhenAll(receipt.PostAsync([draft.BatchNo]), receipt.PostAsync([draft.BatchNo]))
            : [await receipt.PostAsync([draft.BatchNo])];
        Assert.All(attempts, result =>
        {
            Assert.False(result.Succeeded, result.ErrorMessage);
            Assert.Contains("reconciliation", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal(before, await CaptureInventoryLedgerStateAsync(draft.BatchNo));
        await using var check = await _factory.CreateDbContextAsync();
        var batchId = await check.IvTrxBatches.Where(x => x.BatchNo == draft.BatchNo).Select(x => x.Id).SingleAsync();
        Assert.Equal(0, await check.IvTrxBatchDetails.Where(x => x.BatchId == batchId).Select(x => x.DocumentRevision).SingleAsync());
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_inventory_receipt_refuses_concurrent_unreversed_reposts()
    {
        await PrepareSqlScratchAsync();
        await ExerciseOrphanedInventoryPostingAsync(concurrent: true);
    }

    [Theory]
    [InlineData("coordinator", false)]
    [InlineData("coordinator", true)]
    [InlineData("history", false)]
    [InlineData("history", true)]
    [InlineData("valuation", false)]
    [InlineData("valuation", true)]
    public async Task Inventory_post_and_rollback_refuse_missing_active_ledger_services(string missing, bool rollback)
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        await ExerciseMissingInventoryLedgerServiceAsync(missing, rollback, concurrent: false);
    }

    private IvInventoryPostingService CreatePostingWithMissingService(string missing)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        IStockPostingCoordinator? coordinator = missing == "coordinator" ? null
            : missing == "valuation"
                ? new StockPostingCoordinator(_factory, tenant, new BranchStockTransactionLock(),
                    new StockPeriodGuard(), new NoActiveStockFreezeGuard(), valuation: null)
                : InventoryLedgerTestFixture.CreateCoordinator(_factory);
        return new IvInventoryPostingService(_factory, tenant, access.Object,
            new IvStockPostingRepository(), new IvStockCommonRepository(_factory), new PoOrderRepository(),
            NullLogger<IvInventoryPostingService>.Instance, new FixedCurrentDateService(TodayOct),
            historyWriter: missing == "history" ? null : new IvInventoryHistoryWriter(),
            coordinator: coordinator, approval: TestDisabledProcurementApprovalGuard.Instance);
    }

    private async Task ExerciseMissingInventoryLedgerServiceAsync(string missing, bool rollback, bool concurrent)
    {
        var good = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        var draft = await good.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = new DateTime(2026, 10, 5, 9, 0, 0),
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "WAC-PC", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 4m,
                Uom = "EA", UnitPrice = 10m, PriceConfirmed = true, IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "MISSING_LEDGER_TEST"
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        if (rollback)
        {
            var posted = await good.PostAsync([draft.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        var before = await CaptureInventoryLedgerStateAsync(draft.BatchNo);
        var broken = CreatePostingWithMissingService(missing);
        async Task<IvInventoryPostingResult> Attempt() => rollback
            ? await broken.RollbackAsync(IvTrxTypes.MiscellaneousReceipt, [draft.BatchNo])
            : await broken.PostAsync(IvTrxTypes.MiscellaneousReceipt, [draft.BatchNo]);
        var attempts = concurrent ? await Task.WhenAll(Attempt(), Attempt()) : [await Attempt()];
        Assert.All(attempts, result => Assert.False(result.Succeeded, result.ErrorMessage));
        Assert.Equal(before, await CaptureInventoryLedgerStateAsync(draft.BatchNo));

        if (!rollback)
        {
            var posted = await good.PostAsync([draft.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        var reversed = await good.RollbackAsync([draft.BatchNo]);
        Assert.True(reversed.Succeeded, reversed.ErrorMessage);
        var reposted = await good.PostAsync([draft.BatchNo]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
    }

    private async Task<(string? Status, decimal Qty, decimal CostQty, decimal Value, int Histories, int Postings, int Facts, int Layers)>
        CaptureInventoryLedgerStateAsync(int batchNo)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var status = await db.IvTrxBatches.Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.BatchNo == batchNo)
            .Select(x => x.BatchStatus).SingleAsync();
        var balances = await db.IvBalLocs.Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.ICode == "WAC-PC").ToArrayAsync();
        var states = await db.StockCostStates.Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.ItemCode == "WAC-PC").ToArrayAsync();
        return (status, balances.Sum(x => x.StdQty), states.Sum(x => x.OnHandBaseQty), states.Sum(x => x.InventoryValue),
            await db.IvTrxHistories.CountAsync(), await db.StockPostings.CountAsync(),
            await db.StockValuationFacts.CountAsync(), await db.StockFifoLayers.CountAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inventory_v2_rollback_refuses_inactive_epoch(bool coordinatorMissing)
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var good = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        var batch = await PostMrAsync(good, "WAC-PC", new DateTime(2026, 10, 5, 9, 0, 0), 4m, 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var epoch = await db.StockLedgerEpochs.SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ");
            epoch.Status = StockLedgerEpochStatuses.Retired;
            await db.SaveChangesAsync();
        }
        var before = await CaptureInventoryLedgerStateAsync(batch);
        var posting = coordinatorMissing ? CreatePostingWithMissingService("coordinator")
            : InventoryLedgerTestFixture.CreateInventoryPosting(_factory);
        var result = await posting.RollbackAsync(IvTrxTypes.MiscellaneousReceipt, [batch]);
        Assert.False(result.Succeeded, result.ErrorMessage);
        Assert.Equal(before, await CaptureInventoryLedgerStateAsync(batch));
    }

    [Fact]
    public async Task Legacy_inventory_post_and_rollback_remain_available_without_an_active_epoch()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var epoch = await db.StockLedgerEpochs.SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ");
            epoch.Status = StockLedgerEpochStatuses.Retired;
            await db.SaveChangesAsync();
        }
        var good = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        var draft = await good.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = new DateTime(2026, 10, 5, 9, 0, 0),
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "WAC-PC", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 4m,
                Uom = "EA", UnitPrice = 10m, PriceConfirmed = true, IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "LEGACY_LEDGER_TEST"
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var legacy = CreatePostingWithMissingService("coordinator");
        var post = await legacy.PostAsync(IvTrxTypes.MiscellaneousReceipt, [draft.BatchNo]);
        Assert.True(post.Succeeded, post.ErrorMessage);
        var rollback = await legacy.RollbackAsync(IvTrxTypes.MiscellaneousReceipt, [draft.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Empty(await check.StockPostings.ToArrayAsync());
        Assert.Equal(0m, (await check.IvBalLocs.Where(x => x.ICode == "WAC-PC").ToArrayAsync()).Sum(x => x.StdQty));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_missing_inventory_history_waits_for_branch_before_epoch_lock()
    {
        await PrepareSqlScratchAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var good = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        var draft = await good.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = new DateTime(2026, 10, 5, 9, 0, 0),
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "WAC-PC", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 4m,
                Uom = "EA", UnitPrice = 10m, PriceConfirmed = true, IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "LOCK_ORDER_TEST"
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var epoch = await db.StockLedgerEpochs.SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ");
            epoch.Status = StockLedgerEpochStatuses.Retired;
            await db.SaveChangesAsync();
        }
        var before = await CaptureInventoryLedgerStateAsync(draft.BatchNo);
        await using var held = await _factory.CreateDbContextAsync();
        await using var heldTx = await held.Database.BeginTransactionAsync();
        await new BranchStockTransactionLock().AcquireAsync(held, "DEMO", "HQ");
        await using var waiting = await _factory.CreateDbContextAsync();
        await using var waitingTx = await waiting.Database.BeginTransactionAsync();
        await using var sessionCommand = waiting.Database.GetDbConnection().CreateCommand();
        sessionCommand.Transaction = waitingTx.GetDbTransaction();
        sessionCommand.CommandText = "SELECT @@SPID";
        var sessionId = Convert.ToInt32(await sessionCommand.ExecuteScalarAsync());
        var broken = CreatePostingWithMissingService("history");
        var pending = broken.BeginPostingInTransactionAsync(waiting, "DEMO", "HQ", draft.BatchNo,
            reversal: false, effectiveAt: new DateTime(2026, 10, 5, 9, 0, 0));
        var waitingForBranch = false;
        Exception? epochLockError = null;
        try
        {
            await using var probe = held.Database.GetDbConnection().CreateCommand();
            probe.Transaction = heldTx.GetDbTransaction();
            probe.CommandText = "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE request_session_id = @session AND resource_type = 'APPLICATION' AND request_status = 'WAIT'";
            var parameter = probe.CreateParameter();
            parameter.ParameterName = "@session";
            parameter.Value = sessionId;
            probe.Parameters.Add(parameter);
            for (var attempt = 0; attempt < 100; attempt++)
            {
                if (Convert.ToInt32(await probe.ExecuteScalarAsync()) > 0)
                {
                    waitingForBranch = true;
                    break;
                }
                if (pending.IsCompleted)
                    break;
                await Task.Delay(50);
            }
            if (waitingForBranch)
            {
                try
                {
                    await held.Database.ExecuteSqlRawAsync("SELECT [Id] FROM dbo.StockLedgerEpoch WITH (UPDLOCK, HOLDLOCK, NOWAIT, INDEX(UQ_StockLedgerEpoch_ActiveBranch)) WHERE CompanyCode = N'DEMO' AND BranchCode = N'HQ' AND Status = N'ACTIVE'");
                }
                catch (Exception ex)
                {
                    epochLockError = ex;
                }
            }
        }
        finally
        {
            await heldTx.RollbackAsync();
        }
        var rejected = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        await waitingTx.RollbackAsync();
        Assert.True(waitingForBranch, "The missing-history request never waited for the held branch lock.");
        Assert.Null(epochLockError);
        Assert.Null(rejected.Error);
        Assert.False(rejected.LedgerEnabled);
        Assert.Equal(before, await CaptureInventoryLedgerStateAsync(draft.BatchNo));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_inventory_missing_ledger_services_refuse_post_and_rollback_atomically()
    {
        await PrepareSqlScratchAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        foreach (var missing in new[] { "coordinator", "history", "valuation" })
            foreach (var rollback in new[] { false, true })
                await ExerciseMissingInventoryLedgerServiceAsync(missing, rollback, concurrent: true);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public Task Cost_state_rebuild_respects_snapshot_date_and_watermark(string method) =>
        ExerciseCostStateSnapshotWatermarkAsync(method);

    private async Task ExerciseCostStateSnapshotWatermarkAsync(string method)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (method == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            else if (method == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "WAC-PC", 10m);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "FIFO-PC", 10m);
            }
            else
                await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        }
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 5, 9, 0, 0), 10m, 10m);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 10, 5, 9, 0, 0), 4m, 20m);
        await PostMrAsync(mr, "FIFO-PC", new DateTime(2026, 9, 10, 9, 0, 0), 5m, 10m);
        var close = await CreatePeriodCloseService(TodayOct).CloseAsync(
            new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(close.Succeeded, close.ErrorMessage);
        var expected = method == StockCostMethods.Standard ? 140m : 180m;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC" && x.CostMethod == method);
            Assert.Equal((14m, expected), (state.OnHandBaseQty, state.InventoryValue));
            state.InventoryValue += 1m; // Simulate a damaged derived state; do not modify ledger facts.
            await db.SaveChangesAsync();
        }

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var plan = await new CostingStateRepairPlanner(_factory, tenant, access.Object)
            .PlanAsync("WAC-PC", method, null);
        Assert.True(plan.CanRepair, plan.BlockingReason);
        var repaired = await new CostingStateRepairService(_factory, tenant, access.Object, new BranchStockTransactionLock())
            .ExecuteAsync("WAC-PC", method, plan.PreviewHash, "verify snapshot-bounded repair");
        Assert.True(repaired.Succeeded, repaired.Message);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC" && x.CostMethod == method);
            Assert.Equal((14m, expected), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(14m, await db.IvBalLocs.Where(x => x.ICode == "WAC-PC").SumAsync(x => x.StdQty));
            var snapshot = await db.StockValuationPeriodSnapshotHdrs.Include(x => x.Lines)
                .SingleAsync(x => x.PeriodKey == "2026-09");
            var line = Assert.Single(snapshot.Lines, x => x.ItemCode == "WAC-PC");
            Assert.Equal((10m, 100m), (line.ClosingQty, line.ClosingValue));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(x => x.ItemCode == "WAC-PC").ToArrayAsync();
                Assert.Equal((14m, expected), (layers.Sum(x => x.RemainingQty), layers.Sum(x => x.RemainingValue)));
            }
            Assert.Single(await db.CostingRepairCases.ToArrayAsync());
        }
    }

    [Fact]
    public Task Cost_state_rebuild_refuses_unvalued_fact_after_preview() =>
        ExerciseCostStateUnvaluedRefusalAsync();

    private async Task ExerciseCostStateUnvaluedRefusalAsync()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 10, 5, 9, 0, 0), 10m, 10m);
        await PostMrAsync(mr, "FIFO-PC", new DateTime(2026, 10, 5, 9, 0, 0), 10m, 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var states = await db.StockCostStates.Where(x => x.ItemCode == "WAC-PC" || x.ItemCode == "FIFO-PC").ToArrayAsync();
            Assert.Equal(2, states.Length);
            foreach (var state in states)
                state.InventoryValue = 90m;
            await db.SaveChangesAsync();
        }
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var planner = new CostingStateRepairPlanner(_factory, tenant, access.Object);
        var service = new CostingStateRepairService(_factory, tenant, access.Object, new BranchStockTransactionLock());
        var before = await planner.PlanAsync("WAC-PC", StockCostMethods.MovingAverage, null);
        Assert.True(before.CanRepair, before.BlockingReason);
        var beforeMissing = await planner.PlanAsync("FIFO-PC", StockCostMethods.MovingAverage, null);
        Assert.True(beforeMissing.CanRepair, beforeMissing.BlockingReason);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var source = await db.StockPostings.OrderByDescending(x => x.PostingSequence).FirstAsync();
            var now = new DateTime(2026, 10, 6, 9, 0, 0);
            var incomplete = new StockPosting
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = source.LedgerEpochId,
                PostingSequence = source.PostingSequence + 1, RequestId = Guid.NewGuid(),
                CommandType = "MR", RequestFingerprint = new string('C', 64), SourceModule = "INVENTORY",
                SourceDocumentType = "MR", SourceDocumentId = "INCOMPLETE", SourceDocumentNo = "INCOMPLETE",
                DocumentRevision = 1, PostingRole = "PRIMARY", SourceSnapshotJson = "{}",
                SourceSnapshotHash = new string('D', 64), EffectiveAt = now, BusinessDate = now.Date,
                PeriodKey = "2026-10", PostedAtUtc = DateTime.UtcNow, PostedBy = "tester", SealedAtUtc = DateTime.UtcNow
            };
            db.StockPostings.Add(incomplete);
            await db.SaveChangesAsync();
            db.StockValuationFacts.Add(new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = source.LedgerEpochId,
                StockPostingId = incomplete.Id, PostingLineNo = 1, SourceLineId = "1",
                SourceDocumentType = "MR", SourceDocumentId = "INCOMPLETE", SourceDocumentNo = "INCOMPLETE",
                EffectiveAt = now, BusinessDate = now.Date, PeriodKey = "2026-10", ItemCode = "WAC-PC",
                BaseUom = "EA", MovementCode = "MR", Direction = 1, BaseQty = 5m,
                CostMethod = StockCostMethods.MovingAverage, UnitCost = 0m, CostAmount = 0m, BaseCostAmount = 0m,
                ValuationSource = StockValuationSources.MovingAverage, ValuationStatus = StockValuationStatuses.Unvalued,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "tester"
            });
            db.IvTrxHistories.Add(new IvTrxHistory
            {
                CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = 999999, TrxLineNo = 1,
                TrxDtTime = now, TrxType = IvTrxTypes.MiscellaneousReceipt, BatchStatus = IvBatchStatuses.Posted,
                ICode = "FIFO-PC", IStatus = "ACTIVE", ToStdQty = 5m, ValuationStatus = StockValuationStatuses.Valued,
                LedgerVersion = 2, LedgerEpochId = source.LedgerEpochId, StockPostingId = incomplete.Id,
                PostingLineNo = 1, DocumentRevision = 1, EntryRole = "ORIGINAL",
                CreatedDate = DateTime.UtcNow, CreatedBy = "tester"
            });
            await db.SaveChangesAsync();
        }
        var blocked = await planner.PlanAsync("WAC-PC", StockCostMethods.MovingAverage, null);
        Assert.False(blocked.CanRepair);
        var stale = await service.ExecuteAsync("WAC-PC", StockCostMethods.MovingAverage, before.PreviewHash, "stale evidence");
        Assert.Equal("REPLAN_REQUIRED", stale.Status);
        var refused = await service.ExecuteAsync("WAC-PC", StockCostMethods.MovingAverage, blocked.PreviewHash, "incomplete evidence");
        Assert.False(refused.Succeeded);
        var missing = await planner.PlanAsync("FIFO-PC", StockCostMethods.MovingAverage, null);
        Assert.False(missing.CanRepair);
        var staleMissing = await service.ExecuteAsync("FIFO-PC", StockCostMethods.MovingAverage, beforeMissing.PreviewHash, "missing valuation");
        Assert.Equal("REPLAN_REQUIRED", staleMissing.Status);
        var refusedMissing = await service.ExecuteAsync("FIFO-PC", StockCostMethods.MovingAverage, missing.PreviewHash, "missing valuation");
        Assert.False(refusedMissing.Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var states = await db.StockCostStates.Where(x => x.ItemCode == "WAC-PC" || x.ItemCode == "FIFO-PC").ToArrayAsync();
            Assert.Equal(2, states.Length);
            Assert.All(states, state => Assert.Equal((10m, 90m), (state.OnHandBaseQty, state.InventoryValue)));
            Assert.Equal(10m, await db.IvBalLocs.Where(x => x.ICode == "WAC-PC").SumAsync(x => x.StdQty));
            Assert.Equal(10m, await db.IvBalLocs.Where(x => x.ICode == "FIFO-PC").SumAsync(x => x.StdQty));
            Assert.Empty(await db.CostingRepairCases.ToArrayAsync());
        }
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_cost_state_rebuild_refuses_unvalued_after_preview()
    {
        await PrepareSqlScratchAsync();
        await ExerciseCostStateUnvaluedRefusalAsync();
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_wac_cost_state_snapshot_watermark_rebuild()
    {
        await PrepareSqlScratchAsync();
        await ExerciseCostStateSnapshotWatermarkAsync(StockCostMethods.MovingAverage);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_standard_cost_state_snapshot_watermark_rebuild()
    {
        await PrepareSqlScratchAsync();
        await ExerciseCostStateSnapshotWatermarkAsync(StockCostMethods.Standard);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_fifo_cost_state_snapshot_watermark_rebuild()
    {
        await PrepareSqlScratchAsync();
        await ExerciseCostStateSnapshotWatermarkAsync(StockCostMethods.Fifo);
    }

    [Fact]
    public Task Wac_stock_card_shows_replay_and_rollback_movements_with_operational_estimates() =>
        ExerciseStockCardReplayAsync(StockCostMethods.MovingAverage, 210m, 90m);

    [Theory]
    [InlineData(StockCostMethods.Fifo, 180, 120)]
    [InlineData(StockCostMethods.Standard, 140, 60)]
    public Task Standard_and_fifo_stock_card_shows_replay_and_rollback_movements_with_operational_estimates(
        string method, decimal replayValue, decimal replayIssueCost) =>
        ExerciseStockCardReplayAsync(method, replayValue, replayIssueCost);

    private async Task ExerciseStockCardReplayAsync(string method, decimal replayValue, decimal replayIssueCost)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (method == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            else if (method == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "WAC-PC", 10m);
            }
            else
                await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        }
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 5, 9, 0, 0), 10m, 10m);
        var issueBatch = await PostMiAsync(mi, "WAC-PC", new DateTime(2026, 9, 15, 9, 0, 0), 6m);
        var lateBatch = await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 3, 9, 0, 0), 10m, 20m);

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var history = new IvTrxHistoryService(new IvStockHistoryRepository(_factory),
            new IvStockInquiryRepository(_factory), InventoryTenantTestHelper.CreateTenantContext(), access.Object);
        var query = new IvTrxHistoryQuery { ICode = "WAC-PC", TrxDateFrom = SepFrom, Take = 50 };

        async Task AssertInquiryAsync(decimal qty, decimal inventoryValue, decimal issueCost, int rowCount)
        {
            var result = await history.GetStockCardAsync(MenuCodes.InventoryStockCard, query);
            Assert.True(result.Succeeded, result.Message);
            var card = result.Data!;
            Assert.Equal(rowCount, card.Rows.Count);
            Assert.Equal(qty, card.LedgerClosingQty);
            Assert.Equal(qty, card.LiveQty);
            var issue = Assert.Single(card.Rows, r => r.BatchNo == issueBatch);
            Assert.Equal(-6m, issue.NetQty);
            Assert.Equal(10m, issue.UnitPrice);
            Assert.Equal(-60m, issue.EstValue); // Stored operational price, not replayed financial COGS.
            var search = await history.SearchAsync(MenuCodes.InventoryTrxInquiry, query);
            var export = await history.ExportRowsAsync(MenuCodes.InventoryTrxInquiry, query);
            Assert.True(search.Succeeded, search.Message);
            Assert.True(export.Succeeded, export.Message);
            Assert.Equal(card.Rows.Select(r => r.Id).Order(), search.Data!.Rows.Select(r => r.Id).Order());
            Assert.Equal(card.Rows.Select(r => r.Id).Order(), export.Data!.Rows.Select(r => r.Id).Order());
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "WAC-PC");
            Assert.Equal((qty, inventoryValue), (state.OnHandBaseQty, state.InventoryValue));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "WAC-PC").ToListAsync();
                Assert.Equal(qty, layers.Sum(l => l.RemainingQty));
                Assert.Equal(inventoryValue, layers.Sum(l => l.RemainingValue));
            }
            var original = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueBatch && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [original]))[original.Id];
            Assert.Equal(issueCost, active.Sum(f => f.CostAmount));
        }

        await AssertInquiryAsync(14m, replayValue, replayIssueCost, 3);
        var rollback = await mr.RollbackAsync([lateBatch]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await AssertInquiryAsync(4m, 40m, 60m, 4);

        var reversed = (await history.GetStockCardAsync(MenuCodes.InventoryStockCard, query)).Data!.Rows
            .Where(r => r.BatchNo == lateBatch).ToArray();
        Assert.Equal(2, reversed.Length);
        Assert.Contains(reversed, r => r.NetQty == 10m);
        Assert.Contains(reversed, r => r.NetQty == -10m);
        access.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.ViewPrice, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var restricted = (await history.GetStockCardAsync(MenuCodes.InventoryStockCard, query)).Data!;
        Assert.Equal(4m, restricted.LedgerClosingQty);
        Assert.Null(restricted.TotalValue);
        Assert.All(restricted.Rows, r =>
        {
            Assert.Null(r.UnitPrice);
            Assert.Null(r.EstValue);
            Assert.Null(r.ExactTransferredValue);
        });

        access.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.ViewPrice, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var repost = await mr.PostAsync([lateBatch]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await AssertInquiryAsync(14m, replayValue, replayIssueCost, 5);
        var reposted = (await history.GetStockCardAsync(MenuCodes.InventoryStockCard, query)).Data!.Rows
            .Where(r => r.BatchNo == lateBatch).ToArray();
        Assert.Equal(3, reposted.Length);
        Assert.Equal(2, reposted.Count(r => r.NetQty == 10m));
        Assert.Single(reposted, r => r.NetQty == -10m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Legacy_partial_reclose_snapshot_is_not_used_as_a_full_month(bool unversionedHash) =>
        ExerciseLegacyPartialRecloseAsync(unversionedHash);

    private async Task ExerciseLegacyPartialRecloseAsync(bool unversionedHash)
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 5), 10m, 10m);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 25), 10m, 20m);
        // The later-dated receipt was posted first, so its sequence is below the partial snapshot watermark.
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 10), 1m, 10m);
        var close = CreatePeriodCloseService(TodayOct);
        var initial = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(initial.Succeeded, initial.ErrorMessage);
        var header = (await close.GetAsync(initial.Id)).Document!.Header;
        Assert.True((await close.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Simulate an old reclose"
        })).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // Before the end-date guard, an old reclose could seal a partial snapshot while the
            // existing header still retained the original full-month PeriodTo.
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(
                db, "DEMO", "HQ", SepFrom, new DateTime(2026, 9, 20), "LEGACY", CancellationToken.None));
            if (unversionedHash)
                db.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()
                    .Single(e => e.State == EntityState.Added).Entity.SourceDataHash = new string('A', 64);
            await db.SaveChangesAsync();
            await db.IvPeriodCloseHdrs.Where(h => h.Id == header.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(h => h.Status, IvPeriodCloseStatuses.Closed));
        }

        var report = new StockValuationReportService(_factory, new InventoryAsOfStockService());
        var query = new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = SepTo };
        Assert.Equal(310m, (await report.SummariseAsync("DEMO", "HQ", query)).TotalValue);
        var unproven = (await close.GetAsync(header.Id)).Document!.Header;
        Assert.False(unproven.HasAuthoritativeValuation);
        Assert.Null(unproven.TotalAdjustmentValue);

        Assert.True((await close.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = unproven.Id, RowVersion = unproven.RowVersion, ReopenReason = "Reclose with full month evidence"
        })).Succeeded);
        var corrected = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(corrected.Succeeded, corrected.ErrorMessage);
        var verified = (await close.GetAsync(header.Id)).Document!.Header;
        Assert.True(verified.HasAuthoritativeValuation);
        Assert.Equal(310m, verified.TotalClosingValue);
        Assert.Equal(310m, (await report.SummariseAsync("DEMO", "HQ", query)).TotalValue);
    }

    [Fact]
    public async Task Fifo_close_reopen_backdated_replay_and_reclose_reconciles_layers_and_snapshots()
    {
        await using (var seedDb = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(seedDb);

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);
        var closeSvc = CreatePeriodCloseService(TodayOct);

        // Aug 5: MR 10 @ 10 = 100; Aug 15: MI 4 -> consumes 4 @ 10 = 40; remaining 6 qty, 60 value
        await PostMrAsync(mr, "FIFO-PC", new DateTime(2026, 8, 5, 9, 0, 0), 10m, 10m);
        await PostMiAsync(mi, "FIFO-PC", new DateTime(2026, 8, 15, 9, 0, 0), 4m);
        var closeAug1 = await closeSvc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo });
        Assert.True(closeAug1.Succeeded, closeAug1.ErrorMessage);

        var list = await closeSvc.ListAsync();
        var augHdr = Assert.Single(list.ListPage!.Headers);
        Assert.True((await closeSvc.ReopenAsync(new IvPeriodCloseRequest { Id = augHdr.Id, RowVersion = augHdr.RowVersion, ReopenReason = "Late Aug FIFO receipt" })).Succeeded);

        // Backdated Aug 3 MR +5 @ 20 (= 100): Aug 15 MI 4 now consumes from the $20 layer (= 80), leaving 1 @ 20 + 10 @ 10 = 11 qty, 120 value
        await PostMrAsync(mr, "FIFO-PC", new DateTime(2026, 8, 3, 9, 0, 0), 5m, 20m);

        var recloseAug = await closeSvc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo });
        Assert.True(recloseAug.Succeeded, recloseAug.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var st = await db.StockCostStates.SingleAsync(s => s.ItemCode == "FIFO-PC" && s.CostMethod == StockCostMethods.Fifo);
        Assert.Equal(11m, st.OnHandBaseQty);
        Assert.Equal(120m, st.InventoryValue);

        var openLayers = await db.StockFifoLayers.Where(l => l.ItemCode == "FIFO-PC" && l.Status == StockFifoLayerStatuses.Open).ToListAsync();
        Assert.Equal(11m, openLayers.Sum(l => l.RemainingQty));
        Assert.Equal(120m, openLayers.Sum(l => l.RemainingValue));

        var valSnap2 = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
            .SingleAsync(h => h.PeriodKey == "2026-08" && h.Revision == 2);
        var line2 = Assert.Single(valSnap2.Lines, l => l.ItemCode == "FIFO-PC");
        Assert.Equal(11m, line2.ClosingQty);
        Assert.Equal(120m, line2.ClosingValue);
    }

    [Fact]
    public async Task Authorized_standard_revision_and_revaluation_are_atomic_and_retryable()
    {
        await SeedStandardRevisionChangeAsync();
        var service = CreateAuthorizedStandardRevision();
        var result = await service.PreviewAsync("STD-PC", new StandardCostComponents(12m, 0m, 0m, 0m, 0m));
        Assert.True(result.Succeeded, result.Message);
        var preview = Assert.IsType<StandardCostRevisionPreview>(result.Preview);
        Assert.Equal((10m, 100m, 12m, 120m, 20m, 2),
            (preview.Quantity, preview.CurrentValue, preview.NewUnitCost, preview.TargetValue, preview.Adjustment, preview.Revision));

        Assert.False((await CreateAuthorizedStandardRevision(PermissionCodes.Approve)
            .ExecuteAsync(preview, "Approved cost revision")).Succeeded);
        Assert.False((await CreateAuthorizedStandardRevision(PermissionCodes.RepairCost)
            .ExecuteAsync(preview, "Approved cost revision")).Succeeded);
        Assert.False((await service.ExecuteAsync(preview with { TargetValue = 999m }, "Approved cost revision")).Succeeded);
        await AssertStandardRevisionStateAsync("STD-PC", 10m, 100m, 1);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.False(await db.StockPostings.AnyAsync(x => x.RequestId == preview.RequestId));

        var applied = await service.ExecuteAsync(preview, "Approved cost revision");
        Assert.True(applied.Succeeded, applied.Message);
        Assert.False(applied.WasReplay);
        var retry = await service.ExecuteAsync(preview, "Approved cost revision");
        Assert.True(retry.Succeeded, retry.Message);
        Assert.True(retry.WasReplay);
        Assert.Equal(applied.StockPostingId, retry.StockPostingId);
        Assert.False((await service.ExecuteAsync(preview, "Different reason")).Succeeded);
        await AssertStandardRevisionStateAsync("STD-PC", 10m, 120m, 2);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var resolver = new ItemStandardCostResolver();
            Assert.Equal(10m, (await resolver.ResolveAsync(db, "DEMO", "HQ", "STD-PC", TodayOct.AddDays(-1))).TotalStandardCost);
            Assert.Equal(12m, (await resolver.ResolveAsync(db, "DEMO", "HQ", "STD-PC", TodayOct)).TotalStandardCost);
            var revisions = await db.ItemStandardCostRevisions.OrderBy(x => x.Revision).ToArrayAsync();
            Assert.Equal(TodayOct, revisions[0].EffectiveTo);
            Assert.Equal("Approved cost revision", revisions[1].Reason);
            Assert.False(string.IsNullOrWhiteSpace(revisions[1].ApprovedBy));
            Assert.NotEqual(default, revisions[1].ApprovedAtUtc);
        }
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct);
        var batch = await PostMiAsync(issue, "STD-PC", TodayOct, 10m);
        await AssertStandardRevisionStateAsync("STD-PC", 0m, 0m, 2);
        Assert.True((await issue.RollbackAsync([batch])).Succeeded);
        await AssertStandardRevisionStateAsync("STD-PC", 10m, 120m, 2);
        Assert.True((await issue.PostAsync([batch])).Succeeded);
        await AssertStandardRevisionStateAsync("STD-PC", 0m, 0m, 2);
    }

    [Fact]
    public async Task Authorized_standard_revision_refuses_same_day_activity_and_stale_preview()
    {
        await SeedStandardRevisionChangeAsync();
        var service = CreateAuthorizedStandardRevision();
        var components = new StandardCostComponents(12m, 0m, 0m, 0m, 0m);
        var preview = await service.PreviewAsync("STD-PC", components);
        Assert.True(preview.Succeeded, preview.Message);
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct);
        await PostMiAsync(issue, "STD-PC", TodayOct, 1m);
        var stale = await service.ExecuteAsync(preview.Preview!, "Approved cost revision");
        Assert.False(stale.Succeeded);
        var now = await service.PreviewAsync("STD-PC", components);
        Assert.False(now.Succeeded);
        Assert.Contains("activity", now.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await AssertStandardRevisionStateAsync("STD-PC", 9m, 90m, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authorized_standard_revision_can_initialize_an_item_without_stock(bool existingEmptyState)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
            if (existingEmptyState)
            {
                db.StockCostStates.Add(new StockCostState
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", ItemCode = "STD-PC", CostMethod = StockCostMethods.Standard
                });
                await db.SaveChangesAsync();
            }
        }
        var service = CreateAuthorizedStandardRevision();
        var result = await service.PreviewAsync("STD-PC", new StandardCostComponents(11m, 0m, 0m, 0m, 0m));
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal((0m, 0m, 0m), (result.Preview!.Quantity, result.Preview.CurrentValue, result.Preview.Adjustment));
        var applied = await service.ExecuteAsync(result.Preview, "Initial approved cost");
        Assert.True(applied.Succeeded, applied.Message);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "STD-PC", TodayOct, 3m, 11m);
        await AssertStandardRevisionStateAsync("STD-PC", 3m, 33m, 1);
    }

    private async Task SeedStandardRevisionChangeAsync()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "STD-PC", 10m);
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "STD-PC", new DateTime(2026, 9, 5), 10m, 10m);
        var close = await CreatePeriodCloseService(TodayOct).CloseAsync(
            new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(close.Succeeded, close.ErrorMessage);
    }

    private AuthorizedStandardCostRevisionService CreateAuthorizedStandardRevision(string? deniedPermission = null, DateTime? today = null)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        if (deniedPermission is not null)
            access.Setup(x => x.CanAsync(It.IsAny<string>(), deniedPermission, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var date = today ?? TodayOct;
        return new AuthorizedStandardCostRevisionService(_factory, InventoryTenantTestHelper.CreateTenantContext(), access.Object,
            new FixedCurrentDateService(date, date.AddHours(12)), InventoryLedgerTestFixture.CreateCoordinator(_factory),
            new StockValueAdjustmentWriter());
    }

    private async Task AssertStandardRevisionStateAsync(string item, decimal quantity, decimal value, int revisionCount)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == item && x.CostMethod == StockCostMethods.Standard);
        Assert.Equal((quantity, value), (state.OnHandBaseQty, state.InventoryValue));
        Assert.Equal(quantity, (await db.IvBalLocs.Where(x => x.ICode == item).ToArrayAsync()).Sum(x => x.StdQty));
        var facts = await db.StockValuationFacts.Where(x => x.ItemCode == item).ToArrayAsync();
        Assert.Equal(quantity, facts.Sum(x => x.Direction * x.BaseQty));
        Assert.Equal(value, facts.Sum(x => x.Direction * x.CostAmount));
        Assert.Equal(revisionCount, await db.ItemStandardCostRevisions.CountAsync(x => x.ItemCode == item));
    }

    [Fact]
    public async Task Authorized_standard_revaluation_preserves_closed_snapshot_and_same_day_issue_lifecycle()
    {
        await SeedStandardOperatorRevaluationAsync();
        var service = CreateAuthorizedStandardRevaluation();
        var result = await service.PreviewAsync("STD-PC");
        Assert.True(result.Succeeded, result.Message);
        var preview = Assert.IsType<StandardCostRevaluationPreview>(result.Preview);
        Assert.Equal((10m, 100m, 12m, 120m, 20m),
            (preview.Quantity, preview.CurrentValue, preview.ApprovedUnitCost, preview.TargetValue, preview.Adjustment));
        Assert.Equal(TodayOct, preview.EffectiveAt);

        var altered = await service.ExecuteAsync(preview with { TargetValue = 999m }, "Approved cost revision");
        Assert.False(altered.Succeeded);
        await AssertStandardOperatorStateAsync(10m, 100m, 0);

        var posted = await service.ExecuteAsync(preview, "Approved cost revision");
        Assert.True(posted.Succeeded, posted.Message);
        Assert.False(posted.WasReplay);
        var retry = await service.ExecuteAsync(preview, "Approved cost revision");
        Assert.True(retry.Succeeded, retry.Message);
        Assert.True(retry.WasReplay);
        Assert.Equal(posted.StockPostingId, retry.StockPostingId);
        var changedReason = await service.ExecuteAsync(preview, "Different reason");
        Assert.False(changedReason.Succeeded);
        await AssertStandardOperatorStateAsync(10m, 120m, 1);

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct);
        var issueBatch = await PostMiAsync(issue, "STD-PC", TodayOct, 10m);
        await AssertStandardOperatorStateAsync(0m, 0m, 1);
        var rollback = await issue.RollbackAsync([issueBatch]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await AssertStandardOperatorStateAsync(10m, 120m, 1);
        var repost = await issue.PostAsync([issueBatch]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await AssertStandardOperatorStateAsync(0m, 0m, 1);
    }

    [Fact]
    public async Task Authorized_standard_revaluation_refuses_missing_permissions_and_stale_evidence()
    {
        await SeedStandardOperatorRevaluationAsync();
        var viewDenied = CreateAuthorizedStandardRevaluation(PermissionCodes.ViewCost);
        Assert.False((await viewDenied.PreviewAsync("STD-PC")).Succeeded);
        var service = CreateAuthorizedStandardRevaluation();
        var previewResult = await service.PreviewAsync("STD-PC");
        Assert.True(previewResult.Succeeded, previewResult.Message);
        var preview = previewResult.Preview!;
        var approvalDenied = CreateAuthorizedStandardRevaluation(PermissionCodes.Approve);
        Assert.False((await approvalDenied.ExecuteAsync(preview, "Approved cost revision")).Succeeded);
        var nextDay = CreateAuthorizedStandardRevaluation(today: TodayOct.AddDays(1));
        Assert.False((await nextDay.ExecuteAsync(preview, "Approved cost revision")).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var revision = await db.ItemStandardCostRevisions.SingleAsync(x => x.EffectiveTo == null);
            revision.MaterialCost = revision.TotalStandardCost = 13m;
            await db.SaveChangesAsync();
        }
        var stale = await service.ExecuteAsync(preview, "Approved cost revision");
        Assert.False(stale.Succeeded);
        await AssertStandardOperatorStateAsync(10m, 100m, 0);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.IvBalLocs.SingleAsync(x => x.ICode == "STD-PC")).StdQty = 9m;
            await db.SaveChangesAsync();
        }
        var mismatch = await service.PreviewAsync("STD-PC");
        Assert.False(mismatch.Succeeded);
        Assert.Contains("Physical stock", mismatch.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Authorized_standard_revaluation_refuses_missing_revision_approval(bool missingApprover)
    {
        await SeedStandardOperatorRevaluationAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var revision = await db.ItemStandardCostRevisions.SingleAsync(x => x.EffectiveTo == null);
            if (missingApprover) revision.ApprovedBy = "  ";
            else revision.ApprovedAtUtc = default;
            await db.SaveChangesAsync();
        }

        var preview = await CreateAuthorizedStandardRevaluation().PreviewAsync("STD-PC");
        Assert.False(preview.Succeeded);
        Assert.Contains("approval", preview.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await AssertStandardOperatorStateAsync(10m, 100m, 0);
    }

    [Theory]
    [InlineData("clear-approver")]
    [InlineData("replace-approver")]
    [InlineData("replace-time")]
    public async Task Authorized_standard_revaluation_refuses_revision_approval_changed_after_preview(string change)
    {
        await SeedStandardOperatorRevaluationAsync();
        var service = CreateAuthorizedStandardRevaluation();
        var preview = await service.PreviewAsync("STD-PC");
        Assert.True(preview.Succeeded, preview.Message);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var revision = await db.ItemStandardCostRevisions.SingleAsync(x => x.EffectiveTo == null);
            if (change == "clear-approver") revision.ApprovedBy = " ";
            else if (change == "replace-approver") revision.ApprovedBy = "OTHER-APPROVER";
            else revision.ApprovedAtUtc = revision.ApprovedAtUtc.AddMinutes(1);
            await db.SaveChangesAsync();
        }

        var result = await service.ExecuteAsync(preview.Preview!, "Approved cost revision");
        Assert.False(result.Succeeded);
        await AssertStandardOperatorStateAsync(10m, 100m, 0);
    }

    [Fact]
    public async Task Authorized_standard_revaluation_refuses_a_closed_period()
    {
        await SeedStandardOperatorRevaluationAsync();
        var close = await CreatePeriodCloseService(new DateTime(2026, 11, 2)).CloseAsync(
            new IvPeriodCloseRequest { PeriodFrom = new DateTime(2026, 10, 1), PeriodTo = new DateTime(2026, 10, 31) });
        Assert.True(close.Succeeded, close.ErrorMessage);
        var result = await CreateAuthorizedStandardRevaluation().PreviewAsync("STD-PC");
        Assert.False(result.Succeeded);
        await AssertStandardOperatorStateAsync(10m, 100m, 0);
    }

    [Fact]
    public async Task Authorized_standard_revaluation_preserves_qa_physical_hold()
    {
        await SeedStandardOperatorRevaluationAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var pile = await db.IvBalLocs.SingleAsync(x => x.ICode == "STD-PC");
            var line = new QaCaseLine { LineNo = 1, ItemCode = "STD-PC", Uom = "EA", Qty = 3m };
            var qaCase = new QaCase
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "STD-REVALUE-QA",
                CaseDate = TodayOct, SourceType = "INVENTORY_STOCK", Status = "APPROVED",
                EligibilityNote = "Existing physical reservation", CreatedBy = "TEST", CreatedDate = DateTime.UtcNow,
                Lines = [line]
            };
            db.QaCases.Add(qaCase);
            await db.SaveChangesAsync();
            db.QaPhysicalHolds.Add(new QaPhysicalHold
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseId = qaCase.Uid, CaseLineId = line.Uid,
                BalLocId = pile.Id, ItemCode = "STD-PC", WarehouseCode = pile.WhCode,
                LocationCode = pile.LocCode, LotNo = pile.LotNo ?? string.Empty, ItemStatus = pile.IStatus,
                ReservedBaseQty = 3m, Status = "ACTIVE", Cause = "KEEP_HOLD", CreatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var service = CreateAuthorizedStandardRevaluation();
        var preview = await service.PreviewAsync("STD-PC");
        Assert.True(preview.Succeeded, preview.Message);
        var result = await service.ExecuteAsync(preview.Preview!, "Approved cost revision");
        Assert.True(result.Succeeded, result.Message);
        await AssertStandardOperatorStateAsync(10m, 120m, 1);
        await using var check = await _factory.CreateDbContextAsync();
        var hold = await check.QaPhysicalHolds.SingleAsync();
        Assert.Equal((3m, "ACTIVE", "KEEP_HOLD"), (hold.ReservedBaseQty, hold.Status, hold.Cause));
        Assert.Empty(await check.QaPhysicalAllocations.ToListAsync());
        await CloseStandardOperatorOctoberAsync();
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_authorized_standard_revaluation_is_atomic_locked_and_idempotent()
    {
        var failure = new FailStandardRevaluationSealInterceptor();
        await PrepareSqlScratchAsync(failure);
        await SeedStandardOperatorRevaluationAsync();
        var service = CreateAuthorizedStandardRevaluation();
        var result = await service.PreviewAsync("STD-PC");
        Assert.True(result.Succeeded, result.Message);
        var preview = result.Preview!;

        string approvedBy;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var revision = await db.ItemStandardCostRevisions.SingleAsync(x => x.EffectiveTo == null);
            approvedBy = revision.ApprovedBy;
            revision.ApprovedBy = " ";
            await db.SaveChangesAsync();
        }
        var missingApproval = await service.ExecuteAsync(preview, "Approved cost revision");
        Assert.False(missingApproval.Succeeded);
        Assert.Contains("approval", missingApproval.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False((await service.PreviewAsync("STD-PC")).Succeeded);
        await AssertStandardOperatorStateAsync(10m, 100m, 0);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.ItemStandardCostRevisions.SingleAsync(x => x.EffectiveTo == null)).ApprovedBy = approvedBy;
            await db.SaveChangesAsync();
        }
        result = await service.PreviewAsync("STD-PC");
        Assert.True(result.Succeeded, result.Message);
        preview = result.Preview!;

        var connectionString = Environment.GetEnvironmentVariable(IvMultiWacReceiptSqlServerTests.ConnectionEnvironment)!;
        await using (var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = (Microsoft.Data.SqlClient.SqlTransaction)transaction;
            command.CommandText = "SELECT [Id] FROM dbo.ItemStandardCostRevision WITH (UPDLOCK, HOLDLOCK) WHERE [CompanyCode] = 'DEMO' AND [BranchCode] = 'HQ' AND [ItemCode] = 'STD-PC'";
            Assert.NotNull(await command.ExecuteScalarAsync());
            var busy = await service.ExecuteAsync(preview, "Approved cost revision").WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(busy.Succeeded);
            Assert.Contains("Retry", busy.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await transaction.RollbackAsync();
        }
        await AssertStandardOperatorStateAsync(10m, 100m, 0);

        failure.Arm();
        var injected = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ExecuteAsync(preview, "Approved cost revision"));
        Assert.Contains("Injected Standard revaluation seal failure", injected.Message);
        await AssertStandardOperatorStateAsync(10m, 100m, 0);

        var attempts = await Task.WhenAll(
            service.ExecuteAsync(preview, "Approved cost revision"),
            service.ExecuteAsync(preview, "Approved cost revision"));
        Assert.All(attempts, x => Assert.True(x.Succeeded, x.Message));
        Assert.Single(attempts, x => x.WasReplay);
        Assert.Equal(attempts[0].StockPostingId, attempts[1].StockPostingId);
        await AssertStandardOperatorStateAsync(10m, 120m, 1);

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct);
        var batch = await PostMiAsync(issue, "STD-PC", TodayOct, 10m);
        await AssertStandardOperatorStateAsync(0m, 0m, 1);
        var rollback = await issue.RollbackAsync([batch]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await AssertStandardOperatorStateAsync(10m, 120m, 1);
        var repost = await issue.PostAsync([batch]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await AssertStandardOperatorStateAsync(0m, 0m, 1);
        var finalRollback = await issue.RollbackAsync([batch]);
        Assert.True(finalRollback.Succeeded, finalRollback.ErrorMessage);
        await AssertStandardOperatorStateAsync(10m, 120m, 1);
        var deletedDraft = await issue.DeleteAsync([batch]);
        Assert.True(deletedDraft.Succeeded, deletedDraft.ErrorMessage);

        var nextDay = CreateAuthorizedStandardRevaluation(today: TodayOct.AddDays(1));
        var retry = await nextDay.ExecuteAsync(preview, "Approved cost revision");
        Assert.True(retry.Succeeded, retry.Message);
        Assert.True(retry.WasReplay);
        await CloseStandardOperatorOctoberAsync();
        await ExerciseStandardRevisionOnSqlAsync(failure);
    }

    private async Task ExerciseStandardRevisionOnSqlAsync(FailStandardRevaluationSealInterceptor failure)
    {
        var date = new DateTime(2026, 11, 15);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = "DEMO", ICode = "STD-REV", IDesc = "Standard Revision Item",
                IClassCode = "RAW", StdUom = "EA", StockControl = true, IsActive = true
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "STD-REV", 10m);
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, date);
        await PostMrAsync(receipt, "STD-REV", new DateTime(2026, 11, 1), 10m, 10m);
        var service = CreateAuthorizedStandardRevision(today: date);
        var proposed = await service.PreviewAsync("STD-REV", new StandardCostComponents(12m, 0m, 0m, 0m, 0m));
        Assert.True(proposed.Succeeded, proposed.Message);
        var preview = proposed.Preview!;

        var connectionString = Environment.GetEnvironmentVariable(IvMultiWacReceiptSqlServerTests.ConnectionEnvironment)!;
        await using (var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = (Microsoft.Data.SqlClient.SqlTransaction)transaction;
            command.CommandText = "SELECT [Id] FROM dbo.ItemStandardCostRevision WITH (UPDLOCK,HOLDLOCK) WHERE [CompanyCode] = 'DEMO' AND [BranchCode] = 'HQ' AND [ItemCode] = 'STD-REV'";
            Assert.NotNull(await command.ExecuteScalarAsync());
            var busy = await service.ExecuteAsync(preview, "Approved cost revision").WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(busy.Succeeded);
            Assert.Contains("Retry", busy.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await transaction.RollbackAsync();
        }
        await AssertStandardRevisionStateAsync("STD-REV", 10m, 100m, 1);
        failure.Arm();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(preview, "Approved cost revision"));
        await AssertStandardRevisionStateAsync("STD-REV", 10m, 100m, 1);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Null((await db.ItemStandardCostRevisions.SingleAsync(x => x.ItemCode == "STD-REV")).EffectiveTo);
            Assert.False(await db.StockPostings.AnyAsync(x => x.RequestId == preview.RequestId));
        }

        var attempts = await Task.WhenAll(service.ExecuteAsync(preview, "Approved cost revision"),
            service.ExecuteAsync(preview, "Approved cost revision"));
        Assert.All(attempts, x => Assert.True(x.Succeeded, x.Message));
        Assert.Single(attempts, x => x.WasReplay);
        Assert.Equal(attempts[0].StockPostingId, attempts[1].StockPostingId);
        await AssertStandardRevisionStateAsync("STD-REV", 10m, 120m, 2);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.NotNull((await db.StockPostings.SingleAsync(x => x.RequestId == preview.RequestId)).SealedAtUtc);
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, date);
        var batch = await PostMiAsync(issue, "STD-REV", date, 10m);
        await AssertStandardRevisionStateAsync("STD-REV", 0m, 0m, 2);
        Assert.True((await issue.RollbackAsync([batch])).Succeeded);
        await AssertStandardRevisionStateAsync("STD-REV", 10m, 120m, 2);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = "DEMO", ICode = "STD-RACE", IDesc = "Standard Revision Race Item",
                IClassCode = "RAW", StdUom = "EA", StockControl = true, IsActive = true
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "STD-RACE", 10m);
        }
        await PostMrAsync(receipt, "STD-RACE", new DateTime(2026, 11, 1), 10m, 10m);
        var racePreview = await service.PreviewAsync("STD-RACE", new StandardCostComponents(12m, 0m, 0m, 0m, 0m));
        Assert.True(racePreview.Succeeded, racePreview.Message);
        var raceIssue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, date);
        var changeTask = service.ExecuteAsync(racePreview.Preview!, "Approved cost revision");
        var issueTask = PostMiAsync(raceIssue, "STD-RACE", date, 1m);
        await Task.WhenAll(changeTask, issueTask).WaitAsync(TimeSpan.FromSeconds(30));
        var change = await changeTask;
        await AssertStandardRevisionStateAsync("STD-RACE", 9m, change.Succeeded ? 108m : 90m,
            change.Succeeded ? 2 : 1);
    }

    private async Task CloseStandardOperatorOctoberAsync()
    {
        var closed = await CreatePeriodCloseService(new DateTime(2026, 11, 2)).CloseAsync(
            new IvPeriodCloseRequest { PeriodFrom = new DateTime(2026, 10, 1), PeriodTo = new DateTime(2026, 10, 31) });
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        var october = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
            .SingleAsync(h => h.PeriodKey == "2026-10" && h.Revision == 1);
        var line = Assert.Single(october.Lines, x => x.ItemCode == "STD-PC");
        Assert.Equal((10m, 120m), (line.ClosingQty, line.ClosingValue));
    }

    private sealed class FailStandardRevaluationSealInterceptor : SaveChangesInterceptor
    {
        private int _armed;
        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _armed) == 1
                && eventData.Context!.ChangeTracker.Entries<StockPosting>().Any(x =>
                    x.Entity.CommandType == "STANDARD_COST_REVALUATION" && x.Entity.SealedAtUtc != null)
                && Interlocked.Exchange(ref _armed, 0) == 1)
                throw new InvalidOperationException("Injected Standard revaluation seal failure");
            return ValueTask.FromResult(result);
        }
    }

    private async Task SeedStandardOperatorRevaluationAsync()
    {
        await using (var seed = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(seed);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(seed, "STD-PC", 10m);
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        await PostMrAsync(receipt, "STD-PC", new DateTime(2026, 9, 5), 10m, 10m);
        var closed = await CreatePeriodCloseService(TodayOct).CloseAsync(
            new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        (await db.ItemStandardCostRevisions.SingleAsync()).EffectiveTo = new DateTime(2026, 10, 1);
        await db.SaveChangesAsync();
        await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "STD-PC", 12m, effectiveFrom: new DateTime(2026, 10, 1));
    }

    private AuthorizedStandardCostRevaluationService CreateAuthorizedStandardRevaluation(string? deniedPermission = null, DateTime? today = null)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        if (deniedPermission is not null)
            access.Setup(x => x.CanAsync(It.IsAny<string>(), deniedPermission, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var date = today ?? TodayOct;
        return new AuthorizedStandardCostRevaluationService(
            _factory, InventoryTenantTestHelper.CreateTenantContext(), access.Object,
            new FixedCurrentDateService(date, date.AddHours(12)),
            new StandardCostRevaluationService(InventoryLedgerTestFixture.CreateCoordinator(_factory),
                new StockCostMethodResolver(), new ItemStandardCostResolver(), new StockValueAdjustmentWriter()));
    }

    private async Task AssertStandardOperatorStateAsync(decimal quantity, decimal value, int revaluationCount)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "STD-PC");
        Assert.Equal((quantity, value), (state.OnHandBaseQty, state.InventoryValue));
        Assert.Equal(quantity, (await db.IvBalLocs.SingleAsync(x => x.ICode == "STD-PC")).StdQty);
        var facts = await db.StockValuationFacts.Where(x => x.ItemCode == "STD-PC").ToListAsync();
        Assert.Equal(quantity, facts.Sum(x => x.Direction * x.BaseQty));
        Assert.Equal(value, facts.Sum(x => x.Direction * x.CostAmount));
        var revaluations = await db.StockPostings.Where(x => x.CommandType == "STANDARD_COST_REVALUATION").ToListAsync();
        Assert.Equal(revaluationCount, revaluations.Count);
        if (revaluationCount != 0)
        {
            var posting = Assert.Single(revaluations);
            Assert.Equal("Approved cost revision", posting.ReasonText);
            Assert.NotNull(posting.SealedAtUtc);
            Assert.False(string.IsNullOrWhiteSpace(posting.PostedBy));
        }
        var september = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
            .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == 1);
        var line = Assert.Single(september.Lines, x => x.ItemCode == "STD-PC");
        Assert.Equal((10m, 100m), (line.ClosingQty, line.ClosingValue));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    public Task Standard_revision_requires_revaluation_before_final_issue(decimal revisedCost) =>
        ExerciseStandardRevisionFinalIssueAsync(revisedCost);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_standard_revision_requires_revaluation_before_final_issue()
    {
        await PrepareSqlScratchAsync();
        await ExerciseStandardRevisionFinalIssueAsync(12m);
    }

    private async Task ExerciseStandardRevisionFinalIssueAsync(decimal revisedCost)
    {
        await using (var seed = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(seed);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(seed, "STD-PC", 10m);
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct);
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct);
        await PostMrAsync(receipt, "STD-PC", new DateTime(2026, 9, 5), 10m, 10m);
        var close = CreatePeriodCloseService(TodayOct);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closed.Succeeded, closed.ErrorMessage);

        int balanceId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.ItemStandardCostRevisions.SingleAsync()).EffectiveTo = new DateTime(2026, 10, 1);
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "STD-PC", revisedCost,
                effectiveFrom: new DateTime(2026, 10, 1));
            balanceId = await db.IvBalLocs.Where(x => x.ICode == "STD-PC").Select(x => x.Id).SingleAsync();
        }
        var saved = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = new DateTime(2026, 10, 5),
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = balanceId, ICode = "STD-PC", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 10m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "PC_TEST"
            }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var refused = await issue.PostAsync([saved.BatchNo]);
        Assert.False(refused.Succeeded, "A final issue at the revised Standard Cost must not silently discard the old inventory value.");
        Assert.Contains("revalu", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "STD-PC");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(10m, (await db.IvBalLocs.SingleAsync(x => x.Id == balanceId)).StdQty);
            Assert.Equal(IvBatchStatuses.New, (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == saved.BatchNo)).BatchStatus);
            Assert.Single(await db.StockValuationFacts.ToListAsync());
        }

        var revaluation = new StandardCostRevaluationService(
            InventoryLedgerTestFixture.CreateCoordinator(_factory),
            new StockCostMethodResolver(), new ItemStandardCostResolver(), new StockValueAdjustmentWriter());
        var revalued = await revaluation.RevalueAsync(new StandardCostRevaluationRequest
        {
            EffectiveAt = new DateTime(2026, 10, 1), ItemCodes = ["STD-PC"],
            Reason = "Approved current-period standard cost correction"
        });
        Assert.True(revalued.Succeeded, revalued.Error?.Message);
        Assert.Equal(10m * (revisedCost - 10m), Assert.Single(revalued.Value!).RevaluationAmount);

        async Task AssertCurrentAsync(decimal quantity, decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "STD-PC");
            Assert.Equal((quantity, value), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(quantity, (await db.IvBalLocs.SingleAsync(x => x.Id == balanceId)).StdQty);
            var facts = await db.StockValuationFacts.Where(x => x.ItemCode == "STD-PC").ToListAsync();
            Assert.Equal(quantity, facts.Sum(x => x.Direction * x.BaseQty));
            Assert.Equal(value, facts.Sum(x => x.Direction * x.CostAmount));
            var september = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == 1);
            var line = Assert.Single(september.Lines, x => x.ItemCode == "STD-PC");
            Assert.Equal((10m, 100m), (line.ClosingQty, line.ClosingValue));
        }

        var posted = await issue.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await AssertCurrentAsync(0m, 0m);
        var rolledBack = await issue.RollbackAsync([saved.BatchNo]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await AssertCurrentAsync(10m, 10m * revisedCost);
        var reposted = await issue.PostAsync([saved.BatchNo]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await AssertCurrentAsync(0m, 0m);
    }

    [Fact]
    public async Task Standard_close_reopen_replay_rollback_and_reclose_preserve_snapshot_revisions()
    {
        await using (var seed = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(seed);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(seed, "STD-PC", 7m);
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);
        var close = CreatePeriodCloseService(TodayOct);

        // Standard valuation is $7 regardless of the entered receipt price.
        await PostMrAsync(receipt, "STD-PC", new DateTime(2026, 8, 5, 9, 0, 0), 10m, 13m);
        var issueBatch = await PostMiAsync(issue, "STD-PC", new DateTime(2026, 8, 15, 9, 0, 0), 4m);

        async Task CloseAugustAsync()
        {
            var result = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }

        async Task ReopenAugustAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == AugFrom);
            var result = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify Standard replay and rollback"
            });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }

        async Task AssertSnapshotAsync(int revision, decimal qty, decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var physical = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-08" && h.Revision == revision);
            Assert.Equal(qty, Assert.Single(physical.Lines,
                l => l.LedgerArea == "INVENTORY" && l.ItemCode == "STD-PC").BaseQty);
            var valuation = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-08" && h.Revision == revision);
            var line = Assert.Single(valuation.Lines, l => l.ItemCode == "STD-PC");
            Assert.Equal(StockCostMethods.Standard, line.CostMethod);
            Assert.Equal(qty, line.ClosingQty);
            Assert.Equal(value, line.ClosingValue);
        }

        await CloseAugustAsync();
        await AssertSnapshotAsync(1, 6m, 42m);
        await ReopenAugustAsync();

        var lateBatch = await PostMrAsync(receipt, "STD-PC", new DateTime(2026, 8, 3, 9, 0, 0), 5m, 25m);
        await CloseAugustAsync();
        await AssertSnapshotAsync(2, 11m, 77m);

        // Closed-period rollback must refuse without altering the current state or snapshot.
        var closedRollback = await receipt.RollbackAsync([lateBatch]);
        Assert.False(closedRollback.Succeeded);
        await AssertSnapshotAsync(2, 11m, 77m);

        await ReopenAugustAsync();
        var rollback = await receipt.RollbackAsync([lateBatch]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        var deleted = await receipt.DeleteAsync([lateBatch]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        await CloseAugustAsync();

        await AssertSnapshotAsync(1, 6m, 42m);
        await AssertSnapshotAsync(2, 11m, 77m);
        await AssertSnapshotAsync(3, 6m, 42m);

        var closeSeptember = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closeSeptember.Succeeded, closeSeptember.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        var state = await final.StockCostStates.SingleAsync(s => s.ItemCode == "STD-PC");
        Assert.Equal(6m, state.OnHandBaseQty);
        Assert.Equal(42m, state.InventoryValue);
        Assert.Equal(6m, await final.IvBalLocs.Where(b => b.ICode == "STD-PC").SumAsync(b => b.StdQty));
        var history = await final.IvTrxHistories.SingleAsync(h => h.BatchNo == issueBatch && h.EntryRole == "ORIGINAL");
        var activeIssue = (await StockReplayValuationGenerationResolver.ResolveAsync(final, "DEMO", "HQ", [history]))[history.Id];
        Assert.Equal(28m, activeIssue.Sum(f => f.CostAmount));
        var september = await final.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
            .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == 1);
        var carryForward = Assert.Single(september.Lines, l => l.ItemCode == "STD-PC");
        Assert.Equal(6m, carryForward.OpeningQty);
        Assert.Equal(42m, carryForward.OpeningValue);
        Assert.Equal(6m, carryForward.ClosingQty);
        Assert.Equal(42m, carryForward.ClosingValue);
    }

    [Fact]
    public async Task Cross_module_inventory_production_wip_and_period_close_reconcile()
    {
        await using (var seedDb = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(seedDb);
            var bom = new ErpWeb.Model.Entities.Planning.PrBomHdr
            {
                CompanyCode = "DEMO",
                ProdCode = "FG-PC",
                DefinitionCode = "STD",
                Status = ErpWeb.Model.Entities.Planning.PrBomStatuses.Active,
                Version = 1,
                IsDefaultDefinition = true
            };
            seedDb.PrBomHdrs.Add(bom);
            await seedDb.SaveChangesAsync();

            var wo = new ProductionWorkOrder
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                WorkOrderNo = "WO-PC-001",
                SourceBomHdrId = bom.Uid,
                ProductCode = "FG-PC",
                ProductDescription = "Period Close FG",
                OutputUom = "EA",
                Status = ProductionWorkOrderStatuses.InProgress,
                PlannedQty = 10m,
                RemainingQty = 10m,
                SnapshotRevision = 1,
                SnapshotHash = new string('A', 64),
                SnapshotHashVersion = ProductionSnapshotHashVersions.Current,
                SnapshotFormatVersion = ProductionSnapshotFormatVersions.Current,
                DefinitionEffectiveDate = AugFrom,
                PlannedStartDateTime = AugFrom,
                PlannedCompletionDateTime = AugTo
            };
            seedDb.ProductionWorkOrders.Add(wo);
            await seedDb.SaveChangesAsync();

            var loc = new ProductionLocation
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                Code = "LOC-PC",
                Description = "Period Close Production Location",
                WorkCentreCode = "WC-PC",
                IsActive = true
            };
            seedDb.ProductionLocations.Add(loc);
            await seedDb.SaveChangesAsync();

            seedDb.ProductionBalLots.Add(new ProductionBalLot
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                Kind = ProductionBalLotKinds.MaterialIn,
                WorkOrderId = wo.Uid,
                WorkOrderNo = wo.WorkOrderNo,
                ItemCode = "WAC-PC",
                Description = "RM WIP",
                Qty = 5m,
                Uom = "EA",
                BaseQty = 5m,
                BaseUom = "EA",
                TotalCost = 50m,
                AverageUnitCost = 10m,
                WarehouseCode = "MAIN",
                LocationCode = "BIN1",
                LotNo = string.Empty,
                BalanceStage = "MATERIAL_IN",
                ProductionLocationId = loc.Id,
                StockStatusCode = "ACTIVE",
                OriginType = "ISSUED",
                LastMovementDate = AugTo,
                LastStockEventEffectiveAt = AugTo
            });
            await seedDb.SaveChangesAsync();
        }

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);
        var closeSvc = CreatePeriodCloseService(TodayOct);

        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 8, 5, 9, 0, 0), 20m, 10m);
        await PostMiAsync(mi, "WAC-PC", new DateTime(2026, 8, 12, 9, 0, 0), 5m);

        var close = await closeSvc.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo });
        Assert.True(close.Succeeded, close.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var qtySnap = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
            .SingleAsync(h => h.PeriodKey == "2026-08" && h.Revision == 1);
        Assert.Equal(15m, Assert.Single(qtySnap.Lines, l => l.LedgerArea == "INVENTORY" && l.ItemCode == "WAC-PC").BaseQty);
        Assert.Equal(5m, Assert.Single(qtySnap.Lines, l => l.LedgerArea == "PRODUCTION" && l.ItemCode == "WAC-PC").BaseQty);

        var valSnap = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
            .SingleAsync(h => h.PeriodKey == "2026-08" && h.Revision == 1);
        var vLine = Assert.Single(valSnap.Lines, l => l.ItemCode == "WAC-PC");
        Assert.Equal(15m, vLine.ClosingQty);
        Assert.Equal(150m, vLine.ClosingValue);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage, 2)]
    [InlineData(StockCostMethods.MovingAverage, -2)]
    [InlineData(StockCostMethods.Standard, 2)]
    [InlineData(StockCostMethods.Standard, -2)]
    [InlineData(StockCostMethods.Fifo, 2)]
    [InlineData(StockCostMethods.Fifo, -2)]
    public async Task Closed_period_inventory_is_corrected_in_the_current_period_without_rewriting_history(string method, decimal adjustment)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, method);
            if (method == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "WAC-PC", 10m);
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);
        await PostMrAsync(receipt, "WAC-PC", new DateTime(2026, 8, 5), 10m, 10m);
        await PostMiAsync(issue, "WAC-PC", new DateTime(2026, 8, 15), 4m);
        var close = CreatePeriodCloseService(TodayOct);
        var closedAugust = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo });
        Assert.True(closedAugust.Succeeded, closedAugust.ErrorMessage);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(x => x.ICode == "WAC-PC").Select(x => x.Id).SingleAsync();
        var service = InventoryLedgerTestFixture.CreateStockAdjustment(_factory, new DateTime(2026, 9, 20));
        IvStockAdjustmentSaveRequest Request(DateTime date) => new()
        {
            TrxDate = date, RefNo = "CLOSED-PERIOD-CORRECTION",
            Lines = [new IvStockAdjustmentLineRequest
            {
                BalLocId = pileId, ICode = "WAC-PC", Warehouse = "MAIN", Location = "BIN1",
                AdjustQty = adjustment, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE",
                UnitPrice = 10m, CostEvidenceType = adjustment > 0m ? InventoryCostEvidenceTypes.ManualApproved : null,
                CostOverrideReason = adjustment > 0m ? "Approved count correction" : null,
                Reason = IvAdjustmentReasons.Data
            }]
        };
        var refused = await service.SaveNewAsync(Request(new DateTime(2026, 8, 20)));
        Assert.False(refused.Succeeded);
        Assert.Contains("closed", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var saved = await service.SaveNewAsync(Request(new DateTime(2026, 9, 5)));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await service.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var batch = await db.IvTrxBatches.SingleAsync(x => x.BatchNo == saved.BatchNo);
            Assert.Equal("CLOSED-PERIOD-CORRECTION", batch.RefNo);
            Assert.False(string.IsNullOrWhiteSpace(batch.CreatedBy));
            var detail = await db.IvTrxBatchDetails.SingleAsync(x => x.BatchId == batch.Id);
            Assert.Equal(IvAdjustmentReasons.Data, IvStockAdjustmentLineInvariant.ParseStoredRemarks(detail.Remarks).Reason);
            if (adjustment > 0m)
                Assert.Equal((InventoryCostEvidenceTypes.ManualApproved, "Approved count correction"),
                    (detail.CostEvidenceType, detail.CostOverrideReason));
        }

        async Task AssertStateAsync(decimal qty)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "WAC-PC");
            Assert.Equal((qty, qty * 10m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(qty, (await db.IvBalLocs.SingleAsync(x => x.Id == pileId)).StdQty);
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(x => x.ItemCode == "WAC-PC").ToArrayAsync();
                Assert.Equal(qty, layers.Sum(x => x.RemainingQty));
                Assert.Equal(qty * 10m, layers.Sum(x => x.RemainingValue));
            }
        }
        async Task AssertSnapshotsAsync(int revision, decimal septemberQty)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var august = await db.StockValuationPeriodSnapshotHdrs.Include(x => x.Lines)
                .SingleAsync(x => x.PeriodKey == "2026-08" && x.Revision == 1);
            var augLine = Assert.Single(august.Lines, x => x.ItemCode == "WAC-PC");
            Assert.Equal((6m, 60m), (augLine.ClosingQty, augLine.ClosingValue));
            Assert.Equal(1, await db.StockValuationPeriodSnapshotHdrs.CountAsync(x => x.PeriodKey == "2026-08"));
            var september = await db.StockValuationPeriodSnapshotHdrs.Include(x => x.Lines)
                .SingleAsync(x => x.PeriodKey == "2026-09" && x.Revision == revision);
            var line = Assert.Single(september.Lines, x => x.ItemCode == "WAC-PC");
            Assert.Equal((6m, 60m, septemberQty, septemberQty * 10m),
                (line.OpeningQty, line.OpeningValue, line.ClosingQty, line.ClosingValue));
            var physical = await db.StockPeriodSnapshotHdrs.Include(x => x.Lines)
                .SingleAsync(x => x.PeriodKey == "2026-09" && x.Revision == revision);
            Assert.Equal(septemberQty, Assert.Single(physical.Lines,
                x => x.LedgerArea == "INVENTORY" && x.ItemCode == "WAC-PC").BaseQty);
        }

        await AssertStateAsync(6m + adjustment);
        var closedSeptember = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closedSeptember.Succeeded, closedSeptember.ErrorMessage);
        await AssertSnapshotsAsync(1, 6m + adjustment);
        var blockedRollback = await service.RollbackAsync([saved.BatchNo]);
        Assert.False(blockedRollback.Succeeded);
        await AssertStateAsync(6m + adjustment);
        var list = await close.ListAsync();
        Assert.True(list.Succeeded, list.ErrorMessage);
        var header = Assert.Single(list.ListPage!.Headers, x => x.PeriodFrom == SepFrom);
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify current-period correction rollback"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        var changedEnd = await close.CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = SepFrom, PeriodTo = SepTo.AddDays(-1)
        });
        Assert.False(changedEnd.Succeeded);
        Assert.Contains("original end date", changedEnd.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var rollback = await service.RollbackAsync([saved.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await AssertStateAsync(6m);
        var deleted = await service.DeleteAsync([saved.BatchNo]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        var reclosed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(reclosed.Succeeded, reclosed.ErrorMessage);
        await AssertSnapshotsAsync(1, 6m + adjustment);
        await AssertSnapshotsAsync(2, 6m);
        await AssertStateAsync(6m);
    }

    [Fact]
    public async Task Stock_valuation_allocation_preserves_rounding_across_warehouse_status_slices()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            db.IvWarehouses.Add(new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "WH2", IsActive = true });
            db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "WH2", LocCode = "BIN1", IsActive = true });
            db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "HOLD", IsActive = true });
            await db.SaveChangesAsync();
        }
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 8, 5), 1m, 1m);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 8, 6), 1m, 1m, "MAIN", "HOLD");
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 8, 7), 1m, 3m, "WH2", "HOLD");
        var report = new StockValuationReportService(_factory, new InventoryAsOfStockService());
        var query = new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = AugTo, GroupBy = IvStockSummaryGroupBys.ItemWarehouse };
        var rows = (await report.SearchAsync("DEMO", "HQ", query)).Rows;
        Assert.Equal(2, rows.Count);
        Assert.Equal(3.333333m, rows.Single(x => x.WhCode == "MAIN").InventoryValue);
        Assert.Equal(1.666667m, rows.Single(x => x.WhCode == "WH2").InventoryValue);
        Assert.Equal(5m, (await report.SummariseAsync("DEMO", "HQ", query)).TotalValue);
        query.IStatuses = ["HOLD"];
        Assert.Equal(3.333333m, (await report.SummariseAsync("DEMO", "HQ", query)).TotalValue);
    }

    [Fact]
    public Task Stock_valuation_filters_reconcile_branch_allocation_after_replay_close_and_rollback() =>
        ExerciseValuationFiltersAsync();

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_stock_valuation_filters_reconcile_branch_allocation_after_replay_close_and_rollback()
    {
        await PrepareSqlScratchAsync();
        await ExerciseValuationFiltersAsync();
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_wac_stock_card_shows_replay_and_rollback_movements_with_operational_estimates()
    {
        await PrepareSqlScratchAsync();
        await Wac_stock_card_shows_replay_and_rollback_movements_with_operational_estimates();
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_standard_stock_card_shows_replay_and_rollback_movements_with_operational_estimates()
    {
        await PrepareSqlScratchAsync();
        await ExerciseStockCardReplayAsync(StockCostMethods.Standard, 140m, 60m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_fifo_stock_card_shows_replay_and_rollback_movements_with_operational_estimates()
    {
        await PrepareSqlScratchAsync();
        await ExerciseStockCardReplayAsync(StockCostMethods.Fifo, 180m, 120m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_closed_period_inventory_correction_preserves_closed_snapshot()
    {
        await PrepareSqlScratchAsync();
        await Closed_period_inventory_is_corrected_in_the_current_period_without_rewriting_history(
            StockCostMethods.MovingAverage, 2m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_month_end_report_totals_match_snapshot_and_serialize_reclose()
    {
        var failure = new FailAfterCloseSaveInterceptor();
        await PrepareSqlScratchAsync(failure);
        await Wac_closed_august_allows_open_september_backdated_replay_without_mutating_august();
        var close = CreatePeriodCloseService(TodayOct);
        var header = Assert.Single((await close.ListAsync()).ListPage!.Headers, h => h.PeriodFrom == SepFrom);
        IvPeriodCloseRequest Reopen() => new()
        {
            Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify concurrent reclose"
        };
        var reopens = await Task.WhenAll(close.ReopenAsync(Reopen()), close.ReopenAsync(Reopen()));
        Assert.Single(reopens, x => x.Succeeded);
        IvPeriodCloseRequest Close() => new() { PeriodFrom = SepFrom, PeriodTo = SepTo };
        var changedEnd = await close.CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = SepFrom, PeriodTo = SepTo.AddDays(-1)
        });
        Assert.False(changedEnd.Succeeded);
        Assert.Contains("original end date", changedEnd.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        failure.Arm();
        var injected = await Assert.ThrowsAnyAsync<Exception>(() => close.CloseAsync(Close()));
        Assert.Contains("Injected close-save failure", injected.ToString(), StringComparison.Ordinal);
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(IvPeriodCloseStatuses.Reopened,
                (await verify.IvPeriodCloseHdrs.SingleAsync(h => h.Id == header.Id)).Status);
            Assert.Equal(0, await verify.IvPeriodCloseBals.CountAsync(x => x.PeriodCloseId == header.Id));
            Assert.Equal(1, await verify.StockValuationPeriodSnapshotHdrs.CountAsync(h => h.PeriodKey == "2026-09"));
            Assert.Equal(1, await verify.StockPeriodSnapshotHdrs.CountAsync(h => h.PeriodKey == "2026-09"));
        }
        var closes = await Task.WhenAll(close.CloseAsync(Close()), close.CloseAsync(Close()));
        Assert.Single(closes, x => x.Succeeded);
        await using var db = await _factory.CreateDbContextAsync();
        var snapshot = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
            .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == 2);
        var line = Assert.Single(snapshot.Lines, x => x.ItemCode == "WAC-PC");
        var current = await db.IvPeriodCloseHdrs.SingleAsync(h => h.Id == header.Id);
        Assert.Equal((line.OpeningValue, line.InValue, line.OutValue, line.ClosingValue),
            (current.TotalOpeningValue, current.TotalInValue, current.TotalOutValue, current.TotalClosingValue));
        Assert.Equal(2, await db.StockValuationPeriodSnapshotHdrs.CountAsync(h => h.PeriodKey == "2026-09"));

        // An empty retired epoch carrying a higher-revision sealed snapshot must not override
        // the active epoch's valuation report totals on SQL Server.
        var retired = new StockLedgerEpoch
        {
            CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = SepFrom,
            Version = 2, Status = StockLedgerEpochStatuses.Retired,
            MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('Q', 64),
            ActivatedAtUtc = DateTime.UtcNow.AddDays(-2), ActivatedBy = "TEST"
        };
        db.StockLedgerEpochs.Add(retired);
        await db.SaveChangesAsync();
        var retiredSnapshot = new StockValuationPeriodSnapshotHdr
        {
            CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = retired.Id,
            PeriodKey = "2026-09", Revision = 9, PostingSequenceWatermark = 999999,
            ValuationStatus = "SEALED", CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST",
            Lines =
            [
                new StockValuationPeriodSnapshotLine
                {
                    ItemCode = "WAC-PC", BaseUom = "EA", CostMethod = StockCostMethods.MovingAverage,
                    OpeningQty = 0m, OpeningValue = 0m, InQty = 99m, InValue = 990m,
                    OutQty = 0m, OutValue = 0m, AdjustmentQty = 0m, AdjustmentValue = 0m,
                    ClosingQty = 99m, ClosingValue = 990m
                }
            ]
        };
        retiredSnapshot.SourceDataHash = StockValuationSnapshotBuilder.ComputeBoundSourceDataHash(
            retiredSnapshot, SepFrom, SepTo);
        db.StockValuationPeriodSnapshotHdrs.Add(retiredSnapshot);
        await db.SaveChangesAsync();

        var report = new StockValuationReportService(_factory, new InventoryAsOfStockService());
        var reportSummary = await report.SummariseAsync(
            "DEMO", "HQ", new IvStockSummaryQuery { AsOfDate = SepTo, GroupBy = IvStockSummaryGroupBys.Item, Take = 50 });
        Assert.Equal(15m, reportSummary.TotalQty);
        Assert.Equal(307.50m, reportSummary.TotalValue);
        Assert.Equal(0, reportSummary.UnresolvedCount);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_legacy_partial_reclose_snapshot_is_not_used_as_a_full_month()
    {
        await PrepareSqlScratchAsync();
        await ExerciseLegacyPartialRecloseAsync(unversionedHash: true);
    }

    private sealed class FailReceiptInsertInterceptor : SaveChangesInterceptor
    {
        private int _armed;
        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<IvTrxBatch>().Any(e => e.State == EntityState.Added)
                && Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
                throw new InvalidOperationException("Injected receipt draft insert failure");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CloseReconciliationBarrier : DbCommandInterceptor
    {
        private int _armed;
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Reached => _reached.Task;
        public void Arm() => Interlocked.Exchange(ref _armed, 1);
        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM [IvBalLoc]", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
            {
                _reached.TrySetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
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

    private async Task PrepareSqlScratchAsync(params IInterceptor[] interceptors)
    {
        var connectionString = Environment.GetEnvironmentVariable(IvMultiWacReceiptSqlServerTests.ConnectionEnvironment)
            ?? throw new InvalidOperationException("An isolated SQL Server connection is required.");
        var connectionInfo = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
        if (!string.Equals(connectionInfo.DataSource, @".\SQLEXPRESS", StringComparison.OrdinalIgnoreCase)
            || !System.Text.RegularExpressions.Regex.IsMatch(connectionInfo.InitialCatalog,
                @"\ACodex_ReplayNeutral_Test_[0-9a-f]{12}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new InvalidOperationException("The SQL test requires a dedicated SQLEXPRESS scratch database.");
        await using (var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT CASE WHEN DB_NAME() = @name THEN COUNT(*) ELSE -1 END FROM sys.tables";
            command.Parameters.AddWithValue("@name", connectionInfo.InitialCatalog);
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) != 0)
                throw new InvalidOperationException("The identity-checked scratch database must be empty.");
        }
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString);
        if (interceptors.Length != 0)
            options.AddInterceptors(interceptors);
        _factory = new TestDbContextFactory(options.Options);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();
        await InitializeAsync();
    }

    private async Task ExerciseValuationFiltersAsync()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            db.IvWarehouses.Add(new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "WH2", IsActive = true });
            db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "WH2", LocCode = "BIN1", IsActive = true });
            db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "HOLD", IsActive = true });
            await db.SaveChangesAsync();
        }

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 8, 5, 9, 0, 0), 10m, 10m);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 8, 6, 9, 0, 0), 10m, 10m, "WH2", "HOLD");
        await PostMrAsync(mr, "FIFO-PC", new DateTime(2026, 8, 7, 9, 0, 0), 5m, 20m);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 8, 8, 9, 0, 0), 2m, 10m, "MAIN", "HOLD");
        await PostMiAsync(mi, "WAC-PC", new DateTime(2026, 8, 15, 9, 0, 0), 6m);

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var service = new IvStockSummaryService(new IvStockInquiryRepository(_factory),
            InventoryTenantTestHelper.CreateTenantContext(), access.Object,
            new StockValuationReportService(_factory, new InventoryAsOfStockService()));

        async Task AssertReportAsync(decimal branchQty, decimal branchValue, decimal mainValue, decimal wh2Value, decimal activeValue)
        {
            var item = new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = AugTo, GroupBy = IvStockSummaryGroupBys.Item };
            var search = await service.SearchAsync(MenuCodes.InventoryStockValue, item);
            Assert.True(search.Succeeded, search.Message);
            var row = Assert.Single(search.Data!.Rows);
            Assert.Equal("WAC-PC", row.ICode);
            Assert.Equal((branchQty, branchValue, "RESOLVED"), (row.TotalQty, row.InventoryValue, row.ValuationStatus));
            var summary = await service.GetSummaryAsync(MenuCodes.InventoryStockValue, item);
            Assert.True(summary.Succeeded, summary.Message);
            Assert.Equal(branchValue, summary.Data!.TotalValue);

            var allItems = new IvStockSummaryQuery { AsOfDate = AugTo, GroupBy = IvStockSummaryGroupBys.Item };
            var unfiltered = await service.SearchAsync(MenuCodes.InventoryStockValue, allItems);
            Assert.True(unfiltered.Succeeded, unfiltered.Message);
            Assert.Equal(2, unfiltered.Data!.Rows.Count);
            Assert.Equal(branchValue + 100m, (await service.GetSummaryAsync(MenuCodes.InventoryStockValue, allItems)).Data!.TotalValue);
            var byWarehouse = new IvStockSummaryQuery { AsOfDate = AugTo, GroupBy = IvStockSummaryGroupBys.Warehouse };
            var warehouses = (await service.SearchAsync(MenuCodes.InventoryStockValue, byWarehouse)).Data!.Rows;
            Assert.Equal(2, warehouses.Count);
            Assert.Equal(mainValue + 100m, warehouses.Single(x => x.WhCode == "MAIN").InventoryValue);
            Assert.Equal(wh2Value, warehouses.Single(x => x.WhCode == "WH2").InventoryValue);
            var byClass = new IvStockSummaryQuery { AsOfDate = AugTo, GroupBy = IvStockSummaryGroupBys.Class };
            Assert.Equal(branchValue + 100m,
                Assert.Single((await service.SearchAsync(MenuCodes.InventoryStockValue, byClass)).Data!.Rows).InventoryValue);

            var allocations = new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = AugTo, GroupBy = IvStockSummaryGroupBys.ItemWarehouse, Take = 20 };
            var all = await service.SearchAsync(MenuCodes.InventoryStockValue, allocations);
            Assert.True(all.Succeeded, all.Message);
            Assert.Equal(2, all.Data!.Rows.Count);
            Assert.All(all.Data.Rows, x => Assert.Equal("RESOLVED", x.ValuationStatus));
            Assert.Equal(mainValue, all.Data.Rows.Single(x => x.WhCode == "MAIN").InventoryValue);
            Assert.Equal(wh2Value, all.Data.Rows.Single(x => x.WhCode == "WH2").InventoryValue);

            allocations.WhCode = "MAIN";
            var filtered = await service.SearchAsync(MenuCodes.InventoryStockValue, allocations);
            Assert.True(filtered.Succeeded, filtered.Message);
            var main = Assert.Single(filtered.Data!.Rows);
            Assert.Equal(("WAC-PC", "MAIN", 6m, mainValue, "RESOLVED"),
                (main.ICode, main.WhCode, main.TotalQty, main.InventoryValue, main.ValuationStatus));
            var filteredSummary = await service.GetSummaryAsync(MenuCodes.InventoryStockValue, allocations);
            Assert.True(filteredSummary.Succeeded, filteredSummary.Message);
            Assert.Equal(mainValue, filteredSummary.Data!.TotalValue);
            var exported = await service.ExportRowsAsync(MenuCodes.InventoryStockValue, allocations);
            Assert.True(exported.Succeeded, exported.Message);
            Assert.Equal(mainValue, Assert.Single(exported.Data!.Rows).InventoryValue);
            var itemInMain = new IvStockSummaryQuery { ICode = "WAC-PC", WhCode = "MAIN", AsOfDate = AugTo };
            var itemInMainRow = Assert.Single((await service.SearchAsync(MenuCodes.InventoryStockValue, itemInMain)).Data!.Rows);
            Assert.Equal((6m, mainValue), (itemInMainRow.TotalQty, itemInMainRow.InventoryValue));
            Assert.Equal(mainValue, (await service.GetSummaryAsync(MenuCodes.InventoryStockValue, itemInMain)).Data!.TotalValue);

            var active = new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = AugTo, IStatuses = ["ACTIVE"] };
            var activeRow = Assert.Single((await service.SearchAsync(MenuCodes.InventoryStockValue, active)).Data!.Rows);
            Assert.Equal((4m, activeValue), (activeRow.TotalQty, activeRow.InventoryValue));
            var held = new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = AugTo, IStatuses = ["HOLD"] };
            var heldRow = Assert.Single((await service.SearchAsync(MenuCodes.InventoryStockValue, held)).Data!.Rows);
            Assert.Equal((branchQty - 4m, branchValue - activeValue), (heldRow.TotalQty, heldRow.InventoryValue));
            var byText = new IvStockSummaryQuery { AsOfDate = AugTo, SearchText = "WH2" };
            var textRow = Assert.Single((await service.SearchAsync(MenuCodes.InventoryStockValue, byText)).Data!.Rows);
            Assert.Equal(("WAC-PC", wh2Value), (textRow.ICode, textRow.InventoryValue));
            var noClass = new IvStockSummaryQuery { AsOfDate = AugTo, IClassCode = "MISSING" };
            Assert.Empty((await service.SearchAsync(MenuCodes.InventoryStockValue, noClass)).Data!.Rows);
            var noWarehouse = new IvStockSummaryQuery { AsOfDate = AugTo, WhCode = "MISSING" };
            Assert.Empty((await service.SearchAsync(MenuCodes.InventoryStockValue, noWarehouse)).Data!.Rows);
        }

        await AssertReportAsync(16m, 160m, 60m, 100m, 40m);
        var late = await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 8, 3, 9, 0, 0), 22m, 20m, "WH2", "HOLD");
        await AssertReportAsync(38m, 570m, 90m, 480m, 60m);

        var close = CreatePeriodCloseService(TodayOct);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo });
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        await AssertReportAsync(38m, 570m, 90m, 480m, 60m);
        var header = Assert.Single((await close.ListAsync()).ListPage!.Headers);
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify valuation report after rollback" });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        var rolledBack = await mr.RollbackAsync([late]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await AssertReportAsync(16m, 160m, 60m, 100m, 40m);
        var deleted = await mr.DeleteAsync([late]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        var reclosed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = AugFrom, PeriodTo = AugTo });
        Assert.True(reclosed.Succeeded, reclosed.ErrorMessage);
        await AssertReportAsync(16m, 160m, 60m, 100m, 40m);

        var noPrice = new Mock<IAccessRightService>();
        noPrice.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string permission, CancellationToken _) => permission != PermissionCodes.ViewPrice);
        var masked = new IvStockSummaryService(new IvStockInquiryRepository(_factory),
            InventoryTenantTestHelper.CreateTenantContext(), noPrice.Object,
            new StockValuationReportService(_factory, new InventoryAsOfStockService()));
        var maskedQuery = new IvStockSummaryQuery { ICode = "WAC-PC", AsOfDate = AugTo };
        var maskedRow = Assert.Single((await masked.SearchAsync(MenuCodes.InventoryStockValue, maskedQuery)).Data!.Rows);
        Assert.Null(maskedRow.InventoryValue);
        Assert.Null(maskedRow.EstValue);
        Assert.Null((await masked.GetSummaryAsync(MenuCodes.InventoryStockValue, maskedQuery)).Data!.TotalValue);
        Assert.Null(Assert.Single((await masked.ExportRowsAsync(MenuCodes.InventoryStockValue, maskedQuery)).Data!.Rows).InventoryValue);

        int activeMain;
        int heldWh2;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            activeMain = await db.IvBalLocs.Where(x => x.ICode == "WAC-PC" && x.WhCode == "MAIN" && x.IStatus == "ACTIVE")
                .Select(x => x.Id).SingleAsync();
            heldWh2 = await db.IvBalLocs.Where(x => x.ICode == "WAC-PC" && x.WhCode == "WH2" && x.IStatus == "HOLD")
                .Select(x => x.Id).SingleAsync();
        }
        var inconsistentPhysical = new Mock<IInventoryAsOfStockService>();
        inconsistentPhysical.Setup(x => x.GetAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AppDbContext _, string _, string _, IReadOnlyCollection<int> ids, DateTime _, CancellationToken _) =>
                (IReadOnlyDictionary<int, InventoryAsOfStock>)ids.ToDictionary(id => id, id =>
                {
                    var qty = id == activeMain ? 1m : id == heldWh2 ? -1m : 0m;
                    return new InventoryAsOfStock(id, qty, qty, qty);
                }));
        var uncertain = new IvStockSummaryService(new IvStockInquiryRepository(_factory),
            InventoryTenantTestHelper.CreateTenantContext(), access.Object,
            new StockValuationReportService(_factory, inconsistentPhysical.Object));
        var uncertainQuery = new IvStockSummaryQuery { ICode = "WAC-PC", WhCode = "MAIN", AsOfDate = AugTo };
        var uncertainRow = Assert.Single((await uncertain.SearchAsync(MenuCodes.InventoryStockValue, uncertainQuery)).Data!.Rows);
        Assert.Equal("QTY_MISMATCH", uncertainRow.ValuationStatus);
        Assert.Null(uncertainRow.InventoryValue);
        var uncertainSummary = (await uncertain.GetSummaryAsync(MenuCodes.InventoryStockValue, uncertainQuery)).Data!;
        Assert.Null(uncertainSummary.TotalValue);
        Assert.Equal(1, uncertainSummary.UnresolvedCount);

        var missingPhysical = new Mock<IInventoryAsOfStockService>();
        missingPhysical.Setup(x => x.GetAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AppDbContext _, string _, string _, IReadOnlyCollection<int> ids, DateTime _, CancellationToken _) =>
                (IReadOnlyDictionary<int, InventoryAsOfStock>)ids.ToDictionary(id => id,
                    id => new InventoryAsOfStock(id, 0m, 0m, 0m)));
        var missing = new IvStockSummaryService(new IvStockInquiryRepository(_factory),
            InventoryTenantTestHelper.CreateTenantContext(), access.Object,
            new StockValuationReportService(_factory, missingPhysical.Object));
        var missingQuery = new IvStockSummaryQuery { ICode = "WAC-PC", WhCode = "MAIN", AsOfDate = AugTo, IncludeZeroQty = false };
        var missingRow = Assert.Single((await missing.SearchAsync(MenuCodes.InventoryStockValue, missingQuery)).Data!.Rows);
        Assert.Equal("QTY_MISMATCH", missingRow.ValuationStatus);
        Assert.Null(missingRow.InventoryValue);
        var missingSummary = (await missing.GetSummaryAsync(MenuCodes.InventoryStockValue, missingQuery)).Data!;
        Assert.Null(missingSummary.TotalValue);
        Assert.Equal(1, missingSummary.UnresolvedCount);
    }

    private IvPeriodCloseService CreatePeriodCloseService(DateTime today, bool denyPrice = false)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        if (denyPrice)
            access.Setup(x => x.CanAsync(It.IsAny<string>(), PermissionCodes.ViewPrice, It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var reconciliation = new IvInventoryReconciliationService(_factory, tenant, access.Object);
        return new IvPeriodCloseService(
            _factory, tenant, access.Object,
            new FixedCurrentDateService(today), reconciliation,
            NullLogger<IvPeriodCloseService>.Instance);
    }

    private static IvMiscReceiptSaveRequest MiscReceiptDraft(DateTime date) => new()
    {
        TrxDate = date,
        Lines =
        [
            new IvMiscReceiptLineRequest
            {
                ICode = "WAC-PC", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 2m,
                Uom = "EA", UnitPrice = 10m, PriceConfirmed = true,
                IClassCode = "RAW", IStatus = "ACTIVE", Reason = "PC_TEST"
            }
        ]
    };

    private static async Task<int> PostMrAsync(IvMiscReceiptService mr, string item, DateTime date, decimal qty, decimal price, string warehouse = "MAIN", string status = "ACTIVE")
    {
        var save = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = date,
            Lines =
            [
                new IvMiscReceiptLineRequest
                {
                    ICode = item, ToWarehouse = warehouse, ToLocation = "BIN1",
                    Quantity = qty, Uom = "EA", UnitPrice = price, PriceConfirmed = true,
                    IClassCode = "RAW", IStatus = status, Reason = "PC_TEST"
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var post = await mr.PostAsync([save.BatchNo]);
        Assert.True(post.Succeeded, post.ErrorMessage);
        return save.BatchNo;
    }

    private async Task<int> PostMiAsync(IvMiscIssueService mi, string item, DateTime date, decimal qty)
    {
        int balId;
        await using (var db = await _factory.CreateDbContextAsync())
            balId = await db.IvBalLocs.Where(b => b.ICode == item && b.WhCode == "MAIN" && b.IStatus == "ACTIVE").Select(b => b.Id).SingleAsync();
        var save = await mi.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = date,
            Lines =
            [
                new IvMiscIssueLineRequest
                {
                    FromBalLocId = balId, ICode = item, FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = qty, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "PC_TEST"
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var post = await mi.PostAsync([save.BatchNo]);
        Assert.True(post.Succeeded, post.ErrorMessage);
        return save.BatchNo;
    }
}
