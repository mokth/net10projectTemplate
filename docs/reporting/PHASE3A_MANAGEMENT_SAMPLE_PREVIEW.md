# Phase 3A.1 - Saved format sample preview (main only)

Baseline: main `56d1d86` plus the existing uncommitted reporting candidate. Phase 2B.2B's owner-run SQL proof passed on 19 December 2026. This step continues the support management workflow; it is not Phase 3A completion or customer activation approval.

## Workflow

1. Open the feature-off Report Management candidate; select Invoice or PO and the authorized scope.
2. Select an active custom format, save changes to its shared draft if necessary, then select Standard (2 lines) or Multi-page (45 lines) sample.
3. Click **Preview saved draft**, or **Preview sample** on an exact published version. PDF opens separately using the existing app base-path navigation. The draft preview is hidden until local unsaved changes are saved.
4. The PDF is visibly marked `SAMPLE ONLY - NOT A BUSINESS DOCUMENT` by a server-owned control on every page. No sample came from a real ERP record. The sample preview does not publish, assign, retire, modify the draft, create a legal copy or increment any print counter.

## Boundaries and implementation

- `ReportManagementPreview` is a typed exact target: report, authorized current-branch/company mode, template GUID, version (`0` for draft), uppercase draft rowversion or published SHA-256, and one of two fixed sample IDs. No client-provided company/branch/subject, document ID, data source, layout bytes, SQL, filename or URL.
- `ReportingVersionStore.ReadManagementPreviewAsync` uses the existing reporting-only transaction and app lock, exact scoped predicates and active-template check; verifies the draft CAS or published hash and approved layout codec. No assignment lookup or default mutation. A changed/consumed draft, incorrect version hash, unavailable/retired template or wrong report/scope fails closed. No schema/profile change.
- `ReportingManagementPreviewService` requires fresh `ACCESS`, `REPORT_VIEW`, `REPORT_MANAGE`, and additionally `REPORT_COMPANY` for company scope. It reauthorizes and rereads the exact target before/after rendering, compares the verified hash and checks the live feature switch again. Server-only synthetic data follows `ReportViewDefinition`, and the existing renderer retains the same process-wide admission, time, line/page and byte limits. It does not call `IReportDocumentSource` or the ERP data provider.
- Visual multi-page proof revealed that the existing shared view renderer could split an item's description away from its quantity/amount row at a page boundary. `DetailBand.KeepTogether=true` keeps those controls together for both normal and sample PDF renders. This changes presentation pagination only; field/data mappings, totals, and protected REPX bytes are unchanged.
- `GET /reporting/management/{code}/sample` is mapped only with the management candidate started in Development, and requires the existing ERP auth policy. It rejects unknown, missing and duplicate query parameters, cross-site requests and invalid target fields; no cache, no framing, no referrer. Production and startup-off instances have no preview route or service. The normal document release service/permission/audit flow is unchanged.
- Sample preview is read-only. Structured application diagnostics identify authorized sample generation (not a business document release or print). The existing true-document audit whitelist is unchanged; durable sample-preview audit/retention is a separate decision before broader rollout. No production DDL, role grants, menu change, flags, customer access, business schema, stock, quantity, WIP, costing, posting, reversal, month-end, future-date or e-Invoice changes.

## Verification and stop

- Automated tests exercise real DevExpress rendering, bounded sample counts, exact target request parsing, root and subpath HTTP routes, anonymous/cross-scope/permission denial, conflict after render, live revocation, switch-off and Production/off registration. SQL proof extends the existing management fixture with actual scoped exact draft/published reads, stale draft/hash, retired/scope denial, and existing business rowversion assertion.
- Owner-run actual SQL acceptance is required using the already reviewed disposable scratch runner (creates/cleans three uniquely named local SQL Express fixtures, never an existing ERP DB). From any PowerShell directory:

  ```powershell
  & "C:\wincom\net10projects\scripts\testing\ReportingSqlProof\Run-Phase2ManagementProof.ps1" -ApprovedLocalScratch
  ```

- Gate remains feature-off until fresh SQL evidence and owner review. Actual browser/IIS and support UAT remain pending. Real authorized document lookup and preview, copy existing format, richer quick settings, support diagnostics and advanced designer remain separate work; never expose unrestricted REPX import or arbitrary sources.

### Local verification - 20 December 2026

- Full project graph serial build: **0 errors**, 389 warnings (`artifacts/reporting-gate0/phase3a-sample-build-serial.log`); final incremental rebuild after detail pagination correction: **0 errors**, 0 warnings (`phase3a-sample-build-final.log`). Existing full-build warnings are not claimed resolved. An initial parallel build failed without diagnostics; the serial build succeeded.
- Final reporting/access-right suite: **89 total, 86 passed, 0 failed, 3 explicitly opt-in SQL tests skipped**, 18.6177 seconds. TRX: `artifacts/reporting-gate0/phase3a-sample-tests-final.trx`; log `phase3a-sample-tests-final.log`. Includes real DevExpress PDFs and actual synthetic-auth root/subpath HTTP routes; these are not customer/browser/IIS acceptance.
- PDF text verification: Invoice standard sample = 1 page, PO 45-line sample = 3 pages; every page contains the server-owned sample warning. Every page starts its detail section with an item code after the pagination correction, not an orphan description. Generated fixture PDFs only, with fictitious data; no live business print/export.
- Actual SQL proof attempted after the owner's continuation instruction: **BLOCKED by local SQL Express connectivity**. Fresh `artifacts/reporting-gate0/phase3a-sample-sql-09f27430b3024d80ba1da6c8836166ca.trx` and matching `.log` show 3 executed, 0 passed, 3 failed, all with SQL Network Interfaces error 26 on initial connection to `.\SQLEXPRESS` before any fixture creation. The SQL assertions were not reached; this is neither a passing SQL proof nor evidence of a business-logic defect. Run the above scratch runner on the owner's normal Windows session with local SQL Express access and retain its fresh TRX/cleanup evidence. No deployment, flag activation, commit or push.
- **Owner-run SQL acceptance PASS**, superseding the connectivity blocker: verified fresh `artifacts/reporting-gate0/phase2b2-management-sql-c4f7dc57bc9b411991d46e685be04862.trx` has 3 executed, 3 passed, 0 failed. Owner output confirms all three uniquely named scratch databases cleaned up and the management-specific assertions passed. Build succeeded with 3459 warnings; production, browser/IIS, and customer UAT remain pending. Phase 3A.1 is accepted for its feature-off scope.

Next step: [Phase 3A.2 - actual document preview of a published format](PHASE3A_ACTUAL_DOCUMENT_PREVIEW.md), subject to its own acceptance evidence.
