using System.Collections;
using DevExpress.Blazor;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.UI.Components.Common.DataGrid;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace ErpWeb.UI.Purchase.Inquiry;

public partial class PoCostVarianceInquiry : PoInquiryPageBase
{
    [Inject] private IPurchaseCostInquiryService CostInquiry { get; set; } = default!;

    protected CostVarianceGridDataSource DataSource { get; private set; } = default!;
    protected PurchaseCostInquiryTotals Totals { get; private set; } = new();
    protected int TotalCount { get; private set; }
    protected bool TotalsLoading { get; private set; }

    protected string ActivePreset { get; private set; } = PurchaseCostInquiryPresets.All;
    protected string? PoNoFilter { get; private set; }
    protected string? PiDocNoFilter { get; private set; }
    protected bool IncludeUnresolved { get; private set; } = true;

    protected string? DraftPoNo { get; set; }
    protected string? DraftPiDocNo { get; set; }
    protected bool DraftIncludeUnresolved { get; set; } = true;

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
        new() { Caption = "PI Date", FieldName = nameof(PurchaseCostInquiryRow.PiDate), DataType = "date", DisplayFormat = "dd/MM/yyyy", Size = GridColumnSize.Date, SortIndex = 0, SortOrder = GridColumnSortOrder.Descending, VisibleIndex = 1 },
        new() { Caption = "Invoice", FieldName = nameof(PurchaseCostInquiryRow.PiDocNo), Size = GridColumnSize.DocumentNo, VisibleIndex = 2 },
        new() { Caption = "PI Line", FieldName = nameof(PurchaseCostInquiryRow.PiLineNo), DataType = "int", Size = GridColumnSize.Tiny, VisibleIndex = 3 },
        new() { Caption = "Supplier", FieldName = nameof(PurchaseCostInquiryRow.VendorCode), Size = GridColumnSize.Code, VisibleIndex = 4 },
        new() { Caption = "Supplier Name", FieldName = nameof(PurchaseCostInquiryRow.VendorName), Size = GridColumnSize.Name, VisibleIndex = 5 },
        new() { Caption = "PO No.", FieldName = nameof(PurchaseCostInquiryRow.PoNo), Size = GridColumnSize.DocumentNo, VisibleIndex = 6 },
        new() { Caption = "Item", FieldName = nameof(PurchaseCostInquiryRow.ItemCode), Size = GridColumnSize.Code, VisibleIndex = 7 },
        new() { Caption = "Settled Qty", FieldName = nameof(PurchaseCostInquiryRow.SettledBaseQty), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Quantity, VisibleIndex = 8 },
        new() { Caption = "PO Curr", FieldName = nameof(PurchaseCostInquiryRow.CurrencyCode), Size = GridColumnSize.Small, VisibleIndex = 9 },
        new() { Caption = "PO Prov. Cost", FieldName = nameof(PurchaseCostInquiryRow.PoProvisionalCost), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, VisibleIndex = 10 },
        new() { Caption = "GR Cost (MYR)", FieldName = nameof(PurchaseCostInquiryRow.GrReceiptCost), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, VisibleIndex = 11 },
        new() { Caption = "PI Actual (MYR)", FieldName = nameof(PurchaseCostInquiryRow.PiActualCost), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, VisibleIndex = 12 },
        new() { Caption = "PPV Var (MYR)", FieldName = nameof(PurchaseCostInquiryRow.PiVariance), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, VisibleIndex = 13 },
        new() { Caption = "Landed (MYR)", FieldName = nameof(PurchaseCostInquiryRow.LandedCost), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, VisibleIndex = 14 },
        new() { Caption = "Landed / Std (MYR)", FieldName = nameof(PurchaseCostInquiryRow.EffectiveLandedUnitCost), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 15 },
        new() { Caption = "Cap. Stock (MYR)", FieldName = nameof(PurchaseCostInquiryRow.InventoryCapitalizedVariance), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, VisibleIndex = 16 },
        new() { Caption = "Consumed Var (MYR)", FieldName = nameof(PurchaseCostInquiryRow.ConsumedVariance), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, VisibleIndex = 17 },
        new() { Caption = "Method", FieldName = nameof(PurchaseCostInquiryRow.CostMethod), Size = GridColumnSize.Small, VisibleIndex = 18 },
        new() { Caption = "Status", FieldName = nameof(PurchaseCostInquiryRow.ValuationStatus), Size = GridColumnSize.Status, VisibleIndex = 19 }
    ];

    protected override async Task OnInquiryInitializedAsync()
    {
        DataSource = new CostVarianceGridDataSource(
            (q, ct) => CostInquiry.SearchAuthorizedAsync(MenuCodes.PurchaseCostVariance, q, ct),
            (totals, count) =>
            {
                Totals = totals;
                TotalCount = count;
            },
            msg => ErrorMessage = msg);
        await ReloadAsync();
        IsBootstrapping = false;
    }

    protected override void ApplyFiltersToGrids() => DataSource.UpdateFilters(BuildCostQuery());

    protected override void OpenFilterPopup()
    {
        base.OpenFilterPopup();
        DraftPoNo = PoNoFilter;
        DraftPiDocNo = PiDocNoFilter;
        DraftIncludeUnresolved = IncludeUnresolved;
    }

    protected async Task ApplyCostFiltersAsync()
    {
        DateFrom = DraftDateFrom;
        DateTo = DraftDateTo;
        PoNoFilter = Clean(DraftPoNo);
        PiDocNoFilter = Clean(DraftPiDocNo);
        IncludeUnresolved = DraftIncludeUnresolved;
        FilterPopupVisible = false;
        await ReloadAsync();
    }

    protected async Task ClearCostFiltersAsync()
    {
        PoNoFilter = null;
        PiDocNoFilter = null;
        IncludeUnresolved = true;
        DraftPoNo = null;
        DraftPiDocNo = null;
        DraftIncludeUnresolved = true;
        ActivePreset = PurchaseCostInquiryPresets.All;
        await ClearFiltersAsync();
    }

    protected async Task OnToolbarItemChangedAsync(string? code)
    {
        ItemCode = Clean(code);
        await ReloadAsync();
    }

    protected async Task OnPresetClickAsync(string preset)
    {
        ActivePreset = string.Equals(ActivePreset, preset, StringComparison.OrdinalIgnoreCase)
            ? PurchaseCostInquiryPresets.All
            : preset;
        await ReloadAsync();
    }

    protected string PresetChipClass(string preset) =>
        string.Equals(ActivePreset, preset, StringComparison.OrdinalIgnoreCase)
            ? "iv-chip iv-chip--active"
            : "iv-chip";

    protected async Task OnButtonClick(SelectedButtonInfo<PurchaseCostInquiryRow> info)
    {
        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        if (mode == "REFRESH")
        {
            await ReloadAsync();
        }
        else if (mode == "EXPORT")
        {
            var q = BuildCostQuery();
            var args = new Dictionary<string, string?>
            {
                ["dateFrom"] = q.DateFrom?.ToString("yyyy-MM-dd"),
                ["dateTo"] = q.DateTo?.ToString("yyyy-MM-dd"),
                ["vendorCode"] = q.VendorCode,
                ["itemCode"] = q.ItemCode,
                ["poNo"] = q.PoNo,
                ["piDocNo"] = q.PiDocNo,
                ["preset"] = q.Preset,
                ["includeUnresolvedRows"] = q.IncludeUnresolvedRows ? "true" : "false"
            };
            Navigation.NavigateTo(QueryHelpers.AddQueryString("/purchase/inquiry/cost-variance/export", args), forceLoad: true);
        }
    }

    protected Task OnActionClick(SelectedButtonInfo<PurchaseCostInquiryRow> info)
    {
        if (info.SelectedRow is null)
        {
            return Task.CompletedTask;
        }

        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        var row = info.SelectedRow;
        if (mode == "OPEN INV")
        {
            if (PoInquiryNavigation.TryResolveInvoice(row.PiDocNo, out var url))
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
            if (PoInquiryNavigation.TryResolvePo(row.PoNo, row.PoRelNo, out var url))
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

    private PurchaseCostInquiryQuery BuildCostQuery() => new()
    {
        DateFrom = DateFrom?.Date,
        DateTo = DateTo?.Date,
        VendorCode = Clean(SuppCode),
        ItemCode = Clean(ItemCode),
        PoNo = Clean(PoNoFilter),
        PiDocNo = Clean(PiDocNoFilter),
        Preset = ActivePreset,
        IncludeUnresolvedRows = IncludeUnresolved
    };

    protected sealed class CostVarianceGridDataSource : GridCustomDataSource
    {
        private readonly Func<PurchaseCostInquiryQuery, CancellationToken, Task<IvMasterOperationResult<PurchaseCostInquiryPage>>> _loader;
        private readonly Action<PurchaseCostInquiryTotals, int> _onTotals;
        private readonly Action<string?> _onError;
        private PurchaseCostInquiryQuery _filters = new();

        public CostVarianceGridDataSource(
            Func<PurchaseCostInquiryQuery, CancellationToken, Task<IvMasterOperationResult<PurchaseCostInquiryPage>>> loader,
            Action<PurchaseCostInquiryTotals, int> onTotals,
            Action<string?> onError)
        {
            _loader = loader;
            _onTotals = onTotals;
            _onError = onError;
        }

        public void UpdateFilters(PurchaseCostInquiryQuery query) => _filters = Clone(query, 0, 50);

        public override async Task<int> GetItemCountAsync(
            GridCustomDataSourceCountOptions options,
            CancellationToken cancellationToken)
        {
            var res = await _loader(Clone(_filters, 0, 1), cancellationToken);
            if (!res.Succeeded || res.Data is null)
            {
                _onError(res.Message);
                _onTotals(new PurchaseCostInquiryTotals(), 0);
                return 0;
            }

            _onTotals(res.Data.Totals, res.Data.TotalCount);
            return res.Data.TotalCount;
        }

        public override async Task<IList> GetItemsAsync(
            GridCustomDataSourceItemsOptions options,
            CancellationToken cancellationToken)
        {
            var res = await _loader(
                Clone(_filters, Math.Max(0, options.StartIndex), options.Count <= 0 ? 50 : options.Count),
                cancellationToken);
            if (!res.Succeeded || res.Data is null)
            {
                _onError(res.Message);
                return new List<PurchaseCostInquiryRow>();
            }

            _onTotals(res.Data.Totals, res.Data.TotalCount);
            return res.Data.Rows.ToList();
        }

        private static PurchaseCostInquiryQuery Clone(PurchaseCostInquiryQuery s, int skip, int take) => new()
        {
            DateFrom = s.DateFrom,
            DateTo = s.DateTo,
            VendorCode = s.VendorCode,
            ItemCode = s.ItemCode,
            PoNo = s.PoNo,
            PiDocNo = s.PiDocNo,
            Preset = s.Preset,
            IncludeUnresolvedRows = s.IncludeUnresolvedRows,
            Skip = skip,
            Take = take
        };
    }
}
