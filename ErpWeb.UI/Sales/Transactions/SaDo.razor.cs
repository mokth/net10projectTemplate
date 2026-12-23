using DevExpress.Blazor;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.UI.Components.Pages;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;

namespace ErpWeb.UI.Sales.Transactions;

public partial class SaDo : CommercialPageBase, IDisposable
{
    private Task<bool> CheckDoAccessAsync(CancellationToken cancellationToken = default) =>
        _disposed ? Task.FromResult(false) : CheckMappedPageAsync(ExtensionPageRoute.SalesDeliveryOrderMenu, ExtensionPageRoute.EntryScreenKind, cancellationToken);

    [Parameter] public string Mode { get; set; } = string.Empty;
    [Parameter] public string? DoNo { get; set; }
    [SupplyParameterFromQuery(Name = "sourceSo")]
    public string? SourceSoNo { get; set; }

    [Inject] private ISaDoService Dos { get; set; } = default!;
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
    protected bool SoPickerVisible;
    protected bool SoPickerLoading;
    protected bool ConfirmDiscardVisible;
    protected bool ConfirmCustChangeVisible;
    protected bool ConfirmShipOverwriteVisible;
    protected bool ShipEditorVisible;
    protected bool ConcurrencyVisible;
    protected string? PopupError;
    protected string? SoPickerError;
    protected bool CanAddPermission;
    protected bool CanEditPermission;
    protected bool CanPostPermission;
    protected bool CanCreateInvoicePermission;
    protected string DoNoDisplay = "AUTO";
    protected string StatusDisplay = SaDoStatuses.New;
    protected DateTime DoDate;
    protected string? CustCode;
    protected string? CustName;
    protected string? Prefix;
    protected string Currency = "MYR";
    protected decimal CurrRate = 1m;
    protected bool CurrRateValid;
    protected string? TaxGrCode;
    protected string? SalesRep;
    protected string? Ref1;
    protected string? ProjId;
    protected string? PayCode;
    protected string? Remarks;
    protected string? ShipVia;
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
    protected bool NeedsShipment;
    protected int ActiveTabIndex;
    protected Dictionary<string, string> ValidationErrors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private SaDoLineVm? _editingLine;
    private bool _popupAdvancedExpanded;
    private string? _loadedKey;
    private bool _isDirty;
    private bool _openedFromPostSave;
    private bool _disposed;
    private bool _isApplyingDefaults;
    private bool _hasShipment;
    private string? _pendingCustCode;
    private string? _pendingNavigationUrl;
    private string? _discountMethod;
    private bool _decPoint;
    private bool? _taxable;
    private byte[] _rowVersion = [];
    private int _customerApplySeq;

    /// <summary>Sequence guard for price resolution; a slow first response must not win over a newer one.</summary>
    private int _priceApplySeq;

    /// <summary>
    /// Non-null when the engine refused to price the line. While it is set the popup Save is blocked,
    /// because the alternative — the legacy <c>?? 0m</c> seed — silently ships the item for RM 0.00.
    /// </summary>
    private string? _priceBlockMessage;

    /// <summary>Operator-facing provenance of the resolved price, e.g. "Customer item price (MOQ=100)".</summary>
    private string? _priceHint;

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

    protected List<SaDoLineVm> Lines { get; set; } = [];
    protected List<IvWarehouseLookupRow> Warehouses { get; set; } = [];
    protected List<SaDoTaxGroupLookupRow> TaxGroups { get; set; } = [];
    protected List<IvCodeLookupRow> SalesReps { get; set; } = [];
    protected List<IvCodeLookupRow> PayCodes { get; set; } = [];
    protected List<IvCodeLookupRow> Projects { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Countries { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> States { get; set; } = [];
    protected IReadOnlyList<SaCustAddressVm> ShipToOptions => _shipToOptions;
    protected int? ShipToLine => _shipToLine;
    protected SaDoLineVm Popup { get; set; } = new();
    protected bool PopupDiscountIsAmount { get; set; }
    protected List<SaSoPickerOption> SoPickerOptions { get; set; } = [];
    protected List<SaSoLineDto> SoPickerLines { get; set; } = [];
    /// <summary>Typed selection. Grid event boundary maps <c>IReadOnlyList&lt;object&gt;</c> via <see cref="OnSelectedSoPickerLinesChanged"/>.</summary>
    protected IReadOnlyList<SaSoLineDto> SelectedSoPickerLines { get; set; } = [];
    protected string? SelectedSourceSoNo { get; set; }

    protected bool SoSourcePickerVisible;
    protected bool SoSourceLoading;
    protected string SoSourceSearchText = string.Empty;
    protected string? SoSourceError;
    protected List<SaDocSourceHeaderOption> SoSourceResults { get; set; } = [];
    protected string? SourceBootstrapMessage;
    protected bool ConfirmPostVisible;

    private string? _sourceBootstrapAppliedFor;
    private int _soSourceSearchSequence;
    private CancellationTokenSource? _soSourceSearchCts;

    protected bool IsNewMode => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsEditMode => string.Equals(Mode, "edit", StringComparison.OrdinalIgnoreCase);
    protected bool IsViewMode => !IsNewMode && !IsEditMode;
    protected bool IsPostedStatus => string.Equals(StatusDisplay, SaDoStatuses.Posted, StringComparison.OrdinalIgnoreCase);
    protected bool CanEditDocument =>
        !LoadFailed
        && (IsNewMode || IsEditMode)
        && !IsViewMode
        && string.Equals(StatusDisplay, SaDoStatuses.New, StringComparison.OrdinalIgnoreCase)
        && (IsNewMode ? CanAddPermission : CanEditPermission);
    protected bool IsReadOnlyPresentation => IsViewMode || LoadFailed || !CanEditDocument;
    protected bool IsCleanEditMode => IsEditMode && !_isDirty && CanEditDocument;
    protected bool CanShowNewAction =>
        !LoadFailed
        && !IsSubmitting
        && CanAddPermission
        && (IsCleanEditMode || (IsViewMode && _openedFromPostSave));
    protected bool HasUnsavedChanges => _isDirty && CanEditDocument && !IsSubmitting;
    protected bool CanEditAddresses =>
        CanEditDocument
        && string.Equals(StatusDisplay, SaDoStatuses.New, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(CustCode);
    protected bool CanEditFromView =>
        !LoadFailed
        && IsViewMode
        && CanEditPermission
        && string.Equals(StatusDisplay, SaDoStatuses.New, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(DoNo);
    protected string PageHeading => IsNewMode ? "New delivery order" : IsEditMode ? "Edit delivery order" : "View delivery order";
    protected string ModeChip => IsNewMode ? "New" : IsEditMode ? "Edit" : "View";
    protected string LineCountLabel => Lines.Count == 1 ? "1 line" : $"{Lines.Count} lines";
    protected string FooterHint => BuildFooterHint();
    protected bool HasCustomer => !string.IsNullOrWhiteSpace(CustCode);
    protected bool CanMutateLines => CanEditDocument && HasCustomer && CurrRateValid && !IsSubmitting;
    protected bool CanOpenSoPicker => CanMutateLines && HasCustomer;
    protected bool ShowSoSourceLauncher => IsNewMode && CanEditDocument && Lines.Count == 0 && (!HasCustomer || !string.IsNullOrWhiteSpace(SourceBootstrapMessage));
    protected bool HasShipmentLines => Lines.Any(x => x.StockControl && x.Qty > 0m);
    protected bool NeedsStockAllocation =>
        string.Equals(StatusDisplay, SaDoStatuses.New, StringComparison.OrdinalIgnoreCase)
        && ((HasShipmentLines && !ShipmentComplete) || DateShipmentWarning);
    protected bool ShowAllocateWarning =>
        !IsLoading
        && !LoadFailed
        && !IsNewMode
        && string.Equals(StatusDisplay, SaDoStatuses.New, StringComparison.OrdinalIgnoreCase)
        && (NeedsShipment || (HasShipmentLines && !ShipmentComplete))
        && !DateShipmentWarning;
    protected bool CanAllocateStock => !IsNewMode
        && !string.IsNullOrWhiteSpace(DoNo)
        && CanEditDocument
        && NeedsStockAllocation
        && !IsSubmitting;
    protected bool CanPostDeliveryOrder =>
        !string.IsNullOrWhiteSpace(DoNo)
        && string.Equals(StatusDisplay, SaDoStatuses.New, StringComparison.OrdinalIgnoreCase)
        && !_isDirty
        && !IsSubmitting
        && CanPostPermission
        && !NeedsStockAllocation;
    protected bool CanCreateInvoice =>
        !string.IsNullOrWhiteSpace(DoNo)
        && IsPostedStatus
        && CanCreateInvoicePermission;
    protected bool ShowNextAction => CanAllocateStock
        || CanPostDeliveryOrder
        || CanCreateInvoice
        || (!string.IsNullOrWhiteSpace(DoNo)
            && string.Equals(StatusDisplay, SaDoStatuses.New, StringComparison.OrdinalIgnoreCase)
            && _isDirty
            && CanPostPermission
            && !NeedsStockAllocation);
    protected string NextActionText => CanCreateInvoice
        ? "CREATE INVOICE"
        : CanAllocateStock
            ? (DateShipmentWarning
                ? "REBUILD STOCK ALLOCATION"
                : (_hasShipment ? "REVIEW / REBUILD STOCK ALLOCATION" : "ALLOCATE STOCK"))
            : "POST DELIVERY ORDER";
    protected string NextActionHint => CanCreateInvoice
        ? "Create an invoice from the posted delivery order's remaining billable lines."
        : CanAllocateStock
            ? (DateShipmentWarning
                ? "DO date changed after shipment. Rebuild the stock allocation before posting."
                : "Allocate or rebuild the stock allocation before posting this delivery order.")
            : _isDirty
                ? "Save changes before posting the Delivery Order."
                : "Post the delivery order using its current stock allocation.";
    protected bool NextActionEnabled => CanCreateInvoice || CanAllocateStock || CanPostDeliveryOrder;
    protected bool TaxGroupRequired => _taxable == true;
    protected bool CanSave =>
        CanEditDocument
        && !IsSubmitting
        && (IsNewMode || _isDirty)
        && Lines.Count > 0
        && HasCustomer
        && CurrRateValid
        && !string.IsNullOrWhiteSpace(PayCode)
        && (!TaxGroupRequired || !string.IsNullOrWhiteSpace(TaxGrCode));
    protected bool IsEditingLine => _editingLine is not null;
    protected bool ShowPopupAdvanced => _popupAdvancedExpanded || PopupAdvancedRequired;
    protected bool PopupAdvancedRequired =>
        !string.IsNullOrWhiteSpace(PopupError)
        || !string.IsNullOrWhiteSpace(_priceBlockMessage)
        || ValidationErrors.Keys.Any(key => key.StartsWith("Lines[", StringComparison.OrdinalIgnoreCase))
        || (Popup.StockControl && string.IsNullOrWhiteSpace(Popup.FrWarehouse));
    protected string PopupAdvancedToggleText => PopupAdvancedRequired
        ? "Details expanded for review"
        : ShowPopupAdvanced ? "Fewer details" : "More details";
    protected string PopupTitle => IsEditingLine ? "Edit line" : "Add line";
    protected string PopupPrimaryText => IsEditingLine ? "Update item" : "Add item";
    protected bool CanEditPopupItem => CanEditDocument && !Popup.HasSource;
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
        if (!await CheckDoAccessAsync()) return;
        await base.OnParametersSetAsync();
        var key = $"{Mode}:{DoNo}:{SourceSoNo}";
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
        _soSourceSearchCts?.Cancel();
        _cts.Cancel();
        _cts.Dispose();
    }

    private async Task LoadAsync()
    {
        if (!await CheckDoAccessAsync()) return;
        _sourceBootstrapAppliedFor = null;
        IsLoading = true;
        LoadFailed = false;
        ErrorMessage = null;
        StatusMessage = null;
        ValidationErrors.Clear();
        ConfirmDiscardVisible = false;
        ConfirmCustChangeVisible = false;
        ConfirmShipOverwriteVisible = false;
        ConfirmPostVisible = false;
        ConcurrencyVisible = false;
        DateShipmentWarning = false;
        NeedsShipment = false;
        _isDirty = false;
        _openedFromPostSave = false;
        _pendingCustCode = null;
        _pendingNavigationUrl = null;
        PopupVisible = false;
        ResetSoPicker();

        if (!await CheckDoAccessAsync()) return;
        CanEditPermission = await AccessRights.CanAsync(MenuCodes.SalesDeliveryOrder, PermissionCodes.Edit);
        if (!await CheckDoAccessAsync()) return;
        CanAddPermission = await AccessRights.CanAsync(MenuCodes.SalesDeliveryOrder, PermissionCodes.Add);
        if (!await CheckDoAccessAsync()) return;
        CanPostPermission = await AccessRights.CanAsync(MenuCodes.SalesDeliveryOrder, PermissionCodes.Post);
        if (!await CheckDoAccessAsync()) return;
        CanCreateInvoicePermission = await AccessRights.CanAsync(MenuCodes.SalesInvoice, PermissionCodes.Add);
        if (!await CheckDoAccessAsync()) return;
        var lookups = await Dos.GetLookupsAsync(_cts.Token);
        if (!await CheckDoAccessAsync()) return;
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

        if (!await CheckDoAccessAsync()) return;
        Countries = await Lookups.ListCountriesForAssignmentAsync(_cts.Token);
        if (!await CheckDoAccessAsync()) return;
        States = await Lookups.ListStatesForAssignmentAsync(_cts.Token);
        if (!await CheckDoAccessAsync()) return;
        // Ungated lookup on purpose: ISaSalesRefService.ListSalesRepsAsync requires the SA_SALES_REP
        // menu ACCESS, so a sales-document user without that menu would get an EMPTY salesman picker
        // and could not see (or keep) the customer's salesman default. Same rule as SaCustEntry.
        if (!await CheckDoAccessAsync()) return;
        SalesReps = (await Lookups.ListSalesRepsForAssignmentAsync(_cts.Token)).ToList();
        if (!await CheckDoAccessAsync()) return;

        if (_disposed)
        {
            return;
        }

        if (IsNewMode)
        {
            ResetNewDocument();
            if (!string.IsNullOrWhiteSpace(SourceSoNo))
            {
                await BootstrapSourceSoAsync(SourceSoNo);
            }

            IsLoading = false;
            return;
        }

        if (!await CheckDoAccessAsync()) return;
        var result = await Dos.GetAsync(DoNo ?? string.Empty, _cts.Token);
        if (!await CheckDoAccessAsync()) return;
        if (_disposed)
        {
            return;
        }

        if (!result.Succeeded || result.Document is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Delivery order was not found.";
            if (result.ErrorKind == SaDoErrorKind.NotFound)
            {
                Navigation.NavigateTo("/sales/delivery-orders");
                IsLoading = false;
                return;
            }

            DoNoDisplay = string.IsNullOrWhiteSpace(DoNo) ? "AUTO" : DoNo;
            LoadFailed = true;
            IsLoading = false;
            return;
        }

        ApplyDocument(result.Document);
        if (IsEditMode && !string.Equals(result.Document.Status, SaDoStatuses.New, StringComparison.OrdinalIgnoreCase))
        {
            ErrorMessage = $"Delivery order {result.Document.DoNo} is {result.Document.Status} and cannot be edited. Showing read-only view.";
        }
        else if (IsEditMode && !CanEditPermission)
        {
            ErrorMessage = "You do not have permission to edit delivery orders. Showing read-only view.";
        }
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
        DoNo = null;
        DoNoDisplay = "AUTO";
        StatusDisplay = SaDoStatuses.New;
        DoDate = Dates.Today.Date;
        CustCode = null;
        CustName = null;
        Prefix = null;
        Currency = "MYR";
        CurrRate = 1m;
        CurrRateValid = false;
        TaxGrCode = null;
        SalesRep = null;
        Ref1 = null;
        ProjId = null;
        PayCode = null;
        Remarks = null;
        ShipVia = null;
        ClearAddresses();
        ClearShipToState();
        Lines = [];
        GrossAmnt = 0;
        Taxes = 0;
        TotAmnt = 0;
        ShipmentComplete = true;
        _hasShipment = false;
        NeedsShipment = false;
        _rowVersion = [];
        _discountMethod = null;
        _decPoint = false;
        _taxable = null;
        SourceBootstrapMessage = null;
        ResetSoPicker();
        ResetSoSourceLookup();
    }

    protected void OpenSoSourcePicker()
    {
        if (!IsNewMode || !CanEditDocument)
        {
            return;
        }

        SoSourcePickerVisible = true;
        SoSourceError = null;
        SoSourceSearchText = string.Empty;
        SoSourceResults = [];
    }

    protected void CloseSoSourcePicker()
    {
        SoSourcePickerVisible = false;
        CancelSoSourceSearch();
    }

    protected void ContinueWithManualDo()
    {
        SourceBootstrapMessage = null;
        CloseSoSourcePicker();
    }

    protected async Task OnSoSourceSearchTextChanged(string? value)
    {
        if (!await CheckDoAccessAsync()) return;
        SoSourceSearchText = value ?? string.Empty;
        await LoadSoSourceHeadersAsync(debounce: true);
    }

    protected Task SearchSoSourceHeadersAsync() => LoadSoSourceHeadersAsync(debounce: false);

    protected Task ChooseSourceSoAsync(string soNo)
    {
        CloseSoSourcePicker();
        return BootstrapSourceSoAsync(soNo);
    }

    private async Task BootstrapSourceSoAsync(string? soNo)
    {
        if (!await CheckDoAccessAsync()) return;
        var requestedSoNo = (soNo ?? string.Empty).Trim();
        if (requestedSoNo.Length == 0 || !IsNewMode || _disposed)
        {
            return;
        }

        var sourceKey = requestedSoNo.ToUpperInvariant();
        if (string.Equals(_sourceBootstrapAppliedFor, sourceKey, StringComparison.Ordinal))
        {
            return;
        }

        _sourceBootstrapAppliedFor = sourceKey;
        SourceBootstrapMessage = null;
        ErrorMessage = null;
        StatusMessage = null;

        if (!await CheckDoAccessAsync()) return;
        var sourceResult = await Sos.GetAsync(requestedSoNo, _cts.Token);
        if (!await CheckDoAccessAsync()) return;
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

        // Reuse current DO customer defaults. Do not copy the SO's address or currency snapshots;
        // source/customer compatibility remains enforced by the existing Sales services.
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
            SourceBootstrapMessage = $"{requestedSoNo} has no remaining quantity available for delivery. Quantity may already be delivered, reserved by another draft, or controlled by the current Delivery Request/production workflow.";
            return;
        }

        AddFromSo();
        if (Lines.Count == 0)
        {
            SourceBootstrapMessage = SoPickerError ?? $"No eligible lines from {requestedSoNo} could be added.";
            return;
        }

        SourceBootstrapMessage = null;
    }

    private async Task LoadSoSourceHeadersAsync(bool debounce)
    {
        if (!await CheckDoAccessAsync()) return;
        var sequence = Interlocked.Increment(ref _soSourceSearchSequence);
        Interlocked.Exchange(ref _soSourceSearchCts, null)?.Cancel();

        var searchText = SoSourceSearchText.Trim();
        if (searchText.Length == 0)
        {
            SoSourceResults = [];
            SoSourceError = "Enter an SO no., customer code, or customer name to search.";
            SoSourceLoading = false;
            return;
        }

        var requestCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        Interlocked.Exchange(ref _soSourceSearchCts, requestCts)?.Cancel();
        SoSourceLoading = true;
        SoSourceError = null;
        try
        {
            if (debounce)
            {
                await Task.Delay(450, requestCts.Token);
            }

            var found = new Dictionary<string, SaDocSourceHeaderOption>(StringComparer.OrdinalIgnoreCase);
            foreach (var status in new[] { SaSoStatuses.New, SaSoStatuses.Shipped })
            {
                if (!await CheckDoAccessAsync(requestCts.Token)) return;
                var result = await Sos.SearchAsync(new SaSoListQuery
                {
                    SearchText = searchText,
                    Status = status,
                    Skip = 0,
                    Take = 20,
                    SortDescending = true
                }, requestCts.Token);
                if (!await CheckDoAccessAsync(requestCts.Token)) return;

                if (_disposed || requestCts.IsCancellationRequested || sequence != _soSourceSearchSequence)
                {
                    return;
                }

                if (!result.Succeeded || result.ListPage is null)
                {
                    SoSourceError = result.ErrorMessage ?? "Unable to search sales orders.";
                    SoSourceResults = [];
                    return;
                }

                foreach (var row in result.ListPage.Rows)
                {
                    found.TryAdd(row.SoNo, new SaDocSourceHeaderOption(
                        row.SoNo, row.CustCode, row.CustName, row.SoDate, row.Status));
                }
            }

            SoSourceResults = found.Values
                .OrderByDescending(x => x.DocumentDate)
                .ThenBy(x => x.DocumentNo, StringComparer.OrdinalIgnoreCase)
                .ToList();
            SoSourceError = SoSourceResults.Count == 0
                ? "No matching open sales orders were found."
                : SoSourceResults.Count >= 20
                    ? "Showing at most 20 matches per status. Refine the search to narrow the results."
                    : null;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (sequence == _soSourceSearchSequence)
            {
                SoSourceLoading = false;
            }

            Interlocked.CompareExchange(ref _soSourceSearchCts, null, requestCts);
            requestCts.Dispose();
        }
    }

    private void ResetSoSourceLookup()
    {
        SoSourcePickerVisible = false;
        SoSourceError = null;
        SoSourceSearchText = string.Empty;
        SoSourceResults = [];
        SoSourceLoading = false;
        CancelSoSourceSearch();
    }

    private void CancelSoSourceSearch()
    {
        Interlocked.Increment(ref _soSourceSearchSequence);
        Interlocked.Exchange(ref _soSourceSearchCts, null)?.Cancel();
        SoSourceLoading = false;
    }

    private void ClearAddresses()
    {
        InvName = InvAddress1 = InvAddress2 = InvAddress3 = null;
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
        Prefix = null;
        Currency = "MYR";
        CurrRate = 1m;
        CurrRateValid = false;
        TaxGrCode = null;
        SalesRep = null;
        Ref1 = null;
        ProjId = null;
        PayCode = null;
        Remarks = null;
        ClearAddresses();
        ClearShipToState();
        _taxable = null;
        _discountMethod = null;
        _decPoint = false;
        ResetSoPicker();
    }

    private static string NormCustCode(string? custCode) => (custCode ?? string.Empty).Trim();

    private void ApplyDocument(SaDoDocument doc)
    {
        DoNo = doc.DoNo;
        DoNoDisplay = doc.DoNo;
        DoDate = doc.DoDate;
        StatusDisplay = doc.Status;
        CustCode = doc.CustCode;
        CustName = doc.CustName;
        Prefix = doc.Prefix;
        Currency = doc.Currency ?? "MYR";
        CurrRate = doc.CurrRate;
        CurrRateValid = doc.CurrRate > 0m;
        TaxGrCode = doc.TaxGrCode;
        SalesRep = doc.SalesRep;
        Ref1 = doc.Ref1;
        ProjId = doc.ProjId;
        PayCode = doc.PayCode;
        Remarks = doc.Remarks;
        ShipVia = doc.ShipVia;
        InvName = doc.InvName;
        InvAddress1 = doc.InvAddress1;
        InvAddress2 = doc.InvAddress2;
        InvAddress3 = doc.InvAddress3;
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
        NeedsShipment = doc.NeedsShipment;
        _hasShipment = doc.SpBatchNo is not null || doc.Shipment.Count > 0;
        _rowVersion = doc.RowVersion ?? [];
        Lines = doc.Lines.Select(SaDoLineVm.FromDto).ToList();
        // Pack/UOM/stock-control come from the persisted line — do not reload the full item master.
    }

    private async Task ApplyCustomerDefaultsAsync(string? custCode, bool addressApply, int seq)
    {
        if (!await CheckDoAccessAsync()) return;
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

        if (!await CheckDoAccessAsync()) return;
        var result = await Dos.GetCustomerDefaultsAsync(code, DoDate, _cts.Token);
        if (!await CheckDoAccessAsync()) return;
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
        if (!await CheckDoAccessAsync()) return;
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
        await ApplyCustomerAsync(next);
        RecalcDocument();
    }

    protected async Task ConfirmCustChangeAsync()
    {
        if (!await CheckDoAccessAsync()) return;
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
        if (!await CheckDoAccessAsync()) return;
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

    private void ApplyDefaults(SaDoCustomerDefaults d)
    {
        CustCode = d.CustCode;
        CustName = d.CustName;
        Prefix = null; // DO prefix comes from numbering series, not customer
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

    protected async Task OnDoDateChanged(DateTime newDate)
    {
        if (!await CheckDoAccessAsync()) return;
        if (!CanEditDocument)
        {
            return;
        }

        var previous = DoDate;
        DoDate = newDate.Date;
        if (previous.Date != DoDate.Date && _hasShipment)
        {
            DateShipmentWarning = true;
        }

        await RefreshFxAsync();
        MarkDirty();
        RecalcDocument();
    }

    private async Task RefreshFxAsync()
    {
        if (!await CheckDoAccessAsync()) return;
        if (string.IsNullOrWhiteSpace(Currency))
        {
            CurrRateValid = false;
            return;
        }

        if (!await CheckDoAccessAsync()) return;
        var result = await Dos.ResolveCurrencyRateAsync(Currency, DoDate, _cts.Token);
        if (!await CheckDoAccessAsync()) return;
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

        _editingLine = null;
        Interlocked.Increment(ref _priceApplySeq);
        _popupAdvancedExpanded = false;
        Popup = new SaDoLineVm
        {
            // Left unset on purpose: the selected item's IvStockMaster.DefWarehouse must win, with the
            // first active warehouse as the fallback (applied in OnPopupItemSelectedAsync).
            FrWarehouse = null,
            IsInclusive = Lines.FirstOrDefault()?.IsInclusive ?? false
        };
        PopupDiscountIsAmount = false;
        PopupError = null;
        _priceBlockMessage = null;
        _priceHint = null;
        _autoDiscountSlots = null;
        PopupVisible = true;
    }

    protected async Task OpenSoPickerAsync()
    {
        if (!await CheckDoAccessAsync()) return;
        if (!CanOpenSoPicker)
        {
            return;
        }

        SoPickerVisible = true;
        await LoadSoPickerOptionsAsync();
    }

    protected async Task OnSelectedSourceSoChangedAsync(string? soNo)
    {
        if (!await CheckDoAccessAsync()) return;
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
            if (!await CheckDoAccessAsync()) return;
            var result = await Sos.GetRemainingLinesAsync(
                requestedSoNo,
                excludeDoNo: IsEditMode ? DoNo : null,
                _cts.Token);
            if (!await CheckDoAccessAsync()) return;
            if (_disposed)
            {
                return;
            }

            // Stale async: ignore if user moved to another SO (or cleared) while loading.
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
                .Where(x => !string.IsNullOrWhiteSpace(x.SoNo) && x.SoLine is not null)
                .Select(x => (SoNo: x.SoNo!, SoLine: (int)x.SoLine!.Value));
            // Grid holds exactly one selected SO; KeyFieldName=Line is unique within this collection.
            SoPickerLines = SaDocPickerLines.FilterRemainingSoLines(
                result.RemainingLines,
                requestedSoNo,
                existingKeys).ToList();
            SelectedSoPickerLines = SaDocPickerLines.SelectAllCurrent(SoPickerLines);
            if (SoPickerLines.Count == 0)
            {
                SoPickerError = "Selected sales order has no remaining lines (qty may be reserved on other delivery orders or draft invoices).";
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

    protected void AddFromSo()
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

        var added = 0;
        foreach (var source in SelectedSoPickerLines)
        {
            // Second guard: skip lines already on the document (SoNo + SoLine).
            var keyExists = Lines.Any(x =>
                string.Equals(x.SoNo, SelectedSourceSoNo, StringComparison.OrdinalIgnoreCase)
                && x.SoLine == source.Line);
            if (keyExists)
            {
                continue;
            }

            Lines.Add(SaDoLineVm.FromSalesOrder(source, SelectedSourceSoNo));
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
    }

    protected void EditLine(SaDoLineVm line)
    {
        if (!CanMutateLines)
        {
            return;
        }

        _editingLine = line;
        Interlocked.Increment(ref _priceApplySeq);
        _popupAdvancedExpanded = true;
        Popup = line.Clone();
        PopupDiscountIsAmount = Popup.ItemDiscAmount != 0m || Popup.ItemDiscAmount1 != 0m;
        PopupError = null;
        _priceBlockMessage = null;
        _priceHint = null;

        // Re-opening a draft line deliberately does NOT re-price it: the price is re-resolved only when
        // a pricing input actually changes, so editing an unrelated field can never silently move the
        // line to today's price. The stored slots become the baseline for that later comparison.
        _autoDiscountSlots = (Popup.ItemDiscount, Popup.ItemDiscount2, Popup.ItemDiscAmount, Popup.ItemDiscAmount1);
        PopupVisible = true;
    }

    protected void RemoveLine(SaDoLineVm line)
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

        Interlocked.Increment(ref _priceApplySeq);
        Popup.ICode = string.Empty;
        Popup.IDesc = null;
        Popup.UnitPrice = 0m;
        Popup.FrWarehouse = null;
        _priceHint = null;
        _priceBlockMessage = null;
        PopupError = null;
        return Task.CompletedTask;
    }

    protected async Task OnPopupItemSelectedAsync(IvStockMasterLookupRow item)
    {
        if (!await CheckDoAccessAsync()) return;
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
        if (!await CheckDoAccessAsync()) return;
        Popup.Qty = qty;
        await ResolvePopupPriceOnQtyTaxOrBasisAsync(assignDiscountSlots: true);
    }

    /// <summary>
    /// Quantity is not a live-price trigger for source-inherited, already-saved, or manually
    /// overridden lines. Item-code change still resolves. RecalcDocument still updates amounts.
    /// </summary>
    private async Task ResolvePopupPriceOnQtyTaxOrBasisAsync(bool assignDiscountSlots)
    {
        if (!SaLinePricingTrigger.AllowLiveResolve(
                isEditingExistingLine: _editingLine is not null,
                hasInheritedSource: Popup.HasSource,
                isManualOverride: SaPriceOverridePolicy.IsOverride(Popup.UnitPrice, Popup.OriginalUnitPrice)))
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
        if (!await CheckDoAccessAsync()) return;
        if (string.IsNullOrWhiteSpace(Popup.ICode) || string.IsNullOrWhiteSpace(CustCode))
        {
            return;
        }

        var seq = Interlocked.Increment(ref _priceApplySeq);

        if (!await CheckDoAccessAsync()) return;
        var result = await SalesRefService.ResolveLinePricingAsync(
            new SaLinePricingRequest
            {
                CustCode = CustCode!,
                ICode = Popup.ICode,
                UOM = SaLinePricingTrigger.CommercialUom(Popup.SellingUom, Popup.StdUom),
                Qty = Popup.Qty,
                DocDate = DoDate,
                DocumentCurrency = Currency,
                TaxPercent = ResolveTaxPercent(Popup.TaxGrCode),
                IsInclusive = Popup.IsInclusive,
                DiscountMethod = _discountMethod
            },
            _cts.Token);
        if (!await CheckDoAccessAsync()) return;

        if (seq != _priceApplySeq || _disposed)
        {
            return;
        }

        if (!result.Succeeded || result.Data is null)
        {
            _priceHint = null;
            // A blocked line must not keep a stale provenance from an earlier successful resolve.
            Popup.PricingSource = null;
            Popup.PricingRef = null;
            _priceBlockMessage = result.Message ?? "No price could be resolved for this line.";
            PopupError = _priceBlockMessage;
            return;
        }

        var priced = result.Data;

        Popup.UnitPrice = priced.UnitPrice;
        Popup.PricingSource = priced.PricingSourceToken;
        Popup.PricingRef = priced.PricingRef;
        _priceHint = priced.Describe();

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

        if (Popup.StockControl && string.IsNullOrWhiteSpace(Popup.FrWarehouse))
        {
            PopupError = "Warehouse is required for stock-controlled items.";
            return;
        }

        // The engine refused to price this line. Saving it would persist a price the pricing rules
        // never produced (the legacy defect was RM 0.00).
        if (!string.IsNullOrWhiteSpace(_priceBlockMessage))
        {
            PopupError = _priceBlockMessage;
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
        if (!await CheckDoAccessAsync()) return;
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
            if (!await CheckDoAccessAsync()) return;
            var result = IsNewMode
                ? await Dos.SaveNewAsync(request, _cts.Token)
                : await Dos.UpdateAsync(DoNo!, request, _cts.Token);
            if (!await CheckDoAccessAsync()) return;
            if (_disposed)
            {
                return;
            }

            if (!HandleOperationResult(result, stayOnPage: true))
            {
                return;
            }

            _isDirty = false;
            var savedDoNo = result.Document?.DoNo ?? result.DoNo ?? DoNo;
            var savedMessage = string.IsNullOrWhiteSpace(savedDoNo)
                ? "Delivery order saved."
                : $"Delivery order {savedDoNo} saved.";
            if (IsNewMode)
            {
                if (string.IsNullOrWhiteSpace(savedDoNo))
                {
                    ErrorMessage = "Delivery order saved, but its document number was not returned. Reload the list to continue.";
                    return;
                }

                var targetRoute = CanEditPermission
                    ? $"/sales/delivery-orders/edit/{Uri.EscapeDataString(savedDoNo)}"
                    : $"/sales/delivery-orders/view/{Uri.EscapeDataString(savedDoNo)}";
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

    protected async Task OnDoNextAction()
    {
        if (!await CheckDoAccessAsync()) return;
        if (CanCreateInvoice)
        {
            Navigation.NavigateTo($"/sales/invoices/new?sourceDo={Uri.EscapeDataString(DoNo!)}");
            return;
        }

        if (CanAllocateStock)
        {
            await OnAddShipmentAsync();
            return;
        }

        if (CanPostDeliveryOrder)
        {
            ConfirmPostVisible = true;
        }
        else if (_isDirty && CanPostPermission)
        {
            StatusMessage = "Save changes before posting the Delivery Order.";
        }
    }

    protected void CancelPost() => ConfirmPostVisible = false;

    protected async Task ConfirmPostAsync()
    {
        if (!await CheckDoAccessAsync()) return;
        ConfirmPostVisible = false;
        if (!CanPostDeliveryOrder || string.IsNullOrWhiteSpace(DoNo))
        {
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            if (!await CheckDoAccessAsync()) return;
            var result = await Dos.PostAsync(
            [
                new SaDoKeyedRequest
                {
                    DoNo = DoNo,
                    RowVersion = _rowVersion
                }
            ], _cts.Token);
            if (!await CheckDoAccessAsync()) return;
            if (_disposed)
            {
                return;
            }

            if (!HandleOperationResult(result, stayOnPage: true))
            {
                return;
            }

            Navigation.NavigateTo($"/sales/delivery-orders/view/{Uri.EscapeDataString(DoNo)}");
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected async Task OnAddShipmentAsync()
    {
        if (!await CheckDoAccessAsync()) return;
        if (IsNewMode || string.IsNullOrWhiteSpace(DoNo))
        {
            ErrorMessage = "Save the delivery order before adding shipment.";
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
                if (!await CheckDoAccessAsync()) return;
                var saved = await Dos.UpdateAsync(DoNo, ToRequest(), _cts.Token);
                if (!await CheckDoAccessAsync()) return;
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

            if (!await CheckDoAccessAsync()) return;
            var ship = await Dos.AddShipmentAsync(DoNo, overwriteExisting: false, _rowVersion, _cts.Token);
            if (!await CheckDoAccessAsync()) return;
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
            DateShipmentWarning = false;
            if (ship.Document.ShipmentComplete)
            {
                StatusMessage = "Shipment allocated.";
            }
            else
            {
                ErrorMessage = ship.Document.Shipment.Count == 0
                    ? "ST000051: No eligible stock found. Check warehouse, tenant location, ACTIVE status, and lot date versus DO date."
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
        if (!await CheckDoAccessAsync()) return;
        ConfirmShipOverwriteVisible = false;
        if (string.IsNullOrWhiteSpace(DoNo) || IsSubmitting)
        {
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        try
        {
            var token = _shipConfirmToken ?? _rowVersion;
            if (!await CheckDoAccessAsync()) return;
            var ship = await Dos.AddShipmentAsync(DoNo, overwriteExisting: true, token, _cts.Token);
            if (!await CheckDoAccessAsync()) return;
            if (_disposed)
            {
                return;
            }

            if (!HandleOperationResult(ship, stayOnPage: true) || ship.Document is null)
            {
                return;
            }

            ApplyDocument(ship.Document);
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
        if (string.IsNullOrWhiteSpace(DoNo) || !_hasShipment)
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

    protected async Task OnShipmentAppliedAsync(SaDoDocument document)
    {
        if (!await CheckDoAccessAsync()) return;
        ApplyDocument(document);
        ShipEditorVisible = false;
        _shipEditLine = null;
        StatusMessage = "Shipment line updated.";
        return;
    }

    protected void OnShipmentApplyFailed((string Message, SaDoDocument? Document) args)
    {
        ErrorMessage = args.Message;
    }

    protected Task OnCancelAsync()
    {
        if (_isDirty)
        {
            _pendingNavigationUrl = null;
            ConfirmDiscardVisible = true;
            return Task.CompletedTask;
        }

        DocumentReturnNavigation.NavigateBack(Navigation, "/sales/delivery-orders");
        return Task.CompletedTask;
    }

    protected void OnNewDo()
    {
        if (!CanShowNewAction)
        {
            return;
        }

        Navigation.NavigateTo("/sales/delivery-orders/new");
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

    protected void OnClose() => DocumentReturnNavigation.NavigateBack(Navigation, "/sales/delivery-orders");

    protected async Task OnEditFromView()
    {
        if (!await CheckDoAccessAsync()) return;
        Navigation.NavigateTo($"/sales/delivery-orders/edit/{Uri.EscapeDataString(DoNo!)}");
    }

    protected async Task OnShipmentAccessDeniedAsync() => await CheckDoAccessAsync();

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

        DocumentReturnNavigation.NavigateBack(Navigation, "/sales/delivery-orders");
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
            missing.Add("Valid FX rate");
        }

        if (string.IsNullOrWhiteSpace(PayCode))
        {
            missing.Add("Payment term");
        }

        if (TaxGroupRequired && string.IsNullOrWhiteSpace(TaxGrCode))
        {
            missing.Add("Tax group");
        }

        if (Lines.Count == 0)
        {
            missing.Add("at least 1 item");
        }

        return missing.Count == 0
            ? baseText
            : $"{baseText} · Complete: {string.Join(", ", missing)}";
    }

    protected async Task ReloadLatestAsync()
    {
        if (!await CheckDoAccessAsync()) return;
        ConcurrencyVisible = false;
        if (IsNewMode || string.IsNullOrWhiteSpace(DoNo))
        {
            return;
        }

        if (!await CheckDoAccessAsync()) return;
        var result = await Dos.GetAsync(DoNo, _cts.Token);
        if (!await CheckDoAccessAsync()) return;
        if (_disposed)
        {
            return;
        }

        if (!result.Succeeded || result.Document is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Unable to reload delivery order.";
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
    protected void DismissError()
    {
        ErrorMessage = null;
        ValidationErrors.Clear();
    }

    private bool HandleOperationResult(SaDoOperationResult result, bool stayOnPage)
    {
        if (result.Succeeded)
        {
            return true;
        }

        // A previous attempt's field errors must never linger next to a different failure kind.
        if (result.ErrorKind != SaDoErrorKind.Validation)
        {
            ValidationErrors.Clear();
        }

        switch (result.ErrorKind)
        {
            case SaDoErrorKind.Validation:
                ValidationErrors = result.ValidationErrors.ToDictionary(
                    x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
                ErrorMessage = BuildValidationMessage(ValidationErrors, result.ErrorMessage);
                break;
            case SaDoErrorKind.Concurrency:
                ConcurrencyVisible = true;
                ErrorMessage = result.ErrorMessage ?? "This delivery order was changed by another user.";
                break;
            case SaDoErrorKind.NotFound:
                ErrorMessage = result.ErrorMessage ?? "Delivery order was not found.";
                if (!stayOnPage)
                {
                    Navigation.NavigateTo("/sales/delivery-orders");
                }

                break;
            case SaDoErrorKind.Authorization:
                ErrorMessage = result.ErrorMessage ?? "Access denied.";
                break;
            default:
                ErrorMessage = result.ErrorMessage ?? "Unable to complete the request.";
                break;
        }

        return false;
    }

    private SaDoSaveRequest ToRequest() =>
        new()
        {
            DoDate = DoDate,
            CustCode = CustCode ?? string.Empty,
            Currency = Currency,
            PayCode = PayCode,
            TaxGrCode = TaxGrCode,
            SalesRep = SalesRep,
            Ref1 = Ref1,
            ProjId = ProjId,
            Remarks = Remarks,
            ShipVia = ShipVia,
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
            InvName = InvName,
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
        }
    }

    protected void MarkDirtyOnly() => MarkDirty();

    private async Task LoadSoPickerOptionsAsync()
    {
        if (!await CheckDoAccessAsync()) return;
        SoPickerLoading = true;
        SoPickerError = null;
        SelectedSourceSoNo = null;
        SoPickerLines = [];
        SelectedSoPickerLines = [];
        try
        {
            var found = new Dictionary<string, SaSoPickerOption>(StringComparer.OrdinalIgnoreCase);
            foreach (var status in new[] { SaSoStatuses.New, SaSoStatuses.Shipped })
            {
                if (!await CheckDoAccessAsync()) return;
                var result = await Sos.SearchAsync(new SaSoListQuery
                {
                    SearchText = CustCode,
                    Status = status,
                    Skip = 0,
                    Take = 50,
                    SortDescending = true
                }, _cts.Token);
                if (!await CheckDoAccessAsync()) return;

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

                foreach (var row in result.ListPage.Rows.Where(x =>
                    string.Equals(x.CustCode, CustCode, StringComparison.OrdinalIgnoreCase)))
                {
                    found.TryAdd(row.SoNo, new SaSoPickerOption(row.SoNo, row.SoDate, row.Status, row.CustPo));
                }
            }

            SoPickerOptions = found.Values
                .OrderByDescending(x => x.SoDate)
                .ThenBy(x => x.SoNo, StringComparer.OrdinalIgnoreCase)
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
}

public sealed class SaDoLineVm
{
    public int Line { get; set; }
    public string? SoNo { get; set; }
    public short? SoLine { get; set; }
    public short? CustRel { get; set; }
    public string? CustPo { get; set; }
    public bool HasSource => !string.IsNullOrWhiteSpace(SoNo);
    public string SourceDisplay => HasSource
        ? $"SO {SoNo}{(SoLine is > 0 ? $" #{SoLine.Value}" : string.Empty)}"
        : string.Empty;
    public string? SoRevDisplay => HasSource ? (CustRel is > 0 ? CustRel.Value.ToString() : "1") : null;
    public string? SoLineDisplay => SoLine is > 0 ? SoLine.Value.ToString() : null;
    public bool LinkDo { get; set; }
    public decimal SoConsumedQty { get; set; }
    public string ICode { get; set; } = string.Empty;
    public string? IDesc { get; set; }
    public decimal Qty { get; set; } = 1m;
    public decimal? StdPackSize { get; set; }
    public string? StdUom { get; set; }
    /// <summary>Commercial selling UOM for live price lookup. Not sent on <see cref="ToRequest"/>.</summary>
    public string? SellingUom { get; set; }
    public string? FrWarehouse { get; set; }
    public decimal UnitPrice { get; set; }

    /// <summary>
    /// The engine's pricing provenance (plan Phase 2). Set when the price is resolved, persisted on
    /// save, and never used to re-derive <see cref="UnitPrice"/>.
    /// </summary>
    public string? PricingSource { get; set; }

    public string? PricingRef { get; set; }

    /// <summary>
    /// Phase 4: the price the ENGINE resolved. The delivery-order popup has NO editable price, so this
    /// screen never CREATES an override - the fields exist so a stored record round-trips instead of
    /// being silently erased by an unrelated edit.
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
    public string? Remarks { get; set; }

    public SaDoLineVm Clone() => new()
    {
        Line = Line,
        SoNo = SoNo,
        SoLine = SoLine,
        CustRel = CustRel,
        CustPo = CustPo,
        LinkDo = LinkDo,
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
        Remarks = Remarks
    };

    public SaDoLineRequest ToRequest() =>
        new()
        {
            Line = Line,
            SoNo = SoNo,
            SoLine = SoLine,
            CustRel = CustRel,
            LinkDo = LinkDo,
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

    public static SaDoLineVm FromDto(SaDoLineDto dto) =>
        new()
        {
            Line = dto.Line,
            SoNo = dto.SoNo,
            SoLine = dto.SoLine,
            CustRel = dto.CustRel,
            CustPo = dto.CustPo,
            LinkDo = false,
            SoConsumedQty = dto.SoConsumedQty,
            ICode = dto.ICode,
            IDesc = dto.IDesc,
            Qty = dto.Qty,
            StdPackSize = dto.StdPsize > 0m ? dto.StdPsize : (decimal?)null,
            StdUom = dto.StdUom,
            FrWarehouse = dto.FrWarehouse,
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
            TaxGrCode = dto.TaxGroup,   // SaDoLineDto uses TaxGroup; VM uses TaxGrCode
            OrderType = dto.OrderType,
            Amount = dto.Amount,
            TaxAmt = dto.TaxAmt,
            NetAmount = dto.NetAmount,
            StockControl = dto.StockControl,
            ShipmentComplete = dto.ShipmentComplete,
            Remarks = dto.Remarks
        };

    public static SaDoLineVm FromSalesOrder(SaSoLineDto dto, string soNo) =>
        new()
        {
            SoNo = soNo,
            SoLine = checked((short)dto.Line),
            CustRel = dto.CustRel,
            CustPo = dto.CustPo,
            LinkDo = false,
            SoConsumedQty = 0m,
            ICode = dto.ICode,
            IDesc = dto.IDesc,
            Qty = dto.BalanceQty,
            StdPackSize = dto.StdPsize > 0m ? dto.StdPsize : (decimal?)null,
            StdUom = dto.StdUom,
            SellingUom = dto.SellingUom,
            FrWarehouse = dto.Warehouse,
            UnitPrice = dto.UnitPrice,
            PricingSource = dto.PricingSource,
            PricingRef = dto.PricingRef,
            // Phase 4 NOTE - the override declaration is deliberately NOT copied from the Sales Order.
            // The price control on this screen is read-only, so the DO is where goods move, not where a
            // price is decided; copying it would make shipping demand PRICE_OVERRIDE from a clerk who
            // never made the decision. The audit trail stays on the document that took it.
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
            Remarks = dto.Remarks
        };
}

public sealed record SaSoPickerOption(string SoNo, DateTime SoDate, string Status, string? CustPo)
{
    public string DisplayText =>
        string.IsNullOrWhiteSpace(CustPo)
            ? $"{SoNo} · {SoDate:dd/MM/yyyy} · {Status}"
            : $"{SoNo} · {SoDate:dd/MM/yyyy} · {Status} · PO {CustPo}";
}
