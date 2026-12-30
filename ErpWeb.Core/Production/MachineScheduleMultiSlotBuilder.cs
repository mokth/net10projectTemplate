using ErpWeb.Core.Inventory;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

internal sealed class MachineScheduleMultiSlotBuildResult
{
    public MachineScheduleAdvancedPlan Plan { get; init; } = new();
    public MachineScheduleMultiSlotPreview Preview { get; init; } = new();
    public IReadOnlyList<string> CapacitySourceStamps { get; init; } = [];
    public IReadOnlyList<Guid> EffectivePinnedKeys { get; init; } = [];
    public bool CanCommit => Plan.Blockers.Count == 0;
}

/// <summary>
/// Read-only set-level solver for durable pinned multi-slot machine planning (Phase 1B).
/// <para>
/// Scope: eligible, unexecuted, forward-scheduled, current-snapshot operations on one selected
/// physical machine. Preserves all unaddressed <c>USER_WINDOW</c> pins byte-for-byte, fails closed
/// on capacity evidence blockers and fixed downstream route violations, and performs minimal
/// blast-radius deterministic elastic reflow on the same machine. Never mutates stock, WIP,
/// posting, or costing state.
/// </para>
/// </summary>
internal sealed class MachineScheduleMultiSlotBuilder
{
    private const int MaxElasticSegmentsPerMachine = 25;

    private readonly AppDbContext _db;
    private readonly InventoryTenantScope _scope;
    private readonly IProductionMachineCapacityService _capacity;
    private readonly IUomConversionService _uom;
    private readonly MachineScheduleAdvancedPlacementEngine _engine;
    private readonly bool _tracking;

    public MachineScheduleMultiSlotBuilder(
        AppDbContext db,
        InventoryTenantScope scope,
        IProductionMachineCapacityService capacity,
        IUomConversionService uom,
        MachineScheduleAdvancedPlacementEngine engine,
        bool tracking)
    {
        _db = db;
        _scope = scope;
        _capacity = capacity;
        _uom = uom;
        _engine = engine;
        _tracking = tracking;
    }

    public async Task<MachineScheduleMultiSlotBuildResult> BuildAsync(
        MachineScheduleMultiSlotRequest request,
        CancellationToken cancellationToken)
    {
        var plan = new MachineScheduleAdvancedPlan
        {
            Action = MachineScheduleAdvancedAction.InsertSplit,
            Request = new MachineScheduleAdvancedRequest
            {
                Action = MachineScheduleAdvancedAction.InsertSplit,
                WorkOrderId = request.WorkOrderId,
                OperationId = request.OperationId,
                WorkOrderMachineId = request.WorkOrderMachineId,
                MachineCode = request.MachineCode,
                ExpectedWorkOrderScheduleRevision = request.ExpectedWorkOrderScheduleRevision,
                ExpectedWorkOrderRowVersion = request.ExpectedWorkOrderRowVersion,
                ExpectedMachineScheduleRevision = request.ExpectedMachineScheduleRevision,
                ExpectedMachineRowVersion = request.ExpectedMachineRowVersion,
                IncludeRestartSetup = request.IncludeRestartSetup,
                Reason = request.Reason,
                PreviewToken = request.PreviewToken
            },
            Scope = _scope,
            Db = _db,
            EventType = ProductionAuditEventTypes.ScheduleMultiSlotPlanned
        };

        var slotPreviews = new List<MachineScheduleMultiSlotSlotPreview>();
        var capacitySourceStamps = new List<string>();
        var effectivePinnedKeys = new List<Guid>();

        var orders = await LoadOrdersAsync([request.WorkOrderId], cancellationToken);
        var targetOrder = orders.SingleOrDefault();
        if (targetOrder is null)
        {
            plan.Blockers.Add("Work Order was not found in the current company and branch.");
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, 0m);
        }

        plan.TargetOrder = targetOrder;
        var target = ResolveTarget(targetOrder, request);
        if (target.Operation is null || target.Machine is null || target.Step is null)
        {
            plan.Blockers.Add(target.Error ?? "The selected machine operation is unavailable.");
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, 0m);
        }

        plan.TargetOperation = target.Operation;
        plan.TargetMachine = target.Machine;
        plan.TargetStep = target.Step;
        var targetRequiredQty = target.Operation.PlannedOutputQty;

        ValidateTargetPreconditions(plan, request);

        var currentTargetSet = await _db.ProductionMachineScheduleSegmentSets.AsNoTracking()
            .SingleOrDefaultAsync(x => x.WorkOrderMachineId == plan.TargetMachine.Uid && x.IsCurrent, cancellationToken);
        var branchSegments = await LoadCurrentBranchSegmentsAsync(cancellationToken);
        var targetSegments = branchSegments
            .Where(x => x.WorkOrderMachineId == plan.TargetMachine.Uid)
            .OrderBy(x => x.SegmentSequence)
            .ToList();

        if (targetSegments.Count == 0)
        {
            plan.Blockers.Add(
                "The active machine schedule has no current business segment. Run segment backfill "
                + "before using Multi-Slot Planning.");
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
        }

        if (currentTargetSet is not null
            && (!string.Equals(currentTargetSet.Mode, ProductionMachineScheduleSegmentSetModes.FullPlan, StringComparison.Ordinal)
                || !string.Equals(currentTargetSet.PlanningState, ProductionMachineSchedulePlanningStates.Scheduled, StringComparison.Ordinal)))
        {
            plan.Blockers.Add(
                "Multi-Slot Planning requires a scheduled FULL_PLAN segment set. Resolve holds, maintenance, "
                + "or Replan Remaining first.");
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
        }

        var hasActiveTargetHold = await _db.ProductionWorkOrderScheduleHolds.AsNoTracking()
            .AnyAsync(x => x.CompanyCode == _scope.CompanyCode
                && x.BranchCode == _scope.BranchCode
                && x.WorkOrderMachineId == plan.TargetMachine.Uid
                && x.Status == ProductionScheduleHoldStatuses.Active, cancellationToken);
        if (hasActiveTargetHold)
        {
            plan.Blockers.Add("This operation has an active schedule hold. Release the hold before planning pinned slots.");
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
        }

        if (MachineScheduleSegmentPersistence.HasExecution(plan.TargetOperation))
        {
            plan.Blockers.Add(
                $"Operation {plan.TargetOperation.OperationCode} on Work Order {plan.TargetOrder.WorkOrderNo} "
                + "already has production execution. Phase 1 Multi-Slot Planning supports unexecuted operations only; "
                + "use Replan Remaining for partially executed work.");
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
        }

        var targetOutputs = await _db.ProductionOutputs.AsNoTracking()
            .Where(x => x.WorkOrderOperationId == plan.TargetOperation.Uid
                && x.DeletedAtUtc == null
                && (x.Status == ProductionOutputStatuses.New
                    || x.Status == ProductionOutputStatuses.Posted
                    || x.PostingId != null))
            .Select(x => new { x.Status, x.PostingId })
            .ToListAsync(cancellationToken);
        if (targetOutputs.Any(x => string.Equals(x.Status, ProductionOutputStatuses.New, StringComparison.OrdinalIgnoreCase)))
        {
            plan.Blockers.Add(
                $"Operation {plan.TargetOperation.OperationCode} on Work Order {plan.TargetOrder.WorkOrderNo} "
                + "has unposted NEW Daily Production draft(s). Post or delete them before planning pinned slots.");
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
        }
        if (targetOutputs.Count > 0)
        {
            plan.Blockers.Add(
                $"Operation {plan.TargetOperation.OperationCode} on Work Order {plan.TargetOrder.WorkOrderNo} "
                + "already has posted Daily Production history. Phase 1 Multi-Slot Planning supports unexecuted operations only.");
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
        }

        // Unexecuted Released Work Orders in ERPWeb leave Operation.RemainingQty = 0 until first
        // Daily Production posting updates it, while Operation.PlannedOutputQty holds the planned
        // eligible output quantity. Execution has already been verified absent above.
        if (targetRequiredQty <= 0m)
        {
            plan.Blockers.Add("The target operation has no positive planned output quantity to plan.");
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
        }

        if (plan.Blockers.Count > 0)
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);

        var normalizedMachineCode = MachineScheduleAdvancedPlacementEngine.Normalize(plan.TargetMachine.MachineCode);
        var sameMachineSegments = branchSegments
            .Where(x => string.Equals(
                MachineScheduleAdvancedPlacementEngine.Normalize(x.MachineCode),
                normalizedMachineCode,
                StringComparison.Ordinal))
            .ToList();

        // Validate PinSlotKey ownership across the company/branch and current set.
        var existingTargetPins = targetSegments
            .Where(MachineSchedulePinGuard.IsPinned)
            .OrderBy(x => x.RequestedWindowStartDateTime ?? x.PlannedStartDateTime)
            .ThenBy(x => x.SegmentSequence)
            .ToList();
        var existingTargetPinByKey = existingTargetPins
            .Where(x => x.PinSlotKey.HasValue)
            .ToDictionary(x => x.PinSlotKey!.Value);

        var requestedKeys = request.Slots.Select(x => x.PinSlotKey).Concat(request.RemovePinKeys).Distinct().ToList();
        if (requestedKeys.Count > 0)
        {
            var foreignOwner = await _db.ProductionMachineScheduleSegments.AsNoTracking()
                .Where(x => x.CompanyCode == _scope.CompanyCode
                    && x.PinSlotKey != null
                    && requestedKeys.Contains(x.PinSlotKey.Value)
                    && x.WorkOrderMachineId != plan.TargetMachine.Uid)
                .Select(x => new { x.PinSlotKey, x.WorkOrderId, x.MachineCode })
                .FirstOrDefaultAsync(cancellationToken);
            if (foreignOwner is not null)
            {
                plan.Blockers.Add(
                    $"PinSlotKey {foreignOwner.PinSlotKey} already belongs to another Work Order machine "
                    + $"({foreignOwner.MachineCode}). Generate a fresh slot key.");
                return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
            }
        }

        var removeKeySet = request.RemovePinKeys.ToHashSet();
        foreach (var removeKey in removeKeySet)
        {
            if (!existingTargetPinByKey.ContainsKey(removeKey))
            {
                plan.Blockers.Add(
                    $"Pinned slot {removeKey} does not exist in the current schedule for {plan.TargetOrder.WorkOrderNo}. Refresh and try again.");
                return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
            }
        }

        var updatedOrNewKeySet = request.Slots.Select(x => x.PinSlotKey).ToHashSet();
        var preservedTargetPins = existingTargetPins
            .Where(x => x.PinSlotKey.HasValue
                && !removeKeySet.Contains(x.PinSlotKey.Value)
                && !updatedOrNewKeySet.Contains(x.PinSlotKey.Value))
            .ToList();

        var totalResultingPins = preservedTargetPins.Count + request.Slots.Count;
        if (totalResultingPins > MachineScheduleMultiSlotRequest.MaxPinnedSlotsPerMachine)
        {
            plan.Blockers.Add(
                $"This operation would have {totalResultingPins} pinned slots, exceeding the limit of "
                + $"{MachineScheduleMultiSlotRequest.MaxPinnedSlotsPerMachine} pinned slots per machine operation.");
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
        }

        // Verify no overlapping requested windows among all resulting target pins.
        var allDesiredWindows = preservedTargetPins
            .Select(x => (Key: x.PinSlotKey!.Value, Start: x.RequestedWindowStartDateTime!.Value, End: x.RequestedWindowEndDateTime!.Value))
            .Concat(request.Slots.Select(x => (
                Key: x.PinSlotKey,
                Start: DateTime.SpecifyKind(x.RequestedStart, DateTimeKind.Unspecified),
                End: DateTime.SpecifyKind(x.RequestedEnd, DateTimeKind.Unspecified))))
            .OrderBy(x => x.Start)
            .ThenBy(x => x.End)
            .ToList();

        for (var i = 1; i < allDesiredWindows.Count; i++)
        {
            if (allDesiredWindows[i].Start < allDesiredWindows[i - 1].End)
            {
                plan.Blockers.Add(
                    $"Requested pinned windows overlap: {allDesiredWindows[i - 1].Start:dd MMM HH:mm}–{allDesiredWindows[i - 1].End:dd MMM HH:mm} "
                    + $"and {allDesiredWindows[i].Start:dd MMM HH:mm}–{allDesiredWindows[i].End:dd MMM HH:mm}.");
                return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
            }
        }

        // Load company-wide authoritative capacity evidence (including other branches and off-filter loads).
        // Fail closed on any evidence blocker (H9).
        var fullCapacityEvidence = await _capacity.LoadAsync(
            _db, _scope.CompanyCode, [plan.TargetMachine.MachineCode],
            excludedWorkOrderMachineIds: new HashSet<long> { plan.TargetMachine.Uid },
            cancellationToken: cancellationToken);
        capacitySourceStamps.AddRange(fullCapacityEvidence.SourceStamps);
        if (fullCapacityEvidence.HasBlockers)
        {
            plan.Blockers.AddRange(fullCapacityEvidence.Blockers);
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
        }

        // Load current allocations & segment links for all active same-branch machines on Machine A.
        var sameBranchMachineIds = sameMachineSegments.Select(x => x.WorkOrderMachineId).Distinct().ToHashSet();
        sameBranchMachineIds.Add(plan.TargetMachine.Uid);
        var (allocationsByMachine, fragmentsBySegmentId) = await LoadMachineAllocationsAsync(
            sameBranchMachineIds, sameMachineSegments, cancellationToken);

        // External-branch occupancy (immutable hard capacity, read-only).
        var externalCapacityEvidence = await _capacity.LoadAsync(
            _db, _scope.CompanyCode, [plan.TargetMachine.MachineCode],
            excludedWorkOrderMachineIds: sameBranchMachineIds,
            cancellationToken: cancellationToken);
        if (externalCapacityEvidence.HasBlockers)
        {
            plan.Blockers.AddRange(externalCapacityEvidence.Blockers);
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
        }
        var externalOccupied = externalCapacityEvidence.GetOccupied(plan.TargetMachine.MachineCode).ToList();

        // Load all other same-branch Work Orders currently on Machine A so we have authoritative WO numbers & metadata.
        var otherSameBranchOrderIds = sameMachineSegments
            .Where(x => x.WorkOrderMachineId != plan.TargetMachine.Uid)
            .Select(x => x.WorkOrderId)
            .Distinct()
            .ToList();
        var otherOrders = await LoadOrdersAsync(otherSameBranchOrderIds, cancellationToken);
        var otherOrderById = otherOrders.ToDictionary(x => x.Uid);

        // Other WOs' USER_WINDOW pinned fragments are immutable hard occupancy.
        var otherPinnedSegments = sameMachineSegments
            .Where(x => x.WorkOrderMachineId != plan.TargetMachine.Uid && MachineSchedulePinGuard.IsPinned(x))
            .ToList();
        var otherPinnedEntries = new List<(string WorkOrderNo, TimeInterval Interval)>();
        foreach (var otherPin in otherPinnedSegments)
        {
            var woNo = otherOrderById.TryGetValue(otherPin.WorkOrderId, out var o) ? o.WorkOrderNo : $"WO-{otherPin.WorkOrderId}";
            var frags = fragmentsBySegmentId.TryGetValue(otherPin.Uid, out var list) && list.Count > 0
                ? list
                : [new TimeInterval(otherPin.PlannedStartDateTime, otherPin.PlannedCompletionDateTime)];
            foreach (var f in frags)
                otherPinnedEntries.Add((woNo, f));
        }

        // Check upstream prerequisite lower bound for TargetOperation from unchanged upstream steps.
        var targetUpstreamEarliest = ComputeUpstreamEarliestFromSavedDates(targetOrder, target.Step, target.Operation);

        // Preserve unaddressed existing pins byte-for-byte first.
        var targetPlannedSegments = new List<PlannedSegment>();
        var preservedOccupied = new List<TimeInterval>();
        var totalPinnedQty = 0m;

        foreach (var preserved in preservedTargetPins)
        {
            var frags = fragmentsBySegmentId.TryGetValue(preserved.Uid, out var list) && list.Count > 0
                ? list.OrderBy(x => x.Start).ThenBy(x => x.End).ToList()
                : [new TimeInterval(preserved.PlannedStartDateTime, preserved.PlannedCompletionDateTime)];
            var occupiedMinutes = (decimal)frags.Sum(f => f.Duration.TotalMinutes);
            var preservedSegment = new PlannedSegment
            {
                Existing = preserved,
                WorkOrderId = targetOrder.Uid,
                WorkOrderNo = targetOrder.WorkOrderNo,
                OperationId = target.Operation.Uid,
                OperationCode = target.Operation.OperationCode,
                WorkOrderMachineId = target.Machine.Uid,
                MachineCode = target.Machine.MachineCode,
                Kind = preserved.SegmentKind,
                Status = ProductionMachineScheduleSegmentStatuses.Planned,
                PinPolicy = ProductionMachineSchedulePinPolicies.UserWindow,
                PinSlotKey = preserved.PinSlotKey,
                RequestedWindowStart = preserved.RequestedWindowStartDateTime,
                RequestedWindowEnd = preserved.RequestedWindowEndDateTime,
                SourceSegmentId = preserved.Uid,
                Qty = preserved.PlannedOutputQty,
                Uom = preserved.OutputUom,
                CycleCount = preserved.PlannedCycleCount,
                CycleSlots = preserved.PlannedCycleSlots,
                RunMinutes = preserved.ScheduledRunMinutes,
                SetupSeconds = preserved.ScheduledSetupSeconds,
                ConversionSeconds = preserved.ScheduledConversionSeconds,
                QueueSeconds = preserved.ScheduledQueueSeconds,
                Start = preserved.PlannedStartDateTime,
                Completion = preserved.PlannedCompletionDateTime,
                SourceHash = preserved.SegmentScheduleSourceHash ?? string.Empty,
                HorizonStart = preserved.CalendarHorizonStart,
                HorizonEnd = preserved.CalendarHorizonEnd,
                Fragments = frags,
                Reason = preserved.Reason ?? "Preserved existing pinned slot."
            };
            targetPlannedSegments.Add(preservedSegment);
            preservedOccupied.AddRange(frags);
            totalPinnedQty += preserved.PlannedOutputQty;
            effectivePinnedKeys.Add(preserved.PinSlotKey!.Value);

            slotPreviews.Add(new MachineScheduleMultiSlotSlotPreview
            {
                PinSlotKey = preserved.PinSlotKey!.Value,
                Mode = MachineScheduleMultiSlotMode.FillWindow,
                RequestedStart = preserved.RequestedWindowStartDateTime!.Value,
                RequestedEnd = preserved.RequestedWindowEndDateTime!.Value,
                EffectiveStart = preserved.PlannedStartDateTime,
                EffectiveEnd = preserved.PlannedCompletionDateTime,
                StartWasAdjusted = preserved.PlannedStartDateTime > preserved.RequestedWindowStartDateTime!.Value,
                AvailableProductiveMinutes = decimal.Round(occupiedMinutes, 2, MidpointRounding.AwayFromZero),
                OccupiedProductiveMinutes = decimal.Round(occupiedMinutes, 2, MidpointRounding.AwayFromZero),
                IdleTailMinutes = 0m,
                OverheadSeconds = preserved.ScheduledSetupSeconds + preserved.ScheduledConversionSeconds + preserved.ScheduledQueueSeconds,
                PlannedOutputQty = preserved.PlannedOutputQty,
                OutputUom = preserved.OutputUom,
                CycleCount = preserved.PlannedCycleCount,
                CycleSlots = preserved.PlannedCycleSlots,
                RunMinutes = preserved.ScheduledRunMinutes,
                IsExistingPreserved = true,
                IsRemoved = false,
                Explanation = "Existing pinned slot preserved unchanged.",
                ProductiveIntervals = frags.Select(f => new MachineScheduleAdvancedInterval { Start = f.Start, End = f.End }).ToList()
            });
        }

        // Record removed pins in slot preview for clear before/after visibility.
        var removedWindows = new List<TimeInterval>();
        foreach (var removeKey in removeKeySet)
        {
            var removed = existingTargetPinByKey[removeKey];
            removedWindows.Add(new TimeInterval(
                removed.RequestedWindowStartDateTime ?? removed.PlannedStartDateTime,
                removed.RequestedWindowEndDateTime ?? removed.PlannedCompletionDateTime));
            slotPreviews.Add(new MachineScheduleMultiSlotSlotPreview
            {
                PinSlotKey = removeKey,
                Mode = MachineScheduleMultiSlotMode.FillWindow,
                RequestedStart = removed.RequestedWindowStartDateTime ?? removed.PlannedStartDateTime,
                RequestedEnd = removed.RequestedWindowEndDateTime ?? removed.PlannedCompletionDateTime,
                EffectiveStart = removed.PlannedStartDateTime,
                EffectiveEnd = removed.PlannedCompletionDateTime,
                PlannedOutputQty = removed.PlannedOutputQty,
                OutputUom = removed.OutputUom,
                CycleCount = removed.PlannedCycleCount,
                CycleSlots = removed.PlannedCycleSlots,
                RunMinutes = removed.ScheduledRunMinutes,
                IsExistingPreserved = false,
                IsRemoved = true,
                Explanation = "Pin removed; quantity returned to elastic schedule."
            });
        }

        // Place new / edited target pinned slots in chronological order inside their hard windows.
        var immutableForNewPins = new List<TimeInterval>();
        immutableForNewPins.AddRange(externalOccupied);
        immutableForNewPins.AddRange(otherPinnedEntries.Select(x => x.Interval));
        immutableForNewPins.AddRange(preservedOccupied);

        var remainingUnassignedQty = targetRequiredQty - totalPinnedQty;
        if (remainingUnassignedQty < 0m)
        {
            plan.Blockers.Add(
                $"Existing preserved pinned slots ({totalPinnedQty:n4} {target.Operation.PlannedOutputUom}) "
                + $"exceed the operation planned quantity ({targetRequiredQty:n4} {target.Operation.PlannedOutputUom}).");
            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
        }

        var orderedInputs = request.Slots
            .OrderBy(x => x.RequestedStart)
            .ThenBy(x => x.RequestedEnd)
            .ThenBy(x => x.PinSlotKey)
            .ToList();
        var earliestPreservedStart = preservedTargetPins.Count > 0
            ? preservedTargetPins.Min(x => x.PlannedStartDateTime)
            : (DateTime?)null;

        var newlyPlacedPinFragments = new List<TimeInterval>();

        try
        {
            for (var i = 0; i < orderedInputs.Count; i++)
            {
                var input = orderedInputs[i];
                var winStart = DateTime.SpecifyKind(input.RequestedStart, DateTimeKind.Unspecified);
                var winEnd = DateTime.SpecifyKind(input.RequestedEnd, DateTimeKind.Unspecified);

                if (targetUpstreamEarliest is DateTime upstreamBound && winStart < upstreamBound)
                {
                    plan.Blockers.Add(
                        $"Requested slot {winStart:dd MMM yyyy HH:mm}–{winEnd:dd MMM yyyy HH:mm} starts before "
                        + $"upstream prerequisite completion ({upstreamBound:dd MMM yyyy HH:mm}) on Work Order {targetOrder.WorkOrderNo}.");
                    return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                }

                // Provide clear, specific messages if the requested start/window collides with immutable occupancy.
                var conflictingExternal = externalOccupied
                    .FirstOrDefault(x => x.Start < winEnd && x.End > winStart && (!input.AllowAdjustedStart ? x.Start <= winStart && x.End > winStart : false));
                if (!conflictingExternal.IsEmpty)
                {
                    plan.Blockers.Add(
                        $"Machine {target.Machine.MachineCode} is already reserved by another branch from "
                        + $"{conflictingExternal.Start:dd MMM HH:mm} to {conflictingExternal.End:dd MMM HH:mm}.");
                    return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                }

                var conflictingPin = otherPinnedEntries
                    .FirstOrDefault(x => x.Interval.Start < winEnd && x.Interval.End > winStart
                        && (!input.AllowAdjustedStart && x.Interval.Start <= winStart && x.Interval.End > winStart));
                if (!conflictingPin.Interval.IsEmpty)
                {
                    plan.Blockers.Add(
                        $"Machine {target.Machine.MachineCode} is already pinned by {conflictingPin.WorkOrderNo} from "
                        + $"{conflictingPin.Interval.Start:dd MMM HH:mm} to {conflictingPin.Interval.End:dd MMM HH:mm}.");
                    return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                }

                if (remainingUnassignedQty <= 0m)
                {
                    plan.Blockers.Add(
                        $"Pinned slot {winStart:dd MMM HH:mm}–{winEnd:dd MMM HH:mm} has no remaining quantity to allocate "
                        + $"(operation requirement {targetRequiredQty:n4} {target.Operation.PlannedOutputUom} is already fully assigned).");
                    return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                }

                var isFirstSegment = i == 0 && (earliestPreservedStart is null || winStart < earliestPreservedStart.Value);
                var (setupSec, convSec, queueSec) = ResolveOverhead(target.Machine, isFirstSegment, request.IncludeRestartSetup);
                var overheadSeconds = setupSec + convSec + queueSec;

                var windowCap = await _engine.InspectBoundedWindowAsync(
                    _scope.CompanyCode, target.Machine.MachineCode, winStart, winEnd,
                    immutableForNewPins, cancellationToken);
                if (!windowCap.Succeeded)
                {
                    plan.Blockers.Add(windowCap.Error!);
                    return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                }

                if (windowCap.UsableIntervals.Count == 0 || windowCap.AvailableDuration <= TimeSpan.Zero)
                {
                    var otherPinHit = otherPinnedEntries.FirstOrDefault(x => x.Interval.Start < winEnd && x.Interval.End > winStart);
                    if (!otherPinHit.Interval.IsEmpty)
                    {
                        plan.Blockers.Add(
                            $"Machine {target.Machine.MachineCode} is already pinned by {otherPinHit.WorkOrderNo} from "
                            + $"{otherPinHit.Interval.Start:dd MMM HH:mm} to {otherPinHit.Interval.End:dd MMM HH:mm}.");
                    }
                    else
                    {
                        var extHit = externalOccupied.FirstOrDefault(x => x.Start < winEnd && x.End > winStart);
                        plan.Blockers.Add(!extHit.IsEmpty
                            ? $"Machine {target.Machine.MachineCode} is already reserved by another branch from {extHit.Start:dd MMM HH:mm} to {extHit.End:dd MMM HH:mm}."
                            : $"Machine {target.Machine.MachineCode} has no productive capacity inside {winStart:dd MMM yyyy HH:mm}–{winEnd:dd MMM yyyy HH:mm} (check shifts, breaks, holidays, or maintenance).");
                    }
                    return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                }

                var availableSeconds = (decimal)windowCap.AvailableDuration.TotalSeconds;
                decimal slotOutputQty;
                MachineScheduleQuantityPlan qtyPlan;

                switch (input.Mode)
                {
                    case MachineScheduleMultiSlotMode.FillWindow:
                    {
                        (slotOutputQty, qtyPlan) = await ComputeMaxFitOutputAsync(
                            target.Operation, target.Machine, availableSeconds, overheadSeconds,
                            remainingUnassignedQty, cancellationToken);
                        if (slotOutputQty <= 0m || qtyPlan.IsEmpty)
                        {
                            plan.Blockers.Add(
                                $"Window {winStart:dd MMM HH:mm}–{winEnd:dd MMM HH:mm} has only "
                                + $"{windowCap.AvailableDuration.TotalMinutes:0.##} productive minute(s); after "
                                + $"{overheadSeconds / 60m:0.##} min overhead, zero complete cycles fit.");
                            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                        }
                        break;
                    }
                    case MachineScheduleMultiSlotMode.TargetQty:
                    {
                        var requestedQty = IvQty.Round(input.TargetQty ?? 0m);
                        if (requestedQty <= 0m)
                        {
                            plan.Blockers.Add($"Target quantity for slot {winStart:dd MMM HH:mm}–{winEnd:dd MMM HH:mm} must be greater than zero.");
                            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                        }
                        if (requestedQty > remainingUnassignedQty)
                        {
                            plan.Blockers.Add(
                                $"Target quantity {requestedQty:n4} {target.Operation.PlannedOutputUom} for slot "
                                + $"{winStart:dd MMM HH:mm}–{winEnd:dd MMM HH:mm} exceeds remaining unassigned quantity "
                                + $"({remainingUnassignedQty:n4} {target.Operation.PlannedOutputUom}).");
                            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                        }
                        qtyPlan = await MachineScheduleSegmentCalculator.ComputeQuantityAsync(
                            _scope.CompanyCode, target.Operation, target.Machine, requestedQty, _uom, cancellationToken);
                        var requiredSeconds = overheadSeconds + qtyPlan.RunMinutes * 60m;
                        if (requiredSeconds > availableSeconds)
                        {
                            var (maxFitQty, _) = await ComputeMaxFitOutputAsync(
                                target.Operation, target.Machine, availableSeconds, overheadSeconds,
                                remainingUnassignedQty, cancellationToken);
                            plan.Blockers.Add(
                                $"Only {maxFitQty:n4} {target.Operation.PlannedOutputUom} fits before {winEnd:HH:mm} on "
                                + $"{winStart:dd MMM yyyy} (requested {requestedQty:n4} {target.Operation.PlannedOutputUom}). "
                                + "Revise the quantity or end time.");
                            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                        }
                        slotOutputQty = requestedQty;
                        break;
                    }
                    case MachineScheduleMultiSlotMode.TargetProductiveMinutes:
                    {
                        var requestedMinutes = input.TargetProductiveMinutes ?? 0m;
                        if (requestedMinutes <= 0m)
                        {
                            plan.Blockers.Add($"Target productive minutes for slot {winStart:dd MMM HH:mm}–{winEnd:dd MMM HH:mm} must be positive.");
                            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                        }
                        var requestedSeconds = requestedMinutes * 60m;
                        if (requestedSeconds > availableSeconds)
                        {
                            plan.Blockers.Add(
                                $"Requested {requestedMinutes:0.##} productive minute(s) exceeds available capacity "
                                + $"({windowCap.AvailableDuration.TotalMinutes:0.##} min) inside {winStart:dd MMM HH:mm}–{winEnd:dd MMM HH:mm}.");
                            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                        }
                        (slotOutputQty, qtyPlan) = await ComputeMaxFitOutputAsync(
                            target.Operation, target.Machine, requestedSeconds, overheadSeconds,
                            remainingUnassignedQty, cancellationToken);
                        if (slotOutputQty <= 0m || qtyPlan.IsEmpty)
                        {
                            plan.Blockers.Add(
                                $"Requested {requestedMinutes:0.##} productive minute(s) cannot fit even 1 complete cycle "
                                + $"after {overheadSeconds / 60m:0.##} min overhead.");
                            return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                        }
                        break;
                    }
                    default:
                        plan.Blockers.Add("Unsupported multi-slot sizing mode.");
                        return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                }

                var requiredDuration = TimeSpan.FromSeconds((double)overheadSeconds)
                    + TimeSpan.FromMinutes((double)qtyPlan.RunMinutes);
                var boundedPlacement = MachineScheduleAdvancedPlacementEngine.PlaceMachineBounded(
                    windowCap, requiredDuration, input.AllowAdjustedStart);
                if (!boundedPlacement.Succeeded)
                {
                    plan.Blockers.Add(boundedPlacement.Error!);
                    return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                }

                var existingSourceId = existingTargetPinByKey.TryGetValue(input.PinSlotKey, out var oldPin)
                    ? oldPin.Uid
                    : targetSegments.FirstOrDefault()?.Uid;
                var slotReason = string.IsNullOrWhiteSpace(input.Note)
                    ? (string.IsNullOrWhiteSpace(request.Reason) ? "Pinned multi-slot window." : request.Reason.Trim())
                    : input.Note.Trim();

                var plannedSegment = new PlannedSegment
                {
                    WorkOrderId = targetOrder.Uid,
                    WorkOrderNo = targetOrder.WorkOrderNo,
                    OperationId = target.Operation.Uid,
                    OperationCode = target.Operation.OperationCode,
                    WorkOrderMachineId = target.Machine.Uid,
                    MachineCode = target.Machine.MachineCode,
                    Kind = ProductionMachineScheduleSegmentKinds.ManualSplit,
                    Status = ProductionMachineScheduleSegmentStatuses.Planned,
                    PinPolicy = ProductionMachineSchedulePinPolicies.UserWindow,
                    PinSlotKey = input.PinSlotKey,
                    RequestedWindowStart = winStart,
                    RequestedWindowEnd = winEnd,
                    SourceSegmentId = existingSourceId,
                    Qty = slotOutputQty,
                    Uom = target.Operation.PlannedOutputUom,
                    CycleCount = qtyPlan.CycleCount,
                    CycleSlots = qtyPlan.CycleSlots,
                    RunMinutes = qtyPlan.RunMinutes,
                    SetupSeconds = setupSec,
                    ConversionSeconds = convSec,
                    QueueSeconds = queueSec,
                    Start = boundedPlacement.Start,
                    Completion = boundedPlacement.Completion,
                    SourceHash = boundedPlacement.SourceHash,
                    HorizonStart = boundedPlacement.HorizonStart.ToDateTime(TimeOnly.MinValue),
                    HorizonEnd = boundedPlacement.HorizonEnd.ToDateTime(TimeOnly.MinValue),
                    Fragments = boundedPlacement.Fragments,
                    Reason = MachineScheduleSegmentPersistence.TrimReason(slotReason)
                };
                targetPlannedSegments.Add(plannedSegment);
                immutableForNewPins.AddRange(boundedPlacement.Fragments);
                newlyPlacedPinFragments.AddRange(boundedPlacement.Fragments);
                totalPinnedQty += slotOutputQty;
                remainingUnassignedQty -= slotOutputQty;
                effectivePinnedKeys.Add(input.PinSlotKey);

                var availMins = decimal.Round((decimal)boundedPlacement.AvailableDuration.TotalMinutes, 2, MidpointRounding.AwayFromZero);
                var occMins = decimal.Round((decimal)boundedPlacement.OccupiedDuration.TotalMinutes, 2, MidpointRounding.AwayFromZero);
                var idleMins = decimal.Round((decimal)boundedPlacement.IdleTailDuration.TotalMinutes, 2, MidpointRounding.AwayFromZero);
                var explanation = $"Scheduled output: {slotOutputQty:0.####} {target.Operation.PlannedOutputUom} "
                    + $"({occMins:0.##} of {availMins:0.##} productive min); unused minutes remain available.";
                if (boundedPlacement.StartWasAdjusted)
                    explanation = $"Productive start adjusted to {boundedPlacement.Start:HH:mm}. " + explanation;

                slotPreviews.Add(new MachineScheduleMultiSlotSlotPreview
                {
                    PinSlotKey = input.PinSlotKey,
                    Mode = input.Mode,
                    RequestedStart = winStart,
                    RequestedEnd = winEnd,
                    EffectiveStart = boundedPlacement.Start,
                    EffectiveEnd = boundedPlacement.Completion,
                    StartWasAdjusted = boundedPlacement.StartWasAdjusted,
                    AvailableProductiveMinutes = availMins,
                    OccupiedProductiveMinutes = occMins,
                    IdleTailMinutes = idleMins,
                    OverheadSeconds = overheadSeconds,
                    PlannedOutputQty = slotOutputQty,
                    OutputUom = target.Operation.PlannedOutputUom,
                    CycleCount = qtyPlan.CycleCount,
                    CycleSlots = qtyPlan.CycleSlots,
                    RunMinutes = qtyPlan.RunMinutes,
                    IsExistingPreserved = false,
                    IsRemoved = false,
                    Explanation = explanation,
                    ProductiveIntervals = boundedPlacement.Fragments
                        .Select(f => new MachineScheduleAdvancedInterval { Start = f.Start, End = f.End })
                        .ToList()
                });
            }

            // Discover affected same-branch elastic victims by ACTUAL PRODUCTIVE ALLOCATION FRAGMENT overlap (§6.3#4),
            // plus eligible previously-split elastic candidates whose span brackets a removed pin (unpin coalescing, H7).
            var otherMachinesOnMachineA = sameMachineSegments
                .Where(x => x.WorkOrderMachineId != plan.TargetMachine.Uid)
                .GroupBy(x => x.WorkOrderMachineId)
                .ToDictionary(g => g.Key, g => g.OrderBy(s => s.SegmentSequence).ToList());

            var otherActiveHolds = otherMachinesOnMachineA.Count == 0
                ? new HashSet<long>()
                : (await _db.ProductionWorkOrderScheduleHolds.AsNoTracking()
                    .Where(x => x.CompanyCode == _scope.CompanyCode
                        && x.BranchCode == _scope.BranchCode
                        && otherMachinesOnMachineA.Keys.Contains(x.WorkOrderMachineId)
                        && x.Status == ProductionScheduleHoldStatuses.Active)
                    .Select(x => x.WorkOrderMachineId)
                    .ToListAsync(cancellationToken)).ToHashSet();

            var victimMachineIds = new HashSet<long>();
            foreach (var (machineId, segs) in otherMachinesOnMachineA)
            {
                var autoSegs = segs.Where(s => !MachineSchedulePinGuard.IsPinned(s)).ToList();
                if (autoSegs.Count == 0)
                    continue;

                var autoFragments = new List<TimeInterval>();
                foreach (var s in autoSegs)
                {
                    if (fragmentsBySegmentId.TryGetValue(s.Uid, out var list) && list.Count > 0)
                        autoFragments.AddRange(list);
                    else
                        autoFragments.Add(new TimeInterval(s.PlannedStartDateTime, s.PlannedCompletionDateTime));
                }

                var overlapsNewPin = newlyPlacedPinFragments.Any(pinFrag =>
                    autoFragments.Any(f => f.Start < pinFrag.End && f.End > pinFrag.Start));

                var eligibleForCoalesce = false;
                if (!overlapsNewPin && removedWindows.Count > 0 && autoSegs.Count > 1 && segs.Count == autoSegs.Count
                    && !otherActiveHolds.Contains(machineId))
                {
                    var spanStart = autoSegs.Min(s => s.PlannedStartDateTime);
                    var spanEnd = autoSegs.Max(s => s.PlannedCompletionDateTime);
                    eligibleForCoalesce = removedWindows.Any(rw => spanStart < rw.End && spanEnd > rw.Start);
                }

                if (overlapsNewPin || eligibleForCoalesce)
                {
                    // Check whether this candidate is actually eligible before pulling into reflow;
                    // coalesce candidates that are ineligible are simply skipped (don't block unpin because of an executed neighbor!).
                    if (overlapsNewPin)
                    {
                        victimMachineIds.Add(machineId);
                    }
                    else if (IsSilentlyEligibleForCoalesce(machineId, segs, otherOrderById))
                    {
                        victimMachineIds.Add(machineId);
                    }
                }
            }

            // Verify every directly overlapped victim is eligible (unexecuted, no NEW DP, no active hold, forward, current snapshot).
            var victimSpecs = new List<ElasticReflowSpec>();
            var victimOperationIdsToCheck = new List<long>();
            foreach (var victimMachineId in victimMachineIds.OrderBy(x => x))
            {
                var segs = otherMachinesOnMachineA[victimMachineId];
                var first = segs[0];
                if (!otherOrderById.TryGetValue(first.WorkOrderId, out var victimOrder))
                {
                    plan.Blockers.Add($"Affected Work Order {first.WorkOrderId} could not be loaded.");
                    continue;
                }
                var victimOp = victimOrder.RouteSteps.SelectMany(x => x.Operations)
                    .FirstOrDefault(x => x.Uid == first.WorkOrderOperationId);
                var victimMachine = victimOp?.Machines.FirstOrDefault(x => x.Uid == victimMachineId && x.IsSelected);
                var victimStep = victimOrder.RouteSteps.FirstOrDefault(x => x.Uid == victimOp?.RouteStepId);
                if (victimOp is null || victimMachine is null || victimStep is null)
                {
                    plan.Blockers.Add($"Affected Work Order {victimOrder.WorkOrderNo} no longer has a valid selected machine operation.");
                    continue;
                }
                if (victimOrder.Status is not (ProductionWorkOrderStatuses.Released or ProductionWorkOrderStatuses.InProgress))
                {
                    plan.Blockers.Add($"Affected Work Order {victimOrder.WorkOrderNo} is in status {victimOrder.Status} and cannot be reflowed.");
                    continue;
                }
                if (string.Equals(victimOrder.SchedulingDirection, ProductionSchedulingDirections.Backward, StringComparison.OrdinalIgnoreCase))
                {
                    plan.Blockers.Add($"Affected Work Order {victimOrder.WorkOrderNo} is backward-scheduled and cannot be automatically displaced.");
                    continue;
                }
                if (victimOrder.IsLegacySnapshot || victimOrder.SnapshotFormatVersion != ProductionSnapshotFormatVersions.Current)
                {
                    plan.Blockers.Add($"Affected Work Order {victimOrder.WorkOrderNo} uses a legacy snapshot and cannot be automatically displaced.");
                    continue;
                }
                if (otherActiveHolds.Contains(victimMachineId))
                {
                    plan.Blockers.Add($"Affected Work Order {victimOrder.WorkOrderNo} has an active schedule hold and cannot be automatically displaced.");
                    continue;
                }
                if (MachineScheduleSegmentPersistence.HasExecution(victimOp))
                {
                    plan.Blockers.Add(
                        $"Work Order {victimOrder.WorkOrderNo} operation {victimOp.OperationCode} already has production execution. "
                        + "Phase 1 Multi-Slot Planning cannot automatically displace executed operations; choose another window or use Replan Remaining.");
                    continue;
                }

                victimOperationIdsToCheck.Add(victimOp.Uid);
                var victimAutoSegs = segs.Where(s => !MachineSchedulePinGuard.IsPinned(s)).OrderBy(s => s.SegmentSequence).ToList();
                var victimPinnedSegs = segs.Where(MachineSchedulePinGuard.IsPinned).OrderBy(s => s.SegmentSequence).ToList();
                var anchor = victimAutoSegs.Min(s => s.PlannedStartDateTime);
                var upstreamMin = ComputeUpstreamEarliestFromSavedDates(victimOrder, victimStep, victimOp);
                if (upstreamMin is DateTime up && up > anchor)
                    anchor = up;

                victimSpecs.Add(new ElasticReflowSpec(
                    victimOrder, victimStep, victimOp, victimMachine,
                    segs, victimPinnedSegs, victimAutoSegs.Sum(s => s.PlannedOutputQty), anchor));
            }

            if (victimOperationIdsToCheck.Count > 0)
            {
                var victimOutputs = await _db.ProductionOutputs.AsNoTracking()
                    .Where(x => victimOperationIdsToCheck.Contains(x.WorkOrderOperationId)
                        && x.DeletedAtUtc == null
                        && (x.Status == ProductionOutputStatuses.New
                            || x.Status == ProductionOutputStatuses.Posted
                            || x.PostingId != null))
                    .Select(x => new { x.WorkOrderOperationId, x.Status, x.PostingId })
                    .ToListAsync(cancellationToken);
                if (victimOutputs.Any(x => string.Equals(x.Status, ProductionOutputStatuses.New, StringComparison.OrdinalIgnoreCase)))
                {
                    plan.Blockers.Add(
                        "An overlapping Work Order operation has unposted NEW Daily Production draft(s). "
                        + "Resolve them before committing this multi-slot schedule.");
                }
                else if (victimOutputs.Count > 0)
                {
                    plan.Blockers.Add(
                        "An overlapping Work Order operation already has posted Daily Production history. "
                        + "Phase 1 Multi-Slot Planning cannot automatically displace executed operations.");
                }
            }

            if (plan.Blockers.Count > 0)
                return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);

            // Build fixedOccupied on Machine A:
            // = external-branch occupancy
            // + untouched same-branch WOs (minimal blast radius, e.g., W04 stays untouched!)
            // + ALL USER_WINDOW pinned fragments (both target W02 pins and other WOs' W03 pins).
            var fixedOccupied = new List<TimeInterval>();
            fixedOccupied.AddRange(externalOccupied);
            fixedOccupied.AddRange(targetPlannedSegments.SelectMany(s => s.Fragments));

            foreach (var (machineId, segs) in otherMachinesOnMachineA)
            {
                if (!victimMachineIds.Contains(machineId))
                {
                    if (allocationsByMachine.TryGetValue(machineId, out var allocs) && allocs.Count > 0)
                        fixedOccupied.AddRange(allocs.Select(a => new TimeInterval(a.StartDateTime, a.EndDateTime)));
                    else
                        fixedOccupied.AddRange(segs.Select(s => new TimeInterval(s.PlannedStartDateTime, s.PlannedCompletionDateTime)));
                }
                else
                {
                    // Preserve any USER_WINDOW pins that belong to a partially-elastic victim.
                    foreach (var pSeg in segs.Where(MachineSchedulePinGuard.IsPinned))
                    {
                        if (fragmentsBySegmentId.TryGetValue(pSeg.Uid, out var pFrags) && pFrags.Count > 0)
                            fixedOccupied.AddRange(pFrags);
                        else
                            fixedOccupied.Add(new TimeInterval(pSeg.PlannedStartDateTime, pSeg.PlannedCompletionDateTime));
                    }
                }
            }

            var ordersInPlan = new Dictionary<long, AdvancedOrderPlan>();
            var beforeDatesByOrder = new Dictionary<long, Dictionary<long, MachineScheduleOperationDates>>();
            var movedOpsByOrder = new Dictionary<long, HashSet<long>>();

            void RegisterOrder(ProductionWorkOrder order, ProductionWorkOrderRouteStep step, ProductionWorkOrderOperation op)
            {
                if (!ordersInPlan.TryGetValue(order.Uid, out var orderPlan))
                {
                    orderPlan = new AdvancedOrderPlan
                    {
                        Order = order,
                        TargetStep = step,
                        TargetOperation = op,
                        Before = (order.PlannedStartDateTime, order.PlannedCompletionDateTime)
                    };
                    ordersInPlan[order.Uid] = orderPlan;
                    beforeDatesByOrder[order.Uid] = CaptureOperationDates(order);
                    movedOpsByOrder[order.Uid] = [];
                }
                orderPlan.MovingOperationIds.Add(op.Uid);
                movedOpsByOrder[order.Uid].Add(op.Uid);
            }

            RegisterOrder(targetOrder, target.Step, target.Operation);

            // 1. Reflow displaced elastic victims FIRST in deterministic original dispatch order (§2 Dispatch Precedence #5).
            foreach (var victim in victimSpecs
                         .OrderBy(x => x.Anchor)
                         .ThenBy(x => x.Order.Uid)
                         .ThenBy(x => x.Operation.Uid)
                         .ThenBy(x => x.Machine.Uid))
            {
                var victimPlanned = new List<PlannedSegment>();

                // Keep any pinned segments owned by this victim unchanged.
                foreach (var vPin in victim.PreservedPinnedSegments)
                {
                    var frags = fragmentsBySegmentId.TryGetValue(vPin.Uid, out var list) && list.Count > 0
                        ? list.OrderBy(x => x.Start).ThenBy(x => x.End).ToList()
                        : [new TimeInterval(vPin.PlannedStartDateTime, vPin.PlannedCompletionDateTime)];
                    victimPlanned.Add(ClonePreservedSegment(victim.Order, victim.Operation, victim.Machine, vPin, frags));
                }

                if (victim.ElasticQty > 0m)
                {
                    var reflowed = await ReflowElasticAroundObstaclesAsync(
                        victim.Order, victim.Operation, victim.Machine,
                        victim.ElasticQty, victim.Anchor, fixedOccupied,
                        request.IncludeRestartSetup,
                        sourceSegmentId: victim.AllPriorSegments.FirstOrDefault()?.Uid,
                        isTargetRemainder: false,
                        cancellationToken: cancellationToken);
                    if (reflowed.Error is not null)
                    {
                        plan.Blockers.Add(reflowed.Error);
                        return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                    }
                    victimPlanned.AddRange(reflowed.Segments);
                    fixedOccupied.AddRange(reflowed.Segments.SelectMany(s => s.Fragments));
                }

                plan.SegmentsByMachine[victim.Machine.Uid] = victimPlanned;
                plan.AffectedMachineIds.Add(victim.Machine.Uid);
                foreach (var prior in victim.AllPriorSegments)
                    plan.SegmentsToSupersede.Add(prior);
                RegisterOrder(victim.Order, victim.Step, victim.Operation);
            }

            // 2. Reflow target W02's unpinned elastic remainder AFTER earlier-priority elastic victims (§2 #6).
            if (remainingUnassignedQty > 0m)
            {
                var priorAutoTargetSegments = targetSegments.Where(s => !MachineSchedulePinGuard.IsPinned(s)).ToList();
                var remainderAnchor = priorAutoTargetSegments.Count > 0
                    ? priorAutoTargetSegments.Min(s => s.PlannedStartDateTime)
                    : (target.Machine.PlannedStartDateTime ?? targetOrder.PlannedStartDateTime);
                if (targetUpstreamEarliest is DateTime up && up > remainderAnchor)
                    remainderAnchor = up;

                var remainderReflow = await ReflowElasticAroundObstaclesAsync(
                    targetOrder, target.Operation, target.Machine,
                    remainingUnassignedQty, remainderAnchor, fixedOccupied,
                    request.IncludeRestartSetup,
                    sourceSegmentId: targetSegments.FirstOrDefault()?.Uid,
                    isTargetRemainder: true,
                    hasEarlierPinnedSegment: targetPlannedSegments.Any(s => s.Start < remainderAnchor),
                    cancellationToken: cancellationToken);
                if (remainderReflow.Error is not null)
                {
                    plan.Blockers.Add(remainderReflow.Error);
                    return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty);
                }
                targetPlannedSegments.AddRange(remainderReflow.Segments);
                fixedOccupied.AddRange(remainderReflow.Segments.SelectMany(s => s.Fragments));
            }

            plan.SegmentsByMachine[target.Machine.Uid] = targetPlannedSegments
                .OrderBy(s => s.Start)
                .ThenBy(s => s.Kind, StringComparer.Ordinal)
                .ThenBy(s => s.PinSlotKey ?? Guid.Empty)
                .ToList();
            plan.AffectedMachineIds.Add(target.Machine.Uid);
            foreach (var prior in targetSegments)
                plan.SegmentsToSupersede.Add(prior);
            plan.Orders = ordersInPlan.Values.OrderBy(x => x.Order.Uid).ToList();
            plan.RequestedQty = targetRequiredQty;
            plan.ScheduledQty = targetPlannedSegments.Sum(x => x.Qty);

            // 3. Project Work Order & route dates (Phase 1 keeps other operations fixed; validate fixed dependencies!).
            var segmentByOperation = plan.SegmentsByMachine.Values.SelectMany(x => x)
                .GroupBy(x => x.OperationId)
                .ToDictionary(x => x.Key, x => x.OrderBy(s => s.Start).ToList());

            foreach (var orderPlan in plan.Orders)
            {
                var order = orderPlan.Order;
                var movedOps = movedOpsByOrder[order.Uid];
                var fixedDates = new Dictionary<long, MachineScheduleOperationDates>();
                foreach (var step in order.RouteSteps)
                {
                    foreach (var op in step.Operations)
                    {
                        if (movedOps.Contains(op.Uid))
                            continue;
                        if (op.PlannedStartDateTime is not DateTime st || op.PlannedCompletionDateTime is not DateTime en)
                        {
                            plan.Blockers.Add($"Operation {op.OperationCode} on Work Order {order.WorkOrderNo} has incomplete saved dates.");
                            continue;
                        }
                        fixedDates[op.Uid] = new MachineScheduleOperationDates(op.Uid, st, en);
                    }
                }

                var projection = MachineScheduleDateRangeProjector.ProjectForward(
                    order,
                    order.PlannedStartDateTime,
                    (step, op, earliest) =>
                    {
                        if (segmentByOperation.TryGetValue(op.Uid, out var segs) && segs.Count > 0)
                            return new MachineScheduleProjectionPlacement(segs.Min(s => s.Start), segs.Max(s => s.Completion));
                        return MachineScheduleProjectionPlacement.Failed($"Operation {op.OperationCode} has no planned segments.");
                    },
                    fixedDates);
                if (!projection.Succeeded)
                {
                    plan.Blockers.AddRange(projection.Blockers);
                    continue;
                }

                // C1 / H14: validate fixed downstream operations did not get violated by moved Machine A completion!
                var dependencyBlockers = MachineScheduleDateRangeProjector.ValidateFixedDateDependencies(
                    order, projection, movedOps, beforeDatesByOrder[order.Uid]);
                if (dependencyBlockers.Count > 0)
                {
                    plan.Blockers.AddRange(dependencyBlockers);
                    continue;
                }

                orderPlan.AfterStart = projection.WorkOrderStart;
                orderPlan.AfterCompletion = projection.WorkOrderCompletion;
                plan.Projections[order.Uid] = projection;
            }

            // 4. Enforce blast radius, pin preservation, quantity conservation, and zero-overlap invariants.
            if (plan.Orders.Count > MachineScheduleSegmentPersistence.MaxAffectedWorkOrders)
                plan.Blockers.Add($"This multi-slot plan affects {plan.Orders.Count} Work Orders (limit {MachineScheduleSegmentPersistence.MaxAffectedWorkOrders}).");
            var totalTouchedSegments = plan.AllSegments.Count + plan.SegmentsToSupersede.Count;
            if (totalTouchedSegments > MachineScheduleSegmentPersistence.MaxAffectedSegments)
                plan.Blockers.Add($"This multi-slot plan touches {totalTouchedSegments} segments (limit {MachineScheduleSegmentPersistence.MaxAffectedSegments}).");

            // Quantity conservation per affected machine operation (unexecuted FULL_PLAN invariant).
            foreach (var machineId in plan.AffectedMachineIds)
            {
                var plannedForMachine = plan.SegmentsByMachine.TryGetValue(machineId, out var segs) ? segs : [];
                var expectedQty = machineId == target.Machine.Uid
                    ? targetRequiredQty
                    : victimSpecs.Single(v => v.Machine.Uid == machineId).Operation.PlannedOutputQty;
                var actualQty = plannedForMachine.Sum(x => x.Qty);
                if (actualQty != expectedQty)
                {
                    plan.Blockers.Add(
                        $"Planned segment quantity ({actualQty:n4}) does not match operation requirement ({expectedQty:n4}) on machine {machineId}.");
                }
            }

            // Pin preservation invariant check (C5 / §1A-E).
            var addressedKeys = request.Slots.Select(x => x.PinSlotKey).Concat(request.RemovePinKeys).ToHashSet();
            var pinErrors = MachineSchedulePinGuard.ValidatePinPreservation(
                sameMachineSegments, fragmentsBySegmentId, plan.AllSegments, addressedKeys);
            if (pinErrors.Count > 0)
                plan.Blockers.AddRange(pinErrors);

            // Final strict zero-overlap verification across ALL intervals on Machine A.
            var finalOrderedIntervals = fixedOccupied.OrderBy(x => x.Start).ThenBy(x => x.End).ToList();
            for (var i = 1; i < finalOrderedIntervals.Count; i++)
            {
                if (finalOrderedIntervals[i].Start < finalOrderedIntervals[i - 1].End)
                {
                    plan.Blockers.Add(
                        $"Internal overlap check failed on machine {target.Machine.MachineCode} between "
                        + $"{finalOrderedIntervals[i - 1].Start:dd MMM HH:mm}–{finalOrderedIntervals[i - 1].End:dd MMM HH:mm} "
                        + $"and {finalOrderedIntervals[i].Start:dd MMM HH:mm}–{finalOrderedIntervals[i].End:dd MMM HH:mm}.");
                    break;
                }
            }
        }
        catch (MachineScheduleQuantityConversionException ex)
        {
            plan.Blockers.Add(ex.Message);
        }

        // Enrich DR required date advisories for affected WOs (advisory warning only, never blocks valid routes).
        var drByWorkOrder = await LoadActiveDemandByWorkOrderAsync(
            plan.Orders.Select(x => x.Order.Uid).Distinct().ToList(), cancellationToken);

        return Finish(plan, slotPreviews, capacitySourceStamps, effectivePinnedKeys, targetRequiredQty, drByWorkOrder);
    }

    private async Task<(List<PlannedSegment> Segments, string? Error)> ReflowElasticAroundObstaclesAsync(
        ProductionWorkOrder order,
        ProductionWorkOrderOperation operation,
        ProductionWorkOrderMachine machine,
        decimal totalElasticQty,
        DateTime anchor,
        IReadOnlyList<TimeInterval> fixedOccupied,
        bool includeRestartSetup,
        long? sourceSegmentId,
        bool isTargetRemainder,
        bool hasEarlierPinnedSegment = false,
        CancellationToken cancellationToken = default)
    {
        var result = new List<PlannedSegment>();
        var remainingQty = totalElasticQty;
        var cursor = DateTime.SpecifyKind(anchor, DateTimeKind.Unspecified);
        var localOccupied = fixedOccupied.ToList();
        var mergedObstacles = ProductionCalendarScheduler.UnionIntervals(fixedOccupied);
        var segmentCount = 0;

        while (remainingQty > 0m)
        {
            segmentCount++;
            if (segmentCount > MaxElasticSegmentsPerMachine)
            {
                return ([],
                    $"Work Order {order.WorkOrderNo} operation {operation.OperationCode} required more than "
                    + $"{MaxElasticSegmentsPerMachine} elastic segments to flow around pinned slots. Simplify the pinned windows.");
            }

            var isFirstPiece = result.Count == 0 && !hasEarlierPinnedSegment;
            var (setupSec, convSec, queueSec) = ResolveOverhead(machine, isFirstPiece, includeRestartSetup);
            var overheadSeconds = setupSec + convSec + queueSec;

            var nextUsableStart = await _engine.FindNextUsableStartAsync(
                _scope.CompanyCode, machine.MachineCode, cursor, localOccupied, cancellationToken);
            if (nextUsableStart is null)
            {
                return ([],
                    $"Machine {machine.MachineCode} has no remaining usable capacity for Work Order {order.WorkOrderNo} "
                    + $"within {WorkOrderSchedulingHorizon.MaxDays} days.");
            }

            var nextObstacle = mergedObstacles
                .Where(o => o.Start > nextUsableStart.Value)
                .OrderBy(o => o.Start)
                .FirstOrDefault();

            if (nextObstacle.IsEmpty)
            {
                // No more fixed obstacles ahead: place the entire remaining quantity in one segment.
                var qtyPlan = await MachineScheduleSegmentCalculator.ComputeQuantityAsync(
                    _scope.CompanyCode, operation, machine, remainingQty, _uom, cancellationToken);
                var duration = TimeSpan.FromSeconds((double)overheadSeconds) + TimeSpan.FromMinutes((double)qtyPlan.RunMinutes);
                var occupiedMap = new Dictionary<string, List<TimeInterval>>(StringComparer.Ordinal)
                {
                    [MachineScheduleAdvancedPlacementEngine.Normalize(machine.MachineCode)] = localOccupied
                };
                var placement = await _engine.PlaceMachineAsync(
                    _scope.CompanyCode, machine.MachineCode, nextUsableStart.Value, duration, occupiedMap, cancellationToken);
                if (!placement.Succeeded)
                    return ([], placement.Error!);

                result.Add(BuildAutoSegment(
                    order, operation, machine, placement, remainingQty, qtyPlan,
                    setupSec, convSec, queueSec,
                    kind: ResolveElasticKind(isFirstPiece, isTargetRemainder),
                    reason: ResolveElasticReason(isFirstPiece, isTargetRemainder),
                    sourceSegmentId));
                localOccupied.AddRange(placement.Fragments);
                remainingQty = 0m;
                break;
            }

            // Check capacity between nextUsableStart and nextObstacle.Start.
            var gapCap = await _engine.InspectBoundedWindowAsync(
                _scope.CompanyCode, machine.MachineCode, nextUsableStart.Value, nextObstacle.Start,
                localOccupied, cancellationToken);
            if (!gapCap.Succeeded)
                return ([], gapCap.Error!);

            var gapSeconds = (decimal)gapCap.AvailableDuration.TotalSeconds;
            var (fitQty, fitPlan) = await ComputeMaxFitOutputAsync(
                operation, machine, gapSeconds, overheadSeconds, remainingQty, cancellationToken);

            if (fitQty <= 0m || fitPlan.IsEmpty)
            {
                // Unusable micro-gap before the obstacle: advance past the obstacle without creating a micro-fragment.
                cursor = nextObstacle.End;
                continue;
            }

            var chunkDuration = TimeSpan.FromSeconds((double)overheadSeconds) + TimeSpan.FromMinutes((double)fitPlan.RunMinutes);
            var bounded = MachineScheduleAdvancedPlacementEngine.PlaceMachineBounded(
                gapCap, chunkDuration, allowAdjustedStart: true);
            if (!bounded.Succeeded)
            {
                cursor = nextObstacle.End;
                continue;
            }

            var chunkPlacement = new MachineSchedulePlacement
            {
                Start = bounded.Start,
                Completion = bounded.Completion,
                Fragments = bounded.Fragments,
                SourceHash = bounded.SourceHash,
                HorizonStart = bounded.HorizonStart,
                HorizonEnd = bounded.HorizonEnd
            };
            result.Add(BuildAutoSegment(
                order, operation, machine, chunkPlacement, fitQty, fitPlan,
                setupSec, convSec, queueSec,
                kind: ResolveElasticKind(isFirstPiece, isTargetRemainder),
                reason: ResolveElasticReason(isFirstPiece, isTargetRemainder),
                sourceSegmentId));
            localOccupied.AddRange(bounded.Fragments);
            remainingQty -= fitQty;
            cursor = nextObstacle.End;
        }

        return (result, null);
    }

    private async Task<(decimal OutputQty, MachineScheduleQuantityPlan QuantityPlan)> ComputeMaxFitOutputAsync(
        ProductionWorkOrderOperation operation,
        ProductionWorkOrderMachine machine,
        decimal availableSeconds,
        decimal overheadSeconds,
        decimal maxOutputCap,
        CancellationToken cancellationToken)
    {
        var netSeconds = availableSeconds - overheadSeconds;
        if (netSeconds <= 0m || machine.CycleSeconds <= 0m || machine.OutputPerCycle <= 0m
            || machine.ParallelMachineCount < 1 || maxOutputCap <= 0m)
            return (0m, default);

        var maxSlots = (long)Math.Floor(netSeconds / machine.CycleSeconds);
        if (maxSlots <= 0)
            return (0m, default);

        var operationUom = (operation.PlannedOutputUom ?? string.Empty).Trim();
        var cycleUom = string.IsNullOrWhiteSpace(machine.OutputPerCycleUom)
            ? operationUom
            : machine.OutputPerCycleUom.Trim();

        for (var slots = maxSlots; slots >= 1; slots--)
        {
            var machineCycles = slots * (decimal)machine.ParallelMachineCount;
            var machineOutput = machineCycles * machine.OutputPerCycle;
            var converted = await _uom.ConvertAsync(
                _scope.CompanyCode, operation.OperationCode, machineOutput, cycleUom, operationUom, cancellationToken);
            if (!converted.Succeeded)
            {
                throw new MachineScheduleQuantityConversionException(
                    converted.FailureMessage ?? $"No approved conversion from {cycleUom} to {operationUom}.");
            }

            var candidateQty = Math.Min(IvQty.Round(converted.Quantity), maxOutputCap);
            if (candidateQty <= 0m)
                continue;

            var qtyPlan = await MachineScheduleSegmentCalculator.ComputeQuantityAsync(
                _scope.CompanyCode, operation, machine, candidateQty, _uom, cancellationToken);
            var requiredSeconds = overheadSeconds + qtyPlan.RunMinutes * 60m;
            if (qtyPlan.CycleCount > 0m && requiredSeconds <= availableSeconds)
                return (candidateQty, qtyPlan);
        }

        return (0m, default);
    }

    private static (decimal SetupSeconds, decimal ConversionSeconds, decimal QueueSeconds) ResolveOverhead(
        ProductionWorkOrderMachine machine,
        bool isFirstSegment,
        bool includeRestartSetup)
    {
        if (isFirstSegment)
            return (machine.SetupSeconds, machine.ConversionSeconds, machine.QueueSeconds);
        if (includeRestartSetup)
            return (machine.SetupSeconds, machine.ConversionSeconds, 0m);
        return (0m, 0m, 0m);
    }

    private static string ResolveElasticKind(bool isFirstPiece, bool isTargetRemainder)
    {
        if (isTargetRemainder)
            return ProductionMachineScheduleSegmentKinds.ManualSplit;
        return isFirstPiece
            ? ProductionMachineScheduleSegmentKinds.Original
            : ProductionMachineScheduleSegmentKinds.Resume;
    }

    private static string ResolveElasticReason(bool isFirstPiece, bool isTargetRemainder)
    {
        if (isTargetRemainder)
            return "Unpinned remainder scheduled after pinned slots.";
        return isFirstPiece
            ? "Elastic segment before pinned slot."
            : "Elastic resume around pinned slot.";
    }

    private static PlannedSegment BuildAutoSegment(
        ProductionWorkOrder order,
        ProductionWorkOrderOperation operation,
        ProductionWorkOrderMachine machine,
        MachineSchedulePlacement placement,
        decimal qty,
        MachineScheduleQuantityPlan qtyPlan,
        decimal setupSec,
        decimal convSec,
        decimal queueSec,
        string kind,
        string reason,
        long? sourceSegmentId) => new()
    {
        WorkOrderId = order.Uid,
        WorkOrderNo = order.WorkOrderNo,
        OperationId = operation.Uid,
        OperationCode = operation.OperationCode,
        WorkOrderMachineId = machine.Uid,
        MachineCode = machine.MachineCode,
        Kind = kind,
        Status = ProductionMachineScheduleSegmentStatuses.Planned,
        PinPolicy = ProductionMachineSchedulePinPolicies.Auto,
        PinSlotKey = null,
        RequestedWindowStart = null,
        RequestedWindowEnd = null,
        SourceSegmentId = sourceSegmentId,
        Qty = qty,
        Uom = operation.PlannedOutputUom,
        CycleCount = qtyPlan.CycleCount,
        CycleSlots = qtyPlan.CycleSlots,
        RunMinutes = qtyPlan.RunMinutes,
        SetupSeconds = setupSec,
        ConversionSeconds = convSec,
        QueueSeconds = queueSec,
        Start = placement.Start,
        Completion = placement.Completion,
        SourceHash = placement.SourceHash,
        HorizonStart = placement.HorizonStart.ToDateTime(TimeOnly.MinValue),
        HorizonEnd = placement.HorizonEnd.ToDateTime(TimeOnly.MinValue),
        Fragments = placement.Fragments,
        Reason = MachineScheduleSegmentPersistence.TrimReason(reason)
    };

    private static PlannedSegment ClonePreservedSegment(
        ProductionWorkOrder order,
        ProductionWorkOrderOperation operation,
        ProductionWorkOrderMachine machine,
        ProductionMachineScheduleSegment seg,
        List<TimeInterval> fragments) => new()
    {
        Existing = seg,
        WorkOrderId = order.Uid,
        WorkOrderNo = order.WorkOrderNo,
        OperationId = operation.Uid,
        OperationCode = operation.OperationCode,
        WorkOrderMachineId = machine.Uid,
        MachineCode = machine.MachineCode,
        Kind = seg.SegmentKind,
        Status = seg.SegmentStatus,
        PinPolicy = seg.PinPolicy,
        PinSlotKey = seg.PinSlotKey,
        RequestedWindowStart = seg.RequestedWindowStartDateTime,
        RequestedWindowEnd = seg.RequestedWindowEndDateTime,
        SourceSegmentId = seg.Uid,
        Qty = seg.PlannedOutputQty,
        Uom = seg.OutputUom,
        CycleCount = seg.PlannedCycleCount,
        CycleSlots = seg.PlannedCycleSlots,
        RunMinutes = seg.ScheduledRunMinutes,
        SetupSeconds = seg.ScheduledSetupSeconds,
        ConversionSeconds = seg.ScheduledConversionSeconds,
        QueueSeconds = seg.ScheduledQueueSeconds,
        Start = seg.PlannedStartDateTime,
        Completion = seg.PlannedCompletionDateTime,
        SourceHash = seg.SegmentScheduleSourceHash ?? string.Empty,
        HorizonStart = seg.CalendarHorizonStart,
        HorizonEnd = seg.CalendarHorizonEnd,
        Fragments = fragments,
        Reason = seg.Reason ?? "Preserved existing pinned slot."
    };

    private static void ValidateTargetPreconditions(
        MachineScheduleAdvancedPlan plan,
        MachineScheduleMultiSlotRequest request)
    {
        var order = plan.TargetOrder;
        if (order.Status is not (ProductionWorkOrderStatuses.Released or ProductionWorkOrderStatuses.InProgress))
            plan.Blockers.Add("Only Released or In Progress Work Orders can use Multi-Slot Planning.");
        if (string.Equals(order.SchedulingDirection, ProductionSchedulingDirections.Backward, StringComparison.OrdinalIgnoreCase))
            plan.Blockers.Add("Backward-scheduled Work Orders remain locked until backward placement is proven.");
        if (order.IsLegacySnapshot || order.SnapshotFormatVersion != ProductionSnapshotFormatVersions.Current)
            plan.Blockers.Add("Legacy Work Order snapshots are not eligible for schedule-only changes.");
        if (!string.Equals(
                MachineScheduleAdvancedPlacementEngine.Normalize(plan.TargetMachine.MachineCode),
                MachineScheduleAdvancedPlacementEngine.Normalize(request.MachineCode),
                StringComparison.Ordinal))
            plan.Blockers.Add("Cross-machine schedule changes are not supported by Multi-Slot Planning.");
    }

    private static (ProductionWorkOrderOperation? Operation, ProductionWorkOrderMachine? Machine,
        ProductionWorkOrderRouteStep? Step, string? Error) ResolveTarget(
        ProductionWorkOrder order,
        MachineScheduleMultiSlotRequest request)
    {
        var operation = order.RouteSteps.SelectMany(x => x.Operations)
            .SingleOrDefault(x => x.Uid == request.OperationId);
        if (operation?.RemainingScheduleMachineId is not null)
            return (null, null, null, "Multi-Slot Planning cannot replace a reassigned remaining schedule.");
        var machine = operation?.Machines.SingleOrDefault(x => x.Uid == request.WorkOrderMachineId && x.IsSelected);
        var step = order.RouteSteps.SingleOrDefault(x => x.Uid == operation?.RouteStepId);
        if (operation is null || machine is null || step is null)
            return (null, null, null, "The selected operation or machine no longer belongs to this Work Order.");
        if (!PrProcessTypes.SupportsMachine(operation.ProcessType))
            return (null, null, null, "Only a machine-based operation can use Multi-Slot Planning.");
        return (operation, machine, step, null);
    }

    private static bool IsSilentlyEligibleForCoalesce(
        long machineId,
        List<ProductionMachineScheduleSegment> segs,
        IReadOnlyDictionary<long, ProductionWorkOrder> orderById)
    {
        if (segs.Count == 0 || !orderById.TryGetValue(segs[0].WorkOrderId, out var order))
            return false;
        if (order.Status is not (ProductionWorkOrderStatuses.Released or ProductionWorkOrderStatuses.InProgress))
            return false;
        if (string.Equals(order.SchedulingDirection, ProductionSchedulingDirections.Backward, StringComparison.OrdinalIgnoreCase))
            return false;
        if (order.IsLegacySnapshot || order.SnapshotFormatVersion != ProductionSnapshotFormatVersions.Current)
            return false;
        var op = order.RouteSteps.SelectMany(x => x.Operations).FirstOrDefault(x => x.Uid == segs[0].WorkOrderOperationId);
        if (op is null || MachineScheduleSegmentPersistence.HasExecution(op))
            return false;
        return op.Machines.Any(m => m.Uid == machineId && m.IsSelected);
    }

    private static Dictionary<long, MachineScheduleOperationDates> CaptureOperationDates(ProductionWorkOrder order)
    {
        var map = new Dictionary<long, MachineScheduleOperationDates>();
        foreach (var op in order.RouteSteps.SelectMany(s => s.Operations))
        {
            if (op.PlannedStartDateTime is DateTime st && op.PlannedCompletionDateTime is DateTime en)
                map[op.Uid] = new MachineScheduleOperationDates(op.Uid, st, en);
        }
        return map;
    }

    private static DateTime? ComputeUpstreamEarliestFromSavedDates(
        ProductionWorkOrder order,
        ProductionWorkOrderRouteStep targetStep,
        ProductionWorkOrderOperation targetOperation)
    {
        DateTime? earliest = null;

        // Previous stage completions
        foreach (var step in order.RouteSteps.Where(s => s.StageSequence < targetStep.StageSequence))
        {
            var stepEnd = step.PlannedCompletionDateTime
                ?? step.Operations.Where(o => o.PlannedCompletionDateTime.HasValue)
                    .Select(o => o.PlannedCompletionDateTime!.Value)
                    .DefaultIfEmpty()
                    .Max();
            if (stepEnd != default && (earliest is null || stepEnd > earliest.Value))
                earliest = stepEnd;
        }

        // INTERNAL_ROUTE_WIP producer route step completions
        foreach (var producer in targetStep.Operations
                     .SelectMany(o => o.Materials)
                     .Where(m => string.Equals(m.SupplySource, PrMaterialSupplySources.InternalRouteWip, StringComparison.Ordinal))
                     .Select(m => m.ProducingRouteStep)
                     .Where(p => p is not null)
                     .Cast<ProductionWorkOrderRouteStep>()
                     .Distinct())
        {
            var prodEnd = producer.PlannedCompletionDateTime
                ?? producer.Operations.Where(o => o.PlannedCompletionDateTime.HasValue)
                    .Select(o => o.PlannedCompletionDateTime!.Value)
                    .DefaultIfEmpty()
                    .Max();
            if (prodEnd != default && (earliest is null || prodEnd > earliest.Value))
                earliest = prodEnd;
        }

        // Earlier process sequence inside the same route step
        foreach (var prevOp in targetStep.Operations.Where(o => o.ProcessSequence < targetOperation.ProcessSequence))
        {
            if (prevOp.PlannedCompletionDateTime is DateTime prevEnd && (earliest is null || prevEnd > earliest.Value))
                earliest = prevEnd;
        }

        return earliest;
    }

    private async Task<List<ProductionWorkOrder>> LoadOrdersAsync(
        IReadOnlyCollection<long> ids,
        CancellationToken cancellationToken)
    {
        var distinct = ids.Where(x => x > 0).Distinct().ToList();
        if (distinct.Count == 0)
            return [];
        var result = new List<ProductionWorkOrder>();
        foreach (var batch in distinct.Chunk(200))
        {
            IQueryable<ProductionWorkOrder> query = _db.ProductionWorkOrders
                .Include(x => x.RouteSteps).ThenInclude(x => x.Operations).ThenInclude(x => x.Machines)
                .Include(x => x.RouteSteps).ThenInclude(x => x.Operations).ThenInclude(x => x.Materials).ThenInclude(x => x.ProducingRouteStep)
                .AsSplitQuery()
                .Where(x => batch.Contains(x.Uid)
                    && x.CompanyCode == _scope.CompanyCode
                    && x.BranchCode == _scope.BranchCode);
            if (!_tracking)
                query = query.AsNoTracking();
            result.AddRange(await query.ToListAsync(cancellationToken));
        }
        return result;
    }

    private async Task<List<ProductionMachineScheduleSegment>> LoadCurrentBranchSegmentsAsync(
        CancellationToken cancellationToken)
    {
        var segments = await _db.ProductionMachineScheduleSegments.AsNoTracking()
            .Where(x => x.CompanyCode == _scope.CompanyCode
                && x.BranchCode == _scope.BranchCode
                && x.SegmentStatus != ProductionMachineScheduleSegmentStatuses.Superseded)
            .OrderBy(x => x.MachineCode)
            .ThenBy(x => x.WorkOrderMachineId)
            .ThenBy(x => x.SegmentSequence)
            .ToListAsync(cancellationToken);
        var currentSets = await _db.ProductionMachineScheduleSegmentSets.AsNoTracking()
            .Where(x => x.CompanyCode == _scope.CompanyCode
                && x.BranchCode == _scope.BranchCode && x.IsCurrent)
            .Select(x => new { x.Uid, x.WorkOrderMachineId })
            .ToListAsync(cancellationToken);
        var currentSetIds = currentSets.Select(x => x.Uid).ToHashSet();
        var machinesWithSets = currentSets.Select(x => x.WorkOrderMachineId).ToHashSet();
        return segments.Where(x => x.SegmentSetId is long setId
                ? currentSetIds.Contains(setId)
                : !machinesWithSets.Contains(x.WorkOrderMachineId))
            .ToList();
    }

    private async Task<(Dictionary<long, List<ProductionMachineScheduleAllocation>> ByMachine,
        Dictionary<long, List<TimeInterval>> BySegmentId)> LoadMachineAllocationsAsync(
        IReadOnlyCollection<long> machineIds,
        IReadOnlyCollection<ProductionMachineScheduleSegment> currentSegments,
        CancellationToken cancellationToken)
    {
        var byMachine = new Dictionary<long, List<ProductionMachineScheduleAllocation>>();
        var bySegmentId = new Dictionary<long, List<TimeInterval>>();
        if (machineIds.Count == 0)
            return (byMachine, bySegmentId);

        var rows = new List<ProductionMachineScheduleAllocation>();
        foreach (var batch in machineIds.Chunk(800))
        {
            rows.AddRange(await _db.ProductionMachineScheduleAllocations.AsNoTracking()
                .Where(x => batch.Contains(x.WorkOrderMachineId))
                .OrderBy(x => x.WorkOrderMachineId)
                .ThenBy(x => x.ScheduleRevision)
                .ThenBy(x => x.FragmentNo)
                .ToListAsync(cancellationToken));
        }

        var currentSegmentIds = currentSegments.Select(x => x.Uid).ToHashSet();
        var links = new List<ProductionMachineScheduleAllocationSegment>();
        foreach (var batch in currentSegmentIds.Chunk(800))
        {
            links.AddRange(await _db.ProductionMachineScheduleAllocationSegments.AsNoTracking()
                .Where(x => batch.Contains(x.SegmentId))
                .ToListAsync(cancellationToken));
        }
        var segmentByAllocationId = links
            .GroupBy(x => x.AllocationId)
            .ToDictionary(g => g.Key, g => g.First().SegmentId);

        var legacySegments = currentSegments.Where(x => x.SegmentSetId is null)
            .GroupBy(x => x.WorkOrderMachineId)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var alloc in rows)
        {
            long? resolvedSegId = null;
            if (segmentByAllocationId.TryGetValue(alloc.Uid, out var linkedSegId))
            {
                resolvedSegId = linkedSegId;
            }
            else if (legacySegments.TryGetValue(alloc.WorkOrderMachineId, out var legacy))
            {
                var matched = legacy.FirstOrDefault(s => s.MachineScheduleRevision == alloc.ScheduleRevision
                    && (alloc.MachineScheduleSegmentId is null || alloc.MachineScheduleSegmentId == s.Uid));
                if (matched is not null)
                    resolvedSegId = matched.Uid;
            }

            if (resolvedSegId is not long segId)
                continue;

            if (!byMachine.TryGetValue(alloc.WorkOrderMachineId, out var mList))
                byMachine[alloc.WorkOrderMachineId] = mList = [];
            mList.Add(alloc);

            if (!bySegmentId.TryGetValue(segId, out var sList))
                bySegmentId[segId] = sList = [];
            sList.Add(new TimeInterval(alloc.StartDateTime, alloc.EndDateTime));
        }

        foreach (var pair in bySegmentId)
            pair.Value.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));

        return (byMachine, bySegmentId);
    }

    private async Task<Dictionary<long, (DateTime? RequiredDate, string? Priority, string? DrNo)>> LoadActiveDemandByWorkOrderAsync(
        IReadOnlyCollection<long> workOrderIds,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<long, (DateTime?, string?, string?)>();
        if (workOrderIds.Count == 0)
            return result;

        var rows = await _db.PrWorkOrderDemandAllocations.AsNoTracking()
            .Where(x => x.CompanyCode == _scope.CompanyCode
                && x.BranchCode == _scope.BranchCode
                && x.IsActive
                && workOrderIds.Contains(x.WorkOrderId)
                && x.DeliveryRequest != null
                && (x.DeliveryRequest.Status == MachineSchedulePlannerDemandStatuses.Released
                    || x.DeliveryRequest.Status == MachineSchedulePlannerDemandStatuses.InProduction))
            .Select(x => new
            {
                x.WorkOrderId,
                x.DeliveryRequest!.RequiredDate,
                x.DeliveryRequest.Priority,
                x.DeliveryRequest.DeliveryRequestNo
            })
            .ToListAsync(cancellationToken);

        foreach (var group in rows.GroupBy(x => x.WorkOrderId))
        {
            var best = group.OrderBy(x => x.RequiredDate).First();
            result[group.Key] = (best.RequiredDate, best.Priority, best.DeliveryRequestNo);
        }
        return result;
    }

    private static MachineScheduleMultiSlotBuildResult Finish(
        MachineScheduleAdvancedPlan plan,
        List<MachineScheduleMultiSlotSlotPreview> slotPreviews,
        List<string> capacitySourceStamps,
        List<Guid> effectivePinnedKeys,
        decimal targetRequiredQty,
        IReadOnlyDictionary<long, (DateTime? RequiredDate, string? Priority, string? DrNo)>? drByWorkOrder = null)
    {
        var segments = plan.SegmentsByMachine.Values.SelectMany(x => x)
            .OrderBy(x => x.Start)
            .ThenBy(x => x.MachineCode, StringComparer.Ordinal)
            .ThenBy(x => x.OperationCode, StringComparer.Ordinal)
            .ToList();
        var targetSegments = plan.TargetMachine.Uid > 0
            ? segments.Where(x => x.WorkOrderMachineId == plan.TargetMachine.Uid).ToList()
            : [];
        var totalPinnedQty = targetSegments
            .Where(x => ProductionMachineSchedulePinPolicies.IsUserWindow(x.PinPolicy))
            .Sum(x => x.Qty);
        var elasticQty = Math.Max(0m, targetRequiredQty - totalPinnedQty);

        var affectedWorkOrders = plan.Orders
            .Where(x => x.Order.Uid > 0)
            .OrderBy(x => x.Order.WorkOrderNo, StringComparer.Ordinal)
            .Select(x =>
            {
                DateTime? reqDate = null;
                string? priority = null;
                string? drNo = null;
                if (drByWorkOrder is not null && drByWorkOrder.TryGetValue(x.Order.Uid, out var dr))
                {
                    reqDate = dr.RequiredDate;
                    priority = dr.Priority;
                    drNo = dr.DrNo;
                }
                var lateBefore = reqDate.HasValue && x.Before.Completion.Date > reqDate.Value.Date;
                var lateAfter = reqDate.HasValue && x.AfterCompletion is DateTime afterDt && afterDt.Date > reqDate.Value.Date;
                string? advisory = null;
                if (reqDate.HasValue && x.AfterCompletion is DateTime after)
                {
                    var daysLate = (after.Date - reqDate.Value.Date).Days;
                    advisory = daysLate > 0
                        ? $"DR {drNo} required {reqDate:yyyy-MM-dd}: WO completes {daysLate} day(s) late ({x.Before.Completion:yyyy-MM-dd} → {after:yyyy-MM-dd})."
                        : $"DR {drNo} required {reqDate:yyyy-MM-dd}: on time ({x.Before.Completion:yyyy-MM-dd} → {after:yyyy-MM-dd}).";
                    if (lateAfter && !lateBefore)
                        plan.Warnings.Add($"Advisory: {x.Order.WorkOrderNo} moves past DR {drNo} required date ({reqDate:yyyy-MM-dd}).");
                }
                else if (x.AfterCompletion is DateTime comp)
                {
                    advisory = $"WO completion {x.Before.Completion:yyyy-MM-dd HH:mm} → {comp:yyyy-MM-dd HH:mm}";
                }

                return new MachineScheduleAdvancedWorkOrderPreview
                {
                    WorkOrderId = x.Order.Uid,
                    WorkOrderNo = x.Order.WorkOrderNo,
                    StartBefore = x.Before.Start,
                    CompletionBefore = x.Before.Completion,
                    StartAfter = x.AfterStart,
                    CompletionAfter = x.AfterCompletion,
                    RequiredDate = reqDate,
                    Priority = priority,
                    LateBefore = lateBefore,
                    LateAfter = lateAfter,
                    HasUnscheduledRemaining = x.HasUnscheduledRemaining,
                    DrAdvisory = advisory
                };
            })
            .ToList();

        var preview = new MachineScheduleMultiSlotPreview
        {
            WorkOrderId = plan.TargetOrder.Uid,
            WorkOrderNo = plan.TargetOrder.WorkOrderNo,
            TargetOperationId = plan.TargetOperation.Uid,
            TargetOperationCode = plan.TargetOperation.OperationCode,
            TargetWorkOrderMachineId = plan.TargetMachine.Uid,
            MachineCode = plan.TargetMachine.MachineCode,
            OutputUom = plan.TargetOperation.PlannedOutputUom,
            TargetRequiredQty = targetRequiredQty,
            TotalPinnedQty = totalPinnedQty,
            ElasticRemainderQty = elasticQty,
            CurrentStart = plan.TargetOperation.PlannedStartDateTime ?? default,
            CurrentCompletion = plan.TargetOperation.PlannedCompletionDateTime ?? default,
            ProposedStart = targetSegments.Count > 0 ? targetSegments.Min(x => x.Start) : null,
            ProposedCompletion = targetSegments.Count > 0 ? targetSegments.Max(x => x.Completion) : null,
            Slots = slotPreviews.OrderBy(x => x.RequestedStart).ThenBy(x => x.PinSlotKey).ToList(),
            Segments = segments.Select((segment, idx) => new MachineScheduleAdvancedSegmentPreview
            {
                SegmentId = segment.Existing?.Uid,
                WorkOrderId = segment.WorkOrderId,
                WorkOrderNo = segment.WorkOrderNo,
                OperationId = segment.OperationId,
                OperationCode = segment.OperationCode,
                WorkOrderMachineId = segment.WorkOrderMachineId,
                MachineCode = segment.MachineCode,
                Sequence = idx + 1,
                Kind = segment.Kind,
                Status = segment.Status,
                PinPolicy = segment.PinPolicy,
                PinSlotKey = segment.PinSlotKey,
                RequestedWindowStart = segment.RequestedWindowStart,
                RequestedWindowEnd = segment.RequestedWindowEnd,
                PlannedOutputQty = segment.Qty,
                CycleCount = segment.CycleCount,
                CycleSlots = segment.CycleSlots,
                RunMinutes = segment.RunMinutes,
                SetupSeconds = segment.SetupSeconds,
                ConversionSeconds = segment.ConversionSeconds,
                QueueSeconds = segment.QueueSeconds,
                Start = segment.Start,
                Completion = segment.Completion,
                Reason = segment.Reason,
                IsExisting = segment.Existing is not null,
                ProductiveIntervals = segment.Fragments
                    .Select(f => new MachineScheduleAdvancedInterval { Start = f.Start, End = f.End })
                    .ToList()
            }).ToList(),
            AffectedWorkOrders = affectedWorkOrders,
            Warnings = plan.Warnings.Distinct(StringComparer.Ordinal).ToList(),
            Blockers = plan.Blockers.Distinct(StringComparer.Ordinal).ToList()
        };

        return new MachineScheduleMultiSlotBuildResult
        {
            Plan = plan,
            Preview = preview,
            CapacitySourceStamps = capacitySourceStamps.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList(),
            EffectivePinnedKeys = effectivePinnedKeys.Distinct().OrderBy(x => x).ToList()
        };
    }

    private sealed record ElasticReflowSpec(
        ProductionWorkOrder Order,
        ProductionWorkOrderRouteStep Step,
        ProductionWorkOrderOperation Operation,
        ProductionWorkOrderMachine Machine,
        List<ProductionMachineScheduleSegment> AllPriorSegments,
        List<ProductionMachineScheduleSegment> PreservedPinnedSegments,
        decimal ElasticQty,
        DateTime Anchor);
}
