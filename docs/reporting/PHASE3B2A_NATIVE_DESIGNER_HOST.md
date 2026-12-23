# Phase 3B.2A — Full DevExpress designer, initial synthetic host (main only)

Owner decision on 20 December 2026: full DevExpress web designer; proceed first with **isolated synthetic browser/security proof**. This authorizes proof code, not production ERP integration. Phase 3B.1's boundary proof passed and fixed a literal-text renderer issue. Its actual SQL-backed regression is still due after the repair.

## Initial host candidate

New standalone `scripts/testing/ReportingDesignerHostProof`, not in the ERP solution or referenced by ERP. Actual `DxReportDesigner` with exact installed DevExpress JS reporting and ASP.NET Core reporting packages, following [the v26.1 interactive server integration documentation](https://docs.devexpress.com/XtraReports/405354). No ERP connection strings, data sources, project references or customer data. It serves the existing exact-hash-checked synthetic-profile Invoice or PO layout from bundled static fixture bytes, and registers a **read-only** report storage: only exact two report keys, `CanSetData=false`, no Save or Save As/new persistence, no filesystem path lookup or arbitrary layout upload. Initial designer currently opens Invoice only; no bound data source or actual ERP data. Designer components internally use native report processing, hence not suitable for hostile inputs in this host.

Loopback-only binding and exact Host/PathBase, synthetic expiring/revocable session, strong per-run random token, sign-in/revoke antiforgery, cross-site/origin rejection, no cache, memory-only key repository, and session gate before any vendor middleware. Explicit DevExpress script Deny mode and directory/URL deny rules on static/data/reporting resources are **configured, not adversarially proven**. Callback authorization within an existing circuit, cached document ownership, native ingress deserialization/type restrictions, direct authenticated callback commands, malicious layout/preview, data-source wizard enforcement and hard resource controls remain unproven. The initial host is a separate process/code project, **NOT OS-sandboxed**. Do not issue hostile commands, import files, use real credentials, or attach production data; future adversarial tests require verified restrictive process identity and filesystem/network/resource containment.

## Reproducible local tests

```powershell
& "C:\wincom\net10projects\scripts\testing\ReportingDesignerHostProof\Build-HostProof.ps1"
& "C:\wincom\net10projects\scripts\testing\ReportingDesignerHostProof\Run-HostProof.ps1" -Mode Root -Port 5118
& "C:\wincom\net10projects\scripts\testing\ReportingDesignerHostProof\Run-HostProof.ps1" -Mode Subpath -Port 5118
```

Initial HTTP smoke proved the **pre-vendor HTTP gate and shell only**, including anonymous page and requests to representative callback paths, missing antiforgery and invalid token refusal, successful synthetic sign-in, signed-in Blazor shell response, cross-origin rejection, revoke, post-revoke denial, and root/subpath restriction. It did not verify dispatch to real native command handlers. Both disposable process runs stop their own child in a finally block. Evidence: root `artifacts/reporting-gate0/designer-host/2803e2d5c9ad4ae18fc7fa5715bd7a62/smoke.log`, subpath `artifacts/reporting-gate0/designer-host/d13cce09505248f995b6ed8ab87ee574/smoke.log`. Build passed 0 errors / 0 warnings.

## Trusted browser compatibility proof (completed, 20 December 2026)

```powershell
& "C:\wincom\net10projects\scripts\testing\ReportingDesignerHostProof\Build-HostProof.ps1"
& "C:\wincom\net10projects\scripts\testing\ReportingDesignerBrowserProof\Run-BrowserProof.ps1" -Mode Root -Port 5143
& "C:\wincom\net10projects\scripts\testing\ReportingDesignerBrowserProof\Run-BrowserProof.ps1" -Mode Subpath -Port 5142
```

The standalone Playwright 1.57.0 proof launches installed Chrome (Edge fallback) headlessly with a fresh browser context and independent loopback host, uses an internally generated synthetic token, and shuts down only its own process. It uses ordinary pointer and keyboard actions; no customer credentials or data, imported report, SQL source, malicious payload, or production project reference. The host/runner build passed 0 warnings and 0 errors. Both paths have **14 asserted checks passed**:

| Browser operation | Root | `/erpweb` |
|---|---|---|
| Actual Chrome form sign-in and native designer initialization | PASS | PASS |
| Select `Net amount` label, inspect inline editor and commit new caption via Properties | PASS | PASS |
| Preview document ready, page image loaded, edited caption visually confirmed | PASS | PASS |
| Ordinary native Save refused, unsaved marker retained; actual storage `CanSetData` denial recorded | PASS | PASS |
| Fresh authenticated page opens original layout; exact bundled files and SHA-256 hashes unchanged | PASS | PASS |
| Independent anonymous browser context denied; revoke and new HTTP request denied | PASS | PASS |

Final evidence (each has `proof.log`, host logs, original/edited/preview/menu/save-denied/reopened screenshots):

- Root: `artifacts/reporting-gate0/designer-host/browser-root-7f729549525041f69d325ed7345ff922/`
- Subpath: `artifacts/reporting-gate0/designer-host/browser-subpath-046675f4d60f49f6ac42d94690462241/`
- Additional 20 HTTP assertions including explicit null/cross-origin sign-in refusals with valid antiforgery and token: `artifacts/reporting-gate0/designer-host/9f587d67f20f4231bdd875d9f24798d8/`.

Real-browser compatibility repair: an earlier browser sign-in POST returned HTTP 403 while the raw HTTP client passed. The document previously used `Referrer-Policy: no-referrer`, which can suppress the origin on a browser form POST; changing to `same-origin` allowed normal same-origin submission without accepting null/cross-origin origins or cross-site fetches. Per-run cookie names avoid stale ephemeral-key cookies shared across loopback ports. The launcher explicitly loads System.Net.Http for Windows PowerShell 5.1, monitors its own child, and records fixed-route HTTP status codes without tokens. The updated host build is in `host-build-v2`; earlier hosts and logs are not acceptance evidence. No machine network or ERP IIS setting was changed.

**Important limitations / findings:** native Save and Save As, new/open/wizard, print/export commands are still visible. Only the ordinary trusted Save was exercised; the vendor `SetData` handler reached `CanSetData=false` and returned `Invalid URL` with the unsaved marker intact. This is not proof of pre-deserialization safety, arbitrary Save As/new/import/preview/export security, or multi-session/circuit revocation. Preview was an unbound one-page synthetic layout, not an ERP-data preview or legal print. The independent browser context check tested anonymous denial; it did not establish isolation between two authenticated tenants. Failed intermediate automation attempts are preserved but do not replace final acceptance evidence.

## Next acceptance checkpoint

**Phase 3B.2A trusted compatibility: PASS; Phase 3B.2B adversarial containment: NOT APPROVED / NOT RUN.** Next establish an independently isolated worker with a restrictive account, no ERP access, network/file denial, hard CPU/memory/time limits, independent HTTP and per-command/session revocation checks, exact storage authorization, quarantine and trusted handoff. Prove containment first with harmless probes; only then exercise hostile native callbacks/preview/import/save/connection/resource actions and multi-session separation. The subsequent [Phase 3B.2B containment baseline](PHASE3B2B_CONTAINMENT_BASELINE.md) now has a built candidate and policy self-tests; runtime remains blocked. Resolve existing report graph dependency vulnerability warnings and rerun the actual SQL-backed renderer regression before production rollout. The ERP designer remains disabled and no production settings, SQL, costing, quantities, WIP, posting, rollback, or grants were changed by the host candidate. Do not use the synthetic browser proof as production security acceptance.
