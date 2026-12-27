using ErpWeb.Core.Inventory;

namespace ErpWeb.Core.Sales;

/// <summary>
/// Sales-analysis Phase 1: read-only aggregate inquiries over posted invoices, company-wide sales-rep
/// targets and quotation conversion.
/// <para>
/// Deliberately separate from the document list services: those exist to page documents for an
/// operator, these return aggregate DTOs for a decision-maker. Nothing here writes to the transactional
/// sales tables. CSV export must call these same methods so an exported file can never disagree with
/// the grid on screen (R9).
/// </para>
/// </summary>
public interface ISaSalesAnalysisService
{
    /// <summary>
    /// Period sales grouped by one dimension, plus the period KPI chips. Facts are POSTED invoices;
    /// the Source dimension joins the live customer master and is labelled current attribution (R5).
    /// </summary>
    Task<IvMasterOperationResult<SaSalesSummaryResult>> GetSalesSummaryAsync(
        SaSalesAnalysisQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Company-wide target vs actual per sales rep. Targets are monthly and never prorated; a rep with
    /// sales but no target still appears (target 0, attainment N/A), and so does a rep with a target and
    /// no sales (actual 0).
    /// </summary>
    Task<IvMasterOperationResult<IReadOnlyList<SaSalesRepAttainmentRow>>> GetSalesRepAttainmentAsync(
        SaSalesAnalysisQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Quotation conversion buckets, win rate and lost-reason rollup for CURRENT revisions only.
    /// </summary>
    Task<IvMasterOperationResult<SaQtConversionResult>> GetQtConversionAsync(
        SaSalesAnalysisQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sales detail by item / category / warehouse over POSTED invoice lines (plan-salesReportsAndInquiries
    /// Phase 2). Every aggregation stays server-side (<c>GROUP BY</c>) and the caller's menu is the grant,
    /// so each of the three screens carries its own ACCESS right. Item and warehouse read the invoice
    /// line's own columns; category joins the live item master on <c>(CompanyCode, ICode)</c>.
    /// </summary>
    Task<IvMasterOperationResult<IReadOnlyList<SaSalesDetailRow>>> GetSalesDetailAsync(
        string menuCode,
        SaSalesAnalysisQuery query,
        SaSalesDetailDimension dimension,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sales Price Realization, Price Spread &amp; Override Leakage Analysis over POSTED invoice lines.
    /// Compares realized base-currency selling prices against system-resolved and item-default prices
    /// with zero product-cost exposure (safe for Marketing and Sales Managers).
    /// </summary>
    Task<IvMasterOperationResult<SaPriceAnalysisResult>> GetPriceAnalysisAsync(
        SaPriceAnalysisQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sales Gross Profit &amp; Margin Exception Analysis over sealed valuation facts and linked posted
    /// CN/DN adjustments. Strictly gated by branch scope + <c>SA_GROSS_PROFIT</c> <c>ACCESS</c> +
    /// (<c>VIEW_PROFIT</c> or <c>VIEW_COST</c>).
    /// </summary>
    Task<IvMasterOperationResult<SaGrossProfitAnalysisResult>> GetGrossProfitAnalysisAsync(
        SaGrossProfitAnalysisQuery query,
        CancellationToken cancellationToken = default);
}
