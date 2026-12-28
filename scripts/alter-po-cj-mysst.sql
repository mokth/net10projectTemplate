/* ============================================================================
   CJ5 / JKDM MySST Schedule C Upgrade (manual DBA script — do NOT run at app startup)
   ----------------------------------------------------------------------------
   Idempotent schema upgrade:
     1. Preflight check for duplicate (CompanyCode, BranchCode, CJNo, RelNo, ICode) in dbo.POCJDetail
     2. Widen CJNo to nvarchar(50) on dbo.POCJ, dbo.POCJDetail, dbo.PODetail
     3. Add ScheduleCode on dbo.POCJ; HsCode & ApprovedUom on dbo.POCJDetail
     4. Add CjItem & HsCode on dbo.IvStockMaster; CJItem on dbo.POVendorByItem
     5. Add CustomsDocNo (Customs Form K1 / import ref) on dbo.IvTrxBatch & dbo.POInvoice
     6. Add unique & lookup indexes for live CJ5 quota calculations
   ============================================================================ */

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

BEGIN TRANSACTION;

-- 1. Preflight duplicate check before unique item-per-certificate index
IF OBJECT_ID(N'dbo.POCJDetail', N'U') IS NOT NULL
BEGIN
    IF EXISTS (
        SELECT 1
        FROM dbo.POCJDetail
        WHERE ICode IS NOT NULL
        GROUP BY CompanyCode, BranchCode, CJNo, RelNo, ICode
        HAVING COUNT(*) > 1
    )
    BEGIN
        THROW 50001, N'Duplicate (CompanyCode, BranchCode, CJNo, RelNo, ICode) rows exist in dbo.POCJDetail. Consolidate duplicate item lines before applying alter-po-cj-mysst.sql.', 1;
    END
END

-- 2. Widen CJNo to nvarchar(50) on POCJ and POCJDetail if currently narrower
IF OBJECT_ID(N'dbo.POCJ', N'U') IS NOT NULL
   AND OBJECT_ID(N'dbo.POCJDetail', N'U') IS NOT NULL
   AND (COL_LENGTH(N'dbo.POCJ', N'CJNo') < 100 OR COL_LENGTH(N'dbo.POCJDetail', N'CJNo') < 100)
BEGIN
    IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_POCJDetail_Company_Branch_CJNo_RelNo_ICode' AND object_id = OBJECT_ID(N'dbo.POCJDetail'))
        DROP INDEX UX_POCJDetail_Company_Branch_CJNo_RelNo_ICode ON dbo.POCJDetail;

    IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_POCJ_Company_Branch_Active_Dates' AND object_id = OBJECT_ID(N'dbo.POCJ'))
        DROP INDEX IX_POCJ_Company_Branch_Active_Dates ON dbo.POCJ;

    IF OBJECT_ID(N'dbo.FK_POCJDetail_POCJ', N'F') IS NOT NULL
        ALTER TABLE dbo.POCJDetail DROP CONSTRAINT FK_POCJDetail_POCJ;

    IF OBJECT_ID(N'dbo.PK_POCJDetail', N'PK') IS NOT NULL
        ALTER TABLE dbo.POCJDetail DROP CONSTRAINT PK_POCJDetail;

    IF OBJECT_ID(N'dbo.PK_POCJ', N'PK') IS NOT NULL
        ALTER TABLE dbo.POCJ DROP CONSTRAINT PK_POCJ;

    ALTER TABLE dbo.POCJ ALTER COLUMN CJNo nvarchar(50) NOT NULL;
    ALTER TABLE dbo.POCJDetail ALTER COLUMN CJNo nvarchar(50) NOT NULL;

    ALTER TABLE dbo.POCJ ADD CONSTRAINT PK_POCJ PRIMARY KEY CLUSTERED (CompanyCode, BranchCode, CJNo, RelNo);
    ALTER TABLE dbo.POCJDetail ADD CONSTRAINT PK_POCJDetail PRIMARY KEY CLUSTERED (CompanyCode, BranchCode, CJNo, RelNo, Line);
    ALTER TABLE dbo.POCJDetail ADD CONSTRAINT FK_POCJDetail_POCJ
        FOREIGN KEY (CompanyCode, BranchCode, CJNo, RelNo)
        REFERENCES dbo.POCJ (CompanyCode, BranchCode, CJNo, RelNo) ON DELETE CASCADE;
END

IF OBJECT_ID(N'dbo.PODetail', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.PODetail', N'CJNo') < 100
BEGIN
    IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PODetail_Company_Branch_CJ' AND object_id = OBJECT_ID(N'dbo.PODetail'))
        DROP INDEX IX_PODetail_Company_Branch_CJ ON dbo.PODetail;

    ALTER TABLE dbo.PODetail ALTER COLUMN CJNo nvarchar(50) NULL;
END

-- 3. Add MySST Schedule C columns to POCJ & POCJDetail
IF OBJECT_ID(N'dbo.POCJ', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.POCJ', N'ScheduleCode') IS NULL
BEGIN
    ALTER TABLE dbo.POCJ ADD ScheduleCode nvarchar(10) NOT NULL
        CONSTRAINT DF_POCJ_ScheduleCode DEFAULT (N'C1');
END

IF OBJECT_ID(N'dbo.POCJDetail', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.POCJDetail', N'HsCode') IS NULL
        ALTER TABLE dbo.POCJDetail ADD HsCode nvarchar(20) NULL;

    IF COL_LENGTH(N'dbo.POCJDetail', N'ApprovedUom') IS NULL
        ALTER TABLE dbo.POCJDetail ADD ApprovedUom nvarchar(10) NULL;
END

-- 4. Add Item Master & Vendor-Item CJ5 fields
IF OBJECT_ID(N'dbo.IvStockMaster', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.IvStockMaster', N'CjItem') IS NULL
        ALTER TABLE dbo.IvStockMaster ADD CjItem bit NOT NULL
            CONSTRAINT DF_IvStockMaster_CjItem DEFAULT (0);

    IF COL_LENGTH(N'dbo.IvStockMaster', N'HsCode') IS NULL
        ALTER TABLE dbo.IvStockMaster ADD HsCode nvarchar(20) NULL;
END

IF OBJECT_ID(N'dbo.POVendorByItem', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.POVendorByItem', N'CJItem') IS NULL
BEGIN
    ALTER TABLE dbo.POVendorByItem ADD CJItem bit NULL;
END

-- 5. Add Customs Form K1 reference column on GRN & Purchase Invoice
IF OBJECT_ID(N'dbo.IvTrxBatch', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.IvTrxBatch', N'CustomsDocNo') IS NULL
BEGIN
    ALTER TABLE dbo.IvTrxBatch ADD CustomsDocNo nvarchar(50) NULL;
END

IF OBJECT_ID(N'dbo.POInvoice', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.POInvoice', N'CustomsDocNo') IS NULL
BEGIN
    ALTER TABLE dbo.POInvoice ADD CustomsDocNo nvarchar(50) NULL;
END

-- 6. Create Unique & Lookup Indexes
IF OBJECT_ID(N'dbo.POCJDetail', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_POCJDetail_Company_Branch_CJNo_RelNo_ICode' AND object_id = OBJECT_ID(N'dbo.POCJDetail'))
BEGIN
    CREATE UNIQUE INDEX UX_POCJDetail_Company_Branch_CJNo_RelNo_ICode
        ON dbo.POCJDetail (CompanyCode, BranchCode, CJNo, RelNo, ICode)
        WHERE ICode IS NOT NULL;
END

IF OBJECT_ID(N'dbo.POCJ', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_POCJ_Company_Branch_Active_Dates' AND object_id = OBJECT_ID(N'dbo.POCJ'))
BEGIN
    CREATE INDEX IX_POCJ_Company_Branch_Active_Dates
        ON dbo.POCJ (CompanyCode, BranchCode, Active, CJDtFrom, CJDtTo);
END

IF OBJECT_ID(N'dbo.PODetail', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PODetail_Company_Branch_CJ' AND object_id = OBJECT_ID(N'dbo.PODetail'))
BEGIN
    CREATE INDEX IX_PODetail_Company_Branch_CJ
        ON dbo.PODetail (CompanyCode, BranchCode, CJNo, CJRelNo, ICode)
        INCLUDE (PONo, PORelNo, POQty, RecvQty, ReturnQty, PackSz)
        WHERE CJNo IS NOT NULL;
END

COMMIT TRANSACTION;
PRINT N'alter-po-cj-mysst.sql applied successfully.';
GO
