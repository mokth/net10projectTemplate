using System.Text;
using DevExpress.Blazor;
using DevExpress.Export;
using ErpWeb.Core.Menus;
using ErpWeb.UI.Components.Reporting;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace ErpWeb.UI.Components.Common.DataGrid;

public class CommonDataGridExBase<T> : ComponentBase
{
    [Inject] protected IJSRuntime JSRuntime { get; set; } = default!;
    [Inject] protected IGridLayoutStorage LayoutStorage { get; set; } = default!;
    [Inject] protected IAccessRightService AccessRights { get; set; } = default!;
    [Inject] protected ILogger<CommonDataGridExBase<T>> Logger { get; set; } = default!;

    /// <summary>
    /// Optional menu code that enables the standardized RBAC-gated PRINT toolbar button
    /// alongside the grid's action buttons. Requires <see cref="PrintRequestSelector"/>.
    /// </summary>
    [Parameter] public string? PrintMenuCode { get; set; }

    /// <summary>
    /// Maps the currently selected row to a <see cref="ReportPrintRequest"/> for the Print Selection Dialog.
    /// </summary>
    [Parameter] public Func<T, ReportPrintRequest>? PrintRequestSelector { get; set; }

    /// <summary>
    /// Optional callback for print validation/empty-template messages. When unset, CommonDataGridEx
    /// displays a dismissible inline notification banner above the grid.
    /// </summary>
    [Parameter] public EventCallback<string> OnPrintNotification { get; set; }

    [Parameter] public string KeyName { get; set; } = "Id";
    [Parameter] public string? GridKey { get; set; }
    [Parameter] public string Title { get; set; } = "";
    [Parameter] public List<GridColumnData> Columns { get; set; } = new();
    [Parameter] public List<ButtonInfo> Buttons { get; set; } = new();
    [Parameter] public List<ButtonInfo> ActionButtons { get; set; } = new();
    [Parameter] public Func<T, ButtonInfo, bool>? ActionButtonEnabled { get; set; }
    [Parameter] public Func<T, ButtonInfo, string?>? ActionButtonTooltip { get; set; }
    [Parameter] public EventCallback<SelectedButtonInfo<T>> OnButtonEventHandle { get; set; }
    [Parameter] public EventCallback<SelectedButtonInfo<T>> OnActionEventHandle { get; set; }
    [Parameter] public EventCallback<SelectedColumnInfo> OnSelectedColumnHandle { get; set; }
    [Parameter] public EventCallback<T> OnSelectionEventHandle { get; set; }
    [Parameter] public EventCallback<List<T>> OnSelectionsEventHandle { get; set; }
    [Parameter] public EventCallback<DxGrid> OnGridInstance { get; set; }

    [Parameter] public Action<GridCustomizeCellDisplayTextEventArgs>? OnCustomizeCellDisplayTextHandle { get; set; }
    [Parameter] public Func<string, Task<IEnumerable<T>>>? LoadGridData { get; set; }
    [Parameter] public object? GridData { get; set; }
    /// <summary>
    /// When set, binds DxGrid.Data to this custom source (server paging) instead of GridData.
    /// </summary>
    [Parameter] public GridCustomDataSource? CustomDataSource { get; set; }
    /// <summary>When true, toolbar items show Text beside icons.</summary>
    [Parameter] public bool ShowToolbarText { get; set; }
    /// <summary>When false, EXPORT toolbar clicks raise OnButtonEventHandle instead of XLSX export.</summary>
    [Parameter] public bool UseBuiltInExport { get; set; } = true;
    [Parameter] public bool ShowResetLayoutButton { get; set; }

    [Parameter] public bool allowSelect { get; set; }
    [Parameter] public bool allowCustomizeCell { get; set; }
    [Parameter] public List<GridSummItemInfo>? GroupSummaryItems { get; set; }
    [Parameter] public bool ShowFilterRow { get; set; } = true;
    [Parameter] public bool ShowGroupPanel { get; set; } = true;
    [Parameter] public bool ShowColChoose { get; set; } = true;
    [Parameter] public bool ShowSearchBox { get; set; } = true;
    [Parameter] public bool ShowTotalSummary { get; set; }
    [Parameter] public bool PersistLayout { get; set; } = true;

    [Parameter] public GridSelectionMode GridSelectionMode { get; set; } = GridSelectionMode.Multiple;
    [Parameter] public GridGroupFooterDisplayMode GroupFooterDisplayMode { get; set; } = GridGroupFooterDisplayMode.Auto;

    public DxGrid? grid;

    public T? SelectedRow { get; set; }
    public object? SelectedDataItem { get; set; }
    protected List<T> SelectedRows { get; private set; } = [];
    protected ReportPrintDialog? PrintDialog { get; set; }
    protected bool CanPrint { get; private set; }
    protected string? PrintNoticeMessage { get; set; }
    protected bool ShowPrintButton =>
        !string.IsNullOrWhiteSpace(PrintMenuCode)
        && PrintRequestSelector is not null
        && CanPrint;
    private string? _checkedPrintMenuCode;
    protected bool PreRendered { get; set; }
    protected bool IsLoading { get; set; }
    protected GridSelectionMode SelectionMode { get; set; }

    protected object? BoundData => CustomDataSource is not null ? CustomDataSource : GridData;
    protected bool UsesCustomData => CustomDataSource is not null;
    protected bool EffectiveShowFilterRow => !UsesCustomData && ShowFilterRow;
    protected bool EffectiveShowGroupPanel => !UsesCustomData && ShowGroupPanel;
    protected bool EffectiveShowSearchBox => !UsesCustomData && ShowSearchBox;
    protected bool PageSizeSelectorAllRowsVisible => !UsesCustomData;

    private bool _gridInstanceFired;
    private string? LayoutKey =>
        !string.IsNullOrWhiteSpace(GridKey)
            ? GridKey
            : null;
    private string? VersionTwoLayoutKey =>
        LayoutKey is null ? null : GridLayoutPersistence.GetVersionTwoKey(LayoutKey);

    protected override void OnInitialized()
    {
        base.OnInitialized();
        SelectionMode = allowSelect ? GridSelectionMode.Multiple : GridSelectionMode.Single;
        if (!string.IsNullOrWhiteSpace(Title))
        {
            Title = Title.ToUpperInvariant();
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        await base.OnParametersSetAsync();

        if (string.IsNullOrWhiteSpace(PrintMenuCode) || PrintRequestSelector is null)
        {
            CanPrint = false;
            _checkedPrintMenuCode = null;
            return;
        }

        if (!string.Equals(_checkedPrintMenuCode, PrintMenuCode, StringComparison.OrdinalIgnoreCase))
        {
            _checkedPrintMenuCode = PrintMenuCode;
            CanPrint = await AccessRights.CanAccessAsync(PrintMenuCode)
                && await AccessRights.CanAsync(PrintMenuCode, PermissionCodes.Print);
        }
    }

    protected async Task OnPrintToolbarClickAsync()
    {
        PrintNoticeMessage = null;

        if (!ShowPrintButton || PrintRequestSelector is null)
        {
            return;
        }

        T? targetRow;
        if (SelectedRows.Count == 1)
        {
            targetRow = SelectedRows[0];
        }
        else if (SelectedRows.Count > 1)
        {
            await HandlePrintNotificationAsync("Please select a single record to print.");
            return;
        }
        else if (SelectedRow is not null)
        {
            targetRow = SelectedRow;
        }
        else
        {
            await HandlePrintNotificationAsync("Please select a record to print.");
            return;
        }

        if (PrintDialog is null)
        {
            await HandlePrintNotificationAsync("Print dialog is not ready. Please try again.");
            return;
        }

        var request = PrintRequestSelector(targetRow);
        await PrintDialog.OpenAsync(request);
    }

    protected async Task HandlePrintNotificationAsync(string message)
    {
        if (OnPrintNotification.HasDelegate)
        {
            await OnPrintNotification.InvokeAsync(message);
        }
        else
        {
            PrintNoticeMessage = message;
            await InvokeAsync(StateHasChanged);
        }
    }

    protected void DismissPrintNotice() => PrintNoticeMessage = null;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            PreRendered = true;
            await InvokeAsync(StateHasChanged);
            return;
        }

        if (_gridInstanceFired || grid is null || !OnGridInstance.HasDelegate)
        {
            return;
        }

        _gridInstanceFired = true;
        await OnGridInstance.InvokeAsync(grid);
    }

    public async Task<IEnumerable<T>> LoadDataAsync(CancellationToken token)
    {
        if (LoadGridData is null)
        {
            return Array.Empty<T>();
        }

        return await LoadGridData.Invoke("a");
    }

    public ButtonRenderStyle GetGridButtinRenderStyle(string? style)
    {
        return (style ?? string.Empty).ToLowerInvariant() switch
        {
            "danger" => ButtonRenderStyle.Danger,
            "info" => ButtonRenderStyle.Info,
            "warning" => ButtonRenderStyle.Warning,
            "success" => ButtonRenderStyle.Success,
            "dark" => ButtonRenderStyle.Dark,
            _ => ButtonRenderStyle.Primary
        };
    }

    public string GetGridActionColWidth()
    {
        var count = Math.Max(ActionButtons?.Count ?? 0, 1);
        return $"{count * 35}px";
    }

    public int GetGridActionColMinWidth() =>
        Math.Max(ActionButtons?.Count ?? 0, 1) * 35;

    protected static string? GetEffectiveWidth(GridColumnData column) =>
        GridColumnSizing.GetEffectiveWidth(column);

    protected static int GetEffectiveMinWidth(GridColumnData column) => 20;
        //GridColumnSizing.GetEffectiveMinWidth(column);

    public async Task OnRefreshClick()
    {
        if (!OnButtonEventHandle.HasDelegate)
        {
            return;
        }

        await OnButtonEventHandle.InvokeAsync(new SelectedButtonInfo<T>
        {
            SelectedButton = new ButtonInfo { Text = "REFRESH" },
            SelectedRow = SelectedRow
        });
    }

    public async Task OnButtonClick(ButtonInfo btn)
    {
        if (string.Equals(btn.Text, "EXPORT", StringComparison.OrdinalIgnoreCase) && UseBuiltInExport)
        {
            if (IsLoading)
            {
                return;
            }

            IsLoading = true;
            await InvokeAsync(StateHasChanged);

            try
            {
                await ExportReport();
            }
            finally
            {
                IsLoading = false;
                await InvokeAsync(StateHasChanged);
            }

            return;
        }

        if (string.Equals(btn.Text, "RESET LAYOUT", StringComparison.OrdinalIgnoreCase))
        {
            await ResetLayoutAsync();
            return;
        }

        if (!OnButtonEventHandle.HasDelegate)
        {
            return;
        }

        await OnButtonEventHandle.InvokeAsync(new SelectedButtonInfo<T>
        {
            SelectedButton = btn,
            SelectedRow = SelectedRow
        });
    }

    public async Task ResetLayoutAsync()
    {
        if (!string.IsNullOrWhiteSpace(LayoutKey))
        {
            await LayoutStorage.ClearAsync(LayoutKey);
        }

        if (!string.IsNullOrWhiteSpace(VersionTwoLayoutKey))
        {
            await LayoutStorage.ClearAsync(VersionTwoLayoutKey);
        }

        // Remount so LayoutAutoLoading applies defaults (storage cleared).
        _gridInstanceFired = false;
        PreRendered = false;
        await InvokeAsync(StateHasChanged);
        PreRendered = true;
        await InvokeAsync(StateHasChanged);
    }

    protected bool IsRowActionEnabled(object? dataItem, ButtonInfo btn)
    {
        if (!btn.Enabled)
        {
            return false;
        }

        if (ActionButtonEnabled is null || dataItem is null)
        {
            return true;
        }

        var row = UnwrapRow(dataItem);
        return row is null || ActionButtonEnabled(row, btn);
    }

    protected string GetRowActionTooltip(object? dataItem, ButtonInfo btn)
    {
        if (ActionButtonTooltip is not null && dataItem is not null)
        {
            var row = UnwrapRow(dataItem);
            if (row is not null)
            {
                var custom = ActionButtonTooltip(row, btn);
                if (!string.IsNullOrWhiteSpace(custom))
                {
                    return custom;
                }
            }
        }

        return btn.ToolTip ?? btn.Text;
    }

    public async Task OnEditClick(GridCommandColumnCellDisplayTemplateContext context, ButtonInfo btn)
    {
        if (context?.DataItem is null)
        {
            Logger.LogWarning("No row selected for grid action {Action}", btn.Text);
            return;
        }

        var row = UnwrapRow(context.DataItem);
        if (row is null)
        {
            return;
        }

        SelectedRow = row;
        SelectedDataItem = row;

        if (!OnActionEventHandle.HasDelegate)
        {
            return;
        }

        await OnActionEventHandle.InvokeAsync(new SelectedButtonInfo<T>
        {
            SelectedButton = btn,
            SelectedRow = row
        });
    }

    protected async Task OnSelectionChanged(object selected)
    {
        SelectedDataItem = selected;
        var row = UnwrapRow(selected);
        if (row is null)
        {
            return;
        }

        SelectedRow = row;
        if (OnSelectionEventHandle.HasDelegate)
        {
            await OnSelectionEventHandle.InvokeAsync(row);
        }
    }

    protected async Task OnSelectedDataItemsChanged(IReadOnlyList<object> newSelection)
    {
        var list = newSelection
            .Select(UnwrapRow)
            .Where(row => row is not null)
            .Cast<T>()
            .ToList();

        SelectedRows = list;
        SelectedRow = list.Count == 1 ? list[0] : default;

        if (OnSelectionsEventHandle.HasDelegate)
        {
            await OnSelectionsEventHandle.InvokeAsync(list);
        }
    }

    protected Task OnEditModelSaving(GridEditModelSavingEventArgs e)
    {
        Logger.LogDebug("OnEditModelSaving");
        return Task.CompletedTask;
    }

    private async Task ExportReport()
    {
        if (grid is null)
        {
            return;
        }

        var xlsFilename = $"{typeof(T).Name}_{DateTime.Now:yyMMddHHmmss}.xlsx";
        await grid.ExportToXlsxAsync(xlsFilename, new GridXlExportOptions
        {
            CustomizeCell = OnCustomizeCell
        });
    }

    private static void OnCustomizeCell(GridExportCustomizeCellEventArgs args)
    {
        if (args.ColumnFieldName == "ContactName" && args.AreaType == SheetAreaType.DataArea)
        {
            args.Formatting.Font = new XlCellFont { Italic = true };
        }

        args.Handled = true;
    }

    protected void OnColChoose()
    {
        grid?.ShowColumnChooser();
    }

    protected async Task OnItemLinkClick(GridDataColumnCellDisplayTemplateContext context, string fieldName)
    {
        if (!OnSelectedColumnHandle.HasDelegate || context.DataItem is null)
        {
            return;
        }

        var dataItem = UnwrapDataItem(context.DataItem) ?? context.DataItem;
        var info = new SelectedColumnInfo
        {
            Fieldname = fieldName,
            Value = context.Value?.ToString(),
            FileGuid = TryGetStringProperty(dataItem, "FileGuid"),
            Context = dataItem
        };

        await OnSelectedColumnHandle.InvokeAsync(info);
    }

    protected IEnumerable<KeyValuePair<string, object>> GetLinkAttributes(
        GridDataColumnCellDisplayTemplateContext context,
        string fieldName)
    {
        var callback = EventCallback.Factory.Create(this, () => OnItemLinkClick(context, fieldName));
        yield return new KeyValuePair<string, object>("ontouchstart", callback);
        yield return new KeyValuePair<string, object>("onmouseover", callback);
    }

    protected IEnumerable<KeyValuePair<string, object>> GetLinkAttributes2(
        GridDataColumnCellDisplayTemplateContext context,
        string fieldName)
    {
        var callback = EventCallback.Factory.Create(this, () => OnItemLinkClick(context, fieldName));
        yield return new KeyValuePair<string, object>("onmousedown", callback);
    }

    protected string GetIConClss(GridDataColumnCellDisplayTemplateContext context, string fieldName, string val)
    {
        _ = context;
        if (fieldName.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            return val.ToLowerInvariant() switch
            {
                "approved" => "fa-regular fa-circle-check text-success",
                "rejected" => "fa-solid fa-ban text-danger",
                "pending" => "fa-regular fa-clock text-warning",
                "cancelled" => "fa-solid fa-circle-xmark text-secondary",
                _ => string.Empty
            };
        }

        if (fieldName.Equals("leavetypeid", StringComparison.OrdinalIgnoreCase) && val.Contains("(EL)", StringComparison.OrdinalIgnoreCase))
        {
            return "fa-solid fa-flag text-danger";
        }

        return string.Empty;
    }

    public string Base64Encode(string plainText) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText));

    protected async Task Grid_LayoutAutoLoading(GridPersistentLayoutEventArgs e)
    {
        if (!PersistLayout ||
            string.IsNullOrWhiteSpace(LayoutKey) ||
            string.IsNullOrWhiteSpace(VersionTwoLayoutKey))
        {
            return;
        }

        try
        {
            var hasActions = ActionButtons.Count > 0;
            var hasSelection = allowSelect;

            var activeLayout = await LayoutStorage.LoadAsync(VersionTwoLayoutKey);
            if (activeLayout is not null)
            {
                var normalized = GridLayoutPersistence.NormalizeLeftActionColumns(
                    activeLayout,
                    hasActions,
                    hasSelection);
                if (normalized is not null)
                {
                    e.Layout = normalized;
                }
                else
                {
                    Logger.LogWarning(
                        "Skipped restoring grid layout for {LayoutKey}: optional Command/Selection schema could not be reconciled.",
                        LayoutKey);
                }

                return;
            }

            var legacyLayout = await LayoutStorage.LoadAsync(LayoutKey);
            if (legacyLayout is not null)
            {
                var migratedLayout = GridLayoutPersistence.StripFilterCriteria(
                    GridLayoutPersistence.StripColumnWidths(legacyLayout));
                var normalized = GridLayoutPersistence.NormalizeLeftActionColumns(
                    migratedLayout,
                    hasActions,
                    hasSelection);
                if (normalized is null)
                {
                    Logger.LogWarning(
                        "Skipped migrating grid layout for {LayoutKey}: optional Command/Selection schema could not be reconciled.",
                        LayoutKey);
                    return;
                }

                e.Layout = normalized;

                // Migrate once so future loads preserve user-resized widths.
                await LayoutStorage.SaveAsync(VersionTwoLayoutKey, normalized);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to load grid layout for {LayoutKey}", LayoutKey);
        }
    }

    protected async Task Grid_LayoutAutoSaving(GridPersistentLayoutEventArgs e)
    {
        if (!PersistLayout ||
            string.IsNullOrWhiteSpace(VersionTwoLayoutKey) ||
            e.Layout is null)
        {
            return;
        }

        try
        {
            var layout = GridLayoutPersistence.StripFilterCriteria(e.Layout);
            await LayoutStorage.SaveAsync(VersionTwoLayoutKey, layout);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to save grid layout for {LayoutKey}", LayoutKey);
        }
    }

    private static T? UnwrapRow(object? dataItem)
    {
        var unwrapped = UnwrapDataItem(dataItem);
        return unwrapped is T row ? row : default;
    }

    private static object? UnwrapDataItem(object? dataItem)
    {
        if (dataItem is null)
        {
            return null;
        }

        if (dataItem is DevExpress.Data.Async.Helpers.ReadonlyThreadSafeProxyForObjectFromAnotherThread proxy)
        {
            return proxy.OriginalRow;
        }

        return dataItem;
    }

    private static string? TryGetStringProperty(object dataItem, string propertyName)
    {
        var property = dataItem.GetType().GetProperty(propertyName);
        return property?.GetValue(dataItem)?.ToString();
    }

}
