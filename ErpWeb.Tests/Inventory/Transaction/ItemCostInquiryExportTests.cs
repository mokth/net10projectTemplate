using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Inventory;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Inventory.Transaction;

[Trait(TestCategories.Name, TestCategories.Inventory)]
public sealed class ItemCostInquiryExportTests : IAsyncLifetime
{
    private static readonly DateTime TodayOct = new(2026, 10, 15);
    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public ItemCostInquiryExportTests()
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
            ICode = "EXP-01",
            IDesc = "Export Item",
            IClassCode = "RAW",
            StdUom = "EA",
            StockControl = true,
            IsActive = true
        });
        await db.SaveChangesAsync();
        await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
        await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task Export_requires_export_and_view_cost_and_rejects_future_dates()
    {
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var created = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = new DateTime(2026, 9, 5, 9, 0, 0),
            Lines =
            [
                new IvMiscReceiptLineRequest
                {
                    ICode = "EXP-01", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = 10m, Uom = "EA", UnitPrice = 12m, PriceConfirmed = true,
                    IClassCode = "RAW", IStatus = "ACTIVE", Reason = "EXP_TEST"
                }
            ]
        });
        Assert.True(created.Succeeded, created.ErrorMessage);
        Assert.True((await mr.PostAsync([created.BatchNo])).Succeeded);

        // Missing EXPORT
        var noExport = CreateService(canAccess: true, canViewCost: true, canExport: false);
        var denied1 = await noExport.ExportAsync(new ItemCostExportRequest("EXP-01", new DateTime(2026, 9, 1), new DateTime(2026, 9, 30)));
        Assert.False(denied1.Succeeded);
        Assert.Equal(ItemCostInquiryStatuses.AccessDenied, denied1.StatusCode);

        // Missing VIEW_COST (even with EXPORT)
        var noCost = CreateService(canAccess: true, canViewCost: false, canExport: true);
        var denied2 = await noCost.ExportAsync(new ItemCostExportRequest("EXP-01", new DateTime(2026, 9, 1), new DateTime(2026, 9, 30)));
        Assert.False(denied2.Succeeded);
        Assert.Equal(ItemCostInquiryStatuses.AccessDenied, denied2.StatusCode);

        // Crafted future date rejected
        var allowed = CreateService(canAccess: true, canViewCost: true, canExport: true);
        var future = await allowed.ExportAsync(new ItemCostExportRequest("EXP-01", new DateTime(2026, 9, 1), TodayOct.AddDays(1)));
        Assert.False(future.Succeeded);
        Assert.Equal(ItemCostInquiryStatuses.ValidationFailed, future.StatusCode);
    }

    [Fact]
    public async Task Export_workbook_includes_context_rows_second_precision_timestamps_and_neutralizes_formulas()
    {
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, TodayOct, enableBackdatedReplay: true);
        var created = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = new DateTime(2026, 9, 5, 9, 12, 34),
            Lines =
            [
                new IvMiscReceiptLineRequest
                {
                    ICode = "EXP-01", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = 10m, Uom = "EA", UnitPrice = 12.345678m, PriceConfirmed = true,
                    IClassCode = "RAW", IStatus = "ACTIVE", Reason = "EXP_TEST"
                }
            ]
        });
        Assert.True(created.Succeeded, created.ErrorMessage);
        Assert.True((await mr.PostAsync([created.BatchNo])).Succeeded);

        // Set exact UTC posting timestamp to assert MYT (+08:00) formatting to the second.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var posting = await db.StockPostings.SingleAsync();
            posting.PostedAtUtc = new DateTime(2026, 9, 16, 2, 15, 45, DateTimeKind.Utc);
            await db.SaveChangesAsync();
        }

        var svc = CreateService(canAccess: true, canViewCost: true, canExport: true);
        var export = await svc.ExportAsync(new ItemCostExportRequest("EXP-01", new DateTime(2026, 9, 1), new DateTime(2026, 9, 30)));
        Assert.True(export.Succeeded, export.Message);

        // Also test formula-like document number sanitization and non-midnight second precision.
        var tamperedRow = export.Data!.Rows[0] with
        {
            EffectiveAt = new DateTime(2026, 9, 5, 9, 12, 34),
            DocumentNo = "=SUM(A1:A2)"
        };
        var dataWithFormula = export.Data with { Rows = [tamperedRow] };
        var bytes = IvItemCostInquiryExportEndpoints.BuildWorkbook(dataWithFormula);

        using var ms = new MemoryStream(bytes);
        using var doc = SpreadsheetDocument.Open(ms, isEditable: false);
        var rows = doc.WorkbookPart!.WorksheetParts.Single().Worksheet.GetFirstChild<SheetData>()!.Elements<Row>().ToList();

        var allText = rows.SelectMany(r => r.Elements<Cell>())
            .Select(c => c.InlineString?.Text?.Text ?? c.CellValue?.Text ?? string.Empty)
            .ToList();

        Assert.Contains("Item Cost Inquiry", allText);
        Assert.Contains("05/09/2026 09:12:34", allText);
        Assert.Contains("16/09/2026 10:15:45", allText);
        Assert.Contains("MYT", allText);
        Assert.Contains("'=SUM(A1:A2)", allText);
        Assert.DoesNotContain("=SUM(A1:A2)", allText);
        Assert.Equal("'+1+1", IvItemCostInquiryExportEndpoints.SanitizeExcelText("+1+1"));
        Assert.Equal("'-2", IvItemCostInquiryExportEndpoints.SanitizeExcelText("-2"));
        Assert.Equal("'@CMD", IvItemCostInquiryExportEndpoints.SanitizeExcelText("@CMD"));
    }

    private ItemCostInquiryService CreateService(bool canAccess, bool canViewCost, bool canExport)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.RefreshPermissionsAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        access.Setup(x => x.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.Access, It.IsAny<CancellationToken>())).ReturnsAsync(canAccess);
        access.Setup(x => x.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.ViewCost, It.IsAny<CancellationToken>())).ReturnsAsync(canViewCost);
        access.Setup(x => x.CanAsync(MenuCodes.InventoryItemCostInquiry, PermissionCodes.Export, It.IsAny<CancellationToken>())).ReturnsAsync(canExport);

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
}
