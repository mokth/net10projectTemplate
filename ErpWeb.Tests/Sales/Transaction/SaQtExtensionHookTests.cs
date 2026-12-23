using ErpWeb.Core.Sales;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Tests.Extensions;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Tests.Sales.Transaction;

public partial class SaQtServiceTests
{
    [Fact]
    public async Task Extension_quote_pins_in_parent_before_transaction_and_rejection_preserves_accepted_offer()
    {
        var accepted = await CreateAcceptedAsync(CreateQtSut(), qty: 2m, price: 13m);
        var factory = new SaveHookFactory(_factory); var numbers = new SaveHookNumbering();
        var hook = new SaveHookDispatcher { OnPin = () => Assert.Equal(0, factory.Calls),
            OnValidate = () => Assert.NotNull(factory.Last!.Database.CurrentTransaction) };
        var result = await CreateQtSut(extensions: hook, numberingOverride: numbers, factory: factory).ConvertToSoAsync(Key(accepted.Document!));
        Assert.False(result.Succeeded); Assert.Contains("Fixture server validation", result.ErrorMessage);
        Assert.Equal(1, hook.Pins); Assert.Equal(1, hook.Validations); Assert.Equal(0, numbers.Calls);
        Assert.Equal(ExtensionSaveOperation.QuotationImport, hook.Scope!.Operation);
        await using var db = _factory.CreateDbContext();
        Assert.Empty(await db.SaSos.ToListAsync());
        var quote = await db.SaQts.Include(x => x.Details).SingleAsync();
        Assert.Equal(SaQtStatuses.Accepted, quote.Status); Assert.Equal(0m, Assert.Single(quote.Details).ConvertedQty);
    }

    [Fact]
    public async Task Extension_quote_success_keeps_frozen_money_and_runs_once()
    {
        var accepted = await CreateAcceptedAsync(CreateQtSut(), qty: 2m, price: 13m);
        var hook = new SaveHookDispatcher { Reject = false };
        var result = await CreateQtSut(extensions: hook).ConvertToSoAsync(Key(accepted.Document!));
        Assert.True(result.Succeeded, result.ErrorMessage); Assert.Equal(1, hook.Pins); Assert.Equal(1, hook.Validations);
        await using var db = _factory.CreateDbContext();
        var order = await db.SaSos.Include(x => x.Details).SingleAsync();
        var quote = await db.SaQts.SingleAsync(); Assert.Equal(quote.TotAmnt, order.TotAmnt);
        Assert.Equal(13m, Assert.Single(order.Details).UnitPrice); Assert.Equal(2m, Assert.Single(order.Details).OrderQty);
    }
}
