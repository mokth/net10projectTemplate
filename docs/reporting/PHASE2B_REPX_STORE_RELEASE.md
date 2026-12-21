# Phase 2B.1 — Scoped REPX store and real-document release candidate (main only)

Phase 2A accepted by owner-run SQL Express proof on 19 December 2026. This step delivers the
version-storage and backend release foundation, **not** enabled ERP reporting. Do not run DDL
against a customer or ERP database. No posting, accounting, costing, inventory, WIP, quantity,
rollback, period close, PrintCounter or e-Invoice changes.

## Implementation

- Shared `ReportingVersionStore<TLayout>`: reuses the Phase 1 reporting-only transaction, scope
  keys, CAS, immutable publication, deterministic version resolution, application lock and audit
  logic. Phase 1 JSON and Phase 2B REPX are deliberately separate schema profiles. The previous
  Phase 1 scratch-only entry point remains, and its existing tests must pass.
- `ReportingRepxStore`: exact original XML bytes, SHA-256, restricted REPX profile validation at
  creation/edit/publish/restore/resolution and audit. Scope-specific published history and pinned
  assignments; branch then company then protected fallback. A corrupt, incompatible, or retired
  configured target does not fall back. Publication never moves a pin. Protected standard
  REPX files are registered by the trusted existing manifest and exact database catalog hashes.
  An approved replacement file is a new immutable version, never an in-place overwrite.
- `create-reporting-framework-v2.sql`: separately guarded scratch-only clean-install candidate
  derived from the accepted Phase 1 schema; storage cap 64 KiB, schema manifest version 2,
  explicit protected key STANDARD_REPX with field schema 1 and exact known hashes. A v1 schema
  or partial/drifted schema is rejected, not repaired/upgraded. There is no previously deployed
  production reporting schema to migrate. The first release uses this REPX-only profile; typed
  quick settings remain available in the old synthetic profile and will need an approved
  renderer-compatible REPX generation/editing path before management UI.
- `create-reporting-runtime-grants-v2.sql`: candidate role with read/insert and narrowly
  defined column-update permissions, only draft deletion; append-only audit and protected
  catalog. No existing user role assignment or production grants. Loginless test principal
  exists solely in the disposable proof. Production store candidate requires explicit separate
  configured reporting account on the same configured ERP server/database, no default-connection
  fallback. Its runtime role/privilege check is defense in depth, not a substitute for full
  deployment effective permission validation. No production registration yet.
- `ReportingDocumentReleaseService`: real provider interface, exact source rowversion and data
  comparison, render detached approved fields, fresh source/authorization read before audit,
  recheck current pin/hash atomically with the audit, fresh pin and source read after audit,
  feature-state/cancellation checks. Any conflict/denial/audit failure returns no PDF. Failure
  audit uses authenticated actor when known, approved outcome/reason codes and correlation,
  never unverified document numbers or exception/request content. Unknown/unauthenticated
  actor failures use only sanitized application logging; audit failure also logs and denies.
  Successful audit means generated/authorized, not delivered or printed. Revocation/change may
  still happen after the final check; no claim of atomic network delivery or permanent revocation
  of previously delivered bytes. Rendering remains process-wide serialized and bounded.
- No real endpoint, viewer, management import/route or screen action is activated in this gate.
  The general designer remains deferred; the approved REPX subset is not arbitrary report design.

## Acceptance

From any PowerShell directory:

    & "C:\wincom\net10projects\scripts\testing\ReportingSqlProof\Run-Phase2RepxProof.ps1" -ApprovedLocalScratch

The runner requires main, locally installed DevExpress 26.1.4 packages, explicit scratch switch,
and creates/deletes three separate uniquely named synthetic databases. It reruns the Phase 1
SQL/HTTP and Phase 2A view proofs, and runs the new REPX v2 actual SQL proof. Fresh TRX requires
exactly three executed and passed tests, no skips or failures. No customer data, permanent server
login, or ERP database is used. The v2 proof checks pristine/idempotent install and drift refusal,
actual file bytes/hash, scope isolation, publish CAS, history and pin stability, audit failure
rollback, stale release rejection, sanitized audit, restricted role lifecycle operations and
denied writes to synthetic business data. SQL role proof uses EXECUTE AS USER for the disposable
database principal, not a production connection login acceptance.

## Next gate after acceptance

Phase 2B.2: integrate the application host using separately configured reporting connection, a
reviewed final SQL deployment/permission/recovery process, feature-off endpoints with exact
live ERP permission applicability and explicit role grant process (no automatic role grants),
authorized quick-settings/version/publish/assign management and Sales Invoice/PO saved-document
buttons. Confirm business registration mapping if included and test actual ERP auth, browser,
IIS and fallback. Never enable real ERP release until these conditions pass. Native viewer and
untrusted/designer imports remain disabled.

## Verification record — 19 December 2026 (Malaysia)

- Main only; the unrelated pre-existing staged solution changes are preserved. No commit/push,
  actual ERP database connection, DDL execution or production activation.
- Final project graph build PASS, 0 errors, 149 project warnings on incremental build:
  artifacts/reporting-gate0/phase2b-tests-build-final.log.
- Reporting suite PASS: 52 passed, 0 failed, 3 opt-in SQL tests skipped:
  artifacts/reporting-gate0/phase2b-tests-final.log. Tests cover unchanged source, line change,
  permission revocation before and after audit, changed pin, audit failure, disabled release,
  explicit connection boundary and earlier renderer/layout/authority checks.
- Verified protected Invoice and PO SHA-256 hashes against the actual REPX files, manifest,
  and v2 scratch DDL. Runner PowerShell syntax validated.
- Phase 2B combined actual SQL acceptance **PASS — owner-run local SQL Express**. Earlier
  agent SQL network error 26 is superseded by the owner-run proof. Verified saved TRX
  `artifacts/reporting-gate0/phase2b-repx-sql-282d970ee91c4f79b00151fef1c1927c.trx`:
  3 executed, 3 passed, 0 failed, 0 skipped, 0 errors/timeouts/aborts; process exit 0,
  elapsed 5.4824 seconds. Result log `artifacts/reporting-gate0/phase2b-repx-sql-result.log`.
  All three named fixtures explicitly cleaned up: `RptGate0_84b831170e1a4ac7888b64721d0dd432`,
  `RptGate0_819fae86452940cf81a92a6dbf3c99e9`, and `RptGate0_2ac2f02aa43c4b5985fa8d47ea2895ac`.
  New v2 lifecycle/restricted-principal proof, original Phase 1 SQL/HTTP regression, and Phase
  2A SQL-view regression all passed; the latter also passed actual SQL view + v2 protected
  REPX + controlled PDF + live recheck + exact document authorization audit integration with
  unchanged synthetic business rowversion. This accepts Phase 2B.1 for feature-off implementation;
  role grants and integrated release use synthetic source/authorization, not actual production
  logins/roles, migration, or deployment. Phase 2B.2 and separate production acceptance remain.
