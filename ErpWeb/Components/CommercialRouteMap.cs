using ErpWeb.Extensions.Abstractions;
using ErpWeb.UI.Purchase.Transactions;
using ErpWeb.UI.Sales.Transactions;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.Components;

/// <summary>Central and finite route mapping. No arbitrary target URI, reflection routing or DB route string.</summary>
public static class CommercialRouteMap
{
    public static (string Menu, string Kind)? Match(Type pageType)
        => pageType == typeof(SaSoList) ? (ExtensionPageRoute.SalesOrderMenu, ExtensionPageRoute.ListScreenKind)
        : pageType == typeof(SaSo) ? (ExtensionPageRoute.SalesOrderMenu, ExtensionPageRoute.EntryScreenKind)
        : pageType == typeof(PoOrderList) ? (ExtensionPageRoute.PurchaseOrderMenu, ExtensionPageRoute.ListScreenKind)
        : pageType == typeof(PoOrder) ? (ExtensionPageRoute.PurchaseOrderMenu, ExtensionPageRoute.EntryScreenKind)
        : pageType == typeof(SaDoList) ? (ExtensionPageRoute.SalesDeliveryOrderMenu, ExtensionPageRoute.ListScreenKind)
        : pageType == typeof(SaDo) ? (ExtensionPageRoute.SalesDeliveryOrderMenu, ExtensionPageRoute.EntryScreenKind)
        : pageType == typeof(SaInvoiceList) ? (ExtensionPageRoute.SalesInvoiceMenu, ExtensionPageRoute.ListScreenKind)
        : pageType == typeof(SaInvoice) ? (ExtensionPageRoute.SalesInvoiceMenu, ExtensionPageRoute.EntryScreenKind)
        : pageType == typeof(PoInvoiceList) ? (ExtensionPageRoute.PurchaseInvoiceMenu, ExtensionPageRoute.ListScreenKind)
        : pageType == typeof(PoInvoice) ? (ExtensionPageRoute.PurchaseInvoiceMenu, ExtensionPageRoute.EntryScreenKind) : null;

    public static string? ToCustomUrl(CommercialRouteDecision decision, string appRelativeUrl)
    {
        if (decision.CustomPath is not { } target) return null;
        var canonical = ExtensionPageRoute.StandardPath(decision.MenuCode);
        var path = "/" + appRelativeUrl.TrimStart('/');
        if (!path.StartsWith(canonical, StringComparison.OrdinalIgnoreCase)) return null;
        var suffix = path[canonical.Length..];
        if (suffix.Length > 0 && suffix[0] is not ('/' or '?' or '#')) return null;
        return target + suffix;
    }

    public static (Type Type, IDictionary<string, object> Parameters)? StandardComponent(string menu, string kind,
        string? mode, string? documentNo, int? revision)
    {
        if (!ExtensionPageRoute.IsCommercialMenu(menu)) return null;
        if (menu == ExtensionPageRoute.SalesDeliveryOrderMenu)
        {
            if (kind == ExtensionPageRoute.ListScreenKind)
                return mode is null && documentNo is null && revision is null
                    ? (typeof(SaDoList), new Dictionary<string, object>()) : null;
            var doMode = mode?.ToLowerInvariant();
            if (kind != ExtensionPageRoute.EntryScreenKind || revision is not null || doMode is not ("new" or "edit" or "view")
                || (doMode == "new" ? documentNo is not null : string.IsNullOrWhiteSpace(documentNo))) return null;
            var doParameters = new Dictionary<string, object> { ["Mode"] = doMode };
            if (documentNo is not null) doParameters["DoNo"] = documentNo;
            return (typeof(SaDo), doParameters);
        }
        if (ExtensionPageRoute.IsInvoiceMenu(menu))
        {
            bool si = menu == ExtensionPageRoute.SalesInvoiceMenu;
            if (kind == ExtensionPageRoute.ListScreenKind)
                return mode is null && documentNo is null && revision is null
                    ? (si ? typeof(SaInvoiceList) : typeof(PoInvoiceList), new Dictionary<string, object>()) : null;
            var invoiceMode = mode?.ToLowerInvariant();
            if (kind != ExtensionPageRoute.EntryScreenKind || revision is not null || invoiceMode is not ("new" or "edit" or "view")
                || (invoiceMode == "new" ? documentNo is not null : string.IsNullOrWhiteSpace(documentNo))) return null;
            var invoiceParameters = new Dictionary<string, object> { ["Mode"] = invoiceMode };
            if (documentNo is not null) invoiceParameters[si ? "InvNo" : "DocNo"] = documentNo;
            return (si ? typeof(SaInvoice) : typeof(PoInvoice), invoiceParameters);
        }
        bool sales = menu == ExtensionPageRoute.SalesOrderMenu;
        if (kind == ExtensionPageRoute.ListScreenKind)
            return mode is null && documentNo is null && revision is null
                ? (sales ? typeof(SaSoList) : typeof(PoOrderList), new Dictionary<string, object>()) : null;
        if (kind != ExtensionPageRoute.EntryScreenKind || mode is null) return null;
        var normalized = mode.ToLowerInvariant();
        if (normalized is not ("new" or "edit" or "view" or "revise" or "copy") || (sales && normalized == "copy")
            || (normalized == "new" ? documentNo is not null : string.IsNullOrWhiteSpace(documentNo))
            || (revision is not null && (normalized != "view" || revision is < 1 or > short.MaxValue))) return null;
        var parameters = new Dictionary<string, object> { ["Mode"] = normalized };
        if (documentNo is not null) parameters[sales ? "SoNo" : "PoNo"] = documentNo;
        if (revision is not null) parameters[sales ? "CustRel" : "PoRelNo"] = revision.Value;
        return (sales ? typeof(SaSo) : typeof(PoOrder), parameters);
    }

    // Historical name retained; DO also has strict non-revisioned new/edit/view routes.
    public static bool IsValidStandardInvoiceRoute(Microsoft.AspNetCore.Components.RouteData route, string menu, string kind)
    {
        if (!ExtensionPageRoute.IsInvoiceMenu(menu) && menu != ExtensionPageRoute.SalesDeliveryOrderMenu) return true;
        route.RouteValues.TryGetValue("Mode", out var mode);
        route.RouteValues.TryGetValue(menu == ExtensionPageRoute.SalesInvoiceMenu ? "InvNo" : menu == ExtensionPageRoute.SalesDeliveryOrderMenu ? "DoNo" : "DocNo", out var number);
        return StandardComponent(menu, kind, mode as string, number as string, null) is { } mapped
            && mapped.Type == route.PageType;
    }
}
