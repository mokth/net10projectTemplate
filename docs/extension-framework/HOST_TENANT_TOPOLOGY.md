# Gate 0 host and tenant topology

## Verified source

`ErpWeb/Program.cs` reads DefaultConnection and calls AddErpWebModel/AddErpWebCore. `ErpWeb.Model/ModelServiceCollectionExtensions.cs:13-17` registers AppDbContextFactory with ONE UseSqlServer connection string for that process. `ErpWeb.Core/Services/TenantScopeContext.cs` derives trusted company/branch/location/user from current user claims; company and branch maximum length is 5, location/user 10. Requests do not select a new DB connection. ADMIN/SYSTEM_ADMIN ordinary access bypass in AccessRightService is not deployment package approval.

Proposed metadata domain: same business DefaultConnection database. GLOBAL means that database's installed/approved package state, not all customer DBs or all IIS servers. Different customer DB deployments have separate metadata and must not assume cross-DB atomic activation. No runtime tenant switching, cross-company command, impersonation or intercompany endpoint is implemented.

## Unknown deployment facts (acceptance blockers)

Actual IIS site/application bindings, node count, load balancing/affinity, physical database identity, SQL isolation/index state, deployment owner role, all-node release rollout, shared attachment root and production package inventory are NOT VERIFIED. This environment could not list LocalDB configuration or connect to local SQLEXPRESS. No application connection string was read, printed or used. No production database was opened.

Prototype uses separate package-free .NET 10 host on loopback with fixed server-side Company A fixture, ephemeral data-protection keys and no ERP services/config. Query company values are ignored. It is intentionally NOT an authentication implementation and MUST NOT be published as ERP. Kestrel path-base smoke evidence is not IIS evidence.

Proposed operating mode for first approval: zero or one approved customer group per IIS release. Multiple customer groups per host are not required by any concrete deployment evidence and remain unimplemented. Actual mode needs owner/release reviewer confirmation before production packaging. Standard release must have no GroupABC DLL/static assets/deps entry. Group release ships explicit external approved manifest + hash/version + host contract. Manifest permissions/signing must come from deployment trust; a writable sidecar from the RCL is not a trust anchor.

Multi-node operation requires coordinated matching release inventories before activation, or compatible-node routing plus fail-closed denial elsewhere. No cross-node proof was performed.

## Supplied instance preflight

Owner supplied `mokth\SQLEXPRESS`, database `ERPWeb`. Hostname matches local computer; read-only registry identifies `MSSQL16.SQLEXPRESS`, TCP enabled, configured port 1433. Named-instance discovery fails, explicit named pipe fails, local shared memory reports access denied, and localhost TCP 1433 times out. SQL login/query has not succeeded. See evidence/sql-requested-instance-*.log. No schema/data changes or scratch database creation attempted. Registry presence is not proof that SQL service/listener is reachable. Do not run destructive integration fixtures against ERPWeb.

The exact supplied connection string (Trusted_Connection, TrustServerCertificate, MultipleActiveResultSets) was also tested using Microsoft.Data.SqlClient 6.1.7 from the current application dependency graph. The client could not open the instance; see evidence/sql-exact-string-client.log. sql-preflight is a separate read-only auxiliary console, not a customer RCL or production project.

Owner-authorized SQL authentication was also attempted with credentials supplied only to the process environment and then cleared. Named instance still failed at discovery; TCP localhost and local-host address on port 1433 both timed out before authentication. Credentials were not validated or written into source/configuration/logs. See evidence/sql-auth-preflight.log.

## Owner-confirmed normal terminal access

Owner reports the SQL authentication command succeeds in their normal Windows PowerShell and ERPWeb is a local non-live database. The restricted agent still lacks SQL reachability. A local launcher now prepares a NEW owned scratch database instead of using ERPWeb. Build and no-SQL guard/mapping self-tests passed; SQL execution results are pending.

## Latest verified SQL evidence

The owner completed the local scratch runner: all 12 expected checks and owned cleanup PASS. The result/log/source commit/core hashes were verified from the saved artifacts. Normal Windows SQL access is established. Restrictions in the agent session remain an environmental fact, not an unresolved SQL-login requirement. IIS/node topology and complete production transaction-path parity remain unverified.

## Local-development continuation - 15 December 2026

Owner selected local development. The isolated prototype now includes an async fail-closed route outlet, stale-generation protection, prerender data transfer and in-circuit revocation/action controls. All 25 component checks and 34 fresh publish/HTTP probes pass. Real-browser checks are pending: Chrome cannot reach servers launched inside the restricted agent, so Run-Gate0-Web-Local.cmd starts the same loopback fixture in normal Windows. See [LOCAL_DEVELOPMENT_BROWSER_PROOF.md](LOCAL_DEVELOPMENT_BROWSER_PROOF.md). No production files were changed; IIS is not marked passed.
