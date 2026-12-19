using System.Collections.Immutable;

namespace ErpWeb.Extensions.Abstractions;

public enum ExtensionSettingKind { Text, Boolean, Choice }
public enum ExtensionPolicyScope { Company, CurrentBranch }

/// <summary>Deployment-reviewed catalogue; values are never interpreted as C#, SQL or JSON rules.</summary>
public sealed record ExtensionSettingDefinition(string Key, string Label, ExtensionSettingKind Kind,
    string DefaultValue, int MaxLength = 200, ImmutableArray<string> Choices = default);

public sealed record ExtensionStoredActivation(string Version, bool IsEnabled, string RowVersion);
public sealed record ExtensionStoredSetting(string Version, string Value, string RowVersion);
public sealed record ExtensionSettingState(ExtensionSettingDefinition Definition,
    ExtensionStoredSetting? Company, ExtensionStoredSetting? Branch, string EffectiveValue, string Source, string? Error = null);
public sealed record ExtensionPackagePolicy(InstalledExtensionPackage Installed, string PackageStatus,
    string? PackageRowVersion, ExtensionStoredActivation? Company, ExtensionStoredActivation? Branch,
    bool IsEnabled, string Status, ImmutableArray<ExtensionSettingState> Settings)
{
    // Stricter identity check for SO-field writes only; existing page/rule semantics unchanged.
    public bool SoFieldReleaseApproved { get; init; }
    public bool PoFieldReleaseApproved { get; init; }
}
public sealed record ExtensionPolicySnapshot(string CompanyCode, string BranchCode, long GlobalVersion,
    long CompanyVersion, ImmutableArray<ExtensionPackagePolicy> Packages)
{
    public ImmutableArray<ExtensionRuleBindingState> RuleBindings { get; init; } = [];
}
public sealed record ExtensionAdminAccess(bool CanManageCompany, bool CanApprovePackages,
    string? CompanyCode, string? BranchCode)
{
    public bool Allowed => CanManageCompany || CanApprovePackages;
    public static ExtensionAdminAccess Denied { get; } = new(false, false, null, null);
}
public sealed record ExtensionAuditRow(long Id, DateTime OccurredUtc, string Actor, string? Branch,
    string? ExtensionId, string Action, string Outcome, Guid CorrelationId)
{
    public string ActionLabel => Action switch
    {
        "APPROVE_PACKAGE" => "Approve package", "DISABLE_PACKAGE" => "Disable package",
        "ENABLE_COMPANY_SCOPE" => "Enable activation", "DENY_COMPANY_SCOPE" => "Deny activation",
        "INHERIT_COMPANY_ACTIVATION" => "Use company activation",
        "SET_SETTING" => "Save setting", "RESET_SETTING" => "Reset setting",
        "SET_RULE" => "Save rule binding", "RESET_RULE" => "Reset rule binding", _ => Action
    };
}
public sealed record ExtensionManagementView(ExtensionAdminAccess Access, ExtensionPolicySnapshot Policy,
    ImmutableArray<ExtensionAuditRow> History);

public interface IExtensionPolicyReader
{
    /// <summary>Reads current trusted tenant authority every time; never a circuit-cached decision.</summary>
    Task<ExtensionPolicySnapshot> ReadAsync(CancellationToken cancellationToken = default);
}

public interface IExtensionAdministrationService
{
    Task<ExtensionAdminAccess> GetAccessAsync(CancellationToken cancellationToken = default);
    Task<ExtensionManagementView> GetViewAsync(CancellationToken cancellationToken = default);
    Task SetPackageApprovalAsync(string extensionId, bool approved, string? expectedRowVersion,
        CancellationToken cancellationToken = default);
    Task SetActivationAsync(string extensionId, ExtensionPolicyScope scope, bool enabled,
        string? expectedRowVersion, CancellationToken cancellationToken = default);
    Task ResetBranchActivationAsync(string extensionId, string expectedRowVersion,
        CancellationToken cancellationToken = default);
    Task SetSettingAsync(string extensionId, ExtensionPolicyScope scope, string key, string value,
        string? expectedRowVersion, CancellationToken cancellationToken = default);
    Task ResetSettingAsync(string extensionId, ExtensionPolicyScope scope, string key,
        string expectedRowVersion, CancellationToken cancellationToken = default);
    Task SetRuleBindingAsync(string extensionId, ExtensionPolicyScope scope, string ruleId, bool enabled,
        bool mandatory, int? priorityOverride, string? expectedRowVersion, CancellationToken cancellationToken = default);
    Task ResetRuleBindingAsync(string extensionId, ExtensionPolicyScope scope, string ruleId,
        string expectedRowVersion, CancellationToken cancellationToken = default);
}

public sealed class ExtensionConcurrencyException() : InvalidOperationException(
    "This extension record changed. Refresh the page and review the latest values before saving.");
public sealed class ExtensionPolicyUnavailableException(string message) : InvalidOperationException(message);
public sealed class ExtensionAdministrationException(string message) : InvalidOperationException(message);
