using System.Security.Claims;
using DevExpress.XtraReports.UI;
using DevExpress.XtraReports.Web.Extensions;
using ErpWeb.Core.Reporting;
using ErpWeb.Report.Reporting;
using Microsoft.AspNetCore.DataProtection.Repositories;
using System.Xml.Linq;

namespace ReportingDesignerHostProof;

public sealed class ProofKeyRepository:IXmlRepository
{
    private readonly List<XElement> _keys=[];
    public IReadOnlyCollection<XElement> GetAllElements(){lock(_keys)return _keys.Select(x=>new XElement(x)).ToArray();}
    public void StoreElement(XElement element,string friendlyName){lock(_keys)_keys.Add(new XElement(element));}
}

public sealed class ProofSession
{
    private sealed record Lease(string Id,DateTimeOffset Expires);
    private Lease? _current;
    public ClaimsPrincipal Start()
    {
        var lease=new Lease(Guid.NewGuid().ToString("N"),DateTimeOffset.UtcNow.AddMinutes(15));
        Interlocked.Exchange(ref _current,lease);
        return new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier,"synthetic"),new("proof_session",lease.Id)],"Proof"));
    }
    public bool IsLive(ClaimsPrincipal? p)
    {
        var l=Volatile.Read(ref _current);
        return l is not null&&l.Expires>DateTimeOffset.UtcNow&&p?.Identity?.IsAuthenticated==true&&p.FindFirst("proof_session")?.Value==l.Id;
    }
    public void Revoke()=>Interlocked.Exchange(ref _current,null);
}

// Deliberately no save, new, import, file-path selection or arbitrary source selection.
// Only trusted bundled fixture bytes verified through the actual strict core profile.
public sealed class ReadOnlyProofStorage(IHttpContextAccessor http,ProofSession session):ReportStorageWebExtension
{
    private bool Live=>session.IsLive(http.HttpContext?.User);
    public override bool IsValidUrl(string url)=>Live&&url is ReportCodes.Invoice or ReportCodes.PurchaseOrder;
    public override bool CanSetData(string url)
    {
        Console.WriteLine("PROOF storage CanSetData denied");
        return false;
    }
    public override byte[] GetData(string url)=>IsValidUrl(url)
        ?ProtectedRepxCatalog.ReadApprovedBytes(Path.Combine(AppContext.BaseDirectory,"Layouts"),url)
        :throw new InvalidOperationException("Synthetic design target unavailable.");
    public override Dictionary<string,string> GetUrls()=>Live?new(){{ReportCodes.Invoice,"Synthetic Invoice"},{ReportCodes.PurchaseOrder,"Synthetic PO"}}:new();
    public override void SetData(XtraReport report,string url)
    {
        Console.WriteLine("PROOF storage SetData denied");
        throw new InvalidOperationException("Persistence is disabled in the initial designer proof.");
    }
    public override string SetNewData(XtraReport report,string defaultUrl)
    {
        Console.WriteLine("PROOF storage SetNewData denied");
        throw new InvalidOperationException("Persistence is disabled in the initial designer proof.");
    }
}
