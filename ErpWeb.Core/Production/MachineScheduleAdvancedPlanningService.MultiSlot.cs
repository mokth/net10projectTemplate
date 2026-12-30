using System.Security.Cryptography;
using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Settings;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed partial class MachineScheduleAdvancedPlanningService
{
    public async Task<IvMasterOperationResult<MachineScheduleMultiSlotPreview>> PreviewMultiSlotAsync(
        MachineScheduleMultiSlotRequest request,
        CancellationToken cancellationToken = default)
    {
        var authorization = await AuthorizeAsync(cancellationToken);
        if (authorization.Error is not null)
            return IvMasterOperationResult<MachineScheduleMultiSlotPreview>.Fail(
                authorization.Error.Value.Code, authorization.Error.Value.Message);

        var invalid = ValidateMultiSlotRequest(request, requireToken: false);
        if (invalid is not null)
            return IvMasterOperationResult<MachineScheduleMultiSlotPreview>.Fail(IvMasterErrorCode.Validation, invalid);

        var scope = authorization.Scope!;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var order = await LoadOrderAsync(db, scope, request.WorkOrderId, tracking: false, cancellationToken);
        if (order is null)
            return IvMasterOperationResult<MachineScheduleMultiSlotPreview>.Fail(
                IvMasterErrorCode.NotFound, "Work Order was not found in the current company and branch.");

        var versionError = ValidateMultiSlotExpectedVersions(order, request);
        if (versionError is not null)
            return IvMasterOperationResult<MachineScheduleMultiSlotPreview>.Fail(IvMasterErrorCode.Concurrency, versionError);

        var writeCheck = await CheckMultiSlotWritesAsync(cancellationToken);
        var builder = new MachineScheduleMultiSlotBuilder(
            db, scope, _capacity, _uom,
            new MachineScheduleAdvancedPlacementEngine(_machineCalendars, _calendarProvider),
            tracking: false);
        var built = await builder.BuildAsync(request, cancellationToken);
        var preview = built.Preview;

        if (writeCheck.Error is not null)
            preview.Blockers = preview.Blockers.Append(writeCheck.Error).Distinct(StringComparer.Ordinal).ToList();

        if (built.CanCommit && writeCheck.Error is null)
            preview.PreviewToken = await ComputeMultiSlotTokenAsync(db, scope, request, built, cancellationToken);

        return IvMasterOperationResult<MachineScheduleMultiSlotPreview>.Ok(preview);
    }

    public async Task<IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>> CommitMultiSlotAsync(
        MachineScheduleMultiSlotRequest request,
        CancellationToken cancellationToken = default)
    {
        var authorization = await AuthorizeAsync(cancellationToken);
        if (authorization.Error is not null)
            return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(
                authorization.Error.Value.Code, authorization.Error.Value.Message);

        var invalid = ValidateMultiSlotRequest(request, requireToken: true);
        if (invalid is not null)
            return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(IvMasterErrorCode.Validation, invalid);

        var writeCheck = await CheckMultiSlotWritesAsync(cancellationToken);
        if (writeCheck.Error is not null)
            return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(
                IvMasterErrorCode.Validation, writeCheck.Error);

        var scope = authorization.Scope!;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        // Pre-transaction read-only lock discovery so no shared table locks are held before
        // acquiring sp_getapplock inside the transaction (prevents S-lock / applock deadlocks
        // under concurrent SQL Server commits).
        var seed = await LoadOrderAsync(db, scope, request.WorkOrderId, tracking: false, cancellationToken);
        if (seed is null)
            return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(
                IvMasterErrorCode.NotFound, "Work Order was not found in the current company and branch.");
        var seedVersionError = ValidateMultiSlotExpectedVersions(seed, request);
        if (seedVersionError is not null)
            return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(
                IvMasterErrorCode.Concurrency, seedVersionError);
        var seedMachine = seed.RouteSteps.SelectMany(x => x.Operations)
            .SingleOrDefault(x => x.Uid == request.OperationId)?
            .Machines.SingleOrDefault(x => x.Uid == request.WorkOrderMachineId && x.IsSelected);
        if (seedMachine is null)
            return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(
                IvMasterErrorCode.Validation, "The selected machine operation is unavailable.");

        var targetMachineCode = MachineScheduleAdvancedPlacementEngine.Normalize(seedMachine.MachineCode);
        var requestedMachineCode = string.IsNullOrWhiteSpace(request.MachineCode)
            ? targetMachineCode
            : MachineScheduleAdvancedPlacementEngine.Normalize(request.MachineCode);

        var currentSetsByMachine = await db.ProductionMachineScheduleSegmentSets.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.IsCurrent)
            .Select(x => new { x.Uid, x.WorkOrderMachineId })
            .ToDictionaryAsync(x => x.WorkOrderMachineId, x => x.Uid, cancellationToken);
        var branchSegments = await db.ProductionMachineScheduleSegments.AsNoTracking()
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode
                && x.SegmentStatus != ProductionMachineScheduleSegmentStatuses.Superseded)
            .Select(x => new { x.WorkOrderId, x.WorkOrderMachineId, x.SegmentSetId, x.MachineCode })
            .ToListAsync(cancellationToken);
        var activeBranchSegments = branchSegments
            .Where(x => !currentSetsByMachine.TryGetValue(x.WorkOrderMachineId, out var setId)
                || x.SegmentSetId == setId)
            .ToList();

        var sameMachineOrderIds = activeBranchSegments
            .Where(x =>
            {
                var normalized = MachineScheduleAdvancedPlacementEngine.Normalize(x.MachineCode);
                return (string.Equals(normalized, targetMachineCode, StringComparison.Ordinal)
                        || string.Equals(normalized, requestedMachineCode, StringComparison.Ordinal))
                    && x.WorkOrderMachineId != seedMachine.Uid;
            })
            .Select(x => x.WorkOrderId)
            .Distinct()
            .ToList();

        var machineCodes = seed.RouteSteps.SelectMany(x => x.Operations)
            .Select(x => x.GetSchedulingMachine()).OfType<ProductionWorkOrderMachine>().Select(m => m.MachineCode)
            .Append(seedMachine.MachineCode)
            .Append(request.MachineCode)
            .ToList();
        if (sameMachineOrderIds.Count > 0)
        {
            var peerMachineCodes = await db.ProductionWorkOrderMachines.AsNoTracking().EffectiveSchedulingMachines()
                .Where(x => x.Operation != null && x.Operation.WorkOrderId != null
                    && sameMachineOrderIds.Contains(x.Operation.WorkOrderId.Value))
                .Select(x => x.MachineCode)
                .ToListAsync(cancellationToken);
            machineCodes.AddRange(peerMachineCodes);
        }

        var lockedMachineCodes = machineCodes
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(MachineScheduleAdvancedPlacementEngine.Normalize)
            .ToHashSet(StringComparer.Ordinal);
        var lockedWorkOrderIds = sameMachineOrderIds
            .Append(request.WorkOrderId)
            .Distinct()
            .ToHashSet();

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // Canonical lock order: physical machines -> scheduling source -> WO execution locks.
            await ProductionMachineScheduleLock.AcquireManyAsync(
                db, scope.CompanyCode, lockedMachineCodes, cancellationToken);
            await WorkOrderSchedulingLock.AcquireAsync(
                db, scope.CompanyCode, exclusive: false, cancellationToken);
            await ProductionWorkOrderExecutionLock.AcquireManyAsync(
                db, scope.CompanyCode, scope.BranchCode!, lockedWorkOrderIds, cancellationToken);

            var lockedOrder = await LoadOrderAsync(db, scope, request.WorkOrderId, tracking: false, cancellationToken);
            if (lockedOrder is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(
                    IvMasterErrorCode.NotFound, "Work Order was not found in the current company and branch.");
            }
            var lockedVersionError = ValidateMultiSlotExpectedVersions(lockedOrder, request);
            if (lockedVersionError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(
                    IvMasterErrorCode.Concurrency, lockedVersionError);
            }

            var currentWriteCheck = await CheckMultiSlotWritesAsync(cancellationToken);
            if (currentWriteCheck.Error is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(
                    IvMasterErrorCode.Validation, currentWriteCheck.Error);
            }

            var builder = new MachineScheduleMultiSlotBuilder(
                db, scope, _capacity, _uom,
                new MachineScheduleAdvancedPlacementEngine(_machineCalendars, _calendarProvider),
                tracking: true);
            var built = await builder.BuildAsync(request, cancellationToken);
            if (!built.CanCommit)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(
                    IvMasterErrorCode.Validation,
                    string.Join(" ", built.Preview.Blockers));
            }

            if (HasLockScopeExpanded(built.Plan, lockedWorkOrderIds, lockedMachineCodes))
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(
                    IvMasterErrorCode.Concurrency,
                    "Schedule scope expanded after acquiring locks. Refresh the preview before committing.");
            }

            var token = await ComputeMultiSlotTokenAsync(db, scope, request, built, cancellationToken);
            if (!string.Equals(token, request.PreviewToken, StringComparison.Ordinal))
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(
                    IvMasterErrorCode.Concurrency,
                    "Schedule inputs changed after preview. Refresh the preview before committing.");
            }

            var audit = await PersistAsync(db, built.Plan, scope, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            var targetOrderPlan = built.Plan.Orders.FirstOrDefault(x => x.Order.Uid == request.WorkOrderId);
            var pinCount = built.EffectivePinnedKeys.Count;
            return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Ok(
                new MachineScheduleMultiSlotCommitResult
                {
                    WorkOrderId = request.WorkOrderId,
                    AuditEventId = audit.Uid,
                    NewWorkOrderScheduleRevision = built.Plan.TargetOrder.ScheduleRevision,
                    PinnedSlotCount = pinCount,
                    AffectedWorkOrderIds = built.Plan.AffectedWorkOrderIds,
                    CommittedStart = targetOrderPlan?.AfterStart,
                    CommittedCompletion = targetOrderPlan?.AfterCompletion,
                    Warnings = built.Preview.Warnings,
                    AffectedWorkOrders = built.Preview.AffectedWorkOrders,
                    Message = pinCount > 0
                        ? $"Multi-slot schedule updated with {pinCount} pinned slot(s) across {built.Plan.AffectedWorkOrderIds.Count} Work Order(s)."
                        : $"Pinned slot(s) removed and schedule reflowed across {built.Plan.AffectedWorkOrderIds.Count} Work Order(s)."
                });
        }
        catch (ProductionMachineScheduleLockException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(IvMasterErrorCode.Concurrency, ex.Message);
        }
        catch (WorkOrderSchedulingLockException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(IvMasterErrorCode.Concurrency, ex.Message);
        }
        catch (ProductionWorkOrderExecutionLockException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(IvMasterErrorCode.Concurrency, ex.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<MachineScheduleMultiSlotCommitResult>.Fail(
                IvMasterErrorCode.Concurrency,
                "The Work Order or machine schedule changed while committing. Refresh and retry.");
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task<(bool Ok, string? Error)> CheckMultiSlotWritesAsync(CancellationToken cancellationToken)
    {
        var segmentWriteEnabled = await _settings.GetFlagAsync(
            AppSettingModules.Planning,
            AppSettingCatalogue.PlanningKeys.MachineScheduleSegmentWriteEnabled,
            cancellationToken);
        var readiness = await _readiness.GetReadinessAsync(cancellationToken);
        if (!segmentWriteEnabled)
            return (false,
                "Multi-slot pinned planning is disabled by MACHINE_SCHEDULE_SEGMENT_WRITE_ENABLED. "
                + "Existing segmented data remains readable.");
        if (!readiness.IsWriteReady)
            return (false,
                "Multi-slot pinned planning is disabled until planner readiness passes. "
                + string.Join(" ", readiness.BlockingReasons));
        if (!readiness.PinSchemaReady)
            return (false,
                "Multi-slot pinned planning is disabled because the pinned-window schema (PinPolicy, PinSlotKey, "
                + "RequestedWindowStartDateTime, RequestedWindowEndDateTime, check constraints, and unique index) is not installed. "
                + "Apply scripts/alter-prmachine-schedule-pinned-windows.sql first.");
        return (true, null);
    }

    private static string? ValidateMultiSlotRequest(MachineScheduleMultiSlotRequest request, bool requireToken)
    {
        if (request is null || request.WorkOrderId <= 0 || request.OperationId <= 0 || request.WorkOrderMachineId <= 0)
            return "A valid Work Order, operation, and selected machine are required.";
        if (string.IsNullOrWhiteSpace(request.MachineCode))
            return "A selected machine code is required.";
        if (request.ExpectedWorkOrderScheduleRevision < 0 || request.ExpectedMachineScheduleRevision < 0)
            return "Expected schedule revisions cannot be negative.";
        if (request.ExpectedWorkOrderRowVersion.Length == 0 || request.ExpectedMachineRowVersion.Length == 0)
            return "Refresh the board before previewing this schedule change.";
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > 500)
            return "Enter a reason of no more than 500 characters.";
        if (request.Slots.Count == 0 && request.RemovePinKeys.Count == 0)
            return "Specify at least one pinned slot to add/update or at least one pinned slot to remove.";
        if (request.Slots.Count > MachineScheduleMultiSlotRequest.MaxPinnedSlotsPerMachine)
            return $"At most {MachineScheduleMultiSlotRequest.MaxPinnedSlotsPerMachine} pinned slots can be requested per machine operation.";
        if (requireToken && string.IsNullOrWhiteSpace(request.PreviewToken))
            return "Run Preview Changes before committing the multi-slot schedule.";

        var seenSlotKeys = new HashSet<Guid>();
        foreach (var slot in request.Slots)
        {
            if (slot.PinSlotKey == Guid.Empty)
                return "Every pinned slot requires a non-empty stable PinSlotKey generated before preview.";
            if (!seenSlotKeys.Add(slot.PinSlotKey))
                return $"Duplicate PinSlotKey {slot.PinSlotKey} in request.";
            if (slot.RequestedStart == default || slot.RequestedEnd == default || slot.RequestedEnd <= slot.RequestedStart)
                return "Every pinned slot requires a positive requested window (end must be after start).";
            if ((slot.RequestedEnd - slot.RequestedStart).TotalDays > MachineScheduleMultiSlotRequest.MaxSlotWindowDays)
                return $"A single pinned slot window cannot exceed {MachineScheduleMultiSlotRequest.MaxSlotWindowDays} days.";

            switch (slot.Mode)
            {
                case MachineScheduleMultiSlotMode.FillWindow:
                    if (slot.TargetQty is not null || slot.TargetProductiveMinutes is not null)
                        return "Fill Shift/Window mode cannot also specify a Target Qty or Target Productive Minutes.";
                    break;
                case MachineScheduleMultiSlotMode.TargetQty:
                    if (slot.TargetQty is not > 0m || slot.TargetProductiveMinutes is not null)
                        return "Target Qty mode requires a positive TargetQty and cannot specify TargetProductiveMinutes.";
                    break;
                case MachineScheduleMultiSlotMode.TargetProductiveMinutes:
                    if (slot.TargetProductiveMinutes is not > 0m || slot.TargetQty is not null)
                        return "Target Productive Minutes mode requires positive TargetProductiveMinutes and cannot specify TargetQty.";
                    break;
                default:
                    return "Unsupported slot sizing mode.";
            }
        }

        var seenRemoveKeys = new HashSet<Guid>();
        foreach (var removeKey in request.RemovePinKeys)
        {
            if (removeKey == Guid.Empty)
                return "RemovePinKeys cannot contain an empty GUID.";
            if (!seenRemoveKeys.Add(removeKey))
                return $"Duplicate PinSlotKey {removeKey} in RemovePinKeys.";
            if (seenSlotKeys.Contains(removeKey))
                return $"PinSlotKey {removeKey} cannot be edited and removed in the same request.";
        }

        return null;
    }

    private static string? ValidateMultiSlotExpectedVersions(
        ProductionWorkOrder order,
        MachineScheduleMultiSlotRequest request)
    {
        if (order.ScheduleRevision != request.ExpectedWorkOrderScheduleRevision
            || !order.RowVersion.AsSpan().SequenceEqual(request.ExpectedWorkOrderRowVersion))
            return "Work Order schedule changed since the board was loaded. Refresh and preview again.";
        var operation = order.RouteSteps.SelectMany(x => x.Operations).SingleOrDefault(x => x.Uid == request.OperationId);
        var machine = operation?.Machines.SingleOrDefault(x => x.Uid == request.WorkOrderMachineId && x.IsSelected);
        if (operation is null || machine is null)
            return "The selected operation or machine no longer belongs to this Work Order.";
        if (machine.ScheduleRevision != request.ExpectedMachineScheduleRevision
            || !machine.RowVersion.AsSpan().SequenceEqual(request.ExpectedMachineRowVersion))
            return "Machine schedule changed since the board was loaded. Refresh and preview again.";
        return null;
    }

    private static async Task<string> ComputeMultiSlotTokenAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        MachineScheduleMultiSlotRequest request,
        MachineScheduleMultiSlotBuildResult built,
        CancellationToken cancellationToken)
    {
        var plan = built.Plan;
        var machineIds = plan.AffectedMachineIds
            .Concat(plan.Orders.SelectMany(order => order.Order.RouteSteps)
                .SelectMany(step => step.Operations)
                .Select(operation => operation.GetSchedulingMachine()).OfType<ProductionWorkOrderMachine>().Select(m => m.Uid))
            .Distinct()
            .OrderBy(x => x)
            .ToList();

        var segments = machineIds.Count == 0
            ? []
            : await db.ProductionMachineScheduleSegments.AsNoTracking()
                .Where(x => machineIds.Contains(x.WorkOrderMachineId))
                .OrderBy(x => x.Uid)
                .Select(x => new
                {
                    x.Uid,
                    x.SegmentStatus,
                    x.PinPolicy,
                    x.PinSlotKey,
                    x.RequestedWindowStartDateTime,
                    x.RequestedWindowEndDateTime,
                    x.MachineScheduleRevision,
                    x.PlannedStartDateTime,
                    x.PlannedCompletionDateTime,
                    x.PlannedOutputQty,
                    RowVersion = Convert.ToBase64String(x.RowVersion)
                })
                .ToListAsync(cancellationToken);

        var allocations = machineIds.Count == 0
            ? []
            : await db.ProductionMachineScheduleAllocations.AsNoTracking()
                .Where(x => machineIds.Contains(x.WorkOrderMachineId))
                .OrderBy(x => x.Uid)
                .Select(x => new
                {
                    x.Uid,
                    x.FragmentNo,
                    x.ScheduleRevision,
                    x.StartDateTime,
                    x.EndDateTime,
                    x.MachineScheduleSegmentId,
                    x.ScheduleSourceHash
                })
                .ToListAsync(cancellationToken);

        var allocationIds = allocations.Select(x => x.Uid).ToList();
        var allocationSegments = allocationIds.Count == 0
            ? []
            : await db.ProductionMachineScheduleAllocationSegments.AsNoTracking()
                .Where(x => allocationIds.Contains(x.AllocationId))
                .OrderBy(x => x.Uid)
                .Select(x => new { x.Uid, x.AllocationId, x.SegmentId })
                .ToListAsync(cancellationToken);

        var currentSets = machineIds.Count == 0
            ? []
            : await db.ProductionMachineScheduleSegmentSets.AsNoTracking()
                .Where(x => machineIds.Contains(x.WorkOrderMachineId) && x.IsCurrent)
                .OrderBy(x => x.Uid)
                .Select(x => new
                {
                    x.Uid,
                    x.WorkOrderMachineId,
                    x.Mode,
                    x.PlanningState,
                    x.PlannedQtyBasis,
                    x.ScheduleSourceHash,
                    x.MachineScheduleRevision,
                    RowVersion = Convert.ToBase64String(x.RowVersion)
                })
                .ToListAsync(cancellationToken);

        var holds = machineIds.Count == 0
            ? []
            : await db.ProductionWorkOrderScheduleHolds.AsNoTracking()
                .Where(x => machineIds.Contains(x.WorkOrderMachineId)
                    && x.Status == ProductionScheduleHoldStatuses.Active)
                .OrderBy(x => x.Uid)
                .Select(x => new
                {
                    x.Uid,
                    x.Status,
                    x.HoldType,
                    x.HoldFrom,
                    x.ResumeNotBefore,
                    RowVersion = Convert.ToBase64String(x.RowVersion)
                })
                .ToListAsync(cancellationToken);

        var payload = new
        {
            Scope = $"{scope.CompanyCode}:{scope.BranchCode}",
            Request = new
            {
                request.WorkOrderId,
                request.OperationId,
                request.WorkOrderMachineId,
                MachineCode = MachineScheduleAdvancedPlacementEngine.Normalize(request.MachineCode),
                request.IncludeRestartSetup,
                Reason = request.Reason.Trim(),
                Slots = request.Slots
                    .OrderBy(s => s.RequestedStart)
                    .ThenBy(s => s.RequestedEnd)
                    .ThenBy(s => s.PinSlotKey)
                    .Select(s => new
                    {
                        s.PinSlotKey,
                        RequestedStart = DateTime.SpecifyKind(s.RequestedStart, DateTimeKind.Unspecified),
                        RequestedEnd = DateTime.SpecifyKind(s.RequestedEnd, DateTimeKind.Unspecified),
                        s.Mode,
                        s.TargetQty,
                        s.TargetProductiveMinutes,
                        s.AllowAdjustedStart,
                        Note = (s.Note ?? string.Empty).Trim()
                    }).ToList(),
                RemovePinKeys = request.RemovePinKeys.OrderBy(x => x).ToList()
            },
            Orders = plan.Orders.OrderBy(x => x.Order.Uid).Select(x => new
            {
                x.Order.Uid,
                x.Order.ScheduleRevision,
                RowVersion = Convert.ToBase64String(x.Order.RowVersion),
                x.Order.PlannedStartDateTime,
                x.Order.PlannedCompletionDateTime
            }).ToList(),
            Proposal = plan.AllSegments
                .OrderBy(x => x.WorkOrderMachineId)
                .ThenBy(x => x.Start)
                .ThenBy(x => x.PinSlotKey ?? Guid.Empty)
                .Select(x => new
                {
                    x.WorkOrderId,
                    x.WorkOrderMachineId,
                    x.OperationId,
                    x.Kind,
                    x.PinPolicy,
                    x.PinSlotKey,
                    x.RequestedWindowStart,
                    x.RequestedWindowEnd,
                    x.Qty,
                    x.Start,
                    x.Completion,
                    x.SourceHash,
                    Fragments = x.Fragments.Select(f => new { f.Start, f.End }).ToList()
                }).ToList(),
            CapacitySourceStamps = built.CapacitySourceStamps,
            Segments = segments,
            SegmentSets = currentSets,
            Allocations = allocations,
            AllocationSegments = allocationSegments,
            Holds = holds
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload)));
    }
}
