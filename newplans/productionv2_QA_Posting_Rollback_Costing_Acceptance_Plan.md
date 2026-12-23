# QA posting and rollback acceptance plan for Production V2

## Objective

Enable QA once per company. A transaction that matches the company's inspection rules must automatically obtain the required QA authorization before posting. Users approve the inspection through the QA workflow. Inventory and Production continue to own physical stock, WIP, valuation, and cost reversal.

Implement and certify each QA workflow independently before including it in the default live policy. Preserve existing company policies and historical QA obligations during rollout. This document is the implementation and test specification. It contains no code or rollout changes.

**Source baseline** — `mokth/net10projectTemplate`, clean `productionv2` worktree at `3b61c8e603773ac183b5d650c4d1d0c98967e6b8`. Use the current branch's `plans/productionv2_backdated_replay_impact_manifest.md`, `plans/productionv2_qa_replay_integration_20261104.md`, and `scripts/testing/run-costing-regression.ps1` for supported routes and regression evidence. The costing foundation and final enhancement plans in `plans/` name `production` as their target. Apply their valuation, lineage, and period-close requirements using the live `productionv2` entrypoints and current replay limits.

## Confirmed current problems

| Evidence | Required correction |
|---|---|
| `ErpWeb.Core/Quality/QaCaseService.cs`, `ApproveAsync` approves the case and handles holds/follow-up. The private `IssueIncomingGrants`, `IssueFgGrants`, and `IssueNonGoodGrants` helpers have no callers. | Issue posting grants from approved, revalidated source evidence for the released workflows. Keep record-only approvals usable. |
| `QaReceiptAuthorizationService.ClaimGoodsReceiptAsync`, `QaFgAuthorizationService.ClaimFinishedGoodAsync`, and `QaNonGoodAuthorizationService.ClaimDailyProductionAsync` return frozen errors on their enabled paths. Their restore methods can reverse existing allocations. | Complete the forward eligibility and allocation checks. Preserve and test historical reversals independently of the current policy. |
| `QaPolicyService.SaveAsync` freezes new workflow activation. `QaPolicy.Enabled` is derived from individual fields. `AppSettingCatalogue.QaRequireInspectionOnReceipt` is declared and tested as a setting, with no production caller found on this revision. | Define one company-facing activation and one server-side applicability decision. Make the effective policy explicit and avoid independent settings that disagree. |
| `QaReceiptAuthorizationService.ClaimLineAsync` is unused. It matches PO/release/line, item and UOM, plus optional delivery note and lot. It does not enforce the stored `DeliveryInstanceId` when choosing grants. | Prove the persisted receipt-to-inspection link for two deliveries against the same PO line. Treat the dormant helper as candidate logic to harden, with wrong-delivery regression coverage. |
| Stock-out, hold and replay checks are distributed across Inventory/Production services. Inventory transfer, count and FG rollback have QA boundaries. The scan found no direct QA authorization call in `IvSpShipmentService.cs`. | Trace actual shipment and other indirect availability paths before certifying holds. Verify each public owning entrypoint with held stock and held WIP. |

## Scope and authority

| Workflow | Public entrypoint and existing authority | QA evidence |
|---|---|---|
| Stock goods receipt (GRN) | `IvGoodsReceiptService.PostAsync/RollbackAsync` → `IvInventoryPostingService`. Existing inventory history, PO received quantities, `IvBalLoc`, valuation facts, item cost state and FIFO layers. | `QaReceiptGrant` and `QaReceiptAllocation`. Include partial receipts, mixed lines, delivery/lot identity and existing non-stock GR exemption. |
| Finished-goods receipt | `ProductionFinishedGoodReceiptService.PostAsync/RollbackAsync` in `.Posting.cs`. Existing WIP pool movements, FG receipt history, production links/facts and inventory valuation. | `QaFgGrant` and `QaFgAllocation`. Match source lot/pool and receipt source line. Include adjustment/FG-staging and corrected rollback guards. |
| Daily Production non-good quantities | `ProductionOutputService.PostAsync/RollbackAsync` in `.Posting.cs` and `.Rollback.cs`. Existing output, WIP consumption and scrap/reject/hold behavior. | `QaNonGoodGrant` and `QaNonGoodAllocation`. Match output source and exact approved disposition quantities. Cover good-only output. |
| Physical warehouse and logical WIP holds | `QaCaseService.ApproveAsync/ReleaseHoldAsync`; physical callers in `IvInventoryPostingService`, `IvStockCountService` and FG rollback; logical checks in `ProductionStockWriter`. Audit downstream entrypoints for Inventory, Sales, Procurement, Subcon and Production. | `QaPhysicalHold/Allocation` and `QaLogicalHold`. Active holds reserve eligible stock/WIP. A hold or release alone leaves physical on-hand, WIP and value unchanged. |
| Historical replay and close | Existing WAC, FIFO and Standard public replay/rollback routes and period guards. The incoming QA claim/restore is called from several replay implementations, including `.WacReplay.cs`, `.FifoReplay.cs`, `.FifoCountReplay.cs` and `.StandardMrReplay.cs`. | Preserve valid historical allocations and hold evidence. Reconcile the original owner and active generation. Unsupported graphs remain blocked atomically. |

### Non-goals and change approval

QA owns authorization, approved quantity, holds and audit. The existing stock and Production writers own quantity movement and financial evidence. Keep cost formulas, FIFO consumption, Standard variances, WAC, cost-layer precision, posting coordinator, ledger identities, replay algorithms, epoch and period close behavior as the baseline.

If a working QA route requires an edit to a costing or stock-posting framework file, pause that route and notify the user **before editing it**. Give the exact file and method, the failing public-path test, why the existing QA hook is insufficient, affected routes/cost methods, and the smallest proposed change. Apply the same review to changes in lock order, ledger identity/fingerprints, replay semantics, or database schema. QA-only work and characterization tests can continue. Subcon feature defaults and Production/WIP Subcon are outside this change. Subcon transfer and Receive-Back QA hold behavior are regression cases.

## Implementation

### 1. Prove policy, source identity, and schema

- Record the trusted company, branch, source revision and transaction-level applicability rule for each workflow. Company QA activation makes the certified rules available automatically. A matching source requires approval, while a source outside the rules follows its existing stock path. The presence or absence of a QA case must never decide whether a source requires inspection. Carry the same decision through save, post and retry. Recheck authoritative data at post.
- In `QaPolicyService.cs`, `IQaPolicyService.cs`, `QaDtos.cs`, `ErpWeb.UI/Quality/QaSettings.razor(.cs)` and the source QA screens, expose one company-level action when the workflows are certified. Reuse the published QA policy/version and explicitly map its workflow flags. Use server-derived source applicability and status messages. Confirm how to distinguish released rules, explicit opt-outs and legacy policies before changing defaults.
- Use `QaSourceResolver.cs`, `QaFoundation.cs`, `QaFoundationConfiguration.cs`, `QaSchemaReadiness.cs` and `scripts/create-qa-*.sql` to verify each binding, required table/index, and installation state. Confirm the authoritative receipt delivery key on both sides before using `DeliveryInstanceId` or approving a QA schema delta. A printable delivery reference alone is insufficient. Confirm source revision, item, lot, UOM and disposition identity for FG and non-good output as well.
- Start with the existing schema. QA grants/allocations use `decimal(18,4)`, row versions and filtered unique active-allocation indexes. Examples include `(GrantId, BatchDetailId)` for GRN, `(GrantId, SourceId)` for FG, and `(GrantId, ProductionOutputId)` for non-good. A filtered index prevents duplicate active allocations for that key, while locks and fresh totals prevent two different documents from using the same available allowance. If source identity or policy cannot be represented correctly, document a QA-owned schema proposal and obtain approval before DDL or backfill.

### 2. Implement approval and claims in QA services

- In `QaCaseService.ApproveAsync`, after revalidation and under the existing branch stock lock for applicable cases, issue the matching grant through the existing helper where its contract fits. Inspect its source and quantity fields before reuse. Save the grant, approval, case state and audit together. Preserve permissions, reviewer separation and row-version checks. Duplicate approval must create at most one grant per valid case line. Record-only or unlinked cases provide no posting entitlement.
- In `QaReceiptAuthorizationService.ClaimGoodsReceiptAsync`, `QaFgAuthorizationService.ClaimFinishedGoodAsync` and `QaNonGoodAuthorizationService.ClaimDailyProductionAsync`, validate required lines and claim the approved quantity for the current source. Verify company/branch, approved case and live grant status, stable source and revision, item, lot, UOM, and disposition as applicable. Use the source transaction's authoritative quantity and existing conversion. Never authorize the same PO line's other delivery or substitute a display quantity.
- Reuse the caller's context and transaction. Under the branch lock, lock grant rows in a consistent order and re-read status and active allocations. Allocate a bounded quantity deterministically. Use an all-lines validation/claim design so a shortage cannot leave an accepted subset. Include pending tracked allocations in same-root calculations. Avoid independent commits and added stock writes. Preserve the distinction between a sealed retry and a conflicting changed request.
- Keep `QaLogicalHoldAuthorizationService.cs` and `QaPhysicalHoldAuthorizationService.cs` as the hold authorities. Validate reservation coverage and data readiness against every affected writer, including shipment, transfer/count, stock issue, scrap, return, FG rollback, WIP issue/return/transfer and Subcon receipt reversal. An uncovered route requires a failing test and review before hold activation on that route.

### 3. Rollback and replay

- In the existing restore hooks, reverse only active QA allocations belonging to the original source and applicable posting cycle. If a restore signature has only a document key, verify that it selects the correct cycle before trusting it on replay or repost. The existing filtered indexes allow a new active allocation after reversal. Keep the old row and audit. Reopen an eligible closed case according to the existing workflow and recompute remaining grant quantity. Preserve required restoration when current rules are disabled.
- Commit QA restore with the existing stock/WIP and valuation reversal. A downstream dependency, active hold, missing or malformed lineage, sealed period, or replay refusal must preserve the pre-attempt state. During supported replay, leave unaffected documents' QA allocations intact. A replacement valuation generation must never free or duplicate another document's approval.
- QA schema states require separate tests. Preserve the existing supported no-QA path for genuinely uninstalled databases. A required QA route with partial/unknown schema or failed readiness must fail closed. Historical obligations must remain enforceable. Keep the existing backdated-replay flag and allowed graphs under their current release rules.

## Transaction evidence required for each released entrypoint

| Control | Baseline and verification |
|---|---|
| P1 — transaction | GRN and FG already enter stock transactions and invoke QA hooks inside the posting path. Daily Production has forward and restore calls. Trace through the final commit for each actual branch, including replay. Verify one commit for QA, document and value. |
| P2 — application lock | Verify SQL Server's transaction-owned branch stock lock on each route. Confirm its order against QA approval/release, PO, Work Order, and balance locks. Preserve the current ordering and escalate any required framework change. |
| P3 — database concurrency | GRN has a dormant `LockGrantAsync` using `UPDLOCK, HOLDLOCK`. Verify fresh reads for every applicable grant/hold, deterministic key order, row-version and active-index enforcement, without assuming that SQL behavior from SQLite. |
| P4 — idempotency | Test document status and the existing stock request/reversal identities. On successful retry, assert one logical posting and one active QA consumption. On rollback/repost, assert new-cycle identity and retained reversal history. |
| P5 — fingerprints | Keep existing stock fingerprints intact. Confirm current QA source/material evidence is revalidated in the transaction and stale changes are refused. Prove replay plans with changed QA evidence fail safely. Escalate any gap that requires changing the shared fingerprint or replay contract. |

Record verified method, transaction/lock order, provider, scenario and result per route. Source inspection located the hooks. Runtime behavior for the proposed changes is unverified.

## Unit and integration test specification

### Focused tests

Extend `ErpWeb.Tests/Quality/QaIncomingGrantTests.cs`, `QaFgGrantTests.cs`, `QaNonGoodGrantTests.cs`, `QaLogicalHoldTests.cs`, `QaPhysicalHoldTests.cs`, `QaFoundationTests.cs`, `QaSchemaReadinessTests.cs` and `QaPhase5SafetyTests.cs`. Specify the observable assertions below. Use xUnit theories for decision/quantity cases. Use the existing SQLite relational fixtures for FK, persistence, rollback and fresh-context assertions.

| New test or theory | Required result |
|---|---|
| `Company_enabled_requires_approval_only_for_matching_sources` | Off, on with matching rule, on outside rule, missing-policy/default, explicit opt-out, and uninstalled/partial schema. No per-document setup switch. A missing case on a matching source refuses post. |
| `Approve_emits_one_grant_for_authoritative_source_only` | Approved exact source emits one appropriate grant and audit in one commit. Duplicate, stale row version, unlinked source, invalid inspection disposition and inspector self-approval fail or replay according to current rules. Approval has zero physical/value effect. |
| `Grant_claim_rejects_wrong_delivery_lot_revision_uom_or_scope` | Cover different delivery on same PO line, wrong PO release/line, supplier, company/branch, lot, source revision and UOM. Exercise equivalent UOM only where existing conversion supports it. No active allocation or document change on failure. |
| `Partial_claim_and_rollback_preserve_exact_approved_quantity` | Approved 10, post 6, post 4, reject any extra, roll back 6, then post 6 again. Active totals are 6, 10, 10, 4, 10. Include a fractional boundary and a mixed-line shortfall. Keep the reversed record. |
| `Hold_reservation_blocks_only_ineligible_outflow` | On-hand or WIP 100 with 20 reserved, outflow 80 succeeds and 81 fails on independent fixtures. Hold placement/release changes availability only. Include same-pile aggregated lines, QCHOLD, and blocked release/close with outstanding obligations. |
| `Restore_is_cycle_scoped_and_independent_of_current_policy` | Rollback after policy off restores precisely one source/cycle. Another source, an already reversed row, and a repost cycle retain correct state. Verify audit, case reopening and the seeded historical-allocation cases. |

Preserve frozen-path tests for unreleased workflows. Replace frozen expectations for a released workflow only after adding its positive authorization tests and no-approval refusal tests.

### Costing parity and end-to-end tests

Add public-entrypoint QA lifecycle coverage in the existing `IvGoodsReceiptServiceTests`, `FinishedGoodReceiptTests` and applicable Production output tests. Keep the QA-only service tests above. Pair identical stock scenarios with QA bypassed by policy and with QA required plus valid approval. Compare normalized facts by source/lineage, excluding provider-generated IDs and timestamps. Use decimal assertions at the existing writer's rounding boundaries.

| Scenario | Evidence and assertions |
|---|---|
| WAC receipt | Seed 10 units at total value 100, receive 6 at 12 each, with no later consumption. Expect 16 units and value 172, or 10.75 per unit. Rollback restores 10/100. Repost returns 16/172. PO received quantity and QA allocation change exactly once per cycle. |
| FIFO receipt and downstream issue | Use multiple distinguishable cost layers, partial issue and final depletion. Verify layer order, consumed quantities, remaining value and residual handling match the baseline. Rollback of a consumed receipt follows the existing refusal or supported replay route. Compare original/reversal lineage and downstream COGS. |
| Standard receipt and variance | Use the authoritative effective-dated standard and a distinct purchase price. Verify received value, variance and any downstream PPV/COGS equal the baseline. Repeat rollback/repost and closed-period refusal. |
| FG / Daily Production | Use partial FG receipts, multiple pools/lots, good-only output and split reject/rework/hold quantities where supported. Verify existing WIP inputs/consumption, FG quantity/value, residuals, and any existing scrap/variance output. Downstream sale or WIP use must preserve existing reversal blockers. Include missing valuation service and failure after QA restore. |
| Holds and downstream owners | Exercise ordinary and historical stock issue, transfer, count/adjustment, scrap/vendor return, Production WIP outflow, Sales DO/direct invoice and linked-invoice COGS, Subcon Send-Out/Receive-Back and rollback. Check each affected source/destination slice, reservation, stock and cost fact. Cover purchase settlement / PPV and month-end reconciliation for QA-authorized receipts. |
| Atomic refusals and replays | Inject failures after claim, after stock or value write, and before seal/commit. For stock and QA, re-read with a fresh context and assert the same pre-attempt balances, document/PO/WIP state, allocations, active layers and sealed facts. Test closed period, future POST, stale evidence, supported and unsupported historical paths, and retry after lost response. |

### SQL Server tests and execution

Extend `ErpWeb.Tests/Quality/QaSqlServerConcurrencyTests.cs` and `ErpWeb.Tests/Inventory/Transaction/IvInventoryPostingSqlServerConcurrencyTests.cs` using the existing scratch harness. Use independent connections for two posts against the same approval remainder, duplicate source post, approve/release versus post, post versus rollback, and close versus post. Assert the committed winner set and full financial/QA invariants. Verify lock-order timeouts, failure rollback, safe retry and pooled session-marker cleanup. Test actual schema scripts and active indexes on the scratch provider.

Run from the pinned implementation worktree, capturing TRX and pass/fail/skip counts:

```powershell
dotnet build ErpWeb.slnx
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj --filter "FullyQualifiedName~ErpWeb.Tests.Quality&FullyQualifiedName!~SqlServer" --logger "trx;LogFileName=qa-focused.trx"
./scripts/testing/run-costing-regression.ps1
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj --logger "trx;LogFileName=full-regression.trx"
```

Run the QA and Inventory SQL Server fixtures against a disposable test DB using `ConnectionStrings__SqlServerTestConnection` and `ERPWEB_REQUIRE_SQLSERVER_TESTS=1`. Run the existing costing runner with `-IncludeSqlServer` and its approved scratch configuration. Confirm selection with `dotnet test ... --list-tests` when introducing a suite or filter. Record the branch SHA, provider, actual executed counts and exit codes. Skips or historical results cannot satisfy a required scenario. Record whether each certified route passed same-day, replay, and closed-period coverage.

## Delivery order and acceptance

1. Baseline current QA and costing suites. Freeze the supported public route matrix, trusted source binding, inspection rules and rollback boundaries.
2. Implement GRN first. Add red tests for grant creation, identity, claim, atomic commit, costing parity, and rollback/repost. Complete focused and SQL Server evidence.
3. Repeat for FG, non-good and holds. Trace Sales, Procurement, Inventory replay and Subcon consumers before releasing any affected rule. Send an approval request for any required framework or schema adjustment before its implementation.
4. Enable one company-facing QA action for certified workflows. Default it on for eligible new companies after release sign-off. Existing companies keep their published policy until an approved rollout. If a rule is withdrawn, stop new claims while maintaining historical restore and outstanding hold protection.
5. Run the current costing runner, full regression and staging close/reopen and reconciliation. Record a rollback drill and get release approval before changing live defaults.

- [ ] One company activation and automatic inspection rule selection are proven through public post/rollback paths.
- [ ] Approval, grant/hold and active allocation match source, scope and quantity. Duplicate and concurrent attempts preserve the same committed result.
- [ ] All paired costing checks pass for WAC, FIFO and Standard wherever supported. QA approval/holds alone produce zero value movements.
- [ ] QA and the original stock/WIP/cost root commit or reverse together, including legacy obligations and supported replay. Refused attempts leave both unchanged.
- [ ] Actual SQL Server concurrency, period close/reopen, focused costing and full regression evidence is recorded. Every unresolved high-impact defect blocks activation of its route.
- [ ] Any necessary costing framework change was explicitly disclosed and approved before editing.

### Blockers

Verify the durable receipt-to-inspection binding and confirm the source rules for company-wide activation. Certify hold enforcement through public shipment and other downstream paths. Demonstrate successful QA forward posting, rollback/repost, costing parity and SQL Server concurrency at the implementation revision. No implementation or tests were executed for this planning deliverable.

NOT YET APPROVED

