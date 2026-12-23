/* Additive, idempotent DBA-run upgrade script for QA Posting Phases 1-4 (Slice A).
   Run manually ONLY after reviewing target database and taking a backup.
   Does NOT modify Inventory, Sales, Purchase, or Production tables.
   Does NOT enable any QA posting gate. Safe to execute repeatedly. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF OBJECT_ID(N'dbo.QaCase', N'U') IS NULL
        THROW 51000, 'QA foundation tables are not installed. Run scripts/create-qa-foundation.sql first.', 1;

    -- Also ensure approved QaCaseLine multi-PO columns exist.
    IF COL_LENGTH(N'dbo.QaCaseLine', N'PoNo') IS NULL
        ALTER TABLE dbo.QaCaseLine ADD PoNo nvarchar(30) NULL;
    IF COL_LENGTH(N'dbo.QaCaseLine', N'PoRelNo') IS NULL
        ALTER TABLE dbo.QaCaseLine ADD PoRelNo smallint NULL;

    -- Phase 1: Base-UOM & partial-receipt rounding metadata on QaReceiptGrant / QaReceiptAllocation
    IF OBJECT_ID(N'dbo.QaReceiptGrant', N'U') IS NOT NULL
    BEGIN
        IF COL_LENGTH(N'dbo.QaReceiptGrant', N'SourceUom') IS NULL
            ALTER TABLE dbo.QaReceiptGrant ADD SourceUom nvarchar(10) NULL;
        IF COL_LENGTH(N'dbo.QaReceiptGrant', N'SourceAcceptedQty') IS NULL
            ALTER TABLE dbo.QaReceiptGrant ADD SourceAcceptedQty decimal(18,4) NULL;
        IF COL_LENGTH(N'dbo.QaReceiptGrant', N'ConversionFactor') IS NULL
            ALTER TABLE dbo.QaReceiptGrant ADD ConversionFactor decimal(18,6) NULL;
    END

    IF OBJECT_ID(N'dbo.QaReceiptAllocation', N'U') IS NOT NULL
    BEGIN
        IF COL_LENGTH(N'dbo.QaReceiptAllocation', N'SourceQty') IS NULL
            ALTER TABLE dbo.QaReceiptAllocation ADD SourceQty decimal(18,4) NULL;
        IF COL_LENGTH(N'dbo.QaReceiptAllocation', N'RoundingDeltaQty') IS NULL
            ALTER TABLE dbo.QaReceiptAllocation ADD RoundingDeltaQty decimal(18,4) NOT NULL
                CONSTRAINT DF_QaReceiptAllocation_RoundingDelta DEFAULT (0);
    END

    -- Phase 1: Authoritative QA-owned delivery-to-GRN batch link table
    IF OBJECT_ID(N'dbo.QaReceiptBatchLink', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.QaReceiptBatchLink
        (
            UID bigint IDENTITY(1,1) NOT NULL,
            CompanyCode nvarchar(5) NOT NULL,
            BranchCode nvarchar(5) NOT NULL,
            BatchId int NOT NULL,
            BatchNo int NOT NULL,
            DeliveryInstanceId uniqueidentifier NOT NULL,
            CaseId bigint NOT NULL,
            LinkedAtUtc datetime2 NOT NULL,
            LinkedBy nvarchar(20) NOT NULL,
            RowVersion rowversion NOT NULL,
            CONSTRAINT PK_QaReceiptBatchLink PRIMARY KEY CLUSTERED (UID),
            CONSTRAINT FK_QaReceiptBatchLink_Case FOREIGN KEY (CaseId)
                REFERENCES dbo.QaCase (UID)
        );
    END

    -- Phase 3: Authoritative Daily Production non-good disposition snapshot
    IF OBJECT_ID(N'dbo.QaNonGoodGrant', N'U') IS NOT NULL
    BEGIN
        IF COL_LENGTH(N'dbo.QaNonGoodGrant', N'DocumentRevision') IS NULL
            ALTER TABLE dbo.QaNonGoodGrant ADD DocumentRevision int NOT NULL
                CONSTRAINT DF_QaNonGoodGrant_Rev DEFAULT (0);
        IF COL_LENGTH(N'dbo.QaNonGoodGrant', N'ScrapQty') IS NULL
            ALTER TABLE dbo.QaNonGoodGrant ADD ScrapQty decimal(18,4) NOT NULL
                CONSTRAINT DF_QaNonGoodGrant_Scrap DEFAULT (0);
        IF COL_LENGTH(N'dbo.QaNonGoodGrant', N'RejectQty') IS NULL
            ALTER TABLE dbo.QaNonGoodGrant ADD RejectQty decimal(18,4) NOT NULL
                CONSTRAINT DF_QaNonGoodGrant_Reject DEFAULT (0);
        IF COL_LENGTH(N'dbo.QaNonGoodGrant', N'HoldQty') IS NULL
            ALTER TABLE dbo.QaNonGoodGrant ADD HoldQty decimal(18,4) NOT NULL
                CONSTRAINT DF_QaNonGoodGrant_Hold DEFAULT (0);
    END

    -- Phase 4: Cycle-scoped stock-out hold restore
    IF OBJECT_ID(N'dbo.QaPhysicalAllocation', N'U') IS NOT NULL
    BEGIN
        IF COL_LENGTH(N'dbo.QaPhysicalAllocation', N'DocumentRevision') IS NULL
            ALTER TABLE dbo.QaPhysicalAllocation ADD DocumentRevision int NOT NULL
                CONSTRAINT DF_QaPhysicalAllocation_Rev DEFAULT (0);
    END

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
GO

-- Indexes created outside the column-alter batch so SQL Server compiles them against the updated metadata.
IF OBJECT_ID(N'dbo.QaReceiptAllocation', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_QaReceiptAllocation_Batch_Rev' AND object_id = OBJECT_ID(N'dbo.QaReceiptAllocation'))
    CREATE INDEX IX_QaReceiptAllocation_Batch_Rev
        ON dbo.QaReceiptAllocation (CompanyCode, BranchCode, BatchNo, DocumentRevision, Status);
GO

IF OBJECT_ID(N'dbo.QaReceiptBatchLink', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_QaReceiptBatchLink_Batch' AND object_id = OBJECT_ID(N'dbo.QaReceiptBatchLink'))
    CREATE UNIQUE INDEX UX_QaReceiptBatchLink_Batch
        ON dbo.QaReceiptBatchLink (CompanyCode, BranchCode, BatchNo);
GO

IF OBJECT_ID(N'dbo.QaReceiptBatchLink', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_QaReceiptBatchLink_Delivery' AND object_id = OBJECT_ID(N'dbo.QaReceiptBatchLink'))
    CREATE INDEX IX_QaReceiptBatchLink_Delivery
        ON dbo.QaReceiptBatchLink (CompanyCode, BranchCode, DeliveryInstanceId);
GO

PRINT N'upgrade-qa-posting-phase1-4.sql complete. Posting gates remain unchanged.';
GO
