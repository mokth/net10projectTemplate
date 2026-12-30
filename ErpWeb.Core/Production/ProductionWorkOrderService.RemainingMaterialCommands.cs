using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed partial class ProductionWorkOrderService
{
    public Task<IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>> RequestRemainingMaterialAsync(
        ProductionWorkOrderRemainingMaterialCommand request, CancellationToken cancellationToken = default) =>
        SaveRemainingMaterialChangeAsync(request, apply: false, cancellationToken);

    public Task<IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>> ApproveRemainingMaterialAsync(
        ProductionWorkOrderRemainingMaterialCommand request, CancellationToken cancellationToken = default) =>
        SaveRemainingMaterialChangeAsync(request, apply: true, cancellationToken);

    public async Task<IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPending?>> GetPendingRemainingMaterialAsync(
        string workOrderNo, long materialId, CancellationToken cancellationToken = default, bool includeApplied = false)
    {
        var auth = await AuthorizeAsync(PermissionCodes.Access, requireWriteScope: false, cancellationToken);
        if (auth.Error is { } error)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPending?>.Fail(error.Code, error.Message);

        var scope = auth.Scope!;
        var orderNo = Normalize(workOrderNo);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var pending = await db.ProductionChangeOrderLines.AsNoTracking().Where(line => line.ChangeType == WorkOrderMaterialRequirementResolver.ChangeType
            && line.TargetUid == materialId && line.ChangeOrder!.CompanyCode == scope.CompanyCode
            && line.ChangeOrder.BranchCode == scope.BranchCode && (line.ChangeOrder.Status == ProductionChangeOrderStatuses.Requested
                || includeApplied && line.ChangeOrder.Status == ProductionChangeOrderStatuses.Applied
                    && !db.ProductionChangeOrderLines.Any(restoration => restoration.ChangeType == WorkOrderMaterialRequirementResolver.RestoreType
                        && restoration.TargetUid == materialId && restoration.ChangeOrder!.WorkOrderId == line.ChangeOrder.WorkOrderId
                        && restoration.ChangeOrder.Status == ProductionChangeOrderStatuses.Applied))
            && line.ChangeOrder.WorkOrder!.WorkOrderNo == orderNo)
            .Select(line => new { line.ChangeOrder, line.DetailJson }).SingleOrDefaultAsync(cancellationToken);
        if (pending?.ChangeOrder is not { } change || pending.DetailJson is not { } json)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPending?>.Ok(null!);

        var evidence = JsonSerializer.Deserialize<RemainingMaterialChangeEvidence>(json);
        if (evidence is null)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPending?>.Fail(IvMasterErrorCode.Validation,
                "The requested material change has no review evidence.");
        var target = new ProductionWorkOrderRemainingMaterialPreviewRequest(orderNo, materialId, evidence.Preview.ReplacementSourceBomLineId);
        var command = new ProductionWorkOrderRemainingMaterialCommand(evidence.CommandId, target, evidence.Preview.ReviewToken, change.Reason);
        return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialPending?>.Ok(new(ToRemainingMaterialChange(change), command,
            evidence.Preview with { CanRequestChange = _options.RemainingMaterialChangesEnabled }));
    }

    public async Task<IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>> CloseRemainingMaterialRequestAsync(
        long changeOrderId, bool reject, string reason, CancellationToken cancellationToken = default)
    {
        var auth = await AuthorizeAsync(reject ? PermissionCodes.Approve : PermissionCodes.Edit, requireWriteScope: true, cancellationToken);
        if (auth.Error is { } error)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(error.Code, error.Message);
        if (!await _accessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.AccessDenied, "Not authorized.");
        reason = reason?.Trim() ?? string.Empty;
        if (reason.Length is 0 or > 500)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Validation, "Enter a reason of up to 500 characters.");

        var scope = auth.Scope!;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var orderId = await db.ProductionChangeOrders.AsNoTracking().Where(change => change.Uid == changeOrderId
            && change.CompanyCode == scope.CompanyCode && change.BranchCode == scope.BranchCode
            && change.Lines.Any(line => line.ChangeType == WorkOrderMaterialRequirementResolver.ChangeType))
            .Select(change => (long?)change.WorkOrderId).SingleOrDefaultAsync(cancellationToken);
        if (orderId is null)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.NotFound, "Material change request not found.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await ProductionWorkOrderExecutionLock.AcquireAsync(db, scope.CompanyCode, scope.BranchCode!, orderId.Value, cancellationToken);
            var change = await db.ProductionChangeOrders.Include(row => row.WorkOrder)
                .SingleAsync(row => row.Uid == changeOrderId, cancellationToken);
            if (!CodesMatch(change.WorkOrder?.LocationCode, scope.LocationCode))
                return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.InvalidScope,
                    "Select the Work Order's location before closing its material change.");
            var status = reject ? ProductionChangeOrderStatuses.Rejected : ProductionChangeOrderStatuses.Cancelled;
            if (change.Status == status)
                return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Ok(ToRemainingMaterialChange(change));
            if (change.Status != ProductionChangeOrderStatuses.Requested)
                return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Validation,
                    "Only a pending material change can be closed.");

            change.Status = status;
            change.ModifiedDate = _clock.Now;
            change.ModifiedBy = MachineScheduleSegmentPersistence.TruncateUser(scope.UserId);
            change.RowVersion = MachineScheduleSegmentPersistence.NewRowVersion(db);
            AddRemainingMaterialAudit(change.WorkOrder!, reject ? "CHANGE_ORDER_REJECTED" : "CHANGE_ORDER_CANCELLED",
                change.ModifiedDate.Value, scope.UserId, reason, change.ChangeOrderNo);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Ok(ToRemainingMaterialChange(change));
        }
        catch (Exception ex) when (ex is ProductionWorkOrderExecutionLockException or DbUpdateConcurrencyException)
        {
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Concurrency,
                "The material change changed while closing. Refresh the Work Order.");
        }
    }

    private async Task<IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>> SaveRemainingMaterialChangeAsync(
        ProductionWorkOrderRemainingMaterialCommand request, bool apply, CancellationToken cancellationToken)
    {
        var auth = await AuthorizeAsync(PermissionCodes.Edit, requireWriteScope: true, cancellationToken);
        if (auth.Error is { } error)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(error.Code, error.Message);
        if (!await _accessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.Access, cancellationToken)
            || apply && !await _accessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.Approve, cancellationToken))
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.AccessDenied, "Not authorized.");
        if (!_options.RemainingMaterialChangesEnabled)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Validation,
                "Remaining material changes are disabled until the material posting and recovery checks pass.");

        var reason = request.Reason?.Trim() ?? string.Empty;
        if (request.CommandId == Guid.Empty || string.IsNullOrWhiteSpace(request.ReviewToken) || reason.Length is 0 or > 500)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Validation,
                "A fresh preview, a request identifier and a reason of up to 500 characters are required.");

        var scope = auth.Scope!;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var orderNo = Normalize(request.Target.WorkOrderNo);
        var orderId = await db.ProductionWorkOrders.AsNoTracking().Where(order => order.CompanyCode == scope.CompanyCode
                && order.BranchCode == scope.BranchCode && order.WorkOrderNo == orderNo)
            .Select(order => (long?)order.Uid).SingleOrDefaultAsync(cancellationToken);
        if (orderId is null)
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.NotFound, "Work Order not found.");

        var commandKey = Convert.ToBase64String(request.CommandId.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var number = $"RM-{commandKey}";
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await AcquireReleasedQuickEditStockLockAsync(db, scope, cancellationToken);
            await WorkOrderSchedulingLock.AcquireAsync(db, scope.CompanyCode, exclusive: false, cancellationToken);
            await ProductionWorkOrderExecutionLock.AcquireAsync(db, scope.CompanyCode, scope.BranchCode!, orderId.Value, cancellationToken);
            var order = await LockReleasedQuickEditAggregateAsync(db, scope, orderNo, cancellationToken);
            if (!CodesMatch(order.LocationCode, scope.LocationCode))
                return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.InvalidScope,
                    "Select the Work Order's location before saving its material change.");
            var existing = await db.ProductionChangeOrders.Include(change => change.Lines)
                .SingleOrDefaultAsync(change => change.CompanyCode == scope.CompanyCode && change.ChangeOrderNo == number,
                    cancellationToken);
            var recorded = existing?.Lines.SingleOrDefault();
            var detail = recorded?.DetailJson is { } json ? JsonSerializer.Deserialize<RemainingMaterialChangeEvidence>(json) : null;
            if (existing is not null && (existing.WorkOrderId != order.Uid || existing.BranchCode != scope.BranchCode
                    || detail?.CommandId != request.CommandId || detail.Preview.ReviewToken != request.ReviewToken
                    || detail.Preview.WorkOrderMaterialId != request.Target.WorkOrderMaterialId
                    || detail.Preview.ReplacementSourceBomLineId != request.Target.ReplacementSourceBomLineId
                    || existing.Reason != reason))
                return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Concurrency,
                    "The material change request identifier already belongs to a different request.");
            if (existing is not null && (!apply || existing.Status == ProductionChangeOrderStatuses.Applied))
                return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Ok(ToRemainingMaterialChange(existing));
            if (existing is not null && existing.Status != ProductionChangeOrderStatuses.Requested)
                return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Validation,
                    "Only a requested material change can be approved.");

            var result = await ReadRemainingMaterialPreviewAsync(db, scope, order, request.Target, existing?.Uid, cancellationToken);
            if (!result.Succeeded || result.Data is not { } preview)
                return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(result.ErrorCode, result.Message ?? "The material cutover is unavailable.");
            if (!string.Equals(preview.ReviewToken, request.ReviewToken, StringComparison.Ordinal))
                return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Concurrency,
                    "The material supply or operation changed. Preview the replacement again.");

            var now = _clock.Now;
            if (apply && await db.ProductionMaterialMovements.AnyAsync(movement => movement.WorkOrderId == order.Uid
                    && movement.WorkOrderOperationId == preview.OperationId && movement.MovementDate > now, cancellationToken))
                return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Validation,
                    "The cutover cannot begin before the operation's latest material movement.");
            var actor = MachineScheduleSegmentPersistence.TruncateUser(scope.UserId);
            if (existing is null)
            {
                var evidence = new RemainingMaterialChangeEvidence(request.CommandId, preview, null);
                recorded = new ProductionChangeOrderLine
                {
                    LineNo = 1, ChangeType = WorkOrderMaterialRequirementResolver.ChangeType,
                    TargetType = "MATERIAL", TargetUid = preview.WorkOrderMaterialId,
                    DetailJson = JsonSerializer.Serialize(evidence)
                };
                existing = new ProductionChangeOrder
                {
                    WorkOrderId = order.Uid, CompanyCode = order.CompanyCode, BranchCode = order.BranchCode,
                    ChangeOrderNo = number, Reason = reason, Status = ProductionChangeOrderStatuses.Requested,
                    SourceSnapshotRevision = order.SnapshotRevision, ProposedSnapshotRevision = checked(order.SnapshotRevision + 1),
                    CreatedDate = now, CreatedBy = actor, RequestedDate = now, RequestedBy = actor,
                    RowVersion = MachineScheduleSegmentPersistence.NewRowVersion(db)
                };
                existing.Lines.Add(recorded);
                db.ProductionChangeOrders.Add(existing);
                AddRemainingMaterialAudit(order, ProductionAuditEventTypes.ChangeOrderRequested, now, scope.UserId, reason, number);
            }

            if (apply)
            {
                var source = order.Materials.Single(material => material.Uid == preview.WorkOrderMaterialId);
                var operation = order.Operations.Single(row => row.Uid == preview.OperationId);
                var replacement = new ProductionWorkOrderMaterial
                {
                    WorkOrder = order, WorkOrderId = order.Uid, WorkOrderOperation = operation, WorkOrderOperationId = operation.Uid,
                    SourceBomHdrId = source.SourceBomHdrId, SourceBomLineId = source.SourceBomLineId,
                    SourceOperationId = source.SourceOperationId, AlternateGroupCode = source.AlternateGroupCode
                };
                await ApplyBomAlternateReplacementAsync(db, order, replacement, preview.ReplacementSourceBomLineId, cancellationToken);
                // Recalculate on the material row only. The executed operation and original row retain their frozen standards.
                var quantity = await _quantities.CalculateMaterialRequirementAsync(order.CompanyCode,
                    preview.PlannedOutputQty - preview.CutoverOutputQty, operation.PlannedOutputUom ?? string.Empty,
                    replacement, cancellationToken);
                if (!quantity.Succeeded || replacement.RequiredQty != preview.ReplacementRequiredQty
                    || replacement.RequiredBaseQty != preview.ReplacementRequiredBaseQty
                    || replacement.RequiredUom != preview.ReplacementUom)
                    return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Concurrency,
                        "The replacement calculation changed. Preview it again before applying.");
                replacement.LineNo = checked(order.Materials.Max(material => material.LineNo) + 1);
                replacement.MaterialSequence = checked(order.Materials.Where(material => material.WorkOrderOperationId == operation.Uid)
                    .Max(material => material.MaterialSequence) + 1);
                replacement.SourceMaterialKey = Guid.NewGuid();
                replacement.CreatedDate = now;
                replacement.CreatedBy = actor;
                replacement.RowVersion = MachineScheduleSegmentPersistence.NewRowVersion(db);
                existing.ApprovedDate = now;
                existing.ApprovedBy = actor;
                existing.Status = ProductionChangeOrderStatuses.Approved;
                AddRemainingMaterialAudit(order, "CHANGE_ORDER_APPROVED", now, scope.UserId, reason, number);
                db.ProductionWorkOrderMaterials.Add(replacement);
                await db.SaveChangesAsync(cancellationToken);

                order.SnapshotRevision = existing.ProposedSnapshotRevision;
                order.SnapshotHash = WorkOrderSnapshotHasher.ComputeSnapshotHash(order);
                order.ModifiedDate = now;
                order.ModifiedBy = actor;
                existing.EffectiveDate = now;
                existing.ModifiedDate = now;
                existing.ModifiedBy = actor;
                existing.Status = ProductionChangeOrderStatuses.Applied;
                existing.RowVersion = MachineScheduleSegmentPersistence.NewRowVersion(db);
                recorded!.ReplacementMaterialId = replacement.Uid;
                recorded.RetainedRequiredQty = preview.RetainedRequiredQty;
                recorded.ReplacementRequiredQty = preview.ReplacementRequiredQty;
                recorded.CutoverOutputQty = preview.CutoverOutputQty;
                var documents = await db.ProductionMaterialMovements.AsNoTracking().Where(movement =>
                        movement.WorkOrderId == order.Uid && movement.WorkOrderMaterialId == source.Uid)
                    .Select(movement => new { movement.PostingLinkId, movement.InventoryBatchNo, movement.ProductionOutputId })
                    .Distinct().OrderBy(document => document.PostingLinkId).ToListAsync(cancellationToken);
                recorded.DetailJson = JsonSerializer.Serialize(new RemainingMaterialChangeEvidence(
                    request.CommandId, preview, new(order.SnapshotRevision, order.SnapshotHash, now,
                        MaterialBasis(source), MaterialBasis(replacement), documents.Select(document =>
                            new CutoverDocument(document.PostingLinkId, document.InventoryBatchNo, document.ProductionOutputId)).ToList())));
                AddRemainingMaterialAudit(order, "CHANGE_ORDER_APPLIED", now, scope.UserId, reason, number);
                TouchSqliteRowVersions(db, order);
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Ok(ToRemainingMaterialChange(existing));
        }
        catch (WorkOrderCommandException ex)
        {
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is WorkOrderSchedulingLockException or ProductionWorkOrderExecutionLockException or DbUpdateConcurrencyException)
        {
            return IvMasterOperationResult<ProductionWorkOrderRemainingMaterialChange>.Fail(IvMasterErrorCode.Concurrency,
                "The Work Order changed while saving. Review it again before retrying.");
        }
    }

    private static void AddRemainingMaterialAudit(ProductionWorkOrder order, string eventType, DateTime now,
        string actor, string reason, string changeNo) => order.AuditEvents.Add(new ProductionAuditEvent
    {
        WorkOrderId = order.Uid, EventType = eventType, FromStatus = order.Status, ToStatus = order.Status,
        SnapshotRevision = order.SnapshotRevision, Reason = reason,
        DetailsJson = JsonSerializer.Serialize(new { ChangeOrderNo = changeNo }), OccurredDate = now, ActorUserId = actor
    });

    private static ProductionWorkOrderRemainingMaterialChange ToRemainingMaterialChange(ProductionChangeOrder change) =>
        new(change.Uid, change.ChangeOrderNo, change.Status);

    private static CutoverMaterialBasis MaterialBasis(ProductionWorkOrderMaterial material) =>
        new(material.Uid, material.SourceMaterialKey, material.SourceBomLineId, material.RequiredQty, material.RequiredBaseQty,
            material.RequiredUom, material.BaseUom, material.ConversionFactorToBase, material.ComponentQtyPerParent,
            material.StandardUom, material.BomOutputQty, material.BomOutputUom, material.ScrapPercent);

    private sealed record RemainingMaterialChangeEvidence(Guid CommandId, ProductionWorkOrderRemainingMaterialPreview Preview,
        AppliedRemainingMaterialEvidence? Applied);

    private sealed record AppliedRemainingMaterialEvidence(int SnapshotRevision, string SnapshotHash, DateTime EffectiveDate,
        CutoverMaterialBasis Original, CutoverMaterialBasis Replacement, IReadOnlyList<CutoverDocument> Documents);

    private sealed record CutoverMaterialBasis(long MaterialId, Guid? SourceMaterialKey, long? SourceBomLineId,
        decimal RequiredQty, decimal RequiredBaseQty, string? RequiredUom, string? BaseUom, decimal FactorToBase,
        decimal ComponentQtyPerParent, string? StandardUom, decimal BomOutputQty, string? BomOutputUom, decimal ScrapPercent);

    private sealed record CutoverDocument(long PostingLinkId, int? InventoryBatchNo, long? OutputId);
}
