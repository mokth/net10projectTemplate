using ErpWeb.Core.Inventory;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Entities.StockLedger;

namespace ErpWeb.Core.StockLedger;

public sealed record StockReplayWacTailRepricingResult(
    StockReplayWacWritePermit Permit,
    IReadOnlyList<int> RepricedHistoryIds,
    IReadOnlyList<int> RepricedCountLineIds);

/// <summary>
/// Applies WAC descendants from a validated insertion or removal plan in their
/// original business order. Changed count deltas require a prepared physical
/// permit and persisted correction generation. The caller writes the candidate
/// and runs all root gates.
/// </summary>
public static class StockReplayWacTailRepricingWriter
{
    internal static Task<StockReplayWacTailRepricingResult> AppendPreparedMultiPileReceiptInsertionAsync(
        StockPostingContext context, StockReplayWacWritePermit permit,
        StockReplayWacMultiPileReceiptInsertionPlan plan, int firstLine, CancellationToken ct,
        bool allowSalesReturn = false)
    {
        StockReplayWacMultiPileReceiptPlanner.ValidatePreparedInsertion(plan);
        ValidateMultiPileReceiptPermit(context, permit, plan.Item, plan.Hash,
            plan.Piles.ToDictionary(p => p.BalLocId, p => p.Projection.FinalQuantity), firstLine);
        return AppendTailAsync(context, permit, plan.Tail.LaterEvents, plan.Projection.LaterSteps,
            firstLine, null, null, ct, allowSalesReturn);
    }

    internal static Task<StockReplayWacTailRepricingResult> AppendPreparedMultiPileReceiptRemovalAsync(
        StockPostingContext context, StockReplayWacWritePermit permit,
        StockReplayWacMultiPileReceiptRemovalPlan plan, int firstLine, CancellationToken ct,
        bool allowSalesReturn = false)
    {
        StockReplayWacMultiPileReceiptPlanner.ValidatePreparedRemoval(plan);
        ValidateMultiPileReceiptPermit(context, permit, plan.Anchor.ItemCode, plan.Hash,
            plan.Piles.ToDictionary(p => p.BalLocId, p => p.Projection.FinalQuantity), firstLine);
        return AppendTailAsync(context, permit, plan.Tail.LaterEvents, plan.Projection.LaterSteps,
            firstLine, null, null, ct, allowSalesReturn);
    }

    private static void ValidateMultiPileReceiptPermit(StockPostingContext context, StockReplayWacWritePermit permit,
        string item, string hash, IReadOnlyDictionary<int, decimal> piles, int firstLine)
    {
        context.EnsureUnsealed();
        if (firstLine <= 0 || permit.RootPostingId != context.Posting.Id
            || permit.RootPostingSequence != context.Posting.PostingSequence || permit.LedgerEpochId != context.Epoch.Id
            || permit.CompanyCode != context.CompanyCode || permit.BranchCode != context.BranchCode
            || permit.ItemCode != item || permit.PlanHash != hash || permit.ChangedPiles.Count != piles.Count
            || piles.Any(p => !permit.ChangedPiles.TryGetValue(p.Key, out var quantity) || quantity != p.Value))
            throw Invalid("The receipt replay has no matching multi-pile permit.");
    }

    /// <summary>
    /// Rejects a sheet tail needing physical count corrections or a separate
    /// receipt/settlement authority before any count-root mutation begins.
    /// </summary>
    public static void ValidatePreparedCountSheetTail(
        StockReplayWacCountSheetInsertionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        StockReplayWacCountSheetInsertionPlanner.ValidatePreparedPlan(plan);
        var candidateIds = plan.Candidates.Select(c => c.EventId).ToHashSet();
        var steps = plan.Projection.LaterSteps
            .Where(s => !candidateIds.Contains(s.EventId)).ToArray();
        ValidateTail(plan.Tail.LaterEvents, steps, null, null);
    }

    /// <summary>
    /// Reprices the sealed descendants after all initial lines for one counted
    /// item have been valued. Count candidates in the same sheet are excluded
    /// because their original facts were appended by the sheet writer.
    /// </summary>
    public static Task<StockReplayWacTailRepricingResult> AppendPreparedCountSheetTailAsync(
        StockPostingContext context,
        StockReplayWacWritePermit wacPermit,
        StockReplayWacCountSheetInsertionPlan plan,
        int firstRootPostingLineNo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(wacPermit);
        ArgumentNullException.ThrowIfNull(plan);
        context.EnsureUnsealed();
        StockReplayWacCountSheetInsertionPlanner.ValidatePreparedPlan(plan);
        if (firstRootPostingLineNo <= 0
            || wacPermit.RootPostingId != context.Posting.Id
            || wacPermit.RootPostingSequence != context.Posting.PostingSequence
            || wacPermit.LedgerEpochId != context.Epoch.Id
            || wacPermit.CompanyCode != context.CompanyCode
            || wacPermit.BranchCode != context.BranchCode
            || wacPermit.ItemCode != plan.ItemCode
            || wacPermit.PlanHash != plan.PlanHash
            || wacPermit.ChangedPiles.Count != plan.CountedPiles.Count
            || plan.CountedPiles.Any(p => !wacPermit.ChangedPiles.TryGetValue(
                p.BalLocId, out var quantity)
                || quantity != p.Projection.FinalQuantity))
            throw Invalid("The prepared count sheet WAC tail has no matching root permit.");
        var candidateIds = plan.Candidates.Select(c => c.EventId).ToHashSet();
        var steps = plan.Projection.LaterSteps
            .Where(s => !candidateIds.Contains(s.EventId)).ToArray();
        return AppendTailAsync(context, wacPermit, plan.Tail.LaterEvents,
            steps, firstRootPostingLineNo, null, null, cancellationToken);
    }

    public static async Task<StockReplayWacTailRepricingResult> AppendInsertionTailAsync(
        StockPostingContext context,
        StockReplayWacInsertionPlan plan,
        int firstRootPostingLineNo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(plan);
        if (firstRootPostingLineNo <= 0)
            throw new ArgumentOutOfRangeException(nameof(firstRootPostingLineNo));
        var permit = await StockReplayWacInsertionPlanner.PrepareWithinRootAsync(
            context, plan, cancellationToken);
        return await AppendTailAsync(context, permit, plan.Tail.LaterEvents,
            plan.Projection.LaterSteps, firstRootPostingLineNo,
            null, null, cancellationToken);
    }

    /// <summary>
    /// Runs after the candidate and changed-count ADJ generations have been
    /// persisted. Both permits were issued before those root mutations, so
    /// replay does not try to re-read the old sealed tail at this stage.
    /// </summary>
    public static Task<StockReplayWacTailRepricingResult> AppendPreparedInsertionTailAsync(
        StockPostingContext context,
        StockReplayWacWritePermit wacPermit,
        StockReplayWacInsertionPlan plan,
        int firstRootPostingLineNo,
        CancellationToken cancellationToken = default,
        bool allowSalesReturn = false,
        StockReplayPurchaseVarianceWritePermit? purchasePermit = null,
        bool allowProductionReturn = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(wacPermit);
        ArgumentNullException.ThrowIfNull(plan);
        context.EnsureUnsealed();
        StockReplayWacInsertionPlanner.ValidatePreparedPlan(plan);
        if (firstRootPostingLineNo <= 0
            || wacPermit.RootPostingId != context.Posting.Id
            || wacPermit.RootPostingSequence != context.Posting.PostingSequence
            || wacPermit.LedgerEpochId != context.Epoch.Id
            || wacPermit.CompanyCode != context.CompanyCode
            || wacPermit.BranchCode != context.BranchCode
            || wacPermit.ItemCode != plan.ItemCode
            || wacPermit.PlanHash != plan.PlanHash
            || wacPermit.ChangedPileId != plan.PhysicalPlan.BalLocId)
            throw Invalid("The prepared WAC insertion tail has no matching root permit.");
        return AppendTailAsync(context, wacPermit, plan.Tail.LaterEvents,
            plan.Projection.LaterSteps, firstRootPostingLineNo,
            null, null, cancellationToken, allowSalesReturn, purchasePermit,
            allowProductionReturn: allowProductionReturn);
    }

    public static Task<StockReplayWacTailRepricingResult> AppendPreparedInsertionTailAsync(
        StockPostingContext context,
        StockReplayWacWritePermit wacPermit,
        StockReplayWacInsertionPlan plan,
        StockCountCorrectionWritePermit countPermit,
        int firstRootPostingLineNo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(wacPermit);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(countPermit);
        context.EnsureUnsealed();
        StockReplayWacInsertionPlanner.ValidatePreparedPlan(plan);
        if (firstRootPostingLineNo <= 0
            || wacPermit.RootPostingId != context.Posting.Id
            || countPermit.RootPostingId != context.Posting.Id
            || wacPermit.CompanyCode != context.CompanyCode
            || wacPermit.BranchCode != context.BranchCode
            || countPermit.CompanyCode != context.CompanyCode
            || countPermit.BranchCode != context.BranchCode
            || wacPermit.LedgerEpochId != context.Epoch.Id
            || countPermit.LedgerEpochId != context.Epoch.Id
            || wacPermit.ItemCode != plan.ItemCode
            || wacPermit.PlanHash != plan.PlanHash
            || countPermit.PlanHash != plan.PhysicalPlan.PlanHash
            || wacPermit.ChangedPileId != countPermit.BalLocId)
            throw Invalid("The prepared WAC and count correction permits differ.");
        return AppendTailAsync(context, wacPermit, plan.Tail.LaterEvents,
            plan.Projection.LaterSteps, firstRootPostingLineNo,
            plan, countPermit, cancellationToken);
    }

    public static async Task<StockReplayWacTailRepricingResult> AppendRemovalTailAsync(
        StockPostingContext context,
        StockReplayWacRemovalPlan plan,
        int firstRootPostingLineNo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(plan);
        if (firstRootPostingLineNo <= 0)
            throw new ArgumentOutOfRangeException(nameof(firstRootPostingLineNo));
        var permit = await StockReplayWacRemovalPlanner.PrepareWithinRootAsync(
            context, plan, cancellationToken);
        return await AppendTailAsync(context, permit, plan.Tail.LaterEvents,
            plan.Projection.LaterSteps, firstRootPostingLineNo,
            null, null, cancellationToken);
    }

    public static void ValidatePreparedRemovalTail(
        StockReplayWacRemovalPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ValidateTail(plan.Tail.LaterEvents, plan.Projection.LaterSteps,
            null, null);
    }

    public static void ValidateProjectedCountSheetRemovalTail(
        IReadOnlyList<StockReplayWacEvent> laterEvents,
        IReadOnlyList<StockReplayWacStep> laterSteps) =>
        ValidateTail(laterEvents, laterSteps, null, null);

    /// <summary>
    /// Applies a sheet-level projection after every count adjustment has been
    /// reversed. Its complete source fingerprint was checked before mutation.
    /// </summary>
    public static Task<StockReplayWacTailRepricingResult>
        AppendPreparedCountSheetRemovalTailAsync(
            StockPostingContext context, StockReplayWacWritePermit permit,
            StockReplayWacCountSheetRemovalItem item,
            int firstRootPostingLineNo,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(permit);
        ArgumentNullException.ThrowIfNull(item);
        context.EnsureUnsealed();
        if (item.Repricing is not { } projection
            || firstRootPostingLineNo <= 0
            || permit.RootPostingId != context.Posting.Id
            || permit.RootPostingSequence != context.Posting.PostingSequence
            || permit.LedgerEpochId != context.Epoch.Id
            || permit.CompanyCode != context.CompanyCode
            || permit.BranchCode != context.BranchCode
            || permit.ItemCode != item.ItemCode
            || permit.PlanHash != item.PlanHash
            || permit.CurrentQuantity != item.Tail.CurrentQuantity
            || permit.CurrentValue != item.Tail.CurrentValue
            || permit.FinalQuantity != projection.FinalQuantity
            || permit.FinalValue != projection.FinalValue
            || permit.ChangedPiles.Count != item.CountLineIds.Count)
            throw Invalid("The prepared WAC count removal tail has no matching root permit.");
        var removedIds = item.RemovedEvents.Select(e => e.EventId).ToHashSet();
        var later = item.Tail.LaterEvents.Where(e =>
            !removedIds.Contains(e.EventId)).ToArray();
        return AppendTailAsync(context, permit, later,
            projection.LaterSteps, firstRootPostingLineNo,
            null, null, cancellationToken);
    }

    /// <summary>
    /// Uses a removal permit validated before the root wrote its count reversal.
    /// The sealed old tail cannot be re-read after that mutation.
    /// </summary>
    public static Task<StockReplayWacTailRepricingResult> AppendPreparedRemovalTailAsync(
        StockPostingContext context, StockReplayWacWritePermit permit,
        StockReplayWacRemovalPlan plan, int firstRootPostingLineNo,
        CancellationToken cancellationToken = default,
        bool allowSalesReturn = false,
        StockReplayPurchaseVarianceWritePermit? purchasePermit = null,
        bool allowProductionReturn = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(permit);
        ArgumentNullException.ThrowIfNull(plan);
        context.EnsureUnsealed();
        if (firstRootPostingLineNo <= 0
            || permit.RootPostingId != context.Posting.Id
            || permit.RootPostingSequence != context.Posting.PostingSequence
            || permit.LedgerEpochId != context.Epoch.Id
            || permit.CompanyCode != context.CompanyCode
            || permit.BranchCode != context.BranchCode
            || permit.ItemCode != plan.ItemCode
            || permit.PlanHash != plan.PlanHash
            || permit.ChangedPileId != plan.PhysicalPlan.BalLocId)
            throw Invalid("The prepared WAC removal tail has no matching root permit.");
        return AppendTailAsync(context, permit, plan.Tail.LaterEvents,
            plan.Projection.LaterSteps, firstRootPostingLineNo,
            null, null, cancellationToken, allowSalesReturn, purchasePermit,
            allowProductionReturn: allowProductionReturn);
    }

    internal static Task<StockReplayWacTailRepricingResult> AppendValueDeltaTailAsync(
        StockPostingContext context, StockReplayWacWritePermit permit,
        IReadOnlyList<StockReplayWacEvent> laterEvents,
        IReadOnlyList<StockReplayWacStep> laterSteps,
        int firstRootPostingLineNo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(permit);
        ArgumentNullException.ThrowIfNull(laterEvents);
        ArgumentNullException.ThrowIfNull(laterSteps);
        context.EnsureUnsealed();
        if (firstRootPostingLineNo <= 0
            || permit.RootPostingId != context.Posting.Id
            || permit.RootPostingSequence != context.Posting.PostingSequence
            || permit.LedgerEpochId != context.Epoch.Id
            || permit.CompanyCode != context.CompanyCode
            || permit.BranchCode != context.BranchCode
            || permit.CurrentQuantity != permit.FinalQuantity
            || permit.ChangedPileFinalQuantity != permit.FinalQuantity)
            throw Invalid("The prepared WAC value-delta tail has no matching root permit.");
        return AppendTailAsync(context, permit, laterEvents, laterSteps,
            firstRootPostingLineNo, null, null, cancellationToken);
    }

    public static Task<StockReplayWacTailRepricingResult> AppendPreparedRemovalTailAsync(
        StockPostingContext context, StockReplayWacWritePermit permit,
        StockReplayWacRemovalPlan plan, StockCountCorrectionWritePermit countPermit,
        int firstRootPostingLineNo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(permit);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(countPermit);
        context.EnsureUnsealed();
        if (firstRootPostingLineNo <= 0 || permit.RootPostingId != context.Posting.Id
            || permit.RootPostingSequence != context.Posting.PostingSequence
            || permit.LedgerEpochId != context.Epoch.Id || permit.CompanyCode != context.CompanyCode
            || permit.BranchCode != context.BranchCode || permit.ItemCode != plan.ItemCode
            || permit.PlanHash != plan.PlanHash || permit.ChangedPileId != plan.PhysicalPlan.BalLocId
            || countPermit.RootPostingId != context.Posting.Id || countPermit.LedgerEpochId != context.Epoch.Id
            || countPermit.CompanyCode != context.CompanyCode || countPermit.BranchCode != context.BranchCode
            || countPermit.BalLocId != permit.ChangedPileId || countPermit.PlanHash != plan.PhysicalPlan.PlanHash
            || countPermit.ReversedCandidateHistoryId != plan.PhysicalPlan.RemovedActiveEvent.EventId)
            throw Invalid("The prepared WAC removal and count permits differ.");
        return AppendTailAsync(context, permit, plan.Tail.LaterEvents, plan.Projection.LaterSteps,
            firstRootPostingLineNo, null, countPermit, cancellationToken, changedCountRemovalPlan: plan);
    }

    private static async Task<StockReplayWacTailRepricingResult> AppendTailAsync(
        StockPostingContext context,
        StockReplayWacWritePermit permit,
        IReadOnlyList<StockReplayWacEvent> laterEvents,
        IReadOnlyList<StockReplayWacStep> laterSteps,
        int firstRootPostingLineNo,
        StockReplayWacInsertionPlan? changedCountPlan,
        StockCountCorrectionWritePermit? countPermit,
        CancellationToken cancellationToken,
        bool allowSalesReturn = false,
        StockReplayPurchaseVarianceWritePermit? purchasePermit = null,
        StockReplayWacRemovalPlan? changedCountRemovalPlan = null,
        bool allowProductionReturn = false)
    {
        if ((allowSalesReturn || allowProductionReturn) && (context.Posting.SourceModule != "INVENTORY"
            || context.Posting.SourceDocumentType is not
                (IvTrxTypes.MiscellaneousReceipt or IvTrxTypes.GoodsReceive)))
            throw Invalid("Return repricing requires an Inventory receipt root.");
        if (purchasePermit is not null && (purchasePermit.RootPostingId != context.Posting.Id
            || purchasePermit.PlanHash != permit.PlanHash))
            throw Invalid("The purchase variance has no matching replay root.");
        var steps = ValidateTail(laterEvents, laterSteps,
            changedCountPlan, countPermit, allowSalesReturn, purchasePermit, changedCountRemovalPlan,
            allowProductionReturn);

        var histories = new List<int>();
        var countLines = new List<int>();
        var repricedSales = new Dictionary<long, IReadOnlyList<StockValuationFact>>();
        var pendingIssues = new List<StockReplayWacIssueRepricingRequest>();

        async Task FlushIssuesAsync()
        {
            if (pendingIssues.Count == 0)
                return;
            var results = await StockReplayWacIssueRepricingWriter.AppendManyAsync(
                context, pendingIssues, cancellationToken);
            foreach (var result in results)
            {
                repricedSales[result.HistoryId] = result.Replacements;
                if (result.Replacements.Count > 0)
                    histories.Add(result.HistoryId);
            }
            pendingIssues.Clear();
        }

        var eventIndex = 0;
        foreach (var movement in laterEvents)
        {
            var reversalLine = checked(firstRootPostingLineNo + eventIndex * 2);
            var replacementLine = checked(reversalLine + 1);
            eventIndex++;
            var step = steps[movement.EventId];
            if (movement.EventId is >= 0 and <= int.MaxValue && movement.OldSignedQuantity < 0m)
            {
                pendingIssues.Add(new StockReplayWacIssueRepricingRequest(
                    checked((int)movement.EventId), movement, step, reversalLine, replacementLine));
                continue;
            }
            if (movement.EventId is >= 0 and <= int.MaxValue
                && movement.OldSignedQuantity > 0m
                && movement.ReturnOfSaleEventId is null
                && movement.ReturnOfProductionIssueEventId is null)
            {
                // Ordinary fixed-value receipts (MR/GR) do not write replacement facts or
                // depend on earlier repriced issues; keep batching surrounding issues.
                continue;
            }

            // Returns, transfers, counts and other events can depend on earlier
            // issue facts. Finish each contiguous issue run before processing them.
            await FlushIssuesAsync();
            if (movement.EventId < 0)
            {
                var countLineId = ParseCountLine(movement.Key.LineIdentity);
                if (step.SignedQuantity != movement.OldSignedQuantity)
                {
                    if (changedCountRemovalPlan is null)
                        await StockReplayWacCountCorrectionValuationWriter.AppendAsync(
                            context, permit, changedCountPlan!, countPermit!,
                            countLineId, reversalLine, replacementLine, cancellationToken);
                    else
                        await StockReplayWacCountCorrectionValuationWriter.AppendRemovalAsync(
                            context, permit, changedCountRemovalPlan, countPermit!,
                            countLineId, reversalLine, replacementLine, cancellationToken);
                    countLines.Add(countLineId);
                    continue;
                }
                if (step.SignedValue == movement.OldSignedValue)
                    continue;
                var replacement = await StockReplayWacCountRepricingWriter.AppendAsync(
                    context, countLineId, movement, step,
                    reversalLine, replacementLine, cancellationToken);
                if (replacement is not null)
                    countLines.Add(countLineId);
            }
            else if (movement.EventId <= int.MaxValue)
            {
                if (movement.ReturnOfSaleEventId is long saleId)
                {
                    if (!allowSalesReturn || !repricedSales.TryGetValue(saleId, out var saleFacts))
                        throw Invalid("A WAC Sales return has no authorized earlier sale.");
                    var changed = await StockReplayWacSalesReturnRepricingWriter.AppendAsync(
                        context, movement, step, saleFacts,
                        reversalLine, replacementLine, cancellationToken);
                    if (changed)
                        histories.Add(checked((int)movement.EventId));
                }
                else if (movement.ReturnOfProductionIssueEventId is long prtnIssueId)
                {
                    if (!allowProductionReturn || !repricedSales.TryGetValue(prtnIssueId, out var issueFacts))
                        throw Invalid("A WAC Production return has no authorized earlier Production issue.");
                    var changed = await StockReplayWacProductionReturnRepricingWriter.AppendAsync(
                        context, movement, step, issueFacts,
                        reversalLine, replacementLine, cancellationToken);
                    if (changed)
                        histories.Add(checked((int)movement.EventId));
                }
                else if (movement.OldSignedQuantity == 0m)
                {
                    var replacements = await StockReplayWacTransferRepricingWriter.AppendAsync(
                        context, checked((int)movement.EventId), movement, step,
                        reversalLine, replacementLine, cancellationToken);
                    if (replacements.Count > 0)
                        histories.Add(checked((int)movement.EventId));
                }
            }
            else if (step.SignedValue != movement.OldSignedValue)
                await StockReplayWacPurchaseVarianceWriter.AppendAsync(context, permit, purchasePermit!,
                    movement, step, reversalLine, replacementLine, cancellationToken);
        }
        await FlushIssuesAsync();
        return new(permit, histories, countLines);
    }

    private static Dictionary<long, StockReplayWacStep> ValidateTail(
        IReadOnlyList<StockReplayWacEvent> laterEvents,
        IReadOnlyList<StockReplayWacStep> laterSteps,
        StockReplayWacInsertionPlan? changedCountPlan,
        StockCountCorrectionWritePermit? countPermit,
        bool allowSalesReturn = false,
        StockReplayPurchaseVarianceWritePermit? purchasePermit = null,
        StockReplayWacRemovalPlan? changedCountRemovalPlan = null,
        bool allowProductionReturn = false)
    {
        var steps = laterSteps.ToDictionary(s => s.EventId);
        if (steps.Count != laterEvents.Count
            || laterEvents.Any(e => !steps.ContainsKey(e.EventId)))
            throw Invalid("The WAC projection does not cover every active descendant.");

        // Check unsupported quantity changes before appending any valuation
        // facts. The caller can then route those count generations separately.
        var changedCountLines = new HashSet<int>();
        var changedPurchaseCount = 0;
        foreach (var movement in laterEvents)
        {
            var step = steps[movement.EventId];
            if (movement.ReversedProductionIssueEventId.HasValue)
                throw Invalid("A reversed Production issue needs its paired valuation correction writer.");
            if (step.SignedQuantity != movement.OldSignedQuantity)
            {
                if (movement.EventId >= 0 || changedCountPlan is null && changedCountRemovalPlan is null
                    || countPermit is null)
                    throw Invalid($"WAC event {movement.EventId} needs a physical count correction generation.");
                var countLineId = ParseCountLine(movement.Key.LineIdentity);
                if (!changedCountLines.Add(countLineId)
                    || countPermit.Lines.Count(l => l.LineId == countLineId
                        && l.PreviousGenerationId == -movement.EventId
                        && l.OldSignedAdjustmentQty == movement.OldSignedQuantity
                        && l.NewSignedAdjustmentQty == step.SignedQuantity) != 1)
                    throw Invalid($"Count line {countLineId} has no matching physical correction permit.");
            }
            if (movement.EventId > int.MaxValue && step.SignedValue != movement.OldSignedValue)
            {
                changedPurchaseCount++;
                if (purchasePermit is null || purchasePermit.Step != step)
                    throw Invalid($"WAC event {movement.EventId} needs separate purchase settlement authority.");
            }
            if (movement.EventId > int.MaxValue && step.SignedQuantity != 0m
                || movement.EventId > 0 && movement.EventId <= int.MaxValue
                    && movement.OldSignedQuantity > 0m
                    && step.SignedValue != movement.OldSignedValue
                    && !(allowSalesReturn && movement.ReturnOfSaleEventId.HasValue)
                    && !(allowProductionReturn && movement.ReturnOfProductionIssueEventId.HasValue))
                throw Invalid($"WAC event {movement.EventId} needs separate receipt or settlement authority.");
            if (movement.ReturnOfSaleEventId is long saleId)
            {
                var sale = laterEvents.SingleOrDefault(e => e.EventId == saleId);
                if (!allowSalesReturn || sale is null || sale.Key.CompareTo(movement.Key) >= 0
                    || sale.OldSignedQuantity >= 0m || movement.OldSignedQuantity <= 0m
                    || !steps.TryGetValue(saleId, out var saleStep)
                    || saleStep.SignedQuantity >= 0m
                    || step.SignedValue != StockLedgerPrecision.Money(
                        -saleStep.SignedValue * step.SignedQuantity / -saleStep.SignedQuantity))
                    throw Invalid($"WAC event {movement.EventId} has invalid Sales return cost authority.");
            }
            if (movement.ReturnOfProductionIssueEventId is long prtnIssueId)
            {
                var prtnIssue = laterEvents.SingleOrDefault(e => e.EventId == prtnIssueId);
                if (!allowProductionReturn || prtnIssue is null || prtnIssue.Key.CompareTo(movement.Key) >= 0
                    || prtnIssue.OldSignedQuantity >= 0m || movement.OldSignedQuantity <= 0m
                    || !steps.TryGetValue(prtnIssueId, out var issueStep)
                    || issueStep.SignedQuantity >= 0m
                    || step.SignedValue != StockLedgerPrecision.Money(
                        -issueStep.SignedValue * step.SignedQuantity / -issueStep.SignedQuantity))
                    throw Invalid($"WAC event {movement.EventId} has invalid Production return cost authority.");
            }
        }
        if (countPermit is not null
            && (changedCountPlan is null && changedCountRemovalPlan is null
                || countPermit.Lines.Length != changedCountLines.Count))
            throw Invalid("A physical count correction has no matching WAC descendant.");
        if (purchasePermit is not null && changedPurchaseCount != 1)
            throw Invalid("The purchase variance permit has no unique changed value event.");

        return steps;
    }

    private static int ParseCountLine(string lineIdentity)
    {
        if (lineIdentity.Length != 11 || lineIdentity[0] != 'C'
            || !int.TryParse(lineIdentity.AsSpan(1), out var id)
            || id <= 0 || lineIdentity != $"C{id:D10}")
            throw Invalid("A WAC count descendant has no line identity.");
        return id;
    }

    private static StockLedgerException Invalid(string message) =>
        new(new StockLedgerError(StockLedgerErrorCodes.ValuationRequired, message));
}
