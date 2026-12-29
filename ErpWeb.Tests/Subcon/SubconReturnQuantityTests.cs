using ErpWeb.Core.Subcon;

namespace ErpWeb.Tests.Subcon;

[Trait(TestCategories.Name, TestCategories.Subcon)]
public sealed class SubconReturnQuantityTests
{
    [Fact]
    public void Changed_master_does_not_affect_historical_dispatch_ratio()
    {
        Assert.True(SubconReturnQuantity.TryValidateHistory(7m, 70m, 0m, 0m, 0m, 0, 0m, 0m, out var rem));
        Assert.True(SubconReturnQuantity.TryAllocate(rem, 4m, out var first, out rem));
        Assert.Equal(40m, first);
        Assert.True(SubconReturnQuantity.TryAllocate(rem, 3m, out var final, out rem));
        Assert.Equal(30m, final);
        Assert.Equal(new SubconReturnQuantity.Remaining(0m, 0m), rem);
        Assert.False(SubconReturnQuantity.TryValidateHistory(7m, 70m, 7m, 56m, 56m, 2, 0m, 0m, out _));
        Assert.False(SubconReturnQuantity.TryValidateHistory(7m, 70m, 4m, 32m, 32m, 1, 0m, 0m, out _));
    }

    [Fact]
    public void Repeating_ratio_splits_conserve_exact_residual()
    {
        Assert.True(SubconReturnQuantity.TryValidateHistory(3m, 1m, 0m, 0m, 0m, 0, 0m, 0m, out var rem));
        var expected = new[] { 0.3333m, 0.3334m, 0.3333m };
        decimal total = 0m;
        for (var i = 0; i < 3; i++)
        {
            Assert.True(SubconReturnQuantity.TryAllocate(rem, 1m, out var allocated, out rem));
            Assert.Equal(expected[i], allocated);
            total += allocated;
            Assert.True(SubconReturnQuantity.TryValidateHistory(3m, 1m, i + 1, total, total, i + 1, 0m, 0m, out var recomputed));
            Assert.Equal(rem, recomputed);
        }
    }

    [Fact]
    public void Large_scaled_values_use_exact_integer_arithmetic()
    {
        var rem = new SubconReturnQuantity.Remaining(99999999999999.9999m, 99999999999999.9999m);
        Assert.True(SubconReturnQuantity.TryAllocate(rem, 99999999999999.9998m, out var allocated, out rem));
        Assert.Equal(99999999999999.9998m, allocated);
        Assert.Equal(new SubconReturnQuantity.Remaining(0.0001m, 0.0001m), rem);
    }

    [Fact]
    public void Zero_rounded_partial_and_premature_base_exhaustion_are_blocked()
    {
        Assert.False(SubconReturnQuantity.TryAllocate(new(1m, 0.0001m), 0.1m, out _, out _));
        Assert.False(SubconReturnQuantity.TryAllocate(new(1m, 0.0001m), 0.9m, out _, out _));
        Assert.False(SubconReturnQuantity.TryAllocate(new(1m, 1m), 0.00001m, out _, out _));
        Assert.False(SubconReturnQuantity.TryAllocate(new(1m, 1m), 1.1m, out _, out _));
        Assert.True(SubconReturnQuantity.TryAllocate(new(1m, 0.0001m), 1m, out var baseQty, out _));
        Assert.Equal(0.0001m, baseQty);
    }

    [Fact]
    public void Reversed_middle_line_can_repost_original_rounded_quantity_without_stealing_final_residual()
    {
        Assert.True(SubconReturnQuantity.TryValidateHistory(3m, 1m, 2m, 0.6666m, 0.6666m, 2, 0m, 0m, out var rem));
        Assert.True(SubconReturnQuantity.TryApplyExact(rem, 1m, 0.3334m, out var next));
        Assert.Equal(new SubconReturnQuantity.Remaining(0m, 0m), next);
        Assert.False(SubconReturnQuantity.TryApplyExact(rem, 1m, 0.3333m, out _));
    }

    [Fact]
    public void Rejects_unexplained_allocation_and_consumption()
    {
        Assert.False(SubconReturnQuantity.TryValidateHistory(10m, 10m, 2m, 2m, 3m, 1, 0m, 0m, out _));
        Assert.False(SubconReturnQuantity.TryValidateHistory(10m, 10m, 2m, 2m, 2m, 1, 1m, 0m, out _));
    }
}
