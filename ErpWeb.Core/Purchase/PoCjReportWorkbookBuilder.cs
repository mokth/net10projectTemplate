using ClosedXML.Excel;

namespace ErpWeb.Core.Purchase;

/// <summary>
/// Builds JKDM-compliant ClosedXML Excel workbooks for MySST <c>Laporan CJ(P) Jadual C-01</c>,
/// classic 12-column <c>Borang C.J.5</c>, and Buyer CJ5 Quota Summary.
/// Strictly respects <c>CanViewCost</c> — when false, monetary cells are left blank / suppressed.
/// </summary>
public static class PoCjReportWorkbookBuilder
{
    public static byte[] BuildQuotaSummary(IReadOnlyList<PoCjQuotaLineRow> rows, string companyName, DateTime generatedAt)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("CJ5 Quota Summary");
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;

        ws.Cell(1, 1).Value = $"{companyName} — CJ5 / MySST Schedule C Quota Utilization";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 13;
        ws.Cell(2, 1).Value = $"Generated: {generatedAt:dd/MM/yyyy HH:mm}";

        string[] headers =
        [
            "Certificate / CJ No.", "Release", "Schedule", "Valid From", "Valid To", "Status",
            "Item Code", "Description", "HS Tariff Code", "UOM",
            "Approved Qty", "PO Committed Qty", "GRN Received Qty", "Remaining Quota", "Usage %",
            "Linked POs", "Over-Received Alert"
        ];

        const int headerRow = 4;
        for (var c = 0; c < headers.Length; c++)
        {
            var cell = ws.Cell(headerRow, c + 1);
            cell.Value = headers[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1e293b");
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var rowIdx = headerRow + 1 + i;
            ws.Cell(rowIdx, 1).Value = r.CjNo;
            ws.Cell(rowIdx, 2).Value = r.RelNo;
            ws.Cell(rowIdx, 3).Value = r.ScheduleCode;
            SetDate(ws.Cell(rowIdx, 4), r.CjDtFrom);
            SetDate(ws.Cell(rowIdx, 5), r.CjDtTo);
            ws.Cell(rowIdx, 6).Value = r.ExpiryState;
            ws.Cell(rowIdx, 7).Value = r.ICode;
            ws.Cell(rowIdx, 8).Value = r.IDesc ?? string.Empty;
            ws.Cell(rowIdx, 9).Value = r.HsCode ?? string.Empty;
            ws.Cell(rowIdx, 10).Value = r.ApprovedUom ?? string.Empty;
            SetQty(ws.Cell(rowIdx, 11), r.ApprovedStdQty);
            SetQty(ws.Cell(rowIdx, 12), r.PoCommittedStdQty);
            SetQty(ws.Cell(rowIdx, 13), r.GrnReceivedStdQty);
            SetQty(ws.Cell(rowIdx, 14), r.RemainingStdQty);
            ws.Cell(rowIdx, 15).Value = r.UsagePct;
            ws.Cell(rowIdx, 15).Style.NumberFormat.Format = "0.0";
            ws.Cell(rowIdx, 16).Value = r.LinkedPoCount;
            ws.Cell(rowIdx, 17).Value = r.OverReceivedWarning ? "OVER-RECEIVED" : string.Empty;
        }

        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public static byte[] BuildJadualC01(PoCjStatementResult statement)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Laporan CJ(P) Jadual C-01");
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
        ws.PageSetup.FitToPages(1, 0);

        var canCost = statement.CanViewCost;

        ws.Cell(1, 1).Value = "LAPORAN CJ(P) JADUAL C-01";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 13;

        ws.Cell(2, 1).Value =
            "LAPORAN PENGIMPORTAN, PEMBELIAN DAN PENGGUNAAN BARANG-BARANG YANG DIBERI PENGECUALIAN CUKAI JUALAN DI BAWAH BUTIRAN 1, 2, 3 & 4 JADUAL C";
        ws.Cell(2, 1).Style.Font.Bold = true;

        var regDisplay = string.IsNullOrWhiteSpace(statement.CompanyRegNo)
            ? statement.CompanyName
            : $"{statement.CompanyName} ({statement.CompanyRegNo})";
        ws.Cell(4, 1).Value = "NAMA SYARIKAT :";
        ws.Cell(4, 1).Style.Font.Bold = true;
        ws.Cell(4, 3).Value = regDisplay;

        ws.Cell(5, 1).Value = "ALAMAT SYARIKAT :";
        ws.Cell(5, 1).Style.Font.Bold = true;
        ws.Cell(5, 3).Value = statement.CompanyAddress;

        ws.Cell(6, 1).Value = "NO. PENDAFTARAN CUKAI JUALAN (SST) :";
        ws.Cell(6, 1).Style.Font.Bold = true;
        ws.Cell(6, 3).Value = statement.CompanySstNo ?? "-";

        ws.Cell(4, 11).Value = "NO. SIJIL PENGECUALIAN :";
        ws.Cell(4, 11).Style.Font.Bold = true;
        ws.Cell(4, 14).Value = $"{statement.CjNo} (R{statement.RelNo})";

        ws.Cell(5, 11).Value = "BUTIRAN PENGECUALIAN :";
        ws.Cell(5, 11).Style.Font.Bold = true;
        ws.Cell(5, 14).Value = PoCjScheduleCodes.ShortLabelOf(statement.ScheduleCode);

        ws.Cell(6, 11).Value = "TEMPOH LAPORAN :";
        ws.Cell(6, 11).Style.Font.Bold = true;
        ws.Cell(6, 14).Value = $"{statement.PeriodFrom:dd/MM/yyyy} HINGGA {statement.PeriodTo:dd/MM/yyyy}";

        const int h1 = 8;
        const int h2 = 9;

        SetHeader(ws, h1, 1, h2, 1, "BIL.");
        SetHeader(ws, h1, 2, h2, 2, "PERIHAL BARANG\n(KOD / HS / UOM)");
        SetHeader(ws, h1, 3, h2, 3, "NAMA PEMBEKAL\n(NO. SST)");

        SetHeader(ws, h1, 4, h1, 5, $"STOK PERMULAAN PADA\n{statement.PeriodFrom:dd/MM/yyyy}");
        SetHeader(ws, h2, 4, h2, 4, "KUANTITI");
        SetHeader(ws, h2, 5, h2, 5, "NILAI (RM)");

        SetHeader(ws, h1, 6, h1, 8, "PEMBELIAN TEMPATAN / PENGIMPORTAN");
        SetHeader(ws, h2, 6, h2, 6, "TARIKH / NO. INVOIS / DO / NO. K1");
        SetHeader(ws, h2, 7, h2, 7, "KUANTITI");
        SetHeader(ws, h2, 8, h2, 8, "NILAI (RM)");

        SetHeader(ws, h1, 9, h1, 10, "DIGUNAKAN DALAM PENGILANGAN\n(BARANG SIAP BERCUKAI)");
        SetHeader(ws, h2, 9, h2, 9, "KUANTITI");
        SetHeader(ws, h2, 10, h2, 10, "NILAI (RM)");

        SetHeader(ws, h1, 11, h1, 12, "DIGUNAKAN DALAM PENGILANGAN\n(BARANG SIAP DIKECUALIKAN)");
        SetHeader(ws, h2, 11, h2, 11, "KUANTITI");
        SetHeader(ws, h2, 12, h2, 12, "NILAI (RM)");

        SetHeader(ws, h1, 13, h1, 14, "DILEPASKAN / DIJUAL / SISA /\nDIGUNAKAN SECARA LAIN");
        SetHeader(ws, h2, 13, h2, 13, "KUANTITI");
        SetHeader(ws, h2, 14, h2, 14, "NILAI (RM)");

        SetHeader(ws, h1, 15, h1, 16, $"BAKI AKHIR PADA\n{statement.PeriodTo:dd/MM/yyyy}");
        SetHeader(ws, h2, 15, h2, 15, "KUANTITI");
        SetHeader(ws, h2, 16, h2, 16, "NILAI (RM)");

        SetHeader(ws, h1, 17, h2, 17, "CATATKAN C3 / C4");

        var curRow = h2 + 1;
        foreach (var r in statement.JadualC01Rows)
        {
            var hs = string.IsNullOrWhiteSpace(r.HsCode) ? string.Empty : $" [HS: {r.HsCode}]";
            var itemText = $"{r.ICode} — {r.IDesc}{hs} ({r.Uom})";
            var suppText = string.IsNullOrWhiteSpace(r.SupplierSstNo)
                ? r.SupplierName
                : $"{r.SupplierName} ({r.SupplierSstNo})";

            ws.Cell(curRow, 1).Value = r.Bil;
            ws.Cell(curRow, 2).Value = itemText;
            ws.Cell(curRow, 3).Value = suppText;

            SetQty(ws.Cell(curRow, 4), r.OpeningQty);
            SetMoney(ws.Cell(curRow, 5), canCost ? r.OpeningValueRm : null);

            ws.Cell(curRow, 6).Value = r.PurchaseRefDisplay;
            SetQty(ws.Cell(curRow, 7), r.PurchaseQty);
            SetMoney(ws.Cell(curRow, 8), canCost ? r.PurchaseValueRm : null);

            SetQty(ws.Cell(curRow, 9), r.MfgTaxableQty);
            SetMoney(ws.Cell(curRow, 10), canCost ? r.MfgTaxableValueRm : null);

            SetQty(ws.Cell(curRow, 11), r.MfgExemptQty);
            SetMoney(ws.Cell(curRow, 12), canCost ? r.MfgExemptValueRm : null);

            SetQty(ws.Cell(curRow, 13), r.ScrapOrOtherQty);
            SetMoney(ws.Cell(curRow, 14), canCost ? r.ScrapOrOtherValueRm : null);

            SetQty(ws.Cell(curRow, 15), r.ClosingQty);
            SetMoney(ws.Cell(curRow, 16), canCost ? r.ClosingValueRm : null);

            ws.Cell(curRow, 17).Value = string.IsNullOrWhiteSpace(r.OtherUsageNote)
                ? r.ScheduleNote
                : string.IsNullOrWhiteSpace(r.ScheduleNote)
                    ? r.OtherUsageNote
                    : $"{r.ScheduleNote} · {r.OtherUsageNote}";

            StyleDataRow(ws, curRow, 17);
            curRow++;
        }

        // Totals row
        ws.Cell(curRow, 2).Value = "JUMLAH";
        ws.Cell(curRow, 2).Style.Font.Bold = true;
        SetQty(ws.Cell(curRow, 7), statement.JadualC01Rows.Sum(x => x.PurchaseQty));
        if (canCost)
        {
            SetMoney(ws.Cell(curRow, 8), statement.JadualC01Rows.Sum(x => x.PurchaseValueRm ?? 0m));
        }

        ws.Range(curRow, 1, curRow, 17).Style.Font.Bold = true;
        StyleDataRow(ws, curRow, 17);

        // JKDM Declaration & Signatory Block
        var signRow = curRow + 2;
        ws.Cell(signRow, 1).Value = "Saya akui butir-butir maklumat yang dinyatakan dalam laporan ini adalah betul dan benar.";
        ws.Cell(signRow, 1).Style.Font.Italic = true;

        ws.Cell(signRow + 2, 1).Value = "Tandatangan Pegawai Yang Diberi Kuasa : ___________________________";
        ws.Cell(signRow + 3, 1).Value = $"Disediakan Oleh : {statement.PreparedBy}";
        ws.Cell(signRow + 4, 1).Value = $"Tarikh : {statement.GeneratedAt:dd/MM/yyyy hh:mm tt}";

        ws.Cell(signRow + 2, 11).Value = "Nama Penuh : ___________________________";
        ws.Cell(signRow + 3, 11).Value = "Jawatan : ___________________________";
        ws.Cell(signRow + 4, 11).Value = "Cop Rasmi Syarikat :";

        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public static byte[] BuildClassicCj5(PoCjStatementResult statement)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Penyata C.J.5");
        ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
        ws.PageSetup.FitToPages(1, 0);

        var canCost = statement.CanViewCost;
        var regDisplay = string.IsNullOrWhiteSpace(statement.CompanyRegNo)
            ? statement.CompanyName
            : $"{statement.CompanyName} ({statement.CompanyRegNo})";

        ws.Cell(1, 1).Value = "PENYATA PEMBELIAN, PENGGUNAAN BAHAN MENTAH / KOMPONEN BEBAS DARI CUKAI JUALAN (C.J.5)";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 12;

        ws.Cell(1, 9).Value = regDisplay;
        ws.Cell(1, 9).Style.Font.Bold = true;

        ws.Cell(3, 1).Value = $"RUJUKAN KELULUSAN : {statement.CjNo} (R{statement.RelNo})";
        ws.Cell(4, 1).Value =
            $"TEMPOH PENGECUALIAN : {(statement.CjDtFrom.HasValue ? statement.CjDtFrom.Value.ToString("dd/MM/yyyy") : "-")} TO {(statement.CjDtTo.HasValue ? statement.CjDtTo.Value.ToString("dd/MM/yyyy") : "-")}";

        var distinctItems = statement.ClassicCj5Rows
            .Select(x => $"{x.ICode} ({x.IDesc})")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var totalApproved = statement.ClassicCj5Rows
            .GroupBy(x => x.ICode, StringComparer.OrdinalIgnoreCase)
            .Sum(g => g.First().ApprovedQty);

        ws.Cell(5, 1).Value = $"JENIS BARANGAN : {(distinctItems.Count > 0 ? string.Join("; ", distinctItems) : "-")}";
        ws.Cell(6, 1).Value = $"KUANTITI YANG DILULUSKAN : {totalApproved:n4}";

        const int h1 = 8;
        const int h2 = 9;

        SetHeader(ws, h1, 1, h2, 1, "TARIKH");
        SetHeader(ws, h1, 2, h1, 3, "NAMA PEMBEKAL");
        SetHeader(ws, h2, 2, h2, 2, "CJ5");
        SetHeader(ws, h2, 3, h2, 3, "CJ5A");
        SetHeader(ws, h1, 4, h2, 4, "NOMBOR INVOIS / DO /\nBORANG IKRAR KASTAM (K1)");
        SetHeader(ws, h1, 5, h1, 6, "KUANTITI BELI / IMPORT");
        SetHeader(ws, h2, 5, h2, 5, "CJ5");
        SetHeader(ws, h2, 6, h2, 6, "CJ5A");
        SetHeader(ws, h1, 7, h2, 7, "HARGA (RM)");
        SetHeader(ws, h1, 8, h2, 8, "BAKI C.J.5");
        SetHeader(ws, h1, 9, h2, 9, "KUANTITI DIGUNAKAN\nDALAM PENGILANGAN");
        SetHeader(ws, h1, 10, h2, 10, "KUANTITI DIGUNAKAN\nDENGAN CARA LAIN");
        SetHeader(ws, h1, 11, h2, 11, "BAKI DALAM STOK");
        SetHeader(ws, h1, 12, h2, 12, "SISA");

        var curRow = h2 + 1;
        foreach (var r in statement.ClassicCj5Rows)
        {
            SetDate(ws.Cell(curRow, 1), r.PurchaseDate);
            ws.Cell(curRow, 2).Value = r.SupplierCj5 ?? string.Empty;
            ws.Cell(curRow, 3).Value = r.SupplierCj5a ?? string.Empty;
            ws.Cell(curRow, 4).Value = r.DocAndK1Ref ?? string.Empty;
            SetQty(ws.Cell(curRow, 5), r.QtyCj5);
            SetQty(ws.Cell(curRow, 6), r.QtyCj5a);
            SetMoney(ws.Cell(curRow, 7), canCost ? r.UnitPriceRm : null, "#,##0.0000");
            SetQty(ws.Cell(curRow, 8), r.RemainingCj5Balance);
            SetQty(ws.Cell(curRow, 9), r.MfgUsedQty);
            SetQty(ws.Cell(curRow, 10), r.OtherUsedQty);
            SetQty(ws.Cell(curRow, 11), r.StockBalanceQty);
            SetQty(ws.Cell(curRow, 12), r.ScrapQty);

            StyleDataRow(ws, curRow, 12);
            curRow++;
        }

        var footerRow = curRow + 2;
        ws.Cell(footerRow, 1).Value = $"PREPARED BY : {statement.PreparedBy}";
        ws.Cell(footerRow, 9).Value = $"DATE : {statement.GeneratedAt:dd-MM-yyyy hh:mm tt}";

        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static void SetHeader(IXLWorksheet ws, int r1, int c1, int r2, int c2, string text)
    {
        var range = ws.Range(r1, c1, r2, c2);
        if (r1 != r2 || c1 != c2)
        {
            range.Merge();
        }

        var cell = ws.Cell(r1, c1);
        cell.Value = text;
        range.Style.Font.Bold = true;
        range.Style.Fill.BackgroundColor = XLColor.FromHtml("#e2e8f0");
        range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        range.Style.Alignment.WrapText = true;
        range.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
    }

    private static void StyleDataRow(IXLWorksheet ws, int row, int maxCol)
    {
        var range = ws.Range(row, 1, row, maxCol);
        range.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
    }

    private static void SetDate(IXLCell cell, DateTime? value)
    {
        if (value.HasValue)
        {
            cell.Value = value.Value;
            cell.Style.DateFormat.Format = "dd/MM/yyyy";
        }
    }

    private static void SetQty(IXLCell cell, decimal value)
    {
        cell.Value = value;
        cell.Style.NumberFormat.Format = "#,##0.0000";
    }

    private static void SetMoney(IXLCell cell, decimal? value, string format = "#,##0.00")
    {
        if (value.HasValue)
        {
            cell.Value = value.Value;
            cell.Style.NumberFormat.Format = format;
        }
        else
        {
            cell.Value = string.Empty;
        }
    }
}
