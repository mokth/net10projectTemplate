using System.Security.Claims;
using DevExpress.AspNetCore.Reporting;
using DevExpress.Blazor.Reporting;
using DevExpress.DataAccess.ConnectionParameters;
using DevExpress.DataAccess.Sql;
using DevExpress.DataAccess.Web;
using DevExpress.DataAccess.Wizard.Services;
using DevExpress.Security.Resources;
using DevExpress.XtraReports.Security;
using DevExpress.XtraReports.UI;
using DevExpress.XtraReports.Web.ClientControls;
using DevExpress.XtraReports.Web.Extensions;
using DevExpress.XtraReports.Web.WebDocumentViewer;
using ErpWeb.Core.Reporting;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Caching.Memory;
using DevExpress.XtraPrinting;

namespace ErpWeb.Reporting;

internal static class NativeReportDesignerEndpoints
{
    public static void AddEmbeddedReportDesigner(this WebApplicationBuilder builder)
    {
        // Native designer uses synthetic data only; never expose the ERP connection
        // catalogue or let a report read files, execute scripts or reach remote URLs.
        ScriptPermissionManager.GlobalInstance=new ScriptPermissionManager(ExecutionMode.Deny);
        foreach(var settings in new[]{AccessSettings.StaticResources,AccessSettings.DataResources,AccessSettings.ReportingSpecificResources})
            settings.SetRules(DirectoryAccessRule.Deny(),UrlAccessRule.Deny());
        builder.Services.AddDevExpressBlazorReporting();
        builder.Services.ConfigureReportingServices(config=>
        {
            config.ConfigureReportDesigner(designer=>designer.RegisterDataSourceWizardConnectionStringsProvider<NoDesignerConnections>(true));
            config.ConfigureWebDocumentViewer(viewer=>viewer.RegisterConnectionProviderFactory<NoDesignerConnectionFactory>());
        });
        builder.Services.AddScoped<ReportStorageWebExtension, EmbeddedDesignerStorage>();
        builder.Services.AddMemoryCache();
        builder.Services.AddScoped<EmbeddedViewerAuthorization>();
        builder.Services.AddScoped<IWebDocumentViewerAuthorizationService>(sp=>sp.GetRequiredService<EmbeddedViewerAuthorization>());
        builder.Services.AddScoped<IExportingAuthorizationService>(sp=>sp.GetRequiredService<EmbeddedViewerAuthorization>());
        builder.Services.AddScoped<WebDocumentViewerOperationLogger>(sp=>sp.GetRequiredService<EmbeddedViewerAuthorization>());
    }

    public static void UseEmbeddedReportDesigner(this WebApplication app)
    {
        app.Use(async (context,next)=>
        {
            var path=context.Request.Path;
            if(path.StartsWithSegments("/DXQB")) { context.Response.StatusCode=403; return; }
            if(path.StartsWithSegments("/DXXRD") || path.StartsWithSegments("/DXXRDV"))
            {
                var bridge=context.RequestServices.GetRequiredService<NativeReportDesignerBridge>();
                if(!bridge.HasSession(context.User) || string.Equals(context.User.FindFirst("change_password")?.Value,"true",StringComparison.OrdinalIgnoreCase))
                { context.Response.StatusCode=403; return; }
                // The designer is served from the ERP origin; reject cross-site callbacks.
                if(context.Request.Headers["Sec-Fetch-Site"].ToString()=="cross-site") { context.Response.StatusCode=403; return; }
            }
            await next();
        });
        app.UseDevExpressBlazorReporting();
        app.MapControllers().RequireAuthorization(ErpAuthPolicies.ErpAccess);
    }
}

// Native Preview uses the same approved sample contract as saving. Bind
// DevExpress's temporary report, document and export IDs to the active draft.
public sealed class EmbeddedViewerAuthorization(IHttpContextAccessor http, NativeReportDesignerBridge bridge,
    ReportLayoutCentreService layouts, IMemoryCache cache):WebDocumentViewerOperationLogger,IWebDocumentViewerAuthorizationService,IExportingAuthorizationService
{
    private ClaimsPrincipal Principal=>http.HttpContext?.User??new ClaimsPrincipal();
    private Guid? Owner=>bridge.ActiveSession(Principal);
    private void Map(string kind,string? id,Guid owner)
    {
        if(string.IsNullOrEmpty(id)) return;
        var key=(typeof(EmbeddedViewerAuthorization),kind,id);
        lock(cache)
        {
            if(cache.TryGetValue<Guid>(key,out var existing)&&existing!=owner) throw new FaultException("Report document is unavailable.");
            cache.Set(key,owner,TimeSpan.FromHours(1));
        }
    }
    private bool Owns(string kind,string id)=>Owner is { } owner && cache.TryGetValue<Guid>((typeof(EmbeddedViewerAuthorization),kind,id),out var existing)&&existing==owner;
    public override void ReportOpening(string reportId,string documentId,XtraReport report)
    {
        if(Owner is not { } owner || !NativeReportDesignerBridge.TryReportName(report.Name,out var id) || id!=owner)
            throw new FaultException("Open the report draft in ERP before previewing.");
        using var buffer=new MemoryStream();report.SaveLayoutToXml(buffer);
        try { layouts.ValidateNativeStorageAsync(Principal,id,buffer.ToArray()).GetAwaiter().GetResult(); }
        catch(InvalidDataException ex) { throw new FaultException(ex.Message); }
        catch(UnauthorizedAccessException) { throw new FaultException("Report preview permission is unavailable."); }
        Map("report",reportId,owner);Map("document",documentId,owner);
        base.ReportOpening(reportId,documentId,report);
    }
    public override void BuildStarted(string reportId,string documentId,ReportBuildProperties buildProperties)
    {
        if(Owner is { } owner && Owns("report",reportId)) Map("document",documentId,owner);
        base.BuildStarted(reportId,documentId,buildProperties);
    }
    public override ExportedDocument ExportDocumentStarting(string documentId,string asyncExportOperationId,string format,ExportOptions options,
        PrintingSystemBase printingSystem,Func<ExportedDocument> doExportSynchronously)
    {
        if(Owner is not { } owner || !Owns("document",documentId)) throw new FaultException("Report document is unavailable.");
        Map("export",asyncExportOperationId,owner);
        return base.ExportDocumentStarting(documentId,asyncExportOperationId,format,options,printingSystem,doExportSynchronously);
    }
    public bool CanCreateDocument()=>Owner.HasValue;
    public bool CanCreateReport()=>Owner.HasValue;
    public bool CanReadDocument(string documentId)=>Owns("document",documentId);
    public bool CanReadReport(string reportId)=>Owns("report",reportId);
    public bool CanReleaseDocument(string documentId)=>Owns("document",documentId);
    public bool CanReleaseReport(string reportId)=>Owns("report",reportId);
    public bool CanReadExportedDocument(string exportedDocumentId)=>Owns("export",exportedDocumentId);
}

public sealed class NoDesignerConnections : IDataSourceWizardConnectionStringsProvider
{
    public Dictionary<string,string> GetConnectionDescriptions()=>new();
    public DataConnectionParametersBase GetDataConnectionParameters(string name)=>throw new FaultException("Use the approved report fields; database connections cannot be added.");
}
public sealed class NoDesignerConnectionFactory : IConnectionProviderFactory
{
    public IConnectionProviderService Create()=>new NoDesignerConnectionService();
    private sealed class NoDesignerConnectionService : IConnectionProviderService
    {
        public SqlDataConnection LoadConnection(string connectionName)=>throw new FaultException("Database connections are not available in Report Centre.");
    }
}

public sealed class EmbeddedDesignerStorage(IHttpContextAccessor http,AuthenticationStateProvider authentication,ReportLayoutCentreService layouts):ReportStorageWebExtension
{
    private ClaimsPrincipal Principal()
    {
        if(http.HttpContext?.User is { Identity.IsAuthenticated:true } principal) return principal;
        try { return authentication.GetAuthenticationStateAsync().GetAwaiter().GetResult().User; }
        catch(InvalidOperationException) { throw new FaultException("Sign in to ERP and reopen the designer."); }
    }
    private CancellationToken Cancellation=>http.HttpContext?.RequestAborted??CancellationToken.None;
    private static Guid Lease(string? name)=>NativeReportDesignerBridge.TryReportName(name,out var id)?id:throw new FaultException("Invalid report draft.");
    private T Guard<T>(Func<T> action)
    {
        try { return action(); }
        catch(UnauthorizedAccessException) { throw new FaultException("Design session unavailable. Open the draft again in Report Centre."); }
        catch(InvalidDataException ex) { throw new FaultException(ex.Message); }
    }
    public override bool IsValidUrl(string url)=>NativeReportDesignerBridge.TryReportName(url,out _);
    public override bool CanSetData(string url)
    {
        try { _=GetData(url);return true; } catch(FaultException) { return false; }
    }
    public override byte[] GetData(string url)=>Guard(()=>layouts.ReadNativeStorageAsync(Principal(),Lease(url),Cancellation).GetAwaiter().GetResult());
    public override Dictionary<string,string> GetUrls()=>Guard(()=>
    {
        var name=layouts.ActiveNativeStorageAsync(Principal(),Cancellation).GetAwaiter().GetResult();
        return name is null?new Dictionary<string,string>():new(){{name,"Current report draft"}};
    });
    public override void SetData(XtraReport report,string url)=>Guard(()=>
    {
        var id=Lease(url);
        if(!string.Equals(report.Name,NativeReportDesignerBridge.ReportName(id),StringComparison.Ordinal))
            throw new FaultException("This layout does not belong to the current draft.");
        using var buffer=new MemoryStream();report.SaveLayoutToXml(buffer);
        if(buffer.Length is <1 or >ReportLayoutCodec.MaxBytes) throw new FaultException("Layout exceeds supported size.");
        layouts.StageNativeStorageAsync(Principal(),id,buffer.ToArray(),Cancellation).GetAwaiter().GetResult();
        return true;
    });
    public override string SetNewData(XtraReport report,string defaultUrl)
    {
        // Save As is still the current ERP draft. The browser's naming prompt
        // cannot create files, other versions or overwrite the original report.
        var name=report.Name;
        SetData(report,name);
        return name;
    }
}
