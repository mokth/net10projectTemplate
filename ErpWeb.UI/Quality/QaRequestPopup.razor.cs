using ErpWeb.Core.Menus;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Security;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Quality;

public partial class QaRequestPopup : ComponentBase
{
    [Inject] private IQaCaseService Cases { get; set; } = default!;
    [Inject] private IQaPolicyService Policies { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private AppNavigation Navigation { get; set; } = default!;

    [Parameter] public bool Visible { get; set; }
    [Parameter] public EventCallback<bool> VisibleChanged { get; set; }
    [Parameter] public string PrimarySourceType { get; set; } = string.Empty;
    [Parameter] public string? SecondarySourceType { get; set; }
    [Parameter] public string PrimarySourceLabel { get; set; } = "Good output";
    [Parameter] public string SecondarySourceLabel { get; set; } = "Non-good output";
    [Parameter] public long? SourceHeaderId { get; set; }
    [Parameter] public IReadOnlyList<long>? LotIds { get; set; }
    [Parameter] public string? SourceDocNo { get; set; }
    [Parameter] public string ReturnUrl { get; set; } = "/quality/cases";
    [Parameter] public IReadOnlyList<QaCaseListRow> ExistingCases { get; set; } = [];
    [Parameter] public EventCallback<QaCaseDto> OnCreated { get; set; }

    private bool _wasVisible;
    private bool _canAddAndSubmit;
    private bool _canEdit;

    protected bool IsLoading;
    protected bool IsSubmitting;
    protected bool OpenInspectionAfterCreate;
    protected QaPolicyDto Policy = QaPolicyService.DefaultPolicy();
    protected bool QaControlActive => Policy.IsControlActiveForSource(ActiveSourceType);
    protected string? ErrorText;
    protected string ActiveSourceType = string.Empty;
    protected string NoteForQc = string.Empty;
    protected long? SelectedLotId;
    protected List<RequestLineItem> Items { get; set; } = [];

    protected bool HasDualSource =>
        !string.IsNullOrWhiteSpace(PrimarySourceType)
        && !string.IsNullOrWhiteSpace(SecondarySourceType);

    protected bool IsPrimaryActive =>
        string.Equals(ActiveSourceType, PrimarySourceType, StringComparison.OrdinalIgnoreCase);

    protected bool IsLotSelectionMode =>
        string.Equals(ActiveSourceType, QaSourceTypes.FgStagingLot, StringComparison.OrdinalIgnoreCase)
        || string.Equals(ActiveSourceType, QaSourceTypes.ProductionWipLot, StringComparison.OrdinalIgnoreCase);

    protected string PopupTitle => string.IsNullOrWhiteSpace(SourceDocNo)
        ? "Request QA"
        : $"Request QA · {SourceDocNo}";

    protected int SelectedCount => IsLotSelectionMode
        ? (SelectedLotId is > 0 && Items.Any(x => x.Row.ProductionBalLotId == SelectedLotId) ? 1 : 0)
        : Items.Count(x => x.Selected);

    protected bool CanInspectNow => _canAddAndSubmit && _canEdit;

    protected bool CanSubmitRequest =>
        !IsLoading
        && !IsSubmitting
        && _canAddAndSubmit
        && SelectedCount > 0;

    protected string? ActiveDuplicateWarning
    {
        get
        {
            if (ExistingCases.Count == 0)
            {
                return null;
            }

            var activeCase = ExistingCases.FirstOrDefault(c =>
                IsActiveStatus(c.Status)
                && string.Equals(c.SourceType, ActiveSourceType, StringComparison.OrdinalIgnoreCase)
                && (!IsLotSelectionMode || SelectedLotId is null || c.ProductionBalLotId == SelectedLotId));

            return activeCase is null
                ? null
                : $"An active QA case ({activeCase.CaseNo}) already exists for this {(IsLotSelectionMode ? "lot" : "document")}.";
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        if (Visible && !_wasVisible)
        {
            _wasVisible = true;
            await InitializeModalAsync();
        }
        else if (!Visible && _wasVisible)
        {
            _wasVisible = false;
        }
    }

    private async Task InitializeModalAsync()
    {
        ErrorText = null;
        NoteForQc = string.Empty;
        OpenInspectionAfterCreate = false;
        ActiveSourceType = PrimarySourceType;
        SelectedLotId = null;

        var policyResult = await Policies.GetEffectivePolicyAsync();
        Policy = policyResult.Succeeded && policyResult.Policy is not null
            ? policyResult.Policy
            : QaPolicyService.DefaultPolicy();

        var canAdd = await AccessRights.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Add);
        var canSubmit = await AccessRights.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Submit);
        _canEdit = await AccessRights.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Edit);
        _canAddAndSubmit = canAdd && canSubmit;

        if (!_canAddAndSubmit)
        {
            ErrorText = "You do not have permission to submit QA requests.";
            Items = [];
            return;
        }

        await LoadSourceLinesAsync();
    }

    protected async Task SwitchSourceAsync(string sourceType)
    {
        if (IsLoading || IsSubmitting || string.Equals(ActiveSourceType, sourceType, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ActiveSourceType = sourceType;
        ErrorText = null;
        await LoadSourceLinesAsync();
    }

    private async Task LoadSourceLinesAsync()
    {
        IsLoading = true;
        ErrorText = null;
        Items = [];
        SelectedLotId = null;

        try
        {
            var rows = new List<QaSourceRow>();
            if (IsLotSelectionMode && LotIds is { Count: > 0 })
            {
                foreach (var lotId in LotIds.Where(x => x > 0).Distinct())
                {
                    var result = await Cases.SearchSourcesAsync(new QaSourceQuery
                    {
                        SourceType = ActiveSourceType,
                        ExactLotId = lotId,
                        Take = 20
                    });
                    if (!result.Succeeded)
                    {
                        ErrorText = result.ErrorMessage ?? "Unable to load staging lots.";
                        return;
                    }

                    if (result.SourcePage is not null)
                    {
                        rows.AddRange(result.SourcePage.Rows);
                    }
                }
            }
            else if (SourceHeaderId is > 0)
            {
                var isOutput = string.Equals(ActiveSourceType, QaSourceTypes.ProductionOutputGood, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ActiveSourceType, QaSourceTypes.ProductionOutputNonGood, StringComparison.OrdinalIgnoreCase);

                var result = await Cases.SearchSourcesAsync(new QaSourceQuery
                {
                    SourceType = ActiveSourceType,
                    ExactSourceHeaderId = isOutput ? null : SourceHeaderId,
                    ExactOutputId = isOutput ? SourceHeaderId : null,
                    Take = 500
                });
                if (!result.Succeeded)
                {
                    ErrorText = result.ErrorMessage ?? "Unable to load source lines.";
                    return;
                }

                if (result.SourcePage is not null)
                {
                    rows.AddRange(result.SourcePage.Rows);
                }
            }

            var coveredLineMap = BuildCoveredLineMap();
            var coveredLotMap = BuildCoveredLotMap();
            var coveredDocCase = FindCoveringDocumentCase();

            Items = rows.Select((row, index) =>
            {
                string? coveredBy = null;
                if (IsLotSelectionMode && row.ProductionBalLotId is > 0)
                {
                    coveredLotMap.TryGetValue(row.ProductionBalLotId.Value, out coveredBy);
                }
                else if (row.SourceLineId is > 0)
                {
                    coveredLineMap.TryGetValue(row.SourceLineId.Value, out coveredBy);
                }
                else if (coveredDocCase is not null)
                {
                    coveredBy = coveredDocCase;
                }

                var autoSelect = rows.Count == 1 || string.IsNullOrWhiteSpace(coveredBy);
                return new RequestLineItem
                {
                    Key = $"{ActiveSourceType}:{row.SourceLineId ?? row.ProductionBalLotId ?? index}:{index}",
                    Row = row,
                    CoveredByCaseNo = coveredBy,
                    Selected = autoSelect
                };
            }).ToList();

            if (IsLotSelectionMode && Items.Count > 0)
            {
                var preferred = Items.FirstOrDefault(x => string.IsNullOrWhiteSpace(x.CoveredByCaseNo)) ?? Items[0];
                SelectedLotId = preferred.Row.ProductionBalLotId;
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    private Dictionary<long, string> BuildCoveredLineMap()
    {
        var map = new Dictionary<long, string>();
        foreach (var existing in ExistingCases)
        {
            if (!IsCoveringStatus(existing.Status)
                || !string.Equals(existing.SourceType, ActiveSourceType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var lineId in existing.SourceLineIds)
            {
                map.TryAdd(lineId, existing.CaseNo);
            }
        }

        return map;
    }

    private Dictionary<long, string> BuildCoveredLotMap()
    {
        var map = new Dictionary<long, string>();
        foreach (var existing in ExistingCases)
        {
            if (!IsCoveringStatus(existing.Status)
                || !string.Equals(existing.SourceType, ActiveSourceType, StringComparison.OrdinalIgnoreCase)
                || existing.ProductionBalLotId is not > 0)
            {
                continue;
            }

            map.TryAdd(existing.ProductionBalLotId.Value, existing.CaseNo);
        }

        return map;
    }

    private string? FindCoveringDocumentCase() =>
        ExistingCases.FirstOrDefault(x =>
            IsCoveringStatus(x.Status)
            && string.Equals(x.SourceType, ActiveSourceType, StringComparison.OrdinalIgnoreCase))?.CaseNo;

    private static bool IsActiveStatus(string? status) =>
        string.Equals(status, QaCaseStatuses.Draft, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, QaCaseStatuses.Submitted, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, QaCaseStatuses.InInspection, StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, QaCaseStatuses.PendingReview, StringComparison.OrdinalIgnoreCase);

    private static bool IsCoveringStatus(string? status) =>
        !string.Equals(status, QaCaseStatuses.Cancelled, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(status, QaCaseStatuses.Rejected, StringComparison.OrdinalIgnoreCase);

    protected void SelectLot(long lotId) => SelectedLotId = lotId;

    protected void SelectAllItems()
    {
        foreach (var item in Items)
        {
            item.Selected = true;
        }
    }

    protected void ClearAllItems()
    {
        foreach (var item in Items)
        {
            item.Selected = false;
        }
    }

    protected async Task SubmitAsync()
    {
        if (IsSubmitting || !CanSubmitRequest)
        {
            return;
        }

        var selectedRows = IsLotSelectionMode
            ? Items.Where(x => x.Row.ProductionBalLotId == SelectedLotId).Select(x => x.Row).ToList()
            : Items.Where(x => x.Selected).Select(x => x.Row).ToList();

        if (selectedRows.Count == 0)
        {
            ErrorText = "Select at least one item to request QA.";
            return;
        }

        var openInspectionNow = CanInspectNow && OpenInspectionAfterCreate;
        IsSubmitting = true;
        ErrorText = null;

        try
        {
            var first = selectedRows[0];
            var command = new QaCaseSaveCommand
            {
                CaseDate = DateTime.Today,
                SourceType = ActiveSourceType,
                SourceDocType = first.SourceDocType,
                SourceDocNo = first.SourceDocNo ?? SourceDocNo,
                SourceHeaderId = first.SourceHeaderId,
                SourceDocumentRevision = first.SourceDocumentRevision,
                SupplierCode = first.SupplierCode,
                SupplierName = first.SupplierName,
                DeliveryNote = first.DeliveryNote,
                PoNo = first.PoNo,
                PoRelNo = first.PoRelNo,
                WorkOrderNo = first.WorkOrderNo,
                ProductionBalLotId = first.ProductionBalLotId,
                SourceHref = string.IsNullOrWhiteSpace(ReturnUrl) ? first.SourceHref : ReturnUrl,
                Remarks = string.IsNullOrWhiteSpace(NoteForQc) ? null : NoteForQc.Trim(),
                Lines = selectedRows.Select((row, i) => new QaCaseLineSaveCommand
                {
                    LineNo = i + 1,
                    ItemCode = row.ItemCode ?? string.Empty,
                    ItemName = row.ItemName,
                    Uom = row.Uom ?? string.Empty,
                    Qty = row.Qty,
                    LotNo = row.LotNo,
                    WarehouseCode = row.WarehouseCode,
                    LocationCode = row.LocationCode,
                    ItemStatus = row.ItemStatus,
                    SourceLineId = row.SourceLineId,
                    PoNo = row.PoNo,
                    PoRelNo = row.PoRelNo,
                    PoLineNo = row.PoLineNo,
                    SourceIdentity = row.DisplayText
                }).ToList()
            };

            var result = await Cases.CreateAndSubmitAsync(command);
            if (!result.Succeeded || result.Case is null)
            {
                ErrorText = result.ErrorMessage ?? "Unable to create QA request.";
                return;
            }

            Visible = false;
            _wasVisible = false;
            await VisibleChanged.InvokeAsync(false);
            if (openInspectionNow)
            {
                var target = $"/quality/cases/view/{result.Case.CaseNo}";
                if (!string.IsNullOrWhiteSpace(ReturnUrl))
                {
                    target += $"?returnUrl={Uri.EscapeDataString(ReturnUrl)}";
                }

                Navigation.NavigateTo(target);
                return;
            }

            if (OnCreated.HasDelegate)
            {
                await OnCreated.InvokeAsync(result.Case);
            }
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task CloseAsync()
    {
        if (IsSubmitting)
        {
            return;
        }

        Visible = false;
        _wasVisible = false;
        await VisibleChanged.InvokeAsync(false);
    }

    protected async Task OnVisibleChangedAsync(bool value)
    {
        if (!value && IsSubmitting)
        {
            return;
        }

        Visible = value;
        if (!value)
        {
            _wasVisible = false;
        }

        await VisibleChanged.InvokeAsync(value);
    }

    protected sealed class RequestLineItem
    {
        public string Key { get; init; } = string.Empty;
        public QaSourceRow Row { get; init; } = default!;
        public string? CoveredByCaseNo { get; init; }
        public bool Selected { get; set; }
    }
}
