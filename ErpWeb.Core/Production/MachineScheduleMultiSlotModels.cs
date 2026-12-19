using ErpWeb.Model.Entities.Production;

namespace ErpWeb.Core.Production;

public enum MachineScheduleMultiSlotMode
{
    FillWindow = 0,
    TargetQty = 1,
    TargetProductiveMinutes = 2
}

/// <summary>
/// One requested pinned window for a selected Work Order machine operation.
/// <see cref="PinSlotKey"/> must be a stable non-empty GUID generated before preview and reused
/// at commit so edits and retries preserve exact slot identity across segment-set revisions.
/// </summary>
public sealed record MachineScheduleMultiSlotInput
{
    public Guid PinSlotKey { get; init; }
    public DateTime RequestedStart { get; init; }
    public DateTime RequestedEnd { get; init; }
    public MachineScheduleMultiSlotMode Mode { get; init; } = MachineScheduleMultiSlotMode.FillWindow;
    public decimal? TargetQty { get; init; }
    public decimal? TargetProductiveMinutes { get; init; }

    /// <summary>
    /// When false (default), the requested start is a hard boundary and unavailable start times
    /// fail closed. Set true only after explicit planner acknowledgement of an adjusted start.
    /// </summary>
    public bool AllowAdjustedStart { get; init; }

    public string? Note { get; init; }
}

/// <summary>
/// Atomic request describing desired pinned slot additions/edits and explicit removals for one
/// unexecuted Work Order machine operation. Existing active pins whose keys are omitted from both
/// <see cref="Slots"/> and <see cref="RemovePinKeys"/> are preserved byte-for-byte.
/// </summary>
public sealed record MachineScheduleMultiSlotRequest
{
    public const int MaxPinnedSlotsPerMachine = 20;
    public const int MaxSlotWindowDays = 31;

    public long WorkOrderId { get; init; }
    public long OperationId { get; init; }
    public long WorkOrderMachineId { get; init; }
    public string MachineCode { get; init; } = string.Empty;

    public int ExpectedWorkOrderScheduleRevision { get; init; }
    public byte[] ExpectedWorkOrderRowVersion { get; init; } = [];
    public int ExpectedMachineScheduleRevision { get; init; }
    public byte[] ExpectedMachineRowVersion { get; init; } = [];

    public IReadOnlyList<MachineScheduleMultiSlotInput> Slots { get; init; } = [];
    public IReadOnlyList<Guid> RemovePinKeys { get; init; } = [];
    public bool IncludeRestartSetup { get; init; } = true;
    public string Reason { get; init; } = string.Empty;
    public string? BoardBaseFingerprint { get; init; }
    public string? PreviewToken { get; init; }
}

public sealed class MachineScheduleMultiSlotSlotPreview
{
    public Guid PinSlotKey { get; init; }
    public MachineScheduleMultiSlotMode Mode { get; init; }
    public DateTime RequestedStart { get; init; }
    public DateTime RequestedEnd { get; init; }
    public DateTime? EffectiveStart { get; init; }
    public DateTime? EffectiveEnd { get; init; }
    public bool StartWasAdjusted { get; init; }
    public decimal AvailableProductiveMinutes { get; init; }
    public decimal OccupiedProductiveMinutes { get; init; }
    public decimal IdleTailMinutes { get; init; }
    public decimal OverheadSeconds { get; init; }
    public decimal PlannedOutputQty { get; init; }
    public string? OutputUom { get; init; }
    public decimal CycleCount { get; init; }
    public decimal CycleSlots { get; init; }
    public decimal RunMinutes { get; init; }
    public bool IsExistingPreserved { get; init; }
    public bool IsRemoved { get; init; }
    public string? Explanation { get; init; }
    public IReadOnlyList<MachineScheduleAdvancedInterval> ProductiveIntervals { get; init; } = [];
}

public sealed class MachineScheduleMultiSlotPreview
{
    public long WorkOrderId { get; init; }
    public string WorkOrderNo { get; init; } = string.Empty;
    public long TargetOperationId { get; init; }
    public string TargetOperationCode { get; init; } = string.Empty;
    public long TargetWorkOrderMachineId { get; init; }
    public string MachineCode { get; init; } = string.Empty;
    public string? OutputUom { get; init; }

    public decimal TargetRequiredQty { get; init; }
    public decimal TotalPinnedQty { get; init; }
    public decimal ElasticRemainderQty { get; init; }

    public DateTime CurrentStart { get; init; }
    public DateTime CurrentCompletion { get; init; }
    public DateTime? ProposedStart { get; init; }
    public DateTime? ProposedCompletion { get; init; }

    public IReadOnlyList<MachineScheduleMultiSlotSlotPreview> Slots { get; init; } = [];
    public IReadOnlyList<MachineScheduleAdvancedSegmentPreview> Segments { get; init; } = [];
    public IReadOnlyList<MachineScheduleAdvancedWorkOrderPreview> AffectedWorkOrders { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; set; } = [];
    public IReadOnlyList<string> Blockers { get; set; } = [];

    public string? PreviewToken { get; set; }
    public bool CanCommit => Blockers.Count == 0 && !string.IsNullOrWhiteSpace(PreviewToken);
}

public sealed class MachineScheduleMultiSlotCommitResult
{
    public long WorkOrderId { get; init; }
    public long AuditEventId { get; init; }
    public int NewWorkOrderScheduleRevision { get; init; }
    public int PinnedSlotCount { get; init; }
    public IReadOnlyList<long> AffectedWorkOrderIds { get; init; } = [];
    public DateTime? CommittedStart { get; init; }
    public DateTime? CommittedCompletion { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<MachineScheduleAdvancedWorkOrderPreview> AffectedWorkOrders { get; init; } = [];
    public string Message { get; init; } = string.Empty;
}
