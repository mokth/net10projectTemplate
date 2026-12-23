# QA User-Friendly Workflow Redesign Plan (Non-Costing, Non-Quantity)

- **Branch / Commit Inspected:** `main` @ `b489701`
- **Task Classification:** **Non-Costing UX & QA-Domain Workflow Orchestration Only** (strictly record-only QA; **zero changes** to costing, stock quantities, WIP, posting, rollback, replay, or database schema)
- **Status:** Plan ready for owner review & sign-off — **no application code modified yet**

---

## 1. Hard Non-Negotiable Safety Boundary (Costing & Quantity Framework Untouched)

**Costing and stock quantity correctness outrank everything.** This redesign is strictly limited to QA usability, source-document handoff, QA traceability, and QA review UX.

### Explicitly FORBIDDEN / UNTOUCHED (Zero Edits)
- **Inventory & Posting Engines:** `IvInventoryPostingService*`, `IvGoodsReceiptService`, `IvMiscReceiptService`, `IvStockCountService`, `IvStockTransferService`, `IvStockAdjustmentService`, `IvVendorReturnService`, `IvScrapService`
- **Production & WIP Engines:** `ProductionOutputService`, `ProductionFinishedGoodReceiptService*`, `ProductionStockWriter`, `ProductionStockAdjustmentService`
- **Costing & Valuation:** `CostLayer`, `StockCostState`, WAC/FIFO/Standard calculators, replay/rollback logic, period close
- **QA Stock/Posting Authorization Gates (Stay Frozen):** `QaReceiptAuthorizationService`, `QaFgAuthorizationService`, `QaLogicalHoldAuthorizationService`, `QaPhysicalHoldAuthorizationService`, `QaNonGoodAuthorizationService`
- **Database Schema & Entities:** `AppDbContext`, EF Core entity definitions/configurations, migrations, and SQL scripts (**zero schema changes required**)
- **Non-QA Tenants:** Companies without Quality menus or QA tables remain 100% unchanged via `QaSchemaReadiness`

### Safety Invariant Verified After Implementation
- Running the full QA workflow (Request QA → Inspect → Submit / Withdraw / Return / Approve / Reject / Complete / Follow-up / Close) must leave `IvBalLoc`, `IvTrxHistory`, `IvTrxBatch`, `IvTrxBatchDetail`, `StockCostState`, `ProductionBalLot`, and `ProductionBalLotMovement` **completely unchanged** (proven by existing `QaPhase5SafetyTests` + new workflow tests).

---

## 2. Full Audit of Current Broken Flows (Why Users Are Confused)

Every transaction screen that currently exposes `Request QA` was inspected. The same usability defects appear across **all 4 transaction screens** plus **`QaCaseEntry`**:

### 2.1 Source Transaction Audit

| Screen | Inspected Files | Current Broken Trigger | What Happens to the User Today |
|---|---|---|---|
| **Goods Receipt (GRN)** | `ErpWeb.UI/Inventory/Transactions/IvGoodsReceipt.razor` (L120–128)<br>`IvGoodsReceipt.razor.cs` (L752–778) | `IsStockGr && Lines.Count > 0` | • Shown on **unsaved New** and **unposted `NEW`** GRN.<br>• Clicking `Request QA` navigates away with **no save and no unsaved-changes prompt**, silently wiping unsaved work.<br>• On unposted GRN, switches source to `INCOMING_PRE_GRN` (first line's raw PO only, full `PoQty`, read-only qty), completely dropping the GRN.<br>• Missing `QA_WORKBENCH` permission check.<br>• Zero QA status or linked QA case shown on GRN. |
| **Miscellaneous Receipt** | `ErpWeb.UI/Inventory/Transactions/IvMiscReceipt.razor` (L134–142)<br>`IvMiscReceipt.razor.cs` (L81–84, L560–571) | `BatchNo > 0 && Lines.Count > 0 && BatchStatus == POSTED` | • Blocks unsaved/unposted (good), **but** missing `QA_WORKBENCH` permission check (unauthorized users hit Access Denied).<br>• Zero QA status or linked QA case shown on Misc Receipt. |
| **Daily Production** | `ErpWeb.UI/Planning/WorkOrders/PrDailyProductionEntry.razor` (L92–109)<br>`PrDailyProductionEntry.razor.cs` (L108–110, L628–652) | `CanRequestQa => !string.IsNullOrWhiteSpace(WorkOrderNo)`<br>`CanRequestQaNonGood => CurrentOutputId > 0 && Scrap+Reject+Hold > 0` | • **Unsaved New:** appears immediately after picking a Work Order → silently wipes unsaved entry and opens QA with **no `outputId` → 0 lines**.<br>• **Saved `NEW` (unposted):** passes `PRODUCTION_OUTPUT_GOOD`, but backend `SearchOutputAsync(goodOnly: true)` **only returns `POSTED` with `GoodQty > 0`** → **0 lines, Lookup empty, guaranteed dead end**.<br>• **Posted with `GoodQty == 0`:** still shows `Request QA` → **0 lines, dead end**.<br>• **Edit mode:** both buttons silently discard unsaved edits.<br>• Two confusing buttons (`Request QA` + `Request QA (non-good)`) jammed in the top bar.<br>• Missing QA permission check; zero linked QA visibility. |
| **Finished Good Receipt** | `ErpWeb.UI/Planning/WorkOrders/PrFinishedGoodReceiptEntry.razor` (L94–102)<br>`PrFinishedGoodReceiptEntry.razor.cs` (L134–137, L417–431) | `!LoadFailed && !EntryPermissionDenied && HasLockedWorkOrder` | • **Unsaved New / Edit:** silently discards unsaved FG receipt.<br>• **Multiple lots:** silently takes only `FirstOrDefault().ProductionBalLotId`.<br>• **`POSTED` FG Receipt — guaranteed dead end:** once posted, the `FG_STAGING` lot balance is already consumed to `0`, yet `Request QA` still queries `FG_STAGING` where `BaseQty > 0` → **0 lines, Lookup empty, impossible to save**.<br>• Missing QA permission check; zero linked QA visibility. |

### 2.2 Shared QA Screen Audit (`ErpWeb.UI/Quality/QaCaseEntry.razor` & `.razor.cs`)
1. **7-step click maze:** `New` → `Save` (Draft) → `Submit` → confusing optional `Start inspection` → duplicate `Save all` & `Save inspection` → `Submit for review` → `Approve` → `Close`.
2. **Disposition validation trap:** `Inspected`, `Accept`, `Reject`, `Rework`, `Hold` all start at `0`. Picking `Pass` or `Fail` does not fill `Accept`/`Reject`, causing repeated `"Accept + reject + rework + hold must equal inspected qty."` errors.
3. **Full-qty lock trap:** `Submit for review` rejects partial inspection while line `Qty` is read-only (`Enabled="false"`), breaking partial PO deliveries (`INCOMING_PRE_GRN`).
4. **Self-approval ambush:** `InspectorApproverSeparation` defaults to `true`, so users only discover they cannot approve *after* clicking `Approve` and receiving an error.
5. **Broken return navigation:** `OnSaveAsync()` navigates to `/quality/cases/view/{CaseNo}` **without preserving `returnUrl`**, stranding the user from their source document.
6. **Stale component state:** `QaCaseEntry` overrides `OnPageInitializedAsync()` but not `OnParametersSetAsync()`, risking stale state on New ↔ View ↔ Edit route changes.
7. **Clutter & developer jargon:** Stacked banners (`"Inspection record only — posting approval not active"`, `"Attachments are not enabled"`, `"delivery note is text only"`, empty Follow-up card on Drafts) make normal users think the screen is broken.

---

## 3. Target ERP Operating Model (Common Practice + PR/PO Approval Pattern)

### 3.1 Real-World ERP Principles
1. **Separate "Requesting QA" from "Performing QA":**
   - Warehouse/production clerks stay on their document and submit a QA request in a **1-click modal** — never kicked out of an unsaved form, never losing their place.
   - If the same person is also the QC inspector, the modal offers **`Request & Inspect Now`** to jump straight into the inspection grid (skipping New / Draft / Save / Submit / Start Inspection).
2. **Reuse the familiar PR/PO Approval mental model (without currency amount bands):**
   - **ON / OFF switch in Quality Settings:** `Require separate QC approval` (clear badge `Currently ON` / `Currently OFF`, just like `PoApprovalSettings`).
   - **Approval OFF (2 steps — standard SME practice):**
     `Request QA` → `Inspect & Complete` → **Done!** (`Approved` / `Rejected` in 1 click).
   - **Approval ON (3 steps — ISO/GMP dual control, same actions as PR/PO):**
     `Request QA` → `Inspect & Submit for Approval` → `QC Approver: Approve / Return to Inspector / Reject` (plus inspector **`Withdraw`** before approval, just like `PoOrder`).
   - **Queue tabs in Quality Workbench (like `My Approvals`):**
     `To Inspect` · `Pending Approval` · `Completed` · `All`
   - **Live QA badge on every source document** (just like `PoOrder` shows `ApprovalBadge`).
   - *Explicitly excluded from PR/PO:* Currency/amount bands do **not** belong in QA (quality approval is defect/compliance-based, not dollar-value-based).
3. **Zero dead ends — strict UI/backend alignment:**
   Every transaction only shows `Request QA` when the backend source resolver guarantees eligible live lines exist and the user has `QA_WORKBENCH` Add permission.
4. **90% happy path in 1 click:**
   Uninspected lines default cleanly to `Result = Pass`, `Inspected = Qty`, `Accept = Qty`. Switching `Result` or `Inspected` keeps disposition math balanced automatically.
5. **Calm, plain business language:**
   One clean, subtle info line (`Inspection record — does not change stock balances or document posting`), not 5 scary banners.

---

## 4. Exact Eligibility & UX Matrix Across All 4 Transactions

| Transaction Screen | `Request QA` Shown When | Modal Behavior | Linked QA Traceability on Screen |
|---|---|---|---|
| **Goods Receipt (GRN)** | **`POSTED` Stock GRN** (View mode, `Lines.Count > 0`, user has `QA_WORKBENCH` Add) | Shows posted GRN lines (pre-checked, user can uncheck lines not needing QC) + optional QC note → creates `POSTED_GRN` case linked to exact `BatchId` & `BatchNo`. | Hero QA badge + **Quality Inspection** section (on posted Stock GRN) listing all linked QA cases (`Case No`, `Date`, `Status`, `Accept/Reject`, `Open QA` link). |
| **Misc Receipt** | **`POSTED` Misc Receipt** (View mode, `Lines.Count > 0`, user has `QA_WORKBENCH` Add) | Shows posted MR lines (pre-checked) + optional QC note → creates `INVENTORY_STOCK` case linked to exact `BatchId` & `BatchNo`. | Hero QA badge + **Quality Inspection** section listing all linked QA cases. |
| **Daily Production** | **`POSTED` Daily Production** (View mode, user has `QA_WORKBENCH` Add, AND (`GoodQty > 0` OR `Scrap+Reject+Hold > 0`)) | **Single clean `Request QA` button** (removes the confusing 2-button top bar). Inside the modal, if both Good and Non-Good qty exist, user picks `Good output` or `Non-good output (Scrap/Reject/Hold)`; if only one exists, it is auto-selected. Creates `PRODUCTION_OUTPUT_GOOD` or `PRODUCTION_OUTPUT_NON_GOOD` linked to `OutputId`. | Hero QA badge + **Quality Inspection** section listing all linked QA cases (both Good and Non-Good). |
| **Finished Good Receipt** | **Saved `NEW` (unposted) View mode** where at least one line's `FG_STAGING` lot still has live qty `> 0`, and user has `QA_WORKBENCH` Add. *(NEVER shown on unsaved New, Edit, or `POSTED` FG Receipts!)* | If multiple staging lots exist on the FG receipt, lets the user pick which lot to inspect (since 1 QA case inspects 1 production lot per `QaSourceMessages.MixedLot`) + optional QC note → creates `FG_STAGING_LOT` case linked to `ProductionBalLotId`. | Hero QA badge + **Quality Inspection** section visible on **both `NEW` and `POSTED`** views (matched by the receipt's `ProductionBalLotId`s), so prior staging QA results remain visible even after FG Receipt is posted. |

> **Pre-GRN Incoming (PO before GRN) & WIP Lot Inspection:**
> Started cleanly from **Quality Workbench → New QA** (and optionally from PO View if requested later). On `INCOMING_PRE_GRN`, the user can edit the **Delivered / Inspection Qty** (`0 < Qty <= PO Qty`, already supported by `QaSourceResolver.RevalidateIncomingAsync`) so partial supplier deliveries work naturally.

---

## 5. Detailed Component & Service Design

### 5.1 Backend (`ErpWeb.Core/Quality` Only — Zero Stock/Costing/Schema Changes)

1. **Read-Only Traceability Queries on `IQaCaseService` / `QaCaseService`:**
   - `Task<QaResult> ListBySourceAsync(string sourceType, long sourceHeaderId, CancellationToken ct = default)`
     - Also overload/variant supporting multiple source types (for Daily Production: `PRODUCTION_OUTPUT_GOOD` + `PRODUCTION_OUTPUT_NON_GOOD`).
   - `Task<QaResult> ListByLotsAsync(string sourceType, IReadOnlyCollection<long> lotIds, CancellationToken ct = default)` (for Finished Good Receipt).
   - Guards:
     - Tenant/branch scoped (`CompanyCode`, `BranchCode`).
     - Permission checked (`MenuCodes.QualityWorkbench` + `PermissionCodes.Access`).
     - `QaSchemaReadiness.EvaluateAsync` checked — if QA tables are not installed, returns an empty `QaListPage` cleanly without errors.
   - Returns lightweight `QaCaseListRow` (plus `AcceptedQty` / `RejectedQty` summary fields added cleanly as read-only DTO properties if needed).

2. **Atomic Orchestration Commands on `IQaCaseService` / `QaCaseService`:**
   *(Reuses existing validation, `QaSourceResolver`, concurrency `RowVersion`, audit trail, and `QaCaseStatuses` — zero new DB tables or columns!)*
   - `CreateAndSubmitAsync(QaCaseSaveCommand command)`
     - Requires `PermissionCodes.Add` + `PermissionCodes.Submit` on `MenuCodes.QualityWorkbench`.
     - Runs `ValidateDraft` + `FreezeGeneration` + `RevalidateDraftAsync`.
     - Allocates `CaseNo`, persists in `QaCaseStatuses.Submitted`, records `CREATED` and `SUBMITTED` audit events atomically in one `SaveChangesAsync`.
   - `SaveInspectionAndSubmitForReviewAsync(QaInspectionSaveCommand command)`
     - Requires `PermissionCodes.Edit` + `PermissionCodes.Submit`.
     - Validates `RowVersion`, source revalidation, full line qty inspected, and disposition balance (`Accept + Reject + Rework + Hold == Inspected`).
     - Saves inspection + dispositions + attempts, transitions directly to `QaCaseStatuses.PendingReview`, records `INSPECTED` + `REVIEW_SUBMITTED` audit events atomically.
   - `CompleteInspectionAsync(QaInspectionSaveCommand command)` *(1-click completion when separate approval is OFF)*
     - Requires `PermissionCodes.Edit` + (`PermissionCodes.Approve` or `PermissionCodes.Reject` depending on outcome).
     - **Server-side policy guard:** loads published `QaPolicy`; if `InspectorApproverSeparation == true`, **refuses** with `"Separate QC approval is required. Submit this inspection for approval instead."`
     - Validates `RowVersion`, source revalidation, full line qty inspected, and disposition balance.
     - Saves inspection + dispositions + attempts, transitions to `Approved` (or `Rejected` if user explicitly chooses Reject / all-Fail completion), creates follow-up tasks for Reject/Rework/Hold if follow-up tables are installed, writes full audit trail (`INSPECTED`, `REVIEW_SUBMITTED`, `APPROVED`/`REJECTED`) atomically — **zero stock/costing/WIP writes**.
   - `WithdrawForInspectionAsync(QaReviewCommand command)` *(PR/PO `Withdraw` pattern)*
     - Allowed only from `PendingReview` → back to `InInspection` by the inspector/editor (`PermissionCodes.Edit`), validating `RowVersion`. Records audit event.
   - `ReturnToInspectorAsync(QaReviewCommand command)` *(PR/PO `Return` pattern)*
     - Allowed only from `PendingReview` → back to `InInspection` by reviewer (`PermissionCodes.Reject` or `PermissionCodes.Approve`), **requiring non-empty `Remarks`** (reason for return), respecting `InspectorApproverSeparation`, validating `RowVersion`. Records audit event with reason.

### 5.2 Shared Reusable UI Components (`ErpWeb.UI/Quality/`)

Build **one** shared component pair used identically across GRN, Misc Receipt, Daily Production, and Finished Good Receipt so all 4 screens stay 100% consistent:

1. **`QaSourceSection.razor` (+ `.razor.cs` + `.razor.css`)**
   - Displayed cleanly on the source document's View page (only when user has `QA_WORKBENCH` Access and QA schema is installed).
   - Shows:
     - Clean status summary (`No quality inspection yet` OR list of linked QA cases with Case No, Date, Status pill, Accepted/Rejected qty, and **`Open QA`** link that carries `returnUrl`).
     - **`Request QA`** button (rendered **only** when `CanRequestQa` is true per Section 4 eligibility matrix and user has `QA_WORKBENCH` Add).
     - Subtle single-line note: *"Quality inspection records do not change document status or stock."*
   - Exposes a hero-chip summary helper (`QaStatusChipText`) so each source document's header displays the live QA chip at a glance.

2. **`QaRequestPopup.razor` (+ `.razor.cs`)** *(Follows `devexpress-popup-action-safety`: `ShowFooter="true"`, `CloseOnOutsideClick="false"`, `IsSubmitting` guard, clear `Cancel` exit)*
   - Opens right on top of the source document without navigating away.
   - Loads eligible live lines from `Cases.SearchSourcesAsync(...)` (exact `SourceHeaderId` / `OutputId` / `LotId`).
   - Displays checkboxes for lines (all checked by default; for FG Receipt with multiple lots, lets user select the lot; for Daily Production with both Good & Non-Good, shows a clean radio/segment toggle).
   - Optional **"Note for QC"** memo.
   - Footer actions (standard order):
     - **`Cancel`** (`Secondary`)
     - **`Request QA`** (`Secondary` or `Primary`) → calls `CreateAndSubmitAsync`, closes popup, refreshes `QaSourceSection` on the current document, shows green toast `"QA request QC000012 created and queued for inspection."`
     - **`Request & Inspect Now`** (`Primary`) → calls `CreateAndSubmitAsync` and navigates straight to `/quality/cases/view/{CaseNo}?returnUrl={currentDocUrl}` (immediately on the inspection grid!).

### 5.3 Streamlined `QaCaseEntry.razor` (+ `.razor.cs` + `.razor.css`)

- **Route & Navigation Fixes:**
  - Override `OnParametersSetAsync()` with a `_loadedKey` guard so New ↔ View ↔ Edit route changes always refresh cleanly.
  - Preserve `returnUrl` on every internal redirect (`Save`, `Edit`, `Save & Submit`).
  - Smart back-button label: `Back to GRN #105`, `Back to Misc Receipt #12`, `Back to Daily Production`, `Back to FG Receipt`, or `Back to Quality Workbench`.
- **Clean Header & Visual Stepper:**
  - Compact 3-step bar: `1. Inspect` → `2. Approval` *(only highlighted/required when Approval is ON)* → `3. Done`.
  - Remove the repetitive 5 banners (`QaRecordOnlyBanner` simplified to a single concise calm info strip; `AttachmentsNote` moved inside Follow-up section only; Follow-up card hidden on New/Draft and hidden when Approved with 0 Reject/Rework/Hold and 0 actions).
- **Manual New / Draft Mode (from Quality Workbench):**
  - Footer: `Cancel` (`Secondary`) → `Save Draft` (`Secondary`) → **`Save & Submit`** (`Primary`, calls `CreateAndSubmitAsync` and lands directly on the Inspection Grid!).
  - On `INCOMING_PRE_GRN`, allow editing line `Qty` (`0 < Qty <= PO Qty`) for partial deliveries.
- **Inspection Mode (`Submitted` / `InInspection`):**
  - Remove redundant `Start inspection` button and duplicate `Save all` header button. Keep **`Pass All`** quick-fill button.
  - Pre-fill uninspected lines in UI state to `Result = Pass`, `InspectedQty = line.Qty`, `AcceptQty = line.Qty`, `Reject/Rework/Hold = 0`.
  - Explicit DevExpress bindings (`Value + ValueChanged + ValueExpression` per `devexpress-blazor-editor-binding-safety`):
    - Changing `Result`:
      - `Pass` → `AcceptQty = InspectedQty`, others `0`.
      - `Fail` → `RejectQty = InspectedQty`, others `0`.
      - `Conditional` → enables inline `Accept / Reject / Rework / Hold` split with a live `Unallocated: X` hint.
    - Changing `InspectedQty` in `Pass`/`Fail` automatically syncs `AcceptQty`/`RejectQty`.
  - Footer:
    - `Back to ...` (`Secondary`)
    - `Save Progress` (`Secondary`) — saves partial inspection (`SaveInspectionAsync`).
    - When **Separate Approval is OFF**: **`Complete Inspection`** (`Primary` / `Success`) — 1-click `CompleteInspectionAsync`.
    - When **Separate Approval is ON**: **`Submit for Approval`** (`Primary`) — 1-click `SaveInspectionAndSubmitForReviewAsync`.
- **Pending Approval Mode (`PendingReview`):**
  - Load `InspectorApproverSeparation` from `IQaPolicyService.GetAsync()` + current user ID from `PageBase` / tenant context.
  - **If current user is the inspector and Separate Approval is ON:**
    - Show a calm upfront notice: *"Waiting for another QC reviewer to approve or reject. You can withdraw to edit your inspection."*
    - Show **`Withdraw`** (`Secondary`) to pull back to `InInspection` if needed; do not ambush them with failing Approve/Reject buttons.
  - **If current user is an eligible reviewer:**
    - Show optional **Review Remarks** input + **`Return to Inspector`** (`Warning`, opens reason popup if blank) + **`Reject`** (`Danger`, requires reason) + **`Approve`** (`Success`).
- **Completed Mode (`Approved` / `Rejected`):**
  - Clear summary banner of the decision, reviewer, timestamp, and Accepted/Rejected/Rework/Hold totals.
  - Only show **Follow-up tasks** card when Reject/Rework/Hold > 0 or tasks exist.
  - Keep `Reinspect`, `Release Hold` (only when active holds exist), and `Close Case` cleanly gated.

### 5.4 Quality Workbench (`QaWorkbench.razor` + `.razor.cs`) & Settings (`QaSettings.razor` + `.razor.cs`)

- **Quality Workbench:**
  - Add clean quick-filter tabs at the top (same UX ergonomics as PR/PO Approval Inbox):
    - **`To Inspect`** (`Submitted` + `InInspection`)
    - **`Pending Approval`** (`PendingReview`, with live badge count)
    - **`Completed`** (`Approved` + `Rejected` + `Closed`)
    - **`All`**
  - Keep existing Search, Filter popup, Print, and `New QA` button intact.
- **Quality Settings:**
  - Make the approval toggle super clear in plain English (matching `PoApprovalSettings`):
    - **`Require separate QC approval`** (`Currently ON` / `Currently OFF`)
    - Clear 1-line explanation:
      - *OFF:* Inspector can complete and approve an inspection in 1 click.
      - *ON:* Inspector submits inspection for approval; a different user must approve, return, or reject it.
  - Keep all frozen posting gates strictly read-only and untouched.

---

## 6. Verification & Release Gate Plan

1. **Full Solution Build:**
   - `dotnet build ErpWeb.slnx` → 0 errors.
2. **Existing QA Safety & Regression Suites (Must Stay 100% Green):**
   - `dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj --filter "FullyQualifiedName~Quality"` (all 133+ existing tests, including `QaPhase5SafetyTests`, `QaLabelsTests`, `QaDestinationTests`, `QaSourcePrefillTests`, `QaCaseQueryBindingTests`).
3. **New Automated Tests Added:**
   - `CreateAndSubmitAsync` (atomic create+submit, permission & source validation).
   - `SaveInspectionAndSubmitForReviewAsync` (atomic inspect+submit, full-qty & disposition validation).
   - `CompleteInspectionAsync` (succeeds when `InspectorApproverSeparation == false`, **blocked** when `true`, zero stock/costing/WIP side effects).
   - `WithdrawForInspectionAsync` & `ReturnToInspectorAsync` (status transition, mandatory reason on Return, SoD enforcement, RowVersion concurrency).
   - `ListBySourceAsync` & `ListByLotsAsync` (tenant/branch isolation, schema-not-installed graceful empty return).
4. **UI Contract & Safety Audits:**
   - `DxPopupFooterContractTests` (every popup with `FooterContentTemplate` declares `ShowFooter="true"`).
   - `ErpInlineSearchContractTests` (all inline search rows compliant).
   - Full `devexpress-blazor-editor-binding-safety` audit across every modified `.razor` file (`Value + ValueChanged + ValueExpression`, zero `@bind-*` + `*Changed` conflicts).
   - `erp-entry-footer-standard` audit (Secondary exit left, Primary action right, `IsSubmitting` double-click guards).
5. **Non-Costing Attestation:**
   - `git diff --stat` review confirming **zero edits** to any Inventory/Production posting, rollback, costing, stock-balance, authorization-gate, entity, or SQL migration file.

---

## 7. Open Decision Before Implementation (1 Question Only)

- **Default for `Require separate QC approval` when no `QaPolicy` row exists yet:**
  - **Option A (Recommended for easiest out-of-the-box UX, matches PR/PO Approval):** Default **OFF** (`false`) so users can inspect & complete in 1 click immediately; admins switch it **ON** in Quality Settings when they want 2-person approval. *(Note: updates 1 existing default-value assertion in `ErpWeb.Tests/Quality/QaFoundationTests.cs` line 69; all SoD enforcement tests when ON remain intact.)*
  - **Option B (Strict audit default, zero test assertion edits):** Keep default **ON** (`true`) when no policy exists; admins turn it **OFF** in Quality Settings for 1-click completion.

Once you confirm Option A or Option B (and any edits to this plan), implementation can proceed directly from this document.
