using DevExpress.Blazor;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.UI.Components.Common.DataGrid;
using Microsoft.AspNetCore.WebUtilities;

namespace ErpWeb.UI.Purchase.Inquiry;

public partial class PoPriceAnalysisInquiry : PoInquiryPageBase
{
    private DxGrid? _benchmarkGrid;

    protected int ActiveTabIndex { get; private set; }
    protected int BaselineMonths { get; private set; } = 3;
    protected int DraftBaselineMonths { get; set; } = 3;
    protected IReadOnlyList<int> BaselineMonthOptions { get; } = [1, 3, 6, 12];

    protected PoInquiryGridDataSource<PoPriceCreepRow> CreepDataSource { get; private set; } = default!;
    protected PoInquiryGridDataSource<PoSupplierPriceBenchmarkRow> SupplierBenchmarkDataSource { get; private set; } = default!;
    protected PoPriceCreepSummary CreepSummary { get; private set; } = new();
    protected bool SummaryLoading { get; private set; }

    protected List<ButtonInfo> Buttons =>
    [
        new() { Text = "EXPORT", IConClass = "fa-solid fa-file-csv", Style = "primary" }
    ];

    protected List<ButtonInfo> CreepActionButtons =>
    [
        new() { Text = "SUPPLIERS", IConClass = "fa-solid fa-building-user", ToolTip = "Compare suppliers for this item" },
        new() { Text = "HISTORY", IConClass = "fa-solid fa-clock-rotate-left", ToolTip = "Open invoice price history & chart" }
    ];

    protected List<ButtonInfo> SupplierBenchmarkActionButtons =>
    [
        new() { Text = "HISTORY", IConClass = "fa-solid fa-clock-rotate-left", ToolTip = "Open invoice price history for this supplier & item" }
    ];

    protected List<GridColumnData> CreepColumns =>
    [
        new() { Caption = "Item", FieldName = nameof(PoPriceCreepRow.ICode), Size = GridColumnSize.Code, VisibleIndex = 1 },
        new() { Caption = "Description", FieldName = nameof(PoPriceCreepRow.IDesc), Size = GridColumnSize.Description, VisibleIndex = 2 },
        new() { Caption = "Std UOM", FieldName = nameof(PoPriceCreepRow.StdUom), Size = GridColumnSize.Small, VisibleIndex = 3 },
        new() { Caption = "Period Qty", FieldName = nameof(PoPriceCreepRow.PeriodStdQty), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Quantity, VisibleIndex = 4 },
        new() { Caption = "Prior Avg (MYR)", FieldName = nameof(PoPriceCreepRow.PriorWeightedAvgMyr), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 5 },
        new() { Caption = "Current Avg (MYR)", FieldName = nameof(PoPriceCreepRow.CurrentWeightedAvgMyr), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 6 },
        new() { Caption = "Unit Δ (MYR)", FieldName = nameof(PoPriceCreepRow.UnitDeltaMyr), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 7 },
        new() { Caption = "Change %", FieldName = nameof(PoPriceCreepRow.ChangePct), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Percent, VisibleIndex = 8 },
        new() { Caption = "MYR Spend Impact", FieldName = nameof(PoPriceCreepRow.EstimatedSpendImpactMyr), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, SortIndex = 0, SortOrder = GridColumnSortOrder.Descending, VisibleIndex = 9 },
        new() { Caption = "Period Spend (MYR)", FieldName = nameof(PoPriceCreepRow.PeriodSpendMyr), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, VisibleIndex = 10 },
        new() { Caption = "Top Supplier", FieldName = nameof(PoPriceCreepRow.TopSupplierCode), Size = GridColumnSize.Code, VisibleIndex = 11 },
        new() { Caption = "Top Supplier Name", FieldName = nameof(PoPriceCreepRow.TopSupplierName), Size = GridColumnSize.Name, VisibleIndex = 12 },
        new() { Caption = "Suppliers", FieldName = nameof(PoPriceCreepRow.SupplierCount), DataType = "int", Size = GridColumnSize.Tiny, VisibleIndex = 13 },
        new() { Caption = "Latest PI", FieldName = nameof(PoPriceCreepRow.LatestDocDate), DataType = "date", DisplayFormat = "dd/MM/yyyy", Size = GridColumnSize.Date, VisibleIndex = 14 }
    ];

    protected List<GridColumnData> SupplierBenchmarkColumns =>
    [
        new() { Caption = "Item", FieldName = nameof(PoSupplierPriceBenchmarkRow.ICode), Size = GridColumnSize.Code, VisibleIndex = 1 },
        new() { Caption = "Description", FieldName = nameof(PoSupplierPriceBenchmarkRow.IDesc), Size = GridColumnSize.Description, VisibleIndex = 2 },
        new() { Caption = "Supplier", FieldName = nameof(PoSupplierPriceBenchmarkRow.VendorCode), Size = GridColumnSize.Code, VisibleIndex = 3 },
        new() { Caption = "Supplier Name", FieldName = nameof(PoSupplierPriceBenchmarkRow.VendorName), Size = GridColumnSize.Name, VisibleIndex = 4 },
        new() { Caption = "Lowest", FieldName = nameof(PoSupplierPriceBenchmarkRow.IsLowestAvgInItem), DataType = "bool", Size = GridColumnSize.Tiny, VisibleIndex = 5 },
        new() { Caption = "Std UOM", FieldName = nameof(PoSupplierPriceBenchmarkRow.StdUom), Size = GridColumnSize.Small, VisibleIndex = 6 },
        new() { Caption = "W.Avg MYR/Std", FieldName = nameof(PoSupplierPriceBenchmarkRow.WeightedAvgLocalStdUnitPrice), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 7 },
        new() { Caption = "Latest MYR/Std", FieldName = nameof(PoSupplierPriceBenchmarkRow.LatestLocalStdUnitPrice), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 8 },
        new() { Caption = "Latest Date", FieldName = nameof(PoSupplierPriceBenchmarkRow.LatestDocDate), DataType = "date", DisplayFormat = "dd/MM/yyyy", Size = GridColumnSize.Date, VisibleIndex = 9 },
        new() { Caption = "Min MYR/Std", FieldName = nameof(PoSupplierPriceBenchmarkRow.MinLocalStdUnitPrice), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 10 },
        new() { Caption = "Max MYR/Std", FieldName = nameof(PoSupplierPriceBenchmarkRow.MaxLocalStdUnitPrice), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 11 },
        new() { Caption = "Agreed Curr", FieldName = nameof(PoSupplierPriceBenchmarkRow.AgreedCurrency), Size = GridColumnSize.Small, VisibleIndex = 12 },
        new() { Caption = "Agreed Price", FieldName = nameof(PoSupplierPriceBenchmarkRow.AgreedUnitPrice), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 13 },
        new() { Caption = "Price Tol %", FieldName = nameof(PoSupplierPriceBenchmarkRow.PriceTolerancePct), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Percent, VisibleIndex = 14 },
        new() { Caption = "Lead (Days)", FieldName = nameof(PoSupplierPriceBenchmarkRow.LeadTimeDays), DataType = "int", Size = GridColumnSize.Small, VisibleIndex = 15 },
        new() { Caption = "Pay Term", FieldName = nameof(PoSupplierPriceBenchmarkRow.PayTerm), Size = GridColumnSize.Small, VisibleIndex = 16 },
        new() { Caption = "Purchased Qty", FieldName = nameof(PoSupplierPriceBenchmarkRow.PurchasedStdQty), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Quantity, VisibleIndex = 17 },
        new() { Caption = "Spend (MYR)", FieldName = nameof(PoSupplierPriceBenchmarkRow.TotalSpendMyr), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Amount, VisibleIndex = 18 }
    ];

    protected override async Task OnInquiryInitializedAsync()
    {
        WorkbenchPreset = PoInquiryWorkbenchPresets.IncreasesOnly;
        CreepDataSource = new PoInquiryGridDataSource<PoPriceCreepRow>(
            (q, ct) => Inquiry.GetPriceCreepWatchlistAsync(MenuCodes.PurchasePriceAnalysis, q, ct),
            msg => ErrorMessage = msg);
        SupplierBenchmarkDataSource = new PoInquiryGridDataSource<PoSupplierPriceBenchmarkRow>(
            (q, ct) => Inquiry.GetSupplierPriceBenchmarkAsync(MenuCodes.PurchasePriceAnalysis, q, ct),
            msg => ErrorMessage = msg);

        await ReloadAsync();
        IsBootstrapping = false;
    }

    protected void OnBenchmarkGridInstance(DxGrid grid) => _benchmarkGrid = grid;

    protected override PoInquiryQuery BuildQuery()
    {
        var q = base.BuildQuery();
        q.BaselineMonths = BaselineMonths;
        return q;
    }

    protected override void ApplyFiltersToGrids()
    {
        CreepDataSource.UpdateFilters(AppliedQuery);
        SupplierBenchmarkDataSource.UpdateFilters(AppliedQuery);
    }

    protected override Task ReloadGridsAsync()
    {
        Grid?.Reload();
        _benchmarkGrid?.Reload();
        return Task.CompletedTask;
    }

    protected override async Task ReloadAsync()
    {
        await base.ReloadAsync();
        if (ActiveTabIndex == 0)
        {
            await LoadCreepSummaryAsync();
        }
    }

    private async Task LoadCreepSummaryAsync()
    {
        SummaryLoading = true;
        try
        {
            var q = BuildQuery();
            q.WorkbenchPreset = null;
            var res = await Inquiry.GetPriceCreepSummaryAsync(MenuCodes.PurchasePriceAnalysis, q);
            CreepSummary = res.Succeeded && res.Data is not null ? res.Data : new PoPriceCreepSummary();
            if (!res.Succeeded)
            {
                ErrorMessage = res.Message;
            }
        }
        finally
        {
            SummaryLoading = false;
        }
    }

    protected async Task OnTabChangedAsync(int index)
    {
        ActiveTabIndex = index;
        if (index == 1 && DateFrom == new DateTime(Dates.Now.Year, Dates.Now.Month, 1))
        {
            // Default 12-month horizon when entering Multi-Supplier Benchmark for richer comparison.
            DateFrom = Dates.Now.Date.AddMonths(-12);
        }

        await ReloadAsync();
    }

    protected void OnInlineSearchChanged(string? text) => SearchText = text;

    protected override void OpenFilterPopup()
    {
        base.OpenFilterPopup();
        DraftBaselineMonths = BaselineMonths;
    }

    protected Task OnDraftSuppChangedAsync(string? code)
    {
        DraftSuppCode = Clean(code);
        return Task.CompletedTask;
    }

    protected Task OnDraftItemChangedAsync(string? code)
    {
        DraftItemCode = Clean(code);
        return Task.CompletedTask;
    }

    protected async Task ApplyAnalysisFiltersAsync()
    {
        BaselineMonths = DraftBaselineMonths <= 0 ? 3 : DraftBaselineMonths;
        await ApplyFiltersAsync();
    }

    protected async Task ClearAnalysisFiltersAsync()
    {
        BaselineMonths = 3;
        DraftBaselineMonths = 3;
        WorkbenchPreset = PoInquiryWorkbenchPresets.IncreasesOnly;
        await ClearFiltersAsync();
    }

    protected Task OnCreepPresetAsync(string preset) =>
        TogglePresetAsync(preset, PoInquiryWorkbenchPresets.IncreasesOnly);

    protected async Task OnCreepButtonClick(SelectedButtonInfo<PoPriceCreepRow> info)
    {
        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        if (mode == "REFRESH")
        {
            await ReloadAsync();
        }
        else if (mode == "EXPORT")
        {
            var extras = new[] { new KeyValuePair<string, string?>("baselineMonths", BaselineMonths.ToString()) };
            Navigation.NavigateTo(BuildExportUrl("/purchase/inquiry/price-analysis/creep/export", extras), forceLoad: true);
        }
    }

    protected async Task OnCreepActionClickAsync(SelectedButtonInfo<PoPriceCreepRow> info)
    {
        if (info.SelectedRow is null)
        {
            return;
        }

        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        if (mode == "SUPPLIERS")
        {
            ItemCode = info.SelectedRow.ICode;
            DateFrom = Dates.Now.Date.AddMonths(-12);
            ActiveTabIndex = 1;
            await ReloadAsync();
        }
        else if (mode == "HISTORY")
        {
            var url = QueryHelpers.AddQueryString("/purchase/inquiry/price-history", "itemCode", info.SelectedRow.ICode);
            Navigation.NavigateTo(url);
        }
    }

    protected async Task OnBenchmarkButtonClick(SelectedButtonInfo<PoSupplierPriceBenchmarkRow> info)
    {
        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        if (mode == "REFRESH")
        {
            await ReloadAsync();
        }
        else if (mode == "EXPORT")
        {
            Navigation.NavigateTo(BuildExportUrl("/purchase/inquiry/price-analysis/suppliers/export", []), forceLoad: true);
        }
    }

    protected Task OnBenchmarkActionClick(SelectedButtonInfo<PoSupplierPriceBenchmarkRow> info)
    {
        if (info.SelectedRow is null)
        {
            return Task.CompletedTask;
        }

        if (string.Equals(info.SelectedButton.Text, "HISTORY", StringComparison.OrdinalIgnoreCase))
        {
            var args = new Dictionary<string, string?>
            {
                ["itemCode"] = info.SelectedRow.ICode,
                ["suppCode"] = info.SelectedRow.VendorCode
            };
            Navigation.NavigateTo(QueryHelpers.AddQueryString("/purchase/inquiry/price-history", args));
        }

        return Task.CompletedTask;
    }
}
