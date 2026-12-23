using DevExpress.Blazor;
using ErpWeb.Core.EInvoice;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.UI.Components.Pages;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace ErpWeb.UI.Sales.Transactions;

public partial class SaInvoice : CommercialPageBase, IDisposable
{
    private Task<bool> CheckInvoiceAccessAsync(CancellationToken cancellationToken = default) =>
        CheckInvoicePageAsync(ExtensionPageRoute.SalesInvoiceMenu, ExtensionPageRoute.EntryScreenKind, cancellationToken);

    [Parameter] public string Mode { get; set; } = string.Empty;
    [Parameter] public string? InvNo { get; set; }
    [SupplyParameterFromQuery(Name = "sourceDo")]
    public string? SourceDoNo { get; set; }
    [SupplyParameterFromQuery(Name = "sourceSo")]
    public string? SourceSoNo { get; set; }

    [Inject] private ISaInvoiceService Invoices { get; set; } = default!;
    [Inject] private ISaSoService Sos { get; set; } = default!;
    [Inject] private ISaDoService Dos { get; set; } = default!;
    [Inject] private ISaCustLookupService Lookups { get; set; } = default!;
    [Inject] private ISaSalesRefService SalesRefService { get; set; } = default!;
    [Inject] private IIvInventoryLookupService InventoryLookups { get; set; } = default!;
    [Inject] private ICurrentDateService Dates { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private EntryPostSaveNoticeService PostSaveNotices { get; set; } = default!;

    protected string? StatusMessage;
    protected bool IsLoading = true;
    protected bool IsSubmitting;
    protected bool PopupVisible;
    protected bool SoPickerVisible;
    protected bool SoPickerLoading;
    protected bool DoPickerVisible;
    protected bool DoPickerLoading;
    protected bool ConfirmDiscardVisible;
    protected bool ConfirmCustChangeVisible;
    protected bool ConfirmShipOverwriteVisible;
    protected bool ShipEditorVisible;
    protected bool ConcurrencyVisible;
    protected bool ConfirmPostVisible;
    protected bool SourceLookupVisible;
    protected bool SourceLookupForDo;
    protected bool SourceLookupLoading;
    protected bool SourceLauncherDismissed;
    protected bool SourceBootstrapWasDo;
    protected string? PopupError;
    protected string? SoPickerError;
    protected string? SourceLookupError;
    protected string SourceLookupSearchText = string.Empty;
    protected string? SourceBootstrapMessage;
    protected bool CanAddPermission;
    protected bool CanEditPermission;
    protected bool CanPostPermission;
    protected string InvNoDisplay = "AUTO";
    protected string DoNoDisplay = string.Empty;
    protected string StatusDisplay = SaInvoiceStatuses.New;
    protected DateTime InvDate;
    protected string? CustCode;
    protected string? CustName;
    protected string? InvPrefix;
    protected string Currency = "MYR";
    protected decimal CurrRate = 1m;
    protected bool CurrRateValid;
    protected string? PayCode;
    protected string? TaxGrCode;
    protected string? SalesmanCode;
    protected string? Dept;
    protected string? ProjId;
    protected string? PoNo;
    protected string? Remark;
    protected string? InvName;
    protected string? InvAddress1;
    protected string? InvAddress2;
    protected string? InvAddress3;
    protected string? InvAddress4;
    protected string? InvCity;
    protected string? InvState;
    protected string? InvPostalCode;
    protected string? InvCountry;
    protected string? InvTel;
    protected string? InvFax;
    protected string? InvEmail;
    protected DateTime? DueDate;
    protected string? BuyerTin;
    protected string? BuyerBrn;
    protected string? ShipName;
    protected string? ShipAddress1;
    protected string? ShipAddress2;
    protected string? ShipAddress3;
    protected string? ShipCity;
    protected string? ShipState;
    protected string? ShipPostalCode;
    protected string? ShipCountry;
    protected string? ShipTel;
    protected string? ShipFax;
    protected decimal GrossAmnt;
    protected decimal Taxes;
    protected decimal TotAmnt;
    protected bool ShipmentComplete = true;
    protected bool DateShipmentWarning;
    protected List<string> PostWarnings { get; set; } = [];
    protected int ActiveTabIndex;
    protected Dictionary<string, string> ValidationErrors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private SaInvoiceLineVm? _editingLine;
    private bool _popupAdvancedExpanded;
    private string? _loadedKey;
    private bool _isDirty;
    private bool _openedFromPostSave;
    private bool _disposed;
    private bool _isApplyingDefaults;
    private bool _hasShipment;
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
    /// because the alternative — the legacy <c>?? 0m</c> seed — silently bills the item at RM 0.00.
    /// </summary>
    private string? _priceBlockMessage;

    private SaPriceInfoContext? _priceInfoContext;
    private bool _priceInfoVisible;

    /// <summary>
    /// The discount slots the ENGINE last wrote, so re-resolving never clobbers a manual entry.
    /// </summary>
    private (decimal P1, decimal P2, decimal A1, decimal A2)? _autoDiscountSlots;
    private CancellationTokenSource _cts = new();
    private string? _shipConfirmMessage;
    private byte[]? _shipConfirmToken;
    private int? _shipEditLine;
    private int? _shipToLine;
    private IReadOnlyList<SaCustAddressVm> _shipToOptions = [];

    protected List<SaInvoiceLineVm> Lines { get; set; } = [];
    protected List<IvWarehouseLookupRow> Warehouses { get; set; } = [];
    protected List<SaInvoiceTaxGroupLookupRow> TaxGroups { get; set; } = [];
    protected List<IvCodeLookupRow> PayCodes { get; set; } = [];
    protected List<IvCodeLookupRow> SalesReps { get; set; } = [];
    protected List<IvCodeLookupRow> Departments { get; set; } = [];
    protected List<IvCodeLookupRow> Projects { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Classifications { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Countries { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> States { get; set; } = [];
    protected IReadOnlyList<SaCustAddressVm> ShipToOptions => _shipToOptions;
    protected int? ShipToLine => _shipToLine;
    protected SaInvoiceLineVm Popup { get; set; } = new();
    protected bool PopupDiscountIsAmount { get; set; }
    protected bool ShowPopupAdvanced => _popupAdvancedExpanded || PopupAdvancedRequired;
    protected bool PopupAdvancedRequired =>
        !string.IsNullOrWhiteSpace(PopupError)
        || !string.IsNullOrWhiteSpace(_priceBlockMessage)
        || ValidationErrors.Keys.Any(key => key.StartsWith("Lines[", StringComparison.OrdinalIgnoreCase))
        || IsPriceOverridden()
        || (Popup.StockControl && string.IsNullOrWhiteSpace(Popup.FrWarehouse))
        || (!string.IsNullOrWhiteSpace(Popup.ICode) && string.IsNullOrWhiteSpace(Popup.Classification));
    protected string PopupAdvancedToggleText => PopupAdvancedRequired
        ? "Details expanded for review"
        : ShowPopupAdvanced ? "Fewer details" : "More details";
    protected List<SaSoPickerOption> SoPickerOptions { get; set; } = [];
    protected List<SaSoLineDto> SoPickerLines { get; set; } = [];
    protected IReadOnlyList<SaSoLineDto> SelectedSoPickerLines { get; set; } = [];
    protected string? SelectedSourceSoNo { get; set; }
    protected List<SaDoBillablePickerRow> DoPickerLines { get; set; } = [];
    protected IReadOnlyList<SaDoBillablePickerRow> SelectedDoPickerLines { get; set; } = [];
    protected string? DoPickerError { get; set; }
    protected string? DoPickerSearchText { get; set; }
    protected int DoPickerTotalCount { get; set; }
    protected bool DoPickerHasMore => DoPickerLines.Count < DoPickerTotalCount;
    protected List<SaDocSourceHeaderOption> SourceHeaderOptions { get; set; } = [];

    private string? _sourceBootstrapAppliedFor;
    private int _sourceLookupSearchSequence;
    private CancellationTokenSource? _sourceLookupSearchCts;

    protected bool IsNewMode => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsEditMode => string.Equals(Mode, "edit", StringComparison.OrdinalIgnoreCase);
    protected bool IsViewMode => !IsNewMode && !IsEditMode;
    protected bool CanEditDocument =>
        (IsNewMode || IsEditMode)
        && !IsViewMode
        && !EInvoiceLocked
        && string.Equals(StatusDisplay, SaInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase)
        && (IsNewMode ? CanAddPermission : CanEditPermission);
    protected bool IsReadOnlyPresentation => IsViewMode || !CanEditDocument;
    protected bool IsCleanEditMode => IsEditMode && !_isDirty && CanEditDocument;
    protected bool CanShowNewAction =>
        !IsSubmitting
        && CanAddPermission
        && (IsCleanEditMode || (IsViewMode && _openedFromPostSave));

    /// <summary>
    /// Phase 4: may this user move a line price away from the price the engine resolved? Without it the
    /// price control renders READ-ONLY. The server enforces the same rule.
    /// </summary>
    protected bool CanOverridePrice { get; set; }

    /// <summary>
    /// New/Edit always show Source. View shows it when DoNo display value is non-blank.
    /// </summary>
    protected bool ShowSourceCard =>
        !IsViewMode || !string.IsNullOrWhiteSpace(DoNoDisplay);
    protected bool ShowSourceLauncher =>
        IsNewMode
        && !SourceLauncherDismissed
        && Lines.Count == 0
        && (!HasCustomer || !string.IsNullOrWhiteSpace(SourceBootstrapMessage));
    protected string SourceLookupHeading => SourceLookupForDo ? "From Delivery Order" : "From Sales Order";
    protected string SourceLookupSearchHint => SourceLookupForDo
        ? "Search by DO no., customer code, or customer name."
        : "Search by SO no., customer code, or customer name.";
    protected string SourceLookupSearchPlaceholder => SourceLookupForDo
        ? "DO no., customer code, or customer name"
        : "SO no., customer code, or customer name";

    protected bool CanEditAddresses =>
        CanEditDocument
        && string.Equals(StatusDisplay, SaInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(CustCode);
    protected bool CanEditFromView =>
        IsViewMode
        && CanEditPermission
        && !EInvoiceLocked
        && string.Equals(StatusDisplay, SaInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(InvNo);
    protected string PageHeading => IsNewMode ? "New invoice" : IsEditMode ? "Edit invoice" : "View invoice";
    protected string ModeChip => IsNewMode ? "New" : IsEditMode ? "Edit" : "View";
    protected string LineCountLabel => Lines.Count == 1 ? "1 line" : $"{Lines.Count} lines";

    /// <summary>
    /// e-Invoice actions are only offered for a saved, POSTED invoice with no pending edits. This
    /// is a convenience gate only - <c>SaEInvoiceService</c> re-checks every rule server-side.
    /// </summary>
    protected bool CanUseEInvoice =>
        !IsNewMode
        && !string.IsNullOrWhiteSpace(InvNo)
        && !_isDirty
        && !IsSubmitting
        && string.Equals(StatusDisplay, SaInvoiceStatuses.Posted, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True while the e-Invoice status is SUBMITTING, SUBMITTED or VALID: the payload must not change
    /// under a submission. <c>SaInvoiceService</c> rejects the same edits server-side - this flag only
    /// stops the operator from typing changes that would be refused on save.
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

    protected bool HasCustomer => !string.IsNullOrWhiteSpace(CustCode);
    protected bool CanMutateLines => CanEditDocument && HasCustomer && CurrRateValid && !IsSubmitting;
    protected bool CanOpenSoPicker => CanMutateLines && HasCustomer;
    protected bool CanOpenDoPicker => CanMutateLines && HasCustomer;
    /// <summary>True when at least one line still needs an SP batch (not a LinkDo line already shipped on a DO).</summary>
    protected bool HasShipmentLines => Lines.Any(x => !x.LinkDo && x.StockControl && x.Qty > 0m);
    protected bool NeedsInvoiceStockAllocation =>
        !IsNewMode
        && !string.IsNullOrWhiteSpace(InvNo)
        && string.Equals(StatusDisplay, SaInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase)
        && CanEditDocument
        && HasShipmentLines
        && !ShipmentComplete
        && !IsSubmitting;
    protected bool CanPostInvoice =>
        !string.IsNullOrWhiteSpace(InvNo)
        && string.Equals(StatusDisplay, SaInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase)
        && Lines.Count > 0
        && PostWarnings.Count == 0
        && !_isDirty
        && !IsSubmitting
        && CanPostPermission
        && (!HasShipmentLines || ShipmentComplete);
    protected bool ShowInvoiceNextAction => NeedsInvoiceStockAllocation
        || CanPostInvoice
        || (!string.IsNullOrWhiteSpace(InvNo)
            && string.Equals(StatusDisplay, SaInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase)
            && CanPostPermission
            && (_isDirty || Lines.Count == 0 || PostWarnings.Count > 0));
    protected string InvoiceNextActionText => NeedsInvoiceStockAllocation
        ? (_hasShipment ? "REVIEW / REBUILD STOCK ALLOCATION" : "ALLOCATE STOCK")
        : "POST INVOICE";
    protected string InvoiceNextActionHint => NeedsInvoiceStockAllocation
        ? "Allocate stock for direct stock lines before posting. Delivery Order lines are already fulfilled."
        : _isDirty
            ? "Save changes before posting the Invoice."
            : Lines.Count == 0
                ? "Add at least one line before posting the Invoice."
                : PostWarnings.Count > 0
                    ? "Resolve the posting blockers listed above before posting the Invoice."
                    : "Post the invoice transaction; MyInvois submission remains separate.";
    protected bool InvoiceNextActionEnabled => NeedsInvoiceStockAllocation || CanPostInvoice;
    protected bool TaxGroupRequired => _taxable == true;
    protected bool HasContact =>
        !string.IsNullOrWhiteSpace(InvTel) || !string.IsNullOrWhiteSpace(InvEmail);
    protected bool TelRequired => string.IsNullOrWhiteSpace(InvEmail);
    protected bool EmailRequired => string.IsNullOrWhiteSpace(InvTel);
    protected string TelRequiredCss => TelRequired ? "required-field" : string.Empty;
    protected string EmailRequiredCss => EmailRequired ? "required-field" : string.Empty;
    /// <summary>
    /// Local UX only. Must not gate on master-derived AR GL / selling GL / tax GL / classification.
    /// </summary>
    protected bool CanSave =>
        CanEditDocument
        && !IsSubmitting
        && (IsNewMode || _isDirty)
        && Lines.Count > 0
        && HasCustomer
        && CurrRateValid
        && !string.IsNullOrWhiteSpace(PayCode)
        && (!TaxGroupRequired || !string.IsNullOrWhiteSpace(TaxGrCode))
        && !string.IsNullOrWhiteSpace(SalesmanCode)
        && !string.IsNullOrWhiteSpace(InvName)
        && !string.IsNullOrWhiteSpace(InvAddress1)
        && !string.IsNullOrWhiteSpace(InvCity)
        && !string.IsNullOrWhiteSpace(InvPostalCode)
        && !string.IsNullOrWhiteSpace(InvCountry)
        && HasContact;
    // BuyerTin/BuyerBrn intentionally omitted: server snapshots from customer master.
    protected string FooterHint
    {
        get
        {
            if (IsReadOnlyPresentation)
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

            if (IsSubmitting)
            {
                return "Saving…";
            }

            if (!HasCustomer)
            {
                return "Select a customer";
            }

            if (!CurrRateValid)
            {
                return "Valid FX rate is required";
            }

            if (string.IsNullOrWhiteSpace(PayCode))
            {
                return "Payment term is required";
            }

            if (TaxGroupRequired && string.IsNullOrWhiteSpace(TaxGrCode))
            {
                return "Tax group is required";
            }

            if (string.IsNullOrWhiteSpace(SalesmanCode))
            {
                return "Salesman is required";
            }

            if (string.IsNullOrWhiteSpace(InvName)
                || string.IsNullOrWhiteSpace(InvAddress1)
                || string.IsNullOrWhiteSpace(InvCity)
                || string.IsNullOrWhiteSpace(InvPostalCode)
                || string.IsNullOrWhiteSpace(InvCountry))
            {
                return "Complete billing address";
            }

            if (!HasContact)
            {
                return "Telephone or email is required";
            }

            if (Lines.Count == 0)
            {
                return "Add at least one line";
            }

            return $"{(_isDirty ? "Unsaved changes" : "Ready")} · {LineCountLabel}";
        }
    }
    protected bool IsEditingLine => _editingLine is not null;
    protected string PopupTitle => IsEditingLine ? "Edit line" : "Add line";
    protected string PopupPrimaryText => IsEditingLine ? "Update item" : "Add item";
    protected bool CanEditPopupItem => CanEditDocument && !Popup.HasSource;
    protected bool CanEditPopupCommercialTerms => CanEditDocument && !Popup.HasSource;
    protected bool PopupInclusiveLocked =>
        Popup.HasSource || Lines.Count > 1 || (_editingLine is null && Lines.Count > 0);
    protected SaInvoiceLineCalcState PopupCalc => BuildPopupCalc();

    protected void TogglePopupAdvanced()
    {
        if (!PopupAdvancedRequired)
        {
            _popupAdvancedExpanded = !_popupAdvancedExpanded;
        }
    }

    protected override Task OnPageInitializedAsync() => Task.CompletedTask;

    protected override async Task OnParametersSetAsync()
    {
        if (!await CheckInvoiceAccessAsync()) return;
        await base.OnParametersSetAsync();
        var key = $"{Mode}:{InvNo}:{SourceDoNo}:{SourceSoNo}";
        if (string.Equals(_loadedKey, key, StringComparison.Ordinal))
        {
            return;
        }

        _loadedKey = key;
        await LoadAsync();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _sourceLookupSearchCts?.Cancel();
        _cts.Cancel();
        _cts.Dispose();
    }

    private async Task LoadAsync()
    {
        _sourceBootstrapAppliedFor = null;
        IsLoading = true;
        ErrorMessage = null;
        StatusMessage = null;
        ValidationErrors.Clear();
        PostWarnings.Clear();
        ConfirmDiscardVisible = false;
        ConfirmCustChangeVisible = false;
        ConfirmShipOverwriteVisible = false;
        ConcurrencyVisible = false;
        DateShipmentWarning = false;
        _isDirty = false;
        _openedFromPostSave = false;
        _pendingCustCode = null;
        PopupVisible = false;
        ResetSoPicker();
        ResetDoPicker();

        if (!await CheckInvoiceAccessAsync()) return;
        CanAddPermission = await AccessRights.CanAsync(MenuCodes.SalesInvoice, PermissionCodes.Add);
        if (!await CheckInvoiceAccessAsync()) return;
        CanEditPermission = await AccessRights.CanAsync(MenuCodes.SalesInvoice, PermissionCodes.Edit);
        if (!await CheckInvoiceAccessAsync()) return;
        CanPostPermission = await AccessRights.CanAsync(MenuCodes.SalesInvoice, PermissionCodes.Post);
        if (!await CheckInvoiceAccessAsync()) return;
        // Phase 4: governs what the operator can ATTEMPT; the server enforces what is accepted.
        if (!await CheckInvoiceAccessAsync()) return;
        CanOverridePrice = await AccessRights.CanAsync(MenuCodes.SalesInvoice, PermissionCodes.PriceOverride);
        if (!await CheckInvoiceAccessAsync()) return;
        var lookups = await Invoices.GetLookupsAsync(_cts.Token);
        if (!await CheckInvoiceAccessAsync()) return;
        if (_disposed)
        {
            return;
        }

        if (lookups.Succeeded)
        {
            Warehouses = lookups.Warehouses.ToList();
            TaxGroups = lookups.TaxGroups.ToList();
            PayCodes = lookups.PayCodes.ToList();
            SalesReps = lookups.SalesReps.ToList();
            Departments = lookups.Departments.ToList();
            Projects = lookups.Projects.ToList();
        }

        if (!await CheckInvoiceAccessAsync()) return;
        Countries = await Lookups.ListCountriesForAssignmentAsync(_cts.Token);
        if (!await CheckInvoiceAccessAsync()) return;
        States = await Lookups.ListStatesForAssignmentAsync(_cts.Token);
        if (!await CheckInvoiceAccessAsync()) return;
        var classifications = await InventoryLookups.ListClassificationsAsync(_cts.Token);
        if (!await CheckInvoiceAccessAsync()) return;
        Classifications = classifications.Succeeded ? classifications.Rows : [];
        if (_disposed)
        {
            return;
        }

        if (IsNewMode)
        {
            ResetNewDocument();
            if (!string.IsNullOrWhiteSpace(SourceDoNo))
            {
                await BootstrapSourceDoAsync(SourceDoNo);
            }
            else if (!string.IsNullOrWhiteSpace(SourceSoNo))
            {
                await BootstrapSourceSoAsync(SourceSoNo);
            }

            IsLoading = false;
            return;
        }

        if (!await CheckInvoiceAccessAsync()) return;
        var result = await Invoices.GetAsync(InvNo ?? string.Empty, _cts.Token);
        if (!await CheckInvoiceAccessAsync()) return;
        if (_disposed)
        {
            return;
        }

        if (!result.Succeeded || result.Document is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Invoice was not found.";
            if (result.ErrorKind == SaInvoiceErrorKind.NotFound)
            {
                Navigation.NavigateTo("/sales/invoices");
            }

            IsLoading = false;
            return;
        }

        ApplyDocument(result.Document);
        if (IsEditMode && !string.Equals(result.Document.Status, SaInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase))
        {
            ErrorMessage = $"Invoice {result.Document.InvNo} is {result.Document.Status} and cannot be edited. Showing read-only view.";
        }
        else if (IsEditMode && !CanEditPermission)
        {
            ErrorMessage = "You do not have permission to edit invoices. Showing read-only view.";
        }
        PostWarnings = result.PostWarnings.ToList();
        await ApplyCustomerDefaultsAsync(result.Document.CustCode, addressApply: false, seq: _customerApplySeq);
        RecalcDocument();
        if (PostSaveNotices.TryConsume(Navigation, out var savedNotice))
        {
            StatusMessage = savedNotice;
            _openedFromPostSave = true;
        }
        IsLoading = false;
    }

    private void ResetNewDocument()
    {
        InvNo = null;
        InvNoDisplay = "AUTO";
        DoNoDisplay = string.Empty;
        StatusDisplay = SaInvoiceStatuses.New;
        InvDate = Dates.Today.Date;
        CustCode = null;
        CustName = null;
        InvPrefix = null;
        Currency = "MYR";
        CurrRate = 1m;
        CurrRateValid = false;
        PayCode = null;
        TaxGrCode = null;
        SalesmanCode = null;
        Dept = null;
        ProjId = null;
        PoNo = null;
        Remark = null;
        InvEmail = null;
        DueDate = null;
        BuyerTin = null;
        BuyerBrn = null;
        ClearAddresses();
        ClearShipToState();
        Lines = [];
        GrossAmnt = 0;
        Taxes = 0;
        TotAmnt = 0;
        ShipmentComplete = true;
        _hasShipment = false;
        _rowVersion = [];
        _discountMethod = null;
        _decPoint = false;
        _taxable = null;
        SourceLauncherDismissed = false;
        SourceBootstrapWasDo = false;
        ResetSoPicker();
        ResetDoPicker();
        SourceBootstrapMessage = null;
        ResetSourceLookup();
    }

    protected void OpenSourceLookup(bool forDo)
    {
        if (!IsNewMode || !CanEditDocument)
        {
            return;
        }

        SourceLookupForDo = forDo;
        SourceLookupVisible = true;
        SourceLookupSearchText = string.Empty;
        SourceLookupError = null;
        SourceHeaderOptions = [];
    }

    protected void CloseSourceLookup()
    {
        SourceLookupVisible = false;
        CancelSourceLookupSearch();
    }

    protected void ContinueWithManualInvoice()
    {
        SourceLauncherDismissed = true;
        SourceBootstrapMessage = null;
        CloseSourceLookup();
    }

    protected async Task OnSourceLookupSearchTextChanged(string? value)
    {
        if (!await CheckInvoiceAccessAsync()) return;
        SourceLookupSearchText = value ?? string.Empty;
        await LoadSourceHeadersAsync(debounce: true);
    }

    protected Task SearchSourceHeadersAsync() => LoadSourceHeadersAsync(debounce: false);

    protected async Task OnSourceLookupSearchKeyDownAsync(KeyboardEventArgs e)
    {
        if (e.Key == "Enter" && !SourceLookupLoading && !string.IsNullOrWhiteSpace(SourceLookupSearchText))
        {
            await SearchSourceHeadersAsync();
        }
        else if (e.Key == "Escape")
        {
            CloseSourceLookup();
        }
    }

    protected Task ChooseSourceHeaderAsync(string documentNo)
    {
        var useDo = SourceLookupForDo;
        CloseSourceLookup();
        return useDo ? BootstrapSourceDoAsync(documentNo) : BootstrapSourceSoAsync(documentNo);
    }

    private async Task BootstrapSourceSoAsync(string? soNo)
    {
        var requestedSoNo = (soNo ?? string.Empty).Trim();
        if (requestedSoNo.Length == 0 || !IsNewMode || _disposed)
        {
            return;
        }

        var sourceKey = $"SO:{requestedSoNo.ToUpperInvariant()}";
        if (string.Equals(_sourceBootstrapAppliedFor, sourceKey, StringComparison.Ordinal))
        {
            return;
        }

        _sourceBootstrapAppliedFor = sourceKey;
        SourceBootstrapWasDo = false;
        SourceBootstrapMessage = null;
        ErrorMessage = null;
        StatusMessage = null;

        if (!await CheckInvoiceAccessAsync()) return;
        var sourceResult = await Sos.GetAsync(requestedSoNo, _cts.Token);
        if (!await CheckInvoiceAccessAsync()) return;
        if (_disposed)
        {
            return;
        }

        if (!sourceResult.Succeeded || sourceResult.Document is null)
        {
            SourceBootstrapMessage = sourceResult.ErrorMessage ?? $"Sales order {requestedSoNo} was not found.";
            return;
        }

        var source = sourceResult.Document;
        var usableStatus = string.Equals(source.Status, SaSoStatuses.New, StringComparison.OrdinalIgnoreCase)
            || string.Equals(source.Status, SaSoStatuses.Shipped, StringComparison.OrdinalIgnoreCase);
        if (!source.IsCurrent || !usableStatus)
        {
            SourceBootstrapMessage = $"Sales order {requestedSoNo} is historical or no longer open. Choose a current NEW or SHIPPED sales order.";
            return;
        }

        // Apply the selected customer's current invoice defaults, then use the existing direct-SO
        // billable-line query and mapper. Do not copy SO header snapshots into the invoice.
        await ApplyCustomerAsync(source.CustCode);
        if (_disposed)
        {
            return;
        }

        if (!CurrRateValid)
        {
            SourceBootstrapMessage = "Current customer defaults do not provide a valid currency rate. Review the customer before adding source lines.";
            return;
        }

        await OnSelectedSourceSoChangedAsync(requestedSoNo);
        if (_disposed)
        {
            return;
        }

        if (SoPickerLines.Count == 0 || SelectedSoPickerLines.Count == 0)
        {
            SourceBootstrapMessage = SoPickerError ?? $"{requestedSoNo} has no remaining billable lines.";
            return;
        }

        await AddFromSo();
        if (Lines.Count == 0)
        {
            SourceBootstrapMessage = SoPickerError ?? $"No billable lines from {requestedSoNo} could be added.";
            return;
        }

        SourceBootstrapMessage = null;
    }

    private async Task BootstrapSourceDoAsync(string? doNo)
    {
        var requestedDoNo = (doNo ?? string.Empty).Trim();
        if (requestedDoNo.Length == 0 || !IsNewMode || _disposed)
        {
            return;
        }

        var sourceKey = $"DO:{requestedDoNo.ToUpperInvariant()}";
        if (string.Equals(_sourceBootstrapAppliedFor, sourceKey, StringComparison.Ordinal))
        {
            return;
        }

        _sourceBootstrapAppliedFor = sourceKey;
        SourceBootstrapWasDo = true;
        SourceBootstrapMessage = null;
        ErrorMessage = null;
        StatusMessage = null;

        if (!await CheckInvoiceAccessAsync()) return;
        var sourceResult = await Dos.GetAsync(requestedDoNo, _cts.Token);
        if (!await CheckInvoiceAccessAsync()) return;
        if (_disposed)
        {
            return;
        }

        if (!sourceResult.Succeeded || sourceResult.Document is null)
        {
            SourceBootstrapMessage = sourceResult.ErrorMessage ?? $"Delivery order {requestedDoNo} was not found.";
            return;
        }

        var source = sourceResult.Document;
        if (!string.Equals(source.Status, SaDoStatuses.Posted, StringComparison.OrdinalIgnoreCase))
        {
            SourceBootstrapMessage = $"Delivery order {requestedDoNo} must be POSTED before it can supply an invoice.";
            return;
        }

        // The invoice takes current customer defaults. Currency and address snapshots are never
        // forced from the delivery order; SearchBillableLinesAsync remains the eligibility authority.
        await ApplyCustomerAsync(source.CustCode);
        if (_disposed)
        {
            return;
        }

        if (!CurrRateValid)
        {
            SourceBootstrapMessage = "Current customer defaults do not provide a valid currency rate. Review the customer before adding source lines.";
            return;
        }

        DoPickerSearchText = requestedDoNo;
        await LoadDoPickerPageAsync(append: false);
        if (_disposed)
        {
            return;
        }

        DoPickerLines = DoPickerLines
            .Where(x => string.Equals(x.Source.DoNo, requestedDoNo, StringComparison.OrdinalIgnoreCase))
            .ToList();
        SelectedDoPickerLines = DoPickerLines;
        if (DoPickerLines.Count == 0)
        {
            var sourceCurrency = string.IsNullOrWhiteSpace(source.Currency) ? "MYR" : source.Currency;
            SourceBootstrapMessage = !string.Equals(sourceCurrency, Currency, StringComparison.OrdinalIgnoreCase)
                ? $"Delivery Order {requestedDoNo} uses {sourceCurrency}, while current customer defaults set the invoice to {Currency}. Resolve the currency mismatch before invoicing."
                : $"Delivery Order {requestedDoNo} has no remaining billable lines. It may already be fully billed.";
            return;
        }

        await AddFromDo();
        if (Lines.Count == 0)
        {
            SourceBootstrapMessage = DoPickerError ?? $"No billable lines from {requestedDoNo} could be added.";
            return;
        }

        SourceBootstrapMessage = null;
    }

    private async Task LoadSourceHeadersAsync(bool debounce)
    {
        var sequence = Interlocked.Increment(ref _sourceLookupSearchSequence);
        Interlocked.Exchange(ref _sourceLookupSearchCts, null)?.Cancel();

        var searchText = SourceLookupSearchText.Trim();
        if (searchText.Length == 0)
        {
            SourceHeaderOptions = [];
            SourceLookupError = SourceLookupSearchHint;
            SourceLookupLoading = false;
            return;
        }

        var requestCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        Interlocked.Exchange(ref _sourceLookupSearchCts, requestCts)?.Cancel();
        SourceLookupLoading = true;
        SourceLookupError = null;
        try
        {
            if (debounce)
            {
                await Task.Delay(450, requestCts.Token);
            }

            var found = new Dictionary<string, SaDocSourceHeaderOption>(StringComparer.OrdinalIgnoreCase);
            if (SourceLookupForDo)
            {
                if (!await CheckInvoiceAccessAsync(requestCts.Token)) return;
                var result = await Dos.SearchAsync(new SaDoListQuery
                {
                    SearchText = searchText,
                    Status = SaDoStatuses.Posted,
                    Skip = 0,
                    Take = 20,
                    SortDescending = true
                }, requestCts.Token);
                if (!await CheckInvoiceAccessAsync(requestCts.Token)) return;

                if (_disposed || requestCts.IsCancellationRequested || sequence != _sourceLookupSearchSequence)
                {
                    return;
                }

                if (!result.Succeeded || result.ListPage is null)
                {
                    SourceLookupError = result.ErrorMessage ?? "Unable to search posted delivery orders.";
                    SourceHeaderOptions = [];
                    return;
                }

                foreach (var row in result.ListPage.Rows)
                {
                    found.TryAdd(row.DoNo, new SaDocSourceHeaderOption(
                        row.DoNo, row.CustCode, row.CustName, row.DoDate, row.Status));
                }
            }
            else
            {
                foreach (var status in new[] { SaSoStatuses.New, SaSoStatuses.Shipped })
                {
                    if (!await CheckInvoiceAccessAsync(requestCts.Token)) return;
                    var result = await Sos.SearchAsync(new SaSoListQuery
                    {
                        SearchText = searchText,
                        Status = status,
                        Skip = 0,
                        Take = 20,
                        SortDescending = true
                    }, requestCts.Token);
                    if (!await CheckInvoiceAccessAsync(requestCts.Token)) return;

                    if (_disposed || requestCts.IsCancellationRequested || sequence != _sourceLookupSearchSequence)
                    {
                        return;
                    }

                    if (!result.Succeeded || result.ListPage is null)
                    {
                        SourceLookupError = result.ErrorMessage ?? "Unable to search sales orders.";
                        SourceHeaderOptions = [];
                        return;
                    }

                    foreach (var row in result.ListPage.Rows)
                    {
                        found.TryAdd(row.SoNo, new SaDocSourceHeaderOption(
                            row.SoNo, row.CustCode, row.CustName, row.SoDate, row.Status));
                    }
                }
            }

            SourceHeaderOptions = found.Values
                .OrderByDescending(x => x.DocumentDate)
                .ThenBy(x => x.DocumentNo, StringComparer.OrdinalIgnoreCase)
                .ToList();
            SourceLookupError = SourceHeaderOptions.Count == 0
                ? "No matching source documents were found."
                : SourceHeaderOptions.Count >= 20
                    ? SourceLookupForDo
                        ? "Showing at most 20 posted delivery orders. Refine the search to narrow the results."
                        : "Showing at most 20 matches per status. Refine the search to narrow the results."
                    : null;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (sequence == _sourceLookupSearchSequence)
            {
                SourceLookupLoading = false;
            }

            Interlocked.CompareExchange(ref _sourceLookupSearchCts, null, requestCts);
            requestCts.Dispose();
        }
    }

    private void ResetSourceLookup()
    {
        SourceLookupVisible = false;
        SourceLookupLoading = false;
        SourceLookupSearchText = string.Empty;
        SourceLookupError = null;
        SourceHeaderOptions = [];
        CancelSourceLookupSearch();
    }

    private void CancelSourceLookupSearch()
    {
        Interlocked.Increment(ref _sourceLookupSearchSequence);
        Interlocked.Exchange(ref _sourceLookupSearchCts, null)?.Cancel();
        SourceLookupLoading = false;
    }

    private void ClearAddresses()
    {
        InvName = InvAddress1 = InvAddress2 = InvAddress3 = InvAddress4 = null;
        InvCity = InvState = InvPostalCode = InvCountry = InvTel = InvFax = null;
        ShipName = ShipAddress1 = ShipAddress2 = ShipAddress3 = null;
        ShipCity = ShipState = ShipPostalCode = ShipCountry = ShipTel = ShipFax = null;
    }

    private void ClearShipToState()
    {
        _shipToLine = null;
        _shipToOptions = [];
    }

    private void WipeAllCustomerDependentFields()
    {
        CustName = null;
        InvPrefix = null;
        Currency = "MYR";
        CurrRate = 1m;
        CurrRateValid = false;
        PayCode = null;
        TaxGrCode = null;
        SalesmanCode = null;
        Remark = null;
        ClearAddresses();
        ClearShipToState();
        _taxable = null;
        _discountMethod = null;
        _decPoint = false;
        ResetSoPicker();
        ResetDoPicker();
    }

    private static string NormCustCode(string? custCode) => (custCode ?? string.Empty).Trim();

    private void ApplyDocument(SaInvoiceDocument doc)
    {
        InvNo = doc.InvNo;
        InvNoDisplay = doc.InvNo;
        InvDate = doc.InvDate;
        StatusDisplay = doc.Status;
        CustCode = doc.CustCode;
        CustName = doc.CustName;
        InvPrefix = doc.InvPrefix;
        Currency = doc.Currency ?? "MYR";
        CurrRate = doc.CurrRate;
        CurrRateValid = doc.CurrRate > 0m;
        PayCode = doc.PayCode;
        TaxGrCode = doc.TaxGrCode;
        SalesmanCode = doc.SalesmanCode;
        Dept = doc.Dept;
        ProjId = doc.ProjId;
        PoNo = doc.PoNo;
        Remark = doc.Remark;
        InvName = doc.InvName;
        InvAddress1 = doc.InvAddress1;
        InvAddress2 = doc.InvAddress2;
        InvAddress3 = doc.InvAddress3;
        InvAddress4 = doc.InvAddress4;
        InvCity = doc.InvCity;
        InvState = doc.InvState;
        InvPostalCode = doc.InvPostalCode;
        InvCountry = doc.InvCountry;
        InvTel = doc.InvTel;
        InvFax = doc.InvFax;
        InvEmail = doc.InvEmail;
        DueDate = doc.DueDate;
        BuyerTin = doc.BuyerTin;
        BuyerBrn = doc.BuyerBrn;
        ShipName = doc.ShipName;
        ShipAddress1 = doc.ShipAddress1;
        ShipAddress2 = doc.ShipAddress2;
        ShipAddress3 = doc.ShipAddress3;
        ShipCity = doc.ShipCity;
        ShipState = doc.ShipState;
        ShipPostalCode = doc.ShipPostalCode;
        ShipCountry = doc.ShipCountry;
        ShipTel = doc.ShipTel;
        ShipFax = doc.ShipFax;
        GrossAmnt = doc.GrossAmnt;
        Taxes = doc.Taxes;
        TotAmnt = doc.TotAmnt;
        ShipmentComplete = doc.ShipmentComplete;
        _hasShipment = doc.SpBatchNo is not null || doc.Shipment.Count > 0;
        _rowVersion = doc.RowVersion ?? [];
        Lines = doc.Lines.Select(SaInvoiceLineVm.FromDto).ToList();
        SyncDoNoDisplay();
        // Pack/UOM/stock-control/classification come from the persisted line — do not reload the full item master.
    }

    private void SyncDoNoDisplay()
    {
        var linkedDos = Lines
            .Select(x => (x.DoNo ?? string.Empty).Trim())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        DoNoDisplay = linkedDos.Count > 0 ? string.Join(", ", linkedDos) : string.Empty;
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
            else
            {
                ClearShipToState();
            }

            return;
        }

        if (!await CheckInvoiceAccessAsync()) return;
        var result = await Invoices.GetCustomerDefaultsAsync(code, InvDate, _cts.Token);
        if (!await CheckInvoiceAccessAsync()) return;
        // Stale check BEFORE any stamp
        if (seq != _customerApplySeq || _disposed)
        {
            return;
        }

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
        _shipToOptions = d.ShipToAddresses ?? [];

        if (!addressApply)
        {
            _shipToLine = null; // combo empty; keep saved Inv*/Ship*
            return;
        }

        if (seq != _customerApplySeq)
        {
            return;
        }

        ApplyDefaults(d);
        _shipToLine = null;
        Remark = null;
    }

    protected Task OnCustomerSelectedAsync(SaCustomerLookupRow row) =>
        OnCustCodeChanged(row.CustCode);

    protected Task OnCustomerClearedAsync() => OnCustCodeChanged(null);

    protected async Task OnCustCodeChanged(string? value)
    {
        if (_isApplyingDefaults || _disposed || !CanEditDocument)
        {
            return;
        }

        var next = NormCustCode(value);
        next = string.IsNullOrEmpty(next) ? null : next;
        if (string.Equals(CustCode, next, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // A loaded document must never be destroyed by a phantom blank: when the combo cannot resolve the
        // document's customer it raises ValueChanged(null) with no operator action, and the legacy
        // "clearing the customer wipes the document" path would silently blank the address/Tel/Fax block
        // on screen (the row keeps the values, but the next save would persist the blanks). Only a NEW
        // document keeps the silent wipe; a saved document is left untouched.
        if (next is null && !IsNewMode)
        {
            return;
        }

        // Confirm only when changing to another customer while lines exist.
        if (Lines.Count > 0 && next is not null)
        {
            _pendingCustCode = next;
            ConfirmCustChangeVisible = true;
            return;
        }

        // Clearing customer always wipes lines — no confirm (locked).
        if (Lines.Count > 0 && next is null)
        {
            Lines.Clear();
        }

        ResetSoPicker();
        ResetDoPicker();
        await ApplyCustomerAsync(next);
        RecalcDocument();
    }

    protected async Task ConfirmCustChangeAsync()
    {
        ConfirmCustChangeVisible = false;
        var next = _pendingCustCode;
        _pendingCustCode = null;
        Lines.Clear();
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

    private void ApplyDefaults(SaInvoiceCustomerDefaults d)
    {
        CustCode = d.CustCode;
        CustName = d.CustName;
        InvPrefix = d.InvPrefix;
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
        // Buyer e-Invoice identity is master data: always re-take it from the selected customer.
        // The invoice controls for these fields are read-only, and SaInvoiceService re-snapshots them
        // server-side on save, so the screen and the stored document cannot drift apart.
        InvEmail = d.InvEmail;
        BuyerTin = d.BuyerTin;
        BuyerBrn = d.BuyerBrn;

        InvName = d.InvName;
        InvAddress1 = d.InvAddress1;
        InvAddress2 = d.InvAddress2;
        InvAddress3 = d.InvAddress3;
        InvAddress4 = d.InvAddress4;
        InvCity = d.InvCity;
        InvState = d.InvState;
        InvPostalCode = d.InvPostalCode;
        InvCountry = d.InvCountry;
        InvTel = d.InvTel;
        InvFax = d.InvFax;
        ShipName = d.ShipName;
        ShipAddress1 = d.ShipAddress1;
        ShipAddress2 = d.ShipAddress2;
        ShipAddress3 = d.ShipAddress3;
        ShipCity = d.ShipCity;
        ShipState = d.ShipState;
        ShipPostalCode = d.ShipPostalCode;
        ShipCountry = d.ShipCountry;
        ShipTel = d.ShipTel;
        ShipFax = d.ShipFax;
        _shipToOptions = d.ShipToAddresses ?? [];
    }

    protected void OnShipToLineChanged(int? line)
    {
        if (!CanEditAddresses)
        {
            return;
        }

        _shipToLine = line;
        if (line is null)
        {
            // Combo cleared — Ship* unchanged (no AppShip restore)
            return;
        }

        var row = _shipToOptions.FirstOrDefault(x => x.Line == line);
        if (row is null)
        {
            _shipToLine = null; // stale Line after list refresh
            return;
        }

        StampShipFrom(row);
        MarkDirty();
    }

    private void StampShipFrom(SaCustAddressVm row)
    {
        ShipName = !string.IsNullOrWhiteSpace(row.AddName) ? row.AddName : row.DeliverTo;
        ShipAddress1 = row.Address1;
        ShipAddress2 = row.Address2;
        ShipAddress3 = row.Address3;
        // Address4 deliberately omitted — no ShipAddress4 on invoice
        ShipCity = row.City;
        ShipState = row.State;
        ShipPostalCode = row.PostalCode;
        ShipCountry = row.Country;
        ShipTel = row.Tel;
        ShipFax = row.Fax;
    }

    protected void OnShipFieldEdited()
    {
        _shipToLine = null;
        MarkDirty();
    }

    protected async Task OnInvDateChanged(DateTime newDate)
    {
        if (!CanEditDocument)
        {
            return;
        }

        var previous = InvDate;
        InvDate = newDate.Date;
        if (previous.Date != InvDate.Date && _hasShipment)
        {
            DateShipmentWarning = true;
        }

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

        if (!await CheckInvoiceAccessAsync()) return;
        var result = await Invoices.ResolveCurrencyRateAsync(Currency, InvDate, _cts.Token);
        if (!await CheckInvoiceAccessAsync()) return;
        if (_disposed)
        {
            return;
        }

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

    protected Task OnPayCodeChanged(string? value)
    {
        PayCode = value;
        OnHeaderFieldChanged();
        return Task.CompletedTask;
    }

    protected Task OnTaxGrCodeChanged(string? value)
    {
        TaxGrCode = value;
        OnHeaderFieldChanged();
        return Task.CompletedTask;
    }

    protected void OnNewLineClick()
    {
        if (!CanMutateLines)
        {
            return;
        }

        _editingLine = null;
        Interlocked.Increment(ref _priceApplySeq);
        _popupAdvancedExpanded = false;
        Popup = new SaInvoiceLineVm
        {
            // Left unset on purpose: the selected item's IvStockMaster.DefWarehouse must win, with the
            // first active warehouse as the fallback (applied in OnPopupItemSelectedAsync).
            FrWarehouse = null,
            IsInclusive = Lines.FirstOrDefault()?.IsInclusive ?? false
        };
        PopupDiscountIsAmount = false;
        PopupError = null;
        _priceBlockMessage = null;
        _autoDiscountSlots = null;
        PopupVisible = true;
    }

    protected async Task OpenSoPickerAsync()
    {
        if (!CanOpenSoPicker)
        {
            return;
        }

        SoPickerVisible = true;
        await LoadSoPickerOptionsAsync();
    }

    protected async Task OnSelectedSourceSoChangedAsync(string? soNo)
    {
        SelectedSourceSoNo = soNo;
        SelectedSoPickerLines = [];
        SoPickerLines = [];
        SoPickerError = null;

        if (string.IsNullOrWhiteSpace(SelectedSourceSoNo))
        {
            return;
        }

        var requestedSoNo = SelectedSourceSoNo;
        SoPickerLoading = true;
        try
        {
            if (!await CheckInvoiceAccessAsync()) return;
            var result = await Sos.GetBillableLinesAsync(requestedSoNo, _cts.Token);
            if (!await CheckInvoiceAccessAsync()) return;
            if (_disposed)
            {
                return;
            }

            if (!string.Equals(SelectedSourceSoNo, requestedSoNo, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!result.Succeeded)
            {
                SoPickerError = result.ErrorMessage ?? "Unable to load remaining SO lines.";
                return;
            }

            var existingKeys = Lines
                .Where(x => !x.LinkDo && !string.IsNullOrWhiteSpace(x.SoNo) && x.SoLine is not null)
                .Select(x => (SoNo: x.SoNo!, SoLine: (int)x.SoLine!.Value));
            // Grid holds exactly one selected SO; KeyFieldName=Line is unique within this collection.
            SoPickerLines = SaDocPickerLines.FilterRemainingSoLines(
                result.RemainingLines,
                requestedSoNo,
                existingKeys).ToList();
            SelectedSoPickerLines = SaDocPickerLines.SelectAllCurrent(SoPickerLines);
            if (SoPickerLines.Count == 0)
            {
                SoPickerError = "Selected sales order has no remaining billable lines (qty may be reserved on delivery orders or other draft invoices).";
            }
        }
        finally
        {
            SoPickerLoading = false;
        }
    }

    protected void OnSelectedSoPickerLinesChanged(IReadOnlyList<object> selected)
    {
        SelectedSoPickerLines = selected.OfType<SaSoLineDto>().ToList();
    }

    protected void CloseSoPicker()
    {
        SoPickerVisible = false;
    }

    protected async Task AddFromSo()
    {
        if (string.IsNullOrWhiteSpace(SelectedSourceSoNo))
        {
            SoPickerError = "Select a sales order first.";
            return;
        }

        if (SelectedSoPickerLines.Count == 0)
        {
            SoPickerError = "Select at least one sales order line.";
            return;
        }

        if (Lines.Any(x => x.LinkDo))
        {
            SoPickerError = "This invoice already has Delivery Order lines. Mixed invoices are not allowed.";
            return;
        }

        var added = 0;
        foreach (var source in SelectedSoPickerLines)
        {
            var keyExists = Lines.Any(x =>
                string.Equals(x.SoNo, SelectedSourceSoNo, StringComparison.OrdinalIgnoreCase)
                && x.SoLine == source.Line);
            if (keyExists)
            {
                continue;
            }

            Lines.Add(await ApplyItemClassificationAsync(SaInvoiceLineVm.FromSalesOrder(source, SelectedSourceSoNo)));
            added++;
        }

        if (added == 0)
        {
            SoPickerError = "All remaining lines from this sales order are already added.";
            return;
        }

        Renumber();
        Lines = Lines.ToList();
        RecalcDocument();
        Interlocked.Increment(ref _priceApplySeq);
        MarkDirty();
        StatusMessage = added == 1 ? "1 sales order line added." : $"{added} sales order lines added.";
        ResetSoPicker();
        ResetDoPicker();
    }

    protected async Task OpenDoPickerAsync()
    {
        if (!CanOpenDoPicker)
        {
            return;
        }

        DoPickerVisible = true;
        DoPickerError = null;
        DoPickerSearchText = null;
        SelectedDoPickerLines = [];
        DoPickerLines = [];
        DoPickerTotalCount = 0;
        await LoadDoPickerPageAsync(append: false);
    }

    protected Task SearchDoPickerAsync() => LoadDoPickerPageAsync(append: false);

    protected async Task OnDoPickerSearchKeyDownAsync(KeyboardEventArgs e)
    {
        if (e.Key == "Enter" && !DoPickerLoading)
        {
            await SearchDoPickerAsync();
        }
        else if (e.Key == "Escape")
        {
            CloseDoPicker();
        }
    }

    protected Task LoadMoreDoPickerAsync() => LoadDoPickerPageAsync(append: true);

    private async Task LoadDoPickerPageAsync(bool append)
    {
        if (!CanOpenDoPicker)
        {
            return;
        }

        DoPickerLoading = true;
        DoPickerError = null;
        try
        {
            if (!await CheckInvoiceAccessAsync()) return;
            var result = await Dos.SearchBillableLinesAsync(
                new SaDoBillableLinesQuery
                {
                    CustCode = CustCode!,
                    Currency = Currency,
                    SearchText = DoPickerSearchText,
                    Skip = append ? DoPickerLines.Count : 0,
                    Take = 50
                },
                _cts.Token);
            if (!await CheckInvoiceAccessAsync()) return;
            if (_disposed)
            {
                return;
            }

            if (!result.Succeeded)
            {
                DoPickerError = result.ErrorMessage ?? "Unable to load posted delivery orders.";
                if (!append)
                {
                    DoPickerLines = [];
                    SelectedDoPickerLines = [];
                    DoPickerTotalCount = 0;
                }

                return;
            }

            var existingKeys = Lines
                .Where(x => x.LinkDo && !string.IsNullOrWhiteSpace(x.DoNo) && x.DoLine is not null)
                .Select(x => (DoNo: x.DoNo!, DoLine: (int)x.DoLine!.Value));
            var filtered = SaDocPickerLines.FilterRemainingDoLines(result.BillableLines, existingKeys);
            var pageRows = filtered
                .Select(x => new SaDoBillablePickerRow { Source = x })
                .ToList();

            if (append)
            {
                var known = new HashSet<string>(
                    DoPickerLines.Select(x => x.PickerKey),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var row in pageRows.Where(x => known.Add(x.PickerKey)))
                {
                    DoPickerLines.Add(row);
                }

                DoPickerLines = DoPickerLines.ToList();
            }
            else
            {
                DoPickerLines = pageRows;
            }

            DoPickerTotalCount = result.BillableLinesTotalCount;
            SelectedDoPickerLines = SaDocPickerLines.SelectAllCurrent(DoPickerLines);
            if (DoPickerLines.Count == 0)
            {
                DoPickerError = string.IsNullOrWhiteSpace(DoPickerSearchText)
                    ? "No remaining posted delivery order lines for this customer."
                    : "No matching delivery order lines.";
            }
        }
        finally
        {
            DoPickerLoading = false;
        }
    }

    protected void OnSelectedDoPickerLinesChanged(IReadOnlyList<object> selected)
    {
        SelectedDoPickerLines = selected.OfType<SaDoBillablePickerRow>().ToList();
    }

    protected void CloseDoPicker()
    {
        DoPickerVisible = false;
    }

    protected async Task AddFromDo()
    {
        if (SelectedDoPickerLines.Count == 0)
        {
            DoPickerError = "Select at least one delivery order line.";
            return;
        }

        if (Lines.Any(x => !x.LinkDo && !string.IsNullOrWhiteSpace(x.SoNo)))
        {
            DoPickerError = "This invoice already has direct Sales Order lines. Mixed invoices are not allowed.";
            return;
        }

        var added = 0;
        foreach (var row in SelectedDoPickerLines)
        {
            var source = row.Source;
            var keyExists = Lines.Any(x =>
                x.LinkDo
                && string.Equals(x.DoNo, source.DoNo, StringComparison.OrdinalIgnoreCase)
                && x.DoLine == source.Line);
            if (keyExists)
            {
                continue;
            }

            Lines.Add(await ApplyItemClassificationAsync(SaInvoiceLineVm.FromDeliveryOrder(source)));
            added++;
        }

        if (added == 0)
        {
            DoPickerError = "All remaining delivery order lines are already added.";
            return;
        }

        Renumber();
        Lines = Lines.ToList();
        RecalcDocument();
        Interlocked.Increment(ref _priceApplySeq);
        MarkDirty();
        StatusMessage = added == 1 ? "1 delivery order line added." : $"{added} delivery order lines added.";
        ResetDoPicker();
    }

    protected void EditLine(SaInvoiceLineVm line)
    {
        if (!CanMutateLines)
        {
            return;
        }

        _editingLine = line;
        Interlocked.Increment(ref _priceApplySeq);
        _popupAdvancedExpanded = true;
        Popup = line.Clone();

        // Phase 4: as SaSo — adopt the loaded price as the override baseline when no engine price was ever
        // recorded, so a manual change on a reopened line is still governed. `??=` preserves a real
        // prior engine price when one exists.
        Popup.OriginalUnitPrice ??= line.UnitPrice;
        PopupDiscountIsAmount = Popup.ItemDiscAmount != 0m || Popup.ItemDiscAmount1 != 0m;
        PopupError = null;
        _priceBlockMessage = null;

        // Re-opening a draft line deliberately does NOT re-price it: the price is re-resolved only when
        // a pricing input actually changes, so editing an unrelated field can never silently move the
        // line to today's price. The stored slots become the baseline for that later comparison.
        _autoDiscountSlots = (Popup.ItemDiscount, Popup.ItemDiscount2, Popup.ItemDiscAmount, Popup.ItemDiscAmount1);
        PopupVisible = true;
    }

    protected void RemoveLine(SaInvoiceLineVm line)
    {
        if (!CanMutateLines)
        {
            return;
        }

        Lines.Remove(line);
        Renumber();
        RecalcDocument();
        MarkDirty();
    }

    protected Task OnPopupItemClearedAsync()
    {
        if (Popup.HasSource)
        {
            return Task.CompletedTask;
        }

        Popup.ICode = string.Empty;
        Popup.IDesc = null;
        return Task.CompletedTask;
    }

    protected async Task OnPopupItemSelectedAsync(IvStockMasterLookupRow item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (Popup.HasSource)
        {
            return;
        }

        Popup.ICode = item.ICode;
        Popup.IDesc = item.IDesc;
        Popup.StdUom = item.StdUom;
        Popup.SellingUom = item.SellingUom;
        Popup.StdPackSize = item.StdPackSize;
        Popup.StockControl = item.StockControl;
        Popup.Classification = item.Classification;
        if (!string.IsNullOrWhiteSpace(item.TaxGroup)
            && TaxGroups.Any(x => string.Equals(x.TaxGrCode, item.TaxGroup, StringComparison.OrdinalIgnoreCase)))
        {
            Popup.TaxGrCode = item.TaxGroup;
        }

        // The item's own default warehouse always wins on an item change; the first active warehouse is
        // only a fallback, so a stock-controlled line without a DefWarehouse can still be saved.
        Popup.FrWarehouse = item.DefWarehouse ?? Warehouses.FirstOrDefault()?.WarehouseCode;

        // A new item means new discount rules.
        _autoDiscountSlots = null;
        Popup.ItemDiscount = Popup.ItemDiscount2 = Popup.ItemDiscount3 = 0m;
        Popup.ItemDiscount4 = Popup.ItemDiscount5 = Popup.ItemDiscount6 = 0m;
        Popup.ItemDiscAmount = Popup.ItemDiscAmount1 = 0m;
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
        if (Popup.HasSource)
        {
            return;
        }

        Popup.IsInclusive = inclusive;
        await ResolvePopupPriceOnQtyTaxOrBasisAsync(assignDiscountSlots: false);
    }

    protected async Task OnPopupTaxChangedAsync(string? taxGrCode)
    {
        if (Popup.HasSource)
        {
            return;
        }

        Popup.TaxGrCode = taxGrCode;
        await ResolvePopupPriceOnQtyTaxOrBasisAsync(assignDiscountSlots: false);
    }

    /// <summary>
    /// Quantity, tax group, and tax basis are not live-price triggers for source-inherited,
    /// already-saved, or manually overridden lines. Item-code change still resolves.
    /// </summary>
    private async Task ResolvePopupPriceOnQtyTaxOrBasisAsync(bool assignDiscountSlots)
    {
        if (!SaLinePricingTrigger.AllowLiveResolve(
                isEditingExistingLine: _editingLine is not null,
                hasInheritedSource: Popup.HasSource,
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

        if (!await CheckInvoiceAccessAsync()) return;
        var result = await SalesRefService.ResolveLinePricingAsync(
            new SaLinePricingRequest
            {
                CustCode = CustCode!,
                ICode = Popup.ICode,
                UOM = SaLinePricingTrigger.CommercialUom(Popup.SellingUom, Popup.StdUom),
                Qty = Popup.Qty,
                DocDate = InvDate,
                DocumentCurrency = Currency,
                IClass = Popup.Classification,
                TaxPercent = ResolveTaxPercent(Popup.TaxGrCode),
                IsInclusive = Popup.IsInclusive,
                DiscountMethod = _discountMethod
            },
            _cts.Token);
        if (!await CheckInvoiceAccessAsync()) return;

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
            Popup.ItemDiscAmount1 = priced.ItemDiscAmount1;
            PopupDiscountIsAmount = priced.ItemDiscAmount != 0m || priced.ItemDiscAmount1 != 0m;
            _autoDiscountSlots = (priced.ItemDiscount, priced.ItemDiscount2, priced.ItemDiscAmount, priced.ItemDiscAmount1);
        }

        if (!string.IsNullOrWhiteSpace(_priceBlockMessage) && PopupError == _priceBlockMessage)
        {
            PopupError = null;
        }

        _priceBlockMessage = null;
    }

    /// <summary>True when the discount fields still hold exactly what the engine last assigned.</summary>
    private bool DiscountSlotsAreUntouched() =>
        _autoDiscountSlots is not { } last
        || (Popup.ItemDiscount == last.P1
            && Popup.ItemDiscount2 == last.P2
            && Popup.ItemDiscAmount == last.A1
            && Popup.ItemDiscAmount1 == last.A2);

    /// <summary>
    /// Phase 4: has the operator moved the price away from what the engine resolved? A line with no
    /// recorded engine price is NOT an override - there is nothing to compare against.
    /// </summary>
    private bool IsPriceOverridden() =>
        Popup.OriginalUnitPrice is { } resolved && resolved != Popup.UnitPrice;

    protected void OnPopupDiscountModeChanged(bool amountMode)
    {
        if (Popup.HasSource)
        {
            return;
        }

        PopupDiscountIsAmount = amountMode;
        if (amountMode)
        {
            Popup.ItemDiscount = Popup.ItemDiscount2 = Popup.ItemDiscount3 = 0m;
            Popup.ItemDiscount4 = Popup.ItemDiscount5 = Popup.ItemDiscount6 = 0m;
        }
        else
        {
            Popup.ItemDiscAmount = 0m;
            Popup.ItemDiscAmount1 = 0m;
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

        if (string.IsNullOrWhiteSpace(Popup.Classification))
        {
            PopupError = "Classification is required.";
            return;
        }

        if (Lines.Count > 0)
        {
            var expected = _editingLine?.IsInclusive ?? Lines[0].IsInclusive;
            if (Popup.IsInclusive != expected)
            {
                PopupError = "ST000032: All lines must use the same tax type (inclusive or exclusive).";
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
            var request = ToRequest();
            if (!await CheckInvoiceAccessAsync()) return;
            var result = IsNewMode
                ? await Invoices.SaveNewAsync(request, _cts.Token)
                : await Invoices.UpdateAsync(InvNo!, request, _cts.Token);
            if (!await CheckInvoiceAccessAsync()) return;
            if (_disposed)
            {
                return;
            }

            if (!HandleOperationResult(result, stayOnPage: true))
            {
                return;
            }

            _isDirty = false;
            var savedInvNo = result.Document?.InvNo ?? result.InvNo ?? InvNo;
            var savedMessage = string.IsNullOrWhiteSpace(savedInvNo)
                ? "Invoice saved."
                : $"Invoice {savedInvNo} saved.";
            if (IsNewMode)
            {
                if (string.IsNullOrWhiteSpace(savedInvNo))
                {
                    ErrorMessage = "Invoice saved, but its document number was not returned. Reload the list to continue.";
                    return;
                }

                var targetRoute = CanEditPermission
                    ? $"/sales/invoices/edit/{Uri.EscapeDataString(savedInvNo)}"
                    : $"/sales/invoices/view/{Uri.EscapeDataString(savedInvNo)}";
                PostSaveNotices.Set(targetRoute, savedMessage);
                Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(Navigation.Uri, targetRoute));
                return;
            }

            if (result.Document is not null)
            {
                ApplyDocument(result.Document);
                RecalcDocument();
            }

            PostWarnings = result.PostWarnings.ToList();
            StatusMessage = savedMessage;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task OnInvoiceNextAction()
    {
        if (!await CheckInvoiceAccessAsync()) return;
        if (NeedsInvoiceStockAllocation)
        {
            await OnAddShipmentAsync();
            return;
        }

        if (CanPostInvoice)
        {
            ConfirmPostVisible = true;
        }
        else if (_isDirty && CanPostPermission)
        {
            StatusMessage = "Save changes before posting the Invoice.";
        }
    }

    protected void CancelPost() => ConfirmPostVisible = false;

    protected async Task ConfirmPostAsync()
    {
        ConfirmPostVisible = false;
        if (!CanPostInvoice || string.IsNullOrWhiteSpace(InvNo))
        {
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            if (!await CheckInvoiceAccessAsync()) return;
            var result = await Invoices.PostAsync([InvNo], _cts.Token);
            if (!await CheckInvoiceAccessAsync()) return;
            if (_disposed)
            {
                return;
            }

            if (!HandleOperationResult(result, stayOnPage: true))
            {
                return;
            }

            Navigation.NavigateTo($"/sales/invoices/view/{Uri.EscapeDataString(InvNo)}");
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task OnAddShipmentAsync()
    {
        if (IsNewMode || string.IsNullOrWhiteSpace(InvNo))
        {
            ErrorMessage = "Save the invoice before adding shipment.";
            return;
        }

        if (IsSubmitting)
        {
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        ValidationErrors.Clear();
        try
        {
            if (_isDirty)
            {
                if (!await CheckInvoiceAccessAsync()) return;
                var saved = await Invoices.UpdateAsync(InvNo, ToRequest(), _cts.Token);
                if (!await CheckInvoiceAccessAsync()) return;
                if (_disposed)
                {
                    return;
                }

                if (!HandleOperationResult(saved, stayOnPage: true) || saved.Document is null)
                {
                    return;
                }

                ApplyDocument(saved.Document);
                _isDirty = false;
            }

            if (!await CheckInvoiceAccessAsync()) return;
            var ship = await Invoices.AddShipmentAsync(InvNo, overwriteExisting: false, _rowVersion, _cts.Token);
            if (!await CheckInvoiceAccessAsync()) return;
            if (_disposed)
            {
                return;
            }

            if (ship.RequiresConfirmation)
            {
                _shipConfirmMessage = ship.ErrorMessage ?? "Shipment already exists. Confirm to overwrite.";
                _shipConfirmToken = ship.Document?.RowVersion ?? _rowVersion;
                ConfirmShipOverwriteVisible = true;
                return;
            }

            if (!HandleOperationResult(ship, stayOnPage: true) || ship.Document is null)
            {
                return;
            }

            ApplyDocument(ship.Document);
            PostWarnings = ship.PostWarnings.ToList();
            DateShipmentWarning = false;
            if (ship.Document.ShipmentComplete)
            {
                StatusMessage = "Shipment allocated.";
            }
            else
            {
                ErrorMessage = ship.Document.Shipment.Count == 0
                    ? "ST000051: No eligible stock found. Check warehouse, tenant location, ACTIVE status, and lot date versus invoice date."
                    : "Shipment allocated with incomplete lines. Post will be blocked until complete.";
            }
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task ConfirmShipOverwriteAsync()
    {
        ConfirmShipOverwriteVisible = false;
        if (string.IsNullOrWhiteSpace(InvNo) || IsSubmitting)
        {
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        try
        {
            var token = _shipConfirmToken ?? _rowVersion;
            if (!await CheckInvoiceAccessAsync()) return;
            var ship = await Invoices.AddShipmentAsync(InvNo, overwriteExisting: true, token, _cts.Token);
            if (!await CheckInvoiceAccessAsync()) return;
            if (_disposed)
            {
                return;
            }

            if (!HandleOperationResult(ship, stayOnPage: true) || ship.Document is null)
            {
                return;
            }

            ApplyDocument(ship.Document);
            PostWarnings = ship.PostWarnings.ToList();
            DateShipmentWarning = false;
            StatusMessage = "Shipment rebuilt.";
        }
        finally
        {
            IsSubmitting = false;
            _shipConfirmToken = null;
        }
    }

    protected void CancelShipOverwrite()
    {
        ConfirmShipOverwriteVisible = false;
        _shipConfirmToken = null;
    }

    protected void OpenShipmentEditor(int line)
    {
        if (string.IsNullOrWhiteSpace(InvNo) || !_hasShipment)
        {
            return;
        }

        _shipEditLine = line;
        ShipEditorVisible = true;
    }

    protected void CloseShipmentEditor()
    {
        ShipEditorVisible = false;
        _shipEditLine = null;
    }

    protected async Task OnShipmentAccessDeniedAsync()
    {
        await CheckInvoiceAccessAsync();
        CloseShipmentEditor();
    }

    protected async Task OnShipmentAppliedAsync(SaInvoiceDocument document)
    {
        if (!await CheckInvoiceAccessAsync()) return;
        ApplyDocument(document);
        ShipEditorVisible = false;
        _shipEditLine = null;
        StatusMessage = "Shipment line updated.";
    }

    protected void OnShipmentApplyFailed((string Message, SaInvoiceDocument? Document) args)
    {
        ErrorMessage = args.Message;
        // Do not wipe editor input; SpShipmentEditor keeps submitted IssueQty.
    }

    protected Task OnCancelAsync()
    {
        if (_isDirty)
        {
            ConfirmDiscardVisible = true;
            return Task.CompletedTask;
        }

        DocumentReturnNavigation.NavigateBack(Navigation, "/sales/invoices");
        return Task.CompletedTask;
    }

    protected void OnNewInvoice()
    {
        if (!CanShowNewAction)
        {
            return;
        }

        Navigation.NavigateTo("/sales/invoices/new");
    }

    protected void OnClose() => DocumentReturnNavigation.NavigateBack(Navigation, "/sales/invoices");

    protected void OnEditFromView() => Navigation.NavigateTo($"/sales/invoices/edit/{InvNo}");

    protected void ConfirmDiscardAsync()
    {
        ConfirmDiscardVisible = false;
        _isDirty = false;
        DocumentReturnNavigation.NavigateBack(Navigation, "/sales/invoices");
    }

    protected async Task ReloadLatestAsync()
    {
        ConcurrencyVisible = false;
        if (IsNewMode || string.IsNullOrWhiteSpace(InvNo))
        {
            return;
        }

        if (!await CheckInvoiceAccessAsync()) return;
        var result = await Invoices.GetAsync(InvNo, _cts.Token);
        if (!await CheckInvoiceAccessAsync()) return;
        if (_disposed)
        {
            return;
        }

        if (!result.Succeeded || result.Document is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Unable to reload invoice.";
            return;
        }

        ApplyDocument(result.Document);
        if (IsEditMode && !string.Equals(result.Document.Status, SaInvoiceStatuses.New, StringComparison.OrdinalIgnoreCase))
        {
            ErrorMessage = $"Invoice {result.Document.InvNo} is {result.Document.Status} and cannot be edited. Showing read-only view.";
        }
        else if (IsEditMode && !CanEditPermission)
        {
            ErrorMessage = "You do not have permission to edit invoices. Showing read-only view.";
        }
        PostWarnings = result.PostWarnings.ToList();
        await ApplyCustomerDefaultsAsync(result.Document.CustCode, addressApply: false, seq: _customerApplySeq);
        RecalcDocument();
        _isDirty = false;
        ValidationErrors.Clear();
        StatusMessage = "Loaded latest version.";
    }

    protected void DismissStatus() => StatusMessage = null;

    protected void DismissError() => ErrorMessage = null;

    private bool HandleOperationResult(SaInvoiceOperationResult result, bool stayOnPage)
    {
        if (result.Succeeded)
        {
            return true;
        }

        // A previous attempt's field errors must never linger next to a different failure kind.
        if (result.ErrorKind != SaInvoiceErrorKind.Validation)
        {
            ValidationErrors.Clear();
        }

        switch (result.ErrorKind)
        {
            case SaInvoiceErrorKind.Validation:
                ValidationErrors = result.ValidationErrors.ToDictionary(
                    x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
                ErrorMessage = BuildValidationMessage(ValidationErrors, result.ErrorMessage);
                break;
            case SaInvoiceErrorKind.Concurrency:
                ConcurrencyVisible = true;
                ErrorMessage = result.ErrorMessage ?? "This invoice was changed by another user.";
                break;
            case SaInvoiceErrorKind.NotFound:
                ErrorMessage = result.ErrorMessage ?? "Invoice was not found.";
                if (!stayOnPage)
                {
                    Navigation.NavigateTo("/sales/invoices");
                }

                break;
            case SaInvoiceErrorKind.Authorization:
                ErrorMessage = result.ErrorMessage ?? "Access denied.";
                break;
            default:
                ErrorMessage = result.ErrorMessage ?? "Unable to complete the request.";
                break;
        }

        return false;
    }

    private SaInvoiceSaveRequest ToRequest() =>
        new()
        {
            InvDate = InvDate,
            CustCode = CustCode ?? string.Empty,
            Currency = Currency,
            PayCode = PayCode,
            TaxGrCode = TaxGrCode,
            SalesmanCode = SalesmanCode,
            Dept = Dept,
            ProjId = ProjId,
            PoNo = PoNo,
            Remark = Remark,
            InvName = InvName,
            InvAddress1 = InvAddress1,
            InvAddress2 = InvAddress2,
            InvAddress3 = InvAddress3,
            InvAddress4 = InvAddress4,
            InvCity = InvCity,
            InvState = InvState,
            InvPostalCode = InvPostalCode,
            InvCountry = InvCountry,
            InvTel = InvTel,
            InvFax = InvFax,
            InvEmail = InvEmail,
            BuyerTin = BuyerTin,
            BuyerBrn = BuyerBrn,
            ShipName = ShipName,
            ShipAddress1 = ShipAddress1,
            ShipAddress2 = ShipAddress2,
            ShipAddress3 = ShipAddress3,
            ShipCity = ShipCity,
            ShipState = ShipState,
            ShipPostalCode = ShipPostalCode,
            ShipCountry = ShipCountry,
            ShipTel = ShipTel,
            ShipFax = ShipFax,
            RowVersion = IsNewMode ? null : _rowVersion,
            Lines = Lines.Select(x => x.ToRequest()).ToList()
        };

    private void RecalcDocument()
    {
        SyncDoNoDisplay();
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
            Lines[i].Amount = states[i].Amount;
            Lines[i].TaxAmt = states[i].TaxAmt;
            Lines[i].NetAmount = states[i].NetAmount;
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

    protected string PriceInfoTooltip(SaInvoiceLineVm line) => SaPriceInfoPresentation.Tooltip(BuildPriceInfo(line));

    protected void OpenPriceInfo(SaInvoiceLineVm line)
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

    private SaPriceInfoContext BuildPriceInfo(SaInvoiceLineVm line)
    {
        string? sourceType = null;
        string? sourceNo = null;
        int? sourceLine = null;

        if (line.LinkDo && !string.IsNullOrWhiteSpace(line.DoNo))
        {
            sourceType = "Delivery Order";
            sourceNo = line.DoNo;
            sourceLine = line.DoLine;
        }
        else if (!string.IsNullOrWhiteSpace(line.SoNo))
        {
            sourceType = "Sales Order";
            sourceNo = line.SoNo;
            sourceLine = line.SoLine;
        }

        return new SaPriceInfoContext
        {
            DocumentType = "Invoice",
            DocumentNo = InvNoDisplay,
            LineNo = line.Line > 0 ? line.Line : null,
            CustCode = CustCode ?? string.Empty,
            ItemCode = line.ICode,
            ItemDescription = line.IDesc,
            Uom = SaLinePricingTrigger.CommercialUom(line.SellingUom, line.StdUom),
            StockUom = line.StdUom,
            Qty = line.Qty,
            DocDate = InvDate,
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
            ItemDiscAmount1 = line.ItemDiscAmount1,
            IsInclusive = line.IsInclusive,
            TaxPercent = ResolveTaxPercent(line.TaxGrCode),
            SourceDocumentType = sourceType,
            SourceDocumentNo = sourceNo,
            SourceDocumentLine = sourceLine
        };
    }

    private decimal ResolveTaxPercent(string? lineTax)
    {
        var code = string.IsNullOrWhiteSpace(lineTax) ? TaxGrCode : lineTax;
        if (string.IsNullOrWhiteSpace(code))
        {
            return 0m;
        }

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
            ValidationErrors.Clear();
        }
    }

    protected void MarkDirtyOnly() => MarkDirty();

    private async Task LoadSoPickerOptionsAsync()
    {
        SoPickerLoading = true;
        SoPickerError = null;
        SelectedSourceSoNo = null;
        SoPickerLines = [];
        SelectedSoPickerLines = [];
        try
        {
            if (!await CheckInvoiceAccessAsync()) return;
            var result = await Sos.SearchAsync(new SaSoListQuery
            {
                SearchText = CustCode,
                Skip = 0,
                Take = 50,
                SortDescending = true
            }, _cts.Token);
            if (!await CheckInvoiceAccessAsync()) return;

            if (_disposed)
            {
                return;
            }

            if (!result.Succeeded || result.ListPage is null)
            {
                SoPickerOptions = [];
                SoPickerError = result.ErrorMessage ?? "Unable to search sales orders.";
                return;
            }

            SoPickerOptions = result.ListPage.Rows
                .Where(x =>
                    string.Equals(x.CustCode, CustCode, StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(x.Status, SaSoStatuses.New, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(x.Status, SaSoStatuses.Shipped, StringComparison.OrdinalIgnoreCase)))
                .Select(x => new SaSoPickerOption(x.SoNo, x.SoDate, x.Status, x.CustPo))
                .ToList();

            if (SoPickerOptions.Count == 0)
            {
                SoPickerError = "No open sales orders were found for this customer.";
            }
        }
        finally
        {
            SoPickerLoading = false;
        }
    }

    private void ResetSoPicker()
    {
        SoPickerVisible = false;
        SoPickerLoading = false;
        SoPickerError = null;
        SelectedSourceSoNo = null;
        SoPickerLines = [];
        SelectedSoPickerLines = [];
        SoPickerOptions = [];
    }

    private void ResetDoPicker()
    {
        DoPickerVisible = false;
        DoPickerLoading = false;
        DoPickerError = null;
        DoPickerSearchText = null;
        DoPickerTotalCount = 0;
        DoPickerLines = [];
        SelectedDoPickerLines = [];
    }

    private async Task<SaInvoiceLineVm> ApplyItemClassificationAsync(SaInvoiceLineVm line)
    {
        if (!string.IsNullOrWhiteSpace(line.Classification) || string.IsNullOrWhiteSpace(line.ICode))
        {
            return line;
        }

        if (!await CheckInvoiceAccessAsync()) return line;
        var result = await InventoryLookups.ResolveItemAsync(line.ICode, _cts.Token);
        if (!await CheckInvoiceAccessAsync()) return line;
        if (result.Succeeded && result.Item is not null && !string.IsNullOrWhiteSpace(result.Item.Classification))
        {
            line.Classification = result.Item.Classification;
        }

        return line;
    }
}

public sealed class SaInvoiceLineVm
{
    public int Line { get; set; }
    public string? SoNo { get; set; }
    public short? SoLine { get; set; }
    public short? CustRel { get; set; }
    public string? CustPo { get; set; }
    public bool HasSource => !string.IsNullOrWhiteSpace(SoNo) || LinkDo;
    public string SourceDisplay => LinkDo && !string.IsNullOrWhiteSpace(DoNo)
        ? $"DO {DoNo}{(DoLine is > 0 ? $" #{DoLine.Value}" : string.Empty)}"
        : (!string.IsNullOrWhiteSpace(SoNo)
            ? $"SO {SoNo}{(SoLine is > 0 ? $" #{SoLine.Value}" : string.Empty)}"
            : string.Empty);
    public string? SoRevDisplay =>
        string.IsNullOrWhiteSpace(SoNo) ? null : (CustRel is > 0 ? CustRel.Value.ToString() : "1");
    public string? SoLineDisplay => SoLine is > 0 ? SoLine.Value.ToString() : null;
    public string? SourceDoNo => LinkDo && !string.IsNullOrWhiteSpace(DoNo) ? DoNo : null;
    public string? SourceDoLine => LinkDo && DoLine is > 0 ? DoLine.Value.ToString() : null;
    public bool LinkDo { get; set; }
    public string? DoNo { get; set; }
    public short? DoLine { get; set; }
    public decimal SoConsumedQty { get; set; }
    public string ICode { get; set; } = string.Empty;
    public string? IDesc { get; set; }
    public decimal Qty { get; set; } = 1m;
    public decimal? StdPackSize { get; set; }
    public string? StdUom { get; set; }
    /// <summary>Commercial selling UOM for live price lookup only. Not persisted on <c>SaInvoiceDetail</c>.</summary>
    public string? SellingUom { get; set; }
    public string? FrWarehouse { get; set; }
    public decimal UnitPrice { get; set; }

    /// <summary>
    /// The engine's pricing provenance for this line (plan Phase 2). Persisted on save; never used to
    /// re-derive <see cref="UnitPrice"/>. On an SO→INV or DO→INV copy it is inherited VERBATIM from the
    /// source line, never re-resolved.
    /// </summary>
    public string? PricingSource { get; set; }

    public string? PricingRef { get; set; }

    /// <summary>
    /// Phase 4: the price the ENGINE resolved, i.e. what <see cref="UnitPrice"/> was immediately after
    /// resolution. A different saved <see cref="UnitPrice"/> is an OVERRIDE and the server refuses it
    /// without <c>PRICE_OVERRIDE</c> and a reason. NULL means "no override declared".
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
    public decimal ItemDiscAmount1 { get; set; }
    public bool IsInclusive { get; set; }
    public string? TaxGrCode { get; set; }
    public string? OrderType { get; set; }
    public decimal Amount { get; set; }
    public decimal TaxAmt { get; set; }
    public decimal NetAmount { get; set; }
    public bool StockControl { get; set; } = true;
    public bool ShipmentComplete { get; set; }
    public string? Classification { get; set; }
    public string? Remarks { get; set; }

    public SaInvoiceLineVm Clone() => new()
    {
        Line = Line,
        SoNo = SoNo,
        SoLine = SoLine,
        CustRel = CustRel,
        CustPo = CustPo,
        LinkDo = LinkDo,
        DoNo = DoNo,
        DoLine = DoLine,
        SoConsumedQty = SoConsumedQty,
        ICode = ICode,
        IDesc = IDesc,
        Qty = Qty,
        StdPackSize = StdPackSize,
        StdUom = StdUom,
        SellingUom = SellingUom,
        FrWarehouse = FrWarehouse,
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
        ItemDiscAmount1 = ItemDiscAmount1,
        IsInclusive = IsInclusive,
        TaxGrCode = TaxGrCode,
        OrderType = OrderType,
        Amount = Amount,
        TaxAmt = TaxAmt,
        NetAmount = NetAmount,
            StockControl = StockControl,
            ShipmentComplete = ShipmentComplete,
            Classification = Classification,
            Remarks = Remarks
        };

    public SaInvoiceLineRequest ToRequest() =>
        new()
        {
            SoNo = SoNo,
            SoLine = SoLine,
            CustRel = CustRel,
            LinkDo = LinkDo,
            DoNo = DoNo,
            DoLine = DoLine,
            ICode = ICode,
            IDesc = IDesc,
            Qty = Qty,
            FrWarehouse = FrWarehouse,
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
            ItemDiscAmount1 = ItemDiscAmount1,
            IsInclusive = IsInclusive,
            TaxGrCode = TaxGrCode,
            OrderType = OrderType,
            Classification = Classification,
            Remarks = Remarks
        };

    public SaInvoiceLineCalcState ToCalcState() =>
        new()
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
            ItemDiscAmount1 = ItemDiscAmount1,
            IsInclusive = IsInclusive,
            OrderType = OrderType
        };

    public static SaInvoiceLineVm FromDto(SaInvoiceLineDto dto) =>
        new()
        {
            Line = dto.Line,
            SoNo = dto.SoNo,
            SoLine = dto.SoLine,
            CustRel = dto.CustRel,
            CustPo = dto.CustPo,
            LinkDo = dto.LinkDo,
            DoNo = dto.DoNo,
            DoLine = dto.DoLine,
            SoConsumedQty = dto.SoConsumedQty,
            ICode = dto.ICode,
            IDesc = dto.IDesc,
            Qty = dto.Qty,
            StdPackSize = dto.StdPackSize,
            StdUom = dto.StdUom,
            FrWarehouse = dto.FrWarehouse,
            UnitPrice = dto.UnitPrice,
            PricingSource = dto.PricingSource,
            PricingRef = dto.PricingRef,
            // Loading an EXISTING invoice must preserve its override record, or editing an unrelated
            // field would silently erase the fact that the price was overridden.
            OriginalUnitPrice = dto.OriginalUnitPrice,
            OverrideReason = dto.OverrideReason,
            ItemDiscount = dto.ItemDiscount,
            ItemDiscount2 = dto.ItemDiscount2,
            ItemDiscount3 = dto.ItemDiscount3,
            ItemDiscount4 = dto.ItemDiscount4,
            ItemDiscount5 = dto.ItemDiscount5,
            ItemDiscount6 = dto.ItemDiscount6,
            ItemDiscAmount = dto.ItemDiscAmount,
            ItemDiscAmount1 = dto.ItemDiscAmount1,
            IsInclusive = dto.IsInclusive,
            TaxGrCode = dto.TaxGrCode,
            OrderType = dto.OrderType,
            Amount = dto.Amount,
            TaxAmt = dto.TaxAmt,
            NetAmount = dto.NetAmount,
            StockControl = dto.StockControl,
            ShipmentComplete = dto.ShipmentComplete,
            Classification = dto.Classification,
            Remarks = dto.Remarks
        };

    public static SaInvoiceLineVm FromSalesOrder(SaSoLineDto dto, string soNo) =>
        new()
        {
            SoNo = soNo,
            SoLine = checked((short)dto.Line),
            CustRel = dto.CustRel,
            CustPo = dto.CustPo,
            LinkDo = false,
            DoNo = null,
            DoLine = null,
            SoConsumedQty = 0m,
            ICode = dto.ICode,
            IDesc = dto.IDesc,
            Qty = dto.RemainingBillableQty > 0m ? dto.RemainingBillableQty : dto.BalanceQty,
            StdPackSize = dto.StdPsize > 0m ? dto.StdPsize : (decimal?)null,
            StdUom = dto.StdUom,
            SellingUom = dto.SellingUom,
            FrWarehouse = dto.Warehouse,
            UnitPrice = dto.UnitPrice,
            // Plan 2.3: the provenance is COPIED from the source SO line verbatim. The invoice must
            // never re-resolve, so it keeps explaining a price the SO agreed earlier.
            PricingSource = dto.PricingSource,
            PricingRef = dto.PricingRef,
            // Phase 4 NOTE - the override declaration is deliberately NOT copied. The override was a
            // DECISION taken on the SO, and copying OriginalUnitPrice would make this invoice demand
            // PRICE_OVERRIDE from whoever bills, who never made that decision. The audit trail lives
            // on the source document; here the copied price simply becomes the new baseline.
            OriginalUnitPrice = null,
            OverrideReason = null,
            ItemDiscount = dto.ItemDiscount,
            ItemDiscount2 = dto.ItemDiscount2,
            ItemDiscount3 = dto.ItemDiscount3,
            ItemDiscount4 = dto.ItemDiscount4,
            ItemDiscount5 = dto.ItemDiscount5,
            ItemDiscount6 = dto.ItemDiscount6,
            ItemDiscAmount = dto.ItemDiscAmount,
            ItemDiscAmount1 = dto.ItemDiscAmount1,
            IsInclusive = dto.IsInclusive,
            TaxGrCode = dto.TaxGroup,
            OrderType = dto.OrderType,
            Amount = dto.Amount,
            TaxAmt = dto.TaxAmt,
            NetAmount = dto.NetAmount,
            StockControl = dto.StockControl,
            ShipmentComplete = !dto.StockControl,
            Classification = dto.Classification,
            Remarks = dto.Remarks
        };

    public static SaInvoiceLineVm FromDeliveryOrder(SaDoBillableLineDto dto) =>
        new()
        {
            SoNo = !string.IsNullOrWhiteSpace(dto.SoNo) && dto.SoLine > 0 ? dto.SoNo : null,
            SoLine = !string.IsNullOrWhiteSpace(dto.SoNo) && dto.SoLine > 0 ? dto.SoLine : null,
            CustRel = !string.IsNullOrWhiteSpace(dto.SoNo) && dto.SoLine > 0 ? dto.CustRel : null,
            CustPo = dto.CustPo,
            LinkDo = true,
            DoNo = dto.DoNo,
            DoLine = dto.Line,
            SoConsumedQty = 0m,
            ICode = dto.ICode,
            IDesc = dto.IDesc,
            Qty = dto.RemainingBillableQty,
            FrWarehouse = dto.FrWarehouse,
            UnitPrice = dto.UnitPrice,
            // Plan 2.3: copied from the billed DO line verbatim, never re-resolved.
            PricingSource = dto.PricingSource,
            PricingRef = dto.PricingRef,
            // Phase 4: same reasoning as FromSalesOrder - the override is not re-imposed on billing.
            OriginalUnitPrice = null,
            OverrideReason = null,
            ItemDiscount = dto.ItemDiscount,
            ItemDiscount2 = dto.ItemDiscount2,
            ItemDiscount3 = dto.ItemDiscount3,
            ItemDiscount4 = dto.ItemDiscount4,
            ItemDiscount5 = dto.ItemDiscount5,
            ItemDiscount6 = dto.ItemDiscount6,
            ItemDiscAmount = dto.ItemDiscAmount,
            ItemDiscAmount1 = dto.ItemDiscAmount1,
            IsInclusive = dto.IsInclusive,
            TaxGrCode = dto.TaxGroup,
            OrderType = dto.OrderType,
            // Display / live-price UOM only. Invoice PrepareLines uses the DO frozen pack, not this UOM.
            StdUom = dto.StdUom,
            SellingUom = dto.SellingUom,
            StockControl = dto.StockControl,
            ShipmentComplete = true,
            Classification = null,
            Remarks = null
        };
}
