using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Probe.Contracts;
using Probe.Host;

var passed = new List<string>();
void Check(bool condition, string name) { if (!condition) throw new Exception(name); passed.Add(name); Console.WriteLine("PASS " + name); }
async Task<bool> Rejected(Func<Task> work) { try { await work(); return false; } catch (InvalidOperationException) { return true; } }
var allowed = new Entitlement(true, "COMPA", "MAIN", true, true, true);
Check(allowed.Allows("COMPA"), "Company A permitted");
foreach (var denied in new[] { allowed with { ErpAccess = false }, allowed with { Company = "COMPB" },
    allowed with { Branch = null }, allowed with { Branch = "TOOLONG" }, allowed with { TrustedPackage = false },
    allowed with { ActiveBinding = false }, allowed with { MenuPermission = false }, allowed with { BranchDenied = true } })
    Check(!denied.Allows("COMPA"), "Entitlement denies " + JsonSerializer.Serialize(denied));

// HtmlRenderer executes real Blazor component lifecycle, not a hand-written imitation.
var groupPath = args.Single();
var group = Assembly.LoadFrom(groupPath);
var companyA = group.GetType("GroupABC.Customization.CompanyA")!;
var companyB = group.GetType("GroupABC.Customization.CompanyB")!;
async Task<int> Render(Type page, Entitlement policy)
{
    var services = new ServiceCollection().AddLogging().AddSingleton(policy).AddSingleton<ReadCounter>()
        .AddSingleton<IProbePolicy>(new FixtureAuthority(policy)).AddSingleton<FixtureAudit>()
        .AddSingleton<IProbeBusinessData,FixtureBusiness>().AddSingleton<IProbePageCache,EmptyFixtureCache>().BuildServiceProvider();
    await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
    await renderer.Dispatcher.InvokeAsync(async () => {
        var result = await renderer.RenderComponentAsync<GuardedOutlet>(ParameterView.FromDictionary(new Dictionary<string,object?> {
            [nameof(GuardedOutlet.Route)] = new RouteData(page, new Dictionary<string,object?>()) }));
        var text = result.ToHtmlString();
        if (!policy.Allows(page == companyA ? "COMPA" : "COMPB") && !text.Contains("Denied before data load")) throw new Exception("Missing deny rendering");
    });
    return services.GetRequiredService<ReadCounter>().Reads;
}
Check(await Render(companyA, allowed) == 1, "Allowed component initializes once");
Check(await Render(companyB, allowed) == 0, "Direct foreign company route: menu permission cannot override tenant denial");
Check(await Render(companyA, allowed with { ActiveBinding = false }) == 0, "Revoked company: zero child reads");
Check(await Render(companyA, allowed with { BranchDenied = true }) == 0, "Branch override denial: zero child reads");

var stable = new MemoryReader();
var pinned = await ConsistentPolicy.PinAsync(stable);
Check(pinned.Bindings["required"] && pinned.Version == new PolicyVersion(1,1), "Stable immutable policy pinned");
var race = new MemoryReader();
race.AfterBindings = () => { race.AfterBindings = null; race.Change(new(2,1), false); };
var afterRace = await ConsistentPolicy.PinAsync(race);
Check(!afterRace.Bindings["required"] && afterRace.Version.Company == 2, "Concurrent company revoke retries mixed generation");
var globalRace = new MemoryReader();
globalRace.AfterBindings = () => { globalRace.AfterBindings = null; globalRace.Change(new(1,2), false); };
Check(!(await ConsistentPolicy.PinAsync(globalRace)).Bindings["required"], "Concurrent global revoke retries mixed generation");
var churn = new MemoryReader();
churn.AfterBindings = () => churn.Change(new(churn.Current.Version.Company + 1, 1), false);
Check(await Rejected(async () => await ConsistentPolicy.PinAsync(churn)), "Bounded policy retries fail closed under continuous edits");
var outage = new MemoryReader { Fail = true };
Check(await Rejected(async () => await ConsistentPolicy.PinAsync(outage)), "Authority outage fails closed");
stable.Change(new(2,2), false);
Check(pinned.Bindings["required"] && !stable.Current.Bindings["required"], "Pinned immutable in-flight snapshot survives later revoke");

var temp = Path.Combine(Path.GetTempPath(), "extension-manifest-" + Guid.NewGuid().ToString("N") + ".json");
var entry = new ManifestEntry(group.GetName().Name!, group.GetName().Version!.ToString(), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(group.Location))), 1);
try {
    File.WriteAllText(temp, JsonSerializer.Serialize(new[] { entry }));
    PackageTrust.Verify([group], temp); passed.Add("Trusted manifest accepted");
    File.WriteAllText(temp, JsonSerializer.Serialize(new[] { entry with { Sha256 = new string('0',64) } }));
    Check(await Rejected(() => { PackageTrust.Verify([group],temp); return Task.CompletedTask; }), "Wrong assembly hash rejected");
    File.WriteAllText(temp, JsonSerializer.Serialize(new[] { entry with { Version = "9.0.0.0" } }));
    Check(await Rejected(() => { PackageTrust.Verify([group],temp); return Task.CompletedTask; }), "Wrong installed version rejected");
    Check(await Rejected(() => { PackageTrust.Verify([group],null); return Task.CompletedTask; }), "Missing required allowlist rejected");
    PackageTrust.Verify([], null); passed.Add("Empty standard installation accepted");
    var checks = Assembly.GetExecutingAssembly();
    var collision = new ManifestEntry(checks.GetName().Name!, checks.GetName().Version!.ToString(), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(checks.Location))),1);
    File.WriteAllText(temp, JsonSerializer.Serialize(new[] { collision }));
    Check(await Rejected(() => { PackageTrust.Verify([checks],temp); return Task.CompletedTask; }), "Duplicate literal route rejected");
} finally { File.Delete(temp); }
Console.WriteLine(JsonSerializer.Serialize(new { passed = passed.Count, failed = 0, sqlServer = "NOT RUN", browserInteractive = "NOT RUN", iis = "NOT RUN" }));

sealed class MemoryReader : IPolicyReader
{
    public PolicySnapshot Current = new(new(1,1), ImmutableDictionary<string,bool>.Empty.Add("required",true));
    public Action? AfterBindings;
    public bool Fail;
    public void Change(PolicyVersion version, bool enabled) => Current = new(version, ImmutableDictionary<string,bool>.Empty.Add("required",enabled));
    public Task<PolicyVersion> VersionAsync(CancellationToken ct) => Fail ? throw new InvalidOperationException("Synthetic authority outage") : Task.FromResult(Current.Version);
    public Task<ImmutableDictionary<string,bool>> BindingsAsync(CancellationToken ct) { var bindings = Current.Bindings; AfterBindings?.Invoke(); return Task.FromResult(bindings); }
}
[Route("/collision")] sealed class CollisionOne : ComponentBase;
[Route("/collision")] sealed class CollisionTwo : ComponentBase;
