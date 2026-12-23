# Customer extension framework: Gate 2

> Historical administration checkpoint. See [GATE3_RESULT.md](GATE3_RESULT.md) for the subsequently authorized server-validation implementation.

Implemented 2026-12-15 on local `main` at `0a2817fa17a7eb99dbc8a3caf3119584c77d9120`, following the owner's instruction to continue to the next stage. Browser testing remains deferred by the owner.

Gate 2 adds company/branch activation, typed settings, fresh policy reads and protected administration. It does not attach validators to SO/PO saves or add customer transaction pages; those belong to later gates.

## Delivered behavior

- `/admin/extensions` provides installed-package status, package approval, current-company activation, current-branch override, typed settings and the latest 100 relevant audit events. It uses existing DevExpress controls and shared administration chrome. A standard administration menu entry is included in `menus.xml`.
- Global package approval requires a deployment-owner grant. Company administrators can change only their current trusted company and branch. Ordinary ADMIN/SYSTEM_ADMIN bypass grants neither authority. The service checks the signed-in principal and existing live security validator on every administrative call; UI visibility is not the security boundary.
- Deployment grants are immutable startup configuration keyed by ERP user UID and company. No new role is silently granted or seeded, and no grant editor is exposed to ordinary ERP administration. Configuration changes require a coordinated host restart.
- Every metadata mutation, its before/after audit event and the relevant monotonic version increment commit in one transaction. SQL Server administration writes serialize through the database-owned `ERP_EXTENSION_METADATA_ADMIN` application lock, independently of all business/document locks.
- Package approval/revocation increments GLOBAL only. Activation/settings changes increment the current company only. SQL rowversion tokens reject stale updates; an absent token means create-only, never overwrite.
- Every policy read checks authoritative GLOBAL/company versions before and after its projections. A changed generation retries up to three times; repeated churn or database failure propagates an error. No mutable authority decision is held in a Blazor circuit.
- Explicit branch activation, including a denial, overrides the company wildcard. Removing the branch override restores inheritance. Missing/invalid branch context never receives wildcard authority.
- Settings are declared in the trusted external release manifest. Text, Boolean and Choice values are validated against that catalogue; arbitrary keys, code, SQL and JSON rule editors are not supported. Branch values override company values and catalogue defaults. Unsupported values/package versions fail protected reads; the authorized administration view can display and repair known invalid settings.
- Missing enabled runtime packages fail protected reads. A valid new trusted build of the same package version is not rejected solely because a historical approval recorded a different binary hash; startup still validates the current binary against the trusted release manifest.

## Implementation boundaries

The extension tables share the host's existing `DefaultConnection` database. GLOBAL applies within that database, not across other customer databases. Multiple nodes must deploy the same approved package/manifest and administrator configuration; the SQL application lock and policy versions operate across nodes using that database.

The policy snapshot is pinned at the first version read of the successful attempt. A concurrent revocation can commit afterwards; an already-running operation may finish under its pinned state. A protected read begun after a committed revocation sees the new state or fails. There is no claim of cancelling an in-flight transaction.

Existing costing, quantity/stock/WIP, financial/production tables, SO/PO/quote/sourcing transactions, numbering, attachments, posting/rollback, closed/future-period guards, service registrations and existing permission logic are unchanged. Existing `AppDbContext` save/ownership methods are untouched. The only additional context declaration in Gate 2 is the setting DbSet.

No runtime migration or database installation is performed at startup. `scripts/create-extension-settings.sql` is additive manual DDL after Gate 1's foundation script. The optional empty-only teardown now refuses setting history as well. No schema was applied to ERPWeb.

## Verification and remaining acceptance

| Check | Final result | Evidence |
|---|---|---|
| Release solution build | PASS, zero errors; existing warnings plus the deliberately unsafe fixture warning; restored default build: zero errors/warnings | `evidence/gate2-build-final.log`, `evidence/gate2-default-build.log` |
| Foundation/activation/security/architecture checks | 49 passed, 0 failed; 1 opt-in SQL proof skipped | `evidence/gate2-tests/extensions.trx` |
| Focused existing ERP regression | 396 passed, 0 failed, 0 skipped | `evidence/gate2-tests/regression.trx` |
| Standard/sample publish isolation | PASS; no customer DLL/assets in standard, no unsafe fixture in either output, shared assemblies identical | `evidence/gate2-publish-layout.json` |
| Published-process startup | 5 passed: valid standard/sample start with unreachable test SQL; missing manifest, incorrect hash and unavailable package fail startup | `evidence/gate2-startup-result.json` |
| Typed manifest generation | PASS, original catalogue JSON/empty arrays preserved and accepted by the host; CI now checks this shape | `evidence/gate2-summary.json` |
| Protected source boundary | PASS; only documented composition/model/menu seams differ in the historical 2,698-file snapshot; existing save/context/menu behavior preserved | `evidence/gate2-source-boundary.json` |
| SQL Server/schema deployment | NOT EXECUTED for Gate 2; ERPWeb schema and administrator grants unchanged | Optional local proof launcher |

Focused test results, build logs and package/startup evidence are in `evidence/gate2-*`. The final evidence summary is `evidence/gate2-summary.json`.

The tests exercise company isolation, branch denial/inheritance, immediate next-read revocation, stale edits/create races, immutable snapshots, version-read interleavings, bounded churn, security revocation/outages, typed settings, Unicode audit values and rollback after a database audit failure. Relational service tests use disposable SQLite state with a test-only rowversion interceptor; they do not prove SQL Server rowversion or application-lock behavior.

`ExtensionSqlServerProofTests` is a separate opt-in local scratch proof using the actual administration service, actual SQL scripts, concurrent writers and SQL audit triggers. It is skipped when its explicit connection environment variable is absent. A skip is not a SQL pass. Use `Run-Gate2-Sql-Local.cmd` from normal Windows if SQL acceptance is required; it never opens ERPWeb and removes only its verified GUID-named scratch database.

Full regression, browser/interactive-circuit and IIS acceptance are not claimed. Browser verification was deferred for continued coding, not recorded as passed. New SO/PO rule hooks are not wired; activation currently controls the extension policy API and management state, without changing standard transaction behavior.

## UI standard evidence

| Field | Implementation |
|---|---|
| Module / page | Administration; `AdminExtensions.razor`, code-behind and isolated CSS |
| Archetype / live reference | Protected support/setting workspace; current `AdminSettings` and `AdminRole` patterns |
| Components / styling | PageBase, DxButton, DxFormLayout, DxTextBox, DxCheckBox, DxComboBox, DxPopup, DxGrid; existing `iv-*`, `common-popup` and theme variables |
| Route / mode | One standard admin route; metadata mutation only, no business transaction mode |
| Actions | Refresh; approve/disable package; enable/deny company or current branch; restore inheritance; save/reset typed setting |
| Authority | Deployment owner or configured current-company administrator; service-side revalidation before metadata access |
| Intentional deviations | This compound support/settings workspace uses bounded package cards and a read-only 100-event grid, rather than transaction list/edit actions; it has no transaction documents to post or roll back |
| Responsive verification | Existing responsive form/grid APIs and wrapping isolated CSS inspected and compiled; browser verification deferred |

See [GATE2_RUNBOOK.md](GATE2_RUNBOOK.md) for deployment order, configuration, proof commands and recovery. No commit, push or deployment was performed; existing user changes are preserved.
