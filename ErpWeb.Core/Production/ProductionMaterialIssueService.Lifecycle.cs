using ErpWeb.Core.Inventory;
using ErpWeb.Core.Services;
using ErpWeb.Core.Transactions;
using ErpWeb.Core.Menus;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed partial class ProductionMaterialIssueService
{
    public Task<IvMasterOperationResult<ProductionMaterialIssueBatchActionResult>> DeleteAsync(
        IReadOnlyList<int> batchNos, CancellationToken cancellationToken = default) =>
        ChangeDraftsAsync(batchNos, delete: true, PermissionCodes.Delete, cancellationToken);

    public Task<IvMasterOperationResult<ProductionMaterialIssueBatchActionResult>> CancelAsync(
        IReadOnlyList<int> batchNos, CancellationToken cancellationToken = default) =>
        ChangeDraftsAsync(batchNos, delete: false, PermissionCodes.Cancel, cancellationToken);

    private async Task<IvMasterOperationResult<ProductionMaterialIssueBatchActionResult>> ChangeDraftsAsync(
        IReadOnlyList<int> batchNos, bool delete, string permission, CancellationToken ct)
    {
        if (!await _access.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Access, ct)
            || !await _access.CanAsync(MenuCodes.PlanningMaterialIssue, permission, ct))
            return IvMasterOperationResult<ProductionMaterialIssueBatchActionResult>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");
        var scope = _tenant.TryWriteScope();
        if (scope is null || string.IsNullOrWhiteSpace(scope.BranchCode))
            return IvMasterOperationResult<ProductionMaterialIssueBatchActionResult>.Fail(IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");
        var items = new List<ProductionMaterialIssueBatchActionItem>();
        foreach (var batchNo in batchNos.Where(x => x > 0).Distinct())
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var batch = await LockIssueBatchAsync(db, scope.CompanyCode, scope.BranchCode!, batchNo, ct);
            var link = await LockIssueLinkByBatchAsync(db, scope.CompanyCode, scope.BranchCode!, batchNo, ct);
            if (batch is null || link is null)
            {
                items.Add(new() { BatchNo = batchNo, Succeeded = false, Message = "Only a NEW draft can be changed." });
                continue;
            }
            if (delete && batch.DeletedAtUtc is not null)
            {
                items.Add(new() { BatchNo = batchNo, Succeeded = true });
                await tx.CommitAsync(ct);
                continue;
            }
            if (!delete && (batch.BatchStatus != IvBatchStatuses.New || link.Status != ProductionPostingLinkStatuses.Draft))
            {
                items.Add(new() { BatchNo = batchNo, Succeeded = false, Message = "Only a NEW draft can be changed." });
                continue;
            }
            var maps = await db.ProductionMaterialIssueLines.Where(x => x.PostingLinkId == link.Uid).ToListAsync(ct);
            foreach (var materialId in maps.Select(x => x.WorkOrderMaterialId).Distinct().OrderBy(x => x))
                await LockMaterialAsync(db, materialId, ct);
            if (delete)
            {
                var decision = await TransactionDeleteApplicator.DecideAsync(
                    db,
                    new TransactionDeleteSubject(
                        scope.CompanyCode, scope.BranchCode!,
                        TransactionDeleteOwnerTypes.ProductionMaterialIssue,
                        batch.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        batch.BatchNo.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ct);
                if (decision.Mode == TransactionDeleteMode.Block)
                {
                    items.Add(new()
                    {
                        BatchNo = batchNo,
                        Succeeded = false,
                        Message = decision.BlockingReason ?? TransactionDeleteMessages.NotDeletableStatus
                    });
                    continue;
                }

                if (decision.Mode == TransactionDeleteMode.ArchiveHistorical)
                {
                    InventoryBatchRetention.Archive(batch, scope.UserId, null);
                }
                else
                {
                    var details = await db.IvTrxBatchDetails.Where(x => x.BatchId == batch.Id).ToListAsync(ct);
                    db.ProductionMaterialIssueLines.RemoveRange(maps);
                    await db.SaveChangesAsync(ct);
                    db.IvTrxBatchDetails.RemoveRange(details);
                    db.ProductionPostingLinks.Remove(link);
                    db.IvTrxBatches.Remove(batch);
                }
            }
            else
            {
                batch.BatchStatus = IvBatchStatuses.Cancelled;
                batch.ModifiedDate = _clock.Now;
                batch.ModifiedBy = scope.UserId.Length > 10 ? scope.UserId[..10] : scope.UserId;
                link.Status = ProductionPostingLinkStatuses.Cancelled;
                link.CompletedDate = _clock.Now;
                link.ResultCode = "CANCELLED";
                link.ResultMessage = "Draft cancelled.";
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            items.Add(new() { BatchNo = batchNo, Succeeded = true });
        }
        var result = new ProductionMaterialIssueBatchActionResult { Batches = items,
            SucceededCount = items.Count(x => x.Succeeded), FailedCount = items.Count(x => !x.Succeeded) };
        return IvMasterOperationResult<ProductionMaterialIssueBatchActionResult>.Ok(result);
    }

    public async Task<IvMasterOperationResult<ProductionMaterialIssueBatchActionResult>> PostAsync(
        IReadOnlyList<int> batchNos, CancellationToken cancellationToken = default)
    {
        if (_stockPosting is null || _inventoryPosting is null)
            return IvMasterOperationResult<ProductionMaterialIssueBatchActionResult>.Fail(IvMasterErrorCode.Validation, "Posting dependencies are unavailable.");
        if (!await _access.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Access, cancellationToken)
            || !await _access.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Post, cancellationToken))
            return IvMasterOperationResult<ProductionMaterialIssueBatchActionResult>.Fail(IvMasterErrorCode.AccessDenied, "Access denied.");
        var selected = batchNos.Where(x => x > 0).Distinct().ToArray();
        if (selected.Length == 0 || selected.Length > IvPostingLimits.MaxPostSelection)
            return IvMasterOperationResult<ProductionMaterialIssueBatchActionResult>.Fail(IvMasterErrorCode.Validation, $"Select between 1 and {IvPostingLimits.MaxPostSelection} batches.");
        var scope = _tenant.TryWriteScope();
        if (scope is null || string.IsNullOrWhiteSpace(scope.BranchCode))
            return IvMasterOperationResult<ProductionMaterialIssueBatchActionResult>.Fail(IvMasterErrorCode.InvalidScope, "A company, branch and user scope is required.");
        var results = new List<ProductionMaterialIssueBatchActionItem>();
        foreach (var batchNo in selected)
        {
            var outcome = await PostDraftBatchAsync(scope.CompanyCode, scope.BranchCode!, scope.UserId, batchNo, cancellationToken);
            results.Add(new()
            {
                BatchNo = batchNo,
                Succeeded = outcome.Message is null,
                Message = outcome.Message,
                OperatorError = outcome.OperatorError
            });
        }
        return IvMasterOperationResult<ProductionMaterialIssueBatchActionResult>.Ok(new ProductionMaterialIssueBatchActionResult
        {
            Batches = results, SucceededCount = results.Count(x => x.Succeeded), FailedCount = results.Count(x => !x.Succeeded)
        });
    }

    private async Task<ProductionPostingFailure> PostDraftBatchAsync(string company, string branch, string userId, int batchNo, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        ErpWeb.Core.StockLedger.StockPostingContext? activePosting = null;
        var postingCompleted = false;
        try
        {
            await new ErpWeb.Core.StockLedger.BranchStockTransactionLock().AcquireAsync(db, company, branch, ct);
            var batch = await LockIssueBatchAsync(db, company, branch, batchNo, ct);
            var link = await LockIssueLinkByBatchAsync(db, company, branch, batchNo, ct);
            if (batch?.DeletedAtUtc is not null)
                return TransactionLifecycleGuard.ArchivedError(batch.DeletedAtUtc, "This material issue");
            if (batch is null || link is null || batch.BatchStatus != IvBatchStatuses.New || link.Status != ProductionPostingLinkStatuses.Draft)
                return "Only a NEW material issue draft can be posted.";
            var order = db.Database.IsSqlServer()
                ? await db.ProductionWorkOrders.FromSqlInterpolated($@"SELECT * FROM dbo.PrWorkOrder WITH (UPDLOCK, HOLDLOCK) WHERE UID={link.WorkOrderId}").SingleOrDefaultAsync(ct)
                : await db.ProductionWorkOrders.SingleOrDefaultAsync(x => x.Uid == link.WorkOrderId, ct);
            if (order is null || order.Status is not (ProductionWorkOrderStatuses.Released or ProductionWorkOrderStatuses.InProgress))
                return "Work Order status does not allow material issue.";
            if (link.SnapshotRevision != order.SnapshotRevision || link.SnapshotHash != order.SnapshotHash)
                return "The Work Order snapshot changed after this draft was saved.";
            if (link.ProductionQtyThisIssue is null)
                return "This material issue draft was created before Desired Output became mandatory. Edit the draft, apply Desired Output, and save it again before posting.";
            var maps = await db.ProductionMaterialIssueLines.Where(x => x.PostingLinkId == link.Uid).OrderBy(x => x.InventoryTrxLineNo).ToListAsync(ct);
            var mappedDetailIds = maps.Select(x => x.InventoryBatchDetailId).ToArray();
            var details = await db.IvTrxBatchDetails.Where(x => x.BatchId == batch.Id && mappedDetailIds.Contains(x.Id))
                .OrderBy(x => x.TrxLineNo).ToListAsync(ct);
            if (maps.Count == 0 || maps.Count != details.Count || maps.Select(x => x.WorkOrderOperationId).Distinct().Count() != 1)
                return "The draft allocation map is incomplete or mixes operations.";
            if (maps.Any(x => x.DocumentRevision != link.DocumentRevision)
                || details.Any(x => x.DocumentRevision != link.DocumentRevision))
                return "The draft allocation map does not match the current inventory issue generation.";
            var workOrderOperationId = maps[0].WorkOrderOperationId;
            var operation = await db.ProductionWorkOrderOperations.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Uid == workOrderOperationId && x.WorkOrderId == link.WorkOrderId, ct);
            if (operation is null || operation.PlannedOutputQty <= 0m)
                return "The selected operation is missing or has an invalid planned output quantity.";
            var routeSteps = await db.ProductionWorkOrderRouteSteps.AsNoTracking()
                .Where(x => x.WorkOrderId == order.Uid).ToListAsync(ct);
            var operations = await db.ProductionWorkOrderOperations.AsNoTracking()
                .Where(x => x.WorkOrderId == order.Uid).ToListAsync(ct);
            var eligibility = _operationEligibility.Evaluate(operation, routeSteps, operations);
            if (!eligibility.IsEligible)
                return eligibility.BlockingReason ?? "The selected operation is blocked by the Work Order execution sequence.";
            var storedDesired = IvQty.Round(link.ProductionQtyThisIssue.Value);
            if (storedDesired <= 0m || storedDesired > operation.PlannedOutputQty)
                return "Persisted Desired Output is invalid for the selected operation planned output.";
            var activeBasis = await LoadActiveBasisByOperationAsync(db, company, branch, order.Uid, batchNo, ct);
            var basis = activeBasis.GetValueOrDefault(workOrderOperationId, OperationBasisTotals.Empty);
            var requirements = await WorkOrderMaterialRequirementResolver.LoadAsync(db, operation, ct);
            if (requirements.HasChanges && basis.OpenDraft > 0m)
                return "An overlapping material issue draft exists on this operation. Resolve it before posting.";
            if (requirements.IsBeforeCutover(batch.TrxDtTime))
                return "The issue date is before the approved material cutover.";
            if (requirements.HasActiveCutover && await HasLaterActiveIssueAsync(db, operation.Uid, batch.TrxDtTime, ct))
                return "The issue date precedes an active issue on this operation. Use a date at or after the latest posted issue.";
            if (IvQty.Round(basis.SupplyAdjustedPosted + basis.OpenDraft + storedDesired) > IvQty.Round(operation.PlannedOutputQty))
                return $"Material Requirement Basis Qty exceeds the remaining operation planning basis of "
                    + $"{Math.Max(operation.PlannedOutputQty - basis.SupplyAdjustedPosted - basis.OpenDraft, 0m):n4}.";
            var materialIds = maps.Select(x => x.WorkOrderMaterialId).Distinct().OrderBy(x => x).ToArray();
            var materials = new Dictionary<long, ProductionWorkOrderMaterial>();
            foreach (var id in materialIds)
            {
                var material = await LockMaterialAsync(db, id, ct);
                if (material is null || material.WorkOrderId != order.Uid || ValidateMaterialPolicy(material) is not null)
                    return "A frozen Process BOM material is no longer eligible.";
                materials[id] = material;
            }
            var facts = await ProductionMaterialExecutionFacts.ReadAsync(db, company, branch, materialIds, ct);
            var otherDrafts = await (from map in db.ProductionMaterialIssueLines.AsNoTracking()
                join otherLink in db.ProductionPostingLinks.AsNoTracking() on map.PostingLinkId equals otherLink.Uid
                join otherBatch in db.IvTrxBatches.AsNoTracking() on map.InventoryBatchId equals otherBatch.Id
                where materialIds.Contains(map.WorkOrderMaterialId) && map.InventoryBatchNo != batchNo
                    && otherLink.Status == ProductionPostingLinkStatuses.Draft && otherBatch.BatchStatus == IvBatchStatuses.New
                    && otherBatch.DeletedAtUtc == null
                select new { map.WorkOrderMaterialId, map.IssueQty }).ToListAsync(ct);
            foreach (var group in maps.GroupBy(x => x.WorkOrderMaterialId))
            {
                var material = materials[group.Key];
                var execution = facts.GetValueOrDefault(group.Key, ProductionMaterialExecutionTotals.Empty);
                var other = otherDrafts.Where(x => x.WorkOrderMaterialId == group.Key).Sum(x => x.IssueQty);
                var issueQty = IvQty.Round(group.Sum(x => x.IssueQty));
                var remainingWo = IvQty.Round(Math.Max(requirements.IssueCap(material) - execution.EffectiveSupplyQty - other, 0m));
                var standardForDesired = requirements.IssueStandardQty(material, operation, basis.SupplyAdjustedPosted, storedDesired);
                var desiredMax = ProductionMaterialExecutionCalc.MaxForProductionQty(standardForDesired, material.Tolerance);
                if (issueQty > desiredMax)
                    return $"Material {material.ComponentCode} exceeds its Desired Output maximum of {desiredMax:n4}.";
                if (issueQty > standardForDesired
                    && group.Any(x => string.IsNullOrWhiteSpace(x.ExcessIssueReason)))
                    return $"Material {material.ComponentCode} exceeds its standard BOM quantity {standardForDesired:n4}; an Excess Issue Reason is required.";
                if (issueQty > remainingWo)
                    return $"Material {material.ComponentCode} exceeds its issue tolerance.";
            }
            if (TransactionPostingDateGuard.FutureDateError(batch.TrxDtTime, _clock.Today) is string futureDateError)
                return futureDateError;
            if (await IvPeriodCloseGuard.EnsureOpenAsync(db, company, branch, batch.TrxDtTime, ct) is string periodError)
                return periodError;
            var (replayPlan, _, replayError) = await _inventoryPosting!.PrepareStockReturnCdnReplayInTransactionAsync(
                db, company, branch, batchNo, reversal: false, ct, IvTrxTypes.IssueToProduction);
            if (replayError is not null)
                return replayError;
            var ledger = await _inventoryPosting!.BeginPostingInTransactionAsync(
                db, company, branch, batchNo, false, batch.TrxDtTime, ct)
                ?? new ErpWeb.Core.StockLedger.StockPostingBeginResult(false, false, null, null);
            if (ledger.Error is not null) return ledger.Error.Message;
            if (ledger.WasReplay)
                return "A sealed V2 posting already exists for this Issue to Production request, but the Production document is not marked posted. Posting was not repeated. Run posting reconciliation.";
            if (!ledger.LedgerEnabled || ledger.Context is null)
                return "Issue to Production requires an active V2 stock ledger for this company/branch.";
            var ledgerContext = ledger.Context;
            activePosting = ledgerContext;
            // The production link is part of valuation lineage and must be present before
            // the inventory writer creates histories/facts.
            ledgerContext.Posting.ProductionPostingLinkId = link.Uid;
            var balanceIds = details.Select(x => x.FromBalLocId!.Value).Distinct().ToArray();
            var sliceKeys = await db.IvBalLocs.AsNoTracking().Where(x => balanceIds.Contains(x.Id))
                .Select(x => new { x.Id, Key = new IvStockSliceKey(x.CompanyCode, x.BranchCode, x.ICode, x.WhCode, x.LocCode, x.LotNo, x.IStatus) }).ToListAsync(ct);
            var locked = new Dictionary<int, IvBalLocLockResult>();
            foreach (var slice in sliceKeys.OrderBy(x => x.Key))
            {
                var balance = await _stockPosting!.LockBalLocByIdForTenantAsync(db, slice.Id, company, branch, ct);
                if (balance is null) return "A selected stock balance is unavailable.";
                locked[balance.Id] = balance;
            }
            var asOf = await new InventoryAsOfStockService().GetAsync(db, company, branch, balanceIds, batch.TrxDtTime, ct);
            foreach (var used in details.GroupBy(x => x.FromBalLocId!.Value))
                if (!asOf.TryGetValue(used.Key, out var stock) || IvQty.Round(used.Sum(x => x.FrStdQty ?? 0m)) > stock.UsableBaseQty)
                    return $"Insufficient current/as-of stock on balance {used.Key}.";
            var itemCodes = materials.Values.Select(x => x.ComponentCode).Distinct().ToArray();
            var masters = await db.IvStockMasters.AsNoTracking().Where(x => x.CompanyCode == company && itemCodes.Contains(x.ICode))
                .ToDictionaryAsync(x => x.ICode, StringComparer.OrdinalIgnoreCase, ct);
            foreach (var map in maps)
            {
                var detail = details.Single(x => x.Id == map.InventoryBatchDetailId);
                var material = materials[map.WorkOrderMaterialId];
                var balance = locked[detail.FromBalLocId!.Value];
                if (!masters.TryGetValue(material.ComponentCode, out var master) || !master.IsActive || !master.StockControl
                    || balance.ICode != material.ComponentCode || balance.WhCode != material.WarehouseCode
                    || balance.IStatus != IvItemStatuses.Active)
                    return $"Stock balance {balance.Id} is no longer eligible for {material.ComponentCode}.";
                if (!string.IsNullOrWhiteSpace(balance.StdUom)
                    && !string.Equals(balance.StdUom, material.BaseUom, StringComparison.OrdinalIgnoreCase))
                    return $"Stock balance {balance.Id} UOM '{balance.StdUom}' does not match material base UOM '{material.BaseUom}'.";
                if (master.LotControl)
                {
                    var lot = balance.LotId.HasValue
                        ? await db.IvLots.AsNoTracking().SingleOrDefaultAsync(x => x.Id == balance.LotId && x.CompanyCode == company, ct)
                        : null;
                    if (lot is null || !lot.IsActive || string.IsNullOrWhiteSpace(balance.LotNo) || lot.ExpiryDate?.Date < batch.TrxDtTime.Date)
                        return $"Stock balance {balance.Id} has an invalid or expired lot.";
                }
            }
            foreach (var balanceId in details
                .Select(x => x.FromBalLocId!.Value)
                .Distinct()
                .OrderBy(x => x))
            {
                if (ProductionCostReadiness.InventoryBalanceError(locked[balanceId]) is { } costError)
                    return costError;
            }
            var now = _clock.Now;
            var user = userId.Length > 10 ? userId[..10] : userId;
            IvInventoryPostingBatchResult posted;
            if (replayPlan is not null)
            {
                link.Status = ProductionPostingLinkStatuses.Pending;
                ProductionMaterialMovement? replayedMovement = null;
                posted = await _inventoryPosting!.PostStockReturnCdnReplayInTransactionAsync(
                    ledgerContext, db, company, branch, user, batchNo, replayPlan, ct,
                    async (historyId, innerCt) =>
                    {
                        var history = await db.IvTrxHistories.AsNoTracking()
                            .SingleAsync(x => x.Id == historyId, innerCt);
                        var map = maps.Single();
                        var detail = details.Single(x => x.Id == map.InventoryBatchDetailId);
                        var material = materials[map.WorkOrderMaterialId];
                        var movement = new ProductionMaterialMovement
                        {
                            CompanyCode = company,
                            BranchCode = branch,
                            WorkOrderId = order.Uid,
                            WorkOrderMaterialId = material.Uid,
                            WorkOrderOperationId = map.WorkOrderOperationId,
                            MovementType = ProductionMaterialMovementTypes.Issue,
                            MovementDate = batch.TrxDtTime,
                            ItemCode = material.ComponentCode,
                            Qty = map.IssueQty,
                            Uom = material.RequiredUom!,
                            BaseQty = map.BaseQty,
                            BaseUom = material.BaseUom!,
                            ConversionFactorToBase = material.ConversionFactorToBase,
                            WarehouseCode = history.FrWarehouse ?? "",
                            LocationCode = history.FrLocation ?? "",
                            LotNo = history.FrLotNo ?? "",
                            LotId = history.FromLotId,
                            FromBalLocId = history.FromBalLocId!.Value,
                            ItemStatus = history.IStatus ?? "",
                            InventoryBatchId = batch.Id,
                            InventoryBatchNo = batchNo,
                            InventoryBatchDetailId = detail.Id,
                            InventoryTrxLineNo = detail.TrxLineNo,
                            InventoryHistoryId = history.Id,
                            InventoryPostingOperationId = batch.PostingOperationId?.ToString("N"),
                            UnitCost = 0m,
                            TotalCost = 0m,
                            PostingLinkId = link.Uid,
                            StockPostingId = ledgerContext.Posting.Id,
                            SourceLineId = detail.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            SplitOrdinal = 0,
                            Remarks = batch.Remarks,
                            CreatedDate = now,
                            CreatedBy = user
                        };
                        db.ProductionMaterialMovements.Add(movement);
                        await db.SaveChangesAsync(innerCt);
                        replayedMovement = movement;
                        return new ErpWeb.Core.StockLedger.StockReplayProductionIssueLineage(
                            movement.Uid, movement.WorkOrderId, movement.WorkOrderOperationId, link.Uid);
                    });
                if (!posted.Succeeded) return posted.ErrorMessage ?? "Inventory posting failed.";
                await db.SaveChangesAsync(ct);
                if (replayedMovement is null || replayedMovement.InventoryHistoryId is not int replayHistoryId)
                    return "Replayed material issue movement was not created.";
                var replayFacts = await db.StockValuationFacts.AsNoTracking()
                    .Where(x => x.StockPostingId == ledgerContext.Posting.Id
                        && x.InventoryHistoryId == replayHistoryId
                        && x.Direction < 0
                        && x.MovementCode == "PRODUCTION_MATERIAL_OUT"
                        && x.ValuationStatus == StockValuationStatuses.Valued)
                    .ToListAsync(ct);
                var replayFactQty = IvQty.Round(replayFacts.Sum(x => x.BaseQty));
                if (replayFacts.Count == 0 || replayFactQty != replayedMovement.BaseQty || replayedMovement.BaseQty <= 0m)
                    return "Replayed material issue does not reconcile to V2 valuation facts.";
                replayedMovement.TotalCost = StockLedgerPrecision.Money(replayFacts.Sum(x => x.CostAmount));
                replayedMovement.UnitCost = StockLedgerPrecision.Money(replayedMovement.TotalCost / replayedMovement.BaseQty);
                replayedMovement.InventoryPostingOperationId = posted.OperationId?.ToString("N");
                await db.SaveChangesAsync(ct);
            }
            else
            {
                foreach (var detail in details)
                    detail.UnitPrice = locked[detail.FromBalLocId!.Value].UnitPrice;
                link.Status = ProductionPostingLinkStatuses.Pending;
                posted = await _inventoryPosting!.PostStockOutInTransactionAsync(ledgerContext, db, company, branch,
                    user, batchNo, IvTrxTypes.IssueToProduction, ct);
                if (!posted.Succeeded) return posted.ErrorMessage ?? "Inventory posting failed.";
                await db.SaveChangesAsync(ct);
                var historyQuery = db.IvTrxHistories.Where(x => x.CompanyCode == company && x.BranchCode == branch
                    && x.BatchNo == batchNo && x.StockPostingId == ledgerContext.Posting.Id);
                var histories = await historyQuery.ToListAsync(ct);
                if (histories.Count != details.Count) return "Inventory history did not match every draft allocation.";
                foreach (var map in maps)
                {
                    var detail = details.Single(x => x.Id == map.InventoryBatchDetailId);
                    var history = histories.Single(x => x.TrxLineNo == detail.TrxLineNo);
                    var material = materials[map.WorkOrderMaterialId];
                    db.ProductionMaterialMovements.Add(new ProductionMaterialMovement { CompanyCode = company, BranchCode = branch,
                        WorkOrderId = order.Uid, WorkOrderMaterialId = material.Uid, WorkOrderOperationId = map.WorkOrderOperationId,
                        MovementType = ProductionMaterialMovementTypes.Issue, MovementDate = batch.TrxDtTime,
                        ItemCode = material.ComponentCode, Qty = map.IssueQty, Uom = material.RequiredUom!, BaseQty = map.BaseQty,
                        BaseUom = material.BaseUom!, ConversionFactorToBase = material.ConversionFactorToBase,
                        WarehouseCode = history.FrWarehouse ?? "", LocationCode = history.FrLocation ?? "", LotNo = history.FrLotNo ?? "",
                        LotId = history.FromLotId, FromBalLocId = history.FromBalLocId!.Value, ItemStatus = history.IStatus ?? "",
                        InventoryBatchId = batch.Id, InventoryBatchNo = batchNo, InventoryBatchDetailId = detail.Id,
                        InventoryTrxLineNo = detail.TrxLineNo, InventoryHistoryId = history.Id,
                        InventoryPostingOperationId = posted.OperationId?.ToString("N"), UnitCost = 0m,
                        TotalCost = 0m, PostingLinkId = link.Uid,
                        Remarks = batch.Remarks, CreatedDate = now, CreatedBy = user });
                }
                await db.SaveChangesAsync(ct);
                await StampProductionMaterialIdentityAsync(ledgerContext, link.Uid, ct);
                await _inventoryPosting.ValuePostingInTransactionAsync(ledgerContext, ct);
            }
            var allFacts = await ProductionMaterialExecutionFacts.ReadAsync(db, company, branch, materialIds, ct);
            foreach (var material in materials.Values)
            {
                var execution = allFacts.GetValueOrDefault(material.Uid, ProductionMaterialExecutionTotals.Empty);
                material.IssuedQty = execution.EffectiveIssuedQty;
                material.ReturnedQty = execution.EffectiveReturnedQty;
                material.ConsumedQty = execution.EffectiveConsumedQty;
                material.ModifiedDate = now; material.ModifiedBy = user;
            }
            await CreateMaterialInLotsAsync(ledgerContext, order, link, now, user, ct);
            await StampIssueLedgerFactsAsync(ledgerContext, link.Uid, ct);
            TestHookAfterIssueValuation?.Invoke();
            await ProductionPostingInvariant.AssertIssueVerifiedAsync(ledgerContext, link.Uid, ct);
            var fromStatus = order.Status;
            if (order.Status == ProductionWorkOrderStatuses.Released) order.Status = ProductionWorkOrderStatuses.InProgress;
            order.ModifiedDate = now; order.ModifiedBy = user;
            db.ProductionAuditEvents.Add(new ProductionAuditEvent { WorkOrderId = order.Uid, EventType = ProductionAuditEventTypes.MaterialIssued,
                FromStatus = fromStatus, ToStatus = order.Status, SnapshotRevision = order.SnapshotRevision,
                Reason = $"Issue to Production batch {batchNo}", OccurredDate = now, ActorUserId = user });
            link.PostingOperationId = posted.OperationId?.ToString("N"); link.Status = ProductionPostingLinkStatuses.Succeeded;
            link.ResultCode = "OK"; link.ResultMessage = $"Posted IP batch {batchNo}."; link.CompletedDate = now;
            await db.SaveChangesAsync(ct);
            await _inventoryPosting.CompleteStockOutInTransactionAsync(ledgerContext, posted, ct);
            postingCompleted = true;
            ProductionPostingInvariant.AssertSealed(ledgerContext);
            await tx.CommitAsync(ct);
            return null;
        }
        catch (ProductionPostingInvariantException ex)
        {
            return new ProductionPostingFailure(ex.Message,
                ProductionOperatorErrorLog.Reconciliation(_logger, ex, ErpDocumentKind.MaterialIssue,
                    batchNo.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ErpErrorAction.Post, "Material Issue post"));
        }
        catch (ErpWeb.Core.StockLedger.StockLedgerException ex)
        {
            return new ProductionPostingFailure(ex.Error.Message,
                ProductionOperatorErrorLog.Ledger(_logger, ex, ex.Error, ErpDocumentKind.MaterialIssue,
                    batchNo.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ErpErrorAction.Post, "Material Issue post"));
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return new ProductionPostingFailure(
                "Posting conflicted with another change; reload and retry.",
                ProductionOperatorErrorLog.Unexpected(_logger, ex, ErpDocumentKind.MaterialIssue,
                    batchNo.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ErpErrorAction.Post, "Material Issue post"));
        }
        finally
        {
            if (!postingCompleted)
                await _inventoryPosting!.AbortPostingInTransactionAsync(activePosting, CancellationToken.None);
        }
    }

    private static async Task StampProductionMaterialIdentityAsync(
        ErpWeb.Core.StockLedger.StockPostingContext context,
        long postingLinkId,
        CancellationToken cancellationToken)
    {
        var materials = await context.Db.ProductionMaterialMovements
            .Where(x => x.PostingLinkId == postingLinkId && x.MovementType == ProductionMaterialMovementTypes.Issue)
            .OrderBy(x => x.Uid)
            .ToListAsync(cancellationToken);
        foreach (var material in materials)
        {
            material.StockPostingId = context.Posting.Id;
            material.SourceLineId = material.InventoryBatchDetailId?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ?? throw new InvalidOperationException("Issue movement is missing an inventory detail identity.");
            material.SplitOrdinal = 0;
        }

        await context.Db.SaveChangesAsync(cancellationToken);
    }

    private static async Task StampIssueLedgerFactsAsync(
        ErpWeb.Core.StockLedger.StockPostingContext context,
        long postingLinkId,
        CancellationToken cancellationToken)
    {
        // These rows were flushed by CreateMaterialInLotsAsync; tracking Added entries loses them.
        var movements = await context.Db.ProductionBalLotMovements
            .Where(x => x.PostingLinkId == postingLinkId && x.MovementType == ProductionBalLotMovementTypes.Issue)
            .OrderBy(x => x.Uid).ToListAsync(cancellationToken);
        var lotIds = movements.Select(x => x.ProductionBalLotId).ToArray();
        var lots = await context.Db.ProductionBalLots
            .Where(x => lotIds.Contains(x.Uid)).ToDictionaryAsync(x => x.Uid, cancellationToken);
        var postingLine = 0;
        foreach (var movement in movements)
        {
            var lot = lots[movement.ProductionBalLotId];
            movement.LedgerVersion = 2;
            movement.LedgerEpochId = context.Epoch.Id;
            movement.StockPostingId = context.Posting.Id;
            movement.PostingLineNo = ++postingLine;
            movement.CompanyCode = context.CompanyCode;
            movement.BranchCode = context.BranchCode;
            movement.ItemCode = lot.ItemCode;
            movement.ItemDescription = lot.Description;
            movement.BalanceStage = lot.BalanceStage ?? "MATERIAL";
            movement.ProductionLocationId = lot.ProductionLocationId;
            movement.WorkCentreCode = lot.WorkCentreCode;
            movement.ProcessCode = lot.ProcessCode;
            movement.WorkOrderNo = lot.WorkOrderNo;
            movement.LotIdentity = lot.PoolCode ?? lot.LotNo;
            movement.PhysicalLotNo = lot.PhysicalLotNo;
            movement.StockStatusCode = lot.StockStatusCode ?? "AVAILABLE";
            movement.ConversionFactorToBase = lot.ConversionFactorToBase;
            var material = lot.OriginalIssueMovementId is long materialId
                ? await context.Db.ProductionMaterialMovements.SingleOrDefaultAsync(x => x.Uid == materialId, cancellationToken)
                : null;
            movement.SourceLineId = material?.SourceLineId
                ?? movement.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            movement.SplitOrdinal = 0;
            movement.ValuationStatus = "UNVALUED";
            lot.LastStockEventEffectiveAt = context.Posting.EffectiveAt;
        }
        await context.Db.SaveChangesAsync(cancellationToken);
        await ProductionPoolValuationService.RecordAsync(context, movements, cancellationToken);
    }

    private static async Task CreateMaterialInLotsAsync(
        ErpWeb.Core.StockLedger.StockPostingContext context,
        ProductionWorkOrder order,
        ProductionPostingLink link,
        DateTime now,
        string user,
        CancellationToken ct)
    {
        var db = context.Db;
        var issueMovements = await db.ProductionMaterialMovements
            .Where(x => x.PostingLinkId == link.Uid
                        && x.MovementType == ProductionMaterialMovementTypes.Issue)
            .OrderBy(x => x.InventoryTrxLineNo)
            .ToListAsync(ct);

        foreach (var movement in issueMovements)
        {
            if (movement.StockPostingId != context.Posting.Id
                || movement.InventoryHistoryId is not int historyId
                || movement.BaseQty <= 0m
                || movement.TotalCost < 0m)
            {
                throw new ProductionPostingInvariantException(
                    $"Production material movement {movement.Uid} is not valued on the current posting.");
            }

            var facts = await db.StockValuationFacts
                .Where(x => x.StockPostingId == context.Posting.Id
                    && x.InventoryHistoryId == historyId
                    && x.Direction < 0
                    && x.MovementCode == "PRODUCTION_MATERIAL_OUT"
                    && x.ValuationStatus == StockValuationStatuses.Valued)
                .ToListAsync(ct);
            var factQty = IvQty.Round(facts.Sum(x => x.BaseQty));
            var factValue = ErpWeb.Core.StockLedger.Costing.StockLedgerPrecision.Money(facts.Sum(x => x.CostAmount));
            if (facts.Count == 0
                || factQty != movement.BaseQty
                || factValue != ErpWeb.Core.StockLedger.Costing.StockLedgerPrecision.Money(movement.TotalCost))
            {
                throw new ProductionPostingInvariantException(
                    $"Production material movement {movement.Uid} does not reconcile to V2 valuation facts.");
            }

            movement.TotalCost = factValue;
            movement.UnitCost = ErpWeb.Core.StockLedger.Costing.StockLedgerPrecision.Money(
                movement.TotalCost / movement.BaseQty);
            var material = await db.ProductionWorkOrderMaterials
                .SingleAsync(x => x.Uid == movement.WorkOrderMaterialId, ct);
            var lot = new ProductionBalLot
            {
                CompanyCode = movement.CompanyCode,
                BranchCode = movement.BranchCode,
                Kind = ProductionBalLotKinds.MaterialIn,
                ItemCode = movement.ItemCode,
                Description = material.ComponentDescription,
                Qty = movement.Qty,
                Uom = movement.Uom,
                BaseQty = movement.BaseQty,
                BaseUom = movement.BaseUom,
                ConversionFactorToBase = movement.ConversionFactorToBase,
                TotalCost = movement.TotalCost,
                AverageUnitCost = movement.BaseQty > 0m
                    ? StockLedgerPrecision.Money(movement.TotalCost / movement.BaseQty)
                    : movement.UnitCost,
                WorkOrderId = order.Uid,
                WorkOrderNo = order.WorkOrderNo,
                WorkOrderMaterialId = movement.WorkOrderMaterialId,
                OriginalIssueMovementId = movement.Uid,
                SourceIvBalLocId = movement.FromBalLocId,
                WarehouseCode = movement.WarehouseCode,
                LocationCode = movement.LocationCode,
                LotNo = movement.LotNo,
                LastMovementDate = movement.MovementDate,
            };
            db.ProductionBalLots.Add(lot);
            await db.SaveChangesAsync(ct);

            var balMovement = new ProductionBalLotMovement
            {
                ProductionBalLotId = lot.Uid,
                MovementType = ProductionBalLotMovementTypes.Issue,
                Qty = movement.Qty,
                Uom = movement.Uom,
                BaseQty = movement.BaseQty,
                BaseUom = movement.BaseUom,
                UnitCost = movement.UnitCost,
                TotalCost = movement.TotalCost,
                WorkOrderId = order.Uid,
                WorkOrderMaterialId = movement.WorkOrderMaterialId,
                WorkOrderOperationId = movement.WorkOrderOperationId,
                PostingLinkId = link.Uid,
                InventoryHistoryId = movement.InventoryHistoryId,
                DocumentType = ProductionDocumentTypes.MaterialIssue,
                DocumentNo = movement.InventoryBatchNo?.ToString() ?? link.ProductionDocumentNo ?? string.Empty,
                MovementDate = movement.MovementDate,
                CreatedDate = now,
                CreatedBy = user,
            };
            db.ProductionBalLotMovements.Add(balMovement);
            await db.SaveChangesAsync(ct);

            movement.ProductionBalLotId = lot.Uid;
            movement.ProductionBalLotMovementId = balMovement.Uid;
        }

        await db.SaveChangesAsync(ct);
    }
}
