using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed partial class ProductionWorkOrderService
{
    public async Task<IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>> RestoreRemainingMaterialAsync(
        ProductionWorkOrderRestoreMaterialCommand request, CancellationToken cancellationToken = default)
    {
        var auth = await AuthorizeAsync(PermissionCodes.Approve, requireWriteScope: true, cancellationToken);
        if (auth.Error is { } error)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(error.Code, error.Message);
        if (!await _accessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.Access, cancellationToken)
            || !await _accessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.Edit, cancellationToken))
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.AccessDenied, "Not authorized.");
        if (!_options.RemainingMaterialChangesEnabled)
            return RestoreFailure("Remaining material changes are disabled until posting and recovery checks pass.");
        var reason = request.Reason?.Trim() ?? string.Empty;
        if (request.CommandId == Guid.Empty || request.ExpectedWorkOrderRowVersion.Length == 0 || reason.Length is 0 or > 500)
            return RestoreFailure("A fresh Work Order version, request identifier and reason are required.");

        var scope = auth.Scope!;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var seed = await db.ProductionChangeOrders.AsNoTracking().Where(change => change.Uid == request.AppliedChangeOrderId
            && change.CompanyCode == scope.CompanyCode && change.BranchCode == scope.BranchCode
            && change.Status == ProductionChangeOrderStatuses.Applied
            && change.Lines.Any(line => line.ChangeType == WorkOrderMaterialRequirementResolver.ChangeType))
            .Select(change => new { change.WorkOrderId, change.WorkOrder!.WorkOrderNo }).SingleOrDefaultAsync(cancellationToken);
        if (seed is null)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.NotFound, "Applied material change not found.");

        var number = "RS-" + Convert.ToBase64String(request.CommandId.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await AcquireReleasedQuickEditStockLockAsync(db, scope, cancellationToken);
            await WorkOrderSchedulingLock.AcquireAsync(db, scope.CompanyCode, exclusive: false, cancellationToken);
            await ProductionWorkOrderExecutionLock.AcquireAsync(db, scope.CompanyCode, scope.BranchCode!, seed.WorkOrderId, cancellationToken);
            var order = await LockReleasedQuickEditAggregateAsync(db, scope, seed.WorkOrderNo, cancellationToken);
            if (!CodesMatch(order.LocationCode, scope.LocationCode))
                return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.InvalidScope,
                    "Select the Work Order's location before restoring its original material.");
            var previous = await db.ProductionChangeOrders.Include(change => change.Lines)
                .SingleOrDefaultAsync(change => change.CompanyCode == scope.CompanyCode && change.ChangeOrderNo == number, cancellationToken);
            if (previous is not null)
            {
                var json = previous.Lines.SingleOrDefault()?.DetailJson;
                var previousEvidence = json is null ? null : JsonSerializer.Deserialize<RemainingMaterialRestorationEvidence>(json);
                return previous.WorkOrderId == order.Uid && previous.BranchCode == order.BranchCode && previous.Reason == reason
                    && previousEvidence?.CommandId == request.CommandId && previousEvidence.AppliedChangeOrderId == request.AppliedChangeOrderId
                    ? IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Ok(ToRemainingMaterialChange(previous))
                    : RestoreFailure("The restoration request identifier belongs to another change.");
            }

            if (!order.RowVersion.AsSpan().SequenceEqual(request.ExpectedWorkOrderRowVersion)
                || order.Status != ProductionWorkOrderStatuses.InProgress || !WorkOrderSnapshotHasher.MatchesStoredSnapshotHash(order))
                return RestoreFailure("Refresh the Work Order and verify its current snapshot before restoring the original material.");
            var mapping = await db.ProductionChangeOrderLines.AsNoTracking().SingleAsync(line => line.ChangeOrderId == request.AppliedChangeOrderId
                && line.ChangeType == WorkOrderMaterialRequirementResolver.ChangeType, cancellationToken);
            var source = order.Materials.SingleOrDefault(material => material.Uid == mapping.TargetUid);
            var replacement = order.Materials.SingleOrDefault(material => material.Uid == mapping.ReplacementMaterialId);
            if (source?.WorkOrderOperation is not { } operation || replacement is null
                || replacement.WorkOrderOperationId != operation.Uid || mapping.CutoverOutputQty is not decimal cutover
                || operation.ProcessedQty > cutover)
                return RestoreFailure("Reverse the later production that used the replacement before restoring the original material.");
            if (await FindRemainingMaterialBlockerAsync(db, order, source, request.AppliedChangeOrderId, cancellationToken) is { } blocker)
                return RestoreFailure(blocker);
            if (await db.PoPrDetails.AnyAsync(line => line.CompanyCode == order.CompanyCode && line.BranchCode == order.BranchCode
                && line.WorkOrderMaterialId == replacement.Uid, cancellationToken))
                return RestoreFailure("Resolve the replacement material's Purchase Requisition before restoring the original material.");

            var facts = await ProductionMaterialExecutionFacts.ReadAsync(db, order.CompanyCode, order.BranchCode,
                [source.Uid, replacement.Uid], cancellationToken);
            var originalFacts = facts.GetValueOrDefault(source.Uid, ProductionMaterialExecutionTotals.Empty);
            var replacementFacts = facts.GetValueOrDefault(replacement.Uid, ProductionMaterialExecutionTotals.Empty);
            if (mapping.RetainedRequiredQty is not decimal retained || source.ConversionFactorToBase <= 0m
                || originalFacts.EffectiveSupplyQty != retained
                || originalFacts.EffectiveSupplyBaseQty != IvQty.Round(retained * source.ConversionFactorToBase)
                || originalFacts.RemainingProductionMaterialQty < 0m || originalFacts.RemainingProductionMaterialBaseQty < 0m
                || originalFacts.NetActiveAdjustmentQty != 0m || originalFacts.NetActiveAdjustmentBaseQty != 0m
                || replacementFacts.EffectiveSupplyQty != 0m || replacementFacts.EffectiveSupplyBaseQty != 0m
                || replacementFacts.EffectiveConsumedQty != 0m || replacementFacts.EffectiveConsumedBaseQty != 0m
                || await db.ProductionBalLots.AnyAsync(lot => lot.WorkOrderMaterialId == replacement.Uid
                    && (lot.Qty != 0m || lot.BaseQty != 0m || lot.TotalCost != 0m), cancellationToken))
                return RestoreFailure("The replacement still has issued, consumed, or unused stock. Reverse its dependent documents first.");

            var now = _clock.Now;
            var actor = MachineScheduleSegmentPersistence.TruncateUser(scope.UserId);
            var previousRevision = order.SnapshotRevision;
            var beforeHash = order.SnapshotHash;
            order.SnapshotRevision = checked(previousRevision + 1);
            order.SnapshotHash = WorkOrderSnapshotHasher.ComputeSnapshotHash(order);
            order.ModifiedDate = now;
            order.ModifiedBy = actor;
            var change = new ProductionChangeOrder
            {
                WorkOrderId = order.Uid, CompanyCode = order.CompanyCode, BranchCode = order.BranchCode,
                ChangeOrderNo = number, Reason = reason, Status = ProductionChangeOrderStatuses.Applied,
                SourceSnapshotRevision = previousRevision, ProposedSnapshotRevision = order.SnapshotRevision,
                RequestedDate = now, RequestedBy = actor, ApprovedDate = now, ApprovedBy = actor,
                CreatedDate = now, CreatedBy = actor, EffectiveDate = now, RowVersion = MachineScheduleSegmentPersistence.NewRowVersion(db),
                Lines = [new() { LineNo = 1, ChangeType = WorkOrderMaterialRequirementResolver.RestoreType,
                    TargetType = "MATERIAL", TargetUid = source.Uid,
                    DetailJson = JsonSerializer.Serialize(new RemainingMaterialRestorationEvidence(request.CommandId,
                        request.AppliedChangeOrderId, replacement.Uid, beforeHash, order.SnapshotHash)) }]
            };
            db.ProductionChangeOrders.Add(change);
            AddRemainingMaterialAudit(order, "CHANGE_ORDER_RESTORED", now, scope.UserId, reason, number);
            TouchSqliteRowVersions(db, order);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Ok(ToRemainingMaterialChange(change));
        }
        catch (WorkOrderCommandException ex)
        {
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is WorkOrderSchedulingLockException or ProductionWorkOrderExecutionLockException or DbUpdateConcurrencyException)
        {
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Concurrency,
                "The material state changed while restoring the original. Refresh the Work Order.");
        }
    }

    private static IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange> RestoreFailure(string message) =>
        IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Validation, message);

    private sealed record RemainingMaterialRestorationEvidence(Guid CommandId, long AppliedChangeOrderId,
        long ReplacementMaterialId, string BeforeSnapshotHash, string AfterSnapshotHash);
}
