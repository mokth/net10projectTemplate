# Gate 3: SO/PO server validation implementation

Implemented against current local `main` at `0a2817fa17a7eb99dbc8a3caf3119584c77d9120`, following the owner's next-stage instruction. Browser testing remains deferred. This is an implementation checkpoint, not production rollout or complete SQL acceptance.

## Delivered

- Required dispatcher constructor dependencies in `SaSoService`, `SaQtService` and `PoOrderService`; production concrete/interface shared registrations remain unchanged. Existing test fixtures explicitly choose a known-empty dispatcher. Missing production DI cannot silently bypass validation.
- Policy is pinned before owner context/transaction creation in SO create/edit/revise, quotation conversion, and PO create/sourcing/edit/revise. The quotation parent passes its pin into the existing importer; that importer still owns no transaction and never resolves configuration beneath the quotation lock.
- Validation runs once after the existing locked/canonical checks and before numbering, detail replacement, revision superseding, permanent attachment stamping or source-link commit. Existing pricing, tax, frozen quotation money, quantities, PR/CJ checks, sourcing callbacks and transaction ownership are preserved.
- Canonical SO `ProjId`/`Ref1` and PO `SiRemark` are captured through the existing trim/truncation helpers. Those same captured values are persisted, including when a caller's mutable request changes while validation is running. Read-only line projections copy existing prepared/frozen values and perform no new financial or quantity calculation.
- The host issues opaque, weakly held, one-use snapshots. Forged, cloned, reused and mismatched-scope pins are rejected. Validation itself makes no second metadata/database read. Each subsequent operation pins fresh authority.
- `AdCompanyRuleBinding` supports company/branch scope, behavior version, document kind, enablement, mandatory classification, priority and rowversion. Updates/reset commit binding, audit and company-version change atomically through the existing administration path. The management page now exposes typed rule controls.
- The sample package supplies three declared CPU-only pilots: SO project required, SO reference required, and PO supplier remark required. There are no company-specific hardcoded activations. No package, company or rule binding was enabled.
- Trusted manifest descriptors must match compiled implementations in the approved package assembly. Behavior versions govern bindings independently of binary hashes. The release compatibility checker detects same-version descriptor/binary changes and removed rules, requiring an exact-artifact release-owner review record when needed.

## Failure and ownership contract

Every enabled rule fails closed on invalid bindings, missing package/activation/implementation, behavior mismatch, invalid result, exception or CPU overrun. `IsMandatory=false` never permits a validator fault to become success. Explicit authorized disabling/reset of a binding is a separate audited policy change.

The CPU contract is synchronous and cooperative. Cancellation and elapsed-time checks reject overruns after the validator returns. It cannot forcibly preempt arbitrary non-cooperative code in-process; packages remain reviewed first-party code, not a sandbox.

New extension rejection paths roll back with a non-cancelled cleanup token. PO new/sourced rejection deliberately invokes the existing temporary-draft discard routine after rollback; it only owns temporary rows/files for that user. Edit/revise rejection adds no draft deletion. Permanent attachment stamping/moves remain after successful validation. Existing attachment methods are unchanged.

Rejected operations emit structured logs with company, branch, operation, correlation ID, policy versions and rule identities. Quotation rejection returns an explanatory error and leaves the accepted quotation unchanged. These are validation logs, not a claim that rejected document writes leave committed business/audit rows inside a rolled-back transaction.

## Standard installation and metadata visibility

A zero-rule installation verifies authoritative absence of the rule-binding table before returning an empty pin. No extension table is required in that case. If the table exists, stored enabled rules cannot be silently ignored because a package is missing. A release declaring server rules requires its rule metadata even before bindings are enabled.

SQL Server must allow the application to see the rule table, or prove its absence with database/dbo-schema VIEW DEFINITION permission. Insufficient visibility fails closed. No SQL grants or schema changes were applied automatically. Startup itself performs no extension metadata query.

## Verification

| Check | Result |
|---|---|
| Focused extension/commercial/regression checks | 319 passed, 0 failed; 1 opt-in SQL metadata proof skipped |
| Standard/sample publish | PASS: customer code/assets excluded from standard; unsafe fixture excluded; shared assemblies identical |
| Published startup | 5 checks passed, including trusted rule-descriptor manifest acceptance and fail-closed integrity errors |
| Release compatibility tool | PASS: identical release accepted; changed binary at unchanged behavior version rejected without owner review |
| Protected source/method audit | PASS: only approved commercial seams changed; original transaction/number/save/commit counts preserved |
| SQL activation / schema rollout | NOT APPLIED; complete Gate 3 SQL acceptance outstanding |

Final counts and fingerprints are recorded in `evidence/gate3-summary.json`; test output is `evidence/gate3-tests/focused.trx`. The source boundary check is `verify-gate3-source.py` / `evidence/gate3-source-boundary.json`.

The executable tests cover actual SO/PO service rejection before numbering; update/revision preservation; parent-pinned quotation conversion and frozen values; sourced-PO callback order; user-owned temporary attachment cleanup; an actual host dispatcher driving an SO save; one-use pin integrity; rule binding concurrency/rollback; activation/version failures; and validator faults/overruns. Relational fixtures use SQLite and explicit test numbering where stated.

Costing, stock/WIP, posting/rollback, period/future-date and numbering service implementations are unchanged. Existing PR/CJ/attachment method bodies are unchanged. Owner begin/number/save/commit call counts remain unchanged in the commercial services. The source check permits only the documented commercial hook/header seams and constructor fixture changes.

**SQL acceptance remains outstanding.** The existing optional local SQL metadata proof is skipped without its explicit connection. Gate 0 numbering/attachment proofs are historical evidence, not a new end-to-end Gate 3 SO/PO/quote/sourcing SQL result. Actual SQL rule-table idempotence, commercial rejection/rollback with real numbering, PR consumption, permanent/temporary physical files and concurrency must be verified before customer activation. The full regression suite and browser/IIS acceptance are not claimed.

**Known pre-existing CJ concern:** `ApplyCjConsumption` still contains an empty nonzero-delta block. This is documented, unchanged and unverified; CJ-linked PO acceptance is not certified by this work. Repairing that quantity behavior requires a separate reviewed scope.

No ERPWeb schema was applied, administrator grants added, customer rule activated, commit/push made or deployment performed. See [GATE3_RUNBOOK.md](GATE3_RUNBOOK.md).
