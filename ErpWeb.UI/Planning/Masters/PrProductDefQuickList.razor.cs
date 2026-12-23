using DevExpress.Blazor;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Planning;
using ErpWeb.Core.Security;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.UI.Components.Common.DataGrid;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Timer = System.Timers.Timer;

namespace ErpWeb.UI.Planning.Masters;

public partial class PrProductDefQuickList : PageBase, IDisposable
{
    [Inject] private IPrProductDefService ProductDefs { get; set; } = default!;
    [Inject] private IIvInventoryLookupService Lookups { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;

    private DxGrid? _grid;
    private Timer? _searchDebounce;
    private int _searchVersion;
    private bool _disposed;
    private readonly List<PrProductDefListRow> _selectedRows = [];

    protected bool IsBootstrapping = true;
    protected bool IsSubmitting;
    protected bool FilterPopupVisible;
    protected bool ConfirmVisible;
    protected bool ConfirmVersionVisible;
    protected bool CopyPopupVisible;
    protected string? StatusMessage;
    protected string SearchText = string.Empty;
    protected int TotalCount;
    protected List<PrProductDefListRow> CompactRows { get; set; } = [];

    protected bool CanAdd;
    protected bool CanEdit;
    protected bool CanDelete;

    protected string? AppliedProdCode;
    protected string? AppliedProdDesc;
    protected string? AppliedComponentCode;
    protected string? AppliedComponentDesc;
    protected string? AppliedWarehouse;
    protected bool? AppliedIsActive;

    protected string DraftProdCode = string.Empty;
    protected string DraftProdDesc = string.Empty;
    protected string DraftComponentCode = string.Empty;
    protected string DraftComponentDesc = string.Empty;
    protected string? DraftWarehouse;
    protected string DraftActiveKey = "all";

    protected PrProductDefListRow? PendingVersionRow;
    protected PrProductDefListRow? CopySourceRow;
    protected string? CopyTargetProdCode;
    protected string? CopyTargetProdDesc;
    protected string CopyTargetDefinitionCode = PrProductDefinitionCodes.Standard;
    protected string? CopyPopupError;

    protected IReadOnlyList<IvCodeLookupRow> Warehouses { get; set; } = [];
    protected PrProductDefGridDataSource DataSource { get; private set; } = default!;

    protected string TotalCountLabel => TotalCount == 1 ? "1 setup" : $"{TotalCount:N0} setups";

    protected bool HasActiveFilters =>
        !string.IsNullOrWhiteSpace(SearchText)
        || !string.IsNullOrWhiteSpace(AppliedProdCode)
        || !string.IsNullOrWhiteSpace(AppliedProdDesc)
        || !string.IsNullOrWhiteSpace(AppliedComponentCode)
        || !string.IsNullOrWhiteSpace(AppliedComponentDesc)
        || !string.IsNullOrWhiteSpace(AppliedWarehouse)
        || AppliedIsActive is not null;

    protected string ConfirmMessage { get; set; } = string.Empty;

    protected IReadOnlyList<ActiveFilterOption> ActiveFilterOptions { get; } =
    [
        new("all", "All"),
        new("active", "Active"),
        new("inactive", "Inactive")
    ];

    protected List<GridColumnData> Columns { get; } =
    [
        new() { Caption = "Product Code", FieldName = nameof(PrProductDefListRow.ProdCode), Width = "140px", MinWidth = 120, SortIndex = 0, VisibleIndex = 1 },
        new() { Caption = "Product Description", FieldName = nameof(PrProductDefListRow.ProdDesc), Width = "240px", MinWidth = 200, VisibleIndex = 2 },
        new() { Caption = "Setup code", FieldName = nameof(PrProductDefListRow.DefinitionCode), Width = "130px", MinWidth = 110, VisibleIndex = 3 },
        new() { Caption = "Setup name", FieldName = nameof(PrProductDefListRow.DefinitionName), Width = "160px", MinWidth = 130, VisibleIndex = 4 },
        new() { Caption = "Usual setup", FieldName = nameof(PrProductDefListRow.IsDefaultDefinition), DataType = "bool", Width = "100px", VisibleIndex = 5 },
        new() { Caption = "Version in use", FieldName = nameof(PrProductDefListRow.ActiveVersion), DataType = "number", Width = "120px", VisibleIndex = 6 },
        new() { Caption = "Latest version", FieldName = nameof(PrProductDefListRow.LatestVersion), DataType = "number", Width = "115px", VisibleIndex = 7 },
        new() { Caption = "Latest status", FieldName = nameof(PrProductDefListRow.LatestStatus), Width = "120px", VisibleIndex = 8 },
        new() { Caption = "Item supply", FieldName = nameof(PrProductDefListRow.MfgType), Width = "140px", VisibleIndex = 9 },
        new() { Caption = "Materials", FieldName = nameof(PrProductDefListRow.BomItemCount), DataType = "number", Width = "100px", VisibleIndex = 10 },
        ..AuditColumns.For(startVisibleIndex: 11)
    ];

    protected List<ButtonInfo> Buttons { get; set; } = [];
    protected List<ButtonInfo> ActionButtons { get; set; } = [];

    protected static bool IsDraft(PrProductDefListRow row) =>
        string.Equals(row.LatestStatus, PrBomStatuses.Draft, StringComparison.OrdinalIgnoreCase);

    protected override async Task OnPageInitializedAsync()
    {
        DataSource = new PrProductDefGridDataSource(LoadPageAsync);

        CanAdd = await AccessRights.CanAsync(MenuCodes.PlanningProductDef, PermissionCodes.Add);
        CanEdit = await AccessRights.CanAsync(MenuCodes.PlanningProductDef, PermissionCodes.Edit);
        CanDelete = await AccessRights.CanAsync(MenuCodes.PlanningProductDef, PermissionCodes.Delete);

        Buttons =
        [
            new() { Text = "New setup", IConClass = "fas fa-plus", Style = "primary", Enabled = CanAdd },
            new() { Text = "Delete", IConClass = "far fa-trash-alt", Style = "danger", Enabled = CanDelete }
        ];

        ActionButtons =
        [
            new() { Text = "View", IConClass = "fa-regular fa-eye", Style = "primary", ToolTip = "View production setup" },
            new() { Text = "Edit", IConClass = "far fa-edit", Style = "primary", ToolTip = "Edit draft or create a new version", Enabled = CanEdit || CanAdd },
            new() { Text = "Copy", IConClass = "fa-regular fa-copy", Style = "primary", ToolTip = "Copy this setup to another product", Enabled = CanAdd },
            new() { Text = "Materials", IConClass = "fa-solid fa-sitemap", Style = "primary", ToolTip = "View the full material list" }
        ];

        var warehouses = await Lookups.ListActiveWarehousesAsync();
        Warehouses = warehouses.Succeeded ? warehouses.Rows : [];
        if (!warehouses.Succeeded)
        {
            ErrorMessage = warehouses.ErrorMessage ?? "Unable to load warehouses.";
        }

        SyncDataSourceFilters();
        await RefreshCompactPreviewAsync();
        IsBootstrapping = false;
    }

    protected void OnGridInstance(DxGrid gridInstance) => _grid = gridInstance;

    protected void OnCustomizeCellDisplayText(GridCustomizeCellDisplayTextEventArgs args)
    {
        if (args.FieldName == nameof(PrProductDefListRow.LatestStatus) && args.Value is string status)
            args.DisplayText = ProductionSetupText.Status(status);
        else if (args.FieldName == nameof(PrProductDefListRow.MfgType) && args.Value is string mfgType)
            args.DisplayText = ProductionSetupText.ManufacturingType(mfgType);
        else if (args.FieldName == nameof(PrProductDefListRow.ActiveVersion) && args.Value is null)
            args.DisplayText = "Not in use";
    }

    protected void OnSelectionsEvent(List<PrProductDefListRow> list)
    {
        _selectedRows.Clear();
        _selectedRows.AddRange(list);
    }

    protected Task OnButtonClick(SelectedButtonInfo<PrProductDefListRow> info)
    {
        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        switch (mode)
        {
            case "NEW SETUP":
                if (!CanAdd) { StatusMessage = "Access Denied!!"; return Task.CompletedTask; }
                Navigation.NavigateTo("/planning/product-definitions-quick/new");
                break;
            case "DELETE":
                if (!CanDelete) { StatusMessage = "Access Denied!!"; return Task.CompletedTask; }
                if (_selectedRows.Count == 0)
                {
                    ErrorMessage = "Select at least one production setup.";
                    return Task.CompletedTask;
                }

                ConfirmMessage = _selectedRows.Count == 1
                    ? $"Delete production setup {_selectedRows[0].ProdCode} [{_selectedRows[0].DefinitionCode}]?"
                    : $"Delete {_selectedRows.Count} production setups?";
                ConfirmVisible = true;
                break;
        }

        return Task.CompletedTask;
    }

    protected async Task OnActionClick(SelectedButtonInfo<PrProductDefListRow> info)
    {
        if (info.SelectedRow is null)
        {
            StatusMessage = "No record selected.";
            return;
        }

        var row = info.SelectedRow;
        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        switch (mode)
        {
            case "VIEW":
                OpenDefinition("view", row.ProdCode, row.DefinitionCode);
                break;
            case "EDIT":
                await RequestEditAsync(row);
                break;
            case "COPY":
                OpenCopyPopup(row);
                break;
            case "MATERIALS":
                Navigation.NavigateTo(
                    $"/planning/product-definitions/explode/{Uri.EscapeDataString(row.ProdCode)}/{Uri.EscapeDataString(row.DefinitionCode)}");
                break;
        }
    }

    protected void OpenDefinition(string mode, string prodCode, string definitionCode) =>
        Navigation.NavigateTo(
            $"/planning/product-definitions-quick/{mode}/{Uri.EscapeDataString(prodCode)}/{Uri.EscapeDataString(definitionCode)}");

    protected void OpenView(PrProductDefListRow row) =>
        OpenDefinition("view", row.ProdCode, row.DefinitionCode);

    protected Task RequestEditAsync(PrProductDefListRow row)
    {
        if (IsDraft(row))
        {
            if (!CanEdit)
            {
                StatusMessage = "Access Denied!!";
                return Task.CompletedTask;
            }

            OpenDefinition("edit", row.ProdCode, row.DefinitionCode);
            return Task.CompletedTask;
        }

        if (!CanAdd)
        {
            StatusMessage = "Add permission is required to create a new version.";
            return Task.CompletedTask;
        }

        PendingVersionRow = row;
        ConfirmVersionVisible = true;
        return Task.CompletedTask;
    }

    protected void CloseVersionConfirm()
    {
        ConfirmVersionVisible = false;
        PendingVersionRow = null;
    }

    protected async Task ConfirmCreateNewVersionAsync()
    {
        if (PendingVersionRow is null)
        {
            return;
        }

        var row = PendingVersionRow;
        IsSubmitting = true;
        ErrorMessage = null;
        try
        {
            var revision = await ProductDefs.CreateNewVersionAsync(
                row.ProdCode, row.DefinitionCode, row.LatestVersion);
            if (!revision.Succeeded || revision.Data is null)
            {
                ErrorMessage = revision.Message ?? "Unable to create a new Product Definition version.";
                return;
            }

            ConfirmVersionVisible = false;
            PendingVersionRow = null;
            OpenDefinition("edit", row.ProdCode, row.DefinitionCode);
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected void OpenCopyPopup(PrProductDefListRow row)
    {
        if (!CanAdd)
        {
            StatusMessage = "Add permission is required to copy a production setup.";
            return;
        }

        CopySourceRow = row;
        CopyTargetProdCode = null;
        CopyTargetProdDesc = null;
        CopyTargetDefinitionCode = PrProductDefinitionCodes.Standard;
        CopyPopupError = null;
        CopyPopupVisible = true;
    }

    protected void CloseCopyPopup()
    {
        CopyPopupVisible = false;
        CopySourceRow = null;
        CopyPopupError = null;
    }

    protected Task OnCopyTargetProdCodeChanged(string? code)
    {
        CopyTargetProdCode = code;
        if (string.IsNullOrWhiteSpace(code))
        {
            CopyTargetProdDesc = null;
        }

        return Task.CompletedTask;
    }

    protected Task OnCopyTargetProductSelected(IvStockMasterLookupRow row)
    {
        CopyTargetProdCode = row.ICode;
        CopyTargetProdDesc = row.IDesc;
        CopyPopupError = null;
        return Task.CompletedTask;
    }

    protected async Task ProceedCopyAsync()
    {
        CopyPopupError = null;
        if (CopySourceRow is null)
        {
            return;
        }

        var targetProd = (CopyTargetProdCode ?? string.Empty).Trim().ToUpperInvariant();
        if (targetProd.Length == 0)
        {
            CopyPopupError = "Choose a target product first.";
            return;
        }

        var targetDef = PrProductDefinitionCodes.Normalize(CopyTargetDefinitionCode);
        if (targetDef.Length == 0)
        {
            targetDef = PrProductDefinitionCodes.Standard;
        }

        if (!PrProductDefinitionCodes.IsValidFormat(targetDef))
        {
            CopyPopupError = "Setup code must be 1–30 characters (A–Z, 0–9, hyphen, underscore).";
            return;
        }

        IsSubmitting = true;
        try
        {
            var resolved = await Lookups.ResolveItemAsync(targetProd);
            if (!resolved.Succeeded || resolved.Item is null)
            {
                CopyPopupError = $"Product '{targetProd}' was not found or is inactive.";
                return;
            }

            var existing = await ProductDefs.ListDefinitionsAsync(targetProd);
            if (existing.Succeeded && existing.Data is not null
                && existing.Data.Any(x => string.Equals(x.DefinitionCode, targetDef, StringComparison.OrdinalIgnoreCase)))
            {
                CopyPopupError = $"{targetProd} [{targetDef}] already exists. Choose a different setup code or open the existing setup.";
                return;
            }

            var srcProd = Uri.EscapeDataString(CopySourceRow.ProdCode);
            var srcDef = Uri.EscapeDataString(CopySourceRow.DefinitionCode);
            CopyPopupVisible = false;
            Navigation.NavigateTo(
                $"/planning/product-definitions-quick/new/{Uri.EscapeDataString(targetProd)}/{Uri.EscapeDataString(targetDef)}?copyFromProd={srcProd}&copyFromDef={srcDef}");
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected void OpenFilterPopup()
    {
        DraftProdCode = AppliedProdCode ?? string.Empty;
        DraftProdDesc = AppliedProdDesc ?? string.Empty;
        DraftComponentCode = AppliedComponentCode ?? string.Empty;
        DraftComponentDesc = AppliedComponentDesc ?? string.Empty;
        DraftWarehouse = AppliedWarehouse;
        DraftActiveKey = AppliedIsActive switch
        {
            true => "active",
            false => "inactive",
            _ => "all"
        };
        FilterPopupVisible = true;
    }

    protected async Task ApplyFiltersAsync()
    {
        CancelPendingSearch();
        AppliedProdCode = NullIfEmpty(DraftProdCode);
        AppliedProdDesc = NullIfEmpty(DraftProdDesc);
        AppliedComponentCode = NullIfEmpty(DraftComponentCode);
        AppliedComponentDesc = NullIfEmpty(DraftComponentDesc);
        AppliedWarehouse = NullIfEmpty(DraftWarehouse);
        AppliedIsActive = DraftActiveKey switch
        {
            "active" => true,
            "inactive" => false,
            _ => null
        };
        FilterPopupVisible = false;
        await ReloadGridAsync();
    }

    protected async Task ClearFiltersAsync()
    {
        CancelPendingSearch();
        DraftProdCode = DraftProdDesc = DraftComponentCode = DraftComponentDesc = string.Empty;
        DraftWarehouse = null;
        DraftActiveKey = "all";
        await ApplyFiltersAsync();
    }

    private void CancelPendingSearch()
    {
        Interlocked.Increment(ref _searchVersion);
        var timer = Interlocked.Exchange(ref _searchDebounce, null);
        timer?.Stop();
        timer?.Dispose();
    }

    protected async Task ApplySearchAsync()
    {
        CancelPendingSearch();
        SyncDataSourceFilters();
        await ReloadGridAsync();
    }

    protected Task OnSearchTextChanged(string text)
    {
        SearchText = text ?? string.Empty;
        CancelPendingSearch();
        _searchDebounce = new Timer(400) { AutoReset = false };
        var version = Volatile.Read(ref _searchVersion);
        _searchDebounce.Elapsed += async (_, _) =>
        {
            if (version != Volatile.Read(ref _searchVersion))
            {
                return;
            }

            await InvokeAsync(async () =>
            {
                if (_disposed || version != Volatile.Read(ref _searchVersion)) return;
                await ReloadGridAsync();
            });
        };
        _searchDebounce.Start();
        return Task.CompletedTask;
    }

    protected async Task ConfirmDeleteAsync()
    {
        IsSubmitting = true;
        try
        {
            var codes = _selectedRows.Select(x => new PrProductDefinitionKey
            {
                ProdCode = x.ProdCode,
                DefinitionCode = x.DefinitionCode
            }).ToList();
            var result = await ProductDefs.DeleteAsync(codes);
            if (!result.Succeeded)
            {
                ErrorMessage = result.Message ?? "Delete failed.";
                return;
            }

            StatusMessage = codes.Count == 1
                ? $"Deleted production setup {codes[0].ProdCode} [{codes[0].DefinitionCode}]."
                : $"Deleted {codes.Count} production setups.";
            ConfirmVisible = false;
            _selectedRows.Clear();
            await ReloadGridAsync();
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;

    private async Task ReloadGridAsync()
    {
        SyncDataSourceFilters();
        await RefreshCompactPreviewAsync();
        _grid?.Reload();
        await InvokeAsync(StateHasChanged);
    }

    private void SyncDataSourceFilters() =>
        DataSource.UpdateFilters(new PrProductDefListQuery
        {
            SearchText = NullIfEmpty(SearchText),
            ProdCode = AppliedProdCode,
            ProdDesc = AppliedProdDesc,
            ComponentCode = AppliedComponentCode,
            ComponentDesc = AppliedComponentDesc,
            Warehouse = AppliedWarehouse,
            IsActive = AppliedIsActive
        });

    private async Task<(IReadOnlyList<PrProductDefListRow> Rows, int TotalCount)> LoadPageAsync(
        PrProductDefListQuery query,
        CancellationToken cancellationToken)
    {
        var result = await ProductDefs.SearchAsync(query, cancellationToken);
        if (!result.Succeeded || result.Data is null)
        {
            await InvokeAsync(() =>
            {
                ErrorMessage = result.Message ?? "Unable to load production setups.";
                TotalCount = 0;
            });
            return ([], 0);
        }

        await InvokeAsync(() => TotalCount = result.Data.TotalCount);
        return (result.Data.Rows, result.Data.TotalCount);
    }

    private async Task RefreshCompactPreviewAsync()
    {
        var query = DataSource.CurrentQuery;
        query.Skip = 0;
        query.Take = 50;
        var result = await ProductDefs.SearchAsync(query);
        if (result.Succeeded && result.Data is not null)
        {
            CompactRows = result.Data.Rows.ToList();
            TotalCount = result.Data.TotalCount;
        }
        else
        {
            CompactRows = [];
        }
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public void Dispose()
    {
        _disposed = true;
        Interlocked.Increment(ref _searchVersion);
        var timer = Interlocked.Exchange(ref _searchDebounce, null);
        timer?.Stop();
        timer?.Dispose();
    }

    protected sealed record ActiveFilterOption(string Key, string Name);
}
