/* ============================================================================
   Purchase CJ5 / MySST Schedule C — Menu & Permission Seed
   ----------------------------------------------------------------------------
   TWO artefacts kept in parity (MenuDeploymentParityTests):
     1. ErpWeb/Menus/menus.xml + ErpWeb.Core/Menus/MenuCodes.cs
     2. This idempotent manual DBA script (PO_CJ & PO_CJ_REPORT)
   ============================================================================ */

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

DECLARE @purchaseId int = (SELECT MenuId FROM dbo.Menu WHERE MenuCode = N'PURCHASE');

IF OBJECT_ID(N'dbo.Menu', N'U') IS NULL OR @purchaseId IS NULL
BEGIN
    PRINT N'dbo.Menu or PURCHASE missing - run init-menu-access.sql first, then re-run this script.';
END
ELSE
BEGIN
    DECLARE @masterId int = (SELECT MenuId FROM dbo.Menu WHERE MenuCode = N'PO_MASTER');
    IF @masterId IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'PO_CJ')
        BEGIN
            INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
            VALUES (N'PO_CJ', N'CJ5 / SST Exemption', @masterId, N'/purchase/cj-certificates', 9, 0, 1, SYSUTCDATETIME(), N'SEED');
        END
        ELSE
        BEGIN
            UPDATE dbo.Menu
            SET MenuName = N'CJ5 / SST Exemption',
                ParentMenuId = @masterId,
                Route = N'/purchase/cj-certificates',
                SortOrder = 9,
                IsActive = 1
            WHERE MenuCode = N'PO_CJ';
        END
    END

    DECLARE @inquiryId int = (SELECT MenuId FROM dbo.Menu WHERE MenuCode = N'PO_INQUIRY');
    IF @inquiryId IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'PO_CJ_REPORT')
        BEGIN
            INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
            VALUES (N'PO_CJ_REPORT', N'CJ5 / Jadual C Report', @inquiryId, N'/purchase/inquiry/cj5-report', 13, 0, 1, SYSUTCDATETIME(), N'SEED');
        END
        ELSE
        BEGIN
            UPDATE dbo.Menu
            SET MenuName = N'CJ5 / Jadual C Report',
                ParentMenuId = @inquiryId,
                Route = N'/purchase/inquiry/cj5-report',
                SortOrder = 13,
                IsActive = 1
            WHERE MenuCode = N'PO_CJ_REPORT';
        END
    END
END
GO

INSERT INTO dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
SELECT m.MenuId, p.PermissionId, p.SortOrder, 1
FROM dbo.Menu m
INNER JOIN dbo.Permission p ON p.PermissionCode IN (N'ACCESS', N'ADD', N'EDIT', N'DELETE', N'EXPORT')
WHERE m.MenuCode = N'PO_CJ'
  AND NOT EXISTS (
      SELECT 1 FROM dbo.MenuPermission mp
      WHERE mp.MenuId = m.MenuId AND mp.PermissionId = p.PermissionId);
GO

INSERT INTO dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
SELECT m.MenuId, p.PermissionId, p.SortOrder, 1
FROM dbo.Menu m
INNER JOIN dbo.Permission p ON p.PermissionCode IN (N'ACCESS', N'EXPORT', N'VIEW_COST')
WHERE m.MenuCode = N'PO_CJ_REPORT'
  AND NOT EXISTS (
      SELECT 1 FROM dbo.MenuPermission mp
      WHERE mp.MenuId = m.MenuId AND mp.PermissionId = p.PermissionId);
GO
