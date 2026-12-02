using ErpWeb.Core.Inventory;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.StockLedger;

public sealed record StockReplayFifoSalesReturnBinding(
    int SaleHistoryId, long SaleFactId, long AllocationId,
    decimal ReturnedQuantity, decimal ReturnedValue, string AllocationSignature = "");

public sealed record StockReplayFifoProductionReturnBinding(
    int IssueHistoryId, int ReturnHistoryId,
    decimal ReturnedQuantity, decimal ReturnedValue);

public sealed record StockReplayFifoLayerPosition(
    long LayerId, long OriginFactId, long OriginPostingId,
    long OriginPostingSequence,
    DateTime ReceiptEffectiveAt, decimal OriginalQuantity,
    decimal OriginalValue, decimal AccumulatedAdjustment,
    decimal RemainingQuantity, decimal RemainingValue,
    decimal CurrentUnitCost, string BaseUom, string Status,
    string RowVersionHex,
    StockReplayEventKey? ReceiptKey = null,
    StockReplayFifoSalesReturnBinding? SalesReturn = null,
    StockReplayFifoProductionReturnBinding? ProductionReturn = null);

public sealed record StockReplayFifoConsumptionPosition(
    long ConsumptionId, long IssueFactId, long LayerId,
    decimal Quantity, decimal Value, int SplitOrdinal,
    bool DepletesPool, StockReplayEventKey IssueKey);

public sealed record StockReplayFifoActiveLayerSnapshot(
    string CompanyCode, string BranchCode, string ItemCode,
    decimal CurrentQuantity, decimal CurrentValue,
    IReadOnlyList<StockReplayFifoLayerPosition> Layers,
    IReadOnlyList<StockReplayFifoConsumptionPosition> ActiveConsumptions,
    string SnapshotHash);

/// <summary>
/// Reads an exact current FIFO layer base for historical simulation. Exact MR/GR
/// receipt and customer-return reversals and direct initial-count removals are
/// supported when their sealed lineage is exact; only verified Sales-return
/// replay adjustments may change a layer's value.
/// </summary>
public static class StockReplayFifoActiveLayerReader
{
    internal static bool SameSnapshot(
        StockReplayFifoActiveLayerSnapshot expected,
        StockReplayFifoActiveLayerSnapshot current) =>
        expected.CompanyCode == current.CompanyCode
        && expected.BranchCode == current.BranchCode
        && expected.ItemCode == current.ItemCode
        && expected.CurrentQuantity == current.CurrentQuantity
        && expected.CurrentValue == current.CurrentValue
        && expected.SnapshotHash == current.SnapshotHash
        && expected.Layers.SequenceEqual(current.Layers)
        && expected.ActiveConsumptions.SequenceEqual(current.ActiveConsumptions);

    public static async Task<StockReplayFifoActiveLayerSnapshot> ReadAsync(
        AppDbContext db, string companyCode, string branchCode,
        string itemCode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (string.IsNullOrWhiteSpace(companyCode)
            || string.IsNullOrWhiteSpace(branchCode)
            || string.IsNullOrWhiteSpace(itemCode))
            throw new ArgumentException("A FIFO tenant and item are required.");
        var states = await db.StockCostStates.AsNoTracking()
            .Where(s => s.CompanyCode == companyCode
                && s.BranchCode == branchCode && s.ItemCode == itemCode
                && s.CostMethod == StockCostMethods.Fifo)
            .ToArrayAsync(cancellationToken);
        if (states.Length != 1)
            throw Invalid($"Item {itemCode} has no unique FIFO cost state.");
        var state = states[0];
        var physical = await db.IvBalLocs.AsNoTracking()
            .Where(b => b.CompanyCode == companyCode
                && b.BranchCode == branchCode && b.ICode == itemCode)
            .Select(b => b.StdQty).ToArrayAsync(cancellationToken);
        if (physical.Any(q => q < 0m
                || StockLedgerPrecision.Quantity(q) != q)
            || StockLedgerPrecision.Quantity(physical.Sum())
                != state.OnHandBaseQty
            || state.OnHandBaseQty < 0m || state.InventoryValue < 0m
            || state.OnHandBaseQty == 0m && state.InventoryValue != 0m)
            throw Invalid($"Item {itemCode} FIFO state differs from its piles.");

        var layers = await db.StockFifoLayers.AsNoTracking()
            .Where(l => l.CompanyCode == companyCode
                && l.BranchCode == branchCode && l.ItemCode == itemCode)
            .OrderBy(l => l.ReceiptEffectiveAt)
            .ThenBy(l => l.OriginValuationFactId)
            .ThenBy(l => l.Id)
            .ToArrayAsync(cancellationToken);
        var layerIds = layers.Select(l => l.Id).ToArray();
        if (layerIds.Distinct().Count() != layerIds.Length
            || layers.Select(l => l.OriginValuationFactId).Distinct().Count()
                != layers.Length)
            throw Invalid($"Item {itemCode} has duplicate FIFO layer origins.");
        var rows = await db.StockFifoLayerConsumptions.AsNoTracking()
            .Where(c => layerIds.Contains(c.FifoLayerId))
            .ToArrayAsync(cancellationToken);
        var byConsumptionId = rows.ToDictionary(c => c.Id);
        var reversedIds = new HashSet<long>();
        foreach (var row in rows.Where(c => c.ReversesConsumptionId.HasValue))
        {
            var targetId = row.ReversesConsumptionId!.Value;
            if (!byConsumptionId.TryGetValue(targetId, out var target)
                || target.ReversesConsumptionId.HasValue
                || !reversedIds.Add(targetId)
                || row.CompanyCode != companyCode
                || row.BranchCode != branchCode
                || target.CompanyCode != companyCode
                || target.BranchCode != branchCode
                || row.FifoLayerId != target.FifoLayerId
                || row.ConsumedQty != target.ConsumedQty
                || row.ConsumedValue != target.ConsumedValue
                || row.SplitOrdinal != target.SplitOrdinal)
                throw Invalid($"FIFO consumption {row.Id} has an invalid reversal.");
        }
        var active = rows.Where(c => !c.ReversesConsumptionId.HasValue
                && !reversedIds.Contains(c.Id))
            .OrderBy(c => c.FifoLayerId).ThenBy(c => c.Id).ToArray();
        var factIds = layers.Select(l => l.OriginValuationFactId)
            .Concat(rows.Select(c => c.IssueValuationFactId))
            .Distinct().ToArray();
        var facts = await db.StockValuationFacts.AsNoTracking()
            .Where(f => factIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, cancellationToken);
        var factReversals = factIds.Length == 0
            ? []
            : await db.StockValuationFacts.AsNoTracking()
                .Where(f => f.CompanyCode == companyCode
                    && f.BranchCode == branchCode
                    && f.ItemCode == itemCode
                    && f.ReversesValuationFactId.HasValue
                    && factIds.Contains(f.ReversesValuationFactId.Value))
                .ToArrayAsync(cancellationToken);
        var countLineage = await ReadCountLineageAsync(db, companyCode,
            branchCode, facts.Values, factReversals,
            cancellationToken);
        var countKeys = countLineage.ActiveKeys;
        if (facts.Values.Any(f => f.SourceDocumentType == "IV_STOCK_COUNT"
                && f.InventoryHistoryId is int historyId
                && !countKeys.ContainsKey(historyId)
                && !countLineage.RemovedHistoryIds.Contains(historyId)))
            throw Invalid($"Item {itemCode} has a FIFO count fact without active canonical lineage.");
        var issueHistoryIds = active.Select(c =>
                facts.TryGetValue(c.IssueValuationFactId, out var fact)
                    ? fact.InventoryHistoryId : null)
            .Distinct().ToArray();
        if (issueHistoryIds.Any(id => id is null))
            throw Invalid($"Item {itemCode} has an active FIFO issue without Inventory history.");
        var histories = await db.IvTrxHistories.AsNoTracking()
            .Where(h => issueHistoryIds.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id, cancellationToken);
        if (histories.Count != issueHistoryIds.Length
            || histories.Values.Any(h => h.CompanyCode != companyCode
                || h.BranchCode != branchCode || h.ICode != itemCode
                || h.LedgerVersion != 2 || h.EntryRole != "ORIGINAL"
                || h.BatchStatus != "POSTED"
                || h.ValuationStatus != StockValuationStatuses.Valued
                || h.StockPostingId is not > 0))
            throw Invalid($"Item {itemCode} has an invalid FIFO issue owner.");
        var postingIds = layers.Select(l => l.OriginStockPostingId)
            .Concat(facts.Values.Select(f => f.StockPostingId))
            .Concat(histories.Values.Select(h => h.StockPostingId!.Value))
            .Distinct().ToArray();
        var postings = await db.StockPostings.AsNoTracking()
            .Where(p => postingIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken);
        if (facts.Count != factIds.Length || postings.Count != postingIds.Length
            || postings.Values.Any(p => p.SealedAtUtc is null
                || p.CompanyCode != companyCode || p.BranchCode != branchCode)
            || facts.Values.Select(f => f.LedgerEpochId).Distinct().Count() > 1
            || facts.Values.Any(f => !postings.TryGetValue(f.StockPostingId,
                    out var owner) || owner.LedgerEpochId != f.LedgerEpochId))
            throw Invalid($"Item {itemCode} has an unsealed FIFO layer owner.");
        if (histories.Values.Any(h => !postings.TryGetValue(
                    h.StockPostingId!.Value, out var owner)
                || owner.LedgerEpochId != h.LedgerEpochId
                || !countKeys.ContainsKey(h.Id)
                    && owner.EffectiveAt != h.TrxDtTime))
            throw Invalid($"Item {itemCode} has an unsealed FIFO issue owner.");
        var reversedFactIds = factReversals.Select(f =>
            f.ReversesValuationFactId!.Value).ToHashSet();
        if (factReversals.GroupBy(f => f.ReversesValuationFactId)
                .Any(g => g.Count() != 1)
            || factReversals.Any(f => f.CompanyCode != companyCode
                || f.BranchCode != branchCode || f.ItemCode != itemCode
                || f.CostMethod != StockCostMethods.Fifo
                || !facts.TryGetValue(f.ReversesValuationFactId!.Value,
                    out var prior) || f.LedgerEpochId != prior.LedgerEpochId
                || f.Direction != -prior.Direction
                || f.BaseQty != prior.BaseQty
                || f.CostAmount != prior.CostAmount
                || f.ValuationStatus != StockValuationStatuses.Reversed))
            throw Invalid($"Item {itemCode} has duplicate FIFO fact reversals.");
        var reversalOwnerIds = factReversals.Select(f => f.StockPostingId)
            .Distinct().ToArray();
        var reversalOwners = await db.StockPostings.AsNoTracking()
            .Where(p => reversalOwnerIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken);
        if (reversalOwners.Count != reversalOwnerIds.Length
            || factReversals.Any(f =>
                !reversalOwners.TryGetValue(f.StockPostingId, out var owner)
                || owner.SealedAtUtc is null
                || owner.CompanyCode != companyCode
                || owner.BranchCode != branchCode
                || owner.LedgerEpochId != f.LedgerEpochId))
            throw Invalid($"Item {itemCode} has an unsealed FIFO fact reversal.");
        var reversedLayerIds = layers
            .Where(l => reversedFactIds.Contains(l.OriginValuationFactId))
            .Select(l => l.Id).ToHashSet();
        if (reversedLayerIds.Count > 0)
        {
            var reversedLayers = layers.Where(l =>
                reversedLayerIds.Contains(l.Id)).ToArray();
            var reversedOriginIds = reversedLayers.Select(l =>
                l.OriginValuationFactId).ToHashSet();
            var receiptReversals = factReversals.Where(f =>
                f.ReversesValuationFactId is long id
                && reversedOriginIds.Contains(id))
                .ToDictionary(f => f.ReversesValuationFactId!.Value);
            var receiptHistoryIds = reversedLayers.SelectMany(l =>
                new int?[]
                {
                    facts[l.OriginValuationFactId].InventoryHistoryId,
                    receiptReversals[l.OriginValuationFactId].InventoryHistoryId
                }).Where(id => id.HasValue).Select(id => id!.Value)
                .Distinct().ToArray();
            var receiptHistories = await db.IvTrxHistories.AsNoTracking()
                .Where(h => receiptHistoryIds.Contains(h.Id))
                .ToDictionaryAsync(h => h.Id, cancellationToken);
            if (receiptHistoryIds.Length != reversedLayers.Length * 2
                || receiptHistories.Count != receiptHistoryIds.Length
                || reversedLayers.Any(l =>
                {
                    var origin = facts[l.OriginValuationFactId];
                    var reversal = receiptReversals[l.OriginValuationFactId];
                    var removedGeneration = origin.InventoryHistoryId
                        is int countId
                        && countLineage.RemovedByOriginalHistory.TryGetValue(
                            countId, out var lineage)
                            ? lineage : null;
                    var removedCount = removedGeneration is not null;
                    return origin.InventoryHistoryId is not int originalId
                        || reversal.InventoryHistoryId is not int reversalId
                        || !receiptHistories.TryGetValue(originalId,
                            out var originalHistory)
                        || !receiptHistories.TryGetValue(reversalId,
                            out var reversalHistory)
                        || !reversalOwners.TryGetValue(
                            reversal.StockPostingId, out var reversalOwner)
                        || originalHistory.EntryRole != "ORIGINAL"
                        || originalHistory.TrxType is not (
                            IvTrxTypes.MiscellaneousReceipt
                            or IvTrxTypes.GoodsReceive
                            or IvTrxTypes.CustomerReturn
                            or IvTrxTypes.ProductionStockReturn
                            or IvTrxTypes.FinishedGoods)
                            && (!removedCount
                                || originalHistory.TrxType
                                    != IvTrxTypes.StockAdjustment)
                        || originalHistory.TrxType == IvTrxTypes.CustomerReturn
                            && (origin.MovementCode != "SALE_RETURN_IN"
                                || origin.ValuationSource != StockValuationSources.OriginalSaleReturn)
                        || originalHistory.TrxType == IvTrxTypes.ProductionStockReturn
                            && (origin.MovementCode != "PRODUCTION_STOCK_RETURN_IN"
                                || origin.ValuationSource != StockValuationSources.ProductionActual)
                        || originalHistory.TrxType == IvTrxTypes.FinishedGoods
                            && (origin.MovementCode != "FINISHED_GOOD_IN"
                                || origin.ValuationSource != StockValuationSources.ProductionActual)
                        || removedCount
                            && (reversalHistory.TrxType
                                != IvTrxTypes.StockAdjustment
                                || removedGeneration.ReversalHistoryId
                                    != reversalId
                                || removedGeneration.WritePostingId
                                    != reversalOwner.Id)
                        || originalHistory.StockPostingId != l.OriginStockPostingId
                        || reversalHistory.EntryRole != "REVERSAL"
                        || reversalHistory.ReversesHistoryId != originalId
                        || reversalHistory.StockPostingId != reversalOwner.Id
                        || reversalHistory.ValuationStatus
                            != StockValuationStatuses.Reversed
                        || (!removedCount || removedGeneration!.IsRemoval)
                            && (reversalOwner.PostingRole != "REVERSAL"
                                || reversalOwner.ReversesPostingId
                                    != l.OriginStockPostingId)
                        || originalHistory.TrxType is IvTrxTypes.CustomerReturn
                            or IvTrxTypes.FinishedGoods
                            or IvTrxTypes.ProductionStockReturn
                            && reversal.MovementCode != origin.MovementCode + "_REVERSAL"
                        || originalHistory.TrxType is not (IvTrxTypes.CustomerReturn
                            or IvTrxTypes.FinishedGoods
                            or IvTrxTypes.ProductionStockReturn)
                            && reversal.MovementCode != origin.MovementCode
                            && (!(originalHistory.TrxType is IvTrxTypes.MiscellaneousReceipt
                                    or IvTrxTypes.GoodsReceive)
                                || reversal.MovementCode != origin.MovementCode + "_REVERSAL")
                        || reversal.ValuationSource
                            != StockValuationSources.OriginalReversal;
                }))
                throw Invalid($"Item {itemCode} has an invalid FIFO receipt reversal lineage.");
        }
        if (active.Any(c => reversedLayerIds.Contains(c.FifoLayerId)))
            throw Invalid($"Item {itemCode} still consumes a reversed FIFO receipt.");

        var activeIssueFacts = active.Select(c => facts[c.IssueValuationFactId])
            .DistinctBy(f => f.Id).ToArray();
        var activeGenerations = await StockReplayValuationGenerationResolver
            .ResolveAsync(db, companyCode, branchCode,
                histories.Values.ToArray(), cancellationToken);
        foreach (var history in histories.Values)
        {
            var fromConsumptions = activeIssueFacts
                .Where(f => f.InventoryHistoryId == history.Id)
                .Select(f => f.Id).Order().ToArray();
            var fromGeneration = activeGenerations[history.Id]
                .Where(f => f.Direction < 0)
                .Select(f => f.Id).Order().ToArray();
            if (!fromConsumptions.SequenceEqual(fromGeneration)
                || activeGenerations[history.Id]
                    .Select(f => (f.StockPostingId, f.ValuationVersion))
                    .Distinct().Count() != 1)
                throw Invalid($"FIFO history {history.Id} has an incomplete active issue generation.");
        }
        var corrected = activeIssueFacts
            .Where(f => f.OriginalValuationFactId.HasValue).ToArray();
        if (activeIssueFacts.Any(f => f.OriginalValuationFactId is null
                && f.StockPostingId != histories[f.InventoryHistoryId!.Value]
                    .StockPostingId))
            throw Invalid($"Item {itemCode} has an unlinked FIFO issue generation.");
        var originalIds = corrected.Select(f =>
            f.OriginalValuationFactId!.Value).Distinct().ToArray();
        var originals = await db.StockValuationFacts.AsNoTracking()
            .Where(f => originalIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, cancellationToken);
        if (originals.Count != originalIds.Length
            || corrected.Any(f => !originals.TryGetValue(
                    f.OriginalValuationFactId!.Value, out var original)
                || original.OriginalValuationFactId is not null
                || original.ReversesValuationFactId is not null
                || original.StockPostingId != histories[
                    f.InventoryHistoryId!.Value].StockPostingId
                || original.CompanyCode != f.CompanyCode
                || original.BranchCode != f.BranchCode
                || original.LedgerEpochId != f.LedgerEpochId
                || original.InventoryHistoryId != f.InventoryHistoryId
                || original.ItemCode != f.ItemCode
                || original.CostMethod != f.CostMethod
                || original.BaseUom != f.BaseUom
                || original.MovementCode != f.MovementCode
                || original.Direction != f.Direction
                || original.ValuationStatus != StockValuationStatuses.Valued
                || original.ValuationSource != StockValuationSources.Fifo
                || original.EffectiveAt != f.EffectiveAt
                || original.SourceDocumentType != f.SourceDocumentType
                || original.SourceDocumentId != f.SourceDocumentId
                || original.SourceDocumentLine != f.SourceDocumentLine
                || original.ProductionMovementId != f.ProductionMovementId
                || original.WorkOrderId != f.WorkOrderId
                || original.WorkOrderOperationId != f.WorkOrderOperationId
                || original.ProductionPostingLinkId != f.ProductionPostingLinkId
                || f.ValuationVersion <= original.ValuationVersion))
            throw Invalid($"Item {itemCode} has an invalid FIFO issue correction lineage.");

        var activeTransferFacts = active.Select(c => facts[c.IssueValuationFactId])
            .Where(f => f.MovementCode == "TRANSFER_OUT")
            .DistinctBy(f => f.Id).ToArray();
        if (activeTransferFacts.Any(f => f.InventoryHistoryId is null))
            throw Invalid($"Item {itemCode} has a transfer without history evidence.");
        var transferHistoryIds = activeTransferFacts
            .Select(f => f.InventoryHistoryId!.Value).Distinct().ToArray();
        foreach (var transferGroup in activeTransferFacts.GroupBy(f => f.InventoryHistoryId))
        {
            var companion = activeGenerations[transferGroup.Key!.Value];
            var inbound = companion.Where(f => f.MovementCode == "TRANSFER_IN")
                .ToArray();
            if (inbound.Length != 1 || companion.Count != transferGroup.Count() + 1
                || companion.Any(f => f.CompanyCode != companyCode
                    || f.BranchCode != branchCode || f.ItemCode != itemCode
                    || f.CostMethod != StockCostMethods.Fifo
                    || f.StockPostingId != inbound[0].StockPostingId
                    || f.LedgerEpochId != inbound[0].LedgerEpochId
                    || f.ValuationStatus != StockValuationStatuses.Valued)
                || companion.Count(f => f.MovementCode == "TRANSFER_OUT")
                    != transferGroup.Count()
                || inbound[0].Direction != 1
                || inbound[0].BaseQty != transferGroup.Sum(f => f.BaseQty)
                || inbound[0].CostAmount != transferGroup.Sum(f => f.CostAmount))
                throw Invalid($"FIFO transfer history {transferGroup.Key} has no matching receipt.");
        }

        var activeByLayer = active
            .Where(c => facts[c.IssueValuationFactId].MovementCode != "TRANSFER_OUT")
            .GroupBy(c => c.FifoLayerId)
            .ToDictionary(g => g.Key, g => g.ToArray());
        var returnAdjustments = new Dictionary<long, IReadOnlyList<StockValuationFact>>();
        foreach (var layer in layers)
        {
            if (!facts.TryGetValue(layer.OriginValuationFactId, out var origin))
                continue;
            if (origin.MovementCode == "SALE_RETURN_IN"
                && origin.ValuationSource == StockValuationSources.OriginalSaleReturn)
                returnAdjustments[origin.Id] = await StockReplayFifoSalesReturnValueAdjustment
                    .ReadVerifiedAsync(db, origin, cancellationToken);
            else if (origin.MovementCode == "PRODUCTION_STOCK_RETURN_IN"
                && origin.ValuationSource == StockValuationSources.ProductionActual)
                returnAdjustments[origin.Id] = await StockReplayFifoProductionReturnValueAdjustment
                    .ReadVerifiedAsync(db, origin, cancellationToken);
            else if (origin.MovementCode == "FINISHED_GOOD_IN"
                && origin.ValuationSource == StockValuationSources.ProductionActual)
                returnAdjustments[origin.Id] = await StockReplayWacReceiptRestatementWriter
                    .ReadVerifiedFifoAdjustmentsAsync(db, origin, cancellationToken);
            else if (origin.MovementCode == "RECEIPT_IN"
                && (origin.ValuationSource == StockValuationSources.ReceiptActual
                    || origin.CostMethod == StockCostMethods.Fifo
                        && origin.ValuationSource == StockValuationSources.Fifo)
                && origin.SourceDocumentType == IvTrxTypes.GoodsReceive)
                returnAdjustments[origin.Id] = await ReadVerifiedPurchaseAdjustmentsAsync(
                    db, origin, cancellationToken);
        }
        foreach (var layer in layers)
        {
            if (!facts.TryGetValue(layer.OriginValuationFactId,
                    out var origin)
                || origin.StockPostingId != layer.OriginStockPostingId
                || origin.CompanyCode != companyCode
                || origin.BranchCode != branchCode
                || origin.ItemCode != itemCode
                || origin.CostMethod != StockCostMethods.Fifo
                || origin.Direction != 1 || origin.BaseQty != layer.OriginalQty
                || origin.CostAmount != layer.OriginalValue
                || origin.EffectiveAt != layer.ReceiptEffectiveAt
                || origin.BaseUom != layer.BaseUom
                || origin.ValuationStatus != StockValuationStatuses.Valued
                || layer.OriginalQty <= 0m || layer.OriginalValue < 0m
                || StockLedgerPrecision.Money(layer.OriginalValue + layer.AccumulatedAdjustment) < 0m
                || layer.AccumulatedAdjustment != StockLedgerPrecision.Money(
                    returnAdjustments.GetValueOrDefault(origin.Id)?.Sum(f => f.SignedValue) ?? 0m))
                throw Invalid($"FIFO layer {layer.Id} has an invalid origin.");
            if (reversedLayerIds.Contains(layer.Id))
            {
                if (layer.Status != StockFifoLayerStatuses.Closed
                    || layer.RemainingQty != 0m
                    || layer.RemainingValue != 0m
                    || layer.CurrentUnitCost != 0m
                    || layer.AccumulatedAdjustment != 0m)
                    throw Invalid($"Reversed FIFO layer {layer.Id} still has active stock.");
                continue;
            }
            if (layer.RemainingQty < 0m || layer.RemainingValue < 0m
                || layer.Status != (layer.RemainingQty == 0m
                    ? StockFifoLayerStatuses.Closed
                    : StockFifoLayerStatuses.Open)
                || activeByLayer.GetValueOrDefault(layer.Id) is { } allocations
                    && (StockLedgerPrecision.Quantity(layer.OriginalQty
                            - allocations.Sum(c => c.ConsumedQty))
                        != layer.RemainingQty
                        || StockLedgerPrecision.Money(layer.OriginalValue + layer.AccumulatedAdjustment
                            - allocations.Sum(c => c.ConsumedValue))
                            != layer.RemainingValue)
                || !activeByLayer.ContainsKey(layer.Id)
                    && (layer.OriginalQty != layer.RemainingQty
                        || StockLedgerPrecision.Money(layer.OriginalValue + layer.AccumulatedAdjustment)
                            != layer.RemainingValue)
                || layer.RemainingQty == 0m
                    && layer.CurrentUnitCost != 0m
                || layer.RemainingQty > 0m
                    && layer.CurrentUnitCost != StockLedgerPrecision.Money(
                        layer.RemainingValue / layer.RemainingQty)
                    && (activeByLayer.ContainsKey(layer.Id) || layer.AccumulatedAdjustment != 0m
                        || layer.CurrentUnitCost != origin.UnitCost))
                throw Invalid($"FIFO layer {layer.Id} does not reconcile to its origin and active issues.");
        }
        foreach (var row in rows)
        {
            if (!facts.TryGetValue(row.IssueValuationFactId, out var fact)
                || row.CompanyCode != companyCode
                || row.BranchCode != branchCode
                || fact.CompanyCode != companyCode
                || fact.BranchCode != branchCode
                || fact.ItemCode != itemCode
                || fact.CostMethod != StockCostMethods.Fifo
                || row.ConsumedQty <= 0m || row.ConsumedValue < 0m
                || row.SplitOrdinal != fact.SplitOrdinal)
                throw Invalid($"FIFO consumption {row.Id} has no matching fact.");
            if (row.ReversesConsumptionId is long targetId)
            {
                var target = byConsumptionId[targetId];
                if (fact.ReversesValuationFactId
                        != target.IssueValuationFactId
                    || fact.Direction != 1
                    || fact.ValuationStatus != StockValuationStatuses.Reversed)
                    throw Invalid($"FIFO consumption {row.Id} has no exact issue reversal.");
            }
            else if (!reversedIds.Contains(row.Id))
            {
                var receiptLayer = layers.Single(l => l.Id == row.FifoLayerId);
                var issueEffectiveAt = fact.InventoryHistoryId is int iHistId
                    && countKeys.TryGetValue(iHistId, out var issueCountKey)
                    ? issueCountKey.EffectiveAt : DateTime.MinValue;
                var issueSequence = fact.InventoryHistoryId is int sHistId
                    && countKeys.TryGetValue(sHistId, out var seqCountKey)
                    ? seqCountKey.OriginalPostingSequence : 0L;
                var receiptHistoryId = facts[receiptLayer.OriginValuationFactId].InventoryHistoryId;
                var receiptKey = receiptHistoryId is int rHistId
                    && countKeys.TryGetValue(rHistId, out var recCountKey)
                    ? recCountKey : (StockReplayEventKey?)null;
                if (fact.Direction != -1
                    || fact.ValuationStatus != StockValuationStatuses.Valued
                    || fact.InventoryHistoryId is null
                    || !histories.TryGetValue(fact.InventoryHistoryId.Value,
                        out var issueHistory)
                    || !postings.TryGetValue(
                        issueHistory.StockPostingId!.Value,
                        out var issueOwner)
                    || fact.EffectiveAt != (issueEffectiveAt == DateTime.MinValue ? issueOwner.EffectiveAt : issueEffectiveAt)
                    || !postings.TryGetValue(receiptLayer.OriginStockPostingId, out var receiptOwner)
                    || fact.EffectiveAt < (receiptKey?.EffectiveAt ?? receiptOwner.EffectiveAt)
                    || fact.EffectiveAt == (receiptKey?.EffectiveAt ?? receiptOwner.EffectiveAt)
                        && (issueSequence > 0L ? issueSequence : issueOwner.PostingSequence)
                            < (receiptKey?.OriginalPostingSequence ?? receiptOwner.PostingSequence)
                    || reversedFactIds.Contains(fact.Id))
                    throw Invalid($"FIFO consumption {row.Id} has no active issue fact.");
            }
        }
        foreach (var group in active.GroupBy(c => c.IssueValuationFactId))
        {
            var fact = facts[group.Key];
            if (StockLedgerPrecision.Quantity(group.Sum(c => c.ConsumedQty))
                    != fact.BaseQty
                || StockLedgerPrecision.Money(group.Sum(c => c.ConsumedValue))
                    != fact.CostAmount)
                throw Invalid($"FIFO issue fact {fact.Id} has incomplete active consumption.");
        }
        var quantity = StockLedgerPrecision.Quantity(
            layers.Sum(l => l.RemainingQty));
        var value = StockLedgerPrecision.Money(
            layers.Sum(l => l.RemainingValue));
        if (quantity != state.OnHandBaseQty || value != state.InventoryValue)
            throw Invalid($"Item {itemCode} FIFO layers differ from its cost state.");
        // Bind a return layer to its exact active FIFO sale allocations. All
        // consumption and reversal rows were checked above; document ownership
        // is checked separately by the locked receipt route.
        var returnOriginIds = layers.Where(l => !reversedLayerIds.Contains(l.Id)
                && facts[l.OriginValuationFactId].MovementCode == "SALE_RETURN_IN"
                && facts[l.OriginValuationFactId].ValuationSource == StockValuationSources.OriginalSaleReturn)
            .Select(l => l.OriginValuationFactId).ToArray();
        var returnRoots = await db.SalesReturnCostAllocations.AsNoTracking()
            .Where(a => a.CompanyCode == companyCode && a.BranchCode == branchCode
                && a.ReversesAllocationId == null && a.ReturnValuationFactId.HasValue
                && returnOriginIds.Contains(a.ReturnValuationFactId.Value))
            .ToArrayAsync(cancellationToken);
        var returnRootIds = returnRoots.Select(a => a.Id).ToArray();
        var returnReversals = await db.SalesReturnCostAllocations.AsNoTracking()
            .Where(a => a.ReversesAllocationId.HasValue
                && returnRootIds.Contains(a.ReversesAllocationId.Value))
            .ToArrayAsync(cancellationToken);
        var bindings = new Dictionary<long, StockReplayFifoSalesReturnBinding>();
        foreach (var layer in layers.Where(l => returnOriginIds.Contains(l.OriginValuationFactId)))
        {
            var roots = returnRoots.Where(a => a.ReturnValuationFactId == layer.OriginValuationFactId).ToArray();
            var current = roots.Where(a => !returnReversals.Any(r => r.ReversesAllocationId == a.Id))
                .OrderBy(a => facts.TryGetValue(a.OriginalValuationFactId, out var fact)
                    ? fact.SplitOrdinal : int.MaxValue).ThenBy(a => a.Id).ToArray();
            if (current.Length == 0 || roots.Any(a => returnReversals.Count(r => r.ReversesAllocationId == a.Id) > 1)
                || !facts.TryGetValue(current[0].OriginalValuationFactId, out var sale)
                || sale.InventoryHistoryId is not int saleHistoryId
                || !histories.TryGetValue(saleHistoryId, out var saleHistory)
                || saleHistory.TrxType != IvTrxTypes.SalesOut
                || sale.MovementCode != "SALE_OUT" || sale.Direction != -1
                || sale.SplitOrdinal != 0
                || sale.BaseQty <= 0m
                || !active.Any(c => c.IssueValuationFactId == sale.Id))
                continue;
            var saleSplits = active.Select(c => facts[c.IssueValuationFactId])
                .Where(f => f.InventoryHistoryId == saleHistoryId)
                .DistinctBy(f => f.Id).OrderBy(f => f.SplitOrdinal).ToArray();
            if (saleSplits.Length == 0 || saleSplits.Select((f, i) => f.SplitOrdinal == i).Any(ok => !ok)
                || saleSplits.Select(f => f.PostingLineNo).Distinct().Count() != 1
                || current.Any(a => a.ReturnDocumentType != current[0].ReturnDocumentType
                    || a.ReturnDocumentNo != current[0].ReturnDocumentNo
                    || a.ReturnDocumentLine != current[0].ReturnDocumentLine
                    || a.ReturnCostingRevision != current[0].ReturnCostingRevision
                    || a.OriginalOwnerType != current[0].OriginalOwnerType
                    || a.OriginalOwnerDocumentNo != current[0].OriginalOwnerDocumentNo
                    || a.OriginalOwnerDocumentLine != current[0].OriginalOwnerDocumentLine))
                continue;
            IReadOnlyList<StockReplayFifoSalesReturnAllocationWriter.ReturnSlice> slices;
            try
            {
                slices = StockReplayFifoSalesReturnAllocationWriter.Allocate(
                    saleSplits.Select(f => (f.BaseQty, f.CostAmount)).ToArray(), layer.OriginalQty);
            }
            catch (StockLedgerException)
            {
                continue;
            }
            if (current.Length != slices.Count || current.Where((a, i) =>
                    a.OriginalValuationFactId != saleSplits[slices[i].Ordinal].Id
                    || a.ReturnedBaseQty != slices[i].Quantity
                    || a.ReturnedCostAmount != slices[i].Value).Any()
                || StockLedgerPrecision.Money(current.Sum(a => a.ReturnedCostAmount))
                    != StockLedgerPrecision.Money(layer.OriginalValue + layer.AccumulatedAdjustment))
                continue;
            bindings[layer.Id] = new(saleHistoryId, sale.Id, current[0].Id,
                layer.OriginalQty, StockLedgerPrecision.Money(current.Sum(a => a.ReturnedCostAmount)),
                StockReplayFifoSalesReturnAllocationWriter.Signature(current));
        }
        var prodReturnLayers = layers.Where(l => !reversedLayerIds.Contains(l.Id)
                && facts[l.OriginValuationFactId].MovementCode == "PRODUCTION_STOCK_RETURN_IN"
                && facts[l.OriginValuationFactId].ValuationSource == StockValuationSources.ProductionActual
                && facts[l.OriginValuationFactId].InventoryHistoryId.HasValue)
            .ToArray();
        var prodBindings = new Dictionary<long, StockReplayFifoProductionReturnBinding>();
        if (prodReturnLayers.Length > 0)
        {
            var prodReturnHistoryIds = prodReturnLayers
                .Select(l => facts[l.OriginValuationFactId].InventoryHistoryId!.Value)
                .Distinct().ToArray();
            var prodReturnFacts = await db.ProductionStockReturnFacts.AsNoTracking()
                .Where(f => f.ReversesFactId == null
                    && prodReturnHistoryIds.Contains(f.InventoryHistoryId))
                .ToArrayAsync(cancellationToken);
            var prodMoveIds = prodReturnFacts.Select(f => f.ProductionMovementId).Distinct().ToArray();
            var prodReturnMoves = await db.ProductionBalLotMovements.AsNoTracking()
                .Where(m => prodMoveIds.Contains(m.Uid))
                .ToDictionaryAsync(m => m.Uid, cancellationToken);
            var prodLotIds = prodReturnMoves.Values.Select(m => m.ProductionBalLotId).Distinct().ToArray();
            var prodIssueMoves = await db.ProductionBalLotMovements.AsNoTracking()
                .Where(m => m.CompanyCode == companyCode && m.BranchCode == branchCode
                    && prodLotIds.Contains(m.ProductionBalLotId)
                    && m.MovementType == ErpWeb.Model.Entities.Production.ProductionBalLotMovementTypes.Issue
                    && m.OriginalMovementId == null
                    && m.InventoryHistoryId.HasValue)
                .ToArrayAsync(cancellationToken);
            foreach (var layer in prodReturnLayers)
            {
                var origin = facts[layer.OriginValuationFactId];
                var retHistoryId = origin.InventoryHistoryId!.Value;
                var retFact = prodReturnFacts.SingleOrDefault(f => f.InventoryHistoryId == retHistoryId);
                if (retFact is null
                    || !prodReturnMoves.TryGetValue(retFact.ProductionMovementId, out var retMove))
                    continue;
                var issues = prodIssueMoves.Where(m => m.ProductionBalLotId == retMove.ProductionBalLotId).ToArray();
                if (issues.Length != 1 || issues[0].InventoryHistoryId is not int issueHistoryId)
                    continue;
                prodBindings[layer.Id] = new(issueHistoryId, retHistoryId, layer.OriginalQty,
                    StockLedgerPrecision.Money(layer.OriginalValue + layer.AccumulatedAdjustment));
            }
        }
        var positions = layers.Where(l => !reversedLayerIds.Contains(l.Id))
            .Select(l =>
        {
            var originFact = facts[l.OriginValuationFactId];
            var key = originFact.InventoryHistoryId is int historyId
                && countKeys.TryGetValue(historyId, out var countKey)
                    ? countKey
                    : new StockReplayEventKey(l.ReceiptEffectiveAt,
                        StockReplayEventKey.OrdinaryClass,
                        postings[l.OriginStockPostingId].PostingSequence,
                        OriginLine(originFact), 0);
            if (key.EffectiveAt != l.ReceiptEffectiveAt)
                throw Invalid($"FIFO layer {l.Id} differs from its canonical receipt key.");
            return new StockReplayFifoLayerPosition(
                l.Id, l.OriginValuationFactId, l.OriginStockPostingId,
                key.OriginalPostingSequence,
                l.ReceiptEffectiveAt, l.OriginalQty, l.OriginalValue,
                l.AccumulatedAdjustment, l.RemainingQty, l.RemainingValue,
                l.CurrentUnitCost, l.BaseUom, l.Status,
                Convert.ToHexString(l.RowVersion), key,
                bindings.GetValueOrDefault(l.Id),
                prodBindings.GetValueOrDefault(l.Id));
        }).ToArray();
        var consumptions = active.Select(c =>
            new StockReplayFifoConsumptionPosition(c.Id,
                c.IssueValuationFactId, c.FifoLayerId,
                c.ConsumedQty, c.ConsumedValue, c.SplitOrdinal,
                facts[c.IssueValuationFactId].MovementCode != "TRANSFER_OUT",
                countKeys.TryGetValue(facts[c.IssueValuationFactId]
                        .InventoryHistoryId!.Value, out var countKey)
                    ? countKey
                    : new StockReplayEventKey(
                        facts[c.IssueValuationFactId].EffectiveAt,
                        StockReplayEventKey.OrdinaryClass,
                        postings[histories[facts[c.IssueValuationFactId]
                            .InventoryHistoryId!.Value].StockPostingId!.Value]
                            .PostingSequence,
                        $"H{facts[c.IssueValuationFactId].InventoryHistoryId!.Value:D10}",
                        0)))
            .ToArray();
        var hash = StockPostingFingerprint.Create(new
        {
            companyCode, branchCode, itemCode,
            state.OnHandBaseQty, state.InventoryValue,
            StateRowVersion = Convert.ToHexString(state.RowVersion),
            Layers = positions, ActiveConsumptions = consumptions,
            ReturnAdjustments = returnAdjustments.OrderBy(p => p.Key)
                .SelectMany(p => p.Value.OrderBy(f => f.Id).Select(f => new
                {
                    Origin = p.Key, f.Id, f.StockPostingId, f.Direction, f.CostAmount
                })).ToArray()
        }, new { }).RequestFingerprint;
        return new(companyCode, branchCode, itemCode,
            quantity, value, positions, consumptions, hash);
    }

    private static StockLedgerException Invalid(string message) =>
        new(new StockLedgerError(StockLedgerErrorCodes.LedgerMismatch, message));

    private sealed record CountLineage(
        IReadOnlyDictionary<int, StockReplayEventKey> ActiveKeys,
        IReadOnlyDictionary<int, StockCountReplayGeneration> RemovedByOriginalHistory,
        IReadOnlySet<int> RemovedHistoryIds);

    private static async Task<CountLineage> ReadCountLineageAsync(
        AppDbContext db, string companyCode, string branchCode,
        IReadOnlyCollection<StockValuationFact> facts,
        IReadOnlyCollection<StockValuationFact> factReversals,
        CancellationToken cancellationToken)
    {
        var originalFacts = facts.Where(f =>
                f.SourceDocumentType == "IV_STOCK_COUNT"
                && f.InventoryHistoryId.HasValue
                && f.ReversesValuationFactId is null
                && f.OriginalValuationFactId is null).ToArray();
        var originalHistoryIds = originalFacts.Select(f =>
            f.InventoryHistoryId!.Value).Distinct().ToArray();
        if (originalHistoryIds.Length == 0)
            return new(new Dictionary<int, StockReplayEventKey>(),
                new Dictionary<int, StockCountReplayGeneration>(),
                new HashSet<int>());
        var generations = await db.StockCountReplayGenerations.AsNoTracking()
            .Where(g => g.CompanyCode == companyCode
                && g.BranchCode == branchCode
                && g.AdjustmentHistoryId.HasValue
                && originalHistoryIds.Contains(g.AdjustmentHistoryId.Value))
            .ToArrayAsync(cancellationToken);
        if (generations.Length != originalHistoryIds.Length
            || generations.Select(g => g.AdjustmentHistoryId)
                .Distinct().Count() != generations.Length)
            throw Invalid("FIFO count facts have ambiguous generations.");
        var lineIds = generations.Select(g => g.StockCountLineId)
            .Distinct().ToArray();
        var active = await StockCountGenerationResolver.ResolveActiveAsync(db,
            companyCode, branchCode, lineIds, cancellationToken);
        var lineage = await db.StockCountReplayGenerations.AsNoTracking()
            .Where(g => g.CompanyCode == companyCode
                && g.BranchCode == branchCode
                && lineIds.Contains(g.StockCountLineId))
            .ToArrayAsync(cancellationToken);
        var byGeneration = lineage.ToDictionary(g => g.Id);
        var children = lineage.Where(g => g.PreviousGenerationId.HasValue)
            .ToDictionary(g => g.PreviousGenerationId!.Value);
        var allOriginalIds = await db.StockValuationFacts.AsNoTracking()
            .Where(f => f.SourceDocumentType == "IV_STOCK_COUNT"
                && f.InventoryHistoryId.HasValue
                && originalHistoryIds.Contains(f.InventoryHistoryId.Value)
                && f.ReversesValuationFactId == null
                && f.OriginalValuationFactId == null)
            .Select(f => f.Id).ToArrayAsync(cancellationToken);
        if (!allOriginalIds.Order().SequenceEqual(
                originalFacts.Select(f => f.Id).Order()))
            throw Invalid("FIFO count facts have incomplete layer coverage.");
        var reversalByOriginal = factReversals
            .Where(f => f.ReversesValuationFactId.HasValue)
            .GroupBy(f => f.ReversesValuationFactId!.Value)
            .ToDictionary(g => g.Key, g => g.ToArray());
        var keys = new Dictionary<int, StockReplayEventKey>();
        var removed = new Dictionary<int, StockCountReplayGeneration>();
        var removedHistoryIds = new HashSet<int>();
        foreach (var generation in generations)
        {
            var historyId = generation.AdjustmentHistoryId!.Value;
            StockCountReplayGeneration? parent = null;
            if (!active.TryGetValue(generation.StockCountLineId,
                    out var leaf)
                || generation.PreviousGenerationId is long parentId
                    && (!byGeneration.TryGetValue(parentId, out parent)
                        || parent.StockCountLineId != generation.StockCountLineId
                        || !parent.IsRemoval
                            && (parent.AnchorPostingId != generation.AnchorPostingId
                                || parent.AnchorPostingSequence
                                    != generation.AnchorPostingSequence
                                || parent.EffectiveAt != generation.EffectiveAt
                                || parent.AdjustmentHistoryId.HasValue
                                    && generation.ReversalHistoryId is null))
                || (parent is null || parent.IsRemoval)
                    && generation.WritePostingId != generation.AnchorPostingId
                || generation.SignedAdjustmentQty == 0m)
                throw Invalid("FIFO count needs one unchanged initial adjustment origin.");
            if (leaf.Id == generation.Id && !leaf.IsRemoval)
            {
                keys.Add(historyId, new StockReplayEventKey(
                    generation.EffectiveAt, StockReplayEventKey.CountClass,
                    generation.AnchorPostingSequence,
                    $"C{generation.StockCountLineId:D10}", 0));
                continue;
            }
            if (!children.TryGetValue(generation.Id, out var removal)
                || removal.StockCountLineId != generation.StockCountLineId
                || removal.AnchorPostingId != generation.AnchorPostingId
                || removal.AnchorPostingSequence
                    != generation.AnchorPostingSequence
                || removal.ReversalHistoryId is not int reversalHistoryId
                || originalFacts.Where(f => f.InventoryHistoryId == historyId)
                    .Any(f => !reversalByOriginal.TryGetValue(f.Id,
                            out var reversals)
                        || reversals.Length != 1
                        || reversals[0].InventoryHistoryId
                            != reversalHistoryId
                        || reversals[0].StockPostingId
                            != removal.WritePostingId
                        || reversals[0].SourceDocumentType
                            != "IV_STOCK_COUNT"))
                throw Invalid("FIFO count removal has incomplete fact reversals.");
            removed.Add(historyId, removal);
            removedHistoryIds.Add(historyId);
            removedHistoryIds.Add(reversalHistoryId);
        }
        return new(keys, removed, removedHistoryIds);
    }

    private static async Task<IReadOnlyList<StockValuationFact>> ReadVerifiedPurchaseAdjustmentsAsync(
        AppDbContext db,
        StockValuationFact origin,
        CancellationToken cancellationToken)
    {
        var primaries = await db.StockValuationFacts.AsNoTracking()
            .Include(f => f.StockPosting)
            .Where(f => f.OriginalValuationFactId == origin.Id
                && f.ReversesValuationFactId == null
                && f.InventoryHistoryId == null
                && f.CostMethod == StockCostMethods.Fifo
                && f.ValuationSource == StockValuationSources.PurchasePriceVariance)
            .ToArrayAsync(cancellationToken);
        if (primaries.Length == 0)
            return [];

        var primaryIds = primaries.Select(f => f.Id).ToArray();
        var reversals = primaryIds.Length == 0
            ? []
            : await db.StockValuationFacts.AsNoTracking()
                .Include(f => f.StockPosting)
                .Where(f => f.CompanyCode == origin.CompanyCode
                    && f.BranchCode == origin.BranchCode
                    && f.ItemCode == origin.ItemCode
                    && f.ReversesValuationFactId.HasValue
                    && primaryIds.Contains(f.ReversesValuationFactId.Value))
                .ToArrayAsync(cancellationToken);
        var byPrimaryId = primaries.ToDictionary(f => f.Id);
        foreach (var primary in primaries)
        {
            var posting = primary.StockPosting;
            var expectedMovement = primary.Direction > 0
                ? "PURCHASE_PRICE_VARIANCE_IN" : "PURCHASE_PRICE_VARIANCE_OUT";
            if (posting is null || posting.SealedAtUtc is null
                || posting.CompanyCode != origin.CompanyCode
                || posting.BranchCode != origin.BranchCode
                || posting.LedgerEpochId != origin.LedgerEpochId
                || posting.SourceModule != "PROCUREMENT"
                || posting.SourceDocumentType is not ("PO_CDN" or "PO_INVOICE")
                || posting.PostingRole != "PRIMARY"
                || primary.CompanyCode != origin.CompanyCode
                || primary.BranchCode != origin.BranchCode
                || primary.LedgerEpochId != origin.LedgerEpochId
                || primary.ItemCode != origin.ItemCode
                || primary.BaseUom != origin.BaseUom
                || primary.BaseQty != 0m
                || primary.Direction is not (-1 or 1)
                || primary.MovementCode != expectedMovement
                || primary.ValuationStatus != StockValuationStatuses.Valued
                || primary.CostAmount <= 0m
                || StockLedgerPrecision.Money(primary.CostAmount) != primary.CostAmount
                || primary.BaseCostAmount != primary.CostAmount)
                throw Invalid($"Receipt fact {origin.Id} has inconsistent FIFO purchase adjustment metadata.");
        }
        var reversedParents = new HashSet<long>();
        foreach (var reversal in reversals)
        {
            var prior = byPrimaryId[reversal.ReversesValuationFactId!.Value];
            var posting = reversal.StockPosting;
            var priorPosting = prior.StockPosting!;
            var expectedMovement = reversal.Direction > 0
                ? "PURCHASE_PRICE_VARIANCE_IN" : "PURCHASE_PRICE_VARIANCE_OUT";
            if (!reversedParents.Add(prior.Id)
                || posting is null || posting.SealedAtUtc is null
                || posting.CompanyCode != origin.CompanyCode
                || posting.BranchCode != origin.BranchCode
                || posting.LedgerEpochId != origin.LedgerEpochId
                || posting.SourceModule != "PROCUREMENT"
                || posting.SourceDocumentType != priorPosting.SourceDocumentType
                || posting.PostingRole != "REVERSAL"
                || posting.ReversesPostingId != priorPosting.Id
                || reversal.InventoryHistoryId is not null
                || reversal.CompanyCode != origin.CompanyCode
                || reversal.BranchCode != origin.BranchCode
                || reversal.LedgerEpochId != origin.LedgerEpochId
                || reversal.ItemCode != origin.ItemCode
                || reversal.BaseUom != origin.BaseUom
                || reversal.BaseQty != 0m
                || reversal.CostMethod != StockCostMethods.Fifo
                || reversal.ValuationSource != StockValuationSources.PurchasePriceVariance
                || reversal.ValuationStatus != StockValuationStatuses.Reversed
                || reversal.OriginalValuationFactId != prior.Id
                || reversal.Direction != -prior.Direction
                || reversal.CostAmount != prior.CostAmount
                || reversal.BaseCostAmount != reversal.CostAmount
                || reversal.MovementCode != expectedMovement)
                throw Invalid($"Receipt fact {origin.Id} has invalid FIFO purchase adjustment reversal lineage.");
        }
        return [.. primaries, .. reversals];
    }

    private static string OriginLine(StockValuationFact fact) =>
        fact.InventoryHistoryId is int historyId
            ? $"H{historyId:D10}"
            : $"V{fact.Id:D20}";
}
