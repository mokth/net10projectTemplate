# Gate 4 - extension menu and structural page guard result
Date: 18 December 2026 (Malaysia). Local main working tree, not committed.

**Coding delivered for the standalone Gate 4 primitives. Acceptance remains ON HOLD.** The owner explicitly authorized continuing Gate 4 coding while holding SQL Server, browser, IIS acceptance and customer activation. This is not sign-off to deploy, enable a package, bind a customer, or start Gate 4A.

## Implemented scope

- Trusted release descriptors and compile-time marker: `ExtensionPages.cs`, `ExtensionPageCatalogue.cs`, `ExtensionReleaseManifest.cs`, `ExtensionPackageRegistry.cs`, `ExtensionServiceCollectionExtensions.cs`. A descriptor resolves a public non-routed marked component in the integrity-checked, host-referenced assembly with an exact behavior version. Includes uniqueness, reserved menu namespace, and release compatibility checks. Existing architecture rejection of arbitrary RCL routes is preserved.
- Additive metadata: `AdExtensionMenuOwnership` (menu FK, unique package/definition identity and package version) and `AdCompanyPageBinding` (company/branch/menu/screen key, behavior version, enabled state, rowversion) in Model; manual `scripts/create-extension-pages.sql` and guarded empty-only rollback. No ERP catalog was updated. PAGE is the only supported screen kind today. LIST/ENTRY/MENU_VISIBILITY and standard-route binding are future Gate 4A, not implied by this table.
- Menu sync: `MenuSyncService` merges trusted root extension menu leaves with the existing XML definitions, guards namespace ownership, prevents claiming unowned menu collisions, retains active owned menus and their IDs/permissions across repeated sync, disables retired menus without removing ownership/history. Menu metadata mutation is transactional, versioned/audited and serialized on SQL Server; cache invalidation is after commit. Standard no-package deployment still starts and syncs without extension tables when there are no retired namespaced rows.
- `NavigationService` uses the entitlement guard for namespaced menus even for ADMIN/AlwaysVisible; route projection is from trusted descriptor, never a modified cached global route. `MenuCache` freezes its tree. Existing standard menu and procurement sourcing checks remain.
- `ExtensionPageEntitlement` rechecks authenticated user, password/security state, ErpAccess, trusted tenant/claims, enabled pinned package, exact or wildcard company/branch binding (exact wins), active owned menu/route/version, refreshed menu access and current global/company versions. Outages and mismatches deny. Protected binding administration reuses the existing admin/audit/transaction/rowversion service; no binding activation UI or seeded binding.
- Host `ExtensionOutlet.razor` owns /extensions/{extensionId}/{pageId}. Until authorization resolves positively the child is not constructed, even during asynchronous checks. Generation/cancellation guards discard late results; explicit access recheck removes the existing child before resolving again. Both host endpoint and Blazor router use registry-sourced additional assemblies. The sample group contains only a no-data/no-action demonstration component (NoOpPanel); no real customer screen.
- Release tooling supports page definitions, detects behavior-version downgrade or unreviewed same-version changes/removal; CI layout and startup proofs extended. Default publish excludes SampleGroup. No arbitrary DLL loading or raw configurable route/component text from DB.

Design decisions: use a **host-owned verified routing wrapper**, rather than relaxing the RCL route ban, and a PAGE-only tenant binding now so standalone pages cannot become visible on package activation alone. Custom standard SO/PO list/entry routing and its richer binding schema wait for Gate 4A. Extension-owned menu leaves have a reserved EXT_ prefix and root placement; nesting/standard menu overrides are not introduced here.

## Verified in this coding session

| Test / check | Result | Evidence under evidence/ |
|---|---|---|
| Release solution build | PASS, 0 errors, 383 warnings | gate4-build-final.log |
| Focused extension/SO/quote/PO/sourcing/registration/navigation tests | 262 passed, 0 failed, 6 skipped, 268 total | gate4-final-tests.log; gate4-final-tests/gate4-focused.trx |
| Gate 4 targeted tests | 9 passing; 1 real SQL test skipped | same TRX, ExtensionGate4Tests / ExtensionGate4SqlTests |
| Publish standard vs SampleGroup | PASS; sample DLL, CSS, assets and dependency isolation; shared Core/Model/UI/Host/Abstractions byte-identical | gate4-publish-layout.json |
| Trusted release process startup | 6/6 passed, includes absent metadata standard startup, missing/wrong manifest, unavailable package, behavior version mismatch | gate4-startup-result.json |
| Published-host loopback static HTTP files | 2/2 passed, root and /erpweb (200 text/css, exact bytes) | gate4-static-result.json |
| Release compatibility | identical manifest passes; changed page label without behavior-version bump rejected absent review | gate4-release-compatibility.json |
| Restore default (standard) build after publish | PASS, 0 errors; dependency manifest excludes SampleGroup | gate4-restore-standard-build.log |
| SQL launcher PowerShell syntax | PASS; execution deferred | Run-Gate4-Sql-Local.cmd and shared PowerShell launcher |

Gate 4 unit/SQLite/component tests cover menu preservation/retirement, namespace collision, ordinary zero-package schema absence, company and branch isolation/disable, fresh revocation, forced-password/security outage, retired or incompatible definitions, descriptor/reflection checks, no child construction on deny/pending, and stale-cache trusted route projection. The guarded render probe is a component-level test, not an authenticated browser/circuit integration test. Local HTTP proof only retrieves static CSS; no browser, SQL or IIS access.

## Acceptance hold / next steps

1. Gate 2 SQL metadata test plus Gate 3's four actual SQL proofs and Gate 4's single actual SQL proof remain unexecuted by this agent. The last six skips are not passes. See GATE3_RUNBOOK.md and GATE4_RUNBOOK.md. Use only explicitly authorized fresh local scratch databases; no customer or production data.
2. Independently review route lifecycle and run actual authenticated routing/circuits in real browser: unauthorized direct URL zero data/service calls, pending state, SSR + interactive load, branch/company switching, expired/revoked entitlement, deep links and back/refresh. Actual IIS /erpweb verification remains deferred. Do not infer this from HTTP CSS or HtmlRenderer alone.
3. Gate 4A must supply action-level fresh authorization before every customer-page data/action callback, not assume the displayed child is a continuing authority. Current demonstration is no-op; no continuous polling/revocation guarantee is claimed.
4. Existing Gate 3 commercial SQL limitations (including full sourcing/approval, CJ, attachments and full costing regression) remain documented in RESUME_CHECKPOINT.md. Full regression and independent review remain outstanding.
5. Only after review and separate owner instruction start Gate 4A (GroupABC variants of standard SO/PO, deeper central redirects/binding/admin and parity proofs). Gate 4B writable invoices, Gates 5/6 and intercompany not started.

No change in this continuation to costing/FIFO/CostLayer, stock/balance/WIP, business transaction POST/ROLLBACK, closed/future-period guards, or accounting logic. Gate 4 production changes are metadata/extension host/menu/navigation/routing only. Gate 3 continuation changes were proof/test-only. Existing unrelated uncommitted work is preserved. No schema application, activation, customer deployment, commit, or push.
