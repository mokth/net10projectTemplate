# QA Posting, Rollback, and Costing Acceptance Plan — Production V2

**Status:** `NOT YET APPROVED — PENDING PHASE 0 CONTRACT LOCK`

## MANDATORY EXECUTION MODE

Start at Phase 0 and proceed in order. Advance only after the applicable build, test, deployment, regression, authorization, quantity and costing, concurrency and repository-verification gates pass. On a failed gate or source conflict, stop the affected work and record the failure, cause, affected files and data, changes already made, corrective action and whether rollback is needed. Continue independent read-only verification. Obtain the user's approval before any change to the costing framework, shared stock posting, schema or rollout defaults.

## Repository review decisions

These decisions override any assumptions in the supplied draft. Phase 0 is ready for read-only verification and disposable baseline testing. Implementation and activation are **NOT APPROVED**.

| Severity | Verified evidence and impact | Required correction |
|---|---|---|
| Critical | `DeliveryInstanceId` is populated in QA case and grant data. `QaReceiptAuthorizationService.ClaimLineAsync` has no caller and does not match the durable delivery identity. PO line plus an editable delivery note cannot distinguish two deliveries reliably. | Prove a persisted company/branch/delivery/receipt-line binding and write the wrong-delivery test first. If the existing model cannot express the binding, document the minimum QA-owned schema or source-contract proposal and ask before editing. |
| High | Normal GRN in `IvInventoryPostingService.cs` validates PO quantities, calls `_qaReceipt.ClaimGoodsReceiptAsync`, then calls `BeginStandaloneLedgerAsync`. A grant exhausted by the first successful request can conflict with a retry unless the route identifies the original operation first. | Characterize the actual public response for a same-source sealed retry, a changed request, and a new posting cycle. Assert no second QA, PO or value effect and no false QA shortage on the original retry. If the existing hook cannot provide this outcome, request approval for a scoped stock-posting change. |
| High | `QaReceiptAllocation.DocumentRevision` exists, while `RestoreGoodsReceiptAsync` selects POSTED allocations by company/branch/batch and ignores `details`. Multiple replay implementations call the same hooks. | Prove the original cycle, root vs. dependent ownership, and valid legacy fallback. A stale rollback after repost must leave the new cycle intact. A value-only rebuild must preserve other documents' allocations and audit. Do not apply today's QA policy to historical dependents. Newly posted backdated roots still need an explicit policy decision and existing replay/period guards. |
| High | The proposed universal lock order conflicts with `IvStockCountService.Replay.cs`, which locks balance slices and then checks QA holds. QA approval/release loads the case before branch-lock acquisition in `QaCaseService.cs`. | Document each real route and competing lock order, distinguishing data reads from held update locks. Revalidate authoritative case, policy, source and availability after any wait. Preserve proven ordering and request approval before changing shared locks. |
| High | `IvSpShipmentService` has no direct QA hook in its allocation path. Normal DO and direct-invoice stock posting use `PostStockOutInTransactionAsync`, which reaches `PostInventoryMICoreAsync` and the existing physical hold check. | Test shipment reservation/availability separately from commit. Verify each ordinary and replay route before classifying a missing hook. Preserve holdings at company/branch plus `BalLocId` for physical stock and `ProductionBalLotId` for WIP. For count, test 15 against 20 held and the exact boundary 20 through public routes. Existing projected-quantity checks refuse a result below the active hold. |
| High | `QaPolicy.Enabled` is derived. `CompanyQaEnabled` and `ReleasedWorkflows` are proposed names. The applicability rule by source is still undecided. | Sign off the predicate, company/default/legacy precedence and transition behavior before coding. Prefer the existing versioned policy model where it can represent the contract. Case presence is never the requirement trigger. Approve the treatment of stored legacy settings before migrating them. |
| Medium | `QaSchemaReadiness.ForFeature` uses the foundation and each required pair. No visible allowlisted table yields unknown provenance. `EvaluateAsync` caches by `AppDbContext` instance, including probe failure. | Preserve the supported absent-schema path without assuming an installation never existed. Test required feature pairs, missing columns/indexes, SQL metadata visibility, and recovery in a fresh context after deployment or transient failure. Recheck actual context lifetime before any cache change. |

The test plan must compare the same quantities, dispositions, dates, UOM, and financial inputs in QA-enabled and baseline runs. Test fractional partials, the final residual and a genuine `0.0001` overclaim separately. An exhausted grant is a useful retry fixture but the expected public response must be verified at the actual entrypoint. Exact QA history, PO, stock, WIP and cost state are required assertions in addition to the returned status.


## Objective

Enable QA once per company. Any transaction matching the company's inspection rules must automatically obtain the required QA authorization before posting, with users approving inspections through the QA workflow. Inventory and Production remain the sole owners of physical stock, WIP, valuation, and cost reversal.

Implement and certify each QA workflow independently through explicit phase exit gates before exposing it under the default live company policy. Preserve existing company policies and historical QA obligations during rollout. This document is the implementation, contract, and test specification; it contains no code or rollout changes.

**Source baseline:**
- Repo / Branch: `mokth/net10projectTemplate`, clean `productionv2` worktree at `3b61c8e603773ac183b5d650c4d1d0c98967e6b8`.
- Reference manifests & runner: `plans/productionv2_backdated_replay_impact_manifest.md`, `plans/productionv2_qa_replay_integration_20261104.md`, and `scripts/testing/run-costing-regression.ps1`.
- Costing plans in `plans/` naming `production` apply their valuation, lineage, and period-close requirements through live `productionv2` entrypoints and current replay limits.

---

## Confirmed Current Problems

| Evidence | Required Correction |
|---|---|
| `ErpWeb.Core/Quality/QaCaseService.cs`: `ApproveAsync` approves the case and handles holds/follow-up, but private helpers `IssueIncomingGrants`, `IssueFgGrants`, and `IssueNonGoodGrants` have no callers. | Issue posting grants from approved, revalidated source evidence for released workflows. Keep record-only approvals usable with zero posting entitlement. |
| `QaReceiptAuthorizationService.ClaimGoodsReceiptAsync`, `QaFgAuthorizationService.ClaimFinishedGoodAsync`, and `QaNonGoodAuthorizationService.ClaimDailyProductionAsync` return frozen errors on enabled paths. Restore methods can reverse existing allocations. | Complete forward eligibility and allocation checks per phase. Preserve and test historical reversals independently of current policy. |
| `QaPolicyService.SaveAsync` freezes new workflow activation. `QaPolicy.Enabled` is derived from individual fields. `AppSettingCatalogue.QaRequireInspectionOnReceipt` is declared and tested with no production caller on this revision. | Define one company-facing activation, one server-side applicability predicate, and one policy precedence table. Retire or migrate conflicting settings. |
| `QaReceiptAuthorizationService.ClaimLineAsync` is unused. It matches PO/release/line, item, UOM, and optional delivery note/lot, but does not enforce stored `DeliveryInstanceId`. | Prove the persisted receipt-to-inspection binding for two deliveries against the same PO line. Harden the dormant helper with wrong-delivery regression tests. |
| Stock-out, hold, and replay checks are distributed across Inventory/Production services. Transfer, count, and FG rollback have QA boundaries, but no direct QA authorization call was found in `IvSpShipmentService.cs`. | Audit all downstream outflow and availability writers in Phase 0 before activating holds. Any uncovered framework writer requires approval before editing. |

---

## Scope, Authority, and Change-Approval Guardrails

| Workflow | Public Entrypoint & Existing Authority | QA Evidence |
|---|---|---|
| **1. Stock Goods Receipt (GRN)** | `IvGoodsReceiptService.PostAsync/RollbackAsync` → `IvInventoryPostingService` (inventory history, PO received qty, `IvBalLoc`, valuation facts, item cost state, FIFO layers). | `QaReceiptGrant`, `QaReceiptAllocation` (partial receipts, mixed lines, delivery/lot identity, non-stock GR exemption). |
| **2. Finished-Goods Receipt (FG)** | `ProductionFinishedGoodReceiptService.PostAsync/RollbackAsync` in `.Posting.cs` (WIP pool movements, FG receipt history, production links/facts, valuation). | `QaFgGrant`, `QaFgAllocation` (source lot/pool, receipt source line, adjustment/FG-staging, rollback guards). |
| **3. Daily Production Non-Good** | `ProductionOutputService.PostAsync/RollbackAsync` in `.Posting.cs` and `.Rollback.cs` (output, WIP consumption, scrap/reject/hold behavior). | `QaNonGoodGrant`, `QaNonGoodAllocation` (output source, exact approved disposition quantities, good-only output). |
| **4. Physical & Logical Holds** | `QaCaseService.ApproveAsync/ReleaseHoldAsync`; physical callers (`IvInventoryPostingService`, `IvStockCountService`, FG rollback); logical checks (`ProductionStockWriter`); audited downstream writers. | `QaPhysicalHold/Allocation`, `QaLogicalHold`. Holds reserve eligible stock/WIP only; hold/release alone leaves physical on-hand, WIP, and financial value unchanged. |
| **5. Historical Replay & Close** | WAC, FIFO, and Standard public replay/rollback routes and period guards (`.WacReplay.cs`, `.FifoReplay.cs`, `.FifoCountReplay.cs`, `.StandardMrReplay.cs`). | Preserve valid historical allocations and hold evidence. Reconcile original owner and active generation. Unsupported graphs remain blocked atomically. |

### Non-Goals and Mandatory Escalation Rule
QA owns authorization, approved quantity, holds, and audit. Stock and Production writers own quantity movement and financial evidence. Cost formulas, FIFO consumption, Standard variances, WAC, cost-layer precision, posting coordinator, ledger identities, replay algorithms, epoch, and period-close behavior remain baseline.

**Pause-before-editing guardrail:** If any QA route requires editing a costing/stock-posting framework file, lock order, ledger identity/fingerprint, replay contract, or database schema, **pause that route and obtain explicit approval before editing**. Provide:
1. Exact file and method
2. Failing public-path test
3. Why the existing QA hook is insufficient
4. Affected routes and cost methods
5. Smallest proposed change

QA-only work and characterization tests may continue while awaiting approval. Subcon feature defaults and Production/WIP Subcon are out of scope; Subcon transfer and Receive-Back QA hold behavior are regression cases.

---

## Phase 0: Discovery & Contract Lock (Read-Only Gate)

**No production code or DDL may be written until all six contracts below are verified against the pinned baseline and signed off.**

### Contract 0.1 — Policy Precedence & Applicability Predicate
- Define the exact server-side applicability predicate for GRN, FG, and Non-Good (e.g., item master flag, category, vendor, warehouse, or all stock lines). The presence or absence of a QA case must **never** decide whether a source requires inspection.
- Define the exact precedence table combining:
  1. Company-level master activation in `QaSettings.razor`. `CompanyQaEnabled` is a proposed name.
  2. Certified workflow availability for phased rollout. `ReleasedWorkflows` is a proposed option.
  3. Legacy company policies and explicit opt-outs
  4. Disposition of `AppSettingCatalogue.QaRequireInspectionOnReceipt` (remove, deprecate, or migrate)

### Contract 0.2 — Authoritative Source Identity & Grant UOM Denomination
- Resolve the confirmed receipt-to-inspection binding gap in `QaSourceResolver.cs`, `QaFoundation.cs`, `QaFoundationConfiguration.cs`, and `scripts/create-qa-*.sql`. Confirm whether `DeliveryInstanceId` is populated on both sides or whether a QA-owned schema delta is required. A printable delivery reference alone is insufficient.
- Confirm authoritative source revision, item, lot, UOM, and disposition keys for FG and Non-Good output.
- Lock **Grant UOM Denomination** (Stock/Base UOM vs. Source Transaction UOM) and rounding rules at `decimal(18,4)` so multi-partial receipts with fractional UOM conversions cannot fail on `0.0001` rounding dust.

### Contract 0.3 — Backdated Replay QA Contract
Inspect `.WacReplay.cs`, `.FifoReplay.cs`, `.FifoCountReplay.cs`, and `.StandardMrReplay.cs` and lock the exact rule for:
- **Unaffected historical documents during replay:** Preserve existing allocations and audit for unaffected documents. Prove root and dependent ownership before applying QA claims or reversals.
- **Policy drift:** Later QA activation alone must not reject an otherwise supported historical dependent. Preserve existing period and replay refusals.
- **Grant state drift:** Replay must not reopen closed QA cases, collide with exhausted grants, or duplicate audit rows.
- **Cycle-scoped restore:** Confirm every restore hook identifies the exact posting cycle/lineage rather than only a document ID.

### Contract 0.4 — Verified SQL Server Lock Order
Document the actual order across every public route. Inventory the following resources without assuming the same acquisition sequence on every route:
1. Transaction-owned Branch Stock AppLock (if required)
2. Source Document / PO / Work Order lock
3. QA Grant / Hold rows (locked via `UPDLOCK, HOLDLOCK`, ordered deterministically by `Id ASC`)
4. Inventory Balance / Cost Layer locks

Characterize the baseline load and lock order, then confirm whether `QaCaseService.ApproveAsync` requires the branch stock lock for **all** approvals (which serializes QA clerks against stock posting) or **only** when placing/releasing holds.

### Contract 0.5 — Downstream Hold Granularity & Writer Coverage Matrix
- Preserve company/branch plus `BalLocId` for the physical pile and `ProductionBalLotId` for logical WIP. Validate the source slice at each entrypoint.
- Verify and preserve **Stock Count Below Hold** behavior (`IvStockCountService`): if book stock is 100, active QA hold is 20, and physical count is 15, require refusal when the authoritative projected pile is below the hold and assert unchanged commitments and balances.
- Audit all downstream writers upfront and determine which availability and posting stages have a QA gap (including `IvSpShipmentService.cs`, direct sales invoice, stock issue, transfer, count, vendor return, scrap, Subcon Send-Out/Receive-Back, WIP issue/return/transfer, sales returns, and picking reservations) so any required framework edits are approved in Phase 0.

### Contract 0.6 — Schema Readiness Fail-Closed & Caching Rules
- Define exact schema states:
  - **0 visible allowlisted QA tables** after a successful probe → absent catalog with unknown provenance (preserve supported no-QA path).
  - **Required feature pair incomplete** → fail closed for the affected feature. Check foundation, columns and indexes.
  - DB connection/permission error → unknown schema (**fail closed**).
- Verify `QaSchemaReadiness` caching behavior so deploying QA scripts without an app restart cannot silently keep an "uninstalled" cache, and test fixtures remain isolated.

### Phase 0 Exit Gate
- [ ] All 6 contracts documented and signed off.
- [ ] Baseline QA and costing suites executed and recorded (SHA, counts, exit codes).
- [ ] Any required schema or framework-file edits explicitly approved before Phase 1.

---

## Implementation Phases (Gated Delivery)

Each phase follows the same engineering standards:
- **Single transaction (P1):** QA grant/allocation/restore commits or rolls back atomically inside the caller's `DbContext` and transaction. No independent commits; no added stock writes.
- **Concurrency (P2/P3):** Follow the verified lock order for the public route; re-read grant status and active allocations inside the transaction; include pending tracked allocations in same-root calculations; use all-lines validation/claim so a shortage never leaves a partial subset committed.
- **Idempotency ordering (P4):** Resolve the original sealed identity before any new QA consumption on a retry. Validate the public result contract. Escalate a necessary shared call-order change before implementing it.
- **Fingerprints & Revalidation (P5):** Revalidate authoritative source/material evidence in-transaction; refuse stale changes and post-rollback draft edits that alter lot, item, PO line, or delivery identity.
- **Schema:** Start with existing schema (`decimal(18,4)`, row versions, filtered unique active-allocation indexes such as `(GrantId, BatchDetailId)`, `(GrantId, SourceId)`, `(GrantId, ProductionOutputId)`).

### Phase 1 — Stock Goods Receipt (GRN)
- **Scope:** `QaCaseService.ApproveAsync` (incoming grant issuance), `QaReceiptAuthorizationService.ClaimGoodsReceiptAsync` / `Restore*`, `IvGoodsReceiptService.PostAsync/RollbackAsync`.
- **Key requirements:** Enforce authoritative delivery/lot/PO-line binding; support partial receipts, mixed lines, and non-stock GR exemption; verify paired costing parity (WAC, FIFO, Standard) and backdated replay per Contract 0.3.
- **Phase 1 Exit Gate:** Focused GRN tests, paired costing parity, replay/rollback tests, and SQL Server concurrency tests green with recorded TRX evidence.

### Phase 2 — Finished-Goods Receipt (FG)
- **Scope:** `QaCaseService.ApproveAsync` (FG grant issuance), `QaFgAuthorizationService.ClaimFinishedGoodAsync` / `Restore*`, `ProductionFinishedGoodReceiptService.PostAsync/RollbackAsync`.
- **Key requirements:** Match source lot/pool, receipt source line, adjustment/FG-staging, and rollback guards; verify WIP pool/FG valuation parity and downstream consumption blockers.
- **Phase 2 Exit Gate:** Focused FG tests, paired costing parity, rollback/repost, and SQL Server concurrency tests green.

### Phase 3 — Daily Production Non-Good Quantities
- **Scope:** `QaCaseService.ApproveAsync` (non-good grant issuance), `QaNonGoodAuthorizationService.ClaimDailyProductionAsync` / `Restore*`, `ProductionOutputService.PostAsync/RollbackAsync`.
- **Key requirements:** Match output source and exact approved disposition quantities (scrap/reject/rework/hold); cover good-only output bypass. For paired costing parity, both QA-off and QA-on runs must carry identical disposition quantities on the production output document (QA only authorizes posting).
- **Phase 3 Exit Gate:** Focused Non-Good tests, paired costing parity, rollback/repost, and SQL Server concurrency tests green.

### Phase 4 — Physical & Logical Holds
- **Scope:** `QaLogicalHoldAuthorizationService.cs`, `QaPhysicalHoldAuthorizationService.cs`, and all audited downstream writers from Contract 0.5.
- **Key requirements:** Verify reservation and authoritative posting enforcement at the locked granularity across the audited routes. Implement only gaps demonstrated by public tests and covered by the approval rule. Enforce stock-count-below-hold rule.
- **Phase 4 Exit Gate:** Focused hold tests, downstream writer coverage tests, and SQL Server concurrency tests (approve/release vs. post) green.

### Phase 5 — Single Company Activation, Rollout & Staging Sign-Off
- **Scope:** `QaPolicyService.cs`, `IQaPolicyService.cs`, `QaDtos.cs`, `ErpWeb.UI/Quality/QaSettings.razor(.cs)`, and source QA screens.
- **Key requirements:** Expose one company-facing activation action mapped to certified workflows; preserve existing companies' published policies; default ON only for eligible new companies after sign-off. Verify withdrawal behavior (stops new claims while preserving historical restore and active hold protection).
- **Phase 5 Exit Gate:** Full costing runner, full regression suite, staging period close/reopen, month-end reconciliation, and recorded rollback drill approved before changing live defaults.

---

## Verification & Test Specification

### 1. Focused QA Unit & Integration Tests (SQLite Relational Fixtures)
Extend `ErpWeb.Tests/Quality/QaIncomingGrantTests.cs`, `QaFgGrantTests.cs`, `QaNonGoodGrantTests.cs`, `QaLogicalHoldTests.cs`, `QaPhysicalHoldTests.cs`, `QaFoundationTests.cs`, `QaSchemaReadinessTests.cs`, and `QaPhase5SafetyTests.cs`. Preserve frozen-path tests for unreleased workflows; replace them only when that phase adds positive authorization and no-approval refusal tests.

| Test / xUnit Theory | Required Observable Result |
|---|---|
| `Company_enabled_requires_approval_only_for_matching_sources` | Off, on-matching, on-outside-rule, missing-policy/default, explicit opt-out, uninstalled (0/N), partial (1..N-1), and transient-error/cache-invalidation schema states. Missing case on matching source refuses post. |
| `Approve_emits_one_grant_for_authoritative_source_only` | Approved exact source emits one grant + audit in one commit. Duplicate, stale row version, unlinked source, invalid disposition, and self-approval fail/replay per rules. Zero physical/value effect. |
| `Grant_claim_rejects_wrong_delivery_lot_revision_uom_or_scope` | Wrong delivery on same PO line, wrong PO release/line, supplier, company/branch, lot, source revision, and UOM. Equivalent UOM works where supported without `0.0001` rounding-dust failure. Zero change on failure. |
| `Partial_claim_and_rollback_preserve_exact_approved_quantity` | Approved 10 → post 6 → post 4 → reject extra → rollback 6 → post 6 (active totals: 6, 10, 10, 4, 10). Include fractional boundary, mixed-line shortfall, and **post-rollback draft edit with changed lot/delivery** (must refuse old grant). |
| `Retry_on_exhausted_grant_returns_sealed_result` | Retry after the response is lost for a sealed 10-unit GRN against a 10-unit grant. Preserve the verified public retry contract, no false insufficient-grant failure and no new active allocation, PO quantity, ledger posting or value. Refuse reuse of the sealed success for a changed request. |
| `Hold_reservation_blocks_only_ineligible_outflow` | On-hand/WIP 100 with 20 held at locked granularity key: outflow 80 succeeds, 81 fails. Hold/release changes availability only. Include same-pile aggregated lines, QCHOLD, stock count below held qty, and blocked release/close with obligations. |
| `Restore_is_cycle_scoped_and_independent_of_current_policy` | Rollback after policy OFF restores only target source/cycle. Other sources, already-reversed rows, and repost cycles remain intact. Verify audit, case reopening, cross-period approval-then-post, and seeded historical allocations. |

### 2. Paired Costing Parity & End-to-End Tests
Extend `IvGoodsReceiptServiceTests`, `FinishedGoodReceiptTests`, and Production output tests. Pair identical scenarios (QA bypassed by policy vs. QA required + approved) and compare normalized financial facts by source/lineage (excluding provider IDs/timestamps) at existing rounding boundaries.

| Scenario | Evidence & Assertions |
|---|---|
| **WAC receipt** | Seed 10 @ 100 total; receive 6 @ 12 → 16 units / 172 value (10.75/unit). Rollback → 10/100. Repost → 16/172. PO received qty and QA allocation mutate once per cycle. |
| **FIFO receipt & issue** | Multiple cost layers, partial issue, final depletion. Layer order, consumed qty, remaining value, residual handling, and COGS match baseline. Consumed-receipt rollback follows refusal or supported replay. |
| **Standard receipt & variance** | Effective-dated standard vs. distinct purchase price. Received value, variance, PPV/COGS match baseline across rollback/repost and closed-period refusal. |
| **FG & Daily Production** | Partial FG receipts, multiple pools/lots, good-only output, split reject/rework/hold. WIP inputs/consumption, FG qty/value, residuals, scrap/variance match baseline. Downstream sale/WIP use preserves reversal blockers. Include missing valuation service and post-restore failure. |
| **Holds & downstream owners** | Ordinary/historical stock issue, transfer, count/adjustment, scrap/vendor return, WIP outflow, Sales DO/direct invoice/linked-invoice COGS, Subcon Send-Out/Receive-Back and rollback. Cover purchase settlement/PPV and month-end reconciliation. |
| **Atomic refusals & replay** | Inject failures after claim, after stock/value write, and before seal/commit. Fresh-context re-read asserts unchanged balances, document/PO/WIP state, allocations, active layers, and sealed facts. Test closed period, future POST, stale evidence, policy-drift replay, and lost-response retry. |

### 3. SQL Server Concurrency & Execution Evidence
Extend `ErpWeb.Tests/Quality/QaSqlServerConcurrencyTests.cs` and `ErpWeb.Tests/Inventory/Transaction/IvInventoryPostingSqlServerConcurrencyTests.cs` on a disposable SQL Server scratch DB (`ConnectionStrings__SqlServerTestConnection`, `ERPWEB_REQUIRE_SQLSERVER_TESTS=1`).
- Use independent connections for: two posts competing for the same grant remainder, duplicate source post, approve/release vs. post, post vs. rollback, and period close vs. post.
- Assert committed winner set, financial/QA invariants, lock-order timeout behavior, failure rollback, safe retry, pooled session-marker cleanup, and real DDL/filtered-index enforcement.

**Required Commands (run from pinned worktree, capturing TRX and exact pass/fail/skip counts):**

```powershell
dotnet build ErpWeb.slnx
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj --filter "FullyQualifiedName~ErpWeb.Tests.Quality&FullyQualifiedName!~SqlServer" --logger "trx;LogFileName=qa-focused.trx"
./scripts/testing/run-costing-regression.ps1
./scripts/testing/run-costing-regression.ps1 -IncludeSqlServer
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj --logger "trx;LogFileName=full-regression.trx"
```

Confirm test selection with `dotnet test ... --list-tests` when adding filters. Record branch SHA, provider, actual executed counts, and exit codes. **Skips or historical results cannot satisfy a required scenario.**

---

## Final Release Acceptance Checklist

- [ ] **Phase 0 signed off:** All 6 contracts locked; any required framework or schema change explicitly disclosed and approved before editing.
- [ ] **Phases 1–4 certified:** GRN, FG, Non-Good, and Holds each passed focused, paired costing parity (WAC/FIFO/Standard), replay, and SQL Server concurrency gates.
- [ ] **Phase 5 certified:** Single company activation and automatic inspection rule selection proven end-to-end; zero value movement from QA approval/holds alone.
- [ ] **Atomicity & Replay:** QA and stock/WIP/cost roots commit or reverse together, including legacy obligations and supported replay; refused attempts leave both unchanged.
- [ ] **Evidence recorded:** Actual SQL Server concurrency, period close/reopen, staging reconciliation, rollback drill, focused costing, and full regression TRX logs archived. Zero unresolved high-impact defects.

## Review scorecard

These scores assess the submitted plan's implementation readiness at the pinned revision.

| Repository correctness | Architecture | Data/schema | Transactions | Rollback | Locking | Costing boundaries | Regression | Tests | Agent readiness |
|---|---|---|---|---|---|---|---|---|---|
| 8 | 8 | 6 | 7 | 7 | 6 | 9 | 8 | 8 | 6 |

The critical delivery identity gap prevents implementation approval regardless of the scores. Source and test definitions were inspected. No test suite was run, and no application, schema or configuration files were changed during this review.
