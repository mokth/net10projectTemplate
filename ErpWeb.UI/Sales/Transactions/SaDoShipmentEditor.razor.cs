using ErpWeb.Core.Sales;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.UI.Components.Pages;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Sales.Transactions;

public partial class SaDoShipmentEditor : ComponentBase
{
    [Parameter] public string DoNo { get; set; } = string.Empty;
    [Parameter] public int SoLineNo { get; set; }
    [Parameter] public byte[]? RowVersion { get; set; }
    [Parameter] public bool Enabled { get; set; } = true;
    [Parameter] public EventCallback OnCancelled { get; set; }
    [Parameter] public EventCallback<SaDoDocument> OnApplied { get; set; }
    [Parameter] public EventCallback<(string Message, SaDoDocument? Document)> OnApplyFailed { get; set; }

    [Parameter] public EventCallback OnAccessDenied { get; set; }
    [CascadingParameter] public CommercialPageAccess? CommercialAccess { get; set; }

    [Inject] private ISaDoService DoService { get; set; } = default!;

    protected string? ErrorMessage;
    protected bool IsLoading;
    protected bool IsSubmitting;
    protected bool AccessDenied;
    protected decimal AllocatedSum => _rows.Sum(x => x.IssueQty);
    private string? _loadedDoNo;
    private int _soLineNo;
    private decimal _requestedStdQty;
    private readonly List<EditorRow> _rows = [];

    protected override async Task OnParametersSetAsync()
    {
        if (!await CheckAccessAsync()) return;
        if (DoNo == _loadedDoNo && SoLineNo == _soLineNo && _rows.Count > 0)
        {
            return;
        }

        _loadedDoNo = DoNo;
        _soLineNo = SoLineNo;
        await LoadSnapshotAsync();
    }

    private async Task LoadSnapshotAsync()
    {
        IsLoading = true;
        ErrorMessage = null;
        _rows.Clear();
        try
        {
            if (!await CheckAccessAsync()) return;
            var docNo = DoNo;
            var lineNo = SoLineNo;
            var result = await DoService.GetShipmentEditAsync(docNo, lineNo);
            if (!await CheckAccessAsync() || docNo != DoNo || lineNo != SoLineNo) return;
            if (!result.Succeeded || result.Document is null)
            {
                ErrorMessage = result.ErrorMessage ?? "Unable to load shipment edit snapshot.";
                return;
            }

            var line = result.Document.Lines.FirstOrDefault(x => x.Line == SoLineNo);
            _requestedStdQty = line?.StdQty ?? 0m;
            foreach (var lot in result.Document.Shipment.Where(x => x.Line == SoLineNo))
            {
                _rows.Add(new EditorRow
                {
                    Key = lot.FromBalLocId ?? 0,
                    FromBalLocId = lot.FromBalLocId ?? 0,
                    FrLotNo = lot.FrLotNo,
                    FrLocation = lot.FrLocation,
                    Available = lot.CurrentAvailableQty,
                    IssueQty = lot.FrStdQty,
                    FailReason = lot.FailReason
                });
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void OnIssueChanged(EditorRow row, decimal value)
    {
        row.IssueQty = value;
    }

    private async Task OnApplyAsync()
    {
        if (IsSubmitting || !Enabled)
        {
            return;
        }

        IsSubmitting = true;
        ErrorMessage = null;
        try
        {
            var lots = _rows
                .Where(x => x.FromBalLocId > 0 && x.IssueQty > 0m)
                .Select(x => new SaDoShipmentLotRequest
                {
                    FromBalLocId = x.FromBalLocId,
                    IssueQty = x.IssueQty
                })
                .ToList();

            if (!await CheckAccessAsync() || DoNo != _loadedDoNo || SoLineNo != _soLineNo) return;
            var docNo = DoNo;
            var lineNo = SoLineNo;
            var result = await DoService.ReplaceShipmentLineAsync(docNo, lineNo, lots, RowVersion);
            if (!await CheckAccessAsync() || docNo != DoNo || lineNo != SoLineNo) return;
            if (result.Succeeded && result.Document is not null)
            {
                await OnApplied.InvokeAsync(result.Document);
                return;
            }

            // Preserve unsaved input; merge fail reasons / available from server.
            if (result.Document?.Shipment is { Count: > 0 })
            {
                foreach (var fail in result.Document.Shipment.Where(x => x.Line == SoLineNo))
                {
                    var row = _rows.FirstOrDefault(x => x.FromBalLocId == fail.FromBalLocId);
                    if (row is null)
                    {
                        continue;
                    }

                    row.Available = fail.CurrentAvailableQty;
                    row.FailReason = fail.FailReason;
                    // Keep row.IssueQty as submitted — do not overwrite with server FrStdQty.
                }
            }

            ErrorMessage = result.ErrorMessage ?? "Shipment apply failed.";
            await OnApplyFailed.InvokeAsync((ErrorMessage, result.Document));
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private Task OnCancel() => OnCancelled.InvokeAsync();

    private async Task<bool> CheckAccessAsync()
    {
        if (!AccessDenied && CommercialAccess is { Initial.MenuCode: ExtensionPageRoute.SalesDeliveryOrderMenu,
                Initial.ScreenKind: ExtensionPageRoute.EntryScreenKind } access && await access.CheckAsync()) return true;
        AccessDenied = true;
        _rows.Clear();
        _requestedStdQty = 0;
        ErrorMessage = "Access changed. Reopen this page to continue.";
        await OnAccessDenied.InvokeAsync();
        return false;
    }

    private sealed class EditorRow
    {
        public int Key { get; set; }
        public int FromBalLocId { get; set; }
        public string? FrLotNo { get; set; }
        public string? FrLocation { get; set; }
        public decimal? Available { get; set; }
        public decimal IssueQty { get; set; }
        public string? FailReason { get; set; }
    }
}
