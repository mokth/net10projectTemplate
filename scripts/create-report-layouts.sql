-- Central report layout schema. Run manually, never at app startup.
-- Default: the existing runner-owned scratch mode only.
-- For an explicitly selected ERP database, set @ExpectedDatabase to its exact
-- name. Review mode rolls everything back; set @Apply=1 only after approval.
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @ExpectedDatabase sysname = NULL;
DECLARE @Apply bit = 0;
DECLARE @Scratch bit = CASE WHEN DB_NAME() LIKE N'RptPoPhase0[_]%' AND LEN(DB_NAME()) = 44
   AND SUBSTRING(DB_NAME(),13,32) COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^0-9a-f]%'
   AND ISNULL(CONVERT(nvarchar(128),SESSION_CONTEXT(N'RptLayoutSchemaDatabase')),N'') = DB_NAME()
    THEN 1 ELSE 0 END;
IF @Scratch=0 AND (@ExpectedDatabase IS NULL OR DB_ID()<=4 OR @ExpectedDatabase COLLATE Latin1_General_100_BIN2 <> DB_NAME() COLLATE Latin1_General_100_BIN2)
    THROW 51600, 'Select the exact intended ERP database explicitly before running.', 1;
IF @@TRANCOUNT <> 0 THROW 51601, 'Install outside a transaction.', 1;
IF NOT EXISTS (SELECT 1 FROM sys.columns c WHERE c.object_id=OBJECT_ID(N'dbo.Company',N'U')
    AND c.name=N'CompanyCode' AND TYPE_NAME(c.user_type_id)=N'nvarchar' AND c.max_length=10
    AND c.collation_name=CONVERT(sysname,DATABASEPROPERTYEX(DB_NAME(),'Collation')))
    THROW 51602, 'CompanyCode scope schema differs from reviewed mapping.', 1;

BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @lock int, @install bit=0;
    EXEC @lock=sys.sp_getapplock @Resource=N'CentralReportLayoutSchema-v1',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=10000;
    IF @lock<0 THROW 51603, 'Report layout installation busy.', 1;
    IF OBJECT_ID(N'dbo.AdReportLayout',N'U') IS NULL
    BEGIN
        IF OBJECT_ID(N'dbo.AdReportLayout') IS NOT NULL OR OBJECT_ID(N'dbo.AdReportLayoutVersion') IS NOT NULL
           OR OBJECT_ID(N'dbo.AdReportLayoutEvent') IS NOT NULL
            THROW 51604, 'Partial or divergent report layout schema.', 1;
        SET @install=1;
        CREATE TABLE dbo.AdReportLayout(
            CompanyCode nvarchar(5) COLLATE DATABASE_DEFAULT NOT NULL,
            LayoutId uniqueidentifier NOT NULL,
            ScopeKey nvarchar(7) COLLATE DATABASE_DEFAULT NOT NULL,
            Kind char(1) COLLATE Latin1_General_100_BIN2 NOT NULL,
            Module nvarchar(20) COLLATE Latin1_General_100_BIN2 NOT NULL,
            TargetKey nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
            Name nvarchar(100) COLLATE Latin1_General_100_CI_AS_SC NOT NULL,
            NextVersion int NOT NULL CONSTRAINT DF_AdReportLayout_Next DEFAULT(1),
            CreatedByUid int NOT NULL,
            CreatedUtc datetime2(3) NOT NULL CONSTRAINT DF_AdReportLayout_Created DEFAULT SYSUTCDATETIME(),
            RowVersion rowversion NOT NULL,
            CONSTRAINT PK_AdReportLayout PRIMARY KEY(CompanyCode,LayoutId),
            CONSTRAINT UQ_AdReportLayout_Name UNIQUE(CompanyCode,ScopeKey,Kind,Module,TargetKey,Name),
            CONSTRAINT CK_AdReportLayout_Scope CHECK(LEN(CompanyCode)>0 AND DATALENGTH(CompanyCode)=DATALENGTH(TRIM(CompanyCode)) AND
                ((ScopeKey COLLATE Latin1_General_100_BIN2=N'C:' AND DATALENGTH(ScopeKey)=4) OR
                 (LEFT(ScopeKey,2) COLLATE Latin1_General_100_BIN2=N'B:' AND LEN(ScopeKey) BETWEEN 3 AND 7 AND
                  DATALENGTH(SUBSTRING(ScopeKey,3,5))=DATALENGTH(TRIM(SUBSTRING(ScopeKey,3,5)))))),
            CONSTRAINT CK_AdReportLayout_Identity CHECK(Kind IN('T','D') AND Module IN(N'Inventory',N'Sales',N'Procurement',N'Production',N'QA',N'SubCon',N'Admin')
                AND LEN(TargetKey)>0 AND DATALENGTH(TargetKey)=DATALENGTH(TRIM(TargetKey))
                AND LEN(Name)>0 AND DATALENGTH(Name)=DATALENGTH(TRIM(Name)) AND NextVersion>0 AND CreatedByUid>0
                AND LayoutId<>'00000000-0000-0000-0000-000000000000'));
        CREATE INDEX IX_AdReportLayout_Target ON dbo.AdReportLayout(CompanyCode,Kind,Module,TargetKey,ScopeKey);

        CREATE TABLE dbo.AdReportLayoutVersion(
            CompanyCode nvarchar(5) COLLATE DATABASE_DEFAULT NOT NULL,
            VersionId uniqueidentifier NOT NULL,
            LayoutId uniqueidentifier NOT NULL,
            VersionNo int NOT NULL,
            State char(1) COLLATE Latin1_General_100_BIN2 NOT NULL,
            ParentVersionId uniqueidentifier NULL,
            SourceKind varchar(20) COLLATE Latin1_General_100_BIN2 NOT NULL,
            SourceKey nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
            SourceHash binary(32) NOT NULL,
            ContractHash binary(32) NOT NULL,
            DynamicSourceStamp binary(32) NULL,
            PolicyHash binary(32) NULL,
            FormatVersion smallint NOT NULL,
            LayoutJson nvarchar(max) NOT NULL,
            LayoutHash binary(32) NOT NULL,
            ChangeNote nvarchar(300) NULL,
            OwnerUid int NOT NULL,
            CreatedUtc datetime2(3) NOT NULL,
            ModifiedByUid int NOT NULL,
            ModifiedUtc datetime2(3) NOT NULL,
            PublishedByUid int NULL,
            PublishedUtc datetime2(3) NULL,
            RetiredByUid int NULL,
            RetiredUtc datetime2(3) NULL,
            RowVersion rowversion NOT NULL,
            CONSTRAINT PK_AdReportLayoutVersion PRIMARY KEY(CompanyCode,VersionId),
            CONSTRAINT UQ_AdReportLayoutVersion_Number UNIQUE(CompanyCode,LayoutId,VersionNo),
            CONSTRAINT FK_AdReportLayoutVersion_Family FOREIGN KEY(CompanyCode,LayoutId) REFERENCES dbo.AdReportLayout(CompanyCode,LayoutId),
            CONSTRAINT FK_AdReportLayoutVersion_Parent FOREIGN KEY(CompanyCode,ParentVersionId) REFERENCES dbo.AdReportLayoutVersion(CompanyCode,VersionId),
            CONSTRAINT CK_AdReportLayoutVersion_Content CHECK(VersionNo>0 AND FormatVersion>0 AND ISJSON(LayoutJson)=1
                AND DATALENGTH(LayoutJson)<=2097152 AND LEN(SourceKey)>0 AND DATALENGTH(SourceKey)=DATALENGTH(TRIM(SourceKey))
                AND SourceKind IN('Standard','Company','Dynamic','User') AND OwnerUid>0 AND ModifiedByUid>0
                AND VersionId<>'00000000-0000-0000-0000-000000000000' AND (ParentVersionId IS NULL OR ParentVersionId<>VersionId)),
            CONSTRAINT CK_AdReportLayoutVersion_State CHECK(
                (State IN('D','X') AND PublishedByUid IS NULL AND PublishedUtc IS NULL AND RetiredByUid IS NULL AND RetiredUtc IS NULL)
                OR (State='P' AND PublishedByUid IS NOT NULL AND PublishedByUid>0 AND PublishedUtc IS NOT NULL AND RetiredByUid IS NULL AND RetiredUtc IS NULL)
                OR (State='R' AND PublishedByUid IS NOT NULL AND PublishedByUid>0 AND PublishedUtc IS NOT NULL AND RetiredByUid IS NOT NULL AND RetiredByUid>0 AND RetiredUtc IS NOT NULL)),
            CONSTRAINT CK_AdReportLayoutVersion_Timestamps CHECK(ModifiedUtc>=CreatedUtc AND (PublishedUtc IS NULL OR PublishedUtc>=CreatedUtc)
                AND (RetiredUtc IS NULL OR RetiredUtc>=PublishedUtc)),
            CONSTRAINT CK_AdReportLayoutVersion_Stamp CHECK((DynamicSourceStamp IS NULL AND PolicyHash IS NULL) OR (DynamicSourceStamp IS NOT NULL AND PolicyHash IS NOT NULL)));
        CREATE INDEX IX_AdReportLayoutVersion_State ON dbo.AdReportLayoutVersion(CompanyCode,LayoutId,State,VersionNo);

        CREATE TABLE dbo.AdReportLayoutEvent(
            EventId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AdReportLayoutEvent PRIMARY KEY,
            CompanyCode nvarchar(5) COLLATE DATABASE_DEFAULT NOT NULL,
            ActorUid int NOT NULL,
            OriginBranch nvarchar(5) COLLATE DATABASE_DEFAULT NOT NULL,
            ScopeKey nvarchar(7) COLLATE DATABASE_DEFAULT NOT NULL,
            OperationId uniqueidentifier NOT NULL,
            RequestHash binary(32) NOT NULL,
            VersionId uniqueidentifier NOT NULL,
            Action varchar(24) COLLATE Latin1_General_100_BIN2 NOT NULL,
            OccurredUtc datetime2(3) NOT NULL CONSTRAINT DF_AdReportLayoutEvent_Occurred DEFAULT SYSUTCDATETIME(),
            BeforeHash binary(32) NULL,
            AfterHash binary(32) NOT NULL,
            VersionRowVersion binary(8) NOT NULL,
            CorrelationId uniqueidentifier NOT NULL,
            CONSTRAINT FK_AdReportLayoutEvent_Version FOREIGN KEY(CompanyCode,VersionId) REFERENCES dbo.AdReportLayoutVersion(CompanyCode,VersionId),
            CONSTRAINT UQ_AdReportLayoutEvent_Operation UNIQUE(CompanyCode,ActorUid,OperationId),
            CONSTRAINT CK_AdReportLayoutEvent_Actor CHECK(ActorUid>0 AND LEN(OriginBranch)>0 AND DATALENGTH(OriginBranch)=DATALENGTH(TRIM(OriginBranch))
                AND OperationId<>'00000000-0000-0000-0000-000000000000' AND CorrelationId<>'00000000-0000-0000-0000-000000000000'),
            CONSTRAINT CK_AdReportLayoutEvent_Action CHECK(Action IN('COPY','SAVE','SAVE_PUBLISH','PUBLISH','RETIRE','DISCARD','RESTORE')));
        CREATE INDEX IX_AdReportLayoutEvent_Version ON dbo.AdReportLayoutEvent(CompanyCode,VersionId,EventId);

        EXEC(N'CREATE TRIGGER dbo.TR_AdReportLayout_Immutable ON dbo.AdReportLayout AFTER INSERT, UPDATE, DELETE AS
        BEGIN
            SET NOCOUNT ON;
            IF EXISTS(SELECT 1 FROM deleted d LEFT JOIN inserted i ON i.CompanyCode=d.CompanyCode AND i.LayoutId=d.LayoutId WHERE i.LayoutId IS NULL)
                THROW 51610, ''Layout families cannot be deleted or rekeyed.'', 1;
            IF EXISTS(SELECT 1 FROM inserted i LEFT JOIN deleted d ON d.CompanyCode=i.CompanyCode AND d.LayoutId=i.LayoutId WHERE d.LayoutId IS NULL AND i.NextVersion<>1)
                THROW 51611, ''New family must start at version 1.'', 1;
            IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.CompanyCode=i.CompanyCode AND d.LayoutId=i.LayoutId
                WHERE CONVERT(bigint,i.NextVersion)<>CONVERT(bigint,d.NextVersion)+1 OR EXISTS(
                    SELECT CONVERT(varbinary(10),i.CompanyCode),CONVERT(varbinary(14),i.ScopeKey),i.Kind,i.Module,i.TargetKey,CONVERT(varbinary(200),i.Name),i.CreatedByUid,i.CreatedUtc
                    EXCEPT SELECT CONVERT(varbinary(10),d.CompanyCode),CONVERT(varbinary(14),d.ScopeKey),d.Kind,d.Module,d.TargetKey,CONVERT(varbinary(200),d.Name),d.CreatedByUid,d.CreatedUtc))
                THROW 51612, ''Only the next version counter may advance by one.'', 1;
        END');

        EXEC(N'CREATE TRIGGER dbo.TR_AdReportLayoutVersion_Lifecycle ON dbo.AdReportLayoutVersion AFTER INSERT, UPDATE, DELETE AS
        BEGIN
            SET NOCOUNT ON;
            IF EXISTS(SELECT 1 FROM deleted d LEFT JOIN inserted i ON i.CompanyCode=d.CompanyCode AND i.VersionId=d.VersionId WHERE i.VersionId IS NULL)
                THROW 51620, ''Layout versions cannot be deleted or rekeyed.'', 1;
            IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.AdReportLayout f ON f.CompanyCode=i.CompanyCode AND f.LayoutId=i.LayoutId
                LEFT JOIN deleted d ON d.CompanyCode=i.CompanyCode AND d.VersionId=i.VersionId
                WHERE (d.VersionId IS NULL AND (i.State<>''D'' OR i.VersionNo<>f.NextVersion-1))
                   OR (f.Kind=''T'' AND i.DynamicSourceStamp IS NOT NULL) OR (f.Kind=''D'' AND i.DynamicSourceStamp IS NULL))
                THROW 51621, ''Invalid new version allocation, state or source stamps.'', 1;
            IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.AdReportLayout f ON f.CompanyCode=i.CompanyCode AND f.LayoutId=i.LayoutId
                LEFT JOIN dbo.AdReportLayoutVersion p ON p.CompanyCode=i.CompanyCode AND p.VersionId=i.ParentVersionId
                LEFT JOIN dbo.AdReportLayout pf ON pf.CompanyCode=p.CompanyCode AND pf.LayoutId=p.LayoutId
                LEFT JOIN deleted d ON d.CompanyCode=i.CompanyCode AND d.VersionId=i.VersionId
                WHERE d.VersionId IS NULL AND i.ParentVersionId IS NOT NULL AND (p.VersionId IS NULL OR pf.Kind<>f.Kind OR pf.Module<>f.Module OR pf.TargetKey<>f.TargetKey
                    OR (pf.ScopeKey<>N''C:'' AND (pf.ScopeKey<>f.ScopeKey OR DATALENGTH(pf.ScopeKey)<>DATALENGTH(f.ScopeKey)))
                    OR p.State NOT IN(''P'',''R'') OR p.CreatedUtc>i.CreatedUtc OR (pf.LayoutId=f.LayoutId AND p.VersionNo>=i.VersionNo)))
                THROW 51622, ''Parent version must be a compatible published/retired source.'', 1;
            IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.CompanyCode=i.CompanyCode AND d.VersionId=i.VersionId
                WHERE NOT ((d.State=''D'' AND i.State IN(''D'',''P'',''X'')) OR (d.State=''P'' AND i.State=''R''))
                    OR EXISTS(SELECT CONVERT(varbinary(10),i.CompanyCode),i.LayoutId,i.VersionNo,i.ParentVersionId,i.SourceKind,CONVERT(varbinary(512),i.SourceKey),i.SourceHash,i.OwnerUid,i.CreatedUtc
                       EXCEPT SELECT CONVERT(varbinary(10),d.CompanyCode),d.LayoutId,d.VersionNo,d.ParentVersionId,d.SourceKind,CONVERT(varbinary(512),d.SourceKey),d.SourceHash,d.OwnerUid,d.CreatedUtc))
                THROW 51623, ''Illegal layout state transition or identity change.'', 1;
            IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.CompanyCode=i.CompanyCode AND d.VersionId=i.VersionId
                WHERE ((d.State=''P'' AND i.State=''R'') OR (d.State=''D'' AND i.State=''X'')) AND EXISTS(
                    SELECT i.ContractHash,i.DynamicSourceStamp,i.PolicyHash,i.FormatVersion,CONVERT(varbinary(max),i.LayoutJson),i.LayoutHash,CONVERT(varbinary(600),i.ChangeNote),i.PublishedByUid,i.PublishedUtc
                    EXCEPT SELECT d.ContractHash,d.DynamicSourceStamp,d.PolicyHash,d.FormatVersion,CONVERT(varbinary(max),d.LayoutJson),d.LayoutHash,CONVERT(varbinary(600),d.ChangeNote),d.PublishedByUid,d.PublishedUtc))
                THROW 51624, ''Retiring or discarding cannot change layout content.'', 1;
            IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.CompanyCode=i.CompanyCode AND d.VersionId=i.VersionId
                WHERE d.State=''P'' AND i.State=''R'' AND (i.ModifiedByUid<>d.ModifiedByUid OR i.ModifiedUtc<>d.ModifiedUtc))
                THROW 51625, ''Retirement may only set retirement metadata and state.'', 1;
        END');

        EXEC(N'CREATE TRIGGER dbo.TR_AdReportLayoutEvent_AppendOnly ON dbo.AdReportLayoutEvent AFTER INSERT, UPDATE, DELETE AS
        BEGIN
            SET NOCOUNT ON;
            IF EXISTS(SELECT 1 FROM deleted) THROW 51630, ''Reporting audit is append-only.'', 1;
            IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.AdReportLayoutVersion v ON i.CompanyCode=v.CompanyCode AND i.VersionId=v.VersionId
                JOIN dbo.AdReportLayout f ON f.CompanyCode=v.CompanyCode AND f.LayoutId=v.LayoutId
                WHERE i.ScopeKey<>f.ScopeKey OR DATALENGTH(i.ScopeKey)<>DATALENGTH(f.ScopeKey) OR
                    (f.ScopeKey<>N''C:'' AND f.ScopeKey<>N''B:''+i.OriginBranch) OR i.AfterHash<>v.LayoutHash OR i.VersionRowVersion<>v.RowVersion
                    OR NOT ((i.Action IN(''COPY'',''RESTORE'',''SAVE'') AND v.State=''D'') OR
                       (i.Action IN(''PUBLISH'',''SAVE_PUBLISH'') AND v.State=''P'') OR (i.Action=''RETIRE'' AND v.State=''R'') OR (i.Action=''DISCARD'' AND v.State=''X'')))
                THROW 51631, ''Audit must reference the exact resulting version and scope.'', 1;
        END');
    END;

    -- Structural fingerprint kept as a technical extended property, not an
    -- additional business table. Reject partial/drifted schema; never repair it.
    DECLARE @names TABLE(Name sysname PRIMARY KEY);
    INSERT @names VALUES(N'AdReportLayout'),(N'AdReportLayoutVersion'),(N'AdReportLayoutEvent');
    IF (SELECT COUNT(*) FROM sys.tables t JOIN @names n ON n.Name=t.name WHERE t.schema_id=SCHEMA_ID(N'dbo'))<>3
        THROW 51605, 'Report layout schema incomplete.', 1;
    DECLARE @meta nvarchar(max)=
      (SELECT t.name,c.column_id,c.name AS ColumnName,ty.name AS TypeName,c.max_length,c.precision,c.scale,c.is_nullable,c.collation_name,c.is_identity,c.is_computed
       FROM sys.tables t JOIN @names n ON n.Name=t.name JOIN sys.columns c ON t.object_id=c.object_id JOIN sys.types ty ON c.user_type_id=ty.user_type_id
       WHERE t.schema_id=SCHEMA_ID(N'dbo') ORDER BY t.name,c.column_id FOR JSON PATH, INCLUDE_NULL_VALUES)
     +(SELECT t.name,i.name AS IndexName,i.type,i.is_unique,i.is_primary_key,i.is_unique_constraint,i.is_disabled,i.has_filter,i.filter_definition,ic.key_ordinal,ic.index_column_id,c.name AS ColumnName,ic.is_descending_key,ic.is_included_column
       FROM sys.tables t JOIN @names n ON n.Name=t.name JOIN sys.indexes i ON t.object_id=i.object_id JOIN sys.index_columns ic ON i.object_id=ic.object_id AND i.index_id=ic.index_id JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
       WHERE t.schema_id=SCHEMA_ID(N'dbo') ORDER BY t.name,i.name,ic.index_column_id FOR JSON PATH, INCLUDE_NULL_VALUES)
     +(SELECT t.name,cc.name AS ConstraintName,cc.definition,cc.is_disabled,cc.is_not_trusted FROM sys.tables t JOIN @names n ON n.Name=t.name JOIN sys.check_constraints cc ON cc.parent_object_id=t.object_id
       WHERE t.schema_id=SCHEMA_ID(N'dbo') ORDER BY t.name,cc.name FOR JSON PATH, INCLUDE_NULL_VALUES)
     +(SELECT t.name,dc.name AS ConstraintName,dc.definition,dc.parent_column_id FROM sys.tables t JOIN @names n ON n.Name=t.name JOIN sys.default_constraints dc ON dc.parent_object_id=t.object_id
       WHERE t.schema_id=SCHEMA_ID(N'dbo') ORDER BY t.name,dc.name FOR JSON PATH, INCLUDE_NULL_VALUES)
     +(SELECT t.name,fk.name AS ConstraintName,fk.is_disabled,fk.is_not_trusted,fk.delete_referential_action,fk.update_referential_action,OBJECT_SCHEMA_NAME(fk.referenced_object_id) AS RefSchema,OBJECT_NAME(fk.referenced_object_id) AS RefTable,fkc.constraint_column_id,pc.name AS ParentColumn,rc.name AS RefColumn
       FROM sys.tables t JOIN @names n ON n.Name=t.name JOIN sys.foreign_keys fk ON fk.parent_object_id=t.object_id JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id=fk.object_id JOIN sys.columns pc ON pc.object_id=t.object_id AND pc.column_id=fkc.parent_column_id JOIN sys.columns rc ON rc.object_id=fk.referenced_object_id AND rc.column_id=fkc.referenced_column_id
       WHERE t.schema_id=SCHEMA_ID(N'dbo') ORDER BY t.name,fk.name,fkc.constraint_column_id FOR JSON PATH, INCLUDE_NULL_VALUES)
     +(SELECT t.name,tr.name AS TriggerName,tr.is_disabled,tr.is_instead_of_trigger,m.definition FROM sys.tables t JOIN @names n ON n.Name=t.name JOIN sys.triggers tr ON tr.parent_id=t.object_id JOIN sys.sql_modules m ON m.object_id=tr.object_id
       WHERE t.schema_id=SCHEMA_ID(N'dbo') ORDER BY t.name,tr.name FOR JSON PATH, INCLUDE_NULL_VALUES);
    DECLARE @fingerprint binary(32)=HASHBYTES('SHA2_256',@meta);
    IF @fingerprint IS NULL THROW 51606, 'Schema fingerprint unavailable.', 1;
    IF @install=1
        EXEC sys.sp_addextendedproperty @name=N'CentralReportLayoutSchemaV1',@value=@fingerprint,@level0type=N'SCHEMA',@level0name=N'dbo',@level1type=N'TABLE',@level1name=N'AdReportLayout';
    ELSE IF NOT EXISTS(SELECT 1 FROM sys.extended_properties WHERE class=1 AND major_id=OBJECT_ID(N'dbo.AdReportLayout') AND minor_id=0 AND name=N'CentralReportLayoutSchemaV1' AND TRY_CONVERT(binary(32),value)=@fingerprint)
        THROW 51607, 'Report layout schema drift or unreviewed install.', 1;
    IF @Scratch=1 OR @Apply=1
    BEGIN
        COMMIT;
        PRINT N'Report layout schema installed or already current.';
    END
    ELSE
    BEGIN
        ROLLBACK;
        PRINT N'Report layout schema review completed; no changes persisted.';
    END;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
