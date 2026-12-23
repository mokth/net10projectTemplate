# Phase 2B.2A — Saved Invoice / PO report actions (main only)

Phase 2B.1 accepted via three actual synthetic SQL proofs on 19 December 2026.
This is the standard-document endpoint and screen-action candidate. Report management is
a separate Phase 2B.2B gate: no raw upload/designer, template administration route, or
production activation is exposed in this step.

## Implemented

- `ReportingDocumentEndpoints`: optional dedicated `ConnectionStrings:ReportingRuntime`
  on the exact configured ERP database, with role/privilege checks in the v2 store.
  Uses the actual existing ERP context factory, live security and access service, source
  provider, pinned REPX catalog, bounded PDF engine and append-only release audit. No automatic
  migration, no fallback to ERP credentials. Registration requires Development, both
  `Reporting:Enabled` and `Reporting:EnableErpCandidate`, with synthetic probe disabled
  at startup; a live off-switch denies existing requests. Defaults false; Production cannot map
  real-report endpoints even if flags are set. No real connection is attempted during off startup.
- Endpoint routes: GET `/reporting/document/{code}/preview` and `/reporting/document/{code}/pdf`,
  ERP access policy and fresh authorization; exact number/16-uppercase-hex saved header
  rowversion, exact PO revision, no extraneous/duplicate query keys or caller-supplied company,
  branch, layout, path or SQL identifiers. The expected UI rowversion is checked against the
  initial source snapshot in addition to the existing before/after-render checks. Stale copy
  or pin conflict is 409; denied/unavailable fails closed, no PDF. PDF is not cached, not framed,
  uses fixed safe attachment name, and provides no external referrer. Cross-origin browser
  fetch-site requests are denied; old/no-fetch-metadata clients still require full authorization.
  Internal HTTP/browser access logging may contain document identifiers, as with existing
  ERP document URLs; deployment must review access-log retention.
- `StandardRouteReportSource`: existing commercial router must select the standard entry
  for the same company/branch/subject before and after each source read. Explicit custom,
  unavailable or changed binding denied; custom transaction reporting is a later integration.
- Document footer shared `ReportDocumentActions`: only rendered for an eligible, successfully
  loaded saved clean View document, exact rowversion and exact viewed PO revision (including
  authorized historical revisions). Known statuses use approved classification rules. The
  component checks actual module/monetary permission and page authority, fail closed. Server
  independently repeats all security checks. AppNavigation preserves IIS app base path.
  Preview / Print opens an ordinary PDF tab, from which the user can use browser print; PDF
  downloads. No native DevExpress viewer, browser printer guarantee, legal original, or business
  PrintCounter mutation.
- Reporting authority independently checks both role and level forms of administrator bypass,
  preserving the approved no-admin-bypass pilot rule. The existing concrete CurrentUserService
  already recognizes the level claim; the explicit check is additional defence in depth.
- `create-reporting-menu-applicability.sql`: scratch-only review candidate for adding missing
  PRINT/EXPORT/VIEW_PRICE applicability to SA_INVOICE and PRINT/EXPORT/VIEW_COST to PO_ORDER.
  Requires existing active named permissions/menus; refuses inactive applicability or dormant
  stored ALLOW that would become effective. Never inserts, modifies, or auto-assigns role grants.
  Existing explicit active grants/denies remain unchanged. Production applicability deployment,
  actual users' explicit grants, and final least-privilege/recovery approval are separate.

## Acceptance

From any PowerShell directory:

    & "C:\wincom\net10projects\scripts\testing\ReportingSqlProof\Run-Phase2DocumentProof.ps1" -ApprovedLocalScratch

Three unique local disposable SQL databases, Phase 1 + Phase 2A + Phase 2B.1 regression proof
plus new synthetic physical menu catalogue applicability proof. Confirms expected allow/deny,
no auto-grants and idempotency. Runner verifies exactly 3 executed/passed tests and cleans up
the fixtures. Does not modify any existing ERP database. New non-SQL HTTP root/subpath loopback
test (synthetic source and route) and actual ERP security/permission-service test (SQLite synthetic
auth data) are separate from the SQL proof. All actual production user, browser, IIS,
migration, runtime login and role acceptance remains pending.

### Local build and regression evidence (19 December 2026)

- Main working tree build passed: 0 errors, 149 existing warnings (`artifacts/reporting-gate0/phase2b2-build-final3.log`).
- Targeted reporting and access-right suite: 75 passed, 0 failed, 3 explicitly opt-in SQL tests skipped (`artifacts/reporting-gate0/phase2b2-tests-final4.log`).
- Root and subpath HTTP PDF success/denial tests passed. The first parallel run failed two success-path tests; isolating HTTP tests from the shared bounded renderer admission fixed the test interference without relaxing application capacity or authorization controls. The HTTP test uses ephemeral data protection only in its synthetic host.
- Permission tests exercise actual ERP authorization services with synthetic SQLite users/roles, not customer identities.
- Owner-run Phase 2B.2A SQL proof **PASS**: verified actual TRX `artifacts/reporting-gate0/phase2b2-doc-sql-97a0be7a9d8b4abf89cfe15d93a3989a.trx`: 3 executed, 3 passed, 0 failed; exit 0, 7.1008 seconds. Accepted for feature-off management implementation, not production acceptance or live UI/IIS proof.

## Remaining before customer activation

Phase 2B.2B: typed quick-settings management screen, explicit manage/publish/assign/retire
permissions, scope-specific version history, protected defaults, exact immutable pins and
separate company-level authority; no advanced designer/raw import. Then reviewed deployment
script/role provisioning, full real auth/least privilege/recovery and user-authorized
browser/IIS acceptance. No inventory, costing, quantity, posting, rollback, WIP, period,
e-Invoice, legal original or business schema change. No Production flag activation.
