# Gate 5B result - optional PO header fields

**18 December 2026. Owner explicitly approved Gate 5B coding only. Gate 5B coding and pinned local verification COMPLETE: final Release build, focused, broad regression, supplemental sourcing and paired publish passed. SQL Server/browser/IIS/customer activation held. No Gate 5C/6 or intercompany implementation.**

## Delivered
- Separate PO contract/authority, resource/digest/schema 3 with shared SO typed primitives/parser, exact approved package identity, default-disabled PO flag, company/branch policy version pin.
- Exact owner revision storage `AdPoExtensionFieldValue` entity/config/DbSet, additive idempotent DBA DDL, empty-only recovery and foundation teardown guard for BOTH owner tables. No existing business-table changes or execution of DDL.
- `PoOrderService` owner flows: new inside existing tx before first save, patch update after existing source/approval validation, revise uses actual next revision copy plus patch, delete exact revision cascade plus metadata-only audit. Cancel/close/reopen preserve values; sourcing-created PO and Copy start empty. No optional values in material fingerprint, sourcing, PR/stock/cost/WIP/posting calculations. Existing old client no-patch saves preserve values.
- PO revise draft now preserves source rowversion (it previously discarded it); source revision separately tracked from prospective display revision. Existing status, latest-revision, permission, supplier/PR/receipt/sourcing/approval rules unchanged. New field edits reject pending/approved/not-required cycles using latest cycle under existing owner/approval lock; read-side metadata becomes read-only. No change to approval service.
- PO standard entry shared by commercial wrappers: one compact optional Additional references group, typed editors, dirty state, clear/false/zero, existing Save/Cancel, no new menu/action, read-only history and disabled/retired values. No customer fields supplied: separate test-only PO fixture, existing SO fixture unchanged.
- Source design and rerun commands in GATE5B_DESIGN.md and GATE5B_RUNBOOK.md.

## Evidence
| Evidence | Observed result |
|---|---|
| Fresh baseline (PO/approval/Gate5A filter) | 73 passed / 0 failed / 8 SQL skip; 0 build errors, 10 warnings |
| First build | 0 errors / 157 warnings |
| Initial focused | 4 pass / 1 fail / 1 skip; read-side approval metadata failure, suspected incremental Core compile raced final source edit; forced fresh compile |
| Final full Release build | 0 errors / 384 warnings (gate5b-build-final.log) |
| Final Gate5B focused | 7 passed / 0 failed / 1 SQL skip (8 total; gate5b-focused-final.log/TRX). Confirms actual SQLite policy store, manifest/schema, typed lifecycle, source rowversion, stale/malformed scope, read-only approval, PR partial consumption and audit failure atomicity, sourcing no-patch, exact same-number cross-company/branch delete isolation. |
| Source hashes post-build, post-publish, post-regression | 3,139 pinned files, 0 drift all three comparisons (gate5b-final-drift-postbuild.txt, gate5b-final-drift-postpublish.txt, gate5b-final-drift.txt); exact five test assembly hashes unchanged gate5b-final-test-binary-hashes.json |
| Wider same-filter regression | PASS 1,083 passed / 0 failed / 119 SQL skips (1,202 total), +7 local passes and +1 held SQL case versus final Gate 5A 1,076/0/118. gate5b-final-regression.log/TRX. |
| Additional sourcing and PO/GR concurrency group | PASS 6 passed / 0 failed / 3 SQL skips; separate, not additive broad proof (gate5b-sourcing-and-concurrency.log/TRX) |
| Fresh Standard/GroupABC local publish | PASS both layouts; exact five shared DLL hashes match test output; both SO/PO synthetic field fixtures excluded; schema-3 manifest digest matched; default Standard graph restored (gate5b-final-publish.log, gate5b-final-publish-root.txt) |

The baseline-vs-final source comparison contains unrelated concurrent Work Order quick-edit changes in Core/Production, UI/Planning and Planning tests; they are NOT Gate 5B edits. No reset/overwrite of that work. See `evidence/gate5b-final-baseline-diff.txt`. Gate 5B only modified purchase-order entry/owner hooks, extension layer, additive extension entity/config/DbSet, test-only projects/tests, metadata DDL tooling. No Inventory, StockLedger, Sales, PO Invoice, approval, receipt, production transaction or costing source edits by this agent. The shared current tree is not a minimal diff against HEAD; do not mistake concurrent production edits for Gate 5B work.

**NO-GO production release.** Real SQL DDL and SQL concurrency, paired field-enabled downstream receipt/PI/return, stock/cost/value/WIP, closed period/future date and rollback/repost parity not executed. Browser, IIS, independent acceptance, actual customer catalogue and activation on hold. Maintain both SO/PO tables and compatible host when data exists; no mixed writers. No Gate 5C without separate approval.

## P1-P5 result by route (local evidence, SQL held)
| Route | P1 same transaction / failure | P2/P3/P4 existing authority | P5 / quantity-value evidence | Outstanding |
|---|---|---|---|---|
| New, PR-linked new | Actual SQLite audit-trigger exception leaves no PO/field/audit and PR New, success consumes 6 of 10, over-consumption rejected | Number and PR locks unchanged; exact owner FK; no new idempotency claim | Field data excluded from existing service calculations; no stock or WIP posting | Real number rollback, simultaneous remaining qty, supported downstream parity; opt-in SQL compiled not run |
| New via sourcing | Local callback proof: patch rejected before both callbacks; no-patch existing callback once each under owner tx, no field rows/audit | Existing source conversion and lock sequence unchanged | No sourcing field propagation or material fingerprint | Actual sourced target lifecycle/remap and SQL races held |
| Edit | Actual typed field patch set/clear preserves total, advances rowversion, stale request rejected | Existing root/revision/approval locks; expected source rev required | Exact policy pin, disabled and mismatched scopes denied; pending approval denies new field patch and returns read-only; no approval fingerprint edits | SQL concurrent edit/approval contention and downstream receipt/PI parity |
| Revise | Actual draft source rowversion, previous revision CANCELLED with originals; current values copied/patched; injected audit failure rolls back old/new revisions and PR consumption | Existing latest, lock, revision number, source rowversion | Historical view read-only, metadata-only audit; generated values excluded from PR qty | Actual SQL fault before each durable save, concurrency with GR and sourcing/approval |
| Delete, cancel, close/reopen | Delete local exact field FK cascade, same-number other scope preserved, audit and PR stamps; cancel retains values; close/reopen unchanged | Existing latest/version/status/usage/approval rules | No field-independent delete; no new quantity/cost writer | Actual SQL cascade/deadlock/receipt dependency and file parity |
| Other commercial/stock/production | No changes to corresponding owner flows by Gate 5B | Existing protections unchanged by Gate 5B; concurrent WO quick edit separate | No independent ledger/cost/qty/WIP changes; no field input to costing, valuation or approval | Real paired parity/rollback/period/future-date, concurrent WO changes assessed separately |

No assertion of actual P2-P5 stock lock/fingerprint execution for new independent movements: Gate 5B adds none. A SQLite PASS cannot prove SQL Server lock behavior. Existing SQL test groups remain opt-in and report skips.

Final checked evidence: post-regression source hash inventory 0 drift, all five test DLL SHA256 hashes unchanged; full regression exit 0 and TRX counters match the console. The historical 384 build warnings are not a clean security audit: restore used NuGetAudit=false for reproducible local coding checks; earlier Core build logged cached package vulnerability warnings, not remedied by Gate 5B. No commit/push/merge, DB change, rollout or activation. GO for local coding-only handoff, NO-GO production acceptance. Gate 5C is not started.
