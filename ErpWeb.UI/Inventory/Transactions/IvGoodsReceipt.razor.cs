using DevExpress.Blazor;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.UI.Components.Pages;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Inventory.Transactions;

public partial class IvGoodsReceipt : PageBase
{
    [Parameter] public string Mode { get; set; } = "new";
    [Parameter] public int? BatchNo { get; set; }

    [SupplyParameterFromQuery(Name = "qaCase")] public string? QueryQaCase { get; set; }

    [Inject] private IIvGoodsReceiptService GoodsReceipt { get; set; } = default!;
    [Inject] private IIvInventoryLookupService Lookups { get; set; } = default!;
    [Inject] private IQaPolicyService QaPolicies { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private EntryPostSaveNoticeService PostSaveNotices { get; set; } = default!;

    protected string? StatusMessage;
    protected bool IsLoading = true;
    protected bool IsSubmitting;
    protected bool LinePopupVisible;
    protected bool PoPickerVisible;
    protected bool PoPickerLoading;
    protected bool ConfirmDiscardVisible;
    protected bool ConfirmTrxTypeVisible;
    protected string? LinePopupError;
    protected string? PoPickerError;
    protected string BatchNoDisplay = "AUTO";
    protected string BatchStatusDisplay = IvBatchStatuses.New;
    protected string TrxTypeDisplay = IvTrxTypes.GoodsReceive;
    protected bool LocationsLoading;
    protected bool CanAddPermission;
    protected bool CanEditPermission;
    protected bool CanAccessQuality;
    protected bool IncomingQaControlEnabled;
    protected QaOutcomeDisplay? QaOutcome;
    protected DateTime ExpiryMinimumDate => Header.TrxDate.Date;
    protected bool LineExpiryEnabled =>
        LinePopup.LotControl
        && !string.Equals(LinePopup.ExpiryControl, IvExpiryControlModes.None, StringComparison.OrdinalIgnoreCase);
    protected bool LineExpiryRequired =>
        LineExpiryEnabled
        && string.Equals(LinePopup.ExpiryControl, IvExpiryControlModes.Required, StringComparison.OrdinalIgnoreCase);

    private int _locationLoadVersion;
    private int _poSearchVersion;
    private string? _pendingDefLocation;
    private string? _pendingTrxType;
    private IvGoodsReceiptLineVm? _editingLine;
    private bool _lookupsLoaded;
    private string? _loadedKey;
    private bool _isDirty;
    private bool _openedFromPostSave;
    private int? _batchId;
    private string? _loadedQaCaseNo;

    protected IvGoodsReceiptHeaderVm Header { get; set; } = CreateHeader();
    protected List<IvGoodsReceiptLineVm> Lines { get; set; } = [];
    protected IvGoodsReceiptLinePopupVm LinePopup { get; set; } = new();
    protected List<IvGoodsReceiptPoPickerRow> PoPickerRows { get; set; } = [];
    protected IReadOnlyList<IvGoodsReceiptPoPickerRow> SelectedPoPickerRows { get; set; } = [];
    protected string PoPickerSearchText { get; set; } = string.Empty;
    protected IReadOnlyList<IvCodeLookupRow> Warehouses { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Locations { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Statuses { get; set; } = [];

    protected bool IsNewMode => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsEditMode => string.Equals(Mode, "edit", StringComparison.OrdinalIgnoreCase);
    protected bool IsViewMode => !IsNewMode && !IsEditMode;
    protected bool IsStockGr => string.Equals(Header.TrxType, IvTrxTypes.GoodsReceive, StringComparison.OrdinalIgnoreCase);
    protected bool IsPosted => string.Equals(BatchStatusDisplay, IvBatchStatuses.Posted, StringComparison.OrdinalIgnoreCase);
    protected bool HasLinkedPreGrnQa => !string.IsNullOrWhiteSpace(Header.QaCaseNo);
    protected string QaCaseCaption => IncomingQaControlEnabled ? "QA Case *" : "QA Case";
    protected string QaCaseNullText => IncomingQaControlEnabled ? "Required approved Pre-GRN QA case" : "Optional incoming QA case";
    protected string LinkedQaCaseHref =>
        $"/quality/cases/view/{Uri.EscapeDataString(Header.QaCaseNo.Trim())}?returnUrl={Uri.EscapeDataString(QaReturnUrl)}";
    protected bool CanRequestQa => IsViewMode && IsStockGr && IsPosted && _batchId is > 0 && Lines.Count > 0 && !HasLinkedPreGrnQa;
    protected string? QaIneligibleHint
    {
        get
        {
            if (!IsViewMode || !IsStockGr || BatchNo is not > 0)
            {
                return null;
            }

            if (!IsPosted)
            {
                if (HasLinkedPreGrnQa)
                {
                    return $"Linked to Pre-GRN QA case {Header.QaCaseNo.Trim()}. Ready to post approved quantity.";
                }

                return IncomingQaControlEnabled
                    ? "Pre-GRN QA approval is required before posting. Link an approved Incoming QA Case No above (edit this draft or open from Quality Workbench)."
                    : "Post this Goods Receipt to request QA.";
            }

            return HasLinkedPreGrnQa
                ? $"Approved via Pre-GRN QA case {Header.QaCaseNo.Trim()}. If warehouse damage is found later, create an Inventory Stock QA from Quality Workbench."
                : null;
        }
    }
    protected string QaReturnUrl => BatchNo is > 0
        ? $"/inventory/goods-receipts/view/{BatchNo.Value}"
        : "/inventory/goods-receipts";

    protected bool CanEditDocument => (IsNewMode || IsEditMode) && !IsViewMode;
    protected bool IsCleanEditMode => IsEditMode && !_isDirty && CanEditDocument;
    protected bool CanShowNewAction =>
        !IsSubmitting
        && CanAddPermission
        && (IsCleanEditMode || (IsViewMode && _openedFromPostSave));
    protected bool CanEditFromView =>
        IsViewMode
        && CanEditPermission
        && string.Equals(BatchStatusDisplay, IvBatchStatuses.New, StringComparison.OrdinalIgnoreCase)
        && BatchNo is > 0;

    protected string PageHeading => IsNewMode
        ? "New goods receipt"
        : IsEditMode
            ? "Edit goods receipt"
            : "View goods receipt";

    protected string ModeChip => IsNewMode ? "New" : IsEditMode ? "Edit" : "View";

    protected decimal DocumentTotal => Lines.Sum(x => x.Amount);
    protected bool CanSave => CanEditDocument && !IsSubmitting && (IsNewMode || _isDirty) && Lines.Count > 0;
    protected bool IsEditingLine => _editingLine is not null;
    protected string LinePopupTitle => IsEditingLine ? "Edit receipt line" : "Receipt line";
    protected string LinePopupPrimaryText => IsEditingLine ? "Update line" : "Add line";
    protected string LineCountLabel => Lines.Count == 1 ? "1 line" : $"{Lines.Count} lines";

    protected IReadOnlyList<IvGoodsReceiptTrxTypeOption> TrxTypeOptions { get; } =
    [
        new(IvTrxTypes.GoodsReceive, "Stock GR"),
        new(IvTrxTypes.NonStockGoodsReceive, "Indirect NG")
    ];

    protected override Task OnPageInitializedAsync() => Task.CompletedTask;

    protected override async Task OnParametersSetAsync()
    {
        await base.OnParametersSetAsync();

        if (!_lookupsLoaded)
        {
            CanAddPermission = await AccessRights.CanAsync(MenuCodes.InventoryGoodsReceipt, PermissionCodes.Add);
            CanEditPermission = await AccessRights.CanAsync(MenuCodes.InventoryGoodsReceipt, PermissionCodes.Edit);
            CanAccessQuality = await AccessRights.CanAsync(MenuCodes.QualityWorkbench, PermissionCodes.Access);
            try
            {
                var qaPolicy = await QaPolicies.GetEffectivePolicyAsync();
                IncomingQaControlEnabled = qaPolicy.Succeeded && qaPolicy.Policy?.IncomingInspectionEnabled == true;
            }
            catch
            {
                IncomingQaControlEnabled = false;
            }

            await LoadLookupsAsync();
            _lookupsLoaded = true;
        }

        var key = $"{Mode}|{BatchNo}";
        if (string.Equals(key, _loadedKey, StringComparison.Ordinal))
        {
            return;
        }

        _loadedKey = key;
        await LoadPageAsync();
    }

    private async Task LoadPageAsync()
    {
        IsLoading = true;
        ErrorMessage = null;
        StatusMessage = null;
        LinePopupVisible = false;
        PoPickerVisible = false;
        ConfirmDiscardVisible = false;
        ConfirmTrxTypeVisible = false;
        _editingLine = null;
        _isDirty = false;
        _openedFromPostSave = false;
        QaOutcome = null;

        try
        {
            if (IsNewMode)
            {
                _batchId = null;
                _loadedQaCaseNo = null;
                Header = CreateHeader();
                if (!string.IsNullOrWhiteSpace(QueryQaCase))
                {
                    Header.QaCaseNo = QueryQaCase.Trim().ToUpperInvariant();
                }
                Lines = [];
                BatchStatusDisplay = IvBatchStatuses.New;
                TrxTypeDisplay = Header.TrxType;
                await RefreshPeekBatchNoAsync();
                return;
            }

            if (BatchNo is null or <= 0)
            {
                ErrorMessage = "Batch number is required.";
                Navigation.NavigateTo("/inventory/goods-receipts");
                return;
            }

            var result = await GoodsReceipt.GetAsync(BatchNo.Value);
            if (!result.Succeeded || result.Document is null)
            {
                ErrorMessage = result.ErrorMessage ?? "Unable to load goods receipt.";
                Navigation.NavigateTo("/inventory/goods-receipts");
                return;
            }

            ApplyDocument(result.Document);

            if (IsEditMode
                && (!CanEditPermission
                    || !string.Equals(result.Document.BatchStatus, IvBatchStatuses.New, StringComparison.OrdinalIgnoreCase)))
            {
                Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(
                    Navigation.Uri, $"/inventory/goods-receipts/view/{result.Document.BatchNo}"));
                return;
            }

            if (PostSaveNotices.TryConsume(Navigation, out var savedNotice))
            {
                StatusMessage = savedNotice;
                _openedFromPostSave = true;
            }
        }
        finally
        {
            if (string.IsNullOrWhiteSpace(StatusMessage) && string.IsNullOrWhiteSpace(ErrorMessage))
            {
                StatusMessage = QaOpenedFromCase.Banner(QueryQaCase);
            }

            IsLoading = false;
        }
    }

    private void ApplyDocument(IvGoodsReceiptDocument doc)
    {
        _batchId = doc.Id;
        _loadedQaCaseNo = doc.QaCaseNo;
        BatchNoDisplay = doc.BatchNo.ToString();
        BatchStatusDisplay = doc.BatchStatus;
        TrxTypeDisplay = doc.TrxType;
        Header = new IvGoodsReceiptHeaderVm
        {
            TrxDate = doc.TrxDate == default ? DateTime.Today : doc.TrxDate.Date,
            TrxType = doc.TrxType,
            RefNo = doc.RefNo ?? string.Empty,
            Remark = doc.Remark,
            QaCaseNo = doc.QaCaseNo ?? string.Empty,
            QaDeliveryInstanceId = doc.QaDeliveryInstanceId
        };
        Lines = doc.Lines.Select(x => new IvGoodsReceiptLineVm
        {
            LineNo = x.LineNo,
            PoNo = x.PoNo,
            PoRelNo = x.PoRelNo,
            PoLineNo = x.PoLineNo,
            ICode = x.ICode,
            IDesc = x.IDesc ?? string.Empty,
            ToWarehouse = x.ToWarehouse,
            ToLocation = x.ToLocation ?? string.Empty,
            ToLotNo = x.ToLotNo ?? string.Empty,
            FrPurQty = x.FrPurQty,
            ToRecvQty = x.ToRecvQty,
            Uom = x.PurchaseUom ?? string.Empty,
            StdUom = x.StdUom,
            PackSz = x.PackSz,
            IStatus = x.IStatus,
            UnitPrice = x.UnitPrice,
            ExpiryDate = IsExpiryEnabled(x.LotControl, x.ExpiryControl) ? x.ExpiryDate : null,
            Remarks = x.Remarks,
            LotControl = x.LotControl,
            ExpiryControl = CanonicalExpiryControl(x.ExpiryControl)
        }).ToList();
    }

    private async Task LoadLookupsAsync()
    {
        var wh = await Lookups.ListActiveWarehousesAsync();
        var st = await Lookups.ListActiveStatusesAsync();

        if (!wh.Succeeded || !st.Succeeded)
        {
            ErrorMessage = wh.ErrorMessage ?? st.ErrorMessage ?? "Unable to load lookups.";
            Warehouses = [];
            Statuses = [];
            return;
        }

        Warehouses = wh.Rows;
        Statuses = st.Rows;
    }

    private async Task RefreshPeekBatchNoAsync()
    {
        var result = await GoodsReceipt.PeekNextBatchNoAsync();
        BatchNoDisplay = result.Succeeded ? result.PeekBatchNo.ToString() : "AUTO";
    }

    protected async Task OnTrxTypeChangedAsync(string? trxType)
    {
        var next = NormalizeTrxType(trxType);
        if (string.Equals(next, Header.TrxType, StringComparison.OrdinalIgnoreCase))
        {
            TrxTypeDisplay = next;
            return;
        }

        if (Lines.Count > 0)
        {
            _pendingTrxType = next;
            ConfirmTrxTypeVisible = true;
            TrxTypeDisplay = Header.TrxType;
            return;
        }

        Header.TrxType = next;
        TrxTypeDisplay = next;
        MarkDirty();
        await InvokeAsync(StateHasChanged);
    }

    protected void CancelTrxTypeChange()
    {
        ConfirmTrxTypeVisible = false;
        _pendingTrxType = null;
        TrxTypeDisplay = Header.TrxType;
    }

    protected void ConfirmTrxTypeChange()
    {
        ConfirmTrxTypeVisible = false;
        if (!string.IsNullOrWhiteSpace(_pendingTrxType))
        {
            Header.TrxType = _pendingTrxType;
            TrxTypeDisplay = _pendingTrxType;
            _pendingTrxType = null;
        }

        Lines = [];
        _editingLine = null;
        LinePopupVisible = false;
        MarkDirty();
    }

    protected async Task OpenPoPickerAsync()
    {
        if (!await CanMaintainLinesAsync())
        {
            return;
        }

        PoPickerError = null;
        PoPickerSearchText = string.Empty;
        PoPickerRows = [];
        SelectedPoPickerRows = [];
        PoPickerVisible = true;
        await SearchPoLinesAsync();
    }

    protected async Task OnPoPickerSearchChangedAsync(string? text)
    {
        PoPickerSearchText = text ?? string.Empty;
        var version = Interlocked.Increment(ref _poSearchVersion);
        await Task.Delay(350);
        if (version != _poSearchVersion || !PoPickerVisible)
        {
            return;
        }

        await SearchPoLinesAsync();
    }

    /// <summary>
    /// Magnifier action: cancels the pending debounce and searches the latest text exactly once.
    /// </summary>
    protected async Task ApplyPoPickerSearchAsync()
    {
        Interlocked.Increment(ref _poSearchVersion);
        if (!PoPickerVisible)
        {
            return;
        }

        await SearchPoLinesAsync();
    }

    protected async Task SearchPoLinesAsync()
    {
        PoPickerLoading = true;
        PoPickerError = null;
        try
        {
            var result = await GoodsReceipt.SearchPoLinesAsync(
                Header.TrxType,
                string.IsNullOrWhiteSpace(PoPickerSearchText) ? null : PoPickerSearchText.Trim());
            if (!result.Succeeded)
            {
                PoPickerError = result.ErrorMessage ?? "Unable to search PO lines.";
                PoPickerRows = [];
                SelectedPoPickerRows = [];
                return;
            }

            var existingKeys = Lines
                .Select(x => x.LineKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            PoPickerRows = result.PoLines
                .Where(x => !existingKeys.Contains(IvGoodsReceiptLineVm.BuildLineKey(x.PoNo, x.PoRelNo, x.PoLineNo)))
                .Select(IvGoodsReceiptPoPickerRow.FromLookup)
                .ToList();
            SelectedPoPickerRows = PoPickerRows.ToList();

            if (PoPickerRows.Count == 0)
            {
                PoPickerError = "No remaining PO lines match the current search.";
            }
        }
        finally
        {
            PoPickerLoading = false;
        }
    }

    protected void OnSelectedPoPickerRowsChanged(IReadOnlyList<object> selected)
    {
        SelectedPoPickerRows = selected.OfType<IvGoodsReceiptPoPickerRow>().ToList();
    }

    protected void ClosePoPicker() => PoPickerVisible = false;

    protected async Task AddFromPoAsync()
    {
        if (SelectedPoPickerRows.Count == 0)
        {
            PoPickerError = "Select at least one PO line.";
            return;
        }

        var added = 0;
        var reservedLotsByItem = Lines
            .Where(x => x.LotControl && !string.IsNullOrWhiteSpace(x.ToLotNo))
            .GroupBy(x => x.ICode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => x.ToLotNo).ToList(),
                StringComparer.OrdinalIgnoreCase);

        foreach (var row in SelectedPoPickerRows)
        {
            var key = IvGoodsReceiptLineVm.BuildLineKey(row.PoNo, row.PoRelNo, row.PoLineNo);
            if (Lines.Any(x => string.Equals(x.LineKey, key, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var warehouse = string.Empty;
            var location = string.Empty;
            var lotNo = string.Empty;

            if (IsStockGr)
            {
                warehouse = ResolveDefaultWarehouse(row.ToWarehouse, row.DefWarehouse);
                location = await ResolveDefaultLocationAsync(warehouse, row.DefLocation);
                if (row.LotControl)
                {
                    reservedLotsByItem.TryGetValue(row.ICode, out var reserved);
                    reserved ??= [];
                    var allocate = await GoodsReceipt.AllocateLotAsync(
                        row.ICode,
                        reserved,
                        IsEditMode ? BatchNo : null);
                    if (!allocate.Succeeded || string.IsNullOrWhiteSpace(allocate.AllocatedLotNo))
                    {
                        PoPickerError = allocate.ErrorMessage ?? $"Unable to allocate lot for item '{row.ICode}'.";
                        return;
                    }

                    lotNo = allocate.AllocatedLotNo;
                    reserved.Add(lotNo);
                    reservedLotsByItem[row.ICode] = reserved;
                }
            }

            Lines.Add(new IvGoodsReceiptLineVm
            {
                LineNo = (short)(Lines.Count + 1),
                PoNo = row.PoNo,
                PoRelNo = row.PoRelNo,
                PoLineNo = row.PoLineNo,
                ICode = row.ICode,
                IDesc = row.IDesc ?? string.Empty,
                FrPurQty = row.AvailableQty,
                ToRecvQty = row.AvailableQty,
                Uom = row.PurchaseUom ?? string.Empty,
                StdUom = row.StdUom,
                PackSz = row.PackSz,
                UnitPrice = row.UnitPrice,
                ToWarehouse = warehouse,
                ToLocation = location,
                ToLotNo = lotNo,
                IStatus = DefaultItemStatus(),
                LotControl = row.LotControl,
                ExpiryControl = CanonicalExpiryControl(row.ExpiryControl),
                DefLocation = row.DefLocation
            });
            added++;
        }

        if (added == 0)
        {
            PoPickerError = "Selected PO lines are already on this receipt.";
            return;
        }

        RenumberLines();
        MarkDirty();
        StatusMessage = added == 1 ? "1 PO line added." : $"{added} PO lines added.";
        PoPickerVisible = false;
        ErrorMessage = null;
    }

    protected async Task EditLineAsync(IvGoodsReceiptLineVm line)
    {
        if (IsSubmitting || !CanEditDocument)
        {
            return;
        }

        if (!await CanMaintainLinesAsync())
        {
            return;
        }

        _editingLine = line;
        LinePopup = new IvGoodsReceiptLinePopupVm
        {
            PoNo = line.PoNo,
            PoRelNo = line.PoRelNo,
            PoLineNo = line.PoLineNo,
            ICode = line.ICode,
            IDesc = line.IDesc,
            FrPurQty = line.FrPurQty,
            ToRecvQty = line.ToRecvQty,
            ToWarehouse = line.ToWarehouse,
            ToLocation = line.ToLocation,
            ToLotNo = line.ToLotNo,
            IStatus = line.IStatus,
            ExpiryDate = IsExpiryEnabled(line.LotControl, line.ExpiryControl) ? line.ExpiryDate : null,
            Remarks = line.Remarks,
            LotControl = line.LotControl,
            ExpiryControl = line.ExpiryControl,
            Uom = line.Uom
        };
        _pendingDefLocation = string.IsNullOrWhiteSpace(line.ToLocation) ? line.DefLocation : line.ToLocation;
        LinePopupError = null;
        LinePopupVisible = true;

        if (IsStockGr && !string.IsNullOrWhiteSpace(line.ToWarehouse))
        {
            await OnLineWarehouseChangedAsync(line.ToWarehouse);
        }
        else
        {
            Locations = [];
        }
    }

    protected Task OnLineRowDoubleClick(GridRowClickEventArgs args)
    {
        if (!CanEditDocument)
        {
            return Task.CompletedTask;
        }

        if (args.Grid.GetDataItem(args.VisibleIndex) is IvGoodsReceiptLineVm line)
        {
            return EditLineAsync(line);
        }

        return Task.CompletedTask;
    }

    protected async Task OnLineWarehouseChangedAsync(string? warehouse)
    {
        var previousLocation = LinePopup.ToLocation;
        LinePopup.ToWarehouse = warehouse ?? string.Empty;
        LinePopup.ToLocation = string.Empty;
        Locations = [];

        if (string.IsNullOrWhiteSpace(LinePopup.ToWarehouse))
        {
            LocationsLoading = false;
            _pendingDefLocation = null;
            return;
        }

        var version = Interlocked.Increment(ref _locationLoadVersion);
        LocationsLoading = true;
        var result = await Lookups.ListActiveLocationsAsync(LinePopup.ToWarehouse);
        if (version != _locationLoadVersion)
        {
            return;
        }

        LocationsLoading = false;
        if (!result.Succeeded)
        {
            LinePopupError = result.ErrorMessage;
            Locations = [];
            return;
        }

        Locations = result.Rows;
        if (!string.IsNullOrWhiteSpace(previousLocation)
            && Locations.Any(x => string.Equals(x.Code, previousLocation, StringComparison.OrdinalIgnoreCase)))
        {
            LinePopup.ToLocation = previousLocation;
        }
        else if (!string.IsNullOrWhiteSpace(_pendingDefLocation)
            && Locations.Any(x => string.Equals(x.Code, _pendingDefLocation, StringComparison.OrdinalIgnoreCase)))
        {
            LinePopup.ToLocation = _pendingDefLocation;
        }

        _pendingDefLocation = null;
    }

    protected async Task OnGenerateLotAsync()
    {
        LinePopupError = null;
        if (!LinePopup.LotControl || string.IsNullOrWhiteSpace(LinePopup.ICode))
        {
            return;
        }

        var reserved = Lines
            .Where(x => x != _editingLine
                && string.Equals(x.ICode, LinePopup.ICode, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(x.ToLotNo))
            .Select(x => x.ToLotNo)
            .ToList();

        var result = await GoodsReceipt.AllocateLotAsync(
            LinePopup.ICode,
            reserved,
            IsEditMode ? BatchNo : null);
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.AllocatedLotNo))
        {
            LinePopupError = result.ErrorMessage ?? "Unable to allocate lot number.";
            return;
        }

        LinePopup.ToLotNo = result.AllocatedLotNo;
    }

    protected void CommitLineEdit()
    {
        LinePopupError = ValidateStockReceiveLine(
            LinePopup.ToRecvQty,
            LinePopup.FrPurQty,
            LinePopup.ToWarehouse,
            LinePopup.ToLocation,
            LinePopup.ToLotNo,
            LinePopup.IStatus,
            LinePopup.ExpiryDate,
            LinePopup.LotControl,
            LinePopup.ExpiryControl,
            locationsLoaded: true,
            locationOptions: Locations);
        if (LinePopupError is not null || _editingLine is null)
        {
            return;
        }

        ApplyPopupToLine(_editingLine);
        LinePopupVisible = false;
        LinePopupError = null;
        ErrorMessage = null;
        _editingLine = null;
        MarkDirty();
    }

    protected void CancelLineEdit()
    {
        LinePopupVisible = false;
        LinePopupError = null;
        _editingLine = null;
    }

    protected void RemoveLine(IvGoodsReceiptLineVm line)
    {
        if (!CanEditDocument)
        {
            return;
        }

        if (_editingLine == line)
        {
            CancelLineEdit();
        }

        Lines.Remove(line);
        RenumberLines();
        MarkDirty();
    }

    protected async Task OnSaveAsync()
    {
        if (IsSubmitting || !CanEditDocument || (!IsNewMode && !_isDirty))
        {
            return;
        }

        var permission = IsNewMode ? PermissionCodes.Add : PermissionCodes.Edit;
        if (!await AccessRights.CanAsync(MenuCodes.InventoryGoodsReceipt, permission))
        {
            ErrorMessage = "Access denied.";
            return;
        }

        if (Lines.Count == 0)
        {
            ErrorMessage = "Add at least one receipt line from a purchase order.";
            return;
        }

        foreach (var line in Lines)
        {
            var error = ValidateStockReceiveLine(
                line.ToRecvQty,
                line.FrPurQty,
                line.ToWarehouse,
                line.ToLocation,
                line.ToLotNo,
                line.IStatus,
                line.ExpiryDate,
                line.LotControl,
                line.ExpiryControl,
                locationsLoaded: false,
                locationOptions: null);
            if (error is not null)
            {
                ErrorMessage = $"Line {line.LineNo}: {error}";
                return;
            }
        }

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;

        try
        {
            var normalizedQaCase = string.IsNullOrWhiteSpace(Header.QaCaseNo)
                ? null
                : Header.QaCaseNo.Trim().ToUpperInvariant();
            var qaDeliveryId = string.Equals(normalizedQaCase, _loadedQaCaseNo, StringComparison.OrdinalIgnoreCase)
                ? Header.QaDeliveryInstanceId
                : null;
            var request = new IvGoodsReceiptSaveRequest
            {
                TrxType = Header.TrxType,
                TrxDate = Header.TrxDate,
                RefNo = Header.RefNo,
                Remark = Header.Remark,
                QaCaseNo = IsStockGr ? normalizedQaCase : null,
                QaDeliveryInstanceId = IsStockGr ? qaDeliveryId : null,
                Lines = Lines.Select(x => new IvGoodsReceiptLineRequest
                {
                    PoNo = x.PoNo,
                    PoRelNo = x.PoRelNo,
                    PoLineNo = x.PoLineNo,
                    ToWarehouse = x.ToWarehouse,
                    ToLocation = string.IsNullOrWhiteSpace(x.ToLocation) ? null : x.ToLocation,
                    ToLotNo = string.IsNullOrWhiteSpace(x.ToLotNo) ? null : x.ToLotNo,
                    ToRecvQty = x.ToRecvQty,
                    IStatus = x.IStatus,
                    ExpiryDate = x.ExpiryDate,
                    Remarks = x.Remarks
                }).ToList()
            };

            var result = IsNewMode
                ? await GoodsReceipt.SaveNewAsync(request)
                : await GoodsReceipt.UpdateAsync(BatchNo!.Value, request);

            if (result.Succeeded)
            {
                _isDirty = false;
                var savedBatchNo = result.BatchNo > 0 ? result.BatchNo : (BatchNo ?? 0);
                var savedMessage = savedBatchNo > 0
                    ? $"Goods receipt {savedBatchNo} saved."
                    : "Goods receipt saved.";

                if (IsNewMode)
                {
                    if (savedBatchNo <= 0)
                    {
                        ErrorMessage = "Goods receipt saved, but its batch number was not returned. Reload the list to continue.";
                        return;
                    }

                    var targetRoute = CanEditPermission
                        ? $"/inventory/goods-receipts/edit/{savedBatchNo}"
                        : $"/inventory/goods-receipts/view/{savedBatchNo}";
                    PostSaveNotices.Set(targetRoute, savedMessage);
                    Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(Navigation.Uri, targetRoute));
                    return;
                }

                if (result.Document is not null)
                {
                    ApplyDocument(result.Document);
                }
                else if (savedBatchNo > 0)
                {
                    var refreshed = await GoodsReceipt.GetAsync(savedBatchNo);
                    if (refreshed.Succeeded && refreshed.Document is not null)
                    {
                        ApplyDocument(refreshed.Document);
                    }
                }

                StatusMessage = savedMessage;
                return;
            }

            ErrorMessage = result.ErrorMessage ?? "Unable to save goods receipt.";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected Task OnCancelAsync()
    {
        if (_isDirty || (IsNewMode && Lines.Count > 0))
        {
            ConfirmDiscardVisible = true;
            return Task.CompletedTask;
        }

        DocumentReturnNavigation.NavigateBack(Navigation, "/inventory/goods-receipts");
        return Task.CompletedTask;
    }

    protected void OnNewGrn()
    {
        if (!CanShowNewAction)
        {
            return;
        }

        Navigation.NavigateTo("/inventory/goods-receipts/new");
    }

    protected void MarkDirty()
    {
        if (CanEditDocument)
        {
            _isDirty = true;
            _openedFromPostSave = false;
            StatusMessage = null;
        }
    }

    protected void OnQaOutcomeChanged(QaOutcomeDisplay? outcome) => QaOutcome = outcome;

    protected void OnQaStatusMessage(string message) => StatusMessage = message;

    protected Task OnCloseAsync()
    {
        DocumentReturnNavigation.NavigateBack(Navigation, "/inventory/goods-receipts");
        return Task.CompletedTask;
    }

    protected void OnEditFromView()
    {
        if (BatchNo is null or <= 0)
        {
            return;
        }

        Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(Navigation.Uri, $"/inventory/goods-receipts/edit/{BatchNo.Value}"));
    }

    protected void OnKeepEditing() => ConfirmDiscardVisible = false;

    protected void ConfirmDiscardAsync()
    {
        ConfirmDiscardVisible = false;
        _isDirty = false;
        DocumentReturnNavigation.NavigateBack(Navigation, "/inventory/goods-receipts");
    }

    protected void DismissStatus() => StatusMessage = null;

    protected void DismissError() => ErrorMessage = null;

    protected static string DisplayOrDash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value;

    protected static string TrxTypeLabel(string? trxType) =>
        string.Equals(trxType, IvTrxTypes.NonStockGoodsReceive, StringComparison.OrdinalIgnoreCase)
            ? "Indirect NG"
            : "Stock GR";

    protected static string StatusChipClass(string? status)
    {
        if (string.Equals(status, IvItemStatuses.Active, StringComparison.OrdinalIgnoreCase))
        {
            return "mr-status is-on";
        }

        if (string.Equals(status, IvItemStatuses.Damaged, StringComparison.OrdinalIgnoreCase))
        {
            return "mr-status is-off";
        }

        return "mr-status is-hold";
    }

    private async Task<bool> CanMaintainLinesAsync()
    {
        var permission = IsNewMode ? PermissionCodes.Add : PermissionCodes.Edit;
        if (!await AccessRights.CanAsync(MenuCodes.InventoryGoodsReceipt, permission))
        {
            ErrorMessage = "Access denied.";
            return false;
        }

        return true;
    }

    private string? ValidateStockReceiveLine(
        decimal toRecvQty,
        decimal frPurQty,
        string? toWarehouse,
        string? toLocation,
        string? toLotNo,
        string? iStatus,
        DateTime? expiryDate,
        bool lotControl,
        string? expiryControl,
        bool locationsLoaded,
        IReadOnlyList<IvCodeLookupRow>? locationOptions)
    {
        if (toRecvQty <= 0m)
        {
            return "Receive quantity must be greater than zero.";
        }

        if (toRecvQty > frPurQty)
        {
            return $"Receive quantity cannot exceed the balance ({frPurQty:n4}).";
        }

        if (!IsStockGr)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(toWarehouse))
        {
            return "Warehouse is required.";
        }

        if (locationsLoaded && locationOptions is { Count: > 0 } && string.IsNullOrWhiteSpace(toLocation))
        {
            return "Location is required.";
        }

        if (locationsLoaded
            && locationOptions is { Count: > 0 }
            && !string.IsNullOrWhiteSpace(toLocation)
            && !locationOptions.Any(x => string.Equals(x.Code, toLocation, StringComparison.OrdinalIgnoreCase)))
        {
            return $"Location '{toLocation}' is not valid for warehouse '{toWarehouse}'.";
        }

        if (string.IsNullOrWhiteSpace(iStatus))
        {
            return "Item status is required.";
        }

        if (!string.IsNullOrWhiteSpace(toLotNo) && toLotNo.Trim().Length > 50)
        {
            return "Lot number must be at most 50 characters.";
        }

        var policy = CanonicalExpiryControl(expiryControl);
        if (lotControl && !string.Equals(policy, IvExpiryControlModes.None, StringComparison.Ordinal))
        {
            if (string.Equals(policy, IvExpiryControlModes.Required, StringComparison.Ordinal)
                && expiryDate is null)
            {
                return "Expiry date is required for this item.";
            }

            if (expiryDate is not null && expiryDate.Value.Date < Header.TrxDate.Date)
            {
                return "Expiry date cannot be earlier than the receipt transaction date.";
            }
        }

        return null;
    }

    private void ApplyPopupToLine(IvGoodsReceiptLineVm line)
    {
        line.ToRecvQty = LinePopup.ToRecvQty;
        line.ToWarehouse = (LinePopup.ToWarehouse ?? string.Empty).Trim();
        line.ToLocation = (LinePopup.ToLocation ?? string.Empty).Trim();
        line.ToLotNo = LinePopup.LotControl ? (LinePopup.ToLotNo ?? string.Empty).Trim() : string.Empty;
        line.IStatus = (LinePopup.IStatus ?? IvItemStatuses.Active).Trim().ToUpperInvariant();
        line.ExpiryDate = IsExpiryEnabled(LinePopup.LotControl, LinePopup.ExpiryControl)
            ? LinePopup.ExpiryDate
            : null;
        line.Remarks = string.IsNullOrWhiteSpace(LinePopup.Remarks) ? null : LinePopup.Remarks.Trim();
    }

    private void RenumberLines()
    {
        short n = 1;
        foreach (var line in Lines)
        {
            line.LineNo = n++;
        }
    }

    private string DefaultItemStatus() =>
        Statuses.Any(x => string.Equals(x.Code, IvItemStatuses.Active, StringComparison.OrdinalIgnoreCase))
            ? IvItemStatuses.Active
            : (Statuses.FirstOrDefault()?.Code ?? IvItemStatuses.Active);

    private string ResolveDefaultWarehouse(string? poWarehouse, string? defWarehouse)
    {
        foreach (var candidate in new[] { poWarehouse, defWarehouse })
        {
            var code = (candidate ?? string.Empty).Trim();
            if (code.Length == 0)
            {
                continue;
            }

            if (Warehouses.Any(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)))
            {
                return code;
            }
        }

        return string.Empty;
    }

    private async Task<string> ResolveDefaultLocationAsync(string warehouse, string? defLocation)
    {
        if (string.IsNullOrWhiteSpace(warehouse) || string.IsNullOrWhiteSpace(defLocation))
        {
            return string.Empty;
        }

        var result = await Lookups.ListActiveLocationsAsync(warehouse);
        if (!result.Succeeded)
        {
            return string.Empty;
        }

        return result.Rows.Any(x => string.Equals(x.Code, defLocation, StringComparison.OrdinalIgnoreCase))
            ? defLocation.Trim()
            : string.Empty;
    }

    private static string NormalizeTrxType(string? trxType) =>
        string.Equals((trxType ?? string.Empty).Trim(), IvTrxTypes.NonStockGoodsReceive, StringComparison.OrdinalIgnoreCase)
            ? IvTrxTypes.NonStockGoodsReceive
            : IvTrxTypes.GoodsReceive;

    internal static string CanonicalExpiryControl(string? value) =>
        IvExpiryControlModes.TryNormalize(value, out var normalized)
            ? normalized
            : IvExpiryControlModes.None;

    private static bool IsExpiryEnabled(bool lotControl, string? expiryControl) =>
        lotControl
        && !string.Equals(
            CanonicalExpiryControl(expiryControl),
            IvExpiryControlModes.None,
            StringComparison.Ordinal);

    private static IvGoodsReceiptHeaderVm CreateHeader() =>
        new()
        {
            TrxDate = DateTime.Today,
            TrxType = IvTrxTypes.GoodsReceive,
            RefNo = string.Empty
        };
}

public sealed record IvGoodsReceiptTrxTypeOption(string Code, string Label);

public sealed class IvGoodsReceiptHeaderVm
{
    public DateTime TrxDate { get; set; } = DateTime.Today;
    public string TrxType { get; set; } = IvTrxTypes.GoodsReceive;
    public string RefNo { get; set; } = string.Empty;
    public string? Remark { get; set; }
    public string QaCaseNo { get; set; } = string.Empty;
    public Guid? QaDeliveryInstanceId { get; set; }
}

public sealed class IvGoodsReceiptLineVm
{
    public short LineNo { get; set; }
    public string PoNo { get; set; } = string.Empty;
    public short PoRelNo { get; set; }
    public short PoLineNo { get; set; }
    public string ICode { get; set; } = string.Empty;
    public string IDesc { get; set; } = string.Empty;
    public string ToWarehouse { get; set; } = string.Empty;
    public string ToLocation { get; set; } = string.Empty;
    public string ToLotNo { get; set; } = string.Empty;
    public decimal FrPurQty { get; set; }
    public decimal ToRecvQty { get; set; }
    public string Uom { get; set; } = string.Empty;
    public string? StdUom { get; set; }
    public decimal PackSz { get; set; }
    public string IStatus { get; set; } = IvItemStatuses.Active;
    public decimal UnitPrice { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public string? Remarks { get; set; }
    public bool LotControl { get; set; }
    public string ExpiryControl { get; set; } = IvExpiryControlModes.None;
    public string? DefLocation { get; set; }

    public string LineKey => BuildLineKey(PoNo, PoRelNo, PoLineNo);
    public decimal ToStdQty => PoOrderCalc.ComputeStdQty(ToRecvQty, PackSz);
    public decimal Amount => decimal.Round(ToRecvQty * UnitPrice, 2);

    public static string BuildLineKey(string poNo, short poRelNo, short poLineNo) =>
        $"{poNo}|{poRelNo}|{poLineNo}";
}

public sealed class IvGoodsReceiptLinePopupVm
{
    public string PoNo { get; set; } = string.Empty;
    public short PoRelNo { get; set; }
    public short PoLineNo { get; set; }
    public string ICode { get; set; } = string.Empty;
    public string IDesc { get; set; } = string.Empty;
    public decimal FrPurQty { get; set; }
    public decimal ToRecvQty { get; set; }
    public string ToWarehouse { get; set; } = string.Empty;
    public string ToLocation { get; set; } = string.Empty;
    public string ToLotNo { get; set; } = string.Empty;
    public string IStatus { get; set; } = IvItemStatuses.Active;
    public DateTime? ExpiryDate { get; set; }
    public string? Remarks { get; set; }
    public bool LotControl { get; set; }
    public string ExpiryControl { get; set; } = IvExpiryControlModes.None;
    public string Uom { get; set; } = string.Empty;
}

public sealed class IvGoodsReceiptPoPickerRow
{
    public string RowKey { get; init; } = string.Empty;
    public string PoNo { get; init; } = string.Empty;
    public short PoRelNo { get; init; }
    public short PoLineNo { get; init; }
    public string ICode { get; init; } = string.Empty;
    public string? IDesc { get; init; }
    public string? VendCode { get; init; }
    public string? VendName { get; init; }
    public decimal BalanceQty { get; init; }
    public decimal DraftQty { get; init; }
    public decimal AvailableQty { get; init; }
    public string? PurchaseUom { get; init; }
    public string? StdUom { get; init; }
    public decimal PackSz { get; init; }
    public decimal UnitPrice { get; init; }
    public string? ToWarehouse { get; init; }
    public string? DefWarehouse { get; init; }
    public string? DefLocation { get; init; }
    public bool LotControl { get; init; }
    public string ExpiryControl { get; init; } = IvExpiryControlModes.None;

    public static IvGoodsReceiptPoPickerRow FromLookup(IvGoodsReceiptPoLineLookupRow row) =>
        new()
        {
            RowKey = IvGoodsReceiptLineVm.BuildLineKey(row.PoNo, row.PoRelNo, row.PoLineNo),
            PoNo = row.PoNo,
            PoRelNo = row.PoRelNo,
            PoLineNo = row.PoLineNo,
            ICode = row.ICode,
            IDesc = row.IDesc,
            VendCode = row.VendCode,
            VendName = row.VendName,
            BalanceQty = row.BalanceQty,
            DraftQty = row.DraftQty,
            AvailableQty = row.AvailableQty,
            PurchaseUom = row.PurchaseUom,
            StdUom = row.StdUom,
            PackSz = row.PackSz,
            UnitPrice = row.UnitPrice,
            ToWarehouse = row.ToWarehouse,
            DefWarehouse = row.DefWarehouse,
            DefLocation = row.DefLocation,
            LotControl = row.LotControl,
            ExpiryControl = IvGoodsReceipt.CanonicalExpiryControl(row.ExpiryControl)
        };
}
