using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionGate4ASqlTests
{
    [LocalExtensionSqlFact]
    public async Task ExtensionGate4ASql_real_additive_upgrade_preserves_PAGE_and_enables_LIST_ENTRY()
    {
        await using var scratch = await ExtensionGate3SqlScratch.CreateAsync();
        // Simulate exact old Gate 4 constraint in the new, owned scratch catalog. No existing ERP database is used.
        await scratch.ExecuteAsync("ALTER TABLE dbo.AdCompanyPageBinding DROP CONSTRAINT CK_AdCompanyPageBinding_Kind; ALTER TABLE dbo.AdCompanyPageBinding WITH CHECK ADD CONSTRAINT CK_AdCompanyPageBinding_Kind CHECK(ScreenKind=N'PAGE');");
        await using (var db = scratch.CreateDbContext())
        {
            db.AdCompanyPageBindings.Add(new() { CompanyCode="DEMO", BranchScope="*", LogicalMenuCode="EXT_PROOF", ScreenKind="PAGE",
                ExtensionId="wincom.sample-group", PageId="support", BehaviorVersion=1, IsEnabled=false });
            await db.SaveChangesAsync();
        }
        var ddl = await File.ReadAllTextAsync(Path.Combine(ExtensionArchitectureBoundaryTests.Root(),"scripts","alter-extension-commercial-pages.sql"));
        await scratch.ExecuteAsync(ddl); await scratch.ExecuteAsync(ddl);
        await using (var db = scratch.CreateDbContext())
        {
            Assert.Equal("PAGE", (await db.AdCompanyPageBindings.SingleAsync()).ScreenKind);
            db.AdCompanyPageBindings.AddRange(
                new() { CompanyCode="DEMO", BranchScope="*", LogicalMenuCode="SA_SO", ScreenKind="LIST", ExtensionId="wincom.group-abc", PageId="so-comp-a-list", BehaviorVersion=1 },
                new() { CompanyCode="DEMO", BranchScope="*", LogicalMenuCode="SA_SO", ScreenKind="ENTRY", ExtensionId="wincom.group-abc", PageId="so-comp-a-entry", BehaviorVersion=1 });
            await db.SaveChangesAsync();
            Assert.Equal(3, await db.AdCompanyPageBindings.CountAsync());
        }
        var error = await Assert.ThrowsAsync<SqlException>(()=>scratch.ExecuteAsync("INSERT dbo.AdCompanyPageBinding(CompanyCode,BranchScope,LogicalMenuCode,ScreenKind,ExtensionId,PageId,BehaviorVersion,IsEnabled) VALUES(N'DEMO',N'*',N'PO_ORDER',N'INVALID',N'wincom.group-abc',N'proof',1,0);"));
        Assert.Equal(547,error.Number);
    }
}
