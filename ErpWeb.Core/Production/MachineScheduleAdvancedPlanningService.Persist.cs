using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed partial class MachineScheduleAdvancedPlanningService
{
    private async Task<ProductionAuditEvent> PersistAsync(
        AppDbContext db,
        MachineScheduleAdvancedPlan plan,
        InventoryTenantScope scope,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var user = MachineScheduleSegmentPersistence.TruncateUser(scope.UserId);
        var machineIds = plan.AffectedMachineIds
            .Concat(plan.SegmentsByMachine.Keys)
            .Concat(plan.SegmentsToSupersede.Select(x => x.WorkOrderMachineId))
            .Distinct()
            .ToList();
        var priorSets = await db.ProductionMachineScheduleSegmentSets
            .Where(x => machineIds.Contains(x.WorkOrderMachineId) && x.IsCurrent)
            .ToListAsync(cancellationToken);
        var priorSetsByMachine = priorSets.ToDictionary(x => x.WorkOrderMachineId);
        MachineScheduleSegmentPersistence.SupersedeSets(priorSets, scope.UserId, now);
        var priorSegments = await db.ProductionMachineScheduleSegments
            .Where(x => machineIds.Contains(x.WorkOrderMachineId)
                && x.SegmentStatus != ProductionMachineScheduleSegmentStatuses.Superseded)
            .ToListAsync(cancellationToken);
        MachineScheduleSegmentPersistence.Supersede(
            priorSegments, scope.UserId, now,
            $"Superseded by {plan.Action}: {MachineScheduleSegmentPersistence.TrimReason(plan.Request.Reason)}");
        // The filtered unique index must see the old current sets superseded first.
        await db.SaveChangesAsync(cancellationToken);
        if (OnPersistStageAsync is not null)
            await OnPersistStageAsync("AfterSupersede");

        // Apply the date projection to the tracked aggregates. Dates only: snapshot, quantities,
        // selected machine and costing fields are never touched.
        foreach (var orderPlan in plan.Orders)
        {
            if (plan.Projections.TryGetValue(orderPlan.Order.Uid, out var projection))
                MachineScheduleDateRangeProjector.Apply(orderPlan.Order, projection);
        }

        var machines = machineIds.Count == 0
            ? new List<ProductionWorkOrderMachine>()
            : await db.ProductionWorkOrderMachines
                .Include(x => x.Operation)
                .ThenInclude(x => x!.WorkOrder)
                .Where(x => machineIds.Contains(x.Uid))
                .ToListAsync(cancellationToken);
        var machineById = machines.ToDictionary(x => x.Uid);
        var changedMachineIds = new HashSet<long>();
        var setByMachine = new Dictionary<long, ProductionMachineScheduleSegmentSet>();
        var orderedPlannedByMachine = new Dictionary<long, List<PlannedSegment>>();
        if (plan.DestinationMachine is { } destination)
            plan.TargetOperation.RemainingScheduleMachineId = destination.IsSelected ? null : destination.Uid;

        // Stage 1 (set-first ordering): update machine revisions/summaries, remove old allocations,
        // and create new current SegmentSets FIRST so every inserted segment (especially USER_WINDOW
        // pinned segments enforced by CK_PrMachineScheduleSegment_PinConsistency) receives a valid
        // non-null SegmentSetID on initial INSERT.
        foreach (var machineId in machineIds)
        {
            if (!machineById.TryGetValue(machineId, out var machine))
                continue;
            var existingAllocations = await db.ProductionMachineScheduleAllocations
                .Where(x => x.WorkOrderMachineId == machineId)
                .ToListAsync(cancellationToken);
            await MachineScheduleSegmentPersistence.RemoveAllocationLinksAsync(
                db, existingAllocations, cancellationToken);
            db.ProductionMachineScheduleAllocations.RemoveRange(existingAllocations);
            if (plan.DestinationMachine is not null && machineId == plan.TargetMachine.Uid)
                continue;

            var machinePlanned = plan.SegmentsByMachine.TryGetValue(machineId, out var plannedSegments)
                ? plannedSegments
                    .OrderBy(x => x.Start)
                    .ThenBy(x => x.Kind, StringComparer.Ordinal)
                    .ThenBy(x => x.PinSlotKey ?? Guid.Empty)
                    .ToList()
                : [];
            orderedPlannedByMachine[machineId] = machinePlanned;

            var oldMachineStart = machine.PlannedStartDateTime;
            machine.ScheduleRevision++;
            changedMachineIds.Add(machineId);

            var machineUnscheduled = plan.UnscheduledMachineIds.Contains(machineId)
                || (plan.HasUnscheduledRemaining && machineId == plan.TargetMachine.Uid);
            if (machinePlanned.Count > 0 && !machineUnscheduled)
            {
                var start = machinePlanned.Min(x => x.Start);
                var completion = machinePlanned.Max(x => x.Completion);
                var executed = machine.Operation is not null
                    && (machine.Operation.GoodQty != 0m || machine.Operation.ProcessedQty != 0m
                        || machine.Operation.ScrapQty != 0m || machine.Operation.RejectQty != 0m
                        || machine.Operation.HoldQty != 0m || machine.Operation.InputQty != 0m
                        || machine.Operation.TransferredQty != 0m);
                if (plan.DestinationMachine is null && executed && oldMachineStart is DateTime oldStart && oldStart < start)
                    start = oldStart;

                var horizonStart = machinePlanned.Min(x => x.HorizonStart)
                    ?? start.Date.AddDays(-1);
                var horizonEnd = machinePlanned.Max(x => x.HorizonEnd)
                    ?? completion.Date.AddDays(1);
                var sourceHash = await ComputeUnionHashAsync(
                    scope.CompanyCode, machine.MachineCode,
                    horizonStart, horizonEnd, cancellationToken);

                machine.PlannedStartDateTime = start;
                machine.PlannedCompletionDateTime = completion;
                machine.CalendarHorizonStart = horizonStart;
                machine.CalendarHorizonEnd = horizonEnd;
                machine.ScheduleSourceHash = sourceHash;

                if (machine.Operation is not null)
                {
                    machine.Operation.PlannedStartDateTime = start;
                    machine.Operation.PlannedCompletionDateTime = completion;
                    machine.Operation.CalendarSourceType = ProductionCalendarSourceTypes.Machine;
                    machine.Operation.CalendarSourceId = machine.CalendarSourceId;
                    machine.Operation.CalendarSourceLastModified = machine.CalendarSourceLastModified;
                    machine.Operation.CalendarHorizonStart = horizonStart;
                    machine.Operation.CalendarHorizonEnd = horizonEnd;
                    machine.Operation.ScheduleSourceHash = sourceHash;
                    machine.Operation.ModifiedDate = now;
                    machine.Operation.ModifiedBy = user;
                }
            }

            machine.ModifiedDate = now;
            machine.ModifiedBy = user;

            var operation = machine.Operation
                ?? throw new InvalidOperationException("Affected machine has no Work Order operation.");
            var order = operation.WorkOrder
                ?? throw new InvalidOperationException("Affected machine has no Work Order.");
            var mode = plan.Action is MachineScheduleAdvancedAction.ReplanRemaining or MachineScheduleAdvancedAction.MoveRemaining
                ? ProductionMachineScheduleSegmentSetModes.RemainingOnly
                : priorSetsByMachine.TryGetValue(machineId, out var previousSet)
                    ? previousSet.Mode
                    : ProductionMachineScheduleSegmentSetModes.FullPlan;
            var planningState = machineUnscheduled
                ? plan.Action == MachineScheduleAdvancedAction.Hold
                    ? ProductionMachineSchedulePlanningStates.HeldUnscheduled
                    : plan.Action == MachineScheduleAdvancedAction.MaintenanceReplan
                        ? ProductionMachineSchedulePlanningStates.MaintenanceUnscheduled
                        : ProductionMachineSchedulePlanningStates.ReplanRequired
                : machinePlanned.Count == 0 && operation.RemainingQty <= 0m
                    ? ProductionMachineSchedulePlanningStates.Completed
                    : ProductionMachineSchedulePlanningStates.Scheduled;
            var set = MachineScheduleSegmentPersistence.BuildCurrentSet(
                order, operation, machine, mode, planningState,
                machinePlanned.Sum(x => x.Qty),
                plan.Request.Reason, scope.UserId, now, db);
            db.ProductionMachineScheduleSegmentSets.Add(set);
            setByMachine[machineId] = set;

        }

        // Persist new SegmentSets and allocation deletions so SegmentSet.Uid exists before segment INSERT.
        await db.SaveChangesAsync(cancellationToken);
        if (OnPersistStageAsync is not null)
            await OnPersistStageAsync("AfterSets");

        // Stage 2: insert business segments with populated SegmentSetID, revision, and pin metadata.
        var entities = new Dictionary<PlannedSegment, ProductionMachineScheduleSegment>();
        foreach (var machineId in machineIds)
        {
            if (!orderedPlannedByMachine.TryGetValue(machineId, out var ordered)
                || !setByMachine.TryGetValue(machineId, out var set)
                || !machineById.TryGetValue(machineId, out var machine))
                continue;

            for (var i = 0; i < ordered.Count; i++)
            {
                var planned = ordered[i];
                planned.Sequence = i + 1;
                var entity = new ProductionMachineScheduleSegment
                {
                    CompanyCode = scope.CompanyCode,
                    BranchCode = scope.BranchCode!,
                    WorkOrderId = planned.WorkOrderId,
                    WorkOrderOperationId = planned.OperationId,
                    WorkOrderMachineId = planned.WorkOrderMachineId,
                    MachineCode = planned.MachineCode,
                    SegmentSetId = set.Uid,
                    SegmentSequence = i + 1,
                    SegmentKind = planned.Kind,
                    SegmentStatus = planned.Status,
                    PinPolicy = planned.PinPolicy,
                    PinSlotKey = planned.PinSlotKey,
                    RequestedWindowStartDateTime = planned.RequestedWindowStart,
                    RequestedWindowEndDateTime = planned.RequestedWindowEnd,
                    SourceSegmentId = planned.Existing?.Uid ?? planned.SourceSegmentId,
                    PlannedOutputQty = planned.Qty,
                    OutputUom = planned.Uom,
                    PlannedCycleCount = planned.CycleCount,
                    PlannedCycleSlots = planned.CycleSlots,
                    ScheduledRunMinutes = planned.RunMinutes,
                    ScheduledSetupSeconds = planned.SetupSeconds,
                    ScheduledConversionSeconds = planned.ConversionSeconds,
                    ScheduledQueueSeconds = planned.QueueSeconds,
                    PlannedStartDateTime = planned.Start,
                    PlannedCompletionDateTime = planned.Completion,
                    CalendarHorizonStart = planned.HorizonStart,
                    CalendarHorizonEnd = planned.HorizonEnd,
                    SegmentScheduleSourceHash = planned.SourceHash,
                    MachineScheduleRevision = machine.ScheduleRevision,
                    Reason = MachineScheduleSegmentPersistence.TrimReason(planned.Reason),
                    CreatedDate = now,
                    CreatedBy = user,
                    ModifiedDate = now,
                    ModifiedBy = user,
                    RowVersion = MachineScheduleSegmentPersistence.NewRowVersion(db)
                };
                db.ProductionMachineScheduleSegments.Add(entity);
                entities[planned] = entity;
            }
        }

        // Persist segments to obtain database-generated Segment UIDs before inserting allocations.
        await db.SaveChangesAsync(cancellationToken);
        if (OnPersistStageAsync is not null)
            await OnPersistStageAsync("AfterSegments");

        // Stage 3: insert productive allocation fragments referencing saved segment UIDs.
        var allocationLinks = new List<(ProductionMachineScheduleAllocation Allocation,
            ProductionMachineScheduleSegment Segment)>();
        foreach (var machineId in machineIds)
        {
            if (!orderedPlannedByMachine.TryGetValue(machineId, out var machinePlanned)
                || !machineById.TryGetValue(machineId, out var machine))
                continue;

            var fragmentNo = 1;
            var createdBy = user;
            foreach (var planned in machinePlanned)
            {
                var segment = entities[planned];
                foreach (var interval in planned.Fragments)
                {
                    var allocation = new ProductionMachineScheduleAllocation
                    {
                        CompanyCode = segment.CompanyCode,
                        BranchCode = segment.BranchCode,
                        MachineCode = segment.MachineCode,
                        WorkOrderId = segment.WorkOrderId,
                        WorkOrderOperationId = segment.WorkOrderOperationId,
                        WorkOrderMachineId = segment.WorkOrderMachineId,
                        MachineScheduleSegmentId = segment.Uid,
                        ScheduleRevision = machine.ScheduleRevision,
                        FragmentNo = fragmentNo++,
                        StartDateTime = interval.Start,
                        EndDateTime = interval.End,
                        ScheduleSourceHash = machine.ScheduleSourceHash,
                        CreatedDate = now,
                        CreatedBy = createdBy,
                        RowVersion = MachineScheduleSegmentPersistence.NewRowVersion(db)
                    };
                    db.ProductionMachineScheduleAllocations.Add(allocation);
                    allocationLinks.Add((allocation, segment));
                }
            }
        }

        // Persist allocations so Allocation.Uid exists before inserting one-to-one links.
        await db.SaveChangesAsync(cancellationToken);
        if (OnPersistStageAsync is not null)
            await OnPersistStageAsync("AfterAllocations");

        foreach (var (allocation, segment) in allocationLinks)
            MachineScheduleSegmentPersistence.AddAllocationLink(
                db, allocation, segment, scope.UserId, now);

        // Holds are planning rows. The Work Order status never changes.
        foreach (var hold in plan.HoldsToAdd)
        {
            db.ProductionWorkOrderScheduleHolds.Add(hold);
        }
        if (plan.HoldToResolve is not null)
        {
            var resolved = await db.ProductionWorkOrderScheduleHolds
                .FirstOrDefaultAsync(x => x.Uid == plan.HoldToResolve.Uid, cancellationToken);
            if (resolved is not null)
            {
                resolved.Status = plan.HoldResolutionKind ?? ProductionScheduleHoldStatuses.Released;
                resolved.ReleasedDate = now;
                resolved.ReleasedBy = user;
                resolved.ResolutionReason = MachineScheduleSegmentPersistence.TrimReason(plan.Request.Reason);
                resolved.RowVersion = MachineScheduleSegmentPersistence.NewRowVersion(db);
            }
        }

        foreach (var orderPlan in plan.Orders)
        {
            var order = orderPlan.Order;
            order.ScheduleRevision++;
            order.ModifiedDate = now;
            order.ModifiedBy = user;
            if (plan.UnscheduledWorkOrderIds.Contains(order.Uid)
                || (plan.HasUnscheduledRemaining && order.Uid == plan.TargetOrder.Uid))
                orderPlan.HasUnscheduledRemaining = true;
        }

        // Recompute route/Work Order bounds from the persisted operation dates. This is the same
        // hierarchy contract as the projector, expressed as a final consistency pass.
        foreach (var orderPlan in plan.Orders)
        {
            foreach (var step in orderPlan.Order.RouteSteps)
            {
                var starts = step.Operations.Where(x => x.PlannedStartDateTime is not null)
                    .Select(x => x.PlannedStartDateTime!.Value).ToList();
                var completions = step.Operations.Where(x => x.PlannedCompletionDateTime is not null)
                    .Select(x => x.PlannedCompletionDateTime!.Value).ToList();
                if (starts.Count > 0)
                    step.PlannedStartDateTime = starts.Min();
                if (completions.Count > 0)
                    step.PlannedCompletionDateTime = completions.Max();
                step.ModifiedDate = now;
                step.ModifiedBy = user;
            }
            var orderStarts = orderPlan.Order.RouteSteps.Where(x => x.PlannedStartDateTime is not null)
                .Select(x => x.PlannedStartDateTime!.Value).ToList();
            var orderCompletions = orderPlan.Order.RouteSteps.Where(x => x.PlannedCompletionDateTime is not null)
                .Select(x => x.PlannedCompletionDateTime!.Value).ToList();
            if (orderStarts.Count > 0)
                orderPlan.Order.PlannedStartDateTime = orderStarts.Min();
            if (orderCompletions.Count > 0)
                orderPlan.Order.PlannedCompletionDateTime = orderCompletions.Max();
            orderPlan.AfterStart = orderPlan.Order.PlannedStartDateTime;
            orderPlan.AfterCompletion = orderPlan.Order.PlannedCompletionDateTime;

            if (!db.Database.IsSqlServer())
            {
                orderPlan.Order.RowVersion = Guid.NewGuid().ToByteArray();
                foreach (var step in orderPlan.Order.RouteSteps)
                {
                    step.RowVersion = Guid.NewGuid().ToByteArray();
                    foreach (var operation in step.Operations)
                    {
                        operation.RowVersion = Guid.NewGuid().ToByteArray();
                        foreach (var machine in operation.Machines.Where(x => changedMachineIds.Contains(x.Uid)))
                            machine.RowVersion = Guid.NewGuid().ToByteArray();
                    }
                }
            }
        }

        if (!db.Database.IsSqlServer())
        {
            foreach (var hold in plan.HoldsToAdd)
                hold.RowVersion = Guid.NewGuid().ToByteArray();
        }

        var audit = new ProductionAuditEvent
        {
            WorkOrderId = plan.TargetOrder.Uid,
            EventType = plan.EventType,
            FromStatus = plan.TargetOrder.Status,
            ToStatus = plan.TargetOrder.Status,
            SnapshotRevision = plan.TargetOrder.SnapshotRevision,
            Reason = MachineScheduleSegmentPersistence.TrimReason(plan.Request.Reason),
            DetailsJson = JsonSerializer.Serialize(new
            {
                plan.Action,
                plan.Request.PreviewToken,
                plan.RequestedSplit,
                plan.ResolvedSplit,
                plan.SplitExplanation,
                plan.RequestedQty,
                plan.ScheduledQty,
                plan.RestartOverheadSeconds,
                SourceMachineId = plan.DestinationMachine is not null ? (long?)plan.TargetMachine.Uid : null,
                DestinationMachineId = plan.DestinationMachine?.Uid,
                plan.CurrentIntervals,
                plan.HasUnscheduledRemaining,
                AffectedWorkOrderIds = plan.AffectedWorkOrderIds,
                Segments = plan.AllSegments.Select(x => new
                {
                    x.WorkOrderId,
                    x.OperationId,
                    x.WorkOrderMachineId,
                    x.Kind,
                    x.PinPolicy,
                    x.PinSlotKey,
                    x.RequestedWindowStart,
                    x.RequestedWindowEnd,
                    x.Qty,
                    x.CycleCount,
                    x.SetupSeconds,
                    x.ConversionSeconds,
                    x.QueueSeconds,
                    x.Start,
                    x.Completion,
                    x.Reason
                }).ToList(),
                WorkOrders = plan.Orders.Select(x => new
                {
                    x.Order.Uid,
                    x.Order.WorkOrderNo,
                    Before = new { x.Before.Start, x.Before.Completion },
                    After = new { Start = x.AfterStart, Completion = x.AfterCompletion }
                }).ToList()
            }),
            OccurredDate = now,
            ActorUserId = scope.UserId
        };
        db.ProductionAuditEvents.Add(audit);
        return audit;
    }

    private async Task<string> ComputeUnionHashAsync(
        string companyCode,
        string machineCode,
        DateTime horizonStart,
        DateTime horizonEnd,
        CancellationToken cancellationToken)
    {
        var start = DateOnly.FromDateTime(horizonStart).AddDays(-1);
        var end = DateOnly.FromDateTime(horizonEnd).AddDays(1);
        var data = await _machineCalendars.LoadAsync(companyCode, machineCode, start, end, cancellationToken);
        return WorkOrderScheduleSourceHasher.Compute(data, start, end);
    }
}
