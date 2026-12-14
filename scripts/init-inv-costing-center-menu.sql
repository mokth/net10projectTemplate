/* ============================================================================
   Menu + permission seed for the Costing Diagnostic & Repair Center
   (/inventory/costing-center).
   Manual DBA script - do NOT run at app startup. Idempotent: safe to re-run.
   Deploy menus.xml with INV_COSTING_CENTER; the base menu/permission seed must
   provide active ACCESS, VIEW_COST and APPROVE permissions first. This script
   creates REPAIR_COST if absent, but refuses an inactive existing permission.
   APPROVE is required for authorized Standard Cost revaluation. Mapping these
   permissions does not grant them to roles; an administrator must assign roles.
   ============================================================================ */

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET NOCOUNT ON;
SET XACT_ABORT ON;

-- Keep this as one batch: a failed prerequisite must not continue into a later
-- GO batch in an interactive SQL client. All setup changes commit together.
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
        WHERE PermissionCode IN (N'ACCESS', N'VIEW_COST', N'APPROVE') AND IsActive = 1) <> 3
    BEGIN
        ;THROW 51000, N'Active ACCESS, VIEW_COST and APPROVE permissions are required. Check the base permission setup.', 1;
    END
    IF EXISTS (SELECT 1 FROM dbo.Permission WHERE PermissionCode = N'REPAIR_COST' AND IsActive <> 1)
    BEGIN
        ;THROW 51000, N'REPAIR_COST exists but is inactive. Have an administrator review it before setup.', 1;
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

    IF NOT EXISTS (SELECT 1 FROM dbo.Permission WHERE PermissionCode = N'REPAIR_COST')
        INSERT INTO dbo.Permission
            (PermissionCode, PermissionName, PermissionType, Description, SortOrder, IsActive, CreatedDate, CreatedBy)
        VALUES
            (N'REPAIR_COST', N'Repair Cost', N'Action',
             N'Execute a costing repair. Does not replace the source document POST or ROLLBACK permission.', 40, 1,
             SYSUTCDATETIME(), N'SEED');

    IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'INV_INQUIRY')
        INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
        VALUES (N'INV_INQUIRY', N'Inquiry', @inventoryId, NULL, 3, 0, 1, SYSUTCDATETIME(), N'SEED');

    DECLARE @inquiryId int = (SELECT MenuId FROM dbo.Menu WHERE MenuCode = N'INV_INQUIRY');
    IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'INV_COSTING_CENTER')
        INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
        VALUES (N'INV_COSTING_CENTER', N'Costing Diagnostic & Repair Center', @inquiryId, N'/inventory/costing-center', 12, 0, 1, SYSUTCDATETIME(), N'SEED');

    UPDATE dbo.Menu
    SET MenuName = N'Costing Diagnostic & Repair Center',
        ParentMenuId = @inquiryId,
        Route = N'/inventory/costing-center',
        SortOrder = 12,
        IsActive = 1
    WHERE MenuCode = N'INV_COSTING_CENTER';

    INSERT INTO dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
    SELECT m.MenuId, p.PermissionId, p.SortOrder, 1
    FROM dbo.Menu m
    INNER JOIN dbo.Permission p
        ON p.PermissionCode IN (N'ACCESS', N'VIEW_COST', N'REPAIR_COST', N'APPROVE')
    WHERE m.MenuCode = N'INV_COSTING_CENTER'
      AND NOT EXISTS (
          SELECT 1 FROM dbo.MenuPermission mp
          WHERE mp.MenuId = m.MenuId AND mp.PermissionId = p.PermissionId);

    UPDATE mp
    SET mp.IsActive = 1
    FROM dbo.MenuPermission mp
    INNER JOIN dbo.Menu m ON m.MenuId = mp.MenuId
    INNER JOIN dbo.Permission p ON p.PermissionId = mp.PermissionId
    WHERE m.MenuCode = N'INV_COSTING_CENTER'
      AND p.PermissionCode IN (N'ACCESS', N'VIEW_COST', N'REPAIR_COST', N'APPROVE')
      AND mp.IsActive <> 1;

    IF (SELECT COUNT(*) FROM dbo.Menu m
        INNER JOIN dbo.MenuPermission mp ON mp.MenuId = m.MenuId
        INNER JOIN dbo.Permission p ON p.PermissionId = mp.PermissionId
        WHERE m.MenuCode = N'INV_COSTING_CENTER' AND m.IsActive = 1
          AND mp.IsActive = 1 AND p.IsActive = 1
          AND p.PermissionCode IN (N'ACCESS', N'VIEW_COST', N'REPAIR_COST', N'APPROVE')) <> 4
    BEGIN
        ;THROW 51001, N'Expected four active Costing Center permission mappings; setup was rolled back.', 1;
    END

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;

PRINT N'Costing Center menu and four permission mappings are ready. Role grants are not made by this script.';
