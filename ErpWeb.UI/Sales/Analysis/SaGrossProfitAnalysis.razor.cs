using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Sales.Analysis;

/// <summary>
/// Sales Gross Profit &amp; Margin Exception Analysis — read-only management inquiry over sealed
/// outbound COGS, return allocations, and posted linked CN/DN adjustments.
/// Gated by <c>SA_GROSS_PROFIT</c> <c>ACCESS</c> plus <c>VIEW_PROFIT</c> or <c>VIEW_COST</c>.
/// </summary>
public partial class SaGrossProfitAnalysis : SaAnalysisPageBase
{
    [Inject] protected IIvInventoryLookupService InventoryLookups { get; set; } = default!;
    [Inject] protected IAccessRightService AccessRights { get; set; } = default!;

    protected bool CanViewMargin { get; private set; }
    protected bool IsCheckingPermissions { get; private set; } = true;

    protected string? InvoiceNo { get; set; }
    protected string? CustCode { get; set; }
    protected string? ItemCode { get; set; }
    protected string? ClassCode { get; set; }
    protected string? SalesmanCode { get; set; }
    protected string? ProjId { get; set; }
    protected bool OverridesOnly { get; set; }
    protected SaGrossProfitExceptionMode ExceptionMode { get; set; } = SaGrossProfitExceptionMode.All;
    protected decimal? LowMarginThresholdPercent { get; set; } = SaGrossProfitAnalysisQuery.DefaultLowMarginThresholdPercent;
    protected int ActiveTabIndex { get; set; }

    protected IReadOnlyList<IvCodeLookupRow> ClassOptions { get; set; } = [];
    protected IReadOnlyList<IvCodeLookupRow> SalesmanOptions { get; set; } = [];
    protected IReadOnlyList<ExceptionModeOption> ExceptionOptions { get; } =
    [
        new(SaGrossProfitExceptionMode.All, "All lines"),
        new(SaGrossProfitExceptionMode.BelowCostOnly, "Below cost (GP < 0%)"),
        new(SaGrossProfitExceptionMode.LowMarginOnly, "Below target margin %"),
        new(SaGrossProfitExceptionMode.UnresolvedOnly, "Unresolved COGS / CN-DN only")
    ];

    protected SaGrossProfitAnalysisResult? Result { get; set; }

    protected override async Task OnAnalysisInitializedAsync()
    {
        try
        {
            var canProfitTask = AccessRights.CanAsync(MenuCodes.SalesGrossProfit, PermissionCodes.ViewProfit);
            var canCostTask = AccessRights.CanAsync(MenuCodes.SalesGrossProfit, PermissionCodes.ViewCost);
            await Task.WhenAll(canProfitTask, canCostTask);

            CanViewMargin = await canProfitTask || await canCostTask;
            if (!CanViewMargin)
            {
                return;
            }

            var classesTask = InventoryLookups.ListActiveClassesAsync();
            var repsTask = CustLookups.ListSalesRepsForAssignmentAsync();
            await Task.WhenAll(classesTask, repsTask);

            var classes = await classesTask;
            ClassOptions = classes.Succeeded ? classes.Rows : [];
            SalesmanOptions = await repsTask;
        }
        finally
        {
            IsCheckingPermissions = false;
        }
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

    protected async Task SetExceptionModeAndRunAsync(SaGrossProfitExceptionMode mode)
    {
        ExceptionMode = mode;
        await RunAsync();
    }

    protected async Task RunAsync()
    {
        if (IsLoading || !CanViewMargin)
        {
            return;
        }

        IsLoading = true;
        LoadError = null;
        try
        {
            var result = await Analysis.GetGrossProfitAnalysisAsync(BuildQuery());
            if (!result.Succeeded)
            {
                LoadError = result.Message ?? "Unable to run gross profit analysis.";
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

    protected SaGrossProfitExportSection CurrentExportSection =>
        ActiveTabIndex switch
        {
            1 => SaGrossProfitExportSection.Items,
            2 => SaGrossProfitExportSection.Categories,
            3 => SaGrossProfitExportSection.Customers,
            4 => SaGrossProfitExportSection.Salesmen,
            5 => SaGrossProfitExportSection.Projects,
            _ => SaGrossProfitExportSection.Lines
        };

    protected string ExportUrl => BuildExportUrl("/sales/analysis/gross-profit/export",
    [
        new("invoiceNo", InvoiceNo),
        new("custCode", CustCode),
        new("itemCode", ItemCode),
        new("classCode", ClassCode),
        new("salesmanCode", SalesmanCode),
        new("projId", ProjId),
        new("overridesOnly", OverridesOnly ? "true" : null),
        new("exceptionMode", ExceptionMode.ToString()),
        new("lowMarginThresholdPercent", (LowMarginThresholdPercent ?? SaGrossProfitAnalysisQuery.DefaultLowMarginThresholdPercent).ToString(System.Globalization.CultureInfo.InvariantCulture)),
        new("exportSection", CurrentExportSection.ToString())
    ]);

    protected static string StatusBadgeClass(string status) =>
        status switch
        {
            "Below Cost" => "sa-gp-badge sa-gp-badge--danger",
            "Low Margin" => "sa-gp-badge sa-gp-badge--warn",
            "Healthy" => "sa-gp-badge sa-gp-badge--ok",
            _ => "sa-gp-badge sa-gp-badge--muted"
        };

    protected static string StatusIconClass(string status) =>
        status switch
        {
            "Below Cost" => "fa-solid fa-triangle-exclamation",
            "Low Margin" => "fa-solid fa-circle-exclamation",
            "Healthy" => "fa-solid fa-circle-check",
            _ => "fa-solid fa-hourglass-half"
        };

    private SaGrossProfitAnalysisQuery BuildQuery() => new()
    {
        DateFrom = DateFrom,
        DateTo = DateTo,
        InvoiceNo = InvoiceNo,
        CustCode = CustCode,
        ItemCode = ItemCode,
        ClassCode = ClassCode,
        SalesmanCode = SalesmanCode,
        ProjId = ProjId,
        OverridesOnly = OverridesOnly,
        ExceptionMode = ExceptionMode,
        LowMarginThresholdPercent = LowMarginThresholdPercent ?? SaGrossProfitAnalysisQuery.DefaultLowMarginThresholdPercent,
        ExportSection = CurrentExportSection
    };

    protected sealed record ExceptionModeOption(SaGrossProfitExceptionMode Value, string Label);
}
