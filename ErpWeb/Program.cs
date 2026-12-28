using ErpWeb.Authentication;
using ErpWeb.Components;
using ErpWeb.Hosting;
using ErpWeb.Core;
using ErpWeb.Extensions.Host;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Menus;
using ErpWeb.Inventory;
using ErpWeb.Purchase;
using ErpWeb.Reporting;
using ErpWeb.Quality;
using ErpWeb.Sales;
using ErpWeb.Model;
using ErpWeb.UI;
using ErpWeb.UI.Components.Common.DataGrid;
using ErpWeb.UI.Services;
using ErpWeb.UI.Services.Theme;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Serilog;
using System.Threading.RateLimiting;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    // Machine/deployment overrides that must never be committed. appsettings.local.json is
    // git-ignored and can hold local credentials (see the "Einvoice" section). It is loaded
    // after the default providers, so matching values here override environment variables.
    builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true);

    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .Enrich.WithEnvironmentName()
        .Enrich.WithMachineName());

    builder.Services.AddRazorComponents()
        .AddInteractiveServerComponents();

    builder.Services.AddCascadingAuthenticationState();
    builder.Services.AddHttpContextAccessor();

    // Replace the default ServerAuthenticationStateProvider with a revalidating provider that re-checks
    // the live DB security state on an interval and refreshes the permission cache.
    builder.Services.AddScoped<AuthenticationStateProvider, ErpRevalidatingAuthenticationStateProvider>();
    builder.Services.AddDevExpressBlazor(options =>
    {
        options.SizeMode = DevExpress.Blazor.SizeMode.Medium;
    });
    builder.Services.AddMvc();

    builder.Services.AddErpWebDataProtection(builder.Configuration, builder.Environment);

    var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
        ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");

    builder.Services.AddErpWebModel(connectionString);
    builder.Services.AddErpWebCore(builder.Configuration);
    builder.AddErpReporting();
    // Explicit publish-time package graph. Only validated, host-referenced assemblies enter routing.
#if ERP_SAMPLE_GROUP
    var compiledExtensionAssemblies = new[] { typeof(ErpWeb.Extensions.SampleGroup.SampleGroupAssemblyMarker).Assembly };
    Func<IEnumerable<ErpWeb.Extensions.Abstractions.IExtensionRuleValidator>> compiledExtensionRules = ErpWeb.Extensions.SampleGroup.SampleGroupRules.Create;
#elif ERP_GROUP_ABC
    var compiledExtensionAssemblies = new[] { typeof(GroupABC.Customization.GroupABCAssemblyMarker).Assembly };
    Func<IEnumerable<ErpWeb.Extensions.Abstractions.IExtensionRuleValidator>> compiledExtensionRules = () => [];
#else
    var compiledExtensionAssemblies = Array.Empty<System.Reflection.Assembly>();
    Func<IEnumerable<ErpWeb.Extensions.Abstractions.IExtensionRuleValidator>> compiledExtensionRules = () => [];
#endif
    try
    {
        builder.Services.AddErpWebExtensions(builder.Configuration, builder.Environment.ContentRootPath, compiledExtensionAssemblies, compiledExtensionRules);
    }
    catch
    {
        // The outer startup logger catches exceptions. Preserve a failure exit code for release checks.
        Environment.ExitCode = 1;
        throw;
    }
    builder.Services.AddScoped<ICookieSignInService, CookieSignInService>();
    builder.Services.AddScoped<CookieSecurityRevalidationEvents>();
    builder.Services.AddScoped<CookiesService>();
    builder.Services.AddScoped<ThemeService>();
    builder.Services.AddScoped<PageNavigationGuard>();

    // The one navigation seam for pages (see ErpWeb.UI/Services/AppNavigation.cs).
    builder.Services.AddScoped<AppNavigation>();
    builder.Services.AddScoped<EntryPostSaveNoticeService>();

    builder.Services.AddScoped<IGridLayoutStorage, LocalStorageGridLayoutStorage>();

    // Cookie path must match the IIS sub-application (/erpweb). If PathBase is missing at SignIn
    // (proxy/IIS misconfig), the default cookie path becomes "/" and auth/menus break under /erpweb.
    var configuredBasePath = builder.Configuration.GetValue<string>("AppBasePath");
    var authCookiePath = string.IsNullOrWhiteSpace(configuredBasePath)
        ? null
        : "/" + configuredBasePath.Trim('/');

    builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(options =>
        {
            options.Cookie.Name = "ErpWeb.Auth";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.Cookie.SameSite = SameSiteMode.Lax;
            if (authCookiePath is not null)
            {
                options.Cookie.Path = authCookiePath;
            }

            options.LoginPath = "/login";
            options.LogoutPath = "/account/logout";
            options.AccessDeniedPath = "/unauthorized";
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = true;
            options.EventsType = typeof(CookieSecurityRevalidationEvents);
        });

    builder.Services.AddAuthorization(options =>
    {
        options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build();

        // Normal ERP access requires the forced-password-change gate to be cleared. A user with
        // change_password = "true" is authenticated but must not reach business pages/endpoints.
        options.AddPolicy(ErpAuthPolicies.ErpAccess, policy =>
            policy.RequireAuthenticatedUser()
                  .RequireAssertion(ctx =>
                      !string.Equals(
                          ctx.User.FindFirst(AppClaimTypes.ChangePassword)?.Value,
                          "true",
                          StringComparison.OrdinalIgnoreCase)));
    });

    // Rate limiting for the anonymous auth/recovery endpoints only. Limits are deliberately not
    // extremely low because SME users may share a NAT/public IP, and there is no permanent lockout.
    builder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        options.AddPolicy("auth-login", context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 60,
                    Window = TimeSpan.FromMinutes(1)
                }));

        options.AddPolicy("auth-recovery", context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(1)
                }));

        // Submitting a reset token is a credential-bearing operation, so it is throttled like login
        // rather than like the request form.
        options.AddPolicy("auth-reset", context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 20,
                    Window = TimeSpan.FromMinutes(1)
                }));
    });

    var app = builder.Build();

    DataProtectionKeyRing.LogStartupDiagnostics(app.Services, builder.Configuration, app.Environment);

    // Deployment base path. When the app is hosted below the site root - an IIS sub-application such as
    // https://host/erpweb - the request path arrives carrying that prefix (ANCM passes it through), so
    // it must be stripped here or routing, MapStaticAssets, the Blazor SignalR hub and every cookie
    // redirect miss. This must run FIRST: everything downstream (including routing) reads the path.
    //
    // "AppBasePath" is blank by default, which keeps the shipped at-the-site-root behaviour unchanged.
    // It is also harmless if it is set and the app is served at the root: UsePathBase only strips a
    // prefix that is actually present, otherwise it is a no-op.
    var appBasePath = builder.Configuration.GetValue<string>("AppBasePath");
    if (!string.IsNullOrWhiteSpace(appBasePath))
    {
        app.UsePathBase("/" + appBasePath.Trim('/'));
        Log.Information("Deployment base path applied: {PathBase}", appBasePath);
    }

    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error", createScopeForErrors: true);
        app.UseHsts();
    }

    app.UseSerilogRequestLogging(options =>
    {
        options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
        {
            diagnosticContext.Set("RequestHost", httpContext.Request.Host.Value);
            diagnosticContext.Set("UserName", httpContext.User.Identity?.Name ?? "anonymous");
        };
        options.GetLevel = (httpContext, elapsed, ex) =>
            ex is not null || httpContext.Response.StatusCode >= 500
                ? Serilog.Events.LogEventLevel.Error
                : Serilog.Events.LogEventLevel.Verbose;
    });

    app.UseHttpsRedirection();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseAntiforgery();
    app.UseRateLimiter();
    app.UseEmbeddedReportDesigner();

    app.MapAccountEndpoints();
    app.MapMenuAdminEndpoints();
    app.MapIvStockMasterExportEndpoints();
    app.MapIvBalanceLotExportEndpoints();
    app.MapIvTrxInquiryExportEndpoints();
    app.MapIvStockCardExportEndpoints();
    app.MapIvStockAlertsExportEndpoints();
    app.MapIvStockSummaryExportEndpoints();
    app.MapIvStockCountVarianceExportEndpoints();
    app.MapIvStockValueExportEndpoints();
    app.MapIvItemCostInquiryExportEndpoints();
    app.MapErpReportingEndpoints();
    app.MapIvStockMasterImageEndpoints();
    app.MapSaCustExportEndpoints();
    app.MapPoSupplierExportEndpoints();
    app.MapPoMasterRefExportEndpoints();
    app.MapPoCjExportEndpoints();
    app.MapSaMasterRefExportEndpoints();
    app.MapSaAnalysisExportEndpoints();
    app.MapSaInquiryExportEndpoints();
    app.MapSaPriceMaintenanceExportEndpoints();
    app.MapSaPriceChangeHistoryExportEndpoints();
    app.MapPoInquiryExportEndpoints();
    app.MapQaInquiryExportEndpoints();
    app.MapPoProcurementKpiEndpoints();
    app.MapSaItemFamilyExportEndpoints();
    app.MapPoSupplierAttachmentEndpoints();
    app.MapPoPrAttachmentEndpoints();
    app.MapPoOrderAttachmentEndpoints();
    app.MapStaticAssets().AllowAnonymous();
    app.MapRazorComponents<App>()
        .AddInteractiveServerRenderMode()
        .AddAdditionalAssemblies(new[] { typeof(UiAssemblyMarker).Assembly }.Concat(app.Services.GetRequiredService<ExtensionPageCatalogue>().Assemblies).ToArray());

    var menusOptions = app.Services.GetRequiredService<IOptions<MenusOptions>>().Value;
    if (menusOptions.SyncOnStartup)
    {
        using var scope = app.Services.CreateScope();
        var sync = scope.ServiceProvider.GetRequiredService<IMenuSyncService>();
        var syncResult = sync.SyncFromXmlAsync().GetAwaiter().GetResult();
        if (!syncResult.Success)
        {
            throw new InvalidOperationException(
                "Menu XML synchronization failed at startup: " + string.Join("; ", syncResult.Errors));
        }

        Log.Information(
            "Startup menu sync completed. Inserted={Inserted} Updated={Updated} Disabled={Disabled}",
            syncResult.InsertedCount, syncResult.UpdatedCount, syncResult.DisabledCount);
    }

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}
