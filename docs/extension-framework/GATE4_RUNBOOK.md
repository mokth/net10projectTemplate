# Gate 4 runbook - coding checkpoint, NOT release authorization

## Local evidence only
The default owner-directed status is SQL/browser/IIS and customer activation HOLD. The commands below are for a later explicitly authorized evidence run. Do not execute DDL on an ERP/customer database to obtain evidence.

From repository root:
```powershell
.\docs\extension-framework\Run-Gate4-Sql-Local.cmd
```
This calls the shared Gate 3/4 proof launcher with -Gate 4, securely requests the local SQL login password, builds tests and executes exactly one Gate 4 real SQL test. The name prefix is historical Gate3_Extension_<GUID>; all catalogs are fresh and separately marked. The test uses the real Gate 4 DDL twice, MenuSync and audited retirement; cleanup verifies the exact database identity and ownership marker. The launcher fails zero discovered, skipped or failed tests. Evidence: evidence/gate4-local-sql-*/gate4-sql.trx. Default instance .\SQLEXPRESS, user sa; pass -Server or -UserId where required. Never put the password into chat or give a customer catalog. Run the separate Gate 3 command for its four proofs. Gate 2 has its own launcher.

## Future deployment preparation (not authorized)
- Standard ERP metadata and existing Menu table, then create-extension-foundation.sql, create-extension-settings.sql, create-extension-rule-bindings.sql if rules required, and create-extension-pages.sql. Apply to a fresh authorized test catalog first. Nothing seeds extension ownership or company binding during DDL. Do not use rollback scripts on populated tables.
- Build Standard and SampleGroup into distinct directories, verify Test-ExtensionPublishLayout.ps1. Create the trusted SampleGroup manifest with New-ExtensionReleaseManifest.ps1 including -SettingDefinitionsPath, -RuleDefinitionsPath, -PageDefinitionsPath (SampleGroup/pages.json). Protect manifest outside app-writable directories. Review compatibility against prior release. No manifest supplied by untrusted tenants, no dynamic plugin loading.
- Sync trusted extension menu definitions; menu ownership and access rights do not themselves enable every tenant. With authorized company/branch and privileged release administration, register/approve release, explicitly activate the package at the intended scope, and set the exact PAGE binding via protected IExtensionPageBindingAdministration API with rowversion. No customer binding UI currently; this is an API seam for subsequent work, NOT a manual direct-DB UPDATE recipe.
- Validate real tenant access, route guard and menu RBAC, denial for another tenant/admin, exact-branch overrides and revoke, prior release compatibility and retained history. A blank/missing/incompatible binding denies. Standard pages remain unchanged; standard menus must not be remapped in this gate.
- Complete actual browser, IIS, SQL and independent evidence review before any activation. Do not start Gate 4A or later gates solely because code compiles.

See GATE4_RESULT.md and RESUME_CHECKPOINT.md.
