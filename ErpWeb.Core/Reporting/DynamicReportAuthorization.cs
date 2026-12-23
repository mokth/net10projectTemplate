using System.Security.Claims;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ErpWeb.Core.Reporting;

public sealed class DynamicReportAuthorization : IDynamicReportAuthorization
{
    private readonly IDynamicReportFeatureGuard _featureGuard;
    private readonly ICurrentUserService _currentUser;
    private readonly ITenantScopeContext _tenantScope;
    private readonly IAuthSecurityStateValidator _securityState;
    private readonly IAccessRightService _accessRights;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IServiceProvider _services;

    public DynamicReportAuthorization(
        IDynamicReportFeatureGuard featureGuard,
        ICurrentUserService currentUser,
        ITenantScopeContext tenantScope,
        IAuthSecurityStateValidator securityState,
        IAccessRightService accessRights,
        IDbContextFactory<AppDbContext> dbFactory,
        IServiceProvider services)
    {
        _featureGuard = featureGuard;
        _currentUser = currentUser;
        _tenantScope = tenantScope;
        _securityState = securityState;
        _accessRights = accessRights;
        _dbFactory = dbFactory;
        _services = services;
    }

    public async Task<ReportAuthorizationResult> AuthorizeSetupAsync(
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        if (!_featureGuard.IsEnabled)
        {
            return ReportAuthorizationResult.Deny("Dynamic reporting is currently disabled.");
        }

        var resolvedPrincipal = await ResolvePrincipalAsync(principal);
        var actorResult = await ReportAuthorizationService.AuthorizeActorCoreAsync(
            resolvedPrincipal,
            _currentUser,
            _tenantScope,
            _securityState,
            _accessRights,
            "Authentication is required to administer dynamic reports.",
            cancellationToken);

        if (!actorResult.Succeeded || actorResult.Actor is null)
        {
            return actorResult;
        }

        if (resolvedPrincipal is null || !ReportAuthorizationService.IsSystemAdmin(resolvedPrincipal, _currentUser))
        {
            return ReportAuthorizationResult.Deny("SYSTEM_ADMIN authority is required to configure dynamic reports.");
        }

        return actorResult;
    }

    public async Task<ReportAuthorizationResult> AuthorizeModuleReaderAsync(
        string moduleOrRoute,
        bool requirePrint,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        if (!_featureGuard.IsEnabled)
        {
            return ReportAuthorizationResult.Deny("Dynamic reporting is currently disabled.");
        }

        if (!DynamicReportModules.TryResolve(moduleOrRoute, out var moduleInfo))
        {
            return ReportAuthorizationResult.Deny("Unknown dynamic report module.");
        }

        var resolvedPrincipal = await ResolvePrincipalAsync(principal);
        var actorResult = await ReportAuthorizationService.AuthorizeActorCoreAsync(
            resolvedPrincipal,
            _currentUser,
            _tenantScope,
            _securityState,
            _accessRights,
            "Authentication is required to access dynamic reports.",
            cancellationToken);

        if (!actorResult.Succeeded || actorResult.Actor is null)
        {
            return actorResult;
        }

        if (!await _accessRights.CanAccessAsync(moduleInfo.ReaderMenuCode, cancellationToken))
        {
            return ReportAuthorizationResult.Deny($"Access permission is required for {moduleInfo.DisplayName} Dynamic Reports.");
        }

        if (requirePrint && !await _accessRights.CanAsync(moduleInfo.ReaderMenuCode, PermissionCodes.Print, cancellationToken))
        {
            return ReportAuthorizationResult.Deny($"Print permission is required for {moduleInfo.DisplayName} Dynamic Reports.");
        }

        return actorResult;
    }

    public async Task<ReportAuthorizationResult> AuthorizeReportAsync(
        string moduleOrRoute,
        DynamicReportPolicy policy,
        bool requirePrint,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);

        var readerResult = await AuthorizeModuleReaderAsync(moduleOrRoute, requirePrint, principal, cancellationToken);
        if (!readerResult.Succeeded || readerResult.Actor is null)
        {
            return readerResult;
        }

        if (policy.SourceGrants.Count == 0)
        {
            return ReportAuthorizationResult.Deny("Report has no approved source permissions.");
        }

        var catalogueErrors = await ValidateSourceGrantsCatalogueAsync(policy, cancellationToken);
        if (catalogueErrors.Count > 0)
        {
            return ReportAuthorizationResult.Deny("Report source permission policy is no longer valid in the live menu catalogue.");
        }

        foreach (var grant in policy.SourceGrants)
        {
            if (!await _accessRights.CanAccessAsync(grant.MenuCode, cancellationToken))
            {
                return ReportAuthorizationResult.Deny("You do not have permission to view this report.");
            }

            foreach (var action in grant.Actions)
            {
                if (!await _accessRights.CanAsync(grant.MenuCode, action, cancellationToken))
                {
                    return ReportAuthorizationResult.Deny("You do not have permission to view sensitive fields in this report.");
                }
            }

            if (grant.RequiresPriceClaim
                && !_currentUser.CanViewPrice
                && !ReportAuthorizationService.IsAdmin(_currentUser))
            {
                return ReportAuthorizationResult.Deny("Price visibility is required to view this report.");
            }
        }

        return readerResult;
    }

    public async Task<IReadOnlyList<string>> ValidateSourceGrantsCatalogueAsync(
        DynamicReportPolicy policy,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();
        if (policy.SourceGrants.Count == 0)
        {
            errors.Add("At least one active source leaf menu must be configured in sourceGrants.");
            return errors;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var activeMenus = await db.Menus
            .AsNoTracking()
            .Where(m => m.IsActive)
            .Select(m => new { m.MenuId, m.MenuCode, m.ParentMenuId, m.Route })
            .ToListAsync(cancellationToken);

        var parentIds = activeMenus
            .Where(m => m.ParentMenuId.HasValue)
            .Select(m => m.ParentMenuId!.Value)
            .ToHashSet();

        var menuByCode = activeMenus.ToDictionary(m => m.MenuCode, StringComparer.OrdinalIgnoreCase);

        var neededMenuIds = new HashSet<int>();
        foreach (var grant in policy.SourceGrants)
        {
            if (DynamicReportModules.IsDynamicReportMenu(grant.MenuCode))
            {
                errors.Add($"Source menu '{grant.MenuCode}' cannot be a dynamic report menu itself.");
                continue;
            }

            if (!menuByCode.TryGetValue(grant.MenuCode, out var menu))
            {
                errors.Add($"Source menu '{grant.MenuCode}' does not exist or is inactive.");
                continue;
            }

            if (parentIds.Contains(menu.MenuId) || string.IsNullOrWhiteSpace(menu.Route))
            {
                errors.Add($"Source menu '{grant.MenuCode}' must be an active leaf menu with a route.");
                continue;
            }

            neededMenuIds.Add(menu.MenuId);
        }

        if (neededMenuIds.Count == 0)
        {
            return errors;
        }

        var applicablePairs = await (
            from mp in db.MenuPermissions.AsNoTracking()
            join perm in db.Permissions.AsNoTracking() on mp.PermissionId equals perm.PermissionId
            where neededMenuIds.Contains(mp.MenuId) && mp.IsActive && perm.IsActive
            select new { mp.MenuId, perm.PermissionCode }
        ).ToListAsync(cancellationToken);

        var applicableSet = applicablePairs
            .Select(x => (x.MenuId, x.PermissionCode.ToUpperInvariant()))
            .ToHashSet();

        foreach (var grant in policy.SourceGrants)
        {
            if (!menuByCode.TryGetValue(grant.MenuCode, out var menu) || !neededMenuIds.Contains(menu.MenuId))
            {
                continue;
            }

            if (!applicableSet.Contains((menu.MenuId, PermissionCodes.Access)))
            {
                errors.Add($"Active ACCESS permission applicability is missing for source menu '{grant.MenuCode}'.");
            }

            foreach (var action in grant.Actions)
            {
                if (!applicableSet.Contains((menu.MenuId, action.ToUpperInvariant())))
                {
                    errors.Add($"Permission '{action}' is not applicable to source menu '{grant.MenuCode}' in MenuPermission.");
                }
            }
        }

        return errors;
    }

    public async Task<bool> CanPrintModuleAsync(
        string moduleOrRoute,
        ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default)
    {
        var result = await AuthorizeModuleReaderAsync(moduleOrRoute, requirePrint: true, principal, cancellationToken);
        return result.Succeeded;
    }

    private async Task<ClaimsPrincipal?> ResolvePrincipalAsync(ClaimsPrincipal? explicitPrincipal)
    {
        if (explicitPrincipal is not null)
        {
            return explicitPrincipal;
        }

        // In Interactive Server circuits, AuthenticationStateProvider is authoritative.
        var authStateProvider = _services.GetService<AuthenticationStateProvider>();
        if (authStateProvider is not null)
        {
            try
            {
                var state = await authStateProvider.GetAuthenticationStateAsync();
                return state.User;
            }
            catch (InvalidOperationException)
            {
                // Pure HTTP scope where the Blazor AuthenticationStateProvider is uninitialized.
            }
        }

        return _services.GetService<IHttpContextAccessor>()?.HttpContext?.User;
    }
}
