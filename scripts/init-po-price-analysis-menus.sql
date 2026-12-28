/* ============================================================================
   Purchase Price Intelligence & Analysis — Menu & Permission Seed
   ----------------------------------------------------------------------------
   TWO artefacts kept in parity (MenuDeploymentParityTests):
     1. ErpWeb/Menus/menus.xml + ErpWeb.Core/Menus/MenuCodes.cs
     2. This idempotent manual DBA script:
        - PO_VENDOR_ITEM     (/purchase/vendor-items)
        - PO_PRICE_ANALYSIS  (/purchase/inquiry/price-analysis)
        - PO_COST_VARIANCE   (/purchase/inquiry/cost-variance)
        - PO_MARGIN_EROSION  (/purchase/inquiry/margin-erosion)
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
        IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'PO_VENDOR_ITEM')
        BEGIN
            INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
            VALUES (N'PO_VENDOR_ITEM', N'Supplier Price List', @masterId, N'/purchase/vendor-items', 10, 0, 1, SYSUTCDATETIME(), N'SEED');
        END
        ELSE
        BEGIN
            UPDATE dbo.Menu
            SET MenuName = N'Supplier Price List',
                ParentMenuId = @masterId,
                Route = N'/purchase/vendor-items',
                SortOrder = 10,
                IsActive = 1
            WHERE MenuCode = N'PO_VENDOR_ITEM';
        END
    END

    DECLARE @inquiryId int = (SELECT MenuId FROM dbo.Menu WHERE MenuCode = N'PO_INQUIRY');
    IF @inquiryId IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'PO_PRICE_ANALYSIS')
        BEGIN
            INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
            VALUES (N'PO_PRICE_ANALYSIS', N'Purchase Price Analysis', @inquiryId, N'/purchase/inquiry/price-analysis', 14, 0, 1, SYSUTCDATETIME(), N'SEED');
        END
        ELSE
        BEGIN
            UPDATE dbo.Menu
            SET MenuName = N'Purchase Price Analysis',
                ParentMenuId = @inquiryId,
                Route = N'/purchase/inquiry/price-analysis',
                SortOrder = 14,
                IsActive = 1
            WHERE MenuCode = N'PO_PRICE_ANALYSIS';
        END

        IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'PO_COST_VARIANCE')
        BEGIN
            INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
            VALUES (N'PO_COST_VARIANCE', N'Purchase Cost & Variance (PPV)', @inquiryId, N'/purchase/inquiry/cost-variance', 15, 0, 1, SYSUTCDATETIME(), N'SEED');
        END
        ELSE
        BEGIN
            UPDATE dbo.Menu
            SET MenuName = N'Purchase Cost & Variance (PPV)',
                ParentMenuId = @inquiryId,
                Route = N'/purchase/inquiry/cost-variance',
                SortOrder = 15,
                IsActive = 1
            WHERE MenuCode = N'PO_COST_VARIANCE';
        END

        IF NOT EXISTS (SELECT 1 FROM dbo.Menu WHERE MenuCode = N'PO_MARGIN_EROSION')
        BEGIN
            INSERT INTO dbo.Menu (MenuCode, MenuName, ParentMenuId, Route, SortOrder, AlwaysVisible, IsActive, CreatedDate, CreatedBy)
            VALUES (N'PO_MARGIN_EROSION', N'Margin Erosion Watchlist', @inquiryId, N'/purchase/inquiry/margin-erosion', 16, 0, 1, SYSUTCDATETIME(), N'SEED');
        END
        ELSE
        BEGIN
            UPDATE dbo.Menu
            SET MenuName = N'Margin Erosion Watchlist',
                ParentMenuId = @inquiryId,
                Route = N'/purchase/inquiry/margin-erosion',
                SortOrder = 16,
                IsActive = 1
            WHERE MenuCode = N'PO_MARGIN_EROSION';
        END
    END
END
GO

INSERT INTO dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
SELECT m.MenuId, p.PermissionId, p.SortOrder, 1
FROM dbo.Menu m
INNER JOIN dbo.Permission p ON p.PermissionCode IN (N'ACCESS', N'ADD', N'EDIT', N'DELETE', N'EXPORT', N'VIEW_COST')
WHERE m.MenuCode = N'PO_VENDOR_ITEM'
  AND NOT EXISTS (
      SELECT 1 FROM dbo.MenuPermission mp
      WHERE mp.MenuId = m.MenuId AND mp.PermissionId = p.PermissionId);
GO

INSERT INTO dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
SELECT m.MenuId, p.PermissionId, p.SortOrder, 1
FROM dbo.Menu m
INNER JOIN dbo.Permission p ON p.PermissionCode IN (N'ACCESS', N'EXPORT', N'VIEW_COST')
WHERE m.MenuCode IN (N'PO_PRICE_ANALYSIS', N'PO_COST_VARIANCE', N'PO_MARGIN_EROSION')
  AND NOT EXISTS (
      SELECT 1 FROM dbo.MenuPermission mp
      WHERE mp.MenuId = m.MenuId AND mp.PermissionId = p.PermissionId);
GO
