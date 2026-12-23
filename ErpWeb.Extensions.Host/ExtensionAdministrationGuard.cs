using System.Collections.Immutable;
using System.Security.Claims;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;

namespace ErpWeb.Extensions.Host;

public sealed record ExtensionAdministrator(int SubjectUid, string CompanyCode);
public sealed class ExtensionAdministrationOptions
{
    public ExtensionAdministrator[] DeploymentOwners { get; set; } = [];
    public ExtensionAdministrator[] CompanyAdministrators { get; set; } = [];
}

/// <summary>Immutable deployment grants; ordinary role/menu administrators cannot grant these rights.</summary>
public sealed class ExtensionAdministrationGrants
{
    public ImmutableArray<ExtensionAdministrator> DeploymentOwners { get; }
    public ImmutableArray<ExtensionAdministrator> CompanyAdministrators { get; }

    public ExtensionAdministrationGrants(ExtensionAdministrationOptions options)
    {
        DeploymentOwners = Validate(options.DeploymentOwners);
        CompanyAdministrators = Validate(options.CompanyAdministrators);
    }

    static ImmutableArray<ExtensionAdministrator> Validate(ExtensionAdministrator[]? grants)
    {
        if (grants is null || grants.Length > 100 || grants.Any(x => x is null || x.SubjectUid <= 0
            || string.IsNullOrWhiteSpace(x.CompanyCode) || x.CompanyCode.Length > 5
            || x.CompanyCode != x.CompanyCode.Trim() || x.CompanyCode == "*"))
            throw new InvalidOperationException("Invalid deployment-controlled extension administrator grants.");
        if (grants.Select(x => (x.SubjectUid, x.CompanyCode.ToUpperInvariant())).Distinct().Count() != grants.Length)
            throw new InvalidOperationException("Duplicate extension administrator grants.");
        return grants.ToImmutableArray();
    }
}

public sealed record ExtensionAdminIdentity(TenantScope Scope, string Subject, ExtensionAdminAccess Access)
{
    public string AuditActor => $"{Scope.CompanyCode}/{Subject}/{Scope.UserId}";
}
public interface IExtensionAdministrationGuard
{
    Task<ExtensionAdminIdentity?> GetIdentityAsync(CancellationToken cancellationToken = default);
}

public sealed class ExtensionAdministrationGuard(ITenantScopeContext tenant, ICurrentUserService currentUser,
    AuthenticationStateProvider authentication, IHttpContextAccessor http, IAuthSecurityStateValidator security,
    ExtensionAdministrationGrants grants) : IExtensionAdministrationGuard
{
    public async Task<ExtensionAdminIdentity?> GetIdentityAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!currentUser.IsAuthenticated || currentUser.MustChangePassword) return null;
        var scope = tenant.TryBranchScope();
        if (scope is null || scope.CompanyCode == "*" || scope.BranchCode == "*") return null;
        if (!int.TryParse(currentUser.SubjectUid, out var uid) || uid <= 0) return null;
        bool Match(ExtensionAdministrator x) => x.SubjectUid == uid
            && string.Equals(x.CompanyCode, scope.CompanyCode, StringComparison.OrdinalIgnoreCase);
        var owner = grants.DeploymentOwners.Any(Match);
        var companyAdmin = owner || grants.CompanyAdministrators.Any(Match);
        if (!companyAdmin) return null; // No role bypass and no database read for ungranted callers.

        ClaimsPrincipal? principal;
        try { principal = (await authentication.GetAuthenticationStateAsync()).User; }
        catch (InvalidOperationException) { principal = http.HttpContext?.User; } // Pure HTTP scope only.
        if (principal?.Identity?.IsAuthenticated != true
            || principal.FindFirst(AppClaimTypes.Subject)?.Value != currentUser.SubjectUid
            || !string.Equals(principal.FindFirst(AppClaimTypes.CompanyCode)?.Value?.Trim(), scope.CompanyCode, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(principal.FindFirst(AppClaimTypes.BranchCode)?.Value?.Trim(), scope.BranchCode, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(principal.FindFirst(AppClaimTypes.UserId)?.Value?.Trim(), scope.UserId, StringComparison.OrdinalIgnoreCase)
            || !await security.IsValidAsync(principal, cancellationToken)) return null;
        return new(scope, uid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            new(companyAdmin, owner, scope.CompanyCode, scope.BranchCode));
    }
}
