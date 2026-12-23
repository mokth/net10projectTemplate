# Server validation release and acceptance

Gate 3 adds optional server validation to existing commercial save services. It does not add customer routes, invoice writes, intercompany operations or stock posting rules.

## Build and checks

```powershell
dotnet build ErpWeb.slnx -c Release -m:1 /nr:false -p:UseSharedCompilation=false
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter "FullyQualifiedName~ErpWeb.Tests.Extensions|FullyQualifiedName~SaSoServiceTests|FullyQualifiedName~SaQtServiceTests|FullyQualifiedName~PoOrderServiceTests|FullyQualifiedName~PoSourcingTests|FullyQualifiedName~ServiceRegistrationTests"
python docs/extension-framework/verify-gate3-source.py
```

The known-empty dispatcher is an explicit fixture choice only. Production always registers the host dispatcher. Do not add optional constructor parameters, fallback service resolution or an empty dispatcher to repair a missing required dependency.

## Deployment sequence

1. Retain a database backup and a compatible complete release. Review the target host `DefaultConnection` database; there is no cross-database policy coordination.
2. Apply foundation, settings, then `scripts/create-extension-rule-bindings.sql` manually. This script creates additive extension metadata and enables nothing. It has not been applied to ERPWeb by this implementation.
3. Ensure the application can SELECT metadata. To distinguish an absent rule table from a hidden one, SQL Server requires visibility through database or dbo-schema VIEW DEFINITION when the object is absent. The deployment DBA must review any required grant; the application does not grant itself privileges.
4. Publish the approved package graph and generate its external release manifest from the actual deployed DLL. Review rule descriptors/behavior versions before signing off the release. Keep files and administrator grants under deployment-owner control.
5. Complete the outstanding SQL commercial-path acceptance before activating customer bindings. Approve the package, activate the current company/branch, then configure only the required rule bindings through `/admin/extensions` using the existing protected deployment grants.
6. Check effective branch state and audit/version changes. An enabled binding with an unavailable or inactive package blocks the affected SO/PO operation. Disable or reset a requirement only through an explicitly authorized, audited policy change.

Sample manifest generation after a SampleGroup publish:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/extensions/New-ExtensionReleaseManifest.ps1 -AssemblyPath docs/extension-framework/poc/artifacts/gate3-sample/ErpWeb.Extensions.SampleGroup.dll -ExtensionId wincom.sample-group -PackageVersion 1.0.0 -SettingDefinitionsPath ErpWeb.Extensions.SampleGroup/support-settings.json -RuleDefinitionsPath ErpWeb.Extensions.SampleGroup/server-rules.json -OutputPath docs/extension-framework/poc/artifacts/gate3-release-test.json
```

Only declared rules become available; compiled but undeclared sample validators are not automatically enabled or exposed for binding. No sample company is activated by publishing.

## Release compatibility

Compare the previous trusted release with the proposed release:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/extensions/Test-ExtensionRuleReleaseCompatibility.ps1 -PreviousManifestPath C:/ERPDeploy/previous-release.json -CurrentManifestPath C:/ERPDeploy/current-release.json
```

Same behavior version with changed descriptor/binary, or rule removal, requires a protected release-owner review record. Its JSON contains `reviewer`, a meaningful `reason`, `previousManifestSha256` and `currentManifestSha256`; pass it with `-ApprovedChangeRecordPath`. It must come from the trusted release process, not the package/application directory. The checker binds the review to exact artifacts; it is not a digital-signature service. The binary comparison is conservative and may request review for harmless RCL changes; it does not invalidate runtime bindings merely because a trusted same-version binary changed.

CI exercises the generator, descriptor shape and comparison tool. Deployment CI must supply the actual previous approved release as baseline; a self-comparison smoke test does not replace release-owner review. Bump behavior versions for breaking rule changes and review/migrate bindings explicitly. Do not silently map an old behavior binding to a new implementation.

## New local SQL proof launcher (18 December 2026)

See [RESUME_CHECKPOINT.md](RESUME_CHECKPOINT.md) and run `Run-Gate3-Sql-Local.cmd` from normal Windows. Four opt-in tests exercise SQL Server SO/quote/PO and actual rule DDL/admin behavior with GUID-named scratch databases. No SQL test pass or complete rollout acceptance is claimed until actual results are reviewed.

## Acceptance still required before activation

- SQL Server: real SO and PO numbering unchanged on rule rejection; later forced failure rolls allocation and document back together.
- Full SO create/edit/revise, quote-to-SO and sourced PO: exactly one validation at the canonical seam, no repricing, no superseded revision or source link on rejection, correct PR remaining/approval behavior.
- SQL metadata: script idempotence, rowversion conflicts, atomic binding/audit/version rollback and concurrent activation/revocation reads.
- PO attachments: deliberate new-save temporary cleanup, retained permanent ownership/files, logged recoverable postcommit filesystem failures.
- Resolve the documented CJ consumption concern before declaring CJ-linked PO behavior supported. Do not modify quantity/costing code as part of this validation rollout.
- Browser/interactive circuit and IIS verification remain deferred; no browser pass is implied by the compiled management page.

## Recovery

Restore compatible trusted binaries/manifest when an enabled rule implementation is missing. Refresh and review stale metadata before resubmitting an edit. Never substitute empty authority on outage, never edit raw JSON/C# rules in the application, and never drop binding/audit history to bypass a failed check.

An in-flight operation can finish under its pinned policy; the next operation reads fresh authority. The one-use pin exists only for that operation. Synchronous rule code must remain bounded and cooperative; arbitrary non-cooperative code needs an out-of-process design beyond this implementation.

Normal rollback retains additive metadata and audit history. Do not roll a database with mandatory bindings back to the earlier foundation-only host. Empty-schema teardown refuses any rule binding history. Existing stock/costing/period protections remain owned by the unchanged core services.
