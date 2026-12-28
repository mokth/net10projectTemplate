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
using Moq;

namespace ErpWeb.Tests.Procurement.Master;

[Trait(TestCategories.Name, TestCategories.Purchase)]
public sealed class PoCjServiceTests : IAsyncLifetime
{
    private static readonly DateTime FixedToday = new(2026, 6, 15);

    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public PoCjServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _factory = new TestDbContextFactory(options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    public async Task InitializeAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.SaTaxGroups.AddRange(
            new SaTaxGroup
            {
                CompanyCode = "DEMO",
                TaxGrCode = "SST10",
                TaxGrDesc = "Sales Tax 10%",
                Percentage = 10m
            },
            new SaTaxGroup
            {
                CompanyCode = "DEMO",
                TaxGrCode = "SST-EXEMPT",
                TaxGrDesc = "Sales Tax Exempt (Schedule C / CJ5)",
                Percentage = 0m
            });

        db.IvStockMasters.AddRange(
            new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "RM-RESIN",
                IDesc = "Polyethylene Resin",
                IClassCode = "RAW",
                StdUom = "KG",
                PurUom = "DRUM",
                PurStdPackSize = 200m,
                StockControl = true,
                CjItem = true,
                HsCode = "3901.10.0000",
                IsActive = true,
                RowVersion = Guid.NewGuid().ToByteArray()
            },
            new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "RM-PIGMENT",
                IDesc = "Titanium Dioxide",
                IClassCode = "RAW",
                StdUom = "KG",
                PurUom = "BAG",
                PurStdPackSize = 25m,
                StockControl = true,
                CjItem = true,
                HsCode = "3206.11.1000",
                IsActive = true,
                RowVersion = Guid.NewGuid().ToByteArray()
            },
            new IvStockMaster
            {
                CompanyCode = "OTHER",
                ICode = "RM-RESIN",
                IDesc = "Other Tenant Resin",
                IClassCode = "RAW",
                StdUom = "KG",
                PurUom = "KG",
                PurStdPackSize = 1m,
                StockControl = true,
                CjItem = true,
                IsActive = true,
                RowVersion = Guid.NewGuid().ToByteArray()
            });

        await db.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        _connection.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task SaveAsync_supports_long_MySST_and_slash_Customs_certificate_numbers()
    {
        var sut = CreateSut();
        var slashCertNo = "KE.JB(90)650/05/C1-2026-0000123456789"; // > 30 chars + slashes

        var res = await sut.SaveAsync(new PoCjSaveRequest
        {
            CjNo = slashCertNo,
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 1, 1),
            CjDtTo = new DateTime(2026, 12, 31),
            IsActive = true,
            Remark = "MySST Schedule C Item 1 approval",
            Lines =
            [
                new PoCjLineSaveRequest { ICode = "RM-RESIN", CjdOrderQty = 10_000m },
                new PoCjLineSaveRequest { ICode = "RM-PIGMENT", CjdOrderQty = 2_500m }
            ]
        }, isNew: true);

        Assert.True(res.Succeeded, res.ErrorMessage);
        Assert.Equal(slashCertNo, res.Value!.CjNo);
        Assert.Equal(12_500m, res.Value.CjOrderQty);
        Assert.Equal(12_500m, res.Value.CjBalQty);
        Assert.Equal(2, res.Value.Lines.Count);
        Assert.Equal("3901.10.0000", res.Value.Lines[0].HsCode);
        Assert.Equal("KG", res.Value.Lines[0].ApprovedUom);
    }

    [Fact]
    public async Task SaveAsync_rejects_duplicate_ICode_and_inverted_dates()
    {
        var sut = CreateSut();
        var res = await sut.SaveAsync(new PoCjSaveRequest
        {
            CjNo = "C1-DUP-001",
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 12, 31),
            CjDtTo = new DateTime(2026, 1, 1),
            Lines =
            [
                new PoCjLineSaveRequest { ICode = "RM-RESIN", CjdOrderQty = 500m },
                new PoCjLineSaveRequest { ICode = "RM-RESIN", CjdOrderQty = 300m }
            ]
        }, isNew: true);

        Assert.False(res.Succeeded);
        Assert.Equal(PoCjErrorKind.Validation, res.ErrorKind);
        Assert.True(res.ValidationErrors.ContainsKey("CjDtTo"));
        Assert.Contains(res.ValidationErrors.Keys, k => k.EndsWith(".ICode", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Edit_adjusts_balance_by_delta_and_blocks_reducing_below_live_PO_consumption()
    {
        var sut = CreateSut();
        var created = await sut.SaveAsync(new PoCjSaveRequest
        {
            CjNo = "C1-DELTA-01",
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 1, 1),
            CjDtTo = new DateTime(2026, 12, 31),
            Lines = [new PoCjLineSaveRequest { ICode = "RM-RESIN", CjdOrderQty = 1_000m }]
        }, isNew: true);
        Assert.True(created.Succeeded, created.ErrorMessage);

        // Simulate a live PO consuming 300 KG
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                PoNo = "PO-CJ-001",
                PoRelNo = 1,
                PoDate = FixedToday,
                Status = PoOrderStatuses.New,
                VendCode = "SUP01",
                RowVersion = Guid.NewGuid().ToByteArray(),
                Details =
                [
                    new PoOrderDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        PoNo = "PO-CJ-001",
                        PoRelNo = 1,
                        Line = 1,
                        ICode = "RM-RESIN",
                        PoPurQty = 1.5m,
                        PackSz = 200m,
                        PoQty = 300m,
                        StdUom = "KG",
                        PurchaseUom = "DRUM",
                        CjNo = "C1-DELTA-01",
                        CjRelNo = 1
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        // 1. Reducing ApprovedQty to 200 (< 300 consumed) MUST fail
        var tooLow = await sut.SaveAsync(new PoCjSaveRequest
        {
            CjNo = "C1-DELTA-01",
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 1, 1),
            CjDtTo = new DateTime(2026, 12, 31),
            RowVersion = created.Value!.RowVersion,
            Lines = [new PoCjLineSaveRequest { Line = 1, ICode = "RM-RESIN", CjdOrderQty = 200m }]
        }, isNew: false);
        Assert.False(tooLow.Succeeded);
        Assert.Contains("300.0000", tooLow.ErrorMessage);

        // 2. Increasing ApprovedQty to 1,200 sets Remaining Balance = 1,200 - 300 = 900 (not 1,200!)
        var increased = await sut.SaveAsync(new PoCjSaveRequest
        {
            CjNo = "C1-DELTA-01",
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 1, 1),
            CjDtTo = new DateTime(2026, 12, 31),
            RowVersion = created.Value.RowVersion,
            Lines = [new PoCjLineSaveRequest { Line = 1, ICode = "RM-RESIN", CjdOrderQty = 1_200m }]
        }, isNew: false);
        Assert.True(increased.Succeeded, increased.ErrorMessage);
        Assert.Equal(1_200m, increased.Value!.CjOrderQty);
        Assert.Equal(300m, increased.Value.CjConsumedQty);
        Assert.Equal(900m, increased.Value.CjBalQty);
        Assert.Equal(900m, increased.Value.Lines[0].CjdBalQty);
    }

    [Fact]
    public async Task DeleteAsync_blocks_when_referenced_by_PO_even_if_cancelled_and_allows_deactivate()
    {
        var sut = CreateSut();
        var cert = await sut.SaveAsync(new PoCjSaveRequest
        {
            CjNo = "C1-DEL-01",
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 1, 1),
            CjDtTo = new DateTime(2026, 12, 31),
            Lines = [new PoCjLineSaveRequest { ICode = "RM-RESIN", CjdOrderQty = 500m }]
        }, isNew: true);
        Assert.True(cert.Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                PoNo = "PO-HIST-01",
                PoRelNo = 1,
                Status = PoOrderStatuses.Cancelled,
                RowVersion = Guid.NewGuid().ToByteArray(),
                Details =
                [
                    new PoOrderDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        PoNo = "PO-HIST-01",
                        PoRelNo = 1,
                        Line = 1,
                        ICode = "RM-RESIN",
                        PoQty = 100m,
                        CjNo = "C1-DEL-01",
                        CjRelNo = 1
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        var canDel = await sut.CanDeleteAsync([("C1-DEL-01", 1)]);
        Assert.False(canDel.CanDelete);

        var delRes = await sut.DeleteAsync([new PoCjKeyToken { CjNo = "C1-DEL-01", RelNo = 1, RowVersion = cert.Value!.RowVersion }]);
        Assert.False(delRes.Succeeded);
        Assert.Equal(PoCjErrorKind.InUse, delRes.ErrorKind);

        var deact = await sut.SetActiveAsync([new PoCjKeyToken { CjNo = "C1-DEL-01", RelNo = 1, RowVersion = cert.Value.RowVersion }], isActive: false);
        Assert.True(deact.Succeeded, deact.ErrorMessage);
    }

    [Fact]
    public async Task GetEligibleForPoLineAsync_picks_FEFO_certificate_resolves_zero_tax_and_isolates_tenant()
    {
        var sutDemo = CreateSut(company: "DEMO", branch: "HQ");
        var sutOther = CreateSut(company: "OTHER", branch: "HQ");

        // Seed later-expiring cert first, then earlier-expiring cert
        await sutDemo.SaveAsync(new PoCjSaveRequest
        {
            CjNo = "C1-LATER",
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 1, 1),
            CjDtTo = new DateTime(2026, 12, 31),
            Lines = [new PoCjLineSaveRequest { ICode = "RM-RESIN", CjdOrderQty = 5_000m }]
        }, isNew: true);

        await sutDemo.SaveAsync(new PoCjSaveRequest
        {
            CjNo = "C1-SOONER",
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 1, 1),
            CjDtTo = new DateTime(2026, 8, 31),
            Lines = [new PoCjLineSaveRequest { ICode = "RM-RESIN", CjdOrderQty = 1_500m }]
        }, isNew: true);

        var elig = await sutDemo.GetEligibleForPoLineAsync("RM-RESIN", "SUP01", FixedToday);
        Assert.True(elig.Succeeded);
        Assert.True(elig.Value!.RequiresCj5);
        Assert.Equal("SST-EXEMPT", elig.Value.DefaultZeroTaxGroupCode);
        Assert.Equal("C1-SOONER", elig.Value.AutoSelectedCjNo);
        Assert.Equal(2, elig.Value.Certificates.Count);

        // Tenant OTHER cannot see DEMO certificates
        var otherElig = await sutOther.GetEligibleForPoLineAsync("RM-RESIN", "SUP01", FixedToday);
        Assert.True(otherElig.Succeeded);
        Assert.Empty(otherElig.Value!.Certificates);
    }

    private PoCjService CreateSut(string company = "DEMO", string branch = "HQ")
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext(
            company: company,
            branch: branch,
            location: "MAIN",
            userId: "buyer1");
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
}
