using ErpWeb.Core.Inventory;
using ErpWeb.Core.Sales;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Sales.Analysis;

/// <summary>
/// Sales Price Realization, Spread &amp; Override Leakage Analysis — read-only commercial pricing
/// analytics over POSTED invoice lines with zero cost exposure.
/// </summary>
public partial class SaPriceRealizationAnalysis : SaAnalysisPageBase
{
    [Inject] protected IIvInventoryLookupService InventoryLookups { get; set; } = default!;

    protected string? ItemCode { get; set; }
    protected string? ClassCode { get; set; }
    protected string? Brand { get; set; }
    protected string? CustCode { get; set; }
    protected string? CustGroupCode { get; set; }
    protected string? SalesmanCode { get; set; }
    protected string? PricingSource { get; set; }
    protected bool OverridesOnly { get; set; }
    protected string? BranchCode { get; set; }
    protected int ActiveTabIndex { get; set; }

    protected IReadOnlyList<IvCodeLookupRow> ClassOptions { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> GroupOptions { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> SalesmanOptions { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> SourceOptions { get; } =
    [
        new() { Code = SaPriceAnalysisSourceFilters.CustomerItem, Desc = "Customer special price" },
        new() { Code = SaPriceAnalysisSourceFilters.CustomerPriceList, Desc = "Customer price list" },
        new() { Code = SaPriceAnalysisSourceFilters.CustomerGroupPriceList, Desc = "Customer group price list" },
        new() { Code = SaPriceAnalysisSourceFilters.ItemDefault, Desc = "Item default price" },
        new() { Code = SaPriceAnalysisSourceFilters.ManualOverride, Desc = "Manual override" },
        new() { Code = SaPriceAnalysisSourceFilters.ManualNoSystemSource, Desc = "Manual / unrecorded source" }
    ];

    protected SaPriceAnalysisResult? Result { get; set; }

    protected override async Task OnAnalysisInitializedAsync()
    {
        var classesTask = InventoryLookups.ListActiveClassesAsync();
        var groupsTask = CustLookups.ListGroupsForAssignmentAsync();
        var repsTask = CustLookups.ListSalesRepsForAssignmentAsync();

        await Task.WhenAll(classesTask, groupsTask, repsTask);

        var classes = await classesTask;
        ClassOptions = classes.Succeeded ? classes.Rows : [];
        GroupOptions = await groupsTask;
        SalesmanOptions = await repsTask;
    }

    protected Task OnItemCodeChangedAsync(string? code)
    {
        ItemCode = string.IsNullOrWhiteSpace(code) ? null : code.Trim();
        return Task.CompletedTask;
    }

    protected Task OnItemSelectedAsync(IvStockMasterLookupRow item)
    {
        ItemCode = item?.ICode;
        return Task.CompletedTask;
    }

    protected Task OnCustomerCodeChangedAsync(string? value)
    {
        CustCode = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return Task.CompletedTask;
    }

    protected async Task RunAsync()
    {
        if (IsLoading)
        {
            return;
        }

        IsLoading = true;
        LoadError = null;
        try
        {
            var result = await Analysis.GetPriceAnalysisAsync(BuildPriceQuery());
            if (!result.Succeeded)
            {
                LoadError = result.Message ?? "Unable to run price analysis.";
                Result = null;
                return;
            }

            Result = result.Data;
            HasRun = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    protected SaPriceAnalysisExportSection CurrentExportSection =>
        ActiveTabIndex switch
        {
            1 => SaPriceAnalysisExportSection.Salesmen,
            2 => SaPriceAnalysisExportSection.Customers,
            3 => SaPriceAnalysisExportSection.Sources,
            _ => SaPriceAnalysisExportSection.Items
        };

    protected string ExportUrl => BuildExportUrl("/sales/analysis/price-analysis/export",
    [
        new("itemCode", ItemCode),
        new("classCode", ClassCode),
        new("brand", Brand),
        new("custCode", CustCode),
        new("custGroupCode", CustGroupCode),
        new("salesmanCode", SalesmanCode),
        new("pricingSource", PricingSource),
        new("overridesOnly", OverridesOnly ? "true" : null),
        new("branchCode", BranchCode),
        new("exportSection", CurrentExportSection.ToString())
    ]);

    private SaPriceAnalysisQuery BuildPriceQuery() => new()
    {
        DateFrom = DateFrom,
        DateTo = DateTo,
        ItemCode = ItemCode,
        ClassCode = ClassCode,
        Brand = Brand,
        CustCode = CustCode,
        CustGroupCode = CustGroupCode,
        SalesmanCode = SalesmanCode,
        PricingSource = PricingSource,
        OverridesOnly = OverridesOnly,
        BranchCode = BranchCode,
        ExportSection = CurrentExportSection
    };
}
