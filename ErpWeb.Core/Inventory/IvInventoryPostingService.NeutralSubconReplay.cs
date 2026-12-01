using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Core.Subcon;
using ErpWeb.Core.Purchase;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Inventory;

public sealed partial class IvInventoryPostingService
{
    internal Func<bool, Task>? TestHookAfterNeutralSubconPlan { get; set; }

    internal sealed record NeutralSubconDispatchProof(
        int HistoryId, int BatchNo, int BatchId, long DispatchId,
        long LinkId, long AllocationId, int SourcePileId, int CustodyPileId,
        long? StandardRevisionId, bool IsFifo, string Fingerprint);

    // This route does not remap procurement settlement lineage. Check it both
    // during planning and again while holding the branch and purchase-order locks.
    private static async Task<bool> HasNoNeutralSubconGrPurchaseDependenciesAsync(
        AppDbContext db, string company, string branch, string? poNo,
        short? poRelNo, short? poLineNo, string itemCode, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(poNo) || poRelNo is null || poLineNo is null)
            return false;
        var line = await db.PoOrderDetails.AsNoTracking().SingleOrDefaultAsync(d =>
            d.CompanyCode == company && d.BranchCode == branch && d.PoNo == poNo
            && d.PoRelNo == poRelNo && d.Line == poLineNo, cancellationToken);
        if (line is null || line.ICode != itemCode || line.InvoicedQty != 0m)
            return false;
        if (await db.PoInvoices.AsNoTracking().AnyAsync(i =>
            i.CompanyCode == company && i.BranchCode == branch && i.Status == PoInvoiceStatuses.Posted
            && i.Details.Any(d => d.PoNo == poNo && d.PoRelNo == poRelNo && d.PoLineNo == poLineNo),
            cancellationToken))
            return false;
        return !await db.PurchaseReceiptCostSettlements.AsNoTracking().AnyAsync(s =>
            s.CompanyCode == company && s.BranchCode == branch && s.PoNo == poNo
            && s.PoRelNo == poRelNo && s.PoLineNo == poLineNo, cancellationToken);
    }

    // A receipt may cross exactly one still-active dispatch only when that
    // transfer's original amount and the entire custody position are unchanged.
    private static async Task<NeutralSubconDispatchProof?> ProveNeutralSubconDispatchAsync(
        AppDbContext db, string company, string branch, string itemCode,
        int sourcePileId, long epochId, IReadOnlyList<StockReplayPhysicalEvent> sourceEvents,
        StockReplayWacFinancialTail tail, IReadOnlyList<StockReplayWacStep> steps,
        CancellationToken cancellationToken, StockReplayStandardEvent? standardEvent = null,
        StockReplayFifoProjectedIssue? fifoIssue = null, string? fifoSnapshotHash = null)
    {
        if (tail.LaterEvents.Count != 1 || steps.Count != 1 || sourceEvents.Count != 1)
            return null;
        var ev = tail.LaterEvents[0];
        var step = steps[0];
        if (ev.EventId is <= 0 or > int.MaxValue || step.EventId != ev.EventId
            || sourceEvents[0].EventId != ev.EventId || sourceEvents[0].Key != ev.Key
            || ev.OldSignedQuantity != 0m || ev.OldSignedValue != 0m
            || ev.ReplaySignedQuantity != 0m || ev.FixedSignedValue != 0m
            || step.SignedQuantity != 0m || step.SignedValue != 0m
            || step.QuantityBefore != step.QuantityAfter || step.ValueBefore != step.ValueAfter)
            return null;

        var item = await db.IvStockMasters.AsNoTracking().SingleOrDefaultAsync(
            x => x.CompanyCode == company && x.ICode == itemCode, cancellationToken);
        if (item is null || item.LotControl) return null;
        var history = await db.IvTrxHistories.AsNoTracking().SingleOrDefaultAsync(h =>
            h.Id == (int)ev.EventId && h.CompanyCode == company && h.BranchCode == branch,
            cancellationToken);
        if (history is null || history.TrxType != IvTrxTypes.StockTransfer
            || history.LedgerVersion != 2 || history.LedgerEpochId != epochId
            || history.EntryRole != "ORIGINAL" || history.BatchStatus != IvBatchStatuses.Posted
            || history.StockPostingId is not > 0 || history.ICode != itemCode
            || history.FromBalLocId != sourcePileId || history.ToBalLocId is not > 0
            || history.ToBalLocId == sourcePileId || history.FrStdQty is not > 0m
            || history.ToStdQty != history.FrStdQty || history.FromLotId is not null
            || history.ToLotId is not null || !string.IsNullOrWhiteSpace(history.FrLotNo)
            || !string.IsNullOrWhiteSpace(history.ToLotNo))
            return null;
        var quantity = history.FrStdQty.Value;
        var custodyPileId = history.ToBalLocId.Value;
        if (sourceEvents[0].SignedDelta != -quantity || sourceEvents[0].AbsoluteCountQty is not null
            || !tail.PhysicalByPile.TryGetValue(sourcePileId, out var sourceTail)
            || sourceTail.Count != 1 || sourceTail[0] != sourceEvents[0]
            || !tail.PhysicalByPile.TryGetValue(custodyPileId, out var custodyTail)
            || custodyTail.Count != 1 || custodyTail[0].EventId != ev.EventId
            || custodyTail[0].Key != ev.Key || custodyTail[0].SignedDelta != quantity
            || custodyTail[0].AbsoluteCountQty is not null
            || tail.PhysicalByPile.Any(p => p.Key != sourcePileId && p.Key != custodyPileId && p.Value.Count != 0))
            return null;

        var links = await db.SubconPostingLinks.AsNoTracking().Where(l =>
            l.CompanyCode == company && l.BranchCode == branch
            && l.TrxBatchNo == history.BatchNo && l.IsActive).ToArrayAsync(cancellationToken);
        if (links.Length != 1) return null;
        var link = links[0];
        if (link.DocKind != SubconPostingDocKinds.Dispatch || link.PostingRole != SubconPostingRoles.Primary
            || link.TrxType != IvTrxTypes.StockTransfer || link.StockPostingId != history.StockPostingId
            || link.ReversedByLinkId is not null) return null;
        var dispatch = await db.SubconDispatches.AsNoTracking().Include(d => d.Lines)
            .SingleOrDefaultAsync(d => d.Uid == link.DocId && d.CompanyCode == company
                && d.BranchCode == branch, cancellationToken);
        if (dispatch is null || dispatch.Status != SubconStatuses.Posted
            || dispatch.Mode != SubconModes.Inventory || dispatch.Lines.Count != 1)
            return null;
        var line = dispatch.Lines.Single();
        if (line.IvBalLocId != sourcePileId || line.CustodyBalLocId != custodyPileId
            || line.BaseQty != quantity || line.ItemCode != itemCode || !string.IsNullOrWhiteSpace(line.LotNo))
            return null;
        var allocations = await db.SubconCustodyAllocations.AsNoTracking().Where(a =>
            a.CompanyCode == company && a.BranchCode == branch && a.IsActive
            && (a.DispatchId == dispatch.Uid || a.CustodyBalLocId == custodyPileId))
            .ToArrayAsync(cancellationToken);
        if (allocations.Length != 1) return null;
        var allocation = allocations[0];
        if (allocation.ReturnedBaseQty != 0m || allocation.ConsumedBaseQty != 0m
            || allocation.ScrapBaseQty != 0m || allocation.DispatchedBaseQty != quantity)
            return null;
        var scope = new InventoryTenantScope { CompanyCode = company, BranchCode = branch, UserId = "REPLAY" };
        if (!await SubconInventoryTransferAdapter.MatchesDispatchRollbackEvidenceAsync(
                db, scope, dispatch, link, allocations, cancellationToken)) return null;

        var batch = await db.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.Id == link.TrxBatchId && b.CompanyCode == company && b.BranchCode == branch
            && b.BatchNo == history.BatchNo, cancellationToken);
        var detail = await db.IvTrxBatchDetails.AsNoTracking().Where(d => d.BatchId == link.TrxBatchId)
            .ToArrayAsync(cancellationToken);
        var owner = await db.StockPostings.AsNoTracking().SingleOrDefaultAsync(p =>
            p.Id == history.StockPostingId && p.CompanyCode == company && p.BranchCode == branch,
            cancellationToken);
        if (batch is null || batch.TrxType != IvTrxTypes.StockTransfer || batch.BatchStatus != IvBatchStatuses.Posted
            || batch.TrxDtTime != history.TrxDtTime || link.EffectiveAt != history.TrxDtTime
            || detail.Length != 1 || owner is null || owner.SealedAtUtc is null || owner.LedgerEpochId != epochId
            || owner.SourceModule != "INVENTORY" || owner.SourceDocumentType != IvTrxTypes.StockTransfer
            || owner.PostingRole != "PRIMARY" || owner.SourceDocumentId != batch.Id.ToString()
            || owner.SourceDocumentNo != batch.BatchNo.ToString() || owner.EffectiveAt != ev.Key.EffectiveAt
            || owner.PostingSequence != ev.Key.OriginalPostingSequence)
            return null;
        var balances = await db.IvBalLocs.AsNoTracking().Where(b => b.CompanyCode == company
            && b.BranchCode == branch && (b.Id == sourcePileId || b.Id == custodyPileId))
            .ToArrayAsync(cancellationToken);
        if (balances.Length != 2) return null;
        var source = balances.Single(b => b.Id == sourcePileId);
        var custody = balances.Single(b => b.Id == custodyPileId);
        if (source.ICode != itemCode || custody.ICode != itemCode || source.LotId is not null || custody.LotId is not null
            || !string.IsNullOrWhiteSpace(source.LotNo) || !string.IsNullOrWhiteSpace(custody.LotNo)
            || source.StdUom != line.BaseUom || custody.StdUom != line.BaseUom
            || source.IStatus != line.StockStatus || custody.IStatus != line.StockStatus
            || source.WhCode != line.WarehouseCode || source.LocCode != line.LocationCode
            || custody.WhCode != line.CustodyWarehouseCode || custody.LocCode != line.CustodyLocationCode
            || history.FrWarehouse != source.WhCode || history.FrLocation != source.LocCode
            || history.ToWarehouse != custody.WhCode || history.ToLocation != custody.LocCode
            || history.FrStdUom != line.BaseUom || history.ToStdUom != line.BaseUom
            || history.IStatus != line.StockStatus
            || detail[0].FrWarehouse != source.WhCode || detail[0].FrLocation != source.LocCode
            || !tail.CurrentQuantityByPile.TryGetValue(sourcePileId, out var sourceQty) || sourceQty != source.StdQty
            || !tail.CurrentQuantityByPile.TryGetValue(custodyPileId, out var custodyQty)
            || custodyQty != custody.StdQty || custodyQty != quantity
            || await SubconCustodyGuardService.Instance.IsCustodyWarehouseAsync(
                db, company, branch, source.WhCode, cancellationToken)
            || !await SubconCustodyGuardService.Instance.IsCustodyWarehouseAsync(
                db, company, branch, custody.WhCode, cancellationToken))
            return null;

        var costMethod = fifoIssue is not null ? StockCostMethods.Fifo
            : standardEvent is null ? StockCostMethods.MovingAverage : StockCostMethods.Standard;
        var valuationSource = fifoIssue is not null ? StockValuationSources.Fifo
            : standardEvent is null ? StockValuationSources.MovingAverage : StockValuationSources.Standard;
        var facts = (await StockReplayValuationGenerationResolver.ResolveAsync(
            db, company, branch, [history], cancellationToken))[history.Id].OrderBy(f => f.Id).ToArray();
        if (facts.Length != (fifoIssue is null ? 2 : fifoIssue.PreviousConsumptions.Count + 1)
            || facts.Any(f => f.StockPostingId != owner.Id
                || f.OriginalValuationFactId is not null || f.ReversesValuationFactId is not null
                || f.CostMethod != costMethod || f.ValuationSource != valuationSource
                || f.BaseCostAmount != f.CostAmount || f.FromBalLocId != sourcePileId || f.ToBalLocId != custodyPileId
                || f.SourceDocumentType != IvTrxTypes.StockTransfer
                || f.SourceDocumentId != owner.SourceDocumentId || f.SourceDocumentNo != owner.SourceDocumentNo
                || f.SourceDocumentLine != history.TrxLineNo.ToString(System.Globalization.CultureInfo.InvariantCulture)
                || f.BaseUom != line.BaseUom || f.ItemStatus != line.StockStatus
                || (f.Direction < 0
                    ? f.MovementCode != "TRANSFER_OUT" || f.WarehouseCode != source.WhCode || f.LocationCode != source.LocCode
                    : f.MovementCode != "TRANSFER_IN" || f.WarehouseCode != custody.WhCode || f.LocationCode != custody.LocCode))
            || facts.Count(f => f.Direction == -1) != (fifoIssue?.PreviousConsumptions.Count ?? 1)
            || facts.Count(f => f.Direction == 1) != 1)
            return null;
        EffectiveStandardCost? standardRevision = null;
        try
        {
            if (fifoIssue is not null)
            {
                var oldShape = fifoIssue.PreviousConsumptions.Select(c => (c.LayerId, c.Quantity, c.Value))
                    .OrderBy(c => c.LayerId).ThenBy(c => c.Quantity).ThenBy(c => c.Value).ToArray();
                var newShape = fifoIssue.Allocations.Select(a => (a.LayerId, a.Quantity, a.Value))
                    .OrderBy(a => a.LayerId).ThenBy(a => a.Quantity).ThenBy(a => a.Value).ToArray();
                var outbound = facts.Where(f => f.Direction == -1).ToArray();
                var inbound = facts.Single(f => f.Direction == 1);
                if (standardEvent is not null || string.IsNullOrWhiteSpace(fifoSnapshotHash)
                    || fifoIssue.IsCandidate || fifoIssue.DepletesPool || fifoIssue.Key != ev.Key
                    || history.ValuationStatus != StockValuationStatuses.Valued
                    || fifoIssue.PreviousConsumptions.Count == 0 || !oldShape.SequenceEqual(newShape)
                    || fifoIssue.PreviousConsumptions.Any(c => c.DepletesPool || c.IssueKey != ev.Key)
                    || fifoIssue.Quantity != quantity || fifoIssue.PreviousConsumptions.Sum(c => c.Quantity) != quantity
                    || outbound.Sum(f => f.BaseQty) != quantity || inbound.BaseQty != quantity
                    || outbound.Sum(f => f.CostAmount) != inbound.CostAmount
                    || fifoIssue.Value != inbound.CostAmount
                    || outbound.Any(f => !fifoIssue.PreviousConsumptions.Any(c => c.IssueFactId == f.Id
                        && c.SplitOrdinal == f.SplitOrdinal && c.Quantity == f.BaseQty && c.Value == f.CostAmount)))
                    return null;
            }
            else if (standardEvent is null)
            {
                if (StockReplayWacHistoryEventFactory.Create(history, history.Id, ev.Key, facts) != ev)
                    return null;
            }
            else
            {
                standardRevision = await new ItemStandardCostResolver().ResolveAsync(
                    db, company, branch, itemCode, history.TrxDtTime, cancellationToken);
                if (StockReplayStandardHistoryEventFactory.Create(history, history.Id, ev.Key, facts, standardRevision)
                    != standardEvent)
                    return null;
            }
        }
        catch (StockLedgerException) { return null; }
        var previousAmount = facts.Where(f => f.Direction == -1).Sum(f => f.CostAmount);
        if (step.QuantityBefore < quantity || step.ValueBefore < 0m
            || IvQty.Round(step.QuantityBefore) != step.QuantityBefore
            || StockLedgerPrecision.Money(step.ValueBefore) != step.ValueBefore)
            return null;
        var projectedAmount = fifoIssue is not null ? fifoIssue.Value : standardRevision is not null
            ? StockLedgerPrecision.Money(quantity * standardRevision.TotalStandardCost)
            : quantity == step.QuantityBefore ? step.ValueBefore
                : StockLedgerPrecision.Money(quantity * StockLedgerPrecision.Money(step.ValueBefore / step.QuantityBefore));
        if (projectedAmount != previousAmount) return null;

        var fingerprint = StockPostingFingerprint.Create(new { company, branch, itemCode, ev, step }, new
        {
            CostMethod = costMethod, FifoIssue = fifoIssue, FifoSnapshotHash = fifoSnapshotHash,
            StandardRevisionId = standardRevision?.Id,
            StandardUnitCost = standardRevision?.TotalStandardCost,
            Link = new { link.Uid, link.DocKind, link.DocId, link.DocNo, link.DocumentRevision, link.PostingRole,
                link.TrxType, link.TrxBatchId, link.TrxBatchNo, link.StockPostingId, link.EffectiveAt,
                link.IsActive, link.ReversedByLinkId, link.RowVersion },
            Dispatch = new { dispatch.Uid, dispatch.DocNo, dispatch.TrxDate, dispatch.Status, dispatch.Mode,
                dispatch.SupplierCode, dispatch.DocumentRevision, dispatch.RowVersion },
            Line = new { line.Uid, line.DispatchId, line.LineNo, line.ItemCode, line.Uom, line.BaseUom,
                line.Qty, line.BaseQty, line.ConvFactor, line.StockStatus, line.WarehouseCode, line.LocationCode,
                line.LotNo, line.IvBalLocId, line.CustodyWarehouseCode, line.CustodyLocationCode, line.CustodyBalLocId },
            Allocation = new { allocation.Uid, allocation.DispatchId, allocation.DispatchLineId, allocation.SupplierCode,
                allocation.ItemCode, allocation.BaseUom, allocation.StockStatus, allocation.CustodyBalLocId,
                allocation.CustodyWarehouseCode, allocation.CustodyLocationCode, allocation.DispatchedBaseQty,
                allocation.ReturnedBaseQty, allocation.ConsumedBaseQty, allocation.ScrapBaseQty,
                allocation.IsActive, allocation.PostingLinkId, allocation.RowVersion },
            Batch = new { batch.Id, batch.BatchNo, batch.TrxType, batch.BatchStatus, batch.TrxDtTime },
            Detail = new { detail[0].Id, detail[0].TrxLineNo, detail[0].DocumentRevision, detail[0].ICode,
                detail[0].FromBalLocId, detail[0].ToBalLocId, detail[0].FrStdQty, detail[0].ToStdQty,
                detail[0].FrStdUom, detail[0].ToStdUom, detail[0].IStatus,
                detail[0].FrWarehouse, detail[0].FrLocation, detail[0].ToWarehouse, detail[0].ToLocation },
            Source = new { source.Id, source.ICode, source.WhCode, source.LocCode, source.LotId, source.LotNo,
                source.IStatus, source.StdUom, source.StdQty, source.RowVersion },
            Custody = new { custody.Id, custody.ICode, custody.WhCode, custody.LocCode, custody.LotId, custody.LotNo,
                custody.IStatus, custody.StdUom, custody.StdQty, custody.RowVersion },
            Facts = facts.Select(f => new { f.Id, f.StockPostingId, f.Direction, f.BaseQty, f.CostAmount,
                f.BaseCostAmount, f.FromBalLocId, f.ToBalLocId, f.MovementCode, f.SourceDocumentType,
                f.SourceDocumentId, f.SourceDocumentNo, f.SourceDocumentLine, f.BaseUom, f.ItemStatus,
                f.WarehouseCode, f.LocationCode, f.OriginalValuationFactId, f.ReversesValuationFactId }).ToArray()
        }).SourceSnapshotHash;
        return new(history.Id, batch.BatchNo, batch.Id, dispatch.Uid, link.Uid, allocation.Uid,
            sourcePileId, custodyPileId, standardRevision?.Id, fifoIssue is not null, fingerprint);
    }

    private static Task<NeutralSubconDispatchProof?> ProveNeutralStandardSubconDispatchAsync(
        AppDbContext db, string company, string branch, string itemCode,
        int sourcePileId, long epochId, IReadOnlyList<StockReplayPhysicalEvent> sourceEvents,
        StockReplayStandardFinancialTail tail, IReadOnlyList<StockReplayStandardStep> steps,
        CancellationToken cancellationToken)
    {
        if (tail.LaterEvents.Count != 1 || steps.Count != 1
            || tail.LaterEvents[0].Kind != StockReplayStandardEventKinds.Movement)
            return Task.FromResult<NeutralSubconDispatchProof?>(null);
        var ev = tail.LaterEvents[0];
        var step = steps[0];
        var wacEvent = new StockReplayWacEvent(ev.EventId, ev.Key, ev.OldSignedQuantity,
            ev.OldSignedValue, ev.ReplaySignedQuantity, FixedSignedValue: 0m);
        var wacTail = new StockReplayWacFinancialTail(tail.CurrentQuantity, tail.CurrentValue,
            [wacEvent], tail.PhysicalByPile, tail.CurrentQuantityByPile);
        var wacStep = new StockReplayWacStep(step.EventId, step.QuantityBefore, step.ValueBefore,
            step.SignedQuantity, step.SignedValue, step.QuantityAfter, step.ValueAfter);
        return ProveNeutralSubconDispatchAsync(db, company, branch, itemCode, sourcePileId,
            epochId, sourceEvents, wacTail, [wacStep], cancellationToken, ev);
    }

    private static async Task<NeutralSubconDispatchProof?> ProveNeutralFifoSubconDispatchAsync(
        AppDbContext db, string company, string branch, string itemCode,
        int sourcePileId, long epochId, StockReplayEventKey candidateKey,
        IReadOnlyList<StockReplayPhysicalEvent> sourceEvents,
        StockReplayFifoActiveLayerSnapshot snapshot, StockReplayFifoTailProjection projection,
        CancellationToken cancellationToken)
    {
        if (sourceEvents.Count != 1 || sourceEvents[0].EventId is <= 0 or > int.MaxValue
            || snapshot.Layers.Count is 0 or > 100
            || snapshot.ActiveConsumptions.Count > 1000
            || projection.Issues.Count != 1 || projection.Issues[0].Key != sourceEvents[0].Key
            || projection.Issues[0].Key.CompareTo(candidateKey) <= 0
            || projection.Issues[0].Key.EffectiveAt.Year != candidateKey.EffectiveAt.Year
            || projection.Issues[0].Key.EffectiveAt.Month != candidateKey.EffectiveAt.Month
            || snapshot.Layers.Any(l => l.ReceiptKey is { } key && key.CompareTo(candidateKey) > 0))
            return null;
        var balances = await db.IvBalLocs.AsNoTracking().Where(b =>
            b.CompanyCode == company && b.BranchCode == branch && b.ICode == itemCode)
            .Select(b => new { b.Id, b.StdQty }).ToArrayAsync(cancellationToken);
        if (balances.Length is < 2 or > 10 || balances.Any(b => b.Id <= 0 || b.StdQty < 0m)
            || StockLedgerPrecision.Quantity(balances.Sum(b => b.StdQty)) != snapshot.CurrentQuantity)
            return null;
        var physicalByPile = new Dictionary<int, IReadOnlyList<StockReplayPhysicalEvent>>();
        foreach (var balance in balances.OrderBy(b => b.Id))
            physicalByPile.Add(balance.Id, await StockReplayPhysicalTimelineReader.ReadLaterAsync(
                db, company, branch, balance.Id, candidateKey, cancellationToken));
        var issue = projection.Issues[0];
        var ev = new StockReplayWacEvent(sourceEvents[0].EventId, issue.Key, 0m, 0m, 0m, 0m);
        var step = new StockReplayWacStep(ev.EventId, projection.FinalQuantity, projection.FinalValue,
            0m, 0m, projection.FinalQuantity, projection.FinalValue);
        var tail = new StockReplayWacFinancialTail(snapshot.CurrentQuantity, snapshot.CurrentValue,
            [ev], physicalByPile, balances.ToDictionary(b => b.Id, b => b.StdQty));
        var proof = await ProveNeutralSubconDispatchAsync(db, company, branch, itemCode,
            sourcePileId, epochId, sourceEvents, tail, [step], cancellationToken,
            fifoIssue: issue, fifoSnapshotHash: snapshot.SnapshotHash);
        if (proof is null) return null;
        var history = await db.IvTrxHistories.AsNoTracking().SingleAsync(h => h.Id == proof.HistoryId, cancellationToken);
        var factIds = (await StockReplayValuationGenerationResolver.ResolveAsync(
            db, company, branch, [history], cancellationToken))[history.Id].Select(f => f.Id).ToArray();
        if (await db.StockValuationFacts.AsNoTracking().AnyAsync(f =>
            f.CompanyCode == company && f.BranchCode == branch && f.ItemCode == itemCode
            && f.StockPosting!.SealedAtUtc != null && !factIds.Contains(f.Id)
            && (f.EffectiveAt > candidateKey.EffectiveAt
                || f.EffectiveAt == candidateKey.EffectiveAt
                    && f.StockPosting.PostingSequence > candidateKey.OriginalPostingSequence), cancellationToken))
            return null;
        return proof;
    }

    private static async Task<bool> LockNeutralSubconDispatchAsync(
        AppDbContext db, string company, string branch, string itemCode, NeutralSubconDispatchProof proof,
        CancellationToken cancellationToken)
    {
        if (!db.Database.IsSqlServer()) return true;
        try
        {
            var items = await db.IvStockMasters.FromSqlInterpolated($@"SELECT * FROM dbo.IvStockMaster WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE CompanyCode = {company} AND ICode = {itemCode}").AsNoTracking().ToArrayAsync(cancellationToken);
            if (proof.IsFifo)
            {
                var policies = await db.StockCostPolicyRevisions.FromSqlInterpolated($@"SELECT * FROM dbo.StockCostPolicyRevision WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                    WHERE CompanyCode = {company} AND BranchCode = {branch}").AsNoTracking().ToArrayAsync(cancellationToken);
                var states = await db.StockCostStates.FromSqlInterpolated($@"SELECT * FROM dbo.StockCostState WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                    WHERE CompanyCode = {company} AND BranchCode = {branch} AND ItemCode = {itemCode}").AsNoTracking().ToArrayAsync(cancellationToken);
                var layers = await db.StockFifoLayers.FromSqlInterpolated($@"SELECT TOP (101) * FROM dbo.StockFifoLayer WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                    WHERE CompanyCode = {company} AND BranchCode = {branch} AND ItemCode = {itemCode}").AsNoTracking().ToArrayAsync(cancellationToken);
                if (policies.Length == 0 || states.Length != 1 || states[0].CostMethod != StockCostMethods.Fifo
                    || layers.Length is 0 or > 100) return false;
                var consumptionCount = 0;
                foreach (var layer in layers.OrderBy(l => l.Id))
                {
                    var remaining = 1001 - consumptionCount;
                    var rows = await db.StockFifoLayerConsumptions.FromSqlInterpolated($@"SELECT TOP ({remaining}) * FROM dbo.StockFifoLayerConsumption WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                        WHERE CompanyCode = {company} AND BranchCode = {branch} AND FifoLayerId = {layer.Id}")
                        .AsNoTracking().ToArrayAsync(cancellationToken);
                    consumptionCount += rows.Length;
                    if (consumptionCount > 1000) return false;
                }
            }
            if (proof.StandardRevisionId is long standardRevisionId)
            {
                var policies = await db.StockCostPolicyRevisions.FromSqlInterpolated($@"SELECT * FROM dbo.StockCostPolicyRevision WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                    WHERE CompanyCode = {company} AND BranchCode = {branch}")
                    .AsNoTracking().ToArrayAsync(cancellationToken);
                if (policies.Length == 0) return false;
                var revisions = await db.ItemStandardCostRevisions.FromSqlInterpolated($@"SELECT * FROM dbo.ItemStandardCostRevision WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                    WHERE CompanyCode = {company} AND BranchCode = {branch} AND ItemCode = {itemCode}")
                    .AsNoTracking().ToArrayAsync(cancellationToken);
                if (!revisions.Any(r => r.Id == standardRevisionId)) return false;
            }
            var dispatch = await db.SubconDispatches.FromSqlInterpolated($@"SELECT * FROM dbo.SubconDispatch WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE UID = {proof.DispatchId} AND CompanyCode = {company} AND BranchCode = {branch}")
                .AsNoTracking().ToArrayAsync(cancellationToken);
            var lines = await db.SubconDispatchLines.FromSqlInterpolated($@"SELECT * FROM dbo.SubconDispatchLine WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE DispatchId = {proof.DispatchId}").AsNoTracking().ToArrayAsync(cancellationToken);
            var links = await db.SubconPostingLinks.FromSqlInterpolated($@"SELECT * FROM dbo.SubconPostingLink WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE CompanyCode = {company} AND BranchCode = {branch} AND TrxBatchNo = {proof.BatchNo} AND IsActive = 1")
                .AsNoTracking().ToArrayAsync(cancellationToken);
            var allocations = await db.SubconCustodyAllocations.FromSqlInterpolated($@"SELECT * FROM dbo.SubconCustodyAllocation WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE CompanyCode = {company} AND BranchCode = {branch} AND IsActive = 1
                    AND (DispatchId = {proof.DispatchId} OR CustodyBalLocId = {proof.CustodyPileId})")
                .AsNoTracking().ToArrayAsync(cancellationToken);
            var batch = await db.IvTrxBatches.FromSqlInterpolated($@"SELECT * FROM dbo.IvTrxBatch WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE Id = {proof.BatchId} AND CompanyCode = {company} AND BranchCode = {branch}")
                .AsNoTracking().ToArrayAsync(cancellationToken);
            var details = await db.IvTrxBatchDetails.FromSqlInterpolated($@"SELECT * FROM dbo.IvTrxBatchDetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                WHERE BatchId = {proof.BatchId}").AsNoTracking().ToArrayAsync(cancellationToken);
            var warehouses = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pileId in new[] { proof.SourcePileId, proof.CustodyPileId }.Order())
            {
                var pile = await db.IvBalLocs.FromSqlInterpolated($@"SELECT * FROM dbo.IvBalLoc WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                    WHERE Id = {pileId} AND CompanyCode = {company} AND BranchCode = {branch}")
                    .AsNoTracking().ToArrayAsync(cancellationToken);
                if (pile.Length != 1) return false;
                warehouses.Add(pile[0].WhCode);
            }
            foreach (var warehouse in warehouses.Order(StringComparer.Ordinal))
            {
                var rows = await db.IvWarehouses.FromSqlInterpolated($@"SELECT * FROM dbo.IvWarehouse WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                    WHERE CompanyCode = {company} AND BranchCode = {branch} AND WarehouseCode = {warehouse}")
                    .AsNoTracking().ToArrayAsync(cancellationToken);
                if (rows.Length != 1) return false;
            }
            return items.Length == 1 && dispatch.Length == 1 && lines.Length == 1 && links.Length == 1
                && links[0].Uid == proof.LinkId
                && allocations.Length == 1 && allocations[0].Uid == proof.AllocationId
                && batch.Length == 1 && details.Length == 1;
        }
        catch (SqlException ex) when (ex.Number == 1222) { return false; }
    }
}
