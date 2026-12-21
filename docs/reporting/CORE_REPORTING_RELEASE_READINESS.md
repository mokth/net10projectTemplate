# Core reporting release candidate (main) — advanced designer deferred

**Decision (20 December 2026):** finish the existing core independently of the full DevExpress web report designer. Owner approved preparing production opt-in code and SQL artifacts only. This is **not** approval to install, grant permissions, access a customer database or turn on the feature. All reporting flags remain `false` in committed/default app configuration. No changes to costing, FIFO/CostLayer, quantities/WIP, posting, rollback, transaction rows, e-Invoice or existing commercial customization routing.

## Supported first release

| Feature | Scope |
|---|---|
| Document preview / print / PDF | Standard saved Sales Invoice (`SA_INVOICE`) and Purchase Order (`PO_ORDER`); browser PDF printing, not a native designer/viewer. Exact document/branch/revision/rowversion, live authorization and release audit. |
| Report data | Four versioned SQL views, original document ownership and approval read policy, coherent snapshot, stored transaction values (not recalculated). Do not expose arbitrary SQL or edit business data. |
| Format management | Protected system REPX, branch/company scope, custom or cloned version, quick typed layout settings and literal footer, synthetic preview, optional published-version actual document preview, publish and assign independently, immutable published versions, restore/retire, effective-default diagnostic. |
| Assignment | Explicit scoped pin → company inheritance → protected fallback; refuse invalid configured pin; no automatic default change on publish. No clear-to-inheritance operation in this release. |
| Security | Existing ERP authentication/tenant scope and `ACCESS` + `PRINT` + `EXPORT`; invoice also `VIEW_PRICE` and `UserLogin.CanViewPrice`, PO `VIEW_COST`; independent `REPORT_VIEW`, `REPORT_MANAGE`, `REPORT_PUBLISH`, `REPORT_ASSIGN`, `REPORT_RETIRE`, `REPORT_COMPANY` for format management. No automatic role access, admin bypass, native import or user-supplied data source. |
| Copy semantics | NEW = DRAFT; POSTED invoice / OPEN, RECEIVED, CLOSED PO = CURRENT COPY. No legal original/archive, e-Invoice fields, PrintCounter, or special custom transaction report. |

Phase 1, 2A, 2B and 3A implementation and earlier local SQL acceptance are recorded in the phase documents. The latest owner-run Phase 3A.4 proof executed all three SQL tests successfully (`artifacts/reporting-gate0/phase3a-default-diagnostic-sql-c6b10c31a9404a5e9c58e37bfc162f26.trx`); it predates the literal-renderer fix and latest release work. Keep evidence generations distinct. Phase 3B.2A native host and 3B.2C disconnected handoff are standalone experiments only; actual Linux containment remains unexecuted. No dependency on Docker or the native designer is required for the core.

### Current finalization evidence (20 December 2026)

- **Isolated build succeeded**: 0 errors, 3,459 warnings, 3m 02s. Normal build was blocked by another process locking the default output DLLs; no user's process was stopped. Evidence: `artifacts/reporting-gate0/core-final/isolated-build.log`.
- **Reporting/access-right regression: 110 passed, 0 failed, 3 skipped (113 total).** All three new positive production-route configurations and the missing dedicated connection/disabled probe test passed. Evidence: `artifacts/reporting-gate0/core-final/core-final-nonsql.trx` and `isolated-tests.log`. Both built protected REPX SHA-256 hashes matched the manifest. Restored report/test graph contains XML 8.0.5 and no old Validation package; ERP host uses the serviced shared framework and no native designer was added. Offline audit is not a current vulnerability scan.
- **Latest opt-in SQL rerun attempted, blocked:** all three failed at connection setup to `.\SQLEXPRESS` (SQL Network Interfaces error 26, instance not accessible in the agent environment). No new disposable database was created; no business database targeted. Evidence: `artifacts/reporting-gate0/core-final/core-final-sql-5d4b81119f744c7db32e5e187dc6debd.trx`, `isolated-sql-tests.log`. Prior owner-run passes remain valid historical evidence, not fresh acceptance. Rerun on the owner's SQL Express workstation with the explicit scratch switch.
- **Deployment generator:** Windows PowerShell 5.1 generated eight SQL files for a deliberately fictional target, verified all input/output SHA-256 values and rejected system, scratch and whitespace-suffixed targets. Evidence: `artifacts/reporting-gate0/core-sql-candidate-1b2dac366f824425a0f373cde6d483b6/manifest.json`. Generated SQL is not executed or parser/real-target validated; actual staging execution remains pending. The new proof runner's PowerShell syntax and result-counter predicates were checked against the observed TRX; its end-to-end wrapper was not separately re-run (equivalent isolated commands were executed).
- **Core code/deployment preparation checkpoint complete, production activation NOT approved.** Remaining gates are fresh disposable SQL proof, online dependency audit, reviewed generated SQL and staging/IIS/security/UAT; advanced designer work is deferred independently.

## Repeatable final regression (no customer database)

Run in Windows PowerShell from the repository or any directory:

```powershell
& 'C:\wincom\net10projects\scripts\testing\ReportingSqlProof\Run-CoreReportingFinalProof.ps1'
```

To also execute the **previously authorized local disposable** SQL Express proofs, explicitly add `-ApprovedLocalScratch`. The original scratch-only DDL and guards remain untouched. The runner uses a fresh isolated build/output directory (so an open ERP process does not have to be stopped), a unique TRX, offline restore, and verifies three executed SQL proofs rather than treating skips as acceptance. No production SQL is called by the runner. No package-source credentials required. Offline restore deliberately cannot attest an up-to-date online vulnerability audit.

## Deployment candidate preparation — do not execute yet

The core now supports an explicit **additional** `Reporting:EnableProductionCore` startup opt-in. Development behavior is unchanged; other environments are not implicitly allowed. Production still requires `Reporting:Enabled`, `Reporting:EnableErpCandidate`, and `EnableSyntheticProbe=false`; management and actual preview retain their separate gates. Protected layout files are validated before production registration. Missing or mismatched dedicated runtime connection fails closed. Turning off any required flag denies further operations; turning flags on after a disabled startup requires restart. The synthetic proof remains Development-only even if misconfigured, and there is no native designer registration.

The reporting project now uses the serviced ASP.NET Core shared framework instead of explicitly referencing the old Components.Web package, and pins `System.Security.Cryptography.Xml` to 8.0.5 (same 8.x as the earlier test project). The old report graph had `Microsoft.Extensions.Validation` 10.0.9 and XML 8.0.4 audit warnings. Require a **serviced, supported .NET/ASP.NET Core 10.0.16 or later** hosting bundle/runtime on the actual host and a fresh online full-application vulnerability audit before release. Check the resolved/published graph, not merely the installed SDK. Relevant advisories include GHSA-rqwp-67g9-2w53 (Validation patched at 10.0.16), GHSA-c399-9853-6jmj and GHSA-r955-8q5j-3h83 (XML 8.x patched at 8.0.5). Remaining ERP-wide dependency issues are not resolved by this reporting change. Explicit XML pin may produce NU1510 because the assembly is also in the shared framework; retained to constrain DevExpress's transitive package.

### SQL preparation and execution ownership

1. **Staging first.** DBA must identify the real staging SQL instance via `SELECT SERVERPROPERTY('ServerName'), DB_NAME();` using an approved connection. Review actual source table/column types, company/branch collation, SQL Server version, applicability catalogue, and effective permissions. Have a verified backup and recovery plan, maintenance window and approval. Snapshot isolation must already be ON; the script refuses otherwise and never changes it. A schema deployment or isolated restored staging database must be separately authorized. No v1/partial/previous reporting upgrade is included.
2. Generate a target-bound **offline** package for the reviewed database (replace the example names with the exact approved names):

```powershell
& 'C:\wincom\net10projects\scripts\reporting-deployment\Prepare-CoreReportingSql.ps1' `
  -TargetServer '<exact SERVERPROPERTY ServerName>' -TargetDatabase '<approved staging DB>'
```

   This writes numbered `.sql` files and a SHA-256 manifest under `artifacts/reporting-gate0/core-sql-candidate-*`. It does not connect to SQL, execute DDL or change configuration. The generator derives separate production scripts from the proven scratch bodies; original scratch files continue rejecting non-synthetic databases. It quotes exact instance/database names, rejects system/scratch targets, guards every file, binds scripts 01–06 to the successful same-session preflight, and refuses to overwrite existing reporting views. Source and generated hashes must be preserved and reviewed. A generated package is not an executed migration.
3. Only after separate DBA/owner acceptance, open **one** SQL session connected to the exact approved staging target. Use the session approval marker `EXEC sys.sp_set_session_context @key=N'RptCoreReleaseApproval', @value=N'APPROVED_CORE_V2';` only when authorized. Execute numbered scripts in order and stop on **any** error; do not skip/change guards. The preflight marker is session-scoped/read-only, so a lost session requires recovery review rather than bypassing it. No role membership is created by the scripts.

| File | Purpose |
|---|---|
| 00-preflight.sql | Read-only DB/catalogue/snapshot/collation checks plus session-local preflight marker; reject existing report objects/role. |
| 01-reporting-schema-v2.sql | Fresh-only reporting tables, indexes, checks, protected hashes, immutable/audit triggers. |
| 02-reporting-views-v1.sql | Four new read-only-use source views; refuse pre-existing views instead of altering them. |
| 03-reporting-runtime-role-v2.sql | New dedicated DB role with explicit object/column reporting-store privileges; **no members**. |
| 04-reporting-document-applicability.sql | Existing print/export/price/cost permission applicability only; reject dormant allows or inactive existing pairs. |
| 05-reporting-management-applicability.sql | Add management permission definitions/applicability, preserve denies; no user/group/role assignments. |
| 06-postflight.sql | Preliminary schema/hash/trigger/view/role checks and role privilege inventory before membership. |
| 07-runtime-check.sql | Separately run read-only as the intended dedicated runtime identity after separately approved provisioning; preflight marker is not required in this new session, target and session approval still are. Not a comprehensive permission audit. |

   Each installation body is transactional, but the whole sequence is **not one transaction**. A partial installation is a blocked release with the feature off; do not rerun 00/01 blindly, drop reporting data, or remove guards. DBA must review completed steps, recovery/restore plan and audit retention, not alter ERP transactions. No generated script creates a login, adds a database-role member, grants application rights or changes database options.
4. DBA independently provisions a dedicated reporting SQL identity with membership in `RptReportingRuntime` only (plus required connect/public rights), no broad DB roles, no DDL or ERP read/write rights; use effective-permission review including inherited/public grants, schema permissions, other groups, column grants and procedure/ownership chains. Connect as that identity and run 07, verify allowed operations and forbidden access on disposable staging. The primary ERP runtime identity, used by the existing EF read provider, needs SELECT on the four report views; if missing, separately authorize **only** those object-level SELECT grants to the reviewed ERP principal. Never grant base tables to the reporting writer or switch it to the ERP connection. Explicitly review TLS and secret storage; no passwords in source, artifacts or logs.
5. Existing ERP security administrator manually grants only necessary application report rights to pilot roles with existing access checks. Review effective deny/allow, branch/company separation, price/cost flags and procurement approval-read policy. No automatic rights grants. Publish the app package with `Reporting/Layouts/*.repx` and manifest matching DB protected hashes; no native designer worker, JS assets, callbacks or container dependency. Keep **all flags false** until staging acceptance below.

### Staging UAT / activation gate (not yet executed)

- Verify fresh dependency audit + actual host runtime, package hashes and SQL pre/postflight. Capture the real login/role matrix, dedicated runtime effective permissions and database backup/recovery evidence. Confirm no business schema/data or rowversion changes from report activity.
- With approved test identities and a non-customer staging DB, test actual ERP login over IIS at root and `/erpweb`, standard saved NEW/POSTED invoice and NEW/OPEN/RECEIVED/CLOSED PO, owner/approval and unauthorized statuses, exact PO revision, branch/company isolation, stale saved document, price/cost denials, tampered query parameters, direct URLs, logout/revocation, custom route rejection, live kill switch, concurrent renders and audit failure. Verify PDF totals/lines and literal footer against saved records; no new business entries or counters.
- Exercise branch and company format management: clone/create → save quick draft → sample preview → publish separately → assign separately → verify default diagnostic → real published-version preview (optional) → restore/retire; verify stale edit conflict, protected pin, no automatic permission grants and no cross-scope read. Recheck original format and current default on rejected operations.
- After staging approval only, pilot one customer/branch via separately approved configuration/DB deployment. Example intended opt-in keys (do **not** apply now): `Enabled=true`, `EnableErpCandidate=true`, `EnableProductionCore=true`, `EnableSyntheticProbe=false`; leave management and actual preview false until explicitly needed/authorized. Configure `ConnectionStrings:ReportingRuntime` securely for the same SQL instance/database, distinct identity. Actual application production and IIS acceptance is pending; the startup route proof is not a deployment proof.
- If any issue, disable `EnableProductionCore`/`Enabled` and restart if necessary; confirm no routes/actions usable. Preserve version/audit rows and protected files. Do not drop/reporting schema or restore an entire live ERP database as a feature rollback without separate review.

## Deferred work

Full DevExpress web report designer: retain standalone host, containment runner and disconnected handoff evidence as separate future work. No need to start Docker for core reporting. Native containment, adversarial browser/callback security, authentic worker authorization, confirmed exact-byte save and SQL lifecycle integration remain prerequisites for future designer activation. Arbitrary layouts/imports, additional transaction reports and legal originals are not part of this core pilot. No production activation while acceptance is incomplete.
