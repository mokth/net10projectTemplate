using System.Data;
using Microsoft.Data.SqlClient;

// Local, uniquely named synthetic DB only. No appsettings, user connection string,
// existing database enumeration, ERP project reference, or destructive migration.
if (args.Length is < 1 or > 2 || args[0] != "--approved-local-scratch" || (args.Length == 2 && args[1] is not ("--schema-candidate" or "--recovery-candidate-default-backup")))
{
    Console.Error.WriteLine("Run only against approved local SQL Express: --approved-local-scratch");
    return 2;
}

const string server = @".\SQLEXPRESS";
var name = "RptGate0_" + Guid.NewGuid().ToString("N");
var restoreName = "RptGate0_" + Guid.NewGuid().ToString("N");
var recovery = args.Length == 2 && args[1] == "--recovery-candidate-default-backup";
var quoted = "[" + name + "]"; // generated exclusively from fixed prefix + GUID
var created = false;
var failed = false;
try
{
    using var master = Open("master");
    if (!string.Equals(Scalar(master, "SELECT CAST(SERVERPROPERTY('InstanceName') AS nvarchar(128))") as string,
        "SQLEXPRESS", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Expected the approved local SQLEXPRESS instance.");
    if (Scalar(master, "SELECT DB_ID(@name)", parameters: [("@name", name)]) is not DBNull)
        throw new InvalidOperationException("Generated database name already exists; refusing to touch it.");
    Console.WriteLine($"Creating disposable synthetic database: {name}");
    Exec(master, $"CREATE DATABASE {quoted}");
    created = true;
    // This setting is exclusively on the newly created synthetic database.
    Exec(master, $"ALTER DATABASE {quoted} SET ALLOW_SNAPSHOT_ISOLATION ON");
    using (var setup = Open(name))
    {
        Exec(setup, """
            CREATE TABLE dbo.ProofHeader(
                Company varchar(10) NOT NULL, Branch varchar(10) NOT NULL,
                DocNo varchar(20) NOT NULL, Revision smallint NOT NULL,
                OwnerId varchar(20) NOT NULL, Total decimal(18,2) NOT NULL, Rv rowversion NOT NULL,
                CONSTRAINT PK_ProofHeader PRIMARY KEY(Company,Branch,DocNo,Revision));
            CREATE TABLE dbo.ProofLine(
                Company varchar(10) NOT NULL, Branch varchar(10) NOT NULL,
                DocNo varchar(20) NOT NULL, Revision smallint NOT NULL, [LineNo] int NOT NULL,
                ItemCode varchar(20) NOT NULL, Qty decimal(18,4) NOT NULL,
                Net decimal(18,2) NOT NULL, Rv rowversion NOT NULL,
                CONSTRAINT PK_ProofLine PRIMARY KEY(Company,Branch,DocNo,Revision,[LineNo]),
                CONSTRAINT FK_ProofLine_Header FOREIGN KEY(Company,Branch,DocNo,Revision)
                    REFERENCES dbo.ProofHeader(Company,Branch,DocNo,Revision));
            INSERT dbo.ProofHeader(Company,Branch,DocNo,Revision,OwnerId,Total) VALUES
                ('A','01','PO-001',1,'alice',21.20),('A','01','PO-001',2,'alice',42.40),
                ('B','01','PO-001',1,'bob',37),('A','02','PO-001',1,'branch2',5);
            INSERT dbo.ProofLine(Company,Branch,DocNo,Revision,[LineNo],ItemCode,Qty,Net) VALUES
                ('A','01','PO-001',1,1,'A-OLD',2,21.20),('A','01','PO-001',2,1,'A-REV2',4,42.40),
                ('B','01','PO-001',1,1,'B-ONLY',1,37),('A','02','PO-001',1,1,'BRANCH2',1,5);
            """);
        // Candidate storage constraints: proof names only, NOT the production DDL.
        Exec(setup, """
            CREATE TABLE dbo.ProofVersion(
              Company varchar(10) NOT NULL, ScopeKey varchar(12) NOT NULL,
              ReportCode varchar(20) NOT NULL, TemplateId int NOT NULL, VersionNo int NOT NULL,
              CONSTRAINT PK_ProofVersion PRIMARY KEY(Company,ScopeKey,ReportCode,TemplateId,VersionNo));
            CREATE TABLE dbo.ProofAssignment(
              Company varchar(10) NOT NULL, ScopeKey varchar(12) NOT NULL,
              ReportCode varchar(20) NOT NULL, TemplateId int NOT NULL, VersionNo int NOT NULL,
              Rv rowversion NOT NULL,
              CONSTRAINT PK_ProofAssignment PRIMARY KEY(Company,ScopeKey,ReportCode),
              CONSTRAINT FK_ProofAssignment_Version FOREIGN KEY(Company,ScopeKey,ReportCode,TemplateId,VersionNo)
                  REFERENCES dbo.ProofVersion(Company,ScopeKey,ReportCode,TemplateId,VersionNo));
            INSERT dbo.ProofVersion VALUES ('A','B:01','PO',10,1),('A','B:01','PO',10,2),('B','B:01','PO',20,1);
            INSERT dbo.ProofAssignment(Company,ScopeKey,ReportCode,TemplateId,VersionNo) VALUES('A','B:01','PO',10,1);
            """);
    }

    using (var reader = Open(name))
    using (var writer = Open(name))
    {
        Check(Snapshot(reader,"A","01",1,"alice") is { Total:21.20m, Item:"A-OLD" }, "Exact company/branch/revision 1");
        Check(Snapshot(reader,"A","01",2,"alice") is { Total:42.40m, Item:"A-REV2" }, "Exact revision 2, not implicit latest");
        Check(Snapshot(reader,"B","01",1,"bob") is { Total:37m, Item:"B-ONLY" }, "Same key, company B");
        Check(Snapshot(reader,"A","02",1,"branch2") is { Total:5m, Item:"BRANCH2" }, "Same key, branch 02");
        Check(Snapshot(reader,"A","01",1,"bob") is null && Snapshot(reader,"B","01",1,"alice") is null &&
            Snapshot(reader,"A","02",1,"alice") is null && Snapshot(reader,"A","01",99,"alice") is null,
            "Wrong owner, company, branch or revision denied");
        var before = HashRows(reader);
        _ = Snapshot(reader,"A","01",1,"alice");
        Check(before == HashRows(reader), "Read-only header and line rowversions/values unchanged");

        // The first SELECT establishes the snapshot; a separate connection changes both rows.
        using (var readTx = reader.BeginTransaction(IsolationLevel.Snapshot))
        {
            var old = Header(reader, readTx,"A","01",1,"alice")!.Value;
            using (var writeTx = writer.BeginTransaction())
            {
                Exec(writer,"UPDATE dbo.ProofHeader SET Total=22.40 WHERE Company='A' AND Branch='01' AND DocNo='PO-001' AND Revision=1",writeTx);
                Exec(writer,"UPDATE dbo.ProofLine SET ItemCode='A-NEW',Qty=3,Net=22.40 WHERE Company='A' AND Branch='01' AND DocNo='PO-001' AND Revision=1",writeTx);
                writeTx.Commit();
            }
            var lines = Line(reader,readTx,"A","01",1);
            Check(old == 21.20m && lines == ("A-OLD",21.20m), "Snapshot preserves coherent old header/line during committed concurrent change");
            readTx.Commit(); // no rendering inside this transaction
        }
        Check(Snapshot(reader,"A","01",1,"alice") is { Total:22.40m, Item:"A-NEW", Net:22.40m }, "Fresh snapshot observes committed coherent change");
        Check(Snapshot(reader,"B","01",1,"bob") is { Total:37m, Item:"B-ONLY" }, "Concurrent writer cannot affect other company scope");

        ExpectSql(2627, () => Exec(writer,"INSERT dbo.ProofAssignment(Company,ScopeKey,ReportCode,TemplateId,VersionNo) VALUES('A','B:01','PO',10,2)"), "Unique scoped assignment");
        ExpectSql(547, () => Exec(writer,"UPDATE dbo.ProofAssignment SET TemplateId=20,VersionNo=1 WHERE Company='A' AND ScopeKey='B:01' AND ReportCode='PO'"), "Composite FK rejects cross-company template assignment");
        var rv = (byte[])Scalar(reader,"SELECT Rv FROM dbo.ProofAssignment WHERE Company='A' AND ScopeKey='B:01' AND ReportCode='PO'");
        const string cas = "UPDATE dbo.ProofAssignment SET VersionNo=@version WHERE Company='A' AND ScopeKey='B:01' AND ReportCode='PO' AND Rv=@rv";
        Check(Exec(writer,cas,parameters:[("@version",2),("@rv",rv)]) == 1, "First CAS assignment wins");
        Check(Exec(reader,cas,parameters:[("@version",1),("@rv",rv)]) == 0, "Stale CAS cannot overwrite winner");
        Check(Convert.ToInt32(Scalar(reader,"SELECT VersionNo FROM dbo.ProofAssignment WHERE Company='A' AND ScopeKey='B:01' AND ReportCode='PO'")) == 2,
            "Failed stale assignment preserves pinned version");
    }
    Console.WriteLine("PASS: synthetic SQL Server snapshot/constraint proof (not ERP authorization or production DDL acceptance).");
    if (args.Length == 2)
    {
        using var reader = Open(name);
        var beforeStorageProof = HashRows(reader);
        if(recovery) RecoveryCandidateProof.CheckPartialInstall(reader,name);
        StorageCandidateProof.Run(() => Open(name), name);
        Check(beforeStorageProof == HashRows(reader), "Reporting schema/lifecycle proof leaves synthetic business rows and rowversions unchanged");
        if(recovery)
        {
            RecoveryCandidateProof.CheckPermissions(reader);
            Check(beforeStorageProof == HashRows(reader), "Restricted reporting identity cannot modify synthetic business rows");
            using var recoveryMaster=Open("master");
            RecoveryCandidateProof.BackupRestore(recoveryMaster,reader,restoreName,()=>Open(restoreName));
        }
    }
}
catch (Exception ex)
{
    failed = true;
    // No credentials/connection strings/data in logs.
    Console.Error.WriteLine($"BLOCKED/FAILED: {ex.GetType().Name}: {ex.Message}");
}
finally
{
    SqlConnection.ClearAllPools();
    if (created)
    {
        // Only the database created successfully by this invocation, with this unique ID.
        // No SINGLE_USER/ROLLBACK IMMEDIATE: if someone connected, fail cleanup safely.
        try { using var master = Open("master"); Exec(master,$"DROP DATABASE {quoted}"); Console.WriteLine($"Cleaned up {name}"); }
        catch (Exception ex) { failed = true; Console.Error.WriteLine($"Cleanup failed; disposable database {name} remains: {ex.GetType().Name}"); }
    }
}
return failed ? 1 : 0;

SqlConnection Open(string database)
{
    if (database != "master" && database != name && !(recovery && database == restoreName)) throw new InvalidOperationException("Database outside scratch allowlist.");
    var cs = new SqlConnectionStringBuilder { DataSource=server, InitialCatalog=database, IntegratedSecurity=true,
        Encrypt=SqlConnectionEncryptOption.Mandatory, TrustServerCertificate=true, ConnectTimeout=5, Pooling=false,
        ApplicationName="ErpWeb Reporting Gate0 Synthetic Proof" };
    var connection = new SqlConnection(cs.ConnectionString);
    try { connection.Open(); return connection; } catch { connection.Dispose(); throw; }
}
static SqlCommand Command(SqlConnection db, string sql, SqlTransaction? tx, (string, object)[]? parameters)
{
    var command = new SqlCommand(sql,db,tx) { CommandTimeout=15 };
    foreach (var (key,value) in parameters ?? []) command.Parameters.AddWithValue(key,value);
    return command;
}
static int Exec(SqlConnection db,string sql,SqlTransaction? tx=null,(string,object)[]? parameters=null)
{ using var command=Command(db,sql,tx,parameters); return command.ExecuteNonQuery(); }
static object Scalar(SqlConnection db,string sql,SqlTransaction? tx=null,(string,object)[]? parameters=null)
{ using var command=Command(db,sql,tx,parameters); return command.ExecuteScalar() ?? DBNull.Value; }
static decimal? Header(SqlConnection db,SqlTransaction tx,string company,string branch,short revision,string owner)
{
    var result=Scalar(db,"SELECT Total FROM dbo.ProofHeader WHERE Company=@company AND Branch=@branch AND DocNo='PO-001' AND Revision=@revision AND OwnerId=@owner",tx,
        [("@company",company),("@branch",branch),("@revision",revision),("@owner",owner)]);
    return result is decimal total ? total : null;
}
static (string Item,decimal Net) Line(SqlConnection db,SqlTransaction tx,string company,string branch,short revision)
{
    using var cmd=Command(db,"SELECT ItemCode,Net FROM dbo.ProofLine WHERE Company=@company AND Branch=@branch AND DocNo='PO-001' AND Revision=@revision AND [LineNo]=1",tx,
        [("@company",company),("@branch",branch),("@revision",revision)]);
    using var rows=cmd.ExecuteReader();
    if (!rows.Read()) throw new InvalidOperationException("Missing synthetic line.");
    return (rows.GetString(0),rows.GetDecimal(1));
}
static SnapshotRow? Snapshot(SqlConnection db,string company,string branch,short revision,string owner)
{
    using var tx=db.BeginTransaction(IsolationLevel.Snapshot);
    var header=Header(db,tx,company,branch,revision,owner);
    if (header is null) { tx.Commit(); return null; }
    var line=Line(db,tx,company,branch,revision);
    tx.Commit();
    return new SnapshotRow(header.Value,line.Item,line.Net);
}
static string HashRows(SqlConnection db) => Convert.ToHexString((byte[])Scalar(db,"""
    SELECT HASHBYTES('SHA2_256',
        (SELECT Company,Branch,DocNo,Revision,OwnerId,Total,Rv FROM dbo.ProofHeader ORDER BY Company,Branch,DocNo,Revision FOR JSON PATH) +
        (SELECT Company,Branch,DocNo,Revision,[LineNo],ItemCode,Qty,Net,Rv FROM dbo.ProofLine ORDER BY Company,Branch,DocNo,Revision,[LineNo] FOR JSON PATH))
    """));
static void Check(bool condition,string message)
{ if(!condition) throw new InvalidOperationException("FAIL: "+message); Console.WriteLine("PASS: "+message); }
static void ExpectSql(int number,Action action,string message)
{
    try { action(); } catch(SqlException ex) when(ex.Number==number) { Check(true,message); return; }
    Check(false,message);
}
internal sealed record SnapshotRow(decimal Total,string Item,decimal Net);
