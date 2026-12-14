# ProductionV2 Costing — Compact Continuation Plan (Repository Re-Review)

**Review date:** 12 December 2026 (Malaysia)  
**Repository reviewed:** `mokth/net10projectTemplate`, remote branch `productionv2`  
**Remote branch HEAD observed:** `f95e0e26dbc18f5ba98b23674656f66742d94f53`  
**Last costing production-code commit in this review window:** `3276adbed424a550fd5a45c540cc001bcc80f4c3`  
**Source hierarchy:** Current source and SQL schema > executable scripts / CI > commit/test artifacts > old narrative plan.  
**Outcome:** **NOT APPROVED FOR PRODUCTION ENABLEMENT (NO-GO)**. This is an approved *review and next-action queue*, not approval to enable costing or replay. **No source, database, CI, or repository mutations were made during this review.**

> **Evidence limits:** I reviewed the current **remote GitHub branch**, not the user's Windows local worktree, deployed runtime configuration, SQL Server, restored staging database, or local `.trx` files. A local checkout may have unpushed commits or dirty files not visible here. Never infer that a remote-file existence proves a script was executed or a database object is installed.

## 1. Corrected Status Dashboard (do not re-open completed work)

| Item | Accurate status on inspected remote branch | Evidence / next decision |
|---|---|---|
| Draft-save vs month-end serialization (Inventory, Production MI, PO CN/DN vendor return, Sales shipment) | **IMPLEMENTED / historically targeted-tested** | Current source contains the relevant services; completed commits include `bf3be42`, `700661b`, `82037ae`, `3276adb`. Do not create another general audit slice without a reproducible failure. |
| Full non-SQL regression | **DOCUMENTED PASS** for implementation `3276adb`: **6,694/6,694** | `newplans/costing_plan.md` was updated by `e0a880e` recording 33m14s, 0 failures/skips. The local TRX was not independently run or inspected here. Later HEAD `f95e0e` changes test code, not production code. |
| Focused costing CI | **PASS at `e0a880e`**; newer HEAD run was **IN PROGRESS when checked** | GitHub Actions *Costing Regression Gate* run `48950009083` succeeded. Run `48959278278` for `f95e0e` had not finished when inspected. Do not mark its result as green. |
| Selected SQL Server regression | **OPEN at latest HEAD** | Historical **133 commands / 158 tests** from 4 December are stale. **CURRENT `scripts/testing/run-costing-regression.ps1 -IncludeSqlServer` contains 227 distinct SQL scratch-runner invocations**, so the old 133-case manifest is not the current manifest. No fresh complete 227-case result or scratch cleanup was verified. |
| Shared stock/costing architecture | **PRESERVED in inspected source** | `StockPostingCoordinator`, valuation, Standard revaluation, cost resolver, branch lock present. This was not a full invariant-by-invariant executable audit. |
| Period-close price masking | **IMPLEMENTED IN SERVICE AND UI** | `IvPeriodCloseService.ListAsync/GetAsync/InquiryAsync/ListInquiryPeriodsAsync` call `PermissionCodes.ViewPrice` and map monetary DTOs accordingly; `IvPeriodClose.razor.cs` and `.razor` also hide the column. **Only role assignment/UAT and other refusal wording remain open**, not a new basic masking implementation. |
| Standard Cost revaluation service | **SERVICE EXISTS / REGISTERED; OPERATOR PATH UNPROVEN** | `StandardCostRevaluationService` and `IStandardCostRevaluationService` exist and are registered in `CoreServiceCollectionExtensions.cs`; no revaluation action was identified in reviewed Stock Master / Costing Center UI. A repository-wide caller check and owner UX decision remain necessary. |
| Invoice COGS vs Sales GP | **CURRENT IMPLEMENTATION DIFFERENT; BUSINESS DECISION OPEN** | `StockValuationQueryService.GetInvoiceCogsAsync` sums outgoing cost facts; `SalesGrossProfitInquiryService` explicitly subtracts attributable returned cost. Do **not** change financial semantics without owner approval. |
| Staging SQL objects and preflight | **REPOSITORY SCRIPTS EXIST; STAGING NOT VERIFIED** | `scripts/alter-open-period-backdated-replay.sql`, `scripts/preflight-open-period-backdated-replay.sql` and related schema files exist. Installed indexes, filters, triggers, data quality and performance on restored staging remain unproven. |
| Manual Stage 1 UAT and sign-off | **OPEN** | No staging/UAT execution or owner acceptance was demonstrated. |
| Archive/swap to compact active plan | **NOT DONE IN REMOTE REPO** | Repository still contains verbose `newplans/costing_plan.md` (~413 KB). `plans/costing_audit_log.md` was not found in the inspected `plans` directory. Keep the old file intact until safely archived; this reviewed compact plan is a proposed replacement, not an applied change. |

### Material corrections to the earlier compact plan

1. **Do not say CI runs all 6,694 tests.** `.github/workflows/costing-regression-gate.yml` runs the **focused costing runner** only. Full-suite CI is **not established**. Either add a separately approved complete non-SQL release check or use the documented local release sweep. Do not make CI configuration changes just to satisfy a checkbox.
2. **Do not treat the previous 133-case SQL sweep as today's complete suite.** The current `-IncludeSqlServer` switch invokes **227 distinct** named SQL scratch cases; freeze and record the exact *Stage 1 applicable* manifest before running. Keep relevant concurrency/duplicate-posting/atomicity/month-end checks mandatory; classify genuinely replay-on-only Level 2 cases separately, with explicit owner approval and rationale. Never arbitrarily drop cases to make the result green.
3. **The latest HEAD is not `3276adb`.** HEAD `f95e0e` is **3 commits ahead**, consisting of documentation plus a test-only fix. The new test replaces a service-level draft edit with a direct EF SQL `ExecuteUpdateAsync` in a stale-plan contention fixture; the test's intended assertion must still pass in the targeted SQL run. This does not demonstrate a costing-engine change.
4. **Stage 2 per-branch replay activation is NOT presently established.** At least `IvInventoryPostingService` reads `IConfiguration.GetValue<bool>("OpenPeriodBackdatedReplayEnabled")` into a service-wide boolean, not a branch-keyed setting. Do not enable the setting globally believing it affects only one branch. Stage 2 needs verified per-branch control *across all calling modules* or a separate, expressly approved controlled-deployment policy. This does not block Stage 1 with replay OFF.
5. **GitHub branch protection is NOT enforcing green checks.** GitHub reports `productionv2` `protected: false` and required-status-check enforcement `off`. CI success is useful evidence, but **not** an enforced merge/release gate. Formal owner sign-off must check the actual target commit until authorized protection is configured.
6. **Security release blocker discovered outside costing:** The **public** repository contains **credential-looking hardcoded passwords** in `ErpWeb/appsettings.json` and `ErpWeb/appsettings.Production.json`. **Do not copy their values into logs, tickets, or agent plans.** Immediately determine whether credentials are live and rotate/revoke any exposed secrets; move credentials into securely managed runtime configuration, ensure they are absent from commits and artifacts, and plan a controlled Git history remediation where appropriate. Production enablement should be blocked until the exposure is addressed. This finding does *not* authorize modifying live systems as part of the costing task.

## 2. Stage 1 Freeze — mandatory AI agent contract

- **Freeze new replay feature expansion.** `OpenPeriodBackdatedReplayEnabled` remains **OFF**; any Production/Subcon feature activation remains **OFF** unless separately authorized. Preserve the current WAC, FIFO and Standard engines and insert-only valuation facts. Never rewrite `StockPostingCoordinator`, `BranchStockTransactionLock`, FIFO consumption, `StockCostState`, `StockValuationFact` or production WIP accounting merely to pass a test.
- **Current remote source is authoritative for review**, but before code changes verify the local target checkout, expected `productionv2` branch, HEAD and dirty working tree. The intended local staging worktree in older plans is `C:\wincom\net10projects\.replay-productionv2-20261104`; **do not assume it exists or is synchronized**. Do not modify the separate `C:\wincom\net10projects` checkout.
- **Never test against operational `ERPWeb`**, change production data, run EF migrations or introduce schema changes under this continuation plan. Use identity-checked disposable SQL scratch DBs, and require **zero leftovers**.
- For confirmed defects trace **draft/save → post → stock/cost/WIP → allocations/downstream → rollback/repost → month-end/concurrency**. Prove correct quantity, value, FIFO layers, document state, idempotency and rollback-on-failure; preserve exact lock order and a single atomic SQL transaction.
- **Risk-based tests, not a fixed test-count cap.** Usually 1–2 focused new tests per defect, but add necessary independent invariants. Routine change: affected tests plus downstream cases. Shared-costing change: focused gate + relevant SQL cases. Final release: current approved matrix + complete regression evidence. No repeated 33-minute full sweep for every isolated test edit.
- **No unrequested pushes**, activation, production fixes or deployment. Record commit, code/test changes and exact `passed/failed/skipped`; don't report undocumented green results.

## 3. Stage 1 Go/No-Go Gates — actual remaining work

### Gate 0 — Security & release governance (**Critical, newly surfaced**)

- [ ] **Credential exposure:** Verify/remediate credential-looking hardcoded values in public repo; revoke/rotate exposed credentials if active, move to runtime secret storage, investigate artifact/history exposure. Coordinate with owner/security ops; do not print secrets or alter live DB in this task.
- [ ] **Release evidence governance:** Record exact release commit; verify focused and full regression evidence. Branch protection currently OFF, so use explicit owner sign-off. Enabling status checks/branch protection is a separate authorized repo-admin task.

### Gate 1A — Tests and release-candidate proof

- [x] **Production-code baseline non-SQL:** Tracked plan records `6,694/6,694` at `3276adb` (documentation successor `e0a880e`). No subsequent production-code change was found in the 3-commit comparison to `f95e0e`.
- [x] **CI focused costing at `e0a880e`:** GitHub Actions success observed.
- [ ] **Current HEAD changed-test confirmation:** Verify the focused CI run for `f95e0e` finishes successfully and rerun the affected stale-plan SQL test(s) introduced/modified by that commit.
- [ ] **Freeze release SQL manifest** from current script's **227 distinct invocations**: mark essential Stage-1 scenario/risk categories versus deferred replay-on-only cases, citing source or proof for each deferred group. An unapproved shortened list is not sufficient.
- [ ] **Execute agreed Stage-1 SQL Server matrix at release candidate** with no failures/unexplained skips, per-case logs, database identity and zero leaked scratch DBs. A final release-candidate SQL regression pass is required if production code later changes materially. A single test file having passed is not a matrix pass.
- [ ] **Full suite coverage strategy:** Actual CI workflow currently covers focused non-SQL tests only. Since a clean full 6,694-test run exists on production-code baseline, do **not** rerun it merely for docs; update/confirm whole-suite evidence when the release candidate changes meaningfully or when failing gates reveal regression. Owner to approve final verification policy.

### Gate 1B — Product choices and end-user controls

- [ ] **Standard final depletion dead end (High):** `IStandardCostRevaluationService.RevalueAsync` exists and DI is wired; safe, role-controlled operator flow not verified. Inspect all approved Standard Cost revision write paths and actual UI/API consumers, then choose a *minimal* business solution: (a) authorized revaluation preview/execute UI with audit + exact value-only reconciliation **or** (b) block creating/approving a cost revision that would strand remaining stock, with appropriate revaluation/correction instructions. Do not arbitrarily freeze all Standard Cost changes or perform automatic revaluation.
- [ ] **Invoice COGS owner contract (Medium/High for reporting):** Decide whether `GetInvoiceCogsAsync` is explicitly **gross outbound COGS** (document/report label) or should become **net of matched returns** (requires owner-approved accounting semantics and reconciliation against `SalesGrossProfitInquiryService`, allocations and posted/rolled-back notes). Do not silently alter stored valuations, return allocations or GL.
- [x] **Existing period-close amount masking code** confirmed in server and UI: do not duplicate it.
- [ ] **UAT role/messaging:** Test permitted/denied roles, `VIEW_PRICE`, non-technical actionable refusal messages for closed/future period, insufficient quantity, missing valuation, unsupported replay and failed rollback. Only fix demonstrable operator issues; do not expand unrelated UI.

### Gate 1C — Restored staging (**not completed by source inspection**)

- [ ] **Schema/index/trigger existence AND exact definitions:** Check `IX_SaCurrRate_CurrCode_Dates`, `UQ_StockLedgerEpoch_ActiveBranch`, `IX_POVendorByItem_Company_ICode_Vendor`, `IX_IvTrxBatch_Company_Branch_TrxType_RefNo`, `IX_POInvoice_Company_Branch_InvNo`, all four `SaDocApplication` indexes, `TR_StockValuationFact_Immutable`, `UQ_AdSmParam_Key` (nonfiltered), `CK_PrWorkOrder_SnapshotFormat` and any current SQL `INDEX()` hints. A script in Git is not proof that staging has an index.
- [ ] **PO reference query-plan spot-checks:** `PoOrderService` delete/edit/cancel checks against staging-sized transactional history. Add indexes **only on evidenced scans/blocking** with explicit owner approval. Do not change costing computations.
- [ ] **Real concurrent-user check:** Draft saves/edits competing with post/rollback/month-end and FX updates in a staging restore; record branch-lock acquisition/waits, SQL deadlocks, and whether any expected operation exceeds 15,000 ms.
- [ ] **Read-only legacy health preflight + correction runbook:** Stranded drafts in closed months, Sales FX/local-amount mismatches, mixed ledger epochs, historical snapshots, orphaned postings, incompatible PO/Invoice currencies. Use approved current-period corrections; preserve closed-period authority.
- [ ] **Runtime flag/config check** on staging: do not assume repository defaults prove replay or Subcon features are OFF in deployment.

### Gate 1D — Manual UAT, reconciliation and approval

- [ ] **Manual post → downstream → rollback/repost** on restored staging: Inventory, GR/PI/PO_CDN, DO/INV/SA_CDN, Production IP/OUTPUT/FG/PRTN, Stock Count, QA and relevant Subcon custody with replay OFF. Use **only actual customer-supported costing methods**; don't explode into speculative permutations.
- [ ] **Month close → reopen → reclose**; verify physical stock, `StockCostState`, FIFO layers, WIP balances, sealed valuation and financial reports, with no closed-month mutations.
- [ ] **Controlled later-period correction UAT** for used workflows (Inventory ADJ, financial purchase/sales note, Production PADJ) and permissions.
- [ ] **Owner/QA sign-off** on exact source revision, configured flags, staging schema and blocking defect list. **NO-GO** until all mandatory gates are green.

## 4. Stage 2 — DEFERRED; not a Stage 1 blocker when replay OFF

- [ ] **Correct per-branch opt-in assumption**: repository evidence shows at least one global `IConfiguration` replay flag. Investigate **every** replay-capable service and define an explicitly approved activation strategy before any branch opt-in. **Never toggle global replay ON for a pilot branch**.
- [ ] Read-only `CheckReplayReadinessAsync` and `scripts/preflight-open-period-backdated-replay.sql` per prospective branch; account for tenant scope and exact epoch/costing policy.
- [ ] Extend replay benchmarks beyond historical 5M-row Inventory MR only **if** Stage 2 deployment is authorized. Run bounded SQL contention and cash/COGS/WIP reconciliation for the actually enabled routes.
- [ ] Retain Level-3 fail-closed and current-period correction policy. No speculative cross-module replay graphs, forced FIFO rebuilding, closed-month replay or global activation.

## 5. Ordered Next Actions for the AI Coding Agent

1. **Do not code costing yet.** Verify remote vs local HEAD/dirty changes and current CI outcome; preserve all historical `.trx` and audit logs. Report any local-only work that changes the baseline.
2. **Coordinate urgent credential remediation outside the costing change set.** It is a release gate but must not be mixed into transactional SQL/costing patches.
3. **Gate 1A**: Lock a risk-based SQL manifest out of the **227** configured checks, with no silent omissions; run targeted f95e stale-plan cases and the owner-approved Stage-1 SQL selection on disposable SQL databases. Save exact result artifacts and cleanup proof.
4. **Gate 1B**: Read current Standard Cost revision paths, propose the *smallest* safe operator workflow and obtain the owner's cost-meaning choice before edits. Confirm COGS gross/net reporting contract. Keep working price masking untouched.
5. **Gate 1C**: Execute on restored staging only, reconcile installed schema, index plans and actual data health. If staging cannot be accessed, mark blocked, **not done**.
6. **Gate 1D**: Run manual customer-focused UAT and only then request owner's Stage 1 GO/NO-GO. Continue to keep replay and Subcon production paths disabled.
7. **Plan migration**: Archive verbatim verbose `newplans/costing_plan.md` to a distinctly named audit file after checksum/length validation; then replace only the intended active plan path with this compact plan, preserving the original. No repository mutation without explicit instruction.

## 6. Primary Source Pointers (current remote branch)

- [GitHub branch / commit](https://github.com/mokth/net10projectTemplate/tree/productionv2) — inspected HEAD `f95e0e26dbc18f5ba98b23674656f66742d94f53`.
- [Costing audit history currently in `newplans/costing_plan.md`](https://github.com/mokth/net10projectTemplate/blob/productionv2/newplans/costing_plan.md).
- [CI costing workflow](https://github.com/mokth/net10projectTemplate/blob/productionv2/.github/workflows/costing-regression-gate.yml) — **focused costing runner only**, not 6,694-test full CI.
- [Current SQL gate script](https://github.com/mokth/net10projectTemplate/blob/productionv2/scripts/testing/run-costing-regression.ps1) — 227 distinct disposable SQL named invocations in `if ($IncludeSqlServer)` block.
- [Standard revaluation service](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb.Core/StockLedger/StandardCostRevaluationService.cs); [DI registration](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb.Core/CoreServiceCollectionExtensions.cs); [Costing Center UI](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb.UI/Inventory/Inquiry/IvCostingCenter.razor.cs).
- [Gross invoice COGS calculation](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb.Core/StockLedger/StockValuationQueryService.cs); [gross-profit return netting](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb.Core/Sales/SalesGrossProfitInquiryService.cs).
- [Period close service authorization](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb.Core/Inventory/IvPeriodCloseService.cs); [Period close UI authorization](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb.UI/Inventory/Transactions/IvPeriodClose.razor.cs).
- [Inventory replay flag in service](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb.Core/Inventory/IvInventoryPostingService.cs) — configuration key is not branch-scoped.
- [Latest test-only commit](https://github.com/mokth/net10projectTemplate/commit/f95e0e26dbc18f5ba98b23674656f66742d94f53); [focused CI run on newer HEAD](https://github.com/mokth/net10projectTemplate/actions/runs/48959278278) (in progress at inspection); [focused CI success on preceding commit](https://github.com/mokth/net10projectTemplate/actions/runs/48950009083).

**STOP RULE:** A gate is **DONE** only with source-linked implementation, real test/staging/UAT evidence at the intended revision, and the correct owner decision. Do not manufacture tests, mark stale evidence current, rewrite cost calculations, or label this plan "APPROVED FOR IMPLEMENTATION — 10/10" or "PRODUCTION GO" merely because it is short.
