/*
   Read-only verification script for dbo.PrMachineScheduleSegment pinned-window schema.
   Performs no writes.
*/
SET NOCOUNT ON;

SELECT
    CASE WHEN COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'PinPolicy') IS NOT NULL THEN 1 ELSE 0 END AS HasPinPolicy,
    CASE WHEN COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'PinSlotKey') IS NOT NULL THEN 1 ELSE 0 END AS HasPinSlotKey,
    CASE WHEN COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'RequestedWindowStartDateTime') IS NOT NULL THEN 1 ELSE 0 END AS HasRequestedWindowStart,
    CASE WHEN COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'RequestedWindowEndDateTime') IS NOT NULL THEN 1 ELSE 0 END AS HasRequestedWindowEnd,
    CASE WHEN EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
          AND name = N'CK_PrMachineScheduleSegment_PinPolicy'
          AND is_not_trusted = 0
    ) THEN 1 ELSE 0 END AS HasTrustedPinPolicyCheck,
    CASE WHEN EXISTS (
        SELECT 1 FROM sys.check_constraints
        WHERE parent_object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
          AND name = N'CK_PrMachineScheduleSegment_PinConsistency'
          AND is_not_trusted = 0
    ) THEN 1 ELSE 0 END AS HasTrustedPinConsistencyCheck,
    CASE WHEN EXISTS (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.PrMachineScheduleSegment')
          AND name = N'UX_PrMachineScheduleSegment_Set_PinSlotKey'
          AND is_unique = 1
    ) THEN 1 ELSE 0 END AS HasUniqueSetPinKeyIndex;

IF COL_LENGTH(N'dbo.PrMachineScheduleSegment', N'PinPolicy') IS NOT NULL
BEGIN
    SELECT
        PinPolicy,
        SegmentStatus,
        COUNT_BIG(*) AS SegmentCount
    FROM dbo.PrMachineScheduleSegment
    GROUP BY PinPolicy, SegmentStatus
    ORDER BY PinPolicy, SegmentStatus;
END;
