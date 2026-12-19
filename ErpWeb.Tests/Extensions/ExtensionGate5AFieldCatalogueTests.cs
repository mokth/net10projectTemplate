using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Extensions.Host;
using ErpWeb.Extensions.TestFixtures.Fields;
using ErpWeb.Model.Entities.Extensions;
using Moq;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionGate5AFieldCatalogueTests
{
    private static readonly Assembly Fixture = typeof(FieldFixtureMarker).Assembly;
    internal static readonly ExtensionSettingDefinition Flag = new(SoExtensionFieldContract.EnableSetting,
        "Enable SO additional references", ExtensionSettingKind.Boolean, "false", 5, []);
    private static string Digest()
    {
        using var stream = Fixture.GetManifestResourceStream(SoExtensionFieldContract.ResourceName)!;
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static ExtensionReleasePackage Release => new()
    {
        ExtensionId = "wincom.test-fields", PackageVersion = "1.0.0", AssemblyName = Fixture.GetName().Name!,
        AssemblyVersion = Fixture.GetName().Version!.ToString(), AssemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Fixture.Location))),
        HostContractVersion = 1, Settings = [Flag], FieldCatalogueSha256 = Digest()
    };

    internal static IExtensionPackageRegistry Registry(ExtensionReleasePackage? release = null, int schema = 2)
    {
        var path = Path.Combine(Path.GetTempPath(), $"erp-gate5-fixture-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new ExtensionReleaseManifest { SchemaVersion = schema, HostContractVersion = 1, Packages = [release ?? Release] },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter() } }));
            return ExtensionPackageRegistry.Create([Fixture], ["wincom.test-fields"], path);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Hash_bound_fixture_is_loaded_only_with_schema_two_and_default_disabled_setting()
    {
        var package = Assert.Single(Registry().Packages);
        Assert.Equal(4, package.SoFields.Length);
        Assert.Equal(Digest(), package.SoFieldCatalogueSha256);
        Assert.Throws<InvalidOperationException>(() => Registry(Release, 1));
        Assert.Throws<InvalidOperationException>(() => Registry(Release with { FieldCatalogueSha256 = new string('0', 64) }));
        Assert.Throws<InvalidOperationException>(() => Registry(Release with { FieldCatalogueSha256 = null }));
        Assert.Throws<InvalidOperationException>(() => Registry(Release with { Settings = [] }));
        Assert.Throws<InvalidOperationException>(() => Registry(Release with { Settings = [Flag with { DefaultValue = "true" }] }));
    }

    [Theory]
    [InlineData("[{\"fieldId\":\"x\",\"fieldId\":\"y\",\"label\":\"X\",\"kind\":\"Text\",\"behaviorVersion\":1}]")]
    [InlineData("[{\"fieldId\":\"X\",\"label\":\"X\",\"kind\":\"Text\",\"behaviorVersion\":1}]")]
    [InlineData("[{\"fieldId\":\"x\",\"label\":\"X\",\"kind\":0,\"behaviorVersion\":1}]")]
    [InlineData("[{\"fieldId\":\"x\",\"label\":\"X\",\"kind\":\"Text\"}]")]
    [InlineData("[{\"fieldId\":\"x\",\"label\":\"X\",\"kind\":\"Text\",\"behaviorVersion\":1,\"sql\":\"bad\"}]")]
    [InlineData("[]")]
    public void Invalid_catalogue_fails_closed(string json) =>
        Assert.ThrowsAny<Exception>(() => SoExtensionFieldCatalogue.Parse(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void Typed_value_validation_distinguishes_unset_false_zero_and_rejects_malformed_values()
    {
        var fields = Registry().Packages[0].SoFields;
        var text = fields.Single(x => x.Kind == SoExtensionFieldKind.Text);
        var flag = fields.Single(x => x.Kind == SoExtensionFieldKind.Boolean);
        var date = fields.Single(x => x.Kind == SoExtensionFieldKind.Date);
        var metric = fields.Single(x => x.Kind == SoExtensionFieldKind.Decimal);
        Assert.True(SoExtensionFieldContract.ValidValue(flag, new(Boolean: false)));
        Assert.True(SoExtensionFieldContract.ValidValue(flag, null));
        Assert.False(SoExtensionFieldContract.ValidValue(flag, new()));
        Assert.False(SoExtensionFieldContract.ValidValue(flag, new(Text: "false", Boolean: false)));
        Assert.True(SoExtensionFieldContract.ValidValue(metric, new(Decimal: 0m)));
        Assert.False(SoExtensionFieldContract.ValidValue(metric, new(Decimal: 0.00001m)));
        Assert.False(SoExtensionFieldContract.ValidValue(metric, new(Decimal: 101m)));
        Assert.True(SoExtensionFieldContract.ValidValue(date, new(Date: new DateOnly(2026,12,18))));
        Assert.False(SoExtensionFieldContract.ValidValue(text, new(Text: " ")));
        Assert.False(SoExtensionFieldContract.ValidValue(text, new(Text: "\uD800")));
        Assert.False(SoExtensionFieldContract.ValidValue(text, new(Text: new string('x', 31))));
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
        var authority = new SoExtensionFieldAuthority(registry, reader.Object);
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
