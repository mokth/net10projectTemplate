namespace ErpWeb.Core.Purchase;

public interface IPoPriceBenchmarkService
{
    Task<PoItemPriceBenchmark> GetItemBenchmarkAsync(
        string menuCode,
        PoPriceBenchmarkRequest request,
        CancellationToken cancellationToken = default);

    Task<PoDocumentPriceBenchmarkSummary> EvaluatePoLinesAsync(
        string menuCode,
        string? vendorCode,
        string? currency,
        IReadOnlyList<PoLinePriceCheckInput> lines,
        DateTime? asOfDate = null,
        CancellationToken cancellationToken = default);
}

public sealed record PoPriceBenchmarkRequest
{
    public string ItemCode { get; init; } = string.Empty;
    public string? VendorCode { get; init; }
    public string? Currency { get; init; }
    public string? PurchaseUom { get; init; }
    public decimal PackSize { get; init; } = 1m;
    public string? StdUom { get; init; }
    public DateTime? AsOfDate { get; init; }
}

public sealed record PoLinePriceCheckInput
{
    public short LineNo { get; init; }
    public string? ItemCode { get; init; }
    public string? Description { get; init; }
    public decimal PurchaseQty { get; init; }
    public string? PurchaseUom { get; init; }
    public decimal PackSize { get; init; } = 1m;
    public decimal StdQty { get; init; }
    public string? StdUom { get; init; }
    public decimal UnitPrice { get; init; }
    public decimal NetAmount { get; init; }
    public string? PriceOverrideReason { get; init; }
}

public sealed record PoVendorAgreedPriceQuote
{
    public string VendorCode { get; init; } = string.Empty;
    public string? VendorPartNo { get; init; }
    public string? Currency { get; init; }
    public decimal UnitPrice { get; init; }
    public string? PurchaseUom { get; init; }
    public decimal PackSize { get; init; }
    public decimal? StdUnitPrice { get; init; }
    public int? LeadTimeDays { get; init; }
    public decimal QtyTolerancePct { get; init; }
    public decimal PriceTolerancePct { get; init; }
}

public sealed record PoHistoricalPricePoint
{
    public string DocNo { get; init; } = string.Empty;
    public DateTime DocDate { get; init; }
    public string VendorCode { get; init; } = string.Empty;
    public string? VendorName { get; init; }
    public decimal Qty { get; init; }
    public string? Uom { get; init; }
    public decimal? EffectiveStdQty { get; init; }
    public string? StdUom { get; init; }
    public string? Currency { get; init; }
    public decimal CurrRate { get; init; }
    public decimal GrossNetAmount { get; init; }
    public decimal CreditNoteNetAdjustment { get; init; }
    public decimal EffectiveNetAmount { get; init; }
    public bool HasCreditNoteAdjustment { get; init; }
    public decimal? NetUnitPrice { get; init; }
    public decimal? NetStdUnitPrice { get; init; }
    public decimal? LocalNetStdUnitPrice { get; init; }
}

public sealed record PoItemPriceBenchmark
{
    public string ItemCode { get; init; } = string.Empty;
    public bool CostHidden { get; init; }
    public PoVendorAgreedPriceQuote? AgreedVendorPrice { get; init; }
    public PoHistoricalPricePoint? LastPaidSameVendor { get; init; }
    public PoHistoricalPricePoint? LastPaidAnyVendor { get; init; }
    public PoHistoricalPricePoint? LowestPaidAnyVendor12M { get; init; }
}

public static class PoPriceReferenceSources
{
    public const string LastSameVendor = "LAST_SAME_VENDOR";
    public const string AgreedVendor = "AGREED_VENDOR";
    public const string LastAnyVendor = "LAST_ANY_VENDOR";
    public const string FirstBuy = "FIRST_BUY";
}

public sealed record PoLinePriceEvaluation
{
    public short LineNo { get; init; }
    public string ItemCode { get; init; } = string.Empty;
    public string? Description { get; init; }
    public decimal CandidatePurchaseQty { get; init; }
    public string? CandidatePurchaseUom { get; init; }
    public decimal CandidateStdQty { get; init; }
    public string? CandidateStdUom { get; init; }
    public decimal? CandidateStdUnitPrice { get; init; }
    public string? CandidateCurrency { get; init; }
    public string ReferenceSource { get; init; } = PoPriceReferenceSources.FirstBuy;
    public decimal? ReferenceStdUnitPrice { get; init; }
    public string? ReferenceCurrency { get; init; }
    public DateTime? ReferenceDate { get; init; }
    public string? ReferenceVendorCode { get; init; }
    public decimal? VariancePct { get; init; }
    public decimal? ExtraSpendDocCurrency { get; init; }
    public decimal PriceTolerancePct { get; init; }
    public bool ExceedsTolerance { get; init; }
    public decimal? AgreedStdUnitPrice { get; init; }
    public string? AgreedCurrency { get; init; }
    public decimal? Lowest12MLocalStdUnitPrice { get; init; }
    public string? Lowest12MVendorName { get; init; }
    public string? PriceOverrideReason { get; init; }
}

public sealed record PoDocumentPriceBenchmarkSummary
{
    public bool CostHidden { get; init; }
    public int EvaluatedLineCount { get; init; }
    public int AboveReferenceCount { get; init; }
    public int BelowReferenceCount { get; init; }
    public int ExceedsToleranceCount { get; init; }
    public int FirstBuyCount { get; init; }
    public decimal EstimatedExtraSpendDocCurrency { get; init; }
    public string? Currency { get; init; }
    public IReadOnlyList<PoLinePriceEvaluation> Lines { get; init; } = [];
}
