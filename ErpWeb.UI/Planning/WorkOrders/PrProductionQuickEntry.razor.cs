using System.Text.Json;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Production;
using ErpWeb.Model.Entities.Production;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;

namespace ErpWeb.UI.Planning.WorkOrders;

public partial class PrProductionQuickEntry : PageBase
{
    [Inject] private IProductionQuickEntryService QuickEntry { get; set; } = default!;
    [Inject] private IProductionOutputService Outputs { get; set; } = default!;
    [Inject] private IProductionFinishedGoodReceiptService FgReceipts { get; set; } = default!;
    [Inject] private IIvInventoryLookupService InventoryLookups { get; set; } = default!;

    private static readonly JsonSerializerOptions DraftJsonOptions = new(JsonSerializerDefaults.Web);

    protected ProductionQuickEntryCapabilities Capabilities { get; set; } = new();
    protected bool IsBootstrapping = true;
    protected bool IsSubmitting;
    protected string? StatusMessage;
    protected int ActiveTabIndex;

    // ── Daily Output tab state ────────────────────────────────────────────────
    protected DateTime DailyEffectiveDate = DateTime.Now;
    protected string? DailyDefaultShift;
    protected string? DailyDefaultOperator;
    protected string? DailyFilterWorkCentre;
    protected string? DailyFilterPlannedMachine;
    protected string? DailyFilterWorkOrder;
    protected ProductionEligibleOperationFilterOptions DailyFilterOptions { get; set; } = new();
    protected IReadOnlyList<ProductionOutputChoice> DailyShifts { get; set; } = [];
    protected IReadOnlyList<ProductionOutputChoice> DailyOperators { get; set; } = [];
    protected List<QuickDailyRowVm> DailyRows { get; set; } = [];
    protected List<QuickEntryDuplicateWarning> DailyDuplicateWarnings { get; set; } = [];
    protected List<long> LastPostedFinalFgWorkOrderIds { get; set; } = [];
    protected bool HasRecoverableDailyDraft;
    protected DateTime? DailyDraftUpdatedAt;
    private string? _recoverableDailyDraftJson;

    protected bool AddRowPopupVisible;
    protected string AddRowSearchWo = string.Empty;
    protected List<ProductionEligibleOperationRow> AddRowCandidates { get; set; } = [];

    protected bool DetailPopupVisible;
    protected QuickDailyRowVm? EditingDetailRow;
    protected ProductionOutputEntryLookups DetailLookups { get; set; } = new();
    protected IReadOnlyList<ProductionOutputChoice> VarianceReasonChoices { get; } =
        ProductionMaterialVarianceReasonCodes.UserSelectable
            .Select(code => new ProductionOutputChoice(code, code))
            .ToList();

    protected bool DailyConfirmPopupVisible;
    protected string PendingDailyMode = ProductionQuickEntryModes.SaveOnly;
    protected string DailyConfirmTitle = string.Empty;
    protected string DailyConfirmBody = string.Empty;
    protected string DailyConfirmScopeSummary = string.Empty;
    protected IReadOnlyList<DailyMachineConfirmation> DailyConfirmMachines { get; private set; } = [];
    private QuickEntryDailyBatchRequest? _confirmedDailyRequest;
    protected sealed record DailyMachineConfirmation(string WorkOrder, string Operation, string? PlannedMachine, string? ActualMachine);

    // ── FG Receipt tab state ──────────────────────────────────────────────────
    protected DateTime FgEffectiveDate = DateTime.Now;
    protected string? FgDefaultWarehouse;
    protected string? FgDefaultLocation;
    protected string? FgDefaultRemarks;
    protected string? FgFilterWorkCentre;
    protected string? FgFilterWorkOrder;
    protected string? FgPreparedHeading;
    protected FinishedGoodSourceFilterOptions FgFilterOptions { get; set; } = new();
    protected List<ProductionOutputChoice> Warehouses { get; set; } = [];
    protected List<ProductionOutputChoice> FgDefaultLocations { get; set; } = [];
    protected List<QuickFgRowVm> FgRows { get; set; } = [];

    protected bool FgConfirmPopupVisible;
    protected string PendingFgMode = ProductionQuickEntryModes.SaveOnly;
    protected string FgConfirmTitle = string.Empty;
    protected string FgConfirmBody = string.Empty;
    protected bool FgPhysicalHandoverConfirmed;

    // ── Pending / Results tab state ───────────────────────────────────────────
    protected bool IncludeBranchBatches;
    protected List<QuickEntryBatchSummary> Batches { get; set; } = [];
    protected int BatchTotalCount;
    protected QuickEntryBatchResult? SelectedBatch;
    protected bool RetryPostConfirmVisible;
    protected bool RetryFgHandoverConfirmed;

    protected bool HasUnsavedEdits =>
        DailyRows.Any(x => x.IsEntered && (!x.SavedDocumentId.HasValue || x.EditedAfterSave))
        || FgRows.Any(x => x.ReceiveQty is > 0m);

    protected int DailyEnteredCount => DailyRows.Count(x => x.IsEntered);
    protected int DailySavedCount => DailyRows.Count(x => x.ActionStatus == ProductionQuickEntryActionStatuses.DraftSaved);
    protected int DailyPostedCount => DailyRows.Count(x => x.ActionStatus == ProductionQuickEntryActionStatuses.Posted);
    protected int DailyBlockedCount => DailyRows.Count(x => x.ActionStatus is ProductionQuickEntryActionStatuses.ValidationFailed
        or ProductionQuickEntryActionStatuses.PostBlocked
        or ProductionQuickEntryActionStatuses.DraftChanged
        or ProductionQuickEntryActionStatuses.Archived);
    protected int DailyUnknownCount => DailyRows.Count(x => x.ActionStatus is ProductionQuickEntryActionStatuses.OutcomeUnknown
        or ProductionQuickEntryActionStatuses.NeedsManualReview);
    protected int DailySelectedSavedCount => DailyRows.Count(x => x.Selected && x.SavedDocumentId.HasValue && x.ActionStatus == ProductionQuickEntryActionStatuses.DraftSaved);

    protected IReadOnlyDictionary<string, decimal> DailyTotalsByUom => DailyRows
        .Where(x => x.GoodQty is > 0m)
        .GroupBy(x => string.IsNullOrWhiteSpace(x.OutputUom) ? "UOM" : x.OutputUom, StringComparer.OrdinalIgnoreCase)
        .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => IvQty.Round(g.Sum(x => x.GoodQty ?? 0m)));

    protected int FgSelectedCount => FgRows.Count(x => x.Selected);
    protected int FgEnteredCount => FgRows.Count(x => x.ReceiveQty is > 0m);

    protected override async Task OnPageInitializedAsync()
    {
        IsBootstrapping = true;
        ErrorMessage = null;
        try
        {
            var caps = await QuickEntry.GetCapabilitiesAsync();
            if (!caps.Succeeded || caps.Data is null)
            {
                ErrorMessage = caps.Message ?? "Unable to load Production Quick Entry capabilities.";
                return;
            }

            Capabilities = caps.Data;
            DailyEffectiveDate = Capabilities.DefaultBusinessDate;
            FgEffectiveDate = Capabilities.DefaultBusinessDate;

            if (!Capabilities.FeatureEnabled)
                return;

            if (Capabilities.CanDailyAccess)
            {
                await LoadDailyFilterOptionsAsync();
                await CheckRecoverableDailyDraftAsync();
            }

            if (Capabilities.CanFgAccess)
            {
                await LoadWarehousesAsync();
                await LoadFgFilterOptionsAsync();
            }
        }
        finally
        {
            IsBootstrapping = false;
        }
    }

    protected Task OnBeforeInternalNavigationAsync(LocationChangingContext context)
    {
        if (IsSubmitting)
            context.PreventNavigation();
        return Task.CompletedTask;
    }

    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;

    protected async Task OnActiveTabChangedAsync(int index)
    {
        ActiveTabIndex = index;
        if (index == 2)
            await LoadBatchesAsync();
    }

    protected async Task OpenResultsTabAsync(long? selectBatchId = null)
    {
        ActiveTabIndex = 2;
        await LoadBatchesAsync();
        if (selectBatchId.HasValue)
            await SelectBatchAsync(selectBatchId.Value);
    }

    // ── Daily Output workflow ─────────────────────────────────────────────────

    private async Task LoadDailyFilterOptionsAsync()
    {
        var opts = await Outputs.GetEligibleOperationFilterOptionsAsync();
        if (opts.Succeeded && opts.Data is not null)
            DailyFilterOptions = opts.Data;
    }

    private async Task CheckRecoverableDailyDraftAsync()
    {
        var draft = await QuickEntry.GetWorkingDraftAsync(ProductionQuickEntryDocumentKinds.DailyOutput);
        if (draft.Succeeded && draft.Data is not null)
        {
            HasRecoverableDailyDraft = true;
            DailyDraftUpdatedAt = draft.Data.UpdatedDate;
            _recoverableDailyDraftJson = draft.Data.PayloadJson;
        }
    }

    protected async Task LoadDailyJobsAsync()
    {
        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            var result = await Outputs.SearchEligibleOperationsAsync(new ProductionEligibleOperationQuery
            {
                WorkOrderNo = NullIfEmpty(DailyFilterWorkOrder),
                WorkCentreCode = NullIfEmpty(DailyFilterWorkCentre),
                MachineCode = NullIfEmpty(DailyFilterPlannedMachine),
                ExactMatch = true,
                Skip = 0,
                Take = 60,
            });
            if (!result.Succeeded || result.Data is null)
            {
                ErrorMessage = result.Message ?? "Unable to load eligible operations.";
                return;
            }

            // Preserve any unsaved entered rows already in the session while refreshing untouched rows.
            var preserved = DailyRows.Where(x => x.IsEntered || x.SavedDocumentId.HasValue).ToList();
            var preservedOps = preserved.Select(x => x.WorkOrderOperationId).ToHashSet();

            var loaded = new List<QuickDailyRowVm>(preserved);
            foreach (var op in result.Data.Rows)
            {
                if (preservedOps.Contains(op.WorkOrderOperationId))
                    continue;
                loaded.Add(CreateDailyRowVm(op));
            }

            DailyRows = loaded;
            if (DailyRows.Count > 0 && (DailyShifts.Count == 0 || DailyOperators.Count == 0))
            {
                var lookupRes = await Outputs.GetEntryLookupsAsync(DailyRows[0].WorkOrderOperationId);
                if (lookupRes.Succeeded && lookupRes.Data is not null)
                {
                    DailyShifts = lookupRes.Data.Shifts;
                    DailyOperators = lookupRes.Data.Operators;
                }
            }

            await RefreshDailyDuplicateWarningsAsync();
            StatusMessage = $"Loaded {result.Data.Rows.Count} eligible operation(s) ({result.Data.TotalCount} total matching filters).";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private QuickDailyRowVm CreateDailyRowVm(ProductionEligibleOperationRow op) => new()
    {
        ClientRowKey = Guid.NewGuid(),
        CreateRequestId = Guid.NewGuid(),
        WorkOrderId = op.WorkOrderId,
        WorkOrderNo = op.WorkOrderNo,
        ProductCode = op.ProductCode,
        OutputItemCode = op.OutputItemCode,
        WorkOrderOperationId = op.WorkOrderOperationId,
        OperationCode = op.OperationCode,
        WorkCentreCode = op.WorkCentreCode,
        StageSequence = op.StageSequence,
        ProcessSequence = op.ProcessSequence,
        PlannedMachineCode = op.SelectedMachineCode,
        PostedRemainingQty = op.RemainingQty,
        OutputUom = op.OutputUom ?? string.Empty,
        ProductionDate = DailyEffectiveDate,
        ShiftCode = DailyDefaultShift,
        OperatorCode = DailyDefaultOperator,
        ActualMachineCode = op.SelectedMachineCode,
    };

    protected void OnDailyEffectiveDateChanged(DateTime date)
    {
        DailyEffectiveDate = date;
        foreach (var row in DailyRows.Where(x => !x.HasRowOverride && !x.SavedDocumentId.HasValue))
            row.ProductionDate = date;
    }

    protected void OnDailyDefaultShiftChanged(string? shift)
    {
        DailyDefaultShift = shift;
        foreach (var row in DailyRows.Where(x => !x.HasRowOverride && !x.SavedDocumentId.HasValue))
            row.ShiftCode = shift;
    }

    protected void OnDailyDefaultOperatorChanged(string? op)
    {
        DailyDefaultOperator = op;
        foreach (var row in DailyRows.Where(x => !x.HasRowOverride && !x.SavedDocumentId.HasValue))
            row.OperatorCode = op;
    }

    protected void OnDailyGoodChanged(QuickDailyRowVm row, decimal? value)
    {
        row.GoodQty = value;
        MarkDailyRowQuantityEdited(row);
    }

    protected void OnDailyScrapChanged(QuickDailyRowVm row, decimal? value)
    {
        row.ScrapQty = value;
        MarkDailyRowQuantityEdited(row);
    }

    protected void OnDailyRejectChanged(QuickDailyRowVm row, decimal? value)
    {
        row.RejectQty = value;
        MarkDailyRowQuantityEdited(row);
    }

    protected void OnDailyHoldChanged(QuickDailyRowVm row, decimal? value)
    {
        row.HoldQty = value;
        MarkDailyRowQuantityEdited(row);
    }

    private static void MarkDailyRowQuantityEdited(QuickDailyRowVm row)
    {
        if (row.SavedDocumentId.HasValue && row.ActionStatus == ProductionQuickEntryActionStatuses.DraftSaved)
            row.EditedAfterSave = true;

        RecalcMaterialOverrideStandards(row);
    }

    protected async Task OpenAddRowPopupAsync()
    {
        AddRowPopupVisible = true;
        await SearchAddRowOperationsAsync();
    }

    protected void OnAddRowSearchChanged(string value) => AddRowSearchWo = value;

    protected async Task SearchAddRowOperationsAsync()
    {
        var result = await Outputs.SearchEligibleOperationsAsync(new ProductionEligibleOperationQuery
        {
            WorkOrderNo = NullIfEmpty(AddRowSearchWo),
            ExactMatch = false,
            Skip = 0,
            Take = 20,
        });
        AddRowCandidates = result.Succeeded && result.Data is not null ? result.Data.Rows.ToList() : [];
    }

    protected void AddOperationRow(ProductionEligibleOperationRow op)
    {
        // Always generates a fresh ClientRowKey & CreateRequestId so repeated runs for the same
        // operation on different machines/lots/runs are explicitly supported.
        DailyRows.Add(CreateDailyRowVm(op));
        StatusMessage = $"Added row for {op.WorkOrderNo} / {op.OperationCode}.";
    }

    protected async Task OpenDailyRowDetailAsync(QuickDailyRowVm row)
    {
        EditingDetailRow = row;
        var lookups = await Outputs.GetEntryLookupsAsync(row.WorkOrderOperationId);
        DetailLookups = lookups.Succeeded && lookups.Data is not null ? lookups.Data : new();
        if (row.SavedDocumentId.HasValue && row.ActualMachineCode is { Length: > 0 } savedMachine
            && !DetailLookups.Machines.Any(x => string.Equals(x.Code, savedMachine, StringComparison.OrdinalIgnoreCase)))
        {
            DetailLookups = new ProductionOutputEntryLookups
            {
                Shifts = DetailLookups.Shifts,
                Machines = [.. DetailLookups.Machines, new(savedMachine, savedMachine)],
                Operators = DetailLookups.Operators
            };
        }
        if (!row.UseStandardMaterials && row.MaterialEdits.Count == 0)
            await LoadRowMaterialsFromWorkspaceAsync(row);
        DetailPopupVisible = true;
    }

    protected void OnDetailActualMachineChanged(string? value)
    {
        if (EditingDetailRow is null) return;
        EditingDetailRow.ActualMachineCode = value;
        EditingDetailRow.HasRowOverride = true;
        if (EditingDetailRow.SavedDocumentId.HasValue)
            EditingDetailRow.EditedAfterSave = true;
    }

    protected void OnDetailOperatorChanged(string? value)
    {
        if (EditingDetailRow is null) return;
        EditingDetailRow.OperatorCode = value;
        EditingDetailRow.HasRowOverride = true;
        if (EditingDetailRow.SavedDocumentId.HasValue)
            EditingDetailRow.EditedAfterSave = true;
    }

    protected async Task OnDetailUseStandardMaterialsChangedAsync(bool useStandard)
    {
        if (EditingDetailRow is null) return;
        EditingDetailRow.UseStandardMaterials = useStandard;
        EditingDetailRow.HasRowOverride = true;
        if (EditingDetailRow.SavedDocumentId.HasValue)
            EditingDetailRow.EditedAfterSave = true;
        if (!useStandard)
            await LoadRowMaterialsFromWorkspaceAsync(EditingDetailRow);
    }

    private async Task LoadRowMaterialsFromWorkspaceAsync(QuickDailyRowVm row)
    {
        var ws = await Outputs.GetWorkspaceAsync(row.WorkOrderOperationId, row.ProductionDate);
        if (!ws.Succeeded || ws.Data is null)
        {
            ErrorMessage = ws.Message ?? "Unable to load operation material workspace.";
            return;
        }

        var existingById = row.MaterialEdits.Where(x => !x.IsHandoff).ToDictionary(x => x.WorkOrderMaterialId);
        row.PlannedOutputQty = ws.Data.Operation.PlannedOutputQty;
        row.MaterialEdits = ws.Data.Materials.Select(m =>
        {
            var prev = !m.IsHandoff && existingById.TryGetValue(m.WorkOrderMaterialId, out var p) ? p : null;
            return new QuickDailyMaterialEditVm
            {
                WorkOrderMaterialId = m.WorkOrderMaterialId,
                ComponentCode = m.ComponentCode,
                RequiredUom = m.RequiredUom,
                RequiredQty = m.RequiredQty,
                TolerancePercent = m.TolerancePercent,
                IsHandoff = m.IsHandoff,
                StandardQty = m.StandardQty,
                MaxConsumeQty = m.MaxConsumeQty,
                ConsumeQty = prev?.ConsumeQty ?? m.StandardQty,
                VarianceReasonCode = prev?.VarianceReasonCode ?? m.VarianceReasonCode,
                VarianceReasonText = prev?.VarianceReasonText ?? m.VarianceReasonText,
            };
        }).ToList();
        RecalcMaterialOverrideStandards(row);
    }

    private static void RecalcMaterialOverrideStandards(QuickDailyRowVm row)
    {
        if (row.MaterialEdits.Count == 0 || row.PlannedOutputQty <= 0m) return;
        var processed = ProductionMaterialExecutionCalc.ProcessedThisPost(
            row.GoodQty ?? 0m, row.ScrapQty ?? 0m, row.RejectQty ?? 0m, row.HoldQty ?? 0m);
        foreach (var mat in row.MaterialEdits)
        {
            if (mat.IsHandoff)
            {
                mat.StandardQty = processed;
                mat.MaxConsumeQty = processed;
                mat.ConsumeQty = processed;
                continue;
            }

            var std = ProductionMaterialExecutionCalc.DailyProductionStandardQty(
                mat.RequiredQty, row.PlannedOutputQty, processed);
            mat.StandardQty = std;
            mat.MaxConsumeQty = ProductionMaterialExecutionCalc.DailyProductionMaxQty(std, mat.TolerancePercent);
        }
    }

    protected void CloseDailyRowDetail()
    {
        DetailPopupVisible = false;
        EditingDetailRow = null;
    }

    protected async Task SaveDailyWorkingDraftAsync()
    {
        var json = JsonSerializer.Serialize(DailyRows, DraftJsonOptions);
        var res = await QuickEntry.SaveWorkingDraftAsync(ProductionQuickEntryDocumentKinds.DailyOutput, json);
        if (!res.Succeeded || res.Data is null)
        {
            ErrorMessage = res.Message ?? "Unable to save working draft.";
            return;
        }

        HasRecoverableDailyDraft = false;
        DailyDraftUpdatedAt = res.Data.UpdatedDate;
        StatusMessage = $"Working draft saved at {res.Data.UpdatedDate:HH:mm:ss}.";
    }

    protected Task RestoreDailyWorkingDraftAsync()
    {
        if (string.IsNullOrWhiteSpace(_recoverableDailyDraftJson))
            return Task.CompletedTask;
        try
        {
            var restored = JsonSerializer.Deserialize<List<QuickDailyRowVm>>(_recoverableDailyDraftJson, DraftJsonOptions);
            if (restored is not null)
            {
                DailyRows = restored;
                HasRecoverableDailyDraft = false;
                StatusMessage = $"Restored {DailyRows.Count} working draft row(s).";
            }
        }
        catch (JsonException)
        {
            ErrorMessage = "Saved working draft format could not be read.";
        }
        return Task.CompletedTask;
    }

    protected async Task AbandonDailyWorkingDraftAsync()
    {
        await QuickEntry.AbandonWorkingDraftAsync(ProductionQuickEntryDocumentKinds.DailyOutput);
        HasRecoverableDailyDraft = false;
        _recoverableDailyDraftJson = null;
        StatusMessage = "Working draft abandoned.";
    }

    protected async Task OpenDailyConfirmPopupAsync(string mode)
    {
        if (IsSubmitting) return;
        PendingDailyMode = mode;
        var targetRows = mode == ProductionQuickEntryModes.PostOnly
            ? DailyRows.Where(x => x.Selected && x.SavedDocumentId.HasValue && x.ActionStatus == ProductionQuickEntryActionStatuses.DraftSaved).ToList()
            : DailyRows.Where(x => x.IsEntered).ToList();

        DailyConfirmTitle = mode switch
        {
            ProductionQuickEntryModes.SaveOnly => "Confirm Save All Daily Output Drafts",
            ProductionQuickEntryModes.PostOnly => "Confirm Post Selected Daily Output Drafts",
            _ => "Confirm Save & Post All Daily Output Rows"
        };
        DailyConfirmScopeSummary = mode == ProductionQuickEntryModes.PostOnly
            ? $"{targetRows.Count} checked saved NEW draft(s)"
            : $"{targetRows.Count} entered row(s) across all loaded pages";
        DailyConfirmBody = mode == ProductionQuickEntryModes.SaveOnly
            ? "Create or update individual standard Daily Production NEW drafts for every entered row?"
            : "Post confirmed Daily Production documents to WIP/material balances using guarded version checks?";
        IsSubmitting = true;
        ErrorMessage = null;
        try
        {
            // Working drafts saved before machine details were stored need the saved document
            // values for Post Selected. Unsaved row edits are not part of that posting mode.
            if (mode == ProductionQuickEntryModes.PostOnly)
            {
                foreach (var row in targetRows.Where(x => !x.HasSavedMachineDetails))
                {
                    var loaded = await Outputs.GetAsync(row.SavedDocumentId!.Value);
                    if (!loaded.Succeeded || loaded.Data is not { } document
                        || document.DocumentRevision != row.DocumentRevision || row.RowVersion is null
                        || !document.RowVersion.SequenceEqual(row.RowVersion))
                    {
                        ErrorMessage = $"Daily Production draft {row.SavedDocumentNo ?? row.WorkOrderNo} changed. Reload it before confirming.";
                        return;
                    }

                    row.PlannedMachineCode = document.PlannedMachineCode;
                    row.SavedActualMachineCode = document.ActualMachineCode;
                    row.HasSavedMachineDetails = true;
                }
            }

            _confirmedDailyRequest = BuildDailyBatchRequest(mode, targetRows);
            DailyConfirmMachines = targetRows.Zip(_confirmedDailyRequest.Rows, (row, command) => new DailyMachineConfirmation(
                row.WorkOrderNo, row.OperationCode, row.PlannedMachineCode, command.ActualMachineCode)).ToList();
            DailyConfirmPopupVisible = true;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected void CloseDailyConfirmPopup()
    {
        DailyConfirmPopupVisible = false;
        _confirmedDailyRequest = null;
        DailyConfirmMachines = [];
    }

    private QuickEntryDailyBatchRequest BuildDailyBatchRequest(string mode, IReadOnlyList<QuickDailyRowVm> rows) => new()
    {
        RequestedMode = mode,
        SessionEffectiveDate = DailyEffectiveDate,
        ShiftCode = DailyDefaultShift,
        WorkCentreCode = DailyFilterWorkCentre,
        DefaultOperatorCode = DailyDefaultOperator,
        Rows = rows.Select(r => new QuickEntryDailyRowCommand
        {
            ClientRowKey = r.ClientRowKey,
            CreateRequestId = r.CreateRequestId,
            WorkOrderId = r.WorkOrderId,
            WorkOrderNo = r.WorkOrderNo,
            WorkOrderOperationId = r.WorkOrderOperationId,
            OperationCode = r.OperationCode,
            WorkCentreCode = r.WorkCentreCode,
            StageSequence = r.StageSequence,
            ProcessSequence = r.ProcessSequence,
            ProductionDate = r.ProductionDate,
            ShiftCode = r.ShiftCode,
            ActualMachineCode = mode == ProductionQuickEntryModes.PostOnly ? r.SavedActualMachineCode : r.ActualMachineCode,
            OperatorCode = r.OperatorCode,
            GoodQty = r.GoodQty ?? 0m,
            ScrapQty = r.ScrapQty ?? 0m,
            RejectQty = r.RejectQty ?? 0m,
            HoldQty = r.HoldQty ?? 0m,
            OutputLotNo = r.OutputLotNo,
            UseStandardMaterials = r.UseStandardMaterials,
            Materials = r.UseStandardMaterials
                ? []
                : r.MaterialEdits.Where(m => !m.IsHandoff).Select(m => new ProductionOutputMaterialInput
                {
                    WorkOrderMaterialId = m.WorkOrderMaterialId,
                    ConsumeQty = m.ConsumeQty,
                    VarianceReasonCode = m.VarianceReasonCode,
                    VarianceReasonText = m.VarianceReasonText,
                }).ToList(),
            ExistingOutputId = r.SavedDocumentId,
            ExpectedRowVersion = r.RowVersion?.ToArray(),
            ExpectedDocumentRevision = r.DocumentRevision,
            EditedAfterSave = r.EditedAfterSave,
        }).ToList(),
    };

    protected async Task ExecuteConfirmedDailyBatchAsync()
    {
        if (IsSubmitting || _confirmedDailyRequest is not { } request) return;

        CloseDailyConfirmPopup();
        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        using var _ = BeginBlockingWork("Running Daily Output Quick Entry batch...");
        try
        {
            var res = await QuickEntry.ExecuteDailyOutputBatchAsync(request);
            if (!res.Succeeded || res.Data is null)
            {
                ErrorMessage = res.Message ?? "Daily Output Quick Entry batch failed.";
                return;
            }

            ApplyDailyBatchResult(res.Data);
            SetBatchSummaryFeedback("Batch", res.Data);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private void ApplyDailyBatchResult(QuickEntryBatchResult batch)
    {
        var byKey = DailyRows.ToDictionary(x => x.ClientRowKey.ToString("N"), StringComparer.OrdinalIgnoreCase);
        foreach (var action in batch.Actions)
        {
            if (!byKey.TryGetValue(action.ClientRowKey, out var row)) continue;
            row.ActionStatus = action.Status;
            row.SavedDocumentId = action.AuthoritativeDocumentId;
            row.SavedDocumentNo = action.AuthoritativeDocumentNo;
            row.DocumentRevision = action.CurrentDocumentRevision ?? action.OriginalDocumentRevision;
            row.RowVersion = action.CurrentRowVersion;
            row.OpenDocumentUrl = action.OpenDocumentUrl;
            row.LastError = action.LastError;
            row.HasSavedMachineDetails = action.HasSavedMachineDetails;
            row.SavedActualMachineCode = action.SavedActualMachineCode;
            if (action.Status is ProductionQuickEntryActionStatuses.DraftSaved or ProductionQuickEntryActionStatuses.Posted)
            {
                row.EditedAfterSave = false;
                if (action.HasSavedMachineDetails)
                {
                    row.PlannedMachineCode = action.PlannedMachineCode;
                    row.ActualMachineCode = action.SavedActualMachineCode;
                }
            }
        }

        SelectedBatch = batch;
        LastPostedFinalFgWorkOrderIds = batch.PostedFinalFgWorkOrderIds.ToList();
    }

    private async Task RefreshDailyDuplicateWarningsAsync()
    {
        var check = await QuickEntry.CheckDailyDuplicateWarningsAsync(
            DailyRows.Select(x => new QuickEntryDailyDuplicateCheckRow(x.ClientRowKey, x.WorkOrderOperationId, x.ProductionDate)).ToList());
        DailyDuplicateWarnings = check.Succeeded && check.Data is not null ? check.Data.ToList() : [];
    }

    protected async Task PrepareFgFromLastPostedAsync()
    {
        if (LastPostedFinalFgWorkOrderIds.Count == 0) return;
        IsSubmitting = true;
        ErrorMessage = null;
        try
        {
            var prep = await QuickEntry.PrepareFgSourcesForWorkOrdersAsync(LastPostedFinalFgWorkOrderIds);
            if (!prep.Succeeded || prep.Data is null)
            {
                ErrorMessage = prep.Message ?? "Unable to prepare eligible FG sources.";
                return;
            }

            FgPreparedHeading = prep.Data.HeadingLabel;
            FgRows = prep.Data.Sources.Select(s => new QuickFgRowVm
            {
                ClientRowKey = Guid.NewGuid(),
                ProductionBalLotId = s.ProductionBalLotId,
                WorkOrderId = s.WorkOrderId,
                WorkOrderNo = s.WorkOrderNo,
                ItemCode = s.ItemCode,
                SourceLot = s.SourceLot,
                SourceUom = s.SourceUom,
                AvailableQty = s.AvailableQty,
                LotControl = s.LotControl,
                IsSourceReady = s.IsSourceCostReady,
                ReadinessStatusLabel = s.ReadinessStatusLabel,
                ReadinessDetail = s.ReadinessDetail,
                Warehouse = FgDefaultWarehouse ?? string.Empty,
                Location = FgDefaultLocation ?? string.Empty,
                Locations = FgDefaultLocations.ToList(),
                DestinationLotNo = s.LotControl ? s.SourceLot : string.Empty,
            }).ToList();
            ActiveTabIndex = 1;
            StatusMessage = $"Prepared {FgRows.Count} available final production lot(s) for verification.";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    // ── FG Receipt workflow ───────────────────────────────────────────────────

    private async Task LoadWarehousesAsync()
    {
        var res = await InventoryLookups.ListActiveWarehousesAsync();
        if (res.Succeeded)
        {
            Warehouses = res.Rows.Select(x => new ProductionOutputChoice(
                x.Code, string.IsNullOrWhiteSpace(x.Desc) ? x.Code : $"{x.Code} — {x.Desc}")).ToList();
        }
    }

    private async Task LoadFgFilterOptionsAsync()
    {
        var opts = await FgReceipts.GetSourceFilterOptionsAsync();
        if (opts.Succeeded && opts.Data is not null)
            FgFilterOptions = opts.Data;
    }

    protected async Task OnFgDefaultWarehouseChangedAsync(string? warehouse)
    {
        FgDefaultWarehouse = warehouse;
        FgDefaultLocation = null;
        FgDefaultLocations = [];
        if (!string.IsNullOrWhiteSpace(warehouse))
        {
            var locs = await InventoryLookups.ListActiveLocationsAsync(warehouse);
            if (locs.Succeeded)
            {
                FgDefaultLocations = locs.Rows.Select(x => new ProductionOutputChoice(
                    x.Code, string.IsNullOrWhiteSpace(x.Desc) ? x.Code : $"{x.Code} — {x.Desc}")).ToList();
            }
        }

        foreach (var row in FgRows.Where(x => string.IsNullOrWhiteSpace(x.Warehouse)))
        {
            row.Warehouse = warehouse ?? string.Empty;
            row.Location = string.Empty;
            row.Locations = FgDefaultLocations.ToList();
        }
    }

    protected void OnFgDefaultLocationChanged(string? location)
    {
        FgDefaultLocation = location;
        foreach (var row in FgRows.Where(x => string.Equals(x.Warehouse, FgDefaultWarehouse, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(x.Location)))
            row.Location = location ?? string.Empty;
    }

    protected async Task OnFgRowWarehouseChangedAsync(QuickFgRowVm row, string? warehouse)
    {
        row.Warehouse = warehouse ?? string.Empty;
        row.Location = string.Empty;
        row.Locations = [];
        if (!string.IsNullOrWhiteSpace(warehouse))
        {
            var locs = await InventoryLookups.ListActiveLocationsAsync(warehouse);
            if (locs.Succeeded)
            {
                row.Locations = locs.Rows.Select(x => new ProductionOutputChoice(
                    x.Code, string.IsNullOrWhiteSpace(x.Desc) ? x.Code : $"{x.Code} — {x.Desc}")).ToList();
            }
        }
    }

    protected async Task LoadFgSourcesAsync()
    {
        IsSubmitting = true;
        ErrorMessage = null;
        FgPreparedHeading = null;
        try
        {
            var loaded = await RefreshFgSourcesCoreAsync();
            if (loaded)
                StatusMessage = $"Loaded {FgRows.Count} available FG source lot(s).";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private async Task<bool> RefreshFgSourcesCoreAsync()
    {
        var res = await FgReceipts.SearchSourcesAsync(new FinishedGoodSourceQuery
        {
            WorkOrderNo = NullIfEmpty(FgFilterWorkOrder),
            WorkCentreCode = NullIfEmpty(FgFilterWorkCentre),
            Skip = 0,
            Take = 100,
        });
        if (!res.Succeeded || res.Data is null)
        {
            ErrorMessage = res.Message ?? "Unable to load eligible FG sources.";
            return false;
        }

        FgRows = res.Data.Rows.Select(s =>
        {
            var costReady = string.Equals(s.Readiness, "Ready", StringComparison.OrdinalIgnoreCase);
            var label = Capabilities.FgQaGateBlocked
                ? "Posting blocked — contact administrator"
                : costReady ? "Source ready — verify receipt" : "Posting checks pending";
            var detail = Capabilities.FgQaGateBlocked ? Capabilities.FgQaGateMessage : (costReady ? null : s.Readiness);
            return new QuickFgRowVm
            {
                ClientRowKey = Guid.NewGuid(),
                ProductionBalLotId = s.Id,
                WorkOrderId = s.WorkOrderId,
                WorkOrderNo = s.WorkOrderNo,
                ItemCode = s.ItemCode,
                SourceLot = s.LotNo,
                SourceUom = s.Uom,
                AvailableQty = s.AvailableQty,
                LotControl = s.LotControl,
                IsSourceReady = costReady && !Capabilities.FgQaGateBlocked,
                ReadinessStatusLabel = label,
                ReadinessDetail = detail,
                Warehouse = FgDefaultWarehouse ?? string.Empty,
                Location = FgDefaultLocation ?? string.Empty,
                Locations = FgDefaultLocations.ToList(),
                DestinationLotNo = s.LotControl ? s.LotNo : string.Empty,
            };
        }).ToList();
        return true;
    }

    protected void SelectSourceReadyFgRows()
    {
        foreach (var row in FgRows)
            row.Selected = row.IsSourceReady;
    }

    protected void FillSelectedFgAvailableQty()
    {
        foreach (var row in FgRows.Where(x => x.Selected && !x.ReceiveQty.HasValue))
            row.ReceiveQty = row.AvailableQty;
    }

    protected void OnFgReceiveQtyChanged(QuickFgRowVm row, decimal? qty)
    {
        row.ReceiveQty = qty;
        if (qty is > 0m) row.Selected = true;
    }

    protected void OpenFgConfirmPopup(string mode)
    {
        PendingFgMode = mode;
        FgPhysicalHandoverConfirmed = false;
        FgConfirmTitle = mode == ProductionQuickEntryModes.SaveOnly
            ? "Confirm Save All FG Receipt Drafts"
            : "Confirm Save & Post All FG Receipts";
        FgConfirmBody = mode == ProductionQuickEntryModes.SaveOnly
            ? $"Create NEW Finished Good Receipt draft(s) for {FgEnteredCount} entered source lot(s)?"
            : $"Create and POST Finished Good Receipt(s) for {FgEnteredCount} entered source lot(s)?";
        FgConfirmPopupVisible = true;
    }

    protected async Task ExecuteConfirmedFgBatchAsync()
    {
        FgConfirmPopupVisible = false;
        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        using var _ = BeginBlockingWork("Running Finished Goods Quick Receipt batch...");
        try
        {
            var entered = FgRows.Where(x => x.ReceiveQty is > 0m).ToList();
            var res = await QuickEntry.ExecuteFgReceiptBatchAsync(new QuickEntryFgBatchRequest
            {
                RequestedMode = PendingFgMode,
                EffectiveDate = FgEffectiveDate,
                DefaultWarehouseCode = FgDefaultWarehouse,
                DefaultLocationCode = FgDefaultLocation,
                Remarks = FgDefaultRemarks,
                OperatorConfirmedPhysicalHandover = FgPhysicalHandoverConfirmed,
                Lines = entered.Select(r => new QuickEntryFgLineCommand
                {
                    ClientRowKey = r.ClientRowKey,
                    WorkOrderId = r.WorkOrderId,
                    WorkOrderNo = r.WorkOrderNo,
                    ProductionBalLotId = r.ProductionBalLotId,
                    Quantity = r.ReceiveQty!.Value,
                    Warehouse = r.Warehouse,
                    Location = r.Location,
                    LotNo = r.LotControl ? r.DestinationLotNo : null,
                }).ToList(),
            });
            if (!res.Succeeded || res.Data is null)
            {
                ErrorMessage = res.Message ?? "FG Quick Receipt batch failed.";
                return;
            }

            SelectedBatch = res.Data;
            if (res.Data.PostedCount > 0 || res.Data.SavedCount > 0)
            {
                FgPreparedHeading = null;
                await RefreshFgSourcesCoreAsync();
            }
            SetBatchSummaryFeedback("FG Batch", res.Data);
            await OpenResultsTabAsync(res.Data.BatchId);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    // ── Pending / Results workflow ────────────────────────────────────────────

    protected async Task OnIncludeBranchBatchesChangedAsync(bool value)
    {
        IncludeBranchBatches = value;
        await LoadBatchesAsync();
    }

    protected async Task LoadBatchesAsync()
    {
        var res = await QuickEntry.SearchBatchesAsync(new QuickEntryBatchQuery
        {
            IncludeBranchBatches = IncludeBranchBatches,
            Skip = 0,
            Take = 25,
        });
        if (res.Succeeded && res.Data is not null)
        {
            Batches = res.Data.Rows.ToList();
            BatchTotalCount = res.Data.TotalCount;
        }
        else
        {
            ErrorMessage = res.Message ?? "Unable to load Quick Entry batches.";
        }
    }

    protected async Task SelectBatchAsync(long batchId)
    {
        IsSubmitting = true;
        ErrorMessage = null;
        try
        {
            var res = await QuickEntry.GetBatchAsync(batchId, refreshAuthoritativeState: true);
            if (!res.Succeeded || res.Data is null)
            {
                ErrorMessage = res.Message ?? "Unable to load batch details.";
                return;
            }
            SelectedBatch = res.Data;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task ReconcileSingleActionAsync(long actionId)
    {
        IsSubmitting = true;
        ErrorMessage = null;
        try
        {
            var res = await QuickEntry.ReconcileActionAsync(actionId);
            if (!res.Succeeded)
            {
                ErrorMessage = res.Message ?? "Reconciliation failed.";
                return;
            }
            if (SelectedBatch is not null)
                await SelectBatchAsync(SelectedBatch.BatchId);
            StatusMessage = $"Action #{actionId} reconciled ({res.Data?.Status}).";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected void OpenRetryPostConfirmPopup()
    {
        RetryFgHandoverConfirmed = false;
        RetryPostConfirmVisible = true;
    }

    protected async Task ConfirmRetryPostBatchAsync()
    {
        RetryPostConfirmVisible = false;
        await RetrySelectedBatchAsync(postAfterSave: true);
    }

    protected async Task RetrySelectedBatchAsync(bool postAfterSave)
    {
        if (SelectedBatch is null) return;
        IsSubmitting = true;
        ErrorMessage = null;
        using var _ = BeginBlockingWork("Retrying eligible Quick Entry actions...");
        try
        {
            var res = await QuickEntry.RetryBatchActionsAsync(new QuickEntryRetryRequest
            {
                BatchId = SelectedBatch.BatchId,
                PostAfterSave = postAfterSave,
                OperatorConfirmedPhysicalHandover = RetryFgHandoverConfirmed,
            });
            if (!res.Succeeded || res.Data is null)
            {
                ErrorMessage = res.Message ?? "Retry failed.";
                return;
            }
            SelectedBatch = res.Data;
            await LoadBatchesAsync();
            SetBatchSummaryFeedback("Batch retry", res.Data);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private void SetBatchSummaryFeedback(string prefix, QuickEntryBatchResult data)
    {
        var summary = $"{prefix} #{data.BatchId} ({data.Status}): {data.PostedCount} posted, {data.SavedCount} saved, {data.BlockedCount} blocked, {data.UnknownCount} unknown.";
        if (data.UnknownCount > 0 || data.BlockedCount > 0)
        {
            StatusMessage = null;
            ErrorMessage = summary;
        }
        else
        {
            ErrorMessage = null;
            StatusMessage = summary;
        }
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public sealed class QuickDailyRowVm
    {
        public Guid ClientRowKey { get; set; }
        public Guid CreateRequestId { get; set; }
        public bool Selected { get; set; }
        public long WorkOrderId { get; set; }
        public string WorkOrderNo { get; set; } = string.Empty;
        public string ProductCode { get; set; } = string.Empty;
        public string OutputItemCode { get; set; } = string.Empty;
        public long WorkOrderOperationId { get; set; }
        public string OperationCode { get; set; } = string.Empty;
        public string WorkCentreCode { get; set; } = string.Empty;
        public int StageSequence { get; set; }
        public int ProcessSequence { get; set; }
        public string? PlannedMachineCode { get; set; }
        public decimal PlannedOutputQty { get; set; }
        public decimal PostedRemainingQty { get; set; }
        public string OutputUom { get; set; } = string.Empty;
        public DateTime ProductionDate { get; set; }
        public string? ShiftCode { get; set; }
        public string? ActualMachineCode { get; set; }
        public string? SavedActualMachineCode { get; set; }
        public bool HasSavedMachineDetails { get; set; }
        public string? OperatorCode { get; set; }
        public string OutputLotNo { get; set; } = string.Empty;
        public decimal? GoodQty { get; set; }
        public decimal? ScrapQty { get; set; }
        public decimal? RejectQty { get; set; }
        public decimal? HoldQty { get; set; }
        public bool UseStandardMaterials { get; set; } = true;
        public List<QuickDailyMaterialEditVm> MaterialEdits { get; set; } = [];
        public bool HasRowOverride { get; set; }
        public bool EditedAfterSave { get; set; }
        public long? SavedDocumentId { get; set; }
        public string? SavedDocumentNo { get; set; }
        public int? DocumentRevision { get; set; }
        public byte[]? RowVersion { get; set; }
        public string? OpenDocumentUrl { get; set; }
        public string ActionStatus { get; set; } = string.Empty;
        public string? LastError { get; set; }

        public bool IsEntered => (GoodQty ?? 0m) > 0m || (ScrapQty ?? 0m) > 0m || (RejectQty ?? 0m) > 0m || (HoldQty ?? 0m) > 0m;
        public bool IsEditable => ActionStatus != ProductionQuickEntryActionStatuses.Posted
            && ActionStatus != ProductionQuickEntryActionStatuses.Archived;
        public string DisplayStatus => !string.IsNullOrWhiteSpace(ActionStatus)
            ? ActionStatus
            : (IsEntered ? "Entered" : "Not entered");
    }

    public sealed class QuickDailyMaterialEditVm
    {
        public long WorkOrderMaterialId { get; set; }
        public string ComponentCode { get; set; } = string.Empty;
        public string RequiredUom { get; set; } = string.Empty;
        public decimal RequiredQty { get; set; }
        public decimal TolerancePercent { get; set; }
        public bool IsHandoff { get; set; }
        public decimal StandardQty { get; set; }
        public decimal MaxConsumeQty { get; set; }
        public decimal ConsumeQty { get; set; }
        public string? VarianceReasonCode { get; set; }
        public string? VarianceReasonText { get; set; }
    }

    public sealed class QuickFgRowVm
    {
        public Guid ClientRowKey { get; set; }
        public bool Selected { get; set; }
        public long ProductionBalLotId { get; set; }
        public long WorkOrderId { get; set; }
        public string WorkOrderNo { get; set; } = string.Empty;
        public string ItemCode { get; set; } = string.Empty;
        public string SourceLot { get; set; } = string.Empty;
        public string SourceUom { get; set; } = string.Empty;
        public decimal AvailableQty { get; set; }
        public decimal? ReceiveQty { get; set; }
        public bool LotControl { get; set; }
        public bool IsSourceReady { get; set; }
        public string ReadinessStatusLabel { get; set; } = string.Empty;
        public string? ReadinessDetail { get; set; }
        public string Warehouse { get; set; } = string.Empty;
        public string Location { get; set; } = string.Empty;
        public List<ProductionOutputChoice> Locations { get; set; } = [];
        public string DestinationLotNo { get; set; } = string.Empty;
    }
}
