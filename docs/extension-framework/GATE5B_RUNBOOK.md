# Gate 5B runbook - optional PO revision-aware custom fields

Coding-only, owner authorized 18 December 2026. Gates 5C/6 and intercompany not started. All real SQL/browser/IIS/deployment/customer activation remain held; do not execute any DDL or configure a customer package during this gate.

## Development verification

Use repo root. Baseline, candidate and final logs are saved under evidence. Keep opt-in SQL connection variables unset.
```powershell
dotnet restore ErpWeb.slnx --ignore-failed-sources -m:1 /nr:false -p:NuGetAudit=false -p:MSBuildEnableWorkloadResolver=false
dotnet build ErpWeb.slnx -c Release --no-restore -m:1 /nr:false -p:UseSharedCompilation=false
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter 'FullyQualifiedName~Gate5B'
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter 'FullyQualifiedName~SaSo|FullyQualifiedName~SaQt|FullyQualifiedName~SaDoServiceTests|FullyQualifiedName~SaInvoiceServiceTests|FullyQualifiedName~PoOrderServiceTests|FullyQualifiedName~PoInvoiceServiceTests|FullyQualifiedName~ProcurementApproval|FullyQualifiedName~Extension'
```

Compare pre/post owner services and protected source hashes; separate simultaneous work by other sessions. New PO-only test fixture (ErpWeb.Extensions.TestFixtures.PoFields) must be absent from Standard and GroupABC build/publish dependencies and files, along with the prior SO fixture. Use Gate 4B paired restore/publish layout proof in separate folders and compare five exact test-bin assembly hashes. Restore Standard graph at the end.

## Reviewed package format

Separate PO-only catalogue embeds UTF-8 resource `ErpWeb.Extension.PoHeaderFields.json` exactly; use the same bounded definitions/value validation as SO, but independent authority `IPoExtensionFieldAuthority` and `po-header-fields.enabled` default FALSE. Text/Boolean/Date/Decimal optional descriptive only, no qty/cost/approval/report use. Explicit clear vs omission, false/zero preserved. Generate manifest with `New-ExtensionReleaseManifest.ps1 -PoFieldCataloguePath <reviewed-file> ...` (schema 3, `poFieldCatalogueSha256`). For package with both resources, also supply `-SoFieldCataloguePath`. Schema 1/2 compatibility remains; old host must reject schema 3. Registry verifies assembly identity, resource digest and setting; policy must approve exact installed hash/version and enable matching company/branch. Do not publish a synthetic test fixture. No real customer catalogue requested.

## Prerequisite and recovery (not authorized to execute)

- DBA preflight must verify all tenant DB owner key `dbo.POOrder(CompanyCode,BranchCode,PONo,PORelNo)`, type/collation, approval and extension metadata installed, and backup. New host requires both SO and PO storage even Standard. Apply `scripts/create-extension-po-fields.sql` only after independently passing isolated SQL scratch proof and maintenance acceptance. It is additive, exact owner cascade and type/check constraints, no existing business table change. Never catch missing table as empty. DDL not executed on live DB.
- PO field rows and metadata-only audit share the existing PO transaction, rowversion, revision-set lock and existing approval/PR/sourcing guards. Active approval cycle pending/approved/not-required blocks field patches; no material fingerprint change. Existing prior PO revision remains cancelled, values retained. Copy and sourced-new do not copy field values; regular PR-linked new may accept explicitly authorized fields. Delete exact owner cascade only; cancel/close/reopen preserve rows. No direct independent API/commit.
- Disable field edits through reviewed setting/activation and keep compatible host/table. Retired values remain read-only copied on revisions; no mixed old/new writers after values exist. Backups and restore must be coherent. Do not drop nonempty storage. `rollback-extension-po-fields-empty.sql` needs separate operator maintenance attestation, zero rows, disabled flag, stopped writers; foundation teardown refuses if either SO/PO value table exists. No automatic startup install, repair or teardown.

## Held acceptance

- Actual SQL Server GUID scratch owned proof: DDL twice, exact composite key/FK/check, real number/PR/PO/field/audit atomicity and concurrent edits; expanded tests for actual revise/delete/failure after each save, simultaneous sourcing/PR conversion, approval submit/edit contention, receipt/PI/CN/return partial and rollback parity, actual stock/cost/valuation/WIP/closed-period/future-date. SQL only opt-in; compiled/skipped not executed.
- Authenticated browser Standard and GroupABC new/edit/view/copy/revise, approval lock, source revision, date/decimal/nullable Boolean, validation, history, no fields Standard, tenant/session/route, mobile, error/cancel.
- IIS virtual app, maintenance/DDL backup, deployed identity, independent sign-off. Actual customer field requirements, catalogue, policy and activation are separate.
