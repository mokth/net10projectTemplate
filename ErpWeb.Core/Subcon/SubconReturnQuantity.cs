using System.Numerics;

namespace ErpWeb.Core.Subcon;

/// <summary>Exact entered/base quantity allocation using dispatch posting evidence only.
/// No dependency on UOM master, inventory balances or costing.</summary>
internal static class SubconReturnQuantity
{
    private const decimal MaxQty = 99999999999999.9999m;
    private const decimal Unit = 10000m;

    internal readonly record struct Remaining(decimal Entered, decimal Base);

    internal static bool IsValidQty(decimal qty) =>
        qty >= 0m && qty <= MaxQty && qty == decimal.Round(qty, 4, MidpointRounding.AwayFromZero);

    internal static bool TryValidateHistory(decimal originalEntered, decimal originalBase,
        decimal postedEntered, decimal postedBase, decimal allocatedReturnedBase, int postedLineCount,
        decimal consumedBase, decimal scrapBase, out Remaining remaining)
    {
        remaining = default;
        if (!IsValidQty(originalEntered) || !IsValidQty(originalBase) ||
            !IsValidQty(postedEntered) || !IsValidQty(postedBase) ||
            originalEntered <= 0m || originalBase <= 0m || postedLineCount < 0 ||
            postedEntered > originalEntered || postedBase > originalBase ||
            postedBase != allocatedReturnedBase || consumedBase != 0m || scrapBase != 0m ||
            (postedLineCount == 0 && (postedEntered != 0m || postedBase != 0m)) ||
            (postedLineCount > 0 && (postedEntered <= 0m || postedBase <= 0m)))
            return false;

        var e = ToUnits(originalEntered);
        var b = ToUnits(originalBase);
        var expected = DivideRounded(b * ToUnits(postedEntered), e);
        var tolerance = b % e == BigInteger.Zero ? BigInteger.Zero : new BigInteger(postedLineCount);
        if (BigInteger.Abs(ToUnits(postedBase) - expected) > tolerance)
            return false;
        remaining = new(originalEntered - postedEntered, originalBase - postedBase);
        return (remaining.Entered == 0m && remaining.Base == 0m) ||
               (remaining.Entered > 0m && remaining.Base > 0m);
    }

    internal static bool TryAllocate(Remaining remaining, decimal entered, out decimal baseQty, out Remaining next)
    {
        baseQty = 0m;
        next = remaining;
        if (!IsValidQty(remaining.Entered) || !IsValidQty(remaining.Base) ||
            !IsValidQty(entered) || entered <= 0m || remaining.Entered <= 0m ||
            remaining.Base <= 0m || entered > remaining.Entered)
            return false;

        var baseUnits = entered == remaining.Entered
            ? ToUnits(remaining.Base)
            : DivideRounded(ToUnits(remaining.Base) * ToUnits(entered), ToUnits(remaining.Entered));
        var allocated = (decimal)baseUnits / Unit;
        if (!TryApplyExact(remaining, entered, allocated, out next))
            return false;
        baseQty = allocated;
        return true;
    }

    // Repost only: apply the already-sealed quantity, never silently re-round it.
    internal static bool TryApplyExact(Remaining remaining, decimal entered, decimal baseQty, out Remaining next)
    {
        next = remaining;
        if (!IsValidQty(remaining.Entered) || !IsValidQty(remaining.Base) ||
            !IsValidQty(entered) || !IsValidQty(baseQty) ||
            entered <= 0m || baseQty <= 0m || entered > remaining.Entered || baseQty > remaining.Base)
            return false;
        var newEntered = remaining.Entered - entered;
        var newBase = remaining.Base - baseQty;
        if (!((newEntered == 0m && newBase == 0m) || (newEntered > 0m && newBase > 0m)))
            return false;
        next = new(newEntered, newBase);
        return true;
    }

    private static BigInteger ToUnits(decimal qty) => new(qty * Unit);

    private static BigInteger DivideRounded(BigInteger numerator, BigInteger denominator)
    {
        var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
        return 2 * remainder >= denominator ? quotient + BigInteger.One : quotient;
    }
}
