/* ============================================================================================
   Dynamic Reporting — dbo.AdDynamicReport & schema rpt_dynamic (scripts/create-dynamic-reporting.sql)

   ADDITIVE + IDEMPOTENT + DBA-RUN. Never executed at application startup.

   What this script does:
     1. Preflights dbo.Company(CompanyCode) to confirm this is an ERP database.
     2. Creates schema [rpt_dynamic] AUTHORIZATION dbo (so cross-schema ownership chaining
        works seamlessly with underlying dbo tables without granting base-table SELECT to
        the dedicated dynamic reporting read login). Verifies dbo ownership if already present.
     3. Creates dbo.AdDynamicReport with exact column definitions, CHECK constraints, PK,
        and nonclustered listing index when absent; validates expected shape if already present.
     4. Commits atomically and prints DYNAMIC_REPORTING_SCHEMA_APPLIED.

   No backfill. Safe to run on fresh ERP databases after core schema and on existing targets
   before enabling Features:DynamicReports.
   ============================================================================================ */

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
GO

/* --------------------------------------------------------------------------------------------
   0. Preflight — the authoritative company table must exist with CompanyCode.
   -------------------------------------------------------------------------------------------- */
IF OBJECT_ID(N'dbo.Company', N'U') IS NULL
BEGIN
    THROW 51500, N'STOP: dbo.Company does not exist. This is not the ERP database (or the core schema is incomplete); no change was made.', 1;
END

IF COL_LENGTH(N'dbo.Company', N'CompanyCode') IS NULL
BEGIN
    THROW 51501, N'STOP: dbo.Company has no CompanyCode column; cannot apply Dynamic Reporting schema.', 1;
END
GO

/* --------------------------------------------------------------------------------------------
   1. Schema & table DDL — transactional, idempotent, fails closed on divergent existing shape.
   -------------------------------------------------------------------------------------------- */
BEGIN TRY
    BEGIN TRAN;

    IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'rpt_dynamic')
    BEGIN
        EXEC (N'CREATE SCHEMA rpt_dynamic AUTHORIZATION dbo;');
        PRINT N'Schema rpt_dynamic created with AUTHORIZATION dbo.';
    END
    ELSE
    BEGIN
        IF NOT EXISTS (
            SELECT 1
            FROM sys.schemas s
            INNER JOIN sys.database_principals dp ON dp.principal_id = s.principal_id
            WHERE s.name = N'rpt_dynamic'
              AND dp.name = N'dbo')
        BEGIN
            THROW 51502, N'STOP: Schema rpt_dynamic exists but is not owned by dbo. Resolve schema ownership before continuing.', 1;
        END

        PRINT N'Schema rpt_dynamic already present (owner: dbo) - no change.';
    END

    IF OBJECT_ID(N'dbo.AdDynamicReport', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.AdDynamicReport
        (
            CompanyCode         nvarchar(5)     NOT NULL,
            ReportId            nvarchar(64)    NOT NULL,
            ReportName          nvarchar(150)   NOT NULL,
            Module              nvarchar(20)    NOT NULL,
            SqlViewName         nvarchar(128)   NOT NULL,
            ReportFile          nvarchar(125)   NULL,
            PolicyJson          nvarchar(max)   NOT NULL,
            IsEnabled           bit             NOT NULL CONSTRAINT DF_AdDynamicReport_IsEnabled DEFAULT (0),
            ApprovedSourceStamp varchar(64)     NULL,
            ModifiedByUid       int             NOT NULL,
            ModifiedUtc         datetime2(3)    NOT NULL,
            RowVersion          rowversion      NOT NULL,

            CONSTRAINT PK_AdDynamicReport PRIMARY KEY CLUSTERED (CompanyCode, ReportId),
            CONSTRAINT CK_AdDynamicReport_ReportId CHECK (
                LEN(ReportId) BETWEEN 1 AND 64
                AND ReportId COLLATE Latin1_General_100_BIN2 LIKE N'[A-Z0-9]%'
                AND ReportId COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^-A-Z0-9_]%'
            ),
            CONSTRAINT CK_AdDynamicReport_ReportName CHECK (LEN(LTRIM(RTRIM(ReportName))) > 0),
            CONSTRAINT CK_AdDynamicReport_Module CHECK (
                Module IN (N'Inventory', N'Sales', N'Procurement', N'Production', N'QA', N'SubCon', N'Admin')
            ),
            CONSTRAINT CK_AdDynamicReport_SqlViewName CHECK (LEN(LTRIM(RTRIM(SqlViewName))) > 0),
            CONSTRAINT CK_AdDynamicReport_PolicyJson CHECK (
                ISJSON(PolicyJson) = 1
                AND DATALENGTH(PolicyJson) <= 32768
            ),
            CONSTRAINT CK_AdDynamicReport_EnabledStamp CHECK (
                IsEnabled = 0
                OR (
                    ApprovedSourceStamp IS NOT NULL
                    AND LEN(ApprovedSourceStamp) = 64
                    AND ApprovedSourceStamp COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^0-9a-f]%'
                )
            )
        );

        PRINT N'dbo.AdDynamicReport created.';
    END
    ELSE
    BEGIN
        PRINT N'dbo.AdDynamicReport already present - verifying shape.';

        DECLARE @objId int = OBJECT_ID(N'dbo.AdDynamicReport', N'U');
        DECLARE @expectedCols TABLE
        (
            ColName     sysname       NOT NULL PRIMARY KEY,
            TypeName    sysname       NOT NULL,
            MaxLen      smallint      NOT NULL,
            IsNullable  bit           NOT NULL
        );

        INSERT INTO @expectedCols (ColName, TypeName, MaxLen, IsNullable)
        VALUES
            (N'CompanyCode',         N'nvarchar',   10,   0),
            (N'ReportId',            N'nvarchar',   128,  0),
            (N'ReportName',          N'nvarchar',   300,  0),
            (N'Module',              N'nvarchar',   40,   0),
            (N'SqlViewName',         N'nvarchar',   256,  0),
            (N'ReportFile',          N'nvarchar',   250,  1),
            (N'PolicyJson',          N'nvarchar',   -1,   0),
            (N'IsEnabled',           N'bit',        1,    0),
            (N'ApprovedSourceStamp', N'varchar',    64,   1),
            (N'ModifiedByUid',       N'int',        4,    0),
            (N'ModifiedUtc',         N'datetime2',  7,    0),
            (N'RowVersion',          N'timestamp',  8,    0);

        IF EXISTS (
            SELECT 1
            FROM @expectedCols e
            LEFT JOIN sys.columns c
                ON c.object_id = @objId
               AND c.name = e.ColName
            LEFT JOIN sys.types t
                ON t.user_type_id = c.user_type_id
            WHERE c.column_id IS NULL
               OR t.name <> e.TypeName
               OR c.max_length <> e.MaxLen
               OR c.is_nullable <> e.IsNullable)
        BEGIN
            THROW 51503, N'STOP: Pre-existing dbo.AdDynamicReport has a conflicting column shape. Resolve schema divergence before continuing.', 1;
        END

        IF NOT EXISTS (
            SELECT 1
            FROM sys.key_constraints kc
            WHERE kc.parent_object_id = @objId
              AND kc.type = 'PK'
              AND (SELECT COUNT(*) FROM sys.index_columns ic WHERE ic.object_id = @objId AND ic.index_id = kc.unique_index_id) = 2
              AND EXISTS (
                  SELECT 1 FROM sys.index_columns ic
                  INNER JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                  WHERE ic.object_id = @objId AND ic.index_id = kc.unique_index_id AND ic.key_ordinal = 1 AND c.name = N'CompanyCode')
              AND EXISTS (
                  SELECT 1 FROM sys.index_columns ic
                  INNER JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                  WHERE ic.object_id = @objId AND ic.index_id = kc.unique_index_id AND ic.key_ordinal = 2 AND c.name = N'ReportId'))
        BEGIN
            THROW 51504, N'STOP: Pre-existing dbo.AdDynamicReport does not have the expected primary key (CompanyCode, ReportId).', 1;
        END
    END

    IF NOT EXISTS (
        SELECT 1
        FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.AdDynamicReport', N'U')
          AND name = N'IX_AdDynamicReport_Company_Module_Enabled_Name')
    BEGIN
        EXEC (N'CREATE NONCLUSTERED INDEX IX_AdDynamicReport_Company_Module_Enabled_Name
                ON dbo.AdDynamicReport (CompanyCode, Module, IsEnabled, ReportName, ReportId);');
        PRINT N'Index IX_AdDynamicReport_Company_Module_Enabled_Name created.';
    END

    COMMIT;
    PRINT N'DYNAMIC_REPORTING_SCHEMA_APPLIED';
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK;
    PRINT N'DYNAMIC_REPORTING_SCHEMA_ABORTED';
    THROW;
END CATCH
GO
