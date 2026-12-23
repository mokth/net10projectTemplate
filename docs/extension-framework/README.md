# Customer extension framework

**Read [RESUME_CHECKPOINT.md](RESUME_CHECKPOINT.md) first for the latest continuation status, missing tests, and next action.** Current implementation: [GATE4B_RESULT.md](GATE4B_RESULT.md) and [GATE4B_RUNBOOK.md](GATE4B_RUNBOOK.md). Gate 4B coding and historical local checks delivered; SQL/browser/IIS acceptance and customer activation remain on hold. [GATE5_DESIGN.md](GATE5_DESIGN.md), [GATE5A_RESULT.md](GATE5A_RESULT.md) and [GATE5A_RUNBOOK.md](GATE5A_RUNBOOK.md) record owner-approved Gate 5A coding and pinned-snapshot local verification: full Release build, paired publish and 1,076/0/118 final regression PASS. The Razor blocker was independently corrected; three unrelated concurrent Planning UI edits afterward require combined-tree re-verification before acceptance. [GATE5B_DESIGN.md](GATE5B_DESIGN.md), [GATE5B_RESULT.md](GATE5B_RESULT.md), [GATE5B_RUNBOOK.md](GATE5B_RUNBOOK.md) document the owner-approved PO coding and completed local evidence (Release build 0 errors, 1,083/0/119 broad regression, 6/0/3 separate sourcing and paired publish PASS; zero final source drift). Gate 6 and the DO presentation addendum are now delivered, as recorded below; Gate 5C, intercompany and all held acceptance/activation remain separate.

## Historical Gate 0 reproduction

Entry point: [GATE0_RESULT.md](GATE0_RESULT.md). Acceptance: [GATE0_EVIDENCE.md](GATE0_EVIDENCE.md).

This directory contains historical isolated evidence and a throwaway prototype for the attached v4.2 plan. Its prototype is NOT referenced by ErpWeb.slnx or any production project. Never publish its fixed-tenant fixture host as ERP. Foundation, administration, validation, standalone guard/menu and Gate 4A commercial presentation routing code live in the production projects; Gate 4B commercial invoice presentation code is also delivered; Gate 5A SO field coding candidate is also delivered; Gate 5B PO header field coding is delivered; Gate 6 and the DO presentation addendum are delivered below; Gate 5C and intercompany are not implemented. SQL acceptance and activation remain separate from code completion.

Run from repository root:

```powershell
python docs/extension-framework/collect-source-evidence.py
python docs/extension-framework/poc/run-proofs.py
dotnet restore ErpWeb.slnx --ignore-failed-sources -m:1 /nr:false -p:NuGetAudit=false -p:MSBuildEnableWorkloadResolver=false
dotnet build ErpWeb.slnx -c Release --no-restore -m:1 /nr:false -p:UseSharedCompilation=false
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --logger "trx;LogFileName=baseline.trx" --results-directory docs/extension-framework/evidence/test-results
python docs/extension-framework/refresh-report.py
```

The first collector snapshots tracked production file hashes; later runs fail if bytes differ. The new foundation intentionally changes five tracked seams: preserve the historical snapshot and use `verify-foundation-boundary.py` for current checks instead of rerunning this historical collector/refresh recipe. Runner uses fresh artifact directories, closed NuGet sources, synthetic fixed tenant and loopback ports, and terminates its own servers. It reads no ERP configuration, connects to no SQL and changes no IIS, activation, flags, posting, quantity or costing.

Read CALL_GRAPH, RULE_SEAM_DESIGN, ROUTE_LIFECYCLE_PROOF, ATTACHMENT_SIDE_EFFECTS, POLICY_READ_ISOLATION, DB_DELTA, HOST_TENANT_TOPOLOGY, UI_REUSE_DECISION, RCL_PUBLISH_MATRIX and TEST_BASELINE before another gate. Evidence logs/inventories are under evidence; build outputs and large diagnostics remain local/ignored.

Scratch SQL and IIS/interactive tests need environment access. Skips and prototype passes do not constitute Gate 0 approval. No independent reviewer has signed off.

Optional SQL read-only preflight: sql-preflight/SqlReadPreflight.csproj reuses the current Model dependency graph solely for its SQL client; it does not register ERP services or read ERP configuration. It opens only the supplied integrated connection and executes SELECT metadata. It is separate from the package-free publish prototype.

## Local SQL checks from normal Windows

Owner confirmed that SQL login works from normal Windows PowerShell. Run `Run-Gate0-Local.cmd` from this directory in that session. It securely prompts for the SQL password, builds the isolated runner, creates a fresh owned scratch database and test-file folder, runs twelve focused SQL/attachment proofs, verifies ownership before cleanup and writes a result JSON under evidence. It does not open or modify ERPWeb. See [sql-proofs/README.md](sql-proofs/README.md) for scope and limits.

The launcher build and no-SQL self-test passed in the agent session. The owner subsequently ran all twelve SQL proofs successfully; returned JSON/log/source/assembly provenance and cleanup were verified (see GATE0_RESULT.md). This remains focused historical evidence, not full service-path testing or verification of the new foundation SQL install script.

## Verified local SQL result

The owner completed all twelve focused SQL proofs and owned cleanup. The saved JSON/log and exact current source/core hashes were verified; see [evidence/local-sql-verified.json](evidence/local-sql-verified.json). The previous pending-SQL notes are historical. Full service-path, IIS/interactive and independent Gate 0 acceptance requirements remain open.

## Local-development continuation - 15 December 2026

Owner selected local development. The isolated prototype now includes an async fail-closed route outlet, stale-generation protection, prerender data transfer and in-circuit revocation/action controls. All 25 component checks and 34 fresh publish/HTTP probes pass. Real-browser checks are pending: Chrome cannot reach servers launched inside the restricted agent, so Run-Gate0-Web-Local.cmd starts the same loopback fixture in normal Windows. See [LOCAL_DEVELOPMENT_BROWSER_PROOF.md](LOCAL_DEVELOPMENT_BROWSER_PROOF.md). No production files were changed; IIS is not marked passed.

## Gate 6 - compatibility and support

Owner approved local coding after deferring Gate 5C. The existing Extension Management page now includes a deployment-grant-protected read-only current scope health check. See [GATE6_DESIGN.md](GATE6_DESIGN.md), [GATE6_RESULT.md](GATE6_RESULT.md), [GATE6_COMPATIBILITY_MATRIX.md](GATE6_COMPATIBILITY_MATRIX.md), [GATE6_IIS_RUNBOOK.md](GATE6_IIS_RUNBOOK.md), and [GATE6_SUPPORT_DECISION_TREE.md](GATE6_SUPPORT_DECISION_TREE.md). Use [RESUME_CHECKPOINT.md](RESUME_CHECKPOINT.md) for the current stage rather than older gate-specific historical status notes. No transaction, costing, stock/WIP or schema change; all SQL/browser/IIS acceptance, customer activation and deployment remain held. Gate 5C and intercompany are not implemented.

## DO customization support - 18 December 2026

[DO_CUSTOMIZATION_DESIGN.md](DO_CUSTOMIZATION_DESIGN.md) and [DO_CUSTOMIZATION_RESULT.md](DO_CUSTOMIZATION_RESULT.md) document the latest owner-approved DO list/entry presentation extension. Six A/B/C templates in the existing GroupABC RCL, independently selectable by company/branch, with standard owner services and stock/quantity/costing/posting/rollback unchanged. No additional SQL. Release build, 291/0/7 final matched regression, paired publish and exact hashes passed. Final source inventory: 2,793 pinned scoped inputs, zero post-test drift. SQL/browser/IIS and customer activation remain held. See RESUME_CHECKPOINT for current status.

