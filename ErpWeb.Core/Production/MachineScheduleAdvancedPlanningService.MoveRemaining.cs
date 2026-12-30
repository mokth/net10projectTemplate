using ErpWeb.Core.Inventory;
using ErpWeb.Core.Settings;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Core.Production;

public sealed partial class MachineScheduleAdvancedPlanningService
{
    public async Task<IvMasterOperationResult<IReadOnlyList<MachineScheduleMoveDestination>>> GetMoveDestinationsAsync(
        long workOrderId, long operationId, long sourceMachineId, CancellationToken cancellationToken = default)
    {
        var authorization = await AuthorizeAsync(cancellationToken);
        if (authorization.Error is { } error)
            return IvMasterOperationResult<IReadOnlyList<MachineScheduleMoveDestination>>.Fail(error.Code, error.Message);

        var scope = authorization.Scope!;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var order = await LoadOrderAsync(db, scope, workOrderId, tracking: false, cancellationToken);
        var operation = order?.RouteSteps.SelectMany(step => step.Operations)
            .SingleOrDefault(row => row.Uid == operationId);
        if (operation is null || operation.GetSchedulingMachine(sourceMachineId) is not { } source)
            return IvMasterOperationResult<IReadOnlyList<MachineScheduleMoveDestination>>.Fail(
                IvMasterErrorCode.NotFound, "The current scheduled operation was not found. Refresh the board.");
        if (!MachineScheduleAdvancedPlanBuilder.IsEligibleForRemainingMove(order!, operation))
            return IvMasterOperationResult<IReadOnlyList<MachineScheduleMoveDestination>>.Fail(
                IvMasterErrorCode.Validation, "Choose an In Progress machine operation with remaining work.");

        var candidates = operation.Machines.Where(machine => MachineScheduleAdvancedPlanBuilder.IsMoveDestination(source, machine))
            .OrderBy(machine => machine.Priority).ThenBy(machine => machine.MachineCode, StringComparer.Ordinal).ToList();
        var codes = candidates.Select(machine => machine.MachineCode).ToList();
        var activeCodes = await db.PrMachines.AsNoTracking()
            .Where(machine => machine.CompCode == scope.CompanyCode && machine.ProcessCd == operation.OperationCode
                && (machine.BranchCode == null || machine.BranchCode == scope.BranchCode)
                && machine.Active && codes.Contains(machine.MachineCd))
            .Select(machine => machine.MachineCd).ToListAsync(cancellationToken);
        var active = activeCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var destinations = candidates.Where(machine => active.Contains(machine.MachineCode))
            .Select(machine => new MachineScheduleMoveDestination(machine.Uid, machine.MachineCode,
                machine.ScheduleRevision, machine.RowVersion)).ToList();
        return IvMasterOperationResult<IReadOnlyList<MachineScheduleMoveDestination>>.Ok(destinations);
    }

    public Task<IvMasterOperationResult<MachineScheduleAdvancedPreview>> PreviewMoveRemainingAsync(
        MachineScheduleAdvancedRequest request, CancellationToken cancellationToken = default) =>
        PreviewAsync(request with { Action = MachineScheduleAdvancedAction.MoveRemaining }, cancellationToken);

    public Task<IvMasterOperationResult<MachineScheduleAdvancedCommitResult>> CommitMoveRemainingAsync(
        MachineScheduleAdvancedRequest request, CancellationToken cancellationToken = default) =>
        CommitAsync(request with { Action = MachineScheduleAdvancedAction.MoveRemaining }, cancellationToken);

    private async Task<(bool SegmentWriteEnabled, string? Error)> CheckActionWritesAsync(
        MachineScheduleAdvancedAction action, CancellationToken cancellationToken)
    {
        var general = await CheckWritesAsync(cancellationToken);
        if (general.Error is not null || action != MachineScheduleAdvancedAction.MoveRemaining)
            return general;

        var enabled = await _settings.GetFlagAsync(AppSettingModules.Planning,
            AppSettingCatalogue.PlanningKeys.MachineScheduleMoveRemainingEnabled, cancellationToken);
        return enabled ? general : (false, "Move remaining work is unavailable until the cross-machine scheduling rollout is enabled.");
    }
}
