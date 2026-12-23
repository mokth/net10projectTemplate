-- Gate 4 standalone guarded pages. Additive; no menus, bindings or activations seeded.
SET NOCOUNT ON; SET XACT_ABORT ON;
IF @@TRANCOUNT<>0 THROW 51270, 'Run page metadata DDL outside a transaction.',1;
BEGIN TRY
 BEGIN TRANSACTION;
 DECLARE @r int;
 EXEC @r=sys.sp_getapplock @Resource=N'ERP_EXTENSION_FOUNDATION_SCHEMA',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=15000;
 IF @r<0 THROW 51271, 'Extension schema installation is busy.',1;
 IF OBJECT_ID(N'dbo.AdExtensionSetting',N'U') IS NULL OR OBJECT_ID(N'dbo.Menu',N'U') IS NULL OR OBJECT_ID(N'dbo.AdExtensionCacheState',N'U') IS NULL
  THROW 51272, 'Install prior extension metadata and standard Menu schema first.',1;
 IF OBJECT_ID(N'dbo.AdExtensionMenuOwnership',N'U') IS NULL
 CREATE TABLE dbo.AdExtensionMenuOwnership(
  MenuId int NOT NULL CONSTRAINT PK_AdExtensionMenuOwnership PRIMARY KEY,
  ExtensionId nvarchar(80) NOT NULL, Version nvarchar(40) NOT NULL, SourceDefinitionId nvarchar(80) NOT NULL,
  CONSTRAINT FK_AdExtensionMenuOwnership_Menu FOREIGN KEY (MenuId) REFERENCES dbo.Menu(MenuId),
  CONSTRAINT UX_AdExtensionMenuOwnership_Definition UNIQUE (ExtensionId,SourceDefinitionId));
 IF OBJECT_ID(N'dbo.AdCompanyPageBinding',N'U') IS NULL
 CREATE TABLE dbo.AdCompanyPageBinding(
  CompanyCode nvarchar(5) NOT NULL, BranchScope nvarchar(5) NOT NULL, LogicalMenuCode nvarchar(50) NOT NULL,
  ScreenKind nvarchar(8) NOT NULL, ExtensionId nvarchar(80) NOT NULL, PageId nvarchar(80) NOT NULL,
  BehaviorVersion int NOT NULL, IsEnabled bit NOT NULL, RowVersion rowversion NOT NULL,
  CONSTRAINT PK_AdCompanyPageBinding PRIMARY KEY(CompanyCode,BranchScope,LogicalMenuCode,ScreenKind),
  CONSTRAINT CK_AdCompanyPageBinding_Company CHECK(LEN(CompanyCode) BETWEEN 1 AND 5 AND CompanyCode<>N'*'),
  CONSTRAINT CK_AdCompanyPageBinding_Branch CHECK(BranchScope=N'*' OR LEN(BranchScope) BETWEEN 1 AND 5),
  CONSTRAINT CK_AdCompanyPageBinding_Kind CHECK(ScreenKind IN (N'PAGE',N'LIST',N'ENTRY')),
  CONSTRAINT CK_AdCompanyPageBinding_Version CHECK(BehaviorVersion>0));
 DECLARE @expected TABLE(TableName sysname, ColumnName sysname, TypeName sysname, Bytes smallint, KeyOrdinal int NULL);
 INSERT @expected VALUES
 (N'AdExtensionMenuOwnership',N'MenuId',N'int',4,1),(N'AdExtensionMenuOwnership',N'ExtensionId',N'nvarchar',160,NULL),
 (N'AdExtensionMenuOwnership',N'Version',N'nvarchar',80,NULL),(N'AdExtensionMenuOwnership',N'SourceDefinitionId',N'nvarchar',160,NULL),
 (N'AdCompanyPageBinding',N'CompanyCode',N'nvarchar',10,1),(N'AdCompanyPageBinding',N'BranchScope',N'nvarchar',10,2),
 (N'AdCompanyPageBinding',N'LogicalMenuCode',N'nvarchar',100,3),(N'AdCompanyPageBinding',N'ScreenKind',N'nvarchar',16,4),
 (N'AdCompanyPageBinding',N'ExtensionId',N'nvarchar',160,NULL),(N'AdCompanyPageBinding',N'PageId',N'nvarchar',160,NULL),
 (N'AdCompanyPageBinding',N'BehaviorVersion',N'int',4,NULL),(N'AdCompanyPageBinding',N'IsEnabled',N'bit',1,NULL),
 (N'AdCompanyPageBinding',N'RowVersion',N'timestamp',8,NULL);
 IF EXISTS(SELECT 1 FROM @expected e LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID(N'dbo.'+e.TableName) AND c.name=e.ColumnName
  LEFT JOIN sys.types t ON t.user_type_id=c.user_type_id WHERE c.column_id IS NULL OR c.max_length<>e.Bytes OR c.is_nullable<>0 OR t.name<>e.TypeName)
  OR (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.AdExtensionMenuOwnership'))<>4
  OR (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.AdCompanyPageBinding'))<>9
  THROW 51273, 'Existing page metadata columns are incompatible; no repair performed.',1;
 IF EXISTS(SELECT 1 FROM @expected e WHERE e.KeyOrdinal IS NOT NULL AND NOT EXISTS(
  SELECT 1 FROM sys.indexes i JOIN sys.index_columns ic ON i.object_id=ic.object_id AND i.index_id=ic.index_id
  JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
  WHERE i.object_id=OBJECT_ID(N'dbo.'+e.TableName) AND i.is_primary_key=1 AND ic.key_ordinal=e.KeyOrdinal AND c.name=e.ColumnName))
  OR (SELECT COUNT(*) FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id=ic.object_id AND i.index_id=ic.index_id WHERE i.object_id=OBJECT_ID(N'dbo.AdCompanyPageBinding') AND i.is_primary_key=1 AND ic.key_ordinal>0)<>4
  OR (SELECT COUNT(*) FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id=ic.object_id AND i.index_id=ic.index_id WHERE i.object_id=OBJECT_ID(N'dbo.AdExtensionMenuOwnership') AND i.is_primary_key=1 AND ic.key_ordinal>0)<>1
  THROW 51274, 'Existing page metadata primary key is incompatible.',1;
 IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns fc ON fc.constraint_object_id=f.object_id
  JOIN sys.columns a ON a.object_id=fc.parent_object_id AND a.column_id=fc.parent_column_id
  JOIN sys.columns b ON b.object_id=fc.referenced_object_id AND b.column_id=fc.referenced_column_id
  WHERE f.parent_object_id=OBJECT_ID(N'dbo.AdExtensionMenuOwnership') AND f.referenced_object_id=OBJECT_ID(N'dbo.Menu')
  AND a.name=N'MenuId' AND b.name=N'MenuId' AND f.delete_referential_action=0 AND f.is_disabled=0 AND f.is_not_trusted=0)
  OR NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.AdExtensionMenuOwnership') AND name=N'UX_AdExtensionMenuOwnership_Definition' AND is_unique=1 AND is_disabled=0)
  THROW 51276, 'Existing menu ownership keys are incompatible.',1;
 COMMIT;
 SELECT N'PASS - standalone page metadata installed; no page activated' AS Result;
END TRY
BEGIN CATCH
 IF XACT_STATE()<>0 ROLLBACK;
 THROW;
END CATCH;
