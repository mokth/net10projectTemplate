using System.Collections;
using DevExpress.Blazor;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.UI.Admin.Master;
using ErpWeb.UI.Components.Common.DataGrid;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace ErpWeb.UI.Purchase.Masters;

public partial class PoVendorByItemList : PageBase
{
    [Inject] private IPoMasterRefService Masters { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;

    private DxGrid? _grid;
    private readonly List<PoVendorByItemListRow> _selectedRows = [];

    protected VendorByItemGridDataSource DataSource { get; private set; } = default!;
    protected bool IsBootstrapping = true;
    protected bool IsSubmitting;
    protected bool FilterPopupVisible;
    protected bool PopupVisible;
    protected bool ConfirmDeleteVisible;
    protected bool IsEditMode;
    protected bool EditEnabled;
    protected bool CanAdd;
    protected bool CanEdit;
    protected bool CanDelete;
    protected bool CanExport;
    protected bool CanViewCost;
    protected int TotalCount;
    protected string? StatusMessage;

    protected string SearchText = string.Empty;
    protected string? VendorCode;
    protected string? ItemCode;
    protected string? Currency;
    protected string? Status;

    protected string? DraftVendorCode;
    protected string? DraftItemCode;
    protected string? DraftCurrency;
    protected string? DraftStatus;

    protected PoVendorByItemEditVm EditModel { get; set; } = new();

    protected IReadOnlyList<string> StatusOptions { get; } = ["ACTIVE", "INACTIVE"];

    protected bool HasActiveFilters =>
        !string.IsNullOrWhiteSpace(SearchText)
        || !string.IsNullOrWhiteSpace(VendorCode)
        || !string.IsNullOrWhiteSpace(ItemCode)
        || !string.IsNullOrWhiteSpace(Currency)
        || !string.IsNullOrWhiteSpace(Status);

    protected string PopupHeaderText =>
        !IsEditMode
            ? "New Supplier Price"
            : (EditEnabled ? "Edit Supplier Price" : "View Supplier Price");

    protected string ConfirmDeleteMessage =>
        _selectedRows.Count == 1
            ? $"Delete supplier price record for '{_selectedRows[0].Vendor}' / '{_selectedRows[0].ICode}'?"
            : $"Delete {_selectedRows.Count} selected supplier price records?";

    protected List<ButtonInfo> ToolbarButtons
    {
        get
        {
            var list = new List<ButtonInfo>();
            if (CanAdd)
            {
                list.Add(new() { Text = "NEW", IConClass = "fas fa-plus", Style = "primary" });
            }

            if (CanDelete)
            {
                list.Add(new() { Text = "DELETE", IConClass = "far fa-trash-alt", Style = "danger", ToolTip = "Delete selected" });
            }

            if (CanExport)
            {
                list.Add(new() { Text = "EXPORT", IConClass = "fa-solid fa-file-excel", Style = "primary" });
            }

            return list;
        }
    }

    protected List<ButtonInfo> RowActionButtons
    {
        get
        {
            var actions = new List<ButtonInfo>
            {
                new() { Text = "VIEW", IConClass = "fa-regular fa-eye", Style = "primary", ToolTip = "View" }
            };
            if (CanEdit)
            {
                actions.Add(new() { Text = "EDIT", IConClass = "far fa-edit", Style = "primary", ToolTip = "Edit" });
            }

            return actions;
        }
    }

    protected List<GridColumnData> Columns
    {
        get
        {
            var cols = new List<GridColumnData>
            {
                new() { Caption = "Item Code", FieldName = nameof(PoVendorByItemListRow.ICode), Size = GridColumnSize.Code, SortIndex = 0, SortOrder = GridColumnSortOrder.Ascending, VisibleIndex = 1 },
                new() { Caption = "Description", FieldName = nameof(PoVendorByItemListRow.IDesc), Size = GridColumnSize.Description, VisibleIndex = 2 },
                new() { Caption = "Supplier", FieldName = nameof(PoVendorByItemListRow.Vendor), Size = GridColumnSize.Code, VisibleIndex = 3 },
                new() { Caption = "Supplier Name", FieldName = nameof(PoVendorByItemListRow.VendorName), Size = GridColumnSize.Name, VisibleIndex = 4 },
                new() { Caption = "Vendor Part No", FieldName = nameof(PoVendorByItemListRow.VendorPartNo), Size = GridColumnSize.Reference, VisibleIndex = 5 },
                new() { Caption = "Curr", FieldName = nameof(PoVendorByItemListRow.Currency), Size = GridColumnSize.Small, VisibleIndex = 6 }
            };

            int idx = 7;
            if (CanViewCost)
            {
                cols.Add(new() { Caption = "Agreed Price", FieldName = nameof(PoVendorByItemListRow.UnitPrice), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = idx++ });
            }

            cols.AddRange(
            [
                new() { Caption = "Pur UOM", FieldName = nameof(PoVendorByItemListRow.PurUom), Size = GridColumnSize.Small, VisibleIndex = idx++ },
                new() { Caption = "Pack Size", FieldName = nameof(PoVendorByItemListRow.PackSize), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Quantity, VisibleIndex = idx++ },
                new() { Caption = "Lead (Days)", FieldName = nameof(PoVendorByItemListRow.LeadTime), DataType = "int", Size = GridColumnSize.Small, VisibleIndex = idx++ },
                new() { Caption = "Price Tol %", FieldName = nameof(PoVendorByItemListRow.PriceTolerance), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Percent, VisibleIndex = idx++ },
                new() { Caption = "Qty Tol %", FieldName = nameof(PoVendorByItemListRow.Tolerance), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Percent, VisibleIndex = idx++ },
                new() { Caption = "Branch", FieldName = nameof(PoVendorByItemListRow.BranchCode), Size = GridColumnSize.Small, VisibleIndex = idx++ },
                new() { Caption = "Status", FieldName = nameof(PoVendorByItemListRow.Status), Size = GridColumnSize.Status, VisibleIndex = idx++ },
                ..AuditColumns.For(startVisibleIndex: idx)
            ]);

            return cols;
        }
    }

    protected override async Task OnPageInitializedAsync()
    {
        CanAdd = await AccessRights.CanAsync(MenuCodes.PurchaseVendorByItem, PermissionCodes.Add);
        CanEdit = await AccessRights.CanAsync(MenuCodes.PurchaseVendorByItem, PermissionCodes.Edit);
        CanDelete = await AccessRights.CanAsync(MenuCodes.PurchaseVendorByItem, PermissionCodes.Delete);
        CanExport = await AccessRights.CanAsync(MenuCodes.PurchaseVendorByItem, PermissionCodes.Export);
        CanViewCost = await AccessRights.CanAsync(MenuCodes.PurchaseVendorByItem, PermissionCodes.ViewCost);

        DataSource = new VendorByItemGridDataSource(
            Masters.SearchVendorByItemsAsync,
            count => TotalCount = count,
            msg => ErrorMessage = msg);
        DataSource.UpdateFilters(BuildQuery());
        IsBootstrapping = false;
    }

    protected void OnGridInstance(DxGrid grid) => _grid = grid;

    protected void DismissStatus() => StatusMessage = null;

    protected void DismissError() => ErrorMessage = null;

    protected void OnSearchTextChanged(string? value) => SearchText = value ?? string.Empty;

    protected Task ApplySearchAsync() => ReloadGridAsync();

    protected void OpenFilterPopup()
    {
        DraftVendorCode = VendorCode;
        DraftItemCode = ItemCode;
        DraftCurrency = Currency;
        DraftStatus = Status;
        FilterPopupVisible = true;
    }

    protected Task OnDraftVendorChangedAsync(string? code)
    {
        DraftVendorCode = Clean(code);
        return Task.CompletedTask;
    }

    protected Task OnDraftItemChangedAsync(string? code)
    {
        DraftItemCode = Clean(code);
        return Task.CompletedTask;
    }

    protected async Task ApplyFiltersAsync()
    {
        VendorCode = Clean(DraftVendorCode);
        ItemCode = Clean(DraftItemCode);
        Currency = Clean(DraftCurrency);
        Status = Clean(DraftStatus);
        FilterPopupVisible = false;
        await ReloadGridAsync();
    }

    protected async Task ClearFiltersAsync()
    {
        SearchText = string.Empty;
        VendorCode = null;
        ItemCode = null;
        Currency = null;
        Status = null;
        DraftVendorCode = null;
        DraftItemCode = null;
        DraftCurrency = null;
        DraftStatus = null;
        FilterPopupVisible = false;
        await ReloadGridAsync();
    }

    protected void OnSelectionsChanged(List<PoVendorByItemListRow> rows)
    {
        _selectedRows.Clear();
        if (rows is not null)
        {
            _selectedRows.AddRange(rows);
        }
    }

    protected async Task OnToolbarButtonAsync(SelectedButtonInfo<PoVendorByItemListRow> info)
    {
        switch ((info.SelectedButton.Text ?? string.Empty).ToUpperInvariant())
        {
            case "NEW":
                OpenNewPopup();
                break;
            case "DELETE":
                BeginDelete();
                break;
            case "REFRESH":
                await ReloadGridAsync();
                break;
            case "EXPORT":
                ExportRows();
                break;
        }
    }

    protected async Task OnRowActionAsync(SelectedButtonInfo<PoVendorByItemListRow> info)
    {
        if (info.SelectedRow is null)
        {
            return;
        }

        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        if (mode == "VIEW")
        {
            await OpenExistingPopupAsync(info.SelectedRow.Id, editable: false);
        }
        else if (mode == "EDIT")
        {
            await OpenExistingPopupAsync(info.SelectedRow.Id, editable: true);
        }
    }

    private void OpenNewPopup()
    {
        if (!CanAdd)
        {
            return;
        }

        EditModel = new PoVendorByItemEditVm
        {
            Currency = "MYR",
            PackSize = 1m,
            Status = "ACTIVE"
        };
        IsEditMode = false;
        EditEnabled = true;
        ErrorMessage = null;
        PopupVisible = true;
    }

    private async Task OpenExistingPopupAsync(int id, bool editable)
    {
        if (editable && !CanEdit)
        {
            return;
        }

        var result = await Masters.GetVendorByItemAsync(id);
        if (!result.Succeeded || result.Data is null)
        {
            ErrorMessage = result.Message ?? "Unable to load supplier price record.";
            return;
        }

        EditModel = result.Data;
        IsEditMode = true;
        EditEnabled = editable;
        ErrorMessage = null;
        PopupVisible = true;
    }

    protected void SwitchViewToEdit()
    {
        if (!CanEdit)
        {
            return;
        }

        EditEnabled = true;
    }

    protected void OnEditSupplierSelected(PoSupplierLookupRow row)
    {
        EditModel.Vendor = row.SuppCode;
        EditModel.VendorName = row.SuppName;
        if (!string.IsNullOrWhiteSpace(row.Currency))
        {
            EditModel.Currency = row.Currency;
        }
    }

    protected void OnEditSupplierCleared()
    {
        EditModel.Vendor = string.Empty;
        EditModel.VendorName = null;
    }

    protected void OnEditItemSelected(PoPurchasingItemLookupRow row)
    {
        EditModel.ICode = row.ICode;
        EditModel.IDesc = row.IDesc;
        EditModel.PurUom = row.PurchaseUom ?? row.StdUom;
        EditModel.PackSize = row.PackSz > 0m ? row.PackSz : 1m;
        if (CanViewCost && EditModel.UnitPrice is null && row.UnitPrice.HasValue)
        {
            EditModel.UnitPrice = row.UnitPrice;
        }
    }

    protected void OnEditItemCleared()
    {
        EditModel.ICode = string.Empty;
        EditModel.IDesc = null;
    }

    protected async Task HandleValidSubmitAsync()
    {
        if (IsSubmitting || !EditEnabled)
        {
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        try
        {
            var result = await Masters.SaveVendorByItemAsync(EditModel, isNew: !IsEditMode);
            if (!result.Succeeded)
            {
                ErrorMessage = SaRefListMessages.FormatResultMessage(result);
                return;
            }

            PopupVisible = false;
            StatusMessage = IsEditMode
                ? "Supplier price updated."
                : "Supplier price created.";
            await ReloadGridAsync();
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private void BeginDelete()
    {
        if (!CanDelete)
        {
            return;
        }

        if (_selectedRows.Count == 0)
        {
            StatusMessage = "Select at least one row to delete.";
            return;
        }

        ConfirmDeleteVisible = true;
    }

    protected async Task ConfirmDeleteAsync()
    {
        if (IsSubmitting || _selectedRows.Count == 0)
        {
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        try
        {
            var tokens = _selectedRows
                .Select(r => new IvMasterKeyToken { Code = r.Id.ToString(), RowVersion = r.RowVersion })
                .ToList();
            var result = await Masters.DeleteVendorByItemsAsync(tokens);
            if (!result.Succeeded)
            {
                ErrorMessage = SaRefListMessages.FormatResultMessage(result);
                return;
            }

            ConfirmDeleteVisible = false;
            _selectedRows.Clear();
            StatusMessage = "Supplier price record(s) deleted.";
            await ReloadGridAsync();
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected void ClosePopup()
    {
        PopupVisible = false;
        ErrorMessage = null;
        IsSubmitting = false;
    }

    protected void CloseConfirmDelete()
    {
        ConfirmDeleteVisible = false;
        IsSubmitting = false;
    }

    private void ExportRows()
    {
        if (!CanExport)
        {
            return;
        }

        var q = BuildQuery();
        var args = new Dictionary<string, string?>
        {
            ["searchText"] = q.SearchText,
            ["vendorCode"] = q.VendorCode,
            ["itemCode"] = q.ItemCode,
            ["currency"] = q.Currency,
            ["status"] = q.Status
        };
        Navigation.NavigateTo(QueryHelpers.AddQueryString("/purchase/vendor-items/export", args), forceLoad: true);
    }

    private async Task ReloadGridAsync()
    {
        ErrorMessage = null;
        _selectedRows.Clear();
        DataSource.UpdateFilters(BuildQuery());
        _grid?.Reload();
        await InvokeAsync(StateHasChanged);
    }

    private PoVendorByItemQuery BuildQuery() => new()
    {
        SearchText = Clean(SearchText),
        VendorCode = Clean(VendorCode),
        ItemCode = Clean(ItemCode),
        Currency = Clean(Currency),
        Status = Clean(Status)
    };

    private static string? Clean(string? v) =>
        string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    protected sealed class VendorByItemGridDataSource : GridCustomDataSource
    {
        private readonly Func<PoVendorByItemQuery, CancellationToken, Task<IvMasterOperationResult<PoInquiryPage<PoVendorByItemListRow>>>> _loader;
        private readonly Action<int> _onCount;
        private readonly Action<string?> _onError;
        private PoVendorByItemQuery _filters = new();

        public VendorByItemGridDataSource(
            Func<PoVendorByItemQuery, CancellationToken, Task<IvMasterOperationResult<PoInquiryPage<PoVendorByItemListRow>>>> loader,
            Action<int> onCount,
            Action<string?> onError)
        {
            _loader = loader;
            _onCount = onCount;
            _onError = onError;
        }

        public void UpdateFilters(PoVendorByItemQuery filters) => _filters = new PoVendorByItemQuery
        {
            SearchText = filters.SearchText,
            VendorCode = filters.VendorCode,
            ItemCode = filters.ItemCode,
            Currency = filters.Currency,
            Status = filters.Status
        };

        public override async Task<int> GetItemCountAsync(
            GridCustomDataSourceCountOptions options,
            CancellationToken cancellationToken)
        {
            var q = Clone(_filters, 0, 1);
            var res = await _loader(q, cancellationToken);
            if (!res.Succeeded)
            {
                _onError(res.Message);
                _onCount(0);
                return 0;
            }

            var total = res.Data?.TotalCount ?? 0;
            _onCount(total);
            return total;
        }

        public override async Task<IList> GetItemsAsync(
            GridCustomDataSourceItemsOptions options,
            CancellationToken cancellationToken)
        {
            var q = Clone(_filters, Math.Max(0, options.StartIndex), options.Count <= 0 ? 50 : options.Count);
            var res = await _loader(q, cancellationToken);
            if (!res.Succeeded)
            {
                _onError(res.Message);
                return new List<PoVendorByItemListRow>();
            }

            _onCount(res.Data?.TotalCount ?? 0);
            return (res.Data?.Rows ?? []).ToList();
        }

        private static PoVendorByItemQuery Clone(PoVendorByItemQuery src, int skip, int take) => new()
        {
            SearchText = src.SearchText,
            VendorCode = src.VendorCode,
            ItemCode = src.ItemCode,
            Currency = src.Currency,
            Status = src.Status,
            Skip = skip,
            Take = take
        };
    }
}
