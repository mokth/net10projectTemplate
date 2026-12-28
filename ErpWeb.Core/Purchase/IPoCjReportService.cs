namespace ErpWeb.Core.Purchase;

public sealed class PoCjQuotaFilter
{
    public string? SearchText { get; set; }
    public string? StatusFilter { get; set; }
    public string? ScheduleCode { get; set; }
    public string? CjNo { get; set; }
    public int Skip { get; set; }
    public int Take { get; set; } = 50;
}

public sealed class PoCjQuotaSummaryPage
{
    public int ActiveCertificates { get; init; }
    public int ExpiringWithin30Days { get; init; }
    public int LowQuotaLines { get; init; }
    public int OverReceivedLines { get; init; }
    public bool CanViewCost { get; init; }
    public int TotalCount { get; init; }
    public IReadOnlyList<PoCjQuotaLineRow> Rows { get; init; } = [];
}

public sealed class PoCjQuotaLineRow
{
    public string RowKey => $"{CjNo}|{RelNo}|{ICode}";
    public string CjNo { get; init; } = string.Empty;
    public int RelNo { get; init; }
    public string ScheduleCode { get; init; } = PoCjScheduleCodes.C1;
    public DateTime? CjDtFrom { get; init; }
    public DateTime? CjDtTo { get; init; }
    public bool IsActive { get; init; }
    public string ExpiryState { get; init; } = PoCjExpiryStates.Active;
    public int Line { get; init; }
    public string ICode { get; init; } = string.Empty;
    public string? IDesc { get; init; }
    public string? HsCode { get; init; }
    public string? ApprovedUom { get; init; }
    public decimal ApprovedStdQty { get; init; }
    public decimal PoCommittedStdQty { get; init; }
    public decimal GrnReceivedStdQty { get; init; }
    public decimal RemainingStdQty { get; init; }
    public decimal UsagePct { get; init; }
    public bool OverReceivedWarning => GrnReceivedStdQty > ApprovedStdQty;
    public int LinkedPoCount { get; init; }
}

public sealed class PoCjStatementFilter
{
    public string CjNo { get; set; } = string.Empty;
    public int RelNo { get; set; } = 1;
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    public IReadOnlyList<string>? ICodes { get; set; }
}

public sealed class PoCjStatementResult
{
    public string CompanyName { get; init; } = string.Empty;
    public string? CompanyRegNo { get; init; }
    public string? CompanySstNo { get; init; }
    public string CompanyAddress { get; init; } = string.Empty;
    public string CjNo { get; init; } = string.Empty;
    public int RelNo { get; init; }
    public string ScheduleCode { get; init; } = PoCjScheduleCodes.C1;
    public DateTime? CjDtFrom { get; init; }
    public DateTime? CjDtTo { get; init; }
    public DateTime PeriodFrom { get; init; }
    public DateTime PeriodTo { get; init; }
    public bool CanViewCost { get; init; }
    public string PreparedBy { get; init; } = string.Empty;
    public DateTime GeneratedAt { get; init; }
    public IReadOnlyList<PoCjJadualC01Row> JadualC01Rows { get; init; } = [];
    public IReadOnlyList<PoCjClassicCj5Row> ClassicCj5Rows { get; init; } = [];
}

/// <summary>
/// Official JKDM MySST <c>Laporan CJ(P) Jadual C-01</c> matrix row (Items 1, 2, 3 &amp; 4 of Schedule C).
/// </summary>
public sealed class PoCjJadualC01Row
{
    public int Bil { get; init; }
    public string ICode { get; init; } = string.Empty;
    public string IDesc { get; init; } = string.Empty;
    public string? HsCode { get; init; }
    public string Uom { get; init; } = string.Empty;
    public string SupplierName { get; init; } = string.Empty;
    public string? SupplierSstNo { get; init; }
    public decimal OpeningQty { get; init; }
    public decimal? OpeningValueRm { get; init; }
    public DateTime? PurchaseDate { get; init; }
    public string? PoNo { get; init; }
    public string? InvNo { get; init; }
    public string? DoNo { get; init; }
    public string? CustomsK1No { get; init; }
    public string PurchaseRefDisplay { get; init; } = string.Empty;
    public decimal PurchaseQty { get; init; }
    public decimal? PurchaseValueRm { get; init; }
    public decimal MfgTaxableQty { get; init; }
    public decimal? MfgTaxableValueRm { get; init; }
    public decimal MfgExemptQty { get; init; }
    public decimal? MfgExemptValueRm { get; init; }
    public decimal ScrapOrOtherQty { get; init; }
    public decimal? ScrapOrOtherValueRm { get; init; }
    public string? OtherUsageNote { get; init; }
    public decimal ClosingQty { get; init; }
    public decimal? ClosingValueRm { get; init; }
    public string ScheduleNote { get; init; } = string.Empty;
}

/// <summary>
/// Classic 12-column <c>Penyata Pembelian, Penggunaan Bahan Mentah / Komponen Bebas Dari Cukai Jualan (C.J.5)</c> row.
/// </summary>
public sealed class PoCjClassicCj5Row
{
    public int RowNo { get; init; }
    public DateTime? PurchaseDate { get; init; }
    public string ICode { get; init; } = string.Empty;
    public string IDesc { get; init; } = string.Empty;
    public string? HsCode { get; init; }
    public string Uom { get; init; } = string.Empty;
    public decimal ApprovedQty { get; init; }
    public string? SupplierCj5 { get; init; }
    public string? SupplierCj5a { get; init; }
    public string? DocAndK1Ref { get; init; }
    public decimal QtyCj5 { get; init; }
    public decimal QtyCj5a { get; init; }
    public decimal? UnitPriceRm { get; init; }
    public decimal? ValueRm { get; init; }
    public decimal RemainingCj5Balance { get; init; }
    public decimal MfgUsedQty { get; init; }
    public decimal OtherUsedQty { get; init; }
    public decimal StockBalanceQty { get; init; }
    public decimal ScrapQty { get; init; }
    public string? PoNo { get; init; }
}

public interface IPoCjReportService
{
    Task<PoCjOperationResult<IReadOnlyList<PoCjListRow>>> ListCertificatesForPickerAsync(
        CancellationToken cancellationToken = default);

    Task<PoCjOperationResult<PoCjQuotaSummaryPage>> GetQuotaSummaryAsync(
        PoCjQuotaFilter filter,
        CancellationToken cancellationToken = default);

    Task<PoCjOperationResult<byte[]>> ExportQuotaSummaryExcelAsync(
        PoCjQuotaFilter filter,
        CancellationToken cancellationToken = default);

    Task<PoCjOperationResult<PoCjStatementResult>> GetStatementAsync(
        PoCjStatementFilter filter,
        CancellationToken cancellationToken = default);

    Task<PoCjOperationResult<byte[]>> ExportJadualC01ExcelAsync(
        PoCjStatementFilter filter,
        CancellationToken cancellationToken = default);

    Task<PoCjOperationResult<byte[]>> ExportClassicCj5ExcelAsync(
        PoCjStatementFilter filter,
        CancellationToken cancellationToken = default);
}
