using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml.Spreadsheet;
using ErpWeb.Core.Reporting;
using ErpWeb.Inventory;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ErpWeb.Reporting;

public static class DynamicReportingEndpoints
{
    public const long MaxRenderPostBytes = 64 * 1024; // 64 KiB

    private static readonly JsonSerializerOptions FilterJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        MaxDepth = 16
    };

    public static void AddDynamicReporting(this IServiceCollection services, FileSystemReportCatalogService sharedCatalog)
    {
        services.TryAddSingleton<IDynamicReportTemplateCatalog>(sharedCatalog);
        services.TryAddSingleton<IDynamicReportLayoutValidator, DynamicReportLayoutValidator>();
        services.TryAddScoped<IDynamicReportAuthorization, DynamicReportAuthorization>();
        services.TryAddScoped<IDynamicReportViewReader, DynamicReportViewReader>();
        services.TryAddScoped<IDynamicReportLookupService, DynamicReportLookupService>();
        services.TryAddScoped<IDynamicReportService, DynamicReportService>();
    }

    public static void MapDynamicReportingEndpoints(this WebApplication app)
    {
        app.MapGet("/reporting/dynamic/antiforgery", HandleAntiforgeryTokenAsync)
            .RequireAuthorization(ErpAuthPolicies.ErpAccess);

        app.MapPost("/reporting/dynamic/{module}/{reportId}/render", HandleRenderAsync)
            .RequireAuthorization(ErpAuthPolicies.ErpAccess);
    }

    internal static IResult HandleAntiforgeryTokenAsync(
        HttpContext context,
        IDynamicReportFeatureGuard featureGuard,
        IAntiforgery antiforgery)
    {
        ApplySecurityHeaders(context);

        if (!featureGuard.IsEnabled)
        {
            return Results.NotFound(new { error = "Dynamic reporting is disabled." });
        }

        if (!IsSameOriginRequest(context))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var tokens = antiforgery.GetAndStoreTokens(context);
        return Results.Ok(new
        {
            fieldName = tokens.FormFieldName,
            requestToken = tokens.RequestToken
        });
    }

    internal static async Task<IResult> HandleRenderAsync(
        HttpContext context,
        string module,
        string reportId,
        IAntiforgery antiforgery,
        IDynamicReportService dynamicReports,
        IReportRenderService renderer,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("ErpWeb.Reporting.Dynamic");
        ApplySecurityHeaders(context);

        if (!IsSameOriginRequest(context))
        {
            logger.LogWarning("Dynamic report render blocked by same-origin check for {Module}/{ReportId}. SecFetchSite={SecFetchSite} Origin={Origin} Host={Host}",
                module, reportId, context.Request.Headers["Sec-Fetch-Site"].ToString(), context.Request.Headers.Origin.ToString(), context.Request.Host.ToString());
            return Results.Problem(title: "Forbidden", detail: "Cross-origin report request rejected.", statusCode: StatusCodes.Status403Forbidden);
        }

        if (context.Request.ContentLength is > MaxRenderPostBytes)
        {
            return Results.Problem(title: "Payload Too Large", detail: "Report request exceeds size limit.", statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        if (!context.Request.HasFormContentType)
        {
            logger.LogWarning("Dynamic report render rejected: missing form content type ({ContentType}).", context.Request.ContentType);
            return Results.BadRequest("Form submission is required.");
        }

        try
        {
            await antiforgery.ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException ex)
        {
            logger.LogWarning("Dynamic report render rejected: antiforgery validation failed ({Message}).", ex.Message);
            return Results.BadRequest("Invalid or expired antiforgery token. Refresh the page and try again.");
        }

        IFormCollection form;
        try
        {
            form = await context.Request.ReadFormAsync(ct);
        }
        catch (InvalidDataException)
        {
            return Results.BadRequest("Invalid form payload.");
        }

        var mode = form["mode"].ToString().Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(mode))
        {
            mode = "print";
        }

        if (mode is not ("print" or "pdf" or "xlsx" or "csv"))
        {
            return Results.BadRequest("Unsupported render mode.");
        }

        var rowVersion = form["rowVersion"].ToString().Trim();
        var filtersJson = form["filtersJson"].ToString();
        if (Encoding.UTF8.GetByteCount(filtersJson) > DynamicReportIdentifiers.MaxFilterPayloadBytes)
        {
            return Results.BadRequest("Filter payload exceeds the maximum allowed size.");
        }

        List<DynamicReportFilterInput> filters;
        if (string.IsNullOrWhiteSpace(filtersJson))
        {
            filters = [];
        }
        else
        {
            try
            {
                filters = JsonSerializer.Deserialize<List<DynamicReportFilterInput>>(filtersJson, FilterJsonOptions) ?? [];
            }
            catch (JsonException)
            {
                return Results.BadRequest("Invalid filter payload format.");
            }
        }

        var runRequest = new DynamicReportRunRequest
        {
            ReportId = reportId,
            RowVersion = rowVersion,
            Filters = filters
        };

        if (mode is "xlsx" or "csv")
        {
            return await HandleGridExportAsync(module, reportId, mode, runRequest, dynamicReports, context.User, ct);
        }

        var versionText=form["layoutVersionId"].ToString();
        ReportPublishedLayout? version=null;
        ReportLayoutCentreService? centre=null;
        string? canonicalModule=null, versionTarget=null;
        if(!string.IsNullOrWhiteSpace(versionText))
        {
            if(!Guid.TryParse(versionText,out var versionId)||versionId==Guid.Empty||
                !DynamicReportModules.TryResolve(module,out var moduleInfo)||!DynamicReportIdentifiers.TryNormalizeReportId(reportId,out var normalized))
                return Results.BadRequest("Invalid report layout version.");
            canonicalModule=moduleInfo.Module;
            versionTarget="D:"+normalized;
            centre=context.RequestServices.GetRequiredService<ReportLayoutCentreService>();
            try { version=await centre.PublishedAsync(context.User,canonicalModule,versionTarget,versionId,ct); }
            catch(UnauthorizedAccessException) { return Results.StatusCode(403); }
            catch(InvalidDataException) { return Results.Conflict("Published layout is unavailable or stale."); }
        }
        var prepared=version is null
            ?await dynamicReports.PrepareRenderAsync(module,runRequest,context.User,ct)
            :await dynamicReports.PrepareVersionedRenderAsync(module,runRequest,version.Layout.Dynamic!,context.User,ct);
        if (!prepared.Succeeded || prepared.Data is null)
        {
            logger.LogWarning("Dynamic report render preparation failed for {Module}/{ReportId}: Kind={Kind} Message={Message}",
                module, reportId, prepared.ErrorKind, prepared.ErrorMessage);
            return MapError(prepared.ErrorKind, prepared.ErrorMessage);
        }

        var data = prepared.Data;
        try
        {
            using var ds = data.DataSet;
            ReportRenderOutput output;
            if(version is null)
            {
                var template=new ResolvedReportTemplate(data.Report.Module,data.Report.ReportId,Path.GetFileNameWithoutExtension(data.Template.FileName),
                    IsCompanySpecific:true,data.Template.CompanyCode,data.Template.FilePath);
                output=await renderer.RenderPdfAsync(template,ds,"Lines",ct);
            }
            else
            {
                var layoutRenderer=context.RequestServices.GetRequiredService<IReportLayoutRenderer>();
                output=await layoutRenderer.RenderLayoutPdfAsync(version.Layout,ds,ReportLayoutRenderMark.CurrentCopy,ct);
                try
                {
                    var latest=await centre!.PublishedAsync(context.User,canonicalModule!,versionTarget!,version.Version.VersionId,ct);
                    var live=await dynamicReports.DescribeAsync(module,reportId,context.User,ct);
                    if(!latest.Version.RowVersion.SequenceEqual(version.Version.RowVersion)||!latest.Version.LayoutHash.SequenceEqual(version.Version.LayoutHash)||
                        !live.Succeeded||live.Data?.Report.RowVersion!=runRequest.RowVersion)
                        return Results.Conflict("Report definition or layout changed; refresh.");
                }
                catch(UnauthorizedAccessException) { return Results.StatusCode(403); }
                catch(InvalidDataException) { return Results.Conflict("Published layout changed or became unavailable."); }
            }
            if (mode == "pdf")
            {
                return Results.File(output.PdfBytes, "application/pdf", data.DownloadFileName);
            }

            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
            context.Response.Headers["Content-Security-Policy"] =
                $"default-src 'none'; script-src 'self' 'nonce-{nonce}'; style-src 'nonce-{nonce}'; " +
                "worker-src 'self' blob:; connect-src 'self'; font-src blob:; img-src data: blob:; " +
                "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

            var html = ReportingPrintPage.Create(
                output.PdfBytes,
                data.DownloadFileName,
                data.Report.ReportName,
                nonce,
                context.Request.PathBase.Value ?? string.Empty);

            return Results.Content(html, "text/html; charset=utf-8");
        }
        catch (ReportRenderException ex)
        {
            loggerFactory.CreateLogger("ErpWeb.Reporting.Dynamic")
                .LogWarning("Dynamic report PDF render failed for {Module}/{ReportId}: {Kind}",
                    data.Report.Module, data.Report.ReportId, ex.FailureKind);

            return ex.FailureKind switch
            {
                ReportFailureKind.NotFound => Results.NotFound(ex.Message),
                ReportFailureKind.InvalidRequest => Results.BadRequest(ex.Message),
                _ => Results.Problem(title: "Unable to render report", detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (OperationCanceledException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> HandleGridExportAsync(
        string module,
        string reportId,
        string mode,
        DynamicReportRunRequest runRequest,
        IDynamicReportService dynamicReports,
        System.Security.Claims.ClaimsPrincipal user,
        CancellationToken ct)
    {
        var result = await dynamicReports.RunAsync(module, runRequest, user, ct);
        if (!result.Succeeded || result.Data is null)
        {
            return MapError(result.ErrorKind, result.ErrorMessage);
        }

        if (result.Data.Rows.Count == 0)
        {
            return Results.BadRequest("No matching rows to export.");
        }

        var safePrefix = BuildSafeExportPrefix(reportId);
        var timestamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

        if (mode == "xlsx")
        {
            var headers = result.Data.Columns.Select(c => c.Label).ToList();
            var sheetName = SanitizeSheetName(safePrefix);
            var bytes = IvInquiryExportWorkbook.Build(
                sheetName,
                headers,
                result.Data.Rows,
                row => result.Data.Columns.Select(col => BuildExcelCell(row, col)).ToList());

            return Results.File(
                bytes,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"{safePrefix}_{timestamp}.xlsx");
        }

        var csvBytes = BuildCsvBytes(result.Data.Columns, result.Data.Rows);
        return Results.File(csvBytes, "text/csv; charset=utf-8", $"{safePrefix}_{timestamp}.csv");
    }

    private static Cell BuildExcelCell(IReadOnlyDictionary<string, object?> row, DynamicReportColumnDescriptor col)
    {
        if (!row.TryGetValue(col.ColumnName, out var value) || value is null || value == DBNull.Value)
        {
            return IvInquiryExportWorkbook.CellText(string.Empty);
        }

        return col.Kind switch
        {
            DynamicReportColumnKind.Integer or DynamicReportColumnKind.Decimal
                when TryToDecimal(value, out var dec) => IvInquiryExportWorkbook.CellNumber(dec),
            DynamicReportColumnKind.Date when value is DateTime dt => IvInquiryExportWorkbook.CellDate(dt),
            DynamicReportColumnKind.Date when value is DateOnly d => IvInquiryExportWorkbook.CellText(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            DynamicReportColumnKind.DateTime when value is DateTime dt => IvInquiryExportWorkbook.CellDateTime(dt),
            DynamicReportColumnKind.Boolean when value is bool b => IvInquiryExportWorkbook.CellText(b ? "Yes" : "No"),
            _ => IvInquiryExportWorkbook.CellText(Convert.ToString(value, CultureInfo.InvariantCulture))
        };
    }

    private static byte[] BuildCsvBytes(
        IReadOnlyList<DynamicReportColumnDescriptor> columns,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", columns.Select(c => EscapeCsv(NeutralizeFormula(c.Label)))));
        foreach (var row in rows)
        {
            sb.AppendLine(string.Join(",", columns.Select(col =>
            {
                if (!row.TryGetValue(col.ColumnName, out var value) || value is null || value == DBNull.Value)
                {
                    return string.Empty;
                }

                var raw = col.Kind switch
                {
                    DynamicReportColumnKind.Date when value is DateTime dt => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    DynamicReportColumnKind.Date when value is DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    DynamicReportColumnKind.DateTime when value is DateTime dt => dt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    DynamicReportColumnKind.Boolean when value is bool b => b ? "Yes" : "No",
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
                };

                var safe = col.Kind is DynamicReportColumnKind.Integer or DynamicReportColumnKind.Decimal
                    ? raw
                    : NeutralizeFormula(raw);
                return EscapeCsv(safe);
            })));
        }

        // Prepend UTF-8 BOM so Microsoft Excel detects Unicode properly.
        var bom = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var result = new byte[bom.Length + body.Length];
        Buffer.BlockCopy(bom, 0, result, 0, bom.Length);
        Buffer.BlockCopy(body, 0, result, bom.Length, body.Length);
        return result;
    }

    private static bool TryToDecimal(object value, out decimal result)
    {
        switch (value)
        {
            case decimal d: result = d; return true;
            case int i: result = i; return true;
            case long l: result = l; return true;
            case short s: result = s; return true;
            case byte b: result = b; return true;
            case double db when !double.IsNaN(db) && !double.IsInfinity(db):
                result = Convert.ToDecimal(db, CultureInfo.InvariantCulture); return true;
            default:
                return decimal.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out result);
        }
    }

    private static string NeutralizeFormula(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            return "'" + value;
        }
        return value;
    }

    private static string EscapeCsv(string value) =>
        value.IndexOfAny([',', '"', '\r', '\n']) >= 0
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;

    private static string BuildSafeExportPrefix(string reportId)
    {
        var chars = reportId.Trim().ToLowerInvariant()
            .Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_')
            .ToArray();
        var cleaned = new string(chars).Trim('_');
        return string.IsNullOrWhiteSpace(cleaned) ? "dynamic_report" : cleaned;
    }

    private static string SanitizeSheetName(string name)
    {
        var sanitized = new string(name.Select(ch => ch is '\\' or '/' or '?' or '*' or '[' or ']' or ':' ? '_' : ch).ToArray());
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return "Report";
        }
        return sanitized.Length > 31 ? sanitized[..31] : sanitized;
    }

    private static IResult MapError(DynamicReportErrorKind kind, string? message) => kind switch
    {
        DynamicReportErrorKind.Forbidden => Results.Problem(title: "Forbidden", detail: message ?? "Access denied.", statusCode: StatusCodes.Status403Forbidden),
        DynamicReportErrorKind.NotFound or DynamicReportErrorKind.FeatureDisabled => Results.NotFound(message ?? "Report not found."),
        DynamicReportErrorKind.StaleVersion or DynamicReportErrorKind.Conflict => Results.Conflict(message ?? "Report definition changed. Reload and try again."),
        DynamicReportErrorKind.Validation or DynamicReportErrorKind.RowLimitExceeded => Results.BadRequest(message ?? "Invalid report request."),
        DynamicReportErrorKind.Busy => Results.Problem(title: "Too Many Requests", detail: message ?? "Too many reports running concurrently.", statusCode: StatusCodes.Status429TooManyRequests),
        DynamicReportErrorKind.Timeout => Results.Problem(title: "Timeout", detail: message ?? "The report timed out.", statusCode: StatusCodes.Status504GatewayTimeout),
        _ => Results.Problem(title: "Report Unavailable", detail: message ?? "Dynamic report source is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable)
    };

    private static bool IsSameOriginRequest(HttpContext context)
    {
        var fetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite.Length > 0 && fetchSite is not ("same-origin" or "none"))
        {
            return false;
        }

        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length > 0)
        {
            var expectedOrigin = $"{context.Request.Scheme}://{context.Request.Host}";
            if (!string.Equals(origin.TrimEnd('/'), expectedOrigin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static void ApplySecurityHeaders(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store, private";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Frame-Options"] = "DENY";
    }
}
