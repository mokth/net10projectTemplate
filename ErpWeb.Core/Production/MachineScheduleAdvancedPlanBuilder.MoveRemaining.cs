using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

internal sealed partial class MachineScheduleAdvancedPlanBuilder
{
    internal static bool IsEligibleForRemainingMove(ProductionWorkOrder order, ProductionWorkOrderOperation operation) =>
        order.Status == ProductionWorkOrderStatuses.InProgress
        && !order.IsLegacySnapshot && order.SnapshotFormatVersion == ProductionSnapshotFormatVersions.Current
        && PrProcessTypes.SupportsMachine(operation.ProcessType)
        && operation.RemainingQty > 0m
        && HasExecution(operation);

    internal static bool IsMoveDestination(ProductionWorkOrderMachine source, ProductionWorkOrderMachine destination) =>
        destination.Uid != source.Uid
        && !string.IsNullOrWhiteSpace(destination.MachineCode)
        && !string.Equals(source.MachineCode.Trim(), destination.MachineCode.Trim(), StringComparison.OrdinalIgnoreCase)
        && destination.CycleSeconds > 0m
        && destination.OutputPerCycle > 0m
        && destination.ParallelMachineCount > 0;

    private async Task BuildMoveRemainingAsync(PlanContext context, ProductionMachineScheduleSegmentSet? sourceSet,
        CancellationToken cancellationToken)
    {
        var plan = context.Plan;
        var operation = plan.TargetOperation;
        var source = plan.TargetMachine;
        var destination = operation.Machines.SingleOrDefault(machine => machine.Uid == plan.Request.DestinationMachineId);
        if (!IsEligibleForRemainingMove(plan.TargetOrder, operation))
        {
            plan.Blockers.Add("Choose an In Progress machine operation with remaining work.");
            return;
        }
        if (destination is null || !IsMoveDestination(source, destination))
        {
            plan.Blockers.Add("Choose another frozen machine option with a valid cycle for this operation.");
            return;
        }
        plan.DestinationMachine = destination;

        if (sourceSet?.PlanningState != ProductionMachineSchedulePlanningStates.Scheduled
            || await _db.ProductionWorkOrderScheduleHolds.AnyAsync(hold => hold.WorkOrderOperationId == operation.Uid
                && hold.Status == ProductionScheduleHoldStatuses.Active, cancellationToken))
        {
            plan.Blockers.Add("Resolve the operation's hold or incomplete schedule before moving remaining work.");
            return;
        }
        var current = context.SegmentsForMachine(source.Uid);
        if (MachineSchedulePinGuard.FindPinnedBlocker(current, "Move remaining work") is { } pinBlocker)
        {
            plan.Blockers.Add(pinBlocker);
            return;
        }
        if (current.Count != 1 || current[0].SegmentKind == ProductionMachineScheduleSegmentKinds.ManualSplit)
        {
            plan.Blockers.Add("This operation has a split schedule. Resolve it before moving the remaining work.");
            return;
        }
        if (await _db.ProductionMachineScheduleSegmentSets.AnyAsync(set => set.WorkOrderMachineId == destination.Uid
                && set.IsCurrent, cancellationToken)
            || await _db.ProductionMachineScheduleSegments.AnyAsync(segment => segment.WorkOrderMachineId == destination.Uid
                && segment.SegmentStatus != ProductionMachineScheduleSegmentStatuses.Superseded, cancellationToken)
            || await _db.ProductionMachineScheduleAllocations.AnyAsync(allocation => allocation.WorkOrderMachineId == destination.Uid,
                cancellationToken))
        {
            plan.Blockers.Add("The destination option already has schedule evidence that must be resolved before moving.");
            return;
        }

        var machineMaster = _tracking && _db.Database.IsSqlServer()
            ? _db.PrMachines.FromSqlInterpolated($"SELECT * FROM dbo.PrMachine WITH (HOLDLOCK) WHERE CompCode = {_scope.CompanyCode} AND Machine_Cd = {destination.MachineCode}")
            : _db.PrMachines.Where(machine => machine.CompCode == _scope.CompanyCode && machine.MachineCd == destination.MachineCode);
        if (!await machineMaster.AnyAsync(machine => machine.ProcessCd == operation.OperationCode && machine.Active
                && (machine.BranchCode == null || machine.BranchCode == _scope.BranchCode), cancellationToken))
        {
            plan.Blockers.Add("The destination machine is no longer active for this process and branch.");
            return;
        }

        var capacity = await LoadCapacityAsync([source.MachineCode, destination.MachineCode], new HashSet<long>(), cancellationToken);
        if (capacity.Warnings.Count > 0)
        {
            plan.Blockers.AddRange(capacity.Warnings);
            return;
        }
        var remaining = RemainingQuantity(operation);
        var quantity = await SegmentCalculatorAsync(operation, destination, remaining, cancellationToken);
        if (quantity.IsEmpty || quantity.RunMinutes <= 0m)
        {
            plan.Blockers.Add("The remaining quantity has no positive productive duration on the destination machine.");
            return;
        }
        var anchor = DateTime.SpecifyKind(plan.Request.RequestedStart!.Value, DateTimeKind.Unspecified);
        var overhead = MachineScheduleSegmentCalculator.RestartOverheadSeconds(destination, plan.Request.IncludeRestartSetup);
        var placement = await _engine.PlaceMachineAsync(plan.TargetOrder.CompanyCode, destination.MachineCode, anchor,
            overhead + TimeSpan.FromMinutes((double)quantity.RunMinutes), capacity.OccupiedByMachine, cancellationToken);
        if (!placement.Succeeded)
        {
            plan.Blockers.Add(placement.Error!);
            return;
        }

        context.AddOrderPlan(plan.TargetOrder, plan.TargetStep, operation);
        plan.Orders.Single().MovingOperationIds.IntersectWith([operation.Uid]);
        context.Supersede(current);
        plan.AffectedMachineIds.UnionWith([source.Uid, destination.Uid]);
        plan.SegmentsByMachine[destination.Uid] =
        [
            await NewSegmentAsync(plan, operation, destination, placement, remaining,
                plan.Request.IncludeRestartSetup ? destination.SetupSeconds : 0m,
                plan.Request.IncludeRestartSetup ? destination.ConversionSeconds : 0m, 0m,
                ProductionMachineScheduleSegmentKinds.RemainingReplan, plan.Request.Reason,
                current.FirstOrDefault()?.Uid, cancellationToken)
        ];
        plan.CurrentIntervals = context.FragmentsBefore(source.Uid, DateTime.MaxValue)
            .Select(interval => new MachineScheduleAdvancedInterval { Start = interval.Start, End = interval.End }).ToList();
        plan.MoveRequiredDate = await _db.PrWorkOrderDemandAllocations.AsNoTracking()
            .Where(allocation => allocation.WorkOrderId == plan.TargetOrder.Uid && allocation.IsActive
                && allocation.CompanyCode == _scope.CompanyCode && allocation.BranchCode == _scope.BranchCode
                && allocation.DeliveryRequest != null
                && (allocation.DeliveryRequest.Status == MachineSchedulePlannerDemandStatuses.Released
                    || allocation.DeliveryRequest.Status == MachineSchedulePlannerDemandStatuses.InProduction))
            .Select(allocation => (DateTime?)allocation.DeliveryRequest!.RequiredDate).MinAsync(cancellationToken);
        plan.EventType = ProductionAuditEventTypes.ScheduleRemainingMoved;
        plan.RequestedQty = plan.ScheduledQty = remaining;
        plan.RequestedSplit = anchor;
        plan.ResolvedSplit = placement.Start;
        plan.RestartOverheadSeconds = (decimal)overhead.TotalSeconds;
    }
}
