# Module 5: Quality Assurance (QA) Tables

> [!NOTE]
> Generated directly from `ErpWeb.Model.Data.AppDbContext` EF Core SQL Server metadata (`277` total tables) and entity source annotations.

## Module Summary Points

- **17 `Qa*` tables** managing QA policy, cases, inspections, dispositions, grants, logical/physical holds, corrective actions, and audit trails.
- **Policy-Gated Enforcement (`QaPolicy`)**: Flags (`IncomingInspectionEnabled`, `FinalFgInspectionEnabled`, `LogicalHoldEnabled`, `PhysicalHoldEnabled`, `NonGoodEnabled`, `InspectorApproverSeparation`) control whether QA runs in record-only mode or enforces posting gates.
- **Inspection Workflow**: `QaCase` + `QaCaseLine` link to incoming PO deliveries, Inventory `IvBalLoc` slices, or Production `ProductionBalLot` / `ProductionOutput`. Each inspection run appends to `QaInspectionAttempt` while `QaInspection` holds the latest summary and `QaDispositionLine` holds accept/reject/hold quantities.
- **Grants & Allocations**: Approved releases issue `QaReceiptGrant` (incoming GR), `QaFgGrant` (FG receipt), and `QaNonGoodGrant` (non-good output), which are consumed via `*Allocation` tables when downstream stock/FG documents post.
- **Holds & Follow-up**: `QaLogicalHold` reserves WIP on `PrProductionBalLot`; `QaPhysicalHold` reserves inventory on `IvBalLoc` (tracked via `QaPhysicalAllocation`). `QaCorrectiveAction` tracks QA follow-up tasks without posting stock, WIP, scrap, or credit notes.

## Table List & Quick Usage

| # | SQL Table | Entity Class | Role | Primary Key | Usage |
|---|---|---|---|---|---|
| 1 | [QaAuditEvent](#qaauditevent) | `QaAuditEvent` | Audit | `UID` | Append-only lifecycle audit event log (`EventType`, `AtUtc`, `ByUser`, `Payload`) for a `QaCase`. |
| 2 | [QaCase](#qacase) | `QaCase` | Transaction Header | `UID` | QA Inspection Case header (`CaseNo`, `Status`, `SourceType`, `SourceDocType/No`, `PoNo`, `WorkOrderNo`, `ProductionBalLotId`). Tracks submission, inspection, and independent review/approval. |
| 3 | [QaCaseLine](#qacaseline) | `QaCaseLine` | Transaction Line | `UID` | Item/lot lines under a `QaCase`, tracking total `Qty`, `InspectedQty`, warehouse/location/lot/status, and source line identity. |
| 4 | [QaCorrectiveAction](#qacorrectiveaction) | `QaCorrectiveAction` | Follow-up Task | `UID` | QA-only corrective action follow-up task (`ActionNo`, `ActionType`, `Qty`, `AssignedTo`, `DueDate`, `Status`). Does NOT post stock, WIP, scrap, or credit notes. |
| 5 | [QaDispositionLine](#qadispositionline) | `QaDispositionLine` | Transaction Child | `UID` | Disposition breakdown (`Kind`, `Qty`, `ReasonCode`) decided for a `QaCaseLine` (e.g., Accept, Reject, Rework, Hold). |
| 6 | [QaFgAllocation](#qafgallocation) | `QaFgAllocation` | Gate / Allocation | `UID` | Tracks consumption of a `QaFgGrant` by posted `ProductionFinishedGoodReceipt` batches/sources. |
| 7 | [QaFgGrant](#qafggrant) | `QaFgGrant` | Gate / Grant | `UID` | Approved Final FG inspection grant linked to a `QaCaseLine` and `ProductionBalLotId`, authorizing Finished Good Receipt. |
| 8 | [QaInspection](#qainspection) | `QaInspection` | Inspection Snapshot | `UID` | Latest summary inspection result snapshot (`Result`, `Inspector`, `InspectedAtUtc`, `MeasuredValues`) for a `QaCaseLine`. |
| 9 | [QaInspectionAttempt](#qainspectionattempt) | `QaInspectionAttempt` | Audit / Inspection | `UID` | Append-only history of each inspection attempt (`AttemptNo`, `InspectedQty`, `Result`, `DispositionSnapshot`) per `QaCaseLine`. |
| 10 | [QaLogicalHold](#qalogicalhold) | `QaLogicalHold` | Hold / Control | `UID` | Logical QA hold reserving `ReservedBaseQty` on a `ProductionBalLot` (`ACTIVE`/`RELEASED`) to prevent downstream WIP/FG consumption until QA release. |
| 11 | [QaNonGoodAllocation](#qanongoodallocation) | `QaNonGoodAllocation` | Gate / Allocation | `UID` | Tracks consumption of a `QaNonGoodGrant` by posted `ProductionOutput` records. |
| 12 | [QaNonGoodGrant](#qanongoodgrant) | `QaNonGoodGrant` | Gate / Grant | `UID` | QA authorization grant for non-good / scrap / reject production output (`ProductionOutputId`). |
| 13 | [QaPhysicalAllocation](#qaphysicalallocation) | `QaPhysicalAllocation` | Hold / Allocation | `UID` | Tracks physical stock movement batches (`IvTrxBatch`) that draw against or release a `QaPhysicalHold`. |
| 14 | [QaPhysicalHold](#qaphysicalhold) | `QaPhysicalHold` | Hold / Control | `UID` | Physical QA hold reserving `ReservedBaseQty` on an inventory `IvBalLoc` slice (`ItemCode`, `Warehouse`, `Location`, `LotNo`, `ItemStatus`). |
| 15 | [QaPolicy](#qapolicy) | `QaPolicy` | Configuration | `UID` | Company-level QA policy (`Enabled`, `IncomingInspectionEnabled`, `FinalFgInspectionEnabled`, `LogicalHoldEnabled`, `PhysicalHoldEnabled`, `NonGoodEnabled`, `InspectorApproverSeparation`). Record-only in Phase 1 unless gates are enabled. |
| 16 | [QaReceiptAllocation](#qareceiptallocation) | `QaReceiptAllocation` | Gate / Allocation | `UID` | Tracks consumption/posting of a `QaReceiptGrant` against posted `IvTrxBatch` / `IvTrxBatchDetail` Goods Receipts (and reversals). |
| 17 | [QaReceiptGrant](#qareceiptgrant) | `QaReceiptGrant` | Gate / Grant | `UID` | Approved incoming-inspection grant linked to a `QaCaseLine` and PO delivery (`DeliveryInstanceId`, `PoNo`), recording `AcceptedQty` and `RejectedQty`. |

---

## Detailed Table & Column Reference

### QaAuditEvent
- **SQL Table:** `dbo.QaAuditEvent` | **Entity:** `ErpWeb.Model.Entities.Quality.QaAuditEvent` | **Role:** Audit
- **Primary Key:** `UID`
- **Foreign Keys:** `(CaseId)` -> `QaCase(UID)`
- **Usage:** Append-only lifecycle audit event log (`EventType`, `AtUtc`, `ByUser`, `Payload`) for a `QaCase`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AtUtc` | `AtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the event occurred. |
| `ByUser` | `ByUser` | `nvarchar(20)` | NOT NULL | - | User ID that performed the event/action. |
| `CaseId` | `CaseId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCase.Uid`. (FK -> `QaCase.UID`) |
| `EventType` | `EventType` | `nvarchar(40)` | NOT NULL | - | Event type. |
| `Payload` | `Payload` | `nvarchar(1000)` | NULL | - | Payload. |

### QaCase
- **SQL Table:** `dbo.QaCase` | **Entity:** `ErpWeb.Model.Entities.Quality.QaCase` | **Role:** Transaction Header
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** QA Inspection Case header (`CaseNo`, `Status`, `SourceType`, `SourceDocType/No`, `PoNo`, `WorkOrderNo`, `ProductionBalLotId`). Tracks submission, inspection, and independent review/approval.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CaseDate` | `CaseDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Case date. |
| `CaseNo` | `CaseNo` | `nvarchar(20)` | NOT NULL | - | QA Inspection Case number (`QaCase.CaseNo`). |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DeliveryInstanceId` | `DeliveryInstanceId` | `uniqueidentifier` | NULL | - | Delivery instance id. |
| `DeliveryNote` | `DeliveryNote` | `nvarchar(50)` | NULL | - | Delivery note. |
| `EligibilityNote` | `EligibilityNote` | `nvarchar(250)` | NOT NULL | - | Eligibility note. |
| `InspectedAtUtc` | `InspectedAtUtc` | `datetime2` | NULL | - | Inspected timestamp (UTC). |
| `InspectedBy` | `InspectedBy` | `nvarchar(20)` | NULL | - | Inspected user ID. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `PoNo` | `PoNo` | `nvarchar(30)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PoRelNo` | `PoRelNo` | `smallint` | NULL | - | Purchase Order release/revision number (`0` or `1`+). |
| `PolicyVersion` | `PolicyVersion` | `int` | NOT NULL | Def=`0` | Policy version. |
| `ProductionBalLotId` | `ProductionBalLotId` | `bigint` | NULL | - | FK/reference to production WIP/material balance lot (`PrProductionBalLot.Uid`). |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `ReviewDecision` | `ReviewDecision` | `nvarchar(20)` | NULL | - | Review decision. |
| `ReviewRemarks` | `ReviewRemarks` | `nvarchar(500)` | NULL | - | Review remarks. |
| `ReviewedAtUtc` | `ReviewedAtUtc` | `datetime2` | NULL | - | Reviewed timestamp (UTC). |
| `ReviewedBy` | `ReviewedBy` | `nvarchar(20)` | NULL | - | Reviewed user ID. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SourceDocNo` | `SourceDocNo` | `nvarchar(30)` | NULL | - | Source doc number. |
| `SourceDocType` | `SourceDocType` | `nvarchar(10)` | NULL | - | Source doc type. |
| `SourceDocumentRevision` | `SourceDocumentRevision` | `int` | NULL | - | Source document revision. |
| `SourceHeaderId` | `SourceHeaderId` | `bigint` | NULL | - | Source header id. |
| `SourceHref` | `SourceHref` | `nvarchar(200)` | NULL | - | Source href. |
| `SourceType` | `SourceType` | `nvarchar(40)` | NOT NULL | - | Source type. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `SubmittedAtUtc` | `SubmittedAtUtc` | `datetime2` | NULL | - | Submitted timestamp (UTC). |
| `SubmittedBy` | `SubmittedBy` | `nvarchar(20)` | NULL | - | Submitted user ID. |
| `SupplierCode` | `SupplierCode` | `nvarchar(20)` | NULL | - | Supplier account code (`POSupplier.SuppCode`). |
| `SupplierName` | `SupplierName` | `nvarchar(100)` | NULL | - | Supplier name snapshot. |
| `WorkOrderNo` | `WorkOrderNo` | `nvarchar(30)` | NULL | - | Production Work Order document number (`PrWorkOrder.WorkOrderNo`). |

### QaCaseLine
- **SQL Table:** `dbo.QaCaseLine` | **Entity:** `ErpWeb.Model.Entities.Quality.QaCaseLine` | **Role:** Transaction Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(CaseId)` -> `QaCase(UID)`
- **Usage:** Item/lot lines under a `QaCase`, tracking total `Qty`, `InspectedQty`, warehouse/location/lot/status, and source line identity.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CaseId` | `CaseId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCase.Uid`. (FK -> `QaCase.UID`) |
| `InspectedQty` | `InspectedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Inspected quantity. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `ItemName` | `ItemName` | `nvarchar(100)` | NULL | - | Item description/name snapshot. |
| `ItemStatus` | `ItemStatus` | `nvarchar(10)` | NULL | - | Physical stock condition status (`IvStatus.IStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`). |
| `LineEligibilityNote` | `LineEligibilityNote` | `nvarchar(250)` | NULL | - | Line eligibility note. |
| `LineNo` | `LineNo` | `int` | NOT NULL | Def=`0` | 1-based line sequence number within the document. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `LotNo` | `LotNo` | `nvarchar(50)` | NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `PoLineNo` | `PoLineNo` | `smallint` | NULL | - | Purchase order line number. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `SourceIdentity` | `SourceIdentity` | `nvarchar(200)` | NULL | - | Source identity. |
| `SourceLineId` | `SourceLineId` | `bigint` | NULL | - | Source line id. |
| `Uom` | `Uom` | `nvarchar(10)` | NOT NULL | - | Transaction/line Unit of Measure (`MsUOM.UOM`). |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(10)` | NULL | - | Warehouse facility code (`IvWarehouse`). |

### QaCorrectiveAction
- **SQL Table:** `dbo.QaCorrectiveAction` | **Entity:** `ErpWeb.Model.Entities.Quality.QaCorrectiveAction` | **Role:** Follow-up Task
- **Primary Key:** `UID`
- **Foreign Keys:** `(CaseId)` -> `QaCase(UID)`, `(CaseLineId)` -> `QaCaseLine(UID)`
- **Usage:** QA-only corrective action follow-up task (`ActionNo`, `ActionType`, `Qty`, `AssignedTo`, `DueDate`, `Status`). Does NOT post stock, WIP, scrap, or credit notes.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `ActionNo` | `ActionNo` | `int` | NOT NULL | Def=`0` | Action number. |
| `ActionType` | `ActionType` | `nvarchar(20)` | NOT NULL | - | Action type. |
| `AssignedDepartment` | `AssignedDepartment` | `nvarchar(30)` | NULL | - | Assigned department. |
| `AssignedTo` | `AssignedTo` | `nvarchar(20)` | NULL | - | Assigned to. |
| `CancelReason` | `CancelReason` | `nvarchar(250)` | NULL | - | Cancel reason. |
| `CancelledAtUtc` | `CancelledAtUtc` | `datetime2` | NULL | - | Cancelled timestamp (UTC). |
| `CancelledBy` | `CancelledBy` | `nvarchar(20)` | NULL | - | Cancelled user ID. |
| `CaseId` | `CaseId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCase.Uid`. (FK -> `QaCase.UID`) |
| `CaseLineId` | `CaseLineId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCaseLine.Uid`. (FK -> `QaCaseLine.UID`) |
| `CompletedAtUtc` | `CompletedAtUtc` | `datetime2` | NULL | - | Completed timestamp (UTC). |
| `CompletedBy` | `CompletedBy` | `nvarchar(20)` | NULL | - | Completed user ID. |
| `CompletionEvidence` | `CompletionEvidence` | `nvarchar(500)` | NULL | - | Completion evidence. |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DueDate` | `DueDate` | `datetime2` | NULL | - | Due date. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `Reason` | `Reason` | `nvarchar(250)` | NULL | - | Reason. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RequestId` | `RequestId` | `uniqueidentifier` | NULL | - | Idempotency GUID preventing duplicate command execution. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |

### QaDispositionLine
- **SQL Table:** `dbo.QaDispositionLine` | **Entity:** `ErpWeb.Model.Entities.Quality.QaDispositionLine` | **Role:** Transaction Child
- **Primary Key:** `UID`
- **Foreign Keys:** `(CaseId)` -> `QaCase(UID)`, `(CaseLineId)` -> `QaCaseLine(UID)`
- **Usage:** Disposition breakdown (`Kind`, `Qty`, `ReasonCode`) decided for a `QaCaseLine` (e.g., Accept, Reject, Rework, Hold).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CaseId` | `CaseId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCase.Uid`. (FK -> `QaCase.UID`) |
| `CaseLineId` | `CaseLineId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCaseLine.Uid`. (FK -> `QaCaseLine.UID`) |
| `Kind` | `Kind` | `nvarchar(30)` | NOT NULL | - | Kind. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `ReasonCode` | `ReasonCode` | `nvarchar(30)` | NULL | - | Reason code. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |

### QaFgAllocation
- **SQL Table:** `dbo.QaFgAllocation` | **Entity:** `ErpWeb.Model.Entities.Quality.QaFgAllocation` | **Role:** Gate / Allocation
- **Primary Key:** `UID`
- **Foreign Keys:** `(GrantId)` -> `QaFgGrant(UID)`
- **Usage:** Tracks consumption of a `QaFgGrant` by posted `ProductionFinishedGoodReceipt` batches/sources.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BatchId` | `BatchId` | `int` | NOT NULL | Def=`0` | Batch id. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`0` | Revision number of the source document. |
| `GrantId` | `GrantId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning QA grant row. (FK -> `QaFgGrant.UID`) |
| `PostedAtUtc` | `PostedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the posting occurred. |
| `PostingOperationId` | `PostingOperationId` | `uniqueidentifier` | NULL | - | Unique GUID correlating all ledger/history rows created by a single post operation. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `ReversedAtUtc` | `ReversedAtUtc` | `datetime2` | NULL | - | Reversed timestamp (UTC). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SourceId` | `SourceId` | `bigint` | NOT NULL | Def=`0` | Source id. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |

### QaFgGrant
- **SQL Table:** `dbo.QaFgGrant` | **Entity:** `ErpWeb.Model.Entities.Quality.QaFgGrant` | **Role:** Gate / Grant
- **Primary Key:** `UID`
- **Foreign Keys:** `(CaseId)` -> `QaCase(UID)`, `(CaseLineId)` -> `QaCaseLine(UID)`
- **Usage:** Approved Final FG inspection grant linked to a `QaCaseLine` and `ProductionBalLotId`, authorizing Finished Good Receipt.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AcceptedQty` | `AcceptedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Accepted quantity. |
| `ApprovedAtUtc` | `ApprovedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Approved timestamp (UTC). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CaseId` | `CaseId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCase.Uid`. (FK -> `QaCase.UID`) |
| `CaseLineId` | `CaseLineId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCaseLine.Uid`. (FK -> `QaCaseLine.UID`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `LineKey` | `LineKey` | `int` | NOT NULL | Def=`0` | Line key. |
| `LotNo` | `LotNo` | `nvarchar(50)` | NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `PolicyVersion` | `PolicyVersion` | `int` | NOT NULL | Def=`0` | Policy version. |
| `ProductionBalLotId` | `ProductionBalLotId` | `bigint` | NOT NULL | Def=`0` | FK/reference to production WIP/material balance lot (`PrProductionBalLot.Uid`). |
| `RejectedQty` | `RejectedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Rejected quantity. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `Uom` | `Uom` | `nvarchar(10)` | NOT NULL | - | Transaction/line Unit of Measure (`MsUOM.UOM`). |
| `WorkOrderNo` | `WorkOrderNo` | `nvarchar(30)` | NULL | - | Production Work Order document number (`PrWorkOrder.WorkOrderNo`). |

### QaInspection
- **SQL Table:** `dbo.QaInspection` | **Entity:** `ErpWeb.Model.Entities.Quality.QaInspection` | **Role:** Inspection Snapshot
- **Primary Key:** `UID`
- **Foreign Keys:** `(CaseId)` -> `QaCase(UID)`, `(CaseLineId)` -> `QaCaseLine(UID)`
- **Usage:** Latest summary inspection result snapshot (`Result`, `Inspector`, `InspectedAtUtc`, `MeasuredValues`) for a `QaCaseLine`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CaseId` | `CaseId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCase.Uid`. (FK -> `QaCase.UID`) |
| `CaseLineId` | `CaseLineId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCaseLine.Uid`. (FK -> `QaCaseLine.UID`) |
| `InspectedAtUtc` | `InspectedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Inspected timestamp (UTC). |
| `Inspector` | `Inspector` | `nvarchar(20)` | NOT NULL | - | Inspector. |
| `MeasuredValues` | `MeasuredValues` | `nvarchar(500)` | NULL | - | Measured values. |
| `Notes` | `Notes` | `nvarchar(500)` | NULL | - | Notes. |
| `Result` | `Result` | `nvarchar(20)` | NOT NULL | - | Result. |

### QaInspectionAttempt
- **SQL Table:** `dbo.QaInspectionAttempt` | **Entity:** `ErpWeb.Model.Entities.Quality.QaInspectionAttempt` | **Role:** Audit / Inspection
- **Primary Key:** `UID`
- **Foreign Keys:** `(CaseId)` -> `QaCase(UID)`, `(CaseLineId)` -> `QaCaseLine(UID)`
- **Usage:** Append-only history of each inspection attempt (`AttemptNo`, `InspectedQty`, `Result`, `DispositionSnapshot`) per `QaCaseLine`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AttemptNo` | `AttemptNo` | `int` | NOT NULL | Def=`0` | Attempt number. |
| `CaseId` | `CaseId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCase.Uid`. (FK -> `QaCase.UID`) |
| `CaseLineId` | `CaseLineId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCaseLine.Uid`. (FK -> `QaCaseLine.UID`) |
| `DispositionSnapshot` | `DispositionSnapshot` | `nvarchar(500)` | NULL | - | Disposition point-in-time snapshot. |
| `InspectedAtUtc` | `InspectedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Inspected timestamp (UTC). |
| `InspectedQty` | `InspectedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Inspected quantity. |
| `Inspector` | `Inspector` | `nvarchar(20)` | NOT NULL | - | Inspector. |
| `MeasuredValues` | `MeasuredValues` | `nvarchar(500)` | NULL | - | Measured values. |
| `Notes` | `Notes` | `nvarchar(500)` | NULL | - | Notes. |
| `ProductionBalLotId` | `ProductionBalLotId` | `bigint` | NULL | - | FK/reference to production WIP/material balance lot (`PrProductionBalLot.Uid`). |
| `Reason` | `Reason` | `nvarchar(250)` | NULL | - | Reason. |
| `Result` | `Result` | `nvarchar(20)` | NOT NULL | - | Result. |
| `SourceHeaderId` | `SourceHeaderId` | `bigint` | NULL | - | Source header id. |
| `SourceIdentity` | `SourceIdentity` | `nvarchar(200)` | NULL | - | Source identity. |

### QaLogicalHold
- **SQL Table:** `dbo.QaLogicalHold` | **Entity:** `ErpWeb.Model.Entities.Quality.QaLogicalHold` | **Role:** Hold / Control
- **Primary Key:** `UID`
- **Foreign Keys:** `(CaseId)` -> `QaCase(UID)`, `(CaseLineId)` -> `QaCaseLine(UID)`
- **Usage:** Logical QA hold reserving `ReservedBaseQty` on a `ProductionBalLot` (`ACTIVE`/`RELEASED`) to prevent downstream WIP/FG consumption until QA release.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CaseId` | `CaseId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCase.Uid`. (FK -> `QaCase.UID`) |
| `CaseLineId` | `CaseLineId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCaseLine.Uid`. (FK -> `QaCaseLine.UID`) |
| `Cause` | `Cause` | `nvarchar(30)` | NOT NULL | - | Cause. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `ProductionBalLotId` | `ProductionBalLotId` | `bigint` | NOT NULL | Def=`0` | FK/reference to production WIP/material balance lot (`PrProductionBalLot.Uid`). |
| `ReleasedAtUtc` | `ReleasedAtUtc` | `datetime2` | NULL | - | Released timestamp (UTC). |
| `ReservedBaseQty` | `ReservedBaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Reserved base quantity. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |

### QaNonGoodAllocation
- **SQL Table:** `dbo.QaNonGoodAllocation` | **Entity:** `ErpWeb.Model.Entities.Quality.QaNonGoodAllocation` | **Role:** Gate / Allocation
- **Primary Key:** `UID`
- **Foreign Keys:** `(GrantId)` -> `QaNonGoodGrant(UID)`
- **Usage:** Tracks consumption of a `QaNonGoodGrant` by posted `ProductionOutput` records.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`0` | Revision number of the source document. |
| `GrantId` | `GrantId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning QA grant row. (FK -> `QaNonGoodGrant.UID`) |
| `PostedAtUtc` | `PostedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the posting occurred. |
| `PostingOperationId` | `PostingOperationId` | `uniqueidentifier` | NULL | - | Unique GUID correlating all ledger/history rows created by a single post operation. |
| `ProductionOutputId` | `ProductionOutputId` | `bigint` | NOT NULL | Def=`0` | Production output id. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `ReversedAtUtc` | `ReversedAtUtc` | `datetime2` | NULL | - | Reversed timestamp (UTC). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |

### QaNonGoodGrant
- **SQL Table:** `dbo.QaNonGoodGrant` | **Entity:** `ErpWeb.Model.Entities.Quality.QaNonGoodGrant` | **Role:** Gate / Grant
- **Primary Key:** `UID`
- **Foreign Keys:** `(CaseId)` -> `QaCase(UID)`, `(CaseLineId)` -> `QaCaseLine(UID)`
- **Usage:** QA authorization grant for non-good / scrap / reject production output (`ProductionOutputId`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AcceptedQty` | `AcceptedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Accepted quantity. |
| `ApprovedAtUtc` | `ApprovedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Approved timestamp (UTC). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CaseId` | `CaseId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCase.Uid`. (FK -> `QaCase.UID`) |
| `CaseLineId` | `CaseLineId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCaseLine.Uid`. (FK -> `QaCaseLine.UID`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `DocumentNo` | `DocumentNo` | `nvarchar(30)` | NULL | - | Document number. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `LineKey` | `LineKey` | `int` | NOT NULL | Def=`0` | Line key. |
| `LotNo` | `LotNo` | `nvarchar(50)` | NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `PolicyVersion` | `PolicyVersion` | `int` | NOT NULL | Def=`0` | Policy version. |
| `ProductionOutputId` | `ProductionOutputId` | `bigint` | NOT NULL | Def=`0` | Production output id. |
| `RejectedQty` | `RejectedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Rejected quantity. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `Uom` | `Uom` | `nvarchar(10)` | NOT NULL | - | Transaction/line Unit of Measure (`MsUOM.UOM`). |
| `WorkOrderNo` | `WorkOrderNo` | `nvarchar(30)` | NULL | - | Production Work Order document number (`PrWorkOrder.WorkOrderNo`). |

### QaPhysicalAllocation
- **SQL Table:** `dbo.QaPhysicalAllocation` | **Entity:** `ErpWeb.Model.Entities.Quality.QaPhysicalAllocation` | **Role:** Hold / Allocation
- **Primary Key:** `UID`
- **Foreign Keys:** `(HoldId)` -> `QaPhysicalHold(UID)`
- **Usage:** Tracks physical stock movement batches (`IvTrxBatch`) that draw against or release a `QaPhysicalHold`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BatchDetailId` | `BatchDetailId` | `int` | NOT NULL | Def=`0` | Batch detail id. |
| `BatchNo` | `BatchNo` | `int` | NOT NULL | Def=`0` | Sequential inventory transaction batch number (`IvTrxBatch.BatchNo`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `HoldId` | `HoldId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning QA physical hold (`QaPhysicalHold.Uid`). (FK -> `QaPhysicalHold.UID`) |
| `PostedAtUtc` | `PostedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the posting occurred. |
| `PostingOperationId` | `PostingOperationId` | `uniqueidentifier` | NULL | - | Unique GUID correlating all ledger/history rows created by a single post operation. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `ReversedAtUtc` | `ReversedAtUtc` | `datetime2` | NULL | - | Reversed timestamp (UTC). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `TrxType` | `TrxType` | `nvarchar(10)` | NOT NULL | - | Inventory transaction type code (`MR`, `CR`, `GR`, `NG`, `FG`, `PRTN`, `PADJ`, `VR`, `TR`, `IP`, `MI`, `SC`, `ADJ`, `SP`). |

### QaPhysicalHold
- **SQL Table:** `dbo.QaPhysicalHold` | **Entity:** `ErpWeb.Model.Entities.Quality.QaPhysicalHold` | **Role:** Hold / Control
- **Primary Key:** `UID`
- **Foreign Keys:** `(CaseId)` -> `QaCase(UID)`, `(CaseLineId)` -> `QaCaseLine(UID)`
- **Usage:** Physical QA hold reserving `ReservedBaseQty` on an inventory `IvBalLoc` slice (`ItemCode`, `Warehouse`, `Location`, `LotNo`, `ItemStatus`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BalLocId` | `BalLocId` | `int` | NOT NULL | Def=`0` | FK/reference to physical inventory slice (`IvBalLoc.Id`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CaseId` | `CaseId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCase.Uid`. (FK -> `QaCase.UID`) |
| `CaseLineId` | `CaseLineId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCaseLine.Uid`. (FK -> `QaCaseLine.UID`) |
| `Cause` | `Cause` | `nvarchar(30)` | NOT NULL | - | Cause. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `ItemStatus` | `ItemStatus` | `nvarchar(10)` | NOT NULL | - | Physical stock condition status (`IvStatus.IStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NOT NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `LotNo` | `LotNo` | `nvarchar(50)` | NOT NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `ReleasedAtUtc` | `ReleasedAtUtc` | `datetime2` | NULL | - | Released timestamp (UTC). |
| `ReservedBaseQty` | `ReservedBaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Reserved base quantity. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(20)` | NOT NULL | - | Warehouse facility code (`IvWarehouse`). |

### QaPolicy
- **SQL Table:** `dbo.QaPolicy` | **Entity:** `ErpWeb.Model.Entities.Quality.QaPolicy` | **Role:** Configuration
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Company-level QA policy (`Enabled`, `IncomingInspectionEnabled`, `FinalFgInspectionEnabled`, `LogicalHoldEnabled`, `PhysicalHoldEnabled`, `NonGoodEnabled`, `InspectorApproverSeparation`). Record-only in Phase 1 unless gates are enabled.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `Enabled` | `Enabled` | `bit` | NOT NULL | Def=`False` | Feature/policy enablement flag. |
| `FinalFgInspectionEnabled` | `FinalFgInspectionEnabled` | `bit` | NOT NULL | Def=`False` | Final finished good inspection enablement flag. |
| `IncomingInspectionEnabled` | `IncomingInspectionEnabled` | `bit` | NOT NULL | Def=`False` | Incoming inspection enablement flag. |
| `InspectorApproverSeparation` | `InspectorApproverSeparation` | `bit` | NOT NULL | Def=`False` | Inspector approver separation. |
| `IsPublished` | `IsPublished` | `bit` | NOT NULL | Def=`False` | True when this policy/configuration version is published and active. |
| `LogicalHoldEnabled` | `LogicalHoldEnabled` | `bit` | NOT NULL | Def=`False` | Logical hold enablement flag. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `NonGoodEnabled` | `NonGoodEnabled` | `bit` | NOT NULL | Def=`False` | Non good enablement flag. |
| `PhysicalHoldEnabled` | `PhysicalHoldEnabled` | `bit` | NOT NULL | Def=`False` | Physical hold enablement flag. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Version` | `Version` | `int` | NOT NULL | Def=`0` | Version / revision number. |

### QaReceiptAllocation
- **SQL Table:** `dbo.QaReceiptAllocation` | **Entity:** `ErpWeb.Model.Entities.Quality.QaReceiptAllocation` | **Role:** Gate / Allocation
- **Primary Key:** `UID`
- **Foreign Keys:** `(GrantId)` -> `QaReceiptGrant(UID)`
- **Usage:** Tracks consumption/posting of a `QaReceiptGrant` against posted `IvTrxBatch` / `IvTrxBatchDetail` Goods Receipts (and reversals).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BatchDetailId` | `BatchDetailId` | `int` | NOT NULL | Def=`0` | Batch detail id. |
| `BatchNo` | `BatchNo` | `int` | NOT NULL | Def=`0` | Sequential inventory transaction batch number (`IvTrxBatch.BatchNo`). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `DocumentRevision` | `DocumentRevision` | `int` | NOT NULL | Def=`0` | Revision number of the source document. |
| `GrantId` | `GrantId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning QA grant row. (FK -> `QaReceiptGrant.UID`) |
| `PostedAtUtc` | `PostedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the posting occurred. |
| `PostingOperationId` | `PostingOperationId` | `uniqueidentifier` | NULL | - | Unique GUID correlating all ledger/history rows created by a single post operation. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `ReversedAtUtc` | `ReversedAtUtc` | `datetime2` | NULL | - | Reversed timestamp (UTC). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |

### QaReceiptGrant
- **SQL Table:** `dbo.QaReceiptGrant` | **Entity:** `ErpWeb.Model.Entities.Quality.QaReceiptGrant` | **Role:** Gate / Grant
- **Primary Key:** `UID`
- **Foreign Keys:** `(CaseId)` -> `QaCase(UID)`, `(CaseLineId)` -> `QaCaseLine(UID)`
- **Usage:** Approved incoming-inspection grant linked to a `QaCaseLine` and PO delivery (`DeliveryInstanceId`, `PoNo`), recording `AcceptedQty` and `RejectedQty`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AcceptedQty` | `AcceptedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Accepted quantity. |
| `ApprovedAtUtc` | `ApprovedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Approved timestamp (UTC). |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CaseId` | `CaseId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCase.Uid`. (FK -> `QaCase.UID`) |
| `CaseLineId` | `CaseLineId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `QaCaseLine.Uid`. (FK -> `QaCaseLine.UID`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `DeliveryInstanceId` | `DeliveryInstanceId` | `uniqueidentifier` | NOT NULL | Def=`00000000-0000-0000-0000-000000000000` | Delivery instance id. |
| `DeliveryNote` | `DeliveryNote` | `nvarchar(50)` | NULL | - | Delivery note. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `LineKey` | `LineKey` | `int` | NOT NULL | Def=`0` | Line key. |
| `LotNo` | `LotNo` | `nvarchar(50)` | NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `PoLineNo` | `PoLineNo` | `smallint` | NULL | - | Purchase order line number. |
| `PoNo` | `PoNo` | `nvarchar(30)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PoRelNo` | `PoRelNo` | `smallint` | NULL | - | Purchase Order release/revision number (`0` or `1`+). |
| `PolicyVersion` | `PolicyVersion` | `int` | NOT NULL | Def=`0` | Policy version. |
| `RejectedQty` | `RejectedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Rejected quantity. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `SupplierCode` | `SupplierCode` | `nvarchar(20)` | NULL | - | Supplier account code (`POSupplier.SuppCode`). |
| `Uom` | `Uom` | `nvarchar(10)` | NOT NULL | - | Transaction/line Unit of Measure (`MsUOM.UOM`). |
