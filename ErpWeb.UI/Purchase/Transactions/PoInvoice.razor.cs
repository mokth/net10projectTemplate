using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Security;
using ErpWeb.UI.Components.Pages;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Purchase.Transactions;

public partial class PoInvoice : CommercialPageBase, IDisposable
{
    private const int PoPickerPageSize = 50;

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
    private string _committedVendorCode = string.Empty;
    private int _vendorPickerKey;
    private bool _revertingVendor;
    private int _vendorGen;
    private int _pickerGen;
    private int _poPickerServerSkip;
    private bool _disposed;
    private readonly Dictionary<string, decimal> _pickerDraftQtys = new(StringComparer.OrdinalIgnoreCase);

    protected bool IsLoading = true;
    protected bool IsSubmitting;
    protected bool ConfirmDiscardVisible;
    protected bool CanAddPermission;
    protected bool CanEditPermission;
    protected string? StatusMessage;
    protected string? VendorGuardMessage;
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
    protected List<PoInvoicePickerRowVm> PoPickerRows { get; set; } = [];
    protected IReadOnlyList<PoInvoicePickerRowVm> SelectedPoPickerRows =>
        PoPickerRows.Where(x => x.IsSelected).ToList();
    protected PoInvoicePickerRowVm? InspectedPoPickerRow { get; set; }
    protected bool PoPickerVisible;
    protected bool PoPickerLoading;
    protected string? PoPickerError;
    protected string? PoPickerPagingNotice;
    protected bool LineEditVisible;
    protected LineEdit? EditingLine;
    protected decimal LineEditQty;
    protected decimal LineEditUnitPrice;
    protected string? LineEditGlCode;
    protected string? LineEditError;
    protected string? PoPickerSearchText;
    protected int PoPickerTotalCount;
    protected bool PoPickerHasMore => _poPickerServerSkip < PoPickerTotalCount;
    protected bool HasInvalidSelectedDraftQty =>
        !IsQuantityCorrection
        && SelectedPoPickerRows.Any(x =>
            x.HasDraftError || PoInvoicePickerLogic.ValidateDraftQty(x.DraftQty, x.InvoiceableQty) is not null);
    protected bool CanAddSelectedPoLines =>
        CanMutateLines
        && !PoPickerLoading
        && SelectedPoPickerRows.Count > 0
        && !HasInvalidSelectedDraftQty;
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
        InvalidateVendorWork();
        InvalidatePoPickerWork();
        PoPickerVisible = false;
        LineEditVisible = false;
        EditingLine = null;
        IsLoading = true;
        ErrorMessage = null;
        StatusMessage = null;
        ConfirmDiscardVisible = false;
        _isDirty = false;
        _openedFromPostSave = false;
        VendorGuardMessage = null;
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
            _committedVendorCode = Model.VendorCode ?? string.Empty;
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
            _committedVendorCode = string.Empty;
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

    protected void OnTypeChanged(string? nextType)
    {
        if (!IsNew || IsSubmitting)
        {
            return;
        }

        var normalized = string.Equals(nextType, PoInvoiceTypes.CreditNote, StringComparison.OrdinalIgnoreCase)
            ? PoInvoiceTypes.CreditNote
            : PoInvoiceTypes.Invoice;
        if (string.Equals(Model.Type, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Model.Type = normalized;
        MarkDirty();
        PoPickerVisible = false;
        InvalidatePoPickerWork();
        VendorGuardMessage = null;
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
        if (_revertingVendor)
        {
            return;
        }

        var nextVendor = (vendorCode ?? string.Empty).Trim();
        var currentVendor = _committedVendorCode.Trim();
        var isDifferentVendor = !string.Equals(nextVendor, currentVendor, StringComparison.OrdinalIgnoreCase);

        if (isDifferentVendor && EditLines.Count > 0)
        {
            _revertingVendor = true;
            try
            {
                InvalidateVendorWork();
                InvalidatePoPickerWork();
                PoPickerVisible = false;
                Model.VendorCode = _committedVendorCode;
                _vendorPickerKey++;
                VendorGuardMessage = "Remove existing source lines before changing or clearing the vendor.";
            }
            finally
            {
                _revertingVendor = false;
            }

            return;
        }

        VendorGuardMessage = null;
        InvalidatePoPickerWork();
        PoPickerVisible = false;

        Model.VendorCode = nextVendor;
        _committedVendorCode = nextVendor;
        MarkDirty();
        if (!string.IsNullOrWhiteSpace(Model.VendorCode)
            && string.Equals(ErrorMessage, "Select a vendor first.", StringComparison.Ordinal))
        {
            ErrorMessage = null;
        }

        var vendorGen = Interlocked.Increment(ref _vendorGen);
        if (!IsEditable || string.IsNullOrWhiteSpace(nextVendor))
        {
            return;
        }

        var loadedKey = _loadedKey;
        var docType = Model.Type;

        if (!await CheckInvoiceAccessAsync()) return;
        var defaults = await Invoices.GetVendorDefaultsAsync(nextVendor, Model.DocDate);
        if (!await CheckInvoiceAccessAsync()) return;

        if (_disposed
            || vendorGen != _vendorGen
            || !IsEditable
            || !string.Equals(Model.VendorCode, nextVendor, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_committedVendorCode, nextVendor, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_loadedKey, loadedKey, StringComparison.Ordinal)
            || !string.Equals(Model.Type, docType, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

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
        if (!CanMutateLines)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(Model.VendorCode))
        {
            ErrorMessage = "Select a vendor first.";
            return;
        }

        if (string.Equals(ErrorMessage, "Select a vendor first.", StringComparison.Ordinal))
        {
            ErrorMessage = null;
        }

        InvalidatePoPickerWork();
        PoPickerSearchText = null;
        PoPickerVisible = true;
        await LoadPoPickerPageAsync(append: false);
    }

    protected Task SearchPoPickerAsync() => LoadPoPickerPageAsync(append: false);

    protected Task LoadMorePoPickerAsync() => LoadPoPickerPageAsync(append: true);

    protected void OnPoPickerVisibleChanged(bool visible)
    {
        if (visible)
        {
            PoPickerVisible = true;
            return;
        }

        ClosePoPicker();
    }

    protected void ClosePoPicker()
    {
        PoPickerVisible = false;
        InvalidatePoPickerWork();
    }

    protected void OnTogglePoPickerRow(PoInvoicePickerRowVm row, bool selected)
    {
        if (PoPickerLoading || !CanMutateLines)
        {
            return;
        }

        row.IsSelected = selected;
        if (selected)
        {
            row.DraftQty = row.InvoiceableQty;
            row.DraftQtyError = IsQuantityCorrection
                ? null
                : PoInvoicePickerLogic.ValidateDraftQty(row.DraftQty, row.InvoiceableQty);
            _pickerDraftQtys[row.RowKey] = row.DraftQty;
        }
        else
        {
            row.DraftQty = 0m;
            row.DraftQtyError = null;
            _pickerDraftQtys.Remove(row.RowKey);
        }

        if (PoPickerError is not null && SelectedPoPickerRows.Count > 0 && !HasInvalidSelectedDraftQty)
        {
            PoPickerError = null;
        }
    }

    protected void OnPickerDraftQtyChanged(PoInvoicePickerRowVm row, decimal value)
    {
        if (PoPickerLoading || !CanMutateLines || !row.IsSelected || IsQuantityCorrection)
        {
            return;
        }

        row.DraftQty = value;
        row.DraftQtyError = PoInvoicePickerLogic.ValidateDraftQty(value, row.InvoiceableQty);
        _pickerDraftQtys[row.RowKey] = value;

        if (row.DraftQtyError is null && PoPickerError is not null && !HasInvalidSelectedDraftQty)
        {
            PoPickerError = null;
        }
    }

    protected void ToggleInspectPoPickerRow(PoInvoicePickerRowVm row)
    {
        if (InspectedPoPickerRow is not null
            && string.Equals(InspectedPoPickerRow.RowKey, row.RowKey, StringComparison.OrdinalIgnoreCase))
        {
            InspectedPoPickerRow = null;
            return;
        }

        InspectedPoPickerRow = row;
    }

    private async Task LoadPoPickerPageAsync(bool append)
    {
        if (string.IsNullOrWhiteSpace(Model.VendorCode) || !PoPickerVisible || !CanMutateLines || _disposed)
        {
            return;
        }

        var vendorCode = Model.VendorCode.Trim();
        var loadedKey = _loadedKey;
        var docType = Model.Type;
        var gen = Interlocked.Increment(ref _pickerGen);
        var skip = append ? _poPickerServerSkip : 0;
        var previousTotalCount = PoPickerTotalCount;

        if (!append)
        {
            ClearPoPickerSelectionState();
            PoPickerRows = [];
            PoPickerTotalCount = 0;
            _poPickerServerSkip = 0;
            PoPickerPagingNotice = null;
            InspectedPoPickerRow = null;
        }

        PoPickerError = null;
        PoPickerLoading = true;
        try
        {
            if (!await CheckInvoiceAccessAsync()) return;
            var result = await Invoices.SearchInvoiceablePoLinesAsync(
                vendorCode,
                PoPickerSearchText,
                skip: skip,
                take: PoPickerPageSize);
            if (!await CheckInvoiceAccessAsync()) return;

            if (!IsPoPickerContextCurrent(gen, vendorCode, loadedKey, docType))
            {
                return;
            }

            if (!result.Succeeded)
            {
                PoPickerError = result.ErrorMessage ?? "Unable to search invoiceable PO lines.";
                return;
            }

            var existingLineKeys = EditLines
                .Where(x => !string.IsNullOrWhiteSpace(x.PoNo) && x.PoRelNo.HasValue && x.PoLineNo.HasValue)
                .Select(x => PoInvoicePickerLogic.BuildRowKey(x.PoNo!, x.PoRelNo!.Value, x.PoLineNo!.Value))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var merge = PoInvoicePickerLogic.MergePickerPage(
                PoPickerRows,
                result.PoLinePickerRows,
                existingLineKeys,
                append,
                previousTotalCount,
                result.PoLinePickerTotalCount);

            PoPickerRows = merge.Rows;
            _poPickerServerSkip = skip + result.PoLinePickerRows.Count;
            PoPickerTotalCount = result.PoLinePickerTotalCount;
            if (merge.PagingShifted)
            {
                PoPickerPagingNotice = "Available PO lines changed while paging. Refresh the search to view the latest list.";
            }

            if (PoPickerRows.Count == 0 && !PoPickerHasMore)
            {
                PoPickerError = "No remaining invoiceable PO lines match the current search.";
            }
        }
        finally
        {
            if (gen == _pickerGen)
            {
                PoPickerLoading = false;
            }
        }
    }

    protected void AddSelectedPoLines()
    {
        if (!CanMutateLines || PoPickerLoading)
        {
            return;
        }

        var selectedSnapshot = SelectedPoPickerRows.ToList();
        if (selectedSnapshot.Count == 0)
        {
            PoPickerError = "Select at least one invoiceable PO line.";
            return;
        }

        if (!IsQuantityCorrection)
        {
            foreach (var row in selectedSnapshot)
            {
                row.DraftQtyError = PoInvoicePickerLogic.ValidateDraftQty(row.DraftQty, row.InvoiceableQty);
            }

            if (selectedSnapshot.Any(x => x.HasDraftError))
            {
                PoPickerError = "Fix invalid invoice quantities before adding selected lines.";
                return;
            }
        }

        var draftQtys = IsQuantityCorrection
            ? selectedSnapshot.ToDictionary(x => x.RowKey, x => x.InvoiceableQty, StringComparer.OrdinalIgnoreCase)
            : selectedSnapshot.ToDictionary(x => x.RowKey, x => x.DraftQty, StringComparer.OrdinalIgnoreCase);

        var stage = PoInvoicePickerLogic.StageSelectedLines(
            selectedSnapshot,
            draftQtys,
            EditLines,
            allowPartialDraftQty: !IsQuantityCorrection);

        if (!stage.Succeeded)
        {
            PoPickerError = stage.ErrorMessage ?? "Unable to stage selected PO lines.";
            return;
        }

        if (stage.StagedLines.Count == 0)
        {
            PoPickerError = "Selected PO lines are already on this invoice.";
            return;
        }

        EditLines.AddRange(stage.StagedLines);
        RecalcTotals();
        MarkDirty();
        VendorGuardMessage = null;
        PoPickerVisible = false;
        InvalidatePoPickerWork();
    }

    private bool IsPoPickerContextCurrent(int gen, string vendorCode, string? loadedKey, string docType) =>
        !_disposed
        && gen == _pickerGen
        && PoPickerVisible
        && CanMutateLines
        && string.Equals(Model.VendorCode.Trim(), vendorCode, StringComparison.OrdinalIgnoreCase)
        && string.Equals(_loadedKey, loadedKey, StringComparison.Ordinal)
        && string.Equals(Model.Type, docType, StringComparison.OrdinalIgnoreCase);

    private void InvalidateVendorWork()
    {
        Interlocked.Increment(ref _vendorGen);
    }

    private void InvalidatePoPickerWork()
    {
        Interlocked.Increment(ref _pickerGen);
        PoPickerLoading = false;
        PoPickerRows = [];
        PoPickerTotalCount = 0;
        _poPickerServerSkip = 0;
        PoPickerError = null;
        PoPickerPagingNotice = null;
        InspectedPoPickerRow = null;
        _pickerDraftQtys.Clear();
    }

    private void ClearPoPickerSelectionState()
    {
        foreach (var row in PoPickerRows)
        {
            row.IsSelected = false;
            row.DraftQty = 0m;
            row.DraftQtyError = null;
        }

        _pickerDraftQtys.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        InvalidateVendorWork();
        InvalidatePoPickerWork();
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

        PoInvoicePickerLogic.ApplyLineEditValues(EditingLine, LineEditQty, LineEditUnitPrice, trimmedGl);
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
        if (EditLines.Count == 0)
        {
            VendorGuardMessage = null;
        }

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
        InvalidateVendorWork();
        InvalidatePoPickerWork();
        VendorGuardMessage = null;
        Model.VendorCode = src.VendorCode;
        _committedVendorCode = src.VendorCode ?? string.Empty;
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
            _committedVendorCode = Model.VendorCode ?? string.Empty;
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
        CustomsDocNo = Model.CustomsDocNo,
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

    public sealed class LineEdit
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

public sealed class PoInvoicePickerRowVm
{
    public string RowKey { get; init; } = string.Empty;
    public string PoNo { get; init; } = string.Empty;
    public short PoRelNo { get; init; }
    public short Line { get; init; }
    public string ICode { get; init; } = string.Empty;
    public string? IDesc { get; init; }
    public string? PurchaseUom { get; init; }
    public decimal PoUnitPrice { get; init; }
    public decimal OrderedQty { get; init; }
    public decimal RecvQty { get; init; }
    public decimal ReturnQty { get; init; }
    public decimal InvoicedQty { get; init; }
    public decimal InvoiceableQty { get; init; }
    public decimal NetReceivedQty { get; init; }
    public bool? OneTime { get; init; }
    public string? TaxGroup { get; init; }
    public bool IsInclusive { get; init; }

    public bool IsSelected { get; set; }
    public decimal DraftQty { get; set; }
    public string? DraftQtyError { get; set; }
    public bool HasDraftError => !string.IsNullOrWhiteSpace(DraftQtyError);

    public static PoInvoicePickerRowVm FromDto(PoInvoicePoLinePickerRow row) => new()
    {
        RowKey = PoInvoicePickerLogic.BuildRowKey(row.PoNo, row.PoRelNo, row.Line),
        PoNo = row.PoNo,
        PoRelNo = row.PoRelNo,
        Line = row.Line,
        ICode = row.ICode ?? string.Empty,
        IDesc = row.IDesc,
        PurchaseUom = row.PurchaseUom,
        PoUnitPrice = row.PoUnitPrice,
        OrderedQty = row.OrderedQty,
        RecvQty = row.RecvQty,
        ReturnQty = row.ReturnQty,
        InvoicedQty = row.InvoicedQty,
        InvoiceableQty = row.InvoiceableQty,
        NetReceivedQty = row.NetReceivedQty,
        OneTime = row.OneTime,
        TaxGroup = row.TaxGroup,
        IsInclusive = row.IsInclusive
    };
}

public sealed record PoInvoicePickerMergeResult(
    List<PoInvoicePickerRowVm> Rows,
    bool PagingShifted);

public sealed record PoInvoicePickerStageResult(
    bool Succeeded,
    List<PoInvoice.LineEdit> StagedLines,
    string? ErrorMessage);

public static class PoInvoicePickerLogic
{
    public static string BuildRowKey(string poNo, short poRelNo, short lineNo) =>
        $"{poNo}|{poRelNo}|{lineNo}";

    public static string? ValidateDraftQty(decimal qty, decimal invoiceableQty)
    {
        if (invoiceableQty <= 0m)
        {
            return "No invoiceable quantity available.";
        }

        if (qty <= 0m)
        {
            return "Quantity must be greater than zero.";
        }

        if (PoOrderCalc.RoundQty(qty) != qty)
        {
            return "Quantity supports up to 4 decimal places.";
        }

        if (qty > invoiceableQty)
        {
            return $"Cannot exceed invoiceable ({invoiceableQty:n4}).";
        }

        return null;
    }

    public static PoInvoicePickerMergeResult MergePickerPage(
        IReadOnlyList<PoInvoicePickerRowVm> existingVisibleRows,
        IReadOnlyList<PoInvoicePoLinePickerRow> pageRows,
        IReadOnlySet<string> existingDocumentLineKeys,
        bool append,
        int previousTotalCount,
        int newTotalCount)
    {
        var result = append ? existingVisibleRows.ToList() : new List<PoInvoicePickerRowVm>();
        var knownKeys = result
            .Select(x => x.RowKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var duplicateEncountered = false;
        foreach (var dto in pageRows)
        {
            var key = BuildRowKey(dto.PoNo, dto.PoRelNo, dto.Line);
            if (existingDocumentLineKeys.Contains(key))
            {
                continue;
            }

            if (!knownKeys.Add(key))
            {
                duplicateEncountered = true;
                continue;
            }

            result.Add(PoInvoicePickerRowVm.FromDto(dto));
        }

        var pagingShifted = append && (duplicateEncountered || newTotalCount != previousTotalCount);
        return new PoInvoicePickerMergeResult(result, pagingShifted);
    }

    public static void ApplyLineEditValues(
        PoInvoice.LineEdit line,
        decimal qty,
        decimal unitPrice,
        string? itemGlCode)
    {
        line.Qty = Math.Round(qty, 4, MidpointRounding.AwayFromZero);
        line.UnitPrice = Math.Round(unitPrice, 6, MidpointRounding.AwayFromZero);
        line.ItemGlCode = itemGlCode;
        var amount = Math.Round(line.Qty * line.UnitPrice, 2, MidpointRounding.AwayFromZero);
        line.Amount = amount;
        line.NetAmount = amount;
    }

    /// <summary>
    /// Creates a draft invoice line from a picker row. Untouched default quantities
    /// (<c>draftQty == row.InvoiceableQty</c>) preserve the original <c>AddSelectedPoLines</c>
    /// rounding, while edited quantities (<c>draftQty != row.InvoiceableQty</c>) reuse
    /// <see cref="ApplyLineEditValues"/> for exact parity with the line edit popup.
    /// </summary>
    public static PoInvoice.LineEdit CreateLineEdit(
        PoInvoicePickerRowVm row,
        decimal draftQty,
        bool allowPartialDraftQty)
    {
        var effectiveQty = allowPartialDraftQty ? draftQty : row.InvoiceableQty;
        var line = new PoInvoice.LineEdit
        {
            ClientKey = Guid.NewGuid().ToString("N"),
            ICode = row.ICode,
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
            PoLineNo = row.Line
        };

        if (allowPartialDraftQty && effectiveQty != row.InvoiceableQty)
        {
            ApplyLineEditValues(line, effectiveQty, row.PoUnitPrice, itemGlCode: null);
        }
        else
        {
            var defaultAmount = Math.Round(row.InvoiceableQty * row.PoUnitPrice, 2);
            line.NetAmount = defaultAmount;
            line.Amount = defaultAmount;
        }

        return line;
    }

    public static PoInvoicePickerStageResult StageSelectedLines(
        IReadOnlyList<PoInvoicePickerRowVm> selectedRows,
        IReadOnlyDictionary<string, decimal> draftQtys,
        IReadOnlyList<PoInvoice.LineEdit> existingLines,
        bool allowPartialDraftQty)
    {
        var existingKeys = existingLines
            .Where(x => !string.IsNullOrWhiteSpace(x.PoNo) && x.PoRelNo.HasValue && x.PoLineNo.HasValue)
            .Select(x => BuildRowKey(x.PoNo!, x.PoRelNo!.Value, x.PoLineNo!.Value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var staged = new List<PoInvoice.LineEdit>();
        foreach (var row in selectedRows)
        {
            if (!existingKeys.Add(row.RowKey))
            {
                continue;
            }

            var qty = allowPartialDraftQty && draftQtys.TryGetValue(row.RowKey, out var configured)
                ? configured
                : row.InvoiceableQty;

            if (allowPartialDraftQty)
            {
                var error = ValidateDraftQty(qty, row.InvoiceableQty);
                if (error is not null)
                {
                    return new PoInvoicePickerStageResult(
                        false,
                        [],
                        $"PO {row.PoNo}/{row.PoRelNo} line {row.Line} ({row.ICode}): {error}");
                }
            }

            staged.Add(CreateLineEdit(row, qty, allowPartialDraftQty));
        }

        return new PoInvoicePickerStageResult(true, staged, null);
    }
}
