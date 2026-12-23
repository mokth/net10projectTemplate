using System.Data;
using Microsoft.Data.SqlClient;

// Gate 0 only. All names/paths are obtained from the runner's disposable DBs
// and local SQL Express defaults; no caller-provided DB or backup filename.
internal static class RecoveryCandidateProof
{
    private const string Runtime = "ProofReportingRuntime";
    private const string Auditor = "ProofReportingAuditor";
    private static readonly string[] Tables = ["ProofHeader","ProofLine","ProofVersion","ProofAssignment","RptTemplate","RptTemplateVersion","RptTemplateDraft","RptSystemVersion","RptAssignment","RptExecutionLog","ProofRptSchemaManifest"];
    private static readonly string[] Order = ["Company,Branch,DocNo,Revision","Company,Branch,DocNo,Revision,[LineNo]","Company,ScopeKey,ReportCode,TemplateId,VersionNo","Company,ScopeKey,ReportCode","CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId","CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,VersionNo","CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId","ReportCode,SystemKey,VersionNo","CompanyCode,ScopeKind,BranchScopeKey,ReportCode","AuditId","VersionNo"];

    public static void CheckPartialInstall(SqlConnection db,string name)
    {
        Guard(db.Database); Check(db.Database==name,"Partial-install fixture confined to runner database");
        Exec(db,"EXEC sys.sp_set_session_context @key=N'RptGate0SchemaDatabase',@value=@name,@read_only=1",("@name",name));
        Exec(db,"CREATE TABLE dbo.RptTemplate(ProofMarker int NOT NULL); INSERT dbo.RptTemplate VALUES(42);");
        Denied(()=>Exec(db,File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"SchemaCandidate.sql"))),"Installer refuses unrecognized partial schema",51303);
        Check(Convert.ToInt32(Scalar(db,"SELECT ProofMarker FROM dbo.RptTemplate"))==42 && Scalar(db,"SELECT OBJECT_ID(N'dbo.ProofRptSchemaManifest')") is DBNull,"Partial-install refusal does not alter existing fixture or create manifest");
        Exec(db,"DROP TABLE dbo.RptTemplate; SET NOCOUNT OFF; SET XACT_ABORT OFF;");
    }

    public static void CheckPermissions(SqlConnection db)
    {
        Guard(db.Database);
        Exec(db,$"""
            CREATE USER [{Runtime}] WITHOUT LOGIN;
            CREATE USER [{Auditor}] WITHOUT LOGIN;
            GRANT SELECT ON dbo.ProofHeader TO [{Runtime}];
            GRANT SELECT ON dbo.ProofLine TO [{Runtime}];
            GRANT SELECT, INSERT ON dbo.RptTemplate TO [{Runtime}];
            GRANT UPDATE ON OBJECT::dbo.RptTemplate (TemplateName,IsRetired,ModifiedByUid,ModifiedUtc) TO [{Runtime}];
            GRANT SELECT, INSERT, DELETE ON dbo.RptTemplateDraft TO [{Runtime}];
            GRANT UPDATE ON OBJECT::dbo.RptTemplateDraft (BaseVersionNo,FieldSchemaVersion,LayoutBytes,LayoutHash,EditedByUid,EditedUtc) TO [{Runtime}];
            GRANT SELECT, INSERT ON dbo.RptTemplateVersion TO [{Runtime}];
            GRANT SELECT ON dbo.RptSystemVersion TO [{Runtime}];
            GRANT SELECT, INSERT, DELETE ON dbo.RptAssignment TO [{Runtime}];
            GRANT UPDATE ON OBJECT::dbo.RptAssignment (TargetKind,TargetScopeKind,TargetBranchScopeKey,TargetTemplateId,TargetVersionNo,SystemKey,SystemVersionNo,ModifiedByUid,ModifiedUtc) TO [{Runtime}];
            GRANT INSERT ON dbo.RptExecutionLog TO [{Runtime}];
            GRANT SELECT ON dbo.RptExecutionLog TO [{Auditor}];
            """);
        Exec(db,$"EXECUTE AS USER = '{Runtime}';");
        try
        {
            Check((string)Scalar(db,"SELECT USER_NAME()") == Runtime && Convert.ToInt32(Scalar(db,"SELECT IS_ROLEMEMBER('db_owner')"))==0,"Runtime is a separate non-owner database principal");
            Check(Convert.ToInt32(Scalar(db,"SELECT COUNT(*) FROM dbo.ProofHeader"))==4 && Convert.ToInt32(Scalar(db,"SELECT COUNT(*) FROM dbo.RptTemplateVersion"))>0,"Runtime may read approved source and layout tables");
            // All successful writes rolled back. They are exercised as the restricted user.
            using(var tx=db.BeginTransaction())
            {
                using var cmd=new SqlCommand("""
                    INSERT dbo.RptTemplateDraft(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,BaseVersionNo,FieldSchemaVersion,LayoutBytes,LayoutHash,EditedByUid,EditedUtc)
                    SELECT CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,NULL,1,0x7B7D,HASHBYTES('SHA2_256',0x7B7D),1,SYSUTCDATETIME() FROM dbo.RptTemplate WHERE BranchScopeKey=N'B:*';
                    UPDATE dbo.RptTemplateDraft SET EditedUtc=SYSUTCDATETIME() WHERE BranchScopeKey=N'B:*';
                    INSERT dbo.RptTemplateVersion(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,VersionNo,FieldSchemaVersion,LayoutBytes,LayoutHash,PublishedByUid,PublishedUtc)
                    SELECT CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,1,FieldSchemaVersion,LayoutBytes,LayoutHash,1,SYSUTCDATETIME() FROM dbo.RptTemplateDraft WHERE BranchScopeKey=N'B:*';
                    DELETE dbo.RptTemplateDraft WHERE BranchScopeKey=N'B:*';
                    INSERT dbo.RptAssignment(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TargetKind,TargetScopeKind,TargetBranchScopeKey,TargetTemplateId,TargetVersionNo,ModifiedByUid,ModifiedUtc)
                    SELECT CompanyCode,ScopeKind,BranchScopeKey,ReportCode,'T',ScopeKind,BranchScopeKey,TemplateId,VersionNo,1,SYSUTCDATETIME() FROM dbo.RptTemplateVersion WHERE BranchScopeKey=N'B:*';
                    UPDATE dbo.RptAssignment SET ModifiedUtc=SYSUTCDATETIME() WHERE BranchScopeKey=N'B:*';
                    INSERT dbo.RptExecutionLog(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,SubjectUid,ActionCode,Outcome,ReasonCode,CorrelationId,OccurredUtc)
                    VALUES(N'A','B',N'B:*','SA_INVOICE',1,'PREVIEW','SUCCESS','OK',NEWID(),SYSUTCDATETIME());
                    SELECT COUNT(*) FROM dbo.RptAssignment WHERE BranchScopeKey=N'B:*';
                    """,db,tx);
                Check(Convert.ToInt32(cmd.ExecuteScalar())==1,"Runtime can save draft, publish, assign and append audit using permitted operations");
                tx.Rollback();
            }
            Denied(()=>Exec(db,"UPDATE dbo.ProofHeader SET Total=Total WHERE 1=0"),"Runtime cannot update business headers",229);
            Denied(()=>Exec(db,"DELETE dbo.ProofLine WHERE 1=0"),"Runtime cannot delete business lines",229);
            Denied(()=>Exec(db,"UPDATE dbo.RptTemplate SET CompanyCode=CompanyCode WHERE 1=0"),"Runtime cannot reparent template identity",229,230);
            Denied(()=>Exec(db,"UPDATE dbo.RptTemplateVersion SET FieldSchemaVersion=FieldSchemaVersion WHERE 1=0"),"Runtime cannot rewrite published version",229);
            Denied(()=>Exec(db,"DELETE dbo.RptTemplateVersion WHERE 1=0"),"Runtime cannot delete published version",229);
            Denied(()=>Exec(db,"INSERT dbo.RptSystemVersion SELECT * FROM dbo.RptSystemVersion WHERE 1=0"),"Runtime cannot insert protected system catalog",229);
            Denied(()=>Exec(db,"UPDATE dbo.RptSystemVersion SET VersionNo=VersionNo WHERE 1=0"),"Runtime cannot edit protected system catalog",229);
            Denied(()=>Exec(db,"UPDATE dbo.RptExecutionLog SET Outcome='SUCCESS' WHERE 1=0"),"Runtime cannot rewrite audit",229);
            Denied(()=>Exec(db,"DELETE dbo.RptExecutionLog WHERE 1=0"),"Runtime cannot delete audit",229);
            Denied(()=>Scalar(db,"SELECT COUNT(*) FROM dbo.RptExecutionLog"),"Runtime has no audit read access",229);
            Check(Convert.ToInt32(Scalar(db,"SELECT HAS_PERMS_BY_NAME('dbo.RptTemplateVersion','OBJECT','ALTER')"))==0 && Convert.ToInt32(Scalar(db,"SELECT HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CREATE TABLE')"))==0,"Runtime lacks trigger/table alteration and create-table rights");
            Denied(()=>Exec(db,"CREATE TABLE dbo.ProofUnexpectedDdl(Id int)"),"Runtime cannot create tables",262,2760);
        }
        finally { Exec(db,"REVERT;"); }
        Exec(db,$"EXECUTE AS USER = '{Auditor}';");
        try
        {
            Check(Convert.ToInt32(Scalar(db,"SELECT COUNT(*) FROM dbo.RptExecutionLog"))>0,"Separate auditor can read sanitized audit");
            Denied(()=>Exec(db,"DELETE dbo.RptExecutionLog WHERE 1=0"),"Auditor cannot remove audit history",229);
            Denied(()=>Scalar(db,"SELECT COUNT(*) FROM dbo.ProofHeader"),"Auditor cannot read business header",229);
        }
        finally { Exec(db,"REVERT;"); }
        // Keep one draft in the backup, so draft CAS/bytes are tested across recovery.
        Exec(db,"""
            INSERT dbo.RptTemplateDraft(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,BaseVersionNo,FieldSchemaVersion,LayoutBytes,LayoutHash,EditedByUid,EditedUtc)
            SELECT CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,NULL,1,0x7B7D,HASHBYTES('SHA2_256',0x7B7D),1,SYSUTCDATETIME() FROM dbo.RptTemplate WHERE BranchScopeKey=N'B:*';
            """);
        Check(Convert.ToInt32(Scalar(db,"SELECT COUNT(*) FROM dbo.RptTemplateDraft WHERE BranchScopeKey=N'B:*'"))==1,"Recovery fixture contains a persisted draft and rowversion");
    }

    public static void BackupRestore(SqlConnection master,SqlConnection source,string target,Func<SqlConnection> openRestored)
    {
        Guard(source.Database); Guard(target);
        Check(master.Database=="master" && source.Database!=target,"Backup and restore use distinct disposable identities");
        var backup=ChildPath(master,"InstanceDefaultBackupPath",source.Database+".bak");
        var data=ChildPath(master,"InstanceDefaultDataPath",target+".mdf");
        var log=ChildPath(master,"InstanceDefaultLogPath",target+"_log.ldf");
        Check(!Exists(master,backup)&&!Exists(master,data)&&!Exists(master,log)&&Scalar(master,"SELECT DB_ID(@name)",("@name",target)) is DBNull,"All generated backup, database and restore file targets are new");
        var logical=new Dictionary<string,string>();
        using(var fileCommand=new SqlCommand("SELECT type_desc,name FROM sys.database_files",source))
        using(var files=fileCommand.ExecuteReader())
            while(files.Read()) logical.Add(files.GetString(0),files.GetString(1));
        Check(logical.Count==2 && logical.ContainsKey("ROWS") && logical.ContainsKey("LOG"),"Synthetic database has exactly one logical data file and log file");
        var expected=Hashes(source);
        bool backedUp=false,restored=false,attemptedBackup=false,attemptedRestore=false;
        var cleanupErrors=new List<string>();
        try
        {
            Console.WriteLine($"Synthetic backup target: {backup}");
            attemptedBackup=true;
            Exec(master,$"BACKUP DATABASE [{source.Database}] TO DISK=@file WITH COPY_ONLY,CHECKSUM",("@file",backup));
            backedUp=true;
            Exec(master,"RESTORE VERIFYONLY FROM DISK=@file WITH CHECKSUM",("@file",backup));
            Check(true,"Synthetic COPY_ONLY backup verified with CHECKSUM");
            // Only a newly generated DB + new physical paths, never WITH REPLACE.
            Check(!Exists(master,data)&&!Exists(master,log)&&Scalar(master,"SELECT DB_ID(@name)",("@name",target)) is DBNull,"Restore target still absent immediately before restore");
            attemptedRestore=true;
            Exec(master,$"RESTORE DATABASE [{target}] FROM DISK=@file WITH CHECKSUM, RECOVERY, MOVE {Literal(logical["ROWS"])} TO {Literal(data)}, MOVE {Literal(logical["LOG"])} TO {Literal(log)}",("@file",backup));
            restored=true;
            using var db=openRestored();
            Check(Hashes(db).SequenceEqual(expected),"Restored backup preserves all 11 fixture tables: layout bytes/hashes, pinned versions, draft rowversions, audit and business rows");
            Exec(db,"EXEC sys.sp_set_session_context @key=N'RptGate0SchemaDatabase',@value=@name,@read_only=1",("@name",target));
            Exec(db,File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"SchemaCandidate.sql")));
            Check(Hashes(db).SequenceEqual(expected),"Restored schema fingerprint validates, idempotent installer preserves all fixture data");
            Exec(db,"SET XACT_ABORT OFF; SET NOCOUNT OFF;");
            Denied(()=>Exec(db,"UPDATE dbo.RptTemplateVersion SET FieldSchemaVersion=FieldSchemaVersion WHERE VersionNo=1"),"Restored immutable-version trigger still enforced",51310);
            Denied(()=>Exec(db,"UPDATE dbo.RptAssignment SET TargetVersionNo=2147483647 WHERE TargetKind='T'"),"Restored assignment FK still rejects invalid version",547);
            Exec(db,$"EXECUTE AS USER = '{Runtime}';");
            try { Denied(()=>Exec(db,"UPDATE dbo.ProofHeader SET Total=Total WHERE 1=0"),"Restored runtime permission still denies business updates",229); }
            finally { Exec(db,"REVERT;"); }
            Check(Hashes(db).SequenceEqual(expected)&&Hashes(source).SequenceEqual(expected),"Recovery verification leaves restored and original synthetic contents unchanged");
        }
        catch(Exception ex)
        {
            Console.Error.WriteLine($"Recovery primary failure: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally
        {
            if(restored)
            {
                try { Exec(master,$"DROP DATABASE [{target}]"); Check(!Exists(master,data)&&!Exists(master,log),"Restored scratch DB and its relocated data/log files cleaned up"); }
                catch(Exception e) { cleanupErrors.Add($"Restored scratch database {target}: {e.Message}; paths: {data}, {log}"); }
            }
            else if(attemptedRestore) cleanupErrors.Add($"Restore failed: check only generated scratch target {target} and paths {data}, {log}. No forced cleanup attempted.");
            if(backedUp)
            {
                try
                {
                    if((File.GetAttributes(backup)&FileAttributes.ReparsePoint)!=0) throw new IOException("Unexpected reparse point; refused cleanup.");
                    File.Delete(backup); // exact generated file; no wildcard or recursive operation
                    Check(!Exists(master,backup),"Generated synthetic backup file cleaned up");
                }
                catch(Exception e) {cleanupErrors.Add($"Synthetic backup file {backup}: {e.Message}");}
            }
            else if(attemptedBackup) cleanupErrors.Add($"Backup failed: check for partial generated file {backup}; no deletion attempted.");
            foreach(var error in cleanupErrors) Console.Error.WriteLine("CLEANUP REQUIRED: "+error);
            if(cleanupErrors.Count!=0) throw new InvalidOperationException("Recovery cleanup requires attention; see exact generated paths above.");
        }
        Console.WriteLine("PASS: isolated SQL backup/restore and least-privilege candidate proof (not ERP production acceptance).");
    }

    private static string[] Hashes(SqlConnection db)=>Tables.Select((table,i)=>Convert.ToHexString((byte[])Scalar(db,$"SELECT HASHBYTES('SHA2_256',(SELECT * FROM dbo.[{table}] ORDER BY {Order[i]} FOR JSON PATH, INCLUDE_NULL_VALUES))"))).ToArray();
    private static string ChildPath(SqlConnection master,string property,string file)
    {
        var directory=Scalar(master,$"SELECT CONVERT(nvarchar(4000),SERVERPROPERTY('{property}'))") as string;
        if(string.IsNullOrWhiteSpace(directory)||!Path.IsPathFullyQualified(directory)||directory.Length<3||directory[1]!=':') throw new InvalidOperationException($"{property} is not a local absolute directory.");
        var parent=Path.GetFullPath(directory); var path=Path.GetFullPath(Path.Combine(parent,file));
        if(!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(path)!),Path.TrimEndingDirectorySeparator(parent),StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Generated path outside SQL default directory.");
        return path;
    }
    private static bool Exists(SqlConnection master,string path)=>Convert.ToInt32(Scalar(master,"SELECT CONVERT(int,file_exists) | CONVERT(int,file_is_a_directory) FROM sys.dm_os_file_exists(@path)",("@path",path)))!=0;
    private static string Literal(string text)=>"N'"+text.Replace("'","''")+"'";
    private static void Guard(string name) { if(!System.Text.RegularExpressions.Regex.IsMatch(name,"^RptGate0_[0-9a-f]{32}$")) throw new InvalidOperationException("Unexpected disposable DB name."); }
    private static SqlCommand Command(SqlConnection db,string sql,params (string,object)[] args) {var cmd=new SqlCommand(sql,db){CommandTimeout=120};foreach(var arg in args)cmd.Parameters.AddWithValue(arg.Item1,arg.Item2);return cmd;}
    private static void Exec(SqlConnection db,string sql,params (string,object)[] args){using var cmd=Command(db,sql,args);cmd.ExecuteNonQuery();}
    private static object Scalar(SqlConnection db,string sql,params (string,object)[] args){using var cmd=Command(db,sql,args);return cmd.ExecuteScalar()??DBNull.Value;}
    private static void Check(bool ok,string message){if(!ok)throw new InvalidOperationException("FAIL: "+message);Console.WriteLine("PASS: "+message);}
    private static void Denied(Action action,string message,params int[] errors){try{action();}catch(SqlException ex) when(errors.Contains(ex.Number)){Check(true,message);return;}Check(false,message);}
}
