/* Add typed material cutover evidence to an existing Work Order installation. */
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID(N'dbo.PrWorkOrderChangeLine', N'U') IS NULL
    OR OBJECT_ID(N'dbo.PrWorkOrderMaterial', N'U') IS NULL
    THROW 51140, 'Install the Production Work Order schema before upgrading its material cutover evidence.', 1;

BEGIN TRANSACTION;

IF COL_LENGTH(N'dbo.PrWorkOrderChangeLine', N'ReplacementMaterialID') IS NULL
    ALTER TABLE dbo.PrWorkOrderChangeLine ADD ReplacementMaterialID bigint NULL;
IF COL_LENGTH(N'dbo.PrWorkOrderChangeLine', N'RetainedRequiredQty') IS NULL
    ALTER TABLE dbo.PrWorkOrderChangeLine ADD RetainedRequiredQty decimal(18,4) NULL;
IF COL_LENGTH(N'dbo.PrWorkOrderChangeLine', N'ReplacementRequiredQty') IS NULL
    ALTER TABLE dbo.PrWorkOrderChangeLine ADD ReplacementRequiredQty decimal(18,4) NULL;
IF COL_LENGTH(N'dbo.PrWorkOrderChangeLine', N'CutoverOutputQty') IS NULL
    ALTER TABLE dbo.PrWorkOrderChangeLine ADD CutoverOutputQty decimal(18,4) NULL;

IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.PrWorkOrderChangeLine')
    AND ((name = N'ReplacementMaterialID' AND (system_type_id <> TYPE_ID(N'bigint') OR is_nullable = 0))
      OR (name IN (N'RetainedRequiredQty', N'ReplacementRequiredQty', N'CutoverOutputQty')
        AND (system_type_id <> TYPE_ID(N'decimal') OR precision <> 18 OR scale <> 4 OR is_nullable = 0))))
    THROW 51141, 'The material cutover columns have an unexpected type or precision.', 1;

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys
    WHERE parent_object_id = OBJECT_ID(N'dbo.PrWorkOrderChangeLine') AND name = N'FK_PrWorkOrderChangeLine_ReplacementMaterial')
    EXEC(N'ALTER TABLE dbo.PrWorkOrderChangeLine WITH CHECK ADD CONSTRAINT FK_PrWorkOrderChangeLine_ReplacementMaterial
        FOREIGN KEY (ReplacementMaterialID) REFERENCES dbo.PrWorkOrderMaterial (UID) ON DELETE NO ACTION;');

IF NOT EXISTS (SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.PrWorkOrderChangeLine') AND name = N'CK_PrWorkOrderChangeLine_RemainingMaterial')
    EXEC(N'ALTER TABLE dbo.PrWorkOrderChangeLine WITH CHECK ADD CONSTRAINT CK_PrWorkOrderChangeLine_RemainingMaterial
        CHECK (ReplacementMaterialID IS NULL OR (TargetUID IS NOT NULL AND ReplacementMaterialID <> TargetUID
            AND RetainedRequiredQty IS NOT NULL AND RetainedRequiredQty >= 0
            AND ReplacementRequiredQty IS NOT NULL AND ReplacementRequiredQty > 0
            AND CutoverOutputQty IS NOT NULL AND CutoverOutputQty > 0));');

IF NOT EXISTS (SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.PrWorkOrderChangeLine') AND name = N'UX_PrWorkOrderChangeLine_ReplacementMaterial')
    EXEC(N'CREATE UNIQUE INDEX UX_PrWorkOrderChangeLine_ReplacementMaterial
        ON dbo.PrWorkOrderChangeLine (ReplacementMaterialID) WHERE ReplacementMaterialID IS NOT NULL;');

COMMIT TRANSACTION;
