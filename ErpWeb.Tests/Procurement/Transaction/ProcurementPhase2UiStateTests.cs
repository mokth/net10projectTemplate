using ErpWeb.UI.Purchase.Transactions;

namespace ErpWeb.Tests.Procurement.Transaction;

[Trait(TestCategories.Name, TestCategories.Purchase)]
public sealed class ProcurementPhase2UiStateTests
{
    [Fact]
    public void PoPrHeaderCollapseLogic_expands_on_collapsed_field_or_unmapped_error_only()
    {
        Assert.False(PoPrHeaderCollapseLogic.ShouldAutoExpand(new Dictionary<string, string>()));
        Assert.False(PoPrHeaderCollapseLogic.ShouldAutoExpand(new Dictionary<string, string>
        {
            ["CreateDt"] = "Date is required.",
            ["Lines[0].PurchaseQty"] = "Qty must be positive."
        }));

        Assert.True(PoPrHeaderCollapseLogic.ShouldAutoExpand(new Dictionary<string, string>
        {
            ["Remarks"] = "Remarks too long."
        }));
        Assert.True(PoPrHeaderCollapseLogic.ShouldAutoExpand(new Dictionary<string, string>
        {
            ["AuthorisedBy"] = "Invalid authorizer."
        }));
        Assert.True(PoPrHeaderCollapseLogic.ShouldAutoExpand(new Dictionary<string, string>
        {
            ["DocumentPolicy"] = "Unmapped document error."
        }));
    }

    [Fact]
    public void PoOrderHeaderCollapseLogic_expands_on_collapsed_field_or_unmapped_error_only()
    {
        Assert.False(PoOrderHeaderCollapseLogic.ShouldAutoExpand(new Dictionary<string, string>()));
        Assert.False(PoOrderHeaderCollapseLogic.ShouldAutoExpand(new Dictionary<string, string>
        {
            ["VendCode"] = "Supplier is required.",
            ["CurCode"] = "Currency is required.",
            ["Ext.CustomRef"] = "Extension field required.",
            ["Lines[1].Qty"] = "Qty invalid."
        }));

        Assert.True(PoOrderHeaderCollapseLogic.ShouldAutoExpand(new Dictionary<string, string>
        {
            ["DeptCode"] = "Department required."
        }));
        Assert.True(PoOrderHeaderCollapseLogic.ShouldAutoExpand(new Dictionary<string, string>
        {
            ["SiRemark"] = "Remarks invalid."
        }));
        Assert.True(PoOrderHeaderCollapseLogic.ShouldAutoExpand(new Dictionary<string, string>
        {
            ["HeaderGeneral"] = "Unmapped document-level error."
        }));
    }

    [Fact]
    public void PoCdnStockReturnPostGuard_requires_review_only_for_physical_stock_return_cn_and_checks_snapshot()
    {
        Assert.True(PoCdnStockReturnPostGuard.RequiresReviewModal(isCreditNote: true, returnStock: true));
        Assert.False(PoCdnStockReturnPostGuard.RequiresReviewModal(isCreditNote: true, returnStock: false));
        Assert.False(PoCdnStockReturnPostGuard.RequiresReviewModal(isCreditNote: false, returnStock: false));
        Assert.False(PoCdnStockReturnPostGuard.RequiresReviewModal(isCreditNote: false, returnStock: true));

        var snapshot = PoCdnStockReturnPostSnapshot.Capture("CN001", [1, 2, 3, 4], returnStock: true);
        Assert.True(PoCdnStockReturnPostGuard.IsSnapshotCurrent(snapshot, "CN001", [1, 2, 3, 4], true));
        Assert.False(PoCdnStockReturnPostGuard.IsSnapshotCurrent(snapshot, "CN002", [1, 2, 3, 4], true));
        Assert.False(PoCdnStockReturnPostGuard.IsSnapshotCurrent(snapshot, "CN001", [1, 2, 3, 5], true));
        Assert.False(PoCdnStockReturnPostGuard.IsSnapshotCurrent(snapshot, "CN001", [1, 2, 3, 4], false));
    }
}
