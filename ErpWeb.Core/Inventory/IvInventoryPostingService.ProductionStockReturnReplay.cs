using System.Collections.Immutable;
using System.Globalization;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Inventory;

/// <summary>
/// Transaction-bound replay plan for a single-line direct backdated Production Stock Return
/// (<c>PRTN</c>) across WAC, non-lot FIFO, or Standard Cost before &lt;=100 same-month
/// Inventory movements.
/// </summary>
public sealed class ProductionStockReturnReplayPlan
{
    internal ProductionStockReturnReplayPlan() { }
    internal AppDbContext Db { get; init; } = null!;
    internal object Transaction { get; init; } = null!;
    internal bool Reversal { get; init; }
    internal string CostMethod { get; init; } = StockCostMethods.MovingAverage;
    internal int BatchId { get; init; }
    internal int BatchNo { get; init; }
    internal int DocumentRevision { get; init; }
    internal int DetailId { get; init; }
    internal int BalLocId { get; init; }
    internal string ItemCode { get; init; } = string.Empty;
    internal string BaseUom { get; init; } = string.Empty;
    internal decimal Quantity { get; init; }
    internal decimal ExactReturnValue { get; init; }
    internal DateTime EffectiveAt { get; init; }
    internal long? OriginalPostingId { get; init; }
    internal int? OriginalHistoryId { get; init; }
    internal long? OriginalFactId { get; init; }
    internal long? OriginalStandardVarianceId { get; init; }
    internal StockReplayWacInsertionPlan? WacInsert { get; init; }
    internal StockReplayWacRemovalPlan? WacRemoval { get; init; }
    internal StockReplayFifoInsertionPlan? FifoInsert { get; init; }
    internal StockReplayFifoRemovalPlan? FifoRemoval { get; init; }
    internal StockReplayPhysicalPlan? StandardInsertPhysical { get; init; }
    internal StockReplayStandardFinancialTail? StandardInsertTail { get; init; }
    internal EffectiveStandardCost? StandardRevision { get; init; }
    internal StockReplayStandardResult? StandardInsertProjection { get; init; }
    internal StockReplayPhysicalRemovalPlan? StandardRemovalPhysical { get; init; }
    internal StockReplayStandardFinancialTail? StandardRemovalTail { get; init; }
    internal StockReplayStandardRemovalResult? StandardRemovalProjection { get; init; }
    internal string Fingerprint { get; init; } = string.Empty;
}

public sealed partial class IvInventoryPostingService
{
    public async Task<(ProductionStockReturnReplayPlan? Plan, DateTime? OriginalEffectiveAt, string? Error)>
        PrepareProductionStockReturnReplayInTransactionAsync(
            AppDbContext db, string companyCode, string branchCode, int batchNo,
            int documentRevision, bool reversal, decimal exactReturnValue,
            int destinationBalanceId, long? originalPostingId = null,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (_coordinator is null)
            return (null, null, null);
        var transaction = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("An existing transaction is required.");
        await new BranchStockTransactionLock().AcquireAsync(db, companyCode, branchCode, cancellationToken);

        bool requiresReplay;
        if (reversal)
        {
            requiresReplay = await ProductionStockReturnRequiresRollbackReplayAsync(
                db, companyCode, branchCode, batchNo, originalPostingId, cancellationToken);
        }
        else
        {
            requiresReplay = await ProductionStockReturnRequiresPostReplayAsync(
                db, companyCode, branchCode, batchNo, documentRevision, destinationBalanceId, cancellationToken);
        }

        if (!requiresReplay)
            return (null, null, null);
        if (!_openPeriodBackdatedReplayEnabled || _coordinator is null)
            return (null, null, reversal
                ? UnsupportedHistoricalInventoryRollback(batchNo, IvTrxTypes.ProductionStockReturn).ErrorMessage
                : UnsupportedHistoricalInventoryPost(batchNo, IvTrxTypes.ProductionStockReturn).ErrorMessage);

        return reversal
            ? await PrepareProductionStockReturnRollbackAsync(
                db, transaction, companyCode, branchCode, batchNo, documentRevision,
                destinationBalanceId, originalPostingId, cancellationToken)
            : await PrepareProductionStockReturnPostAsync(
                db, transaction, companyCode, branchCode, batchNo, documentRevision,
                exactReturnValue, destinationBalanceId, cancellationToken);
    }

    private static async Task<bool> ProductionStockReturnRequiresPostReplayAsync(
        AppDbContext db, string companyCode, string branchCode, int batchNo,
        int documentRevision, int destinationBalanceId, CancellationToken cancellationToken)
    {
        var batch = await db.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo && b.TrxType == IvTrxTypes.ProductionStockReturn
            && b.BatchStatus == IvBatchStatuses.New, cancellationToken);
        if (batch is null)
            return false;

        var details = await db.IvTrxBatchDetails.AsNoTracking()
            .Where(d => d.BatchId == batch.Id && d.DocumentRevision == documentRevision)
            .ToArrayAsync(cancellationToken);
        var itemCodes = details.Select(d => d.ICode)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!.Trim())
            .Distinct()
            .ToArray();
        if (itemCodes.Length > 0
            && await db.StockValuationFacts.AsNoTracking().AnyAsync(f =>
                f.CompanyCode == companyCode && f.BranchCode == branchCode
                && itemCodes.Contains(f.ItemCode)
                && f.EffectiveAt > batch.TrxDtTime
                && f.StockPosting!.SealedAtUtc != null
                && f.ReversesValuationFactId == null
                && !db.StockValuationFacts.Any(r => r.ReversesValuationFactId == f.Id),
                cancellationToken))
            return true;

        var pileIds = details.Select(d => d.ToBalLocId)
            .Where(id => id is > 0).Select(id => id!.Value)
            .ToHashSet();
        if (destinationBalanceId > 0)
            pileIds.Add(destinationBalanceId);

        var after = new StockReplayEventKey(batch.TrxDtTime, StockReplayEventKey.OrdinaryClass,
            long.MaxValue, "H9999999999", 0);
        foreach (var pileId in pileIds)
        {
            var balance = await db.IvBalLocs.AsNoTracking().SingleOrDefaultAsync(b =>
                b.Id == pileId && b.CompanyCode == companyCode && b.BranchCode == branchCode, cancellationToken);
            if (balance is null)
                continue;
            if (balance.TransDate?.Date > batch.TrxDtTime.Date)
                return true;
            if ((await StockReplayPhysicalTimelineReader.ReadLaterAsync(
                    db, companyCode, branchCode, pileId, after, cancellationToken)).Count > 0)
                return true;
        }
        return false;
    }

    private static async Task<bool> ProductionStockReturnRequiresRollbackReplayAsync(
        AppDbContext db, string companyCode, string branchCode, int batchNo,
        long? originalPostingId, CancellationToken cancellationToken)
    {
        var batch = await db.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo && b.TrxType == IvTrxTypes.ProductionStockReturn
            && b.BatchStatus == IvBatchStatuses.Posted, cancellationToken);
        if (batch is null)
            return false;

        var originals = await db.IvTrxHistories.AsNoTracking()
            .Where(h => h.CompanyCode == companyCode && h.BranchCode == branchCode
                && h.BatchNo == batchNo && h.EntryRole == "ORIGINAL"
                && h.LedgerVersion == 2 && h.StockPostingId != null
                && (originalPostingId == null || h.StockPostingId == originalPostingId)
                && !db.IvTrxHistories.Any(r => r.ReversesHistoryId == h.Id))
            .ToArrayAsync(cancellationToken);
        if (originals.Length == 0)
            return false;

        var ownerIds = originals.Select(h => h.StockPostingId!.Value).Distinct().ToArray();
        var owners = await db.StockPostings.AsNoTracking()
            .Where(p => ownerIds.Contains(p.Id) && p.CompanyCode == companyCode
                && p.BranchCode == branchCode && p.SealedAtUtc != null)
            .ToDictionaryAsync(p => p.Id, cancellationToken);
        if (owners.Count != ownerIds.Length)
            return true;

        var lastKeyByPile = new Dictionary<int, StockReplayEventKey>();
        foreach (var history in originals)
        {
            var owner = owners[history.StockPostingId!.Value];
            var key = new StockReplayEventKey(owner.EffectiveAt,
                StockReplayEventKey.OrdinaryClass, owner.PostingSequence,
                $"H{history.Id:D10}", 0);
            foreach (var pileId in new[] { history.FromBalLocId, history.ToBalLocId })
            {
                if (pileId is not > 0)
                    continue;
                if (!lastKeyByPile.TryGetValue(pileId.Value, out var previous)
                    || key.CompareTo(previous) > 0)
                    lastKeyByPile[pileId.Value] = key;
            }
        }
        foreach (var (pileId, lastKey) in lastKeyByPile)
        {
            if ((await StockReplayPhysicalTimelineReader.ReadLaterAsync(
                    db, companyCode, branchCode, pileId, lastKey, cancellationToken)).Count > 0)
                return true;
        }

        var originalHistoryIds = originals.Select(h => h.Id).ToArray();
        var originalFactIds = await db.StockValuationFacts.AsNoTracking()
            .Where(f => f.CompanyCode == companyCode && f.BranchCode == branchCode
                && f.InventoryHistoryId.HasValue
                && originalHistoryIds.Contains(f.InventoryHistoryId.Value)
                && f.ReversesValuationFactId == null
                && f.OriginalValuationFactId == null)
            .Select(f => f.Id)
            .ToArrayAsync(cancellationToken);

        foreach (var group in originals.Where(h => !string.IsNullOrWhiteSpace(h.ICode)).GroupBy(h => h.ICode!))
        {
            var firstOwner = group.Select(h => owners[h.StockPostingId!.Value])
                .OrderBy(p => p.EffectiveAt).ThenBy(p => p.PostingSequence)
                .First();
            var hasLaterOtherValuation = await db.StockValuationFacts.AsNoTracking().AnyAsync(f =>
                f.CompanyCode == companyCode && f.BranchCode == branchCode
                && f.ItemCode == group.Key
                && (f.EffectiveAt > firstOwner.EffectiveAt
                    || (f.EffectiveAt == firstOwner.EffectiveAt
                        && f.StockPosting!.PostingSequence > firstOwner.PostingSequence))
                && f.StockPosting!.SealedAtUtc != null
                && f.ReversesValuationFactId == null
                && !db.StockValuationFacts.Any(r => r.ReversesValuationFactId == f.Id)
                // Ignore earlier/same-owner sealed replacement generations (matching StockReplayInventoryRouteSelector)
                // and self-attached same-timestamp value-only adjustments so terminal PRTN fast-path
                // rollback (and its value-only adjustment guard) stays intact.
                && !(f.EffectiveAt == firstOwner.EffectiveAt
                    && f.InventoryHistoryId.HasValue
                    && f.OriginalValuationFactId.HasValue
                    && f.OriginalValuationFact != null
                    && f.OriginalValuationFact.CompanyCode == f.CompanyCode
                    && f.OriginalValuationFact.BranchCode == f.BranchCode
                    && f.OriginalValuationFact.ItemCode == f.ItemCode
                    && f.OriginalValuationFact.LedgerEpochId == f.LedgerEpochId
                    && f.OriginalValuationFact.CostMethod == f.CostMethod
                    && f.OriginalValuationFact.InventoryHistoryId == f.InventoryHistoryId
                    && f.OriginalValuationFact.InventoryHistory != null
                    && f.OriginalValuationFact.InventoryHistory.StockPostingId
                        == f.OriginalValuationFact.StockPostingId
                    && f.OriginalValuationFact.OriginalValuationFactId == null
                    && f.OriginalValuationFact.ReversesValuationFactId == null
                    && f.OriginalValuationFact.EffectiveAt == f.EffectiveAt
                    && f.OriginalValuationFact.MovementCode == f.MovementCode
                    && f.OriginalValuationFact.Direction == f.Direction
                    && f.OriginalValuationFact.SourceDocumentType == f.SourceDocumentType
                    && f.OriginalValuationFact.SourceDocumentId == f.SourceDocumentId
                    && f.OriginalValuationFact.SourceDocumentNo == f.SourceDocumentNo
                    && f.OriginalValuationFact.SourceDocumentLine == f.SourceDocumentLine
                    && f.OriginalValuationFact.StockPosting!.SealedAtUtc != null
                    && f.OriginalValuationFact.StockPosting.PostingSequence
                        <= firstOwner.PostingSequence)
                && !(f.EffectiveAt == firstOwner.EffectiveAt
                    && f.InventoryHistoryId == null
                    && f.BaseQty == 0m
                    && f.OriginalValuationFactId.HasValue
                    && originalFactIds.Contains(f.OriginalValuationFactId.Value)),
                cancellationToken);
            if (hasLaterOtherValuation)
                return true;
        }
        return false;
    }

    private async Task<(ProductionStockReturnReplayPlan? Plan, DateTime? OriginalEffectiveAt, string? Error)>
        PrepareProductionStockReturnPostAsync(
            AppDbContext db, object transaction, string companyCode, string branchCode,
            int batchNo, int documentRevision, decimal exactReturnValue,
            int destinationBalanceId, CancellationToken cancellationToken)
    {
        const string unsupported = "Backdated Production Stock Return currently supports one non-lot line into its original pile across WAC, FIFO, or Standard Cost.";
        if (exactReturnValue < 0m || StockLedgerPrecision.Money(exactReturnValue) != exactReturnValue || destinationBalanceId <= 0)
            return (null, null, unsupported);

        var batch = await db.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo && b.TrxType == IvTrxTypes.ProductionStockReturn
            && b.BatchStatus == IvBatchStatuses.New
            && b.DeletedAtUtc == null && b.ForceCloseDate == null, cancellationToken);
        if (batch is null) return (null, null, unsupported);
        if (FuturePostDateError(batch) is string future) return (null, null, future);
        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, companyCode, branchCode, batch.TrxDtTime, cancellationToken) is string closed)
            return (null, null, closed);

        var details = await db.IvTrxBatchDetails.AsNoTracking()
            .Where(d => d.BatchId == batch.Id && d.DocumentRevision == documentRevision)
            .ToArrayAsync(cancellationToken);
        if (details.Length != 1) return (null, null, unsupported);
        var detail = details[0];
        if (detail.ToStdQty is not decimal qty || qty <= 0m || IvQty.Round(qty) != qty
            || string.IsNullOrWhiteSpace(detail.ICode)
            || string.IsNullOrWhiteSpace(detail.ToStdUom)
            || !string.IsNullOrWhiteSpace(detail.ToLotNo)
            || detail.ToLotId is > 0)
            return (null, null, unsupported);

        var itemCode = detail.ICode.Trim();
        var baseUom = detail.ToStdUom.Trim();
        var master = await db.IvStockMasters.AsNoTracking().SingleOrDefaultAsync(m =>
            m.CompanyCode == companyCode && m.ICode == itemCode, cancellationToken);
        if (master is null || !master.IsActive || !master.StockControl || master.LotControl)
            return (null, null, unsupported);

        var balance = await db.IvBalLocs.AsNoTracking().SingleOrDefaultAsync(b =>
            b.Id == destinationBalanceId && b.CompanyCode == companyCode && b.BranchCode == branchCode, cancellationToken);
        if (balance is null || balance.ICode != itemCode || balance.LotId is > 0 || !string.IsNullOrWhiteSpace(balance.LotNo))
            return (null, null, unsupported);

        var method = await db.StockCostStates.AsNoTracking().Where(s =>
            s.CompanyCode == companyCode && s.BranchCode == branchCode && s.ItemCode == itemCode)
            .Select(s => s.CostMethod).SingleOrDefaultAsync(cancellationToken);
        if (method is not (StockCostMethods.MovingAverage or StockCostMethods.Fifo or StockCostMethods.Standard))
            return (null, null, unsupported);

        try
        {
            var physical = await StockReplayInventoryCandidatePlanner.BuildSingleAsync(
                db, companyCode, branchCode, destinationBalanceId,
                batch.TrxDtTime, qty, cancellationToken);
            if (physical.LaterEvents.Any(e => e.Key.ClassPriority == StockReplayEventKey.CountClass || e.AbsoluteCountQty is not null))
                return (null, null, "Backdated Production Stock Return cannot yet cross a later stock count.");

            if (method == StockCostMethods.MovingAverage)
            {
                if (await HasUnresolvedReversedSaleValueAsync(db, companyCode, branchCode, [itemCode], batch.TrxDtTime, cancellationToken))
                    return (null, null, "This Production Stock Return has an existing reversed-sale cost correction that needs reconciliation.");
                var candidate = new StockReplayWacEvent(
                    physical.Candidate.EventId, physical.Candidate.Key,
                    0m, 0m, physical.Candidate.SignedDelta,
                    FixedSignedValue: exactReturnValue);
                var financial = await StockReplayWacInsertionPlanner.BuildAsync(
                    db, companyCode, branchCode, itemCode, physical, candidate, cancellationToken);
                if (await CheckSimpleWacTailAsync(db, financial.Tail.LaterEvents, batch.TrxDtTime, cancellationToken) is string tailErr)
                    return (null, null, tailErr);
                return (new ProductionStockReturnReplayPlan
                {
                    Db = db, Transaction = transaction, Reversal = false,
                    CostMethod = StockCostMethods.MovingAverage,
                    BatchId = batch.Id, BatchNo = batchNo, DocumentRevision = documentRevision,
                    DetailId = detail.Id, BalLocId = destinationBalanceId,
                    ItemCode = itemCode, BaseUom = baseUom, Quantity = qty,
                    ExactReturnValue = exactReturnValue, EffectiveAt = batch.TrxDtTime,
                    WacInsert = financial,
                    Fingerprint = ProductionReturnPlanFingerprint(financial.PlanHash, exactReturnValue)
                }, batch.TrxDtTime, null);
            }

            if (method == StockCostMethods.Fifo)
            {
                var financial = await StockReplayFifoInsertionPlanner.BuildAsync(
                    db, companyCode, branchCode, itemCode, physical,
                    exactReturnValue, baseUom, cancellationToken);
                if (await CheckSimpleFifoInventoryTailAsync(db, financial, physical.Candidate.Key, cancellationToken) is string tailErr)
                    return (null, null, tailErr);
                return (new ProductionStockReturnReplayPlan
                {
                    Db = db, Transaction = transaction, Reversal = false,
                    CostMethod = StockCostMethods.Fifo,
                    BatchId = batch.Id, BatchNo = batchNo, DocumentRevision = documentRevision,
                    DetailId = detail.Id, BalLocId = destinationBalanceId,
                    ItemCode = itemCode, BaseUom = baseUom, Quantity = qty,
                    ExactReturnValue = exactReturnValue, EffectiveAt = batch.TrxDtTime,
                    FifoInsert = financial,
                    Fingerprint = ProductionReturnPlanFingerprint(financial.PlanHash, exactReturnValue)
                }, batch.TrxDtTime, null);
            }

            var key = physical.Candidate.Key;
            var tail = await StockReplayStandardFinancialTailReader.ReadLaterAsync(
                db, companyCode, branchCode, itemCode, key, cancellationToken);
            if (!tail.CurrentQuantityByPile.TryGetValue(destinationBalanceId, out var currentPileQty)
                || currentPileQty != physical.CurrentQuantity)
                return (null, null, "The Standard Production Stock Return item tail differs from its destination pile.");
            var revision = await new ItemStandardCostResolver().ResolveAsync(
                db, companyCode, branchCode, itemCode, batch.TrxDtTime, cancellationToken);
            var stdCandidate = new StockReplayStandardEvent(
                physical.Candidate.EventId, key, StockReplayStandardEventKinds.Movement,
                0m, 0m, qty, revision.TotalStandardCost, revision.Id);
            await StockReplayStandardRevisionAuthority.ValidateAsync(
                db, companyCode, branchCode, itemCode, stdCandidate, tail.LaterEvents, cancellationToken);
            var projection = StockReplayStandardTailProjector.SimulateSinglePileInsertion(tail, physical, stdCandidate);
            var stdAmount = StockLedgerPrecision.Money(qty * revision.TotalStandardCost);
            if (physical.Projection.FinalQuantity != physical.CurrentQuantity + qty
                || projection.FinalQuantity != tail.CurrentQuantity + qty
                || projection.FinalValue != tail.CurrentValue + stdAmount
                || tail.LaterEvents.Count != projection.LaterSteps.Count
                || tail.LaterEvents.Zip(projection.LaterSteps).Any(p =>
                    p.First.OldSignedQuantity != p.Second.SignedQuantity || p.First.OldSignedValue != p.Second.SignedValue)
                || StockReplayFifoTransferTailGuard.ChangesPhysicalTail(physical)
                || tail.LaterEvents.Count == 0 && physical.LaterEvents.Count != 0)
                return (null, null, "The Standard Production Stock Return changes a later movement.");
            if (tail.LaterEvents.Count > 0
                && await CheckStandardTransferDescendantsAsync(db, companyCode, branchCode, itemCode,
                    key, tail.LaterEvents, cancellationToken) is string stdTailErr)
                return (null, null, stdTailErr);
            return (new ProductionStockReturnReplayPlan
            {
                Db = db, Transaction = transaction, Reversal = false,
                CostMethod = StockCostMethods.Standard,
                BatchId = batch.Id, BatchNo = batchNo, DocumentRevision = documentRevision,
                DetailId = detail.Id, BalLocId = destinationBalanceId,
                ItemCode = itemCode, BaseUom = baseUom, Quantity = qty,
                ExactReturnValue = exactReturnValue, EffectiveAt = batch.TrxDtTime,
                StandardInsertPhysical = physical, StandardInsertTail = tail, StandardRevision = revision,
                StandardInsertProjection = projection,
                Fingerprint = ProductionReturnPlanFingerprint(physical.PlanHash, exactReturnValue, revision.Id)
            }, batch.TrxDtTime, null);
        }
        catch (StockLedgerException ex) { return (null, null, ex.Error.Message); }
        catch (ArgumentException) { return (null, null, unsupported); }
    }

    private async Task<(ProductionStockReturnReplayPlan? Plan, DateTime? OriginalEffectiveAt, string? Error)>
        PrepareProductionStockReturnRollbackAsync(
            AppDbContext db, object transaction, string companyCode, string branchCode,
            int batchNo, int documentRevision, int destinationBalanceId, long? originalPostingId,
            CancellationToken cancellationToken)
    {
        const string unsupported = "Backdated Production Stock Return rollback currently supports one posted non-lot line across WAC, FIFO, or Standard Cost.";
        if (originalPostingId is not long postingId || postingId <= 0 || destinationBalanceId <= 0)
            return (null, null, unsupported);

        var batch = await db.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo && b.TrxType == IvTrxTypes.ProductionStockReturn
            && b.BatchStatus == IvBatchStatuses.Posted
            && b.DeletedAtUtc == null && b.ForceCloseDate == null, cancellationToken);
        if (batch is null) return (null, null, unsupported);

        var originals = await db.IvTrxHistories.AsNoTracking()
            .Where(h => h.CompanyCode == companyCode && h.BranchCode == branchCode
                && h.BatchNo == batchNo && h.StockPostingId == postingId
                && h.EntryRole == "ORIGINAL" && h.LedgerVersion == 2
                && !db.IvTrxHistories.Any(r => r.ReversesHistoryId == h.Id))
            .ToArrayAsync(cancellationToken);
        if (originals.Length != 1
            || originals[0].ToBalLocId != destinationBalanceId
            || originals[0].ToStdQty is not decimal originalQty || originalQty <= 0m
            || string.IsNullOrWhiteSpace(originals[0].ICode)
            || originals[0].ToLotId is > 0 || !string.IsNullOrWhiteSpace(originals[0].ToLotNo))
            return (null, null, unsupported);

        var original = originals[0];
        var itemCode = original.ICode!;
        var master = await db.IvStockMasters.AsNoTracking().SingleOrDefaultAsync(m =>
            m.CompanyCode == companyCode && m.ICode == itemCode, cancellationToken);
        if (master is null || !master.IsActive || !master.StockControl || master.LotControl)
            return (null, null, unsupported);

        var owner = await db.StockPostings.AsNoTracking().SingleOrDefaultAsync(p => p.Id == postingId, cancellationToken);
        if (owner is null || owner.SealedAtUtc is null || owner.CompanyCode != companyCode || owner.BranchCode != branchCode
            || owner.SourceDocumentType != ProductionDocumentTypes.ProductionStockReturn)
            return (null, null, unsupported);
        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, companyCode, branchCode, owner.EffectiveAt, cancellationToken) is string closed)
            return (null, null, closed);

        var method = await db.StockCostStates.AsNoTracking().Where(s =>
            s.CompanyCode == companyCode && s.BranchCode == branchCode && s.ItemCode == itemCode)
            .Select(s => s.CostMethod).SingleOrDefaultAsync(cancellationToken);
        if (method is not (StockCostMethods.MovingAverage or StockCostMethods.Fifo or StockCostMethods.Standard))
            return (null, null, unsupported);

        try
        {
            var key = new StockReplayEventKey(owner.EffectiveAt, StockReplayEventKey.OrdinaryClass,
                owner.PostingSequence, $"H{original.Id:D10}", 0);
            var removed = new StockReplayPhysicalEvent(original.Id, key, originalQty);
            var physical = await StockReplayPhysicalPlanner.BuildRemovalAsync(
                db, companyCode, branchCode, destinationBalanceId, removed, cancellationToken);
            if (physical.LaterEvents.Any(e => e.Key.ClassPriority == StockReplayEventKey.CountClass || e.AbsoluteCountQty is not null))
                return (null, null, "Backdated Production Stock Return rollback cannot yet cross a later stock count.");

            var qaError = await _qaPhysical.AssertRemainingCoversHoldsAsync(
                db, companyCode, branchCode, destinationBalanceId, physical.Projection.FinalQuantity, cancellationToken);
            if (qaError is not null)
                return (null, null, qaError);

            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, companyCode, branchCode, [original], cancellationToken))[original.Id];
            if (active.Count != 1 || active[0].StockPostingId != owner.Id
                || active[0].OriginalValuationFactId is not null
                || active[0].MovementCode != "PRODUCTION_STOCK_RETURN_IN"
                || active[0].Direction != 1
                || active[0].BaseQty != originalQty
                || active[0].CostMethod != method)
                return (null, null, unsupported);
            var activeFact = active[0];

            // Refuse direct rollback across later tails if a prior receipt replay appended
            // value-only PRODUCTION_RETURN_VALUE adjustments onto this return's origin fact.
            if (await db.StockValuationFacts.AsNoTracking().AnyAsync(f =>
                    f.CompanyCode == companyCode && f.BranchCode == branchCode
                    && f.InventoryHistoryId == null && f.OriginalValuationFactId == activeFact.Id,
                    cancellationToken))
                return (null, null, "The posted return has value-only replay adjustments and cannot roll back directly across later movements.");

            if (method == StockCostMethods.MovingAverage)
            {
                if (activeFact.ValuationSource != StockValuationSources.ProductionActual)
                    return (null, null, unsupported);
                var financial = await StockReplayWacRemovalPlanner.BuildAsync(
                    db, companyCode, branchCode, itemCode, physical, cancellationToken);
                if (financial.Tail.LaterEvents.Count > 0
                    && await CheckSimpleWacTailAsync(db, financial.Tail.LaterEvents, owner.EffectiveAt, cancellationToken) is string tailErr)
                    return (null, null, tailErr);
                return (new ProductionStockReturnReplayPlan
                {
                    Db = db, Transaction = transaction, Reversal = true,
                    CostMethod = StockCostMethods.MovingAverage,
                    BatchId = batch.Id, BatchNo = batchNo, DocumentRevision = documentRevision,
                    BalLocId = destinationBalanceId, ItemCode = itemCode, Quantity = originalQty,
                    ExactReturnValue = activeFact.CostAmount, EffectiveAt = owner.EffectiveAt,
                    OriginalPostingId = owner.Id, OriginalHistoryId = original.Id, OriginalFactId = activeFact.Id,
                    WacRemoval = financial, Fingerprint = financial.PlanHash
                }, owner.EffectiveAt, null);
            }

            if (method == StockCostMethods.Fifo)
            {
                if (activeFact.ValuationSource != StockValuationSources.ProductionActual)
                    return (null, null, unsupported);
                var financial = await StockReplayFifoRemovalPlanner.BuildAsync(
                    db, companyCode, branchCode, itemCode, physical, cancellationToken);
                if (await CheckSimpleFifoInventoryTailAsync(db, itemCode,
                        financial.Snapshot, financial.Projection, key, cancellationToken) is string tailErr)
                    return (null, null, tailErr);
                return (new ProductionStockReturnReplayPlan
                {
                    Db = db, Transaction = transaction, Reversal = true,
                    CostMethod = StockCostMethods.Fifo,
                    BatchId = batch.Id, BatchNo = batchNo, DocumentRevision = documentRevision,
                    BalLocId = destinationBalanceId, ItemCode = itemCode, Quantity = originalQty,
                    ExactReturnValue = activeFact.CostAmount, EffectiveAt = owner.EffectiveAt,
                    OriginalPostingId = owner.Id, OriginalHistoryId = original.Id, OriginalFactId = activeFact.Id,
                    FifoRemoval = financial, Fingerprint = financial.PlanHash
                }, owner.EffectiveAt, null);
            }

            if (activeFact.ValuationSource != StockValuationSources.Standard)
                return (null, null, unsupported);
            var variances = await db.ProductionStandardCostVariances.AsNoTracking()
                .Where(v => v.CompanyCode == companyCode && v.BranchCode == branchCode
                    && v.InventoryValuationFactId == activeFact.Id && v.ReversesVarianceId == null
                    && !db.ProductionStandardCostVariances.Any(r => r.ReversesVarianceId == v.Id))
                .ToArrayAsync(cancellationToken);
            if (variances.Length != 1)
                return (null, null, unsupported);

            var tail = await StockReplayStandardFinancialTailReader.ReadLaterAsync(
                db, companyCode, branchCode, itemCode, key, cancellationToken);
            var revision = await new ItemStandardCostResolver().ResolveAsync(
                db, companyCode, branchCode, itemCode, original.TrxDtTime, cancellationToken);
            var stdOriginal = StockReplayStandardHistoryEventFactory.Create(original, original.Id, key, active, revision);
            await StockReplayStandardRevisionAuthority.ValidateAsync(
                db, companyCode, branchCode, itemCode, stdOriginal, tail.LaterEvents, cancellationToken);
            var stdAmount = StockLedgerPrecision.Money(originalQty * revision.TotalStandardCost);
            var projection = StockReplayStandardTailProjector.SimulateSinglePileRemoval(tail, physical, stdOriginal);
            if (activeFact.CostAmount != stdAmount || activeFact.BaseCostAmount != stdAmount
                || physical.Projection.FinalQuantity != physical.CurrentQuantity - originalQty
                || projection.FinalQuantity != tail.CurrentQuantity - originalQty
                || projection.FinalValue != tail.CurrentValue - stdAmount
                || tail.LaterEvents.Count != projection.LaterSteps.Count
                || tail.LaterEvents.Zip(projection.LaterSteps).Any(p =>
                    p.First.OldSignedQuantity != p.Second.SignedQuantity || p.First.OldSignedValue != p.Second.SignedValue)
                || StockReplayFifoTransferTailGuard.ChangesPhysicalTail(physical)
                || tail.LaterEvents.Count == 0 && physical.LaterEvents.Count != 0)
                return (null, null, "The Standard Production Stock Return rollback changes a later movement.");
            if (tail.LaterEvents.Count > 0
                && await CheckStandardTransferDescendantsAsync(db, companyCode, branchCode, itemCode,
                    key, tail.LaterEvents, cancellationToken) is string stdTailErr)
                return (null, null, stdTailErr);
            return (new ProductionStockReturnReplayPlan
            {
                Db = db, Transaction = transaction, Reversal = true,
                CostMethod = StockCostMethods.Standard,
                BatchId = batch.Id, BatchNo = batchNo, DocumentRevision = documentRevision,
                BalLocId = destinationBalanceId, ItemCode = itemCode, Quantity = originalQty,
                ExactReturnValue = variances[0].ActualProductionValue, EffectiveAt = owner.EffectiveAt,
                OriginalPostingId = owner.Id, OriginalHistoryId = original.Id, OriginalFactId = activeFact.Id,
                OriginalStandardVarianceId = variances[0].Id,
                StandardRemovalPhysical = physical, StandardRemovalTail = tail, StandardRevision = revision,
                StandardRemovalProjection = projection, Fingerprint = physical.PlanHash
            }, owner.EffectiveAt, null);
        }
        catch (StockLedgerException ex) { return (null, null, ex.Error.Message); }
        catch (ArgumentException) { return (null, null, unsupported); }
    }

    public async Task<(IvInventoryPostingBatchResult Result, IvTrxHistory? History)>
        PostProductionStockReturnReplayInTransactionAsync(
            StockPostingContext? root, AppDbContext db, string companyCode, string branchCode,
            string userId, int batchNo, ProductionStockReturnReplayPlan plan,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(plan);
        if (root is null || _coordinator is null || !ReferenceEquals(root.Db, db)
            || !ReferenceEquals(plan.Db, db) || !ReferenceEquals(plan.Transaction, db.Database.CurrentTransaction)
            || plan.Reversal || plan.BatchNo != batchNo)
            return (IvInventoryPostingBatchResult.Fail(batchNo, "Production Stock Return replay requires its prepared posting root."), null);

        try
        {
            var currentBatch = await _posting.LockBatchForUpdateAsync(db, companyCode, branchCode, batchNo, cancellationToken);
            if (currentBatch is null || currentBatch.Id != plan.BatchId
                || currentBatch.TrxType != IvTrxTypes.ProductionStockReturn
                || currentBatch.BatchStatus != IvBatchStatuses.New
                || currentBatch.TrxDtTime != plan.EffectiveAt)
                return (IvInventoryPostingBatchResult.Fail(batchNo, "The Production Stock Return batch changed before posting."), null);
            root.CostMethod = plan.CostMethod;

            var detail = await db.IvTrxBatchDetails.SingleOrDefaultAsync(
                d => d.Id == plan.DetailId && d.BatchId == currentBatch.Id && d.DocumentRevision == plan.DocumentRevision,
                cancellationToken);
            if (detail is null || detail.ToStdQty != plan.Quantity
                || !string.Equals(detail.ICode, plan.ItemCode, StringComparison.OrdinalIgnoreCase))
                return (IvInventoryPostingBatchResult.Fail(batchNo, "The Production Stock Return line changed before posting."), null);

            var physical = plan.CostMethod switch
            {
                StockCostMethods.MovingAverage => plan.WacInsert!.PhysicalPlan,
                StockCostMethods.Fifo => plan.FifoInsert!.PhysicalPlan,
                _ => plan.StandardInsertPhysical!
            };
            var balance = await db.IvBalLocs.SingleAsync(b =>
                b.Id == plan.BalLocId && b.CompanyCode == companyCode && b.BranchCode == branchCode, cancellationToken);
            if (balance.ICode != plan.ItemCode || balance.StdQty != physical.CurrentQuantity
                || !balance.RowVersion.SequenceEqual(physical.BalanceRowVersion))
                return (IvInventoryPostingBatchResult.Fail(batchNo, "The Production Stock Return destination pile changed before posting."), null);

            if (await db.IvTrxHistories.AsNoTracking().AnyAsync(h =>
                    h.CompanyCode == companyCode && h.BranchCode == branchCode
                    && ((h.BatchNo == batchNo && h.DocumentRevision == detail.DocumentRevision)
                        || h.StockPostingId == root.Posting.Id), cancellationToken))
                return (IvInventoryPostingBatchResult.Fail(batchNo, "The Production Stock Return batch already has posted history for this revision."), null);

            StockReplayWacWritePermit? wacPermit = null;
            StockReplayFifoWritePermit? fifoPermit = null;
            if (plan.CostMethod == StockCostMethods.MovingAverage)
                wacPermit = await StockReplayWacInsertionPlanner.PrepareWithinRootAsync(root, plan.WacInsert!, cancellationToken);
            else if (plan.CostMethod == StockCostMethods.Fifo)
                fifoPermit = await StockReplayFifoInsertionPlanner.PrepareWithinRootAsync(root, plan.FifoInsert!, cancellationToken);

            var baseCurrency = await db.Companies.AsNoTracking()
                .Where(c => c.CompanyCode == companyCode).Select(c => c.CurrencyCode)
                .SingleOrDefaultAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(baseCurrency))
                return (IvInventoryPostingBatchResult.Fail(batchNo, "Company base currency is missing."), null);

            var now = DateTime.UtcNow;
            var uid = Truncate(userId, 10);
            var factAmount = plan.CostMethod == StockCostMethods.Standard
                ? StockLedgerPrecision.Money(plan.Quantity * plan.StandardRevision!.TotalStandardCost)
                : plan.ExactReturnValue;
            var factUnitCost = plan.CostMethod == StockCostMethods.Standard
                ? plan.StandardRevision!.TotalStandardCost
                : StockLedgerPrecision.Money(plan.ExactReturnValue / plan.Quantity);
            var valuationSource = plan.CostMethod == StockCostMethods.Standard
                ? StockValuationSources.Standard
                : StockValuationSources.ProductionActual;

            balance.StdQty = physical.Projection.FinalQuantity;
            balance.TransDate = physical.LaterEvents.Count == 0
                ? plan.EffectiveAt
                : physical.LaterEvents.Max(e => e.Key.EffectiveAt);
            balance.ModifiedDate = now;
            detail.ToBalLocId = balance.Id;
            detail.ToLotId = balance.LotId;

            var history = new IvTrxHistory
            {
                CompanyCode = companyCode, BranchCode = branchCode,
                BatchNo = batchNo, TrxLineNo = detail.TrxLineNo,
                TrxType = IvTrxTypes.ProductionStockReturn,
                BatchStatus = IvBatchStatuses.Posted, RefNo = currentBatch.RefNo,
                ProdCode = detail.ProdCode ?? detail.ICode,
                ProdDesc = detail.ProdDesc ?? detail.IDesc,
                ICode = plan.ItemCode, IDesc = detail.IDesc,
                ToWarehouse = detail.ToWarehouse, ToLocation = detail.ToLocation,
                ToLotNo = detail.ToLotNo, ToStdQty = detail.ToStdQty,
                ToStdUom = detail.ToStdUom, ToPurQty = detail.ToPurQty, ToPurUom = detail.ToPurUom,
                IStatus = detail.IStatus, Remarks = detail.Remarks,
                UnitPrice = detail.UnitPrice, Cost = detail.Cost,
                CostPrice = detail.CostPrice, BaseUnitPrices = detail.BaseUnitPrices,
                PriceEvidence = "PRTN_EXACT_BASE_CURRENCY",
                ExactTransferredValue = plan.ExactReturnValue,
                EvidenceBaseQty = plan.Quantity,
                EvidenceBaseUom = plan.BaseUom,
                LocationCode = detail.LocationCode,
                ToBalLocId = balance.Id, ToLotId = balance.LotId,
                CreatedDate = now, CreatedBy = uid
            };
            new IvInventoryHistoryWriter().StampGeneration(root, [history], root.Posting.DocumentRevision);
            db.IvTrxHistories.Add(history);
            await db.SaveChangesAsync(cancellationToken);

            var sourceLine = history.TrxLineNo.ToString(CultureInfo.InvariantCulture);
            var fact = new StockValuationFact
            {
                CompanyCode = companyCode, BranchCode = branchCode,
                LedgerEpochId = root.Epoch.Id,
                StockPostingId = root.Posting.Id, PostingLineNo = 1, SplitOrdinal = 0,
                SourceLineId = $"{root.Posting.SourceDocumentType}:{root.Posting.SourceDocumentId}:{sourceLine}:1:0",
                SourceDocumentType = root.Posting.SourceDocumentType,
                SourceDocumentId = root.Posting.SourceDocumentId,
                SourceDocumentNo = root.Posting.SourceDocumentNo,
                SourceDocumentLine = sourceLine,
                EffectiveAt = plan.EffectiveAt, BusinessDate = root.Posting.BusinessDate,
                PeriodKey = root.Posting.PeriodKey, ItemCode = plan.ItemCode,
                WarehouseCode = string.IsNullOrWhiteSpace(history.ToWarehouse) ? null : history.ToWarehouse.Trim(),
                LocationCode = string.IsNullOrWhiteSpace(history.ToLocation) ? null : history.ToLocation.Trim(),
                LotId = balance.LotId, LotNo = balance.LotNo,
                ItemStatus = string.IsNullOrWhiteSpace(history.IStatus) ? null : history.IStatus.Trim(),
                BaseUom = plan.BaseUom, MovementCode = "PRODUCTION_STOCK_RETURN_IN",
                Direction = 1, BaseQty = plan.Quantity,
                CostMethod = plan.CostMethod, UnitCost = factUnitCost, CostAmount = factAmount,
                BaseCurrency = baseCurrency, BaseCostAmount = factAmount,
                ValuationSource = valuationSource, ValuationStatus = StockValuationStatuses.Valued,
                ValuationVersion = 1, InventoryHistoryId = history.Id, ToBalLocId = balance.Id,
                ProductionPostingLinkId = root.Posting.ProductionPostingLinkId,
                CreatedAtUtc = now, CreatedBy = root.UserId
            };
            db.StockValuationFacts.Add(fact);
            history.ValuationStatus = StockValuationStatuses.Valued;

            if (plan.CostMethod == StockCostMethods.MovingAverage)
            {
                await db.SaveChangesAsync(cancellationToken);
                var tail = await StockReplayWacTailRepricingWriter.AppendPreparedInsertionTailAsync(
                    root, wacPermit!, plan.WacInsert!, 2, cancellationToken);
                await StockReplayWacCostStateWriter.ApplyAsync(root, wacPermit!, cancellationToken);
                return (new IvInventoryPostingBatchResult
                {
                    BatchNo = batchNo, Succeeded = true, OperationId = root.Posting.RequestId,
                    ReplayActiveHistoryIds = new[] { history.Id }.Concat(tail.RepricedHistoryIds).Distinct().ToArray()
                }, history);
            }

            if (plan.CostMethod == StockCostMethods.Fifo)
            {
                var layer = new StockFifoLayer
                {
                    CompanyCode = companyCode, BranchCode = branchCode,
                    ItemCode = plan.ItemCode, BaseUom = plan.BaseUom,
                    OriginValuationFact = fact, OriginStockPosting = root.Posting,
                    ReceiptEffectiveAt = plan.EffectiveAt,
                    OriginalQty = plan.Quantity, RemainingQty = plan.Quantity,
                    OriginalValue = factAmount, AccumulatedAdjustment = 0m,
                    RemainingValue = factAmount, CurrentUnitCost = factUnitCost,
                    SourceDocumentType = fact.SourceDocumentType,
                    SourceDocumentNo = fact.SourceDocumentNo,
                    SourceDocumentLine = fact.SourceDocumentLine,
                    WarehouseCode = fact.WarehouseCode, Status = StockFifoLayerStatuses.Open
                };
                db.StockFifoLayers.Add(layer);
                await db.SaveChangesAsync(cancellationToken);
                var receipt = new StockReplayFifoMrReceiptValuation(history.Id, fact.Id, layer.Id);
                var changed = StockReplayFifoMiRootWriter.ChangedIssues(plan.FifoInsert!.Projection);
                var required = new List<int>(changed.Count + 1) { history.Id };
                var lineNo = 2;
                foreach (var issue in changed)
                {
                    var replacements = issue.DepletesPool
                        ? await StockReplayFifoIssueRepricingWriter.AppendAsync(
                            root, plan.FifoInsert, fifoPermit!, issue.Key, lineNo, lineNo + 1, receipt.LayerId, cancellationToken)
                        : await StockReplayFifoTransferRepricingWriter.AppendAsync(
                            root, plan.FifoInsert, fifoPermit!, issue.Key, lineNo, lineNo + 1, receipt.LayerId, cancellationToken);
                    if (replacements.Count == 0)
                        return (IvInventoryPostingBatchResult.Fail(batchNo, "A changed FIFO issue produced no replacement generation."), null);
                    required.Add(StockReplayFifoMiRootWriter.HistoryId(issue.Key));
                    lineNo += 2;
                }
                await StockReplayFifoStateWriter.ApplyMiscReceiptInsertionAsync(
                    root, plan.FifoInsert, fifoPermit!, receipt, cancellationToken);
                return (new IvInventoryPostingBatchResult
                {
                    BatchNo = batchNo, Succeeded = true, OperationId = root.Posting.RequestId,
                    ReplayActiveHistoryIds = required,
                    SalesReturnCdnFifoVerification = new(plan.FifoInsert, null, fifoPermit!, receipt)
                }, history);
            }

            db.ProductionStandardCostVariances.Add(new ProductionStandardCostVariance
            {
                CompanyCode = companyCode, BranchCode = branchCode,
                StockPostingId = root.Posting.Id,
                ProductionPostingLinkId = root.Posting.ProductionPostingLinkId,
                InventoryValuationFact = fact,
                BaseQty = plan.Quantity,
                ActualProductionValue = plan.ExactReturnValue,
                StandardInventoryValue = factAmount,
                VarianceAmount = StockLedgerPrecision.Money(plan.ExactReturnValue - factAmount),
                ItemCode = plan.ItemCode,
                EffectiveAt = plan.EffectiveAt,
                CreatedAtUtc = now, CreatedBy = root.UserId
            });
            await db.SaveChangesAsync(cancellationToken);
            var stdPermit = new StockReplayStandardWritePermit(
                root, plan.ItemCode, plan.Fingerprint,
                plan.StandardInsertTail!.CurrentQuantity, plan.StandardInsertTail.CurrentValue,
                plan.StandardInsertProjection!.FinalQuantity, plan.StandardInsertProjection.FinalValue,
                ImmutableDictionary<int, decimal>.Empty.Add(plan.BalLocId, physical.Projection.FinalQuantity));
            await StockReplayStandardCostStateWriter.ApplyAsync(root, stdPermit, cancellationToken);
            return (new IvInventoryPostingBatchResult
            {
                BatchNo = batchNo, Succeeded = true, OperationId = root.Posting.RequestId,
                ReplayActiveHistoryIds = [history.Id]
            }, history);
        }
        catch (StockLedgerException ex)
        {
            return (IvInventoryPostingBatchResult.Fail(batchNo, ex.Error.Message), null);
        }
    }

    public async Task<(IvInventoryPostingBatchResult Result, IvTrxHistory? ReversalHistory)>
        RollBackProductionStockReturnReplayInTransactionAsync(
            StockPostingContext? root, AppDbContext db, string companyCode, string branchCode,
            string userId, int batchNo, ProductionStockReturnReplayPlan plan,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(plan);
        if (root is null || _coordinator is null || !ReferenceEquals(root.Db, db)
            || !ReferenceEquals(plan.Db, db) || !ReferenceEquals(plan.Transaction, db.Database.CurrentTransaction)
            || !plan.Reversal || plan.BatchNo != batchNo
            || plan.OriginalPostingId is null || plan.OriginalHistoryId is not int originalHistoryId
            || plan.OriginalFactId is not long originalFactId)
            return (IvInventoryPostingBatchResult.Fail(batchNo, "Production Stock Return rollback replay requires its prepared reversal root."), null);

        try
        {
            var currentBatch = await _posting.LockBatchForUpdateAsync(db, companyCode, branchCode, batchNo, cancellationToken);
            if (currentBatch is null || currentBatch.Id != plan.BatchId
                || currentBatch.TrxType != IvTrxTypes.ProductionStockReturn
                || currentBatch.BatchStatus != IvBatchStatuses.Posted)
                return (IvInventoryPostingBatchResult.Fail(batchNo, "The Production Stock Return batch changed before rollback."), null);
            root.CostMethod = plan.CostMethod;

            var physical = plan.CostMethod switch
            {
                StockCostMethods.MovingAverage => plan.WacRemoval!.PhysicalPlan,
                StockCostMethods.Fifo => plan.FifoRemoval!.PhysicalPlan,
                _ => plan.StandardRemovalPhysical!
            };
            var balance = await db.IvBalLocs.SingleAsync(b =>
                b.Id == plan.BalLocId && b.CompanyCode == companyCode && b.BranchCode == branchCode, cancellationToken);
            if (balance.ICode != plan.ItemCode || balance.StdQty != physical.CurrentQuantity
                || !balance.RowVersion.SequenceEqual(physical.BalanceRowVersion))
                return (IvInventoryPostingBatchResult.Fail(batchNo, "The Production Stock Return destination pile changed before rollback."), null);

            var qaError = await _qaPhysical.AssertRemainingCoversHoldsAsync(
                db, companyCode, branchCode, plan.BalLocId, physical.Projection.FinalQuantity, cancellationToken);
            if (qaError is not null)
                return (IvInventoryPostingBatchResult.Fail(batchNo, qaError), null);

            var original = await db.IvTrxHistories.SingleOrDefaultAsync(h =>
                h.Id == originalHistoryId && h.CompanyCode == companyCode && h.BranchCode == branchCode
                && h.StockPostingId == plan.OriginalPostingId && h.EntryRole == "ORIGINAL", cancellationToken);
            var originalFact = await db.StockValuationFacts.AsNoTracking().SingleOrDefaultAsync(f =>
                f.Id == originalFactId && f.CompanyCode == companyCode && f.BranchCode == branchCode
                && f.StockPostingId == plan.OriginalPostingId && f.InventoryHistoryId == originalHistoryId
                && f.ReversesValuationFactId == null, cancellationToken);
            if (original is null || originalFact is null
                || await db.IvTrxHistories.AsNoTracking().AnyAsync(h => h.ReversesHistoryId == originalHistoryId, cancellationToken)
                || await db.StockValuationFacts.AsNoTracking().AnyAsync(f => f.ReversesValuationFactId == originalFactId, cancellationToken))
                return (IvInventoryPostingBatchResult.Fail(batchNo, "The Production Stock Return history or valuation changed before rollback."), null);

            StockReplayWacWritePermit? wacPermit = null;
            StockReplayFifoWritePermit? fifoPermit = null;
            if (plan.CostMethod == StockCostMethods.MovingAverage)
                wacPermit = await StockReplayWacRemovalPlanner.PrepareWithinRootAsync(root, plan.WacRemoval!, cancellationToken);
            else if (plan.CostMethod == StockCostMethods.Fifo)
                fifoPermit = await StockReplayFifoRemovalPlanner.PrepareWithinRootAsync(root, plan.FifoRemoval!, cancellationToken);

            var now = DateTime.UtcNow;
            balance.StdQty = physical.Projection.FinalQuantity;
            balance.TransDate = physical.LaterEvents.Count == 0
                ? plan.EffectiveAt
                : physical.LaterEvents.Max(e => e.Key.EffectiveAt);
            balance.ModifiedDate = now;

            var reversalHistory = new IvInventoryHistoryWriter()
                .AppendReversal(root, [original], root.Posting.DocumentRevision)
                .Single();
            reversalHistory.ValuationStatus = StockValuationStatuses.Reversed;
            await db.SaveChangesAsync(cancellationToken);

            var reversalFact = new StockValuationFact
            {
                CompanyCode = companyCode, BranchCode = branchCode,
                LedgerEpochId = root.Epoch.Id,
                StockPostingId = root.Posting.Id, PostingLineNo = 1, SplitOrdinal = 0,
                SourceLineId = $"{originalFact.SourceLineId}:REV:{root.Posting.Id}",
                SourceDocumentType = root.Posting.SourceDocumentType,
                SourceDocumentId = root.Posting.SourceDocumentId,
                SourceDocumentNo = root.Posting.SourceDocumentNo,
                SourceDocumentLine = originalFact.SourceDocumentLine,
                EffectiveAt = plan.EffectiveAt, BusinessDate = root.Posting.BusinessDate,
                PeriodKey = root.Posting.PeriodKey, ItemCode = originalFact.ItemCode,
                WarehouseCode = originalFact.WarehouseCode, LocationCode = originalFact.LocationCode,
                LotId = originalFact.LotId, LotNo = originalFact.LotNo, ItemStatus = originalFact.ItemStatus,
                BaseUom = originalFact.BaseUom, MovementCode = "PRODUCTION_STOCK_RETURN_IN_REVERSAL",
                Direction = -1, BaseQty = originalFact.BaseQty,
                CostMethod = originalFact.CostMethod, UnitCost = originalFact.UnitCost,
                CostAmount = originalFact.CostAmount, BaseCurrency = originalFact.BaseCurrency,
                BaseCostAmount = originalFact.BaseCostAmount,
                ValuationSource = StockValuationSources.OriginalReversal,
                ValuationStatus = StockValuationStatuses.Reversed,
                ValuationVersion = originalFact.ValuationVersion,
                InventoryHistoryId = reversalHistory.Id,
                FromBalLocId = reversalHistory.FromBalLocId, ToBalLocId = reversalHistory.ToBalLocId,
                ProductionPostingLinkId = root.Posting.ProductionPostingLinkId,
                OriginalValuationFactId = originalFact.OriginalValuationFactId ?? originalFact.Id,
                ReversesValuationFactId = originalFact.Id,
                CreatedAtUtc = now, CreatedBy = root.UserId
            };
            db.StockValuationFacts.Add(reversalFact);

            if (plan.CostMethod == StockCostMethods.MovingAverage)
            {
                await db.SaveChangesAsync(cancellationToken);
                var tail = await StockReplayWacTailRepricingWriter.AppendPreparedRemovalTailAsync(
                    root, wacPermit!, plan.WacRemoval!, 2, cancellationToken);
                await StockReplayWacCostStateWriter.ApplyAsync(root, wacPermit!, cancellationToken);
                return (new IvInventoryPostingBatchResult
                {
                    BatchNo = batchNo, Succeeded = true, OperationId = root.Posting.RequestId,
                    ReplayActiveHistoryIds = tail.RepricedHistoryIds.Distinct().ToArray()
                }, reversalHistory);
            }

            if (plan.CostMethod == StockCostMethods.Fifo)
            {
                await db.SaveChangesAsync(cancellationToken);
                var changed = StockReplayFifoMiRootWriter.ChangedIssues(plan.FifoRemoval!.Projection);
                var required = new List<int>(changed.Count);
                var lineNo = 2;
                foreach (var issue in changed)
                {
                    var replacements = issue.DepletesPool
                        ? await StockReplayFifoIssueRepricingWriter.AppendAsync(
                            root, plan.FifoRemoval, fifoPermit!, issue.Key, lineNo, lineNo + 1, cancellationToken)
                        : await StockReplayFifoTransferRepricingWriter.AppendAsync(
                            root, plan.FifoRemoval, fifoPermit!, issue.Key, lineNo, lineNo + 1, cancellationToken);
                    if (replacements.Count == 0)
                        return (IvInventoryPostingBatchResult.Fail(batchNo, "A changed FIFO issue produced no replacement generation."), null);
                    required.Add(StockReplayFifoMiRootWriter.HistoryId(issue.Key));
                    lineNo += 2;
                }
                await StockReplayFifoStateWriter.ApplyMiscReceiptRemovalAsync(
                    root, plan.FifoRemoval, fifoPermit!, cancellationToken);
                return (new IvInventoryPostingBatchResult
                {
                    BatchNo = batchNo, Succeeded = true, OperationId = root.Posting.RequestId,
                    ReplayActiveHistoryIds = required,
                    SalesReturnCdnFifoVerification = new(null, plan.FifoRemoval, fifoPermit!, null)
                }, reversalHistory);
            }

            var origVar = await db.ProductionStandardCostVariances.AsNoTracking()
                .SingleOrDefaultAsync(v => v.Id == plan.OriginalStandardVarianceId
                    && v.InventoryValuationFactId == originalFactId && v.ReversesVarianceId == null
                    && !db.ProductionStandardCostVariances.Any(r => r.ReversesVarianceId == v.Id), cancellationToken);
            if (origVar is null)
                return (IvInventoryPostingBatchResult.Fail(batchNo, "The Standard Production Stock Return variance changed before rollback."), null);
            db.ProductionStandardCostVariances.Add(new ProductionStandardCostVariance
            {
                CompanyCode = companyCode, BranchCode = branchCode,
                StockPostingId = root.Posting.Id,
                ProductionPostingLinkId = root.Posting.ProductionPostingLinkId,
                InventoryValuationFact = reversalFact,
                BaseQty = origVar.BaseQty,
                ActualProductionValue = -origVar.ActualProductionValue,
                StandardInventoryValue = -origVar.StandardInventoryValue,
                VarianceAmount = -origVar.VarianceAmount,
                ItemCode = origVar.ItemCode,
                EffectiveAt = root.Posting.EffectiveAt,
                ReversesVarianceId = origVar.Id,
                CreatedAtUtc = now, CreatedBy = root.UserId
            });
            await db.SaveChangesAsync(cancellationToken);
            var stdPermit = new StockReplayStandardWritePermit(
                root, plan.ItemCode, plan.Fingerprint,
                plan.StandardRemovalTail!.CurrentQuantity, plan.StandardRemovalTail.CurrentValue,
                plan.StandardRemovalProjection!.FinalQuantity, plan.StandardRemovalProjection.FinalValue,
                ImmutableDictionary<int, decimal>.Empty.Add(plan.BalLocId, physical.Projection.FinalQuantity));
            await StockReplayStandardCostStateWriter.ApplyAsync(root, stdPermit, cancellationToken);
            return (new IvInventoryPostingBatchResult
            {
                BatchNo = batchNo, Succeeded = true, OperationId = root.Posting.RequestId,
                ReplayActiveHistoryIds = []
            }, reversalHistory);
        }
        catch (StockLedgerException ex)
        {
            return (IvInventoryPostingBatchResult.Fail(batchNo, ex.Error.Message), null);
        }
    }

    private static string ProductionReturnPlanFingerprint(
        string innerHash,
        decimal exactReturnValue,
        long? standardRevisionId = null) =>
        StockPostingFingerprint.Create(new
        {
            innerHash,
            standardRevisionId,
            exactReturnValue
        }, new { }).RequestFingerprint;
}
