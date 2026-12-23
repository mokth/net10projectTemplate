# Phase 3A.4 — Default report format support diagnostics (main only)

Prerequisite accepted: owner-run Phase 3A.3 `phase3a-clone-footer-sql-21ed9f7c040848fc8f83942f23e06cc7.trx`, 3 executed / 3 passed / 0 failed. The clone/footer and prior management actual-document assertions passed. No customer or production activation approval.

## Workflow

For Sales Invoice or Purchase Order, choose the authorized branch/company scope in Report Management and select **Check default format**. It reports the *current* effective version and how the assignment was resolved:

- Explicit assignment in the selected scope (including explicit assignment of the protected standard).
- Inherited company assignment (branch only, including inherited assignment of the protected standard).
- Protected fallback when no applicable assignment exists.

The result gives the exact format key and version, owner scope through the format description, and verified SHA-256 if the layout is valid. An unavailable/incompatible/corrupt target is shown as a failed layout check, without silently replacing the target. A malformed assignment or unavailable database returns the usual sanitized management failure. Refresh or recheck after changes. This checks stored layout integrity, not business document access, underlying view data, rendering, actual printing or delivery.

## Controls

- Existing feature-off Development management route only, `ACCESS`/`REPORT_VIEW`/`REPORT_MANAGE`, `REPORT_COMPANY` for company scope, exact current screen actor and live permission checks both before and after the read. No new endpoints, menus, role grants or SQL permissions.
- `CheckDefaultAsync` uses the existing reporting-only serializable transaction and application lock; it shares the same `ReadEffectivePin` and `ReadTarget` path as document default resolution. Resolution order is unchanged. The result exposes only format metadata, no business data, raw REPX, SQL error details, paths, audit-history or other branches' data. The release recheck and audit path is unchanged.
- This point-in-time support read does not modify a draft, assignment, business row, or create a misleading release/audit entry. An invalid stored layout is not automatically repaired or replaced. No new schema or migration. Quantity, stock/WIP, FIFO/costing, posting/rollback and accounting are untouched.
- Advanced designer, arbitrary REPX import, logos/images/external resources, SQL/data wizard and arbitrary source selection remain disabled pending a separate approved security gate. Browser/IIS and actual customer UAT remain pending.

## Acceptance

Run from the owner's normal Windows PowerShell with access to local SQL Express:

```powershell
& "C:\wincom\net10projects\scripts\testing\ReportingSqlProof\Run-Phase3ADefaultDiagnosticProof.ps1" -ApprovedLocalScratch
```

The fresh TRX must contain exactly 3 executed and passed SQL proofs (not skipped), all previous management/actual-preview/clone markers, and the new scoped default-format diagnostics marker. The proof compares verified layout/hash with the actual resolver, checks absent/explicit/inherited precedence, incompatible protected bytes rejection without fallback substitution, live management permission before and after read, company/branch denial, feature kill switch, unchanged audit count on diagnostics and synthetic business rowversion. Only uniquely named disposable synthetic databases are used and cleaned up. No ERP database is targeted.

### Local verification — 20 December 2026

- Full project graph build succeeded: **0 errors, 3458 warnings**, 3m 57.57s (`artifacts/reporting-gate0/phase3a-default-diagnostic-build.log`). No build warning references the modified reporting files; unrelated existing warnings remain unresolved.
- Reporting/access-right regression: **108 total, 105 passed, 0 failed, 3 explicitly opt-in SQL proofs skipped**, 59.055s. Evidence: `artifacts/reporting-gate0/phase3a-default-diagnostic-tests.trx` and matching `.log`.
- New proof runner PowerShell syntax validated. The new diagnostic-specific assertions are integrated into the real SQL lifecycle tests; they were not executed locally and require the owner's scratch proof. Actual browser UI, IIS and customer activation have not been verified for this gate.

- **Owner-run Phase 3A.4 SQL acceptance PASS:** verified `artifacts/reporting-gate0/phase3a-default-diagnostic-sql-c6b10c31a9404a5e9c58e37bfc162f26.trx`: 3 executed, 3 passed, 0 failed in 49.1491s. Standard output confirms the scoped diagnostics marker plus all previous management/clone/actual-document proof markers and cleanup of three uniquely named disposable databases. Feature-off gate accepted, not production activation.

Next: [Phase 3B.1 — isolated designer security boundary](PHASE3B1_DESIGNER_BOUNDARY.md).
