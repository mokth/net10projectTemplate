# Reporting Phase 0: SQL Server synthetic snapshot/constraint proof

Run on your own development PC from **main**, with SQL Express running and a Windows account explicitly permitted to create/delete a new test database. Mok approved local scratch testing. Do not run against a customer or production SQL instance.

```powershell
cd C:\wincom\net10projects
.\scripts\testing\ReportingSqlProof\Run-SqlProof.ps1 -ApprovedLocalScratch
```

The project uses the existing SQL client version (`Microsoft.Data.SqlClient 6.1.7`), the existing resolved caching-memory package `10.0.14`, .NET 10 and Windows integrated security. Restore is offline (not a vulnerability audit). Connection is fixed to `.\SQLEXPRESS`, `master` for create/cleanup, and one generated `RptGate0_<GUID>` database. The new database alone enables snapshot isolation. Local certificate trust is allowed only for this hardcoded local synthetic test. No credentials, real ERP objects, existing ERP connection strings or other databases are read or modified. SQL Server must permit database creation; the test does not start services or change server configuration. A cleanup failure prints the exact database name; inspect it manually, do not delete other databases. A process crash/interruption during create can also leave the printed scratch database behind.

Proof cases: same document number across companies/branches, exact PO revision, owner check, missing scopes/revision, unchanged synthetic data/rowversions for a read, two independent SQL connections and a committed concurrent header/line update under SNAPSHOT isolation, fresh read, scope uniqueness, cross-company composite FK, and two-connection stale-CAS assignment. The table and schema names are synthetic, not the production persistence contract. Ownership is deliberately simplified; actual PO approval-reader policy, invoice/PO ERP read seams, field entitlement, branch-to-company template fallback, full DDL/upgrade/rollback and simultaneous publishing remain separate gates. Snapshot isolation must **not** be enabled on an ERP database without owner/DBA review; if unavailable there, use a separately reviewed consistent read alternative.

Expected success: every `PASS` line, cleanup of the generated database, exit code 0. Evidence file: `artifacts/reporting-gate0/sql-proof-result.log`. If a connection failure occurs before creation, no database was created or modified. This is not live ERP, migration or IIS acceptance.

The runner waits for the SQL proof process to finish its cleanup before reporting success/failure, even on Windows PowerShell 5.1. It captures stdout and stderr separately and merges them into the result log with the process exit code. A nonzero exit code never passes the gate. If a previous interrupted run did not print its `Cleaned up RptGate0_<GUID>` line, check that exact previous database name in `master` with `DB_ID` before considering any manual cleanup; the next run will not touch a previous database.
