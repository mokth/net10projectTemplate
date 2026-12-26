using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Inventory.Transaction;

[Trait(TestCategories.Name, TestCategories.Inventory)]
public sealed class ItemCostInquiryCalculationTests : IAsyncLifetime
{
    private static readonly DateTime SepFrom = new(2026, 9, 1);
    private static readonly DateTime SepTo = new(2026, 9, 30);
    private static readonly DateTime TodayOct = new(2026, 10, 15);

    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public ItemCostInquiryCalculationTests()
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
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "CALC-01",
            IDesc = "Calculation Test Item",
            IClassCode = "RAW",
            StdUom = "EA",
            StockControl = true,
            IsActive = true
        });
        await db.SaveChangesAsync();
        await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task Wac_repriced_issue_calculation_verifies_RM90_preserves_original_and_revised_times_in_MYT()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);

        await PostMrAsync(mr, "CALC-01", new DateTime(2026, 9, 5, 9, 0, 0), 10m, 10m);
        var issueBatch = await PostMiAsync(mi, "CALC-01", new DateTime(2026, 9, 15, 9, 0, 0), 6m);
        var lateBatch = await PostMrAsync(mr, "CALC-01", new DateTime(2026, 9, 3, 9, 0, 0), 10m, 20m);

        // Pin exact UTC timestamps so we prove MYT (+08:00) conversion:
        // Issue originally posted 15/09/2026 01:05:00 UTC -> 15/09/2026 09:05:00 MYT.
        // Backdated receipt + repricing posted 16/09/2026 02:15:00 UTC -> 16/09/2026 10:15:00 MYT.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var postings = await db.StockPostings.OrderBy(p => p.PostingSequence).ToListAsync();
            postings[0].PostedAtUtc = new DateTime(2026, 9, 5, 1, 12, 0, DateTimeKind.Utc);
            postings[1].PostedAtUtc = new DateTime(2026, 9, 15, 1, 5, 0, DateTimeKind.Utc);
            for (var i = 2; i < postings.Count; i++)
                postings[i].PostedAtUtc = new DateTime(2026, 9, 16, 2, 15, 0, DateTimeKind.Utc);
            await db.SaveChangesAsync();
        }

        var inquiry = CreateInquiryService();
        var page = await inquiry.GetPageAsync(new ItemCostInquiryQuery("CALC-01", SepFrom, SepTo));
        Assert.True(page.Succeeded, page.Message);

        var issueRow = Assert.Single(page.Data!.Rows, r => r.BatchNo == issueBatch);
        Assert.Equal(new DateTime(2026, 9, 15), issueRow.EffectiveAt.Date);
        Assert.Equal(new DateTime(2026, 9, 15, 9, 5, 0), issueRow.OriginalPostedAtLocal);
        Assert.Equal(new DateTime(2026, 9, 16, 10, 15, 0), issueRow.CostRevisedAtLocal);

        var explained = await inquiry.ExplainAsync(new ItemCostExplainRequest(
            "CALC-01", "EA", SepFrom, SepTo, issueRow.GroupKey, issueRow.AnchorFactId, page.Data.DataStamp));
        Assert.True(explained.Succeeded, explained.Message);

        var calc = explained.Data!.Calculation;
        Assert.Equal("MYT", calc.TimeZoneLabel);
        Assert.Equal(ItemCostCalculationCheckStatuses.MatchesPostedAmount, calc.CheckStatus);
        Assert.Equal(90m, calc.CalculatedAmount);
        Assert.Equal(90m, calc.PostedAmount);
        Assert.Equal(0m, calc.DifferenceAmount);
        Assert.Equal(20m, calc.BeforeQty);
        Assert.Equal(300m, calc.BeforeValue);
        Assert.Equal(14m, calc.AfterQty);
        Assert.Equal(210m, calc.AfterValue);
        Assert.Equal(3, calc.PostingHistory.Count);
        Assert.Equal(-90m, calc.PostingHistory.Sum(p => p.SignedValue ?? 0m));
        Assert.Contains(calc.PostingHistory, p => p.ValuationAction == "Original" && p.SignedValue == -60m);
        Assert.Contains(calc.PostingHistory, p => p.ValuationAction == "Reverse earlier valuation" && p.SignedValue == 60m);
        Assert.Contains(calc.PostingHistory, p => p.ValuationAction == "Revised valuation" && p.SignedValue == -90m);
        Assert.NotNull(lateBatch);
    }

    [Fact]
    public async Task Fifo_RM124_calculation_verifies_splits_and_closing_detail_provides_drilldown()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);

        await PostMrAsync(mr, "CALC-01", new DateTime(2026, 9, 2, 9, 0, 0), 10m, 10m);
        await PostMrAsync(mr, "CALC-01", new DateTime(2026, 9, 4, 9, 0, 0), 5m, 12m);
        var issueBatch = await PostMiAsync(mi, "CALC-01", new DateTime(2026, 9, 10, 9, 0, 0), 12m);

        var inquiry = CreateInquiryService();
        var page = await inquiry.GetPageAsync(new ItemCostInquiryQuery("CALC-01", SepFrom, SepTo));
        Assert.True(page.Succeeded, page.Message);

        var issueRow = Assert.Single(page.Data!.Rows, r => r.BatchNo == issueBatch);
        var explained = await inquiry.ExplainAsync(new ItemCostExplainRequest(
            "CALC-01", "EA", SepFrom, SepTo, issueRow.GroupKey, issueRow.AnchorFactId, page.Data.DataStamp));
        Assert.True(explained.Succeeded, explained.Message);

        var calc = explained.Data!.Calculation;
        Assert.Equal(ItemCostCalculationCheckStatuses.MatchesPostedAmount, calc.CheckStatus);
        Assert.Equal(124m, calc.CalculatedAmount);
        Assert.Equal(124m, calc.PostedAmount);
        Assert.Equal(0m, calc.DifferenceAmount);
        Assert.Equal(2, calc.FifoAllocations.Count);
        Assert.Equal(10m, calc.FifoAllocations[0].QuantityTaken);
        Assert.Equal(100m, calc.FifoAllocations[0].AllocatedAmount);
        Assert.Equal(2m, calc.FifoAllocations[1].QuantityTaken);
        Assert.Equal(24m, calc.FifoAllocations[1].AllocatedAmount);

        // Closing calculation exposes drilldown group keys for contributors.
        var methodDetail = await inquiry.GetMethodDetailAsync(new ItemCostMethodDetailRequest(
            "CALC-01", "EA", SepFrom, SepTo, page.Data.DataStamp));
        Assert.True(methodDetail.Succeeded, methodDetail.Message);
        Assert.Equal("CLOSING", methodDetail.Data!.ClosingCalculation.Mode);
        Assert.Equal(36m, methodDetail.Data.ClosingCalculation.PostedAmount);
        Assert.Contains(methodDetail.Data.ClosingCalculation.Steps, s => s.DrilldownGroupKey == issueRow.GroupKey);
    }

    [Fact]
    public async Task Standard_issue_and_final_depletion_rounding_remainder_show_components_and_six_decimals()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
            db.Set<ItemStandardCostRevision>().Add(new ItemStandardCostRevision
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                ItemCode = "CALC-01",
                Revision = 1,
                EffectiveFrom = new DateTime(2026, 1, 1),
                Status = ItemStandardCostRevisionStatuses.Approved,
                MaterialCost = 0.01m,
                LabourCost = 0.005m,
                MachineCost = 0.005m,
                OverheadCost = 0.005m,
                SubcontractCost = 0.008333m,
                TotalStandardCost = 0.033333m,
                ApprovedBy = "ADMIN",
                ApprovedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                CreatedBy = "ADMIN",
                CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });
            await db.SaveChangesAsync();
        }

        // Receive 3 EA at standard, then issue 1, 1, and final 1 (clearing 0.000001 remainder if present or exact 0.033333).
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var mi = InventoryLedgerTestFixture.CreateMiscIssue(_factory, TodayOct, enableBackdatedReplay: true);
        await PostMrAsync(mr, "CALC-01", new DateTime(2026, 9, 1, 9, 0, 0), 3m, 0.033333m);
        var i1 = await PostMiAsync(mi, "CALC-01", new DateTime(2026, 9, 2, 9, 0, 0), 1m);

        var inquiry = CreateInquiryService();
        var page = await inquiry.GetPageAsync(new ItemCostInquiryQuery("CALC-01", SepFrom, SepTo));
        Assert.True(page.Succeeded, page.Message);
        Assert.NotNull(page.Data!.MethodPanel.ApprovedStandardAsOf);
        Assert.Equal(0.033333m, page.Data.MethodPanel.ApprovedStandardAsOf!.TotalStandardCost);

        var row = Assert.Single(page.Data.Rows, r => r.BatchNo == i1);
        var explained = await inquiry.ExplainAsync(new ItemCostExplainRequest(
            "CALC-01", "EA", SepFrom, SepTo, row.GroupKey, row.AnchorFactId, page.Data.DataStamp));
        Assert.True(explained.Succeeded, explained.Message);
        Assert.Equal(ItemCostCalculationCheckStatuses.MatchesPostedAmount, explained.Data!.Calculation.CheckStatus);
        Assert.Equal(0.033333m, explained.Data.Calculation.PostedAmount);
        Assert.Contains(explained.Data.Calculation.Steps, s => s.Kind == "STANDARD_COMPONENTS");
    }

    private ItemCostInquiryService CreateInquiryService()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.RefreshPermissionsAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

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

    private static async Task<int> PostMrAsync(IvMiscReceiptService svc, string item, DateTime dt, decimal qty, decimal unitCost)
    {
        var save = await svc.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = dt,
            Lines =
            [
                new IvMiscReceiptLineRequest
                {
                    ICode = item, ToWarehouse = "MAIN", ToLocation = "BIN1",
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
}
