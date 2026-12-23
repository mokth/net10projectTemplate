-- ============================================================================
-- Standardized Transaction Printing: RBAC MenuPermission Applicability Script
-- ============================================================================
-- Purpose:
--   Maps the built-in 'PRINT' permission (dbo.Permission.PermissionCode = 'PRINT')
--   as an applicable action in dbo.MenuPermission for every transaction menu
--   across Inventory, Sales, Procurement, Production/Planning, QA, and SubCon.
--
-- Safety:
--   - Idempotent: safe to re-run; only inserts missing (MenuId, PermissionId) pairs.
--   - Does NOT grant RoleMenuPermission to any role automatically.
--     Admins explicitly grant 'Print' per role in Admin -> Role Menu Permissions.
--   - ADMIN / SYSTEM_ADMIN follow AccessRightService's standard behavior.
-- ============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @PrintPermissionId INT;
DECLARE @PrintSortOrder INT;

SELECT @PrintPermissionId = PermissionId,
       @PrintSortOrder = SortOrder
FROM dbo.Permission
WHERE PermissionCode = N'PRINT'
  AND IsActive = 1;

IF @PrintPermissionId IS NULL
BEGIN
    THROW 51401, 'Built-in PRINT permission is missing or inactive in dbo.Permission.', 1;
END

DECLARE @TransactionMenus TABLE (MenuCode NVARCHAR(64) NOT NULL PRIMARY KEY);

INSERT INTO @TransactionMenus (MenuCode)
VALUES
    -- Inventory (9)
    (N'INV_GOODS_RECEIPT'),
    (N'INV_MISC_ISSUE'),
    (N'INV_MISC_RECEIPT'),
    (N'INV_SCRAP'),
    (N'INV_STOCK_ADJUSTMENT'),
    (N'INV_STOCK_COUNT'),
    (N'INV_STOCK_RETURN'),
    (N'INV_STOCK_TRANSFER'),
    (N'INV_VENDOR_RETURN'),

    -- Sales (7)
    (N'SA_QT'),
    (N'SA_SO'),
    (N'SA_DR'),
    (N'SA_DO'),
    (N'SA_INVOICE'),
    (N'SA_CN'),
    (N'SA_DN'),

    -- Procurement (9)
    (N'PO_PR'),
    (N'PO_ORDER'),
    (N'PO_INVOICE'),
    (N'PO_CN'),
    (N'PO_DN'),
    (N'PO_SB_INVOICE'),
    (N'PO_SB_CN'),
    (N'PO_SB_DN'),
    (N'PO_SOURCING'),

    -- Production / Planning (7)
    (N'PLN_WORK_ORDER'),
    (N'PLN_MATERIAL_ISSUE'),
    (N'PLN_DAILY_PRODUCTION'),
    (N'PLN_FINISHED_GOOD_RECEIPT'),
    (N'PLN_WO_TRANSFER'),
    (N'PLN_STOCK_RETURN'),
    (N'PLN_STOCK_ADJUSTMENT'),

    -- QA (1)
    (N'QA_WORKBENCH'),

    -- SubCon (2)
    (N'SUBCON_SEND_OUT'),
    (N'SUBCON_RECEIVE_BACK');

BEGIN TRAN;

INSERT INTO dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
SELECT m.MenuId, @PrintPermissionId, ISNULL(@PrintSortOrder, 5), 1
FROM @TransactionMenus tm
INNER JOIN dbo.Menu m ON m.MenuCode = tm.MenuCode AND m.IsActive = 1
WHERE NOT EXISTS (
    SELECT 1
    FROM dbo.MenuPermission mp
    WHERE mp.MenuId = m.MenuId
      AND mp.PermissionId = @PrintPermissionId
);

DECLARE @Inserted INT = @@ROWCOUNT;

COMMIT;

PRINT N'PRINT applicability synced for transaction menus. Inserted rows: ' + CONVERT(NVARCHAR(20), @Inserted);
GO
