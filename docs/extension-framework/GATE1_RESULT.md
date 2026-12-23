# Customer extension framework: Gate 1 foundation

> Historical foundation checkpoint. The owner subsequently authorized Gate 2. See [GATE2_RESULT.md](GATE2_RESULT.md) for the current implementation and evidence.

Implemented on 2026-12-15 against local `main` at `0a2817fa17a7eb99dbc8a3caf3119584c77d9120`.
The owner authorized continued coding and deferred browser waiting/testing. This supersedes the earlier Gate 0 stop for foundation work; it does not turn unexecuted browser/IIS or SQL tests into passes.

The foundation is implemented. It introduces no customer transaction workflow, active rule, custom route, admin screen or automatic schema migration. Gates 2 onward are separate, unimplemented stages.

## Changes

| Area | Implementation |
|---|---|
| Contracts | `ErpWeb.Extensions.Abstractions`: immutable document/line/rule snapshots, execution scope, validation result and dispatcher contract; no ERP project dependencies |
| Host | `ErpWeb.Extensions.Host`: explicit compiled package registry, external manifest validation, metadata-only architecture inspector and known-empty foundation dispatcher |
| Sample | `ErpWeb.Extensions.SampleGroup`: no-op RCL, non-routed component, scoped CSS and static probe asset; no business service calls |
| Composition | `ErpWeb/Program.cs` registers extensions after `AddErpWebCore`; integrity failures terminate startup with a nonzero process exit code |
| Packaging | Default `CustomerGroupPackage` is empty; `SampleGroup` conditionally references only the sample; unreviewed package selections fail the build |
| Metadata | Four additive entities/configurations/DbSets: package, activation, operation audit and cache state |
| SQL | Manual install script plus empty-only teardown; no script executed against ERPWeb |
| CI | Foundation test and publish-isolation workflow; deliberately unsafe fixture is inspected without loading it and never shipped by the host |

Existing SO/PO shared service registrations, standard routing, menu synchronization, authorization, save transactions, numbering, quotation conversion, sourcing, attachments, costing, quantity/WIP, POST/ROLLBACK and closed/future-period controls are unchanged. `AppDbContext` adds only four DbSets; its existing configuration and save/ownership logic are preserved.

## Verification

| Check | Result | Evidence |
|---|---|---|
| Final Release solution build | PASS, 0 errors (incremental final build: 0 warnings) | `evidence/gate1-build-final.log` |
| New foundation/architecture tests | PASS: 16 passed, 0 failed, 0 skipped | `evidence/gate1-tests/foundation.trx` |
| Existing focused ERP regression | PASS: 396 passed, 0 failed, 0 skipped | `evidence/gate1-tests/regression.trx` |
| Standard and sample publish | PASS: no sample DLL/assets/dependency entries in standard; sample DLL/assets present in group; unsafe fixture absent in both | `evidence/gate1-publish-layout.json` |
| Shared assembly identity | PASS: Core, Model, UI, Abstractions and Host hashes identical between the two publish outputs | `evidence/gate1-publish-layout.json` |
| Published-process startup | PASS: 5 checks; standard and trusted sample start without a reachable SQL database; missing manifest, incorrect hash and unavailable package fail with exit code 1 | `evidence/gate1-startup-result.json` |
| Protected business source | PASS: historical 2,698-file snapshot differs only at five explicit foundation seams; existing context behavior unchanged | `evidence/gate1-source-boundary.json` |
| New SQL installation/teardown | NOT EXECUTED; reviewed source and SQL-provider EF model metadata only | `scripts/create-extension-foundation.sql` |
| Full regression suite | NOT COMPLETED; focused results above are not a full-suite pass | historical Gate 0 baseline |
| Browser / interactive circuits / IIS | DEFERRED by owner for continued coding; no pass claimed | owner instruction 2026-12-15 |

The earlier twelve SQL proofs remain historical Gate 0 evidence against their recorded source/assembly hash. Foundation changes legitimately produce a new Core assembly hash. Do not refresh or relabel the old proof as a test of these new tables or future validation hooks.

## Operating boundary

- Standard installation uses no customer package, release manifest or extension metadata queries. No business services consume the dispatcher yet.
- Sample installation supports one explicitly referenced group package, contract version 1 and exact external release provenance. Missing/malformed/mismatched configuration fails startup. No directory scanning or dynamic DLL loading exists.
- The external release manifest is deployment-owner controlled and read-only to the application account. Hashes prove correspondence to that trusted manifest; they do not independently establish trust in its author.
- The architecture inspector is defense in depth for reviewed first-party assemblies, not a sandbox. Every routed extension component is rejected in this stage; guarded routes and dual Blazor route registration belong to Gate 4.
- Activation defaults to disabled. There is no package approval, activation mutation, settings page, policy cache or company/branch resolver yet. GLOBAL cache scope will apply only within this host's configured business database; it implies no cross-database or cross-node coordination.
- The SQL audit trigger rejects normal UPDATE/DELETE; deployment/database owners can alter SQL objects. Future admin operations must implement permission checks and atomic binding/audit/version changes before any activation is exposed.
- Do not deploy this foundation-only host over a future release/database that already depends on mandatory custom rules. This stage has no authority reader for those bindings.

See [FOUNDATION_RUNBOOK.md](FOUNDATION_RUNBOOK.md) for build, publish, manifest and SQL handling. No commit, push or deployment was performed; prior user changes remain intact.
