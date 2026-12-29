# Subcon Rev 2 — SQL Server acceptance handoff (Wave 1)

**Do not use a customer database or `DefaultConnection`.** Real SQL Server concurrency proof is mandatory before acceptance or integration into local main. On 2026-12-29 the user expressly waived migration testing for this gate; retain the v5 migration and preflight as deployment artifacts, not as an acceptance requirement. These instructions are for the operator with access to SQL Server; nothing in this document has yet been executed on SQL Server from the restricted agent session.

## 1. Establish a disposable concurrency test catalog

Use a local or otherwise authorized SQL Server instance. Create or confirm an empty disposable non-customer database with "test" in the catalog name, e.g. ERPWEB_Subcon_Test_Concurrency. Verify its identity in SSMS. The integration fixture calls EnsureCreatedAsync when it connects; this is test schema initialization, not a migration of a live ERP database.

## 2. Migration test scope (waived)

Do not execute the v5 deployment migration during this acceptance gate. The user specifically waived migration testing, not concurrency or outstanding scenario tests. The existing scripts/check-subcon-daily-operations.sql and scripts/create-subcon-v5-daily-operations.sql remain in the implementation for a later, separately controlled deployment. No customer backup restore, WITH REPLACE, role grant, or policy activation is required.
## 3. Diagnose the connection before running real SQL Server tests

The strict fixture now distinguishes a missing test-process setting, malformed or non-test catalog, login/catalog refusal, and unreachable SQL instance. It verifies SELECT DB_NAME() before EF initializes the test schema. It never prints the connection string or credentials.

For Windows authentication in the same host PowerShell session, verify the instance name and read-only catalog connectivity first:

```powershell
Get-Service -Name 'MSSQL*' | Select-Object Name,Status
sqlcmd -S '.\SQLEXPRESS' -E -d 'ERPWEB_Subcon_Test_Concurrency' -l 5 -b -Q "SET NOCOUNT ON; SELECT DB_NAME() AS ActualDatabase;"
```

If the connectivity probe fails, fix the reported instance/login/catalog rather than repeating concurrency tests. If using the default SQL Server instance (MSSQLSERVER), its local server name is "." instead of ".\SQLEXPRESS". Confirm the actual test catalog exists and is disposable before testing. If sqlcmd is unavailable, use SSMS with the same server and database.

## 4. Run real SQL Server tests from the host PowerShell session

Recommended operator launcher: double-click Run-SubconSqlConcurrency.cmd in this directory. It invokes the PowerShell launcher, prompts for the local SQL credential without storing it, verifies SQLEXPRESS and the fixed disposable catalog, creates that catalog only if absent, builds and runs the strict suite, and saves a timestamped TRX. It does not execute the v5 migration, change a customer database, or commit Git changes. It needs to run from the host session because the agent command session received Windows error 5 (Access Denied) on SQL shared memory and named pipes.

Use the feature worktree, not `main`. Set the connection string in the **same PowerShell process**. The example assumes Windows authentication and a trusted local SQL Express instance; adapt the server/catalog to the verified disposable catalog. Never paste a password into chat or commit a connection string.

```powershell
Set-Location -LiteralPath 'C:\wincom\net10projects\.worktree-subcon-rev2'
$env:ConnectionStrings__SqlServerTestConnection = 'Server=.\SQLEXPRESS;Database=ERPWEB_Subcon_Test_Concurrency;Integrated Security=True;TrustServerCertificate=True;Connect Timeout=10;'
$env:ERPWEB_REQUIRE_SQLSERVER_TESTS = '1'
# Verify server/catalog in SSMS first. Run the build to ensure current source is tested.
dotnet build ErpWeb.Tests\ErpWeb.Tests.csproj --no-restore -m:1 --nologo
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
dotnet test ErpWeb.Tests\ErpWeb.Tests.csproj --no-build --filter 'Category=Subcon&Category=SqlServer' -m:1 --nologo --logger 'console;verbosity=normal' --logger 'trx;LogFileName=subcon-rev2-sqlserver-acceptance.trx' --results-directory 'docs\subcon-daily-operations\test-results'
$testExit = $LASTEXITCODE
Remove-Item Env:\ERPWEB_REQUIRE_SQLSERVER_TESTS -ErrorAction SilentlyContinue
Remove-Item Env:\ConnectionStrings__SqlServerTestConnection -ErrorAction SilentlyContinue
if ($testExit -ne 0) { throw 'SQL Server acceptance failed; inspect the TRX.' }
```

`ERPWEB_REQUIRE_SQLSERVER_TESTS=1` turns an unavailable scratch connection into a test failure, rather than an apparent pass with no database work. It does not replace the operator's disposable-catalog check. Verify the actual SQL test cases ran, including job edit/post, policy disable/post or rollback, competing receipt/send-out, lost response/retry, and failure injection. Report test counts and any failures. Do not remove or bypass assertions to force acceptance.

## 5. Acceptance decision

Attach the saved concurrency TRX and remaining scenario results to `wave-1-evidence.md`. The user has approved the S16 latest-first scope revision in s16-approved-scope-revision.md; the original unsupported mid-chain WAC operation must still fail atomically. Verify the revised correction and exact repost scenario, retaining all existing engine controls. Wave 2 and integration into local main must remain blocked until real SQL Server concurrency and the outstanding scenario tests have passed and the changes are approved. Do not include unrelated main worktree changes in the eventual commit.
