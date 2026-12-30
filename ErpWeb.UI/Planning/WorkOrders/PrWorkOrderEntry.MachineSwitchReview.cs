using ErpWeb.Core.Inventory;
using ErpWeb.Core.Production;

namespace ErpWeb.UI.Planning.WorkOrders;

public partial class PrWorkOrderEntry
{
    protected ProductionWorkOrderMachineSwitchPreview? MachineSwitchPreview;
    protected ProductionWorkOrderMachineSwitchPreview? EarlierMachineSwitchPreview;
    protected string? MachineSwitchRefreshNotice;

    protected string MachineSwitchActionText => IsReleased && MachineSwitchPreview is null
        ? (IsSubmitting ? "Calculating…" : "Review schedule")
        : (IsSubmitting ? "Switching…" : "Switch machine");

    protected void SetMachineSwitchVisibility(bool visible)
    {
        MachineSwitchVisible = visible;
        if (!visible)
        {
            ClearMachineSwitchReview();
            MachineSwitchOperation = null;
            MachineCandidates = [];
            SelectedSwitchMachineCode = null;
            SwitchMachineReason = string.Empty;
            PopupErrorMessage = null;
        }
    }

    protected void ClearMachineSwitchReview()
    {
        MachineSwitchPreview = null;
        EarlierMachineSwitchPreview = null;
        MachineSwitchRefreshNotice = null;
    }

    protected static string SwitchScheduleWindow(DateTime? start, DateTime? end) =>
        start is DateTime from && end is DateTime to ? $"{from:g} → {to:g}" : "Unscheduled";

    private ProductionWorkOrderMachineSwitchRequest MakeMachineSwitchRequest(ProductionWorkOrderMachineCandidateVm candidate) => new()
    {
        WorkOrderNo = DetailModel!.WorkOrderNo,
        RowVersion = DetailModel.RowVersion,
        SnapshotRevision = DetailModel.SnapshotRevision,
        SnapshotHash = DetailModel.SnapshotHash,
        WorkOrderOperationId = MachineSwitchOperation!.Uid,
        WorkOrderMachineId = candidate.WorkOrderMachineId,
        TargetMachineCode = candidate.MachineCode,
        CycleSeconds = IsSelectedSwitchMachineAdHoc && SwitchCycleSeconds > 0m ? SwitchCycleSeconds : null,
        OutputPerCycle = IsSelectedSwitchMachineAdHoc && SwitchOutputPerCycle > 0m ? SwitchOutputPerCycle : null,
        Reason = SwitchMachineReason,
        ReviewedSchedule = MachineSwitchPreview?.ReviewToken
    };

    private async Task ReviewReleasedMachineSwitchAsync(ProductionWorkOrderMachineCandidateVm candidate)
    {
        var preview = await WorkOrders.PreviewReleasedMachineSwitchAsync(MakeMachineSwitchRequest(candidate));
        if (preview.Succeeded && preview.Data is not null)
            MachineSwitchPreview = preview.Data;
        else if (preview.ErrorCode == IvMasterErrorCode.Concurrency)
            await RefreshStaleMachineSwitchAsync(candidate, preview);
        else
            ApplyPopupFailure(preview);
    }

    private async Task RefreshStaleMachineSwitchAsync<T>(
        ProductionWorkOrderMachineCandidateVm candidate, IvMasterOperationResult<T> stale)
    {
        var earlier = MachineSwitchPreview;
        MachineSwitchPreview = null;
        EarlierMachineSwitchPreview = earlier;
        var priorOperation = MachineSwitchOperation!;
        var latest = await WorkOrders.GetAsync(DetailModel!.WorkOrderNo);
        if (!latest.Succeeded || latest.Data is null)
        {
            ApplyPopupFailure(stale);
            return;
        }

        ApplyDetail(latest.Data);
        PreviewModel = null;
        var operation = latest.Data.Operations.FirstOrDefault(x => x.Uid == priorOperation.Uid);
        MachineCandidates = [];
        SelectedSwitchMachineCode = null;
        MachineSwitchOperation = operation;
        MachineSwitchRefreshNotice = "The Work Order was reloaded. Review any updated details before switching machines.";
        if (!IsReleased || !IsCurrentSnapshot || !CanEdit || !CanRelease || operation is null)
        {
            PopupErrorMessage = $"The Work Order is now {WorkOrderEntryText.Status(latest.Data.Status)}. This released switch is no longer available for {priorOperation.OperationCode}.";
            return;
        }

        if (earlier is null)
        {
            var oldMachine = GetSelectedMachine(priorOperation)?.MachineCode ?? "—";
            var newMachine = GetSelectedMachine(operation)?.MachineCode ?? "—";
            var oldDates = SwitchScheduleWindow(priorOperation.PlannedStartDate, priorOperation.PlannedCompletionDate);
            var newDates = SwitchScheduleWindow(operation.PlannedStartDate, operation.PlannedCompletionDate);
            MachineSwitchRefreshNotice = $"Earlier work step plan {oldMachine} · {oldDates}. Current plan {newMachine} · {newDates}.";
        }

        var eligible = await WorkOrders.GetEligibleMachinesAsync(latest.Data.WorkOrderNo, operation.Uid);
        if (!eligible.Succeeded || eligible.Data is null)
        {
            PopupErrorMessage = WorkOrderEntryText.Message(eligible.Message ?? "The machine choices could not be refreshed.");
            return;
        }

        MachineCandidates = eligible.Data;
        var selected = MachineCandidates.FirstOrDefault(x => !x.IsSelected
            && string.Equals(x.MachineCode, candidate.MachineCode, StringComparison.OrdinalIgnoreCase)
            && (candidate.WorkOrderMachineId is null || x.WorkOrderMachineId == candidate.WorkOrderMachineId));
        if (selected is null)
        {
            PopupErrorMessage = $"Machine {candidate.MachineCode} is already selected or its setup changed. Choose a machine again.";
            return;
        }

        SelectedSwitchMachineCode = selected.MachineCode;
        var refreshed = await WorkOrders.PreviewReleasedMachineSwitchAsync(MakeMachineSwitchRequest(selected));
        if (refreshed.Succeeded && refreshed.Data is not null)
        {
            MachineSwitchPreview = refreshed.Data;
            PopupErrorMessage = null;
        }
        else
        {
            PopupErrorMessage = WorkOrderEntryText.Message(refreshed.Message ?? "Review the schedule again before switching machines.");
        }
    }
}
