# Gate 6 - compatibility matrix

Scope: coding/local release operations only; 18 Dec 2026. Gate 5C (approval/workflow extension) deferred by owner; no workflow/outbox/intercompany features. No customer release, schema or setting change authorized.

## Supported release identities

| Candidate | Manifest | Package/resource | Host / database prerequisite | Forward and rollback constraints |
|---|---|---|---|---|
| Standard | No manifest/allowlist/package, or schema 1 empty manifest if explicitly configured | No GroupABC/SampleGroup/field fixture artefacts | Current shared host; all Gate 1-5B schema for full framework acceptance, both field tables required for current SO/PO owner services | Never switch an active mandatory custom binding to absent package; acceptance must check all tenant scopes |
| GroupABC | 1, host contract 1 | Exactly one compiled reviewed GroupABC DLL; reviewed 20 page definitions; no field resource presently | Foundation/settings/rules/pages/commercial schema and SO/PO tables | Standard pages remain default unless bound. Enabled unavailable mandatory binding fails closed, never silent fallback |
| SO-only field release | 2, contract 1 | Exact embedded SO JSON digest, reviewed false-default enable setting | Gate 5A+ capable host; current host also requires PO storage | Same field identity/kind, nondecreasing behavior; changed catalogue digest requires new package version |
| PO-only field release | 3, contract 1 | Exact embedded PO JSON digest, independent false-default enable setting | Gate 5B+ capable host; both SO and PO tables | Revision-specific history retained; old host that cannot preserve/edit safely is NO-GO |
| SO + PO field release | 3, contract 1 | Both exact, independent catalogue digests and enable settings | Same as above | Same independent compatibility rules for each catalogue; no copy/migration implied |
| Gate 5A-only older host | 1/2 only, as actually built | Cannot accept schema 3 | Not a compatible rollback target for retained PO fields without independently demonstrated safe history/ownership behavior | No mixed writers |
| Foundation/earlier host | Actual historical manifest/contract only | Does not support later metadata semantics | Cannot serve active later bindings/fields safely | Do not blindly restore older package or remove additive schema |

Registry and actual published assembly attribute/name/version/hash/allowlist/resource/architecture validation are authoritative. Table count/queryability is not proof of column types, foreign keys, trigger, permissions to write, business parity or SQL acceptance. Standard hosts without schema may still route some standard pages by existing verified-absence rules; that is not acceptance of the complete current framework. Multiple packages or arbitrary plugin discovery are not supported.

## Version and compatibility decisions

- Package version identifies a reviewed release; host contract is currently 1. Prefer new package version for rebuilt changed bytes. Same-version assembly identity change requires explicit exact review; do not replace already approved binaries silently. New package approval and binding/setting version review use supported administration only.
- Rules and pages: stable ID, monotonic positive behavior version, compare document/menu/screen/component/priority/label contract. Same behavior version changed contract or assembly, and removal, require a protected release-owner record matching exact manifest hashes. A behavior bump is not a binding migration: existing enabled binding may be stale/blocked. Explicit reviewed update required.
- SO/PO fields: independent document kind and field ID, same kind forever; allocate a new ID and separate approved migration design for a kind change. No automatic migration or history rewrite. Changes in catalogue byte digest require new package version; same behavior-version contract or DLL changes/removal require review. Existing rows remember historical identity/values; removed fields may be read-only. Keep both field tables and compatible readers/writers.
- Settings: stable key, review kind/default/choices/length changes/removal; stale stored version/value may block operations. Do not change underlying DB directly.
- Offline comparator validates schema/declarations/digests/metadata compatibility, not the full host parser or DLL. Hash-bound approval record is not a digital signature. Store both manifests, exact catalogue files, binaries and review outside app/customer-writable location. Review changes even if script returns PASS; new package/definitions do not grant activation authority.

## Reproducible comparison

Compare actual previously approved release and staged new release, not two newly generated manifests for the same file. For schema 1 omit catalogue parameters. For schema 2 supply SO only. For schema 3 supply PO and SO if declared for each side. Result file must be new.

```powershell
.\scripts\extensions\Test-ExtensionRuleReleaseCompatibility.ps1 `
  -PreviousManifestPath C:\ERPDeploy\previous\extension-release.json `
  -CurrentManifestPath C:\ERPDeploy\candidate\extension-release.json `
  -ResultPath C:\ERPDeploy\candidate\compatibility-result.json
```

For reviewed changes, repeat with protected -ApprovedChangeRecordPath containing reviewer, reason (20+ characters), previousManifestSha256 and currentManifestSha256. Neither a matching record nor script PASS authorizes actual deployment. Do not fabricate a review; reject stale edits. For local self-test use a new directory:
```powershell
.\scripts\extensions\Test-ExtensionReleaseCompatibilitySelfTest.ps1 -EvidenceDirectory artifacts/gate6-compat-local
```

Local synthetic cases exercise forward schema 1/2/3, digest pinning, same behavior change, exact/stale review, kind reuse, downgrade and declared catalogue required. See evidence/gate6-compatibility.log.
