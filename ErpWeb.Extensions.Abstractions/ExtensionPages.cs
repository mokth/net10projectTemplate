using System.Collections.Immutable;

namespace ErpWeb.Extensions.Abstractions;

/// <summary>Trusted release descriptor for a host-owned, guarded extension outlet. No executable type comes from DB data.</summary>
public sealed record ExtensionPageDefinition(string PageId, string MenuCode, string Label,
    int BehaviorVersion, string ComponentType, int SortOrder = 9000, string ScreenKind = ExtensionPageRoute.StandaloneScreenKind);

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ExtensionPageAttribute(string pageId, int behaviorVersion) : Attribute
{
    public string PageId { get; } = pageId;
    public int BehaviorVersion { get; } = behaviorVersion;
    public string? MenuCode { get; set; }
    public string? ScreenKind { get; set; }
}

public static class ExtensionPageRoute
{
    public const string MenuPrefix = "EXT_";
    public const string StandaloneScreenKind = "PAGE";
    public const string ListScreenKind = "LIST";
    public const string EntryScreenKind = "ENTRY";
    public const string SalesOrderMenu = "SA_SO";
    public const string PurchaseOrderMenu = "PO_ORDER";
    public const string SalesDeliveryOrderMenu = "SA_DO";
    public const string SalesInvoiceMenu = "SA_INVOICE";
    public const string PurchaseInvoiceMenu = "PO_INVOICE";
    public static bool IsInvoiceMenu(string code) => code is SalesInvoiceMenu or PurchaseInvoiceMenu;
    public static bool IsCommercialMenu(string code) => code is SalesOrderMenu or PurchaseOrderMenu or SalesDeliveryOrderMenu or SalesInvoiceMenu or PurchaseInvoiceMenu;
    public static bool IsCommercialScreen(string kind) => kind is ListScreenKind or EntryScreenKind;
    public static string CommercialFor(string extensionId, string pageId) => $"/extensions/commercial/{extensionId}/{pageId}";
    public static string StandardPath(string code) => code switch
    {
        SalesOrderMenu => "/sales/sales-orders",
        PurchaseOrderMenu => "/purchase/orders",
        SalesDeliveryOrderMenu => "/sales/delivery-orders",
        SalesInvoiceMenu => "/sales/invoices",
        PurchaseInvoiceMenu => "/purchase/invoices",
        _ => throw new ArgumentException("Unsupported commercial menu.", nameof(code))
    };
    public static bool IsExtensionMenu(string code) => code.StartsWith(MenuPrefix, StringComparison.OrdinalIgnoreCase);
    public static string For(string extensionId, string pageId) => $"/extensions/{extensionId}/{pageId}";
}

/// <summary>Core menu projection must call this for every namespaced menu, including administrators.</summary>
public interface IExtensionMenuEntitlement
{
    Task<string?> ResolveRouteAsync(string menuCode, CancellationToken cancellationToken = default);
}

public sealed record ExtensionPageBindingState(string ExtensionId, string PageId, string MenuCode,
    string BranchScope, int BehaviorVersion, bool IsEnabled, string RowVersion, string ScreenKind = ExtensionPageRoute.StandaloneScreenKind);

/// <summary>Protected page binding administration; no raw component or route editing.</summary>
public interface IExtensionPageBindingAdministration
{
    Task<ImmutableArray<ExtensionPageBindingState>> GetPageBindingsAsync(CancellationToken cancellationToken = default);
    Task SetPageBindingAsync(string extensionId, string pageId, ExtensionPolicyScope scope, bool enabled,
        string? expectedRowVersion, CancellationToken cancellationToken = default);
    Task ResetPageBindingAsync(string extensionId, string pageId, ExtensionPolicyScope scope,
        string expectedRowVersion, CancellationToken cancellationToken = default);
}

/// <summary>Only explicitly mapped standard documents may have company-specific presentation bindings.</summary>
public enum CommercialRouteStatus { Denied, Standard, Custom }
public sealed record CommercialRouteDecision(CommercialRouteStatus Status, string MenuCode, string ScreenKind,
    string? ExtensionId = null, string? PageId = null, int BehaviorVersion = 0,
    string? CompanyCode = null, string? BranchCode = null, string? SubjectUid = null, string? PackageVersion = null)
{
    public string? CustomPath => Status == CommercialRouteStatus.Custom
        ? ExtensionPageRoute.CommercialFor(ExtensionId!, PageId!) : null;
}
public interface ICommercialPageRouter
{
    Task<CommercialRouteDecision> ResolveAsync(string menuCode, string screenKind, CancellationToken cancellationToken = default);
}
