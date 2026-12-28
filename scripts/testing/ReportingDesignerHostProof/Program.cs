using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using DevExpress.Blazor.Reporting;
using DevExpress.Security.Resources;
using DevExpress.XtraReports.Security;
using DevExpress.XtraReports.Web.Extensions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using ReportingDesignerHostProof;
using ReportingDesignerHostProof.Components;

// Initial, trusted browser compatibility lab ONLY. Never deploy or send malicious
// authenticated designer requests here: OS-level process isolation is not established.
if(args.Length is 1 or 2 && args[0] == "--verify-profile")
{
    ScriptPermissionManager.GlobalInstance=new ScriptPermissionManager(ExecutionMode.Deny);
    foreach(var setting in new[]{AccessSettings.StaticResources,AccessSettings.DataResources,AccessSettings.ReportingSpecificResources})
        setting.SetRules(DirectoryAccessRule.Deny(),UrlAccessRule.Deny());
    PilotNativeSeed.VerifyCurrentSeeds(args.Length == 2 ? args[1] : null);
    return;
}
if(Environment.GetEnvironmentVariable("DESIGNER_PROOF_ACK")!="SYNTHETIC_TRUSTED_ONLY")throw new InvalidOperationException("Explicit synthetic-only acknowledgement required.");
var token=Environment.GetEnvironmentVariable("DESIGNER_PROOF_TOKEN")??"";
if(token.Length!=64||token.Any(c=>!Uri.IsHexDigit(c)))throw new InvalidOperationException("A fresh 256-bit hex proof token is required.");
var basePath=Environment.GetEnvironmentVariable("DESIGNER_PROOF_PATHBASE")??"";
if(basePath is not ("" or "/erpweb"))throw new InvalidOperationException("Invalid proof PathBase.");
var target=Environment.GetEnvironmentVariable("DESIGNER_PROOF_TARGET")??PilotLayoutProfile.Invoice;
if(target is not (PilotLayoutProfile.Invoice or PilotLayoutProfile.PurchaseOrder))throw new InvalidOperationException("Invalid proof target.");
if(!int.TryParse(Environment.GetEnvironmentVariable("DESIGNER_PROOF_PORT"),out int port)||port is <1024 or >65535)throw new InvalidOperationException("Invalid proof port.");
var expectedHost=$"127.0.0.1:{port}";
var expectedOrigin=$"http://{expectedHost}";
// Browsers share localhost cookies across ports. This lab uses ephemeral keys and
// never accepts old sessions; give each run its own cookie namespace.
var cookieSuffix=Guid.NewGuid().ToString("N");
ScriptPermissionManager.GlobalInstance=new ScriptPermissionManager(ExecutionMode.Deny);
foreach(var setting in new[]{AccessSettings.StaticResources,AccessSettings.DataResources,AccessSettings.ReportingSpecificResources})
    setting.SetRules(DirectoryAccessRule.Deny(),UrlAccessRule.Deny());

var builder=WebApplication.CreateBuilder(new WebApplicationOptions{Args=[],EnvironmentName="Development",ContentRootPath=AppContext.BaseDirectory});
builder.Configuration.Sources.Clear(); // no ERP settings or configured connection strings
builder.WebHost.ConfigureKestrel(o=>{o.Listen(IPAddress.Loopback,port);o.Limits.MaxRequestBodySize=1024*1024;});
builder.WebHost.UseStaticWebAssets();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddOptions<KeyManagementOptions>().Configure(o=>o.XmlRepository=new ProofKeyRepository());
builder.Services.AddSingleton<ProofSession>();
builder.Services.AddSingleton(new ProofTarget(target));
builder.Services.AddHttpContextAccessor();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddMvc();
builder.Services.AddAuthentication("Proof").AddCookie("Proof",o=>
{
    o.Cookie.Name="NativeDesignerProof."+cookieSuffix;o.Cookie.Path=basePath==""?"/":basePath;o.Cookie.HttpOnly=true;o.Cookie.SameSite=SameSiteMode.Strict;
    o.ExpireTimeSpan=TimeSpan.FromMinutes(15);o.SlidingExpiration=false;
    o.Events.OnRedirectToLogin=c=>{c.Response.StatusCode=401;return Task.CompletedTask;};
    o.Events.OnRedirectToAccessDenied=c=>{c.Response.StatusCode=403;return Task.CompletedTask;};
});
builder.Services.AddAuthorization(o=>o.FallbackPolicy=new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
builder.Services.AddAntiforgery(o=>{o.Cookie.Name="NativeDesignerProof.Antiforgery."+cookieSuffix;o.Cookie.Path=basePath==""?"/":basePath;});
builder.Services.AddDevExpressBlazorReporting();
builder.Services.AddScoped<ReportStorageWebExtension,ReadOnlyProofStorage>();
var app=builder.Build();
if(basePath!="")app.UsePathBase(basePath);
app.Use(async(c,next)=>
{
    // Log only fixed, known routes and status codes. Never log credentials,
    // request bodies, query strings, serialized reports or cookie values.
    var route=c.Request.Path.Value;
    if(route is "/signin" or "/designer" or "/_framework/blazor.web.js" or "/_blazor/negotiate")
    {
        var method=HttpMethods.IsGet(c.Request.Method)?"GET":HttpMethods.IsPost(c.Request.Method)?"POST":"OTHER";
        c.Response.OnStarting(()=>{Console.WriteLine($"PROOF HTTP {method} {route} -> {c.Response.StatusCode}");return Task.CompletedTask;});
    }
    await next();
});
app.Use(async(c,next)=>
{
    if(c.Connection.RemoteIpAddress is not { } a||!IPAddress.IsLoopback(a)||c.Request.Host.Value!=expectedHost){c.Response.StatusCode=403;return;}
    if(basePath!=""&&c.Request.PathBase.Value!=basePath){c.Response.StatusCode=404;return;}
    if(c.Request.Headers.TryGetValue("Origin",out var origin)&&origin.ToString()!=expectedOrigin||
        c.Request.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site")
    {
        Console.WriteLine($"PROOF origin gate denied: origin={(origin.Count==0?"missing":origin.ToString()=="null"?"null":origin.ToString()==expectedOrigin?"expected":"other")}; fetch-site={(c.Request.Headers["Sec-Fetch-Site"].ToString() is "same-origin" or "same-site" or "cross-site" or "none" ? c.Request.Headers["Sec-Fetch-Site"].ToString() : "missing/other")}");
        c.Response.StatusCode=403;return;
    }
    // A no-referrer document can cause a browser's non-CORS form POST to send
    // Origin: null. Preserve exact origin checks; allow referrers only to this
    // same origin (the token is POST-only and never in the URL).
    c.Response.Headers.CacheControl="no-store";c.Response.Headers["X-Frame-Options"]="DENY";c.Response.Headers["Referrer-Policy"]="same-origin";
    await next();
});
app.UseAuthentication();
// Before *any* vendor middleware, static assets or Blazor endpoints, independently check
// a live session on each HTTP request. Circuit lifetime and individual native command and
// cached report ownership are deliberately NOT claimed by this initial HTTP boundary.
app.Use(async(c,next)=>
{
    if(c.Request.Path!="/signin"&&!c.RequestServices.GetRequiredService<ProofSession>().IsLive(c.User)) {c.Response.StatusCode=401;return;}
    await next();
});
app.UseStaticFiles();
app.UseRouting();
app.UseAuthorization();
app.UseAntiforgery();
app.UseDevExpressBlazorReporting();
app.MapGet("/signin",(HttpContext c,IAntiforgery af)=>
{
    var t=af.GetAndStoreTokens(c);
    return Results.Content($"<!doctype html><html><head><title>Synthetic designer proof</title></head><body><h1>Synthetic designer proof</h1><p>Trusted fixture only. No ERP credentials. Do not load external reports.</p><form method='post' action='{basePath}/signin'><input type='hidden' name='{HtmlEncoder.Default.Encode(t.FormFieldName)}' value='{HtmlEncoder.Default.Encode(t.RequestToken??"")}'><label>Proof token <input name='token' type='password' required autocomplete='off'></label><button>Open test designer</button></form></body></html>","text/html; charset=utf-8");
}).AllowAnonymous();
app.MapPost("/signin",async(HttpContext c,IAntiforgery af,ProofSession session)=>
{
    try{await af.ValidateRequestAsync(c);}catch(AntiforgeryValidationException){return Results.Text("Sign-in form expired. Reopen the sign-in page in a fresh private browser window.",statusCode:400);}
    var f=await c.Request.ReadFormAsync();var supplied=f["token"].ToString();
    if(supplied.Length!=64||!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token),Encoding.UTF8.GetBytes(supplied)))return Results.Text("Invalid proof token. Use the new synthetic token from the current PowerShell window.",statusCode:401);
    var principal=session.Start();await c.SignInAsync("Proof",principal);return Results.Redirect(basePath+"/designer");
}).AllowAnonymous();
app.MapGet("/session",(HttpContext c,IAntiforgery af)=>Results.Json(new { active=true, requestToken=af.GetAndStoreTokens(c).RequestToken }));
app.MapPost("/revoke",async(HttpContext c,IAntiforgery af,ProofSession session)=>
{
    try{await af.ValidateRequestAsync(c);}catch(AntiforgeryValidationException){return Results.BadRequest();}
    session.Revoke();await c.SignOutAsync("Proof");return Results.NoContent();
});
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.MapControllers();
Console.WriteLine($"TRUSTED SYNTHETIC DESIGNER ONLY: {expectedOrigin}{basePath}/signin");
app.Run();
