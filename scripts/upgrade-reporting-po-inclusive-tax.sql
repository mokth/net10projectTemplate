-- REVIEWED CANDIDATE / MANUAL DEPLOYMENT ONLY. Do not run automatically.
-- Purchase Order print totals only. Changes the exact standard released view;
-- customized or drifted definitions must be reviewed separately. No table DML,
-- grants, posting, tax calculation, quantities, costing or other views changed.
-- Operator: select the reviewed database, review with @Apply = 0, then approve
-- a separate execution with @Apply = 1 during an exclusive maintenance window.
-- The Phase 0 proof substitutes these two values only in a disposable database.
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

DECLARE @ExpectedDatabase sysname = NULL;
DECLARE @Apply bit = 0;
IF @ExpectedDatabase IS NULL OR DB_NAME() <> @ExpectedDatabase OR DB_ID() <= 4
    THROW 51510, 'Select and explicitly name the reviewed non-system database.', 1;
IF @@TRANCOUNT <> 0
    THROW 51511, 'Run this view-only upgrade outside an existing transaction.', 1;

DECLARE @ViewId int = OBJECT_ID(N'dbo.vw_Rpt_Procurement_PurchaseOrder', N'V');
IF @ViewId IS NULL
    THROW 51512, 'Standard PO view is absent; review rather than creating it here.', 1;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @ViewId AND index_id > 0)
    THROW 51513, 'Indexed/customized PO view requires separate review.', 1;
IF NOT EXISTS (SELECT 1 FROM sys.sql_modules WHERE object_id = @ViewId AND uses_ansi_nulls = 1 AND uses_quoted_identifier = 1)
    THROW 51514, 'Unexpected view SET settings; separate review required.', 1;

-- Exact reviewed definitions (UTF-16LE SHA-256 with CR removed, boundary
-- whitespace trimmed and the known first-line CREATE/ALTER verb canonicalized).
-- SQL Server may persist a different DDL verb than CREATE OR ALTER; only that
-- first line is normalized. All body characters, comments and spaces are hashed.
-- They bind to the actual released view and the candidate
-- proved in the Phase 0 disposable SQL/PDF evidence. No custom body is accepted.
DECLARE @ReleasedHash binary(32) = 0x7ED906F44FA06404DBF310D3E4B1C00AC67AAFE92F0539E6A09BDF548CE7442E;
DECLARE @CorrectedHash binary(32) = 0xEF7ABE9E73C8FFFABDADE04938C5E410DDC51EE1C37E21B6BDFABE3524E5F781;
DECLARE @Definition nvarchar(max) = REPLACE(OBJECT_DEFINITION(@ViewId), NCHAR(13), N'');
IF @Definition IS NULL THROW 51515, 'View definition unavailable.', 1;
WHILE UNICODE(LEFT(@Definition,1)) IN (9,10,32) SET @Definition = SUBSTRING(@Definition,2,LEN(@Definition));
WHILE UNICODE(RIGHT(@Definition,1)) IN (9,10,32) SET @Definition = LEFT(@Definition,DATALENGTH(@Definition)/2-1);
DECLARE @HeaderEnd int = CHARINDEX(NCHAR(10),@Definition), @Header nvarchar(256);
DECLARE @KnownHeader nvarchar(128)=N'CREATE OR ALTER VIEW dbo.vw_Rpt_Procurement_PurchaseOrder';
IF @HeaderEnd BETWEEN 2 AND 256
BEGIN
    SET @Header=REPLACE(REPLACE(LEFT(@Definition,@HeaderEnd-1),N' ',N''),NCHAR(9),N'');
    IF @Header COLLATE Latin1_General_100_BIN2 IN(N'CREATEVIEWdbo.vw_Rpt_Procurement_PurchaseOrder',N'ALTERVIEWdbo.vw_Rpt_Procurement_PurchaseOrder',N'CREATEORALTERVIEWdbo.vw_Rpt_Procurement_PurchaseOrder')
        SET @Definition=STUFF(@Definition,1,@HeaderEnd-1,@KnownHeader);
END;
DECLARE @CurrentHash binary(32) = HASHBYTES('SHA2_256', @Definition);

IF @CurrentHash = @CorrectedHash
BEGIN
    PRINT 'Already corrected; no changes.';
    RETURN;
END;
IF @CurrentHash <> @ReleasedHash
    THROW 51516, 'PO view definition differs from the reviewed standard; do not overwrite customized SQL.', 1;

DECLARE @OldGross nvarchar(300) = N'SUM(ISNULL(x.NetAmount, 0) - CASE WHEN ISNULL(x.IsInclusive, 0) = 1 THEN ISNULL(x.TaxAmount, 0) ELSE 0 END) AS Gross';
DECLARE @OldTotal nvarchar(300) = N'SUM(ISNULL(x.NetAmount, 0) + CASE WHEN ISNULL(x.IsInclusive, 0) = 1 THEN 0 ELSE ISNULL(x.TaxAmount, 0) END) AS Total';
DECLARE @NewGross nvarchar(300) = N'SUM(ISNULL(x.NetAmount, 0)) AS Gross';
DECLARE @NewTotal nvarchar(300) = N'SUM(ISNULL(x.NetAmount, 0) + ISNULL(x.TaxAmount, 0)) AS Total';
DECLARE @Candidate nvarchar(max) = REPLACE(REPLACE(@Definition COLLATE Latin1_General_100_BIN2, @OldGross, @NewGross), @OldTotal, @NewTotal);
IF HASHBYTES('SHA2_256', @Candidate) <> @CorrectedHash
    THROW 51517, 'Two-expression candidate does not match the proved definition.', 1;

IF @Apply = 0
BEGIN
    PRINT 'Review only; exact standard view matches the tested baseline. No changes.';
    SELECT DB_NAME() AS DatabaseName, @CurrentHash AS CurrentDefinitionHash, @CorrectedHash AS ExpectedDefinitionHash;
    RETURN;
END;
IF @Apply IS NULL THROW 51518, 'Explicit apply decision required.', 1;

-- No DROP/CREATE or permission changes. CREATE OR ALTER preserves the existing
-- view object and permissions. Recheck the current definition in the transaction;
-- the maintenance window must exclude independent, concurrent manual view DDL.
BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @LiveDefinition nvarchar(max) = REPLACE(OBJECT_DEFINITION(@ViewId), NCHAR(13), N'');
    WHILE UNICODE(LEFT(@LiveDefinition,1)) IN (9,10,32) SET @LiveDefinition = SUBSTRING(@LiveDefinition,2,LEN(@LiveDefinition));
    WHILE UNICODE(RIGHT(@LiveDefinition,1)) IN (9,10,32) SET @LiveDefinition = LEFT(@LiveDefinition,DATALENGTH(@LiveDefinition)/2-1);
    SET @HeaderEnd=CHARINDEX(NCHAR(10),@LiveDefinition);
    IF @HeaderEnd BETWEEN 2 AND 256
    BEGIN
        SET @Header=REPLACE(REPLACE(LEFT(@LiveDefinition,@HeaderEnd-1),N' ',N''),NCHAR(9),N'');
        IF @Header COLLATE Latin1_General_100_BIN2 IN(N'CREATEVIEWdbo.vw_Rpt_Procurement_PurchaseOrder',N'ALTERVIEWdbo.vw_Rpt_Procurement_PurchaseOrder',N'CREATEORALTERVIEWdbo.vw_Rpt_Procurement_PurchaseOrder')
            SET @LiveDefinition=STUFF(@LiveDefinition,1,@HeaderEnd-1,@KnownHeader);
    END;
    IF @LiveDefinition IS NULL OR HASHBYTES('SHA2_256', @LiveDefinition) <> @ReleasedHash
        THROW 51519, 'PO view changed during review; no alteration applied.', 1;
    EXEC sys.sp_executesql @Candidate;
    DECLARE @AppliedDefinition nvarchar(max) = REPLACE(OBJECT_DEFINITION(@ViewId), NCHAR(13), N'');
    WHILE UNICODE(LEFT(@AppliedDefinition,1)) IN (9,10,32) SET @AppliedDefinition = SUBSTRING(@AppliedDefinition,2,LEN(@AppliedDefinition));
    WHILE UNICODE(RIGHT(@AppliedDefinition,1)) IN (9,10,32) SET @AppliedDefinition = LEFT(@AppliedDefinition,DATALENGTH(@AppliedDefinition)/2-1);
    SET @HeaderEnd=CHARINDEX(NCHAR(10),@AppliedDefinition);
    IF @HeaderEnd BETWEEN 2 AND 256
    BEGIN
        SET @Header=REPLACE(REPLACE(LEFT(@AppliedDefinition,@HeaderEnd-1),N' ',N''),NCHAR(9),N'');
        IF @Header COLLATE Latin1_General_100_BIN2 IN(N'CREATEVIEWdbo.vw_Rpt_Procurement_PurchaseOrder',N'ALTERVIEWdbo.vw_Rpt_Procurement_PurchaseOrder',N'CREATEORALTERVIEWdbo.vw_Rpt_Procurement_PurchaseOrder')
            SET @AppliedDefinition=STUFF(@AppliedDefinition,1,@HeaderEnd-1,@KnownHeader);
    END;
    IF OBJECT_ID(N'dbo.vw_Rpt_Procurement_PurchaseOrder',N'V') <> @ViewId OR @AppliedDefinition IS NULL
        OR HASHBYTES('SHA2_256', @AppliedDefinition) <> @CorrectedHash
        THROW 51520, 'Applied view verification failed; rolling back.', 1;
    COMMIT TRANSACTION;
    PRINT 'PO report view-only correction applied and verified.';
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
