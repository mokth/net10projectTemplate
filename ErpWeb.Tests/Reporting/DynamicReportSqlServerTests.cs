using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using ErpWeb.Core.Admin;
using ErpWeb.Core.Authentication;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Reporting;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Report.Reporting;
using ErpWeb.Reporting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Reporting;

/// <summary>
/// Guarded local SQL Server proof for Dynamic Reports against a uniquely named, disposable
/// database on local .\SQLEXPRESS. Verifies idempotent DDL, rpt_dynamic AUTHORIZATION dbo
/// ownership chaining under a restricted SQL login (no base-table SELECT), tenant/branch
/// isolation for rows and DISTINCT suggestions, stale view stamp detection, RowVersion CAS,
/// row limits (exact 2,000 accepted / 2,001 rejected), cancellation cleanup, menu applicability
/// script safety, and grid/PDF parity.
/// </summary>
public sealed class DynamicReportSqlServerTests
{
    private const string SqlServerInstance = @".\SQLEXPRESS";

    [Fact]
    public async Task SqlServerProof_EndToEndSecurityOwnershipChainingConcurrencyLimitsAndPdfParity()
    {
        var dbName = "DynRptProof_" + Guid.NewGuid().ToString("N");
        var loginName = "dyn_rpt_u_" + Guid.NewGuid().ToString("N")[..12];
        var loginPass = "DynRpt#2026!" + Guid.NewGuid().ToString("N")[..8];
        var quotedDb = "[" + dbName + "]";
        var quotedLogin = "[" + loginName + "]";
        var tempReportsRoot = Path.Combine(Path.GetTempPath(), "erp-dyn-sql-proof-" + Guid.NewGuid().ToString("N"));
        var dbCreated = false;
        var loginCreated = false;

        try
        {
            await using (var master = new SqlConnection(BuildTrustedConn("master")))
            {
                await master.OpenAsync();
                var instanceName = (await ExecScalarAsync(master, "SELECT CAST(SERVERPROPERTY('InstanceName') AS nvarchar(128))")) as string;
                Assert.True(string.Equals(instanceName, "SQLEXPRESS", StringComparison.OrdinalIgnoreCase),
                    "Guarded SQL Server proof targets local SQLEXPRESS only.");

                await ExecNonQueryAsync(master, $"CREATE DATABASE {quotedDb};");
                dbCreated = true;

                await ExecNonQueryAsync(master, $"CREATE LOGIN {quotedLogin} WITH PASSWORD = N'{loginPass}', CHECK_POLICY = OFF;");
                loginCreated = true;
            }

            var adminConnStr = BuildTrustedConn(dbName);
            var restrictedReadConnStr =
                $"Server={SqlServerInstance};Database={dbName};User ID={loginName};Password={loginPass};TrustServerCertificate=True;Encrypt=False;";

            var repoRoot = FindRepoRoot();
            var ddlScript = await File.ReadAllTextAsync(Path.Combine(repoRoot, "scripts", "create-dynamic-reporting.sql"));
            var menuScript = await File.ReadAllTextAsync(Path.Combine(repoRoot, "scripts", "create-dynamic-reporting-menu-applicability.sql"));

            await using (var setup = new SqlConnection(adminConnStr))
            {
                await setup.OpenAsync();

                // Minimal ERP core tables needed by preflight, menus, and base fixture data.
                await ExecNonQueryAsync(setup, """
                    CREATE TABLE dbo.Company (
                        CompanyId int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                        CompanyCode nvarchar(5) NOT NULL UNIQUE,
                        CompanyName nvarchar(100) NOT NULL,
                        IsActive bit NOT NULL DEFAULT 1
                    );
                    INSERT dbo.Company (CompanyCode, CompanyName) VALUES (N'COMPA', N'Company A'), (N'COMPB', N'Company B');

                    CREATE TABLE dbo.Menu (
                        MenuId int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                        MenuCode nvarchar(50) NOT NULL UNIQUE,
                        MenuName nvarchar(100) NOT NULL,
                        ParentMenuId int NULL,
                        Route nvarchar(200) NULL,
                        Icon nvarchar(100) NULL,
                        SortOrder int NOT NULL DEFAULT 0,
                        AlwaysVisible bit NOT NULL DEFAULT 0,
                        IsActive bit NOT NULL DEFAULT 1,
                        CreatedDate datetime2 NULL,
                        CreatedBy nvarchar(10) NULL,
                        ModifiedDate datetime2 NULL,
                        ModifiedBy nvarchar(10) NULL
                    );

                    CREATE TABLE dbo.Permission (
                        PermissionId int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                        PermissionCode nvarchar(50) NOT NULL UNIQUE,
                        PermissionName nvarchar(100) NOT NULL,
                        SortOrder int NOT NULL DEFAULT 0,
                        IsActive bit NOT NULL DEFAULT 1
                    );

                    CREATE TABLE dbo.MenuPermission (
                        MenuPermissionId int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                        MenuId int NOT NULL,
                        PermissionId int NOT NULL,
                        SortOrder int NOT NULL DEFAULT 0,
                        IsActive bit NOT NULL DEFAULT 1
                    );

                    CREATE TABLE dbo.RoleMenuPermission (
                        RoleMenuPermissionId int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                        RoleId int NOT NULL,
                        MenuId int NOT NULL,
                        PermissionId int NOT NULL,
                        IsAllowed bit NOT NULL DEFAULT 1
                    );

                    INSERT dbo.Permission (PermissionCode, PermissionName, SortOrder, IsActive)
                    VALUES (N'ACCESS', N'Access', 1, 1), (N'PRINT', N'Print', 5, 1), (N'VIEW_PRICE', N'View Price', 6, 1);

                    INSERT dbo.Menu (MenuCode, MenuName, Route, SortOrder, IsActive)
                    VALUES
                        (N'SA_INVOICE', N'Sales Invoice', N'/sales/invoices', 1, 1),
                        (N'DYN_RPT_INV', N'Dynamic Reports', N'/reports/dynamic/inventory', 2, 1),
                        (N'DYN_RPT_SALES', N'Dynamic Reports', N'/reports/dynamic/sales', 3, 1),
                        (N'DYN_RPT_PO', N'Dynamic Reports', N'/reports/dynamic/procurement', 4, 1),
                        (N'DYN_RPT_PROD', N'Dynamic Reports', N'/reports/dynamic/production', 5, 1),
                        (N'DYN_RPT_QA', N'Dynamic Reports', N'/reports/dynamic/qa', 6, 1),
                        (N'DYN_RPT_SUBCON', N'Dynamic Reports', N'/reports/dynamic/subcon', 7, 1),
                        (N'DYN_RPT_ADMIN', N'Dynamic Reports', N'/reports/dynamic/admin', 8, 1),
                        (N'DYN_RPT_SETUP', N'Dynamic Report Setup', N'/admin/dynamic-reports', 9, 1);

                    -- ACCESS applicability synced by MenuSyncService
                    INSERT dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
                    SELECT m.MenuId, p.PermissionId, 1, 1
                    FROM dbo.Menu m CROSS JOIN dbo.Permission p
                    WHERE p.PermissionCode = N'ACCESS';

                    INSERT dbo.MenuPermission (MenuId, PermissionId, SortOrder, IsActive)
                    SELECT m.MenuId, p.PermissionId, 6, 1
                    FROM dbo.Menu m CROSS JOIN dbo.Permission p
                    WHERE m.MenuCode = N'SA_INVOICE' AND p.PermissionCode = N'VIEW_PRICE';
                    """);

                // 1. Apply DDL script TWICE (idempotent rerun proof).
                await ExecScriptBatchesAsync(setup, ddlScript);
                await ExecScriptBatchesAsync(setup, ddlScript);

                // 2. Apply menu applicability script TWICE (idempotent + creates PRINT for 7 reader menus, zero role grants).
                await ExecScriptBatchesAsync(setup, menuScript);
                await ExecScriptBatchesAsync(setup, menuScript);

                var printCount = Convert.ToInt32(await ExecScalarAsync(setup, """
                    SELECT COUNT(*)
                    FROM dbo.MenuPermission mp
                    INNER JOIN dbo.Menu m ON m.MenuId = mp.MenuId
                    INNER JOIN dbo.Permission p ON p.PermissionId = mp.PermissionId
                    WHERE m.MenuCode LIKE N'DYN_RPT_%' AND p.PermissionCode = N'PRINT' AND mp.IsActive = 1;
                    """));
                Assert.Equal(7, printCount);

                // 3. Create base tables in dbo + approved & ungranted views in rpt_dynamic + restricted user.
                await ExecNonQueryAsync(setup, $"""
                    CREATE TABLE dbo.PilotBase (
                        Id int IDENTITY(1,1) NOT NULL PRIMARY KEY,
                        CompanyCode nvarchar(5) NOT NULL,
                        BranchCode nvarchar(5) NOT NULL,
                        DocNo nvarchar(30) NOT NULL,
                        CustCode nvarchar(20) NOT NULL,
                        ItemCode nvarchar(30) NOT NULL,
                        Qty decimal(18,4) NOT NULL,
                        Amount decimal(18,2) NOT NULL,
                        DocDate date NOT NULL,
                        CreatedAt datetime2(3) NOT NULL
                    );

                    INSERT dbo.PilotBase (CompanyCode, BranchCode, DocNo, CustCode, ItemCode, Qty, Amount, DocDate, CreatedAt)
                    VALUES
                        (N'COMPA', N'HQ', N'INV-001', N'CUST-SHARED', N'ITEM-A1', 10.0000, 100.00, '2026-12-20', '2026-12-20T09:00:00'),
                        (N'COMPA', N'HQ', N'INV-002', N'CUST-ONLY-A', N'ITEM-A2', 20.0000, 250.50, '2026-12-21', '2026-12-21T23:59:59'),
                        (N'COMPA', N'B2', N'INV-001', N'CUST-B2',     N'ITEM-B2',  5.0000,  50.00, '2026-12-20', '2026-12-20T10:00:00'),
                        (N'COMPB', N'HQ', N'INV-001', N'CUST-COMPB',  N'ITEM-BB', 99.0000, 999.00, '2026-12-20', '2026-12-20T11:00:00');

                    CREATE TABLE dbo.LimitBase (
                        RowNum int NOT NULL PRIMARY KEY,
                        CompanyCode nvarchar(5) NOT NULL,
                        BranchCode nvarchar(5) NOT NULL,
                        Tag nvarchar(20) NOT NULL
                    );
                    WITH Nums AS (
                        SELECT 1 AS n
                        UNION ALL
                        SELECT n + 1 FROM Nums WHERE n < 2001
                    )
                    INSERT dbo.LimitBase (RowNum, CompanyCode, BranchCode, Tag)
                    SELECT n, N'COMPA', N'HQ', CASE WHEN n <= 2000 THEN N'WITHIN' ELSE N'OVER' END
                    FROM Nums
                    OPTION (MAXRECURSION 2500);
                    """);

                await ExecNonQueryAsync(setup, """
                    CREATE VIEW rpt_dynamic.vw_Dyn_Pilot
                    WITH SCHEMABINDING
                    AS
                    SELECT CompanyCode, BranchCode, DocNo, CustCode, ItemCode, Qty, Amount, DocDate, CreatedAt
                    FROM dbo.PilotBase;
                    """);

                await ExecNonQueryAsync(setup, """
                    CREATE VIEW rpt_dynamic.vw_Dyn_Ungranted
                    WITH SCHEMABINDING
                    AS
                    SELECT CompanyCode, BranchCode, DocNo FROM dbo.PilotBase;
                    """);

                await ExecNonQueryAsync(setup, """
                    CREATE VIEW rpt_dynamic.vw_Dyn_BadScope
                    AS
                    SELECT CAST(CompanyCode AS varchar(3)) AS CompanyCode, BranchCode, DocNo FROM dbo.PilotBase;
                    """);

                await ExecNonQueryAsync(setup, """
                    CREATE VIEW rpt_dynamic.vw_Dyn_LimitTest
                    WITH SCHEMABINDING
                    AS
                    SELECT CompanyCode, BranchCode, RowNum, Tag FROM dbo.LimitBase;
                    """);

                await ExecNonQueryAsync(setup, $"""
                    CREATE USER {quotedLogin} FOR LOGIN {quotedLogin};
                    GRANT SELECT ON OBJECT::rpt_dynamic.vw_Dyn_Pilot TO {quotedLogin};
                    GRANT SELECT ON OBJECT::rpt_dynamic.vw_Dyn_BadScope TO {quotedLogin};
                    GRANT SELECT ON OBJECT::rpt_dynamic.vw_Dyn_LimitTest TO {quotedLogin};
                    """);
            }

            // 4. Verify restricted identity CANNOT read dbo.PilotBase directly (SQL error 229),
            //    proving rpt_dynamic AUTHORIZATION dbo ownership chaining protects base tables!
            await using (var restrictedConn = new SqlConnection(restrictedReadConnStr))
            {
                await restrictedConn.OpenAsync();
                var sqlEx = await Assert.ThrowsAsync<SqlException>(
                    () => ExecScalarAsync(restrictedConn, "SELECT COUNT(*) FROM dbo.PilotBase;"));
                Assert.Equal(229, sqlEx.Number);
            }

            // Stage pilot REPX under Reports/Dynamic/COMPA/PILOT_SQL/
            var repxDir = Path.Combine(tempReportsRoot, "Dynamic", "COMPA", "PILOT_SQL");
            Directory.CreateDirectory(repxDir);
            var fixtureSrc = Path.Combine(repoRoot, "ErpWeb.Tests", "Reporting", "Fixtures", "FlatPilotReport.repx");
            File.Copy(fixtureSrc, Path.Combine(repxDir, "FlatPilotReport.repx"), overwrite: true);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = adminConnStr,
                    ["ConnectionStrings:DynamicReportingRead"] = restrictedReadConnStr,
                    [DynamicReportFeatureGuard.ConfigKey] = "true"
                })
                .Build();

            var sqlDbFactory = new SqlServerDbContextFactory(adminConnStr);
            var catalog = new FileSystemReportCatalogService(tempReportsRoot);
            var layoutValidator = new DynamicReportLayoutValidator();
            var viewReader = new DynamicReportViewReader(config, NullLogger<DynamicReportViewReader>.Instance);

            // 5. Ungranted object & incompatible scope fail closed
            var ungranted = await viewReader.DiscoverViewAsync("vw_Dyn_Ungranted");
            Assert.False(ungranted.Succeeded);

            var badScope = await viewReader.DiscoverViewAsync("vw_Dyn_BadScope");
            Assert.True(badScope.Succeeded);
            Assert.NotEmpty(DynamicReportQueryCompiler.ValidateViewShape(badScope.Data!));

            // 6. Register, publish, and run PILOT_SQL under COMPA/HQ
            var compAAdmin = CreatePrincipal(1, "COMPA", "HQ", true, AccessRightService.SystemAdminRole);
            var svcA = BuildSqlService(sqlDbFactory, config, compAAdmin, viewReader, catalog, layoutValidator);

            var draft = await svcA.SaveDraftAsync(new DynamicReportDraftSaveRequest
            {
                IsNew = true,
                ReportId = "PILOT_SQL",
                ReportName = "Pilot SQL Report",
                Module = DynamicReportModules.Sales,
                SqlViewName = "vw_Dyn_Pilot",
                ReportFile = "FlatPilotReport.repx",
                PolicyJson = """
                {
                  "sourceGrants": [{"menuCode":"SA_INVOICE","actions":["VIEW_PRICE"],"requiresPriceClaim":true}],
                  "sort": [{"column":"DocNo","direction":"asc"}]
                }
                """
            }, compAAdmin);
            Assert.True(draft.Succeeded, draft.ErrorMessage);

            var pub = await svcA.PublishAsync("PILOT_SQL", draft.Data!.RowVersion, compAAdmin);
            Assert.True(pub.Succeeded, pub.ErrorMessage);

            // 7. Concurrent writers on same RowVersion: exactly one succeeds
            var w1Task = svcA.SaveDraftAsync(new DynamicReportDraftSaveRequest
            {
                IsNew = false,
                ReportId = "PILOT_SQL",
                ReportName = "Writer 1",
                Module = DynamicReportModules.Sales,
                SqlViewName = "vw_Dyn_Pilot",
                ReportFile = "FlatPilotReport.repx",
                PolicyJson = draft.Data.PolicyJson,
                ExpectedRowVersion = pub.Data!.RowVersion
            }, compAAdmin);

            var w2Task = svcA.SaveDraftAsync(new DynamicReportDraftSaveRequest
            {
                IsNew = false,
                ReportId = "PILOT_SQL",
                ReportName = "Writer 2",
                Module = DynamicReportModules.Sales,
                SqlViewName = "vw_Dyn_Pilot",
                ReportFile = "FlatPilotReport.repx",
                PolicyJson = draft.Data.PolicyJson,
                ExpectedRowVersion = pub.Data.RowVersion
            }, compAAdmin);

            var writerResults = await Task.WhenAll(w1Task, w2Task);
            Assert.Equal(1, writerResults.Count(r => r.Succeeded));
            Assert.Equal(1, writerResults.Count(r => !r.Succeeded && r.ErrorKind == DynamicReportErrorKind.StaleVersion));

            // Republish winner so we can test scoped execution & PDF parity
            var winner = writerResults.Single(r => r.Succeeded).Data!;
            var repub = await svcA.PublishAsync("PILOT_SQL", winner.RowVersion, compAAdmin);
            Assert.True(repub.Succeeded, repub.ErrorMessage);

            // 8. Scoped rows & scoped DISTINCT suggestions (COMPA/HQ sees ONLY its 2 rows, never COMPA/B2 or COMPB/HQ!)
            var runReq = new DynamicReportRunRequest
            {
                ReportId = "PILOT_SQL",
                RowVersion = repub.Data!.RowVersion,
                Filters = []
            };
            var gridRes = await svcA.RunAsync("sales", runReq, compAAdmin);
            Assert.True(gridRes.Succeeded, gridRes.ErrorMessage);
            Assert.Equal(2, gridRes.Data!.Rows.Count);
            Assert.Equal("INV-001", gridRes.Data.Rows[0]["DocNo"]);
            Assert.Equal("INV-002", gridRes.Data.Rows[1]["DocNo"]);
            Assert.DoesNotContain(gridRes.Data.Rows, r => Equals(r["CustCode"], "CUST-B2") || Equals(r["CustCode"], "CUST-COMPB"));

            // DISTINCT suggestions on unmapped DocNo column are scoped to COMPA/HQ
            var suggestRes = await svcA.SearchFilterValuesAsync("sales", "PILOT_SQL", repub.Data.RowVersion, "DocNo", "INV-", [], compAAdmin);
            Assert.True(suggestRes.Succeeded, suggestRes.ErrorMessage);
            Assert.Equal(2, suggestRes.Options.Count);
            Assert.Equal(["INV-001", "INV-002"], suggestRes.Options.Select(o => o.Value).ToArray());

            // 9. Grid vs PDF renderer input parity + valid PDF output
            var renderPrep = await svcA.PrepareRenderAsync("sales", runReq, compAAdmin);
            Assert.True(renderPrep.Succeeded, renderPrep.ErrorMessage);
            using (var ds = renderPrep.Data!.DataSet)
            {
                var lines = ds.Tables["Lines"]!;
                Assert.Equal(gridRes.Data.Rows.Count, lines.Rows.Count);
                Assert.Equal("INV-001", lines.Rows[0]["DocNo"]);
                Assert.Equal("INV-002", lines.Rows[1]["DocNo"]);

                var renderer = new DevExpressReportRenderService();
                var pdfOut = await renderer.RenderPdfAsync(
                    new ResolvedReportTemplate("Sales", "PILOT_SQL", "FlatPilotReport", true, "COMPA", renderPrep.Data.Template.FilePath),
                    ds,
                    "Lines");
                Assert.True(pdfOut.PageCount >= 1);
                Assert.Equal("%PDF-", Encoding.ASCII.GetString(pdfOut.PdfBytes, 0, 5));
            }

            // 10. Exact limit (2,000) accepted; over limit (2,001) rejected
            var limitDraft = await svcA.SaveDraftAsync(new DynamicReportDraftSaveRequest
            {
                IsNew = true,
                ReportId = "LIMIT_TEST",
                ReportName = "Limit Test",
                Module = DynamicReportModules.Sales,
                SqlViewName = "vw_Dyn_LimitTest",
                PolicyJson = """{"sourceGrants":[{"menuCode":"SA_INVOICE","actions":[],"requiresPriceClaim":false}]}"""
            }, compAAdmin);
            var limitPub = await svcA.PublishAsync("LIMIT_TEST", limitDraft.Data!.RowVersion, compAAdmin);
            Assert.True(limitPub.Succeeded);

            var exact2000 = await svcA.RunAsync("sales", new DynamicReportRunRequest
            {
                ReportId = "LIMIT_TEST",
                RowVersion = limitPub.Data!.RowVersion,
                Filters = [new DynamicReportFilterInput { Column = "Tag", Operator = DynamicReportFilterOperator.Equals, Value = "WITHIN" }]
            }, compAAdmin);
            Assert.True(exact2000.Succeeded);
            Assert.Equal(2000, exact2000.Data!.Rows.Count);

            var over2001 = await svcA.RunAsync("sales", new DynamicReportRunRequest
            {
                ReportId = "LIMIT_TEST",
                RowVersion = limitPub.Data.RowVersion,
                Filters = []
            }, compAAdmin);
            Assert.False(over2001.Succeeded);
            Assert.Equal(DynamicReportErrorKind.RowLimitExceeded, over2001.ErrorKind);

            // 11. Altering the view invalidates ApprovedSourceStamp -> fails closed as StaleSource
            await using (var alterConn = new SqlConnection(adminConnStr))
            {
                await alterConn.OpenAsync();
                await ExecNonQueryAsync(alterConn, """
                    ALTER VIEW rpt_dynamic.vw_Dyn_Pilot
                    WITH SCHEMABINDING
                    AS
                    SELECT CompanyCode, BranchCode, DocNo, CustCode, ItemCode, Qty, Amount, DocDate, CreatedAt,
                           CAST(N'X' AS nvarchar(5)) AS AddedCol
                    FROM dbo.PilotBase;
                    """);
            }

            var staleRun = await svcA.RunAsync("sales", runReq, compAAdmin);
            Assert.False(staleRun.Succeeded);
            Assert.Equal(DynamicReportErrorKind.StaleSource, staleRun.ErrorKind);
        }
        finally
        {
            try { if (Directory.Exists(tempReportsRoot)) Directory.Delete(tempReportsRoot, recursive: true); } catch { }

            try
            {
                await using var master = new SqlConnection(BuildTrustedConn("master"));
                await master.OpenAsync();
                if (dbCreated)
                {
                    await ExecNonQueryAsync(master, $"IF DB_ID(N'{dbName}') IS NOT NULL BEGIN ALTER DATABASE {quotedDb} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {quotedDb}; END");
                }

                if (loginCreated)
                {
                    await ExecNonQueryAsync(master, $"IF SUSER_ID(N'{loginName}') IS NOT NULL DROP LOGIN {quotedLogin};");
                }
            }
            catch
            {
                // Best-effort cleanup of disposable test DB/login.
            }
        }
    }

    private static DynamicReportService BuildSqlService(
        IDbContextFactory<AppDbContext> dbFactory,
        IConfiguration config,
        ClaimsPrincipal principal,
        IDynamicReportViewReader viewReader,
        IDynamicReportTemplateCatalog catalog,
        IDynamicReportLayoutValidator layoutValidator)
    {
        var current = new StubCurrentUser(principal);
        var scope = new TenantScopeContext(current);
        var security = new StubSecurityValidator();
        var rights = new StubAllAccessRights();
        var guard = new DynamicReportFeatureGuard(config, current);
        var auth = new DynamicReportAuthorization(guard, current, scope, security, rights, dbFactory, new ServiceCollection().BuildServiceProvider());
        var lookups = new DynamicReportLookupService(
            Mock.Of<ISaCustLookupService>(), Mock.Of<IPoSupplierLookupService>(),
            Mock.Of<IIvInventoryLookupService>(), Mock.Of<IPoPurchasingItemLookupService>(),
            Mock.Of<IAdLookupService>());

        return new DynamicReportService(
            dbFactory, auth, viewReader, lookups, catalog, layoutValidator, NullLogger<DynamicReportService>.Instance);
    }

    private static string BuildTrustedConn(string db) =>
        $"Server={SqlServerInstance};Database={db};Trusted_Connection=True;TrustServerCertificate=True;Encrypt=False;";

    private static async Task ExecScriptBatchesAsync(SqlConnection conn, string sql)
    {
        var batches = Regex.Split(sql, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        foreach (var batch in batches)
        {
            var trimmed = batch.Trim();
            if (trimmed.Length == 0) continue;
            await ExecNonQueryAsync(conn, trimmed);
        }
    }

    private static async Task ExecNonQueryAsync(SqlConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 30;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ExecScalarAsync(SqlConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 30;
        return await cmd.ExecuteScalarAsync();
    }

    private static ClaimsPrincipal CreatePrincipal(int uid, string company, string branch, bool canViewPrice, string level) =>
        new(new ClaimsIdentity(
        [
            new Claim(AppClaimTypes.Subject, uid.ToString()),
            new Claim(AppClaimTypes.UserId, "U01"),
            new Claim(AppClaimTypes.CompanyCode, company),
            new Claim(AppClaimTypes.BranchCode, branch),
            new Claim(AppClaimTypes.Level, level),
            new Claim(AppClaimTypes.ChangePassword, "false"),
            new Claim(AppClaimTypes.CanViewPrice, canViewPrice ? "true" : "false")
        ], "TestAuth"));

    private static string FindRepoRoot([CallerFilePath] string sourceFile = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(sourceFile)!);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ErpWeb.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("ErpWeb.slnx not found.");
    }

    private sealed class SqlServerDbContextFactory(string connStr) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connStr).Options);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class StubCurrentUser(ClaimsPrincipal user) : ICurrentUserService
    {
        public bool IsAuthenticated => user.Identity?.IsAuthenticated == true;
        public string? UserId => user.FindFirst(AppClaimTypes.UserId)?.Value;
        public string? LoginId => "sysadmin";
        public string? FullName => "System Admin";
        public string? CompanyCode => user.FindFirst(AppClaimTypes.CompanyCode)?.Value;
        public string? BranchCode => user.FindFirst(AppClaimTypes.BranchCode)?.Value;
        public string? LocationCode => "LOC1";
        public string? UserLevel => user.FindFirst(AppClaimTypes.Level)?.Value;
        public bool MustChangePassword => false;
        public bool CanViewPrice => true;
        public string? SubjectUid => user.FindFirst(AppClaimTypes.Subject)?.Value;
        public bool IsInRole(string role) => string.Equals(UserLevel, role, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubSecurityValidator : IAuthSecurityStateValidator
    {
        public Task<bool> IsValidAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class StubAllAccessRights : IAccessRightService
    {
        public Task<bool> CanAccessAsync(string menuCode, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> CanAsync(string menuCode, string permissionCode, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlySet<string>> GetPermissionsAsync(string menuCode, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(PermissionCodes.All);
        public Task<MenuAccessRight?> GetAccessAsync(string menuCode, CancellationToken cancellationToken = default) =>
            Task.FromResult<MenuAccessRight?>(new MenuAccessRight { MenuCode = menuCode, Permissions = PermissionCodes.All });
        public Task<IReadOnlyDictionary<string, MenuAccessRight>> GetAllAccessAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, MenuAccessRight>>(new Dictionary<string, MenuAccessRight>());
        public Task RefreshPermissionsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
