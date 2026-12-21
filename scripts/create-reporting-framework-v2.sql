-- Phase 2B REPX reporting-only schema v2 candidate. SCRATCH ACCEPTANCE ONLY; not approved for deployment.
-- This batch may only be invoked by the disposable local SQL proof runner.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DB_NAME() NOT LIKE N'RptGate0[_]%' OR LEN(DB_NAME()) <> 41
    OR SUBSTRING(DB_NAME(), 10, 32) COLLATE Latin1_General_100_BIN2 LIKE N'%[^0-9a-f]%'
    OR ISNULL(CONVERT(nvarchar(41), SESSION_CONTEXT(N'RptPhase2RepxSchemaDatabase')), N'') <> DB_NAME()
    THROW 51300, 'Reporting schema candidate requires runner-owned synthetic database.', 1;
IF @@TRANCOUNT <> 0 THROW 51301, 'Run candidate installation outside a transaction.', 1;

BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @lock int, @install bit = 0;
    EXEC @lock = sys.sp_getapplock @Resource=N'RptPhase2RepxSchema-v2',
        @LockMode=N'Exclusive', @LockOwner=N'Transaction', @LockTimeout=10000;
    IF @lock < 0 THROW 51302, 'Candidate schema installation busy.', 1;

    IF OBJECT_ID(N'dbo.RptSchemaManifest', N'U') IS NULL
    BEGIN
        IF EXISTS (SELECT 1 FROM sys.tables WHERE schema_id=SCHEMA_ID(N'dbo') AND name IN
            (N'RptTemplate',N'RptTemplateDraft',N'RptTemplateVersion',N'RptSystemVersion',N'RptAssignment',N'RptExecutionLog'))
            THROW 51303, 'Unrecognized or partial reporting schema: no repair attempted.', 1;
        SET @install=1;

        -- The existing authenticated scope is max 5 characters (TenantScopeContext).
        -- C: is company scope; B: + actual branch is branch scope, even for branch '*'.
        -- Owner codes use DB collation (compare actual master column collations before production).
        CREATE TABLE dbo.RptTemplate(
            CompanyCode nvarchar(5) COLLATE DATABASE_DEFAULT NOT NULL,
            ScopeKind char(1) COLLATE Latin1_General_100_BIN2 NOT NULL,
            BranchScopeKey nvarchar(7) COLLATE DATABASE_DEFAULT NOT NULL,
            ReportCode varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
            TemplateId uniqueidentifier NOT NULL,
            TemplateName nvarchar(100) COLLATE Latin1_General_100_CI_AS_SC NOT NULL,
            IsRetired bit NOT NULL, Origin varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
            CreatedByUid int NOT NULL, CreatedUtc datetime2(3) NOT NULL,
            ModifiedByUid int NOT NULL, ModifiedUtc datetime2(3) NOT NULL,
            RowVersion rowversion NOT NULL,
            CONSTRAINT PK_RptTemplate PRIMARY KEY(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId),
            CONSTRAINT UQ_RptTemplate_Id UNIQUE(TemplateId),
            CONSTRAINT UQ_RptTemplate_Name UNIQUE(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateName),
            CONSTRAINT CK_RptTemplate_Company CHECK(LEN(CompanyCode) BETWEEN 1 AND 5 AND DATALENGTH(CompanyCode)=DATALENGTH(TRIM(CompanyCode))),
            CONSTRAINT CK_RptTemplate_Scope CHECK((ScopeKind='C' AND BranchScopeKey COLLATE Latin1_General_100_BIN2=N'C:' AND DATALENGTH(BranchScopeKey)=4)
                OR (ScopeKind='B' AND LEFT(BranchScopeKey,2) COLLATE Latin1_General_100_BIN2=N'B:' AND LEN(BranchScopeKey) BETWEEN 3 AND 7
                    AND LEN(TRIM(SUBSTRING(BranchScopeKey,3,5))) BETWEEN 1 AND 5
                    AND DATALENGTH(SUBSTRING(BranchScopeKey,3,5))=DATALENGTH(TRIM(SUBSTRING(BranchScopeKey,3,5))))),
            CONSTRAINT CK_RptTemplate_Name CHECK(LEN(TemplateName)>0 AND DATALENGTH(TemplateName)=DATALENGTH(TRIM(TemplateName))),
            CONSTRAINT CK_RptTemplate_Origin CHECK(Origin IN ('CUSTOM','CLONE_SYSTEM','CLONE_CUSTOM')),
            CONSTRAINT CK_RptTemplate_Report CHECK(LEN(ReportCode)>0 AND ReportCode NOT LIKE '%[^A-Z0-9_]%' COLLATE Latin1_General_100_BIN2),
            CONSTRAINT CK_RptTemplate_Actor CHECK(CreatedByUid>0 AND ModifiedByUid>0));

        -- Catalog metadata only. System layout bytes remain in the trusted app.
        CREATE TABLE dbo.RptSystemVersion(
            ReportCode varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
            SystemKey varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
            VersionNo int NOT NULL, FieldSchemaVersion int NOT NULL, LayoutHash binary(32) NOT NULL,
            CONSTRAINT PK_RptSystemVersion PRIMARY KEY(ReportCode,SystemKey,VersionNo),
            CONSTRAINT CK_RptSystemVersion_Version CHECK(VersionNo>0 AND FieldSchemaVersion>0),
            CONSTRAINT CK_RptSystemVersion_Key CHECK(LEN(SystemKey)>0 AND LEN(ReportCode)>0));

        CREATE TABLE dbo.RptTemplateVersion(
            CompanyCode nvarchar(5) COLLATE DATABASE_DEFAULT NOT NULL,
            ScopeKind char(1) COLLATE Latin1_General_100_BIN2 NOT NULL,
            BranchScopeKey nvarchar(7) COLLATE DATABASE_DEFAULT NOT NULL,
            ReportCode varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
            TemplateId uniqueidentifier NOT NULL, VersionNo int NOT NULL,
            FieldSchemaVersion int NOT NULL, LayoutBytes varbinary(max) NOT NULL, LayoutHash binary(32) NOT NULL,
            PublishedByUid int NOT NULL, PublishedUtc datetime2(3) NOT NULL,
            CONSTRAINT PK_RptTemplateVersion PRIMARY KEY(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,VersionNo),
            CONSTRAINT FK_RptTemplateVersion_Template FOREIGN KEY(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId)
                REFERENCES dbo.RptTemplate(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId),
            CONSTRAINT CK_RptTemplateVersion_Version CHECK(VersionNo>0 AND FieldSchemaVersion>0 AND PublishedByUid>0),
            CONSTRAINT CK_RptTemplateVersion_Layout CHECK(DATALENGTH(LayoutBytes) BETWEEN 1 AND 65536 AND LayoutHash=HASHBYTES('SHA2_256',LayoutBytes)));

        CREATE TABLE dbo.RptTemplateDraft(
            CompanyCode nvarchar(5) COLLATE DATABASE_DEFAULT NOT NULL,
            ScopeKind char(1) COLLATE Latin1_General_100_BIN2 NOT NULL,
            BranchScopeKey nvarchar(7) COLLATE DATABASE_DEFAULT NOT NULL,
            ReportCode varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
            TemplateId uniqueidentifier NOT NULL, BaseVersionNo int NULL,
            FieldSchemaVersion int NOT NULL, LayoutBytes varbinary(max) NOT NULL, LayoutHash binary(32) NOT NULL,
            EditedByUid int NOT NULL, EditedUtc datetime2(3) NOT NULL, RowVersion rowversion NOT NULL,
            CONSTRAINT PK_RptTemplateDraft PRIMARY KEY(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId),
            CONSTRAINT FK_RptTemplateDraft_Template FOREIGN KEY(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId)
                REFERENCES dbo.RptTemplate(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId),
            CONSTRAINT FK_RptTemplateDraft_BaseVersion FOREIGN KEY(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,BaseVersionNo)
                REFERENCES dbo.RptTemplateVersion(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,VersionNo),
            CONSTRAINT CK_RptTemplateDraft_Version CHECK((BaseVersionNo IS NULL OR BaseVersionNo>0) AND FieldSchemaVersion>0 AND EditedByUid>0),
            CONSTRAINT CK_RptTemplateDraft_Layout CHECK(DATALENGTH(LayoutBytes) BETWEEN 1 AND 65536 AND LayoutHash=HASHBYTES('SHA2_256',LayoutBytes)));

        CREATE TABLE dbo.RptAssignment(
            CompanyCode nvarchar(5) COLLATE DATABASE_DEFAULT NOT NULL,
            ScopeKind char(1) COLLATE Latin1_General_100_BIN2 NOT NULL,
            BranchScopeKey nvarchar(7) COLLATE DATABASE_DEFAULT NOT NULL,
            ReportCode varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
            TargetKind char(1) COLLATE Latin1_General_100_BIN2 NOT NULL,
            TargetScopeKind char(1) COLLATE Latin1_General_100_BIN2 NULL,
            TargetBranchScopeKey nvarchar(7) COLLATE DATABASE_DEFAULT NULL,
            TargetTemplateId uniqueidentifier NULL, TargetVersionNo int NULL,
            SystemKey varchar(64) COLLATE Latin1_General_100_BIN2 NULL, SystemVersionNo int NULL,
            ModifiedByUid int NOT NULL, ModifiedUtc datetime2(3) NOT NULL, RowVersion rowversion NOT NULL,
            CONSTRAINT PK_RptAssignment PRIMARY KEY(CompanyCode,ScopeKind,BranchScopeKey,ReportCode),
            CONSTRAINT FK_RptAssignment_Custom FOREIGN KEY(CompanyCode,TargetScopeKind,TargetBranchScopeKey,ReportCode,TargetTemplateId,TargetVersionNo)
                REFERENCES dbo.RptTemplateVersion(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,VersionNo),
            CONSTRAINT FK_RptAssignment_System FOREIGN KEY(ReportCode,SystemKey,SystemVersionNo)
                REFERENCES dbo.RptSystemVersion(ReportCode,SystemKey,VersionNo),
            CONSTRAINT CK_RptAssignment_Company CHECK(LEN(CompanyCode) BETWEEN 1 AND 5 AND DATALENGTH(CompanyCode)=DATALENGTH(TRIM(CompanyCode))),
            CONSTRAINT CK_RptAssignment_Scope CHECK((ScopeKind='C' AND BranchScopeKey COLLATE Latin1_General_100_BIN2=N'C:' AND DATALENGTH(BranchScopeKey)=4)
                OR (ScopeKind='B' AND LEFT(BranchScopeKey,2) COLLATE Latin1_General_100_BIN2=N'B:' AND LEN(BranchScopeKey) BETWEEN 3 AND 7
                    AND LEN(TRIM(SUBSTRING(BranchScopeKey,3,5))) BETWEEN 1 AND 5
                    AND DATALENGTH(SUBSTRING(BranchScopeKey,3,5))=DATALENGTH(TRIM(SUBSTRING(BranchScopeKey,3,5))))),
            CONSTRAINT CK_RptAssignment_Target CHECK(
                (TargetKind='T' AND TargetScopeKind IS NOT NULL AND TargetBranchScopeKey IS NOT NULL
                    AND TargetTemplateId IS NOT NULL AND TargetVersionNo IS NOT NULL AND TargetVersionNo>0
                    AND SystemKey IS NULL AND SystemVersionNo IS NULL
                    AND ((TargetScopeKind='C' AND TargetBranchScopeKey COLLATE Latin1_General_100_BIN2=N'C:' AND DATALENGTH(TargetBranchScopeKey)=4)
                        OR (ScopeKind='B' AND TargetScopeKind='B' AND TargetBranchScopeKey=BranchScopeKey
                            AND DATALENGTH(TargetBranchScopeKey)=DATALENGTH(BranchScopeKey))))
                OR (TargetKind='S' AND TargetScopeKind IS NULL AND TargetBranchScopeKey IS NULL
                    AND TargetTemplateId IS NULL AND TargetVersionNo IS NULL
                    AND SystemKey IS NOT NULL AND SystemVersionNo IS NOT NULL AND SystemVersionNo>0)),
            CONSTRAINT CK_RptAssignment_Actor CHECK(ModifiedByUid>0));
        CREATE INDEX IX_RptAssignment_Target ON dbo.RptAssignment(CompanyCode,TargetScopeKind,TargetBranchScopeKey,ReportCode,TargetTemplateId,TargetVersionNo);

        CREATE TABLE dbo.RptExecutionLog(
            AuditId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_RptExecutionLog PRIMARY KEY,
            CompanyCode nvarchar(5) COLLATE DATABASE_DEFAULT NOT NULL,
            ScopeKind char(1) COLLATE Latin1_General_100_BIN2 NOT NULL,
            BranchScopeKey nvarchar(7) COLLATE DATABASE_DEFAULT NOT NULL,
            ReportCode varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
            SubjectUid int NOT NULL, ActionCode varchar(24) COLLATE Latin1_General_100_BIN2 NOT NULL,
            Outcome varchar(8) COLLATE Latin1_General_100_BIN2 NOT NULL,
            ReasonCode varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
            TargetKind char(1) COLLATE Latin1_General_100_BIN2 NULL, TargetScopeKind char(1) COLLATE Latin1_General_100_BIN2 NULL, TargetBranchScopeKey nvarchar(7) NULL,
            TemplateId uniqueidentifier NULL, VersionNo int NULL, SystemKey varchar(64) COLLATE Latin1_General_100_BIN2 NULL, SystemVersionNo int NULL,
            DocumentNo nvarchar(30) NULL, DocumentRevision smallint NULL, CorrelationId uniqueidentifier NOT NULL,
            OccurredUtc datetime2(3) NOT NULL,
            CONSTRAINT CK_RptExecutionLog_Action CHECK(ActionCode IN ('CREATE','DRAFT_SAVE','PUBLISH','ASSIGN','RETIRE','RESTORE','PREVIEW','PDF','DENY','FALLBACK')),
            CONSTRAINT CK_RptExecutionLog_Outcome CHECK(Outcome IN ('SUCCESS','DENIED','ERROR','CONFLICT')),
            CONSTRAINT CK_RptExecutionLog_Reason CHECK(ReasonCode IN ('OK','FORBIDDEN','CONFLICT','INVALID','UNAVAILABLE','LIMIT','FALLBACK')),
            CONSTRAINT CK_RptExecutionLog_Actor CHECK(SubjectUid>0 AND LEN(CompanyCode) BETWEEN 1 AND 5),
            CONSTRAINT CK_RptExecutionLog_Scope CHECK((ScopeKind='C' AND BranchScopeKey COLLATE Latin1_General_100_BIN2=N'C:' AND DATALENGTH(BranchScopeKey)=4)
                OR (ScopeKind='B' AND LEFT(BranchScopeKey,2) COLLATE Latin1_General_100_BIN2=N'B:' AND LEN(BranchScopeKey) BETWEEN 3 AND 7)),
            CONSTRAINT CK_RptExecutionLog_Version CHECK(
                (TargetKind IS NULL AND TargetScopeKind IS NULL AND TargetBranchScopeKey IS NULL AND TemplateId IS NULL AND VersionNo IS NULL AND SystemKey IS NULL AND SystemVersionNo IS NULL)
                OR (TargetKind IS NOT NULL AND TargetKind='T' AND TemplateId IS NOT NULL AND TargetScopeKind IS NOT NULL AND TargetBranchScopeKey IS NOT NULL
                    AND (VersionNo IS NULL OR VersionNo>0) AND SystemKey IS NULL AND SystemVersionNo IS NULL
                    AND ((TargetScopeKind='C' AND TargetBranchScopeKey COLLATE Latin1_General_100_BIN2=N'C:' AND DATALENGTH(TargetBranchScopeKey)=4)
                       OR (ScopeKind='B' AND TargetScopeKind='B' AND TargetBranchScopeKey=BranchScopeKey)))
                OR (TargetKind IS NOT NULL AND TargetKind='S' AND TargetScopeKind IS NULL AND TargetBranchScopeKey IS NULL AND TemplateId IS NULL AND VersionNo IS NULL AND SystemKey IS NOT NULL AND SystemVersionNo IS NOT NULL AND SystemVersionNo>0)),
            CONSTRAINT CK_RptExecutionLog_Document CHECK(
                (DocumentNo IS NULL AND DocumentRevision IS NULL)
                OR (DocumentNo IS NOT NULL AND LEN(DocumentNo)>0 AND DATALENGTH(DocumentNo)=DATALENGTH(TRIM(DocumentNo))
                    AND ((ReportCode='SA_INVOICE' AND DocumentRevision IS NULL) OR (ReportCode='PO_ORDER' AND DocumentRevision IS NOT NULL AND DocumentRevision>0)))),
            CONSTRAINT CK_RptExecutionLog_Release CHECK(ActionCode NOT IN ('PREVIEW','PDF','FALLBACK') OR Outcome<>'SUCCESS'
                OR (DocumentNo IS NOT NULL AND TargetKind IS NOT NULL AND (VersionNo IS NOT NULL OR SystemVersionNo IS NOT NULL))));
        CREATE INDEX IX_RptExecutionLog_ScopeUtc ON dbo.RptExecutionLog(CompanyCode,ScopeKind,BranchScopeKey,OccurredUtc);

        -- Defence in depth. Production runtime SQL identity must not have DDL or
        -- UPDATE/DELETE on published versions. Future retention is a separate gate.
        EXEC(N'CREATE TRIGGER dbo.TR_RptTemplateVersion_Immutable ON dbo.RptTemplateVersion AFTER UPDATE, DELETE AS
            BEGIN SET NOCOUNT ON; IF EXISTS(SELECT 1 FROM deleted) THROW 51310, ''Published layout is immutable.'', 1; END');
        EXEC(N'CREATE TRIGGER dbo.TR_RptSystemVersion_Immutable ON dbo.RptSystemVersion AFTER UPDATE, DELETE AS
            BEGIN SET NOCOUNT ON; IF EXISTS(SELECT 1 FROM deleted) THROW 51311, ''Protected system version is immutable.'', 1; END');
        EXEC(N'CREATE TRIGGER dbo.TR_RptExecutionLog_AppendOnly ON dbo.RptExecutionLog AFTER UPDATE, DELETE AS
            BEGIN SET NOCOUNT ON; IF EXISTS(SELECT 1 FROM deleted) THROW 51312, ''Reporting audit is append-only.'', 1; END');
        -- Exact protected external files from protected-layouts-v1.json.
        -- The payload profile is REPX only for this schema version; field schema remains 1.
        INSERT dbo.RptSystemVersion(ReportCode,SystemKey,VersionNo,FieldSchemaVersion,LayoutHash)
        VALUES('SA_INVOICE','STANDARD_REPX',1,1,0xFC0F667EC8B5F034FB0A5511219BC2C8868D45C186F0BE9A5DE64703643A673F),
              ('PO_ORDER','STANDARD_REPX',1,1,0x50D1C71C9BC23AF645EC8811DE4433549FEB4615F1D3AC7B5A2A7198DC02D6CE);
        CREATE TABLE dbo.RptSchemaManifest(VersionNo int NOT NULL CONSTRAINT PK_RptSchemaManifest PRIMARY KEY,
            Fingerprint binary(32) NOT NULL, CONSTRAINT CK_RptSchemaManifest_Version CHECK(VersionNo=2));
    END;

    -- Disposable candidate manifest: deterministic structural fingerprint;
    -- catches accidental drift on repeat install rather than silently patching.
    -- Not a substitute for a reviewed production migration signature/version.
    DECLARE @names TABLE(Name sysname PRIMARY KEY);
    INSERT @names VALUES(N'RptTemplate'),(N'RptTemplateVersion'),(N'RptTemplateDraft'),(N'RptSystemVersion'),(N'RptAssignment'),(N'RptExecutionLog'),(N'RptSchemaManifest');
    IF (SELECT COUNT(*) FROM sys.tables t JOIN @names n ON n.Name=t.name WHERE t.schema_id=SCHEMA_ID(N'dbo'))<>7
        THROW 51304, 'Candidate schema object missing.', 1;
    DECLARE @meta nvarchar(max)=
        (SELECT t.name,c.column_id,c.name AS ColumnName,ty.name AS TypeName,c.max_length,c.precision,c.scale,c.is_nullable,c.collation_name,c.is_identity,c.is_computed
            FROM sys.tables t JOIN @names n ON n.Name=t.name JOIN sys.columns c ON t.object_id=c.object_id JOIN sys.types ty ON c.user_type_id=ty.user_type_id
            WHERE t.schema_id=SCHEMA_ID(N'dbo') ORDER BY t.name,c.column_id FOR JSON PATH, INCLUDE_NULL_VALUES)
        +(SELECT t.name,i.name AS IndexName,i.type,i.is_unique,i.is_primary_key,i.is_unique_constraint,i.is_disabled,i.has_filter,i.filter_definition,ic.key_ordinal,ic.index_column_id,c.name AS ColumnName,ic.is_descending_key,ic.is_included_column
            FROM sys.tables t JOIN @names n ON n.Name=t.name JOIN sys.indexes i ON t.object_id=i.object_id JOIN sys.index_columns ic ON i.object_id=ic.object_id AND i.index_id=ic.index_id JOIN sys.columns c ON ic.object_id=c.object_id AND ic.column_id=c.column_id
            WHERE t.schema_id=SCHEMA_ID(N'dbo') ORDER BY t.name,i.name,ic.index_column_id FOR JSON PATH, INCLUDE_NULL_VALUES)
        +(SELECT t.name,ck.name AS CheckName,ck.definition,ck.is_disabled,ck.is_not_trusted
            FROM sys.tables t JOIN @names n ON n.Name=t.name JOIN sys.check_constraints ck ON t.object_id=ck.parent_object_id
            WHERE t.schema_id=SCHEMA_ID(N'dbo') ORDER BY t.name,ck.name FOR JSON PATH)
        +(SELECT t.name,f.name AS FkName,ft.name AS TargetTable,SCHEMA_NAME(ft.schema_id) AS TargetSchema,pc.name AS SourceColumn,tc.name AS TargetColumn,k.constraint_column_id,f.is_disabled,f.is_not_trusted,f.delete_referential_action,f.update_referential_action
            FROM sys.tables t JOIN @names n ON n.Name=t.name JOIN sys.foreign_keys f ON t.object_id=f.parent_object_id JOIN sys.foreign_key_columns k ON f.object_id=k.constraint_object_id
            JOIN sys.tables ft ON f.referenced_object_id=ft.object_id JOIN sys.columns pc ON k.parent_object_id=pc.object_id AND k.parent_column_id=pc.column_id
            JOIN sys.columns tc ON k.referenced_object_id=tc.object_id AND k.referenced_column_id=tc.column_id
            WHERE t.schema_id=SCHEMA_ID(N'dbo') ORDER BY t.name,f.name,k.constraint_column_id FOR JSON PATH)
        +(SELECT t.name,tr.name AS TriggerName,tr.is_disabled,OBJECT_DEFINITION(tr.object_id) AS Definition
            FROM sys.tables t JOIN @names n ON n.Name=t.name JOIN sys.triggers tr ON t.object_id=tr.parent_id
            WHERE t.schema_id=SCHEMA_ID(N'dbo') ORDER BY t.name,tr.name FOR JSON PATH);
    DECLARE @fingerprint binary(32)=HASHBYTES('SHA2_256',@meta);
    IF @fingerprint IS NULL THROW 51305, 'Candidate fingerprint unavailable.', 1;
    IF @install=1 INSERT dbo.RptSchemaManifest VALUES(2,@fingerprint);
    ELSE IF (SELECT COUNT(*) FROM dbo.RptSchemaManifest WHERE VersionNo=2 AND Fingerprint=@fingerprint)<>1
        THROW 51306, 'Candidate schema differs from installed manifest; no repair attempted.', 1;
    IF (SELECT COUNT(*) FROM dbo.RptSystemVersion
        WHERE SystemKey='STANDARD_REPX' AND VersionNo=1 AND FieldSchemaVersion=1
        AND ((ReportCode='SA_INVOICE' AND LayoutHash=0xFC0F667EC8B5F034FB0A5511219BC2C8868D45C186F0BE9A5DE64703643A673F)
          OR (ReportCode='PO_ORDER' AND LayoutHash=0x50D1C71C9BC23AF645EC8811DE4433549FEB4615F1D3AC7B5A2A7198DC02D6CE)))<>2
        THROW 51307, 'Protected REPX defaults missing or incompatible.', 1;
    COMMIT;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;


