-- Gate 1 additive metadata only. Run manually against the host business database after backup/review.
-- No application startup migration; no package or company activation is enabled by this script.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF @@TRANCOUNT <> 0 THROW 51200, 'Run extension foundation DDL outside an existing transaction.', 1;
BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @lockResult int;
    EXEC @lockResult=sys.sp_getapplock @Resource=N'ERP_EXTENSION_FOUNDATION_SCHEMA',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=15000;
    IF @lockResult < 0 THROW 51201, 'Extension schema is being installed by another session.', 1;

    IF OBJECT_ID(N'dbo.AdExtensionPackage',N'U') IS NULL
        CREATE TABLE dbo.AdExtensionPackage(
            ExtensionId nvarchar(80) NOT NULL, Version nvarchar(40) NOT NULL,
            HostContractVersion int NOT NULL, PackageStatus nvarchar(20) NOT NULL,
            AssemblyName nvarchar(128) NOT NULL, AssemblyVersion nvarchar(32) NOT NULL,
            AssemblySha256 varchar(64) NOT NULL, RowVersion rowversion NOT NULL,
            CONSTRAINT PK_AdExtensionPackage PRIMARY KEY(ExtensionId,Version),
            CONSTRAINT CK_AdExtensionPackage_Contract CHECK(HostContractVersion > 0),
            CONSTRAINT CK_AdExtensionPackage_Status CHECK(PackageStatus IN (N'INSTALLED',N'APPROVED',N'DISABLED')));
    IF OBJECT_ID(N'dbo.AdExtensionActivation',N'U') IS NULL
        CREATE TABLE dbo.AdExtensionActivation(
            CompanyCode nvarchar(5) NOT NULL, BranchScope nvarchar(5) NOT NULL,
            ExtensionId nvarchar(80) NOT NULL, Version nvarchar(40) NOT NULL,
            IsEnabled bit NOT NULL, RowVersion rowversion NOT NULL,
            CONSTRAINT PK_AdExtensionActivation PRIMARY KEY(CompanyCode,BranchScope,ExtensionId),
            CONSTRAINT FK_AdExtensionActivation_Package FOREIGN KEY(ExtensionId,Version) REFERENCES dbo.AdExtensionPackage(ExtensionId,Version),
            CONSTRAINT CK_AdExtensionActivation_Company CHECK(LEN(CompanyCode) BETWEEN 1 AND 5),
            CONSTRAINT CK_AdExtensionActivation_Branch CHECK(BranchScope=N'*' OR LEN(BranchScope) BETWEEN 1 AND 5));
    IF OBJECT_ID(N'dbo.AdExtensionOperationAudit',N'U') IS NULL
        CREATE TABLE dbo.AdExtensionOperationAudit(
            OperationAuditId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AdExtensionOperationAudit PRIMARY KEY,
            OccurredUtc datetime2 NOT NULL, ActorId nvarchar(100) NOT NULL,
            CompanyCode nvarchar(5) NULL, BranchScope nvarchar(5) NULL, ExtensionId nvarchar(80) NULL,
            PackageVersion nvarchar(40) NULL, Action nvarchar(60) NOT NULL, Outcome nvarchar(20) NOT NULL,
            CorrelationId uniqueidentifier NOT NULL, BeforeStateJson nvarchar(4000) NULL, AfterStateJson nvarchar(4000) NULL);
    IF OBJECT_ID(N'dbo.AdExtensionCacheState',N'U') IS NULL
        CREATE TABLE dbo.AdExtensionCacheState(
            ScopeKey nvarchar(10) NOT NULL CONSTRAINT PK_AdExtensionCacheState PRIMARY KEY,
            CacheVersion bigint NOT NULL, UpdatedUtc datetime2 NOT NULL,
            CONSTRAINT CK_AdExtensionCacheState_Version CHECK(CacheVersion >= 0),
            CONSTRAINT CK_AdExtensionCacheState_Scope CHECK(ScopeKey=N'GLOBAL' OR LEN(ScopeKey) BETWEEN 1 AND 5));

    -- Fail rather than silently using partially installed or incompatible pre-existing tables.
    DECLARE @columns TABLE(TableName sysname,ColumnName sysname,TypeName sysname,MaxLength smallint,Nullable bit);
    INSERT @columns VALUES
        (N'AdExtensionPackage',N'ExtensionId',N'nvarchar',160,0),
        (N'AdExtensionPackage',N'Version',N'nvarchar',80,0),
        (N'AdExtensionPackage',N'HostContractVersion',N'int',4,0),
        (N'AdExtensionPackage',N'PackageStatus',N'nvarchar',40,0),
        (N'AdExtensionPackage',N'AssemblyName',N'nvarchar',256,0),
        (N'AdExtensionPackage',N'AssemblyVersion',N'nvarchar',64,0),
        (N'AdExtensionPackage',N'AssemblySha256',N'varchar',64,0),
        (N'AdExtensionPackage',N'RowVersion',N'timestamp',8,0),
        (N'AdExtensionActivation',N'CompanyCode',N'nvarchar',10,0),
        (N'AdExtensionActivation',N'BranchScope',N'nvarchar',10,0),
        (N'AdExtensionActivation',N'ExtensionId',N'nvarchar',160,0),
        (N'AdExtensionActivation',N'Version',N'nvarchar',80,0),
        (N'AdExtensionActivation',N'IsEnabled',N'bit',1,0),
        (N'AdExtensionActivation',N'RowVersion',N'timestamp',8,0),
        (N'AdExtensionOperationAudit',N'OperationAuditId',N'bigint',8,0),
        (N'AdExtensionOperationAudit',N'OccurredUtc',N'datetime2',8,0),
        (N'AdExtensionOperationAudit',N'ActorId',N'nvarchar',200,0),
        (N'AdExtensionOperationAudit',N'CompanyCode',N'nvarchar',10,1),
        (N'AdExtensionOperationAudit',N'BranchScope',N'nvarchar',10,1),
        (N'AdExtensionOperationAudit',N'ExtensionId',N'nvarchar',160,1),
        (N'AdExtensionOperationAudit',N'PackageVersion',N'nvarchar',80,1),
        (N'AdExtensionOperationAudit',N'Action',N'nvarchar',120,0),
        (N'AdExtensionOperationAudit',N'Outcome',N'nvarchar',40,0),
        (N'AdExtensionOperationAudit',N'CorrelationId',N'uniqueidentifier',16,0),
        (N'AdExtensionOperationAudit',N'BeforeStateJson',N'nvarchar',8000,1),
        (N'AdExtensionOperationAudit',N'AfterStateJson',N'nvarchar',8000,1),
        (N'AdExtensionCacheState',N'ScopeKey',N'nvarchar',20,0),
        (N'AdExtensionCacheState',N'CacheVersion',N'bigint',8,0),
        (N'AdExtensionCacheState',N'UpdatedUtc',N'datetime2',8,0);
    IF EXISTS(SELECT 1 FROM @columns e LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID(N'dbo.'+e.TableName) AND c.name=e.ColumnName
              LEFT JOIN sys.types t ON t.user_type_id=c.user_type_id
              WHERE c.column_id IS NULL OR t.name<>e.TypeName OR c.max_length<>e.MaxLength OR c.is_nullable<>e.Nullable)
        THROW 51202, 'Extension metadata column definition differs from Gate 1. No automatic repair was performed.', 1;
    IF EXISTS(SELECT 1 FROM (SELECT TableName,COUNT(*) Qty FROM @columns GROUP BY TableName) e
              WHERE e.Qty<>(SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.'+e.TableName)))
        THROW 51203, 'Unexpected extension metadata columns: reconcile schema version before installation.', 1;
    IF COLUMNPROPERTY(OBJECT_ID(N'dbo.AdExtensionOperationAudit'),N'OperationAuditId','IsIdentity')<>1
        THROW 51204, 'Extension audit key must be an identity.', 1;

    DECLARE @keys TABLE(TableName sysname,ColumnName sysname,Ordinal int);
    INSERT @keys VALUES
        (N'AdExtensionPackage',N'ExtensionId',1),(N'AdExtensionPackage',N'Version',2),
        (N'AdExtensionActivation',N'CompanyCode',1),(N'AdExtensionActivation',N'BranchScope',2),(N'AdExtensionActivation',N'ExtensionId',3),
        (N'AdExtensionOperationAudit',N'OperationAuditId',1),(N'AdExtensionCacheState',N'ScopeKey',1);
    IF EXISTS(SELECT 1 FROM @keys e WHERE NOT EXISTS(
        SELECT 1 FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
        JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
        WHERE i.object_id=OBJECT_ID(N'dbo.'+e.TableName) AND i.is_primary_key=1 AND ic.key_ordinal=e.Ordinal AND c.name=e.ColumnName))
        OR EXISTS(SELECT 1 FROM (SELECT TableName,COUNT(*) Qty FROM @keys GROUP BY TableName) e WHERE e.Qty<>(
            SELECT COUNT(*) FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
            WHERE i.object_id=OBJECT_ID(N'dbo.'+e.TableName) AND i.is_primary_key=1 AND ic.key_ordinal>0))
        THROW 51205, 'Extension metadata primary key differs from Gate 1.', 1;
    IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE name=N'FK_AdExtensionActivation_Package'
        AND parent_object_id=OBJECT_ID(N'dbo.AdExtensionActivation') AND referenced_object_id=OBJECT_ID(N'dbo.AdExtensionPackage')
        AND delete_referential_action=0 AND is_disabled=0 AND is_not_trusted=0)
        OR (SELECT COUNT(*) FROM sys.foreign_key_columns WHERE constraint_object_id=OBJECT_ID(N'dbo.FK_AdExtensionActivation_Package'))<>2
        OR NOT EXISTS(SELECT 1 FROM sys.foreign_key_columns f JOIN sys.columns p ON p.object_id=f.parent_object_id AND p.column_id=f.parent_column_id
                      JOIN sys.columns r ON r.object_id=f.referenced_object_id AND r.column_id=f.referenced_column_id
                      WHERE f.constraint_object_id=OBJECT_ID(N'dbo.FK_AdExtensionActivation_Package') AND p.name=N'ExtensionId' AND r.name=N'ExtensionId')
        OR NOT EXISTS(SELECT 1 FROM sys.foreign_key_columns f JOIN sys.columns p ON p.object_id=f.parent_object_id AND p.column_id=f.parent_column_id
                      JOIN sys.columns r ON r.object_id=f.referenced_object_id AND r.column_id=f.referenced_column_id
                      WHERE f.constraint_object_id=OBJECT_ID(N'dbo.FK_AdExtensionActivation_Package') AND p.name=N'Version' AND r.name=N'Version')
        THROW 51206, 'Extension activation package FK is missing or incompatible.', 1;

    IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.AdExtensionActivation') AND name=N'IX_AdExtensionActivation_Package')
        CREATE INDEX IX_AdExtensionActivation_Package ON dbo.AdExtensionActivation(ExtensionId,Version);
    IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.AdExtensionOperationAudit') AND name=N'IX_AdExtensionOperationAudit_CompanyUtc')
        CREATE INDEX IX_AdExtensionOperationAudit_CompanyUtc ON dbo.AdExtensionOperationAudit(CompanyCode,OccurredUtc);
    IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.AdExtensionOperationAudit') AND name=N'IX_AdExtensionOperationAudit_Correlation')
        CREATE INDEX IX_AdExtensionOperationAudit_Correlation ON dbo.AdExtensionOperationAudit(CorrelationId);

    EXEC(N'CREATE OR ALTER TRIGGER dbo.TR_AdExtensionOperationAudit_Immutable
          ON dbo.AdExtensionOperationAudit INSTEAD OF UPDATE, DELETE AS
          BEGIN SET NOCOUNT ON; THROW 51207, ''Extension operation audit is immutable; append a new event.'', 1; END;');
    IF NOT EXISTS(SELECT 1 FROM dbo.AdExtensionCacheState WITH(UPDLOCK,HOLDLOCK) WHERE ScopeKey=N'GLOBAL')
        INSERT dbo.AdExtensionCacheState(ScopeKey,CacheVersion,UpdatedUtc) VALUES(N'GLOBAL',0,SYSUTCDATETIME());
    COMMIT TRANSACTION;
    SELECT N'PASS - extension foundation metadata installed; no activation enabled' AS Result;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
