-- Install after create-report-layouts.sql. Explicit target and apply only.
SET XACT_ABORT ON;
SET NOCOUNT ON;
DECLARE @ExpectedDatabase sysname=NULL, @Apply bit=0;
IF @ExpectedDatabase IS NULL OR DB_ID()<=4 OR @ExpectedDatabase COLLATE Latin1_General_100_BIN2<>DB_NAME() COLLATE Latin1_General_100_BIN2
    THROW 51670,'Select the exact intended database.',1;
IF @@TRANCOUNT<>0 OR OBJECT_ID(N'dbo.AdReportLayoutVersion',N'U') IS NULL
    THROW 51671,'Install layout schema first and run outside a transaction.',1;
BEGIN TRY
    BEGIN TRAN;
    DECLARE @lock int;
    EXEC @lock=sys.sp_getapplock @Resource=N'CentralReportLayoutDefaults-v1',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=10000;
    IF @lock<0 THROW 51672,'Default schema busy.',1;
    IF OBJECT_ID(N'dbo.AdReportLayoutDefaultEvent') IS NULL
    BEGIN
        CREATE TABLE dbo.AdReportLayoutDefaultEvent(
            EventId bigint IDENTITY(1,1) PRIMARY KEY,
            CompanyCode nvarchar(5) NOT NULL,
            ScopeKey nvarchar(7) NOT NULL,
            Kind char(1) COLLATE Latin1_General_100_BIN2 NOT NULL,
            Module nvarchar(20) COLLATE Latin1_General_100_BIN2 NOT NULL,
            TargetKey nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
            VersionId uniqueidentifier NULL,
            PreviousEventId bigint NULL,
            ActorUid int NOT NULL,
            OriginBranch nvarchar(5) NOT NULL,
            OperationId uniqueidentifier NOT NULL,
            RequestHash binary(32) NOT NULL,
            OccurredUtc datetime2(3) NOT NULL CONSTRAINT DF_AdReportLayoutDefaultEvent_Utc DEFAULT SYSUTCDATETIME(),
            CONSTRAINT FK_AdReportLayoutDefaultEvent_Version FOREIGN KEY(CompanyCode,VersionId) REFERENCES dbo.AdReportLayoutVersion(CompanyCode,VersionId),
            CONSTRAINT FK_AdReportLayoutDefaultEvent_Previous FOREIGN KEY(PreviousEventId) REFERENCES dbo.AdReportLayoutDefaultEvent(EventId),
            CONSTRAINT UQ_AdReportLayoutDefaultEvent_Operation UNIQUE(CompanyCode,ActorUid,OperationId),
            CONSTRAINT CK_AdReportLayoutDefaultEvent_Scope CHECK(Kind IN('T','D') AND ActorUid>0 AND LEN(CompanyCode)>0 AND LEN(OriginBranch)>0
                AND (ScopeKey=N'C:' OR ScopeKey=N'B:'+OriginBranch)));
        CREATE INDEX IX_AdReportLayoutDefaultEvent_Target ON dbo.AdReportLayoutDefaultEvent(CompanyCode,ScopeKey,Kind,Module,TargetKey,EventId DESC);
        EXEC(N'CREATE TRIGGER dbo.TR_AdReportLayoutDefaultEvent_AppendOnly ON dbo.AdReportLayoutDefaultEvent AFTER INSERT,UPDATE,DELETE AS
        BEGIN
            SET NOCOUNT ON;
            IF EXISTS(SELECT 1 FROM deleted) THROW 51673,''Default audit is append-only.'',1;
            IF EXISTS(SELECT 1 FROM inserted i WHERE i.VersionId IS NOT NULL AND NOT EXISTS(
                SELECT 1 FROM dbo.AdReportLayoutVersion v JOIN dbo.AdReportLayout f ON f.CompanyCode=v.CompanyCode AND f.LayoutId=v.LayoutId
                WHERE v.CompanyCode=i.CompanyCode AND v.VersionId=i.VersionId AND v.State=''P'' AND f.ScopeKey=i.ScopeKey AND f.Kind=i.Kind AND f.Module=i.Module AND f.TargetKey=i.TargetKey))
                THROW 51674,''Default requires a published version in the exact scope and target.'',1;
            IF EXISTS(SELECT 1 FROM inserted i WHERE ISNULL(i.PreviousEventId,0)<>ISNULL((
                SELECT MAX(e.EventId) FROM dbo.AdReportLayoutDefaultEvent e WHERE e.CompanyCode=i.CompanyCode AND e.ScopeKey=i.ScopeKey AND e.Kind=i.Kind
                    AND e.Module=i.Module AND e.TargetKey=i.TargetKey AND e.EventId<i.EventId),0))
                THROW 51675,''Default changed; refresh.'',1;
        END');
    END
    ELSE IF OBJECT_ID(N'dbo.TR_AdReportLayoutDefaultEvent_AppendOnly',N'TR') IS NULL
        THROW 51676,'Existing default schema requires review.',1;
    IF @Apply=1 COMMIT ELSE ROLLBACK;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
