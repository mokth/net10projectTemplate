using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed partial class ProductionWorkOrderService
{
    public async Task<IvMasterOperationResult<ProductionWorkOrderMachineSwitchPreview>> PreviewReleasedMachineSwitchAsync(
        ProductionWorkOrderMachineSwitchRequest request, CancellationToken cancellationToken = default)
    {
        request ??= new ProductionWorkOrderMachineSwitchRequest();
        var edit = await AuthorizeAsync(PermissionCodes.Edit, requireWriteScope: true, cancellationToken);
        if (edit.Error is { } editError)
            return IvMasterOperationResult<ProductionWorkOrderMachineSwitchPreview>.Fail(editError.Code, editError.Message);
        var release = await AuthorizeAsync(ProductionPermissionCodes.Release, requireWriteScope: true, cancellationToken);
        if (release.Error is { } releaseError)
            return IvMasterOperationResult<ProductionWorkOrderMachineSwitchPreview>.Fail(releaseError.Code, releaseError.Message);

        var scope = edit.Scope!;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        try
        {
            RequireQuickEditReleaseEnabled();
            var entity = await LoadAggregateAsync(db, scope, Normalize(request.WorkOrderNo), tracking: false,
                cancellationToken, resolveIdentity: true)
                ?? throw new WorkOrderCommandException(IvMasterErrorCode.NotFound, "Work Order not found.");
            await RequireReleasedMachineSwitchAsync(db, scope, entity, request, cancellationToken);
            var targetOperation = FindOperation(entity, request.WorkOrderOperationId);
            var operations = entity.RouteSteps.OrderBy(x => x.StageSequence).ThenBy(x => x.Uid)
                .SelectMany(x => x.Operations.OrderBy(op => op.ProcessSequence).ThenBy(op => op.Uid)).ToList();
            var allocations = await db.ProductionMachineScheduleAllocations.AsNoTracking()
                .Where(x => x.CompanyCode == scope.CompanyCode && x.BranchCode == scope.BranchCode && x.WorkOrderId == entity.Uid)
                .OrderBy(x => x.StartDateTime).ThenBy(x => x.EndDateTime)
                .Select(x => new { x.WorkOrderOperationId, x.StartDateTime, x.EndDateTime }).ToListAsync(cancellationToken);
            var currentCapacity = allocations.ToLookup(x => x.WorkOrderOperationId,
                x => new TimeInterval(x.StartDateTime, x.EndDateTime));
            var currentWindow = new TimeInterval(entity.PlannedStartDateTime, entity.PlannedCompletionDateTime);
            var before = operations.ToDictionary(x => x.Uid, x => MapSwitchPlacement(x, currentCapacity[x.Uid].ToList()));

            var applied = await ApplyMachineSwitchAsync(db, scope, entity, targetOperation,
                request.WorkOrderMachineId, request.TargetMachineCode, request.CycleSeconds, request.OutputPerCycle,
                request.Reason, cancellationToken, flushDeselection: false);
            if (!applied.Changed)
                throw new WorkOrderCommandException(IvMasterErrorCode.Validation, "Choose a different machine to review the switch.");

            var provider = new PreviewMachineCapacityWindowProvider(_capacity, scope.CompanyCode, excludedWorkOrderId: entity.Uid);
            var schedule = await ScheduleReleasedMachineSwitchAsync(entity, provider, cancellationToken);
            foreach (var operation in operations.Where(x => x.Machines.Any(m => m.IsSelected)))
                RequireReleaseCapacityFragments(schedule, operation, operation.Machines.Single(m => m.IsSelected));

            var steps = operations.Select(op => new ProductionWorkOrderMachineSwitchStep(
                op.Uid, op.SequenceNo, op.OperationCode, before[op.Uid],
                MapSwitchPlacement(op, schedule.ConsumedByOperation.GetValueOrDefault(op) ?? []))).ToList();
            return IvMasterOperationResult<ProductionWorkOrderMachineSwitchPreview>.Ok(new(
                ReleasedSwitchReviewToken(entity, request, HashReleasedSwitchPlacement(entity, schedule)), targetOperation.Uid,
                currentWindow, new TimeInterval(entity.PlannedStartDateTime, entity.PlannedCompletionDateTime), steps));
        }
        catch (WorkOrderCommandException ex)
        {
            return IvMasterOperationResult<ProductionWorkOrderMachineSwitchPreview>.Fail(ex.Code, ex.Message);
        }
    }

    private async Task RequireReleasedMachineSwitchAsync(
        AppDbContext db, InventoryTenantScope scope, ProductionWorkOrder entity,
        ProductionWorkOrderMachineSwitchRequest request, CancellationToken cancellationToken)
    {
        if (!CodesMatch(entity.Status, ProductionWorkOrderStatuses.Released))
            throw new WorkOrderCommandException(IvMasterErrorCode.Concurrency,
                "Work Order status changed. Reload before switching machine.");

        if (request.RowVersion is not { Length: > 0 } || !entity.RowVersion.SequenceEqual(request.RowVersion))
            throw new WorkOrderCommandException(IvMasterErrorCode.Concurrency,
                "The Work Order version changed. Reload before switching machine.");

        RequireCurrentSnapshot(entity);
        if (entity.SnapshotRevision != request.SnapshotRevision || entity.SnapshotHash != request.SnapshotHash)
            throw new WorkOrderCommandException(IvMasterErrorCode.Concurrency,
                "The released Work Order snapshot changed. Reload before switching machine.");

        if (await GetReleasedMachineSwitchBlockerAsync(db, scope, entity, cancellationToken) is { } blocker)
            throw new WorkOrderCommandException(IvMasterErrorCode.InUse, blocker);

        WorkOrderSnapshotHasher.CanonicalizeStoredTimestampKindHash(entity);
        if (!WorkOrderSnapshotHasher.MatchesStoredSnapshotHash(entity))
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation,
                ProductionReadinessErrorCodes.SnapshotHashInvalid + ": The saved Work Order snapshot failed its integrity check.");
    }

    private async Task<WorkOrderScheduleResult> ScheduleReleasedMachineSwitchAsync(
        ProductionWorkOrder entity, IProductionMachineCapacityWindowProvider provider, CancellationToken cancellationToken)
    {
        var quantities = await _quantities.CalculateAsync(entity, cancellationToken);
        if (!quantities.Succeeded)
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation, quantities.Summary);

        var scheduled = await _scheduler.ScheduleAsync(entity, provider, cancellationToken);
        if (!scheduled.Succeeded)
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation, scheduled.FailureCode + ": " + scheduled.FailureMessage);

        entity.SnapshotHash = WorkOrderSnapshotHasher.ComputeSnapshotHash(entity);
        var readiness = _readiness.Validate(entity, new WorkOrderReadinessContext
        {
            ReleaseEnabled = true,
            RequireCurrentSnapshotFormat = true,
            CurrentSnapshotHash = entity.SnapshotHash
        });
        if (!readiness.IsReady)
            throw new WorkOrderCommandException(IvMasterErrorCode.Validation, readiness.Summary);
        return scheduled;
    }

    private static ProductionWorkOrderSwitchPlacement MapSwitchPlacement(
        ProductionWorkOrderOperation operation, IReadOnlyList<TimeInterval> capacity)
    {
        var machine = operation.Machines.FirstOrDefault(m => m.IsSelected);
        return new(machine?.MachineCode, operation.PlannedStartDateTime, operation.PlannedCompletionDateTime,
            operation.PlannedOutputQty, operation.PlannedOutputUom, machine?.CycleSeconds, machine?.OutputPerCycle,
            machine?.OutputPerCycleUom, machine?.PlannedRunMinutes, machine is null ? [] : capacity);
    }

    private static string HashReleasedSwitchPlacement(ProductionWorkOrder entity, WorkOrderScheduleResult schedule)
    {
        var writer = new CanonicalHashWriter();
        writer.Section("RELEASED_SWITCH_PLACEMENT");
        writer.Add(WorkOrderSnapshotHasher.ComputeSnapshotHash(entity));
        writer.Count(schedule.ConsumedByOperation.Count);
        foreach (var (operation, fragments) in schedule.ConsumedByOperation.OrderBy(x => x.Key.Uid))
        {
            writer.Add(operation.Uid);
            writer.Count(fragments.Count);
            foreach (var fragment in fragments)
            {
                writer.AddTimestamp(fragment.Start);
                writer.AddTimestamp(fragment.End);
            }
        }
        return writer.ComputeHash();
    }

    private static string ReleasedSwitchReviewToken(
        ProductionWorkOrder entity, ProductionWorkOrderMachineSwitchRequest request, string placementHash)
    {
        var writer = new CanonicalHashWriter();
        writer.Section("RELEASED_SWITCH_REVIEW");
        writer.Add(entity.Uid);
        writer.Add(request.WorkOrderOperationId);
        writer.Add(request.SnapshotRevision);
        writer.Add(request.SnapshotHash);
        writer.Add(request.RowVersion is null ? null : Convert.ToHexString(request.RowVersion));
        writer.Add(placementHash);
        return writer.ComputeHash();
    }

    private static WorkOrderCommandException ReleasedSwitchScheduleChanged() => new(IvMasterErrorCode.Concurrency,
        "The proposed Work Order schedule changed. Review the new schedule before switching machines.");
}
