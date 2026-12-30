using System.Security.Cryptography;
using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Planning;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed class MachineScheduleRescheduleRequest
{
    public long WorkOrderId { get; init; }
    public long OperationId { get; init; }
    public long WorkOrderMachineId { get; init; }
    public string MachineCode { get; init; } = string.Empty;
    public DateTime RequestedStart { get; init; }
    public int ExpectedWorkOrderScheduleRevision { get; init; }
    public byte[] ExpectedWorkOrderRowVersion { get; init; } = [];
    public int ExpectedMachineScheduleRevision { get; init; }
    public byte[] ExpectedMachineRowVersion { get; init; } = [];
    public string Reason { get; init; } = string.Empty;
    public string? PreviewToken { get; init; }
}

public sealed class MachineScheduleRescheduleChange
{
    public long OperationId { get; init; }
    public string OperationCode { get; init; } = string.Empty;
    public string? OperationDescription { get; init; }
    public string? WorkCentreCode { get; init; }
    public string? MachineCode { get; init; }
    public DateTime BeforeStart { get; init; }
    public DateTime BeforeCompletion { get; init; }
    public DateTime AfterStart { get; init; }
    public DateTime AfterCompletion { get; init; }
}

public sealed class MachineScheduleReschedulePreview
{
    public long WorkOrderId { get; init; }
    public string WorkOrderNo { get; init; } = string.Empty;
    public long TargetOperationId { get; init; }
    public string TargetMachineCode { get; init; } = string.Empty;
    public DateTime CurrentStart { get; init; }
    public DateTime CurrentCompletion { get; init; }
    public DateTime? ProposedStart { get; init; }
    public DateTime? ProposedCompletion { get; init; }
    public DateTime WorkOrderStartBefore { get; init; }
    public DateTime WorkOrderCompletionBefore { get; init; }
    public DateTime? WorkOrderStartAfter { get; init; }
    public DateTime? WorkOrderCompletionAfter { get; init; }
    public IReadOnlyList<MachineScheduleRescheduleChange> Changes { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<string> Blockers { get; init; } = [];
    public string? PreviewToken { get; init; }
    public bool CanCommit => Blockers.Count == 0 && !string.IsNullOrWhiteSpace(PreviewToken);
}

public sealed class MachineScheduleRescheduleCommitResult
{
    public long WorkOrderId { get; init; }
    public long AuditEventId { get; init; }
    public int NewWorkOrderScheduleRevision { get; init; }
    public IReadOnlyList<long> AffectedOperationIds { get; init; } = [];
    public DateTime? CommittedStart { get; init; }
    public DateTime? CommittedCompletion { get; init; }
    public string Message { get; init; } = string.Empty;
}

public interface IMachineScheduleRescheduleService
{
    Task<IvMasterOperationResult<MachineScheduleReschedulePreview>> PreviewRescheduleAsync(
        MachineScheduleRescheduleRequest request,
        CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<MachineScheduleRescheduleCommitResult>> CommitRescheduleAsync(
        MachineScheduleRescheduleRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Server-authoritative preview and commit for same-machine forward moves. Preview is read-only;
/// Commit repeats the calculation under machine and execution locks and persists only schedule
/// fields, revisions, allocation fragments, and audit evidence.
/// </summary>
public sealed class MachineScheduleRescheduleService : IMachineScheduleRescheduleService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _access;
    private readonly IMachineSchedulePlannerReadinessService _readiness;
    private readonly IProductionCalendarScheduleDataLoader _machineCalendars;
    private readonly IWorkOrderCalendarProvider _calendarProvider;
    private readonly IProductionMachineCapacityService _capacity;

    public MachineScheduleRescheduleService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService access,
        IMachineSchedulePlannerReadinessService readiness,
        IProductionCalendarScheduleDataLoader machineCalendars,
        IWorkOrderCalendarProvider calendarProvider,
        IProductionMachineCapacityService? capacity = null)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _access = access;
        _readiness = readiness;
        _machineCalendars = machineCalendars;
        _calendarProvider = calendarProvider;
        _capacity = capacity ?? new ProductionMachineCapacityService(dbFactory);
    }

    public async Task<IvMasterOperationResult<MachineScheduleReschedulePreview>> PreviewRescheduleAsync(
        MachineScheduleRescheduleRequest request,
        CancellationToken cancellationToken = default)
    {
        var authorization = await AuthorizeAsync(cancellationToken);
        if (authorization.Error is not null)
            return IvMasterOperationResult<MachineScheduleReschedulePreview>.Fail(
                authorization.Error.Value.Code, authorization.Error.Value.Message);

        var invalid = ValidateRequest(request, requireToken: false);
        if (invalid is not null)
            return IvMasterOperationResult<MachineScheduleReschedulePreview>.Fail(IvMasterErrorCode.Validation, invalid);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var order = await LoadOrderAsync(db, authorization.Scope!, request.WorkOrderId, tracking: false, cancellationToken);
        if (order is null)
            return IvMasterOperationResult<MachineScheduleReschedulePreview>.Fail(
                IvMasterErrorCode.NotFound, "Work Order was not found in the current company and branch.");

        var versionError = ValidateExpectedVersions(order, request);
        if (versionError is not null)
            return IvMasterOperationResult<MachineScheduleReschedulePreview>.Fail(IvMasterErrorCode.Concurrency, versionError);

        var proposal = await BuildProposalAsync(db, order, request, cancellationToken);
        return IvMasterOperationResult<MachineScheduleReschedulePreview>.Ok(proposal.Preview);
    }

    public async Task<IvMasterOperationResult<MachineScheduleRescheduleCommitResult>> CommitRescheduleAsync(
        MachineScheduleRescheduleRequest request,
        CancellationToken cancellationToken = default)
    {
        var authorization = await AuthorizeAsync(cancellationToken);
        if (authorization.Error is not null)
            return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(
                authorization.Error.Value.Code, authorization.Error.Value.Message);

        var invalid = ValidateRequest(request, requireToken: true);
        if (invalid is not null)
            return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(IvMasterErrorCode.Validation, invalid);

        var readiness = await _readiness.GetReadinessAsync(cancellationToken);
        if (!readiness.IsWriteReady)
            return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(
                IvMasterErrorCode.Validation,
                "Machine schedule changes are disabled until allocation backfill, calendar evidence, and release readiness pass. "
                + string.Join(" ", readiness.BlockingReasons));

        var scope = authorization.Scope!;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var seed = await LoadOrderAsync(db, scope, request.WorkOrderId, tracking: false, cancellationToken);
            if (seed is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(
                    IvMasterErrorCode.NotFound, "Work Order was not found in the current company and branch.");
            }

            var seedVersionError = ValidateExpectedVersions(seed, request);
            if (seedVersionError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(
                    IvMasterErrorCode.Concurrency, seedVersionError);
            }

            var seedTarget = ResolveTarget(seed, request);
            if (seedTarget.Operation is null || seedTarget.Machine is null || seedTarget.Step is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(
                    IvMasterErrorCode.Validation, seedTarget.Error ?? "The selected machine operation is unavailable.");
            }

            var seedAffected = GetAffectedOperations(seed, seedTarget.Step, seedTarget.Operation);
            var machineCodes = seedAffected
                .SelectMany(x => x.Machines.Where(m => m.IsSelected).Select(m => m.MachineCode))
                .Append(seedTarget.Machine.MachineCode)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            await ProductionMachineScheduleLock.AcquireManyAsync(
                db, scope.CompanyCode, machineCodes, cancellationToken);
            await WorkOrderSchedulingLock.AcquireAsync(
                db, scope.CompanyCode, exclusive: false, cancellationToken);
            await ProductionWorkOrderExecutionLock.AcquireAsync(
                db, scope.CompanyCode, scope.BranchCode!, request.WorkOrderId, cancellationToken);

            var order = await LoadOrderAsync(db, scope, request.WorkOrderId, tracking: true, cancellationToken);
            if (order is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(
                    IvMasterErrorCode.NotFound, "Work Order was not found in the current company and branch.");
            }

            var versionError = ValidateExpectedVersions(order, request);
            if (versionError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(IvMasterErrorCode.Concurrency, versionError);
            }

            var currentReadiness = await _readiness.GetReadinessAsync(cancellationToken);
            if (!currentReadiness.IsWriteReady)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(
                    IvMasterErrorCode.Validation,
                    "Machine schedule changes are disabled until runtime readiness passes. "
                    + string.Join(" ", currentReadiness.BlockingReasons));
            }

            var proposal = await BuildProposalAsync(db, order, request, cancellationToken);
            if (!proposal.Preview.CanCommit)
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(
                    IvMasterErrorCode.Validation,
                    string.Join(" ", proposal.Preview.Blockers));
            }

            if (!string.Equals(proposal.Preview.PreviewToken, request.PreviewToken, StringComparison.Ordinal))
            {
                await tx.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(
                    IvMasterErrorCode.Concurrency, "Schedule inputs changed after preview. Refresh the preview before committing.");
            }

            var audit = await ApplyProposalAsync(db, order, scope, request, proposal, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Ok(new MachineScheduleRescheduleCommitResult
            {
                WorkOrderId = order.Uid,
                AuditEventId = audit.Uid,
                NewWorkOrderScheduleRevision = order.ScheduleRevision,
                AffectedOperationIds = proposal.Changes.Select(x => x.Operation.Uid).Distinct().Order().ToList(),
                CommittedStart = proposal.TargetOperation.PlannedStartDateTime,
                CommittedCompletion = proposal.TargetOperation.PlannedCompletionDateTime,
                Message = "Machine schedule updated."
            });
        }
        catch (ProductionMachineScheduleLockException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(IvMasterErrorCode.Concurrency, ex.Message);
        }
        catch (WorkOrderSchedulingLockException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(IvMasterErrorCode.Concurrency, ex.Message);
        }
        catch (ProductionWorkOrderExecutionLockException ex)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(IvMasterErrorCode.Concurrency, ex.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<MachineScheduleRescheduleCommitResult>.Fail(
                IvMasterErrorCode.Concurrency, "The Work Order changed while the schedule was being committed. Refresh and retry.");
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task<(InventoryTenantScope? Scope, (IvMasterErrorCode Code, string Message)? Error)> AuthorizeAsync(
        CancellationToken cancellationToken)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
            return (null, (IvMasterErrorCode.InvalidScope, "A company and branch context is required."));
        if (!await _access.CanAsync(MenuCodes.PlanningMachineSchedulePlanner, PermissionCodes.Access, cancellationToken)
            || !await _access.CanAsync(MenuCodes.PlanningMachineSchedulePlanner, PermissionCodes.Edit, cancellationToken))
            return (null, (IvMasterErrorCode.AccessDenied, "Edit access to Machine Schedule Planner is required."));
        return (scope, null);
    }

    private static string? ValidateRequest(MachineScheduleRescheduleRequest request, bool requireToken)
    {
        if (request is null || request.WorkOrderId <= 0 || request.OperationId <= 0 || request.WorkOrderMachineId <= 0)
            return "A valid Work Order, operation, and selected machine are required.";
        if (string.IsNullOrWhiteSpace(request.MachineCode))
            return "A selected machine code is required.";
        if (request.RequestedStart == default)
            return "A requested start date and time is required.";
        if (request.ExpectedWorkOrderScheduleRevision < 0 || request.ExpectedMachineScheduleRevision < 0)
            return "Expected schedule revisions cannot be negative.";
        if (request.ExpectedWorkOrderRowVersion.Length == 0 || request.ExpectedMachineRowVersion.Length == 0)
            return "Refresh the board before previewing this schedule change.";
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > 500)
            return "Enter a reason of no more than 500 characters.";
        if (requireToken && string.IsNullOrWhiteSpace(request.PreviewToken))
            return "Create a fresh preview before committing the schedule change.";
        return null;
    }

    private static string? ValidateExpectedVersions(ProductionWorkOrder order, MachineScheduleRescheduleRequest request)
    {
        if (order.ScheduleRevision != request.ExpectedWorkOrderScheduleRevision
            || !order.RowVersion.AsSpan().SequenceEqual(request.ExpectedWorkOrderRowVersion))
            return "Work Order schedule changed since the board was loaded. Refresh and preview again.";

        var target = ResolveTarget(order, request);
        if (target.Operation is null || target.Machine is null)
            return target.Error ?? "The selected machine operation is no longer available.";
        if (target.Machine.ScheduleRevision != request.ExpectedMachineScheduleRevision
            || !target.Machine.RowVersion.AsSpan().SequenceEqual(request.ExpectedMachineRowVersion))
            return "Machine schedule changed since the board was loaded. Refresh and preview again.";
        return null;
    }

    private static (ProductionWorkOrderOperation? Operation, ProductionWorkOrderMachine? Machine,
        ProductionWorkOrderRouteStep? Step, string? Error) ResolveTarget(
        ProductionWorkOrder order,
        MachineScheduleRescheduleRequest request)
    {
        var operation = order.RouteSteps.SelectMany(x => x.Operations)
            .SingleOrDefault(x => x.Uid == request.OperationId);
        var machine = operation?.Machines.SingleOrDefault(x => x.Uid == request.WorkOrderMachineId && x.IsSelected);
        var step = order.RouteSteps.SingleOrDefault(x => x.Uid == operation?.RouteStepId);
        if (operation is null || machine is null || step is null)
            return (null, null, null, "The selected operation or machine no longer belongs to this Work Order.");
        if (!PrProcessTypes.SupportsMachine(operation.ProcessType))
            return (null, null, null, "Only a machine-based operation can be moved on this board.");
        if (!string.Equals(Normalize(machine.MachineCode), Normalize(request.MachineCode), StringComparison.Ordinal))
            return (null, null, null, "Cross-machine schedule changes are not supported.");
        return (operation, machine, step, null);
    }

    private async Task<ScheduleProposal> BuildProposalAsync(
        AppDbContext db,
        ProductionWorkOrder order,
        MachineScheduleRescheduleRequest request,
        CancellationToken cancellationToken)
    {
        var target = ResolveTarget(order, request);
        var blockers = new List<string>();
        var warnings = new List<string>();
        if (target.Operation is null || target.Machine is null || target.Step is null)
        {
            blockers.Add(target.Error ?? "The selected machine operation is unavailable.");
            return ScheduleProposal.Blocked(EmptyPreview(order, request, blockers));
        }

        if (order.Status is not (ProductionWorkOrderStatuses.Released or ProductionWorkOrderStatuses.InProgress))
            blockers.Add("Only Released or In Progress Work Orders can be rescheduled.");
        if (string.Equals(order.SchedulingDirection, ProductionSchedulingDirections.Backward, StringComparison.OrdinalIgnoreCase))
            blockers.Add("Backward-scheduled Work Orders remain locked until backward placement is proven.");
        if (order.SnapshotFormatVersion != ProductionSnapshotFormatVersions.Current)
            blockers.Add("Legacy Work Order snapshots are not eligible for schedule-only changes.");
        if (order.GoodQty > 0m || order.ScrapQty > 0m || order.RejectQty > 0m || order.HoldQty > 0m
            || order.ApprovedVarianceQty > 0m)
            blockers.Add("Work Order execution quantities show that production has started.");

        var affected = GetAffectedOperations(order, target.Step, target.Operation);
        if (affected.Any(x => x.RemainingScheduleMachineId.HasValue))
        {
            blockers.Add("This action cannot change an operation with a reassigned remaining schedule.");
            return ScheduleProposal.Blocked(EmptyPreview(order, request, blockers));
        }
        var workOrderStartBefore = order.PlannedStartDateTime;
        var workOrderCompletionBefore = order.PlannedCompletionDateTime;
        if (affected.Count == 0)
            blockers.Add("No operation schedule would change.");
        if (affected.Any(HasExecutionQuantity))
            blockers.Add("One or more affected operations already contain execution quantities.");

        var affectedIds = affected.Select(x => x.Uid).ToList();
        var outputRows = await db.ProductionOutputs.AsNoTracking()
            .Where(x => affectedIds.Contains(x.WorkOrderOperationId)
                && ((x.Status == ProductionOutputStatuses.New && x.DeletedAtUtc == null)
                    || x.Status == ProductionOutputStatuses.Posted
                    || x.PostingId != null))
            .Select(x => new { x.WorkOrderOperationId, x.Status, x.PostingId })
            .ToListAsync(cancellationToken);
        foreach (var group in outputRows.GroupBy(x => x.PostingId is not null
                     ? ProductionOutputStatuses.Posted : x.Status, StringComparer.OrdinalIgnoreCase))
        {
            var status = group.Key;
            var label = status switch
            {
                ProductionOutputStatuses.New => "NEW Daily Production drafts",
                ProductionOutputStatuses.Posted => "POSTED Daily Production history",
                _ => status
            };
            blockers.Add($"{group.Select(x => x.WorkOrderOperationId).Distinct().Count()} affected operation(s) have {label}; resolve them before rescheduling.");
        }

        var affectedMachinePairs = affected
            .SelectMany(operation => operation.Machines.Where(machine => machine.IsSelected)
                .Select(machine => (Operation: operation, Machine: machine)))
            .ToList();
        var affectedMachineIds = affectedMachinePairs.Select(x => x.Machine.Uid).ToHashSet();

        // Simple move is only valid while the machine revision is still one normal segment with
        // no hold or execution structure. An advanced split must never be silently flattened.
        if (affectedMachineIds.Count > 0)
        {
            var currentSegments = await db.ProductionMachineScheduleSegments.AsNoTracking()
                .Where(x => affectedMachineIds.Contains(x.WorkOrderMachineId)
                    && x.SegmentStatus != ProductionMachineScheduleSegmentStatuses.Superseded)
                .ToListAsync(cancellationToken);
            var currentSets = await db.ProductionMachineScheduleSegmentSets.AsNoTracking()
                .Where(x => affectedMachineIds.Contains(x.WorkOrderMachineId) && x.IsCurrent)
                .ToListAsync(cancellationToken);
            var hasNonStandardSet = currentSets.Any(x =>
                !string.Equals(x.Mode, ProductionMachineScheduleSegmentSetModes.FullPlan, StringComparison.Ordinal)
                || !string.Equals(x.PlanningState, ProductionMachineSchedulePlanningStates.Scheduled, StringComparison.Ordinal));
            var hasAdvancedSegment = hasNonStandardSet
                || currentSegments
                    .GroupBy(x => x.WorkOrderMachineId)
                    .Any(group => group.Count() > 1)
                || currentSegments.Any(x =>
                    !string.Equals(x.SegmentKind, ProductionMachineScheduleSegmentKinds.Original, StringComparison.Ordinal));
            if (MachineSchedulePinGuard.HasPinned(currentSegments))
            {
                blockers.Add("This operation has pinned schedule slot(s). "
                    + "Use Plan Slots to edit or release pinned windows.");
            }
            else if (hasAdvancedSegment)
            {
                blockers.Add("This operation uses an advanced split/execution schedule. "
                    + "Use Advanced Schedule / Replan Remaining.");
            }

            var hasActiveHold = await db.ProductionWorkOrderScheduleHolds.AsNoTracking()
                .AnyAsync(x => affectedMachineIds.Contains(x.WorkOrderMachineId)
                    && x.Status == ProductionScheduleHoldStatuses.Active, cancellationToken);
            if (hasActiveHold)
            {
                blockers.Add("This operation has an active schedule hold. Release the hold before moving it.");
            }
        }

        var excludedMachineIds = affectedMachinePairs.Select(x => x.Machine.Uid).ToHashSet();
        var machineCodes = affectedMachinePairs.Select(x => x.Machine.MachineCode)
            .Append(target.Machine.MachineCode)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var capacity = await LoadExistingCapacityAsync(
            db, order.CompanyCode, order.BranchCode, machineCodes, excludedMachineIds, cancellationToken);
        blockers.AddRange(capacity.Blockers);
        warnings.AddRange(capacity.Warnings);
        if (blockers.Count > 0)
            return ScheduleProposal.Blocked(EmptyPreview(order, request, blockers, warnings));

        var before = affected.ToDictionary(
            x => x.Uid,
            x => (Start: x.PlannedStartDateTime, Completion: x.PlannedCompletionDateTime));
        var placements = new List<OperationPlacement>();
        var completionByStep = new Dictionary<long, DateTime>();
        var requestedStart = DateTime.SpecifyKind(request.RequestedStart, DateTimeKind.Unspecified);
        var groupAnchor = order.RouteSteps
            .Where(x => x.StageSequence < target.Step.StageSequence)
            .Select(StepCompletion)
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .DefaultIfEmpty(requestedStart)
            .Max();

        var stages = order.RouteSteps.GroupBy(x => x.StageSequence).OrderBy(x => x.Key).ToList();
        foreach (var stage in stages)
        {
            var stageCompletions = new List<DateTime>();
            foreach (var step in stage.OrderBy(x => x.WorkCentreCode, StringComparer.Ordinal).ThenBy(x => x.Uid))
            {
                var isTargetStep = step.Uid == target.Step.Uid;
                var isLaterStage = step.StageSequence > target.Step.StageSequence;
                if (step.StageSequence < target.Step.StageSequence || (!isTargetStep && !isLaterStage))
                {
                    var unchangedCompletion = StepCompletion(step);
                    if (unchangedCompletion is null)
                    {
                        blockers.Add($"Route step {step.StageSequence} has no saved completion time.");
                        continue;
                    }
                    completionByStep[step.Uid] = unchangedCompletion.Value;
                    stageCompletions.Add(unchangedCompletion.Value);
                    continue;
                }

                var cursor = groupAnchor;
                var operations = step.Operations.OrderBy(x => x.ProcessSequence)
                    .ThenBy(x => x.OperationCode, StringComparer.Ordinal).ThenBy(x => x.Uid).ToList();
                foreach (var processGroup in operations.GroupBy(x => x.ProcessSequence).OrderBy(x => x.Key))
                {
                    var parallelCompletions = new List<DateTime>();
                    foreach (var operation in processGroup)
                    {
                        var reschedule = isLaterStage
                            || (isTargetStep && operation.ProcessSequence > target.Operation.ProcessSequence)
                            || operation.Uid == target.Operation.Uid;
                        if (!reschedule)
                        {
                            if (operation.PlannedCompletionDateTime is null)
                            {
                                blockers.Add($"Operation {operation.OperationCode} has no saved completion time.");
                                continue;
                            }
                            parallelCompletions.Add(operation.PlannedCompletionDateTime.Value);
                            continue;
                        }

                        var earliest = ResolveEarliest(operation, cursor, completionByStep);
                        if (operation.Uid == target.Operation.Uid && requestedStart > earliest)
                            earliest = requestedStart;

                        var placement = await PlaceOperationAsync(
                            order, operation, earliest, capacity.OccupiedByMachine, cancellationToken);
                        if (placement.Error is not null)
                        {
                            blockers.Add(placement.Error);
                            continue;
                        }

                        operation.PlannedStartDateTime = placement.Start;
                        operation.PlannedCompletionDateTime = placement.Completion;
                        if (placement.Machine is not null)
                        {
                            ApplyMachineProvenance(operation, placement.Machine, placement);
                            capacity.OccupiedByMachine[Normalize(placement.Machine.MachineCode)]
                                .AddRange(placement.ConsumedIntervals);
                        }
                        else
                        {
                            operation.CalendarSourceType = ProductionCalendarSourceTypes.PlantDefault;
                            operation.CalendarSourceId = placement.CalendarSourceId;
                            operation.CalendarSourceLastModified = placement.CalendarSourceLastModified;
                            operation.CalendarHorizonStart = placement.HorizonStart.ToDateTime(TimeOnly.MinValue);
                            operation.CalendarHorizonEnd = placement.HorizonEnd.ToDateTime(TimeOnly.MinValue);
                            operation.ScheduleSourceHash = placement.SourceHash;
                        }
                        placements.Add(new OperationPlacement(operation, placement));
                        parallelCompletions.Add(placement.Completion);
                    }

                    if (parallelCompletions.Count > 0)
                        cursor = parallelCompletions.Max();
                }

                var starts = step.Operations.Where(x => x.PlannedStartDateTime is not null)
                    .Select(x => x.PlannedStartDateTime!.Value).ToList();
                var ends = step.Operations.Where(x => x.PlannedCompletionDateTime is not null)
                    .Select(x => x.PlannedCompletionDateTime!.Value).ToList();
                if (starts.Count == 0 || ends.Count == 0)
                {
                    blockers.Add($"Route step {step.StageSequence} has incomplete operation dates.");
                    continue;
                }
                step.PlannedStartDateTime = starts.Min();
                step.PlannedCompletionDateTime = ends.Max();
                completionByStep[step.Uid] = step.PlannedCompletionDateTime.Value;
                stageCompletions.Add(step.PlannedCompletionDateTime.Value);
            }

            if (stageCompletions.Count > 0)
                groupAnchor = stageCompletions.Max();
        }

        var hasScheduleChanges = placements.Any(x =>
        {
            var previous = before[x.Operation.Uid];
            return previous.Start != x.Operation.PlannedStartDateTime
                || previous.Completion != x.Operation.PlannedCompletionDateTime;
        });
        if (blockers.Count > 0 || !hasScheduleChanges)
        {
            if (blockers.Count == 0)
                blockers.Add("The requested start produces no schedule change.");
            return ScheduleProposal.Blocked(EmptyPreview(order, request, blockers, warnings));
        }

        order.PlannedStartDateTime = order.RouteSteps
            .Where(x => x.PlannedStartDateTime is not null)
            .Select(x => x.PlannedStartDateTime!.Value)
            .DefaultIfEmpty(order.PlannedStartDateTime).Min();
        order.PlannedCompletionDateTime = order.RouteSteps
            .Where(x => x.PlannedCompletionDateTime is not null)
            .Select(x => x.PlannedCompletionDateTime!.Value)
            .DefaultIfEmpty(order.PlannedCompletionDateTime).Max();

        var changes = placements.Select(x => new MachineScheduleRescheduleChange
        {
            OperationId = x.Operation.Uid,
            OperationCode = x.Operation.OperationCode,
            OperationDescription = x.Operation.OperationDescription,
            WorkCentreCode = order.RouteSteps.FirstOrDefault(s => s.Uid == x.Operation.RouteStepId)?.WorkCentreCode,
            MachineCode = x.Placement.Machine?.MachineCode,
            BeforeStart = before[x.Operation.Uid].Start ?? default,
            BeforeCompletion = before[x.Operation.Uid].Completion ?? default,
            AfterStart = x.Operation.PlannedStartDateTime ?? default,
            AfterCompletion = x.Operation.PlannedCompletionDateTime ?? default
        }).OrderBy(x => x.BeforeStart).ThenBy(x => x.OperationId).ToList();

        var targetPlacement = placements.SingleOrDefault(x => x.Operation.Uid == target.Operation.Uid);
        if (targetPlacement is null)
        {
            blockers.Add("The target operation could not be placed.");
            return ScheduleProposal.Blocked(EmptyPreview(order, request, blockers, warnings));
        }

        var token = ComputePreviewToken(order, target.Operation, target.Machine, request, changes,
            capacity.SourceStamps, placements);
        var preview = new MachineScheduleReschedulePreview
        {
            WorkOrderId = order.Uid,
            WorkOrderNo = order.WorkOrderNo,
            TargetOperationId = target.Operation.Uid,
            TargetMachineCode = target.Machine.MachineCode,
            CurrentStart = before[target.Operation.Uid].Start ?? default,
            CurrentCompletion = before[target.Operation.Uid].Completion ?? default,
            ProposedStart = targetPlacement.Placement.Start,
            ProposedCompletion = targetPlacement.Placement.Completion,
            WorkOrderStartBefore = workOrderStartBefore,
            WorkOrderCompletionBefore = workOrderCompletionBefore,
            WorkOrderStartAfter = order.PlannedStartDateTime,
            WorkOrderCompletionAfter = order.PlannedCompletionDateTime,
            Changes = changes,
            Warnings = warnings.Distinct(StringComparer.Ordinal).ToList(),
            Blockers = [],
            PreviewToken = token
        };
        return new ScheduleProposal(preview, placements, target.Operation, target.Machine);
    }

    private async Task<CapacityLoad> LoadExistingCapacityAsync(
        AppDbContext db,
        string companyCode,
        string branchCode,
        IReadOnlyCollection<string> machineCodes,
        IReadOnlySet<long> excludedMachineIds,
        CancellationToken cancellationToken)
    {
        // Allocation-authoritative occupancy (plan §14/§16): active jobs contribute exactly
        // their verified allocation fragments. Planner preview must never rebuild an active job
        // from the raw calendar — a deliberately rescheduled job would look like a conflict.
        var result = new CapacityLoad();
        var evidence = await _capacity.LoadAsync(
            db,
            companyCode,
            machineCodes,
            excludedWorkOrderMachineIds: excludedMachineIds,
            cancellationToken: cancellationToken);
        foreach (var pair in evidence.OccupiedByMachine)
        {
            result.OccupiedByMachine[pair.Key] = [.. pair.Value];
        }

        result.Blockers.AddRange(evidence.Blockers);
        result.SourceStamps.AddRange(evidence.SourceStamps);
        result.SourceStamps.Sort(StringComparer.Ordinal);
        return result;
    }

    private async Task<Placement> PlaceOperationAsync(
        ProductionWorkOrder order,
        ProductionWorkOrderOperation operation,
        DateTime anchor,
        Dictionary<string, List<TimeInterval>> occupiedByMachine,
        CancellationToken cancellationToken)
    {
        var machine = PrProcessTypes.SupportsMachine(operation.ProcessType)
            ? operation.Machines.SingleOrDefault(x => x.IsSelected)
            : null;
        if (PrProcessTypes.SupportsMachine(operation.ProcessType) && machine is null)
            return Placement.Failed($"Operation {operation.OperationCode} has no selected machine.");

        var duration = machine is null
            ? TimeSpan.FromMinutes((double)operation.StandardDurationMinutes)
            : TimeSpan.FromSeconds((double)(machine.SetupSeconds + machine.ConversionSeconds + machine.QueueSeconds))
                + TimeSpan.FromMinutes((double)machine.PlannedRunMinutes);
        if (duration <= TimeSpan.Zero)
            return Placement.Failed($"Operation {operation.OperationCode} has no positive schedule duration.");

        var span = WorkOrderSchedulingHorizon.InitialDays;
        while (true)
        {
            DateOnly horizonStart;
            DateOnly horizonEnd;
            try
            {
                var anchorDate = DateOnly.FromDateTime(anchor);
                horizonStart = anchorDate.AddDays(-WorkOrderSchedulingHorizon.OvernightBufferDays);
                horizonEnd = anchorDate.AddDays(span);
            }
            catch (ArgumentOutOfRangeException)
            {
                return Placement.Failed($"Operation {operation.OperationCode} is outside the supported scheduling horizon.");
            }

            try
            {
                ScheduleMachineData data;
                long? calendarSourceId;
                DateTime? lastModified;
                if (machine is not null)
                {
                    data = await _machineCalendars.LoadAsync(order.CompanyCode, machine.MachineCode,
                        horizonStart, horizonEnd, cancellationToken);
                    calendarSourceId = null;
                    lastModified = null;
                }
                else
                {
                    var slice = await _calendarProvider.LoadPlantAsync(order.CompanyCode, order.BranchCode,
                        horizonStart, horizonEnd, cancellationToken);
                    data = slice.Data;
                    calendarSourceId = slice.SourceId;
                    lastModified = slice.LastModified;
                }

                var sourceHash = WorkOrderScheduleSourceHasher.Compute(data, horizonStart, horizonEnd);
                var effective = data;
                if (machine is not null)
                {
                    var key = Normalize(machine.MachineCode);
                    if (!occupiedByMachine.TryGetValue(key, out var occupied))
                    {
                        occupied = [];
                        occupiedByMachine[key] = occupied;
                    }
                    effective = ProductionCalendarScheduler.ExcludeOccupiedIntervals(data, occupied);
                }

                var scheduled = ProductionCalendarScheduler.ScheduleMachine(effective, anchor, duration, ScheduleDirection.Forward);
                return new Placement
                {
                    Start = scheduled.ActualStart,
                    Completion = scheduled.ActualCompletion,
                    ConsumedIntervals = scheduled.ConsumedIntervals,
                    Machine = machine,
                    SourceHash = sourceHash,
                    HorizonStart = horizonStart,
                    HorizonEnd = horizonEnd,
                    CalendarSourceId = calendarSourceId,
                    CalendarSourceLastModified = lastModified
                };
            }
            catch (ScheduleFailureException) when (span < WorkOrderSchedulingHorizon.MaxDays)
            {
                span = Math.Min(span + WorkOrderSchedulingHorizon.ExtensionDays, WorkOrderSchedulingHorizon.MaxDays);
            }
            catch (ScheduleFailureException ex)
            {
                return Placement.Failed($"Operation {operation.OperationCode} has no usable calendar capacity within {WorkOrderSchedulingHorizon.MaxDays} days. {ex.Message}");
            }
        }
    }

    private static void ApplyMachineProvenance(
        ProductionWorkOrderOperation operation,
        ProductionWorkOrderMachine machine,
        Placement placement)
    {
        machine.PlannedStartDateTime = placement.Start;
        machine.PlannedCompletionDateTime = placement.Completion;
        machine.CalendarSourceId = placement.CalendarSourceId;
        machine.CalendarSourceLastModified = placement.CalendarSourceLastModified;
        machine.CalendarHorizonStart = placement.HorizonStart.ToDateTime(TimeOnly.MinValue);
        machine.CalendarHorizonEnd = placement.HorizonEnd.ToDateTime(TimeOnly.MinValue);
        machine.ScheduleSourceHash = placement.SourceHash;

        operation.CalendarSourceType = ProductionCalendarSourceTypes.Machine;
        operation.CalendarSourceId = placement.CalendarSourceId;
        operation.CalendarSourceLastModified = placement.CalendarSourceLastModified;
        operation.CalendarHorizonStart = machine.CalendarHorizonStart;
        operation.CalendarHorizonEnd = machine.CalendarHorizonEnd;
        operation.ScheduleSourceHash = placement.SourceHash;
    }

    private async Task<ProductionAuditEvent> ApplyProposalAsync(
        AppDbContext db,
        ProductionWorkOrder order,
        InventoryTenantScope scope,
        MachineScheduleRescheduleRequest request,
        ScheduleProposal proposal,
        CancellationToken cancellationToken)
    {
        var affectedMachineIds = proposal.Placements
            .Where(x => x.Placement.Machine is not null)
            .Select(x => x.Placement.Machine!.Uid)
            .Distinct().ToHashSet();
        var oldRevision = order.ScheduleRevision;
        var modifiedAt = DateTime.UtcNow;

        // Schedule-only changes intentionally freeze SnapshotRevision and SnapshotHash. The
        // snapshot hash includes planned dates; recomputing it here would turn a placement move
        // into a production-definition amendment and invalidate the released snapshot.
        order.ScheduleRevision++;
        order.ModifiedDate = modifiedAt;
        order.ModifiedBy = scope.UserId;

        foreach (var placement in proposal.Placements)
        {
            placement.Operation.ModifiedDate = modifiedAt;
            placement.Operation.ModifiedBy = scope.UserId;
            var machine = placement.Placement.Machine;
            if (machine is null)
                continue;
            machine.ScheduleRevision++;
            machine.ModifiedDate = modifiedAt;
            machine.ModifiedBy = scope.UserId;
        }

        var affectedStepIds = proposal.Placements.Select(x => x.Operation.RouteStepId)
            .Where(x => x.HasValue).Select(x => x!.Value).ToHashSet();
        foreach (var step in order.RouteSteps.Where(x => affectedStepIds.Contains(x.Uid)))
        {
            step.ModifiedDate = modifiedAt;
            step.ModifiedBy = scope.UserId;
        }

        // A simple placement is a new plan version. Preserve the previous segment/set as history.
        var segments = await db.ProductionMachineScheduleSegments
            .Where(x => affectedMachineIds.Contains(x.WorkOrderMachineId)
                && x.SegmentStatus != ProductionMachineScheduleSegmentStatuses.Superseded)
            .ToListAsync(cancellationToken);
        MachineScheduleSegmentPersistence.Supersede(
            segments, scope.UserId, modifiedAt, "Simple reschedule superseded the previous plan.");
        var oldSets = await db.ProductionMachineScheduleSegmentSets
            .Where(x => affectedMachineIds.Contains(x.WorkOrderMachineId) && x.IsCurrent)
            .ToListAsync(cancellationToken);
        MachineScheduleSegmentPersistence.SupersedeSets(oldSets, scope.UserId, modifiedAt);
        var existing = await db.ProductionMachineScheduleAllocations
            .Where(x => x.CompanyCode == scope.CompanyCode
                && x.WorkOrderId == order.Uid
                && affectedMachineIds.Contains(x.WorkOrderMachineId))
            .ToListAsync(cancellationToken);
        await MachineScheduleSegmentPersistence.RemoveAllocationLinksAsync(db, existing, cancellationToken);
        db.ProductionMachineScheduleAllocations.RemoveRange(existing);
        await db.SaveChangesAsync(cancellationToken);

        var setByMachine = new Dictionary<long, ProductionMachineScheduleSegmentSet>();
        foreach (var placement in proposal.Placements)
        {
            var machine = placement.Placement.Machine;
            if (machine is null || setByMachine.ContainsKey(machine.Uid))
                continue;
            var set = MachineScheduleSegmentPersistence.BuildCurrentSet(
                order, placement.Operation, machine,
                ProductionMachineScheduleSegmentSetModes.FullPlan,
                ProductionMachineSchedulePlanningStates.Scheduled,
                placement.Operation.PlannedOutputQty,
                request.Reason, scope.UserId, modifiedAt, db);
            set.ScheduleSourceHash = placement.Placement.SourceHash;
            db.ProductionMachineScheduleSegmentSets.Add(set);
            setByMachine[machine.Uid] = set;
        }
        if (setByMachine.Count > 0)
            await db.SaveChangesAsync(cancellationToken);

        var segmentByMachine = new Dictionary<long, ProductionMachineScheduleSegment>();
        foreach (var placement in proposal.Placements)
        {
            var machine = placement.Placement.Machine;
            if (machine is null)
                continue;

            if (!segmentByMachine.TryGetValue(machine.Uid, out var segment))
            {
                segment = MachineScheduleSegmentPersistence.BuildOriginalSegment(
                    order, placement.Operation, machine, scope.UserId, modifiedAt, db);
                segment.SegmentSetId = setByMachine[machine.Uid].Uid;
                db.ProductionMachineScheduleSegments.Add(segment);
                segmentByMachine[machine.Uid] = segment;
            }

            segment.WorkOrderOperationId = placement.Operation.Uid;
            segment.WorkOrderMachineId = machine.Uid;
            segment.MachineCode = machine.MachineCode;
            segment.SegmentKind = ProductionMachineScheduleSegmentKinds.Original;
            segment.SegmentStatus = ProductionMachineScheduleSegmentStatuses.Planned;
            segment.PlannedOutputQty = placement.Operation.PlannedOutputQty;
            segment.OutputUom = placement.Operation.PlannedOutputUom;
            segment.PlannedCycleCount = machine.PlannedCycleCount;
            segment.PlannedCycleSlots = machine.PlannedCycleSlots;
            segment.ScheduledRunMinutes = machine.PlannedRunMinutes;
            segment.ScheduledSetupSeconds = machine.SetupSeconds;
            segment.ScheduledConversionSeconds = machine.ConversionSeconds;
            segment.ScheduledQueueSeconds = machine.QueueSeconds;
            segment.PlannedStartDateTime = placement.Placement.Start;
            segment.PlannedCompletionDateTime = placement.Placement.Completion;
            segment.CalendarHorizonStart = machine.CalendarHorizonStart;
            segment.CalendarHorizonEnd = machine.CalendarHorizonEnd;
            segment.SegmentScheduleSourceHash = placement.Placement.SourceHash;
            segment.MachineScheduleRevision = machine.ScheduleRevision;
            segment.Reason = MachineScheduleSegmentPersistence.TrimReason(request.Reason);
            segment.ModifiedDate = modifiedAt;
            segment.ModifiedBy = scope.UserId;
        }

        if (segmentByMachine.Count > 0)
            await db.SaveChangesAsync(cancellationToken);

        var createdBy = scope.UserId.Length > 10 ? scope.UserId[..10] : scope.UserId;
        var allocationLinks = new List<(ProductionMachineScheduleAllocation Allocation,
            ProductionMachineScheduleSegment Segment)>();
        foreach (var placement in proposal.Placements)
        {
            var machine = placement.Placement.Machine;
            if (machine is null)
                continue;
            var segment = segmentByMachine[machine.Uid];
            var fragmentNo = 1;
            foreach (var interval in placement.Placement.ConsumedIntervals)
            {
                var allocation = new ProductionMachineScheduleAllocation
                {
                    CompanyCode = scope.CompanyCode,
                    BranchCode = order.BranchCode,
                    MachineCode = machine.MachineCode,
                    WorkOrderId = order.Uid,
                    WorkOrderOperationId = placement.Operation.Uid,
                    WorkOrderMachineId = machine.Uid,
                    MachineScheduleSegmentId = segment.Uid,
                    ScheduleRevision = machine.ScheduleRevision,
                    FragmentNo = fragmentNo++,
                    StartDateTime = interval.Start,
                    EndDateTime = interval.End,
                    ScheduleSourceHash = placement.Placement.SourceHash,
                    CreatedDate = DateTime.UtcNow,
                    CreatedBy = createdBy,
                    RowVersion = string.Equals(
                        db.Database.ProviderName,
                        "Microsoft.EntityFrameworkCore.Sqlite",
                        StringComparison.Ordinal)
                        ? Guid.NewGuid().ToByteArray()
                        : []
                };
                db.ProductionMachineScheduleAllocations.Add(allocation);
                allocationLinks.Add((allocation, segment));
            }
        }

        if (allocationLinks.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            foreach (var (allocation, segment) in allocationLinks)
                MachineScheduleSegmentPersistence.AddAllocationLink(
                    db, allocation, segment, scope.UserId, modifiedAt);
        }

        if (!db.Database.IsSqlServer())
        {
            var rowVersion = Guid.NewGuid().ToByteArray();
            order.RowVersion = rowVersion;
            foreach (var placement in proposal.Placements)
            {
                placement.Operation.RowVersion = Guid.NewGuid().ToByteArray();
                if (placement.Placement.Machine is not null)
                    placement.Placement.Machine.RowVersion = Guid.NewGuid().ToByteArray();
            }
            foreach (var step in order.RouteSteps.Where(x => proposal.Placements.Any(p => p.Operation.RouteStepId == x.Uid)))
                step.RowVersion = Guid.NewGuid().ToByteArray();
        }

        var audit = new ProductionAuditEvent
        {
            WorkOrderId = order.Uid,
            EventType = ProductionAuditEventTypes.ScheduleChanged,
            FromStatus = order.Status,
            ToStatus = order.Status,
            SnapshotRevision = order.SnapshotRevision,
            Reason = request.Reason.Trim(),
            DetailsJson = JsonSerializer.Serialize(new
            {
                OldScheduleRevision = oldRevision,
                NewScheduleRevision = order.ScheduleRevision,
                TargetOperationId = proposal.TargetOperation.Uid,
                RequestedStart = request.RequestedStart,
                PreviewToken = request.PreviewToken,
                AffectedOperationIds = proposal.Changes.Select(x => x.Operation.Uid).Distinct().Order().ToList(),
                Changes = proposal.Preview.Changes
            }),
            OccurredDate = modifiedAt,
            ActorUserId = scope.UserId
        };
        db.ProductionAuditEvents.Add(audit);
        return audit;
    }

    private static MachineScheduleReschedulePreview EmptyPreview(
        ProductionWorkOrder order,
        MachineScheduleRescheduleRequest request,
        IReadOnlyList<string> blockers,
        IReadOnlyList<string>? warnings = null)
    {
        var target = order.RouteSteps.SelectMany(x => x.Operations).FirstOrDefault(x => x.Uid == request.OperationId);
        var machine = target?.Machines.FirstOrDefault(x => x.Uid == request.WorkOrderMachineId);
        return new MachineScheduleReschedulePreview
        {
            WorkOrderId = order.Uid,
            WorkOrderNo = order.WorkOrderNo,
            TargetOperationId = request.OperationId,
            TargetMachineCode = machine?.MachineCode ?? Normalize(request.MachineCode),
            CurrentStart = target?.PlannedStartDateTime ?? default,
            CurrentCompletion = target?.PlannedCompletionDateTime ?? default,
            WorkOrderStartBefore = order.PlannedStartDateTime,
            WorkOrderCompletionBefore = order.PlannedCompletionDateTime,
            Blockers = blockers.Distinct(StringComparer.Ordinal).ToList(),
            Warnings = warnings?.Distinct(StringComparer.Ordinal).ToList() ?? []
        };
    }

    private static List<ProductionWorkOrderOperation> GetAffectedOperations(
        ProductionWorkOrder order,
        ProductionWorkOrderRouteStep targetStep,
        ProductionWorkOrderOperation targetOperation)
    {
        var stageByOperation = order.RouteSteps
            .SelectMany(step => step.Operations.Select(operation => (operation.Uid, step.StageSequence)))
            .ToDictionary(x => x.Uid, x => x.StageSequence);

        return order.RouteSteps
            .Where(step => step.StageSequence > targetStep.StageSequence || step.Uid == targetStep.Uid)
            .SelectMany(step => step.Operations.Where(operation =>
                step.StageSequence > targetStep.StageSequence
                || operation.Uid == targetOperation.Uid
                || (step.Uid == targetStep.Uid && operation.ProcessSequence > targetOperation.ProcessSequence)))
            .OrderBy(operation => stageByOperation.GetValueOrDefault(operation.Uid))
            .ThenBy(operation => operation.ProcessSequence)
            .ThenBy(operation => operation.Uid)
            .ToList();
    }

    private static DateTime? StepCompletion(ProductionWorkOrderRouteStep step) =>
        step.PlannedCompletionDateTime
        ?? step.Operations.Where(x => x.PlannedCompletionDateTime is not null)
            .Select(x => x.PlannedCompletionDateTime).Max();

    private static DateTime ResolveEarliest(
        ProductionWorkOrderOperation operation,
        DateTime cursor,
        IReadOnlyDictionary<long, DateTime> completionByStep)
    {
        var earliest = cursor;
        foreach (var producer in operation.Materials
                     .Where(x => string.Equals(x.SupplySource, PrMaterialSupplySources.InternalRouteWip, StringComparison.Ordinal))
                     .Select(x => x.ProducingRouteStep)
                     .Where(x => x is not null).Cast<ProductionWorkOrderRouteStep>().Distinct())
        {
            if (completionByStep.TryGetValue(producer.Uid, out var completion) && completion > earliest)
                earliest = completion;
        }
        return earliest;
    }

    private static bool HasExecutionQuantity(ProductionWorkOrderOperation operation) =>
        operation.ProcessedQty > 0m || operation.GoodQty > 0m || operation.ScrapQty > 0m
        || operation.RejectQty > 0m || operation.HoldQty > 0m || operation.ReworkQty > 0m
        || operation.TransferredQty > 0m;

    private static bool IntervalsEqual(IReadOnlyList<TimeInterval> left, IReadOnlyList<TimeInterval> right) =>
        left.Count == right.Count && left.Zip(right).All(x => x.First.Start == x.Second.Start && x.First.End == x.Second.End);

    // Retained for allocation-integrity diagnostics in tests and tooling.

    private static string ComputePreviewToken(
        ProductionWorkOrder order,
        ProductionWorkOrderOperation targetOperation,
        ProductionWorkOrderMachine targetMachine,
        MachineScheduleRescheduleRequest request,
        IReadOnlyList<MachineScheduleRescheduleChange> changes,
        IReadOnlyList<string> sourceStamps,
        IReadOnlyList<OperationPlacement> placements)
    {
        var payload = new
        {
            order.Uid,
            order.ScheduleRevision,
            WorkOrderRowVersion = Convert.ToBase64String(order.RowVersion),
            TargetOperationId = targetOperation.Uid,
            TargetMachineId = targetMachine.Uid,
            TargetMachineScheduleRevision = targetMachine.ScheduleRevision,
            MachineRowVersion = Convert.ToBase64String(targetMachine.RowVersion),
            RequestedStart = request.RequestedStart,
            MachineCode = Normalize(request.MachineCode),
            Reason = request.Reason.Trim(),
            Changes = changes.OrderBy(x => x.OperationId).ToList(),
            SourceStamps = sourceStamps.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            Proposed = placements.OrderBy(x => x.Operation.Uid).Select(x => new
            {
                x.Operation.Uid,
                x.Placement.SourceHash,
                x.Placement.Start,
                x.Placement.Completion,
                Fragments = x.Placement.ConsumedIntervals.OrderBy(i => i.Start).ThenBy(i => i.End).ToList()
            }).ToList()
        };
        var serialized = JsonSerializer.SerializeToUtf8Bytes(payload);
        return Convert.ToHexString(SHA256.HashData(serialized));
    }

    private static IQueryable<ProductionWorkOrder> OrderQuery(
        AppDbContext db,
        InventoryTenantScope scope,
        long workOrderId,
        bool tracking)
    {
        IQueryable<ProductionWorkOrder> query = db.ProductionWorkOrders
            .Include(x => x.RouteSteps).ThenInclude(x => x.Operations).ThenInclude(x => x.Machines)
            .Include(x => x.RouteSteps).ThenInclude(x => x.Operations).ThenInclude(x => x.Materials).ThenInclude(x => x.ProducingRouteStep)
            .AsSplitQuery()
            .Where(x => x.Uid == workOrderId
                && x.CompanyCode == scope.CompanyCode
                && x.BranchCode == scope.BranchCode);
        return tracking ? query : query.AsNoTracking();
    }

    private static Task<ProductionWorkOrder?> LoadOrderAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        long workOrderId,
        bool tracking,
        CancellationToken cancellationToken) =>
        OrderQuery(db, scope, workOrderId, tracking).SingleOrDefaultAsync(cancellationToken);

    private static string Normalize(string? value) => (value ?? string.Empty).Trim().ToUpperInvariant();

    private sealed class ScheduleProposal
    {
        public MachineScheduleReschedulePreview Preview { get; }
        public IReadOnlyList<OperationPlacement> Placements { get; }
        public ProductionWorkOrderOperation TargetOperation { get; }
        public ProductionWorkOrderMachine TargetMachine { get; }
        public IReadOnlyList<OperationPlacement> Changes => Placements;

        public ScheduleProposal(
            MachineScheduleReschedulePreview preview,
            IReadOnlyList<OperationPlacement> placements,
            ProductionWorkOrderOperation targetOperation,
            ProductionWorkOrderMachine targetMachine)
        {
            Preview = preview;
            Placements = placements;
            TargetOperation = targetOperation;
            TargetMachine = targetMachine;
        }

        private ScheduleProposal(MachineScheduleReschedulePreview preview)
        {
            Preview = preview;
            Placements = [];
            TargetOperation = new ProductionWorkOrderOperation();
            TargetMachine = new ProductionWorkOrderMachine();
        }

        public static ScheduleProposal Blocked(MachineScheduleReschedulePreview preview) => new(preview);
    }

    private sealed class CapacityLoad
    {
        public Dictionary<string, List<TimeInterval>> OccupiedByMachine { get; } = new(StringComparer.Ordinal);
        public List<string> SourceStamps { get; } = [];
        public List<string> Warnings { get; } = [];
        public List<string> Blockers { get; } = [];
    }

    private sealed class OperationPlacement
    {
        public ProductionWorkOrderOperation Operation { get; }
        public Placement Placement { get; }
        public OperationPlacement(ProductionWorkOrderOperation operation, Placement placement)
        {
            Operation = operation;
            Placement = placement;
        }
    }

    private sealed class Placement
    {
        public DateTime Start { get; init; }
        public DateTime Completion { get; init; }
        public IReadOnlyList<TimeInterval> ConsumedIntervals { get; init; } = [];
        public ProductionWorkOrderMachine? Machine { get; init; }
        public string SourceHash { get; init; } = string.Empty;
        public DateOnly HorizonStart { get; init; }
        public DateOnly HorizonEnd { get; init; }
        public long? CalendarSourceId { get; init; }
        public DateTime? CalendarSourceLastModified { get; init; }
        public string? Error { get; init; }

        public static Placement Failed(string message) => new() { Error = message };
    }
}
