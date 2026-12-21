-- Reporting management permission catalogue candidate. Scratch only; no role grants.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DB_NAME() NOT LIKE N'RptGate0[_]%' OR LEN(DB_NAME())<>41
 OR SUBSTRING(DB_NAME(),10,32) COLLATE Latin1_General_100_BIN2 LIKE N'%[^0-9a-f]%'
 OR ISNULL(CONVERT(nvarchar(41),SESSION_CONTEXT(N'RptPhase2ReportRightsDatabase')),N'')<>DB_NAME()
 THROW 51440,'Reporting management proof requires runner-owned scratch database.',1;
IF @@TRANCOUNT<>0 THROW 51441,'Run candidate outside a transaction.',1;
BEGIN TRY
 BEGIN TRAN;
 DECLARE @lock int;
 EXEC @lock=sys.sp_getapplock @Resource=N'RptPermissionCatalogue-v1',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=10000;
 IF @lock<0 THROW 51442,'Reporting permission catalogue busy.',1;
 DECLARE @wanted TABLE(Code nvarchar(50) PRIMARY KEY,Title nvarchar(100),SortOrder int);
 INSERT @wanted VALUES(N'REPORT_VIEW',N'View report formats',201),
    (N'REPORT_MANAGE',N'Manage report drafts',202),(N'REPORT_PUBLISH',N'Publish report versions',203),
    (N'REPORT_ASSIGN',N'Assign report defaults',204),(N'REPORT_RETIRE',N'Retire report formats',205),
    (N'REPORT_COMPANY',N'Manage company-wide report scope',206);
 IF (SELECT COUNT(*) FROM dbo.Menu WITH(UPDLOCK,HOLDLOCK) WHERE MenuCode IN(N'SA_INVOICE',N'PO_ORDER') AND IsActive=1)<>2
    THROW 51443,'Active Invoice and PO menus required.',1;
 IF EXISTS(SELECT 1 FROM @wanted w JOIN dbo.Permission p WITH(UPDLOCK,HOLDLOCK) ON p.PermissionCode=w.Code WHERE p.IsActive=0 OR p.PermissionType<>N'Action')
    THROW 51444,'Existing management permission requires explicit review.',1;
 INSERT dbo.Permission(PermissionCode,PermissionName,PermissionType,SortOrder,IsActive,CreatedDate,CreatedBy)
 SELECT w.Code,w.Title,N'Action',w.SortOrder,1,SYSUTCDATETIME(),N'RPTPROOF'
 FROM @wanted w WHERE NOT EXISTS(SELECT 1 FROM dbo.Permission p WITH(UPDLOCK,HOLDLOCK) WHERE p.PermissionCode=w.Code);
 DECLARE @ids TABLE(MenuId int,PermissionId int,SortOrder int,PRIMARY KEY(MenuId,PermissionId));
 INSERT @ids SELECT m.MenuId,p.PermissionId,p.SortOrder FROM @wanted w JOIN dbo.Permission p ON p.PermissionCode=w.Code
 CROSS JOIN dbo.Menu m WHERE m.MenuCode IN(N'SA_INVOICE',N'PO_ORDER') AND m.IsActive=1;
 IF (SELECT COUNT(*) FROM @ids)<>12 THROW 51445,'Management applicability catalogue incomplete.',1;
 IF EXISTS(SELECT 1 FROM @ids i JOIN dbo.MenuPermission mp WITH(UPDLOCK,HOLDLOCK)
    ON mp.MenuId=i.MenuId AND mp.PermissionId=i.PermissionId WHERE mp.IsActive=0)
    THROW 51446,'Inactive management applicability requires review.',1;
 IF EXISTS(SELECT 1 FROM @ids i JOIN dbo.RoleMenuPermission r WITH(UPDLOCK,HOLDLOCK)
    ON r.MenuId=i.MenuId AND r.PermissionId=i.PermissionId AND r.IsAllowed=1
    WHERE NOT EXISTS(SELECT 1 FROM dbo.MenuPermission mp WITH(UPDLOCK,HOLDLOCK) WHERE mp.MenuId=i.MenuId AND mp.PermissionId=i.PermissionId))
    THROW 51447,'Dormant management ALLOW would become applicable; no change made.',1;
 INSERT dbo.MenuPermission(MenuId,PermissionId,SortOrder,IsActive)
 SELECT i.MenuId,i.PermissionId,i.SortOrder,1 FROM @ids i
 WHERE NOT EXISTS(SELECT 1 FROM dbo.MenuPermission mp WITH(UPDLOCK,HOLDLOCK) WHERE mp.MenuId=i.MenuId AND mp.PermissionId=i.PermissionId);
 COMMIT;
END TRY
BEGIN CATCH
 IF XACT_STATE()<>0 ROLLBACK;
 THROW;
END CATCH;
