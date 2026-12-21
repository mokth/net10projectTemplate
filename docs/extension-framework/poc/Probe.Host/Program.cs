using Microsoft.AspNetCore.DataProtection;
using Probe.Contracts;
using Probe.Host;

var builder = WebApplication.CreateBuilder(args);
// Fixture uses NO production configuration, authentication, SQL, ERP DI or business service.
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddScoped<ReadCounter>();
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
#if GROUPABC
var groups = new[] { typeof(GroupABC.Customization.Marker).Assembly };
#else
var groups = Array.Empty<System.Reflection.Assembly>();
#endif
// Manifest is provided by the independent test release step, not by the assembly itself.
PackageTrust.Verify(groups, builder.Configuration["ProbeManifest"]);
builder.Services.AddSingleton(new PackageRegistry(groups));
// Fixed trusted server fixture Company A. URL/query parameters NEVER select the tenant.
builder.Services.AddSingleton(new FixtureAuthority(new Entitlement(true,"COMPA","MAIN",true,true,true)));
builder.Services.AddSingleton<IProbePolicy>(sp=>sp.GetRequiredService<FixtureAuthority>());
builder.Services.AddSingleton<FixtureAudit>();
builder.Services.AddScoped<IProbeBusinessData,FixtureBusiness>();
builder.Services.AddScoped<IProbePageCache,FixturePageCache>();
var app = builder.Build();
var pathBase = builder.Configuration["ProbePathBase"];
if (!string.IsNullOrEmpty(pathBase)) app.UsePathBase(pathBase);
app.UseRouting();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode().AddAdditionalAssemblies(groups);
app.Run();
public partial class Program;
