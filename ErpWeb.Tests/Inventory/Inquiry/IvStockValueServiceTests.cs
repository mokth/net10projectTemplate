using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.StockLedger;
using ErpWeb.Inventory;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Repositories.Inventory;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Moq;

namespace ErpWeb.Tests.Inventory.Inquiry;
/// <summary>
/// Checks the operational estimate separately from the authoritative value screen, including that
/// the value screen uses its own access and price permissions and refuses unverified values.
/// </summary>
[Trait(TestCategories.Name, TestCategories.Inventory)]
[Trait(TestCategories.Name, TestCategories.InventoryStockValue)]
public class IvStockValueServiceTests : IAsyncLifetime
{
    private const string Menu = MenuCodes.InventoryStockValue;
    private const string EstimateMenu = MenuCodes.InventoryStockSummary;

    private IvHistoryTestDb _db = null!;

    public async Task InitializeAsync() => _db = new IvHistoryTestDb();

    public async Task DisposeAsync() => await _db.DisposeAsync();

    private static IvStockSummaryQuery Query(string groupBy = IvStockSummaryGroupBys.Item) =>
        new() { GroupBy = groupBy, Take = 100 };

    // ── The estimate ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Value_UsesTheShippedFormula_WithThePilesOwnPriceWinning()
    {
        // A100's item purchase price is 5 in the fixture; one pile overrides it at 9.
        await _db.SeedPileAsync("A100", 10m, loc: "BIN1", unitPrice: 9m);
        await _db.SeedPileAsync("A100", 2m, loc: "BIN2");

        var service = _db.CreateSummaryService();
        var row = Assert.Single((await service.SearchAsync(EstimateMenu, Query())).Data!.Rows);

        // 10 x 9 + 2 x 5 = 100
        Assert.Equal(100m, row.EstValue);

        var summary = await service.GetSummaryAsync(EstimateMenu, Query());
        Assert.Equal(100m, summary.Data!.TotalValue);
    }

    [Fact]
    public async Task Value_IsRoundedToTheQuantityScale()
    {
        await _db.SeedPileAsync("A100", 1.23456789m, unitPrice: 0.3333333m);

        var row = Assert.Single((await _db.CreateSummaryService().SearchAsync(EstimateMenu, Query())).Data!.Rows);

        Assert.Equal(IvQty.Round(1.23456789m * 0.3333333m), row.EstValue);
    }

    [Fact]
    public async Task Value_IsGroupedByItem_Warehouse_OrClass()
    {
        await _db.SetItemClassAsync("A100", "RAW", "Raw materials");
        await _db.SeedPileAsync("A100", 10m, wh: "MAIN", unitPrice: 2m);
        await _db.SeedPileAsync("A100", 5m, wh: "WH2", unitPrice: 2m);

        var service = _db.CreateSummaryService();

        var byItem = await service.SearchAsync(EstimateMenu, Query());
        var itemRow = Assert.Single(byItem.Data!.Rows);
        Assert.Equal(30m, itemRow.EstValue);
        Assert.Equal("EA", itemRow.UomDisplay);

        var byWarehouse = await service.SearchAsync(EstimateMenu, Query(IvStockSummaryGroupBys.Warehouse));
        Assert.Equal(2, byWarehouse.Data!.TotalCount);
        Assert.Equal(20m, byWarehouse.Data.Rows.Single(x => x.WhCode == "MAIN").EstValue);

        var byClass = await service.SearchAsync(EstimateMenu, Query(IvStockSummaryGroupBys.Class));
        Assert.Equal("Raw materials", Assert.Single(byClass.Data!.Rows).IClassDesc);
    }

    [Fact]
    public async Task WarehouseAndClassGroups_ClaimNoSingleUom_SoTheQuantityCaptionIsMixedUnit()
    {
        await _db.SetItemClassAsync("A100", "RAW", "Raw materials");
        await _db.SeedPileAsync("A100", 10m, wh: "MAIN");
        await _db.SeedPileAsync("A101", 4m, wh: "MAIN");

        var row = Assert.Single(
            (await _db.CreateSummaryService().SearchAsync(EstimateMenu, Query(IvStockSummaryGroupBys.Warehouse))).Data!.Rows);

        Assert.Null(row.StdUom);
        Assert.Null(row.UomDisplay);
        Assert.Equal(2, row.ItemCount);
    }

    // ── The grants are the value screen's own (D11 Option B) ────────────────────────────────────────

    [Fact]
    public async Task Value_IsMaskedWhenViewPriceIsDeniedOnTheValueMenu()
    {
        await _db.SeedPileAsync("A100", 10m);

        var service = CreateAuthoritativeService(IvHistoryTestDb.Deny(PermissionCodes.ViewPrice));

        Assert.Null(Assert.Single((await service.SearchAsync(Menu, Query())).Data!.Rows).EstValue);
        Assert.Null((await service.GetSummaryAsync(Menu, Query())).Data!.TotalValue);
        Assert.Null(Assert.Single((await service.ExportRowsAsync(Menu, Query())).Data!.Rows).EstValue);
    }

    [Fact]
    public async Task ViewPriceOnTheSummaryMenu_DoesNotLeakIntoTheValueScreen()
    {
        // The whole point of D11 Option B: the two screens hold SEPARATE price grants.
        await _db.SeedPileAsync("A100", 10m);

        var onlySummary = GrantViewPriceFor([MenuCodes.InventoryStockSummary]);
        var service = CreateAuthoritativeService(onlySummary);

        Assert.Null(Assert.Single((await service.SearchAsync(Menu, Query())).Data!.Rows).EstValue);
        Assert.NotNull(Assert.Single((await service.SearchAsync(MenuCodes.InventoryStockSummary, Query())).Data!.Rows).EstValue);
    }

    [Fact]
    public async Task ViewPriceOnTheValueMenu_IsHonoured()
    {
        await _db.SeedPileAsync("A100", 10m);

        var service = CreateAuthoritativeService(GrantViewPriceFor([Menu]));

        Assert.Equal(50m, Assert.Single((await service.SearchAsync(Menu, Query())).Data!.Rows).EstValue);
    }

    [Fact]
    public async Task Search_ChecksTheValueMenuItself()
    {
        var (access, checks) = IvHistoryTestDb.RecordingAccess();

        await CreateAuthoritativeService(access).SearchAsync(Menu, Query());

        Assert.Contains((Menu, PermissionCodes.Access), checks);
        Assert.Contains((Menu, PermissionCodes.ViewPrice), checks);
        Assert.DoesNotContain(checks, c => c.Menu == MenuCodes.InventoryStockSummary);
    }

    [Fact]
    public async Task Search_DeniedAccess_IsRejected()
    {
        var result = await CreateAuthoritativeService(IvHistoryTestDb.Deny(PermissionCodes.Access))
            .SearchAsync(Menu, Query());

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.AccessDenied, result.ErrorCode);
    }

    [Fact]
    public async Task Search_OnAMenuThisServiceDoesNotServe_IsRejected()
    {
        var result = await _db.CreateSummaryService().SearchAsync(MenuCodes.InventoryStockAlerts, Query());

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, result.ErrorCode);
    }

    [Fact]
    public async Task SummaryGridAndExport_AgreeAtTwoPageSizes()
    {
        await _db.SeedPileAsync("A100", 10m, wh: "MAIN");
        await _db.SeedPileAsync("A101", 5m, wh: "WH2");

        var service = _db.CreateSummaryService();
        var summary = await service.GetSummaryAsync(EstimateMenu, Query());

        foreach (var pageSize in new[] { 1, 50 })
        {
            var query = Query();
            query.Take = pageSize;

            Assert.Equal(summary.Data!.GroupCount, (await service.SearchAsync(EstimateMenu, query)).Data!.TotalCount);
            Assert.Equal(summary.Data.GroupCount, (await service.ExportRowsAsync(EstimateMenu, query)).Data!.TotalCount);
        }
    }

    [Fact]
    public async Task Search_OnAnotherCompany_SeesNothing()
    {
        await _db.SeedPileAsync("A100", 10m);

        var result = await _db.CreateSummaryService(company: "OTHER").SearchAsync(EstimateMenu, Query());

        Assert.True(result.Succeeded);
        Assert.Empty(result.Data!.Rows);
    }

    [Fact]
    public async Task Authoritative_value_refuses_missing_ledger_report_instead_of_showing_an_estimate()
    {
        await _db.SeedPileAsync("A100", 10m, unitPrice: 9m);
        var service = _db.CreateSummaryService();
        Assert.False((await service.SearchAsync(Menu, Query())).Succeeded);
        Assert.False((await service.GetSummaryAsync(Menu, Query())).Succeeded);
        Assert.False((await service.ExportRowsAsync(Menu, Query())).Succeeded);
    }

    [Fact]
    public async Task Authoritative_value_does_not_present_unresolved_legacy_stock_as_a_final_zero()
    {
        await _db.SeedPileAsync("A100", 10m, unitPrice: 9m);
        var service = new IvStockSummaryService(new IvStockInquiryRepository(_db.Factory),
            InventoryTenantTestHelper.CreateTenantContext(), IvHistoryTestDb.Access().Object,
            new StockValuationReportService(_db.Factory, new InventoryAsOfStockService()));
        var row = Assert.Single((await service.SearchAsync(Menu, Query())).Data!.Rows);
        Assert.Equal("UNRESOLVED", row.ValuationStatus);
        Assert.Null(row.InventoryValue);
        Assert.Null(row.EstValue);
        Assert.Null(row.UnitCost);
        var summary = (await service.GetSummaryAsync(Menu, Query())).Data!;
        Assert.Null(summary.TotalValue);
        Assert.Equal(1, summary.UnresolvedCount);
        Assert.Null(Assert.Single((await service.ExportRowsAsync(Menu, Query())).Data!.Rows).InventoryValue);
    }

    [Fact]
    public async Task Authoritative_value_does_not_present_a_partial_mixed_total_as_final()
    {
        var report = new Mock<IStockValuationReportService>();
        report.Setup(x => x.SummariseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IvStockSummaryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockValuationReportSummary { TotalValue = 100m, UnresolvedCount = 1 });
        var service = new IvStockSummaryService(new IvStockInquiryRepository(_db.Factory),
            InventoryTenantTestHelper.CreateTenantContext(), IvHistoryTestDb.Access().Object, report.Object);
        var summary = (await service.GetSummaryAsync(Menu, Query())).Data!;
        Assert.Null(summary.TotalValue);
        Assert.Equal(1, summary.UnresolvedCount);
    }

    [Fact]
    public async Task Authoritative_value_export_returns_all_501_matching_rows_without_using_grid_paging()
    {
        await using (var db = await _db.Factory.CreateDbContextAsync())
        {
            for (var index = 0; index < 501; index++)
            {
                var code = $"EXP-{index:D4}";
                db.IvStockMasters.Add(new IvStockMaster
                {
                    CompanyCode = IvHistoryTestDb.Company, ICode = code, IDesc = code,
                    StdUom = "EA", IsActive = true, StockControl = true
                });
                db.IvBalLocs.Add(new IvBalLoc
                {
                    CompanyCode = IvHistoryTestDb.Company, BranchCode = IvHistoryTestDb.Branch,
                    ICode = code, WhCode = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE",
                    StdUom = "EA", StdQty = 1m
                });
            }
            await db.SaveChangesAsync();
        }
        var service = new IvStockSummaryService(new IvStockInquiryRepository(_db.Factory),
            InventoryTenantTestHelper.CreateTenantContext(), IvHistoryTestDb.Access().Object,
            new StockValuationReportService(_db.Factory, new InventoryAsOfStockService()));
        var query = new IvStockSummaryQuery { Take = 50_000, Skip = 0 };
        var grid = await service.SearchAsync(Menu, query);
        Assert.True(grid.Succeeded, grid.Message);
        Assert.Equal(501, grid.Data!.TotalCount);
        Assert.Equal(500, grid.Data.Rows.Count);
        var export = await service.ExportRowsAsync(Menu, query);
        Assert.True(export.Succeeded, export.Message);
        Assert.Equal(501, export.Data!.TotalCount);
        Assert.Equal(501, export.Data.Rows.Count);
        Assert.Equal("EXP-0000", export.Data.Rows[0].ICode);
        Assert.Equal("EXP-0500", export.Data.Rows[^1].ICode);
        var workbookBytes = IvStockValueExportEndpoints.BuildWorkbook(export.Data.Rows, IvStockSummaryGroupBys.Item, true, false);
        using (var workbookStream = new MemoryStream(workbookBytes))
        using (var workbook = SpreadsheetDocument.Open(workbookStream, false))
            Assert.Equal(502, workbook.WorkbookPart!.WorksheetParts.Single().Worksheet.Descendants<Row>().Count());
        query.Skip = 100;
        var exportAfterPaging = await service.ExportRowsAsync(Menu, query);
        Assert.True(exportAfterPaging.Succeeded, exportAfterPaging.Message);
        Assert.Equal(501, exportAfterPaging.Data!.Rows.Count);
        Assert.Equal("EXP-0000", exportAfterPaging.Data.Rows[0].ICode);
    }

    [Fact]
    public void Authoritative_value_export_identifies_item_warehouses_and_preserves_value_masking()
    {
        IvStockSummaryRow[] rows =
        [
            new() { ICode = "A100", IDesc = "Item A", WhCode = "MAIN", StdUom = "EA", TotalQty = 1m, InventoryValue = 10m, ValuationStatus = "RESOLVED" },
            new() { ICode = "A100", IDesc = "Item A", WhCode = "WH2", StdUom = "EA", TotalQty = 2m, InventoryValue = null, ValuationStatus = "UNRESOLVED" }
        ];
        static string[][] ReadRows(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            using var document = SpreadsheetDocument.Open(stream, false);
            return document.WorkbookPart!.WorksheetParts.Single().Worksheet.Descendants<Row>()
                .Select(row => row.Elements<Cell>().Select(cell => cell.InlineString?.InnerText ?? cell.CellValue?.InnerText ?? string.Empty).ToArray())
                .ToArray();
        }

        var workbook = ReadRows(IvStockValueExportEndpoints.BuildWorkbook(rows, IvStockSummaryGroupBys.ItemWarehouse, true, false));
        var warehouseColumn = Array.IndexOf(workbook[0], "Warehouse");
        var valueColumn = Array.IndexOf(workbook[0], "Inventory value");
        Assert.True(warehouseColumn >= 0);
        Assert.True(valueColumn >= 0);
        Assert.Equal("MAIN", workbook[1][warehouseColumn]);
        Assert.Equal("WH2", workbook[2][warehouseColumn]);
        Assert.Equal("10", workbook[1][valueColumn]);
        Assert.Equal(string.Empty, workbook[2][valueColumn]);
        var masked = ReadRows(IvStockValueExportEndpoints.BuildWorkbook(rows, IvStockSummaryGroupBys.ItemWarehouse, false, false));
        Assert.DoesNotContain("Inventory value", masked[0]);
    }

    private IvStockSummaryService CreateAuthoritativeService(Mock<IAccessRightService>? access = null)
    {
        var report = new Mock<IStockValuationReportService>();
        var page = new StockValuationReportPage
        {
            Rows = [new StockValuationReportRow { ICode = "A100", StdUom = "EA", TotalQty = 10m, InventoryValue = 50m, UnitCost = 5m, ValuationStatus = "RESOLVED" }],
            TotalCount = 1
        };
        report.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IvStockSummaryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(page);
        report.Setup(x => x.ExportAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IvStockSummaryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(page);
        report.Setup(x => x.SummariseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IvStockSummaryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockValuationReportSummary { GroupCount = 1, ItemCount = 1, PileCount = 1, TotalQty = 10m, TotalValue = 50m });
        return new IvStockSummaryService(new IvStockInquiryRepository(_db.Factory),
            InventoryTenantTestHelper.CreateTenantContext(), (access ?? IvHistoryTestDb.Access()).Object, report.Object);
    }

    /// <summary>
    /// Allows everything, EXCEPT that <c>VIEW_PRICE</c> is granted only on the listed menus — the shape
    /// that proves one screen's price grant cannot be spent on another.
    /// </summary>
    private static Mock<IAccessRightService> GrantViewPriceFor(IReadOnlyList<string> menus)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string menu, string permission, CancellationToken _) =>
                !string.Equals(permission, PermissionCodes.ViewPrice, StringComparison.OrdinalIgnoreCase)
                || menus.Contains(menu, StringComparer.OrdinalIgnoreCase));
        return access;
    }
}
