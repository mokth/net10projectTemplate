using System.Collections;
using DevExpress.Blazor;
using ErpWeb.Core.Subcon;
using ErpWeb.Core.Services;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Security;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Subcon;

public partial class SubconWorkbench : PageBase, IDisposable
{
    [Inject] private ISubconApplicationService Subcon { get; set; } = default!;
    [Inject] private ICurrentDateService Clock { get; set; } = default!;
    [Inject] private IAccessRightService Access { get; set; } = default!;
    private CancellationTokenSource? _load;
    private const int PageSize = 20;
    protected string SearchText = "";
    protected string View = "Outstanding";
    protected string[] Views { get; } = ["Outstanding", "Overdue", "Due Today", "No Due Date", "Exceptions", "History"];
    protected int Skip;
    protected bool Loading;
    protected bool CanReceive;
    protected bool CanViewDispatch;
    protected SubconOutstandingPage Page = new();
    protected IReadOnlyList<SubconCustodyReconciliationRow> Reconciliation = [];
    protected string? ReconciliationError;
    protected bool ShowReconciliation;
    protected override async Task OnPageInitializedAsync()
    {
        CanReceive = await Access.CanAsync(MenuCodes.SubconReceiveBack, PermissionCodes.Access)
            && await Access.CanAsync(MenuCodes.SubconReceiveBack, PermissionCodes.Add);
        CanViewDispatch = await Access.CanAsync(MenuCodes.SubconSendOut, PermissionCodes.Access);
        await ReloadAsync();
    }
    protected async Task ChangeView(string value)
    {
        View = value;
        Skip = 0;
        await ReloadAsync();
    }
    protected async Task SearchAsync()
    {
        Skip = 0;
        await ReloadAsync();
    }
    protected async Task MovePageAsync(int offset)
    {
        Skip = Math.Max(0, Skip + offset);
        await ReloadAsync();
    }
    protected async Task ReloadAsync()
    {
        _load?.Cancel();
        _load?.Dispose();
        var load = _load = new CancellationTokenSource();
        Loading = true;
        ErrorMessage = null;
        try
        {
            var result = await Subcon.SearchOutstandingAsync(new()
            {
                SearchText = SearchText, View = View, Today = Clock.Today, Skip = Skip, Take = PageSize
            }, load.Token);
            if (load.IsCancellationRequested) return;
            if (!result.Succeeded || result.Outstanding is null)
            {
                ErrorMessage = result.ErrorMessage ?? "Unable to load outstanding quantities.";
                Page = new();
                return;
            }
            Page = result.Outstanding;
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) {}
        catch (Exception)
        {
            if (!load.IsCancellationRequested)
            {
                Page = new();
                ErrorMessage = "Unable to load outstanding quantities. Retry Search.";
            }
        }
        finally
        {
            if (ReferenceEquals(_load, load)) Loading = false;
        }
    }
    protected async Task OpenReconciliationAsync()
    {
        ShowReconciliation = true;
        ReconciliationError = null;
        var result = await Subcon.GetCustodyReconciliationAsync();
        if (!result.Succeeded) ReconciliationError = result.ErrorMessage;
        Reconciliation = result.Reconciliation ?? [];
    }
    protected string DueLabel(SubconOutstandingRow row) => row.DueDate is null ? "No due date" :
        row.DueDate.Value.Date < Clock.Today.Date ? $"{(Clock.Today.Date - row.DueDate.Value.Date).Days} days late" :
        row.DueDate.Value.Date == Clock.Today.Date ? "Due today" : row.DueDate.Value.ToString("dd/MM/yyyy");
    protected void Receive(SubconOutstandingRow row) =>
        Navigation.NavigateTo($"/subcon/receive-back/new?dispatch={Uri.EscapeDataString(row.DispatchDocNo)}&line={row.LineNo}");
    protected void OpenDispatch(SubconOutstandingRow row) =>
        Navigation.NavigateTo($"/subcon/send-out/view/{Uri.EscapeDataString(row.DispatchDocNo)}");
    public void Dispose() { _load?.Cancel(); _load?.Dispose(); }
}

public sealed class SubconWorkbenchGridDataSource : GridCustomDataSource
{
    private readonly Func<SubconListQuery, CancellationToken, Task<(IReadOnlyList<SubconListRow> Rows, int TotalCount)>> _loader;
    private SubconListQuery _filters = new();

    public SubconWorkbenchGridDataSource(
        Func<SubconListQuery, CancellationToken, Task<(IReadOnlyList<SubconListRow> Rows, int TotalCount)>> loader)
    {
        _loader = loader;
    }

    public override async Task<int> GetItemCountAsync(GridCustomDataSourceCountOptions options, CancellationToken cancellationToken)
    {
        var (_, total) = await _loader(_filters with { Skip = 0, Take = 1 }, cancellationToken);
        return total;
    }

    public override async Task<IList> GetItemsAsync(GridCustomDataSourceItemsOptions options, CancellationToken cancellationToken)
    {
        var (rows, _) = await _loader(_filters with
        {
            Skip = Math.Max(0, options.StartIndex),
            Take = Math.Clamp(options.Count <= 0 ? 20 : options.Count, 1, 100)
        }, cancellationToken);
        return rows.ToList();
    }
}
