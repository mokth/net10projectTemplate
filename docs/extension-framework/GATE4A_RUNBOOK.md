# Gate 4A runbook — HOLD pending evidence review

## Local proof (only after owner authorizes SQL)
From repository root, run:
```powershell
.\docs\extension-framework\Run-Gate4A-Sql-Local.cmd
```
It uses the shared isolated scratch proof launcher for exactly one Gate 4A test; password prompted in normal Windows, no ERP configuration/customer catalog. The existing ownership-checked scratch mechanism creates a GUID catalog and drops only its own marked database. Gate 2/3/4 proof launchers remain distinct. Do not apply DDL on a live customer catalog to test.

## Future staging (NOT authorized to deploy/activate)
- Build standard and separate GroupABC with explicit CustomerGroupPackage=GroupABC. Do not deploy the SampleGroup example simultaneously. Use Test-CommercialPublishLayout.ps1 on distinct outputs. Generate protected external manifest with scripts/extensions/New-ExtensionReleaseManifest.ps1 using GroupABC.Customization.dll, wincom.group-abc, package version 1.0.0 and GroupABC.Customization/pages.json. Review artifact compatibility, hash and allowed package id. In real deployments use the deployment-owned trusted manifest storage, not app-writable customer files.
- Install previous metadata in proper order and new create-extension-pages.sql on a fresh test catalog; on the old Gate 4 schema run alter-extension-commercial-pages.sql (additive constraint upgrade, preserves PAGE rows). No seeded package/activation/binding. Do not run empty-only rollback scripts against populated metadata.
- In authorized test tenant only, sync ordinary menu XML; approve package with explicit deployment owner, activate company/branch, configure list and entry separately via AdminExtensions page bindings. For A/B/C test choose matching variant for each SO and PO list+entry; leave fourth company without binding. Choose Current branch to override, Standard page to opt out from a company binding, Reset to remove explicit current selection and inherit company. Bindings are mandatory when enabled. If an unavailable old release causes mandatory denial, restore reviewed trusted release and disable/rebind through protected administration, not direct SQL.
- Direct standard paths remain valid and route through the structural guard: /sales/sales-orders, /purchase/orders and their new/edit/view/revise/copy suffixes; custom paths are /extensions/commercial/wincom.group-abc/{pageId} plus corresponding mode/no/revision. Standard AppNavigation prefixes the configured app base path. Validate real deep links, returnUrl and back/refresh. No changes to standard API endpoints or document service actions.
- Verify mandatory deny, unauthorized/cross-company direct URLs, stale rowversions, exact branch override, revoked page while open, security and menu permissions, no business call until authorized. Test all save/approval/revision/cancel/close/attach workflows through unchanged service paths. Complete full stock/quantity, costing, stock and posted history regression and independent review. See GATE4A_RESULT.md.

Stop at Gate 4A. Gate 4B needs explicit independent approval and parity matrix; Gate 5/6 and intercompany remain held.
