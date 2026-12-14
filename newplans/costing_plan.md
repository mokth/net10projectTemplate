# ProductionV2 Costing — Production Readiness Plan v3.0

**Updated:** 14 December 2026 (Malaysia) | **Repository:** `mokth/net10projectTemplate` / `productionv2`  
**Remote HEAD (last inspected):** `0c6b5a2fdaf22c64c42d69bf079595066b804a48` | **Local Worktree:** unpushed; local candidate `2dfe9cc` verified, with later documentation only  
**Plan status:** **TEMPORARILY CLOSED / CURRENT WORK COMPLETED** at the owner's request; resume only when the owner asks. The current development work is concluded for now, with these items still open: Standard Cost role/GL setup is on hold until the accounting setup is ready, staging work is deferred during development, and the owner will handle deployment setup and manual UAT. Backdated replay and Production/Subcon remain off.
**Release status:** **STAGE 1 PRODUCTION NO-GO** — deferred checks and owner actions remain before cutover.  
**Operational DB Safety:** Never query, test against, or run migrations on operational `ERPWeb`.

---

## 1. Owner Decisions & Scope Boundaries (14 December 2026)

* **Active costing methods:** Moving Average (WAC), FIFO, and Standard Cost are all used in production.
* **Invoice COGS contract:** Gross outbound sale cost before customer stock returns for invoice cost; net of matched stock returns for Sales Gross Profit (`91e82818`).
* **Owner hold — Standard Cost setup:** Item 2 is on hold until the accounting system/setup is ready. Its role setup and manual GL process remain open; the hold is not production approval.
* **Credential rotation (Waived):** Owner waived rotating exposed credentials from the pre-production checklist.
  * *Mandatory startup requirement:* Because `0126f557` removed hardcoded credentials from tracked config files and excluded `appsettings.local.json` from publish output, production startup **will fail** unless `ConnectionStrings__DefaultConnection` (and SMTP/e-invoice secrets where used) are supplied in the runtime environment.
  * *Recommended risk mitigation:* Flip the public GitHub repository to **Private** if credentials are not being rotated.
* **Manual UAT (Owner-handled):** Removed from the AI agent's checklist; the owner will execute manual UAT independently on restored staging before production cutover.
* **Deferred / Out of Scope:** Stage 2 backdated replay (`OpenPeriodBackdatedReplayEnabled` stays **OFF**), Production/Subcon activation (stays **OFF**), and optional test-runner profile/manifest refactors.

---

## 2. The 5 Mandatory Steps to Production GO

Execute these steps in order. Do not skip Step 1 before deploying.

### Step 1 — Provision `ERPWeb_Staging` & Run Read-Only Preflight
*Why this is non-negotiable:* Nine local commits (`c3d7f313`–`72a5a484`) added a strict, branch-wide `StockValuationEpochGuard`. If any live branch has sealed valuation facts in an inactive epoch, zero active epochs, or duplicate active epochs, month-end close and valuation/GP screens will fail closed on Day 1.

* [ ] **Restore staging DB:** Restore a fresh backup of operational `ERPWeb` to a non-production SQL Server as `ERPWeb_Staging` (must not be named `ERPWeb`).
* [ ] **Run preflight script:** Set `@Company` and `@Branch` in `scripts/inventory_stock_integrity_cutover_preflight.sql` and run it read-only against `ERPWeb_Staging` for each active branch.
* [ ] **Verify schema, indexes, & triggers:** Manually compare exact definitions for all 10 hinted SQL indexes, `UQ_AdSmParam_Key`, `TR_StockValuationFact_Immutable` (must reject UPDATE/DELETE), and `CK_PrWorkOrder_SnapshotFormat`.
* [ ] **Reconcile legacy data health:** Resolve any findings for mixed/missing ledger epochs, stranded closed-period drafts, missing Inventory/Production sources, Sales FX/local-amount mismatches, Purchase PO/currency issues, and partial close snapshots using approved current-period workflows (never edit sealed facts directly).

**Approved Standard Cost revision workflow (14 December 2026):** Local implementation `07e48dc87de5daf3b6702021ee027fb350b66b37` adds a one-item Costing Center preview and approval using the existing ACCESS, VIEW_COST, REPAIR_COST and APPROVE rights. The approved revision, closure of the prior revision’s effective range and any inventory value adjustment occur in one branch-locked stock transaction; quantity is unchanged. The user supplies the five cost components and a reason. Same-request retries are idempotent, and stale or unauthorized previews are refused. The workflow is limited to the current open business day and refuses existing activity dated today or later, future/overlapping revisions, inconsistent stock or active production balances. Direct reversal and same-day revision correction are not provided. No accounting journal is created; manual GL handling and role setup remain open. The new screen has not been manually exercised on staging. Both application and test projects built with 0 errors. Targeted SQLite **4 / 4**, 0 failed / 0 skipped (`ErpWeb.Tests/TestResults/StandardRevisionWorkflow/standard-revision-verified.trx`), covers permissions, stale/same-day refusal, initial zero stock, on-hand value adjustment and issue/rollback/repost. Isolated `.\SQLEXPRESS` `-StandardOperatorRevaluation` **1 / 1**, 0 failed / 0 skipped (`ErpWeb.Tests/TestResults/MultiWacScratch/multi-wac-sql-Codex_ReplayNeutral_Test_51205ce660f1.trx`) covers SQL source-lock refusal, injected seal failure, concurrent duplicate approval and an approval-versus-stock-issue race. Scratch was removed and the catalog contained **0** matching databases. Focused non-SQL costing regression **1,976 / 1,976**, 0 failed / 0 skipped (`ErpWeb.Tests/TestResults/StandardRevisionWorkflowVerifiedGate/costing-focused-bb9578c17a544cf5af2a35ba51d43257.trx`); earlier interrupted runs are not passes. These runs used the working-tree source subsequently committed as the implementation above; they are not final release-candidate or restored-staging acceptance. No operational database, migration, replay/Subcon flag, 100-event cap or 15,000 ms timeout was changed.

### Step 2 — Close the Standard Cost Revaluation Operational Gap
*Current status — ON HOLD:* `07e48dc` provides the approved revision workflow. `f1ac415` makes its permission setup fail safely. The owner has deferred role setup and the manual GL process until the accounting system/setup is ready; these and staging verification remain open.

**Costing Center permission setup (14 December 2026):** Local implementation `f1ac415461c6f69d24ec3e9089c98252ffaed2b4` prevents the menu script from silently succeeding when ACCESS, VIEW_COST, APPROVE or the Inventory parent is missing or inactive, and refuses an existing inactive REPAIR_COST. Setup commits its permission and menu mappings as one transaction, reports failures and does not grant any role. Before-fix isolated SQL reproduced the missing-APPROVE failure: **0 / 1**, 1 failed, 0 skipped (`ErpWeb.Tests/TestResults/MultiWacScratch/multi-wac-sql-Codex_ReplayNeutral_Test_96c93912d935.trx`). Final disposable `.\SQLEXPRESS` `-CostingMenuSetup`: **1 / 1**, 0 failed, 0 skipped (`ErpWeb.Tests/TestResults/MultiWacScratch/multi-wac-sql-Codex_ReplayNeutral_Test_6506f23ef305.trx`); covers missing schema/permissions, inactive permissions/parents, injected failure rollback, repeat setup and no role grants. Scratch removal was confirmed and the catalog contained **0** matching databases. Application and test projects built with 0 errors. The focused costing gate was not repeated because no posting, costing or stock logic changed; the last completed gate remains **1,976 / 1,976** for `07e48dc`, not the final release candidate. The script has not been run against staging or an operational database; role assignment, manual GL, staging and release checks remain open.

* [x] **Revision authority & source:** The user selected the existing approval and cost-repair rights. The Costing Center workflow at `07e48dc` creates an approved revision and any required inventory revaluation together; see the verified bounds above.
* [ ] **Execute menu setup & assign roles:** Verify active `ACCESS`, `VIEW_COST` and `APPROVE`, then run the menu setup script on `ERPWeb_Staging` (and include in the prod cutover) to map the four permissions. Assign the required `ACCESS`, `VIEW_COST`, `REPAIR_COST` and `APPROVE` rights to authorized roles; the script makes no role grants.
* [ ] **Confirm manual GL workflow:** Align with accounting on the manual General Ledger journal process (revaluation updates inventory valuation only and creates no accounting journal).

### Step 3 — Freeze Release Candidate (RC) & Run Clean Verification
*Why release-candidate verification is still open:* The local candidate checks below passed, but the final deployment commit, representative staging checks and owner sign-off remain open.

**Local candidate verification (14 December 2026):** At local commit `2dfe9ccdc996d89d5382562590a502fb6ad92c2e`, with only the pre-existing v3 plan rewrite and untracked plan documents outside the committed source, both projects built with **0 errors** (3,311 application and 139 test warnings). The focused non-SQL costing gate passed **1,976 / 1,976**, 0 failed / 0 skipped (`ErpWeb.Tests/TestResults/ProductionCandidate2dfe9cc/costing-focused-46d6c3531f4749f28281ee614b096846.trx`). Disposable `.\SQLEXPRESS` checks passed **1 / 1** each, 0 failed / 0 skipped: FIFO customer-return layer allocation and rollback (`ErpWeb.Tests/TestResults/MultiWacScratch/multi-wac-sql-Codex_ReplayNeutral_Test_fe7370d23e78.trx`) and Standard Cost approval/revaluation, issue and rollback, locking, retry and injected failure (`ErpWeb.Tests/TestResults/MultiWacScratch/multi-wac-sql-Codex_ReplayNeutral_Test_0bc6636bbf40.trx`). The FIFO fixture enables its replay option but uses current-day transactions; it does not verify the deployed replay flag. The test assemblies remained unchanged during the gate, the scratch databases were removed, and the catalog contained **0** matching databases. These are local candidate checks, not restored-staging verification, owner UAT, final RC approval or production GO. No operational database, migration, runtime flag, replay cap or lock timeout was changed.

* [x] **Run local candidate automated checks:** Focused costing gate and targeted FIFO/Standard SQL checks passed at `2dfe9cc`; see exact results above.
* [ ] **Freeze final RC commit locally:** Record the exact target SHA. Do not push to remote without the user's explicit instruction.
* [ ] **Confirm final RC automated evidence:** Verify that the final release matches the tested source and the required exact-commit policy; rerun affected checks if source changes or final RC policy requires it.
* [ ] **Run staging performance & concurrency spot-checks:** On `ERPWeb_Staging`, check `PoOrderService` (delete/edit/cancel) query plans against staging-sized history, and test concurrent draft saves/edits against post/rollback/month-end/FX updates to confirm no deadlocks or waits exceeding the 15,000 ms branch-lock timeout.

### Step 4 — Prepare Production Deployment & Cutover Runbook
* [ ] **Configure runtime secrets:** Supply `ConnectionStrings__DefaultConnection` (and SMTP/e-invoice credentials if used) in the production IIS/host environment. Do not deploy older build folders.
* [ ] **Verify runtime flags OFF:** Explicitly confirm `OpenPeriodBackdatedReplayEnabled = false` and Subcon flags are `false` in the deployed environment configuration.
* [x] **Prepare cutover & rollback sequence:** Drafted below for DBA/owner review. This is documentation only; it has not been rehearsed or approved.

#### Prepared cutover and rollback sequence — not executed

1. **Before cutover:** The owner/DBA confirms the exact release commit, a separate restored staging database, per-branch preflight findings, role checks, UAT results and manual Standard Cost GL treatment. The DBA takes a verified full backup and retains the last known-good application package and configuration. Agree a recovery plan for transactions entered after the backup.
2. **Verify configuration and access:** In staging first, confirm the effective `OpenPeriodBackdatedReplayEnabled` setting and Subcon production settings remain OFF, and supply runtime connection, email and e-invoice settings securely where needed. `appsettings.local.json`, if present, overrides matching environment variables; it is excluded from new publish output. After separate approval, the DBA reviews and runs `scripts/init-inv-costing-center-menu.sql` in the intended environment. The script maps existing permissions but does not grant them to roles and creates `REPAIR_COST` only; verify that `ACCESS`, `VIEW_COST`, `REPAIR_COST` and `APPROVE` exist, are active and are assigned to the intended roles.
3. **Cutover:** After the owner’s GO decision, the deployment team pauses writes for the agreed window, verifies database/server identity and deploys the approved package. Confirm startup, sign-in, intended permissions and read-only valuation/period-close inquiry behavior. Owner-run transaction UAT is performed on staging, not by creating dummy documents in the operational database.
4. **If an epoch or valuation refusal appears:** Pause affected writes, retain the error and release identifiers, and have the DBA/accountant compare the approved staging preflight and ledger evidence. Do not activate an epoch, delete facts, change the replay flags or edit historical rows to bypass a refusal. Resume only after a reviewed correction and authorization.
5. **Rollback decision:** A code rollback is allowed only after the team verifies compatibility with the database and all postings already committed. After V2 business postings, do not revert to an older writer or delete the journal while keeping its balance changes. If restoration is necessary, the DBA and owner must approve a rehearsed whole-database restore and an explicit plan to recover or re-enter transactions since the backup.

### Step 5 — Owner Manual UAT & Final GO Sign-Off (Owner-Executed)
* [ ] **Execute manual UAT on `ERPWeb_Staging`:**
  * End-to-end `New → Save/Edit → Post → Downstream → Rollback/Repost` across Inventory, Procurement, Sales, Production/WIP/FG, Stock Count, and QA (replay OFF) covering **WAC, FIFO, and Standard Cost**.
  * `Month Close → Reopen → Reclose` reconciling physical stock, `StockCostState`, FIFO layers, WIP, sealed valuation, and financial reports with zero closed-month mutations.
  * Later-period corrections (Inventory ADJ, Purchase/Sales financial notes, Production PADJ).
  * Role permissions (`VIEW_PRICE` masking, `REPAIR_COST`/`APPROVE`) and actionable refusal messages.
* [ ] **Sign off & deploy:** Issue final GO approval on the exact RC commit, verified staging schema, and runtime flags, then cut over to production.

---

## 3. Verified Local Implementation Log (12–14 December 2026)

| Date | Commit | Scope | Latest Recorded Verification |
|---|---|---|---|
| 12 Dec | `3276adb` / `f95e0e26` | Historical baseline & stale-plan SQL test fix | 6,694/6,694 non-SQL; 227/227 SQL scratch runs (252/252 tests), 0 leftovers. |
| 12 Dec | `0126f557` | Strip hardcoded DB/SMTP/e-invoice creds; exclude `appsettings.local.json` from publish | 6/6 SMTP config tests; 4,520-file scan clean. |
| 13 Dec | `0a53cb28` | Bounded Standard Cost operator revaluation (preview/confirm, value-only) | 4/4 SQLite; 1/1 SQL `-StandardOperatorRevaluation`; 1,937/1,937 focused gate. |
| 13 Dec | `c3d7f313` | `StockValuationEpochGuard` for valuation, period close, Costing Center, repair | 56/56 SQLite; 1/1 SQL `-CrossEpochClose`; 1,941/1,941 focused gate. |
| 13 Dec | `a03fc116` | Inactive-ledger epoch guard for Sales COGS, GP, and invoice-cost proof | 50/50 SQLite; 1/1 SQL `-CrossEpochClose`; 1,944/1,944 focused gate. |
| 13 Dec | `4b4f57b6` | Replay readiness & SQL preflight inactive-ledger safeguard | 52/52 non-SQL; 1/1 SQL `-CrossEpochClose`; 1,946/1,946 focused gate. |
| 13 Dec | `48b7a533` | Costing Center missing-source detection before 50-row limit | 54/54 non-SQL; 1/1 SQL `-MiscReceiptDraftClose`. |
| 13 Dec | `b531ae3b` | Staging health preflight SQL script (`inventory_stock_integrity_cutover_preflight.sql`) | 4/4 non-SQL; 1/1 SQL `-MiscReceiptDraftClose` (synthetic). |
| 13 Dec | `4abbbaf2` | Staging schema/index/trigger inventory added to preflight script | 4/4 non-SQL; 1/1 SQL `-MiscReceiptDraftClose` (synthetic). |
| 13 Dec | `6d495b4f` | Legacy SQL test-connection safety (remove `DefaultConnection` fallback) | 9/9 safety checks; 52/52 legacy tests skip without scratch conn. |
| 13 Dec | `5da74608` | Standard revaluation requires non-blank approver & approval timestamp | 9/9 SQLite; 1/1 SQL `-StandardOperatorRevaluation`; 1,953/1,953 focused gate. |
| 13 Dec | `5dc96e7d` | No-active-ledger & multi-active-epoch fail-closed guard on close/snapshots | 129/129 non-SQL; 1/1 SQL `-CrossEpochClose` & `-PeriodCloseReport`; 1,958/1,958 focused gate. |
| 13 Dec | `20bd8091` | Costing Center broken-reversal & backdate-blocker query-limit fixes | 131/131 non-SQL; 1/1 SQL `-MiscReceiptDraftClose`. |
| 13 Dec | `afdb0f94` | `PurchaseCostInquiryService` archived-invoice, unsealed, & epoch guards | 368/368 non-SQL; 1/1 SQL `-PurchaseEstimate`. |
| 13 Dec | `8466b6a8` | FG cost trace & `CostingRepairPlanner` epoch safeguards | 152/152 non-SQL; 1/1 SQL `-CrossEpochClose`. |
| 13 Dec | `bc0f8fa5` | Period-close line masking & active-epoch valuation snapshot guard | 128/128 non-SQL; 1/1 SQL `-PeriodCloseReport`. |
| 14 Dec | `5eadd49a` | Costing Center timeline `EffectiveAt` ordering & inclusive date-only `To` filter | 136/136 non-SQL; 1/1 SQL `-MiscReceiptDraftClose`. |
| 14 Dec | `48626649` | Production stock history epoch safeguard (card, movement, as-of, recon) | 14/14 non-SQL; 1/1 SQL `-ProductionLocationInquiry`. |
| 14 Dec | `72a5a484` | FG receipt detail & post/retry cost visibility epoch guard | 20/20 non-SQL; 1/1 SQL `-CrossEpochClose`; **1,972/1,972 focused gate**. |
| 14 Dec | `91e82818` | Invoice COGS gross/net-of-returns contract documentation & WAC test | 1/1 targeted WAC SQLite check (focused gate not rerun after this). |
| 14 Dec | `07e48dc` | Approved Standard Cost revision and atomic inventory revaluation | 4/4 SQLite; 1/1 isolated SQL; 1,976/1,976 focused gate; 0 scratch databases left. |
| 14 Dec | `f1ac415` | Atomic Costing Center permission setup with clear prerequisite errors | 1/1 isolated SQL; 0 scratch databases left; no costing logic changed. |
| 14 Dec | `2dfe9cc` | Current local candidate release checks | 1,976/1,976 focused; 1/1 FIFO SQL and 1/1 Standard SQL; 0 scratch databases left. |

---

## 4. Stage 1 Freeze & Mandatory Guardrails

* **Feature freeze:** Keep `OpenPeriodBackdatedReplayEnabled` and Production/Subcon flags **OFF**. Preserve existing WAC, FIFO, and Standard engines, insert-only valuation facts, `StockPostingCoordinator`, and `BranchStockTransactionLock` (15,000 ms timeout).
* **Database safety:** Never connect tests to operational `ERPWeb`. All SQL tests must use `scripts/testing/run-multi-wac-sql-scratch.ps1` with identity-checked disposable databases and **0 leftovers**.
* **Risk-based testing:** Do not rerun the 228-case SQL matrix for documentation or read-only report tweaks; run targeted checks for read-only fixes and a clean focused gate + impacted SQL cases for the final RC commit.
* **Safe commands (working today):**
  ```powershell
  # Focused non-SQL costing gate
  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\testing\run-costing-regression.ps1 -NoBuild

  # Single isolated disposable SQL case
  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\testing\run-multi-wac-sql-scratch.ps1 -NoBuild -StandardOperatorRevaluation
  ```

---

## 5. Deferred (Not Stage 1 Blockers)

* **Stage 2 Backdated Replay:** `OpenPeriodBackdatedReplayEnabled` is currently a global `IConfiguration` boolean, not branch-scoped. Do not enable globally for a pilot branch; requires per-branch implementation, `CheckReplayReadinessAsync`, and `scripts/preflight-open-period-backdated-replay.sql` if later authorized.
* **Optional Test-Runner Profiles:** Implementing `-SqlProfile Stage1/Stage2/Targeted` and a machine-readable 228-case manifest is optional ergonomics and must not delay Stage 1 release.
