# Gate 0 test baseline

Baseline main `0a2817fa17a7eb99dbc8a3caf3119584c77d9120`; actual current working tree with user edits preserved. SDK 10.0.402. No product source change.

| Verification | Observed result | Evidence |
|---|---|---|
| Full solution restore | PASS, single-node restore, cached packages, NuGetAudit disabled/offline | evidence/baseline-restore.log |
| Full solution Release build | PASS; 0 errors, 3443 existing warnings | evidence/baseline-build.log |
| Full regression suite | NOT COMPLETED / INTERRUPTED; no complete result from the interrupted run | evidence/baseline-tests.log; evidence/test-results/baseline.trx; evidence/baseline-test-summary.json |
| Focused SO/PO/quote/numbering/menu/access/navigation checks | PASS: 195 passed, 0 failed, 0 skipped | evidence/focused-tests.log; evidence/focused-results/focused.trx |
| Isolated executable checks | 25 passed; 0 failed | evidence/poc-checks.log |
| Publish/HTTP runner scenarios | 34 passed; 0 failed | evidence/poc-results.json; poc-*.log |
| Protected tracked production source | 2698 files byte-identical to task-start snapshot | evidence/production-source-hashes.json |
| Local SQL runner: numbering/attachment services + synthetic policy adapter | PASS - FOCUSED SQL PROOFS ONLY: 12 passed, 0 failed; cleanup verified | evidence/local-sql-result-20261214-143743-43779693.json; evidence/local-sql-verified.json |
| Full SO/PO/QT/sourcing save/import SQL parity | NOT RUN; focused SQL proofs do not execute these full service paths | sql-proofs/README.md |
| Real IIS/interactive browser and staging ERP | NOT RUN | Acceptance hold |

Exact full-suite command:

```powershell
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --logger "trx;LogFileName=baseline.trx" --results-directory docs/extension-framework/evidence/test-results
```

Prototype entrypoint: `python docs/extension-framework/poc/run-proofs.py`. Each process command and exit is logged. Initial path-reproducibility failure is retained in poc-results-initial.json and was fixed with an artifact PathMap. Initial parallel solution build failed without useful diagnostics; single-node diagnostic build succeeded. Compiler-server pipe restrictions are recorded. Prototype uses UseSharedCompilation=false and no external NuGet dependencies.

Many existing SO/PO/QT tests use test numbering implementations. Passing them does not prove real SQL numbering rollback. Quote snapshot/forced rollback and PR remaining tests are regression baselines, not newly wired extension SQL evidence. Skipped scratch-SQL tests are NOT successful SQL runs. No customer SQL DB was used; normal unit fixtures use their disposable/in-memory SQLite state.

No stock/costing/quantity code changed. This is baseline evidence, not validation of new costing implementation. Gate 0 is not accepted by these counts alone.
