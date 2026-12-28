using ErpWeb.Core.Inventory;

namespace ErpWeb.Core.Purchase;

public enum PoCjErrorKind
{
    None = 0,
    Validation,
    DuplicateKey,
    NotFound,
    Concurrency,
    Authorization,
    InUse,
    BusinessRule,
    Unexpected
}

public sealed class PoCjOperationResult<T>
{
    public bool Succeeded { get; init; }
    public PoCjErrorKind ErrorKind { get; init; }
    public string? ErrorMessage { get; init; }
    public T? Value { get; init; }
    public IReadOnlyDictionary<string, string> ValidationErrors { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static PoCjOperationResult<T> Ok(T value) =>
        new() { Succeeded = true, ErrorKind = PoCjErrorKind.None, Value = value };

    public static PoCjOperationResult<T> Fail(
        string message,
        PoCjErrorKind kind = PoCjErrorKind.BusinessRule,
        IReadOnlyDictionary<string, string>? errors = null) =>
        new()
        {
            Succeeded = false,
            ErrorKind = kind,
            ErrorMessage = message,
            ValidationErrors = errors ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        };
}

public sealed class PoCjSearchArgs
{
    public string? SearchText { get; set; }
    public string? StatusFilter { get; set; }
    public string? ScheduleCode { get; set; }
    public string? SortField { get; set; }
    public bool SortDescending { get; set; } = true;
    public int Skip { get; set; }
    public int Take { get; set; } = 20;
}

public sealed class PoCjListPage
{
    public IReadOnlyList<PoCjListRow> Rows { get; init; } = [];
    public int TotalCount { get; init; }
    public int ActiveCount { get; init; }
    public int ExpiringSoonCount { get; init; }
    public int LowQuotaCount { get; init; }
}

public sealed class PoCjListRow
{
    public string CompositeKey => PoCjRules.FormatCompositeKey(CjNo, RelNo);
    public string CjNo { get; init; } = string.Empty;
    public int RelNo { get; init; }
    public string ScheduleCode { get; init; } = PoCjScheduleCodes.C1;
    public DateTime? CjDtFrom { get; init; }
    public DateTime? CjDtTo { get; init; }
    public decimal CjOrderQty { get; init; }
    public decimal CjConsumedQty { get; init; }
    public decimal CjBalQty { get; init; }
    public decimal UsagePct { get; init; }
    public int ItemCount { get; init; }
    public bool IsActive { get; init; }
    public string ExpiryState { get; init; } = PoCjExpiryStates.Active;
    public string? Remark { get; init; }
    public byte[] RowVersion { get; init; } = [];
    public DateTime? CreatedDate { get; init; }
    public string? CreatedBy { get; init; }
    public DateTime? ModifiedDate { get; init; }
    public string? ModifiedBy { get; init; }
}

public sealed class PoCjDocument
{
    public string CjNo { get; set; } = string.Empty;
    public int RelNo { get; set; } = 1;
    public string ScheduleCode { get; set; } = PoCjScheduleCodes.C1;
    public DateTime? CjDtFrom { get; set; }
    public DateTime? CjDtTo { get; set; }
    public decimal CjOrderQty { get; set; }
    public decimal CjConsumedQty { get; set; }
    public decimal CjBalQty { get; set; }
    public bool IsActive { get; set; } = true;
    public string ExpiryState { get; set; } = PoCjExpiryStates.Active;
    public string? Remark { get; set; }
    public byte[] RowVersion { get; set; } = [];
    public DateTime? CreatedDate { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? ModifiedDate { get; set; }
    public string? ModifiedBy { get; set; }
    public bool CanEdit { get; set; }
    public bool CanDelete { get; set; }
    public List<PoCjLineDto> Lines { get; set; } = [];
}

public sealed class PoCjLineDto
{
    public int Line { get; set; }
    public string ICode { get; set; } = string.Empty;
    public string? IDesc { get; set; }
    public string? HsCode { get; set; }
    public string? ApprovedUom { get; set; }
    public decimal CjdOrderQty { get; set; }
    public decimal ConsumedStdQty { get; set; }
    public decimal CjdBalQty { get; set; }
    public int LinkedPoCount { get; set; }
}

public sealed class PoCjSaveRequest
{
    public string CjNo { get; set; } = string.Empty;
    public int RelNo { get; set; } = 1;
    public string ScheduleCode { get; set; } = PoCjScheduleCodes.C1;
    public DateTime? CjDtFrom { get; set; }
    public DateTime? CjDtTo { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Remark { get; set; }
    public byte[]? RowVersion { get; set; }
    public IReadOnlyList<PoCjLineSaveRequest> Lines { get; set; } = [];
}

public sealed class PoCjLineSaveRequest
{
    public int Line { get; set; }
    public string ICode { get; set; } = string.Empty;
    public string? IDesc { get; set; }
    public string? HsCode { get; set; }
    public decimal CjdOrderQty { get; set; }
}

public sealed class PoCjKeyToken
{
    public string CjNo { get; init; } = string.Empty;
    public int RelNo { get; init; } = 1;
    public byte[] RowVersion { get; init; } = [];
}

public sealed class PoCjLinkedPoRow
{
    public string PoNo { get; init; } = string.Empty;
    public short PoRelNo { get; init; }
    public short Line { get; init; }
    public DateTime? PoDate { get; init; }
    public string? VendCode { get; init; }
    public string? VendName { get; init; }
    public string Status { get; init; } = string.Empty;
    public string ICode { get; init; } = string.Empty;
    public decimal PoPurQty { get; init; }
    public string? PurchaseUom { get; init; }
    public decimal PoQty { get; init; }
    public string? StdUom { get; init; }
    public decimal RecvQty { get; init; }
    public decimal ConsumedStdQty { get; init; }
}

public sealed class PoCjForPoOption
{
    public string CompositeKey => PoCjRules.FormatCompositeKey(CjNo, RelNo);
    public string CjNo { get; init; } = string.Empty;
    public int RelNo { get; init; }
    public string ScheduleCode { get; init; } = PoCjScheduleCodes.C1;
    public DateTime? CjDtFrom { get; init; }
    public DateTime? CjDtTo { get; init; }
    public string? ApprovedUom { get; init; }
    public string? HsCode { get; init; }
    public decimal ApprovedStdQty { get; init; }
    public decimal ConsumedByOthersStdQty { get; init; }
    public decimal AvailableStdQty { get; init; }
    public bool IsHistorical { get; init; }

    public string DisplayText =>
        IsHistorical
            ? $"{CjNo} (R{RelNo}) · Historical"
            : $"{CjNo} (R{RelNo}) · {PoCjScheduleCodes.ShortLabelOf(ScheduleCode)} · Avail {AvailableStdQty:n2} {ApprovedUom} · Exp {CjDtTo:dd/MM/yyyy}";
}

public sealed class PoCjPoLineEligibility
{
    public bool IsApplicable { get; init; }
    public bool RequiresCj5 { get; init; }
    public string? StdUom { get; init; }
    public string? HsCode { get; init; }
    public string? DefaultZeroTaxGroupCode { get; init; }
    public string? AutoSelectedCjNo { get; init; }
    public int? AutoSelectedRelNo { get; init; }
    public IReadOnlyList<PoCjForPoOption> Certificates { get; init; } = [];
}

public interface IPoCjService
{
    Task<PoCjOperationResult<PoCjListPage>> SearchPagedAsync(
        PoCjSearchArgs args,
        CancellationToken cancellationToken = default);

    Task<PoCjOperationResult<PoCjDocument>> GetAsync(
        string cjNo,
        int relNo,
        CancellationToken cancellationToken = default);

    Task<PoCjOperationResult<IReadOnlyList<PoCjLinkedPoRow>>> GetLinkedPosAsync(
        string cjNo,
        int relNo,
        string? iCode = null,
        CancellationToken cancellationToken = default);

    Task<PoCjOperationResult<PoCjDocument>> SaveAsync(
        PoCjSaveRequest request,
        bool isNew,
        CancellationToken cancellationToken = default);

    Task<PoCjOperationResult<bool>> SetActiveAsync(
        IReadOnlyList<PoCjKeyToken> items,
        bool isActive,
        CancellationToken cancellationToken = default);

    Task<DeleteCheckResult> CanDeleteAsync(
        IReadOnlyList<(string CjNo, int RelNo)> keys,
        CancellationToken cancellationToken = default);

    Task<PoCjOperationResult<bool>> DeleteAsync(
        IReadOnlyList<PoCjKeyToken> items,
        CancellationToken cancellationToken = default);

    Task<PoCjOperationResult<byte[]>> ExportMasterExcelAsync(
        PoCjSearchArgs args,
        CancellationToken cancellationToken = default);

    Task<PoCjOperationResult<PoCjPoLineEligibility>> GetEligibleForPoLineAsync(
        string iCode,
        string? vendCode,
        DateTime poDate,
        (string PoNo, short PoRelNo)? excludePo = null,
        string? currentCjNo = null,
        int? currentCjRelNo = null,
        CancellationToken cancellationToken = default);
}
