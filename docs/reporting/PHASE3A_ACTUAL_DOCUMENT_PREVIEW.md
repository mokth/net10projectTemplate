# Phase 3A.2 - Actual document preview of a published format (main only)

Prerequisite: Phase 3A.1 owner-run SQL proof `phase2b2-management-sql-c4f7dc57bc9b411991d46e685be04862.trx` verified 3 executed, 3 passed, 0 failed. This gate remains Development-only and feature-off. No customer activation or production deployment approval.

## Support workflow

1. In Report Management select Invoice/PO, authorized branch/company format scope, and an active format that has a published version.
2. Search by a document-number prefix (2-30 characters), then choose an authorized document from the bounded result list. PO results include exact historical revision, not implicit latest. Search always uses the signed-in current document branch, including when editing a company-wide format.
3. Click **Preview document** on an exact published version. The PDF opens separately, marked `FORMAT PREVIEW - NOT AN ISSUED COPY` on every page. Neither publication nor default assignment occurs implicitly. Drafts remain eligible for synthetic preview only.

## Security and scope

- Actual-preview startup and live kill switch `Reporting:EnableActualPreviewCandidate` defaults false and additionally requires all existing document and management candidate switches. No registration in Production and no automatic runtime activation, DDL or menu/grant changes.
- The lookup service requires both `REPORT_MANAGE`/`REPORT_VIEW`/`ACCESS` and the normal document `ACCESS`/`PRINT`/`EXPORT`/`VIEW_PRICE` (Invoice) or `VIEW_COST` (PO) permission path, plus `REPORT_COMPANY` for company format scope. The existing live UID, claim, tenant and Invoice monetary visibility checks apply; no admin bypass. Lookup and document release both respect the standard commercial entry router and deny custom or changed bindings.
- `ReportViewDataSource.FindAsync` queries only exact scoped base headers, in the existing SQL Server snapshot model; no unbounded listing, no party/customer/supplier, amounts, lines or arbitrary data fields. Maximum 40 candidates and 20 authorized choices; all results may be a bounded subset, so refine the prefix. Deleted Invoice and ineligible statuses are excluded. PO uses the same `SelfViewEdit` and procurement approval-read guard as the exact source. Historical revision is explicit. A selected header can still fail subsequent full report-provider validation (e.g. empty lines or view drift). No data from another branch is shown merely because a company format is selected.
- The HTTP actual-document route has exact report code, immutable version/hash, format GUID, scope mode, document number, exact PO revision and document rowversion; no client tenant, SQL, data source, layout bytes or arbitrary path. Reject duplicates/unknown keys, foreign-origin requests and invalid versions. No cache, no framing, no referrer. ERP access policy and server-side live reauthorization remain mandatory. Search itself runs inside the existing authorized server-side Blazor component; no separate public listing endpoint.
- `ReportingManagementActualPreviewService` explicitly compares the authorized document actor against the management actor, verifies the saved published layout, and rechecks full authoritative data (header/lines/totals), permissions and format before/after durable audit, using the existing shared renderer/admission limits. No default assignment/pin is read or mutated by management preview; audit under the actual branch actor verifies the selected immutable format in the reporting-only locked transaction. Success `PREVIEW` audit records exact document/revision and format owner/ID/version; failure uses the existing sanitized denial audit. A successful audit is authorized generation, not proof of delivery or an original issued copy. Current v2 audit does not distinguish management preview from ordinary document preview by a separate action code. Real draft preview is intentionally denied because v2 requires an immutable version in the release audit; do not weaken the schema or record a false published version.
- No business schema, stock balance, WIP, quantity, costing, FIFO, posting, reversal, business-date/period, e-Invoice or accounting changes. No production DDL/grants, no commit/push. Ordinary document render, permissions, default assignment and release audit still use their existing path. Live revoked authority returns no PDF; previously delivered data cannot be recalled.

## Verification and acceptance

The new report/access-right regression checks include combined live permissions, company-format/current-branch actor binding, route replacement, missing permissions, stale rowversion/line data, audit failure/revocation, retired layout, disabled switch, draft rejection, exact endpoint keys and root/subpath HTTP handling. The actual SQL integration adds authorized Invoice/PO lookup, owner/approval policy and exact company format + branch-document durable preview audit with unchanged business rowversion/default pin. SQL remains separately opt-in.

Run from the owner's normal Windows PowerShell with local SQL Express access:

```powershell
& "C:\wincom\net10projects\scripts\testing\ReportingSqlProof\Run-Phase3AActualPreviewProof.ps1" -ApprovedLocalScratch
```

This uses the existing three unique disposable database fixtures and requires a fresh TRX with exactly three executed/passed tests plus both management-specific and actual-preview-specific success markers. No ERP database is targeted. Browser/IIS, real customer permission/role provisioning, feature activation, sample preview draft audit decision and support UAT are deferred. Stop at this gate for evidence review before richer format settings/copy and advanced designer.

### Local verification - 20 December 2026

- Initial full application/test project graph build succeeded with 0 errors and 3460 warnings (`phase3a-actual-build.log`); final serial incremental build after exact scope hardening and eliminating redundant page navigation injection/nullability warning succeeded with **0 errors, 387 warnings** (`artifacts/reporting-gate0/phase3a-actual-build-final.log`). Existing project/dependency warnings are not claimed resolved.
- Final reporting/access-right regression: **104 total, 101 passed, 0 failed, 3 explicitly opt-in SQL tests skipped**, 45.0167 seconds. Evidence: `artifacts/reporting-gate0/phase3a-actual-tests-final.trx` and matching `.log`. Fifteen new management actual-preview tests ran, including real DevExpress fixture PDF generation and actual root/subpath HTTP endpoints with synthetic auth, combined permission checks, scope/route denial, source/layout conflicts and audit failure/revocation. No actual customer document was retrieved during this run.
- Fixture PDF text verified the server-owned `FORMAT PREVIEW - NOT AN ISSUED COPY` warning. The actual SQL proof runner parses successfully; its new SQL integration assertions have not yet been executed. The owner's Phase 3A.1 SQL success is historical / prerequisite evidence, not Phase 3A.2 acceptance. Gate remains pending the owner's dedicated Phase 3A.2 scratch proof and review.
- **Owner-run Phase 3A.2 SQL acceptance PASS:** verified `artifacts/reporting-gate0/phase3a-actual-sql-91826395230843d1a0232bb142c3efe4.trx` shows 3 executed, 3 passed, 0 failed; stdout includes the actual document-prefix lookup/exact company-format + branch audit marker and cleanup of all three disposable databases. Accept the feature-off gate only. Customer/browser/IIS/deployment remain pending.

Next gated work: [Phase 3A.3 — Copy approved formats and literal footer](PHASE3A_CLONE_FOOTER.md).
