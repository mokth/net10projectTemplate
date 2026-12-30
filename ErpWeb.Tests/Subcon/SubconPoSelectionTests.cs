using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Subcon;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Purchase;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Subcon;

[Trait(TestCategories.Name, TestCategories.Subcon)]
public sealed class SubconPoSelectionTests : IAsyncLifetime
{
    private readonly SubconTestHarness _h = new();
    public async Task InitializeAsync()
    {
        await _h.SeedMastersAsync();
        await using var db = await _h.Factory.CreateDbContextAsync();
        AddPo(db, "PO-S", 1, PoOrderPurpose.Subcontracting);
        AddPo(db, "PO-S", 2, PoOrderPurpose.Subcontracting);
        AddPo(db, "PO-N", 1, null);
        AddPo(db, "PO-C", 1, PoOrderPurpose.Subcontracting, status: PoOrderStatuses.Cancelled);
        AddPo(db, "PO-FOREIGN", 1, PoOrderPurpose.Subcontracting, branch: "OTHER");
        AddPo(db, "PO-WRONG", 1, PoOrderPurpose.Subcontracting, supplier: "SUP02");
        await db.SaveChangesAsync();
    }

    private static void AddPo(AppDbContext db, string no, short revision, string? type,
        string branch = "HQ", string supplier = "SUP01", string status = PoOrderStatuses.New)
    {
        db.PoOrders.Add(new PoOrder
        {
            CompanyCode = "DEMO", BranchCode = branch, PoNo = no, PoRelNo = revision,
            PoDate = new DateTime(2026, 12, 20), PoType = type, VendCode = supplier, Status = status,
            Details = [new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = branch, PoNo = no, PoRelNo = revision,
                Line = 1, ICode = "COAT", IDesc = "Coating", PoQty = 10m, PoPurQty = 10m, BalanceQty = 10m,
                PackSz = 1m, PurchaseUom = "PCS"
            }]
        });
    }

    private static SubconDispatchSaveCommand Request(string no, short? revision, short? line)
    {
        var source = SubconTestHarness.GoodDispatch();
        return new SubconDispatchSaveCommand
        {
            TrxDate = source.TrxDate, SupplierCode = source.SupplierCode, Mode = source.Mode,
            Lines = source.Lines, PoNo = no, PoRelNo = revision, PoLineNo = line
        };
    }

    [Fact]
    public async Task Picker_only_returns_latest_eligible_subcon_PO_line_and_link_is_saved_exactly()
    {
        var svc = _h.CreateService();
        var found = await svc.SearchPoLinesAsync(null);
        Assert.True(found.Succeeded, found.ErrorMessage);
        var row = Assert.Single(found.PoLines!.Rows);
        Assert.Equal("PO-S", row.PoNo);
        Assert.Equal((short)2, row.PoRelNo);
        Assert.Equal("SUP01", row.SupplierCode);
        var saved = await svc.SaveDispatchDraftAsync(Request(row.PoNo, row.PoRelNo, row.PoLineNo));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.Equal("PO-S", saved.Dispatch!.PoNo);
        Assert.Equal((short)2, saved.Dispatch.PoRelNo);
        Assert.Equal((short)1, saved.Dispatch.PoLineNo);
        await using var db = await _h.Factory.CreateDbContextAsync();
        Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-S" && x.PoRelNo == 2)).RecvQty);
    }

    [Theory]
    [InlineData("PO-N", 1, 1)]
    [InlineData("PO-S", 1, 1)]
    [InlineData("PO-S", 2, 2)]
    [InlineData("PO-S", null, null)]
    [InlineData("PO-C", 1, 1)]
    [InlineData("PO-WRONG", 1, 1)]
    [InlineData("PO-FOREIGN", 1, 1)]
    public async Task Invalid_or_cross_scope_POs_cannot_be_linked(string no, int? revision, int? line)
    {
        var result = await _h.CreateService().SaveDispatchDraftAsync(Request(no, (short?)revision, (short?)line));
        Assert.False(result.Succeeded);
        await using var db = await _h.Factory.CreateDbContextAsync();
        Assert.Empty(await db.SubconDispatches.ToListAsync());
    }

    [Fact]
    public async Task Approval_and_menu_permission_are_enforced()
    {
        var denied = new Mock<IProcurementApprovalGuard>();
        denied.Setup(x => x.IsPoVisibleForGrAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<short>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        denied.Setup(x => x.LockPublishedPolicyAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);
        denied.Setup(x => x.LockInstancesAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<IEnumerable<(string, short)>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        denied.Setup(x => x.AssertPoReceivableAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<short>(), It.IsAny<CancellationToken>())).ReturnsAsync("Approval required.");
        var svc = _h.CreateService(denied.Object);
        Assert.Empty((await svc.SearchPoLinesAsync(null)).PoLines!.Rows);
        Assert.Equal("Approval required.", (await svc.SaveDispatchDraftAsync(Request("PO-S", 2, 1))).ErrorMessage);
        _h.Deny((MenuCodes.SubconSendOut, PermissionCodes.Access), (MenuCodes.SubconWorkbench, PermissionCodes.Access));
        Assert.False((await svc.SearchPoLinesAsync(null)).Succeeded);
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();
}
