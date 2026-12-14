using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Purchase;

public sealed partial class PoInvoiceService
{
    // The invoice root writes its own value fact and the issue's exact
    // reversal/replacement before the projected WAC state is installed.
    internal static async Task<IReadOnlyList<int>> WriteInvoiceIssueReplayAsync(
        StockPostingContext context, string planHash, long watermark, InvoiceIssueReplay replay,
        PurchaseCostAdjustmentRequest request, CancellationToken ct)
    {
        context.EnsureUnsealed();
        var value = request.ValueAdjustment;
        if (context.Db.Database.CurrentTransaction is null || context.CostMethod != StockCostMethods.MovingAverage
            || context.Posting.SourceModule != "PROCUREMENT" || context.Posting.SourceDocumentType is not ("PO_INVOICE" or "PO_CDN")
            || context.Posting.PostingRole is not ("PRIMARY" or "REVERSAL")
            || (context.Posting.PostingRole == "PRIMARY") != (context.Posting.ReversesPostingId is null)
            || context.Posting.PostingSequence != checked(watermark + 1)
            || replay.Changes.Count is 0 or > StockReplayInvoiceIssueAudit.MaxIssueCount
            || replay.Changes.Any(c => context.Posting.EffectiveAt > c.Issue.Key.EffectiveAt
                || context.Posting.EffectiveAt.Year != c.Issue.Key.EffectiveAt.Year
                || context.Posting.EffectiveAt.Month != c.Issue.Key.EffectiveAt.Month)
            || planHash.Length != 64 || replay.TailEvidenceHash.Length != 64
            || value is null || value.PostingLineNo != request.SourceDocumentLine
            || value.SplitOrdinal != 0 || value.ItemCode != request.ItemCode
            || value.Amount != Math.Abs(request.InventoryAdjustmentAmount)
            || value.Direction is not (-1 or 1)
            || value.Direction * value.Amount != request.InventoryAdjustmentAmount
            || value.OriginalValuationFactId is not > 0
            || (context.Posting.PostingRole == "PRIMARY") != (value.ReversesValuationFactId is null)
            || (context.Posting.PostingRole == "PRIMARY") != (request.ReversesAdjustmentId is null)
            || context.Posting.PostingRole == "REVERSAL"
                && value.OriginalValuationFactId != value.ReversesValuationFactId
            || request.CostMethod != StockCostMethods.MovingAverage
            || request.SourceDocumentType != context.Posting.SourceDocumentType || request.SourceDocumentNo != context.Posting.SourceDocumentNo
            || request.SourceCostingRevision != context.Posting.DocumentRevision
            || request.InventoryAdjustmentAmount != replay.InventoryVariance
            || request.ConsumedVarianceAmount != replay.ConsumedVariance
            || StockLedgerPrecision.Money(request.InventoryAdjustmentAmount + request.ConsumedVarianceAmount)
                != request.TotalAdjustmentAmount
            || replay.Changes.Select(c => c.Issue.EventId).Distinct().Count() != replay.Changes.Count
            || replay.Changes.Any(c => c.Issue.EventId is not (> 0 and <= int.MaxValue)
                || c.IssueStep.EventId != c.Issue.EventId || c.Issue.OldSignedQuantity >= 0m
                || c.IssueStep.SignedQuantity != c.Issue.OldSignedQuantity
                || c.IssueStep.SignedValue == c.Issue.OldSignedValue))
            throw InvoiceReplayInvalid("The purchase invoice has no matching locked issue replay authority.");

        var db = context.Db;
        var changes = replay.Changes.OrderBy(c => c.Issue.Key).ToArray();
        var issueIds = changes.Select(c => (int)c.Issue.EventId).ToArray();
        var issues = await db.IvTrxHistories.AsNoTracking().Where(h => issueIds.Contains(h.Id)
            && h.CompanyCode == context.CompanyCode && h.BranchCode == context.BranchCode).ToArrayAsync(ct);
        if (issues.Length != changes.Length || changes.Any(c => !issues.Any(h =>
                h.Id == c.Issue.EventId && h.StockPostingId == c.IssueOwnerId && h.FromBalLocId == replay.BalanceId)))
            throw InvoiceReplayInvalid("The later issue changed after invoice replay planning.");
        var active = await StockReplayValuationGenerationResolver.ResolveAsync(db,
            context.CompanyCode, context.BranchCode, issues, ct);
        if (changes.Any(c => active[(int)c.Issue.EventId].Count != 1
                || active[(int)c.Issue.EventId][0].Id != c.PriorFactId))
            throw InvoiceReplayInvalid("The later issue cost changed after invoice replay planning.");

        AppendInvoiceReplayAdjustment(context, request, value);
        var requests = changes.Select((change, i) => new StockReplayWacIssueRepricingRequest(
            (int)change.Issue.EventId, change.Issue, change.IssueStep, 2 + i * 2, 3 + i * 2)).ToArray();
        var results = await StockReplayWacIssueRepricingWriter.AppendManyAsync(context, requests, ct);
        var resultByHistory = results.ToDictionary(r => r.HistoryId);
        if (results.Count != changes.Length || changes.Any(change =>
                !resultByHistory.TryGetValue((int)change.Issue.EventId, out var result)
                || result.Reversals.Count != 1 || result.Replacements.Count != 1
                || result.Reversals[0].ReversesValuationFactId != change.PriorFactId))
            throw InvoiceReplayInvalid("A later issue has no unique replacement valuation.");
        await db.SaveChangesAsync(ct);
        var run = new StockReplayRun
        {
            CompanyCode = context.CompanyCode, BranchCode = context.BranchCode,
            RootStockPostingId = context.Posting.Id, RootRequestId = context.Posting.RequestId,
            RootDocumentType = context.Posting.SourceDocumentType, RootDocumentId = context.Posting.SourceDocumentId,
            EarliestEffectiveAt = context.Posting.EffectiveAt, LatestEffectiveAt = changes.Max(c => c.Issue.Key.EffectiveAt),
            PlanWatermark = watermark, PlanHash = planHash, AffectedHistoryCount = changes.Length,
            AffectedItemCount = 1, AffectedProductionMovementCount = 0,
            CreatedAtUtc = DateTime.UtcNow, CreatedBy = context.UserId
        };
        db.StockReplayRuns.Add(run);
        await db.SaveChangesAsync(ct);
        foreach (var change in changes)
            foreach (var changedFact in new[]
                { resultByHistory[(int)change.Issue.EventId].Reversals[0].Id,
                  resultByHistory[(int)change.Issue.EventId].Replacements[0].Id })
                db.StockReplayEffects.Add(new StockReplayEffect
                {
                    CompanyCode = context.CompanyCode, BranchCode = context.BranchCode, ReplayRunId = run.Id,
                    RootStockPostingId = context.Posting.Id, BusinessOwnerPostingId = change.IssueOwnerId,
                    EffectKind = context.Posting.SourceDocumentType == "PO_CDN"
                        ? StockReplayInvoiceIssueAudit.CreditNoteEffectKind : StockReplayInvoiceIssueAudit.EffectKind,
                    AffectedEntityType = StockReplayEffectTypes.StockValuationFact,
                    AffectedEntityId = changedFact, OriginalEntityId = change.PriorFactId, CreatedAtUtc = DateTime.UtcNow
                });
        var permit = new StockReplayWacWritePermit(context, request.ItemCode, planHash,
            replay.CurrentQuantity, replay.CurrentValue, replay.FinalQuantity, replay.FinalValue,
            replay.BalanceId, replay.BalanceQty);
        await StockReplayWacCostStateWriter.ApplyAsync(context, permit, ct);
        return issueIds;
    }

    internal sealed record CdnFifoIssueReplay(
        int BalanceId, decimal BalanceQty, long ReceiptOriginFactId,
        StockReplayFifoActiveLayerSnapshot Snapshot, StockReplayFifoTailProjection Projection,
        string TailEvidenceHash, IReadOnlyList<InvoiceGoodsReceiptPurchaseProof> GoodsReceipts,
        IReadOnlyList<InvoiceDirectSaleProof> Sales, IReadOnlyList<InvoiceDeliverySaleProof> Deliveries);

    internal static async Task<IReadOnlyList<int>> WriteCdnFifoReplayAsync(
        StockPostingContext context, string planHash, long watermark, CdnFifoIssueReplay replay,
        PurchaseCostAdjustmentRequest request, CancellationToken ct)
    {
        context.EnsureUnsealed();
        var value = request.ValueAdjustment;
        var changedIssues = replay.Projection.Issues.Where(i =>
            !i.IsCandidate
            && i.Value != StockLedgerPrecision.Money(i.PreviousConsumptions.Sum(c => c.Value))).ToArray();
        if (context.Db.Database.CurrentTransaction is null || context.CostMethod != StockCostMethods.Fifo
            || context.Posting.SourceModule != "PROCUREMENT"
            || context.Posting.SourceDocumentType is not ("PO_CDN" or "PO_INVOICE")
            || context.Posting.PostingRole is not ("PRIMARY" or "REVERSAL")
            || (context.Posting.PostingRole == "PRIMARY") != (context.Posting.ReversesPostingId is null)
            || context.Posting.PostingSequence != checked(watermark + 1)
            || changedIssues.Length == 0
            || changedIssues.Any(i => context.Posting.EffectiveAt > i.Key.EffectiveAt
                || context.Posting.EffectiveAt.Year != i.Key.EffectiveAt.Year
                || context.Posting.EffectiveAt.Month != i.Key.EffectiveAt.Month)
            || planHash.Length != 64 || replay.TailEvidenceHash.Length != 64
            || value is null || value.PostingLineNo != request.SourceDocumentLine
            || value.SplitOrdinal != 0 || value.ItemCode != request.ItemCode
            || value.Amount != Math.Abs(request.InventoryAdjustmentAmount)
            || value.Direction is not (-1 or 1)
            || value.Direction * value.Amount != request.InventoryAdjustmentAmount
            || value.OriginalValuationFactId is not > 0
            || (context.Posting.PostingRole == "PRIMARY") != (value.ReversesValuationFactId is null)
            || (context.Posting.PostingRole == "PRIMARY") != (request.ReversesAdjustmentId is null)
            || context.Posting.PostingRole == "REVERSAL"
                && value.OriginalValuationFactId != value.ReversesValuationFactId
            || request.CostMethod != StockCostMethods.Fifo
            || request.SourceDocumentType != context.Posting.SourceDocumentType
            || request.SourceDocumentNo != context.Posting.SourceDocumentNo
            || request.SourceCostingRevision != context.Posting.DocumentRevision
            || request.ConsumedVarianceAmount != 0m
            || request.InventoryAdjustmentAmount != request.TotalAdjustmentAmount)
            throw InvoiceReplayInvalid("The FIFO purchase document has no matching locked issue replay authority.");

        var db = context.Db;
        AppendInvoiceReplayAdjustment(context, request, value);
        var permit = new StockReplayFifoWritePermit(context, request.ItemCode, replay.Snapshot, replay.Projection,
            planHash, replay.BalanceId, replay.Projection.FinalQuantity);
        var repricedIds = new List<int>(changedIssues.Length);
        var ownerIdsByHistory = await db.IvTrxHistories.AsNoTracking()
            .Where(h => changedIssues.Select(i => StockReplayFifoMiRootWriter.HistoryId(i.Key)).Contains(h.Id)
                && h.StockPostingId != null)
            .ToDictionaryAsync(h => h.Id, h => h.StockPostingId!.Value, ct);
        for (var i = 0; i < changedIssues.Length; i++)
        {
            var issue = changedIssues[i];
            var historyId = StockReplayFifoMiRootWriter.HistoryId(issue.Key);
            var facts = await StockReplayFifoIssueRepricingWriter.AppendRevaluedLayerTailAsync(
                context, request.ItemCode, replay.Snapshot, replay.Projection, planHash,
                permit, issue.Key, 2 + i * 2, 3 + i * 2, ct, allowSales: true);
            if (facts.Count == 0 || !ownerIdsByHistory.ContainsKey(historyId))
                throw InvoiceReplayInvalid("A later FIFO issue has no unique replacement valuation.");
            repricedIds.Add(historyId);
        }
        await db.SaveChangesAsync(ct);
        var run = new StockReplayRun
        {
            CompanyCode = context.CompanyCode, BranchCode = context.BranchCode,
            RootStockPostingId = context.Posting.Id, RootRequestId = context.Posting.RequestId,
            RootDocumentType = context.Posting.SourceDocumentType, RootDocumentId = context.Posting.SourceDocumentId,
            EarliestEffectiveAt = context.Posting.EffectiveAt,
            LatestEffectiveAt = changedIssues.Max(i => i.Key.EffectiveAt),
            PlanWatermark = watermark, PlanHash = planHash, AffectedHistoryCount = repricedIds.Count,
            AffectedItemCount = 1, AffectedProductionMovementCount = 0,
            CreatedAtUtc = DateTime.UtcNow, CreatedBy = context.UserId
        };
        db.StockReplayRuns.Add(run);
        await db.SaveChangesAsync(ct);
        var savedFactsByKey = await db.StockValuationFacts.AsNoTracking()
            .Where(f => f.StockPostingId == context.Posting.Id && f.InventoryHistoryId != null)
            .Select(f => new { f.Id, f.InventoryHistoryId, f.PostingLineNo, f.ReversesValuationFactId, f.OriginalValuationFactId })
            .ToArrayAsync(ct);
        foreach (var savedFact in savedFactsByKey)
        {
            var histId = savedFact.InventoryHistoryId!.Value;
            if (!ownerIdsByHistory.TryGetValue(histId, out var ownerId))
                continue;
            var issue = changedIssues.First(x => StockReplayFifoMiRootWriter.HistoryId(x.Key) == histId);
            var priorId = savedFact.ReversesValuationFactId ?? issue.PreviousConsumptions.Select(c => c.IssueFactId).First();
            db.StockReplayEffects.Add(new StockReplayEffect
            {
                CompanyCode = context.CompanyCode, BranchCode = context.BranchCode, ReplayRunId = run.Id,
                RootStockPostingId = context.Posting.Id, BusinessOwnerPostingId = ownerId,
                EffectKind = context.Posting.SourceDocumentType == "PO_CDN"
                    ? StockReplayInvoiceIssueAudit.CreditNoteEffectKind
                    : StockReplayInvoiceIssueAudit.EffectKind,
                AffectedEntityType = StockReplayEffectTypes.StockValuationFact,
                AffectedEntityId = savedFact.Id, OriginalEntityId = priorId, CreatedAtUtc = DateTime.UtcNow
            });
        }
        await db.SaveChangesAsync(ct);
        await StockReplayFifoStateWriter.ApplyPurchaseVarianceRevaluationAsync(
            context, request.ItemCode, replay.Snapshot, replay.Projection, planHash,
            replay.BalanceId, replay.Projection.FinalQuantity, permit,
            replay.ReceiptOriginFactId, context.Posting.PostingRole == "REVERSAL", ct);
        return repricedIds;
    }

    private static StockValuationFact AppendInvoiceReplayAdjustment(
        StockPostingContext context, PurchaseCostAdjustmentRequest request, StockValueAdjustmentRequest value)
    {
        var fact = new StockValuationFact
        {
            CompanyCode = context.CompanyCode, BranchCode = context.BranchCode, LedgerEpochId = context.Epoch.Id,
            StockPostingId = context.Posting.Id, PostingLineNo = value.PostingLineNo, SplitOrdinal = value.SplitOrdinal,
            SourceLineId = $"{context.Posting.SourceDocumentType}:{context.Posting.SourceDocumentId}:{value.PostingLineNo}:{value.SplitOrdinal}",
            SourceDocumentType = context.Posting.SourceDocumentType, SourceDocumentId = context.Posting.SourceDocumentId,
            SourceDocumentNo = context.Posting.SourceDocumentNo, SourceDocumentLine = value.SourceDocumentLine,
            EffectiveAt = context.Posting.EffectiveAt, BusinessDate = context.Posting.BusinessDate,
            PeriodKey = context.Posting.PeriodKey, ItemCode = value.ItemCode, BaseUom = value.BaseUom,
            MovementCode = value.MovementCode, Direction = value.Direction, BaseQty = 0m,
            CostMethod = context.CostMethod, UnitCost = 0m, CostAmount = value.Amount,
            BaseCostAmount = value.Amount, ValuationSource = value.ValuationSource,
            ValuationStatus = value.ReversesValuationFactId is null ? StockValuationStatuses.Valued : StockValuationStatuses.Reversed,
            ValuationVersion = 1, OriginalValuationFactId = value.OriginalValuationFactId,
            ReversesValuationFactId = value.ReversesValuationFactId, CreatedAtUtc = DateTime.UtcNow, CreatedBy = context.UserId
        };
        context.Db.StockValuationFacts.Add(fact);
        context.Db.PurchaseCostAdjustments.Add(new PurchaseCostAdjustment
        {
            CompanyCode = context.CompanyCode, BranchCode = context.BranchCode, AdjustmentType = request.AdjustmentType,
            SourceDocumentType = request.SourceDocumentType, SourceDocumentNo = request.SourceDocumentNo,
            SourceDocumentLine = request.SourceDocumentLine, SourceCostingRevision = request.SourceCostingRevision,
            PoNo = request.PoNo, PoRelNo = request.PoRelNo, PoLineNo = request.PoLineNo, ItemCode = request.ItemCode,
            CostMethod = request.CostMethod, BaseQty = request.BaseQty, ActualBaseAmount = request.ActualBaseAmount,
            ReferenceBaseAmount = request.ReferenceBaseAmount, CommercialReferenceAmount = request.CommercialReferenceAmount,
            TotalAdjustmentAmount = request.TotalAdjustmentAmount, InventoryAdjustmentAmount = request.InventoryAdjustmentAmount,
            ConsumedVarianceAmount = request.ConsumedVarianceAmount, StockPostingId = context.Posting.Id,
            InventoryAdjustmentFact = fact, ReversesAdjustmentId = request.ReversesAdjustmentId,
            CreatedAtUtc = DateTime.UtcNow, CreatedBy = context.UserId
        });
        return fact;
    }

    private static StockLedgerException InvoiceReplayInvalid(string message) =>
        new(new StockLedgerError(StockLedgerErrorCodes.LedgerMismatch, message));
}
