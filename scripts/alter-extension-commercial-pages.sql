-- Gate 4A metadata upgrade. Run only on explicitly authorized test/deployment catalog.
-- Existing existing PAGE rows are preserved. No bindings or activations seeded.
SET NOCOUNT ON; SET XACT_ABORT ON;
IF @@TRANCOUNT<>0 THROW 51280, 'Run commercial page metadata DDL outside a transaction.',1;
BEGIN TRY
 BEGIN TRANSACTION;
 DECLARE @r int;
 EXEC @r=sys.sp_getapplock @Resource=N'ERP_EXTENSION_FOUNDATION_SCHEMA', @LockMode=N'Exclusive', @LockOwner=N'Transaction', @LockTimeout=15000;
 IF @r<0 THROW 51281, 'Extension schema installation is busy.',1;
 IF OBJECT_ID(N'dbo.AdCompanyPageBinding',N'U') IS NULL THROW 51282, 'Install Gate 4 metadata first.',1;
 IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'dbo.AdCompanyPageBinding') AND name=N'CK_AdCompanyPageBinding_Kind' AND is_disabled=0 AND is_not_trusted=0)
  THROW 51283, 'Expected trusted page-kind constraint is absent.',1;
 IF EXISTS(SELECT 1 FROM dbo.AdCompanyPageBinding WHERE ScreenKind NOT IN (N'PAGE',N'LIST',N'ENTRY'))
  THROW 51284, 'Unexpected existing screen kind; no repair performed.',1;
 ALTER TABLE dbo.AdCompanyPageBinding DROP CONSTRAINT CK_AdCompanyPageBinding_Kind;
 ALTER TABLE dbo.AdCompanyPageBinding WITH CHECK ADD CONSTRAINT CK_AdCompanyPageBinding_Kind CHECK(ScreenKind IN (N'PAGE',N'LIST',N'ENTRY'));
 COMMIT;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK;
 THROW;
END CATCH;
