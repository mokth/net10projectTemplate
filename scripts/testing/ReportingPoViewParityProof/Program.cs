using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Reporting;
using ErpWeb.Core.Reporting.Providers;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Repositories.Purchase;
using ErpWeb.Report.Reporting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

// Phase 0 proof only. No configured/customer DB, arbitrary connection string,
// or production deployment input is accepted. Optional local sa authentication
// is supplied only via the proof process environment. The ONLY writable
// database is a newly created, runner-owned random scratch database.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
if (args.Length != 3 || args[0] is not ("--offline" or "--disposable-sql") ||
    (args[0] == "--disposable-sql" && Environment.GetEnvironmentVariable("ERPWEB_PO_REPORT_PROOF_ACK") != "CREATE_DROP_DISPOSABLE_ONLY"))
    throw new ArgumentException("Expected --offline or --disposable-sql, repo root and evidence directory. SQL mode requires explicit scratch-only acknowledgement.");
var useSa = args[0] == "--disposable-sql" && Environment.GetEnvironmentVariable("ERPWEB_PO_REPORT_PROOF_SQL_AUTH") == "SA";
var saPassword = useSa ? Environment.GetEnvironmentVariable("ERPWEB_PO_REPORT_PROOF_SQL_PASSWORD") : null;
if (useSa && string.IsNullOrEmpty(saPassword)) throw new ArgumentException("Explicit local SQL authentication requires a process-only password.");
var root = Path.GetFullPath(args[1]);
var output = Path.GetFullPath(args[2]);
if (!File.Exists(Path.Combine(root, "ErpWeb.slnx"))) throw new InvalidOperationException("Invalid repository root.");
var evidenceRoot = Path.GetFullPath(Path.Combine(root, "artifacts", "reporting-phase0-current"));
if (!output.StartsWith(evidenceRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Evidence must stay in the dedicated repository artifacts directory.");
Directory.CreateDirectory(output);
var released = ReadReleasedPoView(root);
var candidate = BuildCandidate(released);
var upgrade = ReadUpgradeScript(root, released, candidate);
var scratch = "RptPoPhase0_" + Guid.NewGuid().ToString("N");
var scratchConnection = Connection(scratch);
var factory = new ProofFactory(scratchConnection);
var tableDdl = GetFixtureDdl(factory);
File.WriteAllText(Path.Combine(output, "released-po-view.sql"), released);
File.WriteAllText(Path.Combine(output, "candidate-po-view-scratch-only.sql"), candidate);
File.WriteAllText(Path.Combine(output, "fixture-schema.sql"), string.Join("\nGO\n", tableDdl));
var cases = BuildCases();
Require(cases.Count == 4 && cases[0].Expected == new Totals(100m, 6m, 106m), "Expected inclusive fixture");
LayoutStoreProof.CheckEnvelope();
Console.WriteLine("PASS: actual current EF mapped fixture DDL and released PO view extracted; candidate replaces exactly two aggregate expressions.");
Console.WriteLine("PASS: guarded view-only upgrade draft hashes match the exact released and candidate definitions.");
foreach (var item in cases)
    Console.WriteLine($"OFFLINE expected service calculation: {item.Name}: {item.Expected}");
if (args[0] == "--offline")
{
    Console.WriteLine("OFFLINE ONLY: no SQL connection or parity/real PDF acceptance performed.");
    return;
}

await using var master = new SqlConnection(Connection("master"));
await master.OpenAsync();
await using (var identity = master.CreateCommand())
{
    identity.CommandText = "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('MachineName')), CONVERT(nvarchar(128), SERVERPROPERTY('InstanceName')), CONVERT(int, SERVERPROPERTY('EngineEdition')), DB_NAME();";
    await using var reader = await identity.ExecuteReaderAsync();
    Require(await reader.ReadAsync() && reader.GetString(0).Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) &&
        reader.GetString(1).Equals("SQLEXPRESS", StringComparison.OrdinalIgnoreCase) && reader.GetInt32(2) == 4 &&
        reader.GetString(3) == "master", "Verified local SQL Express master");
}
Require(Regex.IsMatch(scratch, "^RptPoPhase0_[0-9a-f]{32}$"), "Scratch database name");
var created = false;
try
{
    await Execute(master, $"CREATE DATABASE [{scratch}];");
    created = true;
    Console.WriteLine("Created runner-owned disposable database: " + scratch);
    await using var dbConnection = new SqlConnection(scratchConnection);
    await dbConnection.OpenAsync();
    await using (var verify = dbConnection.CreateCommand())
    {
        verify.CommandText = "SELECT DB_NAME();";
        Require((string?)await verify.ExecuteScalarAsync() == scratch, "Exact scratch DB connection");
    }
    foreach (var ddl in tableDdl) await Execute(dbConnection, ddl);
    if (Environment.GetEnvironmentVariable("ERPWEB_REPORT_LAYOUT_STORE_PROOF") == "RUN_SCRATCH_ONLY")
    {
        // Independent version-store run; the owner already accepted the PO/view/PDF
        // proof. No need to rerender or repeat the monetary tests.
        await LayoutSchemaProof.RunAsync(dbConnection, root, output);
        await LayoutStoreProof.RunAsync(dbConnection, factory, output);
        return;
    }
    await Seed(factory, cases);
    var before = await FactsHash(factory);
    // Deliberate harmless drift in the disposable database only: the upgrade
    // must refuse unknown/custom definitions, even if the SQL is equivalent.
    var drift = released.Replace("AS\nSELECT", "AS\n-- proof-only custom view comment\nSELECT", StringComparison.Ordinal)
        .Replace("AS\r\nSELECT", "AS\r\n-- proof-only custom view comment\r\nSELECT", StringComparison.Ordinal);
    Require(drift != released, "Drift case must differ from the released definition");
    await Execute(dbConnection, drift);
    var driftState = await ViewState(dbConnection);
    try
    {
        await Execute(dbConnection, BindUpgrade(upgrade, scratch, apply: true));
        throw new InvalidOperationException("Upgrade unexpectedly accepted the drifted definition");
    }
    catch (SqlException ex) when (ex.Number == 51516) { }
    Require(await ViewState(dbConnection) == driftState, "Drift rejection preserves the existing view");
    Console.WriteLine("PASS: guarded upgrade rejects a customized/drifted view without alteration.");
    await Execute(dbConnection, released);
    var baseline = await CheckPhase("released", factory, cases, root, output, expectInclusiveMismatch: true);
    Require(await FactsHash(factory) == before, "Released reads/render did not mutate PO rows");
    // Exercise the actual prepared deployment script, not just the candidate
    // SQL text. The only target is the verified disposable database.
    var releasedState = await ViewState(dbConnection);
    File.WriteAllText(Path.Combine(output, "server-released-definition.sql"), releasedState.RawDefinition);
    Require(releasedState.Definition == NormalizeView(released), "Exact released view before review");
    await Execute(dbConnection, BindUpgrade(upgrade, scratch, apply: false));
    Require(await ViewState(dbConnection) == releasedState, "Review-only upgrade does not alter view");
    await Execute(dbConnection, BindUpgrade(upgrade, scratch, apply: true));
    var correctedState = await ViewState(dbConnection);
    File.WriteAllText(Path.Combine(output, "server-corrected-definition.sql"), correctedState.RawDefinition);
    Require(correctedState.Id == releasedState.Id && correctedState.Definition == NormalizeView(candidate),
        "Actual upgrade preserves object ID and installs the exact candidate");
    await Execute(dbConnection, BindUpgrade(upgrade, scratch, apply: true));
    Require(await ViewState(dbConnection) == correctedState, "Idempotent upgrade preserves corrected view");
    Console.WriteLine("PASS: actual upgrade script review-only, apply, exact object identity and idempotent rerun.");
    var corrected = await CheckPhase("candidate", factory, cases, root, output, expectInclusiveMismatch: false);
    Require(await FactsHash(factory) == before, "Candidate view/read/render did not mutate PO rows");
    File.WriteAllText(Path.Combine(output, "parity.json"), JsonSerializer.Serialize(new {
        scope = "disposable current EF subset, actual PO service/repository/provider/view loader/renderer, synthetic read-only actor",
        baseline, corrected, unchangedPoRows = true,
        guardedUpgrade = new { driftRejected = true, reviewUnchanged = true, preservedViewObjectId = true, idempotent = true }
    }, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine("PASS: real SQL/provider comparison and scratch candidate parity; PDF text extraction still required by runner.");
    if (Environment.GetEnvironmentVariable("ERPWEB_REPORT_LAYOUT_SCHEMA_PROOF") == "RUN_SCRATCH_ONLY")
    {
        await LayoutSchemaProof.RunAsync(dbConnection, root, output);
        Require(await FactsHash(factory) == before, "Layout schema proof did not mutate relevant PO rows");
    }
}
finally
{
    // No drop if CREATE did not return success, nor force sessions off. On
    // abnormal interruption only this random scratch database may remain.
    if (created)
    {
        try
        {
            await Execute(master, $"DROP DATABASE [{scratch}];");
            Console.WriteLine("Dropped runner-owned disposable database: " + scratch);
        }
        catch
        {
            Console.Error.WriteLine("Scratch cleanup failed. Inspect ONLY runner-owned database " + scratch);
            throw;
        }
    }
}

string Connection(string database)
{
    Require(database == "master" || Regex.IsMatch(database, "^RptPoPhase0_[0-9a-f]{32}$"), "Allowed proof database");
    var builder = new SqlConnectionStringBuilder {
        DataSource = @".\SQLEXPRESS", InitialCatalog = database, IntegratedSecurity = !useSa,
        TrustServerCertificate = true, MultipleActiveResultSets = true, Pooling = false,
        PersistSecurityInfo = false, ConnectTimeout = 5, ApplicationName = "Wincom Reporting PO Phase0 disposable proof"
    };
    if (useSa) { builder.UserID = "sa"; builder.Password = saPassword!; }
    return builder.ConnectionString;
}

static async Task Execute(SqlConnection connection, string sql)
{
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = 60;
    await cmd.ExecuteNonQueryAsync();
}

static string NormalizeView(string input)
{
    var text = input.Replace("\r", "", StringComparison.Ordinal).Trim(' ', '\t', '\n');
    var end = text.IndexOf('\n');
    if (end < 0) return text;
    // SQL Server can persist CREATE or ALTER instead of CREATE OR ALTER.
    // Canonicalize only the exact first-line DDL verb/known view name. The
    // rest of the definition, including comments/whitespace, remains exact.
    var header = text[..end].Replace(" ", "", StringComparison.Ordinal).Replace("\t", "", StringComparison.Ordinal);
    if (header is "CREATEVIEWdbo.vw_Rpt_Procurement_PurchaseOrder" or
        "ALTERVIEWdbo.vw_Rpt_Procurement_PurchaseOrder" or "CREATEORALTERVIEWdbo.vw_Rpt_Procurement_PurchaseOrder")
        return "CREATE OR ALTER VIEW dbo.vw_Rpt_Procurement_PurchaseOrder" + text[end..];
    return text;
}

static string DefinitionHash(string input) => Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(NormalizeView(input))));

static string ReadUpgradeScript(string repo, string released, string candidate)
{
    var upgrade = File.ReadAllText(Path.Combine(repo, "scripts", "upgrade-reporting-po-inclusive-tax.sql"));
    Require(upgrade.Contains("DECLARE @ReleasedHash binary(32) = 0x" + DefinitionHash(released) + ";", StringComparison.Ordinal) &&
        upgrade.Contains("DECLARE @CorrectedHash binary(32) = 0x" + DefinitionHash(candidate) + ";", StringComparison.Ordinal),
        "Guarded upgrade hashes match exact proof definitions");
    return upgrade;
}

static string BindUpgrade(string script, string scratch, bool apply)
{
    Require(Regex.IsMatch(scratch, "^RptPoPhase0_[0-9a-f]{32}$"), "Upgrade only uses exact runner-owned scratch name");
    const string dbMarker = "DECLARE @ExpectedDatabase sysname = NULL;";
    const string applyMarker = "DECLARE @Apply bit = 0;";
    Require(script.Split(dbMarker, StringSplitOptions.None).Length == 2 && script.Split(applyMarker, StringSplitOptions.None).Length == 2,
        "Exactly one explicit database marker and apply marker");
    return script.Replace(dbMarker, "DECLARE @ExpectedDatabase sysname = N'" + scratch + "';", StringComparison.Ordinal)
        .Replace(applyMarker, "DECLARE @Apply bit = " + (apply ? '1' : '0') + ";", StringComparison.Ordinal);
}

static async Task<(int Id, string Definition, string RawDefinition)> ViewState(SqlConnection connection)
{
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = "SELECT object_id, definition FROM sys.sql_modules WHERE object_id=OBJECT_ID(N'dbo.vw_Rpt_Procurement_PurchaseOrder',N'V');";
    await using var reader = await cmd.ExecuteReaderAsync();
    Require(await reader.ReadAsync(), "Expected PO view metadata");
    var raw = reader.GetString(1);
    return (reader.GetInt32(0), NormalizeView(raw), raw);
}

static string ReadReleasedPoView(string repo)
{
    var file = File.ReadAllText(Path.Combine(repo, "scripts", "init-reporting-views.sql"));
    var batches = Regex.Split(file, @"(?m)^\s*GO\s*\r?$");
    var view = batches.Single(b => Regex.IsMatch(b, @"(?m)^CREATE OR ALTER VIEW dbo\.vw_Rpt_Procurement_PurchaseOrder\s*$"));
    var offset = view.IndexOf("CREATE OR ALTER VIEW dbo.vw_Rpt_Procurement_PurchaseOrder", StringComparison.Ordinal);
    Require(offset >= 0, "Exact current PO view");
    return view[offset..].Trim();
}

static string BuildCandidate(string released)
{
    const string oldGross = "SUM(ISNULL(x.NetAmount, 0) - CASE WHEN ISNULL(x.IsInclusive, 0) = 1 THEN ISNULL(x.TaxAmount, 0) ELSE 0 END) AS Gross";
    const string oldTotal = "SUM(ISNULL(x.NetAmount, 0) + CASE WHEN ISNULL(x.IsInclusive, 0) = 1 THEN 0 ELSE ISNULL(x.TaxAmount, 0) END) AS Total";
    Require(Count(released, oldGross) == 1 && Count(released, oldTotal) == 1, "Exact old formula; stop on drift");
    // NetAmount/TaxAmount are persisted decimal(18,2). Sum the per-line
    // net+tax expression to avoid the scale reduction of decimal(38,2)
    // aggregate addition in SQL Server; business calc remains authoritative.
    return released.Replace(oldGross, "SUM(ISNULL(x.NetAmount, 0)) AS Gross", StringComparison.Ordinal)
        .Replace(oldTotal, "SUM(ISNULL(x.NetAmount, 0) + ISNULL(x.TaxAmount, 0)) AS Total", StringComparison.Ordinal);
    static int Count(string text, string part) => (text.Length - text.Replace(part, "", StringComparison.Ordinal).Length) / part.Length;
}

static string[] GetFixtureDdl(ProofFactory factory)
{
    using var db = factory.CreateDbContext();
    // Use the actual current EF SQL Server mappings. Select only the exact
    // fixture tables read by the PO service/provider, not the complete ERP
    // schema, and fail if a released mapping or dependency changes.
    var script = db.Database.GenerateCreateScript();
    var batches = Regex.Split(script, @"(?m)^\s*GO\s*\r?$");
    string[] tables = ["Company", "IvStockMaster", "POOrder", "PODetail", "AdPoExtensionFieldValue"];
    return tables.Select(table => {
        var pattern = @"^\s*CREATE TABLE (?:\[dbo\]\.)?\[" + Regex.Escape(table) + @"\]\s*\(";
        var batch = batches.Single(b => Regex.IsMatch(b, pattern, RegexOptions.IgnoreCase));
        Require(Regex.Matches(batch, @"\bCREATE TABLE\b", RegexOptions.IgnoreCase).Count == 1, "Exactly one mapped table for " + table);
        return batch.Trim();
    }).ToArray();
}

static List<FixtureCase> BuildCases()
{
    return [
        new("inclusive-rev1", "PRFA", "HQ", 1, [new(106m, 6m, true, 1m, 0m)]),
        new("mixed-partial-rev2", "PRFA", "HQ", 2, [new(53m, 6m, true, 2m, 1m), new(75.55m, 6m, false, 1m, 0m), new(12.34m, 0m, false, 1m, 0m)]),
        new("other-branch", "PRFA", "SAT", 2, [new(200.23m, 6m, false, 5m, 0m)]),
        new("other-company", "PRFB", "HQ", 2, [new(83.21m, 6m, false, 3m, 0m)])
    ];
}

static async Task Seed(ProofFactory factory, List<FixtureCase> cases)
{
    await using var db = factory.CreateDbContext();
    db.Companies.AddRange(new Company { CompanyCode = "PRFA", CompanyName = "Synthetic Company A" },
        new Company { CompanyCode = "PRFB", CompanyName = "Synthetic Company B" });
    foreach (var item in cases)
    {
        var order = new PoOrder {
            CompanyCode = item.Company, BranchCode = item.Branch, PoNo = FixtureCase.PoNo, PoRelNo = item.Revision,
            PoDate = new DateTime(2026, 12, 26), Status = item.Lines.Any(l => l.Received > 0) ? "RECEIVED" : "NEW",
            VendCode = "DEMO", VendName = "Synthetic Supplier", CurCode = "MYR", CreatedBy = "proofuser",
            CreatedDate = new DateTime(2026, 12, 26), LocationCode = "MAIN"
        };
        for (var n = 0; n < item.Lines.Length; n++)
        {
            var line = item.Lines[n];
            var (net, tax) = PoOrderCalc.ComputeTax(line.Amount, line.TaxRate, line.Inclusive, 2);
            order.Details.Add(new PoOrderDetail {
                CompanyCode = order.CompanyCode, BranchCode = order.BranchCode, PoNo = order.PoNo,
                PoRelNo = order.PoRelNo, Line = (short)(n + 1), ICode = $"ITEM{n + 1}",
                IDesc = $"Synthetic item {n + 1}", PoDesc = $"Synthetic item {n + 1}", PurchaseUom = "PCS", StdUom = "PCS",
                PoPurQty = line.Qty, PoQty = line.Qty, PackSz = 1m, PoUnitPrice = decimal.Round(line.Amount / line.Qty, 4),
                Amount = line.Amount, NetAmount = net, TaxAmount = tax, IsInclusive = line.Inclusive,
                RecvQty = line.Received, BalanceQty = line.Qty - line.Received
            });
        }
        db.PoOrders.Add(order);
    }
    await db.SaveChangesAsync();
}

static PoOrderService Service(ProofFactory factory, string company, string branch)
{
    var user = new Mock<ICurrentUserService>();
    user.SetupGet(x => x.IsAuthenticated).Returns(true);
    user.SetupGet(x => x.SubjectUid).Returns("1");
    user.SetupGet(x => x.UserId).Returns("proofuser");
    user.SetupGet(x => x.CompanyCode).Returns(company);
    user.SetupGet(x => x.BranchCode).Returns(branch);
    user.SetupGet(x => x.LocationCode).Returns("MAIN");
    var tenant = new InventoryTenantContext(new TenantScopeContext(user.Object));
    var access = new Mock<IAccessRightService>();
    access.Setup(x => x.CanAsync(MenuCodes.PurchaseOrder, "ACCESS", It.IsAny<CancellationToken>())).ReturnsAsync(true);
    // Non-ACCESS permissions default false. No posting/edit path is exercised.
    return new PoOrderService(KnownEmptyExtensionValidationDispatcher.Instance, factory, tenant, access.Object,
        Mock.Of<IDocumentNumberingService>(MockBehavior.Strict), Mock.Of<ICurrentDateService>(MockBehavior.Strict),
        new PoOrderRepository(), Options.Create(new PoOrderOptions { SelfViewEdit = true }),
        Mock.Of<IPoOrderAttachmentService>(MockBehavior.Strict), NullLogger<PoOrderService>.Instance,
        DisabledProcurementApprovalGuard.Instance);
}

static async Task<List<ParityResult>> CheckPhase(string stage, ProofFactory factory, List<FixtureCase> cases, string repo, string output,
    bool expectInclusiveMismatch)
{
    Require(ReportRegistry.TryResolve(ReportModules.Procurement, ReportDocTypes.PurchaseOrder, out var descriptor), "Current PO descriptor");
    var viewLoader = new SqlViewReportDataLoader(factory);
    var templatePath = Path.Combine(repo, "ErpWeb", "Reports", "Procurement", "PurchaseOrder", "PurchaseOrder.repx");
    var template = new ResolvedReportTemplate(ReportModules.Procurement, ReportDocTypes.PurchaseOrder, "PurchaseOrder", false, null, templatePath);
    var render = new DevExpressReportRenderService();
    var evidence = new List<ParityResult>();
    foreach (var fixture in cases)
    {
        var service = Service(factory, fixture.Company, fixture.Branch);
        var provider = new PoOrderReportDataProvider(service, factory);
        var actor = new ReportAuthorizedActor(1, "proofuser", fixture.Company, fixture.Branch);
        var request = new ReportDataRequest { Actor = actor, Descriptor = descriptor,
            Key = new ReportDocumentKey(FixtureCase.PoNo, fixture.Revision) };
        var doc = await service.GetAsync(FixtureCase.PoNo, fixture.Revision);
        Require(doc.Succeeded && doc.Document is not null, "Actual PO read: " + doc.ErrorMessage);
        var mapped = new Totals(doc.Document!.Gross, doc.Document.Taxes, doc.Document.Total);
        Require(mapped == fixture.Expected, "Actual PO service equals existing calculation: " + fixture.Name);
        var authority = await provider.LoadAsync(request);
        var live = await viewLoader.TryLoadFromViewAsync(request);
        Require(authority.Succeeded && authority.DataSet is not null && live is { Succeeded: true, DataSet: not null },
            "Actual service-backed provider and SQL view load: " + fixture.Name);
        using var dto = authority.DataSet!;
        using var sql = live!.DataSet!;
        var dtoRows = dto.Tables["Lines"]!;
        var sqlRows = sql.Tables["Lines"]!;
        Require(dtoRows.Rows.Count == fixture.Lines.Length && sqlRows.Rows.Count == dtoRows.Rows.Count,
            "Exact line count/revision and tenant scope: " + fixture.Name);
        var observed = ReadTotals(sqlRows.Rows[0]);
        var includeMismatch = expectInclusiveMismatch && fixture.Lines.Any(l => l.Inclusive && l.TaxRate != 0);
        Require(ReadTotals(dtoRows.Rows[0]) == mapped && (includeMismatch ? observed != mapped : observed == mapped),
            "Expected released mismatch or candidate parity: " + fixture.Name);
        for (var i = 0; i < dtoRows.Rows.Count; i++)
        {
            var a = dtoRows.Rows[i]; var b = sqlRows.Rows[i];
            Require((string)b["CompanyCode"] == fixture.Company && (string)b["BranchCode"] == fixture.Branch &&
                (string)b["DocumentNo"] == FixtureCase.PoNo && Convert.ToInt16(b["Revision"]) == fixture.Revision,
                "SQL scope/identity");
            foreach (var field in new[] { "Header_PoNo", "Header_PoRelNo", "Header_PoDate", "Header_Status", "Header_CompanyName",
                "Header_VendName", "Header_CurCode", "Line", "ICode", "PoDesc", "PurchaseUom", "PoPurQty", "PoQty",
                "PoUnitPrice", "Amount", "NetAmount", "TaxAmount" })
                Require(Equals(a[field], b[field]), $"Exact common field {field}: {fixture.Name}");
            Require(ReadTotals(a) == mapped && ReadTotals(b) == observed, "Repeated line header totals");
        }
        if (fixture.Name == "inclusive-rev1" && expectInclusiveMismatch)
            Require(observed == new Totals(94m, 6m, 100m), "Exact released inclusive defect");
        // Current trusted original renderer, not a user-provided layout.
        var providerPdf = await render.RenderPdfAsync(template, dto, "Lines");
        var sqlPdf = await render.RenderPdfAsync(template, sql, "Lines");
        Require(providerPdf.PageCount == 1 && sqlPdf.PageCount == 1, "Synthetic one-page PDF");
        var providerFile = stage + "-" + fixture.Name + "-provider.pdf";
        var viewFile = stage + "-" + fixture.Name + "-view.pdf";
        await File.WriteAllBytesAsync(Path.Combine(output, providerFile), providerPdf.PdfBytes);
        await File.WriteAllBytesAsync(Path.Combine(output, viewFile), sqlPdf.PdfBytes);
        evidence.Add(new(stage, fixture.Name, mapped, observed, providerFile, viewFile, fixture.Revision, dtoRows.Rows.Count));
        Console.WriteLine($"PASS {stage}/{fixture.Name}: provider {mapped}; SQL view {observed}; {dtoRows.Rows.Count} line(s).");
    }
    return evidence;
}

static Totals ReadTotals(DataRow row) => new(Convert.ToDecimal(row["Header_Gross"]), Convert.ToDecimal(row["Header_Taxes"]), Convert.ToDecimal(row["Header_Total"]));

static async Task<string> FactsHash(ProofFactory factory)
{
    await using var db = factory.CreateDbContext();
    var headers = await db.PoOrders.AsNoTracking().OrderBy(x => x.CompanyCode).ThenBy(x => x.BranchCode).ThenBy(x => x.PoNo).ThenBy(x => x.PoRelNo)
        .Select(x => new { x.CompanyCode, x.BranchCode, x.PoNo, x.PoRelNo, x.Status, x.RowVersion }).ToListAsync();
    var details = await db.PoOrderDetails.AsNoTracking().OrderBy(x => x.CompanyCode).ThenBy(x => x.BranchCode).ThenBy(x => x.PoNo).ThenBy(x => x.PoRelNo).ThenBy(x => x.Line)
        .Select(x => new { x.CompanyCode, x.BranchCode, x.PoNo, x.PoRelNo, x.Line, x.PoPurQty, x.PoQty, x.RecvQty, x.ReturnQty, x.BalanceQty, x.InvoicedQty,
            x.PoUnitPrice, x.Amount, x.NetAmount, x.TaxAmount, x.IsInclusive }).ToListAsync();
    return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { headers, details })));
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("Proof assertion failed: " + message);
}

sealed class ProofFactory(string connectionString) : IDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString).Options);
}
sealed record InputLine(decimal Amount, decimal TaxRate, bool Inclusive, decimal Qty, decimal Received);
sealed record Totals(decimal Gross, decimal Taxes, decimal Total);
sealed record FixtureCase(string Name, string Company, string Branch, short Revision, InputLine[] Lines)
{
    internal const string PoNo = "PO-PHASE0-DEMO";
    internal Totals Expected
    {
        get
        {
            var value = PoOrderCalc.SumTotals(Lines.Select(l => PoOrderCalc.ComputeTax(l.Amount, l.TaxRate, l.Inclusive, 2)));
            return new(value.Gross, value.Taxes, value.Total);
        }
    }
}
sealed record ParityResult(string Stage, string Case, Totals Provider, Totals View, string ProviderFile, string ViewFile, short Revision, int Lines);
