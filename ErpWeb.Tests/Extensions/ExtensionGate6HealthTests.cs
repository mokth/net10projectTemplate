using System.Collections.Immutable;
using System.Text.Json;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Extensions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionGate6HealthTests : IAsyncLifetime
{
    const string Id = "wincom.health-fixture";
    readonly SqliteConnection connection = new("Data Source=:memory:");
    readonly Guard guard = new();
    Factory factory = default!;
    readonly Registry registry = new();
    ExtensionHealthService Service(IExtensionPolicyStore? store = null) =>
        new(guard, registry, store ?? new ExtensionPolicyStore(factory), factory);

    sealed class Guard : IExtensionAdministrationGuard
    {
        public bool Allowed = true;
        public string Company = "COMPA";
        public Task<ExtensionAdminIdentity?> GetIdentityAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<ExtensionAdminIdentity?>(Allowed
                ? new(new TenantScope { CompanyCode = Company, BranchCode = "MAIN", UserId = "OWNER" },
                    "1", new(true, true, Company, "MAIN")) : null);
        }
    }

    sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public int Reads;
        public AppDbContext CreateDbContext() { Reads++; return new(options); }
    }

    sealed class Registry : IExtensionPackageRegistry
    {
        public ImmutableArray<InstalledExtensionPackage> Packages { get; set; } =
            [new(Id, "1.0.0", "HealthFixture", "1.0.0.0", new string('A',64), 1)
            {
                Rules = [new("so.reference-required", "Reference required", 1, ExtensionDocumentKind.SalesOrder, "Ref1")],
                Pages = [new("so-entry", "SA_SO", "SO entry", 1, "Fixture.Entry", ScreenKind: "ENTRY")],
                Settings = [
                    new(SoExtensionFieldContract.EnableSetting, "SO fields", ExtensionSettingKind.Boolean, "false"),
                    new(PoExtensionFieldContract.EnableSetting, "PO fields", ExtensionSettingKind.Boolean, "false"),
                    new("support.reference", "Reference", ExtensionSettingKind.Text, "", 20)],
                SoFields = [new("reference", "Reference", SoExtensionFieldKind.Text, 1)],
                PoFields = [new("reference", "Reference", SoExtensionFieldKind.Text, 1)],
                SoFieldCatalogueSha256 = new string('B',64),
                PoFieldCatalogueSha256 = new string('C',64)
            }];
    }

    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        factory = new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.AdExtensionCacheStates.Add(new() { ScopeKey = "GLOBAL", CacheVersion = 2 });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await connection.DisposeAsync();

    [Fact]
    public async Task Denied_before_any_database_or_store_read()
    {
        guard.Allowed = false;
        var before = factory.Reads;
        var store = new Mock<IExtensionPolicyStore>(MockBehavior.Strict);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Service(store.Object).CheckAsync());
        Assert.Equal(before, factory.Reads);
        store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Standard_host_is_healthy_without_package_and_without_writes()
    {
        registry.Packages = [];
        var report = await Service().CheckAsync();
        Assert.True(report.PolicySnapshotStable);
        Assert.Equal(2, report.GlobalVersion);
        Assert.Equal(0, report.CompanyVersion);
        Assert.Empty(report.Packages);
        Assert.Empty(report.Issues);
        Assert.Equal(10, report.SchemaChecks.Length);
        Assert.All(report.SchemaChecks, check => Assert.True(check.Queryable));
        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.AdExtensionOperationAudits.ToListAsync());
        Assert.Single(await db.AdExtensionCacheStates.ToListAsync());
    }

    [Fact]
    public async Task Uninstalled_schema_is_reported_without_raw_sql_or_implicit_repair()
    {
        await using var db = factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE AdPoExtensionFieldValue;");
        var report = await Service().CheckAsync();
        Assert.Contains(report.SchemaChecks, x => x.ObjectName == "AdPoExtensionFieldValue" && !x.Queryable);
        Assert.Contains(report.Issues, x => x.Code == "SCHEMA_UNAVAILABLE" && x.Subject == "AdPoExtensionFieldValue");
        Assert.DoesNotContain("SQLite Error", JsonSerializer.Serialize(report));
        Assert.Empty(await db.AdExtensionOperationAudits.ToListAsync());
    }

    private async Task Seed(bool wrongHash = false, bool stale = false, bool denyBranch = false)
    {
        await using var db = factory.CreateDbContext();
        db.AdExtensionPackages.Add(new() { ExtensionId = Id, Version = "1.0.0", HostContractVersion = 1,
            PackageStatus = "APPROVED", AssemblyName = "HealthFixture", AssemblyVersion = "1.0.0.0",
            AssemblySha256 = new string(wrongHash ? 'F' : 'A',64), RowVersion = new byte[8] });
        foreach (var historical in new[] { "0.9.0", "9.9.9" })
            db.AdExtensionPackages.Add(new() { ExtensionId = Id, Version = historical, HostContractVersion = 1,
                PackageStatus = "APPROVED", AssemblyName = "HealthFixture", AssemblyVersion = "1.0.0.0",
                AssemblySha256 = new string('E',64), RowVersion = new byte[8] });
        db.AdExtensionActivations.Add(new() { CompanyCode = "COMPA", ExtensionId = Id, Version = "1.0.0", IsEnabled = true, RowVersion = new byte[8] });
        foreach (var key in new[] { SoExtensionFieldContract.EnableSetting, PoExtensionFieldContract.EnableSetting })
            db.AdExtensionSettings.Add(new() { CompanyCode = "COMPA", ExtensionId = Id, Version = "1.0.0", SettingKey = key, Value = "true", RowVersion = new byte[8] });
        db.AdExtensionSettings.Add(new() { CompanyCode = "COMPA", ExtensionId = Id, Version = stale ? "0.9.0" : "1.0.0",
            SettingKey = "support.reference", Value = "PRIVATE-SENTINEL", RowVersion = new byte[8] });
        db.AdExtensionActivations.Add(new() { CompanyCode = "COMPB", ExtensionId = Id, Version = "9.9.9", IsEnabled = true, RowVersion = new byte[8] });
        db.AdCompanyRuleBindings.Add(new() { CompanyCode = "COMPA", ExtensionId = Id, RuleId = "so.reference-required",
            DocumentKind = "SO", BehaviorVersion = stale ? 2 : 1, IsEnabled = true, IsMandatory = true, RowVersion = new byte[8] });
        db.AdCompanyPageBindings.Add(new() { CompanyCode = "COMPA", ExtensionId = Id, LogicalMenuCode = "SA_SO", ScreenKind = "ENTRY",
            PageId = "so-entry", BehaviorVersion = stale ? 2 : 1, IsEnabled = true, RowVersion = new byte[8] });
        if (denyBranch)
        {
            db.AdExtensionActivations.Add(new() { CompanyCode = "COMPA", BranchScope = "MAIN", ExtensionId = Id,
                Version = "1.0.0", IsEnabled = false, RowVersion = new byte[8] });
            db.AdCompanyRuleBindings.Add(new() { CompanyCode = "COMPA", BranchScope = "MAIN", ExtensionId = Id,
                RuleId = "so.reference-required", DocumentKind = "SO", BehaviorVersion = 1, IsEnabled = false, RowVersion = new byte[8] });
            db.AdCompanyPageBindings.Add(new() { CompanyCode = "COMPA", BranchScope = "MAIN", ExtensionId = Id, LogicalMenuCode = "SA_SO", ScreenKind = "ENTRY",
                PageId = "so-entry", BehaviorVersion = 1, IsEnabled = false, RowVersion = new byte[8] });
        }
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Exact_approval_eligible_fields_and_missing_menu_are_diagnosed_without_values()
    {
        await Seed();
        var report = await Service().CheckAsync();
        var package = Assert.Single(report.Packages);
        Assert.True(package.ApprovalIdentityMatches);
        Assert.Equal("Eligible", package.SoFields);
        Assert.Equal("Eligible", package.PoFields);
        Assert.Contains(report.Issues, x => x.Code == "PAGE_MENU_NOT_SYNCED");
        Assert.DoesNotContain(report.Issues, x => x.Code == "RULE_BINDING_BLOCKED");
        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("PRIVATE-SENTINEL", json);
        Assert.DoesNotContain("COMPB", json);
        await using var db = factory.CreateDbContext();
        Assert.Equal(3, await db.AdExtensionSettings.CountAsync());
        Assert.Empty(await db.AdExtensionOperationAudits.ToListAsync());
    }

    [Fact]
    public async Task Identity_setting_and_binding_mismatches_have_fixed_blocking_diagnostics()
    {
        await Seed(wrongHash: true, stale: true);
        var report = await Service().CheckAsync();
        var package = Assert.Single(report.Packages);
        Assert.False(package.ApprovalIdentityMatches);
        Assert.Equal("Blocked", package.SoFields);
        Assert.Equal("Blocked", package.PoFields);
        foreach (var code in new[] { "APPROVAL_IDENTITY_MISMATCH", "SETTING_REVIEW", "RULE_BINDING_BLOCKED", "PAGE_BINDING_BLOCKED", "SO_FIELDS_BLOCKED", "PO_FIELDS_BLOCKED" })
            Assert.Contains(report.Issues, x => x.Code == code);
    }

    [Fact]
    public async Task Branch_denial_is_normal_but_unavailable_enabled_release_is_still_blocked()
    {
        await Seed(denyBranch: true);
        var report = await Service().CheckAsync();
        Assert.Empty(report.Issues);
        Assert.Equal("Inactive", Assert.Single(report.Packages).SoFields);
        await using var db = factory.CreateDbContext();
        var row = await db.AdExtensionActivations.SingleAsync(x => x.CompanyCode == "COMPA" && x.BranchScope == "*");
        row.Version = "9.9.9";
        await db.SaveChangesAsync();
        report = await Service().CheckAsync();
        Assert.Contains(report.Issues, x => x.Code == "ACTIVATION_RELEASE_UNAVAILABLE");
    }

    [Fact]
    public async Task Repeated_policy_change_never_publishes_verified_snapshot()
    {
        var version = 0;
        var store = new Mock<IExtensionPolicyStore>();
        store.Setup(x => x.VersionsAsync("COMPA", It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(new ExtensionPolicyVersions(++version, 0)));
        store.Setup(x => x.DataAsync("COMPA", "MAIN", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExtensionPolicyData([], [], []));
        var report = await Service(store.Object).CheckAsync();
        Assert.False(report.PolicySnapshotStable);
        Assert.Null(report.GlobalVersion);
        Assert.Equal("Not checked", Assert.Single(report.Packages).ActivationStatus);
        Assert.Contains(report.Issues, x => x.Code == "POLICY_UNSTABLE");
        Assert.Equal(6, version);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Revocation_or_scope_change_aborts_inflight_report(bool revoke)
    {
        var store = new Mock<IExtensionPolicyStore>();
        store.Setup(x => x.VersionsAsync("COMPA", It.IsAny<CancellationToken>())).ReturnsAsync(new ExtensionPolicyVersions(2, 0));
        store.Setup(x => x.DataAsync("COMPA", "MAIN", It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (revoke) guard.Allowed = false; else guard.Company = "COMPB";
                return Task.FromResult(new ExtensionPolicyData([], [], []));
            });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Service(store.Object).CheckAsync());
    }
}
