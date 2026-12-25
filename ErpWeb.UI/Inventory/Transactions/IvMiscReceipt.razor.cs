using DevExpress.Blazor;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.UI.Components.Pages;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Inventory.Transactions;

public partial class IvMiscReceipt : PageBase
{
    [Parameter] public string Mode { get; set; } = "new";
    [Parameter] public int? BatchNo { get; set; }
    [SupplyParameterFromQuery(Name = "qaCase")] public string? QueryQaCase { get; set; }

    [Inject] private IIvMiscReceiptService MiscReceipt { get; set; } = default!;
    [Inject] private IIvInventoryLookupService Lookups { get; set; } = default!;
    [Inject] private ICurrentDateService Dates { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    [Inject] private EntryPostSaveNoticeService PostSaveNotices { get; set; } = default!;

    protected string? StatusMessage;
    protected bool IsLoading = true;
    protected bool IsSubmitting;
    protected bool PopupVisible;
    protected bool ConfirmDiscardVisible;
    protected string? PopupError;
    protected string BatchNoDisplay = "AUTO";
    protected string BatchStatusDisplay = IvBatchStatuses.New;
    protected bool LocationsLoading;
    protected bool CanAddPermission;
    protected bool CanEditPermission;
    protected QaOutcomeDisplay? QaOutcome;
    private int _locationLoadVersion;
    private string? _pendingDefLocation;
    private IvMiscReceiptLineVm? _editingLine;
    private bool _lookupsLoaded;
    private string? _loadedKey;
    private bool _isDirty;
    private bool _openedFromPostSave;
    private int? _batchId;
    private readonly InventoryLotEntryState _lotEntry = new();

    protected IvMiscReceiptHeaderVm Header { get; set; } = CreateHeader();
    protected List<IvMiscReceiptLineVm> Lines { get; set; } = [];
    protected IvMiscReceiptPopupVm Popup { get; set; } = new();
    protected IReadOnlyList<IvCodeLookupRow> Warehouses { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Locations { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Classes { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Uoms { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> Statuses { get; set; } = [];
    protected IReadOnlyList<IvMiscReceiptVendorLookupRow> Vendors { get; set; } = [];
    protected IReadOnlyList<string> CostEvidenceTypes { get; } =
    [
        InventoryCostEvidenceTypes.ManualApproved,
        InventoryCostEvidenceTypes.ZeroCostApproved,
        InventoryCostEvidenceTypes.OpeningApproved
    ];

    protected bool IsNewMode => string.Equals(Mode, "new", StringComparison.OrdinalIgnoreCase);
    protected bool IsEditMode => string.Equals(Mode, "edit", StringComparison.OrdinalIgnoreCase);
    protected bool IsViewMode => !IsNewMode && !IsEditMode;

    protected bool CanEditDocument =>
        (IsNewMode && CanAddPermission)
        || (IsEditMode && CanEditPermission);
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
        ? "New miscellaneous receipt"
        : IsEditMode
            ? "Edit miscellaneous receipt"
            : "View miscellaneous receipt";

    protected string ModeChip => IsNewMode ? "New" : IsEditMode ? "Edit" : "View";

    protected decimal DocumentTotal => Lines.Sum(x => x.Amount);
    protected decimal PopupAmount => decimal.Round(Popup.Quantity * Popup.UnitPrice, 2);
    protected bool CanSave => CanEditDocument && !IsSubmitting && (IsNewMode || _isDirty) && Lines.Count > 0;
    protected bool IsPosted => string.Equals(BatchStatusDisplay, IvBatchStatuses.Posted, StringComparison.OrdinalIgnoreCase);
    protected bool CanRequestQa =>
        IsViewMode
        && BatchNo is > 0
        && _batchId is > 0
        && Lines.Count > 0
        && IsPosted;
    protected string? QaIneligibleHint => IsViewMode && !IsPosted && BatchNo is > 0
        ? "Post this Miscellaneous Receipt to request QA."
        : null;
    protected string QaReturnUrl => BatchNo is > 0
        ? $"/inventory/misc-receipt/view/{BatchNo.Value}"
        : "/inventory/misc-receipt";
    protected bool IsEditingLine => _editingLine is not null;
    protected string PopupTitle => IsEditingLine ? "Edit receipt line" : "Add receipt line";
    protected string PopupPrimaryText => IsEditingLine ? "Update item" : "Add item";
    protected string LineCountLabel => Lines.Count == 1 ? "1 line" : $"{Lines.Count} lines";

    protected override Task OnPageInitializedAsync() => Task.CompletedTask;

    protected override async Task OnParametersSetAsync()
    {
        await base.OnParametersSetAsync();

        if (!_lookupsLoaded)
        {
            CanAddPermission = await AccessRights.CanAsync(MenuCodes.InventoryMiscReceipt, PermissionCodes.Add);
            CanEditPermission = await AccessRights.CanAsync(MenuCodes.InventoryMiscReceipt, PermissionCodes.Edit);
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
        PopupVisible = false;
        ConfirmDiscardVisible = false;
        _editingLine = null;
        _isDirty = false;
        _openedFromPostSave = false;
        QaOutcome = null;

        try
        {
            if (IsNewMode)
            {
                _batchId = null;
                Header = CreateHeader();
                Lines = [];
                BatchStatusDisplay = IvBatchStatuses.New;
                if (!CanAddPermission)
                {
                    ErrorMessage = "You do not have permission to create miscellaneous receipts.";
                    return;
                }
                await RefreshPeekBatchNoAsync();
                return;
            }

            if (BatchNo is null or <= 0)
            {
                ErrorMessage = "Batch number is required.";
                Navigation.NavigateTo("/inventory/misc-receipt");
                return;
            }

            var result = await MiscReceipt.GetAsync(BatchNo.Value);
            if (!result.Succeeded || result.Document is null)
            {
                ErrorMessage = result.ErrorMessage ?? "Unable to load miscellaneous receipt.";
                Navigation.NavigateTo("/inventory/misc-receipt");
                return;
            }

            ApplyDocument(result.Document);

            if (IsEditMode
                && (!CanEditPermission
                    || !string.Equals(result.Document.BatchStatus, IvBatchStatuses.New, StringComparison.OrdinalIgnoreCase)))
            {
                Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(
                    Navigation.Uri, $"/inventory/misc-receipt/view/{result.Document.BatchNo}"));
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

    private void ApplyDocument(IvMiscReceiptDocument doc)
    {
        _batchId = doc.Id;
        BatchNoDisplay = doc.BatchNo.ToString();
        BatchStatusDisplay = doc.BatchStatus;
        Header = new IvMiscReceiptHeaderVm
        {
            TrxDate = doc.TrxDate == default ? DateTime.Today : doc.TrxDate.Date,
            RefNo = doc.RefNo ?? string.Empty,
            Remark = doc.Remark,
            VendCode = doc.VendCode,
            VendName = doc.VendName,
            SupplierDoNo = doc.SupplierDoNo
        };
        Lines = doc.Lines.Select(x => new IvMiscReceiptLineVm
        {
            LineNo = x.LineNo,
            ICode = x.ICode,
            IDesc = x.IDesc ?? string.Empty,
            ToWarehouse = x.ToWarehouse,
            ToLocation = x.ToLocation ?? string.Empty,
            ToLotNo = x.ToLotNo ?? string.Empty,
            Quantity = x.Quantity,
            Uom = x.Uom ?? string.Empty,
            IClassCode = x.IClassCode ?? string.Empty,
            IStatus = x.IStatus,
            PriceConfirmed = x.PriceConfirmed,
            UnitPrice = x.UnitPrice,
            CostEvidenceType = x.CostEvidenceType,
            CostOverrideReason = x.CostOverrideReason,
            ExpiryDate = x.ExpiryDate,
            Reason = x.Reason,
            Remarks = x.Remarks,
            LotControl = x.LotControl
        }).ToList();
    }

    private async Task LoadLookupsAsync()
    {
        var wh = await Lookups.ListActiveWarehousesAsync();
        var cls = await Lookups.ListActiveClassesAsync();
        var uom = await Lookups.ListActiveUomsAsync();
        var st = await Lookups.ListActiveStatusesAsync();
        var mrLookups = await MiscReceipt.GetLookupsAsync();

        if (!wh.Succeeded || !cls.Succeeded || !uom.Succeeded || !st.Succeeded || !mrLookups.Succeeded)
        {
            ErrorMessage = wh.ErrorMessage ?? cls.ErrorMessage ?? uom.ErrorMessage ?? st.ErrorMessage
                ?? mrLookups.ErrorMessage
                ?? "Unable to load lookups.";
            Warehouses = [];
            Classes = [];
            Uoms = [];
            Statuses = [];
            Vendors = [];
            return;
        }

        Warehouses = wh.Rows;
        Classes = cls.Rows;
        Uoms = uom.Rows;
        Statuses = st.Rows;
        Vendors = mrLookups.Vendors;
    }

    protected Task OnVendCodeChangedAsync(string? value)
    {
        Header.VendCode = value;
        Header.VendName = Vendors
            .FirstOrDefault(x => string.Equals(x.SuppCode, value, StringComparison.OrdinalIgnoreCase))
            ?.SuppName;
        MarkDirty();
        return Task.CompletedTask;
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

    private async Task RefreshPeekBatchNoAsync()
    {
        var result = await MiscReceipt.PeekNextBatchNoAsync();
        BatchNoDisplay = result.Succeeded ? result.PeekBatchNo.ToString() : "AUTO";
    }

    protected async Task OnNewLineClickAsync()
    {
        if (!await CanMaintainLinesAsync())
        {
            return;
        }

        _editingLine = null;
        _lotEntry.Reset();
        Popup = CreateBlankPopup();
        Popup.ToLotNo = string.Empty;
        Popup.ExpiryDate = null;
        Locations = [];
        _pendingDefLocation = null;
        PopupError = null;
        PopupVisible = true;
    }

    protected async Task EditLineAsync(IvMiscReceiptLineVm line)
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
        Popup = new IvMiscReceiptPopupVm
        {
            ICode = line.ICode,
            IDesc = line.IDesc,
            ToLotNo = line.ToLotNo,
            Quantity = line.Quantity,
            ToWarehouse = line.ToWarehouse,
            Uom = line.Uom,
            ToLocation = line.ToLocation,
            PriceConfirmed = line.PriceConfirmed,
            UnitPrice = line.UnitPrice,
            CostEvidenceType = line.CostEvidenceType,
            CostOverrideReason = line.CostOverrideReason,
            IClassCode = line.IClassCode,
            IStatus = line.IStatus,
            Reason = line.Reason,
            ExpiryDate = line.ExpiryDate,
            Remarks = line.Remarks,
            LotControl = line.LotControl
        };
        _lotEntry.InitializeExisting(line.ICode);
        _pendingDefLocation = line.ToLocation;
        PopupError = null;
        PopupVisible = true;

        if (!string.IsNullOrWhiteSpace(line.ToWarehouse))
        {
            await OnWarehouseChangedAsync(line.ToWarehouse);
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

        if (args.Grid.GetDataItem(args.VisibleIndex) is IvMiscReceiptLineVm line)
        {
            return EditLineAsync(line);
        }

        return Task.CompletedTask;
    }

    protected async Task OnItemSelectedAsync(IvStockMasterLookupRow item)
    {
        Popup.ICode = item.ICode;
        Popup.IDesc = item.IDesc ?? string.Empty;
        Popup.IClassCode = item.IClassCode ?? string.Empty;
        Popup.Uom = item.StdUom ?? string.Empty;
        Popup.LotControl = item.LotControl;
        Popup.UnitPrice = item.PurchasePrice ?? 0m;
        Popup.PriceConfirmed = false;
        Popup.CostEvidenceType = null;
        Popup.CostOverrideReason = null;
        _pendingDefLocation = item.DefLocation;

        if (!string.IsNullOrWhiteSpace(item.DefWarehouse) &&
            Warehouses.Any(w => string.Equals(w.Code, item.DefWarehouse, StringComparison.OrdinalIgnoreCase)))
        {
            await OnWarehouseChangedAsync(item.DefWarehouse);
        }
        else
        {
            Popup.ToWarehouse = string.Empty;
            Popup.ToLocation = string.Empty;
            Locations = [];
        }

        var result = _lotEntry.SelectItem(item.ICode, item.LotControl, NextLotNo);
        switch (result.Change)
        {
            case LotEntryChange.Keep:
                break;
            case LotEntryChange.Clear:
                Popup.ToLotNo = string.Empty;
                Popup.ExpiryDate = null;
                break;
            case LotEntryChange.NewLot:
                Popup.ToLotNo = result.LotNo ?? string.Empty;
                Popup.ExpiryDate = null;
                break;
        }
    }

    protected async Task OnWarehouseChangedAsync(string? warehouse)
    {
        Popup.ToWarehouse = warehouse ?? string.Empty;
        Popup.ToLocation = string.Empty;
        Locations = [];

        if (string.IsNullOrWhiteSpace(Popup.ToWarehouse))
        {
            LocationsLoading = false;
            return;
        }

        var version = Interlocked.Increment(ref _locationLoadVersion);
        LocationsLoading = true;
        var result = await Lookups.ListActiveLocationsAsync(Popup.ToWarehouse);
        if (version != _locationLoadVersion)
        {
            return;
        }

        LocationsLoading = false;
        if (!result.Succeeded)
        {
            PopupError = result.ErrorMessage;
            Locations = [];
            return;
        }

        Locations = result.Rows;
        if (!string.IsNullOrWhiteSpace(_pendingDefLocation) &&
            Locations.Any(x => string.Equals(x.Code, _pendingDefLocation, StringComparison.OrdinalIgnoreCase)))
        {
            Popup.ToLocation = _pendingDefLocation;
        }

        _pendingDefLocation = null;
    }

    protected void OnCommitLine()
    {
        if (Popup.LotControl && string.IsNullOrWhiteSpace(Popup.ToLotNo))
        {
            try
            {
                Popup.ToLotNo = NextLotNo();
            }
            catch (Exception ex)
            {
                PopupError = ex.Message;
                return;
            }
        }

        PopupError = ValidatePopup();
        if (PopupError is not null)
        {
            return;
        }

        if (_editingLine is not null)
        {
            ApplyPopupToLine(_editingLine);
        }
        else
        {
            var line = new IvMiscReceiptLineVm { LineNo = (short)(Lines.Count + 1) };
            ApplyPopupToLine(line);
            Lines.Add(line);
        }

        PopupVisible = false;
        PopupError = null;
        ErrorMessage = null;
        _editingLine = null;
        MarkDirty();
    }

    protected void OnPopupCancel()
    {
        PopupVisible = false;
        PopupError = null;
        _editingLine = null;
    }

    protected void RemoveLine(IvMiscReceiptLineVm line)
    {
        if (!CanEditDocument)
        {
            return;
        }

        if (_editingLine == line)
        {
            OnPopupCancel();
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
        if (!await AccessRights.CanAsync(MenuCodes.InventoryMiscReceipt, permission))
        {
            ErrorMessage = "Access denied.";
            return;
        }

        if (Lines.Count == 0)
        {
            ErrorMessage = "Add at least one receipt line.";
            return;
        }

        var missingReason = Lines.FirstOrDefault(x => string.IsNullOrWhiteSpace(x.Reason));
        if (missingReason is not null)
        {
            ErrorMessage = $"Line {missingReason.LineNo}: reason is required.";
            return;
        }

        var supplierDo = Header.SupplierDoNo?.Trim();
        if (!string.IsNullOrEmpty(supplierDo) && supplierDo.Length > 30)
        {
            ErrorMessage = "Supplier DO must be at most 30 characters.";
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;

        try
        {
            var request = new IvMiscReceiptSaveRequest
            {
                TrxDate = Header.TrxDate,
                RefNo = Header.RefNo,
                Remark = Header.Remark,
                VendCode = Header.VendCode,
                SupplierDoNo = Header.SupplierDoNo,
                Lines = Lines.Select(x => new IvMiscReceiptLineRequest
                {
                    ICode = x.ICode,
                    IDesc = x.IDesc,
                    ToWarehouse = x.ToWarehouse,
                    ToLocation = x.ToLocation,
                    ToLotNo = x.ToLotNo,
                    Quantity = x.Quantity,
                    Uom = x.Uom,
                    IClassCode = x.IClassCode,
                    IStatus = x.IStatus,
                    PriceConfirmed = x.PriceConfirmed,
                    UnitPrice = x.UnitPrice,
                    CostEvidenceType = x.CostEvidenceType,
                    CostOverrideReason = x.CostOverrideReason,
                    ExpiryDate = x.ExpiryDate,
                    Reason = x.Reason,
                    Remarks = x.Remarks
                }).ToList()
            };

            var result = IsNewMode
                ? await MiscReceipt.SaveNewAsync(request)
                : await MiscReceipt.UpdateAsync(BatchNo!.Value, request);

            if (result.Succeeded)
            {
                _isDirty = false;
                var savedBatchNo = result.BatchNo > 0 ? result.BatchNo : (BatchNo ?? 0);
                var savedMessage = savedBatchNo > 0
                    ? $"Miscellaneous receipt {savedBatchNo} saved."
                    : "Miscellaneous receipt saved.";

                if (IsNewMode)
                {
                    if (savedBatchNo <= 0)
                    {
                        ErrorMessage = "Miscellaneous receipt saved, but its batch number was not returned. Reload the list to continue.";
                        return;
                    }

                    var targetRoute = CanEditPermission
                        ? $"/inventory/misc-receipt/edit/{savedBatchNo}"
                        : $"/inventory/misc-receipt/view/{savedBatchNo}";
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
                    var refreshed = await MiscReceipt.GetAsync(savedBatchNo);
                    if (refreshed.Succeeded && refreshed.Document is not null)
                    {
                        ApplyDocument(refreshed.Document);
                    }
                }

                StatusMessage = savedMessage;
                return;
            }

            ErrorMessage = result.ErrorMessage ?? "Unable to save miscellaneous receipt.";
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected void OnQaOutcomeChanged(QaOutcomeDisplay? outcome) => QaOutcome = outcome;

    protected void OnQaStatusMessage(string message) => StatusMessage = message;

    protected Task OnCancelAsync()
    {
        if (_isDirty || (IsNewMode && Lines.Count > 0))
        {
            ConfirmDiscardVisible = true;
            return Task.CompletedTask;
        }

        DocumentReturnNavigation.NavigateBack(Navigation, "/inventory/misc-receipt");
        return Task.CompletedTask;
    }

    protected void OnNewReceipt()
    {
        if (!CanShowNewAction)
        {
            return;
        }

        Navigation.NavigateTo("/inventory/misc-receipt/new");
    }

    protected Task OnCloseAsync()
    {
        DocumentReturnNavigation.NavigateBack(Navigation, "/inventory/misc-receipt");
        return Task.CompletedTask;
    }

    protected void OnEditFromView()
    {
        if (BatchNo is null or <= 0)
        {
            return;
        }

        Navigation.NavigateTo(DocumentReturnNavigation.PreserveReturnUrl(Navigation.Uri, $"/inventory/misc-receipt/edit/{BatchNo.Value}"));
    }

    protected void OnKeepEditing() => ConfirmDiscardVisible = false;

    protected void ConfirmDiscardAsync()
    {
        ConfirmDiscardVisible = false;
        _isDirty = false;
        DocumentReturnNavigation.NavigateBack(Navigation, "/inventory/misc-receipt");
    }

    protected void DismissStatus() => StatusMessage = null;

    protected void DismissError() => ErrorMessage = null;

    protected static string DisplayOrDash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value;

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
        if (!await AccessRights.CanAsync(MenuCodes.InventoryMiscReceipt, permission))
        {
            ErrorMessage = "Access denied.";
            return false;
        }

        return true;
    }

    private string? ValidatePopup()
    {
        if (string.IsNullOrWhiteSpace(Popup.ICode))
        {
            return "Item code is required.";
        }

        if (string.IsNullOrWhiteSpace(Popup.ToWarehouse))
        {
            return "Warehouse is required.";
        }

        if (Locations.Count > 0 && string.IsNullOrWhiteSpace(Popup.ToLocation))
        {
            return "Location is required.";
        }

        if (string.IsNullOrWhiteSpace(Popup.Uom))
        {
            return "UOM is required.";
        }

        if (string.IsNullOrWhiteSpace(Popup.IClassCode))
        {
            return "Item class is required.";
        }

        if (string.IsNullOrWhiteSpace(Popup.IStatus))
        {
            return "Item status is required.";
        }

        if (Popup.Quantity <= 0)
        {
            return "Quantity must be greater than zero.";
        }

        if (Popup.UnitPrice < 0)
        {
            return "Unit price cannot be negative.";
        }

        if (!string.IsNullOrWhiteSpace(Popup.CostEvidenceType)
            && Popup.UnitPrice == 0m
            && !string.Equals(Popup.CostEvidenceType, InventoryCostEvidenceTypes.ZeroCostApproved, StringComparison.OrdinalIgnoreCase))
        {
            return "Zero-cost receipts require ZERO_COST_APPROVED evidence.";
        }

        if (string.Equals(Popup.CostEvidenceType, InventoryCostEvidenceTypes.ZeroCostApproved, StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(Popup.CostOverrideReason))
        {
            return "A cost approval reason is required for zero-cost receipts.";
        }

        if (string.IsNullOrWhiteSpace(Popup.Reason))
        {
            return "Reason is required.";
        }

        if (Popup.Reason.Trim().Length > 50)
        {
            return "Reason must be at most 50 characters.";
        }

        if (Popup.LotControl)
        {
            if (Popup.ExpiryDate is null)
            {
                return "Expiry date is required for this item.";
            }

            if (Popup.ExpiryDate.Value.Date < Header.TrxDate.Date)
            {
                return "Expiry date cannot be earlier than the transaction date.";
            }
        }

        return null;
    }

    private string NextLotNo()
    {
        var prefix = DateTime.Today.ToString("yyMMdd");
        var used = Lines
            .Where(x => x != _editingLine && !string.IsNullOrWhiteSpace(x.ToLotNo))
            .Select(x => x.ToLotNo)
            .ToList();
        return IvLotNumberGenerator.AllocateAsync(
                1,
                prefix,
                1,
                autoGenerate: true,
                used,
                _ => Task.FromResult(false))
            .GetAwaiter()
            .GetResult()[0];
    }

    private void ApplyPopupToLine(IvMiscReceiptLineVm line)
    {
        line.ICode = Popup.ICode.Trim();
        line.IDesc = Popup.IDesc.Trim();
        line.ToWarehouse = Popup.ToWarehouse.Trim();
        line.ToLocation = (Popup.ToLocation ?? string.Empty).Trim();
        line.ToLotNo = Popup.LotControl ? Popup.ToLotNo.Trim() : string.Empty;
        line.Quantity = Popup.Quantity;
        line.Uom = Popup.Uom.Trim();
        line.IClassCode = Popup.IClassCode.Trim();
        line.IStatus = Popup.IStatus.Trim().ToUpperInvariant();
        line.UnitPrice = Popup.UnitPrice;
        line.PriceConfirmed = Popup.PriceConfirmed;
        line.CostEvidenceType = string.IsNullOrWhiteSpace(Popup.CostEvidenceType)
            ? null
            : Popup.CostEvidenceType.Trim().ToUpperInvariant();
        line.CostOverrideReason = string.IsNullOrWhiteSpace(Popup.CostOverrideReason)
            ? null
            : Popup.CostOverrideReason.Trim();
        line.ExpiryDate = Popup.LotControl ? Popup.ExpiryDate : null;
        line.Reason = string.IsNullOrWhiteSpace(Popup.Reason) ? null : Popup.Reason.Trim();
        line.Remarks = string.IsNullOrWhiteSpace(Popup.Remarks) ? null : Popup.Remarks.Trim();
        line.LotControl = Popup.LotControl;
    }

    private void RenumberLines()
    {
        short n = 1;
        foreach (var line in Lines)
        {
            line.LineNo = n++;
        }
    }

    private IvMiscReceiptPopupVm CreateBlankPopup() =>
        new()
        {
            IStatus = Statuses.Any(x =>
                string.Equals(x.Code, IvItemStatuses.Active, StringComparison.OrdinalIgnoreCase))
                ? IvItemStatuses.Active
                : (Statuses.FirstOrDefault()?.Code ?? string.Empty)
        };

    private static IvMiscReceiptHeaderVm CreateHeader() =>
        new()
        {
            TrxDate = DateTime.Today,
            RefNo = string.Empty
        };
}

public sealed class IvMiscReceiptHeaderVm
{
    public DateTime TrxDate { get; set; } = DateTime.Today;
    public string RefNo { get; set; } = string.Empty;
    public string? Remark { get; set; }
    public string? VendCode { get; set; }
    public string? VendName { get; set; }
    public string? SupplierDoNo { get; set; }
}

public sealed class IvMiscReceiptLineVm
{
    public short LineNo { get; set; }
    public string ICode { get; set; } = string.Empty;
    public string IDesc { get; set; } = string.Empty;
    public string ToWarehouse { get; set; } = string.Empty;
    public string ToLocation { get; set; } = string.Empty;
    public string ToLotNo { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public string Uom { get; set; } = string.Empty;
    public string IClassCode { get; set; } = string.Empty;
    public string IStatus { get; set; } = IvItemStatuses.Active;
    public bool PriceConfirmed { get; set; }
    public decimal UnitPrice { get; set; }
    public string? CostEvidenceType { get; set; }
    public string? CostOverrideReason { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public string? Reason { get; set; }
    public string? Remarks { get; set; }
    public bool LotControl { get; set; }
    public decimal Amount => decimal.Round(Quantity * UnitPrice, 2);
}

public sealed class IvMiscReceiptPopupVm
{
    public string ICode { get; set; } = string.Empty;
    public string IDesc { get; set; } = string.Empty;
    public string ToLotNo { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public string ToWarehouse { get; set; } = string.Empty;
    public string Uom { get; set; } = string.Empty;
    public string ToLocation { get; set; } = string.Empty;
    public bool PriceConfirmed { get; set; }
    public decimal UnitPrice { get; set; }
    public string? CostEvidenceType { get; set; }
    public string? CostOverrideReason { get; set; }
    public string IClassCode { get; set; } = string.Empty;
    public string IStatus { get; set; } = IvItemStatuses.Active;
    public string? Reason { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public string? Remarks { get; set; }
    public bool LotControl { get; set; }
}
