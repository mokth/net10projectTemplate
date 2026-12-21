# Phase 2B.2B — Report Management candidate (main only)

Phase 2B.2A passed the owner-run three-test SQL proof on 19 December 2026. This step implements the feature-off Report Management screen and service on main. It is not deployment or customer activation approval.

## Workflow

1. Select Sales Invoice or Purchase Order and current branch (default), or company scope if explicitly authorized.
2. Create a named draft from the protected standard. Quick settings are typed A4/Letter, portrait/landscape and uniform margins 40–75 hundredths of an inch. The approved fields, totals, classification, data provider and quantity/money precision are unchanged. No XML, free-form report expression, logo URL, file/path, SQL or raw import is accepted by this page.
3. Save the shared draft by exact rowversion. Published versions are immutable. Restore a selected exact published version into the shared draft, then save or publish separately. An externally registered version is not silently reinterpreted by quick settings; its exact bytes remain read-only and may be restored/published unchanged.
4. Publish the saved draft (confirmation). This consumes the draft and creates a new version without moving any defaults.
5. Assign the protected standard, an exact published version in the selected scope or (branch only) a published company-wide format. This is a separate confirmation and assignment CAS; no implicit latest. An absent branch pin inherits the company pin, then protected fallback. An explicit protected pin overrides inheritance. Clearing an existing override back to inheritance is deliberately not exposed yet: the reviewed v2 schema, audit action whitelist and runtime grants do not permit deleting assignments. Do not bypass that restriction by direct SQL.
6. Retire an unpinned custom format (confirmation). The server refuses a referenced template; its version history remains. Protected system formats cannot be edited, published, or retired.

## Authorization and operation

The development-only candidate route `/admin/reporting` requires the existing ERP auth policy. The server requires `ACCESS` and `REPORT_VIEW` for the selected actual module, checks fresh auth/security state, exact current subject/company/branch, and rejects ADMIN/SYSTEM_ADMIN bypass. `REPORT_MANAGE` controls creating, saving and restoring drafts; `REPORT_PUBLISH`, `REPORT_ASSIGN`, and `REPORT_RETIRE` independently control those actions. `REPORT_COMPANY` is additionally required for company scope. No arbitrary tenant codes, report storage keys or layout bytes originate from an HTTP import/editor. A branch user sees published same-company format choices only, not other branches or company drafts. Management rights never confer PRINT, EXPORT or monetary visibility. Permissions are rechecked before each operation and after a management read. Existing store CAS, scoped FKs, retirement lock and append-only audit remain authoritative.

`Reporting:Enabled`, `Reporting:EnableErpCandidate` and `Reporting:EnableManagementCandidate` all default false; management requires the three at Development startup, synthetic probe off, and the separately configured restricted runtime connection. Live disable prevents new operations; no real reporting service registers in Production. No automatic schema migration, catalogue seeding, navigation menu insertion or role grants. Page is accessible only by its candidate route, not a new production menu. Production deployment and real browser/IIS verification remain later gates.

`create-reporting-management-applicability.sql` is a **scratch-only** additive catalogue candidate, with six management permissions on each of Invoice/PO; inactive/conflicting rows and dormant allows are refused, no automatic role grant. It is not a deployment script. No changes to ERP document schema, quantities, stock, WIP, costing, posting, reversal, business period or e-Invoice code.

Management catalogue is a bounded pilot (at most 200 formats per exact scope/report including retired history, 500 versions per template, and 500 active published company-format version choices per report). V2 store create/publish checks these caps under the existing transaction lock; over-limit catalogue is rejected rather than silently truncating. Production needs reviewed pagination or explicit operating caps before such a large catalogue is supported. Management does not render document data or implement the native DevExpress viewer, full report designer, custom imports or draft PDF preview; these are separately scoped.

## Acceptance

From any PowerShell directory:

    & "C:\wincom\net10projects\scripts\testing\ReportingSqlProof\Run-Phase2ManagementProof.ps1" -ApprovedLocalScratch

Runs exactly three existing opt-in proofs with additional actual v2 management facade/store and scratch permission-catalogue assertions. Uses uniquely named disposable local SQL Express databases only. Requires fresh TRX with 3 executed, 3 passed, no failures. Verifies live-grant facade gating, exact scope, typed draft CAS, locked publication, pin stability, restore, retirement, external-byte edit rejection, protected default and unchanged synthetic business rowversion. Prior Phase 1/2A/2B/2B.2A proofs rerun. Actual ERP customer authentication, browser/IIS, production DDL, backup/recovery and runtime login acceptance remain pending.

## Local verification — 19 December 2026

- Final application/project graph build passed with 0 errors, 398 warnings (`artifacts/reporting-gate0/phase2b2-management-build-final.log`). The test-only rebuild after fixing a fixture LINQ translation also passed with 0 errors. Existing dependency vulnerability warnings (including `System.Security.Cryptography.Xml` and `Microsoft.Extensions.Validation`) are not resolved by this gate and must be reviewed before production acceptance.
- Final reporting and existing access-right regression: 84 discovered, 81 passed, 0 failed, 3 opt-in SQL tests skipped, 27.3076 s (`artifacts/reporting-gate0/phase2b2-management-tests-final.log`). Verified actual DevExpress PDF renders for quick-settings Invoice A4 portrait and PO A4 landscape, quick-settings roundtrips, real ERP access/security services using synthetic SQLite roles, feature-off registration, and root/subpath PDF HTTP regression. Initial fixture-only LINQ translation failure was fixed; no authorization relaxation.
- Management SQL proof runner parses successfully. Owner-run actual SQL Express proof **PASS**: fresh TRX `artifacts/reporting-gate0/phase2b2-management-sql-1eb1bca66d7a49089a4338ac7576d0c0.trx` confirms 3 executed, 3 passed, 0 failed, 34.8492 s. Stdout confirms the management-specific PASS marker and cleanup of all three synthetic databases. Owner build succeeded with 3458 warnings in 126.4 s. This accepts the feature-off management candidate, not production deployment. No ERP DB modification, production grants, menu insertion, flag activation, commit or push. Prior 2B.2A actual SQL results are recorded separately.

Continuation on 20 December 2026: [Phase 3A.1 - saved format sample preview](PHASE3A_MANAGEMENT_SAMPLE_PREVIEW.md) adds feature-off, synthetic-only PDF preview. The 19 December acceptance above is historical and does not constitute acceptance of the later gate.
