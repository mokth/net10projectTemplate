using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Inventory;

public sealed partial class IvInventoryPostingService
{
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
            var first = plan.Source.Candidate.Key.EffectiveAt.Date;
            var last = plan.Source.LaterEvents.Select(e => e.Key.EffectiveAt.Date).Append(first).Max();
            await StockReplayFifoIssueRepricingWriter.ValidateFifoPolicyAsync(root, first, last, cancellationToken);
            var current = await ReadFifoNewDestTransferTailAsync(db, newDestination, plan.Source, cancellationToken);
            if (current.Error is not null || current.Snapshot is null || current.Projection is null
                || !StockReplayFifoActiveLayerReader.SameSnapshot(plan.FifoSnapshot, current.Snapshot)
                || NewDestFifoTransferFingerprint(plan.Source, newDestination, current.Snapshot, current.Projection) != plan.Fingerprint)
                throw InvalidSubconFifoTransfer("The FIFO Subcontract transfer or its later history changed.");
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
            var error = await CheckSimpleFifoTransferTailAsync(db, root.CompanyCode, root.BranchCode, insertion.ItemCode,
                plan.Source.Candidate.Key, plan.Source.BalLocId, plan.Destination.BalLocId,
                plan.Source.LaterEvents, plan.Destination.LaterEvents, cancellationToken);
            if (error is not null) throw InvalidSubconFifoTransfer(error);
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
        var error = await CheckSimpleFifoTransferTailAsync(db, root.CompanyCode, root.BranchCode, history.ICode, key,
            source.BalLocId, destination.BalLocId, source.LaterEvents, destination.LaterEvents, cancellationToken);
        if (error is not null) return IvInventoryPostingBatchResult.Fail(batchNo, error);
        var qaError = await AssertQaTransferRemovalAsync(db, root.CompanyCode, root.BranchCode,
            batchNo, source, destination, cancellationToken);
        if (qaError is not null) return IvInventoryPostingBatchResult.Fail(batchNo, qaError);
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
