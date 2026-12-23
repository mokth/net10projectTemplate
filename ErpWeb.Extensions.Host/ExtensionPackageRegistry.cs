using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ErpWeb.Extensions.Abstractions;

namespace ErpWeb.Extensions.Host;

public sealed class ExtensionPackageRegistry : IExtensionPackageRegistry
{
    public ImmutableArray<InstalledExtensionPackage> Packages { get; }
    ExtensionPackageRegistry(ImmutableArray<InstalledExtensionPackage> packages)=>Packages=packages;
    public static ExtensionPackageRegistry Create(IEnumerable<Assembly> compiledAssemblies,
        IReadOnlyCollection<string> allowedIds,string? manifestPath)
    {
        ArgumentNullException.ThrowIfNull(compiledAssemblies);ArgumentNullException.ThrowIfNull(allowedIds);
        var assemblies=compiledAssemblies.ToArray();
        if(assemblies.Length>1)throw new InvalidOperationException("Foundation supports zero or one explicit group package per host.");
        var allowed=allowedIds.ToHashSet(StringComparer.Ordinal);
        if(allowed.Count!=allowedIds.Count || allowed.Any(x=>!ValidId(x)))throw new InvalidOperationException("Invalid or duplicate extension allowlist ID.");
        if(assemblies.Length==0 && allowed.Count==0 && string.IsNullOrWhiteSpace(manifestPath))return new([]);
        if(string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))throw new InvalidOperationException("Trusted external extension release manifest is missing.");
        if(new FileInfo(manifestPath).Length>1_048_576)throw new InvalidOperationException("Extension manifest is too large.");
        var manifest=JsonSerializer.Deserialize<ExtensionReleaseManifest>(File.ReadAllText(manifestPath),new JsonSerializerOptions {
            PropertyNamingPolicy=JsonNamingPolicy.CamelCase,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter<ExtensionSettingKind>(allowIntegerValues: false),
                new JsonStringEnumConverter<ExtensionDocumentKind>(allowIntegerValues: false) }})
            ?? throw new InvalidOperationException("Extension manifest is empty.");
        if(manifest.SchemaVersion is not (1 or 2 or 3) || manifest.HostContractVersion!=ExtensionContract.Version || manifest.Packages.IsDefault
            || manifest.Packages.Length!=assemblies.Length || allowed.Count!=assemblies.Length)
            throw new InvalidOperationException("Extension manifest/compiled package/allowlist mismatch.");
        if (manifest.SchemaVersion == 2 && !manifest.Packages.Any(x => x?.FieldCatalogueSha256 is not null))
            throw new InvalidOperationException("Schema 2 requires a declared SO field catalogue.");
        if (manifest.SchemaVersion == 3 && !manifest.Packages.Any(x => x?.PoFieldCatalogueSha256 is not null))
            throw new InvalidOperationException("Schema 3 requires a declared PO field catalogue.");
        if (manifest.SchemaVersion != 3 && manifest.Packages.Any(x => x?.PoFieldCatalogueSha256 is not null))
            throw new InvalidOperationException("PO field catalogue requires schema 3.");
        if(manifest.Packages.Any(x=>x is null || !ValidId(x.ExtensionId)
            || string.IsNullOrWhiteSpace(x.PackageVersion) || x.PackageVersion.Length>40
            || string.IsNullOrWhiteSpace(x.AssemblyName) || x.AssemblyName.Length>128
            || string.IsNullOrWhiteSpace(x.AssemblyVersion) || x.AssemblyVersion.Length>32
            || x.AssemblySha256 is null || !Regex.IsMatch(x.AssemblySha256,@"\A[0-9A-Fa-f]{64}\z")))
            throw new InvalidOperationException("Invalid extension manifest entry.");
        if(manifest.Packages.Select(x=>x.ExtensionId).Distinct(StringComparer.Ordinal).Count()!=manifest.Packages.Length
            || manifest.Packages.Select(x=>x.AssemblyName).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=manifest.Packages.Length)
            throw new InvalidOperationException("Duplicate extension package identity.");
        var installed=ImmutableArray.CreateBuilder<InstalledExtensionPackage>();
        foreach(var assembly in assemblies)
        {
            if(assembly.IsDynamic || string.IsNullOrWhiteSpace(assembly.Location) || AssemblyLoadContext.GetLoadContext(assembly)!=AssemblyLoadContext.Default)
                throw new InvalidOperationException("Only explicitly host-referenced extension assemblies are supported.");
            var issues=ExtensionArchitectureInspector.Inspect(assembly.Location);
            if(!issues.IsEmpty)throw new InvalidOperationException("Extension architecture boundary rejected: "+string.Join(", ",issues.Select(x=>x.Code).Distinct()));
            var descriptor=assembly.GetCustomAttribute<ExtensionPackageAttribute>()
                ?? throw new InvalidOperationException("Extension package metadata is missing.");
            var name=assembly.GetName();
            var declared=manifest.Packages.SingleOrDefault(x=>x.AssemblyName==name.Name)
                ?? throw new InvalidOperationException("Compiled extension is not in the release manifest.");
            var hash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location)));
            if(!ValidId(descriptor.ExtensionId) || !allowed.Contains(descriptor.ExtensionId)
                || descriptor.PackageVersion.Length>40 || !Regex.IsMatch(descriptor.PackageVersion,@"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?\z")
                || descriptor.ExtensionId!=declared.ExtensionId || descriptor.PackageVersion!=declared.PackageVersion
                || descriptor.HostContractVersion!=ExtensionContract.Version || declared.HostContractVersion!=ExtensionContract.Version
                || declared.AssemblyVersion!=name.Version?.ToString()
                || !Regex.IsMatch(declared.AssemblySha256,@"\A[0-9A-Fa-f]{64}\z")
                || !hash.Equals(declared.AssemblySha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Extension identity, contract, assembly version or trusted release hash mismatch.");
            var settings = ExtensionSettingValidation.Catalogue(declared.Settings);
            var fields = SoExtensionFieldCatalogue.Read(assembly, manifest.SchemaVersion, declared.FieldCatalogueSha256, settings);
            var poFields = SoExtensionFieldCatalogue.ReadReviewedResource(assembly, manifest.SchemaVersion == 3,
                declared.PoFieldCatalogueSha256, settings, PoExtensionFieldContract.ResourceName, PoExtensionFieldContract.EnableSetting);
            installed.Add(new(descriptor.ExtensionId,descriptor.PackageVersion,name.Name!,name.Version!.ToString(),hash,descriptor.HostContractVersion)
            { Settings = settings, Rules = ExtensionRuleCatalogue.Validate(declared.Rules),
                Pages = ExtensionPageCatalogue.Validate(assembly, declared.Pages), SoFields = fields,
                SoFieldCatalogueSha256 = declared.FieldCatalogueSha256?.ToUpperInvariant(),
                PoFields = poFields, PoFieldCatalogueSha256 = declared.PoFieldCatalogueSha256?.ToUpperInvariant() });
        }
        return new(installed.ToImmutable());
    }
    static bool ValidId(string id)=>id is not null && id.Length<=80 && Regex.IsMatch(id,@"\A[a-z][a-z0-9-]*(?:\.[a-z][a-z0-9-]*)*\z");
}
