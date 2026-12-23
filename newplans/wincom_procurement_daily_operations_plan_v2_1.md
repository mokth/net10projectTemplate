# Wincom ERP — Procurement Daily Operations & Usability
## V2.1 — Agent-Ready Implementation Specification
23 December 2026 | `mokth/net10projectTemplate` | `main` | HEAD `24bc438856454e0b9fe8351553bcfe8fcdcd4257`

### Review Verdict & Execution Status
**APPROVED FOR BOUNDED UI IMPLEMENTATION (Phases 0 → 1A → 1B first; Phases 2–3 conditional).**
This V2.1 updates V2 to remove unattended AI-agent execution blockers:
1. Isolates work from uncommitted QA edits via a clean `git worktree` (or prior QA commit).
2. Streamlines Phase 0 into a fast preflight and fixes the self-halting rule on pre-existing out-of-scope defects (`CanViewPrice`, duplicate supplier invoices).
3. Tightens DevExpress grid/editor, lot-staging rollback, vendor-revert, and decimal-rounding edge cases.
4. Separates **Agent Implementation Gates (Phases 0–3)** from the **Human UAT, SQL Concurrency & Commercial Pilot Checklist (Phase 4)**.

Approval is strictly for bounded UI implementation, **not customer deployment or any change to business authorities, Core/Model, SQL, posting, or costing**.

---

## MANDATORY EXECUTION MODE (AGENT RULES)
- **Worktree Isolation (Mandatory First Step):** Local uncommitted QA edits exist in receipt pages and related services. **DO NOT** stash, reset, revert, or edit on top of dirty files. Either confirm the user has committed QA work on its own branch, or create an isolated `git worktree` off `HEAD` (`git worktree add ../erp-proc-ui -b feat/procurement-daily-ops-ui`) and execute all phases there so both tracks merge cleanly later.
- **Execution Order:** Execute `Phase 0 -> Phase 1A -> Phase 1B`. Run `Phase 1A` and `Phase 1B` as separate, focused commits. Execute `Phase 2` and `Phase 3` only after `1A` and `1B` pass their gates and only where their conditional triggers are met.
- **Stop vs. Log Rule:**
  - **STOP** immediately on: a material conflict with current source code, a failed build, a newly introduced test/browser regression, or a defect that breaks the safe execution of the changed UI workflow. Report failed gate, root cause, affected files, changes made, and safest correction.
  - **LOG (DO NOT STOP)** on: pre-existing out-of-scope defects already identified in this spec (e.g., `CanViewPrice` enforcement gaps, duplicate supplier invoice policy, historical costing/replay backlog, or unprovisioned SQL Express scratch catalogs). Record them in the issue log as independent release blockers without halting UI phases.
- **Integrity Rules:** Never waive/suppress failing tests, auto-retry mutating commands, change protected business logic, or mark an unavailable/skipped test as passed. Never operate on live customer databases.

---

## Objective
For 5–20-user Malaysian SMEs, optimize high-frequency daily clerk tasks before adding features:
1. **Goods Receipt (1A — Highest Warehouse ROI):** Eliminate accidental bulk-selection on broad searches, fix partial-import staging/rollback, and allow direct partial-quantity entry in the PO picker.
2. **Purchase Invoice (1B — Highest AP ROI):** Fix async vendor/picker race conditions, stabilize row keying, show PO aggregate quantity breakdown, and allow direct partial-quantity entry in the PO picker.
3. **PR/PO & CN/DN Ergonomics (2 — Conditional):** Reduce vertical clutter on `1366×768` viewports without losing form state or validation visibility; add a concise pre-post review for physical stock-return CNs.
4. **Workbench Handoffs (3 — Scoped):** Provide permission-checked quick links and searchable supplier filters without fragile untrusted prefill state.

---

## Confirmed Source Defects & Required Corrections
*Paths relative to repository root.*

| Severity | Verified Source & Finding | Required Correction |
|---|---|---|
| **High** | `ErpWeb.UI/Inventory/Transactions/IvGoodsReceipt.razor.cs` `SearchPoLinesAsync` (lines ~343–378) selects ALL returned rows, including on empty/broad search. `IvGoodsReceiptService.cs` caps results at 50 before deriving `AvailableQty`; zero-available rows can remain. | Start with no selection. Disable/filter `AvailableQty <= 0`. Provide a 1-click **"Select all N eligible lines"** action only for a single identified PO/revision (loaded rows only). |
| **High** | `IvGoodsReceipt.razor.cs` `AddFromPoAsync` awaits location/lot resolution and mutates `Lines` progressively; late failure leaves partial lines without `RenumberLines` or `_isDirty`. | Use a dedicated import-busy guard, clone `reservedLotsByItem`, and stage all `IvGoodsReceiptLineVm` rows off `Lines`. Commit `Lines` + staged lots atomically only if all rows succeed. |
| **High** | `IvGoodsReceiptService.cs` persists `FrPurQty` = rounded PO `BalanceQty`, whereas newly imported UI `FrPurQty` = `AvailableQty` (Balance minus NEW drafts). | Clarify labels ("Source qty / limit" with explanatory hint) so persisted snapshots are never misrepresented as live availability. |
| **High** | `ErpWeb.UI/Purchase/Transactions/PoInvoice.razor.cs` `OnVendorChanged` and `LoadPoPickerPageAsync` lack request-generation guards. `AddSelectedPoLines` keys off objects/amount-dependent `DisplayText`. | Add incrementing request-generation guards, key strictly by `(PoNo, Revision, LineNo)`, cache `_committedVendorCode` with a revert guard, and lock Add until valid. |
| **Medium** | `AddFromPoAsync` and `AddSelectedPoLines` default to full available quantity; partial receipts/invoices require opening per-line edit popups afterward. | Add explicit UI-only per-selected-row quantity input (`DxSpinEdit`) in both pickers, defaulting to full available qty. Preserve server validation and line popups. |
| **Medium** | `PoInvoiceService.cs` `SearchInvoiceablePoLinesAsync` already returns `OrderedQty`, `RecvQty`, `ReturnQty`, `InvoicedQty`, `NetReceivedQty`, `InvoiceableQty`. | Display these existing values in a compact disclosure in the picker, explicitly labeled as PO aggregate values (not individual GRN allocation). |
| **Medium** | `PoCdn.razor.cs` `OnPostAsync` posts directly. `PoInvoice` Type `CN` is Quantity Correction (PO/GR), distinct from financial `PoCdn`. | Add a compact pre-post review modal for physical stock-return CNs only; reuse `OnPostAsync`; keep Type `CN` completely separate. |

---

## Scope, Files & Non-Goals

### Allowed Application Files (Strict Boundary)
All production code edits are strictly limited to these verified UI paths (and their scoped `.css` files if needed):
- **Phase 1A:** `ErpWeb.UI/Inventory/Transactions/IvGoodsReceipt.razor`, `.razor.cs`, `.razor.css`
- **Phase 1B:** `ErpWeb.UI/Purchase/Transactions/PoInvoice.razor`, `.razor.cs`, `.razor.css`
- **Phase 2 (Conditional):**
  - `ErpWeb.UI/Purchase/Transactions/PoPr.razor`, `.razor.cs`, `.razor.css`
  - `ErpWeb.UI/Purchase/Transactions/PoOrder.razor`, `.razor.cs`, `.razor.css`
  - `ErpWeb.UI/Purchase/Transactions/PoCdn.razor`, `.razor.cs`, `.razor.css`
  - `ErpWeb.UI/Purchase/Inquiry/PoApprovalInbox.razor` (only for reproduced layout/viewport issues)
- **Phase 3 (Conditional):** `ErpWeb.UI/Purchase/Inquiry/PoProcurementWorkbench.razor`, `.razor.cs`, `.razor.css`
- **Tests & Evidence:** `ErpWeb.Tests/ErpWeb.Tests.csproj` (focused UI-view-state/parity tests using existing test patterns; no new test frameworks) and `plans/procurement_daily_operations_uat.md`.

### Reference-Only Files (DO NOT MODIFY)
`IvGoodsReceiptList.razor.cs`, `PoInquiryPageBase.cs`, `PoInquiryNavigation.cs`, `DocumentReturnNavigation.cs`, `PoSupplierPicker.razor`, `PoPrList.razor.cs`, `PoOrderList.razor.cs`, `PoInvoiceList.razor.cs`.

### Hard Non-Goals (Do-Not Rules)
- **MUST NOT** edit `ErpWeb.Core`, `Model`, SQL, migrations, EF schemas, lock ordering, `CostLayer`/FIFO/WAC, pricing, posting/rollback, quantity/valuation, grants, e-Invoice, or approval authorities.
- **MUST NOT** add new NuGet/npm packages, modify global CSS/sidebar/shared controls, auto-post, auto-approve, allocate invoices to specific GRNs, or hide required fields.
- **MUST NOT** bypass period, future-date, stock, approval, authorization, or row-version guards.

---

## Agent Implementation Phases

### Phase 0 — Fast Preflight (Target: < 10 minutes)
1. **Git & Isolation:** Record branch, `HEAD`, and `git status`. Set up a clean `git worktree` if uncommitted QA edits exist in `IvGoodsReceipt*`.
2. **Build & Fast Test Baseline:** Run `dotnet build ErpWeb.slnx` and focused baseline service tests (`IvGoodsReceiptServiceTests`, `PoInvoiceServiceTests`, `PoPrServiceTests`, `PoOrderServiceTests`, `PoCdnServiceTests`, `PoPurchaseInquiryWorkbenchTests`, `DocumentReturnNavigationTests`).
3. **Environment Check:** Verify whether the disposable test DB and browser/Playwright runner boot cleanly. Check (read-only) if SQL Express scratch env vars (`ERPWEB_MULTI_WAC_SQL_TEST_CONNECTION`, `SqlServerTestConnection`) are provisioned—if not, log them as `PRE-RELEASE / UNPROVISIONED` and proceed.
4. **Baseline Interaction Count:** Record current click/interaction counts for: (a) 5-line full GR, (b) 3-line partial GR, (c) 2-line partial PI.
- **Phase 0 Gate:** Clean worktree, green build, green baseline service tests, and verified browser test runner.

---

### Phase 1A — Goods Receipt (`IvGoodsReceipt.razor/.cs/.css`)
1. **Async Generation Guard (`SearchPoLinesAsync`):**
   - Capture receipt type, trimmed search, route/new-edit identity, and an incrementing `_poSearchGen` before each async call.
   - Publish results only if `_poSearchGen` is still current, popup is open, and user is authorized. Invalidate on close, receipt-type change, navigation, new search, and disposal. Never let an older `finally` block clear a newer request's busy flag.
   - Preserve previous `Lines`; clear stale picker selection immediately; show actionable error text on failure.
2. **Safe Selection & Full-GR Ergonomics:**
   - **Remove** `SelectedPoPickerRows = PoPickerRows.ToList()`. Start with empty selection.
   - Key rows by `RowKey = (PoNo, Revision, LineNo)`. Disable/filter rows with `AvailableQty <= 0` and exclude keys already present in `Lines`.
   - **1-Click Full-GR Button:** When loaded eligible rows belong to a single PO/revision (or via a single-PO selector when multiple POs appear), display a prominent **"Select all N eligible lines for PO {PoNo} rev {Rev}"** button. Keep routine full GR at 1 click while forbidding ambiguous cross-PO select-all.
   - Display loaded count (max 50), selection count, supplier, PO/rev, item description, purchase UOM. If 50 results returned, show: *"Search may be incomplete; refine by PO number or item."*
3. **Inline Draft Quantity Input (`DxSpinEdit` inside `DxGrid`):**
   - Maintain a UI-only dictionary keyed by `RowKey`, initialized to `row.AvailableQty` when a row is selected.
   - **DevExpress Event Isolation:** Wrap the `DxSpinEdit` cell with `@onclick:stopPropagation="true"` and `@onmousedown:stopPropagation="true"` so clicking/typing inside the input never toggles row selection or steals focus.
   - Validate exact decimal `> 0` and `<= row.AvailableQty` at 4-decimal precision. Invalid input stays visible with a row error and disables the Add button. Clear draft quantities on deselection, search change, or type change.
4. **Atomic Staging (`AddFromPoAsync`):**
   - Guard re-entrancy with a dedicated `_isImportingPoLines` flag (disabling type/search/close/add/save/line mutations while active). Check `CanEditDocument`, `!IsSubmitting`, and `CanMaintainLinesAsync` before and after awaited calls.
   - Snapshot selected rows, draft quantities, and `_poSearchGen`. Revalidate against duplicate keys in `Lines`.
   - **Clone `reservedLotsByItem`** into a local staging dictionary before the loop. Stage all new `IvGoodsReceiptLineVm` objects (using existing `ResolveDefaultWarehouse`, `ResolveDefaultLocationAsync`, `AllocateLotAsync`, `DefaultItemStatus`, QA, and expiry fields) into a local list.
   - Commit the staged list to `Lines` and commit the staged `reservedLotsByItem` **only** if all rows succeed and generation is still current. Then call `RenumberLines`, set `_isDirty = true`, and show imported count.
   - On failure: discard staged lines and staged lot map; leave `Lines` and `reservedLotsByItem` untouched; retain valid picker selections and report the failing item. **Do not** add new DB lot reservations/releases.
5. **Labels & Existing Contracts:**
   - Caption `FrPurQty` as **"Source qty / limit"** with hint clarifying it is a snapshot, not live availability.
   - Picker columns: "PO balance", "Draft qty (NEW receipts)", "Available to select". Main grid: "Receive qty" (`ToRecvQty`), "Stock qty" (`ToStdQty` via `PoOrderCalc.ComputeStdQty`), purchase/stock UOM, Revision, description. Preserve line edit popup, QA controls, and existing Save-to-list flow (no auto-post).
- **Phase 1A Gate:** Green build, `IvGoodsReceiptServiceTests` + new UI-state/staging unit tests pass, browser tests `GR1–GR4` pass at `1366×768` and `1440×900`, zero extra clicks on full GR, and ≥20% fewer interactions on partial GR. Commit Phase 1A before starting 1B.

---

### Phase 1B — Purchase Invoice (`PoInvoice.razor/.cs/.css`)
1. **Scope:** Apply picker enhancements only to ordinary `Type INV`. Keep `Type CN` (Quantity Correction) on its existing path and verify in regression.
2. **Vendor Change & Race Guards (`OnVendorChanged`):**
   - Track `_committedVendorCode` and a re-entrancy guard `_revertingVendor`.
   - If draft source lines exist when the user attempts to change vendor, restore `_committedVendorCode` (under `_revertingVendor = true` so `GetVendorDefaultsAsync` is not re-fired) and show an inline instruction to remove existing source lines first. Never silently clear/reassign lines.
   - Capture intended vendor, route, and an incrementing `_vendorGen` before `GetVendorDefaultsAsync`; discard stale responses. Invalidate picker immediately on vendor/type/route change or popup close.
3. **Picker State & Paging (`OpenPoPickerAsync` / `LoadPoPickerPageAsync`):**
   - Guard search and append calls with incrementing `_pickerGen`. Key rows strictly by `(PoNo, Revision, LineNo)` — never by `DisplayText`.
   - Keep service page size at 50. Track server skip/returned count separately from deduplicated visible rows; if results shift/deduplicate during append, show a refresh notice rather than silently dropping rows.
   - Display PO/rev/line, item description, UOM, `InvoiceableQty`, and an expandable compact disclosure showing server-provided `OrderedQty`, `RecvQty`, `ReturnQty`, `NetReceivedQty`, `InvoicedQty` (labeled as PO aggregate quantities). Respect existing `PoUnitPrice` visibility without exposing new price fields.
4. **Inline Partial Quantity & Rounding Parity:**
   - Maintain a UI-only draft invoice qty per selected key, defaulting to `row.InvoiceableQty`, with `@onclick:stopPropagation="true"` / `@onmousedown:stopPropagation="true"` on the `DxSpinEdit` cell. Validate `> 0` and `<= row.InvoiceableQty` (4-decimal precision).
   - Stage all selected rows before mutating `EditLines` (rechecking `CanMutateLines`, duplicates, and generation).
   - **Rounding Parity Rule:** Verify in code whether `AddSelectedPoLines` and `ApplyLineEdit` diverge on rounding. If they do, treat a row as "edited" strictly by decimal comparison (`draftQty != row.InvoiceableQty`), never by UI focus/blur events: untouched defaults use `AddSelectedPoLines` initialization, edited rows reuse the quantity/amount logic of `ApplyLineEdit`. Add focused parity unit tests covering default vs. edited rounding, discounts, tax, and FX.
   - Preserve existing `SaveAsync`/`BuildRequest`, `PostAsync`, `RollbackAsync`, Copy from Invoice, and service-denial messages.
- **Phase 1B Gate:** Green build, `PoInvoiceServiceTests` + rounding/state unit tests pass, browser tests `PI1–PI3` pass at `1366×768` and `1440×900`, identical saved values for identical final requests, and ≥20% fewer interactions on partial PI. Commit Phase 1B.

---

### Phase 2 — Compact PR, PO & CN/DN Experience (Conditional)
*Execute PR/PO collapsing **only** if `1366×768` baseline screenshots confirm header clutter pushes the line-item grid below the fold.*
- **`PoPr` & `PoOrder`:**
  - Keep all required/configurable fields, supplier/currency/terms, and line actions visible.
  - Move optional reference/commercial/remarks fields into a collapsible section using **CSS visibility (`d-none`)**, never `@if` conditional unmounting, so form bindings and values are never lost.
  - If server validation returns an error for a field inside a collapsed section (or an unmapped document-level error), automatically expand the section and scroll/focus to it.
- **`PoApprovalInbox`:** Fix only reproduced layout/clipping issues (including `390×844` mobile approval view). Preserve all self-approval, reassignment, and rejection rules.
- **`PoCdn`:**
  - For physical stock-return CNs (`ReturnStock == true`) only, show a compact pre-post review modal (source PI, reason, supplier ref, `ReturnStock` flag, items/UOM/qty, authorized totals). Capture document ID, row version, and `ReturnStock`; allow a single invocation of existing `OnPostAsync` only after explicit confirmation and still-current state.
  - Do not add confirmation clicks to routine amount-only CN/DNs; show the financial-only distinction inline. Preserve `OnRollbackAsync`, QA source flows, and legacy `PoInvoice` Type `CN`.
- **Phase 2 Gate:** Green build, `PoPrServiceTests`, `PoOrderServiceTests`, `ProcurementApprovalServiceTests`, `PoCdnServiceTests` pass; browser tests `PRPO` and `CDN` pass with zero lost collapsed inputs and zero extra clicks on routine paths.

---

### Phase 3 — Workbench Quick Links & Filters (Scoped)
- Preserve `Features:ProcurementWorkbench` gating, metrics/filter semantics, export, and Open PR/PO actions.
- Make the supplier filter searchable using existing `PoInquiryPageBase.SupplierLookups` (`SearchSuppliersAsync`) under existing inquiry permissions. Keep buyer filter as text unless an authorized lookup contract is already verified.
- Add permission-checked quick links to `/purchase/requisitions/new`, `/purchase/orders/new`, `/inventory/goods-receipts/new`, and `/purchase/invoices/new` gated on destination `ACCESS` + `ADD` (`MenuCodes.PurchaseRequisition`, `PurchaseOrder`, `InventoryGoodsReceipt`, `PurchaseInvoice`). Recheck on click.
- **No Fragile Untrusted Prefill:** Do **not** pass unvalidated `sourceSupplier` banners that still force manual re-entry. Use `DocumentReturnNavigation.WithReturnUrl` for safe Back-to-Workbench navigation on Cancel/Close only (leave existing Save-to-list behavior unchanged).
- **Phase 3 Gate:** Green build, `PoPurchaseInquiryWorkbenchTests`, `PoInquiryNavigationTests`, `DocumentReturnNavigationTests` pass; feature on/off and authorized/denied role checks verified.

---

## Automated Browser & Regression Test Matrix (Agent-Verifiable)
Lock desktop checks to **`1366×768`** and **`1440×900`** (plus **`390×844`** on `PoApprovalInbox` only).

| ID | Scenario & Required Verification |
|---|---|
| **GR1** | Approved PO (5 lines): verify zero auto-select on broad search; 1-click single-PO select; full import; save draft + list post. Verify PO balance & stock. |
| **GR2** | 100 PCS PO: direct picker partial entry (30, then 40, then 30) without opening line edit popup. Verify negative/zero/over-qty (`31` vs `30`), 4-decimal precision, search change, and duplicate-key rejection. Verify `@onclick:stopPropagation` (typing does not deselect row). |
| **GR3** | PO 100 with existing NEW draft 40 → balance 100, draft 40, avail 60. Test >50 rows warning, zero-avail disabled, non-stock NG, required lot/expiry, pack conversion, and QA receipt/hold. |
| **GR4** | Simultaneous Add guard, simulated late lot-allocation failure (verify `Lines` and `reservedLotsByItem` remain completely untouched), close/search/type change while lookup is in flight. |
| **PI1** | After GR 30+40, invoice 50 (rem 20); after GR 30, invoiceable 50; reject 51. Verify PO aggregate breakdown disclosure (`Ordered`, `Recv`, `Return`, `Invoiced`, `NetReceived`, `Invoiceable`). |
| **PI2** | Multi-row partial qty directly in picker; out-of-order vendor default & lookup responses; vendor change blocked cleanly when lines exist (no revert loop); rounding parity vs. popup edit; `Type CN` regression. |
| **PI3** | Two drafts against same available qty; verify server concurrency/row-version enforcement and no excess invoiced qty. |
| **PRPO** | PR create/return/resubmit, self-approval block, PR→PO consumption & delete release, required extension fields, collapsed section auto-expand on validation error. |
| **CDN** | Price-only CN (no extra modal), stock-return CN (review modal + cancel leaves unchanged + post), DN, and legacy PI Type `CN`. |
| **SEC/UX** | Denied direct routes, workbench feature off, no page clipping or keyboard traps at `1366×768` / `1440×900`, loading/empty/error states. |

---

## Phase 4 — Human UAT, SQL Concurrency & Commercial Release Gate (Non-Agent)
*This section is executed by QA / Engineering Lead / Pilot Customers after Agent Phases 0–3 are merged and is **not** an automated agent gate.*

- [ ] **SQL Server Concurrency Proof (Pre-Release):** On a provisioned scratch SQL Express instance (`Codex_ReplayNeutral_Test_[0-9a-f]{12}` / `SqlServerTestConnection`), execute and capture non-early-return proof for: `GoodsReceiptPoRevisionSqlServerConcurrencyTests`, `PoInvoiceSqlServerConcurrencyTests`, `IvInventoryPostingSqlServerConcurrencyTests`, `PoCdnSqlServerConcurrencyTests`, `PoOrderSqlServerConcurrencyTests`, `PoPrSqlServerConcurrencyTests`, and `ProcurementApprovalSqlServerConcurrencyTests`.
- [ ] **Full Regression & Costing/Safety Check:** Run full `ErpWeb.Tests` suite plus manual `SAFETY` checks (future date, closed period, backdated costing, prohibited downstream rollback) on isolated test DB.
- [ ] **Human Timed Usability Runs:** 3 scored runs per role (requester, buyer, warehouse, AP) after 1 practice run on equivalent fixtures. Compare against targets (3-line PR 60s, approval 15s, PO from PR 45s, 5-line full GR 45s, partial GR 60s, simple PI 60s). Confirm ≥20% interaction reduction on GR/PI partial workflows with zero increase in errors.
- [ ] **SME Pilot:** Representative staff from 2–3 SMEs complete daily tasks without developer assistance.
- [ ] **Commercial Release Blockers (Separate Packages — Out of Scope Here):**
  1. Duplicate supplier invoice prevention policy (company/branch scope, normalization, concurrency).
  2. Purchase-wide `CanViewPrice` confidentiality enforcement across UI, payloads, inquiries, reports, and exports.
  3. Read-only receipt trace / GRN-level allocation (if validated by pilot).
  4. Backdated valuation and reversal discrepancies (separate costing plan).