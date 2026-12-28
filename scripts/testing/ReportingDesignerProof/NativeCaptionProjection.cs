using System.Xml;
using System.Xml.Linq;
using System.Text;
using ReportingDesignerHostProof;

namespace ReportingDesignerProof;

// Offline Phase 0 experiment, NOT a general user layout parser. A trusted server
// supplies the exact native baseline for its fixed pilot; the candidate is
// inspected as XML only. Permit a single existing column heading to change
// caption and geometry within its original cell. Everything else, including
// all bindings, component storage and the synthetic source, must match.
internal static class NativeCaptionProjection
{
    internal const string EditableControl = "colHdr6";
    private static readonly string[] EditableAttributes = ["Text", "LocationFloat", "SizeF"];

    internal static PilotLayout Project(string target, byte[] trustedNativeBaseline, byte[] candidate)
    {
        var seedBytes = PilotLayoutProfile.ReadCurrentSeedBytes(target);
        var source = Read(seedBytes);
        var original = PilotLayoutProfile.Import(target, seedBytes);
        var baseline = Read(trustedNativeBaseline);
        var submitted = Read(candidate);
        var oldControl = FindControl(baseline);
        var submittedControl = FindControl(submitted);
        var sourceControl = FindControl(source);

        // Copy only specifically reviewed values into the inert source profile.
        // Restore these values on the candidate tree before exact comparison.
        // Never native-load, deserialize, or execute candidate bytes.
        foreach (var key in EditableAttributes)
        {
            var before = oldControl.Attribute(key)?.Value ?? throw Reject("Expected baseline attribute: " + key);
            var value = submittedControl.Attribute(key)?.Value ?? throw Reject("Missing candidate attribute: " + key);
            sourceControl.SetAttributeValue(key, value);
            submittedControl.SetAttributeValue(key, before);
        }
        if (!XNode.DeepEquals(baseline, submitted)) throw Reject("Unreviewed native XML delta.");
        var projected = PilotLayoutProfile.Import(target, Encoding.UTF8.GetBytes(source.ToString(SaveOptions.DisableFormatting)));
        var old = OriginalCaption(original);
        var edited = OriginalCaption(projected);
        // The shared importer bounds the report/control geometry. Additional
        // restrictions keep this experiment within the original caption cell.
        if (string.IsNullOrWhiteSpace(edited.Text) || edited.Text.Length > 80 || edited.Text.Any(char.IsControl) ||
            edited.X < old.X || edited.Y < old.Y || edited.X + edited.Width > old.X + old.Width + 0.01f ||
            edited.Y + edited.Height > old.Y + old.Height + 0.01f ||
            edited.Width < old.Width * .9f || edited.Height < old.Height * .9f)
            throw Reject("Caption or geometry outside the restricted edit profile.");
        return projected;
    }

    internal static PilotControl OriginalCaption(PilotLayout profile) => profile.Bands
        .Single(b => b.Kind == "PageHeaderBand").Controls.Single(c => c.Name == EditableControl &&
            c.Kind == "XRLabel" && c.Field is null);

    private static XElement FindControl(XDocument document)
    {
        var found = document.Descendants().Where(e => (string?)e.Attribute("Name") == EditableControl).ToArray();
        if (found.Length != 1 || (string?)found[0].Attribute("ControlType") != "XRLabel")
            throw Reject("Expected exact caption control.");
        return found[0];
    }

    internal static XDocument Read(byte[] bytes)
    {
        if (bytes.Length is < 1 or > PilotLayoutProfile.MaxBytes) throw Reject("XML size outside bounds.");
        XmlReaderSettings Settings() => new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = PilotLayoutProfile.MaxBytes, MaxCharactersFromEntities = 0 };
        using (var scan = XmlReader.Create(new MemoryStream(bytes, writable: false), Settings()))
        {
            var count = 0;
            while (scan.Read())
                if (++count > 12000 || scan.Depth > 24 || scan.NodeType is XmlNodeType.ProcessingInstruction or XmlNodeType.Comment)
                    throw Reject("Unsupported XML node or nesting.");
        }
        using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false), Settings());
        return XDocument.Load(reader, LoadOptions.None);
    }

    private static InvalidDataException Reject(string detail) => new("Synthetic native projection rejected: " + detail);
}
