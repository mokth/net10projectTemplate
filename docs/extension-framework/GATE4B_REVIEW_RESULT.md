# Gate 4B pre-implementation review result — 18 December 2026

**Status: parity matrix drafted; independent sign-off pending. Writable invoice coding and activation not authorized by this review.**

Main deliverable: [GATE4B_PARITY_MATRIX.md](GATE4B_PARITY_MATRIX.md).

## Work performed

- Compared live Sales Invoice and Purchase Invoice entry/list components, underlying services and invoice repositories to the selected local `productionv2` files. No differences in that selected set; this does not imply the entire branch matches.
- Traced the current standard UI to invoice service methods, source import, shipment editor, pricing, currency, tax, permissions, e-invoice, document application, receipt settlements, stock posting/reversal, downstream blockers and P1–P5 source safeguards.
- Identified three critical implementation constraints: menu-specific finite routing (not order-style revisions), pre-data and pre-callback guard for all four invoice pages, and guard at child shipment editor and multi-call write boundaries. Additional concerns include async e-invoice callbacks and query-bound source/deep-link behavior.
- Defined all 23 parity rows and SQL-01–10, UI-01–02 and DEP-01 acceptance requirements, with no business logic change permitted. Proposed A/B only (as named in the plan), composed from standard pages, not a bespoke layout.
- No new invoice components/routes, manifests, menu records, bindings, schema, protected service edits, customer activation, approval changes, Git commit/push or deployment performed in this review.

## Baseline tests

Existing Release test DLL produced by the preceding Gate 4A build. Started focused non-SQL baseline with the following command from `C:\wincom\net10projects`; the SQL-only connection environment variable was removed **only in the test process's shell**, with no persisted configuration changed.

```powershell
Remove-Item Env:ERPWEB_MULTI_WAC_SQL_TEST_CONNECTION -ErrorAction SilentlyContinue
$filter = 'FullyQualifiedName~SaInvoiceServiceTests|FullyQualifiedName~PoInvoiceServiceTests|FullyQualifiedName~SaInvoiceFromDeliveryOrderTests|FullyQualifiedName~DocumentReturnNavigationTests'
dotnet test ErpWeb.Tests/ErpWeb.Tests.csproj -c Release --no-build --no-restore --filter $filter --logger 'trx;LogFileName=invoice-baseline.trx' --results-directory docs/extension-framework/evidence/gate4b-baseline-tests
```

| Check | Result |
|---|---|
| Source mapping and return-navigation baseline | **PASS — 11 passed, 0 failed, 0 skipped** (filter `SaInvoiceFromDeliveryOrderTests\|DocumentReturnNavigationTests`, Release `--no-build --no-restore`). Evidence `evidence/gate4b-source-navigation/source-navigation-baseline.trx` and `evidence/gate4b-source-navigation.log`. This is a subset of the broader invoice baseline, not 11 additional distinct tests. |
| Focused invoice baseline | **PASS — 637 passed, 0 failed, 91 SQL-only skipped (728 total, 9m29s).** See `evidence/gate4b-baseline-tests.log` and `evidence/gate4b-baseline-tests/invoice-baseline.trx`. This is the pre-coding baseline and not SQL acceptance. |
| Gate 4B custom UI implementation/tests | NOT STARTED. No coding approval of the draft matrix recorded. |
| SQL Server invoice parity | NOT RUN; still held. |
| Browser and IIS | NOT RUN; still held. |
| External MyInvois | NOT RUN; no real submission. |
| Customer activation | NOT PERFORMED. |

## Next decision

Obtain independent approval of the matrix and explicit coding-only Gate 4B continuation if desired. Approval of coding does not authorize writable customer activation or SQL/browser/IIS work while held. Once coding is independently approved, follow §6 and re-run tests from the current checkout (including the baseline result); stop for further acceptance evidence review. Gate 5/6 and intercompany require separate scope and approval.

**Continuation:** Owner replied "continue" on 18 December 2026 after being explicitly asked to approve Gate 4B coding only, retaining all acceptance/activation holds. Interpreted as coding authorization under the proposed matrix, not independent technical/runtime acceptance. See `GATE4B_RESULT.md` for implementation evidence once completed.
