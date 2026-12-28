using System.Text.Json;
using Microsoft.Data.SqlClient;

// Phase 1 schema candidate only; caller owns the fresh disposable database.
internal static class LayoutSchemaProof
{
    public static async Task RunAsync(SqlConnection connection, string repo, string output)
    {
        var scratch = connection.Database;
        if (!System.Text.RegularExpressions.Regex.IsMatch(scratch, "^RptPoPhase0_[0-9a-f]{32}$"))
            throw new InvalidOperationException("Layout proof requires the PO runner's scratch database.");
        var script = File.ReadAllText(Path.Combine(repo, "scripts", "create-report-layouts.sql"));
        await Execute("DECLARE @db nvarchar(128)=DB_NAME(); EXEC sys.sp_set_session_context @key=N'RptLayoutSchemaDatabase',@value=@db;");
        await Execute(script);
        await Execute(script);
        var checks = new List<string> { "install", "idempotent install" };
        const string family = "00000000-0000-0000-0000-000000000101";
        const string branchFamily = "00000000-0000-0000-0000-000000000102";
        const string foreignFamily = "00000000-0000-0000-0000-000000000103";
        const string version = "00000000-0000-0000-0000-000000000201";
        const string restored = "00000000-0000-0000-0000-000000000202";
        const string invalid = "00000000-0000-0000-0000-000000000203";
        const string hash = "0x1111111111111111111111111111111111111111111111111111111111111111";
        const string copyOp = "00000000-0000-0000-0000-000000000301";
        const string publishOp = "00000000-0000-0000-0000-000000000302";
        const string retireOp = "00000000-0000-0000-0000-000000000303";
        const string restoreOp = "00000000-0000-0000-0000-000000000304";
        const string json = "{\"profile\":1}";

        string Family(string id, string scope, string name) => $"INSERT dbo.AdReportLayout(CompanyCode,LayoutId,ScopeKey,Kind,Module,TargetKey,Name,CreatedByUid) VALUES(N'CP1','{id}',N'{scope}','T',N'Procurement',N'PurchaseOrder',N'{name}',1);";
        string Advance(string id) => $"UPDATE dbo.AdReportLayout SET NextVersion=NextVersion+1 WHERE CompanyCode=N'CP1' AND LayoutId='{id}';";
        string Draft(string id, string familyId, int number, string? parent = null) => $"""
            INSERT dbo.AdReportLayoutVersion(CompanyCode,VersionId,LayoutId,VersionNo,State,ParentVersionId,SourceKind,SourceKey,SourceHash,ContractHash,FormatVersion,LayoutJson,LayoutHash,OwnerUid,CreatedUtc,ModifiedByUid,ModifiedUtc)
            VALUES(N'CP1','{id}','{familyId}',{number},'D',{(parent is null ? "NULL" : $"'{parent}'")},'{(parent is null ? "Standard" : "User")}',N'PO fixture',{hash},{hash},1,N'{json}',{hash},1,CONVERT(datetime2(3),'2026-12-26T00:00:00'),1,CONVERT(datetime2(3),'2026-12-26T00:00:00'));
            """;
        string Event(string id, string operation, string action) => $"""
            INSERT dbo.AdReportLayoutEvent(CompanyCode,ActorUid,OriginBranch,ScopeKey,OperationId,RequestHash,VersionId,Action,AfterHash,VersionRowVersion,CorrelationId)
            SELECT v.CompanyCode,1,N'HQ',f.ScopeKey,'{operation}',{hash},v.VersionId,'{action}',v.LayoutHash,v.RowVersion,NEWID()
            FROM dbo.AdReportLayoutVersion v JOIN dbo.AdReportLayout f ON f.CompanyCode=v.CompanyCode AND f.LayoutId=v.LayoutId
            WHERE v.CompanyCode=N'CP1' AND v.VersionId='{id}';
            """;

        await Execute(Family(family,"B:HQ","Proof layout"));
        await Reject(Family(branchFamily,"B:HQ","proof layout"), "case-insensitive duplicate name", 2601, 2627);
        await Execute(Family(branchFamily,"B:HQ","Branch restore"));
        await Execute(Family(foreignFamily,"B:OTHER","Foreign branch"));
        await Execute(Advance(family));
        await Execute(Draft(version,family,1));
        await Execute(Event(version,copyOp,"COPY"));
        await Reject($"UPDATE dbo.AdReportLayout SET Name=N'Renamed' WHERE LayoutId='{family}';", "family rename", 51612);
        await Reject($"UPDATE dbo.AdReportLayout SET NextVersion=NextVersion+2 WHERE LayoutId='{family}';", "counter jump", 51612);
        await Reject($"DELETE dbo.AdReportLayoutVersion WHERE VersionId='{version}';", "version delete", 51620, 547);
        await Reject($"UPDATE dbo.AdReportLayoutEvent SET ActorUid=2 WHERE OperationId='{copyOp}';", "audit update", 51630);
        await Reject($"DELETE dbo.AdReportLayoutEvent WHERE OperationId='{copyOp}';", "audit delete", 51630);
        await Reject(Event(version,copyOp,"COPY"), "duplicate operation", 2601, 2627);

        await Execute($"UPDATE dbo.AdReportLayoutVersion SET State='P',PublishedByUid=1,PublishedUtc=SYSUTCDATETIME() WHERE VersionId='{version}';");
        await Execute(Event(version,publishOp,"PUBLISH"));
        await Reject($"UPDATE dbo.AdReportLayoutVersion SET LayoutJson=N'{{}}' WHERE VersionId='{version}';", "published overwrite", 51623);
        await Reject($"UPDATE dbo.AdReportLayoutVersion SET State='D',PublishedByUid=NULL,PublishedUtc=NULL WHERE VersionId='{version}';", "published resurrection", 51623);
        await Reject($"UPDATE dbo.AdReportLayoutVersion SET State='R',RetiredByUid=1,RetiredUtc=SYSUTCDATETIME(),LayoutJson=N'{{}}' WHERE VersionId='{version}';", "retirement content change", 51624);
        await Execute($"UPDATE dbo.AdReportLayoutVersion SET State='R',RetiredByUid=1,RetiredUtc=SYSUTCDATETIME() WHERE VersionId='{version}';");
        await Execute(Event(version,retireOp,"RETIRE"));
        await Reject($"UPDATE dbo.AdReportLayoutVersion SET ModifiedByUid=2 WHERE VersionId='{version}';", "retired mutation", 51623);

        await Execute(Advance(foreignFamily));
        await Reject(Draft(invalid,foreignFamily,1,version), "foreign branch parent", 51622);
        await Execute(Advance(branchFamily));
        await Execute(Draft(restored,branchFamily,1,version));
        await Execute(Event(restored,restoreOp,"RESTORE"));
        // The actual store must wrap state/CAS and append-only event together.
        // Emulate an audit insert failure within a short explicit SQL transaction.
        var prior = (byte[]) (await Scalar($"SELECT RowVersion FROM dbo.AdReportLayoutVersion WHERE VersionId='{restored}'") ?? throw new InvalidOperationException());
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync())
        {
            try
            {
                await Execute($"UPDATE dbo.AdReportLayoutVersion SET ChangeNote=N'Uncommitted' WHERE VersionId='{restored}';", transaction);
                await Execute(Event(restored,restoreOp,"SAVE"), transaction);
                throw new InvalidOperationException("Duplicate audit command accepted.");
            }
            catch (SqlException ex) when (ex.Errors.Cast<SqlError>().Any(e => e.Number is 2601 or 2627))
            {
                if (transaction.Connection is not null) await transaction.RollbackAsync();
            }
        }
        var after = (byte[]) (await Scalar($"SELECT RowVersion FROM dbo.AdReportLayoutVersion WHERE VersionId='{restored}'") ?? throw new InvalidOperationException());
        if (!prior.SequenceEqual(after)) throw new InvalidOperationException("Failed audit did not roll back draft update.");
        checks.Add("audit failure atomic rollback");

        await Execute("DISABLE TRIGGER dbo.TR_AdReportLayoutEvent_AppendOnly ON dbo.AdReportLayoutEvent;");
        await Reject(script, "schema drift rejected", 51607);
        await Execute("ENABLE TRIGGER dbo.TR_AdReportLayoutEvent_AppendOnly ON dbo.AdReportLayoutEvent;");
        await Execute(script);
        checks.Add("restored metadata idempotent");
        File.WriteAllText(Path.Combine(output,"layout-schema.json"), JsonSerializer.Serialize(new { scope="scratch-only candidate, no production store or authorization", checks },new JsonSerializerOptions { WriteIndented=true }));
        Console.WriteLine($"PASS: {checks.Count} isolated layout schema checks.");

        async Task Execute(string sql, SqlTransaction? transaction = null)
        {
            await using var command = connection.CreateCommand();
            command.Transaction=transaction;
            command.CommandText=sql;
            command.CommandTimeout=60;
            await command.ExecuteNonQueryAsync();
        }
        async Task<object?> Scalar(string sql)
        {
            await using var command=connection.CreateCommand(); command.CommandText=sql;
            return await command.ExecuteScalarAsync();
        }
        async Task Reject(string sql,string check,params int[] allowed)
        {
            try { await Execute(sql); }
            catch(SqlException ex) when(ex.Errors.Cast<SqlError>().Any(e=>allowed.Contains(e.Number)))
            { checks.Add(check); return; }
            throw new InvalidOperationException("Expected SQL denial: "+check);
        }
    }
}
