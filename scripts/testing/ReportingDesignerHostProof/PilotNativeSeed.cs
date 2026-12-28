using System.Data;
using System.Drawing;
using System.Globalization;
using System.Text.Json;
using DevExpress.DataAccess.Json;
using DevExpress.Drawing;
using DevExpress.Drawing.Printing;
using DevExpress.Utils;
using DevExpress.XtraPrinting;
using DevExpress.XtraReports.UI;

namespace ReportingDesignerHostProof;

// None of this is registered in ERP. Fixed constructors create a trusted,
// synthetic native seed from the inert Phase 0 profile. Native loading below
// is limited to bytes produced by this proof, never browser/user bytes.
internal static class PilotNativeSeed
{
    internal static byte[] CreateSeed(PilotLayout layout)
    {
        using var report = Build(layout);
        return Save(report);
    }

    internal static XtraReport Build(PilotLayout layout)
    {
        using var data = SyntheticData(layout.Target, withRows: true);
        using var schema = new StringWriter(CultureInfo.InvariantCulture);
        data.WriteXmlSchema(schema);
        var report = new XtraReport
        {
            DisplayName = layout.Title,
            PaperKind = DXPaperKind.A4,
            Margins = new DXMargins(layout.Left, layout.Right, layout.Top, layout.Bottom),
            DataSourceSchema = schema.ToString(),
            DataMember = "Lines"
        };
        try
        {
            // The XSD alone is preserved by native serialization, but the real
            // web Field List shows only Parameters without a report data source.
            // Attach one fixed, in-memory CustomJsonSource with only synthetic
            // rows. Never use a URI, connection, object reflection or vendor
            // import from a caller. This source is NOT part of the inert layout.
            var source = new JsonDataSource { Name = "SyntheticPilot", JsonSource = new CustomJsonSource(SyntheticJson(data)) };
            report.ComponentStorage.Add(source);
            source.Fill();
            var lineSchema = source.Schema.Nodes.Single(n => n.Value.Name == "Lines");
            var fields = PilotLayoutProfile.Fields(layout.Target);
            if (lineSchema.Children.Count() != fields.Count) throw new InvalidDataException("Unexpected synthetic JSON fields.");
            foreach (var node in lineSchema.Children)
            {
                if (!fields.TryGetValue(node.Value.Name, out var type)) throw new InvalidDataException("Unexpected synthetic JSON field.");
                node.Value.Type = type;
            }
            source.Fill();
            report.DataSource = source;
            report.DataMember = "Lines";
            foreach (var sourceBand in layout.Bands)
            {
                Band band = sourceBand.Kind switch
                {
                    "TopMarginBand" => new TopMarginBand(),
                    "BottomMarginBand" => new BottomMarginBand(),
                    "ReportHeaderBand" => new ReportHeaderBand(),
                    "PageHeaderBand" => new PageHeaderBand(),
                    "DetailBand" => new DetailBand(),
                    "ReportFooterBand" => new ReportFooterBand(),
                    "PageFooterBand" => new PageFooterBand(),
                    _ => throw new InvalidDataException("Unexpected pilot band.")
                };
                band.Name = sourceBand.Name;
                band.HeightF = sourceBand.Height;
                band.KeepTogether = sourceBand.KeepTogether;
                foreach (var c in sourceBand.Controls)
                {
                    XRControl control = c.Kind switch
                    {
                        "XRLabel" => new XRLabel { Text = c.Text ?? string.Empty, TextFormatString = c.Format ?? string.Empty },
                        "XRLine" => new XRLine(),
                        "XRPageInfo" => new XRPageInfo { TextFormatString = c.Format ?? string.Empty },
                        _ => throw new InvalidDataException("Unexpected pilot control.")
                    };
                    control.Name = c.Name;
                    control.LocationFloat = new PointFloat(c.X, c.Y);
                    control.SizeF = new SizeF(c.Width, c.Height);
                    if (c.FontSize is float points)
                        control.Font = new DXFont("Arial", points, c.Bold ? DXFontStyle.Bold : DXFontStyle.Regular);
                    if (c.Alignment is not null)
                        control.TextAlignment = c.Alignment switch
                        {
                            "TopLeft" => TextAlignment.TopLeft,
                            "TopRight" => TextAlignment.TopRight,
                            _ => throw new InvalidDataException("Unexpected pilot alignment.")
                        };
                    if (c.ForeArgb is int fore) control.ForeColor = Color.FromArgb(fore);
                    if (c.BackArgb is int back) control.BackColor = Color.FromArgb(back);
                    if (c.Field is not null)
                    {
                        if (control is not XRLabel || !PilotLayoutProfile.Fields(layout.Target).ContainsKey(c.Field))
                            throw new InvalidDataException("Unexpected pilot binding.");
                        control.ExpressionBindings.Add(new ExpressionBinding("BeforePrint", "Text", "[" + c.Field + "]"));
                    }
                    band.Controls.Add(control);
                }
                report.Bands.Add(band);
            }
            return report;
        }
        catch
        {
            report.Dispose();
            throw;
        }
    }

    private static byte[] Save(XtraReport report)
    {
        using var stream = new MemoryStream();
        report.SaveLayoutToXml(stream);
        if (stream.Length is < 1 or > PilotLayoutProfile.MaxBytes)
            throw new InvalidDataException("Native seed exceeded the proof bound.");
        return stream.ToArray();
    }

    internal static DataSet SyntheticData(string target, bool withRows, int rowCount = 2)
    {
        if (rowCount is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(rowCount));
        var set = new DataSet("PilotSynthetic") { Locale = CultureInfo.InvariantCulture };
        var lines = set.Tables.Add("Lines");
        foreach (var field in PilotLayoutProfile.Fields(target))
            lines.Columns.Add(field.Key, field.Value);
        if (!withRows) return set;
        for (var i = 1; i <= rowCount; i++)
        {
            var row = lines.NewRow();
            foreach (DataColumn c in lines.Columns)
                row[c] = c.ColumnName switch
                {
                    "Header_CompanyName" => "DEMO COMPANY",
                    "Header_InvNo" => "INV-DEMO-001",
                    "Header_PoNo" => "PO-DEMO-001",
                    "Header_InvName" => "DEMO CUSTOMER",
                    "Header_VendName" => "DEMO SUPPLIER",
                    "Header_Status" => "SAMPLE",
                    "Header_Currency" or "Header_CurCode" => "MYR",
                    "ICode" => "DEMO-" + i.ToString(CultureInfo.InvariantCulture),
                    "IDesc" or "PoDesc" => "Synthetic item " + i.ToString(CultureInfo.InvariantCulture),
                    "StdUom" or "PurchaseUom" => "PCS",
                    "Header_GrossAmnt" or "Header_Gross" => 50m * rowCount,
                    "Header_Taxes" => 3m * rowCount,
                    "Header_TotAmnt" or "Header_Total" => 53m * rowCount,
                    "NetAmount" => 50m,
                    "Qty" or "PoPurQty" => 2m,
                    "UnitPrice" or "PoUnitPrice" => 25m,
                    "Line" => target == PilotLayoutProfile.Invoice ? i : (short)i,
                    "Header_PoRelNo" => (short)1,
                    _ => c.DataType == typeof(DateTime) ? new DateTime(2026, 12, 26) : string.Empty
                };
            lines.Rows.Add(row);
        }
        return set;
    }

    private static string SyntheticJson(DataSet data) =>
        JsonSerializer.Serialize(new { Lines = data.Tables["Lines"]!.Rows.Cast<DataRow>().Select(row =>
            row.Table.Columns.Cast<DataColumn>().ToDictionary(c => c.ColumnName, c => row[c], StringComparer.Ordinal)).ToArray() });

    internal static void VerifyCurrentSeeds(string? evidenceDirectory)
    {
        if (evidenceDirectory is not null)
            Directory.CreateDirectory(evidenceDirectory);
        PilotLayoutProfile.VerifyRejections();
        foreach (var target in new[] { PilotLayoutProfile.Invoice, PilotLayoutProfile.PurchaseOrder })
        {
            var original = PilotLayoutProfile.ReadCurrentSeedBytes(target);
            var layout = PilotLayoutProfile.Import(target, original);
            var json = JsonSerializer.Serialize(layout);
            var reopenedProfile = JsonSerializer.Deserialize<PilotLayout>(json)
                ?? throw new InvalidOperationException("Inert profile did not reopen.");
            Require(JsonSerializer.Serialize(reopenedProfile) == json, "Inert JSON round-trip");
            using var constructed = Build(reopenedProfile);
            AssertNativeMatches(layout, constructed);
            var generated = Save(constructed);
            // The only native loads in this test use internally constructed
            // bytes. This is not an untrusted-input/containment acceptance test.
            using var reopened = XtraReport.FromXmlStream(new MemoryStream(generated), loadState: true);
            AssertNativeMatches(layout, reopened);
            using var savedAgain = XtraReport.FromXmlStream(new MemoryStream(Save(reopened)), loadState: true);
            AssertNativeMatches(layout, savedAgain);

            using var data = SyntheticData(target, withRows: true);
            savedAgain.DataSource = data;
            savedAgain.DataMember = "Lines";
            using var pdf = new MemoryStream();
            savedAgain.ExportToPdf(pdf);
            Require(pdf.Length > 100 && pdf.GetBuffer().AsSpan(0, 5).SequenceEqual("%PDF-"u8), "Synthetic PDF");
            if (evidenceDirectory is not null)
                File.WriteAllBytes(Path.Combine(evidenceDirectory, target + "-synthetic.pdf"), pdf.ToArray());
            // Integrity of originals is independently rechecked by the existing
            // repository SHA-256 manifest. The proof never writes source files.
            Require(original.SequenceEqual(PilotLayoutProfile.ReadCurrentSeedBytes(target)), "Bundled original unchanged");
            Console.WriteLine($"PASS {target}: {layout.Bands.Length} bands, {layout.Bands.Sum(b => b.Controls.Length)} controls; inert JSON, trusted native save/reopen/resave, synthetic PDF ({pdf.Length} bytes).");
        }
        Console.WriteLine("PASS: synthetic profile proof only; no browser field-list, user candidate, SQL, isolation or production acceptance.");
    }

    internal static void AssertNativeMatches(PilotLayout layout, XtraReport actual)
    {
        Require(actual.PaperKind == DXPaperKind.A4 && actual.DisplayName == layout.Title, "Paper/title");
        Require(Close(actual.PageWidthF, layout.Width) && Close(actual.PageHeightF, layout.Height), "Page geometry");
        Require(Close(actual.Margins.Left, layout.Left) && Close(actual.Margins.Right, layout.Right) &&
            Close(actual.Margins.Top, layout.Top) && Close(actual.Margins.Bottom, layout.Bottom), "Margins");
        Require(actual.DataMember == "Lines", "Synthetic DataMember");
        Require(!string.IsNullOrWhiteSpace(actual.DataSourceSchema), "Synthetic field schema present");
        using var recoveredSchema = new DataSet();
        using var schemaText = new StringReader(actual.DataSourceSchema);
        using var schemaReader = System.Xml.XmlReader.Create(schemaText,
            new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
        recoveredSchema.ReadXmlSchema(schemaReader);
        var columns = recoveredSchema.Tables["Lines"]?.Columns ?? throw new InvalidDataException("Missing Lines schema.");
        var expectedFields = PilotLayoutProfile.Fields(layout.Target);
        Require(columns.Count == expectedFields.Count && expectedFields.All(f => columns[f.Key]?.DataType == f.Value),
            "Exact synthetic field schema");
        using var sample = SyntheticData(layout.Target, withRows: true);
        Require(actual.DataSource is JsonDataSource { JsonSource: CustomJsonSource custom } &&
            custom.Json == SyntheticJson(sample), "Exact inline synthetic JSON source");
        var nativeSource = (JsonDataSource)actual.DataSource!;
        var nativeFields = nativeSource.Schema.Nodes.Single(n => n.Value.Name == "Lines").Children;
        Require(nativeFields.Count() == expectedFields.Count &&
            nativeFields.All(n => expectedFields.TryGetValue(n.Value.Name, out var type) && n.Value.Type == type),
            "Exact native synthetic field types");
        Require(actual.Bands.Count == layout.Bands.Length, "Band count");
        foreach (var band in layout.Bands)
        {
            var actualBand = actual.Bands.Cast<Band>().Single(b => b.Name == band.Name);
            Require(actualBand.GetType().Name == band.Kind && Close(actualBand.HeightF, band.Height) &&
                actualBand.KeepTogether == band.KeepTogether, "Band " + band.Name);
            Require(actualBand.Controls.Count == band.Controls.Length, "Control count " + band.Name);
            for (var i = 0; i < band.Controls.Length; i++)
            {
                var c = band.Controls[i];
                var n = actualBand.Controls[i];
                Require(n.Name == c.Name && n.GetType().Name == c.Kind, "Control identity/order " + c.Name);
                Require(Close(n.LocationFloat.X, c.X) && Close(n.LocationFloat.Y, c.Y) &&
                    Close(n.SizeF.Width, c.Width) && Close(n.SizeF.Height, c.Height), "Control geometry " + c.Name);
                if (c.FontSize is float size)
                    Require(Close(n.Font.Size, size) && n.Font.Bold == c.Bold &&
                        n.Font.Name.Equals("Arial", StringComparison.OrdinalIgnoreCase), "Font " + c.Name);
                if (c.Alignment is not null) Require(n.TextAlignment.ToString() == c.Alignment, "Alignment " + c.Name);
                if (c.ForeArgb is int fore) Require(n.ForeColor.ToArgb() == fore, "Foreground " + c.Name);
                if (c.BackArgb is int back) Require(n.BackColor.ToArgb() == back, "Background " + c.Name);
                if (n is XRLabel label)
                    Require(label.Text == (c.Text ?? string.Empty) && label.TextFormatString == (c.Format ?? string.Empty), "Label " + c.Name);
                if (n is XRPageInfo page) Require(page.TextFormatString == c.Format, "Page info " + c.Name);
                Require(n.ExpressionBindings.Count == (c.Field is null ? 0 : 1), "Binding count " + c.Name);
                if (c.Field is not null)
                {
                    var binding = n.ExpressionBindings[0];
                    Require(binding.EventName == "BeforePrint" && binding.PropertyName == "Text" &&
                        binding.Expression == "[" + c.Field + "]", "Binding " + c.Name);
                }
            }
        }
    }
    private static bool Close(float a, float b) => Math.Abs(a - b) <= .1f;
    private static void Require(bool passed, string name)
    {
        if (!passed) throw new InvalidDataException("Proof mismatch: " + name);
    }
}
