using System.Security.Claims;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Host;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Moq;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionAdministrationGuardTests
{
    readonly Mock<ICurrentUserService> user = new();
    readonly Mock<ITenantScopeContext> tenant = new();
    readonly Mock<IAuthSecurityStateValidator> security = new();
    readonly Mock<AuthenticationStateProvider> authentication = new();
    readonly TenantScope scope = new() { CompanyCode = "COMPA", BranchCode = "MAIN", UserId = "OWNER" };

    public ExtensionAdministrationGuardTests()
    {
        user.SetupGet(x => x.IsAuthenticated).Returns(true);
        user.SetupGet(x => x.SubjectUid).Returns("7");
        user.Setup(x => x.IsInRole(It.IsAny<string>())).Returns(true); // Even ADMIN grants nothing here.
        tenant.Setup(x => x.TryBranchScope()).Returns(scope);
        authentication.Setup(x => x.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(Principal()));
        security.Setup(x => x.IsValidAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
    }

    static ClaimsPrincipal Principal(string subject = "7", string company = "COMPA") => new(new ClaimsIdentity(
        [new(AppClaimTypes.Subject, subject), new(AppClaimTypes.CompanyCode, company),
         new(AppClaimTypes.BranchCode, "MAIN"), new(AppClaimTypes.UserId, "OWNER")], "test"));

    ExtensionAdministrationGuard Guard(ExtensionAdministrationOptions options) => new(tenant.Object, user.Object,
        authentication.Object, new HttpContextAccessor(), security.Object, new(options));

    [Fact]
    public async Task Ordinary_admin_cannot_read_or_mutate_extension_administration_without_deployment_grant()
    {
        Assert.Null(await Guard(new()).GetIdentityAsync());
        security.VerifyNoOtherCalls(); authentication.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Company_grant_cannot_approve_global_packages()
    {
        var identity = await Guard(new() { CompanyAdministrators = [new(7, "COMPA")] }).GetIdentityAsync();
        Assert.NotNull(identity); Assert.True(identity.Access.CanManageCompany); Assert.False(identity.Access.CanApprovePackages);
    }

    [Fact]
    public async Task Owner_grant_is_bound_to_subject_and_company_and_revalidated_on_every_call()
    {
        var guard = Guard(new() { DeploymentOwners = [new(7, "COMPA")] });
        Assert.True((await guard.GetIdentityAsync())!.Access.CanApprovePackages);
        security.Setup(x => x.IsValidAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        Assert.Null(await guard.GetIdentityAsync());
        security.Verify(x => x.IsValidAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData("8", "COMPA")][InlineData("7", "COMPB")]
    public async Task Stale_or_different_principal_cannot_reuse_a_grant(string subject, string company)
    {
        authentication.Setup(x => x.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(Principal(subject, company)));
        Assert.Null(await Guard(new() { DeploymentOwners = [new(7, "COMPA")] }).GetIdentityAsync());
    }

    [Fact]
    public async Task Forced_password_change_and_missing_branch_are_denied_before_metadata_queries()
    {
        var guard = Guard(new() { DeploymentOwners = [new(7, "COMPA")] });
        user.SetupGet(x => x.MustChangePassword).Returns(true);
        Assert.Null(await guard.GetIdentityAsync());
        user.SetupGet(x => x.MustChangePassword).Returns(false);
        tenant.Setup(x => x.TryBranchScope()).Returns((TenantScope?)null);
        Assert.Null(await guard.GetIdentityAsync()); security.VerifyNoOtherCalls();
    }

    [Fact]
    public void Deployment_grants_reject_wildcards_duplicate_subjects_and_invalid_company_codes()
    {
        Assert.Throws<InvalidOperationException>(() => new ExtensionAdministrationGrants(new() { DeploymentOwners = [new(1, "*")] }));
        Assert.Throws<InvalidOperationException>(() => new ExtensionAdministrationGrants(new() { DeploymentOwners = [new(1, "TOOLONG")] }));
        Assert.Throws<InvalidOperationException>(() => new ExtensionAdministrationGrants(new() { DeploymentOwners = [new(1, "COMPA"), new(1, "compa")] }));
    }

    [Fact]
    public async Task Security_database_outage_does_not_authorize_a_configured_owner()
    {
        security.Setup(x => x.IsValidAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("Fixture outage"));
        await Assert.ThrowsAsync<IOException>(() => Guard(new() { DeploymentOwners = [new(7, "COMPA")] }).GetIdentityAsync());
    }
}
