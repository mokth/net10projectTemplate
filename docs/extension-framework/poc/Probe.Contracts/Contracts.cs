using System.Collections.Immutable;

namespace Probe.Contracts;

// Throwaway Gate 0 contracts: no ERP references, no data access, never deploy this fixture.
public sealed class ReadCounter
{
    public int Reads;
}

public sealed record Entitlement(bool ErpAccess, string? Company, string? Branch,
    bool TrustedPackage, bool ActiveBinding, bool MenuPermission, bool BranchDenied = false)
{
    public bool Allows(string requiredCompany) => ErpAccess && TrustedPackage && ActiveBinding
        && MenuPermission && !BranchDenied && !string.IsNullOrWhiteSpace(Branch)
        && Branch.Length <= 5 && !string.IsNullOrWhiteSpace(Company) && Company.Length <= 5
        && Company.Equals(requiredCompany, StringComparison.Ordinal);
}

public sealed record PolicyVersion(long Company, long Global);
public sealed record PolicySnapshot(PolicyVersion Version, ImmutableDictionary<string, bool> Bindings);

public interface IPolicyReader
{
    Task<PolicyVersion> VersionAsync(CancellationToken ct);
    Task<ImmutableDictionary<string, bool>> BindingsAsync(CancellationToken ct);
}

public static class ConsistentPolicy
{
    // SQL adapter must read authority on each call, atomically bump versions with every mutation,
    // and use fresh no-tracking reads. This model alone is NOT proof of SQL isolation.
    public static async Task<PolicySnapshot> PinAsync(IPolicyReader reader, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var before = await reader.VersionAsync(ct);
            var bindings = await reader.BindingsAsync(ct);
            var after = await reader.VersionAsync(ct);
            if (before == after) return new(after, bindings);
        }
        throw new InvalidOperationException("Policy changed during all three attempts. Operation denied.");
    }
}
