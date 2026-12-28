-- After ERP menu sync creates RPT_CENTRE. No role grants.
-- Select target database explicitly; default is no change.
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @ExpectedDatabase sysname = NULL;
DECLARE @Apply bit = 0;
IF @ExpectedDatabase IS NULL OR DB_ID()<=4 OR @ExpectedDatabase COLLATE Latin1_General_100_BIN2<>DB_NAME() COLLATE Latin1_General_100_BIN2
    THROW 51660,'Select the exact intended ERP database explicitly before running.',1;
IF @@TRANCOUNT<>0 THROW 51661,'Run outside an open transaction.',1;
BEGIN TRY
    BEGIN TRAN;
    DECLARE @lock int;
    EXEC @lock=sys.sp_getapplock @Resource=N'RptPermissionCatalogue-v1',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=10000;
    IF @lock<0 THROW 51662,'Report permission catalogue busy.',1;
    DECLARE @menu int;
    SELECT @menu=MenuId FROM dbo.Menu WITH(UPDLOCK,HOLDLOCK) WHERE MenuCode=N'RPT_CENTRE' AND IsActive=1;
    IF @menu IS NULL THROW 51663,'Synchronize the active Report Centre menu first.',1;
    IF NOT EXISTS(SELECT 1 FROM dbo.MenuPermission mp WITH(UPDLOCK,HOLDLOCK)
        JOIN dbo.Permission p ON p.PermissionId=mp.PermissionId
        WHERE mp.MenuId=@menu AND mp.IsActive=1 AND p.PermissionCode=N'ACCESS' AND p.IsActive=1)
        THROW 51664,'Active ACCESS applicability required.',1;
    DECLARE @wanted TABLE(Code nvarchar(50) PRIMARY KEY,Title nvarchar(100),SortOrder int);
    INSERT @wanted VALUES(N'REPORT_VIEW',N'View report formats',201),
        (N'REPORT_MANAGE',N'Manage report drafts',202),(N'REPORT_PUBLISH',N'Publish report versions',203),
        (N'REPORT_ASSIGN',N'Assign default report version',204),(N'REPORT_RETIRE',N'Retire report formats',205),(N'REPORT_COMPANY',N'Manage company-wide report scope',206);
    IF EXISTS(SELECT 1 FROM @wanted w JOIN dbo.Permission p WITH(UPDLOCK,HOLDLOCK) ON p.PermissionCode=w.Code
              WHERE p.IsActive=0 OR p.PermissionType<>N'Action')
        THROW 51665,'Inactive or incompatible permission requires review.',1;
    INSERT dbo.Permission(PermissionCode,PermissionName,PermissionType,SortOrder,IsActive,CreatedDate,CreatedBy)
    SELECT w.Code,w.Title,N'Action',w.SortOrder,1,SYSUTCDATETIME(),N'REPORTING'
    FROM @wanted w WHERE NOT EXISTS(SELECT 1 FROM dbo.Permission p WITH(UPDLOCK,HOLDLOCK) WHERE p.PermissionCode=w.Code);
    DECLARE @ids TABLE(PermissionId int PRIMARY KEY,SortOrder int);
    INSERT @ids SELECT p.PermissionId,p.SortOrder FROM @wanted w JOIN dbo.Permission p ON p.PermissionCode=w.Code;
    IF (SELECT COUNT(*) FROM @ids)<>6 THROW 51666,'Report permissions incomplete.',1;
    IF EXISTS(SELECT 1 FROM @ids i JOIN dbo.MenuPermission mp WITH(UPDLOCK,HOLDLOCK)
        ON mp.MenuId=@menu AND mp.PermissionId=i.PermissionId WHERE mp.IsActive=0)
        THROW 51667,'Inactive applicability requires review.',1;
    IF EXISTS(SELECT 1 FROM @ids i JOIN dbo.RoleMenuPermission r WITH(UPDLOCK,HOLDLOCK)
        ON r.MenuId=@menu AND r.PermissionId=i.PermissionId AND r.IsAllowed=1
        WHERE NOT EXISTS(SELECT 1 FROM dbo.MenuPermission mp WITH(UPDLOCK,HOLDLOCK)
            WHERE mp.MenuId=@menu AND mp.PermissionId=i.PermissionId))
        THROW 51668,'Dormant role ALLOW would become applicable; no change made.',1;
    INSERT dbo.MenuPermission(MenuId,PermissionId,SortOrder,IsActive)
    SELECT @menu,i.PermissionId,i.SortOrder,1 FROM @ids i
    WHERE NOT EXISTS(SELECT 1 FROM dbo.MenuPermission mp WITH(UPDLOCK,HOLDLOCK)
        WHERE mp.MenuId=@menu AND mp.PermissionId=i.PermissionId);
    IF @Apply=1
    BEGIN
        COMMIT;
        PRINT N'Report Centre permissions available for explicit role assignment.';
    END
    ELSE
    BEGIN
        ROLLBACK;
        PRINT N'Review completed; no changes persisted.';
    END;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
