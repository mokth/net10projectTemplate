using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using DevExpress.Blazor;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using ReportingSpike;
using ReportingSpike.Components;

// Deliberately NOT added to ErpWeb.slnx or referenced by any ERP project.
if (args.Contains("--self-test", StringComparer.Ordinal))
{
    SpikeSelfTest.Run();
    return;
}
if (args.SequenceEqual(new[]{"--quick-settings-proof"},StringComparer.Ordinal))
{
    await QuickSettingsProof.RunAsync();
    return;
}

var builder = WebApplication.CreateBuilder(args);
if (!builder.Environment.IsDevelopment())
    throw new InvalidOperationException("Disposable synthetic spike: Development only. Do not deploy it to customers.");
var basePath = Environment.GetEnvironmentVariable("SPIKE_PATHBASE") ?? "";
if (basePath != "" && basePath != "/erpweb")
    throw new InvalidOperationException("SPIKE_PATHBASE must be empty or /erpweb.");

builder.Services.AddSingleton<SpikeSessions>();
// Only for this disposable in-memory host; no writes to the ERP or machine key ring.
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
// The hosted key manager also needs an in-memory repository, independently of the
// IDataProtectionProvider above. Avoid even attempted writes to a profile key ring.
builder.Services.AddOptions<KeyManagementOptions>().Configure(options =>
    options.XmlRepository = new SpikeMemoryKeyRepository());
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, SpikeAuthStateProvider>();
builder.Services.AddDevExpressBlazor();
builder.Services.AddDevExpressServerSideBlazorReportViewer();
builder.WebHost.UseWebRoot("wwwroot");
builder.WebHost.UseStaticWebAssets();
builder.Services.AddAntiforgery(o => o.Cookie.Path = basePath == "" ? "/" : basePath);
builder.Services.AddAuthentication("SpikeCookie").AddCookie("SpikeCookie", options =>
{
    options.Cookie.Name = "ReportingSpike.Auth";
    options.Cookie.Path = basePath == "" ? "/" : basePath;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.ExpireTimeSpan = TimeSpan.FromMinutes(15);
    options.SlidingExpiration = false;
    options.Events = new CookieAuthenticationEvents
    {
        OnValidatePrincipal = async context =>
        {
            if (context.HttpContext.RequestServices.GetRequiredService<SpikeSessions>().Resolve(context.Principal) is null)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync("SpikeCookie");
            }
        },
        OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; },
        OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; }
    };
});
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    options.AddPolicy("SpikeReport", policy => policy.RequireAuthenticatedUser().AddRequirements(new SpikeReportRequirement()));
});
builder.Services.AddSingleton<IAuthorizationHandler, SpikeReportHandler>();

var app = builder.Build();
if (basePath != "") app.UsePathBase(basePath);
app.Use(async (context, next) =>
{
    // No remotely accessible mock login. Synthetic even if accidentally launched on a LAN binding.
    if (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address))
    {
        context.Response.StatusCode = 403;
        return;
    }
    if (basePath != "" && context.Request.PathBase.Value != basePath)
    {
        context.Response.StatusCode = 404;
        return;
    }
    await next();
});
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapGet("/spike/signin", (HttpContext context, IAntiforgery antiforgery) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var token = antiforgery.GetAndStoreTokens(context);
    var action = HtmlEncoder.Default.Encode(context.Request.PathBase + "/spike/signin");
    return Results.Content($"""
        <!doctype html><html lang="en"><head><title>Synthetic Reporting Spike</title></head><body>
        <h1>Development-only synthetic reporting sign-in</h1>
        <p>Use synthetic identities only. No ERP data or credentials.</p>
        <form method="post" action="{action}">
        <input type="hidden" name="{HtmlEncoder.Default.Encode(token.FormFieldName)}" value="{HtmlEncoder.Default.Encode(token.RequestToken ?? "")}">
        <label for="identity">Synthetic identity</label><select id="identity" name="identity">
        <option>alice</option><option>bob</option><option>branch2</option><option>printonly</option><option>denied</option><option>forced</option>
        </select><button type="submit">Sign in</button></form></body></html>
        """, "text/html; charset=utf-8");
}).AllowAnonymous();

app.MapPost("/spike/signin", async (HttpContext context, IAntiforgery antiforgery, SpikeSessions sessions) =>
{
    if (!await ValidateAntiforgery(context, antiforgery)) return Results.BadRequest();
    var form = await context.Request.ReadFormAsync();
    var identity = SpikeSessions.FindIdentity(form["identity"].ToString());
    if (identity is null) return Results.BadRequest();
    sessions.Revoke(context.User);
    ClaimsPrincipal principal;
    try { principal = sessions.Create(identity); }
    catch (SpikeSessionLimitException) { return Results.StatusCode(429); }
    await context.SignInAsync("SpikeCookie", principal);
    return Results.Redirect(context.Request.PathBase + "/reports/INV-001");
}).AllowAnonymous();

app.MapGet("/spike/pdf/{documentNo}", (string documentNo, HttpContext context, SpikeSessions sessions) =>
{
    if (!sessions.CanRender(context.User)) return Results.Forbid();
    var data = sessions.Read(context.User, documentNo);
    if (data is null) return Results.NotFound();
    using var report = SpikeReportFactory.Create(data);
    using var stream = new MemoryStream();
    report.ExportToPdf(stream);
    // Recheck server authorization after rendering and before releasing the result.
    if (!sessions.CanRender(context.User)) return Results.Forbid();
    if (stream.Length > 2 * 1024 * 1024) return Results.StatusCode(413);
    context.Response.Headers.CacheControl = "no-store, private";
    return Results.File(stream.ToArray(), "application/pdf", "synthetic-invoice.pdf");
}).RequireAuthorization("SpikeReport");

app.MapGet("/spike/session", (HttpContext context, SpikeSessions sessions) =>
{
    var stamp = sessions.ViewStamp(context.User);
    if (stamp is null) return Results.Forbid();
    context.Response.Headers.CacheControl = "no-store";
    return Results.Ok(new { Authorized = true, ViewStamp = stamp });
}).RequireAuthorization("SpikeReport");

// Safe landing page for a browser that lost its authenticated circuit. No
// document data or session state, and no dependency on SignalR or DevExpress.
app.MapGet("/spike/unavailable", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var signIn = HtmlEncoder.Default.Encode(context.Request.PathBase + "/spike/signin");
    return Results.Content($"""
        <!doctype html><html lang="en"><head><title>Report not available</title></head><body>
        <h1>Report not available.</h1><p>The report session ended or could not be verified.</p>
        <a href="{signIn}">Synthetic sign-in</a></body></html>
        """, "text/html; charset=utf-8");
}).AllowAnonymous();

app.MapGet("/spike/revoke", (HttpContext context, IAntiforgery antiforgery) =>
{
    var token = antiforgery.GetAndStoreTokens(context);
    context.Response.Headers.CacheControl = "no-store";
    return Results.Content($"""
        <form method="post" action="{HtmlEncoder.Default.Encode(context.Request.PathBase + "/spike/revoke")}">
        <input type="hidden" name="{HtmlEncoder.Default.Encode(token.FormFieldName)}" value="{HtmlEncoder.Default.Encode(token.RequestToken ?? "")}">
        <button type="submit">Revoke synthetic session</button>
        <button type="submit" formaction="{HtmlEncoder.Default.Encode(context.Request.PathBase + "/spike/revoke-print")}">Revoke synthetic print permission only</button></form>
        """, "text/html; charset=utf-8");
}).RequireAuthorization();

app.MapPost("/spike/revoke-print", async (HttpContext context, IAntiforgery antiforgery, SpikeSessions sessions) =>
{
    if (!await ValidateAntiforgery(context, antiforgery)) return Results.BadRequest();
    sessions.RevokePrintPermissionForProof(context.User);
    // Deliberately retain valid authentication cookie, to exercise stale grants.
    return Results.NoContent();
}).RequireAuthorization();

app.MapPost("/spike/revoke", async (HttpContext context, IAntiforgery antiforgery, SpikeSessions sessions) =>
{
    if (!await ValidateAntiforgery(context, antiforgery)) return Results.BadRequest();
    sessions.Revoke(context.User);
    await context.SignOutAsync("SpikeCookie");
    return Results.NoContent();
}).RequireAuthorization();

// Only report routes exist in this disposable host. Require the same server-side
// report policy for the mapped interactive infrastructure, including hub negotiation.
app.MapRazorComponents<App>().AddInteractiveServerRenderMode().RequireAuthorization("SpikeReport");
app.Run();

static async Task<bool> ValidateAntiforgery(HttpContext context, IAntiforgery antiforgery)
{
    try { await antiforgery.ValidateRequestAsync(context); return true; }
    catch (AntiforgeryValidationException) { return false; }
}

internal sealed class SpikeReportRequirement : IAuthorizationRequirement;
internal sealed class SpikeReportHandler(SpikeSessions sessions) : AuthorizationHandler<SpikeReportRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, SpikeReportRequirement requirement)
    {
        if (sessions.CanRender(context.User)) context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

// Disposable synthetic-only key repository; production must keep its existing key ring.
internal sealed class SpikeMemoryKeyRepository : IXmlRepository
{
    private readonly List<System.Xml.Linq.XElement> _elements = new();
    public IReadOnlyCollection<System.Xml.Linq.XElement> GetAllElements()
    {
        lock (_elements) return _elements.Select(x => new System.Xml.Linq.XElement(x)).ToArray();
    }
    public void StoreElement(System.Xml.Linq.XElement element, string friendlyName)
    {
        lock (_elements) _elements.Add(new System.Xml.Linq.XElement(element));
    }
}
