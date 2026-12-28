using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.UI.Components.Pages;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Purchase.Masters;

public partial class PoCjEntry : PageBase
{
    [Parameter] public string Mode { get; set; } = "view";
    [Parameter] public int? RelNo { get; set; }
    [Parameter] public string? CjNo { get; set; }

    [Inject] private IPoCjService CjService { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private ICurrentDateService Dates { get; set; } = default!;
    [Inject] private EntryPostSaveNoticeService PostSaveNotices { get; set; } = default!;

    private PoCjLineVm? _editingLine;
    private bool _isDirty;
    private bool _openedFromPostSave;

    protected bool IsLoading = true;
    protected bool IsSubmitting;
    protected bool CanAddPermission;
    protected bool CanEditPermission;
    protected string? StatusMessage;
    protected Dictionary<string, string> ValidationErrors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    protected PoCjDocument Model { get; set; } = new();
    protected List<PoCjLineVm> Lines { get; set; } = [];

    protected bool LinePopupVisible;
    protected string? LinePopupError;
    protected PoCjLineVm LinePopup { get; set; } = new();

    protected bool LinkedPosPopupVisible;
    protected string? LinkedPosItemFilter;
    protected IReadOnlyList<PoCjLinkedPoRow> LinkedPos { get; set; } = [];

    protected bool ConfirmDiscardVisible;

    protected bool IsNewMode => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsEditMode => string.Equals(Mode, "edit", StringComparison.OrdinalIgnoreCase);
    protected bool IsViewMode => !IsNewMode && !IsEditMode;

    protected bool CanEditDocument =>
        (IsNewMode && CanAddPermission) || (IsEditMode && CanEditPermission);

    protected bool IsCleanEditMode => IsEditMode && CanEditDocument && !_isDirty && !IsSubmitting;
    protected bool CanSave => CanEditDocument && !IsSubmitting && (IsNewMode || _isDirty);
    protected bool ShowNewInReadOnly => IsViewMode && _openedFromPostSave && CanAddPermission && !CanEditPermission;

    protected string PageHeading => IsNewMode
        ? "New CJ5 / SST Exemption Certificate"
        : IsEditMode
            ? "Edit CJ5 / SST Exemption Certificate"
            : "View CJ5 / SST Exemption Certificate";

    protected string ModeChip => IsNewMode ? "NEW" : IsEditMode ? "EDIT" : "VIEW";

    protected string LinePopupTitle => _editingLine is null
        ? "Add Approved Raw Material / Component"
        : "Edit Approved Raw Material / Component";

    protected bool CanEditPopupItem =>
        CanEditDocument && (_editingLine is null || (_editingLine.LinkedPoCount == 0 && _editingLine.ConsumedStdQty <= 0m));

    protected decimal TotalApprovedQty => PoOrderCalc.RoundQty(Lines.Sum(x => x.CjdOrderQty));
    protected decimal TotalConsumedQty => PoOrderCalc.RoundQty(Lines.Sum(x => x.ConsumedStdQty));
    protected decimal TotalRemainingQty => PoOrderCalc.RoundQty(TotalApprovedQty - TotalConsumedQty);

    protected string ExpiryBadgeText =>
        PoCjRules.EvaluateExpiryState(Model.IsActive, Model.CjDtFrom, Model.CjDtTo, TotalApprovedQty, TotalRemainingQty, Dates.Today.Date);

    protected string FooterHint =>
        !CanEditDocument
            ? $"{Lines.Count} approved item(s) · Read-only"
            : IsCleanEditMode
                ? $"No unsaved changes · {Lines.Count} approved item(s)"
                : $"{(_isDirty ? "Unsaved changes" : "Ready")} · {Lines.Count} approved item(s)";

    protected override async Task OnParametersSetAsync()
    {
        await LoadPageAsync();
    }

    private async Task LoadPageAsync()
    {
        IsLoading = true;
        ErrorMessage = null;
        ValidationErrors.Clear();
        _isDirty = false;

        CanAddPermission = await AccessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Add);
        CanEditPermission = await AccessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Edit);

        var currentPath = new Uri(Navigation.Uri).AbsolutePath;
        if (PostSaveNotices.TryConsume(currentPath, out var notice))
        {
            StatusMessage = notice;
            _openedFromPostSave = true;
        }
        else
        {
            _openedFromPostSave = false;
        }

        if (IsNewMode)
        {
            if (!CanAddPermission)
            {
                ErrorMessage = "Not authorized to create CJ5 certificates.";
                IsLoading = false;
                return;
            }

            var today = Dates.Today.Date;
            Model = new PoCjDocument
            {
                RelNo = 1,
                ScheduleCode = PoCjScheduleCodes.C1,
                CjDtFrom = today,
                CjDtTo = today.AddYears(1).AddDays(-1),
                IsActive = true
            };
            Lines = [];
            IsLoading = false;
            return;
        }

        var unescapedCjNo = string.IsNullOrWhiteSpace(CjNo)
            ? string.Empty
            : Uri.UnescapeDataString(CjNo);
        var rel = RelNo is > 0 ? RelNo.Value : 1;

        var result = await CjService.GetAsync(unescapedCjNo, rel);
        if (!result.Succeeded || result.Value is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Certificate was not found.";
            IsLoading = false;
            return;
        }

        ApplyDocument(result.Value);
        if (IsEditMode && !CanEditPermission)
        {
            ErrorMessage = "Opened in read-only mode because you do not have Edit permission.";
        }

        IsLoading = false;
    }

    private void ApplyDocument(PoCjDocument doc)
    {
        Model = doc;
        Lines = doc.Lines.Select(PoCjLineVm.FromDto).ToList();
    }

    protected void OnCjNoChanged(string? value)
    {
        Model.CjNo = (value ?? string.Empty).ToUpperInvariant();
        MarkDirty();
    }

    protected void OpenNewLinePopup()
    {
        if (!CanEditDocument)
        {
            return;
        }

        _editingLine = null;
        LinePopup = new PoCjLineVm
        {
            CjdOrderQty = 0m
        };
        LinePopupError = null;
        LinePopupVisible = true;
    }

    protected void OpenEditLinePopup(PoCjLineVm row)
    {
        if (!CanEditDocument)
        {
            return;
        }

        _editingLine = row;
        LinePopup = row.Clone();
        LinePopupError = null;
        LinePopupVisible = true;
    }

    protected bool CanDeleteLine(PoCjLineVm row) =>
        CanEditDocument && row.LinkedPoCount == 0 && row.ConsumedStdQty <= 0m;

    protected void RemoveLine(PoCjLineVm row)
    {
        if (!CanDeleteLine(row))
        {
            return;
        }

        Lines.Remove(row);
        RenumberLines();
        MarkDirty();
    }

    protected void OnLineItemSelected(IvStockMasterLookupRow item)
    {
        if (!CanEditPopupItem)
        {
            return;
        }

        LinePopup.ICode = item.ICode;
        LinePopup.IDesc = item.IDesc?.ToUpperInvariant();
        LinePopup.ApprovedUom = item.StdUom?.ToUpperInvariant();
        LinePopup.HsCode = item.HsCode?.ToUpperInvariant();
        LinePopupError = null;
    }

    protected void OnLineItemCleared()
    {
        if (!CanEditPopupItem)
        {
            return;
        }

        LinePopup.ICode = string.Empty;
        LinePopup.IDesc = null;
        LinePopup.ApprovedUom = null;
        LinePopup.HsCode = null;
    }

    protected void SaveLinePopup()
    {
        var code = (LinePopup.ICode ?? string.Empty).Trim();
        if (code.Length == 0)
        {
            LinePopupError = "Select a stock item.";
            return;
        }

        if (string.IsNullOrWhiteSpace(LinePopup.ApprovedUom))
        {
            LinePopupError = "Selected item does not have a Standard UOM configured in Item Master.";
            return;
        }

        if (LinePopup.CjdOrderQty <= 0m)
        {
            LinePopupError = "Approved quantity must be greater than zero.";
            return;
        }

        if (LinePopup.CjdOrderQty < LinePopup.ConsumedStdQty)
        {
            LinePopupError =
                $"Approved quantity ({LinePopup.CjdOrderQty:n4} {LinePopup.ApprovedUom}) cannot be less than already committed PO quantity ({LinePopup.ConsumedStdQty:n4} {LinePopup.ApprovedUom}).";
            return;
        }

        var duplicate = Lines.Any(x =>
            !ReferenceEquals(x, _editingLine)
            && string.Equals(x.ICode, code, StringComparison.OrdinalIgnoreCase));
        if (duplicate)
        {
            LinePopupError = $"Item '{code}' is already listed on this certificate.";
            return;
        }

        LinePopup.ICode = code.ToUpperInvariant();
        LinePopup.IDesc = LinePopup.IDesc?.Trim().ToUpperInvariant();
        LinePopup.HsCode = string.IsNullOrWhiteSpace(LinePopup.HsCode) ? null : LinePopup.HsCode.Trim().ToUpperInvariant();

        if (_editingLine is null)
        {
            Lines.Add(LinePopup.Clone());
        }
        else
        {
            var idx = Lines.IndexOf(_editingLine);
            if (idx >= 0)
            {
                var updated = LinePopup.Clone();
                updated.Line = _editingLine.Line;
                Lines[idx] = updated;
            }
        }

        RenumberLines();
        MarkDirty();
        LinePopupVisible = false;
    }

    protected async Task OpenLinkedPosAsync(string iCode)
    {
        if (IsNewMode || string.IsNullOrWhiteSpace(Model.CjNo))
        {
            return;
        }

        LinkedPosItemFilter = iCode;
        var res = await CjService.GetLinkedPosAsync(Model.CjNo, Model.RelNo, iCode);
        if (!res.Succeeded || res.Value is null)
        {
            ErrorMessage = res.ErrorMessage ?? "Unable to load linked Purchase Orders.";
            return;
        }

        LinkedPos = res.Value;
        LinkedPosPopupVisible = true;
    }

    protected async Task OnSaveAsync()
    {
        if (!CanSave)
        {
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        ValidationErrors.Clear();
        try
        {
            var request = new PoCjSaveRequest
            {
                CjNo = Model.CjNo,
                RelNo = Model.RelNo,
                ScheduleCode = Model.ScheduleCode,
                CjDtFrom = Model.CjDtFrom,
                CjDtTo = Model.CjDtTo,
                IsActive = Model.IsActive,
                Remark = Model.Remark,
                RowVersion = IsNewMode ? null : Model.RowVersion,
                Lines = Lines.Select(x => new PoCjLineSaveRequest
                {
                    Line = x.Line,
                    ICode = x.ICode,
                    IDesc = x.IDesc,
                    HsCode = x.HsCode,
                    CjdOrderQty = x.CjdOrderQty
                }).ToList()
            };

            var result = await CjService.SaveAsync(request, isNew: IsNewMode);
            if (!result.Succeeded || result.Value is null)
            {
                if (result.ValidationErrors.Count > 0)
                {
                    ValidationErrors = result.ValidationErrors.ToDictionary(
                        k => k.Key,
                        v => v.Value,
                        StringComparer.OrdinalIgnoreCase);
                }

                ErrorMessage = result.ErrorMessage ?? "Unable to save certificate.";
                return;
            }

            _isDirty = false;
            var saved = result.Value;
            var msg = $"Certificate {saved.CjNo} (R{saved.RelNo}) saved.";

            if (IsNewMode)
            {
                var target = CanEditPermission
                    ? $"/purchase/cj-certificates/edit/{saved.RelNo}/{Uri.EscapeDataString(saved.CjNo)}"
                    : $"/purchase/cj-certificates/view/{saved.RelNo}/{Uri.EscapeDataString(saved.CjNo)}";
                PostSaveNotices.Set(target, msg);
                Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(Navigation.Uri, target));
                return;
            }

            ApplyDocument(saved);
            StatusMessage = msg;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected Task OnCancelAsync()
    {
        if (_isDirty && CanEditDocument)
        {
            ConfirmDiscardVisible = true;
            return Task.CompletedTask;
        }

        OnBack();
        return Task.CompletedTask;
    }

    protected void ConfirmDiscard()
    {
        ConfirmDiscardVisible = false;
        _isDirty = false;
        OnBack();
    }

    protected void OnBack() =>
        DocumentReturnNavigation.NavigateBack(Navigation, "/purchase/cj-certificates");

    protected void OnNewCertificate() =>
        Navigation.NavigateTo("/purchase/cj-certificates/new");

    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;

    private void RenumberLines()
    {
        for (var i = 0; i < Lines.Count; i++)
        {
            Lines[i].Line = i + 1;
        }
    }

    private void MarkDirty()
    {
        if (CanEditDocument)
        {
            _isDirty = true;
            _openedFromPostSave = false;
            StatusMessage = null;
        }
    }

    protected static string FormatUtc(DateTime? value) =>
        value.HasValue ? value.Value.ToLocalTime().ToString("g") : "—";
}

public sealed class PoCjLineVm
{
    public Guid UiKey { get; set; } = Guid.NewGuid();
    public int Line { get; set; }
    public string ICode { get; set; } = string.Empty;
    public string? IDesc { get; set; }
    public string? HsCode { get; set; }
    public string? ApprovedUom { get; set; }
    public decimal CjdOrderQty { get; set; }
    public decimal ConsumedStdQty { get; set; }
    public int LinkedPoCount { get; set; }

    public decimal RemainingStdQty => PoOrderCalc.RoundQty(CjdOrderQty - ConsumedStdQty);

    public static PoCjLineVm FromDto(PoCjLineDto dto) =>
        new()
        {
            UiKey = Guid.NewGuid(),
            Line = dto.Line,
            ICode = dto.ICode,
            IDesc = dto.IDesc,
            HsCode = dto.HsCode,
            ApprovedUom = dto.ApprovedUom,
            CjdOrderQty = dto.CjdOrderQty,
            ConsumedStdQty = dto.ConsumedStdQty,
            LinkedPoCount = dto.LinkedPoCount
        };

    public PoCjLineVm Clone() =>
        new()
        {
            UiKey = UiKey,
            Line = Line,
            ICode = ICode,
            IDesc = IDesc,
            HsCode = HsCode,
            ApprovedUom = ApprovedUom,
            CjdOrderQty = CjdOrderQty,
            ConsumedStdQty = ConsumedStdQty,
            LinkedPoCount = LinkedPoCount
        };
}
