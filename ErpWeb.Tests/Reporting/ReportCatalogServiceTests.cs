using ErpWeb.Core.Reporting;
using Xunit;

namespace ErpWeb.Tests.Reporting;

public sealed class ReportCatalogServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly FileSystemReportCatalogService _catalog;

    public ReportCatalogServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "erp-report-catalog-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _catalog = new FileSystemReportCatalogService(_tempRoot);
    }

    [Fact]
    public async Task GetAvailableReports_ReturnsStandardAndLoggedInCompanyOnly_NeverOtherCompanies()
    {
        WriteDummyRepx(Path.Combine(_tempRoot, "Sales", "Invoice", "Invoice.repx"));
        WriteDummyRepx(Path.Combine(_tempRoot, "Sales", "Invoice", "COMPA", "InvoiceA.repx"));
        WriteDummyRepx(Path.Combine(_tempRoot, "Sales", "Invoice", "COMPB", "InvoiceB.repx"));
        // Non-.repx files must be ignored
        File.WriteAllText(Path.Combine(_tempRoot, "Sales", "Invoice", "Notes.txt"), "ignore");

        var companyAReports = await _catalog.GetAvailableReportsAsync(ReportModules.Sales, ReportDocTypes.Invoice, "COMPA");

        Assert.Equal(2, companyAReports.Count);
        Assert.Contains(companyAReports, r => r.ReportName == "Invoice" && !r.IsCompanySpecific && r.CompanyCode is null);
        Assert.Contains(companyAReports, r => r.ReportName == "InvoiceA" && r.IsCompanySpecific && r.CompanyCode == "COMPA");
        Assert.DoesNotContain(companyAReports, r => r.ReportName == "InvoiceB" || r.CompanyCode == "COMPB");
    }

    [Fact]
    public async Task GetAvailableReports_DiscoversNewlyAddedRepxImmediatelyWithoutRestart()
    {
        var initial = await _catalog.GetAvailableReportsAsync(ReportModules.Sales, ReportDocTypes.Invoice, "COMPA");
        Assert.Empty(initial);

        WriteDummyRepx(Path.Combine(_tempRoot, "Sales", "Invoice", "COMPA", "InvoiceCustom.repx"));

        var updated = await _catalog.GetAvailableReportsAsync(ReportModules.Sales, ReportDocTypes.Invoice, "COMPA");
        var single = Assert.Single(updated);
        Assert.Equal("InvoiceCustom", single.ReportName);
        Assert.True(single.IsCompanySpecific);
        Assert.Equal("COMPA", single.CompanyCode);
    }

    [Theory]
    [InlineData("../Sales", "Invoice", "COMPA")]
    [InlineData("Sales", "../Invoice", "COMPA")]
    [InlineData("Sales", "Invoice", "../COMPB")]
    [InlineData("Sales", "Invoice", "COMPA\\..\\COMPB")]
    [InlineData("UnknownModule", "Invoice", "COMPA")]
    [InlineData("Sales", "UnknownDocType", "COMPA")]
    public async Task GetAvailableReports_RejectsPathTraversalAndUnknownRegistryEntries(
        string module, string docType, string companyCode)
    {
        WriteDummyRepx(Path.Combine(_tempRoot, "Sales", "Invoice", "COMPB", "Secret.repx"));

        var list = await _catalog.GetAvailableReportsAsync(module, docType, companyCode);

        Assert.DoesNotContain(list, r => r.ReportName == "Secret");
    }

    [Theory]
    [InlineData("../COMPB/InvoiceB", true)]
    [InlineData("..\\COMPB\\InvoiceB", true)]
    [InlineData("COMPB/InvoiceB", false)]
    [InlineData("InvoiceB", true)] // COMPA cannot resolve COMPB's file
    [InlineData("", false)]
    [InlineData("...", false)]
    public async Task ResolveTemplate_BlocksTraversalAndCrossCompanyAccess(string reportName, bool isCompanySpecific)
    {
        WriteDummyRepx(Path.Combine(_tempRoot, "Sales", "Invoice", "Invoice.repx"));
        WriteDummyRepx(Path.Combine(_tempRoot, "Sales", "Invoice", "COMPB", "InvoiceB.repx"));

        var resolved = await _catalog.ResolveTemplateAsync(
            ReportModules.Sales,
            ReportDocTypes.Invoice,
            "COMPA",
            reportName,
            isCompanySpecific);

        Assert.Null(resolved);
    }

    [Fact]
    public async Task ResolveTemplate_ResolvesStandardAndCompanyFilesSafely()
    {
        var standardPath = Path.Combine(_tempRoot, "Sales", "Invoice", "Invoice.repx");
        var customPath = Path.Combine(_tempRoot, "Sales", "Invoice", "COMPA", "InvoiceA.repx");
        WriteDummyRepx(standardPath);
        WriteDummyRepx(customPath);

        var std = await _catalog.ResolveTemplateAsync(ReportModules.Sales, ReportDocTypes.Invoice, "COMPA", "Invoice", isCompanySpecific: false);
        var custom = await _catalog.ResolveTemplateAsync(ReportModules.Sales, ReportDocTypes.Invoice, "COMPA", "InvoiceA", isCompanySpecific: true);

        Assert.NotNull(std);
        Assert.Equal(Path.GetFullPath(standardPath), std!.FilePath);
        Assert.False(std.IsCompanySpecific);

        Assert.NotNull(custom);
        Assert.Equal(Path.GetFullPath(customPath), custom!.FilePath);
        Assert.True(custom.IsCompanySpecific);
        Assert.Equal("COMPA", custom.CompanyCode);
    }

    private static void WriteDummyRepx(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "<XtraReportsLayoutSerializer />");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore transient cleanup locks.
        }
    }
}
