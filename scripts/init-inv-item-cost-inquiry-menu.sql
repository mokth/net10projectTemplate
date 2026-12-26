/* ============================================================================
   Menu + permission seed for Item Cost Inquiry (/inventory/item-cost-inquiry).
   Manual DBA script - do NOT run at app startup. Idempotent: safe to re-run.
   Deploy matching menus.xml with INV_ITEM_COST_INQ; the base menu/permission
   setup must provide active ACCESS, VIEW_COST and EXPORT permissions first.
   Mapping these permissions does not grant them to roles; an administrator
   must assign approved roles and refresh user sessions.
   ============================================================================ */

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRY
    IF OBJECT_ID(N'dbo.Menu', N'U') IS NULL
    BEGIN
        ;THROW 51000, N'dbo.Menu is missing. Run the base menu setup first.', 1;
    END
    IF OBJECT_ID(N'dbo.Permission', N'U') IS NULL
    BEGIN
        ;THROW 51000, N'dbo.Permission is missing. Run the base permission setup first.', 1;
    END
    IF OBJECT_ID(N'dbo.MenuPermission', N'U') IS NULL
    BEGIN
        ;THROW 51000, N'dbo.MenuPermission is missing. Run the base menu setup first.', 1;
    END

    BEGIN TRANSACTION;

    IF (SELECT COUNT(*) FROM dbo.Permission
        WHERE PermissionCode IN (N'ACCESS', N'VIEW_COST', N'EXPORT') AND IsActive = 1) <> 3
    BEGIN
        ;THROW 51000, N'Active ACCESS, VIEW_COST and EXPORT permissions are required. Check the base permission setup.', 1;
    END

    DECLARE @inventoryId int = (SELECT MenuId FROM dbo.Menu WHERE MenuCode = N'INVENTORY' AND IsActive = 1);
    IF @inventoryId IS NULL
    BEGIN
        ;THROW 51000, N'Active INVENTORY parent menu is required. Check the base menu setup.', 1;
    END
    IF EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'INV_INQUIRY'
               AND (IsActive <> 1 OR ParentMenuId IS NULL OR ParentMenuId <> @inventoryId))
    BEGIN
        ;THROW 51000, N'INV_INQUIRY must be active and belong to INVENTORY. Check the menu configuration.', 1;
    END

    IF EXISTS (SELECT 1 FROM dbo.Menu
               WHERE Route = N'/inventory/item-cost-inquiry'
                 AND MenuCode <> N'INV_ITEM_COST_INQ'
                 AND IsActive = 1)
    BEGIN
        ;THROW 51000, N'Route /inventory/item-cost-inquiry is already assigned to another active menu. Resolve the conflict before setup.', 1;
    END

    IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'INV_INQUIRY')
        INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
        VALUES (N'INV_INQUIRY', N'Inquiry', @inventoryId, NULL, 3, 0, 1, SYSUTCDATETIME(), N'SEED');

    DECLARE @inquiryId int = (SELECT MenuId FROM dbo.Menu WHERE MenuCode = N'INV_INQUIRY');
    IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'INV_ITEM_COST_INQ')
        INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
        VALUES (N'INV_ITEM_COST_INQ', N'Item Cost Inquiry', @inquiryId, N'/inventory/item-cost-inquiry', 13, 0, 1, SYSUTCDATETIME(), N'SEED');

    UPDATE dbo.Menu
    SET MenuName = N'Item Cost Inquiry',
        ParentMenuId = @inquiryId,
        Route = N'/inventory/item-cost-inquiry',
        SortOrder = 13,
        AlwaysVisible = 0,
        IsActive = 1
    WHERE MenuCode = N'INV_ITEM_COST_INQ';

    IF EXISTS (
        SELECT 1
        FROM dbo.Menu m
        INNER JOIN dbo.MenuPermission mp ON mp.MenuId = m.MenuId
        INNER JOIN dbo.Permission p ON p.PermissionId = mp.PermissionId
        WHERE m.MenuCode = N'INV_ITEM_COST_INQ'
          AND mp.IsActive = 1
          AND p.PermissionCode NOT IN (N'ACCESS', N'VIEW_COST', N'EXPORT'))
    BEGIN
        ;THROW 51000, N'INV_ITEM_COST_INQ has unexpected active permission mappings. Review dbo.MenuPermission before re-running setup.', 1;
    END

    INSERT INTO dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
    SELECT m.MenuId, p.PermissionId, p.SortOrder, 1
    FROM dbo.Menu m
    INNER JOIN dbo.Permission p
        ON p.PermissionCode IN (N'ACCESS', N'VIEW_COST', N'EXPORT')
    WHERE m.MenuCode = N'INV_ITEM_COST_INQ'
      AND NOT EXISTS (
          SELECT 1 FROM dbo.MenuPermission mp
          WHERE mp.MenuId = m.MenuId AND mp.PermissionId = p.PermissionId);

    UPDATE mp
    SET mp.IsActive = 1
    FROM dbo.MenuPermission mp
    INNER JOIN dbo.Menu m ON m.MenuId = mp.MenuId
    INNER JOIN dbo.Permission p ON p.PermissionId = mp.PermissionId
    WHERE m.MenuCode = N'INV_ITEM_COST_INQ'
      AND p.PermissionCode IN (N'ACCESS', N'VIEW_COST', N'EXPORT')
      AND mp.IsActive <> 1;

    IF (SELECT COUNT(*) FROM dbo.Menu m
        INNER JOIN dbo.MenuPermission mp ON mp.MenuId = m.MenuId
        INNER JOIN dbo.Permission p ON p.PermissionId = mp.PermissionId
        WHERE m.MenuCode = N'INV_ITEM_COST_INQ' AND m.IsActive = 1
          AND mp.IsActive = 1 AND p.IsActive = 1
          AND p.PermissionCode IN (N'ACCESS', N'VIEW_COST', N'EXPORT')) <> 3
    BEGIN
        ;THROW 51001, N'Expected three active Item Cost Inquiry permission mappings; setup was rolled back.', 1;
    END

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;

PRINT N'Item Cost Inquiry menu and three permission mappings (ACCESS, VIEW_COST, EXPORT) are ready. Role grants are not made by this script.';
