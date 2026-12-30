using ErpWeb.Model.Entities.Production;

namespace ErpWeb.Core.Production;

internal static class WorkOrderSchedulingMachine
{
    public static IQueryable<ProductionWorkOrderMachine> EffectiveSchedulingMachines(
        this IQueryable<ProductionWorkOrderMachine> machines) => machines.Where(machine =>
            machine.Operation!.RemainingScheduleMachineId == null
                ? machine.IsSelected
                : machine.Uid == machine.Operation.RemainingScheduleMachineId);

    public static ProductionWorkOrderMachine? GetSchedulingMachine(this ProductionWorkOrderOperation operation) =>
        operation.RemainingScheduleMachineId is long machineId
            ? operation.Machines.SingleOrDefault(machine => machine.Uid == machineId)
            : operation.Machines.SingleOrDefault(machine => machine.IsSelected);

    public static ProductionWorkOrderMachine? GetSchedulingMachine(this ProductionWorkOrderOperation operation, long machineId) =>
        operation.GetSchedulingMachine() is { } machine && machine.Uid == machineId ? machine : null;
}
