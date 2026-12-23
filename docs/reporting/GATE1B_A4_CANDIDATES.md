# Gate 1B A4 design candidates

Status: offline design candidates, not registered/published/assigned. Existing protected v1 bytes, hashes, defaults, schema and pins remain intact. These candidates deliberately use the current restricted profile and field schema 1 so samples can be reviewed before the additive v3/profile2 implementation. They do not constitute Gate1B completion.

Generate deterministically: `python scripts/reporting/prepare-a4-layout-candidates.py`.

Files: `layout-candidates/SA_INVOICE.A4.candidate.repx` and `PO_ORDER.A4.candidate.repx`. A4 portrait (827 x 1169 report units), 50-unit margins, company and billing/delivery blocks, payment terms, external reference, line number/item/UOM/quantity/unit price/net, description, unsigned acknowledgement. Existing server owns repeated identity/classification and final saved-value totals. No logo, external URL, SQL, user scripts or native REPX deserialization.

## Verified current field map

| Display | Invoice source in approved v1 SQL view | PO source in approved v1 SQL view | Layout field |
|---|---|---|---|
| Company / legal name | Company.CompanyName / LegalName | Same scoped company join | Header_CompanyName / Header_CompanyLegalName |
| Company address | Company.Address1 / Address2 | Same scoped company join | Header_CompanyAddress1 / Header_CompanyAddress2 |
| Billing / supplier name | SaInvoice.InvName | POOrder.VendName (BillingName is explicitly NULL) | Header_BillingName / Header_PartyName |
| Billing address | Saved invoice address fields in v1 script | POOrder.VendAddress1 / VendAddress2 | Header_BillingAddress1 / Header_BillingAddress2 |
| Delivery | Saved ShipName / ShipAddress1 / ShipAddress2 | Same saved PO fields | Header_ShipName / Header_ShipAddress1 / Header_ShipAddress2 |
| Date / terms / reference | InvDate / PayCode / PoNo through existing view contract | PODt / TermCode / QuatationNo | Header_DocumentDate / Header_PaymentTerm / Header_ExternalReference |
| Detail | Current explicit v1 detail view projection | Current explicit v1 detail view projection | LineNumber, ItemCode, DocumentUom, Quantity, UnitPrice, NetAmount, Description |
| Totals | Validated persisted header amounts | Existing PoOrderCalc sums of validated saved lines | Server-controlled gross/tax/total/currency |

The exact SQL authority and runtime drift checks remain `scripts/create-reporting-views-v1.sql` and ReportViewDataSource; candidates add no data query or fallback. Financial precision remains quantity 0.####, unit price 0.0000, net 0.00 as approved by existing parser. These are display formats, not recalculation.

## Required before activation

- Additive view/field schema: verified Company.RegistrationNo nvarchar(50), Phone nvarchar(30), Email nvarchar(100), and remaining exact saved bill/ship/terms/ref fields as required by owner. Current typed header does not expose registration/contact. Add new named views; do not edit approved v1 views.
- Restricted profile2 typography, server-created page numbers and measured wrapping/pagination; preserve profile1 parser limits/meaning. Current candidate has no page-number primitive and is not final stationery.
- Complete reviewed reporting-only v3 fresh/upgrade SQL, exact manifest checks and per-version catalogue/storage/quick settings; retain old pins/hashes, audit history and grants. Do not install candidate bytes by patching immutable records.
- Actual saved-data PDFs and content/visual approval, long/max fields and multipage checks; synthetic samples only establish design/render behavior.
- Report Management link is rendered only when management feature is enabled and live management authority permits one existing report. No menu/role permission is automatically granted. Current test user has document rights only.

Owner confirmed the printer dialog from the Gate1A viewer. Actual IIS /erpweb and comprehensive business nonmutation/race UAT remain separate evidence requirements.

## Profile2 implementation candidate

Separate `*.A4.profile2.candidate.repx` files select ProfileVersion=2 explicitly. Parser defaults remain profile1. Profile2 allows only three additional inert label properties: FontSize (8–18 points, with a minimum label-height check), Bold (boolean), Alignment (Left/Center/Right). All old bounds remain: 64 KiB, fewer than 160 descendants, at most 24 labels per band, four whitelisted band types and known direct field bindings. No raw XRPageInfo/XML font objects/events are accepted.

Renderer constructs a fixed PageFooterBand/XRPageInfo for profile2 only (`Page {0} of {1}`), and fixed Arial fonts/alignment from validated typed properties. Profile1 outputs receive no new page footer or styling.

`ReportViewDefinition.For(code,2)` describes proposed explicit v2 header/detail view names and adds CompanyRegistrationNo (50), CompanyPhone (30), CompanyEmail (100), matching verified Company configuration. `For(code)` stays v1. Only profile2 synthetic samples use field schema2 currently. The live source reader, approved SQL views, protected catalogue, store schema and pins are not switched. Actual view2 DDL, independent authority checks, v3 catalogue/storage/quick settings and fresh/upgrade SQL proofs are still required before any activation.

Management report selection now derives its available Invoice/PO choices from live management authority, and initially selects an authorized code. This does not grant rights or enable management flags.
