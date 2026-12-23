/*
   Additive schema migration for durable pinned multi-slot machine planning windows
   on dbo.PrMachineScheduleSegment.

   - Idempotent: safe to re-run.
   - Leaves existing rows as PinPolicy = 'AUTO' with NULL pin key/window columns.
   - Does NOT enable MACHINE_SCHEDULE_PLANNER_WRITE_ENABLED or
     MACHINE_SCHEDULE_SEGMENT_WRITE_ENABLED.
   - Does NOT add ScheduleCommitGroupId (deferred to Phase 3B committed-batch reversal).
   - Never run automatically on application startup.
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF OBJECT_ID(N'dbo.PrMachineScheduleSegment', N'U') IS NULL
    THROW 51015, 'Deploy scripts/create-machine-schedule-segments.sql first.', 1;
IF OBJECT_ID(N'dbo.PrMachineScheduleSegmentSet', N'U') IS NULL
    THROW 51016, 'Deploy scripts/create-machine-schedule-segment-sets.sql first.', 1;
IF COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'SegmentSetID') IS NULL
    THROW 51017, 'SegmentSetID column is missing from dbo.PrMachineScheduleSegment. Deploy create-machine-schedule-segment-sets.sql first.', 1;

IF COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'PinPolicy') IS NULL
BEGIN
    ALTER TABLE dbo.PrMachineScheduleSegment
        ADD PinPolicy nvarchar(20) NOT NULL
            CONSTRAINT DF_PrMachineScheduleSegment_PinPolicy DEFAULT (N'AUTO');
END;
GO

IF COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'PinSlotKey') IS NULL
BEGIN
    ALTER TABLE dbo.PrMachineScheduleSegment
        ADD PinSlotKey uniqueidentifier NULL;
END;
GO

IF COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'RequestedWindowStartDateTime') IS NULL
BEGIN
    ALTER TABLE dbo.PrMachineScheduleSegment
        ADD RequestedWindowStartDateTime datetime2 NULL;
END;
GO

IF COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'RequestedWindowEndDateTime') IS NULL
BEGIN
    ALTER TABLE dbo.PrMachineScheduleSegment
        ADD RequestedWindowEndDateTime datetime2 NULL;
END;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
      AND name = N'CK_PrMachineScheduleSegment_PinPolicy')
BEGIN
    ALTER TABLE dbo.PrMachineScheduleSegment WITH CHECK
        ADD CONSTRAINT CK_PrMachineScheduleSegment_PinPolicy
            CHECK ([PinPolicy] IN ('AUTO', 'USER_WINDOW'));
END;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
      AND name = N'CK_PrMachineScheduleSegment_PinConsistency')
BEGIN
    ALTER TABLE dbo.PrMachineScheduleSegment WITH CHECK
        ADD CONSTRAINT CK_PrMachineScheduleSegment_PinConsistency
            CHECK (
                ([PinPolicy] = 'AUTO'
                    AND [PinSlotKey] IS NULL
                    AND [RequestedWindowStartDateTime] IS NULL
                    AND [RequestedWindowEndDateTime] IS NULL)
                OR
                ([PinPolicy] = 'USER_WINDOW'
                    AND [SegmentSetID] IS NOT NULL
                    AND [PinSlotKey] IS NOT NULL
                    AND [PinSlotKey] <> '00000000-0000-0000-0000-000000000000'
                    AND [RequestedWindowStartDateTime] IS NOT NULL
                    AND [RequestedWindowEndDateTime] IS NOT NULL
                    AND [RequestedWindowStartDateTime] < [RequestedWindowEndDateTime]
                    AND [PlannedStartDateTime] >= [RequestedWindowStartDateTime]
                    AND [PlannedCompletionDateTime] <= [RequestedWindowEndDateTime])
            );
END;
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
      AND name = N'UX_PrMachineScheduleSegment_Set_PinSlotKey')
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_PrMachineScheduleSegment_Set_PinSlotKey
        ON dbo.PrMachineScheduleSegment (SegmentSetID, PinSlotKey)
        WHERE [PinPolicy] = 'USER_WINDOW'
          AND [SegmentSetID] IS NOT NULL
          AND [PinSlotKey] IS NOT NULL;
END;
GO

PRINT N'=== alter-prmachine-schedule-pinned-windows complete ===';
