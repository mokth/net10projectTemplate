using System.Data.Common;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Tests.Procurement.Transaction;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Inventory.Transaction;

[Trait(TestCategories.Name, TestCategories.Inventory)]
public sealed class ItemCostInquiryTests : IAsyncLifetime
{
    private static readonly DateTime SepFrom = new(2026, 9, 1);
    private static readonly DateTime SepTo = new(2026, 9, 30);
    private static readonly DateTime TodayOct = new(2026, 10, 15);

    private readonly SqliteConnection _connection;
    private readonly WriteDetectorInterceptor _writeDetector = new();
    private readonly IDbContextFactory<AppDbContext> _factory;

    public ItemCostInquiryTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _factory = new TestDbContextFactory(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(_connection)
                .AddInterceptors(_writeDetector)
                .Options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    public async Task InitializeAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        await InventoryLedgerTestFixture.SeedCompanyAsync(db);
        db.IvWarehouses.AddRange(
            new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", IsActive = true },
            new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "SEC", IsActive = true });
        db.IvLocations.AddRange(
            new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true },
            new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "SEC", LocCode = "BIN2", IsActive = true });
        db.MsUoms.AddRange(
            new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true },
            new MsUom { CompanyCode = "DEMO", UomCode = "KG", IsActive = true });
        db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
        db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "ACTIVE", IsActive = true });
        db.IvStockMasters.AddRange(
            new IvStockMaster { CompanyCode = "DEMO", ICode = "WAC-PC", IDesc = "WAC Test Item", IClassCode = "RAW", StdUom = "EA", StockControl = true, IsActive = true, PurchasePrice = 10m },
            new IvStockMaster { CompanyCode = "DEMO", ICode = "INACTIVE-01", IDesc = "Old Historical Item", IClassCode = "RAW", StdUom = "EA", StockControl = true, IsActive = false, PurchasePrice = 10m });
        await db.SaveChangesAsync();
        await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Theory]
    [InlineData(StockCostMethods.MovingAverage, 210, 90)]
    [InlineData(StockCostMethods.Fifo, 180, 120)]
    [InlineData(StockCostMethods.Standard, 140, 60)]
    public async Task Primary_replay_rollback_repost_reconciles_across_all_three_methods(
        string method, decimal replayClosingValue, decimal replayIssueCost)
    {
        await SeedPolicyAsync(method);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);

        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 5, 9, 0, 0), 10m, 10m);
        var issueBatch = await PostMiAsync(mi, "WAC-PC", new DateTime(2026, 9, 15, 9, 0, 0), 6m);

        var inquiry = CreateInquiryService();

        // Stage 1: Before backdated receipt — all three methods show 4 EA / RM40 / RM60 issue.
        _writeDetector.TrackWrites = true;
        var before = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, SepTo));
        Assert.True(before.Succeeded, before.Message);
        Assert.Equal(4m, before.Data!.Summary.ClosingQty);
        Assert.Equal(40m, before.Data.Summary.ClosingValue);
        var issueBefore = Assert.Single(before.Data.Rows, r => r.BatchNo == issueBatch);
        Assert.Equal(-60m, issueBefore.SignedValue);
        Assert.Empty(_writeDetector.Writes);
        _writeDetector.TrackWrites = false;

        // Characterization check: exact-item report path matches full public StockValuationReportService.
        var reportService = new StockValuationReportService(_factory, new InventoryAsOfStockService());
        var publicReport = await reportService.SearchAsync("DEMO", "HQ", new IvStockSummaryQuery
        {
            GroupBy = IvStockSummaryGroupBys.Item,
            ICode = "WAC-PC",
            AsOfDate = SepTo,
            IncludeZeroQty = true
        });
        var pubRow = Assert.Single(publicReport.Rows);
        Assert.Equal(pubRow.TotalQty, before.Data.Summary.ClosingQty);
        Assert.Equal(pubRow.InventoryValue, before.Data.Summary.ClosingValue);

        // Stage 2: Post backdated receipt dated 03/09 for 10 @ RM20.
        var lateBatch = await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 3, 9, 0, 0), 10m, 20m);

        _writeDetector.TrackWrites = true;
        var afterReplay = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, SepTo));
        Assert.True(afterReplay.Succeeded, afterReplay.Message);
        Assert.Equal(14m, afterReplay.Data!.Summary.ClosingQty);
        Assert.Equal(replayClosingValue, afterReplay.Data.Summary.ClosingValue);
        Assert.Equal(14m, afterReplay.Data.Summary.PhysicalQty);
        Assert.Equal(0m, afterReplay.Data.Summary.QtyDifference);
        Assert.True(afterReplay.Data.Summary.MoneyAuthoritative);

        var issueReplayed = Assert.Single(afterReplay.Data.Rows, r => r.BatchNo == issueBatch);
        Assert.Equal(-6m, issueReplayed.SignedQty);
        Assert.Equal(-replayIssueCost, issueReplayed.SignedValue);
        if (method != StockCostMethods.Standard)
        {
            Assert.True(issueReplayed.IsRepriced);
            Assert.NotNull(issueReplayed.RevisionSummary);
        }

        if (method == StockCostMethods.Fifo)
        {
            Assert.Equal(12.857143m, afterReplay.Data.Summary.CarryingUnitCost);
            // Current open layers on TodayOct should expose oldest layer rate RM20 distinctly.
            var asOfToday = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, TodayOct));
            Assert.True(asOfToday.Succeeded, asOfToday.Message);
            Assert.Equal(12.857143m, asOfToday.Data!.Summary.CarryingUnitCost);
            Assert.Equal(20m, asOfToday.Data.Summary.MethodSpecificRate);
            Assert.Contains("Oldest open layer", asOfToday.Data.Summary.MethodSpecificRateLabel ?? string.Empty);
        }

        // Verify Explain notes Stock Card difference when financial issue cost changed.
        if (method != StockCostMethods.Standard)
        {
            var explained = await inquiry.ExplainAsync(new ItemCostExplainRequest(
                "WAC-PC", "EA", SepFrom, SepTo, issueReplayed.GroupKey, issueReplayed.AnchorFactId, afterReplay.Data.DataStamp));
            Assert.True(explained.Succeeded, explained.Message);
            Assert.NotNull(explained.Data!.StockCardDifferenceNote);
            Assert.Contains("60", explained.Data.StockCardDifferenceNote);
        }
        Assert.Empty(_writeDetector.Writes);
        _writeDetector.TrackWrites = false;

        // Stage 3: Roll back backdated receipt -> restores 4 EA / RM40 / RM60 while keeping audit trail.
        var rollback = await mr.RollbackAsync([lateBatch]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);

        var afterRollback = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, SepTo));
        Assert.True(afterRollback.Succeeded, afterRollback.Message);
        Assert.Equal(4m, afterRollback.Data!.Summary.ClosingQty);
        Assert.Equal(40m, afterRollback.Data.Summary.ClosingValue);
        Assert.Equal(-60m, Assert.Single(afterRollback.Data.Rows, r => r.BatchNo == issueBatch).SignedValue);
        Assert.Contains(afterRollback.Data.Rows, r => r.BatchNo == lateBatch && r.IsReversal);

        // Stage 4: Repost once -> matches replay totals with no duplicate effective movement.
        var repost = await mr.PostAsync([lateBatch]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);

        var afterRepost = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, SepTo));
        Assert.True(afterRepost.Succeeded, afterRepost.Message);
        Assert.Equal(14m, afterRepost.Data!.Summary.ClosingQty);
        Assert.Equal(replayClosingValue, afterRepost.Data.Summary.ClosingValue);
        Assert.Equal(-replayIssueCost, Assert.Single(afterRepost.Data.Rows, r => r.BatchNo == issueBatch).SignedValue);
    }

    [Fact]
    public async Task Fifo_multi_layer_final_depletion_and_closed_cutover_layer_exclusion()
    {
        await SeedPolicyAsync(StockCostMethods.Fifo);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);

        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 2, 9, 0, 0), 10m, 10m);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 4, 9, 0, 0), 5m, 12m);
        var issue12 = await PostMiAsync(mi, "WAC-PC", new DateTime(2026, 9, 10, 9, 0, 0), 12m);

        var inquiry = CreateInquiryService();
        var mid = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, TodayOct));
        Assert.True(mid.Succeeded, mid.Message);
        Assert.Equal(3m, mid.Data!.Summary.ClosingQty);
        Assert.Equal(36m, mid.Data.Summary.ClosingValue);
        Assert.Equal(-124m, Assert.Single(mid.Data.Rows, r => r.BatchNo == issue12).SignedValue);
        Assert.True(mid.Data.MethodPanel.CurrentFifoLayersSafe);

        // Final depletion of remaining 3 EA -> zero quantity and zero value, no derived rate.
        await PostMiAsync(mi, "WAC-PC", new DateTime(2026, 9, 12, 9, 0, 0), 3m);
        var zero = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, TodayOct));
        Assert.True(zero.Succeeded, zero.Message);
        Assert.Equal(ItemCostInquiryStatuses.ZeroBalance, zero.StatusCode);
        Assert.Equal(0m, zero.Data!.Summary.ClosingQty);
        Assert.Equal(0m, zero.Data.Summary.ClosingValue);
        Assert.Null(zero.Data.Summary.CarryingUnitCost);

        // Seed a CLOSED cutover layer with non-zero remainder to ensure it NEVER appears as open.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var originFact = await db.StockValuationFacts.FirstAsync(f => f.Direction > 0);
            db.StockFifoLayers.Add(new StockFifoLayer
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                ItemCode = "WAC-PC",
                BaseUom = "EA",
                OriginValuationFactId = originFact.Id,
                OriginStockPostingId = originFact.StockPostingId,
                ReceiptEffectiveAt = new DateTime(2026, 9, 1),
                OriginalQty = 2m,
                RemainingQty = 2m,
                OriginalValue = 20m,
                RemainingValue = 20m,
                CurrentUnitCost = 10m,
                SourceDocumentType = "MR",
                SourceDocumentNo = "CUTOVER-CLOSED",
                Status = StockFifoLayerStatuses.Closed
            });
            await db.SaveChangesAsync();
        }

        var afterClosedLayer = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, TodayOct));
        Assert.True(afterClosedLayer.Succeeded, afterClosedLayer.Message);
        Assert.DoesNotContain(afterClosedLayer.Data!.MethodPanel.CurrentOpenFifoLayers, l => l.SourceDocumentNo == "CUTOVER-CLOSED");
    }

    [Fact]
    public async Task Filters_paging_dates_inactive_item_quiet_month_and_document_finder_behave_correctly()
    {
        await SeedPolicyAsync(StockCostMethods.MovingAverage);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var b1 = await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 1, 9, 0, 0), 10m, 10m, "MAIN", "BIN1");
        var b2 = await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 2, 23, 59, 0), 10m, 14m, "SEC", "BIN2");
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 3, 0, 0, 1), 5m, 20m, "MAIN", "BIN1");

        var inquiry = CreateInquiryService();

        // End-of-day on 02/09 included, next day 03/09 excluded.
        var asOfSep2 = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", new DateTime(2026, 9, 1), new DateTime(2026, 9, 2)));
        Assert.True(asOfSep2.Succeeded, asOfSep2.Message);
        Assert.Equal(20m, asOfSep2.Data!.Summary.ClosingQty);
        Assert.Equal(240m, asOfSep2.Data.Summary.ClosingValue);

        // Warehouse filter preserves whole-branch closing totals and reports filtered count separately.
        var whFiltered = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, SepTo, WarehouseCode: "SEC"));
        Assert.True(whFiltered.Succeeded, whFiltered.Message);
        Assert.Equal(3, whFiltered.Data!.TotalBranchMovements);
        Assert.Equal(1, whFiltered.Data.FilteredMovementCount);
        Assert.Equal(25m, whFiltered.Data.Summary.ClosingQty);
        Assert.Equal(340m, whFiltered.Data.Summary.ClosingValue);
        Assert.Equal(10m, whFiltered.Data.Summary.SelectedWarehousePhysicalQty);

        // Paging carries prior running balances across pages.
        var page1 = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, SepTo, Page: 1, PageSize: 2));
        var page2 = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, SepTo, Page: 2, PageSize: 2, ExpectedDataStamp: page1.Data!.DataStamp));
        Assert.True(page2.Succeeded, page2.Message);
        var lastRow = Assert.Single(page2.Data!.Rows);
        Assert.Equal(25m, lastRow.BalanceQtyAfter);
        Assert.Equal(340m, lastRow.BalanceValueAfter);

        // Quiet month (October) carries proven opening forward.
        var octQuiet = await inquiry.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", new DateTime(2026, 10, 1), TodayOct));
        Assert.True(octQuiet.Succeeded, octQuiet.Message);
        Assert.Equal(ItemCostInquiryStatuses.NoActivity, octQuiet.StatusCode);
        Assert.Equal(25m, octQuiet.Data!.Summary.OpeningQty);
        Assert.Equal(340m, octQuiet.Data.Summary.OpeningValue);
        Assert.Equal(25m, octQuiet.Data.Summary.ClosingQty);
        Assert.Equal(340m, octQuiet.Data.Summary.ClosingValue);

        // Inactive item resolves via exact-code path.
        var inactive = await inquiry.ResolveItemAsync("INACTIVE-01");
        Assert.True(inactive.Succeeded, inactive.Message);
        Assert.False(inactive.Data!.IsActive);

        // Document finder locates exact batch and gives DO hint when missing.
        var found = await inquiry.FindDocumentAsync(new ItemCostDocumentFindRequest(b2.ToString()));
        Assert.True(found.Succeeded, found.Message);
        var cand = Assert.Single(found.Data!.Candidates);
        Assert.Equal("WAC-PC", cand.ItemCode);
        Assert.Equal(b2, cand.BatchNo);

        var missing = await inquiry.FindDocumentAsync(new ItemCostDocumentFindRequest("INV-NO-STOCK-999"));
        Assert.False(missing.Succeeded);
        Assert.Contains("Delivery Order", missing.Guidance ?? string.Empty);
    }

    [Fact]
    public async Task Authorization_and_scope_guards_fail_closed()
    {
        await SeedPolicyAsync(StockCostMethods.MovingAverage);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        await PostMrAsync(mr, "WAC-PC", new DateTime(2026, 9, 5, 9, 0, 0), 10m, 10m);

        // ACCESS alone (without VIEW_COST) denied with Stock Card guidance.
        var accessOnly = CreateInquiryService(canAccess: true, canViewCost: false, canStockCard: true);
        var denied = await accessOnly.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, SepTo));
        Assert.False(denied.Succeeded);
        Assert.Equal(ItemCostInquiryStatuses.AccessDenied, denied.StatusCode);
        Assert.Null(denied.Data);
        Assert.True(denied.CanOpenStockCard);

        // Future ToDate rejected.
        var allowed = CreateInquiryService();
        var future = await allowed.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, TodayOct.AddDays(1)));
        Assert.False(future.Succeeded);
        Assert.Equal(ItemCostInquiryStatuses.ValidationFailed, future.StatusCode);

        // Wrong ExpectedBranchCode never switches branch — stays on HQ and surfaces warning.
        var mismatchBranch = await allowed.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, SepTo, ExpectedBranchCode: "JB"));
        Assert.True(mismatchBranch.Succeeded, mismatchBranch.Message);
        Assert.Equal("HQ", mismatchBranch.Data!.Applied.BranchCode);
        Assert.NotNull(mismatchBranch.Data.BranchMismatchWarning);

        // Cross-epoch ambiguity blocks monetary totals.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.StockLedgerEpochs.Add(new StockLedgerEpoch
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                EffectiveFrom = new DateTime(2026, 1, 1),
                Version = 2,
                Status = StockLedgerEpochStatuses.Active,
                MigrationBatchId = Guid.NewGuid(),
                ReconciliationManifestHash = new string('B', 64),
                ActivatedAtUtc = DateTime.UtcNow,
                ActivatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }
        var ambiguous = await allowed.GetPageAsync(new ItemCostInquiryQuery("WAC-PC", SepFrom, SepTo));
        Assert.False(ambiguous.Succeeded);
        Assert.Equal(ItemCostInquiryStatuses.Unresolved, ambiguous.StatusCode);
    }

    private async Task SeedPolicyAsync(string method)
    {
        await using var db = await _factory.CreateDbContextAsync();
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

    private ItemCostInquiryService CreateInquiryService(
        bool canAccess = true,
        bool canViewCost = true,
        bool canExport = true,
        bool canStockCard = true)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.RefreshPermissionsAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        access.Setup(x => x.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.Access, It.IsAny<CancellationToken>())).ReturnsAsync(canAccess);
        access.Setup(x => x.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.ViewCost, It.IsAny<CancellationToken>())).ReturnsAsync(canViewCost);
        access.Setup(x => x.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.Export, It.IsAny<CancellationToken>())).ReturnsAsync(canExport);
        access.Setup(x => x.CanAsync(MenuCodes.InventoryStockCard, PermissionCodes.Access, It.IsAny<CancellationToken>())).ReturnsAsync(canStockCard);
        access.Setup(x => x.CanAsync(MenuCodes.InventoryStockValue, PermissionCodes.Access, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        access.Setup(x => x.CanAsync(MenuCodes.InventoryMiscReceipt, PermissionCodes.Access, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        access.Setup(x => x.CanAsync(MenuCodes.InventoryMiscIssue, PermissionCodes.Access, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        return new ItemCostInquiryService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(),
            access.Object,
            new FixedCurrentDateService(TodayOct),
            new StockValuationReportService(_factory, new InventoryAsOfStockService()),
            new StockCostMethodResolver(),
            new ItemStandardCostResolver(),
            NullLogger<ItemCostInquiryService>.Instance);
    }

    private static async Task<int> PostMrAsync(IvMiscReceiptService svc, string item, DateTime dt, decimal qty, decimal unitCost, string wh = "MAIN", string loc = "BIN1")
    {
        var save = await svc.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = dt,
            Lines =
            [
                new IvMiscReceiptLineRequest
                {
                    ICode = item, ToWarehouse = wh, ToLocation = loc,
                    Quantity = qty, Uom = "EA", UnitPrice = unitCost, PriceConfirmed = true,
                    IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ICI_TEST"
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var posted = await svc.PostAsync([save.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        return save.BatchNo;
    }

    private async Task<int> PostMiAsync(IvMiscIssueService svc, string item, DateTime dt, decimal qty)
    {
        int balId;
        await using (var db = await _factory.CreateDbContextAsync())
            balId = await db.IvBalLocs.Where(b => b.ICode == item && b.WhCode == "MAIN" && b.IStatus == "ACTIVE").Select(b => b.Id).SingleAsync();
        var save = await svc.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = dt,
            Lines =
            [
                new IvMiscIssueLineRequest
                {
                    FromBalLocId = balId, ICode = item, FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = qty, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ICI_TEST"
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var posted = await svc.PostAsync([save.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        return save.BatchNo;
    }

    private sealed class WriteDetectorInterceptor : DbCommandInterceptor
    {
        public bool TrackWrites { get; set; }
        public List<string> Writes { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Inspect(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Inspect(string sql)
        {
            if (!TrackWrites) return;
            var s = sql.TrimStart();
            if (s.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
            {
                Writes.Add(s);
            }
        }
    }
}
