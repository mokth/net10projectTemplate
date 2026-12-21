# Extension foundation development and release

Run from `C:\wincom\net10projects`. This stage supplies infrastructure only. No company customization is enabled by building the sample.

## Build and focused checks

```powershell
dotnet build ErpWeb.slnx -c Release -m:1 /nr:false -p:UseSharedCompilation=false
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~ErpWeb.Tests.Extensions
python docs/extension-framework/verify-foundation-boundary.py
```

The boundary script uses the preserved Gate 0 source hashes and allows only the five documented foundation seams. Do not run the old Gate 0 source collector/refresh script to overwrite historical evidence after intentional foundation edits. In a restricted/offline environment the build also used `-p:NuGetAudit=false -p:MSBuildEnableWorkloadResolver=false --ignore-failed-sources`; this is an environment accommodation, not a replacement for release dependency review.

## Publish package graphs

Use separate clean output directories for each release. A standard host must contain no sample DLL, static asset, scoped CSS or sample dependency/asset manifest entry.

```powershell
dotnet publish ErpWeb/ErpWeb.csproj -c Release -m:1 -p:UseSharedCompilation=false -p:CustomerGroupPackage= -o docs/extension-framework/poc/artifacts/foundation-standard
dotnet publish ErpWeb/ErpWeb.csproj -c Release -m:1 -p:UseSharedCompilation=false -p:CustomerGroupPackage=SampleGroup -o docs/extension-framework/poc/artifacts/foundation-sample
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/extensions/Test-ExtensionPublishLayout.ps1 -StandardDirectory docs/extension-framework/poc/artifacts/foundation-standard -GroupDirectory docs/extension-framework/poc/artifacts/foundation-sample -ResultPath docs/extension-framework/evidence/gate1-publish-layout.json
```

The test fixture is a separate solution/test dependency with `ReferenceOutputAssembly=false`; the host must never reference it. The verifier checks both publish outputs and compares shared assembly hashes. Finish normal development with a default solution build to restore the standard host build graph after testing the SampleGroup property.

## Trusted release manifest

Generate the manifest from the final published DLL after the deployment owner reviews the package. For the disposable local sample:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/extensions/New-ExtensionReleaseManifest.ps1 -AssemblyPath docs/extension-framework/poc/artifacts/foundation-sample/ErpWeb.Extensions.SampleGroup.dll -ExtensionId wincom.sample-group -PackageVersion 1.0.0 -OutputPath docs/extension-framework/poc/artifacts/foundation-release-test.json
```

The helper reads assembly metadata and SHA-256 without executing customer code. It refuses an existing output unless `-Force` is supplied. In a real release place the manifest outside customer/app-writable content, under deployment-owner control, and grant the application read access. Do not let the RCL generate its own trusted approval file. Rebuilds require a freshly reviewed hash; the assembly attribute alone never supplies trust.

For a SampleGroup installation configure these host settings through deployment-controlled configuration:

```json
{
  "CustomerExtensions": {
    "AllowedPackageIds": ["wincom.sample-group"],
    "ReleaseManifestPath": "C:\\ERPDeploy\\extension-release.json"
  }
}
```

The package must match that ID, package version, actual assembly name/version/hash and host contract version. The sample has no route to register or visit. Standard deployments need no `CustomerExtensions` section. Multiple packages are rejected by this foundation version; do not assume a one-group build supports multiple unrelated groups.

Optional bounded startup checks use only the published processes, menu DB sync disabled and an unreachable fake SQL target. They issue no HTTP/browser requests:

```powershell
python docs/extension-framework/verify-foundation-startup.py --standard docs/extension-framework/poc/artifacts/foundation-standard --group docs/extension-framework/poc/artifacts/foundation-sample --manifest docs/extension-framework/poc/artifacts/foundation-release-test.json
```

## SQL deployment boundary

`scripts/create-extension-foundation.sql` is manual additive DDL for the host's configured business database. It creates four extension tables, validates existing columns/keys/FK, adds indexes, installs the append-only audit trigger and seeds only `GLOBAL` cache version zero. It does not alter business tables, approve a package or enable a company. It takes its own schema application lock and transaction and refuses an ambient transaction.

The SQL script has not been executed as part of this foundation implementation. Before applying it, review the selected database and existing extension objects; do not assume a matching table name proves compatible constraints/index definitions. Normal ERP startup must not invoke this script or use `EnsureCreated`/automatic migrations against an existing database.

Normal release rollback retains additive tables and audit history. The optional `scripts/rollback-extension-foundation-empty.sql` refuses any package, activation or audit rows and any cache history beyond GLOBAL version zero. It takes table locks before its emptiness checks and drops only the four extension tables if they are unused. Never use it to erase a later gate's activation/history.

Do not roll a database with active mandatory rules back to a foundation-only host. Later gates need their own coordinated package/policy compatibility and rollback checks.
