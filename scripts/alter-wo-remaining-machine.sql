/* Add the schedule-only machine reference to an existing Work Order installation. */
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.PrWorkOrderOperation', N'U') IS NULL
    OR OBJECT_ID(N'dbo.PrWorkOrderMachine', N'U') IS NULL
    THROW 51130, 'Install the Production Work Order schema before upgrading its scheduling reference.', 1;

BEGIN TRANSACTION;

IF COL_LENGTH(N'dbo.PrWorkOrderOperation', N'RemainingScheduleMachineID') IS NULL
    ALTER TABLE dbo.PrWorkOrderOperation ADD RemainingScheduleMachineID bigint NULL;

IF NOT EXISTS (SELECT 1 FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.PrWorkOrderOperation') AND name = N'RemainingScheduleMachineID'
      AND system_type_id = TYPE_ID(N'bigint') AND is_nullable = 1 AND default_object_id = 0)
    THROW 51131, 'RemainingScheduleMachineID must be nullable bigint without a default.', 1;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.PrWorkOrderMachine') AND name = N'UX_PrWorkOrderMachine_Operation_UID')
    CREATE UNIQUE INDEX UX_PrWorkOrderMachine_Operation_UID ON dbo.PrWorkOrderMachine (OperationID, UID);

IF NOT EXISTS (SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.PrWorkOrderOperation') AND name = N'IX_PrWorkOrderOperation_RemainingScheduleMachine')
    EXEC(N'CREATE INDEX IX_PrWorkOrderOperation_RemainingScheduleMachine
        ON dbo.PrWorkOrderOperation (RemainingScheduleMachineID) WHERE RemainingScheduleMachineID IS NOT NULL;');

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys
    WHERE parent_object_id = OBJECT_ID(N'dbo.PrWorkOrderOperation') AND name = N'FK_PrWorkOrderOperation_RemainingScheduleMachine')
    EXEC(N'ALTER TABLE dbo.PrWorkOrderOperation WITH CHECK
        ADD CONSTRAINT FK_PrWorkOrderOperation_RemainingScheduleMachine
        FOREIGN KEY (UID, RemainingScheduleMachineID)
        REFERENCES dbo.PrWorkOrderMachine (OperationID, UID) ON DELETE NO ACTION;');

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys
    WHERE parent_object_id = OBJECT_ID(N'dbo.PrWorkOrderOperation')
      AND referenced_object_id = OBJECT_ID(N'dbo.PrWorkOrderMachine')
      AND name = N'FK_PrWorkOrderOperation_RemainingScheduleMachine'
      AND delete_referential_action = 0 AND is_disabled = 0 AND is_not_trusted = 0)
    THROW 51132, 'The remaining-schedule machine foreign key must be enabled, trusted, and use NO ACTION.', 1;

COMMIT TRANSACTION;
