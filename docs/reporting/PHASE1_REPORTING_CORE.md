# Phase 1 — reporting core (main only)

**Implementation scope:** feature-off, synthetic controlled PDF only. This is not an ERP reporting release, not a production migration, and not Phase 2 approval. Gate 0 evidence: [GATE0_REPORTING_BASELINE.md](GATE0_REPORTING_BASELINE.md).

## Implemented source

- `ErpWeb.Core/Reporting/ReportContracts.cs`: exact functional codes, scope/document identities (PO revision mandatory, invoice revision forbidden), strict typed quick settings with 16 KiB cap, canonical layout bytes and pinned SHA-256/schema validation, protected layout.
- `ErpWeb.Core/Reporting/ReportingScratchStore.cs`: parameterized SQL-only store for disposable local SQL Express databases; reporting-only transactions with a bounded reporting-specific application lock, draft CAS, publish/restore/assign/retire, exact pinned resolution (branch, then company, then protected; incompatible configured pin fails closed), append-only audit with exact custom/system version and authorized document/revision. Publishing never changes assignments. Audit append failures roll back the lifecycle transaction. No business table mappings, queries, writes, or application startup DDL.
- `scripts/create-reporting-framework.sql`: final Phase 1 *scratch acceptance* batch derived from Gate 0's SQL candidate. Seven reporting objects, including installation manifest; repeat installation checks schema fingerprint and protected catalog, no drift repair, immutable published/protected versions, append-only audit, scope/version/document checks, storage cap. Requires an exact disposable database name and session marker. **Do not run on an ERP database.**
- `ErpWeb.Report/Reporting/SyntheticPdfRenderer.cs`: DevExpress Reporting Core 26.1.4; only compiled report controls and fixed typed field names. No REPX, arbitrary expression, remote/file image, scripts, SQL, or arbitrary data-source deserialization. Supplied amounts are displayed, not recalculated. Synthetic DRAFT/document identity on every page. Bounded 2,000 lines, 120 pages, 8 MiB PDF, two per-subject/four global jobs per process and cooperative 60 s cancellation. Page count is checked after document creation; no hard process memory or forced engine termination guarantee.
- `ErpWeb.Core/Reporting/ReportingProbeAuthority.cs` and `ErpWeb/Reporting/ReportingProbeEndpoints.cs`: opt-in Development-only synthetic preview/PDF using ERP's existing current-user/tenant/session/permission seams; ACCESS + PRINT + EXPORT + monetary permission, invoice live price visibility, refresh before use and after rendering/audit, no query scope, no cache. Audit records generated/authorized output, not actual delivery, legal copy, or print count. A later revocation cannot erase bytes already delivered. Existing administrator bypass is conservatively excluded for this probe; no changes to global authorization behavior. No management routes or native viewer/designer.
- `ErpWeb.Tests/Reporting/`: parser/security/render/feature-flag tests and opt-in actual SQL + loopback HTTP fixture with synthetic identities. Runtime proof does not represent actual ERP document permission/ownership, roles or deployment.

## Feature flags

Defaults in ErpWeb/appsettings.json:
`Reporting:Enabled=false`, `Reporting:EnableSyntheticProbe=false`.

Both flags, Development environment and explicitly configured `ConnectionStrings:ReportingScratch` (local integrated-auth SQLEXPRESS, exact disposable `RptGate0_<32 lowercase hex>` name) are required even to map the probe. Switching either flag off denies requests; no customer enablement. Do not add/report real company credentials, no automatic grants. The proof runs a separate loopback host inside the opt-in SQL test, so the ERP website and its auth database are not needed.

## Acceptance

From the repository root, after the owner-approved local diagnostic SQL scratch permission:

    .\scripts\testing\ReportingSqlProof\Run-Phase1SqlProof.ps1 -ApprovedLocalScratch

This uses local packages and runs the Phase 1 SQL test only. It creates and drops **one newly generated disposable synthetic DB**, never enumerates, migrates, updates, backs up or restores real ERP databases. It tests final DDL guarded clean install/repeat, partial-schema/drift rejection, actual store publication and assignment CAS, exact branch/company pin resolution and fallback, audit rollback, immutable history and append-only audit, exact document/revision audit, unchanged synthetic business rowversion and simulated HTTP authority. Results: `artifacts/reporting-gate0/phase1-sql-result.log` and `phase1-sql-<guid>.trx`.

Default non-SQL test filter:
    dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj --no-build --no-restore --filter "FullyQualifiedName~ErpWeb.Tests.Reporting"

## Gate boundaries and open items

- Phase 1 **accepted for feature-off synthetic core only** after the final tests and owner-run scratch SQL/HTTP proof succeeded and evidence was reviewed (see acceptance record below). Gate 0 backup/restore and restricted-principal proofs cover the candidate, not the final changed audit schema. Final deployment migration/upgrade/permissions/recovery review remains mandatory before customer activation.
- Chosen safety boundary: SQL access is isolated using parameterized commands rather than tracking reporting tables through the existing business AppDbContext. The Phase 1 store checks scratch-only naming and is intentionally not a production runtime store. No SQL identity, schema deployment, permission catalog/role seed, or configuration changes on an existing ERP database.
- Phase 2 requires separately authorized real Invoice/PO providers: exact saved document source, document-specific read authority, SQL snapshot isolation acceptance, current status and price/cost checks, field catalog and UI; those providers are not implemented here.
- Native viewer callback/circuit lifetime quota proof, REPX designer/import, advanced design and production deployment remain disabled/pending. No changes to accounting, stock, WIP, costing/FIFO/CostLayer, posting/rollback, period close, e-Invoice, business transactions or existing ERP role permissions.


## Verification record — 19 December 2026 (Malaysia)

- Repository: main, baseline HEAD 56d1d866a40a99daa3af55b99ae838e32ccf7532. Pre-existing staged solution and unrelated files preserved. No commit, push or branch switch.
- Local DevExpress 26.1.4 offline restore: PASS.
- Final ErpWeb.Tests project graph (including ErpWeb host, Core, Report, Model and UI): build PASS, 0 errors, 388 warnings (existing project warnings, no Reporting-path warnings in this build). Evidence: artifacts/reporting-gate0/phase1-build-final.log.
- Reporting filter: PASS, 19 passed, 0 failed, 1 intentionally skipped opt-in SQL case. Actual DevExpress Invoice/PO synthetic PDF tests passed. Evidence: artifacts/reporting-gate0/phase1-unit-result.log.
- Existing ACCESS/current-user/menu definition regression filter: PASS, 24 passed, 0 failed/skipped. Evidence: artifacts/reporting-gate0/phase1-auth-regression.log. The wider Gate 0 1,046-test filtered regression has not been rerun in Phase 1.
- Attempted separately enabled actual SQL/HTTP proof against approved local SQLEXPRESS. BLOCKED on opening master connection (SQL Network Interfaces error 26); no CREATE DATABASE reached, no synthetic or ERP schema changed. Evidence: artifacts/reporting-gate0/phase1-sql-agent-attempt.log. This historical blocked agent attempt is superseded by the successful owner-run scratch proof below.
- Phase 1 source delivered; the owner-run SQL + HTTP acceptance evidence below supersedes the earlier pending status. Denied synthetic HTTP requests receive generic denial; the SQL audit implemented here records successful authorized lifecycle/output events, not all denial/error events. Management authorization/UI, full runtime SQL role grants, and real ERP document authority remain next-gate requirements.

## Phase 1 owner-run acceptance — 19 December 2026 (Malaysia)

- Verified the saved result log and exact TRX `artifacts/reporting-gate0/phase1-sql-77dc1815cfe14f3c983c1b3cdb791c9d.trx`: 1 executed, 1 passed, 0 failed, 0 skipped/not executed, 0 errors/timeouts/aborts. Process exit code 0; total elapsed 7.3187 seconds.
- Actual local SQLEXPRESS scratch database `RptGate0_feb52386bafb47c1a784a970a8b667c2` was created and explicitly cleaned up. The test completed the final reporting-only DDL install/repeat/partial-schema/drift proof, actual draft/publish and assignment concurrency, scope and pinned resolution, lifecycle audit atomicity, exact custom/system document/revision audit, published history and audit immutability, and unchanged synthetic business quantity/rowversion.
- The actual loopback HTTP endpoint/store/renderer passed the synthetic identity proof: anonymous 401, scope query tampering 404, permitted PDF/preview 200, permission revocation 403, independent subject remains allowed, feature-off 404. This uses synthetic authentication and simulated mutable permissions, not a real ERP authentication or data-provider acceptance test.
- Final decision: PASS for the restricted Phase 1 feature-off scope. No ERP SQL deployment, role grants, live data, production activation, native interactive viewer or designer approved. Phase 2 implementation requires explicit authorization; final schema recovery/least-privilege deployment acceptance, actual ERP document authority, full denial/error audit, and native viewer/resource proof remain outstanding. Main only; no code or business framework modification during evidence review.
