-- Empty-only Gate 4 teardown. Normal release recovery preserves menu ownership, bindings and audit.
SET XACT_ABORT ON;
IF @@TRANCOUNT<>0 THROW 51280, 'Run page teardown outside a transaction.',1;
BEGIN TRY
 BEGIN TRANSACTION;
 DECLARE @r int;
 EXEC @r=sys.sp_getapplock @Resource=N'ERP_EXTENSION_FOUNDATION_SCHEMA',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=15000;
 IF @r<0 THROW 51281, 'Extension schema is in use.',1;
 IF OBJECT_ID(N'dbo.AdCompanyPageBinding',N'U') IS NOT NULL
  EXEC(N'IF EXISTS(SELECT 1 FROM dbo.AdCompanyPageBinding WITH(TABLOCKX,HOLDLOCK)) THROW 51282, ''Page binding history exists. Preserve metadata.'',1;');
 IF OBJECT_ID(N'dbo.AdExtensionMenuOwnership',N'U') IS NOT NULL
  EXEC(N'IF EXISTS(SELECT 1 FROM dbo.AdExtensionMenuOwnership WITH(TABLOCKX,HOLDLOCK)) THROW 51283, ''Menu ownership history exists. Preserve metadata.'',1;');
 DROP TABLE IF EXISTS dbo.AdCompanyPageBinding;
 DROP TABLE IF EXISTS dbo.AdExtensionMenuOwnership;
 COMMIT;
END TRY
BEGIN CATCH
 IF XACT_STATE()<>0 ROLLBACK;
 THROW;
END CATCH;
