using ErpWeb.Core.Authentication;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Extensions.Host;

/// <summary>Presentation routing only. Never grants a transaction/action permission.</summary>
public sealed class CommercialPageRouter(ExtensionPageCatalogue catalogue, ICurrentUserService user,
    ITenantScopeContext tenant, AuthenticationStateProvider authentication, IHttpContextAccessor http,
    IAuthorizationService authorization, IAuthSecurityStateValidator security, IExtensionPolicyReader policy,
    IExtensionPolicyStore versions, IDbContextFactory<AppDbContext> factory, IAccessRightService access,
    ILogger<CommercialPageRouter> logger) : ICommercialPageRouter
{
    public async Task<CommercialRouteDecision> ResolveAsync(string menuCode, string screenKind, CancellationToken cancellationToken = default)
    {
        var denied = new CommercialRouteDecision(CommercialRouteStatus.Denied, menuCode, screenKind);
        if (!ExtensionPageRoute.IsCommercialMenu(menuCode) || !ExtensionPageRoute.IsCommercialScreen(screenKind)
            || !user.IsAuthenticated || user.MustChangePassword || !int.TryParse(user.SubjectUid, out var uid) || uid <= 0) return denied;
        try
        {
            var scope = tenant.TryBranchScope();
            if (scope?.BranchCode is null || scope.CompanyCode == "*" || scope.BranchCode == "*") return denied;
            var subject = user.SubjectUid;
            System.Security.Claims.ClaimsPrincipal? principal;
            try { principal = (await authentication.GetAuthenticationStateAsync()).User; }
            catch (InvalidOperationException) { principal = http.HttpContext?.User; }
            if (principal?.Identity?.IsAuthenticated != true || principal.FindFirst(AppClaimTypes.Subject)?.Value != subject
                || !Same(principal.FindFirst(AppClaimTypes.CompanyCode)?.Value, scope.CompanyCode)
                || !Same(principal.FindFirst(AppClaimTypes.BranchCode)?.Value, scope.BranchCode)
                || !Same(principal.FindFirst(AppClaimTypes.UserId)?.Value, scope.UserId)
                || !(await authorization.AuthorizeAsync(principal, ErpAuthPolicies.ErpAccess)).Succeeded
                || !await security.IsValidAsync(principal, cancellationToken)) return denied;
            bool Current()
            {
                var current = tenant.TryBranchScope();
                return user.IsAuthenticated && !user.MustChangePassword && user.SubjectUid == subject && current is not null
                    && Same(current.CompanyCode, scope.CompanyCode) && Same(current.BranchCode, scope.BranchCode) && Same(current.UserId, scope.UserId);
            }
            var standard = new CommercialRouteDecision(CommercialRouteStatus.Standard, menuCode, screenKind,
                CompanyCode: scope.CompanyCode, BranchCode: scope.BranchCode, SubjectUid: subject);
            // A standard install must not require the extension tables. Their verified absence cannot
            // coexist with bindings. Hidden/inaccessible metadata is NOT proof of absence.
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await access.RefreshPermissionsAsync(cancellationToken);
            if (!await access.CanAccessAsync(menuCode, cancellationToken) || !Current()) return denied;
            if (!await PageSchemaExistsAsync(db, cancellationToken))
                return catalogue.Pages.Any(x => ExtensionPageRoute.IsCommercialScreen(x.Definition.ScreenKind)) ? denied : standard;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var before = await versions.VersionsAsync(scope.CompanyCode, cancellationToken);
                var rows = await db.AdCompanyPageBindings.AsNoTracking().Where(x => x.CompanyCode == scope.CompanyCode
                    && (x.BranchScope == "*" || x.BranchScope == scope.BranchCode)
                    && x.LogicalMenuCode == menuCode && x.ScreenKind == screenKind).ToListAsync(cancellationToken);
                var binding = rows.SingleOrDefault(x => x.BranchScope != "*") ?? rows.SingleOrDefault(x => x.BranchScope == "*");
                var decision = standard;
                if (binding is { IsEnabled: true })
                {
                    // Every enabled commercial binding is mandatory. Never silently fall back if its release is broken.
                    var page = catalogue.Find(binding.ExtensionId, binding.PageId);
                    if (page is null || page.Definition.MenuCode != menuCode || page.Definition.ScreenKind != screenKind
                        || page.Definition.BehaviorVersion != binding.BehaviorVersion) decision = denied;
                    else
                    {
                        var snapshot = await policy.ReadAsync(cancellationToken);
                        if (!Same(snapshot.CompanyCode, scope.CompanyCode) || !Same(snapshot.BranchCode, scope.BranchCode)
                            || !snapshot.Packages.Any(x => x.IsEnabled && x.Installed.ExtensionId == binding.ExtensionId
                                && x.Installed.PackageVersion == page.Package.PackageVersion)
                            || !await db.Menus.AsNoTracking().AnyAsync(x => x.MenuCode == menuCode && x.IsActive
                                && x.Route == ExtensionPageRoute.StandardPath(menuCode), cancellationToken))
                            decision = denied;
                        else decision = standard with { Status = CommercialRouteStatus.Custom, ExtensionId = binding.ExtensionId,
                            PageId = binding.PageId, BehaviorVersion = binding.BehaviorVersion, PackageVersion = page.Package.PackageVersion };
                    }
                }
                var after = await versions.VersionsAsync(scope.CompanyCode, cancellationToken);
                if (before == after && Current()) return decision;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { logger.LogWarning(ex, "Commercial page routing denied for {MenuCode}/{ScreenKind}", menuCode, screenKind); }
        return denied;
    }

    static bool Same(string? left, string? right) => !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right, StringComparison.OrdinalIgnoreCase);
    static async Task<bool> PageSchemaExistsAsync(AppDbContext db, CancellationToken token)
    {
        await db.Database.OpenConnectionAsync(token);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = db.Database.IsSqlServer() ? """
            SELECT CASE WHEN OBJECT_ID(N'dbo.AdCompanyPageBinding',N'U') IS NOT NULL THEN 1
              WHEN HAS_PERMS_BY_NAME(DB_NAME(),N'DATABASE',N'VIEW DEFINITION')=1
                OR HAS_PERMS_BY_NAME(N'dbo',N'SCHEMA',N'VIEW DEFINITION')=1 THEN 0 ELSE -1 END;
            """ : db.Database.ProviderName?.Contains("Sqlite", StringComparison.Ordinal) == true
            ? "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='AdCompanyPageBinding';"
            : throw new ExtensionPolicyUnavailableException("Unsupported page metadata provider.");
        command.CommandTimeout = 15;
        var result = Convert.ToInt32(await command.ExecuteScalarAsync(token));
        if (result < 0) throw new ExtensionPolicyUnavailableException("Page metadata visibility is insufficient.");
        return result != 0;
    }
}
