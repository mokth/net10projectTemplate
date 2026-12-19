using System.Collections.Immutable;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ErpWeb.Extensions.Abstractions;

namespace ErpWeb.Extensions.Host;

public static class SoExtensionFieldCatalogue
{
    public static ImmutableArray<SoExtensionFieldDefinition> Read(Assembly assembly, int schema, string? digest,
        ImmutableArray<ExtensionSettingDefinition> settings) =>
        ReadReviewedResource(assembly, schema is 2 or 3, digest, settings, SoExtensionFieldContract.ResourceName, SoExtensionFieldContract.EnableSetting);

    internal static ImmutableArray<SoExtensionFieldDefinition> ReadReviewedResource(Assembly assembly, bool allowedSchema,
        string? digest, ImmutableArray<ExtensionSettingDefinition> settings, string resourceName, string enableSetting)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null && digest is null) return [];
        if (!allowedSchema || stream is null || digest is not { Length: 64 }
            || stream.Length is <= 0 or > 65536)
            throw new InvalidOperationException("Field catalogue requires a bounded compatible release resource and digest.");
        using var data = new MemoryStream();
        stream.CopyTo(data);
        var bytes = data.ToArray();
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Field catalogue release digest mismatch.");
        var definitions = Parse(bytes);
        var flag = settings.SingleOrDefault(x => x.Key == enableSetting);
        if (flag is null || flag.Kind != ExtensionSettingKind.Boolean || flag.DefaultValue != "false")
            throw new InvalidOperationException("Field catalogue requires a default-disabled Boolean setting.");
        return definitions;
    }

    public static ImmutableArray<SoExtensionFieldDefinition> Parse(byte[] bytes)
    {
        if (bytes.Length is <= 0 or > 65536) throw new InvalidOperationException("Invalid SO field catalogue size.");
        // System.Text.Json otherwise accepts duplicate properties with last-one-wins semantics.
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.ValueKind != JsonValueKind.Array || json.RootElement.EnumerateArray().Any(x =>
            x.ValueKind != JsonValueKind.Object || x.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1)))
            throw new InvalidOperationException("Invalid SO field catalogue JSON.");
        var definitions = JsonSerializer.Deserialize<ImmutableArray<SoExtensionFieldDefinition>>(bytes, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter<SoExtensionFieldKind>(allowIntegerValues: false) },
            RespectRequiredConstructorParameters = true
        });
        if (definitions.IsDefaultOrEmpty || definitions.Length > SoExtensionFieldContract.MaximumFields
            || definitions.Any(x => !SoExtensionFieldContract.ValidDefinition(x))
            || definitions.Select(x => x.FieldId).Distinct(StringComparer.Ordinal).Count() != definitions.Length)
            throw new InvalidOperationException("Invalid or duplicate SO field definitions.");
        return definitions;
    }
}

public sealed class SoExtensionFieldAuthority(IExtensionPackageRegistry registry, IExtensionPolicyReader policy) : ISoExtensionFieldAuthority
{
    public async Task<ImmutableArray<SoExtensionFieldSpec>> ReadAsync(string companyCode, string branchCode, CancellationToken cancellationToken = default)
    {
        if (!registry.Packages.Any(x => !x.SoFields.IsEmpty)) return [];
        var snapshot = await policy.ReadAsync(cancellationToken);
        if (snapshot.CompanyCode != companyCode || snapshot.BranchCode != branchCode)
            throw new ExtensionPolicyUnavailableException("SO field tenant scope changed.");
        var result = snapshot.Packages.Where(x => x.IsEnabled && x.SoFieldReleaseApproved
            && x.Settings.Any(s => s.Definition.Key == SoExtensionFieldContract.EnableSetting
                && s.Error is null && s.EffectiveValue == "true"))
            .SelectMany(x => x.Installed.SoFields.Select(d => new SoExtensionFieldSpec(x.Installed.ExtensionId,
                x.Installed.PackageVersion, x.Installed.SoFieldCatalogueSha256!, snapshot.GlobalVersion, snapshot.CompanyVersion, d,
                snapshot.CompanyCode, snapshot.BranchCode)))
            .ToImmutableArray();
        if (result.Length > SoExtensionFieldContract.MaximumFields) throw new ExtensionPolicyUnavailableException("Too many SO fields.");
        return result;
    }
}
