/*
===============================================================================
  ERPWeb Development Reset + 20 Clean Test Items Seed Script
  -----------------------------------------------------------------------------
  Purpose:
    1. Safely clears ALL transaction, ledger, costing, stock balance/lot,
       QA, subcontracting, BOM/production, sales, procurement, and approval
       instance data in the development database (ERPWeb).
    2. Resets transaction document running numbers (MsRunningNo, AdSmNum,
       AdSmNumDate) and IDENTITY seeds on cleared tables.
    3. Clears IvStockMaster (plus images, UOM conversions, lifecycle events,
       and item-specific vendor/customer price links) and re-seeds 20 proper
       items + 5 multi-UOM conversions ready for Inventory, Sales, Procurement,
       and Production testing.

  Preserved Intentionally:
    - Security & Auth: userlogin, Role, Permission, Menu, MenuPermission,
      RoleMenuPermission, UserRoleMapping, SecurityAuditEvent
    - Company / Org / Master Setup: Company, Branch, IvWarehouse, IvLocation,
      IvType, IvClass, IvSubClass, IvStatus, IvAreaCode, IvClassification,
      IvMSCode, MsUOM, MsLHDNUOM, SaTaxGroup, SaCountry, SaCurrency,
      SaPaymentTerm, SaLMW, SaSalesRep, SaCust*, POSupplier*, AdSmParam,
      AdLookupValue, AdDynamicReport, Rpt*
    - Workflow / Production / Costing Config: PoApprovalPolicy/Band/Level*,
      QaPolicy, SubconPolicy, PrWorkCentre, PrProcess, PrMachine, PrOperator,
      PrProductionLocation, PrShift*, PrPreventive, StockCostPolicyRevision,
      StockLedgerEpoch, StockPostingBranchSequence

  How to Run:
    - SSMS: Connect to .\SQLEXPRESS, select database ERPWeb, and Execute (F5).
    - CLI : sqlcmd -S .\SQLEXPRESS -d ERPWeb -E -C -I -i scripts\reset_dev_erp_and_seed_20_items.sql
===============================================================================
*/

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET NOCOUNT ON;
SET XACT_ABORT ON;

-----------------------------------------------------------------------
-- 0. SAFETY SWITCHES
-----------------------------------------------------------------------
DECLARE @Execute                   bit           = 1;  -- 0 = preview only; 1 = execute reset + seed
DECLARE @ExpectedDatabase          sysname       = N'ERPWeb';
DECLARE @SafetyPhrase              nvarchar(100) = N'RESET DEV ERP AND SEED 20 ITEMS';
DECLARE @ResetTransactionNumbering bit           = 1;

IF DB_NAME() IN (N'master', N'model', N'msdb', N'tempdb')
    THROW 51000, 'Refusing to run against a SQL Server system database.', 1;

-----------------------------------------------------------------------
-- 1. EXPLICIT ALLOW-LIST OF TRANSACTION, BOM & ITEM TABLES TO CLEAR
--    Anything not listed here is preserved.
-----------------------------------------------------------------------
DECLARE @Targets TABLE
(
    DeleteOrder   int          NOT NULL,
    ModuleName    nvarchar(30) NOT NULL,
    SchemaName    sysname      NOT NULL,
    TableName     sysname      NOT NULL,
    ResetIdentity bit          NOT NULL DEFAULT (1),
    ExpectEmpty   bit          NOT NULL DEFAULT (1),
    PRIMARY KEY (SchemaName, TableName)
);

-- Costing / replay / month-end derived state
INSERT INTO @Targets (DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity) VALUES
(  10, N'COSTING',     N'dbo', N'CostingRepairAuditEvent',                 1),
(  20, N'COSTING',     N'dbo', N'CostingRepairCase',                       1),
(  25, N'COSTING',     N'dbo', N'StockReplayEffect',                       1),
(  26, N'COSTING',     N'dbo', N'StockReplayRun',                          1),
(  27, N'COSTING',     N'dbo', N'StockCountReplayGeneration',              1),
(  28, N'COSTING',     N'dbo', N'StockCountCostBasis',                     1),
(  30, N'MONTHEND',    N'dbo', N'StockValuationPeriodSnapshotLine',        1),
(  40, N'MONTHEND',    N'dbo', N'StockValuationPeriodSnapshotHdr',         1),
(  50, N'MONTHEND',    N'dbo', N'StockPeriodSnapshotLine',                 1),
(  60, N'MONTHEND',    N'dbo', N'StockPeriodSnapshotHdr',                  1),
(  70, N'COSTING',     N'dbo', N'SalesReturnStandardCostVariance',         1),
(  80, N'COSTING',     N'dbo', N'SalesReturnCostAllocation',               1),
(  90, N'COSTING',     N'dbo', N'PurchaseCostAdjustment',                  1),
( 100, N'COSTING',     N'dbo', N'PurchaseReceiptCostSettlement',           1),
( 110, N'COSTING',     N'dbo', N'ProductionStandardCostVariance',          1),
( 115, N'COSTING',     N'dbo', N'ProductionCostRestatementFact',           1),
( 120, N'COSTING',     N'dbo', N'StockFifoLayerConsumption',               1),
( 130, N'COSTING',     N'dbo', N'StockFifoLayer',                          1),
( 140, N'COSTING',     N'dbo', N'StockCostState',                          1),
( 145, N'COSTING',     N'dbo', N'ItemStandardCostRevision',                1);

-- Quality Assurance transactions (QaPolicy preserved)
INSERT INTO @Targets (DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity) VALUES
( 150, N'QA',          N'dbo', N'QaFgAllocation',                          1),
( 152, N'QA',          N'dbo', N'QaFgGrant',                               1),
( 154, N'QA',          N'dbo', N'QaNonGoodAllocation',                     1),
( 156, N'QA',          N'dbo', N'QaNonGoodGrant',                          1),
( 158, N'QA',          N'dbo', N'QaPhysicalAllocation',                    1),
( 160, N'QA',          N'dbo', N'QaPhysicalHold',                          1),
( 162, N'QA',          N'dbo', N'QaLogicalHold',                           1),
( 164, N'QA',          N'dbo', N'QaReceiptAllocation',                     1),
( 166, N'QA',          N'dbo', N'QaReceiptGrant',                          1),
( 168, N'QA',          N'dbo', N'QaReceiptBatchLink',                      1),
( 170, N'QA',          N'dbo', N'QaCorrectiveAction',                      1),
( 172, N'QA',          N'dbo', N'QaDispositionLine',                       1),
( 174, N'QA',          N'dbo', N'QaInspectionAttempt',                     1),
( 176, N'QA',          N'dbo', N'QaInspection',                            1),
( 178, N'QA',          N'dbo', N'QaAuditEvent',                            1),
( 180, N'QA',          N'dbo', N'QaCaseLine',                              1),
( 182, N'QA',          N'dbo', N'QaCase',                                  1);

-- Subcontracting transactions (SubconPolicy preserved)
INSERT INTO @Targets (DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity) VALUES
( 185, N'SUBCON',      N'dbo', N'SubconCustodyAllocation',                 1),
( 186, N'SUBCON',      N'dbo', N'SubconReceiptLine',                       1),
( 187, N'SUBCON',      N'dbo', N'SubconReceipt',                           1),
( 188, N'SUBCON',      N'dbo', N'SubconDispatchLine',                      1),
( 189, N'SUBCON',      N'dbo', N'SubconDispatch',                          1),
( 190, N'SUBCON',      N'dbo', N'SubconPostingLink',                       1),
( 191, N'SUBCON',      N'dbo', N'SubconSupplierAssignment',                1),
( 192, N'SUBCON',      N'dbo', N'SubconJobSourceSnapshot',                 1),
( 193, N'SUBCON',      N'dbo', N'SubconJobOutput',                         1),
( 194, N'SUBCON',      N'dbo', N'SubconJobMaterial',                       1),
( 195, N'SUBCON',      N'dbo', N'SubconJob',                               1);

-- Production costing / FG / stock return / stock adjustment / WO transfer evidence
INSERT INTO @Targets (DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity) VALUES
( 200, N'PRODUCTION',  N'dbo', N'PrPoolDependency',                        1),
( 210, N'PRODUCTION',  N'dbo', N'PrValuationEvidence',                     1),
( 220, N'PRODUCTION',  N'dbo', N'PrPoolValuation',                         0),
( 230, N'PRODUCTION',  N'dbo', N'PrFinishedGoodPriceSnapshot',             1),
( 240, N'PRODUCTION',  N'dbo', N'PrFinishedGoodFact',                      1),
( 250, N'PRODUCTION',  N'dbo', N'PrFinishedGoodSource',                    1),
( 260, N'PRODUCTION',  N'dbo', N'PrFinishedGoodLotOrigin',                 0),
( 270, N'PRODUCTION',  N'dbo', N'PrFinishedGoodReceipt',                   0),
( 272, N'PRODUCTION',  N'dbo', N'PrProductionStockReturnPriceSnapshot',    1),
( 274, N'PRODUCTION',  N'dbo', N'PrProductionStockReturnFact',             1),
( 276, N'PRODUCTION',  N'dbo', N'PrProductionStockReturnLine',             1),
( 278, N'PRODUCTION',  N'dbo', N'PrProductionStockReturn',                 0),
( 280, N'PRODUCTION',  N'dbo', N'PrProductionStockAdjustmentFact',         1),
( 282, N'PRODUCTION',  N'dbo', N'PrProductionStockAdjustmentLine',         1),
( 284, N'PRODUCTION',  N'dbo', N'PrProductionStockAdjustment',             0),
( 286, N'PRODUCTION',  N'dbo', N'PrProductionWorkOrderTransferFact',       1),
( 288, N'PRODUCTION',  N'dbo', N'PrWorkOrderTransfer',                     1);

-- Production execution: Quick Entry / Scheduling / Material Issue / Daily Output / WIP / WO
INSERT INTO @Targets (DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity) VALUES
( 290, N'PRODUCTION',  N'dbo', N'PrQuickEntryAction',                      1),
( 292, N'PRODUCTION',  N'dbo', N'PrQuickEntryBatch',                       1),
( 294, N'PRODUCTION',  N'dbo', N'PrQuickEntryCreateIntent',                1),
( 296, N'PRODUCTION',  N'dbo', N'PrQuickEntryWorkingDraft',                1),
( 300, N'PRODUCTION',  N'dbo', N'PrProductionMovementAllocation',          1),
( 305, N'PRODUCTION',  N'dbo', N'PrProductionConversionCostFact',          1),
( 310, N'PRODUCTION',  N'dbo', N'PrMaterialIssueLine',                     1),
( 320, N'PRODUCTION',  N'dbo', N'PrMaterialMovement',                      1),
( 330, N'PRODUCTION',  N'dbo', N'PrProductionBalLotMovement',              1),
( 340, N'PRODUCTION',  N'dbo', N'PrProductionBalLot',                      1),
( 350, N'PRODUCTION',  N'dbo', N'PrProductionOutputMaterial',              1),
( 360, N'PRODUCTION',  N'dbo', N'PrProductionOutput',                      1),
( 370, N'PRODUCTION',  N'dbo', N'PrProductionPostingLink',                 1),
( 380, N'PRODUCTION',  N'dbo', N'WIPItemBalLoc',                           0),
( 382, N'PRODUCTION',  N'dbo', N'PrMachineScheduleReadinessEvidence',      1),
( 384, N'PRODUCTION',  N'dbo', N'PrMachineScheduleAllocationSegment',      1),
( 386, N'PRODUCTION',  N'dbo', N'PrMachineScheduleAllocation',             1),
( 388, N'PRODUCTION',  N'dbo', N'PrMachineScheduleSegment',                1),
( 389, N'PRODUCTION',  N'dbo', N'PrMachineScheduleSegmentSet',             1),
( 390, N'PRODUCTION',  N'dbo', N'PrWorkOrderChangeLine',                   1),
( 392, N'PRODUCTION',  N'dbo', N'PrWorkOrderChange',                       1),
( 394, N'PRODUCTION',  N'dbo', N'PrWorkOrderDemandAllocation',             1),
( 396, N'PRODUCTION',  N'dbo', N'PrWorkOrderScheduleHold',                 1),
( 410, N'PRODUCTION',  N'dbo', N'PrWorkOrderLabour',                       1),
( 420, N'PRODUCTION',  N'dbo', N'PrWorkOrderMachine',                      1),
( 430, N'PRODUCTION',  N'dbo', N'PrWorkOrderResource',                     1),
( 440, N'PRODUCTION',  N'dbo', N'PrWorkOrderMaterial',                     1),
( 450, N'PRODUCTION',  N'dbo', N'PrWorkOrderOperation',                    1),
( 460, N'PRODUCTION',  N'dbo', N'PrWorkOrderRouteStep',                    1),
( 470, N'PRODUCTION',  N'dbo', N'PrWorkOrderAudit',                        1),
( 480, N'PRODUCTION',  N'dbo', N'PrWorkOrder',                             1);

-- BOM / Product definitions (cleared because old BOMs reference deleted items)
INSERT INTO @Targets (DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity) VALUES
( 490, N'BOM',         N'dbo', N'PrBomMaterialBranchDefault',              1),
( 491, N'BOM',         N'dbo', N'PrBomLabourRequirement',                  1),
( 492, N'BOM',         N'dbo', N'PrBomLabourStandard',                     1),
( 493, N'BOM',         N'dbo', N'PrBomMachineOption',                      1),
( 494, N'BOM',         N'dbo', N'PrDefBOM',                                1),
( 495, N'BOM',         N'dbo', N'PrBomOperation',                          1),
( 496, N'BOM',         N'dbo', N'PrBomRouteStep',                          1),
( 497, N'BOM',         N'dbo', N'PrBomHdr',                                1),
( 498, N'BOM',         N'dbo', N'PrDefLabour',                             0),
( 499, N'BOM',         N'dbo', N'PrDefMachine',                            0),
( 500, N'BOM',         N'dbo', N'PrDefProcess',                            0),
( 501, N'BOM',         N'dbo', N'PrDefWCenter',                            0),
( 502, N'BOM',         N'dbo', N'PrDefMas',                                0);

-- Legacy production schedule snapshots & machine maintenance activity
INSERT INTO @Targets (DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity) VALUES
( 510, N'PRODUCTION',  N'dbo', N'PrSchDailyProd',                          1),
( 520, N'PRODUCTION',  N'dbo', N'PrSchBOM',                                0),
( 530, N'PRODUCTION',  N'dbo', N'PrSchLabour',                             0),
( 540, N'PRODUCTION',  N'dbo', N'PrSchMachine',                            0),
( 550, N'PRODUCTION',  N'dbo', N'PrSchProcess',                            0),
( 560, N'PRODUCTION',  N'dbo', N'PrSchWCenter',                            0),
( 570, N'PRODUCTION',  N'dbo', N'PrSchMas',                                0),
( 580, N'PRODUCTION',  N'dbo', N'PrMacMaintenanceImages',                  1),
( 590, N'PRODUCTION',  N'dbo', N'PrMacMaintenance',                        1);

-- Sales documents, delivery trips/requests, price change batches, item-specific pricing, e-Invoice logs
INSERT INTO @Targets (DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity) VALUES
( 600, N'SALES',       N'dbo', N'SaDocApplicationBackfillSkip',            1),
( 610, N'SALES',       N'dbo', N'SaDocApplication',                        1),
( 620, N'SALES',       N'dbo', N'SaEInvoiceLog',                           1),
( 630, N'SALES',       N'dbo', N'EInvDocSubmission',                       1),
( 632, N'SALES',       N'dbo', N'SaDeliveryPodAttachment',                 1),
( 634, N'SALES',       N'dbo', N'SaDeliveryAttemptDo',                     1),
( 636, N'SALES',       N'dbo', N'SaDeliveryAttempt',                       1),
( 638, N'SALES',       N'dbo', N'SaDeliveryTripStopDo',                    1),
( 640, N'SALES',       N'dbo', N'SaDeliveryTripStop',                      1),
( 642, N'SALES',       N'dbo', N'SaDeliveryTrip',                          1),
( 644, N'SALES',       N'dbo', N'SaDeliveryRequestStockReservation',       1),
( 646, N'SALES',       N'dbo', N'SaDeliveryRequestAudit',                  1),
( 648, N'SALES',       N'dbo', N'SaDeliveryRequestSource',                 1),
( 650, N'SALES',       N'dbo', N'SaDeliveryRequest',                       1),
( 652, N'SALES',       N'dbo', N'SaPriceChangeLine',                       1),
( 654, N'SALES',       N'dbo', N'SaPriceChangeBatch',                      1),
( 656, N'SALES',       N'dbo', N'AdSoExtensionFieldValue',                 1),
( 660, N'SALES',       N'dbo', N'SaCDNDetail',                             0),
( 665, N'SALES',       N'dbo', N'SaCDN',                                   0),
( 670, N'SALES',       N'dbo', N'SaInvoiceDetail',                         1),
( 675, N'SALES',       N'dbo', N'SaInvoice',                               0),
( 680, N'SALES',       N'dbo', N'SaDODetail',                              0),
( 685, N'SALES',       N'dbo', N'SaDO',                                    0),
( 690, N'SALES',       N'dbo', N'SaSODetail',                              0),
( 695, N'SALES',       N'dbo', N'SaSO',                                    0),
( 700, N'SALES',       N'dbo', N'SaQTDetail',                              0),
( 705, N'SALES',       N'dbo', N'SaQT',                                    0),
( 710, N'SALES_ITEM',  N'dbo', N'IvCustPrice',                             1),
( 712, N'SALES_ITEM',  N'dbo', N'SaItemCust',                              0),
( 714, N'SALES_ITEM',  N'dbo', N'SaDisGroupItem',                          1);

-- Procurement documents, sourcing, approvals (instances only; policies preserved), attachments, item links
INSERT INTO @Targets (DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity) VALUES
( 750, N'PROCUREMENT', N'dbo', N'PoApprovalDecision',                      1),
( 752, N'PROCUREMENT', N'dbo', N'PoApprovalEvent',                         1),
( 754, N'PROCUREMENT', N'dbo', N'PoApprovalAssignee',                      1),
( 756, N'PROCUREMENT', N'dbo', N'PoApprovalInstance',                      1),
( 758, N'PROCUREMENT', N'dbo', N'PoApprovalCutoverExemption',              1),
( 760, N'PROCUREMENT', N'dbo', N'PoDeliveryFollowUp',                      1),
( 762, N'PROCUREMENT', N'dbo', N'PoSourcingConversionLine',                1),
( 764, N'PROCUREMENT', N'dbo', N'PoSourcingConversion',                    1),
( 766, N'PROCUREMENT', N'dbo', N'PoSourcingAwardLine',                     1),
( 768, N'PROCUREMENT', N'dbo', N'PoSourcingAward',                         1),
( 770, N'PROCUREMENT', N'dbo', N'PoSourcingQuoteLine',                     1),
( 772, N'PROCUREMENT', N'dbo', N'PoSourcingQuote',                         1),
( 774, N'PROCUREMENT', N'dbo', N'PoSourcingSupplier',                      1),
( 776, N'PROCUREMENT', N'dbo', N'PoSourcingAttachment',                    1),
( 778, N'PROCUREMENT', N'dbo', N'PoSourcingEvent',                         1),
( 780, N'PROCUREMENT', N'dbo', N'PoSourcingLine',                          1),
( 782, N'PROCUREMENT', N'dbo', N'PoSourcingHdr',                           1),
( 790, N'PROCUREMENT', N'dbo', N'AdPoExtensionFieldValue',                 1),
( 800, N'PROCUREMENT', N'dbo', N'POPRAttachFile',                          0),
( 810, N'PROCUREMENT', N'dbo', N'POAttachFile',                            0),
( 820, N'PROCUREMENT', N'dbo', N'PoCdnDetail',                             0),
( 830, N'PROCUREMENT', N'dbo', N'PoCdn',                                   0),
( 840, N'PROCUREMENT', N'dbo', N'POSbCdnDetail',                           0),
( 850, N'PROCUREMENT', N'dbo', N'POSbCdn',                                 0),
( 860, N'PROCUREMENT', N'dbo', N'POSbInvoiceDetail',                       0),
( 870, N'PROCUREMENT', N'dbo', N'POSbInvoice',                             0),
( 880, N'PROCUREMENT', N'dbo', N'POInvoiceDetail',                         0),
( 890, N'PROCUREMENT', N'dbo', N'POInvoice',                               0),
( 900, N'PROCUREMENT', N'dbo', N'POCJDetail',                              0),
( 910, N'PROCUREMENT', N'dbo', N'POCJ',                                    0),
( 920, N'PROCUREMENT', N'dbo', N'PODetail',                                0),
( 930, N'PROCUREMENT', N'dbo', N'POOrder',                                 0),
( 940, N'PROCUREMENT', N'dbo', N'POPRDtl',                                 0),
( 950, N'PROCUREMENT', N'dbo', N'POPR',                                    0),
( 960, N'PO_ITEM',     N'dbo', N'POVendorByItem',                          1),
( 962, N'PO_ITEM',     N'dbo', N'POPurItem',                               1);

-- Inventory execution / balances / lots / stock count / period close
INSERT INTO @Targets (DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity) VALUES
(1000, N'INVENTORY',   N'dbo', N'IvStockCountLine',                        1),
(1010, N'INVENTORY',   N'dbo', N'IvStockCountHdr',                         1),
(1020, N'MONTHEND',    N'dbo', N'IvPeriodCloseBal',                        1),
(1030, N'MONTHEND',    N'dbo', N'IvPeriodCloseHdr',                        1),
(1040, N'INVENTORY',   N'dbo', N'IvTrxHistory',                            1),
(1050, N'INVENTORY',   N'dbo', N'IvTrxBatchDetail',                        1),
(1060, N'INVENTORY',   N'dbo', N'IvTrxBatch',                              1),
(1070, N'INVENTORY',   N'dbo', N'IvBalLoc',                                1),
(1080, N'INVENTORY',   N'dbo', N'IvLot',                                   1);

-- Stock ledger posting & valuation facts (StockLedgerEpoch & StockPostingBranchSequence preserved)
INSERT INTO @Targets (DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity) VALUES
(1100, N'COSTING',     N'dbo', N'StockValuationFact',                      1),
(1110, N'COSTING',     N'dbo', N'StockPosting',                            1);

-- Item Master & direct children (ExpectEmpty = 0 for tables re-seeded below)
INSERT INTO @Targets (DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity, ExpectEmpty) VALUES
(1200, N'ITEM_MASTER', N'dbo', N'IvItemUomConversion',                     1, 0),
(1210, N'ITEM_MASTER', N'dbo', N'IvStockMasterImage',                      1, 1),
(1220, N'ITEM_MASTER', N'dbo', N'IvStockMasterLifecycleEvent',             1, 1),
(1230, N'ITEM_MASTER', N'dbo', N'IvStockMaster',                           0, 0);

-----------------------------------------------------------------------
-- 2. PREVIEW MODE
-----------------------------------------------------------------------
IF @Execute = 0
BEGIN
    SELECT
        t.DeleteOrder,
        t.ModuleName,
        t.SchemaName + N'.' + t.TableName AS TableName,
        CASE WHEN o.ObjectId IS NULL THEN N'MISSING / SKIPPED' ELSE N'FOUND' END AS TableStatus,
        COALESCE(
            (SELECT SUM(ps.row_count)
             FROM sys.dm_db_partition_stats ps
             WHERE ps.object_id = o.ObjectId AND ps.index_id IN (0, 1)), 0
        ) AS ApproxRows
    FROM @Targets t
    CROSS APPLY (SELECT OBJECT_ID(QUOTENAME(t.SchemaName) + N'.' + QUOTENAME(t.TableName), N'U') AS ObjectId) o
    ORDER BY t.DeleteOrder;

    PRINT N'PREVIEW ONLY. Set @Execute = 1 to run the reset and seed 20 items.';
    RETURN;
END;

-----------------------------------------------------------------------
-- 3. EXECUTION SAFETY GATES
-----------------------------------------------------------------------
IF DB_NAME() <> @ExpectedDatabase
    THROW 51002, 'Current database does not match @ExpectedDatabase (ERPWeb). Aborting.', 1;

IF @SafetyPhrase <> N'RESET DEV ERP AND SEED 20 ITEMS'
    THROW 51003, 'Safety phrase mismatch. Aborting.', 1;

-----------------------------------------------------------------------
-- 4. WORK TABLES
-----------------------------------------------------------------------
CREATE TABLE #DeleteCounts
(
    DeleteOrder int           NOT NULL,
    ModuleName  nvarchar(30)  NOT NULL,
    TableName   nvarchar(300) NOT NULL,
    RowsDeleted bigint        NOT NULL
);

CREATE TABLE #TouchedFk
(
    ParentSchema   sysname NOT NULL,
    ParentTable    sysname NOT NULL,
    ConstraintName sysname NOT NULL,
    WasDisabled    bit     NOT NULL,
    WasNotTrusted  bit     NOT NULL,
    PRIMARY KEY (ParentSchema, ParentTable, ConstraintName)
);

CREATE TABLE #TouchedTrigger
(
    TableSchema sysname NOT NULL,
    TableName   sysname NOT NULL,
    TriggerName sysname NOT NULL,
    PRIMARY KEY (TableSchema, TableName, TriggerName)
);

BEGIN TRY
    BEGIN TRANSACTION;

    -------------------------------------------------------------------
    -- 5. TEMPORARILY DISABLE ONLY RELEVANT FKs
    -------------------------------------------------------------------
    INSERT INTO #TouchedFk (ParentSchema, ParentTable, ConstraintName, WasDisabled, WasNotTrusted)
    SELECT DISTINCT
        OBJECT_SCHEMA_NAME(fk.parent_object_id),
        OBJECT_NAME(fk.parent_object_id),
        fk.name,
        fk.is_disabled,
        fk.is_not_trusted
    FROM sys.foreign_keys fk
    WHERE fk.parent_object_id IN (
              SELECT OBJECT_ID(QUOTENAME(t.SchemaName) + N'.' + QUOTENAME(t.TableName), N'U')
              FROM @Targets t
              WHERE OBJECT_ID(QUOTENAME(t.SchemaName) + N'.' + QUOTENAME(t.TableName), N'U') IS NOT NULL)
       OR fk.referenced_object_id IN (
              SELECT OBJECT_ID(QUOTENAME(t.SchemaName) + N'.' + QUOTENAME(t.TableName), N'U')
              FROM @Targets t
              WHERE OBJECT_ID(QUOTENAME(t.SchemaName) + N'.' + QUOTENAME(t.TableName), N'U') IS NOT NULL);

    DECLARE
        @Schema        sysname,
        @Table         sysname,
        @Constraint    sysname,
        @Sql           nvarchar(max),
        @WasNotTrusted bit;

    DECLARE fk_disable CURSOR LOCAL FAST_FORWARD FOR
        SELECT ParentSchema, ParentTable, ConstraintName
        FROM #TouchedFk
        WHERE WasDisabled = 0
        ORDER BY ParentSchema, ParentTable, ConstraintName;

    OPEN fk_disable;
    FETCH NEXT FROM fk_disable INTO @Schema, @Table, @Constraint;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @Sql = N'ALTER TABLE ' + QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table)
                 + N' NOCHECK CONSTRAINT ' + QUOTENAME(@Constraint) + N';';
        EXEC sys.sp_executesql @Sql;
        FETCH NEXT FROM fk_disable INTO @Schema, @Table, @Constraint;
    END;
    CLOSE fk_disable;
    DEALLOCATE fk_disable;

    -------------------------------------------------------------------
    -- 6. TEMPORARILY DISABLE ENABLED DML TRIGGERS ON TARGETS
    -------------------------------------------------------------------
    INSERT INTO #TouchedTrigger (TableSchema, TableName, TriggerName)
    SELECT
        OBJECT_SCHEMA_NAME(tr.parent_id),
        OBJECT_NAME(tr.parent_id),
        tr.name
    FROM sys.triggers tr
    WHERE tr.parent_class = 1
      AND tr.is_disabled = 0
      AND tr.parent_id IN (
          SELECT OBJECT_ID(QUOTENAME(t.SchemaName) + N'.' + QUOTENAME(t.TableName), N'U')
          FROM @Targets t
          WHERE OBJECT_ID(QUOTENAME(t.SchemaName) + N'.' + QUOTENAME(t.TableName), N'U') IS NOT NULL);

    DECLARE trigger_disable CURSOR LOCAL FAST_FORWARD FOR
        SELECT TableSchema, TableName, TriggerName
        FROM #TouchedTrigger
        ORDER BY TableSchema, TableName, TriggerName;

    OPEN trigger_disable;
    FETCH NEXT FROM trigger_disable INTO @Schema, @Table, @Constraint;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @Sql = N'DISABLE TRIGGER ' + QUOTENAME(@Constraint)
                 + N' ON ' + QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table) + N';';
        EXEC sys.sp_executesql @Sql;
        FETCH NEXT FROM trigger_disable INTO @Schema, @Table, @Constraint;
    END;
    CLOSE trigger_disable;
    DEALLOCATE trigger_disable;

    -------------------------------------------------------------------
    -- 7. DELETE ALL TARGET TABLES
    -------------------------------------------------------------------
    DECLARE
        @DeleteOrder   int,
        @ModuleName    nvarchar(30),
        @ResetIdentity bit,
        @Rows          bigint;

    DECLARE target_delete CURSOR LOCAL FAST_FORWARD FOR
        SELECT DeleteOrder, ModuleName, SchemaName, TableName, ResetIdentity
        FROM @Targets
        ORDER BY DeleteOrder;

    OPEN target_delete;
    FETCH NEXT FROM target_delete INTO @DeleteOrder, @ModuleName, @Schema, @Table, @ResetIdentity;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        IF OBJECT_ID(QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table), N'U') IS NOT NULL
        BEGIN
            SET @Rows = 0;
            SET @Sql = N'DELETE FROM ' + QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table)
                     + N'; SET @DeletedRows = @@ROWCOUNT;';
            EXEC sys.sp_executesql @Sql, N'@DeletedRows bigint OUTPUT', @DeletedRows = @Rows OUTPUT;

            INSERT INTO #DeleteCounts (DeleteOrder, ModuleName, TableName, RowsDeleted)
            VALUES (@DeleteOrder, @ModuleName, QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table), @Rows);
        END;
        FETCH NEXT FROM target_delete INTO @DeleteOrder, @ModuleName, @Schema, @Table, @ResetIdentity;
    END;
    CLOSE target_delete;
    DEALLOCATE target_delete;

    -------------------------------------------------------------------
    -- 8. RESET IDENTITY SEEDS ON EMPTIED TARGET TABLES
    -------------------------------------------------------------------
    DECLARE
        @ObjectId  int,
        @Seed      decimal(38,0),
        @Increment decimal(38,0),
        @Reseed    decimal(38,0);

    DECLARE identity_reset CURSOR LOCAL FAST_FORWARD FOR
        SELECT
            t.SchemaName,
            t.TableName,
            OBJECT_ID(QUOTENAME(t.SchemaName) + N'.' + QUOTENAME(t.TableName), N'U')
        FROM @Targets t
        WHERE t.ResetIdentity = 1
          AND OBJECT_ID(QUOTENAME(t.SchemaName) + N'.' + QUOTENAME(t.TableName), N'U') IS NOT NULL
          AND EXISTS (
              SELECT 1
              FROM sys.identity_columns ic
              WHERE ic.object_id = OBJECT_ID(QUOTENAME(t.SchemaName) + N'.' + QUOTENAME(t.TableName), N'U'))
        ORDER BY t.DeleteOrder;

    OPEN identity_reset;
    FETCH NEXT FROM identity_reset INTO @Schema, @Table, @ObjectId;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SELECT TOP (1)
            @Seed = CONVERT(decimal(38,0), ic.seed_value),
            @Increment = CONVERT(decimal(38,0), ic.increment_value)
        FROM sys.identity_columns ic
        WHERE ic.object_id = @ObjectId
          AND ic.last_value IS NOT NULL;

        IF @@ROWCOUNT > 0
        BEGIN
            SET @Reseed = @Seed - @Increment;
            SET @Sql = N'DBCC CHECKIDENT (N''' + REPLACE(@Schema + N'.' + @Table, N'''', N'''''')
                     + N''', RESEED, ' + CONVERT(nvarchar(50), @Reseed) + N') WITH NO_INFOMSGS;';
            EXEC sys.sp_executesql @Sql;
        END;

        FETCH NEXT FROM identity_reset INTO @Schema, @Table, @ObjectId;
    END;
    CLOSE identity_reset;
    DEALLOCATE identity_reset;

    -------------------------------------------------------------------
    -- 9. RESET TRANSACTION DOCUMENT NUMBERING COUNTERS
    -------------------------------------------------------------------
    IF @ResetTransactionNumbering = 1
    BEGIN
        IF OBJECT_ID(N'dbo.MsRunningNo', N'U') IS NOT NULL
        BEGIN
            UPDATE dbo.MsRunningNo
            SET LastNo     = 0,
                [Updated]  = GETDATE(),
                UpdatedUID = N'RESET'
            WHERE DocKey IN (
                N'IV_BATCH',
                N'IV_STOCK_COUNT',
                N'PR_WORK_ORDER',
                N'PR_DAILY_OUTPUT',
                N'QA_CASE',
                N'SA_INV'
            )
            OR DocKey LIKE N'SA_INV[_]%';
        END;

        IF OBJECT_ID(N'dbo.AdSmNum', N'U') IS NOT NULL
        BEGIN
            UPDATE dbo.AdSmNum
            SET Seq        = 1,
                Updated    = GETDATE(),
                UpdatedUID = N'RESET'
            WHERE NumCd IN (
                N'QT', N'SO', N'DO', N'DR', N'DT', N'INV', N'CN', N'DN',
                N'PR', N'PO', N'PO_INV', N'PCN', N'PDN',
                N'PO_SBI', N'PO_SBC', N'PO_SBD'
            );
        END;

        IF OBJECT_ID(N'dbo.AdSmNumDate', N'U') IS NOT NULL
        BEGIN
            UPDATE dbo.AdSmNumDate
            SET Seq     = 1,
                Updated = GETDATE(),
                UserID  = N'RESET'
            WHERE NumCd IN (
                N'QT', N'SO', N'DO', N'DR', N'DT', N'INV', N'CN', N'DN',
                N'PR', N'PO', N'PO_INV', N'PCN', N'PDN',
                N'PO_SBI', N'PO_SBC', N'PO_SBD'
            );
        END;
    END;

    -------------------------------------------------------------------
    -- 10. ENSURE SUPPORTING MASTER LOOKUPS (IvType, IvClass, MsUOM)
    -------------------------------------------------------------------
    DECLARE @CompanyCode nvarchar(5)  = N'DEMO';
    DECLARE @BranchCode  nvarchar(5)  = N'HQ';
    DECLARE @LocCode     nvarchar(10) = N'MAIN';
    DECLARE @User        nvarchar(10) = N'ADM01';
    DECLARE @Now         datetime     = GETDATE();
    DECLARE @NowUtc      datetime2    = SYSUTCDATETIME();

    -- IvType
    IF NOT EXISTS (SELECT 1 FROM dbo.IvType WHERE CompanyCode = @CompanyCode AND TypeCode = N'FG')
        INSERT INTO dbo.IvType (TypeCode, TypeName, TypeDesc, Created, UserID, Updated, UpdatedUID, CompanyCode, BranchCode, Active, LocationCode, KeepStock)
        VALUES (N'FG', N'Finished Goods', N'Finished Goods', @Now, @User, @Now, @User, @CompanyCode, @BranchCode, 1, N'MAIN', 1);

    IF NOT EXISTS (SELECT 1 FROM dbo.IvType WHERE CompanyCode = @CompanyCode AND TypeCode = N'RM')
        INSERT INTO dbo.IvType (TypeCode, TypeName, TypeDesc, Created, UserID, Updated, UpdatedUID, CompanyCode, BranchCode, Active, LocationCode, KeepStock)
        VALUES (N'RM', N'RAW Material', N'RAW Material', @Now, @User, @Now, @User, @CompanyCode, @BranchCode, 1, N'MAIN', 1);

    IF NOT EXISTS (SELECT 1 FROM dbo.IvType WHERE CompanyCode = @CompanyCode AND TypeCode = N'SFG')
        INSERT INTO dbo.IvType (TypeCode, TypeName, TypeDesc, Created, UserID, Updated, UpdatedUID, CompanyCode, BranchCode, Active, LocationCode, KeepStock)
        VALUES (N'SFG', N'Semi-Finished Goods', N'Sub-assemblies and intermediate manufactured items', @Now, @User, @Now, @User, @CompanyCode, @BranchCode, 1, N'MAIN', 1);

    IF NOT EXISTS (SELECT 1 FROM dbo.IvType WHERE CompanyCode = @CompanyCode AND TypeCode = N'PKG')
        INSERT INTO dbo.IvType (TypeCode, TypeName, TypeDesc, Created, UserID, Updated, UpdatedUID, CompanyCode, BranchCode, Active, LocationCode, KeepStock)
        VALUES (N'PKG', N'Packaging Material', N'Cartons, labels and packaging supplies', @Now, @User, @Now, @User, @CompanyCode, @BranchCode, 1, N'MAIN', 1);

    IF NOT EXISTS (SELECT 1 FROM dbo.IvType WHERE CompanyCode = @CompanyCode AND TypeCode = N'TRD')
        INSERT INTO dbo.IvType (TypeCode, TypeName, TypeDesc, Created, UserID, Updated, UpdatedUID, CompanyCode, BranchCode, Active, LocationCode, KeepStock)
        VALUES (N'TRD', N'Trading Goods', N'Purchased goods held for direct resale', @Now, @User, @Now, @User, @CompanyCode, @BranchCode, 1, N'MAIN', 1);

    IF NOT EXISTS (SELECT 1 FROM dbo.IvType WHERE CompanyCode = @CompanyCode AND TypeCode = N'SVC')
        INSERT INTO dbo.IvType (TypeCode, TypeName, TypeDesc, Created, UserID, Updated, UpdatedUID, CompanyCode, BranchCode, Active, LocationCode, KeepStock)
        VALUES (N'SVC', N'Service / Non-Stock', N'Non-inventory service and freight charges', @Now, @User, @Now, @User, @CompanyCode, @BranchCode, 1, N'MAIN', 0);

    -- IvClass
    IF NOT EXISTS (SELECT 1 FROM dbo.IvClass WHERE CompanyCode = @CompanyCode AND IClassCode = N'ASS')
        INSERT INTO dbo.IvClass (IClassCode, IDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode)
        VALUES (N'ASS', N'Assembly', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN');

    IF NOT EXISTS (SELECT 1 FROM dbo.IvClass WHERE CompanyCode = @CompanyCode AND IClassCode = N'ELEC')
        INSERT INTO dbo.IvClass (IClassCode, IDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode)
        VALUES (N'ELEC', N'Electronics', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN');

    IF NOT EXISTS (SELECT 1 FROM dbo.IvClass WHERE CompanyCode = @CompanyCode AND IClassCode = N'MECH')
        INSERT INTO dbo.IvClass (IClassCode, IDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode)
        VALUES (N'MECH', N'Mechanical', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN');

    IF NOT EXISTS (SELECT 1 FROM dbo.IvClass WHERE CompanyCode = @CompanyCode AND IClassCode = N'CHEM')
        INSERT INTO dbo.IvClass (IClassCode, IDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode)
        VALUES (N'CHEM', N'Chemical & Adhesive', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN');

    IF NOT EXISTS (SELECT 1 FROM dbo.IvClass WHERE CompanyCode = @CompanyCode AND IClassCode = N'PACK')
        INSERT INTO dbo.IvClass (IClassCode, IDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode)
        VALUES (N'PACK', N'Packaging', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN');

    IF NOT EXISTS (SELECT 1 FROM dbo.IvClass WHERE CompanyCode = @CompanyCode AND IClassCode = N'FIN')
        INSERT INTO dbo.IvClass (IClassCode, IDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode)
        VALUES (N'FIN', N'Finished Products', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN');

    IF NOT EXISTS (SELECT 1 FROM dbo.IvClass WHERE CompanyCode = @CompanyCode AND IClassCode = N'SERV')
        INSERT INTO dbo.IvClass (IClassCode, IDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode)
        VALUES (N'SERV', N'Services', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN');

    -- MsUOM (all UNECE_UOM values match dbo.MsLHDNUOM)
    IF NOT EXISTS (SELECT 1 FROM dbo.MsUOM WHERE CompanyCode = @CompanyCode AND UOMCode = N'PCS')
        INSERT INTO dbo.MsUOM (UOMCode, UOMDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode, UNECE_UOM)
        VALUES (N'PCS', N'Pieces', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN', N'H87');

    IF NOT EXISTS (SELECT 1 FROM dbo.MsUOM WHERE CompanyCode = @CompanyCode AND UOMCode = N'EA')
        INSERT INTO dbo.MsUOM (UOMCode, UOMDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode, UNECE_UOM)
        VALUES (N'EA', N'Each', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN', N'EA');

    IF NOT EXISTS (SELECT 1 FROM dbo.MsUOM WHERE CompanyCode = @CompanyCode AND UOMCode = N'BOX')
        INSERT INTO dbo.MsUOM (UOMCode, UOMDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode, UNECE_UOM)
        VALUES (N'BOX', N'Box', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN', N'C62');

    IF NOT EXISTS (SELECT 1 FROM dbo.MsUOM WHERE CompanyCode = @CompanyCode AND UOMCode = N'DZN')
        INSERT INTO dbo.MsUOM (UOMCode, UOMDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode, UNECE_UOM)
        VALUES (N'DZN', N'Dozen', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN', N'DZN');

    IF NOT EXISTS (SELECT 1 FROM dbo.MsUOM WHERE CompanyCode = @CompanyCode AND UOMCode = N'SET')
        INSERT INTO dbo.MsUOM (UOMCode, UOMDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode, UNECE_UOM)
        VALUES (N'SET', N'Set', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN', N'C62');

    IF NOT EXISTS (SELECT 1 FROM dbo.MsUOM WHERE CompanyCode = @CompanyCode AND UOMCode = N'HUR')
        INSERT INTO dbo.MsUOM (UOMCode, UOMDesc, Active, Created, Updated, UserID, UpdatedUID, CompanyCode, BranchCode, LocationCode, UNECE_UOM)
        VALUES (N'HUR', N'Hour', 1, @Now, @Now, @User, @User, @CompanyCode, @BranchCode, N'MAIN', N'HUR');

    -------------------------------------------------------------------
    -- 11. SEED 20 PROPER ITEMS + 5 PRIMARY UOM CONVERSIONS
    -------------------------------------------------------------------
    INSERT INTO dbo.IvStockMaster (
        CompanyCode, ICode, IDesc, IType, MfgType, IClass, ISubclass,
        StdUOM, PurUOM, SellingUOM,
        StockControl, LotControl, ExpiryControl,
        DefWarehouse, DefLocation,
        MinStock, MaxStock, StdPackSize, PurStdPackSize,
        SellingPrice, PurchasePrice,
        SellingGLCode, PurchaseGLCode,
        Size, Color, Brand, Barcode, ImagePath,
        TaxGroup, PurchaseTaxGroup, Classification,
        BranchCode, LocationCode,
        Active, IsDiscontinued, DiscontinuedAtUtc,
        Created, UserID, Updated, UpdatedUID
    )
    VALUES
    -- A. Raw Materials (8 items: RM / BUY)
    (@CompanyCode, N'RM-ALU-001',  N'Extruded Aluminum Profile 6063 (1m)',           N'RM',  N'BUY',     N'MECH', NULL, N'PCS', N'PCS', N'PCS', 1, 1, N'NONE',     N'WH2', NULL,    50.0000,   500.0000, 1.0000,   1.0000,  28.0000,  18.500000, N'4100-004', N'5100-001', N'1000x30x30mm', N'Silver',        N'ALUTECH',    N'8801000000011', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'RM-LED-001',  N'High-CRI SMD LED Strip Module 24W 5000K',       N'RM',  N'BUY',     N'ELEC', NULL, N'PCS', N'BOX', N'PCS', 1, 1, N'NONE',     N'WH2', NULL,   100.0000,  1000.0000, 1.0000,  10.0000,  24.0000, 142.000000, N'4100-004', N'5100-001', N'24W 5000K',    N'Daylight',      N'LUMICORE',   N'8801000000028', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'RM-PCB-001',  N'Constant-Current LED Driver Bare PCB',          N'RM',  N'BUY',     N'ELEC', NULL, N'PCS', N'PCS', N'PCS', 1, 1, N'NONE',     N'WH2', NULL,    80.0000,   800.0000, 1.0000,   1.0000,  16.0000,   9.800000, N'4100-004', N'5100-001', N'85x40mm',      N'Green',         N'CIRCUITPRO', N'8801000000035', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'RM-CAP-001',  N'Electrolytic Capacitor 470uF 50V',              N'RM',  N'BUY',     N'ELEC', NULL, N'PCS', N'DZN', N'PCS', 1, 0, N'NONE',     N'WH2', NULL,   500.0000,  5000.0000, 1.0000,  12.0000,   1.2000,   7.800000, N'4100-004', N'5100-001', N'10x20mm',      N'Black',         N'NICHICON',   N'8801000000042', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'RM-DIF-001',  N'Frosted Polycarbonate Diffuser Lens',           N'RM',  N'BUY',     N'MECH', NULL, N'PCS', N'PCS', N'PCS', 1, 0, N'NONE',     N'WH2', NULL,    60.0000,   600.0000, 1.0000,   1.0000,  12.0000,   6.400000, N'4100-004', N'5100-001', N'450x35mm',     N'Frosted White', N'OPTICLENS',  N'8801000000059', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'RM-SCR-001',  N'Stainless Steel M4x12 Hex Socket Screw',        N'RM',  N'BUY',     N'MECH', NULL, N'PCS', N'BOX', N'PCS', 1, 0, N'NONE',     N'WH2', NULL,  1000.0000, 10000.0000, 1.0000, 100.0000,   0.3500,  15.000000, N'4100-004', N'5100-001', N'M4x12mm',      N'Steel',         N'FASTENPRO',  N'8801000000066', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'RM-ADH-001',  N'Thermal Conductive Silicone Adhesive 100g',     N'RM',  N'BUY',     N'CHEM', NULL, N'PCS', N'PCS', N'PCS', 1, 1, N'REQUIRED', N'WH2', NULL,    20.0000,   200.0000, 1.0000,   1.0000,  22.0000,  12.500000, N'4100-004', N'5100-001', N'100g Tube',    N'Grey',          N'THERMOBOND', N'8801000000073', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'RM-COT-001',  N'Matte Black Powder Coating Paint (500g Pack)',  N'RM',  N'BUY',     N'CHEM', NULL, N'PCS', N'PCS', N'PCS', 1, 1, N'OPTIONAL', N'WH2', NULL,    15.0000,   150.0000, 1.0000,   1.0000,  38.0000,  24.000000, N'4100-004', N'5100-001', N'500g Pack',    N'Matte Black',   N'COATMAX',    N'8801000000080', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),

    -- B. Packaging Materials (2 items: PKG / BUY)
    (@CompanyCode, N'PKG-CTN-001', N'Corrugated Shipping Carton Box 50x20x15cm',     N'PKG', N'BUY',     N'PACK', NULL, N'PCS', N'BOX', N'PCS', 1, 0, N'NONE',     N'WH2', NULL,   100.0000,  1500.0000, 1.0000,  25.0000,   5.0000,  70.000000, N'4100-004', N'5100-002', N'50x20x15cm',   N'Kraft Brown',   N'PACKWELL',   N'8801000000097', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'PKG-LBL-001', N'Product Serial & Safety Barcode Label',         N'PKG', N'BUY',     N'PACK', NULL, N'PCS', N'PCS', N'PCS', 1, 0, N'NONE',     N'WH2', NULL,   500.0000,  5000.0000, 1.0000,   1.0000,   0.6000,   0.250000, N'4100-004', N'5100-002', N'60x30mm',      N'White',         N'PACKWELL',   N'8801000000103', NULL, N'ST-NON', N'ST-NON', N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),

    -- C. Semi-Finished Sub-Assemblies & Phantom Kit (3 items: SFG / MAKE & PHANTOM)
    (@CompanyCode, N'SFG-DRV-001', N'Assembled 24W LED Driver Board',                N'SFG', N'MAKE',    N'ASS',  NULL, N'PCS', N'PCS', N'PCS', 1, 1, N'NONE',     N'WH3', NULL,    30.0000,   300.0000, 1.0000,   1.0000,  42.0000,  22.000000, N'4100-001', N'5100-001', N'85x40mm',      N'Green',         N'WINLIGHT',   N'8801000000110', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'SFG-HSG-001', N'Machined & Coated Lamp Housing Sub-Assembly',   N'SFG', N'MAKE',    N'ASS',  NULL, N'PCS', N'PCS', N'PCS', 1, 1, N'NONE',     N'WH3', NULL,    30.0000,   300.0000, 1.0000,   1.0000,  65.0000,  35.000000, N'4100-001', N'5100-001', N'460x40x35mm',  N'Matte Black',   N'WINLIGHT',   N'8801000000127', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'PHM-HDW-001', N'Lamp Mounting Hardware Kit (Phantom)',          N'SFG', N'PHANTOM', N'ASS',  NULL, N'SET', N'SET', N'SET', 1, 0, N'NONE',     N'WH3', NULL,     0.0000,     0.0000, 1.0000,   1.0000,   6.0000,   3.500000, N'4100-001', N'5100-001', N'Standard Kit', N'Steel',         N'WINLIGHT',   N'8801000000134', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),

    -- D. Manufactured Finished Goods (3 items: FG / MAKE)
    (@CompanyCode, N'FG-LMP-001',  N'Industrial LED Desk Lamp 24W (Matte Black)',    N'FG',  N'MAKE',    N'FIN',  NULL, N'PCS', N'PCS', N'PCS', 1, 1, N'NONE',     N'WH1', N'LOC01', 20.0000,   200.0000, 1.0000,   1.0000, 189.0000,  85.000000, N'4100-001', N'5100-001', N'24W Desk',     N'Matte Black',   N'WINLIGHT',   N'8801000000141', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'FG-LMP-002',  N'Industrial LED Floor Lamp 48W (Silver)',        N'FG',  N'MAKE',    N'FIN',  NULL, N'PCS', N'PCS', N'PCS', 1, 1, N'NONE',     N'WH1', N'LOC01', 10.0000,   100.0000, 1.0000,   1.0000, 329.0000, 145.000000, N'4100-001', N'5100-001', N'48W Floor',    N'Silver',        N'WINLIGHT',   N'8801000000158', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'FG-CTL-001',  N'Smart Dimmer & Timer Control Module',           N'FG',  N'MAKE',    N'FIN',  NULL, N'PCS', N'PCS', N'PCS', 1, 1, N'NONE',     N'WH1', N'LOC01', 25.0000,   250.0000, 1.0000,   1.0000, 145.0000,  62.000000, N'4100-001', N'5100-001', N'120x80x35mm',  N'Charcoal',      N'WINLIGHT',   N'8801000000165', NULL, N'SR',     N'SR',     N'003', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),

    -- E. Trading / Resellable Goods (2 items: TRD / BUY)
    (@CompanyCode, N'TRD-ADP-001', N'Universal 24V 3A DC Power Adapter',             N'TRD', N'BUY',     N'ELEC', NULL, N'PCS', N'PCS', N'PCS', 1, 0, N'NONE',     N'WH1', N'LOC01', 40.0000,   400.0000, 1.0000,   1.0000,  59.0000,  28.000000, N'4100-002', N'5100-003', N'24V 3A',       N'Black',         N'POWERPRO',   N'8801000000172', NULL, N'SR',     N'SR',     N'003', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'TRD-CBL-001', N'Heavy-Duty 3-Pin UK Power Cord (2m)',           N'TRD', N'BUY',     N'ELEC', NULL, N'PCS', N'DZN', N'PCS', 1, 0, N'NONE',     N'WH1', N'LOC01', 60.0000,   600.0000, 1.0000,  12.0000,  19.9000, 102.000000, N'4100-002', N'5100-003', N'2.0m 13A',     N'Black',         N'POWERPRO',   N'8801000000189', NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),

    -- F. Non-Stock / Service Items (2 items: SVC / BUY / StockControl = 0)
    (@CompanyCode, N'SVC-INS-001', N'On-Site Lighting Installation & Commissioning', N'SVC', N'BUY',     N'SERV', NULL, N'HUR', N'HUR', N'HUR', 0, 0, N'NONE',     NULL,   NULL,     NULL,      NULL,     1.0000,   1.0000, 180.0000,  80.000000, N'4200-001', N'5200-001', NULL,            NULL,             N'WINLIGHT',   NULL,             NULL, N'SR',     N'SR',     N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User),
    (@CompanyCode, N'SVC-FRT-001', N'Standard Freight & Courier Delivery Charge',    N'SVC', N'BUY',     N'SERV', NULL, N'EA',  N'EA',  N'EA',  0, 0, N'NONE',     NULL,   NULL,     NULL,      NULL,     1.0000,   1.0000,  45.0000,  25.000000, N'4200-001', N'5200-001', NULL,            NULL,             N'WINLIGHT',   NULL,             NULL, N'ST-NON', N'ST-NON', N'022', @BranchCode, @LocCode, 1, 0, NULL, @Now, @User, @Now, @User);

    INSERT INTO dbo.IvItemUomConversion (
        CompanyCode, ItemCode, FromUOM, ToUOM, FromQty, ToQty,
        RoundingScale, RoundingMode, IsActive,
        CreatedDate, CreatedBy, ModifiedDate, ModifiedBy
    )
    VALUES
    (@CompanyCode, N'RM-LED-001',  N'BOX', N'PCS', 1.00000000,  10.00000000, 4, N'AWAY_FROM_ZERO', 1, @NowUtc, @User, @NowUtc, @User),
    (@CompanyCode, N'RM-CAP-001',  N'DZN', N'PCS', 1.00000000,  12.00000000, 4, N'AWAY_FROM_ZERO', 1, @NowUtc, @User, @NowUtc, @User),
    (@CompanyCode, N'RM-SCR-001',  N'BOX', N'PCS', 1.00000000, 100.00000000, 4, N'AWAY_FROM_ZERO', 1, @NowUtc, @User, @NowUtc, @User),
    (@CompanyCode, N'PKG-CTN-001', N'BOX', N'PCS', 1.00000000,  25.00000000, 4, N'AWAY_FROM_ZERO', 1, @NowUtc, @User, @NowUtc, @User),
    (@CompanyCode, N'TRD-CBL-001', N'DZN', N'PCS', 1.00000000,  12.00000000, 4, N'AWAY_FROM_ZERO', 1, @NowUtc, @User, @NowUtc, @User);

    -------------------------------------------------------------------
    -- 12. RESTORE DML TRIGGERS
    -------------------------------------------------------------------
    DECLARE trigger_enable CURSOR LOCAL FAST_FORWARD FOR
        SELECT TableSchema, TableName, TriggerName
        FROM #TouchedTrigger
        ORDER BY TableSchema, TableName, TriggerName;

    OPEN trigger_enable;
    FETCH NEXT FROM trigger_enable INTO @Schema, @Table, @Constraint;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @Sql = N'ENABLE TRIGGER ' + QUOTENAME(@Constraint)
                 + N' ON ' + QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table) + N';';
        EXEC sys.sp_executesql @Sql;
        FETCH NEXT FROM trigger_enable INTO @Schema, @Table, @Constraint;
    END;
    CLOSE trigger_enable;
    DEALLOCATE trigger_enable;

    -------------------------------------------------------------------
    -- 13. RESTORE + VALIDATE ALL ORIGINALLY ENABLED FK CONSTRAINTS
    -------------------------------------------------------------------
    DECLARE fk_enable CURSOR LOCAL FAST_FORWARD FOR
        SELECT ParentSchema, ParentTable, ConstraintName, WasNotTrusted
        FROM #TouchedFk
        WHERE WasDisabled = 0
        ORDER BY ParentSchema, ParentTable, ConstraintName;

    OPEN fk_enable;
    FETCH NEXT FROM fk_enable INTO @Schema, @Table, @Constraint, @WasNotTrusted;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        IF @WasNotTrusted = 0
            SET @Sql = N'ALTER TABLE ' + QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table)
                     + N' WITH CHECK CHECK CONSTRAINT ' + QUOTENAME(@Constraint) + N';';
        ELSE
            SET @Sql = N'ALTER TABLE ' + QUOTENAME(@Schema) + N'.' + QUOTENAME(@Table)
                     + N' CHECK CONSTRAINT ' + QUOTENAME(@Constraint) + N';';

        EXEC sys.sp_executesql @Sql;
        FETCH NEXT FROM fk_enable INTO @Schema, @Table, @Constraint, @WasNotTrusted;
    END;
    CLOSE fk_enable;
    DEALLOCATE fk_enable;

    -------------------------------------------------------------------
    -- 14. HARD VERIFICATION
    -------------------------------------------------------------------
    IF EXISTS (
        SELECT 1
        FROM @Targets t
        CROSS APPLY (SELECT OBJECT_ID(QUOTENAME(t.SchemaName) + N'.' + QUOTENAME(t.TableName), N'U') AS ObjectId) o
        CROSS APPLY (
            SELECT COALESCE(SUM(ps.row_count), 0) AS RowCount2
            FROM sys.dm_db_partition_stats ps
            WHERE ps.object_id = o.ObjectId AND ps.index_id IN (0, 1)
        ) rc
        WHERE t.ExpectEmpty = 1
          AND o.ObjectId IS NOT NULL
          AND rc.RowCount2 <> 0
    )
        THROW 51004, 'Verification failed: one or more transaction target tables still contains rows.', 1;

    IF (SELECT COUNT(*) FROM dbo.IvStockMaster) <> 20
        THROW 51005, 'Verification failed: IvStockMaster does not contain exactly 20 seeded items.', 1;

    IF (SELECT COUNT(*) FROM dbo.IvItemUomConversion) <> 5
        THROW 51006, 'Verification failed: IvItemUomConversion does not contain exactly 5 seeded conversions.', 1;

    IF OBJECT_ID(N'dbo.StockLedgerEpoch', N'U') IS NOT NULL
       AND NOT EXISTS (SELECT 1 FROM dbo.StockLedgerEpoch WHERE Status = N'ACTIVE')
        PRINT N'WARNING: No ACTIVE StockLedgerEpoch exists.';

    COMMIT TRANSACTION;

    -------------------------------------------------------------------
    -- 15. SUMMARY REPORT
    -------------------------------------------------------------------
    PRINT N'=== ROWS CLEARED BY MODULE ===';
    SELECT ModuleName, SUM(RowsDeleted) AS TotalRowsDeleted
    FROM #DeleteCounts
    GROUP BY ModuleName
    ORDER BY ModuleName;

    PRINT N'=== NON-ZERO TABLES CLEARED ===';
    SELECT DeleteOrder, ModuleName, TableName, RowsDeleted
    FROM #DeleteCounts
    WHERE RowsDeleted > 0
    ORDER BY DeleteOrder;

    PRINT N'=== SEEDED ITEMS (20) ===';
    SELECT ICode, IDesc, IType, MfgType, IClass, StdUOM, PurUOM, PurStdPackSize, StockControl, LotControl, ExpiryControl, DefWarehouse, PurchasePrice, SellingPrice
    FROM dbo.IvStockMaster
    ORDER BY CASE IType WHEN N'RM' THEN 1 WHEN N'PKG' THEN 2 WHEN N'SFG' THEN 3 WHEN N'FG' THEN 4 WHEN N'TRD' THEN 5 WHEN N'SVC' THEN 6 ELSE 9 END, ICode;

    PRINT N'ERPWeb development reset + 20-item seed completed successfully.';
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0
        ROLLBACK TRANSACTION;

    DECLARE @ErrMsg  nvarchar(4000) = ERROR_MESSAGE();
    DECLARE @ErrNum  int            = ERROR_NUMBER();
    DECLARE @ErrLine int            = ERROR_LINE();

    PRINT N'Reset FAILED and was rolled back.';
    PRINT N'Error ' + CONVERT(nvarchar(20), @ErrNum) + N' at line ' + CONVERT(nvarchar(20), @ErrLine) + N': ' + @ErrMsg;
    THROW;
END CATCH;
