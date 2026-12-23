# Gate 5A — SO optional custom fields (coding-only)

Owner approved Gate 5A coding only on 18 December 2026. Never run this deployment procedure against a customer database or IIS until the held acceptance and rollout are explicitly approved. No real fields or package bindings have been supplied; the only catalogue in the repository is the **test-only** `ErpWeb.Extensions.TestFixtures.Fields` assembly, not part of the ERP host publish graph.

## Local coding checks (no live SQL)

```powershell
dotnet restore ErpWeb.Tests/ErpWeb.Tests.csproj --ignore-failed-sources -m:1 /nr:false -p:NuGetAudit=false -p:MSBuildEnableWorkloadResolver=false
dotnet build ErpWeb.slnx -c Release --no-restore -m:1 /nr:false -p:UseSharedCompilation=false
$focused = 'FullyQualifiedName~Gate5A|FullyQualifiedName~ExtensionFoundationTests|FullyQualifiedName~ExtensionArchitectureBoundaryTests'
$regression = 'FullyQualifiedName~SaSo|FullyQualifiedName~SaQt|FullyQualifiedName~SaDoServiceTests|FullyQualifiedName~SaInvoiceServiceTests|FullyQualifiedName~PoOrderServiceTests|FullyQualifiedName~PoInvoiceServiceTests|FullyQualifiedName~ProcurementApproval|FullyQualifiedName~Extension'
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter $focused
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter $regression
```

Keep `ERP_EXTENSION_SQL_PROOF_CONNECTION` and all opt-in SQL test variables absent during coding-only checks. The new `Gate5A_SQL_SO_DDL_atomic_number_audit_revision_and_competing_edits` is an opt-in test using the existing fresh, GUID-named, marker-verified scratch database owner. Do not set a real ERP database connection. Real SQL Server execution remains held; compilation/SQLite proofs are NOT SQL locking or SQL DDL acceptance. Baseline and post-coding logs/TRX and pinned hashes go under `evidence`.

## UI standard evidence block

| Item | Actual repository reference |
|---|---|
| Target module / page | Sales; `ErpWeb.UI/Sales/Transactions/SaSo.razor/.cs`, existing GroupABC wrappers compose it |
| Archetype | Commercial document entry; `SaDocPage.razor`, `SaDocPage.razor.css`, existing `sdoc-header-form erp-form-scope` |
| Closest reference | Existing SO References group (Ref no., Cust PO, Project, revision reason), `SaSoList.razor`, `SdValidationSummary.razor`, `SaDocFlowPanel.razor` |
| Shared CSS | `SaDocPage.razor.css`, existing global ERP form widths and `site.css`; no added stylesheet/theme |
| Modes/actions | Existing new/edit/revise/view, list New/Revise/Force Close/Delete, entry existing Save/Cancel, view existing Close/Edit; no new buttons or routes |
| Edit gate | Existing `CanEditDocument`, not historical/closed/view, not submitting/loading, Add permission in New / Edit in Edit/Revise, fresh field policy on authoritative save |
| Permission | Existing SalesOrder Access/Add/Edit/Delete and route `MenuAuthorize`/commercial guard; no new bypass |
| Deviation | None; one compact optional Additional references group, DevExpress text, nullable Boolean, date and decimal editors; same validation summary/field errors and dirty state. No UI field definitions when standard empty. Historical/retired data read-only. |

Browser render, responsive layout, nullable-editor interactions and actual authenticated route behavior must be tested only after browser acceptance hold is lifted. Compile/source inspection is not that proof.

## Release preparation (not authorized for live execution)

1. Produce a real requirement specifying descriptive field labels/types/limits, data classification and intended company/branch. Never use the synthetic test fixture as customer code. Reviewed package embeds a strict UTF-8 JSON definition array as resource `ErpWeb.Extension.SoHeaderFields.json`. Supported kinds Text, Boolean, Date, Decimal. Stable lower-case field IDs, behavior version > 0. Optional only. Use a new package version for changes; changing field identity/type/meaning requires separate design/migration. Do not use field values for quantities, rates, tax, costing, approval or document posting.
2. Add a Boolean catalogue setting `so-header-fields.enabled`, default `false`, to the reviewed setting definitions. Keep every customer setting and activation unchanged while held. Generate trusted manifest using the exact reviewed source file embedded in the package, not package code execution: `scripts/extensions/New-ExtensionReleaseManifest.ps1` with existing `-AssemblyPath`, `-ExtensionId`, `-PackageVersion`, `-SettingDefinitionsPath`, optional rules/pages, `-SoFieldCataloguePath` and `-OutputPath`. The generator sets schema 2 only with the new digest. Host verifies actual assembly SHA256 and exact resource SHA256, parses strict catalogue, and compares approved assembly identity for field eligibility only. Existing schema-1 packages remain unchanged. No descriptor resource in actual GroupABC release until a real specification is reviewed.
3. Both Standard and GroupABC run the same core binaries. Use Gate 4B publish isolation steps (separate restores, separate outputs, `Test-CommercialPublishLayout.ps1`); additionally assert `ErpWeb.Extensions.TestFixtures.Fields` absent from both directories and dependency/static manifests. Confirm shared assembly hashes, standard default dependency graph restored; no release/IIS changes.
4. Before any new shared binary is deployed, DBA must back up **every** host business DB and check real `dbo.SaSO` composite key/collation. Apply reviewed `scripts/create-extension-so-fields.sql` in maintenance window after independent scratch SQL proof. This is an additive table only; no implicit startup migration, backfill or existing business-schema alteration. Standard requires table too, even with no group; empty standard has no new values/audit and no extra editor. When enabling fields, existing extension foundation/settings/audit (immutable trigger) and exact release policy must also be fully installed. SQL script is idempotent and rejects shape/key/FK/constraint discrepancies rather than correcting. Review SQL permissions, trigger, schema and FK cascade in actual DBA preflight. Missing/partial schema is a prerequisite failure; never catch and assume empty.
5. After independent SQL/browser/IIS acceptance and owner approval only, normal extension admin authorizes the exact installed package, sets company/branch activation and feature setting through existing authority. Wrong hash, stale policy version, mismatched expected company/branch or disabled feature rejects field patch. Existing documents without patch remain unchanged. No live setup in coding-only gate.

## Recovery / rollback

- Safest rollback is disable field editing via normal extension setting/activation review and keep compatible binaries/table. Stored values remain readable and are copied to new SO revisions even when package absent/disabled. Existing revision deletion restores its prior values. Field-only edits change owner rowversion; no independent field save.
- Old binaries cannot participate in revision-safe custom field writes. No mixed old/new writers or old release rollback with stored values. If values exist freeze affected writes or keep compatible binaries pending controlled recovery; backup/restore must be coherent, not partial. Never delete data or drop a nonempty table to fix deployment.
- `scripts/rollback-extension-so-fields-empty.sql` is **empty-only**, requires explicit maintenance-isolation session attestation, locks/checks zero rows and rejects enabled field settings, and preserves audit. DBA must verify no capability/binding active and all writers stopped. Existing foundation teardown refuses if Gate 5A storage exists. Normal recovery does NOT run teardown. No teardown performed during coding-only work.

## Held proof checklist

- [ ] Actual SQL Server scratch DDL twice, FK/check/cascade, failure injection, number/audit/owner atomicity, two competing edits/revise/delete; exact tenant and revision isolation.
- [ ] Real downstream stock/value/CostLayer/WIP/period/date/partial and rollback parity with enabled fields; no change to posting services.
- [ ] Authenticated browser Standard/A/B/C, field type editors, clear/false/zero/unset, stale route/tenant, role/permission, errors, revise/restore, history, mobile UI.
- [ ] IIS virtual application, binary/manifest identity, maintenance preflight/backup/rollback and independent sign-off.
- [ ] Actual customer catalogue, retention policy and explicit activation approval. Gate 5B/5C/Gate 6 separate scopes.
