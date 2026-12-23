using System.Security.Claims;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;

namespace ErpWeb.Core.Reporting;

/// <summary>
/// Enforces live RBAC print authorization using the existing Role Menu Permission system
/// (ACCESS + PRINT, plus monetary VIEW_PRICE / VIEW_COST when applicable).
/// Never relies on appsettings.json toggles.
/// </summary>
public sealed class ReportAuthorizationService : IReportAuthorizationService
{
    private readonly ICurrentUserService _currentUser;
    private readonly ITenantScopeContext _tenantScope;
    private readonly IAuthSecurityStateValidator _securityState;
    private readonly IAccessRightService _accessRights;

    public ReportAuthorizationService(
        ICurrentUserService currentUser,
        ITenantScopeContext tenantScope,
        IAuthSecurityStateValidator securityState,
        IAccessRightService accessRights)
    {
        _currentUser = currentUser;
        _tenantScope = tenantScope;
        _securityState = securityState;
        _accessRights = accessRights;
    }

    public async Task<ReportAuthorizationResult> AuthorizePrintAsync(
        ClaimsPrincipal principal,
        ReportDescriptor descriptor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(descriptor);

        var actorResult = await AuthorizeActorCoreAsync(
            principal,
            _currentUser,
            _tenantScope,
            _securityState,
            _accessRights,
            "Authentication is required to print documents.",
            cancellationToken);

        if (!actorResult.Succeeded || actorResult.Actor is null)
        {
            return actorResult;
        }

        if (!await _accessRights.CanAccessAsync(descriptor.MenuCode, cancellationToken)
            || !await _accessRights.CanAsync(descriptor.MenuCode, PermissionCodes.Print, cancellationToken))
        {
            return ReportAuthorizationResult.Deny($"Print permission is required for {descriptor.DisplayName}.");
        }

        if (!string.IsNullOrWhiteSpace(descriptor.RequiredMonetaryPermission)
            && !await _accessRights.CanAsync(descriptor.MenuCode, descriptor.RequiredMonetaryPermission, cancellationToken))
        {
            return ReportAuthorizationResult.Deny($"Monetary visibility permission ({descriptor.RequiredMonetaryPermission}) is required to print {descriptor.DisplayName}.");
        }

        if (descriptor.RequiresCanViewPriceClaim
            && !_currentUser.CanViewPrice
            && !IsAdmin(_currentUser))
        {
            return ReportAuthorizationResult.Deny("Price visibility is required to print this document.");
        }

        return actorResult;
    }

    /// <summary>
    /// Shared internal live-actor check reused by both transaction printing and dynamic reports.
    /// Preserves principal/current-user matching, forced password reset guard, claim/scope matching,
    /// live DB security-state validation, and immediate permission cache refresh.
    /// </summary>
    internal static async Task<ReportAuthorizationResult> AuthorizeActorCoreAsync(
        ClaimsPrincipal? principal,
        ICurrentUserService currentUser,
        ITenantScopeContext tenantScope,
        IAuthSecurityStateValidator securityState,
        IAccessRightService accessRights,
        string unauthenticatedMessage,
        CancellationToken cancellationToken = default)
    {
        if (principal is null
            || principal.Identity?.IsAuthenticated != true
            || !currentUser.IsAuthenticated
            || currentUser.MustChangePassword
            || !int.TryParse(currentUser.SubjectUid, out var uid)
            || uid <= 0)
        {
            return ReportAuthorizationResult.Deny(unauthenticatedMessage);
        }

        var principalSub = principal.FindFirst(AppClaimTypes.Subject)?.Value;
        if (!string.Equals(principalSub, currentUser.SubjectUid, StringComparison.Ordinal))
        {
            return ReportAuthorizationResult.Deny("Authenticated user identity mismatch.");
        }

        var scope = tenantScope.TryBranchScope();
        if (scope?.BranchCode is null)
        {
            return ReportAuthorizationResult.Deny("Valid company and branch scope is required.");
        }

        var claimCompany = principal.FindFirst(AppClaimTypes.CompanyCode)?.Value?.Trim();
        var claimBranch = principal.FindFirst(AppClaimTypes.BranchCode)?.Value?.Trim();
        if (!string.Equals(claimCompany, scope.CompanyCode, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(claimBranch, scope.BranchCode, StringComparison.OrdinalIgnoreCase))
        {
            return ReportAuthorizationResult.Deny("Company or branch scope mismatch.");
        }

        if (!await securityState.IsValidAsync(principal, cancellationToken))
        {
            return ReportAuthorizationResult.Deny("Session is no longer valid. Please sign in again.");
        }

        // Refresh so revoked role permissions take effect immediately rather than waiting on circuit cache.
        await accessRights.RefreshPermissionsAsync(cancellationToken);

        return ReportAuthorizationResult.Allow(new ReportAuthorizedActor(
            uid,
            scope.UserId,
            scope.CompanyCode,
            scope.BranchCode));
    }

    internal static bool IsAdmin(ICurrentUserService currentUser) =>
        currentUser.IsInRole(AccessRightService.AdminRole)
        || currentUser.IsInRole(AccessRightService.SystemAdminRole)
        || string.Equals(currentUser.UserLevel, AccessRightService.AdminRole, StringComparison.OrdinalIgnoreCase)
        || string.Equals(currentUser.UserLevel, AccessRightService.SystemAdminRole, StringComparison.OrdinalIgnoreCase);

    internal static bool IsSystemAdmin(ClaimsPrincipal principal, ICurrentUserService currentUser)
    {
        var claimLevel = principal.FindFirst(AppClaimTypes.Level)?.Value?.Trim();
        var principalIsSysAdmin = principal.IsInRole(AccessRightService.SystemAdminRole)
            || string.Equals(claimLevel, AccessRightService.SystemAdminRole, StringComparison.OrdinalIgnoreCase);

        var currentIsSysAdmin = currentUser.IsInRole(AccessRightService.SystemAdminRole)
            || string.Equals(currentUser.UserLevel, AccessRightService.SystemAdminRole, StringComparison.OrdinalIgnoreCase);

        return principalIsSysAdmin && currentIsSysAdmin;
    }
}
