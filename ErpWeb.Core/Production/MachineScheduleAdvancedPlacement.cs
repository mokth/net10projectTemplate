using ErpWeb.Core.Planning;

namespace ErpWeb.Core.Production;

internal sealed class MachineSchedulePlacement
{
    public DateTime Start { get; init; }
    public DateTime Completion { get; init; }
    public IReadOnlyList<TimeInterval> Fragments { get; init; } = [];
    public string SourceHash { get; init; } = string.Empty;
    public DateOnly HorizonStart { get; init; }
    public DateOnly HorizonEnd { get; init; }
    public long? CalendarSourceId { get; init; }
    public DateTime? CalendarSourceLastModified { get; init; }
    public string? Error { get; init; }
    public bool Succeeded => Error is null;

    public static MachineSchedulePlacement Failed(string message) => new() { Error = message };
}

internal sealed class MachineScheduleBoundedWindowCapacity
{
    public DateTime WindowStart { get; init; }
    public DateTime WindowEnd { get; init; }
    public ScheduleMachineData BoundedCalendarData { get; init; } = new();
    public IReadOnlyList<TimeInterval> UsableIntervals { get; init; } = [];
    public TimeSpan AvailableDuration { get; init; }
    public DateTime? EarliestUsableStart => UsableIntervals.Count > 0 ? UsableIntervals[0].Start : null;
    public string SourceHash { get; init; } = string.Empty;
    public DateOnly HorizonStart { get; init; }
    public DateOnly HorizonEnd { get; init; }
    public string? Error { get; init; }
    public bool Succeeded => Error is null;

    public static MachineScheduleBoundedWindowCapacity Failed(
        DateTime windowStart, DateTime windowEnd, string message) => new()
    {
        WindowStart = windowStart,
        WindowEnd = windowEnd,
        Error = message
    };
}

internal sealed class MachineScheduleBoundedPlacement
{
    public DateTime Start { get; init; }
    public DateTime Completion { get; init; }
    public IReadOnlyList<TimeInterval> Fragments { get; init; } = [];
    public TimeSpan AvailableDuration { get; init; }
    public TimeSpan OccupiedDuration { get; init; }
    public TimeSpan IdleTailDuration => AvailableDuration > OccupiedDuration
        ? AvailableDuration - OccupiedDuration
        : TimeSpan.Zero;
    public bool StartWasAdjusted { get; init; }
    public string SourceHash { get; init; } = string.Empty;
    public DateOnly HorizonStart { get; init; }
    public DateOnly HorizonEnd { get; init; }
    public string? Error { get; init; }
    public bool Succeeded => Error is null;

    public static MachineScheduleBoundedPlacement Failed(string message) => new() { Error = message };
}

/// <summary>
/// Forward placement against the same calendar scheduler used by Release and the simple
/// rescheduler. Occupied intervals are always persisted allocation fragments, never a raw
/// calendar reconstruction.
/// </summary>
internal sealed class MachineScheduleAdvancedPlacementEngine
{
    private readonly IProductionCalendarScheduleDataLoader _machineCalendars;
    private readonly IWorkOrderCalendarProvider _plantCalendars;

    public MachineScheduleAdvancedPlacementEngine(
        IProductionCalendarScheduleDataLoader machineCalendars,
        IWorkOrderCalendarProvider plantCalendars)
    {
        _machineCalendars = machineCalendars;
        _plantCalendars = plantCalendars;
    }

    public async Task<MachineSchedulePlacement> PlaceMachineAsync(
        string companyCode,
        string machineCode,
        DateTime anchor,
        TimeSpan duration,
        Dictionary<string, List<TimeInterval>> occupiedByMachine,
        CancellationToken cancellationToken)
    {
        if (duration <= TimeSpan.Zero)
            return MachineSchedulePlacement.Failed($"Machine {machineCode} has no positive schedule duration.");
        if (anchor == default)
            return MachineSchedulePlacement.Failed($"Machine {machineCode} has no valid placement anchor.");

        var key = Normalize(machineCode);
        if (!occupiedByMachine.TryGetValue(key, out var occupied))
        {
            occupied = [];
            occupiedByMachine[key] = occupied;
        }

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
                return MachineSchedulePlacement.Failed($"Machine {machineCode} is outside the supported scheduling horizon.");
            }

            try
            {
                var data = await _machineCalendars.LoadAsync(
                    companyCode, machineCode, horizonStart, horizonEnd, cancellationToken);
                var hash = WorkOrderScheduleSourceHasher.Compute(data, horizonStart, horizonEnd);
                var effective = ProductionCalendarScheduler.ExcludeOccupiedIntervals(data, occupied);
                var scheduled = ProductionCalendarScheduler.ScheduleMachine(
                    effective, anchor, duration, ScheduleDirection.Forward);
                return new MachineSchedulePlacement
                {
                    Start = scheduled.ActualStart,
                    Completion = scheduled.ActualCompletion,
                    Fragments = scheduled.ConsumedIntervals,
                    SourceHash = hash,
                    HorizonStart = horizonStart,
                    HorizonEnd = horizonEnd
                };
            }
            catch (ScheduleFailureException) when (span < WorkOrderSchedulingHorizon.MaxDays)
            {
                span = Math.Min(span + WorkOrderSchedulingHorizon.ExtensionDays, WorkOrderSchedulingHorizon.MaxDays);
            }
            catch (ScheduleFailureException ex)
            {
                return MachineSchedulePlacement.Failed(
                    $"Machine {machineCode} has no usable capacity within {WorkOrderSchedulingHorizon.MaxDays} days. {ex.Message}");
            }
        }
    }

    public async Task<MachineSchedulePlacement> PlacePlantAsync(
        string companyCode,
        string? branchCode,
        DateTime anchor,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        if (duration <= TimeSpan.Zero)
            return MachineSchedulePlacement.Failed("The operation has no positive schedule duration.");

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
                return MachineSchedulePlacement.Failed("The operation is outside the supported scheduling horizon.");
            }

            try
            {
                var slice = await _plantCalendars.LoadPlantAsync(
                    companyCode, branchCode, horizonStart, horizonEnd, cancellationToken);
                var hash = WorkOrderScheduleSourceHasher.Compute(slice.Data, horizonStart, horizonEnd);
                var scheduled = ProductionCalendarScheduler.ScheduleMachine(
                    slice.Data, anchor, duration, ScheduleDirection.Forward);
                return new MachineSchedulePlacement
                {
                    Start = scheduled.ActualStart,
                    Completion = scheduled.ActualCompletion,
                    Fragments = scheduled.ConsumedIntervals,
                    SourceHash = hash,
                    HorizonStart = horizonStart,
                    HorizonEnd = horizonEnd,
                    CalendarSourceId = slice.SourceId,
                    CalendarSourceLastModified = slice.LastModified
                };
            }
            catch (ScheduleFailureException) when (span < WorkOrderSchedulingHorizon.MaxDays)
            {
                span = Math.Min(span + WorkOrderSchedulingHorizon.ExtensionDays, WorkOrderSchedulingHorizon.MaxDays);
            }
            catch (ScheduleFailureException ex)
            {
                return MachineSchedulePlacement.Failed(
                    $"The operation has no usable calendar capacity within {WorkOrderSchedulingHorizon.MaxDays} days. {ex.Message}");
            }
        }
    }

    public async Task<MachineScheduleBoundedWindowCapacity> InspectBoundedWindowAsync(
        string companyCode,
        string machineCode,
        DateTime windowStart,
        DateTime windowEnd,
        IReadOnlyList<TimeInterval> occupiedIntervals,
        CancellationToken cancellationToken)
    {
        var start = DateTime.SpecifyKind(windowStart, DateTimeKind.Unspecified);
        var end = DateTime.SpecifyKind(windowEnd, DateTimeKind.Unspecified);
        if (end <= start)
            return MachineScheduleBoundedWindowCapacity.Failed(
                start, end, $"Window end ({end:yyyy-MM-dd HH:mm}) must be after window start ({start:yyyy-MM-dd HH:mm}).");

        DateOnly horizonStart;
        DateOnly horizonEnd;
        try
        {
            horizonStart = DateOnly.FromDateTime(start).AddDays(-WorkOrderSchedulingHorizon.OvernightBufferDays);
            horizonEnd = DateOnly.FromDateTime(end).AddDays(WorkOrderSchedulingHorizon.OvernightBufferDays);
        }
        catch (ArgumentOutOfRangeException)
        {
            return MachineScheduleBoundedWindowCapacity.Failed(
                start, end, $"Requested window on machine {machineCode} is outside the supported scheduling horizon.");
        }

        try
        {
            var data = await _machineCalendars.LoadAsync(
                companyCode, machineCode, horizonStart, horizonEnd, cancellationToken);
            var startDate = DateOnly.FromDateTime(start);
            var lastDate = DateOnly.FromDateTime(end.AddTicks(-1));
            for (var d = startDate; d <= lastDate; d = d.AddDays(1))
                ProductionCalendarScheduler.EnsureOperationalDatePresent(data, d);

            var hash = WorkOrderScheduleSourceHasher.Compute(data, horizonStart, horizonEnd);
            var effective = ProductionCalendarScheduler.ExcludeOccupiedIntervals(data, occupiedIntervals);
            var windowSpan = new[] { new TimeInterval(start, end) };
            var clippedUsable = ProductionCalendarScheduler.IntersectIntervals(effective.GlobalUsableIntervals, windowSpan);
            var clippedOwned = effective.OwnedWorkingByOperationalDate.ToDictionary(
                x => x.Key,
                x => (IReadOnlyList<TimeInterval>)ProductionCalendarScheduler.IntersectIntervals(x.Value, clippedUsable));
            var boundedData = new ScheduleMachineData
            {
                MachineCode = effective.MachineCode,
                CalendarByDate = effective.CalendarByDate,
                ShiftGroups = effective.ShiftGroups,
                PreventiveWindows = effective.PreventiveWindows,
                OwnedWorkingByOperationalDate = effective.OwnedWorkingByOperationalDate,
                GlobalWorkingIntervals = effective.GlobalWorkingIntervals,
                GlobalUsableIntervals = clippedUsable,
                OwnedUsableByOperationalDate = clippedOwned
            };
            var totalTicks = clippedUsable.Sum(i => i.Duration.Ticks);
            return new MachineScheduleBoundedWindowCapacity
            {
                WindowStart = start,
                WindowEnd = end,
                BoundedCalendarData = boundedData,
                UsableIntervals = clippedUsable,
                AvailableDuration = TimeSpan.FromTicks(totalTicks),
                SourceHash = hash,
                HorizonStart = horizonStart,
                HorizonEnd = horizonEnd
            };
        }
        catch (ScheduleFailureException ex)
        {
            return MachineScheduleBoundedWindowCapacity.Failed(start, end, ex.Message);
        }
    }

    public static MachineScheduleBoundedPlacement PlaceMachineBounded(
        MachineScheduleBoundedWindowCapacity windowCapacity,
        TimeSpan requiredDuration,
        bool allowAdjustedStart)
    {
        if (!windowCapacity.Succeeded)
            return MachineScheduleBoundedPlacement.Failed(windowCapacity.Error!);
        if (requiredDuration <= TimeSpan.Zero)
            return MachineScheduleBoundedPlacement.Failed("Requested slot duration must be positive.");
        if (windowCapacity.UsableIntervals.Count == 0 || windowCapacity.AvailableDuration <= TimeSpan.Zero)
        {
            return MachineScheduleBoundedPlacement.Failed(
                $"Machine {windowCapacity.BoundedCalendarData.MachineCode} has no productive capacity inside "
                + $"{windowCapacity.WindowStart:dd MMM yyyy HH:mm}–{windowCapacity.WindowEnd:dd MMM yyyy HH:mm}.");
        }

        var earliestStart = windowCapacity.UsableIntervals[0].Start;
        var startWasAdjusted = earliestStart > windowCapacity.WindowStart;
        if (startWasAdjusted && !allowAdjustedStart)
        {
            return MachineScheduleBoundedPlacement.Failed(
                $"Requested start {windowCapacity.WindowStart:dd MMM yyyy HH:mm} on machine "
                + $"{windowCapacity.BoundedCalendarData.MachineCode} is unavailable; earliest available productive start "
                + $"inside this window is {earliestStart:dd MMM yyyy HH:mm}. Adjust the start time or explicitly allow adjusted start.");
        }

        if (requiredDuration > windowCapacity.AvailableDuration)
        {
            return MachineScheduleBoundedPlacement.Failed(
                $"Required productive time ({requiredDuration.TotalMinutes:0.##} min) exceeds available capacity "
                + $"({windowCapacity.AvailableDuration.TotalMinutes:0.##} min) inside "
                + $"{windowCapacity.WindowStart:dd MMM yyyy HH:mm}–{windowCapacity.WindowEnd:dd MMM yyyy HH:mm}.");
        }

        try
        {
            var scheduled = ProductionCalendarScheduler.ScheduleMachine(
                windowCapacity.BoundedCalendarData, earliestStart, requiredDuration, ScheduleDirection.Forward);
            if (scheduled.ConsumedIntervals.Count == 0
                || scheduled.ActualStart < windowCapacity.WindowStart
                || scheduled.ActualCompletion > windowCapacity.WindowEnd
                || scheduled.ConsumedIntervals.Any(f => f.Start < windowCapacity.WindowStart || f.End > windowCapacity.WindowEnd))
            {
                return MachineScheduleBoundedPlacement.Failed(
                    $"Machine {windowCapacity.BoundedCalendarData.MachineCode} could not fit all productive fragments "
                    + $"within {windowCapacity.WindowStart:dd MMM yyyy HH:mm}–{windowCapacity.WindowEnd:dd MMM yyyy HH:mm}.");
            }

            return new MachineScheduleBoundedPlacement
            {
                Start = scheduled.ActualStart,
                Completion = scheduled.ActualCompletion,
                Fragments = scheduled.ConsumedIntervals,
                AvailableDuration = windowCapacity.AvailableDuration,
                OccupiedDuration = TimeSpan.FromTicks(scheduled.ConsumedIntervals.Sum(f => f.Duration.Ticks)),
                StartWasAdjusted = startWasAdjusted,
                SourceHash = windowCapacity.SourceHash,
                HorizonStart = windowCapacity.HorizonStart,
                HorizonEnd = windowCapacity.HorizonEnd
            };
        }
        catch (ScheduleFailureException ex)
        {
            return MachineScheduleBoundedPlacement.Failed(ex.Message);
        }
    }

    public async Task<DateTime?> FindNextUsableStartAsync(
        string companyCode,
        string machineCode,
        DateTime anchor,
        IReadOnlyList<TimeInterval> occupiedIntervals,
        CancellationToken cancellationToken)
    {
        var normalizedAnchor = DateTime.SpecifyKind(anchor, DateTimeKind.Unspecified);
        var span = WorkOrderSchedulingHorizon.InitialDays;
        while (true)
        {
            DateOnly horizonStart;
            DateOnly horizonEnd;
            try
            {
                var anchorDate = DateOnly.FromDateTime(normalizedAnchor);
                horizonStart = anchorDate.AddDays(-WorkOrderSchedulingHorizon.OvernightBufferDays);
                horizonEnd = anchorDate.AddDays(span);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }

            try
            {
                var data = await _machineCalendars.LoadAsync(
                    companyCode, machineCode, horizonStart, horizonEnd, cancellationToken);
                var effective = ProductionCalendarScheduler.ExcludeOccupiedIntervals(data, occupiedIntervals);
                return ProductionCalendarScheduler.SnapToUsable(
                    effective.GlobalUsableIntervals, normalizedAnchor, ScheduleDirection.Forward);
            }
            catch (ScheduleFailureException) when (span < WorkOrderSchedulingHorizon.MaxDays)
            {
                span = Math.Min(span + WorkOrderSchedulingHorizon.ExtensionDays, WorkOrderSchedulingHorizon.MaxDays);
            }
            catch (ScheduleFailureException)
            {
                return null;
            }
        }
    }

    internal static string Normalize(string? value) => (value ?? string.Empty).Trim().ToUpperInvariant();
}
