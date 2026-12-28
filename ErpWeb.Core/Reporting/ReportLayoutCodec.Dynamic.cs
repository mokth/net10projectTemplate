using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace ErpWeb.Core.Reporting;

public sealed record ReportDynamicField(string Name,string Label,DynamicReportColumnKind Kind);
public sealed record ReportDynamicContract(string Title,string SourceStamp,string PolicyHash,ReportDynamicField[] Fields);

public static partial class ReportLayoutCodec
{
    public static bool IsDynamicTarget(string target) => target.StartsWith("D:",StringComparison.Ordinal);
    public static bool IsDynamicDocType(string docType) => docType.StartsWith("D:",StringComparison.Ordinal);
    public static bool SupportsDynamic(string module,string docType) =>
        IsDynamicDocType(docType) && DynamicReportModules.TryResolve(module,out var m) && m.Module==module &&
        DynamicReportIdentifiers.TryNormalizeReportId(docType[2..],out var id) && id==docType[2..];

    public static string DynamicTarget(string module,string docType) =>
        SupportsDynamic(module,docType)?"D:"+module+"/"+docType[2..]:throw Reject("Invalid dynamic report target.");

    public static IReadOnlyDictionary<string,Type> Fields(ReportLayoutDocument layout) =>
        layout.Dynamic is null?Fields(layout.Target):DynamicFields(layout.Dynamic);
    public static byte[] ContractHash(ReportLayoutDocument layout) =>
        layout.Dynamic is null?ContractHash(layout.Target):SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {Format=1,Target=layout.Target,Contract=layout.Dynamic,Policy="dynamic-v1-approved-fields"},JsonOptions));

    private static IReadOnlyDictionary<string,Type> DynamicFields(ReportDynamicContract c)
    {
        if(c.Fields is null || c.Fields.Length is <1 or >40 || c.Title is null || c.Title.Length is <1 or >100 ||
            c.Title.Any(ch=>char.IsControl(ch)||ch is '[' or ']') || !Hash(c.SourceStamp)||!Hash(c.PolicyHash))
            throw Reject("Dynamic layout requires a current approved field catalogue (up to 40 fields).");
        var result=new Dictionary<string,Type>(StringComparer.Ordinal);
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var f in c.Fields)
        {
            if(f is null || f.Name is null || !Identifier().IsMatch(f.Name)||!names.Add(f.Name)||f.Label is null||
                f.Label.Length is <1 or >100||f.Label.Any(ch=>char.IsControl(ch)||ch is '[' or ']'))
                throw Reject("Unsupported dynamic field definition.");
            result.Add(f.Name,f.Kind switch
            {
                DynamicReportColumnKind.Text=>typeof(string),
                DynamicReportColumnKind.Date or DynamicReportColumnKind.DateTime=>typeof(DateTime),
                DynamicReportColumnKind.Integer=>typeof(long),
                DynamicReportColumnKind.Decimal=>typeof(decimal),
                DynamicReportColumnKind.Boolean=>typeof(bool),
                DynamicReportColumnKind.Guid=>typeof(Guid),
                _=>throw Reject("Unsupported dynamic field type.")
            });
        }
        return result;
        static bool Hash(string? h)=>h is {Length:64}&&h.All(Uri.IsHexDigit);
    }

    public static ReportLayoutDocument CreateDynamic(string module,string docType,ReportDynamicContract contract) =>
        DynamicBaseline(DynamicTarget(module,docType),contract);

    private static ReportLayoutDocument DynamicBaseline(string target,ReportDynamicContract contract)
    {
        var parts=target[2..].Split('/');
        if(parts.Length!=2||!SupportsDynamic(parts[0],"D:"+parts[1])) throw Reject("Invalid dynamic target.");
        _=DynamicFields(contract);
        var detail=new List<ReportLayoutControl>();
        for(var i=0;i<contract.Fields.Length;i++)
        {
            var f=contract.Fields[i];
            var x=(i%2)*363f; var y=(i/2)*27f;
            detail.Add(Label("fieldCap"+i,x,y,125,25,f.Label,null,null,true));
            var format=f.Kind switch {DynamicReportColumnKind.Date=>"{0:dd/MM/yyyy}",DynamicReportColumnKind.Decimal=>"{0:0.####}",_=>null};
            detail.Add(Label("fieldVal"+i,x+125,y,235,25,null,f.Name,format,false));
        }
        return new(target,contract.Title,826.77167f,1169.2914f,50,50,50,50,
        [
            new("TopMarginBand","TopMargin",50,false,[]),
            new("BottomMarginBand","BottomMargin",50,false,[]),
            new("ReportHeaderBand","ReportHeader",40,false,[Label("ReportTitle",0,0,726,35,contract.Title,null,null,true,18)]),
            new("PageHeaderBand","PageHeader",1,false,[]),
            new("DetailBand","Detail",MathF.Ceiling(contract.Fields.Length/2f)*27+8,true,[..detail]),
            new("ReportFooterBand","ReportFooter",1,false,[]),
            new("PageFooterBand","PageFooter",25,false,[new("XRPageInfo","PageNumber",526,2,200,20,null,null,"Page {0} of {1}","TopRight",9,false,null,null)])
        ],contract);
    }
    private static ReportLayoutControl Label(string name,float x,float y,float w,float h,string? text,string? field,string? format,bool bold,float size=9) =>
        new("XRLabel",name,x,y,w,h,text,field,format,"TopLeft",size,bold,null,null);

    // Only a synthetic envelope for the shared strict XML band parser. The native
    // designer candidate is still compared against its server-issued seed.
    private static XDocument DynamicSeedXml(ReportLayoutDocument layout)
    {
        var root=new XElement("XtraReportsLayoutSerializer",new XAttribute("SerializerVersion","26.1.3.0"),new XAttribute("Ref","0"),
            new XAttribute("ControlType","DevExpress.XtraReports.UI.XtraReport"),new XAttribute("DisplayName",layout.Title),new XAttribute("Margins","50, 50, 50, 50"),
            new XAttribute("PaperKind","A4"),new XAttribute("PageWidthF","826.77167"),new XAttribute("PageHeightF","1169.2914"),
            new XAttribute("Version","26.1"),new XAttribute("DataMember","Lines"),new XElement("Bands"));
        return new XDocument(root);
    }
}
