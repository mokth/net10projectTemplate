using System.Text.Json;
using DevExpress.Blazor;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Planning;
using ErpWeb.Core.Security;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Planning.Masters;

public partial class PrProductDefQuickEntry : PageBase
{
    [Parameter] public string Mode { get; set; } = "view";
    [Parameter] public string? ProdCode { get; set; }
    [Parameter] public string? DefinitionCode { get; set; }

    [SupplyParameterFromQuery(Name = "copyFromProd")] public string? CopyFromProdQuery { get; set; }
    [SupplyParameterFromQuery(Name = "copyFromDef")] public string? CopyFromDefQuery { get; set; }

    [Inject] private IPrProductDefService ProductDefs { get; set; } = default!;
    [Inject] private IIvInventoryLookupService Lookups { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private IPrWorkCentreService WorkCentreService { get; set; } = default!;
    [Inject] private IPrProcessService ProcessService { get; set; } = default!;
    [Inject] private IPrMachineService MachineService { get; set; } = default!;
    [Inject] private IPrOperatorService OperatorService { get; set; } = default!;
    [Inject] private IPrWorkPrefixService WorkPrefixService { get; set; } = default!;

    private string _cleanSnapshot = string.Empty;
    private string _stepEditorSnapshot = string.Empty;
    private string _lineEditorSnapshot = string.Empty;
    private string? _loadedKey;
    private int _tempSeq;
    private bool? _pendingSaveActivate;

    protected bool IsLoading = true;
    protected bool IsSubmitting;
    protected bool ConfirmDiscardVisible;
    protected bool ConcurrencyVisible;
    protected bool CopyFromPopupVisible;
    protected bool CopyToPopupVisible;
    protected bool CanEdit;
    protected bool CanAdd;
    protected string? StatusMessage;
    protected int ActiveTabIndex;

    protected PrProductDefEditVm Model { get; set; } = new();
    protected Dictionary<string, string> ValidationErrors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    protected IReadOnlyList<PrProductDefinitionLookupRow> ExistingSetupsForSelectedProduct { get; set; } = [];
    protected bool NeedsDefinitionChoice { get; set; }
    protected IReadOnlyList<PrProductDefinitionLookupRow> DefinitionChoices { get; set; } = [];

    protected IReadOnlyList<IvCodeLookupRow> Warehouses { get; set; } = [];
    protected IReadOnlyList<PrWorkCentre> WorkCentres { get; set; } = [];
    protected IReadOnlyList<PrProcess> Processes { get; set; } = [];
    protected IReadOnlyList<PrMachine> Machines { get; set; } = [];
    protected IReadOnlyList<PrOperator> Operators { get; set; } = [];
    protected IReadOnlyList<PrWorkPefix> WorkPrefixes { get; set; } = [];

    // Stages (explicit in-memory route steps so multi-stage WIP links work before first save)
    protected List<StageVm> Stages { get; set; } = [];
    protected StageVm? SelectedStage { get; set; }

    // Unified Work Step + Machine + Optional Operator editor
    protected PrProductDefOperationVm StepEdit { get; set; } = NewStep();
    protected string? StepMachineCode { get; set; }
    protected decimal StepOutputPerCycle { get; set; } = 1m;
    protected decimal StepCycleSeconds { get; set; }
    protected decimal StepSetupSeconds { get; set; }
    protected decimal StepConversionSeconds { get; set; }
    protected decimal StepQueueSeconds { get; set; }
    protected decimal StepMachineRatePerHour { get; set; }
    protected int StepParallelMachineCount { get; set; } = 1;
    protected string? StepOperatorCode { get; set; }
    protected decimal StepLabourCostPerOutputUnit { get; set; }

    // Materials quick-add / edit state
    protected Guid? MaterialFilterOperationKey { get; set; }
    protected Guid? LineOperationKey { get; set; }
    protected string? LineItem { get; set; }
    protected string? LineItemDesc { get; set; }
    protected string? LineUom { get; set; }
    protected string LineMfgType { get; set; } = PrMfgTypes.Buy;
    protected decimal LineStdQty { get; set; } = 1m;
    protected decimal LineScrapPercent { get; set; }
    protected string? LineWarehouse { get; set; }
    protected bool LineBomDefault { get; set; } = true;
    protected string? LineAlternateGroupCode { get; set; }
    protected decimal LineTolerance { get; set; }
    protected string LineIssueMethod { get; set; } = PrMaterialIssueMethods.Manual;
    protected string LineSupplySource { get; set; } = PrMaterialSupplySources.Purchased;
    protected string? LineComponentDefinitionCode { get; set; }
    protected Guid? LineProducingRouteStepKey { get; set; }
    protected long? LineEditUid { get; set; }
    protected string? LineEditTempId { get; set; }
    protected bool ShowMaterialAdvanced { get; set; }
    protected IReadOnlyList<Option> ComponentDefinitionOptions { get; set; } = [];

    // Copy popups state
    protected string? CopySourceProdCode { get; set; }
    protected string? CopySourceDefinitionCode { get; set; }
    protected IReadOnlyList<Option> CopySourceDefinitionOptions { get; set; } = [];
    protected string? CopyTargetProdCode { get; set; }
    protected string? CopyTargetProdDesc { get; set; }
    protected string CopyTargetDefinitionCode { get; set; } = PrProductDefinitionCodes.Standard;
    protected string? CopyPopupError { get; set; }

    protected IReadOnlyList<Option> ProcessTypeOptions { get; } =
        PrProcessTypes.All.Select(x => new Option(x, ProductionSetupText.ProcessType(x))).ToList();
    protected IReadOnlyList<Option> IssueMethodOptions { get; } =
        PrMaterialIssueMethods.All.Select(x => new Option(x, ProductionSetupText.IssueMethod(x))).ToList();
    protected IReadOnlyList<Option> SupplySourceOptions { get; } =
        PrMaterialSupplySources.All.Select(x => new Option(x, ProductionSetupText.SupplySource(x))).ToList();

    protected IEnumerable<Option> WorkCentreOptions => WorkCentres
        .OrderBy(x => x.WrkCtrCd, StringComparer.OrdinalIgnoreCase)
        .Select(x => new Option(x.WrkCtrCd, ProductionSetupText.CodeAndName(x.WrkCtrCd, x.WrkCtrDes)));

    protected IReadOnlyList<PrProcess> AvailableProcessesForSelectedStage =>
        SelectedStage is null || string.IsNullOrWhiteSpace(SelectedStage.WorkCentreCode)
            ? []
            : Processes
                .Where(x => string.Equals(x.WorkCentre, SelectedStage.WorkCentreCode, StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => x.Sequence)
                .ThenBy(x => x.ProcessCd, StringComparer.OrdinalIgnoreCase)
                .ToList();

    protected IEnumerable<Option> ProcessOptionsForSelectedStage => AvailableProcessesForSelectedStage
        .Select(x => new Option(x.ProcessCd, ProductionSetupText.CodeAndName(x.ProcessCd, x.ProcessDes)));

    protected IReadOnlyList<PrMachine> AvailableMachinesForStep =>
        string.IsNullOrWhiteSpace(StepEdit.OperationCode)
            ? []
            : Machines
                .Where(x => string.Equals(x.ProcessCd, StepEdit.OperationCode, StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => x.MachineCd, StringComparer.OrdinalIgnoreCase)
                .ToList();

    protected IEnumerable<Option> MachineOptionsForStep => AvailableMachinesForStep
        .Select(x => new Option(x.MachineCd, ProductionSetupText.CodeAndName(x.MachineCd, x.MachineDes)));

    protected IEnumerable<Option> OperatorOptions => Operators
        .OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
        .Select(x => new Option(x.Code, ProductionSetupText.CodeAndName(x.Code, x.Name)));

    protected bool IsNewMode => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsEditMode => string.Equals(Mode, "edit", StringComparison.OrdinalIgnoreCase);
    protected bool IsViewMode => !IsNewMode && !IsEditMode;
    protected bool IsReadOnlyStatus =>
        Model.Status is PrBomStatuses.Active or PrBomStatuses.Superseded or PrBomStatuses.Inactive;
    protected bool CanEditForm => !IsViewMode && !IsReadOnlyStatus;
    protected bool CanEditProductCode => CanEditForm && IsNewMode && Model.BomHdrId == 0;
    protected bool CanEditDefinitionCode => CanEditForm && Model.BomHdrId == 0;

    protected string PageHeading => IsNewMode ? "New production setup"
        : IsEditMode ? "Edit production setup"
        : "Production setup";
    protected string ModeChip => IsNewMode ? "New" : IsEditMode ? "Edit" : "View";

    protected string RemarkText
    {
        get => Model.Remark ?? string.Empty;
        set => Model.Remark = value;
    }

    protected bool ShowsBuyMakeNotice =>
        CanEditForm
        && !string.IsNullOrWhiteSpace(Model.ProdCode)
        && string.Equals(Model.MfgType, PrMfgTypes.Buy, StringComparison.OrdinalIgnoreCase);

    protected bool HasSetupDetailsErrors => ValidationErrors.Keys.Any(x =>
        x is "DefinitionCode" or "DefinitionName" or "IsDefaultDefinition" or "Prefix" or "Remark");

    protected bool IsEditingExistingStep =>
        StepEdit.Uid > 0 || !string.IsNullOrWhiteSpace(StepEdit.TempId);
    protected bool IsEditingLine =>
        LineEditUid is > 0 || !string.IsNullOrWhiteSpace(LineEditTempId);

    protected bool StepSupportsMachine => PrProcessTypes.SupportsMachine(StepEdit.ProcessType);
    protected bool StepRequiresMachine => StepEdit.ProcessType is PrProcessTypes.Machine or PrProcessTypes.Automated;
    protected bool StepHasMachineInputs => StepRequiresMachine || (StepSupportsMachine && !string.IsNullOrWhiteSpace(StepMachineCode));
    protected bool StepCycleTimeRequired => StepHasMachineInputs
        && StepSetupSeconds <= 0m && StepConversionSeconds <= 0m && StepQueueSeconds <= 0m;
    protected bool StepShowsStandardDuration =>
        PrProcessTypes.IsDurationBased(StepEdit.ProcessType)
        || (string.Equals(StepEdit.ProcessType, PrProcessTypes.Packing, StringComparison.Ordinal)
            && string.IsNullOrWhiteSpace(StepMachineCode));

    protected string QuantityContext =>
        $"{Model.BaseQty:n4} {Model.BaseUom ?? Model.StdUom} of {Model.ProdDesc ?? Model.ProdCode}";

    protected IReadOnlyList<PrProductDefOperationVm> OrderedOperations => Model.Operations
        .OrderBy(x => x.CentralSequence)
        .ThenBy(x => x.WorkCentreCode, StringComparer.OrdinalIgnoreCase)
        .ThenBy(x => x.ProcessSequence)
        .ThenBy(x => x.OperationCode, StringComparer.OrdinalIgnoreCase)
        .ToList();

    protected IReadOnlyList<PrProductDefOperationVm> SelectedStageOperations =>
        SelectedStage is null ? [] : OperationsForStage(SelectedStage);

    protected IReadOnlyList<OperationOption> AllOperationOptions => OrderedOperations
        .Select(x => new OperationOption(
            x.OperationKey,
            $"Stage {x.CentralSequence} · {x.WorkCentreCode} · {ProductionSetupText.CodeAndName(x.OperationCode, x.OperationDescription)}"))
        .ToList();

    protected IReadOnlyList<PrProductDefLineVm> FilteredMaterialLines =>
        (MaterialFilterOperationKey is { } opKey
            ? Model.Lines.Where(x => x.OperationKey == opKey)
            : Model.Lines)
        .OrderBy(x => x.SeqNo)
        .ThenBy(x => x.ICode, StringComparer.OrdinalIgnoreCase)
        .ToList();

    protected IReadOnlyList<ProducerOption> ProducerOptionsForLine
    {
        get
        {
            if (string.IsNullOrWhiteSpace(LineItem))
            {
                return [];
            }

            return Stages
                .Where(s => s.RouteStepKey != Guid.Empty
                            && !string.IsNullOrWhiteSpace(s.WorkCentreCode)
                            && string.Equals(s.OutputItemCode, LineItem, StringComparison.OrdinalIgnoreCase)
                            && OperationsForStage(s).Count > 0)
                .OrderBy(s => s.StageSequence)
                .ThenBy(s => s.WorkCentreCode, StringComparer.OrdinalIgnoreCase)
                .Select(s => new ProducerOption(
                    s.RouteStepKey,
                    $"Stage {s.StageSequence} · {s.WorkCentreCode} → {s.OutputItemCode}"))
                .ToList();
        }
    }

    protected IReadOnlyList<PrProductDefQuickHelper.QuickReadinessIssue> LiveReadinessIssues =>
        PrProductDefQuickHelper.EvaluateReadiness(Model);

    private bool IsStepEditorDirty =>
        CanEditForm
        && (IsEditingExistingStep || !string.IsNullOrWhiteSpace(StepEdit.OperationCode))
        && !string.Equals(_stepEditorSnapshot, SnapshotStepEditor(), StringComparison.Ordinal);
    private bool IsLineEditorDirty =>
        CanEditForm
        && (IsEditingLine || !string.IsNullOrWhiteSpace(LineItem))
        && !string.Equals(_lineEditorSnapshot, SnapshotLineEditor(), StringComparison.Ordinal);
    protected bool HasUnsavedSubEditor => IsStepEditorDirty || IsLineEditorDirty;
    protected bool IsDirty => CanEditForm && !IsLoading
        && !string.Equals(_cleanSnapshot, SnapshotModel(Model), StringComparison.Ordinal);
    protected bool HasUnsavedWork => IsDirty || HasUnsavedSubEditor;

    protected override async Task OnParametersSetAsync()
    {
        CanEdit = await AccessRights.CanAsync(MenuCodes.PlanningProductDef, PermissionCodes.Edit);
        CanAdd = await AccessRights.CanAsync(MenuCodes.PlanningProductDef, PermissionCodes.Add);

        var warehouses = await Lookups.ListActiveWarehousesAsync();
        Warehouses = warehouses.Succeeded ? warehouses.Rows : [];
        if (!warehouses.Succeeded)
        {
            ErrorMessage = warehouses.ErrorMessage ?? "Unable to load warehouses.";
        }

        await LoadRoutingLookupsAsync();

        var key = $"{Mode}|{ProdCode}|{DefinitionCode}|{CopyFromProdQuery}|{CopyFromDefQuery}";
        if (string.Equals(_loadedKey, key, StringComparison.OrdinalIgnoreCase) && !IsLoading)
        {
            return;
        }

        _loadedKey = key;
        await LoadAsync();
    }

    private async Task LoadRoutingLookupsAsync()
    {
        var workCentres = await WorkCentreService.ListAsync();
        var processes = await ProcessService.ListAsync();
        var machines = await MachineService.ListAsync();
        var operators = await OperatorService.ListAsync();
        var prefixes = await WorkPrefixService.ListAsync();
        WorkCentres = workCentres.Succeeded ? workCentres.Value ?? [] : [];
        Processes = processes.Succeeded ? processes.Value ?? [] : [];
        Machines = machines.Succeeded ? machines.Value ?? [] : [];
        Operators = operators.Succeeded ? operators.Value ?? [] : [];
        WorkPrefixes = prefixes.Succeeded ? prefixes.Value ?? [] : [];
    }

    private async Task LoadAsync()
    {
        IsLoading = true;
        ErrorMessage = null;
        ValidationErrors.Clear();
        ExistingSetupsForSelectedProduct = [];
        NeedsDefinitionChoice = false;
        DefinitionChoices = [];
        Stages = [];
        SelectedStage = null;
        MaterialFilterOperationKey = null;

        try
        {
            if (IsNewMode)
            {
                Model = new PrProductDefEditVm
                {
                    Status = PrBomStatuses.Draft,
                    BaseQty = 1m,
                    Version = 1,
                    DefinitionCode = string.IsNullOrWhiteSpace(DefinitionCode)
                        ? PrProductDefinitionCodes.Standard
                        : PrProductDefinitionCodes.Normalize(DefinitionCode),
                    DefinitionName = PrProductDefinitionCodes.StandardName
                };

                IvStockMasterLookupRow? targetItem = null;
                if (!string.IsNullOrWhiteSpace(ProdCode))
                {
                    var code = ProdCode.Trim().ToUpperInvariant();
                    var resolved = await Lookups.ResolveItemAsync(code);
                    if (resolved.Succeeded && resolved.Item is not null)
                    {
                        targetItem = resolved.Item;
                        await ApplySelectedProductAsync(resolved.Item);
                        if (!string.IsNullOrWhiteSpace(DefinitionCode))
                        {
                            Model.DefinitionCode = PrProductDefinitionCodes.Normalize(DefinitionCode);
                        }
                    }
                    else
                    {
                        ErrorMessage = $"Product '{code}' was not found or is inactive.";
                    }
                }

                if (!string.IsNullOrWhiteSpace(CopyFromProdQuery) && targetItem is not null)
                {
                    var srcDef = string.IsNullOrWhiteSpace(CopyFromDefQuery)
                        ? PrProductDefinitionCodes.Standard
                        : PrProductDefinitionCodes.Normalize(CopyFromDefQuery);
                    var srcResult = await ProductDefs.GetAsync(CopyFromProdQuery.Trim().ToUpperInvariant(), srcDef);
                    if (srcResult.Succeeded && srcResult.Data is not null)
                    {
                        Model = PrProductDefQuickHelper.CloneForTargetProduct(
                            srcResult.Data, targetItem, Model.DefinitionCode);
                        RebuildStagesFromModel();
                        StatusMessage = $"Copied setup from {srcResult.Data.ProdCode} [{srcResult.Data.DefinitionCode}]. Review and save.";
                    }
                    else
                    {
                        ErrorMessage = srcResult.Message ?? "Unable to load source setup to copy.";
                    }
                }

                EnsureAtLeastOneStageIfProductChosen();
                ResetStepEditor();
                ResetLineEditor();
                CaptureClean();
                return;
            }

            if (string.IsNullOrWhiteSpace(ProdCode))
            {
                ErrorMessage = "Product code is required.";
                return;
            }

            var prod = ProdCode.Trim().ToUpperInvariant();
            var routeDef = string.IsNullOrWhiteSpace(DefinitionCode)
                ? null
                : PrProductDefinitionCodes.Normalize(DefinitionCode);

            if (routeDef is null)
            {
                var list = await ProductDefs.ListDefinitionsAsync(prod);
                if (!list.Succeeded || list.Data is null || list.Data.Count == 0)
                {
                    ErrorMessage = list.Message ?? $"No production setups found for {prod}.";
                    return;
                }

                if (list.Data.Count == 1)
                {
                    Navigation.NavigateTo(CanonicalUrl(Mode, prod, list.Data[0].DefinitionCode), replace: true);
                    return;
                }

                var defaults = list.Data.Where(x => x.IsDefaultDefinition).ToList();
                if (defaults.Count == 1)
                {
                    Navigation.NavigateTo(CanonicalUrl(Mode, prod, defaults[0].DefinitionCode), replace: true);
                    return;
                }

                NeedsDefinitionChoice = true;
                DefinitionChoices = list.Data;
                return;
            }

            var loaded = await ProductDefs.GetAsync(prod, routeDef);
            if (!loaded.Succeeded || loaded.Data is null)
            {
                ErrorMessage = loaded.Message ?? "Production setup not found.";
                return;
            }

            Model = loaded.Data;
            RebuildStagesFromModel();
            ResetStepEditor();
            ResetLineEditor();
            CaptureClean();
        }
        finally
        {
            IsLoading = false;
        }
    }

    protected void ChooseDefinition(string definitionCode)
    {
        if (!string.IsNullOrWhiteSpace(ProdCode) && !string.IsNullOrWhiteSpace(definitionCode))
        {
            Navigation.NavigateTo(CanonicalUrl(Mode, ProdCode.Trim().ToUpperInvariant(), definitionCode));
        }
    }

    protected Task OnProdCodeChanged(string? code)
    {
        Model.ProdCode = (code ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code))
        {
            Model.ProdDesc = null;
            Model.StdUom = null;
            Model.BaseUom = null;
            Model.MfgType = PrMfgTypes.Buy;
            ExistingSetupsForSelectedProduct = [];
        }

        SyncAutoHeaderStage();
        return Task.CompletedTask;
    }

    protected async Task OnProductSelectedAsync(IvStockMasterLookupRow row)
    {
        await ApplySelectedProductAsync(row);
        EnsureAtLeastOneStageIfProductChosen();
        await InvokeAsync(StateHasChanged);
    }

    private async Task ApplySelectedProductAsync(IvStockMasterLookupRow row)
    {
        Model.ProdCode = row.ICode.Trim().ToUpperInvariant();
        Model.ProdDesc = row.IDesc;
        Model.StdUom = row.StdUom;
        Model.BaseUom = row.StdUom;
        Model.MfgType = PrMfgTypes.Normalize(row.MfgType);
        Model.IsActive = true;
        if (string.IsNullOrWhiteSpace(Model.DefinitionCode))
        {
            Model.DefinitionCode = PrProductDefinitionCodes.Standard;
            Model.DefinitionName = PrProductDefinitionCodes.StandardName;
        }

        SyncAutoHeaderStage();

        if (IsNewMode && Model.BomHdrId == 0)
        {
            var existing = await ProductDefs.ListDefinitionsAsync(Model.ProdCode);
            ExistingSetupsForSelectedProduct = existing.Succeeded && existing.Data is not null
                ? existing.Data
                : [];
        }
    }

    protected void OpenExistingDefinition(PrProductDefinitionLookupRow row)
    {
        var targetMode = string.Equals(row.LatestStatus, PrBomStatuses.Draft, StringComparison.OrdinalIgnoreCase) && CanEdit
            ? "edit"
            : "view";
        Navigation.NavigateTo(CanonicalUrl(targetMode, row.ProdCode, row.DefinitionCode));
    }

    protected void OnBaseQtyChanged(decimal value)
    {
        Model.BaseQty = value;
        SyncAutoHeaderStage();
    }

    protected void OnBaseUomChanged(string value)
    {
        Model.BaseUom = value;
        SyncAutoHeaderStage();
    }

    private void EnsureAtLeastOneStageIfProductChosen()
    {
        if (Stages.Count > 0 || string.IsNullOrWhiteSpace(Model.ProdCode))
        {
            return;
        }

        var firstStage = new StageVm
        {
            RouteStepKey = Guid.NewGuid(),
            StageSequence = 10,
            OutputItemCode = Model.ProdCode,
            OutputItemDescription = Model.ProdDesc,
            OutputBaseQty = Model.BaseQty > 0m ? Model.BaseQty : 1m,
            OutputUom = Model.BaseUom ?? Model.StdUom,
            FollowProductHeader = true
        };
        Stages.Add(firstStage);
        SelectedStage = firstStage;
    }

    private void SyncAutoHeaderStage()
    {
        foreach (var stage in Stages.Where(s => s.FollowProductHeader))
        {
            stage.OutputItemCode = Model.ProdCode;
            stage.OutputItemDescription = Model.ProdDesc;
            stage.OutputBaseQty = Model.BaseQty > 0m ? Model.BaseQty : 1m;
            stage.OutputUom = Model.BaseUom ?? Model.StdUom;
            PropagateStageToOperations(stage);
        }
    }

    private void RebuildStagesFromModel()
    {
        Stages.Clear();
        var grouped = Model.Operations
            .GroupBy(x => (
                Wc: (x.WorkCentreCode ?? string.Empty).Trim().ToUpperInvariant(),
                Output: (x.OutputItemCode ?? string.Empty).Trim().ToUpperInvariant(),
                Seq: x.CentralSequence))
            .OrderBy(g => g.Key.Seq)
            .ThenBy(g => g.Key.Wc, StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            var first = group.First();
            var stepKey = first.RouteStepKey is { } existing && existing != Guid.Empty
                ? existing
                : Guid.NewGuid();
            foreach (var op in group)
            {
                op.RouteStepKey = stepKey;
            }

            Stages.Add(new StageVm
            {
                RouteStepKey = stepKey,
                WorkCentreCode = first.WorkCentreCode,
                WorkCentreDescription = first.WorkCentreDescription,
                StageSequence = first.CentralSequence,
                OutputItemCode = first.OutputItemCode,
                OutputItemDescription = first.OutputItemDescription
                    ?? (string.Equals(first.OutputItemCode, Model.ProdCode, StringComparison.OrdinalIgnoreCase)
                        ? Model.ProdDesc
                        : null),
                OutputBaseQty = first.OutputBaseQty,
                OutputUom = first.OutputUom,
                FollowProductHeader = false
            });
        }

        SelectedStage = Stages.FirstOrDefault();
    }

    protected List<PrProductDefOperationVm> OperationsForStage(StageVm stage) => Model.Operations
        .Where(x => x.RouteStepKey == stage.RouteStepKey)
        .OrderBy(x => x.ProcessSequence)
        .ThenBy(x => x.OperationCode, StringComparer.OrdinalIgnoreCase)
        .ToList();

    protected Task SelectStageAsync(StageVm stage)
    {
        SelectedStage = stage;
        ResetStepEditor();
        return Task.CompletedTask;
    }

    protected Task AddStageAsync()
    {
        ErrorMessage = null;
        var nextSeq = Stages.Count == 0 ? 10 : Stages.Max(x => x.StageSequence) + 10;
        var stage = new StageVm
        {
            RouteStepKey = Guid.NewGuid(),
            StageSequence = nextSeq,
            OutputItemCode = Model.ProdCode,
            OutputItemDescription = Model.ProdDesc,
            OutputBaseQty = Model.BaseQty > 0m ? Model.BaseQty : 1m,
            OutputUom = Model.BaseUom ?? Model.StdUom,
            FollowProductHeader = Stages.Count == 0
        };
        Stages.Add(stage);
        SelectedStage = stage;
        ResetStepEditor();
        return Task.CompletedTask;
    }

    protected Task RemoveStageAsync(StageVm stage)
    {
        ErrorMessage = null;
        var opKeys = OperationsForStage(stage).Select(x => x.OperationKey).ToHashSet();
        if (Model.Lines.Any(x => x.OperationKey is { } ok && opKeys.Contains(ok)))
        {
            ErrorMessage = "Remove the materials linked to this stage's work steps before removing the stage.";
            return Task.CompletedTask;
        }

        if (Model.Lines.Any(x => x.ProducingRouteStepKey == stage.RouteStepKey))
        {
            ErrorMessage = "Another material references this stage as its producer. Update or remove that material first.";
            return Task.CompletedTask;
        }

        Model.Operations.RemoveAll(x => x.RouteStepKey == stage.RouteStepKey);
        Stages.Remove(stage);
        SelectedStage = Stages.FirstOrDefault();
        ResetStepEditor();
        return Task.CompletedTask;
    }

    protected void OnStageWorkCentreChanged(string? workCentreCode)
    {
        if (SelectedStage is null) return;
        var wc = (workCentreCode ?? string.Empty).Trim().ToUpperInvariant();
        if (string.Equals(SelectedStage.WorkCentreCode, wc, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (OperationsForStage(SelectedStage).Count > 0)
        {
            ErrorMessage = "Remove existing work steps from this stage before changing its work centre, or add a new stage.";
            return;
        }

        SelectedStage.WorkCentreCode = wc;
        SelectedStage.WorkCentreDescription = WorkCentres.FirstOrDefault(x =>
            string.Equals(x.WrkCtrCd, wc, StringComparison.OrdinalIgnoreCase))?.WrkCtrDes;
        StepEdit.OperationCode = string.Empty;
        StepMachineCode = null;
        CaptureStepEditorClean();
    }

    protected void OnStageSequenceChanged(int seq)
    {
        if (SelectedStage is null) return;
        SelectedStage.StageSequence = seq;
        PropagateStageToOperations(SelectedStage);
    }

    protected Task OnStageOutputCodeChanged(string? code)
    {
        if (SelectedStage is null) return Task.CompletedTask;
        SelectedStage.OutputItemCode = (code ?? string.Empty).Trim().ToUpperInvariant();
        SelectedStage.FollowProductHeader = false;
        if (string.IsNullOrWhiteSpace(code))
        {
            SelectedStage.OutputItemDescription = null;
        }

        PropagateStageToOperations(SelectedStage);
        return Task.CompletedTask;
    }

    protected Task OnStageOutputSelectedAsync(IvStockMasterLookupRow row)
    {
        if (SelectedStage is null) return Task.CompletedTask;
        SelectedStage.OutputItemCode = row.ICode.Trim().ToUpperInvariant();
        SelectedStage.OutputItemDescription = row.IDesc;
        SelectedStage.OutputUom = row.StdUom;
        SelectedStage.FollowProductHeader = false;
        PropagateStageToOperations(SelectedStage);
        return Task.CompletedTask;
    }

    protected void OnStageOutputQtyChanged(decimal qty)
    {
        if (SelectedStage is null) return;
        SelectedStage.OutputBaseQty = qty;
        SelectedStage.FollowProductHeader = false;
        PropagateStageToOperations(SelectedStage);
    }

    protected void OnStageOutputUomChanged(string uom)
    {
        if (SelectedStage is null) return;
        SelectedStage.OutputUom = uom;
        SelectedStage.FollowProductHeader = false;
        PropagateStageToOperations(SelectedStage);
    }

    private void PropagateStageToOperations(StageVm stage)
    {
        foreach (var op in Model.Operations.Where(x => x.RouteStepKey == stage.RouteStepKey))
        {
            op.WorkCentreCode = stage.WorkCentreCode;
            op.WorkCentreDescription = stage.WorkCentreDescription;
            op.CentralSequence = stage.StageSequence;
            op.OutputItemCode = stage.OutputItemCode;
            op.OutputItemDescription = stage.OutputItemDescription;
            op.OutputBaseQty = stage.OutputBaseQty;
            op.OutputUom = stage.OutputUom;
        }
    }

    protected void OnStepProcessChanged(string? processCode)
    {
        StepEdit.OperationCode = (processCode ?? string.Empty).Trim().ToUpperInvariant();
        // Reset machine if it doesn't belong to the new process
        if (!AvailableMachinesForStep.Any(x => string.Equals(x.MachineCd, StepMachineCode, StringComparison.OrdinalIgnoreCase)))
        {
            StepMachineCode = null;
        }

        // Smart default: if Machine/Automated and exactly one machine exists for this process, select it.
        if (StepRequiresMachine && string.IsNullOrWhiteSpace(StepMachineCode) && AvailableMachinesForStep.Count == 1)
        {
            ApplySelectedMachine(AvailableMachinesForStep[0].MachineCd, copyHourlyCost: true);
        }
    }

    protected void OnStepProcessTypeChanged(string? processType)
    {
        StepEdit.ProcessType = string.IsNullOrWhiteSpace(processType) ? PrProcessTypes.Machine : processType;
        if (!PrProcessTypes.SupportsMachine(StepEdit.ProcessType))
        {
            StepMachineCode = null;
            StepOperatorCode = null;
            StepLabourCostPerOutputUnit = 0m;
        }
        else if (StepRequiresMachine && string.IsNullOrWhiteSpace(StepMachineCode) && AvailableMachinesForStep.Count == 1)
        {
            ApplySelectedMachine(AvailableMachinesForStep[0].MachineCd, copyHourlyCost: true);
        }
    }

    protected void OnStepMachineCodeChanged(string? machineCode)
    {
        var normalized = (machineCode ?? string.Empty).Trim().ToUpperInvariant();
        if (normalized.Length == 0)
        {
            StepMachineCode = null;
            StepOperatorCode = null;
            StepLabourCostPerOutputUnit = 0m;
            return;
        }

        ApplySelectedMachine(normalized, copyHourlyCost: !string.Equals(StepMachineCode, normalized, StringComparison.OrdinalIgnoreCase));
    }

    private void ApplySelectedMachine(string machineCode, bool copyHourlyCost)
    {
        StepMachineCode = machineCode;
        if (copyHourlyCost)
        {
            var master = AvailableMachinesForStep.FirstOrDefault(x =>
                string.Equals(x.MachineCd, machineCode, StringComparison.OrdinalIgnoreCase));
            if (master is not null)
            {
                // Costing guardrail: match original PrProductDefEntry — copy HourlyCost only,
                // never auto-fill SetupSeconds/ConversionSeconds/QueueSeconds (different unit & feeds machine cost).
                StepMachineRatePerHour = decimal.Round(master.HourlyCost, 6, MidpointRounding.AwayFromZero);
            }
        }
    }

    protected Task BeginEditStepAsync(PrProductDefOperationVm op)
    {
        ErrorMessage = null;
        StepEdit = CloneOperation(op);
        var machine = op.Machines.FirstOrDefault();
        if (machine is not null)
        {
            StepMachineCode = machine.MachineCode;
            StepOutputPerCycle = machine.OutputPerCycle;
            StepCycleSeconds = machine.CycleSeconds;
            StepSetupSeconds = machine.SetupSeconds;
            StepConversionSeconds = machine.ConversionSeconds;
            StepQueueSeconds = machine.QueueSeconds;
            StepMachineRatePerHour = machine.MachineRatePerHour;
            StepParallelMachineCount = machine.ParallelMachineCount > 0 ? machine.ParallelMachineCount : 1;
            var labour = machine.Labours.FirstOrDefault();
            StepOperatorCode = labour?.LabourCode;
            StepLabourCostPerOutputUnit = labour?.CostPerOutputUnit ?? 0m;
        }
        else
        {
            ResetMachineInputs();
        }

        CaptureStepEditorClean();
        return Task.CompletedTask;
    }

    protected Task SaveStepAsync()
    {
        ErrorMessage = null;
        if (SelectedStage is null)
        {
            ErrorMessage = "Add or choose a production stage first.";
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(SelectedStage.WorkCentreCode))
        {
            ErrorMessage = "Choose a production area (work centre) for this stage.";
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(SelectedStage.OutputItemCode))
        {
            ErrorMessage = "Choose the item made at this stage.";
            return Task.CompletedTask;
        }

        if (SelectedStage.StageSequence <= 0 || SelectedStage.OutputBaseQty <= 0m)
        {
            ErrorMessage = "Stage order and output quantity must be greater than zero.";
            return Task.CompletedTask;
        }

        // Prevent duplicate (WorkCentre, OutputItem) across two different Stage objects
        var stageKey = PrProductDefCentreProjection.CentreKey.From(SelectedStage.WorkCentreCode, SelectedStage.OutputItemCode);
        if (Stages.Any(s => s.RouteStepKey != SelectedStage.RouteStepKey
                            && PrProductDefCentreProjection.KeysEqual(
                                PrProductDefCentreProjection.CentreKey.From(s.WorkCentreCode, s.OutputItemCode), stageKey)))
        {
            ErrorMessage = $"Another stage already uses {stageKey.WorkCentreCode} producing {stageKey.OutputItemCode}.";
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(StepEdit.OperationCode))
        {
            ErrorMessage = "Choose a work step (process).";
            return Task.CompletedTask;
        }

        if (StepEdit.ProcessSequence <= 0)
        {
            ErrorMessage = "Work step order must be greater than zero.";
            return Task.CompletedTask;
        }

        var duplicateProcess = Model.Operations.Any(x =>
            x.RouteStepKey == SelectedStage.RouteStepKey
            && string.Equals(x.OperationCode, StepEdit.OperationCode, StringComparison.OrdinalIgnoreCase)
            && x.OperationKey != StepEdit.OperationKey);
        if (duplicateProcess)
        {
            ErrorMessage = $"Work step {StepEdit.OperationCode} is already in this stage.";
            return Task.CompletedTask;
        }

        var duplicateSeq = Model.Operations.Any(x =>
            x.RouteStepKey == SelectedStage.RouteStepKey
            && x.ProcessSequence == StepEdit.ProcessSequence
            && x.OperationKey != StepEdit.OperationKey);
        if (duplicateSeq)
        {
            ErrorMessage = $"Step order {StepEdit.ProcessSequence} is already used in this stage.";
            return Task.CompletedTask;
        }

        var machines = new List<PrProductDefMachineVm>();
        if (StepHasMachineInputs)
        {
            if (string.IsNullOrWhiteSpace(StepMachineCode))
            {
                ErrorMessage = "Choose a machine for this work step.";
                return Task.CompletedTask;
            }

            if (StepOutputPerCycle <= 0m || StepParallelMachineCount <= 0
                || StepCycleSeconds < 0m || StepSetupSeconds < 0m
                || StepConversionSeconds < 0m || StepQueueSeconds < 0m
                || StepMachineRatePerHour < 0m)
            {
                ErrorMessage = "Output per cycle and parallel count must be positive; times and rate cannot be negative.";
                return Task.CompletedTask;
            }

            var machineMaster = Machines.FirstOrDefault(x =>
                string.Equals(x.MachineCd, StepMachineCode, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.ProcessCd, StepEdit.OperationCode, StringComparison.OrdinalIgnoreCase));

            var labours = new List<PrProductDefLabourVm>();
            if (!string.IsNullOrWhiteSpace(StepOperatorCode))
            {
                if (StepLabourCostPerOutputUnit < 0m)
                {
                    ErrorMessage = "Labour cost per unit cannot be negative.";
                    return Task.CompletedTask;
                }

                var opMaster = Operators.FirstOrDefault(x =>
                    string.Equals(x.Code, StepOperatorCode, StringComparison.OrdinalIgnoreCase));
                labours.Add(new PrProductDefLabourVm
                {
                    TempId = Guid.NewGuid().ToString("N"),
                    LabourCode = StepOperatorCode.Trim().ToUpperInvariant(),
                    LabourDescription = opMaster?.Name,
                    CostPerOutputUnit = StepLabourCostPerOutputUnit
                });
            }

            machines.Add(new PrProductDefMachineVm
            {
                TempId = Guid.NewGuid().ToString("N"),
                MachineCode = StepMachineCode.Trim().ToUpperInvariant(),
                MachineDescription = machineMaster?.MachineDes,
                ResourceSequence = 10,
                IsPrimary = true,
                Priority = 1,
                OutputPerCycle = StepOutputPerCycle,
                CycleSeconds = StepCycleSeconds,
                SetupSeconds = StepSetupSeconds,
                ConversionSeconds = StepConversionSeconds,
                QueueSeconds = StepQueueSeconds,
                MachineRatePerHour = StepMachineRatePerHour,
                ParallelMachineCount = StepParallelMachineCount,
                Labours = labours
            });
        }
        else if (StepEdit.StandardDurationMinutes < 0m)
        {
            ErrorMessage = "Time needed (minutes) cannot be negative.";
            return Task.CompletedTask;
        }

        var procMaster = Processes.FirstOrDefault(x =>
            string.Equals(x.WorkCentre, SelectedStage.WorkCentreCode, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.ProcessCd, StepEdit.OperationCode, StringComparison.OrdinalIgnoreCase));

        var saved = CloneOperation(StepEdit);
        saved.TempId ??= Guid.NewGuid().ToString("N");
        saved.RouteStepKey = SelectedStage.RouteStepKey;
        saved.WorkCentreCode = SelectedStage.WorkCentreCode;
        saved.WorkCentreDescription = SelectedStage.WorkCentreDescription;
        saved.OutputItemCode = SelectedStage.OutputItemCode;
        saved.OutputItemDescription = SelectedStage.OutputItemDescription;
        saved.CentralSequence = SelectedStage.StageSequence;
        saved.OutputBaseQty = SelectedStage.OutputBaseQty;
        saved.OutputUom = SelectedStage.OutputUom;
        saved.OperationDescription = procMaster?.ProcessDes;
        saved.Machines = machines;
        if (StepHasMachineInputs)
        {
            saved.StandardDurationMinutes = 0m;
        }

        var idx = Model.Operations.FindIndex(x => x.OperationKey == saved.OperationKey);
        if (idx >= 0)
        {
            Model.Operations[idx] = saved;
        }
        else
        {
            Model.Operations.Add(saved);
        }

        PrProductDefQuickHelper.NormalizeStageFinalFlag(
            Model.Operations, SelectedStage.WorkCentreCode, SelectedStage.OutputItemCode, saved);

        Model.Operations = OrderedOperations.ToList();
        if (LineOperationKey is null)
        {
            LineOperationKey = saved.OperationKey;
        }

        ResetStepEditor();
        return Task.CompletedTask;
    }

    protected Task RemoveStepAsync(PrProductDefOperationVm op)
    {
        ErrorMessage = null;
        if (Model.Lines.Any(x => x.OperationKey == op.OperationKey))
        {
            ErrorMessage = "Remove the materials assigned to this work step before removing the step.";
            return Task.CompletedTask;
        }

        var wc = op.WorkCentreCode;
        var output = op.OutputItemCode;
        Model.Operations.Remove(op);
        PrProductDefQuickHelper.NormalizeStageFinalFlag(Model.Operations, wc, output);
        if (LineOperationKey == op.OperationKey)
        {
            LineOperationKey = OrderedOperations.FirstOrDefault()?.OperationKey;
        }

        if (MaterialFilterOperationKey == op.OperationKey)
        {
            MaterialFilterOperationKey = null;
        }

        ResetStepEditor();
        return Task.CompletedTask;
    }

    protected void ResetStepEditor()
    {
        var opsInStage = SelectedStageOperations;
        StepEdit = NewStep();
        StepEdit.ProcessSequence = opsInStage.Count == 0 ? 10 : opsInStage.Max(x => x.ProcessSequence) + 10;
        StepEdit.IsFinalOperation = opsInStage.Count == 0;
        ResetMachineInputs();
        CaptureStepEditorClean();
    }

    private void ResetMachineInputs()
    {
        StepMachineCode = null;
        StepOutputPerCycle = 1m;
        StepCycleSeconds = 0m;
        StepSetupSeconds = 0m;
        StepConversionSeconds = 0m;
        StepQueueSeconds = 0m;
        StepMachineRatePerHour = 0m;
        StepParallelMachineCount = 1;
        StepOperatorCode = null;
        StepLabourCostPerOutputUnit = 0m;
    }

    protected Task JumpToStepMaterialsAsync(PrProductDefOperationVm op)
    {
        LineOperationKey = op.OperationKey;
        MaterialFilterOperationKey = op.OperationKey;
        ActiveTabIndex = 1;
        return Task.CompletedTask;
    }

    protected void SelectMaterialFilter(Guid operationKey)
    {
        MaterialFilterOperationKey = operationKey;
        if (!IsEditingLine)
        {
            LineOperationKey = operationKey;
            CaptureLineEditorClean();
        }
    }

    protected Task OnActiveTabIndexChanged(int index)
    {
        ActiveTabIndex = index;
        if (index == 1 && LineOperationKey is null && OrderedOperations.Count > 0)
        {
            LineOperationKey = OrderedOperations[0].OperationKey;
            CaptureLineEditorClean();
        }

        return Task.CompletedTask;
    }

    protected Task OnLineItemCodeChanged(string? code)
    {
        LineItem = code;
        if (string.IsNullOrWhiteSpace(code))
        {
            LineItemDesc = null;
            LineUom = null;
            LineMfgType = PrMfgTypes.Buy;
            LineProducingRouteStepKey = null;
        }

        return Task.CompletedTask;
    }

    protected async Task OnLineItemSelectedAsync(IvStockMasterLookupRow row)
    {
        LineItem = row.ICode;
        LineItemDesc = row.IDesc;
        LineUom = row.StdUom;
        LineMfgType = PrMfgTypes.Normalize(row.MfgType);
        if (string.IsNullOrWhiteSpace(LineAlternateGroupCode))
        {
            LineAlternateGroupCode = row.ICode;
        }

        if (string.IsNullOrWhiteSpace(LineWarehouse))
        {
            if (!string.IsNullOrWhiteSpace(row.DefWarehouse)
                && Warehouses.Any(w => string.Equals(w.Code, row.DefWarehouse, StringComparison.OrdinalIgnoreCase)))
            {
                LineWarehouse = row.DefWarehouse;
            }
            else if (Warehouses.Count > 0)
            {
                LineWarehouse = Warehouses[0].Code;
            }
        }

        // Smart default: if an earlier stage in this setup produces this item, auto-pick InternalRouteWip!
        var matchingProducer = ProducerOptionsForLine.FirstOrDefault();
        if (matchingProducer is not null && !IsEditingLine)
        {
            LineSupplySource = PrMaterialSupplySources.InternalRouteWip;
            LineProducingRouteStepKey = matchingProducer.Value;
            ShowMaterialAdvanced = true;
        }

        await RefreshComponentDefinitionOptionsAsync();
        await InvokeAsync(StateHasChanged);
    }

    protected void OnLineSupplySourceChanged(string? value)
    {
        LineSupplySource = value ?? PrMaterialSupplySources.Purchased;
        if (!string.Equals(LineSupplySource, PrMaterialSupplySources.SeparateProductDefinition, StringComparison.Ordinal))
        {
            LineComponentDefinitionCode = null;
            ComponentDefinitionOptions = [];
        }
        else
        {
            _ = RefreshComponentDefinitionOptionsAsync();
        }

        if (!string.Equals(LineSupplySource, PrMaterialSupplySources.InternalRouteWip, StringComparison.Ordinal))
        {
            LineProducingRouteStepKey = null;
        }
        else if (LineProducingRouteStepKey is null && ProducerOptionsForLine.Count == 1)
        {
            LineProducingRouteStepKey = ProducerOptionsForLine[0].Value;
        }

        _ = InvokeAsync(StateHasChanged);
    }

    private async Task RefreshComponentDefinitionOptionsAsync()
    {
        ComponentDefinitionOptions = [];
        if (!string.Equals(LineSupplySource, PrMaterialSupplySources.SeparateProductDefinition, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(LineItem))
        {
            return;
        }

        var result = await ProductDefs.ListDefinitionsAsync(LineItem);
        if (!result.Succeeded || result.Data is null)
        {
            return;
        }

        ComponentDefinitionOptions = result.Data
            .Select(x => new Option(x.DefinitionCode, ProductionSetupText.CodeAndName(x.DefinitionCode, x.DefinitionName)))
            .ToList();
        if (ComponentDefinitionOptions.Count == 1 && string.IsNullOrWhiteSpace(LineComponentDefinitionCode))
        {
            LineComponentDefinitionCode = ComponentDefinitionOptions[0].Value;
        }
    }

    protected void BeginEditLine(PrProductDefLineVm line)
    {
        ErrorMessage = null;
        LineEditUid = line.Uid > 0 ? line.Uid : null;
        LineEditTempId = line.TempId;
        LineOperationKey = line.OperationKey;
        LineItem = line.ICode;
        LineItemDesc = line.IName;
        LineUom = line.StdUom;
        LineMfgType = line.MfgType;
        LineStdQty = line.StdQty;
        LineScrapPercent = line.ScrapPercent;
        LineWarehouse = line.Warehouse;
        LineBomDefault = line.BomDefault;
        LineAlternateGroupCode = line.AlternateGroupCode ?? line.ICode;
        LineTolerance = line.Tolerance;
        LineIssueMethod = string.IsNullOrWhiteSpace(line.IssueMethod) ? PrMaterialIssueMethods.Manual : line.IssueMethod;
        LineSupplySource = string.IsNullOrWhiteSpace(line.SupplySource) ? PrMaterialSupplySources.Purchased : line.SupplySource;
        LineComponentDefinitionCode = line.ComponentDefinitionCode;
        LineProducingRouteStepKey = line.ProducingRouteStepKey;
        ShowMaterialAdvanced = !string.Equals(LineSupplySource, PrMaterialSupplySources.Purchased, StringComparison.Ordinal)
            || LineScrapPercent > 0m
            || LineTolerance > 0m
            || !LineBomDefault
            || !string.Equals(LineIssueMethod, PrMaterialIssueMethods.Manual, StringComparison.Ordinal);
        CaptureLineEditorClean();
        _ = RefreshComponentDefinitionOptionsAsync();
    }

    protected Task AddOrUpdateLineAsync()
    {
        ErrorMessage = null;
        if (LineOperationKey is null || Model.Operations.All(x => x.OperationKey != LineOperationKey.Value))
        {
            ErrorMessage = "Choose the work step that uses this material.";
            return Task.CompletedTask;
        }

        var itemCode = (LineItem ?? string.Empty).Trim().ToUpperInvariant();
        if (itemCode.Length == 0)
        {
            ErrorMessage = "Choose a material.";
            return Task.CompletedTask;
        }

        if (string.Equals(itemCode, Model.ProdCode, StringComparison.OrdinalIgnoreCase))
        {
            ErrorMessage = "Material cannot be the same as the finished product.";
            return Task.CompletedTask;
        }

        if (LineStdQty <= 0m)
        {
            ErrorMessage = "Quantity needed must be greater than zero.";
            return Task.CompletedTask;
        }

        if (LineScrapPercent < 0m || LineTolerance < 0m)
        {
            ErrorMessage = "Waste allowance and tolerance cannot be negative.";
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(LineWarehouse))
        {
            ErrorMessage = "Select a warehouse for this material.";
            return Task.CompletedTask;
        }

        var editing = IsEditingLine;
        var existing = Model.Lines.FirstOrDefault(x =>
            x.OperationKey == LineOperationKey
            && string.Equals(x.ICode, itemCode, StringComparison.OrdinalIgnoreCase)
            && !(editing && IsTargetEditingLine(x)));
        if (existing is not null)
        {
            ErrorMessage = $"Material {itemCode} is already listed on this work step.";
            return Task.CompletedTask;
        }

        var altGroup = string.IsNullOrWhiteSpace(LineAlternateGroupCode)
            ? itemCode
            : LineAlternateGroupCode.Trim().ToUpperInvariant();
        var compDef = string.Equals(LineSupplySource, PrMaterialSupplySources.SeparateProductDefinition, StringComparison.Ordinal)
            ? (string.IsNullOrWhiteSpace(LineComponentDefinitionCode) ? null : PrProductDefinitionCodes.Normalize(LineComponentDefinitionCode))
            : null;
        var producerKey = string.Equals(LineSupplySource, PrMaterialSupplySources.InternalRouteWip, StringComparison.Ordinal)
            ? LineProducingRouteStepKey
            : null;

        if (editing)
        {
            var target = Model.Lines.FirstOrDefault(IsTargetEditingLine);
            if (target is not null)
            {
                target.OperationKey = LineOperationKey;
                target.ICode = itemCode;
                target.IName = LineItemDesc;
                target.StdQty = LineStdQty;
                target.StdUom = LineUom;
                target.ScrapPercent = LineScrapPercent;
                target.Warehouse = LineWarehouse;
                target.BomDefault = LineBomDefault;
                target.AlternateGroupCode = altGroup;
                target.Tolerance = LineTolerance;
                target.MfgType = LineMfgType;
                target.IssueMethod = LineIssueMethod;
                target.SupplySource = LineSupplySource;
                target.ComponentDefinitionCode = compDef;
                target.ProducingRouteStepKey = producerKey;
            }
        }
        else
        {
            _tempSeq++;
            var seq = Model.Lines.Count == 0 ? 1 : Model.Lines.Max(x => x.SeqNo) + 1;
            Model.Lines.Add(new PrProductDefLineVm
            {
                TempId = $"Q{_tempSeq}",
                OperationKey = LineOperationKey,
                ICode = itemCode,
                IName = LineItemDesc,
                StdQty = LineStdQty,
                StdUom = LineUom,
                SeqNo = seq,
                ScrapPercent = LineScrapPercent,
                Warehouse = LineWarehouse,
                BomDefault = LineBomDefault,
                AlternateGroupCode = altGroup,
                Tolerance = LineTolerance,
                MfgType = LineMfgType,
                IssueMethod = LineIssueMethod,
                SupplySource = LineSupplySource,
                ComponentDefinitionCode = compDef,
                ProducingRouteStepKey = producerKey
            });
        }

        var keepStep = LineOperationKey;
        ResetLineEditor();
        LineOperationKey = keepStep;
        CaptureLineEditorClean();
        return Task.CompletedTask;
    }

    private bool IsTargetEditingLine(PrProductDefLineVm line) =>
        (LineEditUid is > 0 && line.Uid == LineEditUid)
        || (!string.IsNullOrWhiteSpace(LineEditTempId)
            && string.Equals(line.TempId, LineEditTempId, StringComparison.Ordinal));

    protected void RemoveLine(PrProductDefLineVm line)
    {
        Model.Lines.Remove(line);
        if (IsEditingLine && IsTargetEditingLine(line))
        {
            ResetLineEditor();
        }
    }

    protected void AssignUnassignedLine(PrProductDefLineVm line)
    {
        if (!CanEditForm || LineOperationKey is null) return;
        if (Model.Lines.Any(x => x.OperationKey == LineOperationKey
                                 && string.Equals(x.ICode, line.ICode, StringComparison.OrdinalIgnoreCase)))
        {
            ErrorMessage = $"Material {line.ICode} is already on that work step.";
            return;
        }

        line.OperationKey = LineOperationKey;
    }

    protected void ResetLineEditor()
    {
        LineEditUid = null;
        LineEditTempId = null;
        LineOperationKey ??= MaterialFilterOperationKey ?? OrderedOperations.FirstOrDefault()?.OperationKey;
        LineItem = null;
        LineItemDesc = null;
        LineUom = null;
        LineMfgType = PrMfgTypes.Buy;
        LineStdQty = 1m;
        LineScrapPercent = 0m;
        LineWarehouse = null;
        LineBomDefault = true;
        LineAlternateGroupCode = null;
        LineTolerance = 0m;
        LineIssueMethod = PrMaterialIssueMethods.Manual;
        LineSupplySource = PrMaterialSupplySources.Purchased;
        LineComponentDefinitionCode = null;
        LineProducingRouteStepKey = null;
        ShowMaterialAdvanced = false;
        ComponentDefinitionOptions = [];
        CaptureLineEditorClean();
    }

    protected async Task JumpToReadinessIssueAsync(PrProductDefQuickHelper.QuickReadinessIssue issue)
    {
        if (issue.TabIndex >= 0)
        {
            ActiveTabIndex = issue.TabIndex;
        }

        if (issue.TabIndex == 0)
        {
            if (issue.StageKey is { } sk && Stages.FirstOrDefault(s => s.RouteStepKey == sk) is { } stage)
            {
                SelectedStage = stage;
            }

            if (issue.OperationKey is { } ok && Model.Operations.FirstOrDefault(o => o.OperationKey == ok) is { } op)
            {
                await BeginEditStepAsync(op);
            }
        }
        else if (issue.TabIndex == 1 && issue.OperationKey is { } ok)
        {
            MaterialFilterOperationKey = ok;
            LineOperationKey = ok;
        }
    }

    protected async Task SaveAsync(bool activate)
    {
        if (IsReadOnlyStatus)
        {
            ErrorMessage = $"Version {Model.Version} is read-only. Create a new version to make changes.";
            return;
        }

        if (HasUnsavedSubEditor)
        {
            _pendingSaveActivate = activate;
            ConfirmDiscardVisible = true;
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        ValidationErrors.Clear();
        try
        {
            var isNewOwner = Model.BomHdrId == 0;
            var result = await ProductDefs.SaveAsync(Model, isNewOwner, activate);
            if (!result.Succeeded)
            {
                if (result.ErrorCode == IvMasterErrorCode.Concurrency)
                {
                    ConcurrencyVisible = true;
                    return;
                }

                ValidationErrors = result.ValidationErrors?.ToDictionary(
                    x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase)
                    ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                ErrorMessage = result.Message ?? "Save failed.";
                return;
            }

            StatusMessage = activate
                ? "Production setup saved and active for new work orders."
                : "Draft saved.";
            if (result.Data is not null)
            {
                Model = result.Data;
                RebuildStagesFromModel();
                ResetStepEditor();
                ResetLineEditor();
                CaptureClean();
            }

            var prod = Model.ProdCode;
            var def = string.IsNullOrWhiteSpace(Model.DefinitionCode)
                ? PrProductDefinitionCodes.Standard
                : PrProductDefinitionCodes.Normalize(Model.DefinitionCode);

            if (activate)
            {
                Navigation.NavigateTo(CanonicalUrl("view", prod, def));
                return;
            }

            if (IsNewMode)
            {
                Navigation.NavigateTo(CanonicalUrl("edit", prod, def), replace: true);
            }
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task CreateNewVersionAsync()
    {
        IsSubmitting = true;
        ErrorMessage = null;
        try
        {
            var def = string.IsNullOrWhiteSpace(Model.DefinitionCode)
                ? PrProductDefinitionCodes.Standard
                : PrProductDefinitionCodes.Normalize(Model.DefinitionCode);
            var result = await ProductDefs.CreateNewVersionAsync(Model.ProdCode, def, Model.Version);
            if (!result.Succeeded || result.Data is null)
            {
                ErrorMessage = result.Message ?? "Unable to create new version.";
                return;
            }

            StatusMessage = $"Created draft version {result.Data.Version} from version {Model.Version}.";
            Navigation.NavigateTo(CanonicalUrl("edit", Model.ProdCode, def));
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected Task GoEditAsync()
    {
        var def = string.IsNullOrWhiteSpace(Model.DefinitionCode)
            ? PrProductDefinitionCodes.Standard
            : PrProductDefinitionCodes.Normalize(Model.DefinitionCode);
        Navigation.NavigateTo(CanonicalUrl("edit", Model.ProdCode, def));
        return Task.CompletedTask;
    }

    protected Task GoExplodeAsync()
    {
        var def = string.IsNullOrWhiteSpace(Model.DefinitionCode)
            ? PrProductDefinitionCodes.Standard
            : PrProductDefinitionCodes.Normalize(Model.DefinitionCode);
        Navigation.NavigateTo(
            $"/planning/product-definitions/explode/{Uri.EscapeDataString(Model.ProdCode)}/{Uri.EscapeDataString(def)}");
        return Task.CompletedTask;
    }

    protected Task CancelAsync()
    {
        if (HasUnsavedWork)
        {
            _pendingSaveActivate = null;
            ConfirmDiscardVisible = true;
            return Task.CompletedTask;
        }

        Navigation.NavigateTo("/planning/product-definitions-quick");
        return Task.CompletedTask;
    }

    protected void CancelDiscard()
    {
        ConfirmDiscardVisible = false;
        _pendingSaveActivate = null;
    }

    protected async Task ConfirmDiscardAsync()
    {
        ConfirmDiscardVisible = false;
        ResetStepEditor();
        ResetLineEditor();
        if (_pendingSaveActivate is bool activate)
        {
            _pendingSaveActivate = null;
            await SaveAsync(activate);
            return;
        }

        Navigation.NavigateTo("/planning/product-definitions-quick");
    }

    protected async Task ApplySubEditorAndSaveAsync()
    {
        ErrorMessage = null;
        if (IsStepEditorDirty)
        {
            await SaveStepAsync();
        }

        if (string.IsNullOrWhiteSpace(ErrorMessage) && IsLineEditorDirty)
        {
            await AddOrUpdateLineAsync();
        }

        if (!string.IsNullOrWhiteSpace(ErrorMessage) || HasUnsavedSubEditor)
        {
            ConfirmDiscardVisible = false;
            return;
        }

        ConfirmDiscardVisible = false;
        var activate = _pendingSaveActivate ?? false;
        _pendingSaveActivate = null;
        await SaveAsync(activate);
    }

    protected async Task ReloadAfterConcurrencyAsync()
    {
        ConcurrencyVisible = false;
        await LoadAsync();
    }

    // Copy FROM existing popup (in New mode)
    protected void OpenCopyFromPopup()
    {
        CopyPopupError = null;
        CopySourceProdCode = null;
        CopySourceDefinitionCode = null;
        CopySourceDefinitionOptions = [];
        CopyFromPopupVisible = true;
    }

    protected Task OnCopySourceProdCodeChanged(string? code)
    {
        CopySourceProdCode = code;
        if (string.IsNullOrWhiteSpace(code))
        {
            CopySourceDefinitionCode = null;
            CopySourceDefinitionOptions = [];
        }

        return Task.CompletedTask;
    }

    protected async Task OnCopySourceProductSelectedAsync(IvStockMasterLookupRow row)
    {
        CopyPopupError = null;
        CopySourceProdCode = row.ICode;
        var list = await ProductDefs.ListDefinitionsAsync(row.ICode);
        if (!list.Succeeded || list.Data is null || list.Data.Count == 0)
        {
            CopySourceDefinitionOptions = [];
            CopySourceDefinitionCode = null;
            CopyPopupError = $"Product {row.ICode} has no production setup to copy.";
            return;
        }

        CopySourceDefinitionOptions = list.Data
            .Select(x => new Option(x.DefinitionCode, ProductionSetupText.CodeAndName(x.DefinitionCode, x.DefinitionName)))
            .ToList();
        CopySourceDefinitionCode = list.Data.FirstOrDefault(x => x.IsDefaultDefinition)?.DefinitionCode
            ?? list.Data[0].DefinitionCode;
    }

    protected async Task ApplyCopyFromAsync()
    {
        CopyPopupError = null;
        var srcProd = (CopySourceProdCode ?? string.Empty).Trim().ToUpperInvariant();
        var srcDef = PrProductDefinitionCodes.Normalize(CopySourceDefinitionCode);
        if (srcProd.Length == 0 || srcDef.Length == 0)
        {
            CopyPopupError = "Choose a source product and setup.";
            return;
        }

        IsSubmitting = true;
        try
        {
            var src = await ProductDefs.GetAsync(srcProd, srcDef);
            if (!src.Succeeded || src.Data is null)
            {
                CopyPopupError = src.Message ?? "Unable to load source setup.";
                return;
            }

            IvStockMasterLookupRow targetRow;
            if (!string.IsNullOrWhiteSpace(Model.ProdCode))
            {
                targetRow = new IvStockMasterLookupRow
                {
                    ICode = Model.ProdCode,
                    IDesc = Model.ProdDesc ?? string.Empty,
                    StdUom = Model.StdUom ?? Model.BaseUom ?? string.Empty,
                    MfgType = Model.MfgType
                };
            }
            else
            {
                targetRow = new IvStockMasterLookupRow
                {
                    ICode = string.Empty,
                    IDesc = string.Empty,
                    StdUom = src.Data.StdUom ?? string.Empty,
                    MfgType = PrMfgTypes.Make
                };
            }

            Model = PrProductDefQuickHelper.CloneForTargetProduct(src.Data, targetRow, Model.DefinitionCode);
            RebuildStagesFromModel();
            ResetStepEditor();
            ResetLineEditor();
            CopyFromPopupVisible = false;
            StatusMessage = $"Copied setup from {srcProd} [{srcDef}]. {(string.IsNullOrWhiteSpace(Model.ProdCode) ? "Choose your target product above, then save." : "Review and save.")}";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    // Copy TO another product popup (in View mode)
    protected void OpenCopyToPopup()
    {
        CopyPopupError = null;
        CopyTargetProdCode = null;
        CopyTargetProdDesc = null;
        CopyTargetDefinitionCode = PrProductDefinitionCodes.Standard;
        CopyToPopupVisible = true;
    }

    protected Task OnCopyTargetProdCodeChanged(string? code)
    {
        CopyTargetProdCode = code;
        if (string.IsNullOrWhiteSpace(code))
        {
            CopyTargetProdDesc = null;
        }

        return Task.CompletedTask;
    }

    protected Task OnCopyTargetProductSelected(IvStockMasterLookupRow row)
    {
        CopyTargetProdCode = row.ICode;
        CopyTargetProdDesc = row.IDesc;
        CopyPopupError = null;
        return Task.CompletedTask;
    }

    protected async Task ProceedCopyToAsync()
    {
        CopyPopupError = null;
        var targetProd = (CopyTargetProdCode ?? string.Empty).Trim().ToUpperInvariant();
        if (targetProd.Length == 0)
        {
            CopyPopupError = "Choose a target product.";
            return;
        }

        var targetDef = PrProductDefinitionCodes.Normalize(CopyTargetDefinitionCode);
        if (targetDef.Length == 0)
        {
            targetDef = PrProductDefinitionCodes.Standard;
        }

        if (!PrProductDefinitionCodes.IsValidFormat(targetDef))
        {
            CopyPopupError = "Setup code must be 1–30 characters (A–Z, 0–9, hyphen, underscore).";
            return;
        }

        IsSubmitting = true;
        try
        {
            var resolved = await Lookups.ResolveItemAsync(targetProd);
            if (!resolved.Succeeded || resolved.Item is null)
            {
                CopyPopupError = $"Product '{targetProd}' was not found or is inactive.";
                return;
            }

            var existing = await ProductDefs.ListDefinitionsAsync(targetProd);
            if (existing.Succeeded && existing.Data is not null
                && existing.Data.Any(x => string.Equals(x.DefinitionCode, targetDef, StringComparison.OrdinalIgnoreCase)))
            {
                CopyPopupError = $"{targetProd} [{targetDef}] already exists. Choose a different setup code.";
                return;
            }

            var srcDef = string.IsNullOrWhiteSpace(Model.DefinitionCode)
                ? PrProductDefinitionCodes.Standard
                : PrProductDefinitionCodes.Normalize(Model.DefinitionCode);
            CopyToPopupVisible = false;
            Navigation.NavigateTo(
                $"/planning/product-definitions-quick/new/{Uri.EscapeDataString(targetProd)}/{Uri.EscapeDataString(targetDef)}?copyFromProd={Uri.EscapeDataString(Model.ProdCode)}&copyFromDef={Uri.EscapeDataString(srcDef)}");
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;

    protected string FormatOperationShort(Guid opKey)
    {
        var op = Model.Operations.FirstOrDefault(x => x.OperationKey == opKey);
        return op is null ? "Unknown" : $"{op.WorkCentreCode} · {op.OperationCode}";
    }

    protected static string FormatStepResourceSummary(PrProductDefOperationVm op)
    {
        if (op.Machines.Count > 0)
        {
            var m = op.Machines[0];
            return $"{m.MachineCode} · {m.OutputPerCycle:n2}/cyc · {m.CycleSeconds:n1}s";
        }

        return PrProcessTypes.IsDurationBased(op.ProcessType) || op.ProcessType == PrProcessTypes.Packing
            ? $"{op.StandardDurationMinutes:n2} min"
            : "No machine";
    }

    protected static string FormatStepOperatorSummary(PrProductDefOperationVm op)
    {
        var labour = op.Machines.SelectMany(m => m.Labours).FirstOrDefault();
        if (labour is null)
        {
            return "—";
        }

        return labour.CostPerOutputUnit > 0m
            ? $"{labour.LabourCode} ({labour.CostPerOutputUnit:n4})"
            : labour.LabourCode;
    }

    private static string CanonicalUrl(string mode, string prodCode, string definitionCode) =>
        $"/planning/product-definitions-quick/{mode}/{Uri.EscapeDataString(prodCode)}/{Uri.EscapeDataString(definitionCode)}";

    private static PrProductDefOperationVm NewStep() => new()
    {
        ProcessSequence = 10,
        ProcessType = PrProcessTypes.Machine
    };

    private static PrProductDefOperationVm CloneOperation(PrProductDefOperationVm x) => new()
    {
        OperationKey = x.OperationKey,
        RouteStepKey = x.RouteStepKey,
        Uid = x.Uid,
        TempId = x.TempId,
        WorkCentreCode = x.WorkCentreCode,
        WorkCentreDescription = x.WorkCentreDescription,
        OutputItemCode = x.OutputItemCode,
        OutputItemDescription = x.OutputItemDescription,
        CentralSequence = x.CentralSequence,
        OutputBaseQty = x.OutputBaseQty,
        OutputUom = x.OutputUom,
        OperationCode = x.OperationCode,
        OperationDescription = x.OperationDescription,
        ProcessSequence = x.ProcessSequence,
        ProcessType = x.ProcessType,
        StandardDurationMinutes = x.StandardDurationMinutes,
        SetupLossQty = x.SetupLossQty,
        OperationLossQty = x.OperationLossQty,
        UtilitiesOverheadCostPerOutputUnit = x.UtilitiesOverheadCostPerOutputUnit,
        OtherCostPerOutputUnit = x.OtherCostPerOutputUnit,
        IsFinalOperation = x.IsFinalOperation,
        Remark = x.Remark,
        Machines = x.Machines.Select(m => new PrProductDefMachineVm
        {
            Uid = m.Uid,
            TempId = m.TempId,
            MachineCode = m.MachineCode,
            MachineDescription = m.MachineDescription,
            ResourceSequence = m.ResourceSequence,
            IsPrimary = m.IsPrimary,
            Priority = m.Priority,
            OutputPerCycle = m.OutputPerCycle,
            MachineRatePerHour = m.MachineRatePerHour,
            CycleSeconds = m.CycleSeconds,
            ConversionSeconds = m.ConversionSeconds,
            SetupSeconds = m.SetupSeconds,
            QueueSeconds = m.QueueSeconds,
            ParallelMachineCount = m.ParallelMachineCount,
            Labours = m.Labours.Select(l => new PrProductDefLabourVm
            {
                Uid = l.Uid,
                TempId = l.TempId,
                LabourCode = l.LabourCode,
                LabourDescription = l.LabourDescription,
                CostPerOutputUnit = l.CostPerOutputUnit
            }).ToList()
        }).ToList()
    };

    private void CaptureClean()
    {
        _cleanSnapshot = SnapshotModel(Model);
        CaptureStepEditorClean();
        CaptureLineEditorClean();
    }

    private void CaptureStepEditorClean() => _stepEditorSnapshot = SnapshotStepEditor();
    private void CaptureLineEditorClean() => _lineEditorSnapshot = SnapshotLineEditor();

    private string SnapshotStepEditor() => JsonSerializer.Serialize(new
    {
        StepEdit.OperationCode,
        StepEdit.ProcessSequence,
        StepEdit.ProcessType,
        StepEdit.StandardDurationMinutes,
        StepEdit.SetupLossQty,
        StepEdit.OperationLossQty,
        StepEdit.UtilitiesOverheadCostPerOutputUnit,
        StepEdit.OtherCostPerOutputUnit,
        StepEdit.IsFinalOperation,
        StepEdit.Remark,
        StepMachineCode,
        StepOutputPerCycle,
        StepCycleSeconds,
        StepSetupSeconds,
        StepConversionSeconds,
        StepQueueSeconds,
        StepMachineRatePerHour,
        StepParallelMachineCount,
        StepOperatorCode,
        StepLabourCostPerOutputUnit
    });

    private string SnapshotLineEditor() => JsonSerializer.Serialize(new
    {
        LineOperationKey,
        LineItem,
        LineStdQty,
        LineScrapPercent,
        LineWarehouse,
        LineBomDefault,
        LineAlternateGroupCode,
        LineTolerance,
        LineIssueMethod,
        LineSupplySource,
        LineComponentDefinitionCode,
        LineProducingRouteStepKey,
        LineEditUid,
        LineEditTempId
    });

    private static string SnapshotModel(PrProductDefEditVm m) => JsonSerializer.Serialize(new
    {
        m.ProdCode,
        m.BaseQty,
        m.BaseUom,
        m.Prefix,
        m.Remark,
        m.DefinitionCode,
        m.DefinitionName,
        m.IsDefaultDefinition,
        m.Status,
        m.Version,
        Operations = m.Operations.Select(o => new
        {
            o.OperationKey,
            o.RouteStepKey,
            o.WorkCentreCode,
            o.OutputItemCode,
            o.CentralSequence,
            o.OutputBaseQty,
            o.OutputUom,
            o.OperationCode,
            o.ProcessSequence,
            o.ProcessType,
            o.StandardDurationMinutes,
            o.SetupLossQty,
            o.OperationLossQty,
            o.UtilitiesOverheadCostPerOutputUnit,
            o.OtherCostPerOutputUnit,
            o.IsFinalOperation,
            o.Remark,
            Machines = o.Machines.Select(mc => new
            {
                mc.MachineCode,
                mc.OutputPerCycle,
                mc.CycleSeconds,
                mc.SetupSeconds,
                mc.ConversionSeconds,
                mc.QueueSeconds,
                mc.MachineRatePerHour,
                mc.ParallelMachineCount,
                Labours = mc.Labours.Select(l => new { l.LabourCode, l.CostPerOutputUnit })
            })
        }),
        Lines = m.Lines.Select(l => new
        {
            l.OperationKey,
            l.ICode,
            l.StdQty,
            l.StdUom,
            l.SeqNo,
            l.ScrapPercent,
            l.Warehouse,
            l.BomDefault,
            l.AlternateGroupCode,
            l.Tolerance,
            l.IssueMethod,
            l.SupplySource,
            l.ComponentDefinitionCode,
            l.ProducingRouteStepKey
        })
    });

    protected sealed class StageVm
    {
        public Guid RouteStepKey { get; set; } = Guid.NewGuid();
        public string WorkCentreCode { get; set; } = string.Empty;
        public string? WorkCentreDescription { get; set; }
        public int StageSequence { get; set; } = 10;
        public string OutputItemCode { get; set; } = string.Empty;
        public string? OutputItemDescription { get; set; }
        public decimal OutputBaseQty { get; set; } = 1m;
        public string? OutputUom { get; set; }
        public bool FollowProductHeader { get; set; }
    }

    protected sealed record Option(string Value, string Text);
    protected sealed record OperationOption(Guid? Value, string Text);
    protected sealed record ProducerOption(Guid? Value, string Text);
}
