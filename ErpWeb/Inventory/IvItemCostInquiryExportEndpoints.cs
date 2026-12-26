using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using Microsoft.AspNetCore.Mvc;

namespace ErpWeb.Inventory;

/// <summary>
/// Protected Excel export endpoint for Item Cost Inquiry.
/// Requires <see cref="ErpAuthPolicies.ErpAccess"/> plus server-side <c>ACCESS</c>,
/// <c>VIEW_COST</c> and <c>EXPORT</c> on <see cref="MenuCodes.InventoryItemCostInquiry"/>.
/// Company, branch and permissions are never accepted from the query string.
/// </summary>
public static class IvItemCostInquiryExportEndpoints
{
    public static IEndpointRouteBuilder MapIvItemCostInquiryExportEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/inventory/item-cost-inquiry/export", ExportAsync)
            .RequireAuthorization(ErpAuthPolicies.ErpAccess);
        return endpoints;
    }

    private static async Task<IResult> ExportAsync(
        HttpContext httpContext,
        [FromServices] IItemCostInquiryService service,
        [FromQuery] string? itemCode,
        [FromQuery] DateTime? fromDate,
        [FromQuery] DateTime? toDate,
        [FromQuery] string? baseUom = null,
        [FromQuery] string? warehouseCode = null,
        [FromQuery] string? documentFilter = null,
        [FromQuery] string? movementFilter = null,
        [FromQuery] string? costMethodFilter = null,
        [FromQuery] string? lotFilter = null,
        [FromQuery] bool correctionsOnly = false,
        [FromQuery] string? stamp = null,
        CancellationToken cancellationToken = default)
    {
        httpContext.Response.Headers.CacheControl = "no-store, no-cache";
        httpContext.Response.Headers.Pragma = "no-cache";

        if (string.IsNullOrWhiteSpace(itemCode) || fromDate is null || toDate is null)
        {
            return Results.BadRequest("Item code, from date and to date are required for export.");
        }

        var outcome = await service.ExportAsync(
            new ItemCostExportRequest(
                itemCode,
                fromDate.Value.Date,
                toDate.Value.Date,
                baseUom,
                warehouseCode,
                documentFilter,
                movementFilter,
                costMethodFilter,
                lotFilter,
                correctionsOnly,
                stamp),
            cancellationToken);

        if (!outcome.Succeeded || outcome.Data is null)
        {
            return outcome.StatusCode == ItemCostInquiryStatuses.AccessDenied
                ? Results.Forbid()
                : Results.BadRequest(outcome.Message ?? "Export failed.");
        }

        var bytes = BuildWorkbook(outcome.Data);
        var safeCode = SanitizeFileNameToken(outcome.Data.Applied.ItemCode);
        var fileName = $"ItemCostInquiry_{safeCode}_{outcome.Data.Applied.ToDate:yyyyMMdd}_{DateTime.UtcNow:HHmmss}.xlsx";
        return Results.File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            fileName);
    }

    internal static byte[] BuildWorkbook(ItemCostExportData data)
    {
        var applied = data.Applied;
        var summary = data.Summary;

        var contextRows = new List<(string Label, string Value)>
        {
            ("Report", "Item Cost Inquiry"),
            ("Company / Branch", $"{applied.CompanyCode} / {applied.BranchCode}"),
            ("Item / UOM", string.IsNullOrWhiteSpace(applied.ItemDescription)
                ? $"{applied.ItemCode} ({applied.BaseUom})"
                : $"{applied.ItemCode} — {applied.ItemDescription} ({applied.BaseUom})"),
            ("Date range", $"{applied.FromDate:dd/MM/yyyy} to {applied.ToDate:dd/MM/yyyy} ({summary.HistoryLabel})"),
            ("Currency / Cost method", $"{summary.CurrencyCode} · {summary.PrimaryCostMethodLabel}"),
            ("Valuation / Period status", $"{summary.StatusBadge} · {summary.PeriodStatusLabel}"),
            ("Branch opening (whole branch)", $"{summary.OpeningQty:0.######} {applied.BaseUom} · {FormatMoney(summary.OpeningValue, summary.CurrencySymbol)}"),
            ("Branch closing (whole branch)", $"{summary.ClosingQty:0.######} {applied.BaseUom} · {FormatMoney(summary.ClosingValue, summary.CurrencySymbol)}"),
            ("Branch physical vs ledger", $"Physical {summary.PhysicalQty:0.######} vs Ledger {summary.ClosingQty:0.######} (Diff {summary.QtyDifference:+0.######;-0.######;0})"),
            ("Filters applied", applied.HasDisplayFilters
                ? $"Showing {data.Rows.Count} of {data.TotalBranchMovements} movements (branch balances above cover the whole branch). {DescribeFilters(applied)}"
                : $"None — all {data.Rows.Count} branch movements included."),
            ("Time zone / Data timestamp", $"{data.TimeZoneLabel} ({data.TimeZoneId}) · {data.DataTimestampLocal:dd/MM/yyyy HH:mm:ss}"),
            ("Support reference", summary.SupportReference)
        };

        var headers = new[]
        {
            "Effective date/time",
            "Posted date/time",
            "Cost revised date/time",
            "Time zone",
            "Transaction type",
            "Transaction type code",
            "Movement",
            "Document",
            "Line",
            "Warehouse",
            "Lot",
            "Cost method",
            "Qty in",
            "Qty out",
            "Signed qty",
            "Signed value",
            "Unit cost",
            "Qty after (branch)",
            "Value after (branch)",
            "Revision / note",
            "Trigger document",
            "Anchor fact ID",
            "Original posting ID"
        };

        using var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new Workbook();
            var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
            var sheetData = new SheetData();
            worksheetPart.Worksheet = new Worksheet(sheetData);

            var sheets = workbookPart.Workbook.AppendChild(new Sheets());
            sheets.Append(new Sheet
            {
                Id = workbookPart.GetIdOfPart(worksheetPart),
                SheetId = 1,
                Name = "Item Cost Inquiry"
            });

            uint rowIndex = 1;
            foreach (var (label, value) in contextRows)
            {
                sheetData.Append(CreateRow(rowIndex++,
                [
                    SafeText(label),
                    SafeText(value)
                ]));
            }

            // Blank separator row before movement table.
            sheetData.Append(CreateRow(rowIndex++, [IvInquiryExportWorkbook.CellText(string.Empty)]));

            // Movement table headers.
            sheetData.Append(CreateRow(rowIndex++, headers.Select(SafeText).ToArray()));

            foreach (var row in data.Rows)
            {
                sheetData.Append(CreateRow(rowIndex++,
                [
                    SafeText(row.EffectiveAt.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture)),
                    SafeText(row.OriginalPostedAtLocal?.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture) ?? "Unavailable"),
                    SafeText(row.CostRevisedAtLocal?.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty),
                    SafeText(data.TimeZoneLabel),
                    SafeText(row.TransactionTypeLabel),
                    SafeText(row.TransactionTypeCode),
                    SafeText(row.MovementLabel),
                    SafeText(row.DocumentNo),
                    SafeText(row.DocumentLine),
                    SafeText(row.WarehouseCode),
                    SafeText(row.LotNo),
                    SafeText(row.CostMethodLabel),
                    IvInquiryExportWorkbook.CellNumber(row.QtyIn),
                    IvInquiryExportWorkbook.CellNumber(row.QtyOut),
                    IvInquiryExportWorkbook.CellNumber(row.SignedQty),
                    IvInquiryExportWorkbook.CellNumber(row.SignedValue),
                    IvInquiryExportWorkbook.CellNumber(row.UnitCost),
                    IvInquiryExportWorkbook.CellNumber(row.BalanceQtyAfter),
                    IvInquiryExportWorkbook.CellNumber(row.BalanceValueAfter),
                    SafeText(row.RevisionSummary ?? row.StatusNote),
                    SafeText(row.TriggerDocumentRef),
                    IvInquiryExportWorkbook.CellNumber(row.AnchorFactId),
                    IvInquiryExportWorkbook.CellNumber(row.OriginalStockPostingId)
                ]));
            }

            workbookPart.Workbook.Save();
        }

        return stream.ToArray();
    }

    internal static string SanitizeExcelText(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var first = value[0];
        return first is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n'
            ? "'" + value
            : value;
    }

    private static Cell SafeText(string? value) =>
        IvInquiryExportWorkbook.CellText(SanitizeExcelText(value));

    private static string DescribeFilters(ItemCostAppliedFilters f)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(f.WarehouseCode)) parts.Add($"Warehouse={f.WarehouseCode}");
        if (!string.IsNullOrWhiteSpace(f.DocumentFilter)) parts.Add($"Document={f.DocumentFilter}");
        if (!string.IsNullOrWhiteSpace(f.MovementFilter)) parts.Add($"Movement={f.MovementFilter}");
        if (!string.IsNullOrWhiteSpace(f.CostMethodFilter)) parts.Add($"Method={f.CostMethodFilter}");
        if (!string.IsNullOrWhiteSpace(f.LotFilter)) parts.Add($"Lot={f.LotFilter}");
        if (f.CorrectionsOnly) parts.Add("CorrectionsOnly=Yes");
        return string.Join("; ", parts);
    }

    private static string FormatMoney(decimal? value, string symbol) =>
        value is decimal v ? $"{symbol}{v.ToString("N6", CultureInfo.InvariantCulture)}" : "Unavailable";

    private static string SanitizeFileNameToken(string raw)
    {
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
                sb.Append(ch);
        }
        return sb.Length > 0 ? sb.ToString() : "Item";
    }

    private static Row CreateRow(uint index, Cell[] cells)
    {
        var row = new Row { RowIndex = index };
        for (var i = 0; i < cells.Length; i++)
        {
            cells[i].CellReference = $"{GetColumnName(i + 1)}{index}";
            row.Append(cells[i]);
        }
        return row;
    }

    private static string GetColumnName(int columnNumber)
    {
        var name = string.Empty;
        while (columnNumber > 0)
        {
            var remainder = (columnNumber - 1) % 26;
            name = (char)('A' + remainder) + name;
            columnNumber = (columnNumber - 1) / 26;
        }
        return name;
    }
}
