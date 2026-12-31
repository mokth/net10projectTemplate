using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Purchase;
using ErpWeb.Purchase;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Moq;

namespace ErpWeb.Tests.Procurement.Inquiry;

[Trait(TestCategories.Name, TestCategories.Purchase)]
public sealed class PoSupplierPerformanceExportTests
{
    private static readonly DateTime Today = new(2026, 12, 16);

    [Fact]
    public async Task Excel_keeps_all_evidence_keys_typed_figures_and_literal_text()
    {
        var data = Fixture(501);
        var bytes = await PoSupplierPerformanceExport.RenderAsync(data, PoSupplierPerformanceFileType.Excel, default);
        using var workbook = new XLWorkbook(new MemoryStream(Assert.IsType<byte[]>(bytes)));
        var summary = workbook.Worksheet("Summary");
        Assert.Equal(501d, summary.Cell(2, 8).GetDouble());
        Assert.Equal(XLDataType.DateTime, summary.Cell(2, 12).DataType);
        Assert.Equal("Base-currency invoice evidence.", summary.Cell(2, 18).GetString());
        var evidence = workbook.Worksheet("Evidence");
        Assert.Equal(502, evidence.LastRowUsed()!.RowNumber());
        Assert.Equal("INV-EVID-0501", evidence.Cell(502, 3).GetString());
        Assert.Equal(12.345678d, evidence.Cell(502, 17).GetDouble());
        Assert.Equal(3.12345678d, evidence.Cell(502, 18).GetDouble());
        Assert.Equal(XLDataType.DateTime, evidence.Cell(502, 5).DataType);
        Assert.Equal("=2+2", evidence.Cell(502, 24).GetString());
        Assert.False(evidence.Cell(502, 24).HasFormula);
    }

    [Fact]
    public async Task Pdf_paginates_a_fixed_report_and_both_formats_refuse_overflow()
    {
        var bytes = await PoSupplierPerformanceExport.RenderAsync(Fixture(48), PoSupplierPerformanceFileType.Pdf, default);
        var document = Encoding.Latin1.GetString(Assert.IsType<byte[]>(bytes));
        Assert.StartsWith("%PDF-", document);
        Assert.True(Regex.Matches(document, @"/Type\s*/Page\b").Count > 1);

        var limit = Fixture(50_001);
        Assert.Null(await PoSupplierPerformanceExport.RenderAsync(limit, PoSupplierPerformanceFileType.Excel, default));
        Assert.Null(await PoSupplierPerformanceExport.RenderAsync(limit, PoSupplierPerformanceFileType.Pdf, default));
    }

    [Fact]
    public async Task Endpoint_rejects_missing_antiforgery_mismatched_format_and_revoked_file_permission()
    {
        var data = Fixture(1);
        var request = new PoSupplierPerformanceExportRequest(data.Summary.Query, data.Summary.EvidenceToken,
            PoSupplierPerformanceFileType.Excel, [PoSupplierPerformanceSection.InvoicePrices]);
        var inquiry = new Mock<IPoSupplierPerformanceService>(MockBehavior.Strict);
        var antiforgery = new Mock<IAntiforgery>(MockBehavior.Strict);
        antiforgery.Setup(service => service.ValidateRequestAsync(It.IsAny<HttpContext>()))
            .ThrowsAsync(new AntiforgeryValidationException("Missing test token"));
        var invalid = Context(request);
        var result = await PoSupplierPerformanceExportEndpoints.ExportAsync(invalid, antiforgery.Object, inquiry.Object,
            PoSupplierPerformanceFileType.Excel, default);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal("private, no-store", invalid.Response.Headers.CacheControl.ToString());
        Assert.Equal("nosniff", invalid.Response.Headers.XContentTypeOptions.ToString());
        inquiry.VerifyNoOtherCalls();

        antiforgery.Setup(service => service.ValidateRequestAsync(It.IsAny<HttpContext>())).Returns(Task.CompletedTask);
        var wrongRoute = await PoSupplierPerformanceExportEndpoints.ExportAsync(Context(request), antiforgery.Object, inquiry.Object,
            PoSupplierPerformanceFileType.Pdf, default);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(wrongRoute).StatusCode);
        inquiry.VerifyNoOtherCalls();

        inquiry.Setup(service => service.GetExportAsync(It.IsAny<PoSupplierPerformanceExportRequest>(), default))
            .ReturnsAsync(IvMasterOperationResult<PoSupplierPerformanceExportData>.Ok(data));
        inquiry.SetupSequence(service => service.RevalidateExportAsync(It.IsAny<PoSupplierPerformanceExportRequest>(), default))
            .ReturnsAsync(false).ReturnsAsync(true);
        var denied = await PoSupplierPerformanceExportEndpoints.ExportAsync(Context(request), antiforgery.Object, inquiry.Object,
            PoSupplierPerformanceFileType.Excel, default);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(denied).StatusCode);
        Assert.False(denied is IFileHttpResult);

        var allowed = await PoSupplierPerformanceExportEndpoints.ExportAsync(Context(request), antiforgery.Object, inquiry.Object,
            PoSupplierPerformanceFileType.Excel, default);
        Assert.Equal("Supplier-performance-20261216.xlsx", Assert.IsAssignableFrom<IFileHttpResult>(allowed).FileDownloadName);
        inquiry.Verify(service => service.RevalidateExportAsync(It.IsAny<PoSupplierPerformanceExportRequest>(), default), Times.Exactly(2));
    }

    private static DefaultHttpContext Context(PoSupplierPerformanceExportRequest request)
    {
        var body = "payload=" + Uri.EscapeDataString(JsonSerializer.Serialize(request));
        var context = new DefaultHttpContext();
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        return context;
    }

    private static PoSupplierPerformanceExportData Fixture(int count)
    {
        const PoSupplierPerformanceSection section = PoSupplierPerformanceSection.InvoicePrices;
        const PoSupplierPerformanceMetric metric = PoSupplierPerformanceMetric.InvoiceSamples;
        var query = new PoSupplierPerformanceQuery { ItemCode = "ITEM1", Mode = PoSupplierPerformanceMode.ByItem,
            DateFrom = Today.AddMonths(-12), DateTo = Today, RequestedUom = "KG", Currency = "MYR" };
        var candidate = new PoSupplierPerformanceCandidate("S:SUP1", "SUP1", "Supplier 1",
            [new(section, PoSupplierPerformanceState.Available, [new(metric, count, Date: Today)], count, "Base-currency invoice evidence.")]);
        var summary = new PoSupplierPerformanceSummary(query, "HQ", Today, new DateTimeOffset(Today, TimeSpan.Zero),
            [candidate], [], "fixture-proof", [], []);
        var rows = Enumerable.Range(1, count).Select(index => new PoSupplierPerformanceEvidence($"INV-EVID-{index:D4}", "S:SUP1",
            query.ItemCode, Today, "INV", "INV001", null, null, "=2+2", [metric])
        {
            UnitPrice = 12.345678m, ExchangeRate = 3.12345678m, Quantity = 1m, Uom = "KG",
            Amount = 12.345678m, Currency = "MYR", AdjustedLocalAmount = 38.683276m
        }).ToArray();
        return new(summary, [new(section, rows)]);
    }
}
