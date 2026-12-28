using System.Globalization;
using System.Security.Claims;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using ErpWeb.Core.Authentication;

namespace ErpWeb.Core.Reporting;

public interface INativeReportSeedBuilder
{
    Task<byte[]> BuildNativeSeedAsync(ReportLayoutDocument layout, CancellationToken cancellationToken);
}

public sealed record ReportDesignerLaunch(Guid LeaseId, string ReportName);

/// <summary>Short-lived in-process editing sessions; raw designer files are never persisted.</summary>
public sealed class NativeReportDesignerBridge(IConfiguration configuration, INativeReportSeedBuilder seeds)
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Lease> _leases = [];
    private sealed record Lease(ReportAuthorizedActor Actor, Guid Version, byte[] RowVersion, byte[] Hash,
        string Module, string DocType, bool CompanyScope, ReportLayoutDocument Layout, byte[] Seed, DateTimeOffset Expires)
    {
        public ReportLayoutDocument? Candidate { get; set; }
        public byte[]? Saved { get; set; }
    }
    public bool Enabled => ReportLayoutPolicy.DesignerRequested(configuration);
    public static string ReportName(Guid id) => "draft_"+id.ToString("N");
    public static bool TryReportName(string? name, out Guid id)
    {
        id=Guid.Empty;
        return name is not null && name.StartsWith("draft_",StringComparison.Ordinal) && Guid.TryParseExact(name[6..],"N",out id);
    }

    internal async Task<ReportDesignerLaunch> OpenAsync(ReportAuthorizedActor actor, ReportLayoutVersionSummary version,
        ReportLayoutDocument layout, string module, string docType, bool companyScope, CancellationToken ct)
    {
        if (!Enabled) throw Denied();
        var id = Guid.NewGuid();
        var seed = await seeds.BuildNativeSeedAsync(layout, ct);
        if (seed.Length is < 1 or > ReportLayoutCodec.MaxBytes) throw new InvalidDataException("Native seed exceeds the size limit.");
        // The report component identity also binds Save As to its original draft.
        var xml=ReadXml(seed);
        xml.Root!.SetAttributeValue("Name",ReportName(id));
        using(var output=new MemoryStream()){xml.Save(output,SaveOptions.DisableFormatting);seed=output.ToArray();}
        lock (_gate)
        {
            Sweep();
            // One worker session per login actor, bounded across the host.
            foreach (var old in _leases.Where(x => x.Value.Actor == actor).Select(x => x.Key).ToArray()) _leases.Remove(old);
            if (_leases.Count >= 25) throw new InvalidOperationException("Report designer is busy.");
            _leases[id] = new(actor, version.VersionId, version.RowVersion.ToArray(), version.LayoutHash.ToArray(),
                module, docType, companyScope, layout, seed, DateTimeOffset.UtcNow.AddMinutes(60));
        }
        return new(id, ReportName(id));
    }

    internal (string Module,string DocType,bool CompanyScope,Guid Version) Context(Guid id,ClaimsPrincipal principal)
    {
        lock (_gate)
        {
            var lease = Find(id);
            if(!Matches(lease.Actor,principal)) throw Denied();
            return (lease.Module,lease.DocType,lease.CompanyScope,lease.Version);
        }
    }
    public bool HasSession(ClaimsPrincipal principal)
    {
        lock(_gate) { Sweep(); return Enabled && _leases.Values.Any(l=>Matches(l.Actor,principal)); }
    }
    public Guid? ActiveSession(ClaimsPrincipal principal)
    {
        lock(_gate) { Sweep(); return Enabled?_leases.Where(x=>Matches(x.Value.Actor,principal)).Select(x=>(Guid?)x.Key).SingleOrDefault():null; }
    }
    internal byte[] Read(Guid id,ReportAuthorizedActor actor,ReportLayoutVersionSummary version)
    {
        lock(_gate) { var lease=Find(id); Verify(lease,actor,version); return (lease.Saved??lease.Seed).ToArray(); }
    }
    internal void Validate(Guid id,ReportAuthorizedActor actor,ReportLayoutVersionSummary version,byte[] candidate)
    {
        lock(_gate) { var lease=Find(id); Verify(lease,actor,version); _=ProjectNative(lease.Layout,lease.Seed,candidate); }
    }

    // Worker submission is quarantined in memory. Exact XML delta inspection,
    // never DevExpress deserialization, happens on the ERP side.
    internal void Stage(Guid id, ReportAuthorizedActor actor,ReportLayoutVersionSummary version,byte[] candidate)
    {
        lock (_gate)
        {
            var lease = Find(id);
            Verify(lease,actor,version);
            lease.Candidate = ProjectNative(lease.Layout, lease.Seed, candidate);
            lease.Saved=candidate.ToArray();
        }
    }

    internal ReportLayoutDocument Take(ReportAuthorizedActor actor, ReportLayoutVersionSummary version, Guid id)
    {
        lock (_gate)
        {
            var lease = Find(id);
            Verify(lease,actor,version);
            if (lease.Candidate is null) throw new InvalidDataException("Save your changes in the native designer first.");
            _leases.Remove(id);
            return lease.Candidate;
        }
    }

    internal void Close(Guid id, ReportAuthorizedActor actor)
    {
        lock (_gate)
            if (_leases.TryGetValue(id, out var lease) && lease.Actor == actor) _leases.Remove(id);
    }
    internal void Close(Guid id, ClaimsPrincipal principal)
    {
        lock (_gate)
            if (_leases.TryGetValue(id, out var lease) && Matches(lease.Actor,principal)) _leases.Remove(id);
    }

    private Lease Find(Guid id)
    {
        Sweep();
        if (!Enabled || !_leases.TryGetValue(id, out var lease)) throw Denied();
        return lease;
    }
    private void Sweep()
    {
        foreach (var id in _leases.Where(x => x.Value.Expires <= DateTimeOffset.UtcNow).Select(x => x.Key).ToArray()) _leases.Remove(id);
    }
    private static void Verify(Lease lease,ReportAuthorizedActor actor,ReportLayoutVersionSummary version)
    {
        if(lease.Actor!=actor || lease.Version!=version.VersionId || !lease.RowVersion.SequenceEqual(version.RowVersion) || !lease.Hash.SequenceEqual(version.LayoutHash)) throw Denied();
    }
    private static bool Matches(ReportAuthorizedActor actor,ClaimsPrincipal principal) => principal.Identity?.IsAuthenticated==true &&
        int.TryParse(principal.FindFirst(AppClaimTypes.Subject)?.Value,out var uid) && uid==actor.UserUid &&
        string.Equals(principal.FindFirst(AppClaimTypes.CompanyCode)?.Value,actor.CompanyCode,StringComparison.OrdinalIgnoreCase) &&
        string.Equals(principal.FindFirst(AppClaimTypes.BranchCode)?.Value,actor.BranchCode,StringComparison.OrdinalIgnoreCase);
    private static UnauthorizedAccessException Denied() => new("Native designer session is unavailable.");

    // Native visual edits remain inert. Compare all non-layout content to the
    // synthetic seed; then parse the actual band/control tree into typed data.
    // No user-authored vendor XML reaches the ERP renderer.
    internal static ReportLayoutDocument ProjectNative(ReportLayoutDocument layout, byte[] baseline, byte[] candidate)
    {
        var before = ReadXml(baseline);
        var after = ReadXml(candidate);
        // XtraReport's serializer reorders attributes on a load/save cycle.
        // Compare attribute values, not their XML serialization order. Child
        // order and all non-layout data still have to match exactly.
        foreach(var root in new[]{before.Root!,after.Root!})
            foreach(var element in root.DescendantsAndSelf())
                element.ReplaceAttributes(element.Attributes().OrderBy(a=>a.Name.ToString(),StringComparer.Ordinal).Select(a=>new XAttribute(a)).ToArray());
        var oldBands=before.Root?.Elements("Bands").SingleOrDefault()??throw new InvalidDataException("Missing native bands.");
        var editedBands=after.Root?.Elements("Bands").SingleOrDefault()??throw new InvalidDataException("Missing edited bands.");
        var oldMark=FindControl(oldBands,"ServerCopyMark");
        var newMark=FindControl(editedBands,"ServerCopyMark");
        // Item name and Ref may change when a control is inserted; the mark
        // itself must remain unchanged and is always rebuilt by the renderer.
        var oldMarkCopy=new XElement(oldMark){Name="Mark"};
        var newMarkCopy=new XElement(newMark){Name="Mark"};
        oldMarkCopy.Attribute("Ref")?.Remove();newMarkCopy.Attribute("Ref")?.Remove();
        if(!XNode.DeepEquals(oldMarkCopy,newMarkCopy)) throw new InvalidDataException("The copy status mark is protected.");
        newMark.Remove();
        oldBands.Remove();editedBands.Remove();
        if(!XNode.DeepEquals(before,after)) throw new InvalidDataException("Data sources, report settings and unsupported components cannot be changed.");
        return ReportLayoutCodec.ImportNativeBands(layout,editedBands);
    }

    private static (float,float) Pair(string text)
    {
        var parts=text.Split(',');
        if(parts.Length!=2 || !float.TryParse(parts[0],NumberStyles.Float,CultureInfo.InvariantCulture,out var a) ||
            !float.TryParse(parts[1],NumberStyles.Float,CultureInfo.InvariantCulture,out var b) || !float.IsFinite(a) || !float.IsFinite(b))
            throw new InvalidDataException("Invalid native geometry.");
        return (a,b);
    }
    private static XElement FindControl(XElement doc,string name)
    {
        var found=doc.Descendants().Where(e=>(string?)e.Attribute("Name")==name).ToArray();
        if(found.Length!=1 || (string?)found[0].Attribute("ControlType")!="XRLabel")
            throw new InvalidDataException("Expected native caption control.");
        return found[0];
    }
    private static XDocument ReadXml(byte[] bytes)
    {
        if(bytes.Length is <1 or >ReportLayoutCodec.MaxBytes) throw new InvalidDataException("Native layout exceeds the size limit.");
        XmlReaderSettings Settings()=>new(){DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=ReportLayoutCodec.MaxBytes,MaxCharactersFromEntities=0};
        using(var scan=XmlReader.Create(new MemoryStream(bytes,false),Settings()))
        {
            var count=0;
            while(scan.Read()) if(++count>12000||scan.Depth>24||scan.NodeType is XmlNodeType.ProcessingInstruction or XmlNodeType.Comment)
                throw new InvalidDataException("Unsupported native XML shape.");
        }
        using var reader=XmlReader.Create(new MemoryStream(bytes,false),Settings());
        return XDocument.Load(reader,LoadOptions.None);
    }
}
