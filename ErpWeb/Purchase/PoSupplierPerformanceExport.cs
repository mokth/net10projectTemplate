using System.Data;
using System.Drawing;
using System.Globalization;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using DevExpress.Drawing;
using DevExpress.Drawing.Printing;
using DevExpress.Utils;
using DevExpress.XtraPrinting;
using DevExpress.XtraReports.UI;
using ErpWeb.Core.Purchase;
using ErpWeb.Inventory;

namespace ErpWeb.Purchase;

internal static partial class PoSupplierPerformanceExport
{
    private const string Title = "Supplier performance and prices";
    private static readonly string[] ContextColumns = ["Setting", "Value"];
    private static readonly string[] SummaryColumns =
    [
        "Section", "Supplier key", "Supplier code", "Supplier name", "Measure", "Month", "State", "Value", "Unit",
        "Numerator", "Denominator", "Date", "Evidence rows", "Grade", "Score", "Weight", "Samples", "Caveat"
    ];
    private static readonly string[] EvidenceColumns =
    [
        "Section", "Supplier key", "Evidence key", "Item", "Document date", "Document type", "Document no.", "Revision",
        "Line", "Measures", "Quantity", "UOM", "Amount", "Currency", "Standard quantity", "Standard UOM", "Unit price",
        "Exchange rate", "Adjusted local amount", "Expected date", "Completed date", "Period date", "Basis", "Evidence note"
    ];

    private sealed record Sheet(string Name, string[] Columns, IEnumerable<object?[]> Rows);

    internal static async Task<byte[]?> RenderAsync(PoSupplierPerformanceExportData data,
        PoSupplierPerformanceFileType format, CancellationToken ct)
    {
        Sheet[] sheets =
        [
            new("Inquiry", ContextColumns, ContextRows(data)),
            new("Summary", SummaryColumns, SummaryRows(data.Summary)),
            new("Evidence", EvidenceColumns, EvidenceRows(data))
        ];
        var rowCount = 0;
        foreach (var sheet in sheets)
        {
            foreach (var row in sheet.Rows)
            {
                ct.ThrowIfCancellationRequested();
                if (++rowCount > IvInquiryExportWorkbook.MaxExportRows) return null;
            }
        }

        using var output = new MemoryStream();
        if (format == PoSupplierPerformanceFileType.Excel)
        {
            using var workbook = new XLWorkbook();
            foreach (var sheet in sheets) WriteSheet(workbook, sheet, ct);
            ct.ThrowIfCancellationRequested();
            workbook.SaveAs(output);
        }
        else
        {
            using var table = BuildPdfTable(sheets, ct);
            using var report = BuildPdfReport(table);
            await report.ExportToPdfAsync(output, null, ct);
        }
        ct.ThrowIfCancellationRequested();
        return output.ToArray();
    }

    private static IEnumerable<object?[]> ContextRows(PoSupplierPerformanceExportData data)
    {
        var summary = data.Summary;
        var query = summary.Query;
        var scenario = summary.EffectiveScenario ?? query;
        yield return ["Branch", summary.Branch];
        yield return ["Business date", summary.BusinessDate];
        yield return ["Captured at (UTC)", summary.CapturedAt.UtcDateTime];
        yield return ["View", Label(query.Mode)];
        yield return ["Opened from", Label(query.Origin)];
        yield return ["From", query.DateFrom];
        yield return ["Through", query.DateTo];
        yield return ["Supplier filter", query.SupplierCode];
        yield return ["Item", query.ItemCode];
        yield return ["Quantity", scenario.RequestedQty];
        yield return ["Purchase UOM", scenario.RequestedUom];
        yield return ["Required by", scenario.RequiredDate];
        yield return ["Comparison currency", scenario.Currency];
        yield return ["Preferred term", scenario.PreferredTerm];
        yield return ["Saved RFQ ID", scenario.SourcingId];
        yield return ["Saved RFQ line ID", scenario.SourcingLineId];
        yield return ["Included sections", string.Join(", ", data.Evidence.Select(section => Label(section.Section)))];
    }

    private static IEnumerable<object?[]> SummaryRows(PoSupplierPerformanceSummary summary)
    {
        var suppliers = summary.Suppliers.ToDictionary(supplier => supplier.Key, StringComparer.Ordinal);
        foreach (var supplier in summary.Suppliers)
        {
            foreach (var section in supplier.Sections)
            {
                var grade = section.Grade;
                var note = string.Join(" · ", new[] { section.Note, grade?.Reason }.Where(value => !string.IsNullOrWhiteSpace(value)));
                foreach (var figure in section.Figures.DefaultIfEmpty())
                {
                    yield return [Label(section.Section), supplier.Key, supplier.SupplierCode, supplier.Name,
                        figure is null ? null : Label(figure.Metric), null, Label(section.State), figure?.Value, figure?.Unit,
                        figure?.Numerator, figure?.Denominator, figure?.Date, section.EvidenceCount, grade?.Letter, grade?.Score,
                        null, null, note];
                }
                if (grade is null) continue;
                foreach (var part in grade.Components)
                {
                    yield return [Label(section.Section), supplier.Key, supplier.SupplierCode, supplier.Name, part.Name,
                        null, null, part.Value, "%", null, null, null, null, null, null, part.Weight, part.SampleCount, null];
                }
            }
        }
        foreach (var trend in summary.Trends)
        {
            // A trend's source section and candidate must both be present in the authorized projection.
            if (!suppliers.TryGetValue(trend.SupplierKey, out var supplier)) continue;
            foreach (var figure in trend.Figures)
            {
                yield return [Label(trend.Section), supplier.Key, supplier.SupplierCode, supplier.Name, Label(figure.Metric),
                    trend.Month, null, figure.Value, figure.Unit, figure.Numerator, figure.Denominator, figure.Date,
                    null, null, null, null, null, null];
            }
        }
    }

    private static IEnumerable<object?[]> EvidenceRows(PoSupplierPerformanceExportData data)
    {
        foreach (var section in data.Evidence)
        {
            foreach (var row in section.Rows)
            {
                yield return [Label(section.Section), row.SupplierKey, row.Key, row.ItemCode, row.Date, row.DocumentType,
                    row.DocumentNo, row.Release, row.Line, string.Join(", ", row.Metrics.Select(Label)), row.Quantity,
                    row.Uom, row.Amount, row.Currency, row.StandardQuantity, row.StandardUom, row.UnitPrice,
                    row.ExchangeRate, row.AdjustedLocalAmount, row.ExpectedDate, row.CompletedDate, row.PeriodDate, row.Basis, row.Note];
            }
        }
    }

    private static void WriteSheet(XLWorkbook workbook, Sheet sheet, CancellationToken ct)
    {
        var worksheet = workbook.Worksheets.Add(sheet.Name);
        worksheet.SheetView.FreezeRows(1);
        worksheet.Row(1).Style.Font.Bold = true;
        for (var column = 0; column < sheet.Columns.Length; column++)
        {
            worksheet.Cell(1, column + 1).Value = sheet.Columns[column];
            worksheet.Column(column + 1).Width = Math.Max(18, sheet.Columns[column].Length + 3);
        }
        var rowNumber = 2;
        foreach (var row in sheet.Rows)
        {
            ct.ThrowIfCancellationRequested();
            for (var column = 0; column < row.Length; column++)
            {
                if (row[column] is not { } value) continue;
                var cell = worksheet.Cell(rowNumber, column + 1);
                cell.Value = XLCellValue.FromObject(value, CultureInfo.InvariantCulture);
                if (value is DateTime time)
                    cell.Style.DateFormat.Format = time.TimeOfDay == TimeSpan.Zero ? "yyyy-mm-dd" : "yyyy-mm-dd hh:mm:ss";
            }
            rowNumber++;
        }
        if (sheet.Name == "Inquiry") worksheet.Column(2).Width = 48;
        if (rowNumber > 2 && sheet.Name != "Inquiry")
            worksheet.Range(1, 1, rowNumber - 1, sheet.Columns.Length).SetAutoFilter();
    }

    private static DataTable BuildPdfTable(Sheet[] sheets, CancellationToken ct)
    {
        var table = new DataTable("Lines") { Locale = CultureInfo.InvariantCulture };
        foreach (var key in new[] { "Area", "Subject", "Reference", "Details" }) table.Columns.Add(key, typeof(string));
        foreach (var sheet in sheets)
        {
            foreach (var row in sheet.Rows)
            {
                ct.ThrowIfCancellationRequested();
                if (sheet.Name == "Inquiry")
                {
                    table.Rows.Add(sheet.Name, row[0], "", PrintValue(row[1]));
                    continue;
                }
                var isSummary = sheet.Name == "Summary";
                var references = isSummary ? new[] { 1, 2, 3, 5 } : new[] { 1, 2, 3, 5, 6, 7, 8 };
                var subject = isSummary ? row[4] : row[6] ?? row[2];
                var detail = Enumerable.Range(1, row.Length - 1).Except(references);
                if (isSummary) detail = detail.Where(index => index != 4);
                table.Rows.Add(row[0], subject, Describe(sheet.Columns, row, references), Describe(sheet.Columns, row, detail));
            }
        }
        return table;
    }

    private static XtraReport BuildPdfReport(DataTable table)
    {
        var report = new XtraReport
        {
            DisplayName = Title, PaperKind = DXPaperKind.A4, Landscape = true,
            Font = new DXFont("Arial", 9), Margins = new DXMargins(36, 36, 35, 35), DataSource = table
        };
        var heading = new PageHeaderBand { HeightF = 48 };
        heading.Controls.Add(new XRLabel
        {
            Text = Title, SizeF = new SizeF(1080, 24), Font = new DXFont("Arial", 14, DXFontStyle.Bold)
        });
        heading.Controls.Add(PdfRow(25, true));
        var detail = new DetailBand { HeightF = 24, KeepTogether = true };
        detail.Controls.Add(PdfRow(0, false));
        var footer = new PageFooterBand { HeightF = 22 };
        footer.Controls.Add(new XRPageInfo
        {
            PageInfo = PageInfo.NumberOfTotal, TextFormatString = "Page {0} of {1}",
            SizeF = new SizeF(1080, 20), TextAlignment = TextAlignment.MiddleRight
        });
        report.Bands.AddRange([heading, detail, footer]);
        return report;
    }

    private static XRTable PdfRow(float top, bool heading)
    {
        var table = new XRTable
        {
            LocationFloat = new PointFloat(0, top), SizeF = new SizeF(1080, 22),
            Borders = BorderSide.Bottom, BorderColor = Color.LightGray,
            Padding = new PaddingInfo(5, 5, 3, 3)
        };
        if (heading)
        {
            table.BackColor = Color.FromArgb(232, 239, 246);
            table.Font = new DXFont("Arial", 9, DXFontStyle.Bold);
        }
        var row = new XRTableRow();
        foreach (var (field, width) in new[] { ("Area", 140), ("Subject", 170), ("Reference", 265), ("Details", 505) })
        {
            var cell = new XRTableCell { Weight = width, CanGrow = true, Multiline = true, WordWrap = true };
            if (heading) cell.Text = field;
            else cell.ExpressionBindings.Add(new ExpressionBinding("BeforePrint", "Text", $"[{field}]"));
            row.Cells.Add(cell);
        }
        table.Rows.Add(row);
        return table;
    }

    private static string Describe(string[] columns, object?[] row, IEnumerable<int> indexes) =>
        string.Join("\n", indexes.Where(index => row[index] is not null && row[index] is not "")
            .Select(index => $"{columns[index]}: {PrintValue(row[index])}"));

    private static string PrintValue(object? value) => value switch
    {
        DateTime date => date.ToString(date.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private static string Label<T>(T value) where T : Enum => WordBoundary().Replace(value.ToString(), " ") switch
    {
        "Otif" => "OTIF",
        "Rfq" => "RFQ",
        "Rfq Offers" => "RFQ Offers",
        var label => label
    };

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])")]
    private static partial Regex WordBoundary();
}
