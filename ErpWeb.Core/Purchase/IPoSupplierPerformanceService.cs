using ErpWeb.Core.Inventory;

namespace ErpWeb.Core.Purchase;

public enum PoSupplierPerformanceMode { BySupplier, ByItem }
public enum PoSupplierPerformanceOrigin { Standalone, PurchaseOrder, Rfq }
public enum PoSupplierPerformanceFileType { Excel, Pdf }
public enum PoSupplierPerformanceState { Available, NoData, NotApplicable, Restricted, Incomplete, Unavailable }

public enum PoSupplierPerformanceSection
{
    Delivery, Outstanding, Quality, Returns, SupplierProfile, LastOrderPrice, InvoicePrices,
    ListedPrices, PurchaseHistory, RfqOffers, Reliability, PurchaseFit
}

public enum PoSupplierPerformanceMetric
{
    DueLines, Otif, CompletedOnTime, InFull, StockBacklog, LateDays, QualityCases,
    CleanCases, QuantityAcceptance, ReturnDocuments, ReturnIncidence, InvoiceSamples, LatestPrice,
    PriorPrice, MinimumPrice, MaximumPrice, WeightedPrice, TwelveMonthLow, OrderPrice,
    ListedPrice, LandedTotal, ExpectedDate, Savings, Reliability, PurchaseFit, Exceptions, ComparableUnitPrice, PurchaseAmount
}

public sealed record PoSupplierPerformanceQuery
{
    public PoSupplierPerformanceMode Mode { get; init; }
    public PoSupplierPerformanceOrigin Origin { get; init; }
    public string? SupplierCode { get; init; }
    public string? ItemCode { get; init; }
    public DateTime? DateFrom { get; init; }
    public DateTime? DateTo { get; init; }
    public decimal? RequestedQty { get; init; }
    public string? RequestedUom { get; init; }
    public string? Currency { get; init; }
    public DateTime? RequiredDate { get; init; }
    public string? PreferredTerm { get; init; }
    public long? SourcingId { get; init; }
    public long? SourcingLineId { get; init; }
}

public sealed record PoSupplierPerformanceFigure(
    PoSupplierPerformanceMetric Metric, decimal? Value, string? Unit = null,
    int? Numerator = null, int? Denominator = null, DateTime? Date = null);

public sealed record PoSupplierPerformanceEvidence(
    string Key, string SupplierKey, string? ItemCode, DateTime? Date, string? DocumentType,
    string? DocumentNo, short? Release, short? Line, string? Note,
    IReadOnlyList<PoSupplierPerformanceMetric> Metrics)
{
    public bool CanNavigate { get; init; }
    public decimal? Quantity { get; init; }
    public string? Uom { get; init; }
    public decimal? Amount { get; init; }
    public string? Currency { get; init; }
    public decimal? StandardQuantity { get; init; }
    public string? StandardUom { get; init; }
    public decimal? UnitPrice { get; init; }
    public decimal? ExchangeRate { get; init; }
    public decimal? AdjustedLocalAmount { get; init; }
    public DateTime? ExpectedDate { get; init; }
    public DateTime? CompletedDate { get; init; }
    public string? Basis { get; init; }
    public DateTime? PeriodDate { get; init; }
    public string? TrendUnit { get; init; }
}

public sealed record PoSupplierPerformanceGradePart(string Name, int Weight, decimal Value, int SampleCount);

public sealed record PoSupplierPerformanceGrade(
    decimal? Score, string? Letter, string? Reason, IReadOnlyList<PoSupplierPerformanceGradePart> Components);

public sealed record PoSupplierPerformanceSectionSummary(
    PoSupplierPerformanceSection Section, PoSupplierPerformanceState State,
    IReadOnlyList<PoSupplierPerformanceFigure> Figures, int EvidenceCount, string? Note = null)
{
    public PoSupplierPerformanceGrade? Grade { get; init; }
}

public sealed record PoSupplierPerformanceCandidate(
    string Key, string? SupplierCode, string Name, IReadOnlyList<PoSupplierPerformanceSectionSummary> Sections);

public sealed record PoSupplierPerformanceTrend(
    string SupplierKey, PoSupplierPerformanceSection Section, DateTime Month,
    IReadOnlyList<PoSupplierPerformanceFigure> Figures);

public sealed record PoSupplierPerformanceSummary(
    PoSupplierPerformanceQuery Query, string Branch, DateTime BusinessDate, DateTimeOffset CapturedAt,
    IReadOnlyList<PoSupplierPerformanceCandidate> Suppliers, IReadOnlyList<PoSupplierPerformanceTrend> Trends,
    string EvidenceToken, IReadOnlyList<PoSupplierPerformanceSection> ExcelSections,
    IReadOnlyList<PoSupplierPerformanceSection> PdfSections)
{
    public PoSupplierPerformanceQuery? EffectiveScenario { get; init; }
}

public sealed record PoSupplierPerformancePage(int TotalCount, IReadOnlyList<PoSupplierPerformanceEvidence> Rows);

public sealed record PoSupplierPerformanceExportRequest(
    PoSupplierPerformanceQuery Query, string EvidenceToken, PoSupplierPerformanceFileType Format,
    IReadOnlyList<PoSupplierPerformanceSection> Sections);

public sealed record PoSupplierPerformanceExportSection(
    PoSupplierPerformanceSection Section, IReadOnlyList<PoSupplierPerformanceEvidence> Rows);

public sealed record PoSupplierPerformanceExportData(
    PoSupplierPerformanceSummary Summary, IReadOnlyList<PoSupplierPerformanceExportSection> Evidence);

public interface IPoSupplierPerformanceService
{
    Task<IvMasterOperationResult<PoSupplierPerformanceSummary>> GetSupplierAsync(
        PoSupplierPerformanceQuery query, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<PoSupplierPerformanceSummary>> CompareItemAsync(
        PoSupplierPerformanceQuery query, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<PoSupplierPerformancePage>> GetDetailsAsync(
        PoSupplierPerformanceQuery query, string evidenceToken, string supplierKey,
        PoSupplierPerformanceSection section, PoSupplierPerformanceMetric? metric, int skip, int take, DateTime? month = null,
        string? trendUnit = null, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<PoSupplierPerformanceExportData>> GetExportAsync(
        PoSupplierPerformanceExportRequest request, CancellationToken cancellationToken = default);

    Task<bool> RevalidateExportAsync(
        PoSupplierPerformanceExportRequest request, CancellationToken cancellationToken = default);
}
