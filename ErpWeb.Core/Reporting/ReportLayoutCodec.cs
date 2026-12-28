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
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] ReportDynamicContract? Dynamic = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] bool? Landscape = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? PaperKind = null);
public sealed record ReportLayoutBand(string Kind, string Name, float Height, bool KeepTogether, ReportLayoutControl[] Controls);
public sealed record ReportLayoutControl(string Kind, string Name, float X, float Y, float Width, float Height,
    string? Text, string? Field, string? Format, string? Alignment, float? FontSize, bool Bold,
    int? ForeArgb, int? BackArgb,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Expression = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? SummaryFunc = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? SummaryRunning = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? FontFamily = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] bool? Italic = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] bool? Underline = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Borders = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] int? BorderArgb = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] float? BorderWidth = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? LineDirection = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] float? LineWidth = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? LineStyle = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? PageInfo = null);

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

    // Visual editing may customize captions, fields, safe calculations/summaries,
    // margins, paper orientation, geometry and styling while keeping data sources,
    // approved field catalogue, copy mark and script-free rendering strictly enforced.
    public static ReportLayoutDocument Validate(ReportLayoutDocument layout, string target)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (IsDynamicTarget(target)!=(layout.Dynamic is not null)) throw Reject("Layout kind mismatch.");
        var seed = layout.Dynamic is null ? Baseline(target) : DynamicBaseline(target,layout.Dynamic);
        if (layout.Target != target || layout.Title != seed.Title ||
            !float.IsFinite(layout.Width) || !float.IsFinite(layout.Height) ||
            layout.Width is < 300 or > 2000 || layout.Height is < 300 or > 2000 ||
            !float.IsFinite(layout.Left) || !float.IsFinite(layout.Right) ||
            !float.IsFinite(layout.Top) || !float.IsFinite(layout.Bottom) ||
            layout.Left is < 0 or > 300 || layout.Right is < 0 or > 300 ||
            layout.Top is < 0 or > 300 || layout.Bottom is < 0 or > 300 ||
            layout.Left + layout.Right >= layout.Width - 100 ||
            layout.Top + layout.Bottom >= layout.Height - 100 ||
            (layout.PaperKind is not null and not ("A4" or "A5" or "Letter" or "Legal")) ||
            layout.Bands is null || layout.Bands.Length != seed.Bands.Length)
            throw Reject("Unsupported page or band profile.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var allowedFields = Fields(layout);
        var result = new List<ReportLayoutBand>();
        for (var i = 0; i < seed.Bands.Length; i++)
        {
            var baseline = seed.Bands[i]; var band = layout.Bands[i];
            if (band is null || band.Kind != baseline.Kind || band.Name != baseline.Name || !float.IsFinite(band.Height) ||
                band.Height < 0 || band.Height > 1200 ||
                (band.Kind is not ("TopMarginBand" or "BottomMarginBand") && band.Height < 1) ||
                band.Controls is null ||
                band.Controls.Length > baseline.Controls.Length + 60 || !names.Add(band.Name))
                throw Reject("Unsupported band change.");
            if (band.Kind == "TopMarginBand")
                band = band with { Height = layout.Top };
            else if (band.Kind == "BottomMarginBand")
                band = band with { Height = layout.Bottom };
            else if (band.Kind == "PageFooterBand" && band.Height < 22)
                throw Reject("Page footer must remain tall enough for the status mark.");
            if (band.Controls.Any(c => c is null || c.Name is null || !Identifier().IsMatch(c.Name) || !names.Add(c.Name) || c.Name=="ServerCopyMark"))
                throw Reject("Invalid or duplicate control name.");
            var incoming=band.Controls.ToDictionary(c=>c.Name,StringComparer.Ordinal);
            var controls = new List<ReportLayoutControl>();
            foreach (var original in baseline.Controls)
            {
                if (!incoming.Remove(original.Name, out var c))
                    continue;
                ValidateControl(c, band, layout, allowedFields);
                controls.Add(c);
            }
            foreach (var c in incoming.Values.OrderBy(x=>x.Name,StringComparer.Ordinal))
            {
                ValidateControl(c, band, layout, allowedFields);
                controls.Add(c);
            }
            result.Add(band with { Controls = controls.ToArray() });
        }
        return layout with { Bands = result.ToArray() };
    }

    private static void ValidateControl(ReportLayoutControl c, ReportLayoutBand band, ReportLayoutDocument layout, IReadOnlyDictionary<string, Type> allowedFields)
    {
        if (c.Kind is not ("XRLabel" or "XRLine" or "XRPageInfo") || !Finite(c))
            throw Reject("Unsupported control: " + c.Kind);
        if (c.Kind == "XRLabel")
        {
            if (c.Field is not null)
            {
                if (!allowedFields.ContainsKey(c.Field))
                    throw Reject("Unapproved field: " + c.Field);
                if (c.Text is not null || c.Expression is not null)
                    throw Reject("Unsupported binding context.");
            }
            else if (c.Expression is not null)
            {
                if (!ValidateExpression(c.Expression, allowedFields))
                    throw Reject("Unapproved calculation or field expression.");
                if (c.Text is not null)
                    throw Reject("Unsupported binding context.");
            }
            else if (c.Text is not null && !SafeCaptionText(c.Text))
            {
                throw Reject("Unsupported label text: " + c.Name);
            }
            if (c.SummaryFunc is not null && c.SummaryFunc is not ("Sum" or "Avg" or "Max" or "Min" or "Count" or "DCount" or "DSum" or "DAvg" or "RecordNumber"))
                throw Reject("Unsupported summary function: " + c.SummaryFunc);
            if (c.SummaryRunning is not null && c.SummaryRunning is not ("None" or "Report" or "Page" or "Group"))
                throw Reject("Unsupported summary scope: " + c.SummaryRunning);
        }
        else if (c.Kind == "XRLine")
        {
            if (c.Field is not null || c.Expression is not null || c.Text is not null)
                throw Reject("Unsupported line content.");
            if (c.LineDirection is not (null or "Horizontal" or "Vertical" or "Slant" or "BackSlant"))
                throw Reject("Unsupported line direction.");
            if (c.LineWidth is float lw && (!float.IsFinite(lw) || lw is < 0.5f or > 20f))
                throw Reject("Unsupported line width.");
            if (c.LineStyle is not (null or "Solid" or "Dash" or "Dot" or "DashDot" or "DashDotDot"))
                throw Reject("Unsupported line style.");
        }
        else if (c.Kind == "XRPageInfo")
        {
            if (c.Field is not null || c.Expression is not null || c.Text is not null)
                throw Reject("Unsupported page-info content.");
            if (c.PageInfo is not (null or "NumberOfTotal" or "Number" or "DateTime" or "RomNum" or "None"))
                throw Reject("Unsupported page-info mode.");
        }
        if (c.Format is not null && !SafeFormatString(c.Format))
            throw Reject("Unsupported format string: " + c.Format);
        if (c.FontFamily is not null && !AllowedFontFamilies.Contains(c.FontFamily, StringComparer.Ordinal))
            throw Reject("Unreviewed font family: " + c.FontFamily);
        if (c.Borders is not null && !IsValidBorders(c.Borders))
            throw Reject("Unsupported border setting: " + c.Borders);
        if (c.BorderWidth is float bw && (!float.IsFinite(bw) || bw is < 0.5f or > 12f))
            throw Reject("Unsupported border width.");
        ValidateVisual(c, band, layout);
    }

    private static void ValidateVisual(ReportLayoutControl c,ReportLayoutBand band,ReportLayoutDocument layout)
    {
        var usableWidth = layout.Width - layout.Left - layout.Right;
        if(!Finite(c)||c.X<-1f||c.Y<-1f||c.X+c.Width>usableWidth+4f||c.Y+c.Height>band.Height+4f)
            throw Reject("Control outside page/band: "+c.Name);
        if(band.Kind=="PageFooterBand" && c.X<500 && c.Y<20) throw Reject("The copy status area is reserved.");
        if(c.Kind=="XRLine")
        {
            if(c.FontSize is not null||c.Alignment is not null||c.BackArgb is not null||!Opaque(c.ForeArgb))
                throw Reject("Unsupported line appearance.");
            return;
        }
        if(c.FontSize is not float size||!float.IsFinite(size)||size<6||size>48||
            c.Alignment is not (null or "TopLeft" or "TopCenter" or "TopRight" or "MiddleLeft" or "MiddleCenter" or "MiddleRight" or "BottomLeft" or "BottomCenter" or "BottomRight" or "TopJustify" or "MiddleJustify" or "BottomJustify")||
            !Opaque(c.ForeArgb)||!Opaque(c.BackArgb)||Contrast(c.ForeArgb??unchecked((int)0xff000000),c.BackArgb??unchecked((int)0xffffffff))<3)
            throw Reject("Unreadable or unsupported text appearance: "+c.Name);
    }
    private static readonly string[] AllowedFontFamilies = ["Arial", "Calibri", "Times New Roman", "Tahoma", "Verdana", "Segoe UI", "Courier New", "Helvetica"];
    private static bool IsValidBorders(string borders)
    {
        var tokens = borders.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tokens.Length > 0 && tokens.All(t => t is "None" or "All" or "Left" or "Right" or "Top" or "Bottom");
    }
    private static bool SafeFormatString(string format) =>
        format.Length <= 64 &&
        !format.Any(ch => char.IsControl(ch) || ch is '[' or ']');
    private static bool ValidateExpression(string expression, IReadOnlyDictionary<string, Type> allowedFields)
    {
        if (string.IsNullOrWhiteSpace(expression) || expression.Length > 500)
            return false;
        if (expression.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')))
            return false;
        if (expression.Contains(';') || expression.Contains("javascript:", StringComparison.OrdinalIgnoreCase) ||
            expression.Contains("file://", StringComparison.OrdinalIgnoreCase) ||
            expression.Contains("http://", StringComparison.OrdinalIgnoreCase) ||
            expression.Contains("https://", StringComparison.OrdinalIgnoreCase))
            return false;
        var matches = BracketedField().Matches(expression);
        foreach (Match match in matches)
        {
            var fieldName = match.Groups[1].Value;
            if (!allowedFields.ContainsKey(fieldName))
                return false;
        }
        var stripped = BracketedField().Replace(expression, "");
        if (stripped.Contains('[') || stripped.Contains(']'))
            return false;
        return true;
    }
    private static IEnumerable<string> ExtractExpressionFields(ReportLayoutControl c)
    {
        if (c.Field is not null)
            yield return c.Field;
        if (c.Expression is not null)
        {
            foreach (Match m in BracketedField().Matches(c.Expression))
                yield return m.Groups[1].Value;
        }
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
    private static bool SafeCaptionText(string text) =>
        text.Length <= 500 &&
        !text.Any(ch => (char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')) || ch is '[' or ']') &&
        !text.Contains("ORIGINAL", StringComparison.OrdinalIgnoreCase);
    private static bool Finite(ReportLayoutControl c) => new[] { c.X,c.Y,c.Width,c.Height }.All(float.IsFinite) && c.Width >= 1 && c.Height >= 1;

    public static DataSet Project(ReportLayoutDocument layout, DataSet input)
    {
        layout = Validate(layout, layout.Target);
        var source = input.Tables["Lines"] ?? throw Reject("Missing report lines.");
        if (source.Rows.Count is < 1 or > 2000) throw Reject("Report row count is outside the supported range.");
        var fields = Fields(layout);
        var used = layout.Bands.SelectMany(b => b.Controls).SelectMany(ExtractExpressionFields).Distinct(StringComparer.Ordinal).ToArray();
        var lines = new DataTable("Lines");
        foreach (var field in used)
        {
            var column = source.Columns.Cast<DataColumn>().SingleOrDefault(c => c.ColumnName == field);
            if (column is null || !Compatible(column.DataType,fields[field])) throw Reject("Missing or incompatible report field: " + field);
            lines.Columns.Add(field, fields[field]);
        }
        if (used.Length == 0)
        {
            lines.Columns.Add("_Row", typeof(int));
            for (var i = 0; i < source.Rows.Count; i++) lines.Rows.Add(i + 1);
        }
        else
        {
            foreach (DataRow row in source.Rows)
            {
                var values = used.Select(f => Normalize(row[f],fields[f])).ToArray();
                lines.Rows.Add(values);
            }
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

    internal sealed record NativePageProfile(float Width, float Height, float Left, float Right, float Top, float Bottom, bool? Landscape, string? PaperKind);

    /// <summary>Inspect native controls as inert XML using the same strict typed parser as the standard template.</summary>
    internal static ReportLayoutDocument ImportNativeBands(ReportLayoutDocument prior, XElement bands, NativePageProfile? page = null)
    {
        var target = prior.Target;
        var source = prior.Dynamic is null ? ReadSeedXml(BaselineBytes(target)) : DynamicSeedXml(prior);
        var root = source.Root!;
        var incomingBands = new XElement(bands);
        // DevExpress Web Report Designer serializes Bands in visual order (e.g. TopMargin, PageHeader,
        // ReportHeader, Detail, ReportFooter, PageFooter, BottomMargin) rather than BandKinds order.
        // Verify the exact set of 7 unique reviewed BandKinds is present and reorder canonically.
        var bandElements = incomingBands.Elements().ToArray();
        if (bandElements.Length != BandKinds.Length)
            throw Reject("Unreviewed band sequence.");
        var byKind = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var b in bandElements)
        {
            var kind = (string?)b.Attribute("ControlType");
            if (kind is null || !BandKinds.Contains(kind, StringComparer.Ordinal) || !byKind.TryAdd(kind, b))
                throw Reject("Unreviewed band sequence.");
        }
        if (page is not null)
        {
            // Keep TopMarginBand/BottomMarginBand heights and Margins in sync whether edited via
            // Margins properties or by dragging the margin band rulers on the canvas.
            var topBandH = byKind["TopMarginBand"].Attribute("HeightF")?.Value is { } th ? Number(th) : page.Top;
            var botBandH = byKind["BottomMarginBand"].Attribute("HeightF")?.Value is { } bh ? Number(bh) : page.Bottom;
            var topM = Math.Abs(topBandH - page.Top) > 0.5f ? topBandH : page.Top;
            var botM = Math.Abs(botBandH - page.Bottom) > 0.5f ? botBandH : page.Bottom;
            byKind["TopMarginBand"].SetAttributeValue("HeightF", topM.ToString("0.##", CultureInfo.InvariantCulture));
            byKind["BottomMarginBand"].SetAttributeValue("HeightF", botM.ToString("0.##", CultureInfo.InvariantCulture));
            root.SetAttributeValue("Margins", $"{page.Left.ToString("0.##", CultureInfo.InvariantCulture)}, {page.Right.ToString("0.##", CultureInfo.InvariantCulture)}, {topM.ToString("0.##", CultureInfo.InvariantCulture)}, {botM.ToString("0.##", CultureInfo.InvariantCulture)}");
            root.SetAttributeValue("PageWidthF", page.Width.ToString("0.#####", CultureInfo.InvariantCulture));
            root.SetAttributeValue("PageHeightF", page.Height.ToString("0.#####", CultureInfo.InvariantCulture));
            if (page.PaperKind is not null)
                root.SetAttributeValue("PaperKind", page.PaperKind);
            if (page.Landscape == true)
                root.SetAttributeValue("Landscape", "true");
            else
                root.Attribute("Landscape")?.Remove();
        }
        incomingBands.ReplaceNodes(BandKinds.Select(k => byKind[k]).ToArray());
        root.Element("Bands")!.ReplaceWith(incomingBands);
        // Serializer item/ref ordinals are transport bookkeeping, not contract
        // identities. Rebuild only those ordinals; every other property is
        // checked by Import and Validate. No vendor object is deserialized.
        var count = 1;
        foreach (var node in root.DescendantsAndSelf().Where(x => x.Attribute("Ref") is not null))
            node.SetAttributeValue("Ref", count++);
        foreach (var container in root.Descendants().Where(x => x.Name.LocalName is "Bands" or "Controls" or "ExpressionBindings"))
        {
            var n = 0;
            foreach (var child in container.Elements())
            {
                if (!Regex.IsMatch(child.Name.LocalName, "^Item[0-9]+$") || child.Name.Namespace != XNamespace.None) throw Reject("Unsupported native collection.");
                child.Name = "Item" + (++n).ToString(CultureInfo.InvariantCulture);
            }
        }
        return Validate(Import(target, Encoding.UTF8.GetBytes(source.ToString(SaveOptions.DisableFormatting)), prior.Dynamic), target);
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
        Node(root, "XtraReportsLayoutSerializer", "SerializerVersion Ref ControlType DisplayName Margins PaperKind PageWidthF PageHeightF Landscape Version DataMember");
        var standard = (dynamic is null?ReadSeedXml(BaselineBytes(target)):DynamicSeedXml(DynamicBaseline(target,dynamic))).Root ?? throw Reject("Missing standard root.");
        var paperKindRaw = Required(root, "PaperKind");
        if (Required(root, "ControlType") != Required(standard,"ControlType") ||
            Required(root, "DataMember") != Required(standard,"DataMember") ||
            Required(root, "SerializerVersion") != "26.1.3.0" ||
            Required(root, "Version") != "26.1" ||
            paperKindRaw is not ("A4" or "A5" or "Letter" or "Legal") ||
            Required(root, "DisplayName") != Required(standard,"DisplayName"))
            throw Reject("Unreviewed root type, serializer, source or page profile.");
        var margins = Numbers(Required(root, "Margins"), 4);
        var width = Number(Required(root, "PageWidthF"));
        var height = Number(Required(root, "PageHeightF"));
        bool? landscape = Optional(root, "Landscape") == "true" ? true : null;
        string? paperKind = paperKindRaw == "A4" ? null : paperKindRaw;
        if (width is < 300 or > 2000 || height is < 300 or > 2000 ||
            margins.Any(m => m is < 0 or > 300) ||
            margins[0] + margins[1] >= width - 100 ||
            margins[2] + margins[3] >= height - 100)
            throw Reject("Unexpected paper dimensions.");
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
            Node(band, band.Name.LocalName, "Ref ControlType Name HeightF KeepTogether Dpi Padding TextAlignment Expanded Visible PageBreak KeepTogetherWithDetailReports PrintOn RepeatEveryPage Font ForeColor BackColor Borders BorderWidth BorderDashStyle BorderColor");
            Ref(band);
            ValidateBenignLayoutAttrs(band, null);
            var kind = Required(band, "ControlType");
            if (bands.Count >= BandKinds.Length || kind != BandKinds[bands.Count])
                throw Reject("Unreviewed band sequence.");
            var name = Name(band);
            var bandHeight = Number(Required(band, "HeightF"));
            var keep = Optional(band, "KeepTogether");
            if (keep is not null && keep is not ("true" or "false"))
                throw Reject("Unreviewed band behavior.");
            if (bandHeight < 0 || bandHeight > 1200)
                throw Reject("Band outside paper bounds.");
            var controls = new List<ReportLayoutControl>();
            var bandChildren = ChildrenWithoutStylePriority(band, Ref);
            if (bandChildren.Length > 0)
            {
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
                        "XRLabel" => geometry + " Text TextAlignment TextFormatString Font BackColor ForeColor Multiline Padding CanGrow CanShrink WordWrap Dpi AnchorVertical AnchorHorizontal Angle AllowMarkupText AutoWidth KeepTogether Visible LineSpacing ProcessDuplicatesMode ProcessDuplicatesTarget ProcessNullValues Borders BorderWidth BorderDashStyle BorderColor NullValueText",
                        "XRLine" => geometry + " ForeColor LineWidth LineStyle LineDirection Padding Dpi AnchorVertical AnchorHorizontal Visible",
                        "XRPageInfo" => geometry + " TextAlignment TextFormatString Font PageInfo Padding Dpi AutoWidth Visible StartPageNumber Borders BorderWidth BorderDashStyle BorderColor",
                        _ => throw Reject("Unsupported control: " + type)
                    });
                    Ref(control);
                    ValidateBenignLayoutAttrs(control, type);
                    var controlName = Name(control);
                    var xy = Numbers(Required(control, "LocationFloat"), 2);
                    var wh = Numbers(Required(control, "SizeF"), 2);
                    if (wh.Any(n => n < 1) || xy[0] + wh[0] > width - margins[0] - margins[1] + 4f ||
                        xy[1] + wh[1] > bandHeight + 4f) throw Reject("Control outside review profile bounds: " + controlName);
                    var text = Optional(control, "Text");
                    var format = Optional(control, "TextFormatString");
                    if (string.IsNullOrEmpty(format)) format = null;
                    var alignment = Optional(control, "TextAlignment");
                    if (alignment is not (null or "TopLeft" or "TopRight" or "TopCenter" or "MiddleLeft" or "MiddleCenter" or "MiddleRight" or "BottomLeft" or "BottomCenter" or "BottomRight" or "TopJustify" or "MiddleJustify" or "BottomJustify"))
                        throw Reject("Unreviewed text alignment.");
                    if (text is not null && (text.Length > 2000 || text.Contains('[') || text.Contains(']')))
                        throw Reject("Unreviewed literal text.");
                    if (format is not null && !SafeFormatString(format))
                        throw Reject("Unreviewed field format.");
                    float? fontSize = null;
                    string? fontFamily = null;
                    var bold = false;
                    bool? italic = null;
                    bool? underline = null;
                    var font = Optional(control, "Font");
                    if (font is not null)
                    {
                        var match = FontPattern().Match(font);
                        if (!match.Success) throw Reject("Unreviewed font: " + font);
                        var fam = match.Groups[1].Value;
                        if (!string.Equals(fam, "Arial", StringComparison.Ordinal))
                            fontFamily = fam;
                        fontSize = Number(match.Groups[2].Value);
                        var styleStr = match.Groups[3].Value;
                        bold = styleStr.Contains("Bold", StringComparison.Ordinal);
                        if (styleStr.Contains("Italic", StringComparison.Ordinal)) italic = true;
                        if (styleStr.Contains("Underline", StringComparison.Ordinal)) underline = true;
                        if (fontSize is < 6 or > 48) throw Reject("Font size out of permitted range.");
                    }
                    else if (type is "XRLabel" or "XRPageInfo")
                    {
                        // Controls dropped from the DevExpress toolbox inherit the report root font (Arial, 9pt).
                        fontSize = 9f;
                    }
                    string? field = null;
                    string? expression = null;
                    string? summaryFunc = null;
                    string? summaryRunning = null;
                    var controlChildren = ChildrenWithoutStylePriority(control, Ref);
                    foreach (var child in controlChildren)
                    {
                        if (child.Name == "ExpressionBindings")
                        {
                            if (type != "XRLabel") throw Reject("Unsupported binding context.");
                            Node(child, "ExpressionBindings", "");
                            var bindingItems = Items(child).ToArray();
                            if (bindingItems.Length > 0)
                            {
                                text = null;
                                var textBinding = bindingItems.FirstOrDefault(b =>
                                    string.Equals(Optional(b, "EventName"), "BeforePrint", StringComparison.Ordinal) &&
                                    string.Equals(Optional(b, "PropertyName"), "Text", StringComparison.Ordinal));
                                if (textBinding is null || bindingItems.Length != 1)
                                    throw Reject("Unsupported expression event.");
                                Node(textBinding, textBinding.Name.LocalName, "Ref EventName PropertyName Expression");
                                Ref(textBinding);
                                if (textBinding.HasElements)
                                    throw Reject("Unsupported expression event.");
                                var rawExpr = Required(textBinding, "Expression").Trim();
                                if (rawExpr.Length >= 3 && rawExpr[0] == '[' && rawExpr[^1] == ']' &&
                                    Identifier().IsMatch(rawExpr[1..^1]) && fields.ContainsKey(rawExpr[1..^1]))
                                {
                                    field = rawExpr[1..^1];
                                }
                                else if (ValidateExpression(rawExpr, fields))
                                {
                                    expression = rawExpr;
                                }
                                else
                                {
                                    throw Reject("Unapproved field expression.");
                                }
                            }
                        }
                        else if (child.Name == "Summary")
                        {
                            if (type != "XRLabel") throw Reject("Unexpected child of " + control.Name);
                            Node(child, "Summary", "Ref Running Func IgnoreNullValues FormatString TreatStringsAsNumerics");
                            Ref(child);
                            var running = Optional(child, "Running");
                            var func = Optional(child, "Func") ?? "Sum";
                            if (running is not (null or "None"))
                            {
                                summaryRunning = running;
                                summaryFunc = func;
                            }
                        }
                        else
                        {
                            throw Reject("Unexpected child of " + control.Name);
                        }
                    }
                    var rawBorders = Optional(control, "Borders");
                    string? borders = rawBorders is null or "None" ? null : rawBorders;
                    int? borderArgb = borders is null ? null : BackColorArgb(Optional(control, "BorderColor"));
                    float? borderWidth = borders is not null && Optional(control, "BorderWidth") is { } bwStr ? Number(bwStr) : null;
                    string? lineDir = type == "XRLine" && Optional(control, "LineDirection") is { } ld && ld != "Horizontal" ? ld : null;
                    float? lineWidth = type == "XRLine" && Optional(control, "LineWidth") is { } lwStr && Number(lwStr) is var lwVal && Math.Abs(lwVal - 1f) > 0.01f ? lwVal : null;
                    string? lineStyle = type == "XRLine" && Optional(control, "LineStyle") is { } ls && ls != "Solid" ? ls : null;
                    string? pageInfo = type == "XRPageInfo" && Optional(control, "PageInfo") is { } pi && pi != "NumberOfTotal" ? pi : null;

                    controls.Add(new(type, controlName, xy[0], xy[1], wh[0], wh[1], text, field, format,
                        alignment, fontSize, bold, ColorArgb(Optional(control, "ForeColor")), BackColorArgb(Optional(control, "BackColor")),
                        expression, summaryFunc, summaryRunning, fontFamily, italic, underline, borders, borderArgb, borderWidth,
                        lineDir, lineWidth, lineStyle, pageInfo));
                }
            }
            bands.Add(new(kind, name, bandHeight, keep == "true", controls.ToArray()));
        }
        if (bands.Count != BandKinds.Length)
            throw Reject("Missing or incompatible bands.");
        return new(target, Required(root, "DisplayName"), width, height, margins[0], margins[1], margins[2], margins[3], bands.ToArray(), dynamic, landscape, paperKind);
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
        foreach (var flag in new[] { "Multiline", "CanGrow", "CanShrink", "WordWrap", "KeepTogether", "Expanded" })
            if (Optional(element, flag) is { } val && val is not ("true" or "false")) throw Reject("Invalid layout boolean attribute.");
        if (Optional(element, "Visible") is { } vis && vis != "true") throw Reject("Controls and bands cannot be hidden.");
        if (Optional(element, "PageBreak") is { } pb && pb != "None") throw Reject("Unsupported band page break.");
        if (Optional(element, "KeepTogetherWithDetailReports") is { } ktd && ktd != "false") throw Reject("Unsupported band keep-together setting.");
        if (Optional(element, "PrintOn") is { } po && po != "AllPages") throw Reject("Unsupported band PrintOn setting.");
        if (Optional(element, "RepeatEveryPage") is { } rep && rep != "false") throw Reject("Unsupported band repeat setting.");
        if (Optional(element, "ProcessDuplicatesMode") is { } pdm && pdm != "Leave") throw Reject("Unsupported ProcessDuplicatesMode.");
        if (Optional(element, "ProcessDuplicatesTarget") is { } pdt && pdt != "Value") throw Reject("Unsupported ProcessDuplicatesTarget.");
        if (Optional(element, "ProcessNullValues") is { } pnv && pnv != "Leave") throw Reject("Unsupported ProcessNullValues.");
        if (Optional(element, "LineSpacing") is { } lsp) _ = Number(lsp);
        if (Optional(element, "StartPageNumber") is { } spn && Number(spn) != 1f) throw Reject("Unsupported StartPageNumber.");
        if (Optional(element, "Borders") is { } bdr && !IsValidBorders(bdr)) throw Reject("Unsupported border setting.");
        if (Optional(element, "BorderWidth") is { } bw) _ = Number(bw);
        if (Optional(element, "BorderDashStyle") is { } bds && bds is not ("Solid" or "Dash" or "Dot" or "DashDot" or "DashDotDot")) throw Reject("Unsupported border dash style.");
        if (Optional(element, "AutoWidth") is { } aw && aw is not ("true" or "false")) throw Reject("Invalid AutoWidth attribute.");
        if (Optional(element, "AllowMarkupText") is { } amt && amt != "false") throw Reject("Markup text is not supported.");
        if (Optional(element, "Angle") is { } angle && Number(angle) != 0f) throw Reject("Rotated labels are not supported.");
        if (Optional(element, "AnchorVertical") is { } av && av is not ("None" or "Top" or "Bottom" or "Both")) throw Reject("Unsupported vertical anchor.");
        if (Optional(element, "AnchorHorizontal") is { } ah && ah is not ("None" or "Left" or "Right" or "Both")) throw Reject("Unsupported horizontal anchor.");
        if (controlType == "XRLine")
        {
            if (Optional(element, "LineDirection") is { } dir && dir is not ("Horizontal" or "Vertical" or "Slant" or "BackSlant")) throw Reject("Unsupported line direction.");
            if (Optional(element, "LineWidth") is { } lw && Number(lw) is < 0.5f or > 20) throw Reject("Unsupported line width.");
            if (Optional(element, "LineStyle") is { } ls && ls is not ("Solid" or "Dash" or "Dot" or "DashDot" or "DashDotDot")) throw Reject("Unsupported line style.");
        }
        if (controlType == "XRPageInfo" && Optional(element, "PageInfo") is { } pi && pi is not ("NumberOfTotal" or "Number" or "DateTime" or "RomNum" or "None"))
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
        if (e.Name != name)
            throw Reject("Unexpected serializer element " + e.Name);
        var allowed = allowedAttributes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var badAttrs = e.Attributes()
            .Where(a => a.IsNamespaceDeclaration || a.Name.Namespace != XNamespace.None ||
                        !allowed.Contains(a.Name.LocalName, StringComparer.Ordinal))
            .Select(a => a.Name.ToString())
            .ToArray();
        if (badAttrs.Length > 0)
            throw Reject($"Unexpected serializer attributes at {e.Name}: {string.Join(", ", badAttrs)}");
        if (e.Nodes().Any(n => n is not XElement && n is not XComment && (n is not XText t || !string.IsNullOrWhiteSpace(t.Value))))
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
    private static int? BackColorArgb(string? value)
    {
        if (value is null || string.Equals(value, "Transparent", StringComparison.OrdinalIgnoreCase))
            return null;
        var argb = ColorArgb(value);
        if (argb is int v && ((uint)v >> 24) == 0)
            return null;
        return argb;
    }
    private static int? ColorArgb(string? value)
    {
        if (value is null) return null;
        if (!value.Contains(',')) { var color=System.Drawing.Color.FromName(value); if(color.IsKnownColor) return color.ToArgb(); }
        var raw = value.Split(',');
        if (raw.Length == 3)
        {
            var rgb = raw.Select(v => Number(v.Trim())).ToArray();
            if (rgb.Any(p => p > 255 || p != MathF.Truncate(p))) throw Reject("Invalid colour.");
            return unchecked((int)(0xFF000000u | ((uint)(int)rgb[0] << 16) | ((uint)(int)rgb[1] << 8) | (uint)(int)rgb[2]));
        }
        var parts = Numbers(value, 4);
        if (parts.Any(p => p > 255 || p != MathF.Truncate(p))) throw Reject("Invalid colour.");
        return unchecked(((int)parts[0] << 24) | ((int)parts[1] << 16) | ((int)parts[2] << 8) | (int)parts[3]);
    }
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
    [GeneratedRegex("\\[([A-Za-z_][A-Za-z0-9_]{0,63})\\]", RegexOptions.CultureInvariant)]
    private static partial Regex BracketedField();
    [GeneratedRegex("^(Arial|Calibri|Times New Roman|Tahoma|Verdana|Segoe UI|Courier New|Helvetica), ([0-9]+(?:\\.[0-9]+)?)pt(?:, style=((?:Bold|Italic|Regular|Underline|Strikeout)(?:,\\s*(?:Bold|Italic|Regular|Underline|Strikeout))*))?$", RegexOptions.CultureInvariant)]
    private static partial Regex FontPattern();
}

