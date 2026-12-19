# Module 2: Sales, Customer Profile, Delivery & e-Invoice Tables

> [!NOTE]
> Generated directly from `ErpWeb.Model.Data.AppDbContext` EF Core SQL Server metadata (`277` total tables) and entity source annotations.

## Module Summary Points

- **7 CustomerProfile (`SaCust*`, `SaDis*`) + 50 Sales (`Sa*`, `IvCustPrice*`, `IvAreaCode`, `IvMSCode`, `EInvDocSubmission`, `SalesReturn*`) = 57 tables**.
- **Document Revision Chain (`CustRel` / `IsCurrent` / `LastCustRel`)**: `SaQT`, `SaSO`, `SaDO`, `SaInvoice`, and `SaCDN` maintain full immutable revision histories; only `IsCurrent = 1` is the live authoritative revision.
- **Dual Stock/COGS Ownership (`LinkDo`)**: `SaDO` posts physical stock-out (`SP` batch in `IvTrxBatch`) and creates the authoritative `SA_DO` valuation fact. When `SaInvoiceDetail.LinkDo = 1`, invoicing aggregates existing DO valuation without creating a second stock movement; direct lines (`LinkDo = 0`) post `SP` from the invoice (`SA_INVOICE`).
- **Fulfilment & Logistics Split**: `SaDocApplication` tracks line-level `QT -> SO -> DO -> INV -> CDN` consumption. `SaDeliveryRequest*` bridges SO demand to Production Work Orders (`SaDeliveryRequestStockReservation` is advisory only). `SaDeliveryTrip*` / `SaDeliveryAttempt*` / `SaDeliveryPodAttachment` handle fleet dispatch and POD.
- **Sales Return & e-Invoice**: `SaCDN` (`CR` batch) maps return costs back to exact outbound sales facts via `SalesReturnCostAllocation` (+ `SalesReturnStandardCostVariance`). LHDN MyInvois submissions are logged in `SaEInvoiceLog` and `EInvDocSubmission`.

## Table List & Quick Usage

| # | SQL Table | Entity Class | Role | Primary Key | Usage |
|---|---|---|---|---|---|
| 1 | [SaCust](#sacust) | `SaCust` | Master | `CompanyCode`, `CustCode` | Primary Customer Master (`CustCode`) holding billing/shipping defaults, TIN/BRN/SST e-Invoice registration fields, credit limit/terms, currency, price group (`CustPriceCode`), discount group, sales rep, LMW flag, and industry/channel/source tags. |
| 2 | [SaCustAdd](#sacustadd) | `SaCustAdd` | Master Extension | `CompanyCode`, `CustCode`, `Line` | Additional ship-to / branch delivery addresses per customer (`SaCust`), including contact details and geolocation. |
| 3 | [SaCustContact](#sacustcontact) | `SaCustContact` | Master Extension | `CompanyCode`, `CustCode`, `Line` | Additional contact persons (name, designation, phone, email) linked to a customer (`SaCust`). |
| 4 | [SaCustGroup](#sacustgroup) | `SaCustGroup` | Master | `CompanyCode`, `CustGroupCode` | Customer group classification master (`CustGroup`) with optional default price list linkage. |
| 5 | [SaCustType](#sacusttype) | `SaCustType` | Master | `CompanyCode`, `CustTypeCode` | Customer type classification master (`CustType`). |
| 6 | [SaDisCust](#sadiscust) | `SaDisCust` | Master Extension | `CompanyCode`, `GroupName`, `PayCode`, `CustCode` | Bridge assigning customers (`CustCode`) to discount groups (`SaDisGroup`). |
| 7 | [SaDisGroup](#sadisgroup) | `SaDisGroup` | Master | `CompanyCode`, `GroupName`, `PayCode` | Customer discount group master (`DisGroup`) defining tiered discount percentages. |
| 8 | [EInvDocSubmission](#einvdocsubmission) | `EInvDocSubmission` | e-Invoice Registry | `ID` | Submission registry (`dbo.EInvDocSubmission`) storing one row per LHDN MyInvois accepted document (Sales INV/CN/DN and Self-Billed Purchase INV/CN/DN) with `submissionUUID`, `documentUUID`, `longId`, status, and timestamps. |
| 9 | [IvAreaCode](#ivareacode) | `IvAreaCode` | Master | `CompanyCode`, `AreaCode` | Geographic area/region code master used by Customer and Supplier profiles. |
| 10 | [IvCustPrice](#ivcustprice) | `IvCustPrice` | Master | `Id` | Item-by-UOM unit prices inside an `IvCustPriceGroup` price list (no automatic UOM conversion). |
| 11 | [IvCustPriceGroup](#ivcustpricegroup) | `IvCustPriceGroup` | Master | `CompanyCode`, `CustPriceCode` | Customer price list / price-group header referenced by `SaCust.CustPriceCode`. |
| 12 | [IvMSCode](#ivmscode) | `IvMsCode` | Master | `ID` | Shared master code table keyed by `CodeType` (`STATE`, `TAX`, `PAYCODE`, `INDUSTRY`, `CHANNEL`, `SOURCE`) with optional lat/long coordinates. |
| 13 | [SaCDN](#sacdn) | `SaCdn` | Transaction Header | `CompanyCode`, `BranchCode`, `DocNo` | Sales Credit Note / Debit Note header (`CdnNo`, `Type = CN/DN`). Handles financial adjustments, physical customer stock returns (`CR` batch in `IvTrxBatch`), and e-Invoice submission status. |
| 14 | [SaCDNDetail](#sacdndetail) | `SaCdnDetail` | Transaction Line | `CompanyCode`, `BranchCode`, `DocNo`, `Line` | Sales Credit/Debit Note lines (`SaCdn`), linking to originating invoice/line (`SourceInvNo`, `SourceInvLineNo`), return stock qty/location/lot, and tax. |
| 15 | [SaComment](#sacomment) | `SaComment` | Master | `CompanyCode`, `CommID` | Reusable canned comment master for Sales documents. |
| 16 | [SaCountry](#sacountry) | `SaCountry` | Master | `CountryCode` | Country code master (ISO codes / LHDN country codes). |
| 17 | [SaCurrRate](#sacurrrate) | `SaCurrRate` | Master | `SDate`, `EDate`, `CurrCode` | Effective-dated currency exchange rate table (`CurCode`, `EffDate`, `Rate`) used across Sales, Purchase, and Inventory GRN valuation. |
| 18 | [SaCurrency](#sacurrency) | `SaCurrency` | Master | `CompanyCode`, `CurrCode` | Currency code master (`CurCode`, symbol, description). |
| 19 | [SaCustSubGroup](#sacustsubgroup) | `SaCustSubGroup` | Master | `CompanyCode`, `CustSubGroupCode` | Customer sub-group reference master. |
| 20 | [SaDO](#sado) | `SaDo` | Transaction Header | `CompanyCode`, `BranchCode`, `DONo` | Delivery Order header (`DoNo`, `CustRel`). Drives physical stock-out (`SP` batch in `IvTrxBatch`) and serves as the authoritative COGS valuation source (`SA_DO`) when invoices link to DOs. |
| 21 | [SaDODetail](#sadodetail) | `SaDoDetail` | Transaction Line | `CompanyCode`, `BranchCode`, `DONo`, `Line` | Delivery Order line items (`SaDo`), recording delivered/shipped qty, SO link (`SoNo`, `SoLineNo`), warehouse/location/lot, pricing, and tax. |
| 22 | [SaDeliveryAttempt](#sadeliveryattempt) | `SaDeliveryAttempt` | Logistics Execution | `CompanyCode`, `BranchCode`, `AttemptID` | Records an actual delivery attempt (`AttemptNo`) at a stop, arrival/outcome status, and exception reason. |
| 23 | [SaDeliveryAttemptDo](#sadeliveryattemptdo) | `SaDeliveryAttemptDo` | Logistics Bridge | `CompanyCode`, `BranchCode`, `AttemptID`, `DONo` | Maps which Delivery Orders (`SaDo`) were covered in a `SaDeliveryAttempt`. |
| 24 | [SaDeliveryDriver](#sadeliverydriver) | `SaDeliveryDriver` | Master | `CompanyCode`, `BranchCode`, `DriverId` | Delivery driver master for fleet/dispatch trip planning. |
| 25 | [SaDeliveryExceptionReason](#sadeliveryexceptionreason) | `SaDeliveryExceptionReason` | Master | `CompanyCode`, `BranchCode`, `ReasonCode` | Standardized reason codes for failed/partial delivery attempts (POD exceptions). |
| 26 | [SaDeliveryPodAttachment](#sadeliverypodattachment) | `SaDeliveryPodAttachment` | Logistics Evidence | `CompanyCode`, `BranchCode`, `AttachmentID` | Proof-of-Delivery (POD) attachments (photos/signatures/docs) captured on a `SaDeliveryAttempt`. |
| 27 | [SaDeliveryRequest](#sadeliveryrequest) | `SaDeliveryRequest` | Fulfilment Handoff | `UID` | Lightweight production/fulfilment demand handoff (`DrNo`) bridging Sales Orders and Production Work Orders. Progress is derived from `SaDeliveryRequestSource` and `PrWorkOrderDemandAllocation`. |
| 28 | [SaDeliveryRequestAudit](#sadeliveryrequestaudit) | `SaDeliveryRequestAuditEvent` | Audit | `UID` | Append-only lifecycle and lineage audit log for `SaDeliveryRequest` transitions. |
| 29 | [SaDeliveryRequestSource](#sadeliveryrequestsource) | `SaDeliveryRequestSource` | Fulfilment Bridge | `UID` | Maps exact Sales Order revision/line (`SoNo`, `CustRel`, `LineNo`) demand into a `SaDeliveryRequest`, tracking requested vs allocated production qty. |
| 30 | [SaDeliveryRequestStockReservation](#sadeliveryrequeststockreservation) | `SaDeliveryRequestStockReservation` | Fulfilment Metadata | `UID` | Advisory stock reservation against `IvBalLoc` for a released `SaDeliveryRequest`. Fulfilment control metadata only; never modifies physical `IvBalLoc` balances. |
| 31 | [SaDeliveryTrip](#sadeliverytrip) | `SaDeliveryTrip` | Logistics Header | `CompanyCode`, `BranchCode`, `TripNo` | Outbound delivery trip header (`TripNo`) assigning driver, vehicle/transporter, departure/completion timestamps, and trip costs (fuel/toll/parking). |
| 32 | [SaDeliveryTripStop](#sadeliverytripstop) | `SaDeliveryTripStop` | Logistics Stop | `CompanyCode`, `BranchCode`, `TripNo`, `StopID` | Ordered customer stops within a `SaDeliveryTrip`. |
| 33 | [SaDeliveryTripStopDo](#sadeliverytripstopdo) | `SaDeliveryTripStopDo` | Logistics Bridge | `CompanyCode`, `BranchCode`, `TripNo`, `StopID`, `DONo` | Links Delivery Orders (`SaDo`) to specific `SaDeliveryTripStop` records. |
| 34 | [SaDeliveryVehicle](#sadeliveryvehicle) | `SaDeliveryVehicle` | Master | `CompanyCode`, `BranchCode`, `VehicleId` | Delivery vehicle master (plate no, weight/volume capacity) for trip planning. |
| 35 | [SaDisGroupItem](#sadisgroupitem) | `SaDisGroupItem` | Master | `ID` | Item-level quantity-band and date-window discount rules (`SaDisGroup` / item discount matrix). |
| 36 | [SaDocApplication](#sadocapplication) | `SaDocApplication` | Fulfilment Ledger | `Id` | Tracks line-level quantity/amount application across Sales documents (`SourceDocType/Id/Line -> TargetDocType/Id/Line` and `RelatedSoNo`). |
| 37 | [SaDocApplicationBackfillSkip](#sadocapplicationbackfillskip) | `SaDocApplicationBackfillSkip` | Support / Migration | `Id` | Audit/diagnostic table recording legacy Sales document lines skipped during `SaDocApplication` backfill. |
| 38 | [SaEInvoiceLog](#saeinvoicelog) | `SaEInvoiceLog` | Audit / e-Invoice | `Id` | Append-only history of every LHDN MyInvois API action (validate, submit, recover, refresh, cancel, retry) for Sales `SaInvoice` / `SaCdn`. |
| 39 | [SaInvoice](#sainvoice) | `SaInvoice` | Transaction Header | `CompanyCode`, `BranchCode`, `InvNo` | Sales Invoice header (`InvNo`, `CustRel`). Supports DO-linked invoicing (`LinkDo = true`, no second stock movement) or direct stock-out invoicing (`LinkDo = false`, posts `SP` batch), plus LHDN MyInvois e-Invoice status snapshots (`IRBM*`). |
| 40 | [SaInvoiceDetail](#sainvoicedetail) | `SaInvoiceDetail` | Transaction Line | `ID` | Sales Invoice line items (`SaInvoice`), capturing billed qty, unit price, `LinkDo` flag, DO/SO lineage, tax, LHDN classification, and GL code. |
| 41 | [SaItemCust](#saitemcust) | `SaItemCust` | Master | `CompanyCode`, `CustCode`, `ICode`, `SellingUOM`, `MOQ` | Customer-specific item catalog (`CustCode + ICode + SellingUOM + MOQ`) storing customer part number, MOQ band, and customer-specific selling price. |
| 42 | [SaLMW](#salmw) | `SaLMW` | Master / Compliance | `CompanyCode`, `LicenseNo`, `CustCode` | Malaysia LMW (Licensed Manufacturing Warehouse) licence register per company/licence/customer with date validity windows. |
| 43 | [SaPaymentTerm](#sapaymentterm) | `SaPaymentTerm` | Master | `CompanyCode`, `PayCode` | Payment term master (`PayCode`, e.g., COD, Net 30) and net credit days. |
| 44 | [SaPriceChangeBatch](#sapricechangebatch) | `SaPriceChangeBatch` | Audit / Pricing | `PriceChangeBatchId` | Append-only header recording bulk or individual sales-price master changes (`ChangedAtUtc`, `ChangedBy`, filter/adjustment method). |
| 45 | [SaPriceChangeLine](#sapricechangeline) | `SaPriceChangeLine` | Audit / Pricing | `PriceChangeLineId` | Immutable before/after price snapshot lines under `SaPriceChangeBatch` (survives later master deletions). |
| 46 | [SaQT](#saqt) | `SaQt` | Transaction Header | `CompanyCode`, `BranchCode`, `QTNo`, `CustRel` | Sales Quotation header (`QtNo`, `CustRel` revision). Mirrors SO revision tracking (`IsCurrent`, `LastCustRel`, `RevisionReason`) without fulfilment/billing columns. |
| 47 | [SaQTDetail](#saqtdetail) | `SaQtDetail` | Transaction Line | `CompanyCode`, `BranchCode`, `QTNo`, `CustRel`, `Line` | Sales Quotation line items (`SaQt`) storing item, qty, UOM, pricing source/override, discount, tax, and line totals. |
| 48 | [SaSO](#saso) | `SaSo` | Transaction Header | `CompanyCode`, `BranchCode`, `SONo`, `CustRel` | Sales Order header (`SoNo`, `CustRel` revision). Tracks revision chain (`IsCurrent`, `LastCustRel`), `Status`, `FulfillmentStatus`, `BillingStatus`, optional source Quotation (`QtNo`, `QtCustRel`), customer/shipping/invoice snapshots, and totals. |
| 49 | [SaSODetail](#sasodetail) | `SaSoDetail` | Transaction Line | `CompanyCode`, `BranchCode`, `SONo`, `CustRel`, `Line` | Sales Order line items (`SaSo`) storing ordered, shipped, balance, delivered, invoiced, and written-off quantities, pricing/override metadata, tax, and line dates. |
| 50 | [SaSOType](#sasotype) | `SaSOType` | Master | `CompanyCode`, `SOTypeCode` | Sales Order type classification master (`SOType`). |
| 51 | [SaSalesRep](#sasalesrep) | `SaSalesRep` | Master | `CompanyCode`, `SRepCode` | Sales representative master (`SRepCode`) with contact details and active status. |
| 52 | [SaSalesRepTarget](#sasalesreptarget) | `SaSalesRepTarget` | Master / Analysis | `CompanyCode`, `SRepCode`, `Year`, `Month` | Company-wide monthly sales target per `SRepCode + Year + Month` used in Sales Summary attainment analysis. |
| 53 | [SaShipVia](#sashipvia) | `SaShipVia` | Master | `CompanyCode`, `ShipViaCode` | Shipping carrier / method master (`ShipVia`). |
| 54 | [SaShippingLeadTime](#sashippingleadtime) | `SaShippingLeadTime` | Master | `CompanyCode`, `LeadTimeCode` | Shipping lead-time reference (`Days`, `INTERNAL`/`EXTERNAL`). |
| 55 | [SaTaxGroup](#sataxgroup) | `SaTaxGroup` | Master | `CompanyCode`, `TaxGrCode` | Tax group master (`TaxGrCode`) storing tax rate, LHDN tax type, and output/input GL account codes. |
| 56 | [SalesReturnCostAllocation](#salesreturncostallocation) | `SalesReturnCostAllocation` | Ledger Bridge | `Id` | Immutable allocation of a customer-return (`CR`) qty/value back to the exact outbound `StockValuationFact` (`SA_DO` or `SA_INVOICE`). Rollback appends a linked reversal row. |
| 57 | [SalesReturnStandardCostVariance](#salesreturnstandardcostvariance) | `SalesReturnStandardCostVariance` | Ledger Evidence | `Id` | Immutable GL/management bridge recording variance between a Standard-Cost return receipt and the original COGS basis. |

---

## Detailed Table & Column Reference

### SaCust
- **SQL Table:** `dbo.SaCust` | **Entity:** `ErpWeb.Model.Entities.CustomerProfile.SaCust` | **Role:** Master
- **Primary Key:** `CompanyCode`, `CustCode`
- **Foreign Keys:** None
- **Usage:** Primary Customer Master (`CustCode`) holding billing/shipping defaults, TIN/BRN/SST e-Invoice registration fields, credit limit/terms, currency, price group (`CustPriceCode`), discount group, sales rep, LMW flag, and industry/channel/source tags.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `CustCode` | `CustCode` | `nvarchar(30)` | NOT NULL | PK | Customer account code (`SaCust.CustCode`). |
| `Address1` | `Address1` | `nvarchar(100)` | NULL | - | Address 1. |
| `Address2` | `Address2` | `nvarchar(100)` | NULL | - | Address 2. |
| `Address3` | `Address3` | `nvarchar(100)` | NULL | - | Address 3. |
| `Address4` | `Address4` | `nvarchar(100)` | NULL | - | Address 4. |
| `AgingType` | `AgingType` | `nvarchar(20)` | NULL | - | Aging type. |
| `AppInvoice` | `AppInvoice` | `bit` | NULL | - | App invoice. |
| `AppShip` | `AppShip` | `bit` | NULL | - | App shipping/delivery. |
| `AreaCode` | `AreaCode` | `nvarchar(20)` | NULL | - | Area code. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `ChannelCode` | `ChannelCode` | `nvarchar(20)` | NULL | - | Channel code. |
| `City` | `City` | `nvarchar(50)` | NULL | - | City. |
| `CjLmw` | `CjLmw` | `nvarchar(50)` | NULL | - | Cj lmw. |
| `ContactEmail` | `ContactEmail` | `nvarchar(100)` | NULL | - | Contact email. |
| `ContactFax` | `ContactFax` | `nvarchar(50)` | NULL | - | Contact fax. |
| `ContactPerson` | `ContactPerson` | `nvarchar(100)` | NULL | - | Contact person. |
| `ContactTelp` | `ContactTelp` | `nvarchar(50)` | NULL | - | Contact telephone number. |
| `Country` | `Country` | `nvarchar(50)` | NULL | - | Country. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CreditLimit` | `CreditLimit` | `decimal(18,2)` | NULL | - | Credit limit. |
| `CreditTerm` | `CreditTerm` | `nvarchar(50)` | NULL | - | Credit term. |
| `Currency` | `Currency` | `nvarchar(10)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `CustBrn` | `CustBrn` | `nvarchar(50)` | NULL | - | Customer business registration number. |
| `CustGroupCode` | `CustGroupCode` | `nvarchar(20)` | NULL | - | Customer group code. |
| `CustName` | `CustName` | `nvarchar(200)` | NOT NULL | - | Customer name snapshot. |
| `CustPriceCode` | `CustPriceCode` | `nvarchar(20)` | NULL | - | Customer unit price code. |
| `CustShortName` | `CustShortName` | `nvarchar(100)` | NULL | - | Customer short name. |
| `CustSource` | `CustSource` | `nvarchar(20)` | NULL | - | Lead / acquisition source (IvMSCode `SOURCE`). Phase 1 sales analysis joins this live value, so sales-by-source is **current** attribution, not a historical snapshot. |
| `CustType` | `CustType` | `nvarchar(20)` | NULL | - | Customer type. |
| `DecPoint` | `DecPoint` | `bit` | NULL | - | Dec point. |
| `Department` | `Department` | `nvarchar(50)` | NULL | - | Department. |
| `DiscountMethod` | `DiscountMethod` | `nvarchar(20)` | NULL | - | Discount method. |
| `Email` | `Email` | `nvarchar(100)` | NULL | - | Email. |
| `Fax` | `Fax` | `nvarchar(50)` | NULL | - | Fax. |
| `GlCode` | `GlCode` | `nvarchar(20)` | NULL | - | General Ledger account code. |
| `GroupDiscount` | `GroupDiscount` | `nvarchar(20)` | NULL | - | Group discount. |
| `GSTRegNo` | `GstregNo` | `nvarchar(50)` | NULL | - | Gstreg number. |
| `IndustryCode` | `IndustryCode` | `nvarchar(20)` | NULL | - | Industry code. |
| `InvAddress1` | `InvAddress1` | `nvarchar(100)` | NULL | - | Invoice address 1. |
| `InvAddress2` | `InvAddress2` | `nvarchar(100)` | NULL | - | Invoice address 2. |
| `InvAddress3` | `InvAddress3` | `nvarchar(100)` | NULL | - | Invoice address 3. |
| `InvCity` | `InvCity` | `nvarchar(50)` | NULL | - | Invoice/bill-to city snapshot. |
| `InvCountry` | `InvCountry` | `nvarchar(50)` | NULL | - | Invoice/bill-to country snapshot. |
| `InvEmail` | `InvEmail` | `nvarchar(100)` | NULL | - | Invoice/bill-to email snapshot. |
| `InvFax` | `InvFax` | `nvarchar(50)` | NULL | - | Invoice/bill-to fax snapshot. |
| `InvName` | `InvName` | `nvarchar(100)` | NULL | - | Invoice/bill-to name snapshot. |
| `InvPostalCode` | `InvPostalCode` | `nvarchar(20)` | NULL | - | Invoice/bill-to postal code snapshot. |
| `InvState` | `InvState` | `nvarchar(50)` | NULL | - | Invoice/bill-to state snapshot. |
| `InvTel` | `InvTel` | `nvarchar(50)` | NULL | - | Invoice/bill-to tel snapshot. |
| `InvTelex` | `InvTelex` | `nvarchar(50)` | NULL | - | Invoice telex. |
| `InvWebsite` | `InvWebsite` | `nvarchar(100)` | NULL | - | Invoice website. |
| `InvoicePrefix` | `InvoicePrefix` | `nvarchar(20)` | NULL | - | Invoice prefix. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LmwAts` | `LmwAts` | `bit` | NULL | - | Lmw ats. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `OpeningAmount` | `OpeningAmount` | `decimal(18,2)` | NULL | - | Opening amount. |
| `PaidUpCapital` | `PaidUpCapital` | `decimal(18,2)` | NULL | - | Paid up capital. |
| `PayCode` | `PayCode` | `nvarchar(20)` | NULL | - | Payment term code (`SaPaymentTerm.PayCode`). |
| `PostalCode` | `PostalCode` | `nvarchar(20)` | NULL | - | Postal code. |
| `PriceMethod` | `PriceMethod` | `nvarchar(50)` | NULL | - | Unit price method. |
| `RegType` | `RegType` | `nvarchar(20)` | NULL | - | Registration type. |
| `Remark` | `Remark` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SalesmanCode` | `SalesmanCode` | `nvarchar(20)` | NULL | - | Salesman code. |
| `ShipAddress1` | `ShipAddress1` | `nvarchar(100)` | NULL | - | Shipping/delivery address 1. |
| `ShipAddress2` | `ShipAddress2` | `nvarchar(100)` | NULL | - | Shipping/delivery address 2. |
| `ShipAddress3` | `ShipAddress3` | `nvarchar(100)` | NULL | - | Shipping/delivery address 3. |
| `ShipCity` | `ShipCity` | `nvarchar(50)` | NULL | - | Ship-to city snapshot. |
| `ShipCountry` | `ShipCountry` | `nvarchar(50)` | NULL | - | Ship-to country snapshot. |
| `ShipEmail` | `ShipEmail` | `nvarchar(100)` | NULL | - | Ship-to email snapshot. |
| `ShipFax` | `ShipFax` | `nvarchar(50)` | NULL | - | Ship-to fax snapshot. |
| `ShipName` | `ShipName` | `nvarchar(100)` | NULL | - | Ship-to name snapshot. |
| `ShipPostalCode` | `ShipPostalCode` | `nvarchar(20)` | NULL | - | Ship-to postal code snapshot. |
| `ShipState` | `ShipState` | `nvarchar(50)` | NULL | - | Ship-to state snapshot. |
| `ShipTel` | `ShipTel` | `nvarchar(50)` | NULL | - | Ship-to tel snapshot. |
| `ShipTelex` | `ShipTelex` | `nvarchar(50)` | NULL | - | Shipping/delivery telex. |
| `ShipWebsite` | `ShipWebsite` | `nvarchar(100)` | NULL | - | Shipping/delivery website. |
| `State` | `State` | `nvarchar(50)` | NULL | - | State. |
| `SubGroupCode` | `SubGroupCode` | `nvarchar(20)` | NULL | - | Sub group code. |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `Taxable` | `Taxable` | `bit` | NULL | - | Taxable. |
| `Tel` | `Tel` | `nvarchar(50)` | NULL | - | Telephone number. |
| `Telex` | `Telex` | `nvarchar(50)` | NULL | - | Telex. |
| `TinNo` | `TinNo` | `nvarchar(20)` | NULL | - | Tax identification number number. |
| `Title` | `Title` | `nvarchar(50)` | NULL | - | Title. |
| `Website` | `Website` | `nvarchar(100)` | NULL | - | Website. |

### SaCustAdd
- **SQL Table:** `dbo.SaCustAdd` | **Entity:** `ErpWeb.Model.Entities.CustomerProfile.SaCustAdd` | **Role:** Master Extension
- **Primary Key:** `CompanyCode`, `CustCode`, `Line`
- **Foreign Keys:** `(CompanyCode, CustCode)` -> `SaCust(CompanyCode, CustCode)`
- **Usage:** Additional ship-to / branch delivery addresses per customer (`SaCust`), including contact details and geolocation.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaCust.CompanyCode`) |
| `CustCode` | `CustCode` | `nvarchar(30)` | NOT NULL | PK, FK | Customer account code (`SaCust.CustCode`). (FK -> `SaCust.CustCode`) |
| `Line` | `Line` | `int` | NOT NULL | PK, Def=`0` | Line. |
| `AddName` | `AddName` | `nvarchar(100)` | NULL | - | Add name. |
| `Address1` | `Address1` | `nvarchar(100)` | NULL | - | Address 1. |
| `Address2` | `Address2` | `nvarchar(100)` | NULL | - | Address 2. |
| `Address3` | `Address3` | `nvarchar(100)` | NULL | - | Address 3. |
| `Address4` | `Address4` | `nvarchar(100)` | NULL | - | Address 4. |
| `City` | `City` | `nvarchar(50)` | NULL | - | City. |
| `Country` | `Country` | `nvarchar(50)` | NULL | - | Country. |
| `DeliverTo` | `DeliverTo` | `nvarchar(100)` | NULL | - | Deliver to. |
| `Fax` | `Fax` | `nvarchar(50)` | NULL | - | Fax. |
| `PostalCode` | `PostalCode` | `nvarchar(20)` | NULL | - | Postal code. |
| `State` | `State` | `nvarchar(50)` | NULL | - | State. |
| `Tel` | `Tel` | `nvarchar(50)` | NULL | - | Telephone number. |

### SaCustContact
- **SQL Table:** `dbo.SaCustContact` | **Entity:** `ErpWeb.Model.Entities.CustomerProfile.SaCustContact` | **Role:** Master Extension
- **Primary Key:** `CompanyCode`, `CustCode`, `Line`
- **Foreign Keys:** `(CompanyCode, CustCode)` -> `SaCust(CompanyCode, CustCode)`
- **Usage:** Additional contact persons (name, designation, phone, email) linked to a customer (`SaCust`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaCust.CompanyCode`) |
| `CustCode` | `CustCode` | `nvarchar(30)` | NOT NULL | PK, FK | Customer account code (`SaCust.CustCode`). (FK -> `SaCust.CustCode`) |
| `Line` | `Line` | `int` | NOT NULL | PK, Def=`0` | Line. |
| `ContactEmail` | `ContactEmail` | `nvarchar(100)` | NULL | - | Contact email. |
| `ContactFax` | `ContactFax` | `nvarchar(50)` | NULL | - | Contact fax. |
| `ContactPerson` | `ContactPerson` | `nvarchar(100)` | NULL | - | Contact person. |
| `ContactTelp` | `ContactTelp` | `nvarchar(50)` | NULL | - | Contact telephone number. |
| `Department` | `Department` | `nvarchar(50)` | NULL | - | Department. |
| `Title` | `Title` | `nvarchar(50)` | NULL | - | Title. |

### SaCustGroup
- **SQL Table:** `dbo.SaCustGroup` | **Entity:** `ErpWeb.Model.Entities.CustomerProfile.SaCustGroup` | **Role:** Master
- **Primary Key:** `CompanyCode`, `CustGroupCode`
- **Foreign Keys:** None
- **Usage:** Customer group classification master (`CustGroup`) with optional default price list linkage.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `CustGroupCode` | `CustGroupCode` | `nvarchar(40)` | NOT NULL | PK | Customer group code. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CustGroupDesc` | `CustGroupDesc` | `nvarchar(200)` | NULL | - | Customer group description. |
| `CustPriceCode` | `CustPriceCode` | `nvarchar(20)` | NULL | - | Phase 5: the default price list for this group. Consulted ONLY as a fallback â€” when `SaCust.CustPriceCode` is set the customer's own assignment always wins. Blank means "no group default", and the price walk continues to the item's selling price. Width matches `SaCust.CustPriceCode` (20). |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### SaCustType
- **SQL Table:** `dbo.SaCustType` | **Entity:** `ErpWeb.Model.Entities.CustomerProfile.SaCustType` | **Role:** Master
- **Primary Key:** `CompanyCode`, `CustTypeCode`
- **Foreign Keys:** None
- **Usage:** Customer type classification master (`CustType`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `CustTypeCode` | `CustTypeCode` | `nvarchar(40)` | NOT NULL | PK | Customer type code. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CustTypeDesc` | `CustTypeDesc` | `nvarchar(200)` | NULL | - | Customer type description. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### SaDisCust
- **SQL Table:** `dbo.SaDisCust` | **Entity:** `ErpWeb.Model.Entities.CustomerProfile.SaDisCust` | **Role:** Master Extension
- **Primary Key:** `CompanyCode`, `GroupName`, `PayCode`, `CustCode`
- **Foreign Keys:** `(CompanyCode, GroupName, PayCode)` -> `SaDisGroup(CompanyCode, GroupName, PayCode)`
- **Usage:** Bridge assigning customers (`CustCode`) to discount groups (`SaDisGroup`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaDisGroup.CompanyCode`) |
| `GroupName` | `GroupName` | `nvarchar(40)` | NOT NULL | PK, FK | Group name. (FK -> `SaDisGroup.GroupName`) |
| `PayCode` | `PayCode` | `nvarchar(40)` | NOT NULL | PK, FK | Payment term code (`SaPaymentTerm.PayCode`). (FK -> `SaDisGroup.PayCode`) |
| `CustCode` | `CustCode` | `nvarchar(30)` | NOT NULL | PK | Customer account code (`SaCust.CustCode`). |
| `CustName` | `CustName` | `nvarchar(200)` | NOT NULL | - | Customer name snapshot. |

### SaDisGroup
- **SQL Table:** `dbo.SaDisGroup` | **Entity:** `ErpWeb.Model.Entities.CustomerProfile.SaDisGroup` | **Role:** Master
- **Primary Key:** `CompanyCode`, `GroupName`, `PayCode`
- **Foreign Keys:** None
- **Usage:** Customer discount group master (`DisGroup`) defining tiered discount percentages.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `GroupName` | `GroupName` | `nvarchar(40)` | NOT NULL | PK | Group name. |
| `PayCode` | `PayCode` | `nvarchar(40)` | NOT NULL | PK | Payment term code (`SaPaymentTerm.PayCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Discount` | `Discount` | `float` | NULL | - | Discount. |
| `Discount2` | `Discount2` | `float` | NULL | - | Discount 2. |
| `Discount3` | `Discount3` | `float` | NULL | - | Discount 3. |
| `DiscountType` | `DiscountType` | `nvarchar(20)` | NULL | - | Discount type. |
| `GroupLevel` | `GroupLevel` | `smallint` | NULL | - | Group level. |
| `GroupStatus` | `GroupStatus` | `nvarchar(20)` | NULL | - | Group status. |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |

### EInvDocSubmission
- **SQL Table:** `dbo.EInvDocSubmission` | **Entity:** `ErpWeb.Model.Entities.Sales.EInvDocSubmission` | **Role:** e-Invoice Registry
- **Primary Key:** `ID`
- **Foreign Keys:** None
- **Usage:** Submission registry (`dbo.EInvDocSubmission`) storing one row per LHDN MyInvois accepted document (Sales INV/CN/DN and Self-Billed Purchase INV/CN/DN) with `submissionUUID`, `documentUUID`, `longId`, status, and timestamps.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | â”€â”€ Identity â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ Live: int IDENTITY(1,1). Phase 0 found the legacy table was a HEAP with no primary key, so scripts/alter-einvdocsubmission-einvoice.sql adds PK_EInvDocSubmission. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | â”€â”€ Additive columns (the only five ErpWeb adds) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ Branch the submission was made from. Branch is a stamp, never part of the key. |
| `buyerName` | `BuyerName` | `nvarchar(250)` | NULL | - | Buyer name. |
| `buyerTIN` | `BuyerTin` | `nvarchar(20)` | NULL | - | Buyer tax identification number. |
| `cancelDateTime` | `CancelDateTime` | `datetime` | NULL | - | Cancel date time. |
| `companyID` | `CompanyId` | `nvarchar(20)` | NULL | - | â”€â”€ ERP document identity (the tenant key is CompanyId) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ Company code â€” the **tenant key** (plan D-2). There is no separate TenantId in this system: tenancy is the 5-character company code against one shared database, so the unique key below already contains the tenant. Nullable to match the live column, but ErpWeb always supplies it. |
| `createdByUserId` | `CreatedByUserId` | `nvarchar(70)` | NULL | - | User ID that created the record. |
| `CreatedOn` | `CreatedOn` | `datetime2` | NULL | - | First ErpWeb history-row creation (UTC). Distinct from the e-Invoice's own issue date. |
| `dateTimeIssued` | `DateTimeIssued` | `datetime` | NULL | - | â”€â”€ Dates. Live type is `datetime` (NOT datetime2) â€” keep it. â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ e-Invoice business/document issue timestamp. Written provisionally from the submission instant (UTC) and superseded by the MyInvois value when a refresh/recover returns one. |
| `dateTimeReceived` | `DateTimeReceived` | `datetime` | NULL | - | Date time received. |
| `dateTimeValidated` | `DateTimeValidated` | `datetime` | NULL | - | Date time validated. |
| `direction` | `Direction` | `nvarchar(10)` | NULL | - | MyInvois document direction (e.g. outbound/inbound). Not written by ErpWeb. |
| `document` | `Document` | `text` | NULL | - | Raw signed payload. **Never written** (plan D-14): the table exists for submission history, and storing signed documents in it would contradict the `SaEInvoiceLog` security contract. Live type is the deprecated `text` LOB, so the store type is declared explicitly rather than relying on the `nvarchar` default. |
| `DocumentCount` | `DocumentCount` | `int` | NULL | - | Documents in the submission. On submit this is the ERP batch size; on recover the API value wins. |
| `documentCurrency` | `DocumentCurrency` | `nvarchar(10)` | NULL | - | Document currency. |
| `documentID` | `DocumentId` | `int` | NULL | - | Legacy surrogate document id. Mapped but **never written** (plan D-15) â€” no identity key exists on `SaInvoice`/`SaCdn`. |
| `documentNo` | `DocumentNo` | `nvarchar(30)` | NULL | - | ERP document number: `SaInvoice.InvNo`, or the CN/DN number. |
| `documentStatusReason` | `DocumentStatusReason` | `nvarchar(250)` | NULL | - | Document status reason. |
| `documentType` | `DocumentType` | `nvarchar(3)` | NULL | - | `EInvoiceDocumentTypes`: `INV` / `CN` / `DN`. The legacy writer hard-coded `"POS"`, which this table no longer receives. Live width is only `nvarchar(3)`, which fits all six families (INV/CN/DN and the SBI/SBC/SBD self-billed tokens). |
| `intermediaryName` | `IntermediaryName` | `nvarchar(250)` | NULL | - | Intermediary name. |
| `intermediaryROB` | `IntermediaryRob` | `nvarchar(30)` | NULL | - | Intermediary rob. |
| `intermediaryTIN` | `IntermediaryTin` | `nvarchar(20)` | NULL | - | Intermediary tax identification number. |
| `internalId` | `InternalId` | `nvarchar(30)` | NULL | - | Supplier-side document code number returned by MyInvois for this document. |
| `issuerID` | `IssuerId` | `nvarchar(50)` | NULL | - | Issuer id. |
| `issuerIDType` | `IssuerIdType` | `nvarchar(20)` | NULL | - | Issuer id type. |
| `issuerName` | `IssuerName` | `nvarchar(250)` | NULL | - | Issuer name. |
| `issuerTin` | `IssuerTin` | `nvarchar(20)` | NULL | - | â”€â”€ Parties â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ |
| `LastSyncedOn` | `LastSyncedOn` | `datetime2` | NULL | - | Last successful synchronisation from MyInvois (UTC). |
| `longId` | `LongId` | `nvarchar(100)` | NULL | - | Long id. |
| `netAmount` | `NetAmount` | `decimal(18,2)` | NULL | - | Line net amount after discount and excluding tax. |
| `OverallStatus` | `OverallStatus` | `nvarchar(20)` | NULL | - | **Submission-level** MyInvois `overallStatus` (observed: submitted / inprogress / valid / invalid / cancelled), normalised UPPERCASE and stored verbatim. This is the API's own vocabulary, so it is deliberately **not** constrained to `EInvoiceStatuses.All` â€” it is diagnostic and no state machine may act on it. Distinct from `Status`, which is the document-level status. |
| `receiverId` | `ReceiverId` | `nvarchar(30)` | NULL | - | Receiver id. |
| `receiverIDType` | `ReceiverIdType` | `nvarchar(50)` | NULL | - | Receiver id type. |
| `receiverName` | `ReceiverName` | `nvarchar(250)` | NULL | - | Receiver name. |
| `receiverTIN` | `ReceiverTin` | `nvarchar(20)` | NULL | - | Receiver tax identification number. |
| `rejectRequestDateTime` | `RejectRequestDateTime` | `datetime` | NULL | - | Reject request date time. |
| `status` | `Status` | `nvarchar(20)` | NOT NULL | - | â”€â”€ Status â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ Document-level status. **NOT NULL with no database default** â€” every insert must set it. ErpWeb writes the `EInvoiceStatuses` constants (UPPERCASE); legacy rows hold Title-case literals such as `"Submitted"`. Read through `EInvoiceStatuses.Normalize`, which is case-insensitive. `REJECTED` never appears here (plan R3 / Model A). |
| `submissionChannel` | `SubmissionChannel` | `nvarchar(20)` | NULL | - | Submission channel. |
| `submissionUUID` | `SubmissionUuid` | `nvarchar(50)` | NULL | - | MyInvois submission UID. Shared by every document accepted in one submission. |
| `supplierName` | `SupplierName` | `nvarchar(250)` | NULL | - | Supplier name snapshot. |
| `supplierTIN` | `SupplierTin` | `nvarchar(20)` | NULL | - | â”€â”€ Payload capture columns present in the LIVE table â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ Phase 0 found these 17 columns in the database although the legacy entity in ErpWeb.EInvoiceLib never mapped them. They are mapped here so the mirror is complete and the columns are visible to the model; ErpWeb does not populate them (they stay NULL), exactly like `document`. Populating them is a separate decision, not a silent side effect of this feature. |
| `total` | `Total` | `decimal(18,2)` | NULL | - | Total. |
| `totalDiscount` | `TotalDiscount` | `decimal(18,2)` | NULL | - | Total discount. |
| `totalSales` | `TotalSales` | `decimal(18,2)` | NULL | - | â”€â”€ Totals. Live type is decimal(18,2). â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ |
| `typeName` | `TypeName` | `nvarchar(20)` | NULL | - | Type name. |
| `typeVersionName` | `TypeVersionName` | `nvarchar(20)` | NULL | - | Type version name. |
| `uuid` | `Uuid` | `nvarchar(50)` | NULL | - | â”€â”€ MyInvois document identity â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ MyInvois document UUID (per document â€” differs between documents of one batch). |

### IvAreaCode
- **SQL Table:** `dbo.IvAreaCode` | **Entity:** `ErpWeb.Model.Entities.Sales.IvAreaCode` | **Role:** Master
- **Primary Key:** `CompanyCode`, `AreaCode`
- **Foreign Keys:** None
- **Usage:** Geographic area/region code master used by Customer and Supplier profiles.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `AreaCode` | `AreaCode` | `nvarchar(40)` | NOT NULL | PK | Area code. |
| `AreaDesc` | `AreaDesc` | `nvarchar(200)` | NULL | - | Area description. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `latitude` | `Latitude` | `nvarchar(50)` | NULL | - | Latitude. |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `longitude` | `Longitude` | `nvarchar(50)` | NULL | - | Longitude. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |

### IvCustPrice
- **SQL Table:** `dbo.IvCustPrice` | **Entity:** `ErpWeb.Model.Entities.Sales.IvCustPrice` | **Role:** Master
- **Primary Key:** `Id`
- **Foreign Keys:** `(CompanyCode, CustPriceCode)` -> `IvCustPriceGroup(CompanyCode, CustPriceCode)`
- **Usage:** Item-by-UOM unit prices inside an `IvCustPriceGroup` price list (no automatic UOM conversion).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (Phase 3). The natural key CANNOT be the primary key: two quantity bands legitimately start on the SAME `ValidFrom` (a MinQty 1 tier and a MinQty 10 tier both effective 2026-09-01), so the natural key is enforced by a separate unique index instead. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `IvCustPriceGroup.CompanyCode`) |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrencyCode` | `CurrencyCode` | `nvarchar(5)` | NULL | - | Currency of this line; blank/NULL = the company base currency. |
| `CustPriceCode` | `CustPriceCode` | `nvarchar(20)` | NOT NULL | FK | Customer unit price code. (FK -> `IvCustPriceGroup.CustPriceCode`) |
| `CustPriceDesc` | `CustPriceDesc` | `nvarchar(50)` | NULL | - | Denormalised from the header, as in the legacy table. |
| `ICode` | `ICode` | `nvarchar(20)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `MaxQty` | `MaxQty` | `decimal(18,4)` | NULL | - | Quantity band ceiling, inclusive. NULL = unlimited. Deliberately NOT part of the key. |
| `MinQty` | `MinQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity band floor, inclusive. 0 = any quantity. NOT NULL for the same reason as `ValidFrom`. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `SellPackSize` | `SellPackSize` | `decimal(18,4)` | NULL | - | Advisory pack size; never used in pricing arithmetic. |
| `SellingPrice` | `SellingPrice` | `decimal(18,4)` | NULL | - | Tax-EXCLUSIVE commercial price (decimal(18,4)). |
| `UOM` | `UOM` | `nvarchar(5)` | NOT NULL | - | Unit of Measure (`MsUOM.UOM`). |
| `ValidFrom` | `ValidFrom` | `date` | NOT NULL | Def=`1/1/1900 12:00:00 AM` | The date this line becomes effective, compared on the DATE PART. The sentinel `AlwaysValidFrom` means "always". NOT NULL so the natural unique index can contain it: SQL Server treats NULLs as equal in a unique index, which would allow only ONE undated row per key. |
| `ValidTo` | `ValidTo` | `date` | NULL | - | Last effective date, inclusive. NULL = open-ended. Deliberately NOT part of the key. |

### IvCustPriceGroup
- **SQL Table:** `dbo.IvCustPriceGroup` | **Entity:** `ErpWeb.Model.Entities.Sales.IvCustPriceGroup` | **Role:** Master
- **Primary Key:** `CompanyCode`, `CustPriceCode`
- **Foreign Keys:** None
- **Usage:** Customer price list / price-group header referenced by `SaCust.CustPriceCode`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `CustPriceCode` | `CustPriceCode` | `nvarchar(20)` | NOT NULL | PK | Customer unit price code. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CustPriceDesc` | `CustPriceDesc` | `nvarchar(50)` | NULL | - | Customer unit price description. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Retired lists stay out of assignment lists; existing assignments are tolerated. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### IvMSCode
- **SQL Table:** `dbo.IvMSCode` | **Entity:** `ErpWeb.Model.Entities.Sales.IvMsCode` | **Role:** Master
- **Primary Key:** `ID`
- **Foreign Keys:** None
- **Usage:** Shared master code table keyed by `CodeType` (`STATE`, `TAX`, `PAYCODE`, `INDUSTRY`, `CHANNEL`, `SOURCE`) with optional lat/long coordinates.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `Code` | `Code` | `nvarchar(50)` | NOT NULL | - | Code. |
| `CodeType` | `CodeType` | `nvarchar(20)` | NOT NULL | - | Code type. |
| `Latitude` | `Latitude` | `decimal(9,6)` | NULL | - | Latitude. |
| `Longitude` | `Longitude` | `decimal(9,6)` | NULL | - | Longitude. |
| `Name` | `Name` | `nvarchar(100)` | NULL | - | Name. |

### SaCDN
- **SQL Table:** `dbo.SaCDN` | **Entity:** `ErpWeb.Model.Entities.Sales.SaCdn` | **Role:** Transaction Header
- **Primary Key:** `CompanyCode`, `BranchCode`, `DocNo`
- **Foreign Keys:** None
- **Usage:** Sales Credit Note / Debit Note header (`CdnNo`, `Type = CN/DN`). Handles financial adjustments, physical customer stock returns (`CR` batch in `IvTrxBatch`), and e-Invoice submission status.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | PK | Transaction document number. |
| `City` | `City` | `nvarchar(50)` | NULL | - | City. |
| `CostingRevision` | `CostingRevision` | `int` | NOT NULL | Def=`0` | Append-only financial costing revision for post/rollback/repost identity. |
| `Country` | `Country` | `nvarchar(50)` | NULL | - | Country. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrRate` | `CurrRate` | `decimal(18,6)` | NOT NULL | Def=`0` | Exchange rate to company base currency. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `CustCode` | `CustCode` | `nvarchar(60)` | NOT NULL | - | Customer account code (`SaCust.CustCode`). |
| `CustName` | `CustName` | `nvarchar(200)` | NULL | - | Customer name snapshot. |
| `DeleteReason` | `DeleteReason` | `nvarchar(250)` | NULL | - | Mandatory reason recorded when archiving/soft-deleting the record. |
| `DeletedAtUtc` | `DeletedAtUtc` | `datetime2` | NULL | - | Soft-delete archive UTC timestamp (`NULL` = active operational record). |
| `DeletedBy` | `DeletedBy` | `nvarchar(20)` | NULL | - | User ID that performed the soft-delete archive. |
| `Dept` | `Dept` | `nvarchar(20)` | NULL | - | Department code (`MsDept.DeptCode`). |
| `DONo` | `DoNo` | `nvarchar(30)` | NULL | - | Genuine-looking but never validated (R10.4): the write path persists this field without checking that the DO exists or belongs to the same customer. Do not rely on it. |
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
| `IRBMError` | `IrbmError` | `nvarchar(500)` | NULL | - | Latest LHDN MyInvois validation/submission error summary. |
| `IRBMORIUUID` | `IrbmOriUuid` | `nvarchar(50)` | NULL | - | LHDN IRBM MyInvois ori uuid. |
| `IRBMOutcome` | `IrbmOutcome` | `nvarchar(30)` | NULL | - | When `IrbmStatus` is FAILED: `ConfirmedFailure` or `Unknown`. |
| `IRBMSentOn` | `IrbmSentOn` | `datetime2` | NULL | - | Date/time of lhdn irbm myinvois sent on. |
| `IRBMStatus` | `IrbmStatus` | `nvarchar(50)` | NULL | - | Current LHDN MyInvois validation status (`VALID`, `INVALID`, `SUBMITTED`, `CANCELLED`, etc.). |
| `IRBMSubmitID` | `IrbmSubmitId` | `nvarchar(50)` | NULL | - | LHDN IRBM MyInvois submit id. |
| `IRBMUUID` | `IrbmUuid` | `nvarchar(50)` | NULL | - | Unique LHDN MyInvois document UUID. |
| `IRBMValidOn` | `IrbmValidOn` | `datetime2` | NULL | - | Date/time of lhdn irbm myinvois valid on. |
| `IRNMCancelOn` | `IrnmCancelOn` | `datetime2` | NULL | - | Date/time of irnm cancel on. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PayCode` | `PayCode` | `nvarchar(20)` | NULL | - | Payment term code (`SaPaymentTerm.PayCode`). |
| `PostalCode` | `PostalCode` | `nvarchar(20)` | NULL | - | Postal code. |
| `PostedBy` | `PostedBy` | `nvarchar(20)` | NULL | - | User ID that posted the transaction. |
| `PostedDate` | `PostedDate` | `datetime2` | NULL | - | Timestamp when the transaction batch/document was posted. |
| `Prefix` | `Prefix` | `nvarchar(20)` | NULL | - | Prefix. |
| `ProjID` | `ProjId` | `nvarchar(20)` | NULL | - | Project code (`MsProject.ProjCode`). |
| `RefNo` | `RefNo` | `nvarchar(50)` | NULL | - | External or cross-document reference number. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `ReturnStock` | `ReturnStock` | `bit` | NOT NULL | Def=`False` | Return stock. |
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

### SaCDNDetail
- **SQL Table:** `dbo.SaCDNDetail` | **Entity:** `ErpWeb.Model.Entities.Sales.SaCdnDetail` | **Role:** Transaction Line
- **Primary Key:** `CompanyCode`, `BranchCode`, `DocNo`, `Line`
- **Foreign Keys:** `(CompanyCode, BranchCode, DocNo)` -> `SaCDN(CompanyCode, BranchCode, DocNo)`
- **Usage:** Sales Credit/Debit Note lines (`SaCdn`), linking to originating invoice/line (`SourceInvNo`, `SourceInvLineNo`), return stock qty/location/lot, and tax.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaCDN.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `SaCDN.BranchCode`) |
| `DocNo` | `DocNo` | `nvarchar(30)` | NOT NULL | PK, FK | Transaction document number. (FK -> `SaCDN.DocNo`) |
| `Line` | `Line` | `smallint` | NOT NULL | PK, Def=`0` | Line. |
| `Amount` | `Amount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line gross amount before line discount/tax. |
| `Classification` | `Classification` | `nvarchar(50)` | NULL | - | LHDN MyInvois product/service classification code (`IvClassification.Code`). |
| `CostPrice` | `CostPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Cost unit price. |
| `CustICode` | `CustICode` | `nvarchar(30)` | NULL | - | Customer i code. |
| `CustPO` | `CustPo` | `nvarchar(50)` | NULL | - | Customer purchase order. |
| `Discount` | `Discount` | `decimal(18,6)` | NOT NULL | Def=`0` | Discount. |
| `ExpiryDate` | `ExpiryDate` | `date` | NULL | - | Expiry date. |
| `FrWarehouse` | `FrWarehouse` | `nvarchar(20)` | NULL | - | Fr warehouse. |
| `ICode` | `ICode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `IDiscountType` | `IDiscountType` | `nvarchar(20)` | NULL | - | I discount type. |
| `IDiscountType1` | `IDiscountType1` | `nvarchar(20)` | NULL | - | I discount type 1. |
| `IStatus` | `IStatus` | `nvarchar(20)` | NULL | - | Inventory stock condition status (`IvStatus.IStatus`, e.g., `ACTIVE`, `DAMAGED`, `QCHOLD`). |
| `IsInclusive` | `IsInclusive` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive. |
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
| `OriginalUnitPrice` | `OriginalUnitPrice` | `decimal(18,4)` | NULL | - | Phase 4: the price the ENGINE resolved; NULL unless an operator overrode it. |
| `OverrideReason` | `OverrideReason` | `nvarchar(100)` | NULL | - | Phase 4: why the resolved price was changed. Required by the service when an override exists. |
| `PricingRef` | `PricingRef` | `nvarchar(60)` | NULL | - | Readable reference behind `PricingSource` (`PL1`, `MOQ=100`, `QTY 10-99`). |
| `PricingSource` | `PricingSource` | `nvarchar(40)` | NULL | - | WHICH price source produced `UnitPrice`; the persisted token, e.g. `CUSTOMER_ITEM`. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SellingUOM` | `SellingUom` | `nvarchar(10)` | NULL | - | Default selling Unit of Measure (`MsUOM.UOM`). |
| `SourceInvLine` | `SourceInvLine` | `smallint` | NULL | - | Source invoice line. |
| `StdCustPSize` | `StdCustPsize` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard customer psize. |
| `StdQty` | `StdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard quantity. |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `StockControl` | `StockControl` | `bit` | NOT NULL | Def=`False` | Stock control. |
| `TaxAmt` | `TaxAmt` | `decimal(18,2)` | NOT NULL | Def=`0` | Line/header tax amount. |
| `TaxGroup` | `TaxGroup` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Unit selling or purchase price. |
| `WtQty` | `WtQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Weight quantity. |
| `WtUOM` | `WtUom` | `nvarchar(10)` | NULL | - | Weight unit of measure. |

### SaComment
- **SQL Table:** `dbo.SaComment` | **Entity:** `ErpWeb.Model.Entities.Sales.SaComment` | **Role:** Master
- **Primary Key:** `CompanyCode`, `CommID`
- **Foreign Keys:** None
- **Usage:** Reusable canned comment master for Sales documents.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `CommID` | `CommID` | `nvarchar(20)` | NOT NULL | PK | Comm id. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `Comment` | `Comment` | `nvarchar(1000)` | NULL | - | Comment. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### SaCountry
- **SQL Table:** `dbo.SaCountry` | **Entity:** `ErpWeb.Model.Entities.Sales.SaCountry` | **Role:** Master
- **Primary Key:** `CountryCode`
- **Foreign Keys:** None
- **Usage:** Country code master (ISO codes / LHDN country codes).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CountryCode` | `CountryCode` | `nvarchar(20)` | NOT NULL | PK | Country code. |
| `CountryName` | `CountryName` | `nvarchar(100)` | NULL | - | Country name. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Latitude` | `Latitude` | `decimal(9,6)` | NULL | - | Latitude. |
| `Longitude` | `Longitude` | `decimal(9,6)` | NULL | - | Longitude. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |

### SaCurrRate
- **SQL Table:** `dbo.SaCurrRate` | **Entity:** `ErpWeb.Model.Entities.Sales.SaCurrRate` | **Role:** Master
- **Primary Key:** `SDate`, `EDate`, `CurrCode`
- **Foreign Keys:** None
- **Usage:** Effective-dated currency exchange rate table (`CurCode`, `EffDate`, `Rate`) used across Sales, Purchase, and Inventory GRN valuation.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `SDate` | `StartDate` | `datetime2` | NOT NULL | PK, Def=`1/1/0001 12:00:00 AM` | Start date. |
| `EDate` | `EndDate` | `datetime2` | NOT NULL | PK, Def=`1/1/0001 12:00:00 AM` | End date. |
| `CurrCode` | `CurrCode` | `nvarchar(20)` | NOT NULL | PK | Currency code. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `HomeCurPerUnit` | `HomeCurPerUnit` | `float` | NOT NULL | Def=`0` | Home currency per unit. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `Status` | `Status` | `bit` | NOT NULL | Def=`True` | Current workflow or lifecycle status code. |

### SaCurrency
- **SQL Table:** `dbo.SaCurrency` | **Entity:** `ErpWeb.Model.Entities.Sales.SaCurrency` | **Role:** Master
- **Primary Key:** `CompanyCode`, `CurrCode`
- **Foreign Keys:** None
- **Usage:** Currency code master (`CurCode`, symbol, description).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `CurrCode` | `CurrCode` | `nvarchar(20)` | NOT NULL | PK | Currency code. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrDesc` | `CurrDesc` | `nvarchar(100)` | NULL | - | Currency description. |
| `Active` | `IsActive` | `bit` | NULL | - | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |

### SaCustSubGroup
- **SQL Table:** `dbo.SaCustSubGroup` | **Entity:** `ErpWeb.Model.Entities.Sales.SaCustSubGroup` | **Role:** Master
- **Primary Key:** `CompanyCode`, `CustSubGroupCode`
- **Foreign Keys:** None
- **Usage:** Customer sub-group reference master.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `CustSubGroupCode` | `CustSubGroupCode` | `nvarchar(20)` | NOT NULL | PK | Customer sub group code. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CustSubGroupDesc` | `CustSubGroupDesc` | `nvarchar(100)` | NULL | - | Customer sub group description. |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### SaDO
- **SQL Table:** `dbo.SaDO` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDo` | **Role:** Transaction Header
- **Primary Key:** `CompanyCode`, `BranchCode`, `DONo`
- **Foreign Keys:** None
- **Usage:** Delivery Order header (`DoNo`, `CustRel`). Drives physical stock-out (`SP` batch in `IvTrxBatch`) and serves as the authoritative COGS valuation source (`SA_DO`) when invoices link to DOs.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `DONo` | `DoNo` | `nvarchar(30)` | NOT NULL | PK | Delivery Order document number (`SaDO.DoNo`). |
| `BillingStatus` | `BillingStatus` | `nvarchar(10)` | NOT NULL | - | Billing status. |
| `ContactPerson` | `ContactPerson` | `nvarchar(100)` | NULL | - | Contact person. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrRate` | `CurrRate` | `decimal(18,6)` | NOT NULL | Def=`0` | Exchange rate to company base currency. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `CustCode` | `CustCode` | `nvarchar(60)` | NOT NULL | - | Customer account code (`SaCust.CustCode`). |
| `CustDiscount` | `CustDiscount` | `decimal(18,6)` | NOT NULL | Def=`0` | Customer discount. |
| `CustName` | `CustName` | `nvarchar(200)` | NULL | - | Customer name snapshot. |
| `DeleteReason` | `DeleteReason` | `nvarchar(250)` | NULL | - | Mandatory reason recorded when archiving/soft-deleting the record. |
| `DeletedAtUtc` | `DeletedAtUtc` | `datetime2` | NULL | - | Soft-delete archive UTC timestamp (`NULL` = active operational record). |
| `DeletedBy` | `DeletedBy` | `nvarchar(20)` | NULL | - | User ID that performed the soft-delete archive. |
| `Departure` | `Departure` | `nvarchar(100)` | NULL | - | Departure. |
| `Destination` | `Destination` | `nvarchar(100)` | NULL | - | Destination. |
| `DODate` | `DoDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Delivery order date. |
| `DriverName` | `DriverName` | `nvarchar(100)` | NULL | - | Driver name. |
| `DriverPlate` | `DriverPlate` | `nvarchar(50)` | NULL | - | Driver plate. |
| `GrossAmnt` | `GrossAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Document gross subtotal before header discount/tax. |
| `InvAddress1` | `InvAddress1` | `nvarchar(100)` | NULL | - | Invoice address 1. |
| `InvAddress2` | `InvAddress2` | `nvarchar(100)` | NULL | - | Invoice address 2. |
| `InvAddress3` | `InvAddress3` | `nvarchar(100)` | NULL | - | Invoice address 3. |
| `InvAddress4` | `InvAddress4` | `nvarchar(100)` | NULL | - | Invoice address 4. |
| `InvCity` | `InvCity` | `nvarchar(50)` | NULL | - | Invoice/bill-to city snapshot. |
| `InvCountry` | `InvCountry` | `nvarchar(50)` | NULL | - | Invoice/bill-to country snapshot. |
| `InvFax` | `InvFax` | `nvarchar(50)` | NULL | - | Invoice/bill-to fax snapshot. |
| `InvName` | `InvName` | `nvarchar(100)` | NULL | - | Invoice/bill-to name snapshot. |
| `InvPostalCode` | `InvPostalCode` | `nvarchar(20)` | NULL | - | Invoice/bill-to postal code snapshot. |
| `InvState` | `InvState` | `nvarchar(50)` | NULL | - | Invoice/bill-to state snapshot. |
| `InvTel` | `InvTel` | `nvarchar(50)` | NULL | - | Invoice/bill-to tel snapshot. |
| `IsPack` | `IsPack` | `bit` | NULL | - | Flag indicating whether pack. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PayCode` | `PayCode` | `nvarchar(20)` | NULL | - | Payment term code (`SaPaymentTerm.PayCode`). |
| `PostedBy` | `PostedBy` | `nvarchar(20)` | NULL | - | User ID that posted the transaction. |
| `PostedDate` | `PostedDate` | `datetime2` | NULL | - | Timestamp when the transaction batch/document was posted. |
| `Prefix` | `Prefix` | `nvarchar(20)` | NULL | - | Prefix. |
| `PrintCounter` | `PrintCounter` | `int` | NULL | - | Print counter. |
| `ProjID` | `ProjId` | `nvarchar(20)` | NULL | - | Project code (`MsProject.ProjCode`). |
| `RecordTime` | `RecordTime` | `datetime2` | NULL | - | Record time. |
| `Ref1` | `Ref1` | `nvarchar(50)` | NULL | - | User-defined reference field 1. |
| `Ref2` | `Ref2` | `nvarchar(50)` | NULL | - | User-defined reference field 2. |
| `Ref3` | `Ref3` | `nvarchar(50)` | NULL | - | User-defined reference field 3. |
| `Ref4` | `Ref4` | `nvarchar(50)` | NULL | - | User-defined reference field 4. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RollbackBy` | `RollbackBy` | `nvarchar(20)` | NULL | - | User ID that rolled back the transaction. |
| `RollbackDate` | `RollbackDate` | `datetime2` | NULL | - | Timestamp when the transaction batch was rolled back. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SalesRep` | `SalesRep` | `nvarchar(20)` | NULL | - | Sales representative code (`SaSalesRep.SRepCode`). |
| `ShipAddress1` | `ShipAddress1` | `nvarchar(100)` | NULL | - | Shipping/delivery address 1. |
| `ShipAddress2` | `ShipAddress2` | `nvarchar(100)` | NULL | - | Shipping/delivery address 2. |
| `ShipAddress3` | `ShipAddress3` | `nvarchar(100)` | NULL | - | Shipping/delivery address 3. |
| `ShipAddress4` | `ShipAddress4` | `nvarchar(100)` | NULL | - | Shipping/delivery address 4. |
| `ShipCity` | `ShipCity` | `nvarchar(50)` | NULL | - | Ship-to city snapshot. |
| `ShipCountry` | `ShipCountry` | `nvarchar(50)` | NULL | - | Ship-to country snapshot. |
| `ShipFax` | `ShipFax` | `nvarchar(50)` | NULL | - | Ship-to fax snapshot. |
| `ShipName` | `ShipName` | `nvarchar(100)` | NULL | - | Ship-to name snapshot. |
| `ShipOutDate` | `ShipOutDate` | `datetime2` | NULL | - | Shipping/delivery out date. |
| `ShipOutRemark` | `ShipOutRemark` | `nvarchar(500)` | NULL | - | Shipping/delivery out remark. |
| `ShipPostalCode` | `ShipPostalCode` | `nvarchar(20)` | NULL | - | Ship-to postal code snapshot. |
| `ShipState` | `ShipState` | `nvarchar(50)` | NULL | - | Ship-to state snapshot. |
| `ShipTel` | `ShipTel` | `nvarchar(50)` | NULL | - | Ship-to tel snapshot. |
| `ShipVia` | `ShipVia` | `nvarchar(50)` | NULL | - | Shipping/delivery via. |
| `ShipWarehouse` | `ShipWarehouse` | `nvarchar(20)` | NULL | - | Shipping/delivery warehouse. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `Taxes` | `Taxes` | `decimal(18,2)` | NOT NULL | Def=`0` | Total tax amount on document. |
| `TotAmnt` | `TotAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Document grand total amount including taxes. |
| `Vessel` | `Vessel` | `nvarchar(100)` | NULL | - | Vessel. |

### SaDODetail
- **SQL Table:** `dbo.SaDODetail` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDoDetail` | **Role:** Transaction Line
- **Primary Key:** `CompanyCode`, `BranchCode`, `DONo`, `Line`
- **Foreign Keys:** `(DeliveryRequestSourceID)` -> `SaDeliveryRequestSource(UID)`, `(CompanyCode, BranchCode, DONo)` -> `SaDO(CompanyCode, BranchCode, DONo)`
- **Usage:** Delivery Order line items (`SaDo`), recording delivered/shipped qty, SO link (`SoNo`, `SoLineNo`), warehouse/location/lot, pricing, and tax.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaDO.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `SaDO.BranchCode`) |
| `DONo` | `DoNo` | `nvarchar(30)` | NOT NULL | PK, FK | Delivery Order document number (`SaDO.DoNo`). (FK -> `SaDO.DONo`) |
| `Line` | `Line` | `smallint` | NOT NULL | PK, Def=`0` | Line. |
| `Amount` | `Amount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line gross amount before line discount/tax. |
| `Classification` | `Classification` | `nvarchar(50)` | NULL | - | LHDN MyInvois product/service classification code (`IvClassification.Code`). |
| `CustICode` | `CustICode` | `nvarchar(30)` | NULL | - | Customer i code. |
| `CustPO` | `CustPo` | `nvarchar(50)` | NULL | - | Customer purchase order. |
| `CustRel` | `CustRel` | `smallint` | NULL | - | Document revision number (starts at 1, increments on revision; never reused). |
| `DeliveryRequestSourceID` | `DeliveryRequestSourceId` | `bigint` | NULL | FK | Delivery request source id. (FK -> `SaDeliveryRequestSource.UID`) |
| `Dept` | `Dept` | `nvarchar(20)` | NULL | - | Department code (`MsDept.DeptCode`). |
| `Discount` | `Discount` | `decimal(18,6)` | NOT NULL | Def=`0` | Discount. |
| `FrWarehouse` | `FrWarehouse` | `nvarchar(20)` | NULL | - | Fr warehouse. |
| `ICode` | `ICode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `IDiscountType` | `IDiscountType` | `nvarchar(20)` | NULL | - | I discount type. |
| `InvDesc` | `InvDesc` | `nvarchar(200)` | NULL | - | Invoice description. |
| `InvNo` | `InvNo` | `nvarchar(30)` | NULL | - | Invoice document number (`SaInvoice.InvNo` or `POInvoice.InvNo`). |
| `IsInclusive` | `IsInclusive` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive. |
| `ItemDiscAmount` | `ItemDiscAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Item discount amount. |
| `ItemDiscAmount1` | `ItemDiscAmount1` | `decimal(18,2)` | NOT NULL | Def=`0` | Item discount amount 1. |
| `ItemDiscount` | `ItemDiscount` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount. |
| `ItemDiscount2` | `ItemDiscount2` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 2. |
| `ItemDiscount3` | `ItemDiscount3` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 3. |
| `ItemDiscount4` | `ItemDiscount4` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 4. |
| `ItemDiscount5` | `ItemDiscount5` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 5. |
| `ItemDiscount6` | `ItemDiscount6` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 6. |
| `ItemGLCode` | `ItemGlCode` | `nvarchar(20)` | NULL | - | Item general ledger code. |
| `LocalAmount` | `LocalAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Local amount. |
| `NetAmount` | `NetAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line net amount after discount and excluding tax. |
| `OrderType` | `OrderType` | `nvarchar(20)` | NULL | - | Order type. |
| `OriginalUnitPrice` | `OriginalUnitPrice` | `decimal(18,4)` | NULL | - | Phase 4: the price the ENGINE resolved; NULL unless an operator overrode it. |
| `OverrideReason` | `OverrideReason` | `nvarchar(100)` | NULL | - | Phase 4: why the resolved price was changed. Required by the service when an override exists. |
| `PricingRef` | `PricingRef` | `nvarchar(60)` | NULL | - | Readable reference behind `PricingSource` (`PL1`, `MOQ=100`, `QTY 10-99`). |
| `PricingSource` | `PricingSource` | `nvarchar(40)` | NULL | - | WHICH price source produced `UnitPrice`; the persisted token, e.g. `CUSTOMER_ITEM`. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SellingUOM` | `SellingUom` | `nvarchar(10)` | NULL | - | Default selling Unit of Measure (`MsUOM.UOM`). |
| `SoConsumedQty` | `SoConsumedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Sales order consumed quantity. |
| `SOLine` | `SoLine` | `smallint` | NULL | - | Sales order line. |
| `SONo` | `SoNo` | `nvarchar(30)` | NOT NULL | - | Sales Order document number (`SaSO.SoNo`). |
| `StdPSize` | `StdPsize` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard psize. |
| `StdQty` | `StdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard quantity. |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `StockControl` | `StockControl` | `bit` | NOT NULL | Def=`False` | Stock control. |
| `TaxAmt` | `TaxAmt` | `decimal(18,2)` | NOT NULL | Def=`0` | Line/header tax amount. |
| `TaxGroup` | `TaxGroup` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Unit selling or purchase price. |
| `WorkOrderNo` | `WorkOrderNo` | `nvarchar(30)` | NULL | - | Production Work Order document number (`PrWorkOrder.WorkOrderNo`). |
| `WtQty` | `WtQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Weight quantity. |
| `WtUOM` | `WtUom` | `nvarchar(10)` | NULL | - | Weight unit of measure. |

### SaDeliveryAttempt
- **SQL Table:** `dbo.SaDeliveryAttempt` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryAttempt` | **Role:** Logistics Execution
- **Primary Key:** `CompanyCode`, `BranchCode`, `AttemptID`
- **Foreign Keys:** `(CompanyCode, BranchCode, ReasonCode)` -> `SaDeliveryExceptionReason(CompanyCode, BranchCode, ReasonCode)`, `(CompanyCode, BranchCode, TripNo, StopID)` -> `SaDeliveryTripStop(CompanyCode, BranchCode, TripNo, StopID)`
- **Usage:** Records an actual delivery attempt (`AttemptNo`) at a stop, arrival/outcome status, and exception reason.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaDeliveryExceptionReason.CompanyCode`; FK -> `SaDeliveryTripStop.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `SaDeliveryExceptionReason.BranchCode`; FK -> `SaDeliveryTripStop.BranchCode`) |
| `AttemptID` | `AttemptId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | FK/reference to `SaDeliveryAttempt.AttemptId`. |
| `ArrivedAt` | `ArrivedAt` | `datetime2` | NULL | - | Arrived timestamp. |
| `AttemptNo` | `AttemptNo` | `int` | NOT NULL | Def=`0` | Attempt number. |
| `CompletedAt` | `CompletedAt` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Completed timestamp. |
| `Latitude` | `Latitude` | `decimal(9,6)` | NULL | - | Latitude. |
| `Longitude` | `Longitude` | `decimal(9,6)` | NULL | - | Longitude. |
| `ReasonCode` | `ReasonCode` | `nvarchar(30)` | NULL | FK | Reason code. (FK -> `SaDeliveryExceptionReason.ReasonCode`) |
| `ReceivedBy` | `ReceivedBy` | `nvarchar(100)` | NULL | - | Received user ID. |
| `ReceiverContact` | `ReceiverContact` | `nvarchar(50)` | NULL | - | Receiver contact. |
| `RecordedAt` | `RecordedAt` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Recorded timestamp. |
| `RecordedBy` | `RecordedBy` | `nvarchar(20)` | NOT NULL | - | Recorded user ID. |
| `Remark` | `Remark` | `nvarchar(1000)` | NULL | - | Free-text operational/document remarks. |
| `Responsibility` | `Responsibility` | `nvarchar(30)` | NULL | - | Responsibility. |
| `Result` | `Result` | `nvarchar(20)` | NOT NULL | - | Result. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `StartedAt` | `StartedAt` | `datetime2` | NULL | - | Started timestamp. |
| `StopID` | `StopId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SaDeliveryTripStop.StopId`. (FK -> `SaDeliveryTripStop.StopID`) |
| `TripNo` | `TripNo` | `nvarchar(30)` | NOT NULL | FK | FK/reference to delivery trip (`SaDeliveryTrip.TripNo`). (FK -> `SaDeliveryTripStop.TripNo`) |

### SaDeliveryAttemptDo
- **SQL Table:** `dbo.SaDeliveryAttemptDo` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryAttemptDo` | **Role:** Logistics Bridge
- **Primary Key:** `CompanyCode`, `BranchCode`, `AttemptID`, `DONo`
- **Foreign Keys:** `(CompanyCode, BranchCode, AttemptID)` -> `SaDeliveryAttempt(CompanyCode, BranchCode, AttemptID)`, `(CompanyCode, BranchCode, DONo)` -> `SaDO(CompanyCode, BranchCode, DONo)`
- **Usage:** Maps which Delivery Orders (`SaDo`) were covered in a `SaDeliveryAttempt`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaDeliveryAttempt.CompanyCode`; FK -> `SaDO.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `SaDeliveryAttempt.BranchCode`; FK -> `SaDO.BranchCode`) |
| `AttemptID` | `AttemptId` | `bigint` | NOT NULL | PK, FK, Def=`0` | FK/reference to `SaDeliveryAttempt.AttemptId`. (FK -> `SaDeliveryAttempt.AttemptID`) |
| `DONo` | `DoNo` | `nvarchar(30)` | NOT NULL | PK, FK | Delivery Order document number (`SaDO.DoNo`). (FK -> `SaDO.DONo`) |
| `Remark` | `Remark` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `Result` | `Result` | `nvarchar(20)` | NOT NULL | - | Result. |

### SaDeliveryDriver
- **SQL Table:** `dbo.SaDeliveryDriver` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryDriver` | **Role:** Master
- **Primary Key:** `CompanyCode`, `BranchCode`, `DriverId`
- **Foreign Keys:** None
- **Usage:** Delivery driver master for fleet/dispatch trip planning.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `DriverId` | `DriverId` | `nvarchar(30)` | NOT NULL | PK | Driver id. |
| `Active` | `Active` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `DriverName` | `DriverName` | `nvarchar(100)` | NOT NULL | - | Driver name. |
| `DriverType` | `DriverType` | `nvarchar(20)` | NOT NULL | - | Driver type. |
| `EmployeeCode` | `EmployeeCode` | `nvarchar(30)` | NULL | - | Employee code. |
| `MobileNo` | `MobileNo` | `nvarchar(50)` | NULL | - | Mobile number. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `TransporterName` | `TransporterName` | `nvarchar(100)` | NULL | - | Transporter name. |

### SaDeliveryExceptionReason
- **SQL Table:** `dbo.SaDeliveryExceptionReason` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryExceptionReason` | **Role:** Master
- **Primary Key:** `CompanyCode`, `BranchCode`, `ReasonCode`
- **Foreign Keys:** None
- **Usage:** Standardized reason codes for failed/partial delivery attempts (POD exceptions).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `ReasonCode` | `ReasonCode` | `nvarchar(30)` | NOT NULL | PK | Reason code. |
| `Active` | `Active` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `Description` | `Description` | `nvarchar(100)` | NOT NULL | - | Description. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `Responsibility` | `Responsibility` | `nvarchar(30)` | NOT NULL | - | Responsibility. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SortOrder` | `SortOrder` | `int` | NOT NULL | Def=`0` | Sort order. |

### SaDeliveryPodAttachment
- **SQL Table:** `dbo.SaDeliveryPodAttachment` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryPodAttachment` | **Role:** Logistics Evidence
- **Primary Key:** `CompanyCode`, `BranchCode`, `AttachmentID`
- **Foreign Keys:** `(CompanyCode, BranchCode, AttemptID)` -> `SaDeliveryAttempt(CompanyCode, BranchCode, AttemptID)`, `(CompanyCode, BranchCode, DONo)` -> `SaDO(CompanyCode, BranchCode, DONo)`
- **Usage:** Proof-of-Delivery (POD) attachments (photos/signatures/docs) captured on a `SaDeliveryAttempt`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaDeliveryAttempt.CompanyCode`; FK -> `SaDO.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `SaDeliveryAttempt.BranchCode`; FK -> `SaDO.BranchCode`) |
| `AttachmentID` | `AttachmentId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Attachment id. |
| `AttachmentType` | `AttachmentType` | `nvarchar(20)` | NOT NULL | - | Attachment type. |
| `AttemptID` | `AttemptId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SaDeliveryAttempt.AttemptId`. (FK -> `SaDeliveryAttempt.AttemptID`) |
| `ContentType` | `ContentType` | `nvarchar(100)` | NOT NULL | - | Content type. |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NOT NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC/system timestamp when the record was created. |
| `DONo` | `DoNo` | `nvarchar(30)` | NULL | FK | Delivery Order document number (`SaDO.DoNo`). (FK -> `SaDO.DONo`) |
| `FileSize` | `FileSize` | `bigint` | NOT NULL | Def=`0` | File size. |
| `OriginalFileName` | `OriginalFileName` | `nvarchar(255)` | NOT NULL | - | Original file name. |
| `StoredFileName` | `StoredFileName` | `nvarchar(255)` | NOT NULL | - | Stored file name. |

### SaDeliveryRequest
- **SQL Table:** `dbo.SaDeliveryRequest` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryRequest` | **Role:** Fulfilment Handoff
- **Primary Key:** `UID`
- **Foreign Keys:** None
- **Usage:** Lightweight production/fulfilment demand handoff (`DrNo`) bridging Sales Orders and Production Work Orders. Progress is derived from `SaDeliveryRequestSource` and `PrWorkOrderDemandAllocation`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `DefinitionCode` | `DefinitionCode` | `nvarchar(30)` | NULL | - | Product Definition code (`PrBomHdr.DefinitionCode`, e.g., `DEFAULT`). |
| `DeliveryRequestNo` | `DeliveryRequestNo` | `nvarchar(30)` | NOT NULL | - | Delivery request number. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `Priority` | `Priority` | `nvarchar(20)` | NULL | - | Priority. |
| `ProductCode` | `ProductCode` | `nvarchar(30)` | NOT NULL | - | Product code. |
| `ProductDescription` | `ProductDescription` | `nvarchar(200)` | NULL | - | Product description. |
| `ProductionUOM` | `ProductionUom` | `nvarchar(10)` | NOT NULL | - | Production unit of measure. |
| `ProjectCode` | `ProjectCode` | `nvarchar(20)` | NULL | - | Project code (`MsProject.ProjCode`). |
| `Remark` | `Remark` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RequestedQty` | `RequestedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Requested quantity. |
| `RequiredDate` | `RequiredDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Required date. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `WarehouseCode` | `WarehouseCode` | `nvarchar(20)` | NULL | - | Warehouse facility code (`IvWarehouse`). |

### SaDeliveryRequestAudit
- **SQL Table:** `dbo.SaDeliveryRequestAudit` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryRequestAuditEvent` | **Role:** Audit
- **Primary Key:** `UID`
- **Foreign Keys:** `(DeliveryRequestID)` -> `SaDeliveryRequest(UID)`
- **Usage:** Append-only lifecycle and lineage audit log for `SaDeliveryRequest` transitions.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `ActorUserId` | `ActorUserId` | `nvarchar(20)` | NOT NULL | - | Actor user id. |
| `DeliveryRequestID` | `DeliveryRequestId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SaDeliveryRequest.Uid`. (FK -> `SaDeliveryRequest.UID`) |
| `DetailsJson` | `DetailsJson` | `nvarchar(max)` | NULL | - | Details JSON payload. |
| `EventType` | `EventType` | `nvarchar(40)` | NOT NULL | - | Event type. |
| `OccurredDate` | `OccurredDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Occurred date. |
| `Reason` | `Reason` | `nvarchar(500)` | NULL | - | Reason. |
| `SourceID` | `SourceId` | `bigint` | NULL | - | Source id. |
| `WorkOrderID` | `WorkOrderId` | `bigint` | NULL | - | FK/reference to `PrWorkOrder.Uid`. |

### SaDeliveryRequestSource
- **SQL Table:** `dbo.SaDeliveryRequestSource` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryRequestSource` | **Role:** Fulfilment Bridge
- **Primary Key:** `UID`
- **Foreign Keys:** `(DeliveryRequestID)` -> `SaDeliveryRequest(UID)`, `(CompanyCode, BranchCode, SONo, CustRel, SOLine)` -> `SaSODetail(CompanyCode, BranchCode, SONo, CustRel, Line)`
- **Usage:** Maps exact Sales Order revision/line (`SoNo`, `CustRel`, `LineNo`) demand into a `SaDeliveryRequest`, tracking requested vs allocated production qty.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `AllocatedProductionQty` | `AllocatedProductionQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Allocated production quantity. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `SaSODetail.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaSODetail.CompanyCode`) |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `CustRel` | `CustRel` | `smallint` | NOT NULL | FK, Def=`0` | Document revision number (starts at 1, increments on revision; never reused). (FK -> `SaSODetail.CustRel`) |
| `CustomerCode` | `CustomerCode` | `nvarchar(60)` | NULL | - | Customer code. |
| `DeliveryRequestID` | `DeliveryRequestId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SaDeliveryRequest.Uid`. (FK -> `SaDeliveryRequest.UID`) |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`False` | Lifecycle fields preserve source history while allowing active quantity to be derived. |
| `ProductCode` | `ProductCode` | `nvarchar(30)` | NOT NULL | - | Product code. |
| `ProductionUOM` | `ProductionUom` | `nvarchar(10)` | NOT NULL | - | Production unit of measure. |
| `ReleaseReason` | `ReleaseReason` | `nvarchar(500)` | NULL | - | Release reason. |
| `ReleasedBy` | `ReleasedBy` | `nvarchar(20)` | NULL | - | Released user ID. |
| `ReleasedDate` | `ReleasedDate` | `datetime2` | NULL | - | Released date. |
| `RequestedDeliveryDate` | `RequestedDeliveryDate` | `datetime2` | NULL | - | Requested delivery date. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SOLine` | `SoLine` | `smallint` | NOT NULL | FK, Def=`0` | Sales order line. (FK -> `SaSODetail.Line`) |
| `SONo` | `SoNo` | `nvarchar(30)` | NOT NULL | FK | Sales Order document number (`SaSO.SoNo`). (FK -> `SaSODetail.SONo`) |
| `SourceQty` | `SourceQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Source quantity. |
| `SourceUOM` | `SourceUom` | `nvarchar(10)` | NOT NULL | - | Source unit of measure. |

### SaDeliveryRequestStockReservation
- **SQL Table:** `dbo.SaDeliveryRequestStockReservation` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryRequestStockReservation` | **Role:** Fulfilment Metadata
- **Primary Key:** `UID`
- **Foreign Keys:** `(BalLocID)` -> `IvBalLoc(ID)`, `(DeliveryRequestID)` -> `SaDeliveryRequest(UID)`, `(DeliveryRequestSourceID)` -> `SaDeliveryRequestSource(UID)`
- **Usage:** Advisory stock reservation against `IvBalLoc` for a released `SaDeliveryRequest`. Fulfilment control metadata only; never modifies physical `IvBalLoc` balances.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `UID` | `Uid` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key (`bigint` / `int`). |
| `BalLocID` | `BalLocId` | `int` | NOT NULL | FK, Def=`0` | FK/reference to physical inventory slice (`IvBalLoc.Id`). (FK -> `IvBalLoc.ID`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `DeliveryRequestID` | `DeliveryRequestId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to `SaDeliveryRequest.Uid`. (FK -> `SaDeliveryRequest.UID`) |
| `DeliveryRequestSourceID` | `DeliveryRequestSourceId` | `bigint` | NOT NULL | FK, Def=`0` | Delivery request source id. (FK -> `SaDeliveryRequestSource.UID`) |
| `IsActive` | `IsActive` | `bit` | NOT NULL | Def=`False` | Active status flag (`1` = active, `0` = inactive). |
| `ReleaseReason` | `ReleaseReason` | `nvarchar(500)` | NULL | - | Release reason. |
| `ReleasedBy` | `ReleasedBy` | `nvarchar(20)` | NULL | - | Released user ID. |
| `ReleasedDate` | `ReleasedDate` | `datetime2` | NULL | - | Released date. |
| `ReservedQty` | `ReservedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Reserved quantity. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### SaDeliveryTrip
- **SQL Table:** `dbo.SaDeliveryTrip` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryTrip` | **Role:** Logistics Header
- **Primary Key:** `CompanyCode`, `BranchCode`, `TripNo`
- **Foreign Keys:** `(CompanyCode, BranchCode, DriverId)` -> `SaDeliveryDriver(CompanyCode, BranchCode, DriverId)`, `(CompanyCode, BranchCode, VehicleId)` -> `SaDeliveryVehicle(CompanyCode, BranchCode, VehicleId)`
- **Usage:** Outbound delivery trip header (`TripNo`) assigning driver, vehicle/transporter, departure/completion timestamps, and trip costs (fuel/toll/parking).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaDeliveryDriver.CompanyCode`; FK -> `SaDeliveryVehicle.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `SaDeliveryDriver.BranchCode`; FK -> `SaDeliveryVehicle.BranchCode`) |
| `TripNo` | `TripNo` | `nvarchar(30)` | NOT NULL | PK | FK/reference to delivery trip (`SaDeliveryTrip.TripNo`). |
| `ActualDepartureAt` | `ActualDepartureAt` | `datetime2` | NULL | - | Actual departure timestamp. |
| `CancelReason` | `CancelReason` | `nvarchar(500)` | NULL | - | Cancel reason. |
| `CancelledAt` | `CancelledAt` | `datetime2` | NULL | - | Cancelled timestamp. |
| `CancelledBy` | `CancelledBy` | `nvarchar(20)` | NULL | - | Cancelled user ID. |
| `CompletedAt` | `CompletedAt` | `datetime2` | NULL | - | Completed timestamp. |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `DriverId` | `DriverId` | `nvarchar(30)` | NULL | FK | Driver id. (FK -> `SaDeliveryDriver.DriverId`) |
| `DriverMobileSnapshot` | `DriverMobileSnapshot` | `nvarchar(50)` | NULL | - | Driver mobile point-in-time snapshot. |
| `DriverNameSnapshot` | `DriverNameSnapshot` | `nvarchar(100)` | NULL | - | Driver name point-in-time snapshot. |
| `FuelCost` | `FuelCost` | `decimal(18,2)` | NULL | - | Fuel cost. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `OtherCost` | `OtherCost` | `decimal(18,2)` | NULL | - | Other cost. |
| `ParkingCost` | `ParkingCost` | `decimal(18,2)` | NULL | - | Parking cost. |
| `PlannedDepartureAt` | `PlannedDepartureAt` | `datetime2` | NULL | - | Planned departure timestamp. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Status` | `Status` | `nvarchar(30)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `TollCost` | `TollCost` | `decimal(18,2)` | NULL | - | Toll cost. |
| `TransportType` | `TransportType` | `nvarchar(20)` | NOT NULL | - | Transport type. |
| `TransporterNameSnapshot` | `TransporterNameSnapshot` | `nvarchar(100)` | NULL | - | Transporter name point-in-time snapshot. |
| `TripDate` | `TripDate` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Trip date. |
| `VehicleId` | `VehicleId` | `nvarchar(30)` | NULL | FK | Vehicle id. (FK -> `SaDeliveryVehicle.VehicleId`) |
| `VehicleRegistrationSnapshot` | `VehicleRegistrationSnapshot` | `nvarchar(50)` | NULL | - | Vehicle registration point-in-time snapshot. |

### SaDeliveryTripStop
- **SQL Table:** `dbo.SaDeliveryTripStop` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryTripStop` | **Role:** Logistics Stop
- **Primary Key:** `CompanyCode`, `BranchCode`, `TripNo`, `StopID`
- **Foreign Keys:** `(CompanyCode, BranchCode, TripNo)` -> `SaDeliveryTrip(CompanyCode, BranchCode, TripNo)`
- **Usage:** Ordered customer stops within a `SaDeliveryTrip`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaDeliveryTrip.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `SaDeliveryTrip.BranchCode`) |
| `TripNo` | `TripNo` | `nvarchar(30)` | NOT NULL | PK, FK | FK/reference to delivery trip (`SaDeliveryTrip.TripNo`). (FK -> `SaDeliveryTrip.TripNo`) |
| `StopID` | `StopId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | FK/reference to `SaDeliveryTripStop.StopId`. |
| `CompletedAt` | `CompletedAt` | `datetime2` | NULL | - | Completed timestamp. |
| `ContactNameSnapshot` | `ContactNameSnapshot` | `nvarchar(100)` | NULL | - | Contact name point-in-time snapshot. |
| `ContactPhoneSnapshot` | `ContactPhoneSnapshot` | `nvarchar(50)` | NULL | - | Contact phone point-in-time snapshot. |
| `CustCode` | `CustCode` | `nvarchar(60)` | NOT NULL | - | Customer account code (`SaCust.CustCode`). |
| `CustNameSnapshot` | `CustNameSnapshot` | `nvarchar(200)` | NULL | - | Customer name snapshot snapshot. |
| `LastAttemptNo` | `LastAttemptNo` | `int` | NULL | - | Last attempt number. |
| `PlannedArrivalAt` | `PlannedArrivalAt` | `datetime2` | NULL | - | Planned arrival timestamp. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ShipAddress1Snapshot` | `ShipAddress1Snapshot` | `nvarchar(100)` | NULL | - | Shipping/delivery address 1 point-in-time snapshot. |
| `ShipAddress2Snapshot` | `ShipAddress2Snapshot` | `nvarchar(100)` | NULL | - | Shipping/delivery address 2 point-in-time snapshot. |
| `ShipAddress3Snapshot` | `ShipAddress3Snapshot` | `nvarchar(100)` | NULL | - | Shipping/delivery address 3 point-in-time snapshot. |
| `ShipAddress4Snapshot` | `ShipAddress4Snapshot` | `nvarchar(100)` | NULL | - | Shipping/delivery address 4 point-in-time snapshot. |
| `ShipCitySnapshot` | `ShipCitySnapshot` | `nvarchar(50)` | NULL | - | Ship-to city snapshot snapshot. |
| `ShipCountrySnapshot` | `ShipCountrySnapshot` | `nvarchar(50)` | NULL | - | Ship-to country snapshot snapshot. |
| `ShipNameSnapshot` | `ShipNameSnapshot` | `nvarchar(100)` | NULL | - | Ship-to name snapshot snapshot. |
| `ShipPostalCodeSnapshot` | `ShipPostalCodeSnapshot` | `nvarchar(20)` | NULL | - | Ship-to postal code snapshot snapshot. |
| `ShipStateSnapshot` | `ShipStateSnapshot` | `nvarchar(50)` | NULL | - | Ship-to state snapshot snapshot. |
| `Status` | `Status` | `nvarchar(30)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `StopSequence` | `StopSequence` | `int` | NOT NULL | Def=`0` | Stop sequence. |

### SaDeliveryTripStopDo
- **SQL Table:** `dbo.SaDeliveryTripStopDo` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryTripStopDo` | **Role:** Logistics Bridge
- **Primary Key:** `CompanyCode`, `BranchCode`, `TripNo`, `StopID`, `DONo`
- **Foreign Keys:** `(CompanyCode, BranchCode, DONo)` -> `SaDO(CompanyCode, BranchCode, DONo)`, `(CompanyCode, BranchCode, TripNo, StopID)` -> `SaDeliveryTripStop(CompanyCode, BranchCode, TripNo, StopID)`
- **Usage:** Links Delivery Orders (`SaDo`) to specific `SaDeliveryTripStop` records.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaDO.CompanyCode`; FK -> `SaDeliveryTripStop.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `SaDO.BranchCode`; FK -> `SaDeliveryTripStop.BranchCode`) |
| `TripNo` | `TripNo` | `nvarchar(30)` | NOT NULL | PK, FK | FK/reference to delivery trip (`SaDeliveryTrip.TripNo`). (FK -> `SaDeliveryTripStop.TripNo`) |
| `StopID` | `StopId` | `bigint` | NOT NULL | PK, FK, Def=`0` | FK/reference to `SaDeliveryTripStop.StopId`. (FK -> `SaDeliveryTripStop.StopID`) |
| `DONo` | `DoNo` | `nvarchar(30)` | NOT NULL | PK, FK | Delivery Order document number (`SaDO.DoNo`). (FK -> `SaDO.DONo`) |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `DoDateSnapshot` | `DoDateSnapshot` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Delivery order date point-in-time snapshot. |
| `IsActiveAssignment` | `IsActiveAssignment` | `bit` | NOT NULL | Def=`True` | Flag indicating whether active assignment. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `PromisedDeliveryDateSnapshot` | `PromisedDeliveryDateSnapshot` | `datetime2` | NULL | - | Promised delivery date point-in-time snapshot. |
| `PromisedFromTimeSnapshot` | `PromisedFromTimeSnapshot` | `time(0)` | NULL | - | Promised from time point-in-time snapshot. |
| `PromisedToTimeSnapshot` | `PromisedToTimeSnapshot` | `time(0)` | NULL | - | Promised to time point-in-time snapshot. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### SaDeliveryVehicle
- **SQL Table:** `dbo.SaDeliveryVehicle` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDeliveryVehicle` | **Role:** Master
- **Primary Key:** `CompanyCode`, `BranchCode`, `VehicleId`
- **Foreign Keys:** None
- **Usage:** Delivery vehicle master (plate no, weight/volume capacity) for trip planning.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `VehicleId` | `VehicleId` | `nvarchar(30)` | NOT NULL | PK | Vehicle id. |
| `Active` | `Active` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `CapacityVolume` | `CapacityVolume` | `decimal(18,3)` | NULL | - | Capacity volume. |
| `CapacityWeight` | `CapacityWeight` | `decimal(18,3)` | NULL | - | Capacity weight. |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedDate` | `CreatedDate` | `datetime2` | NULL | - | UTC/system timestamp when the record was created. |
| `Description` | `Description` | `nvarchar(100)` | NULL | - | Description. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `RegistrationNo` | `RegistrationNo` | `nvarchar(50)` | NOT NULL | - | Registration number. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `TransportType` | `TransportType` | `nvarchar(20)` | NOT NULL | - | Transport type. |
| `TransporterName` | `TransporterName` | `nvarchar(100)` | NULL | - | Transporter name. |
| `VehicleType` | `VehicleType` | `nvarchar(20)` | NOT NULL | - | Vehicle type. |

### SaDisGroupItem
- **SQL Table:** `dbo.SaDisGroupItem` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDisGroupItem` | **Role:** Master
- **Primary Key:** `ID`
- **Foreign Keys:** None
- **Usage:** Item-level quantity-band and date-window discount rules (`SaDisGroup` / item discount matrix).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `DateFr` | `DateFr` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Window start, inclusive (required). |
| `DateTo` | `DateTo` | `date` | NULL | - | Window end, inclusive; NULL = open-ended. |
| `Discount` | `Discount` | `decimal(18,4)` | NULL | - | Slot A value. |
| `Discount1` | `Discount1` | `decimal(18,4)` | NULL | - | Slot B value. |
| `DiscountType` | `DiscountType` | `nvarchar(10)` | NULL | - | Slot A type: `PERCENTAGE` or `AMOUNT`. |
| `DiscountType1` | `DiscountType1` | `nvarchar(10)` | NULL | - | Slot B type: `PERCENTAGE` or `AMOUNT`. |
| `EffectPrice` | `EffectPrice` | `nvarchar(10)` | NULL | - | `DEALER` or `SELLING`. Stored and validated, but INERT in this phase: no dealer price source exists anywhere in this repository, and no consumer query studied reads this column. |
| `GroupStatus` | `GroupStatus` | `nvarchar(10)` | NULL | - | Legacy compatibility column; written but not authoritative, not exposed in the UI. |
| `IClass` | `IClass` | `nvarchar(10)` | NULL | - | Item class; NULL/blank = applies to all classes. |
| `ICode` | `ICode` | `nvarchar(20)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `QtyFr` | `QtyFr` | `decimal(18,4)` | NOT NULL | Def=`0` | Band start, inclusive. Must be greater than zero. |
| `QtyTo` | `QtyTo` | `decimal(18,4)` | NOT NULL | Def=`0` | Band end, inclusive. Must be greater than or equal to `QtyFr`. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |

### SaDocApplication
- **SQL Table:** `dbo.SaDocApplication` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDocApplication` | **Role:** Fulfilment Ledger
- **Primary Key:** `Id`
- **Foreign Keys:** None
- **Usage:** Tracks line-level quantity/amount application across Sales documents (`SourceDocType/Id/Line -> TargetDocType/Id/Line` and `RelatedSoNo`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `AppliedAmount` | `AppliedAmount` | `decimal(18,2)` | NULL | - | Applied amount. |
| `AppliedQty` | `AppliedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Applied quantity. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `Created` | `Created` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CreatedUID` | `CreatedUid` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `RelatedCustRel` | `RelatedCustRel` | `smallint` | NOT NULL | Def=`0` | Related customer release/revision. |
| `RelatedSOLine` | `RelatedSoLine` | `smallint` | NOT NULL | Def=`0` | Related sales order line. |
| `RelatedSONo` | `RelatedSoNo` | `nvarchar(30)` | NOT NULL | - | Related sales order number. |
| `SourceCustRel` | `SourceCustRel` | `smallint` | NOT NULL | Def=`0` | Source customer release/revision. |
| `SourceDocId` | `SourceDocId` | `nvarchar(30)` | NOT NULL | - | Source doc id. |
| `SourceDocType` | `SourceDocType` | `nvarchar(10)` | NOT NULL | - | Source doc type. |
| `SourceLineId` | `SourceLineId` | `smallint` | NOT NULL | Def=`0` | Source line id. |
| `TargetCustRel` | `TargetCustRel` | `smallint` | NOT NULL | Def=`0` | Target customer release/revision. |
| `TargetDocId` | `TargetDocId` | `nvarchar(30)` | NOT NULL | - | Target doc id. |
| `TargetDocType` | `TargetDocType` | `nvarchar(10)` | NOT NULL | - | Target doc type. |
| `TargetLineId` | `TargetLineId` | `smallint` | NOT NULL | Def=`0` | Target line id. |

### SaDocApplicationBackfillSkip
- **SQL Table:** `dbo.SaDocApplicationBackfillSkip` | **Entity:** `ErpWeb.Model.Entities.Sales.SaDocApplicationBackfillSkip` | **Role:** Support / Migration
- **Primary Key:** `Id`
- **Foreign Keys:** None
- **Usage:** Audit/diagnostic table recording legacy Sales document lines skipped during `SaDocApplication` backfill.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedUtc` | `CreatedUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Date/time of created (utc). |
| `DocId` | `DocId` | `nvarchar(30)` | NOT NULL | - | Doc id. |
| `DocType` | `DocType` | `nvarchar(10)` | NOT NULL | - | Doc type. |
| `Line` | `Line` | `smallint` | NOT NULL | Def=`0` | Line. |
| `Reason` | `Reason` | `nvarchar(500)` | NOT NULL | - | Reason. |
| `SourceValues` | `SourceValues` | `nvarchar(1000)` | NULL | - | Source values. |
| `TargetValues` | `TargetValues` | `nvarchar(1000)` | NULL | - | Target values. |
| `ViolationCode` | `ViolationCode` | `nvarchar(40)` | NOT NULL | - | Violation code. |

### SaEInvoiceLog
- **SQL Table:** `dbo.SaEInvoiceLog` | **Entity:** `ErpWeb.Model.Entities.Sales.SaEInvoiceLog` | **Role:** Audit / e-Invoice
- **Primary Key:** `Id`
- **Foreign Keys:** None
- **Usage:** Append-only history of every LHDN MyInvois API action (validate, submit, recover, refresh, cancel, retry) for Sales `SaInvoice` / `SaCdn`.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `Action` | `Action` | `nvarchar(20)` | NOT NULL | - | Validate \| Submit \| Recover \| Refresh \| Cancel \| Retry. |
| `AttemptNo` | `AttemptNo` | `int` | NOT NULL | Def=`0` | 1-based position of this row in the document's e-Invoice attempt chain. |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CorrelationId` | `CorrelationId` | `uniqueidentifier` | NULL | - | Groups every action belonging to one user-initiated attempt chain. |
| `CreatedBy` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record. |
| `CreatedOn` | `CreatedOn` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Date/time of created on. |
| `DocumentNo` | `DocumentNo` | `nvarchar(30)` | NOT NULL | - | ERP document number (invoice / credit note / debit note number). |
| `DocumentType` | `DocumentType` | `nvarchar(10)` | NOT NULL | - | ERP document family: `INV`, `CN`, `DN` (self-bill prefixes to follow). |
| `DocumentUuid` | `DocumentUuid` | `nvarchar(50)` | NULL | - | MyInvois document UUID when known. |
| `DurationMs` | `DurationMs` | `bigint` | NULL | - | Duration ms. |
| `ErrorCode` | `ErrorCode` | `nvarchar(100)` | NULL | - | HTTP status / MyInvois error code when the action failed. |
| `ErrorMessage` | `ErrorMessage` | `nvarchar(4000)` | NULL | - | Full error text (or a structured JSON snippet of the API error details). |
| `RequestTime` | `RequestTime` | `datetime2` | NULL | - | Request time. |
| `ResponseTime` | `ResponseTime` | `datetime2` | NULL | - | Response time. |
| `Status` | `Status` | `nvarchar(50)` | NULL | - | Resulting `IrbmStatus` (or the outcome for a validate-only action). |
| `SubmissionId` | `SubmissionId` | `nvarchar(50)` | NULL | - | MyInvois submission UID when known. |

### SaInvoice
- **SQL Table:** `dbo.SaInvoice` | **Entity:** `ErpWeb.Model.Entities.Sales.SaInvoice` | **Role:** Transaction Header
- **Primary Key:** `CompanyCode`, `BranchCode`, `InvNo`
- **Foreign Keys:** None
- **Usage:** Sales Invoice header (`InvNo`, `CustRel`). Supports DO-linked invoicing (`LinkDo = true`, no second stock movement) or direct stock-out invoicing (`LinkDo = false`, posts `SP` batch), plus LHDN MyInvois e-Invoice status snapshots (`IRBM*`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `InvNo` | `InvNo` | `nvarchar(30)` | NOT NULL | PK | Invoice document number (`SaInvoice.InvNo` or `POInvoice.InvNo`). |
| `ArGlCode` | `ArGlCode` | `nvarchar(20)` | NULL | - | Accounts Receivable GL account code. |
| `AreaCode` | `AreaCode` | `nvarchar(20)` | NULL | - | Area code. |
| `BuyerBrn` | `BuyerBrn` | `nvarchar(50)` | NULL | - | Buyer business registration number. |
| `BuyerRegType` | `BuyerRegType` | `nvarchar(20)` | NULL | - | Buyer registration type. |
| `BuyerTin` | `BuyerTin` | `nvarchar(20)` | NULL | - | Buyer tax identification number. |
| `ChannelCode` | `ChannelCode` | `nvarchar(20)` | NULL | - | Channel code. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrRate` | `CurrRate` | `decimal(18,6)` | NOT NULL | Def=`0` | Exchange rate to company base currency. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `CustCode` | `CustCode` | `nvarchar(60)` | NOT NULL | - | Customer account code (`SaCust.CustCode`). |
| `CustGroupCode` | `CustGroupCode` | `nvarchar(20)` | NULL | - | Customer group code. |
| `CustName` | `CustName` | `nvarchar(200)` | NULL | - | Customer name snapshot. |
| `CustType` | `CustType` | `nvarchar(20)` | NULL | - | Customer type. |
| `DeleteReason` | `DeleteReason` | `nvarchar(250)` | NULL | - | Mandatory reason recorded when archiving/soft-deleting the record. |
| `DeletedAtUtc` | `DeletedAtUtc` | `datetime2` | NULL | - | Soft-delete archive UTC timestamp (`NULL` = active operational record). |
| `DeletedBy` | `DeletedBy` | `nvarchar(20)` | NULL | - | User ID that performed the soft-delete archive. |
| `Dept` | `Dept` | `nvarchar(20)` | NULL | - | Department code (MsDept). Optional, nvarchar(20). |
| `DONo` | `DoNo` | `nvarchar(30)` | NOT NULL | - | Legacy column reuse (R10.7): `SaveNewAsync` stores the invoice number here (`DoNo = invNo`). This is **not** a delivery-order reference â€” use `SaInvoiceDetail.LinkDo` / `SaInvoiceDetail.DoNo` for DO linkage. |
| `DueDate` | `DueDate` | `datetime2` | NULL | - | Due date. |
| `GrossAmnt` | `GrossAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Document gross subtotal before header discount/tax. |
| `GstregNo` | `GstregNo` | `nvarchar(50)` | NULL | - | Gstreg number. |
| `IndustryCode` | `IndustryCode` | `nvarchar(20)` | NULL | - | Industry code. |
| `InvAddress1` | `InvAddress1` | `nvarchar(100)` | NULL | - | Invoice address 1. |
| `InvAddress2` | `InvAddress2` | `nvarchar(100)` | NULL | - | Invoice address 2. |
| `InvAddress3` | `InvAddress3` | `nvarchar(100)` | NULL | - | Invoice address 3. |
| `InvAddress4` | `InvAddress4` | `nvarchar(100)` | NULL | - | Invoice address 4. |
| `InvCity` | `InvCity` | `nvarchar(50)` | NULL | - | Invoice/bill-to city snapshot. |
| `InvCountry` | `InvCountry` | `nvarchar(50)` | NULL | - | Invoice/bill-to country snapshot. |
| `InvDate` | `InvDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Invoice date. |
| `InvEmail` | `InvEmail` | `nvarchar(100)` | NULL | - | Invoice/bill-to email snapshot. |
| `InvFax` | `InvFax` | `nvarchar(50)` | NULL | - | Invoice/bill-to fax snapshot. |
| `InvName` | `InvName` | `nvarchar(100)` | NULL | - | Invoice/bill-to name snapshot. |
| `InvPostalCode` | `InvPostalCode` | `nvarchar(20)` | NULL | - | Invoice/bill-to postal code snapshot. |
| `InvPrefix` | `InvPrefix` | `nvarchar(20)` | NULL | - | Invoice prefix. |
| `InvState` | `InvState` | `nvarchar(50)` | NULL | - | Invoice/bill-to state snapshot. |
| `InvTel` | `InvTel` | `nvarchar(50)` | NULL | - | Invoice/bill-to tel snapshot. |
| `IRBMError` | `IrbmError` | `nvarchar(500)` | NULL | - | Short latest user-facing error. Full detail lives in `SaEInvoiceLog`. |
| `IRBMORIUUID` | `IrbmOriUuid` | `nvarchar(50)` | NULL | - | Original document UUID. Null on an invoice; set on CN/DN to the source invoice UUID. |
| `IRBMOutcome` | `IrbmOutcome` | `nvarchar(30)` | NULL | - | When `IrbmStatus` is FAILED: `ConfirmedFailure` or `Unknown`. |
| `IRBMSentOn` | `IrbmSentOn` | `datetime2` | NULL | - | When MyInvois accepted the submission. |
| `IRBMStatus` | `IrbmStatus` | `nvarchar(50)` | NULL | - | ERP e-Invoice lifecycle status (NEW/SUBMITTING/SUBMITTED/VALID/INVALID/FAILED/REJECTED/CANCELLED). |
| `IRBMSubmitID` | `IrbmSubmitId` | `nvarchar(50)` | NULL | - | MyInvois submission UID (batch). Set when the submission is accepted by the API. |
| `IRBMUUID` | `IrbmUuid` | `nvarchar(50)` | NULL | - | MyInvois document UUID. |
| `IRBMValidOn` | `IrbmValidOn` | `datetime2` | NULL | - | When the mapped e-Invoice status became `VALID`. |
| `IRNMCancelOn` | `IrnmCancelOn` | `datetime2` | NULL | - | When the LHDN e-Invoice cancellation succeeded. Column is `IRNMCancelOn` (existing spelling). |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `ModifiedBy` | `ModifiedBy` | `nvarchar(40)` | NULL | - | User ID that last modified the record. |
| `ModifiedDate` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last modified. |
| `PayCode` | `PayCode` | `nvarchar(20)` | NULL | - | Payment term code (`SaPaymentTerm.PayCode`). |
| `PoNo` | `PoNo` | `nvarchar(50)` | NULL | - | Purchase Order document number (`POOrder.PoNo`). |
| `PostedBy` | `PostedBy` | `nvarchar(20)` | NULL | - | User ID that posted the transaction. |
| `PostedDate` | `PostedDate` | `datetime` | NULL | - | Timestamp when the transaction batch/document was posted. |
| `ProjID` | `ProjId` | `nvarchar(20)` | NULL | - | Project code (MsProject). Optional, nvarchar(20). Column is `ProjID`. |
| `Remark` | `Remark` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RollbackBy` | `RollbackBy` | `nvarchar(20)` | NULL | - | User ID that rolled back the transaction. |
| `RollbackDate` | `RollbackDate` | `datetime` | NULL | - | Timestamp when the transaction batch was rolled back. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SalesmanCode` | `SalesmanCode` | `nvarchar(20)` | NULL | - | Salesman code. |
| `ShipAddress1` | `ShipAddress1` | `nvarchar(100)` | NULL | - | Shipping/delivery address 1. |
| `ShipAddress2` | `ShipAddress2` | `nvarchar(100)` | NULL | - | Shipping/delivery address 2. |
| `ShipAddress3` | `ShipAddress3` | `nvarchar(100)` | NULL | - | Shipping/delivery address 3. |
| `ShipCity` | `ShipCity` | `nvarchar(50)` | NULL | - | Ship-to city snapshot. |
| `ShipCountry` | `ShipCountry` | `nvarchar(50)` | NULL | - | Ship-to country snapshot. |
| `ShipFax` | `ShipFax` | `nvarchar(50)` | NULL | - | Ship-to fax snapshot. |
| `ShipName` | `ShipName` | `nvarchar(100)` | NULL | - | Ship-to name snapshot. |
| `ShipPostalCode` | `ShipPostalCode` | `nvarchar(20)` | NULL | - | Ship-to postal code snapshot. |
| `ShipState` | `ShipState` | `nvarchar(50)` | NULL | - | Ship-to state snapshot. |
| `ShipTel` | `ShipTel` | `nvarchar(50)` | NULL | - | Ship-to tel snapshot. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `Taxes` | `Taxes` | `decimal(18,2)` | NOT NULL | Def=`0` | Total tax amount on document. |
| `TotAmnt` | `TotAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Document grand total amount including taxes. |

### SaInvoiceDetail
- **SQL Table:** `dbo.SaInvoiceDetail` | **Entity:** `ErpWeb.Model.Entities.Sales.SaInvoiceDetail` | **Role:** Transaction Line
- **Primary Key:** `ID`
- **Foreign Keys:** `(CompanyCode, BranchCode, InvNo)` -> `SaInvoice(CompanyCode, BranchCode, InvNo)`
- **Usage:** Sales Invoice line items (`SaInvoice`), capturing billed qty, unit price, `LinkDo` flag, DO/SO lineage, tax, LHDN classification, and GL code.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `ID` | `Id` | `int` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `Amount` | `Amount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line gross amount before line discount/tax. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `SaInvoice.BranchCode`) |
| `Classification` | `Classification` | `nvarchar(50)` | NULL | - | LHDN MyInvois product/service classification code (`IvClassification.Code`). |
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaInvoice.CompanyCode`) |
| `CustRel` | `CustRel` | `smallint` | NULL | - | Document revision number (starts at 1, increments on revision; never reused). |
| `DOLine` | `DoLine` | `smallint` | NULL | - | Delivery order line. |
| `DONo` | `DoNo` | `nvarchar(30)` | NOT NULL | - | Delivery Order document number (`SaDO.DoNo`). |
| `FrWarehouse` | `FrWarehouse` | `nvarchar(20)` | NULL | - | Fr warehouse. |
| `ICode` | `ICode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `InvNo` | `InvNo` | `nvarchar(30)` | NOT NULL | FK | Invoice document number (`SaInvoice.InvNo` or `POInvoice.InvNo`). (FK -> `SaInvoice.InvNo`) |
| `IsInclusive` | `IsInclusive` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive. |
| `ItemDiscAmount` | `ItemDiscAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Item discount amount. |
| `ItemDiscAmount1` | `ItemDiscAmount1` | `decimal(18,2)` | NOT NULL | Def=`0` | Item discount amount 1. |
| `ItemDiscount` | `ItemDiscount` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount. |
| `ItemDiscount2` | `ItemDiscount2` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 2. |
| `ItemDiscount3` | `ItemDiscount3` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 3. |
| `ItemDiscount4` | `ItemDiscount4` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 4. |
| `ItemDiscount5` | `ItemDiscount5` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 5. |
| `ItemDiscount6` | `ItemDiscount6` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 6. |
| `Line` | `Line` | `int` | NOT NULL | Def=`0` | Line. |
| `LinkDo` | `LinkDo` | `bit` | NOT NULL | Def=`False` | Flag indicating whether this invoice line links to an existing Delivery Order (`true` = DO owns stock movement/COGS; `false` = direct invoice shipment). |
| `LocalAmount` | `LocalAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Local amount. |
| `NetAmount` | `NetAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line net amount after discount and excluding tax. |
| `OrderType` | `OrderType` | `nvarchar(20)` | NULL | - | Order type. |
| `OriginalUnitPrice` | `OriginalUnitPrice` | `decimal(18,4)` | NULL | - | Phase 4: the price the ENGINE resolved; NULL unless an operator overrode it. |
| `OverrideReason` | `OverrideReason` | `nvarchar(100)` | NULL | - | Phase 4: why the resolved price was changed. Required by the service when an override exists. |
| `PricingRef` | `PricingRef` | `nvarchar(60)` | NULL | - | Readable reference behind `PricingSource` (`PL1`, `MOQ=100`, `QTY 10-99`). |
| `PricingSource` | `PricingSource` | `nvarchar(40)` | NULL | - | WHICH price source produced `UnitPrice`; the persisted token, e.g. `CUSTOMER_ITEM`. |
| `Qty` | `Qty` | `decimal(18,4)` | NOT NULL | Def=`0` | Transaction/line quantity in the line UOM. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SellingGlCode` | `SellingGlCode` | `nvarchar(20)` | NULL | - | Selling general ledger code. |
| `SoConsumedQty` | `SoConsumedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Sales order consumed quantity. |
| `SOLine` | `SoLine` | `smallint` | NULL | - | Sales order line. |
| `SONo` | `SoNo` | `nvarchar(30)` | NOT NULL | - | Sales Order document number (`SaSO.SoNo`). |
| `StdQty` | `StdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard quantity. |
| `StdUom` | `StdUom` | `nvarchar(10)` | NULL | - | Standard unit of measure. |
| `StockControl` | `StockControl` | `bit` | NOT NULL | Def=`False` | Stock control. |
| `TaxAmt` | `TaxAmt` | `decimal(18,2)` | NOT NULL | Def=`0` | Line/header tax amount. |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Unit selling or purchase price. |

### SaItemCust
- **SQL Table:** `dbo.SaItemCust` | **Entity:** `ErpWeb.Model.Entities.Sales.SaItemCust` | **Role:** Master
- **Primary Key:** `CompanyCode`, `CustCode`, `ICode`, `SellingUOM`, `MOQ`
- **Foreign Keys:** None
- **Usage:** Customer-specific item catalog (`CustCode + ICode + SellingUOM + MOQ`) storing customer part number, MOQ band, and customer-specific selling price.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `CustCode` | `CustCode` | `nvarchar(20)` | NOT NULL | PK | Customer account code (`SaCust.CustCode`). |
| `ICode` | `ICode` | `nvarchar(20)` | NOT NULL | PK | Inventory item code (`IvStockMaster.ICode`). |
| `SellingUOM` | `SellingUOM` | `nvarchar(5)` | NOT NULL | PK | Default selling Unit of Measure (`MsUOM.UOM`). |
| `MOQ` | `MOQ` | `int` | NOT NULL | PK, Def=`0` | Minimum order quantity band; 0/blank row = the base row for the item/UOM. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(10)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Currency` | `Currency` | `nvarchar(5)` | NULL | - | When non-blank and different from the document currency, pricing fails closed. |
| `CustICode` | `CustICode` | `nvarchar(100)` | NOT NULL | - | Customer's own item code (NOT NULL in the live schema). |
| `CustModel` | `CustModel` | `nvarchar(10)` | NULL | - | Legacy column that is absent from the logic spec â€” carried so no value is lost. |
| `DG` | `DG` | `nvarchar(5)` | NULL | - | Legacy unexplained column (string written, read as int elsewhere) â€” carried, never parsed here. |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `InvDesc` | `InvDesc` | `nvarchar(300)` | NULL | - | Invoice description override. |
| `LocationCode` | `LocationCode` | `nvarchar(5)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(10)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `ProjID` | `ProjID` | `nvarchar(20)` | NULL | - | Legacy project tag; never written by the studied screens â€” carried as-is. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SG` | `SG` | `nvarchar(5)` | NULL | - | Legacy column, never written by the studied screens â€” carried as-is. |
| `SPart` | `SPart` | `bit` | NULL | - | Legacy flag, always false from the legacy save path. |
| `Status` | `Status` | `nvarchar(10)` | NULL | - | Refresh state, NOT activation: `NEW` = current, `FALSE` = flagged for refresh by the legacy refresh flow. There is no active/inactive toggle on this master. |
| `StdCustPSize` | `StdCustPSize` | `float` | NULL | - | Advisory standard pack size (legacy `float`). |
| `UnitPrice` | `UnitPrice` | `float` | NULL | - | Tax-EXCLUSIVE customer-item price (legacy `float`). |

### SaLMW
- **SQL Table:** `dbo.SaLMW` | **Entity:** `ErpWeb.Model.Entities.Sales.SaLMW` | **Role:** Master / Compliance
- **Primary Key:** `CompanyCode`, `LicenseNo`, `CustCode`
- **Foreign Keys:** None
- **Usage:** Malaysia LMW (Licensed Manufacturing Warehouse) licence register per company/licence/customer with date validity windows.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `LicenseNo` | `LicenseNo` | `nvarchar(40)` | NOT NULL | PK | License number. |
| `CustCode` | `CustCode` | `nvarchar(30)` | NOT NULL | PK | Customer account code (`SaCust.CustCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CustName` | `CustName` | `nvarchar(200)` | NULL | - | Customer name snapshot. |
| `IC` | `IC` | `nvarchar(30)` | NULL | - | Ic. |
| `LicenseEndDate` | `LicenseEndDate` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | License end date. |
| `LicenseID` | `LicenseID` | `nvarchar(40)` | NULL | - | License id. |
| `LicenseStartDate` | `LicenseStartDate` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | License start date. |
| `LicenseType` | `LicenseType` | `nvarchar(20)` | NULL | - | License type. |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `Name` | `Name` | `nvarchar(100)` | NULL | - | Name. |
| `Position` | `Position` | `nvarchar(50)` | NULL | - | Position. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SystemEndDate` | `SystemEndDate` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | System end date. |
| `SystemStartDate` | `SystemStartDate` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | System start date. |

### SaPaymentTerm
- **SQL Table:** `dbo.SaPaymentTerm` | **Entity:** `ErpWeb.Model.Entities.Sales.SaPaymentTerm` | **Role:** Master
- **Primary Key:** `CompanyCode`, `PayCode`
- **Foreign Keys:** None
- **Usage:** Payment term master (`PayCode`, e.g., COD, Net 30) and net credit days.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `PayCode` | `PayCode` | `nvarchar(20)` | NOT NULL | PK | Payment term code (`SaPaymentTerm.PayCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Days` | `Days` | `int` | NULL | - | Days. |
| `Active` | `IsActive` | `bit` | NULL | - | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PayDesc` | `PayDesc` | `nvarchar(100)` | NULL | - | Payment description. |

### SaPriceChangeBatch
- **SQL Table:** `dbo.SaPriceChangeBatch` | **Entity:** `ErpWeb.Model.Entities.Sales.SaPriceChangeBatch` | **Role:** Audit / Pricing
- **Primary Key:** `PriceChangeBatchId`
- **Foreign Keys:** None
- **Usage:** Append-only header recording bulk or individual sales-price master changes (`ChangedAtUtc`, `ChangedBy`, filter/adjustment method).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `PriceChangeBatchId` | `PriceChangeBatchId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Unit price change batch id. |
| `AdjustmentMethod` | `AdjustmentMethod` | `nvarchar(30)` | NULL | - | Adjustment method. |
| `AdjustmentValue` | `AdjustmentValue` | `decimal(18,4)` | NULL | - | Adjustment value. |
| `BrandFilter` | `BrandFilter` | `nvarchar(50)` | NULL | - | Brand filter. |
| `ChangedAtUtc` | `ChangedAtUtc` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Changed timestamp (UTC). |
| `ChangedBy` | `ChangedBy` | `nvarchar(10)` | NOT NULL | - | Changed user ID. |
| `ChangedRowCount` | `ChangedRowCount` | `int` | NOT NULL | Def=`0` | Changed row count. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CurrencyFilter` | `CurrencyFilter` | `nvarchar(5)` | NULL | - | Currency filter. |
| `CustCodeFilter` | `CustCodeFilter` | `nvarchar(20)` | NULL | - | Customer code filter. |
| `CustGroupFilter` | `CustGroupFilter` | `nvarchar(20)` | NULL | - | Customer group filter. |
| `CustPriceCodeFilter` | `CustPriceCodeFilter` | `nvarchar(20)` | NULL | - | Customer unit price code filter. |
| `CustTypeFilter` | `CustTypeFilter` | `nvarchar(20)` | NULL | - | Customer type filter. |
| `DecimalPlaces` | `DecimalPlaces` | `int` | NULL | - | Decimal places. |
| `EffectiveDate` | `EffectiveDate` | `date` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Effective date. |
| `ItemClassFilter` | `ItemClassFilter` | `nvarchar(20)` | NULL | - | Item class filter. |
| `ItemSearchFilter` | `ItemSearchFilter` | `nvarchar(100)` | NULL | - | Item search filter. |
| `ItemSubClassFilter` | `ItemSubClassFilter` | `nvarchar(20)` | NULL | - | Item sub class filter. |
| `ItemTypeFilter` | `ItemTypeFilter` | `nvarchar(20)` | NULL | - | Item type filter. |
| `Origin` | `Origin` | `nvarchar(40)` | NOT NULL | - | Origin. |
| `Reason` | `Reason` | `nvarchar(200)` | NULL | - | Reason. |
| `RoundingMode` | `RoundingMode` | `nvarchar(20)` | NULL | - | Rounding mode. |
| `TargetType` | `TargetType` | `nvarchar(30)` | NOT NULL | - | Target type. |
| `UomFilter` | `UomFilter` | `nvarchar(10)` | NULL | - | Unit of measure filter. |

### SaPriceChangeLine
- **SQL Table:** `dbo.SaPriceChangeLine` | **Entity:** `ErpWeb.Model.Entities.Sales.SaPriceChangeLine` | **Role:** Audit / Pricing
- **Primary Key:** `PriceChangeLineId`
- **Foreign Keys:** `(PriceChangeBatchId)` -> `SaPriceChangeBatch(PriceChangeBatchId)`
- **Usage:** Immutable before/after price snapshot lines under `SaPriceChangeBatch` (survives later master deletions).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `PriceChangeLineId` | `PriceChangeLineId` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Unit price change line id. |
| `BrandSnapshot` | `BrandSnapshot` | `nvarchar(50)` | NULL | - | Brand point-in-time snapshot. |
| `ChangeKind` | `ChangeKind` | `nvarchar(20)` | NOT NULL | - | Change kind. |
| `CustCode` | `CustCode` | `nvarchar(20)` | NULL | - | Customer account code (`SaCust.CustCode`). |
| `CustPriceCode` | `CustPriceCode` | `nvarchar(20)` | NULL | - | Customer unit price code. |
| `CustomerGroupSnapshot` | `CustomerGroupSnapshot` | `nvarchar(20)` | NULL | - | Customer group point-in-time snapshot. |
| `CustomerNameSnapshot` | `CustomerNameSnapshot` | `nvarchar(200)` | NULL | - | Customer name point-in-time snapshot. |
| `CustomerTypeSnapshot` | `CustomerTypeSnapshot` | `nvarchar(20)` | NULL | - | Customer type point-in-time snapshot. |
| `ItemClassSnapshot` | `ItemClassSnapshot` | `nvarchar(20)` | NULL | - | Item class point-in-time snapshot. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `ItemDescriptionSnapshot` | `ItemDescriptionSnapshot` | `nvarchar(200)` | NULL | - | Item description point-in-time snapshot. |
| `ItemSubClassSnapshot` | `ItemSubClassSnapshot` | `nvarchar(20)` | NULL | - | Item sub class point-in-time snapshot. |
| `ItemTypeSnapshot` | `ItemTypeSnapshot` | `nvarchar(20)` | NULL | - | Item type point-in-time snapshot. |
| `Moq` | `Moq` | `int` | NULL | - | Minimum order quantity. |
| `NewCurrencyCode` | `NewCurrencyCode` | `nvarchar(5)` | NULL | - | New currency code. |
| `NewMaxQty` | `NewMaxQty` | `decimal(18,4)` | NULL | - | New maximum quantity. |
| `NewMinQty` | `NewMinQty` | `decimal(18,4)` | NULL | - | New minimum quantity. |
| `NewPrice` | `NewPrice` | `decimal(18,4)` | NULL | - | New unit price. |
| `NewUom` | `NewUom` | `nvarchar(10)` | NULL | - | New unit of measure. |
| `NewValidFrom` | `NewValidFrom` | `date` | NULL | - | Date/time of new valid from. |
| `NewValidTo` | `NewValidTo` | `date` | NULL | - | Date/time of new valid to. |
| `OldCurrencyCode` | `OldCurrencyCode` | `nvarchar(5)` | NULL | - | Old currency code. |
| `OldMaxQty` | `OldMaxQty` | `decimal(18,4)` | NULL | - | Old maximum quantity. |
| `OldMinQty` | `OldMinQty` | `decimal(18,4)` | NULL | - | Old minimum quantity. |
| `OldPrice` | `OldPrice` | `decimal(18,4)` | NULL | - | Old unit price. |
| `OldUom` | `OldUom` | `nvarchar(10)` | NULL | - | Old unit of measure. |
| `OldValidFrom` | `OldValidFrom` | `date` | NULL | - | Date/time of old valid from. |
| `OldValidTo` | `OldValidTo` | `date` | NULL | - | Date/time of old valid to. |
| `PriceChangeBatchId` | `PriceChangeBatchId` | `bigint` | NOT NULL | FK, Def=`0` | Unit price change batch id. (FK -> `SaPriceChangeBatch.PriceChangeBatchId`) |
| `PriceListDescriptionSnapshot` | `PriceListDescriptionSnapshot` | `nvarchar(50)` | NULL | - | Unit price list description point-in-time snapshot. |
| `SourcePriceListLineId` | `SourcePriceListLineId` | `int` | NULL | - | Source unit price list line id. |

### SaQT
- **SQL Table:** `dbo.SaQT` | **Entity:** `ErpWeb.Model.Entities.Sales.SaQt` | **Role:** Transaction Header
- **Primary Key:** `CompanyCode`, `BranchCode`, `QTNo`, `CustRel`
- **Foreign Keys:** None
- **Usage:** Sales Quotation header (`QtNo`, `CustRel` revision). Mirrors SO revision tracking (`IsCurrent`, `LastCustRel`, `RevisionReason`) without fulfilment/billing columns.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `QTNo` | `QtNo` | `nvarchar(30)` | NOT NULL | PK | Sales Quotation document number (`SaQT.QtNo`). |
| `CustRel` | `CustRel` | `smallint` | NOT NULL | PK, Def=`0` | Revision number (UI: Revision). Never reused within a QTNo chain. |
| `AcceptedBy` | `AcceptedBy` | `nvarchar(20)` | NULL | - | Accepted user ID. |
| `AcceptedDate` | `AcceptedDate` | `datetime2` | NULL | - | Accepted date. |
| `ClosedBy` | `ClosedBy` | `nvarchar(20)` | NULL | - | Closed user ID. |
| `ClosedDate` | `ClosedDate` | `datetime2` | NULL | - | Closed date. |
| `ClosedReason` | `ClosedReason` | `nvarchar(20)` | NULL | - | MVP: `CONVERTED` only, and only when `Status` is CLOSED. |
| `ContactPerson` | `ContactPerson` | `nvarchar(100)` | NULL | - | Contact person. |
| `ConversionStatus` | `ConversionStatus` | `nvarchar(10)` | NOT NULL | - | `NONE` / `PARTIAL` / `FULL`. MVP operations only ever produce `NONE` â†’ `FULL`; `PARTIAL` exists so partial conversion can be added later without a schema change. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrRate` | `CurrRate` | `decimal(18,6)` | NOT NULL | Def=`0` | Exchange rate to company base currency. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `CustCode` | `CustCode` | `nvarchar(60)` | NOT NULL | - | Customer account code (`SaCust.CustCode`). |
| `CustDiscount` | `CustDiscount` | `decimal(18,6)` | NOT NULL | Def=`0` | Customer discount. |
| `CustName` | `CustName` | `nvarchar(200)` | NULL | - | Customer name snapshot. |
| `CustPO` | `CustPo` | `nvarchar(50)` | NULL | - | Generic customer-side reference, reused verbatim from SO. MVP does not distinguish RFQ vs PO vs tender semantics â€” it is free text. UI caption: "Customer RFQ / Reference". |
| `DeliveryTerms` | `DeliveryTerms` | `nvarchar(200)` | NULL | - | QT-only free-text delivery terms. SaSO has no DeliveryTerms; not mapped onto the created SO. |
| `ExpiredDate` | `ExpiredDate` | `datetime2` | NULL | - | Expired date. |
| `GrossAmnt` | `GrossAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Document gross subtotal before header discount/tax. |
| `InternalRemarks` | `InternalRemarks` | `nvarchar(500)` | NULL | - | Internal notes. Never printed on the customer-facing quotation. |
| `InvAddress1` | `InvAddress1` | `nvarchar(100)` | NULL | - | Invoice address 1. |
| `InvAddress2` | `InvAddress2` | `nvarchar(100)` | NULL | - | Invoice address 2. |
| `InvAddress3` | `InvAddress3` | `nvarchar(100)` | NULL | - | Invoice address 3. |
| `InvAddress4` | `InvAddress4` | `nvarchar(100)` | NULL | - | Invoice address 4. |
| `InvCity` | `InvCity` | `nvarchar(50)` | NULL | - | Invoice/bill-to city snapshot. |
| `InvCountry` | `InvCountry` | `nvarchar(50)` | NULL | - | Invoice/bill-to country snapshot. |
| `InvFax` | `InvFax` | `nvarchar(50)` | NULL | - | Invoice/bill-to fax snapshot. |
| `InvName` | `InvName` | `nvarchar(100)` | NULL | - | Invoice/bill-to name snapshot. |
| `InvPostalCode` | `InvPostalCode` | `nvarchar(20)` | NULL | - | Invoice/bill-to postal code snapshot. |
| `InvState` | `InvState` | `nvarchar(50)` | NULL | - | Invoice/bill-to state snapshot. |
| `InvTel` | `InvTel` | `nvarchar(50)` | NULL | - | Invoice/bill-to tel snapshot. |
| `IsCurrent` | `IsCurrent` | `bit` | NOT NULL | Def=`False` | True only for the live revision of this QTNo. |
| `LastCustRel` | `LastCustRel` | `smallint` | NOT NULL | Def=`0` | Chain-level high-water revision. Only the current row is authoritative. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `LostBy` | `LostBy` | `nvarchar(20)` | NULL | - | Lost user ID. |
| `LostDate` | `LostDate` | `datetime2` | NULL | - | Lost date. |
| `LostReason` | `LostReason` | `nvarchar(200)` | NULL | - | Required when the quotation is marked lost. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PayCode` | `PayCode` | `nvarchar(20)` | NULL | - | Payment term code (`SaPaymentTerm.PayCode`). |
| `Prefix` | `Prefix` | `nvarchar(20)` | NULL | - | Prefix. |
| `ProjID` | `ProjId` | `nvarchar(20)` | NULL | - | Project code (`MsProject.ProjCode`). |
| `QTDate` | `QtDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Quotation date. |
| `Ref1` | `Ref1` | `nvarchar(50)` | NULL | - | User-defined reference field 1. |
| `Ref2` | `Ref2` | `nvarchar(50)` | NULL | - | User-defined reference field 2. |
| `Ref3` | `Ref3` | `nvarchar(50)` | NULL | - | User-defined reference field 3. |
| `Ref4` | `Ref4` | `nvarchar(50)` | NULL | - | User-defined reference field 4. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RevisionReason` | `RevisionReason` | `nvarchar(200)` | NULL | - | Why this revision was created (not why the previous one was superseded). Rev 1 is null. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SalesRep` | `SalesRep` | `nvarchar(20)` | NULL | - | Sales representative code (`SaSalesRep.SRepCode`). |
| `SentBy` | `SentBy` | `nvarchar(20)` | NULL | - | Sent user ID. |
| `SentDate` | `SentDate` | `datetime2` | NULL | - | Sent date. |
| `ShipAddress1` | `ShipAddress1` | `nvarchar(100)` | NULL | - | Shipping/delivery address 1. |
| `ShipAddress2` | `ShipAddress2` | `nvarchar(100)` | NULL | - | Shipping/delivery address 2. |
| `ShipAddress3` | `ShipAddress3` | `nvarchar(100)` | NULL | - | Shipping/delivery address 3. |
| `ShipAddress4` | `ShipAddress4` | `nvarchar(100)` | NULL | - | Shipping/delivery address 4. |
| `ShipCity` | `ShipCity` | `nvarchar(50)` | NULL | - | Ship-to city snapshot. |
| `ShipCountry` | `ShipCountry` | `nvarchar(50)` | NULL | - | Ship-to country snapshot. |
| `ShipFax` | `ShipFax` | `nvarchar(50)` | NULL | - | Ship-to fax snapshot. |
| `ShipName` | `ShipName` | `nvarchar(100)` | NULL | - | Ship-to name snapshot. |
| `ShipPostalCode` | `ShipPostalCode` | `nvarchar(20)` | NULL | - | Ship-to postal code snapshot. |
| `ShipState` | `ShipState` | `nvarchar(50)` | NULL | - | Ship-to state snapshot. |
| `ShipTel` | `ShipTel` | `nvarchar(50)` | NULL | - | Ship-to tel snapshot. |
| `ShipVia` | `ShipVia` | `nvarchar(100)` | NULL | - | QT-only commercial term. SaSO has no ShipVia and this is not mapped onto the created SO. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `Taxes` | `Taxes` | `decimal(18,2)` | NOT NULL | Def=`0` | Total tax amount on document. |
| `TotAmnt` | `TotAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Document grand total amount including taxes. |
| `ValidUntil` | `ValidUntil` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Offer validity limit (date only). `Today &gt; ValidUntil` is expired. Defaults to QT date + 30 days. Accepted quotations never auto-expire, but conversion is still refused once past this date. |

### SaQTDetail
- **SQL Table:** `dbo.SaQTDetail` | **Entity:** `ErpWeb.Model.Entities.Sales.SaQtDetail` | **Role:** Transaction Line
- **Primary Key:** `CompanyCode`, `BranchCode`, `QTNo`, `CustRel`, `Line`
- **Foreign Keys:** `(CompanyCode, BranchCode, QTNo, CustRel)` -> `SaQT(CompanyCode, BranchCode, QTNo, CustRel)`
- **Usage:** Sales Quotation line items (`SaQt`) storing item, qty, UOM, pricing source/override, discount, tax, and line totals.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaQT.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `SaQT.BranchCode`) |
| `QTNo` | `QtNo` | `nvarchar(30)` | NOT NULL | PK, FK | Sales Quotation document number (`SaQT.QtNo`). (FK -> `SaQT.QTNo`) |
| `CustRel` | `CustRel` | `smallint` | NOT NULL | PK, FK, Def=`0` | Document revision number (starts at 1, increments on revision; never reused). (FK -> `SaQT.CustRel`) |
| `Line` | `Line` | `smallint` | NOT NULL | PK, Def=`0` | Line. |
| `Amount` | `Amount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line gross amount before line discount/tax. |
| `Classification` | `Classification` | `nvarchar(50)` | NULL | - | LHDN MyInvois product/service classification code (`IvClassification.Code`). |
| `ConvertedQty` | `ConvertedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity already turned into a Sales Order. Monotonic, never negative. MVP moves this 0 â†’ `OrderQty` in one atomic full conversion, so `rem = OrderQty - ConvertedQty` is never partially consumed by any MVP operation. |
| `CustICode` | `CustICode` | `nvarchar(30)` | NULL | - | Customer i code. |
| `DeliveryDate` | `DeliveryDate` | `datetime2` | NULL | - | Customer promised / requested delivery date. Planning only; not an actual. |
| `Discount` | `Discount` | `decimal(18,6)` | NOT NULL | Def=`0` | Discount. |
| `ETA` | `Eta` | `datetime2` | NULL | - | Estimated arrival at customer / port. Planning only; not an actual. |
| `ETD` | `Etd` | `datetime2` | NULL | - | Estimated departure from warehouse / factory. Planning only; not an actual. |
| `ICode` | `ICode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `IDiscountType` | `IDiscountType` | `nvarchar(20)` | NULL | - | I discount type. |
| `IsInclusive` | `IsInclusive` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive. |
| `ItemDiscAmount` | `ItemDiscAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Item discount amount. |
| `ItemDiscAmount1` | `ItemDiscAmount1` | `decimal(18,2)` | NOT NULL | Def=`0` | Item discount amount 1. |
| `ItemDiscount` | `ItemDiscount` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount. |
| `ItemDiscount2` | `ItemDiscount2` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 2. |
| `ItemDiscount3` | `ItemDiscount3` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 3. |
| `ItemDiscount4` | `ItemDiscount4` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 4. |
| `ItemDiscount5` | `ItemDiscount5` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 5. |
| `ItemDiscount6` | `ItemDiscount6` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 6. |
| `ItemGLCode` | `ItemGlCode` | `nvarchar(20)` | NULL | - | Item general ledger code. |
| `LocalAmount` | `LocalAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Local amount. |
| `NetAmount` | `NetAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line net amount after discount and excluding tax. |
| `OrderQty` | `OrderQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Order quantity. |
| `OrderType` | `OrderType` | `nvarchar(20)` | NULL | - | Order type. |
| `OriginalUnitPrice` | `OriginalUnitPrice` | `decimal(18,4)` | NULL | - | Phase 4: the price the ENGINE resolved, retained only when an operator changed it. A quotation is where a price is first OFFERED, so it is exactly where an override needs recording. NULL means the line was never overridden. |
| `OverrideReason` | `OverrideReason` | `nvarchar(100)` | NULL | - | Phase 4: why the resolved price was changed. The service requires it on any override. |
| `PricingRef` | `PricingRef` | `nvarchar(60)` | NULL | - | Readable reference behind `PricingSource` (`PL1`, `MOQ=100`, `QTY 10-99`). |
| `PricingSource` | `PricingSource` | `nvarchar(40)` | NULL | - | WHICH price source produced `UnitPrice` â€” the persisted `SaPriceSourceTokens` value. Explanatory only: the price is FROZEN at entry and is never re-derived from this. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SellingUOM` | `SellingUom` | `nvarchar(10)` | NULL | - | Default selling Unit of Measure (`MsUOM.UOM`). |
| `StdPSize` | `StdPsize` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard psize. |
| `StdQty` | `StdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard quantity. |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `StockControl` | `StockControl` | `bit` | NOT NULL | Def=`False` | Stock control. |
| `TaxAmt` | `TaxAmt` | `decimal(18,2)` | NOT NULL | Def=`0` | Line/header tax amount. |
| `TaxGroup` | `TaxGroup` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Unit selling or purchase price. |
| `Warehouse` | `Warehouse` | `nvarchar(20)` | NULL | - | Warehouse. |
| `WtQty` | `WtQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Weight quantity. |
| `WtUOM` | `WtUom` | `nvarchar(10)` | NULL | - | Weight unit of measure. |

### SaSO
- **SQL Table:** `dbo.SaSO` | **Entity:** `ErpWeb.Model.Entities.Sales.SaSo` | **Role:** Transaction Header
- **Primary Key:** `CompanyCode`, `BranchCode`, `SONo`, `CustRel`
- **Foreign Keys:** None
- **Usage:** Sales Order header (`SoNo`, `CustRel` revision). Tracks revision chain (`IsCurrent`, `LastCustRel`), `Status`, `FulfillmentStatus`, `BillingStatus`, optional source Quotation (`QtNo`, `QtCustRel`), customer/shipping/invoice snapshots, and totals.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK | Branch / site identifier within the company. |
| `SONo` | `SoNo` | `nvarchar(30)` | NOT NULL | PK | Sales Order document number (`SaSO.SoNo`). |
| `CustRel` | `CustRel` | `smallint` | NOT NULL | PK, Def=`0` | Revision number (UI: Revision). Never reused within a SoNo chain. |
| `BillingStatus` | `BillingStatus` | `nvarchar(10)` | NOT NULL | - | Billing status. |
| `ClosedBy` | `ClosedBy` | `nvarchar(20)` | NULL | - | Closed user ID. |
| `ClosedDate` | `ClosedDate` | `datetime2` | NULL | - | Closed date. |
| `ClosedReason` | `ClosedReason` | `nvarchar(20)` | NULL | - | Closed reason. |
| `ContactPerson` | `ContactPerson` | `nvarchar(100)` | NULL | - | Contact person. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `CurrRate` | `CurrRate` | `decimal(18,6)` | NOT NULL | Def=`0` | Exchange rate to company base currency. |
| `Currency` | `Currency` | `nvarchar(20)` | NULL | - | Transaction currency code (`SaCurrency.CurCode`). |
| `CustCode` | `CustCode` | `nvarchar(60)` | NOT NULL | - | Customer account code (`SaCust.CustCode`). |
| `CustDiscount` | `CustDiscount` | `decimal(18,6)` | NOT NULL | Def=`0` | Customer discount. |
| `CustName` | `CustName` | `nvarchar(200)` | NULL | - | Customer name snapshot. |
| `CustPO` | `CustPo` | `nvarchar(50)` | NULL | - | Customer purchase order. |
| `FulfillmentStatus` | `FulfillmentStatus` | `nvarchar(10)` | NOT NULL | - | Fulfillment status. |
| `GrossAmnt` | `GrossAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Document gross subtotal before header discount/tax. |
| `InvAddress1` | `InvAddress1` | `nvarchar(100)` | NULL | - | Invoice address 1. |
| `InvAddress2` | `InvAddress2` | `nvarchar(100)` | NULL | - | Invoice address 2. |
| `InvAddress3` | `InvAddress3` | `nvarchar(100)` | NULL | - | Invoice address 3. |
| `InvAddress4` | `InvAddress4` | `nvarchar(100)` | NULL | - | Invoice address 4. |
| `InvCity` | `InvCity` | `nvarchar(50)` | NULL | - | Invoice/bill-to city snapshot. |
| `InvCountry` | `InvCountry` | `nvarchar(50)` | NULL | - | Invoice/bill-to country snapshot. |
| `InvFax` | `InvFax` | `nvarchar(50)` | NULL | - | Invoice/bill-to fax snapshot. |
| `InvName` | `InvName` | `nvarchar(100)` | NULL | - | Invoice/bill-to name snapshot. |
| `InvPostalCode` | `InvPostalCode` | `nvarchar(20)` | NULL | - | Invoice/bill-to postal code snapshot. |
| `InvState` | `InvState` | `nvarchar(50)` | NULL | - | Invoice/bill-to state snapshot. |
| `InvTel` | `InvTel` | `nvarchar(50)` | NULL | - | Invoice/bill-to tel snapshot. |
| `IsCurrent` | `IsCurrent` | `bit` | NOT NULL | Def=`False` | True only for the live revision of this SoNo. |
| `LastCustRel` | `LastCustRel` | `smallint` | NOT NULL | Def=`0` | Chain-level high-water revision. Only the current row is authoritative. |
| `LocationCode` | `LocationCode` | `nvarchar(10)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PayCode` | `PayCode` | `nvarchar(20)` | NULL | - | Payment term code (`SaPaymentTerm.PayCode`). |
| `Prefix` | `Prefix` | `nvarchar(20)` | NULL | - | Prefix. |
| `ProjID` | `ProjId` | `nvarchar(20)` | NULL | - | Project code (`MsProject.ProjCode`). |
| `QTCustRel` | `QtCustRel` | `smallint` | NULL | - | Revision of `QtNo` this SO was converted from. Null for non-quotation SOs. |
| `QTNo` | `QtNo` | `nvarchar(30)` | NULL | - | Source quotation this SO was converted from, when it came from one. Together with `QtCustRel` this identifies the exact quotation revision, and a filtered unique index (`UX_SaSO_QtSource`) allows only one SO per quotation revision. |
| `Ref1` | `Ref1` | `nvarchar(50)` | NULL | - | User-defined reference field 1. |
| `Ref2` | `Ref2` | `nvarchar(50)` | NULL | - | User-defined reference field 2. |
| `Ref3` | `Ref3` | `nvarchar(50)` | NULL | - | User-defined reference field 3. |
| `Ref4` | `Ref4` | `nvarchar(50)` | NULL | - | User-defined reference field 4. |
| `Remarks` | `Remarks` | `nvarchar(500)` | NULL | - | Free-text operational/document remarks. |
| `RevisionReason` | `RevisionReason` | `nvarchar(200)` | NULL | - | Why this revision was created (not why previous was superseded). Rev 1 is null. |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SalesRep` | `SalesRep` | `nvarchar(20)` | NULL | - | Sales representative code (`SaSalesRep.SRepCode`). |
| `ShipAddress1` | `ShipAddress1` | `nvarchar(100)` | NULL | - | Shipping/delivery address 1. |
| `ShipAddress2` | `ShipAddress2` | `nvarchar(100)` | NULL | - | Shipping/delivery address 2. |
| `ShipAddress3` | `ShipAddress3` | `nvarchar(100)` | NULL | - | Shipping/delivery address 3. |
| `ShipAddress4` | `ShipAddress4` | `nvarchar(100)` | NULL | - | Shipping/delivery address 4. |
| `ShipCity` | `ShipCity` | `nvarchar(50)` | NULL | - | Ship-to city snapshot. |
| `ShipCountry` | `ShipCountry` | `nvarchar(50)` | NULL | - | Ship-to country snapshot. |
| `ShipFax` | `ShipFax` | `nvarchar(50)` | NULL | - | Ship-to fax snapshot. |
| `ShipName` | `ShipName` | `nvarchar(100)` | NULL | - | Ship-to name snapshot. |
| `ShipPostalCode` | `ShipPostalCode` | `nvarchar(20)` | NULL | - | Ship-to postal code snapshot. |
| `ShipState` | `ShipState` | `nvarchar(50)` | NULL | - | Ship-to state snapshot. |
| `ShipTel` | `ShipTel` | `nvarchar(50)` | NULL | - | Ship-to tel snapshot. |
| `SODate` | `SoDate` | `datetime2` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | Sales order date. |
| `Status` | `Status` | `nvarchar(20)` | NOT NULL | - | Current workflow or lifecycle status code. |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `Taxes` | `Taxes` | `decimal(18,2)` | NOT NULL | Def=`0` | Total tax amount on document. |
| `TotAmnt` | `TotAmnt` | `decimal(18,2)` | NOT NULL | Def=`0` | Document grand total amount including taxes. |

### SaSODetail
- **SQL Table:** `dbo.SaSODetail` | **Entity:** `ErpWeb.Model.Entities.Sales.SaSoDetail` | **Role:** Transaction Line
- **Primary Key:** `CompanyCode`, `BranchCode`, `SONo`, `CustRel`, `Line`
- **Foreign Keys:** `(CompanyCode, BranchCode, SONo, CustRel)` -> `SaSO(CompanyCode, BranchCode, SONo, CustRel)`
- **Usage:** Sales Order line items (`SaSo`) storing ordered, shipped, balance, delivered, invoiced, and written-off quantities, pricing/override metadata, tax, and line dates.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK, FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `SaSO.CompanyCode`) |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NOT NULL | PK, FK | Branch / site identifier within the company. (FK -> `SaSO.BranchCode`) |
| `SONo` | `SoNo` | `nvarchar(30)` | NOT NULL | PK, FK | Sales Order document number (`SaSO.SoNo`). (FK -> `SaSO.SONo`) |
| `CustRel` | `CustRel` | `smallint` | NOT NULL | PK, FK, Def=`0` | Document revision number (starts at 1, increments on revision; never reused). (FK -> `SaSO.CustRel`) |
| `Line` | `Line` | `smallint` | NOT NULL | PK, Def=`0` | Line. |
| `Amount` | `Amount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line gross amount before line discount/tax. |
| `BalanceQty` | `BalanceQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Balance quantity. |
| `Classification` | `Classification` | `nvarchar(50)` | NULL | - | LHDN MyInvois product/service classification code (`IvClassification.Code`). |
| `CustICode` | `CustICode` | `nvarchar(30)` | NULL | - | Customer i code. |
| `DeliveredQty` | `DeliveredQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Delivered quantity. |
| `DeliveryDate` | `DeliveryDate` | `datetime2` | NULL | - | Customer promised / requested delivery date. Planning only; not an actual. |
| `Discount` | `Discount` | `decimal(18,6)` | NOT NULL | Def=`0` | Discount. |
| `ETA` | `Eta` | `datetime2` | NULL | - | Estimated arrival at customer / port. Planning only; not an actual. |
| `ETD` | `Etd` | `datetime2` | NULL | - | Estimated departure from warehouse / factory. Planning only; not an actual. |
| `ICode` | `ICode` | `nvarchar(30)` | NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `IDesc` | `IDesc` | `nvarchar(200)` | NULL | - | Item or master record description. |
| `IDiscountType` | `IDiscountType` | `nvarchar(20)` | NULL | - | I discount type. |
| `InvoicedQty` | `InvoicedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Invoiced quantity. |
| `IsInclusive` | `IsInclusive` | `bit` | NOT NULL | Def=`False` | Flag indicating whether inclusive. |
| `ItemDiscAmount` | `ItemDiscAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Item discount amount. |
| `ItemDiscAmount1` | `ItemDiscAmount1` | `decimal(18,2)` | NOT NULL | Def=`0` | Item discount amount 1. |
| `ItemDiscount` | `ItemDiscount` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount. |
| `ItemDiscount2` | `ItemDiscount2` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 2. |
| `ItemDiscount3` | `ItemDiscount3` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 3. |
| `ItemDiscount4` | `ItemDiscount4` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 4. |
| `ItemDiscount5` | `ItemDiscount5` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 5. |
| `ItemDiscount6` | `ItemDiscount6` | `decimal(18,6)` | NOT NULL | Def=`0` | Item discount 6. |
| `ItemGLCode` | `ItemGlCode` | `nvarchar(20)` | NULL | - | Item general ledger code. |
| `LocalAmount` | `LocalAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Local amount. |
| `NetAmount` | `NetAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Line net amount after discount and excluding tax. |
| `OrderQty` | `OrderQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Order quantity. |
| `OrderType` | `OrderType` | `nvarchar(20)` | NULL | - | Order type. |
| `OriginalUnitPrice` | `OriginalUnitPrice` | `decimal(18,4)` | NULL | - | Phase 4: the price the ENGINE resolved, retained only when an operator overrode it. NULL means the line was never overridden, which is the normal case, so this column costs nothing until it is used. |
| `OverrideReason` | `OverrideReason` | `nvarchar(100)` | NULL | - | Phase 4: why the operator changed the resolved price. The service requires it whenever `OriginalUnitPrice` is set, so an unexplained price change cannot reach the ledger. |
| `PricingRef` | `PricingRef` | `nvarchar(60)` | NULL | - | The readable reference behind `PricingSource` (`PL1`, `MOQ=100`, `QTY 10-99`), so support can explain a price without a join. |
| `PricingSource` | `PricingSource` | `nvarchar(40)` | NULL | - | WHICH price source produced `UnitPrice` (plan Phase 2) â€” the persisted `SaPriceSourceTokens` value, e.g. `CUSTOMER_ITEM`. Explanatory only: the price is FROZEN at entry and is never re-derived from this. |
| `QtConsumedQty` | `QtConsumedQty` | `decimal(18,2)` | NOT NULL | Def=`0` | Quantity on the source quotation line that this SO line consumed. Written once by `SaQtService.ConvertToSoAsync` under the QT â†’ SO lock order and never mutated. Named to parallel the existing `SoConsumedQty` convention on DO / Invoice details. |
| `QtCustRel` | `QtCustRel` | `smallint` | NULL | - | Revision of `QtNo` this line was converted from. |
| `QtLine` | `QtLine` | `smallint` | NULL | - | Line number on the source quotation revision (see `QtNo`). |
| `QtNo` | `QtNo` | `nvarchar(max)` | NULL | - | Source quotation revision this line was converted from. Always stamped together with `QtLine` and `QtConsumedQty`; null for manually entered SO lines. |
| `Remarks` | `Remarks` | `nvarchar(250)` | NULL | - | Free-text operational/document remarks. |
| `SellingUOM` | `SellingUom` | `nvarchar(10)` | NULL | - | Default selling Unit of Measure (`MsUOM.UOM`). |
| `ShippedQty` | `ShippedQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Shipped quantity. |
| `StdPSize` | `StdPsize` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard psize. |
| `StdQty` | `StdQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Standard quantity. |
| `StdUOM` | `StdUom` | `nvarchar(10)` | NULL | - | Standard / base Unit of Measure (`MsUOM.UOM`). |
| `StockControl` | `StockControl` | `bit` | NOT NULL | Def=`False` | Stock control. |
| `TaxAmt` | `TaxAmt` | `decimal(18,2)` | NOT NULL | Def=`0` | Line/header tax amount. |
| `TaxGroup` | `TaxGroup` | `nvarchar(20)` | NULL | - | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `UnitPrice` | `UnitPrice` | `decimal(18,4)` | NOT NULL | Def=`0` | Unit selling or purchase price. |
| `Warehouse` | `Warehouse` | `nvarchar(20)` | NULL | - | Warehouse. |
| `WrittenOffQty` | `WrittenOffQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Quantity declared non-billable by a DO force-close (R3). Monotonic and additive â€” a second force-closed DO on the same SO line accrues further write-off. Written **only** by `SaDoService.ForceCloseOneAsync` under the DO â†’ SO lock order. Lineage comes from the CLOSED DO plus the retained SP-batch stamp â€” there is no separate write-off ledger in Phase 2. |
| `WtQty` | `WtQty` | `decimal(18,4)` | NOT NULL | Def=`0` | Weight quantity. |
| `WtUOM` | `WtUom` | `nvarchar(10)` | NULL | - | Weight unit of measure. |

### SaSOType
- **SQL Table:** `dbo.SaSOType` | **Entity:** `ErpWeb.Model.Entities.Sales.SaSOType` | **Role:** Master
- **Primary Key:** `CompanyCode`, `SOTypeCode`
- **Foreign Keys:** None
- **Usage:** Sales Order type classification master (`SOType`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `SOTypeCode` | `SOTypeCode` | `nvarchar(20)` | NOT NULL | PK | Sales order type code. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `SOTypeDesc` | `SOTypeDesc` | `nvarchar(100)` | NULL | - | Sales order type description. |

### SaSalesRep
- **SQL Table:** `dbo.SaSalesRep` | **Entity:** `ErpWeb.Model.Entities.Sales.SaSalesRep` | **Role:** Master
- **Primary Key:** `CompanyCode`, `SRepCode`
- **Foreign Keys:** None
- **Usage:** Sales representative master (`SRepCode`) with contact details and active status.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `SRepCode` | `SrepCode` | `nvarchar(20)` | NOT NULL | PK | Sales representative code (`SaSalesRep.SRepCode`). |
| `Address1` | `Address1` | `nvarchar(100)` | NULL | - | Address 1. |
| `Address2` | `Address2` | `nvarchar(100)` | NULL | - | Address 2. |
| `Address3` | `Address3` | `nvarchar(100)` | NULL | - | Address 3. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `City` | `City` | `nvarchar(50)` | NULL | - | City. |
| `CommissionRate` | `CommissionRate` | `decimal(18,6)` | NULL | - | Commission rate. |
| `Country` | `Country` | `nvarchar(50)` | NULL | - | Country. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Email` | `Email` | `nvarchar(100)` | NULL | - | Email. |
| `Active` | `IsActive` | `bit` | NULL | - | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `Mobile` | `Mobile` | `nvarchar(50)` | NULL | - | Mobile. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `PostalCode` | `PostalCode` | `nvarchar(20)` | NULL | - | Postal code. |
| `SRepName` | `SrepName` | `nvarchar(200)` | NULL | - | Sales representative name. |
| `State` | `State` | `nvarchar(50)` | NULL | - | State. |
| `Tel` | `Tel` | `nvarchar(50)` | NULL | - | Telephone number. |

### SaSalesRepTarget
- **SQL Table:** `dbo.SaSalesRepTarget` | **Entity:** `ErpWeb.Model.Entities.Sales.SaSalesRepTarget` | **Role:** Master / Analysis
- **Primary Key:** `CompanyCode`, `SRepCode`, `Year`, `Month`
- **Foreign Keys:** None
- **Usage:** Company-wide monthly sales target per `SRepCode + Year + Month` used in Sales Summary attainment analysis.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `SRepCode` | `SrepCode` | `nvarchar(20)` | NOT NULL | PK | Sales representative code (`SaSalesRep.SRepCode`). |
| `Year` | `Year` | `int` | NOT NULL | PK, Def=`0` | Calendar year of the target. Validated &gt; 0 on save. |
| `Month` | `Month` | `int` | NOT NULL | PK, Def=`0` | Calendar month of the target, 1..12. Validated on save. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `TargetAmount` | `TargetAmount` | `decimal(18,2)` | NOT NULL | Def=`0` | Monthly target amount. Validated &gt;= 0 on save; 0 is a legitimate explicit target. |

### SaShipVia
- **SQL Table:** `dbo.SaShipVia` | **Entity:** `ErpWeb.Model.Entities.Sales.SaShipVia` | **Role:** Master
- **Primary Key:** `CompanyCode`, `ShipViaCode`
- **Foreign Keys:** None
- **Usage:** Shipping carrier / method master (`ShipVia`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `ShipViaCode` | `ShipViaCode` | `nvarchar(20)` | NOT NULL | PK | Shipping/delivery via code. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `ShipViaDesc` | `ShipViaDesc` | `nvarchar(100)` | NULL | - | Shipping/delivery via description. |

### SaShippingLeadTime
- **SQL Table:** `dbo.SaShippingLeadTime` | **Entity:** `ErpWeb.Model.Entities.Sales.SaShippingLeadTime` | **Role:** Master
- **Primary Key:** `CompanyCode`, `LeadTimeCode`
- **Foreign Keys:** None
- **Usage:** Shipping lead-time reference (`Days`, `INTERNAL`/`EXTERNAL`).

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `LeadTimeCode` | `LeadTimeCode` | `nvarchar(20)` | NOT NULL | PK | Lead time code. |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `Days` | `Days` | `int` | NULL | - | Days. |
| `Active` | `IsActive` | `bit` | NOT NULL | Def=`True` | Active status flag (`1` = active, `0` = inactive). |
| `LeadTimeDesc` | `LeadTimeDesc` | `nvarchar(100)` | NULL | - | Lead time description. |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `RowVersion` | `RowVersion` | `rowversion` | NOT NULL | RowVersion/Computed | SQL Server `rowversion` optimistic concurrency token. |
| `Type` | `Type` | `nvarchar(10)` | NULL | - | Type. |

### SaTaxGroup
- **SQL Table:** `dbo.SaTaxGroup` | **Entity:** `ErpWeb.Model.Entities.Sales.SaTaxGroup` | **Role:** Master
- **Primary Key:** `CompanyCode`, `TaxGrCode`
- **Foreign Keys:** None
- **Usage:** Tax group master (`TaxGrCode`) storing tax rate, LHDN tax type, and output/input GL account codes.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `CompanyCode` | `CompanyCode` | `nvarchar(10)` | NOT NULL | PK | Tenant / company identifier (`Company.CompanyCode`). |
| `TaxGrCode` | `TaxGrCode` | `nvarchar(20)` | NOT NULL | PK | Tax group code (`SaTaxGroup.TaxGrCode`). |
| `BranchCode` | `BranchCode` | `nvarchar(10)` | NULL | - | Branch / site identifier within the company. |
| `UserID` | `CreatedBy` | `nvarchar(20)` | NULL | - | User ID that created the record (legacy audit column). |
| `Created` | `CreatedDate` | `datetime2` | NULL | - | Timestamp when the record was created. |
| `LocationCode` | `LocationCode` | `nvarchar(20)` | NULL | - | Storage bin/location code (`IvLocation`) or branch location stamp. |
| `UpdatedUID` | `ModifiedBy` | `nvarchar(20)` | NULL | - | User ID that last updated the record (legacy audit column). |
| `Updated` | `ModifiedDate` | `datetime2` | NULL | - | Timestamp when the record was last updated (legacy audit column). |
| `Percentage` | `Percentage` | `decimal(18,6)` | NOT NULL | Def=`0` | Percentage. |
| `TaxGlCode` | `TaxGlCode` | `nvarchar(20)` | NULL | - | Tax general ledger code. |
| `TaxGrDesc` | `TaxGrDesc` | `nvarchar(100)` | NULL | - | Tax goods receipt description. |
| `TaxType` | `TaxType` | `nvarchar(2)` | NULL | - | LHDN tax type for this group (IvMSCode `TAX` code, 2 characters â€” for example `06` "Not Applicable"). Blank is normalised to `06` at save time; e-Invoice lines map `TaxGrCode` through this column instead of sending the ERP group code. |

### SalesReturnCostAllocation
- **SQL Table:** `dbo.SalesReturnCostAllocation` | **Entity:** `ErpWeb.Model.Entities.Sales.SalesReturnCostAllocation` | **Role:** Ledger Bridge
- **Primary Key:** `Id`
- **Foreign Keys:** `(OriginalValuationFactId)` -> `StockValuationFact(Id)`, `(ReturnValuationFactId)` -> `StockValuationFact(Id)`, `(ReversesAllocationId)` -> `SalesReturnCostAllocation(Id)`, `(CompanyCode, BranchCode, StockPostingId)` -> `StockPosting(CompanyCode, BranchCode, Id)`
- **Usage:** Immutable allocation of a customer-return (`CR`) qty/value back to the exact outbound `StockValuationFact` (`SA_DO` or `SA_INVOICE`). Rollback appends a linked reversal row.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | FK | Branch / site identifier within the company. (FK -> `StockPosting.BranchCode`) |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | FK | Tenant / company identifier (`Company.CompanyCode`). (FK -> `StockPosting.CompanyCode`) |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `OriginalOwnerDocumentLine` | `OriginalOwnerDocumentLine` | `nvarchar(50)` | NULL | - | Original owner document line. |
| `OriginalOwnerDocumentNo` | `OriginalOwnerDocumentNo` | `nvarchar(50)` | NOT NULL | - | Original owner document number. |
| `OriginalOwnerType` | `OriginalOwnerType` | `nvarchar(40)` | NOT NULL | - | Original owner type. |
| `OriginalValuationFactId` | `OriginalValuationFactId` | `bigint` | NOT NULL | FK, Def=`0` | Original valuation fact id. (FK -> `StockValuationFact.Id`) |
| `ReturnCostingRevision` | `ReturnCostingRevision` | `int` | NOT NULL | Def=`0` | Return costing revision. |
| `ReturnDocumentLine` | `ReturnDocumentLine` | `int` | NOT NULL | Def=`0` | Return document line. |
| `ReturnDocumentNo` | `ReturnDocumentNo` | `nvarchar(50)` | NOT NULL | - | Return document number. |
| `ReturnDocumentType` | `ReturnDocumentType` | `nvarchar(40)` | NOT NULL | - | Return document type. |
| `ReturnValuationFactId` | `ReturnValuationFactId` | `bigint` | NULL | FK | Return valuation fact id. (FK -> `StockValuationFact.Id`) |
| `ReturnedBaseQty` | `ReturnedBaseQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Returned base quantity. |
| `ReturnedCostAmount` | `ReturnedCostAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Returned cost amount. |
| `ReversesAllocationId` | `ReversesAllocationId` | `bigint` | NULL | FK | Reverses allocation id. (FK -> `SalesReturnCostAllocation.Id`) |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | FK, Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. (FK -> `StockPosting.Id`) |

### SalesReturnStandardCostVariance
- **SQL Table:** `dbo.SalesReturnStandardCostVariance` | **Entity:** `ErpWeb.Model.Entities.Sales.SalesReturnStandardCostVariance` | **Role:** Ledger Evidence
- **Primary Key:** `Id`
- **Foreign Keys:** `(ReturnValuationFactId)` -> `StockValuationFact(Id)`, `(ReversesVarianceId)` -> `SalesReturnStandardCostVariance(Id)`
- **Usage:** Immutable GL/management bridge recording variance between a Standard-Cost return receipt and the original COGS basis.

| SQL Column | CLR Property | Data Type | Null | Key / Default | Description |
|---|---|---|---|---|---|
| `Id` | `Id` | `bigint` | NOT NULL | PK, Identity, Def=`0` | Surrogate primary key. |
| `BaseQty` | `BaseQty` | `decimal(19,6)` | NOT NULL | Def=`0` | Quantity normalized to the item's base/standard UOM. |
| `BranchCode` | `BranchCode` | `nvarchar(5)` | NOT NULL | - | Branch / site identifier within the company. |
| `CompanyCode` | `CompanyCode` | `nvarchar(5)` | NOT NULL | - | Tenant / company identifier (`Company.CompanyCode`). |
| `CreatedAtUtc` | `CreatedAtUtc` | `datetime2(7)` | NOT NULL | Def=`1/1/0001 12:00:00 AM` | UTC timestamp when the record was created. |
| `CreatedBy` | `CreatedBy` | `nvarchar(100)` | NOT NULL | - | User ID that created the record. |
| `CurrentStandardReceiptValue` | `CurrentStandardReceiptValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Current standard receipt value. |
| `ItemCode` | `ItemCode` | `nvarchar(30)` | NOT NULL | - | Inventory item code (`IvStockMaster.ICode`). |
| `OriginalCogsReversalValue` | `OriginalCogsReversalValue` | `decimal(19,6)` | NOT NULL | Def=`0` | Original cogs reversal value. |
| `ReturnCostingRevision` | `ReturnCostingRevision` | `int` | NOT NULL | Def=`0` | Return costing revision. |
| `ReturnDocumentLine` | `ReturnDocumentLine` | `int` | NOT NULL | Def=`0` | Return document line. |
| `ReturnDocumentNo` | `ReturnDocumentNo` | `nvarchar(50)` | NOT NULL | - | Return document number. |
| `ReturnDocumentType` | `ReturnDocumentType` | `nvarchar(30)` | NOT NULL | - | Return document type. |
| `ReturnValuationFactId` | `ReturnValuationFactId` | `bigint` | NOT NULL | FK, Def=`0` | Return valuation fact id. (FK -> `StockValuationFact.Id`) |
| `ReversesVarianceId` | `ReversesVarianceId` | `bigint` | NULL | FK | Reverses variance id. (FK -> `SalesReturnStandardCostVariance.Id`) |
| `StockPostingId` | `StockPostingId` | `bigint` | NOT NULL | Def=`0` | FK/reference to the owning V2 `StockPosting` envelope. |
| `VarianceAmount` | `VarianceAmount` | `decimal(19,6)` | NOT NULL | Def=`0` | Variance amount. |
