using System.Collections.Immutable;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Inventory;

/// <summary>
/// Transaction-bound replay plan for a single-line stock-returning Purchase CN/DN
/// (owned Vendor Return batch) across WAC, FIFO, or Standard Cost.
/// </summary>
public sealed class StockReturnCdnReplayPlan
{
    internal StockReturnCdnReplayPlan() { }
    internal AppDbContext Db { get; init; } = null!;
    internal object Transaction { get; init; } = null!;
    internal bool Reversal { get; init; }
    internal string TrxType { get; init; } = IvTrxTypes.VendorReturn;
    internal string CostMethod { get; init; } = StockCostMethods.MovingAverage;
    internal int BatchId { get; init; }
    internal int BatchNo { get; init; }
    internal DateTime EffectiveAt { get; init; }
    internal long? OriginalPostingId { get; init; }
    internal int? OriginalHistoryId { get; init; }
    internal StockReplayWacInsertionPlan? WacInsert { get; init; }
    internal StockReplayWacRemovalPlan? WacRemoval { get; init; }
    internal StockReplayFifoInsertionPlan? FifoInsert { get; init; }
    internal StockReplayFifoRemovalPlan? FifoRemoval { get; init; }
    internal object? StandardDraft { get; init; }
    internal object? StandardPlan { get; init; }
    internal StockReplayPhysicalPlan? StandardPhysical { get; init; }
    internal StockReplayPhysicalRemovalPlan? StandardRemovalPhysical { get; init; }
    internal StockReplayStandardFinancialTail? StandardRemovalTail { get; init; }
    internal EffectiveStandardCost? StandardRemovalRevision { get; init; }
    internal StockReplayStandardRemovalResult? StandardRemovalProjection { get; init; }
    internal long? StandardRemovalActiveFactId { get; init; }
    internal string Fingerprint { get; init; } = null!;
}

internal sealed record StockReturnCdnFifoVerification(
    StockReplayFifoInsertionPlan? Insert,
    StockReplayFifoRemovalPlan? Removal,
    StockReplayFifoWritePermit Permit,
    long? CandidateHistoryId);

public sealed partial class IvInventoryPostingService
{
    public bool IsOpenPeriodBackdatedReplayEnabled => _openPeriodBackdatedReplayEnabled;

    /// <summary>
    /// When a date-only Sales shipment (<c>TrxDtTime.TimeOfDay == 00:00:00</c>) is posted on the
    /// same business day as an earlier wall-clock stock receipt (e.g. Production FG Receipt or
    /// Production Stock Return) and there are no active events on later calendar days, align the
    /// shipment's same-day effective timestamp to the latest same-day active stock event (strictly
    /// before count end-of-day) so it orders chronologically after the same-day receipt instead of
    /// triggering a false backdated negative-stock replay.
    /// </summary>
    public async Task AlignSameDayDateOnlyShipmentEffectiveTimeInTransactionAsync(
        AppDbContext db, string companyCode, string branchCode,
        IvTrxBatch batch,
        IReadOnlyCollection<int> balLocIds,
        IReadOnlyCollection<string> itemCodes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(batch);
        if (_coordinator is null || batch.TrxDtTime.TimeOfDay != TimeSpan.Zero)
            return;
        if (balLocIds.Count == 0 && itemCodes.Count == 0)
            return;

        await new BranchStockTransactionLock().AcquireAsync(db, companyCode, branchCode, cancellationToken);

        var day = batch.TrxDtTime.Date;
        var nextDay = day.AddDays(1);
        var countCutoff = StockReplayEventKey.CountEndOfDay(day);

        if (itemCodes.Count > 0)
        {
            var hasLaterDay = await db.StockValuationFacts.AsNoTracking().AnyAsync(f =>
                f.CompanyCode == companyCode && f.BranchCode == branchCode
                && itemCodes.Contains(f.ItemCode)
                && f.EffectiveAt >= nextDay
                && f.StockPosting!.SealedAtUtc != null
                && f.ReversesValuationFactId == null
                && !db.StockValuationFacts.Any(r => r.ReversesValuationFactId == f.Id),
                cancellationToken);
            if (hasLaterDay)
                return;

            // Never advance a shipment past an existing reversed-sale cost correction
            // that requires explicit replay handling.
            if (await InventoryValuationService.HasBlockingReversedSaleCorrectionsAsync(
                    db, companyCode, branchCode, itemCodes, day, long.MaxValue, cancellationToken))
                return;
        }

        DateTime? maxSameDay = null;
        if (balLocIds.Count > 0)
        {
            var pileMax = await db.IvTrxHistories.AsNoTracking()
                .Where(h => h.CompanyCode == companyCode && h.BranchCode == branchCode
                    && h.LedgerVersion == 2 && h.EntryRole == "ORIGINAL"
                    && h.StockPostingId != null
                    && h.TrxDtTime > day && h.TrxDtTime < countCutoff
                    && ((h.ToBalLocId.HasValue && balLocIds.Contains(h.ToBalLocId.Value))
                        || (h.FromBalLocId.HasValue && balLocIds.Contains(h.FromBalLocId.Value)))
                    && !db.IvTrxHistories.Any(r => r.ReversesHistoryId == h.Id)
                    && db.StockPostings.Any(p => p.Id == h.StockPostingId
                        && p.SealedAtUtc != null && p.EffectiveAt < countCutoff))
                .Select(h => (DateTime?)h.TrxDtTime)
                .MaxAsync(cancellationToken);
            if (pileMax is DateTime pMax && (maxSameDay is null || pMax > maxSameDay.Value))
                maxSameDay = pMax;
        }

        if (itemCodes.Count > 0)
        {
            var itemMax = await db.StockValuationFacts.AsNoTracking()
                .Where(f => f.CompanyCode == companyCode && f.BranchCode == branchCode
                    && itemCodes.Contains(f.ItemCode)
                    && f.EffectiveAt > day && f.EffectiveAt < countCutoff
                    && f.InventoryHistoryId != null
                    && f.OriginalValuationFactId == null
                    && f.StockPosting!.SealedAtUtc != null
                    && f.StockPosting.PostingRole == "PRIMARY"
                    && f.ReversesValuationFactId == null
                    && !db.StockValuationFacts.Any(r => r.ReversesValuationFactId == f.Id))
                .Select(f => (DateTime?)f.EffectiveAt)
                .MaxAsync(cancellationToken);
            if (itemMax is DateTime iMax && (maxSameDay is null || iMax > maxSameDay.Value))
                maxSameDay = iMax;
        }

        if (maxSameDay is DateTime target && target > day && target < countCutoff)
        {
            // Keep SQL Server datetime (3.33ms) safe precision by snapping to whole seconds if sub-second
            // ticks are not already exact, while never moving earlier than target.
            var aligned = target.Ticks % TimeSpan.TicksPerSecond == 0
                ? target
                : new DateTime(target.Year, target.Month, target.Day, target.Hour, target.Minute, target.Second, DateTimeKind.Unspecified).AddSeconds(1);
            if (aligned >= countCutoff)
                aligned = new DateTime(day.Year, day.Month, day.Day, 23, 59, 59, DateTimeKind.Unspecified);
            batch.TrxDtTime = aligned;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<(StockReturnCdnReplayPlan? Plan, DateTime? OriginalEffectiveAt, string? Error)>
        PrepareStockReturnCdnReplayInTransactionAsync(
            AppDbContext db, string companyCode, string branchCode, int batchNo,
            bool reversal, CancellationToken cancellationToken = default,
            string expectedTrxType = IvTrxTypes.VendorReturn)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (_coordinator is null)
            return (null, null, null);
        if (expectedTrxType is not (IvTrxTypes.VendorReturn or IvTrxTypes.SalesOut or IvTrxTypes.IssueToProduction))
            return (null, null, $"Unsupported outbound replay transaction type {expectedTrxType}.");
        var transaction = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("An existing transaction is required.");
        await new BranchStockTransactionLock().AcquireAsync(db, companyCode, branchCode, cancellationToken);

        var route = reversal
            ? await StockReplayInventoryRouteSelector.ReadRollbackAsync(
                db, companyCode, branchCode, batchNo, expectedTrxType, cancellationToken)
            : await StockReplayInventoryRouteSelector.ReadAsync(
                db, companyCode, branchCode, batchNo, expectedTrxType, cancellationToken);
        if (!route.RequiresReplay)
            return (null, null, null);
        if (!_openPeriodBackdatedReplayEnabled || _coordinator is null)
            return (null, null, reversal
                ? UnsupportedHistoricalInventoryRollback(batchNo, expectedTrxType).ErrorMessage
                : UnsupportedHistoricalInventoryPost(batchNo, expectedTrxType).ErrorMessage);

        return reversal
            ? await PrepareStockReturnCdnRollbackAsync(db, transaction, companyCode, branchCode, batchNo, expectedTrxType, cancellationToken)
            : await PrepareStockReturnCdnPostAsync(db, transaction, companyCode, branchCode, batchNo, expectedTrxType, cancellationToken);
    }

    private async Task<(StockReturnCdnReplayPlan? Plan, DateTime? OriginalEffectiveAt, string? Error)>
        PrepareStockReturnCdnPostAsync(
            AppDbContext db, object transaction, string companyCode, string branchCode,
            int batchNo, string expectedTrxType, CancellationToken cancellationToken)
    {
        var label = expectedTrxType switch
        {
            IvTrxTypes.SalesOut => "sales shipment",
            IvTrxTypes.IssueToProduction => "production material issue",
            _ => "stock-returning purchase CN/DN"
        };
        var unsupported = $"Backdated {label} currently supports one line across WAC, FIFO, or Standard Cost.";
        var batch = await db.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo && b.TrxType == expectedTrxType
            && b.BatchStatus == IvBatchStatuses.New
            && b.DeletedAtUtc == null && b.ForceCloseDate == null, cancellationToken);
        if (batch is null) return (null, null, unsupported);
        if (FuturePostDateError(batch) is string future) return (null, null, future);
        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, companyCode, branchCode, batch.TrxDtTime, cancellationToken) is string closed)
            return (null, null, closed);
        var details = await db.IvTrxBatchDetails.AsNoTracking()
            .Where(d => d.BatchId == batch.Id).ToArrayAsync(cancellationToken);
        if (details.Length != 1 || details[0].FromBalLocId is not int balLocId || balLocId <= 0
            || details[0].FrStdQty is not decimal qty || qty <= 0m
            || string.IsNullOrWhiteSpace(details[0].ICode)
            || IvQty.Round(qty) != qty)
            return (null, null, unsupported);
        var detail = details[0];
        if (expectedTrxType == IvTrxTypes.SalesOut
            && (detail.SoLineNo is not > 0
                || (string.IsNullOrWhiteSpace(detail.DoNo) && string.IsNullOrWhiteSpace(detail.InvNo))))
            return (null, null, unsupported);
        var itemCode = detail.ICode!;
        var method = await db.StockCostStates.AsNoTracking().Where(s =>
            s.CompanyCode == companyCode && s.BranchCode == branchCode && s.ItemCode == itemCode)
            .Select(s => s.CostMethod).SingleOrDefaultAsync(cancellationToken);
        if (method is not (StockCostMethods.MovingAverage or StockCostMethods.Fifo or StockCostMethods.Standard))
            return (null, null, unsupported);
        try
        {
            var physical = await StockReplayInventoryCandidatePlanner.BuildSingleAsync(
                db, companyCode, branchCode, balLocId,
                batch.TrxDtTime, -qty, cancellationToken);
            if (physical.LaterEvents.Any(e => e.Key.ClassPriority == StockReplayEventKey.CountClass || e.AbsoluteCountQty is not null))
                return (null, null, $"Backdated {label} cannot yet cross a later stock count.");

            if (method == StockCostMethods.MovingAverage)
            {
                if (await HasUnresolvedReversedSaleValueAsync(db, companyCode, branchCode, [itemCode], batch.TrxDtTime, cancellationToken))
                    return (null, null, $"This {label} has an existing reversed-sale cost correction that needs reconciliation.");
                var candidate = new StockReplayWacEvent(physical.Candidate.EventId, physical.Candidate.Key, 0m, 0m, physical.Candidate.SignedDelta);
                var financial = await StockReplayWacInsertionPlanner.BuildAsync(
                    db, companyCode, branchCode, itemCode, physical, candidate, cancellationToken);
                if (await CheckSimpleWacTailAsync(db, financial.Tail.LaterEvents, batch.TrxDtTime, cancellationToken) is string tailErr)
                    return (null, null, tailErr);
                return (new StockReturnCdnReplayPlan
                {
                    Db = db, Transaction = transaction, Reversal = false, TrxType = expectedTrxType,
                    CostMethod = StockCostMethods.MovingAverage,
                    BatchId = batch.Id, BatchNo = batchNo, EffectiveAt = batch.TrxDtTime,
                    WacInsert = financial, Fingerprint = financial.PlanHash
                }, batch.TrxDtTime, null);
            }

            if (method == StockCostMethods.Fifo)
            {
                if (await db.IvStockMasters.AsNoTracking().AnyAsync(m =>
                        m.CompanyCode == companyCode && m.ICode == itemCode && m.LotControl, cancellationToken))
                    return (null, null, $"Backdated FIFO {label} currently supports non-lot items.");
                var financial = await StockReplayFifoInsertionPlanner.BuildAsync(
                    db, companyCode, branchCode, itemCode, physical, cancellationToken: cancellationToken);
                if (await CheckSimpleFifoInventoryTailAsync(db, financial, physical.Candidate.Key, cancellationToken) is string tailErr)
                    return (null, null, tailErr);
                return (new StockReturnCdnReplayPlan
                {
                    Db = db, Transaction = transaction, Reversal = false, TrxType = expectedTrxType,
                    CostMethod = StockCostMethods.Fifo,
                    BatchId = batch.Id, BatchNo = batchNo, EffectiveAt = batch.TrxDtTime,
                    FifoInsert = financial, Fingerprint = financial.PlanHash
                }, batch.TrxDtTime, null);
            }

            var authority = await ReadStandardMiDraftAsync(
                db, companyCode, branchCode, batchNo, expectedTrxType, cancellationToken);
            var prepared = await ReadStandardMiInsertionAsync(db, authority, physical, cancellationToken);
            if (prepared.Error is string stdErr || prepared.Plan is null || prepared.Plan.CountProof is not null)
                return (null, null, prepared.Error ?? $"Backdated Standard {label} has an unsupported later tail.");
            return (new StockReturnCdnReplayPlan
            {
                Db = db, Transaction = transaction, Reversal = false, TrxType = expectedTrxType,
                CostMethod = StockCostMethods.Standard,
                BatchId = batch.Id, BatchNo = batchNo, EffectiveAt = batch.TrxDtTime,
                StandardDraft = authority, StandardPlan = prepared.Plan,
                StandardPhysical = physical,
                Fingerprint = prepared.Plan.Fingerprint
            }, batch.TrxDtTime, null);
        }
        catch (StockLedgerException ex) { return (null, null, ex.Error.Message); }
        catch (ArgumentException) { return (null, null, unsupported); }
    }

    private async Task<(StockReturnCdnReplayPlan? Plan, DateTime? OriginalEffectiveAt, string? Error)>
        PrepareStockReturnCdnRollbackAsync(
            AppDbContext db, object transaction, string companyCode, string branchCode,
            int batchNo, string expectedTrxType, CancellationToken cancellationToken)
    {
        var label = expectedTrxType switch
        {
            IvTrxTypes.SalesOut => "sales shipment",
            IvTrxTypes.IssueToProduction => "production material issue",
            _ => "stock-returning purchase CN/DN"
        };
        var unsupported = $"Backdated {label} rollback currently supports one posted line across WAC, FIFO, or Standard Cost.";
        var batch = await db.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo && b.TrxType == expectedTrxType
            && b.BatchStatus == IvBatchStatuses.Posted
            && b.DeletedAtUtc == null && b.ForceCloseDate == null, cancellationToken);
        if (batch is null) return (null, null, unsupported);
        var histories = await _posting.LoadHistoryForBatchAsync(db, companyCode, branchCode, batchNo, cancellationToken);
        if (histories.Count != 1 || histories[0].EntryRole != "ORIGINAL" || histories[0].LedgerVersion != 2
            || histories[0].StockPostingId is not long originalPostingId || originalPostingId <= 0
            || histories[0].FromBalLocId is not int originalBalLocId || originalBalLocId <= 0
            || histories[0].FrStdQty is not decimal originalQty || originalQty <= 0m
            || string.IsNullOrWhiteSpace(histories[0].ICode))
            return (null, null, unsupported);
        var original = histories[0];
        var owner = await db.StockPostings.AsNoTracking().SingleOrDefaultAsync(p => p.Id == originalPostingId, cancellationToken);
        if (owner is null || owner.SealedAtUtc is null || owner.CompanyCode != companyCode || owner.BranchCode != branchCode)
            return (null, null, unsupported);
        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, companyCode, branchCode, owner.EffectiveAt, cancellationToken) is string closed)
            return (null, null, closed);
        var method = await db.StockCostStates.AsNoTracking().Where(s =>
            s.CompanyCode == companyCode && s.BranchCode == branchCode && s.ItemCode == original.ICode)
            .Select(s => s.CostMethod).SingleOrDefaultAsync(cancellationToken);
        if (method is not (StockCostMethods.MovingAverage or StockCostMethods.Fifo or StockCostMethods.Standard))
            return (null, null, unsupported);

        try
        {
            var key = new StockReplayEventKey(owner.EffectiveAt, StockReplayEventKey.OrdinaryClass,
                owner.PostingSequence, $"H{original.Id:D10}", 0);
            var removed = new StockReplayPhysicalEvent(original.Id, key, -originalQty);
            var physical = await StockReplayPhysicalPlanner.BuildRemovalAsync(
                db, companyCode, branchCode, originalBalLocId, removed, cancellationToken);
            if (physical.LaterEvents.Any(e => e.Key.ClassPriority == StockReplayEventKey.CountClass || e.AbsoluteCountQty is not null))
                return (null, null, $"Backdated {label} rollback cannot yet cross a later stock count.");

            if (method == StockCostMethods.MovingAverage)
            {
                var active = (await StockReplayValuationGenerationResolver.ResolveAsync(
                    db, companyCode, branchCode, [original], cancellationToken))[original.Id];
                if (active.Count != 1 || active[0].CostMethod != StockCostMethods.MovingAverage
                    || active[0].StockPostingId != owner.Id || active[0].OriginalValuationFactId is not null)
                    return (null, null, unsupported);
                var financial = await StockReplayWacRemovalPlanner.BuildAsync(
                    db, companyCode, branchCode, original.ICode, physical, cancellationToken);
                if (financial.Tail.LaterEvents.Count > 0
                    && await CheckSimpleWacTailAsync(db, financial.Tail.LaterEvents, owner.EffectiveAt, cancellationToken) is string tailErr)
                    return (null, null, tailErr);
                return (new StockReturnCdnReplayPlan
                {
                    Db = db, Transaction = transaction, Reversal = true, TrxType = expectedTrxType,
                    CostMethod = StockCostMethods.MovingAverage,
                    BatchId = batch.Id, BatchNo = batchNo, EffectiveAt = owner.EffectiveAt,
                    OriginalPostingId = owner.Id, OriginalHistoryId = original.Id,
                    WacRemoval = financial, Fingerprint = financial.PlanHash
                }, owner.EffectiveAt, null);
            }

            if (method == StockCostMethods.Fifo)
            {
                if (await db.IvStockMasters.AsNoTracking().AnyAsync(m =>
                        m.CompanyCode == companyCode && m.ICode == original.ICode && m.LotControl, cancellationToken))
                    return (null, null, $"Backdated FIFO {label} rollback currently supports non-lot items.");
                var activeFifo = (await StockReplayValuationGenerationResolver.ResolveAsync(
                    db, companyCode, branchCode, [original], cancellationToken))[original.Id];
                if (activeFifo.Count == 0
                    || activeFifo.Any(f => f.CostMethod != StockCostMethods.Fifo
                        || f.StockPostingId != owner.Id || f.OriginalValuationFactId is not null))
                    return (null, null, unsupported);
                var financial = await StockReplayFifoRemovalPlanner.BuildAsync(
                    db, companyCode, branchCode, original.ICode, physical, cancellationToken);
                if (await CheckSimpleFifoInventoryTailAsync(db, original.ICode,
                        financial.Snapshot, financial.Projection, key, cancellationToken) is string tailErr)
                    return (null, null, tailErr);
                return (new StockReturnCdnReplayPlan
                {
                    Db = db, Transaction = transaction, Reversal = true, TrxType = expectedTrxType,
                    CostMethod = StockCostMethods.Fifo,
                    BatchId = batch.Id, BatchNo = batchNo, EffectiveAt = owner.EffectiveAt,
                    OriginalPostingId = owner.Id, OriginalHistoryId = original.Id,
                    FifoRemoval = financial, Fingerprint = financial.PlanHash
                }, owner.EffectiveAt, null);
            }

            var tail = await StockReplayStandardFinancialTailReader.ReadLaterAsync(
                db, companyCode, branchCode, original.ICode, key, cancellationToken);
            var revision = await new ItemStandardCostResolver().ResolveAsync(
                db, companyCode, branchCode, original.ICode, original.TrxDtTime, cancellationToken);
            var activeFacts = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, companyCode, branchCode, [original], cancellationToken))[original.Id];
            if (activeFacts.Count != 1 || activeFacts[0].StockPostingId != owner.Id
                || activeFacts[0].OriginalValuationFactId is not null
                || activeFacts[0].ValuationSource != StockValuationSources.Standard
                || activeFacts[0].MovementCode != StockReplayFifoInventoryIssueKinds.MovementCode(expectedTrxType)
                || activeFacts[0].Direction != -1
                || activeFacts[0].BaseQty != originalQty)
                return (null, null, unsupported);
            var stdOriginal = StockReplayStandardHistoryEventFactory.Create(original, original.Id, key, activeFacts, revision);
            var amount = StockLedgerPrecision.Money(originalQty * revision.TotalStandardCost);
            var projection = StockReplayStandardTailProjector.SimulateSinglePileRemoval(tail, physical, stdOriginal);
            if (activeFacts[0].CostAmount != amount || activeFacts[0].BaseCostAmount != amount
                || physical.Projection.FinalQuantity != physical.CurrentQuantity + originalQty
                || projection.FinalQuantity != tail.CurrentQuantity + originalQty
                || projection.FinalValue != tail.CurrentValue + amount
                || tail.LaterEvents.Count != projection.LaterSteps.Count
                || tail.LaterEvents.Zip(projection.LaterSteps).Any(p =>
                    p.First.OldSignedQuantity != p.Second.SignedQuantity || p.First.OldSignedValue != p.Second.SignedValue)
                || StockReplayFifoTransferTailGuard.ChangesPhysicalTail(physical)
                || tail.LaterEvents.Count == 0 && physical.LaterEvents.Count != 0)
                return (null, null, $"The Standard {label} rollback changes a later movement.");
            if (tail.LaterEvents.Count > 0
                && await CheckStandardTransferDescendantsAsync(db, companyCode, branchCode, original.ICode,
                    key, tail.LaterEvents, cancellationToken) is string stdTailErr)
                return (null, null, stdTailErr);
            return (new StockReturnCdnReplayPlan
            {
                Db = db, Transaction = transaction, Reversal = true, TrxType = expectedTrxType,
                CostMethod = StockCostMethods.Standard,
                BatchId = batch.Id, BatchNo = batchNo, EffectiveAt = owner.EffectiveAt,
                OriginalPostingId = owner.Id, OriginalHistoryId = original.Id,
                StandardRemovalPhysical = physical, StandardRemovalTail = tail,
                StandardRemovalRevision = revision, StandardRemovalProjection = projection,
                StandardRemovalActiveFactId = activeFacts[0].Id,
                Fingerprint = physical.PlanHash
            }, owner.EffectiveAt, null);
        }
        catch (StockLedgerException ex) { return (null, null, ex.Error.Message); }
        catch (ArgumentException) { return (null, null, unsupported); }
    }

    public async Task<IvInventoryPostingBatchResult> PostStockReturnCdnReplayInTransactionAsync(
        StockPostingContext? root, AppDbContext db, string companyCode, string branchCode,
        string userId, int batchNo, StockReturnCdnReplayPlan plan, CancellationToken cancellationToken = default,
        Func<int, CancellationToken, Task<StockReplayProductionIssueLineage>>? createProductionLineage = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(plan);
        if (root is null || plan.Reversal || !ReferenceEquals(plan.Db, db)
            || !ReferenceEquals(plan.Transaction, db.Database.CurrentTransaction)
            || !ReferenceEquals(root.Db, db) || root.CompanyCode != companyCode
            || root.BranchCode != branchCode || plan.BatchNo != batchNo
            || root.Posting.SourceModule != "INVENTORY"
            || root.Posting.SourceDocumentType != plan.TrxType
            || root.Posting.PostingRole != "PRIMARY"
            || root.Posting.EffectiveAt != plan.EffectiveAt)
            return IvInventoryPostingBatchResult.Fail(batchNo, "The outbound stock root differs from its replay plan.");
        if (plan.TrxType == IvTrxTypes.IssueToProduction && createProductionLineage is null)
            return IvInventoryPostingBatchResult.Fail(batchNo, "Production Material Issue replay requires production lineage creation.");
        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, companyCode, branchCode, plan.EffectiveAt, cancellationToken) is string closed)
            return IvInventoryPostingBatchResult.Fail(batchNo, closed);

        var details = await db.IvTrxBatchDetails.Where(d => d.BatchId == plan.BatchId).ToListAsync(cancellationToken);
        var qaError = await AssertQaPhysicalFromDetailsAsync(
            db, companyCode, branchCode, plan.TrxType, batchNo, details, cancellationToken);
        if (qaError is not null)
            return IvInventoryPostingBatchResult.Fail(batchNo, qaError);

        async Task<IvInventoryPostingBatchResult> CompletePoQuantityAsync(IvInventoryPostingBatchResult result) =>
            await ApplyEmbeddedVendorReturnPoQtyAsync(
                db, companyCode, branchCode, userId, batchNo, plan.TrxType, sign: +1, cancellationToken) ?? result;

        root.CostMethod = plan.CostMethod;
        if (plan.CostMethod == StockCostMethods.MovingAverage)
        {
            var wac = plan.WacInsert ?? throw new StockLedgerException(new(StockLedgerErrorCodes.LedgerMismatch, "Missing WAC replay plan."));
            var required = await StockReplayWacMiRootWriter.InsertAsync(
                root, wac, batchNo, cancellationToken, createProductionLineage: createProductionLineage);
            var op = await db.IvTrxBatches.AsNoTracking().Where(b => b.Id == plan.BatchId)
                .Select(b => b.PostingOperationId).SingleAsync(cancellationToken);
            return await CompletePoQuantityAsync(new IvInventoryPostingBatchResult
            {
                Succeeded = true, BatchNo = batchNo, OperationId = op,
                ReplayActiveHistoryIds = required
            });
        }
        if (plan.CostMethod == StockCostMethods.Fifo)
        {
            var fifo = plan.FifoInsert ?? throw new StockLedgerException(new(StockLedgerErrorCodes.LedgerMismatch, "Missing FIFO replay plan."));
            await StockReplayFifoIssueRepricingWriter.ValidateFifoPolicyAsync(
                root, plan.EffectiveAt.Date,
                new DateTime(plan.EffectiveAt.Year, plan.EffectiveAt.Month,
                    DateTime.DaysInMonth(plan.EffectiveAt.Year, plan.EffectiveAt.Month)), cancellationToken);
            var permit = await StockReplayFifoInsertionPlanner.PrepareWithinRootAsync(root, fifo, cancellationToken);
            var written = await StockReplayFifoMiRootWriter.InsertAsync(
                root, fifo, permit, batchNo, cancellationToken, createProductionLineage);
            var op = await db.IvTrxBatches.AsNoTracking().Where(b => b.Id == plan.BatchId)
                .Select(b => b.PostingOperationId).SingleAsync(cancellationToken);
            return await CompletePoQuantityAsync(new IvInventoryPostingBatchResult
            {
                Succeeded = true, BatchNo = batchNo, OperationId = op,
                ReplayActiveHistoryIds = written.RequiredActiveHistoryIds,
                StockReturnCdnFifoVerification = new(fifo, null, permit, written.RootHistoryId)
            });
        }

        var authority = (StandardMiDraft)plan.StandardDraft!;
        var stdPlan = (StandardMiInsertion)plan.StandardPlan!;
        var stdPhysical = plan.StandardPhysical!;
        await StockReplayPhysicalPlanner.ValidateWithinRootAsync(root, stdPhysical, cancellationToken);
        var historyId = await AppendStandardMiPhysicalAsync(root, stdPhysical, authority, cancellationToken);
        StockReplayProductionIssueLineage? stdLineage = null;
        if (plan.TrxType == IvTrxTypes.IssueToProduction)
        {
            stdLineage = await createProductionLineage!(historyId, cancellationToken);
            if (stdLineage.ProductionMovementId <= 0 || stdLineage.WorkOrderId <= 0
                || stdLineage.WorkOrderOperationId <= 0
                || stdLineage.ProductionPostingLinkId != root.Posting.ProductionPostingLinkId)
                throw new StockLedgerException(new(StockLedgerErrorCodes.LedgerMismatch,
                    "Standard Production Material Issue replay lineage is incomplete."));
        }
        await AppendStandardMiValueAsync(root, authority, stdPlan.Revision, historyId, cancellationToken, stdLineage);
        var stdPermit = new StockReplayStandardWritePermit(root, authority.ItemCode, stdPlan.Fingerprint,
            stdPlan.Tail.CurrentQuantity, stdPlan.Tail.CurrentValue,
            stdPlan.Projection.FinalQuantity, stdPlan.Projection.FinalValue,
            ImmutableDictionary<int, decimal>.Empty.Add(stdPhysical.BalLocId, stdPhysical.Projection.FinalQuantity));
        await StockReplayStandardCostStateWriter.ApplyAsync(root, stdPermit, cancellationToken);
        var stdOp = await db.IvTrxBatches.AsNoTracking().Where(b => b.Id == plan.BatchId)
            .Select(b => b.PostingOperationId).SingleAsync(cancellationToken);
        return await CompletePoQuantityAsync(new IvInventoryPostingBatchResult
        {
            Succeeded = true, BatchNo = batchNo, OperationId = stdOp,
            ReplayActiveHistoryIds = [historyId]
        });
    }

    public async Task<IvInventoryPostingBatchResult> RollBackStockReturnCdnReplayInTransactionAsync(
        StockPostingContext? root, AppDbContext db, string companyCode, string branchCode,
        string userId, int batchNo, StockReturnCdnReplayPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(plan);
        if (root is null || !plan.Reversal || !ReferenceEquals(plan.Db, db)
            || !ReferenceEquals(plan.Transaction, db.Database.CurrentTransaction)
            || !ReferenceEquals(root.Db, db) || root.CompanyCode != companyCode
            || root.BranchCode != branchCode || plan.BatchNo != batchNo
            || root.Posting.SourceModule != "INVENTORY"
            || root.Posting.SourceDocumentType != plan.TrxType
            || root.Posting.PostingRole != "REVERSAL"
            || root.Posting.ReversesPostingId != plan.OriginalPostingId
            || root.Posting.EffectiveAt != plan.EffectiveAt)
            return IvInventoryPostingBatchResult.Fail(batchNo, "The outbound stock rollback root differs from its replay plan.");
        if (await IvPeriodCloseGuard.EnsureOpenAsync(db, companyCode, branchCode, plan.EffectiveAt, cancellationToken) is string closed)
            return IvInventoryPostingBatchResult.Fail(batchNo, closed);

        var qaRestore = await _qaPhysical.RestoreStockOutAsync(db, companyCode, branchCode, batchNo, cancellationToken);
        if (qaRestore is not null)
            return IvInventoryPostingBatchResult.Fail(batchNo, qaRestore);

        async Task<IvInventoryPostingBatchResult> CompletePoQuantityAsync(IvInventoryPostingBatchResult result) =>
            await ApplyEmbeddedVendorReturnPoQtyAsync(
                db, companyCode, branchCode, userId, batchNo, plan.TrxType, sign: -1, cancellationToken) ?? result;

        root.CostMethod = plan.CostMethod;
        if (plan.CostMethod == StockCostMethods.MovingAverage)
        {
            var wac = plan.WacRemoval ?? throw new StockLedgerException(new(StockLedgerErrorCodes.LedgerMismatch, "Missing WAC removal plan."));
            var permit = await StockReplayWacRemovalPlanner.PrepareWithinRootAsync(root, wac, cancellationToken);
            var core = await RollBackInventoryMICoreAsync(db, companyCode, branchCode, userId, batchNo,
                plan.TrxType, cancellationToken, root, replayAuthorized: true);
            if (!core.Succeeded) return core;
            await db.SaveChangesAsync(cancellationToken);
            var origId = plan.OriginalHistoryId!.Value;
            var origHist = await db.IvTrxHistories.AsNoTracking().SingleAsync(h => h.Id == origId, cancellationToken);
            var activeFacts = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, companyCode, branchCode, [origHist], cancellationToken))[origId];
            var reversalHist = await db.IvTrxHistories.SingleAsync(h =>
                h.StockPostingId == root.Posting.Id && h.ReversesHistoryId == origId && h.EntryRole == "REVERSAL", cancellationToken);
            await StockReplayValuationReversalWriter.AppendAsync(root, origId,
                [new StockReplayValuationReversalLine(activeFacts.Single().Id, 1, 0, reversalHist.Id)], cancellationToken);
            reversalHist.ValuationStatus = StockValuationStatuses.Reversed;
            var tail = await StockReplayWacTailRepricingWriter.AppendPreparedRemovalTailAsync(
                root, permit, wac, 2, cancellationToken);
            await StockReplayWacCostStateWriter.ApplyAsync(root, permit, cancellationToken);
            return await CompletePoQuantityAsync(new IvInventoryPostingBatchResult
            {
                Succeeded = true, BatchNo = batchNo, OperationId = core.OperationId,
                ReplayActiveHistoryIds = tail.RepricedHistoryIds
            });
        }
        if (plan.CostMethod == StockCostMethods.Fifo)
        {
            var fifo = plan.FifoRemoval ?? throw new StockLedgerException(new(StockLedgerErrorCodes.LedgerMismatch, "Missing FIFO removal plan."));
            await StockReplayFifoIssueRepricingWriter.ValidateFifoPolicyAsync(
                root, plan.EffectiveAt.Date,
                new DateTime(plan.EffectiveAt.Year, plan.EffectiveAt.Month,
                    DateTime.DaysInMonth(plan.EffectiveAt.Year, plan.EffectiveAt.Month)), cancellationToken);
            var permit = await StockReplayFifoRemovalPlanner.PrepareWithinRootAsync(root, fifo, cancellationToken);
            var written = await StockReplayFifoMiRootWriter.RemoveAsync(root, fifo, permit, batchNo, cancellationToken);
            var op = await db.IvTrxBatches.AsNoTracking().Where(b => b.Id == plan.BatchId)
                .Select(b => b.RollbackOperationId).SingleAsync(cancellationToken);
            return await CompletePoQuantityAsync(new IvInventoryPostingBatchResult
            {
                Succeeded = true, BatchNo = batchNo, OperationId = op,
                ReplayActiveHistoryIds = written.RequiredActiveHistoryIds,
                StockReturnCdnFifoVerification = new(null, fifo, permit, null)
            });
        }

        var stdPhysical = plan.StandardRemovalPhysical!;
        var stdTail = plan.StandardRemovalTail!;
        var stdProjection = plan.StandardRemovalProjection!;
        await StockReplayPhysicalPlanner.ValidateWithinRootAsync(root, stdPhysical, cancellationToken);
        var stdCore = await RollBackInventoryMICoreAsync(db, companyCode, branchCode, userId, batchNo,
            plan.TrxType, cancellationToken, root, replayAuthorized: true);
        if (!stdCore.Succeeded) return stdCore;
        await db.SaveChangesAsync(cancellationToken);
        var stdOrigId = plan.OriginalHistoryId!.Value;
        var stdRevHist = await db.IvTrxHistories.SingleAsync(h =>
            h.StockPostingId == root.Posting.Id && h.ReversesHistoryId == stdOrigId && h.EntryRole == "REVERSAL", cancellationToken);
        await StockReplayValuationReversalWriter.AppendAsync(root, stdOrigId,
            [new StockReplayValuationReversalLine(plan.StandardRemovalActiveFactId!.Value, 1, 0, stdRevHist.Id)], cancellationToken);
        stdRevHist.ValuationStatus = StockValuationStatuses.Reversed;
        var stdOrigHist = await db.IvTrxHistories.AsNoTracking().SingleAsync(h => h.Id == stdOrigId, cancellationToken);
        var stdPermit = new StockReplayStandardWritePermit(root, stdOrigHist.ICode!, stdPhysical.PlanHash,
            stdTail.CurrentQuantity, stdTail.CurrentValue,
            stdProjection.FinalQuantity, stdProjection.FinalValue,
            ImmutableDictionary<int, decimal>.Empty.Add(stdPhysical.BalLocId, stdPhysical.Projection.FinalQuantity));
        await StockReplayStandardCostStateWriter.ApplyAsync(root, stdPermit, cancellationToken);
        return await CompletePoQuantityAsync(new IvInventoryPostingBatchResult
        {
            Succeeded = true, BatchNo = batchNo, OperationId = stdCore.OperationId,
            ReplayActiveHistoryIds = []
        });
    }

    public async Task CompleteStockOutInTransactionAsync(
        StockPostingContext? context, IvInventoryPostingBatchResult result,
        CancellationToken cancellationToken = default)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException("A failed stock-out posting cannot be completed.");
        if (result.ReplayActiveHistoryIds is null)
        {
            await CompletePostingInTransactionAsync(context, cancellationToken);
            return;
        }
        if (context is null || _coordinator is null)
            throw new InvalidOperationException("A replay stock-out needs its posting context.");
        await _coordinator.CompleteReplayInTransactionAsync(context, result.ReplayActiveHistoryIds, cancellationToken);
        if (result.StockReturnCdnFifoVerification is { } fifo)
        {
            if (fifo.Insert is not null)
                await StockReplayFifoReconciliationGate.VerifySealedWithinRootAsync(
                    context, fifo.Insert, fifo.Permit, cancellationToken);
            else if (fifo.Removal is not null)
                await StockReplayFifoReconciliationGate.VerifySealedWithinRootAsync(
                    context, fifo.Removal, fifo.Permit, cancellationToken);
        }
    }
}
