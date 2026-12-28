using ErpWeb.Core.Purchase;
using Microsoft.AspNetCore.Mvc;

namespace ErpWeb.Purchase;

public static class PoCjExportEndpoints
{
    private const string XlsxMime = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public static IEndpointRouteBuilder MapPoCjExportEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/purchase/cj-certificates/export", ExportMasterAsync)
            .RequireAuthorization(ErpAuthPolicies.ErpAccess);

        endpoints.MapGet("/purchase/inquiry/cj5-report/export-quota", ExportQuotaAsync)
            .RequireAuthorization(ErpAuthPolicies.ErpAccess);

        endpoints.MapGet("/purchase/inquiry/cj5-report/export-jadual-c01", ExportJadualC01Async)
            .RequireAuthorization(ErpAuthPolicies.ErpAccess);

        endpoints.MapGet("/purchase/inquiry/cj5-report/export-classic-cj5", ExportClassicCj5Async)
            .RequireAuthorization(ErpAuthPolicies.ErpAccess);

        return endpoints;
    }

    private static async Task<IResult> ExportMasterAsync(
        [FromServices] IPoCjService cjService,
        [FromQuery] string? searchText,
        [FromQuery] string? statusFilter,
        [FromQuery] string? scheduleCode,
        [FromQuery] string? sortField,
        [FromQuery] bool sortDescending,
        CancellationToken cancellationToken)
    {
        var result = await cjService.ExportMasterExcelAsync(new PoCjSearchArgs
        {
            SearchText = searchText,
            StatusFilter = statusFilter,
            ScheduleCode = scheduleCode,
            SortField = sortField,
            SortDescending = sortDescending
        }, cancellationToken);

        if (!result.Succeeded || result.Value is null)
        {
            return result.ErrorKind == PoCjErrorKind.Authorization
                ? Results.Forbid()
                : Results.BadRequest(result.ErrorMessage ?? "Export failed.");
        }

        return Results.File(result.Value, XlsxMime, $"CJ5_Certificates_{DateTime.Now:yyMMddHHmmss}.xlsx");
    }

    private static async Task<IResult> ExportQuotaAsync(
        [FromServices] IPoCjReportService reportService,
        [FromQuery] string? searchText,
        [FromQuery] string? statusFilter,
        [FromQuery] string? scheduleCode,
        [FromQuery] string? cjNo,
        CancellationToken cancellationToken)
    {
        var result = await reportService.ExportQuotaSummaryExcelAsync(new PoCjQuotaFilter
        {
            SearchText = searchText,
            StatusFilter = statusFilter,
            ScheduleCode = scheduleCode,
            CjNo = cjNo
        }, cancellationToken);

        if (!result.Succeeded || result.Value is null)
        {
            return result.ErrorKind == PoCjErrorKind.Authorization
                ? Results.Forbid()
                : Results.BadRequest(result.ErrorMessage ?? "Export failed.");
        }

        return Results.File(result.Value, XlsxMime, $"CJ5_Quota_Summary_{DateTime.Now:yyMMddHHmmss}.xlsx");
    }

    private static async Task<IResult> ExportJadualC01Async(
        [FromServices] IPoCjReportService reportService,
        [FromQuery] string? cjNo,
        [FromQuery] int? relNo,
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] string? iCode,
        CancellationToken cancellationToken)
    {
        var filter = new PoCjStatementFilter
        {
            CjNo = cjNo ?? string.Empty,
            RelNo = relNo is > 0 ? relNo.Value : 1,
            DateFrom = dateFrom,
            DateTo = dateTo,
            ICodes = string.IsNullOrWhiteSpace(iCode) ? null : [iCode.Trim()]
        };

        var result = await reportService.ExportJadualC01ExcelAsync(filter, cancellationToken);
        if (!result.Succeeded || result.Value is null)
        {
            return result.ErrorKind == PoCjErrorKind.Authorization
                ? Results.Forbid()
                : Results.BadRequest(result.ErrorMessage ?? "Export failed.");
        }

        var safeCert = SanitizeFileToken(cjNo);
        return Results.File(result.Value, XlsxMime, $"Laporan_CJP_Jadual_C01_{safeCert}_{DateTime.Now:yyMMdd}.xlsx");
    }

    private static async Task<IResult> ExportClassicCj5Async(
        [FromServices] IPoCjReportService reportService,
        [FromQuery] string? cjNo,
        [FromQuery] int? relNo,
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] string? iCode,
        CancellationToken cancellationToken)
    {
        var filter = new PoCjStatementFilter
        {
            CjNo = cjNo ?? string.Empty,
            RelNo = relNo is > 0 ? relNo.Value : 1,
            DateFrom = dateFrom,
            DateTo = dateTo,
            ICodes = string.IsNullOrWhiteSpace(iCode) ? null : [iCode.Trim()]
        };

        var result = await reportService.ExportClassicCj5ExcelAsync(filter, cancellationToken);
        if (!result.Succeeded || result.Value is null)
        {
            return result.ErrorKind == PoCjErrorKind.Authorization
                ? Results.Forbid()
                : Results.BadRequest(result.ErrorMessage ?? "Export failed.");
        }

        var safeCert = SanitizeFileToken(cjNo);
        return Results.File(result.Value, XlsxMime, $"Penyata_CJ5_{safeCert}_{DateTime.Now:yyMMdd}.xlsx");
    }

    private static string SanitizeFileToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "CERT";
        }

        var chars = raw.Trim()
            .Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_')
            .ToArray();
        return new string(chars);
    }
}
