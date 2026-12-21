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

        if (principal.Identity?.IsAuthenticated != true
            || !_currentUser.IsAuthenticated
            || _currentUser.MustChangePassword
            || !int.TryParse(_currentUser.SubjectUid, out var uid)
            || uid <= 0)
        {
            return ReportAuthorizationResult.Deny("Authentication is required to print documents.");
        }

        var principalSub = principal.FindFirst(AppClaimTypes.Subject)?.Value;
        if (!string.Equals(principalSub, _currentUser.SubjectUid, StringComparison.Ordinal))
        {
            return ReportAuthorizationResult.Deny("Authenticated user identity mismatch.");
        }

        var scope = _tenantScope.TryBranchScope();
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

        if (!await _securityState.IsValidAsync(principal, cancellationToken))
        {
            return ReportAuthorizationResult.Deny("Session is no longer valid. Please sign in again.");
        }

        // Refresh so revoked role permissions take effect immediately rather than waiting on circuit cache.
        await _accessRights.RefreshPermissionsAsync(cancellationToken);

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
            && !IsAdmin())
        {
            return ReportAuthorizationResult.Deny("Price visibility is required to print this document.");
        }

        return ReportAuthorizationResult.Allow(new ReportAuthorizedActor(
            uid,
            scope.UserId,
            scope.CompanyCode,
            scope.BranchCode));
    }

    private bool IsAdmin() =>
        _currentUser.IsInRole(AccessRightService.AdminRole)
        || _currentUser.IsInRole(AccessRightService.SystemAdminRole);
}
