using System.Reflection;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.Extensions.Abstractions;
using ErpWeb.UI.Components.Pages;
using ErpWeb.UI.Sales.Transactions;
using ErpWeb.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Moq;

namespace ErpWeb.Tests.Extensions;

public sealed class ExtensionDoCustomizationGuardTests
{
    const string Do = ExtensionPageRoute.SalesDeliveryOrderMenu;
    const string Entry = ExtensionPageRoute.EntryScreenKind;
    const string List = ExtensionPageRoute.ListScreenKind;

    static CommercialRouteDecision Allowed(string kind = Entry) =>
        new(CommercialRouteStatus.Custom, Do, kind, "wincom.group-abc",
            kind == List ? "do-comp-a-list" : "do-comp-a-entry", 1, "COMPA", "MAIN", "7", "1.0.0");

    sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://erp.test/erpweb/", "https://erp.test/erpweb/sales/delivery-orders/new");
    }

    private static ServiceProvider Services(ISaDoService delivery, IAccessRightService access,
        ISaSoService so, ISaCustLookupService customers, ISaSalesRefService salesRef) =>
        new ServiceCollection().AddLogging()
            .AddSingleton(new AppNavigation(new TestNavigation())).AddSingleton<PageNavigationGuard>()
            .AddSingleton(Mock.Of<ICurrentUserService>()).AddSingleton(Mock.Of<ICurrentDateService>())
            .AddSingleton(Mock.Of<IJSRuntime>()).AddSingleton(delivery).AddSingleton(access)
            .AddSingleton(so).AddSingleton(customers).AddSingleton(salesRef).BuildServiceProvider();

    [Theory]
    [InlineData(typeof(SaDo), true, null)]
    [InlineData(typeof(SaDoList), false, null)]
    [InlineData(typeof(SaDo), true, "LIST")]
    [InlineData(typeof(SaDoList), false, "ENTRY")]
    public async Task Missing_or_wrong_screen_authority_constructs_no_data(Type component, bool entry, string? wrongKind)
    {
        var delivery = new Mock<ISaDoService>(MockBehavior.Strict);
        var permissions = new Mock<IAccessRightService>(MockBehavior.Strict);
        var so = new Mock<ISaSoService>(MockBehavior.Strict);
        var customers = new Mock<ISaCustLookupService>(MockBehavior.Strict);
        var salesRef = new Mock<ISaSalesRefService>(MockBehavior.Strict);
        var router = new Mock<ICommercialPageRouter>(MockBehavior.Strict);
        using var services = Services(delivery.Object, permissions.Object, so.Object, customers.Object, salesRef.Object);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        using var authority = wrongKind is null ? null : new CommercialPageAccess(router.Object, Allowed(wrongKind));
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            if (authority is null)
            {
                var args = entry ? new Dictionary<string, object?> { ["Mode"] = "new" } : new();
                var root = await renderer.RenderComponentAsync(component, ParameterView.FromDictionary(args));
                return root.ToHtmlString();
            }
            RenderFragment child = b =>
            {
                b.OpenComponent(0,component);
                if (entry) b.AddAttribute(1, "Mode", "new");
                b.CloseComponent();
            };
            var root2=await renderer.RenderComponentAsync<CascadingValue<CommercialPageAccess>>(ParameterView.FromDictionary(new Dictionary<string,object?>
                {["Value"]=authority,["IsFixed"]=true,["ChildContent"]=child}));
            return root2.ToHtmlString();
        });
        Assert.Contains("Access changed", html);
        delivery.VerifyNoOtherCalls(); permissions.VerifyNoOtherCalls(); so.VerifyNoOtherCalls();
        customers.VerifyNoOtherCalls(); salesRef.VerifyNoOtherCalls(); router.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Access_revoked_during_bootstrap_never_reads_DO_or_source_SO(bool entry)
    {
        var kind=entry?Entry:List;
        var decision=Allowed(kind);
        var delivery=new Mock<ISaDoService>(MockBehavior.Strict);
        var permissions=new Mock<IAccessRightService>(MockBehavior.Strict);
        var so=new Mock<ISaSoService>(MockBehavior.Strict);
        var customers=new Mock<ISaCustLookupService>(MockBehavior.Strict);
        var salesRef=new Mock<ISaSalesRefService>(MockBehavior.Strict);
        var router=new Mock<ICommercialPageRouter>();
        router.Setup(x=>x.ResolveAsync(Do,kind,It.IsAny<CancellationToken>())).ReturnsAsync(()=>decision);
        permissions.Setup(x=>x.CanAsync(Do,entry?PermissionCodes.Edit:PermissionCodes.Add,It.IsAny<CancellationToken>()))
            .ReturnsAsync(()=>{decision=decision with{Status=CommercialRouteStatus.Denied};return true;});
        using var authority=new CommercialPageAccess(router.Object,decision);
        using var services=Services(delivery.Object,permissions.Object,so.Object,customers.Object,salesRef.Object);
        await using var renderer=new HtmlRenderer(services,services.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>
        {
            RenderFragment child=b=>
            {
                b.OpenComponent(0,entry?typeof(SaDo):typeof(SaDoList));
                if(entry)b.AddAttribute(1,"Mode","new");
                b.CloseComponent();
            };
            var root=await renderer.RenderComponentAsync<CascadingValue<CommercialPageAccess>>(ParameterView.FromDictionary(new Dictionary<string,object?>
                {["Value"]=authority,["IsFixed"]=true,["ChildContent"]=child}));
            return root.ToHtmlString();
        });
        Assert.Contains("Access changed",html);
        Assert.True(authority.IsRevoked);
        delivery.VerifyNoOtherCalls();so.VerifyNoOtherCalls();customers.VerifyNoOtherCalls();salesRef.VerifyNoOtherCalls();
        permissions.Verify(x=>x.CanAsync(Do,entry?PermissionCodes.Edit:PermissionCodes.Add,It.IsAny<CancellationToken>()),Times.Once);
        permissions.VerifyNoOtherCalls();
    }

    static SaDoShipmentEditor Editor(Mock<ISaDoService> service, CommercialPageAccess? access)
    {
        var editor = new SaDoShipmentEditor { DoNo="DO-1", SoLineNo=1, RowVersion=[1,2], CommercialAccess=access };
        typeof(SaDoShipmentEditor).GetProperty("DoService",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(editor,service.Object);
        return editor;
    }

    static Task RunEditor(SaDoShipmentEditor editor,string method) =>
        (Task)typeof(SaDoShipmentEditor).GetMethod(method,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(editor,null)!;

    [Theory]
    [InlineData(null)]
    [InlineData("SA_INVOICE")]
    public async Task Shipment_without_exact_DO_authority_cannot_read_or_write(string? wrongMenu)
    {
        var service=new Mock<ISaDoService>(MockBehavior.Strict);
        var router=new Mock<ICommercialPageRouter>(MockBehavior.Strict);
        using var authority=wrongMenu is null?null:new CommercialPageAccess(router.Object,Allowed() with {MenuCode=wrongMenu});
        var editor=Editor(service,authority);
        await RunEditor(editor,"OnParametersSetAsync");
        await RunEditor(editor,"OnApplyAsync");
        service.VerifyNoOtherCalls();router.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Shipment_revocation_after_snapshot_denies_lot_replacement()
    {
        var service=new Mock<ISaDoService>(MockBehavior.Strict);
        service.Setup(x=>x.GetShipmentEditAsync("DO-1",1,It.IsAny<CancellationToken>())).ReturnsAsync(SaDoOperationResult.Fail("No lots"));
        var decision=Allowed();
        var router=new Mock<ICommercialPageRouter>();
        router.Setup(x=>x.ResolveAsync(Do,Entry,It.IsAny<CancellationToken>())).ReturnsAsync(()=>decision);
        using var authority=new CommercialPageAccess(router.Object,decision);
        var editor=Editor(service,authority);
        await RunEditor(editor,"OnParametersSetAsync");
        decision=decision with {Status=CommercialRouteStatus.Denied};
        await RunEditor(editor,"OnApplyAsync");
        service.Verify(x=>x.GetShipmentEditAsync("DO-1",1,It.IsAny<CancellationToken>()),Times.Once);
        service.VerifyNoOtherCalls();Assert.True(authority.IsRevoked);
    }

    [Fact]
    public async Task Authorized_shipment_preserves_exact_owner_lot_quantity_and_rowversion()
    {
        var service=new Mock<ISaDoService>(MockBehavior.Strict);
        var doc=new SaDoDocument { DoNo="DO-1", RowVersion=[1,2],
            Lines=[new(){Line=1,StdQty=2m}],
            Shipment=[new(){Line=1,FromBalLocId=41,FrStdQty=2m,CurrentAvailableQty=10m}] };
        service.Setup(x=>x.GetShipmentEditAsync("DO-1",1,It.IsAny<CancellationToken>())).ReturnsAsync(SaDoOperationResult.OkDocument(doc));
        service.Setup(x=>x.ReplaceShipmentLineAsync("DO-1",1,
            It.Is<IReadOnlyList<SaDoShipmentLotRequest>>(l=>l.Count==1 && l[0].FromBalLocId==41 && l[0].IssueQty==2m),
            It.Is<byte[]?>(v=>v!=null && v.SequenceEqual(new byte[]{1,2})),It.IsAny<CancellationToken>()))
            .ReturnsAsync(SaDoOperationResult.OkDocument(doc));
        var decision=Allowed();
        var router=new Mock<ICommercialPageRouter>();
        router.Setup(x=>x.ResolveAsync(Do,Entry,It.IsAny<CancellationToken>())).ReturnsAsync(decision);
        using var authority=new CommercialPageAccess(router.Object,decision);
        var editor=Editor(service,authority);
        await RunEditor(editor,"OnParametersSetAsync");
        await RunEditor(editor,"OnApplyAsync");
        service.VerifyAll();service.VerifyNoOtherCalls();
    }
}
