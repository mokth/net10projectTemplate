using DevExpress.Blazor;
using ErpWeb.Core.EInvoice;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.UI.Components.Common.OperatorError;
using ErpWeb.UI.Components.Pages;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace ErpWeb.UI.Sales.Transactions;

public partial class SaCdn : PageBase, IDisposable
{
    [Parameter] public string Mode { get; set; } = string.Empty;
    [Parameter] public string? DocNo { get; set; }

    [Inject] private ISaCdnService Cdns { get; set; } = default!;
    [Inject] private ISaCustLookupService Lookups { get; set; } = default!;
    [Inject] private ISaSalesRefService SalesRefService { get; set; } = default!;
    [Inject] private ICurrentDateService Dates { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private EntryPostSaveNoticeService PostSaveNotices { get; set; } = default!;

    protected string? StatusMessage;
    protected bool IsLoading = true;
    protected bool IsSubmitting;
    protected bool PopupVisible;
    protected bool ConfirmDiscardVisible;
    protected bool ConfirmCustChangeVisible;
    protected bool ConfirmPostVisible;
    protected bool ConcurrencyVisible;
    protected bool InvoicePickerVisible;
    protected bool InvoicePickerLoading;
    protected bool CandidateLinePickerVisible;
    protected bool CandidateLinePickerLoading;
    protected bool ConfirmSourceChangeVisible;
    protected bool ConfirmRemoveLinesVisible;
    protected bool RemoveAllLinesMode;
    protected string? PopupError;
    protected string? InvoicePickerError;
    protected string? InvoicePickerSearchText;
    protected string? CandidateLinePickerError;
    protected string? CandidateInvoiceWarning;
    protected string? CandidateLineSearchText;
    protected string? SourceChangeConfirmMessage;
    protected ErpOperatorFailureView? OperatorFailure { get; private set; }
    protected bool CanAddPermission;
    protected bool CanEditPermission;
    protected bool CanPostPermission;
    protected bool IsArchived;
    protected string DocNoDisplay = "AUTO";
    protected string StatusDisplay = "NEW";
    protected string StatusBadgeText => IsArchived ? "ARCHIVED" : StatusDisplay;
    protected DateTime DocDate;
    protected string? CustCode;
    protected string? CustName;
    protected string? Prefix;
    protected string Currency = "MYR";
    protected decimal CurrRate = 1m;
    protected bool CurrRateValid;
    protected string? PayCode;
    protected string? TaxGrCode;
    protected string? SalesmanCode;
    protected string? InvNo;
    protected string? DoNo;
    /// <summary>
    /// R9: "Reserved by draft CN(s) …" indicator. Read-only/advisory — the authoritative gate is
    /// still CDN_REMAINING on save and post.
    /// </summary>
    protected string? ReservationIndicator;
    protected bool ReturnStock;
    protected string? RefNo;
    protected string? ExternalDocNo;
    protected string? Dept;
    protected string? ProjId;
    protected string? Remarks;
    protected string? InvName;
    protected string? InvAddress1;
    protected string? InvAddress2;
    protected string? InvAddress3;
    protected string? InvCity;
    protected string? InvState;
    protected string? InvPostalCode;
    protected string? InvCountry;
    protected string? InvTel;
    protected string? InvFax;
    protected decimal GrossAmnt;
    protected decimal Taxes;
    protected decimal TotAmnt;
    protected int ActiveTabIndex;
    protected Dictionary<string, string> ValidationErrors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    protected List<SaCdnInvoicePickerRow> InvoicePickerRows { get; set; } = [];
    protected SaCdnDocument? CandidateInvoiceDraft;
    protected List<SaCdnLineDto> CandidateInvoiceLines { get; set; } = [];
    protected List<SaCdnLineDto> FilteredCandidateLines { get; set; } = [];
    protected IReadOnlyList<object> VisibleSelectedCandidateLines { get; set; } = [];
    protected IReadOnlyList<object> SelectedLines { get; set; } = [];

    private readonly HashSet<int> _selectedCandidateLineNos = [];
    private Func<Task>? _pendingSourceChangeAction;
    private int _invoicePickerSeq;
    private SaCdnLineVm? _editingLine;
    private string? _loadedKey;
    private bool _isDirty;
    private bool _openedFromPostSave;
    private bool _disposed;
    private bool _isApplyingDefaults;
    private string? _pendingCustCode;
    private string? _discountMethod;
    private bool _decPoint;
    private bool? _taxable;
    private byte[] _rowVersion = [];
    private int _customerApplySeq;

    /// <summary>Sequence guard for price resolution; a slow first response must not win over a newer one.</summary>
    private int _priceApplySeq;

    /// <summary>
    /// Non-null when the engine refused to price the line. While it is set the popup Save is blocked,
    /// because the alternative — the legacy <c>?? 0m</c> seed — silently credits the item at RM 0.00.
    /// </summary>
    private string? _priceBlockMessage;

    private SaPriceInfoContext? _priceInfoContext;
    private bool _priceInfoVisible;

    /// <summary>
    /// The discount slots the ENGINE last wrote, so re-resolving never clobbers a manual entry.
    /// </summary>
    private (decimal P1, decimal P2, decimal A1, decimal A2)? _autoDiscountSlots;
    private CancellationTokenSource _cts = new();
    private string _type = "CN";

    protected List<SaCdnLineVm> Lines { get; set; } = [];
    protected List<IvWarehouseLookupRow> Warehouses { get; set; } = [];
    protected List<SaCdnTaxGroupLookupRow> TaxGroups { get; set; } = [];
    protected List<IvCodeLookupRow> PayCodes { get; set; } = [];
    protected List<IvCodeLookupRow> Departments { get; set; } = [];
    protected List<IvCodeLookupRow> Projects { get; set; } = [];
    protected List<IvCodeLookupRow> SalesReps { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Countries { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> States { get; set; } = [];
    protected SaCdnLineVm Popup { get; set; } = new();
    protected bool PopupDiscountIsAmount { get; set; }

    // ── Derived properties ───────────────────────────────────────────────────

    protected bool IsCreditNote => string.Equals(_type, "CN", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// New/Edit always show Source. View shows it only when lineage must be communicated.
    /// </summary>
    protected bool ShowSourceCard =>
        !IsViewMode
        || (IsCreditNote
            ? !string.IsNullOrWhiteSpace(InvNo) || !string.IsNullOrWhiteSpace(DoNo) || ReturnStock
            : !string.IsNullOrWhiteSpace(DoNo));

    protected string MenuCode =>
        IsCreditNote ? MenuCodes.SalesCreditNote : MenuCodes.SalesDebitNote;

    /// <summary>ERP document family for the e-Invoice façade and audit log: CN or DN.</summary>
    protected string DocumentTypeCode =>
        IsCreditNote ? EInvoiceDocumentTypes.CreditNote : EInvoiceDocumentTypes.DebitNote;

    /// <summary>
    /// e-Invoice actions are only offered for a saved, POSTED document with no pending edits. This
    /// is a convenience gate only - <c>SaEInvoiceService</c> re-checks every rule server-side.
    /// </summary>
    protected bool CanUseEInvoice =>
        !IsNewMode
        && !IsArchived
        && !string.IsNullOrWhiteSpace(DocNo)
        && !_isDirty
        && !IsSubmitting
        && string.Equals(StatusDisplay, SaCdnStatuses.Posted, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True while the e-Invoice status is SUBMITTING, SUBMITTED or VALID: the payload must not change
    /// under a submission. <c>SaCdnService</c> rejects the same edits server-side - this flag only stops
    /// the operator from typing changes that would be refused on save.
    /// </summary>
    protected bool EInvoiceLocked { get; private set; }

    /// <summary>
    /// The panel reports the status it just read: the page only needs to re-render and, when the
    /// document is now locked, stop offering structural edits.
    /// </summary>
    private Task OnEInvoiceStateChangedAsync(string? status)
    {
        EInvoiceLocked = EInvoiceStatuses.IsLocked(status);
        return InvokeAsync(StateHasChanged);
    }


    protected string HeroIcon =>
        IsCreditNote ? "fa-solid fa-file-circle-minus" : "fa-solid fa-file-circle-plus";

    protected string ListRoute =>
        IsCreditNote ? "/sales/credit-notes" : "/sales/debit-notes";

    protected string EditRouteFor(string docNo) =>
        IsCreditNote
            ? $"/sales/credit-notes/edit/{Uri.EscapeDataString(docNo)}"
            : $"/sales/debit-notes/edit/{Uri.EscapeDataString(docNo)}";

    protected string ViewRouteFor(string docNo) =>
        IsCreditNote
            ? $"/sales/credit-notes/view/{Uri.EscapeDataString(docNo)}"
            : $"/sales/debit-notes/view/{Uri.EscapeDataString(docNo)}";

    protected string NewRoute =>
        IsCreditNote ? "/sales/credit-notes/new" : "/sales/debit-notes/new";

    protected string NewActionText =>
        IsCreditNote ? "New Credit Note" : "New Debit Note";

    protected string DocumentLabel =>
        IsCreditNote ? "Credit Note" : "Debit Note";

    protected bool IsNewMode => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsEditMode => string.Equals(Mode, "edit", StringComparison.OrdinalIgnoreCase);
    protected bool IsViewMode => !IsNewMode && !IsEditMode;
    protected bool IsCleanEditMode => IsEditMode && !_isDirty && CanEditDocument;
    protected bool CanShowNewAction =>
        !IsSubmitting
        && CanAddPermission
        && (IsCleanEditMode || (IsViewMode && _openedFromPostSave));
    protected bool CanEditDocument =>
        !IsViewMode
        && !EInvoiceLocked
        && !IsArchived
        && (IsNewMode
            ? CanAddPermission
            : IsEditMode
              && CanEditPermission
              && string.Equals(StatusDisplay, SaCdnStatuses.New, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Phase 4: may this user move a line price away from the price the engine resolved? Without it the
    /// price control renders READ-ONLY. The server enforces the same rule.
    /// </summary>
    protected bool CanOverridePrice { get; set; }
    protected bool CanEditAddresses =>
        CanEditDocument
        && string.Equals(StatusDisplay, "NEW", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(CustCode);
    protected bool CanEditFromView =>
        IsViewMode
        && CanEditPermission
        && !EInvoiceLocked
        && !IsArchived
        && string.Equals(StatusDisplay, "NEW", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(DocNo);

    protected string PageHeading =>
        IsNewMode
            ? $"New {(IsCreditNote ? "credit note" : "debit note")}"
            : IsEditMode
                ? $"Edit {(IsCreditNote ? "credit note" : "debit note")}"
                : $"View {(IsCreditNote ? "credit note" : "debit note")}";

    protected string ModeChip => IsNewMode ? "New" : IsEditMode ? "Edit" : "View";
    protected string LineCountLabel => Lines.Count == 1 ? "1 line" : $"{Lines.Count} lines";
    protected bool HasCustomer => !string.IsNullOrWhiteSpace(CustCode);
    protected bool CanMutateLines => CanEditDocument && HasCustomer && CurrRateValid && !IsSubmitting;
    protected bool CanPostCdn =>
        !IsNewMode
        && !IsArchived
        && !EInvoiceLocked
        && !string.IsNullOrWhiteSpace(DocNo)
        && string.Equals(StatusDisplay, SaCdnStatuses.New, StringComparison.OrdinalIgnoreCase)
        && Lines.Count > 0
        && !_isDirty
        && !IsSubmitting
        && CanPostPermission;
    protected bool ShowCdnNextAction =>
        CanPostCdn
        || (!IsNewMode
            && !IsArchived
            && !EInvoiceLocked
            && !string.IsNullOrWhiteSpace(DocNo)
            && string.Equals(StatusDisplay, SaCdnStatuses.New, StringComparison.OrdinalIgnoreCase)
            && CanPostPermission
            && (_isDirty || Lines.Count == 0));
    protected string CdnNextActionText =>
        IsCreditNote ? "POST CREDIT NOTE" : "POST DEBIT NOTE";
    protected string CdnNextActionHint =>
        _isDirty
            ? $"Save changes before posting the {DocumentLabel}."
            : Lines.Count == 0
                ? $"Add at least one line before posting the {DocumentLabel}."
                : IsCreditNote && ReturnStock
                    ? "Post the credit note transaction and return stock; MyInvois submission remains separate."
                    : $"Post the {DocumentLabel.ToLowerInvariant()} transaction; MyInvois submission remains separate.";
    protected bool CdnNextActionEnabled => CanPostCdn;
    protected string PostConfirmHeader =>
        IsCreditNote ? "Post credit note?" : "Post debit note?";
    protected string PostConfirmCopy =>
        IsCreditNote && ReturnStock
            ? $"Post {DocNoDisplay}? Posting will update the Sales/Accounting transaction and return stock to inventory."
            : $"Post {DocNoDisplay}? Posting will update the Sales/Accounting transaction.";
    protected bool TaxGroupRequired => _taxable == true;
    protected bool CanSave =>
        CanEditDocument
        && !IsSubmitting
        && (IsNewMode || _isDirty)
        && Lines.Count > 0
        && HasCustomer
        && CurrRateValid
        && !string.IsNullOrWhiteSpace(SalesmanCode);
    protected string FooterHint
    {
        get
        {
            if (!CanEditDocument)
            {
                return LineCountLabel;
            }

            if (IsCleanEditMode)
            {
                return $"No unsaved changes · {LineCountLabel}";
            }

            if (CanSave)
            {
                return $"{(_isDirty ? "Unsaved changes" : "Ready")} · {LineCountLabel}";
            }

            if (IsSubmitting) return "Saving…";
            if (!HasCustomer) return "Select a customer";
            if (!CurrRateValid) return "Valid FX rate is required";
            if (string.IsNullOrWhiteSpace(SalesmanCode)) return "Salesman is required";
            if (Lines.Count == 0) return "Add at least one line";
            return $"{(_isDirty ? "Unsaved changes" : "Ready")} · {LineCountLabel}";
        }
    }
    protected bool IsEditingLine => _editingLine is not null;
    protected string PopupTitle => IsEditingLine ? "Edit line" : "Add line";
    protected string PopupPrimaryText => IsEditingLine ? "Update item" : "Add item";
    protected bool PopupInclusiveLocked =>
        Lines.Count > 1 || (_editingLine is null && Lines.Count > 0);
    protected SaInvoiceLineCalcState PopupCalc => BuildPopupCalc();
    protected string CandidateInvNo => CandidateInvoiceDraft?.InvNo ?? string.Empty;
    protected string CandidateLinePickerTitle =>
        string.IsNullOrWhiteSpace(CandidateInvNo)
            ? "Select invoice items"
            : $"Select invoice items · {CandidateInvNo}";
    protected int SelectedCandidateCount => _selectedCandidateLineNos.Count;
    protected int SelectedLinesCount => SelectedLines.OfType<SaCdnLineVm>().Count();
    protected int CandidateAlreadyAddedCount => CandidateInvoiceLines.Count(IsCandidateLineAlreadyAdded);
    protected string RemoveLinesConfirmHeader =>
        RemoveAllLinesMode ? "Clear all lines?" : "Remove selected lines?";
    protected string RemoveLinesConfirmCopy =>
        RemoveAllLinesMode
            ? $"Remove all {Lines.Count} line(s) from this {DocumentLabel.ToLowerInvariant()}? Unsaved line entries will be cleared."
            : $"Remove {SelectedLinesCount} selected line(s) from this {DocumentLabel.ToLowerInvariant()}?";
    protected string RemoveLinesConfirmActionText =>
        RemoveAllLinesMode ? "Clear all" : $"Remove ({SelectedLinesCount})";

    protected override Task OnPageInitializedAsync() => Task.CompletedTask;

    protected override async Task OnParametersSetAsync()
    {
        await base.OnParametersSetAsync();
        // The family is part of this page's identity: ONE component answers BOTH the credit-note and the
        // debit-note route, so `new` -> `new` across families must NOT look like the same page.
        var key = $"{ResolveFamily()}:{Mode}:{DocNo}";
        if (string.Equals(_loadedKey, key, StringComparison.Ordinal))
        {
            return;
        }

        _loadedKey = key;
        await LoadAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
    }

    private void ResolveType() => _type = ResolveFamily();

    /// <summary>
    /// The family the URL names. PURE and side-effect free: it is called both BEFORE the reuse-key
    /// comparison (so a credit-note -> debit-note switch is detected) and while loading.
    /// </summary>
    private string ResolveFamily() =>
        Navigation.Uri.Contains("/debit-notes", StringComparison.OrdinalIgnoreCase) ? "DN" : "CN";

    private async Task LoadAsync()
    {
        ResolveType();
        IsLoading = true;
        ErrorMessage = null;
        StatusMessage = null;
        OperatorFailure = null;
        ValidationErrors.Clear();
        ConfirmDiscardVisible = false;
        ConfirmCustChangeVisible = false;
        ConfirmPostVisible = false;
        ConcurrencyVisible = false;
        ConfirmSourceChangeVisible = false;
        ConfirmRemoveLinesVisible = false;
        _pendingSourceChangeAction = null;
        ResetInvoicePickerState();
        SelectedLines = [];
        _isDirty = false;
        _openedFromPostSave = false;
        _pendingCustCode = null;
        PopupVisible = false;

        CanAddPermission = await AccessRights.CanAsync(MenuCode, PermissionCodes.Add);
        CanEditPermission = await AccessRights.CanAsync(MenuCode, PermissionCodes.Edit);
        CanPostPermission = await AccessRights.CanAsync(MenuCode, PermissionCodes.Post);
        // Phase 4: governs what the operator can ATTEMPT; the server enforces what is accepted.
        CanOverridePrice = await AccessRights.CanAsync(MenuCode, PermissionCodes.PriceOverride);
        var lookups = await Cdns.GetLookupsAsync(_type, _cts.Token);
        if (_disposed) return;

        if (lookups.Succeeded)
        {
            Warehouses = lookups.Warehouses.ToList();
            TaxGroups = lookups.TaxGroups.ToList();
            PayCodes = lookups.PayCodes.ToList();
            Departments = lookups.Departments.ToList();
            Projects = lookups.Projects.ToList();
        }

        Countries = await Lookups.ListCountriesForAssignmentAsync(_cts.Token);
        States = await Lookups.ListStatesForAssignmentAsync(_cts.Token);
        // Ungated lookup on purpose: ISaSalesRefService.ListSalesRepsAsync requires the SA_SALES_REP
        // menu ACCESS, so a sales-document user without that menu would get an EMPTY salesman picker
        // and could not see (or keep) the customer's salesman default. Same rule as SaCustEntry.
        SalesReps = (await Lookups.ListSalesRepsForAssignmentAsync(_cts.Token)).ToList();

        if (_disposed) return;

        if (IsNewMode)
        {
            ResetNewDocument();
            if (!CanAddPermission)
            {
                ErrorMessage = "You do not have permission to create this document.";
            }

            IsLoading = false;
            return;
        }

        var result = await Cdns.GetAsync(DocNo ?? string.Empty, _cts.Token);
        if (_disposed) return;

        if (!result.Succeeded || result.Document is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Document was not found.";
            if (result.ErrorKind == SaCdnErrorKind.NotFound)
            {
                Navigation.NavigateTo(ListRoute);
            }

            IsLoading = false;
            return;
        }

        var priorType = _type;
        ApplyDocument(result.Document);
        if (!string.Equals(priorType, _type, StringComparison.OrdinalIgnoreCase))
        {
            CanAddPermission = await AccessRights.CanAsync(MenuCode, PermissionCodes.Add);
            CanEditPermission = await AccessRights.CanAsync(MenuCode, PermissionCodes.Edit);
            CanPostPermission = await AccessRights.CanAsync(MenuCode, PermissionCodes.Post);
            CanOverridePrice = await AccessRights.CanAsync(MenuCode, PermissionCodes.PriceOverride);
            if (_disposed) return;
        }

        if (IsEditMode)
        {
            if (IsArchived)
            {
                ErrorMessage = "This document has been archived and cannot be edited. Showing read-only view.";
            }
            else if (!string.Equals(StatusDisplay, SaCdnStatuses.New, StringComparison.OrdinalIgnoreCase))
            {
                ErrorMessage = "Only NEW documents can be edited. Showing read-only view.";
            }
            else if (!CanEditPermission)
            {
                ErrorMessage = "You do not have permission to edit this document. Showing read-only view.";
            }
        }

        await ApplyCustomerDefaultsAsync(result.Document.CustCode, addressApply: false, seq: _customerApplySeq);
        RecalcDocument();
        await RefreshReservationIndicatorAsync();
        if (PostSaveNotices.TryConsume(Navigation, out var savedNotice))
        {
            StatusMessage = savedNotice;
            _openedFromPostSave = true;
        }
        IsLoading = false;
    }

    private void ResetNewDocument()
    {
        DocNo = null;
        DocNoDisplay = "AUTO";
        StatusDisplay = "NEW";
        IsArchived = false;
        EInvoiceLocked = false;
        DocDate = Dates.Today.Date;
        CustCode = null;
        CustName = null;
        Prefix = null;
        Currency = "MYR";
        CurrRate = 1m;
        CurrRateValid = false;
        PayCode = null;
        TaxGrCode = null;
        SalesmanCode = null;
        InvNo = null;
        DoNo = null;
        ReservationIndicator = null;
        ReturnStock = false;
        RefNo = null;
        ExternalDocNo = null;
        Dept = null;
        ProjId = null;
        Remarks = null;
        ClearAddresses();
        Lines = [];
        SelectedLines = [];
        GrossAmnt = 0;
        Taxes = 0;
        TotAmnt = 0;
        _rowVersion = [];
        _discountMethod = null;
        _decPoint = false;
        _taxable = null;
    }

    private void ClearAddresses()
    {
        InvName = InvAddress1 = InvAddress2 = InvAddress3 = null;
        InvCity = InvState = InvPostalCode = InvCountry = InvTel = InvFax = null;
    }

    private void WipeAllCustomerDependentFields()
    {
        CustName = null;
        Prefix = null;
        Currency = "MYR";
        CurrRate = 1m;
        CurrRateValid = false;
        PayCode = null;
        TaxGrCode = null;
        SalesmanCode = null;
        Remarks = null;
        ClearAddresses();
        _taxable = null;
        _discountMethod = null;
        _decPoint = false;
    }

    private static string NormCustCode(string? custCode) => (custCode ?? string.Empty).Trim();

    private void ApplyDocument(SaCdnDocument doc)
    {
        DocNo = doc.DocNo;
        DocNoDisplay = doc.DocNo;
        DocDate = doc.DocDate;
        StatusDisplay = doc.Status;
        IsArchived = doc.IsArchived;
        EInvoiceLocked = false;
        _type = doc.Type;
        CustCode = doc.CustCode;
        CustName = doc.CustName;
        Prefix = doc.Prefix;
        Currency = doc.Currency ?? "MYR";
        CurrRate = doc.CurrRate;
        CurrRateValid = doc.CurrRate > 0m;
        PayCode = doc.PayCode;
        TaxGrCode = doc.TaxGrCode;
        SalesmanCode = doc.SalesmanCode;
        InvNo = doc.InvNo;
        DoNo = doc.DoNo;
        ReservationIndicator = null;
        ReturnStock = doc.ReturnStock;
        RefNo = doc.RefNo;
        ExternalDocNo = doc.ExternalDocNo;
        Dept = doc.Dept;
        ProjId = doc.ProjId;
        Remarks = doc.Remarks;
        InvName = doc.CustName;
        InvAddress1 = doc.InvAddress1;
        InvAddress2 = doc.InvAddress2;
        InvAddress3 = doc.InvAddress3;
        InvCity = doc.InvCity;
        InvState = doc.InvState;
        InvPostalCode = doc.InvPostalCode;
        InvCountry = doc.InvCountry;
        InvTel = doc.InvTel;
        InvFax = doc.InvFax;
        GrossAmnt = doc.GrossAmnt;
        Taxes = doc.Taxes;
        TotAmnt = doc.TotAmnt;
        _rowVersion = doc.RowVersion;
        Lines = doc.Lines.Select(SaCdnLineVm.FromDto).ToList();
        SelectedLines = [];
    }

    /// <summary>R9: refresh the draft-CN reservation indicator for the linked invoice.</summary>
    protected async Task OnInvNoChangedAsync()
    {
        MarkDirty();
        await RefreshReservationIndicatorAsync();
    }

    private async Task RefreshReservationIndicatorAsync()
    {
        ReservationIndicator = null;
        var no = (InvNo ?? string.Empty).Trim();
        if (!IsCreditNote || no.Length == 0)
        {
            return;
        }

        try
        {
            var result = await Cdns.GetInvoiceReservationsAsync(no, IsNewMode ? null : DocNo, _cts.Token);
            if (!result.Succeeded || result.Reservations is not { } summary || !summary.HasDraftReservation)
            {
                return;
            }

            ReservationIndicator = $"{summary.DraftIndicator} Remaining {summary.Remaining:n2}.";
        }
        catch (OperationCanceledException)
        {
            // navigation / re-entry — the indicator is advisory only.
        }
    }

    private async Task ApplyCustomerDefaultsAsync(string? custCode, bool addressApply, int seq)
    {
        var code = NormCustCode(custCode);
        if (string.IsNullOrEmpty(code))
        {
            if (addressApply)
            {
                WipeAllCustomerDependentFields();
            }

            return;
        }

        var result = await Cdns.GetCustomerDefaultsAsync(code, DocDate, _cts.Token);
        if (seq != _customerApplySeq || _disposed) return;

        if (!result.Succeeded || result.CustomerDefaults is null)
        {
            if (addressApply)
            {
                ErrorMessage = result.ErrorMessage ?? "Unable to load customer defaults.";
            }

            return;
        }

        var d = result.CustomerDefaults;
        _taxable = d.Taxable;
        _discountMethod = d.DiscountMethod ?? _discountMethod;
        _decPoint = d.DecPoint == true;

        if (!addressApply) return;
        if (seq != _customerApplySeq) return;

        ApplyDefaults(d);
        Remarks = null;
    }

    protected Task OnCustomerSelectedAsync(SaCustomerLookupRow row) =>
        OnCustCodeChanged(row.CustCode);

    protected Task OnCustomerClearedAsync() => OnCustCodeChanged(null);

    protected async Task OnCustCodeChanged(string? value)
    {
        if (_isApplyingDefaults || _disposed || !CanEditDocument) return;

        var next = NormCustCode(value);
        next = string.IsNullOrEmpty(next) ? null : next;
        if (string.Equals(CustCode, next, StringComparison.OrdinalIgnoreCase)) return;

        // A loaded document must never be destroyed by a phantom blank: when the combo cannot resolve the
        // document's customer it raises ValueChanged(null) with no operator action, and the legacy
        // "clearing the customer wipes the document" path would silently blank the address/Tel/Fax block
        // on screen (the row keeps the values, but the next save would persist the blanks). Only a NEW
        // document keeps the silent wipe; a saved document is left untouched.
        if (next is null && !IsNewMode) return;

        if (Lines.Count > 0 && next is not null)
        {
            _pendingCustCode = next;
            ConfirmCustChangeVisible = true;
            return;
        }

        if (Lines.Count > 0 && next is null)
        {
            Lines.Clear();
            SelectedLines = [];
        }

        ResetInvoicePickerState();
        await ApplyCustomerAsync(next);
        RecalcDocument();
    }

    protected async Task ConfirmCustChangeAsync()
    {
        ConfirmCustChangeVisible = false;
        var next = _pendingCustCode;
        _pendingCustCode = null;
        Lines.Clear();
        SelectedLines = [];
        ResetInvoicePickerState();
        await ApplyCustomerAsync(next);
        RecalcDocument();
        MarkDirty();
    }

    protected void CancelCustChange()
    {
        ConfirmCustChangeVisible = false;
        _pendingCustCode = null;
    }

    private async Task ApplyCustomerAsync(string? custCode)
    {
        var next = string.IsNullOrEmpty(NormCustCode(custCode)) ? null : NormCustCode(custCode);
        var seq = Interlocked.Increment(ref _customerApplySeq);
        CustCode = next;
        _isApplyingDefaults = true;
        try
        {
            if (next is null)
            {
                WipeAllCustomerDependentFields();
                MarkDirty();
                return;
            }

            await ApplyCustomerDefaultsAsync(next, addressApply: true, seq: seq);
            MarkDirty();
        }
        finally
        {
            _isApplyingDefaults = false;
        }
    }

    private void ApplyDefaults(SaCdnCustomerDefaults d)
    {
        CustCode = d.CustCode;
        CustName = d.CustName;
        Prefix = null;
        Currency = d.Currency ?? "MYR";
        CurrRate = d.CurrRate;
        CurrRateValid = d.CurrRateValid;
        PayCode = d.PayCode;
        // A taxable customer must always end up with a usable header tax group: when the customer has no
        // tax group configured, fall back to the first record of the (TaxGrCode-ordered) dropdown.
        TaxGrCode = string.IsNullOrWhiteSpace(d.TaxGrCode)
            ? TaxGroups.FirstOrDefault()?.TaxGrCode
            : d.TaxGrCode;
        SalesmanCode = d.SalesmanCode;
        _taxable = d.Taxable;
        _discountMethod = d.DiscountMethod;
        _decPoint = d.DecPoint == true;

        InvAddress1 = d.InvAddress1;
        InvAddress2 = d.InvAddress2;
        InvAddress3 = d.InvAddress3;
        InvCity = d.InvCity;
        InvState = d.InvState;
        InvPostalCode = d.InvPostalCode;
        InvCountry = d.InvCountry;
        InvTel = d.InvTel;
        InvFax = d.InvFax;

        // InvName comes from InvName field on customer defaults
        InvName = d.InvName;
    }

    protected async Task OnDocDateChanged(DateTime newDate)
    {
        if (!CanEditDocument) return;

        DocDate = newDate.Date;
        await RefreshFxAsync();
        MarkDirty();
        RecalcDocument();
    }

    private async Task RefreshFxAsync()
    {
        if (string.IsNullOrWhiteSpace(Currency))
        {
            CurrRateValid = false;
            return;
        }

        var result = await Cdns.ResolveCurrencyRateAsync(Currency, DocDate, _cts.Token);
        if (_disposed) return;

        if (!result.Succeeded)
        {
            CurrRateValid = false;
            CurrRate = 0m;
            return;
        }

        CurrRate = result.CurrRate;
        CurrRateValid = result.CurrRateValid;
    }

    protected void OnHeaderFieldChanged()
    {
        MarkDirty();
        RecalcDocument();
    }

    protected Task OnTaxGrCodeChanged(string? value)
    {
        TaxGrCode = value;
        OnHeaderFieldChanged();
        return Task.CompletedTask;
    }

    protected Task OnPayCodeChanged(string? value)
    {
        PayCode = value;
        OnHeaderFieldChanged();
        return Task.CompletedTask;
    }

    protected void OnNewLineClick()
    {
        if (!CanMutateLines) return;

        _editingLine = null;
        Interlocked.Increment(ref _priceApplySeq);
        Popup = new SaCdnLineVm
        {
            // Left unset on purpose: the selected item's IvStockMaster.DefWarehouse must win, with the
            // first active warehouse as the fallback (applied in OnPopupItemSelectedAsync).
            FrWarehouse = null,
            IStatus = IsCreditNote && ReturnStock ? IvItemStatuses.Active : null,
            IsInclusive = Lines.FirstOrDefault()?.IsInclusive ?? false
        };
        PopupDiscountIsAmount = false;
        PopupError = null;
        _priceBlockMessage = null;
        _autoDiscountSlots = null;
        PopupVisible = true;
    }

    protected void EditLine(SaCdnLineVm line)
    {
        if (!CanMutateLines) return;

        _editingLine = line;
        Interlocked.Increment(ref _priceApplySeq);
        Popup = line.Clone();
        if (IsCreditNote && ReturnStock && Popup.StockControl && string.IsNullOrWhiteSpace(Popup.IStatus))
        {
            Popup.IStatus = IvItemStatuses.Active;
        }

        // Phase 4: as SaSo — adopt the loaded price as the override baseline when no engine price was ever
        // recorded, so a manual change on a reopened line is still governed. `??=` preserves a real
        // prior engine price when one exists.
        Popup.OriginalUnitPrice ??= line.UnitPrice;
        PopupDiscountIsAmount = Popup.ItemDiscAmount != 0m;
        PopupError = null;
        _priceBlockMessage = null;

        // Re-opening a draft line deliberately does NOT re-price it: the price is re-resolved only when
        // a pricing input actually changes, so editing an unrelated field can never silently move the
        // line to today's price. The stored slots become the baseline for that later comparison.
        _autoDiscountSlots = (Popup.ItemDiscount, Popup.ItemDiscount2, Popup.ItemDiscAmount, 0m);
        PopupVisible = true;
    }

    protected void RemoveLine(SaCdnLineVm line)
    {
        if (!CanMutateLines) return;

        Lines.Remove(line);
        if (SelectedLines.Count > 0)
        {
            SelectedLines = SelectedLines.OfType<SaCdnLineVm>().Where(x => !ReferenceEquals(x, line)).Cast<object>().ToList();
        }
        Renumber();
        RecalcDocument();
        MarkDirty();
    }

    protected void OnSelectedLinesChanged(IReadOnlyList<object> selected)
    {
        SelectedLines = selected.OfType<SaCdnLineVm>().Cast<object>().ToList();
    }

    protected void RequestRemoveSelectedLines()
    {
        if (!CanMutateLines || SelectedLinesCount == 0) return;

        RemoveAllLinesMode = false;
        ConfirmRemoveLinesVisible = true;
    }

    protected void RequestClearAllLines()
    {
        if (!CanMutateLines || Lines.Count == 0) return;

        RemoveAllLinesMode = true;
        ConfirmRemoveLinesVisible = true;
    }

    protected void CancelRemoveLines()
    {
        ConfirmRemoveLinesVisible = false;
    }

    protected void ConfirmRemoveLines()
    {
        ConfirmRemoveLinesVisible = false;
        if (!CanMutateLines || Lines.Count == 0) return;

        if (RemoveAllLinesMode)
        {
            Lines.Clear();
        }
        else
        {
            var toRemove = SelectedLines.OfType<SaCdnLineVm>().ToHashSet();
            if (toRemove.Count == 0) return;
            Lines.RemoveAll(toRemove.Contains);
        }

        SelectedLines = [];
        Renumber();
        RecalcDocument();
        MarkDirty();
    }

    protected Task OnPopupItemClearedAsync()
    {
        Interlocked.Increment(ref _priceApplySeq);
        Popup.ICode = string.Empty;
        Popup.IDesc = null;
        Popup.ItemGlCode = null;
        Popup.Classification = null;
        Popup.UnitPrice = 0m;
        Popup.OriginalUnitPrice = null;
        Popup.OverrideReason = null;
        Popup.PricingSource = null;
        Popup.PricingRef = null;
        _priceBlockMessage = null;
        return Task.CompletedTask;
    }

    protected async Task OnPopupItemSelectedAsync(IvStockMasterLookupRow item)
    {
        ArgumentNullException.ThrowIfNull(item);

        Popup.ICode = item.ICode;
        Popup.IDesc = item.IDesc;
        Popup.StdUom = item.StdUom;
        Popup.SellingUom = item.SellingUom;
        Popup.StockControl = item.StockControl;
        Popup.LotControl = item.LotControl;
        Popup.ItemGlCode = item.SellingGlCode;
        Popup.Classification = item.Classification;
        if (!string.IsNullOrWhiteSpace(item.TaxGroup)
            && TaxGroups.Any(x => string.Equals(x.TaxGrCode, item.TaxGroup, StringComparison.OrdinalIgnoreCase)))
        {
            Popup.TaxGrCode = item.TaxGroup;
        }

        // The item's own default warehouse always wins on an item change; the first active warehouse is
        // only a fallback, so a stock-controlled line without a DefWarehouse can still be saved.
        Popup.FrWarehouse = item.DefWarehouse ?? Warehouses.FirstOrDefault()?.WarehouseCode;
        if (IsCreditNote && ReturnStock && item.StockControl && string.IsNullOrWhiteSpace(Popup.IStatus))
        {
            Popup.IStatus = IvItemStatuses.Active;
        }

        // A new item means new discount rules.
        _autoDiscountSlots = null;
        Popup.ItemDiscount = Popup.ItemDiscount2 = Popup.ItemDiscount3 = 0m;
        Popup.ItemDiscount4 = Popup.ItemDiscount5 = Popup.ItemDiscount6 = 0m;
        Popup.ItemDiscAmount = 0m;
        PopupDiscountIsAmount = false;

        // UnitPrice is deliberately NOT seeded from item.SellingPrice: the server engine decides it,
        // and a missing price must BLOCK rather than become RM 0.00.
        await ResolvePopupPriceAsync(assignDiscountSlots: true);
    }

    protected async Task OnPopupQuantityChangedAsync(decimal qty)
    {
        Popup.Qty = qty;
        await ResolvePopupPriceOnQtyTaxOrBasisAsync(assignDiscountSlots: true);
    }

    /// <summary>
    /// Toggling the basis changes the STORED price, so the price is re-resolved. The discount slots are
    /// left untouched: the document engine recomputes the effective discount from the slots anyway.
    /// Source-inherited and already-saved lines keep UnitPrice; RecalcDocument still updates amounts.
    /// </summary>
    protected async Task OnPopupBasisChangedAsync(bool inclusive)
    {
        Popup.IsInclusive = inclusive;
        await ResolvePopupPriceOnQtyTaxOrBasisAsync(assignDiscountSlots: false);
    }

    protected async Task OnPopupTaxChangedAsync(string? taxGrCode)
    {
        Popup.TaxGrCode = taxGrCode;
        await ResolvePopupPriceOnQtyTaxOrBasisAsync(assignDiscountSlots: false);
    }

    /// <summary>
    /// Quantity, tax group, and tax basis are not live-price triggers for invoice-copied,
    /// already-saved, or manually overridden lines. Item-code change still resolves.
    /// </summary>
    private async Task ResolvePopupPriceOnQtyTaxOrBasisAsync(bool assignDiscountSlots)
    {
        if (!SaLinePricingTrigger.AllowLiveResolve(
                isEditingExistingLine: _editingLine is not null,
                hasInheritedSource: SaLinePricingTrigger.HasInheritedSource(InvNo, Popup.SourceInvLine),
                isManualOverride: IsPriceOverridden()))
        {
            Interlocked.Increment(ref _priceApplySeq);
            return;
        }

        await ResolvePopupPriceAsync(assignDiscountSlots);
    }

    /// <summary>
    /// The single call site for line pricing. Stages 1-3 run server-side; stage 4 stays in
    /// RecalcDocument. Every trigger funnels through here, with a sequence guard so a slow first
    /// response cannot overwrite a newer one.
    /// </summary>
    private async Task ResolvePopupPriceAsync(bool assignDiscountSlots)
    {
        if (string.IsNullOrWhiteSpace(Popup.ICode) || string.IsNullOrWhiteSpace(CustCode))
        {
            return;
        }

        var seq = Interlocked.Increment(ref _priceApplySeq);

        var result = await SalesRefService.ResolveLinePricingAsync(
            new SaLinePricingRequest
            {
                CustCode = CustCode!,
                ICode = Popup.ICode,
                UOM = SaLinePricingTrigger.CommercialUom(Popup.SellingUom, Popup.StdUom),
                Qty = Popup.Qty,
                DocDate = DocDate,
                DocumentCurrency = Currency,
                IClass = Popup.Classification,
                TaxPercent = ResolveTaxPercent(Popup.TaxGrCode),
                IsInclusive = Popup.IsInclusive,
                DiscountMethod = _discountMethod
            },
            _cts.Token);

        if (seq != _priceApplySeq || _disposed)
        {
            return;
        }

        if (!result.Succeeded || result.Data is null)
        {
            // A blocked line must not keep a stale provenance from an earlier successful resolve, and
            // it must not keep a stale override baseline either - there is nothing left to compare to.
            Popup.PricingSource = null;
            Popup.PricingRef = null;
            Popup.OriginalUnitPrice = null;
            Popup.OverrideReason = null;
            _priceBlockMessage = result.Message ?? "No price could be resolved for this line.";
            PopupError = _priceBlockMessage;
            return;
        }

        var priced = result.Data;

        Popup.UnitPrice = priced.UnitPrice;
        // Phase 4: a fresh resolution REBASES the override - the engine has just produced an
        // authoritative price, so an override against the previous one is meaningless.
        Popup.OriginalUnitPrice = priced.UnitPrice;
        Popup.OverrideReason = null;
        Popup.PricingSource = priced.PricingSourceToken;
        Popup.PricingRef = priced.PricingRef;

        if (assignDiscountSlots && DiscountSlotsAreUntouched())
        {
            Popup.ItemDiscount = priced.ItemDiscount;
            Popup.ItemDiscount2 = priced.ItemDiscount2;
            Popup.ItemDiscAmount = priced.ItemDiscAmount;
            PopupDiscountIsAmount = priced.ItemDiscAmount != 0m;
            _autoDiscountSlots = (priced.ItemDiscount, priced.ItemDiscount2, priced.ItemDiscAmount, priced.ItemDiscAmount1);
        }

        if (!string.IsNullOrWhiteSpace(_priceBlockMessage) && PopupError == _priceBlockMessage)
        {
            PopupError = null;
        }

        _priceBlockMessage = null;
    }

    /// <summary>
    /// Phase 4: has the operator moved the price away from what the engine resolved? A line with no
    /// recorded engine price is NOT an override - there is nothing to compare against.
    /// </summary>
    private bool IsPriceOverridden() =>
        Popup.OriginalUnitPrice is { } resolved && resolved != Popup.UnitPrice;

    /// <summary>True when the discount fields still hold exactly what the engine last assigned.</summary>
    private bool DiscountSlotsAreUntouched() =>
        _autoDiscountSlots is not { } last
        || (Popup.ItemDiscount == last.P1
            && Popup.ItemDiscount2 == last.P2
            && Popup.ItemDiscAmount == last.A1
            && last.A2 == 0m);

    protected void OnPopupDiscountModeChanged(bool amountMode)
    {
        PopupDiscountIsAmount = amountMode;
        if (amountMode)
        {
            Popup.ItemDiscount = Popup.ItemDiscount2 = Popup.ItemDiscount3 = 0m;
            Popup.ItemDiscount4 = Popup.ItemDiscount5 = Popup.ItemDiscount6 = 0m;
        }
        else
        {
            Popup.ItemDiscAmount = 0m;
        }
    }

    protected void OnPopupSave()
    {
        if (string.IsNullOrWhiteSpace(Popup.ICode))
        {
            PopupError = "Item is required.";
            return;
        }

        if (Popup.Qty <= 0m)
        {
            PopupError = "Quantity must be greater than zero.";
            return;
        }

        if (string.IsNullOrWhiteSpace(Popup.ItemGlCode))
        {
            PopupError = "GL code is required.";
            return;
        }

        if (IsCreditNote && ReturnStock && Popup.StockControl && string.IsNullOrWhiteSpace(Popup.FrWarehouse))
        {
            PopupError = "Warehouse is required for stock return.";
            return;
        }

        if (IsCreditNote && ReturnStock && Popup.StockControl && string.IsNullOrWhiteSpace(Popup.IStatus))
        {
            PopupError = "Item status is required for stock return.";
            return;
        }

        if (IsCreditNote && ReturnStock && Popup.StockControl && Popup.LotControl && string.IsNullOrWhiteSpace(Popup.LotNo))
        {
            PopupError = "Lot number is required for lot-controlled stock return.";
            return;
        }

        // The engine refused to price this line. Saving it would persist a price the pricing rules
        // never produced (the legacy defect was RM 0.00).
        if (!string.IsNullOrWhiteSpace(_priceBlockMessage))
        {
            PopupError = _priceBlockMessage;
            return;
        }

        // Phase 4: a price moved away from the resolved one is an override and needs a reason. Checked
        // here for a clear message; the SERVER enforces the same rule AND the permission.
        if (IsPriceOverridden() && string.IsNullOrWhiteSpace(Popup.OverrideReason))
        {
            PopupError = SaPriceOverridePolicy.ReasonRequiredMessage;
            return;
        }

        if (Lines.Count > 0)
        {
            var expected = _editingLine?.IsInclusive ?? Lines[0].IsInclusive;
            if (Popup.IsInclusive != expected)
            {
                PopupError = "All lines must use the same tax type (inclusive or exclusive).";
                return;
            }
        }

        if (_editingLine is null)
        {
            Lines.Add(Popup.Clone());
        }
        else
        {
            var idx = Lines.IndexOf(_editingLine);
            if (idx >= 0)
            {
                Lines[idx] = Popup.Clone();
            }
        }

        Renumber();
        RecalcDocument();
        MarkDirty();
        PopupVisible = false;
    }

    protected async Task OnSaveAsync()
    {
        if (!CanSave) return;

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        OperatorFailure = null;
        ValidationErrors.Clear();
        try
        {
            var request = ToRequest();
            var result = IsNewMode
                ? await Cdns.SaveNewAsync(request, _cts.Token)
                : await Cdns.UpdateAsync(DocNo!, request, _cts.Token);
            if (_disposed) return;

            if (!HandleOperationResult(result, stayOnPage: true)) return;

            _isDirty = false;
            var savedDocNo = result.Document?.DocNo ?? result.DocNo ?? DocNo;
            var docLabel = IsCreditNote ? "Credit note" : "Debit note";
            var savedMessage = string.IsNullOrWhiteSpace(savedDocNo)
                ? $"{docLabel} saved."
                : $"{docLabel} {savedDocNo} saved.";

            if (IsNewMode)
            {
                if (string.IsNullOrWhiteSpace(savedDocNo))
                {
                    ErrorMessage = $"{docLabel} saved, but its document number was not returned. Reload the list to continue.";
                    return;
                }

                var targetRoute = CanEditPermission ? EditRouteFor(savedDocNo) : ViewRouteFor(savedDocNo);
                PostSaveNotices.Set(targetRoute, savedMessage);
                Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(Navigation.Uri, targetRoute));
                return;
            }

            if (result.Document is not null)
            {
                ApplyDocument(result.Document);
                RecalcDocument();
            }

            StatusMessage = savedMessage;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected Task OnCancelAsync()
    {
        if (_isDirty)
        {
            ConfirmDiscardVisible = true;
            return Task.CompletedTask;
        }

        DocumentReturnNavigation.NavigateBack(Navigation, ListRoute);
        return Task.CompletedTask;
    }

    protected void OnNewCdn()
    {
        if (!CanShowNewAction)
        {
            return;
        }

        Navigation.NavigateTo(NewRoute);
    }

    protected void OnClose() => DocumentReturnNavigation.NavigateBack(Navigation, ListRoute);

    protected void OnCdnNextAction()
    {
        if (CanPostCdn)
        {
            ConfirmPostVisible = true;
        }
        else if (_isDirty && CanPostPermission)
        {
            StatusMessage = $"Save changes before posting the {DocumentLabel}.";
        }
    }

    protected void CancelPost() => ConfirmPostVisible = false;

    protected async Task ConfirmPostAsync()
    {
        ConfirmPostVisible = false;
        if (!CanPostCdn || string.IsNullOrWhiteSpace(DocNo))
        {
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        OperatorFailure = null;
        ValidationErrors.Clear();
        try
        {
            var result = await Cdns.PostAsync(
            [
                new SaCdnKeyedRequest
                {
                    DocNo = DocNo,
                    RowVersion = _rowVersion
                }
            ], _cts.Token);
            if (_disposed)
            {
                return;
            }

            if (!result.Succeeded)
            {
                HandlePostFailure(result);
                return;
            }

            if (IsViewMode)
            {
                var reload = await Cdns.GetAsync(DocNo, _cts.Token);
                if (_disposed)
                {
                    return;
                }

                if (reload.Succeeded && reload.Document is not null)
                {
                    ApplyDocument(reload.Document);
                    await ApplyCustomerDefaultsAsync(reload.Document.CustCode, addressApply: false, seq: _customerApplySeq);
                    RecalcDocument();
                    await RefreshReservationIndicatorAsync();
                }

                _isDirty = false;
                StatusMessage = $"{DocumentLabel} {DocNo} posted.";
                return;
            }

            Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(Navigation.Uri, ViewRouteFor(DocNo)));
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected void OnEditFromView() => Navigation.NavigateTo(EditRouteFor(DocNo!));

    protected void ConfirmDiscardAsync()
    {
        ConfirmDiscardVisible = false;
        _isDirty = false;
        DocumentReturnNavigation.NavigateBack(Navigation, ListRoute);
    }

    protected async Task ReloadLatestAsync()
    {
        ConcurrencyVisible = false;
        OperatorFailure = null;
        if (IsNewMode || string.IsNullOrWhiteSpace(DocNo)) return;

        var result = await Cdns.GetAsync(DocNo, _cts.Token);
        if (_disposed) return;

        if (!result.Succeeded || result.Document is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Unable to reload document.";
            return;
        }

        ApplyDocument(result.Document);
        await ApplyCustomerDefaultsAsync(result.Document.CustCode, addressApply: false, seq: _customerApplySeq);
        RecalcDocument();
        await RefreshReservationIndicatorAsync();
        _isDirty = false;
        ValidationErrors.Clear();
        StatusMessage = "Loaded latest version.";
    }

    // ── Invoice & line picker ─────────────────────────────────────────────────

    protected Task OpenAddFromInvoiceAsync()
    {
        if (!IsCreditNote || !CanMutateLines) return Task.CompletedTask;

        var existingInvNo = (InvNo ?? string.Empty).Trim();
        return existingInvNo.Length > 0
            ? OpenCandidateLinePickerForInvoiceAsync(existingInvNo)
            : OpenInvoicePickerAsync();
    }

    protected async Task OpenInvoicePickerAsync()
    {
        if (!IsCreditNote || !HasCustomer || IsSubmitting) return;

        CandidateLinePickerVisible = false;
        CandidateLinePickerLoading = false;
        InvoicePickerVisible = true;
        InvoicePickerError = null;
        await LoadInvoicePickerAsync();
    }

    protected void OnInvoicePickerSearchTextChanged(string? value)
    {
        InvoicePickerSearchText = value;
    }

    protected Task SearchInvoicePickerAsync() => LoadInvoicePickerAsync();

    private async Task LoadInvoicePickerAsync()
    {
        if (!IsCreditNote || !HasCustomer) return;

        var seq = Interlocked.Increment(ref _invoicePickerSeq);
        InvoicePickerLoading = true;
        InvoicePickerError = null;
        try
        {
            var result = await Cdns.SearchPostedInvoicesAsync(CustCode, InvoicePickerSearchText, _cts.Token);
            if (seq != _invoicePickerSeq || _disposed) return;

            if (!result.Succeeded)
            {
                InvoicePickerError = result.ErrorMessage ?? "Unable to load invoices.";
                InvoicePickerRows = [];
                return;
            }

            InvoicePickerRows = result.InvoicePickerRows.ToList();
        }
        finally
        {
            if (seq == _invoicePickerSeq)
            {
                InvoicePickerLoading = false;
            }
        }
    }

    protected void CloseInvoicePicker()
    {
        Interlocked.Increment(ref _invoicePickerSeq);
        InvoicePickerVisible = false;
        InvoicePickerLoading = false;
        InvoicePickerError = null;
    }

    protected void OnInvoicePickerVisibleChanged(bool visible)
    {
        if (!visible)
        {
            CloseInvoicePicker();
            return;
        }

        InvoicePickerVisible = true;
    }

    protected async Task OnInvoiceRowDoubleClick(GridRowClickEventArgs args)
    {
        if (args.Grid.GetDataItem(args.VisibleIndex) is SaCdnInvoicePickerRow row)
        {
            await OpenCandidateLinePickerForInvoiceAsync(row.InvNo);
        }
    }

    protected Task UseInvoiceReferenceOnlyAsync(SaCdnInvoicePickerRow row)
    {
        if (row is null || !IsCreditNote || !CanEditDocument || IsSubmitting) return Task.CompletedTask;

        var sameSource = IsSameInvoiceAsCurrent(row.InvNo);
        var hasLinkedLines = Lines.Any(x => x.SourceInvLine is not null);
        if (!sameSource && hasLinkedLines)
        {
            return AskSourceChangeConfirmAsync(
                $"Link invoice {row.InvNo} as reference only? Existing lines will remain, and their previous invoice-line links will be cleared.",
                () => ApplyInvoiceReferenceOnlyAsync(row.InvNo, clearSourceLinks: true));
        }

        return ApplyInvoiceReferenceOnlyAsync(row.InvNo, clearSourceLinks: false);
    }

    private async Task ApplyInvoiceReferenceOnlyAsync(string invNo, bool clearSourceLinks)
    {
        CloseInvoicePicker();
        InvNo = invNo;
        if (clearSourceLinks)
        {
            foreach (var line in Lines)
            {
                line.SourceInvLine = null;
            }
        }

        await RefreshReservationIndicatorAsync();
        MarkDirty();
        StatusMessage = $"Linked invoice {invNo} as reference without copying lines.";
    }

    protected async Task OpenCandidateLinePickerForInvoiceAsync(string invNo)
    {
        if (!IsCreditNote || !HasCustomer || IsSubmitting) return;

        var trimmed = (invNo ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            await OpenInvoicePickerAsync();
            return;
        }

        var seq = Interlocked.Increment(ref _invoicePickerSeq);
        InvoicePickerVisible = false;
        InvoicePickerLoading = false;
        CandidateLinePickerVisible = true;
        CandidateLinePickerLoading = true;
        CandidateLinePickerError = null;
        CandidateInvoiceWarning = null;
        CandidateLineSearchText = null;
        CandidateInvoiceDraft = null;
        CandidateInvoiceLines = [];
        FilteredCandidateLines = [];
        _selectedCandidateLineNos.Clear();
        VisibleSelectedCandidateLines = [];
        try
        {
            var result = await Cdns.CopyFromInvoiceAsync(trimmed, _cts.Token);
            if (seq != _invoicePickerSeq || _disposed) return;

            if (!result.Succeeded || result.Document is null)
            {
                CandidateLinePickerError = result.ErrorMessage ?? "Unable to load invoice lines.";
                return;
            }

            if (!string.IsNullOrWhiteSpace(CustCode)
                && !string.IsNullOrWhiteSpace(result.Document.CustCode)
                && !string.Equals(result.Document.CustCode.Trim(), CustCode.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                CandidateLinePickerError = $"Invoice {result.Document.InvNo} belongs to customer {result.Document.CustCode}, not {CustCode}.";
                return;
            }

            CandidateInvoiceDraft = result.Document;
            CandidateInvoiceWarning = result.WarningMessage;
            CandidateInvoiceLines = result.Document.Lines.OrderBy(x => x.Line).ToList();
            ApplyCandidateLineFilter();
        }
        finally
        {
            if (seq == _invoicePickerSeq)
            {
                CandidateLinePickerLoading = false;
            }
        }
    }

    protected void OnCandidateLineSearchTextChanged(string? value)
    {
        CandidateLineSearchText = value;
        ApplyCandidateLineFilter();
    }

    protected void OnSelectedCandidateLinesChanged(IReadOnlyList<object> selected)
    {
        foreach (var visibleRow in FilteredCandidateLines)
        {
            _selectedCandidateLineNos.Remove(visibleRow.Line);
        }

        foreach (var picked in selected.OfType<SaCdnLineDto>())
        {
            _selectedCandidateLineNos.Add(picked.Line);
        }

        RebuildVisibleCandidateSelection();
        CandidateLinePickerError = null;
    }

    protected Task ChangeInvoiceFromLinePickerAsync()
    {
        CloseCandidateLinePicker();
        return OpenInvoicePickerAsync();
    }

    protected void CloseCandidateLinePicker()
    {
        Interlocked.Increment(ref _invoicePickerSeq);
        CandidateLinePickerVisible = false;
        CandidateLinePickerLoading = false;
        CandidateLinePickerError = null;
        CandidateInvoiceWarning = null;
        CandidateLineSearchText = null;
        CandidateInvoiceDraft = null;
        CandidateInvoiceLines = [];
        FilteredCandidateLines = [];
        _selectedCandidateLineNos.Clear();
        VisibleSelectedCandidateLines = [];
    }

    protected void OnCandidateLinePickerVisibleChanged(bool visible)
    {
        if (!visible)
        {
            CloseCandidateLinePicker();
            return;
        }

        CandidateLinePickerVisible = true;
    }

    protected Task AddSelectedCandidateLinesAsync()
    {
        var selected = CandidateInvoiceLines
            .Where(x => _selectedCandidateLineNos.Contains(x.Line))
            .ToList();
        return ImportCandidateLinesAsync(selected, copyAll: false);
    }

    protected Task CopyAllCandidateLinesAsync() =>
        ImportCandidateLinesAsync(CandidateInvoiceLines, copyAll: true);

    private Task ImportCandidateLinesAsync(IReadOnlyList<SaCdnLineDto> chosen, bool copyAll)
    {
        if (CandidateLinePickerLoading || IsSubmitting) return Task.CompletedTask;

        if (CandidateInvoiceDraft is null)
        {
            CandidateLinePickerError = "Select an invoice first.";
            return Task.CompletedTask;
        }

        if (chosen.Count == 0)
        {
            CandidateLinePickerError = copyAll
                ? "This invoice has no lines to import."
                : "Select at least one invoice line.";
            return Task.CompletedTask;
        }

        var draft = CandidateInvoiceDraft;
        var warning = CandidateInvoiceWarning;
        var sameSource = IsSameInvoiceAsCurrent(draft.InvNo);

        if (sameSource)
        {
            var existingKeys = Lines
                .Where(x => x.SourceInvLine is not null)
                .Select(x => x.SourceInvLine!.Value)
                .ToHashSet();
            var accepted = chosen
                .Where(x => x.SourceInvLine is null || !existingKeys.Contains(x.SourceInvLine.Value))
                .ToList();
            var skipped = chosen.Count - accepted.Count;
            if (accepted.Count == 0)
            {
                CandidateLinePickerError = skipped > 0
                    ? $"All {skipped} selected line(s) are already on this credit note."
                    : "No lines to import.";
                return Task.CompletedTask;
            }

            if (Lines.Count > 0)
            {
                var expectedInclusive = Lines[0].IsInclusive;
                if (accepted.Any(x => x.IsInclusive != expectedInclusive))
                {
                    CandidateLinePickerError = "Selected invoice lines use a different tax type (inclusive/exclusive) than existing lines on this credit note.";
                    return Task.CompletedTask;
                }
            }

            return CommitInvoiceLinesAsync(draft, warning, accepted, replaceLines: false, skippedCount: skipped);
        }

        if (Lines.Count > 0)
        {
            var actionLabel = copyAll ? $"all {chosen.Count} item(s)" : $"{chosen.Count} selected item(s)";
            return AskSourceChangeConfirmAsync(
                $"Switch to invoice {draft.InvNo} and replace the current {Lines.Count} line(s) with {actionLabel}?",
                () => CommitInvoiceLinesAsync(draft, warning, chosen, replaceLines: true, skippedCount: 0));
        }

        return CommitInvoiceLinesAsync(draft, warning, chosen, replaceLines: true, skippedCount: 0);
    }

    private async Task CommitInvoiceLinesAsync(
        SaCdnDocument doc,
        string? warningMessage,
        IReadOnlyList<SaCdnLineDto> importedDtos,
        bool replaceLines,
        int skippedCount)
    {
        InvNo = doc.InvNo;
        if (!string.IsNullOrWhiteSpace(doc.DoNo) && (replaceLines || string.IsNullOrWhiteSpace(DoNo)))
        {
            DoNo = doc.DoNo;
        }

        if (string.IsNullOrWhiteSpace(PayCode)) PayCode = doc.PayCode;
        if (string.IsNullOrWhiteSpace(TaxGrCode)) TaxGrCode = doc.TaxGrCode;
        if (string.IsNullOrWhiteSpace(SalesmanCode)) SalesmanCode = doc.SalesmanCode;

        var mapped = importedDtos.Select(SaCdnLineVm.FromDto).ToList();
        if (IsCreditNote && ReturnStock)
        {
            foreach (var copiedLine in mapped)
            {
                if (copiedLine.StockControl && string.IsNullOrWhiteSpace(copiedLine.IStatus))
                {
                    copiedLine.IStatus = IvItemStatuses.Active;
                }
            }
        }

        if (replaceLines)
        {
            Lines = mapped;
        }
        else
        {
            Lines.AddRange(mapped);
        }

        SelectedLines = [];
        Renumber();
        RecalcDocument();
        Interlocked.Increment(ref _priceApplySeq);
        CloseCandidateLinePicker();
        await RefreshReservationIndicatorAsync();
        MarkDirty();

        var verb = replaceLines ? "Imported" : "Added";
        var skippedNote = skippedCount > 0 ? $" Skipped {skippedCount} line(s) already on this note." : string.Empty;
        var warningNote = string.IsNullOrWhiteSpace(warningMessage) ? string.Empty : $" {warningMessage}";
        StatusMessage = $"{verb} {mapped.Count} line(s) from invoice {doc.InvNo}.{skippedNote}{warningNote} Review and save to confirm.";
    }

    private Task AskSourceChangeConfirmAsync(string message, Func<Task> onConfirm)
    {
        SourceChangeConfirmMessage = message;
        _pendingSourceChangeAction = onConfirm;
        ConfirmSourceChangeVisible = true;
        return Task.CompletedTask;
    }

    protected void CancelSourceChange()
    {
        ConfirmSourceChangeVisible = false;
        SourceChangeConfirmMessage = null;
        _pendingSourceChangeAction = null;
    }

    protected async Task ConfirmSourceChangeAsync()
    {
        var action = _pendingSourceChangeAction;
        ConfirmSourceChangeVisible = false;
        SourceChangeConfirmMessage = null;
        _pendingSourceChangeAction = null;
        if (action is not null)
        {
            await action();
        }
    }

    protected bool IsCandidateLineAlreadyAdded(SaCdnLineDto row) =>
        row.SourceInvLine is { } srcLine
        && IsSameInvoiceAsCurrent(CandidateInvNo)
        && Lines.Any(x => x.SourceInvLine == srcLine);

    private bool IsSameInvoiceAsCurrent(string? invNo)
    {
        var current = (InvNo ?? string.Empty).Trim();
        var target = (invNo ?? string.Empty).Trim();
        return current.Length > 0 && string.Equals(current, target, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyCandidateLineFilter()
    {
        var term = (CandidateLineSearchText ?? string.Empty).Trim();
        if (term.Length == 0)
        {
            FilteredCandidateLines = CandidateInvoiceLines.ToList();
        }
        else
        {
            FilteredCandidateLines = CandidateInvoiceLines
                .Where(x =>
                    x.ICode.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(x.IDesc) && x.IDesc.Contains(term, StringComparison.OrdinalIgnoreCase))
                    || x.Line.ToString().Contains(term, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        RebuildVisibleCandidateSelection();
    }

    private void RebuildVisibleCandidateSelection()
    {
        VisibleSelectedCandidateLines = FilteredCandidateLines
            .Where(x => _selectedCandidateLineNos.Contains(x.Line))
            .Cast<object>()
            .ToList();
    }

    private void ResetInvoicePickerState()
    {
        Interlocked.Increment(ref _invoicePickerSeq);
        InvoicePickerVisible = false;
        InvoicePickerLoading = false;
        InvoicePickerError = null;
        InvoicePickerSearchText = null;
        InvoicePickerRows = [];
        CandidateLinePickerVisible = false;
        CandidateLinePickerLoading = false;
        CandidateLinePickerError = null;
        CandidateInvoiceWarning = null;
        CandidateLineSearchText = null;
        CandidateInvoiceDraft = null;
        CandidateInvoiceLines = [];
        FilteredCandidateLines = [];
        _selectedCandidateLineNos.Clear();
        VisibleSelectedCandidateLines = [];
    }

    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError()
    {
        ErrorMessage = null;
        OperatorFailure = null;
    }

    private void HandlePostFailure(SaCdnOperationResult result)
    {
        if (result.Posting.Count > 0)
        {
            var concurrencyFailure = result.Posting.FirstOrDefault(x =>
                !x.Succeeded
                && string.Equals(x.ReasonCode, SaCdnReasonCodes.Concurrency, StringComparison.OrdinalIgnoreCase));
            if (concurrencyFailure is not null)
            {
                ConcurrencyVisible = true;
                ErrorMessage = concurrencyFailure.ErrorMessage ?? "This document was changed by another user.";
                return;
            }

            var failed = result.Posting.Where(x => !x.Succeeded).ToList();
            OperatorFailure = ErpOperatorFailureView.FromRecords(
                failed.Select(x => new ErpOperatorFailureRecord(x.DocNo, x.ErrorMessage, x.OperatorError)),
                result.Posting.Count);
            ErrorMessage = result.ErrorMessage
                ?? string.Join(" ", failed.Select(x => $"{x.DocNo}: {x.ErrorMessage}"));
            return;
        }

        HandleOperationResult(result, stayOnPage: true);
    }

    private bool HandleOperationResult(SaCdnOperationResult result, bool stayOnPage)
    {
        if (result.Succeeded) return true;

        // A previous attempt's field errors must never linger next to a different failure kind.
        if (result.ErrorKind != SaCdnErrorKind.Validation)
        {
            ValidationErrors.Clear();
        }

        switch (result.ErrorKind)
        {
            case SaCdnErrorKind.Validation:
                ValidationErrors = result.ValidationErrors.ToDictionary(
                    x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
                ErrorMessage = BuildValidationMessage(ValidationErrors, result.ErrorMessage);
                break;
            case SaCdnErrorKind.Concurrency:
                ConcurrencyVisible = true;
                ErrorMessage = result.ErrorMessage ?? "This document was changed by another user.";
                break;
            case SaCdnErrorKind.NotFound:
                ErrorMessage = result.ErrorMessage ?? "Document was not found.";
                if (!stayOnPage) Navigation.NavigateTo(ListRoute);
                break;
            case SaCdnErrorKind.Authorization:
                ErrorMessage = result.ErrorMessage ?? "Access denied.";
                break;
            default:
                ErrorMessage = result.ErrorMessage ?? "Unable to complete the request.";
                break;
        }

        return false;
    }

    private SaCdnSaveRequest ToRequest() =>
        new()
        {
            Type = _type,
            DocDate = DocDate,
            CustCode = CustCode ?? string.Empty,
            InvNo = IsCreditNote ? InvNo : null,
            DoNo = DoNo,
            ReturnStock = IsCreditNote && ReturnStock,
            Currency = Currency,
            CurrRate = CurrRate,
            PayCode = PayCode,
            TaxGrCode = TaxGrCode,
            SalesmanCode = SalesmanCode,
            Dept = Dept,
            ProjId = ProjId,
            Remarks = Remarks,
            RefNo = RefNo,
            ExternalDocNo = ExternalDocNo,
            InvAddress1 = InvAddress1,
            InvAddress2 = InvAddress2,
            InvAddress3 = InvAddress3,
            InvCity = InvCity,
            InvState = InvState,
            InvPostalCode = InvPostalCode,
            InvCountry = InvCountry,
            InvTel = InvTel,
            InvFax = InvFax,
            RowVersion = IsNewMode ? null : _rowVersion,
            Lines = Lines.Select(x => x.ToRequest()).ToList()
        };

    private void RecalcDocument()
    {
        if (Lines.Count == 0)
        {
            GrossAmnt = Taxes = TotAmnt = 0m;
            return;
        }

        var states = new List<SaInvoiceLineCalcState>();
        foreach (var line in Lines)
        {
            var state = line.ToCalcState();
            SaInvoiceCalc.CalculateLine(state, ResolveTaxPercent(line.TaxGrCode), _decPoint, _discountMethod);
            states.Add(state);
        }

        SaInvoiceCalc.ApplyTaxAdaptiveRounding(states);
        for (var i = 0; i < Lines.Count; i++)
        {
            Lines[i].NetAmount = states[i].NetAmount;
            Lines[i].TaxAmt = states[i].TaxAmt;
            Lines[i].Amount = states[i].NetAmount + states[i].TaxAmt;
        }

        var header = SaInvoiceCalc.CalculateHeader(states, _decPoint);
        GrossAmnt = header.GrossAmnt;
        Taxes = header.Taxes;
        TotAmnt = header.TotAmnt;
    }

    private SaInvoiceLineCalcState BuildPopupCalc()
    {
        var state = Popup.ToCalcState();
        SaInvoiceCalc.CalculateLine(state, ResolveTaxPercent(Popup.TaxGrCode), _decPoint, _discountMethod);
        return state;
    }

    protected string PopupPriceInfoTooltip => SaPriceInfoPresentation.Tooltip(BuildPriceInfo(Popup));

    protected string PriceInfoTooltip(SaCdnLineVm line) => SaPriceInfoPresentation.Tooltip(BuildPriceInfo(line));

    protected void OpenPriceInfo(SaCdnLineVm line)
    {
        _priceInfoContext = BuildPriceInfo(line);
        _priceInfoVisible = true;
    }

    protected void OpenPopupPriceInfo()
    {
        _priceInfoContext = BuildPriceInfo(Popup);
        _priceInfoVisible = true;
    }

    protected void OnPriceInfoVisibleChanged(bool visible) => _priceInfoVisible = visible;

    private SaPriceInfoContext BuildPriceInfo(SaCdnLineVm line) => new()
    {
        DocumentType = IsCreditNote ? "Credit Note" : "Debit Note",
        DocumentNo = DocNoDisplay,
        LineNo = line.Line > 0 ? line.Line : null,
        CustCode = CustCode ?? string.Empty,
        ItemCode = line.ICode,
        ItemDescription = line.IDesc,
        Uom = SaLinePricingTrigger.CommercialUom(line.SellingUom, line.StdUom),
        StockUom = line.StdUom,
        Qty = line.Qty,
        DocDate = DocDate,
        Currency = Currency,
        UnitPrice = line.UnitPrice,
        PricingSource = line.PricingSource,
        PricingRef = line.PricingRef,
        OriginalUnitPrice = line.OriginalUnitPrice,
        OverrideReason = line.OverrideReason,
        ItemDiscount = line.ItemDiscount,
        ItemDiscount2 = line.ItemDiscount2,
        ItemDiscount3 = line.ItemDiscount3,
        ItemDiscount4 = line.ItemDiscount4,
        ItemDiscount5 = line.ItemDiscount5,
        ItemDiscount6 = line.ItemDiscount6,
        ItemDiscAmount = line.ItemDiscAmount,
        IsInclusive = line.IsInclusive,
        TaxPercent = ResolveTaxPercent(line.TaxGrCode),
        SourceDocumentType = string.IsNullOrWhiteSpace(InvNo) ? null : "Invoice",
        SourceDocumentNo = InvNo,
        SourceDocumentLine = line.SourceInvLine
    };

    private decimal ResolveTaxPercent(string? lineTax)
    {
        var code = string.IsNullOrWhiteSpace(lineTax) ? TaxGrCode : lineTax;
        if (string.IsNullOrWhiteSpace(code)) return 0m;
        var match = TaxGroups.FirstOrDefault(x =>
            string.Equals(x.TaxGrCode, code, StringComparison.OrdinalIgnoreCase));
        return match?.Percentage ?? 0m;
    }

    private void Renumber()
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

    protected void MarkDirtyOnly() => MarkDirty();
}

// ── Line ViewModel ─────────────────────────────────────────────────────────

public sealed class SaCdnLineVm
{
    public int Line { get; set; }
    public string ICode { get; set; } = string.Empty;
    public string? IDesc { get; set; }
    public decimal Qty { get; set; } = 1m;
    public string? StdUom { get; set; }
    /// <summary>Commercial selling UOM for live price lookup only.</summary>
    public string? SellingUom { get; set; }
    public decimal UnitPrice { get; set; }

    /// <summary>The engine's pricing provenance for this line (plan Phase 2); stored, never re-derived.</summary>
    public string? PricingSource { get; set; }

    public string? PricingRef { get; set; }

    /// <summary>
    /// Phase 4: the price the ENGINE resolved; a different saved <see cref="UnitPrice"/> is an OVERRIDE
    /// and the server refuses it without <c>PRICE_OVERRIDE</c> and a reason.
    /// </summary>
    public decimal? OriginalUnitPrice { get; set; }

    /// <summary>Phase 4: why an operator moved the price away from the resolved one.</summary>
    public string? OverrideReason { get; set; }

    public decimal ItemDiscount { get; set; }
    public decimal ItemDiscount2 { get; set; }
    public decimal ItemDiscount3 { get; set; }
    public decimal ItemDiscount4 { get; set; }
    public decimal ItemDiscount5 { get; set; }
    public decimal ItemDiscount6 { get; set; }
    public decimal ItemDiscAmount { get; set; }
    public bool IsInclusive { get; set; }
    public string? TaxGrCode { get; set; }
    public decimal Amount { get; set; }
    public decimal TaxAmt { get; set; }
    public decimal NetAmount { get; set; }
    public bool StockControl { get; set; } = true;
    public bool LotControl { get; set; }
    public string? ItemGlCode { get; set; }
    public string? Classification { get; set; }
    public string? Remarks { get; set; }
    // Return-stock fields
    public string? FrWarehouse { get; set; }
    public string? LocCode { get; set; }
    public string? IStatus { get; set; }
    public string? LotNo { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public short? SourceInvLine { get; set; }

    public SaCdnLineVm Clone() => new()
    {
        Line = Line,
        ICode = ICode,
        IDesc = IDesc,
        Qty = Qty,
        StdUom = StdUom,
        SellingUom = SellingUom,
        UnitPrice = UnitPrice,
        PricingSource = PricingSource,
        PricingRef = PricingRef,
        OriginalUnitPrice = OriginalUnitPrice,
        OverrideReason = OverrideReason,
        ItemDiscount = ItemDiscount,
        ItemDiscount2 = ItemDiscount2,
        ItemDiscount3 = ItemDiscount3,
        ItemDiscount4 = ItemDiscount4,
        ItemDiscount5 = ItemDiscount5,
        ItemDiscount6 = ItemDiscount6,
        ItemDiscAmount = ItemDiscAmount,
        IsInclusive = IsInclusive,
        TaxGrCode = TaxGrCode,
        Amount = Amount,
        TaxAmt = TaxAmt,
        NetAmount = NetAmount,
        StockControl = StockControl,
        LotControl = LotControl,
        ItemGlCode = ItemGlCode,
        Classification = Classification,
        Remarks = Remarks,
        FrWarehouse = FrWarehouse,
        LocCode = LocCode,
        IStatus = IStatus,
        LotNo = LotNo,
        ExpiryDate = ExpiryDate,
        SourceInvLine = SourceInvLine
    };

    public SaCdnLineRequest ToRequest() => new()
    {
        ICode = ICode,
        IDesc = IDesc,
        Qty = Qty,
        UnitPrice = UnitPrice,
        PricingSource = PricingSource,
        PricingRef = PricingRef,
        OriginalUnitPrice = OriginalUnitPrice,
        OverrideReason = OverrideReason,
        ItemDiscount = ItemDiscount,
        ItemDiscount2 = ItemDiscount2,
        ItemDiscount3 = ItemDiscount3,
        ItemDiscount4 = ItemDiscount4,
        ItemDiscount5 = ItemDiscount5,
        ItemDiscount6 = ItemDiscount6,
        ItemDiscAmount = ItemDiscAmount,
        IsInclusive = IsInclusive,
        TaxGrCode = TaxGrCode,
        Classification = Classification,
        Remarks = Remarks,
        ItemGlCode = ItemGlCode,
        FrWarehouse = FrWarehouse,
        LocCode = LocCode,
        IStatus = IStatus,
        LotNo = LotNo,
        ExpiryDate = ExpiryDate,
        SourceInvLine = SourceInvLine
    };

    public SaInvoiceLineCalcState ToCalcState() => new()
    {
        Line = Line,
        Qty = Qty,
        UnitPrice = UnitPrice,
        ItemDiscount = ItemDiscount,
        ItemDiscount2 = ItemDiscount2,
        ItemDiscount3 = ItemDiscount3,
        ItemDiscount4 = ItemDiscount4,
        ItemDiscount5 = ItemDiscount5,
        ItemDiscount6 = ItemDiscount6,
        ItemDiscAmount = ItemDiscAmount,
        IsInclusive = IsInclusive
    };

    public static SaCdnLineVm FromDto(SaCdnLineDto dto) => new()
    {
        Line = dto.Line,
        ICode = dto.ICode,
        IDesc = dto.IDesc,
        Qty = dto.Qty,
        StdUom = dto.StdUom,
        UnitPrice = dto.UnitPrice,
        PricingSource = dto.PricingSource,
        PricingRef = dto.PricingRef,
        // Loading an EXISTING credit/debit note must preserve its override record, or an unrelated edit
        // would silently erase it.
        OriginalUnitPrice = dto.OriginalUnitPrice,
        OverrideReason = dto.OverrideReason,
        ItemDiscount = dto.ItemDiscount,
        ItemDiscount2 = dto.ItemDiscount2,
        ItemDiscount3 = dto.ItemDiscount3,
        ItemDiscount4 = dto.ItemDiscount4,
        ItemDiscount5 = dto.ItemDiscount5,
        ItemDiscount6 = dto.ItemDiscount6,
        ItemDiscAmount = dto.ItemDiscAmount,
        IsInclusive = dto.IsInclusive,
        TaxGrCode = dto.TaxGrCode,
        Amount = dto.NetAmount + dto.TaxAmt,
        TaxAmt = dto.TaxAmt,
        NetAmount = dto.NetAmount,
        StockControl = dto.StockControl,
        LotControl = dto.LotControl,
        ItemGlCode = dto.ItemGlCode,
        Classification = dto.Classification,
        Remarks = dto.Remarks,
        FrWarehouse = dto.FrWarehouse,
        LocCode = dto.LocCode,
        IStatus = dto.IStatus,
        LotNo = dto.LotNo,
        ExpiryDate = dto.ExpiryDate,
        SourceInvLine = dto.SourceInvLine
    };
}
