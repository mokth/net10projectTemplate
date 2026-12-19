using System.Reflection;
using ErpWeb.Core.EInvoice;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Lookups;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.UI.Components.Pages;
using ErpWeb.UI.Sales.Lookups;
using ErpWeb.UI.Sales.Transactions;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Moq;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionGate4BInvoiceGuardTests
{
    private const string Si = ExtensionPageRoute.SalesInvoiceMenu;
    private const string Entry = ExtensionPageRoute.EntryScreenKind;
    private static CommercialRouteDecision Allowed => new(CommercialRouteStatus.Custom, Si, Entry,
        "wincom.group-abc", "si-comp-a-entry", 1, "COMPA", "MAIN", "7", "1.0.0");

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://erp.test/erpweb/", "https://erp.test/erpweb/sales/invoices/new");
    }

    [Theory]
    [InlineData(typeof(SaInvoice), true)]
    [InlineData(typeof(SaInvoiceList), false)]
    [InlineData(typeof(ErpWeb.UI.Purchase.Transactions.PoInvoice), true)]
    [InlineData(typeof(ErpWeb.UI.Purchase.Transactions.PoInvoiceList), false)]
    public async Task Invoice_page_without_host_authority_renders_denial_and_calls_no_services(Type component, bool entry)
    {
        var si = new Mock<ISaInvoiceService>(MockBehavior.Strict);
        var pi = new Mock<IPoInvoiceService>(MockBehavior.Strict);
        var einv = new Mock<ISaEInvoiceService>(MockBehavior.Strict);
        var access = new Mock<IAccessRightService>(MockBehavior.Strict);
        var so = new Mock<ISaSoService>(MockBehavior.Strict);
        var delivery = new Mock<ISaDoService>(MockBehavior.Strict);
        var customers = new Mock<ISaCustLookupService>(MockBehavior.Strict);
        var salesRef = new Mock<ISaSalesRefService>(MockBehavior.Strict);
        var inventory = new Mock<IIvInventoryLookupService>(MockBehavior.Strict);
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton(new AppNavigation(new TestNavigation())).AddSingleton<PageNavigationGuard>()
            .AddSingleton(Mock.Of<ICurrentUserService>()).AddSingleton(Mock.Of<ICurrentDateService>())
            .AddSingleton(Mock.Of<IJSRuntime>()).AddSingleton(si.Object).AddSingleton(pi.Object)
            .AddSingleton(einv.Object).AddSingleton(access.Object).AddSingleton(so.Object)
            .AddSingleton(delivery.Object).AddSingleton(customers.Object).AddSingleton(salesRef.Object)
            .AddSingleton(inventory.Object).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = entry ? new Dictionary<string, object?> { ["Mode"] = "new" } : new();
            var result = await renderer.RenderComponentAsync(component, ParameterView.FromDictionary(parameters));
            return result.ToHtmlString();
        });
        Assert.Contains("Access changed", html);
        si.VerifyNoOtherCalls(); pi.VerifyNoOtherCalls(); einv.VerifyNoOtherCalls(); access.VerifyNoOtherCalls();
        so.VerifyNoOtherCalls(); delivery.VerifyNoOtherCalls(); customers.VerifyNoOtherCalls();
        salesRef.VerifyNoOtherCalls(); inventory.VerifyNoOtherCalls();
    }

    private static SpShipmentEditor ShipmentEditor(Mock<ISaInvoiceService> service, CommercialPageAccess? access)
    {
        var editor = new SpShipmentEditor { InvNo = "INV-1", SoLineNo = 1, RowVersion = [1, 2], CommercialAccess = access };
        typeof(SpShipmentEditor).GetProperty("Invoices", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(editor, service.Object);
        return editor;
    }

    private static Task RunEditorAsync(SpShipmentEditor editor, string method) =>
        (Task)typeof(SpShipmentEditor).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null)!;

    [Fact]
    public async Task Shipment_editor_without_host_authority_never_reads_or_writes()
    {
        var service = new Mock<ISaInvoiceService>(MockBehavior.Strict);
        var editor = ShipmentEditor(service, null);
        await RunEditorAsync(editor, "OnParametersSetAsync");
        await RunEditorAsync(editor, "OnApplyAsync");
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Shipment_editor_revocation_after_read_blocks_lot_replacement()
    {
        var service = new Mock<ISaInvoiceService>(MockBehavior.Strict);
        service.Setup(s => s.GetShipmentEditAsync("INV-1", 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaInvoiceOperationResult.Fail("No lots"));
        var decision = Allowed;
        var router = new Mock<ICommercialPageRouter>();
        router.Setup(r => r.ResolveAsync(Si, Entry, It.IsAny<CancellationToken>())).ReturnsAsync(() => decision);
        using var access = new CommercialPageAccess(router.Object, decision);
        var editor = ShipmentEditor(service, access);
        await RunEditorAsync(editor, "OnParametersSetAsync");
        decision = decision with { Status = CommercialRouteStatus.Denied };
        await RunEditorAsync(editor, "OnApplyAsync");
        service.Verify(s => s.GetShipmentEditAsync("INV-1", 1, It.IsAny<CancellationToken>()), Times.Once);
        service.VerifyNoOtherCalls(); Assert.True(access.IsRevoked);
    }

    [Fact]
    public async Task Shipment_editor_rejects_other_document_authority()
    {
        var service = new Mock<ISaInvoiceService>(MockBehavior.Strict);
        var router = new Mock<ICommercialPageRouter>(MockBehavior.Strict);
        using var access = new CommercialPageAccess(router.Object, Allowed with { MenuCode = ExtensionPageRoute.PurchaseInvoiceMenu });
        var editor = ShipmentEditor(service, access);
        await RunEditorAsync(editor, "OnParametersSetAsync");
        await RunEditorAsync(editor, "OnApplyAsync");
        router.VerifyNoOtherCalls(); service.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(Si, false)]
    [InlineData(ExtensionPageRoute.SalesDeliveryOrderMenu, false)]
    [InlineData(ExtensionPageRoute.SalesOrderMenu, true)]
    public async Task Customer_picker_checks_invoice_result_before_display_without_changing_order_flow(string menu, bool expectedSuccess)
    {
        var decision = Allowed with { MenuCode = menu };
        var router = new Mock<ICommercialPageRouter>();
        router.Setup(r => r.ResolveAsync(menu, Entry, It.IsAny<CancellationToken>())).ReturnsAsync(() => decision);
        using var access = new CommercialPageAccess(router.Object, decision);
        var lookup = new Mock<ISaCustLookupService>(MockBehavior.Strict);
        lookup.Setup(x => x.ResolveCustomerAsync("C1", It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            decision = decision with { Status = CommercialRouteStatus.Denied };
            return LargeLookupResolveResult<SaCustomerLookupRow>.Ok(new SaCustomerLookupRow { CustCode = "C1" });
        });
        var picker = new SaCustomerPicker { CommercialAccess = access };
        typeof(SaCustomerPicker).GetProperty("Lookups", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(picker, lookup.Object);
        var task = (Task<LargeLookupResolveResult<SaCustomerLookupRow>>)typeof(SaCustomerPicker)
            .GetMethod("ResolveCustomerAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(picker, ["C1", CancellationToken.None])!;
        var result = await task;
        Assert.Equal(expectedSuccess, result.Succeeded);
        Assert.Equal(expectedSuccess, result.Item is not null);
        lookup.Verify(x => x.ResolveCustomerAsync("C1", It.IsAny<CancellationToken>()), Times.Once);
    }
}
