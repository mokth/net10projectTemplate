using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Inventory;

internal sealed record SubconFifoIndependentTailEvidence(string Fingerprint, DateTime EffectiveAt);

public sealed partial class IvInventoryPostingService
{
    private static async Task<(SubconFifoIndependentTailEvidence? IndependentTail, string? Error)>
        CheckSubconFifoTransferTailAsync(AppDbContext db, string companyCode, string branchCode, string itemCode,
            StockReplayEventKey candidateKey, int sourcePileId, int? destinationPileId,
            IReadOnlyList<StockReplayPhysicalEvent> sourceLater, IReadOnlyList<StockReplayPhysicalEvent> destinationLater,
            CancellationToken cancellationToken)
    {
        var ordinaryError = await CheckSimpleFifoTransferTailAsync(db, companyCode, branchCode, itemCode,
            candidateKey, sourcePileId, destinationPileId, sourceLater, destinationLater, cancellationToken);
        var itemPiles = db.IvBalLocs.AsNoTracking().Where(b => b.CompanyCode == companyCode
            && b.BranchCode == branchCode && b.ICode == itemCode).Select(b => b.Id);
        var countPiles = db.IvStockCountLines.AsNoTracking().Where(l => l.Header.CompanyCode == companyCode
            && l.Header.BranchCode == branchCode && l.Header.CountDate >= candidateKey.EffectiveAt.Date
            && (l.Header.Status == "POSTED" || l.Header.Status == "ROLLED_BACK")
            && itemPiles.Contains(l.BalLocId)).Select(l => l.BalLocId);
        if (ordinaryError is null)
        {
            // Zero-adjustment counts have no valuation facts, so the ordinary
            // financial-tail check alone cannot discover them on other piles.
            var otherCountPiles = await countPiles
                .Where(id => id != sourcePileId && (destinationPileId == null || id != destinationPileId.Value))
                .Distinct().OrderBy(id => id).Take(9).ToArrayAsync(cancellationToken);
            if (otherCountPiles.Length > 8)
                return (null, "Backdated FIFO Subcontract replay supports at most eight other affected stock piles.");
            foreach (var pileId in otherCountPiles)
            {
                var events = await StockReplayPhysicalTimelineReader.ReadLaterAsync(db, companyCode, branchCode,
                    pileId, candidateKey, cancellationToken);
                if (events.Any(e => e.AbsoluteCountQty is not null))
                    return (null, "Backdated FIFO Subcontract replay cannot cross a later independent stock count.");
            }
            return (null, null);
        }
        if (sourceLater.Count != 0 && destinationLater.Count != 0) return (null, ordinaryError);
        var ownLater = sourceLater.Concat(destinationLater).ToArray();
        if (ownLater.Length > 100 || ownLater.Any(e => e.EventId is <= 0 or > int.MaxValue
                || e.AbsoluteCountQty is not null)) return (null, ordinaryError);
        var ownIds = ownLater.Select(e => checked((int)e.EventId)).Distinct().ToArray();
        if (ownIds.Length > 0 && await db.IvTrxHistories.AsNoTracking()
                .CountAsync(h => ownIds.Contains(h.Id) && h.TrxType == IvTrxTypes.MiscellaneousIssue,
                    cancellationToken) != ownIds.Length)
            return (null, ordinaryError);

        // Later issues may affect one transfer leg and other company piles.
        // Discover every affected item pile, including count-only activity,
        // before accepting that exception.
        var histories = db.IvTrxHistories.AsNoTracking().Where(h => h.CompanyCode == companyCode
            && h.BranchCode == branchCode && h.TrxDtTime >= candidateKey.EffectiveAt.Date);
        var fromPiles = histories.Where(h => h.FromBalLocId.HasValue && itemPiles.Contains(h.FromBalLocId.Value))
            .Select(h => h.FromBalLocId!.Value);
        var toPiles = histories.Where(h => h.ToBalLocId.HasValue && itemPiles.Contains(h.ToBalLocId.Value))
            .Select(h => h.ToBalLocId!.Value);
        var pileIds = await fromPiles.Union(toPiles).Union(countPiles)
            .Where(id => id != sourcePileId && (destinationPileId == null || id != destinationPileId.Value))
            .OrderBy(id => id).Take(9).ToArrayAsync(cancellationToken);
        if (pileIds.Length == 0) return (null, ordinaryError);
        if (pileIds.Length > 8)
            return (null, "Backdated FIFO Subcontract replay supports at most eight other affected stock piles.");
        var piles = await db.IvBalLocs.AsNoTracking().Where(b => b.CompanyCode == companyCode
                && b.BranchCode == branchCode && b.ICode == itemCode && pileIds.Contains(b.Id))
            .OrderBy(b => b.Id).ToArrayAsync(cancellationToken);
        if (piles.Length != pileIds.Length) return (null, ordinaryError);
        var observed = new List<(IvBalLoc Pile, IReadOnlyList<StockReplayPhysicalEvent> Events)>();
        foreach (var pile in piles)
        {
            var events = await StockReplayPhysicalTimelineReader.ReadLaterAsync(db, companyCode, branchCode,
                pile.Id, candidateKey, cancellationToken);
            observed.Add((pile, events));
        }
        var active = observed.SelectMany(x => x.Events.Select(e => (x.Pile, Event: e)))
            .OrderBy(x => x.Event.Key).ToArray();
        if (active.Length is 0 or > 100
            || active.Any(x => x.Event.EventId is <= 0 or > int.MaxValue || x.Event.AbsoluteCountQty is not null))
            return (null, "Backdated FIFO Subcontract replay supports up to 100 later independent Inventory issues; other later stock activity remains blocked.");
        if (active.Any(x => x.Pile.StdQty < 0m || IvQty.Round(x.Pile.StdQty) != x.Pile.StdQty
                || x.Pile.LotId is not null || !string.IsNullOrWhiteSpace(x.Pile.LotNo)))
            return (null, ordinaryError);
        var ids = active.Select(x => checked((int)x.Event.EventId)).ToArray();
        if (ids.Distinct().Count() != ids.Length) return (null, ordinaryError);
        var pileByHistory = active.ToDictionary(x => checked((int)x.Event.EventId), x => x.Pile);
        var issues = await db.IvTrxHistories.AsNoTracking().Where(h => ids.Contains(h.Id)).ToArrayAsync(cancellationToken);
        if (issues.Length != ids.Length || issues.Any(issue => !pileByHistory.TryGetValue(issue.Id, out var pile)
            || issue.TrxType != IvTrxTypes.MiscellaneousIssue
            || issue.FromBalLocId != pile.Id || issue.ToBalLocId is not null
            || issue.FrStdUom != pile.StdUom || issue.FromLotId != pile.LotId
            || !SameWacTransferSlicePart(issue.FrWarehouse, pile.WhCode)
            || !SameWacTransferSlicePart(issue.FrLocation, pile.LocCode)
            || !SameWacTransferSlicePart(issue.FrLotNo, pile.LotNo)
            || !SameWacTransferSlicePart(issue.IStatus, pile.IStatus)))
            return (null, ordinaryError);
        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, companyCode, branchCode,
                active[0].Event.Key.EffectiveAt, cancellationToken) is string closed)
            return (null, closed);
        var otherIssues = active.Select(x => (x.Pile.Id, x.Event)).ToArray();
        var checkedTail = await CheckSimpleFifoTransferTailAsync(db, companyCode, branchCode, itemCode,
            candidateKey, sourcePileId, destinationPileId, sourceLater, destinationLater, cancellationToken,
            additionalIndependentIssues: otherIssues);
        if (checkedTail is not null) return (null, checkedTail);
        if (issues.Any(issue => issue.StockPostingId is not > 0)) return (null, ordinaryError);
        var ownerIds = issues.Select(issue => issue.StockPostingId!.Value).Distinct().ToArray();
        var batchNumbers = issues.Select(issue => issue.BatchNo).Distinct().ToArray();
        var owners = await db.StockPostings.AsNoTracking().Where(p => ownerIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken);
        var batches = await db.IvTrxBatches.AsNoTracking().Where(b => b.CompanyCode == companyCode
                && b.BranchCode == branchCode && batchNumbers.Contains(b.BatchNo))
            .ToDictionaryAsync(b => b.BatchNo, cancellationToken);
        if (owners.Count != ownerIds.Length || batches.Count != batchNumbers.Length
            || issues.Any(issue => !owners.TryGetValue(issue.StockPostingId!.Value, out var owner)
                || owner.CompanyCode != companyCode || owner.BranchCode != branchCode
                || owner.LedgerEpochId != issue.LedgerEpochId || owner.DocumentRevision != issue.DocumentRevision
                || !batches.TryGetValue(issue.BatchNo, out var batch)
                || batch.DeletedAtUtc is not null || batch.ForceCloseDate is not null))
            return (null, ordinaryError);
        var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, companyCode, branchCode, issues, cancellationToken);
        var issueById = issues.ToDictionary(issue => issue.Id);
        var evidence = active.Select(x =>
        {
            var issue = issueById[checked((int)x.Event.EventId)];
            var owner = owners[issue.StockPostingId!.Value];
            var batch = batches[issue.BatchNo];
            return new
            {
                Issue = new { issue.Id, issue.BatchNo, issue.TrxLineNo, issue.DocumentRevision, issue.StockPostingId,
                    issue.LedgerEpochId, issue.TrxDtTime, issue.FrStdQty, issue.FrStdUom, issue.FromBalLocId,
                    issue.ToBalLocId, issue.ValuationStatus },
                Owner = new { owner.Id, owner.LedgerEpochId, owner.PostingSequence, owner.SourceModule,
                    owner.SourceDocumentType, owner.SourceDocumentId, owner.SourceDocumentNo, owner.DocumentRevision,
                    owner.PostingRole, owner.CommandType, owner.EffectiveAt, owner.SealedAtUtc },
                Batch = new { batch.Id, batch.BatchNo, batch.TrxType, batch.TrxDtTime, batch.BatchStatus,
                    batch.DeletedAtUtc, batch.ForceCloseDate },
                Facts = facts[issue.Id].OrderBy(f => f.PostingLineNo).ThenBy(f => f.SplitOrdinal).Select(f => new
                {
                    f.Id, f.StockPostingId, f.InventoryHistoryId, f.OriginalValuationFactId, f.LedgerEpochId,
                    f.PostingLineNo, f.SplitOrdinal, f.Direction, f.BaseQty, f.CostAmount, f.BaseCostAmount,
                    f.CostMethod, f.ValuationSource, f.EffectiveAt, f.FromBalLocId, f.ToBalLocId
                }).ToArray()
            };
        }).ToArray();
        var fingerprint = StockPostingFingerprint.Create(new
        {
            companyCode, branchCode, itemCode, candidateKey, sourcePileId, destinationPileId,
            SourceEvents = sourceLater, DestinationEvents = destinationLater,
            Issues = evidence,
            Piles = observed.Select(x => new { x.Pile.Id, x.Pile.StdQty, x.Pile.RowVersion,
                x.Pile.WhCode, x.Pile.LocCode, x.Pile.LotId, x.Pile.LotNo, x.Pile.IStatus,
                x.Pile.StdUom, x.Events }).ToArray()
        }, new { }).RequestFingerprint;
        var lastEffectiveAt = active.Select(x => x.Event.Key.EffectiveAt)
            .Concat(ownLater.Select(e => e.Key.EffectiveAt)).Max();
        return (new SubconFifoIndependentTailEvidence(fingerprint, lastEffectiveAt), null);
    }

    private async Task<IvInventoryPostingBatchResult> PostPreparedSubconFifoTransferAsync(
        StockPostingContext root, AppDbContext db, int batchNo,
        SubconWacTransferReplayPlan plan, CancellationToken cancellationToken)
    {
        var authority = plan.Authority;
        var newDestination = plan.NewDestinationAuthority;
        if ((authority is null) == (newDestination is null))
            throw InvalidSubconFifoTransfer("The Subcontract transfer has no unique FIFO draft.");
        var batchId = authority?.BatchId ?? newDestination!.BatchId;
        var revision = authority?.DocumentRevision ?? newDestination!.DocumentRevision;
        var effectiveAt = authority?.EffectiveAt ?? newDestination!.EffectiveAt;
        if (!ReferenceEquals(plan.Db, db) || !ReferenceEquals(plan.Transaction, db.Database.CurrentTransaction)
            || !ReferenceEquals(root.Db, db) || root.CompanyCode != plan.Source.CompanyCode
            || root.BranchCode != plan.Source.BranchCode || root.Epoch.Id != plan.Source.LedgerEpochId
            || root.Posting.SourceModule != "INVENTORY" || root.Posting.SourceDocumentType != IvTrxTypes.StockTransfer
            || root.Posting.SourceDocumentId != batchId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            || root.Posting.SourceDocumentNo != batchNo.ToString(System.Globalization.CultureInfo.InvariantCulture)
            || root.Posting.DocumentRevision != revision || root.Posting.PostingRole != "PRIMARY"
            || root.Posting.EffectiveAt != effectiveAt || newDestination?.LotControl == true
            || root.Posting.PostingSequence != plan.Source.Candidate.Key.OriginalPostingSequence)
            throw InvalidSubconFifoTransfer("The Subcontract transfer root differs from its prepared FIFO draft.");
        root.CostMethod = StockCostMethods.Fifo;
        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, root.CompanyCode, root.BranchCode,
                effectiveAt, cancellationToken) is string closed)
            return IvInventoryPostingBatchResult.Fail(batchNo, closed);
        var pileError = newDestination is null
            ? await LockQaTransferPilesAsync(db, root.CompanyCode, root.BranchCode, plan.Source,
                plan.Destination ?? throw InvalidSubconFifoTransfer("The FIFO destination is missing."), cancellationToken)
            : await LockQaSinglePileAsync(db, root.CompanyCode, root.BranchCode, plan.Source, cancellationToken);
        if (pileError is not null) return IvInventoryPostingBatchResult.Fail(batchNo, pileError);
        var details = await db.IvTrxBatchDetails.Where(d => d.BatchId == batchId).ToListAsync(cancellationToken);
        var qaError = await AssertQaPhysicalFromDetailsAsync(db, root.CompanyCode, root.BranchCode,
            IvTrxTypes.StockTransfer, batchNo, details, cancellationToken, isAuthorizedSubconCaller: true);
        if (qaError is not null) return IvInventoryPostingBatchResult.Fail(batchNo, qaError);

        int historyId;
        int? newDestinationId = null;
        if (newDestination is not null)
        {
            if (plan.FifoSnapshot is null || plan.FifoProjection is null)
                throw InvalidSubconFifoTransfer("The prepared FIFO layer evidence is missing.");
            await StockReplayPhysicalPlanner.ValidateWithinRootAsync(root, plan.Source, cancellationToken);
            var locked = await ReadNewDestTransferAuthorityAsync(db, root.CompanyCode, root.BranchCode, batchNo, cancellationToken);
            if (locked.Error is not null || locked.Authority != newDestination)
                throw InvalidSubconFifoTransfer("The FIFO Subcontract draft or destination changed.");
            var current = await ReadFifoNewDestTransferTailAsync(db, newDestination, plan.Source, cancellationToken,
                allowIndependentSubconIssue: true);
            if (current.Error is not null || current.Snapshot is null || current.Projection is null
                || current.IndependentTail != plan.FifoIndependentTail
                || !StockReplayFifoActiveLayerReader.SameSnapshot(plan.FifoSnapshot, current.Snapshot)
                || NewDestFifoTransferFingerprint(plan.Source, newDestination, current.Snapshot, current.Projection) != plan.Fingerprint)
                throw InvalidSubconFifoTransfer("The FIFO Subcontract transfer or its later history changed.");
            var first = plan.Source.Candidate.Key.EffectiveAt.Date;
            var last = plan.Source.LaterEvents.Select(e => e.Key.EffectiveAt.Date)
                .Append(current.IndependentTail?.EffectiveAt.Date ?? first).Append(first).Max();
            await StockReplayFifoIssueRepricingWriter.ValidateFifoPolicyAsync(root, first, last, cancellationToken);
            var written = await WriteNewDestTransferPhysicalAsync(root, plan.Source, newDestination, cancellationToken);
            if (written.Error is not null) return IvInventoryPostingBatchResult.Fail(batchNo, written.Error);
            historyId = written.HistoryId;
            newDestinationId = written.DestinationBalLocId;
            await AppendNewDestFifoTransferValueAsync(root, plan.Source, newDestination, current.Snapshot,
                current.Projection, historyId, written.DestinationBalLocId, written.DestinationLotId, cancellationToken);
        }
        else
        {
            var insertion = plan.FifoInsertion ?? throw InvalidSubconFifoTransfer("The prepared FIFO transfer is missing.");
            if (insertion.PlanHash != plan.Fingerprint || plan.Destination is null)
                throw InvalidSubconFifoTransfer("The prepared FIFO transfer changed.");
            var tail = await CheckSubconFifoTransferTailAsync(db, root.CompanyCode, root.BranchCode, insertion.ItemCode,
                plan.Source.Candidate.Key, plan.Source.BalLocId, plan.Destination.BalLocId,
                plan.Source.LaterEvents, plan.Destination.LaterEvents, cancellationToken);
            if (tail.Error is not null || tail.IndependentTail != plan.FifoIndependentTail)
                throw InvalidSubconFifoTransfer(tail.Error ?? "The independent FIFO issue changed before posting.");
            if (tail.IndependentTail is { } independent)
                await StockReplayFifoIssueRepricingWriter.ValidateFifoPolicyAsync(root,
                    plan.Source.Candidate.Key.EffectiveAt.Date, independent.EffectiveAt.Date, cancellationToken);
            var written = await StockReplayFifoTransferRootWriter.InsertAsync(root, insertion, batchNo, cancellationToken);
            historyId = written.RootHistoryId;
        }
        var batch = await db.IvTrxBatches.SingleAsync(b => b.Id == batchId, cancellationToken);
        return new IvInventoryPostingBatchResult
        {
            Succeeded = true, BatchNo = batchNo, OperationId = batch.PostingOperationId,
            ReplayActiveHistoryIds = [historyId],
            SubconReplayVerification = new(plan, historyId, 0m, newDestinationId)
        };
    }

    private async Task<IvInventoryPostingBatchResult> RollBackSubconFifoTransferWithinRootAsync(
        StockPostingContext root, int batchNo, int expectedBatchId, IvTrxHistory history,
        CancellationToken cancellationToken)
    {
        root.EnsureUnsealed();
        var db = root.Db;
        var batch = await _posting.LockBatchForUpdateAsync(db, root.CompanyCode, root.BranchCode, batchNo, cancellationToken);
        if (batch is null || batch.Id != expectedBatchId || batch.BatchStatus != IvBatchStatuses.Posted
            || batch.TrxType != IvTrxTypes.StockTransfer || batch.DeletedAtUtc is not null || batch.ForceCloseDate is not null
            || history.ICode is null || history.FromBalLocId is not > 0 || history.ToBalLocId is not > 0
            || history.FrStdQty is not > 0m || history.StockPostingId is not > 0)
            throw InvalidSubconFifoTransfer("The posted FIFO Subcontract transfer changed.");
        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, root.CompanyCode, root.BranchCode,
                history.TrxDtTime, cancellationToken) is string closed)
            return IvInventoryPostingBatchResult.Fail(batchNo, closed);
        var owner = await db.StockPostings.AsNoTracking().SingleOrDefaultAsync(p => p.Id == history.StockPostingId, cancellationToken);
        if (owner is null || owner.SealedAtUtc is null || root.Posting.ReversesPostingId != owner.Id
            || owner.CompanyCode != root.CompanyCode || owner.BranchCode != root.BranchCode)
            throw InvalidSubconFifoTransfer("The FIFO rollback has no exact sealed original.");
        var key = new StockReplayEventKey(history.TrxDtTime, StockReplayEventKey.OrdinaryClass,
            owner.PostingSequence, $"H{history.Id:D10}", 0);
        var source = await StockReplayPhysicalPlanner.BuildRemovalWithinRootAsync(root,
            history.FromBalLocId.Value, new StockReplayPhysicalEvent(history.Id, key, -history.FrStdQty.Value), cancellationToken);
        var destination = await StockReplayPhysicalPlanner.BuildRemovalWithinRootAsync(root,
            history.ToBalLocId.Value, new StockReplayPhysicalEvent(history.Id, key, history.FrStdQty.Value), cancellationToken);
        var removal = await StockReplayFifoTransferRemovalPlanner.BuildAsync(db, root.CompanyCode, root.BranchCode,
            history.ICode, source, destination, cancellationToken);
        var tail = await CheckSubconFifoTransferTailAsync(db, root.CompanyCode, root.BranchCode, history.ICode, key,
            source.BalLocId, destination.BalLocId, source.LaterEvents, destination.LaterEvents, cancellationToken);
        if (tail.Error is not null) return IvInventoryPostingBatchResult.Fail(batchNo, tail.Error);
        var qaError = await AssertQaTransferRemovalAsync(db, root.CompanyCode, root.BranchCode,
            batchNo, source, destination, cancellationToken);
        if (qaError is not null) return IvInventoryPostingBatchResult.Fail(batchNo, qaError);
        var currentTail = await CheckSubconFifoTransferTailAsync(db, root.CompanyCode, root.BranchCode, history.ICode, key,
            source.BalLocId, destination.BalLocId, source.LaterEvents, destination.LaterEvents, cancellationToken);
        if (currentTail.Error is not null || currentTail.IndependentTail != tail.IndependentTail)
            throw InvalidSubconFifoTransfer(currentTail.Error ?? "The independent FIFO issue changed before rollback.");
        if (currentTail.IndependentTail is { } independent)
            await StockReplayFifoIssueRepricingWriter.ValidateFifoPolicyAsync(root,
                key.EffectiveAt.Date, independent.EffectiveAt.Date, cancellationToken);
        var written = await StockReplayFifoTransferRemovalRootWriter.RemoveAsync(root, removal, batchNo, cancellationToken);
        return new IvInventoryPostingBatchResult
        {
            Succeeded = true, BatchNo = batchNo, OperationId = batch.RollbackOperationId,
            ReplayActiveHistoryIds = written.RequiredActiveHistoryIds, SubconFifoRemovalVerification = removal
        };
    }

    private static StockLedgerException InvalidSubconFifoTransfer(string message) =>
        new(new StockLedgerError(StockLedgerErrorCodes.LedgerMismatch, message));
}
