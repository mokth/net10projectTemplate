using System.Security.Claims;
using DevExpress.AspNetCore.Reporting;
using DevExpress.Blazor.Reporting;
using DevExpress.DataAccess.ConnectionParameters;
using DevExpress.DataAccess.Sql;
using DevExpress.DataAccess.Web;
using DevExpress.DataAccess.Wizard.Services;
using DevExpress.Security.Resources;
using DevExpress.XtraPrinting;
using DevExpress.XtraReports.Security;
using DevExpress.XtraReports.UI;
using DevExpress.XtraReports.Web;
using DevExpress.XtraReports.Web.ClientControls;
using DevExpress.XtraReports.Web.Extensions;
using DevExpress.XtraReports.Web.WebDocumentViewer;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Reporting;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Caching.Memory;

namespace ErpWeb.Reporting;

internal static class NativeReportDesignerEndpoints
{
    public static void AddEmbeddedReportDesigner(this WebApplicationBuilder builder)
    {
        // Native designer uses synthetic data only; never expose the ERP connection
        // catalogue or let a report read files, execute scripts or reach remote URLs.
        ScriptPermissionManager.GlobalInstance = new ScriptPermissionManager(ExecutionMode.Deny);
        foreach (var settings in new[] { AccessSettings.StaticResources, AccessSettings.DataResources, AccessSettings.ReportingSpecificResources })
            settings.SetRules(DirectoryAccessRule.Deny(), UrlAccessRule.Deny());

        builder.Services.AddDevExpressBlazorReporting();
        builder.Services.ConfigureReportingServices(config =>
        {
            config.ConfigureReportDesigner(designer => designer.RegisterDataSourceWizardConnectionStringsProvider<NoDesignerConnections>(true));
            config.ConfigureWebDocumentViewer(viewer => viewer.RegisterConnectionProviderFactory<NoDesignerConnectionFactory>());
        });
        builder.Services.AddScoped<ReportStorageWebExtension, EmbeddedDesignerStorage>();
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<EmbeddedViewerLeaseTracker>();
        builder.Services.AddScoped<EmbeddedViewerAuthorization>();
        builder.Services.AddScoped<IWebDocumentViewerAuthorizationService>(sp => sp.GetRequiredService<EmbeddedViewerAuthorization>());
        builder.Services.AddScoped<IExportingAuthorizationService>(sp => sp.GetRequiredService<EmbeddedViewerAuthorization>());
        builder.Services.AddScoped<WebDocumentViewerOperationLogger>(sp => sp.GetRequiredService<EmbeddedViewerAuthorization>());
    }

    public static void UseEmbeddedReportDesigner(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (path.StartsWithSegments("/DXQB"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (path.StartsWithSegments("/DXXRD") || path.StartsWithSegments("/DXXRDV"))
            {
                context.Response.Headers.CacheControl = "no-store, private";
                context.Response.Headers["X-Content-Type-Options"] = "nosniff";

                var bridge = context.RequestServices.GetRequiredService<NativeReportDesignerBridge>();
                if (!bridge.HasSession(context.User) ||
                    string.Equals(context.User.FindFirst(AppClaimTypes.ChangePassword)?.Value, "true", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                // Enforce strict same-origin callbacks (matching DynamicReportingEndpoints).
                var fetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString();
                if (fetchSite.Length > 0 && fetchSite is not ("same-origin" or "none"))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                var origin = context.Request.Headers.Origin.ToString();
                if (origin.Length > 0)
                {
                    var expectedOrigin = $"{context.Request.Scheme}://{context.Request.Host}";
                    if (!string.Equals(origin.TrimEnd('/'), expectedOrigin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                }
            }
            await next();
        });
        app.UseDevExpressBlazorReporting();
        app.MapControllers().RequireAuthorization(ErpAuthPolicies.ErpAccess);
    }
}

/// <summary>Dedicated private-lock lease tracker for DevExpress viewer/export IDs.</summary>
public sealed class EmbeddedViewerLeaseTracker(IMemoryCache cache)
{
    private readonly object _gate = new();

    public void Bind(string kind, string? id, Guid owner)
    {
        if (string.IsNullOrEmpty(id)) return;
        var key = (typeof(EmbeddedViewerLeaseTracker), kind, id);
        lock (_gate)
        {
            if (cache.TryGetValue<Guid>(key, out var existing) && existing != owner)
                throw new FaultException("Report document is unavailable.");
            cache.Set(key, owner, TimeSpan.FromHours(1));
        }
    }

    public bool TryGetOwner(string kind, string id, out Guid owner)
    {
        if (string.IsNullOrEmpty(id))
        {
            owner = Guid.Empty;
            return false;
        }
        var key = (typeof(EmbeddedViewerLeaseTracker), kind, id);
        lock (_gate)
        {
            return cache.TryGetValue(key, out owner);
        }
    }
}

// Native Preview uses the same approved sample contract as saving. Bind
// DevExpress's temporary report, document and export IDs to the active draft.
public sealed class EmbeddedViewerAuthorization(
    IHttpContextAccessor http,
    AuthenticationStateProvider authentication,
    NativeReportDesignerBridge bridge,
    ReportLayoutCentreService layouts,
    EmbeddedViewerLeaseTracker tracker)
    : WebDocumentViewerOperationLogger, IWebDocumentViewerAuthorizationService, IExportingAuthorizationService
{
    private ClaimsPrincipal? TryResolvePrincipal()
    {
        try
        {
            var state = NativeDesignerAsyncBridge.RunSync(() => authentication.GetAuthenticationStateAsync());
            return state.User;
        }
        catch (InvalidOperationException)
        {
            // Outside a Blazor circuit (HTTP controller request or background build thread).
            return http.HttpContext?.User;
        }
    }

    private ClaimsPrincipal Principal => TryResolvePrincipal() ?? new ClaimsPrincipal();
    private Guid? Owner => bridge.ActiveSession(Principal);

    private bool Owns(string kind, string id)
    {
        if (!tracker.TryGetOwner(kind, id, out var mappedOwner))
            return false;
        if (!bridge.IsLeaseActive(mappedOwner))
            return false;

        // When a user context is present (Blazor circuit or HTTP request), require exact active user lease match.
        // On DevExpress background build/export threads with no circuit/HTTP context, verify the bound lease is still active.
        var principal = TryResolvePrincipal();
        if (principal is not null)
            return bridge.ActiveSession(principal) is { } activeOwner && activeOwner == mappedOwner;

        return true;
    }

    private async Task<ClaimsPrincipal?> TryResolvePrincipalAsync()
    {
        try
        {
            return (await authentication.GetAuthenticationStateAsync()).User;
        }
        catch (InvalidOperationException)
        {
            return http.HttpContext?.User;
        }
    }

    public override async Task ReportOpeningAsync(string reportId, string reportUrl, string documentId, XtraReport report, CachedReportSourceWeb cachedReportSource)
    {
        var effectiveReport = report ?? cachedReportSource?.Report as XtraReport;
        var principal = await TryResolvePrincipalAsync() ?? new ClaimsPrincipal();
        var owner = bridge.ActiveSession(principal);
        if (owner is not { } activeOwner)
            throw new FaultException("Open the report draft in ERP before previewing.");

        if (effectiveReport is not null)
        {
            if (!NativeReportDesignerBridge.TryReportName(effectiveReport.Name, out var id) || id != activeOwner)
                throw new FaultException("Open the report draft in ERP before previewing.");
            using var buffer = new MemoryStream();
            effectiveReport.SaveLayoutToXml(buffer);
            var bytes = buffer.ToArray();
            try { await layouts.ValidateNativeStorageAsync(principal, id, bytes); }
            catch (InvalidDataException ex) { throw new FaultException(ex.Message); }
            catch (UnauthorizedAccessException) { throw new FaultException("Report preview permission is unavailable."); }
        }
        else if (!string.IsNullOrEmpty(reportUrl) &&
                 (!NativeReportDesignerBridge.TryReportName(reportUrl, out var urlId) || urlId != activeOwner))
        {
            throw new FaultException("Open the report draft in ERP before previewing.");
        }

        tracker.Bind("report", reportId, activeOwner);
        tracker.Bind("document", documentId, activeOwner);
    }

    public override void ReportOpening(string reportId, string documentId, XtraReport report)
    {
        var principal = Principal;
        var owner = bridge.ActiveSession(principal);
        if (owner is not { } activeOwner || report is null ||
            !NativeReportDesignerBridge.TryReportName(report.Name, out var id) || id != activeOwner)
            throw new FaultException("Open the report draft in ERP before previewing.");
        using var buffer = new MemoryStream();
        report.SaveLayoutToXml(buffer);
        var bytes = buffer.ToArray();
        try { NativeDesignerAsyncBridge.RunSync(() => layouts.ValidateNativeStorageAsync(principal, id, bytes)); }
        catch (InvalidDataException ex) { throw new FaultException(ex.Message); }
        catch (UnauthorizedAccessException) { throw new FaultException("Report preview permission is unavailable."); }
        tracker.Bind("report", reportId, activeOwner);
        tracker.Bind("document", documentId, activeOwner);
        base.ReportOpening(reportId, documentId, report);
    }

    public override void BuildStarted(string reportId, string documentId, ReportBuildProperties buildProperties)
    {
        if (tracker.TryGetOwner("report", reportId, out var mappedOwner) && bridge.IsLeaseActive(mappedOwner))
        {
            var principal = TryResolvePrincipal();
            if (principal is null || (bridge.ActiveSession(principal) is { } activeOwner && activeOwner == mappedOwner))
                tracker.Bind("document", documentId, mappedOwner);
        }
        base.BuildStarted(reportId, documentId, buildProperties);
    }

    public override ExportedDocument ExportDocumentStarting(string documentId, string asyncExportOperationId, string format, ExportOptions options,
        PrintingSystemBase printingSystem, Func<ExportedDocument> doExportSynchronously)
    {
        if (!tracker.TryGetOwner("document", documentId, out var mappedOwner) || !bridge.IsLeaseActive(mappedOwner))
            throw new FaultException("Report document is unavailable.");
        var principal = TryResolvePrincipal();
        if (principal is not null && (bridge.ActiveSession(principal) is not { } activeOwner || activeOwner != mappedOwner))
            throw new FaultException("Report document is unavailable.");
        tracker.Bind("export", asyncExportOperationId, mappedOwner);
        return base.ExportDocumentStarting(documentId, asyncExportOperationId, format, options, printingSystem, doExportSynchronously);
    }

    public bool CanCreateDocument() => Owner.HasValue;
    public bool CanCreateReport() => Owner.HasValue;
    public bool CanReadDocument(string documentId) => Owns("document", documentId);
    public bool CanReadReport(string reportId) => Owns("report", reportId);
    public bool CanReleaseDocument(string documentId) => Owns("document", documentId);
    public bool CanReleaseReport(string reportId) => Owns("report", reportId);
    public bool CanReadExportedDocument(string exportedDocumentId) => Owns("export", exportedDocumentId);
}

internal static class NativeDesignerAsyncBridge
{
    /// <summary>
    /// Runs an async operation from a synchronous DevExpress callback without deadlocking
    /// Blazor Interactive Server's single-threaded <see cref="SynchronizationContext"/>.
    /// </summary>
    public static T RunSync<T>(Func<Task<T>> work) =>
        SynchronizationContext.Current is null
            ? work().GetAwaiter().GetResult()
            : Task.Run(work).GetAwaiter().GetResult();

    public static void RunSync(Func<Task> work)
    {
        if (SynchronizationContext.Current is null)
        {
            work().GetAwaiter().GetResult();
            return;
        }

        Task.Run(work).GetAwaiter().GetResult();
    }
}

public sealed class NoDesignerConnections : IDataSourceWizardConnectionStringsProvider
{
    public Dictionary<string, string> GetConnectionDescriptions() => new();
    public DataConnectionParametersBase GetDataConnectionParameters(string name) =>
        throw new FaultException("Use the approved report fields; database connections cannot be added.");
}

public sealed class NoDesignerConnectionFactory : IConnectionProviderFactory
{
    public IConnectionProviderService Create() => new NoDesignerConnectionService();

    private sealed class NoDesignerConnectionService : IConnectionProviderService
    {
        public SqlDataConnection LoadConnection(string connectionName) =>
            throw new FaultException("Database connections are not available in Report Centre.");
    }
}

public sealed class EmbeddedDesignerStorage(
    IHttpContextAccessor http,
    AuthenticationStateProvider authentication,
    ReportLayoutCentreService layouts) : ReportStorageWebExtension
{
    private async Task<ClaimsPrincipal> PrincipalAsync()
    {
        // In a Blazor Interactive Server circuit, AuthenticationStateProvider is authoritative
        // because revalidation updates it if security state changes. In a pure HTTP controller
        // request (/DXXRD), GetAuthenticationStateAsync throws InvalidOperationException, so fall
        // back to HttpContext.User.
        try
        {
            var user = (await authentication.GetAuthenticationStateAsync()).User;
            if (user?.Identity?.IsAuthenticated == true)
                return user;
            throw new FaultException("Sign in to ERP and reopen the designer.");
        }
        catch (InvalidOperationException)
        {
            if (http.HttpContext?.User is { Identity.IsAuthenticated: true } principal)
                return principal;
            throw new FaultException("Sign in to ERP and reopen the designer.");
        }
    }

    private CancellationToken Cancellation => http.HttpContext?.RequestAborted ?? CancellationToken.None;
    private static Guid Lease(string? name) => NativeReportDesignerBridge.TryReportName(name, out var id) ? id : throw new FaultException("Invalid report draft.");

    private static async Task<T> GuardAsync<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (UnauthorizedAccessException) { throw new FaultException("Design session unavailable. Open the draft again in Report Centre."); }
        catch (InvalidDataException ex) { throw new FaultException(ex.Message); }
        catch (Exception ex) when (ex.GetType().Name == "ReportLayoutStoreException") { throw new FaultException(ex.Message); }
    }

    private static byte[] SerializeDraft(XtraReport report, Guid id)
    {
        if (!string.Equals(report.Name, NativeReportDesignerBridge.ReportName(id), StringComparison.Ordinal))
            throw new FaultException("This layout does not belong to the current draft.");
        using var buffer = new MemoryStream();
        report.SaveLayoutToXml(buffer);
        if (buffer.Length is < 1 or > ReportLayoutCodec.MaxBytes)
            throw new FaultException("Layout exceeds supported size.");
        return buffer.ToArray();
    }

    public override bool IsValidUrl(string url) => NativeReportDesignerBridge.TryReportName(url, out _);

    public override bool CanSetData(string url)
    {
        if (!NativeReportDesignerBridge.TryReportName(url, out var id)) return false;
        try
        {
            return NativeDesignerAsyncBridge.RunSync(async () =>
                await layouts.CanWriteNativeStorageAsync(await PrincipalAsync(), id, Cancellation));
        }
        catch (FaultException) { return false; }
    }

    public override Task<byte[]> GetDataAsync(string url) =>
        GuardAsync(async () => await layouts.ReadNativeStorageAsync(await PrincipalAsync(), Lease(url), Cancellation));

    public override byte[] GetData(string url) =>
        NativeDesignerAsyncBridge.RunSync(() => GetDataAsync(url));

    public override Task<Dictionary<string, string>> GetUrlsAsync() =>
        GuardAsync(async () =>
        {
            var name = await layouts.ActiveNativeStorageAsync(await PrincipalAsync(), Cancellation);
            return name is null ? new Dictionary<string, string>() : new() { { name, "Current report draft" } };
        });

    public override Dictionary<string, string> GetUrls() =>
        NativeDesignerAsyncBridge.RunSync(GetUrlsAsync);

    public override Task SetDataAsync(XtraReport report, string url) =>
        GuardAsync(async () =>
        {
            var id = Lease(url);
            var bytes = SerializeDraft(report, id);
            await layouts.StageNativeStorageAsync(await PrincipalAsync(), id, bytes, Cancellation);
            return true;
        });

    public override void SetData(XtraReport report, string url) =>
        NativeDesignerAsyncBridge.RunSync(() => SetDataAsync(report, url));

    public override async Task<string> SetNewDataAsync(XtraReport report, string defaultUrl)
    {
        // Save As is still the current ERP draft. The browser's naming prompt
        // cannot create files, other versions or overwrite the original report.
        var name = report.Name;
        await SetDataAsync(report, name);
        return name;
    }

    public override string SetNewData(XtraReport report, string defaultUrl) =>
        NativeDesignerAsyncBridge.RunSync(() => SetNewDataAsync(report, defaultUrl));
}
