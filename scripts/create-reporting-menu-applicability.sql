-- Candidate report menu applicability only; not a production migration or a role grant.
-- Installer must refuse a dormant ALLOW rather than silently activate it.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DB_NAME() NOT LIKE N'RptGate0[_]%' OR LEN(DB_NAME())<>41
 OR SUBSTRING(DB_NAME(),10,32) COLLATE Latin1_General_100_BIN2 LIKE N'%[^0-9a-f]%'
 OR ISNULL(CONVERT(nvarchar(41),SESSION_CONTEXT(N'RptPhase2ReportRightsDatabase')),N'')<>DB_NAME()
 THROW 51430,'Reporting permission proof requires runner-owned scratch database.',1;
IF @@TRANCOUNT<>0 THROW 51431,'Run candidate outside a transaction.',1;
BEGIN TRY
 BEGIN TRAN;
 DECLARE @lock int;
 EXEC @lock=sys.sp_getapplock @Resource=N'RptPermissionCatalogue-v1',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=10000;
 IF @lock<0 THROW 51432,'Reporting permission catalogue busy.',1;
 DECLARE @wanted TABLE(MenuCode nvarchar(32),PermissionCode nvarchar(32),PRIMARY KEY(MenuCode,PermissionCode));
 INSERT @wanted VALUES(N'SA_INVOICE',N'PRINT'),(N'SA_INVOICE',N'EXPORT'),(N'SA_INVOICE',N'VIEW_PRICE'),
    (N'PO_ORDER',N'PRINT'),(N'PO_ORDER',N'EXPORT'),(N'PO_ORDER',N'VIEW_COST');
 DECLARE @ids TABLE(MenuId int,PermissionId int,SortOrder int,PRIMARY KEY(MenuId,PermissionId));
 INSERT @ids
 SELECT m.MenuId,p.PermissionId,p.SortOrder FROM @wanted w
 JOIN dbo.Menu m WITH(UPDLOCK,HOLDLOCK) ON m.MenuCode=w.MenuCode AND m.IsActive=1
 JOIN dbo.Permission p WITH(UPDLOCK,HOLDLOCK) ON p.PermissionCode=w.PermissionCode AND p.IsActive=1;
 IF (SELECT COUNT(*) FROM @ids)<>6 THROW 51433,'Required active menu/permission catalogue missing.',1;
 IF EXISTS(SELECT 1 FROM @ids i JOIN dbo.MenuPermission mp WITH(UPDLOCK,HOLDLOCK)
    ON mp.MenuId=i.MenuId AND mp.PermissionId=i.PermissionId WHERE mp.IsActive=0)
    THROW 51434,'Inactive applicability requires explicit review; not reactivated.',1;
 IF EXISTS(SELECT 1 FROM @ids i JOIN dbo.RoleMenuPermission r WITH(UPDLOCK,HOLDLOCK)
    ON r.MenuId=i.MenuId AND r.PermissionId=i.PermissionId AND r.IsAllowed=1
    WHERE NOT EXISTS(SELECT 1 FROM dbo.MenuPermission mp WITH(UPDLOCK,HOLDLOCK)
       WHERE mp.MenuId=i.MenuId AND mp.PermissionId=i.PermissionId))
    THROW 51435,'Dormant role allow would become applicable; no change made.',1;
 INSERT dbo.MenuPermission(MenuId,PermissionId,SortOrder,IsActive)
 SELECT i.MenuId,i.PermissionId,i.SortOrder,1 FROM @ids i
 WHERE NOT EXISTS(SELECT 1 FROM dbo.MenuPermission mp WITH(UPDLOCK,HOLDLOCK)
   WHERE mp.MenuId=i.MenuId AND mp.PermissionId=i.PermissionId);
 COMMIT;
END TRY
BEGIN CATCH
 IF XACT_STATE()<>0 ROLLBACK;
 THROW;
END CATCH;
