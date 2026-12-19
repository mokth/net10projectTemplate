-- Gate 5B. Manual DBA prerequisite for every database running the new shared binaries.
-- Do not run on a live ERP database during coding-only acceptance. No activation, backfill or business-table alteration.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF @@TRANCOUNT <> 0 THROW 51320, 'Run PO custom field DDL outside an existing transaction.', 1;
BEGIN TRY
 BEGIN TRANSACTION;
 DECLARE @r int;
 EXEC @r=sys.sp_getapplock @Resource=N'ERP_EXTENSION_FOUNDATION_SCHEMA',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=15000;
 IF @r<0 THROW 51321, 'Extension schema installation is busy.',1;
 IF OBJECT_ID(N'dbo.POOrder',N'U') IS NULL THROW 51322, 'Install the PO revision schema first.',1;
 DECLARE @owner TABLE (name sysname, typ sysname, len smallint, ordinal int);
 INSERT @owner VALUES (N'CompanyCode',N'nvarchar',20,1),(N'BranchCode',N'nvarchar',20,2),(N'PONo',N'nvarchar',60,3),(N'PORelNo',N'smallint',2,4);
 IF EXISTS(SELECT 1 FROM @owner e WHERE NOT EXISTS(SELECT 1 FROM sys.columns c
    JOIN sys.index_columns k ON k.object_id=c.object_id AND k.column_id=c.column_id AND k.key_ordinal=e.ordinal
    JOIN sys.indexes i ON i.object_id=k.object_id AND i.index_id=k.index_id AND i.is_primary_key=1
    WHERE c.object_id=OBJECT_ID(N'dbo.POOrder') AND c.name=e.name AND TYPE_NAME(c.user_type_id)=e.typ
      AND c.max_length=e.len AND c.is_nullable=0 AND (c.collation_name IS NULL OR c.collation_name=CONVERT(sysname,DATABASEPROPERTYEX(DB_NAME(),'Collation')))))
    OR (SELECT COUNT(*) FROM sys.index_columns k JOIN sys.indexes i ON i.object_id=k.object_id AND i.index_id=k.index_id
        WHERE i.object_id=OBJECT_ID(N'dbo.POOrder') AND i.is_primary_key=1 AND k.key_ordinal>0)<>4
    THROW 51323, 'Unexpected POOrder revision key or collation; review with DBA.',1;
 IF OBJECT_ID(N'dbo.AdPoExtensionFieldValue',N'U') IS NULL
 CREATE TABLE dbo.AdPoExtensionFieldValue(
    CompanyCode nvarchar(10) NOT NULL, BranchCode nvarchar(10) NOT NULL, PONo nvarchar(30) NOT NULL, PORelNo smallint NOT NULL,
    ExtensionId nvarchar(80) NOT NULL, FieldId nvarchar(60) NOT NULL, PackageVersion nvarchar(40) NOT NULL,
    CatalogueSha256 varchar(64) NOT NULL, BehaviorVersion int NOT NULL, Label nvarchar(100) NOT NULL, Kind varchar(10) NOT NULL,
    TextValue nvarchar(200) NULL, BooleanValue bit NULL, DateValue date NULL, DecimalValue decimal(18,4) NULL,
    CreatedBy nvarchar(100) NOT NULL, CreatedUtc datetime2 NOT NULL, ModifiedBy nvarchar(100) NOT NULL, ModifiedUtc datetime2 NOT NULL,
    CONSTRAINT PK_AdPoExtensionFieldValue PRIMARY KEY (CompanyCode,BranchCode,PONo,PORelNo,ExtensionId,FieldId),
    CONSTRAINT FK_AdPoExtensionFieldValue_POOrder FOREIGN KEY (CompanyCode,BranchCode,PONo,PORelNo)
       REFERENCES dbo.POOrder(CompanyCode,BranchCode,PONo,PORelNo) ON DELETE CASCADE,
    CONSTRAINT CK_AdPoExtensionFieldValue_Type CHECK(
       ([Kind]='Text' AND TextValue IS NOT NULL AND BooleanValue IS NULL AND DateValue IS NULL AND DecimalValue IS NULL) OR
       ([Kind]='Boolean' AND TextValue IS NULL AND BooleanValue IS NOT NULL AND DateValue IS NULL AND DecimalValue IS NULL) OR
       ([Kind]='Date' AND TextValue IS NULL AND BooleanValue IS NULL AND DateValue IS NOT NULL AND DecimalValue IS NULL) OR
       ([Kind]='Decimal' AND TextValue IS NULL AND BooleanValue IS NULL AND DateValue IS NULL AND DecimalValue IS NOT NULL)),
    CONSTRAINT CK_AdPoExtensionFieldValue_Behavior CHECK(BehaviorVersion > 0 AND PORelNo > 0));
 DECLARE @id int=OBJECT_ID(N'dbo.AdPoExtensionFieldValue');
 DECLARE @expected TABLE(name sysname, typ sysname, len smallint, nullable bit);
 INSERT @expected VALUES (N'CompanyCode',N'nvarchar',20,0),(N'BranchCode',N'nvarchar',20,0),(N'PONo',N'nvarchar',60,0),(N'PORelNo',N'smallint',2,0),
   (N'ExtensionId',N'nvarchar',160,0),(N'FieldId',N'nvarchar',120,0),(N'PackageVersion',N'nvarchar',80,0),(N'CatalogueSha256',N'varchar',64,0),
   (N'BehaviorVersion',N'int',4,0),(N'Label',N'nvarchar',200,0),(N'Kind',N'varchar',10,0),(N'TextValue',N'nvarchar',400,1),
   (N'BooleanValue',N'bit',1,1),(N'DateValue',N'date',3,1),(N'DecimalValue',N'decimal',9,1),
   (N'CreatedBy',N'nvarchar',200,0),(N'CreatedUtc',N'datetime2',8,0),(N'ModifiedBy',N'nvarchar',200,0),(N'ModifiedUtc',N'datetime2',8,0);
 IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=@id)<>(SELECT COUNT(*) FROM @expected)
    OR EXISTS(SELECT 1 FROM @expected e WHERE NOT EXISTS(SELECT 1 FROM sys.columns c WHERE c.object_id=@id AND c.name=e.name
        AND TYPE_NAME(c.user_type_id)=e.typ AND c.max_length=e.len AND c.is_nullable=e.nullable
        AND (c.name<>N'DecimalValue' OR (c.precision=18 AND c.scale=4))
        AND (c.collation_name IS NULL OR c.collation_name=CONVERT(sysname,DATABASEPROPERTYEX(DB_NAME(),'Collation')))))
   THROW 51324, 'Incompatible PO field table; do not modify it automatically.',1;
 DECLARE @keys TABLE(name sysname,pos int);
 INSERT @keys SELECT name,ordinal FROM @owner;
 INSERT @keys VALUES (N'ExtensionId',5),(N'FieldId',6);
 IF EXISTS(SELECT 1 FROM @keys e WHERE NOT EXISTS(SELECT 1 FROM sys.indexes i JOIN sys.index_columns k ON i.object_id=k.object_id AND i.index_id=k.index_id
     JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE i.object_id=@id AND i.is_primary_key=1 AND i.is_disabled=0
     AND c.name=e.name AND k.key_ordinal=e.pos))
    OR (SELECT COUNT(*) FROM sys.indexes i JOIN sys.index_columns k ON i.object_id=k.object_id AND i.index_id=k.index_id WHERE i.object_id=@id AND i.is_primary_key=1 AND k.key_ordinal>0)<>6
    THROW 51325, 'PO field key is incompatible.',1;
 DECLARE @fk int=OBJECT_ID(N'dbo.FK_AdPoExtensionFieldValue_POOrder');
 IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE object_id=@fk AND parent_object_id=@id AND referenced_object_id=OBJECT_ID(N'dbo.POOrder')
        AND delete_referential_action=1 AND update_referential_action=0 AND is_disabled=0 AND is_not_trusted=0)
    OR (SELECT COUNT(*) FROM sys.foreign_key_columns WHERE constraint_object_id=@fk)<>4
    OR EXISTS(SELECT 1 FROM @owner e WHERE NOT EXISTS(SELECT 1 FROM sys.foreign_key_columns f
        JOIN sys.columns a ON a.object_id=f.parent_object_id AND a.column_id=f.parent_column_id
        JOIN sys.columns b ON b.object_id=f.referenced_object_id AND b.column_id=f.referenced_column_id
        WHERE f.constraint_object_id=@fk AND f.constraint_column_id=e.ordinal AND a.name=e.name AND b.name=e.name))
    THROW 51326, 'PO field revision FK is incompatible.',1;
 IF (SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id=@id AND is_disabled=0 AND is_not_trusted=0
     AND name IN(N'CK_AdPoExtensionFieldValue_Type',N'CK_AdPoExtensionFieldValue_Behavior'))<>2
    THROW 51327, 'PO field type/behavior check constraints missing or untrusted.',1;
 COMMIT;
END TRY
BEGIN CATCH
 IF XACT_STATE()<>0 ROLLBACK;
 THROW;
END CATCH;
