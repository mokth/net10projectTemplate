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

public interface IExtensionPageEntitlement
{
    // Null indicates deny; no component type is passed to the renderer until every check succeeds.
    Task<Type?> ResolveAsync(string extensionId, string pageId, CancellationToken cancellationToken = default);
}

public sealed class ExtensionPageEntitlement(ExtensionPageCatalogue catalogue, ICurrentUserService user,
    ITenantScopeContext tenant, AuthenticationStateProvider authentication, IHttpContextAccessor http,
    IAuthorizationService authorization, IAuthSecurityStateValidator security, IExtensionPolicyReader policy,
    IExtensionPolicyStore versions, IDbContextFactory<AppDbContext> factory, IAccessRightService access,
    ILogger<ExtensionPageEntitlement> logger) : IExtensionPageEntitlement, IExtensionMenuEntitlement
{
    public async Task<string?> ResolveRouteAsync(string menuCode, CancellationToken cancellationToken = default)
    {
        var page = catalogue.FindMenu(menuCode);
        return page is not null && await ResolveAsync(page.Package.ExtensionId, page.Definition.PageId, cancellationToken) is not null
            ? ExtensionPageRoute.For(page.Package.ExtensionId, page.Definition.PageId) : null;
    }

    public async Task<Type?> ResolveAsync(string extensionId, string pageId, CancellationToken cancellationToken = default)
    {
        var page = catalogue.Find(extensionId, pageId);
        if (page is null || page.Definition.ScreenKind != ExtensionPageRoute.StandaloneScreenKind || !user.IsAuthenticated || user.MustChangePassword || !int.TryParse(user.SubjectUid, out var uid) || uid <= 0) return null;
        try
        {
            var scope = tenant.TryBranchScope();
            if (scope is null || scope.BranchCode is null || scope.CompanyCode == "*" || scope.BranchCode == "*") return null;
            System.Security.Claims.ClaimsPrincipal? principal;
            try { principal = (await authentication.GetAuthenticationStateAsync()).User; }
            catch (InvalidOperationException) { principal = http.HttpContext?.User; }
            if (principal?.Identity?.IsAuthenticated != true || principal.FindFirst(AppClaimTypes.Subject)?.Value != user.SubjectUid
                || !Same(principal.FindFirst(AppClaimTypes.CompanyCode)?.Value, scope.CompanyCode)
                || !Same(principal.FindFirst(AppClaimTypes.BranchCode)?.Value, scope.BranchCode)
                || !Same(principal.FindFirst(AppClaimTypes.UserId)?.Value, scope.UserId)
                || !(await authorization.AuthorizeAsync(principal, ErpAuthPolicies.ErpAccess)).Succeeded
                || !await security.IsValidAsync(principal, cancellationToken)) return null;

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var snapshot = await policy.ReadAsync(cancellationToken);
                if (!Same(snapshot.CompanyCode, scope.CompanyCode) || !Same(snapshot.BranchCode, scope.BranchCode)
                    || !snapshot.Packages.Any(x => x.IsEnabled && x.Installed.ExtensionId == extensionId
                        && x.Installed.PackageVersion == page.Package.PackageVersion)) return null;
                await using var db = await factory.CreateDbContextAsync(cancellationToken);
                var bindings = await db.AdCompanyPageBindings.AsNoTracking().Where(x => x.CompanyCode == scope.CompanyCode
                    && (x.BranchScope == "*" || x.BranchScope == scope.BranchCode)
                    && x.LogicalMenuCode == page.Definition.MenuCode && x.ScreenKind == ExtensionPageRoute.StandaloneScreenKind).ToListAsync(cancellationToken);
                var binding = bindings.SingleOrDefault(x => x.BranchScope != "*") ?? bindings.SingleOrDefault(x => x.BranchScope == "*");
                if (binding is null || !binding.IsEnabled || binding.ExtensionId != extensionId || binding.PageId != pageId
                    || binding.BehaviorVersion != page.Definition.BehaviorVersion) return null;
                var owned = await (from ownership in db.AdExtensionMenuOwnerships.AsNoTracking()
                    join menu in db.Menus.AsNoTracking() on ownership.MenuId equals menu.MenuId
                    where menu.IsActive && menu.MenuCode == page.Definition.MenuCode && ownership.ExtensionId == extensionId
                        && ownership.Version == page.Package.PackageVersion && ownership.SourceDefinitionId == pageId
                        && menu.Route == ExtensionPageRoute.For(extensionId, pageId)
                    select menu.MenuId).AnyAsync(cancellationToken);
                if (!owned) return null;
                // Existing RBAC caches are circuit-scoped; refresh explicitly for every protected page decision.
                await access.RefreshPermissionsAsync(cancellationToken);
                if (!await access.CanAccessAsync(page.Definition.MenuCode, cancellationToken)) return null;
                var after = await versions.VersionsAsync(scope.CompanyCode, cancellationToken);
                if (after.Global == snapshot.GlobalVersion && after.Company == snapshot.CompanyVersion)
                {
                    var current = tenant.TryBranchScope();
                    if (!user.IsAuthenticated || user.MustChangePassword || current is null || !Same(current.CompanyCode, scope.CompanyCode)
                        || !Same(current.BranchCode, scope.BranchCode) || !Same(current.UserId, scope.UserId)) return null;
                    return page.Component;
                }
            }
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Extension page entitlement denied for {ExtensionId}/{PageId}", extensionId, pageId);
            return null; // Metadata outage, schema absence or inconsistency cannot grant access.
        }
    }
    static bool Same(string? left, string? right) => !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right, StringComparison.OrdinalIgnoreCase);
}
