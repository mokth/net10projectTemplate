using System.Globalization;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace ErpWeb.Core.Reporting;

// Data-only layout contract. Never contains vendor objects or data sources.
public sealed record ReportLayoutDocument(string Target, string Title, float Width, float Height,
    float Left, float Right, float Top, float Bottom, ReportLayoutBand[] Bands,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] ReportDynamicContract? Dynamic = null);
public sealed record ReportLayoutBand(string Kind, string Name, float Height, bool KeepTogether, ReportLayoutControl[] Controls);
public sealed record ReportLayoutControl(string Kind, string Name, float X, float Y, float Width, float Height,
    string? Text, string? Field, string? Format, string? Alignment, float? FontSize, bool Bold,
    int? ForeArgb, int? BackArgb);

public static partial class ReportLayoutCodec
{
    public const string Invoice = "SA_INVOICE";
    public const string PurchaseOrder = "PO_ORDER";
    public const int MaxBytes = 2 * 1024 * 1024;
    private static readonly string[] BandKinds = [
        "TopMarginBand", "BottomMarginBand", "ReportHeaderBand", "PageHeaderBand",
        "DetailBand", "ReportFooterBand", "PageFooterBand"];
    private static readonly string[] CommonFields = [
        "Header_CompanyName", "Header_CompanyAddress1", "Header_CompanyAddress2",
        "Header_CompanyPhone", "Header_ShipName", "Header_ShipAddress1", "Header_ShipAddress2",
        "Header_Status", "ICode", "Line", "NetAmount", "Header_Taxes"];
    private static readonly string[] OptionalFields = ["Header_CompanyLegalName", "Header_CompanyRegistrationNo", "Header_CompanyAddress3"];
    private static readonly string[] InvoiceFields = [
        "Header_InvNo", "Header_InvDate", "Header_DueDate", "Header_PoNo", "Header_InvName",
        "Header_InvAddress1", "Header_InvAddress2", "Header_InvCity", "IDesc", "StdUom",
        "Qty", "UnitPrice", "Header_Currency", "Header_GrossAmnt", "Header_TotAmnt"];
    private static readonly string[] PoFields = [
        "Header_PoNo", "Header_PoRelNo", "Header_PoDate", "Header_TermCode", "Header_VendName",
        "Header_VendAddress1", "Header_VendAddress2", "Header_VendCity", "PoDesc", "PurchaseUom",
        "PoPurQty", "PoUnitPrice", "Header_CurCode", "Header_Gross", "Header_Total"];

    public static IReadOnlyDictionary<string, Type> Fields(string target)
    {
        if (target is not (Invoice or PurchaseOrder))
        {
            // The embedded, shipped standard layout is the field allowlist;
            // never derive a contract from the customer's view or candidate.
            var xml = ReadSeedXml(BaselineBytes(target));
            var fields = xml.Descendants("ExpressionBindings").Elements()
                .Select(e => new { Name = Required(e, "Expression").Trim('[',']'), Format = Optional(e.Parent!.Parent!, "TextFormatString") })
                .GroupBy(e => e.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => FieldType(g.Key, g.First().Format), StringComparer.Ordinal);
            foreach (var field in OptionalFields) fields.TryAdd(field, typeof(string));
            if (fields.Count is < 1 or > 100 || fields.Keys.Any(f => !Identifier().IsMatch(f))) throw Reject("Invalid standard field catalogue.");
            return fields;
        }
        var additional = target switch { Invoice => InvoiceFields, PurchaseOrder => PoFields,
            _ => throw Reject("Unknown pilot target.") };
        return CommonFields.Concat(additional).Concat(OptionalFields).ToDictionary(f => f, f => f switch
        {
            "Line" => target == Invoice ? typeof(int) : typeof(short),
            "Header_PoRelNo" => typeof(short),
            "Header_InvDate" or "Header_DueDate" or "Header_PoDate" => typeof(DateTime),
            "NetAmount" or "Header_Taxes" or "Qty" or "UnitPrice" or "Header_GrossAmnt" or
                "Header_TotAmnt" or "PoPurQty" or "PoUnitPrice" or "Header_Gross" or "Header_Total" => typeof(decimal),
            _ => typeof(string)
        }, StringComparer.Ordinal);
    }

    private static Type FieldType(string name, string? format) =>
        name is "Line" or "Header_CustRel" or "Header_BatchNo" ? typeof(int) :
        format == "{0:dd/MM/yyyy}" ? typeof(DateTime) :
        format is "{0:N2}" or "{0:N4}" or "{0:0.####}" || name is "Header_GoodQty" or "Header_ScrapQty" or "Header_RejectQty"
            ? typeof(decimal) : typeof(string);

    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 32, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static string Target(string module, string docType)
    {
        if (SupportsDynamic(module,docType)) return DynamicTarget(module,docType);
        if (!ReportRegistry.TryResolve(module, docType, out var d) || !Supports(d.Module, d.DocType))
            throw Reject("No reviewed standard layout exists for this transaction.");
        return d.MenuCode is Invoice or PurchaseOrder ? d.MenuCode : d.Module + "/" + d.DocType;
    }

    public static bool Supports(string module, string docType) =>
        ReportRegistry.TryResolve(module, docType, out var d) && BaselineResource(d.Module,d.DocType) is not null;

    public static bool HasProtectedStarter(string module,string docType) => (module,docType) switch
    {
        (ReportModules.Sales,ReportDocTypes.Quotation or ReportDocTypes.DeliveryRequest)=>true,
        (ReportModules.Procurement,ReportDocTypes.SelfBilledInvoice or ReportDocTypes.SelfBilledCreditNote or ReportDocTypes.SelfBilledDebitNote or ReportDocTypes.Sourcing)=>true,
        (ReportModules.Qa,ReportDocTypes.QualityCase)=>true,
        (ReportModules.SubCon,ReportDocTypes.SendOut or ReportDocTypes.ReceiveBack)=>true,
        _=>false
    };
    internal static byte[] ProtectedStarterBytes(string module,string docType) =>
        HasProtectedStarter(module,docType)?BaselineBytes(Target(module,docType)):throw Reject("No protected starter.");
    private static ReportDescriptor Descriptor(string target)
    {
        var descriptor = ReportRegistry.All.SingleOrDefault(d =>
            (d.Module + "/" + d.DocType == target) || (target is Invoice or PurchaseOrder && d.MenuCode == target));
        return descriptor ?? throw Reject("Unknown layout target.");
    }
    private static string? BaselineResource(string module,string docType)
    {
        var name="ReportLayoutBaseline."+module+"/"+docType+"/"+docType+".repx";
        return typeof(ReportLayoutCodec).Assembly.GetManifestResourceNames().SingleOrDefault(n => n.Replace('\\','/')==name);
    }
    private static byte[] BaselineBytes(string target)
    {
        var d=Descriptor(target);
        var resource=BaselineResource(d.Module,d.DocType) ?? throw Reject("Frozen layout baseline unavailable.");
        using var stream = typeof(ReportLayoutCodec).Assembly.GetManifestResourceStream(resource) ?? throw Reject("Frozen layout baseline unavailable.");
        using var copy = new MemoryStream(); stream.CopyTo(copy);
        return copy.ToArray();
    }
    private static ReportLayoutDocument Baseline(string target) => Import(target,BaselineBytes(target));

    private static XDocument ReadSeedXml(byte[] bytes)
    {
        if(bytes.Length is <1 or >MaxBytes) throw Reject("Seed size out of bounds.");
        using var reader=XmlReader.Create(new MemoryStream(bytes,false),new XmlReaderSettings
            {DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=MaxBytes,MaxCharactersFromEntities=0});
        return XDocument.Load(reader,LoadOptions.None);
    }

    public static byte[] ContractHash(string target) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        Format = 1, Target = target, Baseline = Baseline(target),
        Fields = Fields(target).OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new { x.Key, Type = x.Value.FullName }),
        Policy = target is Invoice or PurchaseOrder ? "pilot-v1-fixed-field-semantics-and-bounded-captions" : "standard-v1-fixed-field-semantics"
    }, JsonOptions));

    public static ReportLayoutDocument ImportTrusted(string target, byte[] bytes) => Validate(Import(target, bytes), target);

    public static string Encode(ReportLayoutDocument layout, string target) => JsonSerializer.Serialize(Validate(layout, target), JsonOptions);

    public static ReportLayoutDocument Decode(string json, string target)
    {
        // Envelope guard, including duplicate names before typed deserialization.
        _ = new ReportLayoutPayload(1, json, new byte[32]).CheckedCopy();
        try
        {
            var result = JsonSerializer.Deserialize<ReportLayoutDocument>(json, JsonOptions) ?? throw Reject("Missing layout.");
            return Validate(result, target);
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid typed layout.", ex); }
    }

    // Visual editing may move, resize and style all reviewed controls and resize
    // bands, but never remove or rebind document fields or rewrite money captions.
    public static ReportLayoutDocument Validate(ReportLayoutDocument layout, string target)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (IsDynamicTarget(target)!=(layout.Dynamic is not null)) throw Reject("Layout kind mismatch.");
        var seed = layout.Dynamic is null ? Baseline(target) : DynamicBaseline(target,layout.Dynamic);
        if (layout.Target != target || layout.Title != seed.Title || layout.Width != seed.Width || layout.Height != seed.Height ||
            layout.Left != seed.Left || layout.Right != seed.Right || layout.Top != seed.Top || layout.Bottom != seed.Bottom ||
            layout.Bands is null || layout.Bands.Length != seed.Bands.Length) throw Reject("Unsupported page or band profile.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var extras = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ReportLayoutBand>();
        for (var i = 0; i < seed.Bands.Length; i++)
        {
            var baseline = seed.Bands[i]; var band = layout.Bands[i];
            if (band is null || band.Kind != baseline.Kind || band.Name != baseline.Name || !float.IsFinite(band.Height) ||
                band.Height < 1 || band.Height > 650 || (band.Kind is "TopMarginBand" or "BottomMarginBand" or "PageFooterBand" && band.Height != baseline.Height) ||
                band.KeepTogether != baseline.KeepTogether || band.Controls is null || band.Controls.Length < baseline.Controls.Length ||
                band.Controls.Length > baseline.Controls.Length + (band.Kind is "ReportHeaderBand" or "ReportFooterBand" ? 12 : 0) || !names.Add(band.Name))
                throw Reject("Unsupported band change.");
            if (band.Controls.Any(c => c is null || c.Name is null || !Identifier().IsMatch(c.Name) || !names.Add(c.Name) || c.Name=="ServerCopyMark"))
                throw Reject("Invalid or duplicate control name.");
            var incoming=band.Controls.ToDictionary(c=>c.Name,StringComparer.Ordinal);
            var controls = new List<ReportLayoutControl>();
            foreach (var original in baseline.Controls)
            {
                if (!incoming.Remove(original.Name,out var c) || c.Kind != original.Kind || c.Field != original.Field ||
                    c.Format != original.Format || !Finite(c))
                    throw Reject("Protected control identity, binding or format changed.");
                if (c.Text != original.Text && !(original.Field is null && EditableCaption(original.Name) && CaptionAllowed(c,original)))
                    throw Reject("Protected caption cannot change: " + c.Name);
                if (c.Kind!="XRLine" && (c.Width < original.Width*.7f || c.Height < original.Height*.85f))
                    throw Reject("Protected control is too small: " + c.Name);
                ValidateVisual(c,band,layout);
                controls.Add(c);
            }
            foreach (var c in incoming.Values.OrderBy(x=>x.Name,StringComparer.Ordinal))
            {
                if (band.Kind is not ("ReportHeaderBand" or "ReportFooterBand") || c.Format is not null ||
                    (c.Kind=="XRLabel" ? c.Field is null ? !SafeAddedText(c.Text) :
                        layout.Dynamic is not null || band.Kind!="ReportHeaderBand" || !OptionalFields.Contains(c.Field,StringComparer.Ordinal) ||
                        !extras.Add(c.Field) || c.Text is not null || c.Width<100 :
                        c.Kind!="XRLine" || c.Field is not null || c.Text is not null))
                    throw Reject("Unsupported additional control or field.");
                ValidateVisual(c,band,layout);
                controls.Add(c);
            }
            for(var a=0;a<controls.Count;a++)
                for(var b=a+1;b<controls.Count;b++)
                    if(Overlap(controls[a],controls[b]))
                    {
                        var oldA=baseline.Controls.FirstOrDefault(c=>c.Name==controls[a].Name);
                        var oldB=baseline.Controls.FirstOrDefault(c=>c.Name==controls[b].Name);
                        if(oldA is null||oldB is null||!SameGeometry(oldA,controls[a])||!SameGeometry(oldB,controls[b]))
                            throw Reject($"Controls overlap: {controls[a].Name} and {controls[b].Name}.");
                    }
            // Preserve the visual relationship between identity/amount captions
            // and values. A layout must not label one value as another.
            foreach(var cap in controls.Where(c=>c.Field is null&&c.Kind=="XRLabel"))
            {
                var valueName=cap.Name.Replace("Cap","Val",StringComparison.Ordinal);
                if(valueName==cap.Name) continue;
                var val=controls.FirstOrDefault(c=>c.Name==valueName&&c.Field is not null);
                if(val is not null && (Math.Abs(cap.Y-val.Y)>3 || cap.X+cap.Width>val.X+.2f || val.X-(cap.X+cap.Width)>25))
                    throw Reject("Keep the caption beside its value: "+cap.Name);
            }
            result.Add(band with { Controls = controls.ToArray() });
        }
        var headings=result.Single(b=>b.Kind=="PageHeaderBand").Controls;
        var details=result.Single(b=>b.Kind=="DetailBand").Controls;
        foreach(var heading in headings.Where(c=>c.Name.StartsWith("colHdr",StringComparison.Ordinal)))
        {
            var detail=details.FirstOrDefault(c=>c.Name=="colVal"+heading.Name[6..]);
            if(detail is not null && (Math.Abs(detail.X-heading.X)>.5f||Math.Abs(detail.Width-heading.Width)>.5f))
                throw Reject("Align the column heading with its detail: "+heading.Name);
        }
        return layout with { Bands = result.ToArray() };
    }

    private static void ValidateVisual(ReportLayoutControl c,ReportLayoutBand band,ReportLayoutDocument layout)
    {
        if(!Finite(c)||c.X<0||c.Y<0||c.X+c.Width>layout.Width-layout.Left-layout.Right+.5f||c.Y+c.Height>band.Height+.5f)
            throw Reject("Control outside page/band: "+c.Name);
        if(band.Kind=="PageFooterBand" && c.X<500 && c.Y<20) throw Reject("The copy status area is reserved.");
        if(c.Kind=="XRLine")
        {
            if(c.FontSize is not null||c.Alignment is not null||c.BackArgb is not null||c.Height>10||!Opaque(c.ForeArgb))
                throw Reject("Unsupported line appearance.");
            return;
        }
        if(c.FontSize is not float size||!float.IsFinite(size)||size<8||size>24||c.Height<size*1.25f||
            c.Alignment is not (null or "TopLeft" or "TopCenter" or "TopRight" or "MiddleLeft" or "MiddleCenter" or "MiddleRight" or "BottomLeft" or "BottomCenter" or "BottomRight")||
            !Opaque(c.ForeArgb)||!Opaque(c.BackArgb)||Contrast(c.ForeArgb??unchecked((int)0xff000000),c.BackArgb??unchecked((int)0xffffffff))<3)
            throw Reject("Unreadable or unsupported text appearance: "+c.Name);
    }
    private static bool Opaque(int? value)=>value is null || ((uint)value.Value>>24)==255;
    private static double Contrast(int foreground,int background)
    {
        static double L(int c)
        {
            static double Linear(int n){var v=n/255d;return v<=.04045?v/12.92:Math.Pow((v+.055)/1.055,2.4);}
            return .2126*Linear((c>>16)&255)+.7152*Linear((c>>8)&255)+.0722*Linear(c&255);
        }
        var a=L(foreground);var b=L(background);return (Math.Max(a,b)+.05)/(Math.Min(a,b)+.05);
    }
    private static bool SafeAddedText(string? text)=>!string.IsNullOrWhiteSpace(text)&&text.Length<=100&&
        !text.Any(c=>char.IsControl(c)||c is '[' or ']')&&
        !new[]{"ORIGINAL","COPY","DRAFT","TAX","TOTAL","PRICE","AMOUNT","PAID","APPROVED","SUBTOTAL","GROSS","LHDN"}.Any(x=>text.Contains(x,StringComparison.OrdinalIgnoreCase));
    private static bool SameGeometry(ReportLayoutControl a,ReportLayoutControl b)=>a.X==b.X&&a.Y==b.Y&&a.Width==b.Width&&a.Height==b.Height;

    private static bool EditableCaption(string name) => name is "colHdr0" or "colHdr1" or "colHdr2" or "colHdr3" or "colHdr6" or "lblSigLeft" or "lblSigRight";
    private static bool CaptionAllowed(ReportLayoutControl c, ReportLayoutControl original)
    {
        if (string.IsNullOrWhiteSpace(c.Text) || c.Text.Length > 48 || c.Text.Any(char.IsControl) || c.Text.Contains('[') || c.Text.Contains(']')) return false;
        // Financial meaning must not be changed to a different amount.
        if (original.Text == "Net Amount") return c.Text is "Net Amount" or "Line Net" or "Net (Excl. Tax)";
        return c.Text == original.Text || c.Name switch
        {
            "colHdr0" when original.Text is "#" or "Line" => c.Text is "No." or "Line",
            "colHdr1" when original.Text == "Item Code" => c.Text is "Item" or "Code" or "Product Code",
            "colHdr2" when original.Text == "Description" => c.Text is "Item Description" or "Product Description",
            "colHdr3" when original.Text == "UOM" => c.Text is "Unit" or "Unit of Measure",
            "lblSigLeft" or "lblSigRight" => c.Text.Length <= 40 && !c.Text.Contains("ORIGINAL", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }
    private static bool Finite(ReportLayoutControl c) => new[] { c.X,c.Y,c.Width,c.Height }.All(float.IsFinite) && c.Width > 0 && c.Height > 0;
    private static bool Inside(ReportLayoutControl c, ReportLayoutControl b) => c.X >= b.X && c.Y >= b.Y && c.X+c.Width <= b.X+b.Width+.01f && c.Y+c.Height <= b.Y+b.Height+.01f;
    private static bool Overlap(ReportLayoutControl a, ReportLayoutControl b) => a.X+.1f < b.X+b.Width && b.X+.1f < a.X+a.Width && a.Y+.1f < b.Y+b.Height && b.Y+.1f < a.Y+a.Height;

    public static DataSet Project(ReportLayoutDocument layout, DataSet input)
    {
        layout = Validate(layout, layout.Target);
        var source = input.Tables["Lines"] ?? throw Reject("Missing report lines.");
        if (source.Rows.Count is < 1 or > 2000) throw Reject("Report row count is outside the supported range.");
        var fields = Fields(layout);
        var used = layout.Bands.SelectMany(b => b.Controls).Select(c => c.Field).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var lines = new DataTable("Lines");
        foreach (var field in used)
        {
            var column = source.Columns.Cast<DataColumn>().SingleOrDefault(c => c.ColumnName == field);
            if (column is null || !Compatible(column.DataType,fields[field])) throw Reject("Missing or incompatible report field: " + field);
            lines.Columns.Add(field, fields[field]);
        }
        foreach (DataRow row in source.Rows)
        {
            var values = used.Select(f => Normalize(row[f],fields[f])).ToArray();
            lines.Rows.Add(values);
        }
        var result = new DataSet(); result.Tables.Add(lines); return result;
    }

    private static bool Integer(Type t)=>t==typeof(byte)||t==typeof(short)||t==typeof(int)||t==typeof(long);
    private static bool Compatible(Type source,Type target)=>source==target || Integer(source)&&(Integer(target)||target==typeof(decimal)) ||
        source==typeof(DateOnly)&&target==typeof(DateTime);
    private static object Normalize(object value,Type target)
    {
        if(value==DBNull.Value || value.GetType()==target) return value;
        if(value is DateOnly date && target==typeof(DateTime)) return date.ToDateTime(TimeOnly.MinValue);
        if(!Compatible(value.GetType(),target)) throw Reject("Incompatible report data.");
        try { return Convert.ChangeType(value,target,CultureInfo.InvariantCulture); }
        catch(OverflowException) { throw Reject("Report field exceeds the reviewed numeric range."); }
    }

    /// <summary>Inspect native controls as inert XML using the same strict typed parser as the standard template.</summary>
    internal static ReportLayoutDocument ImportNativeBands(ReportLayoutDocument prior,XElement bands)
    {
        var target=prior.Target;
        var source=prior.Dynamic is null?ReadSeedXml(BaselineBytes(target)):DynamicSeedXml(prior);
        var root=source.Root!;
        root.Element("Bands")!.ReplaceWith(new XElement(bands));
        // Serializer item/ref ordinals are transport bookkeeping, not contract
        // identities. Rebuild only those ordinals; every other property is
        // checked by Import and Validate. No vendor object is deserialized.
        var count=1;
        foreach(var node in root.DescendantsAndSelf().Where(x=>x.Attribute("Ref") is not null))
            node.SetAttributeValue("Ref",count++);
        foreach(var container in root.Descendants().Where(x=>x.Name.LocalName is "Bands" or "Controls" or "ExpressionBindings"))
        {
            var n=0;
            foreach(var child in container.Elements())
            {
                if(!Regex.IsMatch(child.Name.LocalName,"^Item[0-9]+$")||child.Name.Namespace!=XNamespace.None) throw Reject("Unsupported native collection.");
                child.Name="Item"+(++n).ToString(CultureInfo.InvariantCulture);
            }
        }
        return Validate(Import(target,Encoding.UTF8.GetBytes(source.ToString(SaveOptions.DisableFormatting)),prior.Dynamic),target);
    }

    public static DataSet CreateSample(string target) => CreateSample(Fields(target));
    public static DataSet CreateSample(ReportLayoutDocument layout) => CreateSample(Fields(layout),layout.Dynamic is not null);
    private static DataSet CreateSample(IReadOnlyDictionary<string,Type> fields,bool dynamic=false)
    { var lines = new DataTable("Lines");
        foreach (var field in fields) lines.Columns.Add(field.Key, field.Value);
        for (var n=1;n<=2;n++)
        {
            var row=lines.NewRow();
            foreach (var field in fields)
            {
                var key=field.Key;
                row[key] = (dynamic?"":key) switch
                {
                    "Header_CompanyName" => "Sample Trading Sdn. Bhd.", "Header_CompanyLegalName" => "Sample Trading Sdn. Bhd.",
                    "Header_CompanyRegistrationNo" => "SAMPLE-REG", "Header_Status" => "NEW", "Header_Currency" or "Header_CurCode" => "MYR",
                    "Header_Gross" or "Header_GrossAmnt" => 100m, "Header_Taxes" => 6m, "Header_Total" or "Header_TotAmnt" => 106m,
                    "Header_InvNo" or "Header_PoNo" => "SAMPLE-001", "Header_PoRelNo" => (short)1,
                    "Qty" or "PoPurQty" => 2m, "UnitPrice" or "PoUnitPrice" => 25m, "NetAmount" => 50m,
                    "ICode" => "ITEM-"+n, "IDesc" or "PoDesc" => "Sample item "+n, "StdUom" or "PurchaseUom" => "PCS",
                    _ when field.Value == typeof(DateTime) => new DateTime(2026,12,1),
                    _ when field.Value == typeof(short) => (short)n, _ when field.Value == typeof(int) => n,
                    _ when field.Value == typeof(decimal) => 0m, _ when field.Value == typeof(long) => (long)n, _ when field.Value == typeof(bool) => true, _ when field.Value == typeof(Guid) => Guid.Empty, _ => "Sample"
                };
            }
            lines.Rows.Add(row);
        }
        var result=new DataSet(); result.Tables.Add(lines); return result;
    }

    private static ReportLayoutDocument Import(string target, byte[] bytes, ReportDynamicContract? dynamic = null)
    {
        var fields = dynamic is null?Fields(target):DynamicFields(dynamic);
        if (bytes.Length is < 1 or > MaxBytes) throw Reject("Seed size out of bounds.");
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = MaxBytes, MaxCharactersFromEntities = 0
        });
        // Bound depth before constructing an inert tree. No vendor parsing.
        using (var depthReader = XmlReader.Create(new MemoryStream(bytes, writable: false),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = MaxBytes, MaxCharactersFromEntities = 0 }))
            while (depthReader.Read()) if (depthReader.Depth > 12) throw Reject("Seed is too deeply nested.");
        var document = XDocument.Load(reader, LoadOptions.None);
        var root = document.Root ?? throw Reject("Missing root.");
        Node(root, "XtraReportsLayoutSerializer", "SerializerVersion Ref ControlType DisplayName Margins PaperKind PageWidthF PageHeightF Version DataMember");
        var standard = (dynamic is null?ReadSeedXml(BaselineBytes(target)):DynamicSeedXml(DynamicBaseline(target,dynamic))).Root ?? throw Reject("Missing standard root.");
        if (Required(root, "ControlType") != Required(standard,"ControlType") ||
            Required(root, "DataMember") != Required(standard,"DataMember") ||
            Required(root, "SerializerVersion") != "26.1.3.0" ||
            Required(root, "Version") != "26.1" || Required(root, "PaperKind") != "A4" ||
            Required(root, "DisplayName") != Required(standard,"DisplayName"))
            throw Reject("Unreviewed root type, serializer, source or page profile.");
        var margins = Numbers(Required(root, "Margins"), 4);
        var width = Number(Required(root, "PageWidthF"));
        var height = Number(Required(root, "PageHeightF"));
        if (Math.Abs(width - 826.77167f) > .01f || Math.Abs(height - 1169.2914f) > .01f ||
            margins.Any(m => m != 50)) throw Reject("Unexpected paper dimensions.");
        var bandContainer = OnlyChild(root, "Bands");
        Node(bandContainer, "Bands", "");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var references = new HashSet<string>(StringComparer.Ordinal);
        void Ref(XElement element)
        {
            var value = Required(element, "Ref");
            if (!Regex.IsMatch(value, "^[0-9]{1,6}$", RegexOptions.CultureInvariant) ||
                !references.Add(value)) throw Reject("Duplicate or invalid serializer reference.");
        }
        Ref(root);
        string Name(XElement element)
        {
            var name = Required(element, "Name");
            if (!Identifier().IsMatch(name) || !names.Add(name)) throw Reject("Duplicate or invalid control name.");
            return name;
        }
        var bands = new List<ReportLayoutBand>();
        var count = 0;
        foreach (var band in Items(bandContainer))
        {
            Node(band, band.Name.LocalName, "Ref ControlType Name HeightF KeepTogether Dpi Padding TextAlignment");
            Ref(band);
            ValidateBenignLayoutAttrs(band, null);
            var kind = Required(band, "ControlType");
            if (bands.Count >= BandKinds.Length || kind != BandKinds[bands.Count])
                throw Reject("Unreviewed band sequence.");
            var name = Name(band);
            var bandHeight = Number(Required(band, "HeightF"));
            var keep = Optional(band, "KeepTogether");
            if (keep is not null && (kind != "DetailBand" || keep != "true"))
                throw Reject("Unreviewed band behavior.");
            if (bandHeight <= 0 || bandHeight > height - margins[2] - margins[3])
                throw Reject("Band outside paper bounds.");
            var controls = new List<ReportLayoutControl>();
            var bandChildren = ChildrenWithoutStylePriority(band, Ref);
            if (bandChildren.Length > 0)
            {
                if (kind is "TopMarginBand" or "BottomMarginBand") throw Reject("Margin controls not in profile.");
                if (bandChildren.Length != 1 || bandChildren[0].Name != "Controls") throw Reject("Unexpected child of " + band.Name);
                var controlContainer = bandChildren[0];
                Node(controlContainer, "Controls", "");
                foreach (var control in Items(controlContainer))
                {
                    if (++count > 500) throw Reject("Control limit exceeded.");
                    var type = Required(control, "ControlType");
                    const string geometry = "Ref ControlType Name LocationFloat SizeF";
                    Node(control, control.Name.LocalName, type switch
                    {
                        "XRLabel" => geometry + " Text TextAlignment TextFormatString Font BackColor ForeColor Multiline Padding CanGrow CanShrink WordWrap Dpi AnchorVertical AnchorHorizontal",
                        "XRLine" => geometry + " ForeColor LineWidth LineStyle LineDirection Padding Dpi AnchorVertical AnchorHorizontal",
                        "XRPageInfo" => geometry + " TextAlignment TextFormatString Font PageInfo Padding Dpi",
                        _ => throw Reject("Unsupported control: " + type)
                    });
                    Ref(control);
                    ValidateBenignLayoutAttrs(control, type);
                    var controlName = Name(control);
                    var xy = Numbers(Required(control, "LocationFloat"), 2);
                    var wh = Numbers(Required(control, "SizeF"), 2);
                    // Current A4 seeds round the usable width to whole report units.
                    if (wh.Any(n => n <= 0) || xy[0] + wh[0] > width - margins[0] - margins[1] + .5f ||
                        xy[1] + wh[1] > bandHeight + .5f) throw Reject("Control outside review profile bounds: " + controlName);
                    var text = Optional(control, "Text");
                    var format = Optional(control, "TextFormatString");
                    var alignment = Optional(control, "TextAlignment");
                    if (alignment is not (null or "TopLeft" or "TopRight" or "TopCenter" or "MiddleLeft" or "MiddleCenter" or "MiddleRight" or "BottomLeft" or "BottomCenter" or "BottomRight")) throw Reject("Unreviewed text alignment.");
                    if (text is not null && (text.Length > 2000 || text.Contains('[') || text.Contains(']')))
                        throw Reject("Unreviewed literal text.");
                    if (format is not (null or "{0:N2}" or "{0:N4}" or "{0:dd/MM/yyyy}" or "{0:0.####}" or "Page {0} of {1}"))
                        throw Reject("Unreviewed field format.");
                    if ((type == "XRPageInfo") != (format == "Page {0} of {1}")) throw Reject("Invalid page-info format.");
                    float? fontSize = null;
                    var bold = false;
                    var font = Optional(control, "Font");
                    if (font is not null)
                    {
                        var match = FontPattern().Match(font);
                        if (!match.Success) throw Reject("Unreviewed font.");
                        fontSize = Number(match.Groups[1].Value);
                        bold = string.Equals(match.Groups[2].Value, "Bold", StringComparison.Ordinal);
                        if (fontSize is < 8 or > 24) throw Reject("Font size out of permitted range.");
                    }
                    else if (type is "XRLabel" or "XRPageInfo")
                    {
                        // Controls dropped from the DevExpress toolbox inherit the report root font (Arial, 9pt).
                        fontSize = 9f;
                    }
                    string? field = null;
                    var controlChildren = ChildrenWithoutStylePriority(control, Ref);
                    if (controlChildren.Length > 0)
                    {
                        if (type != "XRLabel" || !string.IsNullOrEmpty(text)) throw Reject("Unsupported binding context.");
                        text = null;
                        if (controlChildren.Length != 1 || controlChildren[0].Name != "ExpressionBindings")
                            throw Reject("Unexpected child of " + control.Name);
                        var bindings = controlChildren[0];
                        Node(bindings, "ExpressionBindings", "");
                        var binding = Items(bindings).SingleOrDefault() ?? throw Reject("Missing binding.");
                        Node(binding, "Item1", "Ref EventName PropertyName Expression");
                        Ref(binding);
                        if (binding.HasElements || Required(binding, "EventName") != "BeforePrint" ||
                            Required(binding, "PropertyName") != "Text") throw Reject("Unsupported expression event.");
                        var expression = Required(binding, "Expression");
                        if (expression.Length < 3 || expression[0] != '[' || expression[^1] != ']' ||
                            !fields.ContainsKey(field = expression[1..^1])) throw Reject("Unapproved field expression.");
                    }
                    controls.Add(new(type, controlName, xy[0], xy[1], wh[0], wh[1], text, field, format,
                        alignment, fontSize, bold, ColorArgb(Optional(control, "ForeColor")), ColorArgb(Optional(control, "BackColor"))));
                }
            }
            bands.Add(new(kind, name, bandHeight, keep == "true", controls.ToArray()));
        }
        if (bands.Count != BandKinds.Length || bands[0].Height != margins[2] || bands[1].Height != margins[3])
            throw Reject("Missing or incompatible bands.");
        var actualFields = bands.SelectMany(b => b.Controls).Select(c => c.Field).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (!fields.Keys.Where(f => !OptionalFields.Contains(f, StringComparer.Ordinal)).All(actualFields.Contains)) throw Reject("Pilot source field dependencies changed.");
        return new(target, Required(root, "DisplayName"), width, height, margins[0], margins[1], margins[2], margins[3], bands.ToArray(),dynamic);
    }

    private static XElement[] ChildrenWithoutStylePriority(XElement element, Action<XElement> checkRef)
    {
        var children = element.Elements().ToArray();
        var remaining = new List<XElement>(children.Length);
        var seenStylePriority = false;
        foreach (var child in children)
        {
            if (child.Name == "StylePriority")
            {
                if (seenStylePriority || child.HasElements) throw Reject("Unexpected StylePriority element.");
                seenStylePriority = true;
                Node(child, "StylePriority", "Ref UseFont UseForeColor UseBackColor UseTextAlignment UsePadding UseBorders UseBorderColor UseBorderWidth UseBorderDashStyle");
                checkRef(child);
                foreach (var attr in child.Attributes().Where(a => a.Name.LocalName != "Ref"))
                    if (attr.Value is not ("true" or "false")) throw Reject("Invalid StylePriority flag.");
                continue;
            }
            remaining.Add(child);
        }
        return remaining.ToArray();
    }
    private static void ValidateBenignLayoutAttrs(XElement element, string? controlType)
    {
        if (Optional(element, "Dpi") is { } dpi && Number(dpi) != 100f) throw Reject("Unsupported report DPI.");
        if (Optional(element, "Padding") is { } padding) _ = Numbers(padding, 5);
        foreach (var flag in new[] { "Multiline", "CanGrow", "CanShrink", "WordWrap" })
            if (Optional(element, flag) is { } val && val is not ("true" or "false")) throw Reject("Invalid layout boolean attribute.");
        if (Optional(element, "AnchorVertical") is { } av && av is not ("None" or "Top" or "Bottom" or "Both")) throw Reject("Unsupported vertical anchor.");
        if (Optional(element, "AnchorHorizontal") is { } ah && ah is not ("None" or "Left" or "Right" or "Both")) throw Reject("Unsupported horizontal anchor.");
        if (controlType == "XRLine")
        {
            if (Optional(element, "LineDirection") is { } dir && dir != "Horizontal") throw Reject("Only horizontal lines are supported.");
            if (Optional(element, "LineWidth") is { } lw && Number(lw) is < 1 or > 10) throw Reject("Unsupported line width.");
            if (Optional(element, "LineStyle") is { } ls && ls is not ("Solid" or "Dash" or "Dot" or "DashDot" or "DashDotDot")) throw Reject("Unsupported line style.");
        }
        if (controlType == "XRPageInfo" && Optional(element, "PageInfo") is { } pi && pi != "NumberOfTotal")
            throw Reject("Unsupported page-info mode.");
    }
    private static InvalidDataException Reject(string message) => new(message);
    private static string Required(XElement e, string name) => Optional(e, name) ?? throw Reject("Missing attribute " + name);
    private static string? Optional(XElement e, string name) => e.Attribute(name)?.Value;
    private static XElement OnlyChild(XElement e, string name)
    {
        var children = e.Elements().ToArray();
        if (children.Length != 1 || children[0].Name != name) throw Reject("Unexpected child of " + e.Name);
        return children[0];
    }
    private static IEnumerable<XElement> Items(XElement e)
    {
        var i = 0;
        foreach (var child in e.Elements())
        {
            if (child.Name != "Item" + (++i).ToString(CultureInfo.InvariantCulture)) throw Reject("Unexpected item sequence.");
            yield return child;
        }
    }
    private static void Node(XElement e, string name, string allowedAttributes)
    {
        if (e.Name != name || e.Attributes().Any(a => a.IsNamespaceDeclaration || a.Name.Namespace != XNamespace.None ||
            !allowedAttributes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(a.Name.LocalName, StringComparer.Ordinal)) ||
            e.Nodes().Any(n => n is not XElement && n is not XComment && (n is not XText t || !string.IsNullOrWhiteSpace(t.Value))))
            throw Reject("Unexpected serializer content at " + e.Name);
    }
    private static float Number(string value)
    {
        if (!float.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ||
            !float.IsFinite(n) || n < 0 || n > 5000) throw Reject("Invalid numeric value.");
        return n;
    }
    private static float[] Numbers(string value, int count)
    {
        var numbers = value.Split(',').Select(v => Number(v.Trim())).ToArray();
        if (numbers.Length != count) throw Reject("Invalid coordinate or margin.");
        return numbers;
    }
    private static int? ColorArgb(string? value)
    {
        if (value is null) return null;
        if (!value.Contains(',')) { var color=System.Drawing.Color.FromName(value); if(color.IsKnownColor) return color.ToArgb(); }
        var parts = Numbers(value, 4);
        if (parts.Any(p => p > 255 || p != MathF.Truncate(p))) throw Reject("Invalid colour.");
        return unchecked(((int)parts[0] << 24) | ((int)parts[1] << 16) | ((int)parts[2] << 8) | (int)parts[3]);
    }
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
    [GeneratedRegex("^Arial, ([0-9]+(?:\\.[0-9]+)?)pt(?:, style=(Bold|Regular))?$", RegexOptions.CultureInvariant)]
    private static partial Regex FontPattern();
}

