# Wave 2 UI revision — implementation and acceptance

Baseline: local main `8a22fc9` (Wave 1, previously accepted). Changes are isolated in `feat/subcon-daily-operations-rev2`; do not merge before verification and explicit approval.

## Transaction pages

| Transaction | List | Entry |
|---|---|---|
| Assembly | `/subcon/assembly` | `/subcon/assembly/new`, `/edit/{doc}`, `/view/{doc}` |
| Send for Processing | `/subcon/send-out` | `/subcon/send-out/new`, `/edit/{doc}`, `/view/{doc}` |
| Receive Goods | `/subcon/receive-back` | `/subcon/receive-back/new`, `/edit/{doc}`, `/view/{doc}` |
| Return Materials | `/subcon/return-materials` | `/subcon/return-materials/new`, `/edit/{doc}`, `/view/{doc}` |
| Outstanding Inquiry | `/subcon` | Read-only inquiry plus authorized receive shortcut |

Existing permission menu codes remain authoritative. The sidebar derives Assembly from the authorized Send Out node and Return Materials from the authorized Receive Back node. It does not create new database permissions or grant access. Shared entry components use separate route hosts; legacy links redirect to the correct transaction purpose. Assembly conversion/posting, production WIP, lot and fee features remain blocked per Wave 1. Assembly job-linked drafts must use the existing job save service; existing service guard does not permit direct dispatch deletion.

## Deployment prerequisite

For an existing, already-v5 company database, apply `scripts/create-subcon-v6-receipt-purpose.sql` once under the normal authorized deployment process before running the new binary. Only a nullable receipt purpose column and check constraint are added. Existing purpose is unknown and remains NULL, shown as Legacy (unclassified) in Receive Goods. No customer database has been changed here. Do not apply this script to the concurrency scratch DB; the tests use a new EF-created schema.

## Acceptance

- Build and non-SQL tests must pass on the final code.
- Run `Run-SubconSqlConcurrency.cmd` in host PowerShell. It uses a new disposable `ERPWEB_Subcon_Test_Wave2` catalog and requires real SQL (no skip). Wave 1's catalog and evidence are retained. Apply no customer migration. Confirm the new `Wave2_sql_outstanding_purpose_partial_draft_and_rollback` test is included.
- Verify each list contains only its intended category; a legacy receipt has a visible legacy label and is not duplicated in Return Materials. Check direct links and existing menu access, New/Edit/Save/Close, Post/Rollback, disabled edit after posting, cancellation after reversal, assembly create/edit and draft-only guidance.
- Test supplier lookup, quantity entry and partial receipts, full reservation of receipt capacity, receipt purpose through posting/rollback, due today versus overdue, completed history, reconciliation including orphan physical custody, and the receive shortcut. Compare against SQL inventory balance/receipt/custody records independently. Never treat draft reservations as physical stock movement.
- Browser UAT, full original Gate 4/5 benchmark and remaining advanced clerk workflow polish (batch multi-select, timeline, reconciliation banner, cancel-and-copy, responsive testing) are not certified by unit tests. Do not claim the entire original Wave 2 acceptance is complete until these have been resolved or explicitly rescoped.

## Safety

No shared inventory, production, valuation, replay or quantity engine modification. The only adapter edit is receipt-purpose DTO mapping. The accounting/stock transaction and authorization paths are reused unchanged. No push or main merge without review.

## Verified execution (29 December 2026)

- `dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj --no-restore -m:1 -p:NuGetAudit=false --filter 'Category=Subcon&Category!=SqlServer' --nologo -v:q`
- Final result: **209 passed, 0 failed, 0 skipped**, 1 minute 20 seconds. This test project builds ErpWeb, ErpWeb.UI, Core and Model. Existing package-audit/network and project warnings remain; no compile errors.
- `git diff --check`: clean.
- Direct local SQL instance probe using the supplied development login timed out / instance not found. No SQL Server acceptance is claimed. The earlier unfiltered focused test run included an SQL test that returned early without a configured server and is not SQL proof. The final non-SQL filter explicitly excluded all SQL tests.
- Host SQL run: expected 62 tests (the accepted Wave 1 set of 61 plus the new Wave 2 SQL scenario). Must have zero failures and zero skips and produce TRX evidence. Actual test count must be verified from the run.
- Browser UAT and the full original Wave 2 performance/advanced UI acceptance remain pending; the revised transaction page split is implemented, not a claim of full original gate completion.

## Host SQL Server acceptance — 29 December 2026

The user executed the disposable SQL Server launcher successfully. The local TRX was independently read and verified, not inferred solely from the console transcript.

- Evidence: `docs/subcon-daily-operations/test-results/subcon-wave2-sqlserver-acceptance-20261229-143129.trx`
- SHA-256: `E1D9183595459B9A1E4E2B7EA053170F4033D0E8E6A085A7F706B56F8A705DD6`
- Total 62; executed 62; passed 62; failed 0; not executed 0; errors 0.
- New SQL scenario `Wave2_sql_outstanding_purpose_partial_draft_and_rollback`: Passed.
- Combined separately executed test totals: 209 non-SQL + 62 real SQL = 271 passed, 0 failed, 0 skipped.
- User-reported build success (85.4 seconds). No production database migration was performed. The v6 receipt-purpose script is still required for an existing v5 company database before deployment of the new binary.
- Final source review verified no changes to shared posting, quantity, valuation, costing, replay, inventory or production logic. The Subcon transfer adapter diff is a single receipt-purpose DTO property mapping. Existing access grants are reused by the sidebar aliases. Browser verification and full original Gate 4/5 advanced UX and performance evidence remain outstanding; this is acceptance of the tested revised split, not the full original gate.
- Local main still points to `8a22fc9`. Await explicit integration approval; do not include unrelated local changes or raw test logs with possible sensitive data in a commit.

## Integration approval

The user explicitly approved the revised Wave 2 transaction UI for local Git integration on 29 December 2026. This is approval to integrate the tested revised scope into local main, not to push, deploy, execute the v6 schema script against customer databases, or claim complete browser/advanced UI acceptance.
