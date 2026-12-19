using System.Collections.Immutable;
using ErpWeb.Extensions.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace ErpWeb.Extensions.Host;

public sealed partial class ExtensionAdministrationService : IExtensionPageBindingAdministration
{
    public async Task<ImmutableArray<ExtensionPageBindingState>> GetPageBindingsAsync(CancellationToken cancellationToken = default)
    {
        var identity = await DemandAsync(false, cancellationToken);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.AdCompanyPageBindings.AsNoTracking().Where(x => x.CompanyCode == identity.Scope.CompanyCode
            && (x.BranchScope == "*" || x.BranchScope == identity.Scope.BranchCode))
            .ToListAsync(cancellationToken);
        return rows.Select(x => new ExtensionPageBindingState(x.ExtensionId, x.PageId, x.LogicalMenuCode, x.BranchScope,
            x.BehaviorVersion, x.IsEnabled, Convert.ToBase64String(x.RowVersion), x.ScreenKind)).ToImmutableArray();
    }
    public Task SetPageBindingAsync(string extensionId, string pageId, ExtensionPolicyScope scope, bool enabled,
        string? expectedRowVersion, CancellationToken cancellationToken = default)
        => ChangePageAsync(extensionId, pageId, scope, enabled, expectedRowVersion, false, cancellationToken);
    public Task ResetPageBindingAsync(string extensionId, string pageId, ExtensionPolicyScope scope, string expectedRowVersion,
        CancellationToken cancellationToken = default)
        => ChangePageAsync(extensionId, pageId, scope, false, expectedRowVersion, true, cancellationToken);
    Task ChangePageAsync(string extensionId, string pageId, ExtensionPolicyScope scope, bool enabled, string? expectedRowVersion,
        bool reset, CancellationToken cancellationToken)
        => MutateAsync(extensionId, false, reset ? "RESET_PAGE_BINDING" : "SET_PAGE_BINDING", async (db, identity, installed) =>
        {
            var definition = installed.Pages.SingleOrDefault(x => x.PageId == pageId)
                ?? throw new ExtensionAdministrationException("This page is not declared in the trusted release.");
            if (enabled)
            {
                await RequireApprovedAsync(db, installed, cancellationToken);
                if (definition.ScreenKind == ExtensionPageRoute.StandaloneScreenKind && !await (from owner in db.AdExtensionMenuOwnerships join menu in db.Menus on owner.MenuId equals menu.MenuId
                    where owner.ExtensionId == extensionId && owner.Version == installed.PackageVersion && owner.SourceDefinitionId == pageId
                    && menu.MenuCode == definition.MenuCode && menu.IsActive && menu.Route == ExtensionPageRoute.For(extensionId,pageId)
                    select menu.MenuId).AnyAsync(cancellationToken))
                    throw new ExtensionAdministrationException("Synchronize the trusted extension menu before enabling this binding.");
                if (ExtensionPageRoute.IsCommercialScreen(definition.ScreenKind) &&
                    !await db.Menus.AnyAsync(x => x.MenuCode == definition.MenuCode && x.IsActive
                        && x.Route == ExtensionPageRoute.StandardPath(definition.MenuCode), cancellationToken))
                    throw new ExtensionAdministrationException("Synchronize the standard commercial menu before enabling this binding.");
            }
            else await RequireRegisteredAsync(db, installed, cancellationToken);
            var branch = Branch(identity, scope);
            var row = await db.AdCompanyPageBindings.SingleOrDefaultAsync(x => x.CompanyCode == identity.Scope.CompanyCode
                && x.BranchScope == branch && x.LogicalMenuCode == definition.MenuCode && x.ScreenKind == definition.ScreenKind, cancellationToken);
            CheckVersion(row?.RowVersion, expectedRowVersion);
            if (row is not null && (row.ExtensionId != extensionId
                || (row.PageId != pageId && (reset || definition.ScreenKind == ExtensionPageRoute.StandaloneScreenKind))))
                throw new ExtensionAdministrationException("This menu binding is owned by another page definition.");
            var before = row is null ? null : new { row.ExtensionId, row.PageId, row.BehaviorVersion, row.IsEnabled };
            if (reset)
            {
                if (row is null) throw new ExtensionConcurrencyException();
                db.AdCompanyPageBindings.Remove(row);
                return new(before, new { PageId = pageId, Inherit = true }, branch);
            }
            if (row is null)
            {
                row = new() { CompanyCode = identity.Scope.CompanyCode, BranchScope = branch, LogicalMenuCode = definition.MenuCode,
                    ScreenKind = definition.ScreenKind, ExtensionId = extensionId, PageId = pageId };
                db.AdCompanyPageBindings.Add(row);
            }
            row.PageId = pageId; row.BehaviorVersion = definition.BehaviorVersion; row.IsEnabled = enabled;
            return new(before, new { row.ExtensionId, row.PageId, row.BehaviorVersion, row.IsEnabled }, branch);
        }, cancellationToken);
}
