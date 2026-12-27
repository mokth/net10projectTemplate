namespace ErpWeb.Core.Sales;

// ── Sales Price Realization & Override Leakage Analysis (Zero Cost Exposure) ──

public enum SaPriceAnalysisExportSection
{
    Items = 0,
    Salesmen = 1,
    Customers = 2,
    Sources = 3
}

public static class SaPriceAnalysisSourceFilters
{
    public const string CustomerItem = "CUSTOMER_ITEM";
    public const string CustomerPriceList = "CUSTOMER_PRICE_LIST";
    public const string CustomerGroupPriceList = "CUSTOMER_GROUP_PRICE_LIST";
    public const string ItemDefault = "ITEM_DEFAULT";
    public const string ManualOverride = "MANUAL_OVERRIDE";
    public const string ManualNoSystemSource = "MANUAL_NO_SOURCE";
}

public sealed class SaPriceAnalysisQuery
{
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    public string? ItemCode { get; set; }
    public string? ClassCode { get; set; }
    public string? Brand { get; set; }
    public string? CustCode { get; set; }
    public string? CustGroupCode { get; set; }
    public string? SalesmanCode { get; set; }
    public string? PricingSource { get; set; }
    public bool OverridesOnly { get; set; }
    public string? BranchCode { get; set; }
    public SaPriceAnalysisExportSection ExportSection { get; set; } = SaPriceAnalysisExportSection.Items;
}

public sealed class SaPriceAnalysisTotals
{
    public int TotalLines { get; init; }
    public int OverriddenLineCount { get; init; }
    public decimal OverrideRatePercent { get; init; }
    public int FocLineCount { get; init; }
    public decimal GrossBaseAmount { get; init; }
    public decimal NetBilledBaseAmount { get; init; }
    public decimal DiscountGiveawayBaseAmount { get; init; }
    public decimal DownwardOverrideGiveawayBaseAmount { get; init; }
    public decimal UpwardOverrideGainBaseAmount { get; init; }
}

public sealed class SaItemPriceRealizationRow
{
    public string ICode { get; init; } = string.Empty;
    public string? IDesc { get; init; }
    public string? ClassCode { get; init; }
    public string? Brand { get; init; }
    public string? StdUom { get; init; }
    public decimal? CurrentDefaultPricePerStdUom { get; init; }
    public decimal? RawDefaultPrice { get; init; }
    public string? RawDefaultUom { get; init; }
    public int InvoiceLineCount { get; init; }
    public int CustomerCount { get; init; }
    public decimal PaidStdQty { get; init; }
    public decimal FocStdQty { get; init; }
    public decimal NetBilledBaseAmount { get; init; }
    public decimal? MinPaidBaseUnitPrice { get; init; }
    public decimal? PaidAspBase { get; init; }
    public decimal? EffectiveAspBase { get; init; }
    public decimal? MaxPaidBaseUnitPrice { get; init; }
    public decimal? PriceSpreadPercent { get; init; }
    public decimal? RealizationVsDefaultPercent { get; init; }
    public decimal OverrideLinePercent { get; init; }
}

public sealed class SaPriceOverrideLeakageRow
{
    public string Key { get; init; } = string.Empty;
    public string? Name { get; init; }
    public int TotalLines { get; init; }
    public int OverriddenLines { get; init; }
    public decimal OverridePercent { get; init; }
    public decimal NetBilledBaseAmount { get; init; }
    public decimal DiscountGiveawayBaseAmount { get; init; }
    public decimal DownwardOverrideGiveawayBaseAmount { get; init; }
    public decimal UpwardOverrideGainBaseAmount { get; init; }
    public string? TopOverrideReason { get; init; }
}

public sealed class SaPricingSourceMixRow
{
    public string SourceKey { get; init; } = string.Empty;
    public string SourceLabel { get; init; } = string.Empty;
    public int LineCount { get; init; }
    public decimal LineSharePercent { get; init; }
    public decimal NetBilledBaseAmount { get; init; }
    public decimal AmountSharePercent { get; init; }
}

public sealed class SaPriceAnalysisResult
{
    public SaPriceAnalysisTotals Totals { get; init; } = new();
    public IReadOnlyList<SaItemPriceRealizationRow> Items { get; init; } = [];
    public IReadOnlyList<SaPriceOverrideLeakageRow> BySalesman { get; init; } = [];
    public IReadOnlyList<SaPriceOverrideLeakageRow> ByCustomer { get; init; } = [];
    public IReadOnlyList<SaPricingSourceMixRow> ByPricingSource { get; init; } = [];
}

// ── Sales Gross Profit & Low-Margin Exception Analysis (Gated by ACCESS + VIEW_PROFIT/VIEW_COST) ──

public enum SaGrossProfitExceptionMode
{
    All = 0,
    BelowCostOnly = 1,
    LowMarginOnly = 2,
    UnresolvedOnly = 3
}

public enum SaGrossProfitExportSection
{
    Lines = 0,
    Items = 1,
    Categories = 2,
    Customers = 3,
    Salesmen = 4,
    Projects = 5
}

public sealed class SaGrossProfitAnalysisQuery
{
    public const decimal DefaultLowMarginThresholdPercent = 15m;

    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    public string? InvoiceNo { get; set; }
    public string? CustCode { get; set; }
    public string? ItemCode { get; set; }
    public string? ClassCode { get; set; }
    public string? SalesmanCode { get; set; }
    public string? ProjId { get; set; }
    public bool OverridesOnly { get; set; }
    public SaGrossProfitExceptionMode ExceptionMode { get; set; } = SaGrossProfitExceptionMode.All;
    public decimal? LowMarginThresholdPercent { get; set; } = DefaultLowMarginThresholdPercent;
    public SaGrossProfitExportSection ExportSection { get; set; } = SaGrossProfitExportSection.Lines;
}

public sealed class SaGrossProfitAnalysisTotals
{
    public int ResolvedLineCount { get; init; }
    public int UnresolvedLineCount { get; init; }
    public int BelowCostLineCount { get; init; }
    public int LowMarginLineCount { get; init; }
    public decimal Qty { get; init; }
    public decimal NetSales { get; init; }
    public decimal Cogs { get; init; }
    public decimal GrossProfit { get; init; }
    public decimal? GrossMarginPercent { get; init; }
}

public sealed class SaGrossProfitLineRow
{
    public string Invoice { get; init; } = string.Empty;
    public DateTime Date { get; init; }
    public int InvoiceLine { get; init; }
    public string Customer { get; init; } = string.Empty;
    public string? CustomerName { get; init; }
    public string? SalesmanCode { get; init; }
    public string? ProjId { get; init; }
    public string Item { get; init; } = string.Empty;
    public string? ItemDescription { get; init; }
    public string? ClassCode { get; init; }
    public string? StdUom { get; init; }
    public decimal Qty { get; init; }
    public decimal NetSales { get; init; }
    public decimal? UnitNetSales { get; init; }
    public decimal? Cogs { get; init; }
    public decimal? UnitCogs { get; init; }
    public decimal? GrossProfit { get; init; }
    public decimal? GrossMarginPercent { get; init; }
    public string? PricingSource { get; init; }
    public bool HasPriceOverride { get; init; }
    public string? OverrideReason { get; init; }
    public string CogsOwnerType { get; init; } = string.Empty;
    public string CogsOwnerNo { get; init; } = string.Empty;
    public bool CogsResolved { get; init; }
    public bool RevenueResolved { get; init; }
    public bool IsFullyResolved => CogsResolved && RevenueResolved;
    public string MarginStatus { get; init; } = string.Empty;
}

public sealed class SaGrossProfitRollupRow
{
    public string Key { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? Uom { get; init; }
    public int ResolvedLineCount { get; init; }
    public int UnresolvedLineCount { get; init; }
    public int BelowCostLineCount { get; init; }
    public decimal Qty { get; init; }
    public decimal NetSales { get; init; }
    public decimal Cogs { get; init; }
    public decimal GrossProfit { get; init; }
    public decimal? GrossMarginPercent { get; init; }
}

public sealed class SaGrossProfitAnalysisResult
{
    public SaGrossProfitAnalysisTotals Totals { get; init; } = new();
    public IReadOnlyList<SaGrossProfitLineRow> Lines { get; init; } = [];
    public IReadOnlyList<SaGrossProfitRollupRow> ByItem { get; init; } = [];
    public IReadOnlyList<SaGrossProfitRollupRow> ByCategory { get; init; } = [];
    public IReadOnlyList<SaGrossProfitRollupRow> ByCustomer { get; init; } = [];
    public IReadOnlyList<SaGrossProfitRollupRow> BySalesman { get; init; } = [];
    public IReadOnlyList<SaGrossProfitRollupRow> ByProject { get; init; } = [];
}
