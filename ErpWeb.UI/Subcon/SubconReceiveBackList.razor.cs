using System.Timers;
using ErpWeb.Core.Subcon;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Security;
using ErpWeb.UI.Components.Common.DataGrid;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;
using Timer = System.Timers.Timer;

namespace ErpWeb.UI.Subcon;

public partial class SubconReceiveBackList : PageBase, IDisposable
{
    [Parameter] public bool ReturnMaterial { get; set; }
    [Inject] private IAccessRightService AccessRights { get; set; } = default!;
    protected bool CanAdd;
    protected bool CanEdit;
    protected string Title => ReturnMaterial ? "Return Materials" : "Receive Goods";
    protected string ListRoute => ReturnMaterial ? "/subcon/return-materials" : "/subcon/receive-back";
    protected string GridKey => ReturnMaterial ? "subcon-return-materials-list" : "subcon-receive-back-list";
    [Inject] private ISubconApplicationService Subcon { get; set; } = default!;

    private Timer? _searchDebounce;

    protected CommonDataGridEx<SubconListRow>? Grid;
    protected bool IsBootstrapping = true;
    protected int TotalCount;
    protected string SearchText = string.Empty;
    protected bool FilterPopupVisible;
    protected string? StatusFilter;
    protected DateTime? DateFromFilter;
    protected DateTime? DateToFilter;
    protected string? DraftStatusFilter;
    protected DateTime? DraftDateFrom;
    protected DateTime? DraftDateTo;
    protected string[] StatusFilterOptions { get; } = [SubconStatuses.New, SubconStatuses.Posted, SubconStatuses.Cancelled];
    protected bool HasActiveFilters =>
        !string.IsNullOrWhiteSpace(StatusFilter)
        || DateFromFilter.HasValue
        || DateToFilter.HasValue;
    protected IReadOnlyList<SubconListRow> CompactRows { get; private set; } = [];
    protected SubconWorkbenchGridDataSource DataSource { get; private set; } = default!;
    protected string TotalCountLabel => TotalCount == 1 ? "1 document" : $"{TotalCount:N0} documents";

    protected List<GridColumnData> Columns { get; } =
    [
        new() { Caption = "Document", FieldName = nameof(SubconListRow.DocNo), SortIndex = 0, VisibleIndex = 1, Size = GridColumnSize.DocumentNo },
        new() { Caption = "Date", FieldName = nameof(SubconListRow.TrxDate), DataType = "date", DisplayFormat = "dd/MM/yyyy", VisibleIndex = 2, Size = GridColumnSize.Date },
        new() { Caption = "Supplier", FieldName = nameof(SubconListRow.SupplierName), VisibleIndex = 3, Size = GridColumnSize.Name },
        new() { Caption = "Lines", FieldName = nameof(SubconListRow.LineCount), VisibleIndex = 4, Size = GridColumnSize.Tiny },
        new() { Caption = "Status", FieldName = nameof(SubconListRow.Status), VisibleIndex = 5, Size = GridColumnSize.Status }
    ];

    protected List<ButtonInfo> Buttons { get; } = [];
    protected List<ButtonInfo> ActionButtons { get; } =
    [
        new() { Text = "View", IConClass = "fa-regular fa-eye", Style = "primary", ToolTip = "View document" }
    ];

    protected override async Task OnPageInitializedAsync()
    {
        if (!ReturnMaterial) Columns.Add(new() { Caption = "Purpose", FieldName = nameof(SubconListRow.ReceiptPurposeLabel), VisibleIndex = 6, Size = GridColumnSize.Name });
        DataSource = new SubconWorkbenchGridDataSource(SearchAsync);
        CanAdd = await AccessRights.CanAsync(MenuCodes.SubconReceiveBack, PermissionCodes.Add);
        CanEdit = await AccessRights.CanAsync(MenuCodes.SubconReceiveBack, PermissionCodes.Edit);
        if (CanEdit) ActionButtons.Add(new() { Text = "Edit", IConClass = "far fa-edit", Style = "primary", ToolTip = "Edit draft" });
        var page = await Subcon.SearchAsync(WithCategory(new SubconListQuery { Take = 20 }));
        ErrorMessage = page.Succeeded ? null : page.ErrorMessage;

        TotalCount = page.ListPage?.TotalCount ?? 0;
        CompactRows = page.ListPage?.Rows ?? [];
        IsBootstrapping = false;
    }

    protected void OnSearchTextChanged(string value)
    {
        SearchText = value;
        _searchDebounce?.Dispose();
        _searchDebounce = new Timer(300) { AutoReset = false };
        _searchDebounce.Elapsed += async (_, _) => await InvokeAsync(ApplySearchAsync);
        _searchDebounce.Start();
    }

    protected async Task ApplySearchAsync()
    {
        _searchDebounce?.Stop();
        var page = await Subcon.SearchAsync(WithCategory(new SubconListQuery
        {
            SearchText = SearchText,
            Status = StatusFilter,
            DateFrom = DateFromFilter,
            DateTo = DateToFilter,
            Take = 20
        }));
        ErrorMessage = page.Succeeded ? null : page.ErrorMessage;

        TotalCount = page.ListPage?.TotalCount ?? 0;
        CompactRows = page.ListPage?.Rows ?? [];
        if (Grid is not null)
        {
            await Grid.OnRefreshClick();
        }

        StateHasChanged();
    }

    protected void OpenFilterPopup()
    {
        DraftStatusFilter = StatusFilter;
        DraftDateFrom = DateFromFilter;
        DraftDateTo = DateToFilter;
        FilterPopupVisible = true;
    }

    protected async Task ClearFiltersAsync()
    {
        DraftStatusFilter = null;
        DraftDateFrom = null;
        DraftDateTo = null;
        StatusFilter = null;
        DateFromFilter = null;
        DateToFilter = null;
        FilterPopupVisible = false;
        await ApplySearchAsync();
    }

    protected async Task ApplyFiltersAsync()
    {
        StatusFilter = DraftStatusFilter;
        DateFromFilter = DraftDateFrom?.Date;
        DateToFilter = DraftDateTo?.Date;
        FilterPopupVisible = false;
        await ApplySearchAsync();
    }

    protected Task OnActionClick(SelectedButtonInfo<SubconListRow> info)
    {
        if (info.SelectedRow is not null)
        {
            if (info.SelectedButton.Text == "Edit" && CanEdit && SubconStatuses.CanEdit(info.SelectedRow.Status))
                Navigation.NavigateTo($"{ListRoute}/edit/{Uri.EscapeDataString(info.SelectedRow.DocNo)}");
            else NavigateView(info.SelectedRow.DocNo);
        }

        return Task.CompletedTask;
    }

    protected bool RowActionEnabled(SubconListRow row, ButtonInfo button) => button.Text != "Edit" || (CanEdit && SubconStatuses.CanEdit(row.Status) && row.DocumentRevision == 0);

    protected void NavigateView(string docNo) =>
        Navigation.NavigateTo($"{ListRoute}/view/{Uri.EscapeDataString(docNo)}");

    private async Task<(IReadOnlyList<SubconListRow> Rows, int TotalCount)> SearchAsync(
        SubconListQuery query, CancellationToken cancellationToken)
    {
        var result = await Subcon.SearchAsync(WithCategory(query with
        {
            SearchText = SearchText,
            Status = StatusFilter,
            DateFrom = DateFromFilter,
            DateTo = DateToFilter,
        }), cancellationToken);
        if (!result.Succeeded) ErrorMessage = result.ErrorMessage ?? "Unable to load documents.";
        TotalCount = result.ListPage?.TotalCount ?? 0;
        if (query.Skip == 0 && result.ListPage is not null)
        {
            CompactRows = result.ListPage.Rows;
        }

        return result.ListPage is null ? ([], 0) : (result.ListPage.Rows, result.ListPage.TotalCount);
    }

    private SubconListQuery WithCategory(SubconListQuery query) => query with { Kind = SubconListKinds.Receipt, ReceiptPurpose = ReturnMaterial ? SubconReceiptPurposes.ReturnMaterial : SubconReceiptPurposes.Goods };

    public void Dispose() => _searchDebounce?.Dispose();
}
