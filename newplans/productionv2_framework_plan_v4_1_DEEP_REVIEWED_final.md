# PRODUCTIONV2 — CUSTOMER EXTENSION FRAMEWORK (v4.1 Independent Repository Re-Review)

**Status:** **APPROVED FOR GATE 0 EVIDENCE & THROWAWAY POC ONLY.** Gates 1+ remain ON HOLD until independently reviewed executable Gate 0 evidence passes. Framework-only approval: **NOT an approval for intercompany IC1+, invoice POST/ROLLBACK hooks, stock, costing, or WIP modifications.**  
**Repository Baseline:** `mokth/net10projectTemplate`, branch `productionv2` (remote HEAD `f398c43d2fe8598a229b1d21b8fcfdc13ce56c64` verified 2026-12-08; Gemini v4.0 baseline `34c62d5c0e902f95e889523a0ca6fe619c1340e4` verified 2026-11-24 is stale). **Mandatory:** Before every gate, inspect the current local checkout and remote branch, record both SHAs, and reconcile any drift.  
**Stack:** .NET 10 / Blazor Web App (Interactive Server) / DevExpress Blazor 26.1.4 / EF Core SQL Server / IIS (`/` and `/erpweb`).  
**Goal:** Support per-company custom Sales/Procurement screens, menus, reports, and validation rules for multi-company customer groups using **one upgradable standard ERP codebase** and **one group-level Razor Class Library (RCL)**—without forking core services or touching posting, costing, stock, or WIP.

> **Scope note / critical handoff:** This is a **CUSTOMER EXTENSION FRAMEWORK ONLY** plan. Intercompany document exchange (A SO → B SO/demand → DR/WO; B posted Sales Invoice → A Purchase Invoice proposal) requires a separate, independently reviewed **`ProductionV2_Intercompany_Orchestration_Plan_v4.0.md`**. That companion file was **not provided** with this review and could not be found under that title in the accessible Library. Therefore its requirements and implementation readiness are **UNVERIFIED**; do not infer that this framework implements intercompany. Until the companion is reviewed, **keep the previous combined v3.4 intercompany safeguards as requirements to reconcile**, including cumulative partial-dispatch quantities, `DispatchBatchId`, target idempotency/unknown-outcome reconciliation, customer/vendor/item/UOM/tax mapping, proper A PO/receipt/PI matching, and no direct stock/costing effects. Do not automatically implement IC1+ from this file.

---

## 1. Executive Architecture & Hard Boundaries

### 1.1 Three-Tier Customization Model (Small-Change-First)
1. **Configuration-first:** Reuse `AppSettingCatalogue`/`IAppSettingService`, standard roles, and report templates for labels, defaults, and routine toggles. Never write custom code for configurable behavior.
2. **Server Business-Rule Modules:** Trusted, versioned validators implementing narrow immutable-context contracts. Core ERP services (`SaSoService`, `PoOrderService`) remain the **sole** owners of save, numbering, locking, allocation, transactions, posting, and rollback.
3. **One Group RCL (UI & Rules):** A customer group (e.g., `COMPA`, `COMPB`, `COMPC`) shares **one** RCL project (`GroupABC.Customization`).
   * **UI-Slot-First Rule:** If a company only needs 1–2 extra display notices or panels, use a bounded component slot on the standard page. Clone a full `SalesOrder_CompX.razor` page **only** when the workflow/layout genuinely diverges.
   * **v1 Packaging:** Publish-time referenced RCLs compiled and deployed with the host release via an explicit allowlist. Dynamic folder `AssemblyLoadContext` loading is **out of scope for v1** (deferred to a separate post-v1 PoC). Never double-load a host-referenced assembly.

### 1.2 N-Customer Scaling Strategy (MSBuild / Release Topology — CONDITIONAL PROPOSAL, NOT YET PROVEN)
To prevent `ErpWeb.csproj` from bundling unrelated customers' proprietary RCLs:
* `ErpWeb` uses an optional MSBuild property (e.g., `-p:CustomerGroupPackage=GroupABC`) or per-customer publish profile that conditionally attaches the target customer group's `ProjectReference` / package reference at build/publish time.
* Standard core builds (`-p:CustomerGroupPackage=`) compile with zero customer RCLs and an empty allowlist.
* Gate 0 must prove this conditional publish graph cleanly produces both a standard build and a `GroupABC` build, with identical standard-core assemblies where possible and an explicit deployed package/version inventory.
* **Important tradeoff:** A separate publish profile per customer group creates **different host release artifacts**. One source codebase does not mean one identical binary distributed to every customer. Demonstrate your intended operating mode: (a) each IIS deployment ships zero/one approved group RCL, or (b) a single host intentionally serves several approved groups. For (b), a singular `CustomerGroupPackage` property is insufficient: prove an explicit multi-package allowlist/build graph and per-group activation isolation. Neither mode may accidentally include another customer's proprietary RCL.
* Require deterministic release fingerprints (core commit, NuGet package locks, RCL build/assembly hash, package manifest, static assets, publish profile) and smoke-test core-only vs group builds. Build the RCL in its own customer-controlled repo/package when necessary; no customer source must be copied into the standard core repo.
* v1 is **re-publish + IIS restart** for deploying or updating RCL code, not drop-in single DLL or live replacement.

### 1.3 Non-Negotiable Core Ownership Matrix

| Domain | Permitted in Extension | Strictly Forbidden |
|---|---|---|
| **SO / PO / PR** | Fail-closed validation on canonical fields; request existing approval workflow; UI slots or bound full pages calling standard services. | Replacing/decorating core services; suppressing core validation, numbering, locking, rowversion, PR/CJ consumption, or audit. |
| **Sales / Purchase Invoice & DO** | Gate 4A: read-only/link views only. **Gate 4B (separate approval):** full custom Invoice UI delegating strictly to *unchanged* `ISaInvoiceService`/`IPoInvoiceService`. | Adding extension hooks to `POST`/`ROLLBACK`; mutating posted financials, tax, currency, or e-invoice rules. |
| **Inventory / Costing / Production** | Read-only inquiries/reports only. | Any write or hook touching `IvInventoryPostingService*`, `StockPostingCoordinator`, `CostLayer`, `IvBalLoc`, WIP, period close, or future-date guards. |
| **Database** | Core-approved service interfaces; host-owned extension metadata tables. | Referencing/injecting `AppDbContext`, `DbContext`, `SqlConnection`, `DbConnection`, or `IServiceProvider` service-locator patterns in any RCL. |

---

## 2. Verified Repository Seams & Project Reference Graph

### 2.1 Verified Codebase Realities (Must Be Preserved)
* **Composition Root:** `ErpWeb.Core` must reference **only** `ErpWeb.Extensions.Abstractions` (never `Extensions.Host`). **`ErpWeb/Program.cs` is the production composition root** registering `IExtensionValidationDispatcher` after `AddErpWebCore(...)`. Preserve the existing concrete-and-interface shared instance registration for `SaSoService` / `PoOrderService`; tests must also explicitly register a known-empty dispatcher when custom rules are disabled, never silently bypass a missing required dispatcher.
* **Blazor Routing:** Validated RCL assemblies must be passed to **both** `MapRazorComponents<App>().AddAdditionalAssemblies(...)` in `Program.cs` **and** `Router.AdditionalAssemblies` in `Routes.razor`.
* **Actual Blazor Lifecycle:** Entry pages (`SaSo.razor.cs`, `SaInvoice.razor.cs`, `PoOrder.razor.cs`) call `LoadAsync()` in **`OnParametersSetAsync`**, whereas list pages (`SaSoList.razor.cs`) begin work in **`OnPageInitializedAsync`**. Route/entitlement guards must execute **before either entry point** can query data or trigger side effects.
* **SO Entry Paths:** `SaQtService.ConvertToSoAsync` locks the accepted quote and calls concrete **`SaSoService.ImportQuotationSnapshotAsync(db, ...)`** with **frozen quotation values**—it does *not* call `SaveNewAsync`. The importer owns NO transaction and its parent converter owns the transaction; hooks must preserve that ownership. **Correction of Gemini Gate 0 wording:** There is NO `SaQtService.ImportQuotationSnapshotAsync` method. Also, `SaSoSaveRequest` has `ProjId`, `Ref1`, `CustPo` (already required by `PrepareLinesAsync`), and **no `DeptCode`**.
* **PO Entry Paths:** Both `PoOrderService.SaveNewAsync` and `SaveNewFromSourcingAsync` delegate to **`SaveNewCoreAsync`** (with `PoSourcingPoSaveHook` and active `ProcurementApprovalService` guards).
* **Menus & Security:** `MenuSyncService` soft-disables DB menu rows absent from `menus.xml`. `MenuCache` is global/process-wide. `AccessRightService` grants `ADMIN`/`SYSTEM_ADMIN` ordinary RBAC bypass—therefore, company activation and page/menu entitlement must be enforced independently of `ADMIN`. `NavigationService` also runs `IPurchaseSourcingFeatureGuard`, which must be composed, not replaced.

### 2.2 Source freshness and regression delta (re-verified 2026-12-08)
* The current remote `productionv2` branch is **`f398c43d2fe8598a229b1d21b8fcfdc13ce56c64`**, not v4.0's `34c62d5...`. Repository tree comparison shows **837 changed/additional/deleted paths** since `34c62d5...` (GitHub trees: 4552 → 4945 paths), including `PoInvoiceService`, `SaInvoiceService`, `SaDoService`, `PoCdnService`, several purchase costing files, and `AppDbContext`. These changes materially increase Gate 4B/IC document-link regression coverage; do NOT reuse an old service/DB map as current evidence.
* Still verified on the current remote: `ErpWeb/Program.cs`/`Routes.razor` register only standard `ErpWeb.UI` assembly, `ErpWeb.UI.csproj` targets net10.0 and uses `DevExpress.Blazor 26.1.4`, `PoOrderService.SaveNewCoreAsync` is shared by normal and sourcing POs, and Quote→SO is handled through the `SaSoService` snapshot importer. No implemented extension host / group RCL was found in the current recursive branch tree.
* **Evidence limit:** Only remote repository source/tree were inspected here. Local checkout status, IIS hosting, disposable SQL database, and compiled PoC are **NOT verified**. Gate 0 must reconcile these and recheck branch HEAD before its own work.

### 2.3 Allowed Project Reference Graph (CI-Enforced)
* `ErpWeb.Extensions.Abstractions` → BCL (+ minimal ASP.NET Core Components abstractions if needed). **Zero ERP references.**
* `ErpWeb.Core` → `ErpWeb.Extensions.Abstractions`.
* `ErpWeb.Extensions.Host` → `ErpWeb.Extensions.Abstractions`, `ErpWeb.Core`, `ErpWeb.Model`.
* `GroupABC.Customization` (Group RCL) → `ErpWeb.Extensions.Abstractions`, `ErpWeb.UI`, and approved `ErpWeb.Core` service interfaces/DTOs.
* `ErpWeb` (Host) → Host projects + conditionally referenced Group RCL.

**Dependency graph constraints:** `ErpWeb.UI` already directly references `ErpWeb.Model`; an RCL referencing UI therefore has transitive access to model assemblies. Do NOT claim runtime sandboxing or no transitive model dependency. Guard only approved source/IL references and types; run a negative fixture test. In-process first-party RCL code must be vetted and restricted at release signing/allowlisting level.

**CI Boundary Test (`ExtensionArchitectureBoundaryTests.cs`):** Fails CI on any direct reference/IL invocation of `AppDbContext`, `DbContext`, `SqlConnection`, posting/costing internals, or unguarded `@page` components in extension assemblies. *(Note: In-process managed DLLs are trusted, code-reviewed first-party assemblies; CI tests are defense-in-depth, not a sandbox.)*

---

## 3. Contracts, Versioning, Caching & Circuit Safety

### 3.1 Decoupling Build Hashes from Behavioral Versions (Anti-Outage Rule)
* **Startup Integrity:** Verify a **trusted external release manifest** (not an assembly-self-reported hash), assembly hash/allowlist, package ID, actual deployed assembly version, `HostContractVersion`, and duplicate ID/`@page` collisions at startup. Never treat `BehaviorVersion` as a substitute for integrity or approved capabilities.
* **Binding Provenance (`BehaviorVersion`):** Bind `AdCompanyPageBinding` and `AdCompanyRuleBinding` to an explicit semantic **`BehaviorVersion` (integer, e.g., `1`)** declared on the `ExtensionPageDescriptor` / `ExtensionRuleDescriptor`—**NOT** to a binary/manifest build hash.
  * Routine CSS/bugfix republishes keep `BehaviorVersion = 1` and continue working seamlessly without locking out users.
  * Breaking behavioral changes bump `BehaviorVersion = 2`, causing stale bindings to fail closed until an administrator explicitly migrates/approves them.
  * **Version governance:** A vendor can accidentally change behavior without increasing a declared integer. CI must compare published descriptor/rule contract fingerprints and require release-owner approval for any behavior-affecting difference left at the same `BehaviorVersion`. The binary hash remains mandatory for integrity and diagnosis but does not gate harmless republish of the same behavior version. Record historical release-to-behavior-version mapping in support diagnostics.
  * **Single runtime package version:** Since v1 uses host-referenced RCL assemblies, don't claim that multiple versions of the same group can be live-loaded for different companies. The database must reject activation of a version not actually installed in that host release. The package/version schema supports history, not automatic side-by-side runtime assembly loading.

### 3.2 Immutable Snapshots & Pre-Lock Pinning
* **True Immutability:** Projection snapshots (`ExtensionDocumentSnapshot`) must use `ImmutableDictionary<string, string?>` and `ImmutableArray<ExtensionLineSnapshot>`—never wrap mutable EF entities or mutable request objects in `IReadOnlyDictionary`.
* **Blazor Server Circuit Safety:** `Scoped` services live for the entire SignalR circuit. Never cache mutable activation/binding state on a circuit-scoped service.
* **Revocation & Locking Protocol:**
  1. `AdExtensionCacheState` stores a `CacheVersion` (`bigint`) **keyed per `CompanyCode`** (plus a `GLOBAL` key for package status) so toggling Company C does not churn Company A/B's cache.
  2. Admin changes to activation, bindings, or settings must commit the binding change, immutable `AdExtensionOperationAudit` row, and `CacheVersion` bump in **one atomic SQL transaction**.
  3. **Before** starting an owning SO/PO/Quote SQL transaction or acquiring document/PR locks, the dispatcher checks **both the company and GLOBAL `CacheVersion` from the authoritative SQL database** (or an equivalently proven consistent state), verifies package compatibility/approval, and pins an immutable rule snapshot. If an enabled mandatory binding exists and version validation cannot be completed, the affected operation must fail closed; no TTL-only approval.
  4. Inside the transaction (after canonical validation/locks, before numbering/commit), execute CPU-only rules against the pinned snapshot. **Zero secondary config DB queries under document locks.**
  5. **Guarantee:** Any operation *started after* a completed revocation sees the new policy or fails closed; an in-flight operation finishes under its pinned snapshot. Define "started" precisely as the authoritative version-snapshot read. A concurrent revoke can commit after that read; no impossible claim of canceling already-running transactions.
  6. Validate immutable snapshots against **canonical post-lock transaction values** at the existing service seams, not client-requested totals; only CPU-only rule predicates inside the lock. If a rule requires current database facts, acquire a core-authorized, transaction-consistent fact projection through a separately reviewed hook design; never expose DbContext, hold arbitrary HTTP calls under locks, or silently use stale pre-lock facts.
  7. Include company+branch+package/version/action in cache keys; per-company version invalidates branch overrides, GLOBAL version invalidates package approval. An explicit branch denial overrides a company wildcard; invalid/missing branch cannot gain wildcard activation. Atomic changes require rowversion, audit before/after, and the relevant version bump.

### 3.3 Core Metadata Schema (Additive Only, Idempotent SQL)
1. `AdExtensionPackage`: `(ExtensionId, Version)`, `HostContractVersion`, `PackageStatus`, `AssemblyName`, `RowVersion`.
2. `AdExtensionActivation`: `(CompanyCode, BranchScope, ExtensionId)` where `BranchScope = '*'` for company-wide (explicit branch overrides `'*'`), `Version`, `IsEnabled`, `RowVersion`.
3. `AdCompanyRuleBinding` *(Gate 3)*: `(CompanyCode, BranchScope, ExtensionId, RuleId)`, `BehaviorVersion`, `IsEnabled`, `IsMandatory`, `PriorityOverride`, `RowVersion`.
4. `AdExtensionSetting`: `(CompanyCode, BranchScope, ExtensionId, SettingKey)`, validated value, `RowVersion`.
5. `AdExtensionMenuOwnership` *(Gate 4)*: `MenuId`, `ExtensionId`, `Version`, `SourceDefinitionId` (protects extension menus from `MenuSyncService` soft-disable).
6. `AdCompanyPageBinding` *(Gate 4A)*: `(CompanyCode, BranchScope, LogicalMenuCode, ScreenKind)` (`LIST`, `ENTRY`, `MENU_VISIBILITY`), `ExtensionId`, `PageId` (or `'STANDARD'`), `BehaviorVersion`, `IsMandatory`, `IsHidden` (**UI presentation only, never an API deny**), `IsActive`, `RowVersion`.
7. `AdExtensionOperationAudit`: immutable actor, tenant, package/rule/page, action, outcome, correlation ID, before/after state.
8. `AdExtensionCacheState`: `ScopeKey` (`CompanyCode` or `'GLOBAL'`), `CacheVersion` (`bigint`), `UpdatedUtc`.

**DDL & lifecycle contract:** All tables are extension-owned/additive with idempotent SQL scripts and matching EF configurations; no alterations to core cost, stock, production or financial tables, triggers, or existing `SaveChanges` ownership guards. Define unique indexes, foreign keys (including package/manifest identity where feasible), rowversion and branch wildcard precedence; define explicit active-version constraints and audit after/before values. Admin activation change + audit + cache bump must either all commit or all roll back. Package shutdown must not silently reroute an active *mandatory* binding to the standard page or weaken required validation. Include database backup/restore, SQL script rollback, package rollback and support recovery guidance.

---

## 4. Phased Execution Gates & Stop Rules

**Rule:** Implement one gate at a time; stop for evidence review after each gate.  
* **UI-only path (A/B/C SO & PO screens):** `Gate 0 → Gate 1 → Gate 2 → Gate 4 → Gate 4A`
* **UI + Server Validation path:** `Gate 0 → Gate 1 → Gate 2 → Gate 3 → Gate 4 → Gate 4A`
* **Writable Custom Invoice UI:** Add independently approved **`Gate 4B`**.

### Gate 0 — Evidence & Throwaway PoC (**NO production code changes**)
1. Record local vs. remote `productionv2` SHAs (remote source recheck currently **`f398c43d2fe8598a229b1d21b8fcfdc13ce56c64`**) and audit all direct/concrete callers of `SaSoService` (including `SaSoService.ImportQuotationSnapshotAsync` invoked from `SaQtService.ConvertToSoAsync`), `PoOrderService.SaveNewCoreAsync` / `SaveNewFromSourcingAsync`, and `ProcurementApprovalService`. **Do not use the nonexistent `SaQtService.ImportQuotationSnapshotAsync`.**
2. Map exact transaction, locking, and `DocumentNumberingService` behavior for SO, Quote→SO, PO, and sourced PO to prove rejected validations leak zero document numbers.
3. Verify hosting topology (single vs. multi-node IIS) and prove `.NET 10` Blazor Web App behavior for:
   * Conditional MSBuild publish (`-p:CustomerGroupPackage=GroupABC` vs. empty standard build).
   * `MapStaticAssets()` / scoped CSS / `_content/GroupABC.Customization/...` under both IIS `/` and `/erpweb`.
   * SSR prerender vs. interactive SignalR redirect in `OnParametersSetAsync` (handling `NavigationException` cleanly with zero double-loads).
4. Inspect both entry/list Razor lifecycles and prove **authorization BEFORE** `LoadAsync`/grid/attachment/lookup/e-Invoice initialization. Test SSR prerender, interactive re-navigation, stale circuits, direct URLs, admin bypass, and malformed/broken mandatory bindings; a child `<MenuAuthorize>` check alone cannot guarantee the parent's `OnParametersSetAsync` did not already load data. Decide a **non-overridable central guard/wrapper** or equivalently verified lifecycle pattern with source-level and routed test coverage.
5. Run compile-only PoC for **both** deployment modes: vanilla host with no group RCL; conditional one-group host with assets/versioned allowlist; and (only if the deployment requires it) multiple-group host. Verify no RCL in standard publish output and no unregistered RCL load, and test startup failure for mismatched manifest/hash/route.
6. Measure scope of UI reuse: identify which DevExpress toolbar/grid/lookup/confirmation logic can be shared without copying the 900-line SO implementation; present minimal slot-versus-full-page decision for A/B/C. Audit all existing standard links and list actions that can navigate to entry pages.
7. Produce `docs/extension-framework/GATE0_EVIDENCE.md`, `CALL_GRAPH.md`, `ROUTE_LIFECYCLE_PROOF.md`, `RCL_PUBLISH_MATRIX.md`, `RULE_SEAM_DESIGN.md`, `DB_DELTA.md`, `TEST_BASELINE.md` with command outputs/screenshots/commit SHA and gate PASS/FAIL. **STOP** if numbering leaks on rejection, a DI graph cycles, route authorization runs after data access, or publishing fails under `/erpweb`.
8. Establish a **companion-plan dependency checkpoint**: framework Gate 0 does not count as intercompany IC0. Do not enable any Send/Receive/Intercompany endpoint until the separate intercompany plan and its current-repo transaction/topology investigation are approved.

### Gate 1 — Foundation (Zero Business Transaction Changes)
* Add `ErpWeb.Extensions.Abstractions`, `ErpWeb.Extensions.Host`, and `ErpWeb.Extensions.SampleGroup` (no-op test fixture RCL). Ensure a **zero-package** installation is compatible with the standard ERP and does not require customer-specific dependencies.
* Wire composition root in `ErpWeb/Program.cs` only; add `AdExtensionPackage`, `AdExtensionActivation`, `AdExtensionOperationAudit`, `AdExtensionCacheState`.
* Add `ExtensionArchitectureBoundaryTests.cs` (including an intentionally malicious fixture that must fail CI).
* **Pass:** Existing ERP test suite green with zero extensions enabled; DI graph/route registry validated; negative malicious fixture fails by design; published standard build includes no group code/assets; no mutation of stock, financial or production tables.

### Gate 2 — Tenant Activation, Settings & Support UI
* Implement `AdExtensionActivation`, `AdExtensionSetting`, atomic audit + per-company `CacheVersion` bump, and branch-over-wildcard resolution.
* Build DevExpress `Extension Management` admin page (no raw C# types, JSON editors, or arbitrary DLL upload buttons). Separate global package approval from company-level enablement.
* **Pass:** Toggling activation mid-circuit takes effect on the next protected operation; Company A enabled / Company B disabled isolated, including `ADMIN`. Explicit branch denial overrides wildcard. A DB outage cannot silently skip an enabled mandatory rule. Concurrent admin edits produce a rowversion conflict rather than split binding/audit/cache state.

### Gate 3 — SO / PO Server Validation Pilot *(Optional — only if custom server rules required)*
* Add `AdCompanyRuleBinding`. Pilot on real canonical fields: e.g., Company A requires `ProjId` or `Ref1` on specific SO categories (never fabricate `DeptCode` or duplicate existing `CustPo` checks); Company B requires a supplier PO remark.
* Wire `IExtensionValidationDispatcher` into `SaSoService` (ordinary + explicit pinned-snapshot parameter into `ImportQuotationSnapshotAsync` preserving frozen quote totals) and `PoOrderService` (`SaveNewCoreAsync` + update/revise, preserving `PoSourcingPoSaveHook`, PR/CJ consumption, attachments and existing procurement approvals). **For Quote→SO the calling `SaQtService.ConvertToSoAsync` must resolve/pin the snapshot BEFORE its owning transaction, then pass it to the concrete `SaSoService` importer; update all affected constructor/test fixtures.**
* **Pass:** SQL Server tests prove zero leaked numbers on rejection (verify current numbering uses the caller DB transaction), zero repricing on Quote→SO, exactly-once validator execution on every appropriate manual/revision/quote-import/PO-sourcing path, no PR/CJ quantity or attachment state changes after rejected save, no changed pricing/stock, and fail-closed behavior on mandatory rule faults. A newly enabled rule that blocks an already ACCEPTED quote conversion must produce an explainable and auditable error, never silently reprice.

### Gate 4 — Extension Menus, Structural Page Guards & Blazor Routing
* Implement `AdExtensionMenuOwnership` and update `MenuSyncService` so owned menus survive XML sync and retired package menus are cleanly disabled.
* Keep `MenuCache` immutable; filter namespaced menus by company activation + ownership even for `ADMIN`.
* Build structural `ExtensionPageBase`/verified route wrapper enforcing the 5-part server entitlement check (`ErpAccess` + trusted tenant + active package + active binding + menu permission) before lifecycle data loads. **Do not treat `<MenuAuthorize>` child-rendering as a pre-load guard**; parent entry `OnParametersSetAsync` and list `OnInitialized` may already have run. A route/guard denial must make zero business-service calls. Add reflection + routed integration tests proving zero unauthorized service calls.
* Wire `AddAdditionalAssemblies` in `Program.cs` and `Routes.razor`; verify `/` and `/erpweb` static assets.

### Gate 4A — Single Group RCL with Company A / B / C Variants
* Build `GroupABC.Customization` containing `SalesOrder_CompA/B/C` (and optional PO variants) with `ExtensionPageDescriptor`s and `AdCompanyPageBinding`.
* Update `NavigationService` to project `SA_SO` URLs per company without mutating `MenuCache` or `dbo.Menu.Route`.
* Add central pre-load redirect guards on standard SO/PO entry (`OnParametersSetAsync`) and list (`OnPageInitializedAsync`) pages so bound companies hitting standard URLs redirect cleanly (or fail closed if mandatory binding is broken). **Guard before** setting `_loadedKey`, constructing grid/lookup state, or calling service; handle SSR-prerender and interactive navigation without redirect loops or parent/child race. Do not mutate global `MenuCache`/`dbo.Menu.Route`.
* **Pass:** Single RCL loaded once; A/B/C see their own screens, New/Edit/View/Revise/List correctly route, direct cross-company URLs denied even for `ADMIN` with zero data reads, unbound fourth company unchanged; copy/quote/report/deep links/return URLs remain valid; `/erpweb` path/refresh/back links work; stock/costing regression green. **Writable Invoice screens remain disabled.**

### Gate 4B — Writable Custom Invoice UI *(Independent Approval)*
* Implement `SalesInvoice_CompA/B` / `PurchaseInvoice_CompA/B` delegating strictly to unchanged `ISaInvoiceService` / `IPoInvoiceService`.
* Require an independently approved **full UI-to-service parity matrix** (New/Edit/Delete/View/Save/Post/Rollback and available Cancel/Close; invoice import from SO/DO and standalone paths, partial billing, shipments, stock allocations, rowversion, e-invoice/MyInvois lock, attachments where present, tax/currency/rounding, approval if applicable, period/future-date guards, downstream credit/debit notes, refunds/returns and action permissions). Current `SaInvoiceService` and `PoInvoiceService` have changed since v4.0 baseline: re-trace at Gate 4B. SQL Server regression must prove identical `CostLayer`, posting, rollback, valuation, FIFO/WAC and downstream outcomes; the custom page must call **only unchanged existing invoice services**, never duplicate their POST/ROLLBACK logic.

### Gate 5 & Gate 6 — Optional Custom Fields / Approvals & Support Operations
* **Gate 5:** Typed custom fields (atomic with owning transaction + revision-aware) or outbox post-commit workflows—requires separate design approval.
* **Gate 6:** Compatibility matrix, admin health dashboard, IIS release/rollback SOP, and support decision tree.

---

## 5. Verification Commands & Final Acceptance

```powershell
dotnet restore ErpWeb.slnx
dotnet build ErpWeb.slnx -c Release --no-restore
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build
```

All gates require real build, unit, architecture, and disposable SQL Server integration test output—never mark a gate PASS from source inspection alone.

---

## 6. Mandatory Regression, Permissions, and Rollback Matrix (v4.1 addition)

| Risk / scenario | Test / expected result |
|---|---|
| No RCL / disabled extension | Standard SO, Quote→SO, PO, sourced PO, PR, DO, Invoice, Production and Inventory remain functionally identical to baseline; zero code/assets from other groups in standard publish. |
| Company A/B/C & unbound D | One RCL supplies only each company's configured pages and rule IDs; D keeps standard UI; forged URL company or page variant never overrides trusted claims. |
| Menu sync & permission | Owned namespaced menu survives XML sync, retired/disabled menu does not, no change to standard menu lifecycle, `ADMIN` bypass never overrides package activation or page entitlement. |
| Standard route / direct custom route | Authorization, company binding, action rights checked **before business data load** on `OnInitializedAsync`/`OnParametersSetAsync` and SSR/interactive re-navigation; zero leaked read/modify side effects. |
| Dynamic disabling / global package revocation | Next operation after a completed change resolves correct *company and GLOBAL* version; in-flight operation follows pinned snapshot; no partial admin mutation or silent rule bypass on database error. |
| SO Create/Edit/Revise/Delete & Quote→SO | Canonical checks remain authoritative; frozen quote money/line quantities untouched; rejected custom rule leaves no new SO, source quote consumption or leaked numbering; rowversion and duplicate guards preserved. |
| PO Create/Edit/Revise/Cancel and sourced PO | Shared `SaveNewCoreAsync` + sourcing hooks + procurement approval/PR/CJ locks preserved; rejected validation leaves no allocated PR/CJ, PO, attachment reassignment, numbering or dangling temp draft side effects. |
| Invoice UI (Gate 4B only) | Custom UI faithfully invokes approved standard service paths, respects e-invoice, partial shipments and cost settlements; no unauthorized Post/Rollback, no change in stock or costing. |
| Stock/costing/production | Compare baseline and extension-enabled `IvBalLoc`, `CostLayer`, valuation/replay/StockPosting, WIP, production issue/FG/rollback, closed-month/future-stock and accounting-period results using disposable SQL datasets and existing xUnit fixtures; no protected domain service changes. |
| Package upgrade / rollback | CSS-only republish may keep BehaviorVersion but hash/version audit changes; breaking semantics must bump descriptor BehaviorVersion and require binding migration; rollback includes host/RCL/assets/config metadata, old package fail-closed for incompatible binding. |
| IIS path & publish profile | Compile/publish standard and GroupABC, verify `_content` and scoped CSS at `/` and `/erpweb`, SSR + SignalR, direct deep links, forced refresh, browser back, duplicate `@page` rejection, startup allowlist/hash. |
| Multi-instance / security | If same DB/multi IIS nodes, no activation cache bleed; if multiple physical databases, no assumed dynamic DB routing; any integration identity or cross-company command belongs to companion IC plan and must pass separate approval. |

### Required execution artifacts per gate

- `docs/extension-framework/GATE{N}_RESULT.md`: exact local+remote SHA, changed files, transaction+menu+route call graph, baseline vs after results, tests run with exact command/output, SQL scratch DB, observed PASS/FAIL, defects, rollback path, and reviewer sign-off.
- Source-level and routing tests are **not substitutes** for EF/SQL integration tests or IIS publish/SSR/interactive tests. Testing authorizes a subsequent gate only after a human reviewer accepts real evidence.
- No changes to existing `IvInventoryPostingService*`, `StockPostingCoordinator`, `CostLayer`, `IvBalLoc`, production WIP/FG/IP/WI/rollback, `SaInvoiceService`/`SaDoService` POST/ROLLBACK, `PoInvoiceService` cost settlement or core tax/e-invoice logic without a **separate approved plan**.

## 7. Companion Intercompany Plan Handoff (mandatory for original A/B/C business goal)

The original user requirement includes intercompany exchanges. **That business outcome will NOT be delivered by Gates 0–6 of this framework plan alone.** The named `ProductionV2_Intercompany_Orchestration_Plan_v4.0.md` must be supplied and independently checked against the **current** repository and signed off, then it must explicitly retain the following from the combined v3.4 plan:

1. Scope legal companies vs branches vs IIS instances vs databases; authenticated target service identity; no tenant impersonation or arbitrary cross-DB switching.
2. Correct commercial sequence A SO / A PO to B → B SO/demand → B existing DR→WO → B normal DO/Invoice → A receipt when required and A Purchase Invoice draft; B invoice **never automatically becomes A PO or inventory receipt**.
3. Partner/customer/vendor/item/UOM/currency/tax/warehouse mappings, target compulsory fields and price/receipt-invoice tolerances.
4. `DispatchBatchId` for each intentional send, idempotent retry `RequestId`, locked cumulative document-line allocation (e.g. original SO 100 → allowed 60 then 40; simultaneous 60+60 rejects oversend), across all target relationships. Documentary dispatch does not touch stock/reservation.
5. Durable outbox/inbox/exchange links, source revision identities, audit, retries, target-side idempotency only where proven, and **`CreationUnknown/ReconcileRequired`** for any crash between target creation and link persistence; never blind retry.
6. Posted/credited/rolled-back source invoice events, downstream accounting/doc matching, partial deliveries, open/closed periods, chronological stock/cost evidence; no side effects on protected cost/WIP/stock write services.
7. Separate IC0 evidence and IC1–IC4 sign-off, with its own implementation deliverable and SQL Server crash/concurrency test suite. Do **not** treat the framework Gate 0/4A as IC0 acceptance.

## 8. Independent Review Verdict

- **Gemini Neon v4.0:** Good architecture refinement (separate intercompany responsibility; one RCL per group; UI slot first; explicit behavioral compatibility), but **NOT an implementation-ready 10/10**.
- **Repository alignment:** Partial/stale source baseline; current remote SHA `f398c43d2fe8598a229b1d21b8fcfdc13ce56c64`, not `34c62d5...`; corrected the `SaSoService.ImportQuotationSnapshotAsync` caller/owner and refreshed downstream change risks.
- **Approval:** **Gate 0 throwaway evidence work ONLY**. Gates 1+ need Gate 0 results and independent approval; IC0/IC1+ are not covered by the uploaded Gemini framework file; Gate 4B requires its own invoice review. No approved change to costing, inventory, production, posting or rollback code.
