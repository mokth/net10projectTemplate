using ErpWeb.Core.Numbering;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Inventory;

public sealed partial class IvInventoryPostingService
{
    private static Task<bool> HasLaterStandardCountAsync(
        AppDbContext db, string companyCode, string branchCode,
        string itemCode, DateTime effectiveAt,
        CancellationToken cancellationToken) =>
        db.StockCountReplayGenerations.AsNoTracking().AnyAsync(g =>
            g.CompanyCode == companyCode
            && g.BranchCode == branchCode
            && g.EffectiveAt > effectiveAt
            && !g.IsRemoval
            && db.IvStockCountLines.Any(l =>
                l.Id == g.StockCountLineId
                && l.ICode == itemCode
                && l.Header.CompanyCode == companyCode
                && l.Header.BranchCode == branchCode
                && l.Header.Status == IvStockCountStatuses.Posted),
            cancellationToken);

    private static async Task<CountReplayProof?> PlanSingleStandardCountReplayAsync(
        AppDbContext db, string company, string branch, string item, int pileId,
        decimal quantity, DateTime movementAt,
        IReadOnlyList<StockReplayPhysicalEvent> physical,
        IReadOnlyList<StockReplayStandardEvent> financial,
        IReadOnlyList<StockReplayStandardStep> steps,
        decimal currentQty, decimal currentValue,
        decimal finalQty, decimal finalValue,
        decimal candidateSignedValue, long? removingOwnerId, bool receipt,
        CancellationToken ct)
    {
        if (quantity <= 0m || physical.Count == 0 || physical.Count != financial.Count
            || financial.Count != steps.Count || currentQty != finalQty)
            return null;
        if (physical.Count > 1 && (!receipt
            || !await SupportsStandardCountThenIssuesAsync(
                db, company, branch, item, pileId, movementAt, physical, financial, steps, ct)))
            return null;
        var movement = physical[0];
        var value = financial[0];
        var step = steps[0];
        var removing = removingOwnerId.HasValue;
        var signedQuantity = receipt ? quantity : -quantity;
        var expectedAdjustment = IvQty.Round(movement.SignedDelta
            + (removing ? signedQuantity : -signedQuantity));
        var expectedFinalValue = StockLedgerPrecision.Money(
            currentValue + (removing ? -candidateSignedValue : candidateSignedValue)
            + (step.SignedValue - value.OldSignedValue));
        if (movement.EventId >= 0 || movement.EventId == long.MinValue
            || movement.AbsoluteCountQty is not >= 0m
            || movement.Key.ClassPriority != StockReplayEventKey.CountClass
            || movement.Key.EffectiveAt.Year != movementAt.Year
            || movement.Key.EffectiveAt.Month != movementAt.Month
            || value.Kind != StockReplayStandardEventKinds.Count
            || value.EventId != movement.EventId || value.Key != movement.Key
            || value.OldSignedQuantity != movement.SignedDelta
            || step.EventId != value.EventId
            || step.SignedQuantity != expectedAdjustment
            || finalValue != expectedFinalValue)
            return null;
        var generation = await db.StockCountReplayGenerations.AsNoTracking().SingleOrDefaultAsync(g =>
            g.Id == -movement.EventId && g.CompanyCode == company && g.BranchCode == branch, ct);
        if (generation is null || generation.IsRemoval || generation.SignedAdjustmentQty != movement.SignedDelta)
            return null;
        var active = await StockCountGenerationResolver.ResolveActiveAsync(db, company, branch,
            [generation.StockCountLineId], ct);
        if (!active.TryGetValue(generation.StockCountLineId, out var leaf) || leaf.Id != generation.Id)
            return null;
        var line = await db.IvStockCountLines.AsNoTracking().Include(l => l.Header)
            .SingleOrDefaultAsync(l => l.Id == generation.StockCountLineId, ct);
        if (line is null || line.Header.CompanyCode != company || line.Header.BranchCode != branch
            || line.Header.Status != IvStockCountStatuses.Posted || line.BalLocId != pileId
            || line.ICode != item || line.PhysicalQty != movement.AbsoluteCountQty
            || StockReplayEventKey.CountEndOfDay(line.Header.CountDate) != movement.Key.EffectiveAt)
            return null;
        var hasOtherCounts = await db.StockCountReplayGenerations.AsNoTracking().AnyAsync(g =>
            g.CompanyCode == company && g.BranchCode == branch
            && g.EffectiveAt > movementAt && !g.IsRemoval
            && g.StockCountLineId != line.Id
            && db.IvStockCountLines.Any(l => l.Id == g.StockCountLineId && l.ICode == item
                && l.Header.CompanyCode == company && l.Header.BranchCode == branch
                && l.Header.Status == IvStockCountStatuses.Posted), ct);
        if (hasOtherCounts)
            return null;
        if (removing)
        {
            var previous = generation.PreviousGenerationId is long previousId
                ? await db.StockCountReplayGenerations.AsNoTracking().SingleOrDefaultAsync(g => g.Id == previousId, ct)
                : null;
            if (generation.WritePostingId != removingOwnerId || previous is null || previous.IsRemoval
                || previous.StockCountLineId != line.Id || previous.AnchorPostingId != generation.AnchorPostingId
                || previous.SignedAdjustmentQty != expectedAdjustment)
                return null;
        }
        var laterIssues = financial.Skip(1).Select(e => new
        {
            e.EventId, e.Key, e.OldSignedQuantity, e.OldSignedValue, e.StandardCostRevisionId, e.UnitCost
        }).ToArray();
        var fingerprint = StockPostingFingerprint.Create(new { Kind = receipt ? "STD_MR_SINGLE_COUNT" : "STD_MI_SINGLE_COUNT" }, new
        {
            line.Id, line.StockCountId, line.RowVersion, line.BalLocId, line.ICode, line.PhysicalQty,
            HeaderVersion = line.Header.RowVersion, line.Header.Status, line.Header.CountDate,
            GenerationId = generation.Id, generation.PreviousGenerationId, generation.AnchorPostingId,
            generation.AnchorPostingSequence, generation.WritePostingId, generation.SignedAdjustmentQty,
            quantity, movementAt, removingOwnerId, value.StandardCostRevisionId, value.UnitCost,
            LaterIssues = laterIssues
        }).SourceSnapshotHash;
        return new(line.StockCountId, line.Id, generation.Id, fingerprint);
    }

    private static async Task<bool> SupportsStandardCountThenIssuesAsync(
        AppDbContext db, string company, string branch, string item, int pileId, DateTime receiptAt,
        IReadOnlyList<StockReplayPhysicalEvent> physical,
        IReadOnlyList<StockReplayStandardEvent> financial,
        IReadOnlyList<StockReplayStandardStep> steps,
        CancellationToken cancellationToken)
    {
        if (physical.Count is < 2 or > 100 || financial.Count != physical.Count
            || steps.Count != physical.Count || physical[0].EventId >= 0
            || financial[0].Kind != StockReplayStandardEventKinds.Count
            || financial[0].EventId != physical[0].EventId || financial[0].Key != physical[0].Key)
            return false;
        for (var i = 1; i < physical.Count; i++)
        {
            var movement = physical[i];
            var valuation = financial[i];
            var step = steps[i];
            if (movement.EventId is <= 0 or > int.MaxValue || movement.SignedDelta >= 0m
                || movement.AbsoluteCountQty is not null
                || movement.Key.CompareTo(physical[i - 1].Key) <= 0
                || movement.Key.EffectiveAt.Year != receiptAt.Year
                || movement.Key.EffectiveAt.Month != receiptAt.Month
                || valuation.Kind != StockReplayStandardEventKinds.Movement
                || valuation.EventId != movement.EventId || valuation.Key != movement.Key
                || valuation.OldSignedQuantity != movement.SignedDelta
                || step.EventId != movement.EventId
                || step.SignedQuantity != valuation.OldSignedQuantity
                || step.SignedValue != valuation.OldSignedValue)
                return false;
        }
        var issues = financial.Skip(1).ToArray();
        var ids = issues.Select(x => checked((int)x.EventId)).ToArray();
        if (ids.Distinct().Count() != ids.Length)
            return false;
        if (await IvPeriodCloseGuard.EnsureOpenAsync(
                db, company, branch, issues[^1].Key.EffectiveAt, cancellationToken) is not null)
            return false;
        var histories = await db.IvTrxHistories.AsNoTracking().Where(h => ids.Contains(h.Id)
                && h.CompanyCode == company && h.BranchCode == branch && h.ICode == item
                && h.FromBalLocId == pileId && h.ToBalLocId == null
                && (h.TrxType == IvTrxTypes.MiscellaneousIssue || h.TrxType == IvTrxTypes.Scrap)
                && h.EntryRole == "ORIGINAL" && h.LedgerVersion == 2
                && h.ValuationStatus == StockValuationStatuses.Valued
                && h.BatchStatus == IvBatchStatuses.Posted
                && h.StockPostingId > 0)
            .ToArrayAsync(cancellationToken);
        if (histories.Length != ids.Length)
            return false;
        var active = await StockReplayValuationGenerationResolver.ResolveAsync(
            db, company, branch, histories, cancellationToken);
        var byId = histories.ToDictionary(h => h.Id);
        foreach (var issue in issues)
        {
            var id = checked((int)issue.EventId);
            if (!byId.TryGetValue(id, out var history) || history.FrStdQty != -issue.OldSignedQuantity)
                return false;
            if (!active.TryGetValue(id, out var facts) || facts.Count != 1)
                return false;
            var fact = facts[0];
            if (fact.StockPostingId != history.StockPostingId
                || fact.OriginalValuationFactId is not null
                || fact.CostMethod != StockCostMethods.Standard
                || fact.ValuationSource != StockValuationSources.Standard
                || fact.Direction != -1
                || fact.FromBalLocId != pileId
                || fact.BaseQty != history.FrStdQty
                || fact.BaseCostAmount != fact.CostAmount
                || fact.CostAmount != -issue.OldSignedValue)
                return false;
        }
        return true;
    }

    private static async Task<IReadOnlyList<int>> ApplySingleStandardCountInsertionAsync(
        StockPostingContext root,
        StockReplayStandardWritePermit permit,
        StockReplayPhysicalPlan physical,
        StockReplayStandardFinancialTail tail,
        StockReplayStandardResult projection,
        string planHash,
        StockCountCorrectionWritePermit countPermit,
        CancellationToken cancellationToken)
    {
        if (countPermit.ReversedCandidateHistoryId is not null
            || countPermit.Lines.Length != 1
            || tail.LaterEvents.Count == 0
            || tail.LaterEvents[0].EventId != -countPermit.Lines[0].PreviousGenerationId)
            throw InvalidStandardTransfer("The Standard movement has no unique prepared count correction.");
        if (tail.LaterEvents.Count > 1
            && !await SupportsStandardCountThenIssuesAsync(
                root.Db, root.CompanyCode, root.BranchCode, permit.ItemCode, physical.BalLocId,
                root.Posting.EffectiveAt, physical.LaterEvents, tail.LaterEvents, projection.LaterSteps,
                cancellationToken))
            throw InvalidStandardTransfer("The Standard receipt has unsupported movements after its stock count.");
        var corrected = await StockCountCorrectionHistoryWriter.AppendAsync(
            root, countPermit,
            [new StockCountCorrectionPostingLines(countPermit.Lines[0].LineId, 2, 3)],
            new RunningNumberService(), cancellationToken);
        await StockReplayStandardCountCorrectionValuationWriter.AppendMovementInsertionAsync(
            root, permit, physical, tail, projection, planHash, countPermit,
            countPermit.Lines[0].LineId, 2, 3, cancellationToken);
        return corrected.Where(g => g.AdjustmentHistoryId.HasValue)
            .Select(g => g.AdjustmentHistoryId!.Value).Distinct().ToArray();
    }

    private static async Task<IReadOnlyList<int>> ApplySingleStandardCountRemovalAsync(
        StockPostingContext root,
        StockReplayStandardWritePermit permit,
        StockReplayPhysicalRemovalPlan physical,
        StockReplayStandardFinancialTail tail,
        StockReplayStandardRemovalResult projection,
        string planHash,
        StockCountCorrectionWritePermit countPermit,
        CancellationToken cancellationToken)
    {
        if (countPermit.ReversedCandidateHistoryId != physical.RemovedActiveEvent.EventId
            || countPermit.Lines.Length != 1
            || tail.LaterEvents.Count == 0
            || tail.LaterEvents[0].EventId != -countPermit.Lines[0].PreviousGenerationId)
            throw InvalidStandardTransfer("The Standard rollback has no unique prepared count correction.");
        if (tail.LaterEvents.Count > 1
            && !await SupportsStandardCountThenIssuesAsync(
                root.Db, root.CompanyCode, root.BranchCode, permit.ItemCode, physical.BalLocId,
                root.Posting.EffectiveAt, physical.LaterEvents, tail.LaterEvents, projection.LaterSteps,
                cancellationToken))
            throw InvalidStandardTransfer("The Standard receipt rollback has unsupported movements after its stock count.");
        var corrected = await StockCountCorrectionHistoryWriter.AppendAsync(
            root, countPermit,
            [new StockCountCorrectionPostingLines(countPermit.Lines[0].LineId, 2, 3)],
            new RunningNumberService(), cancellationToken);
        await StockReplayStandardCountCorrectionValuationWriter.AppendMovementRemovalAsync(
            root, permit, physical, tail, projection, planHash, countPermit,
            countPermit.Lines[0].LineId, 2, 3, cancellationToken);
        return corrected.Where(g => g.AdjustmentHistoryId.HasValue)
            .Select(g => g.AdjustmentHistoryId!.Value).Distinct().ToArray();
    }
}
