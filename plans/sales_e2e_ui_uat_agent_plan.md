# Sales, Production & Customer Return — End-to-End UI UAT Plan (AI Agent Executable)

> **Purpose:** Machine-friendly, step-by-step browser UI UAT specification for an AI testing agent (e.g., Antigravity Browser Agent / Playwright Agent) to validate five end-to-end ERP transaction flows in `ErpWeb` (`productionv2`).
>
> **Scope of Flows:**
> 1. **Flow 1:** Sales Order (SO) → Delivery Order (DO) → Sales Invoice (INV) → Credit Note (CN) & Debit Note (DN)
> 2. **Flow 2:** Sales Order (SO) → Sales Invoice (INV, direct without DO) → Credit Note (CN) & Debit Note (DN)
> 3. **Flow 3:** Standalone Sales Invoice (INV) → Credit Note (CN) & Debit Note (DN)
> 4. **Flow 4:** Sales Order (SO) → Delivery Request (DR) → Production Work Order (WO)
> 5. **Flow 5:** Sales Invoice (INV) → Customer Return (Inventory Stock Return)

---

## 1. AI Agent Execution Contract

### 1.1 Environment & Access Prerequisites
Before starting Flow 1, verify and record the test environment pins:

| Pin | Expected / Record Value |
|---|---|
| Base URL | `http://localhost:5000` (or target UAT URL) |
| Tenant (Company / Branch) | e.g., `DEMO` / active branch |
| Operator Account | User with `Access`, `Add`, `Edit`, `Delete`, `Post`, `Rollback`, `Approve`, `Cancel` on: Sales Order, Delivery Order, Sales Invoice, Credit Note, Debit Note, Delivery Request, Production Work Order, Inventory Stock Return, and Inquiry screens |
| Open Accounting / Inventory Period | Transaction date (`Today`) must be inside an open Inventory & Sales period |

### 1.2 Master Data & Stock Prerequisites
The AI agent **must confirm** (or prepare before running) the following master data exists in the target tenant:

| Alias | Requirement | Used In |
|---|---|---|
| `CUST_A` | Active Customer with complete Billing Address (`Bill name`, `Address 1`, `City`, `Postal`, `Country`, and `Tel` or `Email`), valid Currency + FX Rate (`CurrRateValid`), Payment Term, Tax Group (if taxable), Salesman, and configured AR/Selling GL | Flows 1, 2, 3, 4, 5 |
| `ITEM_STOCK` | Active **stock-controlled** item with sufficient available on-hand quantity (recommend `>= 30` units) in `WH_MAIN` / `LOC_MAIN` (and valid Lot/Expiry if `LotControl = true`) + Selling GL / Price | Flows 1, 2, 3, 5 |
| `ITEM_FG` | Active **manufactured finished good** with at least one **ACTIVE Product Definition / BOM** (and valid routing/work centre/machine setup for Work Order creation & release) | Flow 4 |
| `GL_ADJ` | Valid active Selling/Adjustment GL code for Credit Note / Debit Note lines | Flows 1, 2, 3 |
| `WH_MAIN` | Active Warehouse (and Location if warehouse enforces locations) | Flows 1, 2, 3, 4, 5 |

### 1.3 Agent Execution Rules
1. **Live DOM / SignalR Wait:** `ErpWeb` is a DevExpress Blazor Server app. After clicking any save, source-copy, allocation, post, or release button, wait for spinner/submitting state (`Saving…`, `Posting…`, `Sending…`) to clear and verify the resulting toast (`role="status"` / `role="alert"`), URL change, and status badge.
2. **No Invented Document Numbers:** Capture every auto-generated document number (`SO#`, `DO#`, `INV#`, `CN#`, `DN#`, `DR#`, `WO#`, `SR Batch#`) into the **Section 8 Document Run Ledger** immediately after save.
3. **Stock Allocation Distinction (Critical):**
   - **DO with stock-controlled items:** Requires `ALLOCATE STOCK` before `POST DELIVERY ORDER`.
   - **Invoice from Posted DO (Flow 1):** DO already shipped stock (`LinkDo = true`); Invoice goes straight to `POST INVOICE` (no second stock allocation).
   - **Invoice from SO (Flow 2) or Manual Invoice (Flow 3) with stock-controlled items:** Requires `ALLOCATE STOCK` on the Invoice before `POST INVOICE`.
4. **Credit Note vs Debit Note UI Behavior (Verified Against Codebase):**
   - **Credit Note (`/sales/credit-notes/new`):** Supports `Invoice no.` + icon button `Copy from invoice` (enabled once Customer is selected; opens `"Copy from invoice"` popup of `POSTED` invoices; **double-click** an invoice row to copy lines and link `InvNo`). Also has `Return stock` checkbox (editable only when `Lines.Count == 0`).
   - **Debit Note (`/sales/debit-notes/new`):** Does **not** expose `Invoice no.`, `Copy from invoice`, or `Return stock` (`ReturnStock` is forced `false`). Link the source invoice via `Ref no.` (and `DO no.` if applicable) and add debit line(s) manually via `Add item`.
   - **Posting CN/DN:** Save on the entry screen (`NEW`), then navigate to `/sales/credit-notes` or `/sales/debit-notes`, select the row, and click toolbar `POST`.
5. **Customer Return Route & Terminology:**
   - Customer Return is hosted at `/inventory/stock-return` (UI page title: **Stock Return**; Transaction/Costing type: **Customer Return**).
   - Each line requires `Source invoice *` (a `POSTED` Sales Invoice number) and `Source invoice line *` (`1..N`) for a stock-controlled item.
   - To avoid exhausting returnable quantity in Flow 5, keep `Return stock` **unchecked** on financial CNs in Flows 1–3, or use a dedicated posted invoice `{INV5}` for Flow 5.
6. **Verdict Criteria:**
   - `PASS`: All expected UI states, toasts, status badges, totals, Document Flow links, and inquiry checks match.
   - `FAIL`: Wrong status transition, missing/broken UI control, unexpected validation/server error, wrong quantity/amount/stock movement, or unhandled console/circuit error.
   - `BLOCKED`: Missing prerequisite master data, zero stock, closed period, or missing user permission. Record exact blocker and do not fabricate data silently unless explicitly permitted.
7. **Evidence Capture:** For every failed case and every terminal milestone (Posted DO, Posted INV, Posted CN/DN, Released WO, Posted Customer Return), capture: URL, visible status badge, toast text, Document Flow panel content, and screenshot.

---

## 2. Route & Screen Reference Map

| Document / Screen | List Route | Entry / View Route | Primary Lifecycle Action(s) |
|---|---|---|---|
| Sales Order (SO) | `/sales/sales-orders` | `/sales/sales-orders/{new\|edit\|view}/{SoNo}` | Save (`NEW`) → Next Action: `Create delivery order` |
| Delivery Order (DO) | `/sales/delivery-orders` | `/sales/delivery-orders/{new\|edit\|view}/{DoNo}` | Save (`NEW`) → `ALLOCATE STOCK` → `POST DELIVERY ORDER` (or List `POST`) → Next Action: `CREATE INVOICE` |
| Sales Invoice (INV) | `/sales/invoices` | `/sales/invoices/{new\|edit\|view}/{InvNo}` | Save (`NEW`) → (`ALLOCATE STOCK` if direct/manual stock line) → `POST INVOICE` (or List `POST`) |
| Credit Note (CN) | `/sales/credit-notes` | `/sales/credit-notes/{new\|edit\|view}/{DocNo}` | Copy from invoice / Add item → Save (`NEW`) → List `POST` (`POSTED`) |
| Debit Note (DN) | `/sales/debit-notes` | `/sales/debit-notes/{new\|edit\|view}/{DocNo}` | Add item → Save (`NEW`) → List `POST` (`POSTED`) |
| Delivery Request (DR) | `/sales/delivery-requests` | `/sales/delivery-requests/{new\|edit\|view}/{Uid}` | `Add SO line` → `Save Draft` (`DRAFT`) → `Release` (`RELEASED`) → `Create draft Work Order` |
| Work Order (WO) | `/planning/work-orders` | `/planning/work-orders/{new\|edit\|view}/{WorkOrderNo}` | `Save draft` (`DRAFT`) → `Send to production` (`RELEASED`) |
| Customer Return (Stock Return) | `/inventory/stock-return` | `/inventory/stock-return/{new\|edit\|view}/{BatchNo}` | `Add item` (with `Source invoice *` + `Source invoice line *`) → `Save` (`NEW`) → List `POST` (`POSTED`) |
| Verification Inquiries | — | `/sales/inquiry/so-outstanding`, `/sales/inquiry/do-status`, `/sales/inquiry/invoice`, `/sales/inquiry/credit-debit-notes`, `/inventory/trx-inquiry`, `/inventory/stock-card`, `/inventory/stock-summary` | Read-only verification |

---

## 3. Flow 1: SO → DO → Sales Invoice → Credit Note (CN) & Debit Note (DN)

**Goal:** Verify the full standard order-to-cash fulfillment chain where stock is shipped on the DO, billed on the Invoice without re-allocating stock, and adjusted via both a Credit Note and a Debit Note.

### `UAT-F1-01` — Create & Save Sales Order (`{SO1}`)
- **Route:** `/sales/sales-orders/new`
- **Steps:**
  1. Select Customer `CUST_A`. Confirm currency/rate, billing address, shipping address, payment term, tax group (if taxable), and salesman default cleanly.
  2. Fill required `Customer PO` (e.g., `UAT-PO-F1-01`).
  3. Click `Add item`. Select `ITEM_STOCK`, set `Qty` = `10`, verify unit price resolves (or set valid price + override reason if required), confirm line calculation preview, and click `Add item`.
  4. Click `Save`.
- **Expected Results:**
  - Success toast shown; URL changes to `/sales/sales-orders/edit/{SO1}` (or view). Record `{SO1}`.
  - Status badge displays `NEW`; extra status shows `Fulfill NONE · Bill NONE`.
  - Next Action bar appears with button `Create delivery order`.

### `UAT-F1-02` — Create Delivery Order from SO (`{DO1}`)
- **Route:** Triggered from `{SO1}` via Next Action `Create delivery order` → `/sales/delivery-orders/new?sourceSo={SO1}` (Alternate: `/sales/delivery-orders/new` → click `FIND SALES ORDER` → select `{SO1}`).
- **Steps:**
  1. Verify `{SO1}` customer, terms, addresses, and line (`ITEM_STOCK`, Qty `10`) are preloaded/selectable from the SO source picker. Select line 1 with full qty `10` (or partial `6` if testing partial, recommend `10` for clean full flow).
  2. Verify line commercial values (unit price, discount, tax group) match `{SO1}`.
  3. Click `Save`.
- **Expected Results:**
  - `{DO1}` is created with status `NEW`. Record `{DO1}`.
  - Warning/Next Action bar prompts `ALLOCATE STOCK` (because `ITEM_STOCK` is stock-controlled and not yet allocated).
  - Document Flow panel shows `Fed by`: `{SO1}`.

### `UAT-F1-03` — Allocate Stock & Post Delivery Order (`{DO1}`)
- **Route:** `/sales/delivery-orders/edit/{DO1}`
- **Steps:**
  1. Record initial on-hand stock of `ITEM_STOCK` in `WH_MAIN` (via `/inventory/stock-summary` or shipment availability display).
  2. Click Next Action `ALLOCATE STOCK` to open the DO Shipment Editor.
  3. Allocate qty `10` from `WH_MAIN` / `LOC_MAIN` (and valid lot if lot-controlled). Save/apply shipment allocation.
  4. Confirm Next Action bar updates to `POST DELIVERY ORDER`.
  5. Click `POST DELIVERY ORDER` and confirm the confirmation popup.
- **Expected Results:**
  - `{DO1}` transitions to status `POSTED` and switches to read-only view (`/sales/delivery-orders/view/{DO1}`).
  - Next Action bar now shows `CREATE INVOICE` with hint `"Create an invoice from the posted delivery order's remaining billable lines."`
  - Opening `/sales/sales-orders/view/{SO1}` shows `Fulfill` updated (`SHIPPED` / `FULL`) and Document Flow `Fed into`: `{DO1}`.
  - `/inventory/trx-inquiry` records outbound shipment of `-10` for `ITEM_STOCK` linked to `{DO1}`.

### `UAT-F1-04` — Create & Post Sales Invoice from Posted DO (`{INV1}`)
- **Route:** Click Next Action `CREATE INVOICE` on `{DO1}` → `/sales/invoices/new?sourceDo={DO1}` (Alternate: `/sales/invoices/new` → `FROM DELIVERY ORDER` → select `{DO1}`).
- **Steps:**
  1. Verify `{DO1}` line (`ITEM_STOCK`, Qty `10`) loads with matching commercial pricing, discounts, tax group, and `DO no.` populated.
  2. Verify required Billing fields (`Bill name`, `Address 1`, `City`, `Postal`, `Country`, and `Tel` or `Email`) and `Salesman` are populated.
  3. Click `Save`.
  4. Verify Next Action bar goes **directly to `POST INVOICE`** (must **NOT** ask for `ALLOCATE STOCK` since DO lines are already fulfilled).
  5. Click `POST INVOICE` and confirm.
- **Expected Results:**
  - `{INV1}` transitions from `NEW` → `POSTED`. Record `{INV1}` and exact `Total incl. tax` (`{INV1_TOTAL}`).
  - Document Flow panel on `{INV1}` shows `Fed by` `{DO1}` (and upstream `{SO1}`).
  - No duplicate outbound stock deduction is created in `/inventory/trx-inquiry` (stock was already deducted on `{DO1}`).
  - `{SO1}` Billing status updates to billed/closed as applicable; `/sales/inquiry/do-status` reflects `{DO1}` invoiced.

### `UAT-F1-05A` — Create & Post Credit Note (CN) from `{INV1}` (`{CN1}`)
- **Route:** `/sales/credit-notes/new`
- **Steps:**
  1. Select Customer `CUST_A`. Verify `Copy from invoice` button (next to `Invoice no.` under `References → Source / dept`) becomes enabled.
  2. Keep `Return stock` **unchecked** (financial credit note).
  3. Click `Copy from invoice` (`fa-copy` icon). In the `"Copy from invoice"` popup, locate `{INV1}` and **double-click** the row.
  4. Verify toast `"Copied N line(s) from invoice {INV1}. Review and save to confirm."`, `Invoice no.` = `{INV1}`, and line details match `{INV1}`.
  5. Edit line 1 (click edit pencil) to a partial credit (e.g., `Qty = 2`, verify `GL code *` is populated) → click `Update item`.
  6. Verify `Salesman *` is selected and click `Save`. Record `{CN1}`.
  7. Navigate to `/sales/credit-notes`, search `{CN1}`, select the row, click toolbar `POST`, and confirm `Post`.
- **Expected Results:**
  - `{CN1}` status transitions `NEW` → `POSTED`.
  - Opening `/sales/credit-notes/view/{CN1}` shows `Invoice no.` = `{INV1}`, `Status` = `POSTED`, and Document Flow `Fed by` `{INV1}`.
  - `/sales/inquiry/credit-debit-notes` lists `{CN1}` as `POSTED`.
  - No stock return movement in `/inventory/trx-inquiry` (because `Return stock` was unchecked).

### `UAT-F1-05B` — Create & Post Debit Note (DN) for `{INV1}` (`{DN1}`)
- **Route:** `/sales/debit-notes/new`
- **Steps:**
  1. Confirm page heading is `"New debit note"` and verify `Return stock` checkbox and `Copy from invoice` button are **NOT rendered**.
  2. Select Customer `CUST_A` and `Salesman *`.
  3. Under `References`, enter `Ref no.` = `{INV1}` and `DO no.` = `{DO1}`.
  4. Click `Add item`. Select `ITEM_STOCK` (or charge item), set `Qty = 1`, `Unit price` (e.g., `10.00`, enter override reason if prompted), ensure `GL code *` = `GL_ADJ` → click `Add item`.
  5. Click `Save`. Record `{DN1}`.
  6. Navigate to `/sales/debit-notes`, search `{DN1}`, select the row, click toolbar `POST`, and confirm `Post`.
- **Expected Results:**
  - `{DN1}` status transitions `NEW` → `POSTED`.
  - Opening `/sales/debit-notes/view/{DN1}` shows `POSTED` read-only view with `Ref no.` = `{INV1}` and `DO no.` = `{DO1}`.
  - `/sales/inquiry/credit-debit-notes` lists `{DN1}` as `POSTED`.

### `UAT-F1-06` — Flow 1 Guardrail Checks (Negative)
- **Steps & Expected:**
  1. Open `/sales/delivery-orders/edit/{DO1}` and `/sales/invoices/edit/{INV1}` directly by URL → verify app redirects or locks document in read-only view (cannot modify `POSTED` documents).
  2. Create a second CN referencing `{INV1}` with qty/amount **exceeding** `{INV1}` remaining credit balance (`Qty > 8` or `Amount > remaining`) and click `Save` → verify server rejects save with clear validation error and does not persist.

---

## 4. Flow 2: SO → Sales Invoice (Direct, Without DO) → Credit Note (CN) & Debit Note (DN)

**Goal:** Verify direct SO-to-Invoice billing bypassing Delivery Order, ensuring the Invoice performs stock allocation itself before posting, then verify CN & DN against that Invoice.

### `UAT-F2-01` — Create & Save Sales Order (`{SO2}`)
- **Route:** `/sales/sales-orders/new`
- **Steps:**
  1. Select Customer `CUST_A`, enter `Customer PO` = `UAT-PO-F2-01`.
  2. Click `Add item` → `ITEM_STOCK`, `Qty = 5` → `Add item`.
  3. Click `Save`. Record `{SO2}`.
- **Expected Results:**
  - `{SO2}` saved with status `NEW`, `Fulfill NONE · Bill NONE`.

### `UAT-F2-02` — Create Sales Invoice Directly from SO (`{INV2}`)
- **Route:** `/sales/invoices/new`
- **Steps:**
  1. In the `SOURCE` card, click `FROM SALES ORDER` (Alternate direct URL: `/sales/invoices/new?sourceSo={SO2}`).
  2. In the `"From Sales Order"` lookup popup, search `{SO2}` and select line 1 (`ITEM_STOCK`, Qty `5`).
  3. Confirm `DO no.` is blank, customer & billing fields populate, and line pricing matches `{SO2}`.
  4. Click `Save`. Record `{INV2}`.
- **Expected Results:**
  - `{INV2}` saved with status `NEW`.
  - Next Action bar displays **`ALLOCATE STOCK`** (hint: `"Allocate stock for direct stock lines before posting. Delivery Order lines are already fulfilled."`).
  - `POST INVOICE` is NOT offered until stock allocation is completed.

### `UAT-F2-03` — Allocate Stock & Post Direct Invoice (`{INV2}`)
- **Route:** `/sales/invoices/edit/{INV2}`
- **Steps:**
  1. Click Next Action `ALLOCATE STOCK` (opens Shipment Editor `SpShipmentEditor`).
  2. Allocate Qty `5` of `ITEM_STOCK` from `WH_MAIN` / `LOC_MAIN` (and valid Lot if lot-controlled) and save allocation.
  3. Verify Next Action bar updates to `POST INVOICE`.
  4. Click `POST INVOICE` and confirm.
- **Expected Results:**
  - `{INV2}` transitions to `POSTED`.
  - Document Flow panel on `{INV2}` shows `Fed by` `{SO2}` (and no DO).
  - `/inventory/trx-inquiry` records outbound shipment `-5` for `ITEM_STOCK` tied to `{INV2}`.
  - `{SO2}` shows updated Fulfillment and Billing statuses; attempting to create a DO or another Invoice from `{SO2}` shows `0` remaining open qty.

### `UAT-F2-04A` — Create & Post Credit Note (CN) from `{INV2}` (`{CN2}`)
- **Route:** `/sales/credit-notes/new`
- **Steps:**
  1. Select Customer `CUST_A`.
  2. *(Optional Stock-Return CN Variant)*: Keep `Return stock` **unchecked** for standard financial CN (or test a second CN `{CN2_STK}` with `Return stock` **checked** for Qty `1` + Warehouse `WH_MAIN` to confirm stock-returning CN posts a stock-in movement).
  3. Click `Copy from invoice` → double-click `{INV2}`.
  4. Adjust line 1 to `Qty = 1` → `Update item` → `Save`. Record `{CN2}`.
  5. Go to `/sales/credit-notes`, select `{CN2}`, click `POST`, confirm.
- **Expected Results:**
  - `{CN2}` status = `POSTED`; Document Flow links `Fed by` `{INV2}`.

### `UAT-F2-04B` — Create & Post Debit Note (DN) for `{INV2}` (`{DN2}`)
- **Route:** `/sales/debit-notes/new`
- **Steps:**
  1. Select Customer `CUST_A`, `Salesman *`, set `Ref no.` = `{INV2}`.
  2. Click `Add item`, enter adjustment line (`Qty = 1`, `Unit price = 5.00`, `GL code *` = `GL_ADJ`) → `Add item` → `Save`. Record `{DN2}`.
  3. Go to `/sales/debit-notes`, select `{DN2}`, click `POST`, confirm.
- **Expected Results:**
  - `{DN2}` status = `POSTED` and visible in `/sales/inquiry/credit-debit-notes`.

---

## 5. Flow 3: Standalone Sales Invoice (Manual) → Credit Note (CN) & Debit Note (DN)

**Goal:** Verify a manual standalone Sales Invoice (no SO, no DO) through allocation, posting, and downstream CN/DN creation.

### `UAT-F3-01` — Create & Save Manual Sales Invoice (`{INV3}`)
- **Route:** `/sales/invoices/new`
- **Steps:**
  1. In the `SOURCE` card, click `MANUAL INVOICE`.
  2. Select Customer `CUST_A`. Verify billing fields (`Bill name`, `Address 1`, `City`, `Postal`, `Country`, `Tel` or `Email`), `Payment term`, and `Salesman` populate.
  3. Click `Add item` → select `ITEM_STOCK`, `Qty = 4`, confirm price & net/tax/amount preview → `Add item`.
  4. Click `Save`. Record `{INV3}`.
- **Expected Results:**
  - `{INV3}` saved as `NEW`.
  - Document Flow panel shows no upstream SO/DO.

### `UAT-F3-02` — Negative Check (Unposted Invoice Hidden in CN Picker) + Allocate & Post `{INV3}`
- **Steps:**
  1. Before posting `{INV3}`, open `/sales/credit-notes/new`, select `CUST_A`, click `Copy from invoice` → verify `{INV3}` (`NEW`) is **NOT listed** in `"Copy from invoice"` popup. Close without saving.
  2. Return to `/sales/invoices/edit/{INV3}`.
  3. Click `ALLOCATE STOCK`, allocate Qty `4` of `ITEM_STOCK` from `WH_MAIN`, save allocation.
  4. Click `POST INVOICE` and confirm.
- **Expected Results:**
  - `{INV3}` transitions to `POSTED`.
  - `/inventory/trx-inquiry` records outbound `-4` for `ITEM_STOCK`.
  - `/sales/inquiry/invoice` lists `{INV3}` with status `POSTED`.

### `UAT-F3-03A` — Create & Post Credit Note (CN) from `{INV3}` (`{CN3}`)
- **Route:** `/sales/credit-notes/new`
- **Steps:**
  1. Select `CUST_A`, keep `Return stock` unchecked.
  2. Click `Copy from invoice` → verify `{INV3}` NOW appears → double-click `{INV3}`.
  3. Adjust line 1 to `Qty = 1` → `Update item` → `Save`. Record `{CN3}`.
  4. Go to `/sales/credit-notes`, select `{CN3}`, click `POST`, confirm.
- **Expected Results:**
  - `{CN3}` status = `POSTED`; Document Flow shows `Fed by` `{INV3}` and `{INV3}` view shows `Fed into` `{CN3}`.

### `UAT-F3-03B` — Create & Post Debit Note (DN) for `{INV3}` (`{DN3}`)
- **Route:** `/sales/debit-notes/new`
- **Steps:**
  1. Select `CUST_A`, `Salesman *`, set `Ref no.` = `{INV3}`.
  2. Click `Add item`, enter adjustment line (`Qty = 1`, `Unit price = 15.00`, `GL code *` = `GL_ADJ`) → `Add item` → `Save`. Record `{DN3}`.
  3. Go to `/sales/debit-notes`, select `{DN3}`, click `POST`, confirm.
- **Expected Results:**
  - `{DN3}` status = `POSTED`; `/sales/inquiry/credit-debit-notes` reflects both `{CN3}` and `{DN3}`.

---

## 6. Flow 4: SO → Delivery Request → Work Order

**Goal:** Verify sales demand handoff from a Sales Order line into a Delivery Request, release to production, and traceable Work Order creation and release.

### `UAT-F4-01` — Create & Save Sales Order for Manufactured Item (`{SO4}`)
- **Route:** `/sales/sales-orders/new`
- **Steps:**
  1. Select Customer `CUST_A`, enter `Customer PO` = `UAT-PO-F4-01`.
  2. Click `Add item` → select `ITEM_FG` (must have an **ACTIVE Product Definition / BOM**), set `Qty = 20` → `Add item`.
  3. Click `Save`. Record `{SO4}` (and note Revision `CustRel`, typically `0`).
- **Expected Results:**
  - `{SO4}` saved with status `NEW`.

### `UAT-F4-02` — Create Draft Delivery Request from `{SO4}` (`{DR4}`)
- **Route:** `/sales/delivery-requests/new`
- **Steps:**
  1. Under `Sales Order demand sources`, click `Add SO line`.
  2. In the `"Select current SO demand"` popup, search for `{SO4}`.
  3. Click `Add` on `{SO4}` line 1 (`ITEM_FG`, Qty `20`).
  4. Verify header auto-populates: `Product` = `ITEM_FG`, `Production UOM`, `Product definition` (select ACTIVE definition if multiple exist), `Warehouse`, `Requested` KPI = `20.0000`.
  5. Set `Required date *` (today or future date, e.g., `Today + 7 days`), `Priority` = `Normal`, `Remark` = `UAT Flow 4`.
  6. Click `Save Draft`.
- **Expected Results:**
  - Redirects to `/sales/delivery-requests/view/{DR4_UID}`. Record `{DR4}` (Request No.) and `{DR4_UID}`.
  - Status badge shows `DRAFT`; SO demand source row displays clickable link `{SO4} / Rev {CustRel} / Line 1`.
  - Footer buttons include `Close`, `Edit`, `Release`, `Cancel Delivery Request`, `Delete Draft`.
  - `Create draft Work Order` is **NOT** yet available while status is `DRAFT`.

### `UAT-F4-03` — Release Delivery Request to Production (`{DR4}`)
- **Route:** `/sales/delivery-requests/view/{DR4_UID}`
- **Steps:**
  1. Click `Release`.
  2. In confirmation dialog (`"Release this Delivery Request to production?"`), click `Release`.
- **Expected Results:**
  - Status badge transitions `DRAFT` → `RELEASED`.
  - `Edit` and `Delete Draft` buttons are no longer shown.
  - `Refresh fulfilment` button is enabled.
  - `Production Work Order` section now displays the Work Order creation controls and `Create draft Work Order` button (assuming `UnplannedQty > 0`).
  - Audit trail records the release event.

### `UAT-F4-04` — Create Draft Work Order from Delivery Request (`{WO4}`)
- **Route:** `/sales/delivery-requests/view/{DR4_UID}`
- **Steps:**
  1. In the `Production Work Order` section, verify default `WorkOrderQty` (e.g., set partial qty `12` to also verify remaining `8` in `UAT-F4-06`, or full `20`), and set valid Start & Completion dates.
  2. Click `Create draft Work Order`.
- **Expected Results:**
  - App navigates directly to `/planning/work-orders/edit/{WO4}`. Record `{WO4}`.
  - Product = `ITEM_FG`, Planned Qty = `12` (or `20`), Source Reference is locked to `{DR4}` (read-only), and Work Steps & Materials load from the ACTIVE Product Definition.
  - Clicking `Save draft` succeeds with status `DRAFT`.

### `UAT-F4-05` — Release Work Order & Verify Two-Way Traceability
- **Route:** `/planning/work-orders/edit/{WO4}`
- **Steps:**
  1. Review `"Production plan"` (work steps, machines, materials) and verify no blocking validation alerts remain under `"Before you continue"`.
  2. Trigger Work Order release → in popup `"Send this work order to production?"`, click `Send to production`.
  3. Confirm `{WO4}` transitions to view mode (`/planning/work-orders/view/{WO4}`) with released status.
  4. Verify clickable navigation links from `{WO4}` back to `{DR4}` and `{SO4}`.
  5. Navigate back to `/sales/delivery-requests/view/{DR4_UID}` and click `Refresh fulfilment`.
- **Expected Results:**
  - `{DR4}` fulfilment progress bar updates: `Outstanding WO supply` = `12.0000` (or `20.0000`), `Production unplanned` decreases by `{WO4}` qty (`8.0000` or `0.0000`), and status reflects `IN_PRODUCTION` / `RELEASED` with `{WO4}` listed in the `Production Work Order` grid.
  - Clicking `{WO4}` in the DR grid navigates to `/planning/work-orders/view/{WO4}`.
  - Opening `/sales/sales-orders/view/{SO4}` shows linked Delivery Request traceability and locks customer editing (`CanEditCustomer = false`).

### `UAT-F4-06` — Alternate Entry Path (`From delivery request`) & Cancellation Guardrail
- **Steps & Expected:**
  1. *(If partial qty `12` of `20` was used in `UAT-F4-04`)*: Navigate to `/planning/work-orders/new` → click `From delivery request` → search and select `{DR4}` → verify remaining unplanned qty (`8`) loads → click `Save draft` (`{WO4_B}`) → verify `{DR4}` now lists both `{WO4}` and `{WO4_B}` and `Production unplanned` = `0.0000`.
  2. On `/sales/delivery-requests/view/{DR4_UID}`, click `Cancel Delivery Request` and confirm → verify server **rejects** cancellation while an active/released Work Order exists against `{DR4}`.

---

## 7. Flow 5: Sales Invoice → Customer Return (Inventory Stock Return)

**Goal:** Verify returning stock-controlled goods from a posted Sales Invoice through `/inventory/stock-return`, confirming quantity guardrails, cost restoration from the original sale, stock ledger updates, and optional rollback.

### `UAT-F5-01` — Prepare Posted Sales Invoice Baseline (`{INV5}`)
- **Route:** `/sales/invoices/new` (recommended: create a dedicated clean invoice so returnable quantity is unencumbered; alternatively reuse `{INV1}`/`{INV2}`/`{INV3}` only if zero stock was returned via CN)
- **Steps:**
  1. Create a `MANUAL INVOICE` for `CUST_A` with line 1 = `ITEM_STOCK`, `Qty = 5`. Save (`NEW`).
  2. Click `ALLOCATE STOCK`, allocate Qty `5` from `WH_MAIN` / `LOC_MAIN` (record allocated Lot if lot-controlled), save allocation.
  3. Click `POST INVOICE` and confirm. Record `{INV5}` and Line `1`.
  4. Open `/inventory/stock-summary` (or `/inventory/stock-card`) and record post-sale on-hand quantity `Q_BEFORE_RET` for `ITEM_STOCK` in `WH_MAIN`.
- **Expected Results:**
  - `{INV5}` is `POSTED` with line 1 (`ITEM_STOCK`, Qty `5`).

### `UAT-F5-02` — Create & Save Draft Customer Return (`{SR5}`)
- **Route:** `/inventory/stock-return/new`
- **Steps:**
  1. Verify header: `Transaction date *` = today, `Status` = `NEW`, KPI text shows `"Inventory cost: Restored from the sale"`. Enter `Ref No` = `UAT-RET-F5` and `Remark` = `Customer return against {INV5}`.
  2. Click `Add item` to open the `"Add return line"` popup.
  3. Fill fields:
     - `Source invoice *` = `{INV5}`
     - `Source invoice line *` = `1`
     - `Item code *` = `ITEM_STOCK` (select via picker; verify Description & UOM populate)
     - `Quantity *` = `2` (partial return of `5`)
     - `Warehouse *` = `WH_MAIN`
     - `Location *` = `LOC_MAIN` (if warehouse defines locations)
     - If `ITEM_STOCK` is lot-controlled: enter `Lot number` (e.g., original lot or `RET-LOT-F5`) and `Expiry date *` (`>= Transaction date`). If not lot-controlled, verify Lot & Expiry fields are disabled.
     - `Item status *` = active status (e.g., `ACTIVE`)
     - `Reason *` = select a valid reason from dropdown (e.g., `DAMAGED` / `DEFECTIVE` / first valid option)
  4. Click `Add item` in popup → verify line appears in `"Return items"` grid with `Invoice` = `{INV5}`, `Inv line` = `1`, `Qty` = `2.0000`.
  5. Click `Save`.
- **Expected Results:**
  - Batch is saved with assigned Batch No `{SR5}` and status `NEW`. Record `{SR5}`.
  - Stock balance in `/inventory/stock-summary` is still `Q_BEFORE_RET` (unposted draft does not mutate stock).

### `UAT-F5-03` — Post Customer Return (`{SR5}`)
- **Route:** `/inventory/stock-return`
- **Steps:**
  1. Search for `{SR5}` (or `UAT-RET-F5`) in the list search bar.
  2. Select the `{SR5}` row (Status = `NEW`).
  3. Click toolbar button `POST` → in `"Confirm"` popup click `Post`.
- **Expected Results:**
  - Success toast: `"Posted 1 stock return(s)."`
  - Row status updates to `POSTED`.
  - Opening `/inventory/stock-return/view/{SR5}` renders read-only (`Edit` button hidden; only `Close` in footer) and displays restored line `Amount`.

### `UAT-F5-04` — Verify Stock & Cost Restoration
- **Routes:** `/inventory/trx-inquiry`, `/inventory/stock-summary`, `/inventory/stock-card`
- **Steps:**
  1. Open `/inventory/trx-inquiry`, filter Transaction Type = `Customer return` and search `{SR5}` / `ITEM_STOCK`.
  2. Open `/inventory/stock-summary` (and `/inventory/stock-card`) for `ITEM_STOCK` in `WH_MAIN`.
- **Expected Results:**
  - Transaction Inquiry shows a `Customer return` entry for Batch `{SR5}` with `Qty = +2` and non-zero unit/extended cost restored from `{INV5}`'s original sale cost (not `$0` or arbitrary purchase price).
  - On-hand quantity in `WH_MAIN` equals `Q_BEFORE_RET + 2`.

### `UAT-F5-05` — Customer Return Validation Guardrails (Negative)
- **Route:** `/inventory/stock-return/new`
- **Sub-cases (each must be rejected on Save without creating a batch):**
  1. **Unposted Source Invoice:** Create a temporary `NEW` (unposted) invoice `{INV_DRAFT}`, enter `{INV_DRAFT}` line `1` on Stock Return, and click `Save` → expect validation error containing `"must be posted"`.
  2. **Mismatched Item Code:** Enter `{INV5}` line `1` with a **different** item code than `ITEM_STOCK`, and click `Save` → expect error containing `"does not match source invoice line item"`.
  3. **Over-Return Quantity:** Enter `{INV5}` line `1`, `ITEM_STOCK`, and `Quantity = 4` (since `2` of `5` were already returned in `{SR5}`, remaining is `3`), and click `Save` → expect error containing `"return quantity exceeds the remaining quantity on invoice"`.
  4. **Exact Remaining Return (Boundary Pass):** Change `Quantity` to `3` and click `Save` → verify save succeeds (`2 + 3 = 5` exact boundary allowed). Delete this draft batch afterward or leave as `NEW` cleanup note.

### `UAT-F5-06` — Rollback Check (Optional — Non-Production / Disposable Test Only)
- **Route:** `/inventory/stock-return`
- **Steps:**
  1. Select `{SR5}` (`POSTED`), click toolbar `ROLLBACK`, confirm `Rollback`.
- **Expected Results:**
  - Toast: `"Rolled back 1 stock return(s)."`
  - Status reverts `POSTED` → `NEW`.
  - `/inventory/stock-summary` reverts to `Q_BEFORE_RET` and `/inventory/trx-inquiry` reflects reversal.
  - *(Re-post `{SR5}` if end-state evidence should remain `POSTED`.)*

---

## 8. AI Agent Run Ledger & Sign-Off Template

The AI agent must populate this section in its final UAT execution report (e.g., `plans/sales_e2e_ui_uat_REPORT_YYYYMMDD.md`).

### 8.1 Document Run Ledger

| Flow | SO No. | DO No. | Invoice No. | CN No. | DN No. | Delivery Request No. (UID) | Work Order No. | Stock Return Batch No. |
|---|---|---|---|---|---|---|---|---|
| Flow 1 | `{SO1}` | `{DO1}` | `{INV1}` | `{CN1}` | `{DN1}` | — | — | — |
| Flow 2 | `{SO2}` | — | `{INV2}` | `{CN2}` | `{DN2}` | — | — | — |
| Flow 3 | — | — | `{INV3}` | `{CN3}` | `{DN3}` | — | — | — |
| Flow 4 | `{SO4}` | — | — | — | — | `{DR4}` (`{DR4_UID}`) | `{WO4}` / `{WO4_B}` | — |
| Flow 5 | — | — | `{INV5}` | — | — | — | — | `{SR5}` |

### 8.2 Execution Scorecard

| Flow | Test Cases | Passed | Failed | Blocked | Flow Verdict |
|---|---|---|---|---|---|
| Flow 1: SO → DO → INV → CN/DN | `UAT-F1-01` .. `UAT-F1-06` | 0 | 0 | 0 | PENDING |
| Flow 2: SO → INV → CN/DN | `UAT-F2-01` .. `UAT-F2-04B` | 0 | 0 | 0 | PENDING |
| Flow 3: INV → CN/DN | `UAT-F3-01` .. `UAT-F3-03B` | 0 | 0 | 0 | PENDING |
| Flow 4: SO → DR → WO | `UAT-F4-01` .. `UAT-F4-06` | 0 | 0 | 0 | PENDING |
| Flow 5: INV → Customer Return | `UAT-F5-01` .. `UAT-F5-06` | 0 | 0 | 0 | PENDING |

### 8.3 Defect Log Format (Per Failure)
```markdown
- **Defect ID:** DEF-001
- **Test Case:** UAT-F1-04
- **Route / URL:** /sales/invoices/new?sourceDo=...
- **Document Ref(s):** SO=..., DO=..., INV=...
- **Expected:** ...
- **Actual:** ...
- **UI Toast / Validation / Console Error:** ...
- **Screenshot / Artifact:** ...
```
