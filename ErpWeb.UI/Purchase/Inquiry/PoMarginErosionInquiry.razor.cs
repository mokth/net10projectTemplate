using DevExpress.Blazor;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.UI.Components.Common.DataGrid;
using Microsoft.AspNetCore.WebUtilities;

namespace ErpWeb.UI.Purchase.Inquiry;

public partial class PoMarginErosionInquiry : PoInquiryPageBase
{
    private DxGrid? _bomGrid;

    protected int ActiveTabIndex { get; private set; }
    protected decimal TargetMarginPct { get; private set; } = 15m;
    protected decimal DraftTargetMarginPct { get; set; } = 15m;
    protected int BaselineMonths { get; private set; } = 3;
    protected int DraftBaselineMonths { get; set; } = 3;
    protected IReadOnlyList<int> BaselineMonthOptions { get; } = [1, 3, 6, 12];

    protected PoInquiryGridDataSource<PoTradingMarginErosionRow> TradingDataSource { get; private set; } = default!;
    protected PoInquiryGridDataSource<PoBomMarginImpactRow> BomDataSource { get; private set; } = default!;
    protected PoMarginErosionSummary Summary { get; private set; } = new();
    protected bool SummaryLoading { get; private set; }

    protected List<ButtonInfo> Buttons =>
    [
        new() { Text = "EXPORT", IConClass = "fa-solid fa-file-csv", Style = "primary" }
    ];

    protected List<ButtonInfo> TradingActionButtons =>
    [
        new() { Text = "HISTORY", IConClass = "fa-solid fa-clock-rotate-left", ToolTip = "Open invoice price history & chart" }
    ];

    protected List<ButtonInfo> BomActionButtons =>
    [
        new() { Text = "DRIVER HIST", IConClass = "fa-solid fa-clock-rotate-left", ToolTip = "Open price history for top cost-driver material" }
    ];

    protected List<GridColumnData> TradingColumns =>
    [
        new() { Caption = "Alert", FieldName = nameof(PoTradingMarginErosionRow.AlertLevel), Size = GridColumnSize.Status, VisibleIndex = 1 },
        new() { Caption = "Item", FieldName = nameof(PoTradingMarginErosionRow.ICode), Size = GridColumnSize.Code, VisibleIndex = 2 },
        new() { Caption = "Description", FieldName = nameof(PoTradingMarginErosionRow.IDesc), Size = GridColumnSize.Description, VisibleIndex = 3 },
        new() { Caption = "Std UOM", FieldName = nameof(PoTradingMarginErosionRow.StdUom), Size = GridColumnSize.Small, VisibleIndex = 4 },
        new() { Caption = "Selling (MYR)", FieldName = nameof(PoTradingMarginErosionRow.EffectiveSellingPriceMyr), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 5 },
        new() { Caption = "Latest Cost (MYR)", FieldName = nameof(PoTradingMarginErosionRow.LatestPurchaseCostMyr), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 6 },
        new() { Caption = "Prior Cost (MYR)", FieldName = nameof(PoTradingMarginErosionRow.PriorPurchaseCostMyr), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 7 },
        new() { Caption = "Cost Δ %", FieldName = nameof(PoTradingMarginErosionRow.CostChangePct), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Percent, VisibleIndex = 8 },
        new() { Caption = "Margin (MYR)", FieldName = nameof(PoTradingMarginErosionRow.CurrentGrossMarginMyr), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 9 },
        new() { Caption = "Margin %", FieldName = nameof(PoTradingMarginErosionRow.CurrentGrossMarginPct), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Percent, SortIndex = 0, SortOrder = GridColumnSortOrder.Ascending, VisibleIndex = 10 },
        new() { Caption = "Prior Margin %", FieldName = nameof(PoTradingMarginErosionRow.PriorGrossMarginPct), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Percent, VisibleIndex = 11 },
        new() { Caption = "Drop (pts)", FieldName = nameof(PoTradingMarginErosionRow.MarginDropPts), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Percent, VisibleIndex = 12 },
        new() { Caption = "Supplier", FieldName = nameof(PoTradingMarginErosionRow.LatestSupplierCode), Size = GridColumnSize.Code, VisibleIndex = 13 },
        new() { Caption = "Latest PI", FieldName = nameof(PoTradingMarginErosionRow.LatestPurchaseDate), DataType = "date", DisplayFormat = "dd/MM/yyyy", Size = GridColumnSize.Date, VisibleIndex = 14 }
    ];

    protected List<GridColumnData> BomColumns =>
    [
        new() { Caption = "Alert", FieldName = nameof(PoBomMarginImpactRow.AlertLevel), Size = GridColumnSize.Status, VisibleIndex = 1 },
        new() { Caption = "Finished Good", FieldName = nameof(PoBomMarginImpactRow.ProdCode), Size = GridColumnSize.Code, VisibleIndex = 2 },
        new() { Caption = "Description", FieldName = nameof(PoBomMarginImpactRow.ProdDesc), Size = GridColumnSize.Description, VisibleIndex = 3 },
        new() { Caption = "BOM Def", FieldName = nameof(PoBomMarginImpactRow.DefinitionCode), Size = GridColumnSize.Code, VisibleIndex = 4 },
        new() { Caption = "Base UOM", FieldName = nameof(PoBomMarginImpactRow.BaseUom), Size = GridColumnSize.Small, VisibleIndex = 5 },
        new() { Caption = "FG Sell (MYR)", FieldName = nameof(PoBomMarginImpactRow.FgSellingPriceMyr), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 6 },
        new() { Caption = "Current BOM Mat (MYR)", FieldName = nameof(PoBomMarginImpactRow.CurrentBomMaterialCostMyr), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 7 },
        new() { Caption = "Prior BOM Mat (MYR)", FieldName = nameof(PoBomMarginImpactRow.PriorBomMaterialCostMyr), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 8 },
        new() { Caption = "BOM Δ (MYR)", FieldName = nameof(PoBomMarginImpactRow.BomCostDeltaMyr), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, SortIndex = 0, SortOrder = GridColumnSortOrder.Descending, VisibleIndex = 9 },
        new() { Caption = "BOM Δ %", FieldName = nameof(PoBomMarginImpactRow.BomCostChangePct), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Percent, VisibleIndex = 10 },
        new() { Caption = "Mat. Margin %", FieldName = nameof(PoBomMarginImpactRow.FgMaterialMarginPct), DataType = "decimal", DisplayFormat = "n2", Size = GridColumnSize.Percent, VisibleIndex = 11 },
        new() { Caption = "Top Cost Driver", FieldName = nameof(PoBomMarginImpactRow.TopCostDriverItem), Size = GridColumnSize.Code, VisibleIndex = 12 },
        new() { Caption = "Driver Δ (MYR)", FieldName = nameof(PoBomMarginImpactRow.TopCostDriverDeltaMyr), DataType = "decimal", DisplayFormat = "n4", Size = GridColumnSize.Amount, VisibleIndex = 13 },
        new() { Caption = "Priced", FieldName = nameof(PoBomMarginImpactRow.PricedComponents), DataType = "int", Size = GridColumnSize.Tiny, VisibleIndex = 14 },
        new() { Caption = "Total Comp", FieldName = nameof(PoBomMarginImpactRow.TotalComponents), DataType = "int", Size = GridColumnSize.Tiny, VisibleIndex = 15 }
    ];

    protected override async Task OnInquiryInitializedAsync()
    {
        DateFrom = Dates.Now.Date.AddMonths(-6);
        WorkbenchPreset = PoInquiryWorkbenchPresets.AtRiskMargin;

        TradingDataSource = new PoInquiryGridDataSource<PoTradingMarginErosionRow>(
            (q, ct) => Inquiry.GetTradingMarginErosionAsync(MenuCodes.PurchaseMarginErosion, q, ct),
            msg => ErrorMessage = msg);
        BomDataSource = new PoInquiryGridDataSource<PoBomMarginImpactRow>(
            (q, ct) => Inquiry.GetBomMarginImpactAsync(MenuCodes.PurchaseMarginErosion, q, ct),
            msg => ErrorMessage = msg);

        await ReloadAsync();
        IsBootstrapping = false;
    }

    protected void OnBomGridInstance(DxGrid grid) => _bomGrid = grid;

    protected override PoInquiryQuery BuildQuery()
    {
        var q = base.BuildQuery();
        q.BaselineMonths = BaselineMonths;
        q.TargetMarginPct = TargetMarginPct;
        return q;
    }

    protected override void ApplyFiltersToGrids()
    {
        TradingDataSource.UpdateFilters(AppliedQuery);
        BomDataSource.UpdateFilters(AppliedQuery);
    }

    protected override Task ReloadGridsAsync()
    {
        Grid?.Reload();
        _bomGrid?.Reload();
        return Task.CompletedTask;
    }

    protected override async Task ReloadAsync()
    {
        await base.ReloadAsync();
        await LoadSummaryAsync();
    }

    private async Task LoadSummaryAsync()
    {
        SummaryLoading = true;
        try
        {
            var q = BuildQuery();
            q.WorkbenchPreset = null;
            var res = await Inquiry.GetMarginErosionSummaryAsync(MenuCodes.PurchaseMarginErosion, q);
            Summary = res.Succeeded && res.Data is not null ? res.Data : new PoMarginErosionSummary();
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
        await ReloadAsync();
    }

    protected void OnInlineSearchChanged(string? text) => SearchText = text;

    protected override void OpenFilterPopup()
    {
        base.OpenFilterPopup();
        DraftTargetMarginPct = TargetMarginPct;
        DraftBaselineMonths = BaselineMonths;
    }

    protected Task OnDraftItemChangedAsync(string? code)
    {
        DraftItemCode = Clean(code);
        return Task.CompletedTask;
    }

    protected async Task ApplyMarginFiltersAsync()
    {
        TargetMarginPct = DraftTargetMarginPct <= 0m ? 15m : DraftTargetMarginPct;
        BaselineMonths = DraftBaselineMonths <= 0 ? 3 : DraftBaselineMonths;
        await ApplyFiltersAsync();
    }

    protected async Task ClearMarginFiltersAsync()
    {
        TargetMarginPct = 15m;
        DraftTargetMarginPct = 15m;
        BaselineMonths = 3;
        DraftBaselineMonths = 3;
        WorkbenchPreset = PoInquiryWorkbenchPresets.AtRiskMargin;
        await ClearFiltersAsync();
        DateFrom = Dates.Now.Date.AddMonths(-6);
        await ReloadAsync();
    }

    protected Task OnMarginPresetAsync(string preset) =>
        TogglePresetAsync(preset, PoInquiryWorkbenchPresets.AtRiskMargin);

    protected async Task OnTradingButtonClick(SelectedButtonInfo<PoTradingMarginErosionRow> info)
    {
        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        if (mode == "REFRESH")
        {
            await ReloadAsync();
        }
        else if (mode == "EXPORT")
        {
            var extras = new[]
            {
                new KeyValuePair<string, string?>("targetMarginPct", TargetMarginPct.ToString("0.##")),
                new KeyValuePair<string, string?>("baselineMonths", BaselineMonths.ToString())
            };
            Navigation.NavigateTo(BuildExportUrl("/purchase/inquiry/margin-erosion/trading/export", extras), forceLoad: true);
        }
    }

    protected Task OnTradingActionClick(SelectedButtonInfo<PoTradingMarginErosionRow> info)
    {
        if (info.SelectedRow is null)
        {
            return Task.CompletedTask;
        }

        if (string.Equals(info.SelectedButton.Text, "HISTORY", StringComparison.OrdinalIgnoreCase))
        {
            Navigation.NavigateTo(QueryHelpers.AddQueryString("/purchase/inquiry/price-history", "itemCode", info.SelectedRow.ICode));
        }

        return Task.CompletedTask;
    }

    protected async Task OnBomButtonClick(SelectedButtonInfo<PoBomMarginImpactRow> info)
    {
        var mode = (info.SelectedButton.Text ?? string.Empty).ToUpperInvariant();
        if (mode == "REFRESH")
        {
            await ReloadAsync();
        }
        else if (mode == "EXPORT")
        {
            var extras = new[]
            {
                new KeyValuePair<string, string?>("targetMarginPct", TargetMarginPct.ToString("0.##")),
                new KeyValuePair<string, string?>("baselineMonths", BaselineMonths.ToString())
            };
            Navigation.NavigateTo(BuildExportUrl("/purchase/inquiry/margin-erosion/bom/export", extras), forceLoad: true);
        }
    }

    protected Task OnBomActionClick(SelectedButtonInfo<PoBomMarginImpactRow> info)
    {
        if (info.SelectedRow is null)
        {
            return Task.CompletedTask;
        }

        if (string.Equals(info.SelectedButton.Text, "DRIVER HIST", StringComparison.OrdinalIgnoreCase))
        {
            var target = info.SelectedRow.TopCostDriverItem ?? info.SelectedRow.ProdCode;
            Navigation.NavigateTo(QueryHelpers.AddQueryString("/purchase/inquiry/price-history", "itemCode", target));
        }

        return Task.CompletedTask;
    }
}
