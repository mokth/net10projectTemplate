# Gate 6 - implementation and local result (18 December 2026)

Owner authorized Gate 6 coding after deferring Gate 5C. All live SQL, browser, IIS, customer activation, rollout and independent release acceptance remain on hold. Main HEAD 16db112ae47efe305ce2c35a16d787751e35ccad; dirty shared working tree preserved.

## Completed

- Existing /admin/extensions Extension Management now has explicit Run health check, accessible only via same authenticated deployment grant. Read-only, current company/current branch only; no caller-supplied tenant. No separate route/menu, no new grants, no writes or automatic fixes. Existing administration remains unchanged except report invalidation on refresh.
- Health DTO/service and DI registration: fixed metadata table/column zero-row probes (SQL Server/SQLite); stable global/company version snapshots with bounded retries; current identity/scope/grant rechecked before returning; package approval identity/version, effective branch/company activation, stale settings/rules/pages, page/menu synchronization and independent SO/PO field eligibility, installed hashes and behavior versions. No customer settings/field values or raw exceptions. Normal disabled package/branch denial is not a failure. Direct customer package reference to the new health service is rejected by the architecture inspector. Diagnostics are not runtime entitlement or release approval.
- Existing offline release comparator evolved to schema 1/2/3 with digest-pinned SO/PO resources, field type and behavior version checks, same-package catalogue change rejection, monotonic rule/page versions, review-required removal/contract/assembly changes, exact manifest-bound release-owner review and optional create-only result mapping. No automatic migration/signature/package execution.
- Durable [compatibility matrix](GATE6_COMPATIBILITY_MATRIX.md), [IIS SOP](GATE6_IIS_RUNBOOK.md), [support decision tree](GATE6_SUPPORT_DECISION_TREE.md) and local publish proof launcher. See [design](GATE6_DESIGN.md).
- No inventory/costing/quantity/WIP, owner posting/rollback, closed period/future-date, approval/workflow, intercompany, entity/schema or business service source changes by Gate 6. No DDL, deployment, DB/customer configuration or commit/push.

## Verification (local only)

| Check | Observed result |
|---|---|
| Fresh baseline | 0 errors / 0 incremental warnings; 123 passes, 0 failed, 7 SQL-only skips |
| Host build | 0 errors / 227 existing dependency/core warnings |
| Initial full solution build | 0 errors / 157 warnings |
| Initial new health tests | 6 pass, 3 fail due to fixture-only foreign key violation; synthetic old package versions were not seeded. Corrected by registering legitimate historical fixture package rows, not weakening real FK constraints |
| Final full solution build | 0 errors / 156 warnings (gate6-build-final.log) |
| Final extension filter | 132 pass / 0 fail / 7 SQL-only skips (139 total); all nine Gate 6 tests pass, baseline +9. gate6-final-extension.log/TRX |
| Compatibility script | 13/13 synthetic cases PASS (Windows PowerShell 5; gate6-compatibility.log); no actual customer release approval |
| Paired Standard/GroupABC publish | Both publish outputs built; layout PASS, all five shared DLLs identical across Standard/GroupABC, both synthetic field fixtures excluded. Initial exact test/publish proof failed on UI DLL only due to concurrent unrelated UI edits (four other DLLs matched). Actual schema-1 GroupABC manifest (20 pages) hash and comparison PASS; default Standard restore PASS. Combined test rebuild 0 errors / 146 warnings; final rerun 132 pass / 0 fail / 7 SQL skips; exact all five tested/published hashes PASS. Initial mismatch resolved by rebuilding tests against the now-stable shared UI, without changing concurrent UI source. |
| SQL Server query/schema provider, actual browser/IIS, independent acceptance, customer activation | NOT RUN / NOT PERFORMED |

Gate 6 local source proof used 3,139 baseline input hashes and 3,144 final pinned inputs (five additional files); earlier baseline-to-final differences contained the documented 11 Gate6 files and eight unrelated lookup UI edits. Further seven concurrent UI changes occurred after the final build pin (shared grid, SO UI and CSS); they were preserved and the combined tree was repinned. Final 3,144 pinned inputs had zero drift after combined build and test; all five shared test DLL hashes remained unchanged and match both published graphs. Evidence: gate6-baseline-changed-paths.txt, gate6-postbuild-drift.txt, gate6-postpublish-drift.txt, gate6-combined-final-drift.txt, gate6-combined-shared-hashes.json, gate6-summary.json. Do not infer production or full-suite certification from local tests. 0 differences across pinned Core/Model/non-extension SQL/scripts from Gate 6 baseline (gate6-protected-input-diff.txt). Broad prior Gate 5B regression 1,083 pass / 0 fail / 119 held SQL remains historical; not rerun in Gate 6 (no transaction changes). Real SQL Server provider and permissions, actual browser rendering, whole-site current combined tree runtime, IIS and live deployment unverified. Offline restore used cached NuGet packages, no security audit implied.

## Local rerun

From repository root, keep all proof SQL connection variables unset.
```powershell
dotnet build ErpWeb.slnx -c Release --no-restore -m:1 /nr:false -p:UseSharedCompilation=false
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter 'FullyQualifiedName~Extension'
.\scripts\extensions\Test-ExtensionReleaseCompatibilitySelfTest.ps1 -EvidenceDirectory artifacts/gate6-compat-fresh
.\docs\extension-framework\Run-Gate6-PublishProof.ps1
```
Use a frozen intended working tree; no mixed publish writers. Later independent SQL/browser/IIS and customer approval required. Gate 5C remains deferred; no intercompany work started. Gate 6 health and compatibility report cannot approve production. **GO for local coding-only handoff; NO-GO for production activation.**
