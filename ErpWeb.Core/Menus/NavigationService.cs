using ErpWeb.Core.Purchase;
using ErpWeb.Core.Reporting;
using ErpWeb.Extensions.Abstractions;

namespace ErpWeb.Core.Menus;

public sealed class NavigationService : INavigationService
{
    private readonly IMenuService _menuService;
    private readonly IAccessRightService _accessRights;
    private readonly IPurchaseSourcingFeatureGuard? _purchaseSourcingGuard;
    private readonly IExtensionMenuEntitlement? _extensionEntitlement;
    private readonly ICommercialPageRouter? _commercialRouter;
    private readonly IDynamicReportFeatureGuard? _dynamicReportFeatureGuard;
    private readonly Microsoft.Extensions.Configuration.IConfiguration? _configuration;

    /// <summary>
    /// Menu codes rendered outside the tree (e.g. in a pinned utility area)
    /// and therefore excluded from <see cref="GetSidebarAsync"/>.
    /// </summary>
    private static readonly HashSet<string> PinnedCodes =
        new(StringComparer.OrdinalIgnoreCase) { MenuCodes.ChangePassword };

    public NavigationService(
        IMenuService menuService,
        IAccessRightService accessRights,
        IPurchaseSourcingFeatureGuard? purchaseSourcingGuard = null,
        IExtensionMenuEntitlement? extensionEntitlement = null,
        ICommercialPageRouter? commercialRouter = null,
        IDynamicReportFeatureGuard? dynamicReportFeatureGuard = null,
        Microsoft.Extensions.Configuration.IConfiguration? configuration = null)
    {
        _menuService = menuService;
        _accessRights = accessRights;
        _purchaseSourcingGuard = purchaseSourcingGuard;
        _extensionEntitlement = extensionEntitlement;
        _commercialRouter = commercialRouter;
        _dynamicReportFeatureGuard = dynamicReportFeatureGuard;
        _configuration = configuration;
    }

    public async Task<IReadOnlyList<MenuNavItem>> GetSidebarAsync(CancellationToken cancellationToken = default)
    {
        var tree = await _menuService.GetActiveTreeAsync(cancellationToken);
        var filtered = new List<MenuNavItem>();

        foreach (var node in tree)
        {
            if (PinnedCodes.Contains(node.Code))
            {
                continue;
            }

            var pruned = await FilterNodeAsync(node, cancellationToken);
            if (pruned is not null)
            {
                filtered.Add(pruned);
            }
        }

        return filtered;
    }

    private async Task<MenuNavItem?> FilterNodeAsync(MenuNavItem node, CancellationToken cancellationToken)
    {
        if (ExtensionPageRoute.IsExtensionMenu(node.Code))
        {
            // Standalone extension leaves do not inherit AlwaysVisible or admin bypass authority.
            if (node.Children.Count != 0 || _extensionEntitlement is null) return null;
            var route = await _extensionEntitlement.ResolveRouteAsync(node.Code, cancellationToken);
            return route is null ? null : node with { Route = route, Children = Array.Empty<MenuNavItem>() };
        }
        var isLeaf = node.Children.Count == 0;
        if (isLeaf)
        {
            if (string.Equals(node.Code, MenuCodes.ReportCentre, StringComparison.OrdinalIgnoreCase) &&
                (_configuration is null || !ReportLayoutPolicy.LayoutsEnabled(_configuration) ||
                 !await _accessRights.CanAsync(MenuCodes.ReportCentre, PermissionCodes.ReportView, cancellationToken))) return null;
            if (string.Equals(node.Code, MenuCodes.PurchaseSourcing, StringComparison.OrdinalIgnoreCase))
            {
                if (_purchaseSourcingGuard is null || !await _purchaseSourcingGuard.IsEnabledAsync(cancellationToken))
                {
                    return null;
                }
            }

            if (DynamicReportModules.IsDynamicReportMenu(node.Code))
            {
                if (_dynamicReportFeatureGuard is null || !_dynamicReportFeatureGuard.CanShowMenu(node.Code))
                {
                    return null;
                }
            }

            if (_commercialRouter is not null && ExtensionPageRoute.IsCommercialMenu(node.Code))
            {
                var decision = await _commercialRouter.ResolveAsync(node.Code, ExtensionPageRoute.ListScreenKind, cancellationToken);
                return decision.Status == CommercialRouteStatus.Denied ? null : node with
                {
                    Route = decision.CustomPath ?? node.Route, Children = Array.Empty<MenuNavItem>()
                };
            }

            if (node.AlwaysVisible || await _accessRights.CanAccessAsync(node.Code, cancellationToken))
            {
                return node with { Children = Array.Empty<MenuNavItem>() };
            }

            return null;
        }

        var childResults = new List<MenuNavItem>();
        foreach (var child in node.Children)
        {
            var prunedChild = await FilterNodeAsync(child, cancellationToken);
            if (prunedChild is not null)
            {
                childResults.Add(prunedChild);
            }
        }

        // Group: visible only when at least one descendant remains
        if (childResults.Count == 0)
        {
            return null;
        }

        return node with { Children = childResults };
    }
}
