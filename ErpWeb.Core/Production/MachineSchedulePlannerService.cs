using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Planning;
using ErpWeb.Core.Settings;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using Microsoft.EntityFrameworkCore;
using System.Data;

namespace ErpWeb.Core.Production;

public sealed class MachineSchedulePlannerQuery
{
    public DateTime WindowStart { get; set; }
    public DateTime WindowEnd { get; set; }
    public string? WorkCentreCode { get; set; }
    public string? MachineCode { get; set; }
    public string? OperationCode { get; set; }
    public string? WorkOrderNo { get; set; }
    public string? ProductCode { get; set; }
    public string? WorkOrderStatus { get; set; }
    public string? SearchText { get; set; }
    public string? Priority { get; set; }
    public bool LateOnly { get; set; }
    public bool ShowIdleMachines { get; set; }
}

public enum MachineSchedulePlannerLookupKind
{
    WorkCentre,
    Machine,
    Process,
    WorkOrder,
    Product
}

public sealed class MachineSchedulePlannerLookupQuery
{
    public MachineSchedulePlannerLookupKind Kind { get; init; }
    public string? SearchText { get; init; }
    public int Skip { get; init; }
    public int Take { get; init; }
}

public sealed class MachineSchedulePlannerLookupOption
{
    public string Key { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string DisplayText => string.IsNullOrWhiteSpace(Description)
        ? Key
        : $"{Key} · {Description}";
}

public sealed class MachineSchedulePlannerLookupPage
{
    public IReadOnlyList<MachineSchedulePlannerLookupOption> Items { get; init; } = [];
    public int TotalCount { get; init; }
}

public sealed class MachineSchedulePlannerInterval
{
    public DateTime Start { get; init; }
    public DateTime End { get; init; }
}

public static class MachineSchedulePlannerCalendarBandKind
{
    public const string WorkingShift = "WORKING_SHIFT";
    public const string ShiftBreak = "SHIFT_BREAK";
    public const string OffDay = "OFF_DAY";
    public const string PublicHoliday = "PUBLIC_HOLIDAY";
    public const string Preventive = "PREVENTIVE";
    public const string Breakdown = "BREAKDOWN";
    public const string Repair = "REPAIR";
    public const string Service = "SERVICE";
}

public sealed class MachineSchedulePlannerCalendarBand
{
    public DateTime Start { get; init; }
    public DateTime End { get; init; }
    public string BandKind { get; init; } = string.Empty;
    public bool IsProductive { get; init; }
    public bool IsHardUnavailable { get; init; }
    public string? HolidayName { get; init; }
    public string? ShiftGroupCode { get; init; }
    public string? ShiftCode { get; init; }
    public string? ShiftDescription { get; init; }
    public string? ReasonCode { get; init; }
    public string? Description { get; init; }
}

public sealed class MachineSchedulePlannerResource
{
    public string MachineCode { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string? MachineDescription { get; init; }
    public IReadOnlyList<MachineSchedulePlannerInterval> UsableIntervals { get; init; } = [];
    public IReadOnlyList<MachineSchedulePlannerInterval> MaintenanceIntervals { get; init; } = [];
    public IReadOnlyList<MachineSchedulePlannerCalendarBand> CalendarBands { get; init; } = [];
}

public sealed class MachineSchedulePlannerJob
{
    public long WorkOrderId { get; init; }
    public string WorkOrderNo { get; init; } = string.Empty;
    public string ProductCode { get; init; } = string.Empty;
    public string? ProductDescription { get; init; }
    public string WorkOrderStatus { get; init; } = string.Empty;
    public string SchedulingDirection { get; init; } = ProductionSchedulingDirections.Forward;
    public int ScheduleRevision { get; init; }
    public byte[] WorkOrderRowVersion { get; init; } = [];
    public long OperationId { get; init; }
    public int StageSequence { get; init; }
    public int ProcessSequence { get; init; }
    public string WorkCentreCode { get; init; } = string.Empty;
    public string? WorkCentreDescription { get; init; }
    public string OperationCode { get; init; } = string.Empty;
    public string? OperationDescription { get; init; }
    public string MachineCode { get; init; } = string.Empty;
    public string? MachineDescription { get; init; }
    public long WorkOrderMachineId { get; init; }
    public int MachineScheduleRevision { get; init; }
    public byte[] MachineRowVersion { get; init; } = [];
    public DateTime PlannedStart { get; init; }
    public DateTime PlannedCompletion { get; init; }
    public decimal PlannedQuantity { get; init; }
    public string? OutputUom { get; init; }
    public decimal SetupSeconds { get; init; }
    public decimal ConversionSeconds { get; init; }
    public decimal QueueSeconds { get; init; }
    public decimal PlannedRunMinutes { get; init; }
    public decimal ProductiveDurationMinutes { get; set; }

    /// <summary>Work Order header planned start projected by the main board query.</summary>
    public DateTime WorkOrderPlannedStart { get; init; }

    /// <summary>
    /// Work Order header planned completion projected by the main board query. This is the
    /// schedule-alignment anchor; it is intentionally not the operation completion.
    /// </summary>
    public DateTime WorkOrderPlannedCompletion { get; init; }

    public bool IsLocked { get; set; }
    public string? LockReason { get; set; }
    public string ExecutionStatus { get; set; } = "NOT STARTED";

    // Demand context is populated after the bounded board query has materialized. These members
    // must remain mutable because they are enriched in memory from a batched DR lookup.
    public long? DeliveryRequestId { get; set; }
    public string? DeliveryRequestNo { get; set; }
    public string? DeliveryRequestStatus { get; set; }
    public DateTime? RequiredDate { get; set; }
    public string? Priority { get; set; }
    public string? ProjectCode { get; set; }
    public string? WarehouseCode { get; set; }
    public bool DemandAllocationIsActive { get; set; }

    public bool HasActiveDemandContext => DemandAllocationIsActive
        && DeliveryRequestStatus is MachineSchedulePlannerDemandStatuses.Released
            or MachineSchedulePlannerDemandStatuses.InProduction;

    public bool IsLateToRequiredDate => !HasUnscheduledRemaining
        && HasActiveDemandContext
        && RequiredDate.HasValue
        && WorkOrderPlannedCompletion.Date > RequiredDate.Value.Date;

    public int LateDays => IsLateToRequiredDate
        ? (WorkOrderPlannedCompletion.Date - RequiredDate.Value.Date).Days
        : 0;

    public bool IsBackwardScheduled =>
        string.Equals(SchedulingDirection, ProductionSchedulingDirections.Backward, StringComparison.OrdinalIgnoreCase);

    public decimal RemainingQuantity { get; init; }
    public decimal FuturePlannedQty { get; set; }
    public bool NeedsRemainingReplan { get; set; }

    public bool HasSegmentData { get; set; }
    public bool HasPinnedSlots { get; set; }
    public bool HasActiveHold { get; set; }
    public string? ActiveHoldType { get; set; }
    public DateTime? ResumeNotBefore { get; set; }

    /// <summary>
    /// True when an active open-ended hold intentionally leaves remaining quantity unscheduled.
    /// No completion date is invented for this state.
    /// </summary>
    public bool HasUnscheduledRemaining { get; set; }

    /// <summary>Null when the completion is genuinely unknown (held, unscheduled remaining).</summary>
    public DateTime? ForecastCompletionDate { get; set; }

    /// <summary>HELD_UNSCHEDULED | HELD | null.</summary>
    public string? ScheduleAttention { get; set; }
}

/// <summary>
/// Detailed planning segment shown to the planner alongside the operation-level job summary.
/// </summary>
public sealed class MachineSchedulePlannerSegment
{
    public long SegmentId { get; init; }
    public long WorkOrderId { get; init; }
    public string WorkOrderNo { get; init; } = string.Empty;
    public long OperationId { get; init; }
    public long WorkOrderMachineId { get; init; }
    public string MachineCode { get; init; } = string.Empty;
    public int SegmentSequence { get; init; }
    public string SegmentKind { get; init; } = string.Empty;
    public string SegmentStatus { get; init; } = string.Empty;
    public string PinPolicy { get; init; } = ProductionMachineSchedulePinPolicies.Auto;
    public Guid? PinSlotKey { get; init; }
    public DateTime? RequestedWindowStart { get; init; }
    public DateTime? RequestedWindowEnd { get; init; }
    public bool IsPinned => ProductionMachineSchedulePinPolicies.IsUserWindow(PinPolicy);
    public decimal PlannedOutputQty { get; init; }
    public string? OutputUom { get; init; }
    public decimal Cycles { get; init; }
    public decimal RunMinutes { get; init; }
    public decimal SetupSeconds { get; init; }
    public decimal ConversionSeconds { get; init; }
    public DateTime Start { get; init; }
    public DateTime Completion { get; init; }
    public string? Reason { get; init; }
    public byte[] RowVersion { get; init; } = [];

    public string Label => SegmentKind switch
    {
        ProductionMachineScheduleSegmentKinds.UrgentInsert => "URGENT",
        ProductionMachineScheduleSegmentKinds.Resume => "Resume",
        ProductionMachineScheduleSegmentKinds.HoldResume => "Hold resume",
        ProductionMachineScheduleSegmentKinds.MaintenanceResume => "Maintenance resume",
        ProductionMachineScheduleSegmentKinds.ManualSplit => SegmentSequence <= 1 ? "Part 1" : $"Part {SegmentSequence}",
        ProductionMachineScheduleSegmentKinds.RemainingReplan => "Remaining",
        _ => SegmentSequence <= 1 ? string.Empty : $"Part {SegmentSequence}"
    };
}

/// <summary>
/// Active demand context uses the DR header lifecycle only as a planner-attention gate.
/// It is never interpreted as a customer-fulfilment fact.
/// </summary>
public static class MachineSchedulePlannerDemandStatuses
{
    public const string Released = "RELEASED";
    public const string InProduction = "IN_PRODUCTION";
}

public sealed class MachineSchedulePlannerAppointment
{
    public string Id { get; init; } = string.Empty;
    public string Subject { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Location { get; init; } = string.Empty;
    public DateTime Start { get; init; }
    public DateTime End { get; init; }
    public string ResourceId { get; init; } = string.Empty;
    public int LabelId { get; init; }
    public bool IsMaintenance { get; init; }
    public bool IsExternalCapacity { get; init; }

    public long? WorkOrderId { get; init; }
    public long? OperationId { get; init; }
    public long? WorkOrderMachineId { get; init; }
    public long? SegmentId { get; init; }
    public string? WorkOrderNo { get; init; }
    public string? MachineCode { get; init; }
    public string? SegmentKind { get; init; }
    public string PinPolicy { get; init; } = ProductionMachineSchedulePinPolicies.Auto;
    public Guid? PinSlotKey { get; init; }
    public DateTime? RequestedWindowStart { get; init; }
    public DateTime? RequestedWindowEnd { get; init; }
    public bool IsPinned => ProductionMachineSchedulePinPolicies.IsUserWindow(PinPolicy);
    public decimal? PlannedOutputQty { get; init; }
    public string? OutputUom { get; init; }
    public bool IsLocked { get; init; }
    public bool IsLate { get; init; }
    public bool IsDraft { get; init; }
    public bool IsConflict { get; init; }
}

/// <summary>Frozen scheduler label IDs. Never reuse these numbers dynamically.</summary>
public static class MachineSchedulePlannerLabelIds
{
    public const int Scheduled = 1;
    public const int ExecutionLocked = 2;
    public const int PreventiveMaintenance = 3;
    public const int LateToRequiredDate = 4;
    public const int ReservedOtherBranch = 5;
    public const int ManualSplit = 6;
    public const int UrgentInsert = 7;
    public const int Resume = 8;
    public const int HoldResume = 9;
    public const int MaintenanceResume = 10;
    public const int RemainingReplan = 11;
}

public sealed class MachineSchedulePlannerBoard
{
    public DateTime WindowStart { get; init; }
    public DateTime WindowEnd { get; init; }
    public IReadOnlyList<MachineSchedulePlannerResource> Machines { get; init; } = [];
    public IReadOnlyList<MachineSchedulePlannerJob> Jobs { get; init; } = [];
    public IReadOnlyList<MachineSchedulePlannerSegment> Segments { get; init; } = [];
    public IReadOnlyList<MachineSchedulePlannerAppointment> Appointments { get; init; } = [];
    public IReadOnlyList<MachineScheduleDraftHiddenInterval> HiddenOccupiedIntervals { get; init; } = [];
    public string BoardFingerprint { get; init; } = string.Empty;
    public int LockedJobCount { get; init; }
    public int UnverifiedJobCount { get; init; }
    public int UnscheduledRemainingWorkOrderCount { get; init; }
    public int LateWorkOrderCount { get; init; }
    public int DueThisWindowWorkOrderCount { get; init; }
    public int VisibleMaintenanceMachineCount { get; init; }
    public int ExternalCapacityMachineCount { get; init; }
    public bool AttentionCountsArePartial { get; init; }
    public bool ShowIdleMachines { get; init; }
    public bool HasMoreJobsThanLimit { get; init; }
    public bool HasMoreIdleMachinesThanLimit { get; init; }
    public MachineSchedulePlannerReadiness Readiness { get; init; } = new();

    /// <summary>
    /// True when readiness reports a machine-capacity integrity finding. This is a human-facing
    /// gate only; raw codes stay in diagnostics.
    /// </summary>
    public bool NeedsCapacityAttention => !Readiness.AllocationSchemaReady
        || Readiness.UnverifiedActiveAllocations > 0
        || Readiness.StaleAllocations > 0
        || Readiness.UnexplainedActiveMachineOverlaps > 0;
}

public sealed class MachineSchedulePlannerWorkOrderWindow
{
    public long WorkOrderId { get; init; }
    public string WorkOrderNo { get; init; } = string.Empty;
    public string WorkOrderStatus { get; init; } = string.Empty;
    public DateTime? EarliestMachineStart { get; init; }
    public DateTime? LatestMachineCompletion { get; init; }
    public DateTime WorkOrderPlannedStart { get; init; }
    public DateTime WorkOrderPlannedCompletion { get; init; }

    public bool IsMachineScheduled => EarliestMachineStart.HasValue && LatestMachineCompletion.HasValue;

    /// <summary>Machine time is preferred; the WO header is only a fallback.</summary>
    public DateTime? AnchorStart => EarliestMachineStart ?? (WorkOrderPlannedStart == default ? null : WorkOrderPlannedStart);

    public DateTime? AnchorCompletion => LatestMachineCompletion ?? (WorkOrderPlannedCompletion == default ? null : WorkOrderPlannedCompletion);
}

public sealed class MachineSchedulePlannerReadiness
{
    public bool IsWriteReady { get; init; }
    public bool WriteSettingEnabled { get; init; }
    /// <summary>Independent switch for segment-aware advanced actions; simple moves stay available.</summary>
    public bool SegmentWriteSettingEnabled { get; init; }
    public bool MoveRemainingEnabled { get; init; }
    public bool AllocationSchemaReady { get; init; }
    /// <summary>Independent schema gate for durable USER_WINDOW multi-slot pinned planning.</summary>
    public bool PinSchemaReady { get; init; }
    public bool ActiveAllocationBackfillComplete { get; init; }
    public int UnverifiedActiveAllocations { get; init; }
    public int UnexplainedActiveMachineOverlaps { get; init; }
    public int StaleAllocations { get; init; }
    public bool CalendarAndReleaseEvidenceVerified { get; init; }
    public DateTime? EvidenceVerifiedAtUtc { get; init; }
    public bool BackwardSchedulingWriteSupported { get; init; }
    public IReadOnlyList<string> BlockingReasons { get; init; } = [];
}

public sealed class MachineSchedulePlannerEvidenceRefreshResult
{
    public bool EvidenceRecorded { get; init; }
    public bool WriteSettingEnabled { get; init; }
    public DateTime? VerifiedAtUtc { get; init; }
    public string Message { get; init; } = string.Empty;
    public IReadOnlyList<string> BlockingReasons { get; init; } = [];
}

public interface IMachineSchedulePlannerService
{
    Task<IvMasterOperationResult<MachineSchedulePlannerBoard>> GetBoardAsync(
        MachineSchedulePlannerQuery query,
        CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<MachineSchedulePlannerLookupPage>> GetFilterLookupAsync(
        MachineSchedulePlannerLookupQuery query,
        CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<MachineSchedulePlannerWorkOrderWindow>> GetWorkOrderMachineScheduleWindowAsync(
        string workOrderNo,
        CancellationToken cancellationToken = default);
}

public interface IMachineSchedulePlannerReadinessService
{
    Task<MachineSchedulePlannerReadiness> GetReadinessAsync(CancellationToken cancellationToken = default);

    Task<IvMasterOperationResult<MachineSchedulePlannerEvidenceRefreshResult>> RefreshEvidenceAsync(
        CancellationToken cancellationToken = default);
}

public sealed class MachineSchedulePlannerReadinessService : IMachineSchedulePlannerReadinessService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _access;
    private readonly IAppSettingService _settings;

    public MachineSchedulePlannerReadinessService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService access,
        IAppSettingService settings)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _access = access;
        _settings = settings;
    }

    public async Task<MachineSchedulePlannerReadiness> GetReadinessAsync(CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null || !await _access.CanAsync(
                MenuCodes.PlanningMachineSchedulePlanner, PermissionCodes.Access, cancellationToken))
        {
            return new MachineSchedulePlannerReadiness
            {
                BlockingReasons = ["A permitted company and branch scope is required."]
            };
        }

        var enabled = await _settings.GetFlagAsync(
            AppSettingModules.Planning,
            AppSettingCatalogue.PlanningKeys.MachineSchedulePlannerWriteEnabled,
            cancellationToken);
        var segmentEnabled = await _settings.GetFlagAsync(
            AppSettingModules.Planning,
            AppSettingCatalogue.PlanningKeys.MachineScheduleSegmentWriteEnabled,
            cancellationToken);
        var moveRemainingEnabled = await _settings.GetFlagAsync(AppSettingModules.Planning,
            AppSettingCatalogue.PlanningKeys.MachineScheduleMoveRemainingEnabled, cancellationToken);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var schemaReady = await IsAllocationSchemaReadyAsync(db, cancellationToken);
        var reasons = new List<string>();
        if (!enabled)
            reasons.Add("WRITE_SETTING_DISABLED: Planner writes are disabled by the company setting.");
        if (!schemaReady)
            reasons.Add("ALLOCATION_SCHEMA_NOT_READY: Machine allocation schema, check constraint, or required indexes are not ready.");

        // Work orders are branch-scoped, but the machine calendar and physical allocation key are
        // company + machine code. Readiness therefore covers active loads from every branch.
        var activeMachines = db.ProductionWorkOrderMachines.AsNoTracking().EffectiveSchedulingMachines()
            .Where(m => m.Operation != null
                && m.Operation.WorkOrder != null
                && m.Operation.WorkOrder.CompanyCode == scope.CompanyCode
                && (m.Operation.WorkOrder.Status == ProductionWorkOrderStatuses.Released
                    || m.Operation.WorkOrder.Status == ProductionWorkOrderStatuses.InProgress)
                && (m.Operation.RemainingScheduleMachineId != null
                    || (m.SetupSeconds + m.ConversionSeconds + m.QueueSeconds + (m.PlannedRunMinutes * 60m)) > 0m));

        if (!schemaReady)
        {
            var unverified = await activeMachines.CountAsync(cancellationToken);
            reasons.Add("ALLOCATION_BACKFILL_UNVERIFIED: Existing active machine schedules have not completed the allocation backfill preflight.");
            reasons.Add("CALENDAR_RELEASE_EVIDENCE_MISSING: Calendar freshness and release-gate evidence have not been confirmed; writes remain fail-closed.");
            return new MachineSchedulePlannerReadiness
            {
                WriteSettingEnabled = enabled,
                SegmentWriteSettingEnabled = segmentEnabled,
                AllocationSchemaReady = false,
                ActiveAllocationBackfillComplete = false,
                UnverifiedActiveAllocations = unverified,
                CalendarAndReleaseEvidenceVerified = false,
                BackwardSchedulingWriteSupported = false,
                BlockingReasons = reasons
            };
        }

        var missing = await activeMachines.CountAsync(m =>
            !db.ProductionMachineScheduleAllocations.Any(a =>
                a.CompanyCode == scope.CompanyCode
                && a.WorkOrderId == m.Operation!.WorkOrder!.Uid
                && a.WorkOrderOperationId == m.OperationId
                && a.WorkOrderMachineId == m.Uid
                && a.ScheduleRevision == m.ScheduleRevision), cancellationToken);

        var orphaned = await db.ProductionMachineScheduleAllocations.AsNoTracking()
            .Where(a => a.CompanyCode == scope.CompanyCode
                && db.ProductionWorkOrders.Any(w => w.Uid == a.WorkOrderId
                    && w.CompanyCode == scope.CompanyCode
                    && (w.Status == ProductionWorkOrderStatuses.Released
                        || w.Status == ProductionWorkOrderStatuses.InProgress))
                && !db.ProductionWorkOrderMachines.Any(m => m.Uid == a.WorkOrderMachineId))
            .CountAsync(cancellationToken);
        var stale = orphaned + await db.ProductionMachineScheduleAllocations.AsNoTracking()
            .Where(a => a.CompanyCode == scope.CompanyCode
                && db.ProductionWorkOrders.Any(w => w.Uid == a.WorkOrderId
                    && w.CompanyCode == scope.CompanyCode
                    && (w.Status == ProductionWorkOrderStatuses.Released
                        || w.Status == ProductionWorkOrderStatuses.InProgress)))
            .Join(db.ProductionWorkOrderMachines.AsNoTracking(),
                a => a.WorkOrderMachineId,
                m => m.Uid,
                (a, m) => new { Allocation = a, Machine = m })
            .CountAsync(x => x.Allocation.ScheduleRevision != x.Machine.ScheduleRevision
                || x.Machine.Operation == null
                    || x.Machine.Operation.WorkOrder == null
                    || (x.Machine.Operation.RemainingScheduleMachineId == null
                        ? !x.Machine.IsSelected : x.Machine.Operation.RemainingScheduleMachineId != x.Machine.Uid)
                    || x.Allocation.WorkOrderOperationId != x.Machine.OperationId
                    || x.Allocation.WorkOrderId != x.Machine.Operation.WorkOrder.Uid
                    || x.Allocation.BranchCode != x.Machine.Operation.WorkOrder.BranchCode
                    || x.Allocation.MachineCode != x.Machine.MachineCode
                    || x.Machine.Operation.WorkOrder.CompanyCode != scope.CompanyCode
                    || x.Allocation.ScheduleSourceHash == null
                    || x.Machine.ScheduleSourceHash == null
                    || x.Allocation.ScheduleSourceHash != x.Machine.ScheduleSourceHash, cancellationToken);

        var overlaps = await CountActiveOverlapsAsync(db, scope.CompanyCode, cancellationToken);
        if (missing > 0)
            reasons.Add($"ALLOCATION_BACKFILL_INCOMPLETE: {missing} active machine operation(s) have no verified current allocation fragments.");
        if (stale > 0)
            reasons.Add($"ALLOCATION_PROVENANCE_STALE: {stale} current allocation fragment(s) do not match their saved calendar provenance.");
        if (overlaps > 0)
            reasons.Add($"ACTIVE_MACHINE_OVERLAP: {overlaps} unexplained active machine allocation overlap(s) require review.");

        var evidence = await db.ProductionMachineScheduleReadinessEvidence.AsNoTracking()
            .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode, cancellationToken);
        var evidenceCurrent = false;
        if (missing == 0 && stale == 0 && overlaps == 0)
        {
            var currentCalendarFingerprint = await MachineScheduleReadinessEvidenceFingerprint
                .ComputeCalendarSourceAsync(db, scope.CompanyCode, cancellationToken);
            evidenceCurrent = evidence is not null
                && evidence.SchemaContractVersion == MachineScheduleReadinessEvidenceFingerprint.SchemaContractVersion
                && evidence.ReleaseContractVersion == MachineScheduleReadinessEvidenceFingerprint.ReleaseContractVersion
                && string.Equals(evidence.CalendarSourceFingerprint, currentCalendarFingerprint, StringComparison.Ordinal);
        }
        if (!evidenceCurrent)
            reasons.Add("CALENDAR_RELEASE_EVIDENCE_MISSING: Run the authorized readiness preflight after calendar and release checks pass.");

        var pinSchemaReady = await IsPinSchemaReadyAsync(db, cancellationToken);
        return new MachineSchedulePlannerReadiness
        {
            IsWriteReady = enabled && schemaReady && missing == 0 && stale == 0 && overlaps == 0 && evidenceCurrent,
            WriteSettingEnabled = enabled,
            SegmentWriteSettingEnabled = segmentEnabled,
            MoveRemainingEnabled = moveRemainingEnabled,
            AllocationSchemaReady = true,
            PinSchemaReady = pinSchemaReady,
            ActiveAllocationBackfillComplete = missing == 0,
            UnverifiedActiveAllocations = missing,
            UnexplainedActiveMachineOverlaps = overlaps,
            StaleAllocations = stale,
            CalendarAndReleaseEvidenceVerified = evidenceCurrent,
            EvidenceVerifiedAtUtc = evidenceCurrent ? evidence!.VerifiedAtUtc : null,
            BackwardSchedulingWriteSupported = false,
            BlockingReasons = reasons
        };
    }

    public async Task<IvMasterOperationResult<MachineSchedulePlannerEvidenceRefreshResult>> RefreshEvidenceAsync(
        CancellationToken cancellationToken = default)
    {
        var scope = _tenant.TryBranchScope();
        if (scope is null)
            return IvMasterOperationResult<MachineSchedulePlannerEvidenceRefreshResult>.Fail(
                IvMasterErrorCode.InvalidScope, "A company and branch scope is required.");
        if (!await _access.CanAsync(MenuCodes.PlanningMachineSchedulePlanner, PermissionCodes.Access, cancellationToken)
            || !await _access.CanAsync(MenuCodes.AdminSettings, PermissionCodes.Edit, cancellationToken))
        {
            return IvMasterOperationResult<MachineSchedulePlannerEvidenceRefreshResult>.Fail(
                IvMasterErrorCode.AccessDenied, "Planner access and Admin Settings edit access are required to certify readiness.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await IsAllocationSchemaReadyAsync(db, cancellationToken))
        {
            return IvMasterOperationResult<MachineSchedulePlannerEvidenceRefreshResult>.Ok(new()
            {
                Message = "Readiness evidence was not recorded because the planner schema is not installed.",
                BlockingReasons = ["ALLOCATION_SCHEMA_NOT_READY: Apply scripts/create-machine-schedule-planner.sql first."]
            });
        }

        var machineCodes = await db.ProductionWorkOrderMachines.AsNoTracking().EffectiveSchedulingMachines()
            .Where(m => m.Operation != null
                && m.Operation.WorkOrder != null
                && m.Operation.WorkOrder.CompanyCode == scope.CompanyCode
                && (m.Operation.WorkOrder.Status == ProductionWorkOrderStatuses.Released
                    || m.Operation.WorkOrder.Status == ProductionWorkOrderStatuses.InProgress))
            .Select(m => m.MachineCode)
            .Distinct()
            .ToListAsync(cancellationToken);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // This matches the writer lock order. The exclusive scheduling-source lock freezes
            // calendar changes, Release, reschedule, and backfill while the evidence is refreshed.
            await ProductionMachineScheduleLock.AcquireManyAsync(
                db, scope.CompanyCode, machineCodes, cancellationToken);
            await WorkOrderSchedulingLock.AcquireAsync(
                db, scope.CompanyCode, exclusive: true, cancellationToken);

            // Recheck all allocation and overlap invariants after acquiring the lock. The only
            // ignored blockers are the disabled feature flag and this certificate being absent or
            // stale; neither is allowed to hide a data-integrity finding.
            var current = await GetReadinessAsync(cancellationToken);
            var blockers = current.BlockingReasons
                .Where(x => !x.StartsWith("WRITE_SETTING_DISABLED:", StringComparison.Ordinal)
                    && !x.StartsWith("CALENDAR_RELEASE_EVIDENCE_MISSING:", StringComparison.Ordinal))
                .ToList();
            if (!current.AllocationSchemaReady
                || !current.ActiveAllocationBackfillComplete
                || current.UnverifiedActiveAllocations != 0
                || current.StaleAllocations != 0
                || current.UnexplainedActiveMachineOverlaps != 0
                || blockers.Count > 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return IvMasterOperationResult<MachineSchedulePlannerEvidenceRefreshResult>.Ok(new()
                {
                    Message = "Readiness evidence was not recorded. Resolve the listed allocation, provenance, and overlap findings, then run the preflight again.",
                    BlockingReasons = blockers
                });
            }

            var fingerprint = await MachineScheduleReadinessEvidenceFingerprint
                .ComputeCalendarSourceAsync(db, scope.CompanyCode, cancellationToken);
            var evidence = await db.ProductionMachineScheduleReadinessEvidence
                .SingleOrDefaultAsync(x => x.CompanyCode == scope.CompanyCode, cancellationToken);
            var verifiedAt = DateTime.UtcNow;
            var actor = string.IsNullOrWhiteSpace(scope.UserId) ? "SYSTEM" : scope.UserId.Trim();
            if (actor.Length > 10)
                actor = actor[..10];

            if (evidence is null)
            {
                db.ProductionMachineScheduleReadinessEvidence.Add(new ProductionMachineScheduleReadinessEvidence
                {
                    CompanyCode = scope.CompanyCode,
                    CalendarSourceFingerprint = fingerprint,
                    SchemaContractVersion = MachineScheduleReadinessEvidenceFingerprint.SchemaContractVersion,
                    ReleaseContractVersion = MachineScheduleReadinessEvidenceFingerprint.ReleaseContractVersion,
                    VerifiedAtUtc = verifiedAt,
                    VerifiedBy = actor
                });
            }
            else
            {
                evidence.CalendarSourceFingerprint = fingerprint;
                evidence.SchemaContractVersion = MachineScheduleReadinessEvidenceFingerprint.SchemaContractVersion;
                evidence.ReleaseContractVersion = MachineScheduleReadinessEvidenceFingerprint.ReleaseContractVersion;
                evidence.VerifiedAtUtc = verifiedAt;
                evidence.VerifiedBy = actor;
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            var settingEnabled = await _settings.GetFlagAsync(
                AppSettingModules.Planning,
                AppSettingCatalogue.PlanningKeys.MachineSchedulePlannerWriteEnabled,
                cancellationToken);
            return IvMasterOperationResult<MachineSchedulePlannerEvidenceRefreshResult>.Ok(new()
            {
                EvidenceRecorded = true,
                WriteSettingEnabled = settingEnabled,
                VerifiedAtUtc = verifiedAt,
                Message = settingEnabled
                    ? "Readiness evidence is recorded. Reload the planner to confirm the runtime checks."
                    : "Readiness evidence is recorded. The planner remains View Only until an Admin Settings editor enables the company write setting."
            });
        }
        catch (ProductionMachineScheduleLockException ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<MachineSchedulePlannerEvidenceRefreshResult>.Fail(
                IvMasterErrorCode.Concurrency, ex.Message);
        }
        catch (WorkOrderSchedulingLockException ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            return IvMasterOperationResult<MachineSchedulePlannerEvidenceRefreshResult>.Fail(
                IvMasterErrorCode.Concurrency, ex.Message);
        }
    }

    internal static async Task<bool> IsAllocationSchemaReadyAsync(AppDbContext db, CancellationToken ct)
    {
        if (!string.Equals(db.Database.ProviderName, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal))
            return false;

        var connection = db.Database.GetDbConnection();
        var wasClosed = connection.State != ConnectionState.Open;
        if (wasClosed)
            await connection.OpenAsync(ct);

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT CASE WHEN OBJECT_ID(N'dbo.PrMachineScheduleAllocation', N'U') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrWorkOrder', N'ScheduleRevision') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrWorkOrderMachine', N'ScheduleRevision') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'CompanyCode') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'BranchCode') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'MachineCode') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'WorkOrderID') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'WorkOrderOperationID') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'WorkOrderMachineID') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'ScheduleRevision') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'FragmentNo') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'StartDateTime') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'EndDateTime') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'ScheduleSourceHash') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'CreatedDate') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'CreatedBy') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocation', N'RowVersion') IS NOT NULL
    AND OBJECT_ID(N'dbo.PrMachineScheduleReadinessEvidence', N'U') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleReadinessEvidence', N'CalendarSourceFingerprint') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleReadinessEvidence', N'SchemaContractVersion') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleReadinessEvidence', N'ReleaseContractVersion') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleReadinessEvidence', N'VerifiedAtUtc') IS NOT NULL
    AND EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.PrMachineScheduleAllocation')
                AND name = N'IX_PrMachineScheduleAllocation_Machine_Start_End')
    AND EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.PrMachineScheduleAllocation')
                AND name = N'UQ_PrMachineScheduleAllocation_Machine_Revision_Fragment')
    AND EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.PrMachineScheduleAllocation')
                AND name = N'CK_PrMachineScheduleAllocation_PositiveInterval')
    AND OBJECT_ID(N'dbo.PrMachineScheduleSegment', N'U') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'SegmentSetID') IS NOT NULL
    AND OBJECT_ID(N'dbo.PrMachineScheduleSegmentSet', N'U') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleSegmentSet', N'WorkOrderMachineID') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleSegmentSet', N'Mode') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleSegmentSet', N'PlanningState') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleSegmentSet', N'IsCurrent') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleSegmentSet', N'PlannedQtyBasis') IS NOT NULL
    AND EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegmentSet')
                AND name = N'UX_PrMachineScheduleSegmentSet_OneCurrent')
    AND OBJECT_ID(N'dbo.PrMachineScheduleAllocationSegment', N'U') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocationSegment', N'AllocationID') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleAllocationSegment', N'SegmentID') IS NOT NULL
    AND EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.PrMachineScheduleAllocationSegment')
                AND name = N'UX_PrMachineScheduleAllocationSegment_Allocation')
THEN 1 ELSE 0 END;";
            var value = await command.ExecuteScalarAsync(ct);
            return Convert.ToInt32(value) == 1;
        }
        finally
        {
            if (wasClosed)
                await connection.CloseAsync();
        }
    }

    internal static async Task<bool> IsPinSchemaReadyAsync(AppDbContext db, CancellationToken ct)
    {
        if (!string.Equals(db.Database.ProviderName, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal))
            return false;

        var connection = db.Database.GetDbConnection();
        var wasClosed = connection.State != ConnectionState.Open;
        if (wasClosed)
            await connection.OpenAsync(ct);

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT CASE WHEN OBJECT_ID(N'dbo.PrMachineScheduleSegment', N'U') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'SegmentSetID') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'PinPolicy') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'PinSlotKey') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'RequestedWindowStartDateTime') IS NOT NULL
    AND COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'RequestedWindowEndDateTime') IS NOT NULL
    AND EXISTS (SELECT 1 FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
                  AND name = N'CK_PrMachineScheduleSegment_PinPolicy')
    AND EXISTS (SELECT 1 FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
                  AND name = N'CK_PrMachineScheduleSegment_PinConsistency')
    AND EXISTS (SELECT 1 FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
                  AND name = N'UX_PrMachineScheduleSegment_Set_PinSlotKey'
                  AND is_unique = 1)
THEN 1 ELSE 0 END;";
            var value = await command.ExecuteScalarAsync(ct);
            return Convert.ToInt32(value) == 1;
        }
        finally
        {
            if (wasClosed)
                await connection.CloseAsync();
        }
    }

    // Machine capacity is company-wide; BranchCode must not hide an allocation on the same machine.
    private static async Task<int> CountActiveOverlapsAsync(AppDbContext db, string companyCode, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var wasClosed = connection.State != ConnectionState.Open;
        if (wasClosed)
            await connection.OpenAsync(ct);

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT COUNT_BIG(*)
FROM dbo.PrMachineScheduleAllocation a
JOIN dbo.PrMachineScheduleAllocation b
  ON b.CompanyCode = a.CompanyCode AND b.MachineCode = a.MachineCode AND b.UID > a.UID
 AND a.StartDateTime < b.EndDateTime AND a.EndDateTime > b.StartDateTime
JOIN dbo.PrWorkOrderMachine ma ON ma.UID = a.WorkOrderMachineID AND ma.ScheduleRevision = a.ScheduleRevision
JOIN dbo.PrWorkOrderMachine mb ON mb.UID = b.WorkOrderMachineID AND mb.ScheduleRevision = b.ScheduleRevision
JOIN dbo.PrWorkOrder wa ON wa.UID = a.WorkOrderID AND wa.Status IN (N'RELEASED', N'IN_PROGRESS')
JOIN dbo.PrWorkOrder wb ON wb.UID = b.WorkOrderID AND wb.Status IN (N'RELEASED', N'IN_PROGRESS')
WHERE a.CompanyCode = @companyCode AND b.CompanyCode = @companyCode;";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@companyCode";
            parameter.Value = companyCode;
            command.Parameters.Add(parameter);
            var value = await command.ExecuteScalarAsync(ct);
            return value is null or DBNull ? 0 : checked((int)Convert.ToInt64(value));
        }
        finally
        {
            if (wasClosed)
                await connection.CloseAsync();
        }
    }
}

public sealed class MachineSchedulePlannerService : IMachineSchedulePlannerService
{
    private const int MaxWindowDays = 31;
    private const int MaxBoardJobs = 3000;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IInventoryTenantContext _tenant;
    private readonly IAccessRightService _access;
    private readonly IMachineSchedulePlannerReadinessService _readiness;

    public MachineSchedulePlannerService(
        IDbContextFactory<AppDbContext> dbFactory,
        IInventoryTenantContext tenant,
        IAccessRightService access,
        IMachineSchedulePlannerReadinessService readiness)
    {
        _dbFactory = dbFactory;
        _tenant = tenant;
        _access = access;
        _readiness = readiness;
    }

    public async Task<IvMasterOperationResult<MachineSchedulePlannerBoard>> GetBoardAsync(
        MachineSchedulePlannerQuery query,
        CancellationToken cancellationToken = default)
    {
        if (!await _access.CanAsync(MenuCodes.PlanningMachineSchedulePlanner, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<MachineSchedulePlannerBoard>.Fail(
                IvMasterErrorCode.AccessDenied, "Access denied.");

        var scope = _tenant.TryBranchScope();
        if (scope is null)
            return IvMasterOperationResult<MachineSchedulePlannerBoard>.Fail(
                IvMasterErrorCode.InvalidScope, "A company and branch scope is required.");

        query ??= new MachineSchedulePlannerQuery();
        var (windowStart, windowEnd) = NormalizeWindow(query.WindowStart, query.WindowEnd);
        var machineFilter = Normalize(query.MachineCode);
        var centreFilter = Normalize(query.WorkCentreCode);
        var operationFilter = Normalize(query.OperationCode);
        var workOrderFilter = Normalize(query.WorkOrderNo);
        var productFilter = Normalize(query.ProductCode);
        var statusFilter = Normalize(query.WorkOrderStatus);
        var priorityFilter = Normalize(query.Priority);
        var lateOnly = query.LateOnly;
        var showIdleMachines = query.ShowIdleMachines;
        var search = Normalize(query.SearchText);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var queryRows = db.ProductionWorkOrderOperations.AsNoTracking()
            .Where(o => o.WorkOrder != null
                && o.RouteStep != null
                && o.WorkOrder.CompanyCode == scope.CompanyCode
                && o.WorkOrder.BranchCode == scope.BranchCode
                && (o.WorkOrder.Status == ProductionWorkOrderStatuses.Released
                    || o.WorkOrder.Status == ProductionWorkOrderStatuses.InProgress)
                && o.Machines.Any(m => (o.RemainingScheduleMachineId == null ? m.IsSelected : m.Uid == o.RemainingScheduleMachineId)
                    && m.PlannedStartDateTime != null
                    && m.PlannedCompletionDateTime != null
                    && m.PlannedStartDateTime < windowEnd
                    && m.PlannedCompletionDateTime > windowStart));

        if (centreFilter is not null)
            queryRows = queryRows.Where(o => o.RouteStep!.WorkCentreCode == centreFilter);
        if (operationFilter is not null)
            queryRows = queryRows.Where(o => o.OperationCode == operationFilter);
        if (statusFilter is not null)
            queryRows = queryRows.Where(o => o.WorkOrder!.Status == statusFilter);
        if (machineFilter is not null)
            queryRows = queryRows.Where(o => o.Machines.Any(m => m.MachineCode == machineFilter
                && (o.RemainingScheduleMachineId == null ? m.IsSelected : m.Uid == o.RemainingScheduleMachineId)));
        if (workOrderFilter is not null)
            queryRows = queryRows.Where(o => o.WorkOrder!.WorkOrderNo == workOrderFilter);
        if (productFilter is not null)
            queryRows = queryRows.Where(o => o.WorkOrder!.ProductCode == productFilter);
        if (priorityFilter is not null)
            queryRows = queryRows.Where(o => o.WorkOrder!.DemandAllocations.Any(a =>
                a.IsActive
                && a.DeliveryRequest != null
                && (a.DeliveryRequest.Status == MachineSchedulePlannerDemandStatuses.Released
                    || a.DeliveryRequest.Status == MachineSchedulePlannerDemandStatuses.InProduction)
                && a.DeliveryRequest.Priority == priorityFilter));
        if (lateOnly)
        {
            // Schedule alignment, not fulfilment risk: WO header completion after the current DR
            // required date. Date-only comparison matches the read-model late rule.
            queryRows = queryRows.Where(o => o.WorkOrder!.DemandAllocations.Any(a =>
                a.IsActive
                && a.DeliveryRequest != null
                && (a.DeliveryRequest.Status == MachineSchedulePlannerDemandStatuses.Released
                    || a.DeliveryRequest.Status == MachineSchedulePlannerDemandStatuses.InProduction)
                && o.WorkOrder.PlannedCompletionDateTime.Date > a.DeliveryRequest.RequiredDate.Date));
        }
        if (search is not null)
        {
            queryRows = queryRows.Where(o => o.WorkOrder!.WorkOrderNo.Contains(search)
                || o.WorkOrder.ProductCode.Contains(search)
                || (o.RouteStep!.OutputItemCode != null && o.RouteStep.OutputItemCode.Contains(search))
                || o.OperationCode.Contains(search)
                || o.WorkOrder.DemandAllocations.Any(a =>
                    a.DeliveryRequest != null && a.DeliveryRequest.DeliveryRequestNo.Contains(search)));
        }

        // Explicit join instead of SelectMany over the navigation collection. The latter compiles to
        // CROSS APPLY, which SQLite cannot execute, and this shape is a plain INNER JOIN on both.
        var selected = from m in db.ProductionWorkOrderMachines.AsNoTracking().EffectiveSchedulingMachines()
            join o in queryRows on m.OperationId equals o.Uid
            where m.PlannedStartDateTime != null
                && m.PlannedCompletionDateTime != null
                && m.PlannedStartDateTime < windowEnd
                && m.PlannedCompletionDateTime > windowStart
            select new
            {
                Order = o.WorkOrder!,
                Step = o.RouteStep!,
                Operation = o,
                Machine = m
            };

        var jobs = await selected
            .OrderBy(x => x.Machine.MachineCode)
            .ThenBy(x => x.Machine.PlannedStartDateTime)
            .ThenBy(x => x.Order.WorkOrderNo)
            .Take(MaxBoardJobs + 1)
            .Select(x => new MachineSchedulePlannerJob
            {
                WorkOrderId = x.Order.Uid,
                WorkOrderNo = x.Order.WorkOrderNo,
                ProductCode = x.Order.ProductCode,
                ProductDescription = x.Order.ProductDescription,
                WorkOrderStatus = x.Order.Status,
                SchedulingDirection = x.Order.SchedulingDirection,
                ScheduleRevision = x.Order.ScheduleRevision,
                WorkOrderRowVersion = x.Order.RowVersion,
                WorkOrderPlannedStart = x.Order.PlannedStartDateTime,
                WorkOrderPlannedCompletion = x.Order.PlannedCompletionDateTime,
                OperationId = x.Operation.Uid,
                StageSequence = x.Step.StageSequence,
                ProcessSequence = x.Operation.ProcessSequence,
                WorkCentreCode = x.Step.WorkCentreCode,
                WorkCentreDescription = x.Step.WorkCentreDescription,
                OperationCode = x.Operation.OperationCode,
                OperationDescription = x.Operation.OperationDescription,
                MachineCode = x.Machine.MachineCode,
                MachineDescription = x.Machine.MachineDescription,
                WorkOrderMachineId = x.Machine.Uid,
                MachineScheduleRevision = x.Machine.ScheduleRevision,
                MachineRowVersion = x.Machine.RowVersion,
                PlannedStart = x.Machine.PlannedStartDateTime!.Value,
                PlannedCompletion = x.Machine.PlannedCompletionDateTime!.Value,
                PlannedQuantity = x.Operation.PlannedOutputQty,
                RemainingQuantity = x.Operation.RemainingQty,
                OutputUom = x.Operation.PlannedOutputUom ?? x.Step.OutputUom,
                SetupSeconds = x.Machine.SetupSeconds,
                ConversionSeconds = x.Machine.ConversionSeconds,
                QueueSeconds = x.Machine.QueueSeconds,
                PlannedRunMinutes = x.Machine.PlannedRunMinutes,
                ProductiveDurationMinutes = x.Machine.SetupSeconds / 60m
                    + x.Machine.ConversionSeconds / 60m
                    + x.Machine.QueueSeconds / 60m
                    + x.Machine.PlannedRunMinutes,
                IsLocked = x.Operation.ProcessedQty > 0m || x.Operation.GoodQty > 0m
                    || x.Operation.ScrapQty > 0m || x.Operation.RejectQty > 0m
                    || x.Operation.HoldQty > 0m || x.Operation.ReworkQty > 0m
                    || x.Operation.TransferredQty > 0m
            })
            .ToListAsync(cancellationToken);
        var hasMoreJobsThanLimit = jobs.Count > MaxBoardJobs;
        if (hasMoreJobsThanLimit)
            jobs = jobs.Take(MaxBoardJobs).ToList();

        // Demand context is advisory planner information. It is loaded from a bounded, batched
        // lookup after the board query so no per-job database query is issued.
        await EnrichDemandContextAsync(db, scope, jobs, cancellationToken);

        var operationIds = jobs.Select(x => x.OperationId).Distinct().ToList();
        var outputStates = new List<(long OperationId, string Status)>();
        foreach (var operationIdBatch in operationIds.Chunk(1000))
        {
            var batch = await db.ProductionOutputs.AsNoTracking()
                .Where(x => operationIdBatch.Contains(x.WorkOrderOperationId)
                    && ((x.Status == ProductionOutputStatuses.New && x.DeletedAtUtc == null)
                        || x.Status == ProductionOutputStatuses.Posted
                        || x.PostingId != null))
                .Select(x => new { x.WorkOrderOperationId, x.Status, x.PostingId })
                .ToListAsync(cancellationToken);
            outputStates.AddRange(batch.Select(x => (x.WorkOrderOperationId,
                x.PostingId is not null ? ProductionOutputStatuses.Posted : x.Status)));
        }

        var outputStatusesByOperation = outputStates
            .GroupBy(x => x.OperationId)
            .ToDictionary(
                x => x.Key,
                x => x.Select(row => row.Status).ToHashSet(StringComparer.OrdinalIgnoreCase));

        foreach (var job in jobs)
        {
            outputStatusesByOperation.TryGetValue(job.OperationId, out var outputStatuses);
            if (outputStatuses?.Contains(ProductionOutputStatuses.Posted) == true)
            {
                job.IsLocked = true;
                job.ExecutionStatus = "POSTED";
                job.LockReason = "Posted Daily Production is execution history and blocks rescheduling.";
            }
            else if (outputStatuses?.Contains(ProductionOutputStatuses.New) == true)
            {
                job.IsLocked = true;
                job.ExecutionStatus = "DRAFT EXISTS";
                job.LockReason = "A NEW Daily Production draft exists. Resolve it and recreate it after rescheduling.";
            }
            else if (job.IsLocked)
            {
                job.ExecutionStatus = "EXECUTION STARTED";
                job.LockReason = "Operation execution quantities show that production has started.";
            }
            else if (job.IsBackwardScheduled)
            {
                job.IsLocked = true;
                job.ExecutionStatus = "BACKWARD SCHEDULE";
                job.LockReason = "Backward-scheduled Work Orders remain read-only until their placement rules are proven.";
            }
        }

        var machineRows = new List<MachineMasterRow>();
        var hasMoreIdleMachinesThanLimit = false;
        if (showIdleMachines)
        {
            var idleQuery = db.PrMachines.AsNoTracking()
                .Where(x => x.CompCode == scope.CompanyCode && x.Active
                    && (x.BranchCode == null || x.BranchCode == scope.BranchCode));
            if (machineFilter is not null)
                idleQuery = idleQuery.Where(x => x.MachineCd == machineFilter);
            var idleRows = await idleQuery
                .OrderBy(x => x.MachineCd)
                .Select(x => new MachineMasterRow { MachineCode = x.MachineCd, Description = x.MachineDes })
                .Take(501)
                .ToListAsync(cancellationToken);
            hasMoreIdleMachinesThanLimit = idleRows.Count > 500;
            machineRows.AddRange(hasMoreIdleMachinesThanLimit ? idleRows.Take(500) : idleRows);
        }
        else if (machineFilter is not null)
        {
            // A selected machine must be inspectable even when it currently has zero jobs. Load
            // only that eligible master instead of the whole idle-master set.
            var selectedMaster = await db.PrMachines.AsNoTracking()
                .Where(x => x.CompCode == scope.CompanyCode && x.Active
                    && (x.BranchCode == null || x.BranchCode == scope.BranchCode)
                    && x.MachineCd == machineFilter)
                .Select(x => new MachineMasterRow { MachineCode = x.MachineCd, Description = x.MachineDes })
                .Take(1)
                .ToListAsync(cancellationToken);
            machineRows.AddRange(selectedMaster);
        }

        var machineCodes = machineRows.Select(x => x.MachineCode)
            .Concat(jobs.Select(x => x.MachineCode))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Scheduled-job machines must still show their master description even when idle masters
        // were skipped or the current master eligibility changed.
        var loadedMasterCodes = machineRows
            .Select(x => x.MachineCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingMasterCodes = machineCodes
            .Where(code => !loadedMasterCodes.Contains(code))
            .ToList();
        foreach (var masterBatch in missingMasterCodes.Chunk(800))
        {
            machineRows.AddRange(await db.PrMachines.AsNoTracking()
                .Where(x => x.CompCode == scope.CompanyCode && masterBatch.Contains(x.MachineCd))
                .Select(x => new MachineMasterRow { MachineCode = x.MachineCd, Description = x.MachineDes })
                .ToListAsync(cancellationToken));
        }

        var calendarLoad = await LoadMachineCalendarsAsync(
            db,
            scope.CompanyCode,
            machineCodes,
            DateOnly.FromDateTime(windowStart).AddDays(-1),
            DateOnly.FromDateTime(windowEnd).AddDays(1),
            cancellationToken);
        var calendars = calendarLoad.Schedules;

        var mastersByCode = machineRows
            .GroupBy(x => x.MachineCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);
        var resources = machineCodes.Select(code =>
        {
            mastersByCode.TryGetValue(code, out var master);
            calendars.TryGetValue(code, out var calendar);
            return new MachineSchedulePlannerResource
            {
                MachineCode = code,
                DisplayName = string.IsNullOrWhiteSpace(master?.Description) ? code : $"{code} · {master.Description}",
                MachineDescription = master?.Description,
                UsableIntervals = calendar?.GlobalUsableIntervals.Select(ToInterval).ToList() ?? [],
                MaintenanceIntervals = calendar?.PreventiveWindows.Select(x => new MachineSchedulePlannerInterval
                {
                    Start = x.Start,
                    End = x.End
                }).ToList() ?? [],
                CalendarBands = BuildCalendarBands(
                    code,
                    windowStart,
                    windowEnd,
                    calendar,
                    calendarLoad.HolidaysByDate,
                    calendarLoad.Preventives,
                    calendarLoad.Downtimes)
            };
        }).ToList();

        // Segment-aware read model. A split job is never reconstructed from one outer range plus
        // PlannedRunMinutes; the planner renders the persisted productive fragments and their
        // business segment labels instead.
        var jobMachineIds = jobs.Select(x => x.WorkOrderMachineId).Distinct().ToList();
        var allocationsByMachine = new Dictionary<long, List<ProductionMachineScheduleAllocation>>();
        var segmentsByMachine = new Dictionary<long, List<ProductionMachineScheduleSegment>>();
        var currentSetsByMachine = new Dictionary<long, List<ProductionMachineScheduleSegmentSet>>();
        var linksByAllocation = new Dictionary<long, List<ProductionMachineScheduleAllocationSegment>>();
        foreach (var machineBatch in jobMachineIds.Chunk(800))
        {
            var batchAllocations = await db.ProductionMachineScheduleAllocations.AsNoTracking()
                         .Where(x => machineBatch.Contains(x.WorkOrderMachineId))
                         .OrderBy(x => x.WorkOrderMachineId)
                         .ThenBy(x => x.ScheduleRevision)
                         .ThenBy(x => x.FragmentNo)
                         .ToListAsync(cancellationToken);
            foreach (var row in batchAllocations)
            {
                if (!allocationsByMachine.TryGetValue(row.WorkOrderMachineId, out var list))
                    allocationsByMachine[row.WorkOrderMachineId] = list = [];
                list.Add(row);
            }

            foreach (var allocationBatch in batchAllocations.Select(x => x.Uid).Chunk(800))
            {
                foreach (var link in await db.ProductionMachineScheduleAllocationSegments.AsNoTracking()
                             .Where(x => allocationBatch.Contains(x.AllocationId))
                             .ToListAsync(cancellationToken))
                {
                    if (!linksByAllocation.TryGetValue(link.AllocationId, out var list))
                        linksByAllocation[link.AllocationId] = list = [];
                    list.Add(link);
                }
            }

            foreach (var set in await db.ProductionMachineScheduleSegmentSets.AsNoTracking()
                         .Where(x => machineBatch.Contains(x.WorkOrderMachineId) && x.IsCurrent)
                         .ToListAsync(cancellationToken))
            {
                if (!currentSetsByMachine.TryGetValue(set.WorkOrderMachineId, out var list))
                    currentSetsByMachine[set.WorkOrderMachineId] = list = [];
                list.Add(set);
            }

            foreach (var row in await db.ProductionMachineScheduleSegments.AsNoTracking()
                         .Where(x => machineBatch.Contains(x.WorkOrderMachineId)
                             && x.SegmentStatus != ProductionMachineScheduleSegmentStatuses.Superseded)
                         .OrderBy(x => x.WorkOrderMachineId)
                         .ThenBy(x => x.SegmentSequence)
                         .ToListAsync(cancellationToken))
            {
                if (!segmentsByMachine.TryGetValue(row.WorkOrderMachineId, out var list))
                    segmentsByMachine[row.WorkOrderMachineId] = list = [];
                list.Add(row);
            }
        }

        var activeHolds = new List<ProductionWorkOrderScheduleHold>();
        foreach (var operationBatch in jobs.Select(x => x.OperationId).Distinct().Chunk(800))
        {
            activeHolds.AddRange(await db.ProductionWorkOrderScheduleHolds.AsNoTracking()
                .Where(x => x.CompanyCode == scope.CompanyCode
                    && x.BranchCode == scope.BranchCode
                    && operationBatch.Contains(x.WorkOrderOperationId)
                    && x.Status == ProductionScheduleHoldStatuses.Active)
                .OrderBy(x => x.HoldFrom)
                .ToListAsync(cancellationToken));
        }

        var holdsByOperation = activeHolds
            .GroupBy(x => x.WorkOrderOperationId)
            .ToDictionary(x => x.Key, x => x.OrderByDescending(h => h.HoldFrom).First());

        var plannerSegments = new List<MachineSchedulePlannerSegment>();
        foreach (var job in jobs)
        {
            currentSetsByMachine.TryGetValue(job.WorkOrderMachineId, out var machineSets);
            var currentSet = machineSets is { Count: 1 } ? machineSets[0] : null;
            segmentsByMachine.TryGetValue(job.WorkOrderMachineId, out var machineSegments);
            var currentSegments = (machineSegments ?? [])
                .Where(x => currentSet is null
                    ? x.MachineScheduleRevision == job.MachineScheduleRevision
                    : x.SegmentSetId == currentSet.Uid)
                .OrderBy(x => x.SegmentSequence)
                .ToList();
            job.HasSegmentData = currentSegments.Count > 0;
            job.HasPinnedSlots = MachineSchedulePinGuard.HasPinned(currentSegments);
            if (currentSet is not null)
            {
                job.FuturePlannedQty = MachineScheduleSegmentPersistence.FuturePlannedQty(currentSegments);
                if (currentSet.Mode == ProductionMachineScheduleSegmentSetModes.RemainingOnly)
                    job.ProductiveDurationMinutes = currentSegments.Sum(segment => segment.ScheduledRunMinutes
                        + (segment.ScheduledSetupSeconds + segment.ScheduledConversionSeconds + segment.ScheduledQueueSeconds) / 60m);
                job.NeedsRemainingReplan = currentSet.PlanningState == ProductionMachineSchedulePlanningStates.ReplanRequired
                    || currentSet.PlanningState == ProductionMachineSchedulePlanningStates.Scheduled
                    && job.RemainingQuantity > job.FuturePlannedQty;
            }
            foreach (var segment in currentSegments)
            {
                plannerSegments.Add(new MachineSchedulePlannerSegment
                {
                    SegmentId = segment.Uid,
                    WorkOrderId = segment.WorkOrderId,
                    WorkOrderNo = job.WorkOrderNo,
                    OperationId = segment.WorkOrderOperationId,
                    WorkOrderMachineId = segment.WorkOrderMachineId,
                    MachineCode = segment.MachineCode,
                    SegmentSequence = segment.SegmentSequence,
                    SegmentKind = segment.SegmentKind,
                    SegmentStatus = segment.SegmentStatus,
                    PinPolicy = segment.PinPolicy,
                    PinSlotKey = segment.PinSlotKey,
                    RequestedWindowStart = segment.RequestedWindowStartDateTime,
                    RequestedWindowEnd = segment.RequestedWindowEndDateTime,
                    PlannedOutputQty = segment.PlannedOutputQty,
                    OutputUom = segment.OutputUom,
                    Cycles = segment.PlannedCycleCount,
                    RunMinutes = segment.ScheduledRunMinutes,
                    SetupSeconds = segment.ScheduledSetupSeconds,
                    ConversionSeconds = segment.ScheduledConversionSeconds,
                    Start = segment.PlannedStartDateTime,
                    Completion = segment.PlannedCompletionDateTime,
                    Reason = segment.Reason,
                    RowVersion = segment.RowVersion
                });
            }

            if (holdsByOperation.TryGetValue(job.OperationId, out var hold))
            {
                job.HasActiveHold = true;
                job.ActiveHoldType = hold.HoldType;
                job.ResumeNotBefore = hold.ResumeNotBefore;
                job.HasUnscheduledRemaining = hold.ResumeNotBefore is null && job.RemainingQuantity > 0m;
                job.ForecastCompletionDate = job.HasUnscheduledRemaining ? null : job.WorkOrderPlannedCompletion;
                job.ScheduleAttention = job.HasUnscheduledRemaining ? "HELD_UNSCHEDULED" : "HELD";
                job.IsLocked = true;
                job.LockReason = job.HasUnscheduledRemaining
                    ? "Completion unknown — remaining quantity is held and not scheduled."
                    : "An active schedule hold exists. Release the hold before moving this operation.";
            }
            else
            {
                job.ForecastCompletionDate = job.WorkOrderPlannedCompletion;
            }
            if (job.NeedsRemainingReplan)
            {
                job.ScheduleAttention = ProductionMachineSchedulePlanningStates.ReplanRequired;
                job.LockReason = "Replan Remaining required: actual remaining quantity exceeds the future plan.";
            }
        }

        var appointments = new List<MachineSchedulePlannerAppointment>();
        var unverified = 0;
        foreach (var job in jobs)
        {
            currentSetsByMachine.TryGetValue(job.WorkOrderMachineId, out var machineSets);
            if (machineSets is { Count: > 1 })
            {
                unverified++;
                continue;
            }
            var currentSet = machineSets?.SingleOrDefault();
            allocationsByMachine.TryGetValue(job.WorkOrderMachineId, out var machineAllocations);
            var currentAllocations = (machineAllocations ?? [])
                .Where(x => x.ScheduleRevision == job.MachineScheduleRevision)
                .OrderBy(x => x.FragmentNo)
                .ToList();
            if (currentAllocations.Count > 0)
            {
                var segmentById = (segmentsByMachine.TryGetValue(job.WorkOrderMachineId, out var machineSegments)
                        ? machineSegments
                        : [])
                    .Where(x => currentSet is null
                        ? x.MachineScheduleRevision == job.MachineScheduleRevision
                        : x.SegmentSetId == currentSet.Uid)
                    .ToDictionary(x => x.Uid);
                for (var fragmentNo = 0; fragmentNo < currentAllocations.Count; fragmentNo++)
                {
                    var allocation = currentAllocations[fragmentNo];
                    if (allocation.StartDateTime >= windowEnd || allocation.EndDateTime <= windowStart)
                        continue;
                    long segmentId;
                    if (currentSet is null)
                        segmentId = allocation.MachineScheduleSegmentId ?? 0;
                    else if (linksByAllocation.TryGetValue(allocation.Uid, out var allocationLinks)
                             && allocationLinks.Count == 1)
                        segmentId = allocationLinks[0].SegmentId;
                    else
                    {
                        unverified++;
                        segmentId = 0;
                    }
                    segmentById.TryGetValue(segmentId, out var segment);
                    if (currentSet is not null && segment is null && segmentId != 0)
                        unverified++;
                    appointments.Add(ToJobAppointment(
                        job, allocation.StartDateTime, allocation.EndDateTime, fragmentNo, segment));
                }
                continue;
            }

            if (currentSet is not null && currentSet.PlanningState is
                ProductionMachineSchedulePlanningStates.HeldUnscheduled or
                ProductionMachineSchedulePlanningStates.MaintenanceUnscheduled or
                ProductionMachineSchedulePlanningStates.Completed)
                continue;

            if (currentSet is not null)
            {
                unverified++;
                continue;
            }

            var fragments = TryResolveConsumedIntervals(job, calendars);
            if (fragments is null || fragments.Count == 0)
            {
                unverified++;
                if (job.PlannedStart < windowEnd && job.PlannedCompletion > windowStart)
                {
                    appointments.Add(ToJobAppointment(job, job.PlannedStart, job.PlannedCompletion, 0, null));
                }
                continue;
            }

            for (var fragmentNo = 0; fragmentNo < fragments.Count; fragmentNo++)
            {
                var interval = fragments[fragmentNo];
                if (interval.Start >= windowEnd || interval.End <= windowStart)
                    continue;
                appointments.Add(ToJobAppointment(job, interval.Start, interval.End, fragmentNo, null));
            }
        }

        var preventiveRows = new List<PreventiveRow>();
        foreach (var machineBatch in machineCodes.Chunk(800))
        {
            preventiveRows.AddRange(await db.PrPreventives.AsNoTracking()
                .Where(x => x.CompCode == scope.CompanyCode
                    && machineBatch.Contains(x.MachineCd)
                    && x.Status == PreventiveStatuses.Planned
                    && x.DownDt >= windowStart.Date.AddDays(-1)
                    && x.DownDt < windowEnd.Date.AddDays(1))
                .Select(x => new PreventiveRow
                {
                    Uid = x.Uid,
                    MachineCode = x.MachineCd,
                    DownDt = x.DownDt,
                    StartTm = x.StartTm,
                    EndTm = x.EndTm,
                    ReasonCd = x.ReasonCd,
                    Remark = x.Remark
                })
                .ToListAsync(cancellationToken));
        }

        foreach (var row in preventiveRows)
        {
            if (!PreventiveWindowNormalizer.TryNormalize(row.DownDt, row.StartTm, row.EndTm, out var normalized, out _))
                continue;
            if (normalized.WindowStart >= windowEnd || normalized.WindowEnd <= windowStart)
                continue;
            var subject = string.IsNullOrWhiteSpace(row.ReasonCd) ? "PM · Maintenance" : $"PM · {row.ReasonCd}";
            appointments.Add(new MachineSchedulePlannerAppointment
            {
                Id = $"pm-{row.Uid}",
                Subject = subject,
                Description = string.IsNullOrWhiteSpace(row.Remark) ? "Planned preventive maintenance" : row.Remark,
                Location = $"maintenance:{row.Uid}",
                Start = DateTime.SpecifyKind(normalized.WindowStart, DateTimeKind.Unspecified),
                End = DateTime.SpecifyKind(normalized.WindowEnd, DateTimeKind.Unspecified),
                ResourceId = row.MachineCode,
                LabelId = MachineSchedulePlannerLabelIds.PreventiveMaintenance,
                IsMaintenance = true
            });
        }

        // Readiness is loaded before any external allocation query. Older databases may not have
        // the allocation schema installed, and the allocation DbSet must not be touched in that case.
        var readiness = await _readiness.GetReadinessAsync(cancellationToken);
        var externalMachineCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hiddenIntervals = new List<MachineScheduleDraftHiddenInterval>();
        if (readiness.AllocationSchemaReady && machineCodes.Count > 0)
        {
            await AddExternalCapacityAppointmentsAsync(
                db,
                scope,
                machineCodes,
                windowStart,
                windowEnd,
                appointments,
                externalMachineCodes,
                hiddenIntervals,
                cancellationToken);
            await LoadOffFilterHiddenIntervalsAsync(
                db,
                scope,
                machineCodes,
                jobMachineIds,
                windowStart,
                windowEnd,
                hiddenIntervals,
                cancellationToken);
        }

        var lateWorkOrderCount = jobs.Where(x => x.IsLateToRequiredDate)
            .Select(x => x.WorkOrderId)
            .Distinct()
            .Count();
        var dueThisWindowCount = jobs.Where(x => x.HasActiveDemandContext
                && x.RequiredDate.HasValue
                && x.RequiredDate.Value.Date >= windowStart.Date
                && x.RequiredDate.Value.Date < windowEnd.Date)
            .Select(x => x.WorkOrderId)
            .Distinct()
            .Count();

        var board = new MachineSchedulePlannerBoard
        {
            WindowStart = windowStart,
            WindowEnd = windowEnd,
            Machines = resources,
            Jobs = jobs,
            Segments = plannerSegments,
            Appointments = appointments,
            HiddenOccupiedIntervals = hiddenIntervals,
            BoardFingerprint = ComputeBoardFingerprint(jobs, plannerSegments, appointments),
            LockedJobCount = jobs.Count(x => x.IsLocked),
            UnverifiedJobCount = unverified,
            UnscheduledRemainingWorkOrderCount = jobs
                .Where(x => x.HasUnscheduledRemaining)
                .Select(x => x.WorkOrderId)
                .Distinct()
                .Count(),
            LateWorkOrderCount = lateWorkOrderCount,
            DueThisWindowWorkOrderCount = dueThisWindowCount,
            VisibleMaintenanceMachineCount = resources.Count(x =>
                x.MaintenanceIntervals.Any(interval => interval.Start < windowEnd && interval.End > windowStart)),
            ExternalCapacityMachineCount = externalMachineCodes.Count,
            AttentionCountsArePartial = hasMoreJobsThanLimit,
            ShowIdleMachines = showIdleMachines,
            HasMoreJobsThanLimit = hasMoreJobsThanLimit,
            HasMoreIdleMachinesThanLimit = hasMoreIdleMachinesThanLimit,
            Readiness = readiness
        };

        return IvMasterOperationResult<MachineSchedulePlannerBoard>.Ok(board);
    }

    public async Task<IvMasterOperationResult<MachineSchedulePlannerWorkOrderWindow>> GetWorkOrderMachineScheduleWindowAsync(
        string workOrderNo,
        CancellationToken cancellationToken = default)
    {
        if (!await _access.CanAsync(MenuCodes.PlanningMachineSchedulePlanner, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<MachineSchedulePlannerWorkOrderWindow>.Fail(
                IvMasterErrorCode.AccessDenied, "Access denied.");

        var scope = _tenant.TryBranchScope();
        if (scope is null)
            return IvMasterOperationResult<MachineSchedulePlannerWorkOrderWindow>.Fail(
                IvMasterErrorCode.InvalidScope, "A company and branch scope is required.");

        var normalizedNo = Normalize(workOrderNo);
        if (normalizedNo is null)
            return IvMasterOperationResult<MachineSchedulePlannerWorkOrderWindow>.Fail(
                IvMasterErrorCode.Validation, "A Work Order number is required.");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.ProductionWorkOrders.AsNoTracking()
            .Where(order => order.CompanyCode == scope.CompanyCode
                && order.BranchCode == scope.BranchCode
                && order.WorkOrderNo == normalizedNo)
            .Select(order => new
            {
                order.Uid,
                order.WorkOrderNo,
                order.Status,
                order.PlannedStartDateTime,
                order.PlannedCompletionDateTime,
                EarliestMachineStart = order.Operations
                    .SelectMany(operation => operation.Machines)
                    .Where(machine => machine.PlannedStartDateTime != null &&
                        (machine.Operation!.RemainingScheduleMachineId == null
                            ? machine.IsSelected : machine.Uid == machine.Operation.RemainingScheduleMachineId))
                    .Min(machine => (DateTime?)machine.PlannedStartDateTime),
                LatestMachineCompletion = order.Operations
                    .SelectMany(operation => operation.Machines)
                    .Where(machine => machine.PlannedCompletionDateTime != null &&
                        (machine.Operation!.RemainingScheduleMachineId == null
                            ? machine.IsSelected : machine.Uid == machine.Operation.RemainingScheduleMachineId))
                    .Max(machine => (DateTime?)machine.PlannedCompletionDateTime)
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
            return IvMasterOperationResult<MachineSchedulePlannerWorkOrderWindow>.Fail(
                IvMasterErrorCode.NotFound, "The Work Order was not found in the current company and branch scope.");

        return IvMasterOperationResult<MachineSchedulePlannerWorkOrderWindow>.Ok(new MachineSchedulePlannerWorkOrderWindow
        {
            WorkOrderId = row.Uid,
            WorkOrderNo = row.WorkOrderNo,
            WorkOrderStatus = row.Status,
            EarliestMachineStart = row.EarliestMachineStart is { } start
                ? DateTime.SpecifyKind(start, DateTimeKind.Unspecified)
                : null,
            LatestMachineCompletion = row.LatestMachineCompletion is { } completion
                ? DateTime.SpecifyKind(completion, DateTimeKind.Unspecified)
                : null,
            WorkOrderPlannedStart = DateTime.SpecifyKind(row.PlannedStartDateTime, DateTimeKind.Unspecified),
            WorkOrderPlannedCompletion = DateTime.SpecifyKind(row.PlannedCompletionDateTime, DateTimeKind.Unspecified)
        });
    }

    public async Task<IvMasterOperationResult<MachineSchedulePlannerLookupPage>> GetFilterLookupAsync(
        MachineSchedulePlannerLookupQuery query,
        CancellationToken cancellationToken = default)
    {
        if (!await _access.CanAsync(MenuCodes.PlanningMachineSchedulePlanner, PermissionCodes.Access, cancellationToken))
            return IvMasterOperationResult<MachineSchedulePlannerLookupPage>.Fail(
                IvMasterErrorCode.AccessDenied, "Access denied.");

        var scope = _tenant.TryBranchScope();
        if (scope is null)
            return IvMasterOperationResult<MachineSchedulePlannerLookupPage>.Fail(
                IvMasterErrorCode.InvalidScope, "A company and branch scope is required.");

        query ??= new MachineSchedulePlannerLookupQuery();
        var search = Normalize(query.SearchText);
        var skip = Math.Max(0, query.Skip);
        var take = Math.Clamp(query.Take <= 0 ? 40 : query.Take, 1, 100);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var page = query.Kind switch
        {
            MachineSchedulePlannerLookupKind.WorkCentre => await GetWorkCentreLookupPageAsync(
                db, scope.CompanyCode, scope.BranchCode, search, skip, take, cancellationToken),
            MachineSchedulePlannerLookupKind.Machine => await GetMachineLookupPageAsync(
                db, scope.CompanyCode, scope.BranchCode, search, skip, take, cancellationToken),
            MachineSchedulePlannerLookupKind.Process => await GetProcessLookupPageAsync(
                db, scope.CompanyCode, scope.BranchCode, search, skip, take, cancellationToken),
            MachineSchedulePlannerLookupKind.WorkOrder => await GetWorkOrderLookupPageAsync(
                db, scope.CompanyCode, scope.BranchCode, search, skip, take, cancellationToken),
            MachineSchedulePlannerLookupKind.Product => await GetProductLookupPageAsync(
                db, scope.CompanyCode, scope.BranchCode, search, skip, take, cancellationToken),
            _ => new MachineSchedulePlannerLookupPage()
        };

        return IvMasterOperationResult<MachineSchedulePlannerLookupPage>.Ok(page);
    }

    private static async Task EnrichDemandContextAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        IReadOnlyList<MachineSchedulePlannerJob> jobs,
        CancellationToken cancellationToken)
    {
        if (jobs.Count == 0)
            return;

        var branchCode = scope.BranchCode ?? string.Empty;
        var workOrderIds = jobs.Select(x => x.WorkOrderId).Distinct().ToList();
        var rows = new List<MachineSchedulePlannerDemandRow>();
        foreach (var workOrderBatch in workOrderIds.Chunk(800))
        {
            rows.AddRange(await db.PrWorkOrderDemandAllocations.AsNoTracking()
                .Where(allocation => allocation.CompanyCode == scope.CompanyCode
                    && allocation.BranchCode == branchCode
                    && workOrderBatch.Contains(allocation.WorkOrderId)
                    && allocation.DeliveryRequest != null)
                .Select(allocation => new MachineSchedulePlannerDemandRow
                {
                    WorkOrderId = allocation.WorkOrderId,
                    IsActive = allocation.IsActive,
                    DeliveryRequestId = allocation.DeliveryRequestId,
                    DeliveryRequestNo = allocation.DeliveryRequest!.DeliveryRequestNo,
                    DeliveryRequestStatus = allocation.DeliveryRequest.Status,
                    RequiredDate = allocation.DeliveryRequest.RequiredDate,
                    Priority = allocation.DeliveryRequest.Priority,
                    ProjectCode = allocation.DeliveryRequest.ProjectCode,
                    WarehouseCode = allocation.DeliveryRequest.WarehouseCode
                })
                .ToListAsync(cancellationToken));
        }

        // The unique WorkOrderId bridge should produce one row per Work Order. Ordering is a
        // defensive tie-break only if legacy data contains more than one row.
        var byWorkOrder = rows
            .GroupBy(x => x.WorkOrderId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(x => x.IsActive)
                    .ThenByDescending(x => x.RequiredDate)
                    .First());

        foreach (var job in jobs)
        {
            if (!byWorkOrder.TryGetValue(job.WorkOrderId, out var demand))
                continue;
            job.DeliveryRequestId = demand.DeliveryRequestId;
            job.DeliveryRequestNo = demand.DeliveryRequestNo;
            job.DeliveryRequestStatus = demand.DeliveryRequestStatus;
            job.RequiredDate = demand.RequiredDate;
            job.Priority = demand.Priority;
            job.ProjectCode = demand.ProjectCode;
            job.WarehouseCode = demand.WarehouseCode;
            job.DemandAllocationIsActive = demand.IsActive;
        }
    }

    /// <summary>
    /// Adds anonymous, non-interactive bars for company-wide physical capacity already reserved by
    /// another branch. This method must only be called after readiness confirms the allocation
    /// schema exists. No external Work Order, product, customer, DR, or quantity detail is exposed.
    /// </summary>
    private static async Task AddExternalCapacityAppointmentsAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        IReadOnlyList<string> machineCodes,
        DateTime windowStart,
        DateTime windowEnd,
        List<MachineSchedulePlannerAppointment> appointments,
        HashSet<string> externalMachineCodes,
        List<MachineScheduleDraftHiddenInterval> hiddenIntervals,
        CancellationToken cancellationToken)
    {
        var branchCode = scope.BranchCode ?? string.Empty;
        foreach (var machineBatch in machineCodes.Chunk(800))
        {
            var rows = await db.ProductionMachineScheduleAllocations.AsNoTracking()
                .Where(allocation => allocation.CompanyCode == scope.CompanyCode
                    && machineBatch.Contains(allocation.MachineCode)
                    && allocation.BranchCode != branchCode
                    && allocation.StartDateTime < windowEnd
                    && allocation.EndDateTime > windowStart)
                .Join(db.ProductionWorkOrderMachines.AsNoTracking().EffectiveSchedulingMachines(),
                    allocation => allocation.WorkOrderMachineId,
                    machine => machine.Uid,
                    (allocation, machine) => new { Allocation = allocation, Machine = machine })
                .Where(x => x.Machine.Operation != null
                    && x.Machine.Operation.WorkOrder != null
                    && x.Machine.Operation.WorkOrder.CompanyCode == scope.CompanyCode
                    && (x.Machine.Operation.WorkOrder.Status == ProductionWorkOrderStatuses.Released
                        || x.Machine.Operation.WorkOrder.Status == ProductionWorkOrderStatuses.InProgress)
                    && x.Machine.ScheduleRevision == x.Allocation.ScheduleRevision
                    && x.Machine.MachineCode == x.Allocation.MachineCode
                    && x.Machine.OperationId == x.Allocation.WorkOrderOperationId
                    && x.Machine.Operation.WorkOrder.Uid == x.Allocation.WorkOrderId
                    && x.Machine.Operation.WorkOrder.BranchCode == x.Allocation.BranchCode)
                .Select(x => new
                {
                    x.Allocation.Uid,
                    x.Allocation.MachineCode,
                    x.Allocation.StartDateTime,
                    x.Allocation.EndDateTime
                })
                .ToListAsync(cancellationToken);

            foreach (var row in rows)
            {
                appointments.Add(new MachineSchedulePlannerAppointment
                {
                    Id = $"external-capacity-{row.Uid}",
                    Subject = "Reserved · other branch",
                    Description = "This physical machine capacity is already reserved outside the current branch.",
                    Location = $"external-capacity:{row.Uid}",
                    Start = DateTime.SpecifyKind(row.StartDateTime, DateTimeKind.Unspecified),
                    End = DateTime.SpecifyKind(row.EndDateTime, DateTimeKind.Unspecified),
                    ResourceId = row.MachineCode,
                    MachineCode = row.MachineCode,
                    LabelId = MachineSchedulePlannerLabelIds.ReservedOtherBranch,
                    IsMaintenance = false,
                    IsExternalCapacity = true
                });
                hiddenIntervals.Add(new MachineScheduleDraftHiddenInterval
                {
                    MachineCode = row.MachineCode,
                    WorkOrderNo = "Other branch",
                    Start = DateTime.SpecifyKind(row.StartDateTime, DateTimeKind.Unspecified),
                    End = DateTime.SpecifyKind(row.EndDateTime, DateTimeKind.Unspecified),
                    IsExternal = true
                });
                externalMachineCodes.Add(row.MachineCode);
            }
        }
    }

    private static async Task LoadOffFilterHiddenIntervalsAsync(
        AppDbContext db,
        InventoryTenantScope scope,
        IReadOnlyList<string> machineCodes,
        IReadOnlyCollection<long> visibleMachineIds,
        DateTime windowStart,
        DateTime windowEnd,
        List<MachineScheduleDraftHiddenInterval> hiddenIntervals,
        CancellationToken cancellationToken)
    {
        var branchCode = scope.BranchCode ?? string.Empty;
        var visibleSet = visibleMachineIds.ToHashSet();
        foreach (var machineBatch in machineCodes.Chunk(800))
        {
            var rows = await db.ProductionMachineScheduleAllocations.AsNoTracking()
                .Where(allocation => allocation.CompanyCode == scope.CompanyCode
                    && allocation.BranchCode == branchCode
                    && machineBatch.Contains(allocation.MachineCode)
                    && allocation.StartDateTime < windowEnd
                    && allocation.EndDateTime > windowStart)
                .Join(db.ProductionWorkOrderMachines.AsNoTracking().EffectiveSchedulingMachines(),
                    allocation => allocation.WorkOrderMachineId,
                    machine => machine.Uid,
                    (allocation, machine) => new { Allocation = allocation, Machine = machine })
                .Where(x => x.Machine.Operation != null
                    && x.Machine.Operation.WorkOrder != null
                    && x.Machine.Operation.WorkOrder.CompanyCode == scope.CompanyCode
                    && x.Machine.Operation.WorkOrder.BranchCode == branchCode
                    && (x.Machine.Operation.WorkOrder.Status == ProductionWorkOrderStatuses.Released
                        || x.Machine.Operation.WorkOrder.Status == ProductionWorkOrderStatuses.InProgress)
                    && x.Machine.ScheduleRevision == x.Allocation.ScheduleRevision
                    && x.Machine.MachineCode == x.Allocation.MachineCode
                    && x.Machine.OperationId == x.Allocation.WorkOrderOperationId
                    && x.Machine.Operation.WorkOrder.Uid == x.Allocation.WorkOrderId)
                .Select(x => new
                {
                    x.Allocation.MachineCode,
                    x.Allocation.WorkOrderId,
                    x.Allocation.WorkOrderMachineId,
                    x.Machine.Operation!.WorkOrder!.WorkOrderNo,
                    x.Allocation.StartDateTime,
                    x.Allocation.EndDateTime
                })
                .ToListAsync(cancellationToken);

            foreach (var row in rows)
            {
                if (visibleSet.Contains(row.WorkOrderMachineId))
                    continue;
                hiddenIntervals.Add(new MachineScheduleDraftHiddenInterval
                {
                    MachineCode = row.MachineCode,
                    WorkOrderId = row.WorkOrderId,
                    WorkOrderMachineId = row.WorkOrderMachineId,
                    WorkOrderNo = row.WorkOrderNo,
                    Start = DateTime.SpecifyKind(row.StartDateTime, DateTimeKind.Unspecified),
                    End = DateTime.SpecifyKind(row.EndDateTime, DateTimeKind.Unspecified)
                });
            }
        }
    }

    private static string ComputeBoardFingerprint(
        IReadOnlyList<MachineSchedulePlannerJob> jobs,
        IReadOnlyList<MachineSchedulePlannerSegment> segments,
        IReadOnlyList<MachineSchedulePlannerAppointment> appointments)
    {
        var jobPart = string.Join(";", jobs.OrderBy(x => x.WorkOrderMachineId)
            .Select(x => $"{x.WorkOrderId}:{x.WorkOrderMachineId}:{x.ScheduleRevision}:{x.MachineScheduleRevision}:{x.PlannedStart:O}:{x.PlannedCompletion:O}"));
        var segPart = string.Join(";", segments.OrderBy(x => x.SegmentId)
            .Select(x => $"{x.SegmentId}:{x.SegmentKind}:{x.PinPolicy}:{x.PinSlotKey}:{x.RequestedWindowStart:O}:{x.RequestedWindowEnd:O}:{x.Start:O}:{x.Completion:O}:{x.PlannedOutputQty}"));
        var appPart = string.Join(";", appointments.OrderBy(x => x.Id)
            .Select(x => $"{x.Id}:{x.ResourceId}:{x.Start:O}:{x.End:O}"));
        var bytes = System.Text.Encoding.UTF8.GetBytes($"{jobPart}|{segPart}|{appPart}");
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    private static async Task<MachineSchedulePlannerLookupPage> GetWorkCentreLookupPageAsync(
        AppDbContext db, string companyCode, string branchCode, string? search, int skip, int take, CancellationToken ct)
    {
        var rows = db.ProductionWorkOrderRouteSteps.AsNoTracking()
            .Where(step => step.WorkOrder != null
                && step.WorkOrder.CompanyCode == companyCode
                && step.WorkOrder.BranchCode == branchCode
                && (step.WorkOrder.Status == ProductionWorkOrderStatuses.Released
                    || step.WorkOrder.Status == ProductionWorkOrderStatuses.InProgress)
                && step.Operations.Any(operation => operation.Machines.Any(machine =>
                    (operation.RemainingScheduleMachineId == null ? machine.IsSelected : machine.Uid == operation.RemainingScheduleMachineId)
                    && machine.PlannedStartDateTime != null
                    && machine.PlannedCompletionDateTime != null)))
            .GroupBy(step => step.WorkCentreCode)
            .Select(group => new { Key = group.Key, Description = group.Max(step => step.WorkCentreDescription) });
        if (search is not null)
            rows = rows.Where(x => x.Key.Contains(search) || (x.Description != null && x.Description.Contains(search)));

        var total = await rows.CountAsync(ct);
        var items = await rows.OrderBy(x => x.Key).Skip(skip).Take(take)
            .Select(x => new MachineSchedulePlannerLookupOption { Key = x.Key, Description = x.Description })
            .ToListAsync(ct);
        return new MachineSchedulePlannerLookupPage { Items = items, TotalCount = total };
    }

    private static async Task<MachineSchedulePlannerLookupPage> GetMachineLookupPageAsync(
        AppDbContext db, string companyCode, string branchCode, string? search, int skip, int take, CancellationToken ct)
    {
        var rows = db.PrMachines.AsNoTracking()
            .Where(machine => machine.CompCode == companyCode && machine.Active
                && (machine.BranchCode == null || machine.BranchCode == branchCode));
        if (search is not null)
            rows = rows.Where(machine => machine.MachineCd.Contains(search)
                || (machine.MachineDes != null && machine.MachineDes.Contains(search))
                || machine.ProcessCd.Contains(search));

        var total = await rows.CountAsync(ct);
        var items = await rows.OrderBy(machine => machine.MachineCd).Skip(skip).Take(take)
            .Select(machine => new MachineSchedulePlannerLookupOption
            {
                Key = machine.MachineCd,
                Description = machine.MachineDes
            })
            .ToListAsync(ct);
        return new MachineSchedulePlannerLookupPage { Items = items, TotalCount = total };
    }

    private static async Task<MachineSchedulePlannerLookupPage> GetProcessLookupPageAsync(
        AppDbContext db, string companyCode, string branchCode, string? search, int skip, int take, CancellationToken ct)
    {
        var rows = db.ProductionWorkOrderOperations.AsNoTracking()
            .Where(operation => operation.RouteStep != null
                && operation.RouteStep.WorkOrder != null
                && operation.RouteStep.WorkOrder.CompanyCode == companyCode
                && operation.RouteStep.WorkOrder.BranchCode == branchCode
                && (operation.RouteStep.WorkOrder.Status == ProductionWorkOrderStatuses.Released
                    || operation.RouteStep.WorkOrder.Status == ProductionWorkOrderStatuses.InProgress)
                && operation.Machines.Any(machine =>
                    (operation.RemainingScheduleMachineId == null ? machine.IsSelected : machine.Uid == operation.RemainingScheduleMachineId)
                    && machine.PlannedStartDateTime != null
                    && machine.PlannedCompletionDateTime != null))
            .GroupBy(operation => operation.OperationCode)
            .Select(group => new { Key = group.Key, Description = group.Max(operation => operation.OperationDescription) });
        if (search is not null)
            rows = rows.Where(x => x.Key.Contains(search) || (x.Description != null && x.Description.Contains(search)));

        var total = await rows.CountAsync(ct);
        var items = await rows.OrderBy(x => x.Key).Skip(skip).Take(take)
            .Select(x => new MachineSchedulePlannerLookupOption { Key = x.Key, Description = x.Description })
            .ToListAsync(ct);
        return new MachineSchedulePlannerLookupPage { Items = items, TotalCount = total };
    }

    private static async Task<MachineSchedulePlannerLookupPage> GetWorkOrderLookupPageAsync(
        AppDbContext db, string companyCode, string branchCode, string? search, int skip, int take, CancellationToken ct)
    {
        var rows = db.ProductionWorkOrders.AsNoTracking()
            .Where(order => order.CompanyCode == companyCode && order.BranchCode == branchCode
                && (order.Status == ProductionWorkOrderStatuses.Released
                    || order.Status == ProductionWorkOrderStatuses.InProgress)
                && order.Operations.Any(operation => operation.Machines.Any(machine =>
                    (operation.RemainingScheduleMachineId == null ? machine.IsSelected : machine.Uid == operation.RemainingScheduleMachineId)
                    && machine.PlannedStartDateTime != null
                    && machine.PlannedCompletionDateTime != null)));
        if (search is not null)
            rows = rows.Where(order => order.WorkOrderNo.Contains(search)
                || order.ProductCode.Contains(search)
                || (order.ProductDescription != null && order.ProductDescription.Contains(search)));

        var total = await rows.CountAsync(ct);
        var items = await rows.OrderBy(order => order.WorkOrderNo).Skip(skip).Take(take)
            .Select(order => new
            {
                order.WorkOrderNo,
                order.ProductCode,
                order.ProductDescription,
                order.Status,
                EarliestMachineStart = order.Operations
                    .SelectMany(operation => operation.Machines)
                    .Where(machine => machine.PlannedStartDateTime != null &&
                        (machine.Operation!.RemainingScheduleMachineId == null
                            ? machine.IsSelected : machine.Uid == machine.Operation.RemainingScheduleMachineId))
                    .Min(machine => (DateTime?)machine.PlannedStartDateTime)
            })
            .ToListAsync(ct);

        return new MachineSchedulePlannerLookupPage
        {
            Items = items.Select(order => new MachineSchedulePlannerLookupOption
            {
                Key = order.WorkOrderNo,
                Description = order.ProductCode + " · " + order.Status
                    + (order.ProductDescription == null ? string.Empty : " · " + order.ProductDescription)
                    + (order.EarliestMachineStart is { } earliest ? $" · {earliest:dd MMM yyyy}" : string.Empty)
            }).ToList(),
            TotalCount = total
        };
    }

    private static async Task<MachineSchedulePlannerLookupPage> GetProductLookupPageAsync(
        AppDbContext db, string companyCode, string branchCode, string? search, int skip, int take, CancellationToken ct)
    {
        var rows = db.ProductionWorkOrders.AsNoTracking()
            .Where(order => order.CompanyCode == companyCode && order.BranchCode == branchCode
                && (order.Status == ProductionWorkOrderStatuses.Released
                    || order.Status == ProductionWorkOrderStatuses.InProgress)
                && order.Operations.Any(operation => operation.Machines.Any(machine =>
                    (operation.RemainingScheduleMachineId == null ? machine.IsSelected : machine.Uid == operation.RemainingScheduleMachineId)
                    && machine.PlannedStartDateTime != null
                    && machine.PlannedCompletionDateTime != null)))
            .GroupBy(order => order.ProductCode)
            .Select(group => new { Key = group.Key, Description = group.Max(order => order.ProductDescription) });
        if (search is not null)
            rows = rows.Where(x => x.Key.Contains(search) || (x.Description != null && x.Description.Contains(search)));

        var total = await rows.CountAsync(ct);
        var items = await rows.OrderBy(x => x.Key).Skip(skip).Take(take)
            .Select(x => new MachineSchedulePlannerLookupOption { Key = x.Key, Description = x.Description })
            .ToListAsync(ct);
        return new MachineSchedulePlannerLookupPage { Items = items, TotalCount = total };
    }

    private static MachineSchedulePlannerAppointment ToJobAppointment(
        MachineSchedulePlannerJob job,
        DateTime start,
        DateTime end,
        int fragmentNo,
        ProductionMachineScheduleSegment? segment)
    {
        var segmentKind = segment?.SegmentKind ?? ProductionMachineScheduleSegmentKinds.Original;
        var segmentLabel = segment is null || segment.SegmentSequence <= 1
            && segmentKind is ProductionMachineScheduleSegmentKinds.Original
            ? string.Empty
            : segmentKind switch
            {
                ProductionMachineScheduleSegmentKinds.UrgentInsert => "URGENT",
                ProductionMachineScheduleSegmentKinds.Resume => "Resume",
                ProductionMachineScheduleSegmentKinds.HoldResume => "Hold resume",
                ProductionMachineScheduleSegmentKinds.MaintenanceResume => "Maintenance resume",
                ProductionMachineScheduleSegmentKinds.RemainingReplan => "Remaining",
                _ => $"Part {segment.SegmentSequence}"
            };
        var subject = string.IsNullOrEmpty(segmentLabel)
            ? $"{job.WorkOrderNo} · {job.ProductCode}"
            : $"{job.WorkOrderNo} · {job.ProductCode} · {segmentLabel}";
        var details = $"Work Order: {job.WorkOrderNo}\nProduct: {job.ProductCode}{Suffix(job.ProductDescription)}"
            + $"\nWork Centre: {job.WorkCentreCode}{Suffix(job.WorkCentreDescription)}"
            + $"\nOperation: {job.OperationCode}{Suffix(job.OperationDescription)}"
            + $"\nMachine: {job.MachineCode}{Suffix(job.MachineDescription)}"
            + $"\nPlanned quantity: {job.PlannedQuantity:n4} {job.OutputUom}"
            + (segment is null
                ? string.Empty
                : $"\nSegment: {segmentLabel} ({segment.SegmentKind})"
                    + $"\nSegment quantity: {segment.PlannedOutputQty:n4} {segment.OutputUom}"
                    + $"\nSegment cycles: {segment.PlannedCycleCount:n0}")
            + $"\nProductive duration: {job.ProductiveDurationMinutes:n1} min"
            + $"\nPlanned start: {job.PlannedStart:dd MMM yyyy HH:mm}"
            + $"\nPlanned completion: {job.PlannedCompletion:dd MMM yyyy HH:mm}"
            + $"\nWork Order status: {job.WorkOrderStatus}"
            + $"\nExecution: {job.ExecutionStatus}";
        if (job.HasActiveDemandContext)
        {
            details += $"\nDR: {job.DeliveryRequestNo}"
                + $"\nDR required date: {job.RequiredDate:dd MMM yyyy}"
                + $"\nPriority: {job.Priority ?? "—"}";
            if (job.IsLateToRequiredDate)
                details += $"\nLate vs DR date: {job.LateDays} calendar day(s)";
        }
        else
        {
            details += "\nDemand source: Manual / no active Delivery Request";
        }
        if (job.LockReason is not null)
            details += $"\nRescheduling blocked: {job.LockReason}";

        var segmentLabelId = segmentKind switch
        {
            ProductionMachineScheduleSegmentKinds.ManualSplit => MachineSchedulePlannerLabelIds.ManualSplit,
            ProductionMachineScheduleSegmentKinds.UrgentInsert => MachineSchedulePlannerLabelIds.UrgentInsert,
            ProductionMachineScheduleSegmentKinds.Resume => MachineSchedulePlannerLabelIds.Resume,
            ProductionMachineScheduleSegmentKinds.HoldResume => MachineSchedulePlannerLabelIds.HoldResume,
            ProductionMachineScheduleSegmentKinds.MaintenanceResume => MachineSchedulePlannerLabelIds.MaintenanceResume,
            ProductionMachineScheduleSegmentKinds.RemainingReplan => MachineSchedulePlannerLabelIds.RemainingReplan,
            _ => MachineSchedulePlannerLabelIds.Scheduled
        };

        return new MachineSchedulePlannerAppointment
        {
            Id = segment is not null ? $"seg-{segment.Uid}-{fragmentNo}" : $"wo-{job.OperationId}-{fragmentNo}",
            Subject = subject,
            Description = details,
            Location = segment is not null ? $"segment:{segment.Uid}" : $"operation:{job.OperationId}",
            Start = start,
            End = end,
            ResourceId = job.MachineCode,
            WorkOrderId = job.WorkOrderId,
            OperationId = job.OperationId,
            WorkOrderMachineId = job.WorkOrderMachineId,
            SegmentId = segment?.Uid,
            WorkOrderNo = job.WorkOrderNo,
            MachineCode = job.MachineCode,
            SegmentKind = segmentKind,
            PinPolicy = segment?.PinPolicy ?? ProductionMachineSchedulePinPolicies.Auto,
            PinSlotKey = segment?.PinSlotKey,
            RequestedWindowStart = segment?.RequestedWindowStartDateTime,
            RequestedWindowEnd = segment?.RequestedWindowEndDateTime,
            PlannedOutputQty = segment?.PlannedOutputQty ?? job.PlannedQuantity,
            OutputUom = segment?.OutputUom ?? job.OutputUom,
            IsLocked = job.IsLocked,
            IsLate = job.IsLateToRequiredDate,
            // Execution lock is the strongest visual signal. Otherwise the business segment kind
            // gets its permanent color, then lateness for a plain scheduled fragment.
            LabelId = job.IsLocked
                ? MachineSchedulePlannerLabelIds.ExecutionLocked
                : segmentLabelId != MachineSchedulePlannerLabelIds.Scheduled
                    ? segmentLabelId
                    : job.IsLateToRequiredDate
                        ? MachineSchedulePlannerLabelIds.LateToRequiredDate
                        : MachineSchedulePlannerLabelIds.Scheduled,
            IsMaintenance = false
        };
    }

    private static IReadOnlyList<TimeInterval>? TryResolveConsumedIntervals(
        MachineSchedulePlannerJob job,
        IReadOnlyDictionary<string, ScheduleMachineData> calendars)
    {
        if (!calendars.TryGetValue(job.MachineCode, out var calendar)
            || job.PlannedCompletion <= job.PlannedStart)
            return null;

        // Match WorkOrderScheduleCalculator.PlaceOperationAsync exactly. Avoid converting
        // second-based components to decimal minutes and back before asking the canonical placer.
        var duration = TimeSpan.FromSeconds((double)(job.SetupSeconds + job.ConversionSeconds + job.QueueSeconds))
            + TimeSpan.FromMinutes((double)job.PlannedRunMinutes);
        var direction = job.IsBackwardScheduled ? ScheduleDirection.Backward : ScheduleDirection.Forward;
        var anchor = direction == ScheduleDirection.Forward ? job.PlannedStart : job.PlannedCompletion;
        try
        {
            var result = ProductionCalendarScheduler.ScheduleMachine(calendar, anchor, duration, direction);
            return result.ActualStart == job.PlannedStart && result.ActualCompletion == job.PlannedCompletion
                ? result.ConsumedIntervals
                : null;
        }
        catch (ScheduleFailureException)
        {
            return null;
        }
    }

    private static async Task<LoadedMachineCalendars> LoadMachineCalendarsAsync(
        AppDbContext db,
        string companyCode,
        IReadOnlyList<string> machineCodes,
        DateOnly horizonStart,
        DateOnly horizonEnd,
        CancellationToken ct)
    {
        if (machineCodes.Count == 0)
            return new LoadedMachineCalendars(
                new Dictionary<string, ScheduleMachineData>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<DateOnly, string?>(),
                [],
                []);

        // Load all visible machine calendars in batches. The read model must not issue a query per bar
        // or per resource, and the only date span is the visible window plus overnight ownership.
        // Every IN list is chunked so a 3,000-operation board never exceeds SQL parameter limits.
        var start = horizonStart.ToDateTime(TimeOnly.MinValue);
        var end = horizonEnd.ToDateTime(TimeOnly.MaxValue);
        var calendars = new List<PrShiftCalendar>();
        foreach (var machineBatch in machineCodes.Chunk(800))
        {
            calendars.AddRange(await db.PrShiftCalendars.AsNoTracking()
                .Where(x => x.CompCode == companyCode && machineBatch.Contains(x.MachineCode)
                    && x.Dt >= start && x.Dt <= end)
                .ToListAsync(ct));
        }

        var holidayRows = await db.PrHolidays.AsNoTracking()
            .Where(x => x.DateOff != null && x.DateOff >= start && x.DateOff <= end)
            .ToListAsync(ct);
        var holidaysByDate = holidayRows
            .Where(x => x.DateOff.HasValue)
            .GroupBy(x => DateOnly.FromDateTime(x.DateOff!.Value))
            .ToDictionary(
                g => g.Key,
                g => Normalize(g.Select(x => x.Description).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d))));

        var groupCodes = calendars.Where(x => CalendarYearFingerprint.NormalizeDateCd(x.DateCd) == "W"
                && !string.IsNullOrWhiteSpace(x.ShfGrpCd))
            .Select(x => x.ShfGrpCd!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var shiftsByGroup = new Dictionary<string, ShiftGroupSource>(StringComparer.OrdinalIgnoreCase);
        if (groupCodes.Count != 0)
        {
            var groupRows = new List<PrShiftGroup>();
            foreach (var groupBatch in groupCodes.Chunk(800))
            {
                groupRows.AddRange(await db.PrShiftGroups.AsNoTracking()
                    .Where(x => x.CompCode == companyCode && groupBatch.Contains(x.ShfGrpCd))
                    .ToListAsync(ct));
            }
            var shiftCodes = groupRows.Select(x => x.ShiftCd).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var shiftRows = new List<PrShift>();
            var breaks = new List<PrShiftBreak>();
            foreach (var shiftBatch in shiftCodes.Chunk(800))
            {
                shiftRows.AddRange(await db.PrShifts.AsNoTracking()
                    .Where(x => x.CompCode == companyCode && shiftBatch.Contains(x.ShiftCd))
                    .ToListAsync(ct));
                breaks.AddRange(await db.PrShiftBreaks.AsNoTracking()
                    .Where(x => x.CompCode == companyCode && shiftBatch.Contains(x.ShiftCd))
                    .ToListAsync(ct));
            }
            var shiftByCode = shiftRows.ToDictionary(x => x.ShiftCd, StringComparer.OrdinalIgnoreCase);
            var breaksByCode = breaks.GroupBy(x => x.ShiftCd, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => (IReadOnlyList<PrShiftBreak>)x.ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (var group in groupRows.GroupBy(x => x.ShfGrpCd, StringComparer.OrdinalIgnoreCase))
            {
                var definitions = new List<ShiftSourceDefinition>();
                foreach (var member in group)
                {
                    if (!shiftByCode.TryGetValue(member.ShiftCd, out var shift))
                        continue;
                    var childBreaks = breaksByCode.TryGetValue(shift.ShiftCd, out var rows) ? rows : [];
                    definitions.Add(new ShiftSourceDefinition
                    {
                        ShiftCd = shift.ShiftCd,
                        ShiftDescription = Normalize(shift.ShiftDes),
                        Start = ShiftTimeCalculator.FromLegacyDateTime(shift.StartTm) ?? default,
                        End = ShiftTimeCalculator.FromLegacyDateTime(shift.EndTm) ?? default,
                        Breaks = PrShiftBreakMapper.ResolveBreaks(shift, childBreaks)
                    });
                }
                shiftsByGroup[group.Key] = new ShiftGroupSource { ShiftGroupCode = group.Key, Shifts = definitions };
            }
        }

        var maintenanceStart = horizonStart.ToDateTime(TimeOnly.MinValue).AddDays(-1);
        var maintenanceEnd = horizonEnd.ToDateTime(TimeOnly.MaxValue).AddDays(1);
        var preventives = new List<PrPreventive>();
        foreach (var machineBatch in machineCodes.Chunk(800))
        {
            preventives.AddRange(await db.PrPreventives.AsNoTracking()
                .Where(x => x.CompCode == companyCode && machineBatch.Contains(x.MachineCd)
                    && x.Status == PreventiveStatuses.Planned
                    && x.DownDt >= maintenanceStart && x.DownDt <= maintenanceEnd)
                .ToListAsync(ct));
        }

        var downtimes = await MachineDowntimeWindowReader.LoadAsync(
            db, companyCode, machineCodes, maintenanceStart, maintenanceEnd, ct);

        var results = new Dictionary<string, ScheduleMachineData>(StringComparer.OrdinalIgnoreCase);
        foreach (var machineCode in machineCodes)
        {
            var calendar = calendars.Where(x => string.Equals(x.MachineCode, machineCode, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => DateOnly.FromDateTime(x.Dt))
                .ToDictionary(
                    group => group.Key,
                    group => new CalendarDayRow
                    {
                        OperationalDate = group.Key,
                        DateCd = CalendarYearFingerprint.NormalizeDateCd(group.First().DateCd),
                        ShfGrpCd = group.First().ShfGrpCd
                    });
            var machineGroupCodes = calendar.Values
                .Where(x => x.DateCd == "W" && !string.IsNullOrWhiteSpace(x.ShfGrpCd))
                .Select(x => x.ShfGrpCd!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var machineShifts = shiftsByGroup.Where(x => machineGroupCodes.Contains(x.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
            var windows = new List<PreventiveWindow>();
            foreach (var row in preventives.Where(x => string.Equals(x.MachineCd, machineCode, StringComparison.OrdinalIgnoreCase)))
            {
                if (!PreventiveWindowNormalizer.TryNormalize(row.DownDt, row.StartTm, row.EndTm, out var normalized, out _))
                    continue;
                windows.Add(new PreventiveWindow
                {
                    Start = DateTime.SpecifyKind(normalized.WindowStart, DateTimeKind.Unspecified),
                    End = DateTime.SpecifyKind(normalized.WindowEnd, DateTimeKind.Unspecified)
                });
            }

            // Master maintenance downtime is blocking capacity, not decoration on the board.
            // The board and the scheduler must agree on the same unavailable intervals.
            foreach (var downtime in downtimes.Where(x => string.Equals(
                x.MachineCode, machineCode, StringComparison.OrdinalIgnoreCase)))
            {
                windows.Add(new PreventiveWindow { Start = downtime.Start, End = downtime.End });
            }

            try
            {
                results[machineCode] = ProductionCalendarScheduler.BuildScheduleData(
                    machineCode, calendar, machineShifts, windows);
            }
            catch (ScheduleFailureException)
            {
                // A malformed calendar remains visible on the board as unverified work.
            }
        }
        return new LoadedMachineCalendars(results, holidaysByDate, preventives, downtimes);
    }

    private static IReadOnlyList<MachineSchedulePlannerCalendarBand> BuildCalendarBands(
        string machineCode,
        DateTime windowStart,
        DateTime windowEnd,
        ScheduleMachineData? calendar,
        IReadOnlyDictionary<DateOnly, string?> holidaysByDate,
        IReadOnlyList<PrPreventive> preventives,
        IReadOnlyList<MachineDowntimeWindow> downtimes)
    {
        var bands = new List<MachineSchedulePlannerCalendarBand>();

        void AddClippedBand(
            DateTime rawStart,
            DateTime rawEnd,
            string kind,
            bool isProductive,
            bool isHardUnavailable,
            string? holidayName = null,
            string? shiftGroupCode = null,
            string? shiftCode = null,
            string? shiftDescription = null,
            string? reasonCode = null,
            string? description = null)
        {
            var start = DateTime.SpecifyKind(rawStart < windowStart ? windowStart : rawStart, DateTimeKind.Unspecified);
            var end = DateTime.SpecifyKind(rawEnd > windowEnd ? windowEnd : rawEnd, DateTimeKind.Unspecified);
            if (end <= start)
                return;
            bands.Add(new MachineSchedulePlannerCalendarBand
            {
                Start = start,
                End = end,
                BandKind = kind,
                IsProductive = isProductive,
                IsHardUnavailable = isHardUnavailable,
                HolidayName = holidayName,
                ShiftGroupCode = shiftGroupCode,
                ShiftCode = shiftCode,
                ShiftDescription = shiftDescription,
                ReasonCode = reasonCode,
                Description = description
            });
        }

        static DateTime MinutesToDateTime(DateOnly d, int minutesFromMidnight)
        {
            var days = minutesFromMidnight / 1440;
            var rem = minutesFromMidnight % 1440;
            return d.AddDays(days).ToDateTime(TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(rem)), DateTimeKind.Unspecified);
        }

        var firstDate = DateOnly.FromDateTime(windowStart).AddDays(-1);
        var lastDate = DateOnly.FromDateTime(windowEnd).AddDays(1);
        for (var date = firstDate; date <= lastDate; date = date.AddDays(1))
        {
            var dayStart = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            var dayEnd = date.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            CalendarDayRow? dayRow = null;
            calendar?.CalendarByDate.TryGetValue(date, out dayRow);

            if (holidaysByDate.TryGetValue(date, out var holidayName))
            {
                AddClippedBand(
                    dayStart,
                    dayEnd,
                    MachineSchedulePlannerCalendarBandKind.PublicHoliday,
                    isProductive: false,
                    isHardUnavailable: true,
                    holidayName: holidayName ?? "Public holiday",
                    description: holidayName ?? "Public holiday");
                continue;
            }

            if (dayRow is null)
                continue;

            if (string.Equals(dayRow.DateCd, "H", StringComparison.OrdinalIgnoreCase))
            {
                AddClippedBand(
                    dayStart,
                    dayEnd,
                    MachineSchedulePlannerCalendarBandKind.PublicHoliday,
                    isProductive: false,
                    isHardUnavailable: true,
                    holidayName: "Holiday",
                    description: "Holiday");
                continue;
            }

            if (!string.Equals(dayRow.DateCd, "W", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(dayRow.ShfGrpCd)
                || calendar?.ShiftGroups.TryGetValue(dayRow.ShfGrpCd, out var group) != true)
            {
                AddClippedBand(
                    dayStart,
                    dayEnd,
                    MachineSchedulePlannerCalendarBandKind.OffDay,
                    isProductive: false,
                    isHardUnavailable: false,
                    description: "Off day");
                continue;
            }

            foreach (var shift in group.Shifts)
            {
                foreach (var fragment in ProductionCalendarScheduler.BuildShiftWorkingFragments(date, shift))
                {
                    AddClippedBand(
                        fragment.Start,
                        fragment.End,
                        MachineSchedulePlannerCalendarBandKind.WorkingShift,
                        isProductive: true,
                        isHardUnavailable: false,
                        shiftGroupCode: group.ShiftGroupCode,
                        shiftCode: shift.ShiftCd,
                        shiftDescription: shift.ShiftDescription,
                        description: string.IsNullOrWhiteSpace(shift.ShiftDescription)
                            ? $"Shift {shift.ShiftCd}"
                            : $"{shift.ShiftCd} · {shift.ShiftDescription}");
                }

                foreach (var brk in ErpWeb.Core.Planning.ShiftTimeCalculator.ExpandBreakSegments(shift.Start, shift.End, shift.Breaks))
                {
                    AddClippedBand(
                        MinutesToDateTime(date, brk.Start),
                        MinutesToDateTime(date, brk.EndExclusive),
                        MachineSchedulePlannerCalendarBandKind.ShiftBreak,
                        isProductive: false,
                        isHardUnavailable: false,
                        shiftGroupCode: group.ShiftGroupCode,
                        shiftCode: shift.ShiftCd,
                        shiftDescription: shift.ShiftDescription,
                        description: $"Break · {shift.ShiftCd}");
                }
            }
        }

        foreach (var row in preventives.Where(x => string.Equals(x.MachineCd, machineCode, StringComparison.OrdinalIgnoreCase)))
        {
            if (!PreventiveWindowNormalizer.TryNormalize(row.DownDt, row.StartTm, row.EndTm, out var normalized, out _))
                continue;
            AddClippedBand(
                normalized.WindowStart,
                normalized.WindowEnd,
                MachineSchedulePlannerCalendarBandKind.Preventive,
                isProductive: false,
                isHardUnavailable: true,
                reasonCode: Normalize(row.ReasonCd),
                description: Normalize(row.Remark) ?? "Planned preventive maintenance");
        }

        foreach (var downtime in downtimes.Where(x => string.Equals(x.MachineCode, machineCode, StringComparison.OrdinalIgnoreCase)))
        {
            var bandKind = downtime.MaintenanceType.Trim().ToUpperInvariant() switch
            {
                PrMaintenanceTypes.Breakdown => MachineSchedulePlannerCalendarBandKind.Breakdown,
                PrMaintenanceTypes.Service => MachineSchedulePlannerCalendarBandKind.Service,
                _ => MachineSchedulePlannerCalendarBandKind.Repair
            };
            var desc = downtime.IsOpenEnded
                ? $"{downtime.MaintenanceType} (open-ended)"
                : $"{downtime.MaintenanceType} ({downtime.MaintenanceStatus})";
            AddClippedBand(
                downtime.Start,
                downtime.End,
                bandKind,
                isProductive: false,
                isHardUnavailable: true,
                reasonCode: downtime.MaintenanceType,
                description: desc);
        }

        return bands
            .OrderBy(x => x.Start)
            .ThenBy(x => x.End)
            .ThenBy(x => x.BandKind, StringComparer.Ordinal)
            .ToList();
    }

    private sealed record LoadedMachineCalendars(
        Dictionary<string, ScheduleMachineData> Schedules,
        IReadOnlyDictionary<DateOnly, string?> HolidaysByDate,
        IReadOnlyList<PrPreventive> Preventives,
        IReadOnlyList<MachineDowntimeWindow> Downtimes);

    private static (DateTime Start, DateTime End) NormalizeWindow(DateTime start, DateTime end)
    {
        if (start == default)
        {
            var today = DateTime.Today;
            var mondayOffset = ((int)today.DayOfWeek + 6) % 7;
            start = today.AddDays(-mondayOffset);
        }
        start = DateTime.SpecifyKind(start.Date, DateTimeKind.Unspecified);
        end = end <= start ? start.AddDays(7) : DateTime.SpecifyKind(end.Date, DateTimeKind.Unspecified);
        if (end <= start)
            end = start.AddDays(7);
        if ((end - start).TotalDays > MaxWindowDays)
            end = start.AddDays(MaxWindowDays);
        return (start, end);
    }

    private static MachineSchedulePlannerInterval ToInterval(TimeInterval interval) => new()
    {
        Start = interval.Start,
        End = interval.End
    };

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Suffix(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : $" — {value}";

    private sealed class MachineMasterRow
    {
        public string MachineCode { get; init; } = string.Empty;
        public string? Description { get; init; }
    }

    private sealed class PreventiveRow
    {
        public long Uid { get; init; }
        public string MachineCode { get; init; } = string.Empty;
        public DateTime DownDt { get; init; }
        public DateTime StartTm { get; init; }
        public DateTime EndTm { get; init; }
        public string? ReasonCd { get; init; }
        public string? Remark { get; init; }
    }

    private sealed class MachineSchedulePlannerDemandRow
    {
        public long WorkOrderId { get; init; }
        public bool IsActive { get; init; }
        public long DeliveryRequestId { get; init; }
        public string DeliveryRequestNo { get; init; } = string.Empty;
        public string DeliveryRequestStatus { get; init; } = string.Empty;
        public DateTime RequiredDate { get; init; }
        public string? Priority { get; init; }
        public string? ProjectCode { get; init; }
        public string? WarehouseCode { get; init; }
    }
}
