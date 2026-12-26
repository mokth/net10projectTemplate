namespace ErpWeb.Core.Inventory;

/// <summary>
/// Read-only authoritative Item Cost Inquiry service backed by sealed V2 stock valuation evidence,
/// verified period snapshots and the shared stock valuation report calculation.
/// </summary>
public interface IItemCostInquiryService
{
    Task<ItemCostInquiryOutcome<ItemCostItemResolution>> ResolveItemAsync(
        string itemCode,
        CancellationToken cancellationToken = default);

    Task<ItemCostInquiryOutcome<ItemCostDocumentFindResult>> FindDocumentAsync(
        ItemCostDocumentFindRequest request,
        CancellationToken cancellationToken = default);

    Task<ItemCostInquiryOutcome<ItemCostInquiryPage>> GetPageAsync(
        ItemCostInquiryQuery query,
        CancellationToken cancellationToken = default);

    Task<ItemCostInquiryOutcome<ItemCostExplanation>> ExplainAsync(
        ItemCostExplainRequest request,
        CancellationToken cancellationToken = default);

    Task<ItemCostInquiryOutcome<ItemCostMethodDetail>> GetMethodDetailAsync(
        ItemCostMethodDetailRequest request,
        CancellationToken cancellationToken = default);

    Task<ItemCostInquiryOutcome<ItemCostExportData>> ExportAsync(
        ItemCostExportRequest request,
        CancellationToken cancellationToken = default);
}

public static class ItemCostInquiryStatuses
{
    public const string Ok = "OK";
    public const string AccessDenied = "ACCESS_DENIED";
    public const string InvalidScope = "INVALID_SCOPE";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string NotFound = "NOT_FOUND";
    public const string UomSelectionRequired = "UOM_SELECTION_REQUIRED";
    public const string NoActivity = "NO_ACTIVITY";
    public const string ZeroBalance = "ZERO_BALANCE";
    public const string NoLedgerEvidence = "NO_LEDGER_EVIDENCE";
    public const string CutoverRangeWarning = "CUTOVER_RANGE_WARNING";
    public const string QtyMismatch = "QTY_MISMATCH";
    public const string Unresolved = "UNRESOLVED";
    public const string StaleData = "STALE_DATA";
}

public static class ItemCostCalculationCheckStatuses
{
    public const string MatchesPostedAmount = "MATCHES_POSTED";
    public const string PostedAmountOnly = "POSTED_ONLY";
    public const string NeedsReview = "NEEDS_REVIEW";
}

public sealed record ItemCostInquiryOutcome<T>
{
    public bool Succeeded { get; init; }
    public string StatusCode { get; init; } = ItemCostInquiryStatuses.Ok;
    public string? Message { get; init; }
    public string? Guidance { get; init; }
    public bool CanOpenStockCard { get; init; }
    public bool CanOpenInventoryValue { get; init; }
    public bool CanExport { get; init; }
    public DateTime? SuggestedFromDate { get; init; }
    public T? Data { get; init; }

    public static ItemCostInquiryOutcome<T> Ok(
        T data,
        string statusCode = ItemCostInquiryStatuses.Ok,
        string? message = null,
        string? guidance = null,
        bool canOpenStockCard = false,
        bool canOpenInventoryValue = false,
        bool canExport = false,
        DateTime? suggestedFromDate = null) =>
        new()
        {
            Succeeded = true,
            StatusCode = statusCode,
            Message = message,
            Guidance = guidance,
            CanOpenStockCard = canOpenStockCard,
            CanOpenInventoryValue = canOpenInventoryValue,
            CanExport = canExport,
            SuggestedFromDate = suggestedFromDate,
            Data = data
        };

    public static ItemCostInquiryOutcome<T> Fail(
        string statusCode,
        string message,
        string? guidance = null,
        bool canOpenStockCard = false,
        bool canOpenInventoryValue = false,
        DateTime? suggestedFromDate = null) =>
        new()
        {
            Succeeded = false,
            StatusCode = statusCode,
            Message = message,
            Guidance = guidance,
            CanOpenStockCard = canOpenStockCard,
            CanOpenInventoryValue = canOpenInventoryValue,
            SuggestedFromDate = suggestedFromDate
        };
}

public sealed record ItemCostItemResolution(
    string ItemCode,
    string? Description,
    string? StandardUom,
    bool IsActive,
    bool StockControl,
    bool FoundInMaster,
    bool HasLedgerEvidence);

public sealed record ItemCostDocumentFindRequest(
    string DocumentNo,
    string? DocumentType = null);

public sealed record ItemCostDocumentCandidate(
    string SourceDocumentType,
    string TransactionTypeCode,
    string TransactionTypeLabel,
    string DocumentNo,
    string? DocumentLine,
    int? BatchNo,
    string ItemCode,
    string? ItemDescription,
    string BaseUom,
    DateTime EffectiveAt,
    DateTime? PostedAtLocal,
    string MovementGroupKey,
    long AnchorFactId,
    DateTime SuggestedFromDate,
    DateTime SuggestedToDate);

public sealed record ItemCostDocumentFindResult(
    string CompanyCode,
    string BranchCode,
    string TimeZoneId,
    string TimeZoneLabel,
    IReadOnlyList<ItemCostDocumentCandidate> Candidates);

public sealed record ItemCostInquiryQuery(
    string ItemCode,
    DateTime? FromDate = null,
    DateTime? ToDate = null,
    string? BaseUom = null,
    string? WarehouseCode = null,
    string? DocumentFilter = null,
    string? MovementFilter = null,
    string? CostMethodFilter = null,
    string? LotFilter = null,
    bool CorrectionsOnly = false,
    int Page = 1,
    int PageSize = 50,
    string? ExpectedDataStamp = null,
    string? ExpectedBranchCode = null);

public sealed record ItemCostExplainRequest(
    string ItemCode,
    string BaseUom,
    DateTime FromDate,
    DateTime ToDate,
    string MovementGroupKey,
    long? AnchorFactId = null,
    string? ExpectedDataStamp = null);

public sealed record ItemCostMethodDetailRequest(
    string ItemCode,
    string BaseUom,
    DateTime FromDate,
    DateTime ToDate,
    string? ExpectedDataStamp = null);

public sealed record ItemCostExportRequest(
    string ItemCode,
    DateTime FromDate,
    DateTime ToDate,
    string? BaseUom = null,
    string? WarehouseCode = null,
    string? DocumentFilter = null,
    string? MovementFilter = null,
    string? CostMethodFilter = null,
    string? LotFilter = null,
    bool CorrectionsOnly = false,
    string? ExpectedDataStamp = null);

public sealed record ItemCostAppliedFilters(
    string CompanyCode,
    string BranchCode,
    string ItemCode,
    string? ItemDescription,
    bool ItemIsActive,
    string BaseUom,
    DateTime FromDate,
    DateTime ToDate,
    string? WarehouseCode,
    string? DocumentFilter,
    string? MovementFilter,
    string? CostMethodFilter,
    string? LotFilter,
    bool CorrectionsOnly,
    int Page,
    int PageSize,
    bool HasDisplayFilters);

public sealed record ItemCostSummaryBlock(
    string CurrencyCode,
    string CurrencySymbol,
    string PrimaryCostMethod,
    string PrimaryCostMethodLabel,
    string? CurrentActivePolicyMethod,
    string? CurrentActivePolicyLabel,
    bool HasMethodTransition,
    string ValuationStatus,
    string StatusBadge,
    string? StatusReason,
    string? NextAction,
    bool MoneyAuthoritative,
    decimal OpeningQty,
    decimal? OpeningValue,
    decimal NetMovementQty,
    decimal? NetMovementValue,
    decimal ClosingQty,
    decimal? ClosingValue,
    decimal? CarryingUnitCost,
    decimal? MethodSpecificRate,
    string? MethodSpecificRateLabel,
    decimal PhysicalQty,
    decimal QtyDifference,
    decimal? SelectedWarehousePhysicalQty,
    string? LastCostChangeSummary,
    DateTime? LastCostChangeAt,
    string? LastCostChangeGroupKey,
    DateTime? ClosedThroughDate,
    string PeriodStatusLabel,
    DateTime EpochEffectiveFrom,
    bool RangeClampedToEpoch,
    string HistoryLabel,
    string SupportReference);

public sealed record ItemCostMovementRow(
    string GroupKey,
    long AnchorFactId,
    long OriginalStockPostingId,
    long LatestStockPostingId,
    DateTime EffectiveAt,
    DateTime? OriginalPostedAtLocal,
    DateTime? CostRevisedAtLocal,
    string TransactionTypeCode,
    string TransactionTypeLabel,
    string MovementCode,
    string MovementLabel,
    string SourceDocumentType,
    string DocumentNo,
    string? DocumentLine,
    int? BatchNo,
    string? WarehouseCode,
    string? LotNo,
    string CostMethod,
    string CostMethodLabel,
    decimal QtyIn,
    decimal QtyOut,
    decimal SignedQty,
    decimal? SignedValue,
    decimal? UnitCost,
    decimal BalanceQtyAfter,
    decimal? BalanceValueAfter,
    bool IsRepriced,
    bool IsValueOnly,
    bool IsReversal,
    bool IsInternalTransferOrCutover,
    bool IsOpeningBalance,
    string? RevisionSummary,
    string? TriggerDocumentRef,
    string? StatusNote,
    bool BalanceReliable);

public sealed record ItemCostFifoLayerInfo(
    long LayerId,
    long OriginValuationFactId,
    long OriginStockPostingId,
    DateTime ReceiptEffectiveAt,
    DateTime? ReceiptPostedAtLocal,
    string TransactionTypeCode,
    string TransactionTypeLabel,
    string SourceDocumentType,
    string SourceDocumentNo,
    string? SourceDocumentLine,
    string? WarehouseCode,
    string? LotNo,
    decimal OriginalQty,
    decimal? OriginalValue,
    decimal? AccumulatedAdjustment,
    decimal RemainingQty,
    decimal? RemainingValue,
    decimal? UnitRate,
    string? NavigationRoute,
    string? NavigationLabel);

public sealed record ItemCostStandardRevisionInfo(
    long RevisionId,
    int RevisionNumber,
    DateTime EffectiveFrom,
    DateTime? EffectiveTo,
    string Status,
    string? ApprovedBy,
    DateTime? ApprovedAtLocal,
    decimal? MaterialCost,
    decimal? LabourCost,
    decimal? MachineCost,
    decimal? OverheadCost,
    decimal? SubcontractCost,
    decimal? TotalStandardCost,
    string? Reason);

public sealed record ItemCostMethodPanel(
    string Method,
    string MethodLabel,
    bool IsHistoricalDate,
    string? Narrative,
    bool CurrentFifoLayersSafe,
    string? CurrentFifoNotice,
    IReadOnlyList<ItemCostFifoLayerInfo> CurrentOpenFifoLayers,
    decimal? OpenFifoLayersTotalQty,
    decimal? OpenFifoLayersTotalValue,
    ItemCostStandardRevisionInfo? ApprovedStandardAsOf,
    string? StandardResolutionNote,
    IReadOnlyList<string> MethodsSeenInRange);

public sealed record ItemCostFilterFacets(
    IReadOnlyList<string> AvailableUoms,
    IReadOnlyList<string> Warehouses,
    IReadOnlyList<string> Lots,
    IReadOnlyList<string> CostMethods,
    IReadOnlyList<string> MovementCodes);

public sealed record ItemCostInquiryPage(
    ItemCostAppliedFilters Applied,
    ItemCostSummaryBlock Summary,
    ItemCostMethodPanel MethodPanel,
    ItemCostFilterFacets Facets,
    IReadOnlyList<ItemCostMovementRow> Rows,
    int TotalBranchMovements,
    int FilteredMovementCount,
    string DataStamp,
    DateTime DataTimestampLocal,
    string TimeZoneId,
    string TimeZoneLabel,
    bool UsedSnapshotIsolation,
    string? BranchMismatchWarning,
    bool RequireUomSelection);

public sealed record ItemCostSourceReference(
    DateTime EffectiveAt,
    DateTime? PostedAtLocal,
    string TransactionTypeCode,
    string TransactionTypeLabel,
    string MovementCode,
    string SourceDocumentType,
    string DocumentNo,
    string? DocumentLine,
    string? WarehouseCode,
    string? LotNo,
    string? NavigationRoute,
    string? NavigationLabel);

public sealed record ItemCostPostingHistoryRow(
    long FactId,
    long StockPostingId,
    long PostingSequence,
    int PostingLineNo,
    int SplitOrdinal,
    DateTime EffectiveAt,
    DateTime? PostedAtLocal,
    string PostedBy,
    string PostingRole,
    int DocumentRevision,
    int ValuationVersion,
    string TransactionTypeCode,
    string TransactionTypeLabel,
    string ValuationAction,
    string MovementCode,
    string ValuationSource,
    string ValuationStatus,
    string SourceReference,
    string? TriggerReference,
    decimal SignedQty,
    decimal? SignedValue,
    decimal? UnitCost,
    long? OriginalValuationFactId,
    long? ReversesValuationFactId,
    string? NavigationRoute,
    string? NavigationLabel);

public sealed record ItemCostFifoAllocationRow(
    long ConsumptionId,
    long FifoLayerId,
    long OriginValuationFactId,
    DateTime ReceiptEffectiveAt,
    DateTime? ReceiptPostedAtLocal,
    string TransactionTypeCode,
    string TransactionTypeLabel,
    string SourceDocumentNo,
    string? SourceDocumentLine,
    decimal QuantityTaken,
    decimal? UnitRate,
    bool IsDerivedRate,
    decimal? AllocatedAmount,
    decimal? PriorRemainingQty,
    decimal? PriorRemainingValue,
    decimal? RemainingQtyAfter,
    decimal? RemainingValueAfter,
    bool IsFullLayerDepletion,
    bool IsReversal,
    string? NavigationRoute,
    string? NavigationLabel);

public sealed record ItemCostRelatedAmountRow(
    string Kind,
    string Label,
    string SourceReference,
    DateTime EffectiveAt,
    decimal? TotalAmount,
    decimal? InventoryPortion,
    decimal? ConsumedOrVariancePortion,
    bool IsReversal,
    string? Note);

public sealed record ItemCostCalculationStep(
    int StepOrder,
    string Kind,
    string Label,
    string ExpressionText,
    decimal? QuantityOperand,
    string? QuantityUom,
    decimal? RateOperand,
    decimal? ResultAmount,
    int DisplayDecimals,
    bool IsHighlight,
    ItemCostSourceReference? Source,
    string? DrilldownGroupKey);

public sealed record ItemCostCalculationModel(
    string Mode,
    string Title,
    string Subtitle,
    string AnswerHeadline,
    string AnswerSubtext,
    string CostMethod,
    string CostMethodLabel,
    string CurrencyCode,
    string CurrencySymbol,
    string BaseUom,
    string TimeZoneLabel,
    DateTime? EffectiveAt,
    DateTime? OriginalPostedAtLocal,
    DateTime? CostRevisedAtLocal,
    string CheckStatus,
    string CheckStatusLabel,
    string? CheckReason,
    decimal? CalculatedAmount,
    decimal? PostedAmount,
    decimal? DifferenceAmount,
    int RequiredMoneyDecimals,
    decimal? BeforeQty,
    decimal? BeforeValue,
    decimal? ChangeQty,
    decimal? ChangeValue,
    decimal? AfterQty,
    decimal? AfterValue,
    IReadOnlyList<ItemCostCalculationStep> Steps,
    IReadOnlyList<ItemCostFifoAllocationRow> FifoAllocations,
    IReadOnlyList<ItemCostPostingHistoryRow> PostingHistory,
    string? WhatChangedSummary,
    ItemCostStandardRevisionInfo? StandardRevision,
    IReadOnlyList<ItemCostRelatedAmountRow> RelatedAmounts,
    string? StockCardNote,
    string DataStamp);

public sealed record ItemCostExplanation(
    string MovementGroupKey,
    string ShortReason,
    string? WhatChangedSummary,
    string? StockCardDifferenceNote,
    ItemCostMovementRow Movement,
    ItemCostSourceReference BusinessDocument,
    ItemCostSourceReference? TriggerDocument,
    decimal BeforeQty,
    decimal? BeforeValue,
    decimal? BeforeAverage,
    decimal AfterQty,
    decimal? AfterValue,
    decimal? AfterAverage,
    IReadOnlyList<ItemCostFifoAllocationRow> FifoAllocations,
    ItemCostStandardRevisionInfo? StandardRevision,
    IReadOnlyList<ItemCostRelatedAmountRow> RelatedAmounts,
    IReadOnlyList<ItemCostPostingHistoryRow> AuditEntries,
    ItemCostCalculationModel Calculation,
    string DataStamp);

public sealed record ItemCostMethodDetail(
    ItemCostSummaryBlock Summary,
    ItemCostMethodPanel MethodPanel,
    ItemCostCalculationModel ClosingCalculation,
    string DataStamp);

public sealed record ItemCostExportData(
    ItemCostAppliedFilters Applied,
    ItemCostSummaryBlock Summary,
    IReadOnlyList<ItemCostMovementRow> Rows,
    int TotalBranchMovements,
    string DataStamp,
    DateTime DataTimestampLocal,
    string TimeZoneId,
    string TimeZoneLabel);
