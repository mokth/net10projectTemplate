using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.Model.Configurations;
using ErpWeb.Model.Configurations.Purchase;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Purchase;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Probe.Contracts;

return await ProofRun.MainAsync(args);

static class Guard
{
    public static void Name(string name)
    {
        if (!Regex.IsMatch(name, "\\AGate0_Extension_[0-9a-f]{32}\\z"))
            throw new InvalidOperationException("Refused: not an owned Gate 0 scratch database name.");
    }
    public static void Ownership(string name, int actualId, int expectedId, string actualOwner, string expectedOwner)
    {
        Name(name);
        if (actualId < 5 || actualId != expectedId || string.IsNullOrEmpty(expectedOwner) || actualOwner != expectedOwner)
            throw new InvalidOperationException("Refused: scratch database ownership/database ID mismatch.");
    }
    public static void LocalServer(string server)
    {
        var host=server.Split('\\')[0];
        if (host != "." && !host.Equals("localhost",StringComparison.OrdinalIgnoreCase)
            && !host.Equals(Environment.MachineName,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This runner accepts only the local Windows SQL Server instance.");
    }
}

sealed class ShapeContext(DbContextOptions<ShapeContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.ApplyConfiguration(new AdSmNumConfiguration());
        b.ApplyConfiguration(new AdSmNumDateConfiguration());
        b.ApplyConfiguration(new PoAttachFileConfiguration());
    }
}

sealed class ProofRun
{
    readonly string runId=Guid.NewGuid().ToString("N");
    readonly string scratch="Gate0_Extension_"+Guid.NewGuid().ToString("N");
    readonly List<object> checks=[];
    string master="", connection="", resultFile="", fileRoot="";
    string cleanup="NOT CREATED", status="NOT RUN";
    int databaseId;
    bool created, owned;
    string password="";
    readonly CancellationTokenSource deadline=new(TimeSpan.FromMinutes(3));
    CancellationToken Ct => deadline.Token;

    string Clean(string text) => string.IsNullOrEmpty(password) ? text : text.Replace(password,"[REDACTED]",StringComparison.Ordinal);
    static void Assert(bool value,string message) { if (!value) throw new InvalidOperationException(message); }
    public static async Task<int> MainAsync(string[] args)
    {
        if (args.Contains("--self-test")) { SelfTest(); return 0; }
        if (args.Length != 2 || args[0] != "--result")
        { Console.Error.WriteLine("Use the Run-Gate0-Local.cmd launcher, or --self-test (no SQL)."); return 2; }
        var run=new ProofRun {resultFile=Path.GetFullPath(args[1])};
        return await run.ExecuteAsync();
    }
    static void SelfTest()
    {
        var valid="Gate0_Extension_"+new string('a',32);
        Guard.Name(valid);
        foreach (var bad in new[]{"ERPWeb","master","Gate0_Extension_abc",valid+";DROP DATABASE ERPWeb",valid.ToUpperInvariant()})
        {
            bool refused=false; try {Guard.Name(bad);} catch(InvalidOperationException) {refused=true;}
            Assert(refused,"Name guard failed.");
        }
        Guard.Ownership(valid,5,5,"owner","owner");
        foreach (var c in new[]{(3,3,"owner","owner"),(5,6,"owner","owner"),(5,5,"foreign","owner"),(5,5,"","")})
        {
            bool refused=false; try {Guard.Ownership(valid,c.Item1,c.Item2,c.Item3,c.Item4);} catch(InvalidOperationException) {refused=true;}
            Assert(refused,"Ownership guard failed.");
        }
        Guard.LocalServer(@".\SQLEXPRESS");
        bool remoteRefused=false;try{Guard.LocalServer(@"unrelated-remote-host\SQLEXPRESS");}catch(InvalidOperationException){remoteRefused=true;}
        Assert(remoteRefused,"Local server guard failed.");
        using var shape=new ShapeContext(new DbContextOptionsBuilder<ShapeContext>().UseSqlServer("Server=unused;Database=unused;Integrated Security=True").Options);
        var ddl=shape.Database.GenerateCreateScript();
        Assert(ddl.Contains("[AdSmNum]") && ddl.Contains("[AdSmNumDate]") && ddl.Contains("[POAttachFile]"),"Expected mappings absent.");
        Assert(!ddl.Contains("CREATE TABLE [CostLayer]") && shape.Model.GetEntityTypes().Count()==3,"Unexpected business schema in fixture.");
        Console.WriteLine("PASS: scratch-name, ownership/ID, local-host and three-table mapping self-tests. No SQL connection opened.");
    }
    async Task Check(string name,Func<Task> test)
    {
        try {await test();checks.Add(new{name,status="PASS"});Console.WriteLine("PASS "+name);}
        catch(Exception ex){checks.Add(new{name,status="FAIL",error=Clean(ex.Message)});throw;}
    }
    async Task<int> ExecuteAsync()
    {
        try
        {
            var server=Environment.GetEnvironmentVariable("GATE0_LOCAL_SERVER") ?? @"mokth\SQLEXPRESS";
            Guard.LocalServer(server);
            password=Environment.GetEnvironmentVariable("GATE0_LOCAL_PASSWORD") ?? throw new InvalidOperationException("Password must be provided by the launcher, not saved in source.");
            var builder=new SqlConnectionStringBuilder {DataSource=server,InitialCatalog="master",UserID=Environment.GetEnvironmentVariable("GATE0_LOCAL_USER") ?? "sa",Password=password,IntegratedSecurity=false,TrustServerCertificate=true,ConnectTimeout=8,Pooling=false};
            master=builder.ConnectionString;
            builder.InitialCatalog=scratch;connection=builder.ConnectionString;
            Guard.Name(scratch);
            await using(var admin=new SqlConnection(master))
            {
                await admin.OpenAsync(Ct);
                Assert(await Scalar<int>(admin,"SELECT COALESCE(DB_ID(@name),0)",null,("@name",scratch))==0,"Refused existing database.");
                await Sql(admin,$"CREATE DATABASE [{scratch}]");created=true;cleanup="PENDING";
                databaseId=await Scalar<int>(admin,"SELECT DB_ID(@name)",null,("@name",scratch));
                await Sql(admin,$"EXEC [{scratch}].sys.sp_addextendedproperty @name=N'Gate0Owner', @value=@owner",null,("@owner",runId));
                owned=true;
            }
            Console.WriteLine("Created owned scratch database: "+scratch+" (ERPWeb was not opened).");
            await using(var db=await Open())
            {
                using var shape=new ShapeContext(new DbContextOptionsBuilder<ShapeContext>().UseSqlServer(connection).Options);
                foreach(var batch in Regex.Split(shape.Database.GenerateCreateScript(),@"^\s*GO\s*$",RegexOptions.Multiline|RegexOptions.IgnoreCase))
                    if(!string.IsNullOrWhiteSpace(batch)) await Sql(db,batch);
                await Sql(db,"""
                    CREATE TABLE dbo.G0Version(ScopeKey varchar(10) NOT NULL PRIMARY KEY, CacheVersion bigint NOT NULL);
                    CREATE TABLE dbo.G0Binding(CompanyCode varchar(5) NOT NULL,BranchScope varchar(5) NOT NULL,Enabled bit NOT NULL,Rv rowversion NOT NULL,PRIMARY KEY(CompanyCode,BranchScope));
                    CREATE TABLE dbo.G0Audit(Id bigint IDENTITY PRIMARY KEY,CompanyCode varchar(5) NOT NULL,Enabled bit NOT NULL);
                    CREATE TABLE dbo.G0DocumentProbe(Id int NOT NULL PRIMARY KEY);
                    """);
            }
            fileRoot=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"ProductionV2Gate0",runId));
            Directory.CreateDirectory(fileRoot);await File.WriteAllTextAsync(Path.Combine(fileRoot,"owner.txt"),runId,Ct);
            await Check("Real SO/PO numbering: allocation and synthetic document roll back atomically",NumberRollback);
            await Check("Real numbering: concurrent commits allocate distinct numbers",NumberConcurrency);
            await Check("Real date-table numbering: rejected transaction restores counter",DateNumberRollback);
            await Check("SQL policy: atomic binding/audit/version rollback",PolicyAtomicRollback);
            await Check("SQL policy: company/global concurrent revocation retries mixed generations",PolicyRevocation);
            await Check("SQL policy: explicit branch denial and company isolation",PolicyBranchAndCompany);
            await Check("SQL policy: stale rowversion rejects a second administrative mutation",PolicyConcurrency);
            await Check("SQL policy: bounded churn fails closed",PolicyChurn);
            await Check("Real PO attachment discard after synthetic owner rollback removes temporary state",AttachmentDiscard);
            await Check("Real PO attachment: SQL delete failure preserves rows and physical files",AttachmentDbFailure);
            await Check("Real PO attachment: filesystem failure is logged after DB deletion",AttachmentFileFailure);
            await Check("Real PO attachment: failed postcommit move remains recoverable",AttachmentMoveFailure);
            status="SQL PROOFS PASS - NOT GATE 0 APPROVAL";
        }
        catch(Exception ex){status="FAIL / BLOCKED";Console.Error.WriteLine(Clean(ex.GetType().Name+": "+ex.Message));}
        finally
        {
            await Cleanup();
            var result=new {runId,status,sourceHead=Environment.GetEnvironmentVariable("GATE0_LOCAL_SOURCE_HEAD"),
                coreAssemblySha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(DocumentNumberingService).Assembly.Location))),
                sqlClientVersion=typeof(SqlConnection).Assembly.GetName().Version?.ToString(),scratchDatabase=scratch,databaseId,cleanup,
                applicationDatabase="ERPWeb NOT OPENED OR MODIFIED",checks,
                coverageLimits=new[]{"Synthetic policy tables, not production extension metadata.","Numbering service is real; synthetic document failure does not execute full SO/PO/quotation/sourced-PO save services.","Attachment service is real; permanent ownership stamp/owner rollback is synthetic, not PoOrderService SaveNewCoreAsync.","No new production rule hook exists. Full save/import/approval/PR/CJ regression remains separately required.","IIS, interactive browser/stale circuit, multi-node rollout, independent review and Gates 1+ NOT covered."}};
            Directory.CreateDirectory(Path.GetDirectoryName(resultFile)!);
            await File.WriteAllTextAsync(resultFile,JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
            Console.WriteLine("Result: "+resultFile);Console.WriteLine("Cleanup: "+cleanup);
        }
        return status.StartsWith("SQL PROOFS PASS") && cleanup=="PASS - scratch database and owned test files removed" ? 0 : 1;
    }
    async Task<SqlConnection> Open()
    {
        Guard.Name(scratch);
        var c=new SqlConnection(connection);
        try
        {
            await c.OpenAsync(Ct);
            var id=await Scalar<int>(c,"SELECT DB_ID()");
            var owner=await Scalar<string>(c,"SELECT CONVERT(nvarchar(100),value) FROM sys.extended_properties WHERE class=0 AND name=N'Gate0Owner'");
            Guard.Ownership(c.Database,id,databaseId,owner,runId);
            return c;
        }
        catch {await c.DisposeAsync();throw;}
    }
    async Task Cleanup()
    {
        try
        {
            if(created)
            {
                Assert(owned,"Ownership marker not confirmed; scratch left for manual review.");
                await using(var probe=new SqlConnection(connection))
                {
                    await probe.OpenAsync(new CancellationTokenSource(TimeSpan.FromSeconds(12)).Token);
                    var id=await Scalar<int>(probe,"SELECT DB_ID()");
                    var owner=await Scalar<string>(probe,"SELECT CONVERT(nvarchar(100),value) FROM sys.extended_properties WHERE class=0 AND name=N'Gate0Owner'");
                    Guard.Ownership(probe.Database,id,databaseId,owner,runId);
                }
                await using var admin=new SqlConnection(master);
                await admin.OpenAsync(new CancellationTokenSource(TimeSpan.FromSeconds(12)).Token);
                Assert(await Scalar<int>(admin,"SELECT DB_ID(@name)",null,("@name",scratch))==databaseId,"Database identity changed before cleanup.");
                Guard.Name(scratch);
                await Sql(admin,$"ALTER DATABASE [{scratch}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{scratch}];");
                Assert(await Scalar<int>(admin,"SELECT COALESCE(DB_ID(@name),0)",null,("@name",scratch))==0,"Scratch database remains.");
            }
            if(!string.IsNullOrEmpty(fileRoot) && Directory.Exists(fileRoot))
            {
                var expected=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"ProductionV2Gate0",runId));
                Assert(Path.GetFullPath(fileRoot)==expected && File.ReadAllText(Path.Combine(expected,"owner.txt"))==runId,"Test-folder ownership mismatch.");
                Directory.Delete(expected,true);
            }
            cleanup=created ? "PASS - scratch database and owned test files removed" : "NOT CREATED";
        }
        catch(Exception ex){cleanup="FAIL / MANUAL CLEANUP REQUIRED: "+Clean(ex.Message);Console.Error.WriteLine(cleanup);}
    }
    static async Task<int> Sql(SqlConnection c,string sql,SqlTransaction? tx=null,params (string,object)[] values)
    {
        await using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.Transaction=tx;cmd.CommandTimeout=15;
        foreach(var (k,v) in values)cmd.Parameters.AddWithValue(k,v);
        return await cmd.ExecuteNonQueryAsync();
    }
    static async Task<T> Scalar<T>(SqlConnection c,string sql,SqlTransaction? tx=null,params (string,object)[] values)
    {
        await using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.Transaction=tx;cmd.CommandTimeout=15;
        foreach(var (k,v) in values)cmd.Parameters.AddWithValue(k,v);
        var value=await cmd.ExecuteScalarAsync();
        if(value is null or DBNull) throw new InvalidOperationException("Expected scalar evidence was absent.");
        return (T)Convert.ChangeType(value,typeof(T));
    }
    OwnedFactory Factory()=>new(connection,scratch);
    DocumentNumberingService Numbers()=>new(new FixtureTenant());
    async Task NumberRollback()
    {
        await using(var c=await Open())await Sql(c,"INSERT dbo.AdSmNum(CompanyCode,BranchCode,NumCd,TotLength,Prefix,Seq) VALUES('COMPA','MAIN','SO',8,'SO',1),('COMPA','MAIN','PO',8,'PO',1)");
        foreach(var module in new[]{"SO","PO"})
        {
            await using(var db=await Factory().CreateDbContextAsync(Ct))
            await using(var tx=await db.Database.BeginTransactionAsync(Ct))
            {
                await Numbers().NextAsync(db,module,"",new DateTime(2026,12,14),DocumentNumberRequestMode.New,"AUTO",Ct);
                await db.Database.ExecuteSqlRawAsync("INSERT dbo.G0DocumentProbe VALUES(1)",Ct);
                await tx.RollbackAsync(Ct); // Forced validation/failure boundary after allocation.
            }
            await using var verify=await Open();
            Assert(await Scalar<long>(verify,"SELECT Seq FROM dbo.AdSmNum WHERE CompanyCode='COMPA' AND BranchCode='MAIN' AND NumCd=@module",null,("@module",module))==1,"Number leaked on rollback.");
            Assert(await Scalar<int>(verify,"SELECT COUNT(*) FROM dbo.G0DocumentProbe")==0,"Synthetic document leaked on rollback.");
        }
    }
    async Task NumberConcurrency()
    {
        int ready=0;var start=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Allocate()
        {
            await using var db=await Factory().CreateDbContextAsync(Ct);
            await using var tx=await db.Database.BeginTransactionAsync(Ct);
            if(Interlocked.Increment(ref ready)==2)start.TrySetResult();
            await start.Task.WaitAsync(Ct);
            var result=await Numbers().NextAsync(db,"PO","",new DateTime(2026,12,14),DocumentNumberRequestMode.New,"AUTO",Ct);
            await tx.CommitAsync(Ct);return result.DocumentNumber;
        }
        var numbers=await Task.WhenAll(Allocate(),Allocate());
        Assert(numbers.Distinct().Count()==2,"Concurrent number duplicated.");
        await using var c=await Open();Assert(await Scalar<long>(c,"SELECT Seq FROM dbo.AdSmNum WHERE NumCd='PO'")==3,"Counter did not advance exactly twice.");
    }
    async Task DateNumberRollback()
    {
        await using(var c=await Open())await Sql(c,"INSERT dbo.AdSmNumDate(CompanyCode,BranchCode,Year,Month,NumCd,TotLength,Prefix,Seq) VALUES('COMPA','MAIN',0,0,'SO',8,'SO',1)");
        await using(var db=await Factory().CreateDbContextAsync(Ct))
        await using(var tx=await db.Database.BeginTransactionAsync(Ct))
        {
            await Numbers().NextAsync(db,"SO","",new DateTime(2026,12,14),DocumentNumberRequestMode.New,"AUTO",Ct);
            await tx.RollbackAsync(Ct);
        }
        await using var c2=await Open();Assert(await Scalar<long>(c2,"SELECT Seq FROM dbo.AdSmNumDate WHERE NumCd='SO'")==1,"Date counter leaked.");
    }
    async Task ResetPolicy()
    {
        await using var c=await Open();await Sql(c,"DELETE dbo.G0Audit; DELETE dbo.G0Binding; DELETE dbo.G0Version; INSERT dbo.G0Version VALUES('COMPA',1),('COMPB',1),('GLOBAL',1); INSERT dbo.G0Binding(CompanyCode,BranchScope,Enabled) VALUES('COMPA','*',1),('COMPB','*',1)");
    }
    async Task Change(bool enabled,string company="COMPA",bool global=false,bool rollback=false,byte[]? expected=null)
    {
        await using var c=await Open();await using var tx=(SqlTransaction)await c.BeginTransactionAsync(Ct);
        try
        {
            var count=expected is null
                ? await Sql(c,"UPDATE dbo.G0Binding SET Enabled=@enabled WHERE CompanyCode=@company AND BranchScope='*'",tx,("@enabled",enabled),("@company",company))
                : await Scalar<int>(c,"UPDATE dbo.G0Binding SET Enabled=@enabled WHERE CompanyCode=@company AND BranchScope='*' AND Rv=@rv; SELECT @@ROWCOUNT;",tx,("@enabled",enabled),("@company",company),("@rv",expected));
            Assert(count==1,"Rowversion/target conflict.");
            await Sql(c,"INSERT dbo.G0Audit(CompanyCode,Enabled) VALUES(@company,@enabled); UPDATE dbo.G0Version SET CacheVersion=CacheVersion+1 WHERE ScopeKey=@scope",tx,("@company",company),("@enabled",enabled),("@scope",global?"GLOBAL":company));
            if(rollback)await tx.RollbackAsync(Ct);else await tx.CommitAsync(Ct);
        }
        catch {await tx.RollbackAsync(CancellationToken.None);throw;}
    }
    SqlReader Reader(string company="COMPA",string branch="MAIN")=>new(Open,company,branch);
    async Task PolicyAtomicRollback()
    {
        await ResetPolicy();await Change(false,rollback:true);var p=await ConsistentPolicy.PinAsync(Reader(),Ct);
        await using var c=await Open();Assert(p.Bindings["required"] && p.Version==new PolicyVersion(1,1) && await Scalar<int>(c,"SELECT COUNT(*) FROM dbo.G0Audit")==0,"Policy rollback split binding/audit/version.");
    }
    async Task PolicyRevocation()
    {
        foreach(var global in new[]{false,true})
        {
            await ResetPolicy();var r=Reader();r.AfterRead=async()=>{r.AfterRead=null;await Change(false,global:global);};
            var pinned=await ConsistentPolicy.PinAsync(r,Ct);
            Assert(!pinned.Bindings["required"] && (global?pinned.Version.Global:pinned.Version.Company)==2 && r.BindingReads==2,"Mixed-generation policy was accepted.");
        }
    }
    async Task PolicyBranchAndCompany()
    {
        await ResetPolicy();var beforeB=await ConsistentPolicy.PinAsync(Reader("COMPB"),Ct);
        await using(var c=await Open()) await Sql(c,"INSERT dbo.G0Binding(CompanyCode,BranchScope,Enabled) VALUES('COMPA','MAIN',0)");
        // Fixture setup precedes reads; future real administrative writes must bump atomically.
        Assert(!(await ConsistentPolicy.PinAsync(Reader(),Ct)).Bindings["required"],"Wildcard overrode branch denial.");
        await Change(false);
        var afterB=await ConsistentPolicy.PinAsync(Reader("COMPB"),Ct);
        Assert(beforeB.Version==afterB.Version && afterB.Bindings["required"],"Company activation leaked across companies.");
        bool denied=false;try{await ConsistentPolicy.PinAsync(Reader(branch:""),Ct);}catch(InvalidOperationException){denied=true;}
        Assert(denied,"Invalid branch gained wildcard access.");
    }
    async Task PolicyConcurrency()
    {
        await ResetPolicy();byte[] old;
        await using(var c=await Open()) {await using var cmd=c.CreateCommand();cmd.CommandText="SELECT Rv FROM dbo.G0Binding WHERE CompanyCode='COMPA'";old=(byte[])(await cmd.ExecuteScalarAsync())!;}
        await Change(false,expected:old);bool rejected=false;
        try{await Change(true,expected:old);}catch(InvalidOperationException){rejected=true;}
        await using var check=await Open();var p=await ConsistentPolicy.PinAsync(Reader(),Ct);
        Assert(rejected && !p.Bindings["required"] && p.Version.Company==2 && await Scalar<int>(check,"SELECT COUNT(*) FROM dbo.G0Audit")==1,"Stale mutation partially committed.");
    }
    async Task PolicyChurn()
    {
        await ResetPolicy();var r=Reader();r.AfterRead=()=>Change(false);bool rejected=false;
        try{await ConsistentPolicy.PinAsync(r,Ct);}catch(InvalidOperationException){rejected=true;}
        Assert(rejected && r.BindingReads==3,"Continuous edits did not fail closed after three attempts.");
    }
    readonly CapturedLog log=new();
    PoOrderAttachmentService Attachments()=>new(Factory(),new FixtureTenant(),new DenyPermissions(),new FixedCurrentDateService(new DateTime(2026,12,14)),Options.Create(new AttachmentStorageOptions{RootPath=fileRoot}),Options.Create(new PoOrderOptions()),log,DisabledProcurementApprovalGuard.Instance);
    string Folder(string id)=>Path.Combine(fileRoot,"COMPA","MAIN","PO",id);
    async Task<string> SeedAttachment(string id)
    {
        Directory.CreateDirectory(Folder(id));var file=Path.Combine(Folder(id),"probe.txt");await File.WriteAllTextAsync(file,"Gate 0 owned fixture",Ct);
        await using var db=await Factory().CreateDbContextAsync(Ct);
        db.PoAttachFiles.Add(new PoAttachFile{CompanyCode="COMPA",BranchCode="MAIN",DocId=id,DocKey="PO",DocName="probe.txt",DocPath="probe.txt",CreatedBy="GATE0",CreatedDate=new DateTime(2026,12,14)});
        await db.SaveChangesAsync(Ct);return file;
    }
    async Task<int> Rows(string id)
    {
        await using var c=await Open();return await Scalar<int>(c,"SELECT COUNT(*) FROM dbo.POAttachFile WHERE DocID=@id",null,("@id",id));
    }
    async Task AttachmentDiscard()
    {
        var id="POTMP-"+Guid.NewGuid().ToString("N");var file=await SeedAttachment(id);
        await using(var c=await Open())await using(var tx=(SqlTransaction)await c.BeginTransactionAsync(Ct))
        {await Sql(c,"UPDATE dbo.POAttachFile SET DocID='GATE0-REJECTED' WHERE DocID=@id",tx,("@id",id));await tx.RollbackAsync(Ct);}
        Assert(await Rows(id)==1,"Owner rollback did not restore temp row.");
        await Attachments().DiscardDraftAsync(id,Ct);
        Assert(await Rows(id)==0 && !File.Exists(file) && await Rows("GATE0-REJECTED")==0,"Temp deletion/permanent ownership result wrong.");
    }
    async Task AttachmentDbFailure()
    {
        var id="POTMP-"+Guid.NewGuid().ToString("N");var file=await SeedAttachment(id);
        await using(var c=await Open())await Sql(c,"CREATE TRIGGER dbo.G0RejectAttachmentDelete ON dbo.POAttachFile INSTEAD OF DELETE AS THROW 51003, 'Gate0 injected delete failure', 1;");
        try
        {
            bool failed=false;try{await Attachments().DiscardDraftAsync(id,Ct);}catch(Exception ex) when(ex is DbUpdateException or SqlException){failed=true;}
            Assert(failed && await Rows(id)==1 && File.Exists(file),"Database failure did not preserve attachment state.");
        }
        finally {await using var c=await Open();await Sql(c,"DROP TRIGGER IF EXISTS dbo.G0RejectAttachmentDelete");}
        await Attachments().DiscardDraftAsync(id,Ct);
    }
    async Task AttachmentFileFailure()
    {
        Assert(OperatingSystem.IsWindows(),"Windows file-sharing semantics required for this proof.");
        var id="POTMP-"+Guid.NewGuid().ToString("N");var file=await SeedAttachment(id);var before=log.Warnings;
        using(var locked=new FileStream(file,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            await Attachments().DiscardDraftAsync(id,Ct);
            Assert(await Rows(id)==0 && File.Exists(file) && log.Warnings>before,"Expected committed DB deletion + logged physical deletion failure not observed.");
        }
        File.Delete(file);
    }
    async Task AttachmentMoveFailure()
    {
        var id="POTMP-"+Guid.NewGuid().ToString("N");var source=await SeedAttachment(id);var target="GATE0-COMMITTED";
        await using(var c=await Open())await Sql(c,"UPDATE dbo.POAttachFile SET DocID=@target WHERE DocID=@id",null,("@target",target),("@id",id));
        Directory.CreateDirectory(Folder(target));var dest=Path.Combine(Folder(target),"probe.txt");await File.WriteAllTextAsync(dest,"old owned fixture",Ct);var before=log.Warnings;
        using(var locked=new FileStream(dest,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            await Attachments().MoveDraftToPoAsync("COMPA","MAIN",id,target,Ct);
            Assert(await Rows(target)==1 && File.Exists(source) && log.Warnings>before,"Postcommit move failure silently lost state.");
        }
        await Attachments().MoveDraftToPoAsync("COMPA","MAIN",id,target,Ct);
        Assert(!File.Exists(source) && File.Exists(dest) && await Rows(target)==1,"Retry did not recover attachment move.");
    }
    sealed class SqlReader(Func<Task<SqlConnection>> open,string company,string branch) : IPolicyReader
    {
        public Func<Task>? AfterRead;
        public int BindingReads;
        public async Task<PolicyVersion> VersionAsync(CancellationToken ct)
        {
            await using var c=await open();
            await using var cmd=c.CreateCommand();cmd.CommandTimeout=8;cmd.CommandText="SELECT (SELECT CacheVersion FROM dbo.G0Version WHERE ScopeKey=@company),(SELECT CacheVersion FROM dbo.G0Version WHERE ScopeKey='GLOBAL')";cmd.Parameters.AddWithValue("@company",company);
            await using var r=await cmd.ExecuteReaderAsync(ct);await r.ReadAsync(ct);return new(r.GetInt64(0),r.GetInt64(1));
        }
        public async Task<ImmutableDictionary<string,bool>> BindingsAsync(CancellationToken ct)
        {
            Assert(!string.IsNullOrWhiteSpace(branch) && branch.Length<=5,"Trusted branch is missing/invalid.");
            bool value;
            await using(var c=await open())
            {
                await using var cmd=c.CreateCommand();cmd.CommandTimeout=8;cmd.CommandText="SELECT TOP(1) Enabled FROM dbo.G0Binding WHERE CompanyCode=@company AND BranchScope IN('*',@branch) ORDER BY CASE WHEN BranchScope=@branch THEN 0 ELSE 1 END";
                cmd.Parameters.AddWithValue("@company",company);cmd.Parameters.AddWithValue("@branch",branch);
                var result=await cmd.ExecuteScalarAsync(ct);Assert(result is bool,"Mandatory binding missing.");value=(bool)result!;
            }
            BindingReads++;if(AfterRead is not null)await AfterRead();
            return ImmutableDictionary<string,bool>.Empty.Add("required",value);
        }
    }
}

sealed class OwnedFactory(string cs,string ownedName) : IDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext()
    {
        Guard.Name(ownedName);
        if(new SqlConnectionStringBuilder(cs).InitialCatalog!=ownedName)throw new InvalidOperationException("Factory cannot target a business database.");
        var context=new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(cs).Options);
        context.Database.SetCommandTimeout(15);return context;
    }
    public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken=default)=>Task.FromResult(CreateDbContext());
}
sealed class FixtureTenant : IInventoryTenantContext
{
    InventoryTenantScope Scope()=>new(){CompanyCode="COMPA",BranchCode="MAIN",LocationCode="SITE",UserId="GATE0"};
    public InventoryTenantScope? TryCompanyScope()=>Scope();
    public InventoryTenantScope? TryBranchScope()=>Scope();
    public InventoryTenantScope? TryWriteScope()=>Scope();
}
sealed class DenyPermissions : IAccessRightService
{
    public Task<bool> CanAccessAsync(string c,CancellationToken ct=default)=>Task.FromResult(false);
    public Task<bool> CanAsync(string m,string p,CancellationToken ct=default)=>Task.FromResult(false);
    public Task<IReadOnlySet<string>> GetPermissionsAsync(string c,CancellationToken ct=default)=>Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    public Task<MenuAccessRight?> GetAccessAsync(string c,CancellationToken ct=default)=>Task.FromResult<MenuAccessRight?>(null);
    public Task<IReadOnlyDictionary<string,MenuAccessRight>> GetAllAccessAsync(CancellationToken ct=default)=>Task.FromResult<IReadOnlyDictionary<string,MenuAccessRight>>(new Dictionary<string,MenuAccessRight>());
    public Task RefreshPermissionsAsync(CancellationToken ct=default)=>Task.CompletedTask;
}
sealed class CapturedLog : ILogger<PoOrderAttachmentService>
{
    public int Warnings;
    public IDisposable? BeginScope<TState>(TState state) where TState:notnull=>null;
    public bool IsEnabled(LogLevel level)=>true;
    public void Log<TState>(LogLevel level,EventId id,TState state,Exception? ex,Func<TState,Exception?,string> format)
    {if(level>=LogLevel.Warning)Interlocked.Increment(ref Warnings);}
}
