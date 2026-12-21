# Invoice and Purchase Order reporting — pilot data contract v1 (main)

**Owner-approved minimal sensitivity scope, 19 December 2026.** Repository baseline `56d1d866a40a99daa3af55b99ae838e32ccf7532`. This is the frozen design allowlist, not a production DTO or proof of real ERP data. Source mappings were checked against `ISaInvoiceService.cs`, `SaInvoiceService.MapDocument`, `IPoOrderService.cs`, `PoOrderService.MapDocument`, and corresponding Model configurations. No database reads or writes to an ERP installation.

## 1. Identity and access

Use live authenticated company/branch resolved by the existing server scope; invoice exact `InvNo`, PO exact `PoNo + PoRelNo`. Never infer latest revision. ACCESS, PRINT, EXPORT plus live invoice-specific VIEW_PRICE and `UserLogin.CanViewPrice`, or PO VIEW_COST, all required. Preserve existing source read/owner/approval-reader authority. Deny before materialization; only active saved documents. Invoice NEW → DRAFT, POSTED → CURRENT COPY. PO NEW → DRAFT, OPEN/RECEIVED/CLOSED → CURRENT COPY if authorized/eligible; other status including PENDING, CHECKED, CANCELLED denied. No statutory original or e-Invoice operations. Mandatory classification and actual key/revision on each page, not configurable by layout. Scope, subject and rowversions used internally for authority/concurrency checks are not layout fields.

## 2. Sales invoice (SA_INVOICE)

| Allowed source property | Type / bound | Source meaning |
|---|---|---|
| `InvNo`, `InvDate`, `Status` | string(30), DateTime, string(20) | Persisted exact invoice identity/date/status |
| `CustCode`, `CustName`, `InvName` | string(60), nullable string(200), nullable string(100) | Persisted customer/name/billing name; if existing source fallback uses current master name, read only authorized master in same snapshot; not historical original |
| `InvAddress1`–`InvAddress4`, `InvCity`, `InvState`, `InvPostalCode`, `InvCountry` | nullable strings 100 each, 50, 50, 20, 50 | Persisted billing address, no master address substitutions |
| `ShipName`, `ShipAddress1`–`ShipAddress3`, `ShipCity`, `ShipState`, `ShipPostalCode`, `ShipCountry` | nullable strings 100 each, 50, 50, 20, 50 | Persisted ship-to; invoice has **three**, not four ship address lines |
| `PayCode`, `DueDate`, `PoNo` | nullable string(20), DateTime?, nullable string(50) | Persisted payment code, due date, customer PO reference |
| `Currency`, `CurrRate` | nullable string(20), decimal(18,6) | Persisted document currency and exchange rate, no fresh exchange-rate lookup |
| `GrossAmnt`, `Taxes`, `TotAmnt` | decimal(18,2) each | Supplied persisted header amounts, not recalculated by renderer |
| Lines: `Line`, `ICode`, `IDesc` | int, string(30), nullable string(200) | Persisted line number, item code and description, ordered by line |
| Lines: `Qty`, `StdQty`, `StdUom` | decimal(18,4) each, nullable string(10) | Document quantity, standard quantity, standard UOM. Invoice entry computes standard quantity from pack conversion; do not label document Qty as standard or infer missing sale UOM. Unit price is source document price. |
| Lines: `SoNo`, `SoLine`, `CustRel`, `LinkDo`, `DoNo`, `DoLine` | strings(30), short?, short?, bool, string(30), short? | Persisted source references only. Show DO link only where LinkDo semantics qualify. Header DoNo is legacy invoice number, not source DO. No new SO/DO lookup. |
| Lines: `UnitPrice`, `Amount`, `ItemDiscount`, `ItemDiscount2`–`ItemDiscount6`, `ItemDiscAmount`, `ItemDiscAmount1` | decimal(18,4), decimal(18,2), six decimal(18,6), two decimal(18,2) | Persisted source unit price, amount and discount slots, never recompute discounts or flatten mixed values. |
| Lines: `TaxGrCode`, `TaxAmt`, `NetAmount`, `IsInclusive` | nullable string(20), decimal(18,2), decimal(18,2), bool | Persisted tax group/tax/net and tax-inclusive flag; no tax calculation. |

## 3. Purchase order (PO_ORDER)

| Allowed source property | Type / bound | Source meaning |
|---|---|---|
| `PoNo`, `PoRelNo`, `PoDate`, `Status` | string(30), short, DateTime?, string(20) | Exact persisted revision, date/status; no inferred latest |
| `VendCode`, `VendName` | nullable string(60), nullable string(200) | Persisted vendor snapshot |
| `VendAddress1`–`VendAddress4`, `VendCity`, `VendState`, `VendPostal`, `VendCountryCode` | nullable strings 100 each, 50, 50, 20, 50 | Persisted vendor address |
| `ShipName`, `ShipAddress1`–`ShipAddress4`, `ShipCity`, `ShipState`, `ShipPostal`, `ShipCountryCode` | nullable strings 100 each, 50, 50, 20, 50 | Persisted ship-to address |
| `TermCode`, `BuyingTerm`, `QuatationNo` | nullable strings(20), (20), (50) | Persisted terms and quotation reference (existing spelling) |
| `CurCode`, `Gross`, `Taxes`, `Total` | nullable string(20), decimal amounts at money presentation precision 2 | Existing `PoOrderService.MapDocument` calls `PoOrderCalc.SumTotals` over persisted line NetAmount/TaxAmount. Reuse existing calculation if isolated projection needed; no renderer sum, no replacement financial logic. Do not equate `TaxAmount` header field to `Taxes` calculation by assumption. |
| Lines: `Line`, `ICode`, `IDesc`, `PoDesc` | short, nullable strings(30), (200), (200) | Persisted line/item/order description |
| Lines: `PoPurQty`, `PurchaseUom`, `PoQty`, `StdUom` | decimal(18,4), nullable string(10), decimal(18,4), nullable string(10) | Purchased quantity and purchase UOM; standard quantity and standard UOM. Source purchase price relates to purchase quantity. Never mix/sum unlike units. |
| Lines: `EtaDate`, `PrNo`, `PrLineNo`, `VendorPartNo` | DateTime?, nullable string(30), short?, nullable string(50) | Persisted expected arrival and PR/vendor references; no new lookup |
| Lines: `CurCode`, `PoUnitPrice`, `Amount`, `Discount`, `ItemDiscount`, `ItemDiscount1`, `DiscountType`, `DiscountType1` | nullable string(20), decimal(18,4), decimal(18,2), three decimal(18,6), two nullable strings(20) | Source currency, price, amount and discount slots/types; preserve semantics, no new computation |
| Lines: `TaxGroup`, `TaxAmount`, `NetAmount`, `IsInclusive` | nullable string(20), decimal(18,2), decimal(18,2), bool | Persisted tax and net amounts, no recomputation |

## 4. Both documents: branding, exclusions, source consistency

Current authorized company master only: `Company.CompanyName` (100), `LegalName` (150?), `RegistrationNo` (50?, only verified business registration; if kind uncertain, omit, never substitute identity/TIN), `Address1`–`Address3` (100? each), `City`/`State`/`Country` (50?), `PostCode` (20?). All strings retain nullability; actual `LegalName`, addresses and registration are nullable, company name required. CompanyCode is server scope lookup, not client-selectable. No `LogoUrl` fetch and no image uploads until separate review. No personal contacts (telephone/fax/email), TIN or identity/reg-type fields, e-Invoice payload/status, account/cost/stock/receive/balance/posting fields, price provenance, user identifiers, arbitrary reference slots/free-text remarks, extension fields or arbitrary DTO graph. `CustPo` from live SO lookup excluded initially; meaningful existing persisted references remain. Optional local amounts and derived editor flags deferred. No empty substitution or silent text truncation; preserve null vs zero. Approved fields are maximum set, not requirement to print all in each format; source identifiers, mandatory classification and monetary totals cannot be hidden in the full pilot.

On actual SQL Server, bounded read-only SNAPSHOT materialization (tested synthetically) for scope, source authority, header/lines and required company/name reads. All related reads must participate in same database transaction or verified equivalent consistent read. Recheck current rights before materialization and before delivering bytes; if underlying DB option is off, source seam cannot participate or read authorization cannot be resolved, fail closed and seek approval for a reporting-only read change. No automatically enabling database isolation, no NOLOCK, no locks during report rendering, and no posting mutation. Approval-reader exceptions and user-specific visibility must be verified against actual ERP fixture in Phase 2. No actual customer grants or database changes in Gate 0.

Synthetic examples: MYR `INV-DEMO-001`, supplied net/amount/tax/total values; `PO-DEMO-001` exact revisions 1/2 with different scoped data. For acceptance compare persisted source, PO existing total calculation and output field-by-field at actual precision; test null, zero, discount types, tax inclusion, foreign currency, long descriptions, multipage, revision, state and authorization. The existing source DTOs and calculations remain unchanged; no report-side sales/costing/quantity logic.
