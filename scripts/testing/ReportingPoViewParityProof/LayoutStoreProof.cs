using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ErpWeb.Core.Reporting;
using ErpWeb.Model.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

// Exercises the actual Core store only in the runner-owned scratch database.
// Actors/preview confirmations here are synthetic; no ERP auth or rendering is
// claimed by these persistence and transaction tests.
internal static class LayoutStoreProof
{
    public static void CheckEnvelope()
    {
        var digest = SHA256.HashData("contract"u8);
        Require(new ReportLayoutPayload(1,"{\"profile\":1}",digest).CheckedCopy().Hash.Length == 32,"bounded object envelope");
        foreach (var json in new[] { "[]", "null", "{\"a\":1,\"a\":2}", "{\"x\":{\"n\":1,\"n\":2}}", "{", "{\"x\":"+new string('[',33)+"0"+new string(']',33)+"}" })
        {
            try { _ = new ReportLayoutPayload(1,json,digest).CheckedCopy(); }
            catch(ReportLayoutStoreException ex) when(ex.Failure==ReportLayoutStoreFailure.Invalid) { continue; }
            throw new InvalidOperationException("Invalid envelope accepted.");
        }
        Console.WriteLine("PASS: version-store envelope size/depth/object/duplicate-key checks (not typed layout validation).");
    }

    public static async Task RunAsync(SqlConnection scratchConnection, IDbContextFactory<AppDbContext> factory, string output)
    {
        Require(System.Text.RegularExpressions.Regex.IsMatch(scratchConnection.Database,"^RptPoPhase0_[0-9a-f]{32}$"),"disposable database identity");
        var enabled = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
            [ReportLayoutPolicy.LayoutsFeatureKey]="true", [ReportLayoutPolicy.DesignerFeatureKey]="true" }).Build();
        var store = new ReportLayoutStore(factory,enabled);
        var disabled = new ReportLayoutStore(factory,new ConfigurationBuilder().Build());
        var checks = new List<string>();
        var owner = new ReportLayoutWriteScope(new(101,"synthetic","CP1","HQ"),false);
        var manager = new ReportLayoutWriteScope(new(102,"manager","CP1","HQ"),false);
        var foreignBranch = new ReportLayoutWriteScope(new(101,"synthetic","CP1","OTHER"),false);
        var foreignCompany = new ReportLayoutWriteScope(new(101,"synthetic","CP2","HQ"),false);
        var company = owner with { CompanyScope=true };
        var target = new ReportLayoutTarget(ReportModules.Procurement,ReportDocTypes.PurchaseOrder);
        var invoice = new ReportLayoutTarget(ReportModules.Sales,ReportDocTypes.Invoice);
        var digest=SHA256.HashData("synthetic contract"u8);
        var seedHash=SHA256.HashData("synthetic file"u8);
        ReportLayoutPayload Payload(int count) => new(1,JsonSerializer.Serialize(new { profile=count }),digest);
        ReportLayoutCopy Copy(string name) => new(Guid.NewGuid(),Guid.NewGuid(),null,name,new("Standard","Synthetic/PO",seedHash,Payload(1)),null,null);
        ReportLayoutCopy Parent(ReportLayoutWriteResult result,string? newName,Guid? family,bool restore=false) =>
            new(Guid.NewGuid(),Guid.NewGuid(),family,newName,null,new(result.VersionId,result.RowVersion,result.LayoutHash,restore),null);
        ReportLayoutMutation Save(ReportLayoutWriteResult current, int value, bool publish=false) {
            var payload=Payload(value);
            return new(Guid.NewGuid(),Guid.NewGuid(),current.VersionId,current.RowVersion,publish?ReportLayoutMutationKind.SavePublish:ReportLayoutMutationKind.Save,
                payload,new(current.VersionId,current.RowVersion,payload.Hash,payload.ContractHash),"Synthetic test");
        }
        ReportLayoutMutation State(ReportLayoutWriteResult current,ReportLayoutMutationKind kind) =>
            new(Guid.NewGuid(),Guid.NewGuid(),current.VersionId,current.RowVersion,kind,null,
                kind==ReportLayoutMutationKind.Publish?new(current.VersionId,current.RowVersion,current.LayoutHash,digest):null);

        var create = Copy("Store proof");
        await Deny(() => disabled.CopyAsync(owner,target,create),ReportLayoutStoreFailure.Disabled,"default-off store");
        var d1=await store.CopyAsync(owner,target,create);
        Require(d1.State=="D" && d1.VersionNo==1 && !d1.Replayed,"create draft"); checks.Add("create draft and audit");
        var same=await store.CopyAsync(owner,target,create with { CorrelationId=Guid.NewGuid() });
        Require(same.Replayed && Same(d1,same),"replay same original result"); checks.Add("copy replay");
        await Deny(() => store.CopyAsync(owner,target,create with { NewFamilyName="Different" }),ReportLayoutStoreFailure.Conflict,"operation changed request");
        await Deny(() => store.MutateAsync(foreignBranch,target,Save(d1,2)),ReportLayoutStoreFailure.NotFound,"cross-branch version access");
        await Deny(() => store.MutateAsync(foreignCompany,target,Save(d1,2)),ReportLayoutStoreFailure.NotFound,"cross-company version access");
        await Deny(() => store.MutateAsync(owner,invoice,Save(d1,2)),ReportLayoutStoreFailure.NotFound,"cross-target version access");
        await Deny(() => store.MutateAsync(manager,target,Save(d1,2)),ReportLayoutStoreFailure.NotFound,"other owner draft denied");

        var concurrentName=Copy("Concurrent name");
        var nameResults=await Task.WhenAll(Try(() => store.CopyAsync(owner,target,concurrentName)),Try(() => store.CopyAsync(owner,target,Copy("CONCURRENT NAME"))));
        Require(nameResults.Count(x=>x.Result is not null)==1 && nameResults.Count(x=>x.Failure==ReportLayoutStoreFailure.Conflict)==1,"concurrent duplicate names"); checks.Add("concurrent case-insensitive name uniqueness");
        var firstSave=Save(d1,2); var secondSave=Save(d1,3);
        var saveResults=await Task.WhenAll(Try(() => store.MutateAsync(owner,target,firstSave)),Try(() => store.MutateAsync(owner,target,secondSave)));
        Require(saveResults.Count(x=>x.Result is not null)==1 && saveResults.Count(x=>x.Failure==ReportLayoutStoreFailure.Conflict)==1,"concurrent rowversion CAS");
        var winIndex=saveResults[0].Result is not null?0:1;
        var saved=saveResults[winIndex].Result!;
        var winning=winIndex==0?firstSave:secondSave;
        checks.Add("concurrent saves with same rowversion: exactly one succeeds");
        await Deny(() => store.MutateAsync(owner,target,Save(d1,4)),ReportLayoutStoreFailure.Conflict,"stale draft rejected");
        var wrong=Save(saved,4);
        await Deny(() => store.MutateAsync(owner,target,wrong with { Confirmation=wrong.Confirmation! with { LayoutHash=Payload(99).Hash } }),ReportLayoutStoreFailure.Invalid,"preview hash mismatch");

        // Deliberately fail the real audit INSERT after the version UPDATE, then
        // prove exact same expected rowversion succeeds when the fault is removed.
        var fault=Save(saved,5);
        await Execute($"""
            CREATE TRIGGER dbo.TR_LayoutStoreProof_FailAudit ON dbo.AdReportLayoutEvent AFTER INSERT AS
            BEGIN SET NOCOUNT ON;
              IF EXISTS(SELECT 1 FROM inserted WHERE CorrelationId='{fault.CorrelationId:D}') THROW 51700,'synthetic fault',1;
            END;
            """);
        try
        {
            try { await store.MutateAsync(owner,target,fault); throw new InvalidOperationException("Audit fault unexpectedly committed."); }
            catch(SqlException ex) when(ex.Errors.Cast<SqlError>().Any(e=>e.Number==51700)) { }
        }
        finally { await Execute("DROP TRIGGER dbo.TR_LayoutStoreProof_FailAudit;"); }
        var afterFault=await store.MutateAsync(owner,target,fault);
        Require(!afterFault.Replayed && afterFault.State=="D","failed audit rolled back exact version and operation"); checks.Add("real store audit failure atomic rollback");
        var oldReplay=await store.MutateAsync(owner,target,winning);
        Require(oldReplay.Replayed && Same(saved,oldReplay),"old idempotent replay returns historical token after later save"); checks.Add("historical replay after later change");

        var publish=State(afterFault,ReportLayoutMutationKind.Publish);
        var publishRace=await Task.WhenAll(Try(() => store.MutateAsync(owner,target,publish)),Try(() => store.MutateAsync(owner,target,State(afterFault,ReportLayoutMutationKind.Publish))));
        Require(publishRace.Count(x=>x.Result is not null)==1 && publishRace.Count(x=>x.Failure==ReportLayoutStoreFailure.Conflict)==1,"concurrent publishers");
        var p1=publishRace.Single(x=>x.Result is not null).Result!;
        Require(p1.State=="P" && p1.LayoutHash.SequenceEqual(afterFault.LayoutHash),"published preserves exact layout hash"); checks.Add("concurrent publication and exact hash");
        await Deny(() => store.MutateAsync(owner,target,Save(p1,6)),ReportLayoutStoreFailure.Conflict,"published overwrite denied");
        var cloned=await store.CopyAsync(owner,target,Parent(p1,null,p1.LayoutId));
        Require(cloned.VersionNo==2 && cloned.VersionId!=p1.VersionId && cloned.LayoutHash.SequenceEqual(p1.LayoutHash),"copy creates new version"); checks.Add("new draft preserves published source");
        await Deny(() => store.CopyAsync(foreignBranch,target,Parent(p1,"Forbidden branch clone",null)),ReportLayoutStoreFailure.NotFound,"cross-branch parent denied");
        await Deny(() => store.CopyAsync(company,target,Parent(p1,"Forbidden widening",null)),ReportLayoutStoreFailure.NotFound,"branch-to-company widening denied");
        var p2=await store.MutateAsync(owner,target,Save(cloned,6,publish:true));
        Require(p2.State=="P" && !p2.LayoutHash.SequenceEqual(p1.LayoutHash),"save and publish next version"); checks.Add("save-and-publish distinct version");
        var r1=await store.MutateAsync(manager,target,State(p1,ReportLayoutMutationKind.Retire));
        Require(r1.State=="R" && r1.LayoutHash.SequenceEqual(p1.LayoutHash),"retire preserves immutable hash"); checks.Add("retirement preserves content");
        await Deny(() => store.CopyAsync(owner,target,Parent(r1,null,r1.LayoutId)),ReportLayoutStoreFailure.Conflict,"retired source requires explicit restore");
        var restore=await store.CopyAsync(owner,target,Parent(r1,null,r1.LayoutId,true));
        Require(restore.VersionNo==3 && restore.State=="D" && restore.LayoutHash.SequenceEqual(p1.LayoutHash),"restore as new draft"); checks.Add("restore creates version 3");
        var discarded=await store.MutateAsync(owner,target,State(restore,ReportLayoutMutationKind.Discard));
        Require(discarded.State=="X", "discard draft"); checks.Add("discard retains version history");

        var companyDraft=await store.CopyAsync(company,target,Copy("Company source"));
        var companyPublished=await store.MutateAsync(company,target,State(companyDraft,ReportLayoutMutationKind.Publish));
        var narrowed=await store.CopyAsync(foreignBranch,target,Parent(companyPublished,"Narrowed company copy",null));
        Require(narrowed.State=="D" && narrowed.LayoutHash.SequenceEqual(companyPublished.LayoutHash),"company source may narrow to branch"); checks.Add("company-to-branch copy");
        // Same name and same UID in another company are independent, never share data.
        var company2=await store.CopyAsync(foreignCompany,target,create);
        Require(company2.VersionId!=d1.VersionId && company2.VersionNo==1, "same operation GUID different company independent"); checks.Add("company-isolated operation and name");

        // Verify durable history rather than trusting only returned DTOs.
        await using(var command=scratchConnection.CreateCommand())
        {
            command.CommandText="""
                SELECT COUNT(*),COUNT(CASE WHEN State='P' THEN 1 END),COUNT(CASE WHEN State='R' THEN 1 END),COUNT(CASE WHEN State='X' THEN 1 END)
                FROM dbo.AdReportLayoutVersion WHERE CompanyCode=N'CP1' AND LayoutId=@id;
                """;
            command.Parameters.Add("@id",System.Data.SqlDbType.UniqueIdentifier).Value=p1.LayoutId;
            await using var reader=await command.ExecuteReaderAsync();
            Require(await reader.ReadAsync() && reader.GetInt32(0)==3 && reader.GetInt32(1)==1 && reader.GetInt32(2)==1 && reader.GetInt32(3)==1,"durable original/version states");
        }
        checks.Add("durable complete version history");
        File.WriteAllText(Path.Combine(output,"layout-store.json"),JsonSerializer.Serialize(new { scope="actual internal store, synthetic actor and envelope, no production auth/render",checks },new JsonSerializerOptions { WriteIndented=true }));
        Console.WriteLine($"PASS: {checks.Count} real SQL version-store checks.");

        async Task Deny(Func<Task<ReportLayoutWriteResult>> call,ReportLayoutStoreFailure expected,string name)
        { var outcome=await Try(call); Require(outcome.Failure==expected && outcome.Result is null,name); checks.Add(name); }
        async Task Execute(string sql) { await using var cmd=scratchConnection.CreateCommand(); cmd.CommandText=sql; await cmd.ExecuteNonQueryAsync(); }
    }
    private static bool Same(ReportLayoutWriteResult left, ReportLayoutWriteResult right) => left.LayoutId==right.LayoutId && left.VersionId==right.VersionId && left.VersionNo==right.VersionNo && left.State==right.State && left.LayoutHash.SequenceEqual(right.LayoutHash) && left.RowVersion.SequenceEqual(right.RowVersion);
    private static async Task<(ReportLayoutWriteResult? Result,ReportLayoutStoreFailure? Failure)> Try(Func<Task<ReportLayoutWriteResult>> call)
    { try { return (await call(),null); } catch(ReportLayoutStoreException e) { return (null,e.Failure); } }
    private static void Require(bool condition,string message) { if(!condition) throw new InvalidOperationException("Layout store proof assertion failed: "+message); }
}
