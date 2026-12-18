namespace ErpWeb.Model.Entities.Production;

public static class ProductionQuickEntryDocumentKinds
{
    public const string DailyOutput = "DAILY_OUTPUT";
    public const string FgReceipt = "FG_RECEIPT";
}

public static class ProductionQuickEntryModes
{
    public const string SaveOnly = "SAVE_ONLY";
    public const string PostOnly = "POST_ONLY";
    public const string SaveAndPost = "SAVE_AND_POST";
}

public static class ProductionQuickEntryBatchStatuses
{
    public const string Prepared = "PREPARED";
    public const string Running = "RUNNING";
    public const string Completed = "COMPLETED";
    public const string Partial = "PARTIAL";
    public const string Failed = "FAILED";
    public const string NeedsReview = "NEEDS_REVIEW";
}

public static class ProductionQuickEntryActionStatuses
{
    public const string Prepared = "PREPARED";
    public const string Creating = "CREATING";
    public const string DraftSaved = "DRAFT_SAVED";
    public const string Posting = "POSTING";
    public const string Posted = "POSTED";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string PostBlocked = "POST_BLOCKED";
    public const string OutcomeUnknown = "OUTCOME_UNKNOWN";
    public const string ReconciledNoCommit = "RECONCILED_NO_COMMIT";
    public const string DraftChanged = "DRAFT_CHANGED";
    public const string Archived = "ARCHIVED";
    public const string Reversed = "REVERSED";
    public const string NeedsManualReview = "NEEDS_MANUAL_REVIEW";
}

public static class ProductionQuickEntryErrorCategories
{
    public const string None = "NONE";
    public const string Validation = "VALIDATION";
    public const string Concurrency = "CONCURRENCY";
    public const string QaFrozen = "QA_FROZEN";
    public const string PeriodClosed = "PERIOD_CLOSED";
    public const string StockUnavailable = "STOCK_UNAVAILABLE";
    public const string Permission = "PERMISSION";
    public const string ExternalChange = "EXTERNAL_CHANGE";
    public const string Unknown = "UNKNOWN";
    public const string Reconciliation = "RECONCILIATION";
}

/// <summary>
/// Permanent create-idempotency tombstone written atomically inside the owning Daily Output
/// or Finished Good Receipt draft-create transaction. Survives hard deletion of the draft
/// document so a lost response followed by another user's delete can never create a second
/// document for the same CreateRequestId.
/// </summary>
public sealed class ProductionQuickEntryCreateIntent
{
    public long Uid { get; set; }
    public string CompanyCode { get; set; } = string.Empty;
    public string BranchCode { get; set; } = string.Empty;
    public string DocumentKind { get; set; } = string.Empty;
    public string CreateRequestId { get; set; } = string.Empty;
    public int FingerprintVersion { get; set; } = 1;
    public string RequestFingerprint { get; set; } = string.Empty;
    public long AuthoritativeDocumentId { get; set; }
    public string AuthoritativeDocumentNo { get; set; } = string.Empty;
    public int OriginalDocumentRevision { get; set; } = 1;
    public byte[] OriginalRowVersion { get; set; } = [];
    public long? BatchActionId { get; set; }
    public DateTime CreatedDate { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
}

/// <summary>
/// Workflow batch header for Production Quick Entry. Metadata only — never an inventory
/// transaction, stock ledger root, or valuation authority.
/// </summary>
public sealed class ProductionQuickEntryBatch
{
    public long Uid { get; set; }
    public string BatchKey { get; set; } = string.Empty;
    public string CompanyCode { get; set; } = string.Empty;
    public string BranchCode { get; set; } = string.Empty;
    public string BatchKind { get; set; } = string.Empty;
    public string Status { get; set; } = ProductionQuickEntryBatchStatuses.Prepared;
    public DateTime EffectiveDate { get; set; }
    public string? ShiftCode { get; set; }
    public string? WorkCentreCode { get; set; }
    public string? DefaultOperatorCode { get; set; }
    public string? DefaultWarehouseCode { get; set; }
    public string? DefaultLocationCode { get; set; }
    public string RequestedMode { get; set; } = ProductionQuickEntryModes.SaveOnly;
    public int TotalActions { get; set; }
    public int SavedCount { get; set; }
    public int PostedCount { get; set; }
    public int BlockedCount { get; set; }
    public int UnknownCount { get; set; }
    public DateTime CreatedDate { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public DateTime? ModifiedDate { get; set; }
    public string? ModifiedBy { get; set; }
    public byte[] RowVersion { get; set; } = [1];

    public ICollection<ProductionQuickEntryAction> Actions { get; set; } = [];
}

/// <summary>
/// Per-document logical intent inside a Quick Entry batch with frozen canonical payload,
/// monotonic CAS claim generation, and explicit committed-create vs current-document evidence.
/// </summary>
public sealed class ProductionQuickEntryAction
{
    public long Uid { get; set; }
    public long BatchId { get; set; }
    public ProductionQuickEntryBatch Batch { get; set; } = null!;
    public string ActionKey { get; set; } = string.Empty;
    public string ClientRowKey { get; set; } = string.Empty;
    public int SequenceNo { get; set; }
    public string CompanyCode { get; set; } = string.Empty;
    public string BranchCode { get; set; } = string.Empty;
    public string DocumentKind { get; set; } = string.Empty;
    public string? GroupKey { get; set; }
    public int ChunkIndex { get; set; }
    public long WorkOrderId { get; set; }
    public string WorkOrderNo { get; set; } = string.Empty;
    public long? WorkOrderOperationId { get; set; }
    public string? OperationCode { get; set; }
    public string? WorkCentreCode { get; set; }
    public int StageSequence { get; set; }
    public int ProcessSequence { get; set; }
    public DateTime EffectiveDate { get; set; }
    public string FrozenPayloadJson { get; set; } = string.Empty;
    public string PayloadHash { get; set; } = string.Empty;
    public string Status { get; set; } = ProductionQuickEntryActionStatuses.Prepared;
    public string CreateRequestId { get; set; } = string.Empty;
    public string? PostRequestId { get; set; }
    public long? AuthoritativeDocumentId { get; set; }
    public string? AuthoritativeDocumentNo { get; set; }
    public int? OriginalDocumentRevision { get; set; }
    public byte[]? OriginalRowVersion { get; set; }
    public int? ConfirmedDocumentRevision { get; set; }
    public byte[]? ConfirmedRowVersion { get; set; }
    public string? CurrentDocumentStatus { get; set; }
    public int? CurrentDocumentRevision { get; set; }
    public byte[]? CurrentRowVersion { get; set; }
    public string? ClaimToken { get; set; }
    public int ClaimGeneration { get; set; }
    public DateTime? ClaimedAtUtc { get; set; }
    public int AttemptCount { get; set; }
    public DateTime? LastAttemptAtUtc { get; set; }
    public string? ErrorCategory { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedDate { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public DateTime? ModifiedDate { get; set; }
    public string? ModifiedBy { get; set; }
    public byte[] RowVersion { get; set; } = [1];
}

/// <summary>
/// Recoverable unsaved operator working draft stored separately from frozen dispatched intents.
/// </summary>
public sealed class ProductionQuickEntryWorkingDraft
{
    public long Uid { get; set; }
    public string CompanyCode { get; set; } = string.Empty;
    public string BranchCode { get; set; } = string.Empty;
    public string OwnerUserId { get; set; } = string.Empty;
    public string DraftKind { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = string.Empty;
    public DateTime UpdatedDate { get; set; }
    public byte[] RowVersion { get; set; } = [1];
}
