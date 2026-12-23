using ErpWeb.Model.Entities.Production;

namespace ErpWeb.Core.Production;

/// <summary>
/// Centralized planning-only guard for durable <c>USER_WINDOW</c> pinned schedule segments.
/// Ensures legacy non-pin-aware schedule writers fail closed instead of silently superseding,
/// flattening, or reclassifying pinned slots, and enforces exact preservation invariants for
/// pin-aware multi-slot commits.
/// </summary>
public static class MachineSchedulePinGuard
{
    public static bool IsPinned(ProductionMachineScheduleSegment? segment) =>
        segment is not null && ProductionMachineSchedulePinPolicies.IsUserWindow(segment.PinPolicy);

    public static bool HasPinned(IEnumerable<ProductionMachineScheduleSegment>? segments) =>
        segments is not null && segments.Any(IsPinned);

    /// <summary>
    /// Returns an actionable blocker message when any active segment in <paramref name="segments"/>
    /// carries <c>PinPolicy = USER_WINDOW</c>; returns <see langword="null"/> when none are pinned.
    /// </summary>
    public static string? FindPinnedBlocker(
        IEnumerable<ProductionMachineScheduleSegment>? segments,
        string actionLabel)
    {
        if (segments is null)
            return null;

        var pinned = segments
            .Where(s => s.SegmentStatus != ProductionMachineScheduleSegmentStatuses.Superseded && IsPinned(s))
            .ToList();
        if (pinned.Count == 0)
            return null;

        var machines = pinned
            .Select(x => (x.MachineCode ?? string.Empty).Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var machineText = machines.Count == 0
            ? "the selected machine"
            : $"machine(s) {string.Join(", ", machines)}";
        return $"Cannot run {actionLabel}: {pinned.Count} pinned schedule slot(s) exist on {machineText}. "
            + "Edit or release pinned slots in Plan Slots first.";
    }

    /// <summary>
    /// Validates that every planned segment obeys pin-column consistency before persistence, and
    /// that every unaddressed existing <c>USER_WINDOW</c> pin on touched machines is preserved
    /// identically (stable key, requested window, quantity, UOM, overhead, and productive fragments).
    /// </summary>
    internal static IReadOnlyList<string> ValidatePinPreservation(
        IReadOnlyCollection<ProductionMachineScheduleSegment> priorActiveSegments,
        IReadOnlyDictionary<long, List<TimeInterval>> priorFragmentsBySegmentId,
        IReadOnlyCollection<PlannedSegment> proposedSegments,
        IReadOnlySet<Guid> addressedPinKeys)
    {
        var errors = new List<string>();

        // 1. Validate pin consistency of every proposed segment.
        var seenKeyByMachine = new Dictionary<long, HashSet<Guid>>();
        foreach (var seg in proposedSegments)
        {
            if (ProductionMachineSchedulePinPolicies.IsUserWindow(seg.PinPolicy))
            {
                if (seg.PinSlotKey is null || seg.PinSlotKey == Guid.Empty)
                {
                    errors.Add($"Pinned segment on {seg.WorkOrderNo} ({seg.MachineCode}) is missing a valid PinSlotKey.");
                    continue;
                }
                if (seg.RequestedWindowStart is null || seg.RequestedWindowEnd is null
                    || seg.RequestedWindowStart >= seg.RequestedWindowEnd)
                {
                    errors.Add($"Pinned slot {seg.PinSlotKey} on {seg.WorkOrderNo} has an invalid requested window.");
                    continue;
                }
                if (seg.Start < seg.RequestedWindowStart.Value || seg.Completion > seg.RequestedWindowEnd.Value)
                {
                    errors.Add($"Pinned slot {seg.PinSlotKey} on {seg.WorkOrderNo} extends outside its requested window.");
                }
                if (seg.Fragments.Any(f => f.Start < seg.RequestedWindowStart.Value || f.End > seg.RequestedWindowEnd.Value))
                {
                    errors.Add($"Pinned slot {seg.PinSlotKey} on {seg.WorkOrderNo} has productive fragments outside its requested window.");
                }
                if (!seenKeyByMachine.TryGetValue(seg.WorkOrderMachineId, out var keys))
                    seenKeyByMachine[seg.WorkOrderMachineId] = keys = [];
                if (!keys.Add(seg.PinSlotKey.Value))
                    errors.Add($"Duplicate PinSlotKey {seg.PinSlotKey} within the same segment set for machine {seg.MachineCode}.");
            }
            else if (string.Equals(seg.PinPolicy, ProductionMachineSchedulePinPolicies.Auto, StringComparison.Ordinal))
            {
                if (seg.PinSlotKey is not null || seg.RequestedWindowStart is not null || seg.RequestedWindowEnd is not null)
                    errors.Add($"AUTO segment on {seg.WorkOrderNo} ({seg.MachineCode}) cannot carry pinned key or window metadata.");
            }
            else
            {
                errors.Add($"Segment on {seg.WorkOrderNo} has unknown PinPolicy '{seg.PinPolicy}'.");
            }
        }

        // 2. Verify every unaddressed existing USER_WINDOW pin on affected machines is preserved exactly.
        var affectedMachines = proposedSegments.Select(x => x.WorkOrderMachineId).ToHashSet();
        var proposedByMachine = proposedSegments
            .GroupBy(x => x.WorkOrderMachineId)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var prior in priorActiveSegments.Where(IsPinned))
        {
            if (!affectedMachines.Contains(prior.WorkOrderMachineId))
                continue;
            if (prior.PinSlotKey is not Guid priorKey || priorKey == Guid.Empty)
            {
                errors.Add($"Existing pinned segment UID {prior.Uid} has an invalid PinSlotKey.");
                continue;
            }
            if (addressedPinKeys.Contains(priorKey))
                continue;

            var matches = proposedByMachine.TryGetValue(prior.WorkOrderMachineId, out var machineProposed)
                ? machineProposed.Where(x => x.PinSlotKey == priorKey).ToList()
                : [];
            if (matches.Count != 1)
            {
                errors.Add($"Unaddressed pinned slot {priorKey} on machine {prior.MachineCode} must appear exactly once in the revised plan (found {matches.Count}).");
                continue;
            }

            var kept = matches[0];
            if (!ProductionMachineSchedulePinPolicies.IsUserWindow(kept.PinPolicy)
                || kept.RequestedWindowStart != prior.RequestedWindowStartDateTime
                || kept.RequestedWindowEnd != prior.RequestedWindowEndDateTime
                || kept.Qty != prior.PlannedOutputQty
                || !string.Equals(kept.Uom, prior.OutputUom, StringComparison.OrdinalIgnoreCase)
                || kept.SetupSeconds != prior.ScheduledSetupSeconds
                || kept.ConversionSeconds != prior.ScheduledConversionSeconds
                || kept.QueueSeconds != prior.ScheduledQueueSeconds
                || kept.Start != prior.PlannedStartDateTime
                || kept.Completion != prior.PlannedCompletionDateTime)
            {
                errors.Add($"Unaddressed pinned slot {priorKey} on machine {prior.MachineCode} was modified unexpectedly.");
                continue;
            }

            if (priorFragmentsBySegmentId.TryGetValue(prior.Uid, out var priorFrags))
            {
                var orderedPrior = priorFrags.OrderBy(x => x.Start).ThenBy(x => x.End).ToList();
                var orderedKept = kept.Fragments.OrderBy(x => x.Start).ThenBy(x => x.End).ToList();
                if (orderedPrior.Count != orderedKept.Count
                    || orderedPrior.Zip(orderedKept).Any(p => p.First.Start != p.Second.Start || p.First.End != p.Second.End))
                {
                    errors.Add($"Unaddressed pinned slot {priorKey} on machine {prior.MachineCode} changed its productive allocation fragments.");
                }
            }
        }

        return errors;
    }
}
