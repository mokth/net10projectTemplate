# Subcontracting Daily Operations Rev 2 — Gate 0 evidence

- Date: 2026-12-28 (Malaysia)
- Branch: `feat/subcon-daily-operations-rev2`
- Baseline: `83e478fbff7fc2e870cdd4cfb06998124e3f7d02`
- Clean-worktree check: PASS before writing this log; unrelated changes in the original `main` worktree were not touched.

## Mandatory schema facts (verified against baseline source)

| Check | Evidence | Result |
|---|---|---|
| Dispatch-line due date | `SubconDispatchLine.PromisedReturnDate` (`DateTime?`) exists; header date also exists. | PASS: use line override then header fallback. |
| Receipt-line linkage | `SubconReceiptLine.DispatchId` and `DispatchLineId` are `long`; `DispatchLineId` is the surrogate line reference. | PASS: preserve stable identity and joins. |
| Revision | `SubconDispatch.DocumentRevision` and `SubconReceipt.DocumentRevision` are persisted `int` properties. | PASS: use existing revision. |
| Rights | `scripts/init-menu-access.sql` defines `CANCEL`; `scripts/init-subcon-menu.sql` grants inquiry menu capabilities `ACCESS`, `EXPORT`, `PRINT`, `VIEW_COST`; Subcon document capabilities do not yet include `CANCEL`. | PASS: add only the document capability rows, no automatic role grants. |

## Baseline build/tests

Baseline full solution build: PASS (`dotnet build ErpWeb.slnx --nologo -m:1 -v:n`, 0 errors, 3,569 existing warnings, 03:55.52). Focused non-SQL Subcon test run: PASS (175 passed, 0 failed, 0 skipped; 2m06s). No implementation edits or database writes have been made.

The tracked `ErpWeb/appsettings.json` does not specify `SqlServerTestConnection`, and no SQL test environment variable was present. Real SQL Server validation must use an explicitly verified disposable test catalog, never DefaultConnection; no production DB has been contacted.

SQL connectivity check: local .\SQLEXPRESS is inaccessible (login timeout); user explicitly approved Wave 1 coding after baseline SQLite tests, with Wave 2 blocked until disposable SQL Server proof passes.


