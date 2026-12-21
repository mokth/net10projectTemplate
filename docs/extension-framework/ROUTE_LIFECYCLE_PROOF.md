# Gate 0 routing and lifecycle proof

## Current source finding: production extension guard NOT IMPLEMENTED

`PageBase.OnInitializedAsync:30-35` calls virtual OnPageInitializedAsync without central extension authority. SO entry OnParametersSetAsync:256 sets `_loadedKey` then LoadAsync:266; PO entry OnParametersSetAsync:216 sets key, loads antiforgery token and LoadAsync:227. SO and PO lists construct data source and request compact previews in OnPageInitializedAsync. Child MenuAuthorize authorizes only while it renders; it also caches `_checkedMenuCode` and skips recheck when menu code stays the same. It cannot prevent prior parent initializers/lookups or prove revocation on stale circuit.

Current Router/AuthorizeRouteView still provides normal ErpAccess access. This finding does not assert that every denied user can read every business document: individual services retain their own permission/tenant checks. It specifically proves there is NO extension-specific pre-load entitlement boundary yet. Do not substitute general RBAC for package/company/page binding.

## Prototype boundary

Sealed host-owned GuardedOutlet receives RouteData and renders the child only when the fixed fixture entitlement permits its registered company. Real HtmlRenderer component lifecycle checks count child initialization: unauthorized foreign company/revoked/branch-denied => zero reads. HTTP SSR probes use actual RCL endpoints plus both endpoint AddAdditionalAssemblies and Router.AdditionalAssemblies. No production page is inherited, copied or loaded.

This is a structural feasibility proof only: fixture entitlement is synchronous/in-memory, has no real user/ADMIN claims or SQL binding provider, and pages have no business service. Matching by known fixture type name is NOT a production page registry. Production needs descriptor/type identity, fresh async authority resolution, and prevention of old children rendering while async checks await, plus generation cancellation under overlapping navigations.

## Direct link inventory and required route parity

Full matched navigation calls: `evidence/navigation.csv` (499 source rows at collection); lifecycle candidates: `evidence/lifecycle.csv`. Declared @page routes and SO/PO literal references are also collected in `evidence/routes.csv` and `evidence/so-po-links.csv`. Inventories are source text, not proof of runtime reachability or exhaustive dynamic URL evaluation.

| Flow | Existing literal targets / callers to retain |
|---|---|
| SO list/new/edit/view/revise | `/sales/sales-orders`; `/sales/sales-orders/{mode}/{SoNo}`; historical `/view/{SoNo}/{CustRel}`; SaSoList rows/actions |
| Quote conversion/result view | SaQt.razor.cs:1364 directly opens `/sales/sales-orders/view/{ConvertedSoNo}` |
| SO save/edit/revision/back | SaSo.razor.cs:1433,1492,1495,1501; preserve mode, escaped number, revision |
| Downstream SO actions | DO new `?sourceSo=` at SaSo.razor.cs:1472 and DR view:1490; leave protected service behavior unchanged |
| PO list/new/edit/view/copy/revise | `/purchase/orders/{mode}/{PoNo}`; historical `/view/{PoNo}/{PoRelNo}`; PoOrderList:165,212,219,397,411 |
| PO save/revision/edit/back | PoOrder.razor.cs:929,946,950-951,1032,1039; DocumentReturnNavigation on edit |
| Inquiry/report/return | DocumentReturnNavigation allowlists inquiry prefixes; AppNavigation.Resolve adds /erpweb base path; do not weaken open-redirect restrictions |

NavigationService is sidebar projection only. AppNavigation currently makes paths base-safe but does not resolve company bindings. Future host-provided route resolver must cover all relevant standard list/entry links and guarded standard URL redirects without mutating global MenuCache or DB Menu.Route. Unknown mandatory binding fails closed, never reroutes to a more permissive standard page. Preserve returnUrl, source IDs, mode/revision, encoded document number, query/fragment and app base; exclude external URLs. Verify redirect target identity to prevent custom -> standard -> custom loops.

## Still required (NOT RUN)

Actual ERP SSR and interactive SignalR redirect/NavigationException behavior; browser refresh/back/deep links; reused circuit and mid-circuit revoke; grid callbacks and attachment/e-invoice initialization; role/ADMIN matrix; malformed mandatory registry; zero actual business reads on all denied standard and custom routes; root and IIS /erpweb with real DevExpress assets. Prototype HTTP status/body and HtmlRenderer alone do not satisfy these acceptance criteria. Gate 0 remains ON HOLD.

## Local-development continuation - 15 December 2026

Owner selected local development. The isolated prototype now includes an async fail-closed route outlet, stale-generation protection, prerender data transfer and in-circuit revocation/action controls. All 25 component checks and 34 fresh publish/HTTP probes pass. Real-browser checks are pending: Chrome cannot reach servers launched inside the restricted agent, so Run-Gate0-Web-Local.cmd starts the same loopback fixture in normal Windows. See [LOCAL_DEVELOPMENT_BROWSER_PROOF.md](LOCAL_DEVELOPMENT_BROWSER_PROOF.md). No production files were changed; IIS is not marked passed.
