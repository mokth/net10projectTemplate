using DevExpress.Blazor;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.UI.Inventory.Lookups;
using ErpWeb.UI.Sales.Lookups;
using ErpWeb.UI.Components.Pages;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;

namespace ErpWeb.UI.Sales.Transactions;

public partial class SaSo : CommercialPageBase, IDisposable
{
    [Parameter] public string Mode { get; set; } = string.Empty;
    [Parameter] public string? SoNo { get; set; }
    [Parameter] public int? CustRel { get; set; }

    [Inject] private ISaSoService Sos { get; set; } = default!;
    [Inject] private ISaCustLookupService Lookups { get; set; } = default!;
    [Inject] private ISaSalesRefService SalesRefService { get; set; } = default!;
    [Inject] private ICurrentDateService Dates { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private EntryPostSaveNoticeService PostSaveNotices { get; set; } = default!;

    protected string? StatusMessage;
    protected bool IsLoading = true;
    protected bool LoadFailed;
    protected bool IsSubmitting;
    protected bool PopupVisible;
    protected bool ConfirmDiscardVisible;
    protected bool ConfirmCustChangeVisible;
    protected bool ConcurrencyVisible;
    protected string? PopupError;
    protected bool CanAddPermission;
    protected bool CanEditPermission;
    protected bool CanCreateDoPermission;
    protected string SoNoDisplay = "AUTO";
    protected short CustRelDisplay = 1;
    protected short LastCustRelDisplay = 1;
    protected bool IsCurrentDocument = true;
    protected string StatusDisplay = SaSoStatuses.New;
    protected string FulfillmentStatusDisplay = SaDualStatuses.None;
    protected string BillingStatusDisplay = SaDualStatuses.None;
    protected DateTime SoDate;
    protected string? CustCode;
    protected string? CustName;
    protected string? Prefix;
    protected string Currency = "MYR";
    protected decimal CurrRate = 1m;
    protected bool CurrRateValid;
    protected string? TaxGrCode;
    protected string? SalesRep;
    protected string? PayCode;
    protected string? CustPo;
    protected string? Ref1;
    protected string? ProjId;
    protected string? Remarks;
    protected string? RevisionReason;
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
    protected string? ShipName;
    protected string? ShipAddress1;
    protected string? ShipAddress2;
    protected string? ShipAddress3;
    protected string? ShipAddress4;
    protected string? ShipCity;
    protected string? ShipState;
    protected string? ShipPostalCode;
    protected string? ShipCountry;
    protected string? ShipTel;
    protected string? ShipFax;
    protected decimal GrossAmnt;
    protected decimal Taxes;
    protected decimal TotAmnt;
    protected int ActiveTabIndex;
    protected Dictionary<string, string> ValidationErrors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private SaSoLineVm? _editingLine;
    private SaCustomerPicker? _customerPicker;
    private IvStockMasterPicker? _quickAddItemPicker;
    private DxSpinEdit<decimal>? _quickAddQtyEditor;
    private string? _pendingNavigationUrl;
    private bool _quickAddActive;
    private bool _linePopupOpen;
    private bool _popupAdvancedExpanded;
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
    /// because the alternative — the legacy <c>?? 0m</c> seed — silently sells the item for RM 0.00.
    /// </summary>
    private string? _priceBlockMessage;

    private SaPriceInfoContext? _priceInfoContext;
    private bool _priceInfoVisible;

    /// <summary>
    /// The discount slots the ENGINE last wrote. Used to tell an untouched auto-assigned discount from
    /// one the user has since edited, so re-resolving never clobbers a manual entry.
    /// </summary>
    private (decimal P1, decimal P2, decimal A1, decimal A2)? _autoDiscountSlots;
    private int? _shipToLine;
    private IReadOnlyList<SaCustAddressVm> _shipToOptions = [];
    private CancellationTokenSource _cts = new();

    protected List<SaSoLineVm> Lines { get; set; } = [];
    protected List<SaSoRevisionHistoryRow> Revisions { get; set; } = [];
    protected IReadOnlyList<SaSoDeliveryRequestTrace> DeliveryRequests { get; set; } = [];
    protected List<IvWarehouseLookupRow> Warehouses { get; set; } = [];
    protected List<SaSoTaxGroupLookupRow> TaxGroups { get; set; } = [];
    protected List<IvCodeLookupRow> SalesReps { get; set; } = [];
    protected List<IvCodeLookupRow> PayCodes { get; set; } = [];
    protected List<IvCodeLookupRow> Projects { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Countries { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> States { get; set; } = [];
    protected IReadOnlyList<SaCustAddressVm> ShipToOptions => _shipToOptions;
    protected int? ShipToLine => _shipToLine;
    protected SaSoLineVm Popup { get; set; } = new();
    protected bool PopupDiscountIsAmount { get; set; }
    protected bool ShowPopupAdvanced => _popupAdvancedExpanded || PopupAdvancedRequired;
    protected bool PopupAdvancedRequired =>
        !string.IsNullOrWhiteSpace(PopupError)
        || !string.IsNullOrWhiteSpace(_priceBlockMessage)
        || ValidationErrors.Keys.Any(key => key.StartsWith("Lines[", StringComparison.OrdinalIgnoreCase))
        || IsPriceOverridden()
        || IsPopupDrControlled
        || QuickAddNeedsFullEditor;
    protected string PopupAdvancedToggleText => PopupAdvancedRequired
        ? "Details expanded for review"
        : ShowPopupAdvanced ? "Fewer details" : "More details";

    protected bool IsNewMode => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsEditMode => string.Equals(Mode, "edit", StringComparison.OrdinalIgnoreCase);
    protected bool IsReviseMode => string.Equals(Mode, "revise", StringComparison.OrdinalIgnoreCase);
    protected bool IsViewMode => string.Equals(Mode, "view", StringComparison.OrdinalIgnoreCase);
    protected bool IsShippedStatus => string.Equals(StatusDisplay, SaSoStatuses.Shipped, StringComparison.OrdinalIgnoreCase);
    protected bool IsClosedStatus => string.Equals(StatusDisplay, SaSoStatuses.Closed, StringComparison.OrdinalIgnoreCase);
    protected bool IsSupersededStatus => string.Equals(StatusDisplay, SaSoStatuses.Superseded, StringComparison.OrdinalIgnoreCase);
    protected bool IsHistoricalRevision => !IsCurrentDocument || IsSupersededStatus;
    protected bool IsReadOnlyPresentation => IsViewMode || IsClosedStatus || LoadFailed;
    protected bool CanEditDocument => !LoadFailed && (IsNewMode || IsEditMode || IsReviseMode) && !IsViewMode && !IsClosedStatus && !IsHistoricalRevision;
    protected bool IsCleanEditMode => IsEditMode && !_isDirty && CanEditDocument;
    protected bool CanShowNewAction =>
        !LoadFailed
        && !IsSubmitting
        && CanAddPermission
        && (IsCleanEditMode || (IsViewMode && _openedFromPostSave));
    protected bool HasUnsavedChanges => _isDirty && CanEditDocument && !IsSubmitting;

    /// <summary>
    /// Phase 4: may this user move a line price away from the price the engine resolved? Without it the
    /// price control renders READ-ONLY. The server enforces the same rule, so this only governs what
    /// the operator can attempt, never what is accepted.
    /// </summary>
    protected bool CanOverridePrice { get; set; }

    protected bool CanEditCustomer => CanEditDocument && !IsShippedStatus && !HasActiveDeliveryRequest;
    protected bool HasActiveDeliveryRequest => DeliveryRequests.Any(x => x.IsActive);
    protected bool CanEditProject => CanEditDocument && !HasActiveDeliveryRequest;
    protected bool CanEditAddresses => CanEditDocument && !string.IsNullOrWhiteSpace(CustCode);
    protected bool CanEditFromView =>
        !LoadFailed
        && IsViewMode
        && CanEditPermission
        && !IsClosedStatus
        && !IsHistoricalRevision
        && !string.IsNullOrWhiteSpace(SoNo);
    protected bool CanShowCreateDoAction =>
        !LoadFailed
        && !string.IsNullOrWhiteSpace(SoNo)
        && IsCurrentDocument
        && !IsHistoricalRevision
        && (string.Equals(StatusDisplay, SaSoStatuses.New, StringComparison.OrdinalIgnoreCase)
            || string.Equals(StatusDisplay, SaSoStatuses.Shipped, StringComparison.OrdinalIgnoreCase))
        && CanCreateDoPermission;
    protected bool CreateDoActionEnabled => CanShowCreateDoAction && !_isDirty && !IsSubmitting;
    protected string CreateDoActionHint => _isDirty
        ? "Save changes before creating the Delivery Order."
        : "Start a delivery order with the current remaining SO quantities.";
    protected string PageHeading => IsNewMode ? "New sales order" : IsEditMode ? "Edit sales order" : IsReviseMode ? "Revise sales order" : "View sales order";
    protected string ModeChip => IsNewMode ? "New" : IsEditMode ? "Edit" : IsReviseMode ? "Revise" : "View";
    protected string LineCountLabel => Lines.Count == 1 ? "1 line" : $"{Lines.Count} lines";
    protected string FooterHint => BuildFooterHint();
    protected bool ShowRevisionReason => IsReviseMode || !string.IsNullOrWhiteSpace(RevisionReason);
    protected bool HasCustomer => !string.IsNullOrWhiteSpace(CustCode);
    protected bool CanMutateLines => CanEditDocument && HasCustomer && CurrRateValid && !IsSubmitting;
    protected bool CanQuickAdd =>
        CanMutateLines
        && !PopupVisible
        && _editingLine is null
        && !string.IsNullOrWhiteSpace(Popup.ICode)
        && Popup.OrderQty > 0m
        && !QuickAddNeedsFullEditor;
    protected bool QuickAddNeedsFullEditor =>
        !string.IsNullOrWhiteSpace(_priceBlockMessage)
        || IsPriceOverridden()
        || (Popup.StockControl && string.IsNullOrWhiteSpace(Popup.Warehouse))
        || string.Equals(Popup.MfgType, "MAKE", StringComparison.OrdinalIgnoreCase)
        || (TaxGroupRequired && string.IsNullOrWhiteSpace(Popup.TaxGrCode))
        || (Lines.Count > 0 && Popup.IsInclusive != Lines[0].IsInclusive);
    protected string QuickAddReviewMessage => !string.IsNullOrWhiteSpace(_priceBlockMessage)
        ? _priceBlockMessage
        : Popup.StockControl && string.IsNullOrWhiteSpace(Popup.Warehouse)
            ? "Choose a warehouse in the full line editor before adding this stock item."
            : string.Equals(Popup.MfgType, "MAKE", StringComparison.OrdinalIgnoreCase)
                ? "Review the production and delivery details in the full line editor."
                : TaxGroupRequired && string.IsNullOrWhiteSpace(Popup.TaxGrCode)
                    ? "Review the line tax group in the full line editor."
                    : "Review this line in the full editor before adding it.";
    protected string QuickAddSummary => string.IsNullOrWhiteSpace(Popup.ICode)
        ? "Select an item to resolve price and defaults."
        : $"Unit price {Currency} {Popup.UnitPrice:n4} · {Popup.Warehouse ?? "No warehouse"} · {Popup.TaxGrCode ?? "No tax group"}";
    protected bool TaxGroupRequired => _taxable == true;
    protected bool CanSave =>
        CanEditDocument
        && !IsSubmitting
        && (IsNewMode || IsReviseMode || _isDirty)
        && Lines.Count > 0
        && HasCustomer
        && CurrRateValid
        && !string.IsNullOrWhiteSpace(PayCode)
        && !string.IsNullOrWhiteSpace(CustPo)
        && (!TaxGroupRequired || !string.IsNullOrWhiteSpace(TaxGrCode));
    protected bool IsEditingLine => _editingLine is not null;
    protected bool IsPopupDrControlled => IsDeliveryRequestControlled(_editingLine);
    protected string PopupTitle => IsEditingLine ? "Edit line" : "Add line";

    protected void TogglePopupAdvanced()
    {
        if (!PopupAdvancedRequired)
        {
            _popupAdvancedExpanded = !_popupAdvancedExpanded;
        }
    }
    protected string PopupPrimaryText => IsEditingLine ? "Update line" : "Add line";
    protected decimal PopupAllocatedFloor =>
        _editingLine is null
            ? 0m
            : Math.Max(
                Math.Max(
                    _editingLine.DeliveredQty,
                    Math.Max(_editingLine.InvoicedQty, _editingLine.ShippedQty)),
                ActiveDrSalesQtyFloor(_editingLine));
    protected bool PopupInclusiveLocked =>
        Lines.Count > 1 || (_editingLine is null && Lines.Count > 0);
    protected SaInvoiceLineCalcState PopupCalc => BuildPopupCalc();

    protected override Task OnPageInitializedAsync() => Task.CompletedTask;

    protected override async Task OnParametersSetAsync()
    {
        if (!await CheckCommercialPageAsync()) return;
        await base.OnParametersSetAsync();
        var key = $"{Mode}:{SoNo}:{CustRel}";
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
        _cts.Cancel();
        _cts.Dispose();
    }

    private async Task LoadAsync()
    {
        if (!await CheckCommercialPageAsync()) return;
        IsLoading = true;
        LoadFailed = false;
        ErrorMessage = null;
        StatusMessage = null;
        ValidationErrors.Clear();
        ResetSoFields();
        ConfirmDiscardVisible = false;
        ConfirmCustChangeVisible = false;
        ConcurrencyVisible = false;
        _isDirty = false;
        _openedFromPostSave = false;
        _pendingCustCode = null;
        _pendingNavigationUrl = null;
        PopupVisible = false;

        CanAddPermission = await AccessRights.CanAsync(MenuCodes.SalesOrder, PermissionCodes.Add);
        CanEditPermission = await AccessRights.CanAsync(MenuCodes.SalesOrder, PermissionCodes.Edit);
        _canAddSoFields = CanAddPermission;
        CanCreateDoPermission = await AccessRights.CanAsync(MenuCodes.SalesDeliveryOrder, PermissionCodes.Add);
        // Phase 4: without this the price control is read-only. The SERVER enforces the same rule, so
        // this only governs what the operator can attempt, not what is accepted.
        CanOverridePrice = await AccessRights.CanAsync(MenuCodes.SalesOrder, PermissionCodes.PriceOverride);
        var lookups = await Sos.GetLookupsAsync(_cts.Token);
        if (_disposed)
        {
            return;
        }

        if (lookups.Succeeded)
        {
            Warehouses = lookups.Warehouses.ToList();
            TaxGroups = lookups.TaxGroups.ToList();
            PayCodes = lookups.PayCodes.ToList();
            Projects = lookups.Projects.ToList();
        }

        Countries = await Lookups.ListCountriesForAssignmentAsync(_cts.Token);
        States = await Lookups.ListStatesForAssignmentAsync(_cts.Token);
        // Ungated lookup on purpose: ISaSalesRefService.ListSalesRepsAsync requires the SA_SALES_REP
        // menu ACCESS, so a sales-document user without that menu would get an EMPTY salesman picker
        // and could not see (or keep) the customer's salesman default. Same rule as SaCustEntry.
        SalesReps = (await Lookups.ListSalesRepsForAssignmentAsync(_cts.Token)).ToList();

        if (_disposed)
        {
            return;
        }

        if (IsNewMode)
        {
            ResetNewDocument();
            if (lookups.Succeeded && _canAddSoFields) LoadNewSoFields(lookups.SoFieldDefinitions);
            IsLoading = false;
            return;
        }

        var result = IsReviseMode
            ? await Sos.GetReviseDraftAsync(SoNo ?? string.Empty, _cts.Token)
            : IsViewMode && CustRel is { } revision
                ? await Sos.GetAsync(SoNo ?? string.Empty, checked((short)revision), _cts.Token)
                : await Sos.GetAsync(SoNo ?? string.Empty, _cts.Token);
        if (_disposed)
        {
            return;
        }

        if (!result.Succeeded || result.Document is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Sales order was not found.";
            if (result.ErrorKind == SaSoErrorKind.NotFound)
            {
                Navigation.NavigateTo("/sales/sales-orders");
                IsLoading = false;
                return;
            }

            LoadFailed = true;
            SoNoDisplay = string.IsNullOrWhiteSpace(SoNo) ? "AUTO" : SoNo;
            IsLoading = false;
            return;
        }

        ApplyDocument(result.Document);
        if (IsEditMode && !CanEditPermission && !string.IsNullOrWhiteSpace(result.Document.SoNo))
        {
            Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(
                Navigation.Uri, $"/sales/sales-orders/view/{Uri.EscapeDataString(result.Document.SoNo)}"));
            IsLoading = false;
            return;
        }
        await ApplyCustomerDefaultsAsync(result.Document.CustCode, addressApply: false, seq: _customerApplySeq);
        RecalcDocument();
        ResetQuickAddDraft();
        if (PostSaveNotices.TryConsume(Navigation, out var savedNotice))
        {
            StatusMessage = savedNotice;
            _openedFromPostSave = true;
        }
        IsLoading = false;
    }

    private void ResetNewDocument()
    {
        SoNo = null;
        SoNoDisplay = "AUTO";
        CustRelDisplay = 1;
        LastCustRelDisplay = 1;
        IsCurrentDocument = true;
        StatusDisplay = SaSoStatuses.New;
        FulfillmentStatusDisplay = SaDualStatuses.None;
        BillingStatusDisplay = SaDualStatuses.None;
        SoDate = Dates.Today.Date;
        CustCode = null;
        CustName = null;
        Prefix = null;
        Currency = "MYR";
        CurrRate = 1m;
        CurrRateValid = false;
        TaxGrCode = null;
        SalesRep = null;
        PayCode = null;
        CustPo = null;
        Ref1 = null;
        ProjId = null;
        Remarks = null;
        RevisionReason = null;
        ClearAddresses();
        ClearShipToState();
        Lines = [];
        Revisions = [];
        DeliveryRequests = [];
        GrossAmnt = 0m;
        Taxes = 0m;
        TotAmnt = 0m;
        _rowVersion = [];
        _discountMethod = null;
        _decPoint = false;
        _taxable = null;
        ResetQuickAddDraft();
    }

    private void ClearAddresses()
    {
        InvName = InvAddress1 = InvAddress2 = InvAddress3 = InvAddress4 = null;
        InvCity = InvState = InvPostalCode = InvCountry = InvTel = InvFax = null;
        ShipName = ShipAddress1 = ShipAddress2 = ShipAddress3 = ShipAddress4 = null;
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
        Prefix = null;
        Currency = "MYR";
        CurrRate = 1m;
        CurrRateValid = false;
        TaxGrCode = null;
        SalesRep = null;
        PayCode = null;
        CustPo = null;
        Ref1 = null;
        ProjId = null;
        Remarks = null;
        ClearAddresses();
        ClearShipToState();
        _taxable = null;
        _discountMethod = null;
        _decPoint = false;
    }

    private static string NormCustCode(string? custCode) => (custCode ?? string.Empty).Trim();

    private void ApplyDocument(SaSoDocument doc)
    {
        LoadSoFields(doc);
        SoNo = doc.SoNo;
        SoNoDisplay = doc.SoNo;
        CustRelDisplay = doc.CustRel;
        LastCustRelDisplay = doc.LastCustRel;
        IsCurrentDocument = doc.IsCurrent;
        SoDate = doc.SoDate;
        StatusDisplay = doc.Status;
        FulfillmentStatusDisplay = string.IsNullOrWhiteSpace(doc.FulfillmentStatus)
            ? SaDualStatuses.None
            : doc.FulfillmentStatus;
        BillingStatusDisplay = string.IsNullOrWhiteSpace(doc.BillingStatus)
            ? SaDualStatuses.None
            : doc.BillingStatus;
        CustCode = doc.CustCode;
        CustName = doc.CustName;
        Prefix = doc.Prefix;
        Currency = doc.Currency ?? "MYR";
        CurrRate = doc.CurrRate;
        CurrRateValid = doc.CurrRate > 0m;
        TaxGrCode = doc.TaxGrCode;
        SalesRep = doc.SalesRep;
        PayCode = doc.PayCode;
        CustPo = doc.CustPo;
        Ref1 = doc.Ref1;
        ProjId = doc.ProjId;
        Remarks = doc.Remarks;
        RevisionReason = doc.RevisionReason;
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
        ShipName = doc.ShipName;
        ShipAddress1 = doc.ShipAddress1;
        ShipAddress2 = doc.ShipAddress2;
        ShipAddress3 = doc.ShipAddress3;
        ShipAddress4 = doc.ShipAddress4;
        ShipCity = doc.ShipCity;
        ShipState = doc.ShipState;
        ShipPostalCode = doc.ShipPostalCode;
        ShipCountry = doc.ShipCountry;
        ShipTel = doc.ShipTel;
        ShipFax = doc.ShipFax;
        GrossAmnt = doc.GrossAmnt;
        Taxes = doc.Taxes;
        TotAmnt = doc.TotAmnt;
        _rowVersion = doc.RowVersion ?? [];
        Revisions = doc.Revisions.ToList();
        DeliveryRequests = doc.DeliveryRequests ?? [];
        Lines = doc.Lines.Select(SaSoLineVm.FromDto).ToList();
        // Pack/UOM/stock-control come from the persisted line — do not reload the full item master.
    }

    private async Task ApplyCustomerDefaultsAsync(string? custCode, bool addressApply, int seq)
    {
        if (!await CheckCommercialPageAsync()) return;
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

        var result = await Sos.GetCustomerDefaultsAsync(code, SoDate, _cts.Token);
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
            _shipToLine = null;
            return;
        }

        if (seq != _customerApplySeq)
        {
            return;
        }

        ApplyDefaults(d);
        _shipToLine = null;
        Remarks = null;
    }

    protected Task OnCustomerSelectedAsync(SaCustomerLookupRow row) =>
        OnCustCodeChanged(row.CustCode);

    protected Task OnCustomerClearedAsync() => OnCustCodeChanged(null);

    protected async Task OnCustCodeChanged(string? value)
    {
        if (_isApplyingDefaults || _disposed || !CanEditCustomer)
        {
            return;
        }

        var next = NormCustCode(value);
        next = string.IsNullOrEmpty(next) ? null : next;
        if (string.Equals(CustCode, next, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Explicit clear only — smart lookup never emits null for an invalid typed replacement.
        if (next is null && !IsNewMode)
        {
            return;
        }

        if (Lines.Count > 0 && next is not null)
        {
            _pendingCustCode = next;
            ConfirmCustChangeVisible = true;
            return;
        }

        if (Lines.Count > 0 && next is null)
        {
            Lines.Clear();
        }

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
        _customerPicker?.ResetToCommitted();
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

    private void ApplyDefaults(SaSoCustomerDefaults d)
    {
        CustCode = d.CustCode;
        CustName = d.CustName;
        Prefix = null;
        Currency = d.Currency ?? "MYR";
        CurrRate = d.CurrRate;
        CurrRateValid = d.CurrRateValid;
        // A taxable customer must always end up with a usable header tax group: when the customer has no
        // tax group configured, fall back to the first record of the (TaxGrCode-ordered) dropdown.
        TaxGrCode = string.IsNullOrWhiteSpace(d.TaxGrCode)
            ? TaxGroups.FirstOrDefault()?.TaxGrCode
            : d.TaxGrCode;
        SalesRep = d.SalesRep;
        PayCode = d.PayCode;
        _taxable = d.Taxable;
        _discountMethod = d.DiscountMethod;
        _decPoint = d.DecPoint == true;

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
        ShipAddress4 = d.ShipAddress4;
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
            return;
        }

        var row = _shipToOptions.FirstOrDefault(x => x.Line == line);
        if (row is null)
        {
            _shipToLine = null;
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
        ShipAddress4 = row.Address4;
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

    protected async Task OnSoDateChanged(DateTime newDate)
    {
        if (!CanEditDocument)
        {
            return;
        }

        SoDate = newDate.Date;
        await RefreshFxAsync();
        MarkDirty();
        RecalcDocument();
    }

    private async Task RefreshFxAsync()
    {
        if (!await CheckCommercialPageAsync()) return;
        if (string.IsNullOrWhiteSpace(Currency))
        {
            CurrRateValid = false;
            return;
        }

        var result = await Sos.ResolveCurrencyRateAsync(Currency, SoDate, _cts.Token);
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
        if (!CanMutateLines)
        {
            return;
        }

        ResetQuickAddDraft();
        _quickAddActive = false;
        _linePopupOpen = true;
        PopupVisible = true;
    }

    private void ResetQuickAddDraft()
    {
        _editingLine = null;
        Interlocked.Increment(ref _priceApplySeq);
        _popupAdvancedExpanded = false;
        Popup = new SaSoLineVm
        {
            // Left unset on purpose: the selected item's IvStockMaster.DefWarehouse must win, with the
            // first active warehouse as the fallback (applied in OnPopupItemSelectedAsync).
            Warehouse = null,
            OrderQty = 1m,
            DeliveryDate = SoDate.Date,
            IsInclusive = Lines.FirstOrDefault()?.IsInclusive ?? false
        };
        PopupDiscountIsAmount = false;
        PopupError = null;
        _priceBlockMessage = null;
        _autoDiscountSlots = null;
        _quickAddActive = true;
    }

    protected async Task OnQuickAddItemSelectedAsync(IvStockMasterLookupRow item)
    {
        _quickAddActive = true;
        await OnPopupItemSelectedAsync(item);
        if (_disposed)
        {
            return;
        }

        if (QuickAddNeedsFullEditor)
        {
            _popupAdvancedExpanded = true;
            PopupError = QuickAddReviewMessage;
            _linePopupOpen = true;
            PopupVisible = true;
            return;
        }

        await InvokeAsync(StateHasChanged);
        await Task.Yield();
        if (_quickAddQtyEditor is not null)
        {
            await _quickAddQtyEditor.FocusAsync();
        }
    }

    protected Task OnQuickAddDeliveryDateChanged(DateTime? date)
    {
        Popup.DeliveryDate = date?.Date;
        return Task.CompletedTask;
    }

    protected async Task OnQuickAddQuantityKeyDown(KeyboardEventArgs args)
    {
        if (string.Equals(args.Key, "Enter", StringComparison.Ordinal))
        {
            await OnQuickAddAsync();
        }
    }

    protected async Task OnQuickAddAsync()
    {
        if (!CanMutateLines || _editingLine is not null)
        {
            return;
        }

        if (!CanQuickAdd)
        {
            if (string.IsNullOrWhiteSpace(Popup.ICode))
            {
                return;
            }

            PopupError = QuickAddNeedsFullEditor
                ? QuickAddReviewMessage
                : Popup.OrderQty <= 0m
                    ? "Order quantity must be greater than zero."
                    : "Review this line before adding it.";
            _linePopupOpen = true;
            PopupVisible = true;
            return;
        }

        _quickAddActive = true;
        await OnPopupSave();
    }

    protected void EditLine(SaSoLineVm line)
    {
        if (!CanMutateLines)
        {
            return;
        }

        _editingLine = line;
        Interlocked.Increment(ref _priceApplySeq);
        _popupAdvancedExpanded = true;
        Popup = line.Clone();

        // Phase 4: an EXISTING line has no stored engine baseline unless it was ALREADY overridden, so
        // adopt the price the document already carried as the baseline. Without this, changing the price
        // on a reopened line would not be an override at all — no reason demanded, nothing recorded.
        // `??=` keeps a real prior engine price when one exists, instead of overwriting it with the
        // overridden value and losing the original.
        Popup.OriginalUnitPrice ??= line.UnitPrice;
        PopupDiscountIsAmount = Popup.ItemDiscAmount != 0m || Popup.ItemDiscAmount1 != 0m;
        PopupError = null;
        _priceBlockMessage = null;

        // Re-opening a DRAFT line deliberately does NOT re-price it: the price is re-resolved only when
        // a pricing input actually changes, so editing an unrelated field can never silently move the
        // line to today's price. The stored slots become the baseline for that later comparison.
        _autoDiscountSlots = (Popup.ItemDiscount, Popup.ItemDiscount2, Popup.ItemDiscAmount, Popup.ItemDiscAmount1);
        _linePopupOpen = true;
        PopupVisible = true;
    }

    protected void CloseLinePopup()
    {
        _linePopupOpen = false;
        PopupVisible = false;
        ResetQuickAddDraft();
    }

    protected void OnLinePopupClosed()
    {
        if (!_linePopupOpen)
        {
            return;
        }

        _linePopupOpen = false;
        PopupVisible = false;
        ResetQuickAddDraft();
    }

    protected void RemoveLine(SaSoLineVm line)
    {
        if (!CanDeleteLine(line))
        {
            return;
        }

        Lines.Remove(line);
        RecalcDocument();
        MarkDirty();
    }

    protected bool CanDeleteLine(SaSoLineVm line) =>
        CanMutateLines
        && !IsDeliveryRequestControlled(line)
        && !(IsShippedStatus && line.ShippedQty > 0m);

    protected bool IsDeliveryRequestControlled(SaSoLineVm? line) =>
        line is not null
        && line.Line > 0
        && DeliveryRequests.Any(x =>
            x.IsActive
            && x.CustRel == line.CustRel
            && x.SoLine == line.Line);

    private decimal ActiveDrSalesQtyFloor(SaSoLineVm line)
    {
        if (!IsDeliveryRequestControlled(line))
        {
            return 0m;
        }

        var productionQty = DeliveryRequests
            .Where(x => x.IsActive && x.CustRel == line.CustRel && x.SoLine == line.Line)
            .Sum(x => x.AllocatedProductionQty);
        if (productionQty <= SaProductionDemandRules.QuantityTolerance)
        {
            return 0m;
        }

        var factor = SaProductionDemandRules.ResolveFrozenStdFactor(
            line.StdPackSize ?? 0m,
            line.OrderQty,
            line.StdQty);
        return factor is decimal resolved
            ? SaProductionDemandRules.ToSalesQty(productionQty, resolved)
            : 0m;
    }

    protected Task OnPopupItemClearedAsync()
    {
        // Clearing the picker must also clear the previous pricing failure. Otherwise a failed
        // resolution leaves the Add line button disabled even after the operator starts a new line.
        Interlocked.Increment(ref _priceApplySeq);
        ClearPopupPriceBlock();
        Popup.ICode = string.Empty;
        Popup.IDesc = null;
        Popup.StdUom = null;
        Popup.SellingUom = null;
        Popup.StdPackSize = null;
        Popup.StdQty = 0m;
        Popup.Classification = null;
        Popup.MfgType = "BUY";
        Popup.ActiveProductionDefinitionCount = 0;
        Popup.ProductionDemandState = SaProductionDemandRules.StockOrPurchased;
        Popup.PricingSource = null;
        Popup.PricingRef = null;
        Popup.OriginalUnitPrice = null;
        Popup.OverrideReason = null;
        Popup.UnitPrice = 0m;
        return Task.CompletedTask;
    }

    protected async Task OnPopupItemSelectedAsync(IvStockMasterLookupRow item)
    {
        if (!await CheckCommercialPageAsync()) return;
        ArgumentNullException.ThrowIfNull(item);

        // A new item is a new pricing attempt. Do not carry a previous item's block/error into it.
        ClearPopupPriceBlock();
        Popup.ICode = item.ICode;
        Popup.IDesc = item.IDesc;
        Popup.StdUom = item.StdUom;
        Popup.SellingUom = item.SellingUom;
        Popup.StdPackSize = item.StdPackSize;
        Popup.StdQty = 0m;
        Popup.StockControl = item.StockControl;
        Popup.Classification = item.Classification;
        Popup.MfgType = string.IsNullOrWhiteSpace(item.MfgType) ? "BUY" : item.MfgType;
        Popup.ActiveProductionDefinitionCount = 0;
        Popup.ProductionDemandState = SaProductionDemandRules.DetermineState(Popup.MfgType, 0);

        if (string.Equals(Popup.MfgType, "MAKE", StringComparison.OrdinalIgnoreCase))
        {
            var productionInfo = await Sos.GetProductionDemandInfoAsync(item.ICode, _cts.Token);
            if (productionInfo.Succeeded && productionInfo.ProductionDemandInfo is not null)
            {
                Popup.MfgType = productionInfo.ProductionDemandInfo.MfgType;
                Popup.ActiveProductionDefinitionCount = productionInfo.ProductionDemandInfo.ActiveDefinitionCount;
                Popup.ProductionDemandState = productionInfo.ProductionDemandInfo.ProductionDemandState;
            }
            else
            {
                StatusMessage = "Production setup status could not be loaded; the line may still be saved and will be rechecked by the server.";
            }
        }

        if (!string.IsNullOrWhiteSpace(item.TaxGroup)
            && TaxGroups.Any(x => string.Equals(x.TaxGrCode, item.TaxGroup, StringComparison.OrdinalIgnoreCase)))
        {
            Popup.TaxGrCode = item.TaxGroup;
        }

        // The item's own default warehouse always wins on an item change; the first active warehouse is
        // only a fallback, so a stock-controlled line without a DefWarehouse can still be saved.
        Popup.Warehouse = item.DefWarehouse ?? Warehouses.FirstOrDefault()?.WarehouseCode;

        // A new item means new discount rules: drop the previous auto-assignment so the engine may
        // repopulate the slots for THIS item.
        _autoDiscountSlots = null;
        Popup.ItemDiscount = Popup.ItemDiscount2 = Popup.ItemDiscount3 = 0m;
        Popup.ItemDiscount4 = Popup.ItemDiscount5 = Popup.ItemDiscount6 = 0m;
        Popup.ItemDiscAmount = Popup.ItemDiscAmount1 = 0m;
        PopupDiscountIsAmount = false;

        // NOTE: UnitPrice is deliberately NOT seeded from item.SellingPrice here. The server engine
        // decides it, and a missing price must block rather than become RM 0.00.
        await ResolvePopupPriceAsync(assignDiscountSlots: true);
    }

    protected string ProductionDemandLabel(SaSoLineVm line) => line.ProductionDemandState switch
    {
        SaProductionDemandRules.AutoProduction => "Production",
        SaProductionDemandRules.SetupRequired => "Setup required",
        SaProductionDemandRules.InternalPhantom => "Internal",
        _ => "Stock"
    };

    protected string ProductionDemandHint(SaSoLineVm line)
    {
        return line.ProductionDemandState switch
        {
            SaProductionDemandRules.AutoProduction => "Manufactured item — eligible for production planning.",
            SaProductionDemandRules.SetupRequired => "Manufacturing setup incomplete — no ACTIVE Product Definition.",
            SaProductionDemandRules.InternalPhantom => "Internal / phantom item — not direct customer production demand.",
            _ => "Stock / purchased item"
        };
    }

    protected static bool IsMakeWithoutDeliveryDate(SaSoLineVm line) =>
        string.Equals(line.MfgType, "MAKE", StringComparison.OrdinalIgnoreCase)
        && line.DeliveryDate is null;

    protected async Task OnPopupQuantityChangedAsync(decimal qty)
    {
        Popup.OrderQty = qty;
        await ResolvePopupPriceOnQtyTaxOrBasisAsync(assignDiscountSlots: true);
    }

    /// <summary>
    /// Toggling the basis changes the STORED price, so the price is re-resolved. The discount slots are
    /// left untouched: the user may have edited them, and the document engine recomputes the effective
    /// discount from the slots on every recalculation anyway.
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
    /// Quantity, tax group, and tax basis are not live-price triggers for already-saved or
    /// manually overridden lines. Item-code change still resolves.
    /// </summary>
    private async Task ResolvePopupPriceOnQtyTaxOrBasisAsync(bool assignDiscountSlots)
    {
        if (!SaLinePricingTrigger.AllowLiveResolve(
                isEditingExistingLine: _editingLine is not null,
                hasInheritedSource: false,
                isManualOverride: IsPriceOverridden()))
        {
            Interlocked.Increment(ref _priceApplySeq);
            return;
        }

        ClearPopupPriceBlock();
        await ResolvePopupPriceAsync(assignDiscountSlots);
    }

    /// <summary>
    /// A failed engine resolve can still be completed by an operator who has PRICE_OVERRIDE: the
    /// operator supplies a positive price and the normal override-reason rule records why it was used.
    /// Without this explicit callback, the old two-way binding changed <c>UnitPrice</c> but left the
    /// engine failure in <c>_priceBlockMessage</c>, so Add Line stayed disabled forever.
    /// </summary>
    protected Task OnPopupUnitPriceChangedAsync(decimal unitPrice)
    {
        Popup.UnitPrice = unitPrice;

        if (!CanOverridePrice)
        {
            return Task.CompletedTask;
        }

        // A manual price entered after a failed resolve uses zero as the synthetic engine baseline.
        // This keeps the existing permission/reason policy active instead of silently bypassing it.
        if (Popup.OriginalUnitPrice == 0m && Popup.PricingSource is null)
        {
            if (unitPrice <= 0m)
            {
                _priceBlockMessage = "Enter a positive unit price when no system price is available.";
                PopupError = _priceBlockMessage;
            }
            else
            {
                ClearPopupPriceBlock();
            }

            return Task.CompletedTask;
        }

        if (!string.IsNullOrWhiteSpace(_priceBlockMessage) && unitPrice > 0m)
        {
            Popup.OriginalUnitPrice = 0m;
            ClearPopupPriceBlock();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// The single call site for line pricing. Stages 1-3 run server-side; stage 4 stays in
    /// <see cref="RecalcDocument"/>. Every trigger (item, quantity, basis, tax) funnels through here.
    /// </summary>
    private async Task ResolvePopupPriceAsync(bool assignDiscountSlots)
    {
        if (!await CheckCommercialPageAsync()) return;
        if (string.IsNullOrWhiteSpace(Popup.ICode) || string.IsNullOrWhiteSpace(CustCode))
        {
            ClearPopupPriceBlock();
            return;
        }

        var seq = Interlocked.Increment(ref _priceApplySeq);

        var uom = SaLinePricingTrigger.CommercialUom(Popup.SellingUom, Popup.StdUom);

        var result = await SalesRefService.ResolveLinePricingAsync(
            new SaLinePricingRequest
            {
                CustCode = CustCode!,
                ICode = Popup.ICode,
                UOM = uom,
                Qty = Popup.OrderQty,
                DocDate = SoDate,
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
            // it must not keep a stale override baseline either — there is nothing left to compare to.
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
        // Phase 4: a fresh resolution REBASES the override. The engine has just produced an
        // authoritative price, so any override recorded against the previous one is meaningless.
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

        // Clear a previous engine block, but never a user-facing validation message.
        if (!string.IsNullOrWhiteSpace(_priceBlockMessage) && PopupError == _priceBlockMessage)
        {
            PopupError = null;
        }

        _priceBlockMessage = null;
    }

    /// <summary>
    /// Clears only the UI-side pricing block. The server remains authoritative: the next pricing
    /// attempt will restore the block if the new item/quantity/basis still has no valid price.
    /// </summary>
    private void ClearPopupPriceBlock()
    {
        var previousBlock = _priceBlockMessage;
        _priceBlockMessage = null;

        // Preserve a different validation message, but remove the stale pricing message that caused
        // the button to be disabled.
        if (!string.IsNullOrWhiteSpace(previousBlock)
            && string.Equals(PopupError, previousBlock, StringComparison.Ordinal))
        {
            PopupError = null;
        }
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
    /// recorded engine price is NOT an override — there is nothing to compare against, and inventing a
    /// requirement there would block ordinary entry (an older client, or a line typed without a resolve).
    /// </summary>
    private bool IsPriceOverridden() =>
        Popup.OriginalUnitPrice is { } resolved && resolved != Popup.UnitPrice;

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
            Popup.ItemDiscAmount1 = 0m;
        }
    }

    protected async Task OnPopupSave()
    {
        var quickAdd = _quickAddActive;
        if (!TrySavePopupLine())
        {
            if (quickAdd)
            {
                _linePopupOpen = true;
                PopupVisible = true;
            }

            return;
        }

        _linePopupOpen = false;
        PopupVisible = false;
        ResetQuickAddDraft();
        if (!quickAdd)
        {
            _quickAddActive = false;
            return;
        }

        await InvokeAsync(StateHasChanged);
        await Task.Yield();
        if (_quickAddItemPicker is not null)
        {
            await _quickAddItemPicker.FocusAsync();
        }
    }

    private bool TrySavePopupLine()
    {
        if (string.IsNullOrWhiteSpace(Popup.ICode))
        {
            PopupError = "Item is required.";
            return false;
        }

        if (Popup.OrderQty <= 0m)
        {
            PopupError = "Order quantity must be greater than zero.";
            return false;
        }

        // The engine refused to price this line. Saving it would persist a price the pricing rules
        // never produced (the legacy defect was RM 0.00).
        if (!string.IsNullOrWhiteSpace(_priceBlockMessage))
        {
            if (CanOverridePrice && Popup.UnitPrice > 0m)
            {
                // Keep the server-side override declaration explicit even if the user committed the
                // spin editor and clicked before its final render cycle cleared the UI block.
                Popup.OriginalUnitPrice = 0m;
                ClearPopupPriceBlock();
            }
            else
            {
                PopupError = _priceBlockMessage;
                return false;
            }
        }

        // Phase 4: a price moved away from the resolved one is an override and needs a reason. Checked
        // here for a clear message; the SERVER enforces the same rule and the permission.
        if (IsPriceOverridden() && string.IsNullOrWhiteSpace(Popup.OverrideReason))
        {
            PopupError = SaPriceOverridePolicy.ReasonRequiredMessage;
            return false;
        }

        if (_editingLine is not null && Popup.OrderQty < PopupAllocatedFloor)
        {
            PopupError = $"Order quantity cannot be lower than allocated quantity {PopupAllocatedFloor:n4}.";
            return false;
        }

        if (Popup.Etd is { } etd && Popup.Eta is { } eta && etd.Date > eta.Date)
        {
            PopupError = "ETD cannot be after ETA.";
            return false;
        }

        if (Popup.Eta is { } etaDate && Popup.DeliveryDate is { } deliveryDate && etaDate.Date > deliveryDate.Date)
        {
            PopupError = "ETA cannot be after delivery date.";
            return false;
        }

        Popup.DeliveryDate = Popup.DeliveryDate?.Date;
        Popup.Etd = Popup.Etd?.Date;
        Popup.Eta = Popup.Eta?.Date;

        if (Lines.Count > 0)
        {
            var expected = _editingLine?.IsInclusive ?? Lines[0].IsInclusive;
            if (Popup.IsInclusive != expected)
            {
                PopupError = "ST000032: All lines must use the same tax type (inclusive or exclusive).";
                return false;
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

        RecalcDocument();
        MarkDirty();
        return true;
    }

    protected async Task OnSaveAsync()
    {
        if (!await CheckCommercialPageAsync()) return;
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
            var result = IsNewMode
                ? await Sos.SaveNewAsync(request, _cts.Token)
                : IsReviseMode
                    ? await Sos.ReviseAsync(SoNo!, request, _cts.Token)
                    : await Sos.UpdateAsync(SoNo!, request, _cts.Token);
            if (_disposed)
            {
                return;
            }

            if (!HandleOperationResult(result, stayOnPage: true))
            {
                return;
            }

            _isDirty = false;
            var savedSoNo = result.Document?.SoNo ?? result.SoNo ?? SoNo;
            if (string.IsNullOrWhiteSpace(savedSoNo))
            {
                ErrorMessage = "Sales order saved, but its document number was not returned. Reload the list to continue.";
                return;
            }

            var savedMessage = $"Sales order {savedSoNo} saved.";
            if (IsNewMode || IsReviseMode)
            {
                var targetRoute = CanEditPermission
                    ? $"/sales/sales-orders/edit/{Uri.EscapeDataString(savedSoNo)}"
                    : $"/sales/sales-orders/view/{Uri.EscapeDataString(savedSoNo)}";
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

    protected void OnCreateDeliveryOrder()
    {
        if (!CanCreateDoPermission || string.IsNullOrWhiteSpace(SoNo))
        {
            return;
        }

        if (_isDirty)
        {
            StatusMessage = "Save changes before creating the Delivery Order.";
            return;
        }

        if (!IsCurrentDocument
            || IsHistoricalRevision
            || (!string.Equals(StatusDisplay, SaSoStatuses.New, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(StatusDisplay, SaSoStatuses.Shipped, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        Navigation.NavigateTo($"/sales/delivery-orders/new?sourceSo={Uri.EscapeDataString(SoNo)}");
    }

    protected Task OnCancelAsync()
    {
        if (_isDirty && CanEditDocument)
        {
            _pendingNavigationUrl = null;
            ConfirmDiscardVisible = true;
            return Task.CompletedTask;
        }

        DocumentReturnNavigation.NavigateBack(Navigation, "/sales/sales-orders");
        return Task.CompletedTask;
    }

    protected void OnNewSo()
    {
        if (!CanShowNewAction)
        {
            return;
        }

        Navigation.NavigateTo("/sales/sales-orders/new");
    }

    protected void OnBeforeInternalNavigation(LocationChangingContext context)
    {
        if (!HasUnsavedChanges)
        {
            return;
        }

        context.PreventNavigation();
        _pendingNavigationUrl = context.TargetLocation;
        ConfirmDiscardVisible = true;
        StateHasChanged();
    }

    protected void KeepEditing()
    {
        ConfirmDiscardVisible = false;
        _pendingNavigationUrl = null;
    }

    protected void OnClose() => DocumentReturnNavigation.NavigateBack(Navigation, "/sales/sales-orders");

    protected void NavigateDeliveryRequest(long uid) =>
        Navigation.NavigateTo($"/sales/delivery-requests/view/{uid}");

    protected void OnEditFromView() => Navigation.NavigateTo($"/sales/sales-orders/edit/{SoNo}");

    protected void NavigateRevisionView(short custRel) =>
        Navigation.NavigateTo($"/sales/sales-orders/view/{SoNoDisplay}/{custRel}");

    protected void ConfirmDiscardAsync()
    {
        ConfirmDiscardVisible = false;
        _isDirty = false;
        var target = _pendingNavigationUrl;
        _pendingNavigationUrl = null;
        if (!string.IsNullOrWhiteSpace(target))
        {
            Navigation.NavigateTo(target);
            return;
        }

        DocumentReturnNavigation.NavigateBack(Navigation, "/sales/sales-orders");
    }

    private string BuildFooterHint()
    {
        var baseText = IsReadOnlyPresentation
            ? LineCountLabel
            : IsCleanEditMode
                ? $"No unsaved changes · {LineCountLabel}"
                : $"{(_isDirty ? "Unsaved changes" : "Ready")} · {LineCountLabel}";

        if (!CanEditDocument || IsSubmitting || CanSave || IsCleanEditMode)
        {
            return baseText;
        }

        var missing = new List<string>(5);
        if (!HasCustomer)
        {
            missing.Add("Customer");
        }
        else if (!CurrRateValid)
        {
            missing.Add("valid FX rate");
        }

        if (string.IsNullOrWhiteSpace(PayCode))
        {
            missing.Add("Payment term");
        }

        if (TaxGroupRequired && string.IsNullOrWhiteSpace(TaxGrCode))
        {
            missing.Add("Tax group");
        }

        if (string.IsNullOrWhiteSpace(CustPo))
        {
            missing.Add("Cust PO");
        }

        if (Lines.Count == 0)
        {
            missing.Add("at least 1 line");
        }

        return missing.Count == 0
            ? baseText
            : $"{baseText} · Required to save: {string.Join(", ", missing)}";
    }

    protected async Task ReloadLatestAsync()
    {
        if (!await CheckCommercialPageAsync()) return;
        ConcurrencyVisible = false;
        if (IsNewMode || string.IsNullOrWhiteSpace(SoNo))
        {
            return;
        }

        var result = await Sos.GetAsync(SoNo, _cts.Token);
        if (_disposed)
        {
            return;
        }

        if (!result.Succeeded || result.Document is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Unable to reload sales order.";
            return;
        }

        ApplyDocument(result.Document);
        await ApplyCustomerDefaultsAsync(result.Document.CustCode, addressApply: false, seq: _customerApplySeq);
        RecalcDocument();
        _isDirty = false;
        ValidationErrors.Clear();
        StatusMessage = "Loaded latest version.";
    }

    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;

    private bool HandleOperationResult(SaSoOperationResult result, bool stayOnPage)
    {
        if (result.Succeeded)
        {
            return true;
        }

        // A previous attempt's field errors must never linger next to a different failure kind.
        if (result.ErrorKind != SaSoErrorKind.Validation)
        {
            ValidationErrors.Clear();
        }

        switch (result.ErrorKind)
        {
            case SaSoErrorKind.Validation:
                ValidationErrors = result.ValidationErrors.ToDictionary(
                    x => x.Key,
                    x => x.Value,
                    StringComparer.OrdinalIgnoreCase);
                ErrorMessage = BuildValidationMessage(ValidationErrors, result.ErrorMessage);
                break;
            case SaSoErrorKind.Concurrency:
                ConcurrencyVisible = true;
                ErrorMessage = result.ErrorMessage ?? "This sales order was changed by another user.";
                break;
            case SaSoErrorKind.NotFound:
                ErrorMessage = result.ErrorMessage ?? "Sales order was not found.";
                if (!stayOnPage)
                {
                    Navigation.NavigateTo("/sales/sales-orders");
                }

                break;
            case SaSoErrorKind.Authorization:
                ErrorMessage = result.ErrorMessage ?? "Access denied.";
                break;
            default:
                ErrorMessage = result.ErrorMessage ?? "Unable to complete the request.";
                break;
        }

        return false;
    }

    private SaSoSaveRequest ToRequest() =>
        new()
        {
            SoDate = SoDate,
            CustCode = CustCode ?? string.Empty,
            CustPo = CustPo,
            Ref1 = Ref1,
            ProjId = ProjId,
            Currency = Currency,
            PayCode = PayCode,
            TaxGrCode = TaxGrCode,
            SalesRep = SalesRep,
            Remarks = Remarks,
            ShipName = ShipName,
            ShipAddress1 = ShipAddress1,
            ShipAddress2 = ShipAddress2,
            ShipAddress3 = ShipAddress3,
            ShipAddress4 = ShipAddress4,
            ShipCity = ShipCity,
            ShipState = ShipState,
            ShipPostalCode = ShipPostalCode,
            ShipCountry = ShipCountry,
            ShipTel = ShipTel,
            ShipFax = ShipFax,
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
            RevisionReason = IsReviseMode ? RevisionReason : null,
            SoFieldPatches = BuildSoFieldPatches(),
            CustRel = IsNewMode || !SoFieldDrafts.Any(d => d.Changed) ? null : _soFieldSourceRevision,
            RowVersion = IsNewMode ? null : _rowVersion,
            // New docs: send Line=0 so create does not treat display row numbers as existing PKs.
            // Edit docs: keep persisted Line values for update matching.
            Lines = Lines.Select(x =>
            {
                var line = x.ToRequest();
                if (IsNewMode)
                {
                    line.Line = 0;
                }

                return line;
            }).ToList()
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

    protected string PriceInfoTooltip(SaSoLineVm line) => SaPriceInfoPresentation.Tooltip(BuildPriceInfo(line));

    protected void OpenPriceInfo(SaSoLineVm line)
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

    private SaPriceInfoContext BuildPriceInfo(SaSoLineVm line) => new()
    {
        DocumentType = "Sales Order",
        DocumentNo = SoNoDisplay,
        LineNo = line.Line > 0 ? line.Line : null,
        CustCode = CustCode ?? string.Empty,
        ItemCode = line.ICode,
        ItemDescription = line.IDesc,
        Uom = SaLinePricingTrigger.CommercialUom(line.SellingUom, line.StdUom),
        StockUom = line.StdUom,
        Qty = line.OrderQty,
        DocDate = SoDate,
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
        TaxPercent = ResolveTaxPercent(line.TaxGrCode)
    };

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

public sealed class SaSoLineVm
{
    public Guid ClientKey { get; set; } = Guid.NewGuid();
    public int Line { get; set; }
    public short CustRel { get; set; } = 1;
    public string ICode { get; set; } = string.Empty;
    public string? IDesc { get; set; }
    public string? CustICode { get; set; }
    public decimal OrderQty { get; set; } = 1m;
    public decimal ShippedQty { get; set; }
    public decimal BalanceQty { get; set; }
    public decimal DeliveredQty { get; set; }
    public decimal InvoicedQty { get; set; }
    /// <summary>R3: written off by a DO force-close.</summary>
    public decimal WrittenOffQty { get; set; }
    public decimal? StdPackSize { get; set; }
    public decimal StdQty { get; set; }
    public string? SellingUom { get; set; }
    public string? StdUom { get; set; }
    public string? Warehouse { get; set; }
    public decimal UnitPrice { get; set; }

    /// <summary>
    /// The engine's pricing provenance for this line (plan Phase 2). Set when the price is resolved,
    /// persisted on save, and never used to re-derive <see cref="UnitPrice"/>.
    /// </summary>
    public string? PricingSource { get; set; }

    public string? PricingRef { get; set; }

    /// <summary>
    /// Phase 4: the price the ENGINE resolved, i.e. what <see cref="UnitPrice"/> was immediately after
    /// resolution. If the saved <see cref="UnitPrice"/> differs, that is an OVERRIDE and the server
    /// refuses it without <c>PRICE_OVERRIDE</c> and a reason. NULL means "no override declared".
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
    public decimal Amount { get; set; }
    public decimal TaxAmt { get; set; }
    public decimal NetAmount { get; set; }
    public string? OrderType { get; set; }
    public bool StockControl { get; set; } = true;
    public string? Classification { get; set; }
    public string MfgType { get; set; } = "BUY";
    public int ActiveProductionDefinitionCount { get; set; }
    public string ProductionDemandState { get; set; } = SaProductionDemandRules.StockOrPurchased;
    public string? Remarks { get; set; }
    public DateTime? DeliveryDate { get; set; }
    public DateTime? Eta { get; set; }
    public DateTime? Etd { get; set; }

    public SaSoLineVm Clone() => new()
    {
        ClientKey = ClientKey,
        Line = Line,
        CustRel = CustRel,
        ICode = ICode,
        IDesc = IDesc,
        CustICode = CustICode,
        OrderQty = OrderQty,
        ShippedQty = ShippedQty,
        BalanceQty = BalanceQty,
        DeliveredQty = DeliveredQty,
        InvoicedQty = InvoicedQty,
        WrittenOffQty = WrittenOffQty,
        StdPackSize = StdPackSize,
        StdQty = StdQty,
        SellingUom = SellingUom,
        StdUom = StdUom,
        Warehouse = Warehouse,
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
        Amount = Amount,
        TaxAmt = TaxAmt,
        NetAmount = NetAmount,
        OrderType = OrderType,
        StockControl = StockControl,
        Classification = Classification,
        MfgType = MfgType,
        ActiveProductionDefinitionCount = ActiveProductionDefinitionCount,
        ProductionDemandState = ProductionDemandState,
        Remarks = Remarks,
        DeliveryDate = DeliveryDate,
        Eta = Eta,
        Etd = Etd
    };

    public SaSoLineRequest ToRequest() =>
        new()
        {
            Line = Line,
            ICode = ICode,
            IDesc = IDesc,
            CustICode = CustICode,
            OrderQty = OrderQty,
            Warehouse = Warehouse,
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
            Remarks = Remarks,
            DeliveryDate = DeliveryDate,
            Eta = Eta,
            Etd = Etd
        };

    public SaInvoiceLineCalcState ToCalcState() =>
        new()
        {
            Line = Line,
            Qty = OrderQty,
            UnitPrice = UnitPrice,
            ItemDiscount = ItemDiscount,
            ItemDiscount2 = ItemDiscount2,
            ItemDiscount3 = ItemDiscount3,
            ItemDiscount4 = ItemDiscount4,
            ItemDiscount5 = ItemDiscount5,
            ItemDiscount6 = ItemDiscount6,
            ItemDiscAmount = ItemDiscAmount,
            ItemDiscAmount1 = ItemDiscAmount1,
            IsInclusive = IsInclusive
        };

    public static SaSoLineVm FromDto(SaSoLineDto dto) =>
        new()
        {
            ClientKey = Guid.NewGuid(),
            Line = dto.Line,
            CustRel = dto.CustRel,
            ICode = dto.ICode,
            IDesc = dto.IDesc,
            CustICode = dto.CustICode,
            OrderQty = dto.OrderQty,
            ShippedQty = dto.ShippedQty,
            BalanceQty = dto.BalanceQty,
            DeliveredQty = dto.DeliveredQty,
            InvoicedQty = dto.InvoicedQty,
            WrittenOffQty = dto.WrittenOffQty,
            StdPackSize = dto.StdPsize > 0m ? dto.StdPsize : (decimal?)null,
            StdQty = dto.StdQty,
            SellingUom = dto.SellingUom,
            StdUom = dto.StdUom,
            Warehouse = dto.Warehouse,
            UnitPrice = dto.UnitPrice,
            PricingSource = dto.PricingSource,
            PricingRef = dto.PricingRef,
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
            TaxGrCode = dto.TaxGroup,
            Amount = dto.Amount,
            TaxAmt = dto.TaxAmt,
            NetAmount = dto.NetAmount,
            OrderType = dto.OrderType,
            StockControl = dto.StockControl,
            Classification = dto.Classification,
            MfgType = string.IsNullOrWhiteSpace(dto.MfgType) ? "BUY" : dto.MfgType,
            ActiveProductionDefinitionCount = dto.ActiveProductionDefinitionCount,
            ProductionDemandState = string.IsNullOrWhiteSpace(dto.ProductionDemandState)
                ? SaProductionDemandRules.StockOrPurchased
                : dto.ProductionDemandState,
            Remarks = dto.Remarks,
            DeliveryDate = dto.DeliveryDate,
            Eta = dto.Eta,
            Etd = dto.Etd
        };
}
