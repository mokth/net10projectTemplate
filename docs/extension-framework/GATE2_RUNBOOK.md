# Extension activation and administration

Run repository commands from `C:\wincom\net10projects`. Gate 2 supplies policy/management infrastructure; it does not yet run custom SO/PO rules or install customer transaction routes.

## Deployment order

1. Back up the selected host business database and retain its current complete application/package/manifest release.
2. Review and manually apply `scripts/create-extension-foundation.sql`, then `scripts/create-extension-settings.sql` to that same host business database. These scripts create extension metadata only. They were not applied to ERPWeb by this implementation.
3. Publish the standard host or the one explicitly referenced customer package. Generate the external trusted release manifest from the final published DLL. Keep package binaries, manifest and administrator configuration under deployment-owner control and read-only to the application account.
4. Configure protected extension administrators explicitly. Restart all applicable nodes with matching configuration and package inventory. An ordinary ADMIN role does not bootstrap these grants.
5. Visit `/admin/extensions` under the existing application base path, for example `/erpweb/admin/extensions` for a sub-application. Refresh or run existing menu synchronization to include the new normal administration menu definition. No extension-owned customer menu registration is introduced yet.
6. A deployment owner approves the installed package for this host database. A configured company administrator can then enable its own company/current branch and edit declared settings. Inspect the effective branch state and history after changes.

A standard host has no customer RCL. Normal ERP startup and standard transactions require no extension table queries. The management page requires the additive schema only when an explicitly authorized administrator loads its data.

## Protected administrator configuration

The following is an illustrative deployment configuration. Replace the sample UID/company values with actual ERP account identities; these are ERP `userlogin.uid` values, not SQL login names. Do not copy the example as an automatic grant.

```json
{
  "CustomerExtensions": {
    "Administration": {
      "DeploymentOwners": [ { "SubjectUid": 123, "CompanyCode": "COMPA" } ],
      "CompanyAdministrators": [ { "SubjectUid": 124, "CompanyCode": "COMPA" } ]
    }
  }
}
```

Both lists default to empty. A deployment owner can approve/revoke packages globally within the configured database and manage its own current company. A company administrator cannot approve packages or choose another company's identity. Company/branch come from `ITenantScopeContext` and the validated signed-in principal; there is no company-code text input or arbitrary branch selector. A company-wide change uses the explicit `*` scope only after a valid current branch has been resolved.

Grants are copied into immutable startup state. Revoke a deployment grant through a coordinated configuration update/restart; live ERP account/security revocation is independently revalidated on every administration call. No ordinary role editor can modify these deployment grants.

## Declared settings and release manifest

The manifest helper accepts an optional catalogue file:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/extensions/New-ExtensionReleaseManifest.ps1 -AssemblyPath docs/extension-framework/poc/artifacts/gate2-sample/ErpWeb.Extensions.SampleGroup.dll -ExtensionId wincom.sample-group -PackageVersion 1.0.0 -SettingDefinitionsPath ErpWeb.Extensions.SampleGroup/support-settings.json -OutputPath docs/extension-framework/poc/artifacts/gate2-release-test.json
```

The sample catalogue adds only a support-reference note shown by administration. It has no sales, procurement, stock or costing effect. A package with no declared settings remains valid and displays an empty settings state.

Each definition has a unique lower-case key, label, Text/Boolean/Choice kind, default value, maximum length (1–1000), and an optional bounded choice list. Boolean storage uses `true`/`false`; choices must exactly match a declared value. Settings/audits are ordinary plaintext metadata and are unsuitable for credentials or secrets. The UI supplies typed editors and preserves rowversion tokens; resetting deletes the selected override, leaving history intact.

## Verification

```powershell
dotnet build ErpWeb.slnx -c Release -m:1 /nr:false -p:UseSharedCompilation=false
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~ErpWeb.Tests.Extensions
python docs/extension-framework/verify-foundation-boundary.py --gate2
```

The SQL proof is opt-in and skipped by default. To run it against local SQLEXPRESS from normal Windows:

```powershell
& 'C:\wincom\net10projects\docs\extension-framework\Run-Gate2-Sql-Local.cmd'
```

It prompts for the SQL password without saving it, requires permission to create/drop a scratch database, overrides any supplied initial catalog to `master`, and creates only `Gate2_Extension_<random ID>`. The test applies both real DDL scripts twice, tests production metadata-service concurrency/rollback and SQL immutable audit enforcement, then verifies the scratch database ID and ownership marker before cleanup. ERPWeb is never opened. The launcher does not apply the schema to ERPWeb or run the full regression suite. If ownership verification prevents cleanup, preserve the scratch state for investigation; do not broaden deletion to other databases.

See `scripts/extensions/Test-ExtensionPublishLayout.ps1` and the existing foundation runbook for standard/group publish graph checks. The CI extension workflow builds both modes and runs all extension tests, including the negative host/database reference fixture. Missing local SQL is reported as a skip, not success.

## Recovery and rollback

- After a stale-edit conflict, refresh and review current package/activation/settings state before resubmitting. Do not discard the concurrency token to force an update.
- A policy database outage or repeated churn prevents a protected policy read; do not substitute a cached/empty policy. Restore the authoritative database/connectivity and retry.
- A package unavailable in this host release must be restored through the trusted release process. Do not dynamically load a DLL or manually rewrite binding identities to bypass compatibility checks.
- Known invalid/version-mismatched settings can be corrected or reset by an authorized administrator. Protected readers continue to fail until compatible data is restored.
- Retain metadata and audit history during normal application rollback. Restore a compatible complete release; the old Gate 1 host is not compatible with a database that later depends on mandatory rule bindings. Never roll back a future mandatory rule to a silent no-op dispatcher.
- The empty-schema teardown is only for unused metadata and refuses package, activation, setting, audit or nonzero cache history. No business tables are included.
- Multi-node deployments must coordinate compatible host/package/manifest versions. A shared SQL version does not synchronize configuration or binaries across databases/nodes.
