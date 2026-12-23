# Gate 0 acceptance evidence

Plan: ProductionV2_Customer_Extension_Framework_v4_2_MAIN_REVIEWED_GATE0_ONLY(1).md, supplied 14 December 2026. Gate 0 evidence/throwaway prototype only; no production code changes. **Overall: PARTIAL / NO-GO FOR GATE 1.**

| Requirement | Observed work | Remaining evidence |
|---|---|---|
| 1. Baseline/callers | Local main matches remote main 0a2817f; remote productionv2 2dc524d through GitHub connector. Local productionv2 stale, not selected. 41 matched direct/concrete/fixture caller rows; actual service flows traced. | Dynamic/reflection call reachability not exhaustively claimed. |
| 2. Transactions/numbering | SO new/edit/revise, quote parent/importer, PO shared new/edit/revise/sourcing/approval and numbering traced. Header normalization distinguished from prepared lines. | PARTIAL: real numbering rollback/concurrency PASS with a synthetic owner; full SO/PO/QT/sourcing rejection paths NOT RUN. |
| 3. Hosting/.NET 10 | Fresh standard/group fixture publishes; root and /erpweb Kestrel SSR/assets and explicit-return SSR redirect probe. | PARTIAL: actual topology, IIS, ERP DevExpress and interactive circuit/redirect not proven. |
| 4. Guards/links | Existing child guard too late for extension parent preload; 499 navigation rows, 271 @page rows, 44 SO/PO links inventoried; sealed fixture outlet zero-child-read checks. | PARTIAL: production descriptor/entitlement wrapper, stale circuit, real grid/attachment/e-invoice reads, actual ADMIN identity integration NOT IMPLEMENTED. |
| 5. Graph/integrity | Standard excludes group DLL/assets/deps; GroupABC publish; equal contract hashes with PathMap; wrong hash/version/missing manifest, duplicate literal route tests. | PASS for fixture only. Production graph/trust/multi-node unproven; multi-group mode deferred. |
| 6. Attachments | Independent temporary row/file deletion after rejected new save; permanent stamp in owning tx, physical move after commit; edits differ. | PARTIAL: real attachment SQL/filesystem fault probes PASS; full PoOrderService rejection/approval/sourcing parity NOT RUN. Temporary deletion is explicitly expected. |
| 7. Policy/topology | Immutable bounded retries model company/GLOBAL interleavings, churn/outage refusal; single host DB/trusted scope traced. | PARTIAL: synthetic SQL atomic binding/audit/bump, stale rowversion and company/GLOBAL interleavings PASS; production metadata, authority outages and node rollout remain unverified. |
| 8. UI reuse | Source sizes measured; bounded slot or thin wrapper preferred; full clone only for demonstrated divergence. | Customer-specific workflows still unspecified. |
| 9. Artifacts | All ten named evidence documents plus result, UI decision, source inventories, executable prototype, runner and logs. | PARTIAL: unavailable runtime checks explicitly marked, never source-only PASS. |
| 10. Companion checkpoint | No Send/Receive/intercompany endpoint or invoice write implementation. | PASS boundary. Separate companion plan still required. |

Stop findings:

- HIGH: existing parent lifecycle lacks extension-specific pre-read entitlement; future gate prerequisite, not silently fixed now.
- HIGH: Focused scratch SQL numbering rollback, policy interleavings and attachment fault mechanics now have PASS evidence; full service-path transaction parity remains outstanding.
- HIGH: ApplyCjConsumption nonzero-delta block is empty. Complete CJ consumption protection cannot be assumed. Existing quantity behavior unchanged.
- HIGH: actual IIS, interactive SignalR/stale-circuit behavior and deployment trust/topology unverified.
- Existing regression results recorded separately. Skipped SQL cases are missing evidence.

All task additions are in docs/extension-framework. Tracked production source checked before/after; user changes intact. No transaction, quantity, FIFO/CostLayer, IvBalLoc, WIP, posting/reversal, month-end/future-stock, permission, menu, schema, invoice service or flag change. Prototype is not installed in ERP. No commit/push/deployment.

**Gate 1 remains ON HOLD. Reviewer sign-off: NOT PROVIDED.** Focused SQL reachability/proofs have been resolved through the local runner. Supply the IIS staging location, complete remaining full-path proofs, reconcile CJ requirements with supported workflows, then obtain independent evidence review. Do not mark 10/10 or skip gates because isolated tests pass.

The supplied `mokth\SQLEXPRESS / ERPWeb` was tried read-only and could not be reached from this session. Read-only local registry confirms configured TCP 1433; endpoint probes are retained under evidence/sql-requested-instance-*.log. No ERPWeb data/schema was changed.

The exact supplied connection string (Trusted_Connection, TrustServerCertificate, MultipleActiveResultSets) was also tested using Microsoft.Data.SqlClient 6.1.7 from the current application dependency graph. The client could not open the instance; see evidence/sql-exact-string-client.log. sql-preflight is a separate read-only auxiliary console, not a customer RCL or production project.

Owner-authorized SQL authentication was also attempted with credentials supplied only to the process environment and then cleared. Named instance still failed at discovery; TCP localhost and local-host address on port 1433 both timed out before authentication. Credentials were not validated or written into source/configuration/logs. See evidence/sql-auth-preflight.log.

## Final local regression result

Focused SO/PO/quotation/numbering/menu/access/navigation regression: 195 passed, 0 failed, 0 skipped (51 seconds). Full pre-existing suite was stopped while still progressing after 32+ minutes and has no completed result. Neither this focused pass nor the 25 prototype checks/34 publish and HTTP probes substitutes for outstanding SQL, IIS and independent Gate 0 acceptance.

## Local SQL launcher prepared

`Run-Gate0-Local.cmd` / `Run-Gate0-Local.ps1` and `sql-proofs` now provide twelve focused scratch-SQL and actual numbering/attachment-service proofs. Build and launcher offline safety/mapping checks passed; no SQL connection was opened during this verification. Owner ran the launcher successfully; the returned local JSON and log were verified (12/12 PASS, cleanup PASS, matching source/core hash). Coverage limits explicitly exclude full SO/PO/QT/sourcing save hooks, PR/CJ/approval parity, IIS and later gates. These remaining acceptance requirements are not waived.

## Verified local SQL run - 14 December 2026

Result: `evidence/local-sql-result-20261214-143743-43779693.json`; matching run log and derived integrity review: `evidence/local-sql-verified.json`. All twelve expected checks PASS. Scratch database `Gate0_Extension_00878acf4c2f4b109f545cb51a93a636` (ID 24) and owned test files were removed by the runner. ERPWeb was not opened or modified. Source commit is main 0a2817fa17a7eb99dbc8a3caf3119584c77d9120; recorded core hash matches both the current core output and runner copy.

This accepts the focused SQL mechanics checkpoint only. Synthetic policy tables and synthetic document/attachment ownership changes do not prove complete SaSoService/PoOrderService/SaQtService/sourcing/approval/PR/CJ workflows. IIS, interactive navigation/stale circuits, full-suite completion and independent Gate 0 review remain outstanding. Gate 1+ is still not approved. Earlier connection-failure/pending-run paragraphs are historical evidence, superseded for these twelve checks by this verified result.

## Local-development continuation - 15 December 2026

Owner selected local development. The isolated prototype now includes an async fail-closed route outlet, stale-generation protection, prerender data transfer and in-circuit revocation/action controls. All 25 component checks and 34 fresh publish/HTTP probes pass. Real-browser checks are pending: Chrome cannot reach servers launched inside the restricted agent, so Run-Gate0-Web-Local.cmd starts the same loopback fixture in normal Windows. See [LOCAL_DEVELOPMENT_BROWSER_PROOF.md](LOCAL_DEVELOPMENT_BROWSER_PROOF.md). No production files were changed; IIS is not marked passed.
