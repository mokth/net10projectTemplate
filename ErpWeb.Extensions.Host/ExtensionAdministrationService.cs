using System.Collections.Immutable;
using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Extensions;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Extensions.Host;

public sealed partial class ExtensionAdministrationService(IExtensionAdministrationGuard guard,
    IDbContextFactory<AppDbContext> factory, IExtensionPackageRegistry registry,
    ExtensionPolicyReader policy) : IExtensionAdministrationService
{
    public async Task<ExtensionAdminAccess> GetAccessAsync(CancellationToken cancellationToken = default)
        => (await guard.GetIdentityAsync(cancellationToken))?.Access ?? ExtensionAdminAccess.Denied;

    public async Task<ExtensionManagementView> GetViewAsync(CancellationToken cancellationToken = default)
    {
        var identity = await DemandAsync(false, cancellationToken);
        var snapshot = await policy.ReadForAdministrationAsync(cancellationToken);
        if (!string.Equals(snapshot.CompanyCode, identity.Scope.CompanyCode, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(snapshot.BranchCode, identity.Scope.BranchCode, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The current company or branch changed. Reload the page.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var history = await db.AdExtensionOperationAudits.AsNoTracking()
            .Where(x => x.CompanyCode == identity.Scope.CompanyCode || x.CompanyCode == null)
            .OrderByDescending(x => x.OperationAuditId).Take(100)
            .Select(x => new ExtensionAuditRow(x.OperationAuditId, x.OccurredUtc, x.ActorId, x.BranchScope,
                x.ExtensionId, x.Action, x.Outcome, x.CorrelationId)).ToListAsync(cancellationToken);
        return new(identity.Access, snapshot, history.ToImmutableArray());
    }

    public Task SetPackageApprovalAsync(string extensionId, bool approved, string? expectedRowVersion,
        CancellationToken cancellationToken = default)
        => MutateAsync(extensionId, true, approved ? "APPROVE_PACKAGE" : "DISABLE_PACKAGE", async (db, identity, installed) =>
        {
            var row = await db.AdExtensionPackages.SingleOrDefaultAsync(x => x.ExtensionId == extensionId
                && x.Version == installed.PackageVersion, cancellationToken);
            CheckVersion(row?.RowVersion, expectedRowVersion);
            var before = row is null ? null : new { row.Version, row.PackageStatus, row.AssemblySha256 };
            if (row is null)
            {
                row = new() { ExtensionId = extensionId, Version = installed.PackageVersion };
                db.AdExtensionPackages.Add(row);
            }
            row.HostContractVersion = installed.HostContractVersion;
            row.AssemblyName = installed.AssemblyName;
            row.AssemblyVersion = installed.AssemblyVersion;
            row.AssemblySha256 = installed.AssemblySha256;
            row.PackageStatus = approved ? "APPROVED" : "DISABLED";
            return new(before, new { row.Version, row.PackageStatus, row.AssemblySha256 }, null);
        }, cancellationToken);

    public Task SetActivationAsync(string extensionId, ExtensionPolicyScope scope, bool enabled,
        string? expectedRowVersion, CancellationToken cancellationToken = default)
        => MutateAsync(extensionId, false, enabled ? "ENABLE_COMPANY_SCOPE" : "DENY_COMPANY_SCOPE", async (db, identity, installed) =>
        {
            var branch = Branch(identity, scope);
            if (enabled) await RequireApprovedAsync(db, installed, cancellationToken);
            else await RequireRegisteredAsync(db, installed, cancellationToken);
            var row = await db.AdExtensionActivations.SingleOrDefaultAsync(x => x.CompanyCode == identity.Scope.CompanyCode
                && x.BranchScope == branch && x.ExtensionId == extensionId, cancellationToken);
            CheckVersion(row?.RowVersion, expectedRowVersion);
            var before = row is null ? null : new { row.Version, row.IsEnabled };
            if (row is null)
            {
                row = new() { CompanyCode = identity.Scope.CompanyCode, BranchScope = branch, ExtensionId = extensionId };
                db.AdExtensionActivations.Add(row);
            }
            row.Version = installed.PackageVersion;
            row.IsEnabled = enabled;
            return new(before, new { row.Version, row.IsEnabled }, branch);
        }, cancellationToken);

    public Task ResetBranchActivationAsync(string extensionId, string expectedRowVersion,
        CancellationToken cancellationToken = default)
        => MutateAsync(extensionId, false, "INHERIT_COMPANY_ACTIVATION", async (db, identity, installed) =>
        {
            var branch = Branch(identity, ExtensionPolicyScope.CurrentBranch);
            var row = await db.AdExtensionActivations.SingleOrDefaultAsync(x => x.CompanyCode == identity.Scope.CompanyCode
                && x.BranchScope == branch && x.ExtensionId == extensionId, cancellationToken);
            CheckVersion(row?.RowVersion, expectedRowVersion);
            if (row is null) throw new ExtensionConcurrencyException();
            var before = new { row.Version, row.IsEnabled };
            db.AdExtensionActivations.Remove(row);
            return new(before, new { InheritCompany = true }, branch);
        }, cancellationToken);

    public Task SetSettingAsync(string extensionId, ExtensionPolicyScope scope, string key, string value,
        string? expectedRowVersion, CancellationToken cancellationToken = default)
        => ChangeSettingAsync(extensionId, scope, key, value, expectedRowVersion, false, cancellationToken);

    public Task ResetSettingAsync(string extensionId, ExtensionPolicyScope scope, string key,
        string expectedRowVersion, CancellationToken cancellationToken = default)
        => ChangeSettingAsync(extensionId, scope, key, null, expectedRowVersion, true, cancellationToken);

    Task ChangeSettingAsync(string extensionId, ExtensionPolicyScope scope, string key, string? value,
        string? expectedRowVersion, bool reset, CancellationToken cancellationToken)
        => MutateAsync(extensionId, false, reset ? "RESET_SETTING" : "SET_SETTING", async (db, identity, installed) =>
        {
            var branch = Branch(identity, scope);
            var definition = installed.Settings.SingleOrDefault(x => x.Key == key)
                ?? throw new ExtensionAdministrationException("This setting is not registered by the trusted release.");
            if (!reset) ExtensionSettingValidation.Value(definition, value!);
            await RequireRegisteredAsync(db, installed, cancellationToken);
            var row = await db.AdExtensionSettings.SingleOrDefaultAsync(x => x.CompanyCode == identity.Scope.CompanyCode
                && x.BranchScope == branch && x.ExtensionId == extensionId && x.SettingKey == key, cancellationToken);
            CheckVersion(row?.RowVersion, expectedRowVersion);
            var before = row is null ? null : new { row.SettingKey, row.Version, row.Value };
            if (reset)
            {
                if (row is null) throw new ExtensionConcurrencyException();
                db.AdExtensionSettings.Remove(row);
                return new(before, new { SettingKey = key, Inherit = true }, branch);
            }
            if (row is null)
            {
                row = new() { CompanyCode = identity.Scope.CompanyCode, BranchScope = branch, ExtensionId = extensionId, SettingKey = key };
                db.AdExtensionSettings.Add(row);
            }
            row.Version = installed.PackageVersion;
            row.Value = value!;
            return new(before, new { row.SettingKey, row.Version, row.Value }, branch);
        }, cancellationToken);

    sealed record Mutation(object? Before, object After, string? Branch);

    async Task MutateAsync(string extensionId, bool global, string action,
        Func<AppDbContext, ExtensionAdminIdentity, InstalledExtensionPackage, Task<Mutation>> mutate,
        CancellationToken cancellationToken)
    {
        var identity = await DemandAsync(global, cancellationToken);
        var installed = registry.Packages.SingleOrDefault(x => x.ExtensionId == extensionId)
            ?? throw new ExtensionAdministrationException("This extension is not installed in the trusted host release.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        // Low-volume admin writes use one database-owned lock across all nodes. It also orders
        // package revocation against tenant enabling. Business/document locks are never involved.
        if (db.Database.IsSqlServer())
            await db.Database.ExecuteSqlRawAsync("""
                DECLARE @r int;
                EXEC @r=sys.sp_getapplock @Resource=N'ERP_EXTENSION_METADATA_ADMIN',
                    @LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=15000;
                IF @r<0 THROW 51240, 'Extension administration is busy. Retry the change.', 1;
                """, cancellationToken);
        var globalState = await db.AdExtensionCacheStates.SingleOrDefaultAsync(x => x.ScopeKey == "GLOBAL", cancellationToken)
            ?? throw new ExtensionPolicyUnavailableException("Install extension metadata before making administration changes.");
        if (globalState.CacheVersion < 0) throw new ExtensionPolicyUnavailableException("Invalid global extension policy version.");
        var mutation = await mutate(db, identity, installed);
        var cache = global ? globalState : await db.AdExtensionCacheStates.SingleOrDefaultAsync(
            x => x.ScopeKey == identity.Scope.CompanyCode, cancellationToken);
        if (cache is null)
        {
            cache = new() { ScopeKey = identity.Scope.CompanyCode };
            db.AdExtensionCacheStates.Add(cache);
        }
        if (cache.CacheVersion < 0) throw new ExtensionPolicyUnavailableException("Invalid company extension policy version.");
        cache.CacheVersion = checked(cache.CacheVersion + 1);
        cache.UpdatedUtc = DateTime.UtcNow;
        db.AdExtensionOperationAudits.Add(new()
        {
            ActorId = identity.AuditActor, CompanyCode = global ? null : identity.Scope.CompanyCode,
            BranchScope = mutation.Branch, ExtensionId = installed.ExtensionId, PackageVersion = installed.PackageVersion,
            Action = action, Outcome = "SUCCESS", BeforeStateJson = Json(mutation.Before), AfterStateJson = Json(mutation.After)
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException) { throw new ExtensionConcurrencyException(); }
    }

    async Task<ExtensionAdminIdentity> DemandAsync(bool global, CancellationToken cancellationToken)
    {
        var identity = await guard.GetIdentityAsync(cancellationToken);
        if (identity is null || (global ? !identity.Access.CanApprovePackages : !identity.Access.CanManageCompany))
            throw new UnauthorizedAccessException("You are not authorized to administer this extension scope.");
        return identity;
    }

    static string Branch(ExtensionAdminIdentity identity, ExtensionPolicyScope scope) => scope switch
    {
        ExtensionPolicyScope.Company => "*",
        ExtensionPolicyScope.CurrentBranch when !string.IsNullOrWhiteSpace(identity.Scope.BranchCode)
            && identity.Scope.BranchCode != "*" => identity.Scope.BranchCode,
        _ => throw new UnauthorizedAccessException("A valid current branch is required.")
    };

    static void CheckVersion(byte[]? actual, string? expected)
    {
        if (actual is null && expected is null) return; // Create only; never an upsert over an existing row.
        byte[] token;
        try { token = Convert.FromBase64String(expected ?? ""); }
        catch (FormatException) { throw new ExtensionConcurrencyException(); }
        if (actual is null || token.Length != 8 || !CryptographicOperations.FixedTimeEquals(actual, token))
            throw new ExtensionConcurrencyException();
    }

    static async Task RequireRegisteredAsync(AppDbContext db, InstalledExtensionPackage installed, CancellationToken cancellationToken)
    {
        if (!await db.AdExtensionPackages.AnyAsync(x => x.ExtensionId == installed.ExtensionId
            && x.Version == installed.PackageVersion && x.HostContractVersion == installed.HostContractVersion, cancellationToken))
            throw new ExtensionAdministrationException("The deployment owner must register the installed package first.");
    }

    static async Task RequireApprovedAsync(AppDbContext db, InstalledExtensionPackage installed, CancellationToken cancellationToken)
    {
        if (!await db.AdExtensionPackages.AnyAsync(x => x.ExtensionId == installed.ExtensionId
            && x.Version == installed.PackageVersion && x.HostContractVersion == installed.HostContractVersion
            && x.PackageStatus == "APPROVED", cancellationToken))
            throw new ExtensionAdministrationException("The deployment owner must approve this package before it can be enabled.");
    }

    static string? Json(object? state)
    {
        if (state is null) return null;
        // Audit JSON is stored as data and never rendered as HTML. Preserve readable Unicode
        // so a valid 1,000-character setting cannot overflow the 4,000-character audit column.
        var json = JsonSerializer.Serialize(state, new JsonSerializerOptions
        { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        if (json.Length > 4000) throw new ExtensionAdministrationException("The extension audit payload is too large.");
        return json;
    }
}
