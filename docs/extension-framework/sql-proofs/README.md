# Local SQL proof runner

Run `Run-Gate0-Local.cmd` from this repository in your normal Windows session, where SQL already connects. The launcher prompts for the SQL password and keeps it only in the child process environment; it restores the previous process environment on exit. No password is included in files, arguments or logs.

Default server: `mokth\SQLEXPRESS`, default SQL user: `sa`. The runner opens `master` for creation/cleanup and its own `Gate0_Extension_<32 lowercase hex characters>` database. It does not open, read, copy, seed, alter or delete ERPWeb. It uses a new database with a run-specific ownership marker and verifies the database name, ID and marker before removal. Failures leave explicit cleanup evidence; never manually drop a database based on a shortened name.

It uses the current real DocumentNumberingService and PoOrderAttachmentService. Only the three required existing EF table configurations are installed in the scratch database. Synthetic policy/audit/version tables and a synthetic document marker are test fixtures. File failures use only an owned temporary folder and Windows file-sharing locks.

The twelve checks cover:

1. Real SO/PO number allocation plus a synthetic document marker roll back together.
2. Two concurrent real number allocations commit distinct values.
3. Date-table number allocation rolls back.
4. Synthetic SQL policy binding, audit and version roll back atomically.
5. Company/GLOBAL revocation interleavings cause the actual prototype pinning algorithm to retry.
6. Explicit branch denial beats a wildcard; other-company state stays isolated.
7. A stale rowversion rejects the second administrative mutation without audit/version leakage.
8. Three consecutive policy changes exhaust bounded retries and fail closed.
9. Real temporary attachment discard after a synthetic owner rollback deletes the intended row/file.
10. An injected SQL delete failure preserves the attachment row/file (SQL trigger/OUTPUT incompatibility is also a database failure, not evidence of the production trigger policy).
11. A Windows physical-delete failure is logged after the DB row was committed as deleted.
12. A failed postcommit attachment file move preserves recoverable state and succeeds on retry.

**Limits:** this runner does not execute full SO/PO/quotation/sourcing save services or new custom validation hooks. Parent ownership/stamping is synthetic. It is not full PR/CJ/approval regression, IIS/interactive/circuit testing, deployment trust verification or independent Gate 0 approval. A green run does not authorize Gate 1 by itself.

Offline verification, with no password or SQL connection:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\docs\extension-framework\Run-Gate0-Local.ps1 -SelfTest
```

Results and logs are saved under `docs/extension-framework/evidence/local-sql-*`. Send the result JSON (and log if a check fails) for evidence review. Check `cleanup` as well as check outcomes. Expected cleanup result: `PASS - scratch database and owned test files removed`.

Compilation and offline safety/mapping checks can be run by the restricted agent. Actual SQL executes in the user's normal terminal. The 14 December 2026 run returned all twelve expected PASS checks and successful owned cleanup; the saved result, log, source commit and core hashes have been verified. See ../evidence/local-sql-verified.json. Coverage limits above remain in force.
