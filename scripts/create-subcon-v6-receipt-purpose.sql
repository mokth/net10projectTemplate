-- Apply in an authorized company database AFTER the Subcon v5 deployment.
-- Existing records remain NULL (legacy, purpose unknown). No stock or costing tables changed.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.SubconReceipt', N'U') IS NULL
    THROW 50000, 'Subcon receipt table is missing. Install Subcon v5 first.', 1;
IF COL_LENGTH(N'dbo.SubconReceipt', N'DocumentRevision') IS NULL
    THROW 50001, 'Subcon v5 is required first.', 1;
IF COL_LENGTH(N'dbo.SubconReceipt', N'ReceiptPurpose') IS NULL
    ALTER TABLE dbo.SubconReceipt ADD ReceiptPurpose nvarchar(20) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.SubconReceipt') AND name = N'CK_SubconReceipt_Purpose')
    EXEC(N'ALTER TABLE dbo.SubconReceipt WITH CHECK ADD CONSTRAINT CK_SubconReceipt_Purpose CHECK (ReceiptPurpose IS NULL OR ReceiptPurpose IN (N''GOODS'', N''RETURN_MATERIAL''))');
COMMIT TRANSACTION;
