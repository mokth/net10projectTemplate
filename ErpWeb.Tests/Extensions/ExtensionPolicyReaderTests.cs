using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Model.Entities.Extensions;
using Moq;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionPolicyReaderTests
{
    static TenantScope Scope => new() { CompanyCode = "COMPA", BranchCode = "MAIN", UserId = "USER" };
    static ExtensionPolicyData Data(bool enabled = true) => new(
        [new() { ExtensionId = "wincom.sample-group", Version = "1.0.0", HostContractVersion = 1, PackageStatus = "APPROVED", RowVersion = new byte[8] }],
        [new() { CompanyCode = "COMPA", BranchScope = "*", ExtensionId = "wincom.sample-group", Version = "1.0.0", IsEnabled = enabled, RowVersion = new byte[8] }], []);

    static ExtensionPolicyReader Reader(IExtensionPolicyStore store, TenantScope? scope = null)
    {
        var tenant = new Mock<ITenantScopeContext>(); tenant.Setup(x => x.TryBranchScope()).Returns(scope ?? Scope);
        var user = new Mock<ICurrentUserService>(); user.SetupGet(x => x.IsAuthenticated).Returns(true);
        return new(tenant.Object, user.Object, new ExtensionAdministrationTests.PackageRegistry(), store);
    }

    [Theory]
    [InlineData(true)][InlineData(false)]
    public async Task Mixed_generation_global_or_company_change_retries_and_observes_revocation(bool global)
    {
        var versions = new Queue<ExtensionPolicyVersions>([new(1, 1), global ? new(2, 1) : new(1, 2),
            global ? new(2, 1) : new(1, 2), global ? new(2, 1) : new(1, 2)]);
        var dataReads = 0;
        var store = new Mock<IExtensionPolicyStore>();
        store.Setup(x => x.VersionsAsync("COMPA", It.IsAny<CancellationToken>())).ReturnsAsync(() => versions.Dequeue());
        store.Setup(x => x.DataAsync("COMPA", "MAIN", It.IsAny<CancellationToken>())).ReturnsAsync(() => Data(++dataReads == 1));
        var result = await Reader(store.Object).ReadAsync();
        Assert.False(Assert.Single(result.Packages).IsEnabled); Assert.Equal(2, dataReads);
    }

    [Fact]
    public async Task Bounded_churn_and_database_fault_do_not_fall_back_to_empty_policy()
    {
        var version = 0;
        var store = new Mock<IExtensionPolicyStore>();
        store.Setup(x => x.VersionsAsync("COMPA", It.IsAny<CancellationToken>())).ReturnsAsync(() => new ExtensionPolicyVersions(++version, 0));
        store.Setup(x => x.DataAsync("COMPA", "MAIN", It.IsAny<CancellationToken>())).ReturnsAsync(Data());
        await Assert.ThrowsAsync<ExtensionPolicyUnavailableException>(() => Reader(store.Object).ReadAsync());
        Assert.Equal(6, version);
        store.Setup(x => x.VersionsAsync("COMPA", It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("Fixture outage"));
        await Assert.ThrowsAsync<IOException>(() => Reader(store.Object).ReadAsync());
    }

    [Fact]
    public async Task Malformed_branch_never_receives_wildcard_authority()
    {
        var store = new Mock<IExtensionPolicyStore>(MockBehavior.Strict);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Reader(store.Object,
            new() { CompanyCode = "COMPA", BranchCode = "*", UserId = "USER" }).ReadAsync());
        store.VerifyNoOtherCalls();
    }

    [Fact]
    public void Missing_enabled_package_and_invalid_stored_values_fail_closed()
    {
        var data = Data();
        Assert.Throws<ExtensionPolicyUnavailableException>(() => ExtensionPolicyReader.Resolve(Scope, new(0, 0), [], data));
        var invalid = data with { Settings = [new() { CompanyCode = "COMPA", BranchScope = "*", ExtensionId = "wincom.sample-group",
            Version = "1.0.0", SettingKey = "support.flag", Value = "invalid", RowVersion = new byte[8] }] };
        Assert.Throws<ExtensionAdministrationException>(() => ExtensionPolicyReader.Resolve(Scope, new(0, 0), new ExtensionAdministrationTests.PackageRegistry().Packages, invalid));
        var repair = ExtensionPolicyReader.Resolve(Scope, new(0, 0), new ExtensionAdministrationTests.PackageRegistry().Packages, invalid, administration: true);
        Assert.NotNull(repair.Packages[0].Settings[1].Error);
    }

    [Fact]
    public void Policy_snapshot_does_not_share_mutable_entity_state()
    {
        var data = Data();
        var result = ExtensionPolicyReader.Resolve(Scope, new(1, 1), new ExtensionAdministrationTests.PackageRegistry().Packages, data);
        data.Activations[0].IsEnabled = false; data.Activations[0].RowVersion[0] = 99;
        Assert.True(result.Packages[0].IsEnabled);
        Assert.Equal(Convert.ToBase64String(new byte[8]), result.Packages[0].Company!.RowVersion);
    }
}
