using System.Collections;
using System.Timers;
using DevExpress.Blazor;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.UI.Components.Common.DataGrid;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Timer = System.Timers.Timer;

namespace ErpWeb.UI.Purchase.Masters;

public partial class PoCjList : PageBase, IDisposable
{
    [Inject] private IPoCjService CjService { get; set; } = default!;
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;

    private DxGrid? _grid;
    private Timer? _searchDebounce;
    private bool _disposed;
    private readonly List<PoCjListRow> _selectedRows = [];
    private PendingBulkAction _pendingAction = PendingBulkAction.None;

    protected bool IsBootstrapping = true;
    protected bool IsSubmitting;
    protected bool FilterPopupVisible;
    protected bool ConfirmVisible;
    protected string? StatusMessage;
    protected string SearchText = string.Empty;
    protected int TotalCount;
    protected int ActiveCount;
    protected int ExpiringSoonCount;
    protected int LowQuotaCount;
    protected List<PoCjListRow> CompactRows { get; set; } = [];

    protected bool CanAdd;
    protected bool CanEdit;
    protected bool CanDelete;
    protected bool CanExport;

    protected string AppliedStatusFilter = "ACTIVE";
    protected string? AppliedScheduleCode;

    protected string DraftStatusFilter = "ACTIVE";
    protected string? DraftScheduleCode;

    protected PoCjGridDataSource DataSource { get; private set; } = default!;

    protected string TotalCountLabel => TotalCount == 1 ? "1 certificate" : $"{TotalCount:N0} certificates";

    protected bool HasActiveFilters =>
        !string.IsNullOrWhiteSpace(SearchText)
        || !string.Equals(AppliedStatusFilter, "ALL", StringComparison.OrdinalIgnoreCase)
        || !string.IsNullOrWhiteSpace(AppliedScheduleCode);

    protected string ConfirmMessage { get; set; } = string.Empty;
    protected string ConfirmButtonText { get; set; } = "Confirm";
    protected ButtonRenderStyle ConfirmButtonStyle { get; set; } = ButtonRenderStyle.Primary;

    protected IReadOnlyList<FilterOption> StatusFilterOptions { get; } =
    [
        new("ALL", "All certificates"),
        new("ACTIVE", "Active & valid"),
        new("EXPIRING", "Expiring within 30 days"),
        new("LOW_QUOTA", "Low / depleted quota (< 15%)"),
        new("EXPIRED", "Expired"),
        new("INACTIVE", "Inactive")
    ];

    protected List<GridColumnData> Columns { get; } =
    [
        new() { Caption = "Certificate / CJ No.", FieldName = nameof(PoCjListRow.CjNo), Width = "190px", VisibleIndex = 1 },
        new() { Caption = "Rel", FieldName = nameof(PoCjListRow.RelNo), Width = "65px", VisibleIndex = 2 },
        new() { Caption = "Schedule", FieldName = nameof(PoCjListRow.ScheduleCode), Width = "95px", VisibleIndex = 3 },
        new() { Caption = "Valid From", FieldName = nameof(PoCjListRow.CjDtFrom), DataType = "date", DisplayFormat = "dd/MM/yyyy", Width = "115px", VisibleIndex = 4 },
        new() { Caption = "Valid To", FieldName = nameof(PoCjListRow.CjDtTo), DataType = "date", DisplayFormat = "dd/MM/yyyy", Width = "115px", SortIndex = 0, VisibleIndex = 5 },
        new() { Caption = "Items", FieldName = nameof(PoCjListRow.ItemCount), DataType = "int", Width = "75px", VisibleIndex = 6 },
        new() { Caption = "Approved Qty", FieldName = nameof(PoCjListRow.CjOrderQty), DataType = "decimal", DisplayFormat = "n4", Width = "135px", VisibleIndex = 7 },
        new() { Caption = "Consumed Qty", FieldName = nameof(PoCjListRow.CjConsumedQty), DataType = "decimal", DisplayFormat = "n4", Width = "135px", VisibleIndex = 8 },
        new() { Caption = "Remaining Qty", FieldName = nameof(PoCjListRow.CjBalQty), DataType = "decimal", DisplayFormat = "n4", Width = "135px", VisibleIndex = 9 },
        new() { Caption = "Usage %", FieldName = nameof(PoCjListRow.UsagePct), DataType = "decimal", DisplayFormat = "n1", Width = "95px", VisibleIndex = 10 },
        new() { Caption = "State", FieldName = nameof(PoCjListRow.ExpiryState), Width = "115px", VisibleIndex = 11 },
        new() { Caption = "Active", FieldName = nameof(PoCjListRow.IsActive), DataType = "bool", Width = "80px", VisibleIndex = 12 },
        new() { Caption = "Remark", FieldName = nameof(PoCjListRow.Remark), Width = "220px", VisibleIndex = 13 },
        ..AuditColumns.For(startVisibleIndex: 14)
    ];

    protected List<ButtonInfo> Buttons { get; set; } = [];
    protected List<ButtonInfo> ActionButtons { get; set; } = [];

    protected override async Task OnPageInitializedAsync()
    {
        DataSource = new PoCjGridDataSource(SearchPageAsync);

        CanAdd = await AccessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Add);
        CanEdit = await AccessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Edit);
        CanDelete = await AccessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Delete);
        CanExport = await AccessRights.CanAsync(MenuCodes.PurchaseCj, PermissionCodes.Export);

        Buttons =
        [
            new() { Text = "NEW", IConClass = "fas fa-plus", Style = "primary", Enabled = CanAdd },
            new() { Text = "ACTIVATE", IConClass = "fa-solid fa-toggle-on", Style = "success", Enabled = CanEdit },
            new() { Text = "DEACTIVATE", IConClass = "fa-solid fa-toggle-off", Style = "warning", Enabled = CanEdit },
            new() { Text = "DELETE", IConClass = "far fa-trash-alt", Style = "danger", Enabled = CanDelete },
            new() { Text = "EXPORT", IConClass = "fa-solid fa-file-excel", Style = "primary", Enabled = CanExport }
        ];

        ActionButtons =
        [
            new() { Text = "VIEW", IConClass = "fa-regular fa-eye", Style = "primary", ToolTip = "View certificate" },
            new() { Text = "EDIT", IConClass = "far fa-edit", Style = "primary", ToolTip = "Edit certificate", Enabled = CanEdit }
        ];

        SyncDataSourceFilters();
        await RefreshCompactPreviewAsync();
        IsBootstrapping = false;
    }

    protected void OnGridInstance(DxGrid gridInstance) => _grid = gridInstance;

    protected void OnSelectionsEvent(List<PoCjListRow> list)
    {
        _selectedRows.Clear();
        _selectedRows.AddRange(list);
    }

    protected async Task OnButtonClick(SelectedButtonInfo<PoCjListRow> info)
    {
        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        switch (mode)
        {
            case "NEW":
                if (!CanAdd)
                {
                    ErrorMessage = "Not authorized.";
                    return;
                }

                Navigation.NavigateTo("/purchase/cj-certificates/new");
                break;
            case "ACTIVATE":
                await BeginBulkAsync(PendingBulkAction.Activate);
                break;
            case "DEACTIVATE":
                await BeginBulkAsync(PendingBulkAction.Deactivate);
                break;
            case "DELETE":
                await BeginBulkAsync(PendingBulkAction.Delete);
                break;
            case "EXPORT":
                OnExport();
                break;
            case "REFRESH":
                await ReloadGridAsync();
                break;
        }
    }

    protected Task OnActionClick(SelectedButtonInfo<PoCjListRow> info)
    {
        if (info.SelectedRow is null)
        {
            StatusMessage = "No certificate selected.";
            return Task.CompletedTask;
        }

        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        switch (mode)
        {
            case "VIEW":
                NavigateView(info.SelectedRow);
                break;
            case "EDIT":
                if (!CanEdit)
                {
                    ErrorMessage = "Not authorized.";
                    break;
                }

                NavigateEdit(info.SelectedRow);
                break;
        }

        return Task.CompletedTask;
    }

    protected void NavigateView(PoCjListRow row) =>
        Navigation.NavigateTo($"/purchase/cj-certificates/view/{row.RelNo}/{Uri.EscapeDataString(row.CjNo)}");

    protected void NavigateEdit(PoCjListRow row) =>
        Navigation.NavigateTo($"/purchase/cj-certificates/edit/{row.RelNo}/{Uri.EscapeDataString(row.CjNo)}");

    protected void OnSearchTextChanged(string? text)
    {
        SearchText = text ?? string.Empty;
        RestartDebounce();
    }

    protected async Task ApplySearchAsync()
    {
        StopDebounce();
        await ReloadGridAsync();
    }

    protected void OpenFilterPopup()
    {
        DraftStatusFilter = AppliedStatusFilter;
        DraftScheduleCode = AppliedScheduleCode;
        FilterPopupVisible = true;
    }

    protected async Task ClearFiltersAsync()
    {
        DraftStatusFilter = "ALL";
        DraftScheduleCode = null;
        AppliedStatusFilter = "ALL";
        AppliedScheduleCode = null;
        FilterPopupVisible = false;
        await ReloadGridAsync();
    }

    protected async Task ApplyFiltersAsync()
    {
        AppliedStatusFilter = string.IsNullOrWhiteSpace(DraftStatusFilter) ? "ALL" : DraftStatusFilter;
        AppliedScheduleCode = string.IsNullOrWhiteSpace(DraftScheduleCode) ? null : DraftScheduleCode;
        FilterPopupVisible = false;
        await ReloadGridAsync();
    }

    protected void DismissStatus() => StatusMessage = null;
    protected void DismissError() => ErrorMessage = null;

    private async Task BeginBulkAsync(PendingBulkAction action)
    {
        ErrorMessage = null;
        StatusMessage = null;

        if (action is PendingBulkAction.Activate or PendingBulkAction.Deactivate && !CanEdit)
        {
            ErrorMessage = "Not authorized.";
            return;
        }

        if (action == PendingBulkAction.Delete && !CanDelete)
        {
            ErrorMessage = "Not authorized.";
            return;
        }

        if (_selectedRows.Count == 0)
        {
            StatusMessage = "Select at least one certificate first.";
            return;
        }

        if (action == PendingBulkAction.Delete)
        {
            var check = await CjService.CanDeleteAsync(_selectedRows.Select(x => (x.CjNo, x.RelNo)).ToList());
            if (!check.CanDelete)
            {
                ErrorMessage = check.Message ?? "Selected certificate(s) cannot be deleted because Purchase Orders reference them.";
                return;
            }
        }

        _pendingAction = action;
        ConfirmButtonStyle = action == PendingBulkAction.Delete
            ? ButtonRenderStyle.Danger
            : ButtonRenderStyle.Primary;
        ConfirmButtonText = action switch
        {
            PendingBulkAction.Activate => "Activate",
            PendingBulkAction.Deactivate => "Deactivate",
            PendingBulkAction.Delete => "Delete",
            _ => "Confirm"
        };
        ConfirmMessage = action switch
        {
            PendingBulkAction.Activate => $"Activate {_selectedRows.Count} selected CJ5 / Schedule C certificate(s)?",
            PendingBulkAction.Deactivate => $"Deactivate {_selectedRows.Count} selected CJ5 / Schedule C certificate(s)? Existing Purchase Orders remain intact, while new POs cannot draw against inactive certificates.",
            PendingBulkAction.Delete => $"Permanently delete {_selectedRows.Count} unreferenced certificate(s)? This cannot be undone.",
            _ => "Confirm?"
        };
        ConfirmVisible = true;
    }

    protected async Task ConfirmBulkActionAsync()
    {
        if (IsSubmitting || _pendingAction == PendingBulkAction.None)
        {
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            var tokens = _selectedRows.Select(x => new PoCjKeyToken
            {
                CjNo = x.CjNo,
                RelNo = x.RelNo,
                RowVersion = x.RowVersion
            }).ToList();

            var result = _pendingAction switch
            {
                PendingBulkAction.Activate => await CjService.SetActiveAsync(tokens, isActive: true),
                PendingBulkAction.Deactivate => await CjService.SetActiveAsync(tokens, isActive: false),
                PendingBulkAction.Delete => await CjService.DeleteAsync(tokens),
                _ => PoCjOperationResult<bool>.Fail("No action selected.")
            };

            ConfirmVisible = false;
            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? "Unable to complete action.";
                return;
            }

            StatusMessage = _pendingAction switch
            {
                PendingBulkAction.Activate => $"Activated {tokens.Count} certificate(s).",
                PendingBulkAction.Deactivate => $"Deactivated {tokens.Count} certificate(s).",
                PendingBulkAction.Delete => $"Deleted {tokens.Count} certificate(s).",
                _ => "Completed."
            };
            _selectedRows.Clear();
            await ReloadGridAsync();
        }
        finally
        {
            IsSubmitting = false;
            _pendingAction = PendingBulkAction.None;
        }
    }

    private void OnExport()
    {
        if (!CanExport)
        {
            ErrorMessage = "Not authorized.";
            return;
        }

        var query = DataSource.CurrentQuery;
        var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            dict["searchText"] = query.SearchText;
        }

        if (!string.IsNullOrWhiteSpace(query.StatusFilter))
        {
            dict["statusFilter"] = query.StatusFilter;
        }

        if (!string.IsNullOrWhiteSpace(query.ScheduleCode))
        {
            dict["scheduleCode"] = query.ScheduleCode;
        }

        if (!string.IsNullOrWhiteSpace(query.SortField))
        {
            dict["sortField"] = query.SortField;
        }

        if (query.SortDescending)
        {
            dict["sortDescending"] = "true";
        }

        var url = QueryHelpers.AddQueryString("/purchase/cj-certificates/export", dict);
        Navigation.NavigateTo(url, forceLoad: true);
    }

    private async Task ReloadGridAsync()
    {
        SyncDataSourceFilters();
        await RefreshCompactPreviewAsync();
        _grid?.Reload();
        await InvokeAsync(StateHasChanged);
    }

    private void SyncDataSourceFilters()
    {
        DataSource.UpdateFilters(new PoCjSearchArgs
        {
            SearchText = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim(),
            StatusFilter = AppliedStatusFilter,
            ScheduleCode = AppliedScheduleCode
        });
    }

    private async Task RefreshCompactPreviewAsync()
    {
        var args = DataSource.CurrentQuery;
        args.Skip = 0;
        args.Take = 50;
        var result = await CjService.SearchPagedAsync(args);
        if (result.Succeeded && result.Value is not null)
        {
            CompactRows = result.Value.Rows.ToList();
            TotalCount = result.Value.TotalCount;
            ActiveCount = result.Value.ActiveCount;
            ExpiringSoonCount = result.Value.ExpiringSoonCount;
            LowQuotaCount = result.Value.LowQuotaCount;
        }
        else
        {
            CompactRows = [];
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                ErrorMessage = result.ErrorMessage;
            }
        }
    }

    private async Task<(IReadOnlyList<PoCjListRow> Rows, int TotalCount)> SearchPageAsync(
        PoCjSearchArgs args,
        CancellationToken cancellationToken)
    {
        var result = await CjService.SearchPagedAsync(args, cancellationToken);
        if (!result.Succeeded || result.Value is null)
        {
            await InvokeAsync(() =>
            {
                ErrorMessage = result.ErrorMessage ?? "Unable to load CJ5 certificates.";
                TotalCount = 0;
            });
            return ([], 0);
        }

        await InvokeAsync(() =>
        {
            TotalCount = result.Value.TotalCount;
            ActiveCount = result.Value.ActiveCount;
            ExpiringSoonCount = result.Value.ExpiringSoonCount;
            LowQuotaCount = result.Value.LowQuotaCount;
        });
        return (result.Value.Rows, result.Value.TotalCount);
    }

    private void RestartDebounce()
    {
        StopDebounce();
        _searchDebounce = new Timer(400) { AutoReset = false };
        _searchDebounce.Elapsed += async (_, _) =>
        {
            if (_disposed)
            {
                return;
            }

            await InvokeAsync(ReloadGridAsync);
        };
        _searchDebounce.Start();
    }

    private void StopDebounce()
    {
        var timer = _searchDebounce;
        _searchDebounce = null;
        timer?.Stop();
        timer?.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        StopDebounce();
    }

    protected sealed record FilterOption(string Key, string Name);

    private enum PendingBulkAction
    {
        None,
        Activate,
        Deactivate,
        Delete
    }
}

public sealed class PoCjGridDataSource : GridCustomDataSource
{
    private readonly Func<PoCjSearchArgs, CancellationToken, Task<(IReadOnlyList<PoCjListRow> Rows, int TotalCount)>> _loader;
    private PoCjSearchArgs _filters = new();

    public PoCjGridDataSource(
        Func<PoCjSearchArgs, CancellationToken, Task<(IReadOnlyList<PoCjListRow> Rows, int TotalCount)>> loader)
    {
        _loader = loader;
    }

    public PoCjSearchArgs CurrentQuery => Clone(_filters);

    public void UpdateFilters(PoCjSearchArgs query) =>
        _filters = Clone(query);

    public override async Task<int> GetItemCountAsync(
        GridCustomDataSourceCountOptions options,
        CancellationToken cancellationToken)
    {
        var query = Clone(_filters);
        query.Skip = 0;
        query.Take = 1;
        var (_, total) = await _loader(query, cancellationToken);
        return total;
    }

    public override async Task<IList> GetItemsAsync(
        GridCustomDataSourceItemsOptions options,
        CancellationToken cancellationToken)
    {
        var query = Clone(_filters);
        query.Skip = Math.Max(0, options.StartIndex);
        query.Take = Math.Clamp(options.Count <= 0 ? 20 : options.Count, 1, 100);

        if (options.SortInfo is { Count: > 0 })
        {
            var sort = options.SortInfo[0];
            query.SortField = sort.FieldName;
            query.SortDescending = sort.DescendingSortOrder;
        }

        var (rows, _) = await _loader(query, cancellationToken);
        return rows.ToList();
    }

    private static PoCjSearchArgs Clone(PoCjSearchArgs source) =>
        new()
        {
            SearchText = source.SearchText,
            StatusFilter = source.StatusFilter,
            ScheduleCode = source.ScheduleCode,
            SortField = source.SortField,
            SortDescending = source.SortDescending,
            Skip = source.Skip,
            Take = source.Take
        };
}
