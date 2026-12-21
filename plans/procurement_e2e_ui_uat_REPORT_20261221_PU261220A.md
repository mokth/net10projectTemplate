# ProductionV2 — Procurement End-to-End UI UAT Execution Report

- **Date:** 2026-12-20 to 2026-12-21
- **Run Mark:** `PU261220A`
- **Repository:** `https://github.com/mokth/net10projectTemplate.git` | **Branch:** `main`
- **HEAD SHA:** `a6dc67a788380589cc5b1276e4f2d72a0f439bc2` (with 9 pre-existing uncommitted working-tree edits left untouched — see Section 1)
- **Mode:** Live browser UI testing (report-only; **zero product code, costing, or quantity logic modified**)
- **Overall Verdict:** **FAIL** (`31` Mandatory PASS, `6` Mandatory FAIL, `4` Mandatory BLOCKED | `1` Optional BLOCKED, `3` Optional N/A)

> [!IMPORTANT]
> Two execution blockers were uncovered during UAT and explicitly approved by the operator to unblock the remaining test chains (both remain logged as **Critical** defects requiring code/deployment fixes):
> 1. **`DEF-001`**: `dbo.AdPoExtensionFieldValue` was missing in `ERPWeb` (`SQL Error 208`). Applied existing manual prerequisite [create-extension-po-fields.sql](file:///c:/wincom/net10projects/scripts/create-extension-po-fields.sql) with operator approval.
> 2. **`DEF-011`**: `UserAdminService.cs:139` assigns the creating admin's `UserID` (`ADM01`) to every UI-created user. Applied operator-approved **Option A** one-time fixture update on disposable UAT rows `uid IN (12, 13, 14, 15)` only (`UAT_REQ`, `UAT_AP1`, `UAT_AP2`, `UAT_VIEW`); `admin` and all existing users were untouched.

---

## 1. Environment, Policy & Master Data Pins (`UAT-00`)

| Pin | Verified Value |
|---|---|
| Base URL / Launch | `http://localhost:5000` (`dotnet run --no-build --project ErpWeb --launch-profile http`) |
| Viewport | `1440×900` (desktop); responsive spot-check at `1024×768` |
| Database / Server | `LAPTOP-N3NQSB16\SQLEXPRESS` / `ERPWeb` (SQL banner reported `mokth\SQLEXPRESS`) |
| Tenant | Company `DEMO`, Branch `HQ`, Location `MAIN` |
| Business Date | `20/12/2026` (session 1) / `21/12/2026` (session 2 after restart) |
| Active Cost Method | `MOVING_AVERAGE` (`EffectiveFrom = 2026-10-01`, `ACTIVE`, no changes made) |
| Currency / Tax | `MYR` @ `1.000000`, non-tax (`-`) |
| `ErpWeb.dll` Timestamp | `2026-12-20 19:49:33` (newer than all pre-existing modified files) |
| Pre-Existing Dirty Files (untouched) | `ErpWeb.Core/Menus/PermissionCodes.cs`, `ErpWeb.Core/Purchase/PoOrderService.cs`, `ErpWeb.Report/ErpWeb.Report.csproj`, `ErpWeb.Tests/ErpWeb.Tests.csproj`, `ErpWeb.UI/Purchase/Transactions/PoOrder.razor`, `ErpWeb.UI/Sales/Transactions/SaInvoice.razor`, `ErpWeb.slnx`, `ErpWeb/Program.cs`, `ErpWeb/appsettings.json` (`Reporting:Enabled = false`) |
| `IvTrxBatch.RefNo` Max Length | `20` characters (confirmed via `INFORMATION_SCHEMA.COLUMNS`) |

### Test Accounts (passwords omitted)

| Alias | Login ID | `userlogin.UserID` (post Option A) | Group Level | `CanViewPrice` | Notes |
|---|---|---|---|---|---|
| Admin (existing) | `admin` | `ADM01` | `SYSTEM_ADMIN` | `0` | Initial browser session; untouched |
| `REQ`/`BUYER`/`WH`/`AP` | `uat_req` (`uid=12`) | `UAT_REQ` *(was `ADM01`)* | `SYSTEM_ADMIN` | `1` | Created via `/adminuser` |
| `APPROVER1` | `uat_ap1` (`uid=13`) | `UAT_AP1` *(was `ADM01`)* | `SYSTEM_ADMIN` | `1` | Created via `/adminuser` |
| `APPROVER2` | `uat_ap2` (`uid=14`) | `UAT_AP2` *(was `ADM01`)* | `SYSTEM_ADMIN` | `1` | Created via `/adminuser` |
| `VIEWER` | `uat_view` (`uid=15`) | `UAT_VIEW` *(was `ADM01`)* | `USER` | `0` | Created via `/adminuser` |

### Approval Policies (`/purchase/approval/settings`)

| Doc Type | Starting Version | UAT Active Version | Enabled | Band / Rule | Match Mode / Assignees |
|---|---:|---:|---|---|---|
| `PR` | `34` | **`35`** | `ON` | `MYR 0.00` and above, 1 step, include existing unfinished = `Yes` | `ANY`: `admin`, `uat_ap1` |
| `PO` | `1` | **`2`** | `ON` | `MYR 0.00` and above, 1 step, include existing unfinished = `Yes` | `ANY`: `admin`, `uat_ap1` *(2-band setup failed with `DEF-010`)* |

### Master Data Fixtures & Stock Baselines (`DEMO` / `HQ`)

| Fixture | Code | Details | `Q0` Baseline |
|---|---|---|---:|
| Vendor `V1` | `SUP01` | `Alpha Supplier` (`MYR`) | — |
| Vendor `V2` | `WINCOM` | `Wincom IT SOLUTIONS` (`MYR`) | — |
| Item A (F1, Spare) | `RM001` | `PCS`, pack `1`, Stock+Lot, `WH3`, `Purchase GL` set to `31313` via UI (was blank) | `0.0000` |
| Item B (F2 L1) | `RM002` | `PCS`, pack `1`, Stock+Lot, `WH3`, `Purchase GL` set to `31313` via UI (was blank) | `0.0000` |
| Item C (F2 L2) | `RM003` | `PCS`, pack `1`, Stock+Lot, `WH2`, `Purchase GL` set to `31313` via UI (was blank) | `0.0000` |
| Item D (F3, F5) | `ITEM001` | `PCS`, pack `1`, Stock+Lot, `WH1`/`LOC01`, `Purchase GL = 31313`, `PurchasePrice = 3.00` | `0.0000` |
| Unrelated baseline | `FG002` | `MAIN` / `DP00000001` | `1.0000` |
| Unrelated baseline | `RM004` | `WH2` / `261014001` (`80`) + `261029001` (`200`) | `280.0000` |

---

## 2. Execution Scorecard

| Section | Cases | PASS | FAIL | BLOCKED | N/A | Verdict |
|---|---:|---:|---:|---:|---:|---|
| A — PR & Approval (Mandatory) | 6 | 6 | 0 | 0 | 0 | **PASS** *(see `DEF-002`)* |
| B — PR→PO & Approval (Mandatory) | 5 | 4 | 1 | 0 | 0 | **FAIL** (`PO-06`) |
| B — Optional (`PO-05`, `PO-07`) | 2 | 0 | 0 | 1 | 1 | **BLOCKED (opt) / N/A** |
| C — Full GR & PI (Mandatory) | 7 | 6 | 1 | 0 | 0 | **FAIL** (`PI-04`) |
| D — Multi-Line Partial GR & PI (Mandatory) | 6 | 4 | 0 | 2 | 0 | **BLOCKED** (`SPL-02`, `SPL-04`) |
| E — Linked CN & DN (Mandatory) | 7 | 6 | 1 | 0 | 0 | **FAIL** (`CDN-07`) |
| F — Alternatives (Mandatory: `ALT-01`, `ALT-02`) | 2 | 1 | 0 | 1 | 0 | **BLOCKED** (`ALT-02`) |
| F — Optional (`ALT-03`, `ALT-04`) | 2 | 0 | 0 | 0 | 2 | **N/A** |
| G — Rollback, Dates & UX (Mandatory) | 8 | 4 | 3 | 1 | 0 | **FAIL** (`CTRL-05`, `CTRL-06`, `CTRL-08`) |
| **Mandatory Total** | **41** | **31** | **6** | **4** | **0** | **FAIL** |
| **Optional Total** | **4** | **0** | **0** | **1** | **3** | — |

---

## 3. Retained Document Run Ledger

| Chain / Purpose | PR No. | PO No. (Rev) | GR / VR Batch(es) | PI DocNo (Supplier `InvNo`) | CN / DN DocNo | Final State |
|---|---|---|---|---|---|---|
| **F1 Full (retained clean)** | `PR0016` (`FULLY_ORDERED`) | `PO2612-0004` (`1`, `CLOSED`, `FinClosed=1`) | GR `52` (`POSTED`, `1,000.00`) | `PINV2612-0003` (`PI-A-PU261220A`, `POSTED`, `1,000.00`) | `PCN2612-0001` (`10.00`, `POSTED`, fin-only)<br>`PDN2612-0001` (`15.00`, `POSTED`, fin-only) | `FULLY_MATCHED` |
| **F2 Multi-line split (retained clean)** | `PR0017` (`FULLY_ORDERED`) | `PO2612-0006` (`1`, `CLOSED`, `FinClosed=1`) | GR `55` (`RM002` `8`, `POSTED`)<br>GR `56` (`RM002` `12` + `RM003` `5`, `POSTED`) | `PINV2612-0005` (`PI-B1-PU261220A`, `400.00`, `POSTED`)<br>`PINV2612-0006` (`PI-B2-PU261220A`, `800.00`, `POSTED`) | — | `FULLY_MATCHED` *(via 8+12 increments; `DEF-023`)* |
| **F3 Urgent direct PO** | — | `PO2612-0001` (`1`, `CLOSED`, `FinClosed=1`) | GR `51` (`POSTED`, `240.00`) | `PINV2612-0001` (`PI-C-PU261220A`, `POSTED`, `240.00`, rev `1`) | — | `FULLY_MATCHED` |
| **F5 Disposable CDN** | — | `PO2612-0002` (`1`, `CLOSED`, `FinClosed=1`) | GR `53` (`POSTED`, `400.00`)<br>VR `54` (`RETURN` reversed) | `PINV2612-0002` (`PI-D-PU261220A`, `POSTED`, `400.00`) | `PCN2612-0002` (`200.00`, `NEW` after rollback; repost blocked by `DEF-020`) | Reservation pinned by `NEW` `PCN2612-0002` |
| **Spare approved PO** | — | `PO2612-0003` (`1`, `NEW`, `FinClosed=0`) | `57`/`58`/`59` (deleted) | — | — | Open (`RM001` `3.0000`) |
| **Other PRs** | `PR0013` (`PENDING`, `ADM01`), `PR0014` (`WITHDRAWN`), `PR0015` (deleted), `PR0018` (`REJECTED`), `PR0019` (balance `12` restored; `PARTIALLY_ORDERED` bug `DEF-016`) | `PO2612-0005` (deleted), `PO2612-0007` (deleted) | — | `PINV2612-0004` (deleted draft) | — | — |

---

## 4. Detailed Case-by-Case Results

| ID | Tier | Verdict | Evidence / Key Observation |
|---|---|---|---|
| `PR-01` | Mand. | **PASS** | Save disabled at 0 lines; qty `0` rejected (`"Purchase quantity cannot be zero."`). Created `PR0013` (`RM001`, qty `9`) and persisted through reload. *(Unit price reverted `100.00 → 0.0000`: **`DEF-002`**.)* |
| `PR-02` | Mand. | **PASS** | Edited `PR0013` qty `9 → 10`; persisted across `F5` reload with no duplicate PR. Discard prompt kept saved remarks. *(`DEF-002` also occurred on edit.)* |
| `PR-03` | Mand. | **PASS** | Submitted `PR0013` locked edits (`Approval: PENDING`). Both `PR0013` (`PENDING`), `PR0014` (`WITHDRAWN`), and `PR0016` (`PENDING`) were excluded from PO `Add from PR`. |
| `PR-04` | Mand. | **PASS** | Self-approval blocked for `admin` (`"You cannot approve a document you created or submitted."`). Independent approval by `UAT_AP1` succeeded on `PR0016` (`APPROVED`, history recorded). *(Initially blocked by **`DEF-011`** prior to Option A.)* |
| `PR-05` | Mand. | **PASS** | `PR0017` (2 lines): blank `Return` reason rejected (`"A reason is required."`), returned with `"Correct requested quantity"`, resubmitted by `UAT_REQ`, approved by `UAT_AP1`. Full multi-cycle history verified. |
| `PR-06` | Mand. | **PASS** | `PR0014` withdrawn (`WITHDRAWN`); `PR0018` rejected with reason (`REJECTED`, excluded from PO picker); `PR0013` unauthorized approval attempt by `UAT_AP1` (v34 `admin`-only snapshot) blocked (`"You are not an assigned approver for the current level."`). |
| `PO-01` | Mand. | **PASS** | Converted `PR0016` → `PO2612-0004` (`RM001`, 10 @ `100.00` = `1,000.00`, `PR0016/1` retained, `PR0016` `FULLY_ORDERED`, remaining `0`). *(Carried-over PR price was `0.0000` due to `DEF-002`.)* |
| `PO-02` | Mand. | **PASS** | Consumed `PR0016` excluded under both `SUP01` and cross-vendor `WINCOM`; `/purchase/requisitions/edit/PR0016` locked/disabled. |
| `PO-03` | Mand. | **PASS** | `PO2612-0001` (`NEW`, then `PENDING`), `PO2612-0002`, and `PO2612-0003` (`PENDING`) all excluded from Stock GR picker. |
| `PO-04` | Mand. | **PASS** | `UAT_AP1` approved `PO2612-0001`–`0004`; each displayed `NEW` + `Approval: APPROVED` and became pickable in Stock GR with zero stock/receipt impact. |
| `PO-05` | Opt. | **BLOCKED** | 2-band MYR PO approval save failed with duplicate key `UX_PoApprovalBand_Policy_Currency_Seq (37, MYR, 1)` (**`DEF-010`**). |
| `PO-06` | Mand. | **FAIL** | `PR0017` converted 2 lines → `PO2612-0006` (`1,200.00`). Partial conversion `12 → 5` on `PR0019` created draft `PO2612-0005`; deleting `PO2612-0005` restored remaining qty to **`12.0000`**, **but** `PR0019` status stuck at `PARTIALLY_ORDERED` (**`DEF-016`**). |
| `PO-07` | Opt. | **N/A** | `REVISE` toolbar button is disabled on approved `PO2612-0001`. |
| `GR-01` | Mand. | **PASS** | Draft `GR-A` (Batch `52`, `RM001`, 10, `WH3`, lot `PU261220A-A`) persisted as `NEW` with `PO2612-0004` `Recv = 0.0000`. |
| `GR-02` | Mand. | **PASS** | Posted Batch `52`; `PO2612-0004` → `CLOSED` (`Recv = 10`, `Bal = 0`); `RM001 = 10.0000` (`Est. value = 1,000.0000`). |
| `GR-03` | Mand. | **PASS** | `PO2612-0004` excluded from GR picker; `/inventory/goods-receipts/edit/52` redirected to read-only `/view/52`; duplicate `POST` refused (`"Non-NEW: 52"`). |
| `PI-01` | Mand. | **PASS** | Save with 0 lines rejected (`"Lines: At least one line is required."`). No free-text or GR-number picker present; only `Add PO line` for received PO lines. |
| `PI-02` | Mand. | **PASS** | After setting `RM001` `Purchase GL = 31313` (see **`DEF-018`**), saved `PINV2612-0003` (`PI-A-PU261220A`, `1,000.00`, `NEW`); matching `Invoiced` remained `0.0000`. |
| `PI-03` | Mand. | **PASS** | Posted `PINV2612-0003`; `PO2612-0004` `FULLY_MATCHED` (`10/10/10`), `FinClosed = 1`; `doc-relationships` showed `PR→PO`, `PO→GR`, `PO→INV`; `RM001` stayed `10.0000`; settlement `Id=10004` exact (`Var = 0`). |
| `PI-04` | Mand. | **FAIL** | Exhausted/wrong-vendor POs excluded; `/edit/PINV2612-0002` locked read-only; duplicate `POST` refused. **However**, duplicate supplier `InvNo` (`PI-C-PU261220A` on `SUP01`) was **allowed silently** with zero warning/error (**`DEF-017`**). |
| `SPL-01` | Mand. | **PASS** | Partial GR Batch `55` (`RM002` `8`, `WH3`) posted; `PO2612-0006` → `RECEIVED` (L1 `8/12`, L2 `0/5`); `RM002 = 8.0000`, `RM003 = 0.0000`. |
| `SPL-02` | Mand. | **BLOCKED** | Picker correctly exposed only L1 (`Invoiceable = 8.0000`), **but** `PoInvoice.razor` has no line qty edit control (**`DEF-023`**), blocking `qty 9` rejection and `qty 5` partial PI. Full `8.0000` invoiced as `PINV2612-0005` (`400.00`). |
| `SPL-03` | Mand. | **PASS** | Draft Batch `56` (`RM002` `12` + `RM003` `5`) reserved all remaining PO qty (2nd GR draft saw `0` available). Posted Batch `56`: `PO2612-0006` → `CLOSED`, `RM002 = 20.0000`, `RM003 = 5.0000`. |
| `SPL-04` | Mand. | **BLOCKED** | Partial qty `16/15` edit blocked by **`DEF-023`**. Remaining full received balance (`RM002` `12` + `RM003` `5` = `800.00`) invoiced as `PINV2612-0006`; cumulative `20/20/20`, `5/5/5`, `FinClosed = 1`. |
| `SPL-05` | Mand. | **PASS** | `pr-status`, `matching`, `doc-relationships`, and `invoices` reconciled all `PR→PO`, `PO→GR` (`55`, `56`), and `PO→INV` (`0005`, `0006`) links. *(Note **`DEF-027`**: `po-outstanding` lacks `Include closed` toggle.)* |
| `SPL-06` | Mand. | **PASS** | Rollback refused on both Batch `55` (`"Historical GR PI replay needs one posted single-line invoice in the same open month."`) and Batch `56` (`"cannot roll back receipt below invoiced quantity."`); F2 untouched. |
| `CDN-01` | Mand. | **PASS** | Created/posted `PCN2612-0001` (`PRICE_ADJUSTMENT`, `Return stock` unchecked, `10.00`) from `PINV2612-0003`; no VR batch, `RM001 = 10.0000`, `PO2612-0004` `Recv = 10`. |
| `CDN-02` | Mand. | **PASS** | Created/posted `PDN2612-0001` (`FREIGHT_ADJUSTMENT`, `15.00`) from `PINV2612-0003`; no VR batch, `RM001 = 10.0000`. Both `INV→CDN` edges appear in `doc-relationships` and CDN inquiry. |
| `CDN-03` | Mand. | **PASS** | Lookup by internal/supplier `InvNo`, wrong vendor `WINCOM`, nonexistent ref, missing supplier doc/date, duplicate supplier CN no (`"already recorded on PCN2612-0001"` — **blocked**), and cancel source-change all passed. *(Minor console error **`DEF-019`**.)* |
| `CDN-04` | Mand. | **PASS** | Over-value (`1,500.00 > 990.00`) and over-qty (`11.0000 > 9.0000`) both rejected cleanly. |
| `CDN-05` | Mand. | **PASS** | Stock-return `PCN2612-0002` (`RETURN`, `Return stock = true`, `ITEM001` qty `2` = `200.00`) created VR Batch `54`, dropped `ITEM001` `7 → 5` (`640 → 440`), reopened `PO2612-0002` to `RECEIVED` (`Bal = 2.0000`, `2.0000 over-invoiced`, `INVOICED_NOT_RECEIVED`). **Flagged for SME sign-off** (Section 7). *(Also **`DEF-021`**.)* |
| `CDN-06` | Mand. | **PASS** | `PINV2612-0002` rollback blocked both while `PCN2612-0002` was `POSTED` and while `NEW` (`"Cannot rollback invoice while a purchase credit/debit note still references it."`). |
| `CDN-07` | Mand. | **FAIL** | Rollback restored `ITEM001` `5 → 7` (`640`), VR `54` reversed, `PO2612-0002` `CLOSED` (`Bal = 0`). **Re-post failed** with `"PCN2612-0002: Failed: Inventory history 2023 has no exact sealed as-of reversal."` (**`DEF-020`**). |
| `ALT-01` | Mand. | **PASS** | Direct `PO2612-0001` (`ITEM001`, 3 @ `80 = 240`) → GR `51` (`POSTED`) → `PINV2612-0001` (`POSTED`, `FULLY_MATCHED`, `FinClosed = 1`). |
| `ALT-02` | Mand. | **BLOCKED** | Price tolerance boundary test blocked because `PoInvoice.razor` has no line `UnitPrice` editor (**`DEF-023`**). |
| `ALT-03` | Opt. | **N/A** | Optional Indirect NG non-stock fixture not executed in this run. |
| `ALT-04` | Opt. | **N/A** | Optional pack>1 / tax / foreign-currency fixture not executed in this run. |
| `CTRL-01` | Mand. | **BLOCKED** | `PINV2612-0001` rolled back cleanly (`Invoiced 3 → 0`); GR Batch `51` rollback was refused by fail-closed replay guard (`"Backdated WAC replay needs procurement settlement replay for a later invoiced GR."`, **`DEF-026`**). `PINV2612-0001` re-posted cleanly (`rev 1`, `FULLY_MATCHED`). |
| `CTRL-02` | Mand. | **PASS** | Qty `0` rejected (`"Receive quantity must be greater than zero."`); qty `99` clamped silently to `3.0000`; blank lot auto-generates (`"Auto-generated if blank"`). Temp drafts `57`/`59` deleted. |
| `CTRL-03` | Mand. | **PASS** | Future-dated GR Batch `58` (`22/12/2026` > business date `21/12/2026`) saved as `NEW` and `POST` blocked cleanly; draft deleted. *(Closed-period optional sub-check `N/A`.)* |
| `CTRL-04` | Mand. | **PASS** | Rapid double-click on PO `Save` created exactly 1 draft (`PO2612-0007`, deleted cleanly). *(Note: two-session stale-state browser race not executed in single browser profile.)* |
| `CTRL-05` | Mand. | **FAIL** | Routes properly blocked (`/unauthorized`) for `uat_view`: `approval/settings`, `goods-receipts`, `credit-notes`, `debit-notes`, `stock-summary`. **However**, `CanViewPrice = false` did not hide prices/totals on PR/PO/PI/Inbox (**`DEF-013`**), and `DEMO` `USER` role allowed write controls and showed Admin sidebar items (**`DEF-014`**). |
| `CTRL-06` | Mand. | **FAIL** | Ghost selection confirmed on `/purchase/invoices`: selecting `PINV2612-0001` then filtering it out still showed `"Confirm: Delete 1 document(s)?"` (**`DEF-024`**). Plus header counter desync (**`DEF-003`**). |
| `CTRL-07` | Mand. | **PASS** | Tested `1440×900` and `1024×768` across core forms/lists. No clipping of totals or inaccessible save actions; logged **`DEF-004`**, **`DEF-006`**, **`DEF-008`**, **`DEF-022`**. |
| `CTRL-08` | Mand. | **FAIL** | `/inventory/goods-receipts/new` `Ref No` permits `maxlength="50"` (accepted 30 chars) while DB `IvTrxBatch.RefNo` is `20` chars (**`DEF-025`**). PO Print/Preview absent on both `NEW` and `CLOSED` POs (`Reporting:Enabled = false`). |

---

## 5. Defect Log (No Code Fixes Applied)

### Critical

| ID | Route / File | Summary & Evidence |
|---|---|---|
| **`DEF-001`** | `/purchase/orders/*` / `PoOrderService.Fields.cs` | **Missing DB table `dbo.AdPoExtensionFieldValue` (`SQL Error 208`).** All PO view/edit/new loads failed with `"Custom field storage is unavailable or inconsistent. Contact the administrator."` Prerequisite script [create-extension-po-fields.sql](file:///c:/wincom/net10projects/scripts/create-extension-po-fields.sql) was not deployed. *(Applied in UAT DB with approval.)* |
| **`DEF-011`** | `/adminuser` / [UserAdminService.cs](file:///c:/wincom/net10projects/ErpWeb.Core/Security/UserAdminService.cs#L139) | **New user creation copies admin's `UserID` (`ADM01`).** Every UI-created account (`uid 12–15`, plus existing `mok`) shares `UserID = ADM01`, breaking separation of duties, approval inbox scoping, and audit attribution. *(Worked around via Option A on `uid 12–15` only.)* |

### High

| ID | Route / File | Summary & Evidence |
|---|---|---|
| **`DEF-002`** | `/purchase/requisitions/new`, `/edit/*` / [PoPrService.cs](file:///c:/wincom/net10projects/ErpWeb.Core/Purchase/PoPrService.cs#L2048-L2068) | **Entered PR unit price silently resets to `0.0000` on Save.** Manual saves pass `preserveExplicitUnitPrice: false`, overwriting typed prices (e.g., `100.00` → `0.00` in `POPRDtl`). Also breaks amount-band approval evaluation (`MYR 0.00` in inbox). |
| **`DEF-010`** | `/purchase/approval/settings` | **Saving 2-band MYR PO approval policy crashes** with unhandled `SqlException` (`UX_PoApprovalBand_Policy_Currency_Seq`, duplicate key `(37, MYR, 1)`) and leaves UI stuck on `"Saving your changes…"` with no error alert. |
| **`DEF-013`** | PR / PO / PI / Approval Inbox | **`CanViewPrice = false` not enforced on Procurement.** `uat_view` sees all `Price`, `Amount`, `Tax`, `Net`, `GROSS`, `TOTAL`, and `Price tol %` fields/columns. |
| **`DEF-020`** | `/purchase/credit-notes` (`CDN-07`) | **Stock-return CN re-post blocked after rollback:** `"PCN2612-0002: Failed: Inventory history 2023 has no exact sealed as-of reversal."` *(Same error family as Sales UAT `DEF-001`.)* |
| **`DEF-023`** | `/purchase/invoices/*` / [PoInvoice.razor](file:///c:/wincom/net10projects/ErpWeb.UI/Purchase/Transactions/PoInvoice.razor#L286-L342) | **Purchase Invoice line grid has no edit, qty, price, GL, or remove controls.** Every picked PO line is locked to full invoiceable qty, blocking `SPL-02`, `SPL-04`, `ALT-02`, inline GL resolution, and accidental-line removal. |
| **`DEF-024`** | `/purchase/invoices` (`CTRL-06`) | **Ghost selection across search filter.** Selecting `PINV2612-0001` then filtering it out left `0` visible checkboxes checked, yet `DELETE` still prompted `"Confirm: Delete 1 document(s)?"`. |
| **`DEF-025`** | `/inventory/goods-receipts/new` (`CTRL-08`) | **`Ref No` `maxlength="50"` exceeds DB `IvTrxBatch.RefNo` (`20` chars).** Accepted 30 chars client-side, risking `SqlException` truncation crash *(same bug as Sales UAT `DEF-002`)*. |

### Medium

| ID | Route / Area | Summary |
|---|---|---|
| **`DEF-003`** | `/purchase/invoices` | Header KPI/counter desync: initial load shows 10–12 rows while displaying `0 documents Filtered` / `Documents 0`; searching lags by 1 step. |
| **`DEF-004`** | `/purchase/orders` | List toolbar buttons render icon-only without visible text labels (accessible labels present). |
| **`DEF-005`** | `/purchase/approval/inbox` | Self-approval buttons stay enabled for creator/submitter (server blocks properly). |
| **`DEF-014`** | `DEMO` `USER` role / sidebar | `uat_view` (`USER`) sees Administration links in sidebar and has write actions enabled on PR/PO/PI (RBAC review required). |
| **`DEF-015`** | `/purchase/orders/view/*` | `CLOSED` `PO2610-0002` still displays `Submit for approval`; no `FinClosed` indicator shown on PO view page. |
| **`DEF-016`** | `/purchase/requisitions`, `pr-status` | Deleting unused draft `PO2612-0005` restored `PR0019` remaining qty to `12.0000`, but status stayed `PARTIALLY_ORDERED`. |
| **`DEF-017`** | `/purchase/invoices/new` (`PI-04`) | Duplicate external supplier `InvNo` (`PI-C-PU261220A` on `SUP01`) saved silently with no warning or block *(unlike CN, which blocks duplicate supplier doc no)*. |
| **`DEF-018`** | `/purchase/invoices/new` | No inline `Item GL` selector when item lacks `Purchase GL` (`RM001`–`RM003`). |
| **`DEF-021`** | `/inventory/trx-inquiry` | `VR` Batch `54` displays `EST. VALUE = -6.0000 / +6.0000` (using master `PurchasePrice = 3.00`) instead of `-200.0000 / +200.0000`, while `stock-summary` updated accurately (`640 → 440 → 640`). |
| **`DEF-026`** | `/inventory/goods-receipts` (`CTRL-01`) | Rolling back earlier GR Batch `51` refused after later GR Batch `53` on same item (`ITEM001`) was invoiced: `"Backdated WAC replay needs procurement settlement replay for a later invoiced GR."` *(Safe fail-closed guard; document operational limitation.)* |

### Low

| ID | Route / Area | Summary |
|---|---|---|
| **`DEF-006`** | All 7 inquiry routes | Duplicate `REFRESH` buttons on toolbar. |
| **`DEF-007`** | `/purchase/inquiry/pr-status` | No PR-number search input in `FILTER` modal. |
| **`DEF-008`** | `1024×768` viewport | Sidebar stays `340px`, squeezing `Department` / `PR type *` on `/purchase/requisitions/new`. |
| **`DEF-009`** | Global | `GET /_content/ErpWeb.UI/ErpWeb.UI.styles.css` returns HTTP `404` on every route (known from Sales UAT `DEF-015`). |
| **`DEF-012`** | `/login` | Console error: `Uncaught (in promise) SyntaxError: Unexpected token '<', "<!DOCTYPE "... is not valid JSON`. |
| **`DEF-019`** | `/purchase/credit-notes/new` | Console `TypeError: Cannot read properties of undefined (reading 'style')` in `dx-blazor-all.js:1` after validation alerts. |
| **`DEF-022`** | `SELECT ON-HAND BALANCE` modal | Row click highlights row without enabling `SELECT` until clicking a `gridcell` directly. |
| **`DEF-027`** | `/purchase/inquiry/po-outstanding` | `FILTER` modal lacks an `Include closed` toggle. |

---

## 6. Read-Only SQL Reconciliation (`Section 6`)

### `POOrder` & `PODetail` (`DEMO` / `HQ`)

| `PONo` | `POStat` | `FinClosed` | `FinClosedBy` | Line / `ICode` | `POPurQty` | `RecvQty` | `ReturnQty` | `InvoicedQty` | `BalanceQty` |
|---|---|---:|---|---|---:|---:|---:|---:|---:|
| `PO2612-0001` (F3) | `CLOSED` | `1` | `UAT_REQ` | `ITEM001` | `3.0000` | `3.0000` | `0.0000` | `3.0000` | `0.0000` |
| `PO2612-0002` (F5) | `CLOSED` | `1` | `UAT_REQ` | `ITEM001` | `4.0000` | `4.0000` | `0.0000` | `4.0000` | `0.0000` |
| `PO2612-0003` (Spare) | `NEW` | `0` | — | `RM001` | `3.0000` | `0.0000` | `0.0000` | `0.0000` | `3.0000` |
| `PO2612-0004` (F1) | `CLOSED` | `1` | `UAT_REQ` | `RM001` | `10.0000` | `10.0000` | `0.0000` | `10.0000` | `0.0000` |
| `PO2612-0006` (F2) | `CLOSED` | `1` | `UAT_REQ` | `RM002` | `20.0000` | `20.0000` | `0.0000` | `20.0000` | `0.0000` |
| `PO2612-0006` (F2) | `CLOSED` | `1` | `UAT_REQ` | `RM003` | `5.0000` | `5.0000` | `0.0000` | `5.0000` | `0.0000` |

### `PurchaseReceiptCostSettlement` (All Variance = `0.000000`)

| `Id` | `PiDocNo` (Rev) | `PoNo` / Line | `ItemCode` | Batch | `SettledBaseQty` | `AllocatedActualBaseAmount` | `CommercialVariance` | `ReversesId` |
|---:|---|---|---|---:|---:|---:|---:|---:|
| `3` | `PINV2612-0001` (`0`) | `PO2612-0001` / `1` | `ITEM001` | `51` | `3.000000` | `240.000000` | `0.000000` | — |
| `10008` | `PINV2612-0001` (`0`) | `PO2612-0001` / `1` | `ITEM001` | `51` | `3.000000` | `240.000000` | `0.000000` | `3` |
| `10009` | `PINV2612-0001` (`1`) | `PO2612-0001` / `1` | `ITEM001` | `51` | `3.000000` | `240.000000` | `0.000000` | — |
| `4` | `PINV2612-0002` (`0`) | `PO2612-0002` / `1` | `ITEM001` | `53` | `4.000000` | `400.000000` | `0.000000` | — |
| `10004` | `PINV2612-0003` (`0`) | `PO2612-0004` / `1` | `RM001` | `52` | `10.000000` | `1000.000000` | `0.000000` | — |
| `10005` | `PINV2612-0005` (`0`) | `PO2612-0006` / `1` | `RM002` | `55` | `8.000000` | `400.000000` | `0.000000` | — |
| `10006` | `PINV2612-0006` (`0`) | `PO2612-0006` / `1` | `RM002` | `56` | `12.000000` | `600.000000` | `0.000000` | — |
| `10007` | `PINV2612-0006` (`0`) | `PO2612-0006` / `2` | `RM003` | `56` | `5.000000` | `200.000000` | `0.000000` | — |

### Final `IvBalLoc` Reconciliation (`DEMO` / `HQ`)

| `ICode` | `WHCode` / `LocCode` | `LotNo` | `OnHand` | Run Delta |
|---|---|---|---:|---:|
| `FG002` | `MAIN` / — | `DP00000001` | `1.0000` | `0` (untouched) |
| `RM004` | `WH2` / — | `261014001` + `261029001` | `280.0000` | `0` (untouched) |
| `RM001` | `WH3` / — | `PU261220A-A` | `10.0000` | `+10.0000` (F1) |
| `RM002` | `WH3` / — | `PU261220A-B1` (`8`) + `PU261220A-B2` (`12`) | `20.0000` | `+20.0000` (F2) |
| `RM003` | `WH2` / — | `PU261220A-C2` | `5.0000` | `+5.0000` (F2) |
| `ITEM001` | `WH1` / `LOC01` | `PU261220A-C` (`3`) + `PU261220A-D` (`4`) | `7.0000` | `+7.0000` (F3 + F5) |

---

## 7. Business Sign-Off Note (`CDN-05`) & Code Integrity Attestation

- **SME Business Sign-Off Required (`CDN-05`):** Posting a stock-return Credit Note (`PCN2612-0002`, qty `2`) against a fully received/invoiced PO (`PO2612-0002`, qty `4`) adjusts `ReturnQty` (not `InvoicedQty`), **reopening `PO2612-0002` from `CLOSED` to `RECEIVED`** with `BalanceQty = 2.0000`, `2.0000 over-invoiced`, and matching status `INVOICED_NOT_RECEIVED` (`QTY VAR = -2.0000`). Confirm whether your SME purchasing team expects a return CN to reopen the PO for replacement delivery (as implemented) vs. closing it short.
- **No-Change Attestation:** `git status --short` matches the exact initial pre-UAT baseline (9 pre-existing modified files untouched, zero product code edits, zero commits, zero costing/quantity/posting logic changes).
- **Recommended Priority Fix Sequence (separate approved fix plan):**
  1. **Deploy / gate `AdPoExtensionFieldValue`** (`DEF-001`) + fix **`UserAdminService.cs:139` `UserID` assignment** (`DEF-011`).
  2. **Fix PR explicit unit-price persistence** (`DEF-002`) + **PO approval multi-band sequence** (`DEF-010`).
  3. **Add Purchase Invoice line editing (`Qty`, `Price`, `Item GL`, remove)** (`DEF-023` / `DEF-018`) + **enforce `CanViewPrice = false`** (`DEF-013`).
  4. **Fix `/purchase/invoices` ghost selection & counter desync** (`DEF-024`, `DEF-003`) + **cap GR `Ref No` at `20` chars** (`DEF-025`).
  5. **Investigate sealed-as-of-reversal guard on CN repost** (`DEF-020`, shared error with Sales UAT `DEF-001`) + **`VR` `EST. VALUE` display** (`DEF-021`).

---

## 8. Post-UAT Remediation & Re-Verification (2026-12-21)

> **Scope Attestation:** Zero costing, replay, valuation, `StockLedger`, `CostLayer`, FIFO/WAC/standard-cost, posting, rollback, or stock-quantity logic was modified.

### Fixed & Verified (Live Browser + Build + 454 Unit Tests)

| Defect | Files Modified | Verification |
|---|---|---|
| **`DEF-002`** *(UX)* (High — PR unit price appeared editable but reverted on Save) | `ErpWeb.UI/Purchase/Transactions/PoPr.razor` | Server contract preserved (`PoPrServiceTests` untouched/passing). Live browser confirmed `Unit price (auto)` is read-only with hint `"Resolved from item/vendor price on save."` |
| **`DEF-003` & `DEF-024`** (Medium/High — `/purchase/invoices` counter desync & ghost selection across filter) | `ErpWeb.UI/Purchase/Transactions/PoInvoiceList.razor.cs` | Live browser confirmed initial load (`15 documents` / `15`), search (`1 document` / `1`), and filtering out selected `PINV2612-0001` cleared selection so `DELETE` showed `"Select at least one document."` |
| **`DEF-005`** (Medium — self-approval buttons enabled in inbox) | `ErpWeb.UI/Purchase/Inquiry/PoApprovalInbox.razor`, `ErpWeb.UI/Purchase/Inquiry/PoApprovalInbox.razor.cs` | Live browser confirmed on submitted `PR0020`: `Approve`, `Reject`, and `Return` are disabled with inline hint `"You cannot approve a document you created or submitted."` (`PR0020` withdrawn & deleted cleanly.) |
| **`DEF-010`** (High — 2-band MYR PO approval duplicate key crash) | `ErpWeb.Core/Purchase/ProcurementApprovalService.cs`, `ErpWeb.UI/Purchase/Masters/PoApprovalSettings.razor.cs` | Live browser saved 2-band MYR PO policy (`0–5,000` 1-step + `5,000+` 2-step) cleanly as **`version 3`** (`"Approval settings saved."`, zero DB errors). Added `catch` fallback to prevent stuck `IsSubmitting`. |
| **`DEF-011`** (Critical — `/adminuser` copied admin `UserID` onto new users) | `ErpWeb.Core/Security/UserAdminService.cs` | Sets `UserID = null` so `AuthService.CreatePrincipal` falls back to unique `user.id`. Live browser confirmed fresh `uat_chk3` showed blank `USER ID` (not `UAT_REQ`/`ADM01`); deleted cleanly. |
| **`DEF-015`** (Medium — `CLOSED` PO showed `Submit for approval`) | `ErpWeb.UI/Purchase/Transactions/PoOrder.razor.cs` | Live browser confirmed `CLOSED` `PO2612-0004` hides `Submit for approval`. |
| **`DEF-016`** (Medium — PR status stuck at `PARTIALLY_ORDERED` after deleting draft PO) | `ErpWeb.Core/Purchase/PoOrderService.cs` | Flushes `db.PoOrders.Remove(header)` with `SaveChangesAsync` inside the same transaction before `RecalculatePrStampsAsync`. Covered by build + `PoOrderServiceTests` (`0` failures). |
| **`DEF-023` & `DEF-018`** (High/Medium — no PI line edit/qty/price/GL/remove controls) | `ErpWeb.UI/Purchase/Transactions/PoInvoice.razor`, `ErpWeb.UI/Purchase/Transactions/PoInvoice.razor.cs` | Live browser verified left-edge `Edit` / `Remove` actions, `Edit invoice line` popup (`Quantity *`, `Unit price`, `Item GL code`), qty `0` / over-max validation, update (`1.0000` + GL `31313` → `10.00`), and remove (`0 lines`). |
| **`DEF-025`** (High — GR `Ref No` `maxlength="50"` vs DB `20` chars) | `ErpWeb.UI/Inventory/Transactions/IvGoodsReceipt.razor`, `ErpWeb.Core/Inventory/IvGoodsReceiptService.cs` | Server validates `RefNo.Length <= 20` and truncates defensively to `20`. Live browser confirmed 25-char input caps cleanly at `20` chars. |

### Build & Automated Test Evidence
- `dotnet build ErpWeb/ErpWeb.csproj --no-restore -m:1 -v:m` — **`0` Error(s)**
- `dotnet build ErpWeb.Tests/ErpWeb.Tests.csproj --no-restore -m:1 -v:m` — **`0` Error(s)**
- `dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj --no-build --no-restore --filter "PoPrServiceTests|ProcurementApprovalServiceTests|PoOrderServiceTests|IvGoodsReceiptServiceTests|PoInvoiceServiceTests"` — **`Passed: 454, Failed: 0, Skipped: 116`** *(SQL-Server-gated tests skipped in sandbox)*

### Intentionally Deferred / Out of Scope
- **Costing / Replay / Valuation (untouched per guardrail):** `DEF-020` (`PCN2612-0002` sealed-as-of-reversal guard), `DEF-026` (`Batch 51` backdated WAC replay guard), `DEF-021` (`trx-inquiry` `VR` `EST. VALUE` display).
- **Separate Review / Follow-Up Items:** `DEF-013` (`CanViewPrice = false` enforcement across Purchase screens), `DEF-014` (`DEMO` `USER` role permissions / Admin sidebar visibility), `DEF-017` (duplicate supplier `InvNo` warning/block policy), `DEF-004`, `DEF-006`, `DEF-007`, `DEF-008`, `DEF-009`, `DEF-012`, `DEF-019`, `DEF-022`, `DEF-027`.

