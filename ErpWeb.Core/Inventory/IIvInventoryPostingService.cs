using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Core.StockLedger;

namespace ErpWeb.Core.Inventory;

public sealed class IvInventoryPostingResult
{
    public bool Succeeded { get; init; }
    public string? ErrorMessage { get; init; }
    public int SucceededCount { get; init; }
    public int FailedCount { get; init; }
    public IReadOnlyList<IvInventoryPostingBatchResult> Batches { get; init; } = [];

    /// <summary>
    /// Operator-facing failures, one per failed batch, in batch order. Empty when the failure had no
    /// structured ledger error. Purely presentational: <see cref="Succeeded"/>,
    /// <see cref="FailedCount"/> and <see cref="ErrorMessage"/> remain authoritative.
    /// </summary>
    public IReadOnlyList<ErpOperatorError> OperatorErrors =>
        Batches.Where(x => !x.Succeeded && x.OperatorError is not null)
            .Select(x => x.OperatorError!)
            .ToArray();

    public bool HasOperatorErrors => Batches.Any(x => !x.Succeeded && x.OperatorError is not null);

    public static IvInventoryPostingResult Fail(string message) =>
        new() { Succeeded = false, ErrorMessage = message, FailedCount = 1 };

    public static IvInventoryPostingResult FromBatches(IReadOnlyList<IvInventoryPostingBatchResult> batches)
    {
        var ok = batches.Count(x => x.Succeeded);
        var fail = batches.Count - ok;
        var summary = fail == 0
            ? null
            : string.Join(" ", batches.Where(x => !x.Succeeded).Select(x => $"Batch {x.BatchNo}: {x.ErrorMessage}"));
        return new IvInventoryPostingResult
        {
            Succeeded = fail == 0,
            SucceededCount = ok,
            FailedCount = fail,
            ErrorMessage = fail == 0 ? null : $"{(ok > 0 ? $"{(ok == 1 ? "Posted" : "Completed")} {ok} of {batches.Count}. " : string.Empty)}{summary}",
            Batches = batches
        };
    }
}

public sealed class IvInventoryPostingBatchResult
{
    public int BatchNo { get; init; }
    public bool Succeeded { get; init; }
    public string? ErrorMessage { get; init; }
    public Guid? OperationId { get; init; }
    internal IReadOnlyList<int>? ReplayActiveHistoryIds { get; init; }
    internal SubconWacTransferReplayVerification? SubconReplayVerification { get; init; }
    internal StockReplayFifoTransferRemovalPlan? SubconFifoRemovalVerification { get; init; }
    internal StockReturnCdnFifoVerification? StockReturnCdnFifoVerification { get; init; }
    internal SalesReturnCdnFifoVerification? SalesReturnCdnFifoVerification { get; init; }

    /// <summary>
    /// Friendly text for this batch's failure, or null when the failure is not a structured ledger
    /// error. <see cref="ErrorMessage"/> is still populated and still used for logs and internal
    /// diagnostics.
    /// </summary>
    public ErpOperatorError? OperatorError { get; init; }

    public static IvInventoryPostingBatchResult Ok(int batchNo, Guid operationId) =>
        new() { BatchNo = batchNo, Succeeded = true, OperationId = operationId };

    public static IvInventoryPostingBatchResult Fail(
        int batchNo,
        string message,
        ErpOperatorError? operatorError = null) =>
        new()
        {
            BatchNo = batchNo,
            Succeeded = false,
            ErrorMessage = message,
            OperatorError = operatorError
        };
}

public interface IIvInventoryPostingService
{
    bool IsOpenPeriodBackdatedReplayEnabled => false;

    Task<StockPostingBeginResult> BeginPostingInTransactionAsync(
        AppDbContext db, string companyCode, string branchCode, int batchNo,
        bool reversal, DateTime effectiveAt, CancellationToken cancellationToken = default) =>
        Task.FromResult(new StockPostingBeginResult(false, false, null, null));

    Task CompletePostingInTransactionAsync(
        StockPostingContext? context, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    Task<(SubconWacTransferReplayPlan? Plan, string? Error)> PrepareSubconTransferReplayInTransactionAsync(
        AppDbContext db, string companyCode, string branchCode, int batchNo,
        CancellationToken cancellationToken = default) => Task.FromResult<(SubconWacTransferReplayPlan?, string?)>((null, null));

    Task CompleteSubconTransferInTransactionAsync(StockPostingContext? context,
        IvInventoryPostingBatchResult result, CancellationToken cancellationToken = default) =>
        CompletePostingInTransactionAsync(context, cancellationToken);

    Task AlignSameDayDateOnlyShipmentEffectiveTimeInTransactionAsync(
        AppDbContext db, string companyCode, string branchCode,
        ErpWeb.Model.Entities.Inventory.IvTrxBatch batch,
        IReadOnlyCollection<int> balLocIds,
        IReadOnlyCollection<string> itemCodes,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    Task<(StockReturnCdnReplayPlan? Plan, DateTime? OriginalEffectiveAt, string? Error)>
        PrepareStockReturnCdnReplayInTransactionAsync(
            AppDbContext db, string companyCode, string branchCode, int batchNo,
            bool reversal, CancellationToken cancellationToken = default,
            string expectedTrxType = IvTrxTypes.VendorReturn) =>
        Task.FromResult<(StockReturnCdnReplayPlan?, DateTime?, string?)>((null, null, null));

    Task<IvInventoryPostingBatchResult> PostStockReturnCdnReplayInTransactionAsync(
        StockPostingContext? root, AppDbContext db, string companyCode, string branchCode,
        string userId, int batchNo, StockReturnCdnReplayPlan plan, CancellationToken cancellationToken = default,
        Func<int, CancellationToken, Task<StockReplayProductionIssueLineage>>? createProductionLineage = null) =>
        throw new NotSupportedException("This posting service does not support in-transaction stock-return CN/DN replay.");

    Task<IvInventoryPostingBatchResult> RollBackStockReturnCdnReplayInTransactionAsync(
        StockPostingContext? root, AppDbContext db, string companyCode, string branchCode,
        string userId, int batchNo, StockReturnCdnReplayPlan plan, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This posting service does not support in-transaction stock-return CN/DN rollback replay.");

    Task CompleteStockOutInTransactionAsync(StockPostingContext? context,
        IvInventoryPostingBatchResult result, CancellationToken cancellationToken = default) =>
        CompletePostingInTransactionAsync(context, cancellationToken);

    Task<(SalesReturnCdnReplayPlan? Plan, DateTime? OriginalEffectiveAt, string? Error)>
        PrepareSalesReturnCdnReplayInTransactionAsync(
            AppDbContext db, string companyCode, string branchCode, int batchNo,
            bool reversal, CancellationToken cancellationToken = default) =>
        Task.FromResult<(SalesReturnCdnReplayPlan?, DateTime?, string?)>((null, null, null));

    Task<IvInventoryPostingBatchResult> PostSalesReturnCdnReplayInTransactionAsync(
        StockPostingContext? root, AppDbContext db, string companyCode, string branchCode,
        string userId, int batchNo, SalesReturnCdnReplayPlan plan, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This posting service does not support in-transaction sales stock-return CN replay.");

    Task<IvInventoryPostingBatchResult> RollBackSalesReturnCdnReplayInTransactionAsync(
        StockPostingContext? root, AppDbContext db, string companyCode, string branchCode,
        string userId, int batchNo, SalesReturnCdnReplayPlan plan, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This posting service does not support in-transaction sales stock-return CN rollback replay.");

    Task CompleteStockInInTransactionAsync(StockPostingContext? context,
        IvInventoryPostingBatchResult result, CancellationToken cancellationToken = default) =>
        CompletePostingInTransactionAsync(context, cancellationToken);

    Task<(ProductionStockReturnReplayPlan? Plan, DateTime? OriginalEffectiveAt, string? Error)>
        PrepareProductionStockReturnReplayInTransactionAsync(
            AppDbContext db, string companyCode, string branchCode, int batchNo,
            int documentRevision, bool reversal, decimal exactReturnValue,
            int destinationBalanceId, long? originalPostingId = null,
            CancellationToken cancellationToken = default) =>
        Task.FromResult<(ProductionStockReturnReplayPlan?, DateTime?, string?)>((null, null, null));

    Task<(IvInventoryPostingBatchResult Result, ErpWeb.Model.Entities.Inventory.IvTrxHistory? History)>
        PostProductionStockReturnReplayInTransactionAsync(
            StockPostingContext? root, AppDbContext db, string companyCode, string branchCode,
            string userId, int batchNo, ProductionStockReturnReplayPlan plan,
            CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This posting service does not support in-transaction Production Stock Return replay.");

    Task<(IvInventoryPostingBatchResult Result, ErpWeb.Model.Entities.Inventory.IvTrxHistory? ReversalHistory)>
        RollBackProductionStockReturnReplayInTransactionAsync(
            StockPostingContext? root, AppDbContext db, string companyCode, string branchCode,
            string userId, int batchNo, ProductionStockReturnReplayPlan plan,
            CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This posting service does not support in-transaction Production Stock Return rollback replay.");

    Task AbortPostingInTransactionAsync(
        StockPostingContext? context, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    Task ValuePostingInTransactionAsync(
        StockPostingContext? context, CancellationToken cancellationToken = default);

    Task<IvInventoryPostingResult> PostAsync(
        string trxType,
        IReadOnlyList<int> batchNos,
        CancellationToken cancellationToken = default);

    Task<IvInventoryPostingResult> RollbackAsync(
        string trxType,
        IReadOnlyList<int> batchNos,
        CancellationToken cancellationToken = default);

    Task<IvInventoryPostingResult> RollbackAsync(
        string trxType,
        IReadOnlyList<IvGoodsReceiptRollbackTarget> targets,
        CancellationToken cancellationToken = default) =>
        RollbackAsync(trxType, targets.Select(x => x.BatchNo).ToList(), cancellationToken);

    /// <summary>
    /// Stock-out post on the caller's context and transaction. Does not SaveChanges or Commit.
    /// Caller must already have begun a transaction on <paramref name="db"/>.
    /// </summary>
    Task<IvInventoryPostingBatchResult> PostStockOutInTransactionAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string userId,
        int batchNo,
        string expectedTrxType,
        CancellationToken cancellationToken = default);

    Task<IvInventoryPostingBatchResult> PostStockOutInTransactionAsync(
        StockPostingContext? postingContext,
        AppDbContext db, string companyCode, string branchCode, string userId,
        int batchNo, string expectedTrxType, CancellationToken cancellationToken = default) =>
        PostStockOutInTransactionAsync(db, companyCode, branchCode, userId, batchNo, expectedTrxType, cancellationToken);

    /// <summary>
    /// Stock-out rollback on the caller's context and transaction. Does not SaveChanges or Commit.
    /// Caller must already have begun a transaction on <paramref name="db"/>.
    /// </summary>
    Task<IvInventoryPostingBatchResult> RollBackStockOutInTransactionAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string userId,
        int batchNo,
        string expectedTrxType,
        CancellationToken cancellationToken = default);

    Task<IvInventoryPostingBatchResult> RollBackStockOutInTransactionAsync(
        StockPostingContext? postingContext,
        AppDbContext db, string companyCode, string branchCode, string userId,
        int batchNo, string expectedTrxType, CancellationToken cancellationToken = default) =>
        RollBackStockOutInTransactionAsync(db, companyCode, branchCode, userId, batchNo, expectedTrxType, cancellationToken);

    /// <summary>
    /// Stock-in on the caller's context and transaction (MR, CR, or Production-owned PRTN). Does not SaveChanges or Commit.
    /// Caller must already have begun a transaction on <paramref name="db"/>.
    /// </summary>
    Task<IvInventoryPostingBatchResult> PostStockInInTransactionAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string userId,
        int batchNo,
        string expectedTrxType,
        CancellationToken cancellationToken = default);

    Task<IvInventoryPostingBatchResult> PostStockInInTransactionAsync(
        StockPostingContext? postingContext,
        AppDbContext db, string companyCode, string branchCode, string userId,
        int batchNo, string expectedTrxType, CancellationToken cancellationToken = default) =>
        PostStockInInTransactionAsync(db, companyCode, branchCode, userId, batchNo, expectedTrxType, cancellationToken);

    /// <summary>
    /// Stock-in rollback on the caller's context and transaction. Does not SaveChanges or Commit.
    /// Caller must already have begun a transaction on <paramref name="db"/>.
    /// </summary>
    Task<IvInventoryPostingBatchResult> RollBackStockInInTransactionAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string userId,
        int batchNo,
        string expectedTrxType,
        CancellationToken cancellationToken = default);

    Task<IvInventoryPostingBatchResult> RollBackStockInInTransactionAsync(
        StockPostingContext? postingContext,
        AppDbContext db, string companyCode, string branchCode, string userId,
        int batchNo, string expectedTrxType, CancellationToken cancellationToken = default) =>
        RollBackStockInInTransactionAsync(db, companyCode, branchCode, userId, batchNo, expectedTrxType, cancellationToken);

    /// <summary>Physically delete a NEW CR/MR batch (details + header) on the caller's db/tx. No SaveChanges or Commit.
    /// Throws <see cref="InvalidOperationException"/> if the batch is not found, has the wrong type, or is not NEW.</summary>
    Task DeleteNewStockInBatchInTransactionAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        int batchNo,
        string expectedTrxType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stock-adjustment (ADJ) post on the caller's context and transaction. Does not SaveChanges or
    /// Commit. Caller must already have begun a transaction on <paramref name="db"/>; on a failed
    /// result the caller must roll that transaction back.
    ///
    /// Unlike the stock-out/stock-in in-transaction members there is NO <c>expectedTrxType</c>: the
    /// ADJ core serves exactly one transaction type and keeps its own hard check.
    /// </summary>
    Task<IvInventoryPostingBatchResult> PostStockAdjustmentInTransactionAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        string userId,
        int batchNo,
        CancellationToken cancellationToken = default);

    Task<IvInventoryPostingBatchResult> PostStockAdjustmentInTransactionAsync(
        StockPostingContext? postingContext,
        AppDbContext db, string companyCode, string branchCode, string userId,
        int batchNo, CancellationToken cancellationToken = default) =>
        PostStockAdjustmentInTransactionAsync(db, companyCode, branchCode, userId, batchNo, cancellationToken);

    /// <summary>
    /// The guarded fast path for a count-owned ADJ inside its end-of-day anchor.
    /// Historical physical corrections use the separate replay writer.
    /// </summary>
    Task<IvInventoryPostingBatchResult> PostStockCountAdjustmentInTransactionAsync(
        StockPostingContext context, AppDbContext db,
        string companyCode, string branchCode, string userId,
        int batchNo, DateTime countDate,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This posting service does not support V2 stock-count anchors.");

    /// <summary>
    /// Stock-transfer post within the caller's transaction. Historical Subcontract transfers
    /// require a prepared and revalidated replay plan; unsupported histories fail atomically.
    /// </summary>
    Task<IvInventoryPostingBatchResult> PostStockTransferInTransactionAsync(
        StockPostingContext? postingContext,
        AppDbContext db,
        string companyCode,
        string branchCode,
        string userId,
        int batchNo,
        bool isAuthorizedSubconCaller = false,
        CancellationToken cancellationToken = default,
        SubconWacTransferReplayPlan? replayPlan = null) =>
        throw new NotSupportedException("This posting service does not support in-transaction stock transfers.");

    /// <summary>
    /// Stock-transfer rollback within the caller's transaction; unsupported historical
    /// and corrected generations are rejected unless an authorized replay path proves them.
    /// </summary>
    Task<IvInventoryPostingBatchResult> RollBackStockTransferInTransactionAsync(
        StockPostingContext? postingContext,
        AppDbContext db,
        string companyCode,
        string branchCode,
        string userId,
        int batchNo,
        bool isAuthorizedSubconCaller = false,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This posting service does not support in-transaction stock transfer rollbacks.");
}
