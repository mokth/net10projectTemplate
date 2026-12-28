using System.Text;
using System.Xml.Linq;


using ReportingDesignerHandoffProof;

var count=0;
void Test(string name,Action action)
{
    action();count++;Console.WriteLine($"PASS {count:D2}: {name}");
}
static void Check(bool value,string message="Assertion failed") { if(!value)throw new InvalidOperationException(message); }
static void Refuse(Action action)
{
    try{action();}catch(Exception e)when(e is ProofRejectedException or ProofConflictException){return;}
    throw new InvalidOperationException("Expected fail-closed rejection or CAS conflict");
}
static void Unchanged(Scenario s) { Check(s.Store.Saves==0&&s.Store.Audits==0); Check(s.Store.Bytes(s.Login,s.Report,s.Template).SequenceEqual(s.Original)); }
static QuarantineReceipt Stage(Scenario s,WorkerLaunch launch,byte[]? bytes=null)
{
    bytes??=s.Edited;return s.Broker.Quarantine(launch.Ticket,bytes,DesignerHandoff.Hash(bytes));
}
static byte[] Alter(byte[] bytes,Action<XDocument> change)
{
    var doc=XDocument.Load(new MemoryStream(bytes, writable:false));change(doc);return Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting));
}

foreach(var code in new[]{ProofReportCodes.Invoice,ProofReportCodes.PurchaseOrder})
    Test($"{code}: worker output quarantined then explicit exact draft save; original protected bytes unchanged",()=>
    {
        var s=new Scenario(code);var l=s.Open();
        Check(l.Report==code&&l.LayoutBytes.SequenceEqual(s.Original)&&l.ExpiresUtc>s.Clock.GetUtcNow());
        var r=Stage(s,l);Unchanged(s);Check(r.Hash==DesignerHandoff.Hash(s.Edited)&&r.ByteCount==s.Edited.Length&&r.LabelCount>0);
        Check(s.Broker.ConfirmDraft(s.Login,r)=="0000000000000002");
        Check(s.Store.Saves==1&&s.Store.Audits==1&&s.Store.Bytes(s.Login,code,s.Template).SequenceEqual(s.Edited));
        Check(ProofLayoutValidator.ReadCurrentSeed(code).SequenceEqual(s.Original));
        Check(s.Broker.ActiveCount==0);
    });

Test("worker cannot write prior to user confirmation",()=>{var s=new Scenario();var l=s.Open();_=Stage(s,l);Unchanged(s);});
Test("worker launch copy cannot mutate saved draft",()=>{var s=new Scenario();var l=s.Open();l.LayoutBytes[0]^=1;Unchanged(s);});
Test("post-quarantine input mutation cannot alter committed bytes",()=>{var s=new Scenario();var l=s.Open();var copy=s.Edited.ToArray();var r=Stage(s,l,copy);Array.Fill(copy,(byte)0);s.Broker.ConfirmDraft(s.Login,r);Check(s.Store.Bytes(s.Login,s.Report,s.Template).SequenceEqual(s.Edited));});
Test("second worker output is refused while exactly one candidate remains",()=>{var s=new Scenario();var l=s.Open();var r=Stage(s,l);Refuse(()=>Stage(s,l));Unchanged(s);s.Broker.ConfirmDraft(s.Login,r);Check(s.Store.Saves==1);});
Test("wrong worker instance cannot use lease",()=>{var s=new Scenario();var l=s.Open();Refuse(()=>s.Broker.Quarantine(l.Ticket with{WorkerInstance=Guid.NewGuid()},s.Edited,DesignerHandoff.Hash(s.Edited)));Unchanged(s);Stage(s,l);});
Test("wrong capability cannot use lease",()=>{var s=new Scenario();var l=s.Open();Refuse(()=>s.Broker.Quarantine(l.Ticket with{Secret=new string('0',64)},s.Edited,DesignerHandoff.Hash(s.Edited)));Unchanged(s);Stage(s,l);});
Test("another lease capability cannot cross worker boundaries",()=>{var s=new Scenario();var l=s.Open();var other=s.Store.AddLogin(s.Login.Actor);var b=s.Broker.Open(other,s.Selection);Refuse(()=>s.Broker.Quarantine(l.Ticket with{Secret=b.Ticket.Secret,WorkerInstance=b.Ticket.WorkerInstance},s.Edited,DesignerHandoff.Hash(s.Edited)));Unchanged(s);});
Test("unknown lease refused",()=>{var s=new Scenario();var l=s.Open();Refuse(()=>s.Broker.Quarantine(l.Ticket with{LeaseId=Guid.NewGuid()},s.Edited,DesignerHandoff.Hash(s.Edited)));Unchanged(s);});
Test("wrong candidate receipt cannot confirm",()=>{var s=new Scenario();var r=Stage(s,s.Open());Refuse(()=>s.Broker.ConfirmDraft(s.Login,r with{CandidateId=Guid.NewGuid()}));Unchanged(s);});
Test("wrong candidate hash cannot confirm",()=>{var s=new Scenario();var r=Stage(s,s.Open());Refuse(()=>s.Broker.ConfirmDraft(s.Login,r with{Hash=new string('0',64)}));Unchanged(s);});
Test("altered candidate summary cannot confirm",()=>{var s=new Scenario();var r=Stage(s,s.Open());Refuse(()=>s.Broker.ConfirmDraft(s.Login,r with{LabelCount=r.LabelCount+1}));Refuse(()=>s.Broker.ConfirmDraft(s.Login,r with{ByteCount=r.ByteCount+1}));Unchanged(s);});
Test("worker capability is redacted from diagnostic formatting",()=>{var s=new Scenario();var l=s.Open();Check(!l.Ticket.ToString().Contains(l.Ticket.Secret,StringComparison.Ordinal)&&!l.ToString().Contains(l.Ticket.Secret,StringComparison.Ordinal));});
Test("same UID and scope in another login cannot confirm",()=>{var s=new Scenario();var r=Stage(s,s.Open());var other=s.Store.AddLogin(s.Login.Actor);Refuse(()=>s.Broker.ConfirmDraft(other,r));Unchanged(s);});
Test("cross-company login cannot confirm even with receipt",()=>{var s=new Scenario();var r=Stage(s,s.Open());var other=s.Store.AddLogin(new(s.Login.Actor.Uid,ProofReportScope.Branch("OTHER","HQ")));Refuse(()=>s.Broker.ConfirmDraft(other,r));Unchanged(s);});
Test("cross-branch login cannot confirm",()=>{var s=new Scenario();var r=Stage(s,s.Open());var other=s.Store.AddLogin(new(s.Login.Actor.Uid,ProofReportScope.Branch("DEMO","B2")));Refuse(()=>s.Broker.ConfirmDraft(other,r));Unchanged(s);});
Test("another UID in same scope cannot confirm",()=>{var s=new Scenario();var r=Stage(s,s.Open());var other=s.Store.AddLogin(new(999,s.Login.Actor.Scope));Refuse(()=>s.Broker.ConfirmDraft(other,r));Unchanged(s);});
Test("replayed confirmation and worker output after success denied",()=>{var s=new Scenario();var l=s.Open();var r=Stage(s,l);s.Broker.ConfirmDraft(s.Login,r);Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Refuse(()=>Stage(s,l));Check(s.Store.Saves==1&&s.Store.Audits==1);});

Test("unknown report denied before worker creation",()=>{var s=new Scenario();Refuse(()=>s.Broker.Open(s.Login,s.Selection with{Report="OTHER"}));Check(s.Broker.ActiveCount==0);});
Test("different valid report cannot open selected invoice draft",()=>{var s=new Scenario();Refuse(()=>s.Broker.Open(s.Login,s.Selection with{Report=ProofReportCodes.PurchaseOrder}));Unchanged(s);});
Test("missing template denied",()=>{var s=new Scenario();Refuse(()=>s.Broker.Open(s.Login,s.Selection with{TemplateId=Guid.NewGuid()}));Unchanged(s);});
Test("cross-company draft lookup denied",()=>{var s=new Scenario();var other=s.Store.AddLogin(new(s.Login.Actor.Uid,ProofReportScope.Branch("OTHER","HQ")));Refuse(()=>s.Broker.Open(other,s.Selection));Unchanged(s);});
Test("cross-branch draft lookup denied",()=>{var s=new Scenario();var other=s.Store.AddLogin(new(s.Login.Actor.Uid,ProofReportScope.Branch("DEMO","B2")));Refuse(()=>s.Broker.Open(other,s.Selection));Unchanged(s);});
Test("company draft requires explicit company grant and cannot be confirmed by branch",()=>
{
    var s=new Scenario();var company=s.Store.AddLogin(new(1,ProofReportScope.CompanyWide("DEMO")),company:false);
    s.Store.Seed(company.Actor.Scope,s.Report,s.Template,s.Original);Refuse(()=>s.Broker.Open(company,s.Selection));
    s.Store.SetCompany(company.AuthenticationSession,true);var l=s.Broker.Open(company,s.Selection);var r=Stage(s,l);
    Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Unchanged(s);s.Broker.ConfirmDraft(company,r);
    Check(s.Store.Bytes(company,s.Report,s.Template).SequenceEqual(s.Edited));Check(s.Store.Bytes(s.Login,s.Report,s.Template).SequenceEqual(s.Original));
});
Test("company-wide lease still binds originating login branch",()=>
{
    var s=new Scenario();var company=s.Store.AddLogin(new(1,ProofReportScope.CompanyWide("DEMO")));
    s.Store.Seed(company.Actor.Scope,s.Report,s.Template,s.Original);var r=Stage(s,s.Broker.Open(company,s.Selection));
    var newBranch=ProofReportScope.Branch("DEMO","B2");s.Store.SwitchBranch(company.AuthenticationSession,newBranch);
    Refuse(()=>s.Broker.ConfirmDraft(company with{LoginBranch=newBranch},r));
    Refuse(()=>s.Broker.ConfirmDraft(company,r));Check(s.Store.Saves==0&&s.Broker.ActiveCount==0);
});
Test("forged actor on known authentication session refused",()=>{var s=new Scenario();Refuse(()=>s.Broker.Open(s.Login with{Actor=new(100,s.Login.Actor.Scope)},s.Selection));Unchanged(s);});
Test("invalid rowversion format refused",()=>{var s=new Scenario();Refuse(()=>s.Broker.Open(s.Login,s.Selection with{RowVersion="invalid"}));Unchanged(s);});
Test("stale rowversion denied at open",()=>{var s=new Scenario();s.Store.ExternalChange(s.Login,s.Report,s.Template,s.Edited);Refuse(()=>s.Open());Check(s.Store.Saves==0);});
Test("wrong baseline hash denied at open",()=>{var s=new Scenario();Refuse(()=>s.Broker.Open(s.Login,s.Selection with{Hash=new string('0',64)}));Unchanged(s);});
Test("tampered draft bytes detected before worker start",()=>{var s=new Scenario();s.Store.CorruptReturnedBytes=true;Refuse(()=>s.Open());Check(s.Broker.ActiveCount==0);});
Test("wrong owner returned by gateway denied",()=>{var s=new Scenario();s.Store.WrongReturnedOwner=true;Refuse(()=>s.Open());Check(s.Broker.ActiveCount==0);});
Test("manage permission required at open",()=>{var s=new Scenario();s.Store.SetManage(s.Login.AuthenticationSession,false);Refuse(()=>s.Open());Check(s.Store.Saves==0);});
Test("view permission required at open",()=>{var s=new Scenario();s.Store.SetView(s.Login.AuthenticationSession,false);Refuse(()=>s.Open());Check(s.Store.Saves==0);});
Test("transaction ACCESS permission required even with manage grant",()=>{var s=new Scenario();s.Store.SetAccess(s.Login.AuthenticationSession,false);Refuse(()=>s.Open());Check(s.Store.Saves==0);});
Test("feature disabled prevents open",()=>{var s=new Scenario();s.Store.Feature=false;Refuse(()=>s.Open());Check(s.Store.Saves==0);});
Test("one worker per authentication session",()=>{var s=new Scenario();var l=s.Open();Refuse(()=>s.Open());Check(s.Broker.ActiveCount==1);s.Broker.Close(s.Login,l.Ticket.LeaseId);Check(s.Broker.ActiveCount==0);});
Test("bounded leases, expiry sweeps and makes capacity available",()=>
{
    var s=new Scenario();for(var i=0;i<DesignerHandoff.MaxActiveLeases;i++)s.Broker.Open(s.Store.AddLogin(s.Login.Actor),s.Selection);
    Refuse(()=>s.Open());Check(s.Broker.ActiveCount==DesignerHandoff.MaxActiveLeases);s.Clock.Advance(DesignerHandoff.LeaseLifetime);Check(s.Broker.ActiveCount==0);s.Open();
});
Test("expired worker output refused",()=>{var s=new Scenario();var l=s.Open();s.Clock.Advance(DesignerHandoff.LeaseLifetime);Refuse(()=>Stage(s,l));Unchanged(s);});
Test("expired quarantined confirmation refused",()=>{var s=new Scenario();var r=Stage(s,s.Open());s.Clock.Advance(DesignerHandoff.LeaseLifetime);Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Unchanged(s);});
Test("backward wall clock cannot extend the monotonic lease",()=>{var s=new Scenario();var l=s.Open();s.Clock.RollBackWallClock(TimeSpan.FromHours(1));s.Clock.Advance(DesignerHandoff.LeaseLifetime);Refuse(()=>Stage(s,l));Unchanged(s);});
Test("logout revokes active worker and prevents reopening",()=>{var s=new Scenario();var l=s.Open();s.Store.Logout(s.Login.AuthenticationSession);s.Broker.RevokeLogin(s.Login.AuthenticationSession);Refuse(()=>Stage(s,l));Refuse(()=>s.Open());Check(s.Store.Saves==0);});
Test("logout revokes quarantined receipt",()=>{var s=new Scenario();var r=Stage(s,s.Open());s.Store.Logout(s.Login.AuthenticationSession);s.Broker.RevokeLogin(s.Login.AuthenticationSession);Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Check(s.Store.Saves==0);});
Test("permission lost before worker handoff",()=>{var s=new Scenario();var l=s.Open();s.Store.SetManage(s.Login.AuthenticationSession,false);Refuse(()=>Stage(s,l));Check(s.Broker.ActiveCount==0&&s.Store.Saves==0);});
Test("permission lost before confirmation",()=>{var s=new Scenario();var r=Stage(s,s.Open());s.Store.SetManage(s.Login.AuthenticationSession,false);Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Check(s.Broker.ActiveCount==0&&s.Store.Saves==0);});
Test("permission lost immediately at save adapter boundary",()=>{var s=new Scenario();var r=Stage(s,s.Open());s.Store.RevokeAccessOnSave=true;Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Check(s.Store.Saves==0&&s.Broker.ActiveCount==0);});
Test("live login invalidated without receiving revoke event",()=>{var s=new Scenario();var r=Stage(s,s.Open());s.Store.Logout(s.Login.AuthenticationSession);Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Check(s.Store.Saves==0&&s.Broker.ActiveCount==0);});
Test("feature switched off after quarantine",()=>{var s=new Scenario();var r=Stage(s,s.Open());s.Store.Feature=false;Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Check(s.Store.Saves==0);});
Test("draft retired after opening",()=>{var s=new Scenario();var l=s.Open();s.Store.Retire(s.Login,s.Report,s.Template);Refuse(()=>Stage(s,l));Check(s.Store.Saves==0);});
Test("draft published/deleted after quarantine",()=>{var s=new Scenario();var r=Stage(s,s.Open());s.Store.DeleteDraft(s.Login,s.Report,s.Template);Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Check(s.Store.Saves==0);});
Test("stale CAS before quarantine",()=>{var s=new Scenario();var l=s.Open();s.Store.ExternalChange(s.Login,s.Report,s.Template,s.Edited);Refuse(()=>Stage(s,l));Check(s.Store.Saves==0);});
Test("stale CAS after quarantine preserves concurrent draft",()=>{var s=new Scenario();var r=Stage(s,s.Open());s.Store.ExternalChange(s.Login,s.Report,s.Template,s.Original);Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Unchanged(s);});
Test("concurrent sessions compete on exact rowversion; one save only",()=>
{
    var s=new Scenario();var other=s.Store.AddLogin(s.Login.Actor);var a=Stage(s,s.Open());var b=Stage(s,s.Broker.Open(other,s.Selection));
    s.Broker.ConfirmDraft(s.Login,a);Refuse(()=>s.Broker.ConfirmDraft(other,b));Check(s.Store.Saves==1&&s.Store.Audits==1);
});
Test("concurrent confirmation of same receipt permits at most one save",()=>
{
    var s=new Scenario();var r=Stage(s,s.Open());bool Try(){try{s.Broker.ConfirmDraft(s.Login,r);return true;}catch(ProofRejectedException){return false;}}
    var results=Task.WhenAll(Task.Run(Try),Task.Run(Try)).GetAwaiter().GetResult();Check(results.Count(x=>x)==1&&s.Store.Saves==1&&s.Store.Audits==1);
});
Test("concurrent worker submissions quarantine at most one candidate",()=>
{
    var s=new Scenario();var l=s.Open();bool Try(){try{Stage(s,l);return true;}catch(ProofRejectedException){return false;}}
    var results=Task.WhenAll(Task.Run(Try),Task.Run(Try)).GetAwaiter().GetResult();Check(results.Count(x=>x)==1);Unchanged(s);
});
Test("audit failure consumes receipt and leaves synthetic draft unchanged",()=>{var s=new Scenario();var r=Stage(s,s.Open());s.Store.FailSave=true;Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Unchanged(s);});
Test("unknown commit result requires reload, never silently retries",()=>{var s=new Scenario();var r=Stage(s,s.Open());s.Store.FailAfterSave=true;Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Refuse(()=>s.Broker.ConfirmDraft(s.Login,r));Check(s.Store.Saves==1&&s.Store.Audits==1);});
Test("another login cannot cancel a worker; owner can close it",()=>{var s=new Scenario();var l=s.Open();var other=s.Store.AddLogin(s.Login.Actor);Refuse(()=>s.Broker.Close(other,l.Ticket.LeaseId));s.Broker.Close(s.Login,l.Ticket.LeaseId);Refuse(()=>Stage(s,l));Unchanged(s);});

Test("wrong worker digest rejected and lease closed",()=>{var s=new Scenario();var l=s.Open();Refuse(()=>s.Broker.Quarantine(l.Ticket,s.Edited,new string('0',64)));Refuse(()=>Stage(s,l));Unchanged(s);});
Test("malformed worker digest denied",()=>{var s=new Scenario();var l=s.Open();Refuse(()=>s.Broker.Quarantine(l.Ticket,s.Edited,"bad"));Unchanged(s);});
Test("oversized inert response rejected before parsing",()=>{var s=new Scenario();var l=s.Open();Refuse(()=>Stage(s,l,new byte[ProofLayoutValidator.MaximumBytes+1]));Unchanged(s);});
Test("empty inert response denied",()=>{var s=new Scenario();var l=s.Open();Refuse(()=>Stage(s,l,[]));Unchanged(s);});
var rejectedPayloads=new (string Name,Func<byte[],byte[]> Modify)[]
{
    ("malformed XML",_=>Encoding.UTF8.GetBytes("<not-closed>")),
    ("inert DTD",bytes=>Encoding.UTF8.GetBytes("<!DOCTYPE XtraReportsLayoutSerializer [<!ENTITY sample 'INERT'>]>"+XDocument.Load(new MemoryStream(bytes, writable:false)).Root!.ToString(SaveOptions.DisableFormatting))),
    ("unapproved report data-source property",bytes=>Alter(bytes,doc=>doc.Root!.SetAttributeValue("DataSource","INERT-NOT-A-CONNECTION"))),
    ("unapproved control",bytes=>Alter(bytes,doc=>doc.Descendants().First(e=>(string?)e.Attribute("ControlType")=="XRLabel").SetAttributeValue("ControlType","XRPictureBox"))),
    ("unapproved expression",bytes=>Alter(bytes,doc=>doc.Descendants().First(e=>e.Attribute("Expression") is not null).SetAttributeValue("Expression","Iif(1=1, 'INERT', 'OTHER')"))),
    ("unknown field",bytes=>Alter(bytes,doc=>doc.Descendants().First(e=>e.Attribute("Expression") is not null).SetAttributeValue("Expression","[UnknownSyntheticField]"))),
    ("missing required line field",bytes=>Alter(bytes,doc=>doc.Descendants().Single(e=>(string?)e.Attribute("Expression")=="[NetAmount]").Parent!.Parent!.Remove())),
    ("wrong serializer version",bytes=>Alter(bytes,doc=>doc.Root!.SetAttributeValue("SerializerVersion","0.0.0.0"))),
};
foreach(var (name,modify) in rejectedPayloads)
    Test("matching digest cannot approve " + name,()=>{var s=new Scenario();var l=s.Open();Refuse(()=>Stage(s,l,modify(s.Original)));Check(s.Broker.ActiveCount==0);Unchanged(s);});

Console.WriteLine($"PASS: {count} disconnected handoff assertions using the shared current inert trusted seed profile. No native engine, ERP services, DB, or production approval.");

internal sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now=new(2026,12,20,12,0,0,TimeSpan.Zero);
    private long _timestamp;
    public override DateTimeOffset GetUtcNow()=>_now;
    public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
    public override long GetTimestamp()=>_timestamp;
    internal void Advance(TimeSpan amount){_now+=amount;_timestamp+=amount.Ticks;}
    internal void RollBackWallClock(TimeSpan amount)=>_now-=amount;
}
internal sealed class Scenario
{
    internal static string Layouts=>Path.Combine(AppContext.BaseDirectory,"Layouts");
    internal Scenario(string report=ProofReportCodes.Invoice)
    {
        Report=report;Original=ProofLayoutValidator.ReadCurrentSeed(report);
        var doc=XDocument.Load(new MemoryStream(Original, writable:false));
        doc.Descendants().Single(e=>(string?)e.Attribute("Name")=="colHdr6").SetAttributeValue("Text","Synthetic edited caption");
        Edited=Encoding.UTF8.GetBytes(doc.Root!.ToString(SaveOptions.DisableFormatting));
        _=ProofLayoutValidator.Parse(report,Edited,DesignerHandoff.Hash(Edited));
        Login=Store.AddLogin(new(1,ProofReportScope.Branch("DEMO","HQ")));
        Store.Seed(Login.Actor.Scope,report,Template,Original);
        Selection=new(report,Template,"0000000000000001",DesignerHandoff.Hash(Original));
        Broker=new(Store,Clock);
    }
    internal string Report {get;}
    internal byte[] Original {get;}
    internal byte[] Edited {get;}
    internal Guid Template {get;}=Guid.NewGuid();
    internal TestClock Clock {get;}=new();
    internal FakeDraftGateway Store {get;}=new();
    internal LiveLogin Login {get;}
    internal DraftSelection Selection {get;}
    internal DesignerHandoff Broker {get;}
    internal WorkerLaunch Open()=>Broker.Open(Login,Selection);
}

// Only a synthetic adapter. No DB/business stores, report publication or
// assignment methods. Tests independently emulate existing scoped save CAS.
internal sealed class FakeDraftGateway : ITrustedDraftGateway
{
    private sealed record Auth(ProofReportActor Actor,ProofReportScope LoginBranch,bool Access,bool Manage,bool View,bool Company);
    private sealed class Row(byte[] bytes){internal byte[] Bytes=bytes.ToArray();internal long Version=1;internal bool Active=true,HasDraft=true;}
    private readonly Dictionary<Guid,Auth> _auth=[];
    private readonly Dictionary<(ProofReportScope,string,Guid),Row> _rows=[];
    internal bool Feature=true,FailSave,FailAfterSave,CorruptReturnedBytes,WrongReturnedOwner,RevokeAccessOnSave;
    internal int Saves,Audits;
    internal LiveLogin AddLogin(ProofReportActor actor,bool company=true)
    {
        var id=Guid.NewGuid();var branch=actor.Scope.Kind=="B"?actor.Scope:ProofReportScope.Branch(actor.Scope.Company,"HQ");
        _auth.Add(id,new(actor,branch,true,true,true,company));return new(actor,id,branch);
    }
    internal void SetAccess(Guid id,bool value)=>_auth[id]=_auth[id] with{Access=value};
    internal void SwitchBranch(Guid id,ProofReportScope branch)=>_auth[id]=_auth[id] with{LoginBranch=branch};
    internal void SetManage(Guid id,bool value)=>_auth[id]=_auth[id] with{Manage=value};
    internal void SetView(Guid id,bool value)=>_auth[id]=_auth[id] with{View=value};
    internal void SetCompany(Guid id,bool value)=>_auth[id]=_auth[id] with{Company=value};
    internal void Logout(Guid id)=>_auth.Remove(id);
    internal void Seed(ProofReportScope scope,string report,Guid id,byte[] bytes)=>_rows.Add((scope,report,id),new(bytes));
    private Row RowFor(LiveLogin l,string report,Guid id)=>_rows[(l.Actor.Scope,report,id)];
    internal byte[] Bytes(LiveLogin l,string report,Guid id)=>RowFor(l,report,id).Bytes.ToArray();
    internal void ExternalChange(LiveLogin l,string report,Guid id,byte[] bytes){var row=RowFor(l,report,id);row.Version++;row.Bytes=bytes.ToArray();}
    internal void Retire(LiveLogin l,string report,Guid id)=>RowFor(l,report,id).Active=false;
    internal void DeleteDraft(LiveLogin l,string report,Guid id)=>RowFor(l,report,id).HasDraft=false;
    private Row Require(LiveLogin l,string report,Guid id)
    {
        ProofReportCodes.Validate(report);
        if(!Feature || !_auth.TryGetValue(l.AuthenticationSession,out var a) || a.Actor!=l.Actor || a.LoginBranch!=l.LoginBranch || !a.Access || !a.Manage || !a.View ||
            l.Actor.Scope.Kind=="C"&&!a.Company || !_rows.TryGetValue((l.Actor.Scope,report,id),out var row) || !row.Active || !row.HasDraft)
            throw new ProofRejectedException("Synthetic draft unavailable");
        return row;
    }
    public DraftSnapshot ReadAuthorized(LiveLogin l,string report,Guid id)
    {
        var row=Require(l,report,id);var hash=DesignerHandoff.Hash(row.Bytes);var copy=row.Bytes.ToArray();
        if(CorruptReturnedBytes)copy[0]^=1;
        return new(WrongReturnedOwner?ProofReportScope.Branch("OTHER","HQ"):l.Actor.Scope,report,id,row.Version.ToString("X16"),hash,copy);
    }
    public string SaveAuthorizedDraft(DraftBinding binding,byte[] bytes)
    {
        if(RevokeAccessOnSave)SetAccess(binding.Login.AuthenticationSession,false);
        var s=binding.Selection;var row=Require(binding.Login,s.Report,s.TemplateId);
        if(row.Version.ToString("X16")!=s.RowVersion||DesignerHandoff.Hash(row.Bytes)!=s.Hash)throw new ProofConflictException();
        _=ProofLayoutValidator.Parse(s.Report,bytes,DesignerHandoff.Hash(bytes));
        if(FailSave)throw new ProofRejectedException("Synthetic audit rollback");
        row.Bytes=bytes.ToArray();row.Version++;Saves++;Audits++;
        if(FailAfterSave)throw new ProofRejectedException("Synthetic response lost after commit");
        return row.Version.ToString("X16");
    }
}
