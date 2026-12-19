using System.Collections.Immutable;

namespace ErpWeb.Extensions.Abstractions;

public static class ExtensionContract { public const int Version = 1; }

/// <summary>Metadata only. Code and capabilities require an independently approved release manifest.</summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class ExtensionPackageAttribute(string extensionId, string packageVersion, int hostContractVersion) : Attribute
{
    public string ExtensionId { get; } = extensionId;
    public string PackageVersion { get; } = packageVersion;
    public int HostContractVersion { get; } = hostContractVersion;
}

public sealed record InstalledExtensionPackage(string ExtensionId, string PackageVersion,
    string AssemblyName, string AssemblyVersion, string AssemblySha256, int HostContractVersion)
{
    public ImmutableArray<ExtensionSettingDefinition> Settings { get; init; } = [];
    public ImmutableArray<ExtensionRuleDefinition> Rules { get; init; } = [];
    public ImmutableArray<ExtensionPageDefinition> Pages { get; init; } = [];
    public ImmutableArray<SoExtensionFieldDefinition> SoFields { get; init; } = [];
    public string? SoFieldCatalogueSha256 { get; init; }
    public ImmutableArray<SoExtensionFieldDefinition> PoFields { get; init; } = [];
    public string? PoFieldCatalogueSha256 { get; init; }
}

public interface IExtensionPackageRegistry
{
    ImmutableArray<InstalledExtensionPackage> Packages { get; }
}
