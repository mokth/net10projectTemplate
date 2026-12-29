/* Subcon v5 daily operations. Preview-only by default. DBA: set @Apply = 1
   explicitly after reviewing the read-only check-subcon-daily-operations.sql.
   No customer activation, role grants, stock writes or historical repair. */
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Apply bit = 0;

IF OBJECT_ID(N'dbo.SubconPolicy', N'U') IS NULL
 OR OBJECT_ID(N'dbo.SubconDispatch', N'U') IS NULL
 OR OBJECT_ID(N'dbo.SubconDispatchLine', N'U') IS NULL
 OR OBJECT_ID(N'dbo.SubconReceipt', N'U') IS NULL
 OR OBJECT_ID(N'dbo.SubconReceiptLine', N'U') IS NULL
 OR OBJECT_ID(N'dbo.SubconJob', N'U') IS NULL
 OR OBJECT_ID(N'dbo.SubconJobSourceSnapshot', N'U') IS NULL
 OR OBJECT_ID(N'dbo.SubconPostingLink', N'U') IS NULL
 OR OBJECT_ID(N'dbo.SubconCustodyAllocation', N'U') IS NULL
 OR OBJECT_ID(N'dbo.SubconSupplierCustodyMap', N'U') IS NULL
 OR COL_LENGTH(N'dbo.SubconDispatch', N'DocumentRevision') IS NULL
 OR COL_LENGTH(N'dbo.SubconReceipt', N'DocumentRevision') IS NULL
 OR COL_LENGTH(N'dbo.SubconDispatchLine', N'PromisedReturnDate') IS NULL
 OR COL_LENGTH(N'dbo.SubconReceiptLine', N'DispatchLineId') IS NULL
 OR ISNULL(COL_LENGTH(N'dbo.SubconCustodyAllocation', N'CustodyWarehouseCode'), -1) <> 40
 OR OBJECT_ID(N'dbo.Menu', N'U') IS NULL
 OR OBJECT_ID(N'dbo.Permission', N'U') IS NULL
 OR OBJECT_ID(N'dbo.MenuPermission', N'U') IS NULL
    THROW 50001, 'Subcon v5 requires foundation, v2 jobs, v3 posting, v4 hardening and menu prerequisites.', 1;

IF (SELECT COUNT(*) FROM dbo.Menu WHERE MenuCode IN (N'SUBCON_SEND_OUT', N'SUBCON_RECEIVE_BACK', N'SUBCON_INQUIRY')) <> 3
 OR (SELECT COUNT(*) FROM dbo.Permission WHERE PermissionCode IN (N'CANCEL', N'PRINT', N'EXPORT')) <> 3
 OR (SELECT COUNT(*) FROM dbo.MenuPermission mp JOIN dbo.Menu m ON m.MenuId = mp.MenuId
       JOIN dbo.Permission p ON p.PermissionId = mp.PermissionId
       WHERE m.MenuCode = N'SUBCON_INQUIRY' AND p.PermissionCode IN (N'PRINT', N'EXPORT')) <> 2
    THROW 50002, 'Run the required menu-access and Subcon menu scripts first.', 1;

DECLARE @Expected table (TableName sysname, ColumnName sysname, TypeName sysname, MaxLength smallint, Scale tinyint);
INSERT INTO @Expected VALUES
(N'SubconDispatch', N'CancelledAtUtc', N'datetime2', 8, 7),
(N'SubconDispatch', N'CancelledBy', N'nvarchar', 200, 0),
(N'SubconDispatch', N'CancelReason', N'nvarchar', 500, 0),
(N'SubconReceipt', N'CancelledAtUtc', N'datetime2', 8, 7),
(N'SubconReceipt', N'CancelledBy', N'nvarchar', 200, 0),
(N'SubconReceipt', N'CancelReason', N'nvarchar', 500, 0);

IF EXISTS (
    SELECT 1 FROM @Expected e
    JOIN sys.columns c ON c.object_id = OBJECT_ID(N'dbo.' + e.TableName) AND c.name = e.ColumnName
    JOIN sys.types t ON t.user_type_id = c.user_type_id
    WHERE t.name <> e.TypeName OR c.max_length <> e.MaxLength OR c.scale <> e.Scale OR c.is_nullable <> 1
)
    THROW 50003, 'Existing cancellation column has incompatible type, length, scale or nullability; no changes applied.', 1;

IF @Apply = 0
BEGIN
    SELECT e.TableName, e.ColumnName, CASE WHEN c.column_id IS NULL THEN N'ADD' ELSE N'EXISTS' END AS ProposedAction
    FROM @Expected e LEFT JOIN sys.columns c
      ON c.object_id = OBJECT_ID(N'dbo.' + e.TableName) AND c.name = e.ColumnName;
    SELECT m.MenuCode, p.PermissionCode, CASE WHEN mp.MenuId IS NULL THEN N'ADD CAPABILITY' ELSE N'EXISTS' END AS ProposedAction
    FROM dbo.Menu m CROSS JOIN dbo.Permission p
    LEFT JOIN dbo.MenuPermission mp ON mp.MenuId = m.MenuId AND mp.PermissionId = p.PermissionId
    WHERE m.MenuCode IN (N'SUBCON_SEND_OUT', N'SUBCON_RECEIVE_BACK') AND p.PermissionCode = N'CANCEL';
    RETURN;
END;

BEGIN TRY
    BEGIN TRANSACTION;

    IF COL_LENGTH(N'dbo.SubconDispatch', N'CancelledAtUtc') IS NULL ALTER TABLE dbo.SubconDispatch ADD CancelledAtUtc datetime2(7) NULL;
    IF COL_LENGTH(N'dbo.SubconDispatch', N'CancelledBy') IS NULL ALTER TABLE dbo.SubconDispatch ADD CancelledBy nvarchar(100) NULL;
    IF COL_LENGTH(N'dbo.SubconDispatch', N'CancelReason') IS NULL ALTER TABLE dbo.SubconDispatch ADD CancelReason nvarchar(250) NULL;
    IF COL_LENGTH(N'dbo.SubconReceipt', N'CancelledAtUtc') IS NULL ALTER TABLE dbo.SubconReceipt ADD CancelledAtUtc datetime2(7) NULL;
    IF COL_LENGTH(N'dbo.SubconReceipt', N'CancelledBy') IS NULL ALTER TABLE dbo.SubconReceipt ADD CancelledBy nvarchar(100) NULL;
    IF COL_LENGTH(N'dbo.SubconReceipt', N'CancelReason') IS NULL ALTER TABLE dbo.SubconReceipt ADD CancelReason nvarchar(250) NULL;

    INSERT INTO dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
    SELECT m.MenuId, p.PermissionId, p.SortOrder, 1
    FROM dbo.Menu m CROSS JOIN dbo.Permission p
    WHERE m.MenuCode IN (N'SUBCON_SEND_OUT', N'SUBCON_RECEIVE_BACK') AND p.PermissionCode = N'CANCEL'
      AND NOT EXISTS (SELECT 1 FROM dbo.MenuPermission mp WITH (UPDLOCK, HOLDLOCK)
          WHERE mp.MenuId = m.MenuId AND mp.PermissionId = p.PermissionId);

    IF EXISTS (
        SELECT 1 FROM @Expected e
        LEFT JOIN sys.columns c ON c.object_id = OBJECT_ID(N'dbo.' + e.TableName) AND c.name = e.ColumnName
        LEFT JOIN sys.types t ON t.user_type_id = c.user_type_id
        WHERE c.column_id IS NULL OR t.name <> e.TypeName OR c.max_length <> e.MaxLength OR c.scale <> e.Scale OR c.is_nullable <> 1
    )
        THROW 50004, 'Subcon v5 post-DDL verification failed.', 1;

    IF (SELECT COUNT(*) FROM dbo.MenuPermission mp JOIN dbo.Menu m ON m.MenuId=mp.MenuId
        JOIN dbo.Permission p ON p.PermissionId=mp.PermissionId
        WHERE m.MenuCode IN (N'SUBCON_SEND_OUT',N'SUBCON_RECEIVE_BACK') AND p.PermissionCode=N'CANCEL') <> 2
        THROW 50005, 'Subcon v5 cancellation capability verification failed.', 1;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
