using System.Collections.Immutable;

namespace ErpWeb.Extensions.Abstractions;

// Informational support projection only. Never a permission, routing or transaction decision.
public enum ExtensionHealthSeverity { Review, Blocked }
public sealed record ExtensionHealthIssue(string Code, ExtensionHealthSeverity Severity, string Message, string? Subject = null);
public sealed record ExtensionSchemaCheck(string ObjectName, bool Queryable);
public sealed record ExtensionBehaviorHealth(string Kind, string Id, int BehaviorVersion);
public sealed record ExtensionPackageHealth(string ExtensionId, string PackageVersion, string AssemblyName,
    string AssemblyVersion, string AssemblySha256, int HostContractVersion, string ApprovalStatus,
    bool ApprovalIdentityMatches, string ActivationStatus, string SoFields, string PoFields,
    string? SoCatalogueSha256, string? PoCatalogueSha256, ImmutableArray<ExtensionBehaviorHealth> Behaviors);
public sealed record ExtensionHealthReport(Guid CheckId, DateTime CheckedUtc, string CompanyCode, string BranchCode,
    string Provider, bool PolicySnapshotStable, long? GlobalVersion, long? CompanyVersion,
    ImmutableArray<ExtensionSchemaCheck> SchemaChecks, ImmutableArray<ExtensionPackageHealth> Packages,
    ImmutableArray<ExtensionHealthIssue> Issues);

public interface IExtensionHealthService
{
    // No caller-supplied company, branch, DB, paths, identity or filters.
    Task<ExtensionHealthReport> CheckAsync(CancellationToken cancellationToken = default);
}
