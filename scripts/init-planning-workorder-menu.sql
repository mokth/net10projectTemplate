-- Planning Work Order menu, permissions and running-number seed.
-- Manual DBA script; safe to re-run. Ship together with ErpWeb/Menus/menus.xml.
-- Role grants remain a deployment-owner decision.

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
    INSERT INTO dbo.Menu
        (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
    VALUES
        (N'PLANNING', N'Production', NULL, NULL, 6, 0, 1, SYSUTCDATETIME(), N'SEED');
    SET @planningId = SCOPE_IDENTITY();
END;

DECLARE @transactionsId int = (SELECT MenuId FROM dbo.Menu WHERE MenuCode = N'PLN_TRANSACTIONS');
IF @transactionsId IS NULL
BEGIN
    INSERT INTO dbo.Menu
        (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
    VALUES
        (N'PLN_TRANSACTIONS', N'Transactions', @planningId, NULL, 3, 0, 1, SYSUTCDATETIME(), N'SEED');
    SET @transactionsId = SCOPE_IDENTITY();
END
ELSE
BEGIN
    UPDATE dbo.Menu
    SET ParentMenuId = @planningId,
        MenuName = N'Transactions',
        Route = NULL,
        SortOrder = 3,
        IsActive = 1,
        ModifiedDate = SYSUTCDATETIME(),
        ModifiedBy = N'SEED'
    WHERE MenuId = @transactionsId;
END;

DECLARE @planningGroupId int = (SELECT MenuId FROM dbo.Menu WHERE MenuCode = N'PLN_PLANNING');
IF @planningGroupId IS NULL
BEGIN
    INSERT INTO dbo.Menu
        (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
    VALUES
        (N'PLN_PLANNING', N'Planning', @planningId, NULL, 2, 0, 1, SYSUTCDATETIME(), N'SEED');
    SET @planningGroupId = SCOPE_IDENTITY();
END;

IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'PLN_WORK_ORDER')
BEGIN
    INSERT INTO dbo.Menu
        (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
    VALUES
        (N'PLN_WORK_ORDER', N'Work Orders', @planningGroupId, N'/planning/work-orders', 1, 0, 1,
         SYSUTCDATETIME(), N'SEED');
END
ELSE
BEGIN
    UPDATE dbo.Menu
    SET ParentMenuId = @planningGroupId,
        MenuName = N'Work Orders',
        Route = N'/planning/work-orders',
        SortOrder = 1,
        IsActive = 1,
        ModifiedDate = SYSUTCDATETIME(),
        ModifiedBy = N'SEED'
    WHERE MenuCode = N'PLN_WORK_ORDER';
END;

IF OBJECT_ID(N'dbo.RoleMenuPermission', N'U') IS NOT NULL
   AND EXISTS
   (
       SELECT 1
       FROM dbo.Menu m
       INNER JOIN dbo.Permission p ON p.PermissionCode = N'VIEW_COST'
       INNER JOIN dbo.RoleMenuPermission r ON r.MenuId = m.MenuId AND r.PermissionId = p.PermissionId
       WHERE m.MenuCode = N'PLN_WORK_ORDER' AND r.IsAllowed = 1
         AND NOT EXISTS
         (
             SELECT 1 FROM dbo.MenuPermission mp
             WHERE mp.MenuId = m.MenuId AND mp.PermissionId = p.PermissionId
         )
   )
    THROW 51671, N'An existing Work Order cost grant would become active. Review role permissions before adding VIEW_COST applicability.', 1;

INSERT INTO dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
SELECT m.MenuId, p.PermissionId, p.SortOrder, 1
FROM dbo.Menu m
INNER JOIN dbo.Permission p
    ON p.PermissionCode IN (N'ACCESS', N'ADD', N'EDIT', N'DELETE', N'APPROVE', N'CANCEL', N'REOPEN', N'VIEW_COST')
WHERE m.MenuCode = N'PLN_WORK_ORDER'
  AND NOT EXISTS
  (
      SELECT 1
      FROM dbo.MenuPermission mp
      WHERE mp.MenuId = m.MenuId
        AND mp.PermissionId = p.PermissionId
  );

IF OBJECT_ID(N'dbo.MsRunningNo', N'U') IS NOT NULL
   AND NOT EXISTS
   (
       SELECT 1
       FROM dbo.MsRunningNo
       WHERE CompanyCode = N'DEMO' AND DocKey = N'PR_WORK_ORDER'
   )
BEGIN
    -- Audit columns differ between the CLR property names and the physical
    -- MsRunningNo schema. Insert only the required, stable columns here.
    INSERT INTO dbo.MsRunningNo (CompanyCode, DocKey, LastNo)
    VALUES (N'DEMO', N'PR_WORK_ORDER', 0);
END;

PRINT N'PLN_WORK_ORDER menu and ACCESS/ADD/EDIT/DELETE/APPROVE/CANCEL/REOPEN/VIEW_COST permissions ensured.';
GO

