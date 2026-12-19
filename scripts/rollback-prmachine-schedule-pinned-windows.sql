/*
   Safe rollback for scripts/alter-prmachine-schedule-pinned-windows.sql.

   SAFETY RULE: Refuses to drop pinned-window columns if ANY current OR historical
   USER_WINDOW row exists in dbo.PrMachineScheduleSegment. Never converts pins to AUTO
   or destroys historical pin intent during downgrade.
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF OBJECT_ID(N'dbo.PrMachineScheduleSegment', N'U') IS NULL
BEGIN
    PRINT N'dbo.PrMachineScheduleSegment does not exist; nothing to roll back.';
    RETURN;
END;

IF COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'PinPolicy') IS NOT NULL
BEGIN
    DECLARE @pinnedCount bigint = 0;
    DECLARE @sql nvarchar(max) = N'
        SELECT @cnt = COUNT_BIG(*)
        FROM dbo.PrMachineScheduleSegment
        WHERE PinPolicy = N''USER_WINDOW''
           OR PinSlotKey IS NOT NULL
           OR RequestedWindowStartDateTime IS NOT NULL
           OR RequestedWindowEndDateTime IS NOT NULL;';
    EXEC sp_executesql @sql, N'@cnt bigint OUTPUT', @cnt = @pinnedCount OUTPUT;

    IF @pinnedCount > 0
        THROW 51020, 'Rollback refused: current or historical USER_WINDOW pinned segments exist in dbo.PrMachineScheduleSegment. Never destroy historical pin intent.', 1;
END;

IF EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
      AND name = N'UX_PrMachineScheduleSegment_Set_PinSlotKey')
    DROP INDEX UX_PrMachineScheduleSegment_Set_PinSlotKey ON dbo.PrMachineScheduleSegment;

IF EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
      AND name = N'CK_PrMachineScheduleSegment_PinConsistency')
    ALTER TABLE dbo.PrMachineScheduleSegment DROP CONSTRAINT CK_PrMachineScheduleSegment_PinConsistency;

IF EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
      AND name = N'CK_PrMachineScheduleSegment_PinPolicy')
    ALTER TABLE dbo.PrMachineScheduleSegment DROP CONSTRAINT CK_PrMachineScheduleSegment_PinPolicy;

DECLARE @dfName sysname;
SELECT @dfName = dc.name
FROM sys.default_constraints dc
JOIN sys.columns c
    ON c.object_id = dc.parent_object_id
   AND c.column_id = dc.parent_column_id
WHERE dc.parent_object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
  AND c.name = N'PinPolicy';

IF @dfName IS NOT NULL
BEGIN
    DECLARE @dropDfSql nvarchar(max) =
        N'ALTER TABLE dbo.PrMachineScheduleSegment DROP CONSTRAINT ' + QUOTENAME(@dfName) + N';';
    EXEC sp_executesql @dropDfSql;
END;

IF COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'RequestedWindowEndDateTime') IS NOT NULL
    ALTER TABLE dbo.PrMachineScheduleSegment DROP COLUMN RequestedWindowEndDateTime;

IF COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'RequestedWindowStartDateTime') IS NOT NULL
    ALTER TABLE dbo.PrMachineScheduleSegment DROP COLUMN RequestedWindowStartDateTime;

IF COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'PinSlotKey') IS NOT NULL
    ALTER TABLE dbo.PrMachineScheduleSegment DROP COLUMN PinSlotKey;

IF COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'PinPolicy') IS NOT NULL
    ALTER TABLE dbo.PrMachineScheduleSegment DROP COLUMN PinPolicy;

PRINT N'=== rollback-prmachine-schedule-pinned-windows complete ===';
