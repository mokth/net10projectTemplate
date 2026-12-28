namespace ErpWeb.Core.Purchase;

public sealed record PoCjScheduleOption(string Code, string Label, string ShortLabel);

public static class PoCjScheduleCodes
{
    public const string C1 = "C1";
    public const string C2 = "C2";
    public const string C3 = "C3";
    public const string C4 = "C4";
    public const string LegacyCj5 = "CJ5";

    public static readonly IReadOnlyList<PoCjScheduleOption> Options =
    [
        new(C1, "C1 — Raw Material / Component / Packaging (Schedule C Item 1)", "Schedule C1"),
        new(C2, "C2 — Unfinished Taxable Goods (Schedule C Item 2)", "Schedule C2"),
        new(C3, "C3 — Person Acting on Behalf / CJ5A (Schedule C Item 3)", "Schedule C3 (CJ5A)"),
        new(C4, "C4 — Subcontracting Manufacturing (Schedule C Item 4)", "Schedule C4"),
        new(LegacyCj5, "CJ5 — Legacy Sales Tax Exemption", "Legacy CJ5")
    ];

    public static readonly IReadOnlySet<string> Allowed =
        new HashSet<string>(Options.Select(x => x.Code), StringComparer.OrdinalIgnoreCase);

    public static bool TryNormalize(string? value, out string normalized)
    {
        var candidate = (value ?? string.Empty).Trim().ToUpperInvariant();
        if (candidate.Length == 0)
        {
            normalized = C1;
            return true;
        }

        if (Allowed.Contains(candidate))
        {
            normalized = candidate;
            return true;
        }

        normalized = C1;
        return false;
    }

    public static string ShortLabelOf(string? code) =>
        Options.FirstOrDefault(x => string.Equals(x.Code, code?.Trim(), StringComparison.OrdinalIgnoreCase))?.ShortLabel
        ?? (string.IsNullOrWhiteSpace(code) ? "Schedule C1" : code.Trim().ToUpperInvariant());
}

public static class PoCjExpiryStates
{
    public const string Active = "ACTIVE";
    public const string Expiring = "EXPIRING";
    public const string LowQuota = "LOW_QUOTA";
    public const string Depleted = "DEPLETED";
    public const string Expired = "EXPIRED";
    public const string Inactive = "INACTIVE";
}

/// <summary>
/// Pure domain rules for Malaysia JKDM CJ5 / MySST Schedule C sales-tax exemption quota tracking.
/// </summary>
public static class PoCjRules
{
    public const int ExpiringSoonDays = 30;
    public const decimal LowQuotaRemainingRatio = 0.15m;

    public static string NormalizeCjNo(string? cjNo) =>
        (cjNo ?? string.Empty).Trim().ToUpperInvariant();

    public static bool ResolveRequiresCj5(
        bool stockCjItem,
        bool? vendorCjItem,
        bool isStockLine,
        bool isServiceLine,
        bool isOneTime)
    {
        if (!isStockLine || isServiceLine || isOneTime)
        {
            return false;
        }

        return vendorCjItem ?? stockCjItem;
    }

    /// <summary>
    /// Computes authoritative CJ5 / Schedule C consumed standard quantity (<c>StdUom</c>) for a PO line:
    /// <list type="bullet">
    /// <item><description><c>CANCELLED</c> POs (including superseded prior revisions) consume <c>0</c>.</description></item>
    /// <item><description><c>CLOSED</c> POs (both force-closed short-closes and naturally completed POs) consume <c>NetRecvStdQty</c>, releasing any unreceived short-closed balance.</description></item>
    /// <item><description>Active POs (<c>NEW</c>, <c>OPEN</c>, <c>RECEIVED</c>, etc.) consume <c>max(PoQty, NetRecvStdQty)</c>.</description></item>
    /// </list>
    /// </summary>
    public static decimal ComputeLineConsumedStdQty(
        string? poStatus,
        decimal poQty,
        decimal recvPurQty,
        decimal returnPurQty,
        decimal packSz)
    {
        if (string.Equals(poStatus, PoOrderStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
        {
            return 0m;
        }

        var factor = packSz > 0m ? packSz : 1m;
        var netRecvStd = Math.Max(0m, PoOrderCalc.RoundQty((recvPurQty - returnPurQty) * factor));
        var orderedStd = Math.Max(0m, PoOrderCalc.RoundQty(poQty));

        if (string.Equals(poStatus, PoOrderStatuses.Closed, StringComparison.OrdinalIgnoreCase))
        {
            return Math.Min(orderedStd, netRecvStd);
        }

        return orderedStd;
    }

    public static string EvaluateExpiryState(
        bool isActive,
        DateTime? dtFrom,
        DateTime? dtTo,
        decimal approvedQty,
        decimal remainingQty,
        DateTime today)
    {
        if (!isActive)
        {
            return PoCjExpiryStates.Inactive;
        }

        var d = today.Date;
        if (dtTo.HasValue && dtTo.Value.Date < d)
        {
            return PoCjExpiryStates.Expired;
        }

        if (approvedQty > 0m && remainingQty <= 0m)
        {
            return PoCjExpiryStates.Depleted;
        }

        if (dtTo.HasValue && (dtTo.Value.Date - d).TotalDays <= ExpiringSoonDays)
        {
            return PoCjExpiryStates.Expiring;
        }

        if (approvedQty > 0m && (remainingQty / approvedQty) < LowQuotaRemainingRatio)
        {
            return PoCjExpiryStates.LowQuota;
        }

        return PoCjExpiryStates.Active;
    }

    public static decimal ComputeUsagePercent(decimal approvedQty, decimal consumedQty)
    {
        if (approvedQty <= 0m)
        {
            return 0m;
        }

        return decimal.Round((consumedQty / approvedQty) * 100m, 1, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes a 3-month JKDM <c>Laporan CJ(P) Jadual C-01</c> quarterly reporting window
    /// anchored from the exemption certificate's effective start date.
    /// </summary>
    public static (DateTime Start, DateTime End) ComputeQuarterWindow(
        DateTime certStart,
        DateTime? certEnd,
        int quarter1Based)
    {
        var q = Math.Clamp(quarter1Based, 1, 8);
        var start = certStart.Date.AddMonths((q - 1) * 3);
        var end = start.AddMonths(3).AddDays(-1);
        if (certEnd.HasValue && end > certEnd.Value.Date)
        {
            end = certEnd.Value.Date < start ? start : certEnd.Value.Date;
        }

        return (start, end);
    }

    public static string FormatCompositeKey(string? cjNo, int? relNo)
    {
        var no = NormalizeCjNo(cjNo);
        if (no.Length == 0)
        {
            return string.Empty;
        }

        return $"{no}|{(relNo is > 0 ? relNo.Value : 1)}";
    }

    public static bool TryParseCompositeKey(string? compositeKey, out string cjNo, out int relNo)
    {
        cjNo = string.Empty;
        relNo = 1;
        if (string.IsNullOrWhiteSpace(compositeKey))
        {
            return false;
        }

        var trimmed = compositeKey.Trim();
        var idx = trimmed.LastIndexOf('|');
        if (idx <= 0)
        {
            cjNo = NormalizeCjNo(trimmed);
            return cjNo.Length > 0;
        }

        cjNo = NormalizeCjNo(trimmed[..idx]);
        if (!int.TryParse(trimmed[(idx + 1)..], out relNo) || relNo <= 0)
        {
            relNo = 1;
        }

        return cjNo.Length > 0;
    }
}
