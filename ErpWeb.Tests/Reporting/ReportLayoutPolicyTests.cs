using ErpWeb.Core.Reporting;
using Microsoft.Extensions.Configuration;

namespace ErpWeb.Tests.Reporting;

public sealed class ReportLayoutPolicyTests
{
    [Theory]
    [InlineData("NEW", ReportLayoutPolicy.CopyMark.Draft)]
    [InlineData("OPEN", ReportLayoutPolicy.CopyMark.CurrentCopy)]
    [InlineData("RECEIVED", ReportLayoutPolicy.CopyMark.CurrentCopy)]
    [InlineData("CLOSED", ReportLayoutPolicy.CopyMark.CurrentCopy)]
    [InlineData("PENDING", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData("CHECKED", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData("CANCELLED", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData("APPROVED", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData("POSTED", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData(null, ReportLayoutPolicy.CopyMark.Denied)]
    public void PurchaseOrder_UsesOperationalStatusOnly(string? status, ReportLayoutPolicy.CopyMark expected) =>
        Assert.Equal(expected, ReportLayoutPolicy.GetCopyMark(ReportModules.Procurement, ReportDocTypes.PurchaseOrder, status));

    [Theory]
    [InlineData("NEW", ReportLayoutPolicy.CopyMark.Draft)]
    [InlineData("POSTED", ReportLayoutPolicy.CopyMark.CurrentCopy)]
    [InlineData("CANCELLED", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData("OPEN", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData(null, ReportLayoutPolicy.CopyMark.Denied)]
    public void Invoice_UsesOperationalStatusOnly(string? status, ReportLayoutPolicy.CopyMark expected) =>
        Assert.Equal(expected, ReportLayoutPolicy.GetCopyMark(ReportModules.Sales, ReportDocTypes.Invoice, status));

    [Fact]
    public void UnknownTargetOrModuleMismatchFailsClosed()
    {
        Assert.Equal(ReportLayoutPolicy.CopyMark.Denied, ReportLayoutPolicy.GetCopyMark(ReportModules.Sales, ReportDocTypes.PurchaseOrder, "NEW"));
        Assert.Equal(ReportLayoutPolicy.CopyMark.CurrentCopy, ReportLayoutPolicy.GetCopyMark(ReportModules.Inventory, ReportDocTypes.StockTransfer, "POSTED"));
    }

    [Theory]
    [InlineData(null, null, false, false)]
    [InlineData(null, "true", false, false)]
    [InlineData("false", "true", false, false)]
    [InlineData("true", null, true, false)]
    [InlineData("true", "false", true, false)]
    [InlineData("true", "true", true, true)]
    public void MissingFlagsDefaultOffAndDesignerRequiresLayouts(string? layouts, string? designer, bool expectedLayouts, bool expectedRequest)
    {
        var values = new Dictionary<string, string?>();
        if (layouts is not null) values[ReportLayoutPolicy.LayoutsFeatureKey] = layouts;
        if (designer is not null) values[ReportLayoutPolicy.DesignerFeatureKey] = designer;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        Assert.Equal(expectedLayouts, ReportLayoutPolicy.LayoutsEnabled(config));
        Assert.Equal(expectedRequest, ReportLayoutPolicy.DesignerRequested(config));
    }

    [Theory]
    [InlineData("NEW", null, ReportLayoutPolicy.CopyMark.Draft)]
    [InlineData("NEW", "", ReportLayoutPolicy.CopyMark.Draft)]
    [InlineData("NEW", "NEW", ReportLayoutPolicy.CopyMark.Draft)]
    [InlineData("NEW", "FAILED", ReportLayoutPolicy.CopyMark.Draft)]
    [InlineData("NEW", "VALID", ReportLayoutPolicy.CopyMark.CurrentCopy)]
    [InlineData("POSTED", null, ReportLayoutPolicy.CopyMark.CurrentCopy)]
    [InlineData("POSTED", "", ReportLayoutPolicy.CopyMark.CurrentCopy)]
    [InlineData("POSTED", "VALID", ReportLayoutPolicy.CopyMark.CurrentCopy)]
    [InlineData("NEW", "SUBMITTING", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData("NEW", "SUBMITTED", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData("NEW", "INVALID", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData("NEW", "REJECTED", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData("NEW", "CANCELLED", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData("POSTED", "CANCELLED", ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData("CANCELLED", null, ReportLayoutPolicy.CopyMark.Denied)]
    [InlineData(null, "VALID", ReportLayoutPolicy.CopyMark.Denied)]
    public void SelfBilled_UsesOperationalAndIrbmStatus(string? status, string? irbmStatus, ReportLayoutPolicy.CopyMark expected) =>
        Assert.Equal(expected, ReportLayoutPolicy.GetSelfBilledCopyMark(status, irbmStatus));
}

