using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace ReportingSpike;

// Synthetic in-process revocation check, not a substitute for ERP's authorization infrastructure.
internal sealed class SpikeAuthStateProvider(ILoggerFactory loggerFactory, SpikeSessions sessions)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromSeconds(2);

    protected override Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState, CancellationToken cancellationToken) =>
        Task.FromResult(sessions.CanRender(authenticationState.User));
}
