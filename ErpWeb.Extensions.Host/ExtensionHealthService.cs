using System.Collections.Immutable;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace ErpWeb.Extensions.Host;

/// <summary>Read-only, scope-bound support diagnostics. No rule execution or entitlement decisions.</summary>
public sealed class ExtensionHealthService(IExtensionAdministrationGuard guard, IExtensionPackageRegistry registry,
    IExtensionPolicyStore store, IDbContextFactory<AppDbContext> factory) : IExtensionHealthService
{
    private static readonly Type[] SchemaEntities =
    [
        typeof(AdExtensionPackage), typeof(AdExtensionActivation), typeof(AdExtensionCacheState),
        typeof(AdExtensionOperationAudit), typeof(AdExtensionSetting), typeof(AdCompanyRuleBinding),
        typeof(AdCompanyPageBinding), typeof(AdExtensionMenuOwnership), typeof(AdSoExtensionFieldValue),
        typeof(AdPoExtensionFieldValue)
    ];

    private sealed record MenuMetadata(int Id, string Code, string? Route, bool Active);
    private sealed record PageMetadata(IReadOnlyList<AdCompanyPageBinding> Bindings, IReadOnlyList<MenuMetadata> Menus,
        IReadOnlyList<AdExtensionMenuOwnership> Ownership);
    private sealed record SchemaResult(string Provider, ImmutableArray<ExtensionSchemaCheck> Checks);

    public async Task<ExtensionHealthReport> CheckAsync(CancellationToken cancellationToken = default)
    {
        var initial = await guard.GetIdentityAsync(cancellationToken);
        if (initial is null || !initial.Access.Allowed || !ValidScope(initial.Scope))
            throw new UnauthorizedAccessException("Extension health requires a current deployment grant.");
        var checkId = Guid.NewGuid();
        var issues = new List<ExtensionHealthIssue>();
        var schema = new SchemaResult("Unavailable", []);
        ImmutableArray<ExtensionPackageHealth> packages = [];
        ExtensionPolicyVersions? versions = null;
        // One bounded diagnostic; caller cancellations propagate. No diagnostics are ever used as cached authority.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        try
        {
            schema = await ProbeSchemaAsync(ct);
            foreach (var table in schema.Checks.Where(x => !x.Queryable))
                Add(issues, "SCHEMA_UNAVAILABLE", ExtensionHealthSeverity.Blocked,
                    "Required metadata table or mapped columns could not be queried. Verify installation and permissions.", table.ObjectName);
            if (schema.Checks.IsEmpty)
                Add(issues, "SCHEMA_UNAVAILABLE", ExtensionHealthSeverity.Blocked, "The metadata provider or connection is unavailable.");

            if (schema.Checks.Count(x => x.Queryable) > 0)
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    await DemandSameAsync(initial, ct);
                    var before = await store.VersionsAsync(initial.Scope.CompanyCode, ct);
                    var data = await store.DataAsync(initial.Scope.CompanyCode, initial.Scope.BranchCode!, ct);
                    var pages = await ReadPagesAsync(initial.Scope, schema, ct);
                    var after = await store.VersionsAsync(initial.Scope.CompanyCode, ct);
                    if (before != after) continue;
                    var snapshot = ExtensionPolicyReader.Resolve(initial.Scope, after, registry.Packages, data, administration: true);
                    var candidateIssues = new List<ExtensionHealthIssue>();
                    var candidatePackages = Analyze(initial.Scope, snapshot, data, pages, candidateIssues);
                    await DemandSameAsync(initial, ct);
                    issues.AddRange(candidateIssues);
                    packages = candidatePackages;
                    versions = after;
                    break;
                }
                if (versions is null)
                    Add(issues, "POLICY_UNSTABLE", ExtensionHealthSeverity.Blocked,
                        "Policy changed while reading. Retry after extension administration changes finish.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (UnauthorizedAccessException) { throw; }
        catch (OperationCanceledException)
        {
            Add(issues, "CHECK_TIMEOUT", ExtensionHealthSeverity.Blocked, "The check timed out. Retry or contact deployment support.");
            versions = null; packages = [];
        }
        catch (Exception)
        {
            // Raw exceptions can include SQL/paths/settings. Do not surface or serialize them.
            Add(issues, "POLICY_UNAVAILABLE", ExtensionHealthSeverity.Blocked,
                "Policy metadata could not be read consistently. Verify the schema, connection and permissions.");
            versions = null; packages = [];
        }
        // The same authenticated subject and scope must still have a deployment grant, including on errors.
        cancellationToken.ThrowIfCancellationRequested();
        await DemandSameAsync(initial, cancellationToken);
        if (versions is null)
        {
            // Verified startup registry is still useful when business metadata is unavailable.
            packages = registry.Packages.Select(p => Package(p, "Not checked", false, "Not checked",
                p.SoFields.IsEmpty ? "Not declared" : "Not checked", p.PoFields.IsEmpty ? "Not declared" : "Not checked")).ToImmutableArray();
        }
        var limited = issues.Distinct().Take(100).ToList();
        if (issues.Distinct().Count() > 100)
            limited.Add(new("DIAGNOSTIC_LIMIT", ExtensionHealthSeverity.Blocked, "Additional findings omitted. Review scoped metadata offline."));
        return new(checkId, DateTime.UtcNow, initial.Scope.CompanyCode, initial.Scope.BranchCode!, schema.Provider,
            versions is not null, versions?.Global, versions?.Company, schema.Checks, packages, limited.ToImmutableArray());
    }

    private async Task DemandSameAsync(ExtensionAdminIdentity initial, CancellationToken ct)
    {
        var current = await guard.GetIdentityAsync(ct);
        if (current is null || !current.Access.Allowed || current.Subject != initial.Subject
            || !Same(current.Scope.CompanyCode, initial.Scope.CompanyCode) || !Same(current.Scope.BranchCode, initial.Scope.BranchCode)
            || !Same(current.Scope.UserId, initial.Scope.UserId)
            || current.Access.CanManageCompany != initial.Access.CanManageCompany
            || current.Access.CanApprovePackages != initial.Access.CanApprovePackages)
            throw new UnauthorizedAccessException("Extension health access or tenant scope changed. Refresh and retry.");
    }
    private static bool ValidScope(TenantScope scope) => !string.IsNullOrWhiteSpace(scope.CompanyCode) && scope.CompanyCode != "*"
        && !string.IsNullOrWhiteSpace(scope.BranchCode) && scope.BranchCode != "*";
    private static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static void Add(List<ExtensionHealthIssue> issues, string code, ExtensionHealthSeverity severity, string message, string? subject = null)
    {
        // Bound diagnostics even if a damaged metadata table contains thousands of obsolete rows.
        var issue = new ExtensionHealthIssue(code, severity, message, subject);
        if (issues.Count < 102 && !issues.Contains(issue)) issues.Add(issue);
    }

    private async Task<SchemaResult> ProbeSchemaAsync(CancellationToken ct)
    {
        var checks = ImmutableArray.CreateBuilder<ExtensionSchemaCheck>();
        await using var db = await factory.CreateDbContextAsync(ct);
        var sqlServer = db.Database.IsSqlServer();
        var sqlite = db.Database.ProviderName?.Contains("Sqlite", StringComparison.Ordinal) == true;
        if (!sqlServer && !sqlite) return new("Unsupported", []);
        var provider = sqlServer ? "SQL Server" : "SQLite";
        var helper = db.GetService<ISqlGenerationHelper>();
        // All identifiers originate exclusively from the compiled EF model, not a request or stored value.
        foreach (var type in SchemaEntities)
        {
            var entity = db.Model.FindEntityType(type) ?? throw new InvalidOperationException("Missing health model entity.");
            var table = entity.GetTableName() ?? throw new InvalidOperationException("Missing health model table.");
            var modelSchema = entity.GetSchema();
            var storeObject = StoreObjectIdentifier.Table(table, modelSchema);
            var columns = entity.GetProperties().Select(p => p.GetColumnName(storeObject)).Where(c => c is not null)
                .Select(c => helper.DelimitIdentifier(c!)).Distinct(StringComparer.Ordinal).ToArray();
            var qualified = helper.DelimitIdentifier(table, sqlServer ? modelSchema ?? "dbo" : modelSchema);
            if (columns.Length == 0) throw new InvalidOperationException("Missing health model columns.");
            var projection = string.Join(", ", columns);
            var statement = sqlServer ? $"SELECT TOP (0) {projection} FROM {qualified};" : $"SELECT {projection} FROM {qualified} LIMIT 0;";
            try
            {
                if (db.Database.GetDbConnection().State != System.Data.ConnectionState.Open)
                    await db.Database.OpenConnectionAsync(ct);
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = statement;
                command.CommandTimeout = 5;
                // SQL parses the mapped columns, but not one data row is materialized.
                await using var reader = await command.ExecuteReaderAsync(ct);
                checks.Add(new(table, true));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { checks.Add(new(table, false)); }
        }
        return new(provider, checks.ToImmutable());
    }

    private async Task<PageMetadata?> ReadPagesAsync(TenantScope scope, SchemaResult schema, CancellationToken ct)
    {
        if (!schema.Checks.Any(x => x.ObjectName == "AdCompanyPageBinding" && x.Queryable)
            || !schema.Checks.Any(x => x.ObjectName == "AdExtensionMenuOwnership" && x.Queryable)) return null;
        await using var db = await factory.CreateDbContextAsync(ct);
        var bindings = await db.AdCompanyPageBindings.AsNoTracking().Where(x => x.CompanyCode == scope.CompanyCode
            && (x.BranchScope == "*" || x.BranchScope == scope.BranchCode)).Take(501).ToListAsync(ct);
        if (bindings.Count > 500) throw new InvalidOperationException("Page metadata exceeds health check limit.");
        var ids = registry.Packages.Select(p => p.ExtensionId).ToArray();
        var codes = registry.Packages.SelectMany(p => p.Pages).Select(p => p.MenuCode).Distinct().ToArray();
        var menus = await db.Menus.AsNoTracking().Where(m => codes.Contains(m.MenuCode))
            .Select(m => new MenuMetadata(m.MenuId, m.MenuCode, m.Route, m.IsActive)).Take(501).ToListAsync(ct);
        var owners = await db.AdExtensionMenuOwnerships.AsNoTracking().Where(o => ids.Contains(o.ExtensionId))
            .Take(501).ToListAsync(ct);
        if (menus.Count > 500 || owners.Count > 500) throw new InvalidOperationException("Menu metadata exceeds health check limit.");
        return new(bindings, menus, owners);
    }

    private ImmutableArray<ExtensionPackageHealth> Analyze(TenantScope scope, ExtensionPolicySnapshot snapshot,
        ExtensionPolicyData data, PageMetadata? pages, List<ExtensionHealthIssue> issues)
    {
        bool CurrentScope(string company, string branch) => Same(company, scope.CompanyCode)
            && (branch == "*" || Same(branch, scope.BranchCode));
        foreach (var row in data.Activations.Where(a => CurrentScope(a.CompanyCode, a.BranchScope) && a.IsEnabled))
        {
            // Runtime rejects an enabled unavailable version in either relevant scope, even if shadowed.
            if (!registry.Packages.Any(p => p.ExtensionId == row.ExtensionId && p.PackageVersion == row.Version))
                Add(issues, "ACTIVATION_RELEASE_UNAVAILABLE", ExtensionHealthSeverity.Blocked,
                    "An enabled company/branch activation refers to a package version absent from this host.");
        }
        var result = ImmutableArray.CreateBuilder<ExtensionPackageHealth>();
        foreach (var policy in snapshot.Packages)
        {
            var p = policy.Installed;
            var approval = data.Packages.SingleOrDefault(x => x.ExtensionId == p.ExtensionId && x.Version == p.PackageVersion);
            bool identity = approval is not null && approval.HostContractVersion == p.HostContractVersion
                && approval.AssemblyName == p.AssemblyName && approval.AssemblyVersion == p.AssemblyVersion
                && string.Equals(approval.AssemblySha256, p.AssemblySha256, StringComparison.OrdinalIgnoreCase);
            string approvalStatus = approval?.PackageStatus switch
            { "APPROVED" => "Approved", "DISABLED" => "Disabled", "INSTALLED" => "Registered", null => "Not registered", _ => "Unknown" };
            if (approval is not null && !identity)
                Add(issues, "APPROVAL_IDENTITY_MISMATCH", ExtensionHealthSeverity.Review,
                    "Stored package approval identity does not match the installed release. Review the exact release; page/rule authority is unchanged.", p.ExtensionId);
            var activation = policy.Branch ?? policy.Company;
            if (activation?.IsEnabled == true && !policy.IsEnabled)
                Add(issues, "ACTIVATION_INEFFECTIVE", ExtensionHealthSeverity.Review,
                    "An enabled activation is not effective under current package approval/version.", p.ExtensionId);
            if (policy.Settings.Any(s => s.Error is not null))
                Add(issues, "SETTING_REVIEW", ExtensionHealthSeverity.Blocked,
                    "One or more stored setting versions or values require review. No setting values are shown.", p.ExtensionId);
            if (data.Settings.Any(s => CurrentScope(s.CompanyCode, s.BranchScope) && s.ExtensionId == p.ExtensionId
                && !p.Settings.Any(d => d.Key == s.SettingKey)))
                Add(issues, "RETIRED_SETTING", ExtensionHealthSeverity.Review, "An obsolete setting key is retained in scoped metadata.", p.ExtensionId);

            string Fields(bool declared, bool approved, string key, string code)
            {
                if (!declared) return "Not declared";
                var flag = policy.Settings.SingleOrDefault(x => x.Definition.Key == key);
                if (flag?.Error is not null || flag is null) return "Review required";
                if (flag.EffectiveValue != "true") return "Disabled";
                if (activation?.IsEnabled != true) return "Inactive";
                if (approved && policy.IsEnabled) return "Eligible";
                Add(issues, code, ExtensionHealthSeverity.Blocked,
                    "Field editing is configured on but the exact installed release or activation is not eligible.", p.ExtensionId);
                return "Blocked";
            }
            result.Add(Package(p, approvalStatus, identity, policy.IsEnabled ? "Enabled" : "Not enabled",
                Fields(!p.SoFields.IsEmpty, policy.SoFieldReleaseApproved, SoExtensionFieldContract.EnableSetting, "SO_FIELDS_BLOCKED"),
                Fields(!p.PoFields.IsEmpty, policy.PoFieldReleaseApproved, PoExtensionFieldContract.EnableSetting, "PO_FIELDS_BLOCKED")));
        }

        var effectiveRules = snapshot.RuleBindings.GroupBy(x => (x.ExtensionId, x.RuleId))
            .Select(g => g.SingleOrDefault(x => x.BranchScope != "*") ?? g.Single(x => x.BranchScope == "*"));
        foreach (var b in effectiveRules.Where(x => x.IsEnabled))
        {
            var p = snapshot.Packages.SingleOrDefault(x => x.Installed.ExtensionId == b.ExtensionId);
            var d = p?.Installed.Rules.SingleOrDefault(r => r.RuleId == b.RuleId);
            if (p?.IsEnabled != true || d is null || d.BehaviorVersion != b.BehaviorVersion
                || ExtensionValidationDispatcher.Code(d.DocumentKind) != b.DocumentKind)
                Add(issues, "RULE_BINDING_BLOCKED", ExtensionHealthSeverity.Blocked,
                    "An enabled effective rule has no compatible activated definition. Affected saves may be blocked.",
                    d is null ? null : $"{p!.Installed.ExtensionId}/{d.RuleId}");
        }

        if (pages is not null)
        {
            var effectivePages = pages.Bindings.Where(x => CurrentScope(x.CompanyCode, x.BranchScope))
                .GroupBy(x => (x.LogicalMenuCode, x.ScreenKind))
                .Select(g => g.SingleOrDefault(x => x.BranchScope != "*") ?? g.Single(x => x.BranchScope == "*"));
            foreach (var b in effectivePages.Where(x => x.IsEnabled))
            {
                var p = snapshot.Packages.SingleOrDefault(x => x.Installed.ExtensionId == b.ExtensionId);
                var d = p?.Installed.Pages.SingleOrDefault(x => x.PageId == b.PageId);
                if (p?.IsEnabled != true || d is null || d.BehaviorVersion != b.BehaviorVersion
                    || d.MenuCode != b.LogicalMenuCode || d.ScreenKind != b.ScreenKind)
                {
                    Add(issues, "PAGE_BINDING_BLOCKED", ExtensionHealthSeverity.Blocked,
                        "An enabled effective page binding has no compatible activated definition.",
                        d is null ? null : $"{p!.Installed.ExtensionId}/{d.PageId}");
                    continue;
                }
                bool menuValid = d.ScreenKind == ExtensionPageRoute.StandaloneScreenKind
                    ? pages.Menus.Any(m => m.Active && m.Code == d.MenuCode && m.Route == ExtensionPageRoute.For(p.Installed.ExtensionId, d.PageId)
                        && pages.Ownership.Any(o => o.MenuId == m.Id && o.ExtensionId == p.Installed.ExtensionId
                            && o.Version == p.Installed.PackageVersion && o.SourceDefinitionId == d.PageId))
                    : ExtensionPageRoute.IsCommercialScreen(d.ScreenKind) && ExtensionPageRoute.IsCommercialMenu(d.MenuCode)
                        && pages.Menus.Any(m => m.Active && m.Code == d.MenuCode && m.Route == ExtensionPageRoute.StandardPath(d.MenuCode));
                if (!menuValid)
                    Add(issues, "PAGE_MENU_NOT_SYNCED", ExtensionHealthSeverity.Blocked,
                        "The enabled binding lacks matching active menu metadata. Review synchronization; no end-user RBAC decision was made.",
                        $"{p.Installed.ExtensionId}/{d.PageId}");
            }
        }
        return result.ToImmutable();
    }

    private static ExtensionPackageHealth Package(InstalledExtensionPackage p, string approval, bool identity, string activation, string so, string po) =>
        new(p.ExtensionId, p.PackageVersion, p.AssemblyName, p.AssemblyVersion, p.AssemblySha256, p.HostContractVersion,
            approval, identity, activation, so, po, p.SoFieldCatalogueSha256, p.PoFieldCatalogueSha256,
            p.Rules.Select(x => new ExtensionBehaviorHealth("Rule", x.RuleId, x.BehaviorVersion))
                .Concat(p.Pages.Select(x => new ExtensionBehaviorHealth("Page", x.PageId, x.BehaviorVersion)))
                .Concat(p.SoFields.Select(x => new ExtensionBehaviorHealth("SO field", x.FieldId, x.BehaviorVersion)))
                .Concat(p.PoFields.Select(x => new ExtensionBehaviorHealth("PO field", x.FieldId, x.BehaviorVersion))).ToImmutableArray());
}
