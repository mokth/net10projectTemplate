using System.Runtime.CompilerServices;
using System.Security.Claims;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Reporting;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.UI.Components.Reporting;
using Xunit;

namespace ErpWeb.Tests.Reporting;

public sealed class ReportAuthorizationAndWiringTests
{
    private static string RepoRoot => FindRepoRoot();

    private static string FindRepoRoot([CallerFilePath] string sourceFile = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(sourceFile), AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start))
            {
                continue;
            }
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "ErpWeb.slnx")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("Unable to locate repository root containing ErpWeb.slnx.");
    }

    [Fact]
    public async Task AuthorizePrint_DeniesWhenPrintPermissionMissing()
    {
        var principal = CreatePrincipal(uid: 10, company: "COMPA", branch: "HQ", canViewPrice: true);
        var current = new StubCurrentUser(principal);
        var scope = new TenantScopeContext(current);
        var security = new StubSecurityValidator(true);
        var rights = new StubAccessRights(new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.Access}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.ViewPrice}"
            // Missing PRINT!
        });

        var svc = new ReportAuthorizationService(current, scope, security, rights);
        ReportRegistry.TryResolve(ReportModules.Sales, ReportDocTypes.Invoice, out var desc);

        var result = await svc.AuthorizePrintAsync(principal, desc);

        Assert.False(result.Succeeded);
        Assert.Null(result.Actor);
    }

    [Fact]
    public async Task AuthorizePrint_AllowsWhenAccessPrintAndPriceRightsPresent()
    {
        var principal = CreatePrincipal(uid: 10, company: "COMPA", branch: "HQ", canViewPrice: true);
        var current = new StubCurrentUser(principal);
        var scope = new TenantScopeContext(current);
        var security = new StubSecurityValidator(true);
        var rights = new StubAccessRights(new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.Access}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.Print}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.ViewPrice}"
        });

        var svc = new ReportAuthorizationService(current, scope, security, rights);
        ReportRegistry.TryResolve(ReportModules.Sales, ReportDocTypes.Invoice, out var desc);

        var result = await svc.AuthorizePrintAsync(principal, desc);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Actor);
        Assert.Equal("COMPA", result.Actor!.CompanyCode);
        Assert.Equal("HQ", result.Actor.BranchCode);
        Assert.True(rights.Refreshed);
    }

    [Fact]
    public async Task AuthorizePrint_DeniesSalesInvoiceWhenCanViewPriceClaimIsFalse()
    {
        var principal = CreatePrincipal(uid: 10, company: "COMPA", branch: "HQ", canViewPrice: false);
        var current = new StubCurrentUser(principal);
        var scope = new TenantScopeContext(current);
        var security = new StubSecurityValidator(true);
        var rights = new StubAccessRights(new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.Access}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.Print}",
            $"{MenuCodes.SalesInvoice}:{PermissionCodes.ViewPrice}"
        });

        var svc = new ReportAuthorizationService(current, scope, security, rights);
        ReportRegistry.TryResolve(ReportModules.Sales, ReportDocTypes.Invoice, out var desc);

        var result = await svc.AuthorizePrintAsync(principal, desc);

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task AuthorizePrint_DeniesWhenSessionSecurityStateRevoked()
    {
        var principal = CreatePrincipal(uid: 10, company: "COMPA", branch: "HQ", canViewPrice: true);
        var current = new StubCurrentUser(principal);
        var scope = new TenantScopeContext(current);
        var security = new StubSecurityValidator(false);
        var rights = new StubAccessRights(new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{MenuCodes.InventoryMiscIssue}:{PermissionCodes.Access}",
            $"{MenuCodes.InventoryMiscIssue}:{PermissionCodes.Print}"
        });

        var svc = new ReportAuthorizationService(current, scope, security, rights);
        ReportRegistry.TryResolve(ReportModules.Inventory, ReportDocTypes.MiscIssue, out var desc);

        var result = await svc.AuthorizePrintAsync(principal, desc);

        Assert.False(result.Succeeded);
    }

    [Fact]
    public void ReportRegistry_AllMenusArePresentInPrintApplicabilitySqlScript()
    {
        var sqlPath = Path.Combine(RepoRoot, "scripts", "init-transaction-print-permissions.sql");
        Assert.True(File.Exists(sqlPath));
        var sql = File.ReadAllText(sqlPath);

        foreach (var descriptor in ReportRegistry.All)
        {
            Assert.Contains($"N'{descriptor.MenuCode}'", sql, StringComparison.Ordinal);
        }

        // Verify all 6 required modules are covered
        var modules = ReportRegistry.All.Select(d => d.Module).Distinct(StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains(ReportModules.Inventory, modules);
        Assert.Contains(ReportModules.Sales, modules);
        Assert.Contains(ReportModules.Procurement, modules);
        Assert.Contains(ReportModules.Production, modules);
        Assert.Contains(ReportModules.Qa, modules);
        Assert.Contains(ReportModules.SubCon, modules);
    }

    [Fact]
    public void BuildPrintUrl_IncludesRevisionAndScopeCorrectly()
    {
        var req = new ReportPrintRequest(ReportModules.Procurement, ReportDocTypes.PurchaseOrder, MenuCodes.PurchaseOrder, "PO-001", Revision: 3);
        var opt = new ReportOptionDto
        {
            Module = ReportModules.Procurement,
            DocType = ReportDocTypes.PurchaseOrder,
            ReportName = "PO Custom A",
            DisplayName = "PO Custom A",
            IsCompanySpecific = true,
            CompanyCode = "COMPA"
        };

        var url = ReportPrintDialog.BuildPrintUrl(req, opt, "print");

        Assert.Equal("/reporting/print/Procurement/PurchaseOrder?report=PO%20Custom%20A&companySpecific=true&mode=print&docNo=PO-001&rev=3", url);
    }

    [Fact]
    public void AppSettings_ContainsNoHardcodedReportingToggleSection()
    {
        var appSettings = File.ReadAllText(Path.Combine(RepoRoot, "ErpWeb", "appsettings.json"));
        Assert.DoesNotContain("\"Reporting\":", appSettings, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AppSettings_DefaultsCentralReportDesignerFeatureFlagsToOff()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(RepoRoot, "ErpWeb", "appsettings.json")));
        var features = doc.RootElement.GetProperty("Features");
        Assert.False(features.GetProperty("ReportLayouts").GetBoolean());
        Assert.False(features.GetProperty("ReportDefaults").GetBoolean());
        Assert.False(features.GetProperty("ReportDesigner").GetBoolean());
    }

    [Fact]
    public void ReportPrintDialog_DeclaresShowFooterTrueWithFooterContentTemplate()
    {
        var dialogPath = Path.Combine(RepoRoot, "ErpWeb.UI", "Components", "Reporting", "ReportPrintDialog.razor");
        Assert.True(File.Exists(dialogPath));
        var razor = File.ReadAllText(dialogPath);
        Assert.Contains("<FooterContentTemplate>", razor, StringComparison.Ordinal);
        Assert.Contains("ShowFooter=\"true\"", razor, StringComparison.Ordinal);
        Assert.Contains("CloseOnOutsideClick=\"false\"", razor, StringComparison.Ordinal);
    }

    [Fact]
    public void AllSixModules_TransactionListingPagesWirePrintToolbarParameters()
    {
        var expectedPages = new[]
        {
            // Inventory (9)
            "ErpWeb.UI/Inventory/Transactions/IvGoodsReceiptList.razor",
            "ErpWeb.UI/Inventory/Transactions/IvMiscIssueList.razor",
            "ErpWeb.UI/Inventory/Transactions/IvMiscReceiptList.razor",
            "ErpWeb.UI/Inventory/Transactions/IvScrapList.razor",
            "ErpWeb.UI/Inventory/Transactions/IvStockAdjustmentList.razor",
            "ErpWeb.UI/Inventory/Transactions/IvStockCountList.razor",
            "ErpWeb.UI/Inventory/Transactions/IvStockReturnList.razor",
            "ErpWeb.UI/Inventory/Transactions/IvStockTransferList.razor",
            "ErpWeb.UI/Inventory/Transactions/IvVendorReturnList.razor",
            // Sales (6 components covering 7 menus)
            "ErpWeb.UI/Sales/Transactions/SaQtList.razor",
            "ErpWeb.UI/Sales/Transactions/SaSoList.razor",
            "ErpWeb.UI/Sales/Transactions/SaDeliveryRequestList.razor",
            "ErpWeb.UI/Sales/Transactions/SaDoList.razor",
            "ErpWeb.UI/Sales/Transactions/SaInvoiceList.razor",
            "ErpWeb.UI/Sales/Transactions/SaCdnList.razor",
            // Procurement (7 components covering 9 menus)
            "ErpWeb.UI/Purchase/Transactions/PoPrList.razor",
            "ErpWeb.UI/Purchase/Transactions/PoOrderList.razor",
            "ErpWeb.UI/Purchase/Transactions/PoInvoiceList.razor",
            "ErpWeb.UI/Purchase/Transactions/PoCdnList.razor",
            "ErpWeb.UI/Purchase/Transactions/PoSbInvoiceList.razor",
            "ErpWeb.UI/Purchase/Transactions/PoSbCdnList.razor",
            "ErpWeb.UI/Purchase/Transactions/PoSourcingList.razor",
            // Production / Planning (7)
            "ErpWeb.UI/Planning/WorkOrders/PrWorkOrderList.razor",
            "ErpWeb.UI/Planning/WorkOrders/PrMaterialIssueList.razor",
            "ErpWeb.UI/Planning/WorkOrders/PrDailyProductionList.razor",
            "ErpWeb.UI/Planning/WorkOrders/PrFinishedGoodReceiptList.razor",
            "ErpWeb.UI/Planning/WorkOrders/PrWorkOrderTransferList.razor",
            "ErpWeb.UI/Planning/WorkOrders/PrProductionStockReturnList.razor",
            "ErpWeb.UI/Planning/WorkOrders/PrProductionStockAdjustmentList.razor",
            // QA (1)
            "ErpWeb.UI/Quality/QaWorkbench.razor",
            // SubCon (2)
            "ErpWeb.UI/Subcon/SubconSendOutList.razor",
            "ErpWeb.UI/Subcon/SubconReceiveBackList.razor"
        };

        foreach (var relPath in expectedPages)
        {
            var fullPath = Path.Combine(RepoRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Missing listing page: {relPath}");
            var text = File.ReadAllText(fullPath);
            Assert.Contains("PrintMenuCode=", text, StringComparison.Ordinal);
            Assert.Contains("PrintRequestSelector=", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void All35ReportDescriptors_HaveMatchingDataProvidersRegisteredInReportingEndpoints()
    {
        var providerTypes = typeof(IReportDataProvider).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IReportDataProvider).IsAssignableFrom(t))
            .ToList();

        Assert.Equal(ReportRegistry.All.Count, providerTypes.Count);

        var endpointsSource = File.ReadAllText(Path.Combine(RepoRoot, "ErpWeb", "Reporting", "ReportingEndpoints.cs"));
        foreach (var providerType in providerTypes)
        {
            Assert.Contains($"AddScoped<IReportDataProvider, {providerType.Name}>()", endpointsSource, StringComparison.Ordinal);
        }
    }

    private static ClaimsPrincipal CreatePrincipal(int uid, string company, string branch, bool canViewPrice, string level = "USER")
    {
        var claims = new[]
        {
            new Claim(AppClaimTypes.Subject, uid.ToString()),
            new Claim(AppClaimTypes.UserId, "U01"),
            new Claim(AppClaimTypes.CompanyCode, company),
            new Claim(AppClaimTypes.BranchCode, branch),
            new Claim(AppClaimTypes.Level, level),
            new Claim(AppClaimTypes.ChangePassword, "false"),
            new Claim(AppClaimTypes.CanViewPrice, canViewPrice ? "true" : "false")
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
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
        public bool MustChangePassword => false;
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
        public bool Refreshed { get; private set; }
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
        public Task RefreshPermissionsAsync(CancellationToken cancellationToken = default)
        {
            Refreshed = true;
            return Task.CompletedTask;
        }
    }
}
