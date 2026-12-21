# Gate 4B runbook — coding-only candidate, rollout ON HOLD

See [GATE4B_PARITY_MATRIX.md](GATE4B_PARITY_MATRIX.md) and [GATE4B_RESULT.md](GATE4B_RESULT.md). Owner approved coding-only. Do **not** activate, deploy, run SQL Server tests against a customer database, or run MyInvois live submissions. This file records reproducible checks and remaining acceptance work, not rollout instructions to execute now.

## Repeat local compilation and non-SQL focused checks

From `C:\wincom\net10projects`, with the correct branch and intended working tree confirmed. Serial MSBuild is intentional (parallel build/restore failed without useful diagnostics in the agent session). Existing local NuGet cache provided all required packages; offline restore's `NuGetAudit=false` is per-command only, not a project setting or a security acceptance. Review the known dependency warnings from normal audited builds separately.

```powershell
dotnet build ErpWeb.slnx -c Release --no-restore -m:1 -nr:false -p:UseSharedCompilation=false
Remove-Item Env:ERP_EXTENSION_SQL_PROOF_CONNECTION,Env:ERPWEB_MULTI_WAC_SQL_TEST_CONNECTION -ErrorAction SilentlyContinue
$focused = 'FullyQualifiedName~ExtensionGate4ACommercialTests|FullyQualifiedName~ExtensionGate4BInvoiceGuardTests|FullyQualifiedName~ExtensionGate4Tests|FullyQualifiedName~ExtensionArchitectureBoundaryTests|FullyQualifiedName~SaInvoiceFromDeliveryOrderTests|FullyQualifiedName~DocumentReturnNavigationTests|FullyQualifiedName~EInvoicePortalLinkOpenerTests'
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter $focused
$invoice = 'FullyQualifiedName~SaInvoiceServiceTests|FullyQualifiedName~PoInvoiceServiceTests|FullyQualifiedName~SaInvoiceFromDeliveryOrderTests|FullyQualifiedName~DocumentReturnNavigationTests'
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter $invoice
```

No real SQL or MyInvois calls are authorized by these filters. The 91 SQL-only invoice tests skip without an explicit scratch proof configuration. Inspect `evidence` TRX/log files; report actual passes, failed and skipped cases rather than treating a skip as a pass.

## Package identity — local output only

Use a fresh `artifacts/extension-gate4b-*` root, with independently restored Standard and GroupABC host graphs. Restore `ErpWeb/ErpWeb.csproj` with explicit `-p:CustomerGroupPackage=` or `-p:CustomerGroupPackage=GroupABC` respectively **before** publishing with the matching property, and use separate output directories. Standard-only restore followed by `--no-restore` GroupABC publish can create an apparently successful but invalid dependency manifest; the actual layout check must pass. Use the installed package cache only if all packages are already present.

```powershell
$root = Join-Path (Get-Location).Path ('artifacts/extension-gate4b-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $root | Out-Null
$source = 'C:\Users\User\.nuget\packages'
dotnet restore ErpWeb/ErpWeb.csproj -m:1 -nr:false --disable-parallel -p:CustomerGroupPackage= -p:NuGetAudit=false --source $source
dotnet publish ErpWeb/ErpWeb.csproj -c Release --no-restore -m:1 -nr:false -p:UseSharedCompilation=false -p:CustomerGroupPackage= -o (Join-Path $root 'standard')
dotnet restore ErpWeb/ErpWeb.csproj -m:1 -nr:false --disable-parallel -p:CustomerGroupPackage=GroupABC -p:NuGetAudit=false --source $source
dotnet publish ErpWeb/ErpWeb.csproj -c Release --no-restore -m:1 -nr:false -p:UseSharedCompilation=false -p:CustomerGroupPackage=GroupABC -o (Join-Path $root 'group')
.\scripts\extensions\Test-CommercialPublishLayout.ps1 -StandardDirectory (Join-Path $root 'standard') -GroupDirectory (Join-Path $root 'group') -ResultPath (Join-Path $root 'layout-proof.json')
.\scripts\extensions\New-ExtensionReleaseManifest.ps1 -AssemblyPath (Join-Path $root 'group/GroupABC.Customization.dll') -ExtensionId wincom.group-abc -PackageVersion 1.0.0 -PageDefinitionsPath .\GroupABC.Customization\pages.json -OutputPath (Join-Path $root 'manifest-proof.json')
dotnet restore ErpWeb/ErpWeb.csproj -m:1 -nr:false --disable-parallel -p:CustomerGroupPackage= -p:NuGetAudit=false --source $source
dotnet build ErpWeb/ErpWeb.csproj -c Release --no-restore -m:1 -nr:false -p:UseSharedCompilation=false -p:CustomerGroupPackage=
```

Local manifest is **not** production release approval. Phase 4A and 4B are one undeployed development package candidate (version 1.0.0); do not replace an approved released package with different bytes under the same version. For any future actual rollout assign/review appropriate release version and manifest hashes, protected deployment storage, and binding compatibility. Never copy a proof manifest to production. Verify no GroupABC or SampleGroup names in the restored Standard host deps file.

## Future acceptance only (requires distinct approval)

- Finish held prior Gate 2/3/4/4A scratch SQL proof runbooks before Gate 4B. Gate 4B has **no schema change**: do not use live customer catalogs or directly insert prod bindings. Existing binding admin is the only configuration path. The parity matrix requires a separate disposable SQL baseline-vs-custom scenario dataset; existing domain SQL tests alone do not prove end-to-end route parity. Prepare isolated A/B tenants/branches, same standard menu and role grants, separate list/entry bindings, default standard third tenant, no data leakage. Run SQL-01–10, compare exact quantities/status/cost/valuation/lineage and all required P1–P5 evidence. Verify actually executed SQL tests, not skipped. This handoff does not yet add a complete automated paired SQL parity harness.
- Authenticated browser/IIS: exercise original and customer A/B invoices (list/new/edit/view, both query-bound SO/DO source imports, tenant changes, branch override, popup lot replacement, stale permission/binding, MyInvois fake/sandbox status/submit/cancel), back/refresh/return URL, deep links and escaped document numbers at root and `/erpweb`. Assess round-trip latency of repeated authority checks and UI layout; preserve service-side permissions and do not optimize away guards.
- Record all actual failures or limitations, including already-dispatched operations when access is revoked mid-service (accepted operation behavior remains service-owned). Do not claim activation readiness without independent review and customer authorization. Gate 5/6 and intercompany are separate scope.
