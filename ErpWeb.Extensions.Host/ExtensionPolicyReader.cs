using System.Collections.Immutable;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Extensions;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Extensions.Host;

public sealed record ExtensionPolicyVersions(long Global, long Company);
public sealed record ExtensionPolicyData(IReadOnlyList<AdExtensionPackage> Packages,
    IReadOnlyList<AdExtensionActivation> Activations, IReadOnlyList<AdExtensionSetting> Settings)
{
    public IReadOnlyList<AdCompanyRuleBinding> RuleBindings { get; init; } = [];
}

/// <summary>Host-only storage seam for deterministic interleaving tests. Never exposed to RCL/UI code.</summary>
public interface IExtensionPolicyStore
{
    Task<ExtensionPolicyVersions> VersionsAsync(string company, CancellationToken cancellationToken);
    Task<ExtensionPolicyData> DataAsync(string company, string branch, CancellationToken cancellationToken);
}

public sealed class ExtensionPolicyStore(IDbContextFactory<AppDbContext> factory) : IExtensionPolicyStore
{
    public async Task<ExtensionPolicyVersions> VersionsAsync(string company, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.AdExtensionCacheStates.AsNoTracking()
            .Where(x => x.ScopeKey == "GLOBAL" || x.ScopeKey == company).ToListAsync(cancellationToken);
        var global = rows.SingleOrDefault(x => string.Equals(x.ScopeKey, "GLOBAL", StringComparison.OrdinalIgnoreCase));
        var local = rows.SingleOrDefault(x => string.Equals(x.ScopeKey, company, StringComparison.OrdinalIgnoreCase));
        if (global is null || global.CacheVersion < 0 || local?.CacheVersion < 0)
            throw new ExtensionPolicyUnavailableException("Extension policy versions are missing or invalid. Contact the deployment administrator.");
        return new(global.CacheVersion, local?.CacheVersion ?? 0);
    }

    public async Task<ExtensionPolicyData> DataAsync(string company, string branch, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var activations = await db.AdExtensionActivations.AsNoTracking()
            .Where(x => x.CompanyCode == company && (x.BranchScope == "*" || x.BranchScope == branch)).ToListAsync(cancellationToken);
        var packages = await db.AdExtensionPackages.AsNoTracking().ToListAsync(cancellationToken);
        var settings = await db.AdExtensionSettings.AsNoTracking()
            .Where(x => x.CompanyCode == company && (x.BranchScope == "*" || x.BranchScope == branch)).ToListAsync(cancellationToken);
        var rules = await ExtensionRuleSchema.ExistsAsync(db, cancellationToken)
            ? await db.AdCompanyRuleBindings.AsNoTracking().Where(x => x.CompanyCode == company
                && (x.BranchScope == "*" || x.BranchScope == branch)).ToListAsync(cancellationToken) : [];
        return new(packages, activations, settings) { RuleBindings = rules };
    }
}

/// <summary>No mutable authority state is retained across calls in a Blazor circuit.</summary>
public sealed class ExtensionPolicyReader(ITenantScopeContext tenant, ICurrentUserService user,
    IExtensionPackageRegistry registry, IExtensionPolicyStore store) : IExtensionPolicyReader
{
    public async Task<ExtensionPolicySnapshot> ReadAsync(CancellationToken cancellationToken = default)
        => await ReadCoreAsync(false, cancellationToken);

    internal Task<ExtensionPolicySnapshot> ReadForAdministrationAsync(CancellationToken cancellationToken)
        => ReadCoreAsync(true, cancellationToken);

    async Task<ExtensionPolicySnapshot> ReadCoreAsync(bool administration, CancellationToken cancellationToken)
    {
        if (!user.IsAuthenticated || user.MustChangePassword)
            throw new UnauthorizedAccessException("Sign in before reading extension policy.");
        var scope = tenant.TryBranchScope();
        if (scope is null || scope.CompanyCode == "*" || scope.BranchCode == "*")
            throw new UnauthorizedAccessException("A valid current company and branch are required.");
        // Every mutation atomically increments the relevant monotonic version. Read committed
        // projections are accepted only when both surrounding authoritative version reads agree.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = await store.VersionsAsync(scope.CompanyCode, cancellationToken);
            var data = await store.DataAsync(scope.CompanyCode, scope.BranchCode!, cancellationToken);
            var after = await store.VersionsAsync(scope.CompanyCode, cancellationToken);
            if (before == after) return Resolve(scope, after, registry.Packages, data, administration);
        }
        throw new ExtensionPolicyUnavailableException("Extension policy changed repeatedly. Retry the operation after administration changes finish.");
    }

    public static ExtensionPolicySnapshot Resolve(TenantScope scope, ExtensionPolicyVersions versions,
        ImmutableArray<InstalledExtensionPackage> installed, ExtensionPolicyData data, bool administration = false)
    {
        var relevantActivations = data.Activations.Where(x => SameCompany(x.CompanyCode, scope.CompanyCode)
            && (x.BranchScope == "*" || SameCompany(x.BranchScope, scope.BranchCode!))).ToArray();
        if (!administration && relevantActivations.Any(x => x.IsEnabled && !installed.Any(p => p.ExtensionId == x.ExtensionId && p.PackageVersion == x.Version)))
            throw new ExtensionPolicyUnavailableException("An enabled extension version is unavailable in this host release.");
        var packages = ImmutableArray.CreateBuilder<ExtensionPackagePolicy>();
        foreach (var item in installed)
        {
            var package = data.Packages.SingleOrDefault(x => x.ExtensionId == item.ExtensionId && x.Version == item.PackageVersion);
            var company = relevantActivations.SingleOrDefault(x => x.ExtensionId == item.ExtensionId && x.BranchScope == "*");
            var branch = relevantActivations.SingleOrDefault(x => x.ExtensionId == item.ExtensionId && SameCompany(x.BranchScope, scope.BranchCode!));
            var activation = branch ?? company;
            var approved = package?.PackageStatus == "APPROVED" && package.HostContractVersion == item.HostContractVersion;
            var enabled = approved && activation?.IsEnabled == true && activation.Version == item.PackageVersion;
            var settings = ImmutableArray.CreateBuilder<ExtensionSettingState>();
            foreach (var definition in item.Settings)
            {
                var candidates = data.Settings.Where(x => SameCompany(x.CompanyCode, scope.CompanyCode) && x.ExtensionId == item.ExtensionId
                    && x.SettingKey == definition.Key).ToArray();
                var companySetting = candidates.SingleOrDefault(x => x.BranchScope == "*");
                var branchSetting = candidates.SingleOrDefault(x => SameCompany(x.BranchScope, scope.BranchCode!));
                string? error = null;
                foreach (var stored in new[] { companySetting, branchSetting }.OfType<AdExtensionSetting>())
                {
                    try
                    {
                        if (stored.Version != item.PackageVersion)
                            throw new ExtensionPolicyUnavailableException("Extension settings require review for the installed package version.");
                        ExtensionSettingValidation.Value(definition, stored.Value);
                    }
                    catch (InvalidOperationException ex) when (administration) { error = ex.Message; }
                }
                var effective = branchSetting ?? companySetting;
                settings.Add(new(definition, Setting(companySetting), Setting(branchSetting), effective?.Value ?? definition.DefaultValue,
                    branchSetting is not null ? "Branch" : companySetting is not null ? "Company" : "Default", error));
            }
            packages.Add(new(item, package?.PackageStatus ?? "NOT REGISTERED", Token(package?.RowVersion), Activation(company), Activation(branch), enabled,
                enabled ? "Enabled" : !approved ? "Package not approved" : activation is not null && activation.Version != item.PackageVersion
                    ? "Activation version requires review" : branch?.IsEnabled == false ? "Branch denied" : "Disabled", settings.ToImmutable())
            {
                SoFieldReleaseApproved = approved && !item.SoFields.IsEmpty && item.SoFieldCatalogueSha256 is not null
                    && package!.AssemblyName == item.AssemblyName && package.AssemblyVersion == item.AssemblyVersion
                    && string.Equals(package.AssemblySha256, item.AssemblySha256, StringComparison.OrdinalIgnoreCase),
                PoFieldReleaseApproved = approved && !item.PoFields.IsEmpty && item.PoFieldCatalogueSha256 is not null
                    && package!.AssemblyName == item.AssemblyName && package.AssemblyVersion == item.AssemblyVersion
                    && string.Equals(package.AssemblySha256, item.AssemblySha256, StringComparison.OrdinalIgnoreCase)
            });
        }
        return new(scope.CompanyCode, scope.BranchCode!, versions.Global, versions.Company, packages.ToImmutable())
        {
            RuleBindings = data.RuleBindings.Where(x => SameCompany(x.CompanyCode, scope.CompanyCode)
                && (x.BranchScope == "*" || SameCompany(x.BranchScope, scope.BranchCode!)))
                .Select(x => new ExtensionRuleBindingState(x.ExtensionId, x.RuleId, x.BranchScope, x.DocumentKind,
                    x.BehaviorVersion, x.IsEnabled, x.IsMandatory, x.PriorityOverride, Token(x.RowVersion)!)).ToImmutableArray()
        };
    }

    static bool SameCompany(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    static string? Token(byte[]? bytes) => bytes is null ? null : Convert.ToBase64String(bytes);
    static ExtensionStoredActivation? Activation(AdExtensionActivation? row) => row is null ? null : new(row.Version, row.IsEnabled, Token(row.RowVersion)!);
    static ExtensionStoredSetting? Setting(AdExtensionSetting? row) => row is null ? null : new(row.Version, row.Value, Token(row.RowVersion)!);
}
