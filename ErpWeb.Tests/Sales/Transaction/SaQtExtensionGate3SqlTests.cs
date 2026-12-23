using ErpWeb.Core.Sales;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Tests.Extensions;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Tests.Sales.Transaction;

public partial class SaQtServiceTests
{
    [LocalExtensionSqlFact]
    public async Task ExtensionGate3Sql_quotation_rejection_preserves_accepted_offer_and_success_keeps_frozen_money()
    {
        await using var scratch = await ExtensionGate3SqlScratch.CreateAsync();
        await SeedExtensionCommercialMastersAsync(scratch);
        var policy = new ExtensionGate3SqlPolicy(scratch);
        await policy.EnableAsync(ExtensionGate3SqlPolicy.SoRule);
        var numbers = new Gate3RealNumbering(InventoryTenantTestHelper.CreateTenantContext(location: "SITE"));
        var sut = CreateQtSut(extensions: policy.Dispatcher, numberingOverride: numbers, factory: scratch, dependencyFactory: scratch);
        var deniedOffer = await CreateAcceptedAsync(sut, qty: 2m, price: 13m);
        var sequence = await scratch.SequenceAsync("SO");
        policy.Dispatcher.Reset(); var callsBefore = numbers.Calls;
        var rejected = await sut.ConvertToSoAsync(Key(deniedOffer.Document!));
        Assert.False(rejected.Succeeded); Assert.Contains("Sales order reference required", rejected.ErrorMessage);
        policy.Dispatcher.AssertOne(ExtensionSaveOperation.QuotationImport);
        Assert.Equal(callsBefore, numbers.Calls); Assert.Equal(sequence, await scratch.SequenceAsync("SO"));
        await using (var db = scratch.CreateDbContext())
        {
            Assert.Empty(await db.SaSos.ToListAsync());
            var quote = Assert.Single(await db.SaQts.Include(x => x.Details).ToListAsync());
            Assert.Equal(SaQtStatuses.Accepted, quote.Status);
            Assert.Equal(0m, Assert.Single(quote.Details).ConvertedQty);
        }
        var request = QtRequest(2m, 13m); request.Ref1 = "APPROVED OFFER";
        var saved = await sut.SaveNewAsync(request); Assert.True(saved.Succeeded, saved.ErrorMessage);
        var sent = await sut.SendAsync(Key(saved.Document!)); Assert.True(sent.Succeeded, sent.ErrorMessage);
        var accepted = await sut.AcceptAsync(Key(sent.Document!)); Assert.True(accepted.Succeeded, accepted.ErrorMessage);
        policy.Dispatcher.Reset();
        var converted = await sut.ConvertToSoAsync(Key(accepted.Document!)); Assert.True(converted.Succeeded, converted.ErrorMessage);
        policy.Dispatcher.AssertOne(ExtensionSaveOperation.QuotationImport);
        Assert.Equal(sequence + 1, await scratch.SequenceAsync("SO"));
        await using var verify = scratch.CreateDbContext();
        var order = Assert.Single(await verify.SaSos.Include(x => x.Details).ToListAsync());
        var offer = await verify.SaQts.Include(x => x.Details).SingleAsync(x => x.QtNo == accepted.Document!.QtNo);
        Assert.Equal(offer.TotAmnt, order.TotAmnt); Assert.Equal("APPROVED OFFER", order.Ref1);
        Assert.Equal(13m, Assert.Single(order.Details).UnitPrice); Assert.Equal(2m, Assert.Single(order.Details).OrderQty);
        Assert.Equal(2m, Assert.Single(offer.Details).ConvertedQty);
        Assert.Empty(await verify.StockPostings.ToListAsync()); Assert.Empty(await verify.IvBalLocs.ToListAsync());
    }
}
