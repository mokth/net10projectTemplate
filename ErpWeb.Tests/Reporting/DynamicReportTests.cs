using System.Data;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using ErpWeb.Core.Admin;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Lookups;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Reporting;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Report.Reporting;
using ErpWeb.Reporting;
using ErpWeb.UI.Components.Reporting;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Reporting;

public sealed class DynamicReportTests : IDisposable
{
    private readonly SqliteConnection _sqlite;
    private readonly TestDbContextFactory _dbFactory;
    private readonly string _tempRoot;

    public DynamicReportTests()
    {
        _sqlite = new SqliteConnection("Data Source=:memory:");
        _sqlite.Open();
        _dbFactory = new TestDbContextFactory(_sqlite);
        using var db = _dbFactory.CreateDbContext();
        db.Database.EnsureCreated();
        SeedCatalogue(db);

        _tempRoot = Path.Combine(Path.GetTempPath(), "erp-dyn-rpt-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        _sqlite.Dispose();
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("inventory", "Inventory", MenuCodes.DynamicReportsInventory)]
    [InlineData("sales", "Sales", MenuCodes.DynamicReportsSales)]
    [InlineData("procurement", "Procurement", MenuCodes.DynamicReportsProcurement)]
    [InlineData("production", "Production", MenuCodes.DynamicReportsProduction)]
    [InlineData("qa", "QA", MenuCodes.DynamicReportsQa)]
    [InlineData("subcon", "SubCon", MenuCodes.DynamicReportsSubcon)]
    [InlineData("admin", "Admin", MenuCodes.DynamicReportsAdmin)]
    public void ModuleMapping_ResolvesAllSevenModulesAndReaderMenus(string route, string expectedModule, string expectedMenu)
    {
        Assert.True(DynamicReportModules.TryResolve(route, out var info));
        Assert.Equal(expectedModule, info.Module);
        Assert.Equal(route, info.RouteSegment);
        Assert.Equal(expectedMenu, info.ReaderMenuCode);
        Assert.True(DynamicReportModules.IsReaderMenu(expectedMenu));
    }

    [Fact]
    public void NavigationService_HidesDynamicMenusWhenDisabled_AndHidesSetupFromPlainAdmin()
    {
        var tree = new List<MenuNavItem>
        {
            new() { Code = MenuCodes.DynamicReportsInventory, Name = "Dynamic Reports", Route = "/reports/dynamic/inventory", SortOrder = 1 },
            new() { Code = MenuCodes.DynamicReportSetup, Name = "Dynamic Report Setup", Route = "/admin/dynamic-reports", SortOrder = 2 }
        };
        var menuSvc = new Mock<IMenuService>();
        menuSvc.Setup(m => m.GetActiveTreeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(tree);
        var rights = new Mock<IAccessRightService>();
        rights.Setup(r => r.CanAccessAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        // Disabled feature hides both reader and setup even for SYSTEM_ADMIN
        var disabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [DynamicReportFeatureGuard.ConfigKey] = "false" })
            .Build();
        var sysAdminUser = new StubCurrentUser(CreatePrincipal(1, "COMPA", "HQ", true, level: AccessRightService.SystemAdminRole));
        var navDisabled = new NavigationService(menuSvc.Object, rights.Object, dynamicReportFeatureGuard: new DynamicReportFeatureGuard(disabledConfig, sysAdminUser));
        Assert.Empty(navDisabled.GetSidebarAsync().GetAwaiter().GetResult());

        // Enabled feature: ADMIN sees reader menu ONLY (never DYN_RPT_SETUP)
        var enabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [DynamicReportFeatureGuard.ConfigKey] = "true" })
            .Build();
        var plainAdmin = new StubCurrentUser(CreatePrincipal(2, "COMPA", "HQ", true, level: AccessRightService.AdminRole));
        var navAdmin = new NavigationService(menuSvc.Object, rights.Object, dynamicReportFeatureGuard: new DynamicReportFeatureGuard(enabledConfig, plainAdmin));
        var adminItems = navAdmin.GetSidebarAsync().GetAwaiter().GetResult();
        Assert.Single(adminItems);
        Assert.Equal(MenuCodes.DynamicReportsInventory, adminItems[0].Code);

        // Enabled feature: SYSTEM_ADMIN sees both
        var navSysAdmin = new NavigationService(menuSvc.Object, rights.Object, dynamicReportFeatureGuard: new DynamicReportFeatureGuard(enabledConfig, sysAdminUser));
        Assert.Equal(2, navSysAdmin.GetSidebarAsync().GetAwaiter().GetResult().Count);
    }

    [Fact]
    public async Task Authorization_BlocksRevokedStateForcedPasswordChangeAndNonSystemAdminSetup()
    {
        var policy = ParseValidPolicy("""{"sourceGrants":[{"menuCode":"SA_INVOICE","actions":["VIEW_PRICE"],"requiresPriceClaim":true}]}""");

        // 1. Forced password change denied
        var mustChange = CreatePrincipal(10, "COMPA", "HQ", true, mustChangePassword: true, level: AccessRightService.SystemAdminRole);
        var auth1 = CreateAuthorization(mustChange, securityValid: true, grants: AllGrants());
        Assert.False((await auth1.AuthorizeSetupAsync(mustChange)).Succeeded);
        Assert.False((await auth1.AuthorizeReportAsync("sales", policy, false, mustChange)).Succeeded);

        // 2. Stale security state denied
        var validUser = CreatePrincipal(10, "COMPA", "HQ", true, level: AccessRightService.SystemAdminRole);
        var auth2 = CreateAuthorization(validUser, securityValid: false, grants: AllGrants());
        Assert.False((await auth2.AuthorizeSetupAsync(validUser)).Succeeded);

        // 3. Plain ADMIN cannot access setup (SYSTEM_ADMIN required)
        var plainAdmin = CreatePrincipal(11, "COMPA", "HQ", true, level: AccessRightService.AdminRole);
        var auth3 = CreateAuthorization(plainAdmin, securityValid: true, grants: AllGrants());
        Assert.False((await auth3.AuthorizeSetupAsync(plainAdmin)).Succeeded);

        // 4. Missing CanViewPrice claim denied for non-admin
        var noPriceUser = CreatePrincipal(12, "COMPA", "HQ", canViewPrice: false, level: "USER");
        var auth4 = CreateAuthorization(noPriceUser, securityValid: true, grants: AllGrants());
        Assert.False((await auth4.AuthorizeReportAsync("sales", policy, false, noPriceUser)).Succeeded);

        // 5. Missing VIEW_COST or VIEW_PROFIT denied
        var costPolicy = ParseValidPolicy("""{"sourceGrants":[{"menuCode":"PO_ORDER","actions":["VIEW_COST","VIEW_PROFIT"],"requiresPriceClaim":false}]}""");
        var userWithCostOnly = CreatePrincipal(13, "COMPA", "HQ", true, level: "USER");
        var grantsNoProfit = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{MenuCodes.DynamicReportsProcurement}:{PermissionCodes.Access}",
            $"{MenuCodes.PurchaseOrder}:{PermissionCodes.Access}",
            $"{MenuCodes.PurchaseOrder}:{PermissionCodes.ViewCost}"
        };
        var auth5 = CreateAuthorization(userWithCostOnly, securityValid: true, grants: grantsNoProfit);
        Assert.False((await auth5.AuthorizeReportAsync("procurement", costPolicy, false, userWithCostOnly)).Succeeded);

        // 6. Missing PRINT on reader menu allows grid preview (requirePrint=false) but denies PDF (requirePrint=true)
        var grantsAccessOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{MenuCodes.DynamicReportsSales}:{PermissionCodes.Access}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.Access}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.ViewPrice}"
        };
        var okUser = CreatePrincipal(14, "COMPA", "HQ", canViewPrice: true, level: "USER");
        var auth6 = CreateAuthorization(okUser, securityValid: true, grants: grantsAccessOnly);
        Assert.True((await auth6.AuthorizeReportAsync("sales", policy, requirePrint: false, okUser)).Succeeded);
        Assert.False((await auth6.AuthorizeReportAsync("sales", policy, requirePrint: true, okUser)).Succeeded);
    }

    [Fact]
    public async Task Service_DeniedRunAndLookupNeverInvokeSqlViewReaderOrLookupService()
    {
        var metadata = CreatePilotViewMetadata();
        var viewReader = new Mock<IDynamicReportViewReader>(MockBehavior.Strict);
        var lookupSvc = new Mock<IDynamicReportLookupService>(MockBehavior.Strict);

        var sysAdmin = CreatePrincipal(1, "COMPA", "HQ", true, level: AccessRightService.SystemAdminRole);
        var svc = CreateService(sysAdmin, securityValid: true, grants: AllGrants(), viewReader.Object, lookupSvc.Object);

        // Seed enabled report directly
        var stamp = DynamicReportService.ComputeApprovedSourceStamp(metadata, null, null);
        byte[] rv = BitConverter.GetBytes(1L);
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.AdDynamicReports.Add(new AdDynamicReport
            {
                CompanyCode = "COMPA",
                ReportId = "SALES_PILOT",
                ReportName = "Sales Pilot",
                Module = DynamicReportModules.Sales,
                SqlViewName = "vw_Dyn_Sales_Pilot",
                PolicyJson = """{"sourceGrants":[{"menuCode":"SA_INVOICE","actions":["VIEW_PRICE"],"requiresPriceClaim":true}]}""",
                IsEnabled = true,
                ApprovedSourceStamp = stamp,
                ModifiedByUid = 1,
                ModifiedUtc = DateTime.UtcNow,
                RowVersion = rv
            });
            await db.SaveChangesAsync();
        }

        // Denied user (no SA_INVOICE VIEW_PRICE)
        var deniedUser = CreatePrincipal(20, "COMPA", "HQ", canViewPrice: true, level: "USER");
        var deniedGrants = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{MenuCodes.DynamicReportsSales}:{PermissionCodes.Access}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.Access}"
        };
        var deniedSvc = CreateService(deniedUser, securityValid: true, grants: deniedGrants, viewReader.Object, lookupSvc.Object);

        var list = await deniedSvc.ListAsync("sales", deniedUser);
        Assert.True(list.Succeeded);
        Assert.Empty(list.Data!);

        var desc = await deniedSvc.DescribeAsync("sales", "SALES_PILOT", deniedUser);
        Assert.False(desc.Succeeded);
        Assert.Equal(DynamicReportErrorKind.Forbidden, desc.ErrorKind);

        var run = await deniedSvc.RunAsync("sales", new DynamicReportRunRequest
        {
            ReportId = "SALES_PILOT",
            RowVersion = Convert.ToBase64String(rv),
            Filters = []
        }, deniedUser);
        Assert.False(run.Succeeded);

        var lookup = await deniedSvc.SearchFilterValuesAsync(
            "sales", "SALES_PILOT", Convert.ToBase64String(rv), "CustCode", "C", null, deniedUser);
        Assert.False(lookup.Succeeded);

        // Foreign company sees NotFound and triggers zero SQL calls
        var foreignUser = CreatePrincipal(21, "COMPB", "HQ", canViewPrice: true, level: AccessRightService.SystemAdminRole);
        var foreignSvc = CreateService(foreignUser, securityValid: true, grants: AllGrants(), viewReader.Object, lookupSvc.Object);
        var foreignDesc = await foreignSvc.DescribeAsync("sales", "SALES_PILOT", foreignUser);
        Assert.False(foreignDesc.Succeeded);
        Assert.Equal(DynamicReportErrorKind.NotFound, foreignDesc.ErrorKind);

        viewReader.VerifyNoOtherCalls();
        lookupSvc.VerifyNoOtherCalls();
    }

    [Fact]
    public void QueryCompiler_ValidatesPredicatesLikeEscapeDecimalDatesNullAndAborts()
    {
        var metadata = CreatePilotViewMetadata();
        var policy = ParseValidPolicy("""
        {
          "sourceGrants": [{"menuCode":"SA_INVOICE","actions":[],"requiresPriceClaim":false}],
          "sort": [{"column":"DocNo","direction":"asc"}]
        }
        """);
        var actor = new ReportAuthorizedActor(1, "U01", "COMPA", "HQ");
        var descriptors = BuildPilotDescriptors(metadata);

        // 1. Literal LIKE escaping with explicit ESCAPE '\'
        var likeCompiled = DynamicReportQueryCompiler.CompileSelect(metadata, policy, actor, descriptors,
        [
            new DynamicReportFilterInput
            {
                Column = "DocNo",
                Operator = DynamicReportFilterOperator.Contains,
                Value = @"100%_[test]\x"
            }
        ], SqlViewReportDataLoader.MaxRows);

        Assert.True(likeCompiled.Succeeded);
        Assert.Contains("[CompanyCode] = @__CompanyCode AND [BranchCode] = @__BranchCode", likeCompiled.Data!.Sql);
        Assert.Contains("[DocNo] LIKE @p2 ESCAPE '\\'", likeCompiled.Data.Sql);
        Assert.Equal(@"%100\%\_\[test]\\x%", likeCompiled.Data.Parameters[2].Value);
        Assert.Contains("ORDER BY [DocNo] ASC", likeCompiled.Data.Sql);

        // 2. Same-day timestamp range uses >= start and < dayAfterEnd; last representable day omits upper bound
        var sameDay = DynamicReportQueryCompiler.CompileSelect(metadata, policy, actor, descriptors,
        [
            new DynamicReportFilterInput { Column = "CreatedAt", Operator = DynamicReportFilterOperator.Range, FromValue = "2026-12-21", ToValue = "2026-12-21" },
            new DynamicReportFilterInput { Column = "SmallDt", Operator = DynamicReportFilterOperator.Range, FromValue = "2026-01-01", ToValue = "2079-06-06" }
        ], SqlViewReportDataLoader.MaxRows);
        Assert.True(sameDay.Succeeded);
        Assert.Contains("[CreatedAt] >= @p2 AND [CreatedAt] < @p3", sameDay.Data!.Sql);
        Assert.Equal(new DateTime(2026, 12, 22), sameDay.Data.Parameters[3].Value);
        Assert.Contains("[SmallDt] >= @p4", sameDay.Data.Sql);
        Assert.DoesNotContain("[SmallDt] <", sameDay.Data.Sql);

        // 3. Exact decimal zero preserved & excessive scale rejected
        var decZero = DynamicReportQueryCompiler.CompileSelect(metadata, policy, actor, descriptors,
        [
            new DynamicReportFilterInput { Column = "Amount", Operator = DynamicReportFilterOperator.Range, FromValue = "0", ToValue = "125.50" }
        ], SqlViewReportDataLoader.MaxRows);
        Assert.True(decZero.Succeeded);
        Assert.Equal(0m, decZero.Data!.Parameters[2].Value);
        Assert.Equal((byte)18, decZero.Data.Parameters[2].Precision);
        Assert.Equal((byte)2, decZero.Data.Parameters[2].Scale);

        var badScale = DynamicReportQueryCompiler.CompileSelect(metadata, policy, actor, descriptors,
        [
            new DynamicReportFilterInput { Column = "Amount", Operator = DynamicReportFilterOperator.Range, FromValue = "1.234" }
        ], SqlViewReportDataLoader.MaxRows);
        Assert.False(badScale.Succeeded);

        // 4. Nullable IsBlank allowed only on nullable column
        var nullOk = DynamicReportQueryCompiler.CompileSelect(metadata, policy, actor, descriptors,
        [
            new DynamicReportFilterInput { Column = "Remarks", Operator = DynamicReportFilterOperator.IsBlank }
        ], SqlViewReportDataLoader.MaxRows);
        Assert.True(nullOk.Succeeded);
        Assert.Contains("[Remarks] IS NULL", nullOk.Data!.Sql);

        var nullBad = DynamicReportQueryCompiler.CompileSelect(metadata, policy, actor, descriptors,
        [
            new DynamicReportFilterInput { Column = "DocNo", Operator = DynamicReportFilterOperator.IsBlank }
        ], SqlViewReportDataLoader.MaxRows);
        Assert.False(nullBad.Succeeded);

        // 5. Rejects scope filter, unknown column, duplicate filter, unsupported type, and > 8 KiB width
        Assert.False(DynamicReportQueryCompiler.CompileSelect(metadata, policy, actor, descriptors,
            [new DynamicReportFilterInput { Column = "CompanyCode", Operator = DynamicReportFilterOperator.Equals, Value = "COMPB" }], 2000).Succeeded);

        Assert.False(DynamicReportQueryCompiler.CompileSelect(metadata, policy, actor, descriptors,
            [new DynamicReportFilterInput { Column = "UnknownCol", Operator = DynamicReportFilterOperator.Equals, Value = "X" }], 2000).Succeeded);

        Assert.False(DynamicReportQueryCompiler.CompileSelect(metadata, policy, actor, descriptors,
        [
            new DynamicReportFilterInput { Column = "DocNo", Operator = DynamicReportFilterOperator.Equals, Value = "A" },
            new DynamicReportFilterInput { Column = "DocNo", Operator = DynamicReportFilterOperator.Equals, Value = "B" }
        ], 2000).Succeeded);

        var lobMeta = new DynamicReportViewMetadata(1, "rpt_dynamic", "vw_Bad", DateTime.UtcNow,
        [
            DynamicReportQueryCompiler.ClassifyColumn("CompanyCode", 1, "nvarchar", 10, 0, 0, false, null),
            DynamicReportQueryCompiler.ClassifyColumn("BranchCode", 2, "nvarchar", 10, 0, 0, false, null),
            DynamicReportQueryCompiler.ClassifyColumn("Payload", 3, "nvarchar", -1, 0, 0, true, null)
        ]);
        Assert.NotEmpty(DynamicReportQueryCompiler.ValidateViewShape(lobMeta));

        var wideCols = new List<DynamicReportSqlColumn>
        {
            DynamicReportQueryCompiler.ClassifyColumn("CompanyCode", 1, "nvarchar", 10, 0, 0, false, null),
            DynamicReportQueryCompiler.ClassifyColumn("BranchCode", 2, "nvarchar", 10, 0, 0, false, null)
        };
        for (var i = 0; i < 10; i++)
        {
            wideCols.Add(DynamicReportQueryCompiler.ClassifyColumn($"Wide{i}", i + 3, "nvarchar", 1000, 0, 0, true, null));
        }
        Assert.Contains(DynamicReportQueryCompiler.ValidateViewShape(new DynamicReportViewMetadata(2, "rpt_dynamic", "vw_Wide", DateTime.UtcNow, wideCols)),
            e => e.Contains("8192", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LookupDispatch_OverrideWinsOverAlias_RejectsReservedAdLookup_AndPreservesManualCode()
    {
        var custMock = new Mock<ISaCustLookupService>();
        var suppMock = new Mock<IPoSupplierLookupService>();
        var invMock = new Mock<IIvInventoryLookupService>();
        var purMock = new Mock<IPoPurchasingItemLookupService>();
        var adMock = new Mock<IAdLookupService>();

        purMock.Setup(p => p.SearchPagedAsync(It.IsAny<LargeLookupSearchRequest>(), MenuCodes.PurchaseOrder, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(LargeLookupPage<PoPurchasingItemLookupRow>.Ok(
            [
                new PoPurchasingItemLookupRow { ICode = "IND-01", IDesc = "Indirect Oil", IsIndirect = true, UnitPrice = 999.99m }
            ], 1));

        var svc = new DynamicReportLookupService(custMock.Object, suppMock.Object, invMock.Object, purMock.Object, adMock.Object);

        // Alias resolves ICode -> STOCK_ITEM
        var iCodeCol = DynamicReportQueryCompiler.ClassifyColumn("ICode", 3, "nvarchar", 60, 0, 0, false, null);
        Assert.True(svc.TryResolveLookupKey(iCodeCol, null, out var aliasKey, out _));
        Assert.Equal(DynamicReportLookupKeys.StockItem, aliasKey);

        // Explicit PolicyJson override wins (ICode -> PURCHASING_ITEM)
        var overridePolicy = new DynamicReportColumnPolicy { LookupKey = DynamicReportLookupKeys.PurchasingItem };
        Assert.True(svc.TryResolveLookupKey(iCodeCol, overridePolicy, out var overrideKey, out _));
        Assert.Equal(DynamicReportLookupKeys.PurchasingItem, overrideKey);

        // Purchasing item projects code and description only (never exposes UnitPrice)
        var purResult = await svc.SearchLookupAsync(DynamicReportLookupKeys.PurchasingItem, "IND", MenuCodes.PurchaseOrder);
        Assert.True(purResult.Succeeded);
        var opt = Assert.Single(purResult.Options);
        Assert.Equal("IND-01", opt.Value);
        Assert.DoesNotContain("999", opt.Label);

        // Reserved non-maintainable AdLookup family rejected
        var reservedPolicy = new DynamicReportColumnPolicy { LookupKey = "AD_LOOKUP:CUSTOMER_INDUSTRY" };
        Assert.False(svc.TryResolveLookupKey(iCodeCol, reservedPolicy, out _, out var reservedErr));
        Assert.NotNull(reservedErr);

        // Manual / retired code preserved in UI filter state even when not in dropdown options
        var state = new DynamicReportFilterFieldState
        {
            ColumnName = "CustCode",
            Operator = DynamicReportFilterOperator.Equals,
            TextValue = "RETIRED-CUST-1999"
        };
        var desc = new DynamicReportColumnDescriptor(
            "CustCode", 3, "Customer", "nvarchar", DynamicReportColumnKind.Text, DynamicReportEditorKind.LookupSearch,
            false, 30, 0, 0, DynamicReportLookupKeys.Customer, [], [DynamicReportFilterOperator.Equals], DynamicReportFilterOperator.Equals, false);
        Assert.True(state.TryBuildFilterInput(desc, out var compiled));
        Assert.Equal("RETIRED-CUST-1999", compiled!.Value);
    }

    [Fact]
    public async Task TemplateCatalog_EnforcesPathContainmentAndFlatPilotRepxRendersValidPdf()
    {
        var catalog = new FileSystemReportCatalogService(_tempRoot);
        var fixturePath = Path.Combine(FindRepoRoot(), "ErpWeb.Tests", "Reporting", "Fixtures", "FlatPilotReport.repx");
        Assert.True(File.Exists(fixturePath));

        var companyDir = Path.Combine(_tempRoot, "Dynamic", "COMPA", "PILOT_01");
        Directory.CreateDirectory(companyDir);
        var targetRepx = Path.Combine(companyDir, "FlatPilotReport.repx");
        File.Copy(fixturePath, targetRepx, overwrite: true);

        // Cross-company & traversal blocked
        Assert.Null(await catalog.ResolveTemplateAsync("COMPB", "PILOT_01", "FlatPilotReport.repx"));
        Assert.Null(await catalog.ResolveTemplateAsync("COMPA", "../COMPB", "FlatPilotReport.repx"));
        Assert.Null(await catalog.ResolveTemplateAsync("COMPA", "PILOT_01", "../FlatPilotReport.repx"));
        Assert.Null(await catalog.ResolveTemplateAsync("COMPA", "PILOT_01", "Evil.txt"));

        var resolved = await catalog.ResolveTemplateAsync("COMPA", "PILOT_01", "FlatPilotReport.repx");
        Assert.NotNull(resolved);

        var validator = new DynamicReportLayoutValidator();
        var hash1 = validator.ValidateAndHash(resolved!.FilePath);
        Assert.True(hash1.Succeeded);
        Assert.Equal(64, hash1.ContentHashHex!.Length);

        // Render PDF from flat single table "Lines"
        var ds = new DataSet("Dynamic_PILOT_01");
        var lines = new DataTable("Lines");
        lines.Columns.Add("DocNo", typeof(string));
        lines.Columns.Add("CustCode", typeof(string));
        lines.Columns.Add("ItemCode", typeof(string));
        lines.Columns.Add("Qty", typeof(decimal));
        lines.Columns.Add("Amount", typeof(decimal));
        lines.Rows.Add("INV-1001", "CUST-A", "ITEM-01", 5m, 250.00m);
        lines.Rows.Add("INV-1002", "CUST-B", "ITEM-02", 2m, 80.00m);
        ds.Tables.Add(lines);

        var renderer = new DevExpressReportRenderService();
        var renderOut = await renderer.RenderPdfAsync(
            new ResolvedReportTemplate("Sales", "PILOT_01", "FlatPilotReport", true, "COMPA", resolved.FilePath),
            ds,
            "Lines");
        Assert.True(renderOut.PageCount >= 1);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(renderOut.PdfBytes, 0, 5));

        // Altered REPX changes stamp (stale detection)
        File.AppendAllText(targetRepx, "\n<!-- edited -->");
        var hash2 = validator.ValidateAndHash(resolved.FilePath);
        Assert.True(hash2.Succeeded);
        Assert.NotEqual(hash1.ContentHashHex, hash2.ContentHashHex);
    }

    [Fact]
    public async Task PrepareRender_RejectsEmptyOversizedAndStaleRepx()
    {
        var metadata = CreatePilotViewMetadata();
        var fixturePath = Path.Combine(FindRepoRoot(), "ErpWeb.Tests", "Reporting", "Fixtures", "FlatPilotReport.repx");
        var companyDir = Path.Combine(_tempRoot, "Dynamic", "COMPA", "PILOT_EMPTY");
        Directory.CreateDirectory(companyDir);
        var repxPath = Path.Combine(companyDir, "FlatPilotReport.repx");
        File.Copy(fixturePath, repxPath, overwrite: true);

        var validator = new DynamicReportLayoutValidator();
        var repxHash = validator.ValidateAndHash(repxPath).ContentHashHex!;
        var stamp = DynamicReportService.ComputeApprovedSourceStamp(metadata, "FlatPilotReport.repx", repxHash);
        byte[] rv = BitConverter.GetBytes(1L);

        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.AdDynamicReports.Add(new AdDynamicReport
            {
                CompanyCode = "COMPA",
                ReportId = "PILOT_EMPTY",
                ReportName = "Pilot Empty",
                Module = DynamicReportModules.Sales,
                SqlViewName = "vw_Dyn_Sales_Pilot",
                ReportFile = "FlatPilotReport.repx",
                PolicyJson = """{"sourceGrants":[{"menuCode":"SA_INVOICE","actions":[],"requiresPriceClaim":false}]}""",
                IsEnabled = true,
                ApprovedSourceStamp = stamp,
                ModifiedByUid = 1,
                ModifiedUtc = DateTime.UtcNow,
                RowVersion = rv
            });
            await db.SaveChangesAsync();
        }

        var user = CreatePrincipal(1, "COMPA", "HQ", true, level: AccessRightService.SystemAdminRole);
        var viewReader = new Mock<IDynamicReportViewReader>();
        viewReader.Setup(v => v.DiscoverViewAsync("vw_Dyn_Sales_Pilot", It.IsAny<CancellationToken>()))
            .ReturnsAsync(DynamicReportResult<DynamicReportViewMetadata>.Ok(metadata));

        // 1. Empty 0-row table must NOT produce PDF
        var emptyTable = new DataTable("Lines");
        emptyTable.Columns.Add("DocNo", typeof(string));
        viewReader.Setup(v => v.QueryRowsAsync(metadata, It.IsAny<DynamicReportPolicy>(), It.IsAny<ReportAuthorizedActor>(),
                It.IsAny<IReadOnlyList<DynamicReportColumnDescriptor>>(), It.IsAny<IReadOnlyList<DynamicReportFilterInput>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DynamicReportResult<DataTable>.Ok(emptyTable));

        var svc = CreateService(user, true, AllGrants(), viewReader.Object, CreateRealLookupService());
        var req = new DynamicReportRunRequest { ReportId = "PILOT_EMPTY", RowVersion = Convert.ToBase64String(rv), Filters = [] };
        var emptyRes = await svc.PrepareRenderAsync("sales", req, user);
        Assert.False(emptyRes.Succeeded);
        Assert.Equal(DynamicReportErrorKind.Validation, emptyRes.ErrorKind);

        // 2. Oversized query returns RowLimitExceeded
        viewReader.Setup(v => v.QueryRowsAsync(metadata, It.IsAny<DynamicReportPolicy>(), It.IsAny<ReportAuthorizedActor>(),
                It.IsAny<IReadOnlyList<DynamicReportColumnDescriptor>>(), It.IsAny<IReadOnlyList<DynamicReportFilterInput>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DynamicReportResult<DataTable>.Fail(DynamicReportErrorKind.RowLimitExceeded, "Too many rows."));
        var overRes = await svc.PrepareRenderAsync("sales", req, user);
        Assert.False(overRes.Succeeded);
        Assert.Equal(DynamicReportErrorKind.RowLimitExceeded, overRes.ErrorKind);

        // 3. Deleted REPX fails closed as StaleSource
        File.Delete(repxPath);
        var staleRes = await svc.PrepareRenderAsync("sales", req, user);
        Assert.False(staleRes.Succeeded);
        Assert.Equal(DynamicReportErrorKind.StaleSource, staleRes.ErrorKind);
    }

    [Fact]
    public async Task Endpoint_RejectsInvalidAntiforgeryAndCrossSitePosts_AndResolvesVirtualDirectoryUrls()
    {
        var antiforgery = new Mock<IAntiforgery>();
        antiforgery.Setup(a => a.ValidateRequestAsync(It.IsAny<HttpContext>()))
            .ThrowsAsync(new AntiforgeryValidationException("Missing token"));

        var dynSvc = new Mock<IDynamicReportService>(MockBehavior.Strict);
        var renderer = new Mock<IReportRenderService>(MockBehavior.Strict);

        // Missing/invalid antiforgery -> 400
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.ContentType = "application/x-www-form-urlencoded";
        ctx.Request.Headers["Sec-Fetch-Site"] = "same-origin";

        var badAfResult = await DynamicReportingEndpoints.HandleRenderAsync(
            ctx, "sales", "PILOT_01", antiforgery.Object, dynSvc.Object, renderer.Object, NullLoggerFactory.Instance, CancellationToken.None);
        var statusCode = GetHttpStatusCode(badAfResult);
        Assert.Equal(StatusCodes.Status400BadRequest, statusCode);

        // Cross-site request -> 403
        var crossCtx = new DefaultHttpContext();
        crossCtx.Request.Headers["Sec-Fetch-Site"] = "cross-site";
        var crossResult = await DynamicReportingEndpoints.HandleRenderAsync(
            crossCtx, "sales", "PILOT_01", antiforgery.Object, dynSvc.Object, renderer.Object, NullLoggerFactory.Instance, CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, GetHttpStatusCode(crossResult));

        // AppNavigation resolves root and /erpweb virtual directory cleanly
        var rootNav = new AppNavigation(new StubNavManager("https://erp.local/"));
        Assert.Equal("/reporting/dynamic/sales/PILOT_01/render", rootNav.Resolve("/reporting/dynamic/sales/PILOT_01/render"));

        var subAppNav = new AppNavigation(new StubNavManager("https://erp.local/erpweb/"));
        Assert.Equal("/erpweb/reporting/dynamic/sales/PILOT_01/render", subAppNav.Resolve("/reporting/dynamic/sales/PILOT_01/render"));
        Assert.Equal("/erpweb/reporting/dynamic/antiforgery", subAppNav.Resolve("/reporting/dynamic/antiforgery"));
    }

    [Fact]
    public async Task DraftLifecycle_CreateEditDuplicateStalePublishDisable()
    {
        var metadata = CreatePilotViewMetadata();
        var viewReader = new Mock<IDynamicReportViewReader>();
        viewReader.Setup(v => v.DiscoverViewAsync("vw_Dyn_Sales_Pilot", It.IsAny<CancellationToken>()))
            .ReturnsAsync(DynamicReportResult<DynamicReportViewMetadata>.Ok(metadata));

        var sysAdmin = CreatePrincipal(1, "COMPA", "HQ", true, level: AccessRightService.SystemAdminRole);
        var svc = CreateService(sysAdmin, true, AllGrants(), viewReader.Object, CreateRealLookupService());

        // Create draft (grid-only, no REPX)
        var created = await svc.SaveDraftAsync(new DynamicReportDraftSaveRequest
        {
            IsNew = true,
            ReportId = "sales_grid_only",
            ReportName = "Sales Grid Only",
            Module = DynamicReportModules.Sales,
            SqlViewName = "vw_Dyn_Sales_Pilot",
            ReportFile = null,
            PolicyJson = """{"sourceGrants":[{"menuCode":"SA_INVOICE","actions":[],"requiresPriceClaim":false}]}"""
        }, sysAdmin);
        Assert.True(created.Succeeded);
        Assert.Equal("SALES_GRID_ONLY", created.Data!.ReportId);
        Assert.False(created.Data.IsEnabled);
        Assert.Null(created.Data.ApprovedSourceStamp);

        // Duplicate create rejected
        var dup = await svc.SaveDraftAsync(new DynamicReportDraftSaveRequest
        {
            IsNew = true,
            ReportId = "SALES_GRID_ONLY",
            ReportName = "Dup",
            Module = DynamicReportModules.Sales,
            SqlViewName = "vw_Dyn_Sales_Pilot",
            PolicyJson = """{"sourceGrants":[]}"""
        }, sysAdmin);
        Assert.Equal(DynamicReportErrorKind.Conflict, dup.ErrorKind);

        // Publish succeeds with matching RowVersion
        var published = await svc.PublishAsync("SALES_GRID_ONLY", created.Data.RowVersion, sysAdmin);
        Assert.True(published.Succeeded);
        Assert.True(published.Data!.IsEnabled);
        Assert.Equal(64, published.Data.ApprovedSourceStamp!.Length);

        // Stale RowVersion cannot disable
        var staleDisable = await svc.DisableAsync("SALES_GRID_ONLY", created.Data.RowVersion, sysAdmin);
        Assert.Equal(DynamicReportErrorKind.StaleVersion, staleDisable.ErrorKind);

        // Valid RowVersion disables while preserving definition
        var disabled = await svc.DisableAsync("SALES_GRID_ONLY", published.Data.RowVersion, sysAdmin);
        Assert.True(disabled.Succeeded);
        Assert.False(disabled.Data!.IsEnabled);
    }

    private IDynamicReportAuthorization CreateAuthorization(ClaimsPrincipal principal, bool securityValid, HashSet<string> grants, bool featureEnabled = true)
    {
        var current = new StubCurrentUser(principal);
        var scope = new TenantScopeContext(current);
        var sec = new StubSecurityValidator(securityValid);
        var rights = new StubAccessRights(grants);
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [DynamicReportFeatureGuard.ConfigKey] = featureEnabled ? "true" : "false" })
            .Build();
        var guard = new DynamicReportFeatureGuard(cfg, current);
        return new DynamicReportAuthorization(guard, current, scope, sec, rights, _dbFactory, new ServiceCollection().BuildServiceProvider());
    }

    private DynamicReportService CreateService(
        ClaimsPrincipal principal,
        bool securityValid,
        HashSet<string> grants,
        IDynamicReportViewReader viewReader,
        IDynamicReportLookupService lookupService)
    {
        var auth = CreateAuthorization(principal, securityValid, grants);
        var catalog = new FileSystemReportCatalogService(_tempRoot);
        var validator = new DynamicReportLayoutValidator();
        return new DynamicReportService(
            _dbFactory, auth, viewReader, lookupService, catalog, validator, NullLogger<DynamicReportService>.Instance);
    }

    private static DynamicReportLookupService CreateRealLookupService() =>
        new(Mock.Of<ISaCustLookupService>(), Mock.Of<IPoSupplierLookupService>(),
            Mock.Of<IIvInventoryLookupService>(), Mock.Of<IPoPurchasingItemLookupService>(),
            Mock.Of<IAdLookupService>());

    private static DynamicReportPolicy ParseValidPolicy(string json)
    {
        Assert.True(DynamicReportPolicySerializer.TryParse(json, true, out var policy, out var errs), string.Join("; ", errs));
        return policy!;
    }

    private static DynamicReportViewMetadata CreatePilotViewMetadata() =>
        new(
            ObjectId: 1001,
            SchemaName: "rpt_dynamic",
            ViewName: "vw_Dyn_Sales_Pilot",
            ModifyDateUtc: new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc),
            Columns:
            [
                DynamicReportQueryCompiler.ClassifyColumn("CompanyCode", 1, "nvarchar", 10, 0, 0, false, "SQL_Latin1_General_CP1_CI_AS"),
                DynamicReportQueryCompiler.ClassifyColumn("BranchCode", 2, "nvarchar", 10, 0, 0, false, "SQL_Latin1_General_CP1_CI_AS"),
                DynamicReportQueryCompiler.ClassifyColumn("DocNo", 3, "nvarchar", 60, 0, 0, false, "SQL_Latin1_General_CP1_CI_AS"),
                DynamicReportQueryCompiler.ClassifyColumn("CustCode", 4, "nvarchar", 40, 0, 0, false, "SQL_Latin1_General_CP1_CI_AS"),
                DynamicReportQueryCompiler.ClassifyColumn("ItemCode", 5, "nvarchar", 60, 0, 0, false, "SQL_Latin1_General_CP1_CI_AS"),
                DynamicReportQueryCompiler.ClassifyColumn("Qty", 6, "decimal", 9, 18, 4, false, null),
                DynamicReportQueryCompiler.ClassifyColumn("Amount", 7, "decimal", 9, 18, 2, false, null),
                DynamicReportQueryCompiler.ClassifyColumn("CreatedAt", 8, "datetime2", 8, 27, 7, false, null),
                DynamicReportQueryCompiler.ClassifyColumn("SmallDt", 9, "smalldatetime", 4, 16, 0, true, null),
                DynamicReportQueryCompiler.ClassifyColumn("Remarks", 10, "nvarchar", 200, 0, 0, true, "SQL_Latin1_General_CP1_CI_AS")
            ]);

    private static IReadOnlyList<DynamicReportColumnDescriptor> BuildPilotDescriptors(DynamicReportViewMetadata meta) =>
        meta.Columns
            .Where(c => !DynamicReportQueryCompiler.IsScopeColumn(c.Name))
            .Select(c => new DynamicReportColumnDescriptor(
                c.Name, c.Ordinal, c.Name, c.SqlTypeName, c.Kind,
                c.Kind switch
                {
                    DynamicReportColumnKind.Date or DynamicReportColumnKind.DateTime => DynamicReportEditorKind.DateRange,
                    DynamicReportColumnKind.Integer or DynamicReportColumnKind.Decimal => DynamicReportEditorKind.NumberRange,
                    _ => DynamicReportEditorKind.Text
                },
                c.IsNullable,
                c.Kind == DynamicReportColumnKind.Text ? c.CharacterMaxLength : null,
                c.Precision, c.Scale, null, [],
                c.IsNullable
                    ? [DynamicReportFilterOperator.Equals, DynamicReportFilterOperator.Contains, DynamicReportFilterOperator.Range, DynamicReportFilterOperator.IsBlank]
                    : [DynamicReportFilterOperator.Equals, DynamicReportFilterOperator.Contains, DynamicReportFilterOperator.Range],
                c.Kind is DynamicReportColumnKind.Date or DynamicReportColumnKind.DateTime or DynamicReportColumnKind.Decimal or DynamicReportColumnKind.Integer
                    ? DynamicReportFilterOperator.Range
                    : DynamicReportFilterOperator.Equals,
                SupportsSuggestions: c.Kind == DynamicReportColumnKind.Text && c.CharacterMaxLength <= 128))
            .ToList();

    private static void SeedCatalogue(AppDbContext db)
    {
        var pAccess = new Permission { PermissionId = 1, PermissionCode = PermissionCodes.Access, PermissionName = "Access", SortOrder = 1, IsActive = true };
        var pPrint = new Permission { PermissionId = 2, PermissionCode = PermissionCodes.Print, PermissionName = "Print", SortOrder = 2, IsActive = true };
        var pPrice = new Permission { PermissionId = 3, PermissionCode = PermissionCodes.ViewPrice, PermissionName = "View Price", SortOrder = 3, IsActive = true };
        var pCost = new Permission { PermissionId = 4, PermissionCode = PermissionCodes.ViewCost, PermissionName = "View Cost", SortOrder = 4, IsActive = true };
        var pProfit = new Permission { PermissionId = 5, PermissionCode = PermissionCodes.ViewProfit, PermissionName = "View Profit", SortOrder = 5, IsActive = true };
        db.Permissions.AddRange(pAccess, pPrint, pPrice, pCost, pProfit);

        var mSaInv = new Menu { MenuId = 10, MenuCode = MenuCodes.SalesInvoice, MenuName = "Sales Invoice", Route = "/sales/invoices", SortOrder = 1, IsActive = true };
        var mPoOrd = new Menu { MenuId = 11, MenuCode = MenuCodes.PurchaseOrder, MenuName = "Purchase Order", Route = "/purchase/orders", SortOrder = 2, IsActive = true };
        db.Menus.AddRange(mSaInv, mPoOrd);

        db.MenuPermissions.AddRange(
            new MenuPermission { MenuId = 10, PermissionId = 1, SortOrder = 1, IsActive = true },
            new MenuPermission { MenuId = 10, PermissionId = 3, SortOrder = 3, IsActive = true },
            new MenuPermission { MenuId = 11, PermissionId = 1, SortOrder = 1, IsActive = true },
            new MenuPermission { MenuId = 11, PermissionId = 4, SortOrder = 4, IsActive = true },
            new MenuPermission { MenuId = 11, PermissionId = 5, SortOrder = 5, IsActive = true });

        db.SaveChanges();
    }

    private static HashSet<string> AllGrants() => new(StringComparer.OrdinalIgnoreCase)
    {
        $"{MenuCodes.DynamicReportsSales}:{PermissionCodes.Access}",
        $"{MenuCodes.DynamicReportsSales}:{PermissionCodes.Print}",
        $"{MenuCodes.DynamicReportsProcurement}:{PermissionCodes.Access}",
        $"{MenuCodes.DynamicReportsProcurement}:{PermissionCodes.Print}",
        $"{MenuCodes.SalesInvoice}:{PermissionCodes.Access}",
        $"{MenuCodes.SalesInvoice}:{PermissionCodes.ViewPrice}",
        $"{MenuCodes.PurchaseOrder}:{PermissionCodes.Access}",
        $"{MenuCodes.PurchaseOrder}:{PermissionCodes.ViewCost}",
        $"{MenuCodes.PurchaseOrder}:{PermissionCodes.ViewProfit}"
    };

    private static ClaimsPrincipal CreatePrincipal(int uid, string company, string branch, bool canViewPrice, bool mustChangePassword = false, string level = "USER")
    {
        var claims = new[]
        {
            new Claim(AppClaimTypes.Subject, uid.ToString()),
            new Claim(AppClaimTypes.UserId, "U01"),
            new Claim(AppClaimTypes.CompanyCode, company),
            new Claim(AppClaimTypes.BranchCode, branch),
            new Claim(AppClaimTypes.Level, level),
            new Claim(AppClaimTypes.ChangePassword, mustChangePassword ? "true" : "false"),
            new Claim(AppClaimTypes.CanViewPrice, canViewPrice ? "true" : "false")
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static int GetHttpStatusCode(IResult result) =>
        result is IStatusCodeHttpResult sc && sc.StatusCode.HasValue ? sc.StatusCode.Value : 0;

    private static string FindRepoRoot([CallerFilePath] string sourceFile = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(sourceFile)!);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ErpWeb.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("ErpWeb.slnx not found.");
    }

    private sealed class TestDbContextFactory(SqliteConnection conn) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext()
        {
            var opts = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
            return new AppDbContext(opts);
        }
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class StubCurrentUser(ClaimsPrincipal user) : ICurrentUserService
    {
        public bool IsAuthenticated => user.Identity?.IsAuthenticated == true;
        public string? UserId => user.FindFirst(AppClaimTypes.UserId)?.Value;
        public string? LoginId => "test";
        public string? FullName => "Test User";
        public string? CompanyCode => user.FindFirst(AppClaimTypes.CompanyCode)?.Value;
        public string? BranchCode => user.FindFirst(AppClaimTypes.BranchCode)?.Value;
        public string? LocationCode => "LOC1";
        public string? UserLevel => user.FindFirst(AppClaimTypes.Level)?.Value;
        public bool MustChangePassword => string.Equals(user.FindFirst(AppClaimTypes.ChangePassword)?.Value, "true", StringComparison.OrdinalIgnoreCase);
        public bool CanViewPrice => string.Equals(user.FindFirst(AppClaimTypes.CanViewPrice)?.Value, "true", StringComparison.OrdinalIgnoreCase);
        public string? SubjectUid => user.FindFirst(AppClaimTypes.Subject)?.Value;
        public bool IsInRole(string role) => string.Equals(UserLevel, role, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubSecurityValidator(bool isValid) : IAuthSecurityStateValidator
    {
        public Task<bool> IsValidAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default) =>
            Task.FromResult(isValid);
    }

    private sealed class StubAccessRights(HashSet<string> grants) : IAccessRightService
    {
        public Task<bool> CanAccessAsync(string menuCode, CancellationToken cancellationToken = default) =>
            CanAsync(menuCode, PermissionCodes.Access, cancellationToken);
        public Task<bool> CanAsync(string menuCode, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(grants.Contains($"{menuCode}:{permissionCode}"));
        public Task<IReadOnlySet<string>> GetPermissionsAsync(string menuCode, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
        public Task<MenuAccessRight?> GetAccessAsync(string menuCode, CancellationToken cancellationToken = default) =>
            Task.FromResult<MenuAccessRight?>(null);
        public Task<IReadOnlyDictionary<string, MenuAccessRight>> GetAllAccessAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, MenuAccessRight>>(new Dictionary<string, MenuAccessRight>());
        public Task RefreshPermissionsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubNavManager : NavigationManager
    {
        public StubNavManager(string baseUri) => Initialize(baseUri, baseUri);
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
