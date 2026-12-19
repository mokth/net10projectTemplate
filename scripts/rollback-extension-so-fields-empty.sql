-- Gate 5A EMPTY ONLY. Normal rollback preserves the table. Stop every ERP writer first;
-- operator must separately attest maintenance isolation in this same DBA session:
-- EXEC sys.sp_set_session_context @key=N'Gate5A_MaintenanceConfirmed', @value=1;
SET XACT_ABORT ON;
IF @@TRANCOUNT<>0 OR ISNULL(TRY_CONVERT(int,SESSION_CONTEXT(N'Gate5A_MaintenanceConfirmed')),0)<>1
    THROW 51310, 'Stop all ERP writers and explicitly confirm maintenance isolation.',1;
BEGIN TRY
 BEGIN TRANSACTION;
 DECLARE @r int;
 EXEC @r=sys.sp_getapplock @Resource=N'ERP_EXTENSION_FOUNDATION_SCHEMA',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=15000;
 IF @r<0 THROW 51311, 'Extension schema is in use.',1;
 IF OBJECT_ID(N'dbo.AdExtensionSetting',N'U') IS NOT NULL
  EXEC(N'IF EXISTS(SELECT 1 FROM dbo.AdExtensionSetting WITH(TABLOCKX,HOLDLOCK) WHERE SettingKey=N''so-header-fields.enabled'' AND Value=N''true'') THROW 51312, ''SO custom field setting is enabled. Preserve table.'',1;');
 IF OBJECT_ID(N'dbo.AdSoExtensionFieldValue',N'U') IS NOT NULL
  EXEC(N'IF EXISTS(SELECT 1 FROM dbo.AdSoExtensionFieldValue WITH(TABLOCKX,HOLDLOCK)) THROW 51313, ''SO custom field values exist. Preserve table and compatible binaries.'',1;');
 DROP TABLE IF EXISTS dbo.AdSoExtensionFieldValue;
 COMMIT;
END TRY
BEGIN CATCH
 IF XACT_STATE()<>0 ROLLBACK;
 THROW;
END CATCH;
