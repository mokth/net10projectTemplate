# ProductionV2 QA — Per-Transaction Controls, Closed-Period Safeguards & GRN QA UX Plan

**Date:** 2026-12-23  
**Target Branch:** `main` (`C:\wincom\net10projects`)  
**Status:** Approved for Implementation (incorporates deep-review fixes)

---

## 1. Executive Summary

This plan covers three practical, SME-friendly improvements to the Quality (QA) module:

1. **Per-Transaction QA Controls** — Let each company enable/disable QA **independently per transaction** (e.g., GRN only, WIP only, FG only, or all 5) instead of an all-or-nothing switch.
2. **Closed-Period & Follow-Up Integrity Locks on QA** — Prevent editing or reinspecting QA cases after an Inventory month-end period is closed or after follow-up work (e.g., Vendor Return / Scrap task) is in progress or marked done, while preserving safe escape hatches so unapproved cases never deadlock across month-end.
3. **Policy-Aware Goods Receipt (`IvGoodsReceipt`) QA UX** — Remove contradictory hints, ensure warehouse clerks without `QualitySettings` permission still see accurate required-field indicators, and prevent users from accidentally requesting duplicate QA on a GRN that already passed Pre-GRN QA.

### Key Safety Guarantees
- **Zero database schema changes.** All 5 per-transaction policy columns (`IncomingInspectionEnabled`, `FinalFgInspectionEnabled`, `NonGoodEnabled`, `LogicalHoldEnabled`, `PhysicalHoldEnabled`) already exist on `QaPolicy` in `ERPWeb`, and all 5 backend posting/hold authorization services already evaluate their own individual flag.
- **Zero changes to Inventory/Production stock posting, rollback, costing (FIFO/WAC), or lock ordering.** Inventory and Production remain the sole owners of stock, WIP, and valuation.
- **Fail-closed preservation.** No gate with active holds or posted QA allocations can be turned off; closed inventory periods cannot be retroactively altered.

---

## 2. Part 1 — Per-Transaction QA Controls

### 2.1 Current Behavior (Gap)
- `QaPolicy` already stores 5 separate boolean flags, and every backend gate reads its own flag:
  - `QaReceiptAuthorizationService` → `IncomingInspectionEnabled`
  - `QaFgAuthorizationService` → `FinalFgInspectionEnabled`
  - `QaNonGoodAuthorizationService` → `NonGoodEnabled`
  - `QaLogicalHoldAuthorizationService` → `LogicalHoldEnabled`
  - `QaPhysicalHoldAuthorizationService` → `PhysicalHoldEnabled`
- However, [QaSettings.razor](file:///c:/wincom/net10projects/ErpWeb.UI/Quality/QaSettings.razor) only renders one checkbox (`QaEnabled`) and sends all 5 flags equal to `QaEnabled`.
- [QaPolicyService.cs](file:///c:/wincom/net10projects/ErpWeb.Core/Quality/QaPolicyService.cs) (`ResolveTargetFlags`) forces all 5 flags to `true` whenever `command.Enabled == true`, and `HasStockObligationsAsync` checks all 5 obligation tables even if the user is only turning off one unused gate.

### 2.2 Proposed Backend Changes — `QaPolicyService.cs`
File: [QaPolicyService.cs](file:///c:/wincom/net10projects/ErpWeb.Core/Quality/QaPolicyService.cs)

1. **Safe `ResolveTargetFlags(QaPolicySaveCommand command)` (prevents "uncheck last switch" footgun)**
   - Make the 5 individual flag properties on `QaPolicySaveCommand` nullable (`bool? IncomingInspectionEnabled`, `bool? FinalFgInspectionEnabled`, `bool? NonGoodEnabled`, `bool? LogicalHoldEnabled`, `bool? PhysicalHoldEnabled`).
   - If **any** of the 5 nullable flags is non-null (explicit per-transaction save from UI or new callers), resolve each flag as `flag ?? false`.
   - Else (all 5 nullable flags are `null` — backward-compatible legacy callers / existing tests passing `{ Enabled = true }` or `{ Enabled = false }`), set all 5 flags equal to `command.Enabled`.
   - `published.Enabled` continues to be computed as `incoming || finalFg || logical || physical || nonGood`.

2. **Schema readiness check scoped to requested gates**
   - When turning on any subset of gates, check `ready.CanQueryCaseGraph` plus the specific readiness property for each gate being turned on (`Incoming`, `FinalFg`, `NonGood`, `Logical`, `Physical`). Fail closed if any required table for an enabled gate is missing.

3. **Per-gate obligation check when turning a gate OFF**
   - Replace the all-or-nothing `HasStockObligationsAsync` check with a per-gate check that inspects **only the gate(s) transitioning from `true` → `false`**:
     - `IncomingInspectionEnabled` OFF → block if posted `QaReceiptAllocations` exist for the company.
     - `FinalFgInspectionEnabled` OFF → block if posted `QaFgAllocations` exist for the company.
     - `NonGoodEnabled` OFF → block if posted `QaNonGoodAllocations` exist for the company.
     - `LogicalHoldEnabled` OFF → block if active `QaLogicalHolds` exist for the company.
     - `PhysicalHoldEnabled` OFF → block if active `QaPhysicalHolds` or posted `QaPhysicalAllocations` exist for the company.
   - Return a clear message naming which transaction still has posted allocations or active holds (while preserving existing refusal messaging compatibility for tests).

4. **Read-only effective policy access for non-QA clerks**
   - Expose a lightweight read-only method (e.g., `GetEffectivePolicyAsync(CancellationToken)` on `IQaPolicyService`) authorized for any authenticated tenant user (or users with Inventory, Production, or Quality module access) that returns only the active boolean flags without requiring `QualitySettings` write/admin permission.
   - This ensures Warehouse Clerks (`InventoryGoodsReceipt`) and Production Clerks (`ProductionFgReceipt` / `ProductionDailyProduction`) always see accurate QA requirements.

### 2.3 Mandatory Codebase-Wide Audit of `policy.Enabled` Callers
Because `published.Enabled` remains `true` whenever *any* 1 of the 5 flags is enabled, **grep and audit every reference to `.Enabled` on `QaPolicy` / `QaPolicyDto` across `ErpWeb.Core/Quality/*` and `ErpWeb.UI/**`**:
- Verify and migrate transaction-specific screens and services to their exact flag:
  - `PrFinishedGoodReceiptEntry` → `FinalFgInspectionEnabled`
  - `PrDailyProductionEntry` → `NonGoodEnabled`
  - `IvGoodsReceipt` → `IncomingInspectionEnabled`
  - `QaCaseEntry` & `QaCaseService` → check the specific flag matching the case's source/hold type (never treat `policy.Enabled == true` as meaning all 5 gates are enforced).

### 2.4 Proposed UI Changes — `QaSettings` & `QaRecordOnlyBanner`
Files:
- [QaSettings.razor](file:///c:/wincom/net10projects/ErpWeb.UI/Quality/QaSettings.razor)
- [QaSettings.razor.cs](file:///c:/wincom/net10projects/ErpWeb.UI/Quality/QaSettings.razor.cs)
- [QaSettings.razor.css](file:///c:/wincom/net10projects/ErpWeb.UI/Quality/QaSettings.razor.css)
- [QaRecordOnlyBanner.razor](file:///c:/wincom/net10projects/ErpWeb.UI/Quality/QaRecordOnlyBanner.razor)

1. **Master Quick Switch + 5 Per-Transaction Switches in `QaSettings.razor`:**
   - Top header chip:
     - `Record-only (all off)` when 0 of 5 enabled
     - `QA active · X of 5 enabled` when 1–4 enabled
     - `QA active · All 5 enabled` when all 5 enabled
   - Quick switch at top of **Company Quality Control**:
     - **Enable All / Disable All** convenience toggle (toggling ON checks all 5; toggling OFF unchecks all 5).
   - **5 individual transaction switches** right underneath (all using safe DevExpress `DxCheckBox` bindings per `devexpress-blazor-editor-binding-safety`; `QaSettings.razor.cs` always sends explicit `bool` values for all 5 flags and computes `Enabled = anyOf5`):
     1. **Incoming Goods Receipt (GRN)** — *"Require approved Pre-GRN QA before posting stock Goods Receipts. Non-stock (Indirect NG) receipts stay exempt."*
     2. **Finished Good Receipt (FG)** — *"Require approved QA before posting Finished Good Receipts from production staging."*
     3. **Daily Production (Non-Good / Scrap / Reject / Hold)** — *"Require QA approval for Daily Production documents that record scrap, reject, or hold qty. Good-only production stays exempt."*
     4. **Production WIP Hold** — *"Enforce QA holds on WIP / production balance lots so held WIP cannot be consumed or moved."*
     5. **Warehouse & Shipment Hold** — *"Enforce QA holds on warehouse stock so held stock cannot be issued or shipped."*
   - Add a concise helper note under the switches:
     - *"Note: Recording a Hold quantity on a QA case only blocks stock or WIP movement when the corresponding Production WIP Hold or Warehouse & Shipment Hold gate is enabled. Once a gate has posted QA allocations or active holds, it cannot be disabled to preserve rollback integrity."*
   - Keep the existing **QC Approval Workflow** section (`Require separate QC approval`: OFF = 1-click completion, ON = Dual Control) untouched below.

2. **Accurate status banner in `QaRecordOnlyBanner.razor`:**
   - Accept optional `QaPolicyDto? Policy` (or load via `IQaPolicyService.GetEffectivePolicyAsync()`).
   - Instead of claiming all transactions are enforced whenever `Policy.Enabled == true`, list the exact active transactions (e.g., *"Quality control active for: Incoming Goods Receipt (GRN), Production WIP Hold."*).

---

## 3. Part 2 — Closed-Period & Follow-Up Integrity Safeguards

### 3.1 Why This Matters
- Stock and costing are **already** protected by `IvPeriodCloseGuard` on every Inventory/Production posting & rollback, and by `HasSealedAllocation` on QA cases with posted grants/holds.
- However, in **record-only / post-GRN QA**, an `Approved` case (not yet manually `Closed`) can currently be reopened via **Reinspect** even after:
  - the month-end Inventory period has been **closed**, or
  - a follow-up task (Vendor Return / Scrap / Rework) is already **In Progress** or marked **Done**.
- While this does not corrupt stock/costing directly, it allows QA reports to drift out of sync with posted returns/scrap and closed-month records.
- **Finalized Status Behavior (Option A):** When a record-only inspection finishes with 100% Good, keep status as **Approved** (do not auto-`Close`). Same-month clerical mistakes remain fixable via Reinspect, users can still click **Close case** manually if desired, and month-end period close locks everything automatically.

### 3.2 Proposed Backend Rules — `QaCaseService.cs` & `QaFollowUp.cs`
Files:
- [QaCaseService.cs](file:///c:/wincom/net10projects/ErpWeb.Core/Quality/QaCaseService.cs)
- [QaFollowUp.cs](file:///c:/wincom/net10projects/ErpWeb.Core/Quality/QaFollowUp.cs)
- [QaCaseEntry.razor.cs](file:///c:/wincom/net10projects/ErpWeb.UI/Quality/QaCaseEntry.razor.cs)

1. **Reuse existing `IvPeriodCloseGuard.EnsureOpenAsync` (same assembly `ErpWeb.Core`):**
   - Add a helper inside `QaCaseService.cs`: `EnsureCasePeriodOpenAsync(db, companyCode, branchCode, caseDate, cancellationToken)` calling `IvPeriodCloseGuard.EnsureOpenAsync(db, companyCode, branchCode, caseDate, cancellationToken)`.
   - **Branch accuracy:** When mutating an existing `QaCase`, pass `entity.BranchCode` (not `scope.BranchCode`). When creating a new case, pass `scope.BranchCode`.
   - **Anchor strictly on `CaseDate`:** Do **not** check `IvTrxBatch.TrxDate` on `ReinspectAsync` — a September QA case created against an August GRN is a September quality event and must remain editable/reinspectable within September.
   - **Enforce on case/inspection-mutating operations:**
     - `SaveDraftAsync` — check `command.CaseDate` **only** (do *not* reject an existing `Draft`'s old `entity.CaseDate` so users can roll a closed-month `Draft` forward into an open period).
     - `CreateAndSubmitAsync` — check `command.CaseDate`.
     - `SubmitAsync` — check `entity.CaseDate`.
     - `SaveInspectionAsync` — check `entity.CaseDate`.
     - `SaveInspectionAndSubmitForReviewAsync` — check `entity.CaseDate`.
     - `CompleteInspectionAsync` — check `entity.CaseDate`.
     - `WithdrawForInspectionAsync` — check `entity.CaseDate`.
     - `ReturnToInspectorAsync` — check `entity.CaseDate`.
     - `ApproveAsync` — check `entity.CaseDate`.
     - `RejectAsync` — check `entity.CaseDate`.
     - `ReinspectAsync` — check `entity.CaseDate`.
     - `CancelAsync` — **only** enforce `EnsureCasePeriodOpenAsync` if the case is already finalized (`Approved` / `Rejected`) or has sealed allocations/active holds. **Allow `CancelAsync`** on non-finalized cases (`Draft`, `Submitted`, `InInspection`, `PendingReview`) with no sealed allocations or active holds even if `entity.CaseDate` is in a closed period, preventing month-end "zombie cases".

2. **Intentionally kept ALLOWED across month-end (so operations never get stuck):**
   - `ReleaseHoldAsync` — releasing an August QA hold in September so goods can be shipped/used.
   - `CloseAsync` — closing an already-approved/rejected case from a prior month.
   - Follow-up task lifecycle (`SaveActionAsync`, `StartActionAsync`, `CompleteActionAsync`, `CancelActionAsync`) — operational tracking in the current month.
   - `CancelAsync` on non-finalized cases (`Draft`, `Submitted`, `InInspection`, `PendingReview`) without sealed allocations or active holds.
   - Rolling a `Draft`'s `CaseDate` forward to an open period via `SaveDraftAsync`.

3. **Block `Reinspect` once follow-up work is In Progress or Completed:**
   - Add `QaFollowUp.HasActiveOrCompletedActions(QaCase entity)` checking for any corrective action with status `QaActionStatuses.InProgress` or `QaActionStatuses.Done` (case-insensitive).
   - **EF Loading Guarantee:** In `ReinspectAsync`, explicitly `.Include(x => x.CorrectiveActions)` on the case query (or execute `await db.QaCorrectiveActions.AnyAsync(...)`) so the check never fails open on an unloaded navigation property.
   - Update `QaFollowUp.CanReinspect(QaCase entity)` to require:
     - `!HasActiveHold(entity)`
     - `!HasSealedAllocation(entity)`
     - `!HasActiveOrCompletedActions(entity)`
     - Status is `Approved` or `Rejected` (already excludes `Closed`).
   - In `ReinspectAsync`, return a specific, plain-English refusal message if blocked by follow-up actions (e.g., *"This case has in-progress or completed follow-up actions and cannot be reinspected. Cancel any in-progress tasks first, or create a new Inventory Stock QA case if another inspection is needed."*).
   - Mirror the `!HasActiveOrCompletedActions` condition in `QaCaseEntry.razor.cs` (`CanReinspect`) so the **Reinspect** button is hidden when blocked.

---

## 4. Part 3 — Policy-Aware Goods Receipt (`IvGoodsReceipt`) QA UX Cleanup

### 4.1 Current Behavior (Gap)
In [IvGoodsReceipt.razor](file:///c:/wincom/net10projects/ErpWeb.UI/Inventory/Transactions/IvGoodsReceipt.razor) and [IvGoodsReceipt.razor.cs](file:///c:/wincom/net10projects/ErpWeb.UI/Inventory/Transactions/IvGoodsReceipt.razor.cs):
- On a **Draft Stock GRN**, `QaIneligibleHint` always says `"Post this Goods Receipt to request QA."` — which directly contradicts Pre-GRN QA when `IncomingInspectionEnabled` is ON.
- On a **Posted Stock GRN**, `CanRequestQa` is always `true`, showing a duplicate **Request QA** button even when the GRN was already approved via a linked Pre-GRN `Header.QaCaseNo`.
- The `QA Case` header field always says `"Optional incoming QA case"` even when `IncomingInspectionEnabled` is ON.

### 4.2 Proposed Changes — `IvGoodsReceipt.razor` & `IvGoodsReceipt.razor.cs`
Files:
- [IvGoodsReceipt.razor](file:///c:/wincom/net10projects/ErpWeb.UI/Inventory/Transactions/IvGoodsReceipt.razor)
- [IvGoodsReceipt.razor.cs](file:///c:/wincom/net10projects/ErpWeb.UI/Inventory/Transactions/IvGoodsReceipt.razor.cs)

1. **Load `IncomingQaControlEnabled` reliably for all GRN clerks:**
   - Inject `IQaPolicyService` in `IvGoodsReceipt.razor.cs` and call the new read-only `GetEffectivePolicyAsync()` (from Part 1, Section 2.2.4) during lookup loading.
   - Set `IncomingQaControlEnabled = policy.IncomingInspectionEnabled`. Fail safely to `false` only if QA tables are not installed (never block GRN page load, and never hide the requirement from a GRN clerk just because they lack `QualitySettings` admin access).

2. **Header `QA Case` field (Stock GR only):**
   - When `IncomingQaControlEnabled == true`:
     - Caption: `QA Case *`
     - `InputCssClass`: `"required-field"` (follows `erp-required-field-standard`)
     - `NullText`: `"Required approved Pre-GRN QA case"`
   - When `IncomingQaControlEnabled == false`:
     - Caption: `QA Case`
     - `NullText`: `"Optional incoming QA case"`
   - In View mode when `!string.IsNullOrWhiteSpace(Header.QaCaseNo)` and user has Quality access, show a small clickable link (`Open QC00000001`) right next to the field or in the QA section.

3. **Draft Stock GRN (`IsViewMode && IsStockGr && !IsPosted`):**
   - If `!string.IsNullOrWhiteSpace(Header.QaCaseNo)` (regardless of whether `IncomingQaControlEnabled` is ON or OFF):
     - Show hint `"Linked to Pre-GRN QA case {Header.QaCaseNo}. Ready to post approved quantity."`
   - Else if `IncomingQaControlEnabled == true`:
     - Show hint `"Pre-GRN QA approval is required before posting. Link an approved Incoming QA Case No above (edit this draft or open from Quality Workbench)."`
   - Else (`IncomingQaControlEnabled == false` and no `QaCaseNo`):
     - Keep `"Post this Goods Receipt to request QA."`

4. **Posted Stock GRN (`IsViewMode && IsStockGr && IsPosted`):**
   - If `!string.IsNullOrWhiteSpace(Header.QaCaseNo)` (already passed Pre-GRN QA):
     - Set `CanRequestQa = false` so the duplicate **Request QA** button is hidden.
     - Show a clear hint: `"Approved via Pre-GRN QA case {Header.QaCaseNo}. If warehouse damage is found later, create an Inventory Stock QA from Quality Workbench."` (matching the existing pattern on `PrFinishedGoodReceiptEntry.razor.cs`).
   - If `string.IsNullOrWhiteSpace(Header.QaCaseNo)` (no Pre-GRN QA linked, e.g., when `IncomingInspectionEnabled == false`):
     - Keep `CanRequestQa = true` unchanged.

---

## 5. Exact File Impact List

| Area | File | Type of Change |
|---|---|---|
| Part 1 (Backend) | [QaPolicyService.cs](file:///c:/wincom/net10projects/ErpWeb.Core/Quality/QaPolicyService.cs) | Nullable per-flag `QaPolicySaveCommand` & `ResolveTargetFlags`, per-gate schema & obligation checks, read-only `GetEffectivePolicyAsync()` |
| Part 1 (Audit) | `ErpWeb.Core/Quality/*`, `ErpWeb.UI/**` (`PrFinishedGoodReceiptEntry`, `PrDailyProductionEntry`, `QaCaseEntry`, etc.) | Audit all `policy.Enabled` references and migrate each consumer to its specific per-transaction flag |
| Part 1 (UI) | [QaSettings.razor](file:///c:/wincom/net10projects/ErpWeb.UI/Quality/QaSettings.razor), [QaSettings.razor.cs](file:///c:/wincom/net10projects/ErpWeb.UI/Quality/QaSettings.razor.cs), [QaSettings.razor.css](file:///c:/wincom/net10projects/ErpWeb.UI/Quality/QaSettings.razor.css) | Master + 5 individual transaction toggles, active count chip, hold/turn-off helper note |
| Part 1 (UI) | [QaRecordOnlyBanner.razor](file:///c:/wincom/net10projects/ErpWeb.UI/Quality/QaRecordOnlyBanner.razor) | List active transactions accurately when partially enabled |
| Part 2 (Backend) | [QaCaseService.cs](file:///c:/wincom/net10projects/ErpWeb.Core/Quality/QaCaseService.cs), [QaFollowUp.cs](file:///c:/wincom/net10projects/ErpWeb.Core/Quality/QaFollowUp.cs) | `IvPeriodCloseGuard.EnsureOpenAsync` (anchored on `CaseDate` + `entity.BranchCode`), month-end escape hatches (`CancelAsync` on non-finalized, `Draft` date rollover), block `Reinspect` when `InProgress`/`Done` actions exist (with explicit DB load) |
| Part 2 (UI) | [QaCaseEntry.razor.cs](file:///c:/wincom/net10projects/ErpWeb.UI/Quality/QaCaseEntry.razor.cs) | Hide `Reinspect` button when in-progress or completed follow-up actions exist |
| Part 3 (UI) | [IvGoodsReceipt.razor](file:///c:/wincom/net10projects/ErpWeb.UI/Inventory/Transactions/IvGoodsReceipt.razor), [IvGoodsReceipt.razor.cs](file:///c:/wincom/net10projects/ErpWeb.UI/Inventory/Transactions/IvGoodsReceipt.razor.cs) | Read-only policy lookup, `QA Case *` indicator, accurate Pre-GRN hints, hide duplicate `Request QA` when already linked to Pre-GRN QA |
| Tests | `ErpWeb.Tests/Quality/QaPerTransactionAndPeriodLockTests.cs` (new focused test file) | Unit & integration tests for all 3 parts (SQLite) |

**Not touched:**
- No SQL migrations / no database schema changes.
- No changes to `IvInventoryPostingService`, `ProductionFinishedGoodReceiptService`, `ProductionDailyProductionService`, `StockCostState`, FIFO/WAC replay, or lock ordering.

---

## 6. Verification & Test Plan

1. **Build:**
   - `dotnet build ErpWeb.Core`, `ErpWeb.UI`, `ErpWeb.Tests` with **0 errors**.
2. **New Focused Tests (`QaPerTransactionAndPeriodLockTests.cs`):**
   - **Part 1:**
     - Saving **GRN-only** (`IncomingInspectionEnabled = true`, others `false`) persists exact flags (`Enabled == true`, only Incoming active) and enforces GRN gate while FG Receipt and Daily Production remain unrestricted.
     - Saving **WIP-only** (`LogicalHoldEnabled = true`, others `false`) persists exact flags and enforces WIP hold while GRN posts freely.
     - **Unchecking the last active switch** (all 5 flags explicitly `false`) turns QA completely OFF (`Enabled == false`), even if `command.Enabled` is stale.
     - Backward compatibility: `new QaPolicySaveCommand { Enabled = true }` (all 5 nullable flags `null`) still enables all 5 flags.
     - Per-gate turn-off guard: with a posted GRN allocation, turning OFF `FinalFgInspectionEnabled` **succeeds**, while turning OFF `IncomingInspectionEnabled` is **blocked**.
     - Read-only policy check: a user with `InventoryGoodsReceipt` permission (and **no** `QualitySettings` permission) successfully reads `IncomingInspectionEnabled == true` via `GetEffectivePolicyAsync()`.
   - **Part 2:**
     - Closing an Inventory period (`IvPeriodCloseHdr` with `Status = CLOSED`) blocks `SaveDraft` (into closed date), `CreateAndSubmit`, `SaveInspection`, `CompleteInspection`, `Approve`, and `Reinspect` for cases dated on/before `PeriodTo`.
     - **Month-end escape hatches:** Closing August does **NOT** block:
       - `CancelAsync` on an August `Draft` / `Submitted` / `InInspection` / `PendingReview` case with no sealed allocations or active holds.
       - `SaveDraftAsync` rolling an August `Draft`'s `CaseDate` forward to September.
       - `ReleaseHoldAsync`, `CloseAsync`, or `CompleteActionAsync` in September.
       - `ReinspectAsync` on a September QA case (`CaseDate` in September) even if its linked `PostedGrn` batch has an August `TrxDate`.
     - Marking a follow-up action `InProgress` or `Done` blocks `ReinspectAsync` with a clear error message (verified from a fresh `DbContext` so navigation-property loading is tested).
   - **Part 3:**
     - UI contract tests (`DxPopupFooterContractTests`, `ErpRequiredFieldContractTests`, `ErpInlineSearchContractTests`, all `ErpWeb.Tests.UI`) pass.
3. **Regression:**
   - Run full SQLite Quality test suite (`ErpWeb.Tests.Quality`, excluding `SqlServer`) — confirm 100% pass.
   - Never run any test against live `ERPWeb`.
