using System.Collections.Immutable;
using ErpWeb.Extensions.Abstractions;
using Microsoft.AspNetCore.Components;

namespace ErpWeb.UI.Admin;

public partial class AdminExtensions
{
    [Inject] IExtensionPageBindingAdministration PageAdministration { get; set; } = default!;
    protected ImmutableArray<ExtensionPageBindingState> PageBindings = [];
    protected ExtensionPolicyScope PageScope = ExtensionPolicyScope.CurrentBranch;
    protected string? PageBindingError;

    protected static string CommercialMenuLabel(string code) => code switch
    {
        ExtensionPageRoute.SalesOrderMenu => "Sales order",
        ExtensionPageRoute.SalesDeliveryOrderMenu => "Delivery order",
        ExtensionPageRoute.SalesInvoiceMenu => "Sales invoice",
        ExtensionPageRoute.PurchaseOrderMenu => "Purchase order",
        ExtensionPageRoute.PurchaseInvoiceMenu => "Purchase invoice",
        _ => code
    };

    protected async Task LoadPageBindingsAsync()
    {
        PageBindings = []; PageBindingError = null;
        if (View?.Policy.Packages.Any(p => !p.Installed.Pages.IsEmpty) != true) return;
        try { PageBindings = await PageAdministration.GetPageBindingsAsync(); }
        catch (Exception ex) { PageBindingError = Message(ex); }
    }

    ExtensionPageBindingState? StoredPage(string menu, string kind, ExtensionPolicyScope scope)
        => PageBindings.SingleOrDefault(x => x.MenuCode == menu && x.ScreenKind == kind &&
            x.BranchScope == (scope == ExtensionPolicyScope.Company ? "*" : View?.Policy.BranchCode));

    protected string BindingLabel(string menu, string kind)
    {
        var row = StoredPage(menu, kind, PageScope);
        var actual = row ?? (PageScope == ExtensionPolicyScope.CurrentBranch ? StoredPage(menu, kind, ExtensionPolicyScope.Company) : null);
        var label = actual is null || !actual.IsEnabled ? "Standard" : View?.Policy.Packages
            .FirstOrDefault(p => p.Installed.ExtensionId == actual.ExtensionId)?.Installed.Pages
            .FirstOrDefault(p => p.PageId == actual.PageId && p.BehaviorVersion == actual.BehaviorVersion)?.Label
            ?? "Unavailable (mandatory binding)";
        return (row is null && PageScope == ExtensionPolicyScope.CurrentBranch ? "Inherited: " : "") + label;
    }

    protected string SelectedPage(string menu, string kind)
    {
        var row = StoredPage(menu, kind, PageScope);
        var actual = row ?? (PageScope == ExtensionPolicyScope.CurrentBranch ? StoredPage(menu, kind, ExtensionPolicyScope.Company) : null);
        return actual?.IsEnabled == true ? actual.PageId : "STANDARD";
    }

    protected bool CanResetPage(ExtensionPackagePolicy package, string menu, string kind)
    {
        var row = StoredPage(menu, kind, PageScope);
        return row is not null && row.ExtensionId == package.Installed.ExtensionId && package.Installed.Pages.Any(x => x.PageId == row.PageId)
            && PageBindingError is null && Access.CanManageCompany && !IsSubmitting;
    }

    protected void SelectPage(ExtensionPackagePolicy package, string menu, string kind, ChangeEventArgs args)
    {
        if (IsSubmitting || PageBindingError is not null || !Access.CanManageCompany || args.Value is not string selected) return;
        var scope = PageScope;
        var stored = StoredPage(menu, kind, scope);
        var choices = package.Installed.Pages.Where(x => x.MenuCode == menu && x.ScreenKind == kind).ToArray();
        var isStandard = selected == "STANDARD";
        var definition = isStandard ? choices.FirstOrDefault(x => x.PageId == stored?.PageId) ?? choices.FirstOrDefault()
            : choices.FirstOrDefault(x => x.PageId == selected);
        if (definition is null) return;
        Queue($"Use {(isStandard ? "the standard screen" : definition.Label)} for {menu} {kind} at {(scope == ExtensionPolicyScope.Company ? "company" : "current branch")} scope? Enabled custom bindings are mandatory and fail closed if unavailable.",
            () => PageAdministration.SetPageBindingAsync(package.Installed.ExtensionId, definition.PageId, scope, !isStandard, stored?.RowVersion));
    }

    protected void ResetPage(ExtensionPackagePolicy package, string menu, string kind)
    {
        if (!CanResetPage(package, menu, kind)) return;
        var scope = PageScope; var stored = StoredPage(menu, kind, scope)!;
        Queue($"Remove the explicit {menu} {kind} binding for this scope? Branch scope will inherit the company binding.",
            () => PageAdministration.ResetPageBindingAsync(package.Installed.ExtensionId, stored.PageId, scope, stored.RowVersion));
    }
}
