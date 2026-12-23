-- Run manually after reviewing the target database and backing it up.
-- Existing QA lines retain their header PO as the legacy fallback.
SET XACT_ABORT ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF OBJECT_ID(N'dbo.QaCaseLine', N'U') IS NULL
        THROW 51000, 'QA case lines are not installed. Install the QA foundation first.', 1;

    IF COL_LENGTH(N'dbo.QaCaseLine', N'PoNo') IS NULL
        ALTER TABLE dbo.QaCaseLine ADD PoNo nvarchar(30) NULL;

    IF COL_LENGTH(N'dbo.QaCaseLine', N'PoRelNo') IS NULL
        ALTER TABLE dbo.QaCaseLine ADD PoRelNo smallint NULL;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
