using System.Globalization;
using System.Text;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using Microsoft.AspNetCore.Mvc;

namespace ErpWeb.Sales;

/// <summary>
/// CSV export for the three Sales Analysis screens (sales-analysis Phase 1).
///
/// Each handler calls the SAME <see cref="ISaSalesAnalysisService"/> method the grid calls, with the
/// same query object, so a downloaded file can never disagree with what is on screen (R9). The
/// permission check also lives in the service, so an export can never widen access (R7).
/// </summary>
public static class SaAnalysisExportEndpoints
{
    public static IEndpointRouteBuilder MapSaAnalysisExportEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/sales/analysis/summary/export", ExportSummaryAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/sales/analysis/attainment/export", ExportAttainmentAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/sales/analysis/qt-conversion/export", ExportQtConversionAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/sales/analysis/by-item/export", ExportByItemAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/sales/analysis/by-category/export", ExportByCategoryAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/sales/analysis/by-warehouse/export", ExportByWarehouseAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/sales/analysis/price-analysis/export", ExportPriceAnalysisAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/sales/analysis/gross-profit/export", ExportGrossProfitAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        return endpoints;
    }

    private static async Task<IResult> ExportSummaryAsync(
        [AsParameters] SaSalesAnalysisExportRequest request,
        [FromServices] ISaSalesAnalysisService analysis,
        CancellationToken cancellationToken)
    {
        var result = await analysis.GetSalesSummaryAsync(request.ToQuery(), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var data = result.Data!;
        var rows = new List<string[]>
        {
            new[] { "Key", "Description", "Invoice count", "Invoice total", "Gross amount", "Tax amount", "Share %" }
        };

        rows.AddRange(data.Rows.Select(x => new[]
        {
            x.Key,
            x.Description ?? string.Empty,
            x.InvoiceCount.ToString(CultureInfo.InvariantCulture),
            Money(x.InvoiceTotal),
            Money(x.GrossAmount),
            Money(x.TaxAmount),
            Percent(x.SharePercent)
        }));

        rows.Add(
        [
            "TOTAL", string.Empty,
            data.Totals.InvoiceCount.ToString(CultureInfo.InvariantCulture),
            Money(data.Totals.InvoiceTotal),
            Money(data.Totals.GrossAmount),
            Money(data.Totals.TaxAmount),
            "100"
        ]);

        // Period chips are posted INV / CN / DN over the same range. CN and DN are stored positive and
        // netted once here (R3) — the file must show the same Net Sales Amount the screen shows.
        rows.Add([]);
        rows.Add(["Period", "Count", "Amount", string.Empty, string.Empty, string.Empty, string.Empty]);
        rows.Add(["Posted invoices", data.Totals.InvoiceCount.ToString(CultureInfo.InvariantCulture), Money(data.Totals.InvoiceTotal), string.Empty, string.Empty, string.Empty, string.Empty]);
        rows.Add(["Posted credit notes", data.Totals.CreditNoteCount.ToString(CultureInfo.InvariantCulture), Money(data.Totals.CreditNoteTotal), string.Empty, string.Empty, string.Empty, string.Empty]);
        rows.Add(["Posted debit notes", data.Totals.DebitNoteCount.ToString(CultureInfo.InvariantCulture), Money(data.Totals.DebitNoteTotal), string.Empty, string.Empty, string.Empty, string.Empty]);
        rows.Add(["Net sales amount", string.Empty, Money(data.Totals.NetSalesAmount), string.Empty, string.Empty, string.Empty, string.Empty]);

        return Csv(rows, "SaSalesSummary");
    }

    private static async Task<IResult> ExportAttainmentAsync(
        [AsParameters] SaSalesAnalysisExportRequest request,
        [FromServices] ISaSalesAnalysisService analysis,
        CancellationToken cancellationToken)
    {
        var result = await analysis.GetSalesRepAttainmentAsync(request.ToQuery(), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var rows = new List<string[]>
        {
            new[] { "Sales rep", "Name", "Actual", "Target", "Attainment %", "Months with target" }
        };

        rows.AddRange((result.Data ?? []).Select(x => new[]
        {
            x.Code,
            x.Name ?? string.Empty,
            Money(x.ActualAmount),
            Money(x.TargetAmount),
            // R2/M2: no target means N/A — never a divide-by-zero "0".
            x.AttainmentPercent is decimal percent ? Percent(percent) : "N/A",
            x.MonthsWithTarget.ToString(CultureInfo.InvariantCulture)
        }));

        return Csv(rows, "SaSalesRepAttainment");
    }

    private static async Task<IResult> ExportQtConversionAsync(
        [AsParameters] SaSalesAnalysisExportRequest request,
        [FromServices] ISaSalesAnalysisService analysis,
        CancellationToken cancellationToken)
    {
        var result = await analysis.GetQtConversionAsync(request.ToQuery(), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var data = result.Data!;
        var rows = new List<string[]>
        {
            new[] { "Bucket", "Count", "Amount" }
        };

        rows.Add(Bucket("Total", data.Total));
        rows.Add(Bucket("Open", data.Open));
        rows.Add(Bucket("Won", data.Won));
        rows.Add(Bucket("Lost", data.Lost));
        rows.Add(Bucket("Expired", data.Expired));
        rows.Add(Bucket("Cancelled", data.Cancelled));
        rows.Add(["Win rate %", string.Empty, data.WinRatePercent is decimal rate ? Percent(rate) : "N/A"]);

        rows.Add([]);
        rows.Add(["Lost reason", "Count", "Amount"]);
        rows.AddRange(data.LostReasons.Select(x => new[]
        {
            x.Reason,
            x.Count.ToString(CultureInfo.InvariantCulture),
            Money(x.Amount)
        }));

        if (data.BySalesRep.Count > 0)
        {
            rows.Add([]);
            rows.Add(["Sales rep", "Total count", "Total amount", "Won count", "Won amount", "Lost count", "Lost amount", "Win rate %"]);
            rows.AddRange(data.BySalesRep.Select(x => new[]
            {
                x.SalesRep,
                x.Total.Count.ToString(CultureInfo.InvariantCulture),
                Money(x.Total.Amount),
                x.Won.Count.ToString(CultureInfo.InvariantCulture),
                Money(x.Won.Amount),
                x.Lost.Count.ToString(CultureInfo.InvariantCulture),
                Money(x.Lost.Amount),
                x.WinRatePercent is decimal repRate ? Percent(repRate) : "N/A"
            }));
        }

        return Csv(rows, "SaQtConversion");
    }

    private static async Task<IResult> ExportByItemAsync(
        [AsParameters] SaSalesAnalysisExportRequest request,
        [FromServices] ISaSalesAnalysisService analysis,
        CancellationToken cancellationToken) =>
        await ExportDetailAsync(request.ToQuery(), analysis, MenuCodes.SalesByItem, SaSalesDetailDimension.Item, "Item", cancellationToken);

    private static async Task<IResult> ExportByCategoryAsync(
        [AsParameters] SaSalesAnalysisExportRequest request,
        [FromServices] ISaSalesAnalysisService analysis,
        CancellationToken cancellationToken) =>
        await ExportDetailAsync(request.ToQuery(), analysis, MenuCodes.SalesByCategory, SaSalesDetailDimension.Category, "Category", cancellationToken);

    private static async Task<IResult> ExportByWarehouseAsync(
        [AsParameters] SaSalesAnalysisExportRequest request,
        [FromServices] ISaSalesAnalysisService analysis,
        CancellationToken cancellationToken) =>
        await ExportDetailAsync(request.ToQuery(), analysis, MenuCodes.SalesByWarehouse, SaSalesDetailDimension.Warehouse, "Warehouse", cancellationToken);

    private static async Task<IResult> ExportDetailAsync(
        SaSalesAnalysisQuery query,
        ISaSalesAnalysisService analysis,
        string menuCode,
        SaSalesDetailDimension dimension,
        string keyCaption,
        CancellationToken cancellationToken)
    {
        var result = await analysis.GetSalesDetailAsync(menuCode, query, dimension, cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var includeUom = dimension == SaSalesDetailDimension.Item;
        var rows = new List<string[]>
        {
            includeUom
                ? new[] { keyCaption, "Description", "Std UOM", "Std Qty", "Amount (Base)", "Net amount (Base)", "Tax (Base)", "Monetary discount (Base)", "ASP (Base)" }
                : new[] { keyCaption, "Description", "Qty", "Amount (Base)", "Net amount (Base)", "Tax (Base)", "Monetary discount (Base)", "ASP (Base)" }
        };
        rows.AddRange((result.Data ?? []).Select(x => includeUom
            ? new[]
            {
                x.Key,
                x.Description ?? string.Empty,
                x.Uom ?? string.Empty,
                Qty(x.Qty),
                Money(x.Amount),
                Money(x.NetAmount),
                Money(x.TaxAmount),
                Money(x.Discount),
                x.Asp.ToString("0.####", CultureInfo.InvariantCulture)
            }
            : new[]
            {
                x.Key,
                x.Description ?? string.Empty,
                Qty(x.Qty),
                Money(x.Amount),
                Money(x.NetAmount),
                Money(x.TaxAmount),
                Money(x.Discount),
                x.Asp.ToString("0.####", CultureInfo.InvariantCulture)
            }));

        return Csv(rows, $"SaSalesBy{dimension}");
    }

    private static async Task<IResult> ExportPriceAnalysisAsync(
        [AsParameters] SaPriceAnalysisExportRequest request,
        [FromServices] ISaSalesAnalysisService analysis,
        CancellationToken cancellationToken)
    {
        var query = request.ToQuery();
        var result = await analysis.GetPriceAnalysisAsync(query, cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var data = result.Data ?? new SaPriceAnalysisResult();
        var rows = new List<string[]>();

        switch (query.ExportSection)
        {
            case SaPriceAnalysisExportSection.Salesmen:
                rows.Add(["Salesperson", "Name", "Total lines", "Overridden lines", "Override %", "Override give-away (Base)", "Discount give-away (Base)", "Override markup (Base)", "Net billed (Base)", "Top override reason"]);
                rows.AddRange(data.BySalesman.Select(x => new[]
                {
                    x.Key,
                    x.Name ?? string.Empty,
                    x.TotalLines.ToString(CultureInfo.InvariantCulture),
                    x.OverriddenLines.ToString(CultureInfo.InvariantCulture),
                    Percent(x.OverridePercent),
                    Money(x.DownwardOverrideGiveawayBaseAmount),
                    Money(x.DiscountGiveawayBaseAmount),
                    Money(x.UpwardOverrideGainBaseAmount),
                    Money(x.NetBilledBaseAmount),
                    x.TopOverrideReason ?? string.Empty
                }));
                return Csv(rows, "SaPriceLeakageBySalesman");

            case SaPriceAnalysisExportSection.Customers:
                rows.Add(["Customer", "Customer name", "Total lines", "Overridden lines", "Override %", "Override give-away (Base)", "Discount give-away (Base)", "Override markup (Base)", "Net billed (Base)", "Top override reason"]);
                rows.AddRange(data.ByCustomer.Select(x => new[]
                {
                    x.Key,
                    x.Name ?? string.Empty,
                    x.TotalLines.ToString(CultureInfo.InvariantCulture),
                    x.OverriddenLines.ToString(CultureInfo.InvariantCulture),
                    Percent(x.OverridePercent),
                    Money(x.DownwardOverrideGiveawayBaseAmount),
                    Money(x.DiscountGiveawayBaseAmount),
                    Money(x.UpwardOverrideGainBaseAmount),
                    Money(x.NetBilledBaseAmount),
                    x.TopOverrideReason ?? string.Empty
                }));
                return Csv(rows, "SaPriceLeakageByCustomer");

            case SaPriceAnalysisExportSection.Sources:
                rows.Add(["Effective price source", "Lines", "Line share %", "Net billed (Base)", "Amount share %"]);
                rows.AddRange(data.ByPricingSource.Select(x => new[]
                {
                    x.SourceLabel,
                    x.LineCount.ToString(CultureInfo.InvariantCulture),
                    Percent(x.LineSharePercent),
                    Money(x.NetBilledBaseAmount),
                    Percent(x.AmountSharePercent)
                }));
                return Csv(rows, "SaPricingSourceMix");

            default:
                rows.Add(["Item", "Description", "Category", "Brand", "Std UOM", "Default / Std UOM", "Paid qty", "FOC qty", "Min paid", "Paid ASP", "Effective ASP", "Max paid", "Spread %", "Realization %", "Override %", "Customers", "Net billed (Base)"]);
                rows.AddRange(data.Items.Select(x => new[]
                {
                    x.ICode,
                    x.IDesc ?? string.Empty,
                    x.ClassCode ?? string.Empty,
                    x.Brand ?? string.Empty,
                    x.StdUom ?? string.Empty,
                    OptPrice(x.CurrentDefaultPricePerStdUom),
                    Qty(x.PaidStdQty),
                    Qty(x.FocStdQty),
                    OptPrice(x.MinPaidBaseUnitPrice),
                    OptPrice(x.PaidAspBase),
                    OptPrice(x.EffectiveAspBase),
                    OptPrice(x.MaxPaidBaseUnitPrice),
                    x.PriceSpreadPercent is decimal sp ? Percent(sp) : string.Empty,
                    x.RealizationVsDefaultPercent is decimal rz ? Percent(rz) : string.Empty,
                    Percent(x.OverrideLinePercent),
                    x.CustomerCount.ToString(CultureInfo.InvariantCulture),
                    Money(x.NetBilledBaseAmount)
                }));
                return Csv(rows, "SaItemPriceRealization");
        }
    }

    private static string OptPrice(decimal? value) =>
        value is decimal v ? v.ToString("0.####", CultureInfo.InvariantCulture) : string.Empty;

    private static async Task<IResult> ExportGrossProfitAsync(
        [AsParameters] SaGrossProfitExportRequest request,
        [FromServices] ISaSalesAnalysisService analysis,
        CancellationToken cancellationToken)
    {
        var query = request.ToQuery();
        var result = await analysis.GetGrossProfitAnalysisAsync(query, cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var data = result.Data ?? new SaGrossProfitAnalysisResult();
        if (query.ExportSection != SaGrossProfitExportSection.Lines)
        {
            var (sourceRows, caption, prefix, includeUom) = query.ExportSection switch
            {
                SaGrossProfitExportSection.Items => (data.ByItem, "Item", "SaGrossProfitByItem", true),
                SaGrossProfitExportSection.Categories => (data.ByCategory, "Category", "SaGrossProfitByCategory", false),
                SaGrossProfitExportSection.Customers => (data.ByCustomer, "Customer", "SaGrossProfitByCustomer", false),
                SaGrossProfitExportSection.Salesmen => (data.BySalesman, "Salesperson", "SaGrossProfitBySalesman", false),
                _ => (data.ByProject, "Project ID", "SaGrossProfitByProject", false)
            };

            var rollupCsv = new List<string[]>
            {
                includeUom
                    ? [caption, "Description", "Std UOM", "Resolved qty", "Resolved lines", "Below-cost lines", "Unresolved lines", "Net sales (Base)", "COGS (Base)", "Gross profit (Base)", "GP %"]
                    : [caption, "Description", "Resolved lines", "Below-cost lines", "Unresolved lines", "Net sales (Base)", "COGS (Base)", "Gross profit (Base)", "GP %"]
            };

            rollupCsv.AddRange(sourceRows.Select(x => includeUom
                ? new[]
                {
                    x.Key,
                    x.Description ?? string.Empty,
                    x.Uom ?? string.Empty,
                    Qty(x.Qty),
                    x.ResolvedLineCount.ToString(CultureInfo.InvariantCulture),
                    x.BelowCostLineCount.ToString(CultureInfo.InvariantCulture),
                    x.UnresolvedLineCount.ToString(CultureInfo.InvariantCulture),
                    Money(x.NetSales),
                    Money(x.Cogs),
                    Money(x.GrossProfit),
                    x.GrossMarginPercent is decimal gpPct ? Percent(gpPct) : string.Empty
                }
                : new[]
                {
                    x.Key,
                    x.Description ?? string.Empty,
                    x.ResolvedLineCount.ToString(CultureInfo.InvariantCulture),
                    x.BelowCostLineCount.ToString(CultureInfo.InvariantCulture),
                    x.UnresolvedLineCount.ToString(CultureInfo.InvariantCulture),
                    Money(x.NetSales),
                    Money(x.Cogs),
                    Money(x.GrossProfit),
                    x.GrossMarginPercent is decimal aggregatePct ? Percent(aggregatePct) : string.Empty
                }));

            return Csv(rollupCsv, prefix);
        }

        var lineCsv = new List<string[]>
        {
            new[] { "Status", "Date", "Invoice", "Line", "Customer", "Customer name", "Item", "Description", "Std UOM", "Std qty", "Unit net (Base)", "Unit cost (Base)", "Net sales (Base)", "COGS (Base)", "Gross profit (Base)", "GP %", "Salesperson", "Project", "Override?", "Override reason", "COGS owner type", "COGS owner no." }
        };

        lineCsv.AddRange(data.Lines.Select(x => new[]
        {
            x.MarginStatus,
            x.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            x.Invoice,
            x.InvoiceLine.ToString(CultureInfo.InvariantCulture),
            x.Customer,
            x.CustomerName ?? string.Empty,
            x.Item,
            x.ItemDescription ?? string.Empty,
            x.StdUom ?? string.Empty,
            Qty(x.Qty),
            OptPrice(x.UnitNetSales),
            OptPrice(x.UnitCogs),
            Money(x.NetSales),
            x.Cogs is decimal cogs ? Money(cogs) : string.Empty,
            x.GrossProfit is decimal gp ? Money(gp) : string.Empty,
            x.GrossMarginPercent is decimal gm ? Percent(gm) : string.Empty,
            x.SalesmanCode ?? string.Empty,
            x.ProjId ?? string.Empty,
            x.HasPriceOverride ? "Yes" : "No",
            x.OverrideReason ?? string.Empty,
            x.CogsOwnerType,
            x.CogsOwnerNo
        }));

        return Csv(lineCsv, "SaGrossProfitLines");
    }

    private static string[] Bucket(string name, SaQtConversionBucket bucket) =>
        [name, bucket.Count.ToString(CultureInfo.InvariantCulture), Money(bucket.Amount)];    private static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Qty(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Percent(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static IResult ToProblem(IvMasterErrorCode code, string? message) =>
        code switch
        {
            IvMasterErrorCode.AccessDenied => Results.Forbid(),
            IvMasterErrorCode.InvalidScope =>
                Results.BadRequest(message ?? "Invalid company context."),
            _ => Results.BadRequest(message ?? "Export failed.")
        };

    private static IResult Csv(List<string[]> rows, string filePrefix)
    {
        var builder = new StringBuilder();
        foreach (var row in rows)
        {
            builder.AppendLine(string.Join(',', row.Select(Escape)));
        }

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(builder.ToString())).ToArray();
        return Results.File(
            bytes,
            "text/csv",
            $"{filePrefix}_{DateTime.Now:yyMMddHHmmss}.csv");
    }

    /// <summary>
    /// RFC 4180 escaping: quote a field when it holds a comma, quote or newline, and double any embedded
    /// quote. Grouping keys are customer-controlled text, so this is not optional.
    /// </summary>
    private static string Escape(string? value)
    {
        var text = value ?? string.Empty;
        if (text.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            return text;
        }

        return $"\"{text.Replace("\"", "\"\"")}\"";
    }

    /// <summary>
    /// Minimal API <see cref="AsParametersAttribute"/> treats non-nullable value-type properties as
    /// required query parameters even when they have property initializers, so every optional export
    /// filter must be nullable here and materialized with defaults via <see cref="ToQuery"/>.
    /// </summary>
    private sealed class SaSalesAnalysisExportRequest
    {
        public DateTime? DateFrom { get; set; }
        public DateTime? DateTo { get; set; }
        public SaSalesSummaryDimension? Dimension { get; set; }
        public string? SalesmanCode { get; set; }
        public string? CustCode { get; set; }
        public string? AreaCode { get; set; }
        public string? IndustryCode { get; set; }
        public string? ChannelCode { get; set; }
        public string? CustType { get; set; }
        public string? CustGroupCode { get; set; }
        public string? CustSource { get; set; }
        public string? BranchCode { get; set; }
        public bool? GroupQtBySalesRep { get; set; }
        public string? ItemCode { get; set; }
        public string? Warehouse { get; set; }
        public string? ClassCode { get; set; }

        public SaSalesAnalysisQuery ToQuery() => new()
        {
            DateFrom = DateFrom,
            DateTo = DateTo,
            Dimension = Dimension ?? SaSalesSummaryDimension.Salesman,
            SalesmanCode = SalesmanCode,
            CustCode = CustCode,
            AreaCode = AreaCode,
            IndustryCode = IndustryCode,
            ChannelCode = ChannelCode,
            CustType = CustType,
            CustGroupCode = CustGroupCode,
            CustSource = CustSource,
            BranchCode = BranchCode,
            GroupQtBySalesRep = GroupQtBySalesRep ?? false,
            ItemCode = ItemCode,
            Warehouse = Warehouse,
            ClassCode = ClassCode
        };
    }

    private sealed class SaPriceAnalysisExportRequest
    {
        public DateTime? DateFrom { get; set; }
        public DateTime? DateTo { get; set; }
        public string? ItemCode { get; set; }
        public string? ClassCode { get; set; }
        public string? Brand { get; set; }
        public string? CustCode { get; set; }
        public string? CustGroupCode { get; set; }
        public string? SalesmanCode { get; set; }
        public string? PricingSource { get; set; }
        public bool? OverridesOnly { get; set; }
        public string? BranchCode { get; set; }
        public SaPriceAnalysisExportSection? ExportSection { get; set; }

        public SaPriceAnalysisQuery ToQuery() => new()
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
            OverridesOnly = OverridesOnly ?? false,
            BranchCode = BranchCode,
            ExportSection = ExportSection ?? SaPriceAnalysisExportSection.Items
        };
    }

    private sealed class SaGrossProfitExportRequest
    {
        public DateTime? DateFrom { get; set; }
        public DateTime? DateTo { get; set; }
        public string? InvoiceNo { get; set; }
        public string? CustCode { get; set; }
        public string? ItemCode { get; set; }
        public string? ClassCode { get; set; }
        public string? SalesmanCode { get; set; }
        public string? ProjId { get; set; }
        public bool? OverridesOnly { get; set; }
        public SaGrossProfitExceptionMode? ExceptionMode { get; set; }
        public decimal? LowMarginThresholdPercent { get; set; }
        public SaGrossProfitExportSection? ExportSection { get; set; }

        public SaGrossProfitAnalysisQuery ToQuery() => new()
        {
            DateFrom = DateFrom,
            DateTo = DateTo,
            InvoiceNo = InvoiceNo,
            CustCode = CustCode,
            ItemCode = ItemCode,
            ClassCode = ClassCode,
            SalesmanCode = SalesmanCode,
            ProjId = ProjId,
            OverridesOnly = OverridesOnly ?? false,
            ExceptionMode = ExceptionMode ?? SaGrossProfitExceptionMode.All,
            LowMarginThresholdPercent = LowMarginThresholdPercent ?? SaGrossProfitAnalysisQuery.DefaultLowMarginThresholdPercent,
            ExportSection = ExportSection ?? SaGrossProfitExportSection.Lines
        };
    }
}
