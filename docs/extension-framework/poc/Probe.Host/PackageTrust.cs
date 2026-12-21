using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Components;

namespace Probe.Host;

public sealed record PackageRegistry(Assembly[] Assemblies);
public sealed record ManifestEntry(string AssemblyName, string Version, string Sha256, int HostContractVersion);

public static class PackageTrust
{
    public static void Verify(Assembly[] assemblies, string? manifestPath)
    {
        var entries = manifestPath is null ? [] : JsonSerializer.Deserialize<ManifestEntry[]>(File.ReadAllText(manifestPath))
            ?? throw new InvalidOperationException("Missing manifest entries.");
        if (entries.Length != assemblies.Length || entries.Select(x => x.AssemblyName).Distinct().Count() != entries.Length)
            throw new InvalidOperationException("Package allowlist mismatch.");
        var routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hostType in typeof(App).Assembly.GetTypes())
            foreach (var route in hostType.GetCustomAttributes<RouteAttribute>())
                if (!routes.Add(route.Template)) throw new InvalidOperationException("Duplicate host route.");
        foreach (var assembly in assemblies)
        {
            var entry = entries.SingleOrDefault(x => x.AssemblyName == assembly.GetName().Name)
                ?? throw new InvalidOperationException("Package not approved.");
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location)));
            if (entry.HostContractVersion != 1 || entry.Version != assembly.GetName().Version?.ToString()
                || !entry.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Package integrity/contract mismatch.");
            foreach (var type in assembly.GetTypes())
                foreach (var route in type.GetCustomAttributes<RouteAttribute>())
                    if (!routes.Add(route.Template)) throw new InvalidOperationException("Duplicate route.");
        }
    }
}
