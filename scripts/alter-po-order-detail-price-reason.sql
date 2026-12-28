/* ============================================================================
   Purchase Order Detail — Price Override Reason (Phase 3.1 Governance)
   ----------------------------------------------------------------------------
   Idempotent DBA script adding nullable PriceOverrideReason NVARCHAR(200) to
   dbo.PODetail for lines that exceed supplier agreed price + PriceTolerance %.
   ============================================================================ */

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

IF OBJECT_ID(N'dbo.PODetail', N'U') IS NULL
BEGIN
    PRINT N'dbo.PODetail does not exist — run create-po-order.sql first.';
END
ELSE IF COL_LENGTH(N'dbo.PODetail', N'PriceOverrideReason') IS NULL
BEGIN
    ALTER TABLE dbo.PODetail
        ADD PriceOverrideReason NVARCHAR(200) NULL;
    PRINT N'Added dbo.PODetail.PriceOverrideReason NVARCHAR(200) NULL.';
END
ELSE
BEGIN
    PRINT N'dbo.PODetail.PriceOverrideReason already exists — no change.';
END
GO
