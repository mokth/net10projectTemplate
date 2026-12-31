using System.Globalization;
using System.Text;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Inventory;
using Microsoft.AspNetCore.Mvc;

namespace ErpWeb.Purchase;

/// <summary>
/// CSV export for the Purchase Inquiry screens (Phase 1).
///
/// Each handler calls the SAME <see cref="IPoPurchaseInquiryService"/> method the grid calls, with the
/// same applied filter (never the grid's current page) and a zero-based <c>Skip</c> + the row-cap
/// <c>Take</c>. The ACCESS check lives in the service, so an export can never widen access — exactly
/// the Sales Inquiry pattern. A result set larger than the cap is refused, never truncated.
/// </summary>
public static class PoInquiryExportEndpoints
{
    private const int MaxExportRows = IvInquiryExportWorkbook.MaxExportRows;

    public static IEndpointRouteBuilder MapPoInquiryExportEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/purchase/inquiry/po-outstanding/export", ExportPoOutstandingAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/pr-status/export", ExportPrStatusAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/supplier/export", ExportSupplierTransactionsAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/supplier-history/export", ExportSupplierHistoryAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/invoices/export", ExportInvoicesAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/cdn/export", ExportCdnAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/document-relationship/export", ExportDocumentRelationshipAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/einvoice/export", ExportEInvoiceAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/einvoice-reconciliation/export", ExportEInvoiceReconciliationAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/price-history/export", ExportPriceHistoryAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/cost-variance/export", ExportCostVarianceAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/price-analysis/creep/export", ExportPriceCreepAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/price-analysis/suppliers/export", ExportSupplierBenchmarkAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/margin-erosion/trading/export", ExportTradingMarginErosionAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/margin-erosion/bom/export", ExportBomMarginImpactAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/matching/export", ExportMatchingAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/delivery-performance/export", ExportDeliveryPerformanceLinesAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/delivery-performance/summary/export", ExportDeliveryPerformanceSummaryAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/workbench/pr-export", ExportWorkbenchPrAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/workbench/overdue-export", ExportWorkbenchOverdueAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/workbench/due-export", ExportWorkbenchDueSoonAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapGet("/purchase/inquiry/workbench/rni-export", ExportWorkbenchRniAsync).RequireAuthorization(ErpAuthPolicies.ErpAccess);
        PoSupplierPerformanceExportEndpoints.Map(endpoints);
        return endpoints;
    }

    private static async Task<IResult> ExportPoOutstandingAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetPoOutstandingAsync(
            MenuCodes.PurchaseOrderOutstanding, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[] { "PO no.", "Rev", "Date", "Status", "Supplier", "Supplier name", "Buyer",
             "Line", "Item", "Description", "Ordered", "Received", "Returned", "Invoiced", "Invoiceable",
             "Balance", "Net received", "Purchase UOM", "Outstanding net", "Currency", "ETA", "Days overdue", "Warehouse" }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.PoNo,
            x.PoRelNo.ToString(CultureInfo.InvariantCulture),
            x.PoDate is DateTime pd ? Date(pd) : string.Empty,
            x.Status ?? string.Empty,
            x.VendCode ?? string.Empty,
            x.VendName ?? string.Empty,
            x.Buyer ?? string.Empty,
            x.Line.ToString(CultureInfo.InvariantCulture),
            x.ICode ?? string.Empty,
            x.IDesc ?? string.Empty,
            Qty(x.PoPurQty),
            Qty(x.RecvQty),
            Qty(x.ReturnQty),
            Qty(x.InvoicedQty),
            Qty(x.InvoiceableQty),
            Qty(x.BalanceQty),
            Qty(x.NetReceivedQty),
            x.PurchaseUom ?? string.Empty,
            Money(x.OutstandingValue),
            x.Currency ?? string.Empty,
            x.EtaDate is DateTime eta ? Date(eta) : string.Empty,
            x.DaysOverdue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            x.ToWarehouse ?? string.Empty
        }));

        return Csv(rows, "PoOrderOutstanding");
    }

    private static async Task<IResult> ExportWorkbenchPrAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        [FromServices] IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (!configuration.GetValue<bool>("Features:ProcurementWorkbench"))
        {
            return Results.Problem("Procurement Workbench is not enabled.", statusCode: StatusCodes.Status404NotFound);
        }

        query.WorkbenchPreset = PoInquiryWorkbenchPresets.Unconverted;
        var result = await inquiry.GetPrStatusAsync(MenuCodes.PurchaseWorkbench, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[] { "PR no.", "Date", "Status", "Requester", "Line", "Item", "Description", "Purchase qty", "Consumed", "Remaining", "Supplier", "Warehouse", "ETA", "Linked POs" }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.PrNo, Date(x.CreateDt), x.HeaderStatus ?? string.Empty, x.Requester ?? string.Empty,
            x.Line.ToString(CultureInfo.InvariantCulture), x.ICode ?? string.Empty, x.IDesc ?? string.Empty,
            Qty(x.PurchaseQty), Qty(x.ConsumedQty), Qty(x.RemainingQty), x.VendorCd ?? string.Empty,
            x.ToWarehouse ?? string.Empty, x.EtaDt is DateTime eta ? Date(eta) : string.Empty,
            x.LinkedPoNos ?? string.Empty
        }));

        return Csv(rows, "PoProcurementWorkbenchOpenPr");
    }

    private static async Task<IResult> ExportWorkbenchOverdueAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        [FromServices] IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (!configuration.GetValue<bool>("Features:ProcurementWorkbench"))
        {
            return Results.Problem("Procurement Workbench is not enabled.", statusCode: StatusCodes.Status404NotFound);
        }

        query.WorkbenchPreset = PoInquiryWorkbenchPresets.Overdue;
        var result = await inquiry.GetPoOutstandingAsync(MenuCodes.PurchaseWorkbench, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[] { "PO no.", "Revision", "Supplier", "Supplier name", "Buyer", "Line", "Item", "Description", "Balance", "Current revision ETA", "Days overdue", "Warehouse" }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.PoNo, x.PoRelNo.ToString(CultureInfo.InvariantCulture), x.VendCode ?? string.Empty,
            x.VendName ?? string.Empty, x.Buyer ?? string.Empty, x.Line.ToString(CultureInfo.InvariantCulture),
            x.ICode ?? string.Empty, x.IDesc ?? string.Empty, Qty(x.BalanceQty),
            x.EtaDate is DateTime eta ? Date(eta) : string.Empty,
            x.DaysOverdue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty, x.ToWarehouse ?? string.Empty
        }));

        return Csv(rows, "PoProcurementWorkbenchOverdue");
    }

    private static async Task<IResult> ExportWorkbenchDueSoonAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        [FromServices] IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (!configuration.GetValue<bool>("Features:ProcurementWorkbench"))
        {
            return Results.Problem("Procurement Workbench is not enabled.", statusCode: StatusCodes.Status404NotFound);
        }

        var result = await inquiry.GetPoDueSoonAsync(MenuCodes.PurchaseWorkbench, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[] { "PO no.", "Revision", "Supplier", "Supplier name", "Buyer", "Line", "Item", "Description", "Balance", "Current revision ETA", "Warehouse" }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.PoNo, x.PoRelNo.ToString(CultureInfo.InvariantCulture), x.VendCode ?? string.Empty,
            x.VendName ?? string.Empty, x.Buyer ?? string.Empty, x.Line.ToString(CultureInfo.InvariantCulture),
            x.ICode ?? string.Empty, x.IDesc ?? string.Empty, Qty(x.BalanceQty),
            x.EtaDate is DateTime eta ? Date(eta) : string.Empty, x.ToWarehouse ?? string.Empty
        }));

        return Csv(rows, "PoProcurementWorkbenchDueSoon");
    }

    private static async Task<IResult> ExportWorkbenchRniAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        [FromServices] IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (!configuration.GetValue<bool>("Features:ProcurementWorkbench"))
        {
            return Results.Problem("Procurement Workbench is not enabled.", statusCode: StatusCodes.Status404NotFound);
        }

        query.WorkbenchPreset = PoInquiryWorkbenchPresets.ReceivedNotInvoiced;
        var result = await inquiry.GetPoMatchingAsync(MenuCodes.PurchaseWorkbench, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[] { "PO no.", "Revision", "Supplier", "Buyer", "Line", "Item", "Description", "Net received", "Invoiceable", "Status", "Current revision ETA", "Warehouse" }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.PoNo, x.PoRelNo.ToString(CultureInfo.InvariantCulture), x.VendCode ?? string.Empty,
            x.Buyer ?? string.Empty, x.Line.ToString(CultureInfo.InvariantCulture), x.ICode ?? string.Empty,
            x.IDesc ?? string.Empty, Qty(x.NetReceivedQty), Qty(x.InvoiceableQty), x.MatchingStatus,
            x.EtaDate is DateTime eta ? Date(eta) : string.Empty, x.ToWarehouse ?? string.Empty
        }));

        return Csv(rows, "PoProcurementWorkbenchReceivedNotInvoiced");
    }

    private static async Task<IResult> ExportPrStatusAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetPrStatusAsync(MenuCodes.PurchasePrStatus, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[] { "PR no.", "Date", "Status", "Requester", "Dept", "Line", "Item", "Description",
             "Purchase qty", "Consumed", "Remaining", "Linked POs", "Vendor", "Warehouse", "ETA", "Line status" }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.PrNo,
            Date(x.CreateDt),
            x.HeaderStatus ?? string.Empty,
            x.Requester ?? string.Empty,
            x.DeptCode ?? string.Empty,
            x.Line.ToString(CultureInfo.InvariantCulture),
            x.ICode ?? string.Empty,
            x.IDesc ?? string.Empty,
            Qty(x.PurchaseQty),
            Qty(x.ConsumedQty),
            Qty(x.RemainingQty),
            x.LinkedPoNos ?? string.Empty,
            x.VendorCd ?? string.Empty,
            x.ToWarehouse ?? string.Empty,
            x.EtaDt is DateTime eta ? Date(eta) : string.Empty,
            x.LineStatus ?? string.Empty
        }));

        return Csv(rows, "PoPrStatus");
    }

    private static async Task<IResult> ExportSupplierTransactionsAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetSupplierTransactionsAsync(
            MenuCodes.PurchaseSupplierTransaction, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[] { "Doc type", "Doc no.", "Doc date", "Supplier", "Supplier name", "Buyer", "Status", "Amount", "PO rev", "Extra" }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.DocType,
            x.DocNo,
            Date(x.DocDate),
            x.SuppCode ?? string.Empty,
            x.SuppName ?? string.Empty,
            x.Buyer ?? string.Empty,
            x.Status ?? string.Empty,
            Money(x.TotAmnt),
            x.PoRelNo?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            x.Extra ?? string.Empty
        }));

        return Csv(rows, "PoSupplierTransactions");
    }

    private static async Task<IResult> ExportSupplierHistoryAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetSupplierPurchaseHistoryAsync(
            MenuCodes.PurchaseSupplierTransaction, query.ToQuery(), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var rows = new List<string[]>
        {
            new[] { "Period", "Invoices", "Invoice total", "Credit notes", "Credit total", "Debit notes", "Debit total", "Net purchase" }
        };
        rows.AddRange((result.Data ?? []).Select(x => new[]
        {
            x.Period,
            x.InvoiceCount.ToString(CultureInfo.InvariantCulture),
            Money(x.InvoiceTotal),
            x.CreditNoteCount.ToString(CultureInfo.InvariantCulture),
            Money(x.CreditNoteTotal),
            x.DebitNoteCount.ToString(CultureInfo.InvariantCulture),
            Money(x.DebitNoteTotal),
            Money(x.NetPurchase)
        }));

        return Csv(rows, "PoSupplierPurchaseHistory");
    }

    private static async Task<IResult> ExportInvoicesAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetInvoiceInquiryAsync(
            MenuCodes.PurchaseInvoiceInquiry, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[] { "Doc no.", "Date", "Type", "Status", "Supplier", "Supplier name", "Amount", "Tax", "Currency", "External doc", "Location", "Posted" }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.DocNo,
            Date(x.DocDate),
            x.Type,
            x.Status ?? string.Empty,
            x.VendorCode ?? string.Empty,
            x.VendorName ?? string.Empty,
            Money(x.TotAmnt),
            Money(x.Taxes),
            x.Currency ?? string.Empty,
            x.ExternalDocNo ?? string.Empty,
            x.LocationCode ?? string.Empty,
            x.PostedDate is DateTime pd ? Date(pd) : string.Empty
        }));

        return Csv(rows, "PoInvoiceInquiry");
    }

    private static async Task<IResult> ExportCdnAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetCdnInquiryAsync(MenuCodes.PurchaseCdnInquiry, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[] { "Doc no.", "Date", "Type", "Status", "Invoice no.", "Supplier", "Supplier name", "Amount", "Return stock", "VR batch", "Tax group" }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.DocNo,
            Date(x.DocDate),
            x.Type,
            x.Status ?? string.Empty,
            x.InvNo ?? string.Empty,
            x.VendorCode ?? string.Empty,
            x.VendorName ?? string.Empty,
            Money(x.TotAmnt),
            x.ReturnStock ? "Yes" : "No",
            x.VrBatchNo ?? string.Empty,
            x.TaxGrCode ?? string.Empty
        }));

        return Csv(rows, "PoCdnInquiry");
    }

    private static async Task<IResult> ExportDocumentRelationshipAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetDocumentRelationshipAsync(
            MenuCodes.PurchaseDocRelationship, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[] { "Relationship", "Source doc", "Target doc", "Qty", "Related PO", "Related PR", "Doc date", "Supplier", "Supplier name" }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.Relation,
            x.SourceDocNo ?? string.Empty,
            x.TargetDocNo ?? string.Empty,
            Qty(x.Qty),
            x.RelatedPoNo ?? string.Empty,
            x.RelatedPrNo ?? string.Empty,
            x.DocDate is DateTime dd ? Date(dd) : string.Empty,
            x.VendCode ?? string.Empty,
            x.VendName ?? string.Empty
        }));

        return Csv(rows, "PoDocumentRelationship");
    }

    private static async Task<IResult> ExportEInvoiceAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetSbEInvoiceStatusAsync(
            MenuCodes.PurchaseSbEInvoiceInquiry, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[] { "Doc type", "Doc no.", "Date", "Supplier", "Supplier name", "Status", "Status label", "UUID", "Submission ID", "Latest submission" }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.DocType,
            x.DocNo,
            Date(x.DocDate),
            x.VendorCode ?? string.Empty,
            x.VendorName ?? string.Empty,
            x.IrbmStatus ?? string.Empty,
            x.StatusLabel,
            x.IrbmUuid ?? string.Empty,
            x.IrbmSubmitId ?? string.Empty,
            x.LatestSubmissionStatus ?? string.Empty
        }));

        return Csv(rows, "PoSbEInvoiceStatus");
    }

    private static async Task<IResult> ExportEInvoiceReconciliationAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetSbEInvoiceReconciliationAsync(
            MenuCodes.PurchaseSbEInvoiceInquiry, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[] { "Doc type", "Doc no.", "ERP status", "ERP UUID", "Registry status", "Finding" }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.DocType,
            x.DocNo,
            x.ErpStatus ?? string.Empty,
            x.ErpUuid ?? string.Empty,
            x.RegistryStatus ?? string.Empty,
            x.Finding
        }));

        return Csv(rows, "PoSbEInvoiceReconciliation");
    }

    private static async Task<IResult> ExportPriceHistoryAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetPurchasePriceHistoryAsync(
            MenuCodes.PurchasePriceHistory, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[]
            {
                "Date", "Invoice", "Supplier", "Supplier name", "Item", "Description", "PO no.",
                "Qty", "UOM", "Unit price", "Discount", "CN Adj.", "Net unit",
                "Std Qty", "Std UOM", "Net / Std", "Currency", "Rate", "Local amount", "MYR / Std"
            }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            Date(x.DocDate),
            x.DocNo,
            x.VendorCode ?? string.Empty,
            x.VendorName ?? string.Empty,
            x.ICode ?? string.Empty,
            x.IDesc ?? string.Empty,
            x.PoNo ?? string.Empty,
            Qty(x.Qty),
            x.Uom ?? string.Empty,
            Qty(x.UnitPrice),
            Money(x.ItemDiscAmount),
            Money(x.CreditNoteAdjustment),
            x.NetUnitPrice is decimal nup ? Qty(nup) : string.Empty,
            x.EffectiveStdQty is decimal sq ? Qty(sq) : string.Empty,
            x.StdUom ?? string.Empty,
            x.NetStdUnitPrice is decimal nsp ? Qty(nsp) : string.Empty,
            x.Currency ?? string.Empty,
            Qty(x.CurrRate),
            x.LocalAmount is decimal la ? Money(la) : string.Empty,
            x.LocalNetStdUnitPrice is decimal lns ? Qty(lns) : string.Empty
        }));

        return Csv(rows, "PoPurchasePriceHistory");
    }

    private static async Task<IResult> ExportCostVarianceAsync(
        [AsParameters] PurchaseCostInquiryExportRequest request,
        [FromServices] IPurchaseCostInquiryService costInquiry,
        CancellationToken cancellationToken)
    {
        var query = request.ToQuery();
        query.Skip = 0;
        query.Take = MaxExportRows;
        var result = await costInquiry.SearchAuthorizedAsync(
            MenuCodes.PurchaseCostVariance, query, cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[]
            {
                "PI Date", "Invoice", "PI Line", "Supplier", "Supplier Name", "PO No.", "PO Rev", "PO Line",
                "Item", "Settled Base Qty", "PO Curr", "PO Provisional Cost",
                "GR Receipt Cost (MYR)", "PI Actual Cost (MYR)", "PPV Variance (MYR)",
                "Landed Cost (MYR)", "Effective Landed / Std (MYR)",
                "Capitalized Stock Var (MYR)", "Consumed Var (MYR)", "Cost Method", "Status"
            }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            Date(x.PiDate),
            x.PiDocNo,
            x.PiLineNo.ToString(CultureInfo.InvariantCulture),
            x.VendorCode,
            x.VendorName ?? string.Empty,
            x.PoNo,
            x.PoRelNo?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            x.PoLineNo?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            x.ItemCode,
            Qty(x.SettledBaseQty),
            x.CurrencyCode ?? string.Empty,
            x.PoProvisionalCost is decimal prov ? Money(prov) : string.Empty,
            Money(x.GrReceiptCost),
            Money(x.PiActualCost),
            Money(x.PiVariance),
            Money(x.LandedCost),
            x.EffectiveLandedUnitCost is decimal eluc ? Qty(eluc) : string.Empty,
            Money(x.InventoryCapitalizedVariance),
            Money(x.ConsumedVariance),
            x.CostMethod,
            x.ValuationStatus
        }));

        return Csv(rows, "PoCostVariance");
    }

    private static async Task<IResult> ExportPriceCreepAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetPriceCreepWatchlistAsync(
            MenuCodes.PurchasePriceAnalysis, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[]
            {
                "Item", "Description", "Std UOM", "Period Qty", "Prior Avg (MYR)", "Current Avg (MYR)",
                "Unit Delta (MYR)", "Change %", "Est. MYR Spend Impact", "Period Spend (MYR)",
                "Top Supplier", "Top Supplier Name", "Supplier Count", "Latest PI Date"
            }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.ICode,
            x.IDesc ?? string.Empty,
            x.StdUom,
            Qty(x.PeriodStdQty),
            x.PriorWeightedAvgMyr is decimal pa ? Qty(pa) : string.Empty,
            Qty(x.CurrentWeightedAvgMyr),
            x.UnitDeltaMyr is decimal ud ? Qty(ud) : string.Empty,
            x.ChangePct is decimal cp ? Money(cp) : string.Empty,
            x.EstimatedSpendImpactMyr is decimal imp ? Money(imp) : string.Empty,
            Money(x.PeriodSpendMyr),
            x.TopSupplierCode ?? string.Empty,
            x.TopSupplierName ?? string.Empty,
            x.SupplierCount.ToString(CultureInfo.InvariantCulture),
            Date(x.LatestDocDate)
        }));

        return Csv(rows, "PoPriceCreepWatchlist");
    }

    private static async Task<IResult> ExportSupplierBenchmarkAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetSupplierPriceBenchmarkAsync(
            MenuCodes.PurchasePriceAnalysis, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[]
            {
                "Item", "Description", "Supplier", "Supplier Name", "Lowest Avg", "Std UOM",
                "W.Avg MYR/Std", "Latest MYR/Std", "Latest Date", "Min MYR/Std", "Max MYR/Std",
                "Agreed Currency", "Agreed Price", "Price Tolerance %", "Lead Time (Days)", "Pay Term",
                "Purchased Std Qty", "Total Spend (MYR)", "Invoice Lines"
            }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.ICode,
            x.IDesc ?? string.Empty,
            x.VendorCode,
            x.VendorName ?? string.Empty,
            x.IsLowestAvgInItem ? "Y" : "N",
            x.StdUom,
            x.WeightedAvgLocalStdUnitPrice is decimal wa ? Qty(wa) : string.Empty,
            x.LatestLocalStdUnitPrice is decimal la ? Qty(la) : string.Empty,
            x.LatestDocDate is DateTime ld ? Date(ld) : string.Empty,
            x.MinLocalStdUnitPrice is decimal mn ? Qty(mn) : string.Empty,
            x.MaxLocalStdUnitPrice is decimal mx ? Qty(mx) : string.Empty,
            x.AgreedCurrency ?? string.Empty,
            x.AgreedUnitPrice is decimal ap ? Qty(ap) : string.Empty,
            x.PriceTolerancePct is decimal pt ? Money(pt) : string.Empty,
            x.LeadTimeDays?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            x.PayTerm ?? string.Empty,
            Qty(x.PurchasedStdQty),
            Money(x.TotalSpendMyr),
            x.InvoiceLineCount.ToString(CultureInfo.InvariantCulture)
        }));

        return Csv(rows, "PoSupplierPriceBenchmark");
    }

    private static async Task<IResult> ExportTradingMarginErosionAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetTradingMarginErosionAsync(
            MenuCodes.PurchaseMarginErosion, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[]
            {
                "Alert", "Item", "Description", "Std UOM", "Effective Selling (MYR)",
                "Latest Purchase Cost (MYR)", "Prior Cost (MYR)", "Cost Change %",
                "Gross Margin (MYR)", "Gross Margin %", "Prior Margin %", "Margin Drop (pts)",
                "Latest Supplier", "Latest PI Date"
            }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.AlertLevel,
            x.ICode,
            x.IDesc ?? string.Empty,
            x.StdUom,
            Qty(x.EffectiveSellingPriceMyr),
            Qty(x.LatestPurchaseCostMyr),
            x.PriorPurchaseCostMyr is decimal pc ? Qty(pc) : string.Empty,
            x.CostChangePct is decimal cc ? Money(cc) : string.Empty,
            Qty(x.CurrentGrossMarginMyr),
            Money(x.CurrentGrossMarginPct),
            x.PriorGrossMarginPct is decimal pm ? Money(pm) : string.Empty,
            x.MarginDropPts is decimal dp ? Money(dp) : string.Empty,
            x.LatestSupplierCode ?? string.Empty,
            Date(x.LatestPurchaseDate)
        }));

        return Csv(rows, "PoTradingMarginErosion");
    }

    private static async Task<IResult> ExportBomMarginImpactAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetBomMarginImpactAsync(
            MenuCodes.PurchaseMarginErosion, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[]
            {
                "Alert", "Finished Good", "Description", "BOM Definition", "Base UOM",
                "FG Selling (MYR)", "Current BOM Mat Cost (MYR)", "Prior BOM Mat Cost (MYR)",
                "BOM Delta (MYR)", "BOM Delta %", "Material Margin %",
                "Top Cost Driver", "Driver Delta (MYR)", "Priced Components", "Total Components"
            }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.AlertLevel,
            x.ProdCode,
            x.ProdDesc ?? string.Empty,
            x.DefinitionCode,
            x.BaseUom ?? string.Empty,
            x.FgSellingPriceMyr is decimal fs ? Qty(fs) : string.Empty,
            Qty(x.CurrentBomMaterialCostMyr),
            x.PriorBomMaterialCostMyr is decimal pb ? Qty(pb) : string.Empty,
            x.BomCostDeltaMyr is decimal bd ? Qty(bd) : string.Empty,
            x.BomCostChangePct is decimal bc ? Money(bc) : string.Empty,
            x.FgMaterialMarginPct is decimal fm ? Money(fm) : string.Empty,
            x.TopCostDriverItem ?? string.Empty,
            x.TopCostDriverDeltaMyr is decimal td ? Qty(td) : string.Empty,
            x.PricedComponents.ToString(CultureInfo.InvariantCulture),
            x.TotalComponents.ToString(CultureInfo.InvariantCulture)
        }));

        return Csv(rows, "PoBomMarginImpact");
    }

    private static async Task<IResult> ExportMatchingAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        var result = await inquiry.GetPoMatchingAsync(
            MenuCodes.PurchaseMatching, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[]
            {
                "PO no.", "Rev", "Date", "Supplier", "Item", "Ordered", "Received", "Invoiced", "Balance",
                "PO amount", "Received amount", "Invoice amount", "Qty variance", "Status",
                "Price mismatch", "Multi INV", "Multi GR", "Warehouse"
            }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.PoNo,
            x.PoRelNo.ToString(CultureInfo.InvariantCulture),
            x.PoDate is DateTime pd ? Date(pd) : string.Empty,
            x.VendCode ?? string.Empty,
            x.ICode ?? string.Empty,
            Qty(x.PoPurQty),
            Qty(x.NetReceivedQty),
            Qty(x.InvoicedQty),
            Qty(x.BalanceQty),
            Money(x.PoAmount),
            Money(x.ReceivedAmount),
            Money(x.InvoiceAmount),
            Qty(x.QtyVariance),
            x.MatchingStatus,
            x.PriceMismatch ? "Y" : "N",
            x.HasMultipleInvoices ? "Y" : "N",
            x.HasMultipleGRs ? "Y" : "N",
            x.ToWarehouse ?? string.Empty
        }));

        return Csv(rows, "PoMatching");
    }

    private static async Task<IResult> ExportDeliveryPerformanceLinesAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query.WorkbenchPreset))
        {
            query.WorkbenchPreset = PoInquiryWorkbenchPresets.AllOpen;
        }

        var result = await inquiry.GetDeliveryPerformanceLinesAsync(
            MenuCodes.PurchaseDeliveryPerformance, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[]
            {
                "Supplier", "Name", "PO no.", "Rev", "PO date", "Line", "Item", "Description",
                "PO qty", "Received", "Outstanding", "Expected", "First GRN", "Last GRN", "Fully received",
                "Days late", "Completion days late", "Delivery status", "OTIF result", "On-time qty", "Late qty",
                "Buyer", "Warehouse"
            }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.SuppCode ?? string.Empty,
            x.SuppName ?? string.Empty,
            x.PoNo,
            x.PoRelNo.ToString(CultureInfo.InvariantCulture),
            x.PoDate is DateTime poDate ? Date(poDate) : string.Empty,
            x.Line.ToString(CultureInfo.InvariantCulture),
            x.ICode ?? string.Empty,
            x.IDesc ?? string.Empty,
            Qty(x.PoPurQty),
            Qty(x.NetReceivedQty),
            Qty(x.BalanceQty),
            x.EtaDate is DateTime eta ? Date(eta) : string.Empty,
            x.FirstGrnDate is DateTime first ? Date(first) : string.Empty,
            x.LastGrnDate is DateTime last ? Date(last) : string.Empty,
            x.FullyReceivedDate is DateTime fully ? Date(fully) : string.Empty,
            x.DaysLate?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            x.CompletionDaysLate?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            x.DeliveryStatus,
            x.OtifResult,
            Qty(x.OnTimeReceivedQty),
            Qty(x.LateReceivedQty),
            x.Buyer ?? string.Empty,
            x.ToWarehouse ?? string.Empty
        }));

        return Csv(rows, "PoDeliveryPerformanceLines");
    }

    private static async Task<IResult> ExportDeliveryPerformanceSummaryAsync(
        [AsParameters] PoInquiryExportRequest query,
        [FromServices] IPoPurchaseInquiryService inquiry,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query.WorkbenchPreset))
        {
            query.WorkbenchPreset = PoInquiryWorkbenchPresets.AllOpen;
        }

        var result = await inquiry.GetDeliveryPerformanceSummaryAsync(
            MenuCodes.PurchaseDeliveryPerformance, ForExport(query), cancellationToken);
        if (!result.Succeeded)
        {
            return ToProblem(result.ErrorCode, result.Message);
        }

        var page = result.Data!;
        if (page.TotalCount > MaxExportRows)
        {
            return TooManyRows(page.TotalCount);
        }

        var rows = new List<string[]>
        {
            new[]
            {
                "Supplier", "Name", "Purchase orders", "Due lines", "OTIF lines", "OTIF %",
                "In-full lines", "In-full %", "Completed lines", "Completed on-time %",
                "Open overdue lines", "Avg completed days late", "Max completed days late"
            }
        };
        rows.AddRange(page.Rows.Select(x => new[]
        {
            x.SuppCode ?? string.Empty,
            x.SuppName ?? string.Empty,
            x.PurchaseOrderCount.ToString(CultureInfo.InvariantCulture),
            x.DueLines.ToString(CultureInfo.InvariantCulture),
            x.OtifLines.ToString(CultureInfo.InvariantCulture),
            x.OtifPct is decimal otifPct ? Money(otifPct) : string.Empty,
            x.InFullLines.ToString(CultureInfo.InvariantCulture),
            x.InFullPct is decimal inFullPct ? Money(inFullPct) : string.Empty,
            x.CompletedLines.ToString(CultureInfo.InvariantCulture),
            x.CompletedOnTimePct is decimal completedPct ? Money(completedPct) : string.Empty,
            x.OpenOverdueLines.ToString(CultureInfo.InvariantCulture),
            x.AvgCompletedDaysLate is decimal avg ? Money(avg) : string.Empty,
            x.MaxCompletedDaysLate?.ToString(CultureInfo.InvariantCulture) ?? string.Empty
        }));

        return Csv(rows, "PoDeliveryPerformanceSummary");
    }

    private static PoInquiryQuery ForExport(PoInquiryExportRequest request)
    {
        var query = request.ToQuery();
        query.Skip = 0;
        query.Take = MaxExportRows;
        return query;
    }

    internal sealed class PoInquiryExportRequest
    {
        public DateTime? DateFrom { get; set; }
        public DateTime? DateTo { get; set; }
        public string? SuppCode { get; set; }
        public string? BuyerCode { get; set; }
        public string? Status { get; set; }
        public string? Type { get; set; }
        public string? SearchText { get; set; }
        public string? BranchCode { get; set; }
        public string? ItemCode { get; set; }
        public string? Currency { get; set; }
        public string? Warehouse { get; set; }
        public string? DeliveryDateBasis { get; set; }
        public string? WorkbenchPreset { get; set; }
        public DateTime? AsOfDate { get; set; }
        public bool? NetCreditNotes { get; set; }
        public int? BaselineMonths { get; set; }
        public decimal? TargetMarginPct { get; set; }
        public int? Skip { get; set; }
        public int? Take { get; set; }

        public PoInquiryQuery ToQuery() => new()
        {
            DateFrom = DateFrom,
            DateTo = DateTo,
            SuppCode = SuppCode,
            BuyerCode = BuyerCode,
            Status = Status,
            Type = Type,
            SearchText = SearchText,
            BranchCode = BranchCode,
            ItemCode = ItemCode,
            Currency = Currency,
            Warehouse = Warehouse,
            DeliveryDateBasis = DeliveryDateBasis,
            WorkbenchPreset = WorkbenchPreset,
            AsOfDate = AsOfDate,
            NetCreditNotes = NetCreditNotes ?? false,
            BaselineMonths = BaselineMonths ?? 3,
            TargetMarginPct = TargetMarginPct ?? 15m,
            Skip = Skip ?? 0,
            Take = Take ?? 0
        };
    }

    private sealed class PurchaseCostInquiryExportRequest
    {
        public DateTime? DateFrom { get; set; }
        public DateTime? DateTo { get; set; }
        public string? VendorCode { get; set; }
        public string? PoNo { get; set; }
        public string? ItemCode { get; set; }
        public string? PiDocNo { get; set; }
        public string? Preset { get; set; }
        public bool? IncludeUnresolvedRows { get; set; }
        public int? Skip { get; set; }
        public int? Take { get; set; }

        public PurchaseCostInquiryQuery ToQuery() => new()
        {
            DateFrom = DateFrom,
            DateTo = DateTo,
            VendorCode = VendorCode,
            PoNo = PoNo,
            ItemCode = ItemCode,
            PiDocNo = PiDocNo,
            Preset = Preset,
            IncludeUnresolvedRows = IncludeUnresolvedRows ?? true,
            Skip = Skip ?? 0,
            Take = Take ?? 50
        };
    }

    private static IResult TooManyRows(int total) =>
        Results.BadRequest(
            $"Export is limited to {MaxExportRows:N0} rows. Refine the filters and try again. Matched: {total:N0}.");

    private static IResult ToProblem(IvMasterErrorCode code, string? message) =>
        code switch
        {
            IvMasterErrorCode.AccessDenied => Results.Forbid(),
            IvMasterErrorCode.InvalidScope => Results.BadRequest(message ?? "Invalid company context."),
            _ => Results.BadRequest(message ?? "Export failed.")
        };

    private static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Qty(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Date(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static IResult Csv(List<string[]> rows, string filePrefix)
    {
        var builder = new StringBuilder();
        foreach (var row in rows)
        {
            builder.AppendLine(string.Join(',', row.Select(Escape)));
        }

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(builder.ToString())).ToArray();
        return Results.File(bytes, "text/csv", $"{filePrefix}_{DateTime.Now:yyMMddHHmmss}.csv");
    }

    private static string Escape(string? value)
    {
        var text = value ?? string.Empty;
        if (text.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            return text;
        }

        return $"\"{text.Replace("\"", "\"\"")}\"";
    }
}
