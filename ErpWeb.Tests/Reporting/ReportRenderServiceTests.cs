using System.Runtime.CompilerServices;
using System.Text;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Reporting;
using ErpWeb.Core.Reporting.Providers;
using ErpWeb.Core.Sales;
using ErpWeb.Model.Entities;
using ErpWeb.Report.Reporting;
using Xunit;

namespace ErpWeb.Tests.Reporting;

public sealed class ReportRenderServiceTests
{
    private static string RepoRoot => FindRepoRoot();

    private static string FindRepoRoot([CallerFilePath] string sourceFile = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(sourceFile), AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start))
            {
                continue;
            }
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "ErpWeb.slnx")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("Unable to locate repository root containing ErpWeb.slnx.");
    }

    [Fact]
    public async Task RenderPdf_RendersStandardSalesInvoiceRepxToValidPdf()
    {
        var repxPath = Path.Combine(RepoRoot, "ErpWeb", "Reports", "Sales", "Invoice", "Invoice.repx");
        Assert.True(File.Exists(repxPath), $"Expected template at {repxPath}");

        var doc = new SaInvoiceDocument
        {
            InvNo = "INV-2026-0001",
            InvDate = new DateTime(2026, 12, 21),
            Status = "POSTED",
            CustCode = "CUST01",
            CustName = "Acme Manufacturing Sdn Bhd",
            InvName = "Acme Manufacturing Sdn Bhd",
            InvAddress1 = "12 Industrial Park",
            InvAddress2 = "47100 Puchong, Selangor",
            ShipName = "Acme Warehouse B",
            ShipAddress1 = "14 Industrial Park",
            Currency = "MYR",
            GrossAmnt = 150.00m,
            Taxes = 9.00m,
            TotAmnt = 159.00m,
            Lines =
            [
                new SaInvoiceLineDto
                {
                    Line = 1,
                    ICode = "ITEM-001",
                    IDesc = "Precision Steel Bracket",
                    StdUom = "PCS",
                    Qty = 10m,
                    UnitPrice = 15.00m,
                    Amount = 150.00m,
                    TaxAmt = 9.00m,
                    NetAmount = 150.00m
                }
            ]
        };

        var company = new Company
        {
            CompanyCode = "COMPA",
            CompanyName = "Wincom Precision Sdn Bhd",
            Address1 = "1 Tech Avenue",
            Address2 = "Kuala Lumpur"
        };

        using var ds = SaInvoiceReportDataProvider.BuildDataSet(doc, company, "COMPA", "HQ");
        var template = new ResolvedReportTemplate(ReportModules.Sales, ReportDocTypes.Invoice, "Invoice", false, null, repxPath);

        var renderer = new DevExpressReportRenderService();
        var output = await renderer.RenderPdfAsync(template, ds, "Lines");

        Assert.True(output.PageCount >= 1);
        Assert.True(output.PdfBytes.Length > 500);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(output.PdfBytes, 0, 5));
    }

    [Fact]
    public async Task RenderPdf_RendersStandardPurchaseOrderRepxToValidPdf()
    {
        var repxPath = Path.Combine(RepoRoot, "ErpWeb", "Reports", "Procurement", "PurchaseOrder", "PurchaseOrder.repx");
        Assert.True(File.Exists(repxPath), $"Expected template at {repxPath}");

        var doc = new PoOrderDocument
        {
            PoNo = "PO-2026-0007",
            PoRelNo = 2,
            PoDate = new DateTime(2026, 12, 21),
            Status = "OPEN",
            VendCode = "SUPP01",
            VendName = "Global Alloy Supplies",
            VendAddress1 = "88 Harbor Road",
            VendAddress2 = "Penang",
            ShipName = "Wincom HQ Receiving",
            ShipAddress1 = "1 Tech Avenue",
            CurCode = "MYR",
            Gross = 500.00m,
            Taxes = 30.00m,
            Total = 530.00m,
            Lines =
            [
                new PoOrderLineDto
                {
                    Line = 1,
                    ICode = "RAW-100",
                    IDesc = "Aluminum Sheet 2mm",
                    PoDesc = "Aluminum Sheet 2mm Grade 6061",
                    PurchaseUom = "SHT",
                    PoPurQty = 20m,
                    PoUnitPrice = 25.00m,
                    Amount = 500.00m,
                    TaxAmount = 30.00m,
                    NetAmount = 500.00m
                }
            ]
        };

        var company = new Company { CompanyCode = "COMPA", CompanyName = "Wincom Precision Sdn Bhd", Address1 = "1 Tech Avenue" };

        using var ds = PoOrderReportDataProvider.BuildDataSet(doc, company, "COMPA", "HQ");
        var template = new ResolvedReportTemplate(ReportModules.Procurement, ReportDocTypes.PurchaseOrder, "PurchaseOrder", false, null, repxPath);

        var renderer = new DevExpressReportRenderService();
        var output = await renderer.RenderPdfAsync(template, ds, "Lines");

        Assert.True(output.PageCount >= 1);
        Assert.True(output.PdfBytes.Length > 500);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(output.PdfBytes, 0, 5));
    }

    [Fact]
    public async Task RenderPdf_RejectsDtdAndNonXmlRepxFiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "erp-report-render-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dtdPath = Path.Combine(tempDir, "BadDtd.repx");
            File.WriteAllText(dtdPath, "<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><XtraReportsLayoutSerializer />");

            var codeDomPath = Path.Combine(tempDir, "LegacyCodeDom.repx");
            File.WriteAllText(codeDomPath, "// XtraReportSerialization\nnamespace XtraReportSerialization { }");

            using var ds = new System.Data.DataSet();
            var renderer = new DevExpressReportRenderService();

            var ex1 = await Assert.ThrowsAsync<ReportRenderException>(() =>
                renderer.RenderPdfAsync(new ResolvedReportTemplate("Sales", "Invoice", "BadDtd", false, null, dtdPath), ds, "Lines"));
            Assert.Equal(ReportFailureKind.InvalidRequest, ex1.FailureKind);

            var ex2 = await Assert.ThrowsAsync<ReportRenderException>(() =>
                renderer.RenderPdfAsync(new ResolvedReportTemplate("Sales", "Invoice", "LegacyCodeDom", false, null, codeDomPath), ds, "Lines"));
            Assert.Equal(ReportFailureKind.InvalidRequest, ex2.FailureKind);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
