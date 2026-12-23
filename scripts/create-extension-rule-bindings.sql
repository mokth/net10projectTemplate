-- Gate 3, additive metadata only. Apply manually after foundation and settings, in the same host DB.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF @@TRANCOUNT<>0 THROW 51260, 'Run rule-binding DDL outside an existing transaction.',1;
BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @r int;
    EXEC @r=sys.sp_getapplock @Resource=N'ERP_EXTENSION_FOUNDATION_SCHEMA',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=15000;
    IF @r<0 THROW 51261, 'Extension schema installation is busy.',1;
    IF OBJECT_ID(N'dbo.AdExtensionSetting',N'U') IS NULL OR OBJECT_ID(N'dbo.AdExtensionCacheState',N'U') IS NULL
        THROW 51262, 'Install foundation and settings metadata first.',1;
    IF OBJECT_ID(N'dbo.AdCompanyRuleBinding',N'U') IS NULL
        CREATE TABLE dbo.AdCompanyRuleBinding(
            CompanyCode nvarchar(5) NOT NULL, BranchScope nvarchar(5) NOT NULL,
            ExtensionId nvarchar(80) NOT NULL, RuleId nvarchar(80) NOT NULL,
            DocumentKind nvarchar(2) NOT NULL, BehaviorVersion int NOT NULL,
            IsEnabled bit NOT NULL, IsMandatory bit NOT NULL, PriorityOverride int NULL, RowVersion rowversion NOT NULL,
            CONSTRAINT PK_AdCompanyRuleBinding PRIMARY KEY(CompanyCode,BranchScope,ExtensionId,RuleId),
            CONSTRAINT CK_AdCompanyRuleBinding_Company CHECK(LEN(CompanyCode) BETWEEN 1 AND 5),
            CONSTRAINT CK_AdCompanyRuleBinding_Branch CHECK(BranchScope=N'*' OR LEN(BranchScope) BETWEEN 1 AND 5),
            CONSTRAINT CK_AdCompanyRuleBinding_Kind CHECK(DocumentKind IN (N'SO',N'PO')),
            CONSTRAINT CK_AdCompanyRuleBinding_Version CHECK(BehaviorVersion>0),
            CONSTRAINT CK_AdCompanyRuleBinding_Priority CHECK(PriorityOverride IS NULL OR PriorityOverride BETWEEN -10000 AND 10000));
    -- Bindings target semantic behavior versions. Package ID alone cannot reference a composite
    -- package/version key; host policy validates installed identity, activation and rule compatibility.
    DECLARE @expected TABLE(Name sysname,TypeName sysname,Bytes smallint,Nullable bit,KeyOrdinal int);
    INSERT @expected VALUES(N'CompanyCode',N'nvarchar',10,0,1),(N'BranchScope',N'nvarchar',10,0,2),
        (N'ExtensionId',N'nvarchar',160,0,3),(N'RuleId',N'nvarchar',160,0,4),
        (N'DocumentKind',N'nvarchar',4,0,NULL),(N'BehaviorVersion',N'int',4,0,NULL),
        (N'IsEnabled',N'bit',1,0,NULL),(N'IsMandatory',N'bit',1,0,NULL),
        (N'PriorityOverride',N'int',4,1,NULL),(N'RowVersion',N'timestamp',8,0,NULL);
    IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.AdCompanyRuleBinding'))<>10
        OR EXISTS(SELECT 1 FROM @expected e LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID(N'dbo.AdCompanyRuleBinding') AND c.name=e.Name
            LEFT JOIN sys.types t ON t.user_type_id=c.user_type_id
            WHERE c.column_id IS NULL OR c.max_length<>e.Bytes OR c.is_nullable<>e.Nullable OR t.name<>e.TypeName)
        THROW 51263, 'Existing rule-binding columns are incompatible. No repair was performed.',1;
    IF EXISTS(SELECT 1 FROM @expected e WHERE e.KeyOrdinal IS NOT NULL AND NOT EXISTS(
        SELECT 1 FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
        JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
        WHERE i.object_id=OBJECT_ID(N'dbo.AdCompanyRuleBinding') AND i.is_primary_key=1 AND ic.key_ordinal=e.KeyOrdinal AND c.name=e.Name))
        OR (SELECT COUNT(*) FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
            WHERE i.object_id=OBJECT_ID(N'dbo.AdCompanyRuleBinding') AND i.is_primary_key=1 AND ic.key_ordinal>0)<>4
        THROW 51264, 'Existing rule-binding primary key is incompatible.',1;
    COMMIT;
    SELECT N'PASS - server rule metadata installed; no rules, companies or packages enabled' AS Result;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK;
    THROW;
END CATCH;
