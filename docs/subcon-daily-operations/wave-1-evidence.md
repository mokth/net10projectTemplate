# Subcontracting Daily Operations Rev 2 — Wave 1 checkpoint

Date: 2026-12-29 (Malaysia)
Branch: `feat/subcon-daily-operations-rev2`; base `83e478fbff7fc2e870cdd4cfb06998124e3f7d02`.

**Status: WAVE 1 APPROVED FOR LOCAL MAIN INTEGRATION under the user-revised scope: 343/343 focused non-SQL and 61/61 real SQL passed, full solution build passed; migration testing waived. This is not customer deployment approval or Wave 2 completion.**

## Changes in scope

- Gate 1: additive nullable cancellation audit fields, EF mapping, preview-default v5 migration, SELECT-only preflight, CANCEL menu capabilities without auto-grants.
- Gate 2: branch-qualified supplier resolution, supplier/bin validation, stable persisted dispatch-line references, branch-serialized draft operations, job protections, snapshot-only exact receipt math and drift checks, policy locking and receipt rollback Sales/DR reservation validation.
- Gate 3: reversed draft cancel with reason, rowversion and revision checks, sealed link/ledger checks, job/dispatch atomic cancellation, retained posting history, immutable repost validation.
- No source changes to the existing shared inventory posting, quantity/balance, costing/FIFO/WAC/standard, replay, UOM, QA, reservation reader or production framework. Only Subcon callers/adapters were modified.

## Decisions and boundaries

- Policy disable intentionally uses `XLOCK, HOLDLOCK` instead of `UPDLOCK, HOLDLOCK` on the published policy row before checking custody. The update lock alone is compatible with a shared lock held by a concurrent custody creator. Verify the stronger lock and RCSI behavior on real SQL Server.
- Draft quantities are reserved and validated on Save. At Post the branch-serialized calculation uses actual remaining posted custody; in legacy over-reserved drafts the first valid post wins and any subsequent over-return fails. Existing SQL concurrency assertions must not be weakened.
- The reservation check protects Sales/DR quantities and does not replace QA or negative-stock validation in the existing posting framework. The first build's reservation check masked the QA error, so it was corrected.
- No UI confirmation, preview, Cancel & Copy, workbench/read-model, inquiry/export or user-facing workflow changes in this wave. These belong to later approved waves; no new production, WIP, lot, BOM conversion or fee-capitalization activation.

## Evidence so far

- Gate 0 baseline full solution: 0 errors; 3,569 existing warnings; non-SQL Subcon tests 175/175.
- First implementation test run: 180 passed, 4 failed (QA-hold message masked), no skips. See `test-results/subcon-rev2-wave1.trx`.
- Corrected reservation guard test run: 184 passed, 0 failed, 0 skipped. See `test-results/subcon-rev2-wave1-rerun.trx`.
- Final test-project build: PASS, 0 errors (468 warnings).
- Latest full solution build after isolating S03/S16: PASS, 0 errors (222 warnings in incremental build).
- Final focused non-SQL run: 184 passed, 1 failed, 0 skipped (185 total). S16 failed at reversing the first partial receipt after a later partial receipt, with the existing WAC engine message `Backdated WAC replay cannot yet cross a subcontractor custody transfer.` See `test-results/subcon-rev2-wave1-final.trx`. The new Sales reservation case passed.
- Latest isolated final run: **185 passed, 1 failed, 0 skipped (186 total)**; S03 changed-UOM success and Sales reservation cases PASSED. The only failure was S16 `reverseMidChain: True`. All post-rejection balance/value, StockPosting, StockValuationFact, SubconPostingLink, receipt status and custody returned-base assertions passed before the expected-success assertion failed on the existing WAC guard. See `test-results/subcon-rev2-wave1-final-isolated.trx`.

## S16 protected framework blocker

The S03 fixture sends 7 BOX = 70 EA, changes the UOM master to 8 EA/BOX, receives 4 BOX = 40 EA and then 3 BOX = 30 EA using the original dispatch evidence, restoring company stock 100 EA and custody 0 EA. Rolling back the first 40 EA after the later 30 EA is posted fails before the exact repost can be exercised. The existing guard in `ErpWeb.Core/Inventory/IvInventoryPostingService.WacReplay.cs:1741` rejects crossing Subcon-owned TR batches except its explicitly proven neutral-dispatch shape. The existing Inventory engine must not be bypassed or changed as part of this plan. Leave S16 red and obtain a separately approved costing-framework assessment or a revised business scope/plan; until then, reverse latest receipt first only where the existing engine permits it.

## Required next gate evidence

1. Verify an explicitly disposable SQL Server test database (never the customer/DefaultConnection database). The session's `.\SQLEXPRESS` connection previously timed out; no schema/data changes were attempted.
2. Execute read-only preflight; validate v5 preview, apply on disposable catalog, re-run twice, check incompatible schema and transactional failure/rollback against synthetic history.
3. Run `ERPWEB_REQUIRE_SQLSERVER_TESTS=1` with `Category=Subcon&Category=SqlServer`; inspect idempotency, concurrency, SQL lock order and zero partial mutations. SQL cases added but not run: policy disable versus dispatch post / receipt rollback. Existing SQL suite remains mandatory.
4. Complete explicit scenario-by-scenario S01–S11 and S16 coverage (including job legacy cancellation, job edit/post race, DR reservation, supplier-code length/collision edges, drift exceptions, and crash checkpoints); do not infer acceptance merely from the focused suite's aggregate count.
5. Review build/test output and diff, then explicitly approve Wave 1 before merging or beginning Wave 2.

## 2026-12-29 continued Wave 1 regression work

- SQL test connection remains unavailable: no `ConnectionStrings__SqlServerTestConnection`; SQL service control is inaccessible in this session. Installed LocalDB versions are visible, but instance registry access fails. Docker daemon pipe is absent. No existing database, customer catalog, LocalDB instance, or SQL container was modified.
- New coverage added: supplier code lengths 10/11/20/21 including implicit-bin collision; processing-job ownership/post/rollback/audited cancellation; planning-only assembly posting denied; newest-first receipt reversal/cancel; both Sales and active DR reservations block receipt reversal until sufficient unreserved stock exists.
- The first targeted run returned 5 passed, 4 failed (9 total). Both reservation scenarios, planning-only assembly denial, newest-first reversal and 21-character rejection passed. Three mapped/implicit supplier cases were invalid test checks using the old hard-coded SUP01 balance helper, corrected to inspect the actual posted custody location. Processing-job posting found a genuine missing FK: `SaveJobDraftAsync` wrote `PrimaryDispatchDocNo` without assigning `dispatch.Job`, so `JobId` was null. Fixed by assigning the tracked navigation before saving (EF persists the generated key). No shared framework changes. The read-only preflight now checks reverse ownership and duplicate primary-document references; existing inconsistent historical records are not auto-repaired.
- Added SQL-only job-edit versus send-out-post race test; acceptance must show one winner, aligned job/dispatch material quantity, appropriate status, and matching physical/custody movements. Not executed in this environment.
- S16 remains intentionally red unless the protected WAC replay restriction is separately resolved or the plan is revised. The passing newest-first scenario is a proven alternative for the tested WAC same-day two-receipt case only, not a general guarantee or replacement for S16.
- Rebuild after the job link fix: PASS, 0 errors (454 warnings). Full focused non-SQL rerun: **193 passed, 1 failed, 0 skipped (194 total)**. All nine follow-up test cases passed, including persisted bidirectional job ownership and historical cancellation, both Sales and DR reservations, all four supplier-code boundary cases, and newest-first correction. The only red case remains S16 (mid-chain WAC replay); its no-mutation assertions continue to pass. See `test-results/subcon-rev2-wave1-followup-final.trx`. No SQL-specific acceptance executed.

## 2026-12-29 additional safeguards and SQL operator handoff

- Current worktree verified; SQL test environment remains absent and LocalDB instance registry inaccessible. No real SQL Server tests or scripts were executed; no customer DB contacted.
- Added six SQLite integration cases: inactive supplier returns existing custody but cannot open a new send-out; two historical receipt drift cases (mismatched allocation and same-but-wrong ratio) rejected at save and post; receipt post/rollback crash injection unwinds balances, cost, history, links and allocation, then retries idempotently with the same RequestId; same-menu ACCESS/CANCEL, nonblank 1–250-character reason, expected revision and audit-state safeguards.
- Test project build: PASS, 0 errors (222 warnings). Targeted cases: **6/6 passed**. Full focused non-SQL suite: **199 passed, 1 failed, 0 skipped (200 total)**. The only failure remains original S16 `reverseMidChain: True` with the protected WAC replay message; its preceding no-mutation assertions still pass. Evidence: `test-results/subcon-rev2-wave1-final-safeguards-targeted.trx` and `test-results/subcon-rev2-wave1-final-safeguards.trx`.
- Added `sql-acceptance-runbook.md` (disposable migration and concurrency catalogs, preview/apply/negative evidence, mandatory real-SQL test invocation), and `wave-1-scenario-matrix.md` (mapped tests and outstanding explicit coverage). Instructions are unexecuted on SQL Server. No scope revision or bypass of S16 has been made.
- This continuation adds tests and local handoff documentation only; no new application or protected shared-framework source edits, no database migration or commit. Gate acceptance remains blocked by SQL Server and S16 decision.

## 2026-12-29 approved S16 latest-first correction

- The user explicitly approved the recommended scope revision; see `s16-approved-scope-revision.md`. This supersedes the original S16 success expectation and earlier notes describing the scope decision as pending. Earlier failed TRX and original limitation are retained.
- Subcon receipt-rollback failure handling preserves the original WAC replay refusal and adds latest-first/supervisor guidance only for that exact existing error. No new restriction, shared-engine change, automatic reversal or bypass.
- Full solution build PASS: 0 errors, 468 warnings (including package-vulnerability feed unavailability). Targeted S03/S16 and latest-first cancellation tests PASS: 3/3, no skipped; `test-results/subcon-rev2-s16-revised-targeted.trx`.
- Revised S16 verifies safe refusal of earlier rollback, unchanged posting/fact/link counts and both receipt statuses; then reverse 30 EA, reverse 40 EA, repost exact 40 EA and 30 EA. Company/custody quantities and carrying value remain conserved at every step, final returned quantity 70 EA, despite the BOX master changing from 10 to 8 EA.
- Full focused regression PASS: **200 passed, 0 failed, 0 skipped (200 total)**. Evidence: `test-results/subcon-rev2-wave1-revised-s16.trx`. No real SQL Server migration or concurrency proof; remaining explicit scenario gaps in the matrix must be addressed before acceptance. Wave 2 remains on hold.

## 2026-12-29 revised acceptance and local-main integration decision

- User waived migration testing, while requiring real SQL Server concurrency and outstanding scenario tests to pass and be approved before committing the Subcon changes to local main.
- The v5 schema/deployment scripts remain part of the change; no migration is run in this gate. Existing database schema may still require the additive v5 deployment before use.
- Local main remains at 83e478f with many unrelated uncommitted Production, Procurement, UI and settings changes. Do not stage, discard, stash, or commit those changes. No commit/merge is made pending the revised acceptance gate.
- Direct read-only connectivity probe of the dedicated ERPWEB_Subcon_Test_Concurrency catalog on local SQLEXPRESS failed (instance not accessible / login timeout). No test or customer database changes.

- Outstanding scenario test build PASS: 0 errors, 222 warnings. Added fractional split/residual and exact repost integration, future-dated send-out and receive-back drafts/post refusal, foreign-branch-only supplier refusal, legacy missing reverse ownership refusal, and unsupported backdated multi-line send-out refusal with unchanged stock/cost/history. Targeted: 7 passed, 0 failed, 0 skipped. Full focused non-SQL: **206 passed, 0 failed, 0 skipped**. TRX: test-results/subcon-rev2-outstanding-targeted.trx and test-results/subcon-rev2-outstanding-full.trx.
- SQL-only coverage extended to three failure checkpoints (stock update, history, Subcon link/completion), zero-mutation and same-request retry checks, and a combined fractional historical-UOM/latest-first correction with real SQL decimal and rowversion evidence. Not yet executable; disposable SQL Server access remains required.
- Final expanded SQL test assembly build PASS: 0 errors, 222 warnings. Mandatory configuration guard exercised using one SQL concurrency test with ERPWEB_REQUIRE_SQLSERVER_TESTS=1 and no scratch connection: **failed as required**, diagnostic "SqlServerTestConnection is unavailable or not a scratch test DB." This is an environment blocker, not execution of the concurrency scenario. Evidence: test-results/subcon-rev2-sqlserver-config-gate.trx. Real concurrency suite remains unexecuted; no commit or merge.

## SQL setup diagnostic follow-up

- The operator reported the strict SQL guard before the MI-versus-send-out race (no race executed). Improved the test fixture's prerequisite diagnostic to distinguish absent environment setting, malformed/non-test catalog, actual database-name mismatch and SQL error/state with actionable advice. Read-only SELECT DB_NAME() runs before EnsureCreatedAsync; no credentials are logged, no concurrency assertion is weakened.
- Build PASS: 0 errors, 222 warnings. Deliberate absent-configuration probe FAIL as required with precise message "ConnectionStrings__SqlServerTestConnection is not configured in the test process." Evidence: test-results/subcon-rev2-sqlserver-diagnostic-gate.trx. This is not concurrency evidence. Main integration remains blocked.

## Host launcher handoff

- User confirmed local MSSQL$SQLEXPRESS running. Instance registry shows SQLEXPRESS and TCP port 1433; agent SQL-auth probes for named instance, default instance and loopback TCP could not connect. Direct shared memory and SQL named pipe both returned Windows error 5 (Access Denied). No database authentication or mutation occurred.
- Added Run-SubconSqlConcurrency.cmd and Run-SubconSqlConcurrency.ps1 for a host-side credential prompt, exact scratch catalog verification/creation if absent, current test build, strict SQL run and timestamped TRX. No migration test or credential file. PowerShell syntax verified; actual host execution remains unverified. No SQL acceptance and no commit yet.

## First real SQL Server acceptance result (host execution)

- Verified saved TRX test-results/subcon-rev2-sqlserver-acceptance-20261229-100912.trx: **55 passed, 1 failed, 0 skipped (56 total)**. All tested concurrency, policy-race, job-race, failure-checkpoint and pooled-context cases passed. The failing case is Fractional_historical_uom_latest_first_correction_preserves_sql_decimal_and_rowversion.
- Initial dispatch, both fractional receipts (0.3333 and 0.6667 base units), full return and safe earlier-receipt rollback refusal passed. Failure occurred specifically at the state assertion after successfully rolling back the latest 0.6667 receipt (test line 234 calling line 212): expected company stock 99.3333, actual SQL stock 99.3300.
- Current source trace: RollBackInventoryTRCoreAsync calls shared IvStockPostingRepository.DecreaseBalLocQtyAsync / IncreaseBalLocQtyAsync (IvInventoryPostingService.cs around lines 4327-4331). SQL Server implementation interpolates bare decimal qty into ExecuteSqlInterpolatedAsync (IvStockPostingRepository.cs around lines 682-690, 729-736). The observed .0033 discrepancy is consistent with parameter scale 2, changing 0.6667 to 0.67; the balance and batch detail EF configuration and IvQty.Scale specify four decimal places.
- These two shared repository methods also serve inventory MI post/rollback and ADJ post/rollback. Any fix requires specific authorization because this is a protected shared quantity persistence path. Do not round Subcon quantities to two decimals, bypass the engine, relax assertions, edit customer data or commit on this evidence.
- Confirmed the root cause without touching a database: temporary SQL Server model-only diagnostic built/passed (1/1). EF relational mapping of a raw decimal parameter created for 0.6667m has Scale=2, whereas IvBalLoc.StdQty model scale is 4. TRX: test-results/subcon-rev2-sql-parameter-scale-diagnostic.trx. Temporary diagnostic source removed; original failed SQL acceptance TRX and source test remain intact.
- Recommended minimal separately approved repair: declare explicit SqlParameter(SqlDbType.Decimal) Precision=18, Scale=4 for the quantity argument in the two shared increase/decrease methods, preserving all existing atomic conditional UPDATEs, stock checks, transaction scope and costing calculations. Re-test fractional MI, ADJ and TR posting/rollback on real SQL Server, then repeat all Subcon SQL and non-SQL cases. No protected framework change has been made.

## User-approved shared persistence fix

- User explicitly approved the narrow repair of SQL quantity parameter precision in IvStockPostingRepository.DecreaseBalLocQtyAsync and IncreaseBalLocQtyAsync. The shared repository source diff changes only the two quantity parameter bindings, explicitly DECIMAL(18,4); the decrement's existing conditional predicate references the same named parameter. No changes to calculation, costing, existing conditional stock guard, locking, transaction control or DB schema.
- Added SQL Server tests for fractional MI, ADJ out, ADJ in, TR New -> Post -> Rollback -> Repost -> Rollback, verifying persisted balance, batch status, state quantity and carrying value each time. Added direct repository probe that rejects a 0.0001 excess, then decrements/increments exactly in a rolled-back test transaction. Original failed fractional Subcon test remains unmodified.
- The SQL test fixture now selects an unused company code before seeding, because prior scratch catalog runs retain inventory/ledger evidence. It does not delete or reuse an existing company's evidence. The fixture's tests run serially in the dedicated catalog.
- Test project build PASS: 0 errors, 230 warnings. **Full focused non-SQL regression PASS: 343 passed, 0 failed, 0 skipped (includes 206 Subcon and 137 related inventory transaction tests).** TRX: test-results/subcon-rev2-approved-precision-nonsql.trx. Real SQL Server host launcher must be rerun for the expanded 61-case SQL acceptance suite; prior 55/56 evidence is historical and does not prove fix.

## Final Wave 1 review and acceptance - 2026-12-29 (Malaysia)

- Verified host-generated test-results/subcon-rev2-sqlserver-acceptance-20261229-103139.trx: **61 total, 61 passed, 0 failed, 0 skipped**. Includes actual DB concurrency/idempotency/policy/edit races, all three crash checkpoints, the original historical fractional UOM/latest-first rollback, fractional MI and both ADJ directions and normal TR post/rollback/repost, and exact atomic decrement guard at a 0.0001 excess. Prior 55/56 SQL result retained.
- Verified test-results/subcon-rev2-approved-precision-nonsql.trx: **343 passed, 0 failed, 0 skipped**, including 206 Subcon and 137 related inventory cases. Final full solution build passed with 0 errors, 31 warnings.
- Reviewed current diff: tenant/branch checks, historical sealed document ownership, exact entered/base math, rowversion/revision and ACCESS/CANCEL audit, branch/policy locking, atomic posting/rollback, reservations/QA/date/period delegation, and the approved SQL DECIMAL(18,4) binding. All shared production behavior outside Subcon is unchanged except the authorized two SQL parameter bindings in IvStockPostingRepository. No schema change for that precision fix.
- Approved Wave 1 local-main integration under revised user acceptance (no migration test; actual SQL concurrency and outstanding scenario tests passed). This is backend/framework acceptance only. v5 additive schema script and read-only preflight remain deployment prerequisites for existing catalogs. No migration was applied, no customer activation or deployment, and Wave 2 user-facing workflow/UI remains unimplemented and not approved for production use. Existing unsupported WAC rollback chains must still fail safely and may require a separate costing assessment.
- Integration preflight: feature and main both based on 83e478f, main index clean, 107 unrelated dirty entries, zero overlapping Subcon paths. Preserve every unrelated staged/unstaged/untracked path; do not stash, reset or force checkout. Review actual commit diff and verify main afterwards.

### Git integration executor limitation

- After approval the feature-only explicit staging attempt failed before any index update with Windows permission denied creating .git/worktrees/subcon-rev2/index.lock. No commit or main modifications occurred. The host-side integration launcher is outside the repository in C:\workspace\subcon-wave1-handoff-20261229 and revalidates the approved file hashes, branches, base, evidence, overlap and main index before feature commit and fast-forward-only merge. No push, stash, reset or forced checkout.
