using System.Collections.Immutable;
using System.Security.Cryptography;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Extensions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionAdministrationTests : IAsyncLifetime
{
    readonly SqliteConnection connection = new("Data Source=:memory:");
    MetadataFactory factory = default!;
    readonly FixedGuard guard = new();
    readonly Mock<ITenantScopeContext> tenant = new();
    readonly Mock<ICurrentUserService> user = new();
    ExtensionAdministrationService admin = default!;
    ExtensionPolicyReader reader = default!;
    const string Id = "wincom.sample-group";

    internal sealed class PackageRegistry : IExtensionPackageRegistry
    {
        public ImmutableArray<InstalledExtensionPackage> Packages { get; } =
            [new(Id, "1.0.0", "Sample", "1.0.0.0", new string('A', 64), 1)
            { Rules = [new("so.reference-required", "Sales order reference required", 1, ExtensionDocumentKind.SalesOrder, "Ref1")],
              Settings = [new("support.reference", "Support reference", ExtensionSettingKind.Text, "", 120),
                new("support.flag", "Support flag", ExtensionSettingKind.Boolean, "false"),
                new("support.mode", "Support mode", ExtensionSettingKind.Choice, "Normal", 20, ["Normal", "Detailed"])] }];
    }

    sealed class FixedGuard : IExtensionAdministrationGuard
    {
        public TenantScope Scope = new() { CompanyCode = "COMPA", BranchCode = "MAIN", UserId = "OWNER" };
        public bool Allowed = true, Owner = true;
        public Task<ExtensionAdminIdentity?> GetIdentityAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<ExtensionAdminIdentity?>(Allowed ? new(Scope, "1",
                new(true, Owner, Scope.CompanyCode, Scope.BranchCode)) : null);
        }
    }

    sealed class MetadataFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    // SQLite has no SQL Server rowversion. This fixture-only interceptor supplies eight-byte
    // concurrency tokens; it does not claim to prove SQL Server rowversion/locking semantics.
    sealed class TestTokens : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Stamp(eventData.Context!);
            return ValueTask.FromResult(result);
        }
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        { Stamp(eventData.Context!); return result; }
        static void Stamp(DbContext db)
        {
            foreach (var entry in db.ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified))
                if (entry.Metadata.FindProperty("RowVersion") is not null)
                    entry.Property("RowVersion").CurrentValue = RandomNumberGenerator.GetBytes(8);
        }
    }

    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        factory = new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).AddInterceptors(new TestTokens()).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.AdExtensionCacheStates.Add(new() { ScopeKey = "GLOBAL" });
        await db.SaveChangesAsync();
        tenant.Setup(x => x.TryBranchScope()).Returns(() => guard.Scope);
        user.SetupGet(x => x.IsAuthenticated).Returns(true);
        reader = new(tenant.Object, user.Object, new PackageRegistry(), new ExtensionPolicyStore(factory));
        admin = new(guard, factory, new PackageRegistry(), reader);
    }
    public async Task DisposeAsync() => await connection.DisposeAsync();
    async Task<ExtensionPackagePolicy> Policy() => Assert.Single((await reader.ReadAsync()).Packages);
    async Task Approve() => await admin.SetPackageApprovalAsync(Id, true, null);
    async Task EnableCompany() => await admin.SetActivationAsync(Id, ExtensionPolicyScope.Company, true, null);

    [Fact]
    public async Task Approval_activation_setting_and_audit_versions_commit_together()
    {
        await Approve(); await EnableCompany();
        await admin.SetSettingAsync(Id, ExtensionPolicyScope.Company, "support.reference", "Ticket 123", null);
        var snapshot = await reader.ReadAsync();
        Assert.True(Assert.Single(snapshot.Packages).IsEnabled);
        Assert.Equal(1, snapshot.GlobalVersion); Assert.Equal(2, snapshot.CompanyVersion);
        await using var db = factory.CreateDbContext();
        Assert.Equal(3, await db.AdExtensionOperationAudits.CountAsync());
        Assert.Equal("Ticket 123", (await db.AdExtensionSettings.SingleAsync()).Value);
        Assert.Equal(8, (await db.AdExtensionActivations.SingleAsync()).RowVersion.Length);
    }

    [Fact]
    public async Task Same_circuit_reader_observes_global_revocation_on_next_operation()
    {
        await Approve(); await EnableCompany();
        var before = await Policy(); Assert.True(before.IsEnabled);
        await admin.SetPackageApprovalAsync(Id, false, before.PackageRowVersion);
        Assert.False((await Policy()).IsEnabled);
        Assert.True(before.IsEnabled); // Previously pinned immutable snapshot remains unchanged.
    }

    [Fact]
    public async Task Explicit_branch_denial_overrides_wildcard_and_reset_restores_inheritance()
    {
        await Approve(); await EnableCompany();
        await admin.SetActivationAsync(Id, ExtensionPolicyScope.CurrentBranch, false, null);
        var denied = await Policy(); Assert.False(denied.IsEnabled); Assert.Equal("Branch denied", denied.Status);
        await admin.ResetBranchActivationAsync(Id, denied.Branch!.RowVersion);
        Assert.True((await Policy()).IsEnabled);
    }

    [Fact]
    public async Task Company_context_is_authoritative_and_changes_do_not_churn_other_companies()
    {
        await Approve(); await EnableCompany();
        var a = await reader.ReadAsync();
        guard.Scope = new() { CompanyCode = "COMPB", BranchCode = "MAIN", UserId = "OWNER" };
        Assert.False((await Policy()).IsEnabled);
        await admin.SetActivationAsync(Id, ExtensionPolicyScope.Company, false, null);
        var b = await reader.ReadAsync(); Assert.Equal(1, b.CompanyVersion);
        guard.Scope = new() { CompanyCode = "COMPA", BranchCode = "MAIN", UserId = "OWNER" };
        var unchanged = await reader.ReadAsync(); Assert.Equal(a.CompanyVersion, unchanged.CompanyVersion);
        Assert.True(Assert.Single(unchanged.Packages).IsEnabled);
    }

    [Fact]
    public async Task Stale_rowversion_rejects_a_second_mutation_without_audit_or_version_bump()
    {
        await Approve(); await EnableCompany();
        var token = (await Policy()).Company!.RowVersion;
        await admin.SetActivationAsync(Id, ExtensionPolicyScope.Company, false, token);
        var version = (await reader.ReadAsync()).CompanyVersion;
        await Assert.ThrowsAsync<ExtensionConcurrencyException>(() => admin.SetActivationAsync(Id, ExtensionPolicyScope.Company, true, token));
        Assert.Equal(version, (await reader.ReadAsync()).CompanyVersion);
        await using var db = factory.CreateDbContext(); Assert.Equal(3, await db.AdExtensionOperationAudits.CountAsync());
    }

    [Fact]
    public async Task Absent_token_is_create_only_and_cannot_overwrite_an_existing_activation()
    {
        await Approve(); await EnableCompany();
        await Assert.ThrowsAsync<ExtensionConcurrencyException>(() => admin.SetActivationAsync(Id, ExtensionPolicyScope.Company, false, null));
        Assert.True((await Policy()).IsEnabled);
    }

    [Fact]
    public async Task Audit_insert_failure_rolls_back_activation_and_company_version()
    {
        await Approve();
        await using (var db = factory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_extension_audit BEFORE INSERT ON AdExtensionOperationAudit BEGIN SELECT RAISE(ABORT,'Fixture audit failure'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(EnableCompany);
        await using var verify = factory.CreateDbContext();
        Assert.Empty(await verify.AdExtensionActivations.ToListAsync());
        Assert.False(await verify.AdExtensionCacheStates.AnyAsync(x => x.ScopeKey == "COMPA"));
        Assert.Equal(1, await verify.AdExtensionOperationAudits.CountAsync());
    }

    [Fact]
    public async Task Settings_override_by_branch_and_reset_to_company_then_default()
    {
        await Approve();
        await admin.SetSettingAsync(Id, ExtensionPolicyScope.Company, "support.reference", "COMPANY", null);
        await admin.SetSettingAsync(Id, ExtensionPolicyScope.CurrentBranch, "support.reference", "BRANCH", null);
        var setting = (await Policy()).Settings[0]; Assert.Equal("BRANCH", setting.EffectiveValue);
        await admin.ResetSettingAsync(Id, ExtensionPolicyScope.CurrentBranch, setting.Definition.Key, setting.Branch!.RowVersion);
        setting = (await Policy()).Settings[0]; Assert.Equal("COMPANY", setting.EffectiveValue);
        await admin.ResetSettingAsync(Id, ExtensionPolicyScope.Company, setting.Definition.Key, setting.Company!.RowVersion);
        Assert.Equal("", (await Policy()).Settings[0].EffectiveValue);
    }

    [Fact]
    public async Task Unicode_setting_audit_preserves_the_exact_value()
    {
        await Approve();
        var value = new string('\u4e2d', 120);
        await admin.SetSettingAsync(Id, ExtensionPolicyScope.Company, "support.reference", value, null);
        await using var db = factory.CreateDbContext();
        var audit = await db.AdExtensionOperationAudits.OrderByDescending(x => x.OperationAuditId).FirstAsync();
        Assert.Equal(value, System.Text.Json.JsonDocument.Parse(audit.AfterStateJson!).RootElement.GetProperty("Value").GetString());
    }

    [Theory]
    [InlineData("unknown.key", "anything")]
    [InlineData("support.flag", "yes")]
    [InlineData("support.mode", "Unsupported")]
    [InlineData("support.reference", "line\nbreak")]
    public async Task Unregistered_or_invalid_setting_is_rejected_without_mutation(string key, string value)
    {
        await Approve();
        await Assert.ThrowsAsync<ExtensionAdministrationException>(() => admin.SetSettingAsync(Id, ExtensionPolicyScope.Company, key, value, null));
        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.AdExtensionSettings.ToListAsync()); Assert.Equal(1, await db.AdExtensionOperationAudits.CountAsync());
    }

    [Fact]
    public async Task Tenant_administrator_cannot_approve_packages_and_disabled_package_cannot_be_enabled()
    {
        guard.Owner = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Approve);
        guard.Owner = true; await Approve();
        await admin.SetPackageApprovalAsync(Id, false, (await Policy()).PackageRowVersion);
        await Assert.ThrowsAsync<ExtensionAdministrationException>(EnableCompany);
    }

    [Fact]
    public async Task Denied_access_returns_no_view_and_cannot_mutate()
    {
        guard.Allowed = false;
        Assert.False((await admin.GetAccessAsync()).Allowed);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.GetViewAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Approve);
    }

    [Fact]
    public async Task Missing_versions_fail_closed_and_overflow_rolls_back()
    {
        await Approve();
        await using (var db = factory.CreateDbContext())
        {
            (await db.AdExtensionCacheStates.SingleAsync()).CacheVersion = long.MaxValue;
            await db.SaveChangesAsync();
        }
        var approvalToken = (await Policy()).PackageRowVersion;
        await Assert.ThrowsAsync<OverflowException>(() => admin.SetPackageApprovalAsync(Id, false, approvalToken));
        Assert.Equal("APPROVED", (await Policy()).PackageStatus);
        await using (var db = factory.CreateDbContext())
        { db.AdExtensionCacheStates.RemoveRange(db.AdExtensionCacheStates); await db.SaveChangesAsync(); }
        await Assert.ThrowsAsync<ExtensionPolicyUnavailableException>(() => reader.ReadAsync());
    }

    [Fact]
    public async Task Administration_history_does_not_reveal_other_company_events()
    {
        await Approve(); await EnableCompany();
        guard.Scope = new() { CompanyCode = "COMPB", BranchCode = "MAIN", UserId = "OWNER" };
        await admin.SetActivationAsync(Id, ExtensionPolicyScope.Company, false, null);
        var view = await admin.GetViewAsync();
        Assert.Equal(2, view.History.Length); // Shared approval + COMPB change only.
        Assert.DoesNotContain(view.History, x => x.Actor.StartsWith("COMPA/") && x.Action != "APPROVE_PACKAGE");
    }

    [Fact]
    public async Task Rule_binding_is_audited_versioned_and_rejects_stale_edits()
    {
        await Approve();
        await admin.SetRuleBindingAsync(Id, ExtensionPolicyScope.Company, "so.reference-required", true, true, null, null);
        var first = await reader.ReadAsync(); var row = Assert.Single(first.RuleBindings);
        Assert.True(row.IsEnabled); Assert.Equal(1, row.BehaviorVersion); Assert.Equal("SO", row.DocumentKind);
        await admin.SetRuleBindingAsync(Id, ExtensionPolicyScope.Company, row.RuleId, false, true, 20, row.RowVersion);
        await Assert.ThrowsAsync<ExtensionConcurrencyException>(() => admin.SetRuleBindingAsync(Id, ExtensionPolicyScope.Company, row.RuleId, true, true, null, row.RowVersion));
        var after = await reader.ReadAsync(); Assert.Equal(first.CompanyVersion + 1, after.CompanyVersion);
        Assert.False(Assert.Single(after.RuleBindings).IsEnabled);
        await using var db = factory.CreateDbContext(); Assert.Equal(3, await db.AdExtensionOperationAudits.CountAsync());
    }

    [Fact]
    public async Task Rule_binding_audit_failure_rolls_back_binding_and_cache_version()
    {
        await Approve();
        await using (var db = factory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_rule_audit BEFORE INSERT ON AdExtensionOperationAudit BEGIN SELECT RAISE(ABORT,'Fixture audit failure'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => admin.SetRuleBindingAsync(Id, ExtensionPolicyScope.Company, "so.reference-required", true, true, null, null));
        await using var verify = factory.CreateDbContext(); Assert.Empty(await verify.AdCompanyRuleBindings.ToListAsync());
        Assert.False(await verify.AdExtensionCacheStates.AnyAsync(x => x.ScopeKey == "COMPA"));
    }
}
