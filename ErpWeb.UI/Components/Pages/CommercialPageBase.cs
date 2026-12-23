using ErpWeb.Extensions.Abstractions;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Components.Pages;

/// <summary>Host-created, route-specific authority. Not an action permission or a reusable tenant grant.</summary>
public sealed class CommercialPageAccess(ICommercialPageRouter router, CommercialRouteDecision initial) : IDisposable
{
    private volatile bool disposed;
    public CommercialRouteDecision Initial { get; } = initial;
    public bool IsRevoked => disposed;
    public async Task<bool> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (disposed || Initial.Status == CommercialRouteStatus.Denied) return false;
        var current = await router.ResolveAsync(Initial.MenuCode, Initial.ScreenKind, cancellationToken);
        if (current != Initial) disposed = true;
        return !disposed;
    }
    // Shared lookup widgets already guard before their read. Invoice and DO continuations additionally
    // revalidate after that read before presenting response data, without changing other hosts.
    public Task<bool> CheckInvoiceContinuationAsync(CancellationToken cancellationToken = default) =>
        (ExtensionPageRoute.IsInvoiceMenu(Initial.MenuCode) || Initial.MenuCode == ExtensionPageRoute.SalesDeliveryOrderMenu) ? CheckAsync(cancellationToken) : Task.FromResult(true);
    public void Dispose() => disposed = true;
}

/// <summary>Shared presentation guard for explicitly mapped commercial UI pages.</summary>
public abstract class CommercialPageBase : PageBase
{
    [CascadingParameter] public CommercialPageAccess? CommercialAccess { get; set; }
    private bool _accessDenied;
    protected bool CommercialAccessDenied => _accessDenied || CommercialAccess?.IsRevoked == true;
    // Call before the first data read and each data/action callback, including grid provider callbacks.
    protected async Task<bool> CheckCommercialPageAsync(CancellationToken cancellationToken = default)
    {
        if (_accessDenied) return false;
        if (CommercialAccess is not null && await CommercialAccess.CheckAsync(cancellationToken)) return true;
        _accessDenied = true;
        await InvokeAsync(StateHasChanged);
        return false;
    }

    protected Task<bool> CheckInvoicePageAsync(string menu, string kind, CancellationToken cancellationToken = default) =>
        CheckMappedPageAsync(menu, kind, cancellationToken);

    protected async Task<bool> CheckMappedPageAsync(string menu, string kind, CancellationToken cancellationToken = default)
    {
        if (_accessDenied) return false;
        if (CommercialAccess?.Initial is { } initial && initial.MenuCode == menu && initial.ScreenKind == kind)
            return await CheckCommercialPageAsync(cancellationToken);
        _accessDenied = true;
        await InvokeAsync(StateHasChanged);
        return false;
    }
}
