# Module 4: Subcon (Subcontracting) Tables

> [!NOTE]
> Generated directly from `ErpWeb.Model.Data.AppDbContext` EF Core SQL Server metadata (`277` total tables) and entity source annotations.

## Module Summary Points

- **10 `Subcon*` tables** (`SubconPolicy`, `SubconDispatch*`, `SubconReceipt*`, `SubconJob*`, `SubconSupplierAssignment`).
- **Phase 1 / G2 Draft-Only Architecture**: Controlled by `SubconPolicy` (`SubconEnabled`, `InventoryModeEnabled`, `ProductionModeEnabled`). Live stock/WIP posting modes remain off in Phase 1; dispatches and receipts remain in `NEW` draft state until approved posting adapters are enabled.
- **Subcon Dispatch & Receive-Back**: `SubconDispatch` / `SubconDispatchLine` record materials sent out to a `POSupplier` (referencing `IvStockMaster`, `IvBalLocId`, `ProductionBalLotUid`, optional `POOrder` and `WorkOrderNo`). `SubconReceipt` / `SubconReceiptLine` allocate received-back quantities against dispatch lines.
- **Subcon Jobs (`SubconJob`)**: Supports `PROCESSING`, `ASSEMBLY`, and `RETURN_MATERIAL` job kinds in `INVENTORY` or `PRODUCTION` mode, capturing BOM snapshots (`SubconJobSourceSnapshot`), component requirements (`SubconJobMaterial`), expected outputs (`SubconJobOutput`), and multi-vendor splits (`SubconSupplierAssignment`).

## Table List & Quick Usage

| # | SQL Table | Entity Class | Role | Primary Key | Usage |
|---|---|---|---|---|---|
| 1 | [SubconDispatch](#subcondispatch) | `SubconDispatch` | Transaction Header | `UID` | Subcon Send-Out / Dispatch draft header (`DocNo`, `SupplierCode`, `Mode`, optional `PoNo/Rel/Line`). Status stays `NEW` until approved posting adapters are enabled. |
| 2 | [SubconDispatchLine](#subcondispatchline) | `SubconDispatchLine` | Transaction Line | `UID` | Materials/items listed for send-out on a `SubconDispatch`, with UOM, warehouse/location/lot references, `IvBalLocId`, `ProductionBalLotUid`, and optional Work Order/operation. |
| 3 | [SubconJob](#subconjob) | `SubconJob` | Transaction Header | `UID` | Phase G2 Subcon Job header (`JobNo`, `JobKind = PROCESSING/ASSEMBLY/RETURN_MATERIAL`, `Mode = INVENTORY/PRODUCTION`). Tracks target item, BOM/definition link, supplier, and PO link. Draft-only until G3-G5 adapters are enabled. |
| 4 | [SubconJobMaterial](#subconjobmaterial) | `SubconJobMaterial` | Transaction Line | `UID` | Required and send-now component materials for a `SubconJob`, including scrap %, source warehouse/location/lot, and manual-addition flag. |
| 5 | [SubconJobOutput](#subconjoboutput) | `SubconJobOutput` | Transaction Line | `UID` | Expected output items (`FG`/by-product) and target warehouse/location for a `SubconJob`. |
| 6 | [SubconJobSourceSnapshot](#subconjobsourcesnapshot) | `SubconJobSourceSnapshot` | Snapshot | `UID` | Captures the BOM / Product Definition snapshot (`ProdCode`, `DefinitionCode`, `BomVersion`, `RootQty`) used to initialize a `SubconJob`. |
| 7 | [SubconPolicy](#subconpolicy) | `SubconPolicy` | Configuration | `UID` | Company-level Subcon feature flags (`SubconEnabled`, `InventoryModeEnabled`, `ProductionModeEnabled`, `IsPublished`). Live stock/WIP posting modes stay disabled in Phase 1. |
| 8 | [SubconReceipt](#subconreceipt) | `SubconReceipt` | Transaction Header | `UID` | Subcon Receive-Back draft header (`DocNo`, `SupplierCode`). Draft-only in Phase 1 (cannot post stock). |
| 9 | [SubconReceiptLine](#subconreceiptline) | `SubconReceiptLine` | Transaction Line | `UID` | Received-back quantities on a `SubconReceipt` allocated against specific `SubconDispatch` / `SubconDispatchLine` rows. |
| 10 | [SubconSupplierAssignment](#subconsupplierassignment) | `SubconSupplierAssignment` | Transaction Child | `UID` | Multi-supplier split assignment lines under a `SubconJob` (`AssignedQty`, `PoNo`, `PromisedReturnDate`, `DispatchDocNo`). |

---

## Detailed Table & Column Reference

### SubconDispatch
- **SQL Table:** `dbo.SubconDispatch` | **Entity:** `ErpWeb.Model.Entities.Subcon.SubconDispatch` | **Role:** Transaction Header
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Subcon Send-Out / Dispatch draft header (`DocNo`, `SupplierCode`, `Mode`, optional `PoNo/Rel/Line`). Status stays `NEW` until approved posting adapters are enabled.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DocNo` | `DocNo` | `nvarchar(20)` | NOT NULL | - | Transaction document number. |
| `Mode` | `Mode` | `nvarchar(20)` | NOT NULL | - | Subcon source mode (`INVENTORY` or `PRODUCTION`). |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `PoLineNo` | `PoLineNo` | `smallint` | NULL | - | Purchase order line number. |
| `PoNo` | `PoNo` | `nvarchar(30)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PoRelNo` | `PoRelNo` | `smallint` | NULL | - | Purchase Order release/revision number (`0` or `1`+). |
| `PromisedReturnDate` | `PromisedReturnDate` | `datetime2` | NULL | - | Promised return date. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `SupplierCode` | `SupplierCode` | `nvarchar(20)` | NOT NULL | - | Supplier account code (`POSupplier.SuppCode`). |
| `SupplierName` | `SupplierName` | `nvarchar(100)` | NULL | - | Supplier name snapshot. |
| `TrxDate` | `TrxDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Transaction document date. |

### SubconDispatchLine
- **SQL Table:** `dbo.SubconDispatchLine` | **Entity:** `ErpWeb.Model.Entities.Subcon.SubconDispatchLine` | **Role:** Transaction Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(DispatchId)` -> `SubconDispatch(UID)`
- **Usage:** Materials/items listed for send-out on a `SubconDispatch`, with UOM, warehouse/location/lot references, `IvBalLocId`, `ProductionBalLotUid`, and optional Work Order/operation.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BaseUom` | `BaseUom` | `nvarchar(10)` | NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `DispatchId` | `DispatchId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SubconDispatch.Uid`. (FK -> `SubconDispatch.UID`) |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `ItemName` | `ItemName` | `nvarchar(100)` | NULL | - | Item description/name snapshot. |
| `IvBalLocId` | `IvBalLocId` | `int` | NULL | - | FK/reference to physical inventory slice (`IvBalLoc.Id`). |
| `LineNo` | `LineNo` | `int` | NOT NULL | Def=`0` | 1-based line sequence number within the document. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `LotNo` | `LotNo` | `nvarchar(50)` | NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `OperationCode` | `OperationCode` | `nvarchar(20)` | NULL | - | Operation code. |
| `ProductionBalLotUid` | `ProductionBalLotUid` | `bigint` | NULL | - | FK/reference to production WIP/material balance lot (`PrProductionBalLot.Uid`). |
| `PromisedReturnDate` | `PromisedReturnDate` | `datetime2` | NULL | - | Promised return date. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `Uom` | `Uom` | `nvarchar(10)` | NOT NULL | - | Transaction/line Unit of Measure (`MsUOM.UOM`). |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(10)` | NULL | - | Warehouse facility code (`IvWarehouse`). |
| `WorkOrderNo` | `WorkOrderNo` | `nvarchar(30)` | NULL | - | Production Work Order document number (`PrWorkOrder.WorkOrderNo`). |

### SubconJob
- **SQL Table:** `dbo.SubconJob` | **Entity:** `ErpWeb.Model.Entities.Subcon.SubconJob` | **Role:** Transaction Header
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Phase G2 Subcon Job header (`JobNo`, `JobKind = PROCESSING/ASSEMBLY/RETURN_MATERIAL`, `Mode = INVENTORY/PRODUCTION`). Tracks target item, BOM/definition link, supplier, and PO link. Draft-only until G3-G5 adapters are enabled.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BomVersion` | `BomVersion` | `int` | NULL | - | Product Definition / BOM revision number. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DefinitionCode` | `DefinitionCode` | `nvarchar(20)` | NULL | - | Product Definition code (`PrBomHdr.DefinitionCode`, e.g., `DEFAULT`). |
| `IsManualKit` | `IsManualKit` | `bit` | NOT NULL | Def=`False` | Flag indicating whether manual kit. |
| `JobKind` | `JobKind` | `nvarchar(20)` | NOT NULL | - | Subcon job workflow kind (`PROCESSING`, `ASSEMBLY`, or `RETURN_MATERIAL`). |
| `JobNo` | `JobNo` | `nvarchar(20)` | NOT NULL | - | Subcon Job number (`SubconJob.JobNo`). |
| `Mode` | `Mode` | `nvarchar(20)` | NOT NULL | - | Subcon source mode (`INVENTORY` or `PRODUCTION`). |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `PoLineNo` | `PoLineNo` | `smallint` | NULL | - | Purchase order line number. |
| `PoNo` | `PoNo` | `nvarchar(30)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PoRelNo` | `PoRelNo` | `smallint` | NULL | - | Purchase Order release/revision number (`0` or `1`+). |
| `PrimaryDispatchDocNo` | `PrimaryDispatchDocNo` | `nvarchar(20)` | NULL | - | Primary dispatch doc number. |
| `PromisedReturnDate` | `PromisedReturnDate` | `datetime2` | NULL | - | Promised return date. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `SupplierCode` | `SupplierCode` | `nvarchar(20)` | NOT NULL | - | Supplier account code (`POSupplier.SuppCode`). |
| `SupplierName` | `SupplierName` | `nvarchar(100)` | NULL | - | Supplier name snapshot. |
| `TargetItemCode` | `TargetItemCode` | `nvarchar(30)` | NULL | - | Target item code. |
| `TargetItemName` | `TargetItemName` | `nvarchar(100)` | NULL | - | Target item name. |
| `TargetQty` | `TargetQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Target quantity. |
| `TargetUom` | `TargetUom` | `nvarchar(10)` | NULL | - | Target unit of measure. |
| `TrxDate` | `TrxDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Transaction document date. |

### SubconJobMaterial
- **SQL Table:** `dbo.SubconJobMaterial` | **Entity:** `ErpWeb.Model.Entities.Subcon.SubconJobMaterial` | **Role:** Transaction Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(JobId)` -> `SubconJob(UID)`
- **Usage:** Required and send-now component materials for a `SubconJob`, including scrap %, source warehouse/location/lot, and manual-addition flag.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BaseUom` | `BaseUom` | `nvarchar(10)` | NULL | - | Inventory base Unit of Measure (`MsUOM.UOM`). |
| `IsManualAddition` | `IsManualAddition` | `bit` | NOT NULL | Def=`False` | Flag indicating whether manual addition. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `ItemName` | `ItemName` | `nvarchar(100)` | NULL | - | Item description/name snapshot. |
| `IvBalLocId` | `IvBalLocId` | `int` | NULL | - | FK/reference to physical inventory slice (`IvBalLoc.Id`). |
| `JobId` | `JobId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SubconJob.Uid`. (FK -> `SubconJob.UID`) |
| `LineNo` | `LineNo` | `int` | NOT NULL | Def=`0` | 1-based line sequence number within the document. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `LotNo` | `LotNo` | `nvarchar(50)` | NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RequiredQty` | `RequiredQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Required quantity. |
| `ScrapPercent` | `ScrapPercent` | `decimal(9,4)` | NOT NULL | Def=`0` | Scrap percentage. |
| `SendNowQty` | `SendNowQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Send now quantity. |
| `Uom` | `Uom` | `nvarchar(10)` | NOT NULL | - | Transaction/line Unit of Measure (`MsUOM.UOM`). |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(10)` | NULL | - | Warehouse facility code (`IvWarehouse`). |

### SubconJobOutput
- **SQL Table:** `dbo.SubconJobOutput` | **Entity:** `ErpWeb.Model.Entities.Subcon.SubconJobOutput` | **Role:** Transaction Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(JobId)` -> `SubconJob(UID)`
- **Usage:** Expected output items (`FG`/by-product) and target warehouse/location for a `SubconJob`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `ExpectedQty` | `ExpectedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Expected quantity. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `ItemName` | `ItemName` | `nvarchar(100)` | NULL | - | Item description/name snapshot. |
| `JobId` | `JobId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SubconJob.Uid`. (FK -> `SubconJob.UID`) |
| `LineNo` | `LineNo` | `int` | NOT NULL | Def=`0` | 1-based line sequence number within the document. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `OutputKind` | `OutputKind` | `nvarchar(20)` | NOT NULL | - | Output kind. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `Uom` | `Uom` | `nvarchar(10)` | NOT NULL | - | Transaction/line Unit of Measure (`MsUOM.UOM`). |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(10)` | NULL | - | Warehouse facility code (`IvWarehouse`). |

### SubconJobSourceSnapshot
- **SQL Table:** `dbo.SubconJobSourceSnapshot` | **Entity:** `ErpWeb.Model.Entities.Subcon.SubconJobSourceSnapshot` | **Role:** Snapshot
- **Primary Key:** `UID`
- **Foreign Keys:** `(JobId)` -> `SubconJob(UID)`
- **Usage:** Captures the BOM / Product Definition snapshot (`ProdCode`, `DefinitionCode`, `BomVersion`, `RootQty`) used to initialize a `SubconJob`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BomHdrUid` | `BomHdrUid` | `bigint` | NULL | - | FK/reference to `PrBomHdr.Uid`. |
| `BomVersion` | `BomVersion` | `int` | NULL | - | Product Definition / BOM revision number. |
| `CapturedBy` | `CapturedBy` | `nvarchar(20)` | NOT NULL | - | Captured user ID. |
| `CapturedDate` | `CapturedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Captured date. |
| `DefinitionCode` | `DefinitionCode` | `nvarchar(20)` | NULL | - | Product Definition code (`PrBomHdr.DefinitionCode`, e.g., `DEFAULT`). |
| `JobId` | `JobId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SubconJob.Uid`. (FK -> `SubconJob.UID`) |
| `ProdCode` | `ProdCode` | `nvarchar(30)` | NOT NULL | - | Finished/parent manufactured product item code (`IvStockMaster.ICode`). |
| `RootQty` | `RootQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Root quantity. |
| `RootUom` | `RootUom` | `nvarchar(10)` | NULL | - | Root unit of measure. |
| `SourceKind` | `SourceKind` | `nvarchar(20)` | NOT NULL | - | Source kind. |

### SubconPolicy
- **SQL Table:** `dbo.SubconPolicy` | **Entity:** `ErpWeb.Model.Entities.Subcon.SubconPolicy` | **Role:** Configuration
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Company-level Subcon feature flags (`SubconEnabled`, `InventoryModeEnabled`, `ProductionModeEnabled`, `IsPublished`). Live stock/WIP posting modes stay disabled in Phase 1.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `InventoryModeEnabled` | `InventoryModeEnabled` | `bit` | NOT NULL | Def=`False` | Allows Subcon posting from Inventory (`IvBalLoc`) when enabled. |
| `IsPublished` | `IsPublished` | `bit` | NOT NULL | Def=`False` | True when this policy/configuration version is published and active. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `ProductionModeEnabled` | `ProductionModeEnabled` | `bit` | NOT NULL | Def=`False` | Allows Subcon posting from Production (`PrProductionBalLot`) when enabled. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SubconEnabled` | `SubconEnabled` | `bit` | NOT NULL | Def=`False` | Master enablement flag for Subcon module in this company. |
| `Version` | `Version` | `int` | NOT NULL | Def=`0` | Version / revision number. |

### SubconReceipt
- **SQL Table:** `dbo.SubconReceipt` | **Entity:** `ErpWeb.Model.Entities.Subcon.SubconReceipt` | **Role:** Transaction Header
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Subcon Receive-Back draft header (`DocNo`, `SupplierCode`). Draft-only in Phase 1 (cannot post stock).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DocNo` | `DocNo` | `nvarchar(20)` | NOT NULL | - | Transaction document number. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `SupplierCode` | `SupplierCode` | `nvarchar(20)` | NOT NULL | - | Supplier account code (`POSupplier.SuppCode`). |
| `SupplierName` | `SupplierName` | `nvarchar(100)` | NULL | - | Supplier name snapshot. |
| `TrxDate` | `TrxDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Transaction document date. |

### SubconReceiptLine
- **SQL Table:** `dbo.SubconReceiptLine` | **Entity:** `ErpWeb.Model.Entities.Subcon.SubconReceiptLine` | **Role:** Transaction Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(DispatchId)` -> `SubconDispatch(UID)`, `(DispatchLineId)` -> `SubconDispatchLine(UID)`, `(ReceiptId)` -> `SubconReceipt(UID)`
- **Usage:** Received-back quantities on a `SubconReceipt` allocated against specific `SubconDispatch` / `SubconDispatchLine` rows.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `DispatchId` | `DispatchId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SubconDispatch.Uid`. (FK -> `SubconDispatch.UID`) |
| `DispatchLineId` | `DispatchLineId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SubconDispatchLine.Uid`. (FK -> `SubconDispatchLine.UID`) |
| `LineNo` | `LineNo` | `int` | NOT NULL | Def=`0` | 1-based line sequence number within the document. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `ReceiptId` | `ReceiptId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SubconReceipt.Uid`. (FK -> `SubconReceipt.UID`) |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `Uom` | `Uom` | `nvarchar(10)` | NOT NULL | - | Transaction/line Unit of Measure (`MsUOM.UOM`). |

### SubconSupplierAssignment
- **SQL Table:** `dbo.SubconSupplierAssignment` | **Entity:** `ErpWeb.Model.Entities.Subcon.SubconSupplierAssignment` | **Role:** Transaction Child
- **Primary Key:** `UID`
- **Foreign Keys:** `(JobId)` -> `SubconJob(UID)`
- **Usage:** Multi-supplier split assignment lines under a `SubconJob` (`AssignedQty`, `PoNo`, `PromisedReturnDate`, `DispatchDocNo`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AssignedQty` | `AssignedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Assigned quantity. |
| `DispatchDocNo` | `DispatchDocNo` | `nvarchar(20)` | NULL | - | Dispatch doc number. |
| `JobId` | `JobId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SubconJob.Uid`. (FK -> `SubconJob.UID`) |
| `LineNo` | `LineNo` | `int` | NOT NULL | Def=`0` | 1-based line sequence number within the document. |
| `PoLineNo` | `PoLineNo` | `smallint` | NULL | - | Purchase order line number. |
| `PoNo` | `PoNo` | `nvarchar(30)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PoRelNo` | `PoRelNo` | `smallint` | NULL | - | Purchase Order release/revision number (`0` or `1`+). |
| `PromisedReturnDate` | `PromisedReturnDate` | `datetime2` | NULL | - | Promised return date. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `SupplierCode` | `SupplierCode` | `nvarchar(20)` | NOT NULL | - | Supplier account code (`POSupplier.SuppCode`). |
| `SupplierName` | `SupplierName` | `nvarchar(100)` | NULL | - | Supplier name snapshot. |
