using System.Collections.Immutable;

namespace ErpWeb.Extensions.Host;

public sealed record ExtensionReleaseManifest
{
    public int SchemaVersion { get; init; }
    public int HostContractVersion { get; init; }
    public ImmutableArray<ExtensionReleasePackage> Packages { get; init; }=[];
}
public sealed record ExtensionReleasePackage
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FieldCatalogueSha256 { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PoFieldCatalogueSha256 { get; init; }
    public ImmutableArray<ErpWeb.Extensions.Abstractions.ExtensionSettingDefinition> Settings { get; init; } = [];
    public ImmutableArray<ErpWeb.Extensions.Abstractions.ExtensionRuleDefinition> Rules { get; init; } = [];
    public ImmutableArray<ErpWeb.Extensions.Abstractions.ExtensionPageDefinition> Pages { get; init; } = [];
    public string ExtensionId { get; init; }="";
    public string PackageVersion { get; init; }="";
    public string AssemblyName { get; init; }="";
    public string AssemblyVersion { get; init; }="";
    public string AssemblySha256 { get; init; }="";
    public int HostContractVersion { get; init; }
}
public sealed class CustomerExtensionOptions
{
    public const string SectionName="CustomerExtensions";
    public string? ReleaseManifestPath { get; set; }
    public string[] AllowedPackageIds { get; set; }=[];
}
