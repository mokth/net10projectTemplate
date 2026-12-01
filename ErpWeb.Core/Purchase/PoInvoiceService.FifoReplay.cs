using ErpWeb.Core.Inventory;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Purchase;

public sealed partial class PoInvoiceService
{
    private async Task<ConsumedInvoicePlan?> PlanFifoInvoicePostAsync(
        AppDbContext db, PoInvoice invoice, PoInvoiceDetail line, string item,
        long epochId, StockCostState state, CancellationToken ct)
    {
        var company = invoice.CompanyCode;
        var branch = invoice.BranchCode;
        var watermark = await db.StockPostingBranchSequences.AsNoTracking().Where(s =>
            s.CompanyCode == company && s.BranchCode == branch)
            .Select(s => (long?)s.LastSequence).SingleOrDefaultAsync(ct) ?? 0;
        var latest = await db.StockPostings.AsNoTracking().Where(p =>
            p.CompanyCode == company && p.BranchCode == branch
            && p.SealedAtUtc != null).MaxAsync(p => (long?)p.PostingSequence, ct) ?? 0;
        if (watermark < latest || watermark == long.MaxValue)
            return null;

        var order = await db.PoOrders.AsNoTracking().Where(p => p.CompanyCode == company
            && p.BranchCode == branch && p.PoNo == line.PoNo && p.PoRelNo == line.PoRelNo)
            .Select(p => new { p.RowVersion, p.Status }).SingleOrDefaultAsync(ct);
        var orderLine = await db.PoOrderDetails.AsNoTracking().Where(p => p.CompanyCode == company
            && p.BranchCode == branch && p.PoNo == line.PoNo && p.PoRelNo == line.PoRelNo
            && p.Line == line.PoLineNo)
            .Select(p => new { p.Line, p.ICode, p.PurchaseUom, p.RecvQty, p.ReturnQty, p.InvoicedQty })
            .SingleOrDefaultAsync(ct);
        var balances = await db.IvBalLocs.AsNoTracking().Where(b =>
            b.CompanyCode == company && b.BranchCode == branch && b.ICode == item)
            .OrderBy(b => b.Id).Select(b => new { b.Id, b.StdQty, b.RowVersion }).ToArrayAsync(ct);
        if (order is null || orderLine is null || orderLine.ICode != item || balances.Length != 1)
            return null;

        PurchaseReceiptSettlementResult settlement;
        var before = db.ChangeTracker.Entries<PurchaseReceiptCostSettlement>()
            .Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToHashSet();
        try
        {
            settlement = await _receiptSettlements!.AllocateInvoiceAsync(db, invoice,
                StockCostMethods.Fifo, 1, "REPLAY_PLAN", ct);
        }
        finally
        {
            foreach (var entry in db.ChangeTracker.Entries<PurchaseReceiptCostSettlement>()
                         .Where(e => e.State == EntityState.Added && !before.Contains(e.Entity)).ToArray())
                entry.State = EntityState.Detached;
        }
        if (!settlement.Succeeded || settlement.Settlements.Count != 1 || settlement.Adjustments.Count != 1)
            return null;
        var allocation = settlement.Settlements[0];
        var adjustment = settlement.Adjustments[0];
        if (adjustment.TotalAdjustmentAmount == 0m || adjustment.ItemCode != item
            || adjustment.CostMethod != StockCostMethods.Fifo
            || adjustment.SourceDocumentLine != line.Line || adjustment.BaseQty != line.StdQty
            || allocation.SettledBaseQty != line.StdQty || allocation.ReceiptValuationFactId <= 0)
            return null;

        var receipt = await db.StockValuationFacts.AsNoTracking().Where(f =>
            f.Id == allocation.ReceiptValuationFactId && f.CompanyCode == company
            && f.BranchCode == branch && f.ItemCode == item
            && f.LedgerEpochId == epochId && f.StockPosting!.SealedAtUtc != null)
            .Select(f => new
            {
                f.Id, f.StockPostingId, f.BaseUom, f.BaseQty, f.UnitCost, f.CostAmount,
                f.BaseCostAmount, f.Direction, f.ValuationSource, f.ValuationStatus,
                f.OriginalValuationFactId, f.ReversesValuationFactId, f.BusinessDate, f.EffectiveAt,
                f.StockPosting!.PostingSequence, PostingEffectiveAt = f.StockPosting.EffectiveAt,
                PostingBusinessDate = f.StockPosting.BusinessDate, f.StockPosting.SourceModule,
                f.StockPosting.SourceDocumentType, f.StockPosting.SourceDocumentNo,
                f.StockPosting.PostingRole, f.StockPosting.CommandType,
                PostingEpochId = f.StockPosting.LedgerEpochId, f.StockPosting.ReversesPostingId,
                f.CostMethod, f.InventoryHistoryId
            })
            .SingleOrDefaultAsync(ct);
        if (receipt is null || string.IsNullOrWhiteSpace(receipt.BaseUom)
            || receipt.CostMethod != StockCostMethods.Fifo || receipt.InventoryHistoryId is null
            || receipt.SourceModule != "INVENTORY" || receipt.SourceDocumentType != IvTrxTypes.GoodsReceive
            || receipt.PostingRole != "PRIMARY" || receipt.CommandType != "IV_POST_GR"
            || receipt.PostingEpochId != epochId || receipt.ReversesPostingId is not null
            || receipt.PostingSequence <= 0 || receipt.Direction != 1 || receipt.BaseQty != line.StdQty
            || receipt.ValuationStatus != StockValuationStatuses.Valued
            || receipt.ValuationSource is not (StockValuationSources.ReceiptActual or StockValuationSources.Fifo)
            || receipt.OriginalValuationFactId is not null || receipt.ReversesValuationFactId is not null
            || receipt.BaseCostAmount != receipt.CostAmount || receipt.CostAmount < 0m || receipt.UnitCost < 0m
            || StockLedgerPrecision.Money(receipt.CostAmount) != receipt.CostAmount
            || StockLedgerPrecision.Money(receipt.UnitCost) != receipt.UnitCost
            || StockLedgerPrecision.Money(receipt.BaseQty * receipt.UnitCost) != receipt.CostAmount
            || allocation.ReceiptValuationBaseAmount != receipt.CostAmount
            || allocation.ReceiptValuationUnitCost != receipt.UnitCost
            || receipt.EffectiveAt > invoice.DocDate || receipt.PostingEffectiveAt != receipt.EffectiveAt
            || receipt.PostingBusinessDate != receipt.BusinessDate
            || receipt.BusinessDate.Date > invoice.DocDate.Date || receipt.PostingSequence > watermark)
            return null;

        var receiptHistory = await db.IvTrxHistories.AsNoTracking().Where(h => h.Id == receipt.InventoryHistoryId)
            .Select(h => new
            {
                h.Id, h.CompanyCode, h.BranchCode, h.ICode, h.LedgerEpochId, h.StockPostingId,
                h.LedgerVersion, h.ValuationStatus, h.ReversesHistoryId, h.BatchNo,
                h.TrxType, h.BatchStatus, h.EntryRole, h.TrxDtTime, h.ToStdQty, h.ToStdUom,
                h.PoNo, h.PoRelNo, h.PoLineNo, h.BaseUnitPrices
            }).SingleOrDefaultAsync(ct);
        if (receiptHistory is null || receiptHistory.CompanyCode != company
            || receiptHistory.BranchCode != branch || receiptHistory.ICode != item
            || receiptHistory.LedgerEpochId != epochId || receiptHistory.StockPostingId != receipt.StockPostingId
            || receiptHistory.LedgerVersion != 2 || receiptHistory.ValuationStatus != StockValuationStatuses.Valued
            || receiptHistory.ReversesHistoryId is not null
            || receipt.SourceDocumentNo != receiptHistory.BatchNo.ToString(System.Globalization.CultureInfo.InvariantCulture)
            || receiptHistory.TrxType != IvTrxTypes.GoodsReceive || receiptHistory.BatchStatus != IvBatchStatuses.Posted
            || receiptHistory.EntryRole != "ORIGINAL" || receiptHistory.TrxDtTime != receipt.EffectiveAt
            || receiptHistory.ToStdQty != receipt.BaseQty || receiptHistory.ToStdUom != receipt.BaseUom
            || receiptHistory.PoNo != adjustment.PoNo || receiptHistory.PoRelNo != adjustment.PoRelNo
            || receiptHistory.PoLineNo != adjustment.PoLineNo || receiptHistory.BaseUnitPrices is not decimal commercialUnit
            || commercialUnit < 0m || receipt.UnitCost != StockLedgerPrecision.Money(commercialUnit)
            || allocation.ReceiptCommercialUnitCost != StockLedgerPrecision.Money(commercialUnit)
            || allocation.ReceiptCommercialBaseAmount != StockLedgerPrecision.Money(receipt.BaseQty * commercialUnit))
            return null;

        var invoiceKey = new StockReplayEventKey(invoice.DocDate, StockReplayEventKey.OrdinaryClass,
            checked(watermark + 1), "PURCHASE_INVOICE", 0);
        if (await PurchaseReplayChronologyGuard.HasLaterCanceledSaleAsync(db, company, branch, epochId,
                invoiceKey.EffectiveAt, invoiceKey.OriginalPostingSequence, [item], ct))
            return null;

        var fifo = await StockReplayFifoActiveLayerReader.ReadAsync(db, company, branch, item, ct);
        if (fifo.CurrentQuantity != state.OnHandBaseQty || fifo.CurrentValue != state.InventoryValue
            || balances[0].StdQty != fifo.CurrentQuantity)
            return null;
        var grLayer = fifo.Layers.SingleOrDefault(l => l.OriginFactId == receipt.Id);
        if (grLayer is null || grLayer.ReceiptKey is not { } grKey || grKey.CompareTo(invoiceKey) >= 0)
            return null;
        if (fifo.ActiveConsumptions.Any(c => c.LayerId == grLayer.LayerId && c.IssueKey.CompareTo(invoiceKey) <= 0)
            || !fifo.ActiveConsumptions.Any(c => c.LayerId == grLayer.LayerId))
            return null;

        var desiredLayerValue = StockLedgerPrecision.Money(
            grLayer.OriginalValue + grLayer.AccumulatedAdjustment + adjustment.TotalAdjustmentAmount);
        if (desiredLayerValue < 0m)
            return null;

        var projection = StockReplayFifoTailProjector.RevalueLayer(fifo, grLayer.LayerId, desiredLayerValue);
        var changedIssues = projection.Issues.Where(i =>
            !i.IsCandidate
            && i.Value != StockLedgerPrecision.Money(i.PreviousConsumptions.Sum(c => c.Value))).ToArray();
        if (changedIssues.Length is 0 or > StockReplayInvoiceIssueAudit.MaxIssueCount
            || changedIssues.Any(i => i.Key.CompareTo(invoiceKey) <= 0
                || i.Key.EffectiveAt <= invoice.DocDate
                || i.Key.EffectiveAt.Year != invoice.DocDate.Year
                || i.Key.EffectiveAt.Month != invoice.DocDate.Month
                || !i.DepletesPool))
            return null;

        var lastDate = fifo.Layers.Where(l => l.ReceiptKey is not null).Select(l => l.ReceiptKey!.Value.EffectiveAt.Date)
            .Concat(fifo.ActiveConsumptions.Select(c => c.IssueKey.EffectiveAt.Date))
            .Append(invoice.DocDate.Date).Max();
        var policies = await db.StockCostPolicyRevisions.AsNoTracking().Where(p => p.CompanyCode == company
            && p.BranchCode == branch && p.Status == StockCostPolicyStatuses.Active
            && p.EffectiveFrom <= invoice.DocDate.Date && (p.EffectiveTo == null || p.EffectiveTo > invoice.DocDate.Date))
            .Select(p => new { p.Id, p.CostMethod, p.EffectiveFrom, p.EffectiveTo, p.Status }).ToArrayAsync(ct);
        if (policies.Length != 1 || policies[0].CostMethod != StockCostMethods.Fifo
            || policies[0].EffectiveTo is DateTime end && end.Date <= lastDate
            || await db.StockCostPolicyRevisions.AsNoTracking().AnyAsync(p => p.CompanyCode == company
                && p.BranchCode == branch && p.Status == StockCostPolicyStatuses.Active && p.Id != policies[0].Id
                && p.EffectiveFrom <= lastDate && (p.EffectiveTo == null || p.EffectiveTo > invoice.DocDate.Date), ct))
            return null;

        var ppvIds = await LoadFifoReceiptPpvFactIdsAsync(db, receipt.Id, ct);
        if (await IvInventoryPostingService.CheckFifoPurchaseReplayTailAsync(
                db, item, fifo, projection, grKey, ppvIds, ct) is not null)
            return null;

        var tailProof = await ProveFifoPurchaseTailAsync(db, company, branch, item, epochId,
            invoice.DocNo, line.PoNo!, line.PoRelNo!.Value, line.PoLineNo!.Value,
            PoOrderCalc.RoundQty(line.Qty), fifo, projection, grKey, ct, invoicePosted: false);
        if (tailProof is null)
            return null;

        var fifoReplay = new CdnFifoIssueReplay(
            balances[0].Id, balances[0].StdQty, receipt.Id, fifo, projection,
            tailProof.EvidenceHash, tailProof.GoodsReceipts, tailProof.Sales, tailProof.Deliveries);
        var fingerprint = StockPostingFingerprint.Create(new { Kind = "PI_FIFO_ISSUE_REPLAY" }, new
        {
            invoice.DocNo, invoice.DocDate, invoice.RowVersion, invoice.CostingRevision,
            invoice.Currency, invoice.CurrRate, line.Line, line.ICode, line.Qty, line.UnitPrice,
            line.SellingUom, line.StdUom, line.StdQty, line.NetAmount, line.PoNo, line.PoRelNo,
            line.PoLineNo, epochId, watermark,
            State = new
            {
                state.Id, state.OnHandBaseQty, state.InventoryValue,
                state.LastValuationFactId, state.LastPostingSequence, state.RowVersion
            },
            policies, order, orderLine, balances, receipt, receiptHistory, adjustment,
            fifo.SnapshotHash, tailProof.EvidenceHash, projection.FinalQuantity, projection.FinalValue
        }).SourceSnapshotHash;

        return new(fingerprint, epochId, watermark, item, line.PoNo.Trim(),
            line.PoRelNo.Value, line.PoLineNo.Value, receipt.Id, receipt.BaseUom,
            adjustment, IssueReplay: null, FifoReplay: fifoReplay);
    }

    private async Task<InvoiceIssueRemovalPlan?> PlanFifoInvoiceRollbackAsync(
        AppDbContext db, PoInvoice invoice, PoInvoiceDetail line, string item,
        StockPosting root, object snapshot, PurchaseCostAdjustment adjustment,
        PurchaseReceiptCostSettlement settlement, long factId, CancellationToken ct)
    {
        var company = invoice.CompanyCode;
        var branch = invoice.BranchCode;
        if (adjustment.AdjustmentType != "PURCHASE_PRICE_VARIANCE"
            || adjustment.ConsumedVarianceAmount != 0m
            || adjustment.InventoryAdjustmentAmount != adjustment.TotalAdjustmentAmount
            || adjustment.ItemCode != item || adjustment.PoNo != line.PoNo
            || adjustment.PoRelNo != line.PoRelNo || adjustment.PoLineNo != line.PoLineNo
            || settlement.SettledBaseQty != line.StdQty)
            return null;

        var priorFact = await db.StockValuationFacts.AsNoTracking()
            .SingleOrDefaultAsync(f => f.Id == factId, ct);
        if (priorFact is null || priorFact.StockPostingId != root.Id
            || priorFact.CompanyCode != company || priorFact.BranchCode != branch
            || priorFact.LedgerEpochId != root.LedgerEpochId || priorFact.ItemCode != item
            || priorFact.CostMethod != StockCostMethods.Fifo
            || priorFact.ValuationSource != StockValuationSources.PurchasePriceVariance
            || priorFact.ValuationStatus != StockValuationStatuses.Valued
            || priorFact.ReversesValuationFactId is not null
            || priorFact.OriginalValuationFactId != settlement.ReceiptValuationFactId
            || priorFact.SignedValue != adjustment.InventoryAdjustmentAmount
            || await db.StockValuationFacts.AsNoTracking().AnyAsync(f => f.ReversesValuationFactId == factId, ct))
            return null;

        var epochs = await db.StockLedgerEpochs.AsNoTracking().Where(e => e.CompanyCode == company
            && e.BranchCode == branch && e.Status == StockLedgerEpochStatuses.Active && e.Version == 2)
            .ToArrayAsync(ct);
        if (epochs.Length != 1 || epochs[0].Id != root.LedgerEpochId
            || await _costMethods.ResolveAsync(db, company, branch, root.EffectiveAt, ct) != StockCostMethods.Fifo)
            return null;
        var watermark = await db.StockPostingBranchSequences.AsNoTracking().Where(s =>
            s.CompanyCode == company && s.BranchCode == branch)
            .Select(s => (long?)s.LastSequence).SingleOrDefaultAsync(ct) ?? 0;
        var latest = await db.StockPostings.AsNoTracking().Where(p => p.CompanyCode == company
            && p.BranchCode == branch && p.SealedAtUtc != null)
            .MaxAsync(p => (long?)p.PostingSequence, ct) ?? 0;
        if (watermark < latest || watermark == long.MaxValue)
            return null;
        var state = await db.StockCostStates.AsNoTracking().Where(s => s.CompanyCode == company
            && s.BranchCode == branch && s.ItemCode == item).ToArrayAsync(ct);
        if (state.Length != 1 || state[0].CostMethod != StockCostMethods.Fifo)
            return null;
        var balances = await db.IvBalLocs.AsNoTracking().Where(b => b.CompanyCode == company
            && b.BranchCode == branch && b.ICode == item)
            .OrderBy(b => b.Id).Select(b => new { b.Id, b.StdQty, b.RowVersion }).ToArrayAsync(ct);
        var order = await db.PoOrders.AsNoTracking().Where(p => p.CompanyCode == company
            && p.BranchCode == branch && p.PoNo == line.PoNo && p.PoRelNo == line.PoRelNo)
            .Select(p => new { p.RowVersion, p.Status }).SingleOrDefaultAsync(ct);
        var orderLine = await db.PoOrderDetails.AsNoTracking().Where(p => p.CompanyCode == company
            && p.BranchCode == branch && p.PoNo == line.PoNo && p.PoRelNo == line.PoRelNo
            && p.Line == line.PoLineNo).Select(p => new { p.ICode, p.PurchaseUom, p.RecvQty, p.ReturnQty, p.InvoicedQty })
            .SingleOrDefaultAsync(ct);
        if (balances.Length != 1 || order is null || orderLine is null || orderLine.ICode != item)
            return null;

        var invoiceKey = new StockReplayEventKey(root.EffectiveAt, StockReplayEventKey.OrdinaryClass,
            root.PostingSequence, $"V{factId:D20}", 0);
        if (await PurchaseReplayChronologyGuard.HasLaterCanceledSaleAsync(db, company, branch, root.LedgerEpochId,
                root.EffectiveAt, root.PostingSequence, [item], ct))
            return null;

        var fifo = await StockReplayFifoActiveLayerReader.ReadAsync(db, company, branch, item, ct);
        if (fifo.CurrentQuantity != state[0].OnHandBaseQty || fifo.CurrentValue != state[0].InventoryValue
            || balances[0].StdQty != fifo.CurrentQuantity)
            return null;
        var grLayer = fifo.Layers.SingleOrDefault(l => l.OriginFactId == settlement.ReceiptValuationFactId);
        if (grLayer is null || grLayer.ReceiptKey is not { } grKey || grKey.CompareTo(invoiceKey) >= 0)
            return null;
        if (fifo.ActiveConsumptions.Any(c => c.LayerId == grLayer.LayerId && c.IssueKey.CompareTo(invoiceKey) <= 0)
            || !fifo.ActiveConsumptions.Any(c => c.LayerId == grLayer.LayerId))
            return null;

        var desiredLayerValue = StockLedgerPrecision.Money(
            grLayer.OriginalValue + grLayer.AccumulatedAdjustment - adjustment.InventoryAdjustmentAmount);
        if (desiredLayerValue < 0m)
            return null;

        var projection = StockReplayFifoTailProjector.RevalueLayer(fifo, grLayer.LayerId, desiredLayerValue);
        var changedIssues = projection.Issues.Where(i =>
            !i.IsCandidate
            && i.Value != StockLedgerPrecision.Money(i.PreviousConsumptions.Sum(c => c.Value))).ToArray();
        if (changedIssues.Length is 0 or > StockReplayInvoiceIssueAudit.MaxIssueCount
            || changedIssues.Any(i => i.Key.CompareTo(invoiceKey) <= 0
                || i.Key.EffectiveAt < root.EffectiveAt
                || i.Key.EffectiveAt.Year != root.EffectiveAt.Year
                || i.Key.EffectiveAt.Month != root.EffectiveAt.Month
                || !i.DepletesPool))
            return null;

        var lastDate = fifo.Layers.Where(l => l.ReceiptKey is not null).Select(l => l.ReceiptKey!.Value.EffectiveAt.Date)
            .Concat(fifo.ActiveConsumptions.Select(c => c.IssueKey.EffectiveAt.Date))
            .Append(root.EffectiveAt.Date).Max();
        var policies = await db.StockCostPolicyRevisions.AsNoTracking().Where(p => p.CompanyCode == company
            && p.BranchCode == branch && p.Status == StockCostPolicyStatuses.Active
            && p.EffectiveFrom <= root.EffectiveAt.Date && (p.EffectiveTo == null || p.EffectiveTo > root.EffectiveAt.Date))
            .Select(p => new { p.Id, p.CostMethod, p.EffectiveFrom, p.EffectiveTo, p.Status }).ToArrayAsync(ct);
        if (policies.Length != 1 || policies[0].CostMethod != StockCostMethods.Fifo
            || policies[0].EffectiveTo is DateTime end && end.Date <= lastDate
            || await db.StockCostPolicyRevisions.AsNoTracking().AnyAsync(p => p.CompanyCode == company
                && p.BranchCode == branch && p.Status == StockCostPolicyStatuses.Active && p.Id != policies[0].Id
                && p.EffectiveFrom <= lastDate && (p.EffectiveTo == null || p.EffectiveTo > root.EffectiveAt.Date), ct))
            return null;

        var ppvIds = await LoadFifoReceiptPpvFactIdsAsync(db, settlement.ReceiptValuationFactId, ct);
        if (await IvInventoryPostingService.CheckFifoPurchaseReplayTailAsync(
                db, item, fifo, projection, grKey, ppvIds, ct) is not null)
            return null;

        var tailProof = await ProveFifoPurchaseTailAsync(db, company, branch, item, root.LedgerEpochId,
            invoice.DocNo, line.PoNo!, line.PoRelNo!.Value, line.PoLineNo!.Value,
            PoOrderCalc.RoundQty(line.Qty), fifo, projection, grKey, ct, invoicePosted: true);
        if (tailProof is null)
            return null;

        var fifoReplay = new CdnFifoIssueReplay(
            balances[0].Id, balances[0].StdQty, settlement.ReceiptValuationFactId, fifo, projection,
            tailProof.EvidenceHash, tailProof.GoodsReceipts, tailProof.Sales, tailProof.Deliveries);
        var fingerprint = StockPostingFingerprint.Create(new { Kind = "PI_FIFO_ISSUE_REMOVAL" }, new
        {
            invoice.DocNo, invoice.DocDate, invoice.RowVersion, invoice.CostingRevision, snapshot,
            Root = new { root.Id, root.PostingSequence, root.RequestFingerprint, root.SourceSnapshotHash, root.LedgerEpochId },
            Adjustment = new { adjustment.Id, adjustment.InventoryAdjustmentAmount, adjustment.TotalAdjustmentAmount, adjustment.InventoryAdjustmentFactId },
            settlement = settlement.Id, policies, order, orderLine, balances, watermark,
            State = new
            {
                state[0].Id, state[0].OnHandBaseQty, state[0].InventoryValue,
                state[0].LastValuationFactId, state[0].LastPostingSequence, state[0].RowVersion
            },
            fifo.SnapshotHash, tailProof.EvidenceHash, projection.FinalQuantity, projection.FinalValue
        }).SourceSnapshotHash;

        return new(fingerprint, root.LedgerEpochId, watermark, line.PoNo.Trim(), line.PoRelNo.Value,
            line.PoLineNo.Value, root.Id, factId, IssueReplay: null, FifoReplay: fifoReplay,
            OriginalInventoryAmount: adjustment.InventoryAdjustmentAmount);
    }

    private static async Task<long[]> LoadFifoReceiptPpvFactIdsAsync(
        AppDbContext db, long receiptFactId, CancellationToken ct)
    {
        var primaries = await db.StockValuationFacts.AsNoTracking()
            .Where(f => f.OriginalValuationFactId == receiptFactId
                && f.ReversesValuationFactId == null
                && f.InventoryHistoryId == null
                && f.CostMethod == StockCostMethods.Fifo
                && f.ValuationSource == StockValuationSources.PurchasePriceVariance)
            .Select(f => f.Id).ToArrayAsync(ct);
        var reversals = primaries.Length == 0
            ? Array.Empty<long>()
            : await db.StockValuationFacts.AsNoTracking()
                .Where(f => f.ReversesValuationFactId.HasValue && primaries.Contains(f.ReversesValuationFactId.Value))
                .Select(f => f.Id).ToArrayAsync(ct);
        return primaries.Concat(reversals).ToArray();
    }
}
