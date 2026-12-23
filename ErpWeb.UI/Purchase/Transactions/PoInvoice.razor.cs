using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Security;
using ErpWeb.UI.Components.Pages;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Purchase.Transactions;

public partial class PoInvoice : CommercialPageBase
{
    private Task<bool> CheckInvoiceAccessAsync(CancellationToken cancellationToken = default) =>
        CheckInvoicePageAsync(ExtensionPageRoute.PurchaseInvoiceMenu, ExtensionPageRoute.EntryScreenKind, cancellationToken);

    [Parameter] public string Mode { get; set; } = "new";
    [Parameter] public string? DocNo { get; set; }

    [Inject] private IPoInvoiceService Invoices { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private EntryPostSaveNoticeService PostSaveNotices { get; set; } = default!;

    /// <summary>
    /// The (mode, document) pair this instance last loaded. See <see cref="OnParametersSetAsync"/>: the
    /// router REUSES this instance for a change to another route the same component answers, so
    /// view -> edit must be detected here or the page stays on the mode it was created in — the URL
    /// changes, the screen does not, and only a full page load corrects it.
    /// </summary>
    private string? _loadedKey;
    private bool _isDirty;
    private bool _openedFromPostSave;

    protected bool IsLoading = true;
    protected bool IsSubmitting;
    protected bool ConfirmDiscardVisible;
    protected bool CanAddPermission;
    protected bool CanEditPermission;
    protected string? StatusMessage;
    protected PoInvoiceDocument Model { get; set; } = new()
    {
        Type = PoInvoiceTypes.Invoice,
        DocDate = DateTime.Today,
        Status = PoInvoiceStatuses.New,
        CurrRate = 1m
    };

    protected List<PoInvoiceTaxGroupLookupRow> TaxGroups { get; set; } = [];
    protected List<IvCodeLookupRow> PayCodes { get; set; } = [];
    protected List<IvCodeLookupRow> Currencies { get; set; } = [];
    protected List<IvCodeLookupRow> Departments { get; set; } = [];
    protected List<IvCodeLookupRow> Projects { get; set; } = [];
    protected List<LineEdit> EditLines { get; set; } = [];
    protected List<PoInvoicePoLinePickerRow> PoPickerRows { get; set; } = [];
    protected IReadOnlyList<object> SelectedPoLines { get; set; } = [];
    protected bool PoPickerVisible;
    protected bool PoPickerLoading;
    protected bool LineEditVisible;
    protected LineEdit? EditingLine;
    protected decimal LineEditQty;
    protected decimal LineEditUnitPrice;
    protected string? LineEditGlCode;
    protected string? LineEditError;
    protected string? PoPickerSearchText;
    protected int PoPickerTotalCount;
    protected bool PoPickerHasMore => PoPickerRows.Count < PoPickerTotalCount;
    protected int ActiveTabIndex;
    protected decimal? PriceToleranceEdit
    {
        get => Model.PriceTolerance;
        set => Model.PriceTolerance = value;
    }

    protected bool IsNew => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsEdit => string.Equals(Mode, "edit", StringComparison.OrdinalIgnoreCase);
    protected bool IsView => string.Equals(Mode, "view", StringComparison.OrdinalIgnoreCase);
    protected bool IsEditable => !IsView && (IsNew ? CanAddPermission : (Model.CanEdit && CanEditPermission));
    protected bool IsCleanEditMode => IsEdit && !_isDirty && IsEditable;
    protected bool CanShowNewAction =>
        !IsSubmitting
        && CanAddPermission
        && (IsCleanEditMode || (IsView && _openedFromPostSave));
    protected bool IsQuantityCorrection =>
        string.Equals(Model.Type, PoInvoiceTypes.CreditNote, StringComparison.OrdinalIgnoreCase);
    protected bool CanMutateLines => IsEditable && !IsSubmitting;
    protected bool CanSave => IsEditable && !IsSubmitting && (IsNew || _isDirty);
    protected bool CanPostAction => Model.CanPost && !IsSubmitting && !_isDirty;
    protected string FooterHint => IsView
        ? LineCountLabel
        : IsCleanEditMode
            ? $"No unsaved changes · {LineCountLabel}"
            : $"{(_isDirty ? "Unsaved changes" : "Ready")} · {LineCountLabel}";
    protected bool CanEditFromView =>
        IsView && Model.CanEdit && !string.IsNullOrWhiteSpace(Model.DocNo);

    protected string DocNoDisplay => string.IsNullOrWhiteSpace(Model.DocNo) ? "AUTO" : Model.DocNo;
    protected string StatusDisplay =>
        string.IsNullOrWhiteSpace(Model.Status) ? PoInvoiceStatuses.New : Model.Status;
    protected string TypeDisplay =>
        TypeOptions.FirstOrDefault(x => string.Equals(x.Value, Model.Type, StringComparison.OrdinalIgnoreCase))?.Text
        ?? Model.Type;
    protected string ModeChip => IsNew ? "New" : IsView ? "View" : "Edit";
    protected string LineCountLabel => EditLines.Count == 1 ? "1 line" : $"{EditLines.Count} lines";
    protected string SupplierInvCaption =>
        IsQuantityCorrection ? "Source invoice no" : "Supplier invoice no";

    /// <summary>
    /// Display labels for the document type. <c>PoInvoice.Type=CN</c> is a <b>quantity</b> correction
    /// against a PO/GR — it is NOT the financial purchase credit note, which is the separate
    /// <c>PoCdn</c> document (menu PO_CN). Labelling it "Credit Note" invited users to record price
    /// corrections here, where no money moves.
    /// </summary>
    protected static readonly IReadOnlyList<PoInvoiceTypeOption> TypeOptions =
    [
        new(PoInvoiceTypes.Invoice, "Invoice"),
        new(PoInvoiceTypes.CreditNote, "Quantity Correction (PO/GR)")
    ];

    public sealed record PoInvoiceTypeOption(string Value, string Text);

    protected string PageHeading =>
        IsNew
            ? (IsQuantityCorrection ? "New quantity correction" : "New purchase invoice")
            : IsView
                ? (IsQuantityCorrection ? "View quantity correction" : "View purchase invoice")
                : (IsQuantityCorrection ? "Edit quantity correction" : "Edit purchase invoice");

    /// <summary>
    /// A posted INV invoice can be the source of a financial purchase credit note. This is a
    /// different document from the quantity correction represented by <c>Type = CN</c> on this
    /// screen: the credit note moves money, this screen only corrects quantity against the PO/GR.
    /// Only offered for a saved, posted invoice with a document number.
    /// </summary>
    private bool _canAddCreditNote;
    private bool _canAddDebitNote;

    protected bool CanCreateCreditNote =>
        !IsNew
        && string.Equals(Model.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Model.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(Model.DocNo)
        && _canAddCreditNote;

    protected bool CanCreateDebitNote =>
        !IsNew
        && string.Equals(Model.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Model.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(Model.DocNo)
        && _canAddDebitNote;

    protected void CreateCreditNoteAsync() =>
        Navigation.NavigateTo($"/purchase/credit-notes/new?invNo={Uri.EscapeDataString(Model.DocNo)}");

    protected void CreateDebitNoteAsync() =>
        Navigation.NavigateTo($"/purchase/debit-notes/new?invNo={Uri.EscapeDataString(Model.DocNo)}");

    /// <summary>
    /// Nothing happens in the per-instance <c>OnInitializedAsync</c> hook: the load lives in
    /// <see cref="OnParametersSetAsync"/> so that a REUSED instance can run it again.
    /// </summary>
    protected override Task OnPageInitializedAsync() => Task.CompletedTask;

    /// <summary>
    /// The router REUSES this component instance when the URL changes to another route this component
    /// answers — <c>/purchase/invoices/view/X</c> -> <c>/purchase/invoices/edit/X</c> is the SAME
    /// component — and <c>OnInitialized</c> does not run again, only the parameters are set. Without this
    /// guard the view-mode Edit button changed the URL and left the page read-only; only a full page load
    /// (which builds a new instance) showed the editable form.
    /// </summary>
    protected override async Task OnParametersSetAsync()
    {
        if (!await CheckInvoiceAccessAsync()) return;
        await base.OnParametersSetAsync();

        var key = $"{Mode}:{DocNo}";
        if (string.Equals(_loadedKey, key, StringComparison.Ordinal))
        {
            return;
        }

        _loadedKey = key;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        IsLoading = true;
        ErrorMessage = null;
        StatusMessage = null;
        ConfirmDiscardVisible = false;
        _isDirty = false;
        _openedFromPostSave = false;
        _canAddCreditNote = false;
        _canAddDebitNote = false;

        if (!await CheckInvoiceAccessAsync()) return;
        CanAddPermission = await AccessRights.CanAsync(MenuCodes.PurchaseInvoice, PermissionCodes.Add);
        if (!await CheckInvoiceAccessAsync()) return;
        CanEditPermission = await AccessRights.CanAsync(MenuCodes.PurchaseInvoice, PermissionCodes.Edit);

        if (!await CheckInvoiceAccessAsync()) return;
        var lookups = await Invoices.GetLookupsAsync();
        if (!await CheckInvoiceAccessAsync()) return;
        if (lookups.Succeeded && lookups.Lookups is not null)
        {
            TaxGroups = lookups.Lookups.TaxGroups.ToList();
            PayCodes = lookups.Lookups.PayCodes.ToList();
            Currencies = lookups.Lookups.Currencies.ToList();
            Departments = lookups.Lookups.Departments.ToList();
            Projects = lookups.Lookups.Projects.ToList();
        }

        if (!IsNew && !string.IsNullOrWhiteSpace(DocNo))
        {
            if (!await CheckInvoiceAccessAsync()) return;
            var result = await Invoices.GetAsync(DocNo);
            if (!await CheckInvoiceAccessAsync()) return;
            if (!result.Succeeded || result.Document is null)
            {
                ErrorMessage = result.ErrorMessage ?? "Document was not found.";
                IsLoading = false;
                return;
            }

            Model = result.Document;
            EditLines = Model.Lines.Select(LineEdit.FromDto).ToList();
            if (IsEdit && (!CanEditPermission || !Model.CanEdit) && !string.IsNullOrWhiteSpace(Model.DocNo))
            {
                Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(
                    Navigation.Uri, $"/purchase/invoices/view/{Uri.EscapeDataString(Model.DocNo)}"));
                IsLoading = false;
                return;
            }
            if (PostSaveNotices.TryConsume(Navigation, out var savedNotice))
            {
                StatusMessage = savedNotice;
                _openedFromPostSave = true;
            }
        }
        else
        {
            // A REUSED instance still holds the previous document, so the "new" branch builds a fresh
            // header and an empty line list instead of stamping today's date onto what was loaded before.
            Model = new PoInvoiceDocument
            {
                Type = PoInvoiceTypes.Invoice,
                DocDate = DateTime.Today,
                Status = PoInvoiceStatuses.New,
                CurrRate = 1m,
                CanEdit = true
            };
            EditLines = [];
        }

        _canAddCreditNote = false;
        _canAddDebitNote = false;
        var postedInvoice = !IsNew
            && string.Equals(Model.Status, PoInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Model.Type, PoInvoiceTypes.Invoice, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(Model.DocNo);
        if (postedInvoice)
        {
            if (!await CheckInvoiceAccessAsync()) return;
            _canAddCreditNote = await AccessRights.CanAsync(MenuCodes.PurchaseCreditNote, PermissionCodes.Add);
            if (!await CheckInvoiceAccessAsync()) return;
            _canAddDebitNote = await AccessRights.CanAsync(MenuCodes.PurchaseDebitNote, PermissionCodes.Add);
            if (!await CheckInvoiceAccessAsync()) return;
        }

        IsLoading = false;
    }

    protected void OnCurrencyChanged(string? code)
    {
        Model.Currency = code ?? string.Empty;
        var row = Currencies.FirstOrDefault(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));
        if (row?.Rate is decimal rate && rate > 0m)
        {
            Model.CurrRate = rate;
        }
        MarkDirty();
    }

    protected void OnEditFromView() =>
        Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(
            Navigation.Uri, $"/purchase/invoices/edit/{Uri.EscapeDataString(Model.DocNo)}"));

    protected Task OnVendorSelectedAsync(PoSupplierLookupRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return OnVendorChanged(row.SuppCode);
    }

    protected Task OnVendorClearedAsync() => OnVendorChanged(null);

    protected async Task OnVendorChanged(string? vendorCode)
    {
        Model.VendorCode = vendorCode ?? string.Empty;
        MarkDirty();
        if (!string.IsNullOrWhiteSpace(Model.VendorCode)
            && string.Equals(ErrorMessage, "Select a vendor first.", StringComparison.Ordinal))
        {
            ErrorMessage = null;
        }

        if (!IsEditable || string.IsNullOrWhiteSpace(Model.VendorCode))
        {
            return;
        }

        if (!await CheckInvoiceAccessAsync()) return;
        var defaults = await Invoices.GetVendorDefaultsAsync(Model.VendorCode, Model.DocDate);
        if (!await CheckInvoiceAccessAsync()) return;
        if (!defaults.Succeeded || defaults.VendorDefaults is null)
        {
            return;
        }

        var d = defaults.VendorDefaults;
        Model.VendorName = d.VendorName;
        Model.Currency = d.Currency;
        Model.CurrRate = d.CurrRate;
        Model.PayCode = d.PayCode;
        Model.TaxGrCode = d.TaxGrCode;
        Model.InvAddress1 = d.InvAddress1;
        Model.InvAddress2 = d.InvAddress2;
        Model.InvAddress3 = d.InvAddress3;
        Model.InvAddress4 = d.InvAddress4;
        Model.City = d.City;
        Model.State = d.State;
        Model.PostalCode = d.PostalCode;
        Model.Country = d.Country;
        Model.Tel = d.Tel;
        Model.Fax = d.Fax;
    }

    protected async Task OpenPoPickerAsync()
    {
        if (string.IsNullOrWhiteSpace(Model.VendorCode))
        {
            ErrorMessage = "Select a vendor first.";
            return;
        }

        if (string.Equals(ErrorMessage, "Select a vendor first.", StringComparison.Ordinal))
        {
            ErrorMessage = null;
        }

        PoPickerSearchText = null;
        PoPickerRows = [];
        PoPickerTotalCount = 0;
        SelectedPoLines = [];
        PoPickerVisible = true;
        await LoadPoPickerPageAsync(append: false);
    }

    protected Task SearchPoPickerAsync() => LoadPoPickerPageAsync(append: false);

    protected Task LoadMorePoPickerAsync() => LoadPoPickerPageAsync(append: true);

    private async Task LoadPoPickerPageAsync(bool append)
    {
        if (string.IsNullOrWhiteSpace(Model.VendorCode))
        {
            return;
        }

        PoPickerLoading = true;
        try
        {
            if (!await CheckInvoiceAccessAsync()) return;
            var result = await Invoices.SearchInvoiceablePoLinesAsync(
                Model.VendorCode,
                PoPickerSearchText,
                skip: append ? PoPickerRows.Count : 0,
                take: 50);
            if (!await CheckInvoiceAccessAsync()) return;
            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage;
                return;
            }

            if (append)
            {
                var known = new HashSet<string>(
                    PoPickerRows.Select(x => x.DisplayText),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var row in result.PoLinePickerRows.Where(x => known.Add(x.DisplayText)))
                {
                    PoPickerRows.Add(row);
                }

                PoPickerRows = PoPickerRows.ToList();
            }
            else
            {
                PoPickerRows = result.PoLinePickerRows.ToList();
                SelectedPoLines = [];
            }

            PoPickerTotalCount = result.PoLinePickerTotalCount;
        }
        finally
        {
            PoPickerLoading = false;
        }
    }

    protected void AddSelectedPoLines()
    {
        foreach (var obj in SelectedPoLines)
        {
            if (obj is not PoInvoicePoLinePickerRow row)
            {
                continue;
            }

            if (EditLines.Any(x =>
                    string.Equals(x.PoNo, row.PoNo, StringComparison.OrdinalIgnoreCase)
                    && x.PoRelNo == row.PoRelNo
                    && x.PoLineNo == row.Line))
            {
                continue;
            }

            EditLines.Add(new LineEdit
            {
                ClientKey = Guid.NewGuid().ToString("N"),
                ICode = row.ICode ?? string.Empty,
                IDesc = row.IDesc,
                Qty = row.InvoiceableQty,
                MaxInvoiceableQty = row.InvoiceableQty,
                UnitPrice = row.PoUnitPrice,
                SellingUom = row.PurchaseUom,
                TaxGroup = row.TaxGroup,
                IsInclusive = row.IsInclusive,
                OneTime = row.OneTime,
                PoNo = row.PoNo,
                PoRelNo = row.PoRelNo,
                PoLineNo = row.Line,
                NetAmount = Math.Round(row.InvoiceableQty * row.PoUnitPrice, 2),
                Amount = Math.Round(row.InvoiceableQty * row.PoUnitPrice, 2)
            });
        }

        RecalcTotals();
        MarkDirty();
        PoPickerVisible = false;
    }

    protected void OpenLineEdit(LineEdit line)
    {
        if (!CanMutateLines)
        {
            return;
        }

        EditingLine = line;
        LineEditQty = line.Qty;
        LineEditUnitPrice = line.UnitPrice;
        LineEditGlCode = line.ItemGlCode;
        LineEditError = null;
        LineEditVisible = true;
    }

    protected void CloseLineEdit()
    {
        LineEditVisible = false;
        EditingLine = null;
        LineEditError = null;
    }

    protected void ApplyLineEdit()
    {
        if (EditingLine is null || !CanMutateLines)
        {
            CloseLineEdit();
            return;
        }

        if (LineEditQty <= 0m)
        {
            LineEditError = "Quantity must be greater than zero.";
            return;
        }

        if (EditingLine.MaxInvoiceableQty.HasValue && LineEditQty > EditingLine.MaxInvoiceableQty.Value)
        {
            LineEditError = $"Quantity cannot exceed invoiceable quantity {EditingLine.MaxInvoiceableQty.Value:n4}.";
            return;
        }

        if (LineEditUnitPrice < 0m)
        {
            LineEditError = "Unit price cannot be negative.";
            return;
        }

        var trimmedGl = string.IsNullOrWhiteSpace(LineEditGlCode) ? null : LineEditGlCode.Trim();
        if (trimmedGl is { Length: > 20 })
        {
            LineEditError = "Item GL code cannot exceed 20 characters.";
            return;
        }

        EditingLine.Qty = Math.Round(LineEditQty, 4, MidpointRounding.AwayFromZero);
        EditingLine.UnitPrice = Math.Round(LineEditUnitPrice, 6, MidpointRounding.AwayFromZero);
        EditingLine.ItemGlCode = trimmedGl;
        var amount = Math.Round(EditingLine.Qty * EditingLine.UnitPrice, 2, MidpointRounding.AwayFromZero);
        EditingLine.Amount = amount;
        EditingLine.NetAmount = amount;
        RecalcTotals();
        MarkDirty();
        CloseLineEdit();
    }

    protected void RemoveLine(LineEdit line)
    {
        if (!CanMutateLines)
        {
            return;
        }

        EditLines.Remove(line);
        RecalcTotals();
        MarkDirty();
    }

    protected async Task CopyFromInvAsync()
    {
        if (string.IsNullOrWhiteSpace(Model.InvNo))
        {
            ErrorMessage = "Enter the purchase invoice document number first.";
            return;
        }

        if (!await CheckInvoiceAccessAsync()) return;
        var result = await Invoices.CopyFromInvoiceAsync(Model.InvNo);
        if (!await CheckInvoiceAccessAsync()) return;
        if (!result.Succeeded || result.Document is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Unable to copy invoice.";
            return;
        }

        var src = result.Document;
        Model.VendorCode = src.VendorCode;
        Model.VendorName = src.VendorName;
        Model.Currency = src.Currency;
        Model.CurrRate = src.CurrRate;
        Model.PayCode = src.PayCode;
        Model.TaxGrCode = src.TaxGrCode;
        Model.PriceTolerance = src.PriceTolerance;
        Model.InvAddress1 = src.InvAddress1;
        Model.InvAddress2 = src.InvAddress2;
        Model.InvAddress3 = src.InvAddress3;
        Model.InvAddress4 = src.InvAddress4;
        Model.City = src.City;
        Model.State = src.State;
        Model.PostalCode = src.PostalCode;
        Model.Country = src.Country;
        Model.Tel = src.Tel;
        Model.Fax = src.Fax;
        Model.InvNo = src.InvNo;
        EditLines = src.Lines.Select(LineEdit.FromDto).ToList();
        RecalcTotals();
        MarkDirty();
    }

    /// <summary>
    /// Field-keyed reasons from the last validation failure. Rendered in full by the shared
    /// validation summary; it is never reduced to a single generic message.
    /// </summary>
    protected Dictionary<string, string> ValidationErrors { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    protected async Task SaveAsync()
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
            var request = BuildRequest();
            if (!await CheckInvoiceAccessAsync()) return;
            var result = IsNew
                ? await Invoices.SaveNewAsync(request)
                : await Invoices.UpdateAsync(Model.DocNo, request);
            if (!await CheckInvoiceAccessAsync()) return;

            if (!result.Succeeded || result.Document is null)
            {
                if (result.ErrorKind == PoInvoiceErrorKind.Validation)
                {
                    ValidationErrors = result.ValidationErrors.ToDictionary(
                        x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
                    ErrorMessage = BuildValidationMessage(ValidationErrors, result.ErrorMessage);
                }
                else
                {
                    // A previous attempt's field errors must never linger next to a different failure kind.
                    ValidationErrors.Clear();
                    ErrorMessage = result.ErrorMessage ?? "Save failed.";
                }

                return;
            }

            _isDirty = false;
            var savedDocNo = result.Document.DocNo;
            var savedMessage = string.IsNullOrWhiteSpace(savedDocNo)
                ? "Purchase invoice saved."
                : $"Purchase invoice {savedDocNo} saved.";

            if (IsNew)
            {
                if (string.IsNullOrWhiteSpace(savedDocNo))
                {
                    ErrorMessage = "Purchase invoice saved, but its document number was not returned. Reload the list to continue.";
                    return;
                }

                var targetRoute = CanEditPermission
                    ? $"/purchase/invoices/edit/{Uri.EscapeDataString(savedDocNo)}"
                    : $"/purchase/invoices/view/{Uri.EscapeDataString(savedDocNo)}";
                PostSaveNotices.Set(targetRoute, savedMessage);
                Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(Navigation.Uri, targetRoute));
                return;
            }

            Model = result.Document;
            EditLines = Model.Lines.Select(LineEdit.FromDto).ToList();
            StatusMessage = savedMessage;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task PostAsync()
    {
        if (IsSubmitting || string.IsNullOrWhiteSpace(Model.DocNo))
        {
            return;
        }

        IsSubmitting = true;
        ValidationErrors.Clear();
        try
        {
            if (!await CheckInvoiceAccessAsync()) return;
            var result = await Invoices.PostAsync(
            [
                new PoInvoiceKeyedRequest { DocNo = Model.DocNo, RowVersion = Model.RowVersion }
            ]);
            if (!await CheckInvoiceAccessAsync()) return;
            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? "Post failed.";
                return;
            }

            StatusMessage = "Posted.";
            await ReloadAsync();
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task RollbackAsync()
    {
        if (IsSubmitting || string.IsNullOrWhiteSpace(Model.DocNo))
        {
            return;
        }

        IsSubmitting = true;
        ValidationErrors.Clear();
        try
        {
            if (!await CheckInvoiceAccessAsync()) return;
            var result = await Invoices.RollbackAsync(
            [
                new PoInvoiceKeyedRequest { DocNo = Model.DocNo, RowVersion = Model.RowVersion }
            ]);
            if (!await CheckInvoiceAccessAsync()) return;
            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? "Rollback failed.";
                return;
            }

            StatusMessage = "Rolled back.";
            await ReloadAsync();
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private async Task ReloadAsync()
    {
        if (!await CheckInvoiceAccessAsync()) return;
        var result = await Invoices.GetAsync(Model.DocNo);
        if (!await CheckInvoiceAccessAsync()) return;
        if (result.Succeeded && result.Document is not null)
        {
            Model = result.Document;
            EditLines = Model.Lines.Select(LineEdit.FromDto).ToList();
            if (IsEdit && (!CanEditPermission || !Model.CanEdit) && !string.IsNullOrWhiteSpace(Model.DocNo))
            {
                Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(
                    Navigation.Uri, $"/purchase/invoices/view/{Uri.EscapeDataString(Model.DocNo)}"));
                IsLoading = false;
                return;
            }
            if (PostSaveNotices.TryConsume(Navigation, out var savedNotice))
            {
                StatusMessage = savedNotice;
                _openedFromPostSave = true;
            }
        }
    }

    private PoInvoiceSaveRequest BuildRequest() => new()
    {
        Type = Model.Type,
        DocDate = Model.DocDate,
        VendorCode = Model.VendorCode,
        InvNo = Model.InvNo,
        Currency = Model.Currency,
        CurrRate = Model.CurrRate,
        PayCode = Model.PayCode,
        TaxGrCode = Model.TaxGrCode,
        LocationCode = Model.LocationCode,
        ProjId = Model.ProjId,
        Dept = Model.Dept,
        Remarks = Model.Remarks,
        RefNo = Model.RefNo,
        ExternalDocNo = Model.ExternalDocNo,
        PriceTolerance = Model.PriceTolerance,
        InvAddress1 = Model.InvAddress1,
        InvAddress2 = Model.InvAddress2,
        InvAddress3 = Model.InvAddress3,
        InvAddress4 = Model.InvAddress4,
        City = Model.City,
        State = Model.State,
        PostalCode = Model.PostalCode,
        Country = Model.Country,
        Tel = Model.Tel,
        Fax = Model.Fax,
        RowVersion = Model.RowVersion,
        Lines = EditLines.Select(x => new PoInvoiceLineRequest
        {
            ICode = x.ICode,
            IDesc = x.IDesc,
            Qty = x.Qty,
            UnitPrice = x.UnitPrice,
            SellingUom = x.SellingUom,
            ItemDiscount = x.ItemDiscount,
            ItemDiscount1 = x.ItemDiscount1,
            IDiscountType = x.IDiscountType,
            IDiscountType1 = x.IDiscountType1,
            IsInclusive = x.IsInclusive,
            TaxGroup = x.TaxGroup,
            ItemGlCode = x.ItemGlCode,
            Remarks = x.Remarks,
            OneTime = x.OneTime,
            PoNo = x.PoNo,
            PoRelNo = x.PoRelNo,
            PoLineNo = x.PoLineNo,
            ReferencedInvoiceLineNo = x.ReferencedInvoiceLineNo
        }).ToList()
    };

    private void RecalcTotals()
    {
        Model.GrossAmnt = EditLines.Sum(x => x.NetAmount);
        Model.Taxes = EditLines.Sum(x => x.TaxAmt);
        Model.TotAmnt = Model.GrossAmnt + Model.Taxes;
    }

    protected void MarkDirty()
    {
        if (IsEditable)
        {
            _isDirty = true;
            _openedFromPostSave = false;
            StatusMessage = null;
        }
    }

    protected Task OnCancelAsync()
    {
        if (IsEditable && _isDirty)
        {
            ConfirmDiscardVisible = true;
            return Task.CompletedTask;
        }

        DocumentReturnNavigation.NavigateBack(Navigation, "/purchase/invoices");
        return Task.CompletedTask;
    }

    protected void OnKeepEditing() => ConfirmDiscardVisible = false;

    protected void ConfirmDiscard()
    {
        ConfirmDiscardVisible = false;
        _isDirty = false;
        DocumentReturnNavigation.NavigateBack(Navigation, "/purchase/invoices");
    }

    protected void OnNewInvoice()
    {
        if (!CanShowNewAction)
        {
            return;
        }

        Navigation.NavigateTo("/purchase/invoices/new");
    }

    protected void GoBack() => DocumentReturnNavigation.NavigateBack(Navigation, "/purchase/invoices");
    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;

    protected sealed class LineEdit
    {
        public string ClientKey { get; set; } = Guid.NewGuid().ToString("N");
        public string ICode { get; set; } = string.Empty;
        public string? IDesc { get; set; }
        public decimal Qty { get; set; }
        public decimal? MaxInvoiceableQty { get; set; }
        public decimal UnitPrice { get; set; }
        public string? SellingUom { get; set; }
        public decimal ItemDiscount { get; set; }
        public decimal ItemDiscount1 { get; set; }
        public string? IDiscountType { get; set; }
        public string? IDiscountType1 { get; set; }
        public bool IsInclusive { get; set; }
        public string? TaxGroup { get; set; }
        public decimal TaxAmt { get; set; }
        public decimal NetAmount { get; set; }
        public decimal Amount { get; set; }
        public string? ItemGlCode { get; set; }
        public string? Remarks { get; set; }
        public bool? OneTime { get; set; }
        public string? PoNo { get; set; }
        public short? PoRelNo { get; set; }
        public short? PoLineNo { get; set; }
        public short? ReferencedInvoiceLineNo { get; set; }

        public static LineEdit FromDto(PoInvoiceLineDto x) => new()
        {
            ClientKey = Guid.NewGuid().ToString("N"),
            ICode = x.ICode,
            IDesc = x.IDesc,
            Qty = x.Qty,
            UnitPrice = x.UnitPrice,
            SellingUom = x.SellingUom,
            ItemDiscount = x.ItemDiscount,
            ItemDiscount1 = x.ItemDiscount1,
            IDiscountType = x.IDiscountType,
            IDiscountType1 = x.IDiscountType1,
            IsInclusive = x.IsInclusive,
            TaxGroup = x.TaxGroup,
            TaxAmt = x.TaxAmt,
            NetAmount = x.NetAmount,
            Amount = x.Amount,
            ItemGlCode = x.ItemGlCode,
            Remarks = x.Remarks,
            OneTime = x.OneTime,
            PoNo = x.PoNo,
            PoRelNo = x.PoRelNo,
            PoLineNo = x.PoLineNo,
            ReferencedInvoiceLineNo = x.ReferencedInvoiceLineNo
        };
    }
}
