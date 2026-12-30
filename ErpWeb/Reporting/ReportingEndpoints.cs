using System.Globalization;
using System.Security.Cryptography;
using ErpWeb.Core.Reporting;
using ErpWeb.Core.Reporting.Providers;
using ErpWeb.Report.Reporting;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ErpWeb.Reporting;

public static class ReportingEndpoints
{
    public static void AddErpReporting(this WebApplicationBuilder builder)
    {
        var contentReportsRoot = Path.Combine(builder.Environment.ContentRootPath, "Reports");
        var baseDirReportsRoot = Path.Combine(AppContext.BaseDirectory, "Reports");
        var reportsRoot = Directory.Exists(contentReportsRoot) ? contentReportsRoot : baseDirReportsRoot;

        var sharedCatalog = new FileSystemReportCatalogService(reportsRoot);
        builder.Services.TryAddSingleton<IReportCatalogService>(sharedCatalog);
        builder.Services.TryAddScoped<IReportAuthorizationService, ReportAuthorizationService>();
        builder.Services.TryAddScoped<ISqlViewReportDataLoader, SqlViewReportDataLoader>();
        builder.Services.TryAddSingleton<DevExpressReportRenderService>();
        builder.Services.TryAddSingleton<IReportRenderService>(sp => sp.GetRequiredService<DevExpressReportRenderService>());
        builder.Services.TryAddSingleton<IReportLayoutRenderer>(sp => sp.GetRequiredService<DevExpressReportRenderService>());
        builder.Services.TryAddSingleton<INativeReportSeedBuilder>(sp => sp.GetRequiredService<DevExpressReportRenderService>());
        builder.Services.TryAddSingleton<NativeReportDesignerBridge>();
        builder.Services.TryAddScoped<ReportLayoutCentreService>();
        builder.Services.TryAddScoped<ReportLayoutPrintService>();
        builder.Services.AddDynamicReporting(sharedCatalog);
        builder.AddEmbeddedReportDesigner();

        // Register read-only document data providers for all 35 transaction DocTypes across all 6 modules.
        // Inventory (9)
        builder.Services.AddScoped<IReportDataProvider, IvGoodsReceiptReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, IvMiscIssueReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, IvMiscReceiptReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, IvScrapReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, IvStockAdjustmentReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, IvStockCountReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, IvStockReturnReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, IvStockTransferReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, IvVendorReturnReportDataProvider>();

        // Sales (7)
        builder.Services.AddScoped<IReportDataProvider, SaQtReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, SaSoReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, SaDeliveryRequestReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, SaDoReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, SaInvoiceReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, SaCreditNoteReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, SaDebitNoteReportDataProvider>();

        // Procurement (9)
        builder.Services.AddScoped<IReportDataProvider, PoPrReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PoOrderReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PoInvoiceReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PoCreditNoteReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PoDebitNoteReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PoSbInvoiceReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PoSbCreditNoteReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PoSbDebitNoteReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PoSourcingReportDataProvider>();

        // Production / Planning (7)
        builder.Services.AddScoped<IReportDataProvider, PrWorkOrderReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PrMaterialIssueReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PrDailyProductionReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PrFinishedGoodReceiptReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PrWorkOrderTransferReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PrStockReturnReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, PrStockAdjustmentReportDataProvider>();

        // QA (1) & SubCon (2)
        builder.Services.AddScoped<IReportDataProvider, QaQualityCaseReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, SubconSendOutReportDataProvider>();
        builder.Services.AddScoped<IReportDataProvider, SubconReceiveBackReportDataProvider>();

        builder.Services.TryAddScoped<IReportDataProviderResolver, ReportDataProviderResolver>();
    }

    public static void MapErpReportingEndpoints(this WebApplication app)
    {
        app.MapGet("/reporting/catalog/{module}/{docType}", HandleCatalogAsync)
            .RequireAuthorization(ErpAuthPolicies.ErpAccess);

        app.MapGet("/reporting/print/{module}/{docType}", HandlePrintAsync)
            .RequireAuthorization(ErpAuthPolicies.ErpAccess);

        app.MapDynamicReportingEndpoints();
    }

    private static async Task<IResult> HandleCatalogAsync(
        HttpContext context,
        string module,
        string docType,
        IReportAuthorizationService authorization,
        IReportCatalogService catalog,
        ReportLayoutCentreService layouts,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        ApplySecurityHeaders(context);

        if (!ReportRegistry.TryResolve(module, docType, out var descriptor))
        {
            return Results.NotFound(new { error = "Unknown report document type." });
        }

        var auth = await authorization.AuthorizePrintAsync(context.User, descriptor, ct);
        if (!auth.Succeeded || auth.Actor is null)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var options = await catalog.GetAvailableReportsAsync(
            descriptor.Module,
            descriptor.DocType,
            auth.Actor.CompanyCode,
            ct);

        try
        {
            options.AddRange(await layouts.PublishedOptionsAsync(context.User, descriptor.Module, descriptor.DocType, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            loggerFactory.CreateLogger("ErpWeb.Reporting").LogWarning(ex, "Saved report options are unavailable for {Module}/{DocType}", descriptor.Module, descriptor.DocType);
        }
        return Results.Ok(options);
    }

    private static async Task<IResult> HandlePrintAsync(
        HttpContext context,
        string module,
        string docType,
        IReportAuthorizationService authorization,
        IReportCatalogService catalog,
        ISqlViewReportDataLoader sqlViewLoader,
        IReportDataProviderResolver providerResolver,
        IReportRenderService renderer,
        ReportLayoutPrintService layoutPrinter,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        ApplySecurityHeaders(context);

        var fetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite.Length > 0 && fetchSite is not ("same-origin" or "none"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!ReportRegistry.TryResolve(module, docType, out var descriptor))
        {
            return Results.NotFound("Unknown report document type.");
        }

        var auth = await authorization.AuthorizePrintAsync(context.User, descriptor, ct);
        if (!auth.Succeeded || auth.Actor is null)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var q = context.Request.Query;
        var reportName = q["report"].ToString().Trim();
        var isCompanySpecific = bool.TryParse(q["companySpecific"].ToString(), out var parsedScope) && parsedScope;
        var mode = q["mode"].ToString().Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(mode))
        {
            mode = "print";
        }

        var docNo = q["docNo"].ToString().Trim();
        int? revision = null;
        if (q.TryGetValue("rev", out var revRaw) && !string.IsNullOrWhiteSpace(revRaw))
        {
            if (!int.TryParse(revRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRev) || parsedRev < 0)
            {
                return Results.BadRequest("Invalid document revision.");
            }
            revision = parsedRev;
        }

        long? recordId = null;
        if (q.TryGetValue("id", out var idRaw) && !string.IsNullOrWhiteSpace(idRaw))
        {
            if (!long.TryParse(idRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId) || parsedId <= 0)
            {
                return Results.BadRequest("Invalid record identifier.");
            }
            recordId = parsedId;
        }

        var hasVersion = q.ContainsKey("versionId");
        if (!hasVersion && string.IsNullOrWhiteSpace(reportName))
        {
            return Results.BadRequest("Report template name is required.");
        }

        if (string.IsNullOrWhiteSpace(docNo) && recordId is null)
        {
            return Results.BadRequest("Document identifier is required.");
        }

        if (descriptor.RequiresRevision && revision is null)
        {
            return Results.BadRequest($"Revision is required to print {descriptor.DisplayName}.");
        }

        if (hasVersion)
        {
            if (q["versionId"].Count != 1 || !Guid.TryParse(q["versionId"], out var versionId) || versionId == Guid.Empty ||
                q.ContainsKey("report") || q.ContainsKey("companySpecific") ||
                mode is not ("print" or "preview" or "pdf") ||
                (ReportLayoutPrintService.RequiresRecordId(descriptor)?recordId is null:string.IsNullOrWhiteSpace(docNo)) ||
                (!ReportLayoutPrintService.RequiresRecordId(descriptor)&&recordId.HasValue) || (!descriptor.RequiresRevision && revision.HasValue))
                return Results.BadRequest("Invalid report version selection.");
            try
            {
                var output = await layoutPrinter.RenderAsync(context.User, descriptor, new(docNo, revision, recordId), versionId, ct);
                if (mode == "pdf") return Results.File(output.Output.PdfBytes, "application/pdf", output.FileName);
                if (mode == "preview") return Results.File(output.Output.PdfBytes, "application/pdf");
                var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
                context.Response.Headers["Content-Security-Policy"] =
                    $"default-src 'none'; script-src 'self' 'nonce-{nonce}'; style-src 'nonce-{nonce}'; " +
                    "worker-src 'self' blob:; connect-src 'self'; font-src blob:; img-src data: blob:; " +
                    "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
                return Results.Content(ReportingPrintPage.Create(output.Output.PdfBytes, output.FileName,
                    $"{descriptor.DisplayName} - {output.Title}", nonce, context.Request.PathBase.Value ?? string.Empty),
                    "text/html; charset=utf-8");
            }
            catch (UnauthorizedAccessException) { return Results.StatusCode(403); }
            catch (InvalidDataException ex) { return Results.BadRequest(ex.Message); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Results.StatusCode(499); }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger("ErpWeb.Reporting").LogWarning(ex, "Versioned report render failed for {Module}/{DocType}", descriptor.Module, descriptor.DocType);
                return Results.Problem(title: "Unable to render report version", statusCode: 503);
            }
        }

        var template = await catalog.ResolveTemplateAsync(
            descriptor.Module,
            descriptor.DocType,
            auth.Actor.CompanyCode,
            reportName,
            isCompanySpecific,
            ct);

        if (template is null)
        {
            return Results.NotFound("The selected report template was not found for your company.");
        }

        var dataRequest = new ReportDataRequest
        {
            Descriptor = descriptor,
            Actor = auth.Actor,
            Key = new ReportDocumentKey(docNo, revision, recordId)
        };

        var provider = providerResolver.Resolve(descriptor.Module, descriptor.DocType);

        // For documents with row-level ownership/type rules (e.g. PO SelfViewEdit, CN/DN true type),
        // always verify service read authority before querying the SQL view.
        ReportDataResult? providerFallback = null;
        if (descriptor.RequiresServiceRowAuthorization && provider is not null)
        {
            providerFallback = await provider.LoadAsync(dataRequest, ct);
            if (!providerFallback.Succeeded)
            {
                providerFallback.DataSet?.Dispose();
                return providerFallback.FailureKind switch
                {
                    ReportFailureKind.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                    ReportFailureKind.InvalidRequest => Results.BadRequest(providerFallback.ErrorMessage ?? "Invalid report request."),
                    ReportFailureKind.NotConfigured => Results.Problem(detail: providerFallback.ErrorMessage, statusCode: StatusCodes.Status501NotImplemented),
                    _ => Results.NotFound(providerFallback.ErrorMessage ?? "Document not found.")
                };
            }
        }

        // 1. Prefer support-maintained SQL view (dbo.vw_Rpt_{Module}_{DocType}) when present in SQL Server.
        var dataResult = await sqlViewLoader.TryLoadFromViewAsync(dataRequest, ct);
        var loadedFromView = dataResult is not null;
        if (dataResult is not null)
        {
            providerFallback?.DataSet?.Dispose();
        }
        else if (providerFallback is not null)
        {
            // 2. Fallback to already-loaded DTO dataset when SQL view has not been created yet.
            dataResult = providerFallback;
        }
        else if (provider is not null)
        {
            // 2. Fallback to C# DTO provider when SQL view has not been created yet.
            dataResult = await provider.LoadAsync(dataRequest, ct);
        }
        else
        {
            return Results.Problem(
                title: "Report data source not configured",
                detail: $"Neither SQL view dbo.{descriptor.SqlViewName} nor a C# data provider is configured for {descriptor.DisplayName}.",
                statusCode: StatusCodes.Status501NotImplemented);
        }

        if (!dataResult.Succeeded || dataResult.DataSet is null)
        {
            return dataResult.FailureKind switch
            {
                ReportFailureKind.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                ReportFailureKind.InvalidRequest => Results.BadRequest(dataResult.ErrorMessage ?? "Invalid report request."),
                ReportFailureKind.NotConfigured => Results.Problem(detail: dataResult.ErrorMessage, statusCode: StatusCodes.Status501NotImplemented),
                _ => Results.NotFound(dataResult.ErrorMessage ?? "Document not found.")
            };
        }

        if (loadedFromView && ProductionReportDataConsistency.AppliesTo(descriptor))
        {
            if (provider is null)
            {
                dataResult.DataSet.Dispose();
                return Results.Problem(detail: "The production document reader is not configured.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var authorized = await provider.LoadAsync(dataRequest, ct);
            using var document = authorized.DataSet;
            if (!authorized.Succeeded || document is null)
            {
                dataResult.DataSet.Dispose();
                return authorized.FailureKind == ReportFailureKind.Forbidden
                    ? Results.StatusCode(StatusCodes.Status403Forbidden)
                    : Results.NotFound(authorized.ErrorMessage ?? "Document not found.");
            }
            try
            {
                ProductionReportDataConsistency.Verify(descriptor, document, dataResult.DataSet);
            }
            catch (InvalidDataException ex)
            {
                dataResult.DataSet.Dispose();
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        }

        try
        {
            using var ds = dataResult.DataSet;
            var output = await renderer.RenderPdfAsync(template, ds, dataResult.DefaultDataMember, ct);

            if (mode == "pdf")
            {
                return Results.File(output.PdfBytes, "application/pdf", dataResult.DownloadFileName);
            }

            if (mode == "preview")
            {
                return Results.File(output.PdfBytes, "application/pdf");
            }

            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
            context.Response.Headers["Content-Security-Policy"] =
                $"default-src 'none'; script-src 'self' 'nonce-{nonce}'; style-src 'nonce-{nonce}'; " +
                "worker-src 'self' blob:; connect-src 'self'; font-src blob:; img-src data: blob:; " +
                "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

            var html = ReportingPrintPage.Create(
                output.PdfBytes,
                dataResult.DownloadFileName,
                $"{descriptor.DisplayName} — {template.ReportName}",
                nonce,
                context.Request.PathBase.Value ?? string.Empty);

            return Results.Content(html, "text/html; charset=utf-8");
        }
        catch (ReportRenderException ex)
        {
            loggerFactory.CreateLogger("ErpWeb.Reporting").LogWarning(ex, "Report render failed for {Module}/{DocType}/{Report}",
                descriptor.Module, descriptor.DocType, template.ReportName);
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

    private static void ApplySecurityHeaders(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store, private";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Frame-Options"] = "DENY";
    }
}
