using System.Globalization;
using System.Security.Claims;
using System.Text;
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
    internal ReportLayoutDocument Stage(Guid id, ReportAuthorizedActor actor, ReportLayoutVersionSummary version, byte[] candidate)
    {
        lock (_gate)
        {
            var lease = Find(id);
            Verify(lease, actor, version);
            var projected = ProjectNative(lease.Layout, lease.Seed, candidate);
            lease.Candidate = projected;
            lease.Saved = candidate.ToArray();
            return projected;
        }
    }

    internal void CommitPersisted(Guid id, ReportAuthorizedActor actor, byte[] newRowVersion, byte[] newLayoutHash, ReportLayoutDocument savedLayout)
    {
        lock (_gate)
        {
            var lease = Find(id);
            if (lease.Actor != actor) throw Denied();
            var updated = lease with
            {
                RowVersion = newRowVersion.ToArray(),
                Hash = newLayoutHash.ToArray(),
                Layout = savedLayout
            };
            updated.Candidate = savedLayout;
            updated.Saved = lease.Saved;
            _leases[id] = updated;
        }
    }

    internal ReportLayoutDocument Take(ReportAuthorizedActor actor, ReportLayoutVersionSummary version, Guid id)
    {
        lock (_gate)
        {
            var lease = Find(id);
            Verify(lease, actor, version);
            var result = lease.Candidate ?? lease.Layout;
            _leases.Remove(id);
            return result;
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
        var beforeRoot = before.Root ?? throw new InvalidDataException("Missing native root.");
        var afterRoot = after.Root ?? throw new InvalidDataException("Missing edited root.");

        var oldBands = beforeRoot.Elements("Bands").SingleOrDefault() ?? throw new InvalidDataException("Missing native bands.");
        var editedBands = afterRoot.Elements("Bands").SingleOrDefault() ?? throw new InvalidDataException("Missing edited bands.");
        var oldMark = FindControl(oldBands, "ServerCopyMark");
        var newMark = FindControl(editedBands, "ServerCopyMark");
        // Item name, Ref and benign DevExpress layout defaults may change when
        // the web designer re-serializes; the protected mark's text, geometry,
        // styling and bindings must remain unchanged (and it is always rebuilt).
        if (!XNode.DeepEquals(NormalizeCopyMark(oldMark), NormalizeCopyMark(newMark)))
            throw new InvalidDataException("The copy status mark is protected.");
        newMark.Remove();
        oldBands.Remove();
        editedBands.Remove();

        var pageProfile = VerifyUnchangedNonBandRoot(beforeRoot, afterRoot);
        return ReportLayoutCodec.ImportNativeBands(layout, editedBands, pageProfile);
    }

    private static XElement NormalizeCopyMark(XElement mark)
    {
        var copy = new XElement(mark) { Name = "Mark" };
        foreach (var el in copy.DescendantsAndSelf())
            el.Attribute("Ref")?.Remove();
        foreach (var sp in copy.Elements("StylePriority").ToArray())
        {
            if (!sp.HasElements && sp.Attributes().All(a => a.Value is "true" or "false"))
                sp.Remove();
        }
        if (TryFloat((string?)copy.Attribute("Dpi"), out var dpi) && Math.Abs(dpi - 100f) < 0.01f)
            copy.Attribute("Dpi")?.Remove();
        if ((string?)copy.Attribute("Multiline") == "true") copy.Attribute("Multiline")?.Remove();
        if ((string?)copy.Attribute("WordWrap") == "true") copy.Attribute("WordWrap")?.Remove();
        if ((string?)copy.Attribute("CanGrow") == "true") copy.Attribute("CanGrow")?.Remove();
        if ((string?)copy.Attribute("CanShrink") == "false") copy.Attribute("CanShrink")?.Remove();
        if ((string?)copy.Attribute("AutoWidth") == "false") copy.Attribute("AutoWidth")?.Remove();
        if ((string?)copy.Attribute("AllowMarkupText") == "false") copy.Attribute("AllowMarkupText")?.Remove();
        if (TryFloat((string?)copy.Attribute("Angle"), out var angle) && angle == 0f) copy.Attribute("Angle")?.Remove();
        if ((string?)copy.Attribute("Padding") is { } pad && NormalizeNumberList(pad) == "2,2,0,0,100")
            copy.Attribute("Padding")?.Remove();
        if ((string?)copy.Attribute("LocationFloat") is { } loc && NormalizeNumberList(loc) is { } normLoc)
            copy.SetAttributeValue("LocationFloat", normLoc);
        if ((string?)copy.Attribute("SizeF") is { } sz && NormalizeNumberList(sz) is { } normSz)
            copy.SetAttributeValue("SizeF", normSz);
        foreach (var el in copy.DescendantsAndSelf())
        {
            el.Nodes().OfType<XText>().Where(t => string.IsNullOrWhiteSpace(t.Value)).Remove();
            el.ReplaceAttributes(el.Attributes().OrderBy(a => a.Name.ToString(), StringComparer.Ordinal).Select(a => new XAttribute(a)).ToArray());
        }
        return copy;
    }

    private static ReportLayoutCodec.NativePageProfile VerifyUnchangedNonBandRoot(XElement beforeRoot, XElement afterRoot)
    {
        // Strip empty StyleSheet containers and benign DevExpress web-designer
        // serialization metadata (never persisted; only typed bands are imported).
        foreach (var root in new[] { beforeRoot, afterRoot })
        {
            foreach (var emptySheet in root.Elements("StyleSheet")
                         .Where(e => !e.HasElements && e.Attributes().All(a => a.Name.LocalName == "Ref")).ToArray())
                emptySheet.Remove();
        }

        // Allow DevExpress web designer's standard Extensions element only when
        // every child is a known safe serializer/editor extension entry.
        foreach (var ext in afterRoot.Elements("Extensions").ToArray())
        {
            if (IsBenignWebDesignerExtensions(ext))
                ext.Remove();
        }
        foreach (var ext in beforeRoot.Elements("Extensions").ToArray())
        {
            if (IsBenignWebDesignerExtensions(ext))
                ext.Remove();
        }

        // Allow benign DesignerOptions UI flags (ShowPrintingWarnings, etc.) when no child elements exist.
        foreach (var opts in afterRoot.Elements("DesignerOptions").ToArray())
        {
            if (!opts.HasElements && opts.Attributes().All(a =>
                    a.Name.LocalName == "Ref" ||
                    (a.Name.LocalName is "ShowPrintingWarnings" or "ShowDesignerHints" or "ShowExportWarnings" or "ShowRasterizationWarnings"
                     && a.Value is "true" or "false")))
                opts.Remove();
        }

        // Verify DataSource still references the exact unchanged synthetic ComponentStorage item,
        // independent of volatile serializer Ref numbers assigned by the web JS client.
        var beforeStorage = NormalizeComponentStorage(beforeRoot, out var beforeDataSourceRef);
        var afterStorage = NormalizeComponentStorage(afterRoot, out var afterDataSourceRef);
        if (beforeStorage is null || afterStorage is null ||
            !string.Equals((string?)beforeRoot.Attribute("DataSource"), beforeDataSourceRef, StringComparison.Ordinal) ||
            !string.Equals((string?)afterRoot.Attribute("DataSource"), afterDataSourceRef, StringComparison.Ordinal) ||
            !ComponentStorageEquals(beforeStorage, afterStorage))
        {
            throw new InvalidDataException("Data sources, report settings and unsupported components cannot be changed.");
        }
        beforeRoot.Attribute("DataSource")?.Remove();
        afterRoot.Attribute("DataSource")?.Remove();
        beforeRoot.Elements("ComponentStorage").Remove();
        afterRoot.Elements("ComponentStorage").Remove();

        // Any remaining non-band child elements (e.g. Scripts, CalculatedFields, ObjectStorage, Parameters,
        // Watermarks, FormattingRuleSheet) are strictly forbidden unless identical to baseline.
        if (afterRoot.HasElements || beforeRoot.HasElements)
        {
            var beforeChildren = beforeRoot.Elements().Select(e => e.Name.LocalName).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var afterChildren = afterRoot.Elements().Select(e => e.Name.LocalName).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            throw new InvalidDataException(
                $"Data sources, report settings and unsupported components cannot be changed. (elements: [{string.Join(",", afterChildren)}] vs [{string.Join(",", beforeChildren)}])");
        }

        // Extract validated user-editable page/margin profile (Margins, PaperKind, Landscape, PageWidthF/PageHeightF)
        // before normalizing root attributes for strict security comparison.
        var pageProfile = ExtractAndNormalizePageProfile(beforeRoot, afterRoot);

        // Normalize benign web-designer root attributes that differ only in formatting/defaults
        // or design-time snapping, while strictly validating every contract-bearing attribute.
        NormalizeRootAttributes(beforeRoot, afterRoot);

        // Remove insignificant indentation whitespace left over after removing Bands/ComponentStorage
        // (baseline is saved with DisableFormatting, whereas XtraReport.SaveLayoutToXml emits indented XML).
        beforeRoot.Nodes().OfType<XText>().Where(t => string.IsNullOrWhiteSpace(t.Value)).Remove();
        afterRoot.Nodes().OfType<XText>().Where(t => string.IsNullOrWhiteSpace(t.Value)).Remove();

        if (!XNode.DeepEquals(beforeRoot, afterRoot))
        {
            var beforeAttrs = beforeRoot.Attributes().ToDictionary(a => a.Name.ToString(), a => a.Value, StringComparer.Ordinal);
            var afterAttrs = afterRoot.Attributes().ToDictionary(a => a.Name.ToString(), a => a.Value, StringComparer.Ordinal);
            var diffs = beforeAttrs.Keys.Union(afterAttrs.Keys, StringComparer.Ordinal)
                .Where(k => !beforeAttrs.TryGetValue(k, out var bv) || !afterAttrs.TryGetValue(k, out var av) || !string.Equals(bv, av, StringComparison.Ordinal))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToArray();
            throw new InvalidDataException(
                $"Data sources, report settings and unsupported components cannot be changed. (attributes: {string.Join(", ", diffs)})");
        }

        return pageProfile;
    }

    private static ReportLayoutCodec.NativePageProfile ExtractAndNormalizePageProfile(XElement beforeRoot, XElement afterRoot)
    {
        var beforeMargins = ParseNumbers((string?)beforeRoot.Attribute("Margins"), 4) ?? [50f, 50f, 50f, 50f];
        var afterMargins = ParseNumbers((string?)afterRoot.Attribute("Margins"), 4) ?? beforeMargins;
        if (afterMargins.Any(m => m is < 0f or > 300f))
            throw new InvalidDataException("Margins must be between 0 and 300.");

        var beforeW = TryFloat((string?)beforeRoot.Attribute("PageWidthF"), out var bw) ? bw : 826.77167f;
        var beforeH = TryFloat((string?)beforeRoot.Attribute("PageHeightF"), out var bh) ? bh : 1169.2914f;
        var afterW = TryFloat((string?)afterRoot.Attribute("PageWidthF"), out var awf) ? awf
            : TryFloat((string?)afterRoot.Attribute("PageWidth"), out var awi) ? awi : beforeW;
        var afterH = TryFloat((string?)afterRoot.Attribute("PageHeightF"), out var ahf) ? ahf
            : TryFloat((string?)afterRoot.Attribute("PageHeight"), out var ahi) ? ahi : beforeH;

        var afterPaperKind = (string?)afterRoot.Attribute("PaperKind") ?? (string?)beforeRoot.Attribute("PaperKind") ?? "A4";
        if (afterPaperKind is not ("A4" or "A5" or "Letter" or "Legal"))
            throw new InvalidDataException("Unsupported paper size: " + afterPaperKind);

        var landscapeStr = (string?)afterRoot.Attribute("Landscape") ?? (string?)afterRoot.Attribute("UseLandscape");
        bool? landscape = string.Equals(landscapeStr, "true", StringComparison.OrdinalIgnoreCase) ? true : null;

        // Keep exact A4 precision when unchanged so unmodified reports keep identical dimensions.
        if (afterPaperKind == "A4" && landscape != true && Math.Abs(afterW - beforeW) <= 1.5f && Math.Abs(afterH - beforeH) <= 1.5f)
        {
            afterW = beforeW;
            afterH = beforeH;
        }
        if (afterW is < 300f or > 2000f || afterH is < 300f or > 2000f ||
            afterMargins[0] + afterMargins[1] >= afterW - 100f ||
            afterMargins[2] + afterMargins[3] >= afterH - 100f)
            throw new InvalidDataException("Page dimensions or margins are out of supported bounds.");

        foreach (var root in new[] { beforeRoot, afterRoot })
        {
            root.Attribute("Margins")?.Remove();
            root.Attribute("PageWidthF")?.Remove();
            root.Attribute("PageHeightF")?.Remove();
            root.Attribute("PageWidth")?.Remove();
            root.Attribute("PageHeight")?.Remove();
            root.Attribute("PaperKind")?.Remove();
            root.Attribute("Landscape")?.Remove();
            root.Attribute("UseLandscape")?.Remove();
        }

        return new ReportLayoutCodec.NativePageProfile(
            afterW, afterH,
            afterMargins[0], afterMargins[1], afterMargins[2], afterMargins[3],
            landscape,
            afterPaperKind == "A4" ? null : afterPaperKind);
    }

    private static float[]? ParseNumbers(string? value, int count)
    {
        if (value is null) return null;
        var parts = value.Split(',');
        if (parts.Length != count) return null;
        var result = new float[count];
        for (var i = 0; i < count; i++)
        {
            if (!TryFloat(parts[i], out result[i])) return null;
        }
        return result;
    }

    private static bool IsBenignWebDesignerExtensions(XElement extensions)
    {
        if (extensions.Attributes().Any(a => a.Name.LocalName != "Ref"))
            return false;
        foreach (var item in extensions.Elements())
        {
            if (item.HasElements) return false;
            if (item.Attributes().Any(a => a.Name.LocalName is not ("Ref" or "Key" or "Value"))) return false;
            var key = (string?)item.Attribute("Key");
            var val = (string?)item.Attribute("Value");
            if (key is not ("DataSerializationExtension" or "DataEditorExtension" or "ParameterEditorExtension" or "VSReportDesigner"))
                return false;
            if (string.IsNullOrWhiteSpace(val) || val.Length > 128)
                return false;
        }
        return true;
    }

    private static XElement? NormalizeComponentStorage(XElement root, out string? expectedDataSourceRef)
    {
        expectedDataSourceRef = null;
        var containers = root.Elements("ComponentStorage").ToArray();
        if (containers.Length != 1) return null;
        var container = containers[0];
        if (container.Attributes().Any(a => a.Name.LocalName != "Ref")) return null;
        var items = container.Elements().ToArray();
        if (items.Length != 1) return null;
        var item = items[0];
        if (item.HasElements) return null;
        var refVal = (string?)item.Attribute("Ref");
        if (string.IsNullOrWhiteSpace(refVal)) return null;
        expectedDataSourceRef = "#Ref-" + refVal;
        return item;
    }

    private static bool ComponentStorageEquals(XElement beforeItem, XElement afterItem)
    {
        if (beforeItem.Attributes().Any(a => a.Name.LocalName is not ("Ref" or "ObjectType" or "Name" or "Base64")) ||
            afterItem.Attributes().Any(a => a.Name.LocalName is not ("Ref" or "ObjectType" or "Name" or "Base64")))
            return false;

        if (!string.Equals((string?)beforeItem.Attribute("ObjectType"), (string?)afterItem.Attribute("ObjectType"), StringComparison.Ordinal) ||
            !string.Equals((string?)beforeItem.Attribute("Name"), (string?)afterItem.Attribute("Name"), StringComparison.Ordinal))
            return false;

        var b64Before = (string?)beforeItem.Attribute("Base64");
        var b64After = (string?)afterItem.Attribute("Base64");
        if (string.IsNullOrEmpty(b64Before) || string.IsNullOrEmpty(b64After)) return false;
        if (string.Equals(b64Before, b64After, StringComparison.Ordinal)) return true;

        try
        {
            var xmlBefore = XDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64Before)));
            var xmlAfter = XDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64After)));
            foreach (var doc in new[] { xmlBefore, xmlAfter })
            {
                foreach (var el in doc.Descendants())
                {
                    el.Nodes().OfType<XText>().Where(t => string.IsNullOrWhiteSpace(t.Value)).Remove();
                    el.ReplaceAttributes(el.Attributes().OrderBy(a => a.Name.ToString(), StringComparer.Ordinal).Select(a => new XAttribute(a)).ToArray());
                }
            }
            return XNode.DeepEquals(xmlBefore, xmlAfter);
        }
        catch
        {
            return false;
        }
    }

    private static void NormalizeRootAttributes(XElement beforeRoot, XElement afterRoot)
    {
        // Volatile Ref ordinal on root
        beforeRoot.Attribute("Ref")?.Remove();
        afterRoot.Attribute("Ref")?.Remove();

        // DataSourceSchema: browser JS may normalize CRLF->LF or omit the duplicate XML schema
        // (ComponentStorage's JsonDataSource schema was already verified identical above).
        var beforeSchema = (string?)beforeRoot.Attribute("DataSourceSchema");
        var afterSchema = (string?)afterRoot.Attribute("DataSourceSchema");
        if (afterSchema is null)
        {
            beforeRoot.Attribute("DataSourceSchema")?.Remove();
        }
        else if (beforeSchema is not null)
        {
            var normBefore = beforeSchema.Replace("\r\n", "\n", StringComparison.Ordinal);
            var normAfter = afterSchema.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (string.Equals(normBefore, normAfter, StringComparison.Ordinal))
            {
                beforeRoot.Attribute("DataSourceSchema")?.Remove();
                afterRoot.Attribute("DataSourceSchema")?.Remove();
            }
        }

        // Margins: normalize spacing and integer decimal formatting ("50, 50, 50, 50" == "50,50,50,50").
        foreach (var root in new[] { beforeRoot, afterRoot })
        {
            if ((string?)root.Attribute("Margins") is { } m && NormalizeNumberList(m) is { } nm)
                root.SetAttributeValue("Margins", nm);
        }

        // Page dimensions: web designer may round PageWidthF/PageHeightF or emit integer PageWidth/PageHeight for A4.
        NormalizePageDimension(beforeRoot, afterRoot, "PageWidthF", "PageWidth");
        NormalizePageDimension(beforeRoot, afterRoot, "PageHeightF", "PageHeight");

        // DisplayName: web designer may omit DisplayName or mirror Name when saving.
        var beforeDisplay = (string?)beforeRoot.Attribute("DisplayName");
        var afterDisplay = (string?)afterRoot.Attribute("DisplayName");
        var expectedName = (string?)beforeRoot.Attribute("Name");
        if (afterDisplay is null || string.Equals(afterDisplay, beforeDisplay, StringComparison.Ordinal) ||
            (expectedName is not null && string.Equals(afterDisplay, expectedName, StringComparison.Ordinal)))
        {
            beforeRoot.Attribute("DisplayName")?.Remove();
            afterRoot.Attribute("DisplayName")?.Remove();
        }

        // Font: normalize "Arial, 9pt, style=Regular" == "Arial, 9pt" (and allow default root font omitted).
        foreach (var root in new[] { beforeRoot, afterRoot })
        {
            if ((string?)root.Attribute("Font") is "Arial, 9pt" or "Arial, 9pt, style=Regular" or "Arial, 9.0pt")
                root.SetAttributeValue("Font", "Arial, 9pt");
        }

        // Benign default / design-time-only attributes emitted by dx-reportdesigner.min.js
        foreach (var root in new[] { beforeRoot, afterRoot })
        {
            if (TryFloat((string?)root.Attribute("Dpi"), out var dpi) && Math.Abs(dpi - 100f) < 0.01f)
                root.Attribute("Dpi")?.Remove();
            if ((string?)root.Attribute("ReportUnit") == "HundredthsOfAnInch")
                root.Attribute("ReportUnit")?.Remove();
            if ((string?)root.Attribute("MeasureUnits") == "HundredthsOfAnInch")
                root.Attribute("MeasureUnits")?.Remove();
            if (TryFloat((string?)root.Attribute("SnapGridSize"), out var snap) && snap > 0f && snap <= 500f)
                root.Attribute("SnapGridSize")?.Remove();
            if ((string?)root.Attribute("SnappingMode") is "SnapLines" or "SnapToGrid" or "SnapToGridAndSnapLines" or "None")
                root.Attribute("SnappingMode")?.Remove();
            if ((string?)root.Attribute("ShowPreviewMarginLines") is "true" or "false")
                root.Attribute("ShowPreviewMarginLines")?.Remove();
            if ((string?)root.Attribute("RequestParameters") == "false")
                root.Attribute("RequestParameters")?.Remove();
            if ((string?)root.Attribute("Landscape") == "false")
                root.Attribute("Landscape")?.Remove();
            if ((string?)root.Attribute("UseLandscape") == "false")
                root.Attribute("UseLandscape")?.Remove();
            if ((string?)root.Attribute("UsePaperKind") is "true" or "false")
                root.Attribute("UsePaperKind")?.Remove();
            if ((string?)root.Attribute("DrawWatermark") is "true" or "false")
                root.Attribute("DrawWatermark")?.Remove();
            if ((string?)root.Attribute("VerticalContentSplitting") is "Exact" or "Smart")
                root.Attribute("VerticalContentSplitting")?.Remove();
            if ((string?)root.Attribute("HorizontalContentSplitting") is "Exact" or "Smart")
                root.Attribute("HorizontalContentSplitting")?.Remove();
            if ((string?)root.Attribute("BookmarkDuplicateSuppress") is "true" or "false")
                root.Attribute("BookmarkDuplicateSuppress")?.Remove();
            if ((string?)root.Attribute("PageColor") is "White" or "Transparent" or "255,255,255" or "255, 255, 255")
                root.Attribute("PageColor")?.Remove();
            if ((string?)root.Attribute("RollPaper") == "false")
                root.Attribute("RollPaper")?.Remove();
            if ((string?)root.Attribute("RightToLeftLayout") == "No")
                root.Attribute("RightToLeftLayout")?.Remove();
            if ((string?)root.Attribute("Padding") is { } pad && NormalizeNumberList(pad) is not null)
                root.Attribute("Padding")?.Remove();
            if ((string?)root.Attribute("TextAlignment") is "TopLeft" or "TopRight" or "TopCenter" or "MiddleLeft" or "MiddleCenter" or "MiddleRight" or "BottomLeft" or "BottomCenter" or "BottomRight")
                root.Attribute("TextAlignment")?.Remove();
            if ((string?)root.Attribute("PaperKind") == "A4")
                root.SetAttributeValue("PaperKind", "A4");

            root.ReplaceAttributes(root.Attributes().OrderBy(a => a.Name.ToString(), StringComparer.Ordinal).Select(a => new XAttribute(a)).ToArray());
        }
    }

    private static void NormalizePageDimension(XElement beforeRoot, XElement afterRoot, string floatAttr, string intAttr)
    {
        if (!TryFloat((string?)beforeRoot.Attribute(floatAttr), out var beforeVal))
            return;

        var afterFloatStr = (string?)afterRoot.Attribute(floatAttr);
        var afterIntStr = (string?)afterRoot.Attribute(intAttr);
        if (afterFloatStr is not null && TryFloat(afterFloatStr, out var af) && Math.Abs(af - beforeVal) <= 1.5f)
        {
            afterRoot.SetAttributeValue(floatAttr, beforeRoot.Attribute(floatAttr)!.Value);
            if (afterIntStr is not null && TryFloat(afterIntStr, out var ai) && Math.Abs(ai - beforeVal) <= 1.5f)
                afterRoot.Attribute(intAttr)?.Remove();
        }
        else if (afterFloatStr is null && afterIntStr is not null && TryFloat(afterIntStr, out var ai2) && Math.Abs(ai2 - beforeVal) <= 1.5f)
        {
            afterRoot.SetAttributeValue(floatAttr, beforeRoot.Attribute(floatAttr)!.Value);
            afterRoot.Attribute(intAttr)?.Remove();
        }
    }

    private static bool TryFloat(string? value, out float result)
    {
        result = 0;
        return value is not null &&
               float.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result) &&
               float.IsFinite(result);
    }

    private static string? NormalizeNumberList(string value)
    {
        var parts = value.Split(',');
        var normalized = new string[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!TryFloat(parts[i], out var n)) return null;
            normalized[i] = n.ToString("0.####", CultureInfo.InvariantCulture);
        }
        return string.Join(",", normalized);
    }

    public bool IsLeaseActive(Guid id)
    {
        lock(_gate) { Sweep(); return Enabled && _leases.ContainsKey(id); }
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
