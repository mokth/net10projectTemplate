using System.Collections.Immutable;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using ErpWeb.Components;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.UI.Components.Pages;
using GroupABC.Customization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionGate4ACommercialTests : IAsyncLifetime
{
    const string Id = "wincom.group-abc", So = "SA_SO", Po = "PO_ORDER", Do = "SA_DO", Si = "SA_INVOICE", Pi = "PO_INVOICE", List = "LIST", Entry = "ENTRY";
    static Assembly Group => typeof(GroupABCAssemblyMarker).Assembly;
    static ImmutableArray<ExtensionPageDefinition> Definitions => JsonSerializer.Deserialize<ImmutableArray<ExtensionPageDefinition>>(
        File.ReadAllText(Path.Combine(ExtensionArchitectureBoundaryTests.Root(), "GroupABC.Customization", "pages.json")),
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    static InstalledExtensionPackage Package => new(Id,"1.0.0",Group.GetName().Name!,"1.0.0.0",new string('A',64),1) { Pages=Definitions };
    sealed class Registry(params InstalledExtensionPackage[] entries) : IExtensionPackageRegistry
    { public ImmutableArray<InstalledExtensionPackage> Packages { get; } = entries.ToImmutableArray(); }
    sealed class Guard : IExtensionAdministrationGuard
    {
        public TenantScope Scope = new() { CompanyCode="COMPA", BranchCode="MAIN", UserId="USER" };
        public Task<ExtensionAdminIdentity?> GetIdentityAsync(CancellationToken cancellationToken=default)
            => Task.FromResult<ExtensionAdminIdentity?>(new(Scope,"7",new(true,true,Scope.CompanyCode,Scope.BranchCode)));
    }
    sealed class Tokens : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData args,InterceptionResult<int> result,CancellationToken cancellationToken=default)
        {
            foreach(var entry in args.Context!.ChangeTracker.Entries().Where(e=>e.State is EntityState.Added or EntityState.Modified))
                if(entry.Metadata.FindProperty("RowVersion") is not null) entry.Property("RowVersion").CurrentValue=RandomNumberGenerator.GetBytes(8);
            return ValueTask.FromResult(result);
        }
    }
    readonly SqliteConnection connection=new("Data Source=:memory:");
    readonly Guard adminGuard=new();
    readonly Mock<ICurrentUserService> user=new(); readonly Mock<ITenantScopeContext> tenant=new();
    readonly Mock<AuthenticationStateProvider> auth=new(); readonly Mock<IAuthorizationService> authorization=new();
    readonly Mock<IAuthSecurityStateValidator> security=new(); readonly Mock<IAccessRightService> access=new();
    readonly Registry registry=new(Package);
    IDbContextFactory<AppDbContext> factory=default!;
    ExtensionAdministrationService admin=default!;
    CommercialPageRouter router=default!;
    ExtensionPageCatalogue catalogue=default!;
    CommercialPageRouter RouterFor(Registry r)
    {
        var store=new ExtensionPolicyStore(factory);
        var reader=new ExtensionPolicyReader(tenant.Object,user.Object,r,store);
        return new(new(r,r.Packages.IsEmpty?[]:[Group]),user.Object,tenant.Object,auth.Object,new HttpContextAccessor(),
            authorization.Object,security.Object,reader,store,factory,access.Object,NullLogger<CommercialPageRouter>.Instance);
    }
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        factory=new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).AddInterceptors(new Tokens()).Options);
        await using var db=factory.CreateDbContext(); await db.Database.EnsureCreatedAsync();
        db.AdExtensionCacheStates.Add(new(){ScopeKey="GLOBAL"});
        db.Menus.AddRange(new Menu{MenuCode=So,MenuName="Sales order",Route=ExtensionPageRoute.StandardPath(So)},
            new Menu{MenuCode=Po,MenuName="Purchase order",Route=ExtensionPageRoute.StandardPath(Po)},
            new Menu{MenuCode=Do,MenuName="Delivery order",Route=ExtensionPageRoute.StandardPath(Do)},
            new Menu{MenuCode=Si,MenuName="Sales invoice",Route=ExtensionPageRoute.StandardPath(Si)},
            new Menu{MenuCode=Pi,MenuName="Purchase invoice",Route=ExtensionPageRoute.StandardPath(Pi)});
        db.Permissions.Add(new(){PermissionCode=PermissionCodes.Access,PermissionName="Access",PermissionType="MENU",IsActive=true});
        await db.SaveChangesAsync();
        user.SetupGet(x=>x.IsAuthenticated).Returns(true); user.SetupGet(x=>x.SubjectUid).Returns("7"); user.Setup(x=>x.IsInRole(It.IsAny<string>())).Returns(true);
        tenant.Setup(x=>x.TryBranchScope()).Returns(()=>adminGuard.Scope);
        auth.Setup(x=>x.GetAuthenticationStateAsync()).ReturnsAsync(()=>new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([
            new(AppClaimTypes.Subject,"7"),new(AppClaimTypes.CompanyCode,adminGuard.Scope.CompanyCode),
            new(AppClaimTypes.BranchCode,adminGuard.Scope.BranchCode!),new(AppClaimTypes.UserId,adminGuard.Scope.UserId!)],"test"))));
        authorization.Setup(x=>x.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(),It.IsAny<object>(),ErpAuthPolicies.ErpAccess)).ReturnsAsync(AuthorizationResult.Success());
        security.Setup(x=>x.IsValidAsync(It.IsAny<ClaimsPrincipal>(),It.IsAny<CancellationToken>())).ReturnsAsync(true);
        access.Setup(x=>x.RefreshPermissionsAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        access.Setup(x=>x.CanAccessAsync(It.IsAny<string>(),It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var store=new ExtensionPolicyStore(factory); var policy=new ExtensionPolicyReader(tenant.Object,user.Object,registry,store);
        admin=new(adminGuard,factory,registry,policy);
        catalogue=new(registry,[Group]); router=RouterFor(registry);
    }
    public async Task DisposeAsync()=>await connection.DisposeAsync();
    void Tenant(string company,string branch="MAIN")=>adminGuard.Scope=new(){CompanyCode=company,BranchCode=branch,UserId="USER"};
    async Task Approve()=>await admin.SetPackageApprovalAsync(Id,true,null);
    async Task BindCompany(string company,char variant)
    {
        Tenant(company); await admin.SetActivationAsync(Id,ExtensionPolicyScope.Company,true,null);
        foreach(var doc in new[]{"so","po","do"})
            foreach(var kind in new[]{"list","entry"})
                await admin.SetPageBindingAsync(Id,$"{doc}-comp-{variant}-{kind}",ExtensionPolicyScope.Company,true,null);
    }
    [Fact]
    public async Task All_A_B_C_variants_share_one_release_and_unbound_fourth_company_remains_standard()
    {
        await Approve(); await BindCompany("COMPA",'a'); await BindCompany("COMPB",'b'); await BindCompany("COMPC",'c');
        foreach(var pair in new[]{("COMPA","a"),("COMPB","b"),("COMPC","c")})
        {
            Tenant(pair.Item1);
            foreach(var item in new[]{(So,"so"),(Po,"po"),(Do,"do")})
                foreach(var kind in new[]{List,Entry})
                {
                    var selected=await router.ResolveAsync(item.Item1,kind);
                    Assert.Equal(CommercialRouteStatus.Custom,selected.Status);
                    Assert.Equal($"{item.Item2}-comp-{pair.Item2}-{kind.ToLowerInvariant()}",selected.PageId);
                }
        }
        Tenant("COMPD");
        Assert.Equal(CommercialRouteStatus.Standard,(await router.ResolveAsync(So,List)).Status);
        Assert.Equal(CommercialRouteStatus.Standard,(await router.ResolveAsync(Po,Entry)).Status);
        Assert.Equal(CommercialRouteStatus.Standard,(await router.ResolveAsync(Do,List)).Status);
        Assert.Equal(CommercialRouteStatus.Standard,(await router.ResolveAsync(Do,Entry)).Status);
        await using var db=factory.CreateDbContext();
        Assert.Empty(await db.AdExtensionMenuOwnerships.ToListAsync());
        Assert.Equal("/sales/sales-orders",(await db.Menus.SingleAsync(x=>x.MenuCode==So)).Route);
    }
    [Fact]
    public async Task Branch_override_explicit_standard_reset_rowversion_and_package_revocation_fail_closed()
    {
        await Approve(); await BindCompany("COMPA",'a');
        Tenant("COMPA","B2");
        await admin.SetPageBindingAsync(Id,"so-comp-b-entry",ExtensionPolicyScope.CurrentBranch,false,null);
        Assert.Equal(CommercialRouteStatus.Standard,(await router.ResolveAsync(So,Entry)).Status);
        Assert.Equal("so-comp-a-list",(await router.ResolveAsync(So,List)).PageId);
        var row=Assert.Single((await admin.GetPageBindingsAsync()).Where(x=>x.BranchScope=="B2"));
        await admin.SetPageBindingAsync(Id,"so-comp-b-entry",ExtensionPolicyScope.CurrentBranch,true,row.RowVersion);
        Assert.Equal("so-comp-b-entry",(await router.ResolveAsync(So,Entry)).PageId);
        await Assert.ThrowsAsync<ExtensionConcurrencyException>(()=>admin.ResetPageBindingAsync(Id,"so-comp-b-entry",ExtensionPolicyScope.CurrentBranch,row.RowVersion));
        row=Assert.Single((await admin.GetPageBindingsAsync()).Where(x=>x.BranchScope=="B2"));
        await admin.ResetPageBindingAsync(Id,"so-comp-b-entry",ExtensionPolicyScope.CurrentBranch,row.RowVersion);
        var initial=await router.ResolveAsync(So,Entry); Assert.Equal("so-comp-a-entry",initial.PageId);
        using var pinned=new CommercialPageAccess(router,initial);
        Assert.True(await pinned.CheckAsync());
        var pkg=(await admin.GetViewAsync()).Policy.Packages.Single();
        await admin.SetActivationAsync(Id,ExtensionPolicyScope.Company,false,pkg.Company!.RowVersion);
        Assert.Equal(CommercialRouteStatus.Denied,(await router.ResolveAsync(So,Entry)).Status);
        Assert.False(await pinned.CheckAsync());
    }
    [Fact]
    public async Task Removed_release_wrong_version_RBAC_and_scope_switch_never_fall_back_to_standard()
    {
        await Approve(); await BindCompany("COMPA",'a');
        var initial=await router.ResolveAsync(So,Entry);
        using var pinned=new CommercialPageAccess(router,initial);
        Assert.Equal(CommercialRouteStatus.Denied,(await RouterFor(new Registry()).ResolveAsync(So,Entry)).Status);
        await using(var db=factory.CreateDbContext())
        { var row=await db.AdCompanyPageBindings.SingleAsync(x=>x.LogicalMenuCode==So && x.ScreenKind==Entry); row.BehaviorVersion=2; await db.SaveChangesAsync(); }
        Assert.Equal(CommercialRouteStatus.Denied,(await router.ResolveAsync(So,Entry)).Status);
        Tenant("COMPB"); Assert.False(await pinned.CheckAsync());
        access.Setup(x=>x.CanAccessAsync(It.IsAny<string>(),It.IsAny<CancellationToken>())).ReturnsAsync(false);
        Assert.Equal(CommercialRouteStatus.Denied,(await router.ResolveAsync(So,List)).Status);
    }
    [Fact]
    public async Task Standard_install_without_page_schema_works_but_custom_package_without_schema_denies()
    {
        await using(var db=factory.CreateDbContext()) await db.Database.ExecuteSqlRawAsync("DROP TABLE AdCompanyPageBinding;");
        Assert.Equal(CommercialRouteStatus.Standard,(await RouterFor(new Registry()).ResolveAsync(So,List)).Status);
        Assert.Equal(CommercialRouteStatus.Denied,(await router.ResolveAsync(So,List)).Status);
    }
    [Fact]
    public async Task Sidebar_projects_tenant_route_without_modifying_global_menu_and_denies_admin()
    {
        await Approve(); await BindCompany("COMPA",'a');
        var menu=new MenuNavItem{Code=So,Name="SO",Route="/sales/sales-orders",AlwaysVisible=true};
        var menus=new Mock<IMenuService>(); menus.Setup(x=>x.GetActiveTreeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]{menu});
        var nav=new NavigationService(menus.Object,access.Object,commercialRouter:router);
        Assert.Equal("/extensions/commercial/wincom.group-abc/so-comp-a-list",Assert.Single(await nav.GetSidebarAsync()).Route);
        Tenant("COMPD"); Assert.Equal(menu.Route,Assert.Single(await nav.GetSidebarAsync()).Route);
        access.Setup(x=>x.CanAccessAsync(It.IsAny<string>(),It.IsAny<CancellationToken>())).ReturnsAsync(false);
        Assert.Empty(await nav.GetSidebarAsync()); Assert.Equal("/sales/sales-orders",menu.Route);
    }
    [Fact]
    public void Compiled_release_has_twenty_six_non_routed_wrappers_no_forbidden_dependencies()
    {
        Assert.Equal(26,catalogue.Pages.Length); Assert.Empty(ExtensionArchitectureInspector.Inspect(Group.Location));
        Assert.Equal(18,catalogue.Pages.Count(x=>!ExtensionPageRoute.IsInvoiceMenu(x.Definition.MenuCode)));
        Assert.Equal(6,catalogue.Pages.Count(x=>x.Definition.MenuCode==Do));
        Assert.Equal(8,catalogue.Pages.Count(x=>ExtensionPageRoute.IsInvoiceMenu(x.Definition.MenuCode)));
        Assert.All(catalogue.Pages,x=>Assert.Empty(x.Component.GetCustomAttributes<RouteAttribute>()));
        Assert.DoesNotContain(Group.GetReferencedAssemblies(),x=>x.Name!.StartsWith("ErpWeb.Core")||x.Name.StartsWith("ErpWeb.Model")||x.Name.StartsWith("ErpWeb.UI"));
        var first=Definitions[0];
        Assert.Throws<InvalidOperationException>(()=>ExtensionPageCatalogue.Validate(Group,[first with{MenuCode="IV_GRN"}]));
        Assert.Throws<InvalidOperationException>(()=>ExtensionPageCatalogue.Validate(Group,[first with{BehaviorVersion=2}]));
    }
    [Theory]
    [InlineData("sales/sales-orders/new?returnUrl=%2Fsales%2Finquiry%2Fso","/new?returnUrl=%2Fsales%2Finquiry%2Fso")]
    [InlineData("sales/sales-orders/view/SO%20001/3?x=1","/view/SO%20001/3?x=1")]
    [InlineData("sales/sales-orders/revise/SO1","/revise/SO1")]
    public void Route_mapping_preserves_escaped_document_revision_and_query(string original,string suffix)
    {
        var decision=new CommercialRouteDecision(CommercialRouteStatus.Custom,So,Entry,Id,"so-comp-a-entry",1);
        Assert.Equal(decision.CustomPath+suffix,CommercialRouteMap.ToCustomUrl(decision,original));
        Assert.Null(CommercialRouteMap.ToCustomUrl(decision,"sales/sales-orders-other/new"));
        Assert.Null(CommercialRouteMap.ToCustomUrl(decision,decision.CustomPath!));
        var view=CommercialRouteMap.StandardComponent(So,Entry,"view","SO 001",3)!.Value;
        Assert.Equal(3,view.Parameters["CustRel"]); Assert.Equal("SO 001",view.Parameters["SoNo"]);
        Assert.Null(CommercialRouteMap.StandardComponent(So,Entry,"copy","SO1",null));
        Assert.Null(CommercialRouteMap.StandardComponent(So,Entry,"view","SO1",40000));
        Assert.NotNull(CommercialRouteMap.StandardComponent(Po,Entry,"copy","PO1",null));
    }
    [Theory]
    [InlineData("so-comp-a-entry")]
    [InlineData("do-comp-a-entry")]
    public async Task Wrong_company_direct_custom_url_constructs_no_commercial_child(string page)
    {
        await Approve(); await BindCompany("COMPA",'a'); await BindCompany("COMPB",'b');
        Tenant("COMPB");
        var services=new ServiceCollection().AddLogging().AddSingleton(catalogue).AddSingleton<ICommercialPageRouter>(router).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>
        {
            var root=await renderer.RenderComponentAsync<CommercialExtensionOutlet>(ParameterView.FromDictionary(new Dictionary<string,object?>
            { ["ExtensionId"]=Id,["PageId"]=page,["Mode"]="view",["DocumentNo"]="SO1" }));
            return root.ToHtmlString();
        });
        Assert.Contains("unavailable",html);
        Assert.DoesNotContain("Company A",html);
        // The renderer has no ISaSoService, navigation base or DevExpress dependencies: if the actual
        // SO child were constructed, injection would fail here rather than rendering the denial.
    }

    [Theory]
    [InlineData(Si,"si","/sales/invoices","InvNo",typeof(ErpWeb.UI.Sales.Transactions.SaInvoice),typeof(ErpWeb.UI.Sales.Transactions.SaInvoiceList))]
    [InlineData(Pi,"pi","/purchase/invoices","DocNo",typeof(ErpWeb.UI.Purchase.Transactions.PoInvoice),typeof(ErpWeb.UI.Purchase.Transactions.PoInvoiceList))]
    [InlineData(Do,"do","/sales/delivery-orders","DoNo",typeof(ErpWeb.UI.Sales.Transactions.SaDo),typeof(ErpWeb.UI.Sales.Transactions.SaDoList))]
    public void Non_revisioned_routes_have_exact_modes_keys_and_query_preservation(string menu,string prefix,string path,string key,Type entry,Type list)
    {
        Assert.Equal((menu,Entry),CommercialRouteMap.Match(entry));
        Assert.Equal((menu,List),CommercialRouteMap.Match(list));
        Assert.Equal(list,CommercialRouteMap.StandardComponent(menu,List,null,null,null)!.Value.Type);
        Assert.Null(CommercialRouteMap.StandardComponent(menu,List,"new",null,null));
        Assert.Null(CommercialRouteMap.StandardComponent(menu,Entry,"new","INV1",null));
        Assert.Null(CommercialRouteMap.StandardComponent(menu,Entry,"edit",null,null));
        Assert.Null(CommercialRouteMap.StandardComponent(menu,Entry,"view","INV1",1));
        Assert.Null(CommercialRouteMap.StandardComponent(menu,Entry,"revise","INV1",null));
        Assert.Null(CommercialRouteMap.StandardComponent(menu,Entry,"copy","INV1",null));
        var view=CommercialRouteMap.StandardComponent(menu,Entry,"view","INV 1",null)!.Value;
        Assert.Equal(entry,view.Type); Assert.Equal("INV 1",view.Parameters[key]); Assert.Equal(2,view.Parameters.Count);
        Assert.Equal(entry,CommercialRouteMap.StandardComponent(menu,Entry,"new",null,null)!.Value.Type);
        Assert.False(CommercialRouteMap.IsValidStandardInvoiceRoute(new RouteData(entry,new Dictionary<string,object?>{{"Mode","new"},{key,"INV1"}}),menu,Entry));
        Assert.True(CommercialRouteMap.IsValidStandardInvoiceRoute(new RouteData(entry,new Dictionary<string,object?>{{"Mode","edit"},{key,"INV1"}}),menu,Entry));
        var decision=new CommercialRouteDecision(CommercialRouteStatus.Custom,menu,Entry,Id,$"{prefix}-comp-a-entry",1);
        const string suffix="/new?sourceSo=SO%2001&sourceDo=DO%2B2&returnUrl=%2Fhome";
        Assert.Equal(decision.CustomPath+suffix,CommercialRouteMap.ToCustomUrl(decision,path+suffix));
        Assert.Null(CommercialRouteMap.ToCustomUrl(decision,path+"-other/new"));
    }

    [Fact]
    public async Task Invoice_A_B_bindings_use_existing_menus_and_revoke_stale_access()
    {
        await Approve();
        foreach(var pair in new[]{("COMPA","a"),("COMPB","b")})
        {
            Tenant(pair.Item1); await admin.SetActivationAsync(Id,ExtensionPolicyScope.Company,true,null);
            foreach(var prefix in new[]{"si","pi"})
                foreach(var kind in new[]{"list","entry"})
                    await admin.SetPageBindingAsync(Id,$"{prefix}-comp-{pair.Item2}-{kind}",ExtensionPolicyScope.Company,true,null);
        }
        Tenant("COMPA");
        foreach(var pair in new[]{(Si,"si"),(Pi,"pi")})
            foreach(var kind in new[]{List,Entry})
                Assert.Equal($"{pair.Item2}-comp-a-{kind.ToLowerInvariant()}",(await router.ResolveAsync(pair.Item1,kind)).PageId);
        using var stale=new CommercialPageAccess(router,await router.ResolveAsync(Si,Entry));
        Assert.True(await stale.CheckAsync());
        Tenant("COMPB"); Assert.Equal("si-comp-b-entry",(await router.ResolveAsync(Si,Entry)).PageId);
        Assert.False(await stale.CheckAsync());
        Tenant("COMPC"); Assert.Equal(CommercialRouteStatus.Standard,(await router.ResolveAsync(Pi,Entry)).Status);
        await using var db=factory.CreateDbContext(); Assert.Empty(await db.AdExtensionMenuOwnerships.ToListAsync());
        Assert.Equal("/purchase/invoices",(await db.Menus.SingleAsync(x=>x.MenuCode==Pi)).Route);
    }

    [Theory]
    [InlineData("si-comp-a-entry","view","INV1",null)]
    [InlineData("pi-comp-a-entry","new","INV1",null)]
    [InlineData("si-comp-a-entry","revise","INV1",null)]
    [InlineData("pi-comp-a-entry","view","INV1",1)]
    public async Task Unauthorized_or_invalid_invoice_outlet_does_not_construct_child(string page,string mode,string doc,int? revision)
    {
        // No invoice service or navigation injection registered: construction itself would fail the test.
        using var services=new ServiceCollection().AddLogging().AddSingleton(catalogue).AddSingleton<ICommercialPageRouter>(router).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>
        {
            var root=await renderer.RenderComponentAsync<CommercialExtensionOutlet>(ParameterView.FromDictionary(new Dictionary<string,object?>
            { ["ExtensionId"]=Id,["PageId"]=page,["Mode"]=mode,["DocumentNo"]=doc,["Revision"]=revision }));
            return root.ToHtmlString();
        });
        Assert.Contains("unavailable",html);
    }
    [Fact]
    public async Task Delivery_binding_branch_override_sidebar_and_incompatible_release_fail_closed()
    {
        await Approve(); await BindCompany("COMPA",'a');
        Tenant("COMPA","B2");
        Assert.Equal("do-comp-a-entry",(await router.ResolveAsync(Do,Entry)).PageId);
        var menu=new MenuNavItem{Code=Do,Name="DO",Route="/sales/delivery-orders",AlwaysVisible=true};
        var menus=new Mock<IMenuService>(); menus.Setup(x=>x.GetActiveTreeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]{menu});
        var nav=new NavigationService(menus.Object,access.Object,commercialRouter:router);
        Assert.Equal("/extensions/commercial/wincom.group-abc/do-comp-a-list",Assert.Single(await nav.GetSidebarAsync()).Route);
        await admin.SetPageBindingAsync(Id,"do-comp-b-entry",ExtensionPolicyScope.CurrentBranch,false,null);
        Assert.Equal(CommercialRouteStatus.Standard,(await router.ResolveAsync(Do,Entry)).Status);
        var row=Assert.Single((await admin.GetPageBindingsAsync()).Where(x=>x.BranchScope=="B2"));
        await admin.SetPageBindingAsync(Id,"do-comp-b-entry",ExtensionPolicyScope.CurrentBranch,true,row.RowVersion);
        var initial=await router.ResolveAsync(Do,Entry);
        Assert.Equal("do-comp-b-entry",initial.PageId);
        using var pinned=new CommercialPageAccess(router,initial);
        Assert.True(await pinned.CheckAsync());
        Assert.Equal(CommercialRouteStatus.Denied,(await RouterFor(new Registry()).ResolveAsync(Do,Entry)).Status);
        await using(var db=factory.CreateDbContext())
        {
            var binding=await db.AdCompanyPageBindings.SingleAsync(x=>x.CompanyCode=="COMPA" && x.BranchScope=="B2" && x.LogicalMenuCode==Do);
            binding.BehaviorVersion=2; await db.SaveChangesAsync();
        }
        Assert.False(await pinned.CheckAsync());
        Assert.Equal(CommercialRouteStatus.Denied,(await router.ResolveAsync(Do,Entry)).Status);
        Tenant("COMPD"); Assert.Equal(menu.Route,Assert.Single(await nav.GetSidebarAsync()).Route);
        access.Setup(x=>x.CanAccessAsync(It.IsAny<string>(),It.IsAny<CancellationToken>())).ReturnsAsync(false);
        Assert.Empty(await nav.GetSidebarAsync());
        Assert.Equal("/sales/delivery-orders",menu.Route);
    }

}
