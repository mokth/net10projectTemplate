# Module 3: Procurement / Purchase Tables

> [!NOTE]
> Generated directly from `ErpWeb.Model.Data.AppDbContext` EF Core SQL Server metadata (`277` total tables) and entity source annotations.

## Module Summary Points

- **49 tables** covering Masters, PR, Sourcing/RFQ, Multi-level Approvals, PO, Purchase Invoice, Cost Settlement/Adjustments, CDN, and Self-Billed e-Invoice.
- **Live vs Legacy Supplier Master**: Active Purchase & Subcon workflows use `POSupplier` (keyed by `CompanyCode + BranchCode + SuppCode`) and `POSupplierAdd`. `POVendor` (`CompanyCode + CustCode`) and `POCJ`/`POCJDetail` are legacy schema tables without active V2 UI/service writers.
- **Sourcing (`PoSourcing*`) & Approval (`PoApproval*`)**: `PoSourcingHdr` manages RFQ -> Supplier Quotes -> Award -> Conversion to PR/PO. `PoApprovalPolicy`/`Band`/`Level` evaluate multi-level approval workflows tracked in `PoApprovalInstance` + `PoApprovalDecision` + `PoApprovalEvent`.
- **GR vs Invoice vs Cost Settlement**: Goods Receipt (`GR` / `NG` in `IvTrxBatch`) values stock at frozen PO/GR cost (`RECEIPT_ACTUAL`). `POInvoice` (`INV` or qty-only `CN`) does **not** move physical stock; invoice-vs-receipt variances are bridged immutably in `PurchaseReceiptCostSettlement` and `PurchaseCostAdjustment`.
- **Financial CDN vs Self-Billed e-Invoice**: `PoCdn` handles financial supplier adjustments and optional Vendor Return (`VR`) batches. `POSbInvoice` (type `11`) and `POSbCdn` (types `12`/`13`) handle LHDN Self-Billed e-Invoices (buyer = Customer, vendor = Supplier in payload) with zero stock/AP impact.

## Table List & Quick Usage

| # | SQL Table | Entity Class | Role | Primary Key | Usage |
|---|---|---|---|---|---|
| 1 | [POAttachFile](#poattachfile) | `PoAttachFile` | Attachment | `CompanyCode`, `BranchCode`, `DocID`, `DocName` | File attachments linked to a Purchase Order (`PoOrder`). |
| 2 | [POAuthorised](#poauthorised) | `PoAuthorised` | Master | `CompanyCode`, `Authorised` | Authorised PO/PR signatory master (`POAuthorised`). |
| 3 | [POBuyer](#pobuyer) | `PoBuyer` | Master | `CompanyCode`, `BuyerCode` | Buyer master (`POBuyer`) used on PRs, RFQs, and POs. |
| 4 | [POBuyingTerm](#pobuyingterm) | `PoBuyingTerm` | Master | `CompanyCode`, `BuyingTerm` | Purchasing Incoterms / buying terms master (`POBuyingTerm`, e.g., FOB, CIF, EXW). |
| 5 | [POCJ](#pocj) | `PoCj` | Transaction Header (Legacy) | `CompanyCode`, `BranchCode`, `CJNo`, `RelNo` | Legacy blanket/contract job header (`POCJ`). Mapped in `AppDbContext`; no active UI/service consumer. |
| 6 | [POCJDetail](#pocjdetail) | `PoCjDetail` | Transaction Line (Legacy) | `CompanyCode`, `BranchCode`, `CJNo`, `RelNo`, `Line` | Legacy blanket/contract job lines (`POCJDetail`). Mapped in `AppDbContext`; no active UI/service consumer. |
| 7 | [POCategory](#pocategory) | `PoCategory` | Master | `CompanyCode`, `Category` | Purchasing item/spend category master (`POCategory`). |
| 8 | [PODesc](#podesc) | `PoDesc` | Master | `CompanyCode`, `ItemDesc` | Reusable non-stock item description and default unit price catalog (`PODesc`). |
| 9 | [PODetail](#podetail) | `PoOrderDetail` | Transaction Line | `CompanyCode`, `BranchCode`, `PONo`, `PORelNo`, `Line` | Purchase Order line items (`PoOrder`), tracking ordered, received (`GR`), invoiced, and balance quantities, unit price, tax, and tolerances. |
| 10 | [POInvoice](#poinvoice) | `PoInvoice` | Transaction Header | `CompanyCode`, `BranchCode`, `DocNo` | Purchase Invoice / Vendor Bill header (`InvNo`, `Type = INV` or quantity-only PO/GR correction `CN`), matching PO/GR lines without driving physical stock movement. |
| 11 | [POInvoiceDetail](#poinvoicedetail) | `PoInvoiceDetail` | Transaction Line | `CompanyCode`, `BranchCode`, `DocNo`, `Line` | Purchase Invoice line items (`PoInvoice`) linked to PO/GR receipts, capturing billed qty, unit price, tax, and GL code. |
| 12 | [POOrder](#poorder) | `PoOrder` | Transaction Header | `CompanyCode`, `BranchCode`, `PONo`, `PORelNo` | Purchase Order header (`PoNo`, `PoRelNo`). Tracks supplier, ship-to, currency, terms, approval stamps, `Status`, `FinClosed`, and close audit. |
| 13 | [POPR](#popr) | `PoPr` | Transaction Header | `CompanyCode`, `BranchCode`, `PRNo` | Purchase Requisition header (`PRNo`) capturing requester, department, project, required date, approval status, and conversion status. |
| 14 | [POPRAttachFile](#poprattachfile) | `PoPrAttachFile` | Attachment | `CompanyCode`, `BranchCode`, `DocID`, `DocName` | File attachments uploaded to a Purchase Requisition (`PoPr`). |
| 15 | [POPRDtl](#poprdtl) | `PoPrDetail` | Transaction Line | `CompanyCode`, `BranchCode`, `PRNo`, `Line` | Purchase Requisition lines (`PoPr`) specifying stock/non-stock item, qty, UOM, estimated price, Work Order link, and ordered/balance qty. |
| 16 | [POPurItem](#popuritem) | `PoPurItem` | Master | `ID` | Indirect / non-stock purchase item master (`POPurItem`) storing default vendor, MOQ, lead time, and purchase GL code. |
| 17 | [POSbCdn](#posbcdn) | `PoSbCdn` | Transaction Header | `CompanyCode`, `BranchCode`, `DocNo` | Self-Billed Purchase Credit / Debit Note header (LHDN e-Invoice types `12`/`13`), referencing an already-`VALID` originating `PoSbInvoice` UUID. |
| 18 | [POSbCdnDetail](#posbcdndetail) | `PoSbCdnDetail` | Transaction Line | `CompanyCode`, `BranchCode`, `DocNo`, `Line` | Quantity-bearing line of a `PoSbCdn` (tax-only lines are rejected by validator). |
| 19 | [POSbInvoice](#posbinvoice) | `PoSbInvoice` | Transaction Header | `CompanyCode`, `BranchCode`, `DocNo` | Self-Billed Purchase Invoice header (LHDN e-Invoice type `11`; company = issuer/buyer, vendor = supplier). Slim e-Invoice document with no PO/GR/stock effect. |
| 20 | [POSbInvoiceDetail](#posbinvoicedetail) | `PoSbInvoiceDetail` | Transaction Line | `CompanyCode`, `BranchCode`, `DocNo`, `Line` | Line of a `PoSbInvoice` carrying quantity, UNECE UOM, unit price, net amount, tax, and LHDN classification. |
| 21 | [POSupplier](#posupplier) | `PoSupplier` | Master | `CompanyCode`, `BranchCode`, `SuppCode` | Active Supplier / Vendor Master (`POSupplier`, keyed by `CompanyCode + BranchCode + SuppCode`) storing addresses, TIN/BRN/SST, bank details, payment terms, currency, GL code, category, and active/suspend flags. |
| 22 | [POSupplierAdd](#posupplieradd) | `PoSupplierAdd` | Master Extension | `CompanyCode`, `BranchCode`, `SuppCode`, `Line` | Additional pickup/branch addresses for a supplier (`PoSupplier`). |
| 23 | [POVendor](#povendor) | `PoVendor` | Master (Legacy) | `CompanyCode`, `CustCode` | Legacy vendor master (`POVendor`, keyed by `CompanyCode + CustCode`). Retained for schema compatibility; active Purchase and Subcon services use `PoSupplier`. |
| 24 | [POVendorByItem](#povendorbyitem) | `PoVendorByItem` | Master | `ID` | Approved supplier-by-item price, MOQ, lead time, and price tolerance master (`POVendorByItem`). |
| 25 | [PoApprovalAssignee](#poapprovalassignee) | `ProcurementApprovalAssignee` | Workflow Child | `UID` | Concrete user/role assignees resolved for the current `ProcurementApprovalInstance`. |
| 26 | [PoApprovalBand](#poapprovalband) | `ProcurementApprovalBand` | Configuration | `UID` | Amount/value threshold bands within a `ProcurementApprovalPolicy`. |
| 27 | [PoApprovalCutoverExemption](#poapprovalcutoverexemption) | `ProcurementApprovalCutoverExemption` | Workflow Audit | `UID` | Immutable record granting cutover exemption to legacy PR/PO drafts when an approval policy is enabled. |
| 28 | [PoApprovalDecision](#poapprovaldecision) | `ProcurementApprovalDecision` | Workflow Audit | `UID` | Immutable record of each approver's `APPROVE`/`REJECT`/`RETURN` decision and remarks. |
| 29 | [PoApprovalEvent](#poapprovalevent) | `ProcurementApprovalEvent` | Workflow Audit | `UID` | Immutable audit trail of approval workflow submissions, level advances, reassignments, and policy changes. |
| 30 | [PoApprovalInstance](#poapprovalinstance) | `ProcurementApprovalInstance` | Workflow Header | `UID` | Active or historical approval workflow instance for a specific `PR` or `PO` revision (`PENDING`/`APPROVED`/`REJECTED`/`RETURNED`/`WITHDRAWN`/`SUPERSEDED`). |
| 31 | [PoApprovalLevel](#poapprovallevel) | `ProcurementApprovalLevel` | Configuration | `UID` | Sequential approval levels inside a `ProcurementApprovalBand` (e.g., `ANY` vs `ALL` match mode). |
| 32 | [PoApprovalLevelAssignee](#poapprovallevelassignee) | `ProcurementApprovalLevelAssignee` | Configuration | `UID` | Default user or role assignees configured for a `ProcurementApprovalLevel`. |
| 33 | [PoApprovalPolicy](#poapprovalpolicy) | `ProcurementApprovalPolicy` | Configuration | `UID` | Company-scoped multi-level approval policy header per document type (`PR` or `PO`), versioned with cutover mode. |
| 34 | [PoCdn](#pocdn) | `PoCdn` | Transaction Header | `CompanyCode`, `BranchCode`, `DocNo` | Purchase Credit / Debit Note header (`CdnNo`) for financial supplier adjustments and optional Vendor Return (`VR`) physical batch linkage. Phase 1 is operational only (no AP/GL posting yet). |
| 35 | [PoCdnDetail](#pocdndetail) | `PoCdnDetail` | Transaction Line | `CompanyCode`, `BranchCode`, `DocNo`, `Line` | Line of a `PoCdn` (either a normal quantity-bearing financial/return line OR a mutually exclusive tax-only line). |
| 36 | [PoDeliveryFollowUp](#podeliveryfollowup) | `PoDeliveryFollowUp` | Audit / Expediting | `Id` | Append-only supplier delivery follow-up notes tied to a specific PO revision and line. |
| 37 | [PoSourcingAttachment](#posourcingattachment) | `PoSourcingAttachment` | Attachment | `UID` | Attachments scoped to an RFQ (`RFQ`) or Supplier Quote (`QUOTE`) in `PoSourcingHdr`. |
| 38 | [PoSourcingAward](#posourcingaward) | `PoSourcingAward` | Transaction Child | `UID` | Sourcing award proposal/approval header (`PROPOSED`/`APPROVED`/`REJECTED`/`SUPERSEDED`) under `PoSourcingHdr`. |
| 39 | [PoSourcingAwardLine](#posourcingawardline) | `PoSourcingAwardLine` | Transaction Child | `UID` | Awarded supplier, quantity, UOM, and unit price per sourcing line under `PoSourcingAward`. |
| 40 | [PoSourcingConversion](#posourcingconversion) | `PoSourcingConversion` | Transaction Child | `UID` | Tracks conversion of an approved `PoSourcingAward` into target PRs or POs (`ACTIVE`/`RELEASED`/`DETACHED_QUARANTINED`). |
| 41 | [PoSourcingConversionLine](#posourcingconversionline) | `PoSourcingConversionLine` | Transaction Child | `UID` | Line-level mapping from `PoSourcingAwardLine` to generated `PoPrDetail` / `PoOrderDetail`. |
| 42 | [PoSourcingEvent](#posourcingevent) | `PoSourcingEvent` | Audit | `UID` | Immutable audit trail of all lifecycle events in a Sourcing/RFQ workflow. |
| 43 | [PoSourcingHdr](#posourcinghdr) | `PoSourcingHdr` | Transaction Header | `UID` | RFQ / Sourcing event header (`SourcingNo`) created directly or from a PR (`SourceType = DIRECT/PR`), tracking reply deadline, buyer, and status (`DRAFT` -> `COLLECTING_QUOTES` -> `AWARDED` -> `CONVERTED`). |
| 44 | [PoSourcingLine](#posourcingline) | `PoSourcingLine` | Transaction Line | `UID` | Requested items/quantities on a `PoSourcingHdr` RFQ. |
| 45 | [PoSourcingQuote](#posourcingquote) | `PoSourcingQuote` | Transaction Child | `UID` | Supplier quotation header received for a `PoSourcingHdr` (currency, validity, freight allocation mode, lead time). |
| 46 | [PoSourcingQuoteLine](#posourcingquoteline) | `PoSourcingQuoteLine` | Transaction Child | `UID` | Quoted unit prices, MOQ, lead time, and line status (`QUOTED`/`NO_QUOTE`) under a `PoSourcingQuote`. |
| 47 | [PoSourcingSupplier](#posourcingsupplier) | `PoSourcingSupplier` | Transaction Child | `UID` | Invited suppliers and their response status (`INVITED`/`QUOTED`/`DECLINED`/`WITHDRAWN`) on a `PoSourcingHdr`. |
| 48 | [PurchaseCostAdjustment](#purchasecostadjustment) | `PurchaseCostAdjustment` | Ledger Evidence | `Id` | Immutable audit row recording procurement price/cost variance adjustments against inventory or COGS. |
| 49 | [PurchaseReceiptCostSettlement](#purchasereceiptcostsettlement) | `PurchaseReceiptCostSettlement` | Ledger Evidence | `Id` | Immutable slice linking a `PoInvoiceDetail` line to one exact Goods Receipt (`GR`) `StockValuationFact`, tracking receipt-vs-invoice cost settlement. |

---

## Detailed Table & Column Reference

### POAttachFile
- **SQL Table:** `dbo.POAttachFile` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoAttachFile` | **Role:** Attachment
- **Primary Key:** `CompanyCode`, `BranchCode`, `DocID`, `DocName`
- **Foreign Keys:** None
- **Usage:** File attachments linked to a Purchase Order (`PoOrder`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `DocID` | `DocId` | `nvarchar(50)` | NOT NULL | PK | Doc id. |
| `DocName` | `DocName` | `nvarchar(200)` | NOT NULL | PK | Doc name. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `DocKey` | `DocKey` | `nvarchar(30)` | NOT NULL | - | Doc key. |
| `DocPath` | `DocPath` | `nvarchar(500)` | NULL | - | Doc path. |
| `RevNo` | `RevNo` | `nvarchar(20)` | NULL | - | Revision/reversal number. |

### POAuthorised
- **SQL Table:** `dbo.POAuthorised` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoAuthorised` | **Role:** Master
- **Primary Key:** `CompanyCode`, `Authorised`
- **Foreign Keys:** None
- **Usage:** Authorised PO/PR signatory master (`POAuthorised`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `Authorised` | `Authorised` | `nvarchar(20)` | NOT NULL | PK | Authorised. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Email` | `Email` | `nvarchar(100)` | NULL | - | Email. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `MobileNo` | `MobileNo` | `nvarchar(50)` | NULL | - | Mobile number. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `Name` | `Name` | `nvarchar(100)` | NULL | - | Name. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### POBuyer
- **SQL Table:** `dbo.POBuyer` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoBuyer` | **Role:** Master
- **Primary Key:** `CompanyCode`, `BuyerCode`
- **Foreign Keys:** None
- **Usage:** Buyer master (`POBuyer`) used on PRs, RFQs, and POs.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BuyerCode` | `BuyerCode` | `nvarchar(20)` | NOT NULL | PK | Buyer code. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `BuyerDesc` | `BuyerDesc` | `nvarchar(200)` | NULL | - | Buyer description. |
| `BuyerName` | `BuyerName` | `nvarchar(100)` | NULL | - | Buyer name. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### POBuyingTerm
- **SQL Table:** `dbo.POBuyingTerm` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoBuyingTerm` | **Role:** Master
- **Primary Key:** `CompanyCode`, `BuyingTerm`
- **Foreign Keys:** None
- **Usage:** Purchasing Incoterms / buying terms master (`POBuyingTerm`, e.g., FOB, CIF, EXW).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BuyingTerm` | `BuyingTerm` | `nvarchar(20)` | NOT NULL | PK | Buying term. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Description` | `Description` | `nvarchar(200)` | NULL | - | Description. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### POCJ
- **SQL Table:** `dbo.POCJ` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoCj` | **Role:** Transaction Header (Legacy)
- **Primary Key:** `CompanyCode`, `BranchCode`, `CJNo`, `RelNo`
- **Foreign Keys:** None
- **Usage:** Legacy blanket/contract job header (`POCJ`). Mapped in `AppDbContext`; no active UI/service consumer.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `CJNo` | `CjNo` | `nvarchar(30)` | NOT NULL | PK | Cj number. |
| `RelNo` | `RelNo` | `int` | NOT NULL | PK, Def=`0` | Release/revision number. |
| `CJBalQty` | `CjBalQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Cj balance quantity. |
| `CJDtFrom` | `CjDtFrom` | `datetime2` | NULL | - | Cj date from. |
| `CJDtTo` | `CjDtTo` | `datetime2` | NULL | - | Cj date to. |
| `CJOrderQty` | `CjOrderQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Cj order quantity. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `ICode` | `ICode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `Remark` | `Remark` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### POCJDetail
- **SQL Table:** `dbo.POCJDetail` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoCjDetail` | **Role:** Transaction Line (Legacy)
- **Primary Key:** `CompanyCode`, `BranchCode`, `CJNo`, `RelNo`, `Line`
- **Foreign Keys:** `(CompanyCode, BranchCode, CJNo, RelNo)` -> `POCJ(CompanyCode, BranchCode, CJNo, RelNo)`
- **Usage:** Legacy blanket/contract job lines (`POCJDetail`). Mapped in `AppDbContext`; no active UI/service consumer.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `POCJ.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `POCJ.BranchCode`) |
| `CJNo` | `CjNo` | `nvarchar(30)` | NOT NULL | PK, FK | Cj number. (FK -> `POCJ.CJNo`) |
| `RelNo` | `RelNo` | `int` | NOT NULL | PK, FK, Def=`0` | Release/revision number. (FK -> `POCJ.RelNo`) |
| `Line` | `Line` | `int` | NOT NULL | PK, Def=`0` | Line. |
| `CJDBalQty` | `CjdBalQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Cjd balance quantity. |
| `CJDOrderQty` | `CjdOrderQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Cjd order quantity. |
| `ICode` | `ICode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |

### POCategory
- **SQL Table:** `dbo.POCategory` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoCategory` | **Role:** Master
- **Primary Key:** `CompanyCode`, `Category`
- **Foreign Keys:** None
- **Usage:** Purchasing item/spend category master (`POCategory`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `Category` | `Category` | `nvarchar(20)` | NOT NULL | PK | Category. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Description` | `Description` | `nvarchar(200)` | NULL | - | Description. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### PODesc
- **SQL Table:** `dbo.PODesc` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoDesc` | **Role:** Master
- **Primary Key:** `CompanyCode`, `ItemDesc`
- **Foreign Keys:** None
- **Usage:** Reusable non-stock item description and default unit price catalog (`PODesc`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `ItemDesc` | `ItemDesc` | `nvarchar(200)` | NOT NULL | PK | Item description. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `DeptCode` | `DeptCode` | `nvarchar(20)` | NULL | - | Department code (`MsDept.DeptCode`). |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NULL | - | Unit selling or purchase price. |

### PODetail
- **SQL Table:** `dbo.PODetail` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoOrderDetail` | **Role:** Transaction Line
- **Primary Key:** `CompanyCode`, `BranchCode`, `PONo`, `PORelNo`, `Line`
- **Foreign Keys:** `(CompanyCode, BranchCode, PONo, PORelNo)` -> `POOrder(CompanyCode, BranchCode, PONo, PORelNo)`
- **Usage:** Purchase Order line items (`PoOrder`), tracking ordered, received (`GR`), invoiced, and balance quantities, unit price, tax, and tolerances.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `POOrder.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `POOrder.BranchCode`) |
| `PONo` | `PoNo` | `nvarchar(30)` | NOT NULL | PK, FK | Purchase Order document number (`POOrder.PoNo`). (FK -> `POOrder.PONo`) |
| `PORelNo` | `PoRelNo` | `smallint` | NOT NULL | PK, FK, Def=`0` | Purchase Order release/revision number (`0` or `1`+). (FK -> `POOrder.PORelNo`) |
| `Line` | `Line` | `smallint` | NOT NULL | PK, Def=`0` | Line. |
| `Amount` | `Amount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line gross amount before line discount/tax. |
| `BalanceQty` | `BalanceQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Balance quantity. |
| `CJNo` | `CjNo` | `nvarchar(30)` | NULL | - | Cj number. |
| `CJRelNo` | `CjRelNo` | `int` | NULL | - | Cj release/revision number. |
| `CurCode` | `CurCode` | `nvarchar(20)` | NULL | - | Currency code (`SaCurrency.CurCode`). |
| `Discount` | `Discount` | `decimal(18,6)` | NOT NULL | Def=`0` | Discount. |
| `DiscountType` | `DiscountType` | `nvarchar(20)` | NULL | - | Discount type. |
| `DiscountType1` | `DiscountType1` | `nvarchar(20)` | NULL | - | Discount type 1. |
| `ETADate` | `EtaDate` | `datetime2` | NULL | - | Eta date. |
| `ICode` | `ICode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDes` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `InvoicedQty` | `InvoicedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Invoiced quantity. |
| `IsInclusive` | `IsInclusive` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive. |
| `ItemDiscount` | `ItemDiscount` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount. |
| `ItemDiscount1` | `ItemDiscount1` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 1. |
| `M2UnitPrice` | `M2UnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | M 2 unit unit price. |
| `NetAmount` | `NetAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line net amount after discount and excluding tax. |
| `OneTime` | `OneTime` | `bit` | NULL | - | One time. |
| `OverRecvQty` | `OverRecvQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Over recv quantity. |
| `PackSz` | `PackSz` | `decimal(18,4)` | NOT NULL | Def=`0` | Pack sz. |
| `PODesc` | `PoDesc` | `nvarchar(200)` | NULL | - | Purchase order description. |
| `POPurQty` | `PoPurQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Purchase order pur quantity. |
| `POQty` | `PoQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Purchase order quantity. |
| `POUnitPrice` | `PoUnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Purchase order unit unit price. |
| `PRLineNo` | `PrLineNo` | `smallint` | NULL | - | Purchase requisition line number. |
| `PRNo` | `PrNo` | `nvarchar(30)` | NULL | - | Purchase Requisition document number (`POPR.PRNo`). |
| `ProjID` | `ProjId` | `nvarchar(20)` | NULL | - | Project code (`MsProject.ProjCode`). |
| `PurchaseUOM` | `PurchaseUom` | `nvarchar(10)` | NULL | - | Purchase unit of measure. |
| `RecvDate` | `RecvDate` | `datetime2` | NULL | - | Recv date. |
| `RecvQty` | `RecvQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Recv quantity. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `RepairType` | `RepairType` | `nvarchar(20)` | NULL | - | Repair type. |
| `Requester` | `Requester` | `nvarchar(50)` | NULL | - | Requester. |
| `ReturnQty` | `ReturnQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Return quantity. |
| `ReturnQtyCN` | `ReturnQtyCn` | `decimal(18,4)` | NOT NULL | Def=`0` | Return quantity cn. |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `TaxAmount` | `TaxAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line/header tax amount. |
| `TaxGroup` | `TaxGroup` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `ToWarehouse` | `ToWarehouse` | `nvarchar(20)` | NULL | - | To warehouse. |
| `Trim` | `Trim` | `bit` | NULL | - | Trim. |
| `VendorPartNo` | `VendorPartNo` | `nvarchar(50)` | NULL | - | Vendor part number. |
| `WtQty` | `WtQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Weight quantity. |
| `WtUOM` | `WtUom` | `nvarchar(10)` | NULL | - | Weight unit of measure. |

### POInvoice
- **SQL Table:** `dbo.POInvoice` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoInvoice` | **Role:** Transaction Header
- **Primary Key:** `CompanyCode`, `BranchCode`, `DocNo`
- **Foreign Keys:** None
- **Usage:** Purchase Invoice / Vendor Bill header (`InvNo`, `Type = INV` or quantity-only PO/GR correction `CN`), matching PO/GR lines without driving physical stock movement.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | PK | Transaction document number. |
| `City` | `City` | `nvarchar(50)` | NULL | - | City. |
| `CostingRevision` | `CostingRevision` | `int` | NOT NULL | Def=`0` | Financial stock-cost posting generation. Incremented after a successful rollback so the next primary posting cannot collide with the immutable StockPosting identity. |
| `Country` | `Country` | `nvarchar(50)` | NULL | - | Country. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrRate` | `CurrRate` | `decimal(18,6)` | NOT NULL | Def=`0` | Exchange rate to company base currency. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `DeleteReason` | `DeleteReason` | `nvarchar(250)` | NULL | - | Mandatory reason recorded when archiving/soft-deleting the record. |
| `DeletedAtUtc` | `DeletedAtUtc` | `datetime2` | NULL | - | Soft-delete archive UTC timestamp (`NULL` = active operational record). |
| `DeletedBy` | `DeletedBy` | `nvarchar(20)` | NULL | - | User ID that performed the soft-delete archive. |
| `Dept` | `Dept` | `nvarchar(20)` | NULL | - | Department code (`MsDept.DeptCode`). |
| `DONo` | `DoNo` | `nvarchar(30)` | NULL | - | Delivery Order document number (`SaDO.DoNo`). |
| `DocDate` | `DocDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Doc date. |
| `ExportStatus` | `ExportStatus` | `bit` | NULL | - | Export status. |
| `ExternalDocNo` | `ExternalDocNo` | `nvarchar(50)` | NULL | - | External doc number. |
| `Fax` | `Fax` | `nvarchar(50)` | NULL | - | Fax. |
| `GrossAmnt` | `GrossAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Document gross subtotal before header discount/tax. |
| `InvAddress1` | `InvAddress1` | `nvarchar(100)` | NULL | - | Invoice address 1. |
| `InvAddress2` | `InvAddress2` | `nvarchar(100)` | NULL | - | Invoice address 2. |
| `InvAddress3` | `InvAddress3` | `nvarchar(100)` | NULL | - | Invoice address 3. |
| `InvAddress4` | `InvAddress4` | `nvarchar(100)` | NULL | - | Invoice address 4. |
| `InvNo` | `InvNo` | `nvarchar(30)` | NULL | - | Invoice document number (`SaInvoice.InvNo` or `POInvoice.InvNo`). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PayCode` | `PayCode` | `nvarchar(20)` | NULL | - | Payment term code (`SaPaymentTerm.PayCode`). |
| `PostalCode` | `PostalCode` | `nvarchar(20)` | NULL | - | Postal code. |
| `PostedBy` | `PostedBy` | `nvarchar(20)` | NULL | - | User ID that posted the transaction. |
| `PostedDate` | `PostedDate` | `datetime2` | NULL | - | Timestamp when the transaction batch/document was posted. |
| `Prefix` | `Prefix` | `nvarchar(20)` | NULL | - | Prefix. |
| `PriceTolerance` | `PriceTolerance` | `decimal(18,4)` | NULL | - | Unit price tolerance. |
| `ProjID` | `ProjId` | `nvarchar(20)` | NULL | - | Project code (`MsProject.ProjCode`). |
| `RefNo` | `RefNo` | `nvarchar(50)` | NULL | - | External or cross-document reference number. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RollbackBy` | `RollbackBy` | `nvarchar(20)` | NULL | - | User ID that rolled back the transaction. |
| `RollbackDate` | `RollbackDate` | `datetime2` | NULL | - | Timestamp when the transaction batch was rolled back. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SalesRep` | `SalesRep` | `nvarchar(20)` | NULL | - | Sales representative code (`SaSalesRep.SRepCode`). |
| `State` | `State` | `nvarchar(50)` | NULL | - | State. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `Taxes` | `Taxes` | `decimal(18,2)` | NOT NULL | Def=`0` | Total tax amount on document. |
| `Tel` | `Tel` | `nvarchar(50)` | NULL | - | Telephone number. |
| `TotAmnt` | `TotAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Document grand total amount including taxes. |
| `Type` | `Type` | `nvarchar(20)` | NOT NULL | - | Type. |
| `VendorCode` | `VendorCode` | `nvarchar(60)` | NOT NULL | - | Vendor code. |
| `VendorName` | `VendorName` | `nvarchar(200)` | NULL | - | Vendor name. |

### POInvoiceDetail
- **SQL Table:** `dbo.POInvoiceDetail` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoInvoiceDetail` | **Role:** Transaction Line
- **Primary Key:** `CompanyCode`, `BranchCode`, `DocNo`, `Line`
- **Foreign Keys:** `(CompanyCode, BranchCode, DocNo)` -> `POInvoice(CompanyCode, BranchCode, DocNo)`
- **Usage:** Purchase Invoice line items (`PoInvoice`) linked to PO/GR receipts, capturing billed qty, unit price, tax, and GL code.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `POInvoice.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `POInvoice.BranchCode`) |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | PK, FK | Transaction document number. (FK -> `POInvoice.DocNo`) |
| `Line` | `Line` | `smallint` | NOT NULL | PK, Def=`0` | Line. |
| `Amount` | `Amount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line gross amount before line discount/tax. |
| `CustICode` | `CustICode` | `nvarchar(30)` | NULL | - | Customer i code. |
| `CustPO` | `CustPo` | `nvarchar(50)` | NULL | - | Customer purchase order. |
| `Discount` | `Discount` | `decimal(18,6)` | NOT NULL | Def=`0` | Discount. |
| `ICode` | `ICode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `IDiscountType` | `IDiscountType` | `nvarchar(20)` | NULL | - | I discount type. |
| `IDiscountType1` | `IDiscountType1` | `nvarchar(20)` | NULL | - | I discount type 1. |
| `IsInclusive` | `IsInclusive` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive. |
| `ItemDiscount` | `ItemDiscount` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount. |
| `ItemDiscount1` | `ItemDiscount1` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 1. |
| `ItemDiscount2` | `ItemDiscount2` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 2. |
| `ItemDiscount3` | `ItemDiscount3` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 3. |
| `ItemGLCode` | `ItemGlCode` | `nvarchar(20)` | NULL | - | Item general ledger code. |
| `NetAmount` | `NetAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line net amount after discount and excluding tax. |
| `OneTime` | `OneTime` | `bit` | NULL | - | One time. |
| `POLineNo` | `PoLineNo` | `smallint` | NULL | - | Purchase order line number. |
| `PONo` | `PoNo` | `nvarchar(30)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PORelNo` | `PoRelNo` | `smallint` | NULL | - | Purchase Order release/revision number (`0` or `1`+). |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `ReferencedInvoiceLineNo` | `ReferencedInvoiceLineNo` | `smallint` | NULL | - | Exact source line for `PoInvoice.Type = CN`. A CN must reverse a specific posted INV settlement line; PO identity alone is ambiguous when a PO line was invoiced repeatedly. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SellingUOM` | `SellingUom` | `nvarchar(10)` | NULL | - | Default selling Unit of Measure (`MsUOM.UOM`). |
| `StdCustPSize` | `StdCustPsize` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard customer psize. |
| `StdQty` | `StdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard quantity. |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `TaxAmt` | `TaxAmt` | `decimal(18,2)` | NOT NULL | Def=`0` | Line/header tax amount. |
| `TaxGroup` | `TaxGroup` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Unit selling or purchase price. |
| `WtQty` | `WtQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Weight quantity. |
| `WtUOM` | `WtUom` | `nvarchar(10)` | NULL | - | Weight unit of measure. |

### POOrder
- **SQL Table:** `dbo.POOrder` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoOrder` | **Role:** Transaction Header
- **Primary Key:** `CompanyCode`, `BranchCode`, `PONo`, `PORelNo`
- **Foreign Keys:** None
- **Usage:** Purchase Order header (`PoNo`, `PoRelNo`). Tracks supplier, ship-to, currency, terms, approval stamps, `Status`, `FinClosed`, and close audit.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `PONo` | `PoNo` | `nvarchar(30)` | NOT NULL | PK | Purchase Order document number (`POOrder.PoNo`). |
| `PORelNo` | `PoRelNo` | `smallint` | NOT NULL | PK, Def=`0` | Purchase Order release/revision number (`0` or `1`+). |
| `ApprovedBy` | `ApprovedBy` | `nvarchar(20)` | NULL | - | Approved user ID. |
| `ApprovedOn` | `ApprovedOn` | `datetime2` | NULL | - | Date/time of approved on. |
| `AuthorisedBy` | `AuthorisedBy` | `nvarchar(20)` | NULL | - | Authorised user ID. |
| `Buyer` | `Buyer` | `nvarchar(20)` | NULL | - | Buyer. |
| `BuyingTerm` | `BuyingTerm` | `nvarchar(20)` | NULL | - | Buying term. |
| `CheckBy` | `CheckBy` | `nvarchar(20)` | NULL | - | Check user ID. |
| `CheckOn` | `CheckOn` | `datetime2` | NULL | - | Date/time of check on. |
| `CloseReason` | `CloseReason` | `nvarchar(200)` | NULL | - | Close reason. |
| `ClosedBy` | `ClosedBy` | `nvarchar(20)` | NULL | - | Closed user ID. |
| `ClosedOn` | `ClosedOn` | `datetime2` | NULL | - | Date/time of closed on. |
| `ContactPerson` | `ContactPerson` | `nvarchar(100)` | NULL | - | Contact person. |
| `CostCode` | `CostCode` | `nvarchar(20)` | NULL | - | Cost code. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurCode` | `CurCode` | `nvarchar(20)` | NULL | - | Currency code (`SaCurrency.CurCode`). |
| `DeptCode` | `DeptCode` | `nvarchar(20)` | NULL | - | Department code (`MsDept.DeptCode`). |
| `Discount` | `Discount` | `decimal(18,6)` | NOT NULL | Def=`0` | Discount. |
| `DONo` | `DoNo` | `nvarchar(30)` | NULL | - | Delivery Order document number (`SaDO.DoNo`). |
| `Email` | `Email` | `nvarchar(100)` | NULL | - | Email. |
| `ExpiryDate` | `ExpiryDate` | `datetime2` | NULL | - | Expiry date. |
| `FinClosed` | `FinClosed` | `bit` | NOT NULL | Def=`False` | Financial close flag indicating all expected invoices/settlements for the PO are closed. |
| `FinClosedBy` | `FinClosedBy` | `nvarchar(20)` | NULL | - | Fin closed user ID. |
| `FinClosedOn` | `FinClosedOn` | `datetime2` | NULL | - | Date/time of fin closed on. |
| `HdrType` | `HdrType` | `nvarchar(20)` | NULL | - | Header type. |
| `InvNo` | `InvNo` | `nvarchar(30)` | NULL | - | Invoice document number (`SaInvoice.InvNo` or `POInvoice.InvNo`). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `OneTime` | `OneTime` | `bit` | NULL | - | One time. |
| `OneTime_ItemYN` | `OneTimeItemYn` | `bit` | NULL | - | One time item yes/no flag. |
| `POCosting` | `PoCosting` | `bit` | NULL | - | Purchase order costing. |
| `PODt` | `PoDate` | `datetime2` | NULL | - | Purchase order date. |
| `POType` | `PoType` | `nvarchar(20)` | NULL | - | Purchase order type. |
| `prefix` | `Prefix` | `nvarchar(20)` | NULL | - | Prefix. |
| `PrintCounter` | `PrintCounter` | `int` | NULL | - | Print counter. |
| `ProjID` | `ProjId` | `nvarchar(20)` | NULL | - | Project code (`MsProject.ProjCode`). |
| `QuatationNo` | `QuatationNo` | `nvarchar(50)` | NULL | - | Quatation number. |
| `Ref1` | `Ref1` | `nvarchar(50)` | NULL | - | User-defined reference field 1. |
| `Ref2` | `Ref2` | `nvarchar(50)` | NULL | - | User-defined reference field 2. |
| `Ref3` | `Ref3` | `nvarchar(50)` | NULL | - | User-defined reference field 3. |
| `Ref4` | `Ref4` | `nvarchar(50)` | NULL | - | User-defined reference field 4. |
| `RegNo` | `RegNo` | `nvarchar(50)` | NULL | - | Registration number. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ShipAddress1` | `ShipAddress1` | `nvarchar(100)` | NULL | - | Shipping/delivery address 1. |
| `ShipAddress2` | `ShipAddress2` | `nvarchar(100)` | NULL | - | Shipping/delivery address 2. |
| `ShipAddress3` | `ShipAddress3` | `nvarchar(100)` | NULL | - | Shipping/delivery address 3. |
| `ShipAddress4` | `ShipAddress4` | `nvarchar(100)` | NULL | - | Shipping/delivery address 4. |
| `ShipCity` | `ShipCity` | `nvarchar(50)` | NULL | - | Ship-to city snapshot. |
| `ShipCode` | `ShipCode` | `nvarchar(20)` | NULL | - | Shipping/delivery code. |
| `ShipCountryCode` | `ShipCountryCode` | `nvarchar(50)` | NULL | - | Ship-to country code snapshot. |
| `ShipFax` | `ShipFax` | `nvarchar(50)` | NULL | - | Ship-to fax snapshot. |
| `ShipName` | `ShipName` | `nvarchar(100)` | NULL | - | Ship-to name snapshot. |
| `ShipPostal` | `ShipPostal` | `nvarchar(20)` | NULL | - | Ship-to postal snapshot. |
| `ShipState` | `ShipState` | `nvarchar(50)` | NULL | - | Ship-to state snapshot. |
| `ShipTel` | `ShipTel` | `nvarchar(50)` | NULL | - | Ship-to tel snapshot. |
| `SIRemark` | `SiRemark` | `nvarchar(500)` | NULL | - | Si remark. |
| `POStat` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `TaxAmount` | `TaxAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line/header tax amount. |
| `TaxGrpCode` | `TaxGrpCode` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `TaxPercentage` | `TaxPercentage` | `decimal(18,6)` | NOT NULL | Def=`0` | Tax percentage. |
| `TermCode` | `TermCode` | `nvarchar(20)` | NULL | - | Payment term code (`SaPaymentTerm.PayCode`). |
| `Type` | `Type` | `nvarchar(20)` | NULL | - | Type. |
| `VCode` | `VCode` | `nvarchar(60)` | NULL | - | V code. |
| `VendAddress1` | `VendAddress1` | `nvarchar(100)` | NULL | - | Vendor address 1. |
| `VendAddress2` | `VendAddress2` | `nvarchar(100)` | NULL | - | Vendor address 2. |
| `VendAddress3` | `VendAddress3` | `nvarchar(100)` | NULL | - | Vendor address 3. |
| `VendAddress4` | `VendAddress4` | `nvarchar(100)` | NULL | - | Vendor address 4. |
| `VendCity` | `VendCity` | `nvarchar(50)` | NULL | - | Vendor city snapshot. |
| `VendCode` | `VendCode` | `nvarchar(60)` | NULL | - | Vendor/supplier code. |
| `VendCountryCode` | `VendCountryCode` | `nvarchar(50)` | NULL | - | Vendor country code snapshot. |
| `VendFax` | `VendFax` | `nvarchar(50)` | NULL | - | Vendor fax snapshot. |
| `VendName` | `VendName` | `nvarchar(200)` | NULL | - | Vendor/supplier name snapshot. |
| `VendPostal` | `VendPostal` | `nvarchar(20)` | NULL | - | Vendor postal snapshot. |
| `VendState` | `VendState` | `nvarchar(50)` | NULL | - | Vendor state snapshot. |
| `VendTel` | `VendTel` | `nvarchar(50)` | NULL | - | Vendor tel snapshot. |
| `Website` | `Website` | `nvarchar(100)` | NULL | - | Website. |

### POPR
- **SQL Table:** `dbo.POPR` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoPr` | **Role:** Transaction Header
- **Primary Key:** `CompanyCode`, `BranchCode`, `PRNo`
- **Foreign Keys:** None
- **Usage:** Purchase Requisition header (`PRNo`) capturing requester, department, project, required date, approval status, and conversion status.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `PRNo` | `PrNo` | `nvarchar(30)` | NOT NULL | PK | Purchase Requisition document number (`POPR.PRNo`). |
| `ApprReason` | `ApprReason` | `nvarchar(200)` | NULL | - | Approval reason. |
| `ApprovedBy` | `ApprovedBy` | `nvarchar(20)` | NULL | - | Approved user ID. |
| `ApprovedBy2` | `ApprovedBy2` | `nvarchar(20)` | NULL | - | Approved user ID 2. |
| `ApprovedDate` | `ApprovedDate` | `datetime2` | NULL | - | Approved date. |
| `ApprovedDate2` | `ApprovedDate2` | `nvarchar(50)` | NULL | - | Approved date 2. |
| `AuthorisedBy` | `AuthorisedBy` | `nvarchar(20)` | NULL | - | Authorised user ID. |
| `AuthorisedBy2nd` | `AuthorisedBy2nd` | `nvarchar(20)` | NULL | - | Authorised user ID 2 nd. |
| `CheckedBy` | `CheckedBy` | `nvarchar(20)` | NULL | - | Checked user ID. |
| `CreateDt` | `CreateDt` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Create date. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `DeptCode` | `DeptCode` | `nvarchar(20)` | NULL | - | Department code (`MsDept.DeptCode`). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PONo` | `PoNo` | `nvarchar(30)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PRType` | `PrType` | `nvarchar(20)` | NULL | - | Purchase requisition type. |
| `ProjID` | `ProjId` | `nvarchar(20)` | NULL | - | Project code (`MsProject.ProjCode`). |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `Requester` | `Requester` | `nvarchar(50)` | NULL | - | Requester. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `PRStat` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |

### POPRAttachFile
- **SQL Table:** `dbo.POPRAttachFile` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoPrAttachFile` | **Role:** Attachment
- **Primary Key:** `CompanyCode`, `BranchCode`, `DocID`, `DocName`
- **Foreign Keys:** None
- **Usage:** File attachments uploaded to a Purchase Requisition (`PoPr`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `DocID` | `DocId` | `nvarchar(50)` | NOT NULL | PK | Doc id. |
| `DocName` | `DocName` | `nvarchar(200)` | NOT NULL | PK | Doc name. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `DocKey` | `DocKey` | `nvarchar(30)` | NULL | - | Doc key. |
| `DocName2` | `DocName2` | `nvarchar(200)` | NULL | - | Doc name 2. |

### POPRDtl
- **SQL Table:** `dbo.POPRDtl` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoPrDetail` | **Role:** Transaction Line
- **Primary Key:** `CompanyCode`, `BranchCode`, `PRNo`, `Line`
- **Foreign Keys:** `(WorkOrderMaterialID)` -> `PrWorkOrderMaterial(UID)`, `(CompanyCode, BranchCode, PRNo)` -> `POPR(CompanyCode, BranchCode, PRNo)`
- **Usage:** Purchase Requisition lines (`PoPr`) specifying stock/non-stock item, qty, UOM, estimated price, Work Order link, and ordered/balance qty.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `POPR.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `POPR.BranchCode`) |
| `PRNo` | `PrNo` | `nvarchar(30)` | NOT NULL | PK, FK | Purchase Requisition document number (`POPR.PRNo`). (FK -> `POPR.PRNo`) |
| `Line` | `Line` | `smallint` | NOT NULL | PK, Def=`0` | Line. |
| `Amount` | `Amount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line gross amount before line discount/tax. |
| `BuyingTerm` | `BuyingTerm` | `nvarchar(20)` | NULL | - | Buying term. |
| `Category` | `Category` | `nvarchar(20)` | NULL | - | Category. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `ETADt` | `EtaDt` | `datetime2` | NULL | - | Eta date. |
| `ICd` | `ICode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDes` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `IsInclusive` | `IsInclusive` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive. |
| `OneTime_ItemYN` | `OneTimeItemYn` | `bit` | NULL | - | One time item yes/no flag. |
| `OneTimeVendor` | `OneTimeVendor` | `bit` | NULL | - | One time vendor. |
| `PackSz` | `PackSz` | `decimal(18,4)` | NOT NULL | Def=`0` | Pack sz. |
| `PaymentTerm` | `PaymentTerm` | `nvarchar(20)` | NULL | - | Payment term. |
| `PONo` | `PoNo` | `nvarchar(30)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PurchaseQty` | `PurchaseQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Purchase quantity. |
| `PurchaseUOM` | `PurchaseUom` | `nvarchar(10)` | NULL | - | Purchase unit of measure. |
| `Purpose` | `Purpose` | `nvarchar(250)` | NULL | - | Purpose. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `RepairType` | `RepairType` | `nvarchar(20)` | NULL | - | Repair type. |
| `SOLine` | `SoLine` | `int` | NULL | - | Sales order line. |
| `SONo` | `SoNo` | `nvarchar(30)` | NULL | - | Sales Order document number (`SaSO.SoNo`). |
| `PRStat` | `Status` | `nvarchar(20)` | NULL | - | Current workflow or lifecycle status code. |
| `StdQty` | `StdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard quantity. |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `TaxAmount` | `TaxAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line/header tax amount. |
| `TaxGroup` | `TaxGroup` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `ToWarehouse` | `ToWarehouse` | `nvarchar(20)` | NULL | - | To warehouse. |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Unit selling or purchase price. |
| `VendNm` | `VendNm` | `nvarchar(200)` | NULL | - | Vendor nm. |
| `VendorCd` | `VendorCd` | `nvarchar(60)` | NULL | - | Vendor code. |
| `WorkOrderMaterialID` | `WorkOrderMaterialId` | `bigint` | NULL | FK | Work order material id. (FK -> `PrWorkOrderMaterial.UID`) |
| `WtQty` | `WtQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Weight quantity. |
| `WtUOM` | `WtUom` | `nvarchar(10)` | NULL | - | Weight unit of measure. |

### POPurItem
- **SQL Table:** `dbo.POPurItem` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoPurItem` | **Role:** Master
- **Primary Key:** `ID`
- **Foreign Keys:** None
- **Usage:** Indirect / non-stock purchase item master (`POPurItem`) storing default vendor, MOQ, lead time, and purchase GL code.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `Category` | `Category` | `nvarchar(20)` | NULL | - | Category. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `Dept` | `Dept` | `nvarchar(20)` | NULL | - | Department code (`MsDept.DeptCode`). |
| `ICode` | `ICode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `LeadTime` | `LeadTime` | `int` | NULL | - | Lead time. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `MOQ` | `Moq` | `decimal(18,4)` | NOT NULL | Def=`0` | Minimum order quantity. |
| `PurQty` | `PurQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Pur quantity. |
| `PurUOM` | `PurUom` | `nvarchar(10)` | NULL | - | Default purchasing Unit of Measure (`MsUOM.UOM`). |
| `PurchaseGLCode` | `PurchaseGlCode` | `nvarchar(20)` | NULL | - | Default Purchase expense/inventory GL account code. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NULL | - | Current workflow or lifecycle status code. |
| `SubCategory` | `SubCategory` | `nvarchar(20)` | NULL | - | Sub category. |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NULL | - | Unit selling or purchase price. |
| `VendName` | `VendName` | `nvarchar(200)` | NULL | - | Vendor/supplier name snapshot. |
| `Vendor` | `Vendor` | `nvarchar(60)` | NOT NULL | - | Vendor/supplier code. |
| `VendorPartNo` | `VendorPartNo` | `nvarchar(50)` | NULL | - | Vendor part number. |

### POSbCdn
- **SQL Table:** `dbo.POSbCdn` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSbCdn` | **Role:** Transaction Header
- **Primary Key:** `CompanyCode`, `BranchCode`, `DocNo`
- **Foreign Keys:** None
- **Usage:** Self-Billed Purchase Credit / Debit Note header (LHDN e-Invoice types `12`/`13`), referencing an already-`VALID` originating `PoSbInvoice` UUID.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | PK | Transaction document number. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrRate` | `CurrRate` | `decimal(18,6)` | NOT NULL | Def=`0` | Exchange rate to company base currency. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `DocDate` | `DocDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Doc date. |
| `GrossAmnt` | `GrossAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Amount excluding tax â€” always the sum of the line net amounts. |
| `IRBMError` | `IrbmError` | `nvarchar(500)` | NULL | - | Latest LHDN MyInvois validation/submission error summary. |
| `IRBMORIUUID` | `IrbmOriUuid` | `nvarchar(50)` | NULL | - | The origin invoice's MyInvois UUID, written back at submit. |
| `IRBMOutcome` | `IrbmOutcome` | `nvarchar(30)` | NULL | - | Discriminates a FAILED status into ConfirmedFailure / Unknown. |
| `IRBMSentOn` | `IrbmSentOn` | `datetime2` | NULL | - | Date/time of lhdn irbm myinvois sent on. |
| `IRBMStatus` | `IrbmStatus` | `nvarchar(50)` | NULL | - | Current LHDN MyInvois validation status (`VALID`, `INVALID`, `SUBMITTED`, `CANCELLED`, etc.). |
| `IRBMSubmitID` | `IrbmSubmitId` | `nvarchar(50)` | NULL | - | â”€â”€ LHDN e-Invoice state. Column names/spellings mirror SaInvoice/SaCdn. |
| `IRBMUUID` | `IrbmUuid` | `nvarchar(50)` | NULL | - | Unique LHDN MyInvois document UUID. |
| `IRBMValidOn` | `IrbmValidOn` | `datetime2` | NULL | - | Date/time of lhdn irbm myinvois valid on. |
| `IRNMCancelOn` | `IrnmCancelOn` | `datetime2` | NULL | - | When the LHDN cancellation succeeded (column `IRNMCancelOn`). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `OriginSbInvNo` | `OriginSbInvNo` | `nvarchar(30)` | NULL | - | The originating `PoSbInvoice.DocNo`. A soft reference resolved within the note's own `CompanyCode` + `BranchCode` â€” never a bare number lookup. |
| `PostedBy` | `PostedBy` | `nvarchar(20)` | NULL | - | User ID that posted the transaction. |
| `PostedDate` | `PostedDate` | `datetime2` | NULL | - | Timestamp when the transaction batch/document was posted. |
| `Prefix` | `Prefix` | `nvarchar(20)` | NULL | - | Numbering prefix snapshot (display only). |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RollbackBy` | `RollbackBy` | `nvarchar(20)` | NULL | - | User ID that rolled back the transaction. |
| `RollbackDate` | `RollbackDate` | `datetime2` | NULL | - | Timestamp when the transaction batch was rolled back. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | `NEW` or `POSTED`. Only a POSTED document may be submitted to MyInvois. |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `Taxes` | `Taxes` | `decimal(18,2)` | NOT NULL | Def=`0` | Total tax â€” always the sum of the line tax amounts. |
| `TotAmnt` | `TotAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Total payable = `GrossAmnt` + `Taxes`. Derived, never assigned on its own. |
| `Type` | `Type` | `nvarchar(20)` | NOT NULL | - | `CN` (12) or `DN` (13). Both store positive amounts. |
| `VendorCode` | `VendorCode` | `nvarchar(60)` | NOT NULL | - | Vendor code. |
| `VendorName` | `VendorName` | `nvarchar(200)` | NULL | - | Vendor name. |

### POSbCdnDetail
- **SQL Table:** `dbo.POSbCdnDetail` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSbCdnDetail` | **Role:** Transaction Line
- **Primary Key:** `CompanyCode`, `BranchCode`, `DocNo`, `Line`
- **Foreign Keys:** `(CompanyCode, BranchCode, DocNo)` -> `POSbCdn(CompanyCode, BranchCode, DocNo)`
- **Usage:** Quantity-bearing line of a `PoSbCdn` (tax-only lines are rejected by validator).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `POSbCdn.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `POSbCdn.BranchCode`) |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | PK, FK | Transaction document number. (FK -> `POSbCdn.DocNo`) |
| `Line` | `Line` | `smallint` | NOT NULL | PK, Def=`0` | Line. |
| `Amount` | `Amount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line extension: quantity Ã— unit price, before discount. |
| `Classification` | `Classification` | `nvarchar(50)` | NULL | - | LHDN item classification code. Required by the validator on every line. |
| `Discount` | `Discount` | `decimal(18,6)` | NOT NULL | Def=`0` | Discount. |
| `ICode` | `ICode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `IDiscountType` | `IDiscountType` | `nvarchar(20)` | NULL | - | I discount type. |
| `IDiscountType1` | `IDiscountType1` | `nvarchar(20)` | NULL | - | I discount type 1. |
| `IsInclusive` | `IsInclusive` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive. |
| `ItemDiscount` | `ItemDiscount` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount. |
| `ItemDiscount1` | `ItemDiscount1` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 1. |
| `NetAmount` | `NetAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Net of discount, excluding tax. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Document / purchase UOM quantity. Must be greater than zero to be submissible. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SellingUOM` | `SellingUom` | `nvarchar(10)` | NULL | - | Selling UOM code (display only). |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Purchase UOM code â€” translated to the LHDN UNECE code from `MsUom.UneceUom`. |
| `TaxAmt` | `TaxAmt` | `decimal(18,2)` | NOT NULL | Def=`0` | Line/header tax amount. |
| `TaxGroup` | `TaxGroup` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Unit selling or purchase price. |

### POSbInvoice
- **SQL Table:** `dbo.POSbInvoice` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSbInvoice` | **Role:** Transaction Header
- **Primary Key:** `CompanyCode`, `BranchCode`, `DocNo`
- **Foreign Keys:** None
- **Usage:** Self-Billed Purchase Invoice header (LHDN e-Invoice type `11`; company = issuer/buyer, vendor = supplier). Slim e-Invoice document with no PO/GR/stock effect.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | PK | Transaction document number. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrRate` | `CurrRate` | `decimal(18,6)` | NOT NULL | Def=`0` | Exchange rate to company base currency. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `DocDate` | `DocDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Doc date. |
| `GrossAmnt` | `GrossAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Amount excluding tax â€” always the sum of the line net amounts. |
| `IRBMError` | `IrbmError` | `nvarchar(500)` | NULL | - | Latest LHDN MyInvois validation/submission error summary. |
| `IRBMORIUUID` | `IrbmOriUuid` | `nvarchar(50)` | NULL | - | LHDN IRBM MyInvois ori uuid. |
| `IRBMOutcome` | `IrbmOutcome` | `nvarchar(30)` | NULL | - | Discriminates a FAILED status into ConfirmedFailure / Unknown. |
| `IRBMSentOn` | `IrbmSentOn` | `datetime2` | NULL | - | Date/time of lhdn irbm myinvois sent on. |
| `IRBMStatus` | `IrbmStatus` | `nvarchar(50)` | NULL | - | Current LHDN MyInvois validation status (`VALID`, `INVALID`, `SUBMITTED`, `CANCELLED`, etc.). |
| `IRBMSubmitID` | `IrbmSubmitId` | `nvarchar(50)` | NULL | - | â”€â”€ LHDN e-Invoice state. Column names/spellings mirror SaInvoice/SaCdn so the faÃ§ade's ApplyState/LoadStateAsync cases read and write the same columns as every other family. |
| `IRBMUUID` | `IrbmUuid` | `nvarchar(50)` | NULL | - | Unique LHDN MyInvois document UUID. |
| `IRBMValidOn` | `IrbmValidOn` | `datetime2` | NULL | - | Date/time of lhdn irbm myinvois valid on. |
| `IRNMCancelOn` | `IrnmCancelOn` | `datetime2` | NULL | - | When the LHDN cancellation succeeded (column `IRNMCancelOn`). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PostedBy` | `PostedBy` | `nvarchar(20)` | NULL | - | User ID that posted the transaction. |
| `PostedDate` | `PostedDate` | `datetime2` | NULL | - | Timestamp when the transaction batch/document was posted. |
| `Prefix` | `Prefix` | `nvarchar(20)` | NULL | - | Numbering prefix snapshot (display only). |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RollbackBy` | `RollbackBy` | `nvarchar(20)` | NULL | - | User ID that rolled back the transaction. |
| `RollbackDate` | `RollbackDate` | `datetime2` | NULL | - | Timestamp when the transaction batch was rolled back. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | `NEW` or `POSTED`. Only a POSTED document may be submitted to MyInvois. |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NULL | - | Default tax group for new lines; the LHDN tax type is resolved per line. |
| `Taxes` | `Taxes` | `decimal(18,2)` | NOT NULL | Def=`0` | Total tax â€” always the sum of the line tax amounts. |
| `TotAmnt` | `TotAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Total payable = `GrossAmnt` + `Taxes`. Derived, never assigned on its own. |
| `VendorCode` | `VendorCode` | `nvarchar(60)` | NOT NULL | - | Vendor code. |
| `VendorName` | `VendorName` | `nvarchar(200)` | NULL | - | Vendor name. |

### POSbInvoiceDetail
- **SQL Table:** `dbo.POSbInvoiceDetail` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSbInvoiceDetail` | **Role:** Transaction Line
- **Primary Key:** `CompanyCode`, `BranchCode`, `DocNo`, `Line`
- **Foreign Keys:** `(CompanyCode, BranchCode, DocNo)` -> `POSbInvoice(CompanyCode, BranchCode, DocNo)`
- **Usage:** Line of a `PoSbInvoice` carrying quantity, UNECE UOM, unit price, net amount, tax, and LHDN classification.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `POSbInvoice.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `POSbInvoice.BranchCode`) |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | PK, FK | Transaction document number. (FK -> `POSbInvoice.DocNo`) |
| `Line` | `Line` | `smallint` | NOT NULL | PK, Def=`0` | Line. |
| `Amount` | `Amount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line extension: quantity Ã— unit price, before discount. |
| `Classification` | `Classification` | `nvarchar(50)` | NULL | - | LHDN item classification code. Required by the validator on every line. |
| `Discount` | `Discount` | `decimal(18,6)` | NOT NULL | Def=`0` | Discount. |
| `ICode` | `ICode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `IDiscountType` | `IDiscountType` | `nvarchar(20)` | NULL | - | I discount type. |
| `IDiscountType1` | `IDiscountType1` | `nvarchar(20)` | NULL | - | I discount type 1. |
| `IsInclusive` | `IsInclusive` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive. |
| `ItemDiscount` | `ItemDiscount` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount. |
| `ItemDiscount1` | `ItemDiscount1` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 1. |
| `NetAmount` | `NetAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Net of discount, excluding tax. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Document / purchase UOM quantity. Must be greater than zero to be submissible. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SellingUOM` | `SellingUom` | `nvarchar(10)` | NULL | - | Selling UOM code (display only). |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Purchase UOM code â€” translated to the LHDN UNECE code from `MsUom.UneceUom`. |
| `TaxAmt` | `TaxAmt` | `decimal(18,2)` | NOT NULL | Def=`0` | Line/header tax amount. |
| `TaxGroup` | `TaxGroup` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Unit selling or purchase price. |

### POSupplier
- **SQL Table:** `dbo.POSupplier` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSupplier` | **Role:** Master
- **Primary Key:** `CompanyCode`, `BranchCode`, `SuppCode`
- **Foreign Keys:** None
- **Usage:** Active Supplier / Vendor Master (`POSupplier`, keyed by `CompanyCode + BranchCode + SuppCode`) storing addresses, TIN/BRN/SST, bank details, payment terms, currency, GL code, category, and active/suspend flags.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `SuppCode` | `SuppCode` | `nvarchar(60)` | NOT NULL | PK | Supplier account code (`POSupplier.SuppCode`). |
| `AccountNo` | `AccountNo` | `nvarchar(50)` | NULL | - | Account number. |
| `Address1` | `Address1` | `nvarchar(100)` | NULL | - | Address 1. |
| `Address2` | `Address2` | `nvarchar(100)` | NULL | - | Address 2. |
| `Address3` | `Address3` | `nvarchar(100)` | NULL | - | Address 3. |
| `Address4` | `Address4` | `nvarchar(100)` | NULL | - | Address 4. |
| `AgingType` | `AgingType` | `nvarchar(20)` | NULL | - | Aging type. |
| `AreaCode` | `AreaCode` | `nvarchar(20)` | NULL | - | Area code. |
| `BankName` | `BankName` | `nvarchar(100)` | NULL | - | Bank name. |
| `BizDesc` | `BizDesc` | `nvarchar(200)` | NULL | - | Biz description. |
| `BuyingTerm` | `BuyingTerm` | `nvarchar(20)` | NULL | - | Buying term. |
| `CategoryCode` | `CategoryCode` | `nvarchar(20)` | NULL | - | Category code. |
| `City` | `City` | `nvarchar(50)` | NULL | - | City. |
| `ContactEmail` | `ContactEmail` | `nvarchar(100)` | NULL | - | Contact email. |
| `ContactEmail2` | `ContactEmail2` | `nvarchar(100)` | NULL | - | Contact email 2. |
| `ContactEmail3` | `ContactEmail3` | `nvarchar(100)` | NULL | - | Contact email 3. |
| `ContactEmail4` | `ContactEmail4` | `nvarchar(100)` | NULL | - | Contact email 4. |
| `ContactFax` | `ContactFax` | `nvarchar(50)` | NULL | - | Contact fax. |
| `ContactFax2` | `ContactFax2` | `nvarchar(50)` | NULL | - | Contact fax 2. |
| `ContactFax3` | `ContactFax3` | `nvarchar(50)` | NULL | - | Contact fax 3. |
| `ContactFax4` | `ContactFax4` | `nvarchar(50)` | NULL | - | Contact fax 4. |
| `ContactPerson` | `ContactPerson` | `nvarchar(100)` | NULL | - | Contact person. |
| `ContactPerson2` | `ContactPerson2` | `nvarchar(100)` | NULL | - | Contact person 2. |
| `ContactPerson3` | `ContactPerson3` | `nvarchar(100)` | NULL | - | Contact person 3. |
| `ContactPerson4` | `ContactPerson4` | `nvarchar(100)` | NULL | - | Contact person 4. |
| `ContactTelp` | `ContactTelp` | `nvarchar(50)` | NULL | - | Contact telephone number. |
| `ContactTelp2` | `ContactTelp2` | `nvarchar(50)` | NULL | - | Contact telephone number 2. |
| `ContactTelp3` | `ContactTelp3` | `nvarchar(50)` | NULL | - | Contact telephone number 3. |
| `ContactTelp4` | `ContactTelp4` | `nvarchar(50)` | NULL | - | Contact telephone number 4. |
| `Country` | `Country` | `nvarchar(50)` | NULL | - | Country. |
| `CountryCode` | `CountryCode` | `nvarchar(20)` | NULL | - | Country code. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CreditLimit` | `CreditLimit` | `decimal(18,2)` | NULL | - | Credit limit. |
| `CreditorGroup` | `CreditorGroup` | `nvarchar(20)` | NULL | - | Creditor group. |
| `CreditorSubGroup` | `CreditorSubGroup` | `nvarchar(20)` | NULL | - | Creditor sub group. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `Department` | `Department` | `nvarchar(50)` | NULL | - | Department. |
| `Department2` | `Department2` | `nvarchar(50)` | NULL | - | Department 2. |
| `Department3` | `Department3` | `nvarchar(50)` | NULL | - | Department 3. |
| `Department4` | `Department4` | `nvarchar(50)` | NULL | - | Department 4. |
| `Email` | `Email` | `nvarchar(100)` | NULL | - | Email. |
| `Fax` | `Fax` | `nvarchar(50)` | NULL | - | Fax. |
| `GlCode` | `GlCode` | `nvarchar(20)` | NULL | - | General Ledger account code. |
| `GSTRegNo` | `GstregNo` | `nvarchar(50)` | NULL | - | Gstreg number. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LMW` | `Lmw` | `bit` | NULL | - | Lmw. |
| `MISCCode` | `MiscCode` | `nvarchar(20)` | NULL | - | Misc code. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PayCode` | `PayCode` | `nvarchar(20)` | NULL | - | Payment term code (`SaPaymentTerm.PayCode`). |
| `POPrefix` | `PoPrefix` | `nvarchar(20)` | NULL | - | Purchase order prefix. |
| `PostalCode` | `PostalCode` | `nvarchar(20)` | NULL | - | Postal code. |
| `RegType` | `RegType` | `nvarchar(20)` | NULL | - | Registration type. |
| `Remark` | `Remark` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `State` | `State` | `nvarchar(50)` | NULL | - | State. |
| `StateCode` | `StateCode` | `nvarchar(20)` | NULL | - | State code. |
| `StatementType` | `StatementType` | `nvarchar(20)` | NULL | - | Statement type. |
| `SuppName` | `SuppName` | `nvarchar(200)` | NOT NULL | - | Supplier name snapshot. |
| `SuppShortName` | `SuppShortName` | `nvarchar(100)` | NULL | - | Supplier short name. |
| `SuppType` | `SuppType` | `nvarchar(20)` | NULL | - | Supplier type. |
| `SupplierBRN` | `SupplierBrn` | `nvarchar(50)` | NULL | - | Supplier business registration number. |
| `Suspend` | `Suspend` | `bit` | NULL | - | Suspend. |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `TaxGroup` | `TaxGroup` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `Taxable` | `Taxable` | `bit` | NULL | - | Taxable. |
| `Tel` | `Tel` | `nvarchar(50)` | NULL | - | Telephone number. |
| `Telex` | `Telex` | `nvarchar(50)` | NULL | - | Telex. |
| `TINNo` | `TinNo` | `nvarchar(20)` | NULL | - | Tax identification number number. |
| `Title` | `Title` | `nvarchar(50)` | NULL | - | Title. |
| `Title2` | `Title2` | `nvarchar(50)` | NULL | - | Title 2. |
| `Title3` | `Title3` | `nvarchar(50)` | NULL | - | Title 3. |
| `Title4` | `Title4` | `nvarchar(50)` | NULL | - | Title 4. |
| `Website` | `Website` | `nvarchar(100)` | NULL | - | Website. |

### POSupplierAdd
- **SQL Table:** `dbo.POSupplierAdd` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSupplierAdd` | **Role:** Master Extension
- **Primary Key:** `CompanyCode`, `BranchCode`, `SuppCode`, `Line`
- **Foreign Keys:** `(CompanyCode, BranchCode, SuppCode)` -> `POSupplier(CompanyCode, BranchCode, SuppCode)`
- **Usage:** Additional pickup/branch addresses for a supplier (`PoSupplier`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `POSupplier.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `POSupplier.BranchCode`) |
| `SuppCode` | `SuppCode` | `nvarchar(60)` | NOT NULL | PK, FK | Supplier account code (`POSupplier.SuppCode`). (FK -> `POSupplier.SuppCode`) |
| `Line` | `Line` | `int` | NOT NULL | PK, Def=`0` | Line. |
| `Address1` | `Address1` | `nvarchar(100)` | NULL | - | Address 1. |
| `Address2` | `Address2` | `nvarchar(100)` | NULL | - | Address 2. |
| `Address3` | `Address3` | `nvarchar(100)` | NULL | - | Address 3. |
| `Address4` | `Address4` | `nvarchar(100)` | NULL | - | Address 4. |
| `City` | `City` | `nvarchar(50)` | NULL | - | City. |
| `Country` | `Country` | `nvarchar(50)` | NULL | - | Country. |
| `Fax` | `Fax` | `nvarchar(50)` | NULL | - | Fax. |
| `PostalCode` | `PostalCode` | `nvarchar(20)` | NULL | - | Postal code. |
| `State` | `State` | `nvarchar(50)` | NULL | - | State. |
| `SuppName` | `SuppName` | `nvarchar(200)` | NULL | - | Supplier name snapshot. |
| `Tel` | `Tel` | `nvarchar(50)` | NULL | - | Telephone number. |

### POVendor
- **SQL Table:** `dbo.POVendor` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoVendor` | **Role:** Master (Legacy)
- **Primary Key:** `CompanyCode`, `CustCode`
- **Foreign Keys:** None
- **Usage:** Legacy vendor master (`POVendor`, keyed by `CompanyCode + CustCode`). Retained for schema compatibility; active Purchase and Subcon services use `PoSupplier`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `CustCode` | `CustCode` | `nvarchar(60)` | NOT NULL | PK | Customer account code (`SaCust.CustCode`). |
| `Address1` | `Address1` | `nvarchar(100)` | NULL | - | Address 1. |
| `Address2` | `Address2` | `nvarchar(100)` | NULL | - | Address 2. |
| `Address3` | `Address3` | `nvarchar(100)` | NULL | - | Address 3. |
| `AppInvoice` | `AppInvoice` | `bit` | NULL | - | App invoice. |
| `AppShip` | `AppShip` | `bit` | NULL | - | App shipping/delivery. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `BuyingTerm` | `BuyingTerm` | `nvarchar(20)` | NULL | - | Buying term. |
| `City` | `City` | `nvarchar(50)` | NULL | - | City. |
| `ContactEmail` | `ContactEmail` | `nvarchar(100)` | NULL | - | Contact email. |
| `ContactFax` | `ContactFax` | `nvarchar(50)` | NULL | - | Contact fax. |
| `ContactPerson` | `ContactPerson` | `nvarchar(100)` | NULL | - | Contact person. |
| `ContactTelp` | `ContactTelp` | `nvarchar(50)` | NULL | - | Contact telephone number. |
| `Country` | `Country` | `nvarchar(50)` | NULL | - | Country. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `CustName` | `CustName` | `nvarchar(200)` | NOT NULL | - | Customer name snapshot. |
| `CustShortName` | `CustShortName` | `nvarchar(100)` | NULL | - | Customer short name. |
| `CustType` | `CustType` | `nvarchar(20)` | NULL | - | Customer type. |
| `Department` | `Department` | `nvarchar(50)` | NULL | - | Department. |
| `Email` | `Email` | `nvarchar(100)` | NULL | - | Email. |
| `Fax` | `Fax` | `nvarchar(50)` | NULL | - | Fax. |
| `GSTRegNo` | `GstregNo` | `nvarchar(50)` | NULL | - | Gstreg number. |
| `InvAddress1` | `InvAddress1` | `nvarchar(100)` | NULL | - | Invoice address 1. |
| `InvAddress2` | `InvAddress2` | `nvarchar(100)` | NULL | - | Invoice address 2. |
| `InvAddress3` | `InvAddress3` | `nvarchar(100)` | NULL | - | Invoice address 3. |
| `InvCity` | `InvCity` | `nvarchar(50)` | NULL | - | Invoice/bill-to city snapshot. |
| `InvCountry` | `InvCountry` | `nvarchar(50)` | NULL | - | Invoice/bill-to country snapshot. |
| `InvEmail` | `InvEmail` | `nvarchar(100)` | NULL | - | Invoice/bill-to email snapshot. |
| `InvFax` | `InvFax` | `nvarchar(50)` | NULL | - | Invoice/bill-to fax snapshot. |
| `InvPostalCode` | `InvPostalCode` | `nvarchar(20)` | NULL | - | Invoice/bill-to postal code snapshot. |
| `InvState` | `InvState` | `nvarchar(50)` | NULL | - | Invoice/bill-to state snapshot. |
| `InvTel` | `InvTel` | `nvarchar(50)` | NULL | - | Invoice/bill-to tel snapshot. |
| `InvTelex` | `InvTelex` | `nvarchar(50)` | NULL | - | Invoice telex. |
| `InvWebsite` | `InvWebsite` | `nvarchar(100)` | NULL | - | Invoice website. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PayCode` | `PayCode` | `nvarchar(20)` | NULL | - | Payment term code (`SaPaymentTerm.PayCode`). |
| `PostalCode` | `PostalCode` | `nvarchar(20)` | NULL | - | Postal code. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ShipAddress1` | `ShipAddress1` | `nvarchar(100)` | NULL | - | Shipping/delivery address 1. |
| `ShipAddress2` | `ShipAddress2` | `nvarchar(100)` | NULL | - | Shipping/delivery address 2. |
| `ShipAddress3` | `ShipAddress3` | `nvarchar(100)` | NULL | - | Shipping/delivery address 3. |
| `ShipCity` | `ShipCity` | `nvarchar(50)` | NULL | - | Ship-to city snapshot. |
| `ShipCountry` | `ShipCountry` | `nvarchar(50)` | NULL | - | Ship-to country snapshot. |
| `ShipEmail` | `ShipEmail` | `nvarchar(100)` | NULL | - | Ship-to email snapshot. |
| `ShipFax` | `ShipFax` | `nvarchar(50)` | NULL | - | Ship-to fax snapshot. |
| `ShipPostalCode` | `ShipPostalCode` | `nvarchar(20)` | NULL | - | Ship-to postal code snapshot. |
| `ShipState` | `ShipState` | `nvarchar(50)` | NULL | - | Ship-to state snapshot. |
| `ShipTel` | `ShipTel` | `nvarchar(50)` | NULL | - | Ship-to tel snapshot. |
| `ShipTelex` | `ShipTelex` | `nvarchar(50)` | NULL | - | Shipping/delivery telex. |
| `ShipWebsite` | `ShipWebsite` | `nvarchar(100)` | NULL | - | Shipping/delivery website. |
| `State` | `State` | `nvarchar(50)` | NULL | - | State. |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `Taxable` | `Taxable` | `bit` | NULL | - | Taxable. |
| `Tel` | `Tel` | `nvarchar(50)` | NULL | - | Telephone number. |
| `Telex` | `Telex` | `nvarchar(50)` | NULL | - | Telex. |
| `Title` | `Title` | `nvarchar(50)` | NULL | - | Title. |
| `Website` | `Website` | `nvarchar(100)` | NULL | - | Website. |

### POVendorByItem
- **SQL Table:** `dbo.POVendorByItem` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoVendorByItem` | **Role:** Master
- **Primary Key:** `ID`
- **Foreign Keys:** None
- **Usage:** Approved supplier-by-item price, MOQ, lead time, and price tolerance master (`POVendorByItem`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `Buyer` | `Buyer` | `nvarchar(20)` | NULL | - | Buyer. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `Country` | `Country` | `nvarchar(50)` | NULL | - | Country. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `ICode` | `ICode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `LeadTime` | `LeadTime` | `int` | NULL | - | Lead time. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `MaterialType` | `MaterialType` | `nvarchar(50)` | NULL | - | Material type. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `OrdLevel` | `OrdLevel` | `decimal(18,4)` | NOT NULL | Def=`0` | Order level. |
| `PackSize` | `PackSize` | `decimal(18,4)` | NOT NULL | Def=`0` | Pack size. |
| `PayCode` | `PayCode` | `nvarchar(20)` | NULL | - | Payment term code (`SaPaymentTerm.PayCode`). |
| `PODesc` | `PoDesc` | `nvarchar(200)` | NULL | - | Purchase order description. |
| `PriceTolerance` | `PriceTolerance` | `decimal(18,4)` | NOT NULL | Def=`0` | Unit price tolerance. |
| `PurUOM` | `PurUom` | `nvarchar(10)` | NULL | - | Default purchasing Unit of Measure (`MsUOM.UOM`). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SafetyStock` | `SafetyStock` | `decimal(18,4)` | NOT NULL | Def=`0` | Safety stock. |
| `Status` | `Status` | `nvarchar(20)` | NULL | - | Current workflow or lifecycle status code. |
| `Tolerance` | `Tolerance` | `decimal(18,4)` | NOT NULL | Def=`0` | Tolerance. |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NULL | - | Unit selling or purchase price. |
| `Vendor` | `Vendor` | `nvarchar(60)` | NULL | - | Vendor/supplier code. |
| `VendorPartNo` | `VendorPartNo` | `nvarchar(50)` | NULL | - | Vendor part number. |

### PoApprovalAssignee
- **SQL Table:** `dbo.PoApprovalAssignee` | **Entity:** `ErpWeb.Model.Entities.Purchase.ProcurementApprovalAssignee` | **Role:** Workflow Child
- **Primary Key:** `UID`
- **Foreign Keys:** `(InstanceId)` -> `PoApprovalInstance(UID)`
- **Usage:** Concrete user/role assignees resolved for the current `ProcurementApprovalInstance`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `InstanceId` | `InstanceId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoApprovalInstance.Uid`. (FK -> `PoApprovalInstance.UID`) |
| `LevelSequence` | `LevelSequence` | `int` | NOT NULL | Def=`0` | Level sequence. |
| `MatchMode` | `MatchMode` | `nvarchar(10)` | NOT NULL | - | Match mode. |
| `UserId` | `UserId` | `nvarchar(20)` | NOT NULL | - | User id. |

### PoApprovalBand
- **SQL Table:** `dbo.PoApprovalBand` | **Entity:** `ErpWeb.Model.Entities.Purchase.ProcurementApprovalBand` | **Role:** Configuration
- **Primary Key:** `UID`
- **Foreign Keys:** `(PolicyId)` -> `PoApprovalPolicy(UID)`
- **Usage:** Amount/value threshold bands within a `ProcurementApprovalPolicy`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `Currency` | `Currency` | `nvarchar(20)` | NOT NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `MaxExclusive` | `MaxExclusive` | `decimal(18,2)` | NULL | - | Maximum exclusive. |
| `MinInclusive` | `MinInclusive` | `decimal(18,2)` | NOT NULL | Def=`0` | Minimum inclusive. |
| `NotRequired` | `NotRequired` | `bit` | NOT NULL | Def=`False` | Not required. |
| `PolicyId` | `PolicyId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to approval policy (`PoApprovalPolicy.Uid`). (FK -> `PoApprovalPolicy.UID`) |
| `Sequence` | `Sequence` | `int` | NOT NULL | Def=`0` | Sequence. |

### PoApprovalCutoverExemption
- **SQL Table:** `dbo.PoApprovalCutoverExemption` | **Entity:** `ErpWeb.Model.Entities.Purchase.ProcurementApprovalCutoverExemption` | **Role:** Workflow Audit
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Immutable record granting cutover exemption to legacy PR/PO drafts when an approval policy is enabled.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `ActorUserId` | `ActorUserId` | `nvarchar(20)` | NOT NULL | - | Actor user id. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `CutoverAtUtc` | `CutoverAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Cutover timestamp (UTC). |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | - | Transaction document number. |
| `DocRev` | `DocRev` | `smallint` | NOT NULL | Def=`0` | Doc revision/reversal. |
| `DocType` | `DocType` | `nvarchar(10)` | NOT NULL | - | Doc type. |
| `PolicyId` | `PolicyId` | `bigint` | NOT NULL | Def=`0` | FK/reference to approval policy (`PoApprovalPolicy.Uid`). |
| `Reason` | `Reason` | `nvarchar(200)` | NOT NULL | - | Reason. |

### PoApprovalDecision
- **SQL Table:** `dbo.PoApprovalDecision` | **Entity:** `ErpWeb.Model.Entities.Purchase.ProcurementApprovalDecision` | **Role:** Workflow Audit
- **Primary Key:** `UID`
- **Foreign Keys:** `(InstanceId)` -> `PoApprovalInstance(UID)`
- **Usage:** Immutable record of each approver's `APPROVE`/`REJECT`/`RETURN` decision and remarks.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `DecidedAtUtc` | `DecidedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Decided timestamp (UTC). |
| `Decision` | `Decision` | `nvarchar(20)` | NOT NULL | - | Decision. |
| `InstanceId` | `InstanceId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoApprovalInstance.Uid`. (FK -> `PoApprovalInstance.UID`) |
| `LevelSequence` | `LevelSequence` | `int` | NOT NULL | Def=`0` | Level sequence. |
| `Reason` | `Reason` | `nvarchar(500)` | NULL | - | Reason. |
| `UserId` | `UserId` | `nvarchar(20)` | NOT NULL | - | User id. |

### PoApprovalEvent
- **SQL Table:** `dbo.PoApprovalEvent` | **Entity:** `ErpWeb.Model.Entities.Purchase.ProcurementApprovalEvent` | **Role:** Workflow Audit
- **Primary Key:** `UID`
- **Foreign Keys:** `(InstanceId)` -> `PoApprovalInstance(UID)`
- **Usage:** Immutable audit trail of approval workflow submissions, level advances, reassignments, and policy changes.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `ActorUserId` | `ActorUserId` | `nvarchar(20)` | NOT NULL | - | Actor user id. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `Cycle` | `Cycle` | `int` | NOT NULL | Def=`0` | Cycle. |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | - | Transaction document number. |
| `DocRev` | `DocRev` | `smallint` | NOT NULL | Def=`0` | Doc revision/reversal. |
| `DocType` | `DocType` | `nvarchar(10)` | NOT NULL | - | Doc type. |
| `EventType` | `EventType` | `nvarchar(40)` | NOT NULL | - | Event type. |
| `IdempotencyKey` | `IdempotencyKey` | `nvarchar(80)` | NULL | - | Idempotency key. |
| `InstanceId` | `InstanceId` | `bigint` | NULL | FK | FK/reference to `PoApprovalInstance.Uid`. (FK -> `PoApprovalInstance.UID`) |
| `NewStatus` | `NewStatus` | `nvarchar(20)` | NULL | - | New status. |
| `OccurredAtUtc` | `OccurredAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Occurred timestamp (UTC). |
| `PolicyVersion` | `PolicyVersion` | `int` | NOT NULL | Def=`0` | Policy version. |
| `PriorStatus` | `PriorStatus` | `nvarchar(20)` | NULL | - | Prior status. |
| `Reason` | `Reason` | `nvarchar(500)` | NULL | - | Reason. |

### PoApprovalInstance
- **SQL Table:** `dbo.PoApprovalInstance` | **Entity:** `ErpWeb.Model.Entities.Purchase.ProcurementApprovalInstance` | **Role:** Workflow Header
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Active or historical approval workflow instance for a specific `PR` or `PO` revision (`PENDING`/`APPROVED`/`REJECTED`/`RETURNED`/`WITHDRAWN`/`SUPERSEDED`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BandId` | `BandId` | `bigint` | NULL | - | FK/reference to approval band (`PoApprovalBand.Uid`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `Currency` | `Currency` | `nvarchar(20)` | NOT NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `CurrentLevel` | `CurrentLevel` | `int` | NOT NULL | Def=`0` | Current level. |
| `Cycle` | `Cycle` | `int` | NOT NULL | Def=`0` | Cycle. |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | - | Transaction document number. |
| `DocRev` | `DocRev` | `smallint` | NOT NULL | Def=`0` | Doc revision/reversal. |
| `DocType` | `DocType` | `nvarchar(10)` | NOT NULL | - | Doc type. |
| `Gross` | `Gross` | `decimal(18,2)` | NOT NULL | Def=`0` | Gross. |
| `IdempotencyKey` | `IdempotencyKey` | `nvarchar(80)` | NULL | - | Idempotency key. |
| `MaterialFingerprint` | `MaterialFingerprint` | `nvarchar(128)` | NOT NULL | - | Material fingerprint. |
| `PolicyId` | `PolicyId` | `bigint` | NOT NULL | Def=`0` | FK/reference to approval policy (`PoApprovalPolicy.Uid`). |
| `PolicyVersion` | `PolicyVersion` | `int` | NOT NULL | Def=`0` | Policy version. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `SubmittedAtUtc` | `SubmittedAtUtc` | `datetime2` | NULL | - | Submitted timestamp (UTC). |
| `SubmittedBy` | `SubmittedBy` | `nvarchar(20)` | NULL | - | Submitted user ID. |
| `Taxes` | `Taxes` | `decimal(18,2)` | NOT NULL | Def=`0` | Total tax amount on document. |
| `Total` | `Total` | `decimal(18,2)` | NOT NULL | Def=`0` | Total. |

### PoApprovalLevel
- **SQL Table:** `dbo.PoApprovalLevel` | **Entity:** `ErpWeb.Model.Entities.Purchase.ProcurementApprovalLevel` | **Role:** Configuration
- **Primary Key:** `UID`
- **Foreign Keys:** `(BandId)` -> `PoApprovalBand(UID)`
- **Usage:** Sequential approval levels inside a `ProcurementApprovalBand` (e.g., `ANY` vs `ALL` match mode).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BandId` | `BandId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to approval band (`PoApprovalBand.Uid`). (FK -> `PoApprovalBand.UID`) |
| `MatchMode` | `MatchMode` | `nvarchar(10)` | NOT NULL | - | Match mode. |
| `Sequence` | `Sequence` | `int` | NOT NULL | Def=`0` | Sequence. |

### PoApprovalLevelAssignee
- **SQL Table:** `dbo.PoApprovalLevelAssignee` | **Entity:** `ErpWeb.Model.Entities.Purchase.ProcurementApprovalLevelAssignee` | **Role:** Configuration
- **Primary Key:** `UID`
- **Foreign Keys:** `(LevelId)` -> `PoApprovalLevel(UID)`
- **Usage:** Default user or role assignees configured for a `ProcurementApprovalLevel`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `Kind` | `Kind` | `nvarchar(10)` | NOT NULL | - | Kind. |
| `LevelId` | `LevelId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to approval level (`PoApprovalLevel.Uid`). (FK -> `PoApprovalLevel.UID`) |
| `RefCode` | `RefCode` | `nvarchar(50)` | NOT NULL | - | Reference code. |

### PoApprovalPolicy
- **SQL Table:** `dbo.PoApprovalPolicy` | **Entity:** `ErpWeb.Model.Entities.Purchase.ProcurementApprovalPolicy` | **Role:** Configuration
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Company-scoped multi-level approval policy header per document type (`PR` or `PO`), versioned with cutover mode.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `CutoverAtUtc` | `CutoverAtUtc` | `datetime2` | NULL | - | Cutover timestamp (UTC). |
| `DocType` | `DocType` | `nvarchar(10)` | NOT NULL | - | Doc type. |
| `EffectiveAtUtc` | `EffectiveAtUtc` | `datetime2` | NULL | - | Effective timestamp (UTC). |
| `Enabled` | `Enabled` | `bit` | NOT NULL | Def=`False` | Feature/policy enablement flag. |
| `IsPublished` | `IsPublished` | `bit` | NOT NULL | Def=`False` | True when this policy/configuration version is published and active. |
| `LegacyDraftMode` | `LegacyDraftMode` | `nvarchar(40)` | NOT NULL | - | Legacy draft mode. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Version` | `Version` | `int` | NOT NULL | Def=`0` | Version / revision number. |

### PoCdn
- **SQL Table:** `dbo.PoCdn` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoCdn` | **Role:** Transaction Header
- **Primary Key:** `CompanyCode`, `BranchCode`, `DocNo`
- **Foreign Keys:** None
- **Usage:** Purchase Credit / Debit Note header (`CdnNo`) for financial supplier adjustments and optional Vendor Return (`VR`) physical batch linkage. Phase 1 is operational only (no AP/GL posting yet).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | PK | Transaction document number. |
| `BuyerCode` | `BuyerCode` | `nvarchar(20)` | NULL | - | Buyer code. |
| `City` | `City` | `nvarchar(50)` | NULL | - | City. |
| `CostingRevision` | `CostingRevision` | `int` | NOT NULL | Def=`0` | Costing revision. |
| `Country` | `Country` | `nvarchar(50)` | NULL | - | Country. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrRate` | `CurrRate` | `decimal(18,6)` | NOT NULL | Def=`0` | Exchange rate to company base currency. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `DeleteReason` | `DeleteReason` | `nvarchar(250)` | NULL | - | Mandatory reason recorded when archiving/soft-deleting the record. |
| `DeletedAtUtc` | `DeletedAtUtc` | `datetime2` | NULL | - | Soft-delete archive UTC timestamp (`NULL` = active operational record). |
| `DeletedBy` | `DeletedBy` | `nvarchar(20)` | NULL | - | User ID that performed the soft-delete archive. |
| `Dept` | `Dept` | `nvarchar(20)` | NULL | - | Department code (`MsDept.DeptCode`). |
| `DocDate` | `DocDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Doc date. |
| `ExportStatus` | `ExportStatus` | `bit` | NULL | - | Export status. |
| `ExternalDocNo` | `ExternalDocNo` | `nvarchar(50)` | NULL | - | External-system / integration reference. Never the supplier's own document number. |
| `Fax` | `Fax` | `nvarchar(50)` | NULL | - | Fax. |
| `GrossAmnt` | `GrossAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Document gross subtotal before header discount/tax. |
| `InvAddress1` | `InvAddress1` | `nvarchar(100)` | NULL | - | Invoice address 1. |
| `InvAddress2` | `InvAddress2` | `nvarchar(100)` | NULL | - | Invoice address 2. |
| `InvAddress3` | `InvAddress3` | `nvarchar(100)` | NULL | - | Invoice address 3. |
| `InvAddress4` | `InvAddress4` | `nvarchar(100)` | NULL | - | Invoice address 4. |
| `InvNo` | `InvNo` | `nvarchar(30)` | NULL | - | Referenced posted `PoInvoice` (`Type = INV`). Required for a CN. |
| `IRBMError` | `IrbmError` | `nvarchar(500)` | NULL | - | Latest LHDN MyInvois validation/submission error summary. |
| `IRBMORIUUID` | `IrbmOriUuid` | `nvarchar(50)` | NULL | - | LHDN IRBM MyInvois ori uuid. |
| `IRBMSentOn` | `IrbmSentOn` | `datetime2` | NULL | - | Date/time of lhdn irbm myinvois sent on. |
| `IRBMStatus` | `IrbmStatus` | `nvarchar(50)` | NULL | - | Current LHDN MyInvois validation status (`VALID`, `INVALID`, `SUBMITTED`, `CANCELLED`, etc.). |
| `IRBMSubmitID` | `IrbmSubmitId` | `nvarchar(50)` | NULL | - | Reserved for the MyInvois phase; nullable and unused in Phase 1. |
| `IRBMUUID` | `IrbmUuid` | `nvarchar(50)` | NULL | - | Unique LHDN MyInvois document UUID. |
| `IRBMValidOn` | `IrbmValidOn` | `datetime2` | NULL | - | Date/time of lhdn irbm myinvois valid on. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PayCode` | `PayCode` | `nvarchar(20)` | NULL | - | Payment term code (`SaPaymentTerm.PayCode`). |
| `PostalCode` | `PostalCode` | `nvarchar(20)` | NULL | - | Postal code. |
| `PostedBy` | `PostedBy` | `nvarchar(20)` | NULL | - | User ID that posted the transaction. |
| `PostedDate` | `PostedDate` | `datetime2` | NULL | - | Timestamp when the transaction batch/document was posted. |
| `Prefix` | `Prefix` | `nvarchar(20)` | NULL | - | Prefix. |
| `ProjID` | `ProjId` | `nvarchar(20)` | NULL | - | Project code (`MsProject.ProjCode`). |
| `ReasonCode` | `ReasonCode` | `nvarchar(30)` | NULL | - | Business classification (e.g. `RETURN`, `PRICE_ADJUSTMENT`). Not a GL account key. |
| `RefNo` | `RefNo` | `nvarchar(50)` | NULL | - | Internal general reference. Never the supplier's own document number. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `ReturnStock` | `ReturnStock` | `bit` | NOT NULL | Def=`False` | Header gate for physical return. When false, no line may set `IsStockReturn`. |
| `RollbackBy` | `RollbackBy` | `nvarchar(20)` | NULL | - | User ID that rolled back the transaction. |
| `RollbackDate` | `RollbackDate` | `datetime2` | NULL | - | Timestamp when the transaction batch was rolled back. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SelfBilled` | `SelfBilled` | `bit` | NULL | - | Self billed. |
| `State` | `State` | `nvarchar(50)` | NULL | - | State. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | `NEW` or `POSTED`. |
| `SupplierDocDate` | `SupplierDocDate` | `date` | NULL | - | Supplier's document date. Required whenever `SupplierDocNo` is present. |
| `SupplierDocNo` | `SupplierDocNo` | `nvarchar(50)` | NULL | - | The supplier's own CN/DN number â€” the only place it is stored. Blank is normalised to `null` and is only permitted for an internal-adjustment reason code. |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `Taxes` | `Taxes` | `decimal(18,2)` | NOT NULL | Def=`0` | Total tax amount on document. |
| `Tel` | `Tel` | `nvarchar(50)` | NULL | - | Telephone number. |
| `TotAmnt` | `TotAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Document grand total amount including taxes. |
| `Type` | `Type` | `nvarchar(20)` | NOT NULL | - | `CN` (credit note) or `DN` (debit note). Both store positive amounts. |
| `VendorCode` | `VendorCode` | `nvarchar(60)` | NOT NULL | - | Vendor code. |
| `VendorName` | `VendorName` | `nvarchar(200)` | NULL | - | Vendor name. |
| `VrBatchNo` | `VrBatchNo` | `int` | NULL | - | The single Vendor Return batch owned by this document (Phase 1 one-to-one). |

### PoCdnDetail
- **SQL Table:** `dbo.PoCdnDetail` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoCdnDetail` | **Role:** Transaction Line
- **Primary Key:** `CompanyCode`, `BranchCode`, `DocNo`, `Line`
- **Foreign Keys:** `(CompanyCode, BranchCode, DocNo)` -> `PoCdn(CompanyCode, BranchCode, DocNo)`
- **Usage:** Line of a `PoCdn` (either a normal quantity-bearing financial/return line OR a mutually exclusive tax-only line).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PoCdn.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `PoCdn.BranchCode`) |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | PK, FK | Transaction document number. (FK -> `PoCdn.DocNo`) |
| `Line` | `Line` | `smallint` | NOT NULL | PK, Def=`0` | Line. |
| `Amount` | `Amount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line gross amount before line discount/tax. |
| `Classification` | `Classification` | `nvarchar(50)` | NULL | - | LHDN MyInvois product/service classification code (`IvClassification.Code`). |
| `CostPrice` | `CostPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Informational snapshot only. The VR/inventory posting service is the sole authority for stock-out valuation; this value must never be used as the inventory cost. |
| `Discount` | `Discount` | `decimal(18,6)` | NOT NULL | Def=`0` | Discount. |
| `ExpiryDate` | `ExpiryDate` | `date` | NULL | - | Expiry date. |
| `FrWarehouse` | `FrWarehouse` | `nvarchar(20)` | NULL | - | Inventory source. FromBalLocId is authoritative â€” warehouse/location/status must match it. |
| `FromBalLocId` | `FromBalLocId` | `int` | NULL | - | From balance location id. |
| `ICode` | `ICode` | `nvarchar(30)` | NULL | - | Item code. Blank on a tax-only line. |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `IDiscountType` | `IDiscountType` | `nvarchar(20)` | NULL | - | I discount type. |
| `IDiscountType1` | `IDiscountType1` | `nvarchar(20)` | NULL | - | I discount type 1. |
| `IStatus` | `IStatus` | `nvarchar(20)` | NULL | - | Inventory stock condition status (`IvStatus.IStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`). |
| `InvLineNo` | `InvLineNo` | `smallint` | NULL | - | Source `PoInvoiceDetail.Line`. Presence marks a *line-based* adjustment; absence marks a *header-level* adjustment. Required on every stock-return line and forbidden when the document has no referenced invoice. |
| `IsInclusive` | `IsInclusive` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive. |
| `IsStockReturn` | `IsStockReturn` | `bit` | NOT NULL | Def=`False` | Declared physical-return intent. Never inferred from `FromBalLocId` or a PO link. Must be false on every line when the header `ReturnStock` is false, and is always false on a debit note. |
| `ItemDiscount` | `ItemDiscount` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount. |
| `ItemDiscount1` | `ItemDiscount1` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 1. |
| `ItemDiscount2` | `ItemDiscount2` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 2. |
| `ItemDiscount3` | `ItemDiscount3` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 3. |
| `ItemDiscount4` | `ItemDiscount4` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 4. |
| `ItemDiscount5` | `ItemDiscount5` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 5. |
| `ItemDiscount6` | `ItemDiscount6` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 6. |
| `ItemGLCode` | `ItemGlCode` | `nvarchar(20)` | NULL | - | Item general ledger code. |
| `LocCode` | `LocCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`). |
| `LotNo` | `LotNo` | `nvarchar(50)` | NULL | - | Batch / lot tracking number (`IvLot.LotNo`). |
| `NetAmount` | `NetAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line net amount after discount and excluding tax. |
| `PoLineNo` | `PoLineNo` | `smallint` | NULL | - | Purchase order line number. |
| `PoNo` | `PoNo` | `nvarchar(20)` | NULL | - | PO link. Optional overall; required on a stock-return line. |
| `PoRelNo` | `PoRelNo` | `smallint` | NULL | - | Purchase Order release/revision number (`0` or `1`+). |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Document / purchase UOM quantity. Never passed to the VR subsystem directly. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SellingUOM` | `SellingUom` | `nvarchar(10)` | NULL | - | Default selling Unit of Measure (`MsUOM.UOM`). |
| `StdCustPSize` | `StdCustPsize` | `decimal(18,4)` | NOT NULL | Def=`0` | Conversion snapshot actually used for this line (invoice pack size, PO pack size or item pack size). |
| `StdQty` | `StdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Inventory standard quantity â€” the value the VR subsystem receives. |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `StockControl` | `StockControl` | `bit` | NOT NULL | Def=`False` | Stock control. |
| `TaxAmt` | `TaxAmt` | `decimal(18,2)` | NOT NULL | Def=`0` | Line/header tax amount. |
| `TaxGroup` | `TaxGroup` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Unit selling or purchase price. |
| `WtQty` | `WtQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Weight quantity. |
| `WtUOM` | `WtUom` | `nvarchar(10)` | NULL | - | Weight unit of measure. |

### PoDeliveryFollowUp
- **SQL Table:** `dbo.PoDeliveryFollowUp` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoDeliveryFollowUp` | **Role:** Audit / Expediting
- **Primary Key:** `Id`
- **Foreign Keys:** None
- **Usage:** Append-only supplier delivery follow-up notes tied to a specific PO revision and line.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `varchar(10)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `varchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `ContactAtUtc` | `ContactAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Contact timestamp (UTC). |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `varchar(10)` | NOT NULL | - | User ID that created the record. |
| `NextFollowUpDate` | `NextFollowUpDate` | `date` | NULL | - | Next follow up date. |
| `Note` | `Note` | `nvarchar(500)` | NULL | - | Note. |
| `Outcome` | `Outcome` | `varchar(20)` | NOT NULL | - | Outcome. |
| `PoLineNo` | `PoLineNo` | `smallint` | NOT NULL | Def=`0` | Purchase order line number. |
| `PoNo` | `PoNo` | `varchar(30)` | NOT NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PoRelNo` | `PoRelNo` | `smallint` | NOT NULL | Def=`0` | Purchase Order release/revision number (`0` or `1`+). |
| `SupplierStatedDate` | `SupplierStatedDate` | `date` | NULL | - | Supplier stated date. |

### PoSourcingAttachment
- **SQL Table:** `dbo.PoSourcingAttachment` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSourcingAttachment` | **Role:** Attachment
- **Primary Key:** `UID`
- **Foreign Keys:** `(CompanyCode, BranchCode, SourcingId)` -> `PoSourcingHdr(CompanyCode, BranchCode, UID)`
- **Usage:** Attachments scoped to an RFQ (`RFQ`) or Supplier Quote (`QUOTE`) in `PoSourcingHdr`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `AttachmentId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Attachment id. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `PoSourcingHdr.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PoSourcingHdr.CompanyCode`) |
| `ContainsSensitivePricing` | `ContainsSensitivePricing` | `bit` | NOT NULL | Def=`False` | Contains sensitive pricing. |
| `ContentType` | `ContentType` | `nvarchar(100)` | NOT NULL | - | Content type. |
| `FileSizeBytes` | `FileSizeBytes` | `bigint` | NOT NULL | Def=`0` | File size bytes. |
| `OriginalFileName` | `OriginalFileName` | `nvarchar(255)` | NOT NULL | - | Original file name. |
| `QuoteId` | `QuoteId` | `bigint` | NULL | - | FK/reference to `PoSourcingQuote.QuoteId`. |
| `ScopeKind` | `ScopeKind` | `nvarchar(20)` | NOT NULL | - | Scope kind. |
| `SourcingId` | `SourcingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoSourcingHdr.SourcingId`. (FK -> `PoSourcingHdr.UID`) |
| `StoredRelativePath` | `StoredRelativePath` | `nvarchar(500)` | NOT NULL | - | Stored relative path. |
| `UploadedAtUtc` | `UploadedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Uploaded timestamp (UTC). |
| `UploadedBy` | `UploadedBy` | `nvarchar(20)` | NOT NULL | - | Uploaded user ID. |

### PoSourcingAward
- **SQL Table:** `dbo.PoSourcingAward` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSourcingAward` | **Role:** Transaction Child
- **Primary Key:** `UID`
- **Foreign Keys:** `(CompanyCode, BranchCode, SourcingId)` -> `PoSourcingHdr(CompanyCode, BranchCode, UID)`
- **Usage:** Sourcing award proposal/approval header (`PROPOSED`/`APPROVED`/`REJECTED`/`SUPERSEDED`) under `PoSourcingHdr`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `AwardId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | FK/reference to `PoSourcingAward.AwardId`. |
| `AwardVersion` | `AwardVersion` | `int` | NOT NULL | Def=`0` | Award version. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `PoSourcingHdr.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PoSourcingHdr.CompanyCode`) |
| `ComparisonSnapshotJson` | `ComparisonSnapshotJson` | `nvarchar(max)` | NULL | - | Comparison point-in-time snapshot JSON payload. |
| `DecidedAtUtc` | `DecidedAtUtc` | `datetime2` | NULL | - | Decided timestamp (UTC). |
| `DecidedBy` | `DecidedBy` | `nvarchar(20)` | NULL | - | Decided user ID. |
| `DecisionReason` | `DecisionReason` | `nvarchar(500)` | NULL | - | Decision reason. |
| `ExceptionReason` | `ExceptionReason` | `nvarchar(500)` | NULL | - | Exception reason. |
| `OverallReason` | `OverallReason` | `nvarchar(500)` | NULL | - | Overall reason. |
| `ProposedAtUtc` | `ProposedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Proposed timestamp (UTC). |
| `ProposedBy` | `ProposedBy` | `nvarchar(20)` | NOT NULL | - | Proposed user ID. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SourcingId` | `SourcingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoSourcingHdr.SourcingId`. (FK -> `PoSourcingHdr.UID`) |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |

### PoSourcingAwardLine
- **SQL Table:** `dbo.PoSourcingAwardLine` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSourcingAwardLine` | **Role:** Transaction Child
- **Primary Key:** `UID`
- **Foreign Keys:** `(SourcingLineId)` -> `PoSourcingLine(UID)`, `(CompanyCode, BranchCode, AwardId)` -> `PoSourcingAward(CompanyCode, BranchCode, UID)`
- **Usage:** Awarded supplier, quantity, UOM, and unit price per sourcing line under `PoSourcingAward`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `AwardLineId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Award line id. |
| `AwardId` | `AwardId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoSourcingAward.AwardId`. (FK -> `PoSourcingAward.UID`) |
| `AwardedQty` | `AwardedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Awarded quantity. |
| `AwardedStdQty` | `AwardedStdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Awarded standard quantity. |
| `AwardedUnitPrice` | `AwardedUnitPrice` | `decimal(18,6)` | NOT NULL | Def=`0` | Awarded unit unit price. |
| `AwardedUom` | `AwardedUom` | `nvarchar(20)` | NOT NULL | - | Awarded unit of measure. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `PoSourcingAward.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PoSourcingAward.CompanyCode`) |
| `ComparableBaseUnitCostSnapshot` | `ComparableBaseUnitCostSnapshot` | `decimal(18,6)` | NOT NULL | Def=`0` | Comparable base unit cost point-in-time snapshot. |
| `ComparableTotalSnapshot` | `ComparableTotalSnapshot` | `decimal(18,2)` | NOT NULL | Def=`0` | Comparable total point-in-time snapshot. |
| `CurrencySnapshot` | `CurrencySnapshot` | `nvarchar(20)` | NOT NULL | - | Currency point-in-time snapshot. |
| `DiscPerSnapshot` | `DiscPerSnapshot` | `decimal(9,4)` | NOT NULL | Def=`0` | Discount per point-in-time snapshot. |
| `ExchangeRateSnapshot` | `ExchangeRateSnapshot` | `decimal(18,8)` | NOT NULL | Def=`0` | Exchange rate point-in-time snapshot. |
| `ICodeSnapshot` | `ICodeSnapshot` | `nvarchar(50)` | NULL | - | I code point-in-time snapshot. |
| `IsInclusiveSnapshot` | `IsInclusiveSnapshot` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive point-in-time snapshot. |
| `IsLowestComparableOffer` | `IsLowestComparableOffer` | `bit` | NOT NULL | Def=`False` | Flag indicating whether lowest comparable offer. |
| `IsQuarantined` | `IsQuarantined` | `bit` | NOT NULL | Def=`False` | Flag indicating whether quarantined. |
| `OneTimeItemYnSnapshot` | `OneTimeItemYnSnapshot` | `bit` | NOT NULL | Def=`False` | One time item yes/no flag point-in-time snapshot. |
| `PackSzSnapshot` | `PackSzSnapshot` | `decimal(18,6)` | NOT NULL | Def=`0` | Pack sz point-in-time snapshot. |
| `QuarantineReason` | `QuarantineReason` | `nvarchar(500)` | NULL | - | Quarantine reason. |
| `QuoteId` | `QuoteId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PoSourcingQuote.QuoteId`. |
| `QuoteLineId` | `QuoteLineId` | `bigint` | NOT NULL | Def=`0` | Quote line id. |
| `SelectionReason` | `SelectionReason` | `nvarchar(500)` | NULL | - | Selection reason. |
| `SourcingId` | `SourcingId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PoSourcingHdr.SourcingId`. |
| `SourcingLineId` | `SourcingLineId` | `bigint` | NOT NULL | FK, Def=`0` | Sourcing line id. (FK -> `PoSourcingLine.UID`) |
| `SourcingSupplierId` | `SourcingSupplierId` | `bigint` | NOT NULL | Def=`0` | Sourcing supplier id. |
| `StdUomSnapshot` | `StdUomSnapshot` | `nvarchar(20)` | NOT NULL | - | Standard unit of measure point-in-time snapshot. |
| `SuppCodeSnapshot` | `SuppCodeSnapshot` | `nvarchar(20)` | NULL | - | Supplier code point-in-time snapshot. |
| `SupplierNameSnapshot` | `SupplierNameSnapshot` | `nvarchar(100)` | NOT NULL | - | Supplier name point-in-time snapshot. |
| `TaxGroupSnapshot` | `TaxGroupSnapshot` | `nvarchar(20)` | NULL | - | Tax group point-in-time snapshot. |
| `TaxPerSnapshot` | `TaxPerSnapshot` | `decimal(9,4)` | NOT NULL | Def=`0` | Tax per point-in-time snapshot. |

### PoSourcingConversion
- **SQL Table:** `dbo.PoSourcingConversion` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSourcingConversion` | **Role:** Transaction Child
- **Primary Key:** `UID`
- **Foreign Keys:** `(AwardId)` -> `PoSourcingAward(UID)`, `(CompanyCode, BranchCode, SourcingId)` -> `PoSourcingHdr(CompanyCode, BranchCode, UID)`
- **Usage:** Tracks conversion of an approved `PoSourcingAward` into target PRs or POs (`ACTIVE`/`RELEASED`/`DETACHED_QUARANTINED`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `ConversionId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | FK/reference to `PoSourcingConversion.ConversionId`. |
| `AwardId` | `AwardId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoSourcingAward.AwardId`. (FK -> `PoSourcingAward.UID`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `PoSourcingHdr.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PoSourcingHdr.CompanyCode`) |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `LastReconciledAtUtc` | `LastReconciledAtUtc` | `datetime2` | NULL | - | Last reconciled timestamp (UTC). |
| `PayloadHash` | `PayloadHash` | `nvarchar(128)` | NOT NULL | - | Payload cryptographic hash. |
| `ReconciliationNote` | `ReconciliationNote` | `nvarchar(500)` | NULL | - | Reconciliation note. |
| `RequestId` | `RequestId` | `nvarchar(80)` | NOT NULL | - | Idempotency GUID preventing duplicate command execution. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SourcingId` | `SourcingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoSourcingHdr.SourcingId`. (FK -> `PoSourcingHdr.UID`) |
| `Status` | `Status` | `nvarchar(30)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `TargetCurrency` | `TargetCurrency` | `nvarchar(20)` | NOT NULL | - | Target currency. |
| `TargetDocNo` | `TargetDocNo` | `nvarchar(30)` | NOT NULL | - | Target doc number. |
| `TargetDocRelNo` | `TargetDocRelNo` | `smallint` | NOT NULL | Def=`0` | Target doc release/revision number. |
| `TargetDocType` | `TargetDocType` | `nvarchar(10)` | NOT NULL | - | Target doc type. |
| `TargetIsInclusive` | `TargetIsInclusive` | `bit` | NOT NULL | Def=`False` | Target flag indicating whether inclusive. |
| `TargetOneTimeItemYn` | `TargetOneTimeItemYn` | `bit` | NOT NULL | Def=`False` | Target one time item yes/no flag. |
| `TargetSupplierCode` | `TargetSupplierCode` | `nvarchar(20)` | NULL | - | Target supplier code. |

### PoSourcingConversionLine
- **SQL Table:** `dbo.PoSourcingConversionLine` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSourcingConversionLine` | **Role:** Transaction Child
- **Primary Key:** `UID`
- **Foreign Keys:** `(AwardLineId)` -> `PoSourcingAwardLine(UID)`, `(CompanyCode, BranchCode, ConversionId)` -> `PoSourcingConversion(CompanyCode, BranchCode, UID)`
- **Usage:** Line-level mapping from `PoSourcingAwardLine` to generated `PoPrDetail` / `PoOrderDetail`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `ConversionLineId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Conversion line id. |
| `AwardId` | `AwardId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PoSourcingAward.AwardId`. |
| `AwardLineId` | `AwardLineId` | `bigint` | NOT NULL | FK, Def=`0` | Award line id. (FK -> `PoSourcingAwardLine.UID`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `PoSourcingConversion.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PoSourcingConversion.CompanyCode`) |
| `ConversionId` | `ConversionId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoSourcingConversion.ConversionId`. (FK -> `PoSourcingConversion.UID`) |
| `ConvertedPurQty` | `ConvertedPurQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Converted pur quantity. |
| `ConvertedStdQty` | `ConvertedStdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Converted standard quantity. |
| `EffectiveActiveStdQty` | `EffectiveActiveStdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Effective active standard quantity. |
| `LineLinkStatus` | `LineLinkStatus` | `nvarchar(30)` | NOT NULL | - | Line link status. |
| `OriginalTargetLineNo` | `OriginalTargetLineNo` | `smallint` | NOT NULL | Def=`0` | Original target line number. |
| `SourcePrLineNo` | `SourcePrLineNo` | `smallint` | NULL | - | Source purchase requisition line number. |
| `SourcePrNo` | `SourcePrNo` | `nvarchar(30)` | NULL | - | Source purchase requisition number. |
| `SourcingId` | `SourcingId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PoSourcingHdr.SourcingId`. |
| `SourcingLineId` | `SourcingLineId` | `bigint` | NOT NULL | Def=`0` | Sourcing line id. |
| `TargetDocNo` | `TargetDocNo` | `nvarchar(30)` | NOT NULL | - | Target doc number. |
| `TargetDocRelNo` | `TargetDocRelNo` | `smallint` | NOT NULL | Def=`0` | Target doc release/revision number. |
| `TargetDocType` | `TargetDocType` | `nvarchar(10)` | NOT NULL | - | Target doc type. |
| `TargetLineNo` | `TargetLineNo` | `smallint` | NOT NULL | Def=`0` | Target line number. |
| `TargetPackSz` | `TargetPackSz` | `decimal(18,6)` | NOT NULL | Def=`0` | Target pack sz. |
| `TargetUnitPrice` | `TargetUnitPrice` | `decimal(18,6)` | NOT NULL | Def=`0` | Target unit unit price. |
| `TargetUom` | `TargetUom` | `nvarchar(20)` | NOT NULL | - | Target unit of measure. |

### PoSourcingEvent
- **SQL Table:** `dbo.PoSourcingEvent` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSourcingEvent` | **Role:** Audit
- **Primary Key:** `UID`
- **Foreign Keys:** `(CompanyCode, BranchCode, SourcingId)` -> `PoSourcingHdr(CompanyCode, BranchCode, UID)`
- **Usage:** Immutable audit trail of all lifecycle events in a Sourcing/RFQ workflow.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `EventId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Event id. |
| `ActorUserId` | `ActorUserId` | `nvarchar(20)` | NOT NULL | - | Actor user id. |
| `AwardId` | `AwardId` | `bigint` | NULL | - | FK/reference to `PoSourcingAward.AwardId`. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `PoSourcingHdr.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PoSourcingHdr.CompanyCode`) |
| `ConversionId` | `ConversionId` | `bigint` | NULL | - | FK/reference to `PoSourcingConversion.ConversionId`. |
| `EventType` | `EventType` | `nvarchar(40)` | NOT NULL | - | Event type. |
| `NewStatus` | `NewStatus` | `nvarchar(30)` | NULL | - | New status. |
| `OccurredAtUtc` | `OccurredAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Occurred timestamp (UTC). |
| `PriorStatus` | `PriorStatus` | `nvarchar(30)` | NULL | - | Prior status. |
| `QuoteId` | `QuoteId` | `bigint` | NULL | - | FK/reference to `PoSourcingQuote.QuoteId`. |
| `Reason` | `Reason` | `nvarchar(500)` | NULL | - | Reason. |
| `SnapshotHash` | `SnapshotHash` | `nvarchar(128)` | NULL | - | Point-in-time snapshot cryptographic hash. |
| `SourcingId` | `SourcingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoSourcingHdr.SourcingId`. (FK -> `PoSourcingHdr.UID`) |

### PoSourcingHdr
- **SQL Table:** `dbo.PoSourcingHdr` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSourcingHdr` | **Role:** Transaction Header
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** RFQ / Sourcing event header (`SourcingNo`) created directly or from a PR (`SourceType = DIRECT/PR`), tracking reply deadline, buyer, and status (`DRAFT` -> `COLLECTING_QUOTES` -> `AWARDED` -> `CONVERTED`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `SourcingId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | FK/reference to `PoSourcingHdr.SourcingId`. |
| `BaseCurrency` | `BaseCurrency` | `nvarchar(20)` | NOT NULL | - | Base currency. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | - | Branch / site identifier within the company. |
| `BuyerCode` | `BuyerCode` | `nvarchar(20)` | NULL | - | Buyer code. |
| `CancelReason` | `CancelReason` | `nvarchar(500)` | NULL | - | Cancel reason. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DeliveryWhse` | `DeliveryWhse` | `nvarchar(20)` | NULL | - | Delivery warehouse. |
| `DeptCode` | `DeptCode` | `nvarchar(20)` | NULL | - | Department code (`MsDept.DeptCode`). |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `ProjectCode` | `ProjectCode` | `nvarchar(20)` | NULL | - | Project code (`MsProject.ProjCode`). |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `ReplyDeadline` | `ReplyDeadline` | `datetime2` | NULL | - | Date/time of reply deadline. |
| `RequestDate` | `RequestDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Request date. |
| `Requester` | `Requester` | `nvarchar(50)` | NULL | - | Requester. |
| `RequiredDate` | `RequiredDate` | `datetime2` | NULL | - | Required date. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SourcePrNo` | `SourcePrNo` | `nvarchar(30)` | NULL | - | Source purchase requisition number. |
| `SourceType` | `SourceType` | `nvarchar(20)` | NOT NULL | - | Source type. |
| `SourcingNo` | `SourcingNo` | `nvarchar(30)` | NOT NULL | - | Sourcing / RFQ document number (`PoSourcingHdr.SourcingNo`). |
| `Status` | `Status` | `nvarchar(30)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `Title` | `Title` | `nvarchar(200)` | NOT NULL | - | Title. |
| `WorkOrderNo` | `WorkOrderNo` | `nvarchar(30)` | NULL | - | Production Work Order document number (`PrWorkOrder.WorkOrderNo`). |

### PoSourcingLine
- **SQL Table:** `dbo.PoSourcingLine` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSourcingLine` | **Role:** Transaction Line
- **Primary Key:** `UID`
- **Foreign Keys:** `(CompanyCode, BranchCode, SourcingId)` -> `PoSourcingHdr(CompanyCode, BranchCode, UID)`
- **Usage:** Requested items/quantities on a `PoSourcingHdr` RFQ.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `SourcingLineId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Sourcing line id. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `PoSourcingHdr.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PoSourcingHdr.CompanyCode`) |
| `DeliveryWhse` | `DeliveryWhse` | `nvarchar(20)` | NULL | - | Delivery warehouse. |
| `Description` | `Description` | `nvarchar(200)` | NOT NULL | - | Description. |
| `ICode` | `ICode` | `nvarchar(50)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `LineNo` | `LineNo` | `smallint` | NOT NULL | Def=`0` | 1-based line sequence number within the document. |
| `Notes` | `Notes` | `nvarchar(500)` | NULL | - | Notes. |
| `OneTimeItemYn` | `OneTimeItemYn` | `bit` | NOT NULL | Def=`False` | One time item yes/no flag. |
| `PackSz` | `PackSz` | `decimal(18,6)` | NOT NULL | Def=`0` | Pack sz. |
| `PrLineNo` | `PrLineNo` | `smallint` | NULL | - | Purchase requisition line number. |
| `PrNo` | `PrNo` | `nvarchar(30)` | NULL | - | Purchase Requisition document number (`POPR.PRNo`). |
| `PrOriginalVendorCd` | `PrOriginalVendorCd` | `nvarchar(20)` | NULL | - | Purchase requisition original vendor code. |
| `RequestedQty` | `RequestedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Requested quantity. |
| `RequestedStdQty` | `RequestedStdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Requested standard quantity. |
| `RequestedUom` | `RequestedUom` | `nvarchar(20)` | NOT NULL | - | Requested unit of measure. |
| `RequiredDate` | `RequiredDate` | `datetime2` | NULL | - | Required date. |
| `SourcingId` | `SourcingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoSourcingHdr.SourcingId`. (FK -> `PoSourcingHdr.UID`) |
| `Specification` | `Specification` | `nvarchar(500)` | NULL | - | Specification. |
| `StdUom` | `StdUom` | `nvarchar(20)` | NOT NULL | - | Standard unit of measure. |

### PoSourcingQuote
- **SQL Table:** `dbo.PoSourcingQuote` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSourcingQuote` | **Role:** Transaction Child
- **Primary Key:** `UID`
- **Foreign Keys:** `(SourcingSupplierId)` -> `PoSourcingSupplier(UID)`, `(CompanyCode, BranchCode, SourcingId)` -> `PoSourcingHdr(CompanyCode, BranchCode, UID)`
- **Usage:** Supplier quotation header received for a `PoSourcingHdr` (currency, validity, freight allocation mode, lead time).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `QuoteId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | FK/reference to `PoSourcingQuote.QuoteId`. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `PoSourcingHdr.BranchCode`) |
| `BuyerNotes` | `BuyerNotes` | `nvarchar(500)` | NULL | - | Buyer notes. |
| `BuyingTermCode` | `BuyingTermCode` | `nvarchar(20)` | NULL | - | Buying term code. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PoSourcingHdr.CompanyCode`) |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `Currency` | `Currency` | `nvarchar(20)` | NOT NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `ExchangeRateDate` | `ExchangeRateDate` | `datetime2` | NULL | - | Exchange rate date. |
| `ExchangeRateToBase` | `ExchangeRateToBase` | `decimal(18,8)` | NULL | - | Exchange rate to base. |
| `ExpiryDate` | `ExpiryDate` | `datetime2` | NULL | - | Expiry date. |
| `FreightAllocationMode` | `FreightAllocationMode` | `nvarchar(20)` | NOT NULL | - | Freight allocation mode. |
| `HeaderFreightAmount` | `HeaderFreightAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Header freight amount. |
| `HeaderOtherCharges` | `HeaderOtherCharges` | `decimal(18,2)` | NOT NULL | Def=`0` | Header other charges. |
| `IsInclusive` | `IsInclusive` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `PayTermCode` | `PayTermCode` | `nvarchar(20)` | NULL | - | Payment term code. |
| `QuoteChannel` | `QuoteChannel` | `nvarchar(30)` | NULL | - | Quote channel. |
| `QuoteDate` | `QuoteDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Quote date. |
| `QuoteRevNo` | `QuoteRevNo` | `smallint` | NOT NULL | Def=`0` | Quote revision/reversal number. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SourcingId` | `SourcingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoSourcingHdr.SourcingId`. (FK -> `PoSourcingHdr.UID`) |
| `SourcingSupplierId` | `SourcingSupplierId` | `bigint` | NOT NULL | FK, Def=`0` | Sourcing supplier id. (FK -> `PoSourcingSupplier.UID`) |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `SupplierQuoteRef` | `SupplierQuoteRef` | `nvarchar(50)` | NOT NULL | - | Supplier quote reference. |

### PoSourcingQuoteLine
- **SQL Table:** `dbo.PoSourcingQuoteLine` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSourcingQuoteLine` | **Role:** Transaction Child
- **Primary Key:** `UID`
- **Foreign Keys:** `(SourcingLineId)` -> `PoSourcingLine(UID)`, `(CompanyCode, BranchCode, QuoteId)` -> `PoSourcingQuote(CompanyCode, BranchCode, UID)`
- **Usage:** Quoted unit prices, MOQ, lead time, and line status (`QUOTED`/`NO_QUOTE`) under a `PoSourcingQuote`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `QuoteLineId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Quote line id. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `PoSourcingQuote.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PoSourcingQuote.CompanyCode`) |
| `DiscAmt` | `DiscAmt` | `decimal(18,2)` | NOT NULL | Def=`0` | Discount amount. |
| `DiscPer` | `DiscPer` | `decimal(9,4)` | NOT NULL | Def=`0` | Discount per. |
| `EstimatedDeliveryDate` | `EstimatedDeliveryDate` | `datetime2` | NULL | - | Estimated delivery date. |
| `ExceptionsNote` | `ExceptionsNote` | `nvarchar(500)` | NULL | - | Exceptions note. |
| `IsComparable` | `IsComparable` | `bit` | NOT NULL | Def=`False` | Flag indicating whether comparable. |
| `LeadTimeDays` | `LeadTimeDays` | `int` | NULL | - | Lead time days. |
| `LineCharges` | `LineCharges` | `decimal(18,2)` | NOT NULL | Def=`0` | Line charges. |
| `LineStatus` | `LineStatus` | `nvarchar(20)` | NOT NULL | - | Line status. |
| `Moq` | `Moq` | `decimal(18,4)` | NULL | - | Minimum order quantity. |
| `NonComparableReason` | `NonComparableReason` | `nvarchar(200)` | NULL | - | Non comparable reason. |
| `NonRecoverableTaxPer` | `NonRecoverableTaxPer` | `decimal(9,4)` | NOT NULL | Def=`0` | Non recoverable tax per. |
| `NormalizedBaseUnitCost` | `NormalizedBaseUnitCost` | `decimal(18,6)` | NULL | - | Normalized base unit cost. |
| `NormalizedComparableLandedTotal` | `NormalizedComparableLandedTotal` | `decimal(18,2)` | NULL | - | Normalized comparable landed total. |
| `NormalizedTaxInclusivePayableTotal` | `NormalizedTaxInclusivePayableTotal` | `decimal(18,2)` | NULL | - | Normalized tax inclusive payable total. |
| `OfferedSpec` | `OfferedSpec` | `nvarchar(500)` | NULL | - | Offered spec. |
| `QuoteId` | `QuoteId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoSourcingQuote.QuoteId`. (FK -> `PoSourcingQuote.UID`) |
| `QuotedPackSz` | `QuotedPackSz` | `decimal(18,6)` | NOT NULL | Def=`0` | Quoted pack sz. |
| `QuotedQty` | `QuotedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quoted quantity. |
| `QuotedStdQty` | `QuotedStdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quoted standard quantity. |
| `QuotedUom` | `QuotedUom` | `nvarchar(20)` | NOT NULL | - | Quoted unit of measure. |
| `SourcingId` | `SourcingId` | `bigint` | NOT NULL | Def=`0` | FK/reference to `PoSourcingHdr.SourcingId`. |
| `SourcingLineId` | `SourcingLineId` | `bigint` | NOT NULL | FK, Def=`0` | Sourcing line id. (FK -> `PoSourcingLine.UID`) |
| `TaxGroupCode` | `TaxGroupCode` | `nvarchar(20)` | NULL | - | Tax group code. |
| `TaxPer` | `TaxPer` | `decimal(9,4)` | NOT NULL | Def=`0` | Tax per. |
| `UnitPrice` | `UnitPrice` | `decimal(18,6)` | NOT NULL | Def=`0` | Unit selling or purchase price. |
| `VendorPartNo` | `VendorPartNo` | `nvarchar(50)` | NULL | - | Vendor part number. |
| `WarrantyTerms` | `WarrantyTerms` | `nvarchar(200)` | NULL | - | Warranty terms. |

### PoSourcingSupplier
- **SQL Table:** `dbo.PoSourcingSupplier` | **Entity:** `ErpWeb.Model.Entities.Purchase.PoSourcingSupplier` | **Role:** Transaction Child
- **Primary Key:** `UID`
- **Foreign Keys:** `(CompanyCode, BranchCode, SourcingId)` -> `PoSourcingHdr(CompanyCode, BranchCode, UID)`
- **Usage:** Invited suppliers and their response status (`INVITED`/`QUOTED`/`DECLINED`/`WITHDRAWN`) on a `PoSourcingHdr`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `SourcingSupplierId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Sourcing supplier id. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `PoSourcingHdr.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `PoSourcingHdr.CompanyCode`) |
| `ContactEmail` | `ContactEmail` | `nvarchar(100)` | NULL | - | Contact email. |
| `ContactPerson` | `ContactPerson` | `nvarchar(100)` | NULL | - | Contact person. |
| `ContactPhone` | `ContactPhone` | `nvarchar(50)` | NULL | - | Contact phone. |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DefaultCurrency` | `DefaultCurrency` | `nvarchar(20)` | NULL | - | Default currency. |
| `Notes` | `Notes` | `nvarchar(500)` | NULL | - | Notes. |
| `ResponseStatus` | `ResponseStatus` | `nvarchar(20)` | NOT NULL | - | Response status. |
| `SourcingId` | `SourcingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `PoSourcingHdr.SourcingId`. (FK -> `PoSourcingHdr.UID`) |
| `SuppCode` | `SuppCode` | `nvarchar(20)` | NULL | - | Supplier account code (`POSupplier.SuppCode`). |
| `SupplierName` | `SupplierName` | `nvarchar(100)` | NOT NULL | - | Supplier name snapshot. |

### PurchaseCostAdjustment
- **SQL Table:** `dbo.PurchaseCostAdjustment` | **Entity:** `ErpWeb.Model.Entities.Purchase.PurchaseCostAdjustment` | **Role:** Ledger Evidence
- **Primary Key:** `Id`
- **Foreign Keys:** `(InventoryAdjustmentFactId)` -> `StockValuationFact(Id)`, `(ReversesAdjustmentId)` -> `PurchaseCostAdjustment(Id)`, `(CompanyCode, BranchCode, StockPostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Immutable audit row recording procurement price/cost variance adjustments against inventory or COGS.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `ActualBaseAmount` | `ActualBaseAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Actual base amount. |
| `AdjustmentType` | `AdjustmentType` | `nvarchar(30)` | NOT NULL | - | Adjustment type. |
| `BaseQty` | `BaseQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockPosting.BranchCode`) |
| `CommercialReferenceAmount` | `CommercialReferenceAmount` | `decimal(19,6)` | NULL | - | Commercial reference amount. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockPosting.CompanyCode`) |
| `ConsumedVarianceAmount` | `ConsumedVarianceAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Consumed variance amount. |
| `CostMethod` | `CostMethod` | `nvarchar(30)` | NOT NULL | - | Cost method. |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `InventoryAdjustmentAmount` | `InventoryAdjustmentAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Inventory adjustment amount. |
| `InventoryAdjustmentFactId` | `InventoryAdjustmentFactId` | `bigint` | NULL | FK | Inventory adjustment fact id. (FK -> `StockValuationFact.Id`) |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `PoLineNo` | `PoLineNo` | `smallint` | NULL | - | Purchase order line number. |
| `PoNo` | `PoNo` | `nvarchar(50)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PoRelNo` | `PoRelNo` | `smallint` | NULL | - | Purchase Order release/revision number (`0` or `1`+). |
| `ReferenceBaseAmount` | `ReferenceBaseAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Reference base amount. |
| `ReversesAdjustmentId` | `ReversesAdjustmentId` | `bigint` | NULL | FK | Reverses adjustment id. (FK -> `PurchaseCostAdjustment.Id`) |
| `SourceCostingRevision` | `SourceCostingRevision` | `int` | NOT NULL | Def=`0` | Source costing revision. |
| `SourceDocumentLine` | `SourceDocumentLine` | `int` | NOT NULL | Def=`0` | Source document line. |
| `SourceDocumentNo` | `SourceDocumentNo` | `nvarchar(50)` | NOT NULL | - | Originating document number. |
| `SourceDocumentType` | `SourceDocumentType` | `nvarchar(30)` | NOT NULL | - | Originating document type code. |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |
| `TotalAdjustmentAmount` | `TotalAdjustmentAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Total adjustment amount. |

### PurchaseReceiptCostSettlement
- **SQL Table:** `dbo.PurchaseReceiptCostSettlement` | **Entity:** `ErpWeb.Model.Entities.Purchase.PurchaseReceiptCostSettlement` | **Role:** Ledger Evidence
- **Primary Key:** `Id`
- **Foreign Keys:** `(ReceiptValuationFactId)` -> `StockValuationFact(Id)`, `(ReversesSettlementId)` -> `PurchaseReceiptCostSettlement(Id)`, `(CompanyCode, BranchCode, StockPostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Immutable slice linking a `PoInvoiceDetail` line to one exact Goods Receipt (`GR`) `StockValuationFact`, tracking receipt-vs-invoice cost settlement.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `AllocatedActualBaseAmount` | `AllocatedActualBaseAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Allocated actual base amount. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockPosting.BranchCode`) |
| `CommercialVarianceAmount` | `CommercialVarianceAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Commercial variance amount. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockPosting.CompanyCode`) |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `PiCostingRevision` | `PiCostingRevision` | `int` | NOT NULL | Def=`0` | Pi costing revision. |
| `PiDocNo` | `PiDocNo` | `nvarchar(30)` | NOT NULL | - | Pi doc number. |
| `PiLineNo` | `PiLineNo` | `smallint` | NOT NULL | Def=`0` | Pi line number. |
| `PoLineNo` | `PoLineNo` | `smallint` | NOT NULL | Def=`0` | Purchase order line number. |
| `PoNo` | `PoNo` | `nvarchar(50)` | NOT NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PoRelNo` | `PoRelNo` | `smallint` | NOT NULL | Def=`0` | Purchase Order release/revision number (`0` or `1`+). |
| `ReceiptBatchNo` | `ReceiptBatchNo` | `int` | NULL | - | Receipt batch number. |
| `ReceiptCommercialBaseAmount` | `ReceiptCommercialBaseAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Receipt commercial base amount. |
| `ReceiptCommercialUnitCost` | `ReceiptCommercialUnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Receipt commercial unit cost. |
| `ReceiptInventoryHistoryId` | `ReceiptInventoryHistoryId` | `int` | NULL | - | Receipt inventory history id. |
| `ReceiptValuationBaseAmount` | `ReceiptValuationBaseAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Receipt valuation base amount. |
| `ReceiptValuationFactId` | `ReceiptValuationFactId` | `bigint` | NOT NULL | FK, Def=`0` | Receipt valuation fact id. (FK -> `StockValuationFact.Id`) |
| `ReceiptValuationUnitCost` | `ReceiptValuationUnitCost` | `decimal(19,6)` | NOT NULL | Def=`0` | Receipt valuation unit cost. |
| `ReversesSettlementId` | `ReversesSettlementId` | `bigint` | NULL | FK | Reverses settlement id. (FK -> `PurchaseReceiptCostSettlement.Id`) |
| `SettledBaseQty` | `SettledBaseQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Settled base quantity. |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |
| `ValuationVarianceAmount` | `ValuationVarianceAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Valuation variance amount. |
