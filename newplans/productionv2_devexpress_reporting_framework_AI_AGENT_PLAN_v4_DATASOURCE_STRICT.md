# productionv2 — DevExpress Reporting Framework
## Strictly Reviewed AI Coding Agent Plan — v4 (Hybrid report data sources, customization-at-scale, support-first, gated)

**Repository:** `mokth/net10projectTemplate`  
**Target branch:** `productionv2` only  
**Status:** **PHASE 0 ONLY APPROVED. Phases 1–6 BLOCKED until repository evidence, integration spike and baseline tests pass. NOT APPROVED 10/10.**  
**Goal:** Shared, secure, support-friendly document and operational reporting without changing transaction accounting, costing, posting, or stock logic.

### 0. Verified facts and evidence boundary
Directly fetched from `productionv2`:
- `ErpWeb.Report/ReportAssemblyMarker.cs` contains only a marker with a comment that report definitions will live here.
- `ErpWeb.Report/ErpWeb.Report.csproj` targets `net10.0`, references Model and Library, and **does not currently reference DevExpress Reporting packages**.
- `ErpWeb.UI/ErpWeb.UI.csproj` targets `net10.0`, references `ErpWeb.Report`, and has `DevExpress.Blazor` **26.1.4**.
- `ErpWeb/ErpWeb.csproj` includes `DevExpress.Blazor` 26.1.4 (inspected excerpt).
- `ErpWeb/Program.cs` registers `AddRazorComponents().AddInteractiveServerComponents()`, `AddDevExpressBlazor`, MVC, cookie authentication, `UseAntiforgery`, and many existing Sales/Procurement/Inventory export endpoints; optional `AppBasePath` is applied before middleware, and Razor components use Interactive Server.
- `ErpWeb.Core/Menus/MenuAccessRight.cs`: `Can(permissionCode)` requires `CanAccess` and the permission code.
- The currently inspected `ErpWeb/Program.cs` does **not** register a DevExpress Reporting viewer/designer service or endpoint; check other startup extension files before concluding reporting is absent.
- `ErpWeb.Core/Menus/PermissionCodes.cs` defines `PRINT`, `EXPORT`, `EMAIL`, `VIEW_COST`, `VIEW_PROFIT`, `VIEW_PRICE` and others.
- Branch `productionv2` exists.

**Not yet verified:** complete print flows, tenant/company/branch identifiers and database selection, legal document entities, existing export/PDF libraries, current navigation, report licenses/versions, authentication for reporting endpoints, document lifecycle semantics, e-Invoice fields, attachments, existing schema conventions. GitHub code search was available but indexes the default branch; its results MUST NOT be treated as evidence of `productionv2` implementation. All further decisions require direct productionv2 inspection.

### 1. Non-negotiable boundaries
1. No changes to posting, rollback, FIFO/CostLayer, IvBalLoc, WIP, GL, tax calculation, rounding, stock reservation, month-end, or business dates.
2. Reporting reads authorized **persisted/authoritative** values. Never recompute monetary, tax, inventory or production balances independently.
3. Never use arbitrary user-defined SQL, custom scripts, expressions with unsafe function calls, remote URLs, or report parameter inputs to bypass access controls.
4. Preserve current working printing/export behavior until proven replacement and regression tests pass.
5. Respect tenant database routing, company/branch scope, document authorization, status rules, and field permissions at the server.
6. No direct report designer access for ordinary ERP users. Support access must be scoped, logged, and revocable.
7. Keep schema additions minimal; reuse existing entities, audit conventions, migrations, services, DI, UI layout and menu permission patterns.
8. Report definitions and layouts contain no credentials, tenant connection strings, personally sensitive test data or embedded customer-specific secrets.

### 2. Gate 0 — mandatory repository audit (no functional changes)
Produce `docs/reporting/GATE0_REPORTING_BASELINE.md` with path + method + current behavior + evidence for:
- Existing document list and entry Print/Preview/Export/Email actions, routes, endpoints, rendering mechanisms and report classes; inspect at least SO, DO, invoice, PO, PR, CN/DN, GRN, stock, work order.
- Actual transaction identifiers, header/detail models, existing read/query services, data relationships, posting states, cancel/void/reverse states and e-Invoice metadata.
- Company/branch/user permissions, tenant DB selection and support impersonation/tenant switching patterns.
- Existing report project and any existing DevExpress Reporting, PDF, RichEdit, dashboards, Excel, attachment/file storage. **Inventory every existing `Map*ExportEndpoints()` in `ErpWeb/Program.cs` and classify REUSE / WRAP / KEEP AS-IS; do not replace working CSV/XLSX/PDF exports.**
- Current UI design conventions: list toolbar, action column, dialogs, entry footer, lookup, layout and permission checks.
- Actual NuGet compatibility and DevExpress license/deployment requirements for Reporting 26.1.x, Blazor viewer/designer, designer backend, hosting/IIS, static resources and export dependencies. **Build a minimal secure viewer+designer proof of concept under IIS root and `/erpweb` PathBase; validate cookie auth, antiforgery, endpoint mapping, static assets, downloads, callbacks and reconnect.**
- Existing data retention and document snapshot/audit requirements.
- Compare implementation options; record architecture decision and exact files to modify.
**Exit:** evidence-backed file inventory, no duplication of existing print logic, approved scope and baseline tests. Deliver an endpoint inventory with current user-visible behavior, direct branch file links, proposed DI/package changes, POC results, and explicit decision log. Stop if Reporting package or licensing is unavailable.

### 3. Functional scope
**A. Document reports:** quotation, SO, DO, sales invoice, sales CN/DN, PR, PO, GRN, purchase invoice, purchase CN/DN, purchase return, inventory receipt/issue/adjustment, picking/packing, work order/traveler, QA forms. Implement incrementally, not all in first release.

**B. Parameterized operational reports:** sales, procurement, stock movement/balance/aging, WIP/production/QA inquiries. Reuse authorized existing read services, with server-side paging/limits and filter validation.

**C. Template management:** system protected defaults, tenant/company/branch custom layouts, draft/published/retired versions, preview, clone, import/export (validated), publish, assign defaults, restore, audit.

**D. Output:** browser preview, PDF, printer-friendly output, Excel where appropriate, email attachment through existing authorized email infrastructure if available. Batch selected records in later phase.

### 4. Architecture
Use `ErpWeb.Report` for reporting contracts, approved provider definitions and layout infrastructure only where existing dependency direction allows. Integrate DevExpress XtraReports Blazor viewer/designer through existing host (`ErpWeb`) and UI (`ErpWeb.UI`), avoiding cyclic references.

**Core contracts (conceptual; adapt names to repository conventions):**
- `IReportCatalog`: returns report definitions and allowed variants for authorized caller.
- `IReportDataProvider`: typed, read-only data projection; document key or validated report filters.
- `IReportTemplateStore`: immutable published versions and controlled drafts; tenant-scoped.
- `IReportResolver`: selects template by explicit allowed choice -> scoped assignment -> protected system default.
- `IReportExecutionService`: authorize -> resolve -> project -> render/export -> audit.
- `IReportPublishingService`: validate, preview, publish, restore; concurrency-safe.
- `IReportAuditService`: records template changes, publish, print/export/email as appropriate.
**Never** allow the `.repx` layout to choose its own DB connection, query or unrestricted datasource. Data bindings must use a **server-approved field schema** and server-supplied projections.

### 5. Proposed persistence (subject to Gate 0)
Use existing tenant DB model and migrations conventions. Candidate entities:
- `RptDefinition`: immutable report key, module, report type (document/parameterized/form), provider key, supported outputs, field schema version, enabled flag.
- `RptTemplate`: id, report key, scope (system/company/branch), owner, friendly name, origin template, status.
- `RptTemplateVersion`: template id, integer version, serialized validated `.repx` bytes or existing approved blob storage pointer, checksum, field-schema version, created by/at, published by/at, immutable after publish.
- `RptAssignment`: scope + report key + default template/version; unique effective default per scope; explicit fallback order.
- `RptExecutionLog`: who/when/tenant/branch/document or sanitized filter hash/template version/action/outcome/correlation id. Retention configurable.
Prefer separate **system template source** in assembly/controlled catalog and tenant-specific custom layouts in tenant storage; do not copy every system template to every tenant. If global/shared DB is already standard, adapt carefully and prove tenant isolation.
Indexes: report key/scope/status, template+version unique, assignment uniqueness. Rowversion/concurrency token or existing optimistic concurrency convention.
Migration rollback must preserve templates and assignments; do not destructively drop data.

### 6. Template resolution rules
1. Resolve tenant from authenticated server context, **not** a client-supplied company ID.
2. Verify document belongs to that tenant and caller may view/print it.
3. If explicitly requested template/version is permitted for document type and scope, use it.
4. Else branch default if supported; else company default; else protected system default.
5. Missing/invalid custom layout: **fail closed** for explicitly requested templates; for automatic default fallback, log clear warning and use a known compatible system default only if policy permits. **Never silently substitute a system layout for an archived/issued document that must reproduce an approved historical PDF.**
6. Pin version for each render; do not resolve a moving draft. Use concurrency-safe assignment publish.
7. Version compatibility check against provider schema; reject missing mandatory fields and unsafe bindings.
8. Do not allow a company's template to reference another company's image/file/resource.

### 7. Provider and document rules
- One typed document provider per existing transaction family, returning header, detail rows, company header, approved terms, totals and status metadata. Reuse existing services and query patterns; no new costing/tax calculations.
- Invoice, CN/DN, PO, DO: verify each document's actual fields, source links, discounts, SST, currency, rounding, shipping, signatures, status and e-Invoice references before mapping.
- Sensitive `VIEW_COST`, `VIEW_PRICE`, `VIEW_PROFIT`: server-side projection must remove restricted fields; template field visibility alone is **not security**.
- Draft/Posted/Cancelled/Voided/Reversed and reprints follow existing document business rules; draft/cancel watermarks only when authorized and appropriate.
- Legal issued documents: determine whether immutable PDF snapshot is required for faithful reprints; define archival/version/retention policy separately. Do not silently substitute live master data for historical legal values. **Define ORIGINAL / COPY / REPRINT explicitly: original issued rendering pinned to immutable template version and document snapshot where required; reprint from archived original where policy requires, with reprint event audit. A new template must not retroactively alter original issued documents.**
- For LHDN e-Invoice, show authoritative validation information only where applicable. Never infer that a printed ERP invoice is a validated e-Invoice.
- Parameterized report filters must be typed, validated, tenant-bound, bounded by date/row/time/memory limits and enforced server-side.
- No `DbContext`/EF entity binding directly in user-customizable reports. Use immutable read-only DTO projections and explicit field allowlists.
- Large datasets: paging/streaming or bounded export jobs; prevent UI circuit exhaustion, server memory spikes and expensive synchronous requests.

### 8. Support-staff UX
**Admin > Report Management** following current ERP grid/toolbar standards:
- Search by module, report code, company/branch, template name, status.
- Actions at **left** of list grid: Preview, Copy, Edit Layout, Versions, Assign Default, Publish/Restore (permission-aware).
- Template details: simple name, type, owner, scope, active version, last modified, default, compatibility.
- Safe flow: Clone system -> Edit Draft -> Preview using authorized sample -> Validate -> Publish -> Assign Default. Never edit published versions in place.
- Simple settings for logo, company address block, footer, page size/orientation, signature visibility and common columns when safe. Advanced DevExpress Web Designer for complex changes.
- Support-friendly errors, e.g. “This format needs updating because Invoice Tax Code is no longer available,” not stack traces.
- Report preview opens in dialog/page with proper loading, cancel, timeout, download and mobile/tablet responsive behavior.
- Transaction list: one-click Print uses default, dropdown selects alternative; selected-row print only for permitted rows; no extra selection when printing one record.
- Support staff must not need SQL, Visual Studio, a redeploy or filesystem editing to customize a supported layout.

### 9. Security and permissions
Reuse existing menu/permission infrastructure and server checks. Add only necessary reporting actions, e.g. `REPORT_DESIGN`, `REPORT_PUBLISH`, `REPORT_ASSIGN`, `REPORT_SUPPORT_SCOPE` if existing permission model supports them; never replace existing PRINT/EXPORT/EMAIL rules.
- Print requires existing document/module access and PRINT; export/email require their corresponding rights; sensitive fields additionally require explicit rights.
- Template management must be tenant/company/branch scoped. Cross-tenant support access requires explicit existing support mechanism or a separately approved design; never silently add unrestricted admin bypass.
- Validate imported layouts: XML size/structure, datasource and connection references, external resource references, expression allowlist, parameter schema, image limits, export targets, unsafe type resolution.
- Anti-forgery, CSRF, authentication, endpoint authorization, throttling, audit and secure download URLs.
- Protect against template IDOR, document IDOR, tenant crossing, expression injection, SQL injection, excessive resource use and malicious `.repx`.
- Designer security must be proven with negative tests, not only hidden UI buttons.

### 10. Phased delivery with hard gates
**Phase 0 — Baseline:** Gate 0 evidence, decisions, tests and package/license validation. **STOP for review.**

**Phase 1 — Framework:** only after Gate 0: register compatible licensed reporting packages; typed providers/resolver; immutable standard template; secure preview/PDF for a non-sensitive sample; schema/versioning, audit, tenant and permission tests. **STOP.**

**Phase 2 — Pilot legal documents:** one sales invoice + one PO (or equivalent actual repository types), standard layout and direct list/entry printing, full status/tax/e-Invoice/currency mapping, exact source-value reconciliation; historical print/reprint decisions tested. **STOP.**

**Phase 3 — Support center:** template clone/draft/designer/preview/publish/default/version restore; constrained import/export; branch/company assignment; robust UI and support workflow. **STOP.**

**Phase 4 — Document rollout:** SO/DO/quotation/PR/CN/DN/GRN/purchase invoice etc. Use common infrastructure; each provider requires separate authorization and data-mapping tests. **STOP.**

**Phase 5 — Dynamic/internal reports:** parameter UI, bounded query providers, inventory/production/QA, picking, travelers and analysis; export/batch as justified. **STOP.**

**Phase 6 — Operations:** email, archival where approved, batch print, performance and IIS deployment, documentation and UAT. **STOP.**

No phase advances without build, tests, manual UI checks and rollback procedure.

### 11. Acceptance test matrix
**Isolation:** tenant A cannot list/view/preview/edit/export tenant B templates or documents, including manipulated IDs and direct URLs. Branch scope/fallback verified.

**Security:** deny PRINT/EXPORT/EMAIL/REPORT_DESIGN/PUBLISH; deny cost/price/profit fields in data, not merely on screen; malicious `.repx` and external connections rejected; imported templates bounded.

**Correctness:** source document totals match output exactly, including MYR, foreign currency, SST inclusive/exclusive, discounts, rounding, zero/negative lines, multi-page details, line grouping, returns/CN/DN, optional addresses, long descriptions, barcodes/QR and blank data.

**Lifecycle:** NEW/draft/posted/partial/cancelled/reversed/rolled back/future-dated/closed-period records follow existing permissions; no report action changes posting or stock.

**Template workflow:** clone, edit draft, preview, validate, publish, set default, concurrent publish conflict, version pinning, restore, delete/retire protection, fallback, migration compatibility, corrupted layout recovery.

**Printing:** entry and list, one/many selections, mixed statuses, PDF/Excel where allowed, browser print, printer margins, A4 portrait/landscape, long pages, fonts, logo, bilingual text, email attachment, download authorization.

**Performance:** concurrent users, large report result sets, export timeouts, memory caps, cancellation, IIS recycle, file/blob retention, report cache tenant isolation.

**Regression:** existing screens and print actions unchanged unless explicitly migrated; all transaction service tests remain green; DB schema migration up/down verified without data loss.

### 12. Explicitly forbidden agent changes
- No changes to financial/stock/production transaction posting, reversal, replay, balance, FIFO, CostLayer, WIP or period rules.
- No replacement of existing invoice/SST/e-Invoice computation or document numbering.
- No unrestricted query editor for support staff.
- No new tenant switching mechanism without separate security approval.
- No broad UI redesign of transaction screens.
- No new duplicated printing path when an existing implementation can be reused.
- No schema changes to business transaction tables merely to support visual layout.
- No hardcoded customer/company-specific layouts in C# after framework pilot.
- No “100% implemented” claims based on compilation alone.

### 13. Deliverables per phase
- Evidence log listing exact `productionv2` files/methods and any unverified assumptions.
- Source diff and migration script with rollback strategy.
- Automated tests and explicit pass/fail results.
- Screenshots/UAT checklist of browser, tablet and mobile UI.
- Updated operator guide: “How support copies, edits, previews, publishes, assigns and restores a report.”
- Risk log and unresolved decisions.
- Commit SHA/branch name to bind review to current source.

### 14. Open decisions before coding
1. Exact legal document list and naming (user wrote “can”; likely CN, but verify).
2. Template storage in tenant DB vs shared DB, based on existing tenancy implementation.
3. Branch override precedence and whether user-specific default is ever needed.
4. Whether support staff can design reports or only manage existing templates.
5. Whether legal PDF snapshots are already stored and what retention/compliance policy applies.
6. DevExpress Reporting 26.1.x licensing, runtime integration and designer availability.
7. Which reports require print before posting, and what watermark rules apply.
8. Existing report export/email paths to reuse.

**Approval:** Architecture direction is recommended. **Phase 0 audit only is approved.** No functional code in phases 1–6 until Gate 0 has evidence-backed file/method mappings, the reporting integration spike succeeds, and tests/tenant security baseline are attached. This is not a 10/10 approval.


### 15. Strict review findings and mandatory corrections (v2 baseline, retained)

| Severity | Finding | Required correction |
|---|---|---|
| CRITICAL | Report Designer may expose data sources, SQL or unauthorized fields | Server-owned DTO allowlists; no designer-configured connections, SQL, scripts or arbitrary assemblies; hostile-layout tests |
| CRITICAL | Tenant and branch leaks via report IDs, sample documents, caching or downloaded exports | Resolve tenant on server, authorize each document and template, partition caches, signed short-lived download access; negative tests |
| HIGH | Existing export endpoints risk duplication or regression | Inventory `Program.cs` registered endpoints; wrap/reuse only where appropriate; preserve existing behavior |
| HIGH | IIS `/erpweb` path base, cookie auth, antiforgery and Blazor callbacks can break designer | POC against exact host startup/middleware and IIS deployment, including auth expiry and reconnect |
| HIGH | Historical legal documents may change on reprint | Decide immutable archive/snapshot policy, template version pinning, and explicit original/reprint workflows before pilot |
| HIGH | Concurrent publish/default assignment can yield ambiguous format | Transactional unique effective assignment, version immutability, optimistic concurrency and deterministic fallback |
| HIGH | Restricted cost/price data could be leaked through hidden fields/export | Remove unauthorized fields in provider before report engine; test PDF/Excel/raw request |
| MEDIUM | Support staff workflows too technical | Add guided clone/preview/validate/publish wizard, simple settings, help, clear messages and restore |
| MEDIUM | Large exports can exhaust Blazor Server/IIS | Limits, cancellation, asynchronous jobs where justified, resource caps and bounded queries |
| MEDIUM | Template evolution can break customer reports | Schema compatibility/version checks, preview diagnostics and controlled migrations |

**Release gates:** Phase 0 = audit + integration POC + signed architecture decisions. Phase 1 = secure viewer/export and tenant tests. Phase 2 = invoice/PO reconciled to persisted source for multi-page/discount/SST/currency/reprint. Phase 3 = support staff can customize and revert without code/SQL; hostile import blocked. Phase 4 = every migrated document passes own regression matrix. Phase 5 = bounded dynamic report execution and field-level security. Phase 6 = IIS deployment, recovery, monitoring and operational handover.

**Previous v2 review score:** 8.4/10 for architecture and coverage; **not an implementation quality score**. Blocked by missing comprehensive branch audit and live integration proof.


---

## 16. v3 mandatory design: customization is a first-class ERP product feature

**Business objective:** Support personnel must manage hundreds/thousands of customer-specific report formats without coding, SQL, copying report files by hand, editing published layouts, or involving developers for ordinary layout requests. The solution must not make every customer-specific layout a separate C# class.

### 16.1 Template hierarchy and naming
- **Report definition** (`SAL.INVOICE`) is a stable functional contract, not a customer layout.
- **Template family** (e.g. `Tax Invoice`, `Invoice Without Price`, `Export Invoice`) is a business-friendly format grouping; do not assume one family per report definition.
- **System standard template** is shipped and protected, never directly edited by support.
- **Reusable starter template** is vendor-approved, sanitized, versioned, and optionally shared for cloning. It must not expose another customer's logo, address, bank details, document data, or other private fields.
- **Tenant-owned customized template** can have multiple independent formats per report definition and multiple versions per format.
- **Branch assignment** is an optional scoped default only where actual ERP branch rules justify it. Do not assume branch is a tenant.
- Display a short, human-readable name and description; keep immutable internal IDs hidden from daily users. Unique template names within owner/report family (case-insensitive), with safe rename history.
- **Clone provenance**: source template ID/version, source field schema, cloned by/at. Cloning creates a **copy**, not runtime inheritance: later changes to the source never silently alter a customer's format.
- Do **not** implement complex live template inheritance, cascade overrides or dependency chains in v3; they are difficult for support to reason about and dangerous for legal documents.

### 16.2 Drafts, versions, releases and lifecycle
State model for each template: `Active` / `Retired` (catalog visibility) with separate **editable draft** and immutable **published versions**. Do not conflate template status with version status.
- Draft save = autosave/manual save of working layout; does **not** affect printing.
- Publish = validate and atomically create a new immutable published version, optionally assign as default in a separate explicit action.
- Active print always resolves a specific published version; never a draft.
- A new publish does not silently change a default that is pinned to a prior version; UI must explicitly offer **Use new version for future prints** and explain the impact.
- Restore = create a **new version copied from an old published version**, preserving the full immutable timeline; do not overwrite/delete history.
- Retire hides a template from new selection/assignment but retains referenced versions and historical reprints.
- Cannot retire the last usable default without assigning another compatible published format.
- Never hard-delete referenced published versions. Draft deletion requires confirmation and audit.
- One draft per editor or controlled shared draft with explicit lock/concurrency policy; stale writes must fail with a clear conflict dialog. Use rowversion/ETag and server-side checks.
- Publish/assign must use a transaction and a uniqueness rule consistent with the actual tenant DB provider. A failed assignment must not partially publish or alter a default.
- Layout checksum, creator, timestamps, field-schema version, template source, publish note and optional support ticket/reference are recorded.

### 16.3 Historical legal-document behavior (critical)
Separate **format history** from **document history**:
1. Template version history tells which layout was available.
2. Issued document history tells exactly what was sent/printed at that time.
3. For legally significant invoices/CN/DN/e-Invoices, investigate existing PDF archival first. If the system must reproduce an exact issued copy, store immutable generated PDF or equivalent approved document snapshot with document ID, status, template version, generation time and hash, subject to business/compliance approval.
4. **Reprint Original** returns the archived original when available and authorized; **Print Current Format** is a separate clearly labeled action with current template and permitted live data. Never imply they are identical.
5. No retroactive change to issued documents when a support person edits logo, footer, company address, bank account, template, or master data.
6. A draft/preview is not an issued legal document. Do not archive it as an original.
7. Before adding archival storage, confirm Malaysia retention and e-Invoice requirements with the business owner; reporting does not create, submit or validate e-Invoices.

### 16.4 Field catalog and custom data extension policy
- Show designer fields under **friendly business groups**: Company, Customer, Document, Item Lines, Tax, Totals, Shipping, Payment, Approval, e-Invoice (when authorized).
- Each field has display name, description, type, example, nullable flag, sensitivity classification, introduced/deprecated schema version, and sample-safe placeholder.
- Expose only provider-approved data; no raw EF entities, arbitrary SQL, reflection-based property discovery, client-created connections, direct stored procedure calls or unrestricted expressions.
- Layout-only changes require no development. **New business data fields require an approved provider/schema change**, with permission and regression tests. Support must see a friendly “Request a new field” workflow rather than being invited to query the database.
- Optional controlled extension: map existing approved user-defined fields through a typed, permission-aware provider; do not add a generic SQL expression engine.
- Every layout import/clone/publish runs field-binding and sensitive-field compatibility checks; a layout that uses a restricted field cannot be published for unauthorized audiences.

## 17. Support-first Report Management Center: exact workflow requirements

### 17.1 Main page (existing DevExpress UI conventions)
- Location: Administration > Report Management; use `ErpWeb.UI` conventions and existing permission services. Inspect actual equivalent grid pages first (verified example: `ErpWeb.UI/Admin/AdminRole.razor.cs` uses `DxGrid`, `GridColumnData`, `ButtonInfo`, `ActionButtons`, `AuditColumns`). Prefer the best transaction grid style in current branch; avoid copying old defects.
- Filters: Module, Report, Company (only authorized), Branch (if applicable), Template Status, Default Only, Last Updated, search by friendly name/code.
- Columns: Report, Format Name, Scope, Default, Published Version, Draft Changes, Last Published, Updated By, Compatibility, Usage Count (optional).
- **Actions in the leftmost grid column**, never at far-right after horizontal scrolling: Preview, Copy, Edit Draft, Version History, Set Default, More. Follow project's current left-action and footer patterns after verifying them.
- Standard top toolbar, aligned filters, sensible widths, responsive tablet/browser, clear status and concise inline help. Avoid technical terms such as `.repx`, `rowversion`, `DTO`, `schema` in support-facing text.
- Buttons disabled/hidden according to actual permissions, with server-side recheck. No dead buttons, fake functionality or developer-only dialogs.

### 17.2 Daily support workflow — no SQL or deployment
1. Select authorized company and document type (e.g. Sales Invoice); show current default and alternative formats immediately.
2. **Copy Existing Format** (system standard or an authorized existing customer format; cross-customer copy only through sanitized, explicitly authorized reusable library).
3. Enter a friendly name; optional support ticket; save draft.
4. **Quick Settings** first: company logo (from approved company assets), show/hide address/contact, page A4 portrait/landscape, margins, footer, signature blocks, approved column visibility, fonts, header alignment. Settings are versioned, typed and validated; use designer only when necessary.
5. **Advanced Designer** for layouts/columns/grouping; limit to approved fields, images and expressions; autosave draft safely and show unsaved-change warning.
6. **Preview With Document** using a lookup (not document ID typing), authorized real sample or safe mock; preview multi-page, zero-lines, long descriptions, foreign currency, tax and e-Invoice fields where applicable.
7. **Check Format** shows friendly issues with exact field names and suggested corrections. Block publish for security errors, missing mandatory fields, broken binding or incompatible provider version.
8. **Publish New Version** with a required note; show side-by-side summary and preview differences when feasible. Explicitly choose whether to change future default.
9. **Set as Default** with confirmation describing which company/branch and which document type will change. Existing printed/archived originals remain unchanged.
10. **Undo a mistake** from Version History: preview older version, restore as new version, optionally assign as default; all changes audited.

**Support usability acceptance:** A trained non-developer support agent can complete the above workflow for a logo/footer/column change without SQL, Visual Studio, file copying, developer intervention, or manual deployment. Target ordinary change in <=10 minutes (performance/UX target, not guaranteed); at most 2-3 navigation steps from Report Management to an editable draft. Test with at least 3 real support scenarios.

### 17.3 Support tools to prevent tickets
- “Which format is used?” lookup by company + document type + optional branch; display resolution reason and exact version.
- “Where is this format used?” shows assignments and last-used counts before retire/change.
- “Compare Versions” provides metadata diff and two authorized PDF previews; **do not promise automatic pixel-perfect layout diff** in initial release.
- “Test Format” provides a curated authorized test-document set and checks common layout breakage.
- “Check After Upgrade” scans published custom formats against changed provider field schemas, flags affected templates and suggests fixes. Never automatically republish a customer's format.
- “Export Support Package” includes sanitized template + metadata + field schema version + checksum, no document/customer secrets, subject to support scope.
- “Import Format” performs dry-run validation and produces human-readable warnings before any DB changes. Do not overwrite an existing format silently.
- Clear troubleshooting: “This report is not assigned”, “The selected invoice is not available”, “This format needs an update”, “You do not have permission to show cost”, “Another support person published a newer version.”
- Optional operator Help/Info button: short instructions for Copy, Quick Settings, Designer, Preview, Publish, Default, Versions, Restore; include printable support SOP and annotated screenshots.

### 17.4 Reusable vendor template library
- Vendor-approved, sanitized **starter layouts** by report type (standard invoice, compact invoice, export invoice, DO without price, PO with terms, picking list etc.).
- Central library is **not** a directory of unrestricted customer layouts. Promotion from a customer template requires explicit permission, stripping customer logos, addresses, bank details, real document samples, connection strings, embedded resources and identifying metadata.
- Maintain versioned library releases and compatibility with provider schema versions; importing a new starter library release never overwrites a tenant's customizations.
- Provide search, categories, tags and thumbnails where practical. Initial implementation may ship 2-3 starters per pilot report, not a full marketplace.
- Store tenant-specific branding/assets separately from layout; prefer tokenized company settings for common fields.

## 18. Template migration, scale and operational maintainability
- **Provider field-schema versioning:** add/change/deprecate fields with explicit compatibility policy; additive fields should not break old layouts; removals require migration or compatibility adapters with deprecation period.
- **Bulk compatibility audit:** read-only scan across authorized tenant templates, with counts by Compatible / Warning / Broken; schedule pre-upgrade checks. Do not expose other tenants' data in normal tenant UI.
- **Migration policy:** migrate copied layouts in staging/draft, preview and explicitly publish; never mutate immutable published versions or replace archived legal PDFs.
- **Deployment:** seed/update protected system templates idempotently with version and checksum; avoid replacing active customer assignments. Ensure restore/backups include layout blobs and audit/assignments.
- **Cache:** key by tenant + template ID + immutable version + authorization/field-visibility context; invalidate on publish/assignment; do not cache sensitive projected report data across users.
- **Storage:** quotas for template size, image size, draft count and total storage; compression only if supported by existing patterns; retention of referenced published versions; cleanup abandoned drafts under documented policy, never delete issued-document archives by accident.
- **Supportability:** correlation ID for failed render/publish; log internal diagnostics server-side while showing plain-language messages to support; provide support-facing execution status and failed-render retry where safe.
- **Concurrency:** simultaneous editing, publish, assignment and retire must have deterministic conflict resolution. A support user must never overwrite another user's published work silently.
- **Performance:** measure time to list 1,000+ templates (paged), version history retrieval, preview, report rendering, 100+ page exports and concurrent requests. Establish budgets from measured baseline at Gate 0.
- **Multi-installation portability:** use signed/validated package manifest with report code, provider schema version, source version, supported DevExpress version and sanitized assets. Dry-run import; record origin and mapping; reject incompatible package with explanation.

## 19. Revised implementation gates — mandatory sequencing
**Phase 0 — repository baseline and support UX discovery (Flash possible, senior review mandatory):** Complete original Gate 0 plus current print/export inventory, real company/branch and tenant schema, sample report field catalogs, template storage decision, support workflow interviews, document snapshot policy, DevExpress viewer/designer IIS PathBase POC. **STOP; no production features.**

**Phase 1 — secure core and template lifecycle (GPT-6 High recommended):** Implement versioned catalog/store, provider schema allowlist, resolver, immutable versions, assignments, permission boundaries, tenant-scoped audit, protected system template and secure viewer. Include concurrency and fail-closed tests. **STOP.**

**Phase 2 — invoice + PO pilots (Flash allowed after contracts frozen):** Build authoritative read-only providers, standard templates, list/entry print, version-pinned preview, reconciliation, legal reprint policy, e-Invoice status display where applicable. **STOP.**

**Phase 3A — support management essentials (Flash allowed; security review):** Build list, filters, copy, draft, quick settings, sample document lookup, preview, publish, default assignment, history and restore. Validate no-code/no-SQL support UAT. **STOP.**

**Phase 3B — advanced designer and reusable library (GPT-6 High security review):** Secure DevExpress Designer with field allowlists, restricted datasource, safe import/export, sanitized starter library, compatibility warnings and concurrency recovery. **STOP.**

**Phase 4 — document rollout (Flash allowed):** Expand approved document providers/templates incrementally, each with its own status, authorization, totals and multi-page tests. **STOP after each document family.**

**Phase 5 — operational reports (Flash for UI, GPT-6 High for data access/security):** Parameterized bounded providers, filter controls, dynamic and internal reports, cost visibility tests and performance caps. **STOP.**

**Phase 6 — operational handover (GPT-6 High review):** Batch printing, email/archiving if approved, migration compatibility scanner, backups, IIS deployment, support SOP, monitoring and end-to-end UAT. **STOP.**

**Gate evidence for every phase:** exact branch/commit, changed files, DB migrations and down/restore strategy, source-value reconciliation, negative tenant/permission tests, UI screenshots (desktop/tablet), automated test results, manual support acceptance and outstanding risks. If tests fail, fix before advancing.

## 20. Extended acceptance tests — customization/versioning/support
| Scenario | Required result |
|---|---|
| Company A/B both have `SAL.INVOICE` custom formats | No cross-tenant listing, previews, assignments, file downloads, cache or exports |
| Company A has 20 invoice formats and 30 versions each | List/search/page/preview/restore without ambiguity or manual SQL |
| Copy standard -> modify footer -> publish v1 | Original system template unchanged; new company template printable |
| Edit draft while default published v3 is in use | Current users continue printing v3 until explicit reassignment |
| Publish v4 and choose **do not set default** | Default remains pinned to v3 |
| Two support agents publish/assign concurrently | One atomic winner or explicit conflict; no silent lost update |
| Restore v2 when latest is v5 | New v6 created from v2; v2-v5 remain immutable |
| Retire current default | Block until alternative compatible default assigned |
| Import malformed/unsafe `.repx` | Rejected before persistence/preview with plain-language explanation |
| Import sanitized starter from another installation | Validated mapping and schema; no embedded customer information |
| Provider adds field | Existing compatible templates keep working |
| Provider removes/renames field | Compatibility scan flags impacted templates before rollout |
| Printed legal invoice originally used template v2 | Original reprint remains unchanged under approved archival policy |
| Unauthorized `VIEW_COST` in report template | Sensitive data never reaches report engine/export |
| Support agent edits logo/footer/columns | No SQL, code, redeploy or developer needed; complete guided workflow |
| App hosted under `/erpweb` | Designer callbacks, preview, assets, PDF and downloads work with cookie auth |
| 1,000 templates with version histories | Paginated support UI, bounded queries, acceptable measured response times |

## 21. Additional repository evidence and unresolved assumptions (v3)
- Verified `ErpWeb.UI/Admin/AdminRole.razor.cs` on `productionv2`: uses `DxGrid`, `GridColumnData`, `ButtonInfo`, `ActionButtons`, `AuditColumns`; use as a UI conventions reference **only after comparing with current best equivalent transaction pages**.
- Verified `ErpWeb.UI/Services/AppNavigation.cs` on `productionv2`: existing navigation seam accounts for IIS application base path. Reuse for reporting UI routes and resolve paths correctly for reporting endpoints.
- `ErpWeb.Core/Security/BranchService.cs` and guessed `ErpWeb.UI/Sales/SalesInvoice.razor` / `ErpWeb.UI/Procurement/PurchaseOrder.razor` paths were not found. **Do not infer their absence as missing business functionality**; locate actual source paths in Phase 0.
- Full entity, tenant routing, report licensing, actual report data services and archived-document behavior remain unverified; therefore no exact DB schema, entity names, or complete source file inventory can yet be asserted.

## 22. v3 review conclusion
**Customization and support maintainability design:** substantially strengthened. The architecture now explicitly supports many formats per report type, many immutable versions per format, safe clone-and-customize, quick settings, secure designer, version-pinned defaults, sanitized reusable library, compatibility scans, and historical reprint distinction.

**Prior v3 design review score: 9.2/10 (proposal quality, not verified implementation).** **NOT APPROVED FOR FULL IMPLEMENTATION.** Phase 0 audit/POC may proceed. The remaining gap to 10/10 is concrete `productionv2` evidence for document entities, tenant boundaries, package compatibility, existing printing, and a working secure designer/viewer spike. Do not approve merely to reach a requested score.


---

## 23. v4 authoritative report-data architecture — mandatory

### 23.1 Decision: hybrid storage/query engines, one secure report contract
**Decision:** All DevExpress document layouts, viewer, designer, print/export/email paths bind to a **server-owned, approved report dataset/field catalog**. Every dataset is obtained through a C# report data-provider abstraction. A provider may internally use (1) existing EF Core query/read services, (2) an existing or purpose-built read-only SQL view, or (3) a narrowly scoped, parameterized read-only stored procedure. **These are implementation choices behind the provider, never end-user report configuration choices.**

**Default choice by workload:**
| Workload | Default backend | Exception / rule |
|---|---|---|
| Sales Invoice, SO, DO, quotation | Existing document read service / EF Core DTO projection | Reuse authoritative posted document values; archived issued snapshot if mandated |
| PR, PO, GRN, purchase invoice, purchase CN/DN | Existing document read service / EF Core DTO projection | Existing stored proc/view only if proven standard and audited |
| Stock balance, movement, aging | Existing inventory inquiry service / SQL view with EF Core keyless projection | Must use correct stock slice, UOM, warehouse, location, lot, as-of/business date |
| Stock valuation, FIFO, CostLayer, WIP valuation | **Existing authoritative costing inquiry/service** | No independent SQL valuation formula, no report-side FIFO replay |
| Sales/purchase analysis | Existing inquiry service / indexed SQL view | Stored procedure only for measured complex aggregations or performance |
| Production efficiency, QA KPI | Existing inquiry service / view or parameterized SP | Preserve posted vs unposted, WIP and period definitions |
| Month-end/closed-period statements | Existing approved period-aware service or SP | No recomputation using today's mutable master data |

**Do not create a new view/SP for every report layout.** Multiple custom templates for the same document share one stable provider and field schema.

### 23.2 Provider API contracts (illustrative, adapt to repository conventions)
```csharp
public sealed record ReportRequest(
    string ReportCode,
    string? DocumentKey,
    IReadOnlyDictionary<string, object?> Parameters,
    string? RequestedTemplateId);

public interface IReportDataProvider
{
    string ReportCode { get; }
    string SchemaVersion { get; }
    ReportFieldCatalog GetAllowedFields();
    Task<ReportDataSet> GetDataAsync(
        AuthorizedReportContext context,
        ValidatedReportParameters parameters,
        CancellationToken cancellationToken);
}
```
- `AuthorizedReportContext` is constructed **server-side** from authenticated principal, existing company/tenant/branch resolution, permissions and resolved document ownership; never trust client-supplied tenant, role, or scope.
- `ValidatedReportParameters` is produced by a typed report-specific validator. Document IDs are resolved and authorized before querying; arbitrary free-form SQL filter fragments are prohibited.
- `ReportDataSet` is a materialized, bounded, read-only snapshot containing approved typed DTOs: `Header`, `Lines`, `Totals`, `Company`, `Additional` where applicable. Use explicit schema and stable names, not EF tracked entities or DbContext handles.
- DevExpress binds to **materialized `ObjectDataSource` or equivalent approved server-provided data** after all authorization, filtering and redaction. Do not expose general reflection-based service invocation or arbitrary ObjectDataSource type/method selection in the designer.
- The designer's visible field catalog is derived from the **same server-side allowlist** used to build the runtime dataset. Hidden fields must not remain in the payload.
- One document provider per transaction family where appropriate; share common `Company`, `Address`, `Tax`, `Money`, `Line` projection components without building parallel business calculations.

### 23.3 Provider implementation standards
**EF Core**
- Use existing scoped tenant DB factory/service and read patterns; `AsNoTracking()` where appropriate; select into DTOs; avoid N+1 by explicit projection and bounded related data.
- Use a consistent read snapshot for header, lines, tax and totals; choose existing transaction/snapshot semantics and document them. Do not read mutable header and lines in inconsistent separate queries without a tested consistency strategy.
- Never expose `IQueryable`, entity graphs, lazy-loaded navigation properties, EF context or unrestricted LINQ expressions to report designers or clients.

**SQL Views**
- Use when an existing approved view captures complex reusable read semantics or a well-tested query would benefit from a reusable relational projection.
- Views are not automatically secure or fast. Apply tenant/branch/permission filters in the service; ensure indexes on underlying tables, correct business-date/as-of semantics, and stable schema contract.
- SQL view changes require migration scripts, versioning/compatibility assessment, query plans and comparison with authoritative services.
- A view is **not** an independent source of truth for FIFO, cost layers or WIP.

**Stored procedures**
- Use only for demonstrably complex/high-volume parameterized read-only reports, or where existing approved repository patterns already use them.
- Parameterize all inputs; no dynamic SQL string concatenation; use typed results, timeouts, row/period caps, cancellation and explicit ordering.
- Read-only execution identity where supported; no temp-table/global session state leakage between tenants; no side effects, posting, updates or costing replay.
- Document result-set schema and version; any changes require compatibility tests against all dependent report templates.
- No support-staff editable SP names, raw SQL or connection strings.

**All backends**
- Server-side permissions on each call and each document; no “UI-only” security.
- Whitelist filters and sort keys; bounded data, pagination/streaming where suitable, cancellation and execution limits.
- Explicit date/time, decimal precision, currency, UOM, tax and rounding presentation rules. Never alter source amounts.
- Parameterized as-of dates and closed-period semantics; if current authoritative service does not support historical as-of, **report must declare limitation**, not invent historical stock/valuation.
- Do not rely on EF/SQL selection as a guarantee of transaction atomicity: reporting is read-only and must avoid partial/dirty/inconsistent reads.

### 23.4 Customization contract and schema evolution
- Each report definition has a **stable report code + provider key + field schema version**; custom `.repx` layouts reference approved logical field paths, not table/column names.
- Each field has logical ID, display label, type, nullability, sensitivity classification, format metadata and introduction/deprecation version.
- Support staff may change **layout only**: labels, columns, grouping, page setup, logos, signatures, conditional display and safe expressions over approved fields.
- A custom field request follows developer workflow: assess security, map to existing authoritative data, add provider DTO + catalog entry + tests, publish compatible schema. Support cannot add SQL directly.
- Favor additive fields; do not rename/remove fields without a compatibility scan and migration/alias strategy.
- Template import must validate provider/report-code match, field schema version, field allowlist, unsafe expressions/resources and sensitive-field permissions.
- A template designed with a privileged dataset must not be runnable by an unprivileged user: choose **explicit report-level sensitivity entitlement** or strictly controlled role-specific field catalogs and layouts. Do not silently render restricted values.
- Support UI includes a searchable **Available Fields** pane with friendly names, descriptions, examples and “request new field” workflow. Mark sensitive fields clearly.
- Include provider diagnostics in admin UI: dataset schema version, field count, source backend category (EF/view/SP), last successful preview, errors and template dependencies; **do not expose SQL, connection strings or sensitive data**.

### 23.5 Legal document snapshot and correctness
- Differentiate **live preview**, **current authorized reprint**, and **original issued copy**. The latter may require immutable PDF plus issued-time data/template version; select the policy per document and verify current e-Invoice/archival requirements in Gate 0.
- Never fetch current customer address, company logo, SST registration or payment details as a substitute for historically issued values where an original copy is required.
- Report providers must faithfully preserve persisted invoice/PO/DO totals, document links, discounts, tax, rounding and currency. Verify values against source transaction/service, not a second calculation.
- Never invoke posting, rollback, stock reservation, month-end close or costing mutations while generating reports.
- For dynamic stock/WIP inquiries, document whether result is **current**, **as-of**, **posted-only**, or **includes draft**; require exact agreement with existing authoritative inquiry for the same filters.

### 23.6 Detailed implementation map and gates
**Phase 0 — inspect first (mandatory)**
1. Inventory existing `productionv2` document read services, EF projections, views and stored procedures by report family; record exact paths and schema names.
2. Inventory tenant/branch DB routing, authorization and sensitive field policies; identify existing read consistency and date semantics.
3. Identify existing source of truth for Invoice/SST, stock quantity, CostLayer/FIFO, WIP, production and period reports.
4. Compare candidate EF/view/SP choices **per report** using actual code, performance and schema evidence; record chosen backend and reason in `docs/reporting/DATA_SOURCE_DECISIONS.md`.
5. Verify DevExpress 26.1.x ObjectDataSource/designer binding and secure type/method restrictions with a proof of concept; include IIS path-base/auth/antiforgery tests.
6. Freeze first provider contracts and an approved field catalog for Invoice and PO. **STOP before writing business report providers.**

**Phase 1 — secure provider infrastructure**
- Implement server-owned provider registry, typed parameter validators, report execution pipeline, field allowlist and sensitive field enforcement, materialized DTO dataset binding, cancellation/limits, audit and provider schema metadata.
- Add unit/integration tests with malicious document ID, cross-tenant access, forbidden fields, invalid parameters, slow queries and concurrent reads. **STOP.**

**Phase 2 — two pilot providers**
- Invoice provider: existing service/EF projection, historical issued-copy policy, exact amounts, SST, currency, e-Invoice metadata and multi-line cases.
- PO provider: existing service/EF projection, supplier, terms, tax, statuses and line details.
- Bind standard and company-custom `.repx` layouts to **same logical field catalog**; changing layout must not change provider code. **STOP.**

**Phase 3 — support customization**
- Field browser, plain-language field descriptions, missing-field diagnostics, schema compatibility scan, clone/version/publish/default and safe expression policy. **STOP.**

**Phase 4 — additional documents**
- Reuse shared provider contracts; add transaction-family providers only where existing read services justify them. No per-template SQL. **STOP.**

**Phase 5 — dynamic reports**
- Introduce view/SP-backed providers selectively based on actual existing services and performance benchmarks; validate warehouse, date, period, status, branch and cost visibility semantics. **STOP.**

**Phase 6 — operational rollout**
- Provider query metrics, safe export limits, template compatibility migration, support SOP, historical reprint tests, production-like IIS and concurrency/load tests. **STOP.**

### 23.7 Required tests (additional to v3)
| Test | Required result |
|---|---|
| Same invoice via two custom formats | Identical underlying quantities, taxes, amounts, status and references |
| Switch provider implementation EF -> approved SQL view | No report layout changes; same field schema and values |
| SP parameter injection and out-of-range dates | Rejected/parameterized; no cross-tenant access or runaway query |
| Unauthorized `VIEW_COST`/`VIEW_PRICE` | Restricted values absent from materialized dataset and exports |
| Mixed company/branch document ID | Denied server-side even if template ID is valid |
| Header edited concurrently with preview | Consistent document snapshot or documented retry/fail; no mixed versions |
| Report template binds unknown field | Block publish with readable missing-field diagnostic |
| Provider schema adds optional field | Old templates remain compatible |
| Provider schema removes required field | Detect impacted versions before release; block unsafe publish |
| Stock valuation as-of date | Exactly matches authoritative costing inquiry; no separate FIFO logic |
| Closed period / future transaction | Uses approved existing posted/as-of rules; no mutation |
| 10,000+ detail rows / heavy dynamic report | Bounded, cancellable, measured memory/timeout; no Blazor circuit failure |
| Support customizes column/footer/logo | No SQL, SP or C# edits; no deployment |

### 23.8 New acceptance criteria and prohibitions
- **AC-DS-01:** Every rendered report uses an approved `IReportDataProvider` or repository-equivalent controlled service.
- **AC-DS-02:** All providers expose a stable, versioned, typed field catalog for support staff.
- **AC-DS-03:** Support customization is fully decoupled from EF/View/SP choice.
- **AC-DS-04:** All datasets enforce tenant/branch/document permissions and sensitive field restrictions before DevExpress binding.
- **AC-DS-05:** No report data source may mutate stock, WIP, costing, GL, tax or transaction state.
- **AC-DS-06:** Document amounts and stock/valuation figures reconcile exactly with existing authoritative sources.
- **AC-DS-07:** Custom templates survive provider optimization without edits when logical schema is unchanged.
- **AC-DS-08:** EF/view/SP selection is evidence-backed in Gate 0, not dictated by generic preference.
- **AC-DS-09:** No raw SQL editor, arbitrary connection string, designer-managed SQL data source or arbitrary stored procedure execution is available to support staff.
- **AC-DS-10:** Query performance, cancellation and report memory bounds are measured and documented.

### 23.9 v4 repository verification and review decision
Re-fetched from the `productionv2` branch:
- `ErpWeb.Report/ErpWeb.Report.csproj` (SHA `a909a34dd83cb267e76d775e7baccd612f32c541`) targets .NET 10 and has no DevExpress Reporting package reference.
- `ErpWeb.UI/ErpWeb.UI.csproj` (SHA `00282a8c61783ba81e313109d41a02b6feceb385`) references `ErpWeb.Report` and DevExpress.Blazor 26.1.4.
- Other existing source observations remain as recorded in v3; no claim of exhaustive current repository audit is made.

**v4 verdict:** The **data-source design is recommended** and materially strengthens the plan. **Phase 0 only is approved.** Full implementation approval remains conditional on verified source-of-truth mappings, secure DevExpress binding POC, tenant/permission tests and historical document policy. Do not assign a fabricated 10/10 score.
