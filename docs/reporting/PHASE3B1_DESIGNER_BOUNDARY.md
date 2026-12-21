# Phase 3B.1 — Advanced designer isolated boundary proof (main only)

Prerequisite: Phase 3A.4 owner-run SQL TRX `phase3a-default-diagnostic-sql-c6b10c31a9404a5e9c58e37bfc162f26.trx` verified 3 executed / 3 passed / 0 failed. This step is a security feasibility gate, not approval to register or enable a web report designer in ERP.

## Why this checkpoint exists

The ERP uses an inert, exact-hash-verified XML profile and reconstructs approved report bands/labels itself. It never loads a user-provided DevExpress object graph. In contrast, DevExpress's web report-storage save hook accepts an already-constructed `XtraReport`, not the untouched incoming definition. Verifying a report when saving it is insufficient by itself to establish that an earlier designer callback, preview, import or model operation was safe. Hiding toolbar commands is not authorization. The native designer remains disabled.

Verified DevExpress 26.1 documentation:

- [Web reporting application security](https://docs.devexpress.com/XtraReports/119155): authorize report, document and exported result access; review data access, deserialization and tenant isolation.
- [General security considerations](https://docs.devexpress.com/XtraReports/115118): apply independent authorization and data/security controls, leave scripts disabled, and protect sensitive report identifiers and sources.
- [ASP.NET Core report storage](https://docs.devexpress.com/XtraReports/400211): storage methods receive existing report objects and must validate access; the sample filesystem implementation is not a production storage design.
- [Embedded fields (mail merge)](https://docs.devexpress.com/XtraReports/2433): label Text supports bracketed placeholders; BeforePrint occurs after embedded-field processing. The actual 26.1.4 rendering proof below governs the literal implementation, not a documentation assumption alone.

## Executable isolated proof

`scripts/testing/ReportingDesignerProof` is a standalone console project, **not** in `ErpWeb.slnx`. No ERP project references, DB client/configuration, host, listener, customer records, designer controller, storage registration, native loading of received XML, or real credentials. The console links the actual repository's pure report contracts, parser, typed settings, protected catalog and controlled renderer. The runner restores exact DevExpress 26.1.4 JS reporting and engine packages offline and checks the graph for mixed versions. It uses a fresh artifact directory and requires local `pdftotext` for actual extracted PDF assertions.

```powershell
& "C:\wincom\net10projects\scripts\testing\ReportingDesignerProof\Run-DesignerBoundaryProof.ps1"
```

The proof constructs native reports from trusted parsed labels, serializes them with the real engine, compares geometry/bands/labels, edits an in-memory caption, parses the exact serialized output through the unchanged strict parser, then renders synthetic PDFs. It does NOT use `LoadLayout`/native deserialization. It also tests the actual SDK serialization of an unsupported picture control (no image or external address). The hostile inputs are inert XML test cases passed only to the strict parser, never to the DevExpress object deserializer. The two report codes use the existing approved field catalog, server-owned classification and totals.

## Finding and repair: unintended mail merge in literal text

**Real defect surfaced by PDF extraction.** The prior parser/typed settings marked `[Quantity]` as literal, but `XRLabel.Text` caused the actual DevExpress renderer to substitute the current value. Quoted pseudo-expression text and bracketed party/amount field names were also substituted in earlier failed proof output. This did not bypass the closed data source or report permission path, but violated the literal-only layout contract, including the already-accepted Phase 3A.3 footer assertion (which previously proved parser round-trip, not bracketed rendered output).

- Corrected only the existing renderer's label helper: for bracket-containing text, it creates an empty label, supplies the exact literal from a trusted server-side `BeforePrint` handler after embedded-field processing, and clears Text in `AfterPrint` so a repeated label does not keep a merge-like value between prints. No user-authored script, arbitrary expression, or change to the persisted REPX bytes/hash. Ordinary non-bracket labels and bound fields use the prior path.
- A tentative constant-expression approach still resulted in embedded-field substitution in actual PDF and was discarded. The final correction is verified by actual extracted Invoice and PO text, including bracketed fields, quotes, pseudo-expression text, repeated page-header labels on every multipage sample, mandatory warning and authoritative totals. No database migration, data-source/stock/costing/quantity/WIP/posting changes. Re-run existing SQL release proof after the renderer correction before declaring it accepted on actual SQL-backed PDF paths.

## Final isolated result — 20 December 2026

Evidence: `artifacts/reporting-gate0/designer-boundary/350c60b517f64bffb9bf279d33426f17/proof.log` and accompanying six PDFs/representative trusted native XML files.

| Check | Result |
|---|---|
| Exact installed DevExpress 26.1.4 JS package and engine; isolated build | PASS, 0 errors / 0 warnings |
| Actual save-method signature (`XtraReport`, `string`) | Verified |
| Trusted native layout serialization, semantic comparison, label edit and strict-profile validation, Invoice / PO | PASS both |
| Controlled PDF renders, sample warning, exact caption, exact literal text and authoritative totals | PASS all 6, including 2 multipage |
| Invalid XML, disallowed controls, expressions, external resource properties, unsupported actual SDK control, bad hashes / size | PASS 50 rejected, including trusted-hash invalid payloads |
| Native designer browser callback security, ingress prior to construction, worker isolation, direct callback/resource quotas, real ERP scope | **NOT PROVEN** |

Earlier failed/misleading intermediate evidence remains in separate directories, not acceptance evidence. In particular the boundary-only proof without PDF text checks did not detect the mail-merge problem. The final runner makes extraction assertions mandatory and returns a failure if any are missing.

## Phase 3B.2 decision and acceptance criteria

Two possible paths must not be conflated:

1. **Restricted visual layout editor (recommended for SME use):** use `RegisteredRepxLayout` as the inert model, server allowlisted field IDs, bounded position/size, labels and caption text, and server-owned canonical generation of the existing strict REPX profile, never accept client-provided raw REPX/SQL or native object graphs. Reuse management authority, same-scope exact draft CAS, preview and immutable publish/assign separation. It can offer a design surface and simple mouse/keyboard actions while retaining controlled PDF rendering. This is not the entire native DevExpress designer.
2. **Native DevExpress web designer:** separate synthetic-only host/worker before any ERP integration, no ERP database connections or real data; only bounded fictitious field schema. Prove that arbitrary browser callback requests cannot access other sessions, construct unapproved types, execute scripts, use external resources or create SQL/object data sources before any storage hook. Use restrictive process identity, network/filesystem policy, memory/CPU/time limits, hard termination/recycling, independent per-command auth with revocation, antiforgery/CSRF, exact draft identity/CAS, quarantine and strict server-side validation on handoff. Prove real browser lifecycle on root/subpath, direct replay/forged identifier/open/save/new/import/preview/export and resource-limit failure, and deny on unknown callbacks. Get owner approval before production integration; no auto-grants or arbitrary raw layout upload. If safe enforcement is unavailable, **do not enable native designer**.

No production rollout, IIS registration or customer UAT is approved by this isolated gate. Advanced designer feature remains disabled; explicit decision on next editor path before integration. The previous feature-off ERP candidate remains unchanged except for the narrow literal-renderer correction above.

### ERP regression after renderer correction

- Full app/test graph build: **0 errors, 3468 warnings**, 3m 13.50s (`artifacts/reporting-gate0/phase3b1-literal-renderer-build.log`). Existing `NU1903` warnings include `System.Security.Cryptography.Xml` 8.0.4 and `Microsoft.Extensions.Validation` 10.0.9 in the report graph. These remain a production security blocker; offline proof restore does not perform network vulnerability auditing and cannot establish dependency safety. No shared dependency change attempted here.
- Reporting/access-right regression: **108 total, 105 passed, 0 failed, 3 opt-in SQL tests skipped**, 55.4334s (`artifacts/reporting-gate0/phase3b1-literal-renderer-tests.trx` and `.log`). Owner should rerun `Run-Phase3ADefaultDiagnosticProof.ps1 -ApprovedLocalScratch` to reconfirm the actual SQL-backed renderer path.
- Owner selected **full DevExpress web report designer**, beginning with synthetic-only browser/security proof. This is not approval to enable the native designer in ERP or run hostile requests on a workstation without containment.

Next: [Phase 3B.2A — initial native designer host](PHASE3B2A_NATIVE_DESIGNER_HOST.md).
