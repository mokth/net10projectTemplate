# PRODUCTIONV2 — CUSTOMER EXTENSION FRAMEWORK
## Repository-grounded AI Coding Agent Implementation Plan, v3.0 (One Customer-Group RCL, Multi-Company Page Selection + Intercompany)

**Status:** READY FOR PHASED IMPLEMENTATION SUBJECT TO GATE 0, NOT A BLANKET APPROVAL TO MODIFY POSTING/COSTING  
**Source of truth:** `mokth/net10projectTemplate`, branch `productionv2`, commit `2b348746c40055aa322bd07d3f15d46b0bd35e32`, inspected/re-checked 2026-11-06; a fresh repository verification is mandatory at every gate.  
**Target:** .NET 10 / Blazor Web App (Interactive Server) / DevExpress Blazor 26.1.4 / EF Core SQL Server / IIS.  
**Business goal:** One upgradable standard SME ERP codebase supporting per-company custom Sales, Procurement, document formats, screens, and approved business rules without forking core implementations; **separately**, support controlled multi-company order/invoice exchange between marketing, manufacturing and optionally third-company operations while keeping core posting/costing/stock protected.

> **v3 architecture correction:** A business group (e.g. Marketing Company A, Manufacturing Company B, Trading Company C) **normally uses ONE customization project/package** with `SalesOrder_CompA.razor`, `SalesOrder_CompB.razor`, `SalesOrder_CompC.razor` and corresponding `.razor.cs` files. Per-company **page binding and rule activation**, NOT separate projects/DLLs, determine what appears. Separate extension packages remain optional only for unrelated customer groups or isolated deployment needs. Original Gates 0–6 cover extensions; IC0–IC4 independently cover intercompany. New Gate 4A explicitly proves single-project A/B/C page routing, permissions and menu projection. **No transaction/costing/posting change is authorized by the UI variant requirement.**

> **Mandatory code-agent instruction:** Refresh the CURRENT `productionv2` branch/working tree immediately before every gate. The SHA above records the review baseline, not a substitute for checking current code. If code moved or was modified, update the plan's file/flow map before editing. Do not introduce a generic service-replacement facility or touch stock, costing, production, posting, rollback, or inventory history code.

---

## A. Executive architectural decision

### Adopt a **controlled, opt-in extension architecture** with three tiers

1. **Configuration-first** — reuse `AppSettingCatalogue`/`IAppSettingService`, menu permissions, and existing report/template configuration for ordinary company differences. Avoid DLLs for labels, defaults, simple required-field toggles, report mappings, and routine thresholds. The existing catalogue rejects undeclared keys; a future extension settings catalogue must register explicitly declared keys, not circumvent the core catalogue.
2. **Business-rule DLL** — server-side, trusted, versioned extension packages implement narrow immutable-context validation or controlled workflow-policy contracts. The ERP transaction service remains the **only** owner of save, numbering, allocation, posting, and rollback.
3. **UI/report module** — **one group-level Razor Class Library** can contain multiple company-specific SO, Invoice, PO and other screens plus rules and shared UI. Each screen uses a distinct registered route ID/template under `/ext/{groupId}/...` and a company-scoped *page binding*. The shared `SA_SO` / `SA_INVOICE` business menu codes may select different route presentations per company without creating duplicate menu definitions. New extension-specific actions alone need namespaced menu codes. Do not duplicate a standard `@page` template or assume a copied RCL DLL automatically deploys its CSS/JS/static assets.

**Recommendation for deployment:** the first implementation supports copying/installing *trusted server-rule DLL package artifacts* into a versioned extension directory, with explicit startup registration. For UI, first support a prebuilt/published RCL referenced in the deployment. A truly late-bound UI DLL with independently deployed assets is a separate proof-of-concept gate and may not be shipped until static assets, route discovery, rendering, and upgrades are demonstrated under IIS. Neither tier supports arbitrary unreviewed code; in-process assemblies are not sandboxed.

**Not recommended:** subclassing/replacing `SaSoService` or `PoOrderService`, customer copies of standard UI, runtime C# compilation, executing arbitrary SQL from plugins, or an extension mechanism that can suppress core validations.

---

## B. Verified repository evidence and consequences

| Verified source | Finding | Consequence for implementation |
|---|---|---|
| `ErpWeb/Program.cs` | `AddErpWebModel(connectionString)` and `AddErpWebCore(configuration)` register model/core; `MapRazorComponents<App>().AddInteractiveServerRenderMode().AddAdditionalAssemblies(typeof(UiAssemblyMarker).Assembly)` maps the standard UI. | Extension discovery/registration must be centralized in the host startup before `Build`, and additional UI assemblies passed to endpoint mapping. |
| `ErpWeb/Components/Routes.razor` | Router lists only the host and `ErpWeb.UI` assembly. | Pass the same validated extension UI assembly snapshot to the interactive `Router` (not just endpoint mapping). |
| `ErpWeb.Core/CoreServiceCollectionExtensions.cs` | `IPoPrService`, `IPoOrderService`, `ISaDoService`, `ISaInvoiceService` and others are registered directly. `SaSoService` is registered concretely and exposed as `ISaSoService` using the same scoped instance. | Do not wholesale decorate/replace services; add carefully located rule dispatch inside the existing service transaction boundaries. Preserve registration and scopes. |
| `ErpWeb.Core/Sales/SaQtService.cs` | Quotation service consumes concrete `SaSoService` for snapshot-to-SO conversion. | SO policy coverage must include this internal path; auditing only `ISaSoService.SaveNewAsync` is insufficient. |
| `ErpWeb.Core/Sales/SaSoService.cs` | SO create/update/revise work inside EF transactions with preparation, numbering, revision/rowversion rules. | Validate tenant-specific rules using canonical server-prepared data inside appropriate transaction and lock boundary; never let a plugin issue document numbers. |
| `ErpWeb.Core/Purchase/PoOrderService.cs` | PO create/update/revise are transactional; PR consumption/locking and concurrency handling are inside the service. | Rule hooks must not bypass or duplicate PR consumption and must account for revised POs. |
| `ErpWeb.Core/Purchase/PoPrService.cs` | PR create/update and work-order material PR generation use distinct paths. | Any future PR rule must cover both ordinary and generated PRs deliberately; no accidental blocking of production procurement. |
| `ErpWeb.Core/Sales/SaDoService.cs`, `SaInvoiceService.cs` | POST/ROLLBACK have per-document transaction implementations; DO post validates status, rowversion, future date, period close. | Do **not** change these POST/ROLLBACK methods in the initial customer-extension project. Plan an independent deep design review if extension hooks are requested there later. |
| `ErpWeb.Core/Menus/MenuDefinitionService.cs` and `MenuSyncService.cs` | Standard menus come from `ErpWeb/Menus/menus.xml`; `MenuSyncService` soft-disables DB menu rows absent from the XML. | Without ownership protection, customer menus will disappear after standard synchronization. Required migration/test before exposing extension menus. |
| `ErpWeb.Core/Menus/AccessRightService.cs` | Menu action rights are checked against company/user roles; ADMIN/SYSTEM_ADMIN bypasses normal grants. | Extension *entitlement/activation* must be a separate mandatory guard, including for admin users. Never rely on sidebar hiding or `MenuAuthorize` alone. |
| `ErpWeb.Core/Menus/NavigationService.cs` | Sidebar is built from active DB menus and then filtered by permissions. | Add tenant-activation filtering for extension menu codes after menu lookup; standard menus must remain unchanged. |
| `ErpWeb.UI/Components/Security/MenuAuthorize.razor.cs`, `ErpWeb.UI/Components/Pages/PageBase.cs` | Pages use `MenuAuthorize` + `[Authorize(Policy = ErpAuthPolicies.ErpAccess)]`; `AppNavigation` is base-path safe. | Extension pages must use equivalent server and page authorization, and base-path-safe navigation. |
| `ErpWeb.Core/Services/TenantScopeContext.cs` | Tenant context is normalized from trusted signed-in company/branch/location/user claims. | Resolve extension assignment from trusted context; never from client-supplied company IDs. Company/branch scopes require explicit design. |
| `ErpWeb.Core/Settings/AppSettingService.cs`, `AppSettingCatalogue.cs` | Configurable options are declaration-driven and company/branch scoped. | Reuse for standard features; extension options require a validated namespaced definition registry, avoiding unknown-setting bypass. |
| `ErpWeb.Model/Data/AppDbContext.cs` | The DbContext contains guards for immutable costing/valuation facts and production-owned writes. | Absolutely no plugin writing directly to this DbContext or ownership flags; do not change guards. In-process trust must supplement API restrictions. |
| `scripts/*.sql`, `ErpWeb.Tests/*` | SQL deployment scripts and xUnit/integration-style tests exist; no EF `Migrations/` directory was found in reviewed tree. | Use additive idempotent SQL scripts matching repository patterns and focused automated tests; avoid an unrequested EF migration overhaul. |

**Repo references:** [Program.cs](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb/Program.cs), [Routes.razor](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb/Components/Routes.razor), [CoreServiceCollectionExtensions.cs](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb.Core/CoreServiceCollectionExtensions.cs), [MenuSyncService.cs](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb.Core/Menus/MenuSyncService.cs), [SaSoService.cs](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb.Core/Sales/SaSoService.cs), [PoOrderService.cs](https://github.com/mokth/net10projectTemplate/blob/productionv2/ErpWeb.Core/Purchase/PoOrderService.cs).

---

## C. Non-negotiable boundaries

### C1. Core ownership matrix

| Domain | What extension MAY do | What it MUST NEVER do |
|---|---|---|
| SO / PO / PR | Add fail-closed validation on existing canonical fields; require configured approval through an authorized existing workflow; append custom nonfinancial metadata in a controlled transaction when that feature exists. | Replace save methods; suppress standard authorization, numbering, rowversion, revision, PR/SO allocation, transaction, or audit rules. |
| DO / Invoice / GRN / Inventory / Production | V1: read-only pages, reports, and dedicated UI links; future hooks only under separately approved gates. | Mutate posting, rollback, costing, stock/WIP balance, CostLayer, valuation, future-stock checks, closed-period checks, history or replay. |
| Pricing / Tax / Currency / LHDN e-Invoice | Display tenant-specific information or ask for extra approval; propose values only through a separately reviewed, authoritative core API. | Overwrite prices/taxes/currency totals in memory, inject unsupported tax treatment, bypass e-invoice legal validation, or directly alter persisted amounts. |
| Permissions / menus | Register distinct namespaced menus; request existing permission codes; hide when inactive. | Grant own rights, bypass tenant activation, make a standard route publicly accessible, or create undisclosed admin bypasses. |
| Reports | Choose customer report layout/template/version under existing reporting authorization. | Substitute report values for legally posted amounts or expose other tenants' data. |
| Database | Use core-approved command/metadata APIs; use separate extension-owned tables where indispensable. | Inject `AppDbContext`, arbitrary `IServiceProvider`, `SqlConnection`, transaction handles, or direct update access to protected ERP tables as part of the public plugin SDK. |

**Security reality:** SDK interface restrictions do *not* technically sandbox an in-process managed DLL. Installation must be restricted to trusted first-party/company-vetted assemblies, audited, hash/signature verified, and code-reviewed. Third-party/untrusted extension execution requires an out-of-process service with explicit API and isolation; not part of v1.

### C2. Invariants to preserve

- No extension shall alter normal results when none is enabled: same quantities, prices, taxes, defaults, numbering, statuses, transactions, and stock/CostLayer/valuation rows.
- Standard business checks **always** run; custom validators may only add requirements/rejections, not declare a failing core transaction valid.
- Extension execution must be the same for UI, API, background, quotation conversion, import, and service-to-service calls that arrive at the same owning business mutation (subject to documented scenario-specific rules).
- Preserve transaction boundaries. For state-sensitive rules, evaluate after current-document locks and standard normalization and **before** the commit within the same existing transaction. Never perform network calls there.
- For `POST`/`ROLLBACK`, no new extension hooks in the initial implementation. Any future hook needs separate posting/rollback ownership proof and source transaction tests.
- No weakening of company/branch isolation, permissions, auditing, period/month-end, future-date, concurrency, duplicates, partial-document rules, or document revision ownership.
- A missing, invalid, or throwing **enabled mandatory** business-rule package must block affected mutations with a friendly error and correlation ID; it must never silently revert to standard validation. Unaffected tenants remain functional.

---

## D. Target architecture and specific projects

```text
ErpWeb/                         # existing ASP.NET host and startup
ErpWeb.Core/                    # existing owning transactions
ErpWeb.Model/                   # existing DB/entities
ErpWeb.UI/                      # existing standard pages
ErpWeb.Report/                  # existing reporting
ErpWeb.Tests/                   # existing test project

ErpWeb.Extensions.Abstractions/  # NEW: versioned DTOs and narrow validation/UI contracts
ErpWeb.Extensions.Host/          # NEW: trusted package loader, manifest validation,
                                 # activation registry, dispatcher, health/audit
ErpWeb.Extensions.SampleRules/   # NEW: deterministic test/demo extension, not customer-specific
ErpWeb.Extensions.SampleUI/      # NEW LATER: RCL test fixture (published with host)

CustomerExtensions/                # owned group customization solution/repo; NOT 3 projects
  GroupABC.Customization/           # ONE Microsoft.NET.Sdk.Razor (RCL) project / published DLL
    Sales/
      SalesOrder_CompA.razor
      SalesOrder_CompA.razor.cs
      SalesOrder_CompB.razor
      SalesOrder_CompB.razor.cs
      SalesOrder_CompC.razor
      SalesOrder_CompC.razor.cs
      SalesInvoice_CompA.razor
      SalesInvoice_CompA.razor.cs
      SalesInvoice_CompB.razor
      SalesInvoice_CompB.razor.cs
    Purchase/
      PurchaseOrder_CompA.razor
      PurchaseOrder_CompA.razor.cs
    Rules/                          # tenant-keyed optional validators, same assembly/package
    Components/                     # shared pickers, form/grid, action/navigation components
    GroupCustomizationRegistration.cs  # page IDs, types, route templates, rule declarations
    wwwroot/                        # bundled and published with host, if used
```

**One group customization project is the DEFAULT.** Splitting `Rules`, `UI` and `Reports` into separate group projects is OPTIONAL for build/deployment concerns; it must never be required simply because a group has three companies. The single RCL may contain C# business rule implementations as well as `.razor`/`.razor.cs` UI. Standard ERP services remain authoritative.

**Dependency direction:** `Extensions.Abstractions` must not depend on `ErpWeb.Core`, `ErpWeb.Model`, or `ErpWeb.UI`. It may use stable BCL types and, only if necessary for UI contracts, framework components explicitly agreed in an ABI revision. `Extensions.Host` depends on the abstractions; the host wires it. Standard domain services need only the dispatcher interface, never a customer package. Make sure no circular project references are introduced. Avoid service-locator registration or broadly exposing `IServiceProvider` to plugins.

### D1. Contracts (illustrative; refine in Gate 0)

```csharp
public interface IErpBusinessRule
{
    string RuleId { get; }
    string DocumentType { get; }       // e.g. SO, PO
    ExtensionAction Action { get; }    // e.g. BeforeCreate, BeforeUpdate, BeforeRevise
    Task<ExtensionValidationResult> ValidateAsync(
        ExtensionDocumentSnapshot snapshot,
        CancellationToken cancellationToken);
}

public sealed record ExtensionDocumentSnapshot(
    string CompanyCode,
    string BranchCode,
    string DocumentType,
    ExtensionAction Action,
    string? DocumentNo,
    long? Revision,
    DateTime DocumentDate,
    IReadOnlyDictionary<string,string?> Fields,
    IReadOnlyList<ExtensionLineSnapshot> Lines);

public sealed record ExtensionValidationResult(
    IReadOnlyDictionary<string, string> FieldErrors);
```

**Do not implement this as a mutable generic `Dictionary<string,object>` with privileged entity handles.** Instead use immutable, explicit, versioned typed snapshots for each supported document where practical (`SalesOrderValidationContext`, `PurchaseOrderValidationContext`), including only approved necessary fields. Generic display above is only a design sketch. Never include hidden costs/customer confidential data unless contract and permission specifically authorize disclosure. Do not give validators `DbContext`, mutable EF entities, or a DB connection.

**Rule dispatcher requirements:**
- Takes the trusted tenant scope, action, document type, normalized server fields, optional current-state version; resolves the **installed + compatible + assigned + enabled** packages. Default is zero rules.
- Orders enabled rules deterministically by registered priority then namespaced rule ID; validate duplicates/unknown actions/dependencies at startup.
- Executes all required rules or stops deterministically on first fatal error; normalizes error keys/messages to the repository validation summary pattern.
- Treats cancellation/timeouts/errors as hard rejection of affected mutations with safe user-facing text, never as approval.
- Tracks extension ID, version, tenant, action, duration, outcome, correlation ID; do not log personally identifying record contents/secrets.
- Captures extension activation/version **consistently per operation**. A concurrent activation change cannot switch the validator list halfway through a transaction.
- Has **no** hook allowing rule-supplied SQL, `Commit`, `Post`, `Rollback`, bypass flags, or mutation of monetary values.

### D2. Package manifest and loading

Manifest fields: `id`, `version`, `contractVersion`, `supportedHostVersionRange`, `targetFramework`, `entryAssembly`, `entryType`, `capabilities`, `requiredPermissions`, `optionalDependencies`, `packageHash/signature`, `publisher`, `migrationSet`, `publishedAssetsDescriptor` (UI only). Validate all IDs, paths, duplicate capabilities, and version ranges. Reserve namespace pattern e.g. `WINCOM.CUSTOMERABC` (customer IDs not automatically equal to tenant IDs).

**Deployment:** `Extensions/{extensionId}/{version}/...` in a locked-down **non-wwwroot** directory; install an atomic complete folder then activate through a manifest/DB change. Do not load files from user-controlled paths or scan recursively for arbitrary DLLs. IIS app pool identity needs read-only package access, never write access to production plugin folders. Apply package hash/publisher allowlist validation before activation. Keep previous package for rollback, plus a documented safe restart/app pool procedure.

Start with a **static registration/validated startup-loaded DLL** as the conservative path. If `AssemblyLoadContext` + `AssemblyDependencyResolver` is used for independent dependency loading, ensure all host abstractions/framework shared types resolve to the host's default context, not copies; pin and test dependency conflicts. Do not promise unload/hot-replace of live Blazor component assemblies. Startup scans should be bounded, and unsupported assemblies must not crash unrelated tenants. A package marked required for a tenant must fail closed on tenant actions if it cannot load.

---

## E. DB and entity design (minimal, additive only)

**Gate 0 determines whether any of these can reuse an existing configuration entity.** Prefer a small extension registry schema; no changes to SO/PO/PR/DO/Invoice/CostLayer/IvBalLoc/production tables. Do not modify current entity columns to support customer options.

Proposed additive tables using existing naming/audit conventions, to be confirmed against actual `AppDbContext` configurations:

1. `AdExtensionPackage`: `ExtensionId` (unique namespaced), `Version`, `ManifestHash`, `HostContractVersion`, `InstalledUtc`, `InstalledBy`, `PackageStatus` (Approved/Disabled/Incompatible), `InstallPath` (safe relative path), `RowVersion`. Key `(ExtensionId, Version)`; no secrets in table.
2. `AdExtensionActivation`: `CompanyCode`, optional `BranchCode` (explicit ALL-branch representation, no ambiguous nullable uniqueness), `ExtensionId`, `Version`, `IsEnabled`, `SettingsVersion`, `UpdatedUtc`, `UpdatedBy`, `RowVersion`. Unique `(CompanyCode, BranchScope, ExtensionId)`; validate company/branch exists and selected package installed/approved.
3. `AdExtensionSetting`: scoped by company/branch and extension/setting key; declared type/default/allowed values reside in code/manifest contracts. Store validated values only. Enforce unique keys and owner-only updates; sensitive credentials not stored as plaintext. Alternatively reuse the existing `AppSettingCatalogue` only if dynamic registered definitions can coexist without changing current static resolution semantics.
4. `AdExtensionMenuOwnership` (only when plugin menus are introduced): `MenuId`, `ExtensionId`, `Version`, `SourceDefinitionId`, `InstalledUtc`. Unique menu ownership and namespaced codes; do not overload standard `dbo.Menu` records without provenance.
5. `AdExtensionOperationAudit`: `AuditId`, scope/user, package/version/action, event time, outcome, correlation ID, safe reason code, who changed activation/settings; immutable and indexed by tenant/time.

**Schema restrictions:** SQL scripts `scripts/init-extension-*.sql` and `scripts/alter-extension-*.sql` must be repeatable/idempotent, with checked unique indexes, FK constraints and `rowversion` where needed. Follow existing SQL schema style/EF configuration naming. No automatic arbitrary plugin DDL at application startup. Extension-specific schema changes require a centrally reviewed SQL migration, backup/rollback instruction and customer compatibility matrix. Tenant isolation enforced in every query and update, even where the package/manifest itself is host-global.

**Customer custom fields:** OUT OF EARLY PHASES. If needed later, create a separately reviewed metadata/value model covering SO/PO document revision and line identity (`SaSo.CustRel`, `PoOrder.PoRelNo`, exact line key), data type, length, required rules, retention, search/index scope, and transaction-coupled saving. Do not invent `UserField1` columns in standard entities and do not use an unbounded EAV table for financial calculations. Preserve historical revision values, immutability and audit.

---

## F. Changes to existing code — narrow file map

| File / location | Allowed surgical change | Explicitly forbidden |
|---|---|---|
| `ErpWeb/Program.cs` | One extension bootstrap registration before `builder.Build`, one validated assembly list provided to route/endpoint mapping; optionally guarded admin endpoints after host authorization. | Rearranging current authentication, cookie/DataProtection, tenancy, rate limiter, or stock/export endpoint semantics. |
| `ErpWeb/Components/Routes.razor` | Extend `AdditionalAssemblies` from a central immutable registry with validated UI assemblies, preserving `UiAssemblyMarker`. | Replacing the router, default layout, auth checks, existing routes, or creating ambiguous route precedence. |
| `ErpWeb.Core/CoreServiceCollectionExtensions.cs` | Register one scoped extension-dispatcher interface or bootstrap at host level without replacing any existing services. | Rewriting `ISaSoService`, `SaSoService`, `IPoOrderService`, `ISaDoService`, `ISaInvoiceService`, posting DI mappings. |
| `ErpWeb.Core/Sales/SaSoService.cs` | Later phase: a **single** rule-dispatch seam at each proven canonical transaction mutation boundary, or shared private entry boundary if all paths use it. | Editing pricing/tax/numbering/status/revision/allocations/transactions or calling extension after commit for mandatory checks. |
| `ErpWeb.Core/Purchase/PoOrderService.cs` | Later phase: a rule-dispatch seam at create, update, revise AFTER canonical validation/locking and BEFORE commit. | Changing PR consumption, `UPDLOCK` behavior, quantities, supplier linkage, rounding or concurrent revision mechanics. |
| `ErpWeb.Core/Purchase/PoPrService.cs` | No change in initial two-document pilot; audit all create paths for later gate. | Altering work-order material PR creation. |
| `ErpWeb.Core/Menus/MenuSyncService.cs` | Add explicit extension-menu ownership preservation with tests; standard menus retain current authoritative XML lifecycle. | Disabling legitimate extension menus when standard XML sync runs; exempting arbitrary DB menus from cleanup. |
| `ErpWeb.Core/Menus/NavigationService.cs` + access guard | Tenant activation check in addition to existing RBAC for extension menus; std menu behavior unchanged. | Treating hidden menus as authorization or weakening `ADMIN` security requirements. |
| `ErpWeb.UI/Components/Security/MenuAuthorize.*`, `PageBase.cs` | Prefer NO changes; use existing components in compiled customer UI. If a shared guard is needed, implement one minimal central seam. | Removing authorization on any existing page. |
| `ErpWeb.Model/Data/AppDbContext.cs` | Add only new extension-owned entity configurations if approved. | Changing existing `SaveChanges` guards, costing/production entity mappings or DbSets. |
| `ErpWeb.UI/Sales/Transactions/SaSo.razor` + `PoOrder.razor` | Late phase: bounded extension component slot in existing header/footer or a side panel after standard permissions and standard document state. | Copying pages, introducing alternative Save/Post buttons, or altering entry field calculations. |
| `ErpWeb/Components/App.razor` | Late phase: validated published RCL styles/assets if genuinely needed, preserving `AppBasePath`. | Runtime JS/CSS injection from unknown packages. |
| `ErpWeb.Tests/` | Add focused host, menu, activation, policy, UI route, SQL and regression tests. | Disabling or rewriting existing regression tests. |

**Additional caller audit mandatory:** test direct concrete `SaSoService` use in `SaQtService`, import/quote conversion, list action, any HTTP endpoints/background jobs and future service-to-service callers. A UI-only validation is not sufficient. Record actual call graph in Gate 0 evidence; do not assume every workflow invokes `SaveNewAsync`.

---

## G. Phased implementation and mandatory gates

### GATE 0 — Evidence and contract design (**NO production code changes**)

1. Pull/check current branch, record SHA and working-tree status. Enumerate all services, constructors, DI paths, current SO/PO methods, approval handling and call sites; record exact entry points for `SaveNew`, `Update`, `Revise`, Quote→SO, Copy, imports and any async/background path.
2. Produce annotated transaction-flow sequence maps for SO and PO: UI/API → authorization → prepared normalization → locking/rowversion → numbering/allocation/PR consumption → `SaveChanges` → commit → downstream use. Identify exact safe *read-only validation* insertion location(s). Identify revalidation needed if rules use mutable external state.
3. Trace menu sync, roles, access, ADMIN bypass, company-scoped menu filtering and cache; demonstrate how extension menus could otherwise be disabled after standard XML sync.
4. Decide v1 activation scope (company mandatory; branch optional only if behavior and uniqueness are specified); determine if hosting is a single shared process or multiple deployments. Confirm DB connection/tenancy; don't assume one DB per company.
5. Inventory existing settings and reports to avoid duplicate configuration mechanisms. Select which customization examples are config-only versus a compiled rule versus RCL.
6. Make a compile-only PoC of (a) trusted startup business-rule DLL loading with shared contract assembly, (b) RCL route from both server endpoint + interactive Router, (c) published static assets under site root AND IIS `/erpweb` sub-path. If RCL copy-only cannot be made supportable, **keep UI build-time referenced/published**, document that explicitly, and do not block business-rule architecture.
7. Write a one-page threat model (malicious DLL, tenant crossover, admin bypass, route collisions, plugin failure, incompatible dependencies, remote DB writes). Define SDK contract versioning policy.

**Exit evidence:** `docs/extension-framework/GATE0_EVIDENCE.md` with commit SHA, verified source locations, call graph, chosen package format, RCL asset decision, DB delta list and test fixtures. **STOP** if the pilot rule cannot be placed within the owning transaction without changing stock/costing/allocations. No premature approval.

### GATE 1 — Foundation / no rule execution in business transactions

1. Add `ErpWeb.Extensions.Abstractions` stable interfaces, versioned DTOs, validation result taxonomy and explicit capabilities.
2. Add `ErpWeb.Extensions.Host`: manifest parser/validator, bounded directory loader, package/version resolver, deterministic registry, startup health diagnostics, tenant activation resolver, rule execution telemetry. No mutable domain entities exposed.
3. Register in `Program.cs` in a small one-call bootstrap; use a default empty registry that has zero overhead/side effects for installations with no extensions.
4. Add additive SQL/EF entities for package, activation and audit only **if needed** for gate; avoid introducing admin settings/menu/custom-field tables before necessary.
5. Create a sample **no-op** rules DLL package, load at startup, prove correct ABI binding without copying host contract DLL into plugin load context.
6. Test missing/invalid manifest, hash mismatch, unsupported framework/host version, duplicate ID/rule, missing dependency, load exception, directory traversal, invalid/untrusted publisher, startup with no extensions.

**Gate 1 pass:** Standard ERP functional tests pass with no extensions enabled; sample registered but inactive in all companies; no mutation of SO/PO/stock/ledger; package is traceable by version and hash. Existing service constructors and registrations unchanged.

### GATE 2 — Tenant activation and support-friendly management

1. Implement `AdExtensionActivation` + typed setting configuration (only declared keys). Company/branch rules explicit; no unscoped fallback on invalid tenant claims. Optional branch-level assignment must not allow one branch to activate an unapproved company package.
2. Backend endpoints must enforce the existing ERP access policy plus a separate **system package-management authority** for installation; *company administrators* may only enable/configure **already approved** packages for their company if assigned the dedicated right. Authorization must be enforced server-side, not solely by hidden buttons.
3. Build compact `Extension Management` page using existing DevExpress form/grid styling, proper field widths, toolbar alignment, lookups for package/version/company/branch, visible status, version, description, compatibility, dependencies, and "How to use" information.
4. Distinguish `Installed`, `Approved`, `Enabled for company`, `Incompatible`, `Faulted`, `Disabled`. Provide safe enable/disable with confirmation, nontechnical error messages, read-only diagnostics, and audit history. No arbitrary DLL upload button for ordinary support staff.
5. Activation/settings changes use rowversion check, validated values, audit and reliable multi-node cache invalidation/TTL. For an operation already underway, use a consistent activation snapshot; do not change the applicable validator mid-save.
6. Test two companies sharing one host: A enabled, B disabled; different branches; fake company IDs in querystrings; ADMIN/SYSTEM_ADMIN bypass handling; activation removed during save; missing enabled assembly after restart; package rollback version.

**Gate 2 pass:** Support staff can view/assign/enable authorized options but cannot upload executable assemblies or disable standard security. Standard tenants with no extension remain identical.

### GATE 3 — Sales Order / Purchase Order validation pilot (only approved core seams)

**Pilot examples chosen for minimal financial risk:**
- Customer A (manufacturing): require existing department/project/order-reference data on an SO when business criteria match. Use current canonical SO request fields only; do not create a new master-data field in this gate.
- Customer B (trading): require a supplier-specific PO reference/remark or an additional approval condition on draft PO based on existing canonical data; if no existing safe approval integration is present, **implement validation-only** and defer approval workflow to a separate design.

Steps:
1. Add scoped `IExtensionValidationDispatcher` to the standard service through DI without altering existing service registrations or concrete `SaSoService` sharing with `SaQtService`.
2. Implement one small helper for document context projection per document type from already server-validated fields. A rule output may reject with field errors but must never change canonical request, EF tracked entities, stored amounts, document status, or numbering.
3. Insert dispatcher at **every relevant canonical mutation path** after current core permissions and transaction-scope checks. For edit/revise, validate against locked/current revision; for create, before numbering if safe, or before commit after core validation, ensuring no leaked numbering or side effects on rejection. Inspect the actual service flow before selecting exact location.
4. Preserve entire existing SQL transaction boundary. No new standalone DbContext in rule; no network IO, calls to procurement/sales APIs or other transactions. If a rule requires dynamic database facts, introduce a *host-owned prevalidated read-only fact resolver* inside the same transaction, not arbitrary plugin SQL; review consistency/locks.
5. Ensure `SaQtService` Quote→SO creates/validates through the same core SO rule seam. Decide and test rule behavior for auto-generated SOs explicitly; do not silently bypass. Check additional hidden caller paths before releasing.
6. Return field-level errors in existing `SdValidationSummary` / `ValidationMessageFormat` style and professional user-friendly wording: "Project is required for this customer" rather than technical plugin trace. Log technical details and correlation ID server-side.
7. A package error or missing enabled rule rejects affected operation, rolls back transaction and leaves core records unchanged. If extension activation is not available during create, fail closed for affected company. An inactive tenant runs unchanged.

**Gate 3 pass:** Both pilot rules work in normal UI, service tests and alternative creation paths; SO/PO numbering, revisions, PR consumption, concurrency, amounts and downstream states are unchanged except explicit validation rejection when the customer's package is enabled. Rejection leaves no partial document, consumption, audit misinformation or numbering leak beyond existing documented numbering semantics.

### GATE 4 — Customer menus, permissions, Blazor UI

1. Implement distinct extension-menu provenance/ownership (`AdExtensionMenuOwnership`) and sync. Modify `MenuSyncService` so standard XML remains authoritative for standard codes, but extension-owned DB menu rows are not soft-disabled merely because they are not in `menus.xml`. No broad "keep unknown menus" exception.
2. Register plugin menus independently, atomically with ownership metadata. Codes and routes must be namespaced and collision-checked against all standard and installed components; default permission grants DENY until explicitly configured. Existing `PermissionCodes` and `AccessRightService` remain authority for actions.
3. Filter extension menus by tenant activation **and** normal menu permissions. Add a matching mandatory server-side entitlement check on direct route/page/API access, including admin users. A hidden sidebar alone is insufficient. Re-check current user on Blazor circuit revalidation/navigation.
4. Add the **single group RCL assembly** to both `MapRazorComponents<App>().AddAdditionalAssemblies(...)` and `Router.AdditionalAssemblies`; keep standard `UiAssemblyMarker`. Reject duplicate `@page` routes at install/startup. A/B/C are separate components **in the same assembly** and may never claim the standard route's `@page` template. Validate interactive server navigation, browser deep links and `/erpweb` deployment.
5. Prefer **component slots** in `SaSo.razor` / `PoOrder.razor` for compact custom field/notice panels. Render a restricted extension component by registry metadata after auth and activation. Do not clone those transaction pages. Slots may display additional fields, but field persistence waits for approved metadata/storage architecture; no fake "saved" inputs.
6. Make UI assets part of the supported publish artifact. Do not promise that placing `Customer.UI.dll` in `Extensions/` automatically serves `_content/...` static assets. v1 deploy using approved referenced/published RCL until a separate live-loaded asset PoC passes.
7. Test standard style (DevExpress 26.1.4), compact alignment, lookup controls, responsive desktop/tablet/mobile, list and entry state behavior, New/Edit/View/Save/Cancel transitions, permission-denied mode, unavailable plugin diagnostics, and base-path-safe URLs.

**Gate 4 pass:** Custom pages appear only for entitled customers and roles; standard navigation unaffected; menu re-sync doesn't disable plugin entries; direct URLs cannot expose another customer's plugin page; UI deploy/restart is documented and tested.

### GATE 4A — ONE GROUP PROJECT with A/B/C screen variants (mandatory for the stated use case)

1. Create exactly one example **`GroupABC.Customization`** RCL. Compile `SalesOrder_CompA.razor` and `.razor.cs`, `SalesOrder_CompB.*`, `SalesOrder_CompC.*`; optionally Company A/B Invoice and Company A PO examples. Shared DevExpress controls/styles/components are reused; do not clone core transaction services. A group-specific extension ID is stable, e.g. `WINCOM.GROUPABC`; company code is NOT extension ID.
2. Register explicit immutable `PageDescriptor` entries, keyed by namespaced stable `PageId` (`GROUPABC.SO.A`, `GROUPABC.SO.B`, `GROUPABC.SO.C`), declaring unique route templates, logical function (`SA_SO`), `ComponentType` and allowed tenant binding. Do not infer access from filenames or a URL parameter. Validate missing component, duplicate/ambiguous route, missing required mode/parameters, and an installed assembly whose components are absent from both server and client route discovery.
3. Add an additive **`AdCompanyPageBinding`** (or equivalent) keyed by `(InstanceId-or-instance-local deployment, CompanyCode, explicit BranchScope, MenuCode, ScreenKind)` to link logical `SA_SO` LIST/ENTRY, `SA_INVOICE` LIST/ENTRY etc. to registered PageIds; either require both kinds to be declared or explicitly inherit standard fallback. `PageId` must belong to an approved/active package assigned to the company. Deny unknown company/page/mode; reject conflicting bindings; no fallback if a **mandatory** custom binding is broken.
4. Update `NavigationService` projection only: the existing `SA_SO` menu code and normal permission remain; its URL becomes the selected company's list page. Preserve the standard process-wide menu cache as an immutable source. Do NOT modify the global XML or `dbo.Menu.Route` per company. Namespaced codes only for truly new group actions (e.g. `GROUPABC_SEND_PRODUCTION`). Filter extra menus by company profile/activation/role.
5. Ensure every New/Edit/View/Revise/Copy/list action, browser deep link, SO→DO navigation, intercompany trace and report return link resolves via the same **company-aware navigation service** (safe URL parameters and return URL sanitization) instead of hardcoded `/sales/sales-orders/...`. Existing standard routes remain available only under their approved compatibility/redirect policy; **no business rule may be enforced only on the custom UI**. If a requirement demands hiding/blocking the standard page, implement a tested tenant guard/redirect on that standard page; never create an identical `@page` route in the RCL. Refactoring the canonical route into one DynamicComponent gateway is a **separate optional gate** requiring broad navigation regression tests.
6. Custom pages invoke `ISaSoService`/`ISaInvoiceService`/`IPoOrderService` only; no direct `DbContext` writes or copied post/rollback. Server rule validation must cover every service entry path including Quote→SO through concrete `SaSoService` and any intercompany target draft creation. Customer-specific screen differences may not disable required server validations.
7. Prove company A gets A screen, B gets B, C gets C, fourth company gets standard; A cannot load B page via URL, forged company parameter, ADMIN bypass, browser history, stale circuit, or cached menu. Confirm empty/missing/disabled binding policy and feature disable/enable with full version audit. Cross-company document exchange is still only IC0–IC4, not created by the page binding.
8. Verify RCL publish/static assets under IIS site root and `/erpweb` subpath, plus deployment restart; bundle/version the **single** group artifact as a unit. Do NOT claim a raw Razor RCL DLL copy alone is enough for published static assets.

**Gate 4A pass:** One group project builds once; A/B/C each see their own correct menu link and routed SO screen, including New/Edit/View and direct URLs; no separate builds/projects per company; all standard service authorization/costing/posting remains unchanged; no duplicate routes, tenant leaks or integration side effects.

### GATE 5 — Optional custom data and workflows (separate approval)

1. If customers need extra SO/PO header or line fields, introduce typed field definition + value storage **only after** proving document identity, historical revisions, line-copy semantics, and tenant consistency. Integrate field save atomically with owning transaction or do not offer editable custom fields in standard entry.
2. Add configurable approval only by *integrating with the current PR/PO approval source of truth*. Trace current approval states/status transitions/role checks first; do not create a parallel state machine or bypass existing release/approval rules. Support optional customer validators that add constraints, never weaken required approval.
3. For custom workflow after save/post, use outbox events (with idempotency key, retry, audit, no duplicate side effects). Consumer must not directly adjust committed stock/costing and must handle partial failures separately.
4. Any extension affecting DO/Invoice/GRN or stock-related POST/ROLLBACK needs **a new independent deep review** covering FIFO/CostLayer/valuation, future date, closed period, partial postings, allocation, downstream invoices/returns, rollback/reversal, concurrency and audit. These changes are outside this plan's automatic permission.

**Gate 5 pass:** Custom fields/approvals (if approved) preserve version history and atomicity; reports and inquiries show correct company-scoped values. Approval design is traced to existing implementation, not duplicated.

### GATE 6 — Support operations, deployment, release compatibility

1. Package/version matrix per customer with `TestedCoreVersion`, `RequiredContractVersion`, `DevExpressVersion` where applicable, installed hash, active tenants and a documented emergency disable policy.
2. Provide admin-only package health, active extension list by company, deployment diagnostics (missing DLL, incompatible version, route collision, package fault), and last execution outcomes with safe correlation ID.
3. Support safe upgrade: stage package → integrity/compatibility validation → test environment smoke → backup metadata → coordinate all nodes → IIS restart → enable → smoke; rollback means restore previous version + reenable safely. UI packages may require full application republish, not only DLL swap.
4. Document customer customization decision tree and support SOP: "configuration / report / rule DLL / separate custom module", with screenshots/help text and responsibilities.
5. Define a support window: SDK minor versions additive; breaking contract changes require major version, migration notes, old package rejection until rebuild; never silently load incompatible DLLs.

**Gate 6 pass:** An ERP support technician can identify installed package/tenant/version and configure safe options without C#; deploying executable packages remains an IT/developer action; standard upgrades are verifiably compatible with customer packages.

---

## H. Test plan — must be automated and backed by SQL Server for transactional proof

### H1. Mandatory matrix

| Scenario | Must prove |
|---|---|
| No package installed or all disabled | Standard SO/PO/PR/DO/Invoice operations and generated documents behave byte-for-byte/effect-equivalent to baseline, including statuses, totals, allocation and numbering. |
| Company A vs Company B | A-specific rule blocks only A; B is unchanged, including after switching users/circuits, cached menus and direct endpoint access. |
| Company/branch mismatch | Forged company/branch request cannot activate or read another tenant's extension; fail closed. |
| SO New/Edit/Revise and quotation conversion | Each actual production entry path invokes the intended rule exactly once, with correct tenant, operation and current revision. |
| PO New/Edit/Revise and PR consumption | Rules never change PR remaining quantities, PO detail balances, supplier validation, concurrency or numbering. Rejected drafts leave no allocations. |
| Concurrent edit and activation change | Stale rowversion rejected by core; no partial saves; no inconsistent applied rule versions. |
| Missing/corrupt/incompatible/throwing active plugin | Affected company mutation rejected with friendly message; transaction rolled back; unrelated companies continue. |
| Multi-item/posting requests | Existing DO/Invoice per-document partial/stop semantics unchanged; no new hook may alter POST/ROLLBACK. |
| Closed period, future-dated document | Existing business rules always win; extension never bypasses core checks. |
| Stock FIFO/WAC/Standard, lot/UOM, WIP | Existing stock quantity, cost layers, valuation, production evidence and restatement remain unchanged when rule DLLs enabled. |
| Menu standard re-sync | Plugin-owned menu remains available; genuinely removed standard menu still becomes inactive; no stale permission cache. |
| Direct custom route/API | Auth + company entitlement + exact action permissions required even for admin bypass of ordinary role check. |
| RCL UI published vs raw DLL | Supported published UI scenario works on initial request and interactive navigation at `/` and `/erpweb`; unsupported drop-in UI is clearly blocked/documented. |
| DLL dependencies / upgrade / multiple nodes | Shared contract type identity, version rejection, package rollback and cluster consistency; no double registration. |
| Logs and audit | No secrets/PII payload dumps; events include package/version/tenant/action/correlation ID. |

### H2. Suggested test locations and commands

- `ErpWeb.Tests/Extensions/ExtensionManifestValidationTests.cs`
- `ErpWeb.Tests/Extensions/ExtensionActivationIsolationTests.cs`
- `ErpWeb.Tests/Extensions/ExtensionPolicyDispatcherTests.cs`
- `ErpWeb.Tests/Extensions/ExtensionMenuSyncTests.cs`
- `ErpWeb.Tests/Extensions/ExtensionUiRoutingTests.cs`
- `ErpWeb.Tests/Extensions/SqlServerExtensionTransactionTests.cs`
- Reuse existing SO, PO, procurement, menu synchronization and inventory valuation/posting regression fixture patterns; do not weaken assertions to force a pass.

Run at each gate (adjust command to current solution if moved):

```powershell
dotnet restore ErpWeb.slnx
dotnet build ErpWeb.slnx -c Release --no-restore
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build
```

Where integration tests require SQL Server, run them against a disposable test DB and provide a separate PASS/FAIL record. A build or unit-test pass does not replace real SQL locking and rollback tests. Compare snapshots/checksums or controlled row-based assertions for `IvBalLoc`, FIFO `CostLayer`, stock replay/evidence, document allocations and relevant WIP tables before and after enabled-rule scenarios.

---

## I. Installation, UX and permissions acceptance

### User experience requirements

- **No change to standard daily workflow** for customers with no enabled customization.
- Keep standard New / Edit / Delete / Print / Post / Rollback placement and enable/disable semantics intact; the pilot adds validation messages only.
- Extension admin grid: Package, Version, Company, Branch, Status, Last Health Check, Updated By/At, Description. Actions: View Details, Enable/Disable, Edit Settings, View History. Installation action is for deployment administrators only and may be outside the ERP UI.
- Friendly labels: "Customer-specific requirement", "Required by your company's policy", "This customization is temporarily unavailable—contact support and quote reference XXXX". Avoid raw CLR exception names, stack traces and `AssemblyLoadContext` language for ERP users.
- Package settings display inline help with real examples, sensible input widths, typed dropdown/lookup values rather than free text codes; no low-level manifest JSON editor for support staff.
- Standard desktop/browser/tablet responsive conventions; no full transaction page clones for single custom fields. If A/B/C truly need different pages, they live inside the same group RCL and share common controls/services.

### Authorization requirements

- Global package installation/removal/version promotion: deployment administrator only, outside general ERP role grants.
- Company enable/disable/config: named authorized ERP administrative permission plus company entitlement; no inferred company value from querystring. Every server mutation audits actor, company, before/after, timestamp.
- Business rule activation: trusted server company/branch and installed approved version, not just a feature flag from UI.
- Standard document rights unchanged (`ADD`, `EDIT`, `DELETE`, `PRINT`, `POST`, `ROLLBACK`, `APPROVE`, etc.); plugin rules cannot grant any action.
- Custom menu: new namespaced code with explicit role grants, activation check and direct route enforcement. ADMIN bypass cannot make a nonactivated extension accessible.

---

## J. Regression and change-management controls

**Absolute out-of-scope files unless a separate independent plan is approved:**
- `ErpWeb.Core/Inventory/IvInventoryPostingService*.cs`, FIFO/WAC/standard replay implementations, `StockPostingCoordinator`, `CostLayer`/valuation writers, stock-period and future-stock guards.
- Production WIP, IP/WI/FG, material return/adjustment and costing/rollback services.
- `ErpWeb.Core/Sales/SaDoService.cs`/`SaInvoiceService.cs` **POST/ROLLBACK logic**; GRN posting and purchase cost settlement; posted sales/return costing.
- Current price engine, inclusive/exclusive tax logic, currency rounding, MyInvois e-invoice authority.
- Existing auth, forced password change, data protection, company scope claims, standard ERP menu role semantics.
- Core stock/transaction DB columns, existing financial/entity ownership guards, historical valuation facts and posting audit tables.

**Do not**:
1. Create an `IServiceProvider`-based "any service can be swapped" plugin.
2. Add customer `if (CompanyCode == "ABC")` branches inside sales/procurement core.
3. Return success/commit when a mandatory extension failed to load or validate.
4. Use a global mutable tenant variable or singleton customer-specific service with per-user state.
5. Execute unbounded SQL or HTTP from rule hooks while holding critical transaction locks.
6. Permit the plugin UI to issue direct EF write operations to standard documents.
7. Duplicate standard menu codes/routes, reuse stock lifecycle enums for extension metadata, or disable existing standard menu entries.
8. Introduce custom mutable monetary fields that change posted totals without core validation.
9. Bundle actual customer source into standard repo or modify `ErpWeb.Core` for every new customer.
10. Promise true hot reload/unload of live Blazor RCLs on IIS without evidence.

**Compatibility / rollback:** Back up the extension metadata/manifest and DB before migrations. Disable or roll back only the impacted extension if safe; if an enabled mandatory rule is unavailable, affected transactions must remain blocked until repaired. Never silently drop required validation to resume processing. Existing core transactions cannot be reversed by simply uninstalling a DLL.

---

## K. Deliverables by agent

Each gate must produce: code commit/diff limited to approved files, migration SQL if any, clear operator instructions, focused unit+SQL integration tests, before/after regression evidence, active SHA, risks and outstanding issues, and a `PASS/FAIL` gate record.

Required documentation:

```text
docs/extension-framework/
  ARCHITECTURE.md
  GATE0_EVIDENCE.md
  CONTRACT_VERSIONING.md
  RULE_HOOK_COVERAGE.md
  TENANT_PERMISSION_MATRIX.md
  PACKAGE_INSTALL_UPGRADE_ROLLBACK.md
  SUPPORT_OPERATOR_GUIDE.md
  COMPATIBILITY_MATRIX.md
```

**Sample demo:** Two tenant accounts in one host; install one trusted sample package; A enabled / B disabled; mandatory SO/PO fields rejected only for A; no change to posting or accounting; test package failure; customer UI RCL routes properly if Gate 4 chosen; undo all extension settings and demonstrate standard baseline remains unchanged.

### Final acceptance criteria (all mandatory)

- [ ] No fork of standard SO/PO implementations and no customer-specific branches inside standard services.
- [ ] With extension disabled, regression results equivalent to pre-change baseline.
- [ ] Active trusted DLL found by versioned manifest, provenance/hash validated, supportable IIS restart; unsupported DLL rejected safely.
- [ ] Tenant activation, package version, permissions, and direct-route checks enforced server-side and audited.
- [ ] SO/PO save/update/revise and quotation conversion follow the designed rule coverage; no secondary bypass path.
- [ ] Standard SO/PO locking, rowversion, numbering, PR consumption, document status, and revision behavior unchanged.
- [ ] Costing/FIFO/CostLayer, stock/WIP, period guards, future stock, POST and ROLLBACK untouched and regression-tested.
- [ ] Extension menu sync coexists with standard XML sync without disabling valid extension menus or retaining stale standard ones.
- [ ] Standard & extension UI use same styling, responsive layout, lookups and familiar workflows; no extra clicks for uncustomized tenants.
- [ ] Static + interactive RCL routing works at root and IIS base path if UI stage implemented; CSS/JS assets are actually published.
- [ ] Unknown/missing/throwing mandatory enabled rules fail closed, without partial commits; unrelated companies continue.
- [ ] Support can inspect versions, health, settings, activation and history without editing code or uploading arbitrary DLLs.
- [ ] Fresh current-repo re-review at each gate; all tests and SQL transaction integration checks green.

### Phasing / execution stop rules

**Implement only one gate at a time; stop for review after Gate 0, Gate 1, Gate 2, Gate 3, Gate 4 and Gate 4A.** For the **requested A/B/C group UI use case**, initial extension-only go-live target = Gates 0, 1, 2, 4 and 4A; additionally Gate 3 if per-company server rules are required. A group RCL must be verified/published before Gate 4A can pass; approval, custom financial metadata and automation remain separate future work. Intercompany requires IC0–IC3 separately. Any discovered need to modify stock/costing/posting/rollback or financial DB entities is an automatic **STOP + new approval plan**, not implicit authorization.

---

## L. Multi-company customization and intercompany transaction orchestration (v2.0 addition)

> **Critical design correction to v1:** Company-scoped DLL activation and company-specific menus **do not** by themselves implement intercompany document exchange. A standard cross-company workflow should be a reusable, separately gated **ERP-owned orchestration capability**, with customer DLLs limited to formatting, approved validations and mapping policies. These workflows may span company branches, separate SQL databases, or separate IIS installations. They must never impersonate a tenant or bypass existing transaction services. **The intercompany feature is not implemented by the v1 Gates 0–3.**

### L1. Model the three separate identities correctly

| Concept | Meaning | Key | Design rule |
|---|---|---|---|
| ERP deployment / instance | An IIS site / application process and its configured database connection | `InstanceId` | Never assume the same login or database between instances. |
| Legal company / tenant | Entity that owns its orders, inventory, taxes, receivables, payables and accounting | `CompanyCode` plus instance key | No cross-company posting/valuation. All document writes are target-company authorized. |
| Branch / location | Operational scope within a company | `BranchCode` / `LocationCode` | Do not confuse a branch transfer with a sale/purchase between legal companies. |
| Customer customization package | A trusted DLL/UI/report package that can be active for multiple tenants | `ExtensionId`, `Version` | Package and company are distinct concepts. One DLL may serve many companies with different settings. |
| Commercial intercompany relationship | Approved source-company ↔ target-company exchange pathway | `RelationshipId` / direction | Must be explicitly configured and authorized; company membership does not imply trust. |

**Current repo evidence:** `ErpWeb/Program.cs` configures a `DefaultConnection` and `AddErpWebModel(connectionString)`; `ModelServiceCollectionExtensions.cs` constructs one `AppDbContext` factory using that connection string. `ITenantScopeContext` resolves company/branch/user from authenticated claims. This verifies company-scoped data handling in one configured database, **not** a general runtime multi-database router or a cross-instance API. Do not infer a dynamic database-per-company implementation based on historical assumptions. Gate IC0 must document the real deployment topology before any integration implementation.

Supported planned operating modes:

1. **Same IIS host + same SQL database, two/three CompanyCodes:** separate company-scoped transactions and a server-owned intercompany inbox/outbox. Never query target rows by switching a caller-provided company ID or opening a context with arbitrary target permissions.
2. **Same standard ERP release + separate databases or separate IIS hosts:** authenticated integration endpoint/worker, signed/verified message provenance, each destination writes using its own services/permissions.
3. **A group of three companies:** explicit pairwise relationships A→B, B→C, C→B and B→A as needed. No automatic transitive trust or hidden three-company cascade.

### L2. Example: Marketing Company A and Manufacturing Company B

**Business language needs precise document mapping:** an SO is a seller's order; a PO is a buyer's order; an Invoice issued by B normally becomes a **supplier Purchase Invoice** in A, not a Purchase Order. A may operate a company-specific **late-PO draft** workflow, but this is an exception requiring approval and it must never reinterpret an invoice as a PO or backdate a posted document.

**Recommended canonical business model** when A sells to an outside customer and B produces the goods:

```text
External customer order
    ↓
Company A: Sales Order to outside customer
    ↓   (intercompany sourcing demand)
Company A: Purchase Order to B [draft/approved per A controls]
    ↓   (approved B-facing transfer)
Company B: Incoming SO from A, OR approved inbound demand mapped to B SO
    ↓
Company B: SO → Delivery Request → Work Order
    ↓
Company B: normal production issue → daily output/WIP → finished goods
    ↓
Company B: Delivery Order / posted Sales Invoice addressed to A
    ↓   (controlled intercompany invoice message)
Company A: Goods Receipt as applicable + supplier Purchase Invoice
    ↳ Match against Company A PO / receipt / original source order.
    ↓
Company A: its own delivery and sales invoice to outside customer
```

**For the user's literal A SO → B production scenario:** support a configurable **A SO → B inbound demand** command, with immutable A SO revision/line source reference. B creates its own company-scoped SO (or a new properly reviewed inbound-demand adapter) and then uses the **existing** `SaDeliveryRequestService` and `ProductionWorkOrderService` flow. Do not insert a foreign company's SO lines directly into B's DR or WO data, and do not falsely treat A's customer as B's customer. Map B's customer to *Company A* by an explicit approved partner mapping.

**If the business insists “B Invoice becomes A PO”:** after an approved B invoice is received, create **A draft PO request / approval task**, never an automatically posted PO or posted Purchase Invoice. Confirm A has not already issued a PO; resolve original customer/vendor, item/UOM/price and dates. A's operator approves/creates PO using `IPoOrderService` through an approved service account/target application boundary, and then creates/matches the correct A Purchase Invoice through `IPoInvoiceService` when permitted. Where chronology or matching rules prevent this, hold an **Exception** status, not a forced backdate, direct SQL insert, or bypass. This late-PO pattern is a distinct non-default business policy and requires an independent procurement workflow approval gate.

**Company B's invoice can be created only by B's standard sales service and posted only through B's standard posting service**. An import mapping does not mean B stock has been received in A; A must use its normal receipt/valuation rules. Never copy B's cost or stock quantities into A's `CostLayer` or `IvBalLoc`.

### L3. Different menus and transaction screens in A and B

Illustrative result for same deployed standard ERP:

| Menu / feature | Company A (marketing) | Company B (manufacturing) |
|---|---|---|
| Sales Order | Standard SO with optional marketing-specific UI/rules + `Send to Production` | B SO or inbound-demand inbox with manufacturing-specific UI/rules |
| Purchase Order | Normal PO to B, or approval-required late-PO draft (if explicitly enabled) | Standard PO for raw materials; independent B rules |
| Work Order / Production | Hidden without granted role/activation | Visible to authorized B production staff |
| Sales Invoice | A invoices external buyers | B invoices A; optional B-only invoice UI section |
| Purchase Invoice | Receives/matches B invoice to A's PO/receipt | Supplier invoices for B's own procurement |
| Intercompany Workbench | Outbound orders, inbound invoices, exceptions, links | Inbound demand, outbound invoices, exceptions, links |

Implementation requirements:

1. Continue using **company-scoped roles and `AccessRightService`** for standard menu permissions. Add optional `AdCompanyMenuProfile` / `AdExtensionMenuRoute` metadata only for **company-specific presentation and approved route selection**, not to bypass standard RBAC.
2. `MenuCache` is **process-wide** and caches a common `MenuNavItem` tree. Keep it immutable. Build company/role/branch-specific **route/menu projection after retrieving** that global tree, using a trusted activation + page binding resolver; never mutate `dbo.Menu.Route` or a singleton cached `MenuNavItem` for A/B/C. Example: the SAME `SA_SO` code can point at `SalesOrder_CompA` for A, `SalesOrder_CompB` for B and `SalesOrder_CompC` for C. User permission `SA_SO/ACCESS` is evaluated once in the normal code path, then page binding + activation gate is enforced independently. Ensure cache invalidation on mapping/activation/role changes and auth/circuit changes.
3. Preserve standard `ErpWeb/Menus/menus.xml` as authoritative for standard menu codes. Extension menus remain distinct, namespaced and protected from `MenuSyncService` soft-disable; do not rewrite global `Menu.Route` as A or B chooses a different UI.
4. For a custom SO/Invoice, prefer bounded **extension UI slots** in standard pages when only a few fields change. When the group requires fully different screens, A/B/C pages in the **same** RCL are supported and have unique namespaced route templates, company-scoped page binding, standard service APIs and exactly the same backend rule enforcement. File names alone are not a routing/authorization rule. Bind by stable `PageId`/registered `ComponentType`, not reflection on `CompanyCode` or an untrusted URL.
5. A visible route/menu requires **role permission AND registered active company page binding AND approved/compatible enabled group package**; intercompany actions additionally require relationship entitlement. For standard default pages without a group binding, normal existing standard menu behavior must remain. Every custom deep link/endpoint enforces target company/page binding, including ADMIN (who may bypass ordinary role grants but **not** company entitlement). Explicitly test A using B's direct route.
6. Company switching must re-resolve principal, branch, activated packages, menu profile and data context. Do not change company by mutable singleton or a querystring. Revalidation/invalidation of interactive Blazor circuits is mandatory.
7. Invoices use existing status-action permissions and e-invoice controls; a new UI button is not an alternative POST action.

### L4. Reusable intercompany orchestration belongs outside customer DLLs

Recommended new, narrowly scoped projects **after the extension-framework foundation passes**:

```text
ErpWeb.Intercompany.Contracts/  # versioned message schema, source identity, policies
ErpWeb.Intercompany.Core/       # relationship/map validation, outbox/inbox, link tracking,
                                # command orchestration, audit, reconciliation
ErpWeb.UI/Intercompany/        # small workbench / inbox / trace pages (or an RCL)
CustomerExtensions/<customer>/  # ONLY approved mapping/policy/UI rules, no direct posting
```

Ownership: Core module mediates every intercompany exchange. Customer package may implement `IIntercompanyMappingPolicy` using immutable document snapshots and a bounded set of validated output hints (e.g., item alias, department, target route or optional approval requirement). It **must not** receive `DbContext`, connection string, mutable entities, privileged service provider, or arbitrary SQL/HTTP execution permissions. Physical DLL code is trusted code: enforce publisher review, source review, repository dependencies and deployment isolation; interfaces alone do not sandbox it.

Recommended API boundaries:

- `IIntercompanyRelationshipResolver`: verifies **both** direction and partner relationship; source and destination legal entities; any cross-instance trust.
- `IIntercompanyDocumentMapper`: approved source snapshot → **draft proposed** target document values with explicit mapping errors.
- `IIntercompanyTransferService`: `Preview`, `Send`, `Accept`, `Reject`, `Retry`, `Reconcile`; no direct POST/ROLLBACK APIs.
- `IIntercompanyTargetCommandAdapter`: explicitly maps a verified target-side request to **existing normal ERP services** under target-tenant authorization, rather than manually inserting transaction entities.
- `IIntercompanyDocumentLinkReader`: read-only bidirectional trace of authoritative document numbers, revisions, lines and statuses.

**Critical adapter feasibility rule:** existing services derive company context from the authenticated user. Do not impersonate users or override `ITenantScopeContext` globally. Gate IC0 must prove how a dedicated authorized integration principal/target execution context will invoke those services. If no safe adapter exists, only create a human-confirmed target draft through the target's ordinary UI; **do not** provide background auto-creation until the sanctioned adapter is independently designed and tested.

### L5. Additive metadata model (not new financial transaction tables)

Proposed tables **only after schema/identity collision assessment** in Gate IC0:

| Table | Responsibilities | Guardrails |
|---|---|---|
| `IcRelationship` | A→B and B→A explicitly permitted directions, sender/receiver instance/company/branch, contract status, policy | No default transitive access; immutable relationship audit and approved party identity. |
| `IcPartnerMapping` | A customer ↔ B supplier / B customer ↔ A supplier with expected legal party ID | Explicit map, existence/active checks, no name-only matching or use of a source customer as target customer. |
| `IcItemMapping` | source/target product, UOM conversion, pack size, dimensions, currency/price policy versions | Fixed decimal conversion and round-trip tests; never map unit cost directly. |
| `IcExchange` | logical exchange ID, source/target IDs, action, revision, state, mapping version, request id, error code, timestamps | Durable unique identity, tenant scoping, rowversion/locking. |
| `IcExchangeLine` | source line/revision ↔ zero/one/many target lines with mapped quantity and links | Supports partials; cannot be used as stock-balance authority. |
| `IcInbox` / `IcOutbox` | durable source event / destination receipt and retry metadata; immutable original payload hash | At-least-once delivery with idempotent effect; keep payload without secrets. |
| `IcAuditEvent` | preview, sent, received, approved, rejected, created, conflict, retry, compensation history | Append-only, actor + correlation + source version + tenant. |
| `AdCompanyMenuProfile` *(optional)* | company/branch-specific menu visibility and approved custom destination | Not a replacement for `RoleMenuPermission` or extension activation. |

Use current repo's idempotent SQL script/deployment style and EF entity configuration patterns; no generic EF schema mutation by plugins. No new or altered columns on `SaSo`, `PoOrder`, `PoInvoice`, `SaInvoice`, `IvBalLoc`, `CostLayer`, or production WIP in the initial intercompany pilot. If a target service cannot persist a unique external-document identity, define a safe host-owned link and recovery proof before permitting automation.

**Exchange identity:** `(SourceInstanceId, SourceCompany, SourceDocType, SourceDocId, SourceRevision, EventKind, DestinationInstanceId, DestinationCompany, RelationshipId)`. Unique effective-delivery/inbox keys, explicit business-key mapping, request IDs, and stable immutable source hashes. Source revision may differ by document (e.g. SO `CustRel`, PO `PoRelNo`, Invoice status/version); Gate IC0 must inspect exact field types and behavior. Never treat equal document numbers from A and B as the same record.

### L6. Asynchronous workflow and atomicity policy

States: `Draft → ReadyForReview → ApprovedToSend → Sent → Received → PendingReview → Accepted / Rejected / Exception / Suspended` with explicit idempotent retries. `Accepted` means the destination accepted the **message or draft**; `DocumentCreated` / `Posted` must be separately recorded and never assumed. Use distinct status axes for exchange delivery, destination document lifecycle and business fulfillment.

1. The source company owns its normal order. Its normal Save/Post commits exactly as before, without an embedded cross-company target write.
2. In the **initial no-posting-change pilot**, an explicit **Send to Production** action reads a fresh authorized canonical SO snapshot and persists an outbound exchange in its own transaction. It checks current revision/status at send; if the SO changes between read and send, abort/retry. A separate reconciliation step catches snapshots changed after send. Do not falsely claim source save + send is atomic.
3. A future reliable **transactional outbox for automatic events** may be introduced **only with a separate review** at the authoritative existing service commit boundary; this is not permission to modify post/rollback/stock logic under the current plan. Until approved, use explicit Send and/or a durable, read-only post-commit poll with reconciliation and delayed-delivery warning; make eventual consistency visible.
4. Destination inbox validates relationship, trusted sender (or local authenticated orchestrator), schema version, company/branch, mapping, product/UOM, tax/currency policy, and document state. Accept/Reject is target-company authorized. Create **draft** target documents using existing services under the intended target identity, if the adapter passes IC0 verification.
5. Source and target SQL transactions are **independent**. No distributed transaction assumption, no `TransactionScope` spanning companies. If source sent but target failed, retain retryable exception; never roll back A's original SO because B was temporarily unavailable.
6. Delivery is **at least once**; target creation must be *effectively idempotent*. Claim a durable inbox key under lock. On worker crash after target commit but before inbox acknowledgement, reconcile by persisted target link/unique external-ref before retry; no duplicate SO/PO/Invoice. If identity cannot be proved, stop for human recovery.
7. Do not execute remote HTTP or customer DLL network I/O while holding document/stock/ledger locks. Separate bounded retries/backoff, circuit-breaker, dead-letter/exception queue, support replay, telemetry and audit.
8. Disable/deploy/upgrade of a customer DLL cannot erase pending exchanges. Persist mapping policy version and source snapshot; mixed-version messages require explicit compatibility/reprocess rules, not silently remapping accepted documents.

### L7. Lifecycle, accounting and downstream safeguards

Required checks before accepting any intercompany document mapping:

- **Company isolation:** deny source→target cross-company access unless relationship, authenticated service principal and destination permissions all allow it. Cross-instance messages must be authenticated, signed or equivalently integrity-protected, encrypted in transit, timestamp/replay protected and bounded in size. No untrusted plug-in may pick a target database.
- **Price/tax/currency:** source selling price and target purchasing price can differ; do not overwrite each company's pricing/tax calculation. Exchange agreed commercial unit price as a proposal and revalidate by target policy; preserve currency, exchange-rate, inclusive/exclusive tax and LHDN e-invoice process in each entity independently.
- **Quantity:** precise source/target item+UOM conversion, rounding, partial shipment/receipt, packing, shortages, backorders, extra production, replacements and line splits; recorded exchange quantities are documentary, not stock ledger authority.
- **Costing:** only each company's normal GRN/Inventory/Production/DO/Invoice posting services can change stock, WIP, cost layers or valuation. A receiving B invoice does **not** transfer stock, source cost, landed cost or production WIP. Period close, future-date and future-stock guards remain authoritative and cannot be changed by mapping policies.
- **Approvals:** where A's SO or late PO requires approval, where B WO release requires separate approval, or where prices diverge, use each company's existing or independently reviewed workflow and avoid auto-post. Do not generalize PR/PO approval to SO/production without separate review.
- **Revisions:** source SO revise/edit/cancel after send must produce a flagged conflict/new version, not mutate an accepted target silently. Target may have consumed demand into DR/WO/DO/invoice; require explicit controlled change, reversal or manual exception. Preserve exact source and target revisions and line IDs.
- **Rollback/returns:** source or target rollback never automatically cascades across company boundaries. If a target has downstream use or closed period, stop and guide users to an authorized reversal/return/CN/DN. Invoice cancellation/e-invoice rejection/credit note must be its own audited event and matching activity; do not delete posted history.
- **Consistency:** support many-to-one SO fulfillment and one-to-many deliveries, partial production, repeated invoices and three-company handoffs; cross-company document status cannot be reduced to one boolean `Transferred`.
- **Security/data minimization:** send only agreed fields to B (not A's external customer confidential price/address unless required), no unrestricted access to A's CRM or B's production costs. Logs use identifiers/hashes and safe codes, not entire payloads.

### L8. Mandatory new gates: independent of the original extension gates

**Gate IC0 — Multi-company evidence and business mapping (NO production code changes)**

- Refresh current `productionv2` SHA, local working tree, all currently checked-in customizations; inspect `ErpWeb/Program.cs`, `ModelServiceCollectionExtensions.cs`, actual company/branch authentication, `MenuCache`, role-permission scoping, existing SO/PO/DO/Invoice services, DR→WO flow, GRN, matching and e-invoice behavior.
- Identify real topology: same database with company codes, separate databases, or separate IIS hosts. State which are verified and which are out of scope for the first delivery; no inferred database router.
- Interview/record *document semantics* for A→B transfer: does A SO represent A's external customer's order, or an order directly to B? Define legal seller/buyer, ownership, price transfer point, A PO timing, receipt/invoice matching, and whether B generates separate SO.
- Produce a sample source/target field and line mapping with company A/B master-data fixture: partner maps, item codes, UOM, currency/tax, delivery locations, revisions, partial and returns.
- Find safe, authorization-respecting target `SaveNew`/draft paths and duplicate-protection requirements; prove service account/target context or choose manual-only accept. Explicitly demonstrate B SO→DR→WO and B Invoice→A PI target paths, or record blockers.
- Compare screenshots and behavior of `SaSo`, `SaInvoice`, `PoOrder`, `PoInvoice` for custom UI slots, user clicks, action guards, and menu presentation; establish an ERP-support-friendly workflow.
- Output `docs/extension-framework/INTERCOMPANY_GATE_IC0_EVIDENCE.md`, `INTERCOMPANY_DOCUMENT_MATRIX.md`, security/threat model, gap list, and a **STOP / GO** decision. STOP if document semantics or target service identity are not demonstrably safe.

**Gate IC1 — Company-specific menu profiles and UI extension use** (requires extension Gates 0–2 and Gate 4 route/menu infrastructure where applicable)

- Deliver company-aware menu projection and audited approved route mapping without changing standard XML globally. Demonstrate A Marketing vs B Production menu sets in same host with identical standard binaries.
- Permit A's SO extra button and B's production inbox as narrow components/pages, not copies of whole transaction implementations.
- Test menu cache isolation, branch switch, direct URL, ADMIN bypass, role revocation mid-session, missing DLL, and root/IIS subpath navigation. No financial service changes.

**Gate IC2 — Intercompany links/inbox and user-confirmed drafts** (requires IC0 and company activation)

- Add only minimal approved `IcRelationship`, partner/item mapping, inbox/outbox/exchange/link/audit tables via idempotent migration scripts. Build `Intercompany Workbench`: Source, Target, Last event, Status, Quantity, Mapping errors, Preview, Send, Accept, Reject, Retry, Trace and Help.
- Pilot **one relationship A→B**, explicit send of A SO, target **B SO draft or approved inbound demand** and B's existing DR→WO manually; no background target auto-post and no Invoice→PO automation. A and B can have different SO UI/rules.
- Target user must review line mapping, UOM, customer/supplier and destination. Never leave a partially created target document on validation failure. Preserve immutable source reference and line links.
- Duplicate sends, concurrent accepts, source edit/rollbacks and disabled relationship are rejected/flagged deterministically. Direct same-DB writes across CompanyCodes are forbidden.

**Gate IC3 — Return invoice and purchase matching (separate approval, no posting changes)**

- Read verified posted B sales invoice **after** its normal posting. Send invoice evidence to A inbox via explicit send or approved read-only post-commit observation. Do not modify `SaInvoiceService.PostAsync/RollbackAsync` or inventory posting in this gate.
- A accepts into **Purchase Invoice draft** with B as approved supplier; match A's existing PO and receipt through verified standard service actions. If A requests late PO, provide **separate draft PO approval task**; validate whether chronology, current purchase invoice logic and period guards allow it. Never create a posted PO/PI/GRN silently.
- Map partial invoices, credit notes, tax/currency, shipping differences; maintain B invoice ↔ A PI trace with source snapshots, approval, dates and error detail. Prove no A stock impact from receipt of an invoice message alone.

**Gate IC4 — Optional automation and third-company chain (separate sign-off)**

- After IC2/IC3 are proven, add monitored worker/event delivery with persisted at-least-once outbox/inbox, effectively-once target creation, recovery, retry, audit and multi-instance authentication; only if a reviewed target execution identity exists.
- Pilot A→B→C using **explicit separate relationships** and independently authorized B→C procurement/subcontracting. Integrate third-company PO/SO or subcon handoff only after those modules' authoritative services have been reviewed.
- Verify no automatic multi-company posting, cascade rollback or transitive permission grants. Worker failure must leave standard ERP transaction intact and actionable exception for support.

**Gate order:** existing extension framework Gate 0 → Gate 1 → Gate 2; Gate 3 (SO/PO rules) is optional for menu-only customers; Gate 4/IC1 when bespoke pages needed; **IC0 is required before any IC1/IC2/IC3/IC4**; IC2 precedes IC3; IC4 requires independent approval. **Never treat completion of extension Gate 3 as evidence that intercompany exchange exists.**

### L9. Mandatory test matrix for A/B/C scenarios

| Test | Required outcome |
|---|---|
| A and B log in concurrently; different rules and menus | No leakage of A policy/menu into B, even after circuit revalidation and admin roles. |
| A SO lines map to B SO/DR; same item code absent in B | Target drafts only after explicit item mapping and target's normal validation. |
| A SO modified after export | Detect revision conflict; never silently overwrite B WO demand. |
| Same exchange delivered twice and simultaneously | At most one target document effect; durable replay recognizes existing target link. |
| B invoice approved, A has existing PO | Import as A **Purchase Invoice draft** and match; no new duplicate PO. |
| B invoice approved, A has no PO | Controlled policy: exception or approval-required **late PO draft**; no auto-post. |
| Partial B delivery and multiple invoices | Multiple truthful exchanges/links; no false completion or double billing. |
| B invoice canceled/credited after A PI created | Flag exception/reversal matching; preserve both histories. |
| Period closed, future-dated/stock issue, cost variance | Standard guards reject the target operation; no bypass, no mutated stock/CostLayer/WIP. |
| Target B offline after A export | A SO stays valid; B transfer remains pending/retryable, reconciliation reports gap. |
| One company disabled or wrong target requested | Direct route/endpoint denied and logged; no cross-tenant data leakage. |
| A→B and B→C chain | No automatic A→C access; each hop independently authorized and traceable. |
| Plugin is upgraded while exchange pending | Stable mapping version or controlled exception; no silent remapping or deletion. |
| Feature disabled for every company | Standard SO/PO/DO/Invoice/DR/WO UI and service behavior remain equivalent to baseline. |

**Validation evidence required:** SQL Server tests using real company A/B/C fixtures; duplicate request concurrency; deliberate crash between target document creation and acknowledgement; UI authorization and route tests; A/B balance/CostLayer/WIP snapshots before/after *message exchange alone*; normal posting regression suite separately. Build passing does not prove atomicity, idempotency or cross-company isolation.

### L10. Files likely affected by the multi-company extension (Gate IC0 must confirm)

- `ErpWeb.Core/Menus/MenuCache.cs`, `MenuService.cs`, `NavigationService.cs`, `MenuSyncService.cs`, `AccessRightService.cs` — tenant-aware **presentation** without cross-tenant menu cache; do not rewrite built-in permission semantics.
- `ErpWeb/Components/Routes.razor`, `ErpWeb/Program.cs`, `ErpWeb.UI/Components/Layout/NavMenu.razor.cs`, `ErpWeb.UI/Services/AppNavigation.cs` — approved extension route registry / company selection, preserve global auth and IIS `AppBasePath` behavior.
- `ErpWeb.Core/Sales/SaSoService.cs`, `SaDeliveryRequestService.cs`, `ErpWeb.Core/Production/ProductionWorkOrderService.DeliveryRequest.cs` — read/trace and approved target draft routing only. **Do not** insert cross-company rows into their tables.
- `ErpWeb.Core/Sales/SaInvoiceService.cs`, `ErpWeb.Core/Purchase/PoOrderService.cs`, `PoInvoiceService.cs` — inspect for export and target service use; initial intercompany phase **must not change** POST/ROLLBACK/costing method code.
- `ErpWeb.Model/Data/AppDbContext.cs`, `ErpWeb.Model/Configurations/Intercompany/*` (new), `ErpWeb.Model/Entities/Intercompany/*` (new) — additive exchange metadata only. No original transaction entity changes.
- `ErpWeb.Tests/Intercompany/*` (new), `scripts/init-intercompany-*.sql` (new), `docs/extension-framework/*` (new) — tests, migration, operator instructions.

**Important:** extending existing services is not automatically authorized just because they are listed above. Inspect current repo, demonstrate the smallest seam with approval, and preserve all original calculated values, transactions, posting, rollback, concurrency, price/tax and linked-document behavior.

### L11. Support UI (daily operations, not developer UI)

- **Extension Management:** by group package and company (and branch if explicitly supported), select ONE installed group DLL, enable it for A/B/C, map logical screens to page variants with typed lookups, manage settings/menu profiles and view version/status/history. Support never types `.razor` class names or DLL paths.
- **Intercompany Relationships:** A→B vs B→A, allowed document types, customer/vendor map, item/UOM map, draft/approval behavior; clear active/inactive status; safe changes with audit.
- **Intercompany Workbench:** Outbound, Incoming, Exceptions, Trace; one-click Preview / Accept / Reject / Retry, validation preview and links; bulk selection only where independent document state permits. Avoid requiring users to retype 20 source lines manually.
- **Document badge/link:** SO displays `Sent to B / B SO / DR / WO status`, B invoice displays `Sent to A / A purchase invoice status`, and A PO/PI shows linked B invoice. Read-only trace cannot falsely claim posted/received.
- **Diagnostics:** friendly `Item mapping missing`, `Company B has not accepted this order`, `Invoice received, no matching PO`, `Updated SO revision requires review`. Full technical trace available only to support/admin with right to view it.
- **Permissions:** distinct business capabilities `Send`, `Receive`, `Approve`, `Retry`, `Configure`, `ViewTrace`; implement through explicitly approved menu/permission code model or separate authorization policies consistent with existing catalog. Do not rely on toolbar button hiding.

### L12. Added overall acceptance criteria (v2)

- [ ] A Marketing, B Manufacturing, C Trading use the same standard ERP build and **ONE group customization project/RCL/DLL package**, with A/B/C-specific pages, rules, menu projections, and scoped settings; separate customer-company projects are NOT required.
- [ ] Each legal company retains separate company/branch data, costing, invoice/tax, receiving and period controls. Same DB or same host never implies cross-company authorization.
- [ ] Source A SO can be sent and independently accepted into B's legitimate SO/demand workflow with accurate revision/line tracing. B's own SO→DR→WO services remain authoritative.
- [ ] B posted invoice can reach A as a **proposal for A Purchase Invoice**, matched to A PO/receipt; requested late PO option is clearly approval-gated and cannot silently post or rewrite history.
- [ ] At-least-once retry with effectively-idempotent document creation, timeouts and crash reconciliation prevents duplicate cross-company SO, PO, invoice or line generation.
- [ ] No programmatic cross-company invocations using mutable caller tenant state, raw SQL to other tenant tables, or impersonated logged-in user context.
- [ ] Every relationship has independent approvals/permissions and audit; A→B plus B→C never implicitly gives A→C rights.
- [ ] Standard stock, FIFO/WAC/CostLayer, production WIP, posting, rollback, stock period/future date checks, and allocation/valuation services remain unchanged unless a separately authorized independent plan approves a narrow seam.
- [ ] Intercompany feature is optional: no activated relationship => no changes to current Sales, Procurement, Production or menus outside intentionally approved admin components.
- [ ] Gate IC0 evidence and SQL/UAT tests pass before any claim of production readiness. No blanket 10/10 approval based on a design document alone.

---

## N. Single customization project for multiple companies — mandatory implementation contract (v3)

**User-required design:** Company A/B/C belong to one customer group. They share **one** `GroupABC.Customization` RCL project and one deployable group package. The developer can freely create separately named pages such as `SalesOrder_CompA.razor` / `.razor.cs`, `SalesOrder_CompB.razor` / `.razor.cs`, `SalesOrder_CompC.razor` / `.razor.cs` in this **same project**. They can also put custom validation classes, report selectors and common controls in the same project. No separate project per company and no generated copy of `ErpWeb.Core`.

### N1. Three keys must never be conflated

| Identity | Example | Scope/meaning |
|---|---|---|
| Group package | `WINCOM.GROUPABC`, version `1.2.0` | ONE installed, reviewed DLL/RCL artifact contains all A/B/C variants. |
| Legal company | `COMPA`, `COMPB`, `COMPC` | Signed-in company/branch owns data, tax, roles, inventory and accounting. Multiple distinct legal companies can share the package. |
| Logical screen binding | `SA_SO / ENTRY -> GROUPABC.SO.A` | One company's chosen page *inside* the same package; not an activated assembly or an access grant. |

Never pick page by filename matching a submitted querystring, a company display name, a browser-supplied company ID, or a mutable singleton. Resolve company from the existing `ITenantScopeContext` and use instance-local database plus company key where appropriate; if a future multi-instance registry is centralized, include an explicit instance key.

### N2. Typed registry and page mapping — illustrative contracts only

```csharp
// Descriptors registered at STARTUP from trusted, version-compatible RCL packages.
public sealed record ExtensionPageDescriptor(
    string PageId,                // GROUPABC.SO.A
    string PackageId,             // WINCOM.GROUPABC
    string LogicalMenuCode,       // MenuCodes.SalesOrder == "SA_SO"
    string ScreenKind,            // LIST or ENTRY
    Type ComponentType,
    string RoutePattern);         // unique; no standard @page collision

public interface ICompanyPageResolver
{
    Task<PageSelection> ResolveAsync(
        string logicalMenuCode, string screenKind,
        CancellationToken cancellationToken = default);
}
```

In practice, use typed enums/validated tokens for `ScreenKind`, a manifest-bound route key and immutable registry descriptors. A sample binding (DB-backed, installed/approved/active) is:

| Company | Logical function | Screen kind | PageId | Example route |
|---|---|---|---|---|
| COMPA | SA_SO | LIST | GROUPABC.SO.A.LIST | `/ext/groupabc/a/sales-orders` |
| COMPA | SA_SO | ENTRY | GROUPABC.SO.A | `/ext/groupabc/a/sales-orders/{Mode}/{SoNo?}` |
| COMPB | SA_SO | LIST | GROUPABC.SO.B.LIST | `/ext/groupabc/b/sales-orders` |
| COMPB | SA_SO | ENTRY | GROUPABC.SO.B | `/ext/groupabc/b/sales-orders/{Mode}/{SoNo?}` |
| COMPC | SA_SO | LIST | GROUPABC.SO.C.LIST | `/ext/groupabc/c/sales-orders` |
| COMPC | SA_SO | ENTRY | GROUPABC.SO.C | `/ext/groupabc/c/sales-orders/{Mode}/{SoNo?}` |
| other | SA_SO | LIST/ENTRY | STANDARD | Existing standard routes |

**Route template note:** sample `{SoNo?}` is conceptual; real components must declare legal Blazor route templates separately for optional mode/number/revision, matching existing `SaSo.razor` constraints. The lowercase `/a/`, `/b/`, `/c/` in paths are *opaque static variant slugs*, not trusted tenant values. Direct route access still checks the user's actual company binding. A route never supplies company authority.

### N3. Menu and navigation behavior

The `ErpWeb/Menus/menus.xml` already defines `SA_SO` once; `MenuCodes.SalesOrder` is `SA_SO`. **Keep one common Sales Order menu identity**. In `NavigationService.GetSidebarAsync`, after standard RBAC filtering, create an immutable per-user company-specific projection where the `SA_SO` route is replaced for COMPA/COMPB/COMPC. The process-wide `MenuCache` must NOT cache the projected variant or be mutated. Standard `MenuService`/`MenuSyncService` preserve standard menu definitions and custom *additional* menu provenance as described in Gate 4.

The page resolver is also used by entry/list toolbar actions, row View/Edit, Quote→SO navigation, Sales/Procurement links, report return links and intercompany workbench; otherwise users see a custom menu but then jump back to the wrong standard page. Route descriptors must not embed unrestricted target URLs or accept unsanitized return links. Any company switch and changes to activated package/page binding invalidate the applicable tenant navigation state.

For **truly different menu trees**, define company-menu profile or namespaced *new action codes*, preserving the standard codes for standard business functions. Support can hide Sales, show Manufacturing and add "Receive Intercompany SO" to B while showing "Send to Production" to A. Hiding a standard menu is not server authorization. If a company requires standard function **disabled**, define an explicit company policy guard for that function rather than hiding the menu alone.

### N4. Which pages get customized and how

- If Company A changes only two SO fields, prefer common standard UI slots and a group-owned small component; no page clone.
- If Company B's production order entry is substantially different, a separate `SalesOrder_CompB.razor` in the **same project** is valid. Share layout, grid/toolbar, lookups and helper components in `GroupABC.Customization/Components` rather than copying hundreds of lines three times.
- Each page uses the standard `ISaSoService` for authorized saves and the standard transaction services for subsequent operations. **No direct SQL/EF and no copied posting or costing logic**.
- DLL group activation and per-company rule assignment are separate: A may run the group package with only A rules, B with B rules, C with C rules. An unbound company cannot call another company's custom rule/page merely because the DLL is loaded in the process.
- Intercompany A SO→B inbound SO/DR→WO and B invoice→A purchase invoice remains the **IC0–IC4 integration workflow**, not a direct `SalesOrder_CompA` method writing B's database.

### N5. Server security and failure semantics

1. At **every** direct custom route (including authorized admin), check `ErpAccess` + current trusted company/branch + package approved/version compatible/enabled + exact page assignment + ordinary `SA_SO` `ACCESS` (or relevant menu code) and action-level permissions for command endpoints. Admin role bypass of ordinary grants never bypasses package/company assignment.
2. Standard screens still exist. No UI-only validation is sufficient: the authoritative SO/PO services must apply company-specific required checks even if called through a standard route, a service/API, import, quote conversion or intercompany draft creation. If a customer *must not* access the standard UI, add a tested server-side redirect/deny guard on that route or do a separately scoped canonical route-host refactor; do not duplicate existing `@page` paths.
3. On an activated mandatory binding whose page is missing/incompatible/disabled, fail closed for the custom action and show a friendly message, not silent fallback to standard UI. For a company without any binding or extension activation, preserve standard page and service behavior.
4. Cross-company reads/writes, approval, SO-to-WO, posting/rollback and intercompany invoice matching must never be initiated by changing `CompanyCode`/tenant variables inside the current scope. Use the independent IC framework and the target tenant's authorized server service.
5. Report templates/data and custom fields must obey originating legal company authorization even if two companies share the same package. A loaded assembly is not proof of business authorization.

### N6. Mapping data, support UI and deployment

- Add `AdCompanyPageBinding` (or an equivalent additive table only after Gate 0 proof), with normalized explicit branch scope, logical menu code, screen kind, registered page ID, binding version, active flag, rowversion and update audit. Ensure the same legal company cannot have two active bindings for `(MenuCode, ScreenKind, BranchScope)`; define company fallback semantics when branch-specific support is disabled.
- Support UI: **Company customization mapping** screen: company lookup; package lookup (`GroupABC`); enabled status; mapping grid `SO List | SO Entry | Invoice List | Invoice Entry | PO List | PO Entry`; page variant dropdown `Standard`, `Company A`, `Company B`, `Company C`; permission/activation status; Preview Route, Test Access and Change History. Ordinary support never enters raw C# types/URLs. Mapping changes require explicit authority and audit.
- Publish ONE group RCL version. All companies sharing that assembly receive the new deployed assembly, while activation and bindings remain per company. Keep compatibility across A/B/C pages and package-wide version rollback tests; cannot roll back only one class in the same DLL.
- Group-specific APIs, if later introduced, require explicit authorized endpoints; separate remote integration worker is preferred for untrusted customer code and cross-instance intercompany transport.

### N7. Extra acceptance tests (mandatory, not optional)

| Scenario | Proof required |
|---|---|
| COMPA/B/C all enabled in one host | **Same single group DLL loaded once**; each company's menu `SA_SO` projects to correct page and correct new/edit/view/revise destinations; no separate builds. |
| COMPA direct URL to `/ext/groupabc/b/...` | Denied (even ADMIN); no B data loaded, no B business rule executed. |
| COMPB switches from B to A by URL/querystring | Signed-in company remains B; no cross-company query or spoofing. |
| Company with no customization | Normal standard Sales Order list and entry, unchanged actions and results. |
| Mandatory binding missing/broken | Clear support error, not silent fallback; unrelated companies unaffected. |
| A SO after quotation conversion or API import | A's authoritative server rule executes even if custom page not used. |
| B invoice posted / intercompany A PI matched | Only IC workflow performs company-crossing exchange; it does not copy stock/costing, auto-post or duplicate a target. |
| Re-sync menus / activate/deactivate package / switch user | Correct tenant menu projection, original standard `SA_SO` identity stable, no cached A route shown to B. |
| IIS `/erpweb`, direct deep links, refresh, back button | Correct routing, expected authorization, static RCL assets and `AppNavigation` path resolution. |
| Simultaneous A/B/C users in different circuits | No shared mutable company state; no menu/permission/payload leakage. |
| Different menus per legal company | B-only Receive Order / production menu never exposed/authorized for A, and A-only Send to Production never for B. |
| Standard posting/rollback/cost suite | All quantities, FIFO/WAC/standard CostLayer, posting, rollback, period and future-date results remain unchanged. |

**Stop/approval rule:** Gates 0, 1, 2, 4, **4A** implement the shared multi-company custom UI/RCL concept. Gate 3 implements narrow service validations. **IC0–IC4 remain separate and only they authorize intercompany automation.** Do not mark implemented until every route, menu, company isolation and regression test has real execution evidence on SQL Server/IIS. Do not describe the design as approved-for-implementation 10/10 absent Gate 0 evidence.

---

## M. External technical references

- Microsoft Learn — **Create a .NET application with plugins**, explains `AssemblyLoadContext`, `AssemblyDependencyResolver`, dependencies, and explicitly cautions that untrusted code cannot be safely loaded in-process: https://learn.microsoft.com/en-us/dotnet/core/tutorials/creating-app-with-plugin-support
- Microsoft Learn — **Blazor routing / additional assemblies**, requires coordinating `Router.AdditionalAssemblies` and `MapRazorComponents(...).AddAdditionalAssemblies(...)` for discoverable components: https://learn.microsoft.com/en-us/aspnet/core/blazor/fundamentals/routing?view=aspnetcore-10.0

**Review conclusion:** The current architecture is a good foundation, but a *safe DLL extension framework and intercompany orchestration framework do not yet exist*. The safest practical implementation is configuration-first, trusted startup-loaded rule assemblies, narrow transaction-level validators, company-scoped entitlements, and separately tested published UI RCLs. This plan is deliberately not labeled "APPROVED 10/10" without Gate 0 evidence and SQL regression results.
