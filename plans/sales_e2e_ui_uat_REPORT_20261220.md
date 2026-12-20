# Sales, Production & Customer Return — End-to-End UI UAT Execution Report

- **Date:** 2026-12-20
- **Run ID:** `UAT-20261220-1858`
- **Plan Executed:** `plans/sales_e2e_ui_uat_agent_plan.md`
- **Overall Verdict:** **FAIL (24 / 30 Passed, 6 Failed, 0 Blocked)** — Core end-to-end transaction chains, math, stock quantities, and server-side posting/rollback guardrails work, but 3 high-severity defects (Lot `261029001` costing reversal error, Stock Return `Ref No` DB truncation crash/stuck `Save`, zero cost shown on Stock Return view & `trx-inquiry`) and several medium/low UI & inquiry defects require fixes before sign-off.

---

## 1. Environment & Master Data Pins (`UAT-00`)

| Pin | Verified Value |
|---|---|
| Base URL | `http://localhost:5000` (`dotnet run --no-build --project ErpWeb --launch-profile http`) |
| Viewport | `1400×900` (Desktop) |
| Tenant | Company `DEMO`, Branch `HQ`, Location `MAIN` |
| Operator Account | `Demo Admin` (`Login ID: admin`, `User ID: ADM01`, `Level: SYSTEM_ADMIN`) |
| Document Date (Open Period) | `20/12/2026` |
| `CUST_A` | `WINCOM` — `WINCOM IT SOLUTION` (`MYR @ 1.000000`, `NET30`, Tax `- — non tax`, Salesman `CRHIS.CHAN — Chris Chan`) |
| `ITEM_STOCK` | `RM004` (`Active`, `StockControl = Yes`, `LotControl = Yes`, Selling `3.5000`, Unit Cost `2.5000`, UOM `PCS`) |
| `WH_MAIN` / `LOC_MAIN` | Warehouse `WH2` / Location blank (`—`) |
| `Q_INITIAL` | `297.0000 PCS` (`Est. value: 742.5000`) — Lot `261014001`: `97.0000 PCS`, Lot `261029001`: `200.0000 PCS` |
| `ITEM_NONSTOCK` | `S0E87D23F` — `Invoice service` (`Active`, `StockControl = No`, Selling `10.0000`, Selling GL `1000.2000.01`) |
| `ITEM_FG` | `FG002` — `FG 002` (`MAKE`, ACTIVE Product Definition `STANDARD v4`, Stage `WC1`, Process `P1`, Machine `M1`, Default WH `WH3`, BOM `RM003`) |
| `GL_ADJ` | `1000.2000.01` |

---

## 2. Document Run Ledger

| Flow | SO No. | DO No. | Invoice No. | CN No. | DN No. | Delivery Request No. (UID) | Work Order No. | Stock Return Batch No. |
|---|---|---|---|---|---|---|---|---|
| Flow 1 | `SO2612-0001` | `DO2612-0001` / `DO2612-0002` (del) | `INV2612-0001` (`21.00`) | `CN2612-0003` (`7.00`) | `DN2612-0002` (`10.00`) | — | — | — |
| Flow 2 | `SO2612-0002` | — | `INV2612-0002` (`37.50`) | `CN2612-0004` (`3.50`, stock `+1`) | `DN2612-0003` (`5.00`) | — | — | — |
| Flow 3 | — | — | `INV2612-0003` (`14.00`) | `CN2612-0005` (`3.50`) | `DN2612-0004` (`15.00`) | — | — | — |
| Flow 4 | `SO2612-0003` (Rev `1`) | — | — | — | — | `DR2612-0001` (UID `2`) | `WO00000006` (`12`, `RELEASED`) / `WO00000007` (`8`, `DRAFT`) | — |
| Flow 5 | — | — | `INV2612-0004` (`17.50`) / `INV2612-0005` (del) | — | — | — | — | Batch `49` (`POSTED`) / Batch `50` (del) |
| Cross-Cutting | `SO2612-0004` (del) | — | — | — | — | — | — | — |

### Stock Reconciliation (`RM004` in `WH2`, Unit Cost `2.5000`)

| Milestone | Movement | Expected On-Hand | Observed On-Hand | Observed Est. Value |
|---|---|---|---|---|
| `UAT-00` Baseline (`Q_INITIAL`) | — | `297.0000` | `297.0000` | `742.5000` |
| `UAT-F1-02` Post `DO2612-0001` | `-6.0000` | `291.0000` | `291.0000` | `727.5000` |
| `UAT-F1-03` Post `DO2612-0002` | `-4.0000` | `287.0000` | `287.0000` | `717.5000` |
| `UAT-F1-03` Rollback & Delete `DO2612-0002` | `+4.0000` | `291.0000` | `291.0000` | `727.5000` |
| `UAT-F1-04`..`05B` Post `INV1`, `CN1`, `DN1` | `0.0000` | `291.0000` | `291.0000` | `727.5000` |
| `UAT-F2-02` Post Direct `INV2612-0002` | `-5.0000` | `286.0000` | `286.0000` | `715.0000` |
| `UAT-F2-03A` Post Stock-Return `CN2612-0004` | `+1.0000` | `287.0000` | `287.0000` | `717.5000` |
| `UAT-F3-02` Post Manual `INV2612-0003` | `-4.0000` | `283.0000` | `283.0000` | `707.5000` |
| `UAT-F5-01` Post Manual `INV2612-0004` (`Q_BEFORE_RET`) | `-5.0000` | `278.0000` | `278.0000` | `695.0000` |
| `UAT-F5-03` Post Customer Return Batch `49` | `+2.0000` | `280.0000` | `280.0000` | `700.0000` |
| `UAT-F5-06` Rollback Customer Return Batch `49` | `-2.0000` | `278.0000` | `278.0000` | `695.0000` |
| `UAT-F5-06` Re-Post Customer Return Batch `49` (End-State) | `+2.0000` | `280.0000` | `280.0000` | `700.0000` |

---

## 3. Execution Scorecard

| Section / Flow | Test Cases | Passed | Failed | Blocked | Verdict |
|---|---|---:|---:|---:|---|
| Pre-Flight | `UAT-00` | 1 | 0 | 0 | **PASS** |
| Flow 1: SO → Partial DO + Rollback → INV → CN/DN | `UAT-F1-01` .. `UAT-F1-06` (7) | 6 | 1 | 0 | **FAIL** |
| Flow 2: Mixed SO → Direct INV → Stock CN & DN | `UAT-F2-01` .. `UAT-F2-03B` (4) | 3 | 1 | 0 | **FAIL** |
| Flow 3: Manual INV + Validation/Reload → CN/DN | `UAT-F3-01` .. `UAT-F3-03B` (4) | 4 | 0 | 0 | **PASS** |
| Flow 4: SO → DR → Split WOs | `UAT-F4-01` .. `UAT-F4-06` (6) | 6 | 0 | 0 | **PASS** |
| Flow 5: INV → Customer Return + Rollback | `UAT-F5-01` .. `UAT-F5-06` (6) | 3 | 3 | 0 | **FAIL** |
| Cross-Cutting UI | `UAT-UI-01` .. `UAT-UI-02` (2) | 1 | 1 | 0 | **FAIL** |
| **Total** | **30** | **24** | **6** | **0** | **FAIL** |

---

## 4. Detailed Case-by-Case Results

| Test Case | Verdict | Key Observations / Evidence |
|---|---|---|
| `UAT-00` | **PASS** | Logged in as `Demo Admin` (`DEMO · HQ`), verified all master data pins (`WINCOM`, `RM004`, `S0E87D23F`, `FG002`, `1000.2000.01`), `Q_INITIAL = 297.0000`, Unit Cost `2.5000`. Static CSS 404 logged (`DEF-015`). |
| `UAT-F1-01` | **PASS** | Created `SO2612-0001` (`Qty = 8`), reloaded (`F5`), updated `Qty = 10` (`35.00`), saved (`NEW`, `Fulfill NONE · Bill NONE`, Next Action `Create delivery order`). |
| `UAT-F1-02` | **PASS** | Created `DO2612-0001` (`Qty = 6`, `21.00`), allocated `WH2` Lot `261014001`, posted (`POSTED`). Stock `291.0000`, `trx-inquiry` `-6.0000`, SO `PARTIAL` (`Balance 4.0000`). Logged `DEF-010`. |
| `UAT-F1-03` | **PASS** | Created `DO2612-0002` (`Qty = 4`), allocated, posted (`287.0000`), rolled back (`291.0000`, `NEW`), and deleted cleanly; `SO2612-0001` reopened `4.0000`. Logged `DEF-009`. |
| `UAT-F1-04` | **PASS** | Created `INV2612-0001` (`21.00`) from `DO2612-0001`; Next Action went directly to `POST INVOICE` (no `ALLOCATE STOCK`); posted cleanly with zero duplicate stock deduction (`291.0000`). Logged `DEF-008`, `DEF-009`. |
| `UAT-F1-05A` | **PASS** | Copied `INV2612-0001` to financial CN `CN2612-0003` (`Qty = 2`, `7.00`, `Return stock` unchecked), posted on list. `Fed by INV2612-0001`, stock unchanged (`291.0000`). |
| `UAT-F1-05B` | **PASS** | Created & posted `DN2612-0002` (`Ref no. = INV2612-0001`, `DO no. = DO2612-0001`, `10.00`, GL `1000.2000.01`). Verified `Return stock` & `Copy from invoice` absent. Logged `DEF-012`. |
| `UAT-F1-06` | **FAIL** | DO edit URL locked read-only (PASS); DO rollback blocked by server (PASS); over-credit CN (`Qty = 5` / `17.50` > `14.00`) rejected (PASS); **FAIL:** `/sales/invoices/edit/INV2612-0001` remained editable in UI (`DEF-004`), though server rejected `Save`. |
| `UAT-F2-01` | **PASS** | Created mixed-line `SO2612-0002` (`RM004` Qty `5` = `17.50` + `S0E87D23F` Qty `2` = `20.00` = `37.50`). |
| `UAT-F2-02` | **FAIL** | Selective allocation worked (`RM004` only, `S0E87D23F = n/a`), **but** initial `POST INVOICE` on auto-allocated Lot `261029001` failed with `"INV2612-0002: Inventory history 1012 has no exact sealed as-of reversal."` (`DEF-001`). Switching to Lot `261014001` allowed posting (`POSTED`, stock `286.0000`, `SO2612-0002` `Bill FULL`). |
| `UAT-F2-03A` | **PASS** | Created & posted stock-returning `CN2612-0004` (`Return stock` checked & locked after copy, `RM004` Qty `1`, `WH2` Lot `261014001`, `Status = ACTIVE`). Stock restored `+1` (`287.0000`). Logged `DEF-007`. |
| `UAT-F2-03B` | **PASS** | Created & posted `DN2612-0003` (`Ref no. = INV2612-0002`, `5.00`, GL `1000.2000.01`); verified in `/sales/inquiry/credit-debit-notes`. |
| `UAT-F3-01` | **PASS** | Verified disabled `Save` guidance (`"Select a customer"`, `"Add at least one line"`), zero-qty modal rejection (`"Quantity must be greater than zero."`), clean modal cancel, and saved `INV2612-0003` (`14.00`, `NEW`). |
| `UAT-F3-02` | **PASS** | Confirmed `INV2612-0003` (`NEW`) hidden in CN `Copy from invoice`, verified `F5` reload persistence, allocated Lot `261014001` (`Qty = 4`), posted cleanly (`283.0000`), verified in `/sales/inquiry/invoice`. |
| `UAT-F3-03A` | **PASS** | `INV2612-0003` appeared in CN picker after posting; created & posted `CN2612-0005` (`Qty = 1`, `3.50`); two-way Document Flow (`Fed by` / `Fed into`) verified. |
| `UAT-F3-03B` | **PASS** | Created & posted `DN2612-0004` (`Ref no. = INV2612-0003`, `15.00`); both `CN2612-0005` and `DN2612-0004` verified in inquiry. |
| `UAT-F4-01` | **PASS** | Created `SO2612-0003` (Rev `1`, `FG002` Qty `20` @ `4.00` = `80.00`, `NEW`). |
| `UAT-F4-02` | **PASS** | Created Draft `DR2612-0001` (UID `2`) from `SO2612-0003 / Rev 1 / Line 1`. Note: `Required date = 27/12/2026` was properly rejected against SO line delivery date `20/12/2026`; saved with `20/12/2026`. `Create draft Work Order` hidden while `DRAFT`. |
| `UAT-F4-03` | **PASS** | Released `DR2612-0001` (`DRAFT` → `RELEASED`); `Edit`/`Delete Draft` hidden; `Refresh fulfilment` & `Create draft Work Order` enabled. |
| `UAT-F4-04` | **PASS** | Created Draft `WO00000006` (`FG002`, `12.0000 PCS`, ref `DR2612-0001`, Step `10/P1/M1`, BOM `RM003`). |
| `UAT-F4-05` | **PASS** | Released `WO00000006` (`Sent to production`); `DR2612-0001` refreshed to `IN_PRODUCTION`, `Outstanding WO supply = 12.0000`, `Production unplanned = 8.0000`; `SO2612-0003` showed clickable DR trace and locked customer editing. Logged `DEF-011`. |
| `UAT-F4-06` | **PASS** | Created `WO00000007` (`8.0000 PCS`, `DRAFT`) from `/planning/work-orders/new` → `From delivery request`; `DR2612-0001` showed `Production unplanned = 0.0000` and rejected cancellation (`"A Delivery Request with active or produced Work Order quantity cannot be cancelled."`). |
| `UAT-F5-01` | **PASS** | Created & posted `INV2612-0004` (`RM004`, Qty `5`, `17.50`, Lot `261014001`); `Q_BEFORE_RET = 278.0000` (`Est. value: 695.0000`). |
| `UAT-F5-02` | **FAIL** | Saving `Ref No = UAT-20261220-1858-RET-F5` (23 chars) crashed with unhandled `SqlException` truncation on `IvTrxBatch.RefNo` (20 chars) and froze `Save` (`DEF-002`). Workaround with 17-char ref `UAT-261220-RET-F5` saved Batch `49` (`NEW`, `Qty = 2`). Logged `DEF-013`. |
| `UAT-F5-03` | **FAIL** | Batch `49` posted (`POSTED`, read-only view), **but** `/inventory/stock-return/view/49` displays `Amount = 0.00` (`Sum: 0.00`) instead of `> 0` (`DEF-003`). |
| `UAT-F5-04` | **FAIL** | `/inventory/stock-summary` updated accurately (`280.0000`, `Est. value: 700.0000`, `+5.0000`), **but** `/inventory/trx-inquiry` displays `EST. VALUE = 0.0000` for `CR` Batch `49` (and `CR` Batch `46`) (`DEF-003`). |
| `UAT-F5-05` | **PASS** | Unposted invoice (`INV2612-0005`), mismatched item (`RM003`), over-return (`Qty = 4`), exact boundary (`Qty = 3` → Batch `50`, then cleaned up), and blocked invoice rollback on `INV2612-0004` all enforced accurately. Logged `DEF-006`. |
| `UAT-F5-06` | **PASS** | Rolled back Batch `49` (`POSTED` → `NEW`, stock `278.0000` / `695.0000`) and re-posted (`POSTED`, stock `280.0000` / `700.0000`). Logged `DEF-006`. |
| `UAT-UI-01` | **FAIL** | `/sales/invoices` filter (`INV2612-0001`) and descending sort (`INV2612-0004` first) passed, **but** no `Print` or `Preview` button exists on `/sales/invoices/view/INV2612-0001` or `/sales/delivery-orders/view/DO2612-0001` (`DEF-005`). |
| `UAT-UI-02` | **PASS** | Rapid 50ms double-click on `Save` created exactly 1 draft (`SO2612-0004`, deleted cleanly afterward). Logged `DEF-014`. |

---

## 5. Defect Log

### High Severity

- **Defect ID:** `DEF-001`
- **Test Case:** `UAT-F2-02`
- **Route / URL:** `/sales/invoices/edit/INV2612-0002`
- **Document Ref(s):** `SO2612-0002`, `INV2612-0002`, Lot `261029001`
- **Expected:** Clicking `ALLOCATE STOCK` followed by `POST INVOICE` posts the invoice cleanly using the auto-allocated lot.
- **Actual:** `ALLOCATE STOCK` auto-selected Lot `261029001`, and `POST INVOICE` failed with a costing/reversal error. Manually switching the shipment allocation to Lot `261014001` allowed posting to succeed (and prevented the error on `INV2612-0003` and `INV2612-0004`).
- **UI Toast / Validation / Console Error:** `"INV2612-0002: Inventory history 1012 has no exact sealed as-of reversal."`

- **Defect ID:** `DEF-002`
- **Test Case:** `UAT-F5-02`
- **Route / URL:** `/inventory/stock-return/new`
- **Document Ref(s):** `INV2612-0004`, `Ref No = UAT-20261220-1858-RET-F5`
- **Expected:** `Ref No` enforces the DB max length (20 chars) or returns a friendly validation error without crashing or locking the form.
- **Actual:** `Ref No` input permits `maxlength="50"`, whereas `IvTrxBatch.RefNo` is 20 chars. Submitting a 23-char value threw an unhandled `DbUpdateException`/`SqlException` and left the `Save` button permanently stuck in `Saving…` (disabled) state.
- **UI Toast / Validation / Console Error:** `String or binary data would be truncated in table 'ERPWeb.dbo.IvTrxBatch', column 'RefNo'. Truncated value: 'UAT-20261220-1858-RE'.`

- **Defect ID:** `DEF-003`
- **Test Case:** `UAT-F5-03`, `UAT-F5-04` (also observed on `UAT-F2-03A` Batch `46`)
- **Route / URL:** `/inventory/stock-return/view/49`, `/inventory/trx-inquiry`
- **Document Ref(s):** `INV2612-0004`, Stock Return Batch `49`, `CN2612-0004` (Batch `46`)
- **Expected:** After posting Customer Return Batch `49` (`Qty = 2`, unit cost `2.5000`), `/inventory/stock-return/view/49` displays restored line `Amount > 0` (`5.00`) and `/inventory/trx-inquiry` displays non-zero unit/extended cost (`5.0000`).
- **Actual:** Although `/inventory/stock-summary` `Est. value` increased accurately from `695.0000` to `700.0000` (`+5.0000`), `/inventory/stock-return/view/49` renders `Amount = 0.00` (`Sum: 0.00`) and `/inventory/trx-inquiry` renders `EST. VALUE = 0.0000` for both `CR` Batch `49` and `CR` Batch `46`.
- **UI Toast / Validation / Console Error:** None (silent zero display).

### Medium Severity

- **Defect ID:** `DEF-004`
- **Test Case:** `UAT-F1-06`
- **Route / URL:** `/sales/invoices/edit/INV2612-0001`
- **Document Ref(s):** `INV2612-0001` (`POSTED`)
- **Expected:** Navigating directly to `/sales/invoices/edit/{INV1}` for a `POSTED` invoice redirects to `/sales/invoices/view/{INV1}` or locks all UI fields/buttons read-only (matching `/sales/delivery-orders/edit/{DO1}`).
- **Actual:** Page remains in edit mode with `Save`, `Add item`, `Add from SO/DO`, and header fields enabled; only clicking `Save` is rejected by the server.
- **UI Toast / Validation / Console Error:** `"Only NEW invoices can be edited."` (on `Save`).

- **Defect ID:** `DEF-005`
- **Test Case:** `UAT-UI-01`
- **Route / URL:** `/sales/invoices/view/INV2612-0001`, `/sales/delivery-orders/view/DO2612-0001`
- **Document Ref(s):** `INV2612-0001`, `DO2612-0001`
- **Expected:** Both views expose a `Print` / `Preview` action that renders the document report/PDF without error.
- **Actual:** Neither view (nor their list toolbars) renders any `Print` or `Preview` button/link.
- **UI Toast / Validation / Console Error:** None (`triggerCount = 0`).

- **Defect ID:** `DEF-006`
- **Test Case:** `UAT-F5-05`, `UAT-F5-06`
- **Route / URL:** `/sales/invoices`, `/inventory/stock-return`
- **Document Ref(s):** `INV2612-0005`, `INV2612-0004`, Stock Return Batch `49`
- **Expected:** Grid selection state stays synchronized with visible rows/checkboxes after toolbar `DELETE` or `ROLLBACK`.
- **Actual:** (1) On `/sales/invoices`, deleting `INV2612-0005` left it in Blazor's selection set until full reload, causing an immediate `ROLLBACK` on `INV2612-0004` to fail with `"Non-POSTED: INV2612-0005"`. (2) On `/inventory/stock-return`, rolling back Batch `49` left its checkbox visually checked while Blazor's selection was empty, causing `POST` to fail with `"No Record Selected!"` until re-toggled.
- **UI Toast / Validation / Console Error:** `"Non-POSTED: INV2612-0005"` / `"No Record Selected!"`.

- **Defect ID:** `DEF-007`
- **Test Case:** `UAT-F2-03A`
- **Route / URL:** `/sales/credit-notes/new` → `/sales/credit-notes`
- **Document Ref(s):** `CN2612-0004`
- **Expected:** When `Return stock` is checked, line `Status` either defaults to `ACTIVE` or is marked required (`*`) and validated on `Save`.
- **Actual:** `Status` is left blank with no required indicator or Save-time validation; draft saves cleanly and then fails on list `POST`.
- **UI Toast / Validation / Console Error:** `"CN2612-0004: Failed: Line 1: item status is required."`

- **Defect ID:** `DEF-008`
- **Test Case:** `UAT-F1-04`, `UAT-F2-02`, `UAT-F3-01`
- **Route / URL:** `/sales/invoices/view/INV2612-0001`, `/sales/invoices/view/INV2612-0002`, `/sales/invoices/view/INV2612-0003`
- **Document Ref(s):** `INV2612-0001`, `INV2612-0002`, `INV2612-0003`
- **Expected:** Header `References -> DO no.` displays the source DO number (`DO2612-0001`) or blank for SO/manual invoices.
- **Actual:** Header `References -> DO no.` displays the Invoice's own document number (`INV2612-0001`, `INV2612-0002`, `INV2612-0003`), even though the line grid and Document Flow panel are accurate.
- **UI Toast / Validation / Console Error:** None.

- **Defect ID:** `DEF-009`
- **Test Case:** `UAT-F1-03`, `UAT-F1-04`
- **Route / URL:** `/sales/inquiry/do-status`
- **Document Ref(s):** `DO2612-0002` (deleted), `DO2612-0001` (invoiced by `INV2612-0001`)
- **Expected:** Deleted draft `DO2612-0002` is excluded from DO Status Inquiry, and `DO2612-0001` displays `INV2612-0001` in the `INVOICE NO.` column.
- **Actual:** Deleted `DO2612-0002` still appears with status `NEW`, and `DO2612-0001` (`BILLING = FULL`) displays a blank `INVOICE NO.` cell.
- **UI Toast / Validation / Console Error:** None.

### Low Severity

- **Defect ID:** `DEF-010`
- **Test Case:** `UAT-F1-02`
- **Route / URL:** `/sales/delivery-orders/edit/DO2612-0001`
- **Document Ref(s):** `DO2612-0001`
- **Expected:** Reopening `Edit shipment lots` after `ALLOCATE STOCK` shows `allocated 6.0000 / required 6.0000` with a single lot row.
- **Actual:** Modal displayed `"allocated 12.0000 / required 6.0000"` with duplicated lot rows (actual posted stock deduction was exact `-6.0000`).

- **Defect ID:** `DEF-011`
- **Test Case:** `UAT-F4-05`
- **Route / URL:** `/planning/work-orders/view/WO00000006`
- **Document Ref(s):** `WO00000006`, `DR2612-0001`, `SO2612-0003`
- **Expected:** Released WO view shows clickable links back to `{DR4}` and `{SO4}`.
- **Actual:** `DR2612-0001` appears only as plain text in `Your reference` (under collapsed `Work order details`) and `SO2612-0003` is not shown.

- **Defect ID:** `DEF-012`
- **Test Case:** `UAT-F1-05B`
- **Route / URL:** `/sales/debit-notes/view/DN2612-0002`
- **Document Ref(s):** `DN2612-0002`
- **Expected:** Document Flow label reflects Debit Note (`DO -> DN (reference)`).
- **Actual:** Document Flow label displays `"DO -> CN (reference)"`.

- **Defect ID:** `DEF-013`
- **Test Case:** `UAT-F5-02`
- **Route / URL:** `/inventory/stock-return/new`
- **Document Ref(s):** `RM004`, Lot `261014001`
- **Expected:** `Expiry date` is optional when returning a lot with no expiry date recorded in Balance by Lot.
- **Actual:** Add return line marks `Expiry date *` required whenever a lot-controlled item is selected.

- **Defect ID:** `DEF-014`
- **Test Case:** `UAT-UI-02`
- **Route / URL:** `/sales/sales-orders`, `/sales/sales-orders/new`
- **Document Ref(s):** `SO2612-0004` (`UAT-20261220-1858-DBL`)
- **Expected:** Searching by `Customer PO` matches as advertised by placeholder `"Search SO no, customer, PO…"`, and `Save` disables immediately on click 1.
- **Actual:** Searching `UAT-20261220-1858-DBL` returned `0 sales orders` (searching `SO2612-0004` worked). On rapid double-click (50ms apart), `Save` had not yet disabled in DOM at 50ms, though duplicate creation was prevented.

- **Defect ID:** `DEF-015`
- **Test Case:** `UAT-00` (Global)
- **Route / URL:** All pages
- **Expected:** Zero HTTP 404 asset errors on page load.
- **Actual:** `GET http://localhost:5000/_content/ErpWeb.UI/ErpWeb.UI.styles.css` returns `404 Not Found` on every page load.

---

## 6. Post-UAT Remediation & Re-Verification (2026-12-20)

> **Scope Attestation:** Zero costing, stock quantity, CostLayer, valuation, posting, rollback, schema, or rollout-flag changes were made (per operator instruction: *"No costing logic modify"*).

### Fixed & Verified (6 / 6 PASS in Unit Tests + Live Browser)

| Defect | Files Modified | Verification |
|---|---|---|
| **`DEF-002`** (High — Stock Return `Ref No` 20-char limit & save error resilience) | `ErpWeb.UI/Inventory/Transactions/IvStockReturn.razor`, `ErpWeb.UI/Inventory/Transactions/IvStockReturn.razor.cs`, `ErpWeb.Core/Inventory/IvStockReturnService.cs` | Unit test `Save_and_update_reject_ref_no_longer_than_20_characters` **PASS**; browser confirmed `maxlength="20"` caps 25-char input cleanly at 20 chars with zero circuit errors. |
| **`DEF-004`** (Medium — Posted Invoice `/edit/{InvNo}` UI read-only lock) | `ErpWeb.UI/Sales/Transactions/SaInvoice.razor`, `ErpWeb.UI/Sales/Transactions/SaInvoice.razor.cs` | Browser confirmed `/sales/invoices/edit/INV2612-0001` shows read-only alert, disables/hides edit controls, and renders `Close`-only footer. |
| **`DEF-006`** (Medium — List grid selection desync on search/filter/actions) | `ErpWeb.UI/Sales/Transactions/SaInvoiceList.razor.cs`, `ErpWeb.UI/Inventory/Transactions/IvStockReturnList.razor.cs` | Browser confirmed checkboxes and Blazor selection stay synchronized and clear cleanly on search/filter and post/rollback/delete across `/sales/invoices` and `/inventory/stock-return`. |
| **`DEF-007`** (Medium — Stock-Returning CN line `Status *` default & validation) | `ErpWeb.UI/Sales/Transactions/SaCdn.razor`, `ErpWeb.UI/Sales/Transactions/SaCdn.razor.cs` | Browser confirmed `Status *` renders required styling, defaults to `ACTIVE` on invoice copy/add/edit, and blocks clearing with `"Item status is required for stock return."`. |
| **`DEF-008`** (Medium — Invoice header `DO no.` showed `InvNo`) | `ErpWeb.UI/Sales/Transactions/SaInvoice.razor.cs` | Browser confirmed `INV2612-0001` shows `DO2612-0001`, while SO-sourced `INV2612-0002` and manual `INV2612-0003` hide the empty `DO no.` field. |
| **`DEF-009`** (Medium — `/sales/inquiry/do-status` stale deleted DO & blank `INVOICE NO.`) | `ErpWeb.Core/Sales/SaSalesInquiryService.cs`, `ErpWeb.Core/Sales/SaSalesInquiryService.Monitor.cs`, `ErpWeb.Core/Sales/SaSalesInquiryService.Workbench.cs` | Unit test `DoStatus_ExcludesDeletedDos_AndResolvesInvoiceFromApplicationLedger` **PASS**; browser confirmed deleted `DO2612-0002` is excluded and `DO2612-0001` displays `INV2612-0001`. |

### Automated Test Evidence
- `dotnet build ErpWeb/ErpWeb.csproj --no-restore -m:1 -v:m` — **0 Errors**
- `dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj --no-build --filter "FullyQualifiedName~IvStockReturnServiceTests|FullyQualifiedName~SaSalesInquiryServiceTests"` — **63 Passed, 0 Failed, 0 Skipped**
- `dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj --no-build --filter "FullyQualifiedName~ErpInlineSearchContractTests|FullyQualifiedName~SaSalesInquiryMonitorTests|FullyQualifiedName~RequiredField"` — **13 Passed, 0 Failed, 0 Skipped**

### Intentionally Unmodified / Deferred
- **`DEF-001` (High):** Costing/stock-ledger as-of reversal check on Lot `261029001` — untouched per *"No costing logic modify"*.
- **`DEF-003` (High):** Customer Return restored cost display on `/inventory/stock-return/view` and `/inventory/trx-inquiry` — untouched per *"No costing logic modify"*.
- **`DEF-005` (Medium):** Print / Preview UI is already wired on `SaInvoice.razor` (`<ReportDocumentActions>`) and intentionally gated behind `Reporting:Enabled = false` in `ErpWeb/appsettings.json` (rollout flag left untouched).
- **`DEF-010`–`DEF-015` (Low):** Deferred as non-blocking low-severity observations.

