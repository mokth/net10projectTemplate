using System.Collections.Immutable;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Extensions.SampleGroup;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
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

public sealed class ExtensionGate4Tests : IAsyncLifetime
{
    const string Id = "wincom.sample-group", Page = "support", Code = "EXT_SAMPLE_SUPPORT";
    static Assembly Sample => typeof(SampleGroupAssemblyMarker).Assembly;
    static ExtensionPageDefinition Definition => new(Page, Code, "Extension sample", 1, "ErpWeb.Extensions.SampleGroup.NoOpPanel");
    sealed class Registry(params InstalledExtensionPackage[] entries) : IExtensionPackageRegistry
    { public ImmutableArray<InstalledExtensionPackage> Packages { get; } = entries.ToImmutableArray(); }
    static InstalledExtensionPackage Package => new(Id, "1.0.0", Sample.GetName().Name!, Sample.GetName().Version!.ToString(),
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Sample.Location))), 1) { Pages = [Definition] };
    sealed class Guard : IExtensionAdministrationGuard
    {
        public TenantScope Scope = new() { CompanyCode = "COMPA", BranchCode = "MAIN", UserId = "USER" };
        public Task<ExtensionAdminIdentity?> GetIdentityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<ExtensionAdminIdentity?>(new(Scope, "7", new(true, true, Scope.CompanyCode, Scope.BranchCode)));
    }
    sealed class Tokens : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData args, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var entry in args.Context!.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified))
                if (entry.Metadata.FindProperty("RowVersion") is not null) entry.Property("RowVersion").CurrentValue = RandomNumberGenerator.GetBytes(8);
            return ValueTask.FromResult(result);
        }
    }
    readonly SqliteConnection connection = new("Data Source=:memory:");
    IDbContextFactory<AppDbContext> factory = default!;
    readonly Guard adminGuard = new();
    readonly Mock<ICurrentUserService> user = new(); readonly Mock<ITenantScopeContext> tenant = new();
    readonly Mock<AuthenticationStateProvider> authentication = new(); readonly Mock<IAuthorizationService> authorization = new();
    readonly Mock<IAuthSecurityStateValidator> security = new(); readonly Mock<IAccessRightService> access = new();
    readonly Registry registry = new(Package);
    ExtensionPolicyReader reader = default!; ExtensionAdministrationService admin = default!; ExtensionPageEntitlement entitlement = default!;
    MenuService menus = default!; MenuCache cache = new();
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).AddInterceptors(new Tokens()).Options);
        await using var db = factory.CreateDbContext(); await db.Database.EnsureCreatedAsync();
        db.AdExtensionCacheStates.Add(new() { ScopeKey = "GLOBAL" });
        db.Permissions.Add(new Permission { PermissionCode = PermissionCodes.Access, PermissionName = "Access", PermissionType = "MENU", IsActive = true });
        await db.SaveChangesAsync();
        user.SetupGet(x => x.IsAuthenticated).Returns(true); user.SetupGet(x => x.SubjectUid).Returns("7"); user.Setup(x => x.IsInRole(It.IsAny<string>())).Returns(true);
        tenant.Setup(x => x.TryBranchScope()).Returns(() => adminGuard.Scope);
        authentication.Setup(x => x.GetAuthenticationStateAsync()).ReturnsAsync(() => new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([
            new(AppClaimTypes.Subject,"7"),new(AppClaimTypes.CompanyCode,adminGuard.Scope.CompanyCode),new(AppClaimTypes.BranchCode,adminGuard.Scope.BranchCode!),new(AppClaimTypes.UserId,adminGuard.Scope.UserId!)],"test"))));
        authorization.Setup(x => x.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object>(), ErpAuthPolicies.ErpAccess)).ReturnsAsync(AuthorizationResult.Success());
        security.Setup(x => x.IsValidAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        access.Setup(x => x.CanAccessAsync(It.IsAny<string>(),It.IsAny<CancellationToken>())).ReturnsAsync(true);
        access.Setup(x => x.RefreshPermissionsAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var store = new ExtensionPolicyStore(factory); reader = new(tenant.Object,user.Object,registry,store); admin = new(adminGuard,factory,registry,reader);
        entitlement = new(new(registry,[Sample]),user.Object,tenant.Object,authentication.Object,new HttpContextAccessor(),authorization.Object,security.Object,reader,store,factory,access.Object,NullLogger<ExtensionPageEntitlement>.Instance);
        menus = new(factory,cache,NullLogger<MenuService>.Instance);
    }
    public async Task DisposeAsync() => await connection.DisposeAsync();
    MenuSyncService Sync(IExtensionPackageRegistry packages, string standardCode = "STANDARD")
    {
        var defs = new Mock<IMenuDefinitionService>(); defs.Setup(x => x.Validate()).Returns([]);
        defs.Setup(x => x.GetFlatByCode()).Returns(new Dictionary<string,MenuDefinitionNode> { [standardCode] = new() { Code = standardCode, Name = "Standard", Route = "/standard" } });
        return new(defs.Object,menus,factory,NullLogger<MenuSyncService>.Instance,packages);
    }
    async Task EnablePage()
    {
        var sync = await Sync(registry).SyncFromXmlAsync(); Assert.True(sync.Success,string.Join(";",sync.Errors));
        await admin.SetPackageApprovalAsync(Id,true,null); await admin.SetActivationAsync(Id,ExtensionPolicyScope.Company,true,null);
        await admin.SetPageBindingAsync(Id,Page,ExtensionPolicyScope.Company,true,null);
    }
    [Fact]
    public async Task Menu_sync_preserves_ownership_and_permissions_then_retires_without_deleting_history()
    {
        var first = await Sync(registry).SyncFromXmlAsync(); Assert.True(first.Success,string.Join(";", first.Errors)); Assert.Equal(2,first.InsertedCount);
        await using (var db = factory.CreateDbContext())
        {
            var menu = await db.Menus.SingleAsync(x => x.MenuCode == Code); var owner = Assert.Single(await db.AdExtensionMenuOwnerships.ToListAsync());
            Assert.Equal(menu.MenuId,owner.MenuId); Assert.Equal(Id,owner.ExtensionId); Assert.Equal(Page,owner.SourceDefinitionId);
            Assert.False(menu.AlwaysVisible); Assert.Equal(ExtensionPageRoute.For(Id,Page),menu.Route);
            Assert.Single(await db.MenuPermissions.Where(x => x.MenuId == menu.MenuId).ToListAsync());
        }
        var second = await Sync(registry).SyncFromXmlAsync(); Assert.True(second.Success,string.Join(";",second.Errors)); Assert.Equal(0,second.InsertedCount); Assert.Equal(0,second.DisabledCount);
        long beforeRetirement;
        await using (var db = factory.CreateDbContext()) { beforeRetirement = (await db.AdExtensionCacheStates.SingleAsync()).CacheVersion; Assert.Single(await db.AdExtensionOperationAudits.ToListAsync()); }
        Assert.Contains(await menus.GetActiveTreeAsync(),x => x.Code == Code);
        var retired = await Sync(new Registry()).SyncFromXmlAsync(); Assert.True(retired.Success,string.Join(";",retired.Errors)); Assert.Contains(Code,retired.DisabledMenuCodes);
        await using var verify = factory.CreateDbContext(); Assert.False((await verify.Menus.SingleAsync(x => x.MenuCode == Code)).IsActive);
        Assert.Single(await verify.AdExtensionMenuOwnerships.ToListAsync()); Assert.DoesNotContain(await menus.GetActiveTreeAsync(),x => x.Code == Code);
        Assert.Equal(beforeRetirement + 1, (await verify.AdExtensionCacheStates.SingleAsync()).CacheVersion);
        Assert.Equal(2, await verify.AdExtensionOperationAudits.CountAsync());
    }
    [Fact]
    public async Task Existing_unowned_namespaced_menu_and_standard_xml_collision_fail_closed()
    {
        await using (var db = factory.CreateDbContext()) { db.Menus.Add(new() { MenuCode=Code, MenuName="Unowned", Route="/wrong" }); await db.SaveChangesAsync(); }
        Assert.False((await Sync(registry).PreviewXmlSyncAsync()).Success); Assert.False((await Sync(registry).SyncFromXmlAsync()).Success);
        Assert.False((await Sync(new Registry(),Code).SyncFromXmlAsync()).Success);
        await using var verify = factory.CreateDbContext(); Assert.Equal("/wrong",(await verify.Menus.SingleAsync()).Route); Assert.Empty(await verify.AdExtensionMenuOwnerships.ToListAsync());
    }
    [Fact]
    public async Task Zero_package_standard_menu_sync_needs_no_Gate4_tables()
    {
        await using (var db=factory.CreateDbContext()) { await db.Database.ExecuteSqlRawAsync("DROP TABLE AdExtensionMenuOwnership;"); await db.Database.ExecuteSqlRawAsync("DROP TABLE AdCompanyPageBinding;"); }
        var result=await Sync(new Registry()).SyncFromXmlAsync(); Assert.True(result.Success,string.Join(";",result.Errors));
        Assert.Equal("STANDARD",Assert.Single(await menus.GetActiveTreeAsync()).Code);
    }
    [Fact]
    public async Task Page_requires_all_entitlements_for_admin_and_binding_isolation_and_revoke_is_fresh()
    {
        Assert.Null(await entitlement.ResolveAsync(Id,Page)); Assert.Null(await entitlement.ResolveAsync(Id,"forged"));
        await EnablePage(); Assert.NotNull(await entitlement.ResolveAsync(Id,Page));
        var sidebar = new NavigationService(menus,access.Object,extensionEntitlement:entitlement); Assert.Contains(await sidebar.GetSidebarAsync(),x=>x.Code==Code);
        var before=Assert.Single(await admin.GetPageBindingsAsync());
        await admin.SetPageBindingAsync(Id,Page,ExtensionPolicyScope.CurrentBranch,false,null);
        Assert.Null(await entitlement.ResolveAsync(Id,Page)); Assert.DoesNotContain(await sidebar.GetSidebarAsync(),x=>x.Code==Code);
        Assert.Contains(await menus.GetActiveTreeAsync(),x=>x.Code==Code); // process-wide source tree unchanged
        var branch=(await admin.GetPageBindingsAsync()).Single(x=>x.BranchScope=="MAIN");
        await admin.ResetPageBindingAsync(Id,Page,ExtensionPolicyScope.CurrentBranch,branch.RowVersion);
        Assert.NotNull(await entitlement.ResolveAsync(Id,Page));
        await Assert.ThrowsAsync<ExtensionConcurrencyException>(()=>admin.SetPageBindingAsync(Id,Page,ExtensionPolicyScope.Company,false,null));
        access.Setup(x=>x.CanAccessAsync(Code,It.IsAny<CancellationToken>())).ReturnsAsync(false); Assert.Null(await entitlement.ResolveAsync(Id,Page));
        access.Setup(x=>x.CanAccessAsync(Code,It.IsAny<CancellationToken>())).ReturnsAsync(true);
        adminGuard.Scope=new(){CompanyCode="COMPB",BranchCode="MAIN",UserId="USER"}; Assert.Null(await entitlement.ResolveAsync(Id,Page));
        adminGuard.Scope=new(){CompanyCode="COMPA",BranchCode="MAIN",UserId="USER"};
        Assert.Equal(before.RowVersion,(await admin.GetPageBindingsAsync()).Single().RowVersion);
        var package=Assert.Single((await reader.ReadAsync()).Packages); await admin.SetPackageApprovalAsync(Id,false,package.PackageRowVersion);
        Assert.Null(await entitlement.ResolveAsync(Id,Page));
    }
    [Fact]
    public async Task Forced_password_security_outage_retired_or_incompatible_binding_denies_before_render()
    {
        await EnablePage();
        user.SetupGet(x=>x.MustChangePassword).Returns(true); Assert.Null(await entitlement.ResolveAsync(Id,Page));
        user.SetupGet(x=>x.MustChangePassword).Returns(false); authorization.Setup(x=>x.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(),It.IsAny<object>(),ErpAuthPolicies.ErpAccess)).ReturnsAsync(AuthorizationResult.Failed());
        Assert.Null(await entitlement.ResolveAsync(Id,Page)); authorization.Setup(x=>x.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(),It.IsAny<object>(),ErpAuthPolicies.ErpAccess)).ReturnsAsync(AuthorizationResult.Success());
        security.Setup(x=>x.IsValidAsync(It.IsAny<ClaimsPrincipal>(),It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("Fixture outage")); Assert.Null(await entitlement.ResolveAsync(Id,Page));
        security.Setup(x=>x.IsValidAsync(It.IsAny<ClaimsPrincipal>(),It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await using(var db=factory.CreateDbContext()) { var row=await db.AdCompanyPageBindings.SingleAsync(); row.BehaviorVersion=99; await db.SaveChangesAsync(); }
        Assert.Null(await entitlement.ResolveAsync(Id,Page));
        await using(var db=factory.CreateDbContext()) { var row=await db.AdCompanyPageBindings.SingleAsync(); row.BehaviorVersion=1; await db.SaveChangesAsync(); }
        Assert.NotNull(await entitlement.ResolveAsync(Id,Page)); Assert.True((await Sync(new Registry()).SyncFromXmlAsync()).Success); Assert.Null(await entitlement.ResolveAsync(Id,Page));
    }
    [Fact]
    public void Trusted_page_descriptor_must_match_marked_non_routed_component_and_version()
    {
        Assert.Single(ExtensionPageCatalogue.Validate(Sample,[Definition]));
        Assert.Throws<InvalidOperationException>(()=>ExtensionPageCatalogue.Validate(Sample,[Definition with { BehaviorVersion=2 }]));
        Assert.Throws<InvalidOperationException>(()=>ExtensionPageCatalogue.Validate(Sample,[Definition with { ComponentType="System.String" }]));
        Assert.Throws<InvalidOperationException>(()=>ExtensionPageCatalogue.Validate(Sample,[Definition,Definition]));
        Assert.Throws<InvalidOperationException>(()=>ExtensionPageCatalogue.Validate(Sample,[Definition with { MenuCode="STANDARD" }]));
        var release=new ExtensionReleasePackage { ExtensionId=Id, PackageVersion="1.0.0", AssemblyName=Sample.GetName().Name!, AssemblyVersion=Sample.GetName().Version!.ToString(), AssemblySha256=Package.AssemblySha256, HostContractVersion=1, Pages=[Definition] };
        var path=Path.Combine(Path.GetTempPath(),"gate4-manifest-"+Guid.NewGuid().ToString("N")+".json");
        try { File.WriteAllText(path,JsonSerializer.Serialize(new ExtensionReleaseManifest { SchemaVersion=1,HostContractVersion=1,Packages=[release] },new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase}));
            var validated=ExtensionPackageRegistry.Create([Sample],[Id],path); Assert.Single(new ExtensionPageCatalogue(validated,[Sample]).Pages); }
        finally { File.Delete(path); }
    }
    [Fact]
    public async Task Guarded_route_outlet_does_not_construct_child_until_entitlement_succeeds()
    {
        var fake = new Mock<IExtensionPageEntitlement>(); fake.Setup(x=>x.ResolveAsync(Id,Page,It.IsAny<CancellationToken>())).ReturnsAsync((Type?)null);
        ProbeComponent.Loads=0;
        using var services=new ServiceCollection().AddLogging().AddSingleton(fake.Object).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        async Task<string> Render() => await renderer.Dispatcher.InvokeAsync(async()=>{
            var root=await renderer.RenderComponentAsync<ErpWeb.Components.ExtensionOutlet>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"ExtensionId",Id},{"PageId",Page}})); return root.ToHtmlString(); });
        Assert.Contains("unavailable",await Render()); Assert.Equal(0,ProbeComponent.Loads);
        fake.Setup(x=>x.ResolveAsync(Id,Page,It.IsAny<CancellationToken>())).ReturnsAsync(typeof(ProbeComponent));
        Assert.Contains("probe loaded",await Render()); Assert.Equal(1,ProbeComponent.Loads);
        fake.Setup(x=>x.ResolveAsync(Id,Page,It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("fixture outage"));
        Assert.Contains("unavailable",await Render()); Assert.Equal(1,ProbeComponent.Loads);
    }
    [Fact]
    public async Task Pending_async_authorization_renders_no_child_and_loads_only_after_success()
    {
        var pending = new TaskCompletionSource<Type?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Mock<IExtensionPageEntitlement>(); fake.Setup(x => x.ResolveAsync(Id,Page,It.IsAny<CancellationToken>())).Returns(pending.Task);
        ProbeComponent.Loads = 0;
        using var services=new ServiceCollection().AddLogging().AddSingleton(fake.Object).BuildServiceProvider();
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        var root=await renderer.Dispatcher.InvokeAsync(()=>renderer.BeginRenderingComponent<ErpWeb.Components.ExtensionOutlet>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"ExtensionId",Id},{"PageId",Page}})));
        Assert.Contains("Checking extension access",await renderer.Dispatcher.InvokeAsync(root.ToHtmlString)); Assert.Equal(0,ProbeComponent.Loads);
        pending.SetResult(typeof(ProbeComponent)); await root.QuiescenceTask;
        Assert.Contains("probe loaded",await renderer.Dispatcher.InvokeAsync(root.ToHtmlString)); Assert.Equal(1,ProbeComponent.Loads);
    }
    [Fact]
    public async Task Trusted_route_projection_overrides_stale_cache_without_mutation_and_denies_even_always_visible()
    {
        var source = new List<MenuNavItem> { new() { Code=Code,Name="Sample",Route="/stale",AlwaysVisible=true } };
        cache.Set(source); source.Clear();
        var shared = new Mock<IMenuService>(); shared.Setup(x=>x.GetActiveTreeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(cache.Get()!);
        var guard=new Mock<IExtensionMenuEntitlement>(); guard.Setup(x=>x.ResolveRouteAsync(Code,It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);
        var nav=new NavigationService(shared.Object,access.Object,extensionEntitlement:guard.Object);
        Assert.Empty(await nav.GetSidebarAsync());
        guard.Setup(x=>x.ResolveRouteAsync(Code,It.IsAny<CancellationToken>())).ReturnsAsync(ExtensionPageRoute.For(Id,Page));
        Assert.Equal(ExtensionPageRoute.For(Id,Page),Assert.Single(await nav.GetSidebarAsync()).Route);
        Assert.Equal("/stale",Assert.Single(cache.Get()!).Route);
    }
    public sealed class ProbeComponent : ComponentBase
    {
        public static int Loads;
        protected override void OnInitialized()=>Loads++;
        protected override void BuildRenderTree(RenderTreeBuilder b)=>b.AddContent(0,"probe loaded");
    }
}
