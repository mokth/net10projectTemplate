using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Sales;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.StockLedger;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Inventory;

public sealed partial class IvInventoryPostingService
{
    /// <summary>
    /// Handles only one approved MR line whose later WAC descendants are
    /// ordinary Inventory MR/MI in the same open month. Everything else retains
    /// the existing chronology guard until its dependent corrections exist.
    /// </summary>
    private async Task<IvInventoryPostingBatchResult?> TryPostBackdatedWacMrAsync(
        string companyCode, string branchCode, int batchNo,
        CancellationToken cancellationToken)
    {
        await using var read = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await read.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo, cancellationToken);
        if (batch is null || batch.TrxType != IvTrxTypes.MiscellaneousReceipt
            || batch.BatchStatus != IvBatchStatuses.New)
            return null;
        var details = await read.IvTrxBatchDetails.AsNoTracking()
            .Where(d => d.BatchId == batch.Id).ToArrayAsync(cancellationToken);
        if (details.Length != 1 || string.IsNullOrWhiteSpace(details[0].ICode))
            return null;
        var itemCode = details[0].ICode!;
        var hasLaterValue = await read.StockValuationFacts.AsNoTracking()
            .AnyAsync(f => f.CompanyCode == companyCode
                && f.BranchCode == branchCode && f.ItemCode == itemCode
                && f.EffectiveAt > batch.TrxDtTime
                && f.StockPosting!.SealedAtUtc != null, cancellationToken);
        var hasLaterCount = !hasLaterValue && await read.StockCountReplayGenerations.AsNoTracking()
            .AnyAsync(g => g.CompanyCode == companyCode && g.BranchCode == branchCode
                && g.EffectiveAt > batch.TrxDtTime
                && read.IvStockCountLines.Any(l => l.Id == g.StockCountLineId
                    && l.ICode == itemCode), cancellationToken);
        if (!hasLaterValue && !hasLaterCount)
            return null;
        var method = await read.StockCostStates.AsNoTracking()
            .Where(s => s.CompanyCode == companyCode
                && s.BranchCode == branchCode && s.ItemCode == itemCode)
            .Select(s => s.CostMethod).SingleOrDefaultAsync(cancellationToken);
        if (method != StockCostMethods.MovingAverage)
            return null;
        var saleCycle = await ReadReversedSaleCycleAsync(read, companyCode, branchCode, batch, itemCode, cancellationToken);
        var canReplaySaleCycle = saleCycle is { RootRole: "REVERSAL", ActiveRootId: not null }
            or { RootRole: "PRIMARY", ActiveRootId: null };
        if (await HasUnresolvedReversedSaleValueAsync(read, companyCode, branchCode,
                [itemCode], batch.TrxDtTime, cancellationToken) && !canReplaySaleCycle)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This receipt has an existing reversed-sale cost correction that needs replay.");
        if (await IvPeriodCloseGuard.EnsureOpenAsync(read, companyCode,
                branchCode, batch.TrxDtTime, cancellationToken) is string closed)
            return IvInventoryPostingBatchResult.Fail(batchNo, closed);
        if (FuturePostDateError(batch) is string future)
            return IvInventoryPostingBatchResult.Fail(batchNo, future);

        var detail = details[0];
        var pileId = await StockReplayInventoryReceiptPileLocator.FindUniqueAsync(
            read, companyCode, branchCode, detail, cancellationToken);
        if (pileId is not > 0)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "Backdated WAC MR needs one existing destination pile.");
        var authority = await StockReplayFifoMrReceiptAuthorityReader.ReadAsync(
            read, companyCode, branchCode, batchNo, pileId.Value, cancellationToken,
            allowExistingLot: true);
        if (saleCycle is not null && (authority.BalLocId != saleCycle.ReceiptBalanceId
            || authority.Quantity != saleCycle.ReceiptQuantity || authority.UnitCost != saleCycle.ReceiptUnitCost
            || authority.Value != saleCycle.ReceiptValue))
            return IvInventoryPostingBatchResult.Fail(batchNo, "The receipt quantity or cost changed after its rollback.");
        var physical = await StockReplayInventoryCandidatePlanner.BuildSingleAsync(
            read, companyCode, branchCode, authority.BalLocId,
            authority.EffectiveAt, authority.Quantity, cancellationToken);
        if (!hasLaterValue && !physical.LaterEvents.Any(e => e.EventId < 0))
            return null;
        var candidate = physical.Candidate;
        var key = candidate.Key;
        var reversedIssuePlan = physical.LaterEvents.Count == 0
            ? await PlanIsolatedWacReversedIssueAsync(read, companyCode, branchCode,
                batch, [itemCode], rollback: false, cancellationToken, requireTransaction: false)
            : null;
        if (reversedIssuePlan is { IsCostNeutral: true, IssueDeltaId: null })
            reversedIssuePlan = null;
        var receiptEvent = new StockReplayWacEvent(candidate.EventId, key, 0m, 0m,
            authority.Quantity, authority.Value);
        if (saleCycle is not null && reversedIssuePlan is not null)
            return IvInventoryPostingBatchResult.Fail(batchNo, "The receipt has multiple reversed-cost dependencies.");
        var purchaseVarianceFactId = saleCycle is null && reversedIssuePlan is null
            ? await FindLaterPurchaseVarianceFactAsync(read, companyCode, branchCode, itemCode, physical.LaterEvents, cancellationToken)
            : null;
        var financial = saleCycle is not null && canReplaySaleCycle
            ? await StockReplayWacInsertionPlanner.BuildForReversedSaleAsync(
                read, companyCode, branchCode, itemCode, physical, receiptEvent, saleCycle, cancellationToken)
            : reversedIssuePlan is { IssueDeltaId: not null, ReversalDeltaId: not null }
            ? await StockReplayWacInsertionPlanner.BuildForReversedIssueAsync(
                read, companyCode, branchCode, itemCode, physical, receiptEvent, reversedIssuePlan, cancellationToken)
            : purchaseVarianceFactId is long purchaseFactId
            ? await StockReplayWacInsertionPlanner.BuildForPurchaseVarianceAsync(
                read, companyCode, branchCode, itemCode, physical, receiptEvent, purchaseFactId, cancellationToken)
            : await StockReplayWacInsertionPlanner.BuildAsync(
                read, companyCode, branchCode, itemCode, physical, receiptEvent, cancellationToken);
        var hasReversedSale = await HasReversedSalesAfterAsync(read, companyCode, branchCode,
            [itemCode], batch.TrxDtTime, cancellationToken);
        var reversedSaleProof = hasReversedSale
            ? await ProveNeutralReversedSaleAsync(read, companyCode, branchCode, batch,
                NeutralSaleCandidate(financial), cancellationToken, allowCostCorrection: true, cycle: saleCycle)
            : null;
        if (hasReversedSale && reversedSaleProof is null)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This receipt has a later reversed sale that needs verified stock and cost replay.");
        if (reversedIssuePlan is not null && financial.Tail.LaterEvents.Count != 0)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "The reversed Production issue has additional valuation dependencies.");
        if (financial.Tail.LaterEvents.Count == 0
            && physical.LaterEvents.Count != 0)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "Backdated WAC MR has a later physical movement without valuation.");
        var productionPlan = await PlanWacProductionLeafAsync(read, companyCode, branchCode,
            financial.Tail.LaterEvents, financial.Projection.LaterSteps, batch.TrxDtTime, cancellationToken,
            insertingReceiptBatchId: batch.Id);
        var laterInvoice = await PlanLaterInvoiceAsync(read, companyCode, branchCode,
            itemCode, physical.LedgerEpochId, physical.BalLocId, batch.TrxDtTime,
            physical.LaterEvents, financial.Tail.LaterEvents, financial.Projection.LaterSteps,
            financial.Tail.CurrentQuantity, financial.Tail.CurrentValue, purchaseVarianceFactId, cancellationToken);
        if (laterInvoice.Error is not null)
            return IvInventoryPostingBatchResult.Fail(batchNo, laterInvoice.Error);
        if (laterInvoice.Plan is not null && (hasReversedSale || reversedIssuePlan is not null || productionPlan is not null))
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This receipt cannot yet replay a purchase invoice together with another dependent correction.");
        var countProof = saleCycle is null && reversedIssuePlan is null && !hasReversedSale
            && purchaseVarianceFactId is null && productionPlan is null && laterInvoice.Plan is null
            ? await PlanSingleCountReplayAsync(read, companyCode, branchCode, itemCode,
                physical.BalLocId, authority.Quantity, batch.TrxDtTime, physical.LaterEvents,
                financial.Tail.LaterEvents, financial.Projection.LaterSteps,
                financial.Tail.CurrentQuantity, financial.Tail.CurrentValue,
                financial.Projection.FinalQuantity, financial.Projection.FinalValue, null, true, cancellationToken)
            : null;
        var neutralSubcon = countProof is null && saleCycle is null && reversedIssuePlan is null
            && !hasReversedSale && purchaseVarianceFactId is null && productionPlan is null && laterInvoice.Plan is null
            ? await ProveNeutralSubconDispatchAsync(read, companyCode, branchCode, itemCode,
                physical.BalLocId, physical.LedgerEpochId, physical.LaterEvents,
                financial.Tail, financial.Projection.LaterSteps, cancellationToken)
            : null;
        if (countProof is null && financial.Tail.LaterEvents.Count > 0
            && await CheckSimpleWacTailAsync(read, InventoryTailForProvenInvoice(financial.Tail.LaterEvents, laterInvoice.Plan),
                batch.TrxDtTime, cancellationToken, laterInvoice.Plan?.Invoice,
                allowBoundedSales: true, allowBoundedProduction: productionPlan is not null,
                neutralSubconDispatch: neutralSubcon) is string unsupported)
            return IvInventoryPostingBatchResult.Fail(batchNo, unsupported);

        if (neutralSubcon is not null && TestHookAfterNeutralSubconPlan is { } afterNeutralPlan)
            await afterNeutralPlan(false);
        await using var write = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await write.Database.BeginTransactionAsync(cancellationToken);
        await new BranchStockTransactionLock().AcquireAsync(write,
            companyCode, branchCode, cancellationToken);
        if (countProof is not null)
        {
            if (!await LockCountReplaySourceAsync(write, companyCode, branchCode, countProof, cancellationToken))
                return IvInventoryPostingBatchResult.Fail(batchNo, "The stock count is busy. Retry posting.");
            var lockedCount = await PlanSingleCountReplayAsync(write, companyCode, branchCode, itemCode,
                physical.BalLocId, authority.Quantity, batch.TrxDtTime, physical.LaterEvents,
                financial.Tail.LaterEvents, financial.Projection.LaterSteps,
                financial.Tail.CurrentQuantity, financial.Tail.CurrentValue,
                financial.Projection.FinalQuantity, financial.Projection.FinalValue, null, true, cancellationToken);
            if (lockedCount?.Fingerprint != countProof.Fingerprint)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The stock count changed. Retry posting.");
        }
        // Draft edits lock the batch without taking the branch lock. Keep the
        // same batch lock through proof, source write and seal so an edit
        // cannot replace the approved line after it has been validated.
        var lockedBatch = await _posting.LockBatchForUpdateAsync(
            write, companyCode, branchCode, batchNo, cancellationToken);
        if (lockedBatch is null || lockedBatch.Id != batch.Id
            || lockedBatch.TrxType != IvTrxTypes.MiscellaneousReceipt
            || lockedBatch.BatchStatus != IvBatchStatuses.New)
            return IvInventoryPostingBatchResult.Fail(batchNo, "The receipt changed. Retry posting.");
        var lockedSaleCycle = await ReadReversedSaleCycleAsync(write, companyCode, branchCode, lockedBatch, itemCode, cancellationToken);
        if (saleCycle?.Fingerprint != lockedSaleCycle?.Fingerprint)
            return IvInventoryPostingBatchResult.Fail(batchNo, "The reversed-sale correction changed. Retry posting.");
        var canReplayLockedSaleCycle = lockedSaleCycle is { RootRole: "REVERSAL", ActiveRootId: not null }
            or { RootRole: "PRIMARY", ActiveRootId: null };
        if (lockedSaleCycle is not null)
        {
            var lockedAuthority = await StockReplayFifoMrReceiptAuthorityReader.ReadAsync(
                write, companyCode, branchCode, batchNo, physical.BalLocId, cancellationToken, allowExistingLot: true);
            if (lockedAuthority.Quantity != lockedSaleCycle.ReceiptQuantity
                || lockedAuthority.UnitCost != lockedSaleCycle.ReceiptUnitCost || lockedAuthority.Value != lockedSaleCycle.ReceiptValue)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The receipt quantity or cost changed after its rollback.");
        }
        if (await HasUnresolvedReversedSaleValueAsync(write, companyCode, branchCode,
                [itemCode], batch.TrxDtTime, cancellationToken) && !canReplayLockedSaleCycle)
            return IvInventoryPostingBatchResult.Fail(batchNo, "The reversed-sale cost changed. Retry posting after reconciliation.");
        if (await HasReversedSalesAfterAsync(write, companyCode, branchCode, [itemCode],
                batch.TrxDtTime, cancellationToken) != hasReversedSale
            || hasReversedSale && reversedSaleProof != await ProveNeutralReversedSaleAsync(
                write, companyCode, branchCode, lockedBatch, NeutralSaleCandidate(financial),
                cancellationToken, lockSalesEvidence: true, allowCostCorrection: true, cycle: lockedSaleCycle))
            return IvInventoryPostingBatchResult.Fail(batchNo, "The reversed sale changed. Retry posting.");
        if (reversedIssuePlan is not null)
        {
            var lockedPlan = await PlanIsolatedWacReversedIssueAsync(write, companyCode, branchCode,
                lockedBatch, [itemCode], rollback: false, cancellationToken);
            if (lockedPlan != reversedIssuePlan)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The reversed Production issue changed. Retry posting.");
        }
        else if (await RejectReversedProductionReceiptAsync(write, companyCode, branchCode,
                batchNo, IvTrxTypes.MiscellaneousReceipt, rollback: false, cancellationToken,
                allowProvenReversedSale: reversedSaleProof is not null) is { } reversedProduction)
            return reversedProduction;
        await RecheckWacProductionLeafAsync(write, companyCode, branchCode,
            financial.Tail.LaterEvents, financial.Projection.LaterSteps, batch.TrxDtTime, productionPlan, cancellationToken,
            insertingReceiptBatchId: batch.Id);
        var lockedLaterInvoice = await PlanLaterInvoiceAsync(write, companyCode, branchCode,
            itemCode, physical.LedgerEpochId, physical.BalLocId, batch.TrxDtTime,
            physical.LaterEvents, financial.Tail.LaterEvents, financial.Projection.LaterSteps,
            financial.Tail.CurrentQuantity, financial.Tail.CurrentValue, purchaseVarianceFactId, cancellationToken,
            lockEvidence: true, expectedInvoiceNo: laterInvoice.Plan?.Invoice.DocNo);
        if (lockedLaterInvoice.Error is not null || lockedLaterInvoice.Plan?.Fingerprint != laterInvoice.Plan?.Fingerprint)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                lockedLaterInvoice.Error ?? "The later purchase invoice changed. Retry posting.");
        if (neutralSubcon is not null)
        {
            if (!await LockNeutralSubconDispatchAsync(write, companyCode, branchCode, itemCode, neutralSubcon, cancellationToken)
                || neutralSubcon != await ProveNeutralSubconDispatchAsync(write, companyCode, branchCode, itemCode,
                    physical.BalLocId, physical.LedgerEpochId, physical.LaterEvents,
                    financial.Tail, financial.Projection.LaterSteps, cancellationToken))
                return IvInventoryPostingBatchResult.Fail(batchNo, "The later subcontract dispatch changed or is busy. Retry posting.");
        }
        if (countProof is null && financial.Tail.LaterEvents.Count > 0
            && await CheckSimpleWacTailAsync(write, InventoryTailForProvenInvoice(financial.Tail.LaterEvents, lockedLaterInvoice.Plan),
                batch.TrxDtTime, cancellationToken, lockedLaterInvoice.Plan?.Invoice,
                allowBoundedSales: true, allowBoundedProduction: productionPlan is not null,
                neutralSubconDispatch: neutralSubcon) is string changedTail)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvInventoryPostingBatchResult.Fail(batchNo, changedTail);
        }
        var ledger = await BeginStandaloneLedgerAsync(write, companyCode,
            branchCode, batchNo, reversal: false, cancellationToken);
        await using var postingScope = new StockPostingAbortScope(
            _coordinator, ledger.Context);
        if (ledger.Fail is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return ledger.Fail;
        }
        if (ledger.Context is null)
            throw new StockLedgerException(new(
                StockLedgerErrorCodes.LedgerDisabled,
                "Backdated WAC replay requires an active V2 posting root."));
        var purchasePermit = PreparePurchaseVarianceWrite(ledger.Context, lockedLaterInvoice.Plan,
            financial.PlanHash, physical.BranchWatermark, financial.Tail.LaterEvents, financial.Projection.LaterSteps);
        var countPermit = countProof is null ? null : await StockReplayPhysicalPlanner
            .PrepareCountCorrectionsWithinRootAsync(ledger.Context, physical, cancellationToken);
        var required = await StockReplayWacMrRootWriter.InsertAsync(
            ledger.Context, financial, batchNo, cancellationToken, purchasePermit: purchasePermit,
            countPermit: countPermit, allowProductionReturn: productionPlan?.TerminalReturn is not null);
        if (saleCycle is { RootRole: "REVERSAL", ActiveRootId: not null } && reversedSaleProof is not null)
            await AppendReversedSaleUndoAsync(ledger.Context, saleCycle, reversedSaleProof, financial, cancellationToken);
        else if (reversedSaleProof is { } saleCorrection
            && saleCorrection.OriginalCost != saleCorrection.ProjectedCost)
            await AppendReversedSaleCorrectionAsync(ledger.Context, saleCorrection, financial, cancellationToken);
        var fgRequired = await ApplyWacProductionLeafAsync(ledger.Context, productionPlan, financial.PlanHash,
            physical.BranchWatermark, financial.Tail.LaterEvents, cancellationToken);
        if (reversedIssuePlan is { IsCostNeutral: false })
            await AppendWacReversedIssueCorrectionAsync(ledger.Context, reversedIssuePlan,
                financial.PlanHash, physical.BranchWatermark, cancellationToken);
        await _coordinator!.CompleteReplayInTransactionAsync(
            ledger.Context, required.Concat(fgRequired).Distinct().ToArray(), cancellationToken);
        postingScope.MarkCompleted();
        await tx.CommitAsync(cancellationToken);
        var operation = await write.IvTrxBatches.AsNoTracking()
            .Where(b => b.Id == authority.BatchId)
            .Select(b => b.PostingOperationId)
            .SingleAsync(cancellationToken);
        return IvInventoryPostingBatchResult.Ok(batchNo,
            operation ?? Guid.Empty);
    }

    private async Task<IvInventoryPostingBatchResult?> TryPostBackdatedWacGrAsync(
        string companyCode, string branchCode, string userId, int batchNo,
        CancellationToken cancellationToken)
    {
        await using var read = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await read.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo, cancellationToken);
        if (batch is null || batch.TrxType != IvTrxTypes.GoodsReceive
            || batch.BatchStatus != IvBatchStatuses.New)
            return null;
        var details = await read.IvTrxBatchDetails.AsNoTracking()
            .Where(d => d.BatchId == batch.Id).ToArrayAsync(cancellationToken);
        if (details.Length != 1 || string.IsNullOrWhiteSpace(details[0].ICode))
            return null;
        var itemCode = details[0].ICode!;
        var method = await read.StockCostStates.AsNoTracking()
            .Where(s => s.CompanyCode == companyCode
                && s.BranchCode == branchCode && s.ItemCode == itemCode)
            .Select(s => s.CostMethod).SingleOrDefaultAsync(cancellationToken);
        if (method != StockCostMethods.MovingAverage)
            return null;
        if (await HasUnresolvedReversedSaleValueAsync(read, companyCode, branchCode,
                [itemCode], batch.TrxDtTime, cancellationToken))
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This goods receipt has an existing reversed-sale cost correction that needs replay.");
        if (await IvPeriodCloseGuard.EnsureOpenAsync(read, companyCode,
                branchCode, batch.TrxDtTime, cancellationToken) is string closed)
            return IvInventoryPostingBatchResult.Fail(batchNo, closed);
        if (FuturePostDateError(batch) is string future)
            return IvInventoryPostingBatchResult.Fail(batchNo, future);
        var pileId = await StockReplayInventoryReceiptPileLocator.FindUniqueAsync(
            read, companyCode, branchCode, details[0], cancellationToken);
        var hasReversedSale = await HasReversedSalesAfterAsync(read, companyCode, branchCode, [itemCode],
            batch.TrxDtTime, cancellationToken);
        if (pileId is not > 0)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "Backdated WAC GR needs one existing destination pile.");
        var authority = await StockReplayGrReceiptAuthorityReader.ReadAsync(
            read, companyCode, branchCode, batchNo, pileId.Value,
            cancellationToken, allowInvoiced: true);
        var invoiceCheck = await LoadSingleGrReplayInvoiceAsync(read, companyCode,
            branchCode, details[0].PoNo, details[0].PoRelNo,
            details[0].PoLineNo, itemCode, batch.TrxDtTime,
            cancellationToken, allowPostedCreditNote: true);
        if (invoiceCheck.Error is not null)
            return IvInventoryPostingBatchResult.Fail(batchNo, invoiceCheck.Error);
        var replayInvoice = invoiceCheck.Invoice;
        if (hasReversedSale && replayInvoice is not null)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This goods receipt cannot yet replay both a reversed sale and a purchase invoice settlement.");
        var physical = await StockReplayInventoryCandidatePlanner.BuildSingleAsync(
            read, companyCode, branchCode, authority.BalLocId,
            authority.EffectiveAt, authority.Quantity, cancellationToken);
        var candidate = physical.Candidate;
        var reversedIssuePlan = physical.LaterEvents.Count == 0
            ? await PlanIsolatedWacReversedIssueAsync(read, companyCode, branchCode,
                batch, [itemCode], rollback: false, cancellationToken, requireTransaction: false)
            : null;
        if (reversedIssuePlan is { IsCostNeutral: true, IssueDeltaId: null })
            reversedIssuePlan = null;
        var receiptEvent = new StockReplayWacEvent(candidate.EventId, candidate.Key, 0m, 0m,
            authority.Quantity, authority.Value);
        var financial = reversedIssuePlan is { IssueDeltaId: not null, ReversalDeltaId: not null }
            ? await StockReplayWacInsertionPlanner.BuildForReversedIssueAsync(
                read, companyCode, branchCode, itemCode, physical, receiptEvent, reversedIssuePlan, cancellationToken)
            : await StockReplayWacInsertionPlanner.BuildAsync(
                read, companyCode, branchCode, itemCode, physical, receiptEvent, cancellationToken);
        var reversedSaleProof = hasReversedSale
            ? await ProveNeutralReversedSaleAsync(read, companyCode, branchCode, batch,
                NeutralSaleCandidate(financial), cancellationToken)
            : null;
        if (hasReversedSale && reversedSaleProof is null)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This goods receipt has a later reversed sale that needs verified stock and cost replay.");
        if (reversedIssuePlan is not null && financial.Tail.LaterEvents.Count != 0)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "The reversed Production issue has additional valuation dependencies.");
        if (reversedIssuePlan is not null && replayInvoice is not null)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This receipt cannot yet replay both a reversed Production issue and an invoice settlement.");
        if (financial.Tail.LaterEvents.Count == 0
            && physical.LaterEvents.Count != 0)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "Backdated WAC GR has a later physical movement without valuation.");
        var productionPlan = await PlanWacProductionLeafAsync(read, companyCode, branchCode,
            financial.Tail.LaterEvents, financial.Projection.LaterSteps, batch.TrxDtTime, cancellationToken,
            insertingReceiptBatchId: batch.Id);
        if (productionPlan is not null && replayInvoice is not null)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "Backdated GR cannot yet replay both a Production issue and an invoice settlement.");
        var countProof = reversedIssuePlan is null && !hasReversedSale
            && productionPlan is null && replayInvoice is null
            ? await PlanSingleCountReplayAsync(read, companyCode, branchCode, itemCode,
                physical.BalLocId, authority.Quantity, batch.TrxDtTime, physical.LaterEvents,
                financial.Tail.LaterEvents, financial.Projection.LaterSteps,
                financial.Tail.CurrentQuantity, financial.Tail.CurrentValue,
                financial.Projection.FinalQuantity, financial.Projection.FinalValue, null, true, cancellationToken)
            : null;
        var neutralSubcon = countProof is null && reversedIssuePlan is null && !hasReversedSale
            && productionPlan is null && replayInvoice is null
            ? await ProveNeutralSubconDispatchAsync(read, companyCode, branchCode, itemCode,
                physical.BalLocId, physical.LedgerEpochId, physical.LaterEvents,
                financial.Tail, financial.Projection.LaterSteps, cancellationToken)
            : null;
        if (neutralSubcon is not null && !await HasNoNeutralSubconGrPurchaseDependenciesAsync(
                read, companyCode, branchCode, details[0].PoNo, details[0].PoRelNo,
                details[0].PoLineNo, itemCode, cancellationToken))
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This goods receipt has purchase invoice or settlement dependencies that cannot cross a subcontract dispatch yet.");
        if (countProof is null && financial.Tail.LaterEvents.Count > 0
            && await CheckSimpleWacTailAsync(read, financial.Tail.LaterEvents,
                batch.TrxDtTime, cancellationToken,
                replayInvoice, allowBoundedSales: true,
                allowBoundedProduction: productionPlan is not null,
                neutralSubconDispatch: neutralSubcon) is string unsupported)
            return IvInventoryPostingBatchResult.Fail(batchNo, unsupported);

        if (neutralSubcon is not null && TestHookAfterNeutralSubconPlan is { } afterNeutralPlan)
            await afterNeutralPlan(false);
        await using var write = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await write.Database.BeginTransactionAsync(cancellationToken);
        await new BranchStockTransactionLock().AcquireAsync(write,
            companyCode, branchCode, cancellationToken);
        if (countProof is not null)
        {
            if (!await LockCountReplaySourceAsync(write, companyCode, branchCode, countProof, cancellationToken))
                return IvInventoryPostingBatchResult.Fail(batchNo, "The stock count is busy. Retry posting.");
            var lockedCount = await PlanSingleCountReplayAsync(write, companyCode, branchCode, itemCode,
                physical.BalLocId, authority.Quantity, batch.TrxDtTime, physical.LaterEvents,
                financial.Tail.LaterEvents, financial.Projection.LaterSteps,
                financial.Tail.CurrentQuantity, financial.Tail.CurrentValue,
                financial.Projection.FinalQuantity, financial.Projection.FinalValue, null, true, cancellationToken);
            if (lockedCount?.Fingerprint != countProof.Fingerprint)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The stock count changed. Retry posting.");
        }
        var lockedBatch = await _posting.LockBatchForUpdateAsync(
            write, companyCode, branchCode, batchNo, cancellationToken);
        if (lockedBatch is null || lockedBatch.Id != batch.Id
            || lockedBatch.TrxType != IvTrxTypes.GoodsReceive
            || lockedBatch.BatchStatus != IvBatchStatuses.New)
            return IvInventoryPostingBatchResult.Fail(batchNo, "The goods receipt changed. Retry posting.");
        if (await HasUnresolvedReversedSaleValueAsync(write, companyCode, branchCode,
                [itemCode], batch.TrxDtTime, cancellationToken))
            return IvInventoryPostingBatchResult.Fail(batchNo, "The reversed-sale cost changed. Retry posting after reconciliation.");
        if (await HasReversedSalesAfterAsync(write, companyCode, branchCode, [itemCode],
                batch.TrxDtTime, cancellationToken) != hasReversedSale
            || hasReversedSale && reversedSaleProof != await ProveNeutralReversedSaleAsync(
                write, companyCode, branchCode, lockedBatch, NeutralSaleCandidate(financial),
                cancellationToken, lockSalesEvidence: true))
            return IvInventoryPostingBatchResult.Fail(batchNo, "The reversed sale changed. Retry posting.");
        await RecheckWacProductionLeafAsync(write, companyCode, branchCode,
            financial.Tail.LaterEvents, financial.Projection.LaterSteps, batch.TrxDtTime, productionPlan, cancellationToken,
            insertingReceiptBatchId: batch.Id);
        var snapshot = await LoadGoodsReceiptSnapshotAsync(write, companyCode,
            branchCode, batchNo, IvTrxTypes.GoodsReceive, cancellationToken);
        if (snapshot.Error is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvInventoryPostingBatchResult.Fail(batchNo, snapshot.Error);
        }
        var locked = await LockGoodsReceiptPurchaseOrdersAsync(write,
            companyCode, branchCode, snapshot.Details!, cancellationToken);
        if (locked.Error is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvInventoryPostingBatchResult.Fail(batchNo, locked.Error);
        }
        var approvalError = await AssertNewGoodsReceiptPoApprovalAsync(
            write, companyCode, branchCode, locked.Orders!.Values, cancellationToken);
        if (approvalError is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvInventoryPostingBatchResult.Fail(batchNo, approvalError);
        }
        var lockedPoNo = snapshot.Details![0].PoNo?.Trim();
        var lockedPoLine = locked.Orders!.GetValueOrDefault(lockedPoNo ?? string.Empty)?
            .Details.SingleOrDefault(d =>
                d.Line == snapshot.Details[0].PoLineNo);
        if (lockedPoLine is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "The GR invoice quantity changed after replay planning.");
        }
        var poError = await ValidateGoodsReceiptPoQtyAsync(write, locked.Orders!,
            snapshot.Details!, +1, IvTrxTypes.GoodsReceive, cancellationToken);
        if (poError is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvInventoryPostingBatchResult.Fail(batchNo, poError);
        }
        if (reversedIssuePlan is not null)
        {
            var lockedPlan = await PlanIsolatedWacReversedIssueAsync(write, companyCode, branchCode,
                snapshot.Batch!, [itemCode], rollback: false, cancellationToken);
            if (lockedPlan != reversedIssuePlan)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The reversed Production issue changed. Retry posting.");
        }
        else if (await RejectReversedProductionReceiptAsync(write, companyCode, branchCode,
                batchNo, IvTrxTypes.GoodsReceive, rollback: false, cancellationToken,
                allowProvenReversedSale: reversedSaleProof is not null) is { } reversedProduction)
            return reversedProduction;
        var qaClaim = await _qaReceipt.ClaimGoodsReceiptAsync(
            write, companyCode, branchCode, IvTrxTypes.GoodsReceive,
            snapshot.Batch!, snapshot.Details!, cancellationToken);
        if (qaClaim is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvInventoryPostingBatchResult.Fail(batchNo, qaClaim);
        }
        var currentInvoice = await LoadSingleGrReplayInvoiceAsync(write,
            companyCode, branchCode, snapshot.Details![0].PoNo,
            snapshot.Details[0].PoRelNo, snapshot.Details[0].PoLineNo,
            itemCode, batch.TrxDtTime, cancellationToken,
            allowPostedCreditNote: true);
        if (currentInvoice.Error is not null
            || currentInvoice.Invoice?.DocNo != replayInvoice?.DocNo
            || currentInvoice.Invoice?.CostingRevision
                != replayInvoice?.CostingRevision)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvInventoryPostingBatchResult.Fail(batchNo,
                currentInvoice.Error ?? "The posted invoice changed after GR replay planning.");
        }
        if (neutralSubcon is not null && (
                !await HasNoNeutralSubconGrPurchaseDependenciesAsync(write, companyCode, branchCode,
                    snapshot.Details[0].PoNo, snapshot.Details[0].PoRelNo,
                    snapshot.Details[0].PoLineNo, itemCode, cancellationToken)
                || !await LockNeutralSubconDispatchAsync(write, companyCode, branchCode, itemCode, neutralSubcon, cancellationToken)
                || neutralSubcon != await ProveNeutralSubconDispatchAsync(write, companyCode, branchCode, itemCode,
                    physical.BalLocId, physical.LedgerEpochId, physical.LaterEvents,
                    financial.Tail, financial.Projection.LaterSteps, cancellationToken)))
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "The purchase or subcontract dispatch evidence changed or is busy. Retry posting.");
        if (countProof is null && financial.Tail.LaterEvents.Count > 0
            && await CheckSimpleWacTailAsync(write,
                financial.Tail.LaterEvents, batch.TrxDtTime,
                cancellationToken, replayInvoice,
                allowBoundedSales: true,
                allowBoundedProduction: productionPlan is not null,
                neutralSubconDispatch: neutralSubcon) is string changedTail)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvInventoryPostingBatchResult.Fail(batchNo, changedTail);
        }
        var ledger = await BeginStandaloneLedgerAsync(write, companyCode,
            branchCode, batchNo, reversal: false, cancellationToken);
        await using var postingScope = new StockPostingAbortScope(
            _coordinator, ledger.Context);
        if (ledger.Fail is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return ledger.Fail;
        }
        if (ledger.Context is null)
            throw new StockLedgerException(new(
                StockLedgerErrorCodes.LedgerDisabled,
                "Backdated WAC GR requires an active V2 posting root."));
        var countPermit = countProof is null ? null : await StockReplayPhysicalPlanner
            .PrepareCountCorrectionsWithinRootAsync(ledger.Context, physical, cancellationToken);
        var required = await StockReplayWacMrRootWriter.InsertAsync(
            ledger.Context, financial, batchNo, cancellationToken,
            goodsReceipt: true, allowInvoiced: replayInvoice is not null,
            countPermit: countPermit, allowProductionReturn: productionPlan?.TerminalReturn is not null);
        await ApplyGoodsReceiptPoQtyAsync(write, locked.Orders!,
            snapshot.Details!, +1, snapshot.Batch!.TrxDtTime, userId,
            cancellationToken);
        var fgRequired = await ApplyWacProductionLeafAsync(ledger.Context, productionPlan, financial.PlanHash,
            physical.BranchWatermark, financial.Tail.LaterEvents, cancellationToken);
        if (reversedIssuePlan is { IsCostNeutral: false })
            await AppendWacReversedIssueCorrectionAsync(ledger.Context, reversedIssuePlan,
                financial.PlanHash, physical.BranchWatermark, cancellationToken);
        if (replayInvoice is not null)
        {
            var remap = await new PurchaseReceiptCostSettlementService()
                .RemapValueNeutralInvoiceAsync(ledger.Context, replayInvoice,
                    _purchaseCostAdjustments!, cancellationToken,
                    allowPostedCreditNote: true,
                    replayPlanHash: financial.PlanHash,
                    replayBranchWatermark: physical.BranchWatermark);
            if (!remap.Succeeded)
                throw new StockLedgerException(new(
                    StockLedgerErrorCodes.ReversalDependency,
                    remap.Error ?? "The posted invoice could not be remapped."));
        }
        await _coordinator!.CompleteReplayInTransactionAsync(
            ledger.Context, required.Concat(fgRequired).Distinct().ToArray(), cancellationToken);
        postingScope.MarkCompleted();
        await tx.CommitAsync(cancellationToken);
        var operation = await write.IvTrxBatches.AsNoTracking()
            .Where(b => b.Id == authority.BatchId)
            .Select(b => b.PostingOperationId)
            .SingleAsync(cancellationToken);
        return IvInventoryPostingBatchResult.Ok(batchNo, operation ?? Guid.Empty);
    }

    private async Task<IvInventoryPostingBatchResult?> TryPostBackdatedWacMiAsync(
        string companyCode, string branchCode, int batchNo,
        string expectedTrxType, CancellationToken cancellationToken)
    {
        await using var read = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await read.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo, cancellationToken);
        if (batch is null || batch.TrxType != expectedTrxType
            || batch.BatchStatus != IvBatchStatuses.New)
            return null;
        var details = await read.IvTrxBatchDetails.AsNoTracking()
            .Where(d => d.BatchId == batch.Id).ToArrayAsync(cancellationToken);
        if (details.Length != 1 || string.IsNullOrWhiteSpace(details[0].ICode))
            return null;
        var detail = details[0];
        var itemCode = detail.ICode!;
        var hasLaterValue = await read.StockValuationFacts.AsNoTracking()
            .AnyAsync(f => f.CompanyCode == companyCode
                && f.BranchCode == branchCode && f.ItemCode == itemCode
                && f.EffectiveAt > batch.TrxDtTime
                && f.StockPosting!.SealedAtUtc != null, cancellationToken);
        var hasLaterCount = !hasLaterValue && StockReplayFifoInventoryIssueKinds.IsSupportedWac(expectedTrxType)
            && detail.FromBalLocId is > 0 && await read.StockCountReplayGenerations.AsNoTracking()
                .AnyAsync(g => g.CompanyCode == companyCode && g.BranchCode == branchCode
                    && g.EffectiveAt > batch.TrxDtTime
                    && read.IvStockCountLines.Any(l => l.Id == g.StockCountLineId
                        && l.BalLocId == detail.FromBalLocId), cancellationToken);
        if (!hasLaterValue && !hasLaterCount)
            return null;
        var method = await read.StockCostStates.AsNoTracking()
            .Where(s => s.CompanyCode == companyCode
                && s.BranchCode == branchCode && s.ItemCode == itemCode)
            .Select(s => s.CostMethod).SingleOrDefaultAsync(cancellationToken);
        if (method != StockCostMethods.MovingAverage)
            return null;
        if (await HasUnresolvedReversedSaleValueAsync(read, companyCode, branchCode,
                [itemCode], batch.TrxDtTime, cancellationToken))
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This stock issue has an existing reversed-sale cost correction that needs replay.");
        if (await IvPeriodCloseGuard.EnsureOpenAsync(read, companyCode,
                branchCode, batch.TrxDtTime, cancellationToken) is string closed)
            return IvInventoryPostingBatchResult.Fail(batchNo, closed);
        if (FuturePostDateError(batch) is string future)
            return IvInventoryPostingBatchResult.Fail(batchNo, future);
        if (detail.FromBalLocId is not > 0
            || detail.FrStdQty is not > 0m
            || IvQty.Round(detail.FrStdQty.Value) != detail.FrStdQty.Value)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "Backdated WAC MI needs one valid source pile and quantity.");
        var physical = await StockReplayInventoryCandidatePlanner.BuildSingleAsync(
            read, companyCode, branchCode, detail.FromBalLocId.Value,
            batch.TrxDtTime, -detail.FrStdQty.Value, cancellationToken);
        if (!hasLaterValue && !physical.LaterEvents.Any(e => e.EventId < 0))
            return null;
        var candidate = physical.Candidate;
        var key = candidate.Key;
        var purchaseNoteFactId = expectedTrxType == IvTrxTypes.MiscellaneousIssue
            ? await FindLaterPurchaseNoteFactAsync(read, companyCode, branchCode, itemCode,
                physical.BalLocId, physical.LedgerEpochId, key, cancellationToken)
            : null;
        var candidateEvent = new StockReplayWacEvent(candidate.EventId, key, 0m, 0m,
            candidate.SignedDelta);
        var financial = purchaseNoteFactId is long noteFactId
            ? await StockReplayWacInsertionPlanner.BuildForLaterPurchaseNoteAsync(
                read, companyCode, branchCode, itemCode, physical, candidateEvent,
                noteFactId, cancellationToken)
            : await StockReplayWacInsertionPlanner.BuildAsync(
                read, companyCode, branchCode, itemCode, physical, candidateEvent,
                cancellationToken);
        var laterPurchaseNote = purchaseNoteFactId is long noteId
            ? await PlanLaterPurchaseNoteForInsertionAsync(read, companyCode, branchCode, itemCode,
                physical, financial, noteId, cancellationToken)
            : null;
        var countProof = StockReplayFifoInventoryIssueKinds.IsSupportedWac(expectedTrxType) && laterPurchaseNote is null
            ? await PlanSingleCountReplayAsync(read, companyCode, branchCode, itemCode,
                physical.BalLocId, detail.FrStdQty.Value, batch.TrxDtTime, physical.LaterEvents,
                financial.Tail.LaterEvents, financial.Projection.LaterSteps,
                financial.Tail.CurrentQuantity, financial.Tail.CurrentValue,
                financial.Projection.FinalQuantity, financial.Projection.FinalValue, null, false, cancellationToken)
            : null;
        var miInventoryTail = InventoryTailForProvenNote(financial.Tail.LaterEvents, laterPurchaseNote);
        if (countProof is null && (laterPurchaseNote is null || miInventoryTail.Count > 0)
            && await CheckSimpleWacTailAsync(read, miInventoryTail,
                batch.TrxDtTime, cancellationToken) is string unsupported)
            return IvInventoryPostingBatchResult.Fail(batchNo, unsupported);

        await using var write = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await write.Database.BeginTransactionAsync(cancellationToken);
        await new BranchStockTransactionLock().AcquireAsync(write,
            companyCode, branchCode, cancellationToken);
        if (laterPurchaseNote is not null)
        {
            if (!await LockLaterPurchaseNoteSourcesAsync(write, companyCode, branchCode, laterPurchaseNote, cancellationToken))
                return IvInventoryPostingBatchResult.Fail(batchNo, "The later purchase note is busy. Retry posting.");
            var lockedNote = await PlanLaterPurchaseNoteForInsertionAsync(write, companyCode, branchCode, itemCode,
                physical, financial, laterPurchaseNote.FactId, cancellationToken);
            if (lockedNote?.Fingerprint != laterPurchaseNote.Fingerprint)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The later purchase note changed. Retry posting.");
        }
        if (countProof is not null)
        {
            if (!await LockCountReplaySourceAsync(write, companyCode, branchCode, countProof, cancellationToken))
                return IvInventoryPostingBatchResult.Fail(batchNo, "The stock count is busy. Retry posting.");
            var locked = await PlanSingleCountReplayAsync(write, companyCode, branchCode, itemCode,
                physical.BalLocId, detail.FrStdQty.Value, batch.TrxDtTime, physical.LaterEvents,
                financial.Tail.LaterEvents, financial.Projection.LaterSteps,
                financial.Tail.CurrentQuantity, financial.Tail.CurrentValue,
                financial.Projection.FinalQuantity, financial.Projection.FinalValue, null, false, cancellationToken);
            if (locked?.Fingerprint != countProof.Fingerprint)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The stock count changed. Retry posting.");
        }
        var lockedMiBatch = await _posting.LockBatchForUpdateAsync(
            write, companyCode, branchCode, batchNo, cancellationToken);
        if (lockedMiBatch is null || lockedMiBatch.Id != batch.Id
            || lockedMiBatch.TrxType != expectedTrxType
            || lockedMiBatch.BatchStatus != IvBatchStatuses.New)
            return IvInventoryPostingBatchResult.Fail(batchNo, "The issue changed. Retry posting.");
        if (await HasUnresolvedReversedSaleValueAsync(write, companyCode, branchCode,
                [itemCode], batch.TrxDtTime, cancellationToken))
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "The reversed-sale cost changed. Retry the stock issue after reconciliation.");
        var ledger = await BeginStandaloneLedgerAsync(write, companyCode,
            branchCode, batchNo, reversal: false, cancellationToken);
        await using var postingScope = new StockPostingAbortScope(
            _coordinator, ledger.Context);
        if (ledger.Fail is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return ledger.Fail;
        }
        if (ledger.Context is null)
            throw new StockLedgerException(new(
                StockLedgerErrorCodes.LedgerDisabled,
                "Backdated WAC replay requires an active V2 posting root."));
        if (expectedTrxType == IvTrxTypes.VendorReturn)
        {
            var currentDetail = await write.IvTrxBatchDetails.AsNoTracking()
                .SingleAsync(d => d.BatchId == batch.Id, cancellationToken);
            if (currentDetail.PoNo != detail.PoNo
                || currentDetail.PoRelNo != detail.PoRelNo
                || currentDetail.PoLineNo != detail.PoLineNo
                || currentDetail.FrPurQty != detail.FrPurQty
                || currentDetail.FrPurUom != detail.FrPurUom)
                throw new StockLedgerException(new(
                    StockLedgerErrorCodes.LedgerMismatch,
                    "The Vendor Return PO line changed after replay planning."));
        }
        var writeDetails = await write.IvTrxBatchDetails
            .Where(d => d.BatchId == batch.Id)
            .ToListAsync(cancellationToken);
        string? qaError;
        if (countProof is not null && physical.CurrentQuantity < Math.Abs(physical.Candidate.SignedDelta))
        {
            qaError = await _qaPhysical.AssertRemainingCoversHoldsAsync(
                write, companyCode, branchCode, physical.BalLocId,
                physical.Projection.FinalQuantity, cancellationToken);
            if (qaError is null)
                qaError = await AssertQaPhysicalFromDetailsAsync(
                    write, companyCode, branchCode, expectedTrxType, batchNo, writeDetails,
                    cancellationToken, effectiveOnHandOverride: physical.Projection.Candidate.QuantityBefore);
        }
        else
        {
            qaError = await AssertQaPhysicalFromDetailsAsync(
                write, companyCode, branchCode, expectedTrxType, batchNo, writeDetails, cancellationToken);
        }
        if (qaError is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvInventoryPostingBatchResult.Fail(batchNo, qaError);
        }
        var countPermit = countProof is null ? null : await StockReplayPhysicalPlanner
            .PrepareCountCorrectionsWithinRootAsync(ledger.Context, physical, cancellationToken);
        var purchaseNotePermit = PreparePurchaseNoteVarianceWrite(ledger.Context, laterPurchaseNote,
            financial.PlanHash, financial.PhysicalPlan.BranchWatermark,
            financial.Tail.LaterEvents, financial.Projection.LaterSteps);
        var required = await StockReplayWacMiRootWriter.InsertAsync(
            ledger.Context, financial, batchNo, cancellationToken, countPermit, purchaseNotePermit);
        if (expectedTrxType == IvTrxTypes.VendorReturn)
        {
            var postedDetails = await _posting.LoadDetailsForBatchAsync(
                write, batch.Id, cancellationToken);
            var poError = await ApplyVendorReturnPoQtyAsync(write,
                companyCode, branchCode, postedDetails, sign: +1,
                ledger.Context.UserId, cancellationToken);
            if (poError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvInventoryPostingBatchResult.Fail(batchNo, poError);
            }
            await write.SaveChangesAsync(cancellationToken);
        }
        await _coordinator!.CompleteReplayInTransactionAsync(
            ledger.Context, required, cancellationToken);
        postingScope.MarkCompleted();
        await tx.CommitAsync(cancellationToken);
        var operation = await write.IvTrxBatches.AsNoTracking()
            .Where(b => b.Id == batch.Id)
            .Select(b => b.PostingOperationId)
            .SingleAsync(cancellationToken);
        return IvInventoryPostingBatchResult.Ok(batchNo,
            operation ?? Guid.Empty);
    }

    private async Task<IvInventoryPostingBatchResult?> TryRollBackBackdatedWacAsync(
        string companyCode, string branchCode, string userId, int batchNo,
        string trxType, CancellationToken cancellationToken)
    {
        await using var read = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var batch = await read.IvTrxBatches.AsNoTracking().SingleOrDefaultAsync(b =>
            b.CompanyCode == companyCode && b.BranchCode == branchCode
            && b.BatchNo == batchNo, cancellationToken);
        if (batch is null || batch.TrxType != trxType
            || batch.BatchStatus != IvBatchStatuses.Posted)
            return null;
        var current = await _posting.LoadHistoryForBatchAsync(read,
            companyCode, branchCode, batchNo, cancellationToken);
        if (current.Count != 1)
            return null;
        var original = current[0];
        if (original.EntryRole != "ORIGINAL" || original.LedgerVersion != 2
            || original.StockPostingId is not > 0
            || original.ICode is null || original.TrxType != trxType
            || original.ValuationStatus != StockValuationStatuses.Valued)
            return null;
        var method = await read.StockCostStates.AsNoTracking()
            .Where(s => s.CompanyCode == companyCode
                && s.BranchCode == branchCode && s.ItemCode == original.ICode)
            .Select(s => s.CostMethod).SingleOrDefaultAsync(cancellationToken);
        if (method != StockCostMethods.MovingAverage)
            return null;
        var owner = await read.StockPostings.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == original.StockPostingId,
                cancellationToken);
        if (owner is null || owner.SealedAtUtc is null
            || owner.SourceModule != "INVENTORY"
            || owner.SourceDocumentType != trxType
            || owner.SourceDocumentId != batch.Id.ToString(
                System.Globalization.CultureInfo.InvariantCulture)
            || owner.SourceDocumentNo != batchNo.ToString(
                System.Globalization.CultureInfo.InvariantCulture)
            || owner.EffectiveAt != original.TrxDtTime
            || owner.LedgerEpochId != original.LedgerEpochId)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "The posted Inventory origin has no exact sealed WAC owner.");
        var hasLaterValue = await read.StockValuationFacts.AsNoTracking()
            .AnyAsync(f => f.CompanyCode == companyCode
                && f.BranchCode == branchCode && f.ItemCode == original.ICode
                && (f.EffectiveAt > owner.EffectiveAt
                    || f.EffectiveAt == owner.EffectiveAt
                        && f.StockPosting!.PostingSequence > owner.PostingSequence)
                && !(f.InventoryHistoryId == original.Id
                    && f.EffectiveAt == owner.EffectiveAt)
                && f.StockPosting!.SealedAtUtc != null, cancellationToken);
        if (!hasLaterValue)
            return null;
        var isReceipt = trxType is IvTrxTypes.MiscellaneousReceipt
            or IvTrxTypes.GoodsReceive;
        var saleCycle = trxType == IvTrxTypes.MiscellaneousReceipt
            ? await ReadReversedSaleCycleAsync(read, companyCode, branchCode, batch, original.ICode, cancellationToken)
            : null;
        var canReplaySaleCycle = saleCycle is { RootRole: "REVERSAL", ActiveRootId: null }
            || saleCycle is { RootRole: "PRIMARY", ActiveRootId: not null } && saleCycle.ActiveRootId == owner.Id;
        if (isReceipt && await HasUnresolvedReversedSaleValueAsync(read, companyCode, branchCode,
                [original.ICode], batch.TrxDtTime, cancellationToken, rollback: true)
            && !canReplaySaleCycle)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This receipt has an existing reversed-sale cost correction that needs replay before rollback.");
        var hasReversedSale = isReceipt && await HasReversedSalesAfterAsync(read,
            companyCode, branchCode, [original.ICode], batch.TrxDtTime, cancellationToken);
        var reversedIssuePlan = isReceipt
            ? await PlanIsolatedWacReversedIssueAsync(read, companyCode, branchCode,
                batch, [original.ICode], rollback: true, cancellationToken, requireTransaction: false)
            : null;
        if (reversedIssuePlan is { IsCostNeutral: true, IssueDeltaId: null })
            reversedIssuePlan = null;
        var pileId = isReceipt ? original.ToBalLocId : original.FromBalLocId;
        var quantity = isReceipt ? original.ToStdQty : original.FrStdQty;
        if (pileId is not > 0 || quantity is not > 0m)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "The posted Inventory origin has no single physical pile leg.");
        var key = new StockReplayEventKey(owner.EffectiveAt,
            StockReplayEventKey.OrdinaryClass, owner.PostingSequence,
            $"H{original.Id:D10}", 0);
        var removed = new StockReplayPhysicalEvent(original.Id, key,
            isReceipt ? quantity.Value : -quantity.Value);
        var physical = await StockReplayPhysicalPlanner.BuildRemovalAsync(
            read, companyCode, branchCode, pileId.Value, removed,
            cancellationToken);
        if (saleCycle is not null && reversedIssuePlan is not null)
            return IvInventoryPostingBatchResult.Fail(batchNo, "The receipt has multiple reversed-cost dependencies.");
        var purchaseVarianceFactId = trxType == IvTrxTypes.MiscellaneousReceipt
            && saleCycle is null && reversedIssuePlan is null
            ? await FindLaterPurchaseVarianceFactAsync(read, companyCode, branchCode, original.ICode, physical.LaterEvents, cancellationToken)
            : null;
        var purchaseNoteFactId = trxType == IvTrxTypes.MiscellaneousIssue
            ? await FindLaterPurchaseNoteFactAsync(read, companyCode, branchCode, original.ICode, physical, cancellationToken)
            : null;
        var financial = saleCycle is not null && canReplaySaleCycle
            ? await StockReplayWacRemovalPlanner.BuildForReversedSaleAsync(
                read, companyCode, branchCode, original.ICode, physical, saleCycle, cancellationToken)
            : reversedIssuePlan is { IssueDeltaId: not null, ReversalDeltaId: not null }
            ? await StockReplayWacRemovalPlanner.BuildForReversedIssueAsync(
                read, companyCode, branchCode, original.ICode, physical,
                reversedIssuePlan, cancellationToken)
            : purchaseVarianceFactId is long purchaseFactId
            ? await StockReplayWacRemovalPlanner.BuildForPurchaseVarianceAsync(
                read, companyCode, branchCode, original.ICode, physical, purchaseFactId, cancellationToken)
            : purchaseNoteFactId is long noteFactId
            ? await StockReplayWacRemovalPlanner.BuildForPurchaseNoteAsync(
                read, companyCode, branchCode, original.ICode, physical, noteFactId, cancellationToken)
            : await StockReplayWacRemovalPlanner.BuildAsync(
                read, companyCode, branchCode, original.ICode, physical, cancellationToken);
        var laterPurchaseNote = purchaseNoteFactId is long laterNoteId
            ? await PlanUnchangedLaterPurchaseNoteAsync(read, companyCode, branchCode, original.ICode,
                physical, financial, laterNoteId, cancellationToken)
            : null;
        if (purchaseNoteFactId is not null && laterPurchaseNote is null)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "The later purchase note needs a changed or unproven cost allocation and cannot be replayed yet.");
        var reversedSaleProof = hasReversedSale
            ? await ProveNeutralReversedSaleAsync(read, companyCode, branchCode, batch,
                NeutralSaleCandidate(financial), cancellationToken,
                allowCostCorrection: trxType == IvTrxTypes.MiscellaneousReceipt, cycle: saleCycle)
            : null;
        if (hasReversedSale && reversedSaleProof is null)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This receipt has a later cost dependency from a reversed sale that needs verified stock and cost replay before rollback.");
        if (financial.Tail.LaterEvents.Count == 0 && reversedIssuePlan is null && !hasReversedSale)
            return null;
        PoInvoice? replayInvoice = null;
        if (trxType == IvTrxTypes.GoodsReceive)
        {
            var invoiceCheck = await LoadSingleGrReplayInvoiceAsync(read,
                companyCode, branchCode, original.PoNo,
                original.PoRelNo, original.PoLineNo, original.ICode,
                original.TrxDtTime, cancellationToken,
                allowPostedCreditNote: true);
            if (invoiceCheck.Error is not null)
                return IvInventoryPostingBatchResult.Fail(batchNo,
                    invoiceCheck.Error);
            replayInvoice = invoiceCheck.Invoice;
        }
        var earlierInvoiceProof = replayInvoice is null ? null
            : await ProveEarlierInvoiceIndependentOfReceiptAsync(read, companyCode, branchCode,
                replayInvoice, original.Id, owner.Id, cancellationToken);
        if (hasReversedSale && replayInvoice is not null)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This goods receipt cannot yet replay both a reversed sale and a purchase invoice settlement.");
        if (reversedIssuePlan is not null && replayInvoice is not null)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This rollback cannot yet replay both a reversed Production issue and an invoice settlement.");
        var productionPlan = isReceipt
            ? await PlanWacProductionLeafAsync(read, companyCode, branchCode,
                financial.Tail.LaterEvents, financial.Projection.LaterSteps, original.TrxDtTime,
                cancellationToken, owner.Id)
            : null;
        if (productionPlan is not null && replayInvoice is not null)
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "Backdated GR rollback cannot yet replay both a Production issue and an invoice settlement.");
        LaterInvoicePlan? laterInvoicePlan = null;
        if (trxType == IvTrxTypes.MiscellaneousReceipt)
        {
            var laterInvoice = await PlanLaterInvoiceAsync(read, companyCode, branchCode,
                original.ICode, physical.LedgerEpochId, physical.BalLocId, original.TrxDtTime,
                physical.LaterEvents, financial.Tail.LaterEvents, financial.Projection.LaterSteps,
                financial.Tail.CurrentQuantity, financial.Tail.CurrentValue, purchaseVarianceFactId, cancellationToken);
            if (laterInvoice.Error is not null)
                return IvInventoryPostingBatchResult.Fail(batchNo, laterInvoice.Error);
            laterInvoicePlan = laterInvoice.Plan;
            if (laterInvoicePlan is not null && (hasReversedSale || reversedIssuePlan is not null || productionPlan is not null))
                return IvInventoryPostingBatchResult.Fail(batchNo,
                    "This receipt cannot yet replay a purchase invoice together with another dependent correction.");
        }
        var inventoryTail = InventoryTailForProvenNote(
            InventoryTailForProvenInvoice(financial.Tail.LaterEvents, laterInvoicePlan), laterPurchaseNote);
        var receiptCount = isReceipt;
        var countEligible = StockReplayFifoInventoryIssueKinds.IsSupportedWac(trxType) && purchaseNoteFactId is null
            || receiptCount && saleCycle is null && reversedIssuePlan is null && !hasReversedSale
                && purchaseVarianceFactId is null && productionPlan is null && laterInvoicePlan is null
                && replayInvoice is null && laterPurchaseNote is null;
        var countProof = countEligible
            ? await PlanSingleCountReplayAsync(read, companyCode, branchCode, original.ICode,
                physical.BalLocId, quantity.Value, original.TrxDtTime, physical.LaterEvents,
                financial.Tail.LaterEvents, financial.Projection.LaterSteps,
                financial.Tail.CurrentQuantity, financial.Tail.CurrentValue,
                financial.Projection.FinalQuantity, financial.Projection.FinalValue, owner.Id, receiptCount, cancellationToken)
            : null;
        var neutralSubcon = (trxType == IvTrxTypes.MiscellaneousReceipt || trxType == IvTrxTypes.GoodsReceive) && countProof is null
            && saleCycle is null && reversedIssuePlan is null && !hasReversedSale
            && purchaseVarianceFactId is null && purchaseNoteFactId is null && productionPlan is null
            && laterInvoicePlan is null && replayInvoice is null && laterPurchaseNote is null
            ? await ProveNeutralSubconDispatchAsync(read, companyCode, branchCode, original.ICode,
                physical.BalLocId, physical.LedgerEpochId, physical.LaterEvents,
                financial.Tail, financial.Projection.LaterSteps, cancellationToken)
            : null;
        if (neutralSubcon is not null && trxType == IvTrxTypes.GoodsReceive
            && !await HasNoNeutralSubconGrPurchaseDependenciesAsync(read, companyCode, branchCode,
                original.PoNo, original.PoRelNo, original.PoLineNo, original.ICode, cancellationToken))
            return IvInventoryPostingBatchResult.Fail(batchNo,
                "This goods receipt has purchase invoice or settlement dependencies that cannot cross a subcontract dispatch yet.");
        if (countProof is null && inventoryTail.Count > 0
            && await CheckSimpleWacTailAsync(read, inventoryTail,
                original.TrxDtTime, cancellationToken,
                replayInvoice ?? laterInvoicePlan?.Invoice, allowBoundedSales: isReceipt,
                allowBoundedProduction: productionPlan is not null,
                neutralSubconDispatch: neutralSubcon) is string unsupported)
            return IvInventoryPostingBatchResult.Fail(batchNo, unsupported);

        if (neutralSubcon is not null && TestHookAfterNeutralSubconPlan is { } afterNeutralPlan)
            await afterNeutralPlan(true);
        await using var write = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await write.Database.BeginTransactionAsync(cancellationToken);
        await new BranchStockTransactionLock().AcquireAsync(write,
            companyCode, branchCode, cancellationToken);
        if (countProof is not null)
        {
            if (!await LockCountReplaySourceAsync(write, companyCode, branchCode, countProof, cancellationToken))
                return IvInventoryPostingBatchResult.Fail(batchNo, "The stock count is busy. Retry rollback.");
            var locked = await PlanSingleCountReplayAsync(write, companyCode, branchCode, original.ICode,
                physical.BalLocId, quantity.Value, original.TrxDtTime, physical.LaterEvents,
                financial.Tail.LaterEvents, financial.Projection.LaterSteps,
                financial.Tail.CurrentQuantity, financial.Tail.CurrentValue,
                financial.Projection.FinalQuantity, financial.Projection.FinalValue, owner.Id, receiptCount, cancellationToken);
            if (locked?.Fingerprint != countProof.Fingerprint)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The stock count changed. Retry rollback.");
        }
        if (laterPurchaseNote is not null)
        {
            if (!await LockLaterPurchaseNoteSourcesAsync(write, companyCode, branchCode, laterPurchaseNote, cancellationToken))
                return IvInventoryPostingBatchResult.Fail(batchNo, "The later purchase note or invoice is busy. Retry rollback.");
            var lockedNote = await PlanUnchangedLaterPurchaseNoteAsync(write, companyCode, branchCode, original.ICode,
                physical, financial, laterPurchaseNote.FactId, cancellationToken);
            if (lockedNote is null || lockedNote.Fingerprint != laterPurchaseNote.Fingerprint)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The later purchase note changed. Retry rollback.");
        }
        if (earlierInvoiceProof is not null && write.Database.IsSqlServer())
        {
            try
            {
                // Purchase posting may hold these rows while waiting for the
                // branch; never wait on that inverted lock order.
                var lockedOrders = await write.PoOrders.FromSqlInterpolated($@"SELECT * FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                    WHERE CompanyCode = {companyCode} AND BranchCode = {branchCode}
                        AND PONo = {original.PoNo} AND PORelNo = {original.PoRelNo}")
                    .AsNoTracking().ToArrayAsync(cancellationToken);
                var lockedLines = await write.PoOrderDetails.FromSqlInterpolated($@"SELECT * FROM dbo.PODetail WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                    WHERE CompanyCode = {companyCode} AND BranchCode = {branchCode}
                        AND PONo = {original.PoNo} AND PORelNo = {original.PoRelNo} AND Line = {original.PoLineNo}")
                    .AsNoTracking().ToArrayAsync(cancellationToken);
                var lockedInvoices = await write.PoInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                    WHERE CompanyCode = {companyCode} AND BranchCode = {branchCode} AND DocNo = {replayInvoice!.DocNo}")
                    .AsNoTracking().ToArrayAsync(cancellationToken);
                if (lockedOrders.Length != 1 || lockedLines.Length != 1 || lockedInvoices.Length != 1)
                    return IvInventoryPostingBatchResult.Fail(batchNo, "The earlier invoice or purchase order changed. Retry rollback.");
            }
            catch (Microsoft.Data.SqlClient.SqlException error) when (error.Number == 1222)
            {
                return IvInventoryPostingBatchResult.Fail(batchNo, "The purchase document is busy. Try again.");
            }
        }
        IvTrxBatch? lockedBatch = null;
        if (!isReceipt)
        {
            lockedBatch = await _posting.LockBatchForUpdateAsync(
                write, companyCode, branchCode, batchNo, cancellationToken);
            if (lockedBatch is null || lockedBatch.Id != batch.Id
                || lockedBatch.TrxType != trxType || lockedBatch.BatchStatus != IvBatchStatuses.Posted)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The posted issue changed. Retry rollback.");
        }
        if (isReceipt)
        {
            lockedBatch = await _posting.LockBatchForUpdateAsync(
                write, companyCode, branchCode, batchNo, cancellationToken);
            if (lockedBatch is null || lockedBatch.Id != batch.Id
                || lockedBatch.TrxType != trxType || lockedBatch.BatchStatus != IvBatchStatuses.Posted)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The receipt changed. Retry rollback.");
            var lockedSaleCycle = trxType == IvTrxTypes.MiscellaneousReceipt
                ? await ReadReversedSaleCycleAsync(write, companyCode, branchCode, lockedBatch, original.ICode, cancellationToken)
                : null;
            if (saleCycle?.Fingerprint != lockedSaleCycle?.Fingerprint)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The reversed-sale correction changed. Retry rollback.");
            var canReplayLockedSaleCycle = lockedSaleCycle is { RootRole: "REVERSAL", ActiveRootId: null }
                || lockedSaleCycle is { RootRole: "PRIMARY", ActiveRootId: not null } && lockedSaleCycle.ActiveRootId == owner.Id;
            if (await HasUnresolvedReversedSaleValueAsync(write, companyCode, branchCode,
                    [original.ICode], batch.TrxDtTime, cancellationToken, rollback: true)
                && !canReplayLockedSaleCycle)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The reversed-sale cost changed. Retry rollback after reconciliation.");
            if (await HasReversedSalesAfterAsync(write, companyCode, branchCode, [original.ICode],
                    batch.TrxDtTime, cancellationToken) != hasReversedSale
                || hasReversedSale && reversedSaleProof != await ProveNeutralReversedSaleAsync(
                    write, companyCode, branchCode, lockedBatch, NeutralSaleCandidate(financial),
                    cancellationToken, lockSalesEvidence: true,
                    allowCostCorrection: trxType == IvTrxTypes.MiscellaneousReceipt, cycle: lockedSaleCycle))
                return IvInventoryPostingBatchResult.Fail(batchNo, "The reversed sale changed. Retry rollback.");
        }
        if (reversedIssuePlan is not null)
        {
            var lockedPlan = await PlanIsolatedWacReversedIssueAsync(write, companyCode, branchCode,
                lockedBatch!, [original.ICode], rollback: true, cancellationToken);
            if (lockedPlan != reversedIssuePlan)
                return IvInventoryPostingBatchResult.Fail(batchNo, "The reversed Production issue changed. Retry rollback.");
        }
        else if (isReceipt && await RejectReversedProductionReceiptAsync(write, companyCode, branchCode,
                batchNo, trxType, rollback: true, cancellationToken,
                allowProvenReversedSale: reversedSaleProof is not null) is { } reversedProduction)
            return reversedProduction;
        if (trxType == IvTrxTypes.MiscellaneousReceipt)
        {
            var lockedLaterInvoice = await PlanLaterInvoiceAsync(write, companyCode, branchCode,
                original.ICode, physical.LedgerEpochId, physical.BalLocId, original.TrxDtTime,
                physical.LaterEvents, financial.Tail.LaterEvents, financial.Projection.LaterSteps,
                financial.Tail.CurrentQuantity, financial.Tail.CurrentValue, purchaseVarianceFactId, cancellationToken,
                lockEvidence: true, expectedInvoiceNo: laterInvoicePlan?.Invoice.DocNo);
            if (lockedLaterInvoice.Error is not null || lockedLaterInvoice.Plan?.Fingerprint != laterInvoicePlan?.Fingerprint)
                return IvInventoryPostingBatchResult.Fail(batchNo,
                    lockedLaterInvoice.Error ?? "The later purchase invoice changed. Retry rollback.");
        }
        var qaPhysicalRestore = await _qaPhysical.RestoreStockOutAsync(
            write, companyCode, branchCode, batchNo, cancellationToken);
        if (qaPhysicalRestore is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvInventoryPostingBatchResult.Fail(batchNo, qaPhysicalRestore);
        }
        if (isReceipt)
            await RecheckWacProductionLeafAsync(write, companyCode, branchCode,
                financial.Tail.LaterEvents, financial.Projection.LaterSteps, original.TrxDtTime,
                productionPlan, cancellationToken, owner.Id);
        if (neutralSubcon is not null)
        {
            if (!await LockNeutralSubconDispatchAsync(write, companyCode, branchCode, original.ICode, neutralSubcon, cancellationToken)
                || neutralSubcon != await ProveNeutralSubconDispatchAsync(write, companyCode, branchCode, original.ICode,
                    physical.BalLocId, physical.LedgerEpochId, physical.LaterEvents,
                    financial.Tail, financial.Projection.LaterSteps, cancellationToken))
                return IvInventoryPostingBatchResult.Fail(batchNo, "The later subcontract dispatch changed or is busy. Retry rollback.");
        }
        if (countProof is null && inventoryTail.Count > 0
            && await CheckSimpleWacTailAsync(write, inventoryTail,
                original.TrxDtTime, cancellationToken, replayInvoice ?? laterInvoicePlan?.Invoice,
                allowBoundedSales: isReceipt,
                allowBoundedProduction: productionPlan is not null,
                neutralSubconDispatch: neutralSubcon) is string lockedTailError)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvInventoryPostingBatchResult.Fail(batchNo, lockedTailError);
        }
        var ledger = await BeginStandaloneLedgerAsync(write, companyCode,
            branchCode, batchNo, reversal: true, cancellationToken);
        await using var postingScope = new StockPostingAbortScope(
            _coordinator, ledger.Context);
        if (ledger.Fail is not null)
        {
            await tx.RollbackAsync(cancellationToken);
            return ledger.Fail;
        }
        var context = ledger.Context;
        if (context is null || context.CostMethod != StockCostMethods.MovingAverage)
            throw new StockLedgerException(new(
                StockLedgerErrorCodes.LedgerDisabled,
                "Backdated WAC rollback requires an active V2 posting root."));
        if (context.Posting.SourceModule != "INVENTORY"
            || context.Posting.SourceDocumentType != trxType
            || context.Posting.SourceDocumentId != batch.Id.ToString(
                System.Globalization.CultureInfo.InvariantCulture)
            || context.Posting.SourceDocumentNo != batchNo.ToString(
                System.Globalization.CultureInfo.InvariantCulture)
            || context.Posting.PostingRole != "REVERSAL"
            || context.Posting.ReversesPostingId != owner.Id
            || context.Posting.EffectiveAt != key.EffectiveAt)
            throw new StockLedgerException(new(
                StockLedgerErrorCodes.LedgerMismatch,
                "The WAC rollback root does not reverse the posted Inventory owner."));
        var permit = await StockReplayWacRemovalPlanner.PrepareWithinRootAsync(
            context, financial, cancellationToken);
        var countPermit = countProof is null ? null : await StockReplayPhysicalPlanner
            .PrepareCountCorrectionsWithinRootAsync(context, physical, cancellationToken);
        var purchasePermit = PreparePurchaseVarianceWrite(context, laterInvoicePlan,
                financial.PlanHash, physical.BranchWatermark, financial.Tail.LaterEvents, financial.Projection.LaterSteps)
            ?? PreparePurchaseNoteVarianceWrite(context, laterPurchaseNote,
                financial.PlanHash, physical.BranchWatermark, financial.Tail.LaterEvents, financial.Projection.LaterSteps);
        var details = await write.IvTrxBatchDetails.AsNoTracking()
            .Where(d => d.BatchId == batch.Id).ToArrayAsync(cancellationToken);
        var currentHistories = await _posting.LoadHistoryForBatchAsync(write,
            companyCode, branchCode, batchNo, cancellationToken);
        if (details.Length != 1 || currentHistories.Count != 1
            || currentHistories[0].Id != original.Id
            || details[0].DocumentRevision != context.Posting.DocumentRevision
            || details[0].TrxLineNo != original.TrxLineNo
            || details[0].ICode != original.ICode
            || trxType is not (IvTrxTypes.VendorReturn or IvTrxTypes.GoodsReceive)
                && (!string.IsNullOrWhiteSpace(details[0].PoNo)
                    || details[0].PoRelNo is not null)
            || (isReceipt
                ? details[0].ToBalLocId != pileId
                    || details[0].ToStdQty != quantity
                    || details[0].ToStdUom != original.ToStdUom
                    || details[0].ToWarehouse != original.ToWarehouse
                    || details[0].ToLocation != original.ToLocation
                    || details[0].ToLotId != original.ToLotId
                    || !string.Equals(details[0].ToLotNo ?? string.Empty,
                        original.ToLotNo ?? string.Empty,
                        StringComparison.OrdinalIgnoreCase)
                    || details[0].IStatus != original.IStatus
                : details[0].FromBalLocId != pileId
                    || details[0].FrStdQty != quantity
                    || details[0].FrStdUom != original.FrStdUom
                    || details[0].FrWarehouse != original.FrWarehouse
                    || details[0].FrLocation != original.FrLocation
                    || details[0].IStatus != original.IStatus)
            || trxType == IvTrxTypes.VendorReturn
                && (string.IsNullOrWhiteSpace(original.PoNo)
                    || original.PoRelNo is null
                    || original.PoLineNo is null
                    || details[0].PoNo != original.PoNo
                    || details[0].PoRelNo != original.PoRelNo
                     || details[0].PoLineNo != original.PoLineNo
                     || details[0].FrPurQty != original.FrPurQty
                     || details[0].FrPurUom != original.FrPurUom))
            throw new StockLedgerException(new(
                StockLedgerErrorCodes.LedgerMismatch,
                "The posted Inventory line changed before WAC rollback."));

        if (!isReceipt)
        {
            var master = await write.IvStockMasters.AsNoTracking()
                .SingleOrDefaultAsync(m => m.CompanyCode == companyCode
                    && m.ICode == original.ICode, cancellationToken);
            var source = await write.IvBalLocs.AsNoTracking()
                .SingleOrDefaultAsync(b => b.CompanyCode == companyCode
                    && b.BranchCode == branchCode && b.Id == pileId.Value,
                    cancellationToken);
            if (master is null || source is null
                || !await StockReplayInventoryIssuePileAuthority.MatchesAsync(
                    write, master, source, details[0], cancellationToken,
                    requireActive: false)
                || original.FromLotId != source.LotId
                || !string.Equals(original.FrLotNo ?? string.Empty,
                    source.LotNo ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase))
                throw new StockLedgerException(new(
                    StockLedgerErrorCodes.LedgerMismatch,
                    "The posted Inventory issue has no exact source lot."));
        }
        else
        {
            var master = await write.IvStockMasters.AsNoTracking()
                .SingleOrDefaultAsync(m => m.CompanyCode == companyCode
                    && m.ICode == original.ICode, cancellationToken);
            var destination = await write.IvBalLocs.AsNoTracking()
                .SingleOrDefaultAsync(b => b.CompanyCode == companyCode
                    && b.BranchCode == branchCode && b.Id == pileId.Value,
                    cancellationToken);
            if (master is null || destination is null
                || destination.ICode != original.ICode
                || destination.LotId != original.ToLotId
                || !string.Equals(destination.LotNo ?? string.Empty,
                    original.ToLotNo ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase)
                || master.LotControl != (destination.LotId is > 0)
                || destination.LotId is int lotId
                    && !await write.IvLots.AsNoTracking().AnyAsync(l =>
                        l.Id == lotId && l.CompanyCode == companyCode
                        && l.ICode == original.ICode
                        && l.LotNo == destination.LotNo, cancellationToken))
                throw new StockLedgerException(new(
                    StockLedgerErrorCodes.LedgerMismatch,
                    "The posted Inventory receipt has no exact destination lot."));
        }

        Dictionary<string, ErpWeb.Model.Entities.Purchase.PoOrder>? grOrders = null;
        if (trxType == IvTrxTypes.GoodsReceive)
        {
            var identityError = await ValidateGoodsReceiptRollbackIdentityAsync(
                write, companyCode, branchCode, batch, details,
                cancellationToken);
            if (identityError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvInventoryPostingBatchResult.Fail(batchNo, identityError);
            }
            if (await write.PurchaseReceiptCostSettlements.AsNoTracking()
                .AnyAsync(s => s.CompanyCode == companyCode
                    && s.BranchCode == branchCode
                    && s.ReceiptInventoryHistoryId == original.Id
                    && s.ReversesSettlementId == null
                    && !write.PurchaseReceiptCostSettlements.Any(r =>
                        r.ReversesSettlementId == s.Id)
                    && (replayInvoice == null
                        || s.PiDocNo != replayInvoice.DocNo
                        || s.PiCostingRevision != replayInvoice.CostingRevision),
                    cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return IvInventoryPostingBatchResult.Fail(batchNo,
                    "The goods receipt has invoice settlement and needs procurement replay before historical rollback.");
            }
            var grLocked = await LockGoodsReceiptPurchaseOrdersAsync(write,
                companyCode, branchCode, details, cancellationToken);
            if (grLocked.Error is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvInventoryPostingBatchResult.Fail(batchNo, grLocked.Error);
            }
            grOrders = grLocked.Orders!;
            var currentInvoice = await LoadSingleGrReplayInvoiceAsync(write,
                companyCode, branchCode, details[0].PoNo,
                details[0].PoRelNo, details[0].PoLineNo,
                original.ICode, original.TrxDtTime,
                cancellationToken, allowPostedCreditNote: true);
            if (currentInvoice.Error is not null
                || currentInvoice.Invoice?.DocNo != replayInvoice?.DocNo
                || currentInvoice.Invoice?.CostingRevision
                    != replayInvoice?.CostingRevision)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvInventoryPostingBatchResult.Fail(batchNo,
                    currentInvoice.Error ?? "The posted invoice changed after GR rollback planning.");
            }
            if (neutralSubcon is not null && !await HasNoNeutralSubconGrPurchaseDependenciesAsync(
                    write, companyCode, branchCode, details[0].PoNo, details[0].PoRelNo,
                    details[0].PoLineNo, original.ICode, cancellationToken))
                return IvInventoryPostingBatchResult.Fail(batchNo,
                    "The purchase evidence changed. Retry rollback.");
            if (earlierInvoiceProof is not null && (currentInvoice.Invoice is null
                || earlierInvoiceProof != await ProveEarlierInvoiceIndependentOfReceiptAsync(write,
                    companyCode, branchCode, currentInvoice.Invoice, original.Id, owner.Id, cancellationToken)))
            {
                await tx.RollbackAsync(cancellationToken);
                return IvInventoryPostingBatchResult.Fail(batchNo, "The earlier invoice settlement changed. Retry rollback.");
            }
            if (countProof is null && financial.Tail.LaterEvents.Count > 0
                && await CheckSimpleWacTailAsync(write,
                    financial.Tail.LaterEvents, original.TrxDtTime,
                    cancellationToken, replayInvoice,
                    allowBoundedSales: true,
                    allowBoundedProduction: productionPlan is not null,
                    neutralSubconDispatch: neutralSubcon) is string changedTail)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvInventoryPostingBatchResult.Fail(batchNo, changedTail);
            }
            var grError = await ValidateGoodsReceiptPoQtyAsync(write,
                grOrders, details, -1, trxType, cancellationToken);
            if (grError is not null || grOrders.Values.SelectMany(o => o.Details)
                    .Any(d => d.InvoicedQty != 0m)
                    && replayInvoice is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvInventoryPostingBatchResult.Fail(batchNo,
                    grError ?? "Historical GR rollback needs procurement replay while the purchase order is invoiced.");
            }
            var qaRestore = await _qaReceipt.RestoreGoodsReceiptAsync(
                write, companyCode, branchCode, batchNo, details, cancellationToken);
            if (qaRestore is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvInventoryPostingBatchResult.Fail(batchNo, qaRestore);
            }
        }

        var result = isReceipt
            ? await RollBackInventoryMRCoreAsync(write, companyCode,
                branchCode, userId, batchNo, trxType, cancellationToken,
                context, deferCountCorrectedBalance: countPermit is not null)
            : await RollBackInventoryMICoreAsync(write, companyCode,
                branchCode, userId, batchNo, trxType, cancellationToken,
                context, allowReplayedPurchaseNote: laterPurchaseNote is not null);
        if (!result.Succeeded)
        {
            await tx.RollbackAsync(cancellationToken);
            return result;
        }
        if (trxType == IvTrxTypes.VendorReturn)
        {
            var poError = await ApplyVendorReturnPoQtyAsync(write,
                companyCode, branchCode, details, sign: -1,
                userId, cancellationToken);
            if (poError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvInventoryPostingBatchResult.Fail(batchNo, poError);
            }
        }
        if (grOrders is not null)
            await ApplyGoodsReceiptPoQtyAsync(write, grOrders, details,
                -1, batch.TrxDtTime, userId, cancellationToken);
        if (countPermit is not null)
        {
            var qaError = await _qaPhysical.AssertRemainingCoversHoldsAsync(write,
                companyCode, branchCode, pileId.Value, physical.Projection.FinalQuantity, cancellationToken);
            if (qaError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvInventoryPostingBatchResult.Fail(batchNo, qaError);
            }
            var correctedBalance = await write.IvBalLocs.SingleAsync(b => b.Id == pileId.Value
                && b.CompanyCode == companyCode && b.BranchCode == branchCode, cancellationToken);
            correctedBalance.StdQty = physical.Projection.FinalQuantity;
            correctedBalance.TransDate = physical.LaterEvents.Max(e => e.Key.EffectiveAt);
            correctedBalance.ModifiedDate = DateTime.UtcNow;
        }
        await write.SaveChangesAsync(cancellationToken);
        var balance = await write.IvBalLocs.AsNoTracking()
            .SingleAsync(b => b.Id == pileId.Value
                && b.CompanyCode == companyCode
                && b.BranchCode == branchCode, cancellationToken);
        if (balance.StdQty != physical.Projection.FinalQuantity)
            throw new StockLedgerException(new(
                StockLedgerErrorCodes.LedgerMismatch,
                "The physical WAC rollback differs from its prepared projection."));
        var reversals = await write.IvTrxHistories
            .Where(h => h.StockPostingId == context.Posting.Id
                && h.ReversesHistoryId == original.Id
                && h.EntryRole == "REVERSAL")
            .ToArrayAsync(cancellationToken);
        if (reversals.Length != 1
            || (isReceipt
                ? reversals[0].FromBalLocId != pileId
                    || reversals[0].FrStdQty != quantity
                    || reversals[0].FromLotId != original.ToLotId
                : reversals[0].ToBalLocId != pileId
                    || reversals[0].ToStdQty != quantity))
            throw new StockLedgerException(new(
                StockLedgerErrorCodes.LedgerMismatch,
                "WAC rollback has no exact Inventory reversal history."));
        var activeFacts = (await StockReplayValuationGenerationResolver.ResolveAsync(
            write, companyCode, branchCode, [currentHistories[0]],
            cancellationToken))[original.Id];
        if (activeFacts.Count != 1
            || activeFacts[0].SignedQty != financial.RemovedActiveEvent.OldSignedQuantity
            || activeFacts[0].SignedValue != financial.RemovedActiveEvent.OldSignedValue
            || isReceipt && (activeFacts[0].LotId != original.ToLotId
                || !string.Equals(activeFacts[0].LotNo ?? string.Empty,
                    original.ToLotNo ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase))
            || !isReceipt && (activeFacts[0].LotId != original.FromLotId
                || !string.Equals(activeFacts[0].LotNo ?? string.Empty,
                    original.FrLotNo ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase))
            || activeFacts[0].CostMethod != StockCostMethods.MovingAverage)
            throw new StockLedgerException(new(
                StockLedgerErrorCodes.LedgerMismatch,
                "The removed WAC value differs from its active Inventory fact."));
        await StockReplayValuationReversalWriter.AppendAsync(context,
            original.Id, [new StockReplayValuationReversalLine(
                activeFacts[0].Id, 1, 0, reversals[0].Id)],
            cancellationToken);
        reversals[0].ValuationStatus = StockValuationStatuses.Reversed;
        IReadOnlyList<StockCountReplayGeneration> correctedCounts = [];
        if (countPermit is not null)
            correctedCounts = await StockCountCorrectionHistoryWriter.AppendAsync(context, countPermit,
                [new StockCountCorrectionPostingLines(countPermit.Lines[0].LineId, 2, 3)],
                new RunningNumberService(), cancellationToken);
        var tail = countPermit is null
            ? await StockReplayWacTailRepricingWriter.AppendPreparedRemovalTailAsync(context, permit, financial, 2,
                cancellationToken, allowSalesReturn: isReceipt, purchasePermit: purchasePermit,
                allowProductionReturn: productionPlan?.TerminalReturn is not null)
            : await StockReplayWacTailRepricingWriter.AppendPreparedRemovalTailAsync(context, permit, financial,
                countPermit, 2, cancellationToken);
        if (saleCycle is { RootRole: "PRIMARY", ActiveRootId: not null } && reversedSaleProof is not null)
            await AppendReversedSaleUndoAsync(context, saleCycle, reversedSaleProof, financial, cancellationToken);
        else if (reversedSaleProof is { } saleCorrection
            && saleCorrection.OriginalCost != saleCorrection.ProjectedCost)
            await AppendReversedSaleCorrectionAsync(context, saleCorrection, financial, cancellationToken);
        await StockReplayWacCostStateWriter.ApplyAsync(
            context, permit, cancellationToken);
        var fgRequired = await ApplyWacProductionLeafAsync(context, productionPlan, financial.PlanHash,
            physical.BranchWatermark, financial.Tail.LaterEvents, cancellationToken);
        if (reversedIssuePlan is { IsCostNeutral: false })
            await AppendWacReversedIssueCorrectionAsync(context, reversedIssuePlan,
                financial.PlanHash, physical.BranchWatermark, cancellationToken);
        if (replayInvoice is not null && earlierInvoiceProof is null)
        {
            var remap = await new PurchaseReceiptCostSettlementService()
                .RemapValueNeutralInvoiceAsync(context, replayInvoice,
                    _purchaseCostAdjustments!, cancellationToken,
                    removingReceipt: true,
                    allowPostedCreditNote: true,
                    replayPlanHash: financial.PlanHash,
                    replayBranchWatermark: physical.BranchWatermark);
            if (!remap.Succeeded)
                throw new StockLedgerException(new(
                    StockLedgerErrorCodes.ReversalDependency,
                    remap.Error ?? "The posted invoice could not be remapped."));
        }
        await _coordinator!.CompleteReplayInTransactionAsync(
            context, tail.RepricedHistoryIds.Concat(correctedCounts
                .Where(g => g.AdjustmentHistoryId.HasValue).Select(g => g.AdjustmentHistoryId!.Value))
                .Concat(fgRequired)
                .Distinct().ToArray(), cancellationToken);
        postingScope.MarkCompleted();
        await tx.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<(PoInvoice? Invoice, string? Error)>
        LoadSingleGrReplayInvoiceAsync(
        ErpWeb.Model.Data.AppDbContext db,
        string companyCode, string branchCode, string? poNo,
        short? poRelNo, short? poLineNo, string itemCode,
        DateTime grDate, CancellationToken cancellationToken,
        bool allowPostedCreditNote = false,
        bool requireAdjustmentWriter = true)
    {
        if (string.IsNullOrWhiteSpace(poNo)
            || poRelNo is null || poLineNo is null)
            return (null, "The historical GR has no exact purchase-order line.");
        var line = await db.PoOrderDetails.AsNoTracking()
            .SingleOrDefaultAsync(d => d.CompanyCode == companyCode
                && d.BranchCode == branchCode && d.PoNo == poNo
                && d.PoRelNo == poRelNo && d.Line == poLineNo,
                cancellationToken);
        if (line is null || line.ICode != itemCode)
            return (null, "The historical GR purchase-order line changed.");
        if (line.InvoicedQty == 0m)
        {
            // A posted PI may be fully credited, leaving zero net PO quantity
            // while its PI/CN settlement lineage still depends on later GRs.
            var hasPostedInvoice = await db.PoInvoices.AsNoTracking()
                .AnyAsync(x =>
                    x.CompanyCode == companyCode
                    && x.BranchCode == branchCode
                    && x.Type == PoInvoiceTypes.Invoice
                    && x.Status == PoInvoiceStatuses.Posted
                    && x.Details.Any(d => d.PoNo == poNo
                        && d.PoRelNo == poRelNo
                        && d.PoLineNo == poLineNo),
                    cancellationToken);
            if (hasPostedInvoice && !allowPostedCreditNote)
                return (null,
                    "Historical GR has a posted PI on this PO line even though net invoice quantity is zero; its CN settlement needs replay.");
            if (!hasPostedInvoice)
                return (null, null);
        }
        if (requireAdjustmentWriter && _purchaseCostAdjustments is null
            || line.InvoicedQty < 0m
            || !string.Equals(line.PurchaseUom, line.StdUom,
                StringComparison.OrdinalIgnoreCase))
            return (null, "Historical GR before a posted PI needs the bounded same-UOM purchase settlement replay service.");

        var invoices = await db.PoInvoices.AsNoTracking()
            .Include(x => x.Details)
            .Where(x => x.CompanyCode == companyCode
                && x.BranchCode == branchCode
                && x.Type == PoInvoiceTypes.Invoice
                && x.DeletedAtUtc == null
                && x.Details.Any(d => d.PoNo == poNo
                    && d.PoRelNo == poRelNo
                    && d.PoLineNo == poLineNo)
                && (x.Status == PoInvoiceStatuses.New
                    || x.Status == PoInvoiceStatuses.Posted))
            .ToArrayAsync(cancellationToken);
        if (invoices.Length != 1
            || invoices[0].Type != PoInvoiceTypes.Invoice
            || invoices[0].Status != PoInvoiceStatuses.Posted
            || invoices[0].DocDate.Year != grDate.Year
            || invoices[0].DocDate.Month != grDate.Month
            || invoices[0].Details.Count != 1)
            return (null, "Historical GR PI replay needs one posted single-line invoice in the same open month.");
        var invoice = invoices[0];
        var postedNotes = await db.PoInvoices.AsNoTracking()
            .Include(x => x.Details)
            .Where(x => x.CompanyCode == companyCode
                && x.BranchCode == branchCode
                && x.Type == PoInvoiceTypes.CreditNote
                && x.InvNo == invoice.DocNo
                && x.Status == PoInvoiceStatuses.Posted)
            .ToArrayAsync(cancellationToken);
        if (postedNotes.Length > 0 && !allowPostedCreditNote)
            return (null,
                "A posted purchase credit/debit note depends on this invoice; historical GR needs CN generation replay.");
        if (postedNotes.Length > 1
            || postedNotes.Length == 1 && (postedNotes[0].DeletedAtUtc is not null
                || postedNotes[0].DocDate.Year != grDate.Year
                || postedNotes[0].DocDate.Month != grDate.Month
                || postedNotes[0].Details.Count != 1
                || postedNotes[0].Details.Single().ReferencedInvoiceLineNo
                    != invoice.Details.Single().Line
                || postedNotes[0].Details.Single().ICode != itemCode
                || postedNotes[0].Details.Single().PoNo != poNo
                || postedNotes[0].Details.Single().PoRelNo != poRelNo
                || postedNotes[0].Details.Single().PoLineNo != poLineNo
                || postedNotes[0].Details.Single().Qty <= 0m
                || postedNotes[0].Details.Single().Qty
                    != postedNotes[0].Details.Single().StdQty
                || await IvPeriodCloseGuard.EnsureOpenAsync(db,
                    companyCode, branchCode, postedNotes[0].DocDate,
                    cancellationToken) is not null))
            return (null,
                "Historical GR credit/debit note replay needs one exact unarchived posted single-line note in the same open month.");
        var detail = invoice.Details.Single();
        if (detail.ICode != itemCode
            || detail.PoNo != poNo
            || detail.PoRelNo != poRelNo
            || detail.PoLineNo != poLineNo
            || detail.Qty <= 0m
            || detail.Qty != detail.StdQty
            || detail.Qty - (postedNotes.Length == 1
                ? postedNotes[0].Details.Single().Qty : 0m)
                != line.InvoicedQty
            || await IvPeriodCloseGuard.EnsureOpenAsync(db, companyCode,
                branchCode, invoice.DocDate, cancellationToken) is not null)
            return (null, "Historical GR PI replay needs an exact posted open-period invoice quantity and purchase-order line.");
        return (invoice, null);
    }

    internal static async Task<string?> CheckSimpleWacTailAsync(
        ErpWeb.Model.Data.AppDbContext db,
        IReadOnlyList<StockReplayWacEvent> events,
        DateTime candidateDate,
        CancellationToken cancellationToken,
        PoInvoice? replayInvoice = null,
        bool allowBoundedSales = false,
        bool allowBoundedProduction = false,
        NeutralSubconDispatchProof? neutralSubconDispatch = null)
    {
        if (events.Count == 0 || events.Count > 100
            || events.Any(e => e.EventId <= 0 || e.EventId > int.MaxValue
                || e.Key.EffectiveAt.Year != candidateDate.Year
                || e.Key.EffectiveAt.Month != candidateDate.Month))
            return "Backdated WAC replay supports at most 100 later Inventory MR/GR/MI/Scrap/transfer movements in the same open month.";
        var ids = events.Select(e => checked((int)e.EventId)).ToArray();
        var eventById = events.ToDictionary(e => checked((int)e.EventId));
        var histories = await db.IvTrxHistories.AsNoTracking()
            .Where(h => ids.Contains(h.Id))
            .Select(h => new { h.Id, h.TrxType, h.StockPostingId,
                h.CompanyCode, h.BranchCode, h.BatchNo,
                h.PoNo, h.PoRelNo, h.PoLineNo })
            .ToArrayAsync(cancellationToken);
        if (histories.Length != ids.Length
            || histories.Any(h => h.StockPostingId is null
                || (h.TrxType == IvTrxTypes.GoodsReceive
                    ? string.IsNullOrWhiteSpace(h.PoNo)
                        || h.PoRelNo is null || h.PoLineNo is null
                        || eventById[h.Id].OldSignedQuantity <= 0m
                    : !string.IsNullOrWhiteSpace(h.PoNo)
                        || h.PoRelNo is not null
                        || h.PoLineNo is not null
                        || (h.TrxType == IvTrxTypes.MiscellaneousReceipt
                            || allowBoundedSales && h.TrxType == IvTrxTypes.CustomerReturn
                            || allowBoundedProduction && h.TrxType == IvTrxTypes.ProductionStockReturn
                            ? eventById[h.Id].OldSignedQuantity <= 0m
                            : StockReplayFifoInventoryIssueKinds.IsSupported(h.TrxType)
                                || allowBoundedSales && h.TrxType == IvTrxTypes.SalesOut
                                || allowBoundedProduction && h.TrxType == IvTrxTypes.IssueToProduction
                                ? eventById[h.Id].OldSignedQuantity >= 0m
                                : h.TrxType != IvTrxTypes.StockTransfer
                                    || eventById[h.Id].OldSignedQuantity != 0m))))
            return "Backdated WAC replay has a dependent movement outside supported Inventory MR/GR/MI/Scrap/transfer.";
        var laterGrIds = histories.Where(h => h.TrxType == IvTrxTypes.GoodsReceive)
            .Select(h => h.Id).ToArray();
        var laterSettlements = await db.PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.CompanyCode == histories[0].CompanyCode
                    && s.BranchCode == histories[0].BranchCode
                    && s.ReceiptInventoryHistoryId != null
                    && laterGrIds.Contains(s.ReceiptInventoryHistoryId.Value)
                    && s.ReversesSettlementId == null
                    && !db.PurchaseReceiptCostSettlements.Any(r =>
                        r.ReversesSettlementId == s.Id))
                .Select(s => new { s.ReceiptInventoryHistoryId,
                    s.PiDocNo, s.PiCostingRevision })
                .ToArrayAsync(cancellationToken);
        if (laterSettlements.Any(s => replayInvoice is null
                || s.PiDocNo != replayInvoice.DocNo
                || s.PiCostingRevision != replayInvoice.CostingRevision
                || !histories.Any(h => h.Id == s.ReceiptInventoryHistoryId
                    && replayInvoice.Details.Any(d =>
                        d.PoNo == h.PoNo && d.PoRelNo == h.PoRelNo
                        && d.PoLineNo == h.PoLineNo))))
            return "Backdated WAC replay needs procurement settlement replay for a later invoiced GR.";
        if (laterGrIds.Length > 0)
        {
            var laterGr = histories.Where(h => h.TrxType == IvTrxTypes.GoodsReceive)
                .ToArray();
            var poNos = laterGr.Select(h => h.PoNo!).Distinct().ToArray();
            var poLines = await db.PoOrderDetails.AsNoTracking()
                .Where(d => d.CompanyCode == histories[0].CompanyCode
                    && d.BranchCode == histories[0].BranchCode
                    && poNos.Contains(d.PoNo))
                .Select(d => new { d.PoNo, d.PoRelNo, d.Line,
                    d.InvoicedQty })
                .ToArrayAsync(cancellationToken);
            if (laterGr.Any(h => poLines.Count(d =>
                    string.Equals(d.PoNo, h.PoNo,
                        StringComparison.OrdinalIgnoreCase)
                    && d.PoRelNo == h.PoRelNo
                    && d.Line == h.PoLineNo) != 1
                || poLines.Any(d => string.Equals(d.PoNo, h.PoNo,
                        StringComparison.OrdinalIgnoreCase)
                    && d.PoRelNo == h.PoRelNo
                    && d.Line == h.PoLineNo
                    && d.InvoicedQty != 0m
                    && (replayInvoice is null
                        || !replayInvoice.Details.Any(line =>
                            line.PoNo == h.PoNo
                            && line.PoRelNo == h.PoRelNo
                            && line.PoLineNo == h.PoLineNo)))))
                return "Backdated WAC replay needs procurement replay for a later invoiced or unresolved GR purchase-order line.";
        }
        var ownerIds = histories.Select(h => h.StockPostingId!.Value)
            .Distinct().ToArray();
        var owners = await db.StockPostings.AsNoTracking()
            .Where(p => ownerIds.Contains(p.Id))
            .Select(p => new { p.Id, p.SourceModule, p.SourceDocumentType,
                p.SourceDocumentId, p.SourceDocumentNo, p.PostingRole,
                p.CommandType, p.SealedAtUtc })
            .ToArrayAsync(cancellationToken);
        var typeByOwner = histories.GroupBy(h => h.StockPostingId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(h => h.TrxType).Distinct().ToArray());
        if (owners.Length != ownerIds.Length
            || owners.Any(p => p.SealedAtUtc is null
                || !typeByOwner.TryGetValue(p.Id, out var types)
                || types.Length != 1
                || (types[0] == IvTrxTypes.ProductionStockReturn
                    ? !allowBoundedProduction
                        || p.SourceModule != "PRODUCTION"
                        || p.SourceDocumentType != ErpWeb.Model.Entities.Production.ProductionDocumentTypes.ProductionStockReturn
                        || p.CommandType != ErpWeb.Model.Entities.Production.ProductionPostingCommandTypes.ProductionStockReturnPost
                    : p.SourceModule != "INVENTORY"
                        || p.SourceDocumentType != types[0]
                        || p.CommandType != $"IV_POST_{types[0]}")))
            return "Backdated WAC replay has a dependent posting outside supported Inventory MR/GR/MI/Scrap/transfer.";
        var batchNumbers = histories.Select(h => h.BatchNo)
            .Distinct().ToArray();
        var batches = await db.IvTrxBatches.AsNoTracking()
            .Where(b => b.CompanyCode == histories[0].CompanyCode
                && b.BranchCode == histories[0].BranchCode
                && batchNumbers.Contains(b.BatchNo))
            .Select(b => new { b.Id, b.BatchNo, b.TrxType, b.BatchStatus })
            .ToArrayAsync(cancellationToken);
        if (batches.Length != batchNumbers.Length
            || histories.Any(h => h.CompanyCode != histories[0].CompanyCode
                || h.BranchCode != histories[0].BranchCode
                || !batches.Any(b => b.BatchNo == h.BatchNo
                    && b.TrxType == h.TrxType
                    && b.BatchStatus == IvBatchStatuses.Posted
                    && owners.Any(p => p.Id == h.StockPostingId
                        && p.PostingRole == "PRIMARY"
                        && p.SourceDocumentId == b.Id.ToString(
                            System.Globalization.CultureInfo.InvariantCulture)
                        && p.SourceDocumentNo == h.BatchNo.ToString(
                            System.Globalization.CultureInfo.InvariantCulture)))))
            return "Backdated WAC replay has a movement without its exact posted Inventory owner.";
        var transferBatchNos = histories.Where(h => h.TrxType == IvTrxTypes.StockTransfer)
            .Select(h => h.BatchNo).Distinct().ToArray();
        var isProvenNeutralSubcon = neutralSubconDispatch is not null
            && histories.Length == 1 && histories[0].Id == neutralSubconDispatch.HistoryId
            && histories[0].BatchNo == neutralSubconDispatch.BatchNo
            && transferBatchNos.Length == 1 && transferBatchNos[0] == neutralSubconDispatch.BatchNo;
        if (!isProvenNeutralSubcon && transferBatchNos.Length > 0
            && await ErpWeb.Core.Subcon.SubconCustodyGuardService.Instance.HasSubconOwnedTransferAsync(
                db, histories[0].CompanyCode, histories[0].BranchCode, transferBatchNos, cancellationToken))
            return "Backdated WAC replay cannot yet cross a subcontractor custody transfer.";
        var salesIds = histories.Where(h => h.TrxType == IvTrxTypes.SalesOut)
            .Select(h => h.Id).ToArray();
        var returnIds = histories.Where(h => h.TrxType == IvTrxTypes.CustomerReturn)
            .Select(h => h.Id).ToArray();
        if (allowBoundedProduction && (salesIds.Length > 0 || returnIds.Length > 0))
            return "Backdated receipt cannot yet replay Production and Sales dependencies together.";
        SalesReturnPermit? permittedReturn = null;
        if (returnIds.Length > 0)
        {
            var returnEvent = eventById[returnIds[0]];
            if (!allowBoundedSales || returnIds.Length != 1
                || returnEvent.ReturnOfSaleEventId is not long returnedSaleId
                || returnedSaleId <= 0 || returnedSaleId > int.MaxValue
                || !salesIds.Contains((int)returnedSaleId))
                return "Backdated WAC receipt needs one exact sale and stock-return credit note.";
            var salesAndReturn = await db.IvTrxHistories.AsNoTracking()
                .Where(h => h.Id == (int)returnedSaleId || h.Id == returnIds[0])
                .ToArrayAsync(cancellationToken);
            var sale = salesAndReturn.SingleOrDefault(h => h.Id == (int)returnedSaleId);
            if (sale?.ICode is null || salesAndReturn.Length != 2)
                return "Backdated WAC receipt has inconsistent Sales return history.";
            var checkedReturn = await CheckPostedSalesReturnAsync(db,
                sale.CompanyCode, sale.BranchCode, sale.ICode, salesAndReturn,
                events.ToDictionary(e => e.EventId, e => e.Key),
                StockCostMethods.MovingAverage, cancellationToken);
            if (checkedReturn.Error is not null || checkedReturn.Permit is null)
                return checkedReturn.Error ?? "Backdated WAC receipt has inconsistent Sales return evidence.";
            permittedReturn = checkedReturn.Permit;
            if (permittedReturn.SaleHistoryId != returnedSaleId
                || returnEvent.SalesReturnAllocationId != permittedReturn.AllocationId)
                return "Backdated WAC receipt has inconsistent Sales return cost authority.";
        }
        else if (allowBoundedSales && salesIds.Length is >= 1 and <= 2)
        {
            var sales = await db.IvTrxHistories.AsNoTracking()
                .Where(h => salesIds.Contains(h.Id)).ToArrayAsync(cancellationToken);
            foreach (var sale in sales)
            {
                var rolledBackReturn = await CheckRolledBackSalesReturnAsync(db, sale,
                    StockCostMethods.MovingAverage, cancellationToken);
                if (rolledBackReturn is not null && permittedReturn is not null)
                    return "Backdated WAC receipt needs at most one verified rolled-back Sales return.";
                permittedReturn ??= rolledBackReturn;
            }
        }
        if (salesIds.Length > 0
            && await CheckSalesReceiptTailAsync(db, salesIds,
                StockCostMethods.MovingAverage, cancellationToken, permittedReturn,
                allowAdditionalSales: permittedReturn is not null && salesIds.Length > 1) is string salesError)
            return salesError;
        return null;
    }

    private static async Task<string?> CheckSalesReceiptTailAsync(
        ErpWeb.Model.Data.AppDbContext db, int[] historyIds,
        string costMethod,
        CancellationToken cancellationToken,
        SalesReturnPermit? permittedReturn = null,
        bool allowAdditionalSales = false)
    {
        const string unsupported = "Backdated receipt replay requires a single posted delivery order with supported billing and no customer return.";
        var histories = await db.IvTrxHistories.AsNoTracking()
            .Where(h => historyIds.Contains(h.Id)).ToArrayAsync(cancellationToken);
        if (histories.Length != historyIds.Length)
            return unsupported;
        if (permittedReturn is not null
            && (costMethod != permittedReturn.CostMethod
                || !allowAdditionalSales && histories.Length != 1
                || histories.Count(h => h.Id == permittedReturn.SaleHistoryId) != 1))
            return unsupported + " Customer-return ownership is inconsistent.";

        foreach (var history in histories)
        {
            var historyReturn = history.Id == permittedReturn?.SaleHistoryId ? permittedReturn : null;
            if (string.IsNullOrWhiteSpace(history.DoNo))
            {
                if (await CheckDirectSalesInvoiceAsync(db, history,
                        costMethod, cancellationToken, historyReturn) is string invoiceError)
                    return invoiceError;
                continue;
            }
            var doNo = history.DoNo?.Trim();
            if (string.IsNullOrWhiteSpace(doNo)
                || history.TrxType != IvTrxTypes.SalesOut
                || history.EntryRole != "ORIGINAL" || history.LedgerVersion != 2
                || history.BatchStatus != IvBatchStatuses.Posted
                || history.SoLineNo is not > 0 || history.FromBalLocId is not > 0
                || history.FrStdQty is not > 0m || history.ToStdQty is > 0m
                || history.InvNo != doNo)
                return unsupported + " Shipment history does not match its delivery order.";

            var batch = await db.IvTrxBatches.AsNoTracking()
                .SingleOrDefaultAsync(b => b.CompanyCode == history.CompanyCode
                    && b.BranchCode == history.BranchCode
                    && b.BatchNo == history.BatchNo, cancellationToken);
            var shipmentLines = batch is null ? [] : await db.IvTrxBatchDetails.AsNoTracking()
                .Where(d => d.BatchId == batch.Id
                    && d.DocumentRevision == history.DocumentRevision)
                .ToArrayAsync(cancellationToken);
            var delivery = await db.SaDos.AsNoTracking()
                .Include(d => d.Details)
                .SingleOrDefaultAsync(d => d.CompanyCode == history.CompanyCode
                    && d.BranchCode == history.BranchCode && d.DoNo == doNo,
                    cancellationToken);
            var shipmentLine = shipmentLines.SingleOrDefault(d =>
                d.TrxLineNo == history.TrxLineNo);
            var line = delivery?.Details.SingleOrDefault(d =>
                d.Line == history.SoLineNo);
            if (batch is null || batch.RefNo != SaDoSpRefs.ToRefNo(doNo)
                || batch.DeletedAtUtc is not null || batch.ForceCloseDate is not null
                || batch.TrxDtTime != history.TrxDtTime
                || shipmentLine is null
                || shipmentLine.DoNo != doNo
                || shipmentLine.SoLineNo != history.SoLineNo
                || shipmentLine.ICode != history.ICode
                || shipmentLine.FromBalLocId != history.FromBalLocId
                || shipmentLine.FrStdQty != history.FrStdQty
                || delivery is null || delivery.Status != SaDoStatuses.Posted
                || delivery.DeletedAtUtc is not null
                || delivery.DoDate.Date != history.TrxDtTime.Date
                || line is null)
                return unsupported + " Shipment or delivery-order header is inconsistent.";
            if (!line.StockControl || line.Line != history.SoLineNo
                || line.ICode != history.ICode || line.StdQty != history.FrStdQty
                || line.StdUom != history.FrStdUom)
                return unsupported + " Delivery-order line is inconsistent.";
            var invoiceLines = await db.SaInvoiceDetails.AsNoTracking()
                .Where(i => i.CompanyCode == history.CompanyCode
                    && i.BranchCode == history.BranchCode
                    && i.DoNo == doNo && i.DoLine == line.Line)
                .ToArrayAsync(cancellationToken);
            var allocations = await db.SaDocApplications.AsNoTracking()
                .Where(a => a.CompanyCode == history.CompanyCode
                    && a.BranchCode == history.BranchCode
                    && a.SourceDocType == SaDocTypes.Do
                    && a.SourceDocId == doNo
                    && a.SourceLineId == line.Line)
                .ToArrayAsync(cancellationToken);
            if (delivery.BillingStatus == SaDualStatuses.None)
            {
                if (!string.IsNullOrWhiteSpace(line.InvNo)
                    || invoiceLines.Length != 0 || allocations.Length != 0)
                    return unsupported + " Delivery-order line is billed or inconsistent.";
            }
            else if (delivery.BillingStatus is SaDualStatuses.Partial or SaDualStatuses.Full)
            {
                if (invoiceLines.Length == 0 && allocations.Length == 0)
                {
                    // On a multi-line DO where another line was billed, this specific line
                    // may legitimately still be unbilled.
                    if (delivery.Details.Count == 1 || !string.IsNullOrWhiteSpace(line.InvNo))
                        return unsupported + " Delivery-order billing is inconsistent.";
                }
                else
                {
                    if (invoiceLines.Length != allocations.Length
                        || invoiceLines.Length > 20)
                        return unsupported + " Linked invoice or application count is inconsistent.";
                    var permittedNoteNo = historyReturn?.NoteNo;
                    var invNos = invoiceLines.Select(i => i.InvNo).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    var invoices = await db.SaInvoices.AsNoTracking()
                        .Where(i => i.CompanyCode == history.CompanyCode
                            && i.BranchCode == history.BranchCode
                            && invNos.Contains(i.InvNo))
                        .ToDictionaryAsync(i => i.InvNo, StringComparer.OrdinalIgnoreCase, cancellationToken);
                    var billedQty = 0m;
                    var billedStdQty = 0m;
                    foreach (var linked in invoiceLines)
                    {
                        var allocation = allocations.SingleOrDefault(a =>
                            a.TargetDocType == SaDocTypes.Inv
                            && string.Equals(a.TargetDocId, linked.InvNo, StringComparison.OrdinalIgnoreCase)
                            && a.TargetLineId == linked.Line);
                        if (!invoices.TryGetValue(linked.InvNo, out var invoice)
                            || allocation is null
                            || invoice.Status != SaInvoiceStatuses.Posted
                            || invoice.DeletedAtUtc is not null
                            || invoice.CustCode != delivery.CustCode
                            || invoice.Currency != delivery.Currency
                            || invoice.InvDate.Date < delivery.DoDate.Date
                            || invoice.InvDate.Year != delivery.DoDate.Year
                            || invoice.InvDate.Month != delivery.DoDate.Month
                            || !linked.LinkDo || !linked.StockControl
                            || linked.DoLine != line.Line || linked.ICode != line.ICode
                            || linked.Qty <= 0m || linked.StdQty <= 0m
                            || linked.StdUom != history.FrStdUom
                            || allocation.AppliedQty != linked.Qty
                            || await IvPeriodCloseGuard.EnsureOpenAsync(db,
                                history.CompanyCode, history.BranchCode, invoice.InvDate,
                                cancellationToken) is not null
                            || await db.SaCdns.AsNoTracking().AnyAsync(c =>
                                c.CompanyCode == history.CompanyCode
                                && c.BranchCode == history.BranchCode
                                && c.InvNo == invoice.InvNo
                                && (permittedNoteNo == null || c.DocNo != permittedNoteNo),
                                cancellationToken))
                            return unsupported + " Linked invoice or credit/debit note is inconsistent.";
                        billedQty += linked.Qty;
                        billedStdQty += linked.StdQty;
                    }
                    if (billedQty > line.Qty || billedStdQty > history.FrStdQty
                        || delivery.BillingStatus == SaDualStatuses.Full
                            && (billedQty != line.Qty || billedStdQty != history.FrStdQty))
                        return unsupported + " Linked invoice billed quantities do not match delivery line.";
                }
            }
            else
                return unsupported + " Delivery-order billing status is unsupported.";

            if (!await HasUnreturnedSaleFactsAsync(db, history,
                    "SA_DO", doNo, costMethod, cancellationToken,
                    historyReturn?.AllocationId,
                    historyReturn?.ReversedWacAllocation == true,
                    historyReturn?.AllocationIds))
                return unsupported + " Shipment valuation or return allocation is inconsistent.";
        }
        return null;
    }

    internal static Task<string?> CheckDirectSalesInvoiceForPurchaseReplayAsync(
        ErpWeb.Model.Data.AppDbContext db, IvTrxHistory history, CancellationToken cancellationToken,
        string costMethod = StockCostMethods.MovingAverage) =>
        CheckDirectSalesInvoiceAsync(db, history, costMethod, cancellationToken);

    internal static Task<string?> CheckDeliverySaleForPurchaseReplayAsync(
        ErpWeb.Model.Data.AppDbContext db, IvTrxHistory history, CancellationToken cancellationToken,
        string costMethod = StockCostMethods.MovingAverage) =>
        CheckSalesReceiptTailAsync(db, [history.Id], costMethod, cancellationToken);

    private static async Task<string?> CheckDirectSalesInvoiceAsync(
        ErpWeb.Model.Data.AppDbContext db, IvTrxHistory history,
        string costMethod,
        CancellationToken cancellationToken,
        SalesReturnPermit? permittedReturn = null)
    {
        const string unsupported = "Backdated receipt replay requires a single posted direct invoice with no credit/debit note or customer return.";
        var invoiceNo = history.InvNo?.Trim();
        if (string.IsNullOrWhiteSpace(invoiceNo)
            || history.TrxType != IvTrxTypes.SalesOut
            || history.EntryRole != "ORIGINAL" || history.LedgerVersion != 2
            || history.BatchStatus != IvBatchStatuses.Posted
            || history.SoLineNo is not > 0 || history.FromBalLocId is not > 0
            || history.FrStdQty is not > 0m || history.ToStdQty is > 0m)
            return unsupported + " Shipment history is inconsistent.";

        var batch = await db.IvTrxBatches.AsNoTracking()
            .SingleOrDefaultAsync(b => b.CompanyCode == history.CompanyCode
                && b.BranchCode == history.BranchCode
                && b.BatchNo == history.BatchNo, cancellationToken);
        var shipmentLines = batch is null ? [] : await db.IvTrxBatchDetails.AsNoTracking()
            .Where(d => d.BatchId == batch.Id
                && d.DocumentRevision == history.DocumentRevision)
            .ToArrayAsync(cancellationToken);
        var invoice = await db.SaInvoices.AsNoTracking().Include(i => i.Details)
            .SingleOrDefaultAsync(i => i.CompanyCode == history.CompanyCode
                && i.BranchCode == history.BranchCode && i.InvNo == invoiceNo,
                cancellationToken);
        var shipmentLine = shipmentLines.SingleOrDefault(d =>
            d.TrxLineNo == history.TrxLineNo);
        var line = invoice?.Details.SingleOrDefault(d =>
            d.Line == history.SoLineNo);
        if (batch is null || batch.RefNo != invoiceNo
            || batch.DeletedAtUtc is not null || batch.ForceCloseDate is not null
            || batch.TrxDtTime != history.TrxDtTime
            || shipmentLine is null
            || !string.IsNullOrWhiteSpace(shipmentLine.DoNo)
            || shipmentLine.InvNo != invoiceNo
            || shipmentLine.SoLineNo != history.SoLineNo
            || shipmentLine.ICode != history.ICode
            || shipmentLine.FromBalLocId != history.FromBalLocId
            || shipmentLine.FrStdQty != history.FrStdQty
            || invoice is null || invoice.Status != SaInvoiceStatuses.Posted
            || invoice.DeletedAtUtc is not null
            || invoice.InvDate.Date != history.TrxDtTime.Date
            || line is null)
            return unsupported + " Shipment or invoice header is inconsistent.";
        var permittedNoteNo = permittedReturn?.NoteNo;
        if (!line.StockControl || line.LinkDo || line.Line != history.SoLineNo
            || line.ICode != history.ICode || line.StdQty != history.FrStdQty
            || line.StdUom != history.FrStdUom
            || await db.SaCdns.AsNoTracking().AnyAsync(c =>
                c.CompanyCode == history.CompanyCode
                && c.BranchCode == history.BranchCode && c.InvNo == invoiceNo
                && (permittedNoteNo == null || c.DocNo != permittedNoteNo),
                cancellationToken))
            return unsupported + " Invoice line or credit/debit note is inconsistent.";
        if (!await HasUnreturnedSaleFactsAsync(db, history,
                "SA_INVOICE", invoiceNo, costMethod, cancellationToken,
                permittedReturn?.AllocationId,
                permittedReturn?.ReversedWacAllocation == true,
                permittedReturn?.AllocationIds))
            return unsupported + " Shipment valuation or return allocation is inconsistent.";
        return null;
    }

    private static async Task<bool> HasUnreturnedSaleFactsAsync(
        ErpWeb.Model.Data.AppDbContext db, IvTrxHistory history,
        string ownerType, string ownerNo, string costMethod,
        CancellationToken cancellationToken, long? permittedAllocationId = null,
        bool verifiedReversedWacAllocation = false,
        IReadOnlyCollection<long>? permittedAllocationIds = null)
    {
        var facts = await db.StockValuationFacts.AsNoTracking()
            .Where(f => f.CompanyCode == history.CompanyCode
                && f.BranchCode == history.BranchCode
                && f.InventoryHistoryId == history.Id)
            .ToArrayAsync(cancellationToken);
        var factIds = facts.Select(f => f.Id).ToArray();
        var active = (await StockReplayValuationGenerationResolver.ResolveAsync(
            db, history.CompanyCode, history.BranchCode, [history],
            cancellationToken))[history.Id];
        var lineText = history.SoLineNo!.Value.ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        var originals = facts.Where(f => f.StockPostingId == history.StockPostingId
            && f.OriginalValuationFactId is null
            && f.ReversesValuationFactId is null).ToArray();
        var invalidOrigins = costMethod == StockCostMethods.Fifo
            ? originals.Length == 0
                || originals.Sum(f => f.BaseQty) != history.FrStdQty
                || active.Any(f => !originals.Any(o =>
                    o.Id == (f.OriginalValuationFactId ?? f.Id)))
            : originals.Length != active.Count
                || active.Select(f => f.OriginalValuationFactId ?? f.Id)
                    .Distinct().Count() != originals.Length
                || active.Any(f => !originals.Any(o =>
                    o.Id == (f.OriginalValuationFactId ?? f.Id)
                    && o.BaseQty == f.BaseQty));
        if (invalidOrigins
            || originals.Concat(active).Any(f =>
                f.Direction != -1 || f.MovementCode != "SALE_OUT"
                || f.CostMethod != costMethod
                || f.SourceDocumentType != ownerType
                || f.SourceDocumentId != ownerNo || f.SourceDocumentNo != ownerNo
                || f.SourceDocumentLine != lineText))
            return false;
        var allocations = await db.SalesReturnCostAllocations.AsNoTracking().Where(a =>
            a.CompanyCode == history.CompanyCode && a.BranchCode == history.BranchCode
            && (factIds.Contains(a.OriginalValuationFactId)
                || a.OriginalOwnerType == ownerType
                    && a.OriginalOwnerDocumentNo == ownerNo
                    && (a.OriginalOwnerDocumentLine == null || a.OriginalOwnerDocumentLine == lineText))).ToArrayAsync(cancellationToken);
        if (allocations.Length == 0)
            return permittedAllocationId is null && !verifiedReversedWacAllocation;
        if (verifiedReversedWacAllocation)
        {
            var reversedRoots = allocations.Where(a => a.ReversesAllocationId is null).ToArray();
            return costMethod == StockCostMethods.MovingAverage && permittedAllocationId is null
                && reversedRoots.Length > 0 && reversedRoots.All(root =>
                    allocations.Count(a => a.ReversesAllocationId == root.Id) == 1);
        }
        if (permittedAllocationId is not null)
        {
            var permittedRoots = allocations.Where(a => a.ReversesAllocationId is null).ToArray();
            var activeRoots = permittedRoots.Where(root => !allocations.Any(a =>
                a.ReversesAllocationId == root.Id)).ToArray();
            return costMethod is StockCostMethods.Standard or StockCostMethods.MovingAverage
                    or StockCostMethods.Fifo
                && (permittedAllocationIds is null
                    ? activeRoots.Length == 1 && activeRoots[0].Id == permittedAllocationId
                    : costMethod == StockCostMethods.Fifo
                        && activeRoots.Select(a => a.Id).Order().SequenceEqual(permittedAllocationIds.Order()));
        }
        if (costMethod is not (StockCostMethods.MovingAverage or StockCostMethods.Standard
                or StockCostMethods.Fifo)
            || allocations.Length > 200)
            return false;

        // A completed customer-return rollback leaves immutable allocation and valuation
        // rows behind. Admit only exact, sealed reversal pairs; ambiguous or active
        // return evidence must continue to block repricing of the sale.
        var roots = allocations.Where(a => a.ReversesAllocationId is null).ToArray();
        var rootsById = roots.ToDictionary(a => a.Id);
        var hasFifoRelink = costMethod == StockCostMethods.Fifo
            && allocations.Any(a => a.ReversesAllocationId is long parent
                && rootsById.TryGetValue(parent, out var root)
                && a.ReturnValuationFactId == root.ReturnValuationFactId);
        if (hasFifoRelink)
        {
            if (roots.Length == 0 || roots.Length > 100
                || roots.Any(a => a.ReturnValuationFactId is null)
                || allocations.Any(a => a.ReversesAllocationId is long parent
                    && !rootsById.ContainsKey(parent)))
                return false;
            foreach (var group in roots.GroupBy(a => a.ReturnValuationFactId!.Value))
            {
                var groupIds = group.Select(a => a.Id).ToHashSet();
                var groupRows = allocations.Where(a => groupIds.Contains(a.Id)
                    || a.ReversesAllocationId is long parent && groupIds.Contains(parent)).ToArray();
                var returned = await db.StockValuationFacts.AsNoTracking()
                    .SingleOrDefaultAsync(f => f.Id == group.Key, cancellationToken);
                if (returned is null || !await HasExactFifoSalesReturnLineageAsync(
                        db, groupRows, history, returned, null, true, cancellationToken))
                    return false;
            }
            return true;
        }
        if (roots.Length == 0 || costMethod == StockCostMethods.Standard && roots.Length != 1
            || costMethod == StockCostMethods.Fifo && (roots.Length > 100
                || roots.Any(a => a.ReturnDocumentNo != roots[0].ReturnDocumentNo
                    || a.ReturnDocumentLine != roots[0].ReturnDocumentLine)
                || roots.GroupBy(a => a.ReturnValuationFactId).Any(g =>
                    g.Select(a => a.OriginalValuationFactId).Distinct().Count() != g.Count()
                    || g.Select(a => a.ReturnCostingRevision).Distinct().Count() != 1)))
            return false;
        var rootIds = roots.Select(a => a.Id).ToArray();
        var reversals = await db.SalesReturnCostAllocations.AsNoTracking()
            .Where(a => a.ReversesAllocationId != null
                && rootIds.Contains(a.ReversesAllocationId.Value))
            .ToArrayAsync(cancellationToken);
        if (reversals.Length != roots.Length
            || reversals.GroupBy(a => a.ReversesAllocationId).Any(g => g.Count() != 1))
            return false;
        var knownIds = rootIds.Concat(reversals.Select(a => a.Id)).ToHashSet();
        if (allocations.Length != knownIds.Count
            || allocations.Any(a => !knownIds.Contains(a.Id))
            || allocations.Any(a => a.ReturnValuationFactId is null))
            return false;
        var reversalIds = reversals.Select(a => a.Id).ToArray();
        if (await db.SalesReturnCostAllocations.AsNoTracking().AnyAsync(a =>
                a.ReversesAllocationId != null
                && reversalIds.Contains(a.ReversesAllocationId.Value), cancellationToken))
            return false;

        var returnFactIds = allocations.Select(a => a.ReturnValuationFactId!.Value)
            .Distinct().ToArray();
        var returnFacts = await db.StockValuationFacts.AsNoTracking()
            .Include(f => f.StockPosting)
            .Include(f => f.InventoryHistory)
            .Where(f => returnFactIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, cancellationToken);
        if (returnFacts.Count != returnFactIds.Length)
            return false;
        var reversalByRoot = reversals.ToDictionary(a => a.ReversesAllocationId!.Value);
        foreach (var root in roots)
        {
            var reversal = reversalByRoot[root.Id];
            var originalFact = returnFacts[root.ReturnValuationFactId!.Value];
            var reversalFact = returnFacts[reversal.ReturnValuationFactId!.Value];
            var originalPosting = originalFact.StockPosting;
            var reversalPosting = reversalFact.StockPosting;
            var returnHistory = originalFact.InventoryHistory;
            var reference = returnHistory?.RefNo?.Trim();
            var returnNo = string.IsNullOrWhiteSpace(reference)
                ? originalPosting?.SourceDocumentNo
                : reference.StartsWith("CN/", StringComparison.OrdinalIgnoreCase)
                    ? reference[3..] : reference;
            if (!factIds.Contains(root.OriginalValuationFactId)
                || root.OriginalOwnerType != ownerType
                || root.OriginalOwnerDocumentNo != ownerNo
                || root.OriginalOwnerDocumentLine != lineText
                || root.ReturnDocumentLine <= 0 || root.ReturnedBaseQty <= 0m
                || root.ReturnedCostAmount < 0m
                || root.ReturnDocumentType != "SA_CDN"
                || string.IsNullOrWhiteSpace(root.ReturnDocumentNo)
                || root.ReturnDocumentNo != returnNo
                || returnHistory is null || returnHistory.LedgerVersion != 2
                || returnHistory.EntryRole != "ORIGINAL"
                || returnHistory.CompanyCode != history.CompanyCode
                || returnHistory.BranchCode != history.BranchCode
                || returnHistory.ICode != history.ICode
                || returnHistory.TrxType != IvTrxTypes.CustomerReturn
                || returnHistory.TrxLineNo != root.ReturnDocumentLine
                || returnHistory.StockPostingId != root.StockPostingId
                || returnHistory.LedgerEpochId != originalFact.LedgerEpochId
                || returnHistory.ToStdQty != originalFact.BaseQty
                || reversal.CompanyCode != root.CompanyCode
                || reversal.BranchCode != root.BranchCode
                || reversal.ReturnDocumentType != root.ReturnDocumentType
                || reversal.ReturnDocumentNo != root.ReturnDocumentNo
                || reversal.ReturnDocumentLine != root.ReturnDocumentLine
                || reversal.ReturnCostingRevision != root.ReturnCostingRevision
                || reversal.OriginalValuationFactId != root.OriginalValuationFactId
                || reversal.OriginalOwnerType != root.OriginalOwnerType
                || reversal.OriginalOwnerDocumentNo != root.OriginalOwnerDocumentNo
                || reversal.OriginalOwnerDocumentLine != root.OriginalOwnerDocumentLine
                || reversal.ReturnedBaseQty != root.ReturnedBaseQty
                || reversal.ReturnedCostAmount != root.ReturnedCostAmount
                || originalFact.CompanyCode != history.CompanyCode
                || originalFact.BranchCode != history.BranchCode
                || originalFact.ItemCode != history.ICode
                || originalFact.CostMethod != costMethod
                || originalFact.Direction != 1 || originalFact.MovementCode != "SALE_RETURN_IN"
                || originalFact.ValuationStatus != StockValuationStatuses.Valued
                || originalFact.ReversesValuationFactId is not null
                || originalFact.StockPostingId != root.StockPostingId
                || originalPosting is null || originalPosting.SealedAtUtc is null
                || originalPosting.CompanyCode != originalFact.CompanyCode
                || originalPosting.BranchCode != originalFact.BranchCode
                || originalPosting.LedgerEpochId != originalFact.LedgerEpochId
                || originalPosting.SourceModule != "INVENTORY"
                || originalPosting.SourceDocumentType != IvTrxTypes.CustomerReturn
                || originalPosting.PostingRole != "PRIMARY"
                || originalPosting.DocumentRevision != root.ReturnCostingRevision
                || reversalFact.CompanyCode != originalFact.CompanyCode
                || reversalFact.BranchCode != originalFact.BranchCode
                || reversalFact.ItemCode != originalFact.ItemCode
                || reversalFact.LedgerEpochId != originalFact.LedgerEpochId
                || reversalFact.CostMethod != originalFact.CostMethod
                || reversalFact.Direction != -1
                || reversalFact.MovementCode != "SALE_RETURN_IN_REVERSAL"
                || reversalFact.BaseQty != originalFact.BaseQty
                || reversalFact.CostAmount != originalFact.CostAmount
                || reversalFact.ReversesValuationFactId != originalFact.Id
                || reversalFact.ValuationStatus != StockValuationStatuses.Reversed
                || reversalFact.StockPostingId != reversal.StockPostingId
                || reversalPosting is null || reversalPosting.SealedAtUtc is null
                || reversalFact.InventoryHistory is null
                || reversalFact.InventoryHistory.EntryRole != "REVERSAL"
                || reversalFact.InventoryHistory.ReversesHistoryId != returnHistory.Id
                || reversalFact.InventoryHistory.StockPostingId != reversalPosting.Id
                || reversalPosting.CompanyCode != originalPosting.CompanyCode
                || reversalPosting.BranchCode != originalPosting.BranchCode
                || reversalPosting.LedgerEpochId != originalPosting.LedgerEpochId
                || reversalPosting.PostingRole != "REVERSAL"
                || reversalPosting.ReversesPostingId != originalPosting.Id
                || reversalPosting.SourceModule != originalPosting.SourceModule
                || reversalPosting.SourceDocumentType != originalPosting.SourceDocumentType
                || reversalPosting.SourceDocumentId != originalPosting.SourceDocumentId
                || reversalPosting.SourceDocumentNo != originalPosting.SourceDocumentNo
                || reversalPosting.DocumentRevision != reversal.ReturnCostingRevision)
                return false;
            if (costMethod is StockCostMethods.Standard or StockCostMethods.Fifo)
            {
                var saleFact = facts.SingleOrDefault(f => f.Id == root.OriginalValuationFactId);
                if (saleFact is null || saleFact.BaseQty <= 0m
                    || saleFact.Direction != -1 || saleFact.MovementCode != "SALE_OUT"
                    || saleFact.ValuationStatus != StockValuationStatuses.Valued
                    || saleFact.CostMethod != costMethod
                    || saleFact.SourceDocumentType != ownerType
                    || saleFact.SourceDocumentNo != ownerNo
                    || saleFact.SourceDocumentLine != lineText
                    || root.ReturnedBaseQty > saleFact.BaseQty
                    || root.ReturnedCostAmount != StockLedgerPrecision.Money(
                        saleFact.CostAmount * root.ReturnedBaseQty / saleFact.BaseQty)
                    || costMethod == StockCostMethods.Fifo
                        && originalFact.ValuationSource != StockValuationSources.OriginalSaleReturn
                    || costMethod == StockCostMethods.Standard
                        && (originalFact.ValuationSource != StockValuationSources.Standard
                            || !await HasExactStandardReturnVarianceReversalAsync(db, root, reversal,
                                originalFact, reversalFact, cancellationToken)))
                    return false;
            }
        }
        foreach (var group in roots.GroupBy(a => a.ReturnValuationFactId!.Value))
        {
            var fact = returnFacts[group.Key];
            if (group.Sum(a => a.ReturnedBaseQty) != fact.BaseQty
                || costMethod is StockCostMethods.MovingAverage or StockCostMethods.Fifo
                    && group.Sum(a => a.ReturnedCostAmount) != fact.CostAmount)
                return false;
        }
        var originalReturnFactIds = roots.Select(a => a.ReturnValuationFactId!.Value)
            .Distinct().ToArray();
        var factReversals = await db.StockValuationFacts.AsNoTracking()
            .Where(f => f.ReversesValuationFactId != null
                && originalReturnFactIds.Contains(f.ReversesValuationFactId.Value))
            .Select(f => new { f.Id, f.ReversesValuationFactId })
            .ToArrayAsync(cancellationToken);
        return factReversals.Length == originalReturnFactIds.Length
            && factReversals.All(f => reversals.Any(a => a.ReturnValuationFactId == f.Id
                && roots.Any(root => root.Id == a.ReversesAllocationId
                    && root.ReturnValuationFactId == f.ReversesValuationFactId)));
    }
}
