using System.Globalization;
using ErpWeb.Core.Production;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Planning.WorkOrders;

public partial class PrMachineMultiSlotDrawer : ComponentBase
{
    [Inject] private IMachineScheduleAdvancedPlanningService AdvancedPlanner { get; set; } = default!;

    [Parameter] public bool Visible { get; set; }
    [Parameter] public MachineSchedulePlannerJob? Job { get; set; }
    [Parameter] public MachineSchedulePlannerResource? MachineResource { get; set; }
    [Parameter] public IReadOnlyList<MachineSchedulePlannerSegment> ExistingSegments { get; set; } = [];
    [Parameter] public string? BoardBaseFingerprint { get; set; }
    [Parameter] public EventCallback OnCancelled { get; set; }
    [Parameter] public EventCallback<MachineScheduleMultiSlotCommitResult> OnCommitted { get; set; }

    private readonly List<MultiSlotDraftRow> Rows = [];
    private MachineScheduleMultiSlotPreview? Preview;
    private bool IncludeRestartSetup = true;
    private string Reason = string.Empty;
    private string? LocalError;
    private bool IsBusy;
    private long _initializedMachineId;
    private int _initializedMachineRevision = -1;
    private bool _wasVisible;

    private int ActiveSlotCount => Rows.Count(x => !x.IsMarkedRemoved);

    protected override void OnParametersSet()
    {
        if (Visible && Job is { } job)
        {
            if (!_wasVisible || _initializedMachineId != job.WorkOrderMachineId || _initializedMachineRevision != job.MachineScheduleRevision)
            {
                ResetForJob(job);
            }
        }
        _wasVisible = Visible;
    }

    private void ResetForJob(MachineSchedulePlannerJob job)
    {
        _initializedMachineId = job.WorkOrderMachineId;
        _initializedMachineRevision = job.MachineScheduleRevision;
        Rows.Clear();
        Preview = null;
        LocalError = null;
        IncludeRestartSetup = true;
        Reason = string.Empty;

        var existingPins = ExistingSegments
            .Where(x => x.WorkOrderMachineId == job.WorkOrderMachineId && x.IsPinned && x.PinSlotKey.HasValue)
            .OrderBy(x => x.RequestedWindowStart ?? x.Start)
            .ThenBy(x => x.SegmentSequence)
            .ToList();

        foreach (var pin in existingPins)
        {
            var start = pin.RequestedWindowStart ?? pin.Start;
            var end = pin.RequestedWindowEnd ?? pin.Completion;
            Rows.Add(new MultiSlotDraftRow
            {
                PinSlotKey = pin.PinSlotKey!.Value,
                IsExisting = true,
                IsModified = false,
                IsMarkedRemoved = false,
                DateText = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                StartTimeText = start.ToString("HH:mm", CultureInfo.InvariantCulture),
                EndTimeText = end.ToString("HH:mm", CultureInfo.InvariantCulture),
                Mode = MachineScheduleMultiSlotMode.FillWindow,
                Note = pin.Reason ?? string.Empty
            });
        }
    }

    private void AddSlotRow()
    {
        if (Job is null || ActiveSlotCount >= MachineScheduleMultiSlotRequest.MaxPinnedSlotsPerMachine)
            return;

        var defaultDate = ResolveNextSuggestedDate();
        var (startText, endText) = ResolveDefaultShiftTimes(defaultDate);
        Rows.Add(new MultiSlotDraftRow
        {
            // Stable GUID assigned once in client drawer state and reused across Preview and Confirm (H10).
            PinSlotKey = Guid.NewGuid(),
            IsExisting = false,
            IsModified = true,
            IsMarkedRemoved = false,
            DateText = defaultDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            StartTimeText = startText,
            EndTimeText = endText,
            Mode = MachineScheduleMultiSlotMode.FillWindow,
            AllowAdjustedStart = false
        });
        InvalidatePreview();
    }

    private DateTime ResolveNextSuggestedDate()
    {
        var activeDates = Rows
            .Where(x => !x.IsMarkedRemoved
                && DateOnly.TryParseExact(x.DateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            .Select(x => DateOnly.ParseExact(x.DateText, "yyyy-MM-dd", CultureInfo.InvariantCulture))
            .OrderBy(x => x)
            .ToList();
        if (activeDates.Count > 0)
            return activeDates[^1].AddDays(1).ToDateTime(TimeOnly.MinValue);

        var seed = Job?.PlannedStart.Date ?? DateTime.Today;
        return seed < DateTime.Today ? DateTime.Today : seed;
    }

    private (string StartTime, string EndTime) ResolveDefaultShiftTimes(DateTime date)
    {
        var bands = MachineResource?.CalendarBands
            .Where(b => b.BandKind == MachineSchedulePlannerCalendarBandKind.WorkingShift
                && b.Start.Date == date.Date)
            .OrderBy(b => b.Start)
            .ToList();
        if (bands is { Count: > 0 })
        {
            return (
                bands[0].Start.ToString("HH:mm", CultureInfo.InvariantCulture),
                bands[^1].End.ToString("HH:mm", CultureInfo.InvariantCulture));
        }
        return ("08:00", "17:00");
    }

    private void ToggleRemoveRow(MultiSlotDraftRow row)
    {
        if (row.IsExisting)
            row.IsMarkedRemoved = !row.IsMarkedRemoved;
        else
            Rows.Remove(row);
        InvalidatePreview();
    }

    private void OnRowDateChanged(MultiSlotDraftRow row, ChangeEventArgs e)
    {
        row.DateText = e.Value?.ToString() ?? string.Empty;
        row.IsModified = true;
        InvalidatePreview();
    }

    private void OnRowStartTimeChanged(MultiSlotDraftRow row, ChangeEventArgs e)
    {
        row.StartTimeText = e.Value?.ToString() ?? string.Empty;
        row.IsModified = true;
        InvalidatePreview();
    }

    private void OnRowEndTimeChanged(MultiSlotDraftRow row, ChangeEventArgs e)
    {
        row.EndTimeText = e.Value?.ToString() ?? string.Empty;
        row.IsModified = true;
        InvalidatePreview();
    }

    private void OnRowModeChanged(MultiSlotDraftRow row, ChangeEventArgs e)
    {
        if (int.TryParse(e.Value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var raw)
            && Enum.IsDefined(typeof(MachineScheduleMultiSlotMode), raw))
        {
            row.Mode = (MachineScheduleMultiSlotMode)raw;
            if (row.Mode != MachineScheduleMultiSlotMode.TargetQty)
                row.TargetQtyText = string.Empty;
            if (row.Mode != MachineScheduleMultiSlotMode.TargetProductiveMinutes)
                row.TargetMinutesText = string.Empty;
            row.IsModified = true;
            InvalidatePreview();
        }
    }

    private void OnRowTargetQtyChanged(MultiSlotDraftRow row, ChangeEventArgs e)
    {
        row.TargetQtyText = e.Value?.ToString() ?? string.Empty;
        row.IsModified = true;
        InvalidatePreview();
    }

    private void OnRowTargetMinutesChanged(MultiSlotDraftRow row, ChangeEventArgs e)
    {
        row.TargetMinutesText = e.Value?.ToString() ?? string.Empty;
        row.IsModified = true;
        InvalidatePreview();
    }

    private void OnRowNoteChanged(MultiSlotDraftRow row, ChangeEventArgs e)
    {
        row.Note = e.Value?.ToString() ?? string.Empty;
        row.IsModified = true;
        InvalidatePreview();
    }

    private void OnRowAllowAdjustedStartChanged(MultiSlotDraftRow row, bool value)
    {
        row.AllowAdjustedStart = value;
        row.IsModified = true;
        InvalidatePreview();
    }

    private void OnReasonChanged(ChangeEventArgs e)
    {
        Reason = e.Value?.ToString() ?? string.Empty;
        InvalidatePreview();
    }

    private void InvalidatePreview()
    {
        Preview = null;
        LocalError = null;
    }

    private bool TryBuildRequest(string? previewToken, out MachineScheduleMultiSlotRequest request)
    {
        request = new MachineScheduleMultiSlotRequest();
        if (Job is not { } job)
            return false;

        var reason = Reason.Trim();
        if (reason.Length == 0)
        {
            LocalError = "Enter a reason before previewing or confirming.";
            return false;
        }
        if (reason.Length > 500)
            reason = reason[..500];

        var slots = new List<MachineScheduleMultiSlotInput>();
        var removeKeys = new List<Guid>();

        for (var i = 0; i < Rows.Count; i++)
        {
            var row = Rows[i];
            if (row.IsMarkedRemoved)
            {
                if (row.IsExisting)
                    removeKeys.Add(row.PinSlotKey);
                continue;
            }

            // Existing unmodified pins are omitted from Slots so the backend preserves them byte-for-byte.
            if (row.IsExisting && !row.IsModified)
                continue;

            if (!MachineSchedulePlannerInputParser.TryParseRequestedStart(row.DateText, row.StartTimeText, CultureInfo.CurrentCulture, out var start)
                || !MachineSchedulePlannerInputParser.TryParseRequestedStart(row.DateText, row.EndTimeText, CultureInfo.CurrentCulture, out var end))
            {
                LocalError = $"Slot #{i + 1}: enter a valid date, start time, and end time.";
                return false;
            }
            if (end <= start)
            {
                LocalError = $"Slot #{i + 1}: end time must be after start time.";
                return false;
            }

            decimal? targetQty = null;
            decimal? targetMinutes = null;
            if (row.Mode == MachineScheduleMultiSlotMode.TargetQty)
            {
                if (!TryParseDecimal(row.TargetQtyText, out var q) || q <= 0m)
                {
                    LocalError = $"Slot #{i + 1}: enter a positive Target Qty.";
                    return false;
                }
                targetQty = q;
            }
            else if (row.Mode == MachineScheduleMultiSlotMode.TargetProductiveMinutes)
            {
                if (!TryParseDecimal(row.TargetMinutesText, out var m) || m <= 0m)
                {
                    LocalError = $"Slot #{i + 1}: enter positive Target Productive Minutes.";
                    return false;
                }
                targetMinutes = m;
            }

            slots.Add(new MachineScheduleMultiSlotInput
            {
                PinSlotKey = row.PinSlotKey,
                RequestedStart = start,
                RequestedEnd = end,
                Mode = row.Mode,
                TargetQty = targetQty,
                TargetProductiveMinutes = targetMinutes,
                AllowAdjustedStart = row.AllowAdjustedStart,
                Note = string.IsNullOrWhiteSpace(row.Note) ? null : row.Note.Trim()
            });
        }

        if (slots.Count == 0 && removeKeys.Count == 0)
        {
            LocalError = "Add, edit, or unpin at least one slot before previewing.";
            return false;
        }

        request = new MachineScheduleMultiSlotRequest
        {
            WorkOrderId = job.WorkOrderId,
            OperationId = job.OperationId,
            WorkOrderMachineId = job.WorkOrderMachineId,
            MachineCode = job.MachineCode,
            ExpectedWorkOrderScheduleRevision = job.ScheduleRevision,
            ExpectedWorkOrderRowVersion = job.WorkOrderRowVersion,
            ExpectedMachineScheduleRevision = job.MachineScheduleRevision,
            ExpectedMachineRowVersion = job.MachineRowVersion,
            Slots = slots,
            RemovePinKeys = removeKeys,
            IncludeRestartSetup = IncludeRestartSetup,
            Reason = reason,
            BoardBaseFingerprint = BoardBaseFingerprint,
            PreviewToken = previewToken
        };
        return true;
    }

    private static bool TryParseDecimal(string? text, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return decimal.TryParse(text.Trim(), NumberStyles.Number, CultureInfo.CurrentCulture, out value)
            || decimal.TryParse(text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }

    private async Task PreviewAsync()
    {
        if (IsBusy || !TryBuildRequest(null, out var request))
            return;

        IsBusy = true;
        LocalError = null;
        Preview = null;
        try
        {
            var result = await AdvancedPlanner.PreviewMultiSlotAsync(request);
            if (!result.Succeeded || result.Data is null)
            {
                LocalError = result.Message ?? "The multi-slot preview could not be generated.";
                return;
            }
            Preview = result.Data;
        }
        catch (Exception ex)
        {
            LocalError = $"The multi-slot preview could not be generated. {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ConfirmAsync()
    {
        if (IsBusy || Preview is not { CanCommit: true, PreviewToken: { Length: > 0 } token }
            || !TryBuildRequest(token, out var request))
            return;

        IsBusy = true;
        LocalError = null;
        try
        {
            var result = await AdvancedPlanner.CommitMultiSlotAsync(request);
            if (!result.Succeeded || result.Data is null)
            {
                Preview = null;
                LocalError = result.Message ?? "The multi-slot schedule could not be committed.";
                return;
            }
            await OnCommitted.InvokeAsync(result.Data);
        }
        catch (Exception ex)
        {
            LocalError = $"The multi-slot schedule could not be committed. {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CancelAsync()
    {
        if (IsBusy)
            return;
        Preview = null;
        LocalError = null;
        await OnCancelled.InvokeAsync();
    }

    private sealed class MultiSlotDraftRow
    {
        public Guid PinSlotKey { get; init; }
        public bool IsExisting { get; init; }
        public bool IsModified { get; set; }
        public bool IsMarkedRemoved { get; set; }
        public string DateText { get; set; } = string.Empty;
        public string StartTimeText { get; set; } = "08:00";
        public string EndTimeText { get; set; } = "17:00";
        public MachineScheduleMultiSlotMode Mode { get; set; } = MachineScheduleMultiSlotMode.FillWindow;
        public string TargetQtyText { get; set; } = string.Empty;
        public string TargetMinutesText { get; set; } = string.Empty;
        public bool AllowAdjustedStart { get; set; }
        public string Note { get; set; } = string.Empty;
    }
}
