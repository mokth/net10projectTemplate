# Local-development browser proof - 15 December 2026

**Status: PREPARED / BROWSER EXECUTION PENDING. Production files unchanged.**

Owner selected local development for the remaining web checks. IIS deployment verification is recorded separately and must not be labeled PASS from Kestrel results.

## Work completed

- Added only to docs/extension-framework/poc: a sealed host-owned outlet that denies rendering while an asynchronous authority check is pending, drops stale generations, and catches authority failures by denying the child.
- Company fixture pages check fresh authority before setting their loaded-key or using restored data. Only synthetic display data is transferred with PersistentComponentState between prerender and interactive startup; no authorization decision is persisted.
- Added loopback fixture controls for package/binding/menu/branch denial, ADMIN ordinary-menu bypass, authority outage, protected actions, internal navigation and document keys. These are in-memory first-party test presets, not ERP authentication/authorization implementations.
- Scoped business-service/read counters plus a server audit expose zero-call/zero-read assertions through visible fixture UI. No ERP services, DbContext, SQL or production configuration are used by this host.
- Fresh standard/group publish, manifest/route failures and root plus /erpweb HTTP SSR/assets/redirect checks passed: 25 component/contract checks and 34 runner scenarios. See evidence/poc-*.log and evidence/poc-results.json.
- Remote main/productionv2 refs were rechecked and remain 0a2817f / 2dc524d; local main is unchanged.

## Browser access blocker and local launcher

The in-app browser has no usable route in this session. Connected Chrome could not reach the agent-launched loopback fixture (ERR_CONNECTION_TIMED_OUT), even though CLI HTTP probes within the agent succeeded. See evidence/browser-connectivity.json. Those temporary servers were stopped. No browser lifecycle PASS is claimed.

Run the repository copy of Run-Gate0-Web-Local.cmd from normal Windows PowerShell. It validates the source hashes, republishes and checks the isolated fixture, then launches two loopback-only servers with root and /erpweb base paths. Keep the console open and return the printed URLs (or confirm it is running; evidence/browser-fixture-lease.json also records them). The agent then performs the browser interactions and stops only these owned servers using the run-specific stop marker. No passwords are needed. There is an automatic 20-minute lifetime.

## Planned browser acceptance cases (NOT RUN)

| Case | Expected observation |
|---|---|
| Deep link plus prerender/SignalR startup | Interactive marker true; restored data true; exactly one business read across prerender and hydration |
| Cross-company direct and internal links | Company B/C page denied for Company A; zero new business calls/reads |
| Standard alias redirect | Correct company target at root and /erpweb; same interactive circuit; no redirect loop/double load |
| Document parameter navigation | Fresh authority before key change; exactly one intended read per new document |
| Package revocation in an existing circuit | Child removed; next protected action denied; no new business read |
| ADMIN role | Ordinary menu bypass can work, but package/company/branch/binding denial still wins |
| Binding and branch denial | Denied child never loads business data; valid recovery is possible |
| Authority outage | Deny rendering/actions with no data reads; restore without breaking the circuit |
| Browser back/forward/refresh | Base path remains correct; expected read counts; fresh authority after refresh |
| Forged company query | Trusted fixture company remains authoritative |

These test only the proposed wrapper/state pattern in a throwaway host. Production page/API/grid/attachment/e-invoice guards are later-gate work; current ERP services and UI have not been changed. Full SO/PO/QT/sourcing/approval/PR/CJ SQL-path coverage and independent review remain separate requirements. A completed local browser proof does not count as an IIS deployment or authorize Gates 1+ by itself.
