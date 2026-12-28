using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevExpress.XtraReports.UI;
using DevExpress.XtraReports.Web.ClientControls;
using DevExpress.XtraReports.Web.Extensions;

namespace ErpWeb.ReportDesigner;

public sealed record WorkerSettings(Uri Origin,Uri ErpOrigin,Uri ErpBase,string Key,bool LocalDevelopment)
{
    public static WorkerSettings FromEnvironment()
    {
        var local=Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")=="Development" &&
            Environment.GetEnvironmentVariable("REPORT_DESIGNER_LOCAL_DEVELOPMENT")=="YES";
        if(!local && Environment.GetEnvironmentVariable("REPORT_DESIGNER_ISOLATION_APPROVED")!="YES")
            throw new InvalidOperationException("The restricted Windows designer identity must be configured first.");
        var key=Environment.GetEnvironmentVariable("REPORT_DESIGNER_WORKER_KEY")??"";
        if(key.Length!=64||!key.All(Uri.IsHexDigit)) throw new InvalidOperationException("A separate worker transport key is required.");
        var origin=Read("REPORT_DESIGNER_ORIGIN");
        var erp=Read("REPORT_DESIGNER_ERP_BASE");
        if(origin.AbsolutePath!="/"||origin.Host.Equals(erp.Host,StringComparison.OrdinalIgnoreCase) ||
            local && (origin.Host!="localhost" || erp.Host!="127.0.0.1" || erp.AbsolutePath!="/" || origin.Port==erp.Port))
            throw new InvalidOperationException("The worker needs a separate HTTPS origin (separate hostname).");
        return new(origin,new Uri(erp.GetLeftPart(UriPartial.Authority)),new Uri(erp.AbsoluteUri.TrimEnd('/')+"/"),key,local);
        Uri Read(string name)
        {
            if(!Uri.TryCreate(Environment.GetEnvironmentVariable(name),UriKind.Absolute,out var uri)||
                (local ? uri.Scheme!="http"||!uri.IsLoopback : uri.Scheme!="https")||
                !string.IsNullOrEmpty(uri.UserInfo)||!string.IsNullOrEmpty(uri.Query)||!string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidOperationException("A configured HTTPS origin is required.");
            return uri;
        }
    }
}

public sealed record WorkerSeed(Guid LeaseId,byte[] Seed,DateTimeOffset ExpiresUtc);
public sealed class WorkerTransport : IDisposable
{
    private readonly HttpClient _client;
    public WorkerTransport(WorkerSettings settings)
    {
        _client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false})
        {BaseAddress=settings.ErpBase,Timeout=TimeSpan.FromSeconds(20),MaxResponseContentBufferSize=3*1024*1024};
        _client.DefaultRequestHeaders.Add("X-Report-Designer-Worker",settings.Key);
    }
    public async Task<WorkerSeed> ClaimAsync(Guid id,string ticket,CancellationToken ct)
    {
        using var body=new StringContent(JsonSerializer.Serialize(new {LeaseId=id,Ticket=ticket}),Encoding.UTF8,"application/json");
        using var response=await _client.PostAsync("reporting/native-worker/claim",body,ct);
        response.EnsureSuccessStatusCode();
        var seed=await response.Content.ReadFromJsonAsync<WorkerSeed>(cancellationToken:ct);
        if(seed is null||seed.LeaseId!=id||seed.Seed.Length is <1 or >2*1024*1024||seed.ExpiresUtc<=DateTimeOffset.UtcNow)
            throw new InvalidOperationException("Invalid designer seed.");
        return seed;
    }
    public void Stage(Guid id,string ticket,byte[] bytes)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,$"reporting/native-worker/stage/{id:D}");
        request.Headers.Add("X-Report-Designer-Ticket",ticket);
        request.Content=new ByteArrayContent(bytes);
        using var response=_client.Send(request);
        if(!response.IsSuccessStatusCode)
        {
            if(response.StatusCode==System.Net.HttpStatusCode.Forbidden)
                throw new FaultException("Design session expired. Open Design again from ERP Report Centre.");
            // The ERP returns a controlled validation message for a rejected layout.
            if(response.StatusCode==System.Net.HttpStatusCode.BadRequest)
            {
                var reason=response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if(reason.Length is >0 and <=1024)
                {
                    try { reason=JsonSerializer.Deserialize<string>(reason)??""; }
                    catch(JsonException) { reason=""; }
                    if(!string.IsNullOrWhiteSpace(reason)) throw new FaultException(reason);
                }
            }
            throw new FaultException("The ERP rejected this layout. Use approved fields and supported layout, caption and style edits.");
        }
    }
    public void Dispose()=>_client.Dispose();
}

public sealed class WorkerSession
{
    public sealed record Lease(WorkerSeed Seed,string Ticket,string CookieId)
    {
        public string ReportName=>"draft-"+Seed.LeaseId.ToString("N");
        public string CloseToken { get; }=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        public byte[]? SavedLayout { get; set; }
    }
    private readonly Dictionary<string,Lease> _sessions=new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _reserved=[];
    private readonly object _gate=new();
    public bool TryReserve(Guid id)
    {
        lock(_gate)
        {
            Sweep();
            if(_reserved.Count+_sessions.Count>=8 || _sessions.Values.Any(l=>l.Seed.LeaseId==id)) return false;
            return _reserved.Add(id);
        }
    }
    public ClaimsPrincipal Start(WorkerSeed seed,string ticket)
    {
        lock(_gate)
        {
            if(!_reserved.Remove(seed.LeaseId)) throw new InvalidOperationException("No designer reservation.");
            var lease=new Lease(seed,ticket,Guid.NewGuid().ToString("N"));
            _sessions.Add(lease.CookieId,lease);
            return new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier,lease.CookieId)],"Designer"));
        }
    }
    public Lease? Get(ClaimsPrincipal? user)
    {
        lock(_gate)
        {
            Sweep();
            return user?.Identity?.IsAuthenticated==true&&user.FindFirst(ClaimTypes.NameIdentifier)?.Value is { } id&&
                _sessions.TryGetValue(id,out var lease)?lease:null;
        }
    }
    public bool IsLive(ClaimsPrincipal? user)=>Get(user) is not null;
    public void CancelReservation(Guid id){lock(_gate)_reserved.Remove(id);}
    public void Revoke(ClaimsPrincipal user){lock(_gate)if(user.FindFirst(ClaimTypes.NameIdentifier)?.Value is { } id)_sessions.Remove(id);}
    private void Sweep()
    {
        foreach(var expired in _sessions.Where(p=>p.Value.Seed.ExpiresUtc<=DateTimeOffset.UtcNow).Select(p=>p.Key).ToArray())_sessions.Remove(expired);
    }
}

public sealed class DesignerStorage(IHttpContextAccessor http,WorkerSession session,WorkerTransport transport):ReportStorageWebExtension
{
    private WorkerSession.Lease? Live=>session.Get(http.HttpContext?.User);
    public override bool IsValidUrl(string url)=>Live?.ReportName==url;
    public override bool CanSetData(string url)=>Live is { } lease&&lease.ReportName==url;
    public override byte[] GetData(string url)=>Live is { } lease&&lease.ReportName==url
        ?(lease.SavedLayout??lease.Seed.Seed).ToArray():throw new InvalidOperationException("Designer session expired.");
    public override Dictionary<string,string> GetUrls()=>Live is { } lease?new(){{lease.ReportName,"Report draft"}}:new();
    public override void SetData(XtraReport report,string url)
    {
        var lease=Live;
        if(lease is null||lease.ReportName!=url) throw new FaultException("Designer session expired. Open Design again in ERP.");
        lock(lease)
        {
            if(Live!=lease) throw new FaultException("Designer session expired. Open Design again in ERP.");
            using var buffer=new MemoryStream();
            report.SaveLayoutToXml(buffer);
            if(buffer.Length is <1 or >2*1024*1024) throw new FaultException("Layout exceeds supported size.");
            var bytes=buffer.ToArray();
            transport.Stage(lease.Seed.LeaseId,lease.Ticket,bytes);
            lease.SavedLayout=bytes;
        }
    }
    public override string SetNewData(XtraReport report,string defaultUrl)
    {
        // DevExpress can invoke this for the first Save or Save As. The ERP has
        // already created the version; never allow client-supplied names to
        // create another report or address a different lease.
        var lease=Live??throw new FaultException("Designer session expired. Open Design again in ERP.");
        SetData(report,lease.ReportName);
        return lease.ReportName;
    }
}

