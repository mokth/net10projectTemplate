using ErpWeb.Core.Sales;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Tests.Extensions;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Tests.Sales.Transaction;

public partial class SaSoServiceTests
{
    [LocalExtensionSqlFact]
    public async Task ExtensionGate3Sql_SO_real_numbering_create_edit_revise_and_forced_rollback()
    {
        await using var scratch = await ExtensionGate3SqlScratch.CreateAsync();
        await SeedExtensionCommercialMastersAsync(scratch);
        var policy = new ExtensionGate3SqlPolicy(scratch);
        await policy.EnableAsync(ExtensionGate3SqlPolicy.SoRule);
        var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "SITE", userId: "user");
        var numbers = new Gate3RealNumbering(tenant);
        var sut = CreateSoSut(numbering: numbers, tenant: tenant, extensions: policy.Dispatcher, factory: scratch, dependencyFactory: scratch);
        var sequence = await scratch.SequenceAsync("SO");
        var rejected = await sut.SaveNewAsync(SoRequest(2m, 10m));
        Assert.False(rejected.Succeeded); Assert.Contains("Sales order reference required", rejected.ErrorMessage);
        policy.Dispatcher.AssertOne(ExtensionSaveOperation.SalesOrderCreate);
        Assert.Equal(0, numbers.Calls); Assert.Equal(sequence, await scratch.SequenceAsync("SO"));
        var valid = SoRequest(2m, 10m); valid.Ref1 = "  AGREED  ";
        numbers.FailAfterAllocation = true;
        var failed = await sut.SaveNewAsync(valid);
        Assert.False(failed.Succeeded); Assert.Equal(1, numbers.Calls); Assert.Equal(1, numbers.CompletedAllocations);
        policy.Dispatcher.AssertOne(ExtensionSaveOperation.SalesOrderCreate);
        Assert.Equal(sequence, await scratch.SequenceAsync("SO"));
        await using (var db = scratch.CreateDbContext()) Assert.Empty(await db.SaSos.ToListAsync());
        numbers.FailAfterAllocation = false;
        var saved = await sut.SaveNewAsync(valid); Assert.True(saved.Succeeded, saved.ErrorMessage);
        policy.Dispatcher.AssertOne(ExtensionSaveOperation.SalesOrderCreate);
        Assert.Equal(sequence + 1, await scratch.SequenceAsync("SO"));
        Assert.Equal("AGREED", saved.Document!.Ref1);
        var edit = SoRequest(3m, 10m, rowVersion: saved.Document.RowVersion, line: saved.Document.Lines[0].Line);
        edit.RevisionReason = "Gate 3 proof";
        var update = await sut.UpdateAsync(saved.SoNo!, edit); Assert.False(update.Succeeded);
        Assert.Contains("Sales order reference required", update.ErrorMessage); policy.Dispatcher.AssertOne(ExtensionSaveOperation.SalesOrderEdit);
        var revise = await sut.ReviseAsync(saved.SoNo!, edit); Assert.False(revise.Succeeded);
        Assert.Contains("Sales order reference required", revise.ErrorMessage); policy.Dispatcher.AssertOne(ExtensionSaveOperation.SalesOrderRevise);
        Assert.Equal(sequence + 1, await scratch.SequenceAsync("SO"));
        await using var verify = scratch.CreateDbContext();
        var order = Assert.Single(await verify.SaSos.Include(x => x.Details).ToListAsync());
        Assert.True(order.IsCurrent); Assert.Equal(1, order.CustRel); Assert.Equal("AGREED", order.Ref1);
        Assert.Equal(2m, Assert.Single(order.Details).OrderQty);
        Assert.Empty(await verify.StockPostings.ToListAsync()); Assert.Empty(await verify.IvBalLocs.ToListAsync()); Assert.Empty(await verify.WipItemBalLocs.ToListAsync());
    }
}
