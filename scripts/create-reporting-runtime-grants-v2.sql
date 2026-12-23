-- Phase 2B candidate runtime grants; disposable proof ONLY.
SET XACT_ABORT ON;
IF DB_NAME() NOT LIKE N'RptGate0[_]%' OR LEN(DB_NAME())<>41
    OR SUBSTRING(DB_NAME(),10,32) COLLATE Latin1_General_100_BIN2 LIKE N'%[^0-9a-f]%'
    OR ISNULL(CONVERT(nvarchar(41),SESSION_CONTEXT(N'RptPhase2RepxSchemaDatabase')),N'')<>DB_NAME()
    THROW 51420,'Reporting grants require runner-owned scratch database.',1;
IF NOT EXISTS(SELECT 1 FROM dbo.RptSchemaManifest WHERE VersionNo=2)
    THROW 51421,'REPX schema required.',1;
IF DATABASE_PRINCIPAL_ID(N'RptReportingRuntime') IS NOT NULL
    THROW 51422,'Existing runtime role requires separate permissions review; no changes made.',1;
BEGIN TRY
    BEGIN TRAN;
    CREATE ROLE RptReportingRuntime AUTHORIZATION dbo;
    GRANT SELECT ON dbo.RptSchemaManifest TO RptReportingRuntime;
    GRANT SELECT ON dbo.RptSystemVersion TO RptReportingRuntime;
    GRANT SELECT, INSERT ON dbo.RptTemplate TO RptReportingRuntime;
    GRANT UPDATE ON OBJECT::dbo.RptTemplate (IsRetired,ModifiedByUid,ModifiedUtc) TO RptReportingRuntime;
    GRANT SELECT, INSERT, DELETE ON dbo.RptTemplateDraft TO RptReportingRuntime;
    GRANT UPDATE ON OBJECT::dbo.RptTemplateDraft (FieldSchemaVersion,LayoutBytes,LayoutHash,EditedByUid,EditedUtc) TO RptReportingRuntime;
    GRANT SELECT, INSERT ON dbo.RptTemplateVersion TO RptReportingRuntime;
    GRANT SELECT, INSERT ON dbo.RptAssignment TO RptReportingRuntime;
    GRANT UPDATE ON OBJECT::dbo.RptAssignment (TargetKind,TargetScopeKind,TargetBranchScopeKey,TargetTemplateId,TargetVersionNo,SystemKey,SystemVersionNo,ModifiedByUid,ModifiedUtc) TO RptReportingRuntime;
    GRANT INSERT ON dbo.RptExecutionLog TO RptReportingRuntime;
    COMMIT;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
