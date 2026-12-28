using ClosedXML.Excel;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Repositories.Purchase;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Procurement.Inquiry;

[Trait(TestCategories.Name, TestCategories.Purchase)]
public sealed class PoCjReportServiceTests : IAsyncLifetime
{
    private static readonly DateTime FixedToday = new(2026, 3, 25);

    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public PoCjReportServiceTests()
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

        db.Companies.Add(new Company
        {
            CompanyCode = "DEMO",
            CompanyName = "Demo Mfg",
            LegalName = "WINCOM PRECISION INDUSTRIES SDN BHD",
            RegistrationNo = "202001012345",
            EInvSstNo = "W10-1808-31000999",
            Address1 = "Lot 12, Kawasan Perindustrian Tebrau",
            PostCode = "81100",
            City = "Johor Bahru",
            State = "Johor",
            Country = "Malaysia"
        });

        db.PoSuppliers.Add(new PoSupplier
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            SuppCode = "SUP-CHEM",
            SuppName = "MALAYA POLYMER SDN BHD",
            GstregNo = "J10-1808-21000555",
            Currency = "MYR",
            IsActive = true,
            RowVersion = Guid.NewGuid().ToByteArray()
        });

        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "RM-ABS",
            IDesc = "ABS Pellets Natural",
            IClassCode = "RAW",
            StdUom = "KG",
            PurUom = "KG",
            PurStdPackSize = 1m,
            PurchasePrice = 8.50m,
            StockControl = true,
            CjItem = true,
            HsCode = "3903.30.9000",
            IsActive = true,
            RowVersion = Guid.NewGuid().ToByteArray()
        });

        db.IvWarehouses.Add(new IvWarehouse
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            WarehouseCode = "MAIN",
            IsActive = true
        });

        // Current balance as of end of Q1 = 450 KG (0 opening + 1000 GRN - 500 Mfg IP - 50 Scrap)
        var bal = new IvBalLoc
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            ICode = "RM-ABS",
            WhCode = "MAIN",
            LocCode = "A1",
            LotNo = "LOT1",
            StdQty = 450m,
            StdUom = "KG",
            IStatus = IvItemStatuses.Active
        };
        db.IvBalLocs.Add(bal);
        await db.SaveChangesAsync();

        var cjSvc = CreateCjService();
        await cjSvc.SaveAsync(new PoCjSaveRequest
        {
            CjNo = "C1-W10-2601-00088",
            RelNo = 1,
            ScheduleCode = PoCjScheduleCodes.C1,
            CjDtFrom = new DateTime(2026, 1, 1),
            CjDtTo = new DateTime(2026, 12, 31),
            Lines = [new PoCjLineSaveRequest { ICode = "RM-ABS", CjdOrderQty = 5_000m }]
        }, isNew: true);

        // PO ordering 1,000 KG
        db.PoOrders.Add(new PoOrder
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            PoNo = "PO2601-0001",
            PoRelNo = 1,
            PoDate = new DateTime(2026, 1, 15),
            Status = PoOrderStatuses.Closed,
            VendCode = "SUP-CHEM",
            VendName = "MALAYA POLYMER SDN BHD",
            CurCode = "MYR",
            RowVersion = Guid.NewGuid().ToByteArray(),
            Details =
            [
                new PoOrderDetail
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    PoNo = "PO2601-0001",
                    PoRelNo = 1,
                    Line = 1,
                    ICode = "RM-ABS",
                    IDesc = "ABS Pellets Natural",
                    PoPurQty = 1_000m,
                    PoQty = 1_000m,
                    PackSz = 1m,
                    PurchaseUom = "KG",
                    StdUom = "KG",
                    PoUnitPrice = 8.50m,
                    NetAmount = 8_500m,
                    RecvQty = 1_000m,
                    BalanceQty = 0m,
                    CjNo = "C1-W10-2601-00088",
                    CjRelNo = 1
                }
            ]
        });

        // Posted GRN with Customs Form K1 No.
        var grBatch = new IvTrxBatch
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = 101,
            TrxDtTime = new DateTime(2026, 1, 20),
            TrxType = IvTrxTypes.GoodsReceive,
            BatchStatus = IvBatchStatuses.Posted,
            RefNo = "DO-9981",
            CustomsDocNo = "K1-JHB-2026-77123"
        };
        db.IvTrxBatches.Add(grBatch);
        await db.SaveChangesAsync();

        db.IvTrxBatchDetails.Add(new IvTrxBatchDetail
        {
            BatchId = grBatch.Id,
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = 101,
            TrxLineNo = 1,
            TrxType = IvTrxTypes.GoodsReceive,
            ICode = "RM-ABS",
            ToBalLocId = bal.Id,
            ToPurQty = 1_000m,
            ToStdQty = 1_000m,
            ToStdUom = "KG",
            PoNo = "PO2601-0001",
            PoRelNo = 1,
            PoLineNo = 1,
            DoNo = "DO-9981",
            CostPrice = 8.50m,
            Cost = 8_500m
        });

        // Posted Purchase Invoice
        db.PoInvoices.Add(new PoInvoice
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            DocNo = "PI2601-0001",
            DocDate = new DateTime(2026, 1, 22),
            Status = PoInvoiceStatuses.Posted,
            Type = PoInvoiceTypes.Invoice,
            VendorCode = "SUP-CHEM",
            VendorName = "MALAYA POLYMER SDN BHD",
            InvNo = "INV-MP-5501",
            DoNo = "DO-9981",
            CustomsDocNo = "K1-JHB-2026-77123",
            Currency = "MYR",
            CurrRate = 1m,
            RowVersion = Guid.NewGuid().ToByteArray(),
            Details =
            [
                new PoInvoiceDetail
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    DocNo = "PI2601-0001",
                    Line = 1,
                    ICode = "RM-ABS",
                    Qty = 1_000m,
                    StdQty = 1_000m,
                    StdUom = "KG",
                    UnitPrice = 8.50m,
                    NetAmount = 8_500m,
                    PoNo = "PO2601-0001",
                    PoRelNo = 1,
                    PoLineNo = 1
                }
            ]
        });

        // Posted ledger histories in Q1: +1000 GR, -500 IssueToProduction (IP), -50 Scrap (SC)
        db.IvTrxHistories.AddRange(
            new IvTrxHistory
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = 101,
                TrxLineNo = 1,
                TrxDtTime = new DateTime(2026, 1, 20),
                TrxType = IvTrxTypes.GoodsReceive,
                BatchStatus = IvBatchStatuses.Posted,
                ICode = "RM-ABS",
                ToBalLocId = bal.Id,
                ToStdQty = 1_000m,
                CostPrice = 8.50m,
                Cost = 8_500m
            },
            new IvTrxHistory
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = 102,
                TrxLineNo = 1,
                TrxDtTime = new DateTime(2026, 2, 10),
                TrxType = IvTrxTypes.IssueToProduction,
                BatchStatus = IvBatchStatuses.Posted,
                ICode = "RM-ABS",
                FromBalLocId = bal.Id,
                FrStdQty = 500m,
                CostPrice = 8.50m,
                Cost = 4_250m
            },
            new IvTrxHistory
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = 103,
                TrxLineNo = 1,
                TrxDtTime = new DateTime(2026, 3, 5),
                TrxType = IvTrxTypes.Scrap,
                BatchStatus = IvBatchStatuses.Posted,
                ICode = "RM-ABS",
                FromBalLocId = bal.Id,
                FrStdQty = 50m,
                CostPrice = 8.50m,
                Cost = 425m
            });

        await db.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        _connection.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Statement_populates_JadualC01_and_ClassicCj5_with_dynamic_company_K1_and_manufacturing_usage()
    {
        var sut = CreateReportService(canViewCost: true);
        var res = await sut.GetStatementAsync(new PoCjStatementFilter
        {
            CjNo = "C1-W10-2601-00088",
            RelNo = 1,
            DateFrom = new DateTime(2026, 1, 1),
            DateTo = new DateTime(2026, 3, 31)
        });

        Assert.True(res.Succeeded, res.ErrorMessage);
        var st = res.Value!;
        Assert.Equal("WINCOM PRECISION INDUSTRIES SDN BHD", st.CompanyName);
        Assert.Equal("202001012345", st.CompanyRegNo);
        Assert.Equal("W10-1808-31000999", st.CompanySstNo);

        var jRow = Assert.Single(st.JadualC01Rows);
        Assert.Equal("RM-ABS", jRow.ICode);
        Assert.Equal("3903.30.9000", jRow.HsCode);
        Assert.Equal("MALAYA POLYMER SDN BHD", jRow.SupplierName);
        Assert.Equal("J10-1808-21000555", jRow.SupplierSstNo);
        Assert.Contains("K1-JHB-2026-77123", jRow.PurchaseRefDisplay);
        Assert.Contains("INV-MP-5501", jRow.PurchaseRefDisplay);
        Assert.Equal(0m, jRow.OpeningQty);
        Assert.Equal(1_000m, jRow.PurchaseQty);
        Assert.Equal(8_500m, jRow.PurchaseValueRm);
        Assert.Equal(500m, jRow.MfgTaxableQty);
        Assert.Equal(4_250m, jRow.MfgTaxableValueRm);
        Assert.Equal(50m, jRow.ScrapOrOtherQty);
        Assert.Equal(450m, jRow.ClosingQty);

        var cRow = Assert.Single(st.ClassicCj5Rows);
        Assert.Equal(1_000m, cRow.QtyCj5);
        Assert.Equal(8.50m, cRow.UnitPriceRm);
        Assert.Equal(4_000m, cRow.RemainingCj5Balance);
        Assert.Equal(500m, cRow.MfgUsedQty);
        Assert.Equal(50m, cRow.ScrapQty);
        Assert.Equal(450m, cRow.StockBalanceQty);
    }

    [Fact]
    public async Task Cost_privacy_suppresses_all_monetary_values_in_DTO_and_Excel_exports_when_ViewCost_denied()
    {
        var sut = CreateReportService(canViewCost: false);
        var filter = new PoCjStatementFilter
        {
            CjNo = "C1-W10-2601-00088",
            RelNo = 1,
            DateFrom = new DateTime(2026, 1, 1),
            DateTo = new DateTime(2026, 3, 31)
        };

        var stRes = await sut.GetStatementAsync(filter);
        Assert.True(stRes.Succeeded);
        Assert.False(stRes.Value!.CanViewCost);

        var jRow = Assert.Single(stRes.Value.JadualC01Rows);
        Assert.Null(jRow.OpeningValueRm);
        Assert.Null(jRow.PurchaseValueRm);
        Assert.Null(jRow.MfgTaxableValueRm);
        Assert.Null(jRow.ClosingValueRm);

        var cRow = Assert.Single(stRes.Value.ClassicCj5Rows);
        Assert.Null(cRow.UnitPriceRm);
        Assert.Null(cRow.ValueRm);

        // Verify exported Jadual C-01 & Classic CJ5 Excel files do NOT leak 8500 or 8.50
        var jadualBytes = await sut.ExportJadualC01ExcelAsync(filter);
        Assert.True(jadualBytes.Succeeded);
        using (var wb = new XLWorkbook(new MemoryStream(jadualBytes.Value!)))
        {
            var ws = wb.Worksheets.First();
            Assert.Equal(string.Empty, ws.Cell(10, 8).GetString()); // Purchase Value (RM) cell blank
            Assert.Equal(string.Empty, ws.Cell(10, 10).GetString()); // Mfg Value (RM) cell blank
        }

        var classicBytes = await sut.ExportClassicCj5ExcelAsync(filter);
        Assert.True(classicBytes.Succeeded);
        using (var wb2 = new XLWorkbook(new MemoryStream(classicBytes.Value!)))
        {
            var ws2 = wb2.Worksheets.First();
            Assert.Contains("WINCOM PRECISION INDUSTRIES SDN BHD", ws2.Cell(1, 9).GetString());
            Assert.Equal(string.Empty, ws2.Cell(10, 7).GetString()); // HARGA (RM) cell blank
        }
    }

    private PoCjService CreateCjService()
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext("DEMO", "HQ", "MAIN", "officer1");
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

    private PoCjReportService CreateReportService(bool canViewCost)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext("DEMO", "HQ", "MAIN", "officer1");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(
                It.IsAny<string>(),
                It.Is<string>(p => !string.Equals(p, PermissionCodes.ViewCost, StringComparison.OrdinalIgnoreCase)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        access.Setup(x => x.CanAsync(
                It.IsAny<string>(),
                PermissionCodes.ViewCost,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(canViewCost);

        return new PoCjReportService(
            _factory,
            tenant,
            access.Object,
            new FixedCurrentDateService(FixedToday),
            new InventoryAsOfStockService());
    }
}
