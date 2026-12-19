using System.Globalization;
using DevExpress.Blazor;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Planning;
using ErpWeb.Core.Production;
using ErpWeb.Core.Security;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.UI.Components.Pages;
using ErpWeb.UI.Planning.Masters;
using Microsoft.AspNetCore.Components;
using Timer = System.Timers.Timer;

namespace ErpWeb.UI.Planning.WorkOrders;

public partial class PrWorkOrderEntry : PageBase, IDisposable
{
    [Parameter] public string Mode { get; set; } = "view";
    [Parameter] public string? WorkOrderNo { get; set; }

    [Inject] private IProductionWorkOrderService WorkOrders { get; set; } = default!;
    [Inject] private IPrProductDefService ProductDefs { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;

    private string? _loadedKey;
    private string? _selectedProductDescription;
    private string? _selectedProductUom;
    private string? _savedInputFingerprint;
    private string? _previewInputFingerprint;
    private Timer? _autoPreviewTimer;
    private int _autoPreviewVersion;
    private bool _disposed;

    protected bool IsLoading = true;
    protected bool IsSubmitting;
    protected bool IsAutoPreviewing;
    protected bool ReleaseConfirmVisible;
    protected bool CancelConfirmVisible;
    protected bool DeleteConfirmVisible;
    protected bool ReopenConfirmVisible;
    protected bool HelpVisible;
    protected bool CostingInfoVisible;
    protected bool RefreshVisible;
    protected bool ChangeDefinitionVisible;
    protected bool MachineSwitchVisible;
    protected bool MaterialChangeVisible;
    protected bool DeliveryRequestPickerVisible;
    protected ProductionWorkOrderDeliveryRequestLookupRow? SelectedDeliveryRequest;
    protected string RefreshReason = string.Empty;
    protected string ChangeDefinitionReason = string.Empty;
    protected string? SelectedChangeDefinitionCode;
    protected bool IsLoadingChangePreview;
    protected ProductionWorkOrderRefreshPreview? RefreshPreviewModel;
    protected ProductionWorkOrderChangeDefinitionPreview? ChangeDefinitionPreviewModel;

    // Switch machine modal state
    protected ProductionWorkOrderOperationVm? MachineSwitchOperation;
    protected IReadOnlyList<ProductionWorkOrderMachineCandidateVm> MachineCandidates { get; set; } = [];
    protected string? SelectedSwitchMachineCode;
    protected decimal SwitchCycleSeconds;
    protected decimal SwitchOutputPerCycle = 1m;
    protected string SwitchMachineReason = string.Empty;

    // Replace material modal state
    protected ProductionWorkOrderMaterialVm? MaterialChangeSource;
    protected IReadOnlyList<ProductionWorkOrderMaterialAlternateVm> MaterialAlternates { get; set; } = [];
    protected long? SelectedAlternateBomLineId;
    protected string ReplaceMode = "stock"; // "alternate" | "stock"
    protected string? ReplacementStockCode;
    protected string? ReplacementStockDescription;
    protected string? ReplacementStockUom;
    protected decimal ReplacementQtyPerParent = 1m;
    protected string? ReplacementWarehouseCode;
    protected string ReplaceMaterialReason = string.Empty;

    // Pending initial overrides for New mode (before first save)
    protected Dictionary<string, ProductionWorkOrderInitialMachineOverride> PendingMachineOverrides { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    protected Dictionary<string, ProductionWorkOrderInitialMaterialOverride> PendingMaterialOverrides { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    protected IReadOnlyList<DefinitionOption> DefinitionOptions { get; set; } = [];
    protected IReadOnlyList<DefinitionOption> ChangeDefinitionOptions { get; set; } = [];
    protected bool ConfirmDiscardVisible;
    protected bool ConcurrencyVisible;
    protected bool CanAdd;
    protected bool CanEdit;
    protected bool CanRelease;
    protected bool CanCancel;
    protected bool CanDelete;
    protected bool CanReopen;
    protected bool CanAccessMaterialIssue;
    protected bool CanAddMaterialIssue;
    protected int ActiveTabIndex;
    protected bool InputsExpanded = true;
    protected bool ShowMaterialDetails;
    protected bool ShowMachineDetails;
    protected bool ShowWorkStepDetails;
    protected string? SelectedStageFilter;
    protected string? SelectedStepFilter;
    protected string? StatusMessage;
    protected string? PopupErrorMessage;
    protected string CancellationReason = string.Empty;
    protected string ReopenReason = string.Empty;
    protected Dictionary<string, string> ValidationErrors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    protected ProductionWorkOrderDraftRequest Request { get; set; } = NewRequest();
    protected ProductionWorkOrderDetail? DetailModel { get; set; }
    protected ProductionWorkOrderPreview? PreviewModel { get; set; }

    protected IReadOnlyList<Option> DirectionOptions { get; } =
    [
        new(ProductionSchedulingDirections.Forward, "I know the start date"),
        new(ProductionSchedulingDirections.Backward, "I know the finish date")
    ];

    protected IReadOnlyList<Option> SourceOptions { get; } =
    [
        new(ProductionSourceTypes.Manual, "Entered directly")
    ];

    protected bool IsNewMode => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsEditMode => string.Equals(Mode, "edit", StringComparison.OrdinalIgnoreCase);
    protected bool IsViewMode => !IsNewMode && !IsEditMode;
    protected bool IsDraft => DetailModel is null || DetailModel.Status == ProductionWorkOrderStatuses.Draft;
    protected bool IsReleased => DetailModel?.Status == ProductionWorkOrderStatuses.Released;
    protected bool IsInProgress => DetailModel?.Status == ProductionWorkOrderStatuses.InProgress;
    protected bool CanEditFields => !IsLoading && IsDraft &&
        ((IsNewMode && CanAdd) || (IsEditMode && CanEdit));
    /// <summary>Format 1/2 drafts must Refresh before any input/structural edits.</summary>
    protected bool NeedsDefinitionUpgrade =>
        DetailModel is not null && IsDraft && !IsCurrentSnapshot;
    protected bool CanEditInputs => CanEditFields && !NeedsDefinitionUpgrade;
    protected bool IsNewDeliveryRequestMode => IsNewMode && SelectedDeliveryRequest is not null;
    protected bool CanEditDefinition => IsNewMode && CanEditInputs && !IsNewDeliveryRequestMode;
    protected bool CanEditProduct => IsNewMode && CanEditInputs && !IsNewDeliveryRequestMode;
    protected bool CanEditSourceType => IsNewMode && CanEditInputs;
    protected bool ShowPreviewAction => IsNewMode || !IsDeliveryRequestSource;
    protected bool CanOpenEdit => IsViewMode && IsDraft && CanEdit && DetailModel is not null;
    protected bool CanReopenForEdit => IsViewMode
        && DetailModel is { Status: ProductionWorkOrderStatuses.Released }
        && CanEdit
        && CanReopen;
    protected bool CanQuickEditReleased =>
        !IsLoading
        && !IsSubmitting
        && IsReleased
        && IsCurrentSnapshot
        && CanEdit
        && CanRelease;
    protected bool CanReleaseAction =>
        !IsLoading
        && !IsSubmitting
        && CanRelease
        && (
            (IsNewMode && CanAdd)
            || (DetailModel is { Status: ProductionWorkOrderStatuses.Draft }
                && IsCurrentSnapshot
                && (!HasUnsavedInputChanges || CanEdit))
        );
    protected bool IsCurrentSnapshot =>
        DetailModel is not null
        && DetailModel.SnapshotFormatVersion >= ProductionSnapshotFormatVersions.Current
        && DetailModel.SnapshotHashVersion >= ProductionSnapshotHashVersions.Current;
    protected bool CanCancelAction => DetailModel is { Status: ProductionWorkOrderStatuses.Draft } && CanCancel;
    protected bool CanDeleteAction =>
        DetailModel is { Status: ProductionWorkOrderStatuses.Draft }
        && CanDelete
        && !IsSubmitting;
    protected bool CanIssueMaterials => DetailModel is not null
        && DetailModel.Status is ProductionWorkOrderStatuses.Released or ProductionWorkOrderStatuses.InProgress
        && CanAccessMaterialIssue;
    protected bool CanStartMaterialIssue => CanIssueMaterials && CanAddMaterialIssue && !IsSubmitting;
    protected bool CanSaveDraft => CanEditInputs && !IsSubmitting;
    protected bool CanRefreshDefinition => CanEditFields
        && DetailModel is not null
        && !IsSubmitting;
    protected bool CanChangeDefinition => CanEditFields
        && IsCurrentSnapshot
        && DetailModel is not null
        && !IsSubmitting;
    protected bool IsBackwardSchedule => string.Equals(
        Request.SchedulingDirection, ProductionSchedulingDirections.Backward, StringComparison.Ordinal);

    protected string PageHeading => IsNewMode ? "New Work Order"
        : IsEditMode ? "Edit Work Order"
        : "View Work Order";
    protected string ModeChip => IsNewMode ? "New" : IsEditMode ? "Edit" : "View";
    protected string CurrentStatus => DetailModel?.Status ?? ProductionWorkOrderStatuses.Draft;
    protected string? CurrentWorkOrderNo => DetailModel?.WorkOrderNo ?? Request.WorkOrderNo;
    protected int? CurrentBomVersion => PreviewModel?.SourceBomVersion
        ?? (RequestMatchesSavedIdentity ? DetailModel?.SourceBomVersion : null);
    protected int? CurrentSnapshotRevision => DetailModel?.SnapshotRevision;
    protected string CurrentDefinitionCode => PreviewModel?.SourceDefinitionCode
        ?? DetailModel?.SourceDefinitionCode
        ?? Request.DefinitionCode
        ?? string.Empty;
    protected string? CurrentDefinitionName => PreviewModel?.SourceDefinitionName
        ?? DetailModel?.SourceDefinitionName
        ?? DefinitionOptions.FirstOrDefault(x =>
            string.Equals(x.Code, CurrentDefinitionCode, StringComparison.OrdinalIgnoreCase))?.Name;
    protected string DefinitionHeroChip
    {
        get
        {
            var code = CurrentDefinitionCode;
            if (string.IsNullOrWhiteSpace(code))
            {
                return string.Empty;
            }

            return CurrentBomVersion is int version ? $"{code} · v{version}" : code;
        }
    }
    protected string DefinitionDisplayLabel
    {
        get
        {
            var code = CurrentDefinitionCode;
            if (string.IsNullOrWhiteSpace(code))
            {
                return "—";
            }

            var name = string.IsNullOrWhiteSpace(CurrentDefinitionName) ? code : $"{CurrentDefinitionName} ({code})";
            return CurrentBomVersion is int version ? $"{name} · v{version}" : name;
        }
    }
    protected bool HasUnsavedInputChanges => !IsViewMode
        && !IsLoading
        && _savedInputFingerprint is not null
        && !string.Equals(_savedInputFingerprint, InputFingerprint(), StringComparison.Ordinal);
    protected bool IsPreviewCurrent => PreviewModel is not null
        && string.Equals(_previewInputFingerprint, InputFingerprint(), StringComparison.Ordinal);
    protected bool RequestMatchesSavedProduct => DetailModel is not null
        && string.Equals(Request.ProductCode?.Trim(), DetailModel.ProductCode, StringComparison.OrdinalIgnoreCase);
    protected bool RequestMatchesSavedIdentity => RequestMatchesSavedProduct
        && string.Equals(
            (Request.DefinitionCode ?? string.Empty).Trim(),
            DetailModel?.SourceDefinitionCode ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
    protected string CurrentProductDescription => PreviewModel?.ProductDescription
        ?? _selectedProductDescription
        ?? (RequestMatchesSavedIdentity ? DetailModel?.ProductDescription : null)
        ?? string.Empty;
    protected string CurrentOutputUom => PreviewModel?.OutputUom
        ?? _selectedProductUom
        ?? (RequestMatchesSavedIdentity ? DetailModel?.OutputUom : null)
        ?? string.Empty;
    protected string SnapshotState => WorkOrderEntryText.PlanState(
        DetailModel is not null, NeedsDefinitionUpgrade, HasUnsavedInputChanges, PreviewModel is not null, IsPreviewCurrent);
    protected string NextStepText => WorkOrderEntryText.NextStep(
        CurrentStatus, NeedsDefinitionUpgrade, HasUnsavedInputChanges, PreviewModel is not null, IsPreviewCurrent,
        CanEditInputs, CanOpenEdit, CanReleaseAction);

    protected IReadOnlyList<string> SnapshotWarnings
    {
        get
        {
            if (NeedsDefinitionUpgrade)
            {
                return
                [
                    "Update this order from its production setup before editing or sending it to production again."
                ];
            }

            var warnings = PreviewModel?.Warnings ?? [];
            if (PreviewModel is not null && !IsPreviewCurrent && !IsAutoPreviewing)
            {
                return
                [
                    "Your details changed after this preview. Recalculate to see the latest materials and dates.",
                    .. warnings
                ];
            }

            if (PreviewModel is null && HasUnsavedInputChanges)
            {
                return [CanRelease
                    ? "You have unsaved changes. Save draft to keep them, or Send to production to save and send."
                    : "You have unsaved changes. Save draft to keep them for later."];
            }

            return warnings;
        }
    }

    protected IReadOnlyList<ProductionWorkOrderRouteStepVm> RouteRows =>
        PreviewModel?.RouteSteps ?? DetailModel?.RouteSteps ?? [];
    protected IReadOnlyList<ProductionWorkOrderMaterialVm> MaterialRows =>
        PreviewModel?.Materials ?? DetailModel?.Materials ?? [];
    protected IReadOnlyList<ProductionWorkOrderOperationVm> OperationRows =>
        PreviewModel?.Operations ?? DetailModel?.Operations ?? [];

    protected IReadOnlyList<Option> StepFilterOptions
    {
        get
        {
            var list = new List<Option> { new(string.Empty, "All work steps") };
            foreach (var op in OperationRows)
            {
                var label = string.IsNullOrWhiteSpace(op.OperationDescription)
                    ? $"{op.ProcessSequence}. {op.OperationCode}"
                    : $"{op.ProcessSequence}. {op.OperationCode} — {op.OperationDescription}";
                list.Add(new Option(op.OperationCode, label));
            }
            return list;
        }
    }

    protected IReadOnlyList<ProductionWorkOrderOperationVm> VisibleOperationRows =>
        string.IsNullOrWhiteSpace(SelectedStepFilter)
            ? OperationRows
            : OperationRows.Where(x => string.Equals(x.OperationCode, SelectedStepFilter, StringComparison.OrdinalIgnoreCase)).ToList();

    protected IReadOnlyList<ProductionWorkOrderMaterialVm> VisibleMaterialRows =>
        string.IsNullOrWhiteSpace(SelectedStepFilter)
            ? MaterialRows
            : MaterialRows.Where(x => string.Equals(x.ConsumingOperationCode, SelectedStepFilter, StringComparison.OrdinalIgnoreCase)).ToList();

    protected IReadOnlyList<ProductionWorkOrderMachineVm> VisibleMachineRows =>
        VisibleOperationRows.SelectMany(o => o.Machines).ToList();

    protected IReadOnlyList<ProductionWorkOrderLabourVm> VisibleLabourRows =>
        VisibleOperationRows.SelectMany(o => o.Labours.Concat(o.Machines.SelectMany(m => m.Labours))).ToList();

    protected int MaterialShortageCount => MaterialRows.Count(IsMaterialShort);

    protected IReadOnlyList<ProductionAuditEventVm> AuditRows => DetailModel?.AuditEvents ?? [];
    protected decimal GoodQty => DetailModel?.GoodQty ?? 0m;
    protected decimal RemainingQty => DetailModel?.RemainingQty ?? Request.PlannedQty;
    protected string SnapshotFormatLabel => DetailModel is null
        ? "—"
        : DetailModel.IsLegacySnapshot
            ? $"Legacy v{DetailModel.SnapshotFormatVersion}"
            : $"v{DetailModel.SnapshotFormatVersion} / hash v{DetailModel.SnapshotHashVersion}";
    protected bool UsesAbsorbedConversionCost => DetailModel is not null
        && ProductionSnapshotHashVersions.UsesAbsorbedConversionCost(DetailModel.SnapshotHashVersion);
    protected bool IsLegacyV3Snapshot => DetailModel is not null
        && DetailModel.SnapshotHashVersion == ProductionSnapshotHashVersions.RouteOutputContractV3;
    protected bool IsLegacyV3Executable => IsLegacyV3Snapshot
        && DetailModel!.Status is ProductionWorkOrderStatuses.Released or ProductionWorkOrderStatuses.InProgress;

    protected ProductionWorkOrderMachineCandidateVm? SelectedSwitchMachineCandidate =>
        MachineCandidates.FirstOrDefault(x =>
            string.Equals(x.MachineCode, SelectedSwitchMachineCode, StringComparison.OrdinalIgnoreCase));

    protected bool IsSelectedSwitchMachineAdHoc =>
        SelectedSwitchMachineCandidate is { IsInSetup: false, WorkOrderMachineId: null };

    protected IReadOnlyList<CostingRow> CostingRows => OperationRows.Select(operation =>
    {
        var selectedMachine = operation.Machines.FirstOrDefault(x => x.IsSelected);
        var labourPerOutput = operation.Labours
            .Concat(selectedMachine?.Labours ?? [])
            .Where(x => x.ContributesToPlan
                && string.Equals(x.RateBasis, ProductionLabourRateBases.PerOutputUnit, StringComparison.Ordinal))
            .Sum(x => StockLedgerPrecision.Money(x.Rate));
        labourPerOutput = StockLedgerPrecision.Money(labourPerOutput);
        var machinePerOutput = StockLedgerPrecision.Money(selectedMachine?.CostPerOutputUnit ?? 0m);
        var utilities = StockLedgerPrecision.Money(operation.UtilitiesOverheadCostPerOutputUnit);
        var other = StockLedgerPrecision.Money(operation.OtherCostPerOutputUnit);
        var plannedLabour = StockLedgerPrecision.Money(labourPerOutput * operation.PlannedOutputQty);
        var plannedMachine = StockLedgerPrecision.Money(selectedMachine?.PlannedCostAmount ?? 0m);
        var plannedUtilities = StockLedgerPrecision.Money(utilities * operation.PlannedOutputQty);
        var plannedOther = StockLedgerPrecision.Money(other * operation.PlannedOutputQty);
        var plannedConversion = StockLedgerPrecision.Money(
            plannedLabour + plannedMachine + plannedUtilities + plannedOther);
        return new CostingRow(
            operation.OperationCode,
            operation.ProcessType,
            operation.PlannedOutputQty,
            operation.PlannedOutputUom,
            labourPerOutput,
            machinePerOutput,
            plannedMachine,
            utilities,
            other,
            StockLedgerPrecision.Money(labourPerOutput + machinePerOutput + utilities + other),
            plannedConversion);
    }).ToList();

    protected sealed record CostingRow(
        string OperationCode,
        string ProcessType,
        decimal PlannedOutputQty,
        string? OutputUom,
        decimal LabourPerOutputUnit,
        decimal MachinePerOutputUnit,
        decimal SelectedMachinePlannedCost,
        decimal UtilitiesOverheadPerOutputUnit,
        decimal OtherPerOutputUnit,
        decimal TotalPerOutputUnit,
        decimal PlannedConversionCost);

    protected string DirectionLabel => IsBackwardSchedule ? "Plan back from the finish date" : "Plan ahead from the start date";

    protected void DisplayFriendlyText(GridCustomizeCellDisplayTextEventArgs args)
    {
        if (args.Value is not string value) return;
        args.DisplayText = args.FieldName switch
        {
            "ProcessType" => ProductionSetupText.ProcessType(value),
            "IssueMethod" => ProductionSetupText.IssueMethod(value),
            "SupplySource" => ProductionSetupText.SupplySource(value),
            "FromStatus" or "ToStatus" => WorkOrderEntryText.Status(value),
            "RateBasis" or "EventType" or "CycleQuantityMode" => WorkOrderEntryText.ReadableCode(value),
            _ => args.DisplayText
        };
    }

    protected static ProductionWorkOrderMachineVm? GetSelectedMachine(ProductionWorkOrderOperationVm operation) =>
        operation.Machines.FirstOrDefault(m => m.IsSelected);

    protected static string SelectedMachineLabel(ProductionWorkOrderOperationVm operation)
    {
        if (!PrProcessTypes.SupportsMachine(operation.ProcessType))
        {
            return "Manual / no machine";
        }

        var selected = GetSelectedMachine(operation);
        if (selected is null)
        {
            return "—";
        }

        return string.IsNullOrWhiteSpace(selected.MachineDescription)
            ? selected.MachineCode
            : $"{selected.MachineCode} — {selected.MachineDescription}";
    }

    protected static bool IsMaterialShort(ProductionWorkOrderMaterialVm material) =>
        material.CurrentAvailableQty is decimal avail
        && material.OpenRequirementQty > 0m
        && avail < material.OpenRequirementQty;

    protected static string FormatAlternateOption(ProductionWorkOrderMaterialAlternateVm alt)
    {
        var desc = string.IsNullOrWhiteSpace(alt.ComponentDescription) ? string.Empty : $" — {alt.ComponentDescription}";
        var qty = $"{alt.ComponentQtyPerParent:0.####} {alt.StandardUom}".Trim();
        var stock = alt.CurrentAvailableQty is decimal avail ? $" · Avail: {avail:N4}" : string.Empty;
        return $"{alt.ComponentCode}{desc} ({qty}){stock}";
    }

    protected static string FormatMachineCandidate(ProductionWorkOrderMachineCandidateVm candidate)
    {
        var desc = string.IsNullOrWhiteSpace(candidate.MachineDescription) ? string.Empty : $" — {candidate.MachineDescription}";
        var tag = candidate.IsSelected ? " [Current]"
            : candidate.IsDefault ? " [Usual]"
            : candidate.IsInSetup ? " [Setup]"
            : " [Other process machine]";
        var rate = candidate.MachineRatePerHour > 0m ? $" · {candidate.MachineRatePerHour:N2}/hr" : string.Empty;
        return $"{candidate.MachineCode}{desc}{rate}{tag}";
    }

    protected static string DurationLabel(DateTime? start, DateTime? end)
    {
        if (start is null || end is null || end < start)
        {
            return "—";
        }

        return ((end.Value - start.Value).TotalMinutes).ToString("n0", CultureInfo.InvariantCulture) + " min";
    }

    protected static string OptionalQty(decimal? value) => value is null ? "—" : value.Value.ToString("n4", CultureInfo.InvariantCulture);

    protected string BomBaseLabel
    {
        get
        {
            var qty = PreviewModel?.BomBaseQty
                ?? (RequestMatchesSavedIdentity ? DetailModel?.BomBaseQty : null);
            var uom = PreviewModel?.BomBaseUom
                ?? (RequestMatchesSavedIdentity ? DetailModel?.BomBaseUom : null);
            return qty is null ? "—" : $"{qty.Value:n4} {uom}".Trim();
        }
    }

    protected string SourceLabel => string.IsNullOrWhiteSpace(Request.SourceReference)
        ? WorkOrderEntryText.Source(Request.SourceType)
        : $"{WorkOrderEntryText.Source(Request.SourceType)} · {Request.SourceReference}";
    protected bool IsDeliveryRequestSource =>
        DetailModel?.DeliveryRequestId is not null
        || string.Equals(Request.SourceType, ProductionSourceTypes.DeliveryRequest, StringComparison.OrdinalIgnoreCase);
    protected string DeliveryRequestSoSummary => SelectedDeliveryRequest is null
        ? "—"
        : FormatDeliveryRequestSummary(SelectedDeliveryRequest.PrimarySoNo, SelectedDeliveryRequest.ActiveSoCount);
    protected string DeliveryRequestCustomerSummary => SelectedDeliveryRequest is null
        ? "—"
        : FormatDeliveryRequestSummary(SelectedDeliveryRequest.PrimaryCustomerCode, SelectedDeliveryRequest.ActiveCustomerCount);
    protected decimal DeliveryRequestAvailableQty => PreviewModel?.DeliveryRequestUnplannedQty
        ?? SelectedDeliveryRequest?.ProductionUnplannedQty
        ?? 0m;
    protected string ShortSnapshotHash
    {
        get
        {
            var hash = PreviewModel?.SnapshotHash ?? DetailModel?.SnapshotHash;
            return string.IsNullOrWhiteSpace(hash) ? "—" : hash[..Math.Min(16, hash.Length)] + "…";
        }
    }
    protected string CreatedLabel => AuditLabel(DetailModel?.CreatedDate, DetailModel?.CreatedBy);
    protected string UpdatedLabel => AuditLabel(DetailModel?.ModifiedDate, DetailModel?.ModifiedBy);
    protected string ReleasedLabel => AuditLabel(DetailModel?.ReleasedDate, DetailModel?.ReleasedBy);

    private static string FormatDeliveryRequestSummary(string? primary, int count)
    {
        if (string.IsNullOrWhiteSpace(primary))
        {
            return count > 0 ? $"{count} source(s)" : "—";
        }

        return count > 1 ? $"{primary} +{count - 1}" : primary;
    }

    protected override async Task OnParametersSetAsync()
    {
        CanAdd = await AccessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.Add);
        CanEdit = await AccessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.Edit);
        CanRelease = await AccessRights.CanAsync(MenuCodes.PlanningWorkOrder, ProductionPermissionCodes.Release);
        CanCancel = await AccessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.Cancel);
        CanDelete = await AccessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.Delete);
        CanReopen = await AccessRights.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.Reopen);
        CanAccessMaterialIssue = await AccessRights.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Access);
        CanAddMaterialIssue = await AccessRights.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Add);

        var key = $"{Mode}|{WorkOrderNo}";
        if (string.Equals(key, _loadedKey, StringComparison.OrdinalIgnoreCase) && !IsLoading)
        {
            return;
        }

        _loadedKey = key;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        CancelAutoPreview();
        IsLoading = true;
        ErrorMessage = null;
        StatusMessage = null;
        PopupErrorMessage = null;
        ValidationErrors.Clear();
        PreviewModel = null;
        _previewInputFingerprint = null;
        DeliveryRequestPickerVisible = false;
        SelectedDeliveryRequest = null;
        PendingMachineOverrides.Clear();
        PendingMaterialOverrides.Clear();
        SelectedStepFilter = string.Empty;
        try
        {
            if (IsNewMode)
            {
                DetailModel = null;
                Request = NewRequest();
                DefinitionOptions = [];
                ChangeDefinitionOptions = [];
                _selectedProductDescription = null;
                _selectedProductUom = null;
                _savedInputFingerprint = InputFingerprint();
                InputsExpanded = true;
                return;
            }

            if (string.IsNullOrWhiteSpace(WorkOrderNo))
            {
                ErrorMessage = "Work Order number is required.";
                return;
            }

            var result = await WorkOrders.GetAsync(WorkOrderNo);
            if (!result.Succeeded || result.Data is null)
            {
                ErrorMessage = result.Message ?? "Work Order not found.";
                return;
            }

            ApplyDetail(result.Data);
            await LoadDefinitionOptionsAsync(result.Data.ProductCode, selectDefaultWhenEmpty: false);
            InputsExpanded = IsEditMode;
        }
        finally
        {
            IsLoading = false;
        }
    }

    protected async Task OnProductCodeChanged(string? value)
    {
        Request.ProductCode = value ?? string.Empty;
        PreviewModel = null;
        _previewInputFingerprint = null;
        PendingMachineOverrides.Clear();
        PendingMaterialOverrides.Clear();
        if (!string.Equals(value?.Trim(), DetailModel?.ProductCode, StringComparison.OrdinalIgnoreCase))
        {
            _selectedProductDescription = null;
            _selectedProductUom = null;
        }

        if (IsNewMode)
        {
            await LoadDefinitionOptionsAsync(Request.ProductCode, selectDefaultWhenEmpty: true);
            ScheduleAutoPreview();
        }
    }

    protected async Task OnProductSelectedAsync(IvStockMasterLookupRow row)
    {
        Request.ProductCode = row.ICode;
        _selectedProductDescription = row.IDesc;
        _selectedProductUom = row.StdUom;
        PreviewModel = null;
        _previewInputFingerprint = null;
        PendingMachineOverrides.Clear();
        PendingMaterialOverrides.Clear();
        if (IsNewMode)
        {
            await LoadDefinitionOptionsAsync(row.ICode, selectDefaultWhenEmpty: true);
            await TryAutoPreviewNowAsync();
        }

        await InvokeAsync(StateHasChanged);
    }

    protected async Task OnDefinitionCodeChanged(string? value)
    {
        if (!CanEditDefinition)
        {
            return;
        }

        Request.DefinitionCode = value ?? string.Empty;
        PreviewModel = null;
        _previewInputFingerprint = null;
        PendingMachineOverrides.Clear();
        PendingMaterialOverrides.Clear();
        if (IsNewMode)
        {
            await TryAutoPreviewNowAsync();
        }
    }

    protected void OnPlannedQtyChanged(decimal value)
    {
        Request.PlannedQty = value;
        ScheduleAutoPreview();
    }

    protected void OnSchedulingDirectionChanged(string value)
    {
        Request.SchedulingDirection = value;
        ScheduleAutoPreview();
    }

    protected void OnPlannedStartDateChanged(DateTime value)
    {
        Request.PlannedStartDate = value;
        if (!IsBackwardSchedule)
        {
            ScheduleAutoPreview();
        }
    }

    protected void OnPlannedCompletionDateChanged(DateTime value)
    {
        Request.PlannedCompletionDate = value;
        if (IsBackwardSchedule)
        {
            ScheduleAutoPreview();
        }
    }

    private bool CanAutoPreviewNow() =>
        IsNewMode
        && !IsLoading
        && !IsSubmitting
        && !string.IsNullOrWhiteSpace(Request.ProductCode)
        && !string.IsNullOrWhiteSpace(Request.DefinitionCode)
        && Request.PlannedQty > 0m
        && (IsNewDeliveryRequestMode || DefinitionOptions.Count > 0);

    private void CancelAutoPreview()
    {
        Interlocked.Increment(ref _autoPreviewVersion);
        var timer = Interlocked.Exchange(ref _autoPreviewTimer, null);
        timer?.Stop();
        timer?.Dispose();
    }

    private void ScheduleAutoPreview()
    {
        if (!CanAutoPreviewNow())
        {
            CancelAutoPreview();
            return;
        }

        CancelAutoPreview();
        var version = Volatile.Read(ref _autoPreviewVersion);
        _autoPreviewTimer = new Timer(450) { AutoReset = false };
        _autoPreviewTimer.Elapsed += async (_, _) =>
        {
            if (_disposed || version != Volatile.Read(ref _autoPreviewVersion)) return;
            try
            {
                await InvokeAsync(async () =>
                {
                    if (_disposed || version != Volatile.Read(ref _autoPreviewVersion)) return;
                    await RunPreviewAsync(silent: true, switchTab: false);
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Keep manual preview button available if auto-preview throws unexpectedly.
            }
        };
        _autoPreviewTimer.Start();
    }

    private async Task TryAutoPreviewNowAsync()
    {
        CancelAutoPreview();
        if (CanAutoPreviewNow())
        {
            await RunPreviewAsync(silent: true, switchTab: false);
        }
    }

    protected void OpenDeliveryRequestPicker()
    {
        if (!IsNewMode || !CanAdd || IsSubmitting)
        {
            return;
        }

        DeliveryRequestPickerVisible = true;
    }

    protected async Task OnDeliveryRequestSelectedAsync(ProductionWorkOrderDeliveryRequestLookupRow row)
    {
        if (!IsNewMode || !CanAdd || IsSubmitting)
        {
            return;
        }

        SelectedDeliveryRequest = row;
        Request.SourceType = ProductionSourceTypes.DeliveryRequest;
        Request.SourceReference = row.DeliveryRequestNo;
        Request.ProductCode = row.ProductCode;
        Request.DefinitionCode = string.IsNullOrWhiteSpace(row.DefinitionCode)
            ? PrProductDefinitionCodes.Standard
            : row.DefinitionCode;
        Request.PlannedQty = row.ProductionUnplannedQty;
        Request.PlannedStartDate = row.RequiredDate.Date;
        Request.PlannedCompletionDate = row.RequiredDate.Date;
        Request.SchedulingDirection = ProductionSchedulingDirections.Forward;
        Request.Remark = row.Remark;
        _selectedProductDescription = row.ProductDescription;
        _selectedProductUom = row.ProductionUom;
        PreviewModel = null;
        _previewInputFingerprint = null;
        PendingMachineOverrides.Clear();
        PendingMaterialOverrides.Clear();
        ClearFeedback();

        await LoadDefinitionOptionsAsync(row.ProductCode, selectDefaultWhenEmpty: false);
        await TryAutoPreviewNowAsync();
        await InvokeAsync(StateHasChanged);
    }

    protected void ClearSelectedDeliveryRequest()
    {
        if (!IsNewMode || IsSubmitting)
        {
            return;
        }

        CancelAutoPreview();
        SelectedDeliveryRequest = null;
        DeliveryRequestPickerVisible = false;
        Request = NewRequest();
        DefinitionOptions = [];
        ChangeDefinitionOptions = [];
        PendingMachineOverrides.Clear();
        PendingMaterialOverrides.Clear();
        _selectedProductDescription = null;
        _selectedProductUom = null;
        PreviewModel = null;
        _previewInputFingerprint = null;
        _savedInputFingerprint = InputFingerprint();
        ClearFeedback();
    }

    private ProductionWorkOrderDeliveryRequestRequest BuildDeliveryRequestWorkOrderRequest()
    {
        if (SelectedDeliveryRequest is null)
        {
            throw new InvalidOperationException("A Delivery Request must be selected.");
        }

        return new ProductionWorkOrderDeliveryRequestRequest
        {
            DeliveryRequestId = SelectedDeliveryRequest.DeliveryRequestId,
            PlannedQty = Request.PlannedQty,
            DefinitionCode = Request.DefinitionCode,
            PlannedStartDate = Request.PlannedStartDate,
            PlannedCompletionDate = Request.PlannedCompletionDate,
            SchedulingDirection = Request.SchedulingDirection,
            Remark = Request.Remark,
            DeliveryRequestRowVersion = SelectedDeliveryRequest.RowVersion.ToArray(),
            MachineOverrides = PendingMachineOverrides.Values.ToList(),
            MaterialOverrides = PendingMaterialOverrides.Values.ToList()
        };
    }

    protected Task ProcessPreviewAsync() => RunPreviewAsync(silent: false, switchTab: false);

    private async Task RunPreviewAsync(bool silent, bool switchTab)
    {
        if (IsSubmitting)
        {
            return;
        }

        if (!IsNewDeliveryRequestMode && IsDeliveryRequestSource)
        {
            if (!silent)
            {
                ClearFeedback();
                StatusMessage = "This delivery-request order uses its saved plan. Save draft to update its materials and dates.";
            }
            return;
        }

        IsAutoPreviewing = silent;
        if (!silent)
        {
            IsSubmitting = true;
            ClearFeedback();
        }

        try
        {
            IvMasterOperationResult<ProductionWorkOrderPreview> result;
            if (IsNewDeliveryRequestMode)
            {
                result = await WorkOrders.PreviewFromDeliveryRequestAsync(BuildDeliveryRequestWorkOrderRequest());
            }
            else
            {
                PrepareRequestIdentity();
                result = await WorkOrders.ProcessPreviewAsync(Request);
            }

            if (!result.Succeeded || result.Data is null)
            {
                if (!silent)
                {
                    ApplyFailure(result);
                }
                else
                {
                    ErrorMessage = result.Message;
                }
                return;
            }

            ErrorMessage = null;
            ValidationErrors.Clear();
            PreviewModel = result.Data;
            Request.PlannedQty = result.Data.PlannedQty;
            Request.PlannedStartDate = result.Data.PlannedStartDate;
            Request.PlannedCompletionDate = result.Data.PlannedCompletionDate;
            Request.SchedulingDirection = result.Data.SchedulingDirection;
            if (!string.IsNullOrWhiteSpace(result.Data.SourceDefinitionCode))
            {
                Request.DefinitionCode = result.Data.SourceDefinitionCode;
            }
            _previewInputFingerprint = InputFingerprint();
            _selectedProductDescription = result.Data.ProductDescription;
            _selectedProductUom = result.Data.OutputUom;

            if (!silent)
            {
                StatusMessage = IsNewDeliveryRequestMode
                    ? $"Plan updated for delivery request {SelectedDeliveryRequest!.DeliveryRequestNo}. Preview is not saved yet."
                    : $"Plan updated using {result.Data.SourceDefinitionCode} (v{result.Data.SourceBomVersion}). Preview is not saved yet.";
            }

            if (switchTab)
            {
                ActiveTabIndex = 1;
            }
        }
        finally
        {
            IsAutoPreviewing = false;
            if (!silent)
            {
                IsSubmitting = false;
            }
            await InvokeAsync(StateHasChanged);
        }
    }

    protected async Task SaveDraftAsync()
    {
        CancelAutoPreview();
        IsSubmitting = true;
        ClearFeedback();
        try
        {
            if (NeedsDefinitionUpgrade)
            {
                ErrorMessage =
                    "Update this order from its production setup before editing or sending it to production again.";
                return;
            }

            var saved = await PersistDraftHeaderOrCreateAsync();
            if (!saved)
            {
                return;
            }
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private async Task<bool> PersistDraftHeaderOrCreateAsync(bool silentSuccess = false)
    {
        PrepareRequestIdentity();
        var wasNew = IsNewMode;
        IvMasterOperationResult<ProductionWorkOrderDetail> result;
        if (wasNew && IsNewDeliveryRequestMode)
        {
            result = await WorkOrders.CreateDraftFromDeliveryRequestAsync(BuildDeliveryRequestWorkOrderRequest());
        }
        else if (wasNew)
        {
            result = await WorkOrders.CreateDraftAsync(Request);
        }
        else if (IsCurrentSnapshot)
        {
            result = await WorkOrders.UpdateDraftHeaderAsync(new ProductionWorkOrderHeaderUpdate
            {
                WorkOrderNo = DetailModel!.WorkOrderNo,
                PlannedQty = Request.PlannedQty,
                SchedulingDirection = Request.SchedulingDirection,
                ScheduleAnchorDateTime = GetRequestedScheduleAnchor(),
                SourceReference = Request.SourceReference,
                Remark = Request.Remark,
                RowVersion = DetailModel.RowVersion
            });
        }
        else
        {
            ErrorMessage =
                "Update this order from its production setup before editing or sending it to production again.";
            return false;
        }

        if (!result.Succeeded || result.Data is null)
        {
            ApplyFailure(result);
            return false;
        }

        ApplyDetail(result.Data);
        SelectedDeliveryRequest = null;
        DeliveryRequestPickerVisible = false;
        PreviewModel = null;
        PendingMachineOverrides.Clear();
        PendingMaterialOverrides.Clear();

        if (!silentSuccess)
        {
            StatusMessage = wasNew
                ? $"Work Order {result.Data.WorkOrderNo} created as Draft."
                : $"Draft {result.Data.WorkOrderNo} saved.";
        }

        if (wasNew)
        {
            Mode = "edit";
            WorkOrderNo = result.Data.WorkOrderNo;
            _loadedKey = $"edit|{WorkOrderNo}";
            Navigation.NavigateTo($"/planning/work-orders/edit/{Uri.EscapeDataString(WorkOrderNo)}", replace: true);
        }

        return true;
    }

    /// <summary>
    /// Ensures any dirty header fields on a saved Draft are persisted before running a snapshot-mutating command
    /// so user edits to Qty/Dates/Remark are never silently wiped out.
    /// </summary>
    private async Task<bool> EnsurePendingDraftHeaderSavedAsync()
    {
        if (IsNewMode || !IsDraft || !HasUnsavedInputChanges || DetailModel is null || !IsCurrentSnapshot)
        {
            return true;
        }

        return await PersistDraftHeaderOrCreateAsync(silentSuccess: true);
    }

    protected async Task RecalculateScheduleAsync()
    {
        if (DetailModel is null)
        {
            return;
        }

        IsSubmitting = true;
        ClearFeedback();
        try
        {
            if (!await EnsurePendingDraftHeaderSavedAsync())
            {
                return;
            }

            var result = await WorkOrders.RecalculateDraftScheduleAsync(new ProductionWorkOrderRecalculateRequest
            {
                WorkOrderNo = DetailModel.WorkOrderNo,
                RowVersion = DetailModel.RowVersion,
                SnapshotRevision = DetailModel.SnapshotRevision,
                SnapshotHash = DetailModel.SnapshotHash
            });
            if (!result.Succeeded || result.Data is null)
            {
                ApplyFailure(result);
                return;
            }

            ApplyDetail(result.Data);
            StatusMessage = $"Schedule recalculated for {result.Data.WorkOrderNo}.";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task OpenRefreshAsync()
    {
        if (DetailModel is null)
        {
            return;
        }

        IsSubmitting = true;
        ClearFeedback();
        PopupErrorMessage = null;
        try
        {
            if (IsCurrentSnapshot && !await EnsurePendingDraftHeaderSavedAsync())
            {
                return;
            }

            var result = await WorkOrders.PreviewRefreshFromDefinitionAsync(DetailModel.WorkOrderNo);
            if (!result.Succeeded || result.Data is null)
            {
                ApplyFailure(result);
                return;
            }

            RefreshPreviewModel = result.Data;
            RefreshReason = string.Empty;
            RefreshVisible = true;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task ConfirmRefreshAsync()
    {
        if (DetailModel is null || RefreshPreviewModel is null)
        {
            return;
        }

        IsSubmitting = true;
        PopupErrorMessage = null;
        ValidationErrors.Clear();
        try
        {
            var result = await WorkOrders.RefreshDraftFromDefinitionAsync(new ProductionWorkOrderRefreshConfirm
            {
                WorkOrderNo = DetailModel.WorkOrderNo,
                RowVersion = RefreshPreviewModel.RowVersion,
                SourceProductDefinitionRevisionId = RefreshPreviewModel.SourceProductDefinitionRevisionId ?? 0,
                DefinitionSourceHashVersion = RefreshPreviewModel.DefinitionSourceHashVersion,
                DefinitionSourceHash = RefreshPreviewModel.DefinitionSourceHash,
                Reason = RefreshReason
            });
            if (!result.Succeeded || result.Data is null)
            {
                ApplyPopupFailure(result);
                return;
            }

            ApplyDetail(result.Data);
            RefreshVisible = false;
            PopupErrorMessage = null;
            StatusMessage = $"Draft {result.Data.WorkOrderNo} updated from production setup {result.Data.SourceDefinitionCode} (v{result.Data.SourceBomVersion}).";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task OpenChangeDefinitionAsync()
    {
        if (DetailModel is null || !CanChangeDefinition)
        {
            return;
        }

        IsSubmitting = true;
        ClearFeedback();
        PopupErrorMessage = null;
        try
        {
            if (!await EnsurePendingDraftHeaderSavedAsync())
            {
                return;
            }

            await LoadDefinitionOptionsAsync(DetailModel.ProductCode, selectDefaultWhenEmpty: false);
            ChangeDefinitionOptions = DefinitionOptions
                .Where(x => !string.Equals(x.Code, DetailModel.SourceDefinitionCode, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (ChangeDefinitionOptions.Count == 0)
            {
                ErrorMessage = "No other production setups are currently in use for this product.";
                return;
            }

            SelectedChangeDefinitionCode = ChangeDefinitionOptions[0].Code;
            ChangeDefinitionPreviewModel = null;
            ChangeDefinitionReason = string.Empty;
            ChangeDefinitionVisible = true;
            await LoadChangeDefinitionPreviewAsync();
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task OnChangeDefinitionTargetChangedAsync(string? value)
    {
        SelectedChangeDefinitionCode = value;
        ChangeDefinitionPreviewModel = null;
        PopupErrorMessage = null;
        await LoadChangeDefinitionPreviewAsync();
    }

    private async Task LoadChangeDefinitionPreviewAsync()
    {
        if (DetailModel is null || string.IsNullOrWhiteSpace(SelectedChangeDefinitionCode))
        {
            return;
        }

        IsLoadingChangePreview = true;
        PopupErrorMessage = null;
        try
        {
            var result = await WorkOrders.PreviewChangeDefinitionAsync(
                DetailModel.WorkOrderNo, SelectedChangeDefinitionCode);
            if (!result.Succeeded || result.Data is null)
            {
                ApplyPopupFailure(result);
                return;
            }

            ChangeDefinitionPreviewModel = result.Data;
        }
        finally
        {
            IsLoadingChangePreview = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    protected async Task ConfirmChangeDefinitionAsync()
    {
        if (DetailModel is null || ChangeDefinitionPreviewModel is null)
        {
            return;
        }

        IsSubmitting = true;
        PopupErrorMessage = null;
        ValidationErrors.Clear();
        try
        {
            var result = await WorkOrders.ConfirmChangeDefinitionAsync(new ProductionWorkOrderChangeDefinitionConfirm
            {
                WorkOrderNo = DetailModel.WorkOrderNo,
                RowVersion = ChangeDefinitionPreviewModel.RowVersion,
                TargetDefinitionCode = ChangeDefinitionPreviewModel.TargetDefinitionCode,
                TargetSourceProductDefinitionRevisionId =
                    ChangeDefinitionPreviewModel.TargetSourceProductDefinitionRevisionId ?? 0,
                TargetDefinitionSourceHashVersion = ChangeDefinitionPreviewModel.TargetDefinitionSourceHashVersion,
                TargetDefinitionSourceHash = ChangeDefinitionPreviewModel.TargetDefinitionSourceHash,
                Reason = ChangeDefinitionReason
            });
            if (!result.Succeeded || result.Data is null)
            {
                ApplyPopupFailure(result);
                return;
            }

            ApplyDetail(result.Data);
            PreviewModel = null;
            ChangeDefinitionVisible = false;
            PopupErrorMessage = null;
            StatusMessage =
                $"Draft {result.Data.WorkOrderNo} now uses production setup {result.Data.SourceDefinitionCode} (v{result.Data.SourceBomVersion}).";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    // ── Switch Machine (New, Draft, and Eligible Released) ────────────────────────────────────

    protected bool CanSwitchMachineOnOperation(ProductionWorkOrderOperationVm operation)
    {
        if (IsLoading || IsSubmitting || !PrProcessTypes.SupportsMachine(operation.ProcessType))
        {
            return false;
        }

        if (IsNewMode)
        {
            return CanAdd && PreviewModel is not null;
        }

        if (DetailModel is null || !IsCurrentSnapshot)
        {
            return false;
        }

        return CanEditInputs || CanQuickEditReleased;
    }

    protected async Task OpenMachineSwitchAsync(ProductionWorkOrderOperationVm operation)
    {
        if (!CanSwitchMachineOnOperation(operation))
        {
            return;
        }

        IsSubmitting = true;
        ClearFeedback();
        PopupErrorMessage = null;
        try
        {
            var current = GetSelectedMachine(operation);
            List<ProductionWorkOrderMachineCandidateVm> candidates;

            if (IsNewMode)
            {
                var processMachines = await WorkOrders.GetProcessMachinesAsync(operation.OperationCode);
                if (!processMachines.Succeeded)
                {
                    ApplyFailure(processMachines);
                    return;
                }

                var existingCodes = new HashSet<string>(
                    operation.Machines.Select(m => m.MachineCode),
                    StringComparer.OrdinalIgnoreCase);

                candidates = operation.Machines
                    .OrderByDescending(m => m.IsSelected)
                    .ThenBy(m => m.Priority)
                    .ThenBy(m => m.MachineCode, StringComparer.Ordinal)
                    .Select(m => new ProductionWorkOrderMachineCandidateVm
                    {
                        WorkOrderMachineId = null,
                        MachineCode = m.MachineCode,
                        MachineDescription = m.MachineDescription,
                        IsInSetup = true,
                        IsDefault = m.IsDefault,
                        IsSelected = m.IsSelected,
                        CycleSeconds = m.CycleSeconds,
                        OutputPerCycle = m.OutputPerCycle,
                        OutputPerCycleUom = m.OutputPerCycleUom ?? operation.PlannedOutputUom,
                        SetupSeconds = m.SetupSeconds,
                        ConversionSeconds = m.ConversionSeconds,
                        QueueSeconds = m.QueueSeconds,
                        MachineRatePerHour = m.MachineRatePerHour
                    })
                    .ToList();

                foreach (var pm in processMachines.Data ?? [])
                {
                    if (!existingCodes.Add(pm.MachineCode)) continue;
                    candidates.Add(new ProductionWorkOrderMachineCandidateVm
                    {
                        WorkOrderMachineId = null,
                        MachineCode = pm.MachineCode,
                        MachineDescription = pm.MachineDescription,
                        IsInSetup = false,
                        IsDefault = false,
                        IsSelected = false,
                        CycleSeconds = current?.CycleSeconds ?? 0m,
                        OutputPerCycle = current?.OutputPerCycle ?? 1m,
                        OutputPerCycleUom = current?.OutputPerCycleUom ?? operation.PlannedOutputUom,
                        SetupSeconds = pm.SetupSeconds > 0m ? pm.SetupSeconds : current?.SetupSeconds ?? 0m,
                        ConversionSeconds = pm.ConversionSeconds > 0m ? pm.ConversionSeconds : current?.ConversionSeconds ?? 0m,
                        QueueSeconds = pm.QueueSeconds > 0m ? pm.QueueSeconds : current?.QueueSeconds ?? 0m,
                        MachineRatePerHour = pm.MachineRatePerHour
                    });
                }
            }
            else
            {
                var result = await WorkOrders.GetEligibleMachinesAsync(DetailModel!.WorkOrderNo, operation.Uid);
                if (!result.Succeeded || result.Data is null)
                {
                    ApplyFailure(result);
                    return;
                }

                candidates = result.Data.ToList();
            }

            MachineSwitchOperation = operation;
            MachineCandidates = candidates;
            var defaultTarget = candidates.FirstOrDefault(c => !c.IsSelected) ?? candidates.FirstOrDefault();
            SelectedSwitchMachineCode = defaultTarget?.MachineCode;
            SyncSwitchMachineDefaults(defaultTarget, current);
            SwitchMachineReason = string.Empty;
            MachineSwitchVisible = true;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected void OnSwitchMachineCandidateChanged(string? code)
    {
        SelectedSwitchMachineCode = code;
        PopupErrorMessage = null;
        var candidate = SelectedSwitchMachineCandidate;
        var current = MachineSwitchOperation is null ? null : GetSelectedMachine(MachineSwitchOperation);
        SyncSwitchMachineDefaults(candidate, current);
    }

    private void SyncSwitchMachineDefaults(
        ProductionWorkOrderMachineCandidateVm? candidate,
        ProductionWorkOrderMachineVm? current)
    {
        SwitchCycleSeconds = candidate is { CycleSeconds: > 0m }
            ? candidate.CycleSeconds
            : current?.CycleSeconds ?? 0m;
        SwitchOutputPerCycle = candidate is { OutputPerCycle: > 0m }
            ? candidate.OutputPerCycle
            : current?.OutputPerCycle ?? 1m;
    }

    protected async Task ConfirmMachineSwitchAsync()
    {
        if (MachineSwitchOperation is null || string.IsNullOrWhiteSpace(SelectedSwitchMachineCode))
        {
            PopupErrorMessage = "Choose a machine first.";
            return;
        }

        var candidate = SelectedSwitchMachineCandidate;
        if (candidate is null)
        {
            PopupErrorMessage = "Choose a valid machine.";
            return;
        }

        if (candidate.IsSelected)
        {
            MachineSwitchVisible = false;
            return;
        }

        IsSubmitting = true;
        PopupErrorMessage = null;
        try
        {
            if (IsNewMode)
            {
                var opCode = MachineSwitchOperation.OperationCode;
                PendingMachineOverrides[opCode] = new ProductionWorkOrderInitialMachineOverride
                {
                    OperationCode = opCode,
                    TargetMachineCode = candidate.MachineCode,
                    CycleSeconds = IsSelectedSwitchMachineAdHoc && SwitchCycleSeconds > 0m ? SwitchCycleSeconds : null,
                    OutputPerCycle = IsSelectedSwitchMachineAdHoc && SwitchOutputPerCycle > 0m ? SwitchOutputPerCycle : null
                };
                MachineSwitchVisible = false;
                IsSubmitting = false;
                await RunPreviewAsync(silent: false, switchTab: false);
                if (ErrorMessage is null)
                {
                    StatusMessage = $"Machine {candidate.MachineCode} selected for {opCode}. Save draft or Send to production to keep this choice.";
                }
                return;
            }

            if (IsDraft && !await EnsurePendingDraftHeaderSavedAsync())
            {
                PopupErrorMessage = ErrorMessage;
                return;
            }

            var result = await WorkOrders.SwitchMachineAsync(new ProductionWorkOrderMachineSwitchRequest
            {
                WorkOrderNo = DetailModel!.WorkOrderNo,
                RowVersion = DetailModel.RowVersion,
                SnapshotRevision = DetailModel.SnapshotRevision,
                SnapshotHash = DetailModel.SnapshotHash,
                WorkOrderOperationId = MachineSwitchOperation.Uid,
                WorkOrderMachineId = candidate.WorkOrderMachineId,
                TargetMachineCode = candidate.MachineCode,
                CycleSeconds = IsSelectedSwitchMachineAdHoc && SwitchCycleSeconds > 0m ? SwitchCycleSeconds : null,
                OutputPerCycle = IsSelectedSwitchMachineAdHoc && SwitchOutputPerCycle > 0m ? SwitchOutputPerCycle : null,
                Reason = SwitchMachineReason
            });

            if (!result.Succeeded || result.Data is null)
            {
                ApplyPopupFailure(result);
                return;
            }

            var opCodeSaved = MachineSwitchOperation.OperationCode;
            ApplyDetail(result.Data);
            PreviewModel = null;
            MachineSwitchVisible = false;
            PopupErrorMessage = null;
            StatusMessage = $"Switched machine for {opCodeSaved} to {candidate.MachineCode}.";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected bool CanSelectMachineRow(ProductionWorkOrderMachineVm machine) =>
        !IsLoading
        && !IsSubmitting
        && !machine.IsSelected
        && ((IsNewMode && CanAdd && PreviewModel is not null)
            || (DetailModel is not null && IsCurrentSnapshot && (CanEditInputs || CanQuickEditReleased)));

    protected async Task QuickSelectMachineRowAsync(ProductionWorkOrderMachineVm machine)
    {
        if (!CanSelectMachineRow(machine))
        {
            return;
        }

        IsSubmitting = true;
        ClearFeedback();
        try
        {
            if (IsNewMode)
            {
                var opCode = machine.OperationCode ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(opCode))
                {
                    PendingMachineOverrides[opCode] = new ProductionWorkOrderInitialMachineOverride
                    {
                        OperationCode = opCode,
                        TargetMachineCode = machine.MachineCode
                    };
                }
                IsSubmitting = false;
                await RunPreviewAsync(silent: false, switchTab: false);
                return;
            }

            if (IsDraft && !await EnsurePendingDraftHeaderSavedAsync())
            {
                return;
            }

            var result = await WorkOrders.SwitchMachineAsync(new ProductionWorkOrderMachineSwitchRequest
            {
                WorkOrderNo = DetailModel!.WorkOrderNo,
                RowVersion = DetailModel.RowVersion,
                SnapshotRevision = DetailModel.SnapshotRevision,
                SnapshotHash = DetailModel.SnapshotHash,
                WorkOrderOperationId = machine.WorkOrderOperationId,
                WorkOrderMachineId = machine.Uid,
                TargetMachineCode = machine.MachineCode
            });
            if (!result.Succeeded || result.Data is null)
            {
                ApplyFailure(result);
                return;
            }

            ApplyDetail(result.Data);
            PreviewModel = null;
            StatusMessage = $"Machine {machine.MachineCode} selected for work step {machine.OperationCode}.";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    // ── Replace Material (New, Draft, and Eligible Released) ──────────────────────────────────

    protected bool CanReplaceMaterial(ProductionWorkOrderMaterialVm material)
    {
        if (IsLoading || IsSubmitting)
        {
            return false;
        }

        if (string.Equals(material.SupplySource, PrMaterialSupplySources.InternalRouteWip, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IsNewMode)
        {
            return CanAdd && PreviewModel is not null;
        }

        if (DetailModel is null || !IsCurrentSnapshot)
        {
            return false;
        }

        if (CanEditInputs)
        {
            return true;
        }

        if (CanQuickEditReleased)
        {
            return material.IssuedQty == 0m
                && material.ConsumedQty == 0m
                && material.ReservedQty == 0m
                && material.PickedQty == 0m;
        }

        return false;
    }

    protected async Task OpenMaterialChangeAsync(ProductionWorkOrderMaterialVm material)
    {
        if (!CanReplaceMaterial(material))
        {
            return;
        }

        IsSubmitting = true;
        ClearFeedback();
        PopupErrorMessage = null;
        try
        {
            IReadOnlyList<ProductionWorkOrderMaterialAlternateVm> alternates = [];
            if (!string.IsNullOrWhiteSpace(material.AlternateGroupCode))
            {
                var altResult = IsNewMode
                    ? await WorkOrders.GetPreviewMaterialAlternatesAsync(
                        material.SourceBomHdrId ?? PreviewModel?.SourceBomHdrId ?? 0,
                        material.ConsumingOperationCode ?? string.Empty,
                        material.SourceBomLineId,
                        material.AlternateGroupCode,
                        material.WarehouseCode)
                    : await WorkOrders.GetMaterialAlternatesAsync(DetailModel!.WorkOrderNo, material.Uid);
                if (altResult.Succeeded && altResult.Data is not null)
                {
                    alternates = altResult.Data;
                }
            }

            MaterialChangeSource = material;
            MaterialAlternates = alternates;
            SelectedAlternateBomLineId = alternates.FirstOrDefault()?.SourceBomLineId;
            ReplaceMode = alternates.Count > 0 ? "alternate" : "stock";
            ReplacementStockCode = null;
            ReplacementStockDescription = null;
            ReplacementStockUom = material.StandardUom ?? material.BaseUom;
            ReplacementQtyPerParent = material.ComponentQtyPerParent > 0m ? material.ComponentQtyPerParent : 1m;
            ReplacementWarehouseCode = material.WarehouseCode;
            ReplaceMaterialReason = string.Empty;
            MaterialChangeVisible = true;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected Task OnReplacementStockCodeChanged(string? code)
    {
        ReplacementStockCode = code;
        PopupErrorMessage = null;
        if (string.IsNullOrWhiteSpace(code))
        {
            ReplacementStockDescription = null;
        }
        return Task.CompletedTask;
    }

    protected Task OnReplacementStockSelectedAsync(IvStockMasterLookupRow row)
    {
        ReplacementStockCode = row.ICode;
        ReplacementStockDescription = row.IDesc;
        ReplacementStockUom = row.StdUom;
        if (string.IsNullOrWhiteSpace(ReplacementWarehouseCode))
        {
            ReplacementWarehouseCode = row.DefWarehouse;
        }
        ReplaceMode = "stock";
        PopupErrorMessage = null;
        return InvokeAsync(StateHasChanged);
    }

    protected bool CanConfirmMaterialChange =>
        !IsSubmitting
        && ((ReplaceMode == "alternate" && SelectedAlternateBomLineId is > 0)
            || (ReplaceMode == "stock" && !string.IsNullOrWhiteSpace(ReplacementStockCode) && ReplacementQtyPerParent > 0m));

    protected async Task ConfirmMaterialChangeAsync()
    {
        if (MaterialChangeSource is null || !CanConfirmMaterialChange)
        {
            PopupErrorMessage = "Choose a substitute material or replacement stock item.";
            return;
        }

        IsSubmitting = true;
        PopupErrorMessage = null;
        try
        {
            var oldCode = MaterialChangeSource.ComponentCode;
            var useAlternate = ReplaceMode == "alternate" && SelectedAlternateBomLineId is > 0;

            if (IsNewMode)
            {
                var key = $"{MaterialChangeSource.ConsumingOperationCode}|{MaterialChangeSource.MaterialSequence}";
                PendingMaterialOverrides[key] = new ProductionWorkOrderInitialMaterialOverride
                {
                    ConsumingOperationCode = MaterialChangeSource.ConsumingOperationCode ?? string.Empty,
                    MaterialSequence = MaterialChangeSource.MaterialSequence,
                    OriginalComponentCode = oldCode,
                    ReplacementSourceBomLineId = useAlternate ? SelectedAlternateBomLineId : null,
                    ReplacementComponentCode = useAlternate ? null : ReplacementStockCode,
                    ComponentQtyPerParent = useAlternate ? null : ReplacementQtyPerParent,
                    StandardUom = useAlternate ? null : ReplacementStockUom,
                    WarehouseCode = useAlternate ? null : ReplacementWarehouseCode
                };
                MaterialChangeVisible = false;
                IsSubmitting = false;
                await RunPreviewAsync(silent: false, switchTab: false);
                if (ErrorMessage is null)
                {
                    var nextCode = useAlternate
                        ? MaterialAlternates.FirstOrDefault(x => x.SourceBomLineId == SelectedAlternateBomLineId)?.ComponentCode ?? "substitute"
                        : ReplacementStockCode;
                    StatusMessage = $"Material {oldCode} → {nextCode}. Save draft or Send to production to keep this replacement.";
                }
                return;
            }

            if (IsDraft && !await EnsurePendingDraftHeaderSavedAsync())
            {
                PopupErrorMessage = ErrorMessage;
                return;
            }

            var result = await WorkOrders.ReplaceMaterialAsync(new ProductionWorkOrderMaterialReplaceRequest
            {
                WorkOrderNo = DetailModel!.WorkOrderNo,
                RowVersion = DetailModel.RowVersion,
                SnapshotRevision = DetailModel.SnapshotRevision,
                SnapshotHash = DetailModel.SnapshotHash,
                WorkOrderMaterialId = MaterialChangeSource.Uid,
                ReplacementSourceBomLineId = useAlternate ? SelectedAlternateBomLineId : null,
                ReplacementComponentCode = useAlternate ? null : ReplacementStockCode,
                ComponentQtyPerParent = useAlternate ? null : ReplacementQtyPerParent,
                StandardUom = useAlternate ? null : ReplacementStockUom,
                WarehouseCode = useAlternate ? null : ReplacementWarehouseCode,
                Reason = ReplaceMaterialReason
            });

            if (!result.Succeeded || result.Data is null)
            {
                ApplyPopupFailure(result);
                return;
            }

            var replacedLineUid = MaterialChangeSource.Uid;
            ApplyDetail(result.Data);
            PreviewModel = null;
            MaterialChangeVisible = false;
            PopupErrorMessage = null;
            var replacement = result.Data.Materials.FirstOrDefault(m => m.Uid == replacedLineUid);
            StatusMessage = replacement is null
                ? $"Material {oldCode} replaced."
                : $"Material {oldCode} → {replacement.ComponentCode}.";
            MaterialChangeSource = null;
            MaterialAlternates = [];
            SelectedAlternateBomLineId = null;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    // ── Release / Reopen / Cancel / Delete ────────────────────────────────────────────────────

    protected string ReleaseConfirmHeading => IsNewMode
        ? "Save this work order and send it to production?"
        : $"Send {CurrentWorkOrderNo} to production?";

    protected string ReleaseConfirmDetail => IsNewMode
        ? IsNewDeliveryRequestMode
            ? $"This plans {Request.PlannedQty:N4} {SelectedDeliveryRequest!.ProductionUom} from delivery request {SelectedDeliveryRequest!.DeliveryRequestNo} on this work order. The system checks the order before sending it. Stock is issued separately."
            : "The system saves and checks this order using the chosen production setup. Stock is issued separately."
        : HasUnsavedInputChanges
            ? "Your quantity, dates and other changes will be saved before the order is sent. Stock is issued separately."
            : "The order will be sent to production and machine capacity will be reserved. Stock is issued separately.";

    protected string ReleaseConfirmDismissText => IsNewMode ? "Keep editing" : "Keep as draft";

    protected void OpenReleasePopup()
    {
        PopupErrorMessage = null;
        ReleaseConfirmVisible = true;
    }

    protected async Task ReleaseAsync()
    {
        CancelAutoPreview();
        PopupErrorMessage = null;
        if (IsNewMode)
        {
            await CreateAndReleaseAsync();
            return;
        }

        if (DetailModel is null)
        {
            return;
        }

        if (!IsCurrentSnapshot)
        {
            PopupErrorMessage = "Update this order from its production setup before sending it to production again.";
            return;
        }

        if (HasUnsavedInputChanges)
        {
            await UpdateAndReleaseAsync();
            return;
        }

        await ReleaseSavedDraftAsync();
    }

    private async Task CreateAndReleaseAsync()
    {
        IsSubmitting = true;
        ClearFeedback();
        PopupErrorMessage = null;
        try
        {
            PrepareRequestIdentity();
            var result = IsNewDeliveryRequestMode
                ? await WorkOrders.CreateAndReleaseFromDeliveryRequestAsync(BuildDeliveryRequestWorkOrderRequest())
                : await WorkOrders.CreateAndReleaseAsync(Request);
            if (!result.Succeeded || result.Data is null)
            {
                ApplyPopupFailure(result);
                return;
            }

            ApplyDetail(result.Data);
            PendingMachineOverrides.Clear();
            PendingMaterialOverrides.Clear();
            ReleaseConfirmVisible = false;
            PopupErrorMessage = null;
            StatusMessage = $"Work Order {result.Data.WorkOrderNo} saved and sent to production. Stock has not been issued.";
            SwitchToViewRoute(result.Data.WorkOrderNo);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private async Task UpdateAndReleaseAsync()
    {
        IsSubmitting = true;
        ClearFeedback();
        PopupErrorMessage = null;
        try
        {
            var result = await WorkOrders.UpdateAndReleaseAsync(new ProductionWorkOrderUpdateAndReleaseRequest
            {
                WorkOrderNo = DetailModel!.WorkOrderNo,
                PlannedQty = Request.PlannedQty,
                SchedulingDirection = Request.SchedulingDirection,
                ScheduleAnchorDateTime = GetRequestedScheduleAnchor(),
                SourceReference = Request.SourceReference,
                Remark = Request.Remark,
                RowVersion = DetailModel.RowVersion,
                SnapshotRevision = DetailModel.SnapshotRevision,
                SnapshotHash = DetailModel.SnapshotHash,
                SourceProductDefinitionRevisionId = DetailModel.SourceProductDefinitionRevisionId
            });
            if (!result.Succeeded || result.Data is null)
            {
                ApplyPopupFailure(result);
                return;
            }

            ApplyDetail(result.Data);
            ReleaseConfirmVisible = false;
            PopupErrorMessage = null;
            StatusMessage = $"Work Order {result.Data.WorkOrderNo} sent to production. Stock has not been issued.";
            SwitchToViewRoute(result.Data.WorkOrderNo);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private async Task ReleaseSavedDraftAsync()
    {
        IsSubmitting = true;
        ClearFeedback();
        PopupErrorMessage = null;
        try
        {
            var result = await WorkOrders.ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
            {
                WorkOrderNo = DetailModel!.WorkOrderNo,
                RowVersion = DetailModel.RowVersion,
                SnapshotRevision = DetailModel.SnapshotRevision,
                SnapshotHash = DetailModel.SnapshotHash,
                SourceProductDefinitionRevisionId = DetailModel.SourceProductDefinitionRevisionId
            });
            if (!result.Succeeded || result.Data is null)
            {
                ApplyPopupFailure(result);
                return;
            }

            ApplyDetail(result.Data);
            ReleaseConfirmVisible = false;
            PopupErrorMessage = null;
            StatusMessage = $"Work Order {result.Data.WorkOrderNo} sent to production. Stock has not been issued.";
            SwitchToViewRoute(result.Data.WorkOrderNo);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected void OpenCancelPopup()
    {
        CancellationReason = string.Empty;
        PopupErrorMessage = null;
        ValidationErrors.Remove("CancellationReason");
        CancelConfirmVisible = true;
    }

    protected void OpenDeletePopup()
    {
        if (CanDeleteAction)
        {
            PopupErrorMessage = null;
            DeleteConfirmVisible = true;
        }
    }

    protected void OpenReopenPopup()
    {
        ReopenReason = string.Empty;
        PopupErrorMessage = null;
        ValidationErrors.Remove("Reason");
        ReopenConfirmVisible = true;
    }

    protected async Task ReopenForEditAsync()
    {
        if (DetailModel is null || IsSubmitting)
        {
            return;
        }

        IsSubmitting = true;
        PopupErrorMessage = null;
        ValidationErrors.Clear();
        try
        {
            var result = await WorkOrders.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
            {
                WorkOrderNo = DetailModel.WorkOrderNo,
                RowVersion = DetailModel.RowVersion,
                Reason = ReopenReason
            });
            if (!result.Succeeded || result.Data is null)
            {
                ApplyPopupFailure(result);
                return;
            }

            ReopenConfirmVisible = false;
            ReopenReason = string.Empty;
            PopupErrorMessage = null;
            Navigation.NavigateTo($"/planning/work-orders/edit/{Uri.EscapeDataString(result.Data.WorkOrderNo)}");
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task CancelDraftAsync()
    {
        if (DetailModel is null)
        {
            return;
        }

        IsSubmitting = true;
        PopupErrorMessage = null;
        ValidationErrors.Clear();
        try
        {
            var result = await WorkOrders.CancelDraftAsync(
                DetailModel.WorkOrderNo,
                DetailModel.RowVersion,
                CancellationReason);
            if (!result.Succeeded || result.Data is null)
            {
                ApplyPopupFailure(result);
                return;
            }

            ApplyDetail(result.Data);
            CancelConfirmVisible = false;
            PopupErrorMessage = null;
            StatusMessage = $"Draft {result.Data.WorkOrderNo} cancelled.";
            SwitchToViewRoute(result.Data.WorkOrderNo);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task DeleteDraftAsync()
    {
        if (DetailModel is null || !CanDeleteAction)
        {
            return;
        }

        IsSubmitting = true;
        PopupErrorMessage = null;
        try
        {
            var result = await WorkOrders.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
            {
                WorkOrderNo = DetailModel.WorkOrderNo,
                RowVersion = DetailModel.RowVersion
            });
            if (!result.Succeeded || result.Data is null)
            {
                ApplyPopupFailure(result);
                return;
            }

            DeleteConfirmVisible = false;
            PopupErrorMessage = null;
            Navigation.NavigateTo("/planning/work-orders");
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task ReloadLatestAsync()
    {
        ConcurrencyVisible = false;
        await LoadAsync();
    }

    protected void BackToList()
    {
        if (HasUnsavedInputChanges)
        {
            ConfirmDiscardVisible = true;
            return;
        }

        Navigation.NavigateTo("/planning/work-orders");
    }

    protected void ConfirmDiscard()
    {
        ConfirmDiscardVisible = false;
        Navigation.NavigateTo("/planning/work-orders");
    }

    protected void OpenEdit()
    {
        if (DetailModel is not null)
        {
            Navigation.NavigateTo($"/planning/work-orders/edit/{Uri.EscapeDataString(DetailModel.WorkOrderNo)}");
        }
    }

    protected void OpenMaterialIssue()
    {
        if (DetailModel is null || !CanStartMaterialIssue)
        {
            return;
        }

        Navigation.NavigateTo($"/planning/material-issues/new/{Uri.EscapeDataString(DetailModel.WorkOrderNo)}");
    }

    protected void OpenDeliveryRequest()
    {
        if (DetailModel?.DeliveryRequestId is long deliveryRequestId)
        {
            Navigation.NavigateTo($"/sales/delivery-requests/view/{deliveryRequestId}");
        }
    }

    protected void OpenDemandSource(ProductionWorkOrderDemandSourceVm source) =>
        Navigation.NavigateTo($"/sales/sales-orders/view/{Uri.EscapeDataString(source.SoNo)}/{source.CustRel}");

    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;
    protected string? FieldError(string field) => ValidationErrors.TryGetValue(field, out var error)
        ? WorkOrderEntryText.Message(error) : null;

    private void SwitchToViewRoute(string workOrderNo)
    {
        Mode = "view";
        WorkOrderNo = workOrderNo;
        _loadedKey = $"view|{workOrderNo}";
        InputsExpanded = false;
        Navigation.NavigateTo($"/planning/work-orders/view/{Uri.EscapeDataString(workOrderNo)}", replace: true);
    }

    private void PrepareRequestIdentity()
    {
        Request.WorkOrderNo = DetailModel?.WorkOrderNo;
        Request.RowVersion = DetailModel?.RowVersion;
        Request.MachineOverrides = PendingMachineOverrides.Values.ToList();
        Request.MaterialOverrides = PendingMaterialOverrides.Values.ToList();
    }

    private DateTime GetRequestedScheduleAnchor()
    {
        var plannerDate = IsBackwardSchedule
            ? Request.PlannedCompletionDate
            : Request.PlannedStartDate;
        return ProductionSchedulingDirections.NormalizePlannerDateAnchor(
            plannerDate, Request.SchedulingDirection);
    }

    private void ApplyDetail(ProductionWorkOrderDetail detail)
    {
        DetailModel = detail;
        SelectedDeliveryRequest = null;
        DeliveryRequestPickerVisible = false;
        Request = new ProductionWorkOrderDraftRequest
        {
            WorkOrderNo = detail.WorkOrderNo,
            ProductCode = detail.ProductCode,
            DefinitionCode = detail.SourceDefinitionCode,
            PlannedQty = detail.PlannedQty,
            PlannedStartDate = detail.PlannedStartDate,
            PlannedCompletionDate = detail.PlannedCompletionDate,
            SchedulingDirection = detail.SchedulingDirection,
            SourceType = detail.SourceType,
            SourceReference = detail.SourceReference,
            Remark = detail.Remark,
            RowVersion = detail.RowVersion
        };
        _selectedProductDescription = detail.ProductDescription;
        _selectedProductUom = detail.OutputUom;
        _savedInputFingerprint = InputFingerprint();
        _previewInputFingerprint = null;
        ChangeDefinitionPreviewModel = null;
        SelectedChangeDefinitionCode = null;
    }

    private async Task LoadDefinitionOptionsAsync(string? productCode, bool selectDefaultWhenEmpty)
    {
        var code = (productCode ?? string.Empty).Trim();
        if (code.Length == 0)
        {
            DefinitionOptions = [];
            if (selectDefaultWhenEmpty)
            {
                Request.DefinitionCode = PrProductDefinitionCodes.Standard;
            }

            return;
        }

        var result = await ProductDefs.ListActiveDefinitionsAsync(code);
        if (!result.Succeeded || result.Data is null)
        {
            DefinitionOptions = [];
            if (selectDefaultWhenEmpty && string.IsNullOrWhiteSpace(Request.DefinitionCode))
            {
                Request.DefinitionCode = PrProductDefinitionCodes.Standard;
            }

            if (!result.Succeeded && !string.IsNullOrWhiteSpace(result.Message))
            {
                ErrorMessage = result.Message;
            }

            return;
        }

        DefinitionOptions = result.Data
            .Select(x => new DefinitionOption(
                x.DefinitionCode,
                x.DefinitionName,
                x.Version,
                x.IsDefaultDefinition,
                FormatDefinitionOptionLabel(x)))
            .ToList();

        if (!selectDefaultWhenEmpty)
        {
            return;
        }

        var selected = DefinitionOptions.FirstOrDefault(x => x.IsDefault)
            ?? (DefinitionOptions.Count == 1 ? DefinitionOptions[0] : null)
            ?? DefinitionOptions.FirstOrDefault(x =>
                string.Equals(x.Code, PrProductDefinitionCodes.Standard, StringComparison.OrdinalIgnoreCase))
            ?? DefinitionOptions.FirstOrDefault();

        Request.DefinitionCode = selected?.Code ?? PrProductDefinitionCodes.Standard;
    }

    private static string FormatDefinitionOptionLabel(PrProductDefinitionLookupRow row)
    {
        var name = string.IsNullOrWhiteSpace(row.DefinitionName)
            ? row.DefinitionCode
            : $"{row.DefinitionName} ({row.DefinitionCode})";
        var revision = row.ActiveVersion ?? row.Version;
        var suffix = revision > 0 ? $" · v{revision}" : string.Empty;
        return row.IsDefaultDefinition ? $"{name}{suffix} · usual" : $"{name}{suffix}";
    }

    private void ApplyFailure<T>(IvMasterOperationResult<T> result)
    {
        ErrorMessage = result.Message ?? "The operation failed.";
        ValidationErrors = new Dictionary<string, string>(result.ValidationErrors, StringComparer.OrdinalIgnoreCase);
        if (result.ErrorCode == IvMasterErrorCode.Concurrency)
        {
            ConcurrencyVisible = true;
        }
    }

    private void ApplyPopupFailure<T>(IvMasterOperationResult<T> result)
    {
        PopupErrorMessage = WorkOrderEntryText.Message(result.Message ?? "The operation failed.");
        ValidationErrors = new Dictionary<string, string>(result.ValidationErrors, StringComparer.OrdinalIgnoreCase);
        if (result.ErrorCode == IvMasterErrorCode.Concurrency)
        {
            ReleaseConfirmVisible = false;
            RefreshVisible = false;
            ChangeDefinitionVisible = false;
            MachineSwitchVisible = false;
            MaterialChangeVisible = false;
            ReopenConfirmVisible = false;
            CancelConfirmVisible = false;
            DeleteConfirmVisible = false;
            ConcurrencyVisible = true;
        }
    }

    private void ClearFeedback()
    {
        ErrorMessage = null;
        StatusMessage = null;
        ValidationErrors.Clear();
    }

    private static ProductionWorkOrderDraftRequest NewRequest()
    {
        var today = DateTime.Today;
        return new ProductionWorkOrderDraftRequest
        {
            DefinitionCode = PrProductDefinitionCodes.Standard,
            PlannedStartDate = today,
            PlannedCompletionDate = today,
            PlannedQty = 1m,
            SchedulingDirection = ProductionSchedulingDirections.Forward,
            SourceType = ProductionSourceTypes.Manual
        };
    }

    private static string AuditLabel(DateTime? date, string? user) =>
        date is null ? "—" : $"{date.Value.ToLocalTime():dd MMM yyyy HH:mm} · {user}";

    private string InputFingerprint() => string.Join('\u001f',
        (Request.ProductCode ?? string.Empty).Trim().ToUpperInvariant(),
        (Request.DefinitionCode ?? string.Empty).Trim().ToUpperInvariant(),
        IvQty.Round(Request.PlannedQty).ToString("0.0000", CultureInfo.InvariantCulture),
        (Request.SchedulingDirection ?? string.Empty).Trim().ToUpperInvariant(),
        (IsBackwardSchedule ? Request.PlannedCompletionDate : Request.PlannedStartDate)
            .Date.Ticks.ToString(CultureInfo.InvariantCulture),
        (Request.SourceType ?? string.Empty).Trim().ToUpperInvariant(),
        (Request.SourceReference ?? string.Empty).Trim(),
        (Request.Remark ?? string.Empty).Trim(),
        SelectedDeliveryRequest?.DeliveryRequestId.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        SelectedDeliveryRequest is null
            ? string.Empty
            : Convert.ToBase64String(SelectedDeliveryRequest.RowVersion),
        string.Join('|', PendingMachineOverrides.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value.TargetMachineCode}:{x.Value.CycleSeconds}:{x.Value.OutputPerCycle}")),
        string.Join('|', PendingMaterialOverrides.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value.ReplacementSourceBomLineId}:{x.Value.ReplacementComponentCode}:{x.Value.ComponentQtyPerParent}:{x.Value.StandardUom}:{x.Value.WarehouseCode}")));

    public void Dispose()
    {
        _disposed = true;
        CancelAutoPreview();
    }

    protected sealed record Option(string Key, string Name);

    protected sealed record DefinitionOption(
        string Code,
        string? Name,
        int Version,
        bool IsDefault,
        string Label);
}
