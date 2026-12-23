using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Extensions.TestFixtures.PoFields;
using ErpWeb.Model.Entities.Extensions;
using Moq;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionGate5BFieldCatalogueTests
{
    private static readonly Assembly Fixture = typeof(PoFieldFixtureMarker).Assembly;
    internal static readonly ExtensionSettingDefinition Flag = new(PoExtensionFieldContract.EnableSetting,
        "Enable PO additional references", ExtensionSettingKind.Boolean, "false", 5, []);
    private static string Digest()
    {
        using var stream = Fixture.GetManifestResourceStream(PoExtensionFieldContract.ResourceName)!;
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static ExtensionReleasePackage Release => new()
    {
        ExtensionId = "wincom.test-po-fields", PackageVersion = "1.0.0", AssemblyName = Fixture.GetName().Name!,
        AssemblyVersion = Fixture.GetName().Version!.ToString(), AssemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Fixture.Location))),
        HostContractVersion = 1, Settings = [Flag], PoFieldCatalogueSha256 = Digest()
    };

    internal static IExtensionPackageRegistry Registry(ExtensionReleasePackage? release = null, int schema = 3)
    {
        var path = Path.Combine(Path.GetTempPath(), $"erp-gate5-fixture-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new ExtensionReleaseManifest { SchemaVersion = schema, HostContractVersion = 1, Packages = [release ?? Release] },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter() } }));
            return ExtensionPackageRegistry.Create([Fixture], ["wincom.test-po-fields"], path);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Hash_bound_fixture_is_loaded_only_with_schema_three_and_default_disabled_setting()
    {
        var package = Assert.Single(Registry().Packages);
        Assert.Equal(4, package.PoFields.Length);
        Assert.Equal(Digest(), package.PoFieldCatalogueSha256);
        Assert.Throws<InvalidOperationException>(() => Registry(Release, 1));
        Assert.Throws<InvalidOperationException>(() => Registry(Release, 2));
        Assert.Empty(package.SoFields);
        Assert.Throws<InvalidOperationException>(() => Registry(Release with { FieldCatalogueSha256 = Digest() }));
        Assert.Throws<InvalidOperationException>(() => Registry(Release with { PoFieldCatalogueSha256 = new string('0', 64) }));
        Assert.Throws<InvalidOperationException>(() => Registry(Release with { PoFieldCatalogueSha256 = null }));
        Assert.Throws<InvalidOperationException>(() => Registry(Release with { Settings = [] }));
        Assert.Throws<InvalidOperationException>(() => Registry(Release with { Settings = [Flag with { DefaultValue = "true" }] }));
    }

    [Fact]
    public async Task Authority_requires_exact_approved_assembly_scope_and_enabled_feature_setting()
    {
        var registry = Registry(); var package = registry.Packages[0];
        var scope = new TenantScope { CompanyCode = "DEMO", BranchCode = "HQ", UserId = "user" };
        var approval = new AdExtensionPackage { ExtensionId = package.ExtensionId, Version = package.PackageVersion,
            HostContractVersion = package.HostContractVersion, AssemblyName = package.AssemblyName, AssemblyVersion = package.AssemblyVersion,
            AssemblySha256 = package.AssemblySha256, PackageStatus = "APPROVED" };
        var activation = new AdExtensionActivation { ExtensionId = package.ExtensionId, Version = package.PackageVersion,
            CompanyCode = "DEMO", BranchScope = "*", IsEnabled = true };
        var flag = new AdExtensionSetting { ExtensionId = package.ExtensionId, Version = package.PackageVersion,
            CompanyCode = "DEMO", BranchScope = "*", SettingKey = Flag.Key, Value = "true" };
        var data = new ExtensionPolicyData([approval], [activation], [flag]);
        var reader = new Mock<IExtensionPolicyReader>();
        reader.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => ExtensionPolicyReader.Resolve(scope, new(1, 2), registry.Packages, data));
        var authority = new PoExtensionFieldAuthority(registry, reader.Object);
        Assert.Equal(4, (await authority.ReadAsync("DEMO", "HQ")).Length);
        await Assert.ThrowsAsync<ExtensionPolicyUnavailableException>(() => authority.ReadAsync("DEMO", "OTHER"));
        approval.AssemblySha256 = new string('0', 64);
        Assert.Empty(await authority.ReadAsync("DEMO", "HQ"));
        approval.AssemblySha256 = package.AssemblySha256;
        data = data with { Settings = [flag, new() { ExtensionId = package.ExtensionId, Version = package.PackageVersion,
            CompanyCode = "DEMO", BranchScope = "HQ", SettingKey = Flag.Key, Value = "false" }] };
        Assert.Empty(await authority.ReadAsync("DEMO", "HQ"));
        data = data with { Settings = [] };
        Assert.Empty(await authority.ReadAsync("DEMO", "HQ"));
    }
}
