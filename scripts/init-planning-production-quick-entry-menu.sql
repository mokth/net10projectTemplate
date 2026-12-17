/* ============================================================================
   Planning Production Quick Entry menu & menu-permission seed.
   Manual DBA script; safe to re-run. Ship together with ErpWeb/Menus/menus.xml.
   Role grants remain an explicit deployment-owner decision — NO automatic role
   grants are added by this script.
   ============================================================================ */

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.Menu', N'U') IS NULL
   OR OBJECT_ID(N'dbo.Permission', N'U') IS NULL
   OR OBJECT_ID(N'dbo.MenuPermission', N'U') IS NULL
BEGIN
    PRINT N'Menu security tables are missing - run init-menu-access.sql first.';
    RETURN;
END;

DECLARE @planningId int = (SELECT MenuId FROM dbo.Menu WHERE MenuCode = N'PLANNING');
IF @planningId IS NULL
BEGIN
    PRINT N'PLANNING parent menu is missing - run init-planning-daily-production-menu.sql first.';
    RETURN;
END;

DECLARE @transactionsId int = (SELECT MenuId FROM dbo.Menu WHERE MenuCode = N'PLN_TRANSACTIONS');
IF @transactionsId IS NULL
BEGIN
    INSERT INTO dbo.Menu
        (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
    VALUES
        (N'PLN_TRANSACTIONS', N'Transactions', @planningId, NULL, 2, 0, 1, SYSUTCDATETIME(), N'SEED');
    SET @transactionsId = SCOPE_IDENTITY();
END;

IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'PLN_PRODUCTION_QUICK_ENTRY')
BEGIN
    INSERT INTO dbo.Menu
        (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
    VALUES
        (N'PLN_PRODUCTION_QUICK_ENTRY', N'Production Quick Entry', @transactionsId,
         N'/planning/production-quick-entry', 9, 0, 1, SYSUTCDATETIME(), N'SEED');
END
ELSE
BEGIN
    UPDATE dbo.Menu
    SET ParentMenuId = @transactionsId,
        MenuName = N'Production Quick Entry',
        Route = N'/planning/production-quick-entry',
        SortOrder = 9,
        IsActive = 1,
        ModifiedDate = SYSUTCDATETIME(),
        ModifiedBy = N'SEED'
    WHERE MenuCode = N'PLN_PRODUCTION_QUICK_ENTRY';
END;

-- ACCESS opens Production Quick Entry; APPROVE allows branch-level supervisor batch review.
-- Document Add/Edit/Post/Delete/Rollback continue to require original PLN_DAILY_PRODUCTION
-- and PLN_FINISHED_GOOD_RECEIPT permissions.
INSERT INTO dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
SELECT m.MenuId, p.PermissionId, p.SortOrder, 1
FROM dbo.Menu m
INNER JOIN dbo.Permission p
    ON p.PermissionCode IN (N'ACCESS', N'APPROVE')
WHERE m.MenuCode = N'PLN_PRODUCTION_QUICK_ENTRY'
  AND NOT EXISTS
  (
      SELECT 1
      FROM dbo.MenuPermission mp
      WHERE mp.MenuId = m.MenuId
        AND mp.PermissionId = p.PermissionId
  );

UPDATE mp
SET mp.IsActive = 1
FROM dbo.MenuPermission mp
INNER JOIN dbo.Menu m ON m.MenuId = mp.MenuId
INNER JOIN dbo.Permission p ON p.PermissionId = mp.PermissionId
WHERE m.MenuCode = N'PLN_PRODUCTION_QUICK_ENTRY'
  AND p.PermissionCode IN (N'ACCESS', N'APPROVE')
  AND mp.IsActive <> 1;

PRINT N'PLN_PRODUCTION_QUICK_ENTRY menu and permissions ensured (no role grants added).';
GO
