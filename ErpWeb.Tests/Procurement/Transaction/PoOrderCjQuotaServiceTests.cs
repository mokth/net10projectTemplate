using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Repositories.Purchase;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace ErpWeb.Tests.Procurement.Transaction;

[Trait(TestCategories.Name, TestCategories.Purchase)]
[Trait(TestCategories.Name, TestCategories.PurchaseOrder)]
public sealed class PoOrderCjQuotaServiceTests : IAsyncLifetime
{
    private static readonly DateTime FixedToday = new(2026, 9, 12);

    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly string _attachRoot;

    public PoOrderCjQuotaServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _factory = new TestDbContextFactory(options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
        _attachRoot = Path.Combine(Path.GetTempPath(), "poorder-cj-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_attachRoot);
    }

    public async Task InitializeAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();

        db.IvWarehouses.Add(new IvWarehouse
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            WarehouseCode = "MAIN",
            IsActive = true
        });
        db.MsUoms.AddRange(
            new MsUom { CompanyCode = "DEMO", UomCode = "KG", IsActive = true },
            new MsUom { CompanyCode = "DEMO", UomCode = "DRUM", IsActive = true });
        db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "MYR", CurrDesc = "Ringgit", IsActive = true });
        db.SaTaxGroups.AddRange(
            new SaTaxGroup { CompanyCode = "DEMO", TaxGrCode = "SST10", TaxGrDesc = "SST 10%", Percentage = 10m },
            new SaTaxGroup { CompanyCode = "DEMO", TaxGrCode = "EXEMPT", TaxGrDesc = "SST Exempt 0%", Percentage = 0m });

        db.PoSuppliers.AddRange(
            new PoSupplier
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                SuppCode = "SUP-MFG",
                SuppName = "Local SST Manufacturer Sdn Bhd",
                Currency = "MYR",
                IsActive = true,
                RowVersion = Guid.NewGuid().ToByteArray()
            },
            new PoSupplier
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                SuppCode = "SUP-TRADER",
                SuppName = "Small Non-SST Trader",
                Currency = "MYR",
                IsActive = true,
                RowVersion = Guid.NewGuid().ToByteArray()
            });

        // 1 DRUM = 200 KG, CjItem = true on Item Master
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "RESIN-200",
            IDesc = "Epoxy Resin (200KG Drum)",
            IClassCode = "RAW",
            StdUom = "KG",
            PurUom = "DRUM",
            PurStdPackSize = 200m,
            PurchasePrice = 1_600m,
            PurchaseTaxGroup = "SST10",
            StockControl = true,
            CjItem = true,
            HsCode = "3907.30.0000",
            DefWarehouse = "MAIN",
            IsActive = true,
            RowVersion = Guid.NewGuid().ToByteArray()
        });

        // Supplier-level exemption override: SUP-TRADER does NOT require CJ5
        db.PoVendorByItems.Add(new PoVendorByItem
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Vendor = "SUP-TRADER",
            ICode = "RESIN-200",
            PurUom = "DRUM",
            PackSize = 200m,
            UnitPrice = 1_650m,
            CjItem = false,
            Status = "A",
            RowVersion = Guid.NewGuid().ToByteArray()
        });

        await db.SaveChangesAsync();

        var cjSvc = CreateCjService();
        await cjSvc.SaveAsync(new PoCjSaveRequest
        {
            CjNo = "C1-2026-A",
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 1, 1),
            CjDtTo = new DateTime(2026, 12, 31),
            Lines = [new PoCjLineSaveRequest { ICode = "RESIN-200", CjdOrderQty = 1_000m }]
        }, isNew: true);

        await cjSvc.SaveAsync(new PoCjSaveRequest
        {
            CjNo = "C1-2026-B",
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 1, 1),
            CjDtTo = new DateTime(2026, 12, 31),
            Lines = [new PoCjLineSaveRequest { ICode = "RESIN-200", CjdOrderQty = 1_000m }]
        }, isNew: true);
    }

    public Task DisposeAsync()
    {
        _connection.Dispose();
        if (Directory.Exists(_attachRoot))
        {
            try { Directory.Delete(_attachRoot, true); } catch { }
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task Mandatory_CjItem_enforced_for_normal_vendor_and_exempted_for_vendor_override_false()
    {
        var sut = CreateOrderService();

        // SUP-MFG inherits IvStockMaster.CjItem == true -> missing CjNo fails validation
        var missingCj = await sut.SaveNewAsync(BuildPoRequest("SUP-MFG", drums: 2m, cjNo: null, taxGroup: "SST10"));
        Assert.False(missingCj.Succeeded);
        Assert.Contains("CJ5", missingCj.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // SUP-TRADER has PoVendorByItem.CjItem == false -> allowed without CjNo
        var traderOk = await sut.SaveNewAsync(BuildPoRequest("SUP-TRADER", drums: 1m, cjNo: null, taxGroup: "SST10"));
        Assert.True(traderOk.Succeeded, traderOk.ErrorMessage);
    }

    [Fact]
    public async Task Rejects_nonzero_sales_tax_on_CJ5_line_and_blocks_expired_or_over_quota()
    {
        var sut = CreateOrderService();

        // 1. 10% tax group with CjNo MUST fail
        var withTax = await sut.SaveNewAsync(BuildPoRequest("SUP-MFG", drums: 1m, cjNo: "C1-2026-A", taxGroup: "SST10"));
        Assert.False(withTax.Succeeded);
        Assert.Contains("0% tax group", withTax.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 2. Out-of-window PO Date (2027) MUST fail
        var expiredDate = await sut.SaveNewAsync(BuildPoRequest(
            "SUP-MFG", drums: 1m, cjNo: "C1-2026-A", taxGroup: "EXEMPT", poDate: new DateTime(2027, 2, 1)));
        Assert.False(expiredDate.Succeeded);
        Assert.Contains("validity window", expiredDate.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 3. Over-quota: 6 DRUM = 1,200 KG > 1,000 KG approved MUST fail atomically
        var overQuota = await sut.SaveNewAsync(BuildPoRequest("SUP-MFG", drums: 6m, cjNo: "C1-2026-A", taxGroup: "EXEMPT"));
        Assert.False(overQuota.Succeeded);
        Assert.Contains("Insufficient CJ5 quota", overQuota.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(1_000m, await GetRemainingAsync("C1-2026-A"));
    }

    [Fact]
    public async Task Full_PO_lifecycle_deducts_StdQty_handles_cert_swap_revise_force_close_reopen_and_delete()
    {
        var numbering = new FakePoOrderDocumentNumberingService();
        var sut = CreateOrderService(numbering);

        // 1. SaveNew: 2 DRUM = 400 KG on C1-2026-A -> Remaining = 600 KG
        var created = await sut.SaveNewAsync(BuildPoRequest("SUP-MFG", drums: 2m, cjNo: "C1-2026-A", taxGroup: "EXEMPT"));
        Assert.True(created.Succeeded, created.ErrorMessage);
        Assert.Equal(600m, await GetRemainingAsync("C1-2026-A"));

        // 2. Update: 2.5 DRUM = 500 KG AND swap from C1-2026-A to C1-2026-B
        // -> C1-2026-A restored to 1,000 KG; C1-2026-B deducted to 500 KG
        var swapped = await sut.UpdateAsync(created.PoNo!, new PoOrderSaveRequest
        {
            PoDate = FixedToday,
            VendCode = "SUP-MFG",
            VendName = "Local SST Manufacturer Sdn Bhd",
            CurCode = "MYR",
            RowVersion = created.Document!.RowVersion,
            Lines =
            [
                new PoOrderLineDto
                {
                    Line = 1,
                    ICode = "RESIN-200",
                    PoPurQty = 2.5m,
                    PackSz = 200m,
                    PurchaseUom = "DRUM",
                    StdUom = "KG",
                    PoUnitPrice = 1_600m,
                    CurCode = "MYR",
                    TaxGroup = "EXEMPT",
                    CjNo = "C1-2026-B",
                    CjRelNo = 1,
                    ToWarehouse = "MAIN"
                }
            ]
        });
        Assert.True(swapped.Succeeded, swapped.ErrorMessage);
        Assert.Equal(1_000m, await GetRemainingAsync("C1-2026-A"));
        Assert.Equal(500m, await GetRemainingAsync("C1-2026-B"));

        // 3. Revise (Rel 1 -> Rel 2, 2.5 DRUM -> 3 DRUM = 600 KG):
        // Rel 1 is cancelled so ZERO double-deduction occurs -> C1-2026-B Remaining = 400 KG!
        var revised = await sut.ReviseAsync(created.PoNo!, new PoOrderSaveRequest
        {
            PoDate = FixedToday,
            VendCode = "SUP-MFG",
            VendName = "Local SST Manufacturer Sdn Bhd",
            CurCode = "MYR",
            RevisionReason = "Increase order by 0.5 drum",
            RowVersion = swapped.Document!.RowVersion,
            Lines =
            [
                new PoOrderLineDto
                {
                    Line = 1,
                    ICode = "RESIN-200",
                    PoPurQty = 3m,
                    PackSz = 200m,
                    PurchaseUom = "DRUM",
                    StdUom = "KG",
                    PoUnitPrice = 1_600m,
                    CurCode = "MYR",
                    TaxGroup = "EXEMPT",
                    CjNo = "C1-2026-B",
                    CjRelNo = 1,
                    ToWarehouse = "MAIN"
                }
            ]
        });
        Assert.True(revised.Succeeded, revised.ErrorMessage);
        Assert.Equal((short)2, revised.Document!.PoRelNo);
        Assert.Equal(400m, await GetRemainingAsync("C1-2026-B"));

        // 4. Simulate partial GRN receipt of 1.5 DRUM (300 KG), leaving 1.5 DRUM (300 KG) open balance
        byte[] postReceiptRowVersion;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var hdr = await db.PoOrders.Include(x => x.Details)
                .SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.PoNo == created.PoNo && x.PoRelNo == 2);
            hdr.Status = PoOrderStatuses.Received;
            hdr.Details.Single().RecvQty = 1.5m;
            hdr.Details.Single().BalanceQty = 1.5m;
            hdr.RowVersion = Guid.NewGuid().ToByteArray();
            postReceiptRowVersion = hdr.RowVersion;
            await db.SaveChangesAsync();
        }

        // Cannot swap CJ5 certificate once goods receipt exists on the line
        var illegalSwap = await sut.UpdateAsync(created.PoNo!, new PoOrderSaveRequest
        {
            PoDate = FixedToday,
            VendCode = "SUP-MFG",
            CurCode = "MYR",
            RowVersion = postReceiptRowVersion,
            Lines =
            [
                new PoOrderLineDto
                {
                    Line = 1,
                    ICode = "RESIN-200",
                    PoPurQty = 3m,
                    PackSz = 200m,
                    PurchaseUom = "DRUM",
                    StdUom = "KG",
                    PoUnitPrice = 1_600m,
                    CurCode = "MYR",
                    TaxGroup = "EXEMPT",
                    CjNo = "C1-2026-A",
                    CjRelNo = 1,
                    ToWarehouse = "MAIN"
                }
            ]
        });
        Assert.False(illegalSwap.Succeeded);
        Assert.Contains("Received line CJ5 certificate cannot be changed", illegalSwap.ErrorMessage);

        // 5. Force-Close PO #1 -> releases unreceived 300 KG! Consumed drops 600 -> 300 KG, Remaining rises 400 -> 700 KG!
        var closed = await sut.ForceCloseAsync(new PoOrderKeyedRequest
        {
            PoNo = created.PoNo!,
            PoRelNo = 2,
            RowVersion = postReceiptRowVersion,
            CloseReason = "Supplier short-shipped final balance"
        });
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        Assert.Equal(700m, await GetRemainingAsync("C1-2026-B"));

        // 6. Second PO consumes 600 KG (3 DRUM) of that released quota -> Remaining = 100 KG
        var po2 = await sut.SaveNewAsync(BuildPoRequest("SUP-MFG", drums: 3m, cjNo: "C1-2026-B", taxGroup: "EXEMPT"));
        Assert.True(po2.Succeeded, po2.ErrorMessage);
        Assert.Equal(100m, await GetRemainingAsync("C1-2026-B"));

        // 7. Reopen PO #1 (needs 300 KG, only 100 KG left) -> MUST be blocked atomically!
        var reopenBlocked = await sut.ReopenAsync(new PoOrderKeyedRequest
        {
            PoNo = created.PoNo!,
            PoRelNo = 2,
            RowVersion = closed.Document!.RowVersion
        });
        Assert.False(reopenBlocked.Succeeded);
        Assert.Contains("Insufficient CJ5 quota", reopenBlocked.ErrorMessage);
        Assert.Equal(100m, await GetRemainingAsync("C1-2026-B"));

        // 8. Delete PO #2 -> restores 600 KG -> Remaining = 700 KG; now Reopen PO #1 succeeds -> Remaining = 400 KG!
        var delPo2 = await sut.DeleteAsync(new PoOrderKeyedRequest
        {
            PoNo = po2.PoNo!,
            PoRelNo = 1,
            RowVersion = po2.Document!.RowVersion
        });
        Assert.True(delPo2.Succeeded, delPo2.ErrorMessage);
        Assert.Equal(700m, await GetRemainingAsync("C1-2026-B"));

        var latestPo1 = await sut.GetAsync(created.PoNo!, 2);
        var reopenOk = await sut.ReopenAsync(new PoOrderKeyedRequest
        {
            PoNo = created.PoNo!,
            PoRelNo = 2,
            RowVersion = latestPo1.Document!.RowVersion
        });
        Assert.True(reopenOk.Succeeded, reopenOk.ErrorMessage);
        Assert.Equal(400m, await GetRemainingAsync("C1-2026-B"));
    }

    private async Task<decimal> GetRemainingAsync(string cjNo)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var dtl = await db.PoCjDetails.AsNoTracking()
            .SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.CjNo == cjNo && x.RelNo == 1);
        var hdr = await db.PoCjs.AsNoTracking()
            .SingleAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.CjNo == cjNo && x.RelNo == 1);
        Assert.Equal(dtl.CjdBalQty, hdr.CjBalQty);
        return dtl.CjdBalQty;
    }

    private static PoOrderSaveRequest BuildPoRequest(
        string vendCode,
        decimal drums,
        string? cjNo,
        string? taxGroup,
        DateTime? poDate = null) =>
        new()
        {
            PoDate = poDate ?? FixedToday,
            VendCode = vendCode,
            VendName = vendCode,
            CurCode = "MYR",
            Lines =
            [
                new PoOrderLineDto
                {
                    ICode = "RESIN-200",
                    PoPurQty = drums,
                    PackSz = 200m,
                    PurchaseUom = "DRUM",
                    StdUom = "KG",
                    PoUnitPrice = 1_600m,
                    CurCode = "MYR",
                    TaxGroup = taxGroup,
                    CjNo = cjNo,
                    CjRelNo = string.IsNullOrWhiteSpace(cjNo) ? null : 1,
                    ToWarehouse = "MAIN"
                }
            ]
        };

    private PoCjService CreateCjService()
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext("DEMO", "HQ", "MAIN", "buyer1");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return new PoCjService(
            _factory,
            tenant,
            access.Object,
            new FixedCurrentDateService(FixedToday),
            new PoOrderRepository(),
            NullLogger<PoCjService>.Instance);
    }

    private PoOrderService CreateOrderService(FakePoOrderDocumentNumberingService? numbering = null)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext("DEMO", "HQ", "MAIN", "buyer1");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var attachments = new PoOrderAttachmentService(
            _factory,
            tenant,
            access.Object,
            new FixedCurrentDateService(FixedToday),
            Options.Create(new AttachmentStorageOptions { RootPath = _attachRoot }),
            Options.Create(new PoOrderOptions()),
            NullLogger<PoOrderAttachmentService>.Instance,
            TestDisabledProcurementApprovalGuard.Instance);

        return new PoOrderService(
            ErpWeb.Extensions.Abstractions.KnownEmptyExtensionValidationDispatcher.Instance,
            _factory,
            tenant,
            access.Object,
            numbering ?? new FakePoOrderDocumentNumberingService(),
            new FixedCurrentDateService(FixedToday),
            new PoOrderRepository(),
            Options.Create(new PoOrderOptions()),
            attachments,
            NullLogger<PoOrderService>.Instance,
            TestDisabledProcurementApprovalGuard.Instance);
    }
}
