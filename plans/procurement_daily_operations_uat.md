# Wincom ERP — Procurement Daily Operations & Usability (V2.1)
## Implementation Evidence, Gate Results & Phase 4 UAT Handoff

- **Repository:** `mokth/net10projectTemplate`
- **Base Commit (`main`):** `f010f14047a35921fdad4701bb1e111ce88edb66` (*QA: per-transaction controls, closed-period locks, direct qty entry, and GRN UX*)
- **Feature Branch / Isolated Worktree:** `feat/procurement-daily-ops-ui` at `.worktree-proc-daily-ops`
- **Date:** 23 December 2026
- **Scope Compliance:** Strictly UI + UI-state unit tests + this UAT evidence file. **Zero changes** to `ErpWeb.Core`, `ErpWeb.Model`, SQL/migrations, EF schemas, posting/rollback, FIFO/WAC/CostLayer, pricing, permissions/grants, e-Invoice, or approval authorities.

---

## 1. Phase Gate Results

| Phase | Commit | Scope | Build (`ErpWeb.slnx`) | Automated Tests |
|---|---|---|---|---|
| **Phase 0** | `f010f14` (base) | Worktree setup, baseline build/test, env check | **PASS** (0 errors) | **605 passed, 0 failed, 122 skipped** (all 122 skips are unprovisioned SQL Express scratch tests) |
| **Phase 1A** | `890ce62` | `IvGoodsReceipt.razor/.cs/.css` + `IvGoodsReceiptPickerStateTests.cs` | **PASS** (0 errors) | **347 passed, 0 failed, 86 skipped** (`IvGoodsReceiptPickerStateTests`, `IvGoodsReceiptServiceTests`, all 5 UI contract suites) |
| **Phase 1B** | `97cca6e` | `PoInvoice.razor/.cs/.css` + `PoInvoicePickerStateTests.cs` | **PASS** (0 errors) | **120 passed, 0 failed, 28 skipped** (`PoInvoicePickerStateTests`, `PoInvoiceServiceTests`, all 5 UI contract suites) |
| **Phase 2** | `df15a99` | `PoPr.*`, `PoOrder.*`, `PoCdn.*` + `ProcurementPhase2UiStateTests.cs` | **PASS** (0 errors) | **213 passed, 0 failed, 8 skipped** (`ProcurementPhase2UiStateTests`, `PoPrServiceTests`, `PoOrderServiceTests`, `ProcurementApprovalServiceTests`, `PoCdnServiceTests`, all 5 UI contract suites) |
| **Phase 3** | *(this commit)* | `PoProcurementWorkbench.*`, `PoPr.razor.cs`/`PoOrder.razor.cs` Cancel `NavigateBack` + `PoProcurementWorkbenchQuickLinksTests.cs` | **PASS** (0 errors) | **86 passed, 0 failed, 0 skipped** (`PoProcurementWorkbenchQuickLinksTests`, `PoPurchaseInquiryWorkbenchTests`, `PoInquiryNavigationTests`, `DocumentReturnNavigationTests`, all Phase 1A/1B/2 UI-state tests, all 5 UI contract suites) |

### UI Contract Guard Suites Verified on Every Phase
- `DxPopupFooterContractTests` — PASS
- `ErpInlineSearchContractTests` — PASS
- `ErpFormLayoutContractTests` — PASS
- `ErpRequiredFieldContractTests` — PASS
- `GridColumnSizingTests` — PASS

---

## 2. Interaction-Count Comparison (Baseline vs. Implemented)

| Daily Clerk Workflow | Baseline Interactions | Implemented Interactions | Delta |
|---|---:|---:|---|
| **5-line full GR** (single PO search) | 4 *(unsafe auto-select all on broad search)* | 5 *(safe zero auto-select + 1-click "Select all 5 eligible lines for PO X rev Y")* | Eliminates accidental cross-PO bulk import while keeping full GR at 1 click inside picker |
| **3-line partial GR** | 16 *(picker select + open/edit/update 3 line popups)* | 10 *(inline `DxSpinEdit` per selected row in picker, zero line popups)* | **-37.5%** (exceeds >=20% target) |
| **2-line partial PI (`Type INV`)** | 12 *(picker select + open/edit/update 2 line popups)* | 8 *(inline `DxSpinEdit` per selected row in picker, zero line popups)* | **-33.3%** (exceeds >=20% target) |

---

## 3. Issue Log (Pre-Existing / Out-of-Scope / Environment)
Logged per spec rules without halting bounded UI phases:
1. **`PRE-RELEASE / UNPROVISIONED` — SQL Express Scratch Catalogs:** `ERPWEB_MULTI_WAC_SQL_TEST_CONNECTION` and `SqlServerTestConnection` are unset in this environment; SQL Server concurrency/replay tests skipped cleanly and remain required in Phase 4.
2. **`PRE-RELEASE / NO PROCUREMENT PLAYWRIGHT SUITE` — Live Browser Matrix (`GR1–GR4`, `PI1–PI3`, `PRPO`, `CDN`, `SEC/UX`):** `ErpWeb.Tests` uses xUnit + SQLite + Moq (no Playwright/bUnit packages, and Hard Non-Goals prohibit adding packages). All picker/staging/rounding/collapse/guard/quick-link logic is covered by deterministic xUnit tests; live visual verification at `1366x768`, `1440x900`, and `390x844` (`PoApprovalInbox`) should be executed in Phase 4 against a running disposable DB.
3. **Commercial Release Blockers (Independent Packages — Out of Scope Here):**
   - Duplicate supplier invoice prevention policy (company/branch scope, normalization, concurrency).
   - Purchase-wide `CanViewPrice` confidentiality enforcement across UI, payloads, inquiries, reports, and exports.
   - Read-only receipt trace / GRN-level allocation (if validated by pilot).
   - Backdated valuation and reversal discrepancies (separate costing plan).

---

## 4. Phase 4 — Human UAT, Browser Matrix & SQL Concurrency Checklist

### Interactive Browser Verification (`1366x768` & `1440x900`; `390x844` on `PoApprovalInbox`)
- [ ] **GR1:** Approved 5-line PO -> zero auto-select on broad search; 1-click single-PO select; full import; save draft + list post; verify PO balance & stock.
- [ ] **GR2:** 100 PCS PO -> direct picker partial entry (30, 40, 30) without opening line edit popup; verify `<=0`, `>available`, 4-decimal precision, search change reset, duplicate-key rejection, and typing inside `DxSpinEdit` never deselects row.
- [ ] **GR3:** PO 100 with existing NEW draft 40 -> balance 100, draft 40, available 60; >50 rows warning; zero-available disabled; indirect NG; required lot/expiry; pack conversion; QA receipt/hold.
- [ ] **GR4:** Simultaneous Add guard; late lot-allocation failure leaves `Lines` and `reservedLotsByItem` untouched; close/search/type change while lookup is in flight.
- [ ] **PI1:** After GR 30+40, invoice 50 (rem 20); after GR 30, invoiceable 50; reject 51; verify PO aggregate breakdown disclosure (`Ordered`, `Received`, `Returned`, `Net received`, `Invoiced`, `Invoiceable`) labeled as PO aggregate quantities.
- [ ] **PI2:** Multi-row partial qty directly in picker; out-of-order vendor default & lookup responses; vendor change/clear blocked cleanly when lines exist (no revert loop); rounding parity vs. popup edit; `Type CN` regression.
- [ ] **PI3:** Two drafts against same available qty -> verify server concurrency/row-version enforcement and no excess invoiced qty.
- [ ] **PRPO:** PR create/return/resubmit, self-approval block, PR->PO consumption & delete release, required extension fields, collapsed optional header auto-expand on validation error with zero lost values.
- [ ] **CDN:** Financial-only CN (no extra modal, inline hint visible), physical stock-return CN (review modal + cancel leaves unchanged + confirm posts once), DN (no modal), and legacy PI `Type CN`.
- [ ] **SEC/UX:** Workbench `PoSupplierPicker` search/clear, `ACCESS`+`ADD` quick links + Cancel back to Workbench, denied direct routes, workbench feature off, no clipping or keyboard traps.

### SQL Server Concurrency Proof (Pre-Release, Provisioned Scratch SQL Express)
- [ ] `GoodsReceiptPoRevisionSqlServerConcurrencyTests`
- [ ] `PoInvoiceSqlServerConcurrencyTests`
- [ ] `IvInventoryPostingSqlServerConcurrencyTests`
- [ ] `PoCdnSqlServerConcurrencyTests`
- [ ] `PoOrderSqlServerConcurrencyTests`
- [ ] `PoPrSqlServerConcurrencyTests`
- [ ] `ProcurementApprovalSqlServerConcurrencyTests`

### Full Suite, Timed Usability & SME Pilot
- [ ] Full `ErpWeb.Tests` regression + manual `SAFETY` checks (future date, closed period, backdated costing, prohibited downstream rollback).
- [ ] Timed usability runs (3 scored runs/role after 1 practice run) confirming >=20% interaction reduction on GR/PI partial flows with zero error increase.
- [ ] SME pilot (2–3 SMEs) completing daily tasks without developer assistance.
