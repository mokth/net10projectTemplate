using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.UI.Components.Common.DataGrid;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Purchase.Inquiry;

/// <summary>Purchase Price History — POSTED INV lines with MYR / Base-UOM normalization, optional linked CN netting, and multi-supplier trend chart.</summary>
public partial class PoPriceHistoryInquiry : PoInquiryPageBase
{
    [SupplyParameterFromQuery(Name = "itemCode")] public string? InitialItemCode { get; set; }
    [SupplyParameterFromQuery(Name = "suppCode")] public string? InitialSuppCode { get; set; }

    protected PoInquiryGridDataSource<PoPurchasePriceHistoryRow> DataSource { get; private set; } = default!;
    protected PoPurchasePriceHistorySummary Summary { get; private set; } = new();
    protected IReadOnlyList<PoPurchasePriceTrendPoint> TrendPoints { get; private set; } = [];
    protected IReadOnlyList<string> TrendSupplierSeries { get; private set; } = [];
    protected bool SummaryLoading { get; private set; }
    protected bool TrendLoading { get; private set; }
    protected bool NetCreditNotes { get; set; }
    protected bool ShowChart { get; set; } = true;

    protected string TrendStdUom =>
        Summary.NormalizedStdUom
        ?? TrendPoints.Select(x => x.StdUom).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u))
        ?? "Base UOM";

    protected List<ButtonInfo> Buttons =>
    [
        new() { Text = "EXPORT", IConClass = "fa-solid fa-file-csv", Style = "primary" }
    ];

    protected List<ButtonInfo> ActionButtons =>
    [
        new() { Text = "OPEN INV", IConClass = "fa-solid fa-file-invoice", ToolTip = "Open purchase invoice" },
        new() { Text = "OPEN PO", IConClass = "fa-solid fa-up-right-from-square", ToolTip = "Open purchase order" }
    ];

    protected List<GridColumnData> Columns =>
    [
        new() { Caption = "Date", FieldName = nameof(PoPurchasePriceHistoryRow.DocDate), DataType = "date", DisplayFormat = "dd/MM/yyyy", Size = GridColumnSize.Date, SortIndex = 0, SortOrder = DevExpress.Blazor.GridColumnSortOrder.Descending, VisibleIndex = 1 },
        new() { Caption = "Invoice", FieldName = nameof(PoPurchasePriceHistoryRow.DocNo), Size = GridColumnSize.DocumentNo, VisibleIndex = 2 },
        new() { Caption = "Supplier", FieldName = nameof(PoPurchasePriceHistoryRow.VendorCode), Size = GridColumnSize.Code, VisibleIndex = 3 },
        new() { Caption = "Name", FieldName = nameof(PoPurchasePriceHistoryRow.VendorName), Size = GridColumnSize.Name, VisibleIndex = 4 },
        new() { Caption = "Item", FieldName = nameof(PoPurchasePriceHistoryRow.ICode), Size = GridColumnSize.Code, VisibleIndex = 5 },
        new() { Caption = "Description", FieldName = nameof(PoPurchasePriceHistoryRow.IDesc), Size = GridColumnSize.Description, VisibleIndex = 6 },
        new() { Caption = "PO no.", FieldName = nameof(PoPurchasePriceHistoryRow.PoNo), Size = GridColumnSize.DocumentNo, VisibleIndex = 7 },
        new() { Caption = "Qty", FieldName = nameof(PoPurchasePriceHistoryRow.Qty), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Quantity, VisibleIndex = 8 },
        new() { Caption = "UOM", FieldName = nameof(PoPurchasePriceHistoryRow.Uom), Size = GridColumnSize.Small, VisibleIndex = 9 },
        new() { Caption = "Unit price", FieldName = nameof(PoPurchasePriceHistoryRow.UnitPrice), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 10 },
        new() { Caption = "Discount", FieldName = nameof(PoPurchasePriceHistoryRow.ItemDiscAmount), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, VisibleIndex = 11 },
        new() { Caption = "CN Adj.", FieldName = nameof(PoPurchasePriceHistoryRow.CreditNoteAdjustment), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, VisibleIndex = 12 },
        new() { Caption = "Net unit", FieldName = nameof(PoPurchasePriceHistoryRow.NetUnitPrice), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 13 },
        new() { Caption = "Std Qty", FieldName = nameof(PoPurchasePriceHistoryRow.EffectiveStdQty), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Quantity, VisibleIndex = 14 },
        new() { Caption = "Std UOM", FieldName = nameof(PoPurchasePriceHistoryRow.StdUom), Size = GridColumnSize.Small, VisibleIndex = 15 },
        new() { Caption = "Net / Std", FieldName = nameof(PoPurchasePriceHistoryRow.NetStdUnitPrice), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 16 },
        new() { Caption = "Currency", FieldName = nameof(PoPurchasePriceHistoryRow.Currency), Size = GridColumnSize.Small, VisibleIndex = 17 },
        new() { Caption = "Rate", FieldName = nameof(PoPurchasePriceHistoryRow.CurrRate), DataType = "decimal", DisplayFormat = "n6", Size = GridColumnSize.Quantity, VisibleIndex = 18 },
        new() { Caption = "Local amount", FieldName = nameof(PoPurchasePriceHistoryRow.LocalAmount), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, VisibleIndex = 19 },
        new() { Caption = "MYR / Std", FieldName = nameof(PoPurchasePriceHistoryRow.LocalNetStdUnitPrice), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 20 }
    ];

    protected override async Task OnInquiryInitializedAsync()
    {
        if (!string.IsNullOrWhiteSpace(InitialItemCode))
        {
            ItemCode = InitialItemCode.Trim();
            DateFrom = Dates.Now.Date.AddMonths(-12);
        }

        if (!string.IsNullOrWhiteSpace(InitialSuppCode))
        {
            SuppCode = InitialSuppCode.Trim();
        }

        DataSource = new PoInquiryGridDataSource<PoPurchasePriceHistoryRow>(SearchPageAsync, OnError);
        await ReloadAsync();
        IsBootstrapping = false;
    }

    protected override PoInquiryQuery BuildQuery()
    {
        var q = base.BuildQuery();
        q.NetCreditNotes = NetCreditNotes;
        return q;
    }

    protected override void ApplyFiltersToGrids() => DataSource.UpdateFilters(AppliedQuery);

    protected override async Task ReloadAsync()
    {
        await base.ReloadAsync();
        await LoadSummaryAsync();
        await LoadTrendAsync();
    }

    protected async Task OnToolbarItemChangedAsync(string? code)
    {
        ItemCode = Clean(code);
        await ReloadAsync();
    }

    protected async Task OnNetCreditNotesChangedAsync(bool value)
    {
        NetCreditNotes = value;
        await ReloadAsync();
    }

    protected void ToggleChart() => ShowChart = !ShowChart;

    private async Task LoadSummaryAsync()
    {
        SummaryLoading = true;
        try
        {
            var result = await Inquiry.GetPurchasePriceHistorySummaryAsync(
                MenuCodes.PurchasePriceHistory, BuildQuery());
            Summary = result.Succeeded
                ? result.Data ?? new PoPurchasePriceHistorySummary()
                : new PoPurchasePriceHistorySummary();
            if (!result.Succeeded)
            {
                ErrorMessage = result.Message;
            }
        }
        finally
        {
            SummaryLoading = false;
        }
    }

    private async Task LoadTrendAsync()
    {
        if (string.IsNullOrWhiteSpace(ItemCode))
        {
            TrendPoints = [];
            TrendSupplierSeries = [];
            return;
        }

        TrendLoading = true;
        try
        {
            var result = await Inquiry.GetPurchasePriceTrendAsync(
                MenuCodes.PurchasePriceHistory, BuildQuery());
            if (result.Succeeded && result.Data is not null)
            {
                TrendPoints = result.Data;
                TrendSupplierSeries = result.Data
                    .Select(x => x.SupplierLabel)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            else
            {
                TrendPoints = [];
                TrendSupplierSeries = [];
            }
        }
        finally
        {
            TrendLoading = false;
        }
    }

    private void OnError(string? message) => ErrorMessage = message;

    private Task OnDraftItemCodeChangedAsync(string? code)
    {
        DraftItemCode = string.IsNullOrWhiteSpace(code) ? null : code.Trim();
        return Task.CompletedTask;
    }

    private Task OnDraftItemSelectedAsync(IvStockMasterLookupRow item)
    {
        DraftItemCode = item?.ICode;
        return Task.CompletedTask;
    }

    private Task<IvMasterOperationResult<PoInquiryPage<PoPurchasePriceHistoryRow>>> SearchPageAsync(
        PoInquiryQuery query,
        CancellationToken cancellationToken) =>
        Inquiry.GetPurchasePriceHistoryAsync(MenuCodes.PurchasePriceHistory, query, cancellationToken);

    protected async Task OnButtonClick(SelectedButtonInfo<PoPurchasePriceHistoryRow> info)
    {
        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        switch (mode)
        {
            case "REFRESH":
                await ReloadAsync();
                break;
            case "EXPORT":
                var extras = NetCreditNotes
                    ? new[] { new KeyValuePair<string, string?>("netCreditNotes", "true") }
                    : Array.Empty<KeyValuePair<string, string?>>();
                Navigation.NavigateTo(BuildExportUrl("/purchase/inquiry/price-history/export", extras), forceLoad: true);
                break;
        }
    }

    protected Task OnActionClick(SelectedButtonInfo<PoPurchasePriceHistoryRow> info)
    {
        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        if (info.SelectedRow is null)
        {
            return Task.CompletedTask;
        }

        if (mode == "OPEN INV")
        {
            if (PoInquiryNavigation.TryResolveInvoice(info.SelectedRow.DocNo, out var url))
            {
                OpenDocument(url);
            }
            else
            {
                NavMessage = PoInquiryNavigation.DocumentUnavailableMessage;
            }
        }
        else if (mode == "OPEN PO")
        {
            if (PoInquiryNavigation.TryResolvePo(info.SelectedRow.PoNo, info.SelectedRow.PoRelNo, out var url))
            {
                OpenDocument(url);
            }
            else
            {
                NavMessage = PoInquiryNavigation.DocumentUnavailableMessage;
            }
        }

        return Task.CompletedTask;
    }

    protected static string FormatPrice(decimal? value) =>
        value is decimal v ? v.ToString("N4") : "—";
}
