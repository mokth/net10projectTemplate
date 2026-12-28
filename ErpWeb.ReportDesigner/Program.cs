using System.Security.Claims;
using DevExpress.Blazor.Reporting;
using DevExpress.Security.Resources;
using DevExpress.XtraReports.Security;
using DevExpress.XtraReports.Web.Extensions;
using ErpWeb.ReportDesigner;
using ErpWeb.ReportDesigner.Components;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;

// Same Windows server / separate restricted IIS application pool. No ERP
// resources or ERP connection strings should be readable by this identity.
var settings=WorkerSettings.FromEnvironment();
ScriptPermissionManager.GlobalInstance=new ScriptPermissionManager(ExecutionMode.Deny);
foreach(var setting in new[]{AccessSettings.StaticResources,AccessSettings.DataResources,AccessSettings.ReportingSpecificResources})
    setting.SetRules(DirectoryAccessRule.Deny(),UrlAccessRule.Deny());

var builder=WebApplication.CreateBuilder(args);
builder.Configuration.Sources.Clear();
builder.WebHost.ConfigureKestrel(o=>
{
    o.Limits.MaxRequestBodySize=2*1024*1024;
    if(settings.LocalDevelopment) o.ListenLocalhost(settings.Origin.Port);
});
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<WorkerSession>();
builder.Services.AddSingleton<WorkerTransport>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddDataProtection().AddKeyManagementOptions(o=>o.XmlRepository=new DesignerMemoryKeyRepository());
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddMvc();
builder.Services.AddAuthentication("Designer").AddCookie("Designer",o=>
{
    o.Cookie.Name=(settings.LocalDevelopment?"WincomLocalDesigner-":"__Host-WincomDesigner-")+Guid.NewGuid().ToString("N");
    o.Cookie.Path="/";o.Cookie.HttpOnly=true;o.Cookie.SecurePolicy=settings.LocalDevelopment?CookieSecurePolicy.None:CookieSecurePolicy.Always;
    o.Cookie.SameSite=SameSiteMode.Lax;o.ExpireTimeSpan=TimeSpan.FromMinutes(15);o.SlidingExpiration=false;
    o.Events.OnRedirectToLogin=c=>{c.Response.StatusCode=401;return Task.CompletedTask;};
    o.Events.OnRedirectToAccessDenied=c=>{c.Response.StatusCode=403;return Task.CompletedTask;};
});
builder.Services.AddAuthorization(o=>o.FallbackPolicy=new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
builder.Services.AddAntiforgery();
builder.Services.AddDevExpressBlazorReporting();
builder.Services.AddScoped<ReportStorageWebExtension, DesignerStorage>();
var app=builder.Build();
// The local launcher owns this worker. Closing its console must not leave a
// hidden designer process holding the old DLL or HTTP port indefinitely.
if(settings.LocalDevelopment && int.TryParse(Environment.GetEnvironmentVariable("REPORT_DESIGNER_PARENT_PID"),out var parentPid))
{
    _=Task.Run(async()=>
    {
        try
        {
            using var parent=System.Diagnostics.Process.GetProcessById(parentPid);
            await parent.WaitForExitAsync(app.Lifetime.ApplicationStopping);
            app.Lifetime.StopApplication();
        }
        catch(ArgumentException) { app.Lifetime.StopApplication(); }
        catch(OperationCanceledException) when(app.Lifetime.ApplicationStopping.IsCancellationRequested) { }
    });
}
app.Use(async(c,next)=>
{
    c.Response.Headers.CacheControl="no-store";
    c.Response.Headers["X-Content-Type-Options"]="nosniff";
    c.Response.Headers["X-Frame-Options"]="DENY";
    c.Response.Headers["Referrer-Policy"]="same-origin";
    if((settings.LocalDevelopment
        ? c.Connection.RemoteIpAddress is not { } remote || !System.Net.IPAddress.IsLoopback(remote) ||
          c.Connection.LocalIpAddress is not { } local || !System.Net.IPAddress.IsLoopback(local)
        : !c.Request.IsHttps) || !string.Equals(c.Request.Host.Value,settings.Origin.Authority,StringComparison.OrdinalIgnoreCase))
    {c.Response.StatusCode=403;return;}
    var isLaunch=c.Request.Path=="/launch"&&HttpMethods.IsPost(c.Request.Method);
    var origin=c.Request.Headers.Origin.ToString();
    if(isLaunch ? origin!=settings.ErpOrigin.GetLeftPart(UriPartial.Authority) :
        (origin.Length>0&&origin!=settings.Origin.GetLeftPart(UriPartial.Authority)) ||
        c.Request.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site")
    {c.Response.StatusCode=403;return;}
    await next();
});
app.UseAuthentication();
app.Use(async(c,next)=>
{
    var launch=c.Request.Path=="/launch"&&HttpMethods.IsPost(c.Request.Method);
    if(!launch&&!c.RequestServices.GetRequiredService<WorkerSession>().IsLive(c.User))
    {c.Response.StatusCode=401;return;}
    await next();
});
app.UseStaticFiles();
app.UseRouting();
app.UseAuthorization();
app.UseAntiforgery();
app.UseDevExpressBlazorReporting();
app.MapPost("/launch",async(HttpContext context,WorkerTransport transport,WorkerSession session,CancellationToken ct)=>
{
    if(!context.Request.HasFormContentType || context.Request.ContentLength is not (>0 and <=2048)) return Results.BadRequest();
    var form=await context.Request.ReadFormAsync(ct);
    var ticket=form["ticket"].ToString();
    if(!Guid.TryParse(form["leaseId"],out var leaseId)||ticket.Length!=64||!ticket.All(Uri.IsHexDigit)) return Results.BadRequest();
    if(!session.TryReserve(leaseId)) return Results.Text("The designer is busy. Close unused designer tabs or wait for expiry.",statusCode:409);
    try
    {
        var seed=await transport.ClaimAsync(leaseId,ticket,ct);
        var principal=session.Start(seed,ticket);
        await context.SignInAsync("Designer",principal);
        // The cross-origin POST must finish before navigating to the worker.
        // A normal same-origin link avoids cross-site redirect metadata.
        return Results.Content("<!doctype html><html><head><title>Report Designer</title></head><body><p>Opening DevExpress Report Designer… <a href='/designer'>Open designer</a></p><script>location.replace('/designer');</script></body></html>","text/html; charset=utf-8");
    }
    catch
    {
        session.CancelReservation(leaseId);
        return Results.Text("Unable to open the designer. Return to Report Centre and open Design again.",statusCode:403);
    }
}).AllowAnonymous().DisableAntiforgery(); // exact ERP Origin + single-use secret POST
app.MapPost("/close",async(HttpContext c,WorkerSession session)=>
{
    if(c.Request.Headers.Origin.ToString()!=settings.Origin.GetLeftPart(UriPartial.Authority)||
       !c.Request.HasFormContentType||c.Request.ContentLength is not (>0 and <=1024)||
       session.Get(c.User) is not { } lease) return Results.StatusCode(403);
    var form=await c.Request.ReadFormAsync();
    if(form["closeToken"].ToString()!=lease.CloseToken) return Results.StatusCode(403);
    session.Revoke(c.User);await c.SignOutAsync("Designer");return Results.Text("Designer closed. Return to ERP Report Centre.");
}).DisableAntiforgery(); // exact Origin, live cookie, and per-session close token
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.MapControllers();
app.Run();
