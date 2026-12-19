using System.Collections.Immutable;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Extensions.SampleGroup;
using ErpWeb.Model.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionDispatcherTests : IDisposable
{
    readonly SqliteConnection connection = new("Data Source=:memory:");
    readonly Mock<IExtensionPolicyReader> policy = new();
    readonly Factory factory;
    static ExtensionExecutionScope Scope => new("COMPA", "MAIN", "USER", ExtensionSaveOperation.SalesOrderCreate);
    sealed class Registry(ImmutableArray<InstalledExtensionPackage> packages) : IExtensionPackageRegistry
    { public ImmutableArray<InstalledExtensionPackage> Packages => packages; }
    sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public int Calls;
        public AppDbContext CreateDbContext() { Calls++; return new(options); }
    }
    public ExtensionDispatcherTests()
    {
        connection.Open();
        factory = new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
    }
    void InstallMarker()
    { using var cmd = connection.CreateCommand(); cmd.CommandText = "CREATE TABLE AdCompanyRuleBinding (Marker INTEGER)"; cmd.ExecuteNonQuery(); }
    static InstalledExtensionPackage Package(ImmutableArray<ExtensionRuleDefinition> rules)
        => new("wincom.sample-group", "1.0.0", typeof(SampleGroupAssemblyMarker).Assembly.GetName().Name!, "1.0.0.0", new string('A',64), 1) { Rules = rules };
    static ExtensionPolicySnapshot Snapshot(InstalledExtensionPackage package, bool enabled = true, int behavior = 1, bool mandatory = true)
        => new("COMPA", "MAIN", 2, 3,
            [new(package, "APPROVED", "token", null, null, enabled, enabled ? "Enabled" : "Disabled", [])])
        { RuleBindings = [new(package.ExtensionId, "so.reference-required", "*", "SO", behavior, true, mandatory, null, "token")] };
    ExtensionValidationDispatcher Dispatcher(InstalledExtensionPackage package)
    {
        var registry = new Registry([package]);
        return new(factory, policy.Object, registry, new(registry, SampleGroupRules.Create()));
    }
    static ExtensionDocumentSnapshot Document(string? reference = null)
        => new(Scope, new Dictionary<string,string?> { ["Ref1"] = reference, ["ProjId"] = null }, []);
    static InstalledExtensionPackage Sample() => Package(SampleGroupRules.Create().Select(x => x.Definition).ToImmutableArray());

    [Fact]
    public async Task Server_rule_runs_with_a_one_use_pin_and_performs_no_second_database_read()
    {
        InstallMarker(); var package = Sample(); policy.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot(package));
        var dispatcher = Dispatcher(package); var pin = await dispatcher.PinAsync(Scope);
        Assert.Single(pin.Rules); var reads = factory.Calls;
        var rejected = await dispatcher.ValidateAsync(pin, Document());
        Assert.False(rejected.Succeeded); Assert.Equal("Ref1", Assert.Single(rejected.Errors).Field);
        Assert.Equal(reads, factory.Calls);
        await Assert.ThrowsAsync<ExtensionPolicyUnavailableException>(async () => await dispatcher.ValidateAsync(pin, Document("VALID")));
        policy.Verify(x => x.ReadAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Forged_cloned_and_wrong_scope_snapshots_cannot_bypass_validation()
    {
        InstallMarker(); var package = Sample(); policy.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot(package));
        var dispatcher = Dispatcher(package); var pin = await dispatcher.PinAsync(Scope);
        await Assert.ThrowsAsync<ExtensionPolicyUnavailableException>(async () => await dispatcher.ValidateAsync(new(Scope, []), Document("VALID")));
        await Assert.ThrowsAsync<ExtensionPolicyUnavailableException>(async () => await dispatcher.ValidateAsync(pin with { Rules = [] }, Document("VALID")));
        Assert.True((await dispatcher.ValidateAsync(pin, Document("VALID"))).Succeeded);
        var another = await dispatcher.PinAsync(Scope);
        await Assert.ThrowsAsync<ExtensionPolicyUnavailableException>(async () => await dispatcher.ValidateAsync(another, new(Scope with { CompanyCode = "COMPB" }, [], [])));
    }

    [Theory]
    [InlineData(true)][InlineData(false)]
    public async Task Every_enabled_rule_requires_approved_activation_including_optional_rules(bool mandatory)
    {
        InstallMarker(); var package = Sample(); policy.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot(package, enabled:false, mandatory:mandatory));
        await Assert.ThrowsAsync<ExtensionPolicyUnavailableException>(async () => await Dispatcher(package).PinAsync(Scope));
    }

    [Fact]
    public async Task Behavior_mismatch_and_missing_implementation_fail_closed()
    {
        InstallMarker(); var package = Sample(); policy.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot(package, behavior:2));
        await Assert.ThrowsAsync<ExtensionPolicyUnavailableException>(async () => await Dispatcher(package).PinAsync(Scope));
        policy.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot(package) with
        { RuleBindings = [new(package.ExtensionId,"missing.rule","*","SO",1,true,true,null,"token")] });
        await Assert.ThrowsAsync<ExtensionPolicyUnavailableException>(async () => await Dispatcher(package).PinAsync(Scope));
    }

    [Fact]
    public async Task Explicit_branch_rule_disable_overrides_company_binding_and_next_pin_is_fresh()
    {
        InstallMarker(); var package = Sample(); var first = Snapshot(package);
        policy.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(first);
        var dispatcher = Dispatcher(package); var old = await dispatcher.PinAsync(Scope);
        policy.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(first with
        { RuleBindings = first.RuleBindings.Add(first.RuleBindings[0] with { BranchScope = "MAIN", IsEnabled = false }) });
        var current = await dispatcher.PinAsync(Scope); Assert.Empty(current.Rules); Assert.Single(old.Rules);
        Assert.True((await dispatcher.ValidateAsync(current, Document())).Succeeded);
        Assert.False((await dispatcher.ValidateAsync(old, Document())).Succeeded);
    }

    [Fact]
    public async Task Standard_installation_verifies_schema_absence_but_declared_rules_cannot_ignore_missing_metadata()
    {
        var empty = new Registry([]); var dispatcher = new ExtensionValidationDispatcher(factory, policy.Object, empty, new(empty, []));
        var pin = await dispatcher.PinAsync(Scope); Assert.Empty(pin.Rules);
        Assert.True((await dispatcher.ValidateAsync(pin, Document())).Succeeded); policy.VerifyNoOtherCalls();
        await Assert.ThrowsAsync<ExtensionPolicyUnavailableException>(async () => await Dispatcher(Sample()).PinAsync(Scope));
    }

    [Fact]
    public async Task Standard_host_with_stored_enabled_rule_cannot_silently_skip_a_missing_package()
    {
        InstallMarker(); var empty = new Registry([]);
        policy.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot(Sample()) with { Packages = [] });
        var dispatcher = new ExtensionValidationDispatcher(factory, policy.Object, empty, new(empty, []));
        await Assert.ThrowsAsync<ExtensionPolicyUnavailableException>(async () => await dispatcher.PinAsync(Scope));
    }

    sealed class BadRule(string mode) : IExtensionRuleValidator
    {
        public string ExtensionId => "wincom.sample-group";
        public ExtensionRuleDefinition Definition => new("so.reference-required", "Bad fixture rule", 1, ExtensionDocumentKind.SalesOrder, "Ref1");
        public ExtensionValidationResult Validate(ExtensionDocumentSnapshot document, ImmutableDictionary<string,string> settings, CancellationToken cancellationToken)
        {
            if (mode == "throw") throw new InvalidOperationException("Fixture failure");
            if (mode == "timeout") Thread.Sleep(300); // Deliberately non-cooperative test implementation.
            if (mode == "invalid") return new(default);
            return ExtensionValidationResult.Valid;
        }
    }
    [Theory]
    [InlineData("throw")][InlineData("timeout")][InlineData("invalid")]
    public async Task Validator_fault_overrun_and_invalid_result_never_become_success(string mode)
    {
        InstallMarker(); var validator = new BadRule(mode);
        var package = Sample() with { AssemblyName = typeof(BadRule).Assembly.GetName().Name!, Rules = [validator.Definition] };
        var registry = new Registry([package]);
        policy.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot(package));
        var dispatcher = new ExtensionValidationDispatcher(factory, policy.Object, registry, new(registry, [validator]));
        var pin = await dispatcher.PinAsync(Scope);
        await Assert.ThrowsAnyAsync<Exception>(async () => await dispatcher.ValidateAsync(pin, Document("VALID")));
    }

    public void Dispose() => connection.Dispose();
}
