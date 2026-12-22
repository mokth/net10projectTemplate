/* ============================================================================================
   Dynamic Reporting — RBAC MenuPermission Applicability Script
   (scripts/create-dynamic-reporting-menu-applicability.sql)

   Run AFTER ERP MenuSyncService has synchronized the Dynamic Reporting menus from menus.xml.

   What this script does:
     1. Verifies all 7 reader menus (DYN_RPT_*) and DYN_RPT_SETUP are active in dbo.Menu,
        and that ACCESS and PRINT permissions are active in dbo.Permission.
     2. Verifies ACCESS applicability exists in dbo.MenuPermission (from MenuSyncService) for
        all 8 menus and refuses to reactivate an explicitly disabled applicability row.
     3. Checks for dormant RoleMenuPermission ALLOW rows on PRINT before inserting PRINT
        applicability for the 7 reader menus (fail-closed: refuses silent activation).
     4. Inserts missing PRINT applicability in dbo.MenuPermission for the 7 reader menus only.

   What it deliberately does NOT do:
     - Never creates or modifies dbo.RoleMenuPermission grants. Assign users through the
       existing Admin -> Role Menu Permissions UI after review.
   ============================================================================================ */

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF @@TRANCOUNT <> 0
    THROW 51531, N'Run dynamic reporting menu applicability script outside an open transaction.', 1;

BEGIN TRY
    BEGIN TRAN;

    DECLARE @lock int;
    EXEC @lock = sys.sp_getapplock
        @Resource = N'DynamicReportingMenuApplicability-v1',
        @LockMode = N'Exclusive',
        @LockOwner = N'Transaction',
        @LockTimeout = 10000;
    IF @lock < 0
        THROW 51532, N'Dynamic reporting menu applicability sync is busy.', 1;

    DECLARE @accessPermId int;
    DECLARE @printPermId int;
    DECLARE @printSortOrder int;

    SELECT @accessPermId = PermissionId
    FROM dbo.Permission WITH (UPDLOCK, HOLDLOCK)
    WHERE PermissionCode = N'ACCESS' AND IsActive = 1;

    SELECT @printPermId = PermissionId,
           @printSortOrder = SortOrder
    FROM dbo.Permission WITH (UPDLOCK, HOLDLOCK)
    WHERE PermissionCode = N'PRINT' AND IsActive = 1;

    IF @accessPermId IS NULL OR @printPermId IS NULL
        THROW 51533, N'Required active ACCESS or PRINT permission is missing in dbo.Permission.', 1;

    DECLARE @allMenus TABLE (MenuCode nvarchar(50) NOT NULL PRIMARY KEY, NeedsPrint bit NOT NULL);
    INSERT INTO @allMenus (MenuCode, NeedsPrint)
    VALUES
        (N'DYN_RPT_INV',    1),
        (N'DYN_RPT_SALES',  1),
        (N'DYN_RPT_PO',     1),
        (N'DYN_RPT_PROD',   1),
        (N'DYN_RPT_QA',     1),
        (N'DYN_RPT_SUBCON', 1),
        (N'DYN_RPT_ADMIN',  1),
        (N'DYN_RPT_SETUP',  0);

    DECLARE @resolved TABLE (MenuId int NOT NULL PRIMARY KEY, MenuCode nvarchar(50) NOT NULL, NeedsPrint bit NOT NULL);
    INSERT INTO @resolved (MenuId, MenuCode, NeedsPrint)
    SELECT m.MenuId, a.MenuCode, a.NeedsPrint
    FROM @allMenus a
    INNER JOIN dbo.Menu m WITH (UPDLOCK, HOLDLOCK)
        ON m.MenuCode = a.MenuCode
       AND m.IsActive = 1;

    IF (SELECT COUNT(*) FROM @resolved) <> 8
        THROW 51534, N'Required active dynamic reporting menus are missing. Run ERP menu XML sync first.', 1;

    -- Verify ACCESS applicability created by MenuSyncService is active for all 8 menus.
    IF EXISTS (
        SELECT 1
        FROM @resolved r
        WHERE NOT EXISTS (
            SELECT 1
            FROM dbo.MenuPermission mp WITH (UPDLOCK, HOLDLOCK)
            WHERE mp.MenuId = r.MenuId
              AND mp.PermissionId = @accessPermId
              AND mp.IsActive = 1))
    BEGIN
        THROW 51535, N'Active ACCESS applicability is missing in dbo.MenuPermission for one or more dynamic reporting menus.', 1;
    END

    -- Refuse to silently reactivate explicitly disabled PRINT applicability rows.
    IF EXISTS (
        SELECT 1
        FROM @resolved r
        INNER JOIN dbo.MenuPermission mp WITH (UPDLOCK, HOLDLOCK)
            ON mp.MenuId = r.MenuId
           AND mp.PermissionId = @printPermId
        WHERE r.NeedsPrint = 1
          AND mp.IsActive = 0)
    BEGIN
        THROW 51536, N'Inactive PRINT applicability requires explicit review; not reactivated.', 1;
    END

    -- Refuse if any dormant RoleMenuPermission ALLOW would silently become active.
    IF EXISTS (
        SELECT 1
        FROM @resolved r
        INNER JOIN dbo.RoleMenuPermission rmp WITH (UPDLOCK, HOLDLOCK)
            ON rmp.MenuId = r.MenuId
           AND rmp.PermissionId = @printPermId
           AND rmp.IsAllowed = 1
        WHERE r.NeedsPrint = 1
          AND NOT EXISTS (
              SELECT 1
              FROM dbo.MenuPermission mp WITH (UPDLOCK, HOLDLOCK)
              WHERE mp.MenuId = r.MenuId
                AND mp.PermissionId = @printPermId))
    BEGIN
        THROW 51537, N'Dormant role ALLOW on PRINT would become applicable; no change made.', 1;
    END

    INSERT INTO dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
    SELECT r.MenuId, @printPermId, ISNULL(@printSortOrder, 5), 1
    FROM @resolved r
    WHERE r.NeedsPrint = 1
      AND NOT EXISTS (
          SELECT 1
          FROM dbo.MenuPermission mp WITH (UPDLOCK, HOLDLOCK)
          WHERE mp.MenuId = r.MenuId
            AND mp.PermissionId = @printPermId);

    DECLARE @inserted int = @@ROWCOUNT;

    COMMIT;
    PRINT N'DYNAMIC_REPORTING_MENU_APPLICABILITY_APPLIED. Inserted PRINT rows: ' + CONVERT(nvarchar(20), @inserted);
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK;
    THROW;
END CATCH;
GO
