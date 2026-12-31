using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Purchase;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace ErpWeb.Purchase;

internal static class PoSupplierPerformanceExportEndpoints
{
    private const int MaxPostBytes = 32 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        MaxDepth = 8,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/purchase/inquiry/supplier-performance/export/xlsx",
            (HttpContext context, [FromServices] IAntiforgery antiforgery,
                [FromServices] IPoSupplierPerformanceService inquiry, CancellationToken ct) =>
                ExportAsync(context, antiforgery, inquiry, PoSupplierPerformanceFileType.Excel, ct))
            .RequireAuthorization(ErpAuthPolicies.ErpAccess);
        endpoints.MapPost("/purchase/inquiry/supplier-performance/export/pdf",
            (HttpContext context, [FromServices] IAntiforgery antiforgery,
                [FromServices] IPoSupplierPerformanceService inquiry, CancellationToken ct) =>
                ExportAsync(context, antiforgery, inquiry, PoSupplierPerformanceFileType.Pdf, ct))
            .RequireAuthorization(ErpAuthPolicies.ErpAccess);
    }

    internal static async Task<IResult> ExportAsync(HttpContext context, IAntiforgery antiforgery,
        IPoSupplierPerformanceService inquiry, PoSupplierPerformanceFileType format, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        if (context.Request.ContentLength > MaxPostBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        if (!context.Request.HasFormContentType
            || !string.Equals(context.Request.GetTypedHeaders().ContentType?.MediaType.Value,
                "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest("Submit the export using the inquiry form.");
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxPostBytes;

        PoSupplierPerformanceExportRequest? request;
        try
        {
            await antiforgery.ValidateRequestAsync(context);
            var form = await context.Request.ReadFormAsync(ct);
            var values = form["payload"];
            if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]) || values[0]!.Length > MaxPostBytes)
                return Results.BadRequest("Invalid export selection.");
            request = JsonSerializer.Deserialize<PoSupplierPerformanceExportRequest>(values[0]!, JsonOptions);
        }
        catch (AntiforgeryValidationException)
        {
            return Results.BadRequest("Refresh the inquiry before exporting.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return Results.BadRequest("Invalid export selection.");
        }

        if (request?.Query is null || request.Format != format || string.IsNullOrWhiteSpace(request.EvidenceToken)
            || !Enum.IsDefined(request.Query.Mode) || !Enum.IsDefined(request.Query.Origin)
            || request.Sections is not { Count: > 0 and <= 12 }
            || request.Sections.Any(section => !Enum.IsDefined(section))
            || request.Sections.Distinct().Count() != request.Sections.Count)
            return Results.BadRequest("Invalid export selection.");

        var result = await inquiry.GetExportAsync(request, ct);
        if (!result.Succeeded)
        {
            return result.ErrorCode switch
            {
                IvMasterErrorCode.AccessDenied => Results.StatusCode(StatusCodes.Status403Forbidden),
                IvMasterErrorCode.Concurrency => Results.Conflict("Refresh the inquiry to get current evidence."),
                _ => Results.BadRequest(result.Message ?? "Export unavailable.")
            };
        }

        var data = result.Data!;
        var bytes = await PoSupplierPerformanceExport.RenderAsync(data, format, ct);
        if (bytes is null)
            return Results.BadRequest("Too much evidence to export. Narrow the selection.");
        if (!await inquiry.RevalidateExportAsync(request, ct))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var date = data.Summary.BusinessDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return format == PoSupplierPerformanceFileType.Excel
            ? Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"Supplier-performance-{date}.xlsx")
            : Results.File(bytes, "application/pdf", $"Supplier-performance-{date}.pdf");
    }
}
