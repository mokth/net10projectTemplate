using ErpWeb.Core.Menus;
using ErpWeb.Core.Services;
using ErpWeb.UI.Purchase.Inquiry;
using ErpWeb.UI.Services;
using Moq;

namespace ErpWeb.Tests.Procurement.Inquiry;

[Trait(TestCategories.Name, TestCategories.Purchase)]
public sealed class PoProcurementWorkbenchQuickLinksTests
{
    [Fact]
    public void QuickLinks_cover_all_four_daily_operations_entry_routes_with_safe_workbench_return_url()
    {
        var routes = PoProcurementWorkbenchQuickLinks.All.ToDictionary(x => x.Key);
        Assert.Equal(4, routes.Count);

        Assert.Equal("/purchase/requisitions/new", routes["pr"].Route);
        Assert.Equal(MenuCodes.PurchaseRequisition, routes["pr"].MenuCode);

        Assert.Equal("/purchase/orders/new", routes["po"].Route);
        Assert.Equal(MenuCodes.PurchaseOrder, routes["po"].MenuCode);

        Assert.Equal("/inventory/goods-receipts/new", routes["gr"].Route);
        Assert.Equal(MenuCodes.InventoryGoodsReceipt, routes["gr"].MenuCode);

        Assert.Equal("/purchase/invoices/new", routes["pi"].Route);
        Assert.Equal(MenuCodes.PurchaseInvoice, routes["pi"].MenuCode);

        foreach (var link in PoProcurementWorkbenchQuickLinks.All)
        {
            var url = PoProcurementWorkbenchQuickLinks.BuildTargetUrl(link.Route);
            Assert.True(DocumentReturnNavigation.TryGetSafeInquiryReturn(url, out var returnUrl));
            Assert.Equal(PoProcurementWorkbench.WorkbenchRoute, returnUrl);
            Assert.DoesNotContain("sourceSupplier", url, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task IsAuthorizedAsync_requires_both_access_and_add_permissions(
        bool canAccess,
        bool canAdd,
        bool expected)
    {
        var rights = new Mock<IAccessRightService>(MockBehavior.Strict);
        rights.Setup(x => x.CanAsync(MenuCodes.PurchaseOrder, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(canAccess);
        rights.Setup(x => x.CanAsync(MenuCodes.PurchaseOrder, PermissionCodes.Add, It.IsAny<CancellationToken>()))
            .ReturnsAsync(canAdd);

        var allowed = await PoProcurementWorkbenchQuickLinks.IsAuthorizedAsync(
            rights.Object,
            MenuCodes.PurchaseOrder);

        Assert.Equal(expected, allowed);
    }
}
