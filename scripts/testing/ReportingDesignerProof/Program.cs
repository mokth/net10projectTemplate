using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using DevExpress.XtraReports.UI;
using DevExpress.XtraReports.Web.Extensions;
using ErpWeb.Core.Reporting;
using ErpWeb.Report.Reporting;

// Standalone offline proof. NO web host, ERP project references, SQL connection, native layout
// loading, designer controller, report storage registration, or real data. The only native
// serialization below starts from server-created labels, never from a submitted REPX.
if(args.Length!=1 || !Directory.Exists(args[0]))throw new ArgumentException("Provide an existing proof output directory.");
var output=Path.GetFullPath(args[0]);
var layouts=Path.Combine(AppContext.BaseDirectory,"Layouts");
var exact=new Version(26,1,4,0);
Must(typeof(XtraReport).Assembly.GetName().Version==exact,"exact DevExpress engine version");
Must(typeof(ReportStorageWebExtension).Assembly.GetName().Version==exact,"exact web storage assembly version");
var save=typeof(ReportStorageWebExtension).GetMethod("SetData",[typeof(XtraReport),typeof(string)]);
Must(save is not null,"native save callback takes XtraReport, not inert bytes");
Console.WriteLine("Native API observation: save hook operates on a constructed report. Pre-save deserialization and direct callback boundaries are NOT proven.");

int refused=0,verified=0,nativeRoundtrips=0;
var renderer=new SyntheticPdfRenderer();
foreach(var code in new[]{ReportCodes.Invoice,ReportCodes.PurchaseOrder})
{
    var original=ProtectedRepxCatalog.ReadApprovedBytes(layouts,code);
    var parsed=RegisteredRepxLayout.ParseApproved(code,original,Hash(original));
    Must(parsed.ReportCode==code,"trusted exact protected bytes: "+code);
    const string literal="DESIGNER SECURITY PROOF & literal [Quantity] ' + [NetAmount] + ' [Header_PartyName]";
    var modified=new QuickReportSettings(ReportPaper.A4,false,75,literal).Build(code,original);
    var safe=RegisteredRepxLayout.ParseApproved(code,modified,Hash(modified));
    var note=safe.Bands.Single(x=>x.Type=="ReportFooterBand").Labels.Single();
    Must(note.Field is null && note.Literal==literal,"typed literal is not a binding: "+code);
    var pdf=await renderer.RenderManagementSampleAsync(new(71,ReportScope.Branch("A","01")),code,"standard",safe);
    Must(pdf.Pages==1 && pdf.Pdf.AsSpan(0,5).SequenceEqual("%PDF-"u8),"actual controlled synthetic PDF: "+code);
    File.WriteAllBytes(Path.Combine(output,code+"-safe.pdf"),pdf.Pdf);
    verified++;

    // Representative native SDK XML from trusted, in-memory, server-constructed objects.
    using var native=new XtraReport{DisplayName="SYNTHETIC DESIGNER INTEROP",PageWidth=(int)parsed.PageWidth,PageHeight=(int)parsed.PageHeight,
        Margins=new DevExpress.Drawing.DXMargins(50,50,50,50)};
    foreach(var b in parsed.Bands)
    {
        Band band=b.Type switch {"ReportHeaderBand"=>new ReportHeaderBand(),"PageHeaderBand"=>new PageHeaderBand(),"DetailBand"=>new DetailBand(),"ReportFooterBand"=>new ReportFooterBand(),_=>throw new InvalidOperationException()};
        band.HeightF=b.Height;
        foreach(var l in b.Labels)
        {
            var label=new XRLabel{Text=l.Literal??"",BoundsF=new System.Drawing.RectangleF(l.X,l.Y,l.Width,l.Height)};
            if(l.Field is not null){label.ExpressionBindings.Add(new ExpressionBinding("BeforePrint","Text",$"[{l.Field}]"));if(l.Format is not null)label.TextFormatString=l.Format;}
            band.Controls.Add(label);
        }
        native.Bands.Add(band);
    }
    using var nativeStream=new MemoryStream();
    native.SaveLayoutToXml(nativeStream);
    var nativeBytes=nativeStream.ToArray();
    File.WriteAllBytes(Path.Combine(output,code+"-native-synthetic.repx"),nativeBytes);
    // Representative native output happens to match the restricted profile. Verify its actual
    // semantics, then mutate a trusted heading as a stand-in for a designer edit (not a callback).
    var nativeLayout=RegisteredRepxLayout.ParseApproved(code,nativeBytes,Hash(nativeBytes));
    Must(nativeLayout.PageWidth==parsed.PageWidth&&nativeLayout.PageHeight==parsed.PageHeight&&nativeLayout.Margins.SequenceEqual(parsed.Margins),"native geometry preserved: "+code);
    Must(nativeLayout.Bands.Length==parsed.Bands.Length&&nativeLayout.Bands.Zip(parsed.Bands).All(p=>p.First.Type==p.Second.Type&&p.First.Height==p.Second.Height&&p.First.Labels.SequenceEqual(p.Second.Labels)),"native approved fields/labels preserved: "+code);
    var caption=native.Bands.OfType<PageHeaderBand>().Single().Controls.OfType<XRLabel>().Single(x=>x.Text=="Item");
    caption.Text="Stock code";
    using var editedStream=new MemoryStream();native.SaveLayoutToXml(editedStream);
    var editedBytes=editedStream.ToArray();var edited=RegisteredRepxLayout.ParseApproved(code,editedBytes,Hash(editedBytes));
    Must(edited.Bands.SelectMany(b=>b.Labels).Any(l=>l.Literal=="Stock code")&&edited.Sha256!=nativeLayout.Sha256,"native caption edit verified: "+code);
    var editedPdf=await renderer.RenderManagementSampleAsync(new(71,ReportScope.Branch("A","01")),code,"standard",edited);
    Must(editedPdf.Pages==1&&editedPdf.Pdf.AsSpan(0,5).SequenceEqual("%PDF-"u8),"native edited controlled PDF: "+code);
    File.WriteAllBytes(Path.Combine(output,code+"-native-caption.pdf"),editedPdf.Pdf);
    File.WriteAllBytes(Path.Combine(output,code+"-native-caption.repx"),editedBytes);
    nativeRoundtrips++;
    Console.WriteLine($"PASS: {code} native label edit serialized, validated and rendered by controlled renderer (no native deserialization).");
    // Header labels repeat on every page. Ensure a bracketed literal does not become
    // a merge field on the second or later print of the same control.
    caption.Text="Stock code [Quantity]";
    using var repeatedStream=new MemoryStream();native.SaveLayoutToXml(repeatedStream);
    var repeatedBytes=repeatedStream.ToArray();
    var repeated=RegisteredRepxLayout.ParseApproved(code,repeatedBytes,Hash(repeatedBytes));
    var repeatedPdf=await renderer.RenderManagementSampleAsync(new(71,ReportScope.Branch("A","01")),code,"multipage",repeated);
    Must(repeatedPdf.Pages>1,"multipage layout: "+code);
    File.WriteAllBytes(Path.Combine(output,code+"-literal-multipage.pdf"),repeatedPdf.Pdf);

    var xml=Encoding.UTF8.GetString(original);
    void Reject(string name,byte[] bytes,string? hash=null)
    {
        try{_=RegisteredRepxLayout.ParseApproved(code,bytes,hash??Hash(bytes));}
        catch(ReportRejectedException){refused++;Console.WriteLine($"PASS: {code} rejects {name}");return;}
        throw new InvalidOperationException($"FAIL: {code} accepted {name}");
    }
    void Replace(string name,string before,string after)
    {
        Must(xml.Contains(before,StringComparison.Ordinal),"test fixture match: "+name);
        Reject(name,Encoding.UTF8.GetBytes(xml.Replace(before,after,StringComparison.Ordinal)));
    }
    Replace("script property","ControlType=\"XRLabel\"","ControlType=\"XRLabel\" ScriptsSource=\"UNTRUSTED\"");
    Replace("event property","ControlType=\"XRLabel\"","ControlType=\"XRLabel\" BeforePrint=\"UNTRUSTED\"");
    Replace("external image","ControlType=\"XRLabel\"","ControlType=\"XRPictureBox\" ImageUrl=\"https://example.invalid/fixture\"");
    Replace("navigation URL","ControlType=\"XRLabel\"","ControlType=\"XRLabel\" NavigateUrl=\"https://example.invalid/fixture\"");
    Replace("subreport","ControlType=\"XRLabel\"","ControlType=\"XRSubreport\"");
    Replace("rich content","ControlType=\"XRLabel\"","ControlType=\"XRRichText\"");
    Replace("arbitrary type","ControlType=\"XRLabel\"","ControlType=\"Unknown.CustomType\"");
    Replace("data source","<Bands>","<DataSource/><Bands>");
    Replace("object storage","<Bands>","<ObjectStorage/><Bands>");
    Replace("parameter definition","<Bands>","<Parameters/><Bands>");
    Replace("calculated fields","<Bands>","<CalculatedFields/><Bands>");
    Replace("resource path","<Bands>","<ResourceStorage/><Bands>");
    Replace("unapproved field","Expression=\"[ItemCode]\"","Expression=\"[UnapprovedField]\"");
    Replace("arbitrary expression","Expression=\"[ItemCode]\"","Expression=\"[ItemCode] + 'TEST'\"");
    Replace("different binding event","EventName=\"BeforePrint\"","EventName=\"AfterPrint\"");
    Replace("missing mandatory field","Expression=\"[NetAmount]\"","Expression=\"[ProvidedTotal]\"");
    Replace("foreign XML namespace","<Bands>","<Bands xmlns=\"urn:untrusted\">");
    Replace("DOCTYPE","<XtraReportsLayoutSerializer","<!DOCTYPE x [<!ENTITY x SYSTEM 'file:///never-read-fixture'>]><XtraReportsLayoutSerializer");
    Replace("duplicate reference","Ref=\"1\"","Ref=\"0\"");
    Replace("invalid dimension","PageWidthF=\"850\"","PageWidthF=\"99999999\"");
    Replace("serializer version mismatch","SerializerVersion=\"26.1.4.0\"","SerializerVersion=\"26.1.3.0\"");
    Reject("oversize payload",new byte[RegisteredRepxLayout.MaximumBytes+1]);
    Reject("empty payload",[]);
    Reject("hash mismatch",modified,Hash(original));
    // Genuine SDK serialization of an unsupported control, without resolving any external image.
    native.Bands.OfType<PageHeaderBand>().Single().Controls.Add(new XRPictureBox{BoundsF=new System.Drawing.RectangleF(0,0,30,30)});
    using var blockedStream=new MemoryStream();native.SaveLayoutToXml(blockedStream);
    Reject("SDK-generated unsupported picture control",blockedStream.ToArray());
}
Console.WriteLine($"PASS: {verified} typed-layout synthetic PDFs, {nativeRoundtrips} native-label synthetic PDF roundtrips and {nativeRoundtrips} multipage literal checks; {refused} hostile/stale payload checks rejected without native deserialization.");
Console.WriteLine("BOUNDARY PROOF PASS. ADVANCED NATIVE DESIGNER NOT ACCEPTED: no browser callbacks, pre-deserialization boundary, resource isolation, or tenant/session acceptance tested.");

static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
static void Must(bool condition,string message){if(!condition)throw new InvalidOperationException("FAIL: "+message);}
