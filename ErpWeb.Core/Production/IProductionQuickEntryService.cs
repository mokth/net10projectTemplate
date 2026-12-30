using ErpWeb.Core.Inventory;

namespace ErpWeb.Core.Production;

public interface IProductionQuickEntryService
{
    Task<IvMasterOperationResult<ProductionQuickEntryCapabilities>> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<QuickEntryWorkingDraftDto?>> GetWorkingDraftAsync(
        string draftKind, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<QuickEntryWorkingDraftDto>> SaveWorkingDraftAsync(
        string draftKind, string payloadJson, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<bool>> AbandonWorkingDraftAsync(
        string draftKind, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<IReadOnlyList<QuickEntryDuplicateWarning>>> CheckDailyDuplicateWarningsAsync(
        IReadOnlyList<QuickEntryDailyDuplicateCheckRow> rows, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<QuickEntryBatchResult>> ExecuteDailyOutputBatchAsync(
        QuickEntryDailyBatchRequest request, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<QuickEntryBatchResult>> ExecuteFgReceiptBatchAsync(
        QuickEntryFgBatchRequest request, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<QuickEntryPrepareFgResult>> PrepareFgSourcesForWorkOrdersAsync(
        IReadOnlyList<long> workOrderIds, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<QuickEntryBatchPage>> SearchBatchesAsync(
        QuickEntryBatchQuery query, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<QuickEntryBatchResult>> GetBatchAsync(
        long batchId, bool refreshAuthoritativeState = true, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<QuickEntryActionResult>> ReconcileActionAsync(
        long actionId, CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<QuickEntryBatchResult>> RetryBatchActionsAsync(
        QuickEntryRetryRequest request, CancellationToken cancellationToken = default);
}

public sealed class ProductionQuickEntryCapabilities
{
    public bool FeatureEnabled { get; init; }
    public bool CanAccessQuickEntry { get; init; }
    public bool CanSuperviseBranch { get; init; }
    public bool CanDailyAccess { get; init; }
    public bool CanDailyAdd { get; init; }
    public bool CanDailyEdit { get; init; }
    public bool CanDailyPost { get; init; }
    public bool CanFgAccess { get; init; }
    public bool CanFgAdd { get; init; }
    public bool CanFgEdit { get; init; }
    public bool CanFgPost { get; init; }
    public bool DailyQaGateBlocked { get; init; }
    public string? DailyQaGateMessage { get; init; }
    public bool FgQaGateBlocked { get; init; }
    public string? FgQaGateMessage { get; init; }
    public DateTime DefaultBusinessDate { get; init; }
    public int MaxActionsPerBatch { get; init; } = 100;
    public int MaxLinesPerFgReceipt { get; init; } = 200;
}

public sealed record QuickEntryWorkingDraftDto(
    string DraftKind,
    string PayloadJson,
    DateTime UpdatedDate);

public sealed record QuickEntryDailyDuplicateCheckRow(
    Guid ClientRowKey,
    long WorkOrderOperationId,
    DateTime ProductionDate);

public sealed record QuickEntryDuplicateWarning(
    Guid ClientRowKey,
    long WorkOrderOperationId,
    long ExistingOutputId,
    string ExistingDocumentNo,
    string ExistingStatus,
    DateTime ProductionDate,
    decimal GoodQty,
    decimal ScrapQty,
    decimal RejectQty,
    decimal HoldQty,
    string? ActualMachineCode);

public sealed class QuickEntryDailyBatchRequest
{
    public string RequestedMode { get; set; } = ErpWeb.Model.Entities.Production.ProductionQuickEntryModes.SaveOnly;
    public DateTime SessionEffectiveDate { get; set; }
    public string? ShiftCode { get; set; }
    public string? WorkCentreCode { get; set; }
    public string? DefaultOperatorCode { get; set; }
    public List<QuickEntryDailyRowCommand> Rows { get; set; } = [];
}

public sealed class QuickEntryDailyRowCommand
{
    public Guid ClientRowKey { get; set; } = Guid.NewGuid();
    public Guid CreateRequestId { get; set; } = Guid.NewGuid();
    public long WorkOrderId { get; set; }
    public string WorkOrderNo { get; set; } = string.Empty;
    public long WorkOrderOperationId { get; set; }
    public string OperationCode { get; set; } = string.Empty;
    public string WorkCentreCode { get; set; } = string.Empty;
    public int StageSequence { get; set; }
    public int ProcessSequence { get; set; }
    public DateTime ProductionDate { get; set; }
    public string? ShiftCode { get; set; }
    public string? ActualMachineCode { get; set; }
    public string? OperatorCode { get; set; }
    public decimal GoodQty { get; set; }
    public decimal ScrapQty { get; set; }
    public decimal RejectQty { get; set; }
    public decimal HoldQty { get; set; }
    public string OutputLotNo { get; set; } = string.Empty;
    /// <summary>True when operator intentionally uses server-side standard consumption (Materials submitted as empty).</summary>
    public bool UseStandardMaterials { get; set; } = true;
    public List<ProductionOutputMaterialInput> Materials { get; set; } = [];
    /// <summary>Populated only when updating/posting an already saved NEW draft from the same session.</summary>
    public long? ExistingOutputId { get; set; }
    public byte[]? ExpectedRowVersion { get; set; }
    public int? ExpectedDocumentRevision { get; set; }
    public bool EditedAfterSave { get; set; }
}

public sealed class QuickEntryFgBatchRequest
{
    public string RequestedMode { get; set; } = ErpWeb.Model.Entities.Production.ProductionQuickEntryModes.SaveOnly;
    public DateTime EffectiveDate { get; set; }
    public string? DefaultWarehouseCode { get; set; }
    public string? DefaultLocationCode { get; set; }
    public string? RefNo { get; set; }
    public string? Remarks { get; set; }
    /// <summary>Must be explicitly confirmed by the warehouse operator before posting physical receipt.</summary>
    public bool OperatorConfirmedPhysicalHandover { get; set; }
    public List<QuickEntryFgLineCommand> Lines { get; set; } = [];
}

public sealed class QuickEntryFgLineCommand
{
    public Guid ClientRowKey { get; set; } = Guid.NewGuid();
    public long WorkOrderId { get; set; }
    public string WorkOrderNo { get; set; } = string.Empty;
    public long ProductionBalLotId { get; set; }
    public decimal Quantity { get; set; }
    public string Warehouse { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public string? LotNo { get; set; }
    public DateTime? ExpiryDate { get; set; }
    /// <summary>Optional explicit override per line group; otherwise batch header EffectiveDate is used.</summary>
    public DateTime? EffectiveDate { get; set; }
    public string? RefNo { get; set; }
    public string? Remarks { get; set; }
}

public sealed class QuickEntryPrepareFgResult
{
    public string HeadingLabel { get; init; } = "Available final production lots for these WOs";
    public bool FgQaGateBlocked { get; init; }
    public string? FgQaGateMessage { get; init; }
    public IReadOnlyList<QuickEntryFgSourceItem> Sources { get; init; } = [];
}

public sealed record QuickEntryFgSourceItem(
    long ProductionBalLotId,
    long WorkOrderId,
    string WorkOrderNo,
    string ItemCode,
    string SourceLot,
    string SourceUom,
    decimal AvailableQty,
    string? WorkCentre,
    string? Process,
    bool LotControl,
    bool IsSourceCostReady,
    string ReadinessStatusLabel,
    string? ReadinessDetail);

public sealed class QuickEntryBatchQuery
{
    public string? BatchKind { get; set; }
    public string? Status { get; set; }
    public bool IncludeBranchBatches { get; set; }
    public int Skip { get; set; }
    public int Take { get; set; } = 25;
}

public sealed record QuickEntryBatchPage(
    IReadOnlyList<QuickEntryBatchSummary> Rows,
    int TotalCount);

public sealed record QuickEntryBatchSummary(
    long BatchId,
    string BatchKey,
    string BatchKind,
    string Status,
    string RequestedMode,
    DateTime EffectiveDate,
    string? ShiftCode,
    string? WorkCentreCode,
    int TotalActions,
    int SavedCount,
    int PostedCount,
    int BlockedCount,
    int UnknownCount,
    DateTime CreatedDate,
    string CreatedBy);

public sealed class QuickEntryRetryRequest
{
    public long BatchId { get; set; }
    public IReadOnlyList<long>? ActionIds { get; set; }
    /// <summary>When true, also attempt posting for eligible DRAFT_SAVED actions.</summary>
    public bool PostAfterSave { get; set; }
    /// <summary>Required when posting FG receipts during retry.</summary>
    public bool OperatorConfirmedPhysicalHandover { get; set; }
}

public sealed class QuickEntryBatchResult
{
    public long BatchId { get; init; }
    public string BatchKey { get; init; } = string.Empty;
    public string BatchKind { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string RequestedMode { get; init; } = string.Empty;
    public DateTime EffectiveDate { get; init; }
    public string? ShiftCode { get; init; }
    public string? WorkCentreCode { get; init; }
    public int TotalActions { get; init; }
    public int SavedCount { get; init; }
    public int PostedCount { get; init; }
    public int BlockedCount { get; init; }
    public int UnknownCount { get; init; }
    public DateTime CreatedDate { get; init; }
    public string CreatedBy { get; init; } = string.Empty;
    public IReadOnlyList<QuickEntryActionResult> Actions { get; init; } = [];
    public IReadOnlyList<long> PostedFinalFgWorkOrderIds { get; init; } = [];
}

public sealed class QuickEntryActionResult
{
    public long ActionId { get; init; }
    public string ActionKey { get; init; } = string.Empty;
    public string ClientRowKey { get; init; } = string.Empty;
    public int SequenceNo { get; init; }
    public string DocumentKind { get; init; } = string.Empty;
    public string? GroupKey { get; init; }
    public int ChunkIndex { get; init; }
    public long WorkOrderId { get; init; }
    public string WorkOrderNo { get; init; } = string.Empty;
    public long? WorkOrderOperationId { get; init; }
    public string? OperationCode { get; init; }
    public string? PlannedMachineCode { get; init; }
    public string? ActualMachineCode { get; init; }
    public string? SavedActualMachineCode { get; init; }
    public bool HasSavedMachineDetails { get; init; }
    public string? WorkCentreCode { get; init; }
    public DateTime EffectiveDate { get; init; }
    public string Status { get; init; } = string.Empty;
    public string CreateRequestId { get; init; } = string.Empty;
    public string? PostRequestId { get; init; }
    public long? AuthoritativeDocumentId { get; init; }
    public string? AuthoritativeDocumentNo { get; init; }
    public int? OriginalDocumentRevision { get; init; }
    public string? CurrentDocumentStatus { get; init; }
    public int? CurrentDocumentRevision { get; init; }
    public byte[]? CurrentRowVersion { get; init; }
    public int AttemptCount { get; init; }
    public DateTime? LastAttemptAtUtc { get; init; }
    public string? ErrorCategory { get; init; }
    public string? LastError { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public string? OpenDocumentUrl { get; init; }
}
