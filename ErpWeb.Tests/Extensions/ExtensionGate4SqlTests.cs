using System.Collections.Immutable;
using ErpWeb.Core.Menus;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionGate4SqlTests
{
    sealed class Registry(params InstalledExtensionPackage[] packages) : IExtensionPackageRegistry
    { public ImmutableArray<InstalledExtensionPackage> Packages { get; } = packages.ToImmutableArray(); }
    [LocalExtensionSqlFact]
    public async Task ExtensionGate4Sql_real_DDL_idempotence_menu_sync_ownership_and_retirement()
    {
        await using var scratch=await ExtensionGate3SqlScratch.CreateAsync();
        // Drop only the empty Gate 4 tables in the newly owned, disposable EF scratch catalog,
        // then create them through the exact manual deployment script twice.
        await scratch.ExecuteAsync("DROP TABLE dbo.AdCompanyPageBinding; DROP TABLE dbo.AdExtensionMenuOwnership;");
        var ddl=await File.ReadAllTextAsync(Path.Combine(ExtensionArchitectureBoundaryTests.Root(),"scripts","create-extension-pages.sql"));
        await scratch.ExecuteAsync(ddl); await scratch.ExecuteAsync(ddl);
        await using (var db=scratch.CreateDbContext())
        { db.Permissions.Add(new Permission { PermissionCode=PermissionCodes.Access, PermissionName="Access",PermissionType="MENU",IsActive=true }); await db.SaveChangesAsync(); }
        var page = new ExtensionPageDefinition("support","EXT_SAMPLE_SUPPORT","Sample",1,"ErpWeb.Extensions.SampleGroup.NoOpPanel");
        var package = new InstalledExtensionPackage("wincom.sample-group","1.0.0","Sample","1.0.0.0",new string('A',64),1) { Pages=[page] };
        var menus = new MenuService(scratch,new MenuCache(),NullLogger<MenuService>.Instance);
        var defs = new Mock<IMenuDefinitionService>(); defs.Setup(x=>x.Validate()).Returns([]); defs.Setup(x=>x.GetFlatByCode()).Returns(new Dictionary<string,MenuDefinitionNode>());
        MenuSyncService Sync(IExtensionPackageRegistry registry)=>new(defs.Object,menus,scratch,NullLogger<MenuSyncService>.Instance,registry);
        var first=await Sync(new Registry(package)).SyncFromXmlAsync(); Assert.True(first.Success,string.Join(";",first.Errors));
        var again=await Sync(new Registry(package)).SyncFromXmlAsync(); Assert.True(again.Success,string.Join(";",again.Errors)); Assert.Equal(0,again.InsertedCount);
        var retired=await Sync(new Registry()).SyncFromXmlAsync(); Assert.True(retired.Success,string.Join(";",retired.Errors)); Assert.Contains(page.MenuCode,retired.DisabledMenuCodes);
        await using var verify=scratch.CreateDbContext(); var owner=Assert.Single(await verify.AdExtensionMenuOwnerships.ToListAsync());
        Assert.Equal(package.ExtensionId,owner.ExtensionId); Assert.False((await verify.Menus.SingleAsync(x=>x.MenuId==owner.MenuId)).IsActive);
        Assert.Equal(2,(await verify.AdExtensionCacheStates.SingleAsync(x=>x.ScopeKey=="GLOBAL")).CacheVersion);
        Assert.Equal(2,await verify.AdExtensionOperationAudits.CountAsync()); Assert.Empty(await verify.AdCompanyPageBindings.ToListAsync());
    }
}
