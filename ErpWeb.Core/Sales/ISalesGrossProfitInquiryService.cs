namespace ErpWeb.Core.Sales;

/// <summary>
/// Stage 5 gross-profit read model. COGS is resolved only from the exact valuation owner and
/// source line, with matched stock-return costs deducted from outbound costs. Lines with unresolved
/// COGS or invoice-linked note revenue remain visible but are excluded from final totals.
/// </summary>
public interface ISalesGrossProfitInquiryService
{
    Task<SalesGrossProfitInquiryPage> SearchAsync(
        SalesGrossProfitInquiryQuery? query = null,
        CancellationToken cancellationToken = default);
}

public sealed class SalesGrossProfitInquiryQuery
{
    // Dates filter the invoice date; currently posted linked notes are reflected in the result.
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    public string? InvoiceNo { get; set; }
    public string? CustomerCode { get; set; }
    public string? ItemCode { get; set; }
    public bool IncludeUnresolvedRows { get; set; } = true;
    public int Skip { get; set; }
    public int Take { get; set; } = 50;
}

public sealed class SalesGrossProfitInquiryPage
{
    public IReadOnlyList<SalesGrossProfitInquiryRow> Rows { get; init; } = [];
    public int TotalCount { get; init; }
    public SalesGrossProfitInquiryTotals Totals { get; init; } = new();
}

public sealed class SalesGrossProfitInquiryTotals
{
    public int ResolvedLineCount { get; init; }
    public int UnresolvedLineCount { get; init; }
    public decimal Qty { get; init; }
    /// <summary>Total for lines whose COGS and revenue are both resolved.</summary>
    public decimal NetSales { get; init; }
    public decimal Cogs { get; init; }
    public decimal GrossProfit { get; init; }
    public decimal? GrossMarginPercent { get; init; }
}

public sealed class SalesGrossProfitInquiryRow
{
    public string Invoice { get; init; } = string.Empty;
    public DateTime Date { get; init; }
    public string Customer { get; init; } = string.Empty;
    public string? CustomerName { get; init; }
    public int InvoiceLine { get; init; }
    public string Item { get; init; } = string.Empty;
    public decimal Qty { get; init; }
    /// <summary>Known invoice-line sales and attributable posted-note amounts. Check RevenueResolved before treating this as final.</summary>
    public decimal NetSales { get; init; }
    public decimal? Cogs { get; init; }
    public decimal? GrossProfit { get; init; }
    public decimal? GrossMarginPercent { get; init; }
    public string CogsOwnerType { get; init; } = string.Empty;
    public string CogsOwnerNo { get; init; } = string.Empty;
    public string? CogsOwnerLine { get; init; }
    public bool CogsResolved { get; init; }
    /// <summary>False when a posted invoice-linked note cannot be attributed to an exact invoice line.</summary>
    public bool RevenueResolved { get; init; } = true;
}
