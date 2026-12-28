using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace ReportingDesignerHostProof;

// Phase 0 proof-only, inert profile. This is not a production user-layout
// validator, serializer contract or authorization policy. Only the two
// bundled, support-controlled current ERP templates are imported.
internal sealed record PilotLayout(string Target, string Title, float Width, float Height,
    float Left, float Right, float Top, float Bottom, PilotBand[] Bands);
internal sealed record PilotBand(string Kind, string Name, float Height, bool KeepTogether, PilotControl[] Controls);
internal sealed record PilotControl(string Kind, string Name, float X, float Y, float Width, float Height,
    string? Text, string? Field, string? Format, string? Alignment, float? FontSize, bool Bold,
    int? ForeArgb, int? BackArgb);

internal static partial class PilotLayoutProfile
{
    internal const string Invoice = "SA_INVOICE";
    internal const string PurchaseOrder = "PO_ORDER";
    internal const int MaxBytes = 2 * 1024 * 1024;
    private static readonly string[] BandKinds = [
        "TopMarginBand", "BottomMarginBand", "ReportHeaderBand", "PageHeaderBand",
        "DetailBand", "ReportFooterBand", "PageFooterBand"];
    private static readonly string[] CommonFields = [
        "Header_CompanyName", "Header_CompanyAddress1", "Header_CompanyAddress2",
        "Header_CompanyPhone", "Header_ShipName", "Header_ShipAddress1", "Header_ShipAddress2",
        "Header_Status", "ICode", "Line", "NetAmount", "Header_Taxes"];
    private static readonly string[] InvoiceFields = [
        "Header_InvNo", "Header_InvDate", "Header_DueDate", "Header_PoNo", "Header_InvName",
        "Header_InvAddress1", "Header_InvAddress2", "Header_InvCity", "IDesc", "StdUom",
        "Qty", "UnitPrice", "Header_Currency", "Header_GrossAmnt", "Header_TotAmnt"];
    private static readonly string[] PoFields = [
        "Header_PoNo", "Header_PoRelNo", "Header_PoDate", "Header_TermCode", "Header_VendName",
        "Header_VendAddress1", "Header_VendAddress2", "Header_VendCity", "PoDesc", "PurchaseUom",
        "PoPurQty", "PoUnitPrice", "Header_CurCode", "Header_Gross", "Header_Total"];

    internal static IReadOnlyDictionary<string, Type> Fields(string target)
    {
        var additional = target switch { Invoice => InvoiceFields, PurchaseOrder => PoFields,
            _ => throw Reject("Unknown pilot target.") };
        return CommonFields.Concat(additional).ToDictionary(f => f, f => f switch
        {
            "Line" => target == Invoice ? typeof(int) : typeof(short),
            "Header_PoRelNo" => typeof(short),
            "Header_InvDate" or "Header_DueDate" or "Header_PoDate" => typeof(DateTime),
            "NetAmount" or "Header_Taxes" or "Qty" or "UnitPrice" or "Header_GrossAmnt" or
                "Header_TotAmnt" or "PoPurQty" or "PoUnitPrice" or "Header_Gross" or "Header_Total" => typeof(decimal),
            _ => typeof(string)
        }, StringComparer.Ordinal);
    }

    internal static byte[] ReadCurrentSeedBytes(string target)
    {
        var file = target switch { Invoice => "Invoice.repx", PurchaseOrder => "PurchaseOrder.repx",
            _ => throw Reject("Unknown pilot target.") };
        // Fixed trusted build output, never a user-provided path.
        using var input = new FileStream(Path.Combine(AppContext.BaseDirectory, "Layouts", file),
            FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > MaxBytes) throw Reject("Seed size out of bounds.");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw Reject("Seed changed during read.");
        return bytes;
    }

    internal static PilotLayout ReadCurrentSeed(string target) => Import(target, ReadCurrentSeedBytes(target));

    // These deliberately invalid inputs exercise ONLY the inert XML importer.
    // They are never passed to the vendor engine or native host.
    internal static void VerifyRejections()
    {
        var original = ReadCurrentSeedBytes(Invoice);
        var xml = System.Text.Encoding.UTF8.GetString(original);
        var rejected = 0;
        void Deny(string altered)
        {
            try { Import(Invoice, System.Text.Encoding.UTF8.GetBytes(altered)); }
            catch (Exception e) when (e is InvalidDataException or XmlException or InvalidOperationException)
            {
                rejected++;
                return;
            }
            throw Reject("Unsupported inert source unexpectedly accepted.");
        }
        Deny(xml.Replace("<XtraReportsLayoutSerializer ", "<!DOCTYPE XtraReportsLayoutSerializer [<!ENTITY test 'x'>]><XtraReportsLayoutSerializer "));
        Deny(xml.Replace("ControlType=\"XRLabel\"", "ControlType=\"XRSubreport\"", StringComparison.Ordinal));
        Deny(xml.Replace("Name=\"lblTitle\"", "Name=\"lblCompanyName\"", StringComparison.Ordinal));
        Deny(xml.Replace("Name=\"lblTitle\"", "Name=\"lblTitle\" Visible=\"false\"", StringComparison.Ordinal));
        Deny(xml.Replace("Expression=\"[Header_CompanyName]\"", "Expression=\"[UnapprovedColumn]\"", StringComparison.Ordinal));
        Deny(xml.Replace("Expression=\"[Header_CompanyName]\"", "Expression=\"[Header_CompanyAddress1]\"", StringComparison.Ordinal));
        Deny(xml.Replace("LocationFloat=\"445,0\"", "LocationFloat=\"5000,0\"", StringComparison.Ordinal));
        Deny(xml.Replace("PaperKind=\"A4\"", "PaperKind=\"Letter\"", StringComparison.Ordinal));
        Deny(xml.Replace("Font=\"Arial, 14pt, style=Bold\"", "Font=\"Unreviewed, 14pt, style=Bold\"", StringComparison.Ordinal));
        Console.WriteLine($"PASS: {rejected} unsupported inert XML input cases rejected before native construction.");
    }

    internal static PilotLayout Import(string target, byte[] bytes)
    {
        var fields = Fields(target);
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
        var expectedType = target == Invoice
            ? "ErpWeb.Report.Designs.Sales.Invoice.InvoiceReport, ErpWeb.Report, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null"
            : "ErpWeb.Report.Designs.Procurement.PurchaseOrder.PurchaseOrderReport, ErpWeb.Report, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
        if (Required(root, "ControlType") != expectedType ||
            Required(root, "DataMember") != (target == Invoice ? "vw_Rpt_Sales_Invoice" : "vw_Rpt_Procurement_PurchaseOrder") ||
            Required(root, "SerializerVersion") != "26.1.3.0" ||
            Required(root, "Version") != "26.1" || Required(root, "PaperKind") != "A4" ||
            Required(root, "DisplayName") != (target == Invoice ? "Sales Invoice" : "Purchase Order"))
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
        var bands = new List<PilotBand>();
        var count = 0;
        foreach (var band in Items(bandContainer))
        {
            Node(band, band.Name.LocalName, "Ref ControlType Name HeightF KeepTogether");
            Ref(band);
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
            var controls = new List<PilotControl>();
            if (band.HasElements)
            {
                if (kind is "TopMarginBand" or "BottomMarginBand") throw Reject("Margin controls not in profile.");
                var controlContainer = OnlyChild(band, "Controls");
                Node(controlContainer, "Controls", "");
                foreach (var control in Items(controlContainer))
                {
                    if (++count > 500) throw Reject("Control limit exceeded.");
                    var type = Required(control, "ControlType");
                    const string geometry = "Ref ControlType Name LocationFloat SizeF";
                    Node(control, control.Name.LocalName, type switch
                    {
                        "XRLabel" => geometry + " Text TextAlignment TextFormatString Font BackColor",
                        "XRLine" => geometry + " ForeColor",
                        "XRPageInfo" => geometry + " TextAlignment TextFormatString Font",
                        _ => throw Reject("Unsupported control: " + type)
                    });
                    Ref(control);
                    var controlName = Name(control);
                    var xy = Numbers(Required(control, "LocationFloat"), 2);
                    var wh = Numbers(Required(control, "SizeF"), 2);
                    // Current A4 seeds round the usable width to whole report units.
                    if (wh.Any(n => n <= 0) || xy[0] + wh[0] > width - margins[0] - margins[1] + .5f ||
                        xy[1] + wh[1] > bandHeight + .5f) throw Reject("Control outside review profile bounds: " + controlName);
                    var text = Optional(control, "Text");
                    var format = Optional(control, "TextFormatString");
                    var alignment = Optional(control, "TextAlignment");
                    if (alignment is not (null or "TopLeft" or "TopRight")) throw Reject("Unreviewed text alignment.");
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
                        bold = match.Groups[2].Success;
                        if (fontSize is < 8 or > 15) throw Reject("Font size out of pilot range.");
                    }
                    string? field = null;
                    if (control.HasElements)
                    {
                        if (type != "XRLabel" || text is not null) throw Reject("Unsupported binding context.");
                        var bindings = OnlyChild(control, "ExpressionBindings");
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
        if (!actualFields.SetEquals(fields.Keys)) throw Reject("Pilot source field dependencies changed.");
        return new(target, Required(root, "DisplayName"), width, height, margins[0], margins[1], margins[2], margins[3], bands.ToArray());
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
        var parts = Numbers(value, 4);
        if (parts.Any(p => p > 255 || p != MathF.Truncate(p))) throw Reject("Invalid colour.");
        return unchecked(((int)parts[0] << 24) | ((int)parts[1] << 16) | ((int)parts[2] << 8) | (int)parts[3]);
    }
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
    [GeneratedRegex("^Arial, ([0-9]+)pt(, style=Bold)?$", RegexOptions.CultureInvariant)]
    private static partial Regex FontPattern();
}
