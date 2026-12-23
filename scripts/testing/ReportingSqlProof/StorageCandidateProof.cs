using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

// Deliberately isolated fixture. These operations exercise the proposed database
// contract/transaction order; they are not ERP production storage or permissions.
internal static class StorageCandidateProof
{
    private const string Owner = "CompanyCode=@company AND ScopeKind=@scope AND BranchScopeKey=@branch AND ReportCode=@report AND TemplateId=@id";
    private const string AssignmentOwner = "CompanyCode=@company AND ScopeKind=@scope AND BranchScopeKey=@branch AND ReportCode=@report";
    private const string Invoice = "SA_INVOICE";
    private const string Po = "PO_ORDER";
    private record Key(string Company, string Scope, string Branch, string Report, Guid Id)
    {
        public (string,object?)[] Params(params (string,object?)[] extra) =>
            new (string,object?)[] { ("@company",Company),("@scope",Scope),("@branch",Branch),("@report",Report),("@id",Id) }.Concat(extra).ToArray();
    }

    public static void Run(Func<SqlConnection> open, string database)
    {
        using var setup = open();
        Execute(setup,"EXEC sys.sp_set_session_context @key=N'RptGate0SchemaDatabase', @value=@database, @read_only=1",null,("@database",database));
        var ddl = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"SchemaCandidate.sql"));
        Execute(setup,ddl);
        var manifest = (byte[])Scalar(setup,"SELECT Fingerprint FROM dbo.ProofRptSchemaManifest WHERE VersionNo=1");
        Execute(setup,ddl);
        Check(manifest.SequenceEqual((byte[])Scalar(setup,"SELECT Fingerprint FROM dbo.ProofRptSchemaManifest WHERE VersionNo=1")),"Candidate clean install and idempotent repeat");
        Execute(setup,"ALTER TABLE dbo.RptTemplateVersion NOCHECK CONSTRAINT CK_RptTemplateVersion_Layout");
        ExpectSql(51306,()=>Execute(setup,ddl),"Repeat installer refuses constraint drift without repairing it");
        Execute(setup,"ALTER TABLE dbo.RptTemplateVersion WITH CHECK CHECK CONSTRAINT CK_RptTemplateVersion_Layout");
        Execute(setup,ddl);
        Check(manifest.SequenceEqual((byte[])Scalar(setup,"SELECT Fingerprint FROM dbo.ProofRptSchemaManifest WHERE VersionNo=1")),"Candidate fingerprint restored after controlled fixture repair");
        Execute(setup,"SET NOCOUNT OFF; SET XACT_ABORT OFF;");

        var companyA = new Key("A","C","C:",Invoice,Guid.NewGuid());
        var branchA = new Key("A","B","B:01",Invoice,Guid.NewGuid());
        var branch2 = new Key("A","B","B:02",Invoice,Guid.NewGuid());
        var companyB = new Key("B","C","C:",Invoice,Guid.NewGuid());
        var po = new Key("A","B","B:01",Po,Guid.NewGuid());
        var companyPo = new Key("A","C","C:",Po,Guid.NewGuid());
        var starBranch = new Key("A","B","B:*",Invoice,Guid.NewGuid());
        var a01 = branchA;
        var a02 = branch2;
        var a03 = new Key("A","B","B:03",Invoice,Guid.Empty);
        foreach(var report in new[]{Invoice,Po})
            Execute(setup,"INSERT dbo.RptSystemVersion VALUES(@report,'STANDARD',1,1,HASHBYTES('SHA2_256',0x01));",null,("@report",report));
        foreach(var key in new[]{companyA,branchA,branch2,companyB,po,companyPo,starBranch}) CreateTemplate(setup,key,"Standard layout");
        Check(Count(setup,$"SELECT COUNT(*) FROM dbo.RptTemplate WHERE {Owner}",starBranch.Params())==1,"Literal branch * does not collide with company scope");
        ExpectSql(2627,()=>CreateTemplate(setup,companyA with {Id=Guid.NewGuid()},"standard layout"),"Case-insensitive name uniqueness within exact owner/report");
        ExpectSql(547,()=>CreateTemplate(setup,companyA with {Id=Guid.NewGuid(),Branch="B:01"},"Invalid scope"),"Company scope must use sentinel, not branch code");
        ExpectSql(547,()=>CreateTemplate(setup,branchA with {Id=Guid.NewGuid(),Branch="b:01"},"Invalid prefix"),"Scope prefix must be canonical");

        var draft = CreateDraft(setup,companyA,1,"{\"title\":\"initial\"}");
        ExpectSql(2627,()=>CreateDraft(setup,companyA,1,"{\"title\":\"duplicate\"}"),"Only one shared draft per template");
        var changed = SaveDraft(setup,companyA,draft,"{\"title\":\"first\"}");
        Check(changed is not null && SaveDraft(setup,companyA,draft,"{\"title\":\"stale\"}") is null,"Draft CAS rejects stale overwrite");
        ExpectSql(547,()=>Execute(setup,$"UPDATE dbo.RptTemplateDraft SET LayoutHash=HASHBYTES('SHA2_256',0xFF) WHERE {Owner}",null,companyA.Params()),"Draft layout checksum enforced");
        ExpectSql(547,()=>Execute(setup,$"UPDATE dbo.RptTemplateDraft SET LayoutBytes=CONVERT(varbinary(max),REPLICATE(CONVERT(varchar(max),'X'),262145)),LayoutHash=HASHBYTES('SHA2_256',CONVERT(varbinary(max),REPLICATE(CONVERT(varchar(max),'X'),262145))) WHERE {Owner}",null,companyA.Params()),"Oversized draft rejected by storage cap");

        var r = Race(() => Publish(open,companyA,changed!), () => Publish(open,companyA,changed!));
        Check(new[]{r.Item1,r.Item2}.Count(x=>x==1)==1 && new[]{r.Item1,r.Item2}.Count(x=>x is null)==1,"Concurrent publishers: one version, one stale conflict");
        Check(VersionCount(setup,companyA)==1 && Count(setup,$"SELECT COUNT(*) FROM dbo.RptTemplateDraft WHERE {Owner}",companyA.Params())==0,"Winning publication consumes draft exactly once");
        Check(Count(setup,$"SELECT COUNT(*) FROM dbo.RptExecutionLog WHERE TemplateId=@id AND ActionCode='PUBLISH'",companyA.Params())==1,"Publication audit committed once");
        foreach(var key in new[]{branchA,branch2,companyB,po,companyPo})
        {
            var rv=CreateDraft(setup,key,1,"{\"title\":\"scope sample\"}");
            Check(Publish(open,key,rv)==1,"Scoped publication "+key.Company+"/"+key.Branch+"/"+key.Report);
        }
        var originalHash=VersionHash(setup,companyA,1);
        ExpectSql(51310,()=>Execute(setup,$"UPDATE dbo.RptTemplateVersion SET FieldSchemaVersion=2 WHERE {Owner} AND VersionNo=1",null,companyA.Params()),"Published version cannot be updated");
        ExpectSql(51310,()=>Execute(setup,$"DELETE dbo.RptTemplateVersion WHERE {Owner} AND VersionNo=1",null,companyA.Params()),"Published version cannot be deleted before assignment");
        ExpectSql(51311,()=>Execute(setup,"UPDATE dbo.RptSystemVersion SET FieldSchemaVersion=2 WHERE ReportCode='SA_INVOICE'"),"Protected catalog version immutable");

        Check(Assign(open,companyA,companyA,1,null),"Company default pinned to company version");
        Check(Assign(open,a01,branchA,1,null),"Branch default pinned to own branch version");
        Check(Resolve(setup,a01)==(branchA.Id,1) && Resolve(setup,a03)==(companyA.Id,1),"Resolution selects branch then company, never implicit latest");
        Check(Resolve(setup,companyB)==(Guid.Empty,1),"Other company gets protected default, not company A assignment");
        ExpectSql(2627,()=>RawAssignment(setup,a01,branchA,1),"Unique assignment per scope/report");
        ExpectSql(547,()=>RawAssignment(setup,a03,companyB,1),"Cross-company target rejected by composite FK");
        ExpectSql(547,()=>RawAssignment(setup,a03,branchA,1),"Cross-branch target rejected even within company");
        ExpectSql(547,()=>RawAssignment(setup,new Key("A","C","C:",Po,Guid.Empty),po,1),"Company-level assignment cannot target branch template");
        ExpectSql(547,()=>RawAssignment(setup,a03,companyPo,1),"Wrong functional report target rejected despite same company and valid target scope");
        ExpectSql(547,()=>RawAssignment(setup,a03,companyA,99),"Unknown or unpublished version rejected");
        ExpectSql(547,()=>Execute(setup,"INSERT dbo.RptAssignment(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TargetKind,TargetTemplateId,SystemKey,SystemVersionNo,ModifiedByUid,ModifiedUtc) VALUES(N'A','B',N'B:03','SA_INVOICE','S',NEWID(),'STANDARD',1,1,SYSUTCDATETIME())"),"Mixed custom/system target rejected");
        ExpectSql(547,()=>Execute(setup,"INSERT dbo.RptAssignment(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TargetKind,SystemKey,SystemVersionNo,ModifiedByUid,ModifiedUtc) VALUES(N'A','B',N'B:03','SA_INVOICE','S','MISSING',1,1,SYSUTCDATETIME())"),"Unknown protected system reference rejected");
        Execute(setup,"INSERT dbo.RptAssignment(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TargetKind,SystemKey,SystemVersionNo,ModifiedByUid,ModifiedUtc) VALUES(N'A','B',N'B:03','SA_INVOICE','S','STANDARD',1,1,SYSUTCDATETIME())");
        Check(Resolve(setup,a03)==(Guid.Empty,1),"Explicit protected assignment overrides company default");
        Check(Assign(open,a02,companyA,1,null),"Branch assignment may pin own company-scoped format");
        var incompatible = new Key("A","B","B:04",Invoice,Guid.NewGuid());
        CreateTemplate(setup,incompatible,"Incompatible fixture");
        Check(Publish(open,incompatible,CreateDraft(setup,incompatible,2,"{\"title\":\"future schema\"}"))==1,"Future field-schema fixture published");
        // Deliberate bad configuration bypasses application compatibility validation.
        RawAssignment(setup,incompatible,incompatible,1);
        try { _=Resolve(setup,incompatible); throw new Exception("Configured incompatible assignment was accepted or silently fell back."); }
        catch(InvalidOperationException ex) when(ex.Message.StartsWith("Configured target unavailable",StringComparison.Ordinal))
        { Check(true,"Incompatible configured branch pin fails closed instead of falling back to company"); }

        var next = CreateDraft(setup,companyA,1,"{\"title\":\"updated\"}",1);
        ExpectSql(547,()=>Publish(open,companyA,next,true),"Invalid audit rejects publication transaction");
        Check(VersionCount(setup,companyA)==1 && DraftVersion(setup,companyA).SequenceEqual(next),"Failed publish leaves prior history and exact draft CAS unchanged");
        Check(Publish(open,companyA,next)==2 && PinnedVersion(setup,companyA)==1,"Publishing v2 does not move pinned v1 default");
        // Restore copies immutable v1 into a NEW draft and publication; it does
        // not update v1 and does not automatically change assignment.
        Execute(setup,$"""
            INSERT dbo.RptTemplateDraft(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,BaseVersionNo,FieldSchemaVersion,LayoutBytes,LayoutHash,EditedByUid,EditedUtc)
            SELECT CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,VersionNo,FieldSchemaVersion,LayoutBytes,LayoutHash,1,SYSUTCDATETIME()
              FROM dbo.RptTemplateVersion WHERE {Owner} AND VersionNo=1
            """,null,companyA.Params());
        Check(Publish(open,companyA,DraftVersion(setup,companyA))==3 && originalHash.SequenceEqual(VersionHash(setup,companyA,1)) && originalHash.SequenceEqual(VersionHash(setup,companyA,3)) && PinnedVersion(setup,companyA)==1,"Restore v1 publishes v3, preserves immutable v1 and pinned default");

        var assignmentRv=AssignmentVersion(setup,companyA);
        ExpectSql(547,()=>Assign(open,companyA,companyA,2,assignmentRv,true),"Invalid assignment audit rejects transaction");
        Check(PinnedVersion(setup,companyA)==1 && AssignmentVersion(setup,companyA).SequenceEqual(assignmentRv),"Failed assignment preserves old pin and rowversion");
        var assignments = Race(()=>Assign(open,companyA,companyA,2,assignmentRv),()=>Assign(open,companyA,companyA,3,assignmentRv));
        var winner=assignments.Item1?2:3;
        Check(assignments.Item1!=assignments.Item2 && PinnedVersion(setup,companyA)==winner,"Actual competing assignment CAS: one winner, no lost update");
        Check(!Assign(open,companyA,companyA,1,assignmentRv) && PinnedVersion(setup,companyA)==winner,"Stale assignment cannot overwrite winning pin");
        Check(!Retire(open,companyA),"Referenced company template cannot retire while pinned");

        // Move the branch 02 default away from company template while its own
        // independent template is racing retirement. Both actions lock that
        // target template row first, then inspect/modify assignment state.
        var a02Rv=AssignmentVersion(setup,a02);
        var retireRace=Race(()=>Assign(open,a02,branch2,1,a02Rv),()=>Retire(open,branch2));
        Check(retireRace.Item1!=retireRace.Item2,"Assignment versus retirement race has one valid winner");
        Check(Count(setup,$"""
            SELECT COUNT(*) FROM dbo.RptAssignment a JOIN dbo.RptTemplate t ON a.CompanyCode=t.CompanyCode AND a.TargetScopeKind=t.ScopeKind
            AND a.TargetBranchScopeKey=t.BranchScopeKey AND a.ReportCode=t.ReportCode AND a.TargetTemplateId=t.TemplateId
            WHERE t.IsRetired=1
            """)==0,"No active default points to a retired template");
        Check(VersionCount(setup,branch2)==1,"Retirement never removes published history");
        Execute(setup,ddl);
        Check(manifest.SequenceEqual((byte[])Scalar(setup,"SELECT Fingerprint FROM dbo.ProofRptSchemaManifest WHERE VersionNo=1")) && VersionCount(setup,companyA)==3 && PinnedVersion(setup,companyA)==winner,"Idempotent rerun on populated store preserves published history and pin");
        Console.WriteLine("PASS: reporting storage candidate proof (not production DDL, actual ERP access or backup/restore acceptance).");
    }

    private static void CreateTemplate(SqlConnection db,Key key,string name)=>Execute(db,"""
        INSERT dbo.RptTemplate(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,TemplateName,IsRetired,Origin,CreatedByUid,CreatedUtc,ModifiedByUid,ModifiedUtc)
        VALUES(@company,@scope,@branch,@report,@id,@name,0,'CUSTOM',1,SYSUTCDATETIME(),1,SYSUTCDATETIME())
        """,null,key.Params(("@name",name)));

    private static byte[] CreateDraft(SqlConnection db,Key key,int schema,string layout,int? basis=null)
    {
        using var tx=db.BeginTransaction();
        if(!LockActive(db,tx,key)) throw new InvalidOperationException("Template unavailable for draft.");
        var bytes=Encoding.UTF8.GetBytes(layout);
        Execute(db,"""
            INSERT dbo.RptTemplateDraft(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,BaseVersionNo,FieldSchemaVersion,LayoutBytes,LayoutHash,EditedByUid,EditedUtc)
            VALUES(@company,@scope,@branch,@report,@id,@basis,@schema,@bytes,HASHBYTES('SHA2_256',@bytes),1,SYSUTCDATETIME())
            """,tx,key.Params(("@basis",basis),("@schema",schema),("@bytes",bytes)));
        var rv=(byte[])Scalar(db,$"SELECT RowVersion FROM dbo.RptTemplateDraft WHERE {Owner}",tx,key.Params());
        tx.Commit(); return rv;
    }
    private static byte[]? SaveDraft(SqlConnection db,Key key,byte[] expected,string text)
    {
        using var tx=db.BeginTransaction();
        if(!LockActive(db,tx,key)) return null;
        var result=Scalar(db,$"""
            UPDATE dbo.RptTemplateDraft SET LayoutBytes=@bytes,LayoutHash=HASHBYTES('SHA2_256',@bytes),EditedUtc=SYSUTCDATETIME()
            OUTPUT inserted.RowVersion WHERE {Owner} AND RowVersion=@expected
            """,tx,key.Params(("@bytes",Encoding.UTF8.GetBytes(text)),("@expected",expected)));
        tx.Commit();
        return result as byte[];
    }
    private static byte[] DraftVersion(SqlConnection db,Key key)=>(byte[])Scalar(db,$"SELECT RowVersion FROM dbo.RptTemplateDraft WHERE {Owner}",null,key.Params());
    private static int VersionCount(SqlConnection db,Key key)=>Count(db,$"SELECT COUNT(*) FROM dbo.RptTemplateVersion WHERE {Owner}",key.Params());
    private static byte[] VersionHash(SqlConnection db,Key key,int version)=>(byte[])Scalar(db,$"SELECT LayoutHash FROM dbo.RptTemplateVersion WHERE {Owner} AND VersionNo=@version",null,key.Params(("@version",version)));

    private static bool LockActive(SqlConnection db,SqlTransaction tx,Key key)=>
        Scalar(db,$"SELECT IsRetired FROM dbo.RptTemplate WITH(UPDLOCK,HOLDLOCK) WHERE {Owner}",tx,key.Params()) is false;

    private static int? Publish(Func<SqlConnection> open,Key key,byte[] expected,bool badAudit=false)
    {
        using var db=open(); using var tx=db.BeginTransaction();
        if(!LockActive(db,tx,key) || Count(db,$"SELECT COUNT(*) FROM dbo.RptTemplateDraft WHERE {Owner} AND RowVersion=@expected",key.Params(("@expected",expected)),tx)!=1) return null;
        var version=checked(1+Convert.ToInt32(Scalar(db,$"SELECT ISNULL(MAX(VersionNo),0) FROM dbo.RptTemplateVersion WHERE {Owner}",tx,key.Params())));
        if(Count(db,$"""
            INSERT dbo.RptTemplateVersion(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,VersionNo,FieldSchemaVersion,LayoutBytes,LayoutHash,PublishedByUid,PublishedUtc)
            SELECT CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TemplateId,@version,FieldSchemaVersion,LayoutBytes,LayoutHash,1,SYSUTCDATETIME()
            FROM dbo.RptTemplateDraft WHERE {Owner} AND RowVersion=@expected;
            SELECT @@ROWCOUNT;
            """,key.Params(("@version",version),("@expected",expected)),tx)!=1) return null;
        if(Count(db,$"DELETE FROM dbo.RptTemplateDraft WHERE {Owner} AND RowVersion=@expected; SELECT @@ROWCOUNT;",key.Params(("@expected",expected)),tx)!=1) return null;
        Audit(db,tx,key,key.Id,version,"PUBLISH",badAudit);
        tx.Commit(); return version;
    }

    private static void RawAssignment(SqlConnection db,Key scope,Key target,int version,SqlTransaction? tx=null)=>Execute(db,"""
        INSERT dbo.RptAssignment(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,TargetKind,TargetScopeKind,TargetBranchScopeKey,TargetTemplateId,TargetVersionNo,ModifiedByUid,ModifiedUtc)
        VALUES(@company,@scope,@branch,@report,'T',@targetScope,@targetBranch,@targetId,@version,1,SYSUTCDATETIME());
        """,tx,scope.Params(("@targetScope",target.Scope),("@targetBranch",target.Branch),("@targetId",target.Id),("@version",version)));
    private static bool Assign(Func<SqlConnection> open,Key scope,Key target,int version,byte[]? expected,bool badAudit=false)
    {
        // Server computes these keys; DB still has the composite FK and CHECK.
        if(scope.Company!=target.Company || scope.Report!=target.Report) return false;
        using var db=open(); using var tx=db.BeginTransaction();
        if(!LockActive(db,tx,target)) return false;
        if(expected is null) RawAssignment(db,scope,target,version,tx);
        else if(Count(db,$"""
            UPDATE dbo.RptAssignment SET TargetKind='T',TargetScopeKind=@targetScope,TargetBranchScopeKey=@targetBranch,
                TargetTemplateId=@targetId,TargetVersionNo=@version,SystemKey=NULL,SystemVersionNo=NULL,ModifiedByUid=1,ModifiedUtc=SYSUTCDATETIME()
                WHERE {AssignmentOwner} AND RowVersion=@expected; SELECT @@ROWCOUNT;
            """,scope.Params(("@expected",expected),("@targetScope",target.Scope),("@targetBranch",target.Branch),("@targetId",target.Id),("@version",version)),tx)!=1) return false;
        Audit(db,tx,scope,target.Id,version,"ASSIGN",badAudit);
        tx.Commit(); return true;
    }
    private static bool Retire(Func<SqlConnection> open,Key key)
    {
        using var db=open(); using var tx=db.BeginTransaction();
        if(!LockActive(db,tx,key)) return false;
        if(Count(db,"SELECT COUNT(*) FROM dbo.RptAssignment WHERE CompanyCode=@company AND TargetScopeKind=@scope AND TargetBranchScopeKey=@branch AND ReportCode=@report AND TargetTemplateId=@id",key.Params(),tx)!=0) return false;
        Execute(db,$"UPDATE dbo.RptTemplate SET IsRetired=1,ModifiedByUid=1,ModifiedUtc=SYSUTCDATETIME() WHERE {Owner}",tx,key.Params());
        Audit(db,tx,key,key.Id,null,"RETIRE",false); tx.Commit(); return true;
    }
    private static (Guid,int) Resolve(SqlConnection db,Key scope)
    {
        // Initial live-only policy: absence falls through branch > company >
        // embedded protected default. Incompatible configured targets fail closed.
        using var cmd=Command(db,"""
            SELECT TOP(1) a.TargetKind,a.TargetTemplateId,a.TargetVersionNo,a.SystemKey,a.SystemVersionNo,t.IsRetired,v.FieldSchemaVersion,s.FieldSchemaVersion,s.LayoutHash
              FROM dbo.RptAssignment a
              LEFT JOIN dbo.RptTemplate t ON a.CompanyCode=t.CompanyCode AND a.TargetScopeKind=t.ScopeKind AND a.TargetBranchScopeKey=t.BranchScopeKey AND a.ReportCode=t.ReportCode AND a.TargetTemplateId=t.TemplateId
              LEFT JOIN dbo.RptTemplateVersion v ON t.CompanyCode=v.CompanyCode AND t.ScopeKind=v.ScopeKind AND t.BranchScopeKey=v.BranchScopeKey AND t.ReportCode=v.ReportCode AND t.TemplateId=v.TemplateId AND a.TargetVersionNo=v.VersionNo
              LEFT JOIN dbo.RptSystemVersion s ON a.ReportCode=s.ReportCode AND a.SystemKey=s.SystemKey AND a.SystemVersionNo=s.VersionNo
              WHERE a.CompanyCode=@company AND a.ReportCode=@report AND ((a.ScopeKind=@scope AND a.BranchScopeKey=@branch) OR (a.ScopeKind='C' AND a.BranchScopeKey=N'C:'))
              ORDER BY CASE WHEN a.ScopeKind=@scope AND a.BranchScopeKey=@branch THEN 0 ELSE 1 END
            """,null,scope.Params());
        using var rows=cmd.ExecuteReader();
        if(!rows.Read())
        {
            rows.Close();
            if(Scalar(db,"SELECT LayoutHash FROM dbo.RptSystemVersion WHERE ReportCode=@report AND SystemKey='STANDARD' AND VersionNo=1 AND FieldSchemaVersion=1",null,scope.Params()) is byte[] hash && hash.SequenceEqual(SHA256.HashData(new byte[]{1}))) return (Guid.Empty,1);
            throw new InvalidOperationException("Protected fixture default unavailable.");
        }
        if(rows.GetString(0)=="S" && rows.GetString(3)=="STANDARD" && rows.GetInt32(4)==1 && !rows.IsDBNull(7) && rows.GetInt32(7)==1 && ((byte[])rows.GetValue(8)).SequenceEqual(SHA256.HashData(new byte[]{1}))) return (Guid.Empty,1);
        if(rows.GetString(0)=="T" && !rows.IsDBNull(5) && !rows.GetBoolean(5) && !rows.IsDBNull(6) && rows.GetInt32(6)==1) return (rows.GetGuid(1),rows.GetInt32(2));
        throw new InvalidOperationException("Configured target unavailable or incompatible; no silent fallback.");
    }
    private static byte[] AssignmentVersion(SqlConnection db,Key scope)=>(byte[])Scalar(db,$"SELECT RowVersion FROM dbo.RptAssignment WHERE {AssignmentOwner}",null,scope.Params());
    private static int PinnedVersion(SqlConnection db,Key scope)=>Count(db,$"SELECT TargetVersionNo FROM dbo.RptAssignment WHERE {AssignmentOwner}",scope.Params());
    private static void Audit(SqlConnection db,SqlTransaction tx,Key scope,Guid id,int? version,string action,bool bad)=>Execute(db,"""
        INSERT dbo.RptExecutionLog(CompanyCode,ScopeKind,BranchScopeKey,ReportCode,SubjectUid,ActionCode,Outcome,ReasonCode,TemplateId,VersionNo,CorrelationId,OccurredUtc)
        VALUES(@company,@scope,@branch,@report,1,@action,@outcome,'OK',@auditId,@version,NEWID(),SYSUTCDATETIME());
        """,tx,scope.Params(("@action",action),("@outcome",bad?"INVALID":"SUCCESS"),("@auditId",id),("@version",version)));

    private static (T,T) Race<T>(Func<T> first,Func<T> second)
    {
        using var barrier=new Barrier(2);
        Task<T> Start(Func<T> action)=>Task.Factory.StartNew(()=>
        {
            if(!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Concurrency proof barrier timed out.");
            return action();
        },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        var a=Start(first); var b=Start(second);
        Task.WaitAll(a,b); return (a.Result,b.Result);
    }
    private static SqlCommand Command(SqlConnection db,string sql,SqlTransaction? tx,params (string,object?)[] parameters)
    {
        var cmd=new SqlCommand(sql,db,tx){CommandTimeout=30};
        foreach(var (name,value) in parameters)
        {
            if(value is null) cmd.Parameters.AddWithValue(name,DBNull.Value);
            else if(value is byte[] bytes) cmd.Parameters.Add(name,SqlDbType.VarBinary,bytes.Length>8000?-1:Math.Max(1,bytes.Length)).Value=bytes;
            else cmd.Parameters.AddWithValue(name,value);
        }
        return cmd;
    }
    private static void Execute(SqlConnection db,string sql,SqlTransaction? tx=null,params (string,object?)[] args) {using var cmd=Command(db,sql,tx,args); _=cmd.ExecuteNonQuery();}
    private static object Scalar(SqlConnection db,string sql,SqlTransaction? tx=null,params (string,object?)[] args) {using var cmd=Command(db,sql,tx,args);return cmd.ExecuteScalar()??DBNull.Value;}
    private static int Count(SqlConnection db,string sql,(string,object?)[]? args=null,SqlTransaction? tx=null)=>Convert.ToInt32(Scalar(db,sql,tx,args??[]));
    private static void Check(bool condition,string message) {if(!condition) throw new InvalidOperationException("FAIL: "+message); Console.WriteLine("PASS: "+message);}
    private static void ExpectSql(int number,Action action,string message) {try{action();}catch(SqlException ex) when(ex.Number==number){Check(true,message);return;} Check(false,message);}
}
