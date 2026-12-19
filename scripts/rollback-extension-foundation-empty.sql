-- Optional EMPTY-SCHEMA teardown only. Normal rollback keeps additive metadata/audit intact.
SET XACT_ABORT ON;
IF @@TRANCOUNT<>0 THROW 51220, 'Run empty-schema teardown outside an existing transaction.',1;
BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @lockResult int;
    EXEC @lockResult=sys.sp_getapplock @Resource=N'ERP_EXTENSION_FOUNDATION_SCHEMA',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=15000;
    IF @lockResult<0 THROW 51221, 'Extension schema is in use.',1;
    IF OBJECT_ID(N'dbo.AdSoExtensionFieldValue',N'U') IS NOT NULL OR OBJECT_ID(N'dbo.AdPoExtensionFieldValue',N'U') IS NOT NULL
        THROW 51314, 'Gate 5 field storage exists. Preserve it or review the separate empty-only teardown first.',1;
    IF OBJECT_ID(N'dbo.AdCompanyPageBinding',N'U') IS NOT NULL OR OBJECT_ID(N'dbo.AdExtensionMenuOwnership',N'U') IS NOT NULL
        THROW 51228, 'Gate 4 metadata exists. Review and run the separate empty-only page teardown first.',1;
    IF OBJECT_ID(N'dbo.AdCompanyRuleBinding',N'U') IS NOT NULL
        EXEC(N'IF EXISTS(SELECT 1 FROM dbo.AdCompanyRuleBinding WITH(TABLOCKX,HOLDLOCK))
            THROW 51227, ''Rule binding history exists. Preserve extension metadata.'',1;');
    IF OBJECT_ID(N'dbo.AdExtensionSetting',N'U') IS NOT NULL
        EXEC(N'IF EXISTS(SELECT 1 FROM dbo.AdExtensionSetting WITH(TABLOCKX,HOLDLOCK))
            THROW 51226, ''Settings history exists. Preserve extension metadata.'',1;');
    -- Dynamic batches also allow this script to run when the tables have never existed.
    -- Hold exclusive table locks through DROP so a concurrent writer cannot pass the empty check.
    IF OBJECT_ID(N'dbo.AdExtensionActivation',N'U') IS NOT NULL
        EXEC(N'IF EXISTS(SELECT 1 FROM dbo.AdExtensionActivation WITH(TABLOCKX,HOLDLOCK))
            THROW 51222, ''Activation history exists. Preserve metadata and use the release rollback runbook.'',1;');
    IF OBJECT_ID(N'dbo.AdExtensionPackage',N'U') IS NOT NULL
        EXEC(N'IF EXISTS(SELECT 1 FROM dbo.AdExtensionPackage WITH(TABLOCKX,HOLDLOCK))
            THROW 51223, ''Package history exists. Preserve metadata and use the release rollback runbook.'',1;');
    IF OBJECT_ID(N'dbo.AdExtensionOperationAudit',N'U') IS NOT NULL
        EXEC(N'IF EXISTS(SELECT 1 FROM dbo.AdExtensionOperationAudit WITH(TABLOCKX,HOLDLOCK))
            THROW 51224, ''Audit history exists and must not be deleted.'',1;');
    IF OBJECT_ID(N'dbo.AdExtensionCacheState',N'U') IS NOT NULL
        EXEC(N'IF EXISTS(SELECT 1 FROM dbo.AdExtensionCacheState WITH(TABLOCKX,HOLDLOCK) WHERE ScopeKey<>N''GLOBAL'' OR CacheVersion<>0)
            THROW 51225, ''Version history exists. Preserve metadata.'',1;');
    DROP TRIGGER IF EXISTS dbo.TR_AdExtensionOperationAudit_Immutable;
    DROP TABLE IF EXISTS dbo.AdCompanyRuleBinding;
    DROP TABLE IF EXISTS dbo.AdExtensionSetting;
    DROP TABLE IF EXISTS dbo.AdExtensionActivation;
    DROP TABLE IF EXISTS dbo.AdExtensionOperationAudit;
    DROP TABLE IF EXISTS dbo.AdExtensionPackage;
    DROP TABLE IF EXISTS dbo.AdExtensionCacheState;
    COMMIT;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
