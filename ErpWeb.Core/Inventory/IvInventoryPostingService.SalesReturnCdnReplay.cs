using System.Collections.Immutable;
using System.Globalization;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Inventory;

/// <summary>
/// Transaction-bound replay plan for a single-line stock-returning Sales Credit Note
/// (owned Customer Return <c>CR</c> batch) across WAC, FIFO (non-lot), or Standard Cost.
/// </summary>
public sealed class SalesReturnCdnReplayPlan
{
    internal SalesReturnCdnReplayPlan() { }
    internal AppDbContext Db { get; init; } = null!;
    internal object Transaction { get; init; } = null!;
    internal bool Reversal { get; init; }
    internal string CostMethod { get; init; } = StockCostMethods.MovingAverage;
    internal int BatchId { get; init; }
    internal int BatchNo { get; init; }
    internal int DetailId { get; init; }
    internal int BalLocId { get; init; }
    internal string ItemCode { get; init; } = string.Empty;
    internal string BaseUom { get; init; } = string.Empty;
    internal string InvoiceNo { get; init; } = string.Empty;
    internal short InvoiceLine { get; init; }
    internal decimal Quantity { get; init; }
    internal DateTime EffectiveAt { get; init; }
    internal long? OriginalPostingId { get; init; }
    internal int? OriginalHistoryId { get; init; }
    internal long? OriginalFactId { get; init; }
    internal long? OriginalStandardVarianceId { get; init; }
    internal InventoryValuationService.SaleReturnCostResolution? OriginalSaleCost { get; init; }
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

internal sealed record SalesReturnCdnFifoVerification(
    StockReplayFifoInsertionPlan? Insert,
    StockReplayFifoRemovalPlan? Removal,
    StockReplayFifoWritePermit Permit,
    StockReplayFifoMrReceiptValuation? Receipt);

public sealed partial class IvInventoryPostingService
{
    public async Task<(SalesReturnCdnReplayPlan? Plan, DateTime? OriginalEffectiveAt, string? Error)>
        PrepareSalesReturnCdnReplayInTransactionAsync(
            AppDbContext db, string companyCode, string branchCode, int batchNo,
            bool reversal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (_coordinator is null)
            return (null, null, null);
        var transaction = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("An existing transaction is required.");
        await new BranchStockTransactionLock().AcquireAsync(db, companyCode, branchCode, cancellationToken);

        var requiresReplay = reversal
            ? await SalesReturnCdnRequiresRollbackReplayAsync(
                db, companyCode, branchCode, batchNo, cancellationToken)
            : (await StockReplayInventoryRouteSelector.ReadAsync(
                db, companyCode, branchCode, batchNo, IvTrxTypes.CustomerReturn, cancellationToken)).RequiresReplay;
        if (!requiresReplay)
            return (null, null, null);
        if (!_openPeriodBackdatedReplayEnabled)
            return (null, null, reversal
                ? UnsupportedHistoricalInventoryRollback(batchNo, IvTrxTypes.CustomerReturn).ErrorMessage
                : UnsupportedHistoricalInventoryPost(batchNo, IvTrxTypes.CustomerReturn).ErrorMessage);

        return reversal
            ? await PrepareSalesReturnCdnRollbackAsync(db, transaction, companyCode, branchCode, batchNo, cancellationToken)
            : await PrepareSalesReturnCdnPostAsync(db, transaction, companyCode, branchCode, batchNo, cancellationToken);
    }

    private static async Task<bool> SalesReturnCdnRequiresRollbackReplayAsync(
        AppDbContext db, string companyCode, string branchCode, int batchNo,
        CancellationToken cancellationToken)
    {
        var batch = await db.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo && b.TrxType == IvTrxTypes.CustomerReturn
            && b.BatchStatus == IvBatchStatuses.Posted, cancellationToken);
        if (batch is null)
            return false;

        var originals = await db.IvTrxHistories.AsNoTracking()
            .Where(h => h.CompanyCode == companyCode && h.BranchCode == branchCode
                && h.BatchNo == batchNo && h.EntryRole == "ORIGINAL"
                && h.LedgerVersion == 2 && h.StockPostingId != null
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

        var originalHistoryIds = originals.Select(h => h.Id).ToArray();
        var originalFacts = await db.StockValuationFacts.AsNoTracking()
            .Where(f => f.CompanyCode == companyCode && f.BranchCode == branchCode
                && f.InventoryHistoryId.HasValue
                && originalHistoryIds.Contains(f.InventoryHistoryId.Value)
                && f.ReversesValuationFactId == null
                && f.OriginalValuationFactId == null)
            .Select(f => new { f.Id, f.CostMethod, f.MovementCode, f.BaseQty })
            .ToArrayAsync(cancellationToken);
        var originalFactIds = originalFacts.Select(f => f.Id).ToArray();

        // A FIFO SALE_RETURN_IN whose layer has an AccumulatedAdjustment from an earlier
        // MR/GR replay and NO active consumptions is handled directly by InventoryValuationService
        // on the fast path (reversing SALE_RETURN_VALUE and closing the unconsumed return layer
        // without disturbing independent later issues).
        if (originalFacts.Length > 0
            && originalFacts.All(f => f.CostMethod == StockCostMethods.Fifo && f.MovementCode == "SALE_RETURN_IN"))
        {
            var returnLayers = await db.StockFifoLayers.AsNoTracking()
                .Where(l => l.CompanyCode == companyCode && l.BranchCode == branchCode
                    && originalFactIds.Contains(l.OriginValuationFactId))
                .ToArrayAsync(cancellationToken);
            if (returnLayers.Length == originalFacts.Length
                && returnLayers.Any(l => l.AccumulatedAdjustment != 0m))
            {
                var layerIds = returnLayers.Select(l => l.Id).ToArray();
                var hasActiveConsumption = await db.StockFifoLayerConsumptions.AsNoTracking()
                    .AnyAsync(c => layerIds.Contains(c.FifoLayerId)
                        && c.ReversesConsumptionId == null
                        && !db.StockFifoLayerConsumptions.Any(r => r.ReversesConsumptionId == c.Id),
                        cancellationToken);
                if (!hasActiveConsumption
                    && returnLayers.All(l => l.RemainingQty == l.OriginalQty))
                    return false;
            }
        }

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
                // and self-attached same-timestamp SALE_RETURN_VALUE adjustments.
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

    private async Task<(SalesReturnCdnReplayPlan? Plan, DateTime? OriginalEffectiveAt, string? Error)>
        PrepareSalesReturnCdnPostAsync(
            AppDbContext db, object transaction, string companyCode, string branchCode,
            int batchNo, CancellationToken cancellationToken)
    {
        const string unsupported = "Backdated sales stock-return CN currently supports one line into an existing non-lot pile across WAC, FIFO, or Standard Cost.";
        var batch = await db.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo && b.TrxType == IvTrxTypes.CustomerReturn
            && b.BatchStatus == IvBatchStatuses.New
            && b.DeletedAtUtc == null && b.ForceCloseDate == null, cancellationToken);
        if (batch is null) return (null, null, unsupported);
        if (FuturePostDateError(batch) is string future) return (null, null, future);
        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, companyCode, branchCode, batch.TrxDtTime, cancellationToken) is string closed)
            return (null, null, closed);

        var details = await db.IvTrxBatchDetails.AsNoTracking()
            .Where(d => d.BatchId == batch.Id).ToArrayAsync(cancellationToken);
        if (details.Length != 1) return (null, null, unsupported);
        if (await ValidateCustomerReturnInvoiceQuantitiesAsync(
                db, companyCode, branchCode, batch, details, cancellationToken) is string quantityError)
            return (null, null, quantityError);
        var detail = details[0];
        if (detail.ToStdQty is not decimal qty || qty <= 0m || IvQty.Round(qty) != qty
            || string.IsNullOrWhiteSpace(detail.ICode)
            || string.IsNullOrWhiteSpace(detail.ToStdUom)
            || string.IsNullOrWhiteSpace(detail.ToWarehouse)
            || string.IsNullOrWhiteSpace(detail.InvNo)
            || detail.SoLineNo is not > 0
            || !string.IsNullOrWhiteSpace(detail.ToLotNo)
            || detail.ToLotId is > 0)
            return (null, null, unsupported);

        var itemCode = detail.ICode.Trim();
        var baseUom = detail.ToStdUom.Trim();
        var invoiceNo = detail.InvNo.Trim();
        var invoiceLine = detail.SoLineNo.Value;
        var master = await db.IvStockMasters.AsNoTracking().SingleOrDefaultAsync(m =>
            m.CompanyCode == companyCode && m.ICode == itemCode, cancellationToken);
        if (master is null || !master.IsActive || !master.StockControl || master.LotControl)
            return (null, null, unsupported);

        var balLocId = detail.ToBalLocId is > 0
            ? detail.ToBalLocId.Value
            : await StockReplayInventoryReceiptPileLocator.FindUniqueAsync(
                db, companyCode, branchCode, detail, cancellationToken);
        if (balLocId is not int existingBalLocId || existingBalLocId <= 0)
            return (null, null, unsupported);

        var method = await db.StockCostStates.AsNoTracking().Where(s =>
            s.CompanyCode == companyCode && s.BranchCode == branchCode && s.ItemCode == itemCode)
            .Select(s => s.CostMethod).SingleOrDefaultAsync(cancellationToken);
        if (method is not (StockCostMethods.MovingAverage or StockCostMethods.Fifo or StockCostMethods.Standard))
            return (null, null, unsupported);

        try
        {
            var originalSaleCost = await InventoryValuationService.ResolveOriginalSaleCostForReplayAsync(
                db, companyCode, branchCode, itemCode, invoiceNo, invoiceLine, qty, batch.TrxDtTime, cancellationToken);
            var physical = await StockReplayInventoryCandidatePlanner.BuildSingleAsync(
                db, companyCode, branchCode, existingBalLocId,
                batch.TrxDtTime, qty, cancellationToken);
            if (physical.LaterEvents.Any(e => e.Key.ClassPriority == StockReplayEventKey.CountClass || e.AbsoluteCountQty is not null))
                return (null, null, "Backdated sales stock-return CN cannot yet cross a later stock count.");

            if (method == StockCostMethods.MovingAverage)
            {
                if (await HasUnresolvedReversedSaleValueAsync(db, companyCode, branchCode, [itemCode], batch.TrxDtTime, cancellationToken))
                    return (null, null, "This sales stock-return CN has an existing reversed-sale cost correction that needs reconciliation.");
                var candidate = new StockReplayWacEvent(
                    physical.Candidate.EventId, physical.Candidate.Key,
                    0m, 0m, physical.Candidate.SignedDelta,
                    FixedSignedValue: originalSaleCost.TotalCost);
                var financial = await StockReplayWacInsertionPlanner.BuildAsync(
                    db, companyCode, branchCode, itemCode, physical, candidate, cancellationToken);
                if (await CheckSimpleWacTailAsync(db, financial.Tail.LaterEvents, batch.TrxDtTime, cancellationToken) is string tailErr)
                    return (null, null, tailErr);
                return (new SalesReturnCdnReplayPlan
                {
                    Db = db, Transaction = transaction, Reversal = false,
                    CostMethod = StockCostMethods.MovingAverage,
                    BatchId = batch.Id, BatchNo = batchNo, DetailId = detail.Id, BalLocId = existingBalLocId,
                    ItemCode = itemCode, BaseUom = baseUom, InvoiceNo = invoiceNo, InvoiceLine = invoiceLine,
                    Quantity = qty, EffectiveAt = batch.TrxDtTime, OriginalSaleCost = originalSaleCost,
                    WacInsert = financial, Fingerprint = SalesReturnPlanFingerprint(financial.PlanHash, originalSaleCost)
                }, batch.TrxDtTime, null);
            }

            if (method == StockCostMethods.Fifo)
            {
                var financial = await StockReplayFifoInsertionPlanner.BuildAsync(
                    db, companyCode, branchCode, itemCode, physical,
                    originalSaleCost.TotalCost, baseUom, cancellationToken);
                if (await CheckSimpleFifoInventoryTailAsync(db, financial, physical.Candidate.Key, cancellationToken) is string tailErr)
                    return (null, null, tailErr);
                return (new SalesReturnCdnReplayPlan
                {
                    Db = db, Transaction = transaction, Reversal = false,
                    CostMethod = StockCostMethods.Fifo,
                    BatchId = batch.Id, BatchNo = batchNo, DetailId = detail.Id, BalLocId = existingBalLocId,
                    ItemCode = itemCode, BaseUom = baseUom, InvoiceNo = invoiceNo, InvoiceLine = invoiceLine,
                    Quantity = qty, EffectiveAt = batch.TrxDtTime, OriginalSaleCost = originalSaleCost,
                    FifoInsert = financial, Fingerprint = SalesReturnPlanFingerprint(financial.PlanHash, originalSaleCost)
                }, batch.TrxDtTime, null);
            }

            var key = physical.Candidate.Key;
            var tail = await StockReplayStandardFinancialTailReader.ReadLaterAsync(
                db, companyCode, branchCode, itemCode, key, cancellationToken);
            if (!tail.CurrentQuantityByPile.TryGetValue(existingBalLocId, out var currentPileQty)
                || currentPileQty != physical.CurrentQuantity)
                return (null, null, "The Standard sales return item tail differs from its destination pile.");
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
                return (null, null, "The Standard sales stock-return CN changes a later movement.");
            if (tail.LaterEvents.Count > 0
                && await CheckStandardTransferDescendantsAsync(db, companyCode, branchCode, itemCode,
                    key, tail.LaterEvents, cancellationToken) is string stdTailErr)
                return (null, null, stdTailErr);
            return (new SalesReturnCdnReplayPlan
            {
                Db = db, Transaction = transaction, Reversal = false,
                CostMethod = StockCostMethods.Standard,
                BatchId = batch.Id, BatchNo = batchNo, DetailId = detail.Id, BalLocId = existingBalLocId,
                ItemCode = itemCode, BaseUom = baseUom, InvoiceNo = invoiceNo, InvoiceLine = invoiceLine,
                Quantity = qty, EffectiveAt = batch.TrxDtTime, OriginalSaleCost = originalSaleCost,
                StandardInsertPhysical = physical, StandardInsertTail = tail, StandardRevision = revision,
                StandardInsertProjection = projection,
                Fingerprint = SalesReturnPlanFingerprint(physical.PlanHash, originalSaleCost, revision.Id)
            }, batch.TrxDtTime, null);
        }
        catch (StockLedgerException ex) { return (null, null, ex.Error.Message); }
        catch (ArgumentException) { return (null, null, unsupported); }
    }

    private async Task<(SalesReturnCdnReplayPlan? Plan, DateTime? OriginalEffectiveAt, string? Error)>
        PrepareSalesReturnCdnRollbackAsync(
            AppDbContext db, object transaction, string companyCode, string branchCode,
            int batchNo, CancellationToken cancellationToken)
    {
        const string unsupported = "Backdated sales stock-return CN rollback currently supports one posted non-lot line across WAC, FIFO, or Standard Cost.";
        var batch = await db.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo && b.TrxType == IvTrxTypes.CustomerReturn
            && b.BatchStatus == IvBatchStatuses.Posted
            && b.DeletedAtUtc == null && b.ForceCloseDate == null, cancellationToken);
        if (batch is null) return (null, null, unsupported);

        var histories = await _posting.LoadHistoryForBatchAsync(db, companyCode, branchCode, batchNo, cancellationToken);
        if (histories.Count != 1 || histories[0].EntryRole != "ORIGINAL" || histories[0].LedgerVersion != 2
            || histories[0].StockPostingId is not long originalPostingId || originalPostingId <= 0
            || histories[0].ToBalLocId is not int originalBalLocId || originalBalLocId <= 0
            || histories[0].ToStdQty is not decimal originalQty || originalQty <= 0m
            || string.IsNullOrWhiteSpace(histories[0].ICode)
            || histories[0].ToLotId is > 0 || !string.IsNullOrWhiteSpace(histories[0].ToLotNo))
            return (null, null, unsupported);
        var original = histories[0];
        var itemCode = original.ICode!;
        var master = await db.IvStockMasters.AsNoTracking().SingleOrDefaultAsync(m =>
            m.CompanyCode == companyCode && m.ICode == itemCode, cancellationToken);
        if (master is null || !master.IsActive || !master.StockControl || master.LotControl)
            return (null, null, unsupported);

        var owner = await db.StockPostings.AsNoTracking().SingleOrDefaultAsync(p => p.Id == originalPostingId, cancellationToken);
        if (owner is null || owner.SealedAtUtc is null || owner.CompanyCode != companyCode || owner.BranchCode != branchCode)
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
                db, companyCode, branchCode, originalBalLocId, removed, cancellationToken);
            if (physical.LaterEvents.Any(e => e.Key.ClassPriority == StockReplayEventKey.CountClass || e.AbsoluteCountQty is not null))
                return (null, null, "Backdated sales stock-return CN rollback cannot yet cross a later stock count.");

            var qaError = await _qaPhysical.AssertRemainingCoversHoldsAsync(
                db, companyCode, branchCode, originalBalLocId, physical.Projection.FinalQuantity, cancellationToken);
            if (qaError is not null)
                return (null, null, qaError);

            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, companyCode, branchCode, [original], cancellationToken))[original.Id];
            if (active.Count != 1 || active[0].StockPostingId != owner.Id
                || active[0].OriginalValuationFactId is not null
                || active[0].MovementCode != "SALE_RETURN_IN"
                || active[0].Direction != 1
                || active[0].BaseQty != originalQty
                || active[0].CostMethod != method)
                return (null, null, unsupported);
            var activeFact = active[0];
            var activeAllocs = await LoadActiveReturnAllocationsAsync(db, companyCode, branchCode, activeFact.Id, cancellationToken);
            if (activeAllocs.Length == 0)
                return (null, null, unsupported);

            if (method == StockCostMethods.MovingAverage)
            {
                if (activeFact.ValuationSource != StockValuationSources.OriginalSaleReturn)
                    return (null, null, unsupported);
                var financial = await StockReplayWacRemovalPlanner.BuildAsync(
                    db, companyCode, branchCode, itemCode, physical, cancellationToken);
                if (financial.Tail.LaterEvents.Count > 0
                    && await CheckSimpleWacTailAsync(db, financial.Tail.LaterEvents, owner.EffectiveAt, cancellationToken) is string tailErr)
                    return (null, null, tailErr);
                return (new SalesReturnCdnReplayPlan
                {
                    Db = db, Transaction = transaction, Reversal = true,
                    CostMethod = StockCostMethods.MovingAverage,
                    BatchId = batch.Id, BatchNo = batchNo, BalLocId = originalBalLocId,
                    ItemCode = itemCode, Quantity = originalQty, EffectiveAt = owner.EffectiveAt,
                    OriginalPostingId = owner.Id, OriginalHistoryId = original.Id, OriginalFactId = activeFact.Id,
                    WacRemoval = financial, Fingerprint = financial.PlanHash
                }, owner.EffectiveAt, null);
            }

            if (method == StockCostMethods.Fifo)
            {
                if (activeFact.ValuationSource != StockValuationSources.OriginalSaleReturn)
                    return (null, null, unsupported);
                var financial = await StockReplayFifoRemovalPlanner.BuildAsync(
                    db, companyCode, branchCode, itemCode, physical, cancellationToken);
                if (await CheckSimpleFifoInventoryTailAsync(db, itemCode,
                        financial.Snapshot, financial.Projection, key, cancellationToken) is string tailErr)
                    return (null, null, tailErr);
                return (new SalesReturnCdnReplayPlan
                {
                    Db = db, Transaction = transaction, Reversal = true,
                    CostMethod = StockCostMethods.Fifo,
                    BatchId = batch.Id, BatchNo = batchNo, BalLocId = originalBalLocId,
                    ItemCode = itemCode, Quantity = originalQty, EffectiveAt = owner.EffectiveAt,
                    OriginalPostingId = owner.Id, OriginalHistoryId = original.Id, OriginalFactId = activeFact.Id,
                    FifoRemoval = financial, Fingerprint = financial.PlanHash
                }, owner.EffectiveAt, null);
            }

            if (activeFact.ValuationSource != StockValuationSources.Standard)
                return (null, null, unsupported);
            var variances = await db.SalesReturnStandardCostVariances.AsNoTracking()
                .Where(v => v.CompanyCode == companyCode && v.BranchCode == branchCode
                    && v.ReturnValuationFactId == activeFact.Id && v.ReversesVarianceId == null
                    && !db.SalesReturnStandardCostVariances.Any(r => r.ReversesVarianceId == v.Id))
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
                return (null, null, "The Standard sales stock-return CN rollback changes a later movement.");
            if (tail.LaterEvents.Count > 0
                && await CheckStandardTransferDescendantsAsync(db, companyCode, branchCode, itemCode,
                    key, tail.LaterEvents, cancellationToken) is string stdTailErr)
                return (null, null, stdTailErr);
            return (new SalesReturnCdnReplayPlan
            {
                Db = db, Transaction = transaction, Reversal = true,
                CostMethod = StockCostMethods.Standard,
                BatchId = batch.Id, BatchNo = batchNo, BalLocId = originalBalLocId,
                ItemCode = itemCode, Quantity = originalQty, EffectiveAt = owner.EffectiveAt,
                OriginalPostingId = owner.Id, OriginalHistoryId = original.Id, OriginalFactId = activeFact.Id,
                OriginalStandardVarianceId = variances[0].Id,
                StandardRemovalPhysical = physical, StandardRemovalTail = tail, StandardRevision = revision,
                StandardRemovalProjection = projection, Fingerprint = physical.PlanHash
            }, owner.EffectiveAt, null);
        }
        catch (StockLedgerException ex) { return (null, null, ex.Error.Message); }
        catch (ArgumentException) { return (null, null, unsupported); }
    }

    public async Task<IvInventoryPostingBatchResult> PostSalesReturnCdnReplayInTransactionAsync(
        StockPostingContext? root, AppDbContext db, string companyCode, string branchCode,
        string userId, int batchNo, SalesReturnCdnReplayPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(plan);
        if (root is null || _coordinator is null || !ReferenceEquals(root.Db, db)
            || !ReferenceEquals(plan.Db, db) || !ReferenceEquals(plan.Transaction, db.Database.CurrentTransaction)
            || plan.Reversal || plan.BatchNo != batchNo)
            return IvInventoryPostingBatchResult.Fail(batchNo, "Sales stock-return CN replay requires its prepared posting root.");

        try
        {
            var currentBatch = await _posting.LockBatchForUpdateAsync(db, companyCode, branchCode, batchNo, cancellationToken);
            if (currentBatch is null || currentBatch.Id != plan.BatchId
                || currentBatch.TrxType != IvTrxTypes.CustomerReturn
                || currentBatch.BatchStatus != IvBatchStatuses.New
                || currentBatch.TrxDtTime != plan.EffectiveAt)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The sales stock-return CN batch changed before posting.");
            root.CostMethod = plan.CostMethod;

            var detail = await db.IvTrxBatchDetails.SingleOrDefaultAsync(
                d => d.Id == plan.DetailId && d.BatchId == currentBatch.Id, cancellationToken);
            if (detail is null || detail.ToStdQty != plan.Quantity
                || !string.Equals(detail.ICode, plan.ItemCode, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(detail.InvNo, plan.InvoiceNo, StringComparison.OrdinalIgnoreCase)
                || detail.SoLineNo != plan.InvoiceLine)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The sales stock-return CN line changed before posting.");

            if (await ValidateCustomerReturnInvoiceQuantitiesAsync(
                    db, companyCode, branchCode, currentBatch, [detail], cancellationToken) is string quantityError)
                return IvInventoryPostingBatchResult.Fail(batchNo, quantityError);

            var currentSaleCost = await InventoryValuationService.ResolveOriginalSaleCostForReplayAsync(
                db, companyCode, branchCode, plan.ItemCode, plan.InvoiceNo, plan.InvoiceLine,
                plan.Quantity, plan.EffectiveAt, cancellationToken);
            if (plan.OriginalSaleCost is null || !SameSaleCost(plan.OriginalSaleCost, currentSaleCost))
                return IvInventoryPostingBatchResult.Fail(batchNo, "The originating sale cost changed before posting.");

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
                return IvInventoryPostingBatchResult.Fail(batchNo, "The sales return destination pile changed before posting.");

            if (await db.IvTrxHistories.AsNoTracking().AnyAsync(h =>
                    h.CompanyCode == companyCode && h.BranchCode == branchCode
                    && ((h.BatchNo == batchNo && h.DocumentRevision == detail.DocumentRevision)
                        || h.StockPostingId == root.Posting.Id), cancellationToken))
                return IvInventoryPostingBatchResult.Fail(batchNo, "The sales return batch already has posted history for this revision.");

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
                return IvInventoryPostingBatchResult.Fail(batchNo, "Company base currency is missing.");

            var now = DateTime.UtcNow;
            var uid = Truncate(userId, 10);
            var factAmount = plan.CostMethod == StockCostMethods.Standard
                ? StockLedgerPrecision.Money(plan.Quantity * plan.StandardRevision!.TotalStandardCost)
                : currentSaleCost.TotalCost;
            var factUnitCost = plan.CostMethod == StockCostMethods.Standard
                ? plan.StandardRevision!.TotalStandardCost
                : currentSaleCost.UnitCost;
            var valuationSource = plan.CostMethod == StockCostMethods.Standard
                ? StockValuationSources.Standard
                : StockValuationSources.OriginalSaleReturn;

            balance.StdQty = physical.Projection.FinalQuantity;
            balance.TransDate = physical.LaterEvents.Count == 0
                ? plan.EffectiveAt
                : physical.LaterEvents.Max(e => e.Key.EffectiveAt);
            balance.ModifiedDate = now;
            detail.ToBalLocId = balance.Id;

            var history = new IvTrxHistory
            {
                CompanyCode = companyCode, BranchCode = branchCode,
                BatchNo = batchNo, TrxLineNo = detail.TrxLineNo,
                TrxType = IvTrxTypes.CustomerReturn,
                BatchStatus = IvBatchStatuses.Posted, RefNo = currentBatch.RefNo,
                ProdCode = detail.ProdCode ?? detail.ICode,
                ProdDesc = detail.ProdDesc ?? detail.IDesc,
                ICode = plan.ItemCode, IDesc = detail.IDesc,
                ToWarehouse = detail.ToWarehouse, ToLocation = detail.ToLocation,
                ToLotNo = detail.ToLotNo, ToStdQty = detail.ToStdQty,
                ToStdUom = detail.ToStdUom, IStatus = detail.IStatus,
                InvNo = detail.InvNo, DoNo = detail.DoNo, SoLineNo = detail.SoLineNo,
                UnitPrice = detail.UnitPrice, LocationCode = detail.LocationCode,
                ToBalLocId = balance.Id, ToLotId = balance.LotId,
                CreatedDate = now, CreatedBy = uid
            };
            new IvInventoryHistoryWriter().StampGeneration(root, [history], root.Posting.DocumentRevision);
            db.IvTrxHistories.Add(history);
            currentBatch.BatchStatus = IvBatchStatuses.Posted;
            currentBatch.PostedDate = now;
            currentBatch.PostedBy = uid;
            currentBatch.PostedCount += 1;
            var opId = Guid.NewGuid();
            currentBatch.PostingOperationId = opId;
            currentBatch.ModifiedDate = now;
            currentBatch.ModifiedBy = uid;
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
                BaseUom = plan.BaseUom, MovementCode = "SALE_RETURN_IN",
                Direction = 1, BaseQty = plan.Quantity,
                CostMethod = plan.CostMethod, UnitCost = factUnitCost, CostAmount = factAmount,
                BaseCurrency = baseCurrency, BaseCostAmount = factAmount,
                ValuationSource = valuationSource, ValuationStatus = StockValuationStatuses.Valued,
                ValuationVersion = 1, InventoryHistoryId = history.Id, ToBalLocId = balance.Id,
                CreatedAtUtc = now, CreatedBy = root.UserId
            };
            db.StockValuationFacts.Add(fact);
            history.ValuationStatus = StockValuationStatuses.Valued;

            var returnDocNo = ResolveSalesReturnDocNo(currentBatch.RefNo, root.Posting.SourceDocumentNo);
            foreach (var slice in currentSaleCost.Allocations)
            {
                db.SalesReturnCostAllocations.Add(new SalesReturnCostAllocation
                {
                    CompanyCode = companyCode, BranchCode = branchCode,
                    ReturnDocumentType = "SA_CDN", ReturnDocumentNo = returnDocNo,
                    ReturnDocumentLine = history.TrxLineNo,
                    ReturnCostingRevision = root.Posting.DocumentRevision,
                    OriginalValuationFactId = slice.OriginalFactId,
                    OriginalOwnerType = slice.OwnerType,
                    OriginalOwnerDocumentNo = slice.OwnerDocumentNo,
                    OriginalOwnerDocumentLine = slice.OwnerDocumentLine,
                    ReturnedBaseQty = slice.Quantity,
                    ReturnedCostAmount = slice.CostAmount,
                    StockPostingId = root.Posting.Id,
                    ReturnValuationFact = fact,
                    CreatedAtUtc = now, CreatedBy = root.UserId
                });
            }

            if (plan.CostMethod == StockCostMethods.MovingAverage)
            {
                await db.SaveChangesAsync(cancellationToken);
                var tail = await StockReplayWacTailRepricingWriter.AppendPreparedInsertionTailAsync(
                    root, wacPermit!, plan.WacInsert!, 2, cancellationToken);
                await StockReplayWacCostStateWriter.ApplyAsync(root, wacPermit!, cancellationToken);
                return new IvInventoryPostingBatchResult
                {
                    BatchNo = batchNo, Succeeded = true, OperationId = opId,
                    ReplayActiveHistoryIds = new[] { history.Id }.Concat(tail.RepricedHistoryIds).Distinct().ToArray()
                };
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
                        return IvInventoryPostingBatchResult.Fail(batchNo, "A changed FIFO issue produced no replacement generation.");
                    required.Add(StockReplayFifoMiRootWriter.HistoryId(issue.Key));
                    lineNo += 2;
                }
                await StockReplayFifoStateWriter.ApplyMiscReceiptInsertionAsync(
                    root, plan.FifoInsert, fifoPermit!, receipt, cancellationToken);
                return new IvInventoryPostingBatchResult
                {
                    BatchNo = batchNo, Succeeded = true, OperationId = opId,
                    ReplayActiveHistoryIds = required,
                    SalesReturnCdnFifoVerification = new(plan.FifoInsert, null, fifoPermit!, receipt)
                };
            }

            db.SalesReturnStandardCostVariances.Add(new SalesReturnStandardCostVariance
            {
                CompanyCode = companyCode, BranchCode = branchCode,
                StockPostingId = root.Posting.Id, ReturnValuationFactId = fact.Id, ReturnValuationFact = fact,
                ReturnDocumentType = "SA_CDN", ReturnDocumentNo = returnDocNo,
                ReturnDocumentLine = history.TrxLineNo, ReturnCostingRevision = root.Posting.DocumentRevision,
                ItemCode = plan.ItemCode, BaseQty = plan.Quantity,
                CurrentStandardReceiptValue = factAmount,
                OriginalCogsReversalValue = currentSaleCost.TotalCost,
                VarianceAmount = StockLedgerPrecision.Money(factAmount - currentSaleCost.TotalCost),
                CreatedAtUtc = now, CreatedBy = root.UserId
            });
            await db.SaveChangesAsync(cancellationToken);
            var stdPermit = new StockReplayStandardWritePermit(
                root, plan.ItemCode, plan.Fingerprint,
                plan.StandardInsertTail!.CurrentQuantity, plan.StandardInsertTail.CurrentValue,
                plan.StandardInsertProjection!.FinalQuantity, plan.StandardInsertProjection.FinalValue,
                ImmutableDictionary<int, decimal>.Empty.Add(plan.BalLocId, physical.Projection.FinalQuantity));
            await StockReplayStandardCostStateWriter.ApplyAsync(root, stdPermit, cancellationToken);
            return new IvInventoryPostingBatchResult
            {
                BatchNo = batchNo, Succeeded = true, OperationId = opId,
                ReplayActiveHistoryIds = [history.Id]
            };
        }
        catch (StockLedgerException ex)
        {
            return IvInventoryPostingBatchResult.Fail(batchNo, ex.Error.Message);
        }
    }

    public async Task<IvInventoryPostingBatchResult> RollBackSalesReturnCdnReplayInTransactionAsync(
        StockPostingContext? root, AppDbContext db, string companyCode, string branchCode,
        string userId, int batchNo, SalesReturnCdnReplayPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(plan);
        if (root is null || _coordinator is null || !ReferenceEquals(root.Db, db)
            || !ReferenceEquals(plan.Db, db) || !ReferenceEquals(plan.Transaction, db.Database.CurrentTransaction)
            || !plan.Reversal || plan.BatchNo != batchNo
            || plan.OriginalPostingId is null || plan.OriginalHistoryId is not int originalHistoryId
            || plan.OriginalFactId is not long originalFactId)
            return IvInventoryPostingBatchResult.Fail(batchNo, "Sales stock-return CN rollback replay requires its prepared reversal root.");

        try
        {
            var currentBatch = await _posting.LockBatchForUpdateAsync(db, companyCode, branchCode, batchNo, cancellationToken);
            if (currentBatch is null || currentBatch.Id != plan.BatchId
                || currentBatch.TrxType != IvTrxTypes.CustomerReturn
                || currentBatch.BatchStatus != IvBatchStatuses.Posted)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The sales stock-return CN batch changed before rollback.");
            root.CostMethod = plan.CostMethod;

            var physical = plan.CostMethod switch
            {
                StockCostMethods.MovingAverage => plan.WacRemoval!.PhysicalPlan,
                StockCostMethods.Fifo => plan.FifoRemoval!.PhysicalPlan,
                _ => plan.StandardRemovalPhysical!
            };
            var qaError = await _qaPhysical.AssertRemainingCoversHoldsAsync(
                db, companyCode, branchCode, plan.BalLocId, physical.Projection.FinalQuantity, cancellationToken);
            if (qaError is not null)
                return IvInventoryPostingBatchResult.Fail(batchNo, qaError);

            StockReplayWacWritePermit? wacPermit = null;
            StockReplayFifoWritePermit? fifoPermit = null;
            if (plan.CostMethod == StockCostMethods.MovingAverage)
                wacPermit = await StockReplayWacRemovalPlanner.PrepareWithinRootAsync(root, plan.WacRemoval!, cancellationToken);
            else if (plan.CostMethod == StockCostMethods.Fifo)
                fifoPermit = await StockReplayFifoRemovalPlanner.PrepareWithinRootAsync(root, plan.FifoRemoval!, cancellationToken);

            var original = await db.IvTrxHistories.AsNoTracking().SingleOrDefaultAsync(h =>
                h.Id == originalHistoryId && h.CompanyCode == companyCode && h.BranchCode == branchCode
                && h.StockPostingId == plan.OriginalPostingId && h.EntryRole == "ORIGINAL", cancellationToken);
            var originalFact = await db.StockValuationFacts.AsNoTracking().SingleOrDefaultAsync(f =>
                f.Id == originalFactId && f.CompanyCode == companyCode && f.BranchCode == branchCode
                && f.StockPostingId == plan.OriginalPostingId, cancellationToken);
            if (original is null || originalFact is null)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The sales return original history or valuation fact changed.");

            var activeAllocs = await LoadActiveReturnAllocationsAsync(db, companyCode, branchCode, originalFactId, cancellationToken);
            if (activeAllocs.Length == 0)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The sales return cost allocations changed before rollback.");

            var balance = await db.IvBalLocs.SingleAsync(b =>
                b.Id == plan.BalLocId && b.CompanyCode == companyCode && b.BranchCode == branchCode, cancellationToken);
            if (balance.StdQty != physical.CurrentQuantity || !balance.RowVersion.SequenceEqual(physical.BalanceRowVersion))
                return IvInventoryPostingBatchResult.Fail(batchNo, "The sales return pile changed before rollback.");

            var timeline = await StockReplayPhysicalTimelineReader.ReadLaterAsync(
                db, companyCode, branchCode, plan.BalLocId,
                new StockReplayEventKey(new DateTime(1753, 1, 1), 0, 0L, "", 0), cancellationToken);
            var latestDate = timeline.Where(e => e.EventId != originalHistoryId)
                .Select(e => (DateTime?)e.Key.EffectiveAt).Max();

            var now = DateTime.UtcNow;
            var uid = Truncate(userId, 10);
            balance.StdQty = physical.Projection.FinalQuantity;
            balance.TransDate = latestDate ?? (balance.StdQty > 0m ? balance.TransDate : null);
            balance.ModifiedDate = now;

            var reversalHistory = new IvInventoryHistoryWriter().AppendReversal(
                root, [original], root.Posting.DocumentRevision).Single();
            var details = await _posting.LoadDetailsForBatchAsync(db, currentBatch.Id, cancellationToken);
            foreach (var d in details)
            {
                d.ToBalLocId = null;
                d.ToLotId = null;
            }
            currentBatch.BatchStatus = IvBatchStatuses.New;
            currentBatch.RollbackDate = now;
            currentBatch.RollbackBy = uid;
            currentBatch.RollbackCount += 1;
            var opId = Guid.NewGuid();
            currentBatch.RollbackOperationId = opId;
            currentBatch.ModifiedDate = now;
            currentBatch.ModifiedBy = uid;
            await db.SaveChangesAsync(cancellationToken);

            var reversalFact = new StockValuationFact
            {
                CompanyCode = companyCode, BranchCode = branchCode,
                LedgerEpochId = root.Epoch.Id,
                StockPostingId = root.Posting.Id, PostingLineNo = 1, SplitOrdinal = 0,
                SourceLineId = originalFact.SourceLineId,
                SourceDocumentType = originalFact.SourceDocumentType,
                SourceDocumentId = originalFact.SourceDocumentId,
                SourceDocumentNo = originalFact.SourceDocumentNo,
                SourceDocumentLine = originalFact.SourceDocumentLine,
                EffectiveAt = originalFact.EffectiveAt, BusinessDate = originalFact.BusinessDate,
                PeriodKey = originalFact.PeriodKey, ItemCode = originalFact.ItemCode,
                WarehouseCode = originalFact.WarehouseCode, LocationCode = originalFact.LocationCode,
                LotId = originalFact.LotId, LotNo = originalFact.LotNo,
                ItemStatus = originalFact.ItemStatus, BaseUom = originalFact.BaseUom,
                MovementCode = "SALE_RETURN_IN_REVERSAL",
                Direction = -1, BaseQty = originalFact.BaseQty,
                CostMethod = originalFact.CostMethod, UnitCost = originalFact.UnitCost,
                CostAmount = originalFact.CostAmount,
                TransactionCurrency = originalFact.TransactionCurrency,
                TransactionCostAmount = originalFact.TransactionCostAmount,
                ExchangeRate = originalFact.ExchangeRate,
                BaseCurrency = originalFact.BaseCurrency, BaseCostAmount = originalFact.BaseCostAmount,
                ValuationSource = StockValuationSources.OriginalReversal,
                ValuationStatus = StockValuationStatuses.Reversed,
                ValuationVersion = originalFact.ValuationVersion,
                InventoryHistoryId = reversalHistory.Id,
                FromBalLocId = reversalHistory.FromBalLocId,
                ToBalLocId = reversalHistory.ToBalLocId,
                OriginalValuationFactId = originalFact.OriginalValuationFactId ?? originalFact.Id,
                ReversesValuationFactId = originalFact.Id,
                CreatedAtUtc = now, CreatedBy = root.UserId
            };
            db.StockValuationFacts.Add(reversalFact);
            reversalHistory.ValuationStatus = StockValuationStatuses.Reversed;

            foreach (var alloc in activeAllocs)
            {
                db.SalesReturnCostAllocations.Add(new SalesReturnCostAllocation
                {
                    CompanyCode = companyCode, BranchCode = branchCode,
                    ReturnDocumentType = alloc.ReturnDocumentType,
                    ReturnDocumentNo = alloc.ReturnDocumentNo,
                    ReturnDocumentLine = alloc.ReturnDocumentLine,
                    ReturnCostingRevision = root.Posting.DocumentRevision,
                    OriginalValuationFactId = alloc.OriginalValuationFactId,
                    OriginalOwnerType = alloc.OriginalOwnerType,
                    OriginalOwnerDocumentNo = alloc.OriginalOwnerDocumentNo,
                    OriginalOwnerDocumentLine = alloc.OriginalOwnerDocumentLine,
                    ReturnedBaseQty = alloc.ReturnedBaseQty,
                    ReturnedCostAmount = alloc.ReturnedCostAmount,
                    StockPostingId = root.Posting.Id,
                    ReturnValuationFact = reversalFact,
                    ReversesAllocationId = alloc.Id,
                    CreatedAtUtc = now, CreatedBy = root.UserId
                });
            }

            if (plan.CostMethod == StockCostMethods.MovingAverage)
            {
                await db.SaveChangesAsync(cancellationToken);
                var tail = await StockReplayWacTailRepricingWriter.AppendPreparedRemovalTailAsync(
                    root, wacPermit!, plan.WacRemoval!, 2, cancellationToken);
                await StockReplayWacCostStateWriter.ApplyAsync(root, wacPermit!, cancellationToken);
                return new IvInventoryPostingBatchResult
                {
                    BatchNo = batchNo, Succeeded = true, OperationId = opId,
                    ReplayActiveHistoryIds = tail.RepricedHistoryIds
                };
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
                        return IvInventoryPostingBatchResult.Fail(batchNo, "A changed FIFO issue produced no replacement generation.");
                    required.Add(StockReplayFifoMiRootWriter.HistoryId(issue.Key));
                    lineNo += 2;
                }
                await StockReplayFifoStateWriter.ApplyMiscReceiptRemovalAsync(
                    root, plan.FifoRemoval, fifoPermit!, cancellationToken);
                return new IvInventoryPostingBatchResult
                {
                    BatchNo = batchNo, Succeeded = true, OperationId = opId,
                    ReplayActiveHistoryIds = required,
                    SalesReturnCdnFifoVerification = new(null, plan.FifoRemoval, fifoPermit!, null)
                };
            }

            var origVar = await db.SalesReturnStandardCostVariances.AsNoTracking()
                .SingleOrDefaultAsync(v => v.Id == plan.OriginalStandardVarianceId
                    && v.ReturnValuationFactId == originalFactId && v.ReversesVarianceId == null
                    && !db.SalesReturnStandardCostVariances.Any(r => r.ReversesVarianceId == v.Id), cancellationToken);
            if (origVar is null)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The Standard sales return variance changed before rollback.");
            db.SalesReturnStandardCostVariances.Add(new SalesReturnStandardCostVariance
            {
                CompanyCode = companyCode, BranchCode = branchCode,
                StockPostingId = root.Posting.Id, ReturnValuationFactId = reversalFact.Id, ReturnValuationFact = reversalFact,
                ReturnDocumentType = origVar.ReturnDocumentType, ReturnDocumentNo = origVar.ReturnDocumentNo,
                ReturnDocumentLine = origVar.ReturnDocumentLine, ReturnCostingRevision = root.Posting.DocumentRevision,
                ItemCode = origVar.ItemCode, BaseQty = origVar.BaseQty,
                CurrentStandardReceiptValue = -origVar.CurrentStandardReceiptValue,
                OriginalCogsReversalValue = -origVar.OriginalCogsReversalValue,
                VarianceAmount = -origVar.VarianceAmount,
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
            return new IvInventoryPostingBatchResult
            {
                BatchNo = batchNo, Succeeded = true, OperationId = opId,
                ReplayActiveHistoryIds = []
            };
        }
        catch (StockLedgerException ex)
        {
            return IvInventoryPostingBatchResult.Fail(batchNo, ex.Error.Message);
        }
    }

    public async Task CompleteStockInInTransactionAsync(StockPostingContext? context,
        IvInventoryPostingBatchResult result, CancellationToken cancellationToken = default)
    {
        if (!result.Succeeded) throw new InvalidOperationException("A failed stock-in cannot be completed.");
        if (result.ReplayActiveHistoryIds is null)
        {
            await CompletePostingInTransactionAsync(context, cancellationToken);
            return;
        }
        if (context is null || _coordinator is null)
            throw new InvalidOperationException("A replay stock-in needs its posting context.");
        await _coordinator.CompleteReplayInTransactionAsync(context, result.ReplayActiveHistoryIds, cancellationToken);
        if (result.SalesReturnCdnFifoVerification is { } fifo)
        {
            if (fifo.Insert is not null && fifo.Receipt is not null)
                await StockReplayFifoReconciliationGate.VerifySealedWithinRootAsync(
                    context, fifo.Insert, fifo.Permit, fifo.Receipt, cancellationToken);
            else if (fifo.Removal is not null)
                await StockReplayFifoReconciliationGate.VerifySealedWithinRootAsync(
                    context, fifo.Removal, fifo.Permit, cancellationToken);
        }
    }

    // The delivery's outbound fact may cover several invoices. Its remaining
    // quantity is not the return allowance of any one invoice line.
    private static async Task<string?> ValidateCustomerReturnInvoiceQuantitiesAsync(
        AppDbContext db, string companyCode, string branchCode, IvTrxBatch batch,
        IReadOnlyCollection<IvTrxBatchDetail> details, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
            return "The stock return requires an active transaction.";
        if (details.Count == 0 || details.Any(d => d.BatchId != batch.Id
                || d.CompanyCode != companyCode || d.BranchCode != branchCode
                || string.IsNullOrWhiteSpace(d.InvNo) || d.SoLineNo is not > 0
                || string.IsNullOrWhiteSpace(d.ICode) || d.ToStdQty is not > 0m))
            return "Each stock return line needs a valid original invoice line and quantity.";

        var invoiceNos = details.Select(d => d.InvNo!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var invoiceNo in invoiceNos)
        {
            SaInvoice? invoice;
            SaInvoiceDetail[] invoiceLines;
            try
            {
                if (db.Database.IsSqlServer())
                {
                    // Some Sales paths lock the invoice before the branch. Never
                    // wait on them while this posting holds the branch lock.
                    invoice = await db.SaInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                        WHERE CompanyCode = {companyCode} AND BranchCode = {branchCode} AND InvNo = {invoiceNo}")
                        .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
                    invoiceLines = await db.SaInvoiceDetails.FromSqlInterpolated($@"SELECT * FROM dbo.SaInvoiceDetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                        WHERE CompanyCode = {companyCode} AND BranchCode = {branchCode} AND InvNo = {invoiceNo}")
                        .AsNoTracking().ToArrayAsync(cancellationToken);
                }
                else
                {
                    invoice = await db.SaInvoices.AsNoTracking().SingleOrDefaultAsync(x =>
                        x.CompanyCode == companyCode && x.BranchCode == branchCode && x.InvNo == invoiceNo,
                        cancellationToken);
                    invoiceLines = await db.SaInvoiceDetails.AsNoTracking().Where(x =>
                        x.CompanyCode == companyCode && x.BranchCode == branchCode && x.InvNo == invoiceNo)
                        .ToArrayAsync(cancellationToken);
                }
            }
            catch (Microsoft.Data.SqlClient.SqlException error) when (error.Number == 1222)
            {
                return $"Invoice {invoiceNo} is busy. Retry the stock return.";
            }

            if (invoice is null || invoice.DeletedAtUtc is not null
                || !string.Equals(invoice.Status, ErpWeb.Core.Sales.SaInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase))
                return $"Invoice {invoiceNo} must be active and posted before its stock can be returned.";

            var previous = await (
                from priorDetail in db.IvTrxBatchDetails.AsNoTracking()
                join priorBatch in db.IvTrxBatches.AsNoTracking() on priorDetail.BatchId equals priorBatch.Id
                where priorBatch.CompanyCode == companyCode && priorBatch.BranchCode == branchCode
                    && priorBatch.TrxType == IvTrxTypes.CustomerReturn
                    && priorBatch.BatchStatus == IvBatchStatuses.Posted && priorBatch.Id != batch.Id
                    && priorDetail.CompanyCode == companyCode && priorDetail.BranchCode == branchCode
                    && priorDetail.InvNo == invoice.InvNo
                select new { priorBatch.DeletedAtUtc, priorDetail.SoLineNo, priorDetail.ICode, priorDetail.ToStdQty })
                .ToArrayAsync(cancellationToken);
            if (previous.Any(x => x.DeletedAtUtc is not null || x.SoLineNo is not > 0
                                  || x.ToStdQty is not > 0m || string.IsNullOrWhiteSpace(x.ICode)))
                return $"An earlier stock return for invoice {invoiceNo} has incomplete source or quantity evidence.";

            foreach (var group in details.Where(d => string.Equals(d.InvNo!.Trim(), invoiceNo, StringComparison.OrdinalIgnoreCase))
                         .GroupBy(d => d.SoLineNo!.Value))
            {
                var source = invoiceLines.SingleOrDefault(x => x.Line == group.Key);
                if (source is null || !source.StockControl || source.StdQty <= 0m
                    || string.IsNullOrWhiteSpace(source.ICode)
                    || group.Any(d => !string.Equals(d.ICode!.Trim(), source.ICode.Trim(), StringComparison.OrdinalIgnoreCase)))
                    return $"Invoice {invoiceNo} line {group.Key} does not match the stock return.";
                var prior = previous.Where(x => x.SoLineNo == group.Key).ToArray();
                if (prior.Any(x => !string.Equals(x.ICode!.Trim(), source.ICode.Trim(), StringComparison.OrdinalIgnoreCase)))
                    return $"An earlier stock return does not match invoice {invoiceNo} line {group.Key}.";
                if (prior.Sum(x => x.ToStdQty!.Value) + group.Sum(d => d.ToStdQty!.Value) > source.StdQty)
                    return $"Return quantity exceeds the remaining quantity on invoice {invoiceNo} line {group.Key}.";
            }
        }
        return null;
    }

    private static Task<SalesReturnCostAllocation[]> LoadActiveReturnAllocationsAsync(
        AppDbContext db, string companyCode, string branchCode, long returnFactId, CancellationToken cancellationToken) =>
        db.SalesReturnCostAllocations.AsNoTracking()
            .Where(a => a.CompanyCode == companyCode && a.BranchCode == branchCode
                && a.ReturnValuationFactId == returnFactId
                && a.ReversesAllocationId == null
                && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id))
            .OrderBy(a => a.Id)
            .ToArrayAsync(cancellationToken);

    private static string ResolveSalesReturnDocNo(string? refNo, string fallback)
    {
        var trimmed = string.IsNullOrWhiteSpace(refNo) ? null : refNo.Trim();
        if (trimmed is not null && trimmed.StartsWith("CN/", StringComparison.OrdinalIgnoreCase))
            return trimmed[3..];
        return trimmed ?? fallback;
    }

    private static bool SameSaleCost(
        InventoryValuationService.SaleReturnCostResolution a,
        InventoryValuationService.SaleReturnCostResolution b) =>
        a.TotalCost == b.TotalCost && a.UnitCost == b.UnitCost
        && a.Allocations.Count == b.Allocations.Count
        && a.Allocations.Zip(b.Allocations).All(p => p.First == p.Second);

    private static string SalesReturnPlanFingerprint(
        string innerHash,
        InventoryValuationService.SaleReturnCostResolution saleCost,
        long? standardRevisionId = null) =>
        StockPostingFingerprint.Create(new
        {
            innerHash,
            standardRevisionId,
            saleCost.TotalCost,
            saleCost.UnitCost,
            saleCost.Allocations
        }, new { }).RequestFingerprint;
}
