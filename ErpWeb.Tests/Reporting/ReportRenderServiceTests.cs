using System.Runtime.CompilerServices;
using System.Text;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Reporting;
using ErpWeb.Core.Reporting.Providers;
using ErpWeb.Core.Sales;
using ErpWeb.Model.Entities;
using ErpWeb.Report.Designs;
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
    public async Task RenderPdf_RendersStandardSalesOrderRepxFromSqlViewTableWithDynamicSupportColumns()
    {
        var repxPath = Path.Combine(RepoRoot, "ErpWeb", "Reports", "Sales", "SalesOrder", "SalesOrder.repx");
        Assert.True(File.Exists(repxPath), $"Expected template at {repxPath}");

        var viewTable = new System.Data.DataTable("Lines");
        viewTable.Columns.Add("CompanyCode", typeof(string));
        viewTable.Columns.Add("BranchCode", typeof(string));
        viewTable.Columns.Add("DocumentNo", typeof(string));
        viewTable.Columns.Add("Revision", typeof(int));
        viewTable.Columns.Add("Header_CompanyName", typeof(string));
        viewTable.Columns.Add("Header_CompanyAddress1", typeof(string));
        viewTable.Columns.Add("Header_CompanyAddress2", typeof(string));
        viewTable.Columns.Add("Header_SoNo", typeof(string));
        viewTable.Columns.Add("Header_CustRel", typeof(short));
        viewTable.Columns.Add("Header_SoDate", typeof(DateTime));
        viewTable.Columns.Add("Header_CustPo", typeof(string));
        viewTable.Columns.Add("Header_InvName", typeof(string));
        viewTable.Columns.Add("Header_InvAddress1", typeof(string));
        viewTable.Columns.Add("Header_InvAddress2", typeof(string));
        viewTable.Columns.Add("Header_ShipName", typeof(string));
        viewTable.Columns.Add("Header_ShipAddress1", typeof(string));
        viewTable.Columns.Add("Header_GrossAmnt", typeof(decimal));
        viewTable.Columns.Add("Header_Taxes", typeof(decimal));
        viewTable.Columns.Add("Header_TotAmnt", typeof(decimal));
        viewTable.Columns.Add("Line", typeof(int));
        viewTable.Columns.Add("ICode", typeof(string));
        viewTable.Columns.Add("IDesc", typeof(string));
        viewTable.Columns.Add("SellingUom", typeof(string));
        viewTable.Columns.Add("OrderQty", typeof(decimal));
        viewTable.Columns.Add("UnitPrice", typeof(decimal));
        viewTable.Columns.Add("NetAmount", typeof(decimal));
        // Extra column added by support staff in SQL view without touching C#
        viewTable.Columns.Add("SupportCustomNote", typeof(string));

        viewTable.Rows.Add(
            "COMPA", "HQ", "SO-2026-0001", 1,
            "Wincom Precision Sdn Bhd", "1 Tech Avenue", "Kuala Lumpur",
            "SO-2026-0001", (short)1, new DateTime(2026, 12, 21), "CPO-999",
            "Acme Manufacturing Sdn Bhd", "12 Industrial Park", "Selangor",
            "Acme Warehouse", "14 Industrial Park",
            300.00m, 18.00m, 318.00m,
            1, "FG-100", "Precision Housing", "PCS", 10m, 30.00m, 300.00m,
            "Support-added SQL view column works without recompile");

        ReportRegistry.TryResolve(ReportModules.Sales, ReportDocTypes.SalesOrder, out var desc);
        Assert.Equal("vw_Rpt_Sales_SalesOrder", desc.SqlViewName);

        using var ds = SqlViewReportDataLoader.BuildDataSetFromViewTable(desc, viewTable);
        Assert.True(ds.Tables["Header"]!.Columns.Contains("SupportCustomNote"));
        Assert.True(ds.Tables["Lines"]!.Columns.Contains("SupportCustomNote"));

        var template = new ResolvedReportTemplate(ReportModules.Sales, ReportDocTypes.SalesOrder, "SalesOrder", false, null, repxPath);
        var renderer = new DevExpressReportRenderService();
        var output = await renderer.RenderPdfAsync(template, ds, "Lines");

        Assert.True(output.PageCount >= 1);
        Assert.True(output.PdfBytes.Length > 500);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(output.PdfBytes, 0, 5));
    }

    [Fact]
    public async Task RenderPdf_StripsVsDesignerSqlDataSourceComponentStorageAndBindsServerDataSet()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "erp-vs-designer-repx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var repxPath = Path.Combine(tempDir, "VsDesignerExport.repx");
            var xml = """
<?xml version="1.0" encoding="utf-8"?>
<XtraReportsLayoutSerializer SerializerVersion="26.1.3.0" Ref="0" ControlType="DevExpress.XtraReports.UI.XtraReport, DevExpress.XtraReports.v26.1, Version=26.1.3.0, Culture=neutral, PublicKeyToken=b88d1754d700e49a" Name="TestVsExport" DataSource="#Ref-99" DataMember="vw_Rpt_Sales_SalesOrder" PageWidth="827" PageHeight="1169" Version="26.1">
  <ComponentStorage>
    <Item1 Ref="99" ObjectType="DevExpress.DataAccess.Sql.SqlDataSource,DevExpress.DataAccess.v26.1" Name="sqlDataSource1" Base64="INVALID_DEV_CONNECTION" />
  </ComponentStorage>
  <Bands>
    <Item1 Ref="1" ControlType="DetailBand" Name="Detail" HeightF="25">
      <Controls>
        <Item1 Ref="2" ControlType="XRLabel" Name="lblSo" SizeF="300,20" LocationFloat="0,0">
          <ExpressionBindings>
            <Item1 Ref="3" EventName="BeforePrint" PropertyName="Text" Expression="[Header_SoNo]" />
          </ExpressionBindings>
        </Item1>
      </Controls>
    </Item1>
  </Bands>
</XtraReportsLayoutSerializer>
""";
            File.WriteAllText(repxPath, xml);

            var sanitized = Encoding.UTF8.GetString(DevExpressReportRenderService.LoadAndSanitizeRepxXml(repxPath));
            Assert.DoesNotContain("ComponentStorage", sanitized, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SqlDataSource", sanitized, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("INVALID_DEV_CONNECTION", sanitized, StringComparison.OrdinalIgnoreCase);

            var table = new System.Data.DataTable("Lines");
            table.Columns.Add("DocumentNo", typeof(string));
            table.Columns.Add("Header_SoNo", typeof(string));
            table.Rows.Add("SO-001", "SO-001");

            ReportRegistry.TryResolve(ReportModules.Sales, ReportDocTypes.SalesOrder, out var desc);
            using var ds = SqlViewReportDataLoader.BuildDataSetFromViewTable(desc, table);

            var renderer = new DevExpressReportRenderService();
            var output = await renderer.RenderPdfAsync(
                new ResolvedReportTemplate(ReportModules.Sales, ReportDocTypes.SalesOrder, "VsDesignerExport", false, null, repxPath),
                ds,
                "Lines");

            Assert.True(output.PageCount >= 1);
            Assert.Equal("%PDF-", Encoding.ASCII.GetString(output.PdfBytes, 0, 5));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RenderPdf_AllStandardRepxFilesExistAndRenderCleanly()
    {
        Assert.Equal(26, StandardDesignReportCatalog.All.Count);
        var renderer = new DevExpressReportRenderService();

        foreach (var entry in StandardDesignReportCatalog.All)
        {
            var repxPath = Path.Combine(RepoRoot, "ErpWeb", "Reports", entry.Module, entry.DocType, entry.RepxFileName);
            Assert.True(File.Exists(repxPath), $"Missing standard .repx: {repxPath}");

            var table = new System.Data.DataTable("Lines");
            table.Columns.Add("DocumentNo", typeof(string));
            table.Columns.Add("Header_CompanyName", typeof(string));
            table.Columns.Add("Line", typeof(int));
            table.Columns.Add("ICode", typeof(string));
            table.Columns.Add("IDesc", typeof(string));
            table.Rows.Add("DOC-001", "Wincom Precision Sdn Bhd", 1, "ITEM-01", "Sample Item");

            ReportRegistry.TryResolve(entry.Module, entry.DocType, out var desc);
            Assert.Equal(entry.SqlViewName, desc.SqlViewName);

            using var ds = SqlViewReportDataLoader.BuildDataSetFromViewTable(desc, table);
            var template = new ResolvedReportTemplate(entry.Module, entry.DocType, Path.GetFileNameWithoutExtension(entry.RepxFileName), false, null, repxPath);

            var output = await renderer.RenderPdfAsync(template, ds, "Lines");
            Assert.True(output.PageCount >= 1, $"Expected >= 1 page for {entry.RepxFileName}");
            Assert.Equal("%PDF-", Encoding.ASCII.GetString(output.PdfBytes, 0, 5));
        }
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
