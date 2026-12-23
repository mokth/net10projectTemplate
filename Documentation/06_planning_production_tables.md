# Module 6: Planning & Production Tables

> [!NOTE]
> Generated directly from `ErpWeb.Model.Data.AppDbContext` EF Core SQL Server metadata (`277` total tables) and entity source annotations.

## Module Summary Points

- **35 Planning (`Pr*`) + 48 Production (`Pr*` / `Production*` / `WIPItemBalLoc`) = 83 tables**.
- **Product Definition & Routing (`PrBomHdr` -> `PrBomRouteStep` -> `PrBomOperation`)**: `PrBomHdr` owns versioned Product Definitions (`CompanyCode + ProdCode + DefinitionCode + Version`). BOM materials live in `PrDefBOM`; routing steps support parallel stages (`StageSequence`), machine options (`PrBomMachineOption`), and labour standards (`PrBomLabourRequirement`). Legacy `PrDefMas`/`PrDefWCenter`/`PrDefProcess`/`PrDefMachine` and `PrSch*` tables remain for compatibility.
- **Plant Masters, Calendars & Maintenance**: `PrWorkCentre`, `PrProcess`, `PrMachine`, `PrOperator`, `PrShift`/`PrShiftBreak`/`PrShiftGroup`, `PrHoliday`, `PrCalendar`, `PrShiftCalendar` drive capacity scheduling; `PrPreventive` and `PrMacMaintenance`/`PrMacMaintenanceImages` track preventive/breakdown maintenance.
- **Work Order Snapshot & Scheduling (`PrWorkOrder`)**: Creating/refreshing a `PrWorkOrder` deep-copies the Product Definition (`PrWorkOrderRouteStep` -> `PrWorkOrderOperation` -> `PrWorkOrderMaterial`/`PrWorkOrderMachine`/`PrWorkOrderLabour`) so master edits never alter historical orders. `PrWorkOrderDemandAllocation` links 1:1 to Sales `SaDeliveryRequest`. Capacity intervals are reserved in `PrMachineScheduleAllocation` under business segments (`PrMachineScheduleSegment*`). Future-only changes go through `PrWorkOrderChange*`.
- **Shop-Floor Execution & WIP Subledger**: Material Issues (`IP` in `IvTrxBatch` + `PrMaterialIssueLine`) debit Inventory and create `MATERIAL_IN` lots in `PrProductionBalLot` via `PrMaterialMovement`. Daily Production (`PrProductionOutput` + `PrProductionOutputMaterial`) consumes `MATERIAL_IN`/prior `WIP` lots and creates new `WIP` lots + `PrProductionConversionCostFact`. Finished Good Receipt (`PrFinishedGoodReceipt` -> `FG` batch) moves WIP into Inventory (`PrFinishedGoodFact`, `PrFinishedGoodLotOrigin`).
- **Production Adjustments, Returns & Transfers**: Unused materials return to Inventory via `PrProductionStockReturn` (`PRTN`); physical WIP corrections use `PrProductionStockAdjustment` (`PADJ`); inter-WO WIP lot moves use `PrWorkOrderTransfer`. All costing variances and restatements are stored append-only in `ProductionStandardCostVariance` and `ProductionCostRestatementFact`.

## Table List & Quick Usage

| # | SQL Table | Entity Class | Role | Primary Key | Usage |
|---|---|---|---|---|---|
| 1 | [PrBomHdr](#prbomhdr) | `PrBomHdr` | Master Header | `UID` | Product Definition / BOM Revision Header (`dbo.PrBomHdr`). Logical key: `CompanyCode + ProdCode + DefinitionCode + Version`. Owns route steps, operations, BOM lines, and lifecycle status. |
| 2 | [PrBomLabourRequirement](#prbomlabourrequirement) | `PrBomLabourRequirement` | Master Line | `UID` | Operation-level labour requirement standard, optionally specialized per `PrBomMachineOption`. |
| 3 | [PrBomLabourStandard](#prbomlabourstandard) | `PrBomLabourStandard` | Master Line | `UID` | Legacy-compatible labour standard storing cost per output unit (not hourly wage). |
| 4 | [PrBomMachineOption](#prbommachineoption) | `PrBomMachineOption` | Master Line | `UID` | Eligible machine/resource options under a `PrBomOperation`, storing cycle time, cavity/cycle qty, setup time, and default flag. |
| 5 | [PrBomMaterialBranchDefault](#prbommaterialbranchdefault) | `PrBomMaterialBranchDefault` | Configuration | `UID` | Branch-owned default issue warehouse/location for a company-owned `PrDefBOM` material standard. |
| 6 | [PrBomOperation](#prbomoperation) | `PrBomOperation` | Master Line | `UID` | Versioned process operation under a `PrBomRouteStep` (and legacy `PrBomHdr`), defining process code, planned input/output qty, and UOM basis. |
| 7 | [PrBomRouteStep](#prbomroutestep) | `PrBomRouteStep` | Master Line | `UID` | Versioned route-step occurrence (`WorkCentreCode`, `StageSequence`) under `PrBomHdr`. Supports parallel steps sharing the same `StageSequence`. |
| 8 | [PrCalendar](#prcalendar) | `PrCalendar` | Master | `Dt` | Manufacturing company calendar day table (`dbo.PrCalendar`) marking working days vs holidays/non-working days. |
| 9 | [PrDefBOM](#prdefbom) | `PrDefBOM` | Master Line | `UID` | Product Definition BOM component line (`dbo.PrDefBOM`) specifying direct child `ItemCode`, `StdQty` per `PrBomHdr.BaseQty`, `ScrapPercent`, and `AlternateGroupCode`. |
| 10 | [PrDefMachine](#prdefmachine) | `PrDefMachine` | Master (Legacy) | `ProdCode`, `WCCode`, `WCICode`, `ProcessCode`, `MachineCode` | Legacy Product-definition machine routing line (`dbo.PrDefMachine`). |
| 11 | [PrDefMas](#prdefmas) | `PrDefMa` | Master (Legacy) | `ICode` | Legacy Product-definition master (`dbo.PrDefMas`). Retained for compatibility alongside `PrBomHdr`. |
| 12 | [PrDefProcess](#prdefprocess) | `PrDefProcess` | Master (Legacy) | `ProdCode`, `WCCode`, `WCICode`, `ProcessCode` | Legacy Product-definition process routing line (`dbo.PrDefProcess`). |
| 13 | [PrDefWCenter](#prdefwcenter) | `PrDefWcenter` | Master (Legacy) | `ProdCode`, `WCCode`, `ICode` | Legacy Product-definition work-centre routing line (`dbo.PrDefWCenter`). |
| 14 | [PrHoliday](#prholiday) | `PrHoliday` | Master | `UID` | Company/plant holiday master (`dbo.PrHoliday`) used by planning calendars. |
| 15 | [PrMacMaintenance](#prmacmaintenance) | `PrMacMaintenance` | Maintenance | `ID` | Machine breakdown / maintenance execution record (`dbo.PrMacMaintenance`) tracking downtime, action taken, and technician. |
| 16 | [PrMacMaintenanceImages](#prmacmaintenanceimages) | `PrMacMaintenanceImage` | Attachment | `UID` | Photo/image attachments on a `PrMacMaintenance` record. |
| 17 | [PrMacSeq](#prmacseq) | `PrMacSeq` | Master | `Machine_Cd`, `Process_Cd` | Machine sequence / ordering master (`dbo.PrMacSeq`). |
| 18 | [PrMachine](#prmachine) | `PrMachine` | Master | `Machine_Cd`, `Process_Cd` | Production machine / equipment master (`Machine_Cd`) linked to work centre, machine type, capacity, and calendar. |
| 19 | [PrMaintenanceReason](#prmaintenancereason) | `PrMaintenanceReason` | Master | `CompCode`, `ReasonCd` | Machine maintenance / downtime reason code master (`dbo.PrMaintenanceReason`). |
| 20 | [PrOperator](#properator) | `PrOperator` | Master | `Code` | Production operator / worker master (`dbo.PrOperator`). |
| 21 | [PrPreventive](#prpreventive) | `PrPreventive` | Maintenance | `UID` | Preventive maintenance schedule / downtime windows (`dbo.PrPreventive`) for machines. |
| 22 | [PrProcess](#prprocess) | `PrProcess` | Master | `Process_Cd`, `Work_Centre` | Work process master (`Process_Cd + Work_Centre`) defining standard manufacturing steps. |
| 23 | [PrSchBOM](#prschbom) | `PrSchBom` | Legacy Snapshot | `ScheCode`, `RelNo`, `ProdCode`, `WCCode`, `WCICode`, `ProcessCode`, `ICode` | Legacy work-order BOM snapshot line (`dbo.PrSchBOM`). |
| 24 | [PrSchLabour](#prschlabour) | `PrSchLabour` | Legacy Snapshot | `ScheCode`, `RelNo`, `ProdCode`, `WCCode`, `WCICode`, `ProcessCode`, `MachineCode`, `LabourCode` | Legacy work-order labour snapshot line (`dbo.PrSchLabour`). |
| 25 | [PrSchMachine](#prschmachine) | `PrSchMachine` | Legacy Snapshot | `ScheCode`, `RelNo`, `ProdCode`, `WCCode`, `WCICode`, `ProcessCode`, `MachineCode` | Legacy work-order machine snapshot line (`dbo.PrSchMachine`). |
| 26 | [PrSchMas](#prschmas) | `PrSchMa` | Legacy Snapshot Header | `ScheCode`, `RelNo` | Legacy work-order / schedule header snapshot (`dbo.PrSchMas`). Replaced by `ProductionWorkOrder` in V2. |
| 27 | [PrSchProcess](#prschprocess) | `PrSchProcess` | Legacy Snapshot | `ScheCode`, `RelNo`, `ProdCode`, `WCCode`, `WCICode`, `ProcessCode` | Legacy work-order process snapshot line (`dbo.PrSchProcess`). |
| 28 | [PrSchWCenter](#prschwcenter) | `PrSchWcenter` | Legacy Snapshot | `ScheCode`, `RelNo`, `ProdCode`, `WCCode`, `ICode` | Legacy work-order work-centre snapshot line (`dbo.PrSchWCenter`). |
| 29 | [PrShift](#prshift) | `PrShift` | Master | `Shift_Cd` | Shift definition master (`Shift_Cd`, start/end times, legacy break columns + `BreakStorageVersion`). |
| 30 | [PrShiftBreak](#prshiftbreak) | `PrShiftBreak` | Master Extension | `CompCode`, `Shift_Cd`, `BreakSeq` | Normalized break-window rows (`BreakFrom`, `BreakTo`, `BreakSeq`) belonging to a `PrShift`. |
| 31 | [PrShiftCalendar](#prshiftcalendar) | `PrShiftCalendar` | Master | `Dt`, `MachineCode` | Machine-level shift calendar day table (`dbo.PrShiftCalendar`) assigning shifts to machines by date. |
| 32 | [PrShiftGroup](#prshiftgroup) | `PrShiftGroup` | Master | `ShfGrp_Cd`, `Shift_Cd` | Shift group assignment master (`dbo.PrShiftGroup`). |
| 33 | [PrShiftIcon](#prshifticon) | `PrShiftIcon` | Reference | `Shift_Cd`, `ShiftPeriod` | UI icon path reference table for shifts (`dbo.PrShiftIcon`). |
| 34 | [PrWorkCentre](#prworkcentre) | `PrWorkCentre` | Master | `Wrk_Ctr_Cd` | Manufacturing Work Centre master (`Work_Centre`, description, class/type). |
| 35 | [PrWorkPefix](#prworkpefix) | `PrWorkPefix` | Configuration | `Prefix` | Work Order document number prefix master (`dbo.PrWorkPefix` — legacy spelling preserved). |
| 36 | [PrFinishedGoodFact](#prfinishedgoodfact) | `ProductionFinishedGoodFact` | Ledger Fact | `Id` | Immutable evidence joining the Production WIP-out leg and Inventory FG-in leg (`dbo.PrFinishedGoodFact`). Reversal appends a new fact. |
| 37 | [PrFinishedGoodLotOrigin](#prfinishedgoodlotorigin) | `ProductionFinishedGoodLotOrigin` | Traceability | `LotId` | Company-wide physical lot origin registry (`dbo.PrFinishedGoodLotOrigin`) preserving WO/lot lineage across FG receipts and reversals. |
| 38 | [PrFinishedGoodPriceSnapshot](#prfinishedgoodpricesnapshot) | `ProductionFinishedGoodPriceSnapshot` | Audit / Costing | `Id` | Immutable price/cost snapshot captured at Finished Good Receipt posting (`dbo.PrFinishedGoodPriceSnapshot`). |
| 39 | [PrFinishedGoodReceipt](#prfinishedgoodreceipt) | `ProductionFinishedGoodReceipt` | Transaction Header | `BatchId` | Finished Good Receipt document header (`dbo.PrFinishedGoodReceipt`) converting WIP/output into Inventory FG (`FG` batch in `IvTrxBatch`). Managed exclusively through the FG service. |
| 40 | [PrFinishedGoodSource](#prfinishedgoodsource) | `ProductionFinishedGoodSource` | Transaction Line | `Id` | Source `ProductionBalLot` / WIP lines selected for a `ProductionFinishedGoodReceipt`. |
| 41 | [PrMachineScheduleAllocation](#prmachinescheduleallocation) | `ProductionMachineScheduleAllocation` | Scheduling | `UID` | Exact productive machine-working time intervals (`[StartDateTime, EndDateTime)`) reserved by a Work Order operation. |
| 42 | [PrMachineScheduleAllocationSegment](#prmachinescheduleallocationsegment) | `ProductionMachineScheduleAllocationSegment` | Scheduling Bridge | `UID` | 1:1 assignment mapping a physical `ProductionMachineScheduleAllocation` to its business `ProductionMachineScheduleSegment`. |
| 43 | [PrMachineScheduleReadinessEvidence](#prmachineschedulereadinessevidence) | `ProductionMachineScheduleReadinessEvidence` | Scheduling Evidence | `CompanyCode` | Durable readiness certificate verifying machine calendars and allocation contracts passed planner preflight. |
| 44 | [PrMachineScheduleSegment](#prmachineschedulesegment) | `ProductionMachineScheduleSegment` | Scheduling Line | `UID` | Planned production chunk (`dbo.PrMachineScheduleSegment`) under a segment set explaining what chunk is planned and why. |
| 45 | [PrMachineScheduleSegmentSet](#prmachineschedulesegmentset) | `ProductionMachineScheduleSegmentSet` | Scheduling Header | `UID` | Versioned business planning segment set for a Work Order machine (tracks replanning history). |
| 46 | [PrMaterialIssueLine](#prmaterialissueline) | `ProductionMaterialIssueLine` | Transaction Line | `UID` | Draft-to-inventory allocation map (`dbo.PrMaterialIssueLine`) linking an Issue to Production draft line to `IvBalLoc` / `IvTrxBatchDetail`. |
| 47 | [PrMaterialMovement](#prmaterialmovement) | `ProductionMaterialMovement` | Ledger Fact | `UID` | Immutable production-side material execution fact (`dbo.PrMaterialMovement`) for `ISSUE`, `ISSUE_REVERSAL`, `RETURN`, and `CONSUME`. |
| 48 | [PrPoolDependency](#prpooldependency) | `ProductionPoolDependency` | Costing Lineage | `Id` | Tracks upstream cost-pool dependencies (`dbo.PrPoolDependency`), including zero-FIFO contributors. |
| 49 | [PrPoolValuation](#prpoolvaluation) | `ProductionPoolValuation` | Costing State | `ProductionBalLotId` | Tracks cost-pool valuation contamination state (`dbo.PrPoolValuation`) for WIP/production cost pools until qty and value reach zero. |
| 50 | [PrProductionBalLot](#prproductionballot) | `ProductionBalLot` | Live WIP Balance | `UID` | Live production balance lot (`dbo.PrProductionBalLot`) at `MATERIAL_IN` (issued material) or `WIP` (route/process output) stage. `Qty`/`BaseQty` and `TotalCost` are authoritative. |
| 51 | [PrProductionBalLotMovement](#prproductionballotmovement) | `ProductionBalLotMovement` | Ledger Fact | `UID` | Immutable audit movement ledger (`dbo.PrProductionBalLotMovement`) recording every debit/credit to a `ProductionBalLot`. |
| 52 | [PrProductionConversionCostFact](#prproductionconversioncostfact) | `ProductionConversionCostFact` | Ledger Fact | `Id` | Immutable absorbed conversion-cost (machine/labour/overhead) fact (`dbo.PrProductionConversionCostFact`) attached to a posted `ProductionOutput`. |
| 53 | [PrProductionLocation](#prproductionlocation) | `ProductionLocation` | Master | `Id` | Production shop-floor location / staging zone master (`dbo.PrProductionLocation`). |
| 54 | [PrProductionMovementAllocation](#prproductionmovementallocation) | `ProductionMovementAllocation` | Ledger Bridge | `Id` | Allocates material movements (`ProductionMaterialMovement`) to specific `ProductionBalLot` / `ProductionOutput` consumption records. |
| 55 | [PrProductionOutput](#prproductionoutput) | `ProductionOutput` | Transaction Header | `UID` | Daily Production / WIP output document (`dbo.PrProductionOutput`, `NEW -> POSTED -> NEW`), recording good qty, non-good/reject qty, machine/operator, and WIP lot creation. |
| 56 | [PrProductionOutputMaterial](#prproductionoutputmaterial) | `ProductionOutputMaterial` | Transaction Line | `UID` | Per-document Daily Production material consumption & variance fact (`dbo.PrProductionOutputMaterial`: standard qty, actual consumed qty, signed variance, reason code). |
| 57 | [PrProductionPostingLink](#prproductionpostinglink) | `ProductionPostingLink` | Ledger / Idempotency | `UID` | Idempotency and posting-generation link (`dbo.PrProductionPostingLink`) for Material Issue, WIP, and FG commands (`RequestId`, `ResultCode`, `ProductionQtyThisIssue`). |
| 58 | [PrProductionStockAdjustment](#prproductionstockadjustment) | `ProductionStockAdjustment` | Transaction Header | `BatchId` | Production-only physical pool adjustment header (`dbo.PrProductionStockAdjustment`, `PADJ` batch) correcting `ProductionBalLot` pools on one Work Order. |
| 59 | [PrProductionStockAdjustmentFact](#prproductionstockadjustmentfact) | `ProductionStockAdjustmentFact` | Ledger Fact | `Id` | Immutable resolved cost-authority evidence (`dbo.PrProductionStockAdjustmentFact`) for a `ProductionStockAdjustment`. |
| 60 | [PrProductionStockAdjustmentLine](#prproductionstockadjustmentline) | `ProductionStockAdjustmentLine` | Transaction Line | `Id` | Line items (`dbo.PrProductionStockAdjustmentLine`) on a `ProductionStockAdjustment`. |
| 61 | [PrProductionStockReturn](#prproductionstockreturn) | `ProductionStockReturn` | Transaction Header | `BatchId` | Production-to-Inventory Stock Return document (`dbo.PrProductionStockReturn`, `PRTN` batch) returning unused issued material from one Work Order. |
| 62 | [PrProductionStockReturnFact](#prproductionstockreturnfact) | `ProductionStockReturnFact` | Ledger Fact | `Id` | Immutable evidence joining the Production lot-out and Inventory `PRTN`-in legs. |
| 63 | [PrProductionStockReturnLine](#prproductionstockreturnline) | `ProductionStockReturnLine` | Transaction Line | `Id` | Line items (`dbo.PrProductionStockReturnLine`) on a `ProductionStockReturn`. |
| 64 | [PrProductionStockReturnPriceSnapshot](#prproductionstockreturnpricesnapshot) | `ProductionStockReturnPriceSnapshot` | Audit / Costing | `Id` | Operational unit-price snapshot captured at `ProductionStockReturn` posting. |
| 65 | [PrProductionWorkOrderTransferFact](#prproductionworkordertransferfact) | `ProductionWorkOrderTransferFact` | Ledger Fact | `ID` | Immutable posting/reversal generation evidence (`dbo.PrProductionWorkOrderTransferFact`) for a `ProductionWorkOrderTransfer`. |
| 66 | [PrSchDailyProd](#prschdailyprod) | `PrSchDailyProd` | Legacy Transaction | `ID` | Legacy Daily Production completion posting table (`dbo.PrSchDailyProd`). Retained for legacy compatibility/migration. |
| 67 | [PrValuationEvidence](#prvaluationevidence) | `ProductionValuationEvidence` | Costing Evidence | `MovementId` | Immutable production valuation breakdown evidence (`dbo.PrValuationEvidence`). |
| 68 | [PrWorkOrder](#prworkorder) | `ProductionWorkOrder` | Transaction Header | `UID` | V2 Production Work Order header (`dbo.PrWorkOrder`). Snapshots Product Definition/BOM at creation/refresh so master edits never alter historical orders. Tracks `Status`, target qty, start/due dates, and variance. |
| 69 | [PrWorkOrderAudit](#prworkorderaudit) | `ProductionAuditEvent` | Audit | `UID` | Append-only lifecycle/status/readiness audit event log (`dbo.PrWorkOrderAudit`) for a Work Order. |
| 70 | [PrWorkOrderChange](#prworkorderchange) | `ProductionChangeOrder` | Transaction Header | `UID` | Future-effect-only Work Order Change Order header (`dbo.PrWorkOrderChange`); never rewrites posted execution history. |
| 71 | [PrWorkOrderChangeLine](#prworkorderchangeline) | `ProductionChangeOrderLine` | Transaction Line | `UID` | Field-level before/after change lines (`dbo.PrWorkOrderChangeLine`) under a `ProductionChangeOrder`. |
| 72 | [PrWorkOrderDemandAllocation](#prworkorderdemandallocation) | `PrWorkOrderDemandAllocation` | Demand Bridge | `UID` | Relational 1:1 bridge linking a `ProductionWorkOrder` to a Sales `SaDeliveryRequest` (`AllocatedQty`). |
| 73 | [PrWorkOrderLabour](#prworkorderlabour) | `ProductionWorkOrderLabour` | Snapshot Line | `UID` | Snapshotted labour standard (`dbo.PrWorkOrderLabour`) owned exclusively by either `MachineId` or `OperationId`. |
| 74 | [PrWorkOrderMachine](#prworkordermachine) | `ProductionWorkOrderMachine` | Snapshot Line | `UID` | Snapshotted machine option (`dbo.PrWorkOrderMachine`) under an operation; `IsSelected = true` drives scheduling duration and planner allocations. |
| 75 | [PrWorkOrderMaterial](#prworkordermaterial) | `ProductionWorkOrderMaterial` | Snapshot Line | `UID` | Snapshotted material requirement (`dbo.PrWorkOrderMaterial`) under an operation with explicit BOM-to-base UOM chain. |
| 76 | [PrWorkOrderOperation](#prworkorderoperation) | `ProductionWorkOrderOperation` | Snapshot Line | `UID` | Snapshotted process operation (`dbo.PrWorkOrderOperation`) under a route step, carrying planned input/output qty and UOM. |
| 77 | [PrWorkOrderResource](#prworkorderresource) | `ProductionWorkOrderResource` | Snapshot (Deprecated) | `UID` | Legacy generic resource snapshot (`dbo.PrWorkOrderResource`). Replaced by `ProductionWorkOrderMachine` and `ProductionWorkOrderLabour`. |
| 78 | [PrWorkOrderRouteStep](#prworkorderroutestep) | `ProductionWorkOrderRouteStep` | Snapshot Line | `UID` | Snapshotted route-step occurrence (`dbo.PrWorkOrderRouteStep`) under `ProductionWorkOrder`; owns operations (`StageSequence`). |
| 79 | [PrWorkOrderScheduleHold](#prworkorderschedulehold) | `ProductionWorkOrderScheduleHold` | Scheduling Control | `UID` | Active or historical capacity pause/hold against a selected machine operation (`dbo.PrWorkOrderScheduleHold`). Affects planner capacity only. |
| 80 | [PrWorkOrderTransfer](#prworkordertransfer) | `ProductionWorkOrderTransfer` | Transaction Header | `UID` | Work Order Transfer header (`dbo.PrWorkOrderTransfer`) transferring full balance ownership of a stockable WIP lot from one Work Order to another. |
| 81 | [ProductionCostRestatementFact](#productioncostrestatementfact) | `ProductionCostRestatementFact` | Ledger Fact | `Id` | Append-only effective cost correction fact for a posted Production movement during stock replay/restatement. |
| 82 | [ProductionStandardCostVariance](#productionstandardcostvariance) | `ProductionStandardCostVariance` | Ledger Fact | `Id` | Immutable variance bridge between actual Production FG transfer value and Standard-Cost Inventory FG receipt. |
| 83 | [WIPItemBalLoc](#wipitemballoc) | `WipItemBalLoc` | Live WIP Balance | `ICode`, `WCCode`, `ProcessCode`, `LotNo`, `RevNo`, `ScheCode`, `RelNo`, `StdUom` | WIP balance summary by item, work centre, process, and lot (`dbo.WIPItemBalLoc`). |

---

## Detailed Table & Column Reference

### PrBomHdr
- **SQL Table:** `dbo.PrBomHdr` | **Entity:** `ErpWeb.Model.Entities.Planning.PrBomHdr` | **Role:** Master Header
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Product Definition / BOM Revision Header (`dbo.PrBomHdr`). Logical key: `CompanyCode + ProdCode + DefinitionCode + Version`. Owns route steps, operations, BOM lines, and lifecycle status.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `ActivatedBy` | `ActivatedBy` | `nvarchar(10)` | NULL | - | Activated user ID. |
| `ActivatedDate` | `ActivatedDate` | `datetime2` | NULL | - | Activated date. |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Parent output quantity this BOM is defined for. Must be &gt; 0. |
| `BaseUOM` | `BaseUom` | `nvarchar(10)` | NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `DefinitionCode` | `DefinitionCode` | `nvarchar(30)` | NOT NULL | - | Manufacturing-method code within the product (e.g. STANDARD, LINE-B). Immutable after first save. |
| `DefinitionName` | `DefinitionName` | `nvarchar(100)` | NULL | - | Human-readable name for the logical definition. |
| `EffectiveFrom` | `EffectiveFrom` | `datetime2` | NULL | - | Deprecated: retained for historical hash-version-1 / snapshot-format-2 compatibility only. New selection uses `DefinitionCode` + ACTIVE status, not date windows. |
| `EffectiveTo` | `EffectiveTo` | `datetime2` | NULL | - | Deprecated: retained for historical hash-version-1 / snapshot-format-2 compatibility only. |
| `IsDefaultDefinition` | `IsDefaultDefinition` | `bit` | NOT NULL | Def=`False` | Whether this ACTIVE revision is the product's default definition for Work Order auto-select. Meaningful on ACTIVE rows; enforced by a filtered unique index (one default ACTIVE per product). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `Prefix` | `Prefix` | `nvarchar(10)` | NULL | - | Work-order number prefix (legacy `PrDefMas.Prefix`). |
| `ProdCode` | `ProdCode` | `nvarchar(30)` | NOT NULL | - | Finished/parent manufactured product item code (`IvStockMaster.ICode`). |
| `Remark` | `Remark` | `nvarchar(1000)` | NULL | - | Free-form remark (legacy `PrDefMas.Remark`). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | Def=`DRAFT` | DRAFT \| ACTIVE \| SUPERSEDED \| INACTIVE |
| `ValidatedBy` | `ValidatedBy` | `nvarchar(10)` | NULL | - | Validated user ID. |
| `ValidatedDate` | `ValidatedDate` | `datetime2` | NULL | - | Validated date. |
| `ValidationRuleVersion` | `ValidationRuleVersion` | `nvarchar(30)` | NULL | - | Version of the centralized validation rules last applied to this revision. |
| `ValidationStatus` | `ValidationStatus` | `nvarchar(20)` | NOT NULL | Def=`UNVERIFIED` | UNVERIFIED \| VALID \| INVALID. |
| `Version` | `Version` | `int` | NOT NULL | Def=`0` | Version / revision number. |

### PrBomLabourRequirement
- **SQL Table:** `dbo.PrBomLabourRequirement` | **Entity:** `ErpWeb.Model.Entities.Planning.PrBomLabourRequirement` | **Role:** Master Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(MachineOptionID)` -> `PrBomMachineOption(UID)`, `(OperationID)` -> `PrBomOperation(UID)`
- **Usage:** Operation-level labour requirement standard, optionally specialized per `PrBomMachineOption`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CostBasis` | `CostBasis` | `nvarchar(20)` | NOT NULL | - | Cost basis. |
| `CostRate` | `CostRate` | `decimal(18,6)` | NOT NULL | Def=`0` | Cost rate. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `LabourCode` | `LabourCode` | `nvarchar(20)` | NOT NULL | - | Labour code. |
| `MachineOptionID` | `MachineOptionId` | `bigint` | NULL | FK | Machine option id. (FK -> `PrBomMachineOption.UID`) |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OperationID` | `OperationId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. (FK -> `PrBomOperation.UID`) |
| `RequiredHeadcount` | `RequiredHeadcount` | `decimal(9,4)` | NOT NULL | Def=`0` | Required headcount. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `RunMinutes` | `RunMinutes` | `decimal(18,4)` | NOT NULL | Def=`0` | Run minutes. |
| `SetupMinutes` | `SetupMinutes` | `decimal(18,4)` | NOT NULL | Def=`0` | Setup minutes. |

### PrBomLabourStandard
- **SQL Table:** `dbo.PrBomLabourStandard` | **Entity:** `ErpWeb.Model.Entities.Planning.PrBomLabourStandard` | **Role:** Master Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(MachineOptionID)` -> `PrBomMachineOption(UID)`
- **Usage:** Legacy-compatible labour standard storing cost per output unit (not hourly wage).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CostPerOutputUnit` | `CostPerOutputUnit` | `decimal(19,6)` | NOT NULL | Def=`0` | Cost per output unit. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `LabourCode` | `LabourCode` | `nvarchar(20)` | NOT NULL | - | Labour code. |
| `LabourDescription` | `LabourDescription` | `nvarchar(200)` | NULL | - | Labour description. |
| `MachineOptionID` | `MachineOptionId` | `bigint` | NOT NULL | FK, Def=`0` | Machine option id. (FK -> `PrBomMachineOption.UID`) |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### PrBomMachineOption
- **SQL Table:** `dbo.PrBomMachineOption` | **Entity:** `ErpWeb.Model.Entities.Planning.PrBomMachineOption` | **Role:** Master Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(OperationID)` -> `PrBomOperation(UID)`
- **Usage:** Eligible machine/resource options under a `PrBomOperation`, storing cycle time, cavity/cycle qty, setup time, and default flag.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `ConversionSeconds` | `ConversionSeconds` | `decimal(18,4)` | NOT NULL | Def=`0` | Conversion seconds. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `CycleSeconds` | `CycleSeconds` | `decimal(18,4)` | NOT NULL | Def=`0` | Cycle seconds. |
| `IsPrimary` | `IsPrimary` | `bit` | NOT NULL | Def=`False` | Flag indicating whether primary. |
| `MachineCode` | `MachineCode` | `nvarchar(20)` | NOT NULL | - | Machine code (`PrMachine.Machine_Cd`). |
| `MachineDescription` | `MachineDescription` | `nvarchar(200)` | NULL | - | Machine description. |
| `MachineRatePerHour` | `MachineRatePerHour` | `decimal(19,6)` | NOT NULL | Def=`0` | Machine rate per hour. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OperationID` | `OperationId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. (FK -> `PrBomOperation.UID`) |
| `OutputPerCycle` | `OutputPerCycle` | `decimal(18,4)` | NOT NULL | Def=`1` | Output per cycle. |
| `ParallelMachineCount` | `ParallelMachineCount` | `int` | NOT NULL | Def=`0` | Parallel machine count. |
| `Priority` | `Priority` | `int` | NOT NULL | Def=`1` | Priority. |
| `QueueSeconds` | `QueueSeconds` | `decimal(18,4)` | NOT NULL | Def=`0` | Queue seconds. |
| `ResourceSequence` | `ResourceSequence` | `int` | NOT NULL | Def=`0` | Resource sequence. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SetupSeconds` | `SetupSeconds` | `decimal(18,4)` | NOT NULL | Def=`0` | Setup seconds. |

### PrBomMaterialBranchDefault
- **SQL Table:** `dbo.PrBomMaterialBranchDefault` | **Entity:** `ErpWeb.Model.Entities.Planning.PrBomMaterialBranchDefault` | **Role:** Configuration
- **Primary Key:** `UID`
- **Foreign Keys:** `(MaterialID)` -> `PrDefBOM(UID)`
- **Usage:** Branch-owned default issue warehouse/location for a company-owned `PrDefBOM` material standard.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `MaterialID` | `MaterialId` | `bigint` | NOT NULL | FK, Def=`0` | Material id. (FK -> `PrDefBOM.UID`) |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(20)` | NOT NULL | - | Warehouse facility code (`IvWarehouse`). |

### PrBomOperation
- **SQL Table:** `dbo.PrBomOperation` | **Entity:** `ErpWeb.Model.Entities.Planning.PrBomOperation` | **Role:** Master Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(BomHdrID)` -> `PrBomHdr(UID)`, `(RouteStepID)` -> `PrBomRouteStep(UID)`
- **Usage:** Versioned process operation under a `PrBomRouteStep` (and legacy `PrBomHdr`), defining process code, planned input/output qty, and UOM basis.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BomHdrID` | `BomHdrId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrBomHdr.Uid`. (FK -> `PrBomHdr.UID`) |
| `CentralSequence` | `CentralSequence` | `int` | NOT NULL | Def=`0` | Central sequence. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `IsFinalOperation` | `IsFinalOperation` | `bit` | NOT NULL | Def=`False` | Flag indicating whether final operation. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OperationCode` | `OperationCode` | `nvarchar(20)` | NOT NULL | - | Operation code. |
| `OperationKey` | `OperationKey` | `uniqueidentifier` | NOT NULL | Def=`00000000-0000-0000-0000-000000000000` | Operation key. |
| `OperationLossQty` | `OperationLossQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Operation loss quantity. |
| `OtherCostPerOutputUnit` | `OtherCostPerOutputUnit` | `decimal(19,6)` | NOT NULL | Def=`0` | Other cost per output unit. |
| `OutputBaseQty` | `OutputBaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Output base quantity. |
| `OutputItemCode` | `OutputItemCode` | `nvarchar(30)` | NOT NULL | - | Output item code. |
| `OutputUOM` | `OutputUom` | `nvarchar(10)` | NULL | - | Output unit of measure. |
| `ProcessSequence` | `ProcessSequence` | `int` | NOT NULL | Def=`0` | Process sequence. |
| `ProcessType` | `ProcessType` | `nvarchar(20)` | NOT NULL | - | Process type. |
| `Remark` | `Remark` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RouteStepID` | `RouteStepId` | `bigint` | NULL | FK | Persistent route occurrence. Nullable only while legacy definitions are being migrated. Activation validation must require a value. (FK -> `PrBomRouteStep.UID`) |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SetupLossQty` | `SetupLossQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Setup loss quantity. |
| `StandardDurationMinutes` | `StandardDurationMinutes` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard duration minutes. |
| `UtilitiesOverheadCostPerOutputUnit` | `UtilitiesOverheadCostPerOutputUnit` | `decimal(19,6)` | NOT NULL | Def=`0` | Utilities overhead cost per output unit. |
| `WorkCentreCode` | `WorkCentreCode` | `nvarchar(20)` | NOT NULL | - | Work Centre code (`PrWorkCentre.Work_Centre`). |

### PrBomRouteStep
- **SQL Table:** `dbo.PrBomRouteStep` | **Entity:** `ErpWeb.Model.Entities.Planning.PrBomRouteStep` | **Role:** Master Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(BomHdrID)` -> `PrBomHdr(UID)`
- **Usage:** Versioned route-step occurrence (`WorkCentreCode`, `StageSequence`) under `PrBomHdr`. Supports parallel steps sharing the same `StageSequence`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BomHdrID` | `BomHdrId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrBomHdr.Uid`. (FK -> `PrBomHdr.UID`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OutputItemCode` | `OutputItemCode` | `nvarchar(30)` | NOT NULL | - | Output item code. |
| `OutputType` | `OutputType` | `nvarchar(20)` | NOT NULL | - | Output type. |
| `OutputUOM` | `OutputUom` | `nvarchar(10)` | NOT NULL | - | Output unit of measure. |
| `RouteStepKey` | `RouteStepKey` | `uniqueidentifier` | NOT NULL | Def=`00000000-0000-0000-0000-000000000000` | Route step key. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `StageSequence` | `StageSequence` | `int` | NOT NULL | Def=`0` | Route-stage sequence number (equal values indicate parallel route steps). |
| `StandardOutputQty` | `StandardOutputQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard output quantity. |
| `WorkCentreCode` | `WorkCentreCode` | `nvarchar(20)` | NOT NULL | - | Work Centre code (`PrWorkCentre.Work_Centre`). |
| `YieldPercent` | `YieldPercent` | `decimal(9,4)` | NOT NULL | Def=`0` | Yield percentage. |

### PrCalendar
- **SQL Table:** `dbo.PrCalendar` | **Entity:** `ErpWeb.Model.Entities.Planning.PrCalendar` | **Role:** Master
- **Primary Key:** `Dt`
- **Foreign Keys:** None
- **Usage:** Manufacturing company calendar day table (`dbo.PrCalendar`) marking working days vs holidays/non-working days.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Dt` | `Dt` | `datetime2` | NOT NULL | PK, Def=`1/1/0001 12:00:00 AM` | Date. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Date_Cd` | `DateCd` | `nvarchar(1)` | NULL | - | Date code. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrDefBOM
- **SQL Table:** `dbo.PrDefBOM` | **Entity:** `ErpWeb.Model.Entities.Planning.PrDefBOM` | **Role:** Master Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(BomHdrId)` -> `PrBomHdr(UID)`, `(OperationID)` -> `PrBomOperation(UID)`, `(ProducingRouteStepID)` -> `PrBomRouteStep(UID)`
- **Usage:** Product Definition BOM component line (`dbo.PrDefBOM`) specifying direct child `ItemCode`, `StdQty` per `PrBomHdr.BaseQty`, `ScrapPercent`, and `AlternateGroupCode`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AlternateGroupCode` | `AlternateGroupCode` | `nvarchar(30)` | NULL | - | Normalized alternate group identity (trim + uppercase, max 30). Same `(OperationKey, AlternateGroupCode)` may carry one default and zero or more alternates. Null on legacy non-default rows that were never explicitly grouped. |
| `BomDefault` | `BomDefault` | `bit` | NOT NULL | Def=`True` | Bom default. |
| `BomHdrId` | `BomHdrId` | `bigint` | NOT NULL | FK, Def=`0` | Bom header id. (FK -> `PrBomHdr.UID`) |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `ComponentDefinitionCode` | `ComponentDefinitionCode` | `nvarchar(30)` | NULL | - | When `SupplySource` is `PrMaterialSupplySources.SeparateProductDefinition`, the Product Definition code that produces `ICode`. Null for other supply sources. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `ICode` | `ICode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IName` | `IName` | `nvarchar(200)` | NULL | - | Snapshot of component description at save time. |
| `IssueMethod` | `IssueMethod` | `nvarchar(20)` | NOT NULL | Def=`MANUAL` | Issue method. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `OperationID` | `OperationId` | `bigint` | NULL | FK | Authoritative operation ownership. Nullable only during compatibility migration. (FK -> `PrBomOperation.UID`) |
| `OperationKey` | `OperationKey` | `uniqueidentifier` | NULL | - | Operation key. |
| `ProdCode` | `ProdCode` | `nvarchar(30)` | NOT NULL | - | Finished/parent manufactured product item code (`IvStockMaster.ICode`). |
| `ProducingRouteStepID` | `ProducingRouteStepId` | `bigint` | NULL | FK | The in-house route step that produces this component when `SupplySource` is `PrMaterialSupplySources.InternalRouteWip`. Null for purchased / external lines. The step's `PrBomRouteStep.OutputItemCode` must equal `ICode`; the Work Order snapshot validates the producer graph and rejects cycles. (FK -> `PrBomRouteStep.UID`) |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ScrapPercent` | `ScrapPercent` | `decimal(18,4)` | NOT NULL | Def=`0` | Component scrap percent (>= 0). Compounds per explosion level. |
| `SeqNo` | `SeqNo` | `int` | NOT NULL | Def=`0` | Line or step sequence number. |
| `StdQty` | `StdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard quantity. |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `SupplySource` | `SupplySource` | `nvarchar(40)` | NOT NULL | Def=`PURCHASED` | Supply source. |
| `Tolerance` | `Tolerance` | `decimal(18,4)` | NOT NULL | Def=`0` | Tolerance. |
| `Warehouse` | `Warehouse` | `nvarchar(20)` | NULL | - | Default / preferred source warehouse for material issue (Production may override). |
| `WIPBomDefault` | `WipBomDefault` | `bit` | NOT NULL | Def=`False` | Legacy WIP flag â€” persist only; not exposed in UI. |

### PrDefMachine
- **SQL Table:** `dbo.PrDefMachine` | **Entity:** `ErpWeb.Model.Entities.Planning.PrDefMachine` | **Role:** Master (Legacy)
- **Primary Key:** `ProdCode`, `WCCode`, `WCICode`, `ProcessCode`, `MachineCode`
- **Foreign Keys:** `(ProdCode)` -> `PrDefMas(ICode)`
- **Usage:** Legacy Product-definition machine routing line (`dbo.PrDefMachine`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ProdCode` | `ProdCode` | `nvarchar(20)` | NOT NULL | PK, FK | Finished/parent manufactured product item code (`IvStockMaster.ICode`). (FK -> `PrDefMas.ICode`) |
| `WCCode` | `WcCode` | `nvarchar(20)` | NOT NULL | PK | Work centre code. |
| `WCICode` | `WciCode` | `nvarchar(20)` | NOT NULL | PK | Wci code. |
| `ProcessCode` | `ProcessCode` | `nvarchar(10)` | NOT NULL | PK | Manufacturing process code (`PrProcess.Process_Cd`). |
| `MachineCode` | `MachineCode` | `nvarchar(10)` | NOT NULL | PK | Machine code (`PrMachine.Machine_Cd`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `ConversionTime` | `ConversionTime` | `float` | NULL | - | Conversion time. |
| `CycleTime` | `CycleTime` | `float` | NOT NULL | Def=`0` | Cycle time. |
| `CycleTimeCal` | `CycleTimeCal` | `float` | NULL | - | Cycle time calendar. |
| `CycleTimeInvd` | `CycleTimeInvd` | `float` | NULL | - | Cycle time invd. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `MacDefault` | `MacDefault` | `bit` | NULL | - | Machine default. |
| `MachineName` | `MachineName` | `nvarchar(30)` | NULL | - | Machine name. |
| `NoMachine` | `NoMachine` | `int` | NULL | - | Number machine. |
| `QueueTime` | `QueueTime` | `float` | NULL | - | Queue time. |
| `SeqNo` | `SeqNo` | `int` | NULL | - | Line or step sequence number. |
| `StartupTime` | `StartupTime` | `float` | NULL | - | Startup time. |

### PrDefMas
- **SQL Table:** `dbo.PrDefMas` | **Entity:** `ErpWeb.Model.Entities.Planning.PrDefMa` | **Role:** Master (Legacy)
- **Primary Key:** `ICode`
- **Foreign Keys:** None
- **Usage:** Legacy Product-definition master (`dbo.PrDefMas`). Retained for compatibility alongside `PrBomHdr`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ICode` | `ICode` | `nvarchar(20)` | NOT NULL | PK | Inventory item code (`IvStockMaster.ICode`). |
| `ActPrdCode` | `ActPrdCode` | `nvarchar(20)` | NULL | - | Actual product item code (`IvStockMaster.ICode`). |
| `Active` | `Active` | `bit` | NULL | - | Active status flag (`1` = active, `0` = inactive). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `DRNo` | `DrNo` | `nvarchar(20)` | NULL | - | Delivery Request document number (`SaDeliveryRequest.DrNo`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `Prefix` | `Prefix` | `nvarchar(10)` | NULL | - | Prefix. |
| `Remark` | `Remark` | `nvarchar(1000)` | NULL | - | Free-text operational/document remarks. |
| `StdBatchSize` | `StdBatchSize` | `float` | NULL | - | Standard batch size. |
| `StdUOM` | `StdUom` | `nvarchar(5)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `TotalTime` | `TotalTime` | `float` | NULL | - | Total time. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUid` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrDefProcess
- **SQL Table:** `dbo.PrDefProcess` | **Entity:** `ErpWeb.Model.Entities.Planning.PrDefProcess` | **Role:** Master (Legacy)
- **Primary Key:** `ProdCode`, `WCCode`, `WCICode`, `ProcessCode`
- **Foreign Keys:** `(ProdCode)` -> `PrDefMas(ICode)`
- **Usage:** Legacy Product-definition process routing line (`dbo.PrDefProcess`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ProdCode` | `ProdCode` | `nvarchar(20)` | NOT NULL | PK, FK | Finished/parent manufactured product item code (`IvStockMaster.ICode`). (FK -> `PrDefMas.ICode`) |
| `WCCode` | `WcCode` | `nvarchar(20)` | NOT NULL | PK | Work centre code. |
| `WCICode` | `WciCode` | `nvarchar(20)` | NOT NULL | PK | Wci code. |
| `ProcessCode` | `ProcessCode` | `nvarchar(10)` | NOT NULL | PK | Manufacturing process code (`PrProcess.Process_Cd`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `FinalProcess` | `FinalProcess` | `bit` | NULL | - | Final process. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `OperationLostQty` | `OperationLostQty` | `float` | NULL | - | Operation lost quantity. |
| `Remark` | `Remark` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SCode` | `SCode` | `nvarchar(20)` | NULL | - | S code. |
| `SeqNo` | `SeqNo` | `int` | NULL | - | Line or step sequence number. |
| `SetupLostQty` | `SetupLostQty` | `float` | NULL | - | Setup lost quantity. |

### PrDefWCenter
- **SQL Table:** `dbo.PrDefWCenter` | **Entity:** `ErpWeb.Model.Entities.Planning.PrDefWcenter` | **Role:** Master (Legacy)
- **Primary Key:** `ProdCode`, `WCCode`, `ICode`
- **Foreign Keys:** `(ProdCode)` -> `PrDefMas(ICode)`
- **Usage:** Legacy Product-definition work-centre routing line (`dbo.PrDefWCenter`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ProdCode` | `ProdCode` | `nvarchar(20)` | NOT NULL | PK, FK | Finished/parent manufactured product item code (`IvStockMaster.ICode`). (FK -> `PrDefMas.ICode`) |
| `WCCode` | `WcCode` | `nvarchar(20)` | NOT NULL | PK | Work centre code. |
| `ICode` | `ICode` | `nvarchar(20)` | NOT NULL | PK | Inventory item code (`IvStockMaster.ICode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `Class` | `Class` | `nvarchar(10)` | NULL | - | Class. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `SCode` | `SCode` | `nvarchar(20)` | NULL | - | S code. |
| `SeqNo` | `SeqNo` | `int` | NULL | - | Line or step sequence number. |
| `StdPackSize` | `StdPackSize` | `float` | NULL | - | Standard pack size. |
| `StdUOM` | `StdUom` | `nvarchar(5)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |

### PrHoliday
- **SQL Table:** `dbo.PrHoliday` | **Entity:** `ErpWeb.Model.Entities.Planning.PrHoliday` | **Role:** Master
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Company/plant holiday master (`dbo.PrHoliday`) used by planning calendars.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `DateOff` | `DateOff` | `datetime2` | NULL | - | Date off. |
| `Description` | `Description` | `nvarchar(50)` | NULL | - | Description. |
| `Year` | `Year` | `int` | NULL | - | Year. |

### PrMacMaintenance
- **SQL Table:** `dbo.PrMacMaintenance` | **Entity:** `ErpWeb.Model.Entities.Planning.PrMacMaintenance` | **Role:** Maintenance
- **Primary Key:** `ID`
- **Foreign Keys:** None
- **Usage:** Machine breakdown / maintenance execution record (`dbo.PrMacMaintenance`) tracking downtime, action taken, and technician.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `ActionBy` | `ActionBy` | `nvarchar(20)` | NULL | - | Action user ID. |
| `ActionOn` | `ActionOn` | `datetime2` | NULL | - | Date/time of action on. |
| `ActionTaken` | `ActionTaken` | `nvarchar(max)` | NULL | - | Action taken. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NOT NULL | - | Comp code. |
| `Description` | `Description` | `nvarchar(max)` | NULL | - | Description. |
| `EndDateTime` | `EndDateTime` | `datetime2` | NULL | - | End date time. |
| `LabourCost` | `LabourCost` | `decimal(19,2)` | NOT NULL | Def=`0` | Labour cost. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `MType` | `MType` | `nvarchar(10)` | NULL | - | M type. |
| `MacCode` | `MacCode` | `nvarchar(30)` | NULL | - | Machine code. |
| `Name` | `Name` | `nvarchar(100)` | NULL | - | Name. |
| `OtherCost` | `OtherCost` | `decimal(19,2)` | NOT NULL | Def=`0` | Other cost. |
| `PartsCost` | `PartsCost` | `decimal(19,2)` | NOT NULL | Def=`0` | Parts cost. |
| `PreventiveUid` | `PreventiveUid` | `int` | NULL | - | Preventive unique ID. |
| `ReasonCd` | `ReasonCd` | `nvarchar(10)` | NULL | - | Reason code. |
| `RefCode` | `RefCode` | `nvarchar(25)` | NULL | - | Reference code. |
| `Remark` | `Remark` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `Reminder` | `Reminder` | `nvarchar(10)` | NULL | - | Reminder. |
| `RepType` | `RepType` | `nvarchar(25)` | NULL | - | Rep type. |
| `ReportBy` | `ReportBy` | `nvarchar(20)` | NULL | - | Report user ID. |
| `StartDateTime` | `StartDateTime` | `datetime2` | NULL | - | Start date time. |
| `Status` | `Status` | `nvarchar(20)` | NULL | - | Current workflow or lifecycle status code. |
| `TrxDate` | `TrxDate` | `datetime2` | NULL | - | Transaction document date. |

### PrMacMaintenanceImages
- **SQL Table:** `dbo.PrMacMaintenanceImages` | **Entity:** `ErpWeb.Model.Entities.Planning.PrMacMaintenanceImage` | **Role:** Attachment
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Photo/image attachments on a `PrMacMaintenance` record.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `filename` | `Filename` | `nvarchar(100)` | NULL | - | Filename. |
| `ImageURL` | `ImageUrl` | `nvarchar(100)` | NULL | - | Image url. |
| `RefCode` | `RefCode` | `nvarchar(25)` | NULL | - | Reference code. |

### PrMacSeq
- **SQL Table:** `dbo.PrMacSeq` | **Entity:** `ErpWeb.Model.Entities.Planning.PrMacSeq` | **Role:** Master
- **Primary Key:** `Machine_Cd`, `Process_Cd`
- **Foreign Keys:** None
- **Usage:** Machine sequence / ordering master (`dbo.PrMacSeq`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Machine_Cd` | `MachineCd` | `nvarchar(10)` | NOT NULL | PK | Machine code (`PrMachine.Machine_Cd`). |
| `Process_Cd` | `ProcessCd` | `nvarchar(10)` | NOT NULL | PK | Manufacturing process code (`PrProcess.Process_Cd`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `SeqNo` | `SeqNo` | `int` | NULL | - | Line or step sequence number. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUid` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrMachine
- **SQL Table:** `dbo.PrMachine` | **Entity:** `ErpWeb.Model.Entities.Planning.PrMachine` | **Role:** Master
- **Primary Key:** `Machine_Cd`, `Process_Cd`
- **Foreign Keys:** None
- **Usage:** Production machine / equipment master (`Machine_Cd`) linked to work centre, machine type, capacity, and calendar.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Machine_Cd` | `MachineCd` | `nvarchar(10)` | NOT NULL | PK | Machine code (`PrMachine.Machine_Cd`). |
| `Process_Cd` | `ProcessCd` | `nvarchar(10)` | NOT NULL | PK | Manufacturing process code (`PrProcess.Process_Cd`). |
| `Active` | `Active` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `ConversionTime` | `ConversionTime` | `float` | NULL | - | Conversion time. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `HourlyCost` | `HourlyCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Hourly cost. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `Machine_Des` | `MachineDes` | `nvarchar(30)` | NULL | - | Machine des. |
| `MachineType` | `MachineType` | `nvarchar(30)` | NULL | - | Machine type. |
| `QueueTime` | `QueueTime` | `float` | NULL | - | Queue time. |
| `SerialNo` | `SerialNo` | `nvarchar(50)` | NULL | - | Serial number. |
| `StartupTime` | `StartupTime` | `float` | NULL | - | Startup time. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUid` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrMaintenanceReason
- **SQL Table:** `dbo.PrMaintenanceReason` | **Entity:** `ErpWeb.Model.Entities.Planning.PrMaintenanceReason` | **Role:** Master
- **Primary Key:** `CompCode`, `ReasonCd`
- **Foreign Keys:** None
- **Usage:** Machine maintenance / downtime reason code master (`dbo.PrMaintenanceReason`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompCode` | `CompCode` | `nvarchar(10)` | NOT NULL | PK | Comp code. |
| `ReasonCd` | `ReasonCd` | `nvarchar(10)` | NOT NULL | PK | Reason code. |
| `Active` | `Active` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Description` | `Description` | `nvarchar(100)` | NOT NULL | - | Description. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `ReasonType` | `ReasonType` | `nvarchar(20)` | NOT NULL | - | Reason type. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUid` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrOperator
- **SQL Table:** `dbo.PrOperator` | **Entity:** `ErpWeb.Model.Entities.Planning.PrOperator` | **Role:** Master
- **Primary Key:** `Code`
- **Foreign Keys:** None
- **Usage:** Production operator / worker master (`dbo.PrOperator`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Code` | `Code` | `nvarchar(20)` | NOT NULL | PK | Code. |
| `Active` | `Active` | `bit` | NULL | - | Active status flag (`1` = active, `0` = inactive). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `LocationCode` | `LocationCode` | `nvarchar(5)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `Name` | `Name` | `nvarchar(100)` | NOT NULL | - | Name. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUid` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrPreventive
- **SQL Table:** `dbo.PrPreventive` | **Entity:** `ErpWeb.Model.Entities.Planning.PrPreventive` | **Role:** Maintenance
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Preventive maintenance schedule / downtime windows (`dbo.PrPreventive`) for machines.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NOT NULL | - | Comp code. |
| `CompletedBy` | `CompletedBy` | `nvarchar(20)` | NULL | - | Completed user ID. |
| `CompletedOn` | `CompletedOn` | `datetime2` | NULL | - | Date/time of completed on. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Down_Dt` | `DownDt` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Down date. |
| `End_Tm` | `EndTm` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | End time. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `Machine_Cd` | `MachineCd` | `nvarchar(10)` | NOT NULL | - | Machine code (`PrMachine.Machine_Cd`). |
| `Reason_Cd` | `ReasonCd` | `nvarchar(10)` | NULL | - | Reason code. |
| `Remark` | `Remark` | `nvarchar(100)` | NULL | - | Free-text operational/document remarks. |
| `Start_Tm` | `StartTm` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Start time. |
| `Status` | `Status` | `nvarchar(15)` | NOT NULL | Def=`PLANNED` | Current workflow or lifecycle status code. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrProcess
- **SQL Table:** `dbo.PrProcess` | **Entity:** `ErpWeb.Model.Entities.Planning.PrProcess` | **Role:** Master
- **Primary Key:** `Process_Cd`, `Work_Centre`
- **Foreign Keys:** None
- **Usage:** Work process master (`Process_Cd + Work_Centre`) defining standard manufacturing steps.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Process_Cd` | `ProcessCd` | `nvarchar(10)` | NOT NULL | PK | Manufacturing process code (`PrProcess.Process_Cd`). |
| `Work_Centre` | `WorkCentre` | `nvarchar(10)` | NOT NULL | PK | Work Centre code (`PrWorkCentre.Work_Centre`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `Process_Des` | `ProcessDes` | `nvarchar(30)` | NULL | - | Process des. |
| `Sequence` | `Sequence` | `int` | NULL | - | Sequence. |
| `Stock` | `Stock` | `bit` | NULL | - | Stock. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUid` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |

### PrSchBOM
- **SQL Table:** `dbo.PrSchBOM` | **Entity:** `ErpWeb.Model.Entities.Planning.PrSchBom` | **Role:** Legacy Snapshot
- **Primary Key:** `ScheCode`, `RelNo`, `ProdCode`, `WCCode`, `WCICode`, `ProcessCode`, `ICode`
- **Foreign Keys:** `(ScheCode, RelNo)` -> `PrSchMas(ScheCode, RelNo)`
- **Usage:** Legacy work-order BOM snapshot line (`dbo.PrSchBOM`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ScheCode` | `ScheCode` | `nvarchar(20)` | NOT NULL | PK, FK | Sche code. (FK -> `PrSchMas.ScheCode`) |
| `RelNo` | `RelNo` | `smallint` | NOT NULL | PK, FK, Def=`0` | Release/revision number. (FK -> `PrSchMas.RelNo`) |
| `ProdCode` | `ProdCode` | `nvarchar(20)` | NOT NULL | PK | Finished/parent manufactured product item code (`IvStockMaster.ICode`). |
| `WCCode` | `WcCode` | `nvarchar(20)` | NOT NULL | PK | Work centre code. |
| `WCICode` | `WciCode` | `nvarchar(20)` | NOT NULL | PK | Wci code. |
| `ProcessCode` | `ProcessCode` | `nvarchar(10)` | NOT NULL | PK | Manufacturing process code (`PrProcess.Process_Cd`). |
| `ICode` | `ICode` | `nvarchar(20)` | NOT NULL | PK | Inventory item code (`IvStockMaster.ICode`). |
| `BomDefault` | `BomDefault` | `bit` | NULL | - | Bom default. |
| `IName` | `IName` | `nvarchar(200)` | NULL | - | I name. |
| `StdQty` | `StdQty` | `float` | NULL | - | Standard quantity. |
| `StdUOM` | `StdUom` | `nvarchar(5)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `tolerance` | `Tolerance` | `smallint` | NULL | - | Tolerance. |
| `Warehouse` | `Warehouse` | `nvarchar(10)` | NULL | - | Warehouse. |
| `WIPBomDefault` | `WipBomDefault` | `bit` | NULL | - | Work-in-progress bom default. |

### PrSchLabour
- **SQL Table:** `dbo.PrSchLabour` | **Entity:** `ErpWeb.Model.Entities.Planning.PrSchLabour` | **Role:** Legacy Snapshot
- **Primary Key:** `ScheCode`, `RelNo`, `ProdCode`, `WCCode`, `WCICode`, `ProcessCode`, `MachineCode`, `LabourCode`
- **Foreign Keys:** `(ScheCode, RelNo)` -> `PrSchMas(ScheCode, RelNo)`
- **Usage:** Legacy work-order labour snapshot line (`dbo.PrSchLabour`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ScheCode` | `ScheCode` | `nvarchar(20)` | NOT NULL | PK, FK | Sche code. (FK -> `PrSchMas.ScheCode`) |
| `RelNo` | `RelNo` | `smallint` | NOT NULL | PK, FK, Def=`0` | Release/revision number. (FK -> `PrSchMas.RelNo`) |
| `ProdCode` | `ProdCode` | `nvarchar(20)` | NOT NULL | PK | Finished/parent manufactured product item code (`IvStockMaster.ICode`). |
| `WCCode` | `WcCode` | `nvarchar(20)` | NOT NULL | PK | Work centre code. |
| `WCICode` | `WciCode` | `nvarchar(20)` | NOT NULL | PK | Wci code. |
| `ProcessCode` | `ProcessCode` | `nvarchar(10)` | NOT NULL | PK | Manufacturing process code (`PrProcess.Process_Cd`). |
| `MachineCode` | `MachineCode` | `nvarchar(10)` | NOT NULL | PK | Machine code (`PrMachine.Machine_Cd`). |
| `LabourCode` | `LabourCode` | `nvarchar(50)` | NOT NULL | PK | Labour code. |
| `LabourCost` | `LabourCost` | `float` | NULL | - | Labour cost. |

### PrSchMachine
- **SQL Table:** `dbo.PrSchMachine` | **Entity:** `ErpWeb.Model.Entities.Planning.PrSchMachine` | **Role:** Legacy Snapshot
- **Primary Key:** `ScheCode`, `RelNo`, `ProdCode`, `WCCode`, `WCICode`, `ProcessCode`, `MachineCode`
- **Foreign Keys:** `(ScheCode, RelNo)` -> `PrSchMas(ScheCode, RelNo)`
- **Usage:** Legacy work-order machine snapshot line (`dbo.PrSchMachine`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ScheCode` | `ScheCode` | `nvarchar(20)` | NOT NULL | PK, FK | Sche code. (FK -> `PrSchMas.ScheCode`) |
| `RelNo` | `RelNo` | `smallint` | NOT NULL | PK, FK, Def=`0` | Release/revision number. (FK -> `PrSchMas.RelNo`) |
| `ProdCode` | `ProdCode` | `nvarchar(20)` | NOT NULL | PK | Finished/parent manufactured product item code (`IvStockMaster.ICode`). |
| `WCCode` | `WcCode` | `nvarchar(20)` | NOT NULL | PK | Work centre code. |
| `WCICode` | `WciCode` | `nvarchar(20)` | NOT NULL | PK | Wci code. |
| `ProcessCode` | `ProcessCode` | `nvarchar(10)` | NOT NULL | PK | Manufacturing process code (`PrProcess.Process_Cd`). |
| `MachineCode` | `MachineCode` | `nvarchar(10)` | NOT NULL | PK | Machine code (`PrMachine.Machine_Cd`). |
| `CompleteDate` | `CompleteDate` | `datetime2` | NULL | - | Complete date. |
| `ConversionTime` | `ConversionTime` | `float` | NULL | - | Conversion time. |
| `CycleTime` | `CycleTime` | `float` | NULL | - | Cycle time. |
| `MacDefault` | `MacDefault` | `bit` | NULL | - | Machine default. |
| `MachineName` | `MachineName` | `nvarchar(30)` | NULL | - | Machine name. |
| `QueueTime` | `QueueTime` | `float` | NULL | - | Queue time. |
| `SeqNo` | `SeqNo` | `int` | NULL | - | Line or step sequence number. |
| `StartDate` | `StartDate` | `datetime2` | NULL | - | Start date. |
| `StartupTime` | `StartupTime` | `float` | NULL | - | Startup time. |

### PrSchMas
- **SQL Table:** `dbo.PrSchMas` | **Entity:** `ErpWeb.Model.Entities.Planning.PrSchMa` | **Role:** Legacy Snapshot Header
- **Primary Key:** `ScheCode`, `RelNo`
- **Foreign Keys:** None
- **Usage:** Legacy work-order / schedule header snapshot (`dbo.PrSchMas`). Replaced by `ProductionWorkOrder` in V2.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ScheCode` | `ScheCode` | `nvarchar(20)` | NOT NULL | PK | Sche code. |
| `RelNo` | `RelNo` | `smallint` | NOT NULL | PK, Def=`0` | Release/revision number. |
| `Active` | `Active` | `bit` | NULL | - | Active status flag (`1` = active, `0` = inactive). |
| `CompletedDate` | `CompletedDate` | `datetime2` | NULL | - | Completed date. |
| `ConsignQty` | `ConsignQty` | `float` | NULL | - | Consign quantity. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `DeliveryQty` | `DeliveryQty` | `float` | NULL | - | Delivery quantity. |
| `DesireQty` | `DesireQty` | `float` | NULL | - | Desire quantity. |
| `DRNo` | `DrNo` | `nvarchar(50)` | NULL | - | Delivery Request document number (`SaDeliveryRequest.DrNo`). |
| `FinalIssue` | `FinalIssue` | `bit` | NULL | - | Final issue. |
| `ICode` | `ICode` | `nvarchar(20)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `ImageUrl` | `ImageUrl` | `nvarchar(100)` | NULL | - | Image url. |
| `Release` | `Release` | `int` | NULL | - | Release. |
| `Remarks` | `Remarks` | `nvarchar(1000)` | NULL | - | Free-text operational/document remarks. |
| `ScheQty` | `ScheQty` | `float` | NULL | - | Sche quantity. |
| `StartDate` | `StartDate` | `datetime2` | NULL | - | Start date. |
| `StartFromStartDate` | `StartFromStartDate` | `bit` | NULL | - | Start from start date. |
| `Status` | `Status` | `nvarchar(15)` | NULL | - | Current workflow or lifecycle status code. |
| `StdBatchSize` | `StdBatchSize` | `float` | NULL | - | Standard batch size. |
| `StdUOM` | `StdUom` | `nvarchar(5)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `TransactionDate` | `TransactionDate` | `datetime2` | NULL | - | Transaction date. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUid` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrSchProcess
- **SQL Table:** `dbo.PrSchProcess` | **Entity:** `ErpWeb.Model.Entities.Planning.PrSchProcess` | **Role:** Legacy Snapshot
- **Primary Key:** `ScheCode`, `RelNo`, `ProdCode`, `WCCode`, `WCICode`, `ProcessCode`
- **Foreign Keys:** `(ScheCode, RelNo)` -> `PrSchMas(ScheCode, RelNo)`
- **Usage:** Legacy work-order process snapshot line (`dbo.PrSchProcess`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ScheCode` | `ScheCode` | `nvarchar(20)` | NOT NULL | PK, FK | Sche code. (FK -> `PrSchMas.ScheCode`) |
| `RelNo` | `RelNo` | `smallint` | NOT NULL | PK, FK, Def=`0` | Release/revision number. (FK -> `PrSchMas.RelNo`) |
| `ProdCode` | `ProdCode` | `nvarchar(20)` | NOT NULL | PK | Finished/parent manufactured product item code (`IvStockMaster.ICode`). |
| `WCCode` | `WcCode` | `nvarchar(20)` | NOT NULL | PK | Work centre code. |
| `WCICode` | `WciCode` | `nvarchar(20)` | NOT NULL | PK | Wci code. |
| `ProcessCode` | `ProcessCode` | `nvarchar(10)` | NOT NULL | PK | Manufacturing process code (`PrProcess.Process_Cd`). |
| `Completed` | `Completed` | `bit` | NULL | - | Completed. |
| `EndDate` | `EndDate` | `datetime2` | NULL | - | End date. |
| `FinalProcess` | `FinalProcess` | `bit` | NULL | - | Final process. |
| `OperationLostQty` | `OperationLostQty` | `float` | NULL | - | Operation lost quantity. |
| `Remark` | `Remark` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SeqNo` | `SeqNo` | `int` | NULL | - | Line or step sequence number. |
| `SetupLostQty` | `SetupLostQty` | `float` | NULL | - | Setup lost quantity. |
| `StartDate` | `StartDate` | `datetime2` | NULL | - | Start date. |

### PrSchWCenter
- **SQL Table:** `dbo.PrSchWCenter` | **Entity:** `ErpWeb.Model.Entities.Planning.PrSchWcenter` | **Role:** Legacy Snapshot
- **Primary Key:** `ScheCode`, `RelNo`, `ProdCode`, `WCCode`, `ICode`
- **Foreign Keys:** `(ScheCode, RelNo)` -> `PrSchMas(ScheCode, RelNo)`
- **Usage:** Legacy work-order work-centre snapshot line (`dbo.PrSchWCenter`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ScheCode` | `ScheCode` | `nvarchar(20)` | NOT NULL | PK, FK | Sche code. (FK -> `PrSchMas.ScheCode`) |
| `RelNo` | `RelNo` | `smallint` | NOT NULL | PK, FK, Def=`0` | Release/revision number. (FK -> `PrSchMas.RelNo`) |
| `ProdCode` | `ProdCode` | `nvarchar(20)` | NOT NULL | PK | Finished/parent manufactured product item code (`IvStockMaster.ICode`). |
| `WCCode` | `WcCode` | `nvarchar(20)` | NOT NULL | PK | Work centre code. |
| `ICode` | `ICode` | `nvarchar(20)` | NOT NULL | PK | Inventory item code (`IvStockMaster.ICode`). |
| `Class` | `Class` | `nvarchar(10)` | NULL | - | Class. |
| `CompleteDate` | `CompleteDate` | `datetime2` | NULL | - | Complete date. |
| `Completed` | `Completed` | `bit` | NULL | - | Completed. |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `ScheQty` | `ScheQty` | `float` | NULL | - | Sche quantity. |
| `SeqNo` | `SeqNo` | `int` | NULL | - | Line or step sequence number. |
| `StartDate` | `StartDate` | `datetime2` | NULL | - | Start date. |
| `StdPackSize` | `StdPackSize` | `float` | NULL | - | Standard pack size. |
| `StdUOM` | `StdUom` | `nvarchar(5)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |

### PrShift
- **SQL Table:** `dbo.PrShift` | **Entity:** `ErpWeb.Model.Entities.Planning.PrShift` | **Role:** Master
- **Primary Key:** `Shift_Cd`
- **Foreign Keys:** None
- **Usage:** Shift definition master (`Shift_Cd`, start/end times, legacy break columns + `BreakStorageVersion`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Shift_Cd` | `ShiftCd` | `nvarchar(10)` | NOT NULL | PK | Shift code (`PrShift.Shift_Cd`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `BreakStorageVersion` | `BreakStorageVersion` | `tinyint` | NOT NULL | Def=`0` | Break storage version. |
| `Break_Tm1From` | `BreakTm1From` | `datetime2` | NULL | - | Shift break slot 1 start time (legacy slot). |
| `Break_Tm1To` | `BreakTm1To` | `datetime2` | NULL | - | Shift break slot 1 end time (legacy slot). |
| `Break_Tm2From` | `BreakTm2From` | `datetime2` | NULL | - | Shift break slot 2 start time (legacy slot). |
| `Break_Tm2To` | `BreakTm2To` | `datetime2` | NULL | - | Shift break slot 2 end time (legacy slot). |
| `Break_Tm3From` | `BreakTm3From` | `datetime2` | NULL | - | Shift break slot 3 start time (legacy slot). |
| `Break_Tm3To` | `BreakTm3To` | `datetime2` | NULL | - | Shift break slot 3 end time (legacy slot). |
| `Break_Tm4From` | `BreakTm4From` | `datetime2` | NULL | - | Shift break slot 4 start time (legacy slot). |
| `Break_Tm4To` | `BreakTm4To` | `datetime2` | NULL | - | Shift break slot 4 end time (legacy slot). |
| `Break_Tm5From` | `BreakTm5From` | `datetime2` | NULL | - | Shift break slot 5 start time (legacy slot). |
| `Break_Tm5To` | `BreakTm5To` | `datetime2` | NULL | - | Shift break slot 5 end time (legacy slot). |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `End_Tm` | `EndTm` | `datetime2` | NULL | - | End time. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `OT_StartTime` | `OtStartTime` | `datetime2` | NULL | - | Ot start time. |
| `Override_MRP_Plan` | `OverrideMrpPlan` | `nvarchar(1)` | NULL | - | Override mrp plan. |
| `Shift_Des` | `ShiftDes` | `nvarchar(30)` | NULL | - | Shift des. |
| `Start_Tm` | `StartTm` | `datetime2` | NULL | - | Start time. |
| `totaltime` | `TotalTime` | `float` | NULL | - | Total time. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUid` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrShiftBreak
- **SQL Table:** `dbo.PrShiftBreak` | **Entity:** `ErpWeb.Model.Entities.Planning.PrShiftBreak` | **Role:** Master Extension
- **Primary Key:** `CompCode`, `Shift_Cd`, `BreakSeq`
- **Foreign Keys:** None
- **Usage:** Normalized break-window rows (`BreakFrom`, `BreakTo`, `BreakSeq`) belonging to a `PrShift`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompCode` | `CompCode` | `nvarchar(10)` | NOT NULL | PK | Comp code. |
| `Shift_Cd` | `ShiftCd` | `nvarchar(10)` | NOT NULL | PK | Shift code (`PrShift.Shift_Cd`). |
| `BreakSeq` | `BreakSeq` | `tinyint` | NOT NULL | PK, Def=`0` | Break sequence. |
| `BreakFrom` | `BreakFrom` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Date/time of break from. |
| `BreakTo` | `BreakTo` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Date/time of break to. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrShiftCalendar
- **SQL Table:** `dbo.PrShiftCalendar` | **Entity:** `ErpWeb.Model.Entities.Planning.PrShiftCalendar` | **Role:** Master
- **Primary Key:** `Dt`, `MachineCode`
- **Foreign Keys:** None
- **Usage:** Machine-level shift calendar day table (`dbo.PrShiftCalendar`) assigning shifts to machines by date.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Dt` | `Dt` | `datetime2` | NOT NULL | PK, Def=`1/1/0001 12:00:00 AM` | Date. |
| `MachineCode` | `MachineCode` | `nvarchar(10)` | NOT NULL | PK | Machine code (`PrMachine.Machine_Cd`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Date_Cd` | `DateCd` | `nvarchar(1)` | NULL | - | Date code. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `ShfGrp_Cd` | `ShfGrpCd` | `nvarchar(10)` | NULL | - | Shf grp code. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrShiftGroup
- **SQL Table:** `dbo.PrShiftGroup` | **Entity:** `ErpWeb.Model.Entities.Planning.PrShiftGroup` | **Role:** Master
- **Primary Key:** `ShfGrp_Cd`, `Shift_Cd`
- **Foreign Keys:** None
- **Usage:** Shift group assignment master (`dbo.PrShiftGroup`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ShfGrp_Cd` | `ShfGrpCd` | `nvarchar(10)` | NOT NULL | PK | Shf grp code. |
| `Shift_Cd` | `ShiftCd` | `nvarchar(10)` | NOT NULL | PK | Shift code (`PrShift.Shift_Cd`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `DefaultGrp` | `DefaultGrp` | `bit` | NULL | - | Default grp. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `ShfGrp_Des` | `ShfGrpDes` | `nvarchar(30)` | NOT NULL | - | Shf grp des. |
| `ShiftColor` | `ShiftColor` | `nvarchar(20)` | NULL | - | Shift color. |
| `TotalTime` | `TotalTime` | `int` | NULL | - | Total time. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUid` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrShiftIcon
- **SQL Table:** `dbo.PrShiftIcon` | **Entity:** `ErpWeb.Model.Entities.Planning.PrShiftIcon` | **Role:** Reference
- **Primary Key:** `Shift_Cd`, `ShiftPeriod`
- **Foreign Keys:** None
- **Usage:** UI icon path reference table for shifts (`dbo.PrShiftIcon`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Shift_Cd` | `ShiftCd` | `nvarchar(10)` | NOT NULL | PK | Shift code (`PrShift.Shift_Cd`). |
| `ShiftPeriod` | `ShiftPeriod` | `nvarchar(10)` | NOT NULL | PK | Shift period. |
| `imgPath` | `ImgPath` | `nvarchar(1000)` | NULL | - | Img path. |

### PrWorkCentre
- **SQL Table:** `dbo.PrWorkCentre` | **Entity:** `ErpWeb.Model.Entities.Planning.PrWorkCentre` | **Role:** Master
- **Primary Key:** `Wrk_Ctr_Cd`
- **Foreign Keys:** None
- **Usage:** Manufacturing Work Centre master (`Work_Centre`, description, class/type).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Wrk_Ctr_Cd` | `WrkCtrCd` | `nvarchar(10)` | NOT NULL | PK | Wrk ctr code. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `Class` | `Class` | `nvarchar(10)` | NULL | - | Class. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUid` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Wrk_Ctr_Des` | `WrkCtrDes` | `nvarchar(30)` | NULL | - | Wrk ctr des. |

### PrWorkPefix
- **SQL Table:** `dbo.PrWorkPefix` | **Entity:** `ErpWeb.Model.Entities.Planning.PrWorkPefix` | **Role:** Configuration
- **Primary Key:** `Prefix`
- **Foreign Keys:** None
- **Usage:** Work Order document number prefix master (`dbo.PrWorkPefix` — legacy spelling preserved).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Prefix` | `Prefix` | `nvarchar(10)` | NOT NULL | PK | Prefix. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `CompCode` | `CompCode` | `nvarchar(10)` | NULL | - | Comp code. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Description` | `Description` | `nvarchar(30)` | NULL | - | Description. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UpdatedUID` | `UpdatedUid` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |

### PrFinishedGoodFact
- **SQL Table:** `dbo.PrFinishedGoodFact` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionFinishedGoodFact` | **Role:** Ledger Fact
- **Primary Key:** `Id`
- **Foreign Keys:** `(BatchId)` -> `PrFinishedGoodReceipt(BatchId)`, `(DestinationBalanceId)` -> `IvBalLoc(ID)`, `(InventoryHistoryId)` -> `IvTrxHistory(ID)`, `(ProductionMovementId)` -> `PrProductionBalLotMovement(UID)`, `(ReversesFactId)` -> `PrFinishedGoodFact(Id)`, `(SourceId)` -> `PrFinishedGoodSource(Id)`, `(StockPostingId)` -> `StockPosting(Id)`
- **Usage:** Immutable evidence joining the Production WIP-out leg and Inventory FG-in leg (`dbo.PrFinishedGoodFact`). Reversal appends a new fact.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BatchId` | `BatchId` | `int` | NOT NULL | FK, Def=`0` | Batch id. (FK -> `PrFinishedGoodReceipt.BatchId`) |
| `DestinationBalanceId` | `DestinationBalanceId` | `int` | NOT NULL | FK, Def=`0` | Destination balance id. (FK -> `IvBalLoc.ID`) |
| `InventoryHistoryId` | `InventoryHistoryId` | `int` | NOT NULL | FK, Def=`0` | Inventory history id. (FK -> `IvTrxHistory.ID`) |
| `ProductionMovementId` | `ProductionMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Production movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `ReversesFactId` | `ReversesFactId` | `bigint` | NULL | FK | Reverses fact id. (FK -> `PrFinishedGoodFact.Id`) |
| `SourceId` | `SourceId` | `bigint` | NOT NULL | FK, Def=`0` | Source id. (FK -> `PrFinishedGoodSource.Id`) |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |
| `TotalValue` | `TotalValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Total value. |

### PrFinishedGoodLotOrigin
- **SQL Table:** `dbo.PrFinishedGoodLotOrigin` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionFinishedGoodLotOrigin` | **Role:** Traceability
- **Primary Key:** `LotId`
- **Foreign Keys:** `(LotId)` -> `IvLot(ID)`, `(OperationId)` -> `PrWorkOrderOperation(UID)`, `(RouteStepId)` -> `PrWorkOrderRouteStep(UID)`, `(WorkOrderId)` -> `PrWorkOrder(UID)`
- **Usage:** Company-wide physical lot origin registry (`dbo.PrFinishedGoodLotOrigin`) preserving WO/lot lineage across FG receipts and reversals.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `LotId` | `LotId` | `int` | NOT NULL | PK, FK, Def=`0` | Lot id. (FK -> `IvLot.ID`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `OperationId` | `OperationId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. (FK -> `PrWorkOrderOperation.UID`) |
| `OriginatingBranch` | `OriginatingBranch` | `nvarchar(5)` | NOT NULL | - | Originating branch. |
| `PhysicalLotNo` | `PhysicalLotNo` | `nvarchar(50)` | NOT NULL | - | Physical lot number. |
| `RouteStepId` | `RouteStepId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrderRouteStep.Uid`. (FK -> `PrWorkOrderRouteStep.UID`) |
| `WorkOrderId` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |

### PrFinishedGoodPriceSnapshot
- **SQL Table:** `dbo.PrFinishedGoodPriceSnapshot` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionFinishedGoodPriceSnapshot` | **Role:** Audit / Costing
- **Primary Key:** `Id`
- **Foreign Keys:** `(DestinationBalanceId)` -> `IvBalLoc(ID)`, `(StockPostingId)` -> `StockPosting(Id)`
- **Usage:** Immutable price/cost snapshot captured at Finished Good Receipt posting (`dbo.PrFinishedGoodPriceSnapshot`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `DestinationBalanceId` | `DestinationBalanceId` | `int` | NOT NULL | FK, Def=`0` | Destination balance id. (FK -> `IvBalLoc.ID`) |
| `PostedUnitPrice` | `PostedUnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Posted unit unit price. |
| `PreviousCost` | `PreviousCost` | `decimal(18,4)` | NULL | - | Previous cost. |
| `PreviousPriceEvidence` | `PreviousPriceEvidence` | `nvarchar(200)` | NULL | - | Previous unit price evidence. |
| `PreviousUnitPrice` | `PreviousUnitPrice` | `decimal(18,4)` | NULL | - | Previous unit unit price. |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |

### PrFinishedGoodReceipt
- **SQL Table:** `dbo.PrFinishedGoodReceipt` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionFinishedGoodReceipt` | **Role:** Transaction Header
- **Primary Key:** `BatchId`
- **Foreign Keys:** `(BatchId)` -> `IvTrxBatch(ID)`, `(CorrectedBatchId)` -> `PrFinishedGoodReceipt(BatchId)`, `(PostingId)` -> `StockPosting(Id)`, `(ReversalPostingId)` -> `StockPosting(Id)`, `(WorkOrderId)` -> `PrWorkOrder(UID)`
- **Usage:** Finished Good Receipt document header (`dbo.PrFinishedGoodReceipt`) converting WIP/output into Inventory FG (`FG` batch in `IvTrxBatch`). Managed exclusively through the FG service.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `BatchId` | `BatchId` | `int` | NOT NULL | PK, FK, Def=`0` | Batch id. (FK -> `IvTrxBatch.ID`) |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CorrectedBatchId` | `CorrectedBatchId` | `int` | NULL | FK | Corrected batch id. (FK -> `PrFinishedGoodReceipt.BatchId`) |
| `DeleteReason` | `DeleteReason` | `nvarchar(250)` | NULL | - | Mandatory reason recorded when archiving/soft-deleting the record. |
| `DeletedAtUtc` | `DeletedAtUtc` | `datetime2` | NULL | - | Soft-delete archive UTC timestamp (`NULL` = active operational record). |
| `DeletedBy` | `DeletedBy` | `nvarchar(10)` | NULL | - | User ID that performed the soft-delete archive. |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`0` | Revision number of the source document. |
| `PostingId` | `PostingId` | `bigint` | NULL | FK | Posting id. (FK -> `StockPosting.Id`) |
| `ReversalPostingId` | `ReversalPostingId` | `bigint` | NULL | FK | Reversal posting id. (FK -> `StockPosting.Id`) |
| `ReversalReason` | `ReversalReason` | `nvarchar(500)` | NULL | - | Reversal reason. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `WorkOrderId` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |

### PrFinishedGoodSource
- **SQL Table:** `dbo.PrFinishedGoodSource` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionFinishedGoodSource` | **Role:** Transaction Line
- **Primary Key:** `Id`
- **Foreign Keys:** `(BatchId)` -> `PrFinishedGoodReceipt(BatchId)`, `(DetailId)` -> `IvTrxBatchDetail(ID)`, `(ProductionBalLotId)` -> `PrProductionBalLot(UID)`
- **Usage:** Source `ProductionBalLot` / WIP lines selected for a `ProductionFinishedGoodReceipt`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BaseUom` | `BaseUom` | `nvarchar(10)` | NOT NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `BatchId` | `BatchId` | `int` | NOT NULL | FK, Def=`0` | Batch id. (FK -> `PrFinishedGoodReceipt.BatchId`) |
| `DestinationFactor` | `DestinationFactor` | `decimal(18,8)` | NOT NULL | Def=`0` | Destination factor. |
| `DestinationUom` | `DestinationUom` | `nvarchar(10)` | NOT NULL | - | Destination unit of measure. |
| `DetailId` | `DetailId` | `int` | NOT NULL | FK, Def=`0` | Detail id. (FK -> `IvTrxBatchDetail.ID`) |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`1` | Revision number of the source document. |
| `ProductionBalLotId` | `ProductionBalLotId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to production WIP/material balance lot (`PrProductionBalLot.Uid`). (FK -> `PrProductionBalLot.UID`) |
| `RequestedQty` | `RequestedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Requested quantity. |
| `SourceFactor` | `SourceFactor` | `decimal(18,8)` | NOT NULL | Def=`0` | Source factor. |
| `SourceUom` | `SourceUom` | `nvarchar(10)` | NOT NULL | - | Source unit of measure. |

### PrMachineScheduleAllocation
- **SQL Table:** `dbo.PrMachineScheduleAllocation` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionMachineScheduleAllocation` | **Role:** Scheduling
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Exact productive machine-working time intervals (`[StartDateTime, EndDateTime)`) reserved by a Work Order operation.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `EndDateTime` | `EndDateTime` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | End date time. |
| `FragmentNo` | `FragmentNo` | `int` | NOT NULL | Def=`1` | Fragment number. |
| `MachineCode` | `MachineCode` | `nvarchar(30)` | NOT NULL | - | Machine code (`PrMachine.Machine_Cd`). |
| `MachineScheduleSegmentID` | `MachineScheduleSegmentId` | `bigint` | NULL | - | Business planning segment this productive fragment belongs to. Nullable so legacy/backfill rows keep working; segment-aware rows always link to a current segment. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ScheduleRevision` | `ScheduleRevision` | `int` | NOT NULL | Def=`0` | Schedule revision. |
| `ScheduleSourceHash` | `ScheduleSourceHash` | `char(64)` | NULL | - | Schedule source cryptographic hash. |
| `StartDateTime` | `StartDateTime` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Start date time. |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PrWorkOrder.Uid`. |
| `WorkOrderMachineID` | `WorkOrderMachineId` | `bigint` | NOT NULL | Def=`0` | Work order machine id. |
| `WorkOrderOperationID` | `WorkOrderOperationId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. |

### PrMachineScheduleAllocationSegment
- **SQL Table:** `dbo.PrMachineScheduleAllocationSegment` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionMachineScheduleAllocationSegment` | **Role:** Scheduling Bridge
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** 1:1 assignment mapping a physical `ProductionMachineScheduleAllocation` to its business `ProductionMachineScheduleSegment`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AllocationID` | `AllocationId` | `bigint` | NOT NULL | Def=`0` | Allocation id. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SegmentID` | `SegmentId` | `bigint` | NOT NULL | Def=`0` | Segment id. |

### PrMachineScheduleReadinessEvidence
- **SQL Table:** `dbo.PrMachineScheduleReadinessEvidence` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionMachineScheduleReadinessEvidence` | **Role:** Scheduling Evidence
- **Primary Key:** `CompanyCode`
- **Foreign Keys:** None
- **Usage:** Durable readiness certificate verifying machine calendars and allocation contracts passed planner preflight.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `CalendarSourceFingerprint` | `CalendarSourceFingerprint` | `char(64)` | NOT NULL | - | Calendar source fingerprint. |
| `ReleaseContractVersion` | `ReleaseContractVersion` | `nvarchar(32)` | NOT NULL | - | Release contract version. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SchemaContractVersion` | `SchemaContractVersion` | `nvarchar(32)` | NOT NULL | - | Schema contract version. |
| `VerifiedAtUtc` | `VerifiedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Verified timestamp (UTC). |
| `VerifiedBy` | `VerifiedBy` | `nvarchar(10)` | NOT NULL | - | Verified user ID. |

### PrMachineScheduleSegment
- **SQL Table:** `dbo.PrMachineScheduleSegment` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionMachineScheduleSegment` | **Role:** Scheduling Line
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Planned production chunk (`dbo.PrMachineScheduleSegment`) under a segment set explaining what chunk is planned and why.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CalendarHorizonEnd` | `CalendarHorizonEnd` | `datetime2` | NULL | - | Date/time of calendar horizon end. |
| `CalendarHorizonStart` | `CalendarHorizonStart` | `datetime2` | NULL | - | Date/time of calendar horizon start. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `MachineCode` | `MachineCode` | `nvarchar(30)` | NOT NULL | - | Machine code (`PrMachine.Machine_Cd`). |
| `MachineScheduleRevision` | `MachineScheduleRevision` | `int` | NOT NULL | Def=`0` | Selected-machine schedule revision this segment belongs to. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OutputUOM` | `OutputUom` | `nvarchar(10)` | NULL | - | Output unit of measure. |
| `PlannedCompletionDateTime` | `PlannedCompletionDateTime` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Planned completion date time. |
| `PlannedCycleCount` | `PlannedCycleCount` | `decimal(18,4)` | NOT NULL | Def=`0` | Planned cycle count. |
| `PlannedCycleSlots` | `PlannedCycleSlots` | `decimal(18,4)` | NOT NULL | Def=`0` | Planned cycle slots. |
| `PlannedOutputQty` | `PlannedOutputQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Planned output quantity. |
| `PlannedStartDateTime` | `PlannedStartDateTime` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Planned start date time. |
| `Reason` | `Reason` | `nvarchar(500)` | NULL | - | Reason. |
| `ReasonCode` | `ReasonCode` | `nvarchar(30)` | NULL | - | Reason code. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ScheduledConversionSeconds` | `ScheduledConversionSeconds` | `decimal(18,4)` | NOT NULL | Def=`0` | Scheduled conversion seconds. |
| `ScheduledQueueSeconds` | `ScheduledQueueSeconds` | `decimal(18,4)` | NOT NULL | Def=`0` | Scheduled queue seconds. |
| `ScheduledRunMinutes` | `ScheduledRunMinutes` | `decimal(18,4)` | NOT NULL | Def=`0` | Scheduled run minutes. |
| `ScheduledSetupSeconds` | `ScheduledSetupSeconds` | `decimal(18,4)` | NOT NULL | Def=`0` | Scheduled setup seconds. |
| `SegmentKind` | `SegmentKind` | `nvarchar(30)` | NOT NULL | - | ORIGINAL \| MANUAL_SPLIT \| URGENT_INSERT \| RESUME \| HOLD_RESUME \| MAINTENANCE_RESUME \| REMAINING_REPLAN. |
| `SegmentScheduleSourceHash` | `SegmentScheduleSourceHash` | `char(64)` | NULL | - | Segment-scoped calendar/source hash. |
| `SegmentSequence` | `SegmentSequence` | `int` | NOT NULL | Def=`0` | Segment sequence. |
| `SegmentSetID` | `SegmentSetId` | `bigint` | NULL | - | Nullable during the additive migration. Phase C writers will require a current set. |
| `SegmentStatus` | `SegmentStatus` | `nvarchar(20)` | NOT NULL | - | PLANNED \| EXECUTION_LOCKED \| SUPERSEDED. |
| `SourceSegmentID` | `SourceSegmentId` | `bigint` | NULL | - | The segment this positive-remaining replacement was derived from, when known. |
| `SupersededBy` | `SupersededBy` | `nvarchar(10)` | NULL | - | Superseded user ID. |
| `SupersededDate` | `SupersededDate` | `datetime2` | NULL | - | Superseded date. |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PrWorkOrder.Uid`. |
| `WorkOrderMachineID` | `WorkOrderMachineId` | `bigint` | NOT NULL | Def=`0` | Work order machine id. |
| `WorkOrderOperationID` | `WorkOrderOperationId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. |

### PrMachineScheduleSegmentSet
- **SQL Table:** `dbo.PrMachineScheduleSegmentSet` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionMachineScheduleSegmentSet` | **Role:** Scheduling Header
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Versioned business planning segment set for a Work Order machine (tracks replanning history).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CalendarHorizonEnd` | `CalendarHorizonEnd` | `datetime2` | NULL | - | Date/time of calendar horizon end. |
| `CalendarHorizonStart` | `CalendarHorizonStart` | `datetime2` | NULL | - | Date/time of calendar horizon start. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `IsCurrent` | `IsCurrent` | `bit` | NOT NULL | Def=`False` | True (`1`) only for the live/active revision in a revision chain. |
| `MachineCode` | `MachineCode` | `nvarchar(30)` | NOT NULL | - | Machine code (`PrMachine.Machine_Cd`). |
| `MachineScheduleRevision` | `MachineScheduleRevision` | `int` | NOT NULL | Def=`0` | Machine schedule revision. |
| `Mode` | `Mode` | `nvarchar(20)` | NOT NULL | - | Mode. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OutputUOM` | `OutputUom` | `nvarchar(10)` | NULL | - | Output unit of measure. |
| `PlannedQtyBasis` | `PlannedQtyBasis` | `decimal(18,4)` | NOT NULL | Def=`0` | Planned quantity basis. |
| `PlanningState` | `PlanningState` | `nvarchar(30)` | NOT NULL | - | Planning state. |
| `Reason` | `Reason` | `nvarchar(500)` | NULL | - | Reason. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ScheduleSourceHash` | `ScheduleSourceHash` | `char(64)` | NULL | - | Schedule source cryptographic hash. |
| `SupersededBy` | `SupersededBy` | `nvarchar(10)` | NULL | - | Superseded user ID. |
| `SupersededDate` | `SupersededDate` | `datetime2` | NULL | - | Superseded date. |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PrWorkOrder.Uid`. |
| `WorkOrderMachineID` | `WorkOrderMachineId` | `bigint` | NOT NULL | Def=`0` | Work order machine id. |
| `WorkOrderOperationID` | `WorkOrderOperationId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. |

### PrMaterialIssueLine
- **SQL Table:** `dbo.PrMaterialIssueLine` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionMaterialIssueLine` | **Role:** Transaction Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(InventoryBatchDetailID)` -> `IvTrxBatchDetail(ID)`, `(InventoryBatchID)` -> `IvTrxBatch(ID)`, `(PostingLinkID)` -> `PrProductionPostingLink(UID)`, `(WorkOrderID)` -> `PrWorkOrder(UID)`, `(WorkOrderMaterialID)` -> `PrWorkOrderMaterial(UID)`, `(WorkOrderOperationID)` -> `PrWorkOrderOperation(UID)`
- **Usage:** Draft-to-inventory allocation map (`dbo.PrMaterialIssueLine`) linking an Issue to Production draft line to `IvBalLoc` / `IvTrxBatchDetail`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`0` | Inventory document generation captured by this immutable issue mapping. |
| `ExcessIssueReason` | `ExcessIssueReason` | `nvarchar(250)` | NULL | - | Required auditable explanation when this material exceeds its standard BOM quantity. |
| `InventoryBatchDetailID` | `InventoryBatchDetailId` | `int` | NOT NULL | FK, Def=`0` | Inventory batch detail id. (FK -> `IvTrxBatchDetail.ID`) |
| `InventoryBatchID` | `InventoryBatchId` | `int` | NOT NULL | FK, Def=`0` | Inventory batch id. (FK -> `IvTrxBatch.ID`) |
| `InventoryBatchNo` | `InventoryBatchNo` | `int` | NOT NULL | Def=`0` | Inventory batch number. |
| `InventoryTrxLineNo` | `InventoryTrxLineNo` | `smallint` | NOT NULL | Def=`0` | Inventory transaction line number. |
| `IssueQty` | `IssueQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Issue quantity. |
| `PostingLinkID` | `PostingLinkId` | `bigint` | NOT NULL | FK, Def=`0` | Posting link id. (FK -> `PrProductionPostingLink.UID`) |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |
| `WorkOrderMaterialID` | `WorkOrderMaterialId` | `bigint` | NOT NULL | FK, Def=`0` | Work order material id. (FK -> `PrWorkOrderMaterial.UID`) |
| `WorkOrderOperationID` | `WorkOrderOperationId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. (FK -> `PrWorkOrderOperation.UID`) |

### PrMaterialMovement
- **SQL Table:** `dbo.PrMaterialMovement` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionMaterialMovement` | **Role:** Ledger Fact
- **Primary Key:** `UID`
- **Foreign Keys:** `(FromBalLocID)` -> `IvBalLoc(ID)`, `(InventoryBatchDetailID)` -> `IvTrxBatchDetail(ID)`, `(InventoryBatchID)` -> `IvTrxBatch(ID)`, `(LotID)` -> `IvLot(ID)`, `(OriginalMovementID)` -> `PrMaterialMovement(UID)`, `(PostingLinkID)` -> `PrProductionPostingLink(UID)`, `(ProductionBalLotID)` -> `PrProductionBalLot(UID)`, `(ProductionBalLotMovementID)` -> `PrProductionBalLotMovement(UID)`, `(ProductionOutputID)` -> `PrProductionOutput(UID)`, `(ReversesMaterialMovementID)` -> `PrMaterialMovement(UID)`, `(SourceIssueMovementID)` -> `PrMaterialMovement(UID)`, `(WorkOrderID)` -> `PrWorkOrder(UID)`, `(WorkOrderMaterialID)` -> `PrWorkOrderMaterial(UID)`, `(WorkOrderOperationID)` -> `PrWorkOrderOperation(UID)`, `(CompanyCode, BranchCode, StockPostingID)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Immutable production-side material execution fact (`dbo.PrMaterialMovement`) for `ISSUE`, `ISSUE_REVERSAL`, `RETURN`, and `CONSUME`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BaseUOM` | `BaseUom` | `nvarchar(10)` | NOT NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockPosting.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockPosting.CompanyCode`) |
| `ConversionFactorToBase` | `ConversionFactorToBase` | `decimal(18,8)` | NOT NULL | Def=`0` | Conversion factor to base. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `FromBalLocID` | `FromBalLocId` | `int` | NULL | FK | From balance location id. (FK -> `IvBalLoc.ID`) |
| `InventoryBatchDetailID` | `InventoryBatchDetailId` | `int` | NULL | FK | Inventory batch detail id. (FK -> `IvTrxBatchDetail.ID`) |
| `InventoryBatchID` | `InventoryBatchId` | `int` | NULL | FK | Inventory batch id. (FK -> `IvTrxBatch.ID`) |
| `InventoryBatchNo` | `InventoryBatchNo` | `int` | NULL | - | Inventory batch number. |
| `InventoryHistoryID` | `InventoryHistoryId` | `int` | NULL | - | Inventory history id. |
| `InventoryPostingOperationID` | `InventoryPostingOperationId` | `nvarchar(64)` | NULL | - | Inventory posting operation id. |
| `InventoryTrxLineNo` | `InventoryTrxLineNo` | `smallint` | NULL | - | Inventory transaction line number. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `ItemStatus` | `ItemStatus` | `nvarchar(10)` | NOT NULL | - | Physical stock condition status (`IvStatus.IStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NOT NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `LotID` | `LotId` | `int` | NULL | FK | Lot id. (FK -> `IvLot.ID`) |
| `LotNo` | `LotNo` | `nvarchar(50)` | NOT NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `MovementDate` | `MovementDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Movement date. |
| `MovementType` | `MovementType` | `nvarchar(20)` | NOT NULL | - | Movement type. |
| `OriginalMovementID` | `OriginalMovementId` | `bigint` | NULL | FK | Original movement id. (FK -> `PrMaterialMovement.UID`) |
| `PostingLinkID` | `PostingLinkId` | `bigint` | NOT NULL | FK, Def=`0` | Posting link id. (FK -> `PrProductionPostingLink.UID`) |
| `ProductionBalLotID` | `ProductionBalLotId` | `bigint` | NULL | FK | FK/reference to production WIP/material balance lot (`PrProductionBalLot.Uid`). (FK -> `PrProductionBalLot.UID`) |
| `ProductionBalLotMovementID` | `ProductionBalLotMovementId` | `bigint` | NULL | FK | Production balance lot movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `ProductionOutputID` | `ProductionOutputId` | `bigint` | NULL | FK | Production output id. (FK -> `PrProductionOutput.UID`) |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `Reason` | `Reason` | `nvarchar(50)` | NULL | - | Reason. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `ReversesMaterialMovementID` | `ReversesMaterialMovementId` | `bigint` | NULL | FK | Reverses material movement id. (FK -> `PrMaterialMovement.UID`) |
| `SourceIssueMovementID` | `SourceIssueMovementId` | `bigint` | NULL | FK | Source issue movement id. (FK -> `PrMaterialMovement.UID`) |
| `SourceLineId` | `SourceLineId` | `nvarchar(64)` | NULL | - | Source line id. |
| `SplitOrdinal` | `SplitOrdinal` | `int` | NULL | - | 1-based ordinal when a posting line splits across multiple cost layers/slices. |
| `StockPostingID` | `StockPostingId` | `bigint` | NULL | FK | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |
| `TotalCost` | `TotalCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Total accumulated cost value. |
| `UnitCost` | `UnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Unit cost in company base currency. |
| `UOM` | `Uom` | `nvarchar(10)` | NOT NULL | - | Unit of Measure (`MsUOM.UOM`). |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(20)` | NOT NULL | - | Warehouse facility code (`IvWarehouse`). |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |
| `WorkOrderMaterialID` | `WorkOrderMaterialId` | `bigint` | NOT NULL | FK, Def=`0` | Work order material id. (FK -> `PrWorkOrderMaterial.UID`) |
| `WorkOrderOperationID` | `WorkOrderOperationId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. (FK -> `PrWorkOrderOperation.UID`) |

### PrPoolDependency
- **SQL Table:** `dbo.PrPoolDependency` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionPoolDependency` | **Role:** Costing Lineage
- **Primary Key:** `Id`
- **Foreign Keys:** `(ConsumerMovementId)` -> `PrProductionBalLotMovement(UID)`, `(ContributorMovementId)` -> `PrProductionBalLotMovement(UID)`, `(ReversesDependencyId)` -> `PrPoolDependency(Id)`, `(StockPostingId)` -> `StockPosting(Id)`
- **Usage:** Tracks upstream cost-pool dependencies (`dbo.PrPoolDependency`), including zero-FIFO contributors.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `ConsumerMovementId` | `ConsumerMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Consumer movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `ContributorMovementId` | `ContributorMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Contributor movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `ReversesDependencyId` | `ReversesDependencyId` | `bigint` | NULL | FK | Reverses dependency id. (FK -> `PrPoolDependency.Id`) |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |

### PrPoolValuation
- **SQL Table:** `dbo.PrPoolValuation` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionPoolValuation` | **Role:** Costing State
- **Primary Key:** `ProductionBalLotId`
- **Foreign Keys:** `(ProductionBalLotId)` -> `PrProductionBalLot(UID)`
- **Usage:** Tracks cost-pool valuation contamination state (`dbo.PrPoolValuation`) for WIP/production cost pools until qty and value reach zero.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ProductionBalLotId` | `ProductionBalLotId` | `bigint` | NOT NULL | PK, FK, Def=`0` | FK/reference to production WIP/material balance lot (`PrProductionBalLot.Uid`). (FK -> `PrProductionBalLot.UID`) |
| `Generation` | `Generation` | `int` | NOT NULL | Def=`0` | Generation. |
| `Status` | `Status` | `nvarchar(200)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `TrackedBaseQty` | `TrackedBaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Tracked base quantity. |
| `TrackedValue` | `TrackedValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Tracked value. |

### PrProductionBalLot
- **SQL Table:** `dbo.PrProductionBalLot` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionBalLot` | **Role:** Live WIP Balance
- **Primary Key:** `UID`
- **Foreign Keys:** `(OriginalIssueMovementID)` -> `PrMaterialMovement(UID)`, `(ProducingRouteStepID)` -> `PrWorkOrderRouteStep(UID)`, `(WorkOrderID)` -> `PrWorkOrder(UID)`, `(WorkOrderMaterialID)` -> `PrWorkOrderMaterial(UID)`, `(WorkOrderOperationID)` -> `PrWorkOrderOperation(UID)`, `(CompanyCode, BranchCode, ProductionLocationID)` -> `PrProductionLocation(CompanyCode, BranchCode, Id)`
- **Usage:** Live production balance lot (`dbo.PrProductionBalLot`) at `MATERIAL_IN` (issued material) or `WIP` (route/process output) stage. `Qty`/`BaseQty` and `TotalCost` are authoritative.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AverageUnitCost` | `AverageUnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Current moving-weighted-average unit cost. |
| `BalanceStage` | `BalanceStage` | `nvarchar(20)` | NULL | - | V2 dimensions remain nullable while legacy rows are in service. |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BaseUOM` | `BaseUom` | `nvarchar(10)` | NOT NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `PrProductionLocation.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PrProductionLocation.CompanyCode`) |
| `ContributionKey` | `ContributionKey` | `uniqueidentifier` | NULL | - | Contribution key. |
| `ConversionFactorToBase` | `ConversionFactorToBase` | `decimal(18,8)` | NOT NULL | Def=`0` | Conversion factor to base. |
| `Description` | `Description` | `nvarchar(200)` | NULL | - | Description. |
| `FirstReceiptEffectiveAt` | `FirstReceiptEffectiveAt` | `datetime2(7)` | NULL | - | First receipt effective timestamp. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `Kind` | `Kind` | `nvarchar(20)` | NOT NULL | - | Kind. |
| `LastMovementDate` | `LastMovementDate` | `datetime2` | NULL | - | Last movement date. |
| `LastStockEventEffectiveAt` | `LastStockEventEffectiveAt` | `datetime2(7)` | NULL | - | Last stock event effective timestamp. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NOT NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `LotIdentityKind` | `LotIdentityKind` | `nvarchar(20)` | NULL | - | Lot identity kind. |
| `LotNo` | `LotNo` | `nvarchar(50)` | NOT NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `OriginType` | `OriginType` | `nvarchar(20)` | NULL | - | Origin type. |
| `OriginalIssueMovementID` | `OriginalIssueMovementId` | `bigint` | NULL | FK | Original issue movement id. (FK -> `PrMaterialMovement.UID`) |
| `OutputType` | `OutputType` | `nvarchar(20)` | NULL | - | Output type. |
| `PhysicalLotNo` | `PhysicalLotNo` | `nvarchar(50)` | NULL | - | Physical lot number. |
| `PoolCode` | `PoolCode` | `nvarchar(64)` | NULL | - | Pool code. |
| `ProcessCode` | `ProcessCode` | `nvarchar(30)` | NULL | - | Manufacturing process code (`PrProcess.Process_Cd`). |
| `ProducingRouteStepID` | `ProducingRouteStepId` | `bigint` | NULL | FK | Producing route step id. (FK -> `PrWorkOrderRouteStep.UID`) |
| `ProductionLocationID` | `ProductionLocationId` | `bigint` | NULL | FK | Production location id. (FK -> `PrProductionLocation.Id`) |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SourceIvBalLocID` | `SourceIvBalLocId` | `int` | NULL | - | Source iv balance location id. |
| `StockStatusCode` | `StockStatusCode` | `nvarchar(20)` | NULL | - | Stock status code. |
| `TotalCost` | `TotalCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Total accumulated cost value. |
| `UOM` | `Uom` | `nvarchar(10)` | NOT NULL | - | Unit of Measure (`MsUOM.UOM`). |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(20)` | NOT NULL | - | Warehouse facility code (`IvWarehouse`). |
| `WorkCentreCode` | `WorkCentreCode` | `nvarchar(20)` | NULL | - | Work Centre code (`PrWorkCentre.Work_Centre`). |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |
| `WorkOrderMaterialID` | `WorkOrderMaterialId` | `bigint` | NULL | FK | Work order material id. (FK -> `PrWorkOrderMaterial.UID`) |
| `WorkOrderNo` | `WorkOrderNo` | `nvarchar(30)` | NOT NULL | - | Production Work Order document number (`PrWorkOrder.WorkOrderNo`). |
| `WorkOrderOperationID` | `WorkOrderOperationId` | `bigint` | NULL | FK | FK/reference to `PrWorkOrderOperation.Uid`. (FK -> `PrWorkOrderOperation.UID`) |

### PrProductionBalLotMovement
- **SQL Table:** `dbo.PrProductionBalLotMovement` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionBalLotMovement` | **Role:** Ledger Fact
- **Primary Key:** `UID`
- **Foreign Keys:** `(OriginalMovementID)` -> `PrProductionBalLotMovement(UID)`, `(PostingLinkID)` -> `PrProductionPostingLink(UID)`, `(ProductionBalLotID)` -> `PrProductionBalLot(UID)`, `(ProductionOutputID)` -> `PrProductionOutput(UID)`, `(CompanyCode, BranchCode, StockPostingID)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Immutable audit movement ledger (`dbo.PrProductionBalLotMovement`) recording every debit/credit to a `ProductionBalLot`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BalanceStage` | `BalanceStage` | `nvarchar(20)` | NULL | - | Balance stage. |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BaseUOM` | `BaseUom` | `nvarchar(10)` | NOT NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | FK | Branch / site identifier within the company. (FK -> `StockPosting.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockPosting.CompanyCode`) |
| `ConversionFactorToBase` | `ConversionFactorToBase` | `decimal(18,8)` | NULL | - | Conversion factor to base. |
| `CostBasisVersion` | `CostBasisVersion` | `int` | NULL | - | Cost basis version. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DocumentNo` | `DocumentNo` | `nvarchar(30)` | NOT NULL | - | Document number. |
| `DocumentType` | `DocumentType` | `nvarchar(30)` | NOT NULL | - | Document type. |
| `InventoryHistoryId` | `InventoryHistoryId` | `int` | NULL | - | Inventory history id. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `ItemDescription` | `ItemDescription` | `nvarchar(200)` | NULL | - | Item description. |
| `LedgerEpochID` | `LedgerEpochId` | `bigint` | NULL | - | FK/reference to the active `StockLedgerEpoch`. |
| `LedgerVersion` | `LedgerVersion` | `tinyint` | NULL | - | Nullable V2 journal and frozen-snapshot fields preserve V1 compatibility. |
| `LotIdentity` | `LotIdentity` | `nvarchar(64)` | NULL | - | Lot identity. |
| `MovementDate` | `MovementDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Movement date. |
| `MovementGroupId` | `MovementGroupId` | `uniqueidentifier` | NULL | - | Movement group id. |
| `MovementType` | `MovementType` | `nvarchar(32)` | NOT NULL | - | Movement type. |
| `OriginalMovementID` | `OriginalMovementId` | `bigint` | NULL | FK | Original movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `PhysicalLotNo` | `PhysicalLotNo` | `nvarchar(50)` | NULL | - | Physical lot number. |
| `PostingLineNo` | `PostingLineNo` | `int` | NULL | - | 1-based line number within a `StockPosting`. |
| `PostingLinkID` | `PostingLinkId` | `bigint` | NOT NULL | FK, Def=`0` | Posting link id. (FK -> `PrProductionPostingLink.UID`) |
| `ProcessCode` | `ProcessCode` | `nvarchar(30)` | NULL | - | Manufacturing process code (`PrProcess.Process_Cd`). |
| `ProductionBalLotID` | `ProductionBalLotId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to production WIP/material balance lot (`PrProductionBalLot.Uid`). (FK -> `PrProductionBalLot.UID`) |
| `ProductionLocationCode` | `ProductionLocationCode` | `nvarchar(20)` | NULL | - | Production location code. |
| `ProductionLocationID` | `ProductionLocationId` | `bigint` | NULL | - | Production location id. |
| `ProductionOutputID` | `ProductionOutputId` | `bigint` | NULL | FK | Production output id. (FK -> `PrProductionOutput.UID`) |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `RouteStepID` | `RouteStepId` | `bigint` | NULL | - | FK/reference to `PrWorkOrderRouteStep.Uid`. |
| `SourceLineId` | `SourceLineId` | `nvarchar(64)` | NULL | - | Source line id. |
| `SplitOrdinal` | `SplitOrdinal` | `int` | NULL | - | 1-based ordinal when a posting line splits across multiple cost layers/slices. |
| `StockPostingID` | `StockPostingId` | `bigint` | NULL | FK | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |
| `StockStatusCode` | `StockStatusCode` | `nvarchar(20)` | NULL | - | Stock status code. |
| `TotalCost` | `TotalCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Total accumulated cost value. |
| `UnitCost` | `UnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Unit cost in company base currency. |
| `UOM` | `Uom` | `nvarchar(10)` | NOT NULL | - | Unit of Measure (`MsUOM.UOM`). |
| `ValuationStatus` | `ValuationStatus` | `nvarchar(20)` | NULL | - | Valuation status. |
| `WorkCentreCode` | `WorkCentreCode` | `nvarchar(20)` | NULL | - | Work Centre code (`PrWorkCentre.Work_Centre`). |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PrWorkOrder.Uid`. |
| `WorkOrderMaterialID` | `WorkOrderMaterialId` | `bigint` | NULL | - | Work order material id. |
| `WorkOrderNo` | `WorkOrderNo` | `nvarchar(30)` | NULL | - | Production Work Order document number (`PrWorkOrder.WorkOrderNo`). |
| `WorkOrderOperationID` | `WorkOrderOperationId` | `bigint` | NULL | - | FK/reference to `PrWorkOrderOperation.Uid`. |

### PrProductionConversionCostFact
- **SQL Table:** `dbo.PrProductionConversionCostFact` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionConversionCostFact` | **Role:** Ledger Fact
- **Primary Key:** `Id`
- **Foreign Keys:** `(ProductionMovementID)` -> `PrProductionBalLotMovement(UID)`, `(ProductionOutputID)` -> `PrProductionOutput(UID)`, `(ReversesFactID)` -> `PrProductionConversionCostFact(Id)`, `(RouteStepID)` -> `PrWorkOrderRouteStep(UID)`, `(WorkOrderID)` -> `PrWorkOrder(UID)`, `(WorkOrderLabourID)` -> `PrWorkOrderLabour(UID)`, `(WorkOrderMachineID)` -> `PrWorkOrderMachine(UID)`, `(WorkOrderOperationID)` -> `PrWorkOrderOperation(UID)`, `(CompanyCode, BranchCode, StockPostingID)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Immutable absorbed conversion-cost (machine/labour/overhead) fact (`dbo.PrProductionConversionCostFact`) attached to a posted `ProductionOutput`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BasisQty` | `BasisQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Basis quantity. |
| `BasisUom` | `BasisUom` | `nvarchar(10)` | NOT NULL | - | Basis unit of measure. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockPosting.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockPosting.CompanyCode`) |
| `CostAmount` | `CostAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Positive monetary cost magnitude in company base currency (sign comes from `Direction`). |
| `CostType` | `CostType` | `nvarchar(20)` | NOT NULL | - | Cost type. |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NOT NULL | - | User ID that created the record. |
| `ProductionMovementID` | `ProductionMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Production movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `ProductionOutputID` | `ProductionOutputId` | `bigint` | NOT NULL | FK, Def=`0` | Production output id. (FK -> `PrProductionOutput.UID`) |
| `RatePerOutputUnit` | `RatePerOutputUnit` | `decimal(19,6)` | NOT NULL | Def=`0` | Rate per output unit. |
| `ReversesFactID` | `ReversesFactId` | `bigint` | NULL | FK | Reverses fact id. (FK -> `PrProductionConversionCostFact.Id`) |
| `RouteStepID` | `RouteStepId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrderRouteStep.Uid`. (FK -> `PrWorkOrderRouteStep.UID`) |
| `SourceLineKey` | `SourceLineKey` | `nvarchar(80)` | NOT NULL | - | Source line key. |
| `StockPostingID` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |
| `WorkOrderLabourID` | `WorkOrderLabourId` | `bigint` | NULL | FK | Work order labour id. (FK -> `PrWorkOrderLabour.UID`) |
| `WorkOrderMachineID` | `WorkOrderMachineId` | `bigint` | NULL | FK | Work order machine id. (FK -> `PrWorkOrderMachine.UID`) |
| `WorkOrderOperationID` | `WorkOrderOperationId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. (FK -> `PrWorkOrderOperation.UID`) |

### PrProductionLocation
- **SQL Table:** `dbo.PrProductionLocation` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionLocation` | **Role:** Master
- **Primary Key:** `Id`
- **Foreign Keys:** None
- **Usage:** Production shop-floor location / staging zone master (`dbo.PrProductionLocation`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `Code` | `Code` | `nvarchar(20)` | NOT NULL | - | Code. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `Description` | `Description` | `nvarchar(200)` | NOT NULL | - | Description. |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`False` | Active status flag (`1` = active, `0` = inactive). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `WorkCentreCode` | `WorkCentreCode` | `nvarchar(20)` | NULL | - | Work Centre code (`PrWorkCentre.Work_Centre`). |

### PrProductionMovementAllocation
- **SQL Table:** `dbo.PrProductionMovementAllocation` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionMovementAllocation` | **Role:** Ledger Bridge
- **Primary Key:** `Id`
- **Foreign Keys:** `(OutboundMovementId)` -> `PrProductionBalLotMovement(UID)`, `(ReceiptMovementId)` -> `PrProductionBalLotMovement(UID)`, `(ReversesAllocationId)` -> `PrProductionMovementAllocation(Id)`, `(CompanyCode, BranchCode, StockPostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Allocates material movements (`ProductionMaterialMovement`) to specific `ProductionBalLot` / `ProductionOutput` consumption records.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockPosting.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockPosting.CompanyCode`) |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `OutboundMovementId` | `OutboundMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Outbound movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `ReceiptMovementId` | `ReceiptMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Receipt movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `ReversesAllocationId` | `ReversesAllocationId` | `bigint` | NULL | FK | Reverses allocation id. (FK -> `PrProductionMovementAllocation.Id`) |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |

### PrProductionOutput
- **SQL Table:** `dbo.PrProductionOutput` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionOutput` | **Role:** Transaction Header
- **Primary Key:** `UID`
- **Foreign Keys:** `(PostingId)` -> `StockPosting(Id)`, `(ReversalPostingId)` -> `StockPosting(Id)`, `(RouteStepID)` -> `PrWorkOrderRouteStep(UID)`, `(WorkOrderID)` -> `PrWorkOrder(UID)`, `(WorkOrderOperationID)` -> `PrWorkOrderOperation(UID)`
- **Usage:** Daily Production / WIP output document (`dbo.PrProductionOutput`, `NEW -> POSTED -> NEW`), recording good qty, non-good/reject qty, machine/operator, and WIP lot creation.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `ActualMachineCode` | `ActualMachineCode` | `nvarchar(30)` | NULL | - | Actual machine code. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreateRequestFingerprint` | `CreateRequestFingerprint` | `varchar(64)` | NOT NULL | - | Create request fingerprint. |
| `CreateRequestId` | `CreateRequestId` | `nvarchar(64)` | NOT NULL | - | Create request id. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DeleteReason` | `DeleteReason` | `nvarchar(250)` | NULL | - | Mandatory reason recorded when archiving/soft-deleting the record. |
| `DeletedAtUtc` | `DeletedAtUtc` | `datetime2` | NULL | - | Soft-delete archive UTC timestamp (`NULL` = active operational record). |
| `DeletedBy` | `DeletedBy` | `nvarchar(10)` | NULL | - | User ID that performed the soft-delete archive. |
| `DocumentNo` | `DocumentNo` | `nvarchar(30)` | NOT NULL | - | Document number. |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`1` | Revision number of the source document. |
| `GoodQty` | `GoodQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Good quantity. |
| `HoldQty` | `HoldQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Hold quantity. |
| `MachineScheduleSegmentID` | `MachineScheduleSegmentId` | `bigint` | NULL | - | Optional planning-segment trace. Never a prerequisite for creating, posting, or rolling back Daily Production; ambiguous or missing links stay null. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OperatorCode` | `OperatorCode` | `nvarchar(30)` | NULL | - | Operator code (`PrOperator.Operator_Cd`). |
| `OutputItemCode` | `OutputItemCode` | `nvarchar(30)` | NOT NULL | - | Output item code. |
| `OutputLotNo` | `OutputLotNo` | `nvarchar(50)` | NOT NULL | - | Output lot number. |
| `OutputType` | `OutputType` | `nvarchar(20)` | NULL | - | Output type. |
| `OutputUOM` | `OutputUom` | `nvarchar(10)` | NOT NULL | - | Output unit of measure. |
| `PlannedMachineCode` | `PlannedMachineCode` | `nvarchar(30)` | NULL | - | Planned machine code. |
| `PostedBy` | `PostedBy` | `nvarchar(10)` | NULL | - | User ID that posted the transaction. |
| `PostedDate` | `PostedDate` | `datetime2` | NULL | - | Timestamp when the transaction batch/document was posted. |
| `PostingId` | `PostingId` | `bigint` | NULL | FK | Posting id. (FK -> `StockPosting.Id`) |
| `ProductionDate` | `ProductionDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Production date. |
| `RejectQty` | `RejectQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Reject quantity. |
| `ReversalPostingId` | `ReversalPostingId` | `bigint` | NULL | FK | Reversal posting id. (FK -> `StockPosting.Id`) |
| `ReversalReason` | `ReversalReason` | `nvarchar(500)` | NULL | - | Reversal reason. |
| `ReversedBy` | `ReversedBy` | `nvarchar(10)` | NULL | - | Reversed user ID. |
| `ReversedDate` | `ReversedDate` | `datetime2` | NULL | - | Reversed date. |
| `RouteStepID` | `RouteStepId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrderRouteStep.Uid`. (FK -> `PrWorkOrderRouteStep.UID`) |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ScrapQty` | `ScrapQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Scrap quantity. |
| `ShiftCode` | `ShiftCode` | `nvarchar(20)` | NULL | - | Shift code (`PrShift.Shift_Cd`). |
| `SnapshotHash` | `SnapshotHash` | `nvarchar(64)` | NOT NULL | - | Point-in-time snapshot cryptographic hash. |
| `SnapshotRevision` | `SnapshotRevision` | `int` | NOT NULL | Def=`0` | Point-in-time snapshot revision. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `WipConsumptionPolicy` | `WipConsumptionPolicy` | `nvarchar(30)` | NOT NULL | Def=`STRICT` | Consumption source policy fixed when this draft is created; legacy rows default to STRICT. |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |
| `WorkOrderOperationID` | `WorkOrderOperationId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. (FK -> `PrWorkOrderOperation.UID`) |

### PrProductionOutputMaterial
- **SQL Table:** `dbo.PrProductionOutputMaterial` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionOutputMaterial` | **Role:** Transaction Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(WorkOrderMaterialID)` -> `PrWorkOrderMaterial(UID)`, `(ProductionOutputID, CompanyCode, BranchCode)` -> `PrProductionOutput(UID, CompanyCode, BranchCode)`
- **Usage:** Per-document Daily Production material consumption & variance fact (`dbo.PrProductionOutputMaterial`: standard qty, actual consumed qty, signed variance, reason code).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BaseUOM` | `BaseUom` | `nvarchar(10)` | NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `PrProductionOutput.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PrProductionOutput.CompanyCode`) |
| `ComponentCode` | `ComponentCode` | `nvarchar(30)` | NOT NULL | - | Component code. |
| `ConsumeQty` | `ConsumeQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Consume quantity. |
| `ConversionFactorToBase` | `ConversionFactorToBase` | `decimal(18,8)` | NOT NULL | Def=`1` | Conversion factor to base. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`1` | Revision number of the source document. |
| `HandoffFromOperationID` | `HandoffFromOperationId` | `bigint` | NULL | - | Handoff from operation id. |
| `IsHandoff` | `IsHandoff` | `bit` | NOT NULL | Def=`False` | Flag indicating whether handoff. |
| `IssueMethod` | `IssueMethod` | `nvarchar(20)` | NOT NULL | - | Issue method. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `ProductionOutputID` | `ProductionOutputId` | `bigint` | NOT NULL | FK, Def=`0` | Production output id. (FK -> `PrProductionOutput.UID`) |
| `RequiredUOM` | `RequiredUom` | `nvarchar(10)` | NOT NULL | - | Required unit of measure. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `StandardQty` | `StandardQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard quantity. |
| `SupplySource` | `SupplySource` | `nvarchar(40)` | NOT NULL | - | Supply source. |
| `TolerancePercent` | `TolerancePercent` | `decimal(18,4)` | NOT NULL | Def=`0` | Tolerance percentage. |
| `VarianceQty` | `VarianceQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Variance quantity. |
| `VarianceReasonCode` | `VarianceReasonCode` | `nvarchar(30)` | NULL | - | Variance reason code. |
| `VarianceReasonText` | `VarianceReasonText` | `nvarchar(250)` | NULL | - | Variance reason text. |
| `WoBomRequiredQty` | `WoBomRequiredQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Wo bom required quantity. |
| `WorkOrderMaterialID` | `WorkOrderMaterialId` | `bigint` | NULL | FK | Work order material id. (FK -> `PrWorkOrderMaterial.UID`) |

### PrProductionPostingLink
- **SQL Table:** `dbo.PrProductionPostingLink` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionPostingLink` | **Role:** Ledger / Idempotency
- **Primary Key:** `UID`
- **Foreign Keys:** `(OriginalPostingLinkID)` -> `PrProductionPostingLink(UID)`, `(WorkOrderID)` -> `PrWorkOrder(UID)`
- **Usage:** Idempotency and posting-generation link (`dbo.PrProductionPostingLink`) for Material Issue, WIP, and FG commands (`RequestId`, `ResultCode`, `ProductionQtyThisIssue`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CommandType` | `CommandType` | `nvarchar(40)` | NOT NULL | - | Command type. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CompletedDate` | `CompletedDate` | `datetime2` | NULL | - | Completed date. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`1` | The business document posting generation associated with this command. |
| `InventoryBatchNo` | `InventoryBatchNo` | `int` | NULL | - | Inventory batch number. |
| `OriginalPostingLinkID` | `OriginalPostingLinkId` | `bigint` | NULL | FK | Original posting link id. (FK -> `PrProductionPostingLink.UID`) |
| `PostingOperationID` | `PostingOperationId` | `nvarchar(64)` | NULL | - | Unique GUID correlating all ledger/history rows created by a single post operation. |
| `PostingRequestId` | `PostingRequestId` | `nvarchar(64)` | NOT NULL | - | Posting request id. |
| `ProductionDocumentLineID` | `ProductionDocumentLineId` | `bigint` | NULL | - | Production document line id. |
| `ProductionDocumentNo` | `ProductionDocumentNo` | `nvarchar(40)` | NULL | - | Production document number. |
| `ProductionDocumentType` | `ProductionDocumentType` | `nvarchar(30)` | NULL | - | Production document type. |
| `ProductionQtyThisIssue` | `ProductionQtyThisIssue` | `decimal(18,4)` | NULL | - | Desired production quantity basis for this material-issue document (not actual output). Null for legacy drafts created before Desired Output became mandatory. |
| `ResultCode` | `ResultCode` | `nvarchar(50)` | NULL | - | Result code. |
| `ResultMessage` | `ResultMessage` | `nvarchar(1000)` | NULL | - | Result message. |
| `SnapshotHash` | `SnapshotHash` | `nvarchar(64)` | NULL | - | Point-in-time snapshot cryptographic hash. |
| `SnapshotRevision` | `SnapshotRevision` | `int` | NULL | - | Point-in-time snapshot revision. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |

### PrProductionStockAdjustment
- **SQL Table:** `dbo.PrProductionStockAdjustment` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionStockAdjustment` | **Role:** Transaction Header
- **Primary Key:** `BatchId`
- **Foreign Keys:** `(BatchId)` -> `IvTrxBatch(ID)`, `(CorrectedBatchId)` -> `PrProductionStockAdjustment(BatchId)`, `(PostingId)` -> `StockPosting(Id)`, `(ReversalPostingId)` -> `StockPosting(Id)`, `(WorkOrderId)` -> `PrWorkOrder(UID)`
- **Usage:** Production-only physical pool adjustment header (`dbo.PrProductionStockAdjustment`, `PADJ` batch) correcting `ProductionBalLot` pools on one Work Order.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `BatchId` | `BatchId` | `int` | NOT NULL | PK, FK, Def=`0` | Batch id. (FK -> `IvTrxBatch.ID`) |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CorrectedBatchId` | `CorrectedBatchId` | `int` | NULL | FK | Corrected batch id. (FK -> `PrProductionStockAdjustment.BatchId`) |
| `DeleteReason` | `DeleteReason` | `nvarchar(250)` | NULL | - | Mandatory reason recorded when archiving/soft-deleting the record. |
| `DeletedAtUtc` | `DeletedAtUtc` | `datetime2(7)` | NULL | - | Soft-delete archive UTC timestamp (`NULL` = active operational record). |
| `DeletedBy` | `DeletedBy` | `nvarchar(10)` | NULL | - | User ID that performed the soft-delete archive. |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`0` | Revision number of the source document. |
| `PostingId` | `PostingId` | `bigint` | NULL | FK | Posting id. (FK -> `StockPosting.Id`) |
| `ReversalPostingId` | `ReversalPostingId` | `bigint` | NULL | FK | Reversal posting id. (FK -> `StockPosting.Id`) |
| `ReversalReason` | `ReversalReason` | `nvarchar(500)` | NULL | - | Reversal reason. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SnapshotHash` | `SnapshotHash` | `varchar(64)` | NOT NULL | - | Point-in-time snapshot cryptographic hash. |
| `SnapshotRevision` | `SnapshotRevision` | `int` | NOT NULL | Def=`0` | Point-in-time snapshot revision. |
| `WorkOrderId` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |

### PrProductionStockAdjustmentFact
- **SQL Table:** `dbo.PrProductionStockAdjustmentFact` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionStockAdjustmentFact` | **Role:** Ledger Fact
- **Primary Key:** `Id`
- **Foreign Keys:** `(AdjustmentLineId)` -> `PrProductionStockAdjustmentLine(Id)`, `(BatchId)` -> `PrProductionStockAdjustment(BatchId)`, `(OriginalIssueMovementId)` -> `PrMaterialMovement(UID)`, `(ProductionMovementId)` -> `PrProductionBalLotMovement(UID)`, `(ReversesFactId)` -> `PrProductionStockAdjustmentFact(Id)`, `(StandardCostRevisionId)` -> `ItemStandardCostRevision(Id)`, `(StockPostingId)` -> `StockPosting(Id)`
- **Usage:** Immutable resolved cost-authority evidence (`dbo.PrProductionStockAdjustmentFact`) for a `ProductionStockAdjustment`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `AdjustmentLineId` | `AdjustmentLineId` | `bigint` | NOT NULL | FK, Def=`0` | Adjustment line id. (FK -> `PrProductionStockAdjustmentLine.Id`) |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BatchId` | `BatchId` | `int` | NOT NULL | FK, Def=`0` | Batch id. (FK -> `PrProductionStockAdjustment.BatchId`) |
| `CostApprovedAtUtc` | `CostApprovedAtUtc` | `datetime2(7)` | NULL | - | Cost approved timestamp (UTC). |
| `CostApprovedBy` | `CostApprovedBy` | `nvarchar(10)` | NULL | - | Cost approved user ID. |
| `CostBasisCode` | `CostBasisCode` | `nvarchar(40)` | NOT NULL | - | Cost basis code. |
| `CostEvidenceType` | `CostEvidenceType` | `nvarchar(30)` | NULL | - | Cost evidence type. |
| `CostOverrideReason` | `CostOverrideReason` | `nvarchar(250)` | NULL | - | Cost override reason. |
| `OriginalIssueMovementId` | `OriginalIssueMovementId` | `bigint` | NULL | FK | Original issue movement id. (FK -> `PrMaterialMovement.UID`) |
| `ProductionMovementId` | `ProductionMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Production movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `ReversesFactId` | `ReversesFactId` | `bigint` | NULL | FK | Reverses fact id. (FK -> `PrProductionStockAdjustmentFact.Id`) |
| `StandardCostRevisionId` | `StandardCostRevisionId` | `bigint` | NULL | FK | Standard cost revision id. (FK -> `ItemStandardCostRevision.Id`) |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |
| `TotalValue` | `TotalValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Total value. |
| `UnitCost` | `UnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Unit cost in company base currency. |

### PrProductionStockAdjustmentLine
- **SQL Table:** `dbo.PrProductionStockAdjustmentLine` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionStockAdjustmentLine` | **Role:** Transaction Line
- **Primary Key:** `Id`
- **Foreign Keys:** `(BatchId)` -> `PrProductionStockAdjustment(BatchId)`, `(DetailId)` -> `IvTrxBatchDetail(ID)`, `(ProductionBalLotId)` -> `PrProductionBalLot(UID)`
- **Usage:** Line items (`dbo.PrProductionStockAdjustmentLine`) on a `ProductionStockAdjustment`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `AdjustmentQty` | `AdjustmentQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Signed quantity in the frozen Production UOM. BaseQty is always a magnitude. |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BaseUom` | `BaseUom` | `nvarchar(10)` | NOT NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `BatchId` | `BatchId` | `int` | NOT NULL | FK, Def=`0` | Batch id. (FK -> `PrProductionStockAdjustment.BatchId`) |
| `CostApprovedAtUtc` | `CostApprovedAtUtc` | `datetime2(7)` | NULL | - | Cost approved timestamp (UTC). |
| `CostApprovedBy` | `CostApprovedBy` | `nvarchar(10)` | NULL | - | Cost approved user ID. |
| `CostEvidenceType` | `CostEvidenceType` | `nvarchar(30)` | NULL | - | Cost evidence type. |
| `CostOverrideReason` | `CostOverrideReason` | `nvarchar(250)` | NULL | - | Cost override reason. |
| `DetailId` | `DetailId` | `int` | NOT NULL | FK, Def=`0` | Detail id. (FK -> `IvTrxBatchDetail.ID`) |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`1` | Revision number of the source document. |
| `ProductionBalLotId` | `ProductionBalLotId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to production WIP/material balance lot (`PrProductionBalLot.Uid`). (FK -> `PrProductionBalLot.UID`) |
| `ProposedUnitCost` | `ProposedUnitCost` | `decimal(19,6)` | NULL | - | Six-decimal authority for an explicitly approved override only. |
| `SourceFactor` | `SourceFactor` | `decimal(18,8)` | NOT NULL | Def=`0` | Source factor. |
| `SourceUom` | `SourceUom` | `nvarchar(10)` | NOT NULL | - | Source unit of measure. |

### PrProductionStockReturn
- **SQL Table:** `dbo.PrProductionStockReturn` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionStockReturn` | **Role:** Transaction Header
- **Primary Key:** `BatchId`
- **Foreign Keys:** `(BatchId)` -> `IvTrxBatch(ID)`, `(CorrectedBatchId)` -> `PrProductionStockReturn(BatchId)`, `(PostingId)` -> `StockPosting(Id)`, `(ReversalPostingId)` -> `StockPosting(Id)`, `(WorkOrderId)` -> `PrWorkOrder(UID)`
- **Usage:** Production-to-Inventory Stock Return document (`dbo.PrProductionStockReturn`, `PRTN` batch) returning unused issued material from one Work Order.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `BatchId` | `BatchId` | `int` | NOT NULL | PK, FK, Def=`0` | Batch id. (FK -> `IvTrxBatch.ID`) |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CorrectedBatchId` | `CorrectedBatchId` | `int` | NULL | FK | Corrected batch id. (FK -> `PrProductionStockReturn.BatchId`) |
| `DeleteReason` | `DeleteReason` | `nvarchar(250)` | NULL | - | Mandatory reason recorded when archiving/soft-deleting the record. |
| `DeletedAtUtc` | `DeletedAtUtc` | `datetime2(7)` | NULL | - | Soft-delete archive UTC timestamp (`NULL` = active operational record). |
| `DeletedBy` | `DeletedBy` | `nvarchar(10)` | NULL | - | User ID that performed the soft-delete archive. |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`0` | Revision number of the source document. |
| `PostingId` | `PostingId` | `bigint` | NULL | FK | Posting id. (FK -> `StockPosting.Id`) |
| `ReversalPostingId` | `ReversalPostingId` | `bigint` | NULL | FK | Reversal posting id. (FK -> `StockPosting.Id`) |
| `ReversalReason` | `ReversalReason` | `nvarchar(500)` | NULL | - | Reversal reason. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SnapshotHash` | `SnapshotHash` | `varchar(64)` | NOT NULL | - | Point-in-time snapshot cryptographic hash. |
| `SnapshotRevision` | `SnapshotRevision` | `int` | NOT NULL | Def=`0` | Point-in-time snapshot revision. |
| `WorkOrderId` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |

### PrProductionStockReturnFact
- **SQL Table:** `dbo.PrProductionStockReturnFact` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionStockReturnFact` | **Role:** Ledger Fact
- **Primary Key:** `Id`
- **Foreign Keys:** `(BatchId)` -> `PrProductionStockReturn(BatchId)`, `(DestinationBalanceId)` -> `IvBalLoc(ID)`, `(InventoryHistoryId)` -> `IvTrxHistory(ID)`, `(ProductionMaterialMovementId)` -> `PrMaterialMovement(UID)`, `(ProductionMovementId)` -> `PrProductionBalLotMovement(UID)`, `(ReturnLineId)` -> `PrProductionStockReturnLine(Id)`, `(ReversesFactId)` -> `PrProductionStockReturnFact(Id)`, `(SourceIssueMovementId)` -> `PrMaterialMovement(UID)`, `(StockPostingId)` -> `StockPosting(Id)`
- **Usage:** Immutable evidence joining the Production lot-out and Inventory `PRTN`-in legs.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BatchId` | `BatchId` | `int` | NOT NULL | FK, Def=`0` | Batch id. (FK -> `PrProductionStockReturn.BatchId`) |
| `DestinationBalanceId` | `DestinationBalanceId` | `int` | NOT NULL | FK, Def=`0` | Destination balance id. (FK -> `IvBalLoc.ID`) |
| `InventoryHistoryId` | `InventoryHistoryId` | `int` | NOT NULL | FK, Def=`0` | Inventory history id. (FK -> `IvTrxHistory.ID`) |
| `ProductionMaterialMovementId` | `ProductionMaterialMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Production material movement id. (FK -> `PrMaterialMovement.UID`) |
| `ProductionMovementId` | `ProductionMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Production movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `ReturnLineId` | `ReturnLineId` | `bigint` | NOT NULL | FK, Def=`0` | Return line id. (FK -> `PrProductionStockReturnLine.Id`) |
| `ReversesFactId` | `ReversesFactId` | `bigint` | NULL | FK | Reverses fact id. (FK -> `PrProductionStockReturnFact.Id`) |
| `SourceIssueMovementId` | `SourceIssueMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Source issue movement id. (FK -> `PrMaterialMovement.UID`) |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |
| `TotalValue` | `TotalValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Total value. |

### PrProductionStockReturnLine
- **SQL Table:** `dbo.PrProductionStockReturnLine` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionStockReturnLine` | **Role:** Transaction Line
- **Primary Key:** `Id`
- **Foreign Keys:** `(BatchId)` -> `PrProductionStockReturn(BatchId)`, `(DetailId)` -> `IvTrxBatchDetail(ID)`, `(ProductionBalLotId)` -> `PrProductionBalLot(UID)`, `(SourceIssueMovementId)` -> `PrMaterialMovement(UID)`
- **Usage:** Line items (`dbo.PrProductionStockReturnLine`) on a `ProductionStockReturn`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BaseUom` | `BaseUom` | `nvarchar(10)` | NOT NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `BatchId` | `BatchId` | `int` | NOT NULL | FK, Def=`0` | Batch id. (FK -> `PrProductionStockReturn.BatchId`) |
| `DetailId` | `DetailId` | `int` | NOT NULL | FK, Def=`0` | Detail id. (FK -> `IvTrxBatchDetail.ID`) |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`1` | Revision number of the source document. |
| `ProductionBalLotId` | `ProductionBalLotId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to production WIP/material balance lot (`PrProductionBalLot.Uid`). (FK -> `PrProductionBalLot.UID`) |
| `RequestedQty` | `RequestedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Requested quantity. |
| `SourceFactor` | `SourceFactor` | `decimal(18,8)` | NOT NULL | Def=`0` | Source factor. |
| `SourceIssueMovementId` | `SourceIssueMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Source issue movement id. (FK -> `PrMaterialMovement.UID`) |
| `SourceUom` | `SourceUom` | `nvarchar(10)` | NOT NULL | - | Source unit of measure. |

### PrProductionStockReturnPriceSnapshot
- **SQL Table:** `dbo.PrProductionStockReturnPriceSnapshot` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionStockReturnPriceSnapshot` | **Role:** Audit / Costing
- **Primary Key:** `Id`
- **Foreign Keys:** `(DestinationBalanceId)` -> `IvBalLoc(ID)`, `(StockPostingId)` -> `StockPosting(Id)`
- **Usage:** Operational unit-price snapshot captured at `ProductionStockReturn` posting.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `DestinationBalanceId` | `DestinationBalanceId` | `int` | NOT NULL | FK, Def=`0` | Destination balance id. (FK -> `IvBalLoc.ID`) |
| `PostedCost` | `PostedCost` | `decimal(18,4)` | NULL | - | Posted cost. |
| `PostedPriceEvidence` | `PostedPriceEvidence` | `nvarchar(200)` | NULL | - | Posted unit price evidence. |
| `PostedUnitPrice` | `PostedUnitPrice` | `decimal(18,4)` | NULL | - | Posted unit unit price. |
| `PreviousCost` | `PreviousCost` | `decimal(18,4)` | NULL | - | Previous cost. |
| `PreviousPriceEvidence` | `PreviousPriceEvidence` | `nvarchar(200)` | NULL | - | Previous unit price evidence. |
| `PreviousUnitPrice` | `PreviousUnitPrice` | `decimal(18,4)` | NULL | - | Previous unit unit price. |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |

### PrProductionWorkOrderTransferFact
- **SQL Table:** `dbo.PrProductionWorkOrderTransferFact` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionWorkOrderTransferFact` | **Role:** Ledger Fact
- **Primary Key:** `ID`
- **Foreign Keys:** `(DestinationProductionBalLotID)` -> `PrProductionBalLot(UID)`, `(ProductionPostingLinkID)` -> `PrProductionPostingLink(UID)`, `(ReversesFactID)` -> `PrProductionWorkOrderTransferFact(ID)`, `(SourceLegMovementID)` -> `PrProductionBalLotMovement(UID)`, `(SourceProductionBalLotID)` -> `PrProductionBalLot(UID)`, `(StockPostingID)` -> `StockPosting(Id)`, `(TargetLegMovementID)` -> `PrProductionBalLotMovement(UID)`, `(TransferID)` -> `PrWorkOrderTransfer(UID)`
- **Usage:** Immutable posting/reversal generation evidence (`dbo.PrProductionWorkOrderTransferFact`) for a `ProductionWorkOrderTransfer`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BaseUom` | `BaseUom` | `nvarchar(10)` | NOT NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `DestinationProductionBalLotID` | `DestinationProductionBalLotId` | `bigint` | NOT NULL | FK, Def=`0` | Destination production balance lot id. (FK -> `PrProductionBalLot.UID`) |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`0` | Revision number of the source document. |
| `MovementGroupID` | `MovementGroupId` | `uniqueidentifier` | NOT NULL | Def=`00000000-0000-0000-0000-000000000000` | Movement group id. |
| `ProductionPostingLinkID` | `ProductionPostingLinkId` | `bigint` | NOT NULL | FK, Def=`0` | Production posting link id. (FK -> `PrProductionPostingLink.UID`) |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `ReversesFactID` | `ReversesFactId` | `bigint` | NULL | FK | Reverses fact id. (FK -> `PrProductionWorkOrderTransferFact.ID`) |
| `SourceBaseAfter` | `SourceBaseAfter` | `decimal(18,4)` | NOT NULL | Def=`0` | Source base after. |
| `SourceBaseBefore` | `SourceBaseBefore` | `decimal(18,4)` | NOT NULL | Def=`0` | Source base before. |
| `SourceGenerationAfter` | `SourceGenerationAfter` | `int` | NULL | - | Source generation after. |
| `SourceGenerationBefore` | `SourceGenerationBefore` | `int` | NULL | - | Source generation before. |
| `SourceLegMovementID` | `SourceLegMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Source leg movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `SourceProductionBalLotID` | `SourceProductionBalLotId` | `bigint` | NOT NULL | FK, Def=`0` | Source production balance lot id. (FK -> `PrProductionBalLot.UID`) |
| `SourceValueAfter` | `SourceValueAfter` | `decimal(19,6)` | NOT NULL | Def=`0` | Source value after. |
| `SourceValueBefore` | `SourceValueBefore` | `decimal(19,6)` | NOT NULL | Def=`0` | Source value before. |
| `StockPostingID` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |
| `TargetBaseAfter` | `TargetBaseAfter` | `decimal(18,4)` | NOT NULL | Def=`0` | Target base after. |
| `TargetBaseBefore` | `TargetBaseBefore` | `decimal(18,4)` | NOT NULL | Def=`0` | Target base before. |
| `TargetGenerationAfter` | `TargetGenerationAfter` | `int` | NULL | - | Target generation after. |
| `TargetGenerationBefore` | `TargetGenerationBefore` | `int` | NULL | - | Target generation before. |
| `TargetLegMovementID` | `TargetLegMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Target leg movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `TargetValueAfter` | `TargetValueAfter` | `decimal(19,6)` | NOT NULL | Def=`0` | Target value after. |
| `TargetValueBefore` | `TargetValueBefore` | `decimal(19,6)` | NOT NULL | Def=`0` | Target value before. |
| `TotalValue` | `TotalValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Total value. |
| `TransferID` | `TransferId` | `bigint` | NOT NULL | FK, Def=`0` | Transfer id. (FK -> `PrWorkOrderTransfer.UID`) |
| `UnitCost` | `UnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Unit cost in company base currency. |

### PrSchDailyProd
- **SQL Table:** `dbo.PrSchDailyProd` | **Entity:** `ErpWeb.Model.Entities.Production.PrSchDailyProd` | **Role:** Legacy Transaction
- **Primary Key:** `ID`
- **Foreign Keys:** None
- **Usage:** Legacy Daily Production completion posting table (`dbo.PrSchDailyProd`). Retained for legacy compatibility/migration.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BatchNo` | `BatchNo` | `int` | NULL | - | Sequential inventory transaction batch number (`IvTrxBatch.BatchNo`). |
| `CompletedDate` | `CompletedDate` | `datetime2` | NULL | - | Completed date. |
| `CompletedTime` | `CompletedTime` | `datetime2` | NULL | - | Completed time. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `EndTime` | `EndTime` | `datetime2` | NULL | - | End time. |
| `FinalProcess` | `FinalProcess` | `bit` | NULL | - | Final process. |
| `GoodQty` | `GoodQty` | `float` | NULL | - | Good quantity. |
| `GoodRejectQty` | `GoodRejectQty` | `float` | NULL | - | Good reject quantity. |
| `GoodScrapQty` | `GoodScrapQty` | `float` | NULL | - | Good scrap quantity. |
| `GoodUom` | `GoodUom` | `nvarchar(5)` | NULL | - | Good unit of measure. |
| `ICode` | `ICode` | `nvarchar(20)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IStatus` | `IStatus` | `nvarchar(10)` | NULL | - | Inventory stock condition status (`IvStatus.IStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`). |
| `LineNo` | `LineNo` | `int` | NULL | - | 1-based line sequence number within the document. |
| `LotCompleted` | `LotCompleted` | `bit` | NULL | - | Lot completed. |
| `LotNo` | `LotNo` | `nvarchar(20)` | NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `MachineCode` | `MachineCode` | `nvarchar(10)` | NULL | - | Machine code (`PrMachine.Machine_Cd`). |
| `NumOperator` | `NumOperator` | `int` | NULL | - | Number operator. |
| `OnHoldQty` | `OnHoldQty` | `float` | NULL | - | On hold quantity. |
| `OnHoldUom` | `OnHoldUom` | `nvarchar(5)` | NULL | - | On hold unit of measure. |
| `Operator` | `Operator` | `nvarchar(20)` | NULL | - | Operator. |
| `PreDate` | `PreDate` | `datetime2` | NULL | - | Pre date. |
| `PreICode` | `PreICode` | `nvarchar(20)` | NULL | - | Pre i code. |
| `PreLotNo` | `PreLotNo` | `nvarchar(20)` | NULL | - | Pre lot number. |
| `PreProcess` | `PreProcess` | `nvarchar(10)` | NULL | - | Pre process. |
| `PreQty` | `PreQty` | `float` | NULL | - | Pre quantity. |
| `PreQtyUOM` | `PreQtyUom` | `nvarchar(5)` | NULL | - | Pre quantity unit of measure. |
| `PreRevNo` | `PreRevNo` | `smallint` | NULL | - | Pre revision/reversal number. |
| `PreScheCode` | `PreScheCode` | `nvarchar(50)` | NULL | - | Pre sche code. |
| `PreTrxType` | `PreTrxType` | `nvarchar(5)` | NULL | - | Pre transaction type. |
| `PreWCenter` | `PreWCenter` | `nvarchar(10)` | NULL | - | Pre w center. |
| `PreWt` | `PreWt` | `float` | NULL | - | Pre weight. |
| `PreWtUOM` | `PreWtUom` | `nvarchar(5)` | NULL | - | Pre weight unit of measure. |
| `ProcessCode` | `ProcessCode` | `nvarchar(10)` | NOT NULL | - | Manufacturing process code (`PrProcess.Process_Cd`). |
| `ProdCode` | `ProdCode` | `nvarchar(20)` | NULL | - | Finished/parent manufactured product item code (`IvStockMaster.ICode`). |
| `ReasonCode` | `ReasonCode` | `nvarchar(10)` | NULL | - | Reason code. |
| `RefNo` | `RefNo` | `nvarchar(20)` | NULL | - | External or cross-document reference number. |
| `RelNo` | `RelNo` | `smallint` | NULL | - | Release/revision number. |
| `Remarks` | `Remarks` | `nvarchar(200)` | NULL | - | Free-text operational/document remarks. |
| `RevNo` | `RevNo` | `smallint` | NULL | - | Revision/reversal number. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ScheCode` | `ScheCode` | `nvarchar(20)` | NULL | - | Sche code. |
| `ScrapStdQty` | `ScrapStdQty` | `float` | NULL | - | Scrap standard quantity. |
| `ScrapStdQtyUOM` | `ScrapStdQtyUom` | `nvarchar(5)` | NULL | - | Scrap standard quantity unit of measure. |
| `ScrapWtQty` | `ScrapWtQty` | `float` | NULL | - | Scrap weight quantity. |
| `ScrapWtQtyUOM` | `ScrapWtQtyUom` | `nvarchar(5)` | NULL | - | Scrap weight quantity unit of measure. |
| `Shift` | `Shift` | `nvarchar(10)` | NULL | - | Shift. |
| `StartTime` | `StartTime` | `datetime2` | NULL | - | Start time. |
| `ToLocation` | `ToLocation` | `nvarchar(10)` | NULL | - | To location. |
| `ToWarehouse` | `ToWarehouse` | `nvarchar(10)` | NULL | - | To warehouse. |
| `TrxType` | `TrxType` | `nvarchar(5)` | NULL | - | Inventory transaction type code (`MR`, `CR`, `GR`, `NG`, `FG`, `PRTN`, `PADJ`, `VR`, `TR`, `IP`, `MI`, `SC`, `ADJ`, `SP`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,8)` | NULL | - | Unit selling or purchase price. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(50)` | NULL | - | User ID that created the record (legacy audit column). |
| `WCCode` | `WcCode` | `nvarchar(20)` | NOT NULL | - | Work centre code. |
| `WCICode` | `WcICode` | `nvarchar(20)` | NULL | - | Work centre i code. |

### PrValuationEvidence
- **SQL Table:** `dbo.PrValuationEvidence` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionValuationEvidence` | **Role:** Costing Evidence
- **Primary Key:** `MovementId`
- **Foreign Keys:** `(InventoryHistoryId)` -> `IvTrxHistory(ID)`, `(MovementId)` -> `PrProductionBalLotMovement(UID)`, `(OriginalMovementId)` -> `PrProductionBalLotMovement(UID)`, `(ProductionBalLotId)` -> `PrProductionBalLot(UID)`
- **Usage:** Immutable production valuation breakdown evidence (`dbo.PrValuationEvidence`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `MovementId` | `MovementId` | `bigint` | NOT NULL | PK, FK, Def=`0` | Movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `Basis` | `Basis` | `nvarchar(200)` | NOT NULL | - | Basis. |
| `ConversionFactor` | `ConversionFactor` | `decimal(18,8)` | NULL | - | Conversion factor. |
| `Currency` | `Currency` | `nvarchar(200)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `Generation` | `Generation` | `int` | NOT NULL | Def=`0` | Generation. |
| `InventoryHistoryId` | `InventoryHistoryId` | `int` | NULL | FK | Inventory history id. (FK -> `IvTrxHistory.ID`) |
| `OriginalMovementId` | `OriginalMovementId` | `bigint` | NULL | FK | Original movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `Price` | `Price` | `decimal(19,6)` | NULL | - | Unit price. |
| `PriceUom` | `PriceUom` | `nvarchar(200)` | NULL | - | Unit price unit of measure. |
| `ProductionBalLotId` | `ProductionBalLotId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to production WIP/material balance lot (`PrProductionBalLot.Uid`). (FK -> `PrProductionBalLot.UID`) |
| `Status` | `Status` | `nvarchar(200)` | NOT NULL | - | Current workflow or lifecycle status code. |

### PrWorkOrder
- **SQL Table:** `dbo.PrWorkOrder` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionWorkOrder` | **Role:** Transaction Header
- **Primary Key:** `UID`
- **Foreign Keys:** `(SourceBomHdrID)` -> `PrBomHdr(UID)`
- **Usage:** V2 Production Work Order header (`dbo.PrWorkOrder`). Snapshots Product Definition/BOM at creation/refresh so master edits never alter historical orders. Tracks `Status`, target qty, start/due dates, and variance.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `ApprovedVarianceQty` | `ApprovedVarianceQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Approved variance quantity. |
| `BomBaseQty` | `BomBaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Bom base quantity. |
| `BomBaseUOM` | `BomBaseUom` | `nvarchar(10)` | NULL | - | Bom base unit of measure. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CancellationReason` | `CancellationReason` | `nvarchar(500)` | NULL | - | Cancellation reason. |
| `CancelledBy` | `CancelledBy` | `nvarchar(10)` | NULL | - | Cancelled user ID. |
| `CancelledDate` | `CancelledDate` | `datetime2` | NULL | - | Cancelled date. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `SnapshotAsOfDate` | `DefinitionEffectiveDate` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Deprecated: legacy as-of date used by format-1/2 snapshots. Physically the `SnapshotAsOfDate` column. Retained for hash-version-1 compatibility; new selection uses `SourceDefinitionCode`. |
| `DefinitionSourceHash` | `DefinitionSourceHash` | `char(64)` | NULL | - | Canonical hash of the Product Definition source payload consumed by the last Refresh. Lets Refresh confirm detect that the definition changed after preview (plan Â§4.2). |
| `DefinitionSourceHashVersion` | `DefinitionSourceHashVersion` | `int` | NULL | - | Canonicalization version for `DefinitionSourceHash`. |
| `GoodQty` | `GoodQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Good quantity. |
| `HoldQty` | `HoldQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Hold quantity. |
| `IsLegacySnapshot` | `IsLegacySnapshot` | `bit` | NOT NULL | Def=`True` | True while this aggregate carries a frozen version-1 snapshot (plan Â§6.7). |
| `LegacySnapshotReason` | `LegacySnapshotReason` | `nvarchar(500)` | NULL | - | Why this aggregate is still a legacy snapshot; cleared by an explicit refresh. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OutputUOM` | `OutputUom` | `nvarchar(10)` | NULL | - | Output unit of measure. |
| `PlannedCompletionDateTime` | `PlannedCompletionDateTime` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Planned completion date time. |
| `PlannedQty` | `PlannedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Planned quantity. |
| `PlannedStartDateTime` | `PlannedStartDateTime` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Planned start date time. |
| `ProductCode` | `ProductCode` | `nvarchar(30)` | NOT NULL | - | Product code. |
| `ProductDescription` | `ProductDescription` | `nvarchar(200)` | NULL | - | Product description. |
| `RejectQty` | `RejectQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Reject quantity. |
| `ReleasedBy` | `ReleasedBy` | `nvarchar(10)` | NULL | - | Released user ID. |
| `ReleasedDate` | `ReleasedDate` | `datetime2` | NULL | - | Released date. |
| `RemainingQty` | `RemainingQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Remaining quantity. |
| `Remark` | `Remark` | `nvarchar(1000)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ScheduleAnchorDateTime` | `ScheduleAnchorDateTime` | `datetime2` | NULL | - | Anchor for forward/backward scheduling. Separate from the planned window so a recalculate can move the window without losing the anchor. |
| `ScheduleCalculationTrace` | `ScheduleCalculationTrace` | `nvarchar(max)` | NULL | - | Diagnostic trail of the last schedule calculation. Not read by business logic. |
| `ScheduleRevision` | `ScheduleRevision` | `int` | NOT NULL | Def=`0` | Placement-only version; schedule moves must not change the frozen production snapshot. |
| `SchedulingDirection` | `SchedulingDirection` | `nvarchar(10)` | NOT NULL | - | Scheduling direction. |
| `ScrapQty` | `ScrapQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Scrap quantity. |
| `SnapshotFormatVersion` | `SnapshotFormatVersion` | `int` | NOT NULL | Def=`1` | `ProductionSnapshotFormatVersions.Legacy` for Phase-1 rows, `ProductionSnapshotFormatVersions.Current` for the full hierarchy snapshot. |
| `SnapshotHash` | `SnapshotHash` | `char(64)` | NOT NULL | - | Point-in-time snapshot cryptographic hash. |
| `SnapshotHashVersion` | `SnapshotHashVersion` | `int` | NOT NULL | Def=`4` | Canonical hash algorithm version; see `ProductionSnapshotHashVersions`. |
| `SnapshotRevision` | `SnapshotRevision` | `int` | NOT NULL | Def=`1` | Point-in-time snapshot revision. |
| `SourceBomHdrID` | `SourceBomHdrId` | `bigint` | NOT NULL | FK, Def=`0` | Source bom header id. (FK -> `PrBomHdr.UID`) |
| `SourceBomVersion` | `SourceBomVersion` | `int` | NOT NULL | Def=`0` | Source bom version. |
| `SourceDefinitionCode` | `SourceDefinitionCode` | `nvarchar(30)` | NOT NULL | - | Logical Product Definition selected for this Work Order (e.g. STANDARD, LINE-B). |
| `SourceDefinitionName` | `SourceDefinitionName` | `nvarchar(100)` | NULL | - | Definition name snapshotted from the source revision at build time. |
| `SourceEffectiveFrom` | `SourceEffectiveFrom` | `datetime2` | NULL | - | â”€â”€ Snapshot provenance and format (plan Â§6.6) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ Deprecated: source revision EffectiveFrom from format-1/2 snapshots. Retained for hash-version-1 compatibility only. |
| `SourceProductDefinitionRevisionID` | `SourceProductDefinitionRevisionId` | `bigint` | NULL | - | Physical `PrBomHdr.UID` of the Product Definition revision this snapshot was built from. Refresh re-resolves the same `SourceDefinitionCode` ACTIVE revision. |
| `SourceReference` | `SourceReference` | `nvarchar(80)` | NULL | - | Source reference. |
| `SourceType` | `SourceType` | `nvarchar(30)` | NOT NULL | - | Source type. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `WorkOrderNo` | `WorkOrderNo` | `nvarchar(30)` | NOT NULL | - | Production Work Order document number (`PrWorkOrder.WorkOrderNo`). |

### PrWorkOrderAudit
- **SQL Table:** `dbo.PrWorkOrderAudit` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionAuditEvent` | **Role:** Audit
- **Primary Key:** `UID`
- **Foreign Keys:** `(WorkOrderID)` -> `PrWorkOrder(UID)`
- **Usage:** Append-only lifecycle/status/readiness audit event log (`dbo.PrWorkOrderAudit`) for a Work Order.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `ActorUserId` | `ActorUserId` | `nvarchar(10)` | NOT NULL | - | Actor user id. |
| `DetailsJson` | `DetailsJson` | `nvarchar(max)` | NULL | - | Details JSON payload. |
| `EventType` | `EventType` | `nvarchar(40)` | NOT NULL | - | Event type. |
| `FromStatus` | `FromStatus` | `nvarchar(20)` | NULL | - | From status. |
| `OccurredDate` | `OccurredDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Occurred date. |
| `Reason` | `Reason` | `nvarchar(500)` | NULL | - | Reason. |
| `SnapshotRevision` | `SnapshotRevision` | `int` | NOT NULL | Def=`0` | Point-in-time snapshot revision. |
| `ToStatus` | `ToStatus` | `nvarchar(20)` | NULL | - | To status. |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |

### PrWorkOrderChange
- **SQL Table:** `dbo.PrWorkOrderChange` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionChangeOrder` | **Role:** Transaction Header
- **Primary Key:** `UID`
- **Foreign Keys:** `(WorkOrderID)` -> `PrWorkOrder(UID)`
- **Usage:** Future-effect-only Work Order Change Order header (`dbo.PrWorkOrderChange`); never rewrites posted execution history.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `ApprovedBy` | `ApprovedBy` | `nvarchar(10)` | NULL | - | Approved user ID. |
| `ApprovedDate` | `ApprovedDate` | `datetime2` | NULL | - | Approved date. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `ChangeOrderNo` | `ChangeOrderNo` | `nvarchar(30)` | NOT NULL | - | Change order number. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `EffectiveDate` | `EffectiveDate` | `datetime2` | NULL | - | Effective date. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `ProposedSnapshotRevision` | `ProposedSnapshotRevision` | `int` | NOT NULL | Def=`0` | Proposed point-in-time snapshot revision. |
| `Reason` | `Reason` | `nvarchar(500)` | NOT NULL | - | Reason. |
| `RequestedBy` | `RequestedBy` | `nvarchar(10)` | NULL | - | Requested user ID. |
| `RequestedDate` | `RequestedDate` | `datetime2` | NULL | - | Requested date. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SourceSnapshotRevision` | `SourceSnapshotRevision` | `int` | NOT NULL | Def=`0` | Source point-in-time snapshot revision. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |

### PrWorkOrderChangeLine
- **SQL Table:** `dbo.PrWorkOrderChangeLine` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionChangeOrderLine` | **Role:** Transaction Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(ChangeOrderID)` -> `PrWorkOrderChange(UID)`
- **Usage:** Field-level before/after change lines (`dbo.PrWorkOrderChangeLine`) under a `ProductionChangeOrder`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AfterValue` | `AfterValue` | `nvarchar(2000)` | NULL | - | After value. |
| `BeforeValue` | `BeforeValue` | `nvarchar(2000)` | NULL | - | Before value. |
| `ChangeOrderID` | `ChangeOrderId` | `bigint` | NOT NULL | FK, Def=`0` | Change order id. (FK -> `PrWorkOrderChange.UID`) |
| `ChangeType` | `ChangeType` | `nvarchar(30)` | NOT NULL | - | Change type. |
| `DetailJson` | `DetailJson` | `nvarchar(max)` | NULL | - | Detail JSON payload. |
| `FieldName` | `FieldName` | `nvarchar(100)` | NULL | - | Field name. |
| `LineNo` | `LineNo` | `int` | NOT NULL | Def=`0` | 1-based line sequence number within the document. |
| `TargetType` | `TargetType` | `nvarchar(30)` | NOT NULL | - | Target type. |
| `TargetUID` | `TargetUid` | `bigint` | NULL | - | Target unique ID. |

### PrWorkOrderDemandAllocation
- **SQL Table:** `dbo.PrWorkOrderDemandAllocation` | **Entity:** `ErpWeb.Model.Entities.Production.PrWorkOrderDemandAllocation` | **Role:** Demand Bridge
- **Primary Key:** `UID`
- **Foreign Keys:** `(DeliveryRequestID)` -> `SaDeliveryRequest(UID)`, `(WorkOrderID)` -> `PrWorkOrder(UID)`
- **Usage:** Relational 1:1 bridge linking a `ProductionWorkOrder` to a Sales `SaDeliveryRequest` (`AllocatedQty`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AllocatedQty` | `AllocatedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Allocated quantity. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `DeliveryRequestID` | `DeliveryRequestId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SaDeliveryRequest.Uid`. (FK -> `SaDeliveryRequest.UID`) |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`False` | Active status flag (`1` = active, `0` = inactive). |
| `ReleaseReason` | `ReleaseReason` | `nvarchar(500)` | NULL | - | Release reason. |
| `ReleasedBy` | `ReleasedBy` | `nvarchar(20)` | NULL | - | Released user ID. |
| `ReleasedDate` | `ReleasedDate` | `datetime2` | NULL | - | Released date. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |

### PrWorkOrderLabour
- **SQL Table:** `dbo.PrWorkOrderLabour` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionWorkOrderLabour` | **Role:** Snapshot Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(MachineID)` -> `PrWorkOrderMachine(UID)`, `(OperationID)` -> `PrWorkOrderOperation(UID)`
- **Usage:** Snapshotted labour standard (`dbo.PrWorkOrderLabour`) owned exclusively by either `MachineId` or `OperationId`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `ContributesToPlan` | `ContributesToPlan` | `bit` | NOT NULL | Def=`True` | True for operation-level labour and for labour linked to the selected machine. Labour on an unselected machine alternative stays for traceability with this false and an amount of zero. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `LabourCode` | `LabourCode` | `nvarchar(20)` | NOT NULL | - | Labour code. |
| `LabourDescription` | `LabourDescription` | `nvarchar(200)` | NULL | - | Labour description. |
| `MachineID` | `MachineId` | `bigint` | NULL | FK | Owning machine option. Mutually exclusive with `OperationId`. (FK -> `PrWorkOrderMachine.UID`) |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OperationID` | `OperationId` | `bigint` | NULL | FK | Owning operation for operation-level labour. Mutually exclusive with `MachineId`. (FK -> `PrWorkOrderOperation.UID`) |
| `PlannedAmount` | `PlannedAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Planned cost amount, derived from the consuming operation's planned output quantity. |
| `PlannedMinutes` | `PlannedMinutes` | `decimal(18,4)` | NULL | - | Informational standard copied only when the source provides it. |
| `PlannedUnits` | `PlannedUnits` | `decimal(18,4)` | NULL | - | Informational standard copied only when the source provides it. Does not participate in the PER_OUTPUT_UNIT equation (plan Â§6.4). |
| `Rate` | `Rate` | `decimal(19,6)` | NOT NULL | Def=`0` | Rate. |
| `RateBasis` | `RateBasis` | `nvarchar(20)` | NOT NULL | - | PER_OUTPUT_UNIT; see `ProductionLabourRateBases`. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SourceLabourID` | `SourceLabourId` | `bigint` | NULL | - | Source `PrBomLabourStandard.UID` or `PrBomLabourRequirement.UID`. |
| `SourceLabourKey` | `SourceLabourKey` | `uniqueidentifier` | NULL | - | Stable source labour key. Drives the filtered uniqueness indexes. |

### PrWorkOrderMachine
- **SQL Table:** `dbo.PrWorkOrderMachine` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionWorkOrderMachine` | **Role:** Snapshot Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(OperationID)` -> `PrWorkOrderOperation(UID)`
- **Usage:** Snapshotted machine option (`dbo.PrWorkOrderMachine`) under an operation; `IsSelected = true` drives scheduling duration and planner allocations.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CalendarHorizonEnd` | `CalendarHorizonEnd` | `datetime2` | NULL | - | Date/time of calendar horizon end. |
| `CalendarHorizonStart` | `CalendarHorizonStart` | `datetime2` | NULL | - | Date/time of calendar horizon start. |
| `CalendarSourceID` | `CalendarSourceId` | `bigint` | NULL | - | â”€â”€ Scheduling provenance â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ Machine calendar identifier, when a machine calendar drove the schedule. |
| `CalendarSourceLastModified` | `CalendarSourceLastModified` | `datetime2` | NULL | - | Date/time of calendar source last modified. |
| `ConversionSeconds` | `ConversionSeconds` | `decimal(18,4)` | NOT NULL | Def=`0` | Conversion seconds. |
| `CostPerOutputUnit` | `CostPerOutputUnit` | `decimal(19,6)` | NOT NULL | Def=`0` | Cost per output unit. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `CycleQuantityMode` | `CycleQuantityMode` | `nvarchar(20)` | NOT NULL | - | Fixed to DISCRETE in this milestone; see `ProductionMachineCycleQuantityModes`. |
| `CycleSeconds` | `CycleSeconds` | `decimal(18,4)` | NOT NULL | Def=`0` | Cycle seconds. |
| `IsDefault` | `IsDefault` | `bit` | NOT NULL | Def=`False` | The source's primary/default designation. |
| `IsSelected` | `IsSelected` | `bit` | NOT NULL | Def=`False` | True for the single option this snapshot schedules. Set from the source default. |
| `MachineCode` | `MachineCode` | `nvarchar(30)` | NOT NULL | - | Machine code (`PrMachine.Machine_Cd`). |
| `MachineDescription` | `MachineDescription` | `nvarchar(200)` | NULL | - | Machine description. |
| `MachineRatePerHour` | `MachineRatePerHour` | `decimal(19,6)` | NOT NULL | Def=`0` | Machine rate per hour. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OperationID` | `OperationId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. (FK -> `PrWorkOrderOperation.UID`) |
| `OutputPerCycle` | `OutputPerCycle` | `decimal(18,4)` | NOT NULL | Def=`0` | Output units produced per cycle. |
| `OutputPerCycleUOM` | `OutputPerCycleUom` | `nvarchar(10)` | NULL | - | UOM that `OutputPerCycle` is expressed in. The current Product Definition contract defines it in the owning operation's output UOM, so this is snapshotted as the operation's `PlannedOutputUOM`. |
| `ParallelMachineCount` | `ParallelMachineCount` | `int` | NOT NULL | Def=`1` | Capacity within this option. Must be &gt;= 1. |
| `PlannedCompletionDateTime` | `PlannedCompletionDateTime` | `datetime2` | NULL | - | Plant-local planned completion (plan Â§6.5). |
| `PlannedCostAmount` | `PlannedCostAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Planned cost amount. |
| `PlannedCycleCount` | `PlannedCycleCount` | `decimal(18,4)` | NOT NULL | Def=`0` | Number of machine cycles needed, derived from required output and output-per-cycle. |
| `PlannedCycleSlots` | `PlannedCycleSlots` | `decimal(18,4)` | NOT NULL | Def=`0` | Calendar slots the planned cycles occupy, after parallel capacity. |
| `PlannedRunMinutes` | `PlannedRunMinutes` | `decimal(18,4)` | NOT NULL | Def=`0` | Run minutes derived from cycles and cycle time. |
| `PlannedStartDateTime` | `PlannedStartDateTime` | `datetime2` | NULL | - | Plant-local planned start (plan Â§6.5). |
| `Priority` | `Priority` | `int` | NOT NULL | Def=`1` | Selection order among alternatives (source `Priority`). |
| `QueueSeconds` | `QueueSeconds` | `decimal(18,4)` | NOT NULL | Def=`0` | Queue seconds. |
| `RequiredMachineOutputQty` | `RequiredMachineOutputQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Machine output required to satisfy the operation's planned output. |
| `RequiredMachineOutputUOM` | `RequiredMachineOutputUom` | `nvarchar(10)` | NULL | - | Required machine output unit of measure. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ScheduleRevision` | `ScheduleRevision` | `int` | NOT NULL | Def=`0` | Per-machine placement version used to identify current productive allocation fragments. |
| `ScheduleSourceHash` | `ScheduleSourceHash` | `char(64)` | NULL | - | Schedule source cryptographic hash. |
| `SetupSeconds` | `SetupSeconds` | `decimal(18,4)` | NOT NULL | Def=`0` | Setup seconds. |
| `SourceMachineKey` | `SourceMachineKey` | `uniqueidentifier` | NULL | - | Stable source machine key. Drives the filtered uniqueness index. |
| `SourceMachineOptionID` | `SourceMachineOptionId` | `bigint` | NULL | - | Source `PrBomMachineOption.UID`. |

### PrWorkOrderMaterial
- **SQL Table:** `dbo.PrWorkOrderMaterial` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionWorkOrderMaterial` | **Role:** Snapshot Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(ProducingRouteStepID)` -> `PrWorkOrderRouteStep(UID)`, `(SourceBomHdrID)` -> `PrBomHdr(UID)`, `(SourceBomLineID)` -> `PrDefBOM(UID)`, `(WorkOrderID)` -> `PrWorkOrder(UID)`, `(WorkOrderOperationID)` -> `PrWorkOrderOperation(UID)`
- **Usage:** Snapshotted material requirement (`dbo.PrWorkOrderMaterial`) under an operation with explicit BOM-to-base UOM chain.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AlternateGroupCode` | `AlternateGroupCode` | `nvarchar(30)` | NULL | - | Frozen `PrDefBOM.AlternateGroupCode` from the source revision. Null on legacy snapshots or when the source line was never grouped. |
| `BaseUOM` | `BaseUom` | `nvarchar(10)` | NULL | - | Inventory base UOM for the component. |
| `BomOutputQty` | `BomOutputQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Bom output quantity. |
| `BomOutputUOM` | `BomOutputUom` | `nvarchar(10)` | NULL | - | Bom output unit of measure. |
| `BomPath` | `BomPath` | `nvarchar(2000)` | NOT NULL | - | Bom path. |
| `ComponentCode` | `ComponentCode` | `nvarchar(30)` | NOT NULL | - | Component code. |
| `ComponentDefinitionCode` | `ComponentDefinitionCode` | `nvarchar(30)` | NULL | - | Frozen `PrDefBOM.ComponentDefinitionCode` when supply is SEPARATE_PRODUCT_DEFINITION. Identifies which child Product Definition produces this component; not a child revision UID. |
| `ComponentDescription` | `ComponentDescription` | `nvarchar(200)` | NULL | - | Component description. |
| `ComponentQtyPerParent` | `ComponentQtyPerParent` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard quantity to produce `BomOutputQty` of the parent. |
| `ConsumedQty` | `ConsumedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Consumed quantity. |
| `ConversionFactorToBase` | `ConversionFactorToBase` | `decimal(18,8)` | NOT NULL | Def=`1` | Base units represented by one required unit. Must be &gt; 0. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `IssueMethod` | `IssueMethod` | `nvarchar(20)` | NOT NULL | - | MANUAL \| BACKFLUSH \| PICK_LIST; see `PrMaterialIssueMethods`. |
| `IssuedQty` | `IssuedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Issued quantity. |
| `LineNo` | `LineNo` | `int` | NOT NULL | Def=`0` | Legacy line number. Superseded by `MaterialSequence`; retained so version-1 rows keep their identity. |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `MaterialSequence` | `MaterialSequence` | `int` | NOT NULL | Def=`0` | Position within the consuming operation. |
| `MfgType` | `MfgType` | `nvarchar(20)` | NOT NULL | - | Manufacturing type. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `ParentProductCode` | `ParentProductCode` | `nvarchar(30)` | NULL | - | Parent product code. |
| `PickedQty` | `PickedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Picked quantity. |
| `ProducingRouteStepID` | `ProducingRouteStepId` | `bigint` | NULL | FK | Unique in-house producer for `PrMaterialSupplySources.InternalRouteWip` material. Required whenever `SupplySource` is INTERNAL_ROUTE_WIP and null otherwise, enforced by a NULL-safe check constraint (plan Â§6.3). (FK -> `PrWorkOrderRouteStep.UID`) |
| `RequiredBaseQty` | `RequiredBaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Inventory posting quantity, expressed in `BaseUom`. |
| `RequiredQty` | `RequiredQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Required quantity. |
| `RequiredUOM` | `RequiredUom` | `nvarchar(10)` | NULL | - | UOM that `RequiredQty` is expressed in. |
| `ReservedQty` | `ReservedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Rebuildable execution projections. They are zero until material execution is implemented and may only be updated from posted source facts. |
| `ReturnedQty` | `ReturnedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Returned quantity. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ScrapPercent` | `ScrapPercent` | `decimal(18,4)` | NOT NULL | Def=`0` | Scrap percentage. |
| `SourceBomHdrID` | `SourceBomHdrId` | `bigint` | NULL | FK | Source bom header id. (FK -> `PrBomHdr.UID`) |
| `SourceBomLineID` | `SourceBomLineId` | `bigint` | NULL | FK | Source material row. Physically the legacy `SourceBomLineID` column. (FK -> `PrDefBOM.UID`) |
| `SourceBomVersion` | `SourceBomVersion` | `int` | NULL | - | Source bom version. |
| `SourceMaterialKey` | `SourceMaterialKey` | `uniqueidentifier` | NULL | - | Source `PrDefBOM.UID` stable key for the filtered uniqueness index. |
| `SourceOperationID` | `SourceOperationId` | `bigint` | NULL | - | Source `PrDefBOM.OperationId`, for provenance. |
| `StandardUOM` | `StandardUom` | `nvarchar(10)` | NULL | - | UOM that `ComponentQtyPerParent` is expressed in. |
| `SupplySource` | `SupplySource` | `nvarchar(40)` | NOT NULL | - | PURCHASED \| INTERNAL_ROUTE_WIP \| SEPARATE_PRODUCT_DEFINITION \| EXTERNAL_SUPPLY; see `PrMaterialSupplySources`. |
| `Tolerance` | `Tolerance` | `decimal(18,4)` | NOT NULL | Def=`0` | Tolerance. |
| `VarianceQty` | `VarianceQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Variance quantity. |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(20)` | NULL | - | Warehouse facility code (`IvWarehouse`). |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |
| `WorkOrderOperationID` | `WorkOrderOperationId` | `bigint` | NULL | FK | Consuming operation. Nullable in SQL only for version-1 legacy rows; every `ProductionSnapshotFormatVersions.Current` material must have one (plan Â§6.6). (FK -> `PrWorkOrderOperation.UID`) |

### PrWorkOrderOperation
- **SQL Table:** `dbo.PrWorkOrderOperation` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionWorkOrderOperation` | **Role:** Snapshot Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(RouteStepID)` -> `PrWorkOrderRouteStep(UID)`, `(WorkOrderID)` -> `PrWorkOrder(UID)`
- **Usage:** Snapshotted process operation (`dbo.PrWorkOrderOperation`) under a route step, carrying planned input/output qty and UOM.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CalendarHorizonEnd` | `CalendarHorizonEnd` | `datetime2` | NULL | - | Date/time of calendar horizon end. |
| `CalendarHorizonStart` | `CalendarHorizonStart` | `datetime2` | NULL | - | Date/time of calendar horizon start. |
| `CalendarSourceID` | `CalendarSourceId` | `bigint` | NULL | - | Identifier of the calendar used. References either `PrMachine` or the plant-default calendar depending on `CalendarSourceType`; not an FK because the target table varies. |
| `CalendarSourceLastModified` | `CalendarSourceLastModified` | `datetime2` | NULL | - | Last-modified stamp of the calendar when it was read, for freshness checks. |
| `CalendarSourceType` | `CalendarSourceType` | `nvarchar(20)` | NULL | - | â”€â”€ Scheduling provenance â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ MACHINE \| PLANT_DEFAULT; see `ProductionCalendarSourceTypes`. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `GoodQty` | `GoodQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Good quantity. |
| `HoldQty` | `HoldQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Hold quantity. |
| `InputQty` | `InputQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Execution projections. May only be updated from posted source facts. |
| `IsFinalOperation` | `IsFinalOperation` | `bit` | NOT NULL | Def=`False` | Flag indicating whether final operation. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OperationCode` | `OperationCode` | `nvarchar(30)` | NOT NULL | - | Operation code. |
| `OperationDescription` | `OperationDescription` | `nvarchar(200)` | NULL | - | Operation description. |
| `OperationLossQty` | `OperationLossQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Operation loss quantity. |
| `OtherCostPerOutputUnit` | `OtherCostPerOutputUnit` | `decimal(19,6)` | NOT NULL | Def=`0` | Other cost per output unit. |
| `PlannedCompletionDateTime` | `PlannedCompletionDateTime` | `datetime2` | NULL | - | Plant-local planned completion (plan Â§6.5). |
| `PlannedInputQty` | `PlannedInputQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Consumption quantity for this step, expressed in `PlannedInputUom`. |
| `PlannedInputUOM` | `PlannedInputUom` | `nvarchar(10)` | NULL | - | Planned input unit of measure. |
| `PlannedOutputQty` | `PlannedOutputQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Production quantity for this step, expressed in `PlannedOutputUom`. |
| `PlannedOutputUOM` | `PlannedOutputUom` | `nvarchar(10)` | NULL | - | Planned output unit of measure. |
| `PlannedQty` | `PlannedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Legacy planned quantity. Retained for version-1 compatibility. |
| `PlannedStartDateTime` | `PlannedStartDateTime` | `datetime2` | NULL | - | Plant-local planned start (plan Â§6.5). |
| `ProcessSequence` | `ProcessSequence` | `int` | NOT NULL | Def=`0` | Position within the route step. Not unique â€” parallel processes are allowed. |
| `ProcessType` | `ProcessType` | `nvarchar(20)` | NOT NULL | - | MACHINE \| AUTOMATED \| MANUAL \| INSPECTION \| WAIT \| PACKING \| SUBCONTRACT. |
| `ProcessedQty` | `ProcessedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Processed quantity. |
| `RejectQty` | `RejectQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Reject quantity. |
| `RemainingQty` | `RemainingQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Remaining quantity. |
| `ReworkQty` | `ReworkQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Rework quantity. |
| `RouteStepID` | `RouteStepId` | `bigint` | NULL | FK | Owning route step. Null only for legacy version-1 rows. (FK -> `PrWorkOrderRouteStep.UID`) |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ScheduleSourceHash` | `ScheduleSourceHash` | `char(64)` | NULL | - | Hash of the schedule inputs used for this row (plan Â§4.2). |
| `ScrapQty` | `ScrapQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Scrap quantity. |
| `SequenceNo` | `SequenceNo` | `int` | NOT NULL | Def=`0` | Legacy flattened sequence. Superseded by `ProcessSequence` within a route step; retained so version-1 rows keep their identity. |
| `SetupLossQty` | `SetupLossQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Setup loss quantity. |
| `SourceOperationID` | `SourceOperationId` | `bigint` | NULL | - | Source `PrBomOperation.UID`. |
| `SourceOperationKey` | `SourceOperationKey` | `uniqueidentifier` | NULL | - | Source `PrBomOperation.OperationKey`. Stable per-revision identity; drives the filtered uniqueness index. Nullable for legacy and manual rows. |
| `StandardDurationMinutes` | `StandardDurationMinutes` | `decimal(18,4)` | NOT NULL | Def=`0` | Cycle duration for duration-based process types. Machine-based steps derive duration from the selected machine option instead; see `CalendarSourceType`. |
| `TransferredQty` | `TransferredQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transferred quantity. |
| `UtilitiesOverheadCostPerOutputUnit` | `UtilitiesOverheadCostPerOutputUnit` | `decimal(19,6)` | NOT NULL | Def=`0` | Utilities overhead cost per output unit. |
| `WorkCentreCode` | `WorkCentreCode` | `nvarchar(20)` | NULL | - | â”€â”€ Retained process identity and standards â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ Legacy work centre reference. Version-2 rows read it from the route step. |
| `WorkCentreDescription` | `WorkCentreDescription` | `nvarchar(100)` | NULL | - | Work centre description. |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NULL | FK | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |

### PrWorkOrderResource
- **SQL Table:** `dbo.PrWorkOrderResource` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionWorkOrderResource` | **Role:** Snapshot (Deprecated)
- **Primary Key:** `UID`
- **Foreign Keys:** `(OperationID)` -> `PrWorkOrderOperation(UID)`
- **Usage:** Legacy generic resource snapshot (`dbo.PrWorkOrderResource`). Replaced by `ProductionWorkOrderMachine` and `ProductionWorkOrderLabour`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `OperationID` | `OperationId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. (FK -> `PrWorkOrderOperation.UID`) |
| `PlannedAmount` | `PlannedAmount` | `decimal(19,4)` | NOT NULL | Def=`0` | Planned amount. |
| `PlannedUnits` | `PlannedUnits` | `decimal(18,4)` | NOT NULL | Def=`0` | Planned units. |
| `QueueMinutes` | `QueueMinutes` | `decimal(18,4)` | NOT NULL | Def=`0` | Queue minutes. |
| `Rate` | `Rate` | `decimal(19,6)` | NOT NULL | Def=`0` | Rate. |
| `ResourceCode` | `ResourceCode` | `nvarchar(30)` | NOT NULL | - | Resource code. |
| `ResourceDescription` | `ResourceDescription` | `nvarchar(200)` | NULL | - | Resource description. |
| `ResourceType` | `ResourceType` | `nvarchar(20)` | NOT NULL | - | Resource type. |
| `RunMinutes` | `RunMinutes` | `decimal(18,4)` | NOT NULL | Def=`0` | Run minutes. |
| `SequenceNo` | `SequenceNo` | `int` | NOT NULL | Def=`0` | Step/operation sequence number. |
| `SetupMinutes` | `SetupMinutes` | `decimal(18,4)` | NOT NULL | Def=`0` | Setup minutes. |

### PrWorkOrderRouteStep
- **SQL Table:** `dbo.PrWorkOrderRouteStep` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionWorkOrderRouteStep` | **Role:** Snapshot Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(WorkOrderID)` -> `PrWorkOrder(UID)`
- **Usage:** Snapshotted route-step occurrence (`dbo.PrWorkOrderRouteStep`) under `ProductionWorkOrder`; owns operations (`StageSequence`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OutputBaseQty` | `OutputBaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | The source route step's declared output quantity basis. |
| `OutputBaseUOM` | `OutputBaseUom` | `nvarchar(10)` | NULL | - | Frozen inventory base UOM of `OutputItemCode` (item StdUom). Set by the snapshot builder from the item master; not authored on PrBomRouteStep. |
| `OutputConversionFactorToBase` | `OutputConversionFactorToBase` | `decimal(18,8)` | NULL | - | Frozen conversion: one `OutputUom` unit equals this many `OutputBaseUom` units. Resolved by the quantity calculator. |
| `OutputItemCode` | `OutputItemCode` | `nvarchar(30)` | NOT NULL | - | Output item code. |
| `OutputItemDescription` | `OutputItemDescription` | `nvarchar(200)` | NULL | - | Output item description. |
| `OutputType` | `OutputType` | `nvarchar(20)` | NULL | - | Frozen `PrBomRouteStep.OutputType`: WIP_STOCKED \| WIP_NONSTOCK \| FINISHED_GOODS. Null only on pre-V3 released snapshots; Daily Production rejects null. |
| `OutputUOM` | `OutputUom` | `nvarchar(10)` | NULL | - | Output unit of measure. |
| `PlannedCompletionDateTime` | `PlannedCompletionDateTime` | `datetime2` | NULL | - | Plant-local (`DateTimeKind.Unspecified`) planned completion (plan Â§6.5). |
| `PlannedQty` | `PlannedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Planned output for this occurrence, in `OutputUom`. |
| `PlannedStartDateTime` | `PlannedStartDateTime` | `datetime2` | NULL | - | Plant-local (`DateTimeKind.Unspecified`) planned start (plan Â§6.5). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SourceRouteStepID` | `SourceRouteStepId` | `bigint` | NULL | - | Source `PrBomRouteStep.UID`. Nullable for legacy and manual work orders. |
| `SourceRouteStepKey` | `SourceRouteStepKey` | `uniqueidentifier` | NULL | - | Source `PrBomRouteStep.RouteStepKey`. The stable per-revision identity used by the filtered uniqueness index and by material producer references. Nullable for legacy rows. |
| `StageSequence` | `StageSequence` | `int` | NOT NULL | Def=`0` | Stage position. Not unique â€” equals another row's value for parallel steps. |
| `WorkCentreCode` | `WorkCentreCode` | `nvarchar(20)` | NOT NULL | - | Work Centre code (`PrWorkCentre.Work_Centre`). |
| `WorkCentreDescription` | `WorkCentreDescription` | `nvarchar(100)` | NULL | - | Work centre description. |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PrWorkOrder.Uid`. (FK -> `PrWorkOrder.UID`) |
| `YieldPercent` | `YieldPercent` | `decimal(9,4)` | NULL | - | Frozen route yield percent. New snapshots stamp 100. Non-100 execution is deferred. |

### PrWorkOrderScheduleHold
- **SQL Table:** `dbo.PrWorkOrderScheduleHold` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionWorkOrderScheduleHold` | **Role:** Scheduling Control
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Active or historical capacity pause/hold against a selected machine operation (`dbo.PrWorkOrderScheduleHold`). Affects planner capacity only.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CancelledBy` | `CancelledBy` | `nvarchar(10)` | NULL | - | Cancelled user ID. |
| `CancelledDate` | `CancelledDate` | `datetime2` | NULL | - | Cancelled date. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `HoldFrom` | `HoldFrom` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Date/time of hold from. |
| `HoldType` | `HoldType` | `nvarchar(30)` | NOT NULL | - | MATERIAL_SHORTAGE \| QUALITY_HOLD \| CUSTOMER_HOLD \| OTHER. |
| `Reason` | `Reason` | `nvarchar(500)` | NULL | - | Reason. |
| `ReleasedBy` | `ReleasedBy` | `nvarchar(10)` | NULL | - | Released user ID. |
| `ReleasedDate` | `ReleasedDate` | `datetime2` | NULL | - | Released date. |
| `ResolutionReason` | `ResolutionReason` | `nvarchar(500)` | NULL | - | Resolution reason. |
| `ResumeNotBefore` | `ResumeNotBefore` | `datetime2` | NULL | - | Known resume boundary. Null means the completion is genuinely unknown. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | ACTIVE \| RELEASED \| CANCELLED. |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PrWorkOrder.Uid`. |
| `WorkOrderMachineID` | `WorkOrderMachineId` | `bigint` | NOT NULL | Def=`0` | Work order machine id. |
| `WorkOrderOperationID` | `WorkOrderOperationId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PrWorkOrderOperation.Uid`. |

### PrWorkOrderTransfer
- **SQL Table:** `dbo.PrWorkOrderTransfer` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionWorkOrderTransfer` | **Role:** Transaction Header
- **Primary Key:** `UID`
- **Foreign Keys:** `(DestinationProductionBalLotID)` -> `PrProductionBalLot(UID)`, `(ProductionPostingLinkID)` -> `PrProductionPostingLink(UID)`, `(SourceProductionBalLotID)` -> `PrProductionBalLot(UID)`, `(SourceWorkOrderID)` -> `PrWorkOrder(UID)`, `(StockPostingID)` -> `StockPosting(Id)`, `(TargetWorkOrderID)` -> `PrWorkOrder(UID)`, `(TransferInMovementID)` -> `PrProductionBalLotMovement(UID)`, `(TransferOutMovementID)` -> `PrProductionBalLotMovement(UID)`
- **Usage:** Work Order Transfer header (`dbo.PrWorkOrderTransfer`) transferring full balance ownership of a stockable WIP lot from one Work Order to another.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BaseUom` | `BaseUom` | `nvarchar(10)` | NOT NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `ConversionFactorToBase` | `ConversionFactorToBase` | `decimal(18,8)` | NOT NULL | Def=`0` | Conversion factor to base. |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DeleteReason` | `DeleteReason` | `nvarchar(250)` | NULL | - | Mandatory reason recorded when archiving/soft-deleting the record. |
| `DeletedAtUtc` | `DeletedAtUtc` | `datetime2(7)` | NULL | - | Soft-delete archive UTC timestamp (`NULL` = active operational record). |
| `DeletedBy` | `DeletedBy` | `nvarchar(10)` | NULL | - | User ID that performed the soft-delete archive. |
| `DestinationProductionBalLotID` | `DestinationProductionBalLotId` | `bigint` | NULL | FK | Destination production balance lot id. (FK -> `PrProductionBalLot.UID`) |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`1` | Revision number of the source document. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `LotIdentityKind` | `LotIdentityKind` | `nvarchar(20)` | NULL | - | Lot identity kind. |
| `LotNo` | `LotNo` | `nvarchar(50)` | NOT NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `MovementGroupID` | `MovementGroupId` | `uniqueidentifier` | NULL | - | Movement group id. |
| `PhysicalLotNo` | `PhysicalLotNo` | `nvarchar(50)` | NULL | - | Physical lot number. |
| `PoolCode` | `PoolCode` | `nvarchar(64)` | NULL | - | Pool code. |
| `PostedBy` | `PostedBy` | `nvarchar(10)` | NULL | - | User ID that posted the transaction. |
| `PostedDate` | `PostedDate` | `datetime2` | NULL | - | Timestamp when the transaction batch/document was posted. |
| `PostingRequestId` | `PostingRequestId` | `nvarchar(32)` | NOT NULL | - | Posting request id. |
| `ProductionPostingLinkID` | `ProductionPostingLinkId` | `bigint` | NOT NULL | FK, Def=`0` | Production posting link id. (FK -> `PrProductionPostingLink.UID`) |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `Remark` | `Remark` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `ReversalPostingId` | `ReversalPostingId` | `bigint` | NULL | - | Reversal posting id. |
| `ReversalReason` | `ReversalReason` | `nvarchar(500)` | NULL | - | Reversal reason. |
| `RollbackBy` | `RollbackBy` | `nvarchar(10)` | NULL | - | User ID that rolled back the transaction. |
| `RollbackCount` | `RollbackCount` | `int` | NOT NULL | Def=`0` | Count of times this batch has been rolled back. |
| `RollbackDate` | `RollbackDate` | `datetime2` | NULL | - | Timestamp when the transaction batch was rolled back. |
| `RollbackOperationId` | `RollbackOperationId` | `uniqueidentifier` | NULL | - | Unique GUID correlating all rows reversed by a single rollback operation. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SourceBalanceRowVersion` | `SourceBalanceRowVersion` | `varbinary(8)` | NOT NULL | - | Source balance row version. |
| `SourceLastMovementDate` | `SourceLastMovementDate` | `datetime2(7)` | NULL | - | Source last movement date. |
| `SourceLastStockEventEffectiveAt` | `SourceLastStockEventEffectiveAt` | `datetime2(7)` | NULL | - | Source last stock event effective timestamp. |
| `SourceProcessCode` | `SourceProcessCode` | `nvarchar(30)` | NOT NULL | - | Source process code. |
| `SourceProducerOperationID` | `SourceProducerOperationId` | `bigint` | NOT NULL | Def=`0` | Source producer operation id. |
| `SourceProducingRouteStepID` | `SourceProducingRouteStepId` | `bigint` | NOT NULL | Def=`0` | Source producing route step id. |
| `SourceProductionBalLotID` | `SourceProductionBalLotId` | `bigint` | NOT NULL | FK, Def=`0` | Source production balance lot id. (FK -> `PrProductionBalLot.UID`) |
| `SourceProductionLocationID` | `SourceProductionLocationId` | `bigint` | NOT NULL | Def=`0` | Source production location id. |
| `SourceSnapshotHash` | `SourceSnapshotHash` | `nvarchar(64)` | NULL | - | Source point-in-time snapshot cryptographic hash. |
| `SourceSnapshotRevision` | `SourceSnapshotRevision` | `int` | NULL | - | Source point-in-time snapshot revision. |
| `SourceWorkCentreCode` | `SourceWorkCentreCode` | `nvarchar(20)` | NOT NULL | - | Source work centre code. |
| `SourceWorkOrderID` | `SourceWorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | Source work order id. (FK -> `PrWorkOrder.UID`) |
| `SourceWorkOrderNo` | `SourceWorkOrderNo` | `nvarchar(30)` | NOT NULL | - | Source work order number. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `StockPostingID` | `StockPostingId` | `bigint` | NULL | FK | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |
| `TargetConsumerProductionLocationID` | `TargetConsumerProductionLocationId` | `bigint` | NULL | - | Target consumer production location id. |
| `TargetConsumingOperationID` | `TargetConsumingOperationId` | `bigint` | NOT NULL | Def=`0` | Target consuming operation id. |
| `TargetConsumingProcessCode` | `TargetConsumingProcessCode` | `nvarchar(30)` | NOT NULL | - | Target consuming process code. |
| `TargetConsumingRouteStepID` | `TargetConsumingRouteStepId` | `bigint` | NOT NULL | Def=`0` | Target consuming route step id. |
| `TargetConsumingWorkCentreCode` | `TargetConsumingWorkCentreCode` | `nvarchar(20)` | NOT NULL | - | Target consuming work centre code. |
| `TargetProducerOperationID` | `TargetProducerOperationId` | `bigint` | NOT NULL | Def=`0` | Target producer operation id. |
| `TargetProducerProcessCode` | `TargetProducerProcessCode` | `nvarchar(30)` | NOT NULL | - | Target producer process code. |
| `TargetProducerProductionLocationID` | `TargetProducerProductionLocationId` | `bigint` | NOT NULL | Def=`0` | Target producer production location id. |
| `TargetProducerWorkCentreCode` | `TargetProducerWorkCentreCode` | `nvarchar(20)` | NOT NULL | - | Target producer work centre code. |
| `TargetProducingRouteStepID` | `TargetProducingRouteStepId` | `bigint` | NOT NULL | Def=`0` | Target producing route step id. |
| `TargetSnapshotHash` | `TargetSnapshotHash` | `nvarchar(64)` | NOT NULL | - | Target point-in-time snapshot cryptographic hash. |
| `TargetSnapshotRevision` | `TargetSnapshotRevision` | `int` | NOT NULL | Def=`0` | Target point-in-time snapshot revision. |
| `TargetWorkOrderID` | `TargetWorkOrderId` | `bigint` | NOT NULL | FK, Def=`0` | Live destination identity follows the target Work Order's producing route. (FK -> `PrWorkOrder.UID`) |
| `TargetWorkOrderMaterialID` | `TargetWorkOrderMaterialId` | `bigint` | NOT NULL | Def=`0` | Business destination records why this WIP was assigned to the target Work Order. |
| `TargetWorkOrderNo` | `TargetWorkOrderNo` | `nvarchar(30)` | NOT NULL | - | Target work order number. |
| `TransferDateTime` | `TransferDateTime` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Transfer date time. |
| `TransferInMovementID` | `TransferInMovementId` | `bigint` | NULL | FK | Transfer in movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `TransferNo` | `TransferNo` | `nvarchar(30)` | NOT NULL | - | Transfer number. |
| `TransferOutMovementID` | `TransferOutMovementId` | `bigint` | NULL | FK | Transfer out movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `TransferTotalCost` | `TransferTotalCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Transfer total cost. |
| `Uom` | `Uom` | `nvarchar(10)` | NOT NULL | - | Transaction/line Unit of Measure (`MsUOM.UOM`). |

### ProductionCostRestatementFact
- **SQL Table:** `dbo.ProductionCostRestatementFact` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionCostRestatementFact` | **Role:** Ledger Fact
- **Primary Key:** `Id`
- **Foreign Keys:** `(ProductionBalLotMovementId)` -> `PrProductionBalLotMovement(UID)`, `(ReversesRestatementFactId)` -> `ProductionCostRestatementFact(Id)`, `(CompanyCode, BranchCode, ReplayStockPostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Append-only effective cost correction fact for a posted Production movement during stock replay/restatement.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockPosting.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockPosting.CompanyCode`) |
| `CorrectedEffectiveTotalCost` | `CorrectedEffectiveTotalCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Corrected effective total cost. |
| `CorrectedUnitCost` | `CorrectedUnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Corrected unit cost. |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `DeltaCost` | `DeltaCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Delta cost. |
| `EffectiveAt` | `EffectiveAt` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Effective chronological timestamp used for ledger ordering. |
| `PriorEffectiveTotalCost` | `PriorEffectiveTotalCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Prior effective total cost. |
| `ProductionBalLotMovementId` | `ProductionBalLotMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Production balance lot movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `ReplayRequestId` | `ReplayRequestId` | `uniqueidentifier` | NOT NULL | Def=`00000000-0000-0000-0000-000000000000` | Replay request id. |
| `ReplayStockPostingId` | `ReplayStockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | Replay stock posting id. (FK -> `StockPosting.Id`) |
| `ReversesRestatementFactId` | `ReversesRestatementFactId` | `bigint` | NULL | FK | Reverses restatement fact id. (FK -> `ProductionCostRestatementFact.Id`) |

### ProductionStandardCostVariance
- **SQL Table:** `dbo.ProductionStandardCostVariance` | **Entity:** `ErpWeb.Model.Entities.Production.ProductionStandardCostVariance` | **Role:** Ledger Fact
- **Primary Key:** `Id`
- **Foreign Keys:** `(InventoryValuationFactId)` -> `StockValuationFact(Id)`, `(ReversesVarianceId)` -> `ProductionStandardCostVariance(Id)`
- **Usage:** Immutable variance bridge between actual Production FG transfer value and Standard-Cost Inventory FG receipt.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `ActualProductionValue` | `ActualProductionValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Actual production value. |
| `BaseQty` | `BaseQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `EffectiveAt` | `EffectiveAt` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Effective chronological timestamp used for ledger ordering. |
| `FinishedGoodReceiptId` | `FinishedGoodReceiptId` | `int` | NULL | - | Finished good receipt id. |
| `InventoryValuationFactId` | `InventoryValuationFactId` | `bigint` | NOT NULL | FK, Def=`0` | Inventory valuation fact id. (FK -> `StockValuationFact.Id`) |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `ProductionPostingLinkId` | `ProductionPostingLinkId` | `bigint` | NULL | - | Production posting link id. |
| `ReversesVarianceId` | `ReversesVarianceId` | `bigint` | NULL | FK | Reverses variance id. (FK -> `ProductionStandardCostVariance.Id`) |
| `StandardInventoryValue` | `StandardInventoryValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Standard inventory value. |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. |
| `VarianceAmount` | `VarianceAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Variance amount. |

### WIPItemBalLoc
- **SQL Table:** `dbo.WIPItemBalLoc` | **Entity:** `ErpWeb.Model.Entities.Production.WipItemBalLoc` | **Role:** Live WIP Balance
- **Primary Key:** `ICode`, `WCCode`, `ProcessCode`, `LotNo`, `RevNo`, `ScheCode`, `RelNo`, `StdUom`
- **Foreign Keys:** None
- **Usage:** WIP balance summary by item, work centre, process, and lot (`dbo.WIPItemBalLoc`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ICode` | `ICode` | `nvarchar(20)` | NOT NULL | PK | Inventory item code (`IvStockMaster.ICode`). |
| `WCCode` | `WcCode` | `nvarchar(20)` | NOT NULL | PK | Work centre code. |
| `ProcessCode` | `ProcessCode` | `nvarchar(10)` | NOT NULL | PK | Manufacturing process code (`PrProcess.Process_Cd`). |
| `LotNo` | `LotNo` | `nvarchar(20)` | NOT NULL | PK | Batch / lot tracking number (`IvLot.LotNo`). |
| `RevNo` | `RevNo` | `smallint` | NOT NULL | PK, Def=`0` | Revision/reversal number. |
| `ScheCode` | `ScheCode` | `nvarchar(20)` | NOT NULL | PK | Sche code. |
| `RelNo` | `RelNo` | `smallint` | NOT NULL | PK, Def=`0` | Release/revision number. |
| `StdUom` | `StdUom` | `nvarchar(5)` | NOT NULL | PK | Standard unit of measure. |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `ProcessSeq` | `ProcessSeq` | `int` | NULL | - | Process sequence. |
| `ProdCode` | `ProdCode` | `nvarchar(20)` | NULL | - | Finished/parent manufactured product item code (`IvStockMaster.ICode`). |
| `Remark` | `Remark` | `nvarchar(20)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `StdQty` | `StdQty` | `float` | NULL | - | Standard quantity. |
| `TransactionDate` | `TransactionDate` | `datetime2` | NULL | - | Transaction date. |
| `TrxType` | `TrxType` | `nvarchar(5)` | NULL | - | Inventory transaction type code (`MR`, `CR`, `GR`, `NG`, `FG`, `PRTN`, `PADJ`, `VR`, `TR`, `IP`, `MI`, `SC`, `ADJ`, `SP`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,8)` | NULL | - | Unit selling or purchase price. |
| `Updated` | `Updated` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `UserID` | `UserId` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `WCICode` | `WcICode` | `nvarchar(20)` | NULL | - | Work centre i code. |
| `WtQty` | `WtQty` | `float` | NULL | - | Weight quantity. |
| `WtUom` | `WtUom` | `nvarchar(5)` | NULL | - | Weight unit of measure. |
