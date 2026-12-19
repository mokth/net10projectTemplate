# Module 1: Inventory, Stock Ledger & Costing Tables

> [!NOTE]
> Generated directly from `ErpWeb.Model.Data.AppDbContext` EF Core SQL Server metadata (`277` total tables) and entity source annotations.

## Module Summary Points

- **22 Inventory (`Iv*`, `MsUOM`, `MsLHDNUOM`) + 19 StockLedger (`Stock*`, `ItemStandardCostRevision`) + 2 Costing (`CostingRepair*`) = 43 tables**.
- **7-Part Physical Slice (`IvBalLoc`)**: Physical stock is tracked at `(CompanyCode, BranchCode, ICode, WarehouseCode, LocationCode, LotNo, ItemStatus)`.
- **Shared Transaction Staging (`IvTrxBatch` / `IvTrxBatchDetail`)**: All inventory movements (`MR`, `CR`, `GR`, `NG`, `FG`, `PRTN`, `PADJ`, `VR`, `TR`, `IP`, `MI`, `SC`, `ADJ`, `SP`) stage in `IvTrxBatch`/`IvTrxBatchDetail` and write posted rows to `IvTrxHistory`.
- **Financial Authority (`StockPosting` + `StockValuationFact`)**: Approved V1/V2 costing evaluates at `(CompanyCode, BranchCode, ItemCode)` using Moving Weighted Average (`StockCostState`), FIFO (`StockFifoLayer`), or Standard Cost (`ItemStandardCostRevision`). **`StockValuationFact` is the immutable monetary authority**; `IvBalLoc` price columns are display caches only.
- **Period Close Separation**: `IvPeriodCloseHdr`/`IvPeriodCloseBal` store operational period-end balances (deleted on reopen), `StockPeriodSnapshot*` stores quantity-only watermarks, and `StockValuationPeriodSnapshot*` stores immutable financial close snapshots.
- **Support & Costing Repair**: Unvalued/inconsistent facts are remediated via `CostingRepairCase` / `CostingRepairAuditEvent` and open-period backdated replay via `StockReplayRun` / `StockReplayEffect` — never by directly editing sealed `StockValuationFact` rows.

## Table List & Quick Usage

| # | SQL Table | Entity Class | Role | Primary Key | Usage |
|---|---|---|---|---|---|
| 1 | [IvBalLoc](#ivballoc) | `IvBalLoc` | Live Balance | `ID` | Live physical on-hand stock balance per 7-part slice (`CompanyCode`, `BranchCode`, `ICode`, `WarehouseCode`, `LocationCode`, `LotNo`, `ItemStatus`). Note: unit price fields on `IvBalLoc` are operational cache/display fields; `StockValuationFact` is financial cost authority. |
| 2 | [IvClass](#ivclass) | `IvClass` | Master | `CompanyCode`, `IClassCode` | Inventory item class master (`IClass`) used to group stock items for reporting, filtering, and price-change batches. |
| 3 | [IvClassification](#ivclassification) | `IvClassification` | Reference | `Code` | LHDN MyInvois e-Invoice product/service classification code master (e.g., `022` = Others) used by Sales and Self-Billed Purchase lines. |
| 4 | [IvItemUomConversion](#ivitemuomconversion) | `IvItemUomConversion` | Master | `UID` | Approved item-specific UOM conversion factors (`FromUom` <-> `ToUom`) per company/item. Used by Inventory, Purchase GRN, Production Material Issue/FG, and Subcon. |
| 5 | [IvLocation](#ivlocation) | `IvLocation` | Master | `CompanyCode`, `BranchCode`, `WarehouseCode`, `LocCode` | Bin/location master (`LocationCode`) within a warehouse (`WarehouseCode`), used as part of the physical stock slice in `IvBalLoc`. |
| 6 | [IvLot](#ivlot) | `IvLot` | Master / Traceability | `ID` | Item lot/batch master (`LotNo`) storing supplier provenance, manufacture/expiry dates, and lot attributes per company/item. |
| 7 | [IvPeriodCloseBal](#ivperiodclosebal) | `IvPeriodCloseBal` | Period Close Snapshot | `ID` | Non-zero closing quantity snapshot per 7-part `IvBalLoc` slice for a closed `IvPeriodCloseHdr`. Deleted on period reopen and regenerated on next close. |
| 8 | [IvPeriodCloseHdr](#ivperiodclosehdr) | `IvPeriodCloseHdr` | Period Close Header | `ID` | Inventory operational period-close header per company/branch and date range (`PeriodFrom`/`PeriodTo`). Reopening stamps reopen audit without deleting the header. |
| 9 | [IvStatus](#ivstatus) | `IvStatus` | Master | `CompanyCode`, `IStatus` | Inventory stock status master (`ItemStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`) used as part of the 7-part physical stock slice key in `IvBalLoc`. |
| 10 | [IvStockCountHdr](#ivstockcounthdr) | `IvStockCountHdr` | Transaction Header | `ID` | Physical stock-count (cycle count) header (`CountNo`). Lifecycle: `DRAFT -> COUNTED -> POSTED -> ROLLED_BACK` (or `CANCELLED`). Posting generates a linked `ADJ` batch in `IvTrxBatch`. |
| 11 | [IvStockCountLine](#ivstockcountline) | `IvStockCountLine` | Transaction Line | `ID` | Counted physical pile lines (`IvBalLocId`) on an `IvStockCountHdr` sheet. `PhysicalQty` becomes immutable once posted; `SystemQty` is display evidence while replay-aware adjustments derive variance from historical slice state. |
| 12 | [IvStockMaster](#ivstockmaster) | `IvStockMaster` | Master | `CompanyCode`, `ICode` | Primary inventory item master (`ICode`) storing item descriptions, item type (`IvType`), make/buy flag (`MfgType`), class/subclass, UOMs (`StdUOM`, `PurUOM`, `SellingUOM`), stock/lot/expiry control flags, default warehouse/location, min/max stock, standard prices, GL codes, and lifecycle status (`Active`/`IsDiscontinued`). Referenced across Inventory, Sales, Purchase, Subcon, QA, and Planning/Production. |
| 13 | [IvStockMasterImage](#ivstockmasterimage) | `IvStockMasterImage` | Master Extension | `UID` | Stores multiple image attachments/paths per stock item (`IvStockMaster`), supporting primary image selection and display ordering. |
| 14 | [IvStockMasterLifecycleEvent](#ivstockmasterlifecycleevent) | `IvStockMasterLifecycleEvent` | Audit | `Id` | Append-only audit log of Stock Master lifecycle transitions (Activate, Deactivate, Discontinue, Reactivate). Deliberately has no FK cascade so audit evidence survives item deletion. |
| 15 | [IvSubClass](#ivsubclass) | `IvSubClass` | Master | `CompanyCode`, `IClass`, `ISubClassCode` | Inventory item sub-class master (`ISubclass`) nested under `IvClass` for finer item categorization. |
| 16 | [IvTrxBatch](#ivtrxbatch) | `IvTrxBatch` | Transaction Header | `ID` | Shared inventory transaction batch header for `MR`, `CR`, `GR`, `NG`, `FG`, `PRTN`, `PADJ`, `VR`, `TR`, `IP`, `MI`, `SC`, `ADJ`, and `SP` (DO shipment). Tracks `BatchStatus` (`NEW`/`POSTED`/`CANCELLED`), posting/rollback stamps, `ForceCloseDate` (for DO force-close), and `DeletedAtUtc` soft-delete archive. |
| 17 | [IvTrxBatchDetail](#ivtrxbatchdetail) | `IvTrxBatchDetail` | Transaction Line | `ID` | Line items belonging to an `IvTrxBatch`, capturing item, warehouse/location/lot/status (and destination slice for `TR`), quantity, UOM/base-UOM conversion, unit cost, `PriceEvidence`, and source document links (`PoNo`, `DoNo`, `InvNo`, `ProdOrderNo`). |
| 18 | [IvTrxHistory](#ivtrxhistory) | `IvTrxHistory` | Transaction Ledger | `ID` | Posted stock movement history ledger (`IvTrxHistory`). Records each posted physical/operational movement with `TrxType`, slice details, signed/unsigned quantities, `Generation` / reversal linkage, `PostingOperationId`, and source document references (`PoNo`, `DoNo`, `InvNo`, `ProdOrderNo`). |
| 19 | [IvType](#ivtype) | `IvType` | Master | `ID` | Inventory item type master (`IType`, e.g., Raw Material, Finished Goods, Packaging, Consumable). |
| 20 | [IvWarehouse](#ivwarehouse) | `IvWarehouse` | Master | `CompanyCode`, `BranchCode`, `WarehouseCode` | Warehouse master (`WarehouseCode`) defining storage facilities, warehouse type, address, and active status per company/branch. |
| 21 | [MsLHDNUOM](#mslhdnuom) | `MsLhdnUom` | Reference | `UID` | Global LHDN MyInvois UNECE unit-of-measure code list (shared across all tenants; no `CompanyCode`). |
| 22 | [MsUOM](#msuom) | `MsUom` | Master | `CompanyCode`, `UOMCode` | Unit of Measure master (`UOM`) mapping internal UOM codes to LHDN MyInvois UNECE UOM codes (`UNECE_UOM`). |
| 23 | [ItemStandardCostRevision](#itemstandardcostrevision) | `ItemStandardCostRevision` | Master / Costing | `Id` | Effective-dated approved Standard Cost per company/branch/item. Revisions are append-only evidence and never rewrite already-posted valuation facts. |
| 24 | [StockCostPolicyRevision](#stockcostpolicyrevision) | `StockCostPolicyRevision` | Configuration | `Id` | Effective-dated financial costing policy per company/branch (`CostingMethod`, e.g., Weighted Average / FIFO / Standard). Append-only once sealed periods exist. |
| 25 | [StockCostState](#stockcoststate) | `StockCostState` | Live Cost State | `Id` | Current moving-weighted-average financial cost pool state per `CompanyCode + BranchCode + ItemCode` (`OnHandQty`, `TotalCost`, `AverageUnitCost`, `LastPostingId`). |
| 26 | [StockCountCostBasis](#stockcountcostbasis) | `StockCountCostBasis` | Ledger Evidence | `Id` | Immutable cost authority captured when a physical stock count (`IvStockCountHdr`) is first posted, preserving cost consistency across rollback/re-post. |
| 27 | [StockCountReplayGeneration](#stockcountreplaygeneration) | `StockCountReplayGeneration` | Ledger Evidence | `Id` | Append-only adjustment generation for one counted pile during historical replay (`AnchorPostingId`, `AdjustmentBatchNo`, `AdjustmentHistoryId`). |
| 28 | [StockFifoLayer](#stockfifolayer) | `StockFifoLayer` | Ledger Layer | `Id` | Financial FIFO receipt layer pooled by `CompanyCode + BranchCode + ItemCode` (`OriginalQty`, `RemainingQty`, `UnitCost`, `RemainingValue`). Warehouse/lot fields are provenance only. |
| 29 | [StockFifoLayerConsumption](#stockfifolayerconsumption) | `StockFifoLayerConsumption` | Ledger Fact | `Id` | Immutable allocation linking a FIFO outbound issue (`StockValuationFact`) to the exact `StockFifoLayer` consumed and its quantity/value. |
| 30 | [StockFifoReversedIssueGeneration](#stockfiforeversedissuegeneration) | `StockFifoReversedIssueGeneration` | Ledger Fact | `Id` | Append-only effective allocation generation for a Production issue whose original issue and reversal are sealed, superseding prior allocation without double-reversing. |
| 31 | [StockFifoReversedIssueSplit](#stockfiforeversedissuesplit) | `StockFifoReversedIssueSplit` | Ledger Fact | `Id` | Individual layer split line belonging to a `StockFifoReversedIssueGeneration`. |
| 32 | [StockLedgerEpoch](#stockledgerepoch) | `StockLedgerEpoch` | Ledger Control | `Id` | Defines the active V2 Stock Ledger cutover epoch per company/branch (`IsActive`, `ActivatedAtUtc`, `CutoffDate`). Separates legacy history from sealed V2 ledger accounting. |
| 33 | [StockPeriodSnapshotHdr](#stockperiodsnapshothdr) | `StockPeriodSnapshotHdr` | Period Close Header | `Id` | Immutable quantity-close snapshot header captured at a sealed branch posting watermark (`StockPeriodSnapshotHdr`). Quantity-only; valuation lives in `StockValuationPeriodSnapshot*`. |
| 34 | [StockPeriodSnapshotLine](#stockperiodsnapshotline) | `StockPeriodSnapshotLine` | Period Close Snapshot | `Id` | Versioned quantity-only closing balance line per item/slice under `StockPeriodSnapshotHdr`. |
| 35 | [StockPosting](#stockposting) | `StockPosting` | Ledger Header | `Id` | Immutable V2 stock posting root envelope (`PostingSequence`, `CommandType`, `SourceModule`, `SourceDocumentType`, `SourceDocumentNo`, `DocumentRevision`, `PostingRole`, `BusinessDate`, `PeriodKey`, `ReversesPostingId`, `SealedAtUtc`). |
| 36 | [StockPostingBranchSequence](#stockpostingbranchsequence) | `StockPostingBranchSequence` | Ledger Control | `CompanyCode`, `BranchCode` | Per-company/branch monotonic sequence generator (`NextPostingSequence`) ensuring deterministic chronological ordering under `BranchStockTransactionLock`. |
| 37 | [StockReplayEffect](#stockreplayeffect) | `StockReplayEffect` | Audit / Replay | `Id` | Line-level record naming each business entity/owner corrected during a `StockReplayRun`. |
| 38 | [StockReplayRun](#stockreplayrun) | `StockReplayRun` | Audit / Replay | `Id` | Audit header for an open-period backdated stock replay run triggered by an unsealed root posting (`RootPostingId`, affected counts, status). |
| 39 | [StockValuationFact](#stockvaluationfact) | `StockValuationFact` | Ledger Fact | `Id` | Immutable monetary valuation leg for one sealed `StockPosting` (`StockPostingId`, `PostingLineNo`, `SplitOrdinal`). `BaseQty` and `CostAmount` are positive magnitudes; `Direction` (+1/-1) supplies the sign. Authoritative source for inventory value, COGS, and financial close. |
| 40 | [StockValuationPeriodSnapshotHdr](#stockvaluationperiodsnapshothdr) | `StockValuationPeriodSnapshotHdr` | Financial Close Header | `Id` | Immutable financial period close header captured from sealed `StockValuationFact` rows. |
| 41 | [StockValuationPeriodSnapshotLine](#stockvaluationperiodsnapshotline) | `StockValuationPeriodSnapshotLine` | Financial Close Snapshot | `Id` | Immutable financial closing balance line (quantity, cost value, unit cost) per item under `StockValuationPeriodSnapshotHdr`. |
| 42 | [CostingRepairAuditEvent](#costingrepairauditevent) | `CostingRepairAuditEvent` | Audit / Support | `Id` | Append-only event log of state transitions and execution attempts on a `CostingRepairCase`. |
| 43 | [CostingRepairCase](#costingrepaircase) | `CostingRepairCase` | Audit / Support | `Id` | Tracks a guided Costing Repair Center case (`RepairRequestId`, `RootFindingCode`, `Strategy`, `PreviewHash`, `Status`) used by support/finance to remediate unvalued or inconsistent costing facts. |

---

## Detailed Table & Column Reference

### IvBalLoc
- **SQL Table:** `dbo.IvBalLoc` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvBalLoc` | **Role:** Live Balance
- **Primary Key:** `ID`
- **Foreign Keys:** `(LotId)` -> `IvLot(ID)`, `(CompanyCode, ICode)` -> `IvStockMaster(CompanyCode, ICode)`, `(CompanyCode, BranchCode, WHCode)` -> `IvWarehouse(CompanyCode, BranchCode, WarehouseCode)`
- **Usage:** Live physical on-hand stock balance per 7-part slice (`CompanyCode`, `BranchCode`, `ICode`, `WarehouseCode`, `LocationCode`, `LotNo`, `ItemStatus`). Note: unit price fields on `IvBalLoc` are operational cache/display fields; `StockValuationFact` is financial cost authority.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `IvWarehouse.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `IvStockMaster.CompanyCode`; FK -> `IvWarehouse.CompanyCode`) |
| `Cost` | `Cost` | `decimal(18,4)` | NULL | - | Operational unit cost cache (display only; `StockValuationFact` is financial cost authority). |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `ICode` | `ICode` | `nvarchar(30)` | NOT NULL | FK | Inventory item code (`IvStockMaster.ICode`). (FK -> `IvStockMaster.ICode`) |
| `IStatus` | `IStatus` | `nvarchar(10)` | NOT NULL | - | Stock condition status (`IvStatus.IStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`). |
| `LocCode` | `LocCode` | `nvarchar(10)` | NOT NULL | - | Warehouse bin/location code (`IvLocation.LocCode`). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `LotId` | `LotId` | `int` | NULL | FK | Lot id. (FK -> `IvLot.ID`) |
| `LotNo` | `LotNo` | `nvarchar(50)` | NOT NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PO_No` | `PoNo` | `nvarchar(30)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PriceEvidence` | `PriceEvidence` | `nvarchar(200)` | NULL | - | Human-readable justification/evidence text for manual or overridden item cost. |
| `RefNo` | `RefNo` | `nvarchar(50)` | NULL | - | External or cross-document reference number. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `RevNo` | `RevNo` | `smallint` | NULL | - | Revision/reversal number. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `StdQty` | `StdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Live physical on-hand stock quantity in `StdUOM` for this 7-part slice. |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `TransDate` | `TransDate` | `datetime2` | NULL | - | Date of the last inventory movement affecting this balance slice. |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NULL | - | Operational unit price cache (display only; `StockValuationFact` is financial cost authority). |
| `WHCode` | `WhCode` | `nvarchar(20)` | NOT NULL | FK | Warehouse code (`IvWarehouse.WarehouseCode`). (FK -> `IvWarehouse.WarehouseCode`) |

### IvClass
- **SQL Table:** `dbo.IvClass` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvClass` | **Role:** Master
- **Primary Key:** `CompanyCode`, `IClassCode`
- **Foreign Keys:** None
- **Usage:** Inventory item class master (`IClass`) used to group stock items for reporting, filtering, and price-change batches.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `IClassCode` | `IClassCode` | `nvarchar(30)` | NOT NULL | PK | Inventory item class code. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Inventory item class description. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### IvClassification
- **SQL Table:** `dbo.IvClassification` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvClassification` | **Role:** Reference
- **Primary Key:** `Code`
- **Foreign Keys:** None
- **Usage:** LHDN MyInvois e-Invoice product/service classification code master (e.g., `022` = Others) used by Sales and Self-Billed Purchase lines.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Code` | `Code` | `nvarchar(3)` | NOT NULL | PK | LHDN MyInvois product/service classification code (e.g., `022`). |
| `Description` | `Description` | `nvarchar(250)` | NULL | - | LHDN MyInvois product/service classification description. |

### IvItemUomConversion
- **SQL Table:** `dbo.IvItemUomConversion` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvItemUomConversion` | **Role:** Master
- **Primary Key:** `UID`
- **Foreign Keys:** `(CompanyCode, ItemCode)` -> `IvStockMaster(CompanyCode, ICode)`
- **Usage:** Approved item-specific UOM conversion factors (`FromUom` <-> `ToUom`) per company/item. Used by Inventory, Purchase GRN, Production Material Issue/FG, and Subcon.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `IvStockMaster.CompanyCode`) |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `FromQty` | `FromQty` | `decimal(18,8)` | NOT NULL | Def=`0` | From quantity. |
| `FromUOM` | `FromUom` | `nvarchar(10)` | NOT NULL | - | From unit of measure. |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`False` | Active status flag (`1` = active, `0` = inactive). |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | FK | Inventory item code (`IvStockMaster.ICode`). (FK -> `IvStockMaster.ICode`) |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `RoundingMode` | `RoundingMode` | `nvarchar(20)` | NOT NULL | - | Rounding mode. |
| `RoundingScale` | `RoundingScale` | `int` | NOT NULL | Def=`0` | Rounding scale. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ToQty` | `ToQty` | `decimal(18,8)` | NOT NULL | Def=`0` | To quantity. |
| `ToUOM` | `ToUom` | `nvarchar(10)` | NOT NULL | - | To unit of measure. |

### IvLocation
- **SQL Table:** `dbo.IvLocation` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvLocation` | **Role:** Master
- **Primary Key:** `CompanyCode`, `BranchCode`, `WarehouseCode`, `LocCode`
- **Foreign Keys:** `(CompanyCode, BranchCode, WarehouseCode)` -> `IvWarehouse(CompanyCode, BranchCode, WarehouseCode)`
- **Usage:** Bin/location master (`LocationCode`) within a warehouse (`WarehouseCode`), used as part of the physical stock slice in `IvBalLoc`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `IvWarehouse.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `IvWarehouse.BranchCode`) |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(20)` | NOT NULL | PK, FK | Warehouse facility code (`IvWarehouse`). (FK -> `IvWarehouse.WarehouseCode`) |
| `LocCode` | `LocCode` | `nvarchar(10)` | NOT NULL | PK | Storage bin/location code within the warehouse. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocDesc` | `LocDesc` | `nvarchar(100)` | NULL | - | Storage bin/location description. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### IvLot
- **SQL Table:** `dbo.IvLot` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvLot` | **Role:** Master / Traceability
- **Primary Key:** `ID`
- **Foreign Keys:** `(CompanyCode, ICode)` -> `IvStockMaster(CompanyCode, ICode)`
- **Usage:** Item lot/batch master (`LotNo`) storing supplier provenance, manufacture/expiry dates, and lot attributes per company/item.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `IvStockMaster.CompanyCode`) |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `ExpiryDate` | `ExpiryDate` | `datetime2` | NULL | - | Expiry date. |
| `ICode` | `ICode` | `nvarchar(30)` | NOT NULL | FK | Inventory item code (`IvStockMaster.ICode`). (FK -> `IvStockMaster.ICode`) |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `LotNo` | `LotNo` | `nvarchar(50)` | NOT NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `MfgDate` | `MfgDate` | `datetime2` | NULL | - | Manufacturing date. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `QcStatus` | `QcStatus` | `nvarchar(10)` | NULL | - | Qc status. |
| `ReceiptDate` | `ReceiptDate` | `datetime2` | NULL | - | Receipt date. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SourceDocNo` | `SourceDocNo` | `nvarchar(50)` | NULL | - | Source doc number. |
| `SourceType` | `SourceType` | `nvarchar(20)` | NULL | - | Source type. |
| `SupplierCode` | `SupplierCode` | `nvarchar(60)` | NULL | - | Supplier account code (`POSupplier.SuppCode`). |

### IvPeriodCloseBal
- **SQL Table:** `dbo.IvPeriodCloseBal` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvPeriodCloseBal` | **Role:** Period Close Snapshot
- **Primary Key:** `ID`
- **Foreign Keys:** `(PeriodCloseId)` -> `IvPeriodCloseHdr(ID)`
- **Usage:** Non-zero closing quantity snapshot per 7-part `IvBalLoc` slice for a closed `IvPeriodCloseHdr`. Deleted on period reopen and regenerated on next close.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `AdjustNetQty` | `AdjustNetQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Subset view of In âˆ’ Out (ADJ legs only). Never added to the closing equation. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CarryForwardOk` | `CarryForwardOk` | `bit` | NOT NULL | Def=`False` | true iff OpeningQty_N equals the prior closed period's ClosingQty for this slice. |
| `ClosingQty` | `ClosingQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Closing quantity. |
| `ClosingValue` | `ClosingValue` | `decimal(18,4)` | NOT NULL | Def=`0` | Closing value. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrentBalanceDelta` | `CurrentBalanceDelta` | `decimal(18,4)` | NULL | - | LedgerClosing âˆ’ live StdQty; NULL when the D11 check did not apply (PostLegs != 0). |
| `ICode` | `ICode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IStatus` | `IStatus` | `nvarchar(10)` | NOT NULL | - | Empty string when unused â€” never null. |
| `InQty` | `InQty` | `decimal(18,4)` | NOT NULL | Def=`0` | In quantity. |
| `LegCount` | `LegCount` | `int` | NOT NULL | Def=`0` | How many history legs contributed to this slice's period movement. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NOT NULL | - | Empty string when unused â€” never null (matches the slice-key convention). |
| `LotNo` | `LotNo` | `nvarchar(50)` | NOT NULL | - | Empty string when unused â€” never null. |
| `OpeningAdjustQty` | `OpeningAdjustQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Signed first-close plug = AnchorClosing âˆ’ LedgerClosing. Forced to 0 after the first close. |
| `OpeningQty` | `OpeningQty` | `decimal(18,4)` | NOT NULL | Def=`0` | â”€â”€ Ledger replay + the first-close plug (all 4 dp via IvQty.Round) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ |
| `OutQty` | `OutQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Out quantity. |
| `PeriodCloseId` | `PeriodCloseId` | `int` | NOT NULL | FK, Def=`0` | FK/reference to `IvPeriodCloseHdr.Id`. (FK -> `IvPeriodCloseHdr.ID`) |
| `StdUom` | `StdUom` | `nvarchar(10)` | NULL | - | Standard unit of measure. |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Unit selling or purchase price. |
| `WhCode` | `WhCode` | `nvarchar(20)` | NOT NULL | - | Warehouse code. |

### IvPeriodCloseHdr
- **SQL Table:** `dbo.IvPeriodCloseHdr` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvPeriodCloseHdr` | **Role:** Period Close Header
- **Primary Key:** `ID`
- **Foreign Keys:** None
- **Usage:** Inventory operational period-close header per company/branch and date range (`PeriodFrom`/`PeriodTo`). Reopening stamps reopen audit without deleting the header.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CarryForwardMismatchSlices` | `CarryForwardMismatchSlices` | `int` | NOT NULL | Def=`0` | How many slices failed the carry-forward equality against the prior close. |
| `ClosedBy` | `ClosedBy` | `nvarchar(10)` | NULL | - | Closed user ID. |
| `ClosedOn` | `ClosedOn` | `datetime2` | NULL | - | Date/time of closed on. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant company (nvarchar(5), matches TenantScopeContext.MaxCompanyLength). |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrentBalanceCheckApplies` | `CurrentBalanceCheckApplies` | `bit` | NOT NULL | Def=`False` | 1 = the D11 pile-vs-ledger reconciliation was applicable and run; 0 = skipped (PostLegs != 0). |
| `CurrentBalanceMismatchSlices` | `CurrentBalanceMismatchSlices` | `int` | NOT NULL | Def=`0` | How many slices failed the D11 pile-vs-ledger reconciliation (when applicable). |
| `LastReopenClosingValue` | `LastReopenClosingValue` | `decimal(18,4)` | NOT NULL | Def=`0` | Last reopen closing value. |
| `LastReopenLineCount` | `LastReopenLineCount` | `int` | NOT NULL | Def=`0` | Shape of the snapshot withdrawn by the last reopen (the count survives the deletion). |
| `LineCount` | `LineCount` | `int` | NOT NULL | Def=`0` | â”€â”€ Snapshot shape (evidence of what the close produced) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ Number of `IvPeriodCloseBal` rows written. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `OpeningAdjustSlices` | `OpeningAdjustSlices` | `int` | NOT NULL | Def=`0` | How many non-zero `OpeningAdjustQty` plugs were recorded (first close only). |
| `PeriodFrom` | `PeriodFrom` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | First day of the closed period (inclusive, company-local date). |
| `PeriodTo` | `PeriodTo` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Last day of the closed period (inclusive). May not be in the future (D7). |
| `ReconcileFindingCount` | `ReconcileFindingCount` | `int` | NOT NULL | Def=`0` | How many blocking reconciliation findings were reported at close time (D9). |
| `Remark` | `Remark` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `ReopenCount` | `ReopenCount` | `int` | NOT NULL | Def=`0` | â”€â”€ Reopen audit (kept across a re-close so the trail survives) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ |
| `ReopenReason` | `ReopenReason` | `nvarchar(250)` | NULL | - | Reopen reason. |
| `ReopenedBy` | `ReopenedBy` | `nvarchar(10)` | NULL | - | Reopened user ID. |
| `ReopenedOn` | `ReopenedOn` | `datetime2` | NULL | - | Date/time of reopened on. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SkippedZeroSlices` | `SkippedZeroSlices` | `int` | NOT NULL | Def=`0` | How many zero-closing slices were excluded by design (D13). |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | CLOSED / REOPENED. |
| `TotalClosingValue` | `TotalClosingValue` | `decimal(18,4)` | NOT NULL | Def=`0` | Total closing value. |
| `TotalInValue` | `TotalInValue` | `decimal(18,4)` | NOT NULL | Def=`0` | Total in value. |
| `TotalOpeningValue` | `TotalOpeningValue` | `decimal(18,4)` | NOT NULL | Def=`0` | â”€â”€ Value totals (4 dp, computed at close) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ |
| `TotalOutValue` | `TotalOutValue` | `decimal(18,4)` | NOT NULL | Def=`0` | Total out value. |
| `UnpostedBatchCount` | `UnpostedBatchCount` | `int` | NOT NULL | Def=`0` | How many blocking NEW batches were reported at close time (D4). |

### IvStatus
- **SQL Table:** `dbo.IvStatus` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvStatus` | **Role:** Master
- **Primary Key:** `CompanyCode`, `IStatus`
- **Foreign Keys:** None
- **Usage:** Inventory stock status master (`ItemStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`) used as part of the 7-part physical stock slice key in `IvBalLoc`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `IStatus` | `IStatus` | `nvarchar(10)` | NOT NULL | PK | Inventory stock condition status code (`ACTIVE`, `DAMAGED`, `QCHOLD`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `StatusDesc` | `StatusDesc` | `nvarchar(100)` | NULL | - | Status description. |

### IvStockCountHdr
- **SQL Table:** `dbo.IvStockCountHdr` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvStockCountHdr` | **Role:** Transaction Header
- **Primary Key:** `ID`
- **Foreign Keys:** None
- **Usage:** Physical stock-count (cycle count) header (`CountNo`). Lifecycle: `DRAFT -> COUNTED -> POSTED -> ROLLED_BACK` (or `CANCELLED`). Posting generates a linked `ADJ` batch in `IvTrxBatch`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant company (nvarchar(5), matches TenantScopeContext.MaxCompanyLength). |
| `CountDate` | `CountDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | The physical-count business date (legacy `StartCount`). Becomes the ADJ batch `TrxDtTime` at post, so it is also the date written into `IvBalLoc.TransDate` by the current stock-move helpers. Interpreted in company-local time. A future OPEN-period draft is allowed; the legacy Generate/Post path remains bounded by `IvStockCountLimits.MaxBackdateDays` until historical replay is implemented. |
| `CountNo` | `CountNo` | `nvarchar(30)` | NOT NULL | - | Human-readable sheet number, `CC000001`. Prefix is CC, never SC. |
| `CountedBy` | `CountedBy` | `nvarchar(10)` | NULL | - | Counted user ID. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `IClassCode` | `IClassCode` | `nvarchar(10)` | NULL | - | Inventory item class code (`IvClass.IClassCode`). |
| `ICodeList` | `ICodeList` | `nvarchar(1000)` | NULL | - | Comma-separated optional item IN-list. |
| `IStatus` | `IStatus` | `nvarchar(20)` | NULL | - | Comma-separated item-status scope. SCRAPS is excluded unless added here explicitly. |
| `ISubClassCode` | `ISubClassCode` | `nvarchar(10)` | NULL | - | Inventory item sub-class code (`IvSubClass.ISubClassCode`). |
| `IType` | `IType` | `nvarchar(20)` | NULL | - | Inventory item type code (`IvType.ITypeCode`). |
| `IncludeZeroQty` | `IncludeZeroQty` | `bit` | NOT NULL | Def=`False` | Snapshot of the Generate option that produced the sheet. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PostedBatchNo` | `PostedBatchNo` | `int` | NULL | - | â”€â”€ Posting audit â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ The generated ADJ batch number. NULL only for the all-zero-variance post. |
| `PostedBy` | `PostedBy` | `nvarchar(10)` | NULL | - | User ID that posted the transaction. |
| `PostedOn` | `PostedOn` | `datetime2` | NULL | - | Date/time of posted on. |
| `PostedStaleLines` | `PostedStaleLines` | `int` | NULL | - | How many lines were stale (live qty != SystemQty) when the sheet was posted. 0 = none. |
| `Remark` | `Remark` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `RollbackReason` | `RollbackReason` | `nvarchar(250)` | NULL | - | Rollback reason. |
| `RolledBackBy` | `RolledBackBy` | `nvarchar(10)` | NULL | - | â”€â”€ Rollback audit (kept across a re-post so the trail survives) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ |
| `RolledBackOn` | `RolledBackOn` | `datetime2` | NULL | - | Date/time of rolled back on. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | DRAFT / COUNTED / POSTED / ROLLED_BACK / CANCELLED. |
| `WHCode` | `WHCode` | `nvarchar(20)` | NULL | - | â”€â”€ Generate scope stamps (kept so a sheet can be re-edited and re-printed) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ |

### IvStockCountLine
- **SQL Table:** `dbo.IvStockCountLine` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvStockCountLine` | **Role:** Transaction Line
- **Primary Key:** `ID`
- **Foreign Keys:** `(StockCountId)` -> `IvStockCountHdr(ID)`
- **Usage:** Counted physical pile lines (`IvBalLocId`) on an `IvStockCountHdr` sheet. `PhysicalQty` becomes immutable once posted; `SystemQty` is display evidence while replay-aware adjustments derive variance from historical slice state.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BalLocId` | `BalLocId` | `int` | NOT NULL | Def=`0` | The pile. The only posting identity the ADJ engine needs. |
| `CountedBy` | `CountedBy` | `nvarchar(10)` | NULL | - | Counted user ID. |
| `CountedOn` | `CountedOn` | `datetime2` | NULL | - | Date/time of counted on. |
| `ExpiryDate` | `ExpiryDate` | `datetime2` | NULL | - | Expiry date. |
| `IClassCode` | `IClassCode` | `nvarchar(10)` | NULL | - | Inventory item class code (`IvClass.IClassCode`). |
| `ICode` | `ICode` | `nvarchar(30)` | NOT NULL | - | â”€â”€ Denormalised display / slice-match columns (read from the balance at Generate) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `IStatus` | `IStatus` | `nvarchar(20)` | NOT NULL | - | Inventory stock condition status (`IvStatus.IStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`). |
| `LineNumber` | `LineNumber` | `smallint` | NOT NULL | Def=`0` | Line number. |
| `LocCode` | `LocCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `LotNo` | `LotNo` | `nvarchar(50)` | NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `PhysicalQty` | `PhysicalQty` | `decimal(18,4)` | NULL | - | Counted quantity. NULL = not counted, which excludes the line from posting. |
| `RecountCount` | `RecountCount` | `smallint` | NOT NULL | Def=`0` | Recount count. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SnapshotUnitPrice` | `SnapshotUnitPrice` | `decimal(18,4)` | NULL | - | Evidence only, never a posting input. Filled from the shared on-hand projection's `PurchasePrice`; posting resolves its own price from the locked balance. |
| `StdUom` | `StdUom` | `nvarchar(10)` | NULL | - | Standard unit of measure. |
| `StockCountId` | `StockCountId` | `int` | NOT NULL | FK, Def=`0` | FK to `IvStockCountHdr.Id`. Restrict, never cascade. (FK -> `IvStockCountHdr.ID`) |
| `SystemQty` | `SystemQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity at Generate â€” evidence, never a posting input. |
| `WHCode` | `WHCode` | `nvarchar(20)` | NULL | - | Warehouse facility code (`IvWarehouse`). |

### IvStockMaster
- **SQL Table:** `dbo.IvStockMaster` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvStockMaster` | **Role:** Master
- **Primary Key:** `CompanyCode`, `ICode`
- **Foreign Keys:** None
- **Usage:** Primary inventory item master (`ICode`) storing item descriptions, item type (`IvType`), make/buy flag (`MfgType`), class/subclass, UOMs (`StdUOM`, `PurUOM`, `SellingUOM`), stock/lot/expiry control flags, default warehouse/location, min/max stock, standard prices, GL codes, and lifecycle status (`Active`/`IsDiscontinued`). Referenced across Inventory, Sales, Purchase, Subcon, QA, and Planning/Production.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `ICode` | `ICode` | `nvarchar(30)` | NOT NULL | PK | Inventory item code (`IvStockMaster.ICode`). |
| `Barcode` | `Barcode` | `nvarchar(50)` | NULL | - | Barcode. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `Brand` | `Brand` | `nvarchar(50)` | NULL | - | Brand. |
| `Classification` | `Classification` | `nvarchar(50)` | NULL | - | LHDN MyInvois product/service classification code (`IvClassification.Code`). |
| `Color` | `Color` | `nvarchar(50)` | NULL | - | Color. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `DefLocation` | `DefLocation` | `nvarchar(10)` | NULL | - | Default/definition location. |
| `DefWarehouse` | `DefWarehouse` | `nvarchar(20)` | NULL | - | Default/definition warehouse. |
| `DiscontinuedAtUtc` | `DiscontinuedAtUtc` | `datetime2` | NULL | - | Server UTC cutover boundary written on ACTIVEâ†’DISCONTINUED and cleared on reactivation. Informational provenance only; the append-only lifecycle audit keeps the history. |
| `ExpiryControl` | `ExpiryControl` | `nvarchar(10)` | NOT NULL | Def=`NONE` | Expiry control. |
| `IClass` | `IClassCode` | `nvarchar(30)` | NULL | - | Inventory item class code (`IvClass.IClassCode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `ISubclass` | `ISubClassCode` | `nvarchar(30)` | NULL | - | Inventory item sub-class code (`IvSubClass.ISubClassCode`). |
| `IType` | `IType` | `nvarchar(20)` | NULL | - | Inventory item type code (`IvType.ITypeCode`). |
| `ImagePath` | `ImagePath` | `nvarchar(500)` | NULL | - | Image path. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `IsDiscontinued` | `IsDiscontinued` | `bit` | NOT NULL | Def=`False` | Business lifecycle flag. `true` with `IsActive` means DISCONTINUED: no new demand, existing obligations continue. `false` with `IsActive` false is an invalid state rejected by the application and the SQL CHECK constraint. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `LotControl` | `LotControl` | `bit` | NOT NULL | Def=`False` | Lot control. |
| `MaxStock` | `MaxStock` | `decimal(18,4)` | NULL | - | Maximum stock. |
| `MfgType` | `MfgType` | `nvarchar(10)` | NOT NULL | Def=`BUY` | BUY \| MAKE \| PHANTOM â€” manufacturing procurement policy (not IvType FG/RM). |
| `MinStock` | `MinStock` | `decimal(18,4)` | NULL | - | Minimum stock. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PurStdPackSize` | `PurStdPackSize` | `decimal(18,4)` | NULL | - | Pur standard pack size. |
| `PurUOM` | `PurUom` | `nvarchar(10)` | NULL | - | Default purchasing Unit of Measure (`MsUOM.UOM`). |
| `PurchaseGLCode` | `PurchaseGlCode` | `nvarchar(20)` | NULL | - | Default Purchase expense/inventory GL account code. |
| `PurchasePrice` | `PurchasePrice` | `decimal(18,6)` | NULL | - | Purchase unit price. |
| `PurchaseTaxGroup` | `PurchaseTaxGroup` | `nvarchar(20)` | NULL | - | Purchase tax group. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SellingGLCode` | `SellingGlCode` | `nvarchar(20)` | NULL | - | Default Sales revenue GL account code. |
| `SellingPrice` | `SellingPrice` | `decimal(18,4)` | NULL | - | Selling unit price. |
| `SellingUOM` | `SellingUom` | `nvarchar(10)` | NULL | - | Default selling Unit of Measure (`MsUOM.UOM`). |
| `Size` | `Size` | `nvarchar(50)` | NULL | - | Size. |
| `StdPackSize` | `StdPackSize` | `decimal(18,4)` | NULL | - | Standard pack size. |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `StockControl` | `StockControl` | `bit` | NOT NULL | Def=`True` | Stock control. |
| `TaxGroup` | `TaxGroup` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |

### IvStockMasterImage
- **SQL Table:** `dbo.IvStockMasterImage` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvStockMasterImage` | **Role:** Master Extension
- **Primary Key:** `UID`
- **Foreign Keys:** `(CompanyCode, ICode)` -> `IvStockMaster(CompanyCode, ICode)`
- **Usage:** Stores multiple image attachments/paths per stock item (`IvStockMaster`), supporting primary image selection and display ordering.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `IvStockMaster.CompanyCode`) |
| `CreatedBy` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `ICode` | `ICode` | `nvarchar(30)` | NOT NULL | FK | Inventory item code (`IvStockMaster.ICode`). (FK -> `IvStockMaster.ICode`) |
| `ImagePath` | `ImagePath` | `nvarchar(500)` | NOT NULL | - | Image path. |
| `SortOrder` | `SortOrder` | `int` | NOT NULL | Def=`0` | Sort order. |

### IvStockMasterLifecycleEvent
- **SQL Table:** `dbo.IvStockMasterLifecycleEvent` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvStockMasterLifecycleEvent` | **Role:** Audit
- **Primary Key:** `Id`
- **Foreign Keys:** None
- **Usage:** Append-only audit log of Stock Master lifecycle transitions (Activate, Deactivate, Discontinue, Reactivate). Deliberately has no FK cascade so audit evidence survives item deletion.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `ActorUserId` | `ActorUserId` | `nvarchar(10)` | NOT NULL | - | Actor user id. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CorrelationId` | `CorrelationId` | `nvarchar(64)` | NULL | - | Correlation id. |
| `ICode` | `ICode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `NewStatus` | `NewStatus` | `nvarchar(16)` | NOT NULL | - | New status. |
| `OccurredAtUtc` | `OccurredAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Occurred timestamp (UTC). |
| `OldStatus` | `OldStatus` | `nvarchar(16)` | NOT NULL | - | Old status. |
| `Reason` | `Reason` | `nvarchar(500)` | NOT NULL | - | Reason. |
| `SourceAction` | `SourceAction` | `nvarchar(20)` | NOT NULL | - | Source action. |

### IvSubClass
- **SQL Table:** `dbo.IvSubClass` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvSubClass` | **Role:** Master
- **Primary Key:** `CompanyCode`, `IClass`, `ISubClassCode`
- **Foreign Keys:** `(CompanyCode, IClass)` -> `IvClass(CompanyCode, IClassCode)`
- **Usage:** Inventory item sub-class master (`ISubclass`) nested under `IvClass` for finer item categorization.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `IvClass.CompanyCode`) |
| `IClass` | `IClassCode` | `nvarchar(30)` | NOT NULL | PK, FK | Parent inventory item class code (`IvClass.IClassCode`). (FK -> `IvClass.IClassCode`) |
| `ISubClassCode` | `ISubClassCode` | `nvarchar(30)` | NOT NULL | PK | Inventory item sub-class code. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `ISubClassName` | `ISubClassName` | `nvarchar(100)` | NULL | - | I sub class name. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### IvTrxBatch
- **SQL Table:** `dbo.IvTrxBatch` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvTrxBatch` | **Role:** Transaction Header
- **Primary Key:** `ID`
- **Foreign Keys:** None
- **Usage:** Shared inventory transaction batch header for `MR`, `CR`, `GR`, `NG`, `FG`, `PRTN`, `PADJ`, `VR`, `TR`, `IP`, `MI`, `SC`, `ADJ`, and `SP` (DO shipment). Tracks `BatchStatus` (`NEW`/`POSTED`/`CANCELLED`), posting/rollback stamps, `ForceCloseDate` (for DO force-close), and `DeletedAtUtc` soft-delete archive.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BatchNo` | `BatchNo` | `int` | NOT NULL | Def=`0` | Sequential inventory transaction batch number (`IvTrxBatch.BatchNo`). |
| `BatchStatus` | `BatchStatus` | `nvarchar(20)` | NOT NULL | - | Inventory batch lifecycle state (`NEW`, `POSTED`, `CANCELLED`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `DeleteReason` | `DeleteReason` | `nvarchar(250)` | NULL | - | Mandatory reason recorded when archiving/soft-deleting the record. |
| `DeletedAtUtc` | `DeletedAtUtc` | `datetime2` | NULL | - | Historical-delete archive stamp. Null means the batch is still operational. |
| `DeletedBy` | `DeletedBy` | `nvarchar(10)` | NULL | - | User ID that performed the soft-delete archive. |
| `ForceCloseBy` | `ForceCloseBy` | `nvarchar(10)` | NULL | - | User ID that performed the DO force-close. |
| `ForceCloseDate` | `ForceCloseDate` | `datetime2` | NULL | - | Force-close stamp (R4). Non-null marks a DO-shipment batch retained after its delivery order was force-closed; `BatchStatus` deliberately stays `POSTED` and this stamp is the tombstone. Every SP-batch mutation path must reject a batch where this is set (plan Â§5.4). |
| `ForceCloseReason` | `ForceCloseReason` | `nvarchar(250)` | NULL | - | Reason recorded for DO force-close. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PostedBy` | `PostedBy` | `nvarchar(10)` | NULL | - | User ID that posted the transaction. |
| `PostedCount` | `PostedCount` | `int` | NOT NULL | Def=`0` | Count of times this batch has been posted. |
| `PostedDate` | `PostedDate` | `datetime2` | NULL | - | Timestamp when the transaction batch/document was posted. |
| `PostingOperationId` | `PostingOperationId` | `uniqueidentifier` | NULL | - | Unique GUID correlating all ledger/history rows created by a single post operation. |
| `RefNo` | `RefNo` | `nvarchar(50)` | NULL | - | External or cross-document reference number. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `RollbackBy` | `RollbackBy` | `nvarchar(10)` | NULL | - | User ID that rolled back the transaction. |
| `RollbackCount` | `RollbackCount` | `int` | NOT NULL | Def=`0` | Count of times this batch has been rolled back. |
| `RollbackDate` | `RollbackDate` | `datetime2` | NULL | - | Timestamp when the transaction batch was rolled back. |
| `RollbackOperationId` | `RollbackOperationId` | `uniqueidentifier` | NULL | - | Unique GUID correlating all rows reversed by a single rollback operation. |
| `SourceFingerprint` | `SourceFingerprint` | `nvarchar(64)` | NULL | - | SHA-256 hex of CN stock-return snapshot for CN-generated CR batches. |
| `TrxDtTime` | `TrxDtTime` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Transaction batch date/time. |
| `TrxType` | `TrxType` | `nvarchar(20)` | NOT NULL | - | Inventory transaction type code (`MR`, `CR`, `GR`, `NG`, `FG`, `PRTN`, `PADJ`, `VR`, `TR`, `IP`, `MI`, `SC`, `ADJ`, `SP`). |
| `VendCode` | `VendCode` | `nvarchar(60)` | NULL | - | Supplier code snapshot for Misc Receipt (MR). Null for other trx types / legacy rows. |
| `VendName` | `VendName` | `nvarchar(200)` | NULL | - | Supplier name snapshot at MR save. Null for other trx types / legacy rows. |

### IvTrxBatchDetail
- **SQL Table:** `dbo.IvTrxBatchDetail` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvTrxBatchDetail` | **Role:** Transaction Line
- **Primary Key:** `ID`
- **Foreign Keys:** `(BatchId)` -> `IvTrxBatch(ID)`, `(FromBalLocId)` -> `IvBalLoc(ID)`, `(FromLotId)` -> `IvLot(ID)`, `(StockCountCostBasisId)` -> `StockCountCostBasis(Id)`, `(ToBalLocId)` -> `IvBalLoc(ID)`, `(ToLotId)` -> `IvLot(ID)`
- **Usage:** Line items belonging to an `IvTrxBatch`, capturing item, warehouse/location/lot/status (and destination slice for `TR`), quantity, UOM/base-UOM conversion, unit cost, `PriceEvidence`, and source document links (`PoNo`, `DoNo`, `InvNo`, `ProdOrderNo`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BaseUnitPrices` | `BaseUnitPrices` | `decimal(18,4)` | NULL | - | Base unit prices. |
| `BatchId` | `BatchId` | `int` | NOT NULL | FK, Def=`0` | Batch id. (FK -> `IvTrxBatch.ID`) |
| `BatchNo` | `BatchNo` | `int` | NOT NULL | Def=`0` | Sequential inventory transaction batch number (`IvTrxBatch.BatchNo`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `Cost` | `Cost` | `decimal(18,4)` | NULL | - | Cost. |
| `CostApprovedAtUtc` | `CostApprovedAtUtc` | `datetime2` | NULL | - | Cost approved timestamp (UTC). |
| `CostApprovedBy` | `CostApprovedBy` | `nvarchar(100)` | NULL | - | Cost approved user ID. |
| `CostEvidenceType` | `CostEvidenceType` | `nvarchar(30)` | NULL | - | Structured approval state for manually-originated cost evidence. |
| `CostOverrideReason` | `CostOverrideReason` | `nvarchar(250)` | NULL | - | Required when a zero-cost or manual override is approved. |
| `CostPrice` | `CostPrice` | `decimal(18,4)` | NULL | - | Cost unit price. |
| `Currency` | `Currency` | `nvarchar(3)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `DONo` | `DoNo` | `nvarchar(30)` | NULL | - | Delivery Order document number (`SaDO.DoNo`). |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`0` | Immutable source-document generation. Legacy details use revision zero. |
| `ExpiryDate` | `ExpiryDate` | `datetime2` | NULL | - | Expiry date. |
| `FrLocation` | `FrLocation` | `nvarchar(10)` | NULL | - | Fr location. |
| `FrLot` | `FrLotNo` | `nvarchar(50)` | NULL | - | Fr lot number. |
| `FrPurQty` | `FrPurQty` | `decimal(18,4)` | NULL | - | Fr pur quantity. |
| `FrPurUOM` | `FrPurUom` | `nvarchar(10)` | NULL | - | Fr pur unit of measure. |
| `FrStdQty` | `FrStdQty` | `decimal(18,4)` | NULL | - | Fr standard quantity. |
| `FrStdUOM` | `FrStdUom` | `nvarchar(10)` | NULL | - | Fr standard unit of measure. |
| `FrWarehouse` | `FrWarehouse` | `nvarchar(20)` | NULL | - | Fr warehouse. |
| `FromBalLocId` | `FromBalLocId` | `int` | NULL | FK | From balance location id. (FK -> `IvBalLoc.ID`) |
| `FromLotId` | `FromLotId` | `int` | NULL | FK | From lot id. (FK -> `IvLot.ID`) |
| `IClassCode` | `IClassCode` | `nvarchar(30)` | NULL | - | Inventory item class code (`IvClass.IClassCode`). |
| `ICode` | `ICode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `IStatus` | `IStatus` | `nvarchar(10)` | NULL | - | Inventory stock condition status (`IvStatus.IStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`). |
| `InvNo` | `InvNo` | `nvarchar(30)` | NULL | - | Invoice document number (`SaInvoice.InvNo` or `POInvoice.InvNo`). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `PO_Line_No` | `PoLineNo` | `smallint` | NULL | - | Purchase order line number. |
| `PO_No` | `PoNo` | `nvarchar(30)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PO_Rel_No` | `PoRelNo` | `smallint` | NULL | - | Purchase Order release/revision number (`0` or `1`+). |
| `PriceEvidence` | `PriceEvidence` | `nvarchar(200)` | NULL | - | Human-readable justification/evidence text for manual or overridden item cost. |
| `ProdCode` | `ProdCode` | `nvarchar(30)` | NULL | - | Finished/parent manufactured product item code (`IvStockMaster.ICode`). |
| `ProdDesc` | `ProdDesc` | `nvarchar(200)` | NULL | - | Production/product description. |
| `Reason` | `Reason` | `nvarchar(50)` | NULL | - | Required reason for Misc Receipt (MR) lines. Null for other trx types / legacy rows. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SO_Line_No` | `SoLineNo` | `smallint` | NULL | - | Sales order line number. |
| `SO_No` | `SoNo` | `nvarchar(30)` | NULL | - | Sales Order document number (`SaSO.SoNo`). |
| `StockCountCostBasisId` | `StockCountCostBasisId` | `bigint` | NULL | FK | Stock count cost basis id. (FK -> `StockCountCostBasis.Id`) |
| `ToBalLocId` | `ToBalLocId` | `int` | NULL | FK | To balance location id. (FK -> `IvBalLoc.ID`) |
| `ToLocation` | `ToLocation` | `nvarchar(10)` | NULL | - | To location. |
| `ToLotId` | `ToLotId` | `int` | NULL | FK | To lot id. (FK -> `IvLot.ID`) |
| `ToLot` | `ToLotNo` | `nvarchar(50)` | NULL | - | To lot number. |
| `ToPurQty` | `ToPurQty` | `decimal(18,4)` | NULL | - | To pur quantity. |
| `ToPurUOM` | `ToPurUom` | `nvarchar(10)` | NULL | - | To pur unit of measure. |
| `ToStdQty` | `ToStdQty` | `decimal(18,4)` | NULL | - | To standard quantity. |
| `ToStdUOM` | `ToStdUom` | `nvarchar(10)` | NULL | - | To standard unit of measure. |
| `ToWarehouse` | `ToWarehouse` | `nvarchar(20)` | NULL | - | To warehouse. |
| `TrxLineNo` | `TrxLineNo` | `smallint` | NOT NULL | Def=`0` | Transaction line number. |
| `TrxType` | `TrxType` | `nvarchar(20)` | NOT NULL | - | Inventory transaction type code (`MR`, `CR`, `GR`, `NG`, `FG`, `PRTN`, `PADJ`, `VR`, `TR`, `IP`, `MI`, `SC`, `ADJ`, `SP`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NULL | - | Unit selling or purchase price. |

### IvTrxHistory
- **SQL Table:** `dbo.IvTrxHistory` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvTrxHistory` | **Role:** Transaction Ledger
- **Primary Key:** `ID`
- **Foreign Keys:** `(FromBalLocId)` -> `IvBalLoc(ID)`, `(FromLotId)` -> `IvLot(ID)`, `(ReversesHistoryID)` -> `IvTrxHistory(ID)`, `(StockCountCostBasisId)` -> `StockCountCostBasis(Id)`, `(ToBalLocId)` -> `IvBalLoc(ID)`, `(ToLotId)` -> `IvLot(ID)`, `(CompanyCode, BranchCode, StockPostingID)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Posted stock movement history ledger (`IvTrxHistory`). Records each posted physical/operational movement with `TrxType`, slice details, signed/unsigned quantities, `Generation` / reversal linkage, `PostingOperationId`, and source document references (`PoNo`, `DoNo`, `InvNo`, `ProdOrderNo`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `asNowCost` | `AsNowCost` | `decimal(18,4)` | NULL | - | As now cost. |
| `BaseUnitPrices` | `BaseUnitPrices` | `decimal(18,4)` | NULL | - | Base unit prices. |
| `BatchNo` | `BatchNo` | `int` | NOT NULL | Def=`0` | Sequential inventory transaction batch number (`IvTrxBatch.BatchNo`). |
| `BatchStatus` | `BatchStatus` | `nvarchar(20)` | NOT NULL | - | Inventory batch lifecycle state (`NEW`, `POSTED`, `CANCELLED`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockPosting.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockPosting.CompanyCode`) |
| `Cost` | `Cost` | `decimal(18,4)` | NULL | - | Cost. |
| `CostApprovedAtUtc` | `CostApprovedAtUtc` | `datetime2` | NULL | - | Cost approved timestamp (UTC). |
| `CostApprovedBy` | `CostApprovedBy` | `nvarchar(100)` | NULL | - | Cost approved user ID. |
| `CostEvidenceType` | `CostEvidenceType` | `nvarchar(30)` | NULL | - | Immutable structured approval state carried from the posted batch detail. |
| `CostOverrideReason` | `CostOverrideReason` | `nvarchar(250)` | NULL | - | Cost override reason. |
| `CostPrice` | `CostPrice` | `decimal(18,4)` | NULL | - | Cost unit price. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `DONo` | `DoNo` | `nvarchar(30)` | NULL | - | Delivery Order document number (`SaDO.DoNo`). |
| `DocumentRevision` | `DocumentRevision` | `int` | NULL | - | Revision number of the source document. |
| `EntryRole` | `EntryRole` | `nvarchar(20)` | NULL | - | Entry role. |
| `EvidenceBaseQty` | `EvidenceBaseQty` | `decimal(18,4)` | NULL | - | Evidence base quantity. |
| `EvidenceBaseUom` | `EvidenceBaseUom` | `nvarchar(10)` | NULL | - | Evidence base unit of measure. |
| `ExactTransferredValue` | `ExactTransferredValue` | `decimal(19,6)` | NULL | - | Exact Production-to-Inventory value is independent of rounded unit prices. Null preserves legacy semantics. |
| `FrLocation` | `FrLocation` | `nvarchar(10)` | NULL | - | Fr location. |
| `FrLot` | `FrLotNo` | `nvarchar(50)` | NULL | - | Fr lot number. |
| `FrPurQty` | `FrPurQty` | `decimal(18,4)` | NULL | - | Fr pur quantity. |
| `FrPurUOM` | `FrPurUom` | `nvarchar(10)` | NULL | - | Fr pur unit of measure. |
| `FrStdQty` | `FrStdQty` | `decimal(18,4)` | NULL | - | Fr standard quantity. |
| `FrStdUOM` | `FrStdUom` | `nvarchar(10)` | NULL | - | Fr standard unit of measure. |
| `FrWarehouse` | `FrWarehouse` | `nvarchar(20)` | NULL | - | Fr warehouse. |
| `FromBalLocId` | `FromBalLocId` | `int` | NULL | FK | From balance location id. (FK -> `IvBalLoc.ID`) |
| `FromLotId` | `FromLotId` | `int` | NULL | FK | From lot id. (FK -> `IvLot.ID`) |
| `ICode` | `ICode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `IStatus` | `IStatus` | `nvarchar(10)` | NULL | - | Inventory stock condition status (`IvStatus.IStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`). |
| `InvNo` | `InvNo` | `nvarchar(30)` | NULL | - | Invoice document number (`SaInvoice.InvNo` or `POInvoice.InvNo`). |
| `LedgerEpochID` | `LedgerEpochId` | `bigint` | NULL | - | FK/reference to the active `StockLedgerEpoch`. |
| `LedgerVersion` | `LedgerVersion` | `tinyint` | NULL | - | V2 rows are append-only; these fields are null on legacy history. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PO_Line_No` | `PoLineNo` | `smallint` | NULL | - | Purchase order line number. |
| `PO_No` | `PoNo` | `nvarchar(30)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PO_Rel_No` | `PoRelNo` | `smallint` | NULL | - | Purchase Order release/revision number (`0` or `1`+). |
| `PostingLineNo` | `PostingLineNo` | `int` | NULL | - | 1-based line number within a `StockPosting`. |
| `PriceEvidence` | `PriceEvidence` | `nvarchar(200)` | NULL | - | Human-readable justification/evidence text for manual or overridden item cost. |
| `ProdCode` | `ProdCode` | `nvarchar(30)` | NULL | - | Finished/parent manufactured product item code (`IvStockMaster.ICode`). |
| `ProdDesc` | `ProdDesc` | `nvarchar(200)` | NULL | - | Production/product description. |
| `RefNo` | `RefNo` | `nvarchar(50)` | NULL | - | External or cross-document reference number. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `ReversesHistoryID` | `ReversesHistoryId` | `int` | NULL | FK | Reverses history id. (FK -> `IvTrxHistory.ID`) |
| `SO_Line_No` | `SoLineNo` | `smallint` | NULL | - | Sales order line number. |
| `SO_No` | `SoNo` | `nvarchar(30)` | NULL | - | Sales Order document number (`SaSO.SoNo`). |
| `StockCountCostBasisId` | `StockCountCostBasisId` | `bigint` | NULL | FK | Stock count cost basis id. (FK -> `StockCountCostBasis.Id`) |
| `StockPostingID` | `StockPostingId` | `bigint` | NULL | FK | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |
| `ToBalLocId` | `ToBalLocId` | `int` | NULL | FK | To balance location id. (FK -> `IvBalLoc.ID`) |
| `ToLocation` | `ToLocation` | `nvarchar(10)` | NULL | - | To location. |
| `ToLotId` | `ToLotId` | `int` | NULL | FK | To lot id. (FK -> `IvLot.ID`) |
| `ToLot` | `ToLotNo` | `nvarchar(50)` | NULL | - | To lot number. |
| `ToPurQty` | `ToPurQty` | `decimal(18,4)` | NULL | - | To pur quantity. |
| `ToPurUOM` | `ToPurUom` | `nvarchar(10)` | NULL | - | To pur unit of measure. |
| `ToStdQty` | `ToStdQty` | `decimal(18,4)` | NULL | - | To standard quantity. |
| `ToStdUOM` | `ToStdUom` | `nvarchar(10)` | NULL | - | To standard unit of measure. |
| `ToWarehouse` | `ToWarehouse` | `nvarchar(20)` | NULL | - | To warehouse. |
| `TrxDtTime` | `TrxDtTime` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Transaction batch date/time. |
| `TrxLineNo` | `TrxLineNo` | `smallint` | NOT NULL | Def=`0` | Transaction line number. |
| `TrxType` | `TrxType` | `nvarchar(20)` | NOT NULL | - | Inventory transaction type code (`MR`, `CR`, `GR`, `NG`, `FG`, `PRTN`, `PADJ`, `VR`, `TR`, `IP`, `MI`, `SC`, `ADJ`, `SP`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NULL | - | Unit selling or purchase price. |
| `ValuationStatus` | `ValuationStatus` | `nvarchar(20)` | NULL | - | Valuation status. |

### IvType
- **SQL Table:** `dbo.IvType` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvType` | **Role:** Master
- **Primary Key:** `ID`
- **Foreign Keys:** None
- **Usage:** Inventory item type master (`IType`, e.g., Raw Material, Finished Goods, Packaging, Consumable).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `KeepStock` | `KeepStock` | `bit` | NOT NULL | Def=`True` | Keep stock. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `TypeCode` | `TypeCode` | `nvarchar(20)` | NOT NULL | - | Type code. |
| `TypeDesc` | `TypeDesc` | `nvarchar(200)` | NULL | - | Type description. |
| `TypeName` | `TypeName` | `nvarchar(100)` | NULL | - | Type name. |

### IvWarehouse
- **SQL Table:** `dbo.IvWarehouse` | **Entity:** `ErpWeb.Model.Entities.Inventory.IvWarehouse` | **Role:** Master
- **Primary Key:** `CompanyCode`, `BranchCode`, `WarehouseCode`
- **Foreign Keys:** None
- **Usage:** Warehouse master (`WarehouseCode`) defining storage facilities, warehouse type, address, and active status per company/branch.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | PK | Branch / site identifier within the company. |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(20)` | NOT NULL | PK | Warehouse identifier code. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `WarehouseDesc` | `WarehouseDesc` | `nvarchar(100)` | NULL | - | Warehouse name/description. |
| `WarehouseRemark` | `WarehouseRemark` | `nvarchar(250)` | NULL | - | Warehouse remark. |
| `WarehouseType` | `WarehouseType` | `nvarchar(20)` | NULL | - | Warehouse type. |

### MsLHDNUOM
- **SQL Table:** `dbo.MsLHDNUOM` | **Entity:** `ErpWeb.Model.Entities.Inventory.MsLhdnUom` | **Role:** Reference
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Global LHDN MyInvois UNECE unit-of-measure code list (shared across all tenants; no `CompanyCode`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `Code` | `Code` | `nvarchar(3)` | NULL | - | UNECE Recommendation 20 unit code (for example `H87`, `KGM`, `C62`). |
| `Measurement` | `Measurement` | `nvarchar(250)` | NULL | - | Human-readable measurement, for example "piece" or "kilogram". |

### MsUOM
- **SQL Table:** `dbo.MsUOM` | **Entity:** `ErpWeb.Model.Entities.Inventory.MsUom` | **Role:** Master
- **Primary Key:** `CompanyCode`, `UOMCode`
- **Foreign Keys:** None
- **Usage:** Unit of Measure master (`UOM`) mapping internal UOM codes to LHDN MyInvois UNECE UOM codes (`UNECE_UOM`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `UOMCode` | `UomCode` | `nvarchar(10)` | NOT NULL | PK | Unit of measure code. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `UNECE_UOM` | `UneceUom` | `nvarchar(10)` | NULL | - | LHDN MyInvois UNECE UOM code (`MsLHDNUOM.Code`). |
| `UOMDesc` | `UomDesc` | `nvarchar(100)` | NULL | - | Unit of measure description. |

### ItemStandardCostRevision
- **SQL Table:** `dbo.ItemStandardCostRevision` | **Entity:** `ErpWeb.Model.Entities.StockLedger.ItemStandardCostRevision` | **Role:** Master / Costing
- **Primary Key:** `Id`
- **Foreign Keys:** None
- **Usage:** Effective-dated approved Standard Cost per company/branch/item. Revisions are append-only evidence and never rewrite already-posted valuation facts.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `ApprovedAtUtc` | `ApprovedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Approved timestamp (UTC). |
| `ApprovedBy` | `ApprovedBy` | `nvarchar(100)` | NOT NULL | - | Approved user ID. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `EffectiveFrom` | `EffectiveFrom` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Date/time of effective from. |
| `EffectiveTo` | `EffectiveTo` | `date` | NULL | - | Date/time of effective to. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `LabourCost` | `LabourCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Labour cost. |
| `MachineCost` | `MachineCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Machine cost. |
| `MaterialCost` | `MaterialCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Material cost. |
| `OverheadCost` | `OverheadCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Overhead cost. |
| `Reason` | `Reason` | `nvarchar(250)` | NULL | - | Reason. |
| `Revision` | `Revision` | `int` | NOT NULL | Def=`0` | Revision. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `SubcontractCost` | `SubcontractCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Subcontract cost. |
| `TotalStandardCost` | `TotalStandardCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Total standard cost. |

### StockCostPolicyRevision
- **SQL Table:** `dbo.StockCostPolicyRevision` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockCostPolicyRevision` | **Role:** Configuration
- **Primary Key:** `Id`
- **Foreign Keys:** None
- **Usage:** Effective-dated financial costing policy per company/branch (`CostingMethod`, e.g., Weighted Average / FIFO / Standard). Append-only once sealed periods exist.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `ApprovedAtUtc` | `ApprovedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Approved timestamp (UTC). |
| `ApprovedBy` | `ApprovedBy` | `nvarchar(100)` | NOT NULL | - | Approved user ID. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CostMethod` | `CostMethod` | `nvarchar(30)` | NOT NULL | - | Cost method. |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `EffectiveFrom` | `EffectiveFrom` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Date/time of effective from. |
| `EffectiveTo` | `EffectiveTo` | `date` | NULL | - | Date/time of effective to. |
| `Reason` | `Reason` | `nvarchar(250)` | NULL | - | Reason. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |

### StockCostState
- **SQL Table:** `dbo.StockCostState` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockCostState` | **Role:** Live Cost State
- **Primary Key:** `Id`
- **Foreign Keys:** `(LastValuationFactId)` -> `StockValuationFact(Id)`
- **Usage:** Current moving-weighted-average financial cost pool state per `CompanyCode + BranchCode + ItemCode` (`OnHandQty`, `TotalCost`, `AverageUnitCost`, `LastPostingId`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `AverageUnitCost` | `AverageUnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Current moving-weighted-average unit cost. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CostMethod` | `CostMethod` | `nvarchar(30)` | NOT NULL | - | Cost method. |
| `CurrentUnitCost` | `CurrentUnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Current informational unit cost for the active financial method. This is deliberately separate from `AverageUnitCost` so FIFO and STANDARD can expose their own current cost semantics without changing the legacy WAC column. |
| `InventoryValue` | `InventoryValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Inventory value. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `LastPostingSequence` | `LastPostingSequence` | `bigint` | NOT NULL | Def=`0` | Last posting sequence. |
| `LastValuationFactId` | `LastValuationFactId` | `bigint` | NULL | FK | Last valuation fact id. (FK -> `StockValuationFact.Id`) |
| `OnHandBaseQty` | `OnHandBaseQty` | `decimal(19,6)` | NOT NULL | Def=`0` | On hand base quantity. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### StockCountCostBasis
- **SQL Table:** `dbo.StockCountCostBasis` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockCountCostBasis` | **Role:** Ledger Evidence
- **Primary Key:** `Id`
- **Foreign Keys:** `(StandardCostRevisionId)` -> `ItemStandardCostRevision(Id)`, `(StockCountLineId)` -> `IvStockCountLine(ID)`
- **Usage:** Immutable cost authority captured when a physical stock count (`IvStockCountHdr`) is first posted, preserving cost consistency across rollback/re-post.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CostApprovedAtUtc` | `CostApprovedAtUtc` | `datetime2(7)` | NULL | - | Cost approved timestamp (UTC). |
| `CostApprovedBy` | `CostApprovedBy` | `nvarchar(100)` | NULL | - | Cost approved user ID. |
| `CostBasisHash` | `CostBasisHash` | `char(64)` | NULL | - | Cost basis cryptographic hash. |
| `CostBasisKind` | `CostBasisKind` | `nvarchar(30)` | NOT NULL | - | Cost basis kind. |
| `CostBasisWatermark` | `CostBasisWatermark` | `bigint` | NULL | - | Cost basis watermark. |
| `CostEvidenceType` | `CostEvidenceType` | `nvarchar(30)` | NULL | - | Cost evidence type. |
| `CostOverrideReason` | `CostOverrideReason` | `nvarchar(250)` | NULL | - | Cost override reason. |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `FrozenFallbackUnitCost` | `FrozenFallbackUnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Frozen fallback unit cost. |
| `StandardCostRevisionId` | `StandardCostRevisionId` | `bigint` | NULL | FK | Standard cost revision id. (FK -> `ItemStandardCostRevision.Id`) |
| `StockCountLineId` | `StockCountLineId` | `int` | NOT NULL | FK, Def=`0` | Stock count line id. (FK -> `IvStockCountLine.ID`) |

### StockCountReplayGeneration
- **SQL Table:** `dbo.StockCountReplayGeneration` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockCountReplayGeneration` | **Role:** Ledger Evidence
- **Primary Key:** `Id`
- **Foreign Keys:** `(AdjustmentHistoryId)` -> `IvTrxHistory(ID)`, `(ReversalHistoryId)` -> `IvTrxHistory(ID)`, `(StockCountLineId)` -> `IvStockCountLine(ID)`, `(CompanyCode, BranchCode, AnchorPostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`, `(CompanyCode, BranchCode, WritePostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`, `(CompanyCode, BranchCode, StockCountLineId, PreviousGenerationId)` -> `StockCountReplayGeneration(CompanyCode, BranchCode, StockCountLineId, Id)`
- **Usage:** Append-only adjustment generation for one counted pile during historical replay (`AnchorPostingId`, `AdjustmentBatchNo`, `AdjustmentHistoryId`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `AdjustmentBatchNo` | `AdjustmentBatchNo` | `int` | NULL | - | Adjustment batch number. |
| `AdjustmentHistoryId` | `AdjustmentHistoryId` | `int` | NULL | FK | Adjustment history id. (FK -> `IvTrxHistory.ID`) |
| `AnchorPostingId` | `AnchorPostingId` | `bigint` | NOT NULL | FK, Def=`0` | Anchor posting id. (FK -> `StockPosting.Id`) |
| `AnchorPostingSequence` | `AnchorPostingSequence` | `bigint` | NOT NULL | Def=`0` | Anchor posting sequence. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockPosting.BranchCode`; FK -> `StockPosting.BranchCode`; FK -> `StockCountReplayGeneration.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockPosting.CompanyCode`; FK -> `StockPosting.CompanyCode`; FK -> `StockCountReplayGeneration.CompanyCode`) |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `EffectiveAt` | `EffectiveAt` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Effective chronological timestamp used for ledger ordering. |
| `IsRemoval` | `IsRemoval` | `bit` | NOT NULL | Def=`False` | Flag indicating whether removal. |
| `PreviousGenerationId` | `PreviousGenerationId` | `bigint` | NULL | FK | Previous generation id. (FK -> `StockCountReplayGeneration.Id`) |
| `ReversalBatchNo` | `ReversalBatchNo` | `int` | NULL | - | Reversal batch number. |
| `ReversalHistoryId` | `ReversalHistoryId` | `int` | NULL | FK | Reversal history id. (FK -> `IvTrxHistory.ID`) |
| `SignedAdjustmentQty` | `SignedAdjustmentQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Signed adjustment quantity. |
| `StockCountLineId` | `StockCountLineId` | `int` | NOT NULL | FK, Def=`0` | Stock count line id. (FK -> `IvStockCountLine.ID`; FK -> `StockCountReplayGeneration.StockCountLineId`) |
| `WritePostingId` | `WritePostingId` | `bigint` | NOT NULL | FK, Def=`0` | Write posting id. (FK -> `StockPosting.Id`) |

### StockFifoLayer
- **SQL Table:** `dbo.StockFifoLayer` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockFifoLayer` | **Role:** Ledger Layer
- **Primary Key:** `Id`
- **Foreign Keys:** `(OriginStockPostingId)` -> `StockPosting(Id)`, `(OriginValuationFactId)` -> `StockValuationFact(Id)`
- **Usage:** Financial FIFO receipt layer pooled by `CompanyCode + BranchCode + ItemCode` (`OriginalQty`, `RemainingQty`, `UnitCost`, `RemainingValue`). Warehouse/lot fields are provenance only.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `AccumulatedAdjustment` | `AccumulatedAdjustment` | `decimal(19,6)` | NOT NULL | Def=`0` | Accumulated adjustment. |
| `BaseUom` | `BaseUom` | `nvarchar(10)` | NOT NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CurrentUnitCost` | `CurrentUnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Current unit cost. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `LotId` | `LotId` | `int` | NULL | - | Lot id. |
| `LotNo` | `LotNo` | `nvarchar(50)` | NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `OriginStockPostingId` | `OriginStockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | Origin stock posting id. (FK -> `StockPosting.Id`) |
| `OriginValuationFactId` | `OriginValuationFactId` | `bigint` | NOT NULL | FK, Def=`0` | Origin valuation fact id. (FK -> `StockValuationFact.Id`) |
| `OriginalQty` | `OriginalQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Original quantity. |
| `OriginalValue` | `OriginalValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Original value. |
| `ReceiptEffectiveAt` | `ReceiptEffectiveAt` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Receipt effective timestamp. |
| `RemainingQty` | `RemainingQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Remaining quantity. |
| `RemainingValue` | `RemainingValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Remaining value. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SourceDocumentLine` | `SourceDocumentLine` | `nvarchar(50)` | NULL | - | Source document line. |
| `SourceDocumentNo` | `SourceDocumentNo` | `nvarchar(50)` | NOT NULL | - | Originating document number. |
| `SourceDocumentType` | `SourceDocumentType` | `nvarchar(40)` | NOT NULL | - | Originating document type code. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(20)` | NULL | - | Warehouse facility code (`IvWarehouse`). |

### StockFifoLayerConsumption
- **SQL Table:** `dbo.StockFifoLayerConsumption` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockFifoLayerConsumption` | **Role:** Ledger Fact
- **Primary Key:** `Id`
- **Foreign Keys:** `(FifoLayerId)` -> `StockFifoLayer(Id)`, `(IssueValuationFactId)` -> `StockValuationFact(Id)`, `(ReversesConsumptionId)` -> `StockFifoLayerConsumption(Id)`
- **Usage:** Immutable allocation linking a FIFO outbound issue (`StockValuationFact`) to the exact `StockFifoLayer` consumed and its quantity/value.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `ConsumedQty` | `ConsumedQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Consumed quantity. |
| `ConsumedValue` | `ConsumedValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Consumed value. |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `FifoLayerId` | `FifoLayerId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `StockFifoLayer.Id`. (FK -> `StockFifoLayer.Id`) |
| `IssueValuationFactId` | `IssueValuationFactId` | `bigint` | NOT NULL | FK, Def=`0` | Issue valuation fact id. (FK -> `StockValuationFact.Id`) |
| `ReversesConsumptionId` | `ReversesConsumptionId` | `bigint` | NULL | FK | Reverses consumption id. (FK -> `StockFifoLayerConsumption.Id`) |
| `SplitOrdinal` | `SplitOrdinal` | `int` | NOT NULL | Def=`0` | 1-based ordinal when a posting line splits across multiple cost layers/slices. |

### StockFifoReversedIssueGeneration
- **SQL Table:** `dbo.StockFifoReversedIssueGeneration` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockFifoReversedIssueGeneration` | **Role:** Ledger Fact
- **Primary Key:** `Id`
- **Foreign Keys:** `(IssueHistoryId)` -> `IvTrxHistory(ID)`, `(IssueMovementId)` -> `PrProductionBalLotMovement(UID)`, `(PreviousGenerationId)` -> `StockFifoReversedIssueGeneration(Id)`, `(ReversalHistoryId)` -> `IvTrxHistory(ID)`, `(ReversalMovementId)` -> `PrProductionBalLotMovement(UID)`, `(CompanyCode, BranchCode, ReplayRunId)` -> `StockReplayRun(CompanyCode, BranchCode, Id)`, `(CompanyCode, BranchCode, ReplayStockPostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Append-only effective allocation generation for a Production issue whose original issue and reversal are sealed, superseding prior allocation without double-reversing.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BaseQty` | `BaseQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockReplayRun.BranchCode`; FK -> `StockPosting.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockReplayRun.CompanyCode`; FK -> `StockPosting.CompanyCode`) |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `IssueHistoryId` | `IssueHistoryId` | `int` | NOT NULL | FK, Def=`0` | Issue history id. (FK -> `IvTrxHistory.ID`) |
| `IssueMovementId` | `IssueMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Issue movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `PreviousGenerationId` | `PreviousGenerationId` | `bigint` | NULL | FK | Previous generation id. (FK -> `StockFifoReversedIssueGeneration.Id`) |
| `ReplayRunId` | `ReplayRunId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `StockReplayRun.Id`. (FK -> `StockReplayRun.Id`) |
| `ReplayStockPostingId` | `ReplayStockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | Replay stock posting id. (FK -> `StockPosting.Id`) |
| `ReversalHistoryId` | `ReversalHistoryId` | `int` | NOT NULL | FK, Def=`0` | Reversal history id. (FK -> `IvTrxHistory.ID`) |
| `ReversalMovementId` | `ReversalMovementId` | `bigint` | NOT NULL | FK, Def=`0` | Reversal movement id. (FK -> `PrProductionBalLotMovement.UID`) |
| `SplitHash` | `SplitHash` | `char(64)` | NOT NULL | - | Split cryptographic hash. |
| `TotalCost` | `TotalCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Total accumulated cost value. |

### StockFifoReversedIssueSplit
- **SQL Table:** `dbo.StockFifoReversedIssueSplit` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockFifoReversedIssueSplit` | **Role:** Ledger Fact
- **Primary Key:** `Id`
- **Foreign Keys:** `(FifoLayerId)` -> `StockFifoLayer(Id)`, `(CompanyCode, BranchCode, GenerationId)` -> `StockFifoReversedIssueGeneration(CompanyCode, BranchCode, Id)`
- **Usage:** Individual layer split line belonging to a `StockFifoReversedIssueGeneration`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockFifoReversedIssueGeneration.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockFifoReversedIssueGeneration.CompanyCode`) |
| `ConsumedQty` | `ConsumedQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Consumed quantity. |
| `ConsumedValue` | `ConsumedValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Consumed value. |
| `FifoLayerId` | `FifoLayerId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `StockFifoLayer.Id`. (FK -> `StockFifoLayer.Id`) |
| `GenerationId` | `GenerationId` | `bigint` | NOT NULL | FK, Def=`0` | Generation id. (FK -> `StockFifoReversedIssueGeneration.Id`) |
| `SplitOrdinal` | `SplitOrdinal` | `int` | NOT NULL | Def=`0` | 1-based ordinal when a posting line splits across multiple cost layers/slices. |

### StockLedgerEpoch
- **SQL Table:** `dbo.StockLedgerEpoch` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockLedgerEpoch` | **Role:** Ledger Control
- **Primary Key:** `Id`
- **Foreign Keys:** None
- **Usage:** Defines the active V2 Stock Ledger cutover epoch per company/branch (`IsActive`, `ActivatedAtUtc`, `CutoffDate`). Separates legacy history from sealed V2 ledger accounting.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `ActivatedAtUtc` | `ActivatedAtUtc` | `datetime2(7)` | NULL | - | Activated timestamp (UTC). |
| `ActivatedBy` | `ActivatedBy` | `nvarchar(100)` | NULL | - | Activated user ID. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CutoverPostingSequence` | `CutoverPostingSequence` | `bigint` | NOT NULL | Def=`0` | Cutover posting sequence. |
| `EffectiveFrom` | `EffectiveFrom` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Date/time of effective from. |
| `MigrationBatchId` | `MigrationBatchId` | `uniqueidentifier` | NOT NULL | Def=`00000000-0000-0000-0000-000000000000` | Migration batch id. |
| `ReconciliationManifestHash` | `ReconciliationManifestHash` | `char(64)` | NOT NULL | - | Reconciliation manifest cryptographic hash. |
| `Status` | `Status` | `nvarchar(10)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `Version` | `Version` | `int` | NOT NULL | Def=`0` | Version / revision number. |

### StockPeriodSnapshotHdr
- **SQL Table:** `dbo.StockPeriodSnapshotHdr` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockPeriodSnapshotHdr` | **Role:** Period Close Header
- **Primary Key:** `Id`
- **Foreign Keys:** `(CompanyCode, BranchCode, LedgerEpochId)` -> `StockLedgerEpoch(CompanyCode, BranchCode, Id)`
- **Usage:** Immutable quantity-close snapshot header captured at a sealed branch posting watermark (`StockPeriodSnapshotHdr`). Quantity-only; valuation lives in `StockValuationPeriodSnapshot*`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockLedgerEpoch.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockLedgerEpoch.CompanyCode`) |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `LedgerEpochId` | `LedgerEpochId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the active `StockLedgerEpoch`. (FK -> `StockLedgerEpoch.Id`) |
| `PeriodKey` | `PeriodKey` | `char(7)` | NOT NULL | - | Accounting period key (`YYYY-MM`). |
| `PostingSequenceWatermark` | `PostingSequenceWatermark` | `bigint` | NOT NULL | Def=`0` | Posting sequence watermark. |
| `QuantityStatus` | `QuantityStatus` | `nvarchar(20)` | NOT NULL | - | Quantity status. |
| `Revision` | `Revision` | `int` | NOT NULL | Def=`0` | Revision. |
| `SourceDataHash` | `SourceDataHash` | `char(64)` | NOT NULL | - | Source data cryptographic hash. |

### StockPeriodSnapshotLine
- **SQL Table:** `dbo.StockPeriodSnapshotLine` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockPeriodSnapshotLine` | **Role:** Period Close Snapshot
- **Primary Key:** `Id`
- **Foreign Keys:** `(HeaderId)` -> `StockPeriodSnapshotHdr(Id)`
- **Usage:** Versioned quantity-only closing balance line per item/slice under `StockPeriodSnapshotHdr`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BaseQty` | `BaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BaseUom` | `BaseUom` | `nvarchar(10)` | NOT NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `HeaderId` | `HeaderId` | `bigint` | NOT NULL | FK, Def=`0` | Header id. (FK -> `StockPeriodSnapshotHdr.Id`) |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `LedgerArea` | `LedgerArea` | `nvarchar(10)` | NOT NULL | - | Ledger area. |
| `StockIdentity` | `StockIdentity` | `nvarchar(250)` | NOT NULL | - | Stock identity. |

### StockPosting
- **SQL Table:** `dbo.StockPosting` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockPosting` | **Role:** Ledger Header
- **Primary Key:** `Id`
- **Foreign Keys:** `(CompanyCode, BranchCode, LedgerEpochId)` -> `StockLedgerEpoch(CompanyCode, BranchCode, Id)`, `(CompanyCode, BranchCode, ReversesPostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Immutable V2 stock posting root envelope (`PostingSequence`, `CommandType`, `SourceModule`, `SourceDocumentType`, `SourceDocumentNo`, `DocumentRevision`, `PostingRole`, `BusinessDate`, `PeriodKey`, `ReversesPostingId`, `SealedAtUtc`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockLedgerEpoch.BranchCode`; FK -> `StockPosting.BranchCode`) |
| `BusinessDate` | `BusinessDate` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Effective accounting/business date of the transaction. |
| `CommandType` | `CommandType` | `nvarchar(40)` | NOT NULL | - | Command type. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockLedgerEpoch.CompanyCode`; FK -> `StockPosting.CompanyCode`) |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`0` | Revision number of the source document. |
| `EffectiveAt` | `EffectiveAt` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Effective chronological timestamp used for ledger ordering. |
| `LedgerEpochId` | `LedgerEpochId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the active `StockLedgerEpoch`. (FK -> `StockLedgerEpoch.Id`) |
| `PeriodKey` | `PeriodKey` | `char(7)` | NOT NULL | - | Accounting period key (`YYYY-MM`). |
| `PostedAtUtc` | `PostedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the posting occurred. |
| `PostedBy` | `PostedBy` | `nvarchar(100)` | NOT NULL | - | User ID that posted the transaction. |
| `PostingRole` | `PostingRole` | `nvarchar(20)` | NOT NULL | - | Role of this posting (`PRIMARY`, `REVERSAL`, `RESTATEMENT`, `REPLAY`). |
| `PostingSequence` | `PostingSequence` | `bigint` | NOT NULL | Def=`0` | Monotonic branch-level sequence number assigned at stock posting. |
| `ProductionPostingLinkId` | `ProductionPostingLinkId` | `bigint` | NULL | - | Production posting link id. |
| `ReasonCode` | `ReasonCode` | `nvarchar(40)` | NULL | - | Reason code. |
| `ReasonText` | `ReasonText` | `nvarchar(500)` | NULL | - | Reason text. |
| `RequestFingerprint` | `RequestFingerprint` | `char(64)` | NOT NULL | - | Request fingerprint. |
| `RequestId` | `RequestId` | `uniqueidentifier` | NOT NULL | Def=`00000000-0000-0000-0000-000000000000` | Idempotency GUID preventing duplicate command execution. |
| `ReversesPostingId` | `ReversesPostingId` | `bigint` | NULL | FK | Self-referencing FK to the `StockPosting` reversed by this row. (FK -> `StockPosting.Id`) |
| `SealedAtUtc` | `SealedAtUtc` | `datetime2(7)` | NULL | - | UTC timestamp when the posting was sealed in the stock ledger. |
| `SourceDocumentId` | `SourceDocumentId` | `nvarchar(64)` | NOT NULL | - | Originating document internal key/ID. |
| `SourceDocumentNo` | `SourceDocumentNo` | `nvarchar(50)` | NOT NULL | - | Originating document number. |
| `SourceDocumentType` | `SourceDocumentType` | `nvarchar(40)` | NOT NULL | - | Originating document type code. |
| `SourceModule` | `SourceModule` | `nvarchar(20)` | NOT NULL | - | Originating ERP module name (e.g., `INVENTORY`, `SALES`, `PURCHASE`, `PRODUCTION`). |
| `SourceSnapshotHash` | `SourceSnapshotHash` | `char(64)` | NOT NULL | - | Source point-in-time snapshot cryptographic hash. |
| `SourceSnapshotJson` | `SourceSnapshotJson` | `nvarchar(max)` | NOT NULL | - | Source point-in-time snapshot JSON payload. |
| `SourceSnapshotSchemaVersion` | `SourceSnapshotSchemaVersion` | `int` | NOT NULL | Def=`0` | Source point-in-time snapshot schema version. |

### StockPostingBranchSequence
- **SQL Table:** `dbo.StockPostingBranchSequence` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockPostingBranchSequence` | **Role:** Ledger Control
- **Primary Key:** `CompanyCode`, `BranchCode`
- **Foreign Keys:** None
- **Usage:** Per-company/branch monotonic sequence generator (`NextPostingSequence`) ensuring deterministic chronological ordering under `BranchStockTransactionLock`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | PK | Branch / site identifier within the company. |
| `LastSequence` | `LastSequence` | `bigint` | NOT NULL | Def=`0` | Last sequence. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `UpdatedAtUtc` | `UpdatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Updated timestamp (UTC). |

### StockReplayEffect
- **SQL Table:** `dbo.StockReplayEffect` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockReplayEffect` | **Role:** Audit / Replay
- **Primary Key:** `Id`
- **Foreign Keys:** `(CompanyCode, BranchCode, BusinessOwnerPostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`, `(CompanyCode, BranchCode, ReplayRunId)` -> `StockReplayRun(CompanyCode, BranchCode, Id)`, `(CompanyCode, BranchCode, RootStockPostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Line-level record naming each business entity/owner corrected during a `StockReplayRun`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `AffectedEntityId` | `AffectedEntityId` | `bigint` | NOT NULL | Def=`0` | Affected entity id. |
| `AffectedEntityType` | `AffectedEntityType` | `nvarchar(40)` | NOT NULL | - | Affected entity type. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockPosting.BranchCode`; FK -> `StockReplayRun.BranchCode`; FK -> `StockPosting.BranchCode`) |
| `BusinessOwnerPostingId` | `BusinessOwnerPostingId` | `bigint` | NOT NULL | FK, Def=`0` | Business owner posting id. (FK -> `StockPosting.Id`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockPosting.CompanyCode`; FK -> `StockReplayRun.CompanyCode`; FK -> `StockPosting.CompanyCode`) |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `EffectKind` | `EffectKind` | `nvarchar(40)` | NOT NULL | - | Effect kind. |
| `OriginalEntityId` | `OriginalEntityId` | `bigint` | NULL | - | Original entity id. |
| `ReplayRunId` | `ReplayRunId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `StockReplayRun.Id`. (FK -> `StockReplayRun.Id`) |
| `RootStockPostingId` | `RootStockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | Root stock posting id. (FK -> `StockPosting.Id`) |

### StockReplayRun
- **SQL Table:** `dbo.StockReplayRun` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockReplayRun` | **Role:** Audit / Replay
- **Primary Key:** `Id`
- **Foreign Keys:** `(CompanyCode, BranchCode, RootStockPostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Audit header for an open-period backdated stock replay run triggered by an unsealed root posting (`RootPostingId`, affected counts, status).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `AffectedHistoryCount` | `AffectedHistoryCount` | `int` | NOT NULL | Def=`0` | Affected history count. |
| `AffectedItemCount` | `AffectedItemCount` | `int` | NOT NULL | Def=`0` | Affected item count. |
| `AffectedProductionMovementCount` | `AffectedProductionMovementCount` | `int` | NOT NULL | Def=`0` | Affected production movement count. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockPosting.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockPosting.CompanyCode`) |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `EarliestEffectiveAt` | `EarliestEffectiveAt` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Earliest effective timestamp. |
| `LatestEffectiveAt` | `LatestEffectiveAt` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Latest effective timestamp. |
| `PlanHash` | `PlanHash` | `char(64)` | NOT NULL | - | Plan cryptographic hash. |
| `PlanWatermark` | `PlanWatermark` | `bigint` | NOT NULL | Def=`0` | Plan watermark. |
| `RootDocumentId` | `RootDocumentId` | `nvarchar(64)` | NOT NULL | - | Root document id. |
| `RootDocumentType` | `RootDocumentType` | `nvarchar(40)` | NOT NULL | - | Root document type. |
| `RootRequestId` | `RootRequestId` | `uniqueidentifier` | NOT NULL | Def=`00000000-0000-0000-0000-000000000000` | Root request id. |
| `RootStockPostingId` | `RootStockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | Root stock posting id. (FK -> `StockPosting.Id`) |

### StockValuationFact
- **SQL Table:** `dbo.StockValuationFact` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockValuationFact` | **Role:** Ledger Fact
- **Primary Key:** `Id`
- **Foreign Keys:** `(FromBalLocId)` -> `IvBalLoc(ID)`, `(InventoryHistoryId)` -> `IvTrxHistory(ID)`, `(LotId)` -> `IvLot(ID)`, `(OriginalValuationFactId)` -> `StockValuationFact(Id)`, `(ReversesValuationFactId)` -> `StockValuationFact(Id)`, `(ToBalLocId)` -> `IvBalLoc(ID)`, `(CompanyCode, BranchCode, LedgerEpochId)` -> `StockLedgerEpoch(CompanyCode, BranchCode, Id)`, `(CompanyCode, BranchCode, StockPostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Immutable monetary valuation leg for one sealed `StockPosting` (`StockPostingId`, `PostingLineNo`, `SplitOrdinal`). `BaseQty` and `CostAmount` are positive magnitudes; `Direction` (+1/-1) supplies the sign. Authoritative source for inventory value, COGS, and financial close.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BaseCostAmount` | `BaseCostAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Base cost amount. |
| `BaseCurrency` | `BaseCurrency` | `nvarchar(3)` | NULL | - | Base currency. |
| `BaseQty` | `BaseQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BaseUom` | `BaseUom` | `nvarchar(10)` | NOT NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockLedgerEpoch.BranchCode`; FK -> `StockPosting.BranchCode`) |
| `BusinessDate` | `BusinessDate` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Effective accounting/business date of the transaction. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockLedgerEpoch.CompanyCode`; FK -> `StockPosting.CompanyCode`) |
| `CostAmount` | `CostAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Positive monetary cost magnitude in company base currency (sign comes from `Direction`). |
| `CostMethod` | `CostMethod` | `nvarchar(30)` | NOT NULL | - | Cost method. |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `Direction` | `Direction` | `int` | NOT NULL | Def=`0` | Ledger quantity/value sign: `+1` (receipt/inflow) or `-1` (issue/outflow). |
| `EffectiveAt` | `EffectiveAt` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Effective chronological timestamp used for ledger ordering. |
| `ExchangeRate` | `ExchangeRate` | `decimal(19,8)` | NULL | - | Exchange rate. |
| `FromBalLocId` | `FromBalLocId` | `int` | NULL | FK | From balance location id. (FK -> `IvBalLoc.ID`) |
| `InventoryHistoryId` | `InventoryHistoryId` | `int` | NULL | FK | Inventory identities intentionally match their current int primary keys. (FK -> `IvTrxHistory.ID`) |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `ItemStatus` | `ItemStatus` | `nvarchar(10)` | NULL | - | Physical stock condition status (`IvStatus.IStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`). |
| `LedgerEpochId` | `LedgerEpochId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the active `StockLedgerEpoch`. (FK -> `StockLedgerEpoch.Id`) |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `LotId` | `LotId` | `int` | NULL | FK | Lot id. (FK -> `IvLot.ID`) |
| `LotNo` | `LotNo` | `nvarchar(50)` | NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `MovementCode` | `MovementCode` | `nvarchar(40)` | NOT NULL | - | Movement code. |
| `OriginalValuationFactId` | `OriginalValuationFactId` | `bigint` | NULL | FK | Original valuation fact id. (FK -> `StockValuationFact.Id`) |
| `PeriodKey` | `PeriodKey` | `char(7)` | NOT NULL | - | Accounting period key (`YYYY-MM`). |
| `PostingLineNo` | `PostingLineNo` | `int` | NOT NULL | Def=`0` | 1-based line number within a `StockPosting`. |
| `ProductionMovementId` | `ProductionMovementId` | `bigint` | NULL | - | Posting and production identities use their current long primary keys. |
| `ProductionPostingLinkId` | `ProductionPostingLinkId` | `bigint` | NULL | - | Production posting link id. |
| `ReversesValuationFactId` | `ReversesValuationFactId` | `bigint` | NULL | FK | Self-reference to the `StockValuationFact.Id` reversed by this fact. (FK -> `StockValuationFact.Id`) |
| `SourceDocumentId` | `SourceDocumentId` | `nvarchar(64)` | NOT NULL | - | Originating document internal key/ID. |
| `SourceDocumentLine` | `SourceDocumentLine` | `nvarchar(50)` | NULL | - | Source document line. |
| `SourceDocumentNo` | `SourceDocumentNo` | `nvarchar(50)` | NOT NULL | - | Originating document number. |
| `SourceDocumentType` | `SourceDocumentType` | `nvarchar(40)` | NOT NULL | - | Originating document type code. |
| `SourceLineId` | `SourceLineId` | `nvarchar(120)` | NOT NULL | - | Source line id. |
| `SplitOrdinal` | `SplitOrdinal` | `int` | NOT NULL | Def=`0` | 1-based ordinal when a posting line splits across multiple cost layers/slices. |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |
| `ToBalLocId` | `ToBalLocId` | `int` | NULL | FK | To balance location id. (FK -> `IvBalLoc.ID`) |
| `TransactionCostAmount` | `TransactionCostAmount` | `decimal(19,6)` | NULL | - | Transaction cost amount. |
| `TransactionCurrency` | `TransactionCurrency` | `nvarchar(3)` | NULL | - | Transaction currency. |
| `UnitCost` | `UnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Unit cost in company base currency. |
| `ValuationSource` | `ValuationSource` | `nvarchar(40)` | NOT NULL | - | Valuation source. |
| `ValuationStatus` | `ValuationStatus` | `nvarchar(20)` | NOT NULL | - | Valuation status. |
| `ValuationVersion` | `ValuationVersion` | `int` | NOT NULL | Def=`0` | Valuation version. |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(20)` | NULL | - | Warehouse facility code (`IvWarehouse`). |
| `WorkOrderId` | `WorkOrderId` | `bigint` | NULL | - | FK/reference to `PrWorkOrder.Uid`. |
| `WorkOrderOperationId` | `WorkOrderOperationId` | `bigint` | NULL | - | FK/reference to `PrWorkOrderOperation.Uid`. |

### StockValuationPeriodSnapshotHdr
- **SQL Table:** `dbo.StockValuationPeriodSnapshotHdr` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockValuationPeriodSnapshotHdr` | **Role:** Financial Close Header
- **Primary Key:** `Id`
- **Foreign Keys:** `(CompanyCode, BranchCode, LedgerEpochId)` -> `StockLedgerEpoch(CompanyCode, BranchCode, Id)`
- **Usage:** Immutable financial period close header captured from sealed `StockValuationFact` rows.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockLedgerEpoch.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockLedgerEpoch.CompanyCode`) |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `LedgerEpochId` | `LedgerEpochId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the active `StockLedgerEpoch`. (FK -> `StockLedgerEpoch.Id`) |
| `PeriodKey` | `PeriodKey` | `char(7)` | NOT NULL | - | Accounting period key (`YYYY-MM`). |
| `PostingSequenceWatermark` | `PostingSequenceWatermark` | `bigint` | NOT NULL | Def=`0` | Posting sequence watermark. |
| `Revision` | `Revision` | `int` | NOT NULL | Def=`0` | Revision. |
| `SourceDataHash` | `SourceDataHash` | `char(64)` | NOT NULL | - | Source data cryptographic hash. |
| `ValuationStatus` | `ValuationStatus` | `nvarchar(20)` | NOT NULL | - | Valuation status. |

### StockValuationPeriodSnapshotLine
- **SQL Table:** `dbo.StockValuationPeriodSnapshotLine` | **Entity:** `ErpWeb.Model.Entities.StockLedger.StockValuationPeriodSnapshotLine` | **Role:** Financial Close Snapshot
- **Primary Key:** `Id`
- **Foreign Keys:** `(HeaderId)` -> `StockValuationPeriodSnapshotHdr(Id)`
- **Usage:** Immutable financial closing balance line (quantity, cost value, unit cost) per item under `StockValuationPeriodSnapshotHdr`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `AdjustmentQty` | `AdjustmentQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Adjustment quantity. |
| `AdjustmentValue` | `AdjustmentValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Adjustment value. |
| `BaseUom` | `BaseUom` | `nvarchar(10)` | NOT NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `ClosingQty` | `ClosingQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Closing quantity. |
| `ClosingValue` | `ClosingValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Closing value. |
| `CostMethod` | `CostMethod` | `nvarchar(30)` | NOT NULL | - | Cost method. |
| `HeaderId` | `HeaderId` | `bigint` | NOT NULL | FK, Def=`0` | Header id. (FK -> `StockValuationPeriodSnapshotHdr.Id`) |
| `InQty` | `InQty` | `decimal(19,6)` | NOT NULL | Def=`0` | In quantity. |
| `InValue` | `InValue` | `decimal(19,6)` | NOT NULL | Def=`0` | In value. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `OpeningQty` | `OpeningQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Opening quantity. |
| `OpeningValue` | `OpeningValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Opening value. |
| `OutQty` | `OutQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Out quantity. |
| `OutValue` | `OutValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Out value. |

### CostingRepairAuditEvent
- **SQL Table:** `dbo.CostingRepairAuditEvent` | **Entity:** `ErpWeb.Model.Entities.Costing.CostingRepairAuditEvent` | **Role:** Audit / Support
- **Primary Key:** `Id`
- **Foreign Keys:** `(RepairCaseId)` -> `CostingRepairCase(Id)`
- **Usage:** Append-only event log of state transitions and execution attempts on a `CostingRepairCase`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `AfterStatus` | `AfterStatus` | `nvarchar(20)` | NULL | - | After status. |
| `AttemptNo` | `AttemptNo` | `int` | NOT NULL | Def=`0` | Attempt number. |
| `BeforeStatus` | `BeforeStatus` | `nvarchar(20)` | NULL | - | Before status. |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(50)` | NOT NULL | - | User ID that created the record. |
| `DependencyFingerprint` | `DependencyFingerprint` | `nvarchar(max)` | NULL | - | Dependency fingerprint. |
| `DesiredAction` | `DesiredAction` | `nvarchar(20)` | NULL | - | Desired action. |
| `DocumentNo` | `DocumentNo` | `nvarchar(40)` | NOT NULL | - | Document number. |
| `DocumentType` | `DocumentType` | `nvarchar(40)` | NOT NULL | - | Document type. |
| `EventType` | `EventType` | `nvarchar(40)` | NOT NULL | - | Event type. |
| `EvidenceJson` | `EvidenceJson` | `nvarchar(max)` | NOT NULL | - | Evidence JSON payload. |
| `Module` | `Module` | `nvarchar(40)` | NOT NULL | - | Module. |
| `ModuleRequestId` | `ModuleRequestId` | `uniqueidentifier` | NULL | - | Module request id. |
| `PostingWatermark` | `PostingWatermark` | `bigint` | NULL | - | Posting watermark. |
| `RepairCaseId` | `RepairCaseId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `CostingRepairCase.Id`. (FK -> `CostingRepairCase.Id`) |
| `ResultStockPostingId` | `ResultStockPostingId` | `bigint` | NULL | - | Result stock posting id. |
| `Sequence` | `Sequence` | `int` | NOT NULL | Def=`0` | Sequence. |
| `StableStepId` | `StableStepId` | `nvarchar(80)` | NOT NULL | - | Stable step id. |
| `StepNo` | `StepNo` | `int` | NOT NULL | Def=`0` | Step number. |

### CostingRepairCase
- **SQL Table:** `dbo.CostingRepairCase` | **Entity:** `ErpWeb.Model.Entities.Costing.CostingRepairCase` | **Role:** Audit / Support
- **Primary Key:** `Id`
- **Foreign Keys:** None
- **Usage:** Tracks a guided Costing Repair Center case (`RepairRequestId`, `RootFindingCode`, `Strategy`, `PreviewHash`, `Status`) used by support/finance to remediate unvalued or inconsistent costing facts.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CompletedAtUtc` | `CompletedAtUtc` | `datetime2` | NULL | - | Completed timestamp (UTC). |
| `PreviewHash` | `PreviewHash` | `nvarchar(128)` | NOT NULL | - | Preview cryptographic hash. |
| `Reason` | `Reason` | `nvarchar(500)` | NOT NULL | - | Reason. |
| `RepairRequestId` | `RepairRequestId` | `uniqueidentifier` | NOT NULL | Def=`00000000-0000-0000-0000-000000000000` | Repair request id. |
| `RequestedAtUtc` | `RequestedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Requested timestamp (UTC). |
| `RequestedBy` | `RequestedBy` | `nvarchar(50)` | NOT NULL | - | Requested user ID. |
| `RootFindingCode` | `RootFindingCode` | `nvarchar(20)` | NULL | - | Root finding code. |
| `RootStockPostingId` | `RootStockPostingId` | `bigint` | NULL | - | Root stock posting id. |
| `RootValuationFactId` | `RootValuationFactId` | `bigint` | NULL | - | Root valuation fact id. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `StartedAtUtc` | `StartedAtUtc` | `datetime2` | NULL | - | Started timestamp (UTC). |
| `Status` | `Status` | `nvarchar(30)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `Strategy` | `Strategy` | `nvarchar(40)` | NOT NULL | - | Strategy. |
