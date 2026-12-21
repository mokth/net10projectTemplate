# Phase 3A.3 — Copy approved formats and customize a literal footer (main only)

Prerequisite accepted: Phase 3A.2 owner-run disposable SQL proof `phase3a-actual-sql-91826395230843d1a0232bb142c3efe4.trx`, 3 executed / 3 passed / 0 failed, with management actual-document lookup and exact format/document audit marker. This is a feature-off development gate, not production authorization.

## Support workflow

1. In Report Management choose Sales Invoice or Purchase Order, then the authorized current-branch or company scope. Select an active custom template with a published version.
2. Enter a distinct new format name in the Formats panel. On the desired published version, select **Copy to new draft**. The draft belongs to a new independent template, starts with the exact published bytes and has no base version or published history. **Create from standard** remains available for a fresh default-profile draft.
3. For an editable quick-profile draft, set page geometry and optionally **Footer note (before totals)**. Use at most 120 UTF-16 characters of literal plain text, with no surrounding whitespace, line breaks, control characters or invalid XML Unicode. Empty removes the optional note. Save and preview the saved draft with synthetic data. The controlled renderer places the authoritative document totals after the note.
4. A user with publish permission may publish the saved draft. Assignment is a separate authorized action; copying, editing and publishing do not change the effective default. Actual document preview remains restricted to an exact published version and the Phase 3A.2 live document-read checks.

## Boundaries and controls

- Copy uses the existing live `REPORT_MANAGE` authority with `ACCESS` and `REPORT_VIEW`, explicit `REPORT_COMPANY` for company scope, and the original screen actor comparison. No new permission, role grant or menu entry. The source is an active, published v2 custom format with exact company, branch/company scope, report, ID, version and expected SHA-256. No cross-scope copy, arbitrary file upload, system template clone or draft copying. A previously approved external profile can be copied byte-for-byte but cannot be quick-edited unless its entire payload matches the generated profile.
- The source read and verification, new template/draft creation and durable CREATE audit share the existing scoped SQL transaction and reporting application lock. Duplicate names and existing template limits remain constrained by the store/schema. The source and all assignment rows are read-only. Existing v2 `CLONE_CUSTOM` origin records the new template's type; the exact source ID/version/hash is diagnostic application logging, **not durable source lineage in the audit schema**. No schema migration introduced. If durable source lineage is a business requirement, design and review a later reporting-only migration rather than overloading existing audit columns.
- Footer generation is server-owned typed geometry and XML-encoded text only. The strict REPX parser checks the candidate; no arbitrary expressions, markup, URLs, images, scripts, fonts or database fields. Required line data and server-owned totals remain intact. A blank note uses the existing no-footer generation path. The fixed footer profile is only available on the protected quick-settings layouts. The renderer may wrap long single-line input for legibility; the footer is a note, not legal terms management or a full designer.
- Draft edits continue to use the existing rowversion Compare-And-Swap; published versions are immutable, and defaults stay pinned to exact versions. Model, ERP transaction providers and release authorization paths are unchanged. No business schema/data writes, posting/reversal, inventory balance, WIP, quantity, accounting or costing/FIFO changes. No customer activation or deployment, no new SQL scripts to apply to an ERP database.

## Acceptance proof

Local evidence (20 December 2026):

- Full application/test project graph build: **0 errors, 3458 warnings**, 2m 52.88s (`artifacts/reporting-gate0/phase3a-clone-footer-build.log`). No warning emitted for the modified report-management/store/settings/test files; existing unrelated project warnings remain.
- Filtered reporting/access-right regression: **108 total, 105 passed, 0 failed, 3 explicitly opt-in SQL proofs skipped**, 44.3417s. All four new typed footer/XML/PDF tests passed. Evidence: `artifacts/reporting-gate0/phase3a-clone-footer-tests.trx` and matching `.log`.
- Extracted PDF text and visually inspected the one-page Invoice and last page of three-page PO synthetic samples, both at A4 portrait / 75 margins. The full 120-character example note is visible before the authoritative totals (Invoice MYR 42.40 and PO MYR 954.00). No overlap or clipping observed. Raster evidence: `artifacts/reporting-gate0/phase3a-footer-invoice.png` and `phase3a-footer-po-last.png`. Unicode literal encoding/round-trip was tested, not every font/glyph combination in PDF output.
- New SQL runner PowerShell syntax validated. The new SQL clone/audit assertions **have not been executed** in this agent run; Phase 3A.2's SQL proof cannot establish Phase 3A.3 acceptance.

The owner must run the following dedicated scratch-only regression from Windows PowerShell with local SQL Express access:

```powershell
& "C:\wincom\net10projects\scripts\testing\ReportingSqlProof\Run-Phase3ACloneFooterProof.ps1" -ApprovedLocalScratch
```

The runner demands exactly three executed/passed SQL proofs in a fresh TRX, the management and actual-document-preview markers, and a new copy/footer marker. The real scoped store proof additionally checks byte/hash equality, permission/scope/stale-hash/retired rejection, independent saves and publication, durable CREATE audit plus CLONE_CUSTOM origin, unchanged default, and synthetic business rowversion. It creates and cleans up unique synthetic databases only. Browser/IIS testing and customer rollout remain deferred. Stop for gate acceptance before adding richer design controls.

- **Owner-run Phase 3A.3 SQL acceptance PASS:** verified `artifacts/reporting-gate0/phase3a-clone-footer-sql-21ed9f7c040848fc8f83942f23e06cc7.trx` has 3 executed, 3 passed, 0 failed in 49.6076 seconds. TRX standard output confirms the clone/footer marker, actual-document lookup/audit marker, unchanged synthetic business rowversion and cleanup of all three unique disposable databases. Feature-off acceptance only; no production rollout approval.

Next: [Phase 3A.4 — Default report format support diagnostics](PHASE3A_DEFAULT_DIAGNOSTICS.md).
