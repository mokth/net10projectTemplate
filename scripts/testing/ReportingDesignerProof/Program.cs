using System.Drawing;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using DevExpress.Security.Resources;
using DevExpress.Utils;
using DevExpress.XtraReports.Security;
using DevExpress.XtraReports.UI;
using DevExpress.XtraReports.Web.Extensions;
using ReportingDesignerHostProof;
using ReportingDesignerProof;

// Offline, synthetic only. No host, callback, ERP service, SQL, third-party
// source, native load of candidate bytes, or persistence.
if (args.Length != 1 || !Directory.Exists(args[0]))
    throw new ArgumentException("Provide the existing proof output directory.");
var output = Path.GetFullPath(args[0]);
var version = new Version(26, 1, 4, 0);
Must(typeof(XtraReport).Assembly.GetName().Version == version, "exact native engine");
Must(typeof(ReportStorageWebExtension).Assembly.GetName().Version == version, "exact web storage assembly");
Must(typeof(ReportStorageWebExtension).GetMethod("SetData", [typeof(XtraReport), typeof(string)]) is not null,
    "Save callback takes an already constructed native report");
Console.WriteLine("Native API observation: storage callback receives constructed XtraReport; pre-callback deserialization and OS containment remain unproven.");
ScriptPermissionManager.GlobalInstance = new ScriptPermissionManager(ExecutionMode.Deny);
foreach (var setting in new[] { AccessSettings.StaticResources, AccessSettings.DataResources, AccessSettings.ReportingSpecificResources })
    setting.SetRules(DirectoryAccessRule.Deny(), UrlAccessRule.Deny());

var denied = 0;
foreach (var target in new[] { PilotLayoutProfile.Invoice, PilotLayoutProfile.PurchaseOrder })
{
    var original = PilotLayoutProfile.ReadCurrentSeedBytes(target);
    var profile = PilotLayoutProfile.Import(target, original);
    var originalCaption = NativeCaptionProjection.OriginalCaption(profile);
    using var trusted = PilotNativeSeed.Build(profile);
    var baseline = Save(trusted);
    File.WriteAllBytes(Path.Combine(output, target + "-trusted-native.repx"), baseline);
    var noChange = NativeCaptionProjection.Project(target, baseline, baseline);
    Must(JsonSerializer.Serialize(profile) == JsonSerializer.Serialize(noChange), "exact no-change projection");
    foreach (var count in new[] { 2, 70 })
    {
        using var baselineReport = PilotNativeSeed.Build(profile);
        using var sample = PilotNativeSeed.SyntheticData(target, withRows: true, rowCount: count);
        baselineReport.DataSource = sample;
        baselineReport.DataMember = "Lines";
        Export(baselineReport, Path.Combine(output, target + (count == 2 ? "-baseline.pdf" : "-baseline-multipage.pdf")),
            count == 2 ? 1 : null);
    }
    // A genuine SDK edit to an internally generated trusted object, simulating
    // only two reviewed operations. This is NOT a native browser save callback.
    var caption = trusted.Bands.OfType<PageHeaderBand>().Single().Controls.OfType<XRLabel>()
        .Single(x => x.Name == NativeCaptionProjection.EditableControl);
    caption.Text = "Line Net";
    caption.LocationFloat = new PointFloat(originalCaption.X + 2, originalCaption.Y);
    caption.SizeF = new SizeF(originalCaption.Width - 2, originalCaption.Height);
    var candidate = Save(trusted);
    File.WriteAllBytes(Path.Combine(output, target + "-sdk-edit.repx"), candidate);
    var projected = NativeCaptionProjection.Project(target, baseline, candidate);
    var after = NativeCaptionProjection.OriginalCaption(projected);
    Must(after.Text == "Line Net" && after.X == originalCaption.X + 2 &&
        after.Width == originalCaption.Width - 2, "actual SDK edit projected");
    Must(projected.Bands.Length == profile.Bands.Length, "unchanged bands");
    // Swap the edited control back to its source value and independently
    // compare every other typed property before constructing anything native.
    var reverted = projected with { Bands = projected.Bands.Select(b => b with {
        Controls = b.Controls.Select(c => c.Name == originalCaption.Name ? originalCaption : c).ToArray()
    }).ToArray() };
    Must(JsonSerializer.Serialize(reverted) == JsonSerializer.Serialize(profile), "only intended typed delta");
    // Simulate persistence of the inert, server-selected profile data only.
    // No native bytes or data source are accepted back into the renderer.
    var typedJson = JsonSerializer.Serialize(projected);
    var typedReopen = JsonSerializer.Deserialize<PilotLayout>(typedJson) ?? throw new InvalidDataException("Missing inert profile");
    Must(JsonSerializer.Serialize(typedReopen) == typedJson, "typed profile reopen");
    using (var reconstructed = PilotNativeSeed.Build(typedReopen))
    {
        PilotNativeSeed.AssertNativeMatches(projected, reconstructed);
        var reprojected = NativeCaptionProjection.Project(target, baseline, Save(reconstructed));
        Must(JsonSerializer.Serialize(reprojected) == typedJson, "reconstructed model serializes to same allowed delta");
        // Render from fixed constructors and a separate authoritative sample.
        using var data = PilotNativeSeed.SyntheticData(target, withRows: true);
        reconstructed.DataSource = data;
        reconstructed.DataMember = "Lines";
        Export(reconstructed, Path.Combine(output, target + "-projected.pdf"), expectedPages: 1);
    }
    using (var multipage = PilotNativeSeed.Build(projected))
    {
        using var data = PilotNativeSeed.SyntheticData(target, withRows: true, rowCount: 70);
        multipage.DataSource = data;
        multipage.DataMember = "Lines";
        Export(multipage, Path.Combine(output, target + "-multipage.pdf"), expectedPages: null);
    }
    File.WriteAllText(Path.Combine(output, target + "-inert-projection.json"),
        JsonSerializer.Serialize(projected, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"PASS {target}: actual SDK caption/geometry edit -> strict inert delta -> fixed native reconstruction -> synthetic PDFs.");

    void Deny(string name, byte[] bytes)
    {
        try { _ = NativeCaptionProjection.Project(target, baseline, bytes); }
        catch (Exception e) when (e is InvalidDataException or XmlException or InvalidOperationException)
        {
            denied++;
            Console.WriteLine($"PASS {target}: rejected {name} before native construction");
            return;
        }
        throw new InvalidOperationException("Unexpected acceptance: " + name);
    }
    void Change(string name, Action<XDocument> modify)
    {
        var document = NativeCaptionProjection.Read(candidate);
        modify(document);
        Deny(name, Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting)));
    }
    XElement Editable(XDocument doc) => doc.Descendants().Single(x => (string?)x.Attribute("Name") == NativeCaptionProjection.EditableControl);
    XElement Bound(XDocument doc) => doc.Descendants().First(x => x.Attribute("Expression") is not null);
    Change("blank caption", doc => Editable(doc).SetAttributeValue("Text", " "));
    Change("bracketed merge syntax", doc => Editable(doc).SetAttributeValue("Text", "[NetAmount]"));
    Change("overlong literal", doc => Editable(doc).SetAttributeValue("Text", new string('X', 81)));
    Change("unsupported geometry", doc => Editable(doc).SetAttributeValue("LocationFloat", "5000,0"));
    Change("concealed heading", doc => Editable(doc).SetAttributeValue("SizeF", "1,1"));
    Change("overlap neighboring column", doc => Editable(doc).SetAttributeValue("LocationFloat", "600,2"));
    Change("unsupported font", doc => Editable(doc).SetAttributeValue("Font", "Arial, 2pt"));
    Change("script property", doc => Editable(doc).SetAttributeValue("ScriptsSource", "INERT"));
    Change("event property", doc => Editable(doc).SetAttributeValue("BeforePrint", "INERT"));
    Change("navigation URL", doc => Editable(doc).SetAttributeValue("NavigateUrl", "https://example.invalid/fixture"));
    Change("external image control", doc => Editable(doc).SetAttributeValue("ControlType", "XRPictureBox"));
    Change("subreport control", doc => Editable(doc).SetAttributeValue("ControlType", "XRSubreport"));
    Change("arbitrary expression", doc => Bound(doc).SetAttributeValue("Expression", "[NetAmount] + 1"));
    Change("unknown field", doc => Bound(doc).SetAttributeValue("Expression", "[UnapprovedField]"));
    Change("approved but different field", doc => Bound(doc).SetAttributeValue("Expression", "[Header_Taxes]"));
    Change("missing binding", doc => Bound(doc).Remove());
    Change("modified protected label", doc => doc.Descendants().Single(x => (string?)x.Attribute("Name") == "lblTitle").SetAttributeValue("Text", "OTHER"));
    Change("duplicate control", doc => Editable(doc).AddAfterSelf(new XElement(Editable(doc))));
    Change("data source object", doc => doc.Root!.SetAttributeValue("DataSource", "INERT"));
    Change("component storage", doc => doc.Root!.Add(new XElement("ObjectStorage")));
    Change("calculated field", doc => doc.Root!.Add(new XElement("CalculatedFields")));
    Change("resource reference", doc => doc.Root!.Add(new XElement("ResourceStorage")));
    Change("foreign namespace", doc => Editable(doc).Name = XName.Get("Item7", "urn:inert"));
    Change("serializer version drift", doc => doc.Root!.SetAttributeValue("SerializerVersion", "0.0.0.0"));
    Deny("malformed XML", "<not-closed>"u8.ToArray());
    Deny("DTD and external entity declaration", Encoding.UTF8.GetBytes(
        "<!DOCTYPE XtraReportsLayoutSerializer [<!ENTITY outside SYSTEM 'file:///never-read-fixture'>]>" +
        NativeCaptionProjection.Read(candidate).Root!.ToString(SaveOptions.DisableFormatting)));
    Deny("processing instruction", Encoding.UTF8.GetBytes("<?proof inert?>" + NativeCaptionProjection.Read(candidate).Root!.ToString(SaveOptions.DisableFormatting)));
    Deny("oversized bytes", new byte[PilotLayoutProfile.MaxBytes + 1]);
    Deny("empty bytes", []);
    Deny("source-shaped XML substituted for native candidate", original);
    Deny("other target native XML", PilotNativeSeed.CreateSeed(PilotLayoutProfile.ReadCurrentSeed(
        target == PilotLayoutProfile.Invoice ? PilotLayoutProfile.PurchaseOrder : PilotLayoutProfile.Invoice)));
    // Serialize an actual unsupported native control from a trusted object,
    // never reference external content and never native-load the output.
    trusted.Bands.OfType<PageHeaderBand>().Single().Controls.Add(new XRPictureBox { Name = "unsupportedProofPicture", BoundsF = new RectangleF(0, 0, 30, 20) });
    Deny("SDK-generated additional picture control", Save(trusted));
    Must(original.SequenceEqual(PilotLayoutProfile.ReadCurrentSeedBytes(target)), "bundled source unchanged");
    Console.WriteLine($"PASS {target}: source SHA256 {Convert.ToHexString(SHA256.HashData(original))} unchanged.");
}
Console.WriteLine($"PASS: {denied} rejected inert native XML delta cases; two actual SDK-generated trusted edits reconstructed and rendered.");
Console.WriteLine("BOUNDARY PROOF PASS. ADVANCED NATIVE DESIGNER NOT ACCEPTED: no native browser write, worker isolation, production layout store or tenant/session security proof.");

static byte[] Save(XtraReport report)
{
    using var stream = new MemoryStream();
    report.SaveLayoutToXml(stream);
    return stream.ToArray();
}
static void Export(XtraReport report, string file, int? expectedPages)
{
    report.CreateDocument();
    Must(expectedPages is int exact ? report.Pages.Count == exact : report.Pages.Count > 1, "document page count");
    using var stream = new MemoryStream();
    report.ExportToPdf(stream);
    var bytes = stream.ToArray();
    Must(bytes.Length > 100 && bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8), "synthetic PDF");
    File.WriteAllBytes(file, bytes);
}
static void Must(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + message);
}
