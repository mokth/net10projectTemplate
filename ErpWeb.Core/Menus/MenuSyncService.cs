using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Extensions;
using ErpWeb.Extensions.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace ErpWeb.Core.Menus;

public sealed class MenuSyncService : IMenuSyncService
{
    private readonly IMenuDefinitionService _definitions;
    private readonly IMenuService _menuService;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<MenuSyncService> _logger;
    private readonly IExtensionPackageRegistry? _extensions;

    public MenuSyncService(
        IMenuDefinitionService definitions,
        IMenuService menuService,
        IDbContextFactory<AppDbContext> dbFactory,
        ILogger<MenuSyncService> logger,
        IExtensionPackageRegistry? extensions = null)
    {
        _definitions = definitions;
        _menuService = menuService;
        _dbFactory = dbFactory;
        _logger = logger;
        _extensions = extensions;
    }

    public Task<MenuSyncResult> PreviewXmlSyncAsync(CancellationToken cancellationToken = default) =>
        SyncCoreAsync(apply: false, cancellationToken);

    public Task<MenuSyncResult> SyncFromXmlAsync(CancellationToken cancellationToken = default) =>
        SyncCoreAsync(apply: true, cancellationToken);

    private async Task<MenuSyncResult> SyncCoreAsync(bool apply, CancellationToken cancellationToken)
    {
        var validationErrors = _definitions.Validate();
        if (validationErrors.Count > 0)
        {
            return MenuSyncResult.Failed(validationErrors);
        }

        var flat = _definitions.GetFlatByCode().ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        if (flat.Values.Any(x => ExtensionPageRoute.IsExtensionMenu(x.Code)
            || x.Route?.TrimStart('/').StartsWith("extensions/", StringComparison.OrdinalIgnoreCase) == true))
            return MenuSyncResult.Failed(["The EXT_ menu namespace and extension routes are reserved for trusted release descriptors."]);
        var pages = (_extensions?.Packages ?? []).SelectMany(package => package.Pages.Where(page => page.ScreenKind == ExtensionPageRoute.StandaloneScreenKind).Select(page => (Package: package, Page: page))).ToArray();
        foreach (var item in pages)
        {
            var page = item.Page;
            if (!ExtensionPageRoute.IsExtensionMenu(page.MenuCode) || flat.ContainsKey(page.MenuCode))
                return MenuSyncResult.Failed(["Duplicate or invalid extension menu code."]);
            flat.Add(page.MenuCode, new MenuDefinitionNode { Code = page.MenuCode, Name = page.Label,
                Route = ExtensionPageRoute.For(item.Package.ExtensionId, page.PageId), SortOrder = page.SortOrder,
                AlwaysVisible = false, IsActive = true });
        }
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        if (apply)
        {
            var accessExists = await db.Permissions
                .AsNoTracking()
                .AnyAsync(p => p.PermissionCode == PermissionCodes.Access, cancellationToken);
            if (!accessExists)
            {
                return MenuSyncResult.Failed(["ACCESS permission is missing from the database."]);
            }
        }

        await using var tx = apply
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        try
        {
            // Serialize trusted menu ownership changes against extension administration. Standard installs
            // without declared pages retain the previous zero-metadata sync path.
            var hasExtensionMenus = pages.Length > 0 || await db.Menus.AnyAsync(m => m.MenuCode.StartsWith(ExtensionPageRoute.MenuPrefix), cancellationToken);
            if (apply && hasExtensionMenus && db.Database.IsSqlServer())
                await db.Database.ExecuteSqlRawAsync("""
                    DECLARE @r int;
                    EXEC @r=sys.sp_getapplock @Resource=N'ERP_EXTENSION_METADATA_ADMIN',
                        @LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=15000;
                    IF @r<0 THROW 51275, 'Extension menu synchronization is busy.',1;
                    """, cancellationToken);
            var existing = await db.Menus.ToListAsync(cancellationToken);
            var byCode = existing.ToDictionary(m => m.MenuCode, StringComparer.OrdinalIgnoreCase);
            var hasOwnershipSchema = pages.Length > 0 || (hasExtensionMenus && await OwnershipTableExistsAsync(db, cancellationToken));
            var owners = hasOwnershipSchema ? await db.AdExtensionMenuOwnerships.ToListAsync(cancellationToken) : [];
            var ownedMenuCodes = existing.Where(menu => owners.Any(owner => owner.MenuId == menu.MenuId)).Select(menu => menu.MenuCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in pages)
            {
                var definitionOwner = owners.SingleOrDefault(o => o.ExtensionId == item.Package.ExtensionId
                    && o.SourceDefinitionId == item.Page.PageId);
                byCode.TryGetValue(item.Page.MenuCode, out var menu);
                var owner = menu is null ? null : owners.SingleOrDefault(o => o.MenuId == menu.MenuId);
                // Never claim an existing unowned code or silently transplant a definition to another code.
                if ((menu is not null && (owner is null || owner.ExtensionId != item.Package.ExtensionId
                    || owner.SourceDefinitionId != item.Page.PageId)) || (definitionOwner is not null && definitionOwner.MenuId != menu?.MenuId))
                    return MenuSyncResult.Failed([$"Extension menu ownership conflict for '{item.Page.MenuCode}'."]);
            }

            var inserted = new List<string>();
            var updated = new List<string>();
            var unchanged = new List<string>();
            var disabled = new List<string>();

            // Pass 1: upsert metadata (parents resolved in pass 2)
            foreach (var def in flat.Values)
            {
                if (byCode.TryGetValue(def.Code, out var menu))
                {
                    var changed =
                        !string.Equals(menu.MenuName, def.Name, StringComparison.Ordinal) ||
                        !string.Equals(menu.Route, def.Route, StringComparison.Ordinal) ||
                        !string.Equals(menu.Icon, def.Icon, StringComparison.Ordinal) ||
                        menu.SortOrder != def.SortOrder ||
                        menu.AlwaysVisible != def.AlwaysVisible ||
                        menu.IsActive != def.IsActive;

                    if (changed)
                    {
                        if (apply)
                        {
                            menu.MenuName = def.Name;
                            menu.Route = def.Route;
                            menu.Icon = def.Icon;
                            menu.SortOrder = def.SortOrder;
                            menu.AlwaysVisible = def.AlwaysVisible;
                            menu.IsActive = def.IsActive;
                            menu.ModifiedDate = DateTime.UtcNow;
                            menu.ModifiedBy = "XMLSYNC";
                        }

                        updated.Add(def.Code);
                    }
                    else
                    {
                        unchanged.Add(def.Code);
                    }
                }
                else
                {
                    if (apply)
                    {
                        var created = new Menu
                        {
                            MenuCode = def.Code,
                            MenuName = def.Name,
                            Route = def.Route,
                            Icon = def.Icon,
                            SortOrder = def.SortOrder,
                            AlwaysVisible = def.AlwaysVisible,
                            IsActive = def.IsActive,
                            CreatedDate = DateTime.UtcNow,
                            CreatedBy = "XMLSYNC"
                        };
                        db.Menus.Add(created);
                        byCode[def.Code] = created;
                    }

                    inserted.Add(def.Code);
                }
            }

            if (!apply)
            {
                foreach (var item in pages)
                {
                    var existingOwner = owners.SingleOrDefault(o => o.ExtensionId == item.Package.ExtensionId && o.SourceDefinitionId == item.Page.PageId);
                    if (existingOwner is not null && existingOwner.Version != item.Package.PackageVersion
                        && !updated.Contains(item.Page.MenuCode, StringComparer.OrdinalIgnoreCase))
                    { updated.Add(item.Page.MenuCode); unchanged.RemoveAll(x => string.Equals(x, item.Page.MenuCode, StringComparison.OrdinalIgnoreCase)); }
                }
                foreach (var menu in existing)
                {
                    if (!flat.ContainsKey(menu.MenuCode) && menu.IsActive)
                    {
                        disabled.Add(menu.MenuCode);
                    }
                }

                foreach (var def in flat.Values)
                {
                    if (!byCode.TryGetValue(def.Code, out var menu))
                    {
                        continue;
                    }

                    int? parentId = null;
                    if (def.ParentCode is not null && byCode.TryGetValue(def.ParentCode, out var parent))
                    {
                        parentId = parent.MenuId;
                    }

                    if (menu.ParentMenuId != parentId &&
                        !updated.Contains(def.Code, StringComparer.OrdinalIgnoreCase) &&
                        !inserted.Contains(def.Code, StringComparer.OrdinalIgnoreCase))
                    {
                        updated.Add(def.Code);
                        unchanged.RemoveAll(c => string.Equals(c, def.Code, StringComparison.OrdinalIgnoreCase));
                    }
                }

                return BuildResult(inserted, updated, unchanged, disabled);
            }

            await db.SaveChangesAsync(cancellationToken);

            var ownershipChanged = false;
            foreach (var item in pages)
            {
                var menu = byCode[item.Page.MenuCode];
                var owner = owners.SingleOrDefault(o => o.MenuId == menu.MenuId);
                if (owner is null)
                {
                    db.AdExtensionMenuOwnerships.Add(new() { MenuId = menu.MenuId, ExtensionId = item.Package.ExtensionId,
                        Version = item.Package.PackageVersion, SourceDefinitionId = item.Page.PageId });
                    ownershipChanged = true;
                }
                else if (owner.Version != item.Package.PackageVersion)
                {
                    owner.Version = item.Package.PackageVersion; ownershipChanged = true;
                    if (!updated.Contains(item.Page.MenuCode, StringComparer.OrdinalIgnoreCase))
                    { updated.Add(item.Page.MenuCode); unchanged.RemoveAll(x => string.Equals(x, item.Page.MenuCode, StringComparison.OrdinalIgnoreCase)); }
                }
            }

            // Pass 2: resolve parents
            foreach (var def in flat.Values)
            {
                var menu = byCode[def.Code];
                int? parentId = null;
                if (def.ParentCode is not null)
                {
                    if (!byCode.TryGetValue(def.ParentCode, out var parent))
                    {
                        await tx!.RollbackAsync(cancellationToken);
                        return MenuSyncResult.Failed([$"Parent '{def.ParentCode}' not found for '{def.Code}'."]);
                    }

                    if (parent.MenuId == menu.MenuId)
                    {
                        await tx!.RollbackAsync(cancellationToken);
                        return MenuSyncResult.Failed([$"Invalid menu hierarchy: '{def.Code}' cannot be its own parent."]);
                    }

                    parentId = parent.MenuId;
                }

                if (menu.ParentMenuId != parentId)
                {
                    menu.ParentMenuId = parentId;
                    menu.ModifiedDate = DateTime.UtcNow;
                    menu.ModifiedBy = "XMLSYNC";
                    if (!updated.Contains(def.Code, StringComparer.OrdinalIgnoreCase) &&
                        !inserted.Contains(def.Code, StringComparer.OrdinalIgnoreCase))
                    {
                        updated.Add(def.Code);
                        unchanged.RemoveAll(c => string.Equals(c, def.Code, StringComparison.OrdinalIgnoreCase));
                    }
                }
            }

            var cycleError = DetectDbCycles(byCode.Values.Where(m => flat.ContainsKey(m.MenuCode)));
            if (cycleError is not null)
            {
                await tx!.RollbackAsync(cancellationToken);
                return MenuSyncResult.Failed([cycleError]);
            }

            // Soft-disable missing
            foreach (var menu in existing)
            {
                if (!flat.ContainsKey(menu.MenuCode) && menu.IsActive)
                {
                    menu.IsActive = false;
                    menu.ModifiedDate = DateTime.UtcNow;
                    menu.ModifiedBy = "XMLSYNC";
                    disabled.Add(menu.MenuCode);
                }
            }

            var accessPermission = await db.Permissions
                .FirstAsync(p => p.PermissionCode == PermissionCodes.Access, cancellationToken);

            var existingAccessPairs = await db.MenuPermissions
                .Where(mp => mp.PermissionId == accessPermission.PermissionId)
                .Select(mp => mp.MenuId)
                .ToListAsync(cancellationToken);
            var accessSet = existingAccessPairs.ToHashSet();

            foreach (var code in inserted)
            {
                var menu = byCode[code];
                if (!accessSet.Contains(menu.MenuId))
                {
                    db.MenuPermissions.Add(new MenuPermission
                    {
                        MenuId = menu.MenuId,
                        PermissionId = accessPermission.PermissionId,
                        SortOrder = 1,
                        IsActive = true
                    });
                }
            }

            if (hasOwnershipSchema && (ownershipChanged || updated.Any(ownedMenuCodes.Contains) || disabled.Any(ownedMenuCodes.Contains)))
            {
                var state = await db.AdExtensionCacheStates.SingleOrDefaultAsync(x => x.ScopeKey == "GLOBAL", cancellationToken)
                    ?? throw new InvalidOperationException("Install extension foundation metadata before synchronizing extension menus.");
                if (state.CacheVersion < 0) throw new InvalidOperationException("Invalid global extension policy version.");
                state.CacheVersion = checked(state.CacheVersion + 1); state.UpdatedUtc = DateTime.UtcNow;
                db.AdExtensionOperationAudits.Add(new() { ActorId = "EXTMENUSYNC", Action = "SYNC_EXTENSION_MENUS", Outcome = "SUCCESS",
                    AfterStateJson = System.Text.Json.JsonSerializer.Serialize(new { Declared = pages.Length, Updated = updated.Count(ownedMenuCodes.Contains), Retired = disabled.Count(ownedMenuCodes.Contains) }) });
            }

            await db.SaveChangesAsync(cancellationToken);
            await tx!.CommitAsync(cancellationToken);
            _menuService.InvalidateCache();

            _logger.LogInformation(
                "Menu XML sync succeeded. Inserted={Inserted} Updated={Updated} Unchanged={Unchanged} Disabled={Disabled}",
                inserted.Count, updated.Count, unchanged.Count, disabled.Count);

            return BuildResult(inserted, updated, unchanged, disabled);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Menu XML sync failed");
            if (tx is not null)
            {
                await tx.RollbackAsync(cancellationToken);
            }

            return MenuSyncResult.Failed([ex.Message]);
        }
    }

    private static async Task<bool> OwnershipTableExistsAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        // Called only if a potentially retired namespaced menu exists. Zero-package ordinary ERP
        // sync does not require any extension schema or metadata visibility privileges.
        await db.Database.OpenConnectionAsync(cancellationToken);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = db.Database.IsSqlServer() ? """
            SELECT CASE WHEN OBJECT_ID(N'dbo.AdExtensionMenuOwnership',N'U') IS NOT NULL THEN 1
                WHEN HAS_PERMS_BY_NAME(DB_NAME(),N'DATABASE',N'VIEW DEFINITION')=1
                  OR HAS_PERMS_BY_NAME(N'dbo',N'SCHEMA',N'VIEW DEFINITION')=1 THEN 0 ELSE -1 END;
            """ : db.Database.ProviderName?.Contains("Sqlite", StringComparison.Ordinal) == true
                ? "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='AdExtensionMenuOwnership';"
                : throw new InvalidOperationException("Extension metadata provider is unsupported.");
        command.CommandTimeout = 15;
        var exists = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        if (exists < 0) throw new InvalidOperationException("Cannot verify retired extension menu ownership metadata visibility.");
        return exists > 0;
    }

    private static MenuSyncResult BuildResult(
        List<string> inserted,
        List<string> updated,
        List<string> unchanged,
        List<string> disabled) =>
        new()
        {
            Success = true,
            InsertedCount = inserted.Count,
            UpdatedCount = updated.Count,
            UnchangedCount = unchanged.Count,
            DisabledCount = disabled.Count,
            InsertedMenuCodes = inserted,
            UpdatedMenuCodes = updated,
            DisabledMenuCodes = disabled
        };

    private static string? DetectDbCycles(IEnumerable<Menu> menus)
    {
        var byId = menus.ToDictionary(m => m.MenuId);
        foreach (var menu in byId.Values)
        {
            var seen = new HashSet<int>();
            var current = menu;
            while (current.ParentMenuId is int parentId)
            {
                if (!seen.Add(current.MenuId))
                {
                    return $"Circular menu hierarchy involving '{menu.MenuCode}'.";
                }

                if (parentId == current.MenuId)
                {
                    return $"Invalid menu hierarchy: '{current.MenuCode}' cannot be its own parent.";
                }

                if (!byId.TryGetValue(parentId, out current!))
                {
                    break;
                }
            }
        }

        return null;
    }
}
