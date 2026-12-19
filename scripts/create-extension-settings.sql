-- Gate 2 only. Apply manually after create-extension-foundation.sql in the SAME host business DB.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF @@TRANCOUNT<>0 THROW 51250, 'Run extension settings DDL outside an existing transaction.',1;
BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @lockResult int;
    EXEC @lockResult=sys.sp_getapplock @Resource=N'ERP_EXTENSION_FOUNDATION_SCHEMA',
        @LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=15000;
    IF @lockResult<0 THROW 51251, 'Extension schema installation is busy.',1;
    IF OBJECT_ID(N'dbo.AdExtensionPackage',N'U') IS NULL OR OBJECT_ID(N'dbo.AdExtensionCacheState',N'U') IS NULL
        THROW 51252, 'Install extension foundation metadata first.',1;
    IF OBJECT_ID(N'dbo.AdExtensionSetting',N'U') IS NULL
        CREATE TABLE dbo.AdExtensionSetting(
            CompanyCode nvarchar(5) NOT NULL, BranchScope nvarchar(5) NOT NULL,
            ExtensionId nvarchar(80) NOT NULL, SettingKey nvarchar(80) NOT NULL,
            Version nvarchar(40) NOT NULL, Value nvarchar(1000) NOT NULL, RowVersion rowversion NOT NULL,
            CONSTRAINT PK_AdExtensionSetting PRIMARY KEY(CompanyCode,BranchScope,ExtensionId,SettingKey),
            CONSTRAINT FK_AdExtensionSetting_Package FOREIGN KEY(ExtensionId,Version)
                REFERENCES dbo.AdExtensionPackage(ExtensionId,Version),
            CONSTRAINT CK_AdExtensionSetting_Company CHECK(LEN(CompanyCode) BETWEEN 1 AND 5),
            CONSTRAINT CK_AdExtensionSetting_Branch CHECK(BranchScope=N'*' OR LEN(BranchScope) BETWEEN 1 AND 5));
    DECLARE @expected TABLE(ColumnName sysname,TypeName sysname,MaxLength smallint,Ordinal int);
    INSERT @expected VALUES (N'CompanyCode',N'nvarchar',10,1),(N'BranchScope',N'nvarchar',10,2),
        (N'ExtensionId',N'nvarchar',160,3),(N'SettingKey',N'nvarchar',160,4),
        (N'Version',N'nvarchar',80,NULL),(N'Value',N'nvarchar',2000,NULL),(N'RowVersion',N'timestamp',8,NULL);
    IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.AdExtensionSetting'))<>7
        OR EXISTS(SELECT 1 FROM @expected e LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID(N'dbo.AdExtensionSetting') AND c.name=e.ColumnName
            LEFT JOIN sys.types t ON t.user_type_id=c.user_type_id
            WHERE c.column_id IS NULL OR c.is_nullable<>0 OR c.max_length<>e.MaxLength OR t.name<>e.TypeName)
        THROW 51253, 'Existing extension settings columns are incompatible; no repair was performed.',1;
    IF EXISTS(SELECT 1 FROM @expected e WHERE e.Ordinal IS NOT NULL AND NOT EXISTS(
        SELECT 1 FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
        JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
        WHERE i.object_id=OBJECT_ID(N'dbo.AdExtensionSetting') AND i.is_primary_key=1 AND ic.key_ordinal=e.Ordinal AND c.name=e.ColumnName))
        OR (SELECT COUNT(*) FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
            WHERE i.object_id=OBJECT_ID(N'dbo.AdExtensionSetting') AND i.is_primary_key=1 AND ic.key_ordinal>0)<>4
        THROW 51254, 'Existing extension settings key is incompatible.',1;
    IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE name=N'FK_AdExtensionSetting_Package'
        AND parent_object_id=OBJECT_ID(N'dbo.AdExtensionSetting') AND referenced_object_id=OBJECT_ID(N'dbo.AdExtensionPackage')
        AND delete_referential_action=0 AND update_referential_action=0 AND is_disabled=0 AND is_not_trusted=0)
        OR (SELECT COUNT(*) FROM sys.foreign_key_columns WHERE constraint_object_id=OBJECT_ID(N'dbo.FK_AdExtensionSetting_Package'))<>2
        OR EXISTS(SELECT 1 FROM sys.foreign_key_columns f JOIN sys.columns p ON p.object_id=f.parent_object_id AND p.column_id=f.parent_column_id
            JOIN sys.columns r ON r.object_id=f.referenced_object_id AND r.column_id=f.referenced_column_id
            WHERE f.constraint_object_id=OBJECT_ID(N'dbo.FK_AdExtensionSetting_Package') AND
                NOT ((p.name=N'ExtensionId' AND r.name=N'ExtensionId') OR (p.name=N'Version' AND r.name=N'Version')))
        THROW 51255, 'Existing extension settings package FK is incompatible.',1;
    IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.AdExtensionSetting') AND name=N'IX_AdExtensionSetting_Package')
        CREATE INDEX IX_AdExtensionSetting_Package ON dbo.AdExtensionSetting(ExtensionId,Version);
    COMMIT;
    SELECT N'PASS - extension settings installed; no packages or companies enabled' AS Result;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
