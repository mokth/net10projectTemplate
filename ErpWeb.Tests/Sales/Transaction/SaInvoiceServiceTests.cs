using ErpWeb.Core.EInvoice;
using ErpWeb.Core.Costing;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.CustomerProfile;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Model.Repositories.Purchase;
using ErpWeb.Model.Repositories.Sales;
using ErpWeb.Tests.Inventory.Transaction;
using ErpWeb.Tests.Procurement.Transaction;
using SaInvoiceLineVm = ErpWeb.UI.Sales.Transactions.SaInvoiceLineVm;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using CdnStatuses = ErpWeb.Core.Sales.SaCdnStatuses;
using CdnTypes = ErpWeb.Core.Sales.SaCdnTypes;

namespace ErpWeb.Tests.Sales.Transaction;
[Trait(TestCategories.Name, TestCategories.Sales)]
[Trait(TestCategories.Name, TestCategories.SalesInvoice)]
public class SaInvoiceCalcTests
{
    [Fact]
    public void Amount_rounds_away_from_zero()
    {
        var line = new SaInvoiceLineCalcState { Qty = 3m, UnitPrice = 1.005m };
        SaInvoiceCalc.CalculateLine(line, taxPercent: 0m, decPoint: false, discMethod: null);
        Assert.Equal(3.02m, line.Amount);
        Assert.Equal(3.02m, line.NetAmount);
        Assert.Equal(0m, line.TaxAmt);
    }

    [Fact]
    public void Sequential_percent_stack_then_amounts()
    {
        var disc = SaInvoiceCalc.CalculateDiscountPerUnit(
            100m, 10m, 5m, 0, 0, 0, 0, 1m, 0.5m, discMethod: null);
        Assert.Equal(16m, disc);
    }

    [Fact]
    public void Join_replaces_stack_and_ignores_split()
    {
        var join = SaInvoiceCalc.CalculateDiscountPerUnit(
            100m, 10m, 5m, 0, 0, 0, 0, 1m, 0.5m, SaCustPaymentOptions.DiscountJoin);
        Assert.Equal(16.5m, join);

        var split = SaInvoiceCalc.CalculateDiscountPerUnit(
            100m, 10m, 5m, 0, 0, 0, 0, 1m, 0.5m, SaCustPaymentOptions.DiscountSplit);
        Assert.Equal(16m, split);
    }

    [Fact]
    public void Header_excludes_excld_dis_from_gross_then_adds_back()
    {
        var lines = new List<SaInvoiceLineCalcState>
        {
            new() { NetAmount = 10m, TaxAmt = 1m, OrderType = null },
            new() { NetAmount = 4m, TaxAmt = 0m, OrderType = SaInvoiceCalc.ExcludedDiscountOrderType }
        };
        var header = SaInvoiceCalc.CalculateHeader(lines, decPoint: false);
        Assert.Equal(14m, header.GrossAmnt);
        Assert.Equal(1m, header.Taxes);
        Assert.Equal(15m, header.TotAmnt);
    }
}

[Trait(TestCategories.Name, TestCategories.Sales)]
[Trait(TestCategories.Name, TestCategories.SalesInvoice)]
public class SaInvoiceServiceTests : IAsyncLifetime
{
    private static readonly DateTime FixedToday = new(2026, 9, 2);

    private static DateTime ReplayTestDate()
    {
        var utcNow = DateTime.UtcNow;
        return new DateTime(utcNow.Year, utcNow.Month, 15).AddMonths(-1);
    }

    private readonly SqliteConnection _connection;
    private IDbContextFactory<AppDbContext> _factory;

    public SaInvoiceServiceTests()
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
        db.IvWarehouses.Add(new IvWarehouse
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            WarehouseCode = "MAIN",
            IsActive = true
        });
        db.IvLocations.Add(new IvLocation
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            WarehouseCode = "MAIN",
            LocCode = "BIN1",
            IsActive = true
        });
        db.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true });
        db.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "BOX", IsActive = true });
        db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
        db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "ACTIVE", IsActive = true });
        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "MYR", IsActive = true });
        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "USD", IsActive = true });
        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "EUR", IsActive = true });
        db.IvMsCodes.Add(new IvMsCode { Code = "NET30", Name = "Net 30", CodeType = IvMsCodeTypes.PayCode });
        db.SaPaymentTerms.Add(new SaPaymentTerm
        {
            CompanyCode = "DEMO",
            PayCode = "NET30",
            PayDesc = "Net 30",
            Days = 30,
            IsActive = true
        });
        db.SaSalesReps.Add(new SaSalesRep
        {
            CompanyCode = "DEMO",
            SrepCode = "SM1",
            SrepName = "Sales One",
            IsActive = true
        });
        db.SaSalesReps.Add(new SaSalesRep
        {
            CompanyCode = "DEMO",
            SrepCode = "SMINACTIVE",
            SrepName = "Inactive Rep",
            IsActive = false
        });
        db.SaTaxGroups.Add(new SaTaxGroup { CompanyCode = "DEMO", TaxGrCode = "SR", TaxGrDesc = "Standard", Percentage = 6m, TaxGlCode = "GLTAX" });
        db.SaTaxGroups.Add(new SaTaxGroup { CompanyCode = "DEMO", TaxGrCode = "ZR", TaxGrDesc = "Zero", Percentage = 0m, TaxGlCode = "GLTAX0" });
        db.SaTaxGroups.Add(new SaTaxGroup { CompanyCode = "DEMO", TaxGrCode = "NOTAXGL", TaxGrDesc = "No tax GL", Percentage = 6m });
        db.SaCurrRates.Add(new SaCurrRate
        {
            CurrCode = "USD",
            StartDate = new DateTime(2026, 1, 1),
            EndDate = new DateTime(2026, 12, 31),
            HomeCurPerUnit = 4.2,
            Status = true
        });
        db.SaCurrRates.Add(new SaCurrRate
        {
            CurrCode = "USD",
            StartDate = new DateTime(2026, 8, 1),
            EndDate = new DateTime(2026, 9, 30),
            HomeCurPerUnit = 4.5,
            Status = true
        });
        db.SaCurrRates.Add(new SaCurrRate
        {
            CurrCode = "EUR",
            StartDate = new DateTime(2026, 1, 1),
            EndDate = new DateTime(2026, 12, 31),
            HomeCurPerUnit = 1.0,
            Status = true
        });
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "A100",
            IDesc = "Stock item",
            IClassCode = "RAW",
            StdUom = "EA",
            SellingUom = "EA",
            StdPackSize = 1m,
            StockControl = true,
            IsActive = true,
            SellingPrice = 10m,
            SellingGlCode = "GLSALE",
            Classification = "CLASS-A",
            DefWarehouse = "MAIN"
        });
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "SVC1",
            IDesc = "Service",
            IClassCode = "RAW",
            StdUom = "EA",
            StockControl = false,
            IsActive = true,
            SellingPrice = 50m,
            SellingGlCode = "GLSVC",
            Classification = "CLASS-S"
        });
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "PACK1",
            IDesc = "Packed item",
            IClassCode = "RAW",
            StdUom = "EA",
            SellingUom = "BOX",
            StockControl = true,
            IsActive = true,
            SellingPrice = 8m,
            StdPackSize = 12m,
            SellingGlCode = "GLPACK",
            Classification = "CLASS-P",
            DefWarehouse = "MAIN"
        });
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUST01",
            CustName = "Alpha",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLAR01",
            TinNo = "TIN01",
            CustBrn = "BRN01",
            Email = "alpha@example.com",
            Tel = "0123456789",
            Address1 = "MAIN ADDR 1",
            Address4 = "MAIN ADDR 4",
            City = "MAIN CITY",
            Country = "MY",
            InvName = "Alpha",
            InvAddress1 = "INV ADDR 1",
            InvCity = "INV CITY",
            InvPostalCode = "50000",
            InvCountry = "MY",
            InvTel = "0123456789",
            ShipAddress1 = "SHIP ADDR 1",
            ShipCity = "SHIP CITY",
            CustType = "TRADE",
            CustGroupCode = "G1",
            AreaCode = "A1",
            IndustryCode = "IND1",
            ChannelCode = "CH1",
            IsActive = true,
            RowVersion = [1, 0, 0, 0, 0, 0, 0, 0]
        });
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUST02",
            CustName = "Beta",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLAR02",
            TinNo = "TIN02",
            Email = "beta@example.com",
            Tel = "0111111111",
            Country = "MY",
            InvName = "Beta",
            InvAddress1 = "BETA ADDR",
            InvCity = "BETA CITY",
            InvPostalCode = "50001",
            InvCountry = "MY",
            InvoicePrefix = "ACME",
            DiscountMethod = SaCustPaymentOptions.DiscountJoin,
            IsActive = true,
            RowVersion = [2, 0, 0, 0, 0, 0, 0, 0]
        });
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUSTAPP",
            CustName = "Apply Main",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLARAPP",
            TinNo = "TINAPP",
            Email = "app@example.com",
            AppInvoice = true,
            AppShip = true,
            Address1 = "MAIN BILL 1",
            Address4 = "MAIN BILL 4",
            City = "MAIN BILL CITY",
            PostalCode = "50002",
            Country = "MY",
            Tel = "111",
            InvName = "INV NAME",
            InvAddress1 = "SPEC INV 1",
            ShipName = "SHIP NAME",
            ShipAddress1 = "SPEC SHIP 1",
            IsActive = true,
            RowVersion = [3, 0, 0, 0, 0, 0, 0, 0]
        });
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUSTSPEC",
            CustName = "Special Addr",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLARSPEC",
            TinNo = "TINSPEC",
            Email = "spec@example.com",
            AppInvoice = false,
            AppShip = false,
            Address1 = "MAIN IGNORE",
            Country = "MY",
            InvName = "Bill To Spec",
            InvAddress1 = "SPEC BILL 1",
            InvCity = "SPEC BILL CITY",
            InvPostalCode = "50003",
            InvCountry = "MY",
            InvTel = "222",
            ShipName = "Ship To Spec",
            ShipAddress1 = "SPEC SHIP 1",
            ShipCity = "SPEC SHIP CITY",
            IsActive = true,
            RowVersion = [4, 0, 0, 0, 0, 0, 0, 0]
        });
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUSTTAX",
            CustName = "Taxable Co",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLARTAX",
            TinNo = "TINTAX",
            Email = "tax@example.com",
            Tel = "333",
            Country = "MY",
            InvName = "Taxable Co",
            InvAddress1 = "TAX ADDR",
            InvCity = "TAX CITY",
            InvPostalCode = "50004",
            InvCountry = "MY",
            Taxable = true,
            TaxGrCode = "SR",
            IsActive = true,
            RowVersion = [5, 0, 0, 0, 0, 0, 0, 0]
        });
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUSTDEC",
            CustName = "Dec Point",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLARDEC",
            TinNo = "TINDEC",
            Email = "dec@example.com",
            Tel = "444",
            Country = "MY",
            InvName = "Dec Point",
            InvAddress1 = "DEC ADDR",
            InvCity = "DEC CITY",
            InvPostalCode = "50005",
            InvCountry = "MY",
            DecPoint = true,
            IsActive = true,
            RowVersion = [6, 0, 0, 0, 0, 0, 0, 0]
        });
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUSTUSD",
            CustName = "Usd Buyer",
            Currency = "USD",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLARUSD",
            TinNo = "TINUSD",
            Email = "usd@example.com",
            Tel = "555",
            Country = "MY",
            InvName = "Usd Buyer",
            InvAddress1 = "USD ADDR",
            InvCity = "USD CITY",
            InvPostalCode = "50006",
            InvCountry = "MY",
            IsActive = true,
            RowVersion = [7, 0, 0, 0, 0, 0, 0, 0]
        });
        db.SaCustAdds.AddRange(
            new SaCustAdd
            {
                CompanyCode = "DEMO",
                CustCode = "CUSTAPP",
                Line = 1,
                AddName = "Warehouse A",
                DeliverTo = "WH-A",
                Address1 = "SHIPTO A1",
                Address2 = "SHIPTO A2",
                Address3 = "SHIPTO A3",
                Address4 = "SHIPTO A4 SHOULD NOT APPLY",
                City = "Ship City A",
                State = "SEL",
                PostalCode = "40000",
                Country = "MY",
                Tel = "100",
                Fax = "101"
            },
            new SaCustAdd
            {
                CompanyCode = "DEMO",
                CustCode = "CUSTAPP",
                Line = 2,
                AddName = "Warehouse B",
                DeliverTo = "WH-B",
                Address1 = "SHIPTO B1",
                City = "Ship City B",
                Country = "MY"
            });
        // Other-company customer + ship-to with same CustCode — must not leak into DEMO defaults.
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "OTHER",
            CustCode = "CUSTAPP",
            CustName = "Other Co Cust",
            Currency = "MYR",
            PayCode = "NET30",
            GlCode = "GLAROTH",
            TinNo = "TINOTH",
            Country = "SG",
            IsActive = true,
            RowVersion = [9, 0, 0, 0, 0, 0, 0, 0]
        });
        db.SaCustAdds.Add(new SaCustAdd
        {
            CompanyCode = "OTHER",
            CustCode = "CUSTAPP",
            Line = 1,
            AddName = "Other Co Addr",
            DeliverTo = "OTHER-WH",
            Address1 = "OTHER ADDR",
            Country = "SG"
        });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(new object[] { 80, true })]
    [InlineData(new object[] { 81, false })]
    public async Task Direct_stock_invoice_post_respects_twenty_unit_quality_hold(decimal quantity, bool allowed)
    {
        DateTime today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Kuala_Lumpur")).Date;
        int balId = await SeedBalLocAsync(100m, today.AddDays(-5.0));
        await using (AppDbContext db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, "MOVING_AVERAGE");
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 100m, 10m);
            await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(db, "A100", 100m, 10m, today.AddDays(-6.0));
            IvBalLoc balance = await db.IvBalLocs.SingleAsync((IvBalLoc x) => x.Id == balId);
            db.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = "DEMO",
                Version = 1,
                Enabled = true,
                IsPublished = true,
                PhysicalHoldEnabled = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST"
            });
            QaCaseLine line = new QaCaseLine
            {
                LineNo = 1,
                ItemCode = "A100",
                Uom = "EA",
                Qty = 20m
            };
            QaCase qa = new QaCase
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CaseNo = "QA-DIRECT-INVOICE",
                CaseDate = today,
                Status = "APPROVED",
                SourceType = "INVENTORY_STOCK",
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST",
                Lines = new List<QaCaseLine>(1) { line }
            };
            qa.PhysicalHolds.Add(new QaPhysicalHold
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CaseLine = line,
                BalLocId = balId,
                ItemCode = balance.ICode,
                WarehouseCode = balance.WhCode,
                LocationCode = balance.LocCode,
                LotNo = (balance.LotNo ?? string.Empty),
                ItemStatus = balance.IStatus,
                ReservedBaseQty = 20m,
                Status = "ACTIVE",
                Cause = "KEEP_HOLD",
                CreatedAtUtc = DateTime.UtcNow
            });
            db.QaCases.Add(qa);
            await db.SaveChangesAsync();
        }
        IvInventoryPostingService posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, "DEMO", "HQ", null, null, enableBackdatedReplay: false, null, new QaPhysicalHoldAuthorizationService());
        SaInvoiceService invoice = CreateSut(posting, "SITE", null, null, new FixedCurrentDateService(today));
        SaInvoiceOperationResult saved = await invoice.SaveNewAsync(Request(quantity, 20m, "CUST01", today));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        SaInvoiceOperationResult shipment = await ShipAsync(invoice, saved.InvNo);
        Assert.True(shipment.Succeeded, shipment.ErrorMessage);
        Assert.True(shipment.Document.ShipmentComplete);
        int postingsBefore;
        int factsBefore;
        int historiesBefore;
        await using (AppDbContext db2 = await _factory.CreateDbContextAsync())
        {
            postingsBefore = await db2.StockPostings.CountAsync();
            factsBefore = await db2.StockValuationFacts.CountAsync();
            historiesBefore = await db2.IvTrxHistories.CountAsync();
        }
        SaInvoiceOperationResult post = await invoice.PostAsync([saved.InvNo]);
        Assert.Equal(allowed, post.Succeeded);
        await using AppDbContext verify = await _factory.CreateDbContextAsync();
        StockCostState state = await verify.StockCostStates.SingleAsync((StockCostState x) => x.ItemCode == "A100");
        QaPhysicalHold hold = await verify.QaPhysicalHolds.SingleAsync();
        Assert.Equal<(string, decimal)>(("ACTIVE", 20m), (hold.Status, hold.ReservedBaseQty));
        if (allowed)
        {
            Assert.Equal("POSTED", (await verify.SaInvoices.SingleAsync()).Status);
            decimal expected = 20m;
            Assert.Equal(expected, (await verify.IvBalLocs.SingleAsync((IvBalLoc x) => x.Id == balId)).StdQty);
            Assert.Equal((20m, 200m), (state.OnHandBaseQty, state.InventoryValue));
            return;
        }
        string error = post.ErrorMessage ?? post.Posting.FirstOrDefault()?.ErrorMessage ?? string.Empty;
        Assert.Contains("Quality holds", error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("NEW", (await verify.SaInvoices.SingleAsync()).Status);
        decimal expected2 = 100m;
        Assert.Equal(expected2, (await verify.IvBalLocs.SingleAsync((IvBalLoc x) => x.Id == balId)).StdQty);
        Assert.Equal((100m, 1000m), (state.OnHandBaseQty, state.InventoryValue));
        int expected3 = postingsBefore;
        Assert.Equal(expected3, await verify.StockPostings.CountAsync());
        int expected4 = factsBefore;
        Assert.Equal(expected4, await verify.StockValuationFacts.CountAsync());
        int expected5 = historiesBefore;
        Assert.Equal(expected5, await verify.IvTrxHistories.CountAsync());
        IvTrxBatch batch = await verify.IvTrxBatches.Include((IvTrxBatch x) => x.Details).SingleAsync((IvTrxBatch x) => x.TrxType == "SP" && x.RefNo == saved.InvNo);
        Assert.Equal("NEW", batch.BatchStatus);
        Assert.Equal(quantity, Assert.Single(batch.Details).FrStdQty);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private async Task AssertIncompleteSalesCostEvidenceIsUnresolvedAsync(
        string ownerType, string ownerNo, string[] invoiceNos, params decimal[] alteredQuantities)
    {
        long factId;
        decimal originalQty;
        bool sqlServer;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var fact = await db.StockValuationFacts.AsNoTracking().SingleAsync(f =>
                f.SourceDocumentType == ownerType && f.SourceDocumentNo == ownerNo
                && f.Direction == -1 && f.BaseQty > 0m
                && !db.StockValuationFacts.Any(r => r.ReversesValuationFactId == f.Id));
            factId = fact.Id;
            originalQty = fact.BaseQty;
            sqlServer = db.Database.IsSqlServer();
            if (sqlServer)
            {
                // SQL Server protects valuation facts from updates. Create an inconsistent
                // source-line quantity instead, then restore it before continuing the lifecycle.
                var sourceQty = ownerType == "SA_DO"
                    ? await db.SaDoDetails.Where(x => x.DoNo == ownerNo && x.Line == 1).Select(x => x.StdQty).SingleAsync()
                    : await db.SaInvoiceDetails.Where(x => x.InvNo == ownerNo && x.Line == 1).Select(x => x.StdQty).SingleAsync();
                Assert.Equal(originalQty, sourceQty);
            }
        }
        async Task SetEvidenceQtyAsync(decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var updated = !sqlServer
                ? await db.StockValuationFacts.Where(f => f.Id == factId)
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.BaseQty, value))
                : ownerType == "SA_DO"
                    ? await db.SaDoDetails.Where(x => x.DoNo == ownerNo && x.Line == 1)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.StdQty, value))
                    : await db.SaInvoiceDetails.Where(x => x.InvNo == ownerNo && x.Line == 1)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.StdQty, value));
            Assert.Equal(1, updated);
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var profit = new SalesGrossProfitInquiryService(_factory, tenant);
        var valuation = new StockValuationQueryService(_factory, tenant);
        var diagnostic = new CostingDiagnosticService(_factory, tenant, Access().Object);
        try
        {
            foreach (var alteredQty in alteredQuantities)
            {
                Assert.NotEqual(originalQty, alteredQty);
                await SetEvidenceQtyAsync(alteredQty);

                foreach (var invoiceNo in invoiceNos)
                {
                    var page = await profit.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = invoiceNo });
                    var row = Assert.Single(page.Rows);
                    Assert.False(row.CogsResolved);
                    Assert.Null(row.Cogs);
                    Assert.Null(row.GrossProfit);
                    Assert.Equal((0, 1), (page.Totals.ResolvedLineCount, page.Totals.UnresolvedLineCount));
                    Assert.Empty((await profit.SearchAsync(new SalesGrossProfitInquiryQuery
                    {
                        InvoiceNo = invoiceNo, IncludeUnresolvedRows = false
                    })).Rows);
                    var costs = await valuation.GetInvoiceCogsAsync(invoiceNo);
                    Assert.False(costs.IsFullyResolved);
                    var costLine = Assert.Single(costs.Lines);
                    Assert.False(costLine.IsResolved);
                    Assert.Equal(0m, costLine.Cogs);
                    Assert.Equal(0m, costs.TotalCogs);
                    var proof = await diagnostic.ProveInvoiceCogsAsync(invoiceNo);
                    Assert.False(proof.IsFullyProven);
                    Assert.False(Assert.Single(proof.Lines).QuantityProven);
                }
            }
        }
        finally
        {
            await SetEvidenceQtyAsync(originalQty);
        }
    }

    [Fact]
    public async Task SaveNew_allocates_period_number_inside_transaction()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 2m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal("INV2609-0001", save.InvNo);

        await using var db = await _factory.CreateDbContextAsync();
        var invoice = await db.SaInvoices.Include(x => x.Details).SingleAsync();
        Assert.Equal("INV2609-0001", invoice.DoNo);
        Assert.Equal("INV", invoice.InvPrefix);
        Assert.Equal("HQ", invoice.BranchCode);
        Assert.Equal("HQ", invoice.Details.Single().BranchCode);
        Assert.Equal(20m, invoice.TotAmnt);
        Assert.Equal(SaInvoiceStatuses.New, invoice.Status);
        Assert.Empty(save.PostWarnings);
    }

    /// <summary>
    /// Phase 2: the pricing provenance must be persisted on the invoice line, because a posted
    /// invoice has to keep explaining a price whose price list may since have been changed.
    /// </summary>
    [Fact]
    public async Task PricingProvenance_PersistsOnTheInvoiceLine()
    {
        var sut = CreateSut();

        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    ICode = "A100",
                    Qty = 1m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN",
                    PricingSource = "CUSTOMER_ITEM",
                    PricingRef = "MOQ=100"
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var invoice = await db.SaInvoices.Include(x => x.Details).SingleAsync();
        var detail = invoice.Details.Single();

        Assert.Equal("CUSTOMER_ITEM", detail.PricingSource);
        Assert.Equal("MOQ=100", detail.PricingRef);

        // Provenance is EXPLANATORY: it must never be re-derived into a price.
        Assert.Equal(10m, detail.UnitPrice);
    }

    /// <summary>A line saved with no provenance keeps NULL, which means "not recorded".</summary>
    [Fact]
    public async Task PricingProvenance_IsNullWhenTheCallerSuppliesNone()
    {
        var sut = CreateSut();

        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var detail = (await db.SaInvoices.Include(x => x.Details).SingleAsync()).Details.Single();

        Assert.Null(detail.PricingSource);
        Assert.Null(detail.PricingRef);
    }

    [Fact]
    public async Task SaveNew_fails_commercial_gaps_before_numbering()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "SVC1");
            item.SellingGlCode = null;
            item.Classification = null;
            var cust = await db.SaCusts.SingleAsync(x => x.CustCode == "CUSTTAX");
            cust.GlCode = null;
            cust.TinNo = null;
            cust.CustBrn = null;
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUSTTAX",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            TaxGrCode = "NOTAXGL",
            Lines = [Line("SVC1", 1m, 100m)]
        });

        Assert.False(save.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.Validation, save.ErrorKind);
        Assert.Contains(save.ValidationErrors.Keys, k => k.Equals("ArGlCode", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(save.ValidationErrors.Keys, k => k.Equals("TaxGlCode", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(save.ValidationErrors.Keys, k => k.Equals("BuyerTin", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(save.ValidationErrors.Keys, k => k.Equals("Lines[0].SellingGlCode", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(save.ValidationErrors.Keys, k => k.Equals("Lines[0].Classification", StringComparison.OrdinalIgnoreCase));

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.False(await db.SaInvoices.AnyAsync());
        }

        // Commercial fail must not consume numbering — next valid save still gets first number.
        var numbering = new FakeDocumentNumberingService();
        var sutNumbered = CreateSut(numbering: numbering);
        var failAgain = await sutNumbered.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUSTTAX",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            TaxGrCode = "NOTAXGL",
            Lines = [Line("SVC1", 1m, 100m)]
        });
        Assert.False(failAgain.Succeeded);
        Assert.Equal(0, numbering.IssuedCount);

        // Restore master gaps so a valid save can allocate.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "SVC1");
            item.SellingGlCode = "GLSVC";
            item.Classification = "CLASS-S";
            var cust = await db.SaCusts.SingleAsync(x => x.CustCode == "CUSTTAX");
            cust.GlCode = "GLARTAX";
            cust.TinNo = "TINTAX";
            cust.CustBrn = "BRNTAX";
            await db.SaveChangesAsync();
        }

        var ok = await sutNumbered.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUSTTAX",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            TaxGrCode = "SR",
            Lines = [Line("SVC1", 1m, 10m)]
        });
        Assert.True(ok.Succeeded, ok.ErrorMessage);
        Assert.Equal(1, numbering.IssuedCount);
        Assert.Equal("INV2609-0001", ok.InvNo);
    }

    [Fact]
    public async Task SaveNew_reports_every_line_error_without_collapsing_duplicate_text()
    {
        // The tax-group lookup message carries no row number, so rows 1 and 2 produce exactly the
        // same sentence while row 3 fails for a different reason. Every message must survive, the
        // headline must name all three, and the per-row projection must not leak between rows.
        const string badTax = "ZZZ-NOT-A-GROUP";
        const string taxMessage = "Tax group 'ZZZ-NOT-A-GROUP' was not found.";

        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            TaxGrCode = "SR",
            Lines =
            [
                new SaInvoiceLineRequest { ICode = "A100", Qty = 1m, UnitPrice = 10m, FrWarehouse = "MAIN", TaxGrCode = badTax },
                new SaInvoiceLineRequest { ICode = "A100", Qty = 1m, UnitPrice = 10m, FrWarehouse = "MAIN", TaxGrCode = badTax },
                new SaInvoiceLineRequest { ICode = "NO-SUCH-ITEM", Qty = 1m, UnitPrice = 10m, FrWarehouse = "MAIN" }
            ]
        });

        Assert.False(save.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.Validation, save.ErrorKind);

        // Both identical-text errors are present and separately keyed: nothing was de-duplicated.
        Assert.Equal(taxMessage, save.ValidationErrors["Lines[0].TaxGrCode"]);
        Assert.Equal(taxMessage, save.ValidationErrors["Lines[1].TaxGrCode"]);
        Assert.Contains("NO-SUCH-ITEM", save.ValidationErrors["Lines[2].ICode"], StringComparison.Ordinal);

        // The service message names every cause instead of the generic literal, and repeats both copies.
        Assert.NotEqual(ValidationMessageFormat.GenericFallback, save.ErrorMessage);
        Assert.NotNull(save.ErrorMessage);
        Assert.Equal(2, save.ErrorMessage!.Split(taxMessage).Length - 1);
        Assert.Contains("NO-SUCH-ITEM", save.ErrorMessage, StringComparison.Ordinal);

        // The per-row projection returns that row's message and never a neighbour's.
        Assert.Equal(new[] { taxMessage }, ValidationMessageFormat.LineMessages(save.ValidationErrors, 1).ToArray());
        Assert.Equal(new[] { taxMessage }, ValidationMessageFormat.LineMessages(save.ValidationErrors, 2).ToArray());
        Assert.Single(ValidationMessageFormat.LineMessages(save.ValidationErrors, 3));
        Assert.Empty(ValidationMessageFormat.LineMessages(save.ValidationErrors, 4));

        // What the page actually renders: identical text stays attributable because every cause is
        // labelled with its row, so the operator can tell two rows apart.
        var displayed = ValidationMessageFormat.BuildHeadline(save.ValidationErrors, save.ErrorMessage);
        Assert.Contains("Line 1", displayed, StringComparison.Ordinal);
        Assert.Contains("Line 2", displayed, StringComparison.Ordinal);
        Assert.Contains("Line 3", displayed, StringComparison.Ordinal);
        Assert.Equal(2, displayed.Split(taxMessage).Length - 1);
    }

    [Fact]
    public async Task Get_warns_commercial_gaps_on_persisted_invoice()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv = await db.SaInvoices.SingleAsync(x => x.InvNo == save.InvNo);
            inv.ArGlCode = null;
            await db.SaveChangesAsync();
        }

        var get = await sut.GetAsync(save.InvNo!);
        Assert.True(get.Succeeded, get.ErrorMessage);
        Assert.Contains(get.PostWarnings, w => w.Contains("AR GL", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(get.PostWarnings, w => w.Contains("shipment", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SaveNew_or_contact_and_buyer_id_pass_with_one_side()
    {
        var sut = CreateSut();
        var telOnly = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            InvTel = "019999",
            InvEmail = null,
            BuyerTin = "TIN-ONLY",
            BuyerBrn = null,
            Lines = [Line("SVC1", 1m, 10m)]
        });
        Assert.True(telOnly.Succeeded, telOnly.ErrorMessage);

        var emailOnly = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            InvTel = null,
            InvEmail = "only@example.com",
            BuyerTin = null,
            BuyerBrn = "BRN-ONLY",
            Lines = [Line("SVC1", 1m, 10m)]
        });
        Assert.True(emailOnly.Succeeded, emailOnly.ErrorMessage);
    }

    [Fact]
    public async Task SaveNew_commercial_error_key_order_is_deterministic()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "SVC1");
            item.SellingGlCode = null;
            item.Classification = null;
            var cust = await db.SaCusts.SingleAsync(x => x.CustCode == "CUST01");
            cust.GlCode = null;
            cust.TinNo = null;
            cust.CustBrn = null;
            cust.Email = null;
            cust.Tel = null;
            cust.InvTel = null;
            cust.SalesmanCode = null;
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = null,
            InvTel = null,
            InvEmail = null,
            BuyerTin = null,
            BuyerBrn = null,
            Lines = [Line("SVC1", 1m, 10m)]
        });

        Assert.False(save.Succeeded);
        var keys = save.ValidationErrors.Keys.ToList();
        // Address/name backfilled from customer; remaining commercial gaps in contract order:
        var expected = new[]
        {
            "SalesmanCode",
            "ArGlCode",
            "InvTel",
            "BuyerTin",
            "Lines[0].SellingGlCode",
            "Lines[0].Classification"
        };
        Assert.Equal(expected.Length, keys.Count);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.True(
                keys[i].Equals(expected[i], StringComparison.OrdinalIgnoreCase),
                $"Expected key[{i}]={expected[i]}, got {keys[i]}. Keys=[{string.Join(", ", keys)}]");
        }
    }

    [Fact]
    public async Task Post_fails_when_salesman_inactivated_after_save()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var rep = await db.SaSalesReps.SingleAsync(x => x.SrepCode == "SM1");
            rep.IsActive = false;
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.False(post.Succeeded);
        Assert.Equal(SaInvoicePostReasonCodes.SalesmanInvalid, post.Posting[0].ReasonCode);
        Assert.Equal(SaInvoiceStatuses.New, (await sut.GetAsync(save.InvNo!)).Document!.Status);
    }

    [Fact]
    public async Task Post_freeline_amount_zero_allows_blank_selling_gl()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var detail = await db.SaInvoiceDetails.SingleAsync(x => x.InvNo == save.InvNo);
            detail.ICode = null;
            detail.Classification = null;
            detail.SellingGlCode = null;
            detail.Amount = 0m;
            detail.NetAmount = 0m;
            detail.LocalAmount = 0m;
            detail.TaxAmt = 0m;
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.True(post.Succeeded, post.ErrorMessage);
    }

    [Fact]
    public async Task Post_freeline_nonzero_amount_requires_selling_gl()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var detail = await db.SaInvoiceDetails.SingleAsync(x => x.InvNo == save.InvNo);
            detail.ICode = null;
            detail.Classification = null;
            detail.SellingGlCode = null;
            // Amount already non-zero from save
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.False(post.Succeeded);
        Assert.Equal(SaInvoicePostReasonCodes.LineSalesGlMissing, post.Posting[0].ReasonCode);
    }

    [Fact]
    public async Task Update_commercial_fail_leaves_existing_NEW_unchanged()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var originalAr = save.Document!.ArGlCode;
        var originalSalesman = save.Document.SalesmanCode;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var cust = await db.SaCusts.SingleAsync(x => x.CustCode == "CUST01");
            cust.GlCode = null;
            await db.SaveChangesAsync();
        }

        var update = await UpdateDocAsync(sut, save.InvNo!, new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SMINACTIVE",
            Lines = [Line("SVC1", 2m, 10m)]
        });
        Assert.False(update.Succeeded);
        Assert.Contains(update.ValidationErrors.Keys, k => k.Equals("SalesmanCode", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(update.ValidationErrors.Keys, k => k.Equals("ArGlCode", StringComparison.OrdinalIgnoreCase));

        var get = await sut.GetAsync(save.InvNo!);
        Assert.True(get.Succeeded, get.ErrorMessage);
        Assert.Equal(originalAr, get.Document!.ArGlCode);
        Assert.Equal(originalSalesman, get.Document.SalesmanCode);
        Assert.Equal(1m, get.Document.Lines[0].Qty);
    }

    [Fact]
    public async Task Post_fails_operationally_when_shipment_wiped_after_save()
    {
        await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m, iCode: "A100"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var batches = await db.IvTrxBatches
                .Where(x => x.RefNo == save.InvNo)
                .ToListAsync();
            var details = await db.IvTrxBatchDetails
                .Where(x => batches.Select(b => b.BatchNo).Contains(x.BatchNo))
                .ToListAsync();
            db.IvTrxBatchDetails.RemoveRange(details);
            db.IvTrxBatches.RemoveRange(batches);
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.False(post.Succeeded);
        Assert.Contains("shipment", post.Posting[0].ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SaInvoiceStatuses.New, (await sut.GetAsync(save.InvNo!)).Document!.Status);
    }

    [Fact]
    public async Task SaveNew_ignores_customer_invoice_prefix()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, cust: "CUST02"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal("INV2609-0001", save.InvNo);
        Assert.Equal("INV", save.Document!.InvPrefix);
    }

    [Fact]
    public async Task Mixed_inclusive_rejected()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            Lines =
            [
                Line("A100", 1m, 10m, inclusive: false),
                Line("A100", 1m, 10m, inclusive: true)
            ]
        });
        Assert.False(save.Succeeded);
        Assert.Contains("ST000032", save.ErrorMessage);
    }

    [Fact]
    public async Task AddShipment_fifo_order_and_repeatable()
    {
        var older = await SeedBalLocAsync(40m, transDate: new DateTime(2026, 8, 1), lot: "L1");
        var newer = await SeedBalLocAsync(40m, transDate: new DateTime(2026, 8, 15), lot: "L2");
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 50m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var ship = await ShipAsync(sut, save.InvNo!);
        Assert.True(ship.Succeeded, ship.ErrorMessage);
        Assert.Equal(2, ship.Document!.Shipment.Count);
        Assert.Equal(older, ship.Document.Shipment[0].FromBalLocId);
        Assert.Equal(40m, ship.Document.Shipment[0].FrStdQty);
        Assert.Equal(newer, ship.Document.Shipment[1].FromBalLocId);
        Assert.Equal(10m, ship.Document.Shipment[1].FrStdQty);

        var ship2 = await ShipAsync(sut, save.InvNo!, overwriteExisting: true);
        Assert.True(ship2.Succeeded, ship2.ErrorMessage);
        Assert.Equal(
            ship.Document.Shipment.Select(x => x.FromBalLocId).ToArray(),
            ship2.Document!.Shipment.Select(x => x.FromBalLocId).ToArray());

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(40m, await db.IvBalLocs.Where(x => x.Id == older).Select(x => x.StdQty).SingleAsync());
        Assert.Equal(1, await db.IvTrxBatches.CountAsync(x => x.TrxType == IvTrxTypes.SalesOut));
    }

    [Fact]
    public async Task AddShipment_unstamped_LocationCode_and_same_day_TransDate_time_are_eligible()
    {
        var balId = await SeedBalLocAsync(
            25m,
            transDate: FixedToday.AddHours(16),
            locationCode: null);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var ship = await ShipAsync(sut, save.InvNo!);
        Assert.True(ship.Succeeded, ship.ErrorMessage);
        Assert.True(ship.Document!.ShipmentComplete);
        Assert.Equal(balId, ship.Document.Shipment.Single().FromBalLocId);
        Assert.Equal(10m, ship.Document.Shipment.Single().FrStdQty);
    }

    [Fact]
    public async Task GetShipmentEdit_includes_unallocated_eligible_piles()
    {
        var older = await SeedBalLocAsync(10m, transDate: FixedToday.AddDays(-2), lot: "L-OLD");
        var newer = await SeedBalLocAsync(10m, transDate: FixedToday.AddDays(-1), lot: "L-NEW");
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 6m, price: 10m));
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);

        var edit = await sut.GetShipmentEditAsync(save.InvNo!, 1);
        Assert.True(edit.Succeeded, edit.ErrorMessage);
        Assert.Equal(2, edit.Document!.Shipment.Count);
        var oldRow = Assert.Single(edit.Document.Shipment, x => x.FromBalLocId == older);
        var newRow = Assert.Single(edit.Document.Shipment, x => x.FromBalLocId == newer);
        Assert.Equal(6m, oldRow.FrStdQty);
        Assert.Equal(0m, newRow.FrStdQty);
        Assert.Equal(10m, oldRow.CurrentAvailableQty);
        Assert.Equal(10m, newRow.CurrentAvailableQty);
    }

    [Fact]
    public async Task Identity_edit_deletes_sp_details_date_change_does_not()
    {
        await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);

        var dateOnly = await UpdateDocAsync(sut, save.InvNo!, Request(qty: 10m, price: 10m, date: FixedToday.AddDays(1)));
        Assert.True(dateOnly.Succeeded, dateOnly.ErrorMessage);
        var afterDate = await sut.GetAsync(save.InvNo!);
        Assert.NotEmpty(afterDate.Document!.Shipment);

        var qtyChange = await UpdateDocAsync(sut, save.InvNo!, Request(qty: 12m, price: 10m, date: FixedToday.AddDays(1)));
        Assert.True(qtyChange.Succeeded, qtyChange.ErrorMessage);
        var afterQty = await sut.GetAsync(save.InvNo!);
        Assert.Empty(afterQty.Document!.Shipment);
    }

    [Fact]
    public async Task Post_requires_add_shipment_after_date_change()
    {
        await SeedBalLocAsync(100m);
        var sut = CreateSut(currentDate: new FixedCurrentDateService(FixedToday.AddDays(1)));
        var save = await sut.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);
        Assert.True((await UpdateDocAsync(sut, save.InvNo!, Request(qty: 10m, price: 10m, date: FixedToday.AddDays(1)))).Succeeded);

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.False(post.Succeeded);
        Assert.Contains("add shipment", post.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Future_stock_invoice_can_prepare_shipment_but_post_has_no_stock_side_effects()
    {
        var balId = await SeedBalLocAsync(10m, transDate: FixedToday.AddDays(1));
        var sut = CreateSut();
        var futureDate = FixedToday.AddDays(2);
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m, date: futureDate));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var ship = await ShipAsync(sut, save.InvNo!);
        Assert.True(ship.Succeeded, ship.ErrorMessage);
        Assert.True(ship.Document!.ShipmentComplete);

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.False(post.Succeeded);
        Assert.Contains("Transaction date", post.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("business date", post.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(SaInvoiceStatuses.New, (await db.SaInvoices.SingleAsync(x => x.InvNo == save.InvNo)).Status);
        Assert.Equal(10m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
        var batch = await db.IvTrxBatches.SingleAsync(x => x.RefNo == save.InvNo && x.TrxType == IvTrxTypes.SalesOut);
        Assert.Equal(IvBatchStatuses.New, batch.BatchStatus);
        Assert.Equal(0, await db.IvTrxHistories.CountAsync());
    }

    [Fact]
    public async Task Future_non_stock_invoice_can_be_saved_edited_and_posted_after_business_date_catches_up()
    {
        var futureDate = FixedToday.AddDays(1);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1", date: futureDate));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var edit = await UpdateDocAsync(sut, save.InvNo!, Request(
            qty: 2m, price: 10m, iCode: "SVC1", date: futureDate));
        Assert.True(edit.Succeeded, edit.ErrorMessage);

        var blocked = await sut.PostAsync([save.InvNo!]);
        Assert.False(blocked.Succeeded);
        Assert.Contains("Transaction date", blocked.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SaInvoiceStatuses.New, (await sut.GetAsync(save.InvNo!)).Document!.Status);

        var caughtUp = CreateSut(currentDate: new FixedCurrentDateService(futureDate));
        var posted = await caughtUp.PostAsync([save.InvNo!]);
        Assert.True(posted.Succeeded, posted.Posting.Single().ErrorMessage);
        Assert.Equal(SaInvoiceStatuses.Posted, (await caughtUp.GetAsync(save.InvNo!)).Document!.Status);
    }

    [Fact]
    public async Task Closing_the_invoice_period_blocks_new_drafts_and_posting_an_existing_draft()
    {
        var sut = CreateSut();
        var saved = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(saved.Succeeded, saved.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                PeriodFrom = new DateTime(2026, 9, 1),
                PeriodTo = new DateTime(2026, 9, 30),
                Status = IvPeriodCloseStatuses.Closed
            });
            await db.SaveChangesAsync();
        }

        var blockedPost = await sut.PostAsync([saved.InvNo!]);
        Assert.False(blockedPost.Succeeded);
        Assert.Contains("closed", blockedPost.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SaInvoiceStatuses.New, (await sut.GetAsync(saved.InvNo!)).Document!.Status);

        var blockedSave = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.False(blockedSave.Succeeded);
        Assert.Contains("closed", blockedSave.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Closed_non_stock_sales_invoice_cannot_roll_back_until_its_period_reopens()
    {
        var sut = CreateSut();
        var saved = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await sut.PostAsync([saved.InvNo!]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                PeriodFrom = new DateTime(2026, 9, 1), PeriodTo = new DateTime(2026, 9, 30),
                Status = IvPeriodCloseStatuses.Closed
            });
            await db.SaveChangesAsync();
        }
        var blocked = await sut.RollbackAsync([saved.InvNo!]);
        Assert.False(blocked.Succeeded);
        Assert.Contains("closed", blocked.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SaInvoiceStatuses.Posted, (await sut.GetAsync(saved.InvNo!)).Document!.Status);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.IvPeriodCloseHdrs.SingleAsync()).Status = IvPeriodCloseStatuses.Reopened;
            await db.SaveChangesAsync();
        }
        var rollback = await sut.RollbackAsync([saved.InvNo!]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        Assert.Equal(SaInvoiceStatuses.New, (await sut.GetAsync(saved.InvNo!)).Document!.Status);
    }

    [Theory]
    [InlineData(false, "changed")]
    [InlineData(false, "disabled")]
    [InlineData(false, "removed")]
    [InlineData(true, "changed")]
    [InlineData(true, "disabled")]
    [InlineData(true, "removed")]
    public async Task Sales_invoice_post_refuses_stale_or_missing_exchange_rate(bool stock, string change)
    {
        int? balId = stock ? await SeedBalLocAsync(10m, FixedToday.AddDays(-5)) : null;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            if (stock)
            {
                await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
                await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, StockCostMethods.MovingAverage);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 10m, 10m);
                await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(
                    db, "A100", 10m, 10m, FixedToday.AddDays(-6), StockCostMethods.MovingAverage);
            }
        }
        var invoice = CreateSut(posting: stock ? InventoryLedgerTestFixture.CreateInventoryPosting(_factory) : null);
        var saved = await invoice.SaveNewAsync(Request(qty: 2m, price: 20m, cust: "CUSTUSD",
            currency: "USD", iCode: stock ? "A100" : "SVC1"));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.Equal(4.5m, saved.Document!.CurrRate);
        if (stock) Assert.True((await ShipAsync(invoice, saved.InvNo!)).Succeeded);
        int beforePostings, beforeHistories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            beforePostings = await db.StockPostings.CountAsync();
            beforeHistories = await db.IvTrxHistories.CountAsync();
            var rates = await db.SaCurrRates.Where(x => x.CurrCode == "USD").ToListAsync();
            var selected = rates.Single(x => x.StartDate == new DateTime(2026, 8, 1));
            if (change == "removed") db.SaCurrRates.RemoveRange(rates);
            else if (change == "disabled") selected.Status = false;
            else selected.HomeCurPerUnit = 5d;
            await db.SaveChangesAsync();
        }
        var result = await invoice.PostAsync([saved.InvNo!]);
        Assert.False(result.Succeeded);
        Assert.Contains("exchange rate", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(SaInvoiceStatuses.New, (await verify.SaInvoices.SingleAsync(x => x.InvNo == saved.InvNo)).Status);
        Assert.Empty(await verify.SaDocApplications.Where(x => x.TargetDocId == saved.InvNo).ToListAsync());
        Assert.Equal(beforePostings, await verify.StockPostings.CountAsync());
        Assert.Equal(beforeHistories, await verify.IvTrxHistories.CountAsync());
        if (stock)
        {
            Assert.Equal(10m, (await verify.IvBalLocs.SingleAsync(x => x.Id == balId)).StdQty);
            var state = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        }
    }

    [Fact]
    public async Task Sales_invoice_uses_company_base_currency_for_draft_and_post()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedCompanyAsync(db, currency: "USD");
        var invoice = CreateSut();
        var saved = await invoice.SaveNewAsync(Request(qty: 1m, price: 20m, cust: "CUSTUSD", currency: "USD", iCode: "SVC1"));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.Equal(1m, saved.Document!.CurrRate);
        var post = await invoice.PostAsync([saved.InvNo!]);
        Assert.True(post.Succeeded, post.ErrorMessage);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_sales_invoice_fractional_rate_local_amount_matches_stored_rate()
    {
        await PrepareSqlReceiptFixtureAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            db.SaCurrRates.RemoveRange(await db.SaCurrRates.Where(x => x.CurrCode == "USD").ToListAsync());
            db.SaCurrRates.Add(new SaCurrRate
            {
                CurrCode = "USD", StartDate = FixedToday.AddDays(-1), EndDate = FixedToday.AddDays(1),
                HomeCurPerUnit = 4.1234567d, Status = true
            });
            await db.SaveChangesAsync();
        }
        var invoice = CreateSut();
        var saved = await invoice.SaveNewAsync(Request(qty: 1m, price: 100000m, cust: "CUSTUSD",
            currency: "USD", iCode: "SVC1"));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        var header = await verify.SaInvoices.Include(x => x.Details).SingleAsync(x => x.InvNo == saved.InvNo);
        Assert.Equal(4.123457m, header.CurrRate);
        var line = Assert.Single(header.Details);
        Assert.Equal(412345.70m, line.LocalAmount);
        Assert.Equal(SaInvoiceCalc.Money(line.NetAmount * header.CurrRate), line.LocalAmount);
        var post = await invoice.PostAsync([saved.InvNo!]);
        Assert.True(post.Succeeded, post.ErrorMessage);
        var inquiry = new SalesGrossProfitInquiryService(_factory, InventoryTenantTestHelper.CreateTenantContext());
        var row = Assert.Single((await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = saved.InvNo })).Rows);
        Assert.True(row.CogsResolved);
        Assert.Equal((412345.70m, 0m, 412345.70m), (row.NetSales, row.Cogs, row.GrossProfit));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_sales_invoice_locks_approved_rate_and_reconciles_stock_and_sales()
    {
        await PrepareSqlReceiptFixtureAsync();
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow,
            TimeZoneInfo.FindSystemTimeZoneById(CurrentDateService.DefaultTimeZoneId)).Date;
        var balId = await SeedBalLocAsync(10m, today.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            db.SaCurrRates.RemoveRange(await db.SaCurrRates.Where(x => x.CurrCode == "USD").ToListAsync());
            db.SaCurrRates.Add(new SaCurrRate
            {
                CurrCode = "USD", StartDate = today.AddDays(-1), EndDate = today.AddDays(5),
                HomeCurPerUnit = 4.5d, Status = true
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, StockCostMethods.MovingAverage);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 10m, 10m);
            await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(
                db, "A100", 10m, 10m, today.AddDays(-6), StockCostMethods.MovingAverage);
        }
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: false),
            currentDate: new FixedCurrentDateService(today));
        SaInvoiceSaveRequest RequestFx() => Request(qty: 2m, price: 20m, cust: "CUSTUSD", date: today, currency: "USD");
        var saved = await invoice.SaveNewAsync(RequestFx());
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.True((await ShipAsync(invoice, saved.InvNo!)).Succeeded);
        int beforePostings, beforeFacts, beforeHistories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            beforePostings = await db.StockPostings.CountAsync();
            beforeFacts = await db.StockValuationFacts.CountAsync();
            beforeHistories = await db.IvTrxHistories.CountAsync();
        }
        async Task AssertStateAsync(string status, decimal qty, decimal value, bool unchangedEvidence = false)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(status, (await db.SaInvoices.SingleAsync(x => x.InvNo == saved.InvNo)).Status);
            Assert.Equal(qty, (await db.IvBalLocs.SingleAsync(x => x.Id == balId)).StdQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((qty, value), (state.OnHandBaseQty, state.InventoryValue));
            if (unchangedEvidence)
            {
                Assert.Equal(beforePostings, await db.StockPostings.CountAsync());
                Assert.Equal(beforeFacts, await db.StockValuationFacts.CountAsync());
                Assert.Equal(beforeHistories, await db.IvTrxHistories.CountAsync());
            }
        }
        async Task RefreshAsync()
        {
            var updated = await UpdateDocAsync(invoice, saved.InvNo!, RequestFx());
            Assert.True(updated.Succeeded, updated.ErrorMessage);
        }
        async Task AssertGrossProfitAsync(decimal sales)
        {
            var inquiry = new SalesGrossProfitInquiryService(_factory, InventoryTenantTestHelper.CreateTenantContext());
            var row = Assert.Single((await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = saved.InvNo })).Rows);
            Assert.True(row.CogsResolved);
            Assert.True(row.RevenueResolved);
            Assert.Equal((sales, 20m, sales - 20m), (row.NetSales, row.Cogs, row.GrossProfit));
        }

        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var tx = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlRawAsync("UPDATE dbo.Company SET CurrencyCode = CurrencyCode WHERE CompanyCode = 'DEMO'");
            var busy = await invoice.PostAsync([saved.InvNo!]).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync();
        }
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var tx = await holder.Database.BeginTransactionAsync())
        {
            await holder.SaCurrRates.Where(x => x.CurrCode == "USD")
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.HomeCurPerUnit, 5d));
            var busy = await invoice.PostAsync([saved.InvNo!]).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await tx.CommitAsync();
        }
        var stale = await invoice.PostAsync([saved.InvNo!]);
        Assert.False(stale.Succeeded);
        Assert.Contains("exchange rate", stale.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await AssertStateAsync(SaInvoiceStatuses.New, 10m, 100m, unchangedEvidence: true);
        await RefreshAsync();

        var injected = false;
        invoice.TestHookAfterStockCore = () =>
        {
            injected = true;
            throw new InvalidOperationException("Injected invoice failure after stock posting");
        };
        try { Assert.False((await invoice.PostAsync([saved.InvNo!])).Succeeded); }
        finally { invoice.TestHookAfterStockCore = null; }
        Assert.True(injected);
        await AssertStateAsync(SaInvoiceStatuses.New, 10m, 100m, unchangedEvidence: true);

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        invoice.TestHookAfterInvoiceStatus = () =>
        {
            reached.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(35)))
                throw new TimeoutException("The Sales invoice FX barrier was not released.");
        };
        var posting = Task.Run(() => invoice.PostAsync([saved.InvNo!]));
        Task? update = null;
        Task? insert = null;
        bool updateWaited = false, insertWaited = false;
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(25));
            update = Task.Run(async () =>
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.SaCurrRates.Where(x => x.CurrCode == "USD" && x.StartDate == today.AddDays(-1))
                    .ExecuteUpdateAsync(x => x.SetProperty(r => r.HomeCurPerUnit, 6d));
            });
            insert = Task.Run(async () =>
            {
                await using var db = await _factory.CreateDbContextAsync();
                db.SaCurrRates.Add(new SaCurrRate
                {
                    CurrCode = "USD", StartDate = today, EndDate = today.AddDays(1),
                    HomeCurPerUnit = 7d, Status = true
                });
                await db.SaveChangesAsync();
            });
            await Task.Delay(TimeSpan.FromSeconds(2));
            updateWaited = !update.IsCompleted;
            insertWaited = !insert.IsCompleted;
        }
        finally { release.Set(); }
        var posted = await posting.WaitAsync(TimeSpan.FromSeconds(30));
        invoice.TestHookAfterInvoiceStatus = null;
        await Task.WhenAll(update!, insert!).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(updateWaited, "Rate updates must wait for invoice posting to commit.");
        Assert.True(insertWaited, "A new rate window must wait for invoice posting to commit.");
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await AssertStateAsync(SaInvoiceStatuses.Posted, 8m, 80m);
        await AssertGrossProfitAsync(200m);

        var rollback = await invoice.RollbackAsync([saved.InvNo!]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await AssertStateAsync(SaInvoiceStatuses.New, 10m, 100m);
        Assert.False((await invoice.PostAsync([saved.InvNo!])).Succeeded);
        await RefreshAsync();
        var duplicates = await Task.WhenAll(invoice.PostAsync([saved.InvNo!]), invoice.PostAsync([saved.InvNo!]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.True(duplicates.Count(x => x.Succeeded) == 1,
            string.Join("; ", duplicates.Select(x => x.ErrorMessage ?? "Succeeded")));
        Assert.Single(duplicates, x => !x.Succeeded);
        await AssertStateAsync(SaInvoiceStatuses.Posted, 8m, 80m);
        await AssertGrossProfitAsync(280m);
    }

    [Fact]
    public async Task Sales_invoice_refuses_post_when_company_base_currency_is_missing()
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
        var invoice = CreateSut();
        var saved = await invoice.SaveNewAsync(Request(qty: 1m, price: 20m, iCode: "SVC1"));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.Companies.SingleAsync(x => x.CompanyCode == "DEMO")).CurrencyCode = null;
            await db.SaveChangesAsync();
        }
        var post = await invoice.PostAsync([saved.InvNo!]);
        Assert.False(post.Succeeded);
        Assert.Contains("base currency", post.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(SaInvoiceStatuses.New, (await verify.SaInvoices.SingleAsync(x => x.InvNo == saved.InvNo)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sales_invoice_post_refuses_inconsistent_local_amount(bool stock)
    {
        int? balId = stock ? await SeedBalLocAsync(10m, FixedToday.AddDays(-5)) : null;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            if (stock)
            {
                await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
                await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, StockCostMethods.MovingAverage);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 10m, 10m);
                await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(
                    db, "A100", 10m, 10m, FixedToday.AddDays(-6), StockCostMethods.MovingAverage);
            }
        }
        var invoice = CreateSut(posting: stock ? InventoryLedgerTestFixture.CreateInventoryPosting(_factory) : null);
        var saved = await invoice.SaveNewAsync(Request(qty: 2m, price: 20m, cust: "CUSTUSD",
            currency: "USD", iCode: stock ? "A100" : "SVC1"));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        if (stock) Assert.True((await ShipAsync(invoice, saved.InvNo!)).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.SaInvoiceDetails.SingleAsync(x => x.InvNo == saved.InvNo);
            line.LocalAmount += 0.01m;
            await db.SaveChangesAsync();
        }
        var result = await invoice.PostAsync([saved.InvNo!]);
        Assert.False(result.Succeeded);
        Assert.Contains("local amount", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(SaInvoiceStatuses.New, (await verify.SaInvoices.SingleAsync(x => x.InvNo == saved.InvNo)).Status);
        Assert.Empty(await verify.SaDocApplications.Where(x => x.TargetDocId == saved.InvNo).ToListAsync());
        if (stock)
        {
            Assert.Equal(10m, (await verify.IvBalLocs.SingleAsync(x => x.Id == balId)).StdQty);
            var state = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sales_invoice_rate_change_allows_rollback_and_requires_refresh_before_repost(bool stock)
    {
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow,
            TimeZoneInfo.FindSystemTimeZoneById(CurrentDateService.DefaultTimeZoneId)).Date;
        int? balId = stock ? await SeedBalLocAsync(10m, today.AddDays(-5)) : null;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            db.SaCurrRates.RemoveRange(await db.SaCurrRates.Where(x => x.CurrCode == "USD").ToListAsync());
            db.SaCurrRates.Add(new SaCurrRate
            {
                CurrCode = "USD", StartDate = today.AddDays(-1), EndDate = today.AddDays(10),
                HomeCurPerUnit = 4.5d, Status = true
            });
            await db.SaveChangesAsync();
            if (stock)
            {
                await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
                await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, StockCostMethods.MovingAverage);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 10m, 10m);
                await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(
                    db, "A100", 10m, 10m, today.AddDays(-6), StockCostMethods.MovingAverage);
            }
        }
        var invoice = CreateSut(posting: stock ? InventoryLedgerTestFixture.CreateInventoryPosting(_factory) : null,
            currentDate: new FixedCurrentDateService(today));
        var request = Request(qty: 2m, price: 20m, cust: "CUSTUSD", date: today,
            currency: "USD", iCode: stock ? "A100" : "SVC1");
        var saved = await invoice.SaveNewAsync(request);
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        if (stock) Assert.True((await ShipAsync(invoice, saved.InvNo!)).Succeeded);

        async Task AssertStateAsync(string status, decimal rate, decimal qty, decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var document = await db.SaInvoices.SingleAsync(x => x.InvNo == saved.InvNo);
            Assert.Equal((status, rate), (document.Status, document.CurrRate));
            if (stock)
            {
                Assert.Equal(qty, (await db.IvBalLocs.SingleAsync(x => x.Id == balId)).StdQty);
                var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
                Assert.Equal((qty, value), (state.OnHandBaseQty, state.InventoryValue));
            }
            else
            {
                Assert.Empty(await db.IvTrxBatches.ToListAsync());
                Assert.Empty(await db.StockPostings.ToListAsync());
            }
        }

        var post = await invoice.PostAsync([saved.InvNo!]);
        Assert.True(post.Succeeded, post.ErrorMessage);
        await AssertStateAsync(SaInvoiceStatuses.Posted, 4.5m, 8m, 80m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.SaCurrRates.SingleAsync(x => x.CurrCode == "USD")).HomeCurPerUnit = 5d;
            await db.SaveChangesAsync();
        }
        var rollback = await invoice.RollbackAsync([saved.InvNo!]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await AssertStateAsync(SaInvoiceStatuses.New, 4.5m, 10m, 100m);
        var stale = await invoice.PostAsync([saved.InvNo!]);
        Assert.False(stale.Succeeded);
        Assert.Contains("exchange rate", stale.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await AssertStateAsync(SaInvoiceStatuses.New, 4.5m, 10m, 100m);
        var updated = await UpdateDocAsync(invoice, saved.InvNo!, request);
        Assert.True(updated.Succeeded, updated.ErrorMessage);
        Assert.Equal(5m, updated.Document!.CurrRate);
        var repost = await invoice.PostAsync([saved.InvNo!]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await AssertStateAsync(SaInvoiceStatuses.Posted, 5m, 8m, 80m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Direct_stock_invoice_post_rollback_repost_reconciles_stock_and_cost(bool mixed)
    {
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow,
            TimeZoneInfo.FindSystemTimeZoneById(CurrentDateService.DefaultTimeZoneId)).Date;
        var balId = await SeedBalLocAsync(10m, today.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, StockCostMethods.MovingAverage);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 10m, 10m);
            await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(
                db, "A100", 10m, 10m, today.AddDays(-6), StockCostMethods.MovingAverage);
        }
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: false),
            currentDate: new FixedCurrentDateService(today));
        var request = Request(qty: 2m, price: 20m, date: today);
        if (mixed) request.Lines = [Line("A100", 2m, 20m), Line("SVC1", 1m, 10m)];
        var saved = await invoice.SaveNewAsync(request);
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.True((await ShipAsync(invoice, saved.InvNo!)).Succeeded);

        async Task AssertStateAsync(string status, decimal qty, decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(status, (await db.SaInvoices.SingleAsync(x => x.InvNo == saved.InvNo)).Status);
            Assert.Equal(qty, (await db.IvBalLocs.SingleAsync(x => x.Id == balId)).StdQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((qty, value), (state.OnHandBaseQty, state.InventoryValue));
        }
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var post = await invoice.PostAsync([saved.InvNo!]);
            Assert.True(post.Succeeded, post.ErrorMessage);
            await AssertStateAsync(SaInvoiceStatuses.Posted, 8m, 80m);
            Assert.False((await invoice.PostAsync([saved.InvNo!])).Succeeded);
            var rollback = await invoice.RollbackAsync([saved.InvNo!]);
            Assert.True(rollback.Succeeded, rollback.ErrorMessage);
            await AssertStateAsync(SaInvoiceStatuses.New, 10m, 100m);
        }
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_direct_stock_invoice_waits_for_branch_before_source_locks()
    {
        await PrepareSqlReceiptFixtureAsync();
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow,
            TimeZoneInfo.FindSystemTimeZoneById(CurrentDateService.DefaultTimeZoneId)).Date;
        var periodFrom = new DateTime(today.Year, today.Month, 1);
        var balId = await SeedBalLocAsync(10m, today.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, StockCostMethods.MovingAverage);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 10m, 10m);
            await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(
                db, "A100", 10m, 10m, today.AddDays(-6), StockCostMethods.MovingAverage);
        }
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: false);
        var invoice = CreateSut(posting: posting, currentDate: new FixedCurrentDateService(today));
        var saved = await invoice.SaveNewAsync(Request(qty: 2m, price: 20m, date: today));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var shipment = await ShipAsync(invoice, saved.InvNo!);
        Assert.True(shipment.Succeeded, shipment.ErrorMessage);

        async Task AssertStateAsync(string status, decimal qty, decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(status, (await db.SaInvoices.SingleAsync(x => x.InvNo == saved.InvNo)).Status);
            Assert.Equal(qty, (await db.IvBalLocs.SingleAsync(x => x.Id == balId)).StdQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((qty, value), (state.OnHandBaseQty, state.InventoryValue));
        }

        async Task RunWhileBranchHeldAsync(string invNo, bool post)
        {
            await using var holder = await _factory.CreateDbContextAsync();
            await using var holderTx = await holder.Database.BeginTransactionAsync();
            await new BranchStockTransactionLock().AcquireAsync(holder, "DEMO", "HQ");
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            invoice.TestHookAfterStandalonePreflight = () => reached.TrySetResult();
            var operation = Task.Run(() => post
                ? invoice.PostAsync([invNo])
                : invoice.RollbackAsync([invNo]));
            var invoiceAvailable = true;
            var waiting = false;
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                for (var attempt = 0; attempt < 15; attempt++)
                {
                    await using var probe = await _factory.CreateDbContextAsync();
                    await using var probeTx = await probe.Database.BeginTransactionAsync();
                    try
                    {
                        _ = await probe.SaInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT)
                            WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND InvNo = {invNo}")
                            .AsNoTracking().ToArrayAsync();
                    }
                    catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 1222)
                    {
                        invoiceAvailable = false;
                    }
                    finally { await probeTx.RollbackAsync(); }
                    if (!invoiceAvailable) break;
                    await Task.Delay(200);
                }
                waiting = !operation.IsCompleted;
            }
            finally
            {
                invoice.TestHookAfterStandalonePreflight = null;
                await holderTx.RollbackAsync();
            }
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(waiting, "The direct stock invoice should wait for the branch lock.");
            Assert.True(invoiceAvailable, "An invoice waiting for the branch lock must not already hold its source invoice row.");
            Assert.True(result.Succeeded, result.ErrorMessage);
        }

        async Task AssertSourceBusyAsync(string source, bool post)
        {
            await using var holder = await _factory.CreateDbContextAsync();
            await using var holderTx = await holder.Database.BeginTransactionAsync();
            if (source == "invoice")
                _ = await holder.SaInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK)
                    WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND InvNo = {saved.InvNo!}").AsNoTracking().ToArrayAsync();
            else if (source == "shipment")
                _ = await holder.IvTrxBatches.FromSqlInterpolated($@"SELECT * FROM dbo.IvTrxBatch WITH (UPDLOCK, HOLDLOCK)
                    WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND TrxType = {IvTrxTypes.SalesOut} AND RefNo = {saved.InvNo!}").AsNoTracking().ToArrayAsync();
            else
                _ = await holder.IvBalLocs.FromSqlInterpolated($@"SELECT * FROM dbo.IvBalLoc WITH (UPDLOCK, HOLDLOCK)
                    WHERE ID = {balId}").AsNoTracking().ToArrayAsync();
            var operation = post ? invoice.PostAsync([saved.InvNo!]) : invoice.RollbackAsync([saved.InvNo!]);
            bool returned;
            try { returned = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(8))) == operation; }
            finally { await holderTx.RollbackAsync(); }
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returned, $"A busy {source} must fail without waiting while the branch lock is held.");
            Assert.False(result.Succeeded);
            Assert.Contains("busy", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await AssertStateAsync(post ? SaInvoiceStatuses.New : SaInvoiceStatuses.Posted,
                post ? 10m : 8m, post ? 100m : 80m);
        }

        async Task AssertClosedPeriodRaceAsync(bool post)
        {
            await using var holder = await _factory.CreateDbContextAsync();
            await using var holderTx = await holder.Database.BeginTransactionAsync();
            await new BranchStockTransactionLock().AcquireAsync(holder, "DEMO", "HQ");
            var period = await holder.IvPeriodCloseHdrs.SingleOrDefaultAsync();
            if (period is null)
            {
                period = new IvPeriodCloseHdr
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", PeriodFrom = periodFrom,
                    PeriodTo = periodFrom.AddMonths(1).AddDays(-1), Status = IvPeriodCloseStatuses.Closed
                };
                holder.IvPeriodCloseHdrs.Add(period);
            }
            else period.Status = IvPeriodCloseStatuses.Closed;
            await holder.SaveChangesAsync();
            var operation = post ? invoice.PostAsync([saved.InvNo!]) : invoice.RollbackAsync([saved.InvNo!]);
            await Task.Delay(500);
            var waiting = !operation.IsCompleted;
            await holderTx.CommitAsync();
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(waiting, "The invoice must wait for the period-close branch lock.");
            Assert.False(result.Succeeded);
            Assert.Contains("closed", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await AssertStateAsync(post ? SaInvoiceStatuses.New : SaInvoiceStatuses.Posted,
                post ? 10m : 8m, post ? 100m : 80m);
            await using var reopen = await _factory.CreateDbContextAsync();
            (await reopen.IvPeriodCloseHdrs.SingleAsync()).Status = IvPeriodCloseStatuses.Reopened;
            await reopen.SaveChangesAsync();
        }

        await RunWhileBranchHeldAsync(saved.InvNo!, post: true);
        await AssertStateAsync(SaInvoiceStatuses.Posted, 8m, 80m);
        await RunWhileBranchHeldAsync(saved.InvNo!, post: false);
        await AssertStateAsync(SaInvoiceStatuses.New, 10m, 100m);
        foreach (var source in new[] { "invoice", "shipment", "balance" })
            await AssertSourceBusyAsync(source, post: true);
        await AssertClosedPeriodRaceAsync(post: true);

        int postingsBefore, historiesBefore;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            postingsBefore = await db.StockPostings.CountAsync();
            historiesBefore = await db.IvTrxHistories.CountAsync();
        }
        invoice.TestHookAfterStockCore = () => throw new InvalidOperationException("Injected invoice post failure");
        try { Assert.False((await invoice.PostAsync([saved.InvNo!])).Succeeded); }
        finally { invoice.TestHookAfterStockCore = null; }
        await AssertStateAsync(SaInvoiceStatuses.New, 10m, 100m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(postingsBefore, await db.StockPostings.CountAsync());
            Assert.Equal(historiesBefore, await db.IvTrxHistories.CountAsync());
        }
        var competingPosts = await Task.WhenAll(invoice.PostAsync([saved.InvNo!]), invoice.PostAsync([saved.InvNo!]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.True(competingPosts.Count(x => x.Succeeded) == 1,
            string.Join("; ", competingPosts.Select(x => x.ErrorMessage ?? "Succeeded")));
        Assert.Single(competingPosts, x => !x.Succeeded);
        await AssertStateAsync(SaInvoiceStatuses.Posted, 8m, 80m);
        foreach (var source in new[] { "invoice", "shipment", "balance" })
            await AssertSourceBusyAsync(source, post: false);
        await AssertClosedPeriodRaceAsync(post: false);
        var competingRollbacks = await Task.WhenAll(invoice.RollbackAsync([saved.InvNo!]), invoice.RollbackAsync([saved.InvNo!]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.True(competingRollbacks.Count(x => x.Succeeded) == 1,
            string.Join("; ", competingRollbacks.Select(x => x.ErrorMessage ?? "Succeeded")));
        Assert.Single(competingRollbacks, x => !x.Succeeded);
        await AssertStateAsync(SaInvoiceStatuses.New, 10m, 100m);

        var mixedRequest = Request(qty: 2m, price: 20m, date: today);
        mixedRequest.Lines = [Line("A100", 2m, 20m), Line("SVC1", 1m, 10m)];
        var mixed = await invoice.SaveNewAsync(mixedRequest);
        Assert.True(mixed.Succeeded, mixed.ErrorMessage);
        Assert.True((await ShipAsync(invoice, mixed.InvNo!)).Succeeded);
        await RunWhileBranchHeldAsync(mixed.InvNo!, post: true);
        await RunWhileBranchHeldAsync(mixed.InvNo!, post: false);
        await using (var final = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(SaInvoiceStatuses.New, (await final.SaInvoices.SingleAsync(x => x.InvNo == mixed.InvNo)).Status);
            var finalState = await final.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((10m, 100m), (finalState.OnHandBaseQty, finalState.InventoryValue));
        }

        const string soNo = "SO-DIRECT-STOCK";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaSos.Add(new SaSo
            {
                CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1,
                IsCurrent = true, LastCustRel = 1, SoDate = today, Status = SaSoStatuses.New,
                CustCode = "CUST01", Currency = "MYR", CurrRate = 1m, PayCode = "NET30", LocationCode = "SITE",
                Details = [new SaSoDetail
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1, Line = 1,
                    ICode = "A100", IDesc = "Item A", OrderQty = 10m, BalanceQty = 10m,
                    StdQty = 10m, StdPsize = 1m, StdUom = "EA", SellingUom = "EA",
                    UnitPrice = 20m, Warehouse = "MAIN", StockControl = true
                }]
            });
            await db.SaveChangesAsync();
        }
        var soRequest = Request(qty: 2m, price: 20m, date: today);
        soRequest.Lines = [new SaInvoiceLineRequest
        {
            ICode = "A100", Qty = 2m, UnitPrice = 20m, FrWarehouse = "MAIN", SoNo = soNo, SoLine = 1, CustRel = 1
        }];
        var soInvoice = await invoice.SaveNewAsync(soRequest);
        Assert.True(soInvoice.Succeeded, soInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, soInvoice.InvNo!)).Succeeded);
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var holderTx = await holder.Database.BeginTransactionAsync())
        {
            _ = await holder.SaSos.FromSqlInterpolated($@"SELECT * FROM dbo.SaSO WITH (UPDLOCK, HOLDLOCK)
                WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND SONo = {soNo}").AsNoTracking().ToArrayAsync();
            var operation = invoice.PostAsync([soInvoice.InvNo!]);
            bool returned;
            try { returned = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(8))) == operation; }
            finally { await holderTx.RollbackAsync(); }
            var busy = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returned, "A busy source sales order must fail without waiting.");
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        await RunWhileBranchHeldAsync(soInvoice.InvNo!, post: true);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(2m, (await db.SaSoDetails.SingleAsync(x => x.SoNo == soNo)).InvoicedQty);
            Assert.Single(await db.SaDocApplications.Where(x => x.TargetDocId == soInvoice.InvNo).ToListAsync());
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((8m, 80m), (state.OnHandBaseQty, state.InventoryValue));
        }
        await RunWhileBranchHeldAsync(soInvoice.InvNo!, post: false);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(0m, (await db.SaSoDetails.SingleAsync(x => x.SoNo == soNo)).InvoicedQty);
            Assert.Empty(await db.SaDocApplications.Where(x => x.TargetDocId == soInvoice.InvNo).ToListAsync());
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        }
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_standalone_service_invoice_serializes_with_period_close()
    {
        await PrepareSqlReceiptFixtureAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, StockCostMethods.MovingAverage);
            await db.SaveChangesAsync();
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = Access().Object;
        var sut = CreateSut();
        var saved = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access), NullLogger<IvPeriodCloseService>.Instance);
        var september = new DateTime(2026, 9, 1);

        async Task AssertStateAsync(string status)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(status, (await db.SaInvoices.SingleAsync(i => i.InvNo == saved.InvNo)).Status);
            Assert.Empty(await db.StockPostings.ToListAsync());
            Assert.Empty(await db.StockValuationFacts.ToListAsync());
            Assert.Empty(await db.IvTrxHistories.ToListAsync());
            Assert.Empty(await db.SaDocApplications.ToListAsync());
        }
        async Task ReopenAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == september);
            var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify invoice close"
            });
            Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        }
        async Task CloseWhileInvoiceWaitsAsync(bool postingInvoice)
        {
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeTask = Task.Run(async () =>
            {
                using var observe = BranchStockTransactionLock.Observe(_ =>
                {
                    acquired.TrySetResult();
                    if (!release.Task.Wait(TimeSpan.FromSeconds(30)))
                        throw new TimeoutException("The invoice period-close test was not released.");
                });
                return await close.CloseAsync(new IvPeriodCloseRequest
                {
                    PeriodFrom = september, PeriodTo = september.AddMonths(1).AddDays(-1)
                });
            });
            Task<SaInvoiceOperationResult>? invoiceTask = null;
            var waited = false;
            try
            {
                await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
                invoiceTask = postingInvoice ? sut.PostAsync([saved.InvNo!]) : sut.RollbackAsync([saved.InvNo!]);
                await Task.Delay(500);
                waited = !invoiceTask.IsCompleted;
            }
            finally
            {
                release.TrySetResult();
            }
            var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(closed.Succeeded, closed.ErrorMessage);
            Assert.NotNull(invoiceTask);
            var result = await invoiceTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(waited, "The standalone invoice must wait for an in-progress close.");
            Assert.False(result.Succeeded);
            Assert.Contains("closed", result.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
            await AssertStateAsync(postingInvoice ? "NEW" : "POSTED");
        }
        async Task AssertFailureAtomicAsync(bool postingInvoice)
        {
            await using (var db = await _factory.CreateDbContextAsync())
            {
                if (postingInvoice)
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE [SaInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectStandaloneInvoiceState] CHECK ([Status] <> N'POSTED')");
                else
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE [SaInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectStandaloneInvoiceState] CHECK ([Status] <> N'NEW')");
            }
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = postingInvoice ? await sut.PostAsync([saved.InvNo!]) : await sut.RollbackAsync([saved.InvNo!]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "The injected invoice failure must abort the transaction.");
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [SaInvoice] DROP CONSTRAINT [TestRejectStandaloneInvoiceState]");
            }
            await AssertStateAsync(postingInvoice ? "NEW" : "POSTED");
        }
        async Task AssertBusyInvoiceRefusedAsync()
        {
            await using var holder = await _factory.CreateDbContextAsync();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await using var command = holder.Database.GetDbConnection().CreateCommand();
            command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = "SELECT InvNo FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND InvNo = @invoice";
            foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", saved.InvNo!) })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            Assert.NotNull(await command.ExecuteScalarAsync());
            var operation = sut.PostAsync([saved.InvNo!]);
            var returnedWhileLocked = false;
            try
            {
                returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation;
            }
            finally
            {
                await transaction.RollbackAsync();
            }
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returnedWhileLocked);
            Assert.False(result.Succeeded);
            Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await AssertStateAsync("NEW");
        }
        async Task AssertChangedInvoiceShapeRefusedAsync()
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            sut.TestHookAfterStandalonePreflight = () =>
            {
                reached.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("The invoice source-change test was not released.");
            };
            var operation = Task.Run(() => sut.PostAsync([saved.InvNo!]));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await db.SaInvoiceDetails.Where(d => d.InvNo == saved.InvNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.StockControl, true)));
            }
            finally
            {
                release.Set();
            }
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            sut.TestHookAfterStandalonePreflight = null;
            Assert.False(result.Succeeded);
            Assert.Contains("changed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await using (var db = await _factory.CreateDbContextAsync())
                Assert.Equal(1, await db.SaInvoiceDetails.Where(d => d.InvNo == saved.InvNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.StockControl, false)));
            await AssertStateAsync("NEW");
        }

        await CloseWhileInvoiceWaitsAsync(postingInvoice: true);
        await ReopenAsync();
        await AssertChangedInvoiceShapeRefusedAsync();
        await AssertBusyInvoiceRefusedAsync();
        await AssertFailureAtomicAsync(postingInvoice: true);
        var posts = await Task.WhenAll(sut.PostAsync([saved.InvNo!]), sut.PostAsync([saved.InvNo!])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, p => p.Succeeded);
        Assert.Single(posts, p => !p.Succeeded);
        await AssertStateAsync("POSTED");
        await CloseWhileInvoiceWaitsAsync(postingInvoice: false);
        await ReopenAsync();
        await AssertFailureAtomicAsync(postingInvoice: false);
        var rollbacks = await Task.WhenAll(sut.RollbackAsync([saved.InvNo!]), sut.RollbackAsync([saved.InvNo!])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, r => r.Succeeded);
        Assert.Single(rollbacks, r => !r.Succeeded);
        await AssertStateAsync("NEW");
    }

    [Fact]
    public async Task Delivery_order_rollback_is_blocked_by_posted_linked_invoice_and_allowed_after_invoice_rollback()
    {
        await ExerciseDeliveryOrderInvoiceBlockerAsync(checkSqlBusy: false);
    }

    [Fact]
    public async Task Non_stock_delivery_order_rollback_is_blocked_in_closed_period()
    {
        await ExerciseNonStockDeliveryOrderPeriodCloseAsync(checkSqlRace: false);
    }

    [Fact]
    public async Task Delivery_force_close_preserves_partial_invoice_and_stock_across_close_and_reopen()
    {
        await ExerciseDeliveryForceCloseAsync(checkSqlRace: false, failure: null);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_delivery_force_close_serializes_with_close_and_invoice()
    {
        var failure = new FailAfterDeliveryForceCloseSave();
        await PrepareSqlReceiptFixtureAsync(failure);
        await ExerciseDeliveryForceCloseAsync(checkSqlRace: true, failure);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_delivery_shipment_rebuild_serializes_with_period_close()
    {
        await PrepareSqlReceiptFixtureAsync();
        const string soNo = "SO-SHIP-CLOSE";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, StockCostMethods.MovingAverage);
            db.SaSos.Add(new SaSo
            {
                CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1,
                IsCurrent = true, LastCustRel = 1, SoDate = FixedToday, Status = SaSoStatuses.New,
                CustCode = "CUST01", Currency = "MYR", CurrRate = 1m, PayCode = "NET30", LocationCode = "SITE",
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                Details = [new SaSoDetail
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1, Line = 1,
                    ICode = "A100", IDesc = "Item A", OrderQty = 10m, BalanceQty = 10m,
                    StdQty = 10m, StdPsize = 1m, StdUom = "EA", SellingUom = "EA",
                    UnitPrice = 30m, Warehouse = "MAIN", StockControl = true
                }]
            });
            await db.SaveChangesAsync();
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var receiptDraft = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1),
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "PERIOD_TEST"
            }]
        });
        Assert.True(receiptDraft.Succeeded, receiptDraft.ErrorMessage);
        Assert.True((await receipt.PostAsync([receiptDraft.BatchNo])).Succeeded);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = Access().Object;
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: false);
        var doRepo = new SaDoRepository();
        var soRepo = new SaSoRepository();
        var postingRepo = new IvStockPostingRepository();
        var delivery = new SaDoService(_factory, tenant, access,
            new FakeDoDocumentNumberingService(), new FixedCurrentDateService(FixedToday),
            doRepo, new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
            posting, new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
            soRepo, new SaDocApplicationService(soRepo, doRepo),
            new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
        var draft = await delivery.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
            Lines = [new SaDoLineRequest
            {
                ICode = "A100", Qty = 4m, UnitPrice = 30m, FrWarehouse = "MAIN",
                SoNo = soNo, SoLine = 1, CustRel = 1
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access), NullLogger<IvPeriodCloseService>.Instance);
        var september = new DateTime(2026, 9, 1);

        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeTask = Task.Run(async () =>
        {
            using var observe = BranchStockTransactionLock.Observe(_ =>
            {
                acquired.TrySetResult();
                if (!release.Task.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("The shipment rebuild close test was not released.");
            });
            return await close.CloseAsync(new IvPeriodCloseRequest
            {
                PeriodFrom = september, PeriodTo = september.AddMonths(1).AddDays(-1)
            });
        });
        Task<SaDoOperationResult>? shipTask = null;
        var waited = false;
        try
        {
            await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var document = (await delivery.GetAsync(draft.DoNo!)).Document!;
            shipTask = delivery.AddShipmentAsync(draft.DoNo!, false, document.RowVersion);
            await Task.Delay(1000);
            waited = !shipTask.IsCompleted;
        }
        finally
        {
            release.TrySetResult();
        }
        var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        var ship = await shipTask!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(waited, "Shipment rebuild must wait for the close transaction's branch lock.");
        Assert.False(ship.Succeeded);
        Assert.Contains("closed", ship.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            var stranded = await verify.IvTrxBatches.AsNoTracking()
                .Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ"
                    && x.TrxType == IvTrxTypes.SalesOut && x.BatchStatus == IvBatchStatuses.New
                    && x.TrxDtTime >= september && x.TrxDtTime < september.AddMonths(1))
                .Select(x => x.BatchNo).ToArrayAsync();
            Assert.Empty(stranded);
        }
    }

    private sealed class FailAfterDeliveryForceCloseSave : SaveChangesInterceptor
    {
        private int _armed;
        public void Arm() => Interlocked.Exchange(ref _armed, 1);
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
                throw new InvalidOperationException("Injected delivery force-close save failure");
            return ValueTask.FromResult(result);
        }
    }

    private async Task ExerciseDeliveryForceCloseAsync(bool checkSqlRace, FailAfterDeliveryForceCloseSave? failure)
    {
        const string soNo = "SO-FORCE-CLOSE";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, StockCostMethods.MovingAverage);
            db.SaSos.Add(new SaSo
            {
                CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1,
                IsCurrent = true, LastCustRel = 1, SoDate = FixedToday, Status = SaSoStatuses.New,
                CustCode = "CUST01", Currency = "MYR", CurrRate = 1m, PayCode = "NET30", LocationCode = "SITE",
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                Details = [new SaSoDetail
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1, Line = 1,
                    ICode = "A100", IDesc = "Item A", OrderQty = 10m, BalanceQty = 10m,
                    StdQty = 10m, StdPsize = 1m, StdUom = "EA", SellingUom = "EA",
                    UnitPrice = 30m, Warehouse = "MAIN", StockControl = true
                }]
            });
            await db.SaveChangesAsync();
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var receiptDraft = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1),
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "PERIOD_TEST"
            }]
        });
        Assert.True(receiptDraft.Succeeded, receiptDraft.ErrorMessage);
        var receiptPost = await receipt.PostAsync([receiptDraft.BatchNo]);
        Assert.True(receiptPost.Succeeded, receiptPost.ErrorMessage);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = Access().Object;
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: false);
        var doRepo = new SaDoRepository();
        var soRepo = new SaSoRepository();
        var postingRepo = new IvStockPostingRepository();
        var delivery = new SaDoService(_factory, tenant, access,
            new FakeDoDocumentNumberingService(), new FixedCurrentDateService(FixedToday),
            doRepo, new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
            posting, new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
            soRepo, new SaDocApplicationService(soRepo, doRepo),
            new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
        var draft = await delivery.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
            Lines = [new SaDoLineRequest
            {
                ICode = "A100", Qty = 4m, UnitPrice = 30m, FrWarehouse = "MAIN",
                SoNo = soNo, SoLine = 1, CustRel = 1
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        async Task<SaDoKeyedRequest> KeyAsync()
        {
            var document = (await delivery.GetAsync(draft.DoNo!)).Document!;
            return new SaDoKeyedRequest { DoNo = document.DoNo, RowVersion = document.RowVersion };
        }
        Assert.True((await delivery.AddShipmentAsync(draft.DoNo!, false, (await KeyAsync()).RowVersion)).Succeeded);
        var deliveryPost = await delivery.PostAsync([await KeyAsync()]);
        Assert.True(deliveryPost.Succeeded, deliveryPost.ErrorMessage);

        var invoice = CreateSut(posting: posting);
        async Task<string> NewInvoiceAsync()
        {
            var saved = await invoice.SaveNewAsync(new SaInvoiceSaveRequest
            {
                InvDate = FixedToday, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1",
                Lines = [new SaInvoiceLineRequest
                {
                    ICode = "A100", Qty = 2m, UnitPrice = 30m, FrWarehouse = "MAIN",
                    LinkDo = true, DoNo = draft.DoNo, DoLine = 1
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            return saved.InvNo!;
        }
        var firstInvoice = await NewInvoiceAsync();
        var invoicePost = await invoice.PostAsync([firstInvoice]);
        Assert.True(invoicePost.Succeeded, invoicePost.ErrorMessage);

        int originalFacts, originalPostings, originalHistories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            originalFacts = await db.StockValuationFacts.CountAsync();
            originalPostings = await db.StockPostings.CountAsync();
            originalHistories = await db.IvTrxHistories.CountAsync();
        }
        async Task AssertStateAsync(bool forceClosed, decimal invoiced)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(forceClosed ? SaDoStatuses.Closed : SaDoStatuses.Posted,
                (await db.SaDos.SingleAsync(d => d.DoNo == draft.DoNo)).Status);
            var line = await db.SaSoDetails.SingleAsync(d => d.SoNo == soNo && d.Line == 1);
            Assert.Equal((4m, invoiced, forceClosed ? 4m - invoiced : 0m, 6m),
                (line.DeliveredQty, line.InvoicedQty, line.WrittenOffQty, line.BalanceQty));
            var batch = await db.IvTrxBatches.SingleAsync(b => b.TrxType == IvTrxTypes.SalesOut
                && b.RefNo == SaDoSpRefs.ToRefNo(draft.DoNo!));
            Assert.Equal(forceClosed, batch.ForceCloseDate != null);
            Assert.Equal(IvBatchStatuses.Posted, batch.BatchStatus);
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((6m, 60m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(6m, await db.IvBalLocs.Where(b => b.ICode == "A100").SumAsync(b => b.StdQty));
            Assert.Equal(originalFacts, await db.StockValuationFacts.CountAsync());
            Assert.Equal(originalPostings, await db.StockPostings.CountAsync());
            Assert.Equal(originalHistories, await db.IvTrxHistories.CountAsync());
            var cogs = await new StockValuationQueryService(_factory, tenant).GetInvoiceCogsAsync(firstInvoice);
            Assert.True(cogs.IsFullyResolved);
            Assert.Equal(20m, cogs.TotalCogs);
        }
        await AssertStateAsync(forceClosed: false, invoiced: 2m);

        var september = new DateTime(2026, 9, 1);
        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access), NullLogger<IvPeriodCloseService>.Instance);
        var key = await KeyAsync();
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeTask = Task.Run(async () =>
        {
            using var observe = checkSqlRace ? BranchStockTransactionLock.Observe(_ =>
            {
                acquired.TrySetResult();
                if (!release.Task.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("The force-close period test was not released.");
            }) : null;
            return await close.CloseAsync(new IvPeriodCloseRequest
            {
                PeriodFrom = september, PeriodTo = september.AddMonths(1).AddDays(-1)
            });
        });
        Task<SaDoOperationResult>? blockedTask = null;
        var waited = false;
        if (checkSqlRace)
        {
            try
            {
                await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
                blockedTask = delivery.ForceCloseAsync([key]);
                await Task.Delay(500);
                waited = !blockedTask.IsCompleted;
            }
            finally { release.TrySetResult(); }
        }
        var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        blockedTask ??= delivery.ForceCloseAsync([key]);
        var blocked = await blockedTask.WaitAsync(TimeSpan.FromSeconds(30));
        if (checkSqlRace) Assert.True(waited, "Force-close must wait for an in-progress month-end close.");
        Assert.False(blocked.Succeeded);
        Assert.Contains("closed", blocked.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await AssertStateAsync(forceClosed: false, invoiced: 2m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var snapshot = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == 1);
            var snapshotLine = Assert.Single(snapshot.Lines, l => l.ItemCode == "A100");
            Assert.Equal((6m, 60m), (snapshotLine.ClosingQty, snapshotLine.ClosingValue));
        }
        var list = await close.ListAsync();
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == september);
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify delivery force-close"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);

        if (checkSqlRace)
        {
            foreach (var source in new[] { "delivery", "order", "allocation", "batch" })
            {
                key = await KeyAsync();
                await using var holder = await _factory.CreateDbContextAsync();
                await using var holderTx = await holder.Database.BeginTransactionAsync();
                switch (source)
                {
                    case "delivery":
                        await holder.SaDos.FromSqlInterpolated($@"SELECT * FROM dbo.SaDO WITH (UPDLOCK, HOLDLOCK)
                            WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND DONo = {draft.DoNo!}").AsNoTracking().ToArrayAsync();
                        break;
                    case "order":
                        await holder.SaSos.FromSqlInterpolated($@"SELECT * FROM dbo.SaSO WITH (UPDLOCK, HOLDLOCK)
                            WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND SONo = {soNo}").AsNoTracking().ToArrayAsync();
                        break;
                    case "allocation":
                        await holder.SaDocApplications.FromSqlInterpolated($@"SELECT * FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK)
                            WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"}
                                AND SourceDocType = {SaDocTypes.Do} AND SourceDocId = {draft.DoNo!}").AsNoTracking().ToArrayAsync();
                        break;
                    case "batch":
                        var doRef = SaDoSpRefs.ToRefNo(draft.DoNo!);
                        await holder.IvTrxBatches.FromSqlInterpolated($@"SELECT * FROM dbo.IvTrxBatch WITH (UPDLOCK, HOLDLOCK)
                            WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"}
                                AND TrxType = {IvTrxTypes.SalesOut} AND RefNo = {doRef}").AsNoTracking().ToArrayAsync();
                        break;
                }
                var busyTask = delivery.ForceCloseAsync([key]);
                var returnedWhileLocked = false;
                try { returnedWhileLocked = await Task.WhenAny(busyTask, Task.Delay(TimeSpan.FromSeconds(10))) == busyTask; }
                finally { await holderTx.RollbackAsync(); }
                var busy = await busyTask.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(returnedWhileLocked, $"Force-close waited while {source} was locked.");
                Assert.False(busy.Succeeded);
                Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await AssertStateAsync(forceClosed: false, invoiced: 2m);
            }

            failure!.Arm();
            var injected = await delivery.ForceCloseAsync([await KeyAsync()]);
            Assert.False(injected.Succeeded);
            await AssertStateAsync(forceClosed: false, invoiced: 2m);
        }

        if (checkSqlRace)
        {
            var secondInvoice = await NewInvoiceAsync();
            var concurrentKey = await KeyAsync();
            var forceTask = delivery.ForceCloseAsync([concurrentKey]);
            var postTask = invoice.PostAsync([secondInvoice]);
            await Task.WhenAll(forceTask, postTask).WaitAsync(TimeSpan.FromSeconds(45));
            var force = await forceTask;
            var secondPost = await postTask;
            Assert.True(force.Succeeded || secondPost.Succeeded,
                $"Neither operation made progress: force-close {force.ErrorMessage}; invoice {secondPost.ErrorMessage}");
            var billed = secondPost.Succeeded ? 4m : 2m;
            await AssertStateAsync(force.Succeeded, billed);
            if (secondPost.Succeeded)
            {
                var secondCogs = await new StockValuationQueryService(_factory, tenant).GetInvoiceCogsAsync(secondInvoice);
                Assert.True(secondCogs.IsFullyResolved);
                Assert.Equal(20m, secondCogs.TotalCogs);
            }
            if (!force.Succeeded)
            {
                var retry = await delivery.ForceCloseAsync([await KeyAsync()]);
                Assert.True(retry.Succeeded, retry.ErrorMessage);
            }
            await AssertStateAsync(forceClosed: true, invoiced: billed);
        }
        else
        {
            var force = await delivery.ForceCloseAsync([await KeyAsync()]);
            Assert.True(force.Succeeded, force.ErrorMessage);
            await AssertStateAsync(forceClosed: true, invoiced: 2m);
        }
        var repeated = await delivery.ForceCloseAsync([await KeyAsync()]);
        Assert.False(repeated.Succeeded);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_delivery_order_rollback_blocks_linked_invoice_and_serializes_with_close()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseNonStockDeliveryOrderPeriodCloseAsync(checkSqlRace: true);
        await ExerciseDeliveryOrderInvoiceBlockerAsync(checkSqlBusy: true);
    }

    private async Task ExerciseDeliveryOrderInvoiceBlockerAsync(bool checkSqlBusy)
    {
        var today = DateTime.UtcNow.Date;
        await SeedBalLocAsync(10m, today.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, StockCostMethods.MovingAverage);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 10m, 10m, StockCostMethods.MovingAverage);
            await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(
                db, "A100", 10m, 10m, today.AddDays(-10), StockCostMethods.MovingAverage);
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = Access().Object;
        var doRepo = new SaDoRepository();
        var soRepo = new SaSoRepository();
        var postingRepo = new IvStockPostingRepository();
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: false);
        var delivery = new SaDoService(_factory, tenant, access,
            new FakeDoDocumentNumberingService(), new FixedCurrentDateService(today),
            doRepo, new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
            posting, new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
            soRepo, new SaDocApplicationService(soRepo, doRepo),
            new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
        var invoices = CreateSut(posting: posting, currentDate: new FixedCurrentDateService(today));

        var doDraft = await delivery.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = today, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
            Lines = [new SaDoLineRequest { ICode = "A100", Qty = 4m, UnitPrice = 20m, FrWarehouse = "MAIN" }]
        });
        Assert.True(doDraft.Succeeded, doDraft.ErrorMessage);
        async Task<SaDoKeyedRequest> DoKeyAsync()
        {
            var doc = (await delivery.GetAsync(doDraft.DoNo!)).Document!;
            return new SaDoKeyedRequest { DoNo = doc.DoNo, RowVersion = doc.RowVersion };
        }
        Assert.True((await delivery.AddShipmentAsync(doDraft.DoNo!, false, (await DoKeyAsync()).RowVersion)).Succeeded);
        Assert.True((await delivery.PostAsync([await DoKeyAsync()])).Succeeded);

        var invDraft = await invoices.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = today, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1",
            Lines = [new SaInvoiceLineRequest
            {
                ICode = "A100", Qty = 2m, UnitPrice = 20m, FrWarehouse = "MAIN",
                LinkDo = true, DoNo = doDraft.DoNo!, DoLine = 1
            }]
        });
        Assert.True(invDraft.Succeeded, invDraft.ErrorMessage);

        // 1. Posted linked invoice must block DO rollback without mutating stock, cost, or COGS.
        Assert.True((await invoices.PostAsync([invDraft.InvNo!])).Succeeded);
        var blockedByPosted = await delivery.RollbackAsync([await DoKeyAsync()]);
        Assert.False(blockedByPosted.Succeeded, "A posted linked invoice must block delivery order rollback.");
        Assert.Contains("posted invoice", blockedByPosted.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(SaDoStatuses.Posted, (await db.SaDos.SingleAsync(x => x.DoNo == doDraft.DoNo)).Status);
            Assert.Equal(SaInvoiceStatuses.Posted, (await db.SaInvoices.SingleAsync(x => x.InvNo == invDraft.InvNo)).Status);
            Assert.Equal(6m, (await db.IvBalLocs.SingleAsync(x => x.ICode == "A100")).StdQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((6m, 60m), (state.OnHandBaseQty, state.InventoryValue));
        }
        var cogs = await new StockValuationQueryService(_factory, tenant).GetInvoiceCogsAsync(invDraft.InvNo!);
        Assert.True(cogs.IsFullyResolved);
        Assert.Equal(20m, cogs.TotalCogs);

        // 2. Roll back the linked invoice to NEW; DO rollback can now proceed, while deleting the DO
        //    is still blocked as long as the NEW draft invoice references it.
        Assert.True((await invoices.RollbackAsync([invDraft.InvNo!])).Succeeded);

        if (checkSqlBusy)
        {
            // A writer holding the DO row lock must not deadlock a rollback holding the branch lock.
            await using var holder = await _factory.CreateDbContextAsync();
            await using var holderTx = await holder.Database.BeginTransactionAsync();
            await holder.SaDos.FromSqlInterpolated($@"SELECT * FROM dbo.SaDO WITH (UPDLOCK, HOLDLOCK)
                WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND DONo = {doDraft.DoNo!}")
                .AsNoTracking().ToArrayAsync();
            var busy = await delivery.RollbackAsync([await DoKeyAsync()]);
            await holderTx.RollbackAsync();
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        var cleanRollback = await delivery.RollbackAsync([await DoKeyAsync()]);
        Assert.True(cleanRollback.Succeeded, cleanRollback.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(SaDoStatuses.New, (await db.SaDos.SingleAsync(x => x.DoNo == doDraft.DoNo)).Status);
            Assert.Equal(10m, (await db.IvBalLocs.SingleAsync(x => x.ICode == "A100")).StdQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        }

        var deleteBlockedByDraft = await delivery.DeleteAsync([await DoKeyAsync()]);
        Assert.False(deleteBlockedByDraft.Succeeded, "Deleting a NEW DO referenced by a draft invoice must be blocked.");
        Assert.Contains("draft invoice", deleteBlockedByDraft.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 3. Repost DO and repost the linked invoice cleanly; verify full reconciliation.
        var repost = await delivery.PostAsync([await DoKeyAsync()]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        Assert.True((await invoices.PostAsync([invDraft.InvNo!])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(SaDoStatuses.Posted, (await db.SaDos.SingleAsync(x => x.DoNo == doDraft.DoNo)).Status);
            Assert.Equal(SaInvoiceStatuses.Posted, (await db.SaInvoices.SingleAsync(x => x.InvNo == invDraft.InvNo)).Status);
            Assert.Equal(6m, (await db.IvBalLocs.SingleAsync(x => x.ICode == "A100")).StdQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((6m, 60m), (state.OnHandBaseQty, state.InventoryValue));
        }
        var repostedCogs = await new StockValuationQueryService(_factory, tenant).GetInvoiceCogsAsync(invDraft.InvNo!);
        Assert.True(repostedCogs.IsFullyResolved);
        Assert.Equal(20m, repostedCogs.TotalCogs);
    }

    private async Task ExerciseNonStockDeliveryOrderPeriodCloseAsync(bool checkSqlRace)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, StockCostMethods.MovingAverage);
            await db.SaveChangesAsync();
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = Access().Object;
        var doRepo = new SaDoRepository();
        var soRepo = new SaSoRepository();
        var postingRepo = new IvStockPostingRepository();
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: false);
        var delivery = new SaDoService(_factory, tenant, access,
            new FakeDocumentNumberingService(), new FixedCurrentDateService(FixedToday),
            doRepo, new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
            posting, new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
            soRepo, new SaDocApplicationService(soRepo, doRepo),
            new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access), NullLogger<IvPeriodCloseService>.Instance);
        var september = new DateTime(2026, 9, 1);

        var draft = await delivery.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
            Lines = [new SaDoLineRequest { ICode = "SVC1", Qty = 1m, UnitPrice = 10m }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        async Task<SaDoKeyedRequest> KeyAsync()
        {
            var doc = (await delivery.GetAsync(draft.DoNo!)).Document!;
            return new SaDoKeyedRequest { DoNo = doc.DoNo, RowVersion = doc.RowVersion };
        }
        async Task ReopenAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == september);
            var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify DO close"
            });
            Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        }

        if (checkSqlRace)
        {
            async Task CloseWhileDeliveryWaitsAsync(bool postingDo)
            {
                var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var closeTask = Task.Run(async () =>
                {
                    using var observe = BranchStockTransactionLock.Observe(_ =>
                    {
                        acquired.TrySetResult();
                        if (!release.Task.Wait(TimeSpan.FromSeconds(30)))
                            throw new TimeoutException("The DO period-close test was not released.");
                    });
                    return await close.CloseAsync(new IvPeriodCloseRequest
                    {
                        PeriodFrom = september, PeriodTo = september.AddMonths(1).AddDays(-1)
                    });
                });
                Task<SaDoOperationResult>? doTask = null;
                var waited = false;
                try
                {
                    await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    var key = await KeyAsync();
                    doTask = postingDo ? delivery.PostAsync([key]) : delivery.RollbackAsync([key]);
                    await Task.Delay(500);
                    waited = !doTask.IsCompleted;
                }
                finally
                {
                    release.TrySetResult();
                }
                var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(closed.Succeeded, closed.ErrorMessage);
                var result = await doTask!.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(waited, "The non-stock delivery order must wait for an in-progress close.");
                Assert.False(result.Succeeded);
                Assert.Contains("closed", result.Posting.Single().ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(postingDo ? SaDoStatuses.New : SaDoStatuses.Posted,
                    (await db.SaDos.SingleAsync(d => d.DoNo == draft.DoNo)).Status);
            }

            await CloseWhileDeliveryWaitsAsync(postingDo: true);
            await ReopenAsync();
            Assert.True((await delivery.PostAsync([await KeyAsync()])).Succeeded);
            await CloseWhileDeliveryWaitsAsync(postingDo: false);
            await ReopenAsync();
            Assert.True((await delivery.RollbackAsync([await KeyAsync()])).Succeeded);
            Assert.True((await delivery.PostAsync([await KeyAsync()])).Succeeded);
            return;
        }

        Assert.True((await delivery.PostAsync([await KeyAsync()])).Succeeded);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest
        {
            PeriodFrom = september, PeriodTo = september.AddMonths(1).AddDays(-1)
        });
        Assert.True(closed.Succeeded, closed.ErrorMessage);

        var blockedRollback = await delivery.RollbackAsync([await KeyAsync()]);
        Assert.False(blockedRollback.Succeeded, "A posted non-stock delivery order must not roll back in a closed period.");
        Assert.Contains("closed", blockedRollback.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(SaDoStatuses.Posted, (await db.SaDos.SingleAsync(d => d.DoNo == draft.DoNo)).Status);

        await ReopenAsync();
        Assert.True((await delivery.RollbackAsync([await KeyAsync()])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(SaDoStatuses.New, (await db.SaDos.SingleAsync(d => d.DoNo == draft.DoNo)).Status);
        Assert.True((await delivery.PostAsync([await KeyAsync()])).Succeeded);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_delivery_linked_invoice_serializes_with_period_close()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseDeliveryInvoiceCloseAsync(StockCostMethods.MovingAverage, checkSqlRace: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_order_delivery_linked_invoice_serializes_with_period_close()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseDeliveryInvoiceCloseAsync(StockCostMethods.MovingAverage, checkSqlRace: true, linkedOrder: true);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Delivery_linked_invoice_close_reopen_reconciles_stock_and_sales(string method)
        => await ExerciseDeliveryInvoiceCloseAsync(method, checkSqlRace: false);

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Order_delivery_linked_invoice_close_reopen_reconciles_order_stock_and_sales(string method)
        => await ExerciseDeliveryInvoiceCloseAsync(method, checkSqlRace: false, linkedOrder: true);

    private async Task ExerciseDeliveryInvoiceCloseAsync(string method, bool checkSqlRace, bool linkedOrder = false)
    {
        const string soNo = "SO-PERIOD-INVOICE";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, method);
            if (method == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            if (linkedOrder)
            {
                db.SaSos.Add(new SaSo
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1,
                    IsCurrent = true, LastCustRel = 1, SoDate = FixedToday, Status = SaSoStatuses.New,
                    CustCode = "CUST01", Currency = "MYR", CurrRate = 1m, PayCode = "NET30", LocationCode = "SITE",
                    RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                    Details = [new SaSoDetail
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1, Line = 1,
                        ICode = "A100", IDesc = "Item A", OrderQty = 10m, BalanceQty = 10m,
                        StdQty = 10m, StdPsize = 1m, StdUom = "EA", SellingUom = "EA",
                        UnitPrice = 30m, Warehouse = "MAIN", StockControl = true
                    }]
                });
            }
            await db.SaveChangesAsync();
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var receiptDraft = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1),
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "PERIOD_TEST"
            }]
        });
        Assert.True(receiptDraft.Succeeded, receiptDraft.ErrorMessage);
        var receiptPost = await receipt.PostAsync([receiptDraft.BatchNo]);
        Assert.True(receiptPost.Succeeded, receiptPost.ErrorMessage);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = Access().Object;
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory);
        var doRepo = new SaDoRepository();
        var soRepo = new SaSoRepository();
        var postingRepo = new IvStockPostingRepository();
        var delivery = new SaDoService(_factory, tenant, access,
            new FakeDocumentNumberingService(), new FixedCurrentDateService(FixedToday),
            doRepo, new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
            posting, new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
            soRepo, new SaDocApplicationService(soRepo, doRepo),
            new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
        var deliveryDraft = await delivery.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
            Lines = [new SaDoLineRequest
            {
                ICode = "A100", Qty = 4m, UnitPrice = 30m, FrWarehouse = "MAIN",
                SoNo = linkedOrder ? soNo : null, SoLine = linkedOrder ? (short)1 : null, CustRel = linkedOrder ? (short)1 : null
            }]
        });
        Assert.True(deliveryDraft.Succeeded, deliveryDraft.ErrorMessage);
        var deliveryToken = (await delivery.GetAsync(deliveryDraft.DoNo!)).Document!.RowVersion;
        var shipment = await delivery.AddShipmentAsync(deliveryDraft.DoNo!, false, deliveryToken);
        Assert.True(shipment.Succeeded, shipment.ErrorMessage);
        deliveryToken = (await delivery.GetAsync(deliveryDraft.DoNo!)).Document!.RowVersion;
        var deliveryPost = await delivery.PostAsync([new SaDoKeyedRequest { DoNo = deliveryDraft.DoNo!, RowVersion = deliveryToken }]);
        Assert.True(deliveryPost.Succeeded, deliveryPost.ErrorMessage);

        var invoice = CreateSut(posting: posting);
        var invoiceDraft = await invoice.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1",
            Lines = [new SaInvoiceLineRequest
            {
                ICode = "A100", Qty = 4m, UnitPrice = 30m, FrWarehouse = "MAIN",
                LinkDo = true, DoNo = deliveryDraft.DoNo, DoLine = 1
            }]
        });
        Assert.True(invoiceDraft.Succeeded, invoiceDraft.ErrorMessage);

        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access), NullLogger<IvPeriodCloseService>.Instance);
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
        var september = new DateTime(2026, 9, 1);
        int originalFacts, originalPostings, originalHistories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            originalFacts = await db.StockValuationFacts.CountAsync();
            originalPostings = await db.StockPostings.CountAsync();
            originalHistories = await db.IvTrxHistories.CountAsync();
        }

        async Task AssertStateAsync(bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? SaInvoiceStatuses.Posted : SaInvoiceStatuses.New,
                (await db.SaInvoices.SingleAsync(i => i.InvNo == invoiceDraft.InvNo)).Status);
            Assert.Equal(posted ? SaDualStatuses.Full : SaDualStatuses.None,
                (await db.SaDos.SingleAsync(d => d.DoNo == deliveryDraft.DoNo)).BillingStatus);
            var allocations = await db.SaDocApplications.Where(a => a.TargetDocType == SaDocTypes.Inv
                && a.TargetDocId == invoiceDraft.InvNo).ToListAsync();
            Assert.Equal(posted ? 4m : 0m, allocations.Sum(a => a.AppliedQty));
            Assert.Equal(posted ? 1 : 0, allocations.Count);
            if (linkedOrder)
            {
                var orderLine = await db.SaSoDetails.SingleAsync(s => s.SoNo == soNo && s.Line == 1);
                Assert.Equal((4m, posted ? 4m : 0m, 6m), (orderLine.DeliveredQty, orderLine.InvoicedQty, orderLine.BalanceQty));
            }
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((6m, 60m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(6m, await db.IvBalLocs.Where(b => b.ICode == "A100").SumAsync(b => b.StdQty));
            Assert.Equal(originalFacts, await db.StockValuationFacts.CountAsync());
            Assert.Equal(originalPostings, await db.StockPostings.CountAsync());
            Assert.Equal(originalHistories, await db.IvTrxHistories.CountAsync());
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "A100").ToListAsync();
                Assert.Equal((6m, 60m), (layers.Sum(l => l.RemainingQty), layers.Sum(l => l.RemainingValue)));
            }
            var rows = (await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = invoiceDraft.InvNo })).Rows;
            if (posted)
            {
                var row = Assert.Single(rows);
                Assert.True(row.CogsResolved);
                Assert.True(row.RevenueResolved);
                Assert.Equal((120m, 40m, 80m), (row.NetSales, row.Cogs, row.GrossProfit));
            }
            else
                Assert.Empty(rows);
        }
        async Task AssertSnapshotAsync(int revision)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var valuation = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            var line = Assert.Single(valuation.Lines, l => l.ItemCode == "A100");
            Assert.Equal((method, 6m, 60m), (line.CostMethod, line.ClosingQty, line.ClosingValue));
            var physical = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            Assert.Equal(6m, Assert.Single(physical.Lines, l => l.LedgerArea == "INVENTORY" && l.ItemCode == "A100").BaseQty);
        }
        async Task ReopenAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == september);
            var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify linked invoice close"
            });
            Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        }
        async Task CloseAndRefuseAsync(bool postingInvoice, int revision)
        {
            Task<SaInvoiceOperationResult>? operation = null;
            var waited = false;
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeTask = Task.Run(async () =>
            {
                using var observe = checkSqlRace ? BranchStockTransactionLock.Observe(_ =>
                {
                    acquired.TrySetResult();
                    if (!release.Task.Wait(TimeSpan.FromSeconds(30)))
                        throw new TimeoutException("The linked invoice period-close test was not released.");
                }) : null;
                return await close.CloseAsync(new IvPeriodCloseRequest
                {
                    PeriodFrom = september, PeriodTo = september.AddMonths(1).AddDays(-1)
                });
            });
            if (checkSqlRace)
            {
                try
                {
                    await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    operation = postingInvoice ? invoice.PostAsync([invoiceDraft.InvNo!]) : invoice.RollbackAsync([invoiceDraft.InvNo!]);
                    await Task.Delay(500);
                    waited = !operation.IsCompleted;
                }
                finally { release.TrySetResult(); }
            }
            var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(closed.Succeeded, closed.ErrorMessage);
            operation ??= postingInvoice ? invoice.PostAsync([invoiceDraft.InvNo!]) : invoice.RollbackAsync([invoiceDraft.InvNo!]);
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            if (checkSqlRace)
                Assert.True(waited, $"The linked invoice must wait for month-end close. Success: {result.Succeeded}; error: {result.ErrorMessage}");
            Assert.False(result.Succeeded);
            Assert.Contains("closed", result.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
            await AssertSnapshotAsync(revision);
            await AssertStateAsync(!postingInvoice);
        }
        async Task AssertBusyDeliveryRefusedAsync(bool postingInvoice)
        {
            await using var holder = await _factory.CreateDbContextAsync();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await using var command = holder.Database.GetDbConnection().CreateCommand();
            command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = "SELECT DONo FROM dbo.SaDO WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND DONo = @delivery";
            foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@delivery", deliveryDraft.DoNo!) })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            Assert.NotNull(await command.ExecuteScalarAsync());
            var operation = postingInvoice ? invoice.PostAsync([invoiceDraft.InvNo!]) : invoice.RollbackAsync([invoiceDraft.InvNo!]);
            var returnedWhileLocked = false;
            try { returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
            finally { await transaction.RollbackAsync(); }
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returnedWhileLocked);
            Assert.False(result.Succeeded);
            Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await AssertStateAsync(!postingInvoice);
        }
        async Task AssertBusyOrderSourceRefusedAsync(bool postingInvoice, string source)
        {
            await using var holder = await _factory.CreateDbContextAsync();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await using var command = holder.Database.GetDbConnection().CreateCommand();
            command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = source switch
            {
                "order" => "SELECT SONo FROM dbo.SaSO WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND SONo = @order AND IsCurrent = 1",
                "allocation" => "SELECT ID FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND SourceDocType = 'SO' AND SourceDocId = @order",
                "source-range" => "SELECT ID FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK, INDEX(IX_SaDocApplication_Source)) WHERE CompanyCode = @company AND BranchCode = @branch AND SourceDocType = 'DO' AND SourceDocId = @delivery",
                "target-range" => "SELECT ID FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_SaDocApplication_TargetLine)) WHERE CompanyCode = @company AND BranchCode = @branch AND TargetDocType = 'INV' AND TargetDocId = @invoice",
                "related-range" => "SELECT ID FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK, INDEX(IX_SaDocApplication_RelatedSO)) WHERE CompanyCode = @company AND BranchCode = @branch AND TargetDocType = 'INV' AND RelatedSONo = @order",
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@order", linkedOrder ? soNo : string.Empty), ("@delivery", deliveryDraft.DoNo!), ("@invoice", invoiceDraft.InvNo!) })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            var lockedValue = await command.ExecuteScalarAsync();
            if (source is "order" or "allocation") Assert.NotNull(lockedValue);
            var operation = postingInvoice ? invoice.PostAsync([invoiceDraft.InvNo!]) : invoice.RollbackAsync([invoiceDraft.InvNo!]);
            var returnedWhileLocked = false;
            try { returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
            finally { await transaction.RollbackAsync(); }
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returnedWhileLocked, $"The busy {source} must be refused without waiting for its transaction.");
            Assert.False(result.Succeeded);
            Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await AssertStateAsync(!postingInvoice);
        }
        async Task AssertChangedSourceRefusedAsync()
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            invoice.TestHookAfterStandalonePreflight = () =>
            {
                reached.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The delivery source test was not released.");
            };
            var operation = Task.Run(() => invoice.PostAsync([invoiceDraft.InvNo!]));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await db.SaDoDetails.Where(d => d.DoNo == deliveryDraft.DoNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.SoNo, "CHANGED")));
            }
            finally { release.Set(); }
            try
            {
                var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(result.Succeeded);
                Assert.Contains("changed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                invoice.TestHookAfterStandalonePreflight = null;
                await using var db = await _factory.CreateDbContextAsync();
                await db.SaDoDetails.Where(d => d.DoNo == deliveryDraft.DoNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.SoNo, linkedOrder ? soNo : string.Empty));
            }
            await AssertStateAsync(false);
        }
        async Task AssertBusyRelatedInvoiceRefusedAsync()
        {
            var other = await invoice.SaveNewAsync(new SaInvoiceSaveRequest
            {
                InvDate = FixedToday, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1",
                Lines = [new SaInvoiceLineRequest
                {
                    ICode = "A100", Qty = 1m, UnitPrice = 30m, FrWarehouse = "MAIN", SoNo = soNo, SoLine = 1
                }]
            });
            Assert.True(other.Succeeded, other.ErrorMessage);
            await using (var holder = await _factory.CreateDbContextAsync())
            await using (var transaction = await holder.Database.BeginTransactionAsync())
            await using (var command = holder.Database.GetDbConnection().CreateCommand())
            {
                command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
                command.CommandText = "SELECT InvNo FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND InvNo = @invoice";
                foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", other.InvNo!) })
                {
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = name;
                    parameter.Value = value;
                    command.Parameters.Add(parameter);
                }
                Assert.NotNull(await command.ExecuteScalarAsync());
                var operation = invoice.PostAsync([invoiceDraft.InvNo!]);
                var returnedWhileLocked = false;
                try { returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
                finally { await transaction.RollbackAsync(); }
                var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(returnedWhileLocked, "A busy related invoice must be refused without waiting.");
                Assert.False(result.Succeeded);
                Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            }
            await AssertStateAsync(false);
            var current = await invoice.GetAsync(other.InvNo!);
            Assert.True(current.Succeeded, current.ErrorMessage);
            var deleted = await invoice.DeleteAsync([new SaInvoiceKeyedRequest { InvNo = other.InvNo!, RowVersion = current.Document!.RowVersion }]);
            Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        }
        async Task AssertFailureAtomicAsync(bool postingInvoice)
        {
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync(postingInvoice
                    ? "ALTER TABLE [SaInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectLinkedInvoiceState] CHECK ([Status] <> N'POSTED')"
                    : "ALTER TABLE [SaInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectLinkedInvoiceState] CHECK ([Status] <> N'NEW')");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = postingInvoice ? await invoice.PostAsync([invoiceDraft.InvNo!]) : await invoice.RollbackAsync([invoiceDraft.InvNo!]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "The injected invoice failure must abort the transaction.");
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [SaInvoice] DROP CONSTRAINT [TestRejectLinkedInvoiceState]");
            }
            await AssertStateAsync(!postingInvoice);
        }

        await AssertStateAsync(false);
        await CloseAndRefuseAsync(postingInvoice: true, revision: 1);
        await ReopenAsync();
        if (checkSqlRace)
        {
            await AssertChangedSourceRefusedAsync();
            await AssertBusyDeliveryRefusedAsync(postingInvoice: true);
            if (linkedOrder)
            {
                await AssertBusyOrderSourceRefusedAsync(postingInvoice: true, source: "order");
                await AssertBusyOrderSourceRefusedAsync(postingInvoice: true, source: "allocation");
                await AssertBusyRelatedInvoiceRefusedAsync();
            }
            await AssertBusyOrderSourceRefusedAsync(postingInvoice: true, source: "source-range");
            await AssertBusyOrderSourceRefusedAsync(postingInvoice: true, source: "target-range");
            await AssertBusyOrderSourceRefusedAsync(postingInvoice: true, source: "related-range");
            await AssertFailureAtomicAsync(postingInvoice: true);
            var posts = await Task.WhenAll(invoice.PostAsync([invoiceDraft.InvNo!]), invoice.PostAsync([invoiceDraft.InvNo!])).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(posts, p => p.Succeeded);
            Assert.Single(posts, p => !p.Succeeded);
        }
        else
        {
            var posted = await invoice.PostAsync([invoiceDraft.InvNo!]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        await AssertStateAsync(true);
        await CloseAndRefuseAsync(postingInvoice: false, revision: 2);
        await ReopenAsync();

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var allocation = await db.SaDocApplications.SingleAsync(a => a.TargetDocType == SaDocTypes.Inv && a.TargetDocId == invoiceDraft.InvNo);
            allocation.RelatedSoNo = "UNEXPECTED";
            await db.SaveChangesAsync();
        }
        var damaged = await invoice.RollbackAsync([invoiceDraft.InvNo!]);
        Assert.False(damaged.Succeeded);
        Assert.Contains("unexpected", damaged.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var allocation = await db.SaDocApplications.SingleAsync(a => a.TargetDocType == SaDocTypes.Inv && a.TargetDocId == invoiceDraft.InvNo);
            allocation.RelatedSoNo = linkedOrder ? soNo : string.Empty;
            await db.SaveChangesAsync();
        }
        await AssertStateAsync(true);
        if (checkSqlRace)
        {
            await AssertBusyDeliveryRefusedAsync(postingInvoice: false);
            if (linkedOrder)
                await AssertBusyOrderSourceRefusedAsync(postingInvoice: false, source: "order");
            await AssertFailureAtomicAsync(postingInvoice: false);
            var rollbacks = await Task.WhenAll(invoice.RollbackAsync([invoiceDraft.InvNo!]), invoice.RollbackAsync([invoiceDraft.InvNo!])).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(rollbacks, r => r.Succeeded);
            Assert.Single(rollbacks, r => !r.Succeeded);
        }
        else
        {
            var rolledBack = await invoice.RollbackAsync([invoiceDraft.InvNo!]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        }
        await AssertStateAsync(false);
        var reposted = await invoice.PostAsync([invoiceDraft.InvNo!]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await AssertStateAsync(true);
        await CloseAndRefuseAsync(postingInvoice: false, revision: 3);
        await AssertSnapshotAsync(1);
        await AssertSnapshotAsync(2);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_direct_order_non_stock_invoice_serializes_with_period_close()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseDirectOrderNonStockInvoiceCloseAsync(StockCostMethods.MovingAverage, checkSqlRace: true);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Direct_order_non_stock_invoice_close_reopen_reconciles_order_and_snapshots(string method)
        => await ExerciseDirectOrderNonStockInvoiceCloseAsync(method, checkSqlRace: false);

    private async Task ExerciseDirectOrderNonStockInvoiceCloseAsync(string method, bool checkSqlRace)
    {
        const string soNo = "SO-DIRECT-PERIOD";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, method);
            if (method == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            db.SaSos.Add(new SaSo
            {
                CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1,
                IsCurrent = true, LastCustRel = 1, SoDate = FixedToday, Status = SaSoStatuses.New,
                CustCode = "CUST01", Currency = "MYR", CurrRate = 1m, PayCode = "NET30", LocationCode = "SITE",
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                Details =
                [
                    new SaSoDetail
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1, Line = 1,
                        ICode = "SVC1", IDesc = "Service Fee", OrderQty = 5m, BalanceQty = 5m,
                        StdQty = 5m, StdPsize = 1m, StdUom = "EA", SellingUom = "EA",
                        UnitPrice = 50m, Warehouse = "MAIN", StockControl = false
                    },
                    new SaSoDetail
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1, Line = 2,
                        ICode = "SVC1", IDesc = "Service Fee", OrderQty = 4m, BalanceQty = 4m,
                        StdQty = 4m, StdPsize = 1m, StdUom = "EA", SellingUom = "EA",
                        UnitPrice = 40m, Warehouse = "MAIN", StockControl = false
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var receiptDraft = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1),
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "PERIOD_TEST"
            }]
        });
        Assert.True(receiptDraft.Succeeded, receiptDraft.ErrorMessage);
        var receiptPost = await receipt.PostAsync([receiptDraft.BatchNo]);
        Assert.True(receiptPost.Succeeded, receiptPost.ErrorMessage);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = Access().Object;
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory);
        var invoice = CreateSut(posting: posting);
        var invoiceDraft = await invoice.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    ICode = "SVC1", Qty = 3m, UnitPrice = 50m, FrWarehouse = "MAIN",
                    SoNo = soNo, SoLine = 1, CustRel = 1
                },
                new SaInvoiceLineRequest
                {
                    ICode = "SVC1", Qty = 2m, UnitPrice = 40m, FrWarehouse = "MAIN",
                    SoNo = soNo, SoLine = 2, CustRel = 1
                },
                new SaInvoiceLineRequest
                {
                    ICode = "SVC1", Qty = 1m, UnitPrice = 25m, FrWarehouse = "MAIN"
                }
            ]
        });
        Assert.True(invoiceDraft.Succeeded, invoiceDraft.ErrorMessage);

        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access), NullLogger<IvPeriodCloseService>.Instance);
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
        var september = new DateTime(2026, 9, 1);
        int originalFacts, originalPostings, originalHistories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            originalFacts = await db.StockValuationFacts.CountAsync();
            originalPostings = await db.StockPostings.CountAsync();
            originalHistories = await db.IvTrxHistories.CountAsync();
        }

        async Task AssertStateAsync(bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? SaInvoiceStatuses.Posted : SaInvoiceStatuses.New,
                (await db.SaInvoices.SingleAsync(i => i.InvNo == invoiceDraft.InvNo)).Status);
            var order = await db.SaSos.Include(s => s.Details).SingleAsync(s => s.SoNo == soNo && s.IsCurrent);
            Assert.Equal(posted ? SaDualStatuses.Partial : SaDualStatuses.None, order.BillingStatus);
            var line1 = order.Details.Single(d => d.Line == 1);
            var line2 = order.Details.Single(d => d.Line == 2);
            Assert.Equal((0m, posted ? 3m : 0m, 5m), (line1.DeliveredQty, line1.InvoicedQty, line1.BalanceQty));
            Assert.Equal((0m, posted ? 2m : 0m, 4m), (line2.DeliveredQty, line2.InvoicedQty, line2.BalanceQty));
            var allocations = await db.SaDocApplications.Where(a => a.TargetDocType == SaDocTypes.Inv
                && a.TargetDocId == invoiceDraft.InvNo).ToListAsync();
            Assert.Equal(posted ? 5m : 0m, allocations.Sum(a => a.AppliedQty));
            Assert.Equal(posted ? 2 : 0, allocations.Count);
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(10m, await db.IvBalLocs.Where(b => b.ICode == "A100").SumAsync(b => b.StdQty));
            Assert.Equal(originalFacts, await db.StockValuationFacts.CountAsync());
            Assert.Equal(originalPostings, await db.StockPostings.CountAsync());
            Assert.Equal(originalHistories, await db.IvTrxHistories.CountAsync());
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "A100").ToListAsync();
                Assert.Equal((10m, 100m), (layers.Sum(l => l.RemainingQty), layers.Sum(l => l.RemainingValue)));
            }
            var rows = (await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = invoiceDraft.InvNo })).Rows;
            if (posted)
            {
                Assert.Equal(3, rows.Count);
                Assert.All(rows, r => { Assert.True(r.CogsResolved); Assert.True(r.RevenueResolved); });
                Assert.Equal((255m, 0m, 255m), (rows.Sum(r => r.NetSales), rows.Sum(r => r.Cogs ?? 0m), rows.Sum(r => r.GrossProfit ?? 0m)));
            }
            else
                Assert.Empty(rows);
        }
        async Task AssertSnapshotAsync(int revision)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var valuation = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            var line = Assert.Single(valuation.Lines, l => l.ItemCode == "A100");
            Assert.Equal((method, 10m, 100m), (line.CostMethod, line.ClosingQty, line.ClosingValue));
            var physical = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            Assert.Equal(10m, Assert.Single(physical.Lines, l => l.LedgerArea == "INVENTORY" && l.ItemCode == "A100").BaseQty);
        }
        async Task ReopenAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == september);
            var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify direct SO invoice close"
            });
            Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        }
        async Task CloseAndRefuseAsync(bool postingInvoice, int revision)
        {
            Task<SaInvoiceOperationResult>? operation = null;
            var waited = false;
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeTask = Task.Run(async () =>
            {
                using var observe = checkSqlRace ? BranchStockTransactionLock.Observe(_ =>
                {
                    acquired.TrySetResult();
                    if (!release.Task.Wait(TimeSpan.FromSeconds(30)))
                        throw new TimeoutException("The direct SO invoice period-close test was not released.");
                }) : null;
                return await close.CloseAsync(new IvPeriodCloseRequest
                {
                    PeriodFrom = september, PeriodTo = september.AddMonths(1).AddDays(-1)
                });
            });
            if (checkSqlRace)
            {
                try
                {
                    await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    operation = postingInvoice ? invoice.PostAsync([invoiceDraft.InvNo!]) : invoice.RollbackAsync([invoiceDraft.InvNo!]);
                    await Task.Delay(500);
                    waited = !operation.IsCompleted;
                }
                finally { release.TrySetResult(); }
            }
            var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(closed.Succeeded, closed.ErrorMessage);
            operation ??= postingInvoice ? invoice.PostAsync([invoiceDraft.InvNo!]) : invoice.RollbackAsync([invoiceDraft.InvNo!]);
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            if (checkSqlRace)
                Assert.True(waited, $"The direct SO invoice must wait for month-end close. Success: {result.Succeeded}; error: {result.ErrorMessage}");
            Assert.False(result.Succeeded);
            Assert.Contains("closed", result.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
            await AssertSnapshotAsync(revision);
            await AssertStateAsync(!postingInvoice);
        }
        async Task AssertBusySourceRefusedAsync(bool postingInvoice, string source)
        {
            await using var holder = await _factory.CreateDbContextAsync();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await using var command = holder.Database.GetDbConnection().CreateCommand();
            command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = source switch
            {
                "order" => "SELECT SONo FROM dbo.SaSO WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND SONo = @order AND IsCurrent = 1",
                "so-source-target" => "SELECT ID FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_SaDocApplication_SourceTarget)) WHERE CompanyCode = @company AND BranchCode = @branch AND SourceDocType = 'SO' AND SourceDocId = @order",
                "so-source" => "SELECT ID FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK, INDEX(IX_SaDocApplication_Source)) WHERE CompanyCode = @company AND BranchCode = @branch AND SourceDocType = 'SO' AND SourceDocId = @order",
                "target-range" => "SELECT ID FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_SaDocApplication_TargetLine)) WHERE CompanyCode = @company AND BranchCode = @branch AND TargetDocType = 'INV' AND TargetDocId = @invoice",
                "related-range" => "SELECT ID FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK, INDEX(IX_SaDocApplication_RelatedSO)) WHERE CompanyCode = @company AND BranchCode = @branch AND TargetDocType = 'INV' AND RelatedSONo = @order",
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@order", soNo), ("@invoice", invoiceDraft.InvNo!) })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            var lockedValue = await command.ExecuteScalarAsync();
            if (source == "order") Assert.NotNull(lockedValue);
            var operation = postingInvoice ? invoice.PostAsync([invoiceDraft.InvNo!]) : invoice.RollbackAsync([invoiceDraft.InvNo!]);
            var returnedWhileLocked = false;
            try { returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
            finally { await transaction.RollbackAsync(); }
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returnedWhileLocked, $"The busy {source} must be refused without waiting for its transaction.");
            Assert.False(result.Succeeded);
            Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await AssertStateAsync(!postingInvoice);
        }
        async Task AssertChangedSourceRefusedAsync()
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            invoice.TestHookAfterStandalonePreflight = () =>
            {
                reached.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The direct SO change test was not released.");
            };
            var operation = Task.Run(() => invoice.PostAsync([invoiceDraft.InvNo!]));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await db.SaInvoiceDetails.Where(d => d.InvNo == invoiceDraft.InvNo && d.Line == 1)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.Qty, 4m)));
            }
            finally { release.Set(); }
            try
            {
                var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(result.Succeeded);
                Assert.Contains("changed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                invoice.TestHookAfterStandalonePreflight = null;
                await using var db = await _factory.CreateDbContextAsync();
                await db.SaInvoiceDetails.Where(d => d.InvNo == invoiceDraft.InvNo && d.Line == 1)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.Qty, 3m));
            }
            await AssertStateAsync(false);
        }
        async Task AssertBusyRelatedInvoiceRefusedAsync()
        {
            var other = await invoice.SaveNewAsync(new SaInvoiceSaveRequest
            {
                InvDate = FixedToday, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1",
                Lines = [new SaInvoiceLineRequest
                {
                    ICode = "SVC1", Qty = 1m, UnitPrice = 50m, FrWarehouse = "MAIN", SoNo = soNo, SoLine = 1, CustRel = 1
                }]
            });
            Assert.True(other.Succeeded, other.ErrorMessage);
            await using (var holder = await _factory.CreateDbContextAsync())
            await using (var transaction = await holder.Database.BeginTransactionAsync())
            await using (var command = holder.Database.GetDbConnection().CreateCommand())
            {
                command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
                command.CommandText = "SELECT InvNo FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND InvNo = @invoice";
                foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", other.InvNo!) })
                {
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = name;
                    parameter.Value = value;
                    command.Parameters.Add(parameter);
                }
                Assert.NotNull(await command.ExecuteScalarAsync());
                var operation = invoice.PostAsync([invoiceDraft.InvNo!]);
                var returnedWhileLocked = false;
                try { returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
                finally { await transaction.RollbackAsync(); }
                var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(returnedWhileLocked, "A busy related invoice must be refused without waiting.");
                Assert.False(result.Succeeded);
                Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            }
            await AssertStateAsync(false);
            var current = await invoice.GetAsync(other.InvNo!);
            Assert.True(current.Succeeded, current.ErrorMessage);
            var deleted = await invoice.DeleteAsync([new SaInvoiceKeyedRequest { InvNo = other.InvNo!, RowVersion = current.Document!.RowVersion }]);
            Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        }
        async Task AssertFailureAtomicAsync(bool postingInvoice)
        {
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync(postingInvoice
                    ? "ALTER TABLE [SaInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectDirectSoInvoiceState] CHECK ([Status] <> N'POSTED')"
                    : "ALTER TABLE [SaInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectDirectSoInvoiceState] CHECK ([Status] <> N'NEW')");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = postingInvoice ? await invoice.PostAsync([invoiceDraft.InvNo!]) : await invoice.RollbackAsync([invoiceDraft.InvNo!]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "The injected invoice failure must abort the transaction.");
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [SaInvoice] DROP CONSTRAINT [TestRejectDirectSoInvoiceState]");
            }
            await AssertStateAsync(!postingInvoice);
        }

        await AssertStateAsync(false);
        await CloseAndRefuseAsync(postingInvoice: true, revision: 1);
        await ReopenAsync();
        if (checkSqlRace)
        {
            await AssertChangedSourceRefusedAsync();
            await AssertBusySourceRefusedAsync(postingInvoice: true, source: "order");
            await AssertBusySourceRefusedAsync(postingInvoice: true, source: "so-source-target");
            await AssertBusySourceRefusedAsync(postingInvoice: true, source: "so-source");
            await AssertBusySourceRefusedAsync(postingInvoice: true, source: "target-range");
            await AssertBusySourceRefusedAsync(postingInvoice: true, source: "related-range");
            await AssertBusyRelatedInvoiceRefusedAsync();
            await AssertFailureAtomicAsync(postingInvoice: true);
            var posts = await Task.WhenAll(invoice.PostAsync([invoiceDraft.InvNo!]), invoice.PostAsync([invoiceDraft.InvNo!])).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(posts, p => p.Succeeded);
            Assert.Single(posts, p => !p.Succeeded);
        }
        else
        {
            var posted = await invoice.PostAsync([invoiceDraft.InvNo!]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        await AssertStateAsync(true);
        await CloseAndRefuseAsync(postingInvoice: false, revision: 2);
        await ReopenAsync();

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var allocation = await db.SaDocApplications.SingleAsync(a => a.TargetDocType == SaDocTypes.Inv && a.TargetDocId == invoiceDraft.InvNo && a.TargetLineId == 2);
            allocation.RelatedSoNo = "UNEXPECTED";
            await db.SaveChangesAsync();
        }
        var damaged = await invoice.RollbackAsync([invoiceDraft.InvNo!]);
        Assert.False(damaged.Succeeded);
        Assert.Contains("unexpected", damaged.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var allocation = await db.SaDocApplications.SingleAsync(a => a.TargetDocType == SaDocTypes.Inv && a.TargetDocId == invoiceDraft.InvNo && a.TargetLineId == 2);
            allocation.RelatedSoNo = soNo;
            await db.SaveChangesAsync();
        }
        await AssertStateAsync(true);
        if (checkSqlRace)
        {
            await AssertBusySourceRefusedAsync(postingInvoice: false, source: "order");
            await AssertFailureAtomicAsync(postingInvoice: false);
            var rollbacks = await Task.WhenAll(invoice.RollbackAsync([invoiceDraft.InvNo!]), invoice.RollbackAsync([invoiceDraft.InvNo!])).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(rollbacks, r => r.Succeeded);
            Assert.Single(rollbacks, r => !r.Succeeded);
        }
        else
        {
            var rolledBack = await invoice.RollbackAsync([invoiceDraft.InvNo!]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        }
        await AssertStateAsync(false);
        var reposted = await invoice.PostAsync([invoiceDraft.InvNo!]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await AssertStateAsync(true);
        await CloseAndRefuseAsync(postingInvoice: false, revision: 3);
        await AssertSnapshotAsync(1);
        await AssertSnapshotAsync(2);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_multi_line_delivery_linked_invoice_serializes_with_period_close()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseMultiLineDeliveryInvoiceCloseAsync(StockCostMethods.MovingAverage, checkSqlRace: true);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Multi_line_delivery_linked_invoice_close_reopen_reconciles_order_stock_and_sales(string method)
        => await ExerciseMultiLineDeliveryInvoiceCloseAsync(method, checkSqlRace: false);

    private async Task ExerciseMultiLineDeliveryInvoiceCloseAsync(string method, bool checkSqlRace)
    {
        const string soNo = "SO-MULTIDO-PERIOD";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, method);
            if (method == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            db.SaSos.Add(new SaSo
            {
                CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1,
                IsCurrent = true, LastCustRel = 1, SoDate = FixedToday, Status = SaSoStatuses.New,
                CustCode = "CUST01", Currency = "MYR", CurrRate = 1m, PayCode = "NET30", LocationCode = "SITE",
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                Details = [new SaSoDetail
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", SoNo = soNo, CustRel = 1, Line = 1,
                    ICode = "A100", IDesc = "Item A", OrderQty = 10m, BalanceQty = 10m,
                    StdQty = 10m, StdPsize = 1m, StdUom = "EA", SellingUom = "EA",
                    UnitPrice = 30m, Warehouse = "MAIN", StockControl = true
                }]
            });
            await db.SaveChangesAsync();
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var receiptDraft = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1),
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "PERIOD_TEST"
            }]
        });
        Assert.True(receiptDraft.Succeeded, receiptDraft.ErrorMessage);
        var receiptPost = await receipt.PostAsync([receiptDraft.BatchNo]);
        Assert.True(receiptPost.Succeeded, receiptPost.ErrorMessage);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = Access().Object;
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory);
        var doRepo = new SaDoRepository();
        var soRepo = new SaSoRepository();
        var postingRepo = new IvStockPostingRepository();
        var delivery = new SaDoService(_factory, tenant, access,
            new FakeDocumentNumberingService(), new FixedCurrentDateService(FixedToday),
            doRepo, new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
            posting, new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
            soRepo, new SaDocApplicationService(soRepo, doRepo),
            new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);

        async Task<string> PostDeliveryAsync(decimal qty, decimal unitPrice, bool linkToOrder)
        {
            var draft = await delivery.SaveNewAsync(new SaDoSaveRequest
            {
                DoDate = FixedToday, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
                Lines = [new SaDoLineRequest
                {
                    ICode = "A100", Qty = qty, UnitPrice = unitPrice, FrWarehouse = "MAIN",
                    SoNo = linkToOrder ? soNo : null, SoLine = linkToOrder ? (short)1 : null, CustRel = linkToOrder ? (short)1 : null
                }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            var token = (await delivery.GetAsync(draft.DoNo!)).Document!.RowVersion;
            var ship = await delivery.AddShipmentAsync(draft.DoNo!, false, token);
            Assert.True(ship.Succeeded, ship.ErrorMessage);
            token = (await delivery.GetAsync(draft.DoNo!)).Document!.RowVersion;
            var post = await delivery.PostAsync([new SaDoKeyedRequest { DoNo = draft.DoNo!, RowVersion = token }]);
            Assert.True(post.Succeeded, post.ErrorMessage);
            return draft.DoNo!;
        }

        var do1 = await PostDeliveryAsync(qty: 3m, unitPrice: 30m, linkToOrder: true);
        var do2 = await PostDeliveryAsync(qty: 2m, unitPrice: 35m, linkToOrder: false);

        var invoice = CreateSut(posting: posting);
        var invoiceDraft = await invoice.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    ICode = "A100", Qty = 3m, UnitPrice = 30m, FrWarehouse = "MAIN",
                    LinkDo = true, DoNo = do1, DoLine = 1
                },
                new SaInvoiceLineRequest
                {
                    ICode = "A100", Qty = 2m, UnitPrice = 35m, FrWarehouse = "MAIN",
                    LinkDo = true, DoNo = do2, DoLine = 1
                },
                new SaInvoiceLineRequest
                {
                    ICode = "SVC1", Qty = 1m, UnitPrice = 20m, FrWarehouse = "MAIN"
                }
            ]
        });
        Assert.True(invoiceDraft.Succeeded, invoiceDraft.ErrorMessage);

        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access), NullLogger<IvPeriodCloseService>.Instance);
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
        var september = new DateTime(2026, 9, 1);
        int originalFacts, originalPostings, originalHistories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            originalFacts = await db.StockValuationFacts.CountAsync();
            originalPostings = await db.StockPostings.CountAsync();
            originalHistories = await db.IvTrxHistories.CountAsync();
        }

        async Task AssertStateAsync(bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? SaInvoiceStatuses.Posted : SaInvoiceStatuses.New,
                (await db.SaInvoices.SingleAsync(i => i.InvNo == invoiceDraft.InvNo)).Status);
            Assert.Equal(posted ? SaDualStatuses.Full : SaDualStatuses.None,
                (await db.SaDos.SingleAsync(d => d.DoNo == do1)).BillingStatus);
            Assert.Equal(posted ? SaDualStatuses.Full : SaDualStatuses.None,
                (await db.SaDos.SingleAsync(d => d.DoNo == do2)).BillingStatus);
            var allocations = await db.SaDocApplications.Where(a => a.TargetDocType == SaDocTypes.Inv
                && a.TargetDocId == invoiceDraft.InvNo).ToListAsync();
            Assert.Equal(posted ? 5m : 0m, allocations.Sum(a => a.AppliedQty));
            Assert.Equal(posted ? 2 : 0, allocations.Count);
            var orderLine = await db.SaSoDetails.SingleAsync(s => s.SoNo == soNo && s.Line == 1);
            Assert.Equal((3m, posted ? 3m : 0m, 7m), (orderLine.DeliveredQty, orderLine.InvoicedQty, orderLine.BalanceQty));
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((5m, 50m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(5m, await db.IvBalLocs.Where(b => b.ICode == "A100").SumAsync(b => b.StdQty));
            Assert.Equal(originalFacts, await db.StockValuationFacts.CountAsync());
            Assert.Equal(originalPostings, await db.StockPostings.CountAsync());
            Assert.Equal(originalHistories, await db.IvTrxHistories.CountAsync());
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "A100").ToListAsync();
                Assert.Equal((5m, 50m), (layers.Sum(l => l.RemainingQty), layers.Sum(l => l.RemainingValue)));
            }
            var rows = (await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = invoiceDraft.InvNo })).Rows;
            if (posted)
            {
                Assert.Equal(3, rows.Count);
                Assert.All(rows, r => { Assert.True(r.CogsResolved); Assert.True(r.RevenueResolved); });
                Assert.Equal((180m, 50m, 130m), (rows.Sum(r => r.NetSales), rows.Sum(r => r.Cogs ?? 0m), rows.Sum(r => r.GrossProfit ?? 0m)));
            }
            else
                Assert.Empty(rows);
        }
        async Task AssertSnapshotAsync(int revision)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var valuation = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            var line = Assert.Single(valuation.Lines, l => l.ItemCode == "A100");
            Assert.Equal((method, 5m, 50m), (line.CostMethod, line.ClosingQty, line.ClosingValue));
            var physical = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            Assert.Equal(5m, Assert.Single(physical.Lines, l => l.LedgerArea == "INVENTORY" && l.ItemCode == "A100").BaseQty);
        }
        async Task ReopenAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == september);
            var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify multi-line DO invoice close"
            });
            Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        }
        async Task CloseAndRefuseAsync(bool postingInvoice, int revision)
        {
            Task<SaInvoiceOperationResult>? operation = null;
            var waited = false;
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeTask = Task.Run(async () =>
            {
                using var observe = checkSqlRace ? BranchStockTransactionLock.Observe(_ =>
                {
                    acquired.TrySetResult();
                    if (!release.Task.Wait(TimeSpan.FromSeconds(30)))
                        throw new TimeoutException("The multi-line DO invoice period-close test was not released.");
                }) : null;
                return await close.CloseAsync(new IvPeriodCloseRequest
                {
                    PeriodFrom = september, PeriodTo = september.AddMonths(1).AddDays(-1)
                });
            });
            if (checkSqlRace)
            {
                try
                {
                    await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    operation = postingInvoice ? invoice.PostAsync([invoiceDraft.InvNo!]) : invoice.RollbackAsync([invoiceDraft.InvNo!]);
                    await Task.Delay(500);
                    waited = !operation.IsCompleted;
                }
                finally { release.TrySetResult(); }
            }
            var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(closed.Succeeded, closed.ErrorMessage);
            operation ??= postingInvoice ? invoice.PostAsync([invoiceDraft.InvNo!]) : invoice.RollbackAsync([invoiceDraft.InvNo!]);
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            if (checkSqlRace)
                Assert.True(waited, $"The multi-line DO invoice must wait for month-end close. Success: {result.Succeeded}; error: {result.ErrorMessage}");
            Assert.False(result.Succeeded);
            Assert.Contains("closed", result.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
            await AssertSnapshotAsync(revision);
            await AssertStateAsync(!postingInvoice);
        }
        async Task AssertBusySourceRefusedAsync(bool postingInvoice, string source)
        {
            await using var holder = await _factory.CreateDbContextAsync();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await using var command = holder.Database.GetDbConnection().CreateCommand();
            command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = source switch
            {
                "do1" => "SELECT DONo FROM dbo.SaDO WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND DONo = @do1",
                "do2" => "SELECT DONo FROM dbo.SaDO WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND DONo = @do2",
                "order" => "SELECT SONo FROM dbo.SaSO WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND SONo = @order AND IsCurrent = 1",
                "do2-source-range" => "SELECT ID FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK, INDEX(IX_SaDocApplication_Source)) WHERE CompanyCode = @company AND BranchCode = @branch AND SourceDocType = 'DO' AND SourceDocId = @do2",
                "target-range" => "SELECT ID FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_SaDocApplication_TargetLine)) WHERE CompanyCode = @company AND BranchCode = @branch AND TargetDocType = 'INV' AND TargetDocId = @invoice",
                "so-related-range" => "SELECT ID FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK, INDEX(IX_SaDocApplication_RelatedSO)) WHERE CompanyCode = @company AND BranchCode = @branch AND TargetDocType = 'INV' AND RelatedSONo = @order",
                "standalone-related-range" => "SELECT ID FROM dbo.SaDocApplication WITH (UPDLOCK, HOLDLOCK, INDEX(IX_SaDocApplication_RelatedSO)) WHERE CompanyCode = @company AND BranchCode = @branch AND TargetDocType = 'INV' AND RelatedSONo = '' AND RelatedCustRel = 0 AND RelatedSOLine = 0",
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@do1", do1), ("@do2", do2), ("@order", soNo), ("@invoice", invoiceDraft.InvNo!) })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            var lockedValue = await command.ExecuteScalarAsync();
            if (source is "do1" or "do2" or "order") Assert.NotNull(lockedValue);
            var operation = postingInvoice ? invoice.PostAsync([invoiceDraft.InvNo!]) : invoice.RollbackAsync([invoiceDraft.InvNo!]);
            var returnedWhileLocked = false;
            try { returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
            finally { await transaction.RollbackAsync(); }
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returnedWhileLocked, $"The busy {source} must be refused without waiting for its transaction.");
            Assert.False(result.Succeeded);
            Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await AssertStateAsync(!postingInvoice);
        }
        async Task AssertChangedSourceRefusedAsync()
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            invoice.TestHookAfterStandalonePreflight = () =>
            {
                reached.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The multi-line DO change test was not released.");
            };
            var operation = Task.Run(() => invoice.PostAsync([invoiceDraft.InvNo!]));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await db.SaDoDetails.Where(d => d.DoNo == do2)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.SoNo, "CHANGED")));
            }
            finally { release.Set(); }
            try
            {
                var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(result.Succeeded);
                Assert.Contains("changed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                invoice.TestHookAfterStandalonePreflight = null;
                await using var db = await _factory.CreateDbContextAsync();
                await db.SaDoDetails.Where(d => d.DoNo == do2)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.SoNo, string.Empty));
            }
            await AssertStateAsync(false);
        }
        async Task AssertBusyRelatedInvoiceRefusedAsync()
        {
            var other = await invoice.SaveNewAsync(new SaInvoiceSaveRequest
            {
                InvDate = FixedToday, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1",
                Lines = [new SaInvoiceLineRequest
                {
                    ICode = "A100", Qty = 1m, UnitPrice = 30m, FrWarehouse = "MAIN", SoNo = soNo, SoLine = 1
                }]
            });
            Assert.True(other.Succeeded, other.ErrorMessage);
            await using (var holder = await _factory.CreateDbContextAsync())
            await using (var transaction = await holder.Database.BeginTransactionAsync())
            await using (var command = holder.Database.GetDbConnection().CreateCommand())
            {
                command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
                command.CommandText = "SELECT InvNo FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND InvNo = @invoice";
                foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", other.InvNo!) })
                {
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = name;
                    parameter.Value = value;
                    command.Parameters.Add(parameter);
                }
                Assert.NotNull(await command.ExecuteScalarAsync());
                var operation = invoice.PostAsync([invoiceDraft.InvNo!]);
                var returnedWhileLocked = false;
                try { returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
                finally { await transaction.RollbackAsync(); }
                var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(returnedWhileLocked, "A busy related invoice must be refused without waiting.");
                Assert.False(result.Succeeded);
                Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            }
            await AssertStateAsync(false);
            var current = await invoice.GetAsync(other.InvNo!);
            Assert.True(current.Succeeded, current.ErrorMessage);
            var deleted = await invoice.DeleteAsync([new SaInvoiceKeyedRequest { InvNo = other.InvNo!, RowVersion = current.Document!.RowVersion }]);
            Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        }
        async Task AssertFailureAtomicAsync(bool postingInvoice)
        {
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync(postingInvoice
                    ? "ALTER TABLE [SaInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectMultiDoInvoiceState] CHECK ([Status] <> N'POSTED')"
                    : "ALTER TABLE [SaInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectMultiDoInvoiceState] CHECK ([Status] <> N'NEW')");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = postingInvoice ? await invoice.PostAsync([invoiceDraft.InvNo!]) : await invoice.RollbackAsync([invoiceDraft.InvNo!]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "The injected invoice failure must abort the transaction.");
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [SaInvoice] DROP CONSTRAINT [TestRejectMultiDoInvoiceState]");
            }
            await AssertStateAsync(!postingInvoice);
        }

        await AssertStateAsync(false);
        await CloseAndRefuseAsync(postingInvoice: true, revision: 1);
        await ReopenAsync();
        if (checkSqlRace)
        {
            await AssertChangedSourceRefusedAsync();
            await AssertBusySourceRefusedAsync(postingInvoice: true, source: "do1");
            await AssertBusySourceRefusedAsync(postingInvoice: true, source: "do2");
            await AssertBusySourceRefusedAsync(postingInvoice: true, source: "order");
            await AssertBusySourceRefusedAsync(postingInvoice: true, source: "do2-source-range");
            await AssertBusySourceRefusedAsync(postingInvoice: true, source: "target-range");
            await AssertBusySourceRefusedAsync(postingInvoice: true, source: "so-related-range");
            await AssertBusySourceRefusedAsync(postingInvoice: true, source: "standalone-related-range");
            await AssertBusyRelatedInvoiceRefusedAsync();
            await AssertFailureAtomicAsync(postingInvoice: true);
            var posts = await Task.WhenAll(invoice.PostAsync([invoiceDraft.InvNo!]), invoice.PostAsync([invoiceDraft.InvNo!])).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(posts, p => p.Succeeded);
            Assert.Single(posts, p => !p.Succeeded);
        }
        else
        {
            var posted = await invoice.PostAsync([invoiceDraft.InvNo!]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        await AssertStateAsync(true);
        await CloseAndRefuseAsync(postingInvoice: false, revision: 2);
        await ReopenAsync();

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var allocation = await db.SaDocApplications.SingleAsync(a => a.TargetDocType == SaDocTypes.Inv && a.TargetDocId == invoiceDraft.InvNo && a.TargetLineId == 2);
            allocation.RelatedSoNo = "UNEXPECTED";
            await db.SaveChangesAsync();
        }
        var damaged = await invoice.RollbackAsync([invoiceDraft.InvNo!]);
        Assert.False(damaged.Succeeded);
        Assert.Contains("unexpected", damaged.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var allocation = await db.SaDocApplications.SingleAsync(a => a.TargetDocType == SaDocTypes.Inv && a.TargetDocId == invoiceDraft.InvNo && a.TargetLineId == 2);
            allocation.RelatedSoNo = string.Empty;
            await db.SaveChangesAsync();
        }
        await AssertStateAsync(true);
        if (checkSqlRace)
        {
            await AssertBusySourceRefusedAsync(postingInvoice: false, source: "do2");
            await AssertBusySourceRefusedAsync(postingInvoice: false, source: "order");
            await AssertFailureAtomicAsync(postingInvoice: false);
            var rollbacks = await Task.WhenAll(invoice.RollbackAsync([invoiceDraft.InvNo!]), invoice.RollbackAsync([invoiceDraft.InvNo!])).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(rollbacks, r => r.Succeeded);
            Assert.Single(rollbacks, r => !r.Succeeded);
        }
        else
        {
            var rolledBack = await invoice.RollbackAsync([invoiceDraft.InvNo!]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        }
        await AssertStateAsync(false);
        var reposted = await invoice.PostAsync([invoiceDraft.InvNo!]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await AssertStateAsync(true);
        await CloseAndRefuseAsync(postingInvoice: false, revision: 3);
        await AssertSnapshotAsync(1);
        await AssertSnapshotAsync(2);
    }

    [Fact]
    public async Task Future_invoice_linked_to_posted_DO_is_rejected_before_allocation()
    {
        const string doNo = "DO-LINK-0001";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var deliveryOrder = new SaDo
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DoNo = doNo,
                DoDate = FixedToday,
                Status = SaDoStatuses.Posted,
                CustCode = "CUST01",
                Currency = "MYR",
                CurrRate = 1m,
                LocationCode = "SITE",
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                Details =
                [
                    new SaDoDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        DoNo = doNo,
                        Line = 1,
                        SoNo = string.Empty,
                        ICode = "SVC1",
                        IDesc = "Consulting",
                        Qty = 1m,
                        StdQty = 1m,
                        StdUom = "EA",
                        UnitPrice = 10m,
                        Amount = 10m,
                        NetAmount = 10m,
                        StockControl = false
                    }
                ]
            };
            db.SaDos.Add(deliveryOrder);
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday.AddDays(1),
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    ICode = "SVC1",
                    Qty = 1m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN",
                    LinkDo = true,
                    DoNo = doNo,
                    DoLine = 1
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);

        var post = await sut.PostAsync([save.InvNo!]);

        Assert.False(post.Succeeded);
        Assert.Contains("Transaction date", post.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(SaInvoiceStatuses.New, (await verify.SaInvoices.SingleAsync(x => x.InvNo == save.InvNo)).Status);
        Assert.Equal(0, await verify.IvTrxHistories.CountAsync());
    }

    [Fact]
    public async Task Linked_do_invoice_inherits_commercial_slots_and_keeps_frozen_pack()
    {
        const string doNo = "DO-COMM-0001";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaDos.Add(new SaDo
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DoNo = doNo,
                DoDate = FixedToday,
                Status = SaDoStatuses.Posted,
                CustCode = "CUST01",
                Currency = "MYR",
                CurrRate = 1m,
                LocationCode = "SITE",
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                Details =
                [
                    new SaDoDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        DoNo = doNo,
                        Line = 1,
                        SoNo = string.Empty,
                        ICode = "PACK1",
                        IDesc = "Packed item",
                        Qty = 2m,
                        StdQty = 24m,
                        StdPsize = 12m,
                        StdUom = "EA",
                        SellingUom = "BOX",
                        UnitPrice = 10m,
                        ItemDiscount = 10m,
                        ItemDiscount2 = 5m,
                        ItemDiscount3 = 1m,
                        ItemDiscount4 = 2m,
                        ItemDiscount5 = 3m,
                        ItemDiscount6 = 4m,
                        IsInclusive = true,
                        TaxGroup = "SR",
                        OrderType = "STD",
                        OriginalUnitPrice = 12m,
                        OverrideReason = "promo",
                        FrWarehouse = "MAIN",
                        StockControl = true
                    }
                ]
            });
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "PACK1");
            item.StdPackSize = 10m;
            await db.SaveChangesAsync();
        }

        var billable = new SaDoBillableLineDto
        {
            DoNo = doNo,
            Line = 1,
            ICode = "PACK1",
            RemainingBillableQty = 2m,
            UnitPrice = 10m,
            PricingSource = "CUSTOMER_ITEM",
            OriginalUnitPrice = 12m,
            OverrideReason = "promo",
            StdUom = "EA",
            FrWarehouse = "MAIN",
            StockControl = true,
            ItemDiscount = 10m,
            ItemDiscount2 = 5m,
            ItemDiscount3 = 1m,
            ItemDiscount4 = 2m,
            ItemDiscount5 = 3m,
            ItemDiscount6 = 4m,
            IsInclusive = true,
            TaxGroup = "SR",
            OrderType = "STD"
        };
        var request = SaInvoiceLineVm.FromDeliveryOrder(billable).ToRequest();

        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            TaxGrCode = "SR",
            SalesmanCode = "SM1",
            InvName = "Alpha",
            InvAddress1 = "INV ADDR 1",
            InvCity = "INV CITY",
            InvPostalCode = "50000",
            InvCountry = "MY",
            InvTel = "123",
            Lines = [request]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var line = Assert.Single(save.Document!.Lines);
        Assert.Equal(10m, line.UnitPrice);
        Assert.Equal(10m, line.ItemDiscount);
        Assert.Equal(5m, line.ItemDiscount2);
        Assert.Equal(1m, line.ItemDiscount3);
        Assert.Equal(2m, line.ItemDiscount4);
        Assert.Equal(3m, line.ItemDiscount5);
        Assert.Equal(4m, line.ItemDiscount6);
        Assert.Equal(0m, line.ItemDiscAmount);
        Assert.Equal(0m, line.ItemDiscAmount1);
        Assert.True(line.IsInclusive);
        Assert.Equal("SR", line.TaxGrCode);
        Assert.Equal("STD", line.OrderType);
        Assert.Null(line.OriginalUnitPrice);
        Assert.Null(line.OverrideReason);
        Assert.Equal(2m, line.Qty);
        Assert.Equal(24m, line.StdQty);
        Assert.Equal("EA", line.StdUom);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await verify.IvTrxHistories.CountAsync());
    }

    [Fact]
    public async Task C12_so_linked_invoice_keeps_frozen_pack_when_master_selling_uom_changes()
    {
        const string soNo = "SO-C12-0001";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaSos.Add(new SaSo
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                SoNo = soNo,
                CustRel = 1,
                IsCurrent = true,
                LastCustRel = 1,
                SoDate = FixedToday,
                Status = SaSoStatuses.New,
                CustCode = "CUST01",
                Currency = "MYR",
                CurrRate = 1m,
                PayCode = "NET30",
                LocationCode = "SITE",
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                Details =
                [
                    new SaSoDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        SoNo = soNo,
                        Line = 1,
                        CustRel = 1,
                        ICode = "PACK1",
                        IDesc = "Packed item",
                        OrderQty = 2m,
                        BalanceQty = 2m,
                        StdQty = 24m,
                        StdPsize = 12m,
                        StdUom = "EA",
                        SellingUom = "BOX",
                        UnitPrice = 10m,
                        Warehouse = "MAIN",
                        StockControl = true
                    }
                ]
            });
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "PACK1");
            item.SellingUom = "PCS";
            item.StdPackSize = 10m;
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            InvName = "Alpha",
            InvAddress1 = "INV ADDR 1",
            InvCity = "INV CITY",
            InvPostalCode = "50000",
            InvCountry = "MY",
            InvTel = "123",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    ICode = "PACK1",
                    Qty = 2m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN",
                    SoNo = soNo,
                    SoLine = 1
                }
            ]
        });

        Assert.True(save.Succeeded, save.ErrorMessage);
        var line = Assert.Single(save.Document!.Lines);
        Assert.Equal(10m, line.UnitPrice);
        Assert.Equal(2m, line.Qty);
        Assert.Equal(24m, line.StdQty);
        Assert.Equal("EA", line.StdUom);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await verify.IvTrxHistories.CountAsync());
    }

    [Fact]
    public async Task Linked_do_invoice_persists_amount_discount_slots()
    {
        const string doNo = "DO-AMT-0001";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaDos.Add(new SaDo
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DoNo = doNo,
                DoDate = FixedToday,
                Status = SaDoStatuses.Posted,
                CustCode = "CUST01",
                Currency = "MYR",
                CurrRate = 1m,
                LocationCode = "SITE",
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                Details =
                [
                    new SaDoDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        DoNo = doNo,
                        Line = 1,
                        SoNo = string.Empty,
                        ICode = "SVC1",
                        Qty = 5m,
                        StdQty = 5m,
                        StdPsize = 1m,
                        StdUom = "EA",
                        UnitPrice = 20m,
                        ItemDiscAmount = 1m,
                        ItemDiscAmount1 = 2m,
                        TaxGroup = "ZR",
                        OrderType = "EXP",
                        StockControl = false
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        var request = SaInvoiceLineVm.FromDeliveryOrder(new SaDoBillableLineDto
        {
            DoNo = doNo,
            Line = 1,
            ICode = "SVC1",
            RemainingBillableQty = 5m,
            UnitPrice = 20m,
            ItemDiscAmount = 1m,
            ItemDiscAmount1 = 2m,
            TaxGroup = "ZR",
            OrderType = "EXP",
            StockControl = false
        }).ToRequest();

        var save = await CreateSut().SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            Lines = [request]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var line = Assert.Single(save.Document!.Lines);
        Assert.Equal(1m, line.ItemDiscAmount);
        Assert.Equal(2m, line.ItemDiscAmount1);
        Assert.Equal(0m, line.ItemDiscount);
        Assert.Equal("ZR", line.TaxGrCode);
        Assert.Equal("EXP", line.OrderType);
        Assert.Equal(5m, line.StdQty);
    }

    [Fact]
    public async Task Future_invoice_bulk_post_preserves_stop_on_first_failure()
    {
        var sut = CreateSut();
        var validFirst = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        var future = await sut.SaveNewAsync(Request(
            qty: 1m, price: 10m, iCode: "SVC1", date: FixedToday.AddDays(1)));
        var validLast = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(validFirst.Succeeded, validFirst.ErrorMessage);
        Assert.True(future.Succeeded, future.ErrorMessage);
        Assert.True(validLast.Succeeded, validLast.ErrorMessage);

        var result = await sut.PostAsync([validFirst.InvNo!, future.InvNo!, validLast.InvNo!]);

        Assert.False(result.Succeeded);
        Assert.Equal("Posted", result.Posting[0].Outcome);
        Assert.StartsWith("Failed:", result.Posting[1].Outcome, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Not attempted", result.Posting[2].Outcome);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(SaInvoiceStatuses.Posted, (await db.SaInvoices.SingleAsync(x => x.InvNo == validFirst.InvNo)).Status);
        Assert.Equal(SaInvoiceStatuses.New, (await db.SaInvoices.SingleAsync(x => x.InvNo == future.InvNo)).Status);
        Assert.Equal(SaInvoiceStatuses.New, (await db.SaInvoices.SingleAsync(x => x.InvNo == validLast.InvNo)).Status);
    }

    [Fact]
    public async Task End_to_end_create_ship_post_rollback()
    {
        var balId = await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 30m, price: 10m));
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(70m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
            Assert.Equal(SaInvoiceStatuses.Posted, (await db.SaInvoices.SingleAsync()).Status);
            Assert.Equal(IvBatchStatuses.Posted, (await db.IvTrxBatches.SingleAsync(x => x.TrxType == IvTrxTypes.SalesOut)).BatchStatus);
            Assert.Equal(1, await db.IvTrxHistories.CountAsync());
        }

        var rollback = await sut.RollbackAsync([save.InvNo!]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(100m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
            Assert.Equal(SaInvoiceStatuses.New, (await db.SaInvoices.SingleAsync()).Status);
            Assert.Equal(IvBatchStatuses.New, (await db.IvTrxBatches.SingleAsync(x => x.TrxType == IvTrxTypes.SalesOut)).BatchStatus);
            Assert.Equal(0, await db.IvTrxHistories.CountAsync());
            Assert.Equal(balId, await db.IvTrxBatchDetails.Select(x => x.FromBalLocId).SingleAsync());
        }
    }

    [Fact]
    public async Task Service_only_invoice_posts_without_sp()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            Lines = [Line("SVC1", 1m, 50m)]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var post = await sut.PostAsync([save.InvNo!]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await db.IvTrxBatches.CountAsync());
        Assert.Equal(SaInvoiceStatuses.Posted, (await db.SaInvoices.SingleAsync()).Status);
    }

    [Fact]
    public async Task Post_rejects_four_and_stops_after_first_failure()
    {
        await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var a = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        var b = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        var c = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        var d = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        Assert.True((await ShipAsync(sut, a.InvNo!)).Succeeded);

        var four = await sut.PostAsync([a.InvNo!, b.InvNo!, c.InvNo!, d.InvNo!]);
        Assert.False(four.Succeeded);
        Assert.Contains("at most 3", four.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var three = await sut.PostAsync([a.InvNo!, b.InvNo!, c.InvNo!]);
        Assert.False(three.Succeeded);
        Assert.Equal(3, three.Posting.Count);
        Assert.Equal("Posted", three.Posting[0].Outcome);
        Assert.StartsWith("Failed:", three.Posting[1].Outcome);
        Assert.Equal("Not attempted", three.Posting[2].Outcome);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(SaInvoiceStatuses.Posted, (await db.SaInvoices.SingleAsync(x => x.InvNo == a.InvNo)).Status);
        Assert.Equal(SaInvoiceStatuses.New, (await db.SaInvoices.SingleAsync(x => x.InvNo == b.InvNo)).Status);
        Assert.Equal(SaInvoiceStatuses.New, (await db.SaInvoices.SingleAsync(x => x.InvNo == c.InvNo)).Status);
    }

    [Fact]
    public async Task Fault_post_stock_update_rolls_back_invoice_and_stock()
    {
        var balId = await SeedBalLocAsync(100m);
        var posting = CreatePosting();
        var sut = CreateSut(posting);
        var save = await sut.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);

        posting.TestHookAfterMiStockUpdate = () => throw new InvalidOperationException("forced after stock");
        var post = await sut.PostAsync([save.InvNo!]);
        Assert.False(post.Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(100m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
        Assert.Equal(SaInvoiceStatuses.New, (await db.SaInvoices.SingleAsync()).Status);
        Assert.Equal(0, await db.IvTrxHistories.CountAsync());
    }

    [Fact]
    public async Task Fault_before_invoice_status_rolls_back()
    {
        var balId = await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);

        sut.TestHookAfterStockCore = () => throw new InvalidOperationException("forced before status");
        var post = await sut.PostAsync([save.InvNo!]);
        Assert.False(post.Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(100m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
        Assert.Equal(SaInvoiceStatuses.New, (await db.SaInvoices.SingleAsync()).Status);
        Assert.Equal(0, await db.IvTrxHistories.CountAsync());
    }

    [Fact]
    public async Task Fault_after_invoice_status_before_commit_rolls_back()
    {
        var balId = await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);

        sut.TestHookAfterInvoiceStatus = () => throw new InvalidOperationException("forced during status");
        var post = await sut.PostAsync([save.InvNo!]);
        Assert.False(post.Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(100m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
        Assert.Equal(SaInvoiceStatuses.New, (await db.SaInvoices.SingleAsync()).Status);
        Assert.Equal(0, await db.IvTrxHistories.CountAsync());
    }

    [Fact]
    public async Task Fault_rollback_stock_and_status_hooks()
    {
        var balId = await SeedBalLocAsync(100m);
        var posting = CreatePosting();
        var sut = CreateSut(posting);
        var save = await sut.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);
        Assert.True((await sut.PostAsync([save.InvNo!])).Succeeded);

        posting.TestHookAfterMiRollbackStock = () => throw new InvalidOperationException("forced rollback stock");
        var rb1 = await sut.RollbackAsync([save.InvNo!]);
        Assert.False(rb1.Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(90m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
            Assert.Equal(SaInvoiceStatuses.Posted, (await db.SaInvoices.SingleAsync()).Status);
        }

        posting.TestHookAfterMiRollbackStock = null;
        sut.TestHookAfterInvoiceStatus = () => throw new InvalidOperationException("forced rollback status");
        var rb2 = await sut.RollbackAsync([save.InvNo!]);
        Assert.False(rb2.Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(90m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
            Assert.Equal(SaInvoiceStatuses.Posted, (await db.SaInvoices.SingleAsync()).Status);
        }
    }

    [Fact]
    public async Task Dispatch_still_rejects_sp()
    {
        var posting = CreatePosting();
        var result = await posting.PostAsync(IvTrxTypes.SalesOut, [1]);
        Assert.False(result.Succeeded);
        Assert.Contains("not implemented", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Header_snapshots_round_trip_uppercase_names()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            TaxGrCode = "ZR",
            SalesmanCode = "SM1",
            PoNo = "PO-9",
            Remark = "hello remark",
            InvName = "bill name",
            InvAddress1 = "bill addr",
            InvAddress4 = "line 4",
            InvCity = "kl",
            ShipName = "ship name",
            ShipAddress1 = "ship addr",
            Lines = [Line("SVC1", 1m, 10m)]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var doc = save.Document!;
        Assert.Equal("ALPHA", doc.CustName);
        Assert.Equal("BILL NAME", doc.InvName);
        Assert.Equal("BILL ADDR", doc.InvAddress1);
        Assert.Equal("LINE 4", doc.InvAddress4);
        Assert.Equal("KL", doc.InvCity);
        Assert.Equal("SHIP NAME", doc.ShipName);
        Assert.Equal("SHIP ADDR", doc.ShipAddress1);
        Assert.Equal("NET30", doc.PayCode);
        Assert.Equal("ZR", doc.TaxGrCode);
        Assert.Equal("SM1", doc.SalesmanCode);
        Assert.Equal("PO-9", doc.PoNo);
        Assert.Equal("hello remark", doc.Remark);
        Assert.Equal("INV", doc.InvPrefix);
        Assert.Equal(FixedToday.AddDays(30), doc.DueDate);
        Assert.Equal("GLAR01", doc.ArGlCode);
        Assert.Equal("TIN01", doc.BuyerTin);
        Assert.Equal("BRN01", doc.BuyerBrn);
        Assert.Equal("CLASS-S", doc.Lines.Single().Classification);
    }

    [Fact]
    public async Task GetLookups_omits_bulk_items_and_resolve_supplies_classification()
    {
        var sut = CreateSut();
        var lookups = await sut.GetLookupsAsync();

        Assert.True(lookups.Succeeded, lookups.ErrorMessage);
        Assert.Empty(lookups.Items);
        Assert.Empty(lookups.Customers);
        Assert.NotEmpty(lookups.Warehouses);
        Assert.NotEmpty(lookups.TaxGroups);

        var inventory = CreateInventoryLookups();
        var svc1 = await inventory.ResolveItemAsync("SVC1");
        Assert.True(svc1.Succeeded, svc1.ErrorMessage);
        Assert.Equal("CLASS-S", svc1.Item!.Classification);
        var a100 = await inventory.ResolveItemAsync("A100");
        Assert.True(a100.Succeeded, a100.ErrorMessage);
        Assert.Equal("CLASS-A", a100.Item!.Classification);
    }

    [Fact]
    public async Task Save_backfill_requires_commercial_header()
    {
        var sut = CreateSut();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var cust = await db.SaCusts.SingleAsync(x => x.CustCode == "CUST02");
            cust.InvName = null;
            cust.InvAddress1 = null;
            cust.InvCountry = null;
            cust.Country = null;
            cust.AppInvoice = false;
            await db.SaveChangesAsync();
        }

        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, cust: "CUST02", iCode: "SVC1"));
        Assert.False(save.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.Validation, save.ErrorKind);
        Assert.Contains(save.ValidationErrors.Keys, k =>
            k is "InvName" or "InvAddress1" or "InvCountry");
    }

    [Fact]
    public async Task Save_always_takes_buyer_identity_from_the_customer_master()
    {
        var sut = CreateSut();
        // The request carries different values on purpose: the customer master is the source of truth
        // for e-Invoice identity, so the screen cannot pin a stale/incorrect TIN on the document.
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            BuyerTin = "IGNORED-TIN",
            BuyerBrn = "IGNORED-BRN",
            InvEmail = "ignored@invoice.com",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    ICode = "SVC1",
                    Qty = 1m,
                    UnitPrice = 10m,
                    Classification = "KEEP-CLASS"
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        // CUST01 holds TIN01 / BRN01 / alpha@example.com (no dedicated invoice email).
        Assert.Equal("TIN01", save.Document!.BuyerTin);
        Assert.Equal("BRN01", save.Document.BuyerBrn);
        Assert.Equal("alpha@example.com", save.Document.InvEmail);
        // Only Classification is still caller-owned.
        Assert.Equal("KEEP-CLASS", save.Document.Lines.Single().Classification);

        var update = await UpdateDocAsync(sut, save.InvNo!, new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            BuyerTin = "IGNORED-TIN",
            BuyerBrn = "IGNORED-BRN",
            InvEmail = "ignored@invoice.com",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    ICode = "SVC1",
                    Qty = 1m,
                    UnitPrice = 10m,
                    Classification = "KEEP-CLASS"
                }
            ]
        });
        Assert.True(update.Succeeded, update.ErrorMessage);
        Assert.Equal("TIN01", update.Document!.BuyerTin);
        Assert.Equal("BRN01", update.Document.BuyerBrn);
        Assert.Equal("alpha@example.com", update.Document.InvEmail);
        Assert.Equal("KEEP-CLASS", update.Document.Lines.Single().Classification);
    }

    [Fact]
    public async Task Save_follows_the_customer_master_when_the_profile_is_corrected()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal("TIN01", save.Document!.BuyerTin);

        // Fixing the profile is enough: the next save (and the submit claim) picks the corrected identity
        // up, with no rollback/unpost of anything already on the document.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var cust = await db.SaCusts.SingleAsync(x => x.CustCode == "CUST01");
            cust.TinNo = "TIN-FIXED";
            cust.CustBrn = "BRN-FIXED";
            cust.RegType = "NRIC";
            await db.SaveChangesAsync();
        }

        var update = await UpdateDocAsync(sut, save.InvNo!, Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(update.Succeeded, update.ErrorMessage);
        Assert.Equal("TIN-FIXED", update.Document!.BuyerTin);
        Assert.Equal("BRN-FIXED", update.Document.BuyerBrn);
    }

    [Fact]
    public async Task Save_missing_pay_term_sets_DueDate_to_InvDate()
    {
        var sut = CreateSut();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvMsCodes.Add(new IvMsCode { Code = "COD", Name = "Cash", CodeType = IvMsCodeTypes.PayCode });
            await db.SaveChangesAsync();
        }

        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "COD",
            SalesmanCode = "SM1",
            Lines = [Line("SVC1", 1m, 10m)]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal(FixedToday, save.Document!.DueDate);
    }

    [Fact]
    public void HasTax_epsilon_boundaries()
    {
        Assert.False(SaInvoiceService.HasTax(0.00m));
        Assert.False(SaInvoiceService.HasTax(-0.009m));
        Assert.True(SaInvoiceService.HasTax(0.01m));
        Assert.True(SaInvoiceService.HasTax(-0.01m));
    }

    [Fact]
    public async Task Missing_company_context_fails_closed()
    {
        var tenant = new Mock<IInventoryTenantContext>();
        tenant.Setup(x => x.TryBranchScope()).Returns((InventoryTenantScope?)null);
        tenant.Setup(x => x.TryWriteScope()).Returns((InventoryTenantScope?)null);

        var sut = CreateSut(tenant: tenant.Object);
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.False(save.Succeeded);
        Assert.Contains("company", save.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Post_skips_TaxGlCode_when_taxes_below_epsilon()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            TaxGrCode = "NOTAXGL",
            Lines = [Line("SVC1", 1m, 10m)]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv = await db.SaInvoices.SingleAsync(x => x.InvNo == save.InvNo);
            inv.Taxes = 0.009m;
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.True(post.Succeeded, post.ErrorMessage);
    }

    [Fact]
    public async Task Post_fails_TaxGl_when_taxes_at_epsilon_without_TaxGlCode()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            TaxGrCode = "NOTAXGL",
            Lines = [Line("SVC1", 1m, 10m)]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv = await db.SaInvoices.SingleAsync(x => x.InvNo == save.InvNo);
            inv.Taxes = 0.01m;
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.False(post.Succeeded);
        Assert.Equal(SaInvoicePostReasonCodes.TaxGlMissing, post.Posting[0].ReasonCode);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(SaInvoiceStatuses.New, (await db.SaInvoices.SingleAsync(x => x.InvNo == save.InvNo)).Status);
        }
    }

    [Fact]
    public async Task Post_fails_blank_classification_on_stock_line()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var detail = await db.SaInvoiceDetails.SingleAsync(x => x.InvNo == save.InvNo);
            detail.Classification = " ";
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.False(post.Succeeded);
        Assert.Equal(SaInvoicePostReasonCodes.LineClassification, post.Posting[0].ReasonCode);
    }

    [Fact]
    public async Task Post_allows_freeline_without_classification()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var detail = await db.SaInvoiceDetails.SingleAsync(x => x.InvNo == save.InvNo);
            detail.ICode = null;
            detail.Classification = null;
            detail.Amount = 0m;
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.True(post.Succeeded, post.ErrorMessage);
    }

    [Fact]
    public async Task Post_whitespace_TIN_and_BRN_fails_BuyerId()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv = await db.SaInvoices.SingleAsync(x => x.InvNo == save.InvNo);
            inv.BuyerTin = "   ";
            inv.BuyerBrn = "\t";
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.False(post.Succeeded);
        Assert.Equal(SaInvoicePostReasonCodes.BuyerId, post.Posting[0].ReasonCode);
    }

    [Fact]
    public async Task Post_accepts_TIN_with_surrounding_whitespace()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv = await db.SaInvoices.SingleAsync(x => x.InvNo == save.InvNo);
            inv.BuyerTin = "  TIN-OK  ";
            inv.BuyerBrn = null;
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([save.InvNo!]);
        Assert.True(post.Succeeded, post.ErrorMessage);
    }

    [Fact]
    public async Task Post_whitespace_or_inactive_salesman_fails()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv = await db.SaInvoices.SingleAsync(x => x.InvNo == save.InvNo);
            inv.SalesmanCode = "   ";
            await db.SaveChangesAsync();
        }

        var postWs = await sut.PostAsync([save.InvNo!]);
        Assert.False(postWs.Succeeded);
        Assert.Equal(SaInvoicePostReasonCodes.SalesmanInvalid, postWs.Posting[0].ReasonCode);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv = await db.SaInvoices.SingleAsync(x => x.InvNo == save.InvNo);
            inv.SalesmanCode = "SMINACTIVE";
            await db.SaveChangesAsync();
        }

        var postInactive = await sut.PostAsync([save.InvNo!]);
        Assert.False(postInactive.Succeeded);
        Assert.Equal(SaInvoicePostReasonCodes.SalesmanInvalid, postInactive.Posting[0].ReasonCode);
    }

    [Fact]
    public async Task Post_concurrent_second_post_returns_concurrency()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var first = await sut.PostAsync([save.InvNo!]);
        Assert.True(first.Succeeded, first.ErrorMessage);

        var second = await sut.PostAsync([save.InvNo!]);
        Assert.False(second.Succeeded);
        Assert.Equal(SaInvoicePostReasonCodes.Concurrency, second.Posting[0].ReasonCode);
    }

    [Fact]
    public async Task Cross_company_invoice_not_found()
    {
        var demo = CreateSut();
        var save = await demo.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var other = CreateSut(tenant: InventoryTenantTestHelper.CreateTenantContext(company: "OTHER"));
        var get = await other.GetAsync(save.InvNo!);
        Assert.False(get.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.NotFound, get.ErrorKind);

        var post = await other.PostAsync([save.InvNo!]);
        Assert.False(post.Succeeded);
        Assert.Contains("not found", post.Posting[0].ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetCustomerDefaults_AppInvoice_AppShip_true_false_null()
    {
        var sut = CreateSut();
        var nullish = await sut.GetCustomerDefaultsAsync("CUST01", FixedToday);
        Assert.True(nullish.Succeeded, nullish.ErrorMessage);
        Assert.Equal("INV ADDR 1", nullish.CustomerDefaults!.InvAddress1);
        Assert.Null(nullish.CustomerDefaults.InvAddress4);
        Assert.Equal("SHIP ADDR 1", nullish.CustomerDefaults.ShipAddress1);
        Assert.Empty(nullish.CustomerDefaults.ShipToAddresses);

        var useMain = await sut.GetCustomerDefaultsAsync("CUSTAPP", FixedToday);
        Assert.True(useMain.Succeeded, useMain.ErrorMessage);
        Assert.Equal("Apply Main", useMain.CustomerDefaults!.InvName);
        Assert.Equal("MAIN BILL 1", useMain.CustomerDefaults.InvAddress1);
        Assert.Equal("MAIN BILL 4", useMain.CustomerDefaults.InvAddress4);
        Assert.Equal("Apply Main", useMain.CustomerDefaults.ShipName);
        Assert.Equal("MAIN BILL 1", useMain.CustomerDefaults.ShipAddress1);

        var shipTo = useMain.CustomerDefaults.ShipToAddresses;
        Assert.Equal(2, shipTo.Count);
        Assert.Equal(1, shipTo[0].Line);
        Assert.Equal(2, shipTo[1].Line);
        Assert.Equal("WH-A", shipTo[0].DeliverTo);
        Assert.Equal("Warehouse A", shipTo[0].AddName);
        Assert.Equal("SHIPTO A1", shipTo[0].Address1);
        Assert.Null(shipTo[0].Address4); // Address4 deliberately omitted — no ShipAddress4
        Assert.DoesNotContain(shipTo, x => string.Equals(x.AddName, "Other Co Addr", StringComparison.Ordinal));

        var useSpec = await sut.GetCustomerDefaultsAsync("CUSTSPEC", FixedToday);
        Assert.True(useSpec.Succeeded, useSpec.ErrorMessage);
        Assert.Equal("Bill To Spec", useSpec.CustomerDefaults!.InvName);
        Assert.Equal("SPEC BILL 1", useSpec.CustomerDefaults.InvAddress1);
        Assert.Null(useSpec.CustomerDefaults.InvAddress4);
        Assert.Equal("Ship To Spec", useSpec.CustomerDefaults.ShipName);
        Assert.Equal("SPEC SHIP 1", useSpec.CustomerDefaults.ShipAddress1);
    }

    [Fact]
    public async Task GetCustomerDefaults_trims_cust_code_and_scopes_company()
    {
        var sut = CreateSut();
        var trimmed = await sut.GetCustomerDefaultsAsync("  CUSTAPP  ", FixedToday);
        Assert.True(trimmed.Succeeded, trimmed.ErrorMessage);
        Assert.Equal("CUSTAPP", trimmed.CustomerDefaults!.CustCode);
        Assert.Equal(2, trimmed.CustomerDefaults.ShipToAddresses.Count);
        Assert.DoesNotContain(
            trimmed.CustomerDefaults.ShipToAddresses,
            x => string.Equals(x.AddName, "Other Co Addr", StringComparison.Ordinal));

        var other = CreateSut(tenant: InventoryTenantTestHelper.CreateTenantContext(company: "OTHER"));
        var otherDefaults = await other.GetCustomerDefaultsAsync("CUSTAPP", FixedToday);
        Assert.True(otherDefaults.Succeeded, otherDefaults.ErrorMessage);
        Assert.Single(otherDefaults.CustomerDefaults!.ShipToAddresses);
        Assert.Equal("Other Co Addr", otherDefaults.CustomerDefaults.ShipToAddresses[0].AddName);
    }

    [Fact]
    public async Task GetCustomerDefaults_mixed_flags_independent()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaCusts.Add(new SaCust
            {
                CompanyCode = "DEMO",
                CustCode = "CUSTMIX",
                CustName = "Mixed Flags",
                Currency = "MYR",
                PayCode = "NET30",
                SalesmanCode = "SM1",
                GlCode = "GLARMIX",
                TinNo = "TINMIX",
                Email = "mix@example.com",
                AppInvoice = true,
                AppShip = false,
                Address1 = "MAIN MIX 1",
                Address4 = "MAIN MIX 4",
                City = "MAIN MIX CITY",
                Country = "MY",
                Tel = "777",
                InvName = "INV SHOULD IGNORE",
                InvAddress1 = "INV IGNORE",
                ShipName = "Dedicated Ship",
                ShipAddress1 = "DED SHIP 1",
                ShipCity = "DED CITY",
                ShipCountry = "MY",
                IsActive = true,
                RowVersion = [8, 0, 0, 0, 0, 0, 0, 0]
            });
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var result = await sut.GetCustomerDefaultsAsync("CUSTMIX", FixedToday);
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal("Mixed Flags", result.CustomerDefaults!.InvName);
        Assert.Equal("MAIN MIX 1", result.CustomerDefaults.InvAddress1);
        Assert.Equal("MAIN MIX 4", result.CustomerDefaults.InvAddress4);
        Assert.Equal("Dedicated Ship", result.CustomerDefaults.ShipName);
        Assert.Equal("DED SHIP 1", result.CustomerDefaults.ShipAddress1);
    }

    [Fact]
    public async Task ResolveCurrencyRate_picks_latest_window_and_rejects_foreign_rate_one()
    {
        var sut = CreateSut();
        var usd = await sut.ResolveCurrencyRateAsync("USD", FixedToday);
        Assert.True(usd.Succeeded, usd.ErrorMessage);
        Assert.Equal(4.5m, usd.CurrRate);
        Assert.True(usd.CurrRateValid);

        var eur = await sut.ResolveCurrencyRateAsync("EUR", FixedToday);
        Assert.False(eur.Succeeded);
        Assert.Contains("cannot be 1", eur.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Customer_change_does_not_renumber_and_wipes_sp()
    {
        await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal("INV2609-0001", save.InvNo);
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);

        var update = await UpdateDocAsync(sut, save.InvNo!, Request(qty: 5m, price: 10m, cust: "CUST02"));
        Assert.True(update.Succeeded, update.ErrorMessage);
        Assert.Equal("INV2609-0001", update.InvNo);
        Assert.Equal("BETA", update.Document!.CustName);
        Assert.Equal("INV", update.Document.InvPrefix);
        Assert.Empty(update.Document.Shipment);
    }

    [Fact]
    public async Task CustName_server_owned_and_prefix_from_numbering_table()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, cust: "CUST02"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal("INV2609-0001", save.InvNo);
        Assert.Equal("INV", save.Document!.InvPrefix);
        Assert.Equal("BETA", save.Document.CustName);
    }

    [Fact]
    public async Task Header_tax_fallback_and_taxable_reject()
    {
        var sut = CreateSut();
        var ok = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUSTTAX",
            Currency = "MYR",
            PayCode = "NET30",
            TaxGrCode = "SR",
            Lines = [Line("SVC1", 1m, 100m)]
        });
        Assert.True(ok.Succeeded, ok.ErrorMessage);
        Assert.Null(ok.Document!.Lines[0].TaxGrCode);
        Assert.Equal(6m, ok.Document.Lines[0].TaxAmt);
        Assert.Equal(106m, ok.Document.TotAmnt);

        var bad = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUSTTAX",
            Currency = "MYR",
            PayCode = "NET30",
            Lines = [Line("SVC1", 1m, 100m)]
        });
        Assert.False(bad.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.Validation, bad.ErrorKind);
        Assert.True(bad.ValidationErrors.ContainsKey("TaxGrCode"));
    }

    [Fact]
    public async Task Submitted_zero_price_and_pack_gl_from_master()
    {
        var sut = CreateSut();
        var zero = await sut.SaveNewAsync(Request(qty: 2m, price: 0m, iCode: "PACK1"));
        Assert.True(zero.Succeeded, zero.ErrorMessage);
        Assert.Equal(0m, zero.Document!.Lines[0].UnitPrice);
        Assert.Equal(24m, zero.Document.Lines[0].StdQty);
        Assert.Equal("GLPACK", zero.Document.Lines[0].SellingGlCode);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "PACK1");
            item.StdPackSize = 10m;
            item.SellingGlCode = "GLNEW";
            await db.SaveChangesAsync();
        }

        var updated = await UpdateDocAsync(sut, zero.InvNo!, Request(qty: 2m, price: 0m, iCode: "PACK1"));
        Assert.True(updated.Succeeded, updated.ErrorMessage);
        Assert.Equal(20m, updated.Document!.Lines[0].StdQty);
        Assert.Equal("GLNEW", updated.Document.Lines[0].SellingGlCode);
        Assert.Equal(0m, updated.Document.Lines[0].UnitPrice);
    }

    [Fact]
    public async Task Discount_domain_rejects_mixed_negative_and_over_100()
    {
        var sut = CreateSut();
        var mixed = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    ICode = "SVC1",
                    Qty = 1m,
                    UnitPrice = 100m,
                    ItemDiscount = 10m,
                    ItemDiscAmount = 1m
                }
            ]
        });
        Assert.False(mixed.Succeeded);
        Assert.True(mixed.ValidationErrors.Keys.Any(k => k.Contains("ItemDiscount", StringComparison.OrdinalIgnoreCase)));

        var negative = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    ICode = "SVC1",
                    Qty = 1m,
                    UnitPrice = 100m,
                    ItemDiscAmount = -1m
                }
            ]
        });
        Assert.False(negative.Succeeded);

        var over = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    ICode = "SVC1",
                    Qty = 1m,
                    UnitPrice = 100m,
                    ItemDiscount = 101m
                }
            ]
        });
        Assert.False(over.Succeeded);
    }

    [Fact]
    public async Task PayCode_required_on_update_and_LocalAmount_uses_server_fx()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, cust: "CUSTUSD", currency: "USD"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal(4.5m, save.Document!.CurrRate);
        Assert.Equal(45m, save.Document.Lines[0].LocalAmount);

        var missingPay = await UpdateDocAsync(sut, save.InvNo!, new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUSTUSD",
            Currency = "USD",
            PayCode = null,
            Lines = [Line("SVC1", 1m, 10m)]
        });
        Assert.False(missingPay.Succeeded);
        Assert.True(missingPay.ValidationErrors.ContainsKey("PayCode"));
    }

    [Fact]
    public async Task RequiresConfirmation_does_not_bump_rowversion_and_hook_rolls_back()
    {
        await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var first = await ShipAsync(sut, save.InvNo!);
        Assert.True(first.Succeeded, first.ErrorMessage);
        var version = first.Document!.RowVersion.ToArray();
        var detailCount = first.Document.Shipment.Count;
        Assert.True(detailCount > 0);

        var confirm = await ShipAsync(sut, save.InvNo!, overwriteExisting: false, rowVersion: version);
        Assert.True(confirm.RequiresConfirmation);
        Assert.Equal(SaInvoiceErrorKind.Confirmation, confirm.ErrorKind);
        Assert.True(version.SequenceEqual(confirm.Document!.RowVersion));

        sut.TestHookAfterSpDelete = () => throw new InvalidOperationException("forced mid rebuild");
        var failed = await ShipAsync(sut, save.InvNo!, overwriteExisting: true, rowVersion: version);
        Assert.False(failed.Succeeded);

        var after = await sut.GetAsync(save.InvNo!);
        Assert.True(version.SequenceEqual(after.Document!.RowVersion));
        Assert.Equal(detailCount, after.Document.Shipment.Count);
    }

    [Fact]
    public async Task Shared_pool_two_lines_of_6_against_lot_of_10()
    {
        var balId = await SeedBalLocAsync(10m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            Lines = [Line("A100", 6m, 10m), Line("A100", 6m, 10m)]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);

        var ship = await ShipAsync(sut, save.InvNo!);
        Assert.True(ship.Succeeded, ship.ErrorMessage);
        Assert.False(ship.Document!.ShipmentComplete);
        Assert.Equal(6m, ship.Document.Shipment.Where(x => x.Line == 1).Sum(x => x.FrStdQty));
        Assert.Equal(4m, ship.Document.Shipment.Where(x => x.Line == 2).Sum(x => x.FrStdQty));
        Assert.Equal(balId, ship.Document.Shipment[0].FromBalLocId);
    }

    [Fact]
    public async Task No_candidate_fifo_succeeds_incomplete_with_ST000051()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var ship = await ShipAsync(sut, save.InvNo!);
        Assert.True(ship.Succeeded, ship.ErrorMessage);
        Assert.False(ship.Document!.ShipmentComplete);
        Assert.Empty(ship.Document.Shipment);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await db.IvTrxBatchDetails.CountAsync());
    }

    [Fact]
    public async Task Idempotent_CreateOrReplace_does_not_accumulate_details()
    {
        await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);
        var again = await ShipAsync(sut, save.InvNo!, overwriteExisting: true);
        Assert.True(again.Succeeded, again.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(1, await db.IvTrxBatches.CountAsync(x => x.TrxType == IvTrxTypes.SalesOut));
        Assert.Equal(1, await db.IvTrxBatchDetails.CountAsync());
        Assert.Equal(10m, await db.IvTrxBatchDetails.SumAsync(x => x.FrStdQty ?? 0m));
    }

    [Fact]
    public async Task Two_tenant_LocationCode_reservations_do_not_cross()
    {
        await SeedBalLocAsync(10m, locationCode: "SITE");
        await SeedBalLocAsync(10m, locationCode: "OTHER", lot: "L-OTHER");

        var numbering = new FakeDocumentNumberingService();
        var site = CreateSut(location: "SITE", numbering: numbering);
        var other = CreateSut(location: "OTHER", numbering: numbering);

        var saveA = await site.SaveNewAsync(Request(qty: 6m, price: 10m));
        Assert.True(saveA.Succeeded, saveA.ErrorMessage);
        Assert.True((await ShipAsync(site, saveA.InvNo!)).Succeeded);

        var saveB = await other.SaveNewAsync(Request(qty: 6m, price: 10m));
        Assert.True(saveB.Succeeded, saveB.ErrorMessage);
        Assert.NotEqual(saveA.InvNo, saveB.InvNo);
        var shipB = await ShipAsync(other, saveB.InvNo!);
        Assert.True(shipB.Succeeded, shipB.ErrorMessage);
        Assert.Equal(6m, shipB.Document!.Shipment.Sum(x => x.FrStdQty));
        Assert.True(shipB.Document.ShipmentComplete);
    }

    [Fact]
    public async Task Edit_short_submit_fails_and_preserves_reservation()
    {
        var balId = await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);
        var version = (await sut.GetAsync(save.InvNo!)).Document!.RowVersion;

        var failed = await sut.ReplaceShipmentLineAsync(
            save.InvNo!,
            1,
            [new SaInvoiceShipmentLotRequest { FromBalLocId = balId, IssueQty = 8m }],
            version);
        Assert.False(failed.Succeeded);
        Assert.Contains("must equal", failed.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var after = await sut.GetAsync(save.InvNo!);
        Assert.Equal(10m, after.Document!.Shipment.Sum(x => x.FrStdQty));
    }

    [Fact]
    public async Task Edit_overlapping_lot_excludes_old_reservation_from_sum()
    {
        // Lot of 10: A reserved 4, B reserved 4. APPLY A 4→6 must exclude A's old 4 from SUM
        // (without exclude, available would be 2 and APPLY would fail).
        var balId = await SeedBalLocAsync(10m);
        var numbering = new FakeDocumentNumberingService();
        var sut = CreateSut(numbering: numbering);

        var saveA = await sut.SaveNewAsync(Request(qty: 6m, price: 10m));
        Assert.True(saveA.Succeeded, saveA.ErrorMessage);
        Assert.True((await ShipAsync(sut, saveA.InvNo!)).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var detail = await db.IvTrxBatchDetails.SingleAsync(x => x.InvNo == saveA.InvNo);
            detail.FrStdQty = 4m;
            await db.SaveChangesAsync();
        }

        var saveB = await sut.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(saveB.Succeeded, saveB.ErrorMessage);
        Assert.True((await ShipAsync(sut, saveB.InvNo!)).Succeeded);

        var version = (await sut.GetAsync(saveA.InvNo!)).Document!.RowVersion;
        var apply = await sut.ReplaceShipmentLineAsync(
            saveA.InvNo!,
            1,
            [new SaInvoiceShipmentLotRequest { FromBalLocId = balId, IssueQty = 6m }],
            version);
        Assert.True(apply.Succeeded, apply.ErrorMessage);
        Assert.Equal(6m, apply.Document!.Shipment.Sum(x => x.FrStdQty));
        Assert.Single(apply.Document.Shipment);
    }

    [Fact]
    public async Task Stale_APPLY_fails_with_CurrentAvailableQty_4_and_preserves_submitted_qty()
    {
        var balId = await SeedBalLocAsync(10m);
        var numbering = new FakeDocumentNumberingService();
        var sut = CreateSut(numbering: numbering);

        var saveA = await sut.SaveNewAsync(Request(qty: 8m, price: 10m));
        Assert.True((await ShipAsync(sut, saveA.InvNo!)).Succeeded);

        var edit = await sut.GetShipmentEditAsync(saveA.InvNo!, 1);
        Assert.True(edit.Succeeded, edit.ErrorMessage);
        Assert.Equal(10m, edit.Document!.Shipment.Single().CurrentAvailableQty);

        // Concurrent change after GetEdit: shrink A's reservation and let B take 6.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var detail = await db.IvTrxBatchDetails.SingleAsync(x => x.InvNo == saveA.InvNo);
            detail.FrStdQty = 4m;
            await db.SaveChangesAsync();
        }

        var saveB = await sut.SaveNewAsync(Request(qty: 6m, price: 10m));
        Assert.True((await ShipAsync(sut, saveB.InvNo!)).Succeeded);

        var version = (await sut.GetAsync(saveA.InvNo!)).Document!.RowVersion;
        var failed = await sut.ReplaceShipmentLineAsync(
            saveA.InvNo!,
            1,
            [new SaInvoiceShipmentLotRequest { FromBalLocId = balId, IssueQty = 8m }],
            version);
        Assert.False(failed.Succeeded);
        Assert.Equal(4m, failed.Document!.Shipment.Single().CurrentAvailableQty);
        Assert.Equal(8m, failed.Document.Shipment.Single().FrStdQty);

        var after = await sut.GetAsync(saveA.InvNo!);
        Assert.Equal(4m, after.Document!.Shipment.Sum(x => x.FrStdQty));
    }

    [Fact]
    public async Task Duplicate_FromBalLocId_on_one_line_rejected()
    {
        var balId = await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);
        var version = (await sut.GetAsync(save.InvNo!)).Document!.RowVersion;

        var failed = await sut.ReplaceShipmentLineAsync(
            save.InvNo!,
            1,
            [
                new SaInvoiceShipmentLotRequest { FromBalLocId = balId, IssueQty = 6m },
                new SaInvoiceShipmentLotRequest { FromBalLocId = balId, IssueQty = 4m }
            ],
            version);
        Assert.False(failed.Succeeded);
        Assert.Contains("Duplicate", failed.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(10m, (await sut.GetAsync(save.InvNo!)).Document!.Shipment.Sum(x => x.FrStdQty));
    }

    [Fact]
    public async Task Stale_Post_fails_when_other_NEW_SP_over_reserves_before_locks()
    {
        var balId = await SeedBalLocAsync(10m);
        var numbering = new FakeDocumentNumberingService();
        var sut = CreateSut(numbering: numbering);

        var saveA = await sut.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True((await ShipAsync(sut, saveA.InvNo!)).Succeeded);

        // Simulate another NEW SP that reserved 6 on the same slice before Post locks.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var aBatch = await db.IvTrxBatches.SingleAsync(x => x.RefNo == saveA.InvNo);
            var spoiler = new IvTrxBatch
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = aBatch.BatchNo + 1,
                TrxDtTime = FixedToday,
                TrxType = IvTrxTypes.SalesOut,
                BatchStatus = IvBatchStatuses.New,
                RefNo = "SPOIL-INV",
                LocationCode = "SITE",
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "admin"
            };
            spoiler.Details.Add(new IvTrxBatchDetail
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = spoiler.BatchNo,
                TrxLineNo = 1,
                TrxType = IvTrxTypes.SalesOut,
                ICode = "A100",
                FrWarehouse = "MAIN",
                FrLocation = "BIN1",
                FrLotNo = string.Empty,
                FrStdQty = 6m,
                FrStdUom = "EA",
                IStatus = "ACTIVE",
                FromBalLocId = balId,
                InvNo = "SPOIL-INV",
                SoLineNo = 1,
                LocationCode = "SITE"
            });
            db.IvTrxBatches.Add(spoiler);
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([saveA.InvNo!]);
        Assert.False(post.Succeeded);
        Assert.Contains(post.Posting, x => !x.Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var invoice = await db.SaInvoices.SingleAsync(x => x.InvNo == saveA.InvNo);
            Assert.Equal(SaInvoiceStatuses.New, invoice.Status);
            var batch = await db.IvTrxBatches.SingleAsync(x => x.RefNo == saveA.InvNo);
            Assert.Equal(IvBatchStatuses.New, batch.BatchStatus);
            Assert.Equal(10m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
        }
    }

    [Fact]
    public async Task Overwrite_releases_ineligible_old_lot()
    {
        var oldId = await SeedBalLocAsync(10m, lot: "OLD", transDate: FixedToday.AddDays(-2));
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m));
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var old = await db.IvBalLocs.SingleAsync(x => x.Id == oldId);
            old.IStatus = "DAMAGED";
            await db.SaveChangesAsync();
        }

        var newer = await SeedBalLocAsync(20m, lot: "NEW", transDate: FixedToday.AddDays(-1));
        var rebuild = await ShipAsync(sut, save.InvNo!, overwriteExisting: true);
        Assert.True(rebuild.Succeeded, rebuild.ErrorMessage);
        Assert.DoesNotContain(rebuild.Document!.Shipment, x => x.FromBalLocId == oldId);
        Assert.Contains(rebuild.Document.Shipment, x => x.FromBalLocId == newer);
    }

    [Fact]
    public async Task DecPoint_header_rounds_to_zero_decimals()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1.005m, price: 10m, cust: "CUSTDEC"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal(10.05m, save.Document!.Lines[0].Amount);
        Assert.Equal(10m, save.Document.TotAmnt);
    }

    [Fact]
    public async Task Invoice_delete_requires_rowversion()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var noToken = await sut.DeleteAsync([new SaInvoiceKeyedRequest { InvNo = save.InvNo! }]);
        Assert.False(noToken.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.Concurrency, noToken.ErrorKind);

        var stale = await sut.DeleteAsync(
            [new SaInvoiceKeyedRequest { InvNo = save.InvNo!, RowVersion = [9, 9, 9, 9, 9, 9, 9, 9] }]);
        Assert.False(stale.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.Concurrency, stale.ErrorKind);

        var ok = await sut.DeleteAsync(
            [new SaInvoiceKeyedRequest { InvNo = save.InvNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.True(ok.Succeeded, ok.ErrorMessage);
    }

    [Fact]
    public async Task Invoice_rollback_blocked_by_posted_credit_note()
    {
        var sut = CreateSut();
        await SeedBalLocAsync(10m);
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);
        Assert.True((await sut.PostAsync([save.InvNo!])).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaCdns.Add(new SaCdn
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DocNo = "CN0001",
                DocDate = FixedToday,
                Status = CdnStatuses.Posted,
                Type = CdnTypes.CreditNote,
                CustCode = "CUST01",
                InvNo = save.InvNo
            });
            await db.SaveChangesAsync();
        }

        var rollback = await sut.RollbackAsync([save.InvNo!]);
        Assert.False(rollback.Succeeded);
        Assert.Contains("CN0001", rollback.Posting[0].ErrorMessage ?? string.Empty);
    }

    /// <summary>
    /// The e-Invoice payload is frozen while the document is in flight or live at MyInvois. An unpost
    /// would leave a MyInvois document pointing at an invoice the ERP no longer treats as posted, so
    /// rollback is refused with the same locked set the edit/delete paths use.
    /// </summary>
    [Theory]
    [InlineData(EInvoiceStatuses.Submitting)]
    [InlineData(EInvoiceStatuses.Submitted)]
    [InlineData(EInvoiceStatuses.Valid)]
    public async Task Invoice_rollback_is_blocked_while_the_einvoice_is_locked(string irbmStatus)
    {
        var sut = CreateSut();
        await SeedBalLocAsync(10m);
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);
        Assert.True((await sut.PostAsync([save.InvNo!])).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE SaInvoice SET IrbmStatus = {0}, RowVersion = randomblob(8)", irbmStatus);
        }

        var rollback = await sut.RollbackAsync([save.InvNo!]);

        Assert.False(rollback.Succeeded);
        Assert.Contains("e-Invoice status", rollback.Posting[0].ErrorMessage ?? string.Empty);

        // Nothing moved: the invoice is still posted and the stock batch is untouched.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(SaInvoiceStatuses.Posted, (await db.SaInvoices.SingleAsync()).Status);
            Assert.Equal(IvBatchStatuses.Posted,
                (await db.IvTrxBatches.SingleAsync(x => x.TrxType == IvTrxTypes.SalesOut)).BatchStatus);
        }
    }

    [Fact]
    public async Task Invoice_rollback_is_allowed_once_the_einvoice_is_cancelled()
    {
        var sut = CreateSut();
        await SeedBalLocAsync(10m);
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.InvNo!)).Succeeded);
        Assert.True((await sut.PostAsync([save.InvNo!])).Succeeded);

        // CANCELLED is not in the locked set: the MyInvois document is no longer live.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE SaInvoice SET IrbmStatus = 'CANCELLED', RowVersion = randomblob(8)");
        }

        var rollback = await sut.RollbackAsync([save.InvNo!]);

        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(SaInvoiceStatuses.New, (await db.SaInvoices.SingleAsync()).Status);
        }
    }

    [Fact]
    public async Task Invoice_delete_blocked_by_draft_credit_note()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaCdns.Add(new SaCdn
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DocNo = "CN0009",
                DocDate = FixedToday,
                Status = CdnStatuses.New,
                Type = CdnTypes.CreditNote,
                CustCode = "CUST01",
                InvNo = save.InvNo
            });
            await db.SaveChangesAsync();
        }

        var del = await sut.DeleteAsync(
            [new SaInvoiceKeyedRequest { InvNo = save.InvNo!, RowVersion = save.Document!.RowVersion }]);
        Assert.False(del.Succeeded);
        Assert.Contains("CN0009", del.ErrorMessage ?? string.Empty);
    }

    [Fact]
    public async Task Direct_invoice_stock_valuation_keeps_its_sales_owner_through_rollback()
    {
        var balId = await SeedBalLocAsync(15m, FixedToday.AddDays(-1));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 3m);
        }
        var sut = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true));
        var saved = await sut.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.True((await ShipAsync(sut, saved.InvNo!)).Succeeded);
        var posted = await sut.PostAsync([saved.InvNo!]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var history = await db.IvTrxHistories.SingleAsync(h =>
                h.TrxType == IvTrxTypes.SalesOut && h.EntryRole == "ORIGINAL");
            Assert.Equal(saved.InvNo, history.InvNo);
            Assert.Equal((short)1, history.SoLineNo);
            var fact = Assert.Single((await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [history]))[history.Id]);
            Assert.Equal("SA_INVOICE", fact.SourceDocumentType);
            Assert.Equal(saved.InvNo, fact.SourceDocumentNo);
            Assert.Equal("1", fact.SourceDocumentLine);
            Assert.Equal(12m, fact.CostAmount);
        }
        var rollback = await sut.RollbackAsync([saved.InvNo!]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(45m, (await final.StockCostStates.SingleAsync()).InventoryValue);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Backdated_purchase_invoice_reprices_direct_sale_and_rolls_back(decimal invoicePrice) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(invoicePrice);

    [Fact]
    public Task Backdated_purchase_invoice_before_sale_respects_disabled_replay() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, enabled: false);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_changed_direct_sale() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, damageSale: true);

    [Theory]
    [InlineData(false, false, 11)]
    [InlineData(false, false, 9)]
    [InlineData(false, true, 11)]
    [InlineData(true, false, 11)]
    [InlineData(true, true, 11)]
    public Task Backdated_purchase_invoice_reprices_sale_and_inventory_issue(
        bool viaDelivery, bool issueBeforeSale, decimal invoicePrice) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(invoicePrice, laterIssue: true,
            viaDelivery: viaDelivery, billingMode: viaDelivery ? 1 : 0, issueBeforeSale: issueBeforeSale);

    [Theory]
    [InlineData(false, 11)]
    [InlineData(false, 9)]
    [InlineData(true, 11)]
    public Task Backdated_purchase_invoice_reprices_sale_and_two_inventory_issues(bool viaDelivery, decimal invoicePrice) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(invoicePrice, laterIssue: true, splitIssue: true,
            viaDelivery: viaDelivery, billingMode: viaDelivery ? 1 : 0);

    [Fact]
    public Task Backdated_purchase_invoice_replays_sale_and_ninety_nine_issues_at_boundary() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterIssue: true, maxMixed: true);

    [Fact]
    public Task Purchase_invoice_before_sale_and_issue_reprices_both_on_rollback() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterIssue: true, purchaseBeforeSale: true);

    [Fact]
    public Task Backdated_purchase_invoice_before_sale_and_issue_respects_disabled_replay() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterIssue: true, enabled: false);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_damaged_sale_issue_cost() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterIssue: true, damageMixedIssue: true);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_mixed_sale_issue_and_return_draft() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterIssue: true, returnDraft: true);

    [Theory]
    [InlineData(false, 11)]
    [InlineData(false, 9)]
    [InlineData(true, 11)]
    public Task Backdated_purchase_invoice_reprices_sale_and_receipt(bool viaDelivery, decimal invoicePrice) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(invoicePrice, laterReceipt: true,
            viaDelivery: viaDelivery, billingMode: viaDelivery ? 1 : 0);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Backdated_purchase_invoice_rejects_receipt_before_sale(bool viaDelivery) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterReceipt: true, receiptBeforeSale: true,
            viaDelivery: viaDelivery, billingMode: viaDelivery ? 1 : 0);

    [Fact]
    public Task Backdated_purchase_invoice_reprices_sale_issue_and_receipt() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterReceipt: true, laterIssue: true);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_damaged_sale_receipt() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterReceipt: true, damageLaterReceipt: true);

    [Fact]
    public Task Backdated_purchase_invoice_before_sale_receipt_respects_disabled_replay() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterReceipt: true, enabled: false);

    [Theory]
    [InlineData(false, 11)]
    [InlineData(false, 9)]
    [InlineData(true, 11)]
    [InlineData(true, 9)]
    public Task Backdated_purchase_invoice_reprices_sale_and_later_goods_receipt(bool viaDelivery, decimal invoicePrice) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(invoicePrice, laterGoodsReceipt: true,
            viaDelivery: viaDelivery, billingMode: viaDelivery ? 1 : 0);

    [Fact]
    public Task Backdated_purchase_invoice_reprices_sale_issue_and_later_goods_receipt() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterGoodsReceipt: true, laterIssue: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Purchase_invoice_before_sale_and_goods_receipt_reprices_on_rollback(bool viaDelivery) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, purchaseBeforeSale: true, laterGoodsReceipt: true,
            viaDelivery: viaDelivery, billingMode: viaDelivery ? 1 : 0);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_goods_receipt_before_sale() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterGoodsReceipt: true, receiptBeforeSale: true);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_damaged_goods_receipt_after_sale() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterGoodsReceipt: true, damageLaterReceipt: true);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_sale_with_return_draft() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, returnDraft: true);

    [Fact]
    public Task Purchase_invoice_before_direct_sale_reprices_sale_on_rollback() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, purchaseBeforeSale: true);

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Purchase_invoice_before_canceled_sale_reprices_both_legs_on_rollback_and_repost(decimal invoicePrice) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(invoicePrice, purchaseBeforeSale: true, verifyCanceledSaleReplay: true);

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Backdated_purchase_invoice_after_canceled_sale_posts_and_rolls_back(decimal invoicePrice) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(invoicePrice, reverseSaleBeforePurchase: true,
            verifyInitialCanceledSaleReplay: true);

    [Theory]
    [InlineData("disabled")]
    [InlineData("sale-line")]
    [InlineData("closed")]
    [InlineData("later-receipt")]
    public Task Backdated_purchase_invoice_after_canceled_sale_rejects_unproven_evidence(string refusal) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, enabled: refusal != "disabled",
            reverseSaleBeforePurchase: true, verifyInitialCanceledSaleReplay: true,
            laterReceipt: refusal == "later-receipt", receiptBeforeSale: refusal == "later-receipt",
            canceledSaleReplayRefusal: refusal);

    [Fact]
    public Task Backdated_purchase_invoice_after_canceled_sale_respects_qa_hold() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, reverseSaleBeforePurchase: true,
            verifyInitialCanceledSaleReplay: true, canceledSaleReplayRefusal: "qa-hold");

    [Theory]
    [InlineData("audit")]
    [InlineData("settlement")]
    public Task Backdated_purchase_invoice_after_canceled_sale_rejects_damaged_audit(string damage) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, reverseSaleBeforePurchase: true,
            verifyInitialCanceledSaleReplay: true, canceledSaleReplayRefusal: damage);

    [Fact]
    public Task Purchase_invoice_canceled_sale_replay_respects_disabled_flag() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, enabled: false, purchaseBeforeSale: true,
            verifyCanceledSaleReplay: true);

    [Theory]
    [InlineData("sale-line")]
    [InlineData("closed")]
    public Task Purchase_invoice_canceled_sale_replay_rejects_changed_or_closed_evidence(string refusal) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, purchaseBeforeSale: true,
            verifyCanceledSaleReplay: true, canceledSaleReplayRefusal: refusal);

    [Fact]
    public Task Purchase_invoice_canceled_sale_replay_rejects_later_receipt() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, purchaseBeforeSale: true, laterReceipt: true,
            receiptBeforeSale: true, verifyCanceledSaleReplay: true, canceledSaleReplayRefusal: "later-receipt");

    [Fact]
    public Task Purchase_invoice_canceled_sale_repost_rejects_damaged_audit() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, purchaseBeforeSale: true,
            verifyCanceledSaleReplay: true, canceledSaleReplayRefusal: "audit");

    [Fact]
    public Task Purchase_invoice_canceled_sale_replay_preserves_qa_hold() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, purchaseBeforeSale: true,
            verifyCanceledSaleReplay: true, canceledSaleReplayRefusal: "qa-hold");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Purchase_invoice_rollback_after_sale_cancellation_is_blocked_atomically(bool viaDelivery) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, purchaseBeforeSale: true, verifyCanceledSaleCost: true,
            viaDelivery: viaDelivery, billingMode: viaDelivery ? 1 : 0);

    [Fact]
    public Task Backdated_purchase_invoice_after_sale_cancellation_is_blocked_atomically() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, reverseSaleBeforePurchase: true,
            viaDelivery: true, billingMode: 1);

    [Fact]
    public Task Purchase_invoice_during_canceled_sale_is_blocked_atomically() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, reverseSaleBeforePurchase: true, invoiceAtSaleDate: true);

    [Theory]
    [InlineData("reversal-role")]
    [InlineData("sale-epoch")]
    public Task Backdated_purchase_invoice_with_damaged_canceled_sale_is_blocked_atomically(string damage) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, reverseSaleBeforePurchase: true, damagedCanceledSale: damage);

    [Fact]
    public Task Zero_variance_purchase_invoice_after_sale_cancellation_can_post_and_rollback() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(10m, reverseSaleBeforePurchase: true);

    [Fact]
    public Task Sales_return_after_backdated_purchase_invoice_uses_corrected_sale_cost() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, returnAfterPurchase: true);

    [Theory]
    [InlineData(false, 11)]
    [InlineData(false, 9)]
    [InlineData(true, 11)]
    [InlineData(true, 9)]
    public Task Backdated_purchase_invoice_reprices_delivery_and_rolls_back(bool billed, decimal invoicePrice) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(invoicePrice, viaDelivery: true, billingMode: billed ? 1 : 0);

    [Fact]
    public Task Purchase_invoice_before_delivery_reprices_cost_on_rollback() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, viaDelivery: true, purchaseBeforeSale: true);

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Backdated_purchase_invoice_reprices_partially_billed_delivery_and_rolls_back(decimal invoicePrice) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(invoicePrice, viaDelivery: true, billingMode: 2);

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Backdated_purchase_invoice_reprices_two_partial_invoices_on_one_delivery_and_rolls_back(decimal invoicePrice) =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(invoicePrice, viaDelivery: true, billingMode: 3);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_damaged_delivery_billing() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, viaDelivery: true, billingMode: 1, damageApplication: true);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_delivery_billing_changed_after_planning() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, viaDelivery: true, billingMode: 1, changeBillingAfterPlan: true);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_damaged_delivery_line() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, viaDelivery: true, damageSale: true);

    [Fact]
    public Task Backdated_purchase_invoice_delivery_replay_blocks_damaged_audit() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, viaDelivery: true, billingMode: 1, damageReplayAudit: true);

    [Fact]
    public Task Backdated_purchase_invoice_before_delivery_respects_disabled_replay() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, viaDelivery: true, enabled: false);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_return_draft_on_billed_delivery() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, viaDelivery: true, billingMode: 1, returnDraft: true);

    [Fact]
    public Task Sales_return_after_backdated_purchase_invoice_uses_corrected_delivery_cost() =>
        ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, viaDelivery: true, billingMode: 1, returnAfterPurchase: true);

    [Theory]
    [InlineData("CN", 2, 48, 32, 16)]
    [InlineData("DN", 2, 72, 48, 24)]
    public async Task Backdated_purchase_credit_note_reprices_partially_billed_delivery_and_rolls_back(
        string cdnType, decimal unitAdj, decimal expectedDoCogs, decimal expectedFinalValue, decimal expectedPerInvoiceCogs)
    {
        var day1 = new DateTime(2026, 9, 1, 8, 0, 0);
        var day2 = new DateTime(2026, 9, 1, 9, 0, 0);
        var day3 = new DateTime(2026, 9, 1, 10, 0, 0);
        var day5 = FixedToday;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
            db.PoSuppliers.Add(new PoSupplier
            {
                CompanyCode = "DEMO", BranchCode = "HQ", SuppCode = "SUP01", SuppName = "Supplier",
                Currency = "MYR", GlCode = "AP001", IsActive = true, RowVersion = Guid.NewGuid().ToByteArray()
            });
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-CDN-DO", PoRelNo = 1, PoDate = day1,
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-CDN-DO", PoRelNo = 1, Line = 1,
                ICode = "A100", IDesc = "Item A", OneTime = false, PoQty = 10m, PoPurQty = 10m,
                RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m, OverRecvQty = 0m, InvoicedQty = 0m,
                StdUom = "EA", PurchaseUom = "EA", PackSz = 1m, PoUnitPrice = 10m,
                Amount = 100m, NetAmount = 100m, CurCode = "MYR"
            });
            await db.SaveChangesAsync();
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = Access();
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);

        // 1. GR 10 @ 10 on day1 -> stock 10 @ 10 = 100
        var gr = new IvGoodsReceiptService(_factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(day5), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var grDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = day1, RefNo = "GR-CDN-DO",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-CDN-DO", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(grDraft.Succeeded, grDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([grDraft.BatchNo])).Succeeded);

        // 2. PI 10 @ 10 on day2
        var pi = new PoInvoiceService(_factory, tenant, access.Object, new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(day5), new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var piDraft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = day2, VendorCode = "SUP01", InvNo = "SUP-PI-CDNDO",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest { PoNo = "PO-CDN-DO", PoRelNo = 1, PoLineNo = 1, ICode = "A100", IDesc = "Item A", Qty = 10m, UnitPrice = 10m, SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR" }]
        });
        Assert.True(piDraft.Succeeded, piDraft.ErrorMessage);
        var piDoc = (await pi.GetAsync(piDraft.DocNo!)).Document!;
        Assert.True((await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = piDoc.DocNo, RowVersion = piDoc.RowVersion }])).Succeeded);

        // 3. Ship DO of 6 on day5 -> COGS = 60, remaining = 4 @ 10 = 40; bill partially via TWO invoices (2 + 2)
        var doRepo = new SaDoRepository();
        var soRepo = new SaSoRepository();
        var postingRepo = new IvStockPostingRepository();
        var doService = new SaDoService(_factory, tenant, access.Object,
            new FakeDocumentNumberingService(), new FixedCurrentDateService(day5),
            doRepo, new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
            posting, new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
            soRepo, new SaDocApplicationService(soRepo, doRepo),
            new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
        var doDraft = await doService.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = day5, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
            Lines = [new SaDoLineRequest { ICode = "A100", Qty = 6m, UnitPrice = 25m, FrWarehouse = "MAIN" }]
        });
        Assert.True(doDraft.Succeeded, doDraft.ErrorMessage);
        var doToken = (await doService.GetAsync(doDraft.DoNo!)).Document!.RowVersion;
        var doShip = await doService.AddShipmentAsync(doDraft.DoNo!, false, doToken);
        Assert.True(doShip.Succeeded, doShip.ErrorMessage);
        doToken = (await doService.GetAsync(doDraft.DoNo!)).Document!.RowVersion;
        Assert.True((await doService.PostAsync([new SaDoKeyedRequest { DoNo = doDraft.DoNo!, RowVersion = doToken }])).Succeeded);

        var invService = CreateSut(posting: posting, currentDate: new FixedCurrentDateService(day5),
            numbering: new FakeDocumentNumberingService());
        async Task<string> PostPartialLinkedInvoiceAsync(decimal qty)
        {
            var invDraft = await invService.SaveNewAsync(new SaInvoiceSaveRequest
            {
                InvDate = day5, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1",
                Lines = [new SaInvoiceLineRequest
                {
                    ICode = "A100", Qty = qty, UnitPrice = 25m, FrWarehouse = "MAIN",
                    LinkDo = true, DoNo = doDraft.DoNo, DoLine = 1
                }]
            });
            Assert.True(invDraft.Succeeded, invDraft.ErrorMessage);
            var posted = await invService.PostAsync([invDraft.InvNo!]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            return invDraft.InvNo!;
        }
        var inv1 = await PostPartialLinkedInvoiceAsync(2m);
        var inv2 = await PostPartialLinkedInvoiceAsync(2m);

        // 4. Backdated financial PO_CDN on day3 (before DO on day5) reprices DO + both partial invoices
        var cdn = new PoCdnService(_factory, tenant, access.Object, new FakePoCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(day5), new PoCdnRepository(),
            new PoInvoiceRepository(), postingRepo, new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), posting, NullLogger<PoCdnService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            cdnCostAdjustments: new PurchaseCdnCostAdjustmentService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var cdnDraft = await cdn.SaveNewAsync(new PoCdnSaveRequest
        {
            Type = cdnType, DocDate = day3, VendorCode = "SUP01", InvNo = piDoc.DocNo,
            ReturnStock = false, Currency = "MYR", ReasonCode = "PRICE_ADJUSTMENT",
            SupplierDocNo = $"SUP-{cdnType}-DO", SupplierDocDate = day3, TaxGrCode = "SR",
            Lines = [new PoCdnLineRequest { InvLineNo = 1, ICode = "A100", Qty = 10m, UnitPrice = unitAdj, ItemGlCode = "GLPUR" }]
        });
        Assert.True(cdnDraft.Succeeded, cdnDraft.ErrorMessage);

        async Task<PoCdnKeyedRequest> CdnKeyAsync()
        {
            var doc = (await cdn.GetAsync(cdnDraft.DocNo!)).Document!;
            return new PoCdnKeyedRequest { DocNo = doc.DocNo, RowVersion = doc.RowVersion };
        }
        var gpService = new SalesGrossProfitInquiryService(_factory, tenant);
        var valQuery = new StockValuationQueryService(_factory, tenant);

        async Task AssertCogsAsync(decimal doCogs, decimal finalValue, decimal perInvCogs)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((4m, finalValue), (state.OnHandBaseQty, state.InventoryValue));
            var spHistory = await db.IvTrxHistories.SingleAsync(h => h.TrxType == IvTrxTypes.SalesOut && h.InvNo == doDraft.DoNo && h.EntryRole == "ORIGINAL");
            var activeFacts = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [spHistory]))[spHistory.Id];
            Assert.Equal(doCogs, Assert.Single(activeFacts).CostAmount);

            var row1 = Assert.Single((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = inv1 })).Rows);
            var row2 = Assert.Single((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = inv2 })).Rows);
            Assert.True(row1.CogsResolved);
            Assert.True(row2.CogsResolved);
            Assert.Equal(perInvCogs, row1.Cogs);
            Assert.Equal(perInvCogs, row2.Cogs);
            Assert.Equal(perInvCogs, (await valQuery.GetInvoiceCogsAsync(inv1)).TotalCogs);
            Assert.Equal(perInvCogs, (await valQuery.GetInvoiceCogsAsync(inv2)).TotalCogs);
        }

        await AssertCogsAsync(60m, 40m, 20m);
        await AssertIncompleteSalesCostEvidenceIsUnresolvedAsync(
            "SA_DO", doDraft.DoNo!, [inv1, inv2], 3m, 7m);
        await AssertCogsAsync(60m, 40m, 20m);

        // A sealed shipment cannot prove the current Sales owner if its DO
        // has reverted to NEW while the linked invoices remain posted.
        async Task AssertUnavailableDeliveryAsync()
        {
            foreach (var invoiceNo in new[] { inv1, inv2 })
            {
                var row = Assert.Single((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = invoiceNo })).Rows);
                Assert.False(row.CogsResolved);
                Assert.False((await valQuery.GetInvoiceCogsAsync(invoiceNo)).IsFullyResolved);
                Assert.False((await new CostingDiagnosticService(_factory, tenant, access.Object)
                    .ProveInvoiceCogsAsync(invoiceNo)).IsFullyProven);
            }
        }
        await using (var db = await _factory.CreateDbContextAsync())
            await db.SaDos.Where(x => x.DoNo == doDraft.DoNo)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, SaDoStatuses.New));
        try
        {
            await AssertUnavailableDeliveryAsync();
        }
        finally
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.SaDos.Where(x => x.DoNo == doDraft.DoNo)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, SaDoStatuses.Posted));
        }
        await using (var db = await _factory.CreateDbContextAsync())
            await db.SaDos.Where(x => x.DoNo == doDraft.DoNo)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.DeletedAtUtc, (DateTime?)day5));
        try
        {
            await AssertUnavailableDeliveryAsync();
        }
        finally
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.SaDos.Where(x => x.DoNo == doDraft.DoNo)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.DeletedAtUtc, (DateTime?)null));
        }
        await AssertCogsAsync(60m, 40m, 20m);

        // Each invoice can be smaller than the delivery while their combined
        // posted quantity exceeds it. A full-sized invoice can be overbilled too.
        try
        {
            async Task AssertUnresolvedAsync(string invoiceNo)
            {
                var page = await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = invoiceNo });
                var row = Assert.Single(page.Rows);
                Assert.False(row.CogsResolved);
                Assert.Null(row.Cogs);
                Assert.Equal(1, page.Totals.UnresolvedLineCount);
                var cost = await valQuery.GetInvoiceCogsAsync(invoiceNo);
                Assert.False(cost.IsFullyResolved);
                Assert.False(Assert.Single(cost.Lines).IsResolved);
                var proof = await new CostingDiagnosticService(_factory, tenant, access.Object)
                    .ProveInvoiceCogsAsync(invoiceNo);
                Assert.False(proof.IsFullyProven);
            }
            foreach (var (firstQty, secondQty) in new[] { (2m, 5m), (6m, 2m) })
            {
                await using (var db = await _factory.CreateDbContextAsync())
                {
                    await db.SaInvoiceDetails.Where(x => x.InvNo == inv1)
                        .ExecuteUpdateAsync(set => set.SetProperty(x => x.StdQty, firstQty));
                    await db.SaInvoiceDetails.Where(x => x.InvNo == inv2)
                        .ExecuteUpdateAsync(set => set.SetProperty(x => x.StdQty, secondQty));
                }
                foreach (var invoiceNo in new[] { inv1, inv2 })
                    await AssertUnresolvedAsync(invoiceNo);
            }
            await using (var db = await _factory.CreateDbContextAsync())
            {
                await db.SaInvoiceDetails.Where(x => x.InvNo == inv1)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.StdQty, 2m));
                await db.SaInvoiceDetails.Where(x => x.InvNo == inv2)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.DoLine, (short?)null));
            }
            await AssertUnresolvedAsync(inv1);

            // A draft must not be counted as a posted billing, and querying the draft itself
            // must not report resolved or proven COGS.
            await using (var db = await _factory.CreateDbContextAsync())
            {
                await db.SaInvoiceDetails.Where(x => x.InvNo == inv2)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.DoLine, (short?)1)
                        .SetProperty(x => x.StdQty, 5m));
                await db.SaInvoices.Where(x => x.InvNo == inv2)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, SaInvoiceStatuses.New));
            }
            Assert.True(Assert.Single((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = inv1 })).Rows).CogsResolved);
            Assert.True((await valQuery.GetInvoiceCogsAsync(inv1)).IsFullyResolved);
            Assert.True((await new CostingDiagnosticService(_factory, tenant, access.Object).ProveInvoiceCogsAsync(inv1)).IsFullyProven);
            Assert.Empty((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = inv2 })).Rows);
            var draftInv2Cogs = await valQuery.GetInvoiceCogsAsync(inv2);
            Assert.False(draftInv2Cogs.IsFullyResolved, "A NEW linked-DO invoice must not report resolved COGS.");
            Assert.Equal(0m, draftInv2Cogs.TotalCogs);
            var draftInv2Proof = await new CostingDiagnosticService(_factory, tenant, access.Object).ProveInvoiceCogsAsync(inv2);
            Assert.False(draftInv2Proof.IsFullyProven, "A NEW linked-DO invoice must not pass COGS proof.");
            Assert.Equal(0m, Assert.Single(draftInv2Proof.Lines).Cogs);

            // An archived invoice must likewise be excluded from posted delivery billing and COGS proof.
            await using (var db = await _factory.CreateDbContextAsync())
            {
                await db.SaInvoices.Where(x => x.InvNo == inv2)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, SaInvoiceStatuses.Posted)
                        .SetProperty(x => x.DeletedAtUtc, new DateTime(2026, 9, 8, 0, 0, 0, DateTimeKind.Utc)));
            }
            Assert.True(Assert.Single((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = inv1 })).Rows).CogsResolved);
            Assert.True((await valQuery.GetInvoiceCogsAsync(inv1)).IsFullyResolved);
            Assert.True((await new CostingDiagnosticService(_factory, tenant, access.Object).ProveInvoiceCogsAsync(inv1)).IsFullyProven);
            Assert.Empty((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = inv2 })).Rows);
            var archivedInv2Cogs = await valQuery.GetInvoiceCogsAsync(inv2);
            Assert.False(archivedInv2Cogs.IsFullyResolved, "An archived invoice must not report resolved COGS.");
            Assert.Equal(0m, archivedInv2Cogs.TotalCogs);
            var archivedInv2Proof = await new CostingDiagnosticService(_factory, tenant, access.Object).ProveInvoiceCogsAsync(inv2);
            Assert.False(archivedInv2Proof.IsFullyProven, "An archived invoice must not pass COGS proof.");
            Assert.Equal(0m, Assert.Single(archivedInv2Proof.Lines).Cogs);
        }
        finally
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.SaInvoiceDetails.Where(x => x.InvNo == inv1 || x.InvNo == inv2)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.StdQty, 2m).SetProperty(x => x.DoLine, (short?)1));
            await db.SaInvoices.Where(x => x.InvNo == inv2)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, SaInvoiceStatuses.Posted)
                    .SetProperty(x => x.DeletedAtUtc, (DateTime?)null));
        }
        await AssertCogsAsync(60m, 40m, 20m);
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var post = await cdn.PostAsync([await CdnKeyAsync()]);
            Assert.True(post.Succeeded, post.ErrorMessage);
            await AssertCogsAsync(expectedDoCogs, expectedFinalValue, expectedPerInvoiceCogs);

            var rollback = await cdn.RollbackAsync([await CdnKeyAsync()]);
            Assert.True(rollback.Succeeded, rollback.ErrorMessage);
            await AssertCogsAsync(60m, 40m, 20m);
        }

        // The Inventory return identifies INV1 and its line even though both
        // invoices share the delivery's outbound valuation fact.
        var stockReturn = InventoryLedgerTestFixture.CreateStockReturn(_factory, day5);
        var savedReturn = await stockReturn.SaveNewAsync(new IvStockReturnSaveRequest
        {
            TrxDate = day5,
            Lines = [new IvStockReturnLineRequest
            {
                SourceInvNo = inv1, SourceInvoiceLine = 1, ICode = "A100",
                ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 1m,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = IvReturnReasons.Return
            }]
        });
        Assert.True(savedReturn.Succeeded, savedReturn.ErrorMessage);
        var salesNote = new SaCdnService(_factory, tenant, access.Object,
            new FakeCdnDocumentNumberingService(), new RunningNumberService(),
            new FixedCurrentDateService(day5), new SaCdnRepository(), new SaInvoiceRepository(),
            postingRepo, new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            posting, NullLogger<SaCdnService>.Instance);
        string? salesNoteNo = null;
        async Task<SaCdnKeyedRequest> SalesNoteKeyAsync()
        {
            var document = (await salesNote.GetAsync(salesNoteNo!)).Document!;
            return new SaCdnKeyedRequest { DocNo = salesNoteNo!, RowVersion = document.RowVersion };
        }
        bool sqlServer;
        await using (var db = await _factory.CreateDbContextAsync())
            sqlServer = db.Database.IsSqlServer();
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var posted = await stockReturn.PostAsync([savedReturn.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            var first = Assert.Single((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = inv1 })).Rows);
            var second = Assert.Single((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = inv2 })).Rows);
            Assert.True(first.CogsResolved);
            Assert.True(second.CogsResolved);
            Assert.Equal(10m, first.Cogs);
            Assert.Equal(20m, second.Cogs);
            if (cycle == 0)
            {
                var blockedInvoiceRollback = await invService.RollbackAsync([inv1]);
                Assert.False(blockedInvoiceRollback.Succeeded,
                    "An invoice with a posted standalone stock return must not be rolled back.");
                Assert.Contains("stock return", blockedInvoiceRollback.ErrorMessage ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase);
                var removeReturn = await stockReturn.RollbackAsync([savedReturn.BatchNo]);
                Assert.True(removeReturn.Succeeded, removeReturn.ErrorMessage);
                if (sqlServer)
                {
                    var startRace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var invoiceRace = Task.Run(async () =>
                    {
                        await startRace.Task;
                        return await invService.RollbackAsync([inv1]);
                    });
                    var returnRace = Task.Run(async () =>
                    {
                        await startRace.Task;
                        return await stockReturn.PostAsync([savedReturn.BatchNo]);
                    });
                    startRace.SetResult();
                    await Task.WhenAll(invoiceRace, returnRace);
                    var invoiceResult = await invoiceRace;
                    var returnResult = await returnRace;
                    Assert.NotEqual(invoiceResult.Succeeded, returnResult.Succeeded);
                    if (returnResult.Succeeded)
                    {
                        Assert.True((await stockReturn.RollbackAsync([savedReturn.BatchNo])).Succeeded);
                        var invoiceRollback = await invService.RollbackAsync([inv1]);
                        Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
                    }
                }
                else
                {
                    var invoiceRollback = await invService.RollbackAsync([inv1]);
                    Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
                }
                // While INV1 is genuinely rolled back to NEW (delivery still POSTED), COGS readers
                // must report INV1 unresolved/unproven with 0 COGS while INV2 stays unaffected.
                Assert.Empty((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = inv1 })).Rows);
                var rolledBackInv1Cogs = await valQuery.GetInvoiceCogsAsync(inv1);
                Assert.False(rolledBackInv1Cogs.IsFullyResolved);
                Assert.Equal(0m, rolledBackInv1Cogs.TotalCogs);
                var rolledBackInv1Proof = await new CostingDiagnosticService(_factory, tenant, access.Object).ProveInvoiceCogsAsync(inv1);
                Assert.False(rolledBackInv1Proof.IsFullyProven);
                Assert.Equal(0m, Assert.Single(rolledBackInv1Proof.Lines).Cogs);
                var invoiceRepost = await invService.PostAsync([inv1]);
                Assert.True(invoiceRepost.Succeeded, invoiceRepost.ErrorMessage);
                var restoreReturn = await stockReturn.PostAsync([savedReturn.BatchNo]);
                Assert.True(restoreReturn.Succeeded, restoreReturn.ErrorMessage);

                // The delivery supplied six units, but INV1 billed only two.
                // A separate Inventory return has already returned one of them.
                var draftNote = await salesNote.SaveNewAsync(new SaCdnSaveRequest
                {
                    Type = "CN", DocDate = day5, CustCode = "CUST01", Currency = "MYR",
                    InvNo = inv1, SalesmanCode = "SM1", ReturnStock = true,
                    Lines = [new SaCdnLineRequest
                    {
                        ICode = "A100", Qty = 2m, UnitPrice = 25m, SourceInvLine = 1,
                        FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
                    }]
                });
                Assert.True(draftNote.Succeeded, draftNote.ErrorMessage);
                salesNoteNo = draftNote.DocNo!;
                var overReturned = await salesNote.PostAsync([await SalesNoteKeyAsync()]);
                Assert.False(overReturned.Succeeded,
                    "The return must not exceed the quantity billed on this invoice line.");
                Assert.Contains("remaining", overReturned.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await using (var db = await _factory.CreateDbContextAsync())
                {
                    Assert.Equal((5m, 50m), ((await db.StockCostStates.SingleAsync()).OnHandBaseQty,
                        (await db.StockCostStates.SingleAsync()).InventoryValue));
                    Assert.Equal(5m, (await db.IvBalLocs.SingleAsync()).StdQty);
                    Assert.Single(await db.SalesReturnCostAllocations.Where(a => a.ReversesAllocationId == null
                        && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id)).ToListAsync());
                    Assert.Equal(ErpWeb.Core.Sales.SaCdnStatuses.New,
                        (await db.SaCdns.SingleAsync(x => x.DocNo == salesNoteNo)).Status);
                }
                int activeReturnHistoryId;
                await using (var db = await _factory.CreateDbContextAsync())
                {
                    var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == savedReturn.BatchNo
                        && h.EntryRole == "ORIGINAL"
                        && !db.IvTrxHistories.Any(r => r.ReversesHistoryId == h.Id));
                    Assert.Equal(inv1, history.InvNo);
                    activeReturnHistoryId = history.Id;
                    await db.IvTrxHistories.Where(h => h.Id == history.Id)
                        .ExecuteUpdateAsync(set => set.SetProperty(h => h.InvNo, (string?)null));
                }
                var unknownFirst = Assert.Single((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = inv1 })).Rows);
                var unknownSecond = Assert.Single((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = inv2 })).Rows);
                Assert.False(unknownFirst.CogsResolved);
                Assert.False(unknownSecond.CogsResolved);
                Assert.Null(unknownFirst.Cogs);
                Assert.Null(unknownSecond.Cogs);
                await using var restore = await _factory.CreateDbContextAsync();
                await restore.IvTrxHistories.Where(h => h.Id == activeReturnHistoryId)
                    .ExecuteUpdateAsync(set => set.SetProperty(h => h.InvNo, inv1));
            }
            var rollback = await stockReturn.RollbackAsync([savedReturn.BatchNo]);
            Assert.True(rollback.Succeeded, rollback.ErrorMessage);
            await AssertCogsAsync(60m, 40m, 20m);
        }

        if (sqlServer)
        {
            // A writer holding the source invoice must not deadlock a return
            // which already holds the branch stock lock.
            await using (var lockedDb = await _factory.CreateDbContextAsync())
            await using (var lockedTx = await lockedDb.Database.BeginTransactionAsync())
            {
                const string salesCompany = "DEMO";
                const string salesBranch = "HQ";
                await lockedDb.SaInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK)
                    WHERE CompanyCode = {salesCompany} AND BranchCode = {salesBranch} AND InvNo = {inv1}")
                    .AsNoTracking().ToArrayAsync();
                var busy = await stockReturn.PostAsync([savedReturn.BatchNo]);
                Assert.False(busy.Succeeded);
                Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await lockedTx.RollbackAsync();
            }
            await AssertCogsAsync(60m, 40m, 20m);

            salesNote.TestHookAfterStockIn = () => throw new InvalidOperationException("Injected return failure");
            try
            {
                var failed = await salesNote.PostAsync([await SalesNoteKeyAsync()]);
                Assert.False(failed.Succeeded);
            }
            finally { salesNote.TestHookAfterStockIn = null; }
            await AssertCogsAsync(60m, 40m, 20m);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Empty(await db.SalesReturnCostAllocations.Where(a => a.ReversesAllocationId == null
                    && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id)).ToListAsync());
                var noteRef = SaCdnSpRefs.ToRefNo(salesNoteNo!);
                Assert.False(await db.IvTrxBatches.AnyAsync(b => b.RefNo == noteRef));
            }

            // Both documents are individually eligible, but together exceed
            // INV1's two units. Only one may commit.
            var noteKey = await SalesNoteKeyAsync();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stockTask = Task.Run(async () =>
            {
                await start.Task;
                return await stockReturn.PostAsync([savedReturn.BatchNo]);
            });
            var noteTask = Task.Run(async () =>
            {
                await start.Task;
                return await salesNote.PostAsync([noteKey]);
            });
            start.SetResult();
            await Task.WhenAll(stockTask, noteTask);
            var stockResult = await stockTask;
            var noteResult = await noteTask;
            Assert.NotEqual(stockResult.Succeeded, noteResult.Succeeded);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var expectedQty = stockResult.Succeeded ? 5m : 6m;
                var state = await db.StockCostStates.SingleAsync();
                Assert.Equal((expectedQty, expectedQty * 10m), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(expectedQty, (await db.IvBalLocs.SingleAsync()).StdQty);
            }
            if (stockResult.Succeeded)
            {
                Assert.True((await stockReturn.RollbackAsync([savedReturn.BatchNo])).Succeeded);
                var valid = await salesNote.PostAsync([await SalesNoteKeyAsync()]);
                Assert.True(valid.Succeeded, valid.ErrorMessage);
            }
        }
        else
        {
            // Reversing the first return restores the full two-unit allowance.
            var valid = await salesNote.PostAsync([await SalesNoteKeyAsync()]);
            Assert.True(valid.Succeeded, valid.ErrorMessage);
        }
        var noteRollback = await salesNote.RollbackAsync([await SalesNoteKeyAsync()]);
        Assert.True(noteRollback.Succeeded, noteRollback.ErrorMessage);
        await AssertCogsAsync(60m, 40m, 20m);

        // Force-close retains the posted shipment, so its cost remains valid.
        var doForClose = (await doService.GetAsync(doDraft.DoNo!)).Document!;
        var closedDo = await doService.ForceCloseAsync([new SaDoKeyedRequest
        {
            DoNo = doDraft.DoNo!, RowVersion = doForClose.RowVersion
        }]);
        Assert.True(closedDo.Succeeded, closedDo.ErrorMessage);
        await AssertCogsAsync(60m, 40m, 20m);
        Assert.True((await new CostingDiagnosticService(_factory, tenant, access.Object)
            .ProveInvoiceCogsAsync(inv1)).IsFullyProven);
    }

    [Fact]
    public Task Fifo_multiline_customer_return_allocates_each_sale_split_once() =>
        ExerciseFifoMultilineCustomerReturnAsync();

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_fifo_multiline_customer_return_allocates_each_sale_split_once()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseFifoMultilineCustomerReturnAsync();
    }

    private async Task ExerciseFifoMultilineCustomerReturnAsync()
    {
        var balId = await SeedBalLocAsync(0m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m, StockCostMethods.Fifo);
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday, enableBackdatedReplay: true);
        foreach (var price in new[] { 3m, 4m })
        {
            var saved = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = FixedToday,
                Lines = [new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 2m,
                    UnitPrice = price, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = "ADJ"
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            var posted = await receipt.PostAsync([saved.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var invoice = CreateSut(posting: posting);
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        Assert.True((await invoice.PostAsync([savedInvoice.InvNo!])).Succeeded);

        var note = new SaCdnService(_factory, tenant, Access().Object,
            new FakeCdnDocumentNumberingService(), new RunningNumberService(),
            new FixedCurrentDateService(FixedToday), new SaCdnRepository(), new SaInvoiceRepository(),
            new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), posting, NullLogger<SaCdnService>.Instance);
        SaCdnLineRequest Line() => new()
        {
            ICode = "A100", Qty = 2m, UnitPrice = 10m, SourceInvLine = 1,
            FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
        };
        var draft = await note.SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN", DocDate = FixedToday, CustCode = "CUST01", Currency = "MYR",
            InvNo = savedInvoice.InvNo, SalesmanCode = "SM1", ReturnStock = true,
            Lines = [Line(), Line()]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        async Task<SaCdnKeyedRequest> KeyAsync()
        {
            var document = (await note.GetAsync(draft.DocNo!)).Document!;
            return new SaCdnKeyedRequest { DocNo = draft.DocNo!, RowVersion = document.RowVersion };
        }
        var postedNote = await note.PostAsync([await KeyAsync()]);
        Assert.True(postedNote.Succeeded, postedNote.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var allocations = await db.SalesReturnCostAllocations
                .Where(a => a.ReturnDocumentNo == draft.DocNo && a.ReversesAllocationId == null)
                .OrderBy(a => a.ReturnDocumentLine).ToListAsync();
            Assert.Equal(2, allocations.Count);
            Assert.Equal(2, allocations.Select(a => a.OriginalValuationFactId).Distinct().Count());
            Assert.Equal(new[] { 6m, 8m }, allocations.Select(a => a.ReturnedCostAmount).ToArray());
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((4m, 14m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(4m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            var layers = await db.StockFifoLayers.ToListAsync();
            Assert.Equal((4m, 14m), (layers.Sum(l => l.RemainingQty), layers.Sum(l => l.RemainingValue)));
        }
        var rollback = await note.RollbackAsync([await KeyAsync()]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        var restoredState = await restored.StockCostStates.SingleAsync();
        Assert.Equal((0m, 0m), (restoredState.OnHandBaseQty, restoredState.InventoryValue));
        Assert.Equal(0m, (await restored.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        var restoredLayers = await restored.StockFifoLayers.ToListAsync();
        Assert.Equal((0m, 0m), (restoredLayers.Sum(l => l.RemainingQty), restoredLayers.Sum(l => l.RemainingValue)));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_direct_sales_cost_evidence_mismatch_is_unresolved()
    {
        await PrepareSqlReceiptFixtureAsync();
        await Period_close_reopen_direct_sales_invoice_or_return_reconciles_cogs_and_rollback(
            StockCostMethods.MovingAverage, true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_split_delivery_cost_evidence_mismatch_is_unresolved()
    {
        await PrepareSqlReceiptFixtureAsync();
        await Backdated_purchase_credit_note_reprices_partially_billed_delivery_and_rolls_back(
            "CN", 2m, 48m, 32m, 16m);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage, false)]
    [InlineData(StockCostMethods.Standard, false)]
    [InlineData(StockCostMethods.Fifo, false)]
    [InlineData(StockCostMethods.MovingAverage, true)]
    [InlineData(StockCostMethods.Standard, true)]
    [InlineData(StockCostMethods.Fifo, true)]
    public async Task Period_close_reopen_direct_sales_invoice_or_return_reconciles_cogs_and_rollback(string method, bool salesReturn)
    {
        var day1 = new DateTime(2026, 9, 5);
        var day2 = new DateTime(2026, 9, 6);
        var day3 = new DateTime(2026, 9, 7);
        var day4 = new DateTime(2026, 9, 8);
        var day5 = new DateTime(2026, 9, 10);
        var from = new DateTime(2026, 9, 1);
        var to = new DateTime(2026, 9, 30);

        await using (var seed = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(seed);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(seed);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(seed, method);
            if (method == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(seed, "A100", 10m);
            if (!salesReturn)
                seed.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN2", IsActive = true });
            await seed.SaveChangesAsync();
        }

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, day5, enableBackdatedReplay: true);
        async Task PostReceiptAsync(DateTime date, string location, decimal qty, decimal price)
        {
            var draft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = date,
                Lines = [new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = location, Quantity = qty,
                    UnitPrice = price, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "PERIOD_TEST"
                }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            var posted = await mr.PostAsync([draft.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }

        await PostReceiptAsync(day1, "BIN1", 10m, 10m);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = Access().Object;
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var invoice = CreateSut(posting: posting, currentDate: new FixedCurrentDateService(day5));
        string? invoiceNo = null;
        if (salesReturn)
        {
            var sale = await invoice.SaveNewAsync(Request(qty: 4m, price: 30m, date: day2));
            Assert.True(sale.Succeeded, sale.ErrorMessage);
            invoiceNo = sale.InvNo!;
            var shipped = await ShipAsync(invoice, invoiceNo);
            Assert.True(shipped.Succeeded, shipped.ErrorMessage);
            var posted = await invoice.PostAsync([invoiceNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }

        await PostReceiptAsync(day4, salesReturn ? "BIN1" : "BIN2", salesReturn ? 4m : 10m, salesReturn ? 25m : 20m);
        int issuePileId;
        await using (var db = await _factory.CreateDbContextAsync())
            issuePileId = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.LocCode == (salesReturn ? "BIN1" : "BIN2"))
                .Select(b => b.Id).SingleAsync();
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
        var mi = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = day5,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = issuePileId, ICode = "A100", FrWarehouse = "MAIN",
                FrLocation = salesReturn ? "BIN1" : "BIN2", Quantity = 8m,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(mi.Succeeded, mi.ErrorMessage);
        var issued = await issue.PostAsync([mi.BatchNo]);
        Assert.True(issued.Succeeded, issued.ErrorMessage);

        var note = new SaCdnService(_factory, tenant, access,
            new FakeCdnDocumentNumberingService(), new RunningNumberService(),
            new FixedCurrentDateService(day5), new SaCdnRepository(), new SaInvoiceRepository(),
            new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), posting, NullLogger<SaCdnService>.Instance);
        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access),
            NullLogger<IvPeriodCloseService>.Instance);
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);

        if (salesReturn && method == StockCostMethods.MovingAverage)
            await AssertIncompleteSalesCostEvidenceIsUnresolvedAsync(
                "SA_INVOICE", invoiceNo!, [invoiceNo!], 3m, 5m);

        async Task CloseAsync()
        {
            var result = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = from, PeriodTo = to });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        async Task ReopenAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == from);
            var result = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify direct Sales replay"
            });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        async Task AssertSnapshotAsync(int revision, decimal qty, decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var physical = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            Assert.Equal(qty, physical.Lines.Where(l => l.LedgerArea == "INVENTORY" && l.ItemCode == "A100").Sum(l => l.BaseQty));
            var valuation = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            var line = Assert.Single(valuation.Lines, l => l.ItemCode == "A100");
            Assert.Equal(method, line.CostMethod);
            Assert.Equal(qty, line.ClosingQty);
            Assert.Equal(value, line.ClosingValue);
        }
        async Task AssertCurrentAsync(decimal qty, decimal value, decimal issueCost, decimal? cogs, string? noteNo)
        {
            if (invoiceNo is not null)
            {
                var rows = (await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = invoiceNo })).Rows;
                if (cogs is null)
                    Assert.Empty(rows);
                else
                {
                    var row = Assert.Single(rows);
                    Assert.True(row.CogsResolved);
                    Assert.Equal("SA_INVOICE", row.CogsOwnerType);
                    Assert.Equal(cogs, row.Cogs);
                    var expectedSales = salesReturn && cogs == 20m ? 60m : 120m;
                    Assert.Equal(expectedSales, row.NetSales);
                    Assert.Equal(expectedSales - cogs, row.GrossProfit);
                }
            }
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal(qty, state.OnHandBaseQty);
            Assert.Equal(value, state.InventoryValue);
            Assert.Equal(qty, await db.IvBalLocs.Where(b => b.ICode == "A100").SumAsync(b => b.StdQty));
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == mi.BatchNo && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(issueCost, active.Sum(f => f.CostAmount));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "A100").ToListAsync();
                Assert.Equal(qty, layers.Sum(l => l.RemainingQty));
                Assert.Equal(value, layers.Sum(l => l.RemainingValue));
            }
            if (noteNo is not null)
            {
                var allocations = await db.SalesReturnCostAllocations.Where(a => a.ReturnDocumentType == "SA_CDN"
                    && a.ReturnDocumentNo == noteNo && a.ReversesAllocationId == null
                    && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id)).ToListAsync();
                if (cogs == 20m)
                {
                    var allocation = Assert.Single(allocations);
                    Assert.Equal(2m, allocation.ReturnedBaseQty);
                    Assert.Equal(20m, allocation.ReturnedCostAmount);
                }
                else
                    Assert.Empty(allocations);
            }
        }

        var beforeQty = salesReturn ? 2m : 12m;
        var beforeValue = salesReturn
            ? method switch { StockCostMethods.MovingAverage => 32m, StockCostMethods.Standard => 20m, _ => 50m }
            : method switch { StockCostMethods.MovingAverage => 180m, StockCostMethods.Standard => 120m, _ => 220m };
        var beforeIssue = salesReturn
            ? method switch { StockCostMethods.MovingAverage => 128m, StockCostMethods.Standard => 80m, _ => 110m }
            : method == StockCostMethods.MovingAverage ? 120m : 80m;
        var afterQty = salesReturn ? 4m : 8m;
        var afterValue = salesReturn
            ? method switch { StockCostMethods.MovingAverage => 60m, StockCostMethods.Standard => 40m, _ => 100m }
            : method switch { StockCostMethods.MovingAverage => 130m, StockCostMethods.Standard => 80m, _ => 160m };
        var afterIssue = salesReturn
            ? method == StockCostMethods.MovingAverage ? 120m : 80m
            : method switch { StockCostMethods.MovingAverage => 130m, StockCostMethods.Standard => 80m, _ => 100m };

        await CloseAsync();
        await AssertSnapshotAsync(1, beforeQty, beforeValue);
        await AssertCurrentAsync(beforeQty, beforeValue, beforeIssue, salesReturn ? 40m : null, null);
        await ReopenAsync();

        string? noteNo = null;
        if (salesReturn)
        {
            var saved = await note.SaveNewAsync(new SaCdnSaveRequest
            {
                Type = "CN", DocDate = day3, CustCode = "CUST01", Currency = "MYR",
                InvNo = invoiceNo, SalesmanCode = "SM1", ReturnStock = true,
                Lines = [new SaCdnLineRequest
                {
                    ICode = "A100", Qty = 2m, UnitPrice = 30m, SourceInvLine = 1,
                    FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            noteNo = saved.DocNo!;
            await AssertCurrentAsync(beforeQty, beforeValue, beforeIssue, 40m, noteNo);
            var post = await note.PostAsync([new SaCdnKeyedRequest { DocNo = noteNo, RowVersion = saved.Document!.RowVersion }]);
            Assert.True(post.Succeeded, post.ErrorMessage);
            if (method == StockCostMethods.MovingAverage)
            {
                foreach (var damage in new[] { "missing-source", "missing-rate", "header-mismatch" })
                {
                    await using (var db = await _factory.CreateDbContextAsync())
                    {
                        var header = await db.SaCdns.SingleAsync(n => n.DocNo == noteNo);
                        var detail = await db.SaCdnDetails.SingleAsync(n => n.DocNo == noteNo);
                        if (damage == "missing-source") detail.SourceInvLine = null;
                        if (damage == "missing-rate") header.CurrRate = 0m;
                        if (damage == "header-mismatch") header.GrossAmnt += 1m;
                        await db.SaveChangesAsync();
                    }
                    var unresolved = await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = invoiceNo });
                    var row = Assert.Single(unresolved.Rows);
                    Assert.True(row.CogsResolved);
                    Assert.Equal(20m, row.Cogs);
                    Assert.False(row.RevenueResolved);
                    Assert.Null(row.GrossProfit);
                    Assert.Null(row.GrossMarginPercent);
                    Assert.Equal(1, unresolved.Totals.UnresolvedLineCount);
                    Assert.Equal(0, unresolved.Totals.ResolvedLineCount);
                    Assert.Empty((await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery
                    {
                        InvoiceNo = invoiceNo, IncludeUnresolvedRows = false
                    })).Rows);
                    await using (var db = await _factory.CreateDbContextAsync())
                    {
                        var header = await db.SaCdns.SingleAsync(n => n.DocNo == noteNo);
                        var detail = await db.SaCdnDetails.SingleAsync(n => n.DocNo == noteNo);
                        if (damage == "missing-source") detail.SourceInvLine = 1;
                        if (damage == "missing-rate") header.CurrRate = 1m;
                        if (damage == "header-mismatch") header.GrossAmnt -= 1m;
                        await db.SaveChangesAsync();
                    }
                }

                foreach (var type in new[] { "CN", "DN" })
                {
                    var financial = await note.SaveNewAsync(new SaCdnSaveRequest
                    {
                        Type = type, DocDate = day5, CustCode = "CUST01", Currency = "MYR",
                        InvNo = invoiceNo, SalesmanCode = "SM1", ReturnStock = false,
                        Lines = [new SaCdnLineRequest { ICode = "A100", Qty = 1m, UnitPrice = 10m, SourceInvLine = 1 }]
                    });
                    Assert.True(financial.Succeeded, financial.ErrorMessage);
                    var financialNo = financial.DocNo!;
                    if (type == "DN")
                        Assert.Null(financial.Document!.InvNo); // The current DN service creates standalone notes.
                    var financialPost = await note.PostAsync([new SaCdnKeyedRequest
                    {
                        DocNo = financialNo, RowVersion = financial.Document!.RowVersion
                    }]);
                    Assert.True(financialPost.Succeeded, financialPost.ErrorMessage);
                    var financialRow = Assert.Single((await inquiry.SearchAsync(
                        new SalesGrossProfitInquiryQuery { InvoiceNo = invoiceNo })).Rows);
                    Assert.True(financialRow.RevenueResolved);
                    Assert.Equal(type == "CN" ? 50m : 60m, financialRow.NetSales);
                    Assert.Equal(type == "CN" ? 30m : 40m, financialRow.GrossProfit);
                    if (type == "CN")
                    {
                        await using (var db = await _factory.CreateDbContextAsync())
                        {
                            (await db.SaCdns.SingleAsync(n => n.DocNo == financialNo)).CurrRate = 2m;
                            await db.SaveChangesAsync();
                        }
                        var converted = Assert.Single((await inquiry.SearchAsync(
                            new SalesGrossProfitInquiryQuery { InvoiceNo = invoiceNo })).Rows);
                        Assert.Equal(40m, converted.NetSales);
                        Assert.Equal(20m, converted.GrossProfit);
                        await using (var db = await _factory.CreateDbContextAsync())
                        {
                            (await db.SaCdns.SingleAsync(n => n.DocNo == financialNo)).CurrRate = 1m;
                            await db.SaveChangesAsync();
                        }
                    }
                    var currentFinancial = (await note.GetAsync(financialNo)).Document!;
                    var financialRollback = await note.RollbackAsync([new SaCdnKeyedRequest
                    {
                        DocNo = financialNo, RowVersion = currentFinancial.RowVersion
                    }]);
                    Assert.True(financialRollback.Succeeded, financialRollback.ErrorMessage);
                    currentFinancial = (await note.GetAsync(financialNo)).Document!;
                    var financialDelete = await note.DeleteAsync([new SaCdnKeyedRequest
                    {
                        DocNo = financialNo, RowVersion = currentFinancial.RowVersion
                    }]);
                    Assert.True(financialDelete.Succeeded, financialDelete.ErrorMessage);
                }

                // A valid financial credit can omit its source line. The invoice-level report
                // must expose the ambiguity instead of inventing an allocation.
                var ambiguous = await note.SaveNewAsync(new SaCdnSaveRequest
                {
                    Type = "CN", DocDate = day5, CustCode = "CUST01", Currency = "MYR",
                    InvNo = invoiceNo, SalesmanCode = "SM1", ReturnStock = false,
                    Lines = [new SaCdnLineRequest { ICode = "A100", Qty = 1m, UnitPrice = 5m }]
                });
                Assert.True(ambiguous.Succeeded, ambiguous.ErrorMessage);
                var ambiguousNo = ambiguous.DocNo!;
                var ambiguousPost = await note.PostAsync([new SaCdnKeyedRequest
                {
                    DocNo = ambiguousNo, RowVersion = ambiguous.Document!.RowVersion
                }]);
                Assert.True(ambiguousPost.Succeeded, ambiguousPost.ErrorMessage);
                var ambiguousPage = await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery
                {
                    InvoiceNo = invoiceNo, ItemCode = "A100"
                });
                var ambiguousRow = Assert.Single(ambiguousPage.Rows);
                Assert.True(ambiguousRow.CogsResolved);
                Assert.False(ambiguousRow.RevenueResolved);
                Assert.Null(ambiguousRow.GrossProfit);
                Assert.Equal(1, ambiguousPage.Totals.UnresolvedLineCount);
                var currentAmbiguous = (await note.GetAsync(ambiguousNo)).Document!;
                var ambiguousRollback = await note.RollbackAsync([new SaCdnKeyedRequest
                {
                    DocNo = ambiguousNo, RowVersion = currentAmbiguous.RowVersion
                }]);
                Assert.True(ambiguousRollback.Succeeded, ambiguousRollback.ErrorMessage);
                currentAmbiguous = (await note.GetAsync(ambiguousNo)).Document!;
                var ambiguousDelete = await note.DeleteAsync([new SaCdnKeyedRequest
                {
                    DocNo = ambiguousNo, RowVersion = currentAmbiguous.RowVersion
                }]);
                Assert.True(ambiguousDelete.Succeeded, ambiguousDelete.ErrorMessage);
            }
        }
        else
        {
            var saved = await invoice.SaveNewAsync(Request(qty: 4m, price: 30m, date: day3));
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            invoiceNo = saved.InvNo!;
            var shipped = await ShipAsync(invoice, invoiceNo);
            Assert.True(shipped.Succeeded, shipped.ErrorMessage);
            var post = await invoice.PostAsync([invoiceNo]);
            Assert.True(post.Succeeded, post.ErrorMessage);
        }
        await CloseAsync();
        await AssertSnapshotAsync(2, afterQty, afterValue);
        await AssertCurrentAsync(afterQty, afterValue, afterIssue, salesReturn ? 20m : 40m, noteNo);

        if (salesReturn)
        {
            var current = (await note.GetAsync(noteNo!)).Document!;
            var blocked = await note.RollbackAsync([new SaCdnKeyedRequest { DocNo = noteNo!, RowVersion = current.RowVersion }]);
            Assert.False(blocked.Succeeded);
        }
        else
        {
            var blocked = await invoice.RollbackAsync([invoiceNo!]);
            Assert.False(blocked.Succeeded);
        }
        await AssertCurrentAsync(afterQty, afterValue, afterIssue, salesReturn ? 20m : 40m, noteNo);

        await ReopenAsync();
        if (salesReturn)
        {
            var current = (await note.GetAsync(noteNo!)).Document!;
            var rolledBack = await note.RollbackAsync([new SaCdnKeyedRequest { DocNo = noteNo!, RowVersion = current.RowVersion }]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
            current = (await note.GetAsync(noteNo!)).Document!;
            var deleted = await note.DeleteAsync([new SaCdnKeyedRequest { DocNo = noteNo!, RowVersion = current.RowVersion }]);
            Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        }
        else
        {
            var rolledBack = await invoice.RollbackAsync([invoiceNo!]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
            var current = (await invoice.GetAsync(invoiceNo!)).Document!;
            var deleted = await invoice.DeleteAsync([new SaInvoiceKeyedRequest { InvNo = invoiceNo!, RowVersion = current.RowVersion }]);
            Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        }
        await CloseAsync();
        await AssertSnapshotAsync(1, beforeQty, beforeValue);
        await AssertSnapshotAsync(2, afterQty, afterValue);
        await AssertSnapshotAsync(3, beforeQty, beforeValue);
        await AssertCurrentAsync(beforeQty, beforeValue, beforeIssue, salesReturn ? 40m : null, noteNo);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Closed_month_sales_invoice_financial_credit_reconciles_through_rollback(string method)
        => await ExerciseClosedMonthSalesCreditAsync(method, checkSqlRace: false);

    private async Task ExerciseClosedMonthSalesCreditAsync(string method, bool checkSqlRace)
    {
        var august = new DateTime(2026, 8, 1);
        var september = new DateTime(2026, 9, 1);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, method);
            if (method == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            await db.SaveChangesAsync();
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var draft = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = august.AddDays(4),
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "PERIOD_TEST"
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var receiptPost = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(receiptPost.Succeeded, receiptPost.ErrorMessage);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = Access().Object;
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory);
        var invoice = CreateSut(posting: posting, currentDate: new FixedCurrentDateService(FixedToday));
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 30m, date: august.AddDays(5)));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        var shipped = await ShipAsync(invoice, savedInvoice.InvNo!);
        Assert.True(shipped.Succeeded, shipped.ErrorMessage);
        var invoicePost = await invoice.PostAsync([savedInvoice.InvNo!]);
        Assert.True(invoicePost.Succeeded, invoicePost.ErrorMessage);

        var note = new SaCdnService(_factory, tenant, access, new FakeCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(FixedToday), new SaCdnRepository(),
            new SaInvoiceRepository(), new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), posting, NullLogger<SaCdnService>.Instance);
        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access), NullLogger<IvPeriodCloseService>.Instance);
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);

        async Task CloseAsync(DateTime from)
        {
            var result = await close.CloseAsync(new IvPeriodCloseRequest
            {
                PeriodFrom = from, PeriodTo = from.AddMonths(1).AddDays(-1)
            });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        async Task<(long Id, string Hash, decimal Opening, decimal Adjustment, decimal Qty, decimal Value, decimal Physical)> SnapshotAsync(string period, int revision)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var valuation = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == period && h.Revision == revision);
            var line = Assert.Single(valuation.Lines, l => l.ItemCode == "A100");
            var physical = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == period && h.Revision == revision);
            var physicalLine = Assert.Single(physical.Lines, l => l.LedgerArea == "INVENTORY" && l.ItemCode == "A100");
            Assert.Equal(method, line.CostMethod);
            return (valuation.Id, valuation.SourceDataHash, line.OpeningValue, line.AdjustmentValue,
                line.ClosingQty, line.ClosingValue, physicalLine.BaseQty);
        }
        await CloseAsync(august);
        var original = await SnapshotAsync("2026-08", 1);
        Assert.Equal((6m, 60m, 6m), (original.Qty, original.Value, original.Physical));
        int originalFacts, originalPostings, originalHistories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            originalFacts = await db.StockValuationFacts.CountAsync();
            originalPostings = await db.StockPostings.CountAsync();
            originalHistories = await db.IvTrxHistories.CountAsync();
        }

        var saved = await note.SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN", DocDate = september.AddDays(1), CustCode = "CUST01", Currency = "MYR",
            InvNo = savedInvoice.InvNo, SalesmanCode = "SM1", ReturnStock = false,
            Lines = [new SaCdnLineRequest { ICode = "A100", Qty = 1m, UnitPrice = 10m, SourceInvLine = 1 }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        async Task<SaCdnKeyedRequest> KeyAsync()
        {
            var current = (await note.GetAsync(saved.DocNo!)).Document!;
            return new SaCdnKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
        }
        async Task AssertCurrentAsync(decimal netSales)
        {
            var row = Assert.Single((await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery
            {
                InvoiceNo = savedInvoice.InvNo
            })).Rows);
            Assert.True(row.CogsResolved);
            Assert.True(row.RevenueResolved);
            Assert.Equal((netSales, 40m, netSales - 40m), (row.NetSales, row.Cogs, row.GrossProfit));
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((6m, 60m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(6m, await db.IvBalLocs.Where(b => b.ICode == "A100").SumAsync(b => b.StdQty));
            Assert.Equal(originalFacts, await db.StockValuationFacts.CountAsync());
            Assert.Equal(originalPostings, await db.StockPostings.CountAsync());
            Assert.Equal(originalHistories, await db.IvTrxHistories.CountAsync());
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "A100").ToListAsync();
                Assert.Equal((6m, 60m), (layers.Sum(l => l.RemainingQty), layers.Sum(l => l.RemainingValue)));
            }
            Assert.Equal(original, await SnapshotAsync("2026-08", 1));
        }
        async Task AssertFailureAtomicAsync(bool postingNote)
        {
            var key = await KeyAsync();
            var expectedStatus = postingNote ? "NEW" : "POSTED";
            await using (var db = await _factory.CreateDbContextAsync())
            {
                if (postingNote)
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE [SaCDN] WITH NOCHECK ADD CONSTRAINT [TestRejectFinancialSalesNoteState] CHECK ([Status] <> N'POSTED')");
                else
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE [SaCDN] WITH NOCHECK ADD CONSTRAINT [TestRejectFinancialSalesNoteState] CHECK ([Status] <> N'NEW')");
            }
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = postingNote ? await note.PostAsync([key]) : await note.RollbackAsync([key]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "The injected Sales note failure must abort the transaction.");
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [SaCDN] DROP CONSTRAINT [TestRejectFinancialSalesNoteState]");
            }
            Assert.Equal(expectedStatus, (await note.GetAsync(saved.DocNo!)).Document!.Status);
            await AssertCurrentAsync(postingNote ? 120m : 110m);
        }
        async Task AssertBusyInvoiceRefusedAsync()
        {
            var key = await KeyAsync();
            await using var holder = await _factory.CreateDbContextAsync();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await using var command = holder.Database.GetDbConnection().CreateCommand();
            command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = "SELECT InvNo FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND InvNo = @invoice";
            foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", savedInvoice.InvNo!) })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            Assert.NotNull(await command.ExecuteScalarAsync());
            var operation = note.PostAsync([key]);
            var returnedWhileLocked = false;
            try
            {
                returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation;
            }
            finally
            {
                await transaction.RollbackAsync();
            }
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returnedWhileLocked, "A busy invoice must not be awaited under the branch lock.");
            Assert.False(result.Succeeded);
            Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("NEW", (await note.GetAsync(saved.DocNo!)).Document!.Status);
            await AssertCurrentAsync(120m);
        }
        async Task AssertChangedInvoiceReferenceRefusedAsync()
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            note.TestHookAfterInvoicePeek = () =>
            {
                reached.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("The Sales note source-change test was not released.");
            };
            var operation = Task.Run(() => note.PostAsync([new SaCdnKeyedRequest { DocNo = saved.DocNo! }]));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await db.SaCdns.Where(x => x.DocNo == saved.DocNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.InvNo, (string?)null)));
            }
            finally
            {
                release.Set();
            }
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            note.TestHookAfterInvoicePeek = null;
            Assert.False(result.Succeeded);
            Assert.Contains("changed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await using (var db = await _factory.CreateDbContextAsync())
                Assert.Equal(1, await db.SaCdns.Where(x => x.DocNo == saved.DocNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.InvNo, savedInvoice.InvNo)));
            Assert.Equal("NEW", (await note.GetAsync(saved.DocNo!)).Document!.Status);
            await AssertCurrentAsync(120m);
        }
        async Task AssertWrongCreditSourcesRejectedAsync()
        {
            foreach (var problem in new[] { "customer", "currency" })
            {
                var request = new SaCdnSaveRequest
                {
                    Type = "CN", DocDate = september.AddDays(1),
                    CustCode = problem == "customer" ? "CUST02" : "CUST01",
                    Currency = problem == "currency" ? "USD" : "MYR",
                    InvNo = savedInvoice.InvNo, SalesmanCode = "SM1", ReturnStock = false,
                    Lines = [new SaCdnLineRequest { ICode = "A100", Qty = 1m, UnitPrice = 10m, SourceInvLine = 1 }]
                };
                var rejectedCreate = await note.SaveNewAsync(request);
                Assert.False(rejectedCreate.Succeeded);
                Assert.Contains(problem, rejectedCreate.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
                request.RowVersion = (await KeyAsync()).RowVersion;
                var rejectedUpdate = await note.UpdateAsync(saved.DocNo!, request);
                Assert.False(rejectedUpdate.Succeeded);
                Assert.Contains(problem, rejectedUpdate.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("NEW", (await note.GetAsync(saved.DocNo!)).Document!.Status);
                await AssertCurrentAsync(120m);
            }
        }
        async Task AssertInvoiceCurrencyChangedAfterPeekRefusedAsync()
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            note.TestHookAfterInvoicePeek = () =>
            {
                reached.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("The Sales note invoice-change test was not released.");
            };
            var operation = Task.Run(() => note.PostAsync([new SaCdnKeyedRequest { DocNo = saved.DocNo! }]));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await db.SaInvoices.Where(x => x.InvNo == savedInvoice.InvNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.Currency, "USD")));
            }
            finally
            {
                release.Set();
            }
            try
            {
                var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(result.Succeeded);
                Assert.Contains("currency", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                note.TestHookAfterInvoicePeek = null;
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await db.SaInvoices.Where(x => x.InvNo == savedInvoice.InvNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.Currency, "MYR")));
            }
            Assert.Equal("NEW", (await note.GetAsync(saved.DocNo!)).Document!.Status);
            await AssertCurrentAsync(120m);
        }
        async Task ReopenSeptemberAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == september);
            var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Correct sales credit"
            });
            Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        }
        async Task<SaCdnOperationResult> CloseWhileNoteWaitsAsync(bool postingNote)
        {
            var key = await KeyAsync();
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeTask = Task.Run(async () =>
            {
                using var observe = BranchStockTransactionLock.Observe(_ =>
                {
                    acquired.TrySetResult();
                    if (!release.Task.Wait(TimeSpan.FromSeconds(30)))
                        throw new TimeoutException("The period-close test did not release the branch lock.");
                });
                return await close.CloseAsync(new IvPeriodCloseRequest
                {
                    PeriodFrom = september, PeriodTo = september.AddMonths(1).AddDays(-1)
                });
            });
            Task<SaCdnOperationResult>? noteTask = null;
            var waitedForClose = false;
            try
            {
                await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
                noteTask = postingNote ? note.PostAsync([key]) : note.RollbackAsync([key]);
                await Task.Delay(500);
                waitedForClose = !noteTask.IsCompleted;
            }
            finally
            {
                release.TrySetResult();
            }
            var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(closed.Succeeded, closed.ErrorMessage);
            Assert.NotNull(noteTask);
            var result = await noteTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(waitedForClose, "Sales note posting or rollback must wait for an in-progress period close.");
            Assert.False(result.Succeeded);
            Assert.Contains("closed", result.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
            return result;
        }
        if (checkSqlRace)
        {
            await CloseWhileNoteWaitsAsync(postingNote: true);
            await AssertCurrentAsync(120m);
            await ReopenSeptemberAsync();
            await AssertChangedInvoiceReferenceRefusedAsync();
            await AssertWrongCreditSourcesRejectedAsync();
            await AssertInvoiceCurrencyChangedAfterPeekRefusedAsync();
            await AssertBusyInvoiceRefusedAsync();
            await AssertFailureAtomicAsync(postingNote: true);
            var key = await KeyAsync();
            var posts = await Task.WhenAll(note.PostAsync([key]), note.PostAsync([key])).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(posts, p => p.Succeeded);
            Assert.Single(posts, p => !p.Succeeded);
        }
        else
        {
            var posted = await note.PostAsync([await KeyAsync()]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        await AssertCurrentAsync(110m);
        SaCdnOperationResult blocked;
        if (checkSqlRace)
            blocked = await CloseWhileNoteWaitsAsync(postingNote: false);
        else
        {
            await CloseAsync(september);
            blocked = await note.RollbackAsync([await KeyAsync()]);
        }
        var creditRevision = checkSqlRace ? 2 : 1;
        var creditSnapshot = await SnapshotAsync("2026-09", creditRevision);
        Assert.Equal((60m, 0m, 6m, 60m, 6m),
            (creditSnapshot.Opening, creditSnapshot.Adjustment, creditSnapshot.Qty, creditSnapshot.Value, creditSnapshot.Physical));
        Assert.False(blocked.Succeeded);
        Assert.Contains("closed", blocked.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await AssertCurrentAsync(110m);
        Assert.Equal(creditSnapshot, await SnapshotAsync("2026-09", creditRevision));

        await ReopenSeptemberAsync();
        if (checkSqlRace)
        {
            await AssertFailureAtomicAsync(postingNote: false);
            var key = await KeyAsync();
            var rollbacks = await Task.WhenAll(note.RollbackAsync([key]), note.RollbackAsync([key])).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(rollbacks, r => r.Succeeded);
            Assert.Single(rollbacks, r => !r.Succeeded);
        }
        else
        {
            var rolledBack = await note.RollbackAsync([await KeyAsync()]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        }
        await AssertCurrentAsync(120m);
        var reposted = await note.PostAsync([await KeyAsync()]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await AssertCurrentAsync(110m);
        var rerolled = await note.RollbackAsync([await KeyAsync()]);
        Assert.True(rerolled.Succeeded, rerolled.ErrorMessage);
        await AssertCurrentAsync(120m);
        var deleted = await note.DeleteAsync([await KeyAsync()]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        await CloseAsync(september);
        var final = await SnapshotAsync("2026-09", creditRevision + 1);
        Assert.Equal((60m, 0m, 6m, 60m, 6m), (final.Opening, final.Adjustment, final.Qty, final.Value, final.Physical));
        Assert.Equal(creditSnapshot, await SnapshotAsync("2026-09", creditRevision));
        await AssertCurrentAsync(120m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_closed_month_sales_financial_credit_reconciles_through_rollback()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseClosedMonthSalesCreditAsync(StockCostMethods.MovingAverage, checkSqlRace: true);
    }

    private sealed class SalesNoteFxSaveInterceptor : SaveChangesInterceptor
    {
        private int _failArmed;
        private int _failAfterSave;
        private int _pauseArmed;
        private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Reached => _reached.Task;
        public bool FailureInjected { get; private set; }
        public void ArmFailure() => Interlocked.Exchange(ref _failArmed, 1);
        public void ArmPause()
        {
            _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _pauseArmed, 1);
        }
        public void Release() => _release.TrySetResult();
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<SaCdn>()
                .Any(x => x.State == EntityState.Modified && x.Entity.Status == CdnStatuses.Posted))
            {
                if (Interlocked.Exchange(ref _failArmed, 0) == 1)
                    Interlocked.Exchange(ref _failAfterSave, 1);
                if (Interlocked.Exchange(ref _pauseArmed, 0) == 1)
                {
                    _reached.TrySetResult();
                    await _release.Task.WaitAsync(TimeSpan.FromSeconds(35), cancellationToken);
                }
            }
            return result;
        }
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _failAfterSave, 0) == 1)
            {
                FailureInjected = true;
                throw new InvalidOperationException("Injected sales note post-save failure");
            }
            return ValueTask.FromResult(result);
        }
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_sales_cdn_locks_exchange_rate_and_preserves_retry_and_rollback()
    {
        var interceptor = new SalesNoteFxSaveInterceptor();
        await PrepareSqlReceiptFixtureAsync(interceptor);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 10m, 10m);
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var note = new SaCdnService(_factory, tenant, Access().Object, new FakeCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(FixedToday), new SaCdnRepository(),
            new SaInvoiceRepository(), new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), InventoryLedgerTestFixture.CreateInventoryPosting(_factory),
            NullLogger<SaCdnService>.Instance);
        SaCdnSaveRequest RequestNote() => new()
        {
            Type = "DN", DocDate = FixedToday, CustCode = "CUST01", Currency = "USD", SalesmanCode = "SM1",
            Lines = [new SaCdnLineRequest { ICode = "SVC1", Qty = 1m, UnitPrice = 10m }]
        };
        var saved = await note.SaveNewAsync(RequestNote());
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        async Task<SaCdnKeyedRequest> KeyAsync()
        {
            var doc = (await note.GetAsync(saved.DocNo!)).Document!;
            return new SaCdnKeyedRequest { DocNo = saved.DocNo!, RowVersion = doc.RowVersion };
        }
        async Task AssertStateAsync(string status)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(status, (await db.SaCdns.SingleAsync(x => x.DocNo == saved.DocNo)).Status);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Empty(await db.StockValuationFacts.ToListAsync());
            Assert.Empty(await db.IvTrxBatches.Where(x => x.RefNo == SaCdnSpRefs.ToRefNo(saved.DocNo!)).ToListAsync());
        }
        async Task RefreshAsync()
        {
            var request = RequestNote();
            request.RowVersion = (await KeyAsync()).RowVersion;
            var updated = await note.UpdateAsync(saved.DocNo!, request);
            Assert.True(updated.Succeeded, updated.ErrorMessage);
        }

        // Existing company/rate writers must not deadlock a note holding its branch lock.
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var tx = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlRawAsync("UPDATE dbo.Company SET CurrencyCode = CurrencyCode WHERE CompanyCode = 'DEMO'");
            var busy = await note.PostAsync([await KeyAsync()]).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync();
        }
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var tx = await holder.Database.BeginTransactionAsync())
        {
            await holder.SaCurrRates.Where(x => x.CurrCode == "USD" && x.StartDate == new DateTime(2026, 8, 1))
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.HomeCurPerUnit, 5d));
            var busy = await note.PostAsync([await KeyAsync()]).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await tx.CommitAsync();
        }
        Assert.False((await note.PostAsync([await KeyAsync()])).Succeeded);
        await AssertStateAsync(CdnStatuses.New);
        await RefreshAsync();

        interceptor.ArmFailure();
        Assert.False((await note.PostAsync([await KeyAsync()])).Succeeded);
        Assert.True(interceptor.FailureInjected);
        await AssertStateAsync(CdnStatuses.New);

        interceptor.ArmPause();
        var posting = note.PostAsync([await KeyAsync()]);
        Task? update = null;
        Task? insert = null;
        bool updateWaited = false, insertWaited = false;
        try
        {
            await interceptor.Reached.WaitAsync(TimeSpan.FromSeconds(25));
            update = Task.Run(async () =>
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.SaCurrRates.Where(x => x.CurrCode == "USD" && x.StartDate == new DateTime(2026, 8, 1))
                    .ExecuteUpdateAsync(x => x.SetProperty(r => r.HomeCurPerUnit, 6d));
            });
            insert = Task.Run(async () =>
            {
                await using var db = await _factory.CreateDbContextAsync();
                db.SaCurrRates.Add(new SaCurrRate
                {
                    CurrCode = "USD", StartDate = FixedToday, EndDate = FixedToday.AddDays(1),
                    HomeCurPerUnit = 7d, Status = true
                });
                await db.SaveChangesAsync();
            });
            await Task.Delay(TimeSpan.FromSeconds(2));
            updateWaited = !update.IsCompleted;
            insertWaited = !insert.IsCompleted;
        }
        finally { interceptor.Release(); }
        var posted = await posting.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.WhenAll(update!, insert!).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(updateWaited, "Rate update must wait for the note to commit.");
        Assert.True(insertWaited, "A new rate window must wait for the note to commit.");
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await AssertStateAsync(CdnStatuses.Posted);

        var rollback = await note.RollbackAsync([await KeyAsync()]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        Assert.False((await note.PostAsync([await KeyAsync()])).Succeeded);
        await AssertStateAsync(CdnStatuses.New);
        await RefreshAsync();
        var key = await KeyAsync();
        var concurrent = await Task.WhenAll(note.PostAsync([key]), note.PostAsync([key])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(concurrent, x => x.Succeeded);
        Assert.Single(concurrent, x => !x.Succeeded);
        await AssertStateAsync(CdnStatuses.Posted);

        Assert.True((await note.RollbackAsync([await KeyAsync()])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.SaCurrRates.Where(x => x.CurrCode == "USD" && x.StartDate == FixedToday)
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.HomeCurPerUnit, 4.1234567d));
        await RefreshAsync();
        var fractional = await note.PostAsync([await KeyAsync()]);
        Assert.True(fractional.Succeeded, fractional.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(4.123457m, (await db.SaCdns.SingleAsync(x => x.DocNo == saved.DocNo)).CurrRate);
        await AssertStateAsync(CdnStatuses.Posted);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage, true, 180, 120, 130, 130)]
    [InlineData(StockCostMethods.MovingAverage, false, 180, 120, 130, 130)]
    [InlineData(StockCostMethods.Standard, true, 120, 80, 80, 80)]
    [InlineData(StockCostMethods.Standard, false, 120, 80, 80, 80)]
    [InlineData(StockCostMethods.Fifo, true, 220, 80, 160, 100)]
    [InlineData(StockCostMethods.Fifo, false, 220, 80, 160, 100)]
    public async Task Direct_backdated_sales_root_replays_later_issue_and_repeats_rollback(
        string costMethod,
        bool viaDelivery,
        decimal baselineValue,
        decimal baselineIssueCost,
        decimal postedValue,
        decimal postedIssueCost)
    {
        var day1 = new DateTime(2026, 9, 5);
        var day3 = new DateTime(2026, 9, 7);
        var day4 = new DateTime(2026, 9, 8);
        var day5 = new DateTime(2026, 9, 10);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN2", IsActive = true });
            db.StockCostPolicyRevisions.Add(new StockCostPolicyRevision
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CostMethod = costMethod,
                EffectiveFrom = new DateTime(2026, 1, 1), Status = StockCostPolicyStatuses.Active,
                ApprovedBy = "TEST", ApprovedAtUtc = DateTime.UtcNow, CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            if (costMethod == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            await db.SaveChangesAsync();
        }

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, day5, enableBackdatedReplay: true);
        var mr1 = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day1, RefNo = "SA-ROOT-OPEN",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(mr1.Succeeded, mr1.ErrorMessage);
        Assert.True((await mr.PostAsync([mr1.BatchNo])).Succeeded);

        var mr2 = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day4, RefNo = "SA-ROOT-HIGH",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN2", Quantity = 10m,
                UnitPrice = 20m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(mr2.Succeeded, mr2.ErrorMessage);
        Assert.True((await mr.PostAsync([mr2.BatchNo])).Succeeded);

        int bin1Id, bin2Id;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            bin1Id = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.LocCode == "BIN1").Select(b => b.Id).SingleAsync();
            bin2Id = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.LocCode == "BIN2").Select(b => b.Id).SingleAsync();
        }

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
        var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = day5,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = bin2Id, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN2",
                Quantity = 8m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
        Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var gpService = new SalesGrossProfitInquiryService(_factory, tenant);
        var valQuery = new StockValuationQueryService(_factory, tenant);
        SaDoService? doService = null;
        SaInvoiceService? invService = null;
        string docNo;
        if (viaDelivery)
        {
            var postingRepo = new IvStockPostingRepository();
            var salesOrders = new SaSoRepository();
            doService = new SaDoService(_factory, tenant, Access().Object,
                new FakeDoDocumentNumberingService(), new FixedCurrentDateService(day5),
                new SaDoRepository(), new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
                new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
                posting, new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
                salesOrders, new SaDocApplicationService(salesOrders, new SaDoRepository()),
                new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
            var saved = await doService.SaveNewAsync(new SaDoSaveRequest
            {
                DoDate = day3, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
                Lines = [new SaDoLineRequest { ICode = "A100", Qty = 4m, UnitPrice = 30m, FrWarehouse = "MAIN" }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            docNo = saved.DoNo!;
            var token = (await doService.GetAsync(docNo)).Document!.RowVersion;
            var ship = await doService.AddShipmentAsync(docNo, false, token);
            Assert.True(ship.Succeeded, ship.ErrorMessage);
            Assert.True(ship.Document!.ShipmentComplete);
        }
        else
        {
            invService = CreateSut(posting: posting, currentDate: new FixedCurrentDateService(day5));
            var saved = await invService.SaveNewAsync(Request(qty: 4m, price: 30m, date: day3));
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            docNo = saved.InvNo!;
            var ship = await ShipAsync(invService, docNo);
            Assert.True(ship.Succeeded, ship.ErrorMessage);
            Assert.True(ship.Document!.ShipmentComplete);
        }

        async Task AssertStateAsync(decimal expectedQty, decimal expectedValue, decimal expectedIssueCost, bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((expectedQty, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(posted ? 6m : 10m, (await db.IvBalLocs.SingleAsync(b => b.Id == bin1Id)).StdQty);
            Assert.Equal(2m, (await db.IvBalLocs.SingleAsync(b => b.Id == bin2Id)).StdQty);
            if (costMethod == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.ToListAsync();
                Assert.Equal(expectedQty, decimal.Round(layers.Sum(l => l.RemainingQty), 6, MidpointRounding.AwayFromZero));
                Assert.Equal(expectedValue, decimal.Round(layers.Sum(l => l.RemainingValue), 6, MidpointRounding.AwayFromZero));
            }
            var miHist = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == miDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var miFacts = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [miHist]);
            Assert.Equal(expectedIssueCost, decimal.Round(miFacts[miHist.Id].Sum(f => f.CostAmount), 6, MidpointRounding.AwayFromZero));
            if (posted)
            {
                var expectedType = viaDelivery ? "SA_DO" : "SA_INVOICE";
                var activeSaleFacts = await db.StockValuationFacts.AsNoTracking()
                    .Where(f => f.SourceDocumentType == expectedType && f.SourceDocumentId == docNo
                        && f.SourceDocumentLine == "1" && f.MovementCode == "SALE_OUT" && f.Direction == -1
                        && !db.StockValuationFacts.Any(r => r.ReversesValuationFactId == f.Id))
                    .ToListAsync();
                Assert.Equal(40m, decimal.Round(activeSaleFacts.Sum(f => f.CostAmount), 6, MidpointRounding.AwayFromZero));
                if (!viaDelivery)
                {
                    var gpRow = Assert.Single((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = docNo })).Rows);
                    Assert.True(gpRow.CogsResolved);
                    Assert.Equal(40m, gpRow.Cogs);
                    Assert.Equal(80m, gpRow.GrossProfit);
                    Assert.Equal(40m, (await valQuery.GetInvoiceCogsAsync(docNo)).TotalCogs);
                }
            }
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", new DateTime(2026, 9, 1),
                new DateTime(2026, 9, 30), "TEST", CancellationToken.None));
        }

        await AssertStateAsync(12m, baselineValue, baselineIssueCost, posted: false);
        for (var cycle = 0; cycle < 2; cycle++)
        {
            if (viaDelivery)
            {
                var token = (await doService!.GetAsync(docNo)).Document!.RowVersion;
                var post = await doService.PostAsync([new SaDoKeyedRequest { DoNo = docNo, RowVersion = token }]);
                Assert.True(post.Succeeded, post.ErrorMessage ?? post.Posting.FirstOrDefault()?.ErrorMessage);
                await AssertStateAsync(8m, postedValue, postedIssueCost, posted: true);

                token = (await doService.GetAsync(docNo)).Document!.RowVersion;
                var rollback = await doService.RollbackAsync([new SaDoKeyedRequest { DoNo = docNo, RowVersion = token }]);
                Assert.True(rollback.Succeeded, rollback.ErrorMessage ?? rollback.Posting.FirstOrDefault()?.ErrorMessage);
                await AssertStateAsync(12m, baselineValue, baselineIssueCost, posted: false);
            }
            else
            {
                var post = await invService!.PostAsync([docNo]);
                Assert.True(post.Succeeded, post.ErrorMessage ?? post.Posting.FirstOrDefault()?.ErrorMessage);
                await AssertStateAsync(8m, postedValue, postedIssueCost, posted: true);

                var rollback = await invService.RollbackAsync([docNo]);
                Assert.True(rollback.Succeeded, rollback.ErrorMessage ?? rollback.Posting.FirstOrDefault()?.ErrorMessage);
                await AssertStateAsync(12m, baselineValue, baselineIssueCost, posted: false);
            }
        }
    }

    [Theory]
    [InlineData("disabled-do")]
    [InlineData("disabled-inv")]
    [InlineData("cross-month")]
    [InlineData("shortage")]
    [InlineData("later-count")]
    [InlineData("qa-hold")]
    public async Task Direct_backdated_sales_root_rejects_disabled_or_unsupported_tail_atomically(string scenario)
    {
        var day1 = new DateTime(2026, 9, 5);
        var day2 = new DateTime(2026, 9, 6);
        var day3 = new DateTime(2026, 9, 7);
        var day4 = new DateTime(2026, 9, 8);
        var day5 = scenario == "cross-month" ? new DateTime(2026, 10, 1) : new DateTime(2026, 9, 10);
        var viaDelivery = scenario != "disabled-inv";
        var replayEnabled = scenario is not ("disabled-do" or "disabled-inv");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            await db.SaveChangesAsync();
        }

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, day5, enableBackdatedReplay: true);
        var mr1 = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day1, RefNo = "SA-GRD-OPEN",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(mr1.Succeeded, mr1.ErrorMessage);
        Assert.True((await mr.PostAsync([mr1.BatchNo])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100").Select(b => b.Id).SingleAsync();

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: replayEnabled,
            qaPhysical: scenario == "qa-hold" ? new QaPhysicalHoldAuthorizationService() : null);

        SaDoService? doService = null;
        SaInvoiceService? invService = null;
        string docNo;
        if (viaDelivery)
        {
            var postingRepo = new IvStockPostingRepository();
            var salesOrders = new SaSoRepository();
            doService = new SaDoService(_factory, tenant, Access().Object,
                new FakeDoDocumentNumberingService(), new FixedCurrentDateService(day5),
                new SaDoRepository(), new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
                new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
                posting, new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
                salesOrders, new SaDocApplicationService(salesOrders, new SaDoRepository()),
                new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
            var saved = await doService.SaveNewAsync(new SaDoSaveRequest
            {
                DoDate = day3, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
                Lines = [new SaDoLineRequest { ICode = "A100", Qty = 4m, UnitPrice = 30m, FrWarehouse = "MAIN" }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            docNo = saved.DoNo!;
            var token = (await doService.GetAsync(docNo)).Document!.RowVersion;
            var ship = await doService.AddShipmentAsync(docNo, false, token);
            Assert.True(ship.Succeeded, ship.ErrorMessage);
            Assert.True(ship.Document!.ShipmentComplete);
        }
        else
        {
            invService = CreateSut(posting: posting, currentDate: new FixedCurrentDateService(day5));
            var saved = await invService.SaveNewAsync(Request(qty: 4m, price: 30m, date: day3));
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            docNo = saved.InvNo!;
            var ship = await ShipAsync(invService, docNo);
            Assert.True(ship.Succeeded, ship.ErrorMessage);
            Assert.True(ship.Document!.ShipmentComplete);
        }

        if (scenario == "later-count")
        {
            var count = InventoryLedgerTestFixture.CreateStockCount(_factory, day4, enableBackdatedReplay: true);
            var savedCount = await count.SaveAsync(new IvStockCountSaveRequest { CountDate = day4, WHCode = "MAIN", IncludeZeroQty = true });
            Assert.True(savedCount.Succeeded, savedCount.ErrorMessage);
            Assert.True((await count.GenerateAsync(savedCount.Id, discardCounts: false)).Succeeded);
            Assert.True((await count.SaveCountsAsync(savedCount.Id, [new IvStockCountLineCountRequest { BalLocId = pileId, PhysicalQty = 9m }], null)).Succeeded);
            Assert.True((await count.PostAsync(savedCount.Id)).Succeeded);
        }
        else
        {
            var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
            var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = day5,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = scenario == "shortage" ? 7m : 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
                }]
            });
            Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
            Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);
        }

        if (scenario == "qa-hold")
        {
            await using var db = await _factory.CreateDbContextAsync();
            var balance = await db.IvBalLocs.SingleAsync(b => b.Id == pileId);
            db.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
            });
            var qaLine = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 7m };
            var qaCase = new QaCase
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-SA-ROOT",
                CaseDate = day5, Status = QaCaseStatuses.Approved, SourceType = QaSourceTypes.InventoryStock,
                CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [qaLine]
            };
            qaCase.PhysicalHolds.Add(new QaPhysicalHold
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = qaLine, BalLocId = pileId,
                ItemCode = balance.ICode, WarehouseCode = balance.WhCode, LocationCode = balance.LocCode,
                LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus, ReservedBaseQty = 7m,
                Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold, CreatedAtUtc = DateTime.UtcNow
            });
            db.QaCases.Add(qaCase);
            await db.SaveChangesAsync();
        }

        async Task<(int Roots, int Facts, decimal Qty, decimal Value)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                state.OnHandBaseQty, state.InventoryValue);
        }

        var before = await SnapshotAsync();
        string err;
        if (viaDelivery)
        {
            var token = (await doService!.GetAsync(docNo)).Document!.RowVersion;
            var post = await doService.PostAsync([new SaDoKeyedRequest { DoNo = docNo, RowVersion = token }]);
            Assert.False(post.Succeeded, $"Scenario '{scenario}' should refuse backdated DO post.");
            err = post.ErrorMessage ?? post.Posting.FirstOrDefault()?.ErrorMessage ?? string.Empty;
        }
        else
        {
            var post = await invService!.PostAsync([docNo]);
            Assert.False(post.Succeeded, $"Scenario '{scenario}' should refuse backdated direct invoice post.");
            err = post.ErrorMessage ?? post.Posting.FirstOrDefault()?.ErrorMessage ?? string.Empty;
        }
        Assert.DoesNotContain("Shipment incomplete", err, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await SnapshotAsync());
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_backdated_sales_do_and_invoice_replay_later_issue_atomically() =>
        ExerciseSqlServerBackdatedSalesRootAsync(StockCostMethods.Fifo, 220m, 80m, 160m, 100m);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_wac_backdated_sales_do_and_invoice_replay_later_issue_atomically() =>
        ExerciseSqlServerBackdatedSalesRootAsync(StockCostMethods.MovingAverage, 180m, 120m, 130m, 130m);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_standard_backdated_sales_do_and_invoice_replay_later_issue_atomically() =>
        ExerciseSqlServerBackdatedSalesRootAsync(StockCostMethods.Standard, 120m, 80m, 80m, 80m);

    private async Task ExerciseSqlServerBackdatedSalesRootAsync(
        string costMethod, decimal baselineValue, decimal baselineIssueCost,
        decimal postedValue, decimal postedIssueCost)
    {
        await PrepareSqlReceiptFixtureAsync();
        var day1 = new DateTime(2026, 9, 5);
        var day3 = new DateTime(2026, 9, 7);
        var day4 = new DateTime(2026, 9, 8);
        var day5 = new DateTime(2026, 9, 10);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(db, costMethod);
            if (costMethod == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN2", IsActive = true });
            await db.SaveChangesAsync();
        }

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, day5, enableBackdatedReplay: true);
        var mr1 = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day1, RefNo = "SA-SQL-OPEN1",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(mr1.Succeeded, mr1.ErrorMessage);
        Assert.True((await mr.PostAsync([mr1.BatchNo])).Succeeded);

        var mr2 = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day4, RefNo = "SA-SQL-OPEN2",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN2", Quantity = 10m,
                UnitPrice = 20m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(mr2.Succeeded, mr2.ErrorMessage);
        Assert.True((await mr.PostAsync([mr2.BatchNo])).Succeeded);

        int bin1Id, bin2Id;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            bin1Id = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.LocCode == "BIN1").Select(b => b.Id).SingleAsync();
            bin2Id = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.LocCode == "BIN2").Select(b => b.Id).SingleAsync();
        }

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
        var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = day5,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = bin2Id, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN2",
                Quantity = 8m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
        Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        SaDoService CreateDo()
        {
            var postingRepo = new IvStockPostingRepository();
            var salesOrders = new SaSoRepository();
            return new SaDoService(_factory, tenant, Access().Object,
                new FakeDoDocumentNumberingService(), new FixedCurrentDateService(day5),
                new SaDoRepository(), new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
                new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
                InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
                new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
                salesOrders, new SaDocApplicationService(salesOrders, new SaDoRepository()),
                new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
        }
        SaInvoiceService CreateInv() => CreateSut(
            posting: InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
            currentDate: new FixedCurrentDateService(day5));

        async Task AssertStateAsync(decimal expectedQty, decimal expectedValue, decimal expectedIssueCost)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((expectedQty, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(expectedQty - 2m, (await db.IvBalLocs.SingleAsync(b => b.Id == bin1Id)).StdQty);
            Assert.Equal(2m, (await db.IvBalLocs.SingleAsync(b => b.Id == bin2Id)).StdQty);
            if (costMethod == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.ToListAsync();
                Assert.Equal(expectedQty, decimal.Round(layers.Sum(l => l.RemainingQty), 6, MidpointRounding.AwayFromZero));
                Assert.Equal(expectedValue, decimal.Round(layers.Sum(l => l.RemainingValue), 6, MidpointRounding.AwayFromZero));
            }
            var miHist = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == miDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var miFacts = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [miHist]);
            Assert.Equal(expectedIssueCost, decimal.Round(miFacts[miHist.Id].Sum(f => f.CostAmount), 6, MidpointRounding.AwayFromZero));
        }

        async Task AssertSealFailureAtomicAsync(Func<Task<bool>> action)
        {
            async Task<(int Roots, int Facts, int Histories, decimal Qty, decimal Value, decimal? Bin1, decimal? Bin2)> SnapshotAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                    await db.IvTrxHistories.CountAsync(), state.OnHandBaseQty, state.InventoryValue,
                    (await db.IvBalLocs.SingleAsync(b => b.Id == bin1Id)).StdQty,
                    (await db.IvBalLocs.SingleAsync(b => b.Id == bin2Id)).StdQty);
            }
            var before = await SnapshotAsync();
            const string constraint = "TestRejectSalesRootSpSeal";
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'SP' OR [SealedAtUtc] IS NULL)");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () => succeeded = await action());
                Assert.True(error is not null || !succeeded, "An injected seal failure must abort the Sales SP replay.");
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] DROP CONSTRAINT [{constraint}]");
            }
            Assert.Equal(before, await SnapshotAsync());
            await using var check = await _factory.CreateDbContextAsync();
            await check.Database.OpenConnectionAsync();
            await using var command = check.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }

        // Part 1: Backdated SA_DO (4 EA) — seal failure, concurrent post, seal failure, concurrent rollback, cycle 2
        var doSvc = CreateDo();
        var doSaved = await doSvc.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = day3, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
            Lines = [new SaDoLineRequest { ICode = "A100", Qty = 4m, UnitPrice = 30m, FrWarehouse = "MAIN" }]
        });
        Assert.True(doSaved.Succeeded, doSaved.ErrorMessage);
        var doNo = doSaved.DoNo!;
        var doTok = (await doSvc.GetAsync(doNo)).Document!.RowVersion;
        var doShip = await doSvc.AddShipmentAsync(doNo, false, doTok);
        Assert.True(doShip.Succeeded, doShip.ErrorMessage);
        Assert.True(doShip.Document!.ShipmentComplete);

        doTok = (await doSvc.GetAsync(doNo)).Document!.RowVersion;
        await AssertSealFailureAtomicAsync(async () => (await CreateDo().PostAsync([new SaDoKeyedRequest { DoNo = doNo, RowVersion = doTok }])).Succeeded);
        var doPosts = await Task.WhenAll(
            CreateDo().PostAsync([new SaDoKeyedRequest { DoNo = doNo, RowVersion = doTok }]),
            CreateDo().PostAsync([new SaDoKeyedRequest { DoNo = doNo, RowVersion = doTok }]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(doPosts, x => x.Succeeded);
        Assert.Single(doPosts, x => !x.Succeeded);
        await AssertStateAsync(8m, postedValue, postedIssueCost);

        doTok = (await doSvc.GetAsync(doNo)).Document!.RowVersion;
        await AssertSealFailureAtomicAsync(async () => (await CreateDo().RollbackAsync([new SaDoKeyedRequest { DoNo = doNo, RowVersion = doTok }])).Succeeded);
        var doRollbacks = await Task.WhenAll(
            CreateDo().RollbackAsync([new SaDoKeyedRequest { DoNo = doNo, RowVersion = doTok }]),
            CreateDo().RollbackAsync([new SaDoKeyedRequest { DoNo = doNo, RowVersion = doTok }]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(doRollbacks, x => x.Succeeded);
        Assert.Single(doRollbacks, x => !x.Succeeded);
        await AssertStateAsync(12m, baselineValue, baselineIssueCost);

        doTok = (await doSvc.GetAsync(doNo)).Document!.RowVersion;
        Assert.True((await doSvc.PostAsync([new SaDoKeyedRequest { DoNo = doNo, RowVersion = doTok }])).Succeeded);
        await AssertStateAsync(8m, postedValue, postedIssueCost);
        doTok = (await doSvc.GetAsync(doNo)).Document!.RowVersion;
        Assert.True((await doSvc.RollbackAsync([new SaDoKeyedRequest { DoNo = doNo, RowVersion = doTok }])).Succeeded);
        await AssertStateAsync(12m, baselineValue, baselineIssueCost);

        // Part 2: Backdated direct SA_INVOICE (4 EA) — seal failure, concurrent post, GP check, seal failure, concurrent rollback, cycle 2
        var invSvc = CreateInv();
        var invSaved = await invSvc.SaveNewAsync(Request(qty: 4m, price: 30m, date: day3));
        Assert.True(invSaved.Succeeded, invSaved.ErrorMessage);
        var invNo = invSaved.InvNo!;
        var invShip = await ShipAsync(invSvc, invNo);
        Assert.True(invShip.Succeeded, invShip.ErrorMessage);
        Assert.True(invShip.Document!.ShipmentComplete);

        await AssertSealFailureAtomicAsync(async () => (await CreateInv().PostAsync([invNo])).Succeeded);
        var invPosts = await Task.WhenAll(CreateInv().PostAsync([invNo]), CreateInv().PostAsync([invNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(invPosts, x => x.Succeeded);
        Assert.Single(invPosts, x => !x.Succeeded);
        await AssertStateAsync(8m, postedValue, postedIssueCost);
        var gpRow = Assert.Single((await new SalesGrossProfitInquiryService(_factory, tenant)
            .SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = invNo })).Rows);
        Assert.True(gpRow.CogsResolved);
        Assert.Equal(40m, gpRow.Cogs);

        await AssertSealFailureAtomicAsync(async () => (await CreateInv().RollbackAsync([invNo])).Succeeded);
        var invRollbacks = await Task.WhenAll(CreateInv().RollbackAsync([invNo]), CreateInv().RollbackAsync([invNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(invRollbacks, x => x.Succeeded);
        Assert.Single(invRollbacks, x => !x.Succeeded);
        await AssertStateAsync(12m, baselineValue, baselineIssueCost);

        Assert.True((await invSvc.PostAsync([invNo])).Succeeded);
        await AssertStateAsync(8m, postedValue, postedIssueCost);
        Assert.True((await invSvc.RollbackAsync([invNo])).Succeeded);
        await AssertStateAsync(12m, baselineValue, baselineIssueCost);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage, false, 32, 128, 60, 120)]
    [InlineData(StockCostMethods.MovingAverage, true, 32, 128, 60, 120)]
    [InlineData(StockCostMethods.Standard, false, 20, 80, 40, 80)]
    [InlineData(StockCostMethods.Standard, true, 20, 80, 40, 80)]
    [InlineData(StockCostMethods.Fifo, false, 50, 110, 100, 80)]
    [InlineData(StockCostMethods.Fifo, true, 50, 110, 100, 80)]
    public async Task Direct_backdated_sales_return_cdn_replays_later_issue_and_repeats_rollback(
        string costMethod,
        bool viaDelivery,
        decimal baselineValue,
        decimal baselineIssueCost,
        decimal postedValue,
        decimal postedIssueCost)
    {
        var day1 = new DateTime(2026, 9, 5);
        var day2 = new DateTime(2026, 9, 6);
        var day3 = new DateTime(2026, 9, 7);
        var day4 = new DateTime(2026, 9, 8);
        var day5 = new DateTime(2026, 9, 10);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            db.StockCostPolicyRevisions.Add(new StockCostPolicyRevision
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CostMethod = costMethod,
                EffectiveFrom = new DateTime(2026, 1, 1), Status = StockCostPolicyStatuses.Active,
                ApprovedBy = "TEST", ApprovedAtUtc = DateTime.UtcNow, CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            if (costMethod == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            await db.SaveChangesAsync();
        }

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, day5, enableBackdatedReplay: true);
        var mr1 = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day1, RefNo = "CN-ROOT-OPEN1",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(mr1.Succeeded, mr1.ErrorMessage);
        Assert.True((await mr.PostAsync([mr1.BatchNo])).Succeeded);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var invService = CreateSut(posting: posting, currentDate: new FixedCurrentDateService(day5));
        string saleInvNo;
        if (viaDelivery)
        {
            var postingRepo = new IvStockPostingRepository();
            var salesOrders = new SaSoRepository();
            var doService = new SaDoService(_factory, tenant, Access().Object,
                new FakeDoDocumentNumberingService(), new FixedCurrentDateService(day5),
                new SaDoRepository(), new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
                new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
                posting, new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
                salesOrders, new SaDocApplicationService(salesOrders, new SaDoRepository()),
                new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
            var doSaved = await doService.SaveNewAsync(new SaDoSaveRequest
            {
                DoDate = day2, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
                Lines = [new SaDoLineRequest { ICode = "A100", Qty = 4m, UnitPrice = 30m, FrWarehouse = "MAIN" }]
            });
            Assert.True(doSaved.Succeeded, doSaved.ErrorMessage);
            var tok = (await doService.GetAsync(doSaved.DoNo!)).Document!.RowVersion;
            var ship = await doService.AddShipmentAsync(doSaved.DoNo!, false, tok);
            Assert.True(ship.Succeeded, ship.ErrorMessage);
            Assert.True(ship.Document!.ShipmentComplete);
            tok = (await doService.GetAsync(doSaved.DoNo!)).Document!.RowVersion;
            Assert.True((await doService.PostAsync([new SaDoKeyedRequest { DoNo = doSaved.DoNo!, RowVersion = tok }])).Succeeded);

            var linkedInv = await invService.SaveNewAsync(new SaInvoiceSaveRequest
            {
                InvDate = day2, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1",
                Lines = [new SaInvoiceLineRequest
                {
                    ICode = "A100", Qty = 4m, UnitPrice = 30m, FrWarehouse = "MAIN",
                    LinkDo = true, DoNo = doSaved.DoNo, DoLine = 1
                }]
            });
            Assert.True(linkedInv.Succeeded, linkedInv.ErrorMessage);
            Assert.True((await invService.PostAsync([linkedInv.InvNo!])).Succeeded);
            saleInvNo = linkedInv.InvNo!;
        }
        else
        {
            var invSaved = await invService.SaveNewAsync(Request(qty: 4m, price: 30m, date: day2));
            Assert.True(invSaved.Succeeded, invSaved.ErrorMessage);
            var ship = await ShipAsync(invService, invSaved.InvNo!);
            Assert.True(ship.Succeeded, ship.ErrorMessage);
            Assert.True(ship.Document!.ShipmentComplete);
            Assert.True((await invService.PostAsync([invSaved.InvNo!])).Succeeded);
            saleInvNo = invSaved.InvNo!;
        }

        var mr2 = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day4, RefNo = "CN-ROOT-OPEN2",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 4m,
                UnitPrice = 25m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(mr2.Succeeded, mr2.ErrorMessage);
        Assert.True((await mr.PostAsync([mr2.BatchNo])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.LocCode == "BIN1").Select(b => b.Id).SingleAsync();

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
        var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = day5,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 8m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
        Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);

        var cdnService = new SaCdnService(_factory, tenant, Access().Object,
            new FakeCdnDocumentNumberingService(), new RunningNumberService(),
            new FixedCurrentDateService(day5), new SaCdnRepository(), new SaInvoiceRepository(),
            new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), posting, NullLogger<SaCdnService>.Instance);
        var cdnSaved = await cdnService.SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN", DocDate = day3, CustCode = "CUST01", Currency = "MYR",
            InvNo = saleInvNo, SalesmanCode = "SM1", ReturnStock = true,
            Lines = [new SaCdnLineRequest
            {
                ICode = "A100", Qty = 2m, UnitPrice = 30m, SourceInvLine = 1,
                FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(cdnSaved.Succeeded, cdnSaved.ErrorMessage);
        var cdnNo = cdnSaved.DocNo!;
        var gpService = new SalesGrossProfitInquiryService(_factory, tenant);

        async Task AssertStateAsync(decimal expectedQty, decimal expectedValue, decimal expectedIssueCost, bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((expectedQty, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(expectedQty, (await db.IvBalLocs.SingleAsync(b => b.Id == pileId)).StdQty);
            if (costMethod == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.ToListAsync();
                Assert.Equal(expectedQty, decimal.Round(layers.Sum(l => l.RemainingQty), 6, MidpointRounding.AwayFromZero));
                Assert.Equal(expectedValue, decimal.Round(layers.Sum(l => l.RemainingValue), 6, MidpointRounding.AwayFromZero));
            }
            var miHist = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == miDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var miFacts = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [miHist]);
            Assert.Equal(expectedIssueCost, decimal.Round(miFacts[miHist.Id].Sum(f => f.CostAmount), 6, MidpointRounding.AwayFromZero));

            var activeAllocs = await db.SalesReturnCostAllocations.AsNoTracking()
                .Where(a => a.ReturnDocumentType == "SA_CDN" && a.ReturnDocumentNo == cdnNo
                    && a.ReversesAllocationId == null
                    && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id))
                .ToListAsync();
            Assert.Equal(posted ? 1 : 0, activeAllocs.Count);
            if (posted)
                Assert.Equal((2m, 20m), (activeAllocs[0].ReturnedBaseQty, activeAllocs[0].ReturnedCostAmount));
            if (costMethod == StockCostMethods.Standard)
            {
                var activeVars = await db.SalesReturnStandardCostVariances.AsNoTracking()
                    .Where(v => v.ReturnDocumentType == "SA_CDN" && v.ReturnDocumentNo == cdnNo
                        && v.ReversesVarianceId == null
                        && !db.SalesReturnStandardCostVariances.Any(r => r.ReversesVarianceId == v.Id))
                    .ToListAsync();
                Assert.Equal(posted ? 1 : 0, activeVars.Count);
            }
            var gpRow = Assert.Single((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = saleInvNo })).Rows);
            Assert.True(gpRow.CogsResolved);
            Assert.Equal(posted ? 20m : 40m, gpRow.Cogs);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", new DateTime(2026, 9, 1),
                new DateTime(2026, 9, 30), "TEST", CancellationToken.None));
        }

        await AssertStateAsync(2m, baselineValue, baselineIssueCost, posted: false);
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var token = (await cdnService.GetAsync(cdnNo)).Document!.RowVersion;
            var post = await cdnService.PostAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = token }]);
            Assert.True(post.Succeeded, post.ErrorMessage ?? post.Posting.FirstOrDefault()?.ErrorMessage);
            await AssertStateAsync(4m, postedValue, postedIssueCost, posted: true);

            token = (await cdnService.GetAsync(cdnNo)).Document!.RowVersion;
            var rollback = await cdnService.RollbackAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = token }]);
            Assert.True(rollback.Succeeded, rollback.ErrorMessage ?? rollback.Posting.FirstOrDefault()?.ErrorMessage);
            await AssertStateAsync(2m, baselineValue, baselineIssueCost, posted: false);
        }
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("before-sale")]
    [InlineData("cross-month")]
    [InlineData("later-count")]
    [InlineData("rollback-shortage")]
    [InlineData("rollback-qa-hold")]
    public async Task Direct_backdated_sales_return_cdn_rejects_disabled_or_unsupported_tail_atomically(string scenario)
    {
        var day1 = new DateTime(2026, 9, 5);
        var day2 = new DateTime(2026, 9, 6);
        var day3 = new DateTime(2026, 9, 7);
        var day4 = new DateTime(2026, 9, 8);
        var day5 = scenario == "cross-month" ? new DateTime(2026, 10, 1) : new DateTime(2026, 9, 10);
        var replayEnabled = scenario != "disabled";

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            await db.SaveChangesAsync();
        }

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, day5, enableBackdatedReplay: true);
        var mr1 = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day1, RefNo = "CN-GRD-OPEN",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(mr1.Succeeded, mr1.ErrorMessage);
        Assert.True((await mr.PostAsync([mr1.BatchNo])).Succeeded);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var invService = CreateSut(
            posting: InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
            currentDate: new FixedCurrentDateService(day5));
        var invSaved = await invService.SaveNewAsync(Request(qty: 4m, price: 30m, date: day2));
        Assert.True(invSaved.Succeeded, invSaved.ErrorMessage);
        var ship = await ShipAsync(invService, invSaved.InvNo!);
        Assert.True(ship.Succeeded, ship.ErrorMessage);
        Assert.True(ship.Document!.ShipmentComplete);
        Assert.True((await invService.PostAsync([invSaved.InvNo!])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.LocCode == "BIN1").Select(b => b.Id).SingleAsync();

        var cdnPosting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: replayEnabled,
            qaPhysical: scenario == "rollback-qa-hold" ? new QaPhysicalHoldAuthorizationService() : null);
        var cdnService = new SaCdnService(_factory, tenant, Access().Object,
            new FakeCdnDocumentNumberingService(), new RunningNumberService(),
            new FixedCurrentDateService(day5), new SaCdnRepository(), new SaInvoiceRepository(),
            new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), cdnPosting, NullLogger<SaCdnService>.Instance);

        var cdnDate = scenario == "before-sale" ? day1 : day3;
        var cdnSaved = await cdnService.SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN", DocDate = cdnDate, CustCode = "CUST01", Currency = "MYR",
            InvNo = invSaved.InvNo!, SalesmanCode = "SM1", ReturnStock = true,
            Lines = [new SaCdnLineRequest
            {
                ICode = "A100", Qty = 2m, UnitPrice = 30m, SourceInvLine = 1,
                FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(cdnSaved.Succeeded, cdnSaved.ErrorMessage);
        var cdnNo = cdnSaved.DocNo!;

        if (scenario is "rollback-shortage" or "rollback-qa-hold")
        {
            var tok = (await cdnService.GetAsync(cdnNo)).Document!.RowVersion;
            var posted = await cdnService.PostAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = tok }]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }

        if (scenario == "later-count")
        {
            var count = InventoryLedgerTestFixture.CreateStockCount(_factory, day4, enableBackdatedReplay: true);
            var savedCount = await count.SaveAsync(new IvStockCountSaveRequest { CountDate = day4, WHCode = "MAIN", IncludeZeroQty = true });
            Assert.True(savedCount.Succeeded, savedCount.ErrorMessage);
            Assert.True((await count.GenerateAsync(savedCount.Id, discardCounts: false)).Succeeded);
            Assert.True((await count.SaveCountsAsync(savedCount.Id, [new IvStockCountLineCountRequest { BalLocId = pileId, PhysicalQty = 5m }], null)).Succeeded);
            Assert.True((await count.PostAsync(savedCount.Id)).Succeeded);
        }
        else
        {
            var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
            var miQty = scenario == "rollback-shortage" ? 7m : 2m;
            var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = day5,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = miQty, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
                }]
            });
            Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
            Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);
        }

        if (scenario == "rollback-qa-hold")
        {
            await using var db = await _factory.CreateDbContextAsync();
            var balance = await db.IvBalLocs.SingleAsync(b => b.Id == pileId);
            db.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
            });
            var qaLine = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 5m };
            var qaCase = new QaCase
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-CN-ROOT",
                CaseDate = day5, Status = QaCaseStatuses.Approved, SourceType = QaSourceTypes.InventoryStock,
                CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [qaLine]
            };
            qaCase.PhysicalHolds.Add(new QaPhysicalHold
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = qaLine, BalLocId = pileId,
                ItemCode = balance.ICode, WarehouseCode = balance.WhCode, LocationCode = balance.LocCode,
                LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus, ReservedBaseQty = 5m,
                Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold, CreatedAtUtc = DateTime.UtcNow
            });
            db.QaCases.Add(qaCase);
            await db.SaveChangesAsync();
        }

        async Task<(int Roots, int Facts, int Allocs, decimal Qty, decimal Value)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.SalesReturnCostAllocations.CountAsync(), state.OnHandBaseQty, state.InventoryValue);
        }

        var before = await SnapshotAsync();
        var token = (await cdnService.GetAsync(cdnNo)).Document!.RowVersion;
        var res = scenario is "rollback-shortage" or "rollback-qa-hold"
            ? await cdnService.RollbackAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = token }])
            : await cdnService.PostAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = token }]);
        Assert.False(res.Succeeded, $"Scenario '{scenario}' should refuse backdated SA_CDN.");
        Assert.Equal(before, await SnapshotAsync());
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_wac_backdated_sales_return_cdn_replays_later_issue_atomically() =>
        ExerciseSqlServerBackdatedSalesReturnCdnReplayAsync(StockCostMethods.MovingAverage, 32m, 128m, 60m, 120m);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_standard_backdated_sales_return_cdn_replays_later_issue_atomically() =>
        ExerciseSqlServerBackdatedSalesReturnCdnReplayAsync(StockCostMethods.Standard, 20m, 80m, 40m, 80m);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_fifo_backdated_sales_return_cdn_replays_later_issue_atomically() =>
        ExerciseSqlServerBackdatedSalesReturnCdnReplayAsync(StockCostMethods.Fifo, 50m, 110m, 100m, 80m);

    private async Task ExerciseSqlServerBackdatedSalesReturnCdnReplayAsync(
        string costMethod, decimal baselineValue, decimal baselineIssueCost, decimal postedValue, decimal postedIssueCost)
    {
        await PrepareSqlReceiptFixtureAsync();
        var day1 = new DateTime(2026, 9, 5);
        var day2 = new DateTime(2026, 9, 6);
        var day3 = new DateTime(2026, 9, 7);
        var day4 = new DateTime(2026, 9, 8);
        var day5 = new DateTime(2026, 9, 10);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            db.StockCostPolicyRevisions.Add(new StockCostPolicyRevision
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CostMethod = costMethod,
                EffectiveFrom = new DateTime(2026, 1, 1), Status = StockCostPolicyStatuses.Active,
                ApprovedBy = "TEST", ApprovedAtUtc = DateTime.UtcNow, CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            if (costMethod == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            await db.SaveChangesAsync();
        }

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, day5, enableBackdatedReplay: true);
        var mr1 = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day1, RefNo = "CN-SQL-OPEN1",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(mr1.Succeeded, mr1.ErrorMessage);
        Assert.True((await mr.PostAsync([mr1.BatchNo])).Succeeded);

        var invSvc = CreateSut(
            posting: InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
            currentDate: new FixedCurrentDateService(day5));
        var invSaved = await invSvc.SaveNewAsync(Request(qty: 4m, price: 30m, date: day2));
        Assert.True(invSaved.Succeeded, invSaved.ErrorMessage);
        var ship = await ShipAsync(invSvc, invSaved.InvNo!);
        Assert.True(ship.Succeeded, ship.ErrorMessage);
        Assert.True(ship.Document!.ShipmentComplete);
        Assert.True((await invSvc.PostAsync([invSaved.InvNo!])).Succeeded);

        var mr2 = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day4, RefNo = "CN-SQL-OPEN2",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 4m,
                UnitPrice = 25m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(mr2.Succeeded, mr2.ErrorMessage);
        Assert.True((await mr.PostAsync([mr2.BatchNo])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.LocCode == "BIN1").Select(b => b.Id).SingleAsync();

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
        var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = day5,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 8m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
        Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        SaCdnService CreateCdn() => new(_factory, tenant, Access().Object,
            new FakeCdnDocumentNumberingService(), new RunningNumberService(),
            new FixedCurrentDateService(day5), new SaCdnRepository(), new SaInvoiceRepository(),
            new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory),
            InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
            NullLogger<SaCdnService>.Instance);

        var cdnSvc = CreateCdn();
        var cdnSaved = await cdnSvc.SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN", DocDate = day3, CustCode = "CUST01", Currency = "MYR",
            InvNo = invSaved.InvNo!, SalesmanCode = "SM1", ReturnStock = true,
            Lines = [new SaCdnLineRequest
            {
                ICode = "A100", Qty = 2m, UnitPrice = 30m, SourceInvLine = 1,
                FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(cdnSaved.Succeeded, cdnSaved.ErrorMessage);
        var cdnNo = cdnSaved.DocNo!;
        var gpService = new SalesGrossProfitInquiryService(_factory, tenant);

        async Task AssertStateAsync(decimal expectedQty, decimal expectedValue, decimal expectedIssueCost, bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((expectedQty, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            if (costMethod == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.ToListAsync();
                Assert.Equal(expectedQty, decimal.Round(layers.Sum(l => l.RemainingQty), 6, MidpointRounding.AwayFromZero));
                Assert.Equal(expectedValue, decimal.Round(layers.Sum(l => l.RemainingValue), 6, MidpointRounding.AwayFromZero));
            }
            var miHist = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == miDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var miFacts = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [miHist]);
            Assert.Equal(expectedIssueCost, decimal.Round(miFacts[miHist.Id].Sum(f => f.CostAmount), 6, MidpointRounding.AwayFromZero));
            var gpRow = Assert.Single((await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = invSaved.InvNo! })).Rows);
            Assert.True(gpRow.CogsResolved);
            Assert.Equal(posted ? 20m : 40m, gpRow.Cogs);
            Assert.True(gpRow.RevenueResolved);
            Assert.Equal(posted ? 60m : 120m, gpRow.NetSales);
            Assert.Equal(posted ? 40m : 80m, gpRow.GrossProfit);
            if (posted && costMethod == StockCostMethods.MovingAverage)
            {
                var detail = await db.SaCdnDetails.SingleAsync(d => d.DocNo == cdnNo);
                detail.SourceInvLine = null;
                await db.SaveChangesAsync();
                try
                {
                    var unresolved = await gpService.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = invSaved.InvNo! });
                    var row = Assert.Single(unresolved.Rows);
                    Assert.True(row.CogsResolved);
                    Assert.False(row.RevenueResolved);
                    Assert.Null(row.GrossProfit);
                    Assert.Equal(1, unresolved.Totals.UnresolvedLineCount);
                }
                finally
                {
                    detail.SourceInvLine = 1;
                    await db.SaveChangesAsync();
                }
            }
        }

        async Task AssertSealFailureAtomicAsync(Func<Task<bool>> action)
        {
            async Task<(int Roots, int Facts, int Allocs, decimal Qty, decimal Value)> SnapshotAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                    await db.SalesReturnCostAllocations.CountAsync(), state.OnHandBaseQty, state.InventoryValue);
            }
            var before = await SnapshotAsync();
            const string constraint = "TestRejectSalesReturnCdnCrSeal";
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'CR' OR [SealedAtUtc] IS NULL)");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () => succeeded = await action());
                Assert.True(error is not null || !succeeded, "An injected seal failure must abort the Sales return CR replay.");
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] DROP CONSTRAINT [{constraint}]");
            }
            Assert.Equal(before, await SnapshotAsync());
            await using var check = await _factory.CreateDbContextAsync();
            await check.Database.OpenConnectionAsync();
            await using var command = check.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }

        var tok = (await cdnSvc.GetAsync(cdnNo)).Document!.RowVersion;
        await AssertSealFailureAtomicAsync(async () => (await CreateCdn().PostAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = tok }])).Succeeded);
        var posts = await Task.WhenAll(
            CreateCdn().PostAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = tok }]),
            CreateCdn().PostAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = tok }]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, x => x.Succeeded);
        Assert.Single(posts, x => !x.Succeeded);
        await AssertStateAsync(4m, postedValue, postedIssueCost, posted: true);

        tok = (await cdnSvc.GetAsync(cdnNo)).Document!.RowVersion;
        await AssertSealFailureAtomicAsync(async () => (await CreateCdn().RollbackAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = tok }])).Succeeded);
        var rollbacks = await Task.WhenAll(
            CreateCdn().RollbackAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = tok }]),
            CreateCdn().RollbackAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = tok }]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, x => x.Succeeded);
        Assert.Single(rollbacks, x => !x.Succeeded);
        await AssertStateAsync(2m, baselineValue, baselineIssueCost, posted: false);

        // Cycle 2 repost & rollback
        tok = (await cdnSvc.GetAsync(cdnNo)).Document!.RowVersion;
        Assert.True((await cdnSvc.PostAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = tok }])).Succeeded);
        await AssertStateAsync(4m, postedValue, postedIssueCost, posted: true);
        tok = (await cdnSvc.GetAsync(cdnNo)).Document!.RowVersion;
        Assert.True((await cdnSvc.RollbackAsync([new SaCdnKeyedRequest { DocNo = cdnNo, RowVersion = tok }])).Succeeded);
        await AssertStateAsync(2m, baselineValue, baselineIssueCost, posted: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_reprices_direct_sale_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_purchase_invoice_before_direct_sale_rolls_back_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, purchaseBeforeSale: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_sales_return_after_backdated_purchase_invoice_uses_corrected_cost()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, returnAfterPurchase: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_reprices_unbilled_delivery_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, viaDelivery: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_reprices_billed_delivery_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, viaDelivery: true, billingMode: 1);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_sales_return_after_backdated_purchase_invoice_uses_corrected_delivery_cost()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, viaDelivery: true, billingMode: 1, returnAfterPurchase: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_reprices_direct_sale_and_issue_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterIssue: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_reprices_billed_delivery_and_issue_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterIssue: true, viaDelivery: true, billingMode: 1);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_reprices_sale_and_two_issues_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterIssue: true, splitIssue: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_replays_sale_and_ninety_nine_issues_at_boundary()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterIssue: true, maxMixed: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_reprices_sale_issue_and_receipt_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterReceipt: true, laterIssue: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_reprices_delivery_and_receipt_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterReceipt: true, viaDelivery: true, billingMode: 1);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_reprices_sale_and_goods_receipt_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterGoodsReceipt: true, laterIssue: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_reprices_delivery_and_goods_receipt_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, laterGoodsReceipt: true, viaDelivery: true, billingMode: 1);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_purchase_invoice_before_sale_and_goods_receipt_rolls_back_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, purchaseBeforeSale: true, laterGoodsReceipt: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_purchase_invoice_before_canceled_sale_rolls_back_and_reposts_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, purchaseBeforeSale: true, verifyCanceledSaleReplay: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_after_canceled_sale_posts_and_rolls_back_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, reverseSaleBeforePurchase: true,
            verifyInitialCanceledSaleReplay: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_purchase_invoice_rollback_after_sale_cancellation_is_blocked_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, purchaseBeforeSale: true, verifyCanceledSaleCost: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_purchase_invoice_after_sale_cancellation_is_blocked_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, reverseSaleBeforePurchase: true,
            viaDelivery: true, billingMode: 1);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_purchase_invoice_during_canceled_sale_is_blocked_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(11m, reverseSaleBeforePurchase: true, invoiceAtSaleDate: true);
    }

    private async Task ExerciseBackdatedPurchaseInvoiceBeforeSaleAsync(decimal invoicePrice,
        bool enabled = true, bool damageSale = false, bool laterIssue = false, bool returnDraft = false,
        bool purchaseBeforeSale = false, bool returnAfterPurchase = false, bool viaDelivery = false,
        int billingMode = 0, bool damageApplication = false, bool changeBillingAfterPlan = false,
        bool damageReplayAudit = false, bool issueBeforeSale = false, bool damageMixedIssue = false,
        bool laterReceipt = false, bool splitIssue = false, bool maxMixed = false,
        bool receiptBeforeSale = false, bool damageLaterReceipt = false, bool laterGoodsReceipt = false,
        bool verifyCanceledSaleCost = false, bool reverseSaleBeforePurchase = false, bool invoiceAtSaleDate = false,
        string? damagedCanceledSale = null, bool verifyCanceledSaleReplay = false,
        string? canceledSaleReplayRefusal = null, bool verifyInitialCanceledSaleReplay = false)
    {
        var scenarioDate = FixedToday;
        if (verifyCanceledSaleCost || reverseSaleBeforePurchase || verifyCanceledSaleReplay)
        {
            await using var clockDb = await _factory.CreateDbContextAsync();
            await InventoryLedgerTestFixture.SeedCompanyAsync(clockDb);
            scenarioDate = (await StockBusinessTime.NowAsync(clockDb, "DEMO")).Date;
            if ((verifyCanceledSaleCost || verifyCanceledSaleReplay || verifyInitialCanceledSaleReplay) && scenarioDate.Day == 1)
            {
                // Keep the isolated fixture within one open month even on the
                // first local day, without changing the machine clock.
                var nowUtc = DateTime.UtcNow;
                var zone = TimeZoneInfo.GetSystemTimeZones().Select(z => new
                    { Zone = z, Local = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, z) })
                    .Where(x => x.Zone.Id.Length <= 64 && x.Local.Day != 1)
                    .OrderByDescending(x => Math.Min(x.Local.TimeOfDay.TotalMinutes,
                        1440 - x.Local.TimeOfDay.TotalMinutes)).First().Zone;
                var company = await clockDb.Companies.SingleAsync(c => c.CompanyCode == "DEMO");
                company.TimeZoneId = zone.Id;
                await clockDb.SaveChangesAsync();
                scenarioDate = (await StockBusinessTime.NowAsync(clockDb, "DEMO")).Date;
            }
        }
        var receiptDate = scenarioDate.Day == 1 ? scenarioDate : scenarioDate.AddDays(-1);
        var balanceId = await SeedBalLocAsync(0m, scenarioDate.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
            db.PoSuppliers.Add(new PoSupplier
            {
                CompanyCode = "DEMO", BranchCode = "HQ", SuppCode = "SUP01", SuppName = "Supplier",
                Currency = "MYR", GlCode = "AP001", IsActive = true, RowVersion = [1]
            });
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST", PoRelNo = 1,
                PoDate = receiptDate, Status = "NEW", VendCode = "SUP01", CurCode = "MYR",
                RowVersion = [1], Details = [new PoOrderDetail
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST", PoRelNo = 1,
                    Line = 1, ICode = "A100", PoQty = 10m, PoPurQty = 10m, PoUnitPrice = 10m,
                    NetAmount = 100m, PurchaseUom = "EA", StdUom = "EA", PackSz = 1m,
                    CurCode = "MYR", ToWarehouse = "MAIN"
                }]
            });
            await db.SaveChangesAsync();
        }
        var openingService = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, scenarioDate,
            enableBackdatedReplay: true);
        var opening = await openingService.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = scenarioDate.AddDays(-5), RefNo = "AUTO", Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 15m,
                UnitPrice = 3m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(opening.Succeeded, opening.ErrorMessage);
        Assert.True((await openingService.PostAsync([opening.BatchNo])).Succeeded);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var goods = new IvGoodsReceiptService(_factory, tenant, Access().Object,
            new RunningNumberService(), new FixedCurrentDateService(scenarioDate),
            new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(),
            InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var received = await goods.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = receiptDate,
            Lines = [new IvGoodsReceiptLineRequest
            {
                PoNo = "PO-TEST", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN",
                ToLocation = "BIN1", ToRecvQty = 3m
            }]
        });
        Assert.True(received.Succeeded, received.ErrorMessage);
        var goodsPost = await goods.PostAsync([received.BatchNo]);
        Assert.True(goodsPost.Succeeded, goodsPost.ErrorMessage);
        IBranchStockTransactionLock branchLock = new BranchStockTransactionLock();
        if (changeBillingAfterPlan)
        {
            var actualLock = branchLock;
            var changed = false;
            var mock = new Mock<IBranchStockTransactionLock>();
            mock.Setup(x => x.AcquireAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (AppDbContext lockedDb, string company, string branch, CancellationToken ct) =>
                {
                    await actualLock.AcquireAsync(lockedDb, company, branch, ct);
                    if (changed) return;
                    changed = true;
                    await lockedDb.SaDocApplications.Where(a => a.SourceDocType == SaDocTypes.Do)
                        .ExecuteUpdateAsync(u => u.SetProperty(a => a.AppliedAmount, a => (a.AppliedAmount ?? 0m) + 1m), ct);
                });
            branchLock = mock.Object;
        }
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var purchase = new PoInvoiceService(_factory, tenant, Access().Object,
            new FakePoInvoiceDocumentNumberingService(), new FixedCurrentDateService(scenarioDate),
            new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["OpenPeriodBackdatedReplayEnabled"] = enabled ? "true" : "false" }).Build());
        var draft = await purchase.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = invoiceAtSaleDate ? scenarioDate : receiptDate, VendorCode = "SUP01",
            InvNo = "SUP-REPLAY", Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest
            {
                ICode = "A100", IDesc = "Stock item", Qty = 3m, UnitPrice = invoicePrice,
                SellingUom = "EA", PoNo = "PO-TEST", PoRelNo = 1, PoLineNo = 1,
                TaxGroup = "SR", ItemGlCode = "GLPUR"
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        if (purchaseBeforeSale)
        {
            var earlyPost = await purchase.PostAsync([new PoInvoiceKeyedRequest
                { DocNo = draft.DocNo!, RowVersion = draft.Document!.RowVersion }]);
            Assert.True(earlyPost.Succeeded, earlyPost.ErrorMessage);
        }
        var issueService = laterIssue
            ? InventoryLedgerTestFixture.CreateMiscIssue(_factory, scenarioDate, enableBackdatedReplay: true) : null;
        int? issueBatchNo = null;
        async Task PostMixedIssueAsync()
        {
            IvMiscIssueLineRequest IssueLine(decimal quantity) => new()
            {
                FromBalLocId = balanceId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = string.Empty, Quantity = quantity, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", UnitPrice = 3m
            };
            var saved = await issueService!.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = scenarioDate,
                Lines = maxMixed ? Enumerable.Range(0, 99).Select(_ => IssueLine(0.1m)).ToArray()
                    : splitIssue ? [IssueLine(0.5m), IssueLine(0.5m)] : [IssueLine(1m)]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            var posted = await issueService.PostAsync([saved.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            issueBatchNo = saved.BatchNo;
        }
        if (laterIssue && issueBeforeSale)
            await PostMixedIssueAsync();
        var hasLaterReceipt = laterReceipt || laterGoodsReceipt;
        var laterReceiptService = laterReceipt
            ? InventoryLedgerTestFixture.CreateMiscReceipt(_factory, scenarioDate, enableBackdatedReplay: true) : null;
        int? laterReceiptBatch = null;
        async Task PostLaterReceiptAsync()
        {
            if (laterGoodsReceipt)
            {
                var goodsSaved = await goods.SaveNewAsync(new IvGoodsReceiptSaveRequest
                {
                    TrxType = IvTrxTypes.GoodsReceive, TrxDate = scenarioDate,
                    Lines = [new IvGoodsReceiptLineRequest
                    {
                        PoNo = "PO-TEST", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN",
                        ToLocation = "BIN1", ToRecvQty = 1m
                    }]
                });
                Assert.True(goodsSaved.Succeeded, goodsSaved.ErrorMessage);
                var goodsPosted = await goods.PostAsync([goodsSaved.BatchNo]);
                Assert.True(goodsPosted.Succeeded, goodsPosted.ErrorMessage);
                laterReceiptBatch = goodsSaved.BatchNo;
                return;
            }
            var saved = await laterReceiptService!.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = scenarioDate, RefNo = "AUTO", Lines = [new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 1m,
                    UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = "ADJ"
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            var posted = await laterReceiptService.PostAsync([saved.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            laterReceiptBatch = saved.BatchNo;
        }
        if (hasLaterReceipt && receiptBeforeSale)
            await PostLaterReceiptAsync();
        var sale = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(_factory,
            enableBackdatedReplay: true), currentDate: new FixedCurrentDateService(scenarioDate));
        SaDoService? delivery = null;
        string? deliveryNo = null;
        string? salesInvoiceNo = null;
        string? secondSalesInvoiceNo = null;
        string saleHistoryNo;
        if (viaDelivery)
        {
            var postingRepo = new IvStockPostingRepository();
            var salesOrders = new SaSoRepository();
            delivery = new SaDoService(_factory, tenant, Access().Object,
                new FakeDoDocumentNumberingService(), new FixedCurrentDateService(scenarioDate),
                new SaDoRepository(), new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
                new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
                InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
                new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
                salesOrders, new SaDocApplicationService(salesOrders, new SaDoRepository()),
                new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
            var saved = await delivery.SaveNewAsync(new SaDoSaveRequest
            {
                DoDate = scenarioDate, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
                Lines = [new SaDoLineRequest { ICode = "A100", Qty = 4m, UnitPrice = 10m, FrWarehouse = "MAIN" }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            deliveryNo = saved.DoNo!;
            var token = (await delivery.GetAsync(deliveryNo)).Document!.RowVersion;
            var shipment = await delivery.AddShipmentAsync(deliveryNo, false, token);
            Assert.True(shipment.Succeeded, shipment.ErrorMessage);
            token = (await delivery.GetAsync(deliveryNo)).Document!.RowVersion;
            var posted = await delivery.PostAsync([new SaDoKeyedRequest { DoNo = deliveryNo, RowVersion = token }]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            saleHistoryNo = deliveryNo;
            if (billingMode != 0)
            {
                var invoice = await sale.SaveNewAsync(new SaInvoiceSaveRequest
                {
                    InvDate = scenarioDate, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1",
                    Lines = [new SaInvoiceLineRequest
                    {
                        ICode = "A100", Qty = billingMode is 2 or 3 ? 2m : 4m, UnitPrice = 10m,
                        FrWarehouse = "MAIN", LinkDo = true, DoNo = deliveryNo, DoLine = 1
                    }]
                });
                Assert.True(invoice.Succeeded, invoice.ErrorMessage);
                salesInvoiceNo = invoice.InvNo!;
                var billed = await sale.PostAsync([salesInvoiceNo]);
                Assert.True(billed.Succeeded, billed.ErrorMessage);
                if (billingMode == 3)
                {
                    var second = await sale.SaveNewAsync(new SaInvoiceSaveRequest
                    {
                        InvDate = scenarioDate, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1",
                        Lines = [new SaInvoiceLineRequest
                        {
                            ICode = "A100", Qty = 1m, UnitPrice = 10m,
                            FrWarehouse = "MAIN", LinkDo = true, DoNo = deliveryNo, DoLine = 1
                        }]
                    });
                    Assert.True(second.Succeeded, second.ErrorMessage);
                    secondSalesInvoiceNo = second.InvNo!;
                    var billedSecond = await sale.PostAsync([secondSalesInvoiceNo]);
                    Assert.True(billedSecond.Succeeded, billedSecond.ErrorMessage);
                }
            }
        }
        else
        {
            var saleDoc = await sale.SaveNewAsync(Request(qty: 4m, price: 10m, date: scenarioDate));
            Assert.True(saleDoc.Succeeded, saleDoc.ErrorMessage);
            salesInvoiceNo = saleDoc.InvNo!;
            saleHistoryNo = salesInvoiceNo;
            var shipped = await ShipAsync(sale, salesInvoiceNo);
            Assert.True(shipped.Succeeded, shipped.ErrorMessage);
            var salePost = await sale.PostAsync([salesInvoiceNo]);
            Assert.True(salePost.Succeeded, salePost.ErrorMessage);
        }
        if (laterIssue && !issueBeforeSale)
            await PostMixedIssueAsync();
        if (hasLaterReceipt && !receiptBeforeSale)
            await PostLaterReceiptAsync();
        if (returnDraft)
        {
            var note = new SaCdnService(_factory, tenant, Access().Object,
                new FakeCdnDocumentNumberingService(), new RunningNumberService(),
                new FixedCurrentDateService(scenarioDate), new SaCdnRepository(),
                new SaInvoiceRepository(), new IvStockPostingRepository(),
                new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
                InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
                NullLogger<SaCdnService>.Instance);
            var saved = await note.SaveNewAsync(new SaCdnSaveRequest
            {
                Type = "CN", DocDate = scenarioDate, CustCode = "CUST01", Currency = "MYR",
                InvNo = salesInvoiceNo, SalesmanCode = "SM1", ReturnStock = true,
                Lines = [new SaCdnLineRequest
                {
                    ICode = "A100", Qty = 1m, UnitPrice = 10m, SourceInvLine = 1,
                    FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
        }

        async Task<(decimal Qty, decimal Value, decimal Balance, decimal Invoiced, string Status,
            decimal SaleCost, int Facts, int Postings, int Runs, int Effects, int Settlements, int Adjustments,
            decimal? IssueCost, decimal Received)> CaptureAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            var history = await db.IvTrxHistories.SingleAsync(h => h.TrxType == IvTrxTypes.SalesOut
                && h.EntryRole == "ORIGINAL" && h.InvNo == saleHistoryNo);
            var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
            decimal? issueCost = null;
            if (issueBatchNo is int issueBatch)
            {
                var issueHistories = await db.IvTrxHistories.Where(h => h.BatchNo == issueBatch
                    && h.TrxType == IvTrxTypes.MiscellaneousIssue && h.EntryRole == "ORIGINAL").ToArrayAsync();
                Assert.Equal(maxMixed ? 99 : splitIssue ? 2 : 1, issueHistories.Length);
                var issueActive = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", issueHistories);
                issueCost = issueHistories.Sum(h => Assert.Single(issueActive[h.Id]).CostAmount);
            }
            var purchaseLine = await db.PoOrderDetails.SingleAsync();
            return (state.OnHandBaseQty, state.InventoryValue, (await db.IvBalLocs.SingleAsync(b => b.Id == balanceId)).StdQty,
                purchaseLine.InvoicedQty,
                (await db.PoInvoices.SingleAsync(p => p.DocNo == draft.DocNo)).Status,
                Assert.Single(active[history.Id]).CostAmount, await db.StockValuationFacts.CountAsync(),
                await db.StockPostings.CountAsync(), await db.StockReplayRuns.CountAsync(),
                await db.StockReplayEffects.CountAsync(), await db.PurchaseReceiptCostSettlements.CountAsync(),
                await db.PurchaseCostAdjustments.CountAsync(), issueCost, purchaseLine.RecvQty);
        }
        async Task AssertStateAsync(decimal value, decimal saleCost, decimal invoiced)
        {
            var state = await CaptureAsync();
            Assert.Equal((14m, value, 14m, invoiced, saleCost),
                (state.Qty, state.Value, state.Balance, state.Invoiced, state.SaleCost));
            if (salesInvoiceNo is not null)
            {
                var expectedInvoiceCogs = billingMode is 2 or 3
                    ? decimal.Round(saleCost * 0.5m, 6, MidpointRounding.AwayFromZero)
                    : saleCost;
                var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
                var row = Assert.Single((await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery
                    { InvoiceNo = salesInvoiceNo })).Rows);
                Assert.True(row.CogsResolved);
                Assert.Equal(expectedInvoiceCogs, row.Cogs);
                var valuationQuery = new StockValuationQueryService(_factory, tenant);
                var queryCogs = await valuationQuery.GetInvoiceCogsAsync(salesInvoiceNo);
                Assert.True(queryCogs.IsFullyResolved);
                Assert.Equal(expectedInvoiceCogs, queryCogs.TotalCogs);
                if (secondSalesInvoiceNo is not null)
                {
                    var expectedSecondCogs = decimal.Round(saleCost * 0.25m, 6, MidpointRounding.AwayFromZero);
                    var secondRow = Assert.Single((await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery
                        { InvoiceNo = secondSalesInvoiceNo })).Rows);
                    Assert.True(secondRow.CogsResolved);
                    Assert.Equal(expectedSecondCogs, secondRow.Cogs);
                    var secondQueryCogs = await valuationQuery.GetInvoiceCogsAsync(secondSalesInvoiceNo);
                    Assert.True(secondQueryCogs.IsFullyResolved);
                    Assert.Equal(expectedSecondCogs, secondQueryCogs.TotalCogs);
                }
            }
            await using var db = await _factory.CreateDbContextAsync();
            var first = new DateTime(scenarioDate.Year, scenarioDate.Month, 1);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
        }
        async Task AssertMixedStateAsync(decimal value, decimal saleCost, decimal issueCost, decimal invoiced)
        {
            var state = await CaptureAsync();
            var expectedQty = maxMixed ? 4.1m : 13m;
            Assert.Equal((expectedQty, value, expectedQty, invoiced, saleCost, (decimal?)issueCost),
                (state.Qty, state.Value, state.Balance, state.Invoiced, state.SaleCost, state.IssueCost));
            if (salesInvoiceNo is not null)
            {
                var expectedInvoiceCogs = billingMode is 2 or 3
                    ? decimal.Round(saleCost * 0.5m, 6, MidpointRounding.AwayFromZero)
                    : saleCost;
                var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
                var row = Assert.Single((await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery
                    { InvoiceNo = salesInvoiceNo })).Rows);
                Assert.True(row.CogsResolved);
                Assert.Equal(expectedInvoiceCogs, row.Cogs);
                var valuationQuery = new StockValuationQueryService(_factory, tenant);
                var queryCogs = await valuationQuery.GetInvoiceCogsAsync(salesInvoiceNo);
                Assert.True(queryCogs.IsFullyResolved);
                Assert.Equal(expectedInvoiceCogs, queryCogs.TotalCogs);
                if (secondSalesInvoiceNo is not null)
                {
                    var expectedSecondCogs = decimal.Round(saleCost * 0.25m, 6, MidpointRounding.AwayFromZero);
                    var secondRow = Assert.Single((await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery
                        { InvoiceNo = secondSalesInvoiceNo })).Rows);
                    Assert.True(secondRow.CogsResolved);
                    Assert.Equal(expectedSecondCogs, secondRow.Cogs);
                    var secondQueryCogs = await valuationQuery.GetInvoiceCogsAsync(secondSalesInvoiceNo);
                    Assert.True(secondQueryCogs.IsFullyResolved);
                    Assert.Equal(expectedSecondCogs, secondQueryCogs.TotalCogs);
                }
            }
            await using var db = await _factory.CreateDbContextAsync();
            if (splitIssue)
            {
                var histories = await db.IvTrxHistories.Where(h => h.BatchNo == issueBatchNo
                    && h.TrxType == IvTrxTypes.MiscellaneousIssue && h.EntryRole == "ORIGINAL").ToArrayAsync();
                Assert.Equal(2, histories.Length);
                var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", histories);
                Assert.All(histories, history => Assert.Equal(issueCost / 2m, Assert.Single(active[history.Id]).CostAmount));
            }
            var first = new DateTime(scenarioDate.Year, scenarioDate.Month, 1);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
        }
        async Task<PoInvoiceOperationResult> ChangeInvoiceAsync(bool posting)
        {
            var current = (await purchase.GetAsync(draft.DocNo!)).Document!;
            var key = new PoInvoiceKeyedRequest { DocNo = draft.DocNo!, RowVersion = current.RowVersion };
            return posting ? await purchase.PostAsync([key]) : await purchase.RollbackAsync([key]);
        }
        async Task AssertSaleBusyAsync(bool posting, bool holdInvoice = false)
        {
            var before = await CaptureAsync();
            await using var holding = await _factory.CreateDbContextAsync();
            await using var tx = await holding.Database.BeginTransactionAsync();
            if (deliveryNo is not null && !holdInvoice)
            {
                var held = await holding.SaDos.FromSqlInterpolated($@"SELECT * FROM dbo.SaDO WITH (UPDLOCK, HOLDLOCK)
                    WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND DONo = {deliveryNo}")
                    .AsNoTracking().ToArrayAsync();
                Assert.Single(held);
            }
            else
            {
                var held = await holding.SaInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK)
                    WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND InvNo = {salesInvoiceNo}")
                    .AsNoTracking().ToArrayAsync();
                Assert.Single(held);
            }
            var result = await ChangeInvoiceAsync(posting).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(result.Succeeded);
            Assert.Contains("busy", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync();
            Assert.Equal(before, await CaptureAsync());
        }
        async Task AssertPurchaseBusyAsync(bool posting)
        {
            var before = await CaptureAsync();
            await using var holding = await _factory.CreateDbContextAsync();
            await using var tx = await holding.Database.BeginTransactionAsync();
            var held = await holding.PoOrders.FromSqlInterpolated($@"SELECT * FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK)
                WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND PONo = {"PO-TEST"} AND PORelNo = {1}")
                .AsNoTracking().ToArrayAsync();
            Assert.Single(held);
            var result = await ChangeInvoiceAsync(posting).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(result.Succeeded);
            Assert.Contains("busy", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync();
            Assert.Equal(before, await CaptureAsync());
        }
        async Task InjectFailureAsync(bool posting)
        {
            var before = await CaptureAsync();
            const string constraint = "TestRejectPurchaseSaleReplay";
            var rejected = (posting ? 17.333332m : 16.666668m).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([MovementCode] <> N'SALE_OUT' OR [CostAmount] <> {rejected})");
            try
            {
                Assert.False((await ChangeInvoiceAsync(posting)).Succeeded);
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] DROP CONSTRAINT [{constraint}]");
            }
            Assert.Equal(before, await CaptureAsync());
            await using var check = await _factory.CreateDbContextAsync();
            await check.Database.OpenConnectionAsync();
            await using var command = check.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }
        async Task InjectMixedIssueFailureAsync(bool posting)
        {
            var before = await CaptureAsync();
            const string constraint = "TestRejectPurchaseMixedSaleIssueReplay";
            var rejected = (maxMixed ? (posting ? 0.433333m : 0.416667m)
                : splitIssue ? (posting ? 2.166667m : 2.083334m) : (posting ? 4.333333m : 4.166667m))
                .ToString(System.Globalization.CultureInfo.InvariantCulture);
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([MovementCode] <> N'ISSUE_OUT' OR [CostAmount] <> {rejected})");
            try
            {
                Assert.False((await ChangeInvoiceAsync(posting)).Succeeded);
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] DROP CONSTRAINT [{constraint}]");
            }
            Assert.Equal(before, await CaptureAsync());
            await using var check = await _factory.CreateDbContextAsync();
            await check.Database.OpenConnectionAsync();
            await using var command = check.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }

        async Task RollbackSaleAsync()
        {
            if (secondSalesInvoiceNo is not null)
            {
                var secondRollback = await sale.RollbackAsync([secondSalesInvoiceNo]);
                Assert.True(secondRollback.Succeeded, secondRollback.ErrorMessage);
            }
            if (salesInvoiceNo is not null)
            {
                var invoiceRollback = await sale.RollbackAsync([salesInvoiceNo]);
                Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
            }
            if (delivery is not null)
            {
                var token = (await delivery.GetAsync(deliveryNo!)).Document!.RowVersion;
                var deliveryRollback = await delivery.RollbackAsync([new SaDoKeyedRequest
                    { DoNo = deliveryNo!, RowVersion = token }]);
                Assert.True(deliveryRollback.Succeeded, deliveryRollback.ErrorMessage);
            }
        }

        async Task<(decimal Qty, decimal Value, decimal Balance, decimal Received, decimal Invoiced,
            string PurchaseStatus, string? SaleStatus, string? DeliveryStatus, decimal SaleCost, decimal ReverseCost,
            int Histories, int Facts, int Postings, int Runs, int Effects, int Settlements, int Adjustments)> CaptureCanceledAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            var line = await db.PoOrderDetails.SingleAsync();
            var history = await db.IvTrxHistories.SingleAsync(h => h.TrxType == IvTrxTypes.SalesOut
                && h.InvNo == saleHistoryNo && h.EntryRole == "ORIGINAL");
            var reverse = await db.IvTrxHistories.SingleAsync(h => h.ReversesHistoryId == history.Id);
            var reverseFact = await db.StockValuationFacts.SingleAsync(f => f.InventoryHistoryId == reverse.Id);
            var saleFact = await db.StockValuationFacts.SingleAsync(f => f.Id == reverseFact.ReversesValuationFactId);
            return (state.OnHandBaseQty, state.InventoryValue,
                (await db.IvBalLocs.SingleAsync(b => b.Id == balanceId)).StdQty, line.RecvQty, line.InvoicedQty,
                (await db.PoInvoices.SingleAsync(p => p.DocNo == draft.DocNo)).Status,
                await db.SaInvoices.Where(i => i.InvNo == salesInvoiceNo).Select(i => i.Status).SingleOrDefaultAsync(),
                await db.SaDos.Where(d => d.DoNo == deliveryNo).Select(d => d.Status).SingleOrDefaultAsync(),
                saleFact.CostAmount, reverseFact.CostAmount, await db.IvTrxHistories.CountAsync(),
                await db.StockValuationFacts.CountAsync(), await db.StockPostings.CountAsync(),
                await db.StockReplayRuns.CountAsync(), await db.StockReplayEffects.CountAsync(),
                await db.PurchaseReceiptCostSettlements.CountAsync(), await db.PurchaseCostAdjustments.CountAsync());
        }

        async Task AssertCanceledSaleGuardAsync(bool posting)
        {
            var before = await CaptureCanceledAsync();
            var expectedSaleCost = posting ? 16.666668m : 17.333332m;
            Assert.Equal((18m, posting ? 75m : 78m, 18m, 3m, posting ? 0m : 3m,
                    posting ? PoInvoiceStatuses.New : PoInvoiceStatuses.Posted, expectedSaleCost, expectedSaleCost),
                (before.Qty, before.Value, before.Balance, before.Received, before.Invoiced,
                    before.PurchaseStatus, before.SaleCost, before.ReverseCost));
            if (invoiceAtSaleDate)
            {
                await using var orderDb = await _factory.CreateDbContextAsync();
                var saleHistory = await orderDb.IvTrxHistories.SingleAsync(h => h.TrxType == IvTrxTypes.SalesOut
                    && h.InvNo == saleHistoryNo && h.EntryRole == "ORIGINAL");
                var reversed = await orderDb.IvTrxHistories.SingleAsync(h => h.ReversesHistoryId == saleHistory.Id);
                Assert.Equal(scenarioDate, saleHistory.TrxDtTime);
                Assert.True(reversed.TrxDtTime > scenarioDate);
            }
            var refused = await ChangeInvoiceAsync(posting);
            Assert.False(refused.Succeeded);
            Assert.Contains("canceled sale", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, await CaptureCanceledAsync());
            await using var db = await _factory.CreateDbContextAsync();
            if (damagedCanceledSale is null)
            {
                var first = new DateTime(scenarioDate.Year, scenarioDate.Month, 1);
                Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                    first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            }
            if (db.Database.IsSqlServer())
            {
                await db.Database.OpenConnectionAsync();
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
            }
        }

        if (reverseSaleBeforePurchase)
        {
            await RollbackSaleAsync();
            if (verifyInitialCanceledSaleReplay)
            {
                if (canceledSaleReplayRefusal == "sale-line")
                {
                    await using var changed = await _factory.CreateDbContextAsync();
                    await changed.SaInvoiceDetails.Where(d => d.InvNo == salesInvoiceNo)
                        .ExecuteUpdateAsync(u => u.SetProperty(d => d.StdQty, d => d.StdQty + 1m));
                }
                if (canceledSaleReplayRefusal == "closed")
                {
                    await using var closed = await _factory.CreateDbContextAsync();
                    var first = new DateTime(scenarioDate.Year, scenarioDate.Month, 1);
                    closed.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", PeriodFrom = first,
                        PeriodTo = first.AddMonths(1).AddDays(-1), Status = IvPeriodCloseStatuses.Closed
                    });
                    await closed.SaveChangesAsync();
                }
                if (!enabled || canceledSaleReplayRefusal is "sale-line" or "closed" or "later-receipt")
                {
                    var before = await CaptureCanceledAsync();
                    var refused = await ChangeInvoiceAsync(posting: true);
                    Assert.False(refused.Succeeded);
                    if (canceledSaleReplayRefusal == "closed")
                        Assert.Contains("closed", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(before, await CaptureCanceledAsync());
                    return;
                }
                long? qaHoldId = null;
                if (canceledSaleReplayRefusal == "qa-hold")
                {
                    await using var qa = await _factory.CreateDbContextAsync();
                    var balance = await qa.IvBalLocs.SingleAsync(b => b.Id == balanceId);
                    qa.QaPolicies.Add(new QaPolicy
                    {
                        CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                        PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
                    });
                    var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 18m };
                    var qaCase = new QaCase
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-INITIAL-CANCELED-SALE",
                        CaseDate = scenarioDate, Status = QaCaseStatuses.Approved, SourceType = QaSourceTypes.InventoryStock,
                        CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [line]
                    };
                    var hold = new QaPhysicalHold
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line, BalLocId = balanceId,
                        ItemCode = balance.ICode, WarehouseCode = balance.WhCode, LocationCode = balance.LocCode,
                        LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus, ReservedBaseQty = 18m,
                        Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold, CreatedAtUtc = DateTime.UtcNow
                    };
                    qaCase.PhysicalHolds.Add(hold);
                    qa.QaCases.Add(qaCase);
                    await qa.SaveChangesAsync();
                    qaHoldId = hold.Uid;
                }
                var original = await CaptureCanceledAsync();
                async Task AssertInitialCanceledStateAsync(decimal value, decimal cost, bool posted)
                {
                    var current = await CaptureCanceledAsync();
                    Assert.Equal((18m, value, 18m, 3m, posted ? 3m : 0m,
                            posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New, original.Histories),
                        (current.Qty, current.Value, current.Balance, current.Received, current.Invoiced,
                            current.PurchaseStatus, current.Histories));
                    Assert.Equal(original.SaleCost, current.SaleCost);
                    Assert.Equal(original.ReverseCost, current.ReverseCost);
                    await using var db = await _factory.CreateDbContextAsync();
                    if (qaHoldId is long holdId)
                    {
                        var hold = await db.QaPhysicalHolds.SingleAsync(h => h.Uid == holdId);
                        Assert.Equal((QaLogicalHoldStatuses.Active, 18m, balanceId),
                            (hold.Status, hold.ReservedBaseQty, hold.BalLocId));
                    }
                    var history = await db.IvTrxHistories.SingleAsync(h => h.TrxType == IvTrxTypes.SalesOut
                        && h.InvNo == saleHistoryNo && h.EntryRole == "ORIGINAL");
                    var reverse = await db.IvTrxHistories.SingleAsync(h => h.ReversesHistoryId == history.Id);
                    var reverseFact = await db.StockValuationFacts.SingleAsync(f => f.InventoryHistoryId == reverse.Id);
                    var saleFact = await db.StockValuationFacts.SingleAsync(f => f.Id == reverseFact.ReversesValuationFactId);
                    var sources = new[] { saleFact.Id, reverseFact.Id };
                    var corrections = await db.StockValuationFacts.Where(f => f.OriginalValuationFactId.HasValue
                        && sources.Contains(f.OriginalValuationFactId.Value)
                        && f.MovementCode == StockValuationMovementClassifier.ReversedSaleReplayValue).ToArrayAsync();
                    var ids = corrections.Select(f => f.Id).ToArray();
                    var undone = await db.StockValuationFacts.Where(f => f.ReversesValuationFactId.HasValue
                            && ids.Contains(f.ReversesValuationFactId.Value))
                        .Select(f => f.ReversesValuationFactId!.Value).ToArrayAsync();
                    var active = corrections.Where(f => !undone.Contains(f.Id)).ToArray();
                    Assert.Equal(cost, saleFact.CostAmount - active.Where(f => f.OriginalValuationFactId == saleFact.Id).Sum(f => f.SignedValue));
                    Assert.Equal(cost, reverseFact.CostAmount + active.Where(f => f.OriginalValuationFactId == reverseFact.Id).Sum(f => f.SignedValue));
                    var first = new DateTime(scenarioDate.Year, scenarioDate.Month, 1);
                    Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                        first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                }
                await AssertInitialCanceledStateAsync(75m, 16.666668m, posted: false);
                bool isSqlServer;
                await using (var provider = await _factory.CreateDbContextAsync())
                    isSqlServer = provider.Database.IsSqlServer();
                async Task AssertSqlSessionClearedAsync()
                {
                    await using var check = await _factory.CreateDbContextAsync();
                    await check.Database.OpenConnectionAsync();
                    await using var command = check.Database.GetDbConnection().CreateCommand();
                    command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                    Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
                }
                async Task RejectBusyAndFailedWriteAsync(bool posting)
                {
                    var before = await CaptureCanceledAsync();
                    await using (var holding = await _factory.CreateDbContextAsync())
                    await using (var tx = await holding.Database.BeginTransactionAsync())
                    {
                        var held = await holding.SaInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK)
                            WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND InvNo = {salesInvoiceNo}")
                            .AsNoTracking().ToArrayAsync();
                        Assert.Single(held);
                        var refused = await ChangeInvoiceAsync(posting).WaitAsync(TimeSpan.FromSeconds(15));
                        Assert.False(refused.Succeeded);
                        Assert.Contains("busy", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                        await tx.RollbackAsync();
                    }
                    Assert.Equal(before, await CaptureCanceledAsync());
                    await AssertSqlSessionClearedAsync();
                    const string constraint = "TestRejectInitialCanceledSaleInvoiceReplay";
                    var movement = posting ? StockValuationMovementClassifier.ReversedSaleReplayValue
                        : StockValuationMovementClassifier.ReversedSaleReplayValueUndo;
                    await using (var db = await _factory.CreateDbContextAsync())
                        await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([MovementCode] <> N'{movement}')");
                    try
                    {
                        Assert.False((await ChangeInvoiceAsync(posting)).Succeeded);
                    }
                    finally
                    {
                        await using var db = await _factory.CreateDbContextAsync();
                        await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] DROP CONSTRAINT [{constraint}]");
                    }
                    Assert.Equal(before, await CaptureCanceledAsync());
                    await AssertSqlSessionClearedAsync();
                }
                for (var cycle = 0; cycle < 2; cycle++)
                {
                    if (isSqlServer && cycle == 0)
                    {
                        await RejectBusyAndFailedWriteAsync(posting: true);
                        var attempts = await Task.WhenAll(ChangeInvoiceAsync(posting: true), ChangeInvoiceAsync(posting: true))
                            .WaitAsync(TimeSpan.FromSeconds(45));
                        Assert.Single(attempts, a => a.Succeeded);
                        Assert.Single(attempts, a => !a.Succeeded);
                        await AssertSqlSessionClearedAsync();
                    }
                    else
                    {
                        var posted = await ChangeInvoiceAsync(posting: true);
                        Assert.True(posted.Succeeded, $"Cycle {cycle}: {posted.ErrorMessage}");
                    }
                    await AssertInitialCanceledStateAsync(invoicePrice == 11m ? 78m : 72m,
                        invoicePrice == 11m ? 17.333332m : 16m, posted: true);
                    if (canceledSaleReplayRefusal is "audit" or "settlement")
                    {
                        await using (var damaged = await _factory.CreateDbContextAsync())
                        {
                            if (canceledSaleReplayRefusal == "audit")
                            {
                                var effectId = await damaged.StockReplayEffects.Where(e =>
                                    e.EffectKind == StockReplayEffectTypes.SalesReversalValue)
                                    .Select(e => e.Id).FirstAsync();
                                await damaged.StockReplayEffects.Where(e => e.Id == effectId)
                                    .ExecuteUpdateAsync(u => u.SetProperty(e => e.OriginalEntityId, (long?)null));
                            }
                            else
                                await damaged.PurchaseReceiptCostSettlements.Where(s => s.PiDocNo == draft.DocNo)
                                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.AllocatedActualBaseAmount,
                                        s => s.AllocatedActualBaseAmount + 1m));
                        }
                        var before = await CaptureCanceledAsync();
                        Assert.False((await ChangeInvoiceAsync(posting: false)).Succeeded);
                        Assert.Equal(before, await CaptureCanceledAsync());
                        await using var check = await _factory.CreateDbContextAsync();
                        var first = new DateTime(scenarioDate.Year, scenarioDate.Month, 1);
                        Assert.NotNull(await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", first,
                            first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                        return;
                    }
                    if (isSqlServer && cycle == 0)
                    {
                        await RejectBusyAndFailedWriteAsync(posting: false);
                        var attempts = await Task.WhenAll(ChangeInvoiceAsync(posting: false), ChangeInvoiceAsync(posting: false))
                            .WaitAsync(TimeSpan.FromSeconds(45));
                        Assert.Single(attempts, a => a.Succeeded);
                        Assert.Single(attempts, a => !a.Succeeded);
                        await AssertSqlSessionClearedAsync();
                    }
                    else
                    {
                        var rolledBack = await ChangeInvoiceAsync(posting: false);
                        Assert.True(rolledBack.Succeeded, $"Cycle {cycle}: {rolledBack.ErrorMessage}");
                    }
                    await AssertInitialCanceledStateAsync(75m, 16.666668m, posted: false);
                }
                return;
            }
            if (damagedCanceledSale is not null)
            {
                await using var db = await _factory.CreateDbContextAsync();
                var historyId = await db.IvTrxHistories.Where(h => h.TrxType == IvTrxTypes.SalesOut
                    && h.InvNo == saleHistoryNo && h.EntryRole == "ORIGINAL").Select(h => h.Id).SingleAsync();
                Assert.True(db.Database.IsSqlite());
                await db.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints = ON");
                try
                {
                    if (damagedCanceledSale == "reversal-role")
                        await db.IvTrxHistories.Where(h => h.ReversesHistoryId == historyId)
                            .ExecuteUpdateAsync(u => u.SetProperty(h => h.EntryRole, (string?)null));
                    else if (damagedCanceledSale == "sale-epoch")
                        await db.IvTrxHistories.Where(h => h.Id == historyId)
                            .ExecuteUpdateAsync(u => u.SetProperty(h => h.LedgerEpochId, (long?)null));
                    else
                        Assert.Fail("Unknown canceled sale damage.");
                }
                finally
                {
                    await db.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints = OFF");
                }
            }
            if (invoicePrice == 10m)
            {
                var before = await CaptureCanceledAsync();
                Assert.True((await ChangeInvoiceAsync(posting: true)).Succeeded);
                Assert.True((await ChangeInvoiceAsync(posting: false)).Succeeded);
                var after = await CaptureCanceledAsync();
                Assert.Equal((before.Qty, before.Value, before.Balance, before.Received, before.Invoiced,
                        before.PurchaseStatus, before.SaleCost, before.ReverseCost),
                    (after.Qty, after.Value, after.Balance, after.Received, after.Invoiced,
                        after.PurchaseStatus, after.SaleCost, after.ReverseCost));
            }
            else
                await AssertCanceledSaleGuardAsync(posting: true);
            return;
        }

        if (verifyCanceledSaleReplay)
        {
            await RollbackSaleAsync();
            if (canceledSaleReplayRefusal == "sale-line")
            {
                await using var changed = await _factory.CreateDbContextAsync();
                await changed.SaInvoiceDetails.Where(d => d.InvNo == salesInvoiceNo)
                    .ExecuteUpdateAsync(u => u.SetProperty(d => d.StdQty, d => d.StdQty + 1m));
            }
            if (canceledSaleReplayRefusal == "closed")
            {
                await using var closed = await _factory.CreateDbContextAsync();
                var first = new DateTime(scenarioDate.Year, scenarioDate.Month, 1);
                closed.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", PeriodFrom = first,
                    PeriodTo = first.AddMonths(1).AddDays(-1), Status = IvPeriodCloseStatuses.Closed
                });
                await closed.SaveChangesAsync();
            }
            if (!enabled || canceledSaleReplayRefusal is "sale-line" or "closed" or "later-receipt")
            {
                var before = await CaptureCanceledAsync();
                var refused = await ChangeInvoiceAsync(posting: false);
                Assert.False(refused.Succeeded);
                if (canceledSaleReplayRefusal == "closed")
                    Assert.Contains("closed", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(before, await CaptureCanceledAsync());
                return;
            }
            long? qaHoldId = null;
            if (canceledSaleReplayRefusal == "qa-hold")
            {
                await using var qa = await _factory.CreateDbContextAsync();
                var balance = await qa.IvBalLocs.SingleAsync(b => b.Id == balanceId);
                qa.QaPolicies.Add(new QaPolicy
                {
                    CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                    PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
                });
                var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 18m };
                var qaCase = new QaCase
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-CANCELED-SALE",
                    CaseDate = scenarioDate, Status = QaCaseStatuses.Approved, SourceType = QaSourceTypes.InventoryStock,
                    CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [line]
                };
                var hold = new QaPhysicalHold
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line, BalLocId = balanceId,
                    ItemCode = balance.ICode, WarehouseCode = balance.WhCode, LocationCode = balance.LocCode,
                    LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus, ReservedBaseQty = 18m,
                    Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold, CreatedAtUtc = DateTime.UtcNow
                };
                qaCase.PhysicalHolds.Add(hold);
                qa.QaCases.Add(qaCase);
                await qa.SaveChangesAsync();
                qaHoldId = hold.Uid;
            }
            var original = await CaptureCanceledAsync();
            var postedValue = invoicePrice == 11m ? 78m : 72m;
            var postedCost = invoicePrice == 11m ? 17.333332m : 16m;
            async Task AssertSqlSessionClearedAsync()
            {
                await using var check = await _factory.CreateDbContextAsync();
                await check.Database.OpenConnectionAsync();
                await using var command = check.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
            }
            async Task AssertCanceledSaleBusyAsync(bool posting)
            {
                var before = await CaptureCanceledAsync();
                await using var holding = await _factory.CreateDbContextAsync();
                await using var tx = await holding.Database.BeginTransactionAsync();
                var held = await holding.SaInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK)
                    WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND InvNo = {salesInvoiceNo}")
                    .AsNoTracking().ToArrayAsync();
                Assert.Single(held);
                var refused = await ChangeInvoiceAsync(posting).WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(refused.Succeeded);
                Assert.Contains("busy", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await tx.RollbackAsync();
                Assert.Equal(before, await CaptureCanceledAsync());
                await AssertSqlSessionClearedAsync();
            }
            async Task InjectCanceledSaleFailureAsync(bool posting)
            {
                var before = await CaptureCanceledAsync();
                const string constraint = "TestRejectCanceledSaleInvoiceReplay";
                var movement = posting ? StockValuationMovementClassifier.ReversedSaleReplayValueUndo
                    : StockValuationMovementClassifier.ReversedSaleReplayValue;
                await using (var db = await _factory.CreateDbContextAsync())
                    await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([MovementCode] <> N'{movement}')");
                try
                {
                    Assert.False((await ChangeInvoiceAsync(posting)).Succeeded);
                }
                finally
                {
                    await using var db = await _factory.CreateDbContextAsync();
                    await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] DROP CONSTRAINT [{constraint}]");
                }
                Assert.Equal(before, await CaptureCanceledAsync());
                await AssertSqlSessionClearedAsync();
            }
            async Task AssertCorrectedCanceledSaleAsync(decimal value, decimal cost, decimal invoiced)
            {
                var snapshot = await CaptureCanceledAsync();
                Assert.Equal((18m, value, 18m, 3m, invoiced),
                    (snapshot.Qty, snapshot.Value, snapshot.Balance, snapshot.Received, snapshot.Invoiced));
                Assert.Equal(original.Histories, snapshot.Histories);
                Assert.Equal(invoiced == 0m ? PoInvoiceStatuses.New : PoInvoiceStatuses.Posted, snapshot.PurchaseStatus);
                Assert.Equal(SaInvoiceStatuses.New, snapshot.SaleStatus);
                await using var db = await _factory.CreateDbContextAsync();
                if (qaHoldId is long holdId)
                {
                    var hold = await db.QaPhysicalHolds.SingleAsync(h => h.Uid == holdId);
                    Assert.Equal((QaLogicalHoldStatuses.Active, 18m, balanceId),
                        (hold.Status, hold.ReservedBaseQty, hold.BalLocId));
                }
                var history = await db.IvTrxHistories.SingleAsync(h => h.TrxType == IvTrxTypes.SalesOut
                    && h.InvNo == saleHistoryNo && h.EntryRole == "ORIGINAL");
                var reverse = await db.IvTrxHistories.SingleAsync(h => h.ReversesHistoryId == history.Id);
                var reverseFact = await db.StockValuationFacts.SingleAsync(f => f.InventoryHistoryId == reverse.Id);
                var saleFact = await db.StockValuationFacts.SingleAsync(f => f.Id == reverseFact.ReversesValuationFactId);
                Assert.Equal(postedCost, saleFact.CostAmount);
                Assert.Equal(postedCost, reverseFact.CostAmount);
                var sourceIds = new[] { saleFact.Id, reverseFact.Id };
                var corrections = await db.StockValuationFacts.Where(f => f.OriginalValuationFactId.HasValue
                    && sourceIds.Contains(f.OriginalValuationFactId.Value)
                    && f.MovementCode == StockValuationMovementClassifier.ReversedSaleReplayValue).ToArrayAsync();
                var correctionIds = corrections.Select(f => f.Id).ToArray();
                var reversedIds = await db.StockValuationFacts.Where(f => f.ReversesValuationFactId.HasValue
                    && correctionIds.Contains(f.ReversesValuationFactId.Value))
                    .Select(f => f.ReversesValuationFactId!.Value).ToArrayAsync();
                var active = corrections.Where(f => !reversedIds.Contains(f.Id)).ToArray();
                Assert.Equal(cost, saleFact.CostAmount - active.Where(f => f.OriginalValuationFactId == saleFact.Id).Sum(f => f.SignedValue));
                Assert.Equal(cost, reverseFact.CostAmount + active.Where(f => f.OriginalValuationFactId == reverseFact.Id).Sum(f => f.SignedValue));
                var first = new DateTime(scenarioDate.Year, scenarioDate.Month, 1);
                Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                    first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            }
            await AssertCorrectedCanceledSaleAsync(postedValue, postedCost, 3m);
            bool isSqlServer;
            await using (var provider = await _factory.CreateDbContextAsync())
                isSqlServer = provider.Database.IsSqlServer();
            if (isSqlServer)
            {
                await AssertCanceledSaleBusyAsync(posting: false);
                await InjectCanceledSaleFailureAsync(posting: false);
            }
            for (var cycle = 0; cycle < 2; cycle++)
            {
                if (isSqlServer && cycle == 0)
                {
                    var attempts = await Task.WhenAll(ChangeInvoiceAsync(posting: false), ChangeInvoiceAsync(posting: false))
                        .WaitAsync(TimeSpan.FromSeconds(45));
                    Assert.Single(attempts, a => a.Succeeded);
                    Assert.Single(attempts, a => !a.Succeeded);
                    await AssertSqlSessionClearedAsync();
                }
                else
                {
                    var removed = await ChangeInvoiceAsync(posting: false);
                    Assert.True(removed.Succeeded, $"Cycle {cycle}: {removed.ErrorMessage}");
                }
                await AssertCorrectedCanceledSaleAsync(75m, 16.666668m, 0m);
                if (canceledSaleReplayRefusal == "audit")
                {
                    await using (var damaged = await _factory.CreateDbContextAsync())
                    {
                        var effectId = await damaged.StockReplayEffects.Where(e =>
                                e.EffectKind == StockReplayEffectTypes.SalesReversalValue)
                            .Select(e => e.Id).FirstAsync();
                        await damaged.StockReplayEffects.Where(e => e.Id == effectId)
                            .ExecuteUpdateAsync(u => u.SetProperty(e => e.OriginalEntityId, (long?)null));
                    }
                    var before = await CaptureCanceledAsync();
                    var refused = await ChangeInvoiceAsync(posting: true);
                    Assert.False(refused.Succeeded);
                    Assert.Equal(before, await CaptureCanceledAsync());
                    await using var check = await _factory.CreateDbContextAsync();
                    var first = new DateTime(scenarioDate.Year, scenarioDate.Month, 1);
                    Assert.NotNull(await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", first,
                        first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                    return;
                }
                if (isSqlServer && cycle == 0)
                {
                    await AssertCanceledSaleBusyAsync(posting: true);
                    await InjectCanceledSaleFailureAsync(posting: true);
                    var attempts = await Task.WhenAll(ChangeInvoiceAsync(posting: true), ChangeInvoiceAsync(posting: true))
                        .WaitAsync(TimeSpan.FromSeconds(45));
                    Assert.Single(attempts, a => a.Succeeded);
                    Assert.Single(attempts, a => !a.Succeeded);
                    await AssertSqlSessionClearedAsync();
                }
                else
                {
                    var restored = await ChangeInvoiceAsync(posting: true);
                    Assert.True(restored.Succeeded, $"Cycle {cycle}: {restored.ErrorMessage}");
                }
                await AssertCorrectedCanceledSaleAsync(postedValue, postedCost, 3m);
            }
            return;
        }

        if (returnDraft || receiptBeforeSale)
        {
            var before = await CaptureAsync();
            Assert.False((await ChangeInvoiceAsync(posting: true)).Succeeded);
            Assert.Equal(before, await CaptureAsync());
            return;
        }
        if (hasLaterReceipt)
        {
            int receiptHistoryId;
            long receiptFactId;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == laterReceiptBatch
                    && h.TrxType == (laterGoodsReceipt ? IvTrxTypes.GoodsReceive : IvTrxTypes.MiscellaneousReceipt)
                    && h.EntryRole == "ORIGINAL");
                receiptHistoryId = history.Id;
                receiptFactId = Assert.Single((await StockReplayValuationGenerationResolver.ResolveAsync(
                    db, "DEMO", "HQ", [history]))[history.Id]).Id;
            }
            async Task AssertReceiptStateAsync(decimal value, decimal saleCost, decimal? issueCost, decimal invoiced)
            {
                var state = await CaptureAsync();
                var qty = laterIssue ? 14m : 15m;
                Assert.Equal((qty, value, qty, invoiced, saleCost, issueCost),
                    (state.Qty, state.Value, state.Balance, state.Invoiced, state.SaleCost, state.IssueCost));
                Assert.Equal(laterGoodsReceipt ? 4m : 3m, state.Received);
                if (salesInvoiceNo is not null)
                {
                    var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
                    var row = Assert.Single((await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery
                        { InvoiceNo = salesInvoiceNo })).Rows);
                    Assert.True(row.CogsResolved);
                    Assert.Equal(saleCost, row.Cogs);
                }
                await using var db = await _factory.CreateDbContextAsync();
                var history = await db.IvTrxHistories.SingleAsync(h => h.Id == receiptHistoryId);
                var fact = Assert.Single((await StockReplayValuationGenerationResolver.ResolveAsync(
                    db, "DEMO", "HQ", [history]))[history.Id]);
                Assert.Equal((receiptFactId, 1m, 10m), (fact.Id, fact.BaseQty, fact.CostAmount));
                var first = new DateTime(scenarioDate.Year, scenarioDate.Month, 1);
                Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                    first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            }
            if (damageLaterReceipt)
            {
                await using (var db = await _factory.CreateDbContextAsync())
                    await db.IvTrxHistories.Where(h => h.Id == receiptHistoryId)
                        .ExecuteUpdateAsync(u => u.SetProperty(h => h.BaseUnitPrices, 11m));
                var before = await CaptureAsync();
                Assert.False((await ChangeInvoiceAsync(posting: true)).Succeeded);
                Assert.Equal(before, await CaptureAsync());
                return;
            }
            if (!enabled)
            {
                var before = await CaptureAsync();
                Assert.False((await ChangeInvoiceAsync(posting: true)).Succeeded);
                Assert.Equal(before, await CaptureAsync());
                return;
            }
            var originalValue = laterIssue ? 64.166665m : 68.333332m;
            const decimal originalSaleCost = 16.666668m;
            var correctedValue = laterIssue ? 66.333335m : invoicePrice == 11m ? 70.666668m : 66m;
            var correctedSaleCost = invoicePrice == 11m ? 17.333332m : 16m;
            if (!purchaseBeforeSale)
            {
                await AssertReceiptStateAsync(originalValue, originalSaleCost, laterIssue ? 4.166667m : null, 0m);
                await using (var db = await _factory.CreateDbContextAsync())
                    if (db.Database.IsSqlServer())
                    {
                        await AssertSaleBusyAsync(posting: true);
                        if (laterGoodsReceipt)
                            await AssertPurchaseBusyAsync(posting: true);
                        if (deliveryNo is not null && salesInvoiceNo is not null)
                            await AssertSaleBusyAsync(posting: true, holdInvoice: true);
                        await InjectFailureAsync(posting: true);
                        if (laterIssue)
                            await InjectMixedIssueFailureAsync(posting: true);
                    }
                var posted = await ChangeInvoiceAsync(posting: true);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
            }
            await AssertReceiptStateAsync(correctedValue, correctedSaleCost, laterIssue ? 4.333333m : null, 3m);
            await using (var db = await _factory.CreateDbContextAsync())
                if (db.Database.IsSqlServer())
                {
                    await AssertSaleBusyAsync(posting: false);
                    if (laterGoodsReceipt)
                        await AssertPurchaseBusyAsync(posting: false);
                    await InjectFailureAsync(posting: false);
                    if (laterIssue)
                        await InjectMixedIssueFailureAsync(posting: false);
                }
            var removed = await ChangeInvoiceAsync(posting: false);
            Assert.True(removed.Succeeded, removed.ErrorMessage);
            await AssertReceiptStateAsync(originalValue, originalSaleCost, laterIssue ? 4.166667m : null, 0m);
            var restored = await ChangeInvoiceAsync(posting: true);
            Assert.True(restored.Succeeded, restored.ErrorMessage);
            if (laterGoodsReceipt)
            {
                var goodsRollback = await goods.RollbackAsync([laterReceiptBatch!.Value]);
                Assert.True(goodsRollback.Succeeded, goodsRollback.ErrorMessage);
            }
            else
            {
                var receiptRollback = await laterReceiptService!.RollbackAsync([laterReceiptBatch!.Value]);
                Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
            }
            var receiptInvoiceRollback = await ChangeInvoiceAsync(posting: false);
            Assert.True(receiptInvoiceRollback.Succeeded, receiptInvoiceRollback.ErrorMessage);
            if (laterIssue)
            {
                var issueRollback = await issueService!.RollbackAsync([issueBatchNo!.Value]);
                Assert.True(issueRollback.Succeeded, issueRollback.ErrorMessage);
            }
            await RollbackSaleAsync();
            await using var receiptFinal = await _factory.CreateDbContextAsync();
            var finalState = await receiptFinal.StockCostStates.SingleAsync();
            var finalPo = await receiptFinal.PoOrderDetails.SingleAsync();
            Assert.Equal((18m, 75m, 0m, 3m), (finalState.OnHandBaseQty, finalState.InventoryValue,
                finalPo.InvoicedQty, finalPo.RecvQty));
            return;
        }
        if (laterIssue)
        {
            if (damageMixedIssue)
            {
                await using (var db = await _factory.CreateDbContextAsync())
                {
                    var historyId = await db.IvTrxHistories.Where(h => h.BatchNo == issueBatchNo
                        && h.EntryRole == "ORIGINAL").Select(h => h.Id).SingleAsync();
                    await db.StockValuationFacts.Where(f => f.InventoryHistoryId == historyId)
                        .ExecuteUpdateAsync(u => u.SetProperty(f => f.BaseCostAmount, f => f.BaseCostAmount + 1m));
                }
                var before = await CaptureAsync();
                Assert.False((await ChangeInvoiceAsync(posting: true)).Succeeded);
                Assert.Equal(before, await CaptureAsync());
                return;
            }
            if (!enabled)
            {
                var before = await CaptureAsync();
                Assert.False((await ChangeInvoiceAsync(posting: true)).Succeeded);
                Assert.Equal(before, await CaptureAsync());
                return;
            }
            if (!purchaseBeforeSale)
            {
                await AssertMixedStateAsync(maxMixed ? 17.083324m : splitIssue ? 54.166664m : 54.166665m,
                    16.666668m, maxMixed ? 41.250008m : splitIssue ? 4.166668m : 4.166667m, 0m);
                await using (var db = await _factory.CreateDbContextAsync())
                    if (db.Database.IsSqlServer())
                    {
                        await AssertSaleBusyAsync(posting: true);
                        if (deliveryNo is not null && salesInvoiceNo is not null)
                            await AssertSaleBusyAsync(posting: true, holdInvoice: true);
                        await InjectMixedIssueFailureAsync(posting: true);
                    }
                var posted = await ChangeInvoiceAsync(posting: true);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
            }
            await AssertMixedStateAsync(invoicePrice == 11m ? (maxMixed ? 17.766671m : splitIssue ? 56.333334m : 56.333335m) : 52m,
                invoicePrice == 11m ? 17.333332m : 16m,
                invoicePrice == 11m ? (maxMixed ? 42.899997m : splitIssue ? 4.333334m : 4.333333m) : 4m, 3m);
            if (maxMixed)
            {
                await using var db = await _factory.CreateDbContextAsync();
                var run = await db.StockReplayRuns.SingleAsync(r => r.RootDocumentId == draft.DocNo);
                Assert.Equal(100, run.AffectedHistoryCount);
                Assert.Equal(200, await db.StockReplayEffects.CountAsync(e => e.ReplayRunId == run.Id));
            }
            await using (var db = await _factory.CreateDbContextAsync())
                if (db.Database.IsSqlServer())
                {
                    await AssertSaleBusyAsync(posting: false);
                    if (deliveryNo is not null && salesInvoiceNo is not null)
                        await AssertSaleBusyAsync(posting: false, holdInvoice: true);
                    await InjectMixedIssueFailureAsync(posting: false);
                }
            var removed = await ChangeInvoiceAsync(posting: false);
            Assert.True(removed.Succeeded, removed.ErrorMessage);
            await AssertMixedStateAsync(maxMixed ? 17.083324m : splitIssue ? 54.166664m : 54.166665m,
                16.666668m, maxMixed ? 41.250008m : splitIssue ? 4.166668m : 4.166667m, 0m);
            if (maxMixed)
            {
                var extra = await issueService!.SaveNewAsync(new IvMiscIssueSaveRequest
                {
                    TrxDate = scenarioDate,
                    Lines = [new IvMiscIssueLineRequest
                    {
                        FromBalLocId = balanceId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                        FrLotNo = string.Empty, Quantity = 0.1m, Uom = "EA", IClassCode = "RAW",
                        IStatus = "ACTIVE", UnitPrice = 3m
                    }]
                });
                Assert.True(extra.Succeeded, extra.ErrorMessage);
                var extraPosted = await issueService.PostAsync([extra.BatchNo]);
                Assert.True(extraPosted.Succeeded, extraPosted.ErrorMessage);
                var before = await CaptureAsync();
                var oversized = await ChangeInvoiceAsync(posting: true);
                Assert.False(oversized.Succeeded);
                Assert.Equal(before, await CaptureAsync());
                var extraRollback = await issueService.RollbackAsync([extra.BatchNo]);
                Assert.True(extraRollback.Succeeded, extraRollback.ErrorMessage);
            }
            var restored = await ChangeInvoiceAsync(posting: true);
            Assert.True(restored.Succeeded, restored.ErrorMessage);
            var mixedInvoiceRollback = await ChangeInvoiceAsync(posting: false);
            Assert.True(mixedInvoiceRollback.Succeeded, mixedInvoiceRollback.ErrorMessage);
            if (issueBeforeSale)
                await RollbackSaleAsync();
            var issueRollback = await issueService!.RollbackAsync([issueBatchNo!.Value]);
            Assert.True(issueRollback.Succeeded, issueRollback.ErrorMessage);
            if (!issueBeforeSale)
                await RollbackSaleAsync();
            await using var finalMixed = await _factory.CreateDbContextAsync();
            var finalState = await finalMixed.StockCostStates.SingleAsync();
            Assert.Equal((18m, 75m, 0m), (finalState.OnHandBaseQty, finalState.InventoryValue,
                (await finalMixed.PoOrderDetails.SingleAsync()).InvoicedQty));
            return;
        }
        if (purchaseBeforeSale)
        {
            await AssertStateAsync(60.666668m, 17.333332m, 3m);
            await using (var db = await _factory.CreateDbContextAsync())
                if (db.Database.IsSqlServer())
                {
                    await AssertSaleBusyAsync(posting: false);
                    await InjectFailureAsync(posting: false);
                }
            var removed = await ChangeInvoiceAsync(posting: false);
            Assert.True(removed.Succeeded, removed.ErrorMessage);
            await AssertStateAsync(58.333332m, 16.666668m, 0m);
            var restored = await ChangeInvoiceAsync(posting: true);
            Assert.True(restored.Succeeded, restored.ErrorMessage);
            if (verifyCanceledSaleCost)
            {
                await RollbackSaleAsync();
                await AssertCanceledSaleGuardAsync(posting: false);
                return;
            }
            var removedInvoice = await ChangeInvoiceAsync(posting: false);
            Assert.True(removedInvoice.Succeeded, removedInvoice.ErrorMessage);
            await RollbackSaleAsync();
            await using var check = await _factory.CreateDbContextAsync();
            Assert.Equal((18m, 75m, 0m), ((await check.StockCostStates.SingleAsync()).OnHandBaseQty,
                (await check.StockCostStates.SingleAsync()).InventoryValue,
                (await check.PoOrderDetails.SingleAsync()).InvoicedQty));
            return;
        }
        await AssertStateAsync(58.333332m, 16.666668m, 0m);
        if (damageSale)
        {
            await using (var db = await _factory.CreateDbContextAsync())
                if (deliveryNo is null)
                    await db.SaInvoiceDetails.Where(d => d.InvNo == salesInvoiceNo)
                        .ExecuteUpdateAsync(u => u.SetProperty(d => d.StdQty, d => d.StdQty + 1m));
                else
                    await db.SaDoDetails.Where(d => d.DoNo == deliveryNo)
                        .ExecuteUpdateAsync(u => u.SetProperty(d => d.StdQty, d => d.StdQty + 1m));
            var before = await CaptureAsync();
            Assert.False((await ChangeInvoiceAsync(posting: true)).Succeeded);
            Assert.Equal(before, await CaptureAsync());
            return;
        }
        if (damageApplication)
        {
            await using (var db = await _factory.CreateDbContextAsync())
                await db.SaDocApplications.Where(a => a.SourceDocId == deliveryNo)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.AppliedQty, a => a.AppliedQty + 1m));
            var before = await CaptureAsync();
            Assert.False((await ChangeInvoiceAsync(posting: true)).Succeeded);
            Assert.Equal(before, await CaptureAsync());
            return;
        }
        if (changeBillingAfterPlan)
        {
            var before = await CaptureAsync();
            decimal? beforeAmount;
            await using (var beforeDb = await _factory.CreateDbContextAsync())
                beforeAmount = (await beforeDb.SaDocApplications.SingleAsync()).AppliedAmount;
            Assert.False((await ChangeInvoiceAsync(posting: true)).Succeeded);
            Assert.Equal(before, await CaptureAsync());
            await using var afterDb = await _factory.CreateDbContextAsync();
            var application = await afterDb.SaDocApplications.SingleAsync();
            Assert.Equal(4m, application.AppliedQty);
            Assert.Equal(beforeAmount, application.AppliedAmount);
            return;
        }
        if (!enabled)
        {
            var before = await CaptureAsync();
            Assert.False((await ChangeInvoiceAsync(posting: true)).Succeeded);
            Assert.Equal(before, await CaptureAsync());
            return;
        }
        await using (var db = await _factory.CreateDbContextAsync())
            if (db.Database.IsSqlServer())
            {
                await AssertSaleBusyAsync(posting: true);
                if (deliveryNo is not null && salesInvoiceNo is not null)
                    await AssertSaleBusyAsync(posting: true, holdInvoice: true);
                await InjectFailureAsync(posting: true);
            }
        var post = await ChangeInvoiceAsync(posting: true);
        Assert.True(post.Succeeded, post.ErrorMessage);
        await AssertStateAsync(invoicePrice == 11m ? 60.666668m : 56m,
            invoicePrice == 11m ? 17.333332m : 16m, 3m);
        if (damageReplayAudit)
        {
            var before = await CaptureAsync();
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var effectId = await db.StockReplayEffects.Where(e => e.EffectKind == "PO_INVOICE_ISSUE_REPRICE")
                    .OrderBy(e => e.Id).Select(e => e.Id).FirstAsync();
                await db.StockReplayEffects.Where(e => e.Id == effectId)
                    .ExecuteUpdateAsync(u => u.SetProperty(e => e.OriginalEntityId, (long?)null));
                var first = new DateTime(scenarioDate.Year, scenarioDate.Month, 1);
                Assert.NotNull(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                    first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            }
            Assert.False((await ChangeInvoiceAsync(posting: false)).Succeeded);
            await using var check = await _factory.CreateDbContextAsync();
            var state = await check.StockCostStates.SingleAsync();
            Assert.Equal((before.Qty, before.Value, before.Balance, before.Invoiced, before.Status,
                    before.Facts, before.Postings, before.Runs, before.Effects, before.Settlements, before.Adjustments),
                (state.OnHandBaseQty, state.InventoryValue, (await check.IvBalLocs.SingleAsync(b => b.Id == balanceId)).StdQty,
                    (await check.PoOrderDetails.SingleAsync()).InvoicedQty,
                    (await check.PoInvoices.SingleAsync(p => p.DocNo == draft.DocNo)).Status,
                    await check.StockValuationFacts.CountAsync(), await check.StockPostings.CountAsync(),
                    await check.StockReplayRuns.CountAsync(), await check.StockReplayEffects.CountAsync(),
                    await check.PurchaseReceiptCostSettlements.CountAsync(), await check.PurchaseCostAdjustments.CountAsync()));
            return;
        }
        if (returnAfterPurchase)
        {
            var note = new SaCdnService(_factory, tenant, Access().Object,
                new FakeCdnDocumentNumberingService(), new RunningNumberService(),
                new FixedCurrentDateService(scenarioDate), new SaCdnRepository(),
                new SaInvoiceRepository(), new IvStockPostingRepository(),
                new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
                InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
                NullLogger<SaCdnService>.Instance);
            var saved = await note.SaveNewAsync(new SaCdnSaveRequest
            {
                Type = "CN", DocDate = scenarioDate, CustCode = "CUST01", Currency = "MYR",
                InvNo = salesInvoiceNo, SalesmanCode = "SM1", ReturnStock = true,
                Lines = [new SaCdnLineRequest
                {
                    ICode = "A100", Qty = 1m, UnitPrice = 10m, SourceInvLine = 1,
                    FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            var posted = await note.PostAsync([new SaCdnKeyedRequest
                { DocNo = saved.DocNo!, RowVersion = saved.Document!.RowVersion }]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var state = await db.StockCostStates.SingleAsync();
                var allocation = await db.SalesReturnCostAllocations.SingleAsync();
                Assert.Equal((15m, 65.000001m, 4.333333m),
                    (state.OnHandBaseQty, state.InventoryValue, allocation.ReturnedCostAmount));
            }
            var before = await CaptureAsync();
            Assert.False((await ChangeInvoiceAsync(posting: false)).Succeeded);
            Assert.Equal(before, await CaptureAsync());
            var current = (await note.GetAsync(saved.DocNo!)).Document!;
            var returned = await note.RollbackAsync([new SaCdnKeyedRequest
                { DocNo = saved.DocNo!, RowVersion = current.RowVersion }]);
            Assert.True(returned.Succeeded, returned.ErrorMessage);
            await AssertStateAsync(60.666668m, 17.333332m, 3m);
            return;
        }
        await using (var db = await _factory.CreateDbContextAsync())
            if (db.Database.IsSqlServer())
            {
                await AssertSaleBusyAsync(posting: false);
                if (deliveryNo is not null && salesInvoiceNo is not null)
                    await AssertSaleBusyAsync(posting: false, holdInvoice: true);
                await InjectFailureAsync(posting: false);
            }
        var rollback = await ChangeInvoiceAsync(posting: false);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await AssertStateAsync(58.333332m, 16.666668m, 0m);
        var repost = await ChangeInvoiceAsync(posting: true);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        var invoiceRollback = await ChangeInvoiceAsync(posting: false);
        Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        await RollbackSaleAsync();
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal((18m, 75m, 0m), ((await final.StockCostStates.SingleAsync()).OnHandBaseQty,
            (await final.StockCostStates.SingleAsync()).InventoryValue,
            (await final.PoOrderDetails.SingleAsync()).InvoicedQty));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(false, 4)]
    [InlineData(false, 5)]
    [InlineData(false, 6)]
    [InlineData(true, 6)]
    [InlineData(false, 7)]
    [InlineData(false, 8)]
    [InlineData(false, 9)]
    [InlineData(true, 9)]
    [InlineData(false, 10)]
    public async Task Backdated_standard_receipt_preserves_posted_customer_return_and_rolls_back(
        bool goodsReceipt, int damage)
    {
        var balId = await SeedBalLocAsync(15m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 6.5m);
            await InventoryLedgerTestFixture.SeedCostStateAsync(
                db, "A100", 15m, 6.5m, StockCostMethods.Standard);
            if (goodsReceipt)
            {
                db.PoOrders.Add(new PoOrder
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST",
                    PoRelNo = 1, PoDate = FixedToday.AddDays(-2), Status = "NEW",
                    VendCode = "SUP01", CurCode = "MYR", RowVersion = [1],
                    Details = [new PoOrderDetail
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST",
                        PoRelNo = 1, Line = 1, ICode = "A100", PoQty = 10m,
                        PoPurQty = 10m, PoUnitPrice = 10m, NetAmount = 100m,
                        PurchaseUom = "EA", StdUom = "EA", PackSz = 1m,
                        CurCode = "MYR", ToWarehouse = "MAIN"
                    }]
                });
                await db.SaveChangesAsync();
            }
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true));
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        var postedInvoice = await invoice.PostAsync([savedInvoice.InvNo!]);
        Assert.True(postedInvoice.Succeeded, postedInvoice.ErrorMessage);

        var note = new SaCdnService(_factory, tenant, Access().Object,
            new FakeCdnDocumentNumberingService(), new RunningNumberService(),
            new FixedCurrentDateService(FixedToday), new SaCdnRepository(),
            new SaInvoiceRepository(), new IvStockPostingRepository(),
            new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            InventoryLedgerTestFixture.CreateInventoryPosting(_factory,
                enableBackdatedReplay: true), NullLogger<SaCdnService>.Instance);
        var savedNote = await note.SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN", DocDate = FixedToday, CustCode = "CUST01", Currency = "MYR",
            InvNo = savedInvoice.InvNo, SalesmanCode = "SM1", ReturnStock = true,
            Lines = [new SaCdnLineRequest
            {
                ICode = "A100", Qty = 1m, UnitPrice = 10m, SourceInvLine = 1,
                FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(savedNote.Succeeded, savedNote.ErrorMessage);
        var postedNote = await note.PostAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = savedNote.Document!.RowVersion
        }]);
        Assert.True(postedNote.Succeeded, postedNote.ErrorMessage);

        IvMiscReceiptService? misc = null;
        IvGoodsReceiptService? goods = null;
        int receiptBatchNo;
        if (goodsReceipt)
        {
            goods = new IvGoodsReceiptService(_factory, tenant, Access().Object,
                new RunningNumberService(), new FixedCurrentDateService(FixedToday),
                new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
                new IvStockTransactionRepository(), new IvStockPostingRepository(),
                InventoryLedgerTestFixture.CreateInventoryPosting(_factory,
                    enableBackdatedReplay: true), NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
            var saved = await goods.SaveNewAsync(new IvGoodsReceiptSaveRequest
            {
                TrxType = IvTrxTypes.GoodsReceive, TrxDate = FixedToday.AddDays(-1),
                Lines = [new IvGoodsReceiptLineRequest
                {
                    PoNo = "PO-TEST", PoRelNo = 1, PoLineNo = 1,
                    ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 5m
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            receiptBatchNo = saved.BatchNo;
        }
        else
        {
            misc = InventoryLedgerTestFixture.CreateMiscReceipt(
                _factory, FixedToday, enableBackdatedReplay: true);
            var saved = await misc.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = FixedToday.AddDays(-1), RefNo = "AUTO",
                Lines = [new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = 5m, UnitPrice = 10m, PriceConfirmed = true,
                    Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            receiptBatchNo = saved.BatchNo;
        }
        async Task<(bool Succeeded, string? ErrorMessage)> PostReceiptAsync()
        {
            if (goods is not null)
            {
                var result = await goods.PostAsync([receiptBatchNo]);
                return (result.Succeeded, result.ErrorMessage);
            }
            var posted = await misc!.PostAsync([receiptBatchNo]);
            return (posted.Succeeded, posted.ErrorMessage);
        }
        async Task<(bool Succeeded, string? ErrorMessage)> RollbackReceiptAsync()
        {
            if (goods is not null)
            {
                var result = await goods.RollbackAsync([receiptBatchNo]);
                return (result.Succeeded, result.ErrorMessage);
            }
            var rolledBack = await misc!.RollbackAsync([receiptBatchNo]);
            return (rolledBack.Succeeded, rolledBack.ErrorMessage);
        }
        async Task DamageEvidenceAsync(int kind)
        {
            await using var db = await _factory.CreateDbContextAsync();
            if (kind == 1)
                await db.SalesReturnCostAllocations.ExecuteUpdateAsync(
                    update => update.SetProperty(a => a.ReturnedCostAmount, 7.5m));
            else if (kind is 2 or 5)
                await db.SalesReturnStandardCostVariances.ExecuteUpdateAsync(
                    update => update.SetProperty(v => v.VarianceAmount, 1m));
            else if (kind == 3)
            {
                (await db.SaCdnDetails.SingleAsync()).StdQty = 2m;
                await db.SaveChangesAsync();
            }
            else if (kind == 4)
            {
                db.SaCdns.Add(new SaCdn
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", DocNo = "CN-OTHER",
                    DocDate = FixedToday, Status = CdnStatuses.New, Type = CdnTypes.CreditNote,
                    CustCode = "CUST01", InvNo = savedInvoice.InvNo
                });
                await db.SaveChangesAsync();
            }
        }
        if (damage is > 0 and < 5)
            await DamageEvidenceAsync(damage);
        if (damage is 9 or 10)
        {
            var posted = await note.GetAsync(savedNote.DocNo!);
            var rolledBack = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = posted.Document!.RowVersion
            }]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
            if (damage == 10)
            {
                await using var corrupt = await _factory.CreateDbContextAsync();
                await corrupt.SalesReturnStandardCostVariances
                    .Where(v => v.ReversesVarianceId != null)
                    .ExecuteUpdateAsync(update => update.SetProperty(
                        v => v.CurrentStandardReceiptValue, -7.5m));
            }
        }
        var postedReceipt = await PostReceiptAsync();
        if (damage == 10)
        {
            Assert.False(postedReceipt.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(11m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(71.5m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
            return;
        }
        if (damage is > 0 and < 5)
        {
            Assert.False(postedReceipt.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(12m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(78m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
            if (goodsReceipt)
                Assert.Equal(0m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
            return;
        }
        Assert.True(postedReceipt.Succeeded, postedReceipt.ErrorMessage);
        if (damage == 9)
        {
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(16m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(104m, (await db.StockCostStates.SingleAsync()).InventoryValue);
            }
            var rolledBackReceipt = await RollbackReceiptAsync();
            Assert.True(rolledBackReceipt.Succeeded, rolledBackReceipt.ErrorMessage);
            var draft = await note.GetAsync(savedNote.DocNo!);
            var deletedDraft = await note.DeleteAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = draft.Document!.RowVersion
            }]);
            Assert.True(deletedDraft.Succeeded, deletedDraft.ErrorMessage);
            var rolledBackInvoice = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(rolledBackInvoice.Succeeded, rolledBackInvoice.ErrorMessage);
            await using var afterDraft = await _factory.CreateDbContextAsync();
            Assert.Equal(15m, (await afterDraft.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(97.5m, (await afterDraft.StockCostStates.SingleAsync()).InventoryValue);
            if (goodsReceipt)
                Assert.Equal(0m, (await afterDraft.PoOrderDetails.SingleAsync()).RecvQty);
            return;
        }
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
        var row = Assert.Single((await inquiry.SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
        Assert.True(row.CogsResolved);
        Assert.Equal(19.5m, row.Cogs);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(17m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(110.5m, (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(6.5m, (await db.SalesReturnCostAllocations.SingleAsync()).ReturnedCostAmount);
            Assert.Equal(0m, (await db.SalesReturnStandardCostVariances.SingleAsync()).VarianceAmount);
        }
        if (damage == 5)
        {
            await DamageEvidenceAsync(damage);
            var blocked = await RollbackReceiptAsync();
            Assert.False(blocked.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(17m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(110.5m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
            return;
        }
        if (damage is 6 or 7 or 8)
        {
            var beforeRollback = await note.GetAsync(savedNote.DocNo!);
            var rolledBackNote = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = beforeRollback.Document!.RowVersion
            }]);
            Assert.True(rolledBackNote.Succeeded, rolledBackNote.ErrorMessage);
            if (damage is 7 or 8)
            {
                await using var corrupt = await _factory.CreateDbContextAsync();
                if (damage == 7)
                    await corrupt.SalesReturnCostAllocations
                        .Where(a => a.ReversesAllocationId != null)
                        .ExecuteUpdateAsync(update => update.SetProperty(
                            a => a.ReturnedCostAmount, 7.5m));
                else
                    await corrupt.SalesReturnStandardCostVariances
                        .Where(v => v.ReversesVarianceId != null)
                        .ExecuteUpdateAsync(update => update.SetProperty(
                            v => v.CurrentStandardReceiptValue, -7.5m));
                var blocked = await RollbackReceiptAsync();
                Assert.False(blocked.Succeeded);
                await using var unchanged = await _factory.CreateDbContextAsync();
                Assert.Equal(16m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(104m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
                Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                    .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
                return;
            }
            var rolledBackReceipt = await RollbackReceiptAsync();
            Assert.True(rolledBackReceipt.Succeeded, rolledBackReceipt.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(CdnStatuses.New, (await db.SaCdns.SingleAsync()).Status);
                Assert.Equal(11m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(71.5m, (await db.StockCostStates.SingleAsync()).InventoryValue);
                if (goodsReceipt)
                    Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            }
            var draftNote = await note.GetAsync(savedNote.DocNo!);
            var deletedDraft = await note.DeleteAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = draftNote.Document!.RowVersion
            }]);
            Assert.True(deletedDraft.Succeeded, deletedDraft.ErrorMessage);
            var rolledBackInvoice = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(rolledBackInvoice.Succeeded, rolledBackInvoice.ErrorMessage);
            await using var finalState = await _factory.CreateDbContextAsync();
            Assert.Equal(15m, (await finalState.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(97.5m, (await finalState.StockCostStates.SingleAsync()).InventoryValue);
            return;
        }
        var receiptRollback = await RollbackReceiptAsync();
        Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(CdnStatuses.Posted, (await db.SaCdns.SingleAsync()).Status);
            Assert.Equal(12m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(78m, (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(6.5m, (await db.SalesReturnCostAllocations.SingleAsync()).ReturnedCostAmount);
            if (goodsReceipt)
                Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
        }
        var currentNote = await note.GetAsync(savedNote.DocNo!);
        var noteRollback = await note.RollbackAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = currentNote.Document!.RowVersion
        }]);
        Assert.True(noteRollback.Succeeded, noteRollback.ErrorMessage);
        currentNote = await note.GetAsync(savedNote.DocNo!);
        var deletedNote = await note.DeleteAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = currentNote.Document!.RowVersion
        }]);
        Assert.True(deletedNote.Succeeded, deletedNote.ErrorMessage);
        var invoiceRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
        Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(97.5m, (await final.StockCostStates.SingleAsync()).InventoryValue);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(false, 4)]
    [InlineData(true, 4)]
    [InlineData(false, 5)]
    [InlineData(false, 6)]
    [InlineData(true, 6)]
    [InlineData(false, 7)]
    [InlineData(false, 8)]
    [InlineData(true, 8)]
    [InlineData(false, 9)]
    [InlineData(true, 9)]
    [InlineData(false, 10)]
    [InlineData(true, 10)]
    [InlineData(false, 11)]
    [InlineData(true, 11)]
    [InlineData(false, 12)]
    [InlineData(true, 12)]
    [InlineData(false, 13)]
    [InlineData(false, 14)]
    [InlineData(false, 15)]
    [InlineData(true, 15)]
    [InlineData(false, 16)]
    [InlineData(false, 17)]
    [InlineData(false, 18)]
    [InlineData(false, 19)]
    [InlineData(false, 20)]
    [InlineData(false, 21)]
    [InlineData(false, 22)]
    [InlineData(true, 22)]
    public Task Backdated_wac_receipt_reprices_posted_sales_return_and_rolls_back(
        bool goodsReceipt, int damage) =>
        ExerciseBackdatedWacReceiptBeforeReturnAsync(goodsReceipt, damage, receiptShape: 0);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 1)]
    [InlineData(4, 2)]
    [InlineData(8, 1)]
    [InlineData(8, 2)]
    [InlineData(9, 1)]
    [InlineData(9, 2)]
    [InlineData(11, 1)]
    [InlineData(11, 2)]
    [InlineData(23, 1)]
    [InlineData(23, 2)]
    public Task Backdated_multiline_wac_receipt_reprices_posted_sales_return_and_rolls_back(
        int damage, int receiptShape) =>
        ExerciseBackdatedWacReceiptBeforeReturnAsync(false, damage, receiptShape);

    [Theory]
    [InlineData(false, 0, 0, false)]
    [InlineData(false, 0, 1, false)]
    [InlineData(false, 0, 2, false)]
    [InlineData(false, 0, 2, true)]
    [InlineData(true, 0, 0, false)]
    [InlineData(false, 1, 1, false)]
    [InlineData(false, 1, 2, true)]
    [InlineData(false, 2, 1, false)]
    [InlineData(false, 2, 2, true)]
    [InlineData(false, 4, 1, true)]
    [InlineData(false, 4, 2, true)]
    [InlineData(false, 5, 1, true)]
    [InlineData(false, 5, 2, true)]
    [InlineData(false, 24, 1, false)]
    [InlineData(false, 24, 2, true)]
    [InlineData(false, 25, 1, false)]
    [InlineData(false, 25, 2, true)]
    public Task Backdated_wac_receipt_reprices_two_sales_and_one_return(
        bool goodsReceipt, int damage, int receiptShape, bool secondBeforeReturn) =>
        ExerciseBackdatedWacReceiptBeforeReturnAsync(goodsReceipt, damage, receiptShape,
            secondInvoice: true, secondBeforeReturn: secondBeforeReturn);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public Task Backdated_wac_receipt_reprices_return_of_second_sale(int receiptShape) =>
        ExerciseBackdatedWacReceiptBeforeReturnAsync(false, 0, receiptShape,
            secondInvoice: true, secondBeforeReturn: true, returnOnSecond: true);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_backdated_receipt_reprices_two_sales_and_one_return() =>
        ExerciseSqlServerBackdatedReceiptBeforeReturnAsync(rollbackReturnFirst: false);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_backdated_receipt_after_rolled_back_return() =>
        ExerciseSqlServerBackdatedReceiptBeforeReturnAsync(rollbackReturnFirst: true);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_backdated_receipt_sales_return_is_atomic_on_failure() =>
        ExerciseSqlServerBackdatedReceiptBeforeReturnAsync(rollbackReturnFirst: false, injectFailure: true);

    private async Task ExerciseSqlServerBackdatedReceiptBeforeReturnAsync(bool rollbackReturnFirst,
        bool injectFailure = false)
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseBackdatedWacReceiptBeforeReturnAsync(false, rollbackReturnFirst ? 4 : 0, 2,
            secondInvoice: true, secondBeforeReturn: rollbackReturnFirst,
            contentionBarrier: injectFailure ? null : barrier, injectSqlFailure: injectFailure);
        await AssertSqlReceiptPostedAndRolledBackOnceAsync();
    }

    private async Task<IvMultiWacReceiptSqlServerTests.ReceiptBatchLockBarrier> PrepareSqlReceiptFixtureAsync(
        SaveChangesInterceptor? interceptor = null)
    {
        var connectionString = Environment.GetEnvironmentVariable(
            IvMultiWacReceiptSqlServerTests.ConnectionEnvironment)
            ?? throw new InvalidOperationException("An isolated SQL Server connection is required.");
        var connectionInfo = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
        if (!System.Text.RegularExpressions.Regex.IsMatch(connectionInfo.InitialCatalog,
                @"\ACodex_ReplayNeutral_Test_[0-9a-f]{12}\z",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new InvalidOperationException("The SQL test requires a dedicated, randomly named scratch database.");
        await using (var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sys.tables";
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) != 0)
                throw new InvalidOperationException("The scratch database must be empty before this test.");
        }
        var barrier = new IvMultiWacReceiptSqlServerTests.ReceiptBatchLockBarrier();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString)
            .AddInterceptors(barrier);
        if (interceptor is not null)
            options.AddInterceptors(interceptor);
        _factory = new TestDbContextFactory(options.Options);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();
        await InitializeAsync();
        return barrier;
    }

    private async Task AssertSqlReceiptPostedAndRolledBackOnceAsync()
    {
        await using var final = await _factory.CreateDbContextAsync();
        var receipt = await final.IvTrxBatches.SingleAsync(b => b.TrxType == IvTrxTypes.MiscellaneousReceipt);
        Assert.Equal(1, receipt.PostedCount);
        Assert.Equal(1, receipt.RollbackCount);
        var roots = await final.StockPostings.Where(p => p.CompanyCode == "DEMO" && p.BranchCode == "HQ"
            && p.SourceDocumentType == IvTrxTypes.MiscellaneousReceipt
            && p.SourceDocumentNo == receipt.BatchNo.ToString()).ToArrayAsync();
        Assert.Equal(2, roots.Length);
        Assert.Single(roots, p => p.PostingRole == "PRIMARY" && p.SealedAtUtc != null);
        Assert.Single(roots, p => p.PostingRole == "REVERSAL" && p.SealedAtUtc != null);
    }

    private async Task<(bool Succeeded, string? ErrorMessage)> RunContendedReceiptAsync(
        IvMultiWacReceiptSqlServerTests.ReceiptBatchLockBarrier barrier,
        IvMiscReceiptService firstService, int batchNo, DateTime today, bool rollback)
    {
        var competitor = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, today, enableBackdatedReplay: true);
        barrier.Arm();
        var first = InvokeAsync(firstService);
        Task<(bool Succeeded, string? ErrorMessage)>? second = null;
        try
        {
            var reached = await Task.WhenAny(barrier.Reached, first, Task.Delay(TimeSpan.FromSeconds(30)));
            if (reached == first)
                Assert.Fail($"The receipt ended before the lock checkpoint: {(await first).ErrorMessage}");
            Assert.True(reached == barrier.Reached, "The receipt lock checkpoint was not reached.");
            second = InvokeAsync(competitor);
            await Task.Delay(750);
            Assert.False(second.IsCompleted, "The competing receipt request did not wait for the branch lock.");
        }
        finally
        {
            barrier.Release();
        }
        var results = await Task.WhenAll(first, second!);
        Assert.Contains(results, result => result.Succeeded);
        return results.First(result => result.Succeeded);

        async Task<(bool Succeeded, string? ErrorMessage)> InvokeAsync(IvMiscReceiptService service)
        {
            var result = rollback ? await service.RollbackAsync([batchNo]) : await service.PostAsync([batchNo]);
            return (result.Succeeded, result.ErrorMessage);
        }
    }

    private async Task ExerciseBackdatedWacReceiptBeforeReturnAsync(
        bool goodsReceipt, int damage, int receiptShape, bool secondInvoice = false,
        bool secondBeforeReturn = false, bool returnOnSecond = false,
        IvMultiWacReceiptSqlServerTests.ReceiptBatchLockBarrier? contentionBarrier = null,
        bool injectSqlFailure = false)
    {
        var balId = await SeedBalLocAsync(15m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 3m);
            if (receiptShape == 2)
            {
                db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ",
                    WarehouseCode = "MAIN", LocCode = "BIN2", IsActive = true });
                db.IvBalLocs.Add(new IvBalLoc { CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                    WhCode = "MAIN", LocCode = "BIN2", LotNo = "", IStatus = "ACTIVE", StdQty = 0m,
                    StdUom = "EA", TransDate = FixedToday.AddDays(-5) });
                await db.SaveChangesAsync();
            }
            if (goodsReceipt)
            {
                db.PoOrders.Add(new PoOrder
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST",
                    PoRelNo = 1, PoDate = FixedToday.AddDays(-2), Status = "NEW",
                    VendCode = "SUP01", CurCode = "MYR", RowVersion = [1],
                    Details = [new PoOrderDetail
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST",
                        PoRelNo = 1, Line = 1, ICode = "A100", PoQty = 10m,
                        PoPurQty = 10m, PoUnitPrice = 10m, NetAmount = 100m,
                        PurchaseUom = "EA", StdUom = "EA", PackSz = 1m,
                        CurCode = "MYR", ToWarehouse = "MAIN"
                    }]
                });
                await db.SaveChangesAsync();
            }
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true));
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        var postedInvoice = await invoice.PostAsync([savedInvoice.InvNo!]);
        Assert.True(postedInvoice.Succeeded, postedInvoice.ErrorMessage);
        string? secondInvoiceNo = null;
        async Task PostSecondInvoiceAsync()
        {
            var savedSecond = await invoice.SaveNewAsync(Request(qty: 2m, price: 10m));
            Assert.True(savedSecond.Succeeded, savedSecond.ErrorMessage);
            secondInvoiceNo = savedSecond.InvNo!;
            Assert.True((await ShipAsync(invoice, secondInvoiceNo)).Succeeded);
            var postedSecond = await invoice.PostAsync([secondInvoiceNo]);
            Assert.True(postedSecond.Succeeded, postedSecond.ErrorMessage);
        }
        if (secondInvoice && secondBeforeReturn)
            await PostSecondInvoiceAsync();
        var note = new SaCdnService(_factory, tenant, Access().Object,
            new FakeCdnDocumentNumberingService(), new RunningNumberService(),
            new FixedCurrentDateService(FixedToday), new SaCdnRepository(),
            new SaInvoiceRepository(), new IvStockPostingRepository(),
            new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            InventoryLedgerTestFixture.CreateInventoryPosting(_factory,
                enableBackdatedReplay: true), NullLogger<SaCdnService>.Instance);
        var savedNote = await note.SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN", DocDate = FixedToday, CustCode = "CUST01", Currency = "MYR",
            InvNo = returnOnSecond ? secondInvoiceNo : savedInvoice.InvNo, SalesmanCode = "SM1", ReturnStock = true,
            Lines = [new SaCdnLineRequest
            {
                ICode = "A100", Qty = damage is 9 or 16 ? 4m : 1m, UnitPrice = 10m,
                CostPrice = damage is 10 or 12 or 13 or 14 or 15 or 16 or 17 or 18 or 19 or 20 or 21 or 22 ? 3m : 0m,
                SourceInvLine = 1,
                FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(savedNote.Succeeded, savedNote.ErrorMessage);
        var postedNote = await note.PostAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = savedNote.Document!.RowVersion
        }]);
        Assert.True(postedNote.Succeeded, postedNote.ErrorMessage);
        if (secondInvoice && !secondBeforeReturn)
            await PostSecondInvoiceAsync();
        if (damage == 24)
        {
            await using var db = await _factory.CreateDbContextAsync();
            db.SaCdns.Add(new SaCdn
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = "CN-OTHER",
                DocDate = FixedToday, Status = CdnStatuses.Posted, Type = CdnTypes.CreditNote,
                CustCode = "CUST01", InvNo = secondInvoiceNo
            });
            await db.SaveChangesAsync();
        }
        if (damage == 25)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var wrongSale = await db.StockValuationFacts.SingleAsync(f =>
                f.SourceDocumentType == "SA_INVOICE" && f.SourceDocumentNo == secondInvoiceNo
                && f.MovementCode == "SALE_OUT" && f.ReversesValuationFactId == null);
            await db.SalesReturnCostAllocations.ExecuteUpdateAsync(update =>
                update.SetProperty(a => a.OriginalValuationFactId, wrongSale.Id));
        }

        IvMiscIssueService? laterIssue = null;
        var laterIssueBatch = 0;
        if (damage is 8 or 22)
        {
            laterIssue = InventoryLedgerTestFixture.CreateMiscIssue(
                _factory, FixedToday, enableBackdatedReplay: true);
            var savedIssue = await laterIssue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = balId, ICode = "A100",
                    FrWarehouse = "MAIN", FrLocation = "BIN1",
                    FrLotNo = string.Empty, Quantity = 2m, Uom = "EA",
                    IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
                }]
            });
            Assert.True(savedIssue.Succeeded, savedIssue.ErrorMessage);
            laterIssueBatch = savedIssue.BatchNo;
            var postedIssue = await laterIssue.PostAsync([laterIssueBatch]);
            Assert.True(postedIssue.Succeeded, postedIssue.ErrorMessage);
        }

        IvMiscReceiptService? misc = null;
        IvGoodsReceiptService? goods = null;
        int receiptBatchNo;
        if (goodsReceipt)
        {
            goods = new IvGoodsReceiptService(_factory, tenant, Access().Object,
                new RunningNumberService(), new FixedCurrentDateService(FixedToday),
                new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
                new IvStockTransactionRepository(), new IvStockPostingRepository(),
                InventoryLedgerTestFixture.CreateInventoryPosting(_factory,
                    enableBackdatedReplay: true), NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
            var saved = await goods.SaveNewAsync(new IvGoodsReceiptSaveRequest
            {
                TrxType = IvTrxTypes.GoodsReceive, TrxDate = FixedToday.AddDays(-1),
                Lines = [new IvGoodsReceiptLineRequest
                {
                    PoNo = "PO-TEST", PoRelNo = 1, PoLineNo = 1,
                    ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 5m
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            receiptBatchNo = saved.BatchNo;
        }
        else
        {
            misc = InventoryLedgerTestFixture.CreateMiscReceipt(
                _factory, FixedToday, enableBackdatedReplay: true);
            IvMiscReceiptLineRequest ReceiptLine(string location, decimal quantity) => new()
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = location,
                Quantity = quantity, UnitPrice = 10m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            };
            IReadOnlyList<IvMiscReceiptLineRequest> receiptLines = receiptShape switch
            {
                1 => [ReceiptLine("BIN1", 2m), ReceiptLine("BIN1", 3m)],
                2 => [ReceiptLine("BIN1", 2m), ReceiptLine("BIN2", 3m)],
                _ => [ReceiptLine("BIN1", 5m)]
            };
            var saved = await misc.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = FixedToday.AddDays(-1), RefNo = "AUTO",
                Lines = receiptLines
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            receiptBatchNo = saved.BatchNo;
        }
        async Task<(bool Succeeded, string? ErrorMessage)> PostReceiptAsync()
        {
            if (goods is not null)
            {
                var result = await goods.PostAsync([receiptBatchNo]);
                return (result.Succeeded, result.ErrorMessage);
            }
            var resultMr = await misc!.PostAsync([receiptBatchNo]);
            return (resultMr.Succeeded, resultMr.ErrorMessage);
        }
        async Task<(bool Succeeded, string? ErrorMessage)> RollbackReceiptAsync()
        {
            if (goods is not null)
            {
                var result = await goods.RollbackAsync([receiptBatchNo]);
                return (result.Succeeded, result.ErrorMessage);
            }
            var resultMr = await misc!.RollbackAsync([receiptBatchNo]);
            return (resultMr.Succeeded, resultMr.ErrorMessage);
        }
        async Task<(bool Succeeded, string? ErrorMessage)> RunReceiptAsync(bool rollback)
        {
            if (contentionBarrier is null)
                return rollback ? await RollbackReceiptAsync() : await PostReceiptAsync();
            Assert.NotNull(misc);
            return await RunContendedReceiptAsync(contentionBarrier, misc, receiptBatchNo, FixedToday, rollback);
        }
        if (damage == 1)
        {
            await using var corrupt = await _factory.CreateDbContextAsync();
            await corrupt.SalesReturnCostAllocations.ExecuteUpdateAsync(update =>
                update.SetProperty(a => a.ReturnedCostAmount, 3.5m));
        }
        if (damage is 13 or 14 or 17 or 19 or 21)
        {
            await using var corrupt = await _factory.CreateDbContextAsync();
            if (damage == 13)
                await corrupt.SaCdnDetails.Where(d => d.DocNo == savedNote.DocNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.CostPrice, 4m));
            else if (damage == 14)
                await corrupt.StockValuationFacts.Where(f => f.MovementCode == "SALE_RETURN_IN")
                    .ExecuteUpdateAsync(update => update.SetProperty(f => f.ExchangeRate, 2m));
            else if (damage == 17)
                await corrupt.IvTrxBatchDetails.Where(d => d.TrxType == IvTrxTypes.CustomerReturn)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.UnitPrice, 4m));
            else if (damage == 19)
                await corrupt.StockValuationFacts.Where(f => f.MovementCode == "SALE_RETURN_IN")
                    .ExecuteUpdateAsync(update => update.SetProperty(f => f.TransactionCurrency, "USD"));
            else
            {
                await corrupt.SaInvoices.Where(i => i.InvNo == savedInvoice.InvNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(i => i.Currency, "USD"));
                await corrupt.SaCdns.Where(c => c.DocNo == savedNote.DocNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(c => c.Currency, "USD"));
            }
        }
        if (damage is 6 or 7)
        {
            var posted = await note.GetAsync(savedNote.DocNo!);
            var reversed = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = posted.Document!.RowVersion
            }]);
            Assert.True(reversed.Succeeded, reversed.ErrorMessage);
            if (damage == 7)
            {
                await using var corrupt = await _factory.CreateDbContextAsync();
                await corrupt.SalesReturnCostAllocations.Where(a => a.ReversesAllocationId != null)
                    .ExecuteUpdateAsync(update => update.SetProperty(a => a.ReturnedCostAmount, 3.5m));
            }
        }
        if (injectSqlFailure)
        {
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] ADD CONSTRAINT [TestRejectSalesReturnPost] CHECK ([MovementCode] <> N'SALE_RETURN_IN' OR [CostAmount] = 3)");
            var rejected = await PostReceiptAsync();
            Assert.False(rejected.Succeeded);
            await using (var unchanged = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches.SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
                Assert.Empty(await unchanged.IvTrxHistories.Where(h => h.BatchNo == receiptBatchNo).ToArrayAsync());
                Assert.False(await unchanged.StockPostings.AnyAsync(p => p.SourceDocumentType == IvTrxTypes.MiscellaneousReceipt
                    && p.SourceDocumentNo == receiptBatchNo.ToString()));
                var state = await unchanged.StockCostStates.SingleAsync();
                Assert.Equal((10m, 30m), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(10m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(0m, (await unchanged.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.LocCode == "BIN2")).StdQty);
                Assert.Equal(3m, (await unchanged.SalesReturnCostAllocations.SingleAsync(a => a.ReversesAllocationId == null)).ReturnedCostAmount);
                await unchanged.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] DROP CONSTRAINT [TestRejectSalesReturnPost]");
            }
        }
        var receiptPost = await RunReceiptAsync(rollback: false);
        if (damage == 7)
        {
            Assert.False(receiptPost.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(11m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(33m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
            return;
        }
        if (damage is 1 or 13 or 14 or 17 or 19 or 21 or 24 or 25)
        {
            Assert.False(receiptPost.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(secondInvoice ? 10m : 12m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(secondInvoice ? 30m : 36m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            if (receiptShape == 2)
                Assert.Equal(0m, (await unchanged.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.LocCode == "BIN2")).StdQty);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
            Assert.False(await unchanged.StockPostings.AnyAsync(p => p.CompanyCode == "DEMO" && p.BranchCode == "HQ"
                && p.SourceDocumentType == (goodsReceipt ? IvTrxTypes.GoodsReceive : IvTrxTypes.MiscellaneousReceipt)
                && p.SourceDocumentNo == receiptBatchNo.ToString()));
            if (goodsReceipt)
                Assert.Equal(0m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
            return;
        }
        Assert.True(receiptPost.Succeeded, receiptPost.ErrorMessage);
        if (damage is 9 or 16)
        {
            var inquiryFull = new SalesGrossProfitInquiryService(_factory, tenant);
            var rowFull = Assert.Single((await inquiryFull.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
            Assert.True(rowFull.CogsResolved);
            Assert.Equal(0m, rowFull.Cogs);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(receiptShape == 2 ? 17m : 20m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(95m, (await db.StockCostStates.SingleAsync()).InventoryValue);
                var fullAllocation = await db.SalesReturnCostAllocations.AsNoTracking()
                    .SingleAsync(a => a.ReversesAllocationId == null
                        && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id));
                Assert.Equal(19m, fullAllocation.ReturnedCostAmount);
                if (damage == 16)
                {
                    var fact = await db.StockValuationFacts.SingleAsync(f => f.Id == fullAllocation.ReturnValuationFactId);
                    Assert.Equal(12m, fact.TransactionCostAmount);
                    Assert.Equal(1.58333333m, fact.ExchangeRate);
                }
            }
            var rolledBackReceipt = await RollbackReceiptAsync();
            Assert.True(rolledBackReceipt.Succeeded, rolledBackReceipt.ErrorMessage);
            var posted = await note.GetAsync(savedNote.DocNo!);
            var reversed = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = posted.Document!.RowVersion
            }]);
            Assert.True(reversed.Succeeded, reversed.ErrorMessage);
            var draft = await note.GetAsync(savedNote.DocNo!);
            var deletedDraft = await note.DeleteAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = draft.Document!.RowVersion
            }]);
            Assert.True(deletedDraft.Succeeded, deletedDraft.ErrorMessage);
            var rolledBackInvoice = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(rolledBackInvoice.Succeeded, rolledBackInvoice.ErrorMessage);
            await using var finalAfterFullReturn = await _factory.CreateDbContextAsync();
            Assert.Equal(15m, (await finalAfterFullReturn.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(45m, (await finalAfterFullReturn.StockCostStates.SingleAsync()).InventoryValue);
            if (goodsReceipt)
                Assert.Equal(0m, (await finalAfterFullReturn.PoOrderDetails.SingleAsync()).RecvQty);
            return;
        }
        if (damage == 6)
        {
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(16m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(76m, (await db.StockCostStates.SingleAsync()).InventoryValue);
            }
            var rolledBackReceipt = await RollbackReceiptAsync();
            Assert.True(rolledBackReceipt.Succeeded, rolledBackReceipt.ErrorMessage);
            var draft = await note.GetAsync(savedNote.DocNo!);
            var deletedDraft = await note.DeleteAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = draft.Document!.RowVersion
            }]);
            Assert.True(deletedDraft.Succeeded, deletedDraft.ErrorMessage);
            var rolledBackInvoice = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(rolledBackInvoice.Succeeded, rolledBackInvoice.ErrorMessage);
            await using var finalAfterDraft = await _factory.CreateDbContextAsync();
            Assert.Equal(15m, (await finalAfterDraft.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(45m, (await finalAfterDraft.StockCostStates.SingleAsync()).InventoryValue);
            if (goodsReceipt)
                Assert.Equal(0m, (await finalAfterDraft.PoOrderDetails.SingleAsync()).RecvQty);
            return;
        }
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
        var row = Assert.Single((await inquiry.SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
        Assert.True(row.CogsResolved);
        Assert.Equal(returnOnSecond ? 19m : 14.25m, row.Cogs);
        if (secondInvoiceNo is not null)
        {
            var secondRow = Assert.Single((await inquiry.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = secondInvoiceNo })).Rows);
            Assert.True(secondRow.CogsResolved);
            Assert.Equal(returnOnSecond ? 4.75m : 9.5m, secondRow.Cogs);
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal((damage is 8 or 22 || secondInvoice ? 15m : 17m) - (receiptShape == 2 ? 3m : 0m),
                (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            if (receiptShape == 2)
                Assert.Equal(3m, (await db.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.LocCode == "BIN2")).StdQty);
            Assert.Equal(damage is 8 or 22 || secondInvoice ? 71.25m : 80.75m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
            var activeAllocation = await db.SalesReturnCostAllocations.AsNoTracking()
                .SingleAsync(a => a.ReversesAllocationId == null
                    && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id));
            Assert.Equal(4.75m, activeAllocation.ReturnedCostAmount);
            var saleFact = await db.StockValuationFacts.SingleAsync(f => f.Id == activeAllocation.OriginalValuationFactId);
            var returnFact = await db.StockValuationFacts.SingleAsync(f => f.Id == activeAllocation.ReturnValuationFactId);
            Assert.Equal(returnOnSecond ? 9.5m : 19m, saleFact.CostAmount);
            Assert.Equal(4.75m, returnFact.CostAmount);
            if (damage is 10 or 12 or 15 or 18 or 20 or 22)
            {
                Assert.Null(returnFact.TransactionCurrency);
                Assert.Equal(3m, returnFact.TransactionCostAmount);
                Assert.Equal(1.58333333m, returnFact.ExchangeRate);
            }
            if (laterIssue is not null)
            {
                var history = await db.IvTrxHistories.SingleAsync(h =>
                    h.BatchNo == laterIssueBatch && h.EntryRole == "ORIGINAL");
                var fact = Assert.Single((await StockReplayValuationGenerationResolver.ResolveAsync(
                    db, "DEMO", "HQ", [history]))[history.Id]);
                Assert.Equal(9.5m, fact.CostAmount);
            }
        }
        if (damage is 4 or 5 or 12 or 23)
        {
            var posted = await note.GetAsync(savedNote.DocNo!);
            var rolledBackNote = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = posted.Document!.RowVersion
            }]);
            Assert.True(rolledBackNote.Succeeded, rolledBackNote.ErrorMessage);
            if (damage == 12)
            {
                await using var db = await _factory.CreateDbContextAsync();
                var reversal = await db.StockValuationFacts.SingleAsync(f =>
                    f.MovementCode == "SALE_RETURN_IN_REVERSAL");
                Assert.Equal(3m, reversal.TransactionCostAmount);
                Assert.Equal(1.58333333m, reversal.ExchangeRate);
            }
            if (damage == 5)
            {
                await using var corrupt = await _factory.CreateDbContextAsync();
                var lastReversalId = await corrupt.SalesReturnCostAllocations
                    .Where(a => a.ReversesAllocationId != null).MaxAsync(a => a.Id);
                await corrupt.SalesReturnCostAllocations.Where(a => a.Id == lastReversalId)
                    .ExecuteUpdateAsync(update => update.SetProperty(a => a.ReturnedCostAmount, 5.75m));
                var blocked = await RollbackReceiptAsync();
                Assert.False(blocked.Succeeded);
                await using var unchanged = await _factory.CreateDbContextAsync();
                Assert.Equal((secondInvoice ? 14m : 16m) - (receiptShape == 2 ? 3m : 0m),
                    (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(secondInvoice ? 66.5m : 76m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
                Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                    .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
                return;
            }
            if (damage == 23)
            {
                var draftBeforeInvoice = await note.GetAsync(savedNote.DocNo!);
                var deletedBeforeInvoice = await note.DeleteAsync([new SaCdnKeyedRequest
                {
                    DocNo = savedNote.DocNo!, RowVersion = draftBeforeInvoice.Document!.RowVersion
                }]);
                Assert.True(deletedBeforeInvoice.Succeeded, deletedBeforeInvoice.ErrorMessage);
                var invoiceBeforeReceipt = await invoice.RollbackAsync([savedInvoice.InvNo!]);
                Assert.True(invoiceBeforeReceipt.Succeeded, invoiceBeforeReceipt.ErrorMessage);
                // Removing the receipt would change the already-reversed sale's
                // historical cost. Until both legs can be corrected, keep it posted.
                var blocked = await RunReceiptAsync(rollback: true);
                Assert.False(blocked.Succeeded);
                await using var unchanged = await _factory.CreateDbContextAsync();
                Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                    .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
                var state = await unchanged.StockCostStates.SingleAsync();
                Assert.Equal((20m, 95m), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(receiptShape == 2 ? 17m : 20m,
                    (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(19m, (await unchanged.StockValuationFacts.SingleAsync(f =>
                    f.SourceDocumentType == "SA_INVOICE" && f.MovementCode == "SALE_OUT_REVERSAL"
                    && f.StockPosting!.PostingRole == "REVERSAL")).CostAmount);
                return;
            }
            var rolledBackReceipt = await RunReceiptAsync(rollback: true);
            Assert.True(rolledBackReceipt.Succeeded, rolledBackReceipt.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(damage == 23 ? 15m : secondInvoice ? 9m : 11m,
                    (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(damage == 23 ? 45m : secondInvoice ? 27m : 33m,
                    (await db.StockCostStates.SingleAsync()).InventoryValue);
                if (goodsReceipt)
                    Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            }
            if (damage != 23)
            {
                var draft = await note.GetAsync(savedNote.DocNo!);
                var deletedDraft = await note.DeleteAsync([new SaCdnKeyedRequest
                {
                    DocNo = savedNote.DocNo!, RowVersion = draft.Document!.RowVersion
                }]);
                Assert.True(deletedDraft.Succeeded, deletedDraft.ErrorMessage);
                if (secondInvoiceNo is not null)
                {
                    var secondRollback = await invoice.RollbackAsync([secondInvoiceNo]);
                    Assert.True(secondRollback.Succeeded, secondRollback.ErrorMessage);
                }
                var rolledBackInvoice = await invoice.RollbackAsync([savedInvoice.InvNo!]);
                Assert.True(rolledBackInvoice.Succeeded, rolledBackInvoice.ErrorMessage);
            }
            await using var finalAfterNote = await _factory.CreateDbContextAsync();
            Assert.Equal(15m, (await finalAfterNote.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(45m, (await finalAfterNote.StockCostStates.SingleAsync()).InventoryValue);
            return;
        }
        if (damage is 18 or 20)
        {
            await using var corrupt = await _factory.CreateDbContextAsync();
            if (damage == 18)
                await corrupt.StockValuationFacts.Where(f => f.MovementCode == "SALE_RETURN_IN"
                        && f.ReversesValuationFactId != null)
                    .ExecuteUpdateAsync(update => update.SetProperty(f => f.ExchangeRate, 2m));
            else
                await corrupt.StockValuationFacts.Where(f => f.MovementCode == "SALE_RETURN_IN"
                        && f.ReversesValuationFactId == null && f.OriginalValuationFactId == null)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(f => f.TransactionCostAmount, 6m)
                        .SetProperty(f => f.ExchangeRate, 0.5m));
            var blocked = await RollbackReceiptAsync();
            Assert.False(blocked.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal((secondInvoice ? 15m : 17m) - (receiptShape == 2 ? 3m : 0m),
                (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(secondInvoice ? 71.25m : 80.75m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
            return;
        }
        if (damage is 2 or 3)
        {
            await using var corrupt = await _factory.CreateDbContextAsync();
            if (damage == 2)
                await corrupt.SalesReturnCostAllocations
                    .Where(a => a.ReversesAllocationId == null
                        && !corrupt.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id))
                    .ExecuteUpdateAsync(update => update.SetProperty(a => a.ReturnedCostAmount, 5.75m));
            else
                await corrupt.SalesReturnCostAllocations
                    .Where(a => a.ReversesAllocationId != null)
                    .ExecuteUpdateAsync(update => update.SetProperty(a => a.ReturnedCostAmount, 3.5m));
            var blocked = await RollbackReceiptAsync();
            Assert.False(blocked.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal((secondInvoice ? 15m : 17m) - (receiptShape == 2 ? 3m : 0m),
                (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(secondInvoice ? 71.25m : 80.75m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            if (receiptShape == 2)
                Assert.Equal(3m, (await unchanged.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.LocCode == "BIN2")).StdQty);
            Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
            Assert.False(await unchanged.StockPostings.AnyAsync(p => p.CompanyCode == "DEMO" && p.BranchCode == "HQ"
                && p.SourceDocumentType == (goodsReceipt ? IvTrxTypes.GoodsReceive : IvTrxTypes.MiscellaneousReceipt)
                && p.SourceDocumentNo == receiptBatchNo.ToString() && p.PostingRole == "REVERSAL"));
            return;
        }
        if (injectSqlFailure)
        {
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [TestRejectSalesReturnRollback] CHECK ([MovementCode] <> N'SALE_RETURN_IN' OR [CostAmount] <> 3)");
            var rejected = await RollbackReceiptAsync();
            Assert.False(rejected.Succeeded);
            await using (var unchanged = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches.SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
                Assert.Empty(await unchanged.IvTrxHistories.Where(h => h.BatchNo == receiptBatchNo && h.EntryRole == "REVERSAL").ToArrayAsync());
                Assert.False(await unchanged.StockPostings.AnyAsync(p => p.SourceDocumentType == IvTrxTypes.MiscellaneousReceipt
                    && p.SourceDocumentNo == receiptBatchNo.ToString() && p.PostingRole == "REVERSAL"));
                var state = await unchanged.StockCostStates.SingleAsync();
                Assert.Equal((15m, 71.25m), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(12m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(3m, (await unchanged.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.LocCode == "BIN2")).StdQty);
                Assert.Equal(4.75m, (await unchanged.SalesReturnCostAllocations.SingleAsync(a => a.ReversesAllocationId == null
                    && !unchanged.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id))).ReturnedCostAmount);
                await unchanged.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] DROP CONSTRAINT [TestRejectSalesReturnRollback]");
            }
        }
        var receiptRollback = await RunReceiptAsync(rollback: true);
        Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
        row = Assert.Single((await inquiry.SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
        Assert.True(row.CogsResolved);
        Assert.Equal(returnOnSecond ? 12m : 9m, row.Cogs);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(damage is 8 or 22 || secondInvoice ? 10m : 12m,
                (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(damage is 8 or 22 || secondInvoice ? 30m : 36m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(3m, (await db.SalesReturnCostAllocations.AsNoTracking()
                .SingleAsync(a => a.ReversesAllocationId == null
                    && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id))).ReturnedCostAmount);
            if (damage is 10 or 15 or 22)
            {
                var activeReturn = await db.StockValuationFacts.SingleAsync(f =>
                    db.SalesReturnCostAllocations.Any(a => a.ReturnValuationFactId == f.Id
                        && a.ReversesAllocationId == null
                        && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id)));
                Assert.Equal(3m, activeReturn.TransactionCostAmount);
                Assert.Equal(1m, activeReturn.ExchangeRate);
            }
            if (goodsReceipt)
                Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            if (laterIssue is not null)
            {
                var history = await db.IvTrxHistories.SingleAsync(h =>
                    h.BatchNo == laterIssueBatch && h.EntryRole == "ORIGINAL");
                var fact = Assert.Single((await StockReplayValuationGenerationResolver.ResolveAsync(
                    db, "DEMO", "HQ", [history]))[history.Id]);
                Assert.Equal(6m, fact.CostAmount);
            }
        }
        if (damage is 11 or 15)
        {
            var reposted = await PostReceiptAsync();
            Assert.True(reposted.Succeeded, reposted.ErrorMessage);
            var repricedAgain = Assert.Single((await inquiry.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
            Assert.True(repricedAgain.CogsResolved);
            Assert.Equal(14.25m, repricedAgain.Cogs);
            var reversedAgain = await RollbackReceiptAsync();
            Assert.True(reversedAgain.Succeeded, reversedAgain.ErrorMessage);
            await using var afterSecondRollback = await _factory.CreateDbContextAsync();
            Assert.Equal(12m, (await afterSecondRollback.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(36m, (await afterSecondRollback.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(3m, (await afterSecondRollback.SalesReturnCostAllocations.AsNoTracking()
                .SingleAsync(a => a.ReversesAllocationId == null
                    && !afterSecondRollback.SalesReturnCostAllocations.Any(r =>
                        r.ReversesAllocationId == a.Id))).ReturnedCostAmount);
        }
        if (secondInvoiceNo is not null)
        {
            var secondRestored = Assert.Single((await inquiry.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = secondInvoiceNo })).Rows);
            Assert.True(secondRestored.CogsResolved);
            Assert.Equal(returnOnSecond ? 3m : 6m, secondRestored.Cogs);
            if (!secondBeforeReturn)
            {
                var secondRollback = await invoice.RollbackAsync([secondInvoiceNo]);
                Assert.True(secondRollback.Succeeded, secondRollback.ErrorMessage);
            }
        }
        if (laterIssue is not null)
        {
            var issueRollback = await laterIssue.RollbackAsync([laterIssueBatch]);
            Assert.True(issueRollback.Succeeded, issueRollback.ErrorMessage);
        }
        var currentNote = await note.GetAsync(savedNote.DocNo!);
        var noteRollback = await note.RollbackAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = currentNote.Document!.RowVersion
        }]);
        Assert.True(noteRollback.Succeeded, noteRollback.ErrorMessage);
        currentNote = await note.GetAsync(savedNote.DocNo!);
        var deleted = await note.DeleteAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = currentNote.Document!.RowVersion
        }]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        if (secondInvoiceNo is not null && secondBeforeReturn)
        {
            var secondRollback = await invoice.RollbackAsync([secondInvoiceNo]);
            Assert.True(secondRollback.Succeeded, secondRollback.ErrorMessage);
        }
        var invoiceRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
        Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        if (receiptShape == 2)
            Assert.Equal(0m, (await final.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.LocCode == "BIN2")).StdQty);
        Assert.Equal(45m, (await final.StockCostStates.SingleAsync()).InventoryValue);
    }

    [Theory]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(false, true, false, false, false, false)]
    [InlineData(true, true, false, false, false, false)]
    [InlineData(false, false, true, false, false, false)]
    [InlineData(false, true, true, false, false, false)]
    [InlineData(true, false, true, false, false, false)]
    [InlineData(true, true, true, false, false, false)]
    [InlineData(false, false, false, true, false, false)]
    [InlineData(false, true, false, true, false, false)]
    [InlineData(false, false, false, false, true, false)]
    [InlineData(true, false, false, false, true, false)]
    [InlineData(false, false, true, false, true, false)]
    [InlineData(true, false, true, false, true, false)]
    [InlineData(false, true, true, false, true, false)]
    [InlineData(true, true, true, false, true, false)]
    [InlineData(false, false, true, true, true, false)]
    [InlineData(true, false, true, true, true, false)]
    [InlineData(false, true, true, true, true, false)]
    [InlineData(false, false, false, false, false, true)]
    [InlineData(true, false, false, false, false, true)]
    [InlineData(false, true, false, false, false, true)]
    [InlineData(true, true, false, false, false, true)]
    [InlineData(false, false, false, true, false, true)]
    [InlineData(false, true, false, true, false, true)]
    [InlineData(true, true, false, true, false, true)]
    [InlineData(false, false, false, false, true, true)]
    [InlineData(true, false, false, false, true, true)]
    [InlineData(false, true, false, false, true, true)]
    [InlineData(true, true, false, false, true, true)]
    [InlineData(false, true, false, true, true, true)]
    [InlineData(true, true, false, true, true, true)]
    [InlineData(false, false, false, true, true, true)]
    [InlineData(true, false, false, true, true, true)]
    [InlineData(false, false, true, false, true, true)]
    [InlineData(true, false, true, false, true, true)]
    [InlineData(false, true, true, false, true, true)]
    [InlineData(true, true, true, false, true, true)]
    [InlineData(false, true, true, true, true, true)]
    public async Task Backdated_fifo_receipt_preserves_unchanged_sales_return(
        bool goodsReceipt, bool noteFirst, bool changedSale, bool corruptReturn, bool noteBefore,
        bool sameCostReallocation)
    {
        var costChanges = sameCostReallocation && noteBefore;
        var fullReturn = costChanges && changedSale;
        var balId = await SeedBalLocAsync(sameCostReallocation ? 0m : changedSale ? 2m : 15m,
            FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            if (sameCostReallocation)
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m, StockCostMethods.Fifo);
            else
                await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, "A100",
                    [new FifoLayerSeed(changedSale ? 2m : 15m, 3m, FixedToday.AddDays(-5))]);
            if (goodsReceipt)
            {
                db.PoOrders.Add(new PoOrder
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST",
                    PoRelNo = 1, PoDate = FixedToday.AddDays(-2), Status = "NEW",
                    VendCode = "SUP01", CurCode = "MYR", RowVersion = [1],
                    Details = [new PoOrderDetail
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST",
                        PoRelNo = 1, Line = 1, ICode = "A100", PoQty = 10m,
                        PoPurQty = 10m, PoUnitPrice = sameCostReallocation && !costChanges ? 3m : 10m,
                        NetAmount = sameCostReallocation && !costChanges ? 30m : 100m,
                        PurchaseUom = "EA", StdUom = "EA", PackSz = 1m,
                        CurCode = "MYR", ToWarehouse = "MAIN"
                    }]
                });
                await db.SaveChangesAsync();
            }
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var misc = InventoryLedgerTestFixture.CreateMiscReceipt(
            _factory, FixedToday, enableBackdatedReplay: true);
        IvMiscReceiptSaveRequest MiscRequest(DateTime date, decimal quantity, decimal price) => new()
        {
            TrxDate = date, RefNo = "AUTO",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = quantity, UnitPrice = price, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        };
        if (changedSale || sameCostReallocation)
        {
            var later = await misc.SaveNewAsync(MiscRequest(FixedToday,
                sameCostReallocation ? 15m : 13m, sameCostReallocation ? 3m : 4m));
            Assert.True(later.Succeeded, later.ErrorMessage);
            var postedLater = await misc.PostAsync([later.BatchNo]);
            Assert.True(postedLater.Succeeded, postedLater.ErrorMessage);
        }
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true));
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        var postedInvoice = await invoice.PostAsync([savedInvoice.InvNo!]);
        Assert.True(postedInvoice.Succeeded, postedInvoice.ErrorMessage);
        var note = new SaCdnService(_factory, tenant, Access().Object,
            new FakeCdnDocumentNumberingService(), new RunningNumberService(),
            new FixedCurrentDateService(FixedToday), new SaCdnRepository(),
            new SaInvoiceRepository(), new IvStockPostingRepository(),
            new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            InventoryLedgerTestFixture.CreateInventoryPosting(_factory,
                enableBackdatedReplay: true), NullLogger<SaCdnService>.Instance);
        var savedNote = await note.SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN", DocDate = FixedToday, CustCode = "CUST01", Currency = "MYR",
            InvNo = savedInvoice.InvNo, SalesmanCode = "SM1", ReturnStock = true,
            Lines = [new SaCdnLineRequest
            {
                ICode = "A100", Qty = fullReturn ? 4m : changedSale && noteBefore ? 3m : 1m,
                UnitPrice = 10m, SourceInvLine = 1,
                FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(savedNote.Succeeded, savedNote.ErrorMessage);
        var postedNote = await note.PostAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = savedNote.Document!.RowVersion
        }]);
        Assert.True(postedNote.Succeeded, postedNote.ErrorMessage);

        long originalReturnFactId = 0;
        long originalSaleFactId = 0;
        if (sameCostReallocation)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var initialAllocation = await db.SalesReturnCostAllocations.SingleAsync();
            originalReturnFactId = initialAllocation.ReturnValuationFactId!.Value;
            originalSaleFactId = initialAllocation.OriginalValuationFactId;
        }

        IvGoodsReceiptService? goods = null;
        int receiptBatchNo;
        if (goodsReceipt)
        {
            goods = new IvGoodsReceiptService(_factory, tenant, Access().Object,
                new RunningNumberService(), new FixedCurrentDateService(FixedToday),
                new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
                new IvStockTransactionRepository(), new IvStockPostingRepository(),
                InventoryLedgerTestFixture.CreateInventoryPosting(_factory,
                    enableBackdatedReplay: true), NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
            var saved = await goods.SaveNewAsync(new IvGoodsReceiptSaveRequest
            {
                TrxType = IvTrxTypes.GoodsReceive, TrxDate = FixedToday.AddDays(-1),
                Lines = [new IvGoodsReceiptLineRequest
                {
                    PoNo = "PO-TEST", PoRelNo = 1, PoLineNo = 1,
                    ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 5m
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            receiptBatchNo = saved.BatchNo;
        }
        else
        {
            var saved = await misc.SaveNewAsync(MiscRequest(FixedToday.AddDays(-1), 5m,
                sameCostReallocation && !costChanges ? 3m : 10m));
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            receiptBatchNo = saved.BatchNo;
        }
        async Task<(bool Succeeded, string? ErrorMessage)> PostReceiptAsync()
        {
            if (goods is not null)
            {
                var result = await goods.PostAsync([receiptBatchNo]);
                return (result.Succeeded, result.ErrorMessage);
            }
            var resultMr = await misc.PostAsync([receiptBatchNo]);
            return (resultMr.Succeeded, resultMr.ErrorMessage);
        }
        async Task<(bool Succeeded, string? ErrorMessage)> RollbackReceiptAsync()
        {
            if (goods is not null)
            {
                var result = await goods.RollbackAsync([receiptBatchNo]);
                return (result.Succeeded, result.ErrorMessage);
            }
            var resultMr = await misc.RollbackAsync([receiptBatchNo]);
            return (resultMr.Succeeded, resultMr.ErrorMessage);
        }
        if (corruptReturn && !noteFirst && !noteBefore)
        {
            await using var corrupt = await _factory.CreateDbContextAsync();
            await corrupt.SalesReturnCostAllocations.ExecuteUpdateAsync(update =>
                update.SetProperty(a => a.ReturnedCostAmount, 4m));
        }
        if (noteBefore && !sameCostReallocation)
        {
            var posted = await note.GetAsync(savedNote.DocNo!);
            var reversed = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = posted.Document!.RowVersion
            }]);
            Assert.True(reversed.Succeeded, reversed.ErrorMessage);
            if (corruptReturn && noteFirst)
            {
                await using var corrupt = await _factory.CreateDbContextAsync();
                await corrupt.SalesReturnCostAllocations.Where(a =>
                        a.ReversesAllocationId != null && a.ReturnedBaseQty == 1m)
                    .ExecuteUpdateAsync(update => update.SetProperty(a => a.ReturnedCostAmount, 5m));
            }
            if (corruptReturn && !noteFirst)
            {
                await using var corrupt = await _factory.CreateDbContextAsync();
                await corrupt.SalesReturnCostAllocations.Where(a =>
                        a.ReversesAllocationId == null && a.ReturnedBaseQty == 2m)
                    .ExecuteUpdateAsync(update => update.SetProperty(a => a.ReturnedCostAmount, 4m));
            }
        }
        var postedReceipt = await PostReceiptAsync();
        if (corruptReturn && (!noteFirst || noteBefore) && !costChanges)
        {
            Assert.False(postedReceipt.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(changedSale && noteBefore ? 11m : 12m,
                (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(changedSale && noteBefore ? 44m : changedSale ? 47m : 36m,
                (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
            return;
        }
        Assert.True(postedReceipt.Succeeded, postedReceipt.ErrorMessage);
        if (sameCostReallocation)
        {
            var inquirySameCost = new SalesGrossProfitInquiryService(_factory, tenant);
            var profit = Assert.Single((await inquirySameCost.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
            Assert.True(profit.CogsResolved);
            Assert.Equal(fullReturn ? 0m : costChanges ? 30m : 9m, profit.Cogs);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(fullReturn ? 20m : 17m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(fullReturn ? 95m : costChanges ? 65m : 51m,
                    (await db.StockCostStates.SingleAsync()).InventoryValue);
                var live = await db.SalesReturnCostAllocations.SingleAsync(a =>
                    a.ReversesAllocationId == null
                    && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id));
                Assert.NotEqual(originalSaleFactId, live.OriginalValuationFactId);
                Assert.Equal(originalReturnFactId, live.ReturnValuationFactId);
                Assert.Equal(fullReturn ? 40m : costChanges ? 10m : 3m, live.ReturnedCostAmount);
                var layer = await db.StockFifoLayers.SingleAsync(l => l.OriginValuationFactId == originalReturnFactId);
                Assert.Equal(fullReturn ? 4m : 1m, layer.RemainingQty);
                Assert.Equal(fullReturn ? 40m : costChanges ? 10m : 3m, layer.RemainingValue);
                Assert.Equal(fullReturn ? 28m : costChanges ? 7m : 0m, layer.AccumulatedAdjustment);
                var deltas = await db.StockValuationFacts.Where(f =>
                    f.OriginalValuationFactId == originalReturnFactId && f.BaseQty == 0m).ToArrayAsync();
                Assert.Equal(costChanges ? 1 : 0, deltas.Length);
                if (costChanges)
                    Assert.Equal(fullReturn ? 28m : 7m, Assert.Single(deltas).SignedValue);
            }
            if (costChanges && !corruptReturn && !goodsReceipt && !fullReturn)
            {
                await using var snapshot = await _factory.CreateDbContextAsync();
                var error = await StockValuationSnapshotBuilder.AppendAsync(snapshot, "DEMO", "HQ",
                    new DateTime(2026, 9, 1), new DateTime(2026, 9, 30), "tester",
                    CancellationToken.None);
                Assert.Null(error);
                var header = Assert.Single(snapshot.ChangeTracker
                    .Entries<StockValuationPeriodSnapshotHdr>()).Entity;
                var line = Assert.Single(header.Lines);
                Assert.Equal(7m, line.AdjustmentValue);
                Assert.Equal(17m, line.ClosingQty);
                Assert.Equal(65m, line.ClosingValue);
            }
            async Task ReverseNoteAsync()
            {
                var current = await note.GetAsync(savedNote.DocNo!);
                var result = await note.RollbackAsync([new SaCdnKeyedRequest
                {
                    DocNo = savedNote.DocNo!, RowVersion = current.Document!.RowVersion
                }]);
                Assert.True(result.Succeeded, result.ErrorMessage);
            }
            if (costChanges && corruptReturn && !noteFirst)
            {
                if (goodsReceipt)
                {
                    await using (var corrupt = await _factory.CreateDbContextAsync())
                        await corrupt.StockValuationFacts.Where(f =>
                                f.OriginalValuationFactId == originalReturnFactId && f.BaseQty == 0m)
                            .ExecuteUpdateAsync(update => update.SetProperty(f => f.CostAmount, 8m));
                    var rejectedReceipt = await RollbackReceiptAsync();
                    Assert.False(rejectedReceipt.Succeeded);
                    await using var unchangedReceipt = await _factory.CreateDbContextAsync();
                    Assert.Equal(17m, (await unchangedReceipt.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                    Assert.Equal(65m, (await unchangedReceipt.StockCostStates.SingleAsync()).InventoryValue);
                    Assert.Equal(5m, (await unchangedReceipt.PoOrderDetails.SingleAsync()).RecvQty);
                    return;
                }
                await using (var closed = await _factory.CreateDbContextAsync())
                {
                    closed.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ",
                        PeriodFrom = new DateTime(2026, 9, 1),
                        PeriodTo = new DateTime(2026, 9, 30),
                        Status = IvPeriodCloseStatuses.Closed
                    });
                    await closed.SaveChangesAsync();
                }
                var current = await note.GetAsync(savedNote.DocNo!);
                var rejected = await note.RollbackAsync([new SaCdnKeyedRequest
                {
                    DocNo = savedNote.DocNo!, RowVersion = current.Document!.RowVersion
                }]);
                Assert.False(rejected.Succeeded);
                await using var unchanged = await _factory.CreateDbContextAsync();
                Assert.Equal(17m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(65m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
                return;
            }
            if (corruptReturn && noteFirst && !fullReturn)
            {
                await using (var corrupt = await _factory.CreateDbContextAsync())
                {
                    if (goodsReceipt)
                        await corrupt.StockValuationFacts.Where(f => f.MovementCode == "SALE_OUT"
                                && f.ReversesValuationFactId != null)
                            .ExecuteUpdateAsync(update => update.SetProperty(f => f.CostAmount, 13m));
                    else
                        await corrupt.SalesReturnCostAllocations.Where(a =>
                                a.ReversesAllocationId != null
                                && a.ReturnValuationFactId == originalReturnFactId)
                            .ExecuteUpdateAsync(update => update.SetProperty(a => a.ReturnedCostAmount, 4m));
                }
                var current = await note.GetAsync(savedNote.DocNo!);
                var rejected = await note.RollbackAsync([new SaCdnKeyedRequest
                {
                    DocNo = savedNote.DocNo!, RowVersion = current.Document!.RowVersion
                }]);
                Assert.False(rejected.Succeeded);
                await using var unchanged = await _factory.CreateDbContextAsync();
                Assert.Equal(17m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(costChanges ? 65m : 51m,
                    (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
                return;
            }
            if (noteFirst)
            {
                await ReverseNoteAsync();
                if (costChanges)
                {
                    await using var db = await _factory.CreateDbContextAsync();
                    Assert.Equal(16m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                    Assert.Equal(55m, (await db.StockCostStates.SingleAsync()).InventoryValue);
                    var layer = await db.StockFifoLayers.SingleAsync(l => l.OriginValuationFactId == originalReturnFactId);
                    Assert.Equal(0m, layer.RemainingQty);
                    Assert.Equal(0m, layer.RemainingValue);
                    Assert.Equal(0m, layer.AccumulatedAdjustment);
                    var deltas = await db.StockValuationFacts.Where(f =>
                        f.OriginalValuationFactId == originalReturnFactId && f.BaseQty == 0m).ToArrayAsync();
                    Assert.Equal(2, deltas.Length);
                    Assert.Equal(0m, deltas.Sum(f => f.SignedValue));
                    var reversal = await db.StockValuationFacts.SingleAsync(f =>
                        f.ReversesValuationFactId == originalReturnFactId);
                    Assert.Equal(FixedToday.Date, reversal.BusinessDate);
                    Assert.Equal("2026-09", reversal.PeriodKey);
                    if (!goodsReceipt && !fullReturn)
                    {
                        var error = await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ",
                            new DateTime(2026, 9, 1), new DateTime(2026, 9, 30), "tester",
                            CancellationToken.None);
                        Assert.Null(error);
                        var header = Assert.Single(db.ChangeTracker
                            .Entries<StockValuationPeriodSnapshotHdr>()).Entity;
                        var line = Assert.Single(header.Lines);
                        Assert.Equal(0m, line.AdjustmentValue);
                        Assert.Equal(16m, line.ClosingQty);
                        Assert.Equal(55m, line.ClosingValue);
                    }
                }
            }
            var reversedReceipt = await RollbackReceiptAsync();
            Assert.True(reversedReceipt.Succeeded, reversedReceipt.ErrorMessage);
            if (costChanges && !noteFirst)
            {
                var restored = Assert.Single((await inquirySameCost.SearchAsync(
                    new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
                Assert.True(restored.CogsResolved);
                Assert.Equal(fullReturn ? 0m : 9m, restored.Cogs);
                await using var db = await _factory.CreateDbContextAsync();
                var layer = await db.StockFifoLayers.SingleAsync(l => l.OriginValuationFactId == originalReturnFactId);
                Assert.Equal(0m, layer.AccumulatedAdjustment);
                Assert.Equal(fullReturn ? 12m : 3m, layer.RemainingValue);
            }
            if (costChanges && !noteFirst)
            {
                var repostedReceipt = await PostReceiptAsync();
                Assert.True(repostedReceipt.Succeeded, repostedReceipt.ErrorMessage);
                var repricedAgain = Assert.Single((await inquirySameCost.SearchAsync(
                    new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
                Assert.True(repricedAgain.CogsResolved);
                Assert.Equal(fullReturn ? 0m : 30m, repricedAgain.Cogs);
                var reversedAgain = await RollbackReceiptAsync();
                Assert.True(reversedAgain.Succeeded, reversedAgain.ErrorMessage);
            }
            if (costChanges && noteFirst)
            {
                var repostDraft = await note.GetAsync(savedNote.DocNo!);
                var reposted = await note.PostAsync([new SaCdnKeyedRequest
                {
                    DocNo = savedNote.DocNo!, RowVersion = repostDraft.Document!.RowVersion
                }]);
                Assert.True(reposted.Succeeded, reposted.ErrorMessage);
                var profitAgain = Assert.Single((await inquirySameCost.SearchAsync(
                    new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
                Assert.True(profitAgain.CogsResolved);
                Assert.Equal(fullReturn ? 0m : 9m, profitAgain.Cogs);
                await ReverseNoteAsync();
            }
            if (!noteFirst)
                await ReverseNoteAsync();
            var sameCostDraft = await note.GetAsync(savedNote.DocNo!);
            var sameCostDeleted = await note.DeleteAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = sameCostDraft.Document!.RowVersion
            }]);
            Assert.True(sameCostDeleted.Succeeded, sameCostDeleted.ErrorMessage);
            if (fullReturn && corruptReturn && noteFirst)
            {
                await using (var corrupt = await _factory.CreateDbContextAsync())
                    await corrupt.StockValuationFacts.Where(f =>
                            f.OriginalValuationFactId == originalReturnFactId
                            && f.BaseQty == 0m && f.Direction == 1)
                        .ExecuteUpdateAsync(update => update.SetProperty(f => f.CostAmount, 29m));
                var rejectedInvoice = await invoice.RollbackAsync([savedInvoice.InvNo!]);
                Assert.False(rejectedInvoice.Succeeded);
                await using var unchangedInvoice = await _factory.CreateDbContextAsync();
                Assert.Equal(11m, (await unchangedInvoice.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(33m, (await unchangedInvoice.StockCostStates.SingleAsync()).InventoryValue);
                return;
            }
            var reversedInvoice = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(reversedInvoice.Succeeded, reversedInvoice.ErrorMessage);
            await using var finalSameCost = await _factory.CreateDbContextAsync();
            Assert.Equal(15m, (await finalSameCost.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(45m, (await finalSameCost.StockCostStates.SingleAsync()).InventoryValue);
            if (goodsReceipt)
                Assert.Equal(0m, (await finalSameCost.PoOrderDetails.SingleAsync()).RecvQty);
            return;
        }
        if (changedSale && !noteBefore)
        {
            var inquirySplit = new SalesGrossProfitInquiryService(_factory, tenant);
            var repriced = Assert.Single((await inquirySplit.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
            Assert.True(repriced.CogsResolved);
            Assert.Equal(23m, repriced.Cogs);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(17m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(85m, (await db.StockCostStates.SingleAsync()).InventoryValue);
                var allocation = await db.SalesReturnCostAllocations.SingleAsync(a =>
                    a.ReversesAllocationId == null
                    && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id));
                Assert.Equal(1m, allocation.ReturnedBaseQty);
                Assert.Equal(3m, allocation.ReturnedCostAmount);
            }
            async Task ReverseSplitNoteAsync()
            {
                var current = await note.GetAsync(savedNote.DocNo!);
                var result = await note.RollbackAsync([new SaCdnKeyedRequest
                {
                    DocNo = savedNote.DocNo!, RowVersion = current.Document!.RowVersion
                }]);
                Assert.True(result.Succeeded, result.ErrorMessage);
            }
            if (noteFirst)
                await ReverseSplitNoteAsync();
            var removed = await RollbackReceiptAsync();
            Assert.True(removed.Succeeded, removed.ErrorMessage);
            if (!noteFirst)
            {
                var restored = Assert.Single((await inquirySplit.SearchAsync(
                    new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
                Assert.True(restored.CogsResolved);
                Assert.Equal(11m, restored.Cogs);
                await ReverseSplitNoteAsync();
            }
            var splitDraft = await note.GetAsync(savedNote.DocNo!);
            var deletedSplit = await note.DeleteAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = splitDraft.Document!.RowVersion
            }]);
            Assert.True(deletedSplit.Succeeded, deletedSplit.ErrorMessage);
            var reversedSplitInvoice = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(reversedSplitInvoice.Succeeded, reversedSplitInvoice.ErrorMessage);
            await using var finalSplit = await _factory.CreateDbContextAsync();
            Assert.Equal(15m, (await finalSplit.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(58m, (await finalSplit.StockCostStates.SingleAsync()).InventoryValue);
            if (goodsReceipt)
                Assert.Equal(0m, (await finalSplit.PoOrderDetails.SingleAsync()).RecvQty);
            return;
        }
        if (changedSale && noteBefore)
        {
            var inquiryChanged = new SalesGrossProfitInquiryService(_factory, tenant);
            var noReturn = Assert.Single((await inquiryChanged.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
            Assert.True(noReturn.CogsResolved);
            Assert.Equal(26m, noReturn.Cogs);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(16m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(82m, (await db.StockCostStates.SingleAsync()).InventoryValue);
            }

            if (noteFirst)
            {
                await using (var corrupt = await _factory.CreateDbContextAsync())
                    await corrupt.SalesReturnCostAllocations.Where(a =>
                            a.ReversesAllocationId != null && a.ReturnedBaseQty == 1m)
                        .ExecuteUpdateAsync(update => update
                            .SetProperty(a => a.ReturnedBaseQty, 0m)
                            .SetProperty(a => a.ReturnedCostAmount, 0m));
                var stale = Assert.Single((await inquiryChanged.SearchAsync(
                    new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
                Assert.False(stale.CogsResolved);
                await using (var repair = await _factory.CreateDbContextAsync())
                    await repair.SalesReturnCostAllocations.Where(a =>
                            a.ReversesAllocationId != null && a.ReturnedBaseQty == 0m)
                        .ExecuteUpdateAsync(update => update
                            .SetProperty(a => a.ReturnedBaseQty, 1m)
                            .SetProperty(a => a.ReturnedCostAmount, 4m));
                await using (var corrupt = await _factory.CreateDbContextAsync())
                {
                    if (goodsReceipt)
                        await corrupt.StockFifoLayers.Where(l =>
                                l.SourceDocumentType == IvTrxTypes.CustomerReturn)
                            .ExecuteUpdateAsync(update => update.SetProperty(l => l.RemainingValue, 1m));
                    else
                        await corrupt.IvTrxHistories.Where(h => h.TrxType == IvTrxTypes.CustomerReturn
                                && h.EntryRole == "REVERSAL")
                            .ExecuteUpdateAsync(update => update.SetProperty(h => h.FrStdQty, 4m));
                }
                var badDraft = await note.GetAsync(savedNote.DocNo!);
                var rejected = await note.PostAsync([new SaCdnKeyedRequest
                {
                    DocNo = savedNote.DocNo!, RowVersion = badDraft.Document!.RowVersion
                }]);
                Assert.False(rejected.Succeeded);
                await using var unchanged = await _factory.CreateDbContextAsync();
                Assert.Equal(16m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(82m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
                return;
            }

            var draftNote = await note.GetAsync(savedNote.DocNo!);
            var repostedNote = await note.PostAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = draftNote.Document!.RowVersion
            }]);
            Assert.True(repostedNote.Succeeded, repostedNote.ErrorMessage);
            var correctedReturn = Assert.Single((await inquiryChanged.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
            Assert.True(correctedReturn.CogsResolved);
            Assert.Equal(10m, correctedReturn.Cogs);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(19m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(98m, (await db.StockCostStates.SingleAsync()).InventoryValue);
                var live = await db.SalesReturnCostAllocations.Where(a =>
                    a.ReversesAllocationId == null
                    && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id))
                    .ToArrayAsync();
                Assert.Equal(2, live.Length);
                Assert.Equal(16m, live.Sum(a => a.ReturnedCostAmount));
            }
            var rolledBackReceipt = await RollbackReceiptAsync();
            Assert.True(rolledBackReceipt.Succeeded, rolledBackReceipt.ErrorMessage);
            var restoredAfterReceipt = Assert.Single((await inquiryChanged.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
            Assert.True(restoredAfterReceipt.CogsResolved);
            Assert.Equal(4m, restoredAfterReceipt.Cogs);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(14m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(54m, (await db.StockCostStates.SingleAsync()).InventoryValue);
                Assert.Equal(IvBatchStatuses.New, (await db.IvTrxBatches
                    .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
            }

            var postedAgain = await note.GetAsync(savedNote.DocNo!);
            var rolledBackNote = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = postedAgain.Document!.RowVersion
            }]);
            Assert.True(rolledBackNote.Succeeded, rolledBackNote.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(11m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(44m, (await db.StockCostStates.SingleAsync()).InventoryValue);
                if (goodsReceipt)
                    Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            }

            var beforeFinalPost = await note.GetAsync(savedNote.DocNo!);
            var finalPost = await note.PostAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = beforeFinalPost.Document!.RowVersion
            }]);
            Assert.True(finalPost.Succeeded, finalPost.ErrorMessage);
            var restoredReturn = Assert.Single((await inquiryChanged.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
            Assert.True(restoredReturn.CogsResolved);
            Assert.Equal(4m, restoredReturn.Cogs);
            var finalPosted = await note.GetAsync(savedNote.DocNo!);
            var finalNoteRollback = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = finalPosted.Document!.RowVersion
            }]);
            Assert.True(finalNoteRollback.Succeeded, finalNoteRollback.ErrorMessage);
            var finalDraft = await note.GetAsync(savedNote.DocNo!);
            var finalDelete = await note.DeleteAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = finalDraft.Document!.RowVersion
            }]);
            Assert.True(finalDelete.Succeeded, finalDelete.ErrorMessage);
            var finalInvoiceRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(finalInvoiceRollback.Succeeded, finalInvoiceRollback.ErrorMessage);
            await using var finalRepriced = await _factory.CreateDbContextAsync();
            Assert.Equal(15m, (await finalRepriced.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(58m, (await finalRepriced.StockCostStates.SingleAsync()).InventoryValue);
            return;
        }
        if (noteBefore)
        {
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(16m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(83m, (await db.StockCostStates.SingleAsync()).InventoryValue);
            }
            var rolledBackReceipt = await RollbackReceiptAsync();
            Assert.True(rolledBackReceipt.Succeeded, rolledBackReceipt.ErrorMessage);
            var draftBefore = await note.GetAsync(savedNote.DocNo!);
            var deletedBefore = await note.DeleteAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = draftBefore.Document!.RowVersion
            }]);
            Assert.True(deletedBefore.Succeeded, deletedBefore.ErrorMessage);
            var rolledBackInvoice = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(rolledBackInvoice.Succeeded, rolledBackInvoice.ErrorMessage);
            await using var finalBefore = await _factory.CreateDbContextAsync();
            Assert.Equal(15m, (await finalBefore.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(45m, (await finalBefore.StockCostStates.SingleAsync()).InventoryValue);
            if (goodsReceipt)
                Assert.Equal(0m, (await finalBefore.PoOrderDetails.SingleAsync()).RecvQty);
            return;
        }
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
        var row = Assert.Single((await inquiry.SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
        Assert.True(row.CogsResolved);
        Assert.Equal(9m, row.Cogs);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(17m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(86m, (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(3m, (await db.SalesReturnCostAllocations.SingleAsync()).ReturnedCostAmount);
        }
        async Task RollbackNoteAsync()
        {
            var current = await note.GetAsync(savedNote.DocNo!);
            var result = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = current.Document!.RowVersion
            }]);
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        if (noteFirst)
            await RollbackNoteAsync();
        if (corruptReturn && noteFirst)
        {
            await using var corrupt = await _factory.CreateDbContextAsync();
            await corrupt.SalesReturnCostAllocations.Where(a => a.ReversesAllocationId != null)
                .ExecuteUpdateAsync(update => update.SetProperty(a => a.ReturnedCostAmount, 4m));
            var blocked = await RollbackReceiptAsync();
            Assert.False(blocked.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(16m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(83m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
            return;
        }
        var receiptRollback = await RollbackReceiptAsync();
        Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
        if (!noteFirst)
            await RollbackNoteAsync();
        var draft = await note.GetAsync(savedNote.DocNo!);
        var deleted = await note.DeleteAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = draft.Document!.RowVersion
        }]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        var invoiceRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
        Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(45m, (await final.StockCostStates.SingleAsync()).InventoryValue);
        if (goodsReceipt)
            Assert.Equal(0m, (await final.PoOrderDetails.SingleAsync()).RecvQty);
    }

    [Theory]
    [InlineData(false, false, false, false, false, false, false, false, false)]
    [InlineData(false, true, false, false, false, false, false, false, false)]
    [InlineData(true, false, false, false, false, false, false, false, false)]
    [InlineData(true, true, false, false, false, false, false, false, false)]
    [InlineData(false, false, true, false, false, false, false, false, false)]
    [InlineData(true, true, true, false, false, false, false, false, false)]
    [InlineData(false, false, false, true, false, false, false, false, false)]
    [InlineData(false, true, false, true, false, false, false, false, false)]
    [InlineData(true, true, false, true, false, false, false, false, false)]
    [InlineData(false, true, false, false, true, false, false, false, false)]
    [InlineData(true, false, false, false, true, false, false, false, false)]
    [InlineData(false, false, false, false, false, true, false, false, false)]
    [InlineData(true, true, false, false, false, true, false, false, false)]
    [InlineData(false, false, false, false, false, false, true, false, false)]
    [InlineData(false, true, false, false, false, false, true, false, false)]
    [InlineData(true, false, false, false, false, false, true, false, false)]
    [InlineData(true, true, false, false, false, false, true, false, false)]
    [InlineData(false, false, false, false, false, false, true, true, false)]
    [InlineData(false, true, false, false, false, false, true, true, false)]
    [InlineData(true, false, false, false, false, false, true, true, false)]
    [InlineData(true, true, false, false, false, false, true, true, false)]
    [InlineData(false, false, true, false, false, false, true, true, false)]
    [InlineData(true, true, true, false, false, false, true, true, false)]
    [InlineData(false, false, true, false, false, true, true, true, false)]
    [InlineData(false, true, false, false, true, false, true, true, false)]
    [InlineData(true, false, false, false, true, false, true, true, false)]
    [InlineData(false, true, false, false, true, false, true, false, false)]
    [InlineData(true, false, false, false, true, false, true, false, false)]
    [InlineData(false, false, false, false, false, false, false, false, true)]
    [InlineData(false, true, false, false, false, false, false, false, true)]
    [InlineData(true, false, false, false, false, false, false, false, true)]
    [InlineData(true, true, false, false, false, false, false, false, true)]
    public async Task Backdated_fifo_receipt_reprices_a_later_issue_using_returned_stock(
        bool goodsReceipt, bool receiptFirst, bool damageReversal, bool consumeAfterReplay,
        bool fullReturn, bool issueIsScrap, bool splitSale, bool returnSpansLayers,
        bool shortCandidate)
    {
        var returnAllSplits = returnSpansLayers && fullReturn;
        var wholeFirstSplit = splitSale && fullReturn && !returnSpansLayers;
        var balId = await SeedBalLocAsync(0m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m, StockCostMethods.Fifo);
            if (goodsReceipt)
            {
                db.PoOrders.Add(new PoOrder
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST",
                    PoRelNo = 1, PoDate = FixedToday.AddDays(-2), Status = "NEW",
                    VendCode = "SUP01", CurCode = "MYR", RowVersion = [1],
                    Details = [new PoOrderDetail
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST",
                        PoRelNo = 1, Line = 1, ICode = "A100", PoQty = 10m,
                        PoPurQty = 10m, PoUnitPrice = 10m, NetAmount = 100m,
                        PurchaseUom = "EA", StdUom = "EA", PackSz = 1m,
                        CurCode = "MYR", ToWarehouse = "MAIN"
                    }]
                });
                await db.SaveChangesAsync();
            }
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var misc = InventoryLedgerTestFixture.CreateMiscReceipt(
            _factory, FixedToday, enableBackdatedReplay: true);
        IvMiscReceiptSaveRequest Receipt(DateTime date, decimal quantity, decimal price) => new()
        {
            TrxDate = date, RefNo = "AUTO",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = quantity, UnitPrice = price, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        };
        var laterReceipt = await misc.SaveNewAsync(Receipt(FixedToday, splitSale ? 2m : 15m, 3m));
        Assert.True(laterReceipt.Succeeded, laterReceipt.ErrorMessage);
        var postedLater = await misc.PostAsync([laterReceipt.BatchNo]);
        Assert.True(postedLater.Succeeded, postedLater.ErrorMessage);
        if (splitSale)
        {
            var laterSecond = await misc.SaveNewAsync(Receipt(FixedToday, 13m, 4m));
            Assert.True(laterSecond.Succeeded, laterSecond.ErrorMessage);
            var postedSecond = await misc.PostAsync([laterSecond.BatchNo]);
            Assert.True(postedSecond.Succeeded, postedSecond.ErrorMessage);
        }
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true));
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        var postedInvoice = await invoice.PostAsync([savedInvoice.InvNo!]);
        Assert.True(postedInvoice.Succeeded, postedInvoice.ErrorMessage);
        var note = new SaCdnService(_factory, tenant, Access().Object,
            new FakeCdnDocumentNumberingService(), new RunningNumberService(),
            new FixedCurrentDateService(FixedToday), new SaCdnRepository(),
            new SaInvoiceRepository(), new IvStockPostingRepository(),
            new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            InventoryLedgerTestFixture.CreateInventoryPosting(_factory,
                enableBackdatedReplay: true), NullLogger<SaCdnService>.Instance);
        var savedNote = await note.SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN", DocDate = FixedToday, CustCode = "CUST01", Currency = "MYR",
            InvNo = savedInvoice.InvNo, SalesmanCode = "SM1", ReturnStock = true,
            Lines = [new SaCdnLineRequest
            {
                ICode = "A100", Qty = returnAllSplits ? 4m : returnSpansLayers || shortCandidate ? 3m
                    : wholeFirstSplit ? 2m : fullReturn ? 4m : 1m,
                UnitPrice = 10m, SourceInvLine = 1,
                FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(savedNote.Succeeded, savedNote.ErrorMessage);
        var postedNote = await note.PostAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = savedNote.Document!.RowVersion
        }]);
        Assert.True(postedNote.Succeeded, postedNote.ErrorMessage);
        IvMiscIssueService? issue = null;
        IvScrapService? scrap = null;
        int issueBatchNo;
        if (issueIsScrap)
        {
            scrap = InventoryLedgerTestFixture.CreateScrap(
                _factory, FixedToday, enableBackdatedReplay: true);
            var saved = await scrap.SaveNewAsync(new IvScrapSaveRequest
            {
                TrxDate = FixedToday,
                Lines = [new IvScrapLineRequest
                {
                    FromBalLocId = balId, ICode = "A100", FrWarehouse = "MAIN",
                    FrLocation = "BIN1", FrLotNo = string.Empty,
                    Quantity = wholeFirstSplit ? 13m : fullReturn ? 15m : 12m,
                    Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m,
                    Reason = IvScrapReasons.Damaged
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            issueBatchNo = saved.BatchNo;
            var postedScrap = await scrap.PostAsync([issueBatchNo]);
            Assert.True(postedScrap.Succeeded, postedScrap.ErrorMessage);
        }
        else
        {
            issue = InventoryLedgerTestFixture.CreateMiscIssue(
                _factory, FixedToday, enableBackdatedReplay: true);
            var saved = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = balId, ICode = "A100", FrWarehouse = "MAIN",
                    FrLocation = "BIN1", FrLotNo = string.Empty,
                    Quantity = wholeFirstSplit ? 13m : fullReturn ? 15m : 12m,
                    Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            issueBatchNo = saved.BatchNo;
            var postedIssue = await issue.PostAsync([issueBatchNo]);
            Assert.True(postedIssue.Succeeded, postedIssue.ErrorMessage);
        }
        long returnFactId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var allocations = await db.SalesReturnCostAllocations.ToArrayAsync();
            Assert.Equal(returnSpansLayers ? 2 : 1, allocations.Length);
            returnFactId = allocations[0].ReturnValuationFactId!.Value;
            Assert.All(allocations, a => Assert.Equal(returnFactId, a.ReturnValuationFactId));
            var layer = await db.StockFifoLayers.SingleAsync(l => l.OriginValuationFactId == returnFactId);
            Assert.Equal(!returnAllSplits && (returnSpansLayers || shortCandidate) ? 2m : 0m, layer.RemainingQty);
            Assert.True(await db.StockFifoLayerConsumptions.AnyAsync(c => c.FifoLayerId == layer.Id));
            Assert.Equal(returnAllSplits ? 0m : returnSpansLayers ? 6.666667m : shortCandidate ? 6m : 0m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
        }
        IvGoodsReceiptService? goods = null;
        int receiptBatchNo;
        if (goodsReceipt)
        {
            goods = new IvGoodsReceiptService(_factory, tenant, Access().Object,
                new RunningNumberService(), new FixedCurrentDateService(FixedToday),
                new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
                new IvStockTransactionRepository(), new IvStockPostingRepository(),
                InventoryLedgerTestFixture.CreateInventoryPosting(_factory,
                    enableBackdatedReplay: true), NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
            var saved = await goods.SaveNewAsync(new IvGoodsReceiptSaveRequest
            {
                TrxType = IvTrxTypes.GoodsReceive, TrxDate = FixedToday.AddDays(-1),
                Lines = [new IvGoodsReceiptLineRequest
                {
                    PoNo = "PO-TEST", PoRelNo = 1, PoLineNo = 1,
                    ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = shortCandidate ? 2m : 5m
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            receiptBatchNo = saved.BatchNo;
        }
        else
        {
            var saved = await misc.SaveNewAsync(Receipt(FixedToday.AddDays(-1), shortCandidate ? 2m : 5m, 10m));
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            receiptBatchNo = saved.BatchNo;
        }
        async Task<(bool Succeeded, string? ErrorMessage)> PostReceiptAsync()
        {
            if (goods is not null)
            {
                var result = await goods.PostAsync([receiptBatchNo]);
                return (result.Succeeded, result.ErrorMessage);
            }
            var resultMr = await misc.PostAsync([receiptBatchNo]);
            return (resultMr.Succeeded, resultMr.ErrorMessage);
        }
        async Task<(bool Succeeded, string? ErrorMessage)> RollbackReceiptAsync()
        {
            if (goods is not null)
            {
                var result = await goods.RollbackAsync([receiptBatchNo]);
                return (result.Succeeded, result.ErrorMessage);
            }
            var resultMr = await misc.RollbackAsync([receiptBatchNo]);
            return (resultMr.Succeeded, resultMr.ErrorMessage);
        }
        async Task AssertIssueCostAsync(decimal expected)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var history = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == issueBatchNo && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(expected, active.Sum(f => f.CostAmount));
        }
        var posted = await PostReceiptAsync();
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await AssertIssueCostAsync(returnAllSplits ? 64m : shortCandidate ? 36m : wholeFirstSplit ? 56m : splitSale || fullReturn ? 52m : 43m);
        var gp = Assert.Single((await new SalesGrossProfitInquiryService(_factory, tenant).SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
        Assert.True(gp.CogsResolved);
        Assert.Equal(returnAllSplits ? 0m : returnSpansLayers ? 10m : shortCandidate ? 3m : wholeFirstSplit ? 20m : fullReturn ? 0m : 30m, gp.Cogs);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(returnAllSplits ? 5m : returnSpansLayers ? 7m : shortCandidate ? 4m : 5m,
                (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(returnAllSplits ? 44m : returnSpansLayers ? 46m : shortCandidate ? 26m
                    : wholeFirstSplit ? 32m : splitSale ? 26m : fullReturn ? 43m : 22m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
            var layer = await db.StockFifoLayers.SingleAsync(l => l.OriginValuationFactId == returnFactId);
            Assert.Equal(returnAllSplits ? 4m : returnSpansLayers || shortCandidate ? 3m : wholeFirstSplit ? 2m : fullReturn ? 4m : 1m, layer.RemainingQty);
            Assert.Equal(returnAllSplits ? 40m : returnSpansLayers ? 30m : shortCandidate ? 23m : wholeFirstSplit ? 20m : fullReturn ? 40m : 10m, layer.RemainingValue);
            Assert.Equal(returnAllSplits ? 26m : returnSpansLayers ? 20m : shortCandidate ? 14m : wholeFirstSplit ? 14m : fullReturn ? 28m : 7m, layer.AccumulatedAdjustment);
        }
        IvMiscIssueService? secondIssue = null;
        int secondIssueBatchNo = 0, secondReceiptBatchNo = 0;
        if (consumeAfterReplay)
        {
            var secondReceipt = await misc.SaveNewAsync(Receipt(FixedToday, 5m, 3m));
            Assert.True(secondReceipt.Succeeded, secondReceipt.ErrorMessage);
            secondReceiptBatchNo = secondReceipt.BatchNo;
            var postedSecondReceipt = await misc.PostAsync([secondReceiptBatchNo]);
            Assert.True(postedSecondReceipt.Succeeded, postedSecondReceipt.ErrorMessage);
            secondIssue = InventoryLedgerTestFixture.CreateMiscIssue(
                _factory, FixedToday, enableBackdatedReplay: true);
            var savedSecondIssue = await secondIssue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = balId, ICode = "A100", FrWarehouse = "MAIN",
                    FrLocation = "BIN1", FrLotNo = string.Empty, Quantity = 5m,
                    Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
                }]
            });
            Assert.True(savedSecondIssue.Succeeded, savedSecondIssue.ErrorMessage);
            secondIssueBatchNo = savedSecondIssue.BatchNo;
            var postedSecondIssue = await secondIssue.PostAsync([secondIssueBatchNo]);
            Assert.True(postedSecondIssue.Succeeded, postedSecondIssue.ErrorMessage);
            await using var consumed = await _factory.CreateDbContextAsync();
            var layer = await consumed.StockFifoLayers.SingleAsync(l => l.OriginValuationFactId == returnFactId);
            Assert.Equal(0m, layer.RemainingQty);
            Assert.Equal(7m, layer.AccumulatedAdjustment);
            Assert.Equal(15m, (await consumed.StockCostStates.SingleAsync()).InventoryValue);
            var error = await StockValuationSnapshotBuilder.AppendAsync(consumed, "DEMO", "HQ",
                new DateTime(2026, 9, 1), new DateTime(2026, 9, 30), "tester",
                CancellationToken.None);
            Assert.Null(error);
            var snapshot = Assert.Single(consumed.ChangeTracker
                .Entries<StockValuationPeriodSnapshotHdr>()).Entity;
            var snapshotLine = Assert.Single(snapshot.Lines);
            Assert.Equal(7m, snapshotLine.AdjustmentValue);
            Assert.Equal(5m, snapshotLine.ClosingQty);
            Assert.Equal(15m, snapshotLine.ClosingValue);
        }
        async Task UndoSecondIssueAndReceiptAsync()
        {
            if (secondIssue is null)
                return;
            var reversedSecondIssue = await secondIssue.RollbackAsync([secondIssueBatchNo]);
            Assert.True(reversedSecondIssue.Succeeded, reversedSecondIssue.ErrorMessage);
            var reversedSecondReceipt = await misc.RollbackAsync([secondReceiptBatchNo]);
            Assert.True(reversedSecondReceipt.Succeeded, reversedSecondReceipt.ErrorMessage);
        }
        var noteReversed = false;
        if (receiptFirst)
        {
            var removed = await RollbackReceiptAsync();
            Assert.True(removed.Succeeded, removed.ErrorMessage);
            await AssertIssueCostAsync(returnAllSplits ? 58m : returnSpansLayers ? 47.333333m : wholeFirstSplit ? 50m
                : splitSale ? 47m : fullReturn ? 45m : 36m);
            if (returnSpansLayers || shortCandidate)
            {
                var repostedReceipt = await PostReceiptAsync();
                Assert.True(repostedReceipt.Succeeded, repostedReceipt.ErrorMessage);
                var rereversedReceipt = await RollbackReceiptAsync();
                Assert.True(rereversedReceipt.Succeeded, rereversedReceipt.ErrorMessage);
                await AssertIssueCostAsync(returnAllSplits ? 58m : returnSpansLayers ? 47.333333m : 36m);
            }
            if (secondIssue is not null)
            {
                await using (var db = await _factory.CreateDbContextAsync())
                {
                    var history = await db.IvTrxHistories.SingleAsync(h =>
                        h.BatchNo == secondIssueBatchNo && h.EntryRole == "ORIGINAL");
                    var active = (await StockReplayValuationGenerationResolver.ResolveAsync(
                        db, "DEMO", "HQ", [history]))[history.Id];
                    Assert.Equal(15m, active.Sum(f => f.CostAmount));
                }
                await UndoSecondIssueAndReceiptAsync();
            }
            var consumedNote = await note.GetAsync(savedNote.DocNo!);
            var blockedNote = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = consumedNote.Document!.RowVersion
            }]);
            Assert.False(blockedNote.Succeeded);
        }
        else if (!damageReversal)
        {
            if (secondIssue is not null)
            {
                var consumedNote = await note.GetAsync(savedNote.DocNo!);
                var blockedNote = await note.RollbackAsync([new SaCdnKeyedRequest
                {
                    DocNo = savedNote.DocNo!, RowVersion = consumedNote.Document!.RowVersion
                }]);
                Assert.False(blockedNote.Succeeded);
                await UndoSecondIssueAndReceiptAsync();
            }
            var activeNote = await note.GetAsync(savedNote.DocNo!);
            var removedNote = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = activeNote.Document!.RowVersion
            }]);
            Assert.True(removedNote.Succeeded, removedNote.ErrorMessage);
            noteReversed = true;
            await AssertIssueCostAsync(returnAllSplits ? 64m : shortCandidate ? 36m : wholeFirstSplit ? 56m : splitSale || fullReturn ? 52m : 43m);
            await using (var afterNote = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(returnAllSplits ? 1m : shortCandidate ? 1m : wholeFirstSplit ? 3m : fullReturn ? 1m : 4m,
                    (await afterNote.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(returnAllSplits ? 4m : shortCandidate ? 3m : wholeFirstSplit ? 12m : splitSale ? 16m : fullReturn ? 3m : 12m,
                    (await afterNote.StockCostStates.SingleAsync()).InventoryValue);
            }
            var insufficient = await RollbackReceiptAsync();
            Assert.False(insufficient.Succeeded);
        }
        if (scrap is not null)
        {
            var reversedScrap = await scrap.RollbackAsync([issueBatchNo]);
            Assert.True(reversedScrap.Succeeded, reversedScrap.ErrorMessage);
        }
        else
        {
            var reversedIssue = await issue!.RollbackAsync([issueBatchNo]);
            Assert.True(reversedIssue.Succeeded, reversedIssue.ErrorMessage);
        }
        if (damageReversal)
        {
            await using (var corrupt = await _factory.CreateDbContextAsync())
            {
                int changed;
                if (returnSpansLayers && issueIsScrap)
                {
                    var reversalId = await corrupt.StockValuationFacts.Where(f =>
                            f.MovementCode == "SALE_OUT" && f.ReversesValuationFactId != null
                            && f.CostAmount == 8m).Select(f => f.Id).FirstAsync();
                    changed = await corrupt.StockValuationFacts.Where(f => f.Id == reversalId)
                        .ExecuteUpdateAsync(update => update.SetProperty(f => f.CostAmount, 9m));
                }
                else if (returnSpansLayers || shortCandidate)
                    changed = await corrupt.SalesReturnCostAllocations.Where(a =>
                            a.ReturnValuationFactId == returnFactId && a.ReversesAllocationId != null)
                        .ExecuteUpdateAsync(update => update.SetProperty(a => a.ReturnedCostAmount, 999m));
                else
                {
                    var layer = await corrupt.StockFifoLayers.SingleAsync(l => l.OriginValuationFactId == returnFactId);
                    changed = await corrupt.StockFifoLayerConsumptions.Where(c =>
                            c.FifoLayerId == layer.Id && c.ReversesConsumptionId != null)
                        .ExecuteUpdateAsync(update => update.SetProperty(c => c.ConsumedValue, 4m));
                }
                Assert.True(changed > 0);
            }
            var noteCurrent = await note.GetAsync(savedNote.DocNo!);
            var rejected = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = noteCurrent.Document!.RowVersion
            }]);
            Assert.False(rejected.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(returnSpansLayers ? receiptFirst ? 14m : 19m : receiptFirst ? 12m : 17m,
                (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(returnSpansLayers ? receiptFirst ? 54m : 98m : receiptFirst ? 36m : 65m,
                (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            return;
        }
        if (!noteReversed)
        {
            var noteCurrent = await note.GetAsync(savedNote.DocNo!);
            var reversedNote = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = noteCurrent.Document!.RowVersion
            }]);
            Assert.True(reversedNote.Succeeded, reversedNote.ErrorMessage);
        }
        if (!receiptFirst)
        {
            var removed = await RollbackReceiptAsync();
            Assert.True(removed.Succeeded, removed.ErrorMessage);
        }
        var draftNote = await note.GetAsync(savedNote.DocNo!);
        var repostedNote = await note.PostAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = draftNote.Document!.RowVersion
        }]);
        Assert.True(repostedNote.Succeeded, repostedNote.ErrorMessage);
        var restoredProfit = Assert.Single((await new SalesGrossProfitInquiryService(_factory, tenant).SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
        Assert.True(restoredProfit.CogsResolved);
        Assert.Equal(returnAllSplits ? 0m : returnSpansLayers ? 4m : shortCandidate ? 3m
            : wholeFirstSplit ? 8m : splitSale ? 11m : fullReturn ? 0m : 9m, restoredProfit.Cogs);
        var repostedCurrent = await note.GetAsync(savedNote.DocNo!);
        var rereversed = await note.RollbackAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = repostedCurrent.Document!.RowVersion
        }]);
        Assert.True(rereversed.Succeeded, rereversed.ErrorMessage);
        draftNote = await note.GetAsync(savedNote.DocNo!);
        var deleted = await note.DeleteAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = draftNote.Document!.RowVersion
        }]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        var reversedInvoice = await invoice.RollbackAsync([savedInvoice.InvNo!]);
        Assert.True(reversedInvoice.Succeeded, reversedInvoice.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(splitSale ? 58m : 45m, (await final.StockCostStates.SingleAsync()).InventoryValue);
        if (goodsReceipt)
            Assert.Equal(0m, (await final.PoOrderDetails.SingleAsync()).RecvQty);
    }

    [Fact]
    public async Task Backdated_fifo_receipt_can_be_removed_after_its_only_later_sale_is_reversed()
    {
        var balId = await SeedBalLocAsync(15m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, "A100",
                [new FifoLayerSeed(15m, 3m, FixedToday.AddDays(-5))]);
        }
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true));
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        var postedInvoice = await invoice.PostAsync([savedInvoice.InvNo!]);
        Assert.True(postedInvoice.Succeeded, postedInvoice.ErrorMessage);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(
            _factory, FixedToday, enableBackdatedReplay: true);
        var historical = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1), RefNo = "AUTO",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = 5m, UnitPrice = 10m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(historical.Succeeded, historical.ErrorMessage);
        var posted = await receipt.PostAsync([historical.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var invoiceRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
        Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        var receiptRollback = await receipt.RollbackAsync([historical.BatchNo]);
        Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(45m, (await final.StockCostStates.SingleAsync()).InventoryValue);
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, true, 0)]
    [InlineData(false, false, 1)]
    [InlineData(false, false, 2)]
    [InlineData(false, false, 3)]
    [InlineData(false, false, 4)]
    [InlineData(false, false, 5)]
    public async Task Backdated_fifo_receipt_reprices_direct_invoice_and_rolls_back(
        bool rollbackInvoiceFirst, bool splitChanges, int dependency)
    {
        var balId = await SeedBalLocAsync(splitChanges ? 0m : 2m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            if (splitChanges)
                await InventoryLedgerTestFixture.SeedCostStateAsync(
                    db, "A100", 0m, 0m, StockCostMethods.Fifo);
            else
                await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, "A100",
                    [new FifoLayerSeed(2m, 3m, FixedToday.AddDays(-5))]);
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(
            _factory, FixedToday, enableBackdatedReplay: dependency != 5);
        IvMiscReceiptSaveRequest ReceiptRequest(DateTime date, decimal qty, decimal price) => new()
        {
            TrxDate = date, RefNo = "AUTO",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = qty, UnitPrice = price, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        };
        var laterReceipt = await receipt.SaveNewAsync(
            ReceiptRequest(FixedToday, splitChanges ? 15m : 13m, 4m));
        Assert.True(laterReceipt.Succeeded, laterReceipt.ErrorMessage);
        var laterPost = await receipt.PostAsync([laterReceipt.BatchNo]);
        Assert.True(laterPost.Succeeded, laterPost.ErrorMessage);
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true));
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        var postedInvoice = await invoice.PostAsync([savedInvoice.InvNo!]);
        Assert.True(postedInvoice.Succeeded, postedInvoice.ErrorMessage);
        var inquiry = new SalesGrossProfitInquiryService(
            _factory, InventoryTenantTestHelper.CreateTenantContext());
        var before = Assert.Single((await inquiry.SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
        Assert.Equal(splitChanges ? 16m : 14m, before.Cogs);

        async Task AddCreditNoteAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            db.SaCdns.Add(new SaCdn
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = "CN-TEST",
                DocDate = FixedToday, Status = CdnStatuses.Posted,
                Type = CdnTypes.CreditNote, CustCode = "CUST01", InvNo = savedInvoice.InvNo
            });
            await db.SaveChangesAsync();
        }
        async Task AddReturnAllocationAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var history = await db.IvTrxHistories.SingleAsync(h =>
                h.TrxType == IvTrxTypes.SalesOut && h.EntryRole == "ORIGINAL");
            var fact = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [history]))[history.Id].First();
            db.SalesReturnCostAllocations.Add(new SalesReturnCostAllocation
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ReturnDocumentType = "SA_CDN",
                ReturnDocumentNo = "CN-TEST", ReturnDocumentLine = 1,
                OriginalValuationFactId = fact.Id, OriginalOwnerType = "SA_INVOICE",
                OriginalOwnerDocumentNo = savedInvoice.InvNo!, OriginalOwnerDocumentLine = "1",
                ReturnedBaseQty = 1m, ReturnedCostAmount = 3m,
                StockPostingId = fact.StockPostingId, CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }

        var historical = await receipt.SaveNewAsync(ReceiptRequest(
            FixedToday.AddDays(-1), splitChanges ? 2m : 5m, 10m));
        Assert.True(historical.Succeeded, historical.ErrorMessage);
        if (dependency == 1)
            await AddCreditNoteAsync();
        if (dependency == 2)
            await AddReturnAllocationAsync();
        var posted = await receipt.PostAsync([historical.BatchNo]);
        if (dependency is 1 or 2 or 5)
        {
            Assert.False(posted.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(11m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(44m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == historical.BatchNo)).BatchStatus);
            return;
        }
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var repriced = Assert.Single((await inquiry.SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
        Assert.True(repriced.CogsResolved);
        Assert.Equal(splitChanges ? 28m : 26m, repriced.Cogs);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(splitChanges ? 13m : 16m,
                (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(splitChanges ? 52m : 82m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
        }
        if (dependency is 3 or 4)
        {
            if (dependency == 3)
                await AddCreditNoteAsync();
            else
                await AddReturnAllocationAsync();
            var blocked = await receipt.RollbackAsync([historical.BatchNo]);
            Assert.False(blocked.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(16m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(82m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == historical.BatchNo)).BatchStatus);
            return;
        }
        if (rollbackInvoiceFirst)
        {
            var invoiceRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        }
        var receiptRollback = await receipt.RollbackAsync([historical.BatchNo]);
        Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
        if (!rollbackInvoiceFirst)
        {
            var restored = Assert.Single((await inquiry.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
            Assert.Equal(splitChanges ? 16m : 14m, restored.Cogs);
            var invoiceRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        }
        long laterFactId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var original = await db.StockValuationFacts.AsNoTracking().SingleAsync(f =>
                f.InventoryHistory!.BatchNo == laterReceipt.BatchNo
                && f.Direction == 1 && f.ReversesValuationFactId == null);
            Assert.Equal(splitChanges ? 60m : 52m, original.TransactionCostAmount);
            Assert.Equal(1m, original.ExchangeRate);
            laterFactId = original.Id;
        }
        var laterRollback = await receipt.RollbackAsync([laterReceipt.BatchNo]);
        Assert.True(laterRollback.Succeeded, laterRollback.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        var laterReversal = await final.StockValuationFacts.AsNoTracking()
            .SingleAsync(f => f.ReversesValuationFactId == laterFactId);
        Assert.Equal(splitChanges ? 60m : 52m, laterReversal.TransactionCostAmount);
        Assert.Equal(1m, laterReversal.ExchangeRate);
        Assert.Equal(splitChanges ? 0m : 2m,
            (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(splitChanges ? 0m : 6m,
            (await final.StockCostStates.SingleAsync()).InventoryValue);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(false, 4)]
    [InlineData(false, 5)]
    public async Task Backdated_standard_receipt_before_direct_invoice_can_be_rolled_back(
        bool rollbackInvoiceFirst, int dependency)
    {
        var balId = await SeedBalLocAsync(15m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 6.5m);
            await InventoryLedgerTestFixture.SeedCostStateAsync(
                db, "A100", 15m, 6.5m, StockCostMethods.Standard);
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true));
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        var postedInvoice = await invoice.PostAsync([savedInvoice.InvNo!]);
        Assert.True(postedInvoice.Succeeded, postedInvoice.ErrorMessage);
        async Task AddCreditNoteAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            db.SaCdns.Add(new SaCdn
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = "CN-TEST",
                DocDate = FixedToday, Status = CdnStatuses.Posted,
                Type = CdnTypes.CreditNote, CustCode = "CUST01", InvNo = savedInvoice.InvNo
            });
            await db.SaveChangesAsync();
        }
        async Task AddReturnAllocationAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var history = await db.IvTrxHistories.SingleAsync(h =>
                h.TrxType == IvTrxTypes.SalesOut && h.EntryRole == "ORIGINAL");
            var fact = Assert.Single((await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [history]))[history.Id]);
            db.SalesReturnCostAllocations.Add(new SalesReturnCostAllocation
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ReturnDocumentType = "SA_CDN",
                ReturnDocumentNo = "CN-TEST", ReturnDocumentLine = 1,
                OriginalValuationFactId = fact.Id, OriginalOwnerType = "SA_INVOICE",
                OriginalOwnerDocumentNo = savedInvoice.InvNo!, OriginalOwnerDocumentLine = "1",
                ReturnedBaseQty = 1m, ReturnedCostAmount = 6.5m,
                StockPostingId = fact.StockPostingId, CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(
            _factory, FixedToday, enableBackdatedReplay: dependency != 3);
        var savedReceipt = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1), RefNo = "AUTO",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = 5m, UnitPrice = 10m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(savedReceipt.Succeeded, savedReceipt.ErrorMessage);
        if (dependency == 1)
            await AddCreditNoteAsync();
        if (dependency == 2)
            await AddReturnAllocationAsync();
        if (dependency == 4)
        {
            await using var db = await _factory.CreateDbContextAsync();
            (await db.SaInvoiceDetails.SingleAsync()).StdQty = 5m;
            await db.SaveChangesAsync();
        }
        var postedReceipt = await receipt.PostAsync([savedReceipt.BatchNo]);
        if (dependency is 1 or 2 or 3 or 4)
        {
            Assert.False(postedReceipt.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(11m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(71.5m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
            return;
        }
        Assert.True(postedReceipt.Succeeded, postedReceipt.ErrorMessage);
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
        var row = Assert.Single((await inquiry.SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
        Assert.True(row.CogsResolved);
        Assert.Equal(26m, row.Cogs);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(16m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(104m, (await db.StockCostStates.SingleAsync()).InventoryValue);
        }
        if (dependency == 5)
        {
            await AddCreditNoteAsync();
            var blocked = await receipt.RollbackAsync([savedReceipt.BatchNo]);
            Assert.False(blocked.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(16m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(104m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
            return;
        }
        if (rollbackInvoiceFirst)
        {
            var rollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        }
        var receiptRollback = await receipt.RollbackAsync([savedReceipt.BatchNo]);
        Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
        if (!rollbackInvoiceFirst)
        {
            var rollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        }
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(97.5m, (await final.StockCostStates.SingleAsync()).InventoryValue);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(false, 4)]
    [InlineData(false, 5)]
    [InlineData(false, 6)]
    [InlineData(false, 7)]
    public Task Backdated_wac_receipt_reprices_direct_invoice_and_rolls_back_safely(
        bool rollbackInvoiceFirst, int dependencyStage) =>
        ExerciseBackdatedWacReceiptBeforeInvoiceAsync(rollbackInvoiceFirst, dependencyStage, receiptShape: 0);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(0, 3)]
    [InlineData(0, 4)]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public Task Backdated_multiline_wac_receipt_reprices_direct_invoice_and_rolls_back_safely(
        int dependencyStage, int receiptShape) =>
        ExerciseBackdatedWacReceiptBeforeInvoiceAsync(false, dependencyStage, receiptShape);

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 0)]
    [InlineData(4, 0)]
    [InlineData(1, 8)]
    [InlineData(2, 8)]
    public Task Backdated_multiline_wac_receipt_rolls_back_after_invoice(int receiptShape, int dependencyStage) =>
        ExerciseBackdatedWacReceiptBeforeInvoiceAsync(true, dependencyStage, receiptShape);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public Task Backdated_multiline_wac_receipt_reprices_two_invoices(int receiptShape) =>
        ExerciseBackdatedWacReceiptBeforeInvoiceAsync(false, 0, receiptShape, secondInvoice: true);

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, true)]
    public Task Backdated_multiline_wac_receipt_with_reversed_sale_and_later_issue(
        bool postReceiptFirst, bool changesSaleCost, bool damageReversal, bool insufficientDuringSale) =>
        ExerciseReversedSaleWithLaterIssueAsync(postReceiptFirst, changesSaleCost, damageReversal, insufficientDuringSale);

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public Task Backdated_singleline_wac_receipt_with_reversed_sale_and_later_issue(
        bool postReceiptFirst, bool changesSaleCost, bool insufficientDuringSale) =>
        ExerciseReversedSaleWithLaterIssueAsync(postReceiptFirst, changesSaleCost, false, insufficientDuringSale,
            singleLine: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task Backdated_singleline_wac_receipt_with_reversed_sale_and_no_later_issue(
        bool postReceiptFirst, bool changesSaleCost) =>
        ExerciseReversedSaleWithLaterIssueAsync(postReceiptFirst, changesSaleCost, false, false,
            singleLine: true, noLaterIssue: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task Backdated_multiline_wac_receipt_with_reversed_sale_and_no_later_issue(
        bool postReceiptFirst, bool changesSaleCost) =>
        ExerciseReversedSaleWithLaterIssueAsync(postReceiptFirst, changesSaleCost, false, false,
            noLaterIssue: true);

    [Fact]
    public Task Backdated_receipt_with_reversed_sale_is_blocked_when_replay_is_disabled() =>
        ExerciseReversedSaleWithLaterIssueAsync(false, false, false, false,
            singleLine: true, noLaterIssue: true, replayEnabled: false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Receipt_between_sale_and_its_reversal_is_blocked(bool singleLine) =>
        ExerciseReversedSaleWithLaterIssueAsync(false, false, false, false,
            singleLine: singleLine, noLaterIssue: true, saleBeforeReceipt: true);

    [Fact]
    public Task Receipt_with_reversed_value_adjustment_overlapping_sale_is_blocked() =>
        ExerciseReversedSaleWithLaterIssueAsync(false, false, false, false,
            singleLine: true, noLaterIssue: true, overlappingValueAdjustment: true);

    [Theory]
    [InlineData(10, 19, 7)]
    [InlineData(1, 10, -2)]
    public Task Receipt_rollback_reprices_an_isolated_reversed_sale(
        decimal receiptUnitCost, decimal saleCost, decimal saleCorrection) =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(
            receiptUnitCost: receiptUnitCost, expectedSaleCost: saleCost, expectedSaleCorrection: saleCorrection);

    [Theory]
    [InlineData(10, 19, -7)]
    [InlineData(1, 10, 2)]
    public Task Backdated_receipt_reprices_a_canceled_sale_and_repeats_the_rollback_cycle(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(receiptUnitCost, correctedSaleCost, saleCorrection);

    [Fact]
    public Task Backdated_receipt_after_canceled_sale_respects_qa_hold() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, testQaHold: true);

    [Fact]
    public Task Backdated_receipt_after_canceled_sale_blocks_close_for_missing_evidence() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, tamperEvidence: true);

    [Fact]
    public Task Backdated_receipt_after_canceled_sale_rejects_changed_repost() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, testChangedReceipt: true);

    [Theory]
    [InlineData(10, 19, -7)]
    [InlineData(1, 10, 2)]
    public Task Backdated_receipt_replays_canceled_sale_before_a_later_receipt(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(receiptUnitCost, correctedSaleCost, saleCorrection, addLaterReceipt: true);

    [Theory]
    [InlineData(10, 19, -7)]
    [InlineData(1, 10, 2)]
    public Task Backdated_receipt_replays_canceled_sale_before_multiple_later_receipts(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(receiptUnitCost, correctedSaleCost, saleCorrection,
            addLaterReceipt: true, addAnotherLaterReceipt: true);

    [Fact]
    public Task Backdated_receipt_before_multiple_later_receipts_respects_qa_hold() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            testQaHold: true, addLaterReceipt: true, addAnotherLaterReceipt: true);

    [Fact]
    public Task Backdated_receipt_before_multiple_later_receipts_rejects_changed_repost() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            testChangedReceipt: true, addLaterReceipt: true, addAnotherLaterReceipt: true);

    [Fact]
    public Task Backdated_receipt_before_multiple_later_receipts_and_issues_rejects_invoiced_goods() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            addLaterReceipt: true, addAnotherLaterReceipt: true, addLaterGoodsReceipt: true,
            markLaterGoodsInvoiced: true, addLaterIssue: true, addSecondLaterIssue: true,
            supportedIssueCost: 4.333333m, supportedPostedValue: 108.333334m);

    [Theory]
    [InlineData(10, 19, -7, 4.75, 90.25)]
    [InlineData(1, 10, 2, 2.5, 47.5)]
    public Task Backdated_receipt_reprices_canceled_sale_and_later_issue(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection,
        decimal issueCost, decimal postedValue) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(receiptUnitCost, correctedSaleCost, saleCorrection,
            addLaterIssue: true, supportedIssueCost: issueCost, supportedPostedValue: postedValue);

    [Theory]
    [InlineData(10, 19, -7, 4.75, 85.5)]
    [InlineData(1, 10, 2, 2.5, 45)]
    public Task Backdated_receipt_reprices_canceled_sale_and_multiple_later_issues(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection,
        decimal issueCost, decimal postedValue) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(receiptUnitCost, correctedSaleCost, saleCorrection,
            addLaterIssue: true, addSecondLaterIssue: true,
            supportedIssueCost: issueCost, supportedPostedValue: postedValue);

    [Theory]
    [InlineData(10, 19, -7, 4.75, 80.75)]
    [InlineData(1, 10, 2, 2.5, 42.5)]
    public Task Backdated_receipt_reprices_canceled_sale_and_three_later_issues(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection,
        decimal issueCost, decimal postedValue) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(receiptUnitCost, correctedSaleCost, saleCorrection,
            addLaterIssue: true, addThirdLaterIssue: true,
            supportedIssueCost: issueCost, supportedPostedValue: postedValue);

    [Theory]
    [InlineData(10, 19, -7, 4.75, 80.75)]
    [InlineData(1, 10, 2, 2.5, 42.5)]
    public Task Backdated_receipt_reprices_canceled_sale_and_unequal_later_issues(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection,
        decimal issueCost, decimal postedValue) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(receiptUnitCost, correctedSaleCost, saleCorrection,
            addLaterIssue: true, addSecondLaterIssue: true, varyLaterIssueQuantities: true,
            supportedIssueCost: issueCost, supportedPostedValue: postedValue);

    [Theory]
    [InlineData(10, 19, -7, 4.333333, 108.333334)]
    [InlineData(1, 10, 2, 2.666667, 66.666666)]
    public Task Backdated_receipt_reprices_canceled_sale_and_mixed_receipts_and_issues(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection,
        decimal issueCost, decimal postedValue) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(receiptUnitCost, correctedSaleCost, saleCorrection,
            addLaterReceipt: true, addAnotherLaterReceipt: true, addLaterGoodsReceipt: true,
            addLaterIssue: true, addSecondLaterIssue: true,
            supportedIssueCost: issueCost, supportedPostedValue: postedValue);

    [Fact]
    public Task Backdated_receipt_before_mixed_receipts_and_issues_respects_qa_hold() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, testQaHold: true,
            addLaterReceipt: true, addAnotherLaterReceipt: true, addLaterGoodsReceipt: true,
            addLaterIssue: true, addSecondLaterIssue: true, supportedIssueCost: 4.333333m,
            supportedPostedValue: 108.333334m);

    [Theory]
    [InlineData("misc-source")]
    [InlineData("misc-unit")]
    [InlineData("goods-source")]
    [InlineData("goods-unit")]
    [InlineData("goods-owner")]
    public Task Backdated_receipt_before_mixed_receipts_and_issues_rejects_damaged_later_receipt(string damage) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            addLaterReceipt: true, addAnotherLaterReceipt: true, addLaterGoodsReceipt: true,
            addLaterIssue: true, addSecondLaterIssue: true, supportedIssueCost: 4.333333m,
            supportedPostedValue: 108.333334m, tamperLaterReceipt: damage);

    [Fact]
    public Task Backdated_receipt_before_canceled_sale_and_multiple_issues_respects_qa_hold() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, testQaHold: true,
            addLaterIssue: true, addSecondLaterIssue: true, supportedIssueCost: 4.75m, supportedPostedValue: 85.5m);

    [Fact]
    public Task Backdated_receipt_before_canceled_sale_and_multiple_issues_rejects_missing_issue_evidence() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, addLaterIssue: true,
            addSecondLaterIssue: true, supportedIssueCost: 4.75m, supportedPostedValue: 85.5m,
            tamperIssueBeforeRollback: true);

    [Fact]
    public Task Backdated_receipt_before_canceled_sale_and_multiple_issues_rejects_foreign_last_issue_owner() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, addLaterIssue: true,
            addSecondLaterIssue: true, supportedIssueCost: 4.75m, supportedPostedValue: 85.5m,
            tamperLastIssueOwner: true);

    [Fact]
    public Task Backdated_receipt_before_canceled_sale_and_multiple_issues_blocks_close_for_missing_issue_evidence() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, addLaterIssue: true,
            addSecondLaterIssue: true, supportedIssueCost: 4.75m, supportedPostedValue: 85.5m,
            tamperIssueEvidence: "effect");

    [Theory]
    [InlineData(10, 19, -7, 4.333333, 112.666667)]
    [InlineData(1, 10, 2, 2.666667, 69.333333)]
    public Task Backdated_receipt_reprices_canceled_sale_and_issue_after_later_receipts(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection,
        decimal issueCost, decimal postedValue) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(receiptUnitCost, correctedSaleCost, saleCorrection,
            addLaterReceipt: true, addAnotherLaterReceipt: true, addLaterIssue: true,
            supportedIssueCost: issueCost, supportedPostedValue: postedValue);

    [Theory]
    [InlineData(10, 19, -7, 4.333333, 112.666667)]
    [InlineData(1, 10, 2, 2.666667, 69.333333)]
    public Task Backdated_receipt_reprices_canceled_sale_and_issue_after_later_goods_receipt(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection,
        decimal issueCost, decimal postedValue) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(receiptUnitCost, correctedSaleCost, saleCorrection,
            addLaterReceipt: true, addAnotherLaterReceipt: true, addLaterGoodsReceipt: true, addLaterIssue: true,
            supportedIssueCost: issueCost, supportedPostedValue: postedValue);

    [Fact]
    public Task Backdated_receipt_before_canceled_sale_and_issue_respects_qa_hold() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            testQaHold: true, addLaterIssue: true, supportedIssueCost: 4.75m, supportedPostedValue: 90.25m);

    [Fact]
    public Task Backdated_receipt_before_canceled_sale_and_issue_rejects_changed_repost() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            testChangedReceipt: true, addLaterIssue: true, supportedIssueCost: 4.75m, supportedPostedValue: 90.25m);

    [Fact]
    public Task Backdated_receipt_before_canceled_sale_and_issue_rejects_rollback_for_missing_issue_evidence() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            addLaterIssue: true, supportedIssueCost: 4.75m, supportedPostedValue: 90.25m, tamperIssueBeforeRollback: true);

    [Fact]
    public Task Backdated_receipt_before_canceled_sale_and_issue_rejects_foreign_issue_owner() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            addLaterIssue: true, supportedIssueCost: 4.75m, supportedPostedValue: 90.25m, tamperIssueOwner: true);

    [Fact]
    public Task Backdated_receipt_before_canceled_sale_and_issue_rejects_damaged_issue_source() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            addLaterIssue: true, supportedIssueCost: 4.75m, supportedPostedValue: 90.25m, tamperIssueSource: true);

    [Fact]
    public Task Backdated_receipt_before_canceled_sale_and_issue_rejects_overlapping_reversed_value() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            addLaterIssue: true, supportedIssueCost: 4.75m, supportedPostedValue: 90.25m, overlapIssueValueAdjustment: true);

    [Theory]
    [InlineData("effect")]
    [InlineData("value")]
    [InlineData("source")]
    public Task Backdated_receipt_before_canceled_sale_and_issue_blocks_close_for_damaged_evidence(string damage) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            addLaterIssue: true, supportedIssueCost: 4.75m, supportedPostedValue: 90.25m, tamperIssueEvidence: damage);

    [Theory]
    [InlineData(10, 19, -7)]
    [InlineData(1, 10, 2)]
    public Task Backdated_receipt_replays_canceled_sale_before_misc_and_goods_receipts(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(receiptUnitCost, correctedSaleCost, saleCorrection,
            addLaterReceipt: true, addAnotherLaterReceipt: true, addLaterGoodsReceipt: true);

    [Theory]
    [InlineData(10, 19, -7)]
    [InlineData(1, 10, 2)]
    public Task Backdated_receipt_replays_canceled_sale_before_multiple_purchase_orders(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection) =>
        ExerciseLateReceiptAfterCanceledSaleAsync(receiptUnitCost, correctedSaleCost, saleCorrection,
            addLaterReceipt: true, addAnotherLaterReceipt: true, addLaterGoodsReceipt: true, addSecondLaterGoodsReceipt: true);

    [Fact]
    public Task Backdated_receipt_before_later_goods_receipt_rejects_invoiced_purchase_order() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            addLaterReceipt: true, addAnotherLaterReceipt: true, addLaterGoodsReceipt: true,
            markLaterGoodsInvoiced: true);

    [Fact]
    public Task Backdated_receipt_before_mixed_later_receipts_respects_qa_hold() =>
        ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m,
            testQaHold: true, addLaterReceipt: true, addAnotherLaterReceipt: true, addLaterGoodsReceipt: true);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_late_receipt_reprices_canceled_sale_and_repeats_atomically()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, barrier, injectSqlFailure: true);
        await using var db = await _factory.CreateDbContextAsync();
        var receipt = await db.IvTrxBatches.SingleAsync(b => b.TrxType == IvTrxTypes.MiscellaneousReceipt);
        var id = receipt.Id.ToString();
        var roots = await db.StockPostings.Where(p => p.SourceModule == "INVENTORY"
            && p.SourceDocumentType == IvTrxTypes.MiscellaneousReceipt && p.SourceDocumentId == id).ToArrayAsync();
        Assert.Equal(3, roots.Count(p => p.PostingRole == "PRIMARY" && p.SealedAtUtc != null));
        Assert.Equal(3, roots.Count(p => p.PostingRole == "REVERSAL" && p.SealedAtUtc != null));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE"));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE_UNDO"));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_late_receipt_before_later_receipt_repeats_atomically()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, barrier,
            injectSqlFailure: true, addLaterReceipt: true);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE"));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE_UNDO"));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_late_receipt_before_multiple_later_receipts_repeats_atomically()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, barrier,
            injectSqlFailure: true, addLaterReceipt: true, addAnotherLaterReceipt: true);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE"));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE_UNDO"));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_late_receipt_before_mixed_later_receipts_repeats_atomically()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, barrier,
            injectSqlFailure: true, addLaterReceipt: true, addAnotherLaterReceipt: true,
            addLaterGoodsReceipt: true, addSecondLaterGoodsReceipt: true);
        await using var db = await _factory.CreateDbContextAsync();
        var orders = await db.PoOrderDetails.OrderBy(d => d.PoNo).ToArrayAsync();
        Assert.Equal(2, orders.Length);
        Assert.Equal((4m, 2m), (orders[0].RecvQty, orders[1].RecvQty));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE"));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE_UNDO"));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_late_receipt_reprices_canceled_sale_and_later_issue_atomically()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, barrier,
            injectSqlFailure: true, addLaterReceipt: true, addAnotherLaterReceipt: true,
            addLaterGoodsReceipt: true, addLaterIssue: true,
            supportedIssueCost: 4.333333m, supportedPostedValue: 112.666667m);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.WacIssueReversal));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.WacIssueReplacement));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE"));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE_UNDO"));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_late_receipt_reprices_canceled_sale_and_multiple_later_issues_atomically()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, barrier,
            injectSqlFailure: true, addLaterIssue: true, addSecondLaterIssue: true, varyLaterIssueQuantities: true,
            supportedIssueCost: 4.75m, supportedPostedValue: 80.75m);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(12, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.WacIssueReversal));
        Assert.Equal(12, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.WacIssueReplacement));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.SalesReversalValue));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.SalesReversalValueUndo));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_late_receipt_reprices_canceled_sale_and_mixed_receipts_and_issues_atomically()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseLateReceiptAfterCanceledSaleAsync(10m, 19m, -7m, barrier,
            injectSqlFailure: true, addLaterReceipt: true, addAnotherLaterReceipt: true,
            addLaterGoodsReceipt: true, addLaterIssue: true, addSecondLaterIssue: true,
            supportedIssueCost: 4.333333m, supportedPostedValue: 108.333334m);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(4m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-LATER")).RecvQty);
        Assert.Equal(12, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.WacIssueReversal));
        Assert.Equal(12, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.WacIssueReplacement));
    }

    private async Task ExerciseLateReceiptAfterCanceledSaleAsync(
        decimal receiptUnitCost, decimal correctedSaleCost, decimal saleCorrection,
        IvMultiWacReceiptSqlServerTests.ReceiptBatchLockBarrier? barrier = null,
        bool injectSqlFailure = false, bool testQaHold = false, bool tamperEvidence = false,
        bool testChangedReceipt = false, bool addLaterReceipt = false, bool addAnotherLaterReceipt = false,
        bool addLaterIssue = false, bool addLaterGoodsReceipt = false, bool markLaterGoodsInvoiced = false,
        bool addSecondLaterGoodsReceipt = false, decimal? supportedIssueCost = null, decimal? supportedPostedValue = null,
        string? tamperIssueEvidence = null, bool tamperIssueBeforeRollback = false, bool addSecondLaterIssue = false,
        bool tamperIssueOwner = false, bool tamperIssueSource = false, bool overlapIssueValueAdjustment = false,
        bool addThirdLaterIssue = false, bool tamperLastIssueOwner = false, bool varyLaterIssueQuantities = false,
        string? tamperLaterReceipt = null)
    {
        var today = ReplayTestDate();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        }
        var balId = await SeedBalLocAsync(15m, today.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 3m);
            var epoch = await db.StockLedgerEpochs.SingleAsync(e => e.CompanyCode == "DEMO" && e.BranchCode == "HQ"
                && e.Status == StockLedgerEpochStatuses.Active);
            var openingAt = today.AddDays(-5);
            db.StockPostingBranchSequences.Add(new StockPostingBranchSequence
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LastSequence = 1,
                UpdatedAtUtc = DateTime.UtcNow, RowVersion = [1]
            });
            var opening = new StockPosting
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id, PostingSequence = 1,
                RequestId = Guid.NewGuid(), CommandType = "OPENING_SEED", RequestFingerprint = new string('B', 64),
                SourceModule = "INVENTORY", SourceDocumentType = "OPENING", SourceDocumentId = "OPEN-A100",
                SourceDocumentNo = "OPEN-A100", DocumentRevision = 1, PostingRole = "PRIMARY",
                SourceSnapshotJson = "{}", SourceSnapshotHash = new string('C', 64), EffectiveAt = openingAt,
                BusinessDate = openingAt, PeriodKey = openingAt.ToString("yyyy-MM"),
                PostedAtUtc = DateTime.UtcNow, PostedBy = "TEST", SealedAtUtc = DateTime.UtcNow
            };
            db.StockPostings.Add(opening);
            await db.SaveChangesAsync();
            db.StockValuationFacts.Add(new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id, StockPostingId = opening.Id,
                PostingLineNo = 1, SourceLineId = "1", SourceDocumentType = "OPENING", SourceDocumentId = "OPEN-A100",
                SourceDocumentNo = "OPEN-A100", SourceDocumentLine = "1", EffectiveAt = openingAt,
                BusinessDate = openingAt, PeriodKey = openingAt.ToString("yyyy-MM"), ItemCode = "A100", BaseUom = "EA",
                MovementCode = "RECEIPT_IN", Direction = 1, BaseQty = 15m, CostMethod = StockCostMethods.MovingAverage,
                UnitCost = 3m, CostAmount = 45m, BaseCostAmount = 45m, BaseCurrency = "MYR",
                ValuationSource = StockValuationSources.OpeningApproved, ValuationStatus = StockValuationStatuses.Valued,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true), currentDate: new FixedCurrentDateService(today));
        invoice.TestHookStockRollbackEffectiveAt = today.AddHours(12);
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m, date: today));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        Assert.True((await invoice.PostAsync([savedInvoice.InvNo!])).Succeeded);
        Assert.True((await invoice.RollbackAsync([savedInvoice.InvNo!])).Succeeded);

        var laterToday = addLaterReceipt || supportedIssueCost is not null ? today.AddDays(1) : today;
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, laterToday, enableBackdatedReplay: true);
        int? laterMiscHistoryId = null, laterGoodsHistoryId = null;
        if (addLaterReceipt)
        {
            for (var index = 0; index < (addSecondLaterGoodsReceipt ? 3 : addAnotherLaterReceipt ? 2 : 1); index++)
            {
                if (index >= 1 && addLaterGoodsReceipt)
                {
                    var poNo = index == 1 ? "PO-LATER" : "PO-LATER2";
                    var unitPrice = index == 1 ? 4m : 5m;
                    var quantity = index == 1 ? 4m : 2m;
                    await using (var db = await _factory.CreateDbContextAsync())
                    {
                        db.PoOrders.Add(new PoOrder
                        {
                            CompanyCode = "DEMO", BranchCode = "HQ", PoNo = poNo, PoRelNo = 1,
                            PoDate = today.AddDays(-2), Status = "NEW", VendCode = "SUP01", CurCode = "MYR", RowVersion = [1],
                            Details = [new PoOrderDetail
                            {
                                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = poNo, PoRelNo = 1,
                                Line = 1, ICode = "A100", PoQty = 10m, PoPurQty = 10m, PoUnitPrice = unitPrice,
                                NetAmount = 10m * unitPrice, PurchaseUom = "EA", StdUom = "EA", PackSz = 1m,
                                CurCode = "MYR", ToWarehouse = "MAIN"
                            }]
                        });
                        await db.SaveChangesAsync();
                    }
                    var goods = new IvGoodsReceiptService(_factory, InventoryTenantTestHelper.CreateTenantContext(),
                        Access().Object, new RunningNumberService(), new FixedCurrentDateService(laterToday),
                        new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
                        new IvStockTransactionRepository(), new IvStockPostingRepository(),
                        InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
                        NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
                    var laterGoods = await goods.SaveNewAsync(new IvGoodsReceiptSaveRequest
                    {
                        TrxType = IvTrxTypes.GoodsReceive, TrxDate = laterToday,
                        Lines = [new IvGoodsReceiptLineRequest
                        {
                            PoNo = poNo, PoRelNo = 1, PoLineNo = 1,
                            ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = quantity
                        }]
                    });
                    Assert.True(laterGoods.Succeeded, laterGoods.ErrorMessage);
                    var postedGoods = await goods.PostAsync([laterGoods.BatchNo]);
                    Assert.True(postedGoods.Succeeded, postedGoods.ErrorMessage);
                    if (index == 1)
                    {
                        await using var db = await _factory.CreateDbContextAsync();
                        laterGoodsHistoryId = await db.IvTrxHistories.Where(h => h.BatchNo == laterGoods.BatchNo)
                            .Select(h => h.Id).SingleAsync();
                    }
                    continue;
                }
                var later = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
                {
                    TrxDate = laterToday, RefNo = "AUTO",
                    Lines = [new IvMiscReceiptLineRequest
                    {
                        ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = index == 0 ? 3m : 4m,
                        UnitPrice = index == 0 ? 2m : 4m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                        IStatus = "ACTIVE", Reason = "ADJ"
                    }]
                });
                Assert.True(later.Succeeded, later.ErrorMessage);
                var laterPost = await receipt.PostAsync([later.BatchNo]);
                Assert.True(laterPost.Succeeded, laterPost.ErrorMessage);
                if (index == 0)
                {
                    await using var db = await _factory.CreateDbContextAsync();
                    laterMiscHistoryId = await db.IvTrxHistories.Where(h => h.BatchNo == later.BatchNo)
                        .Select(h => h.Id).SingleAsync();
                }
            }
        }
        var baseQuantity = addSecondLaterGoodsReceipt ? 24m : addAnotherLaterReceipt ? 22m : addLaterReceipt ? 18m : 15m;
        var baseValue = addSecondLaterGoodsReceipt ? 77m : addAnotherLaterReceipt ? 67m : addLaterReceipt ? 51m : 45m;
        int? laterIssueHistoryId = null;
        var laterIssueHistoryIds = new List<int>();
        decimal? originalIssueCost = null;
        if (addLaterIssue)
        {
            var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, laterToday, enableBackdatedReplay: true);
            for (var index = 0; index < (addThirdLaterIssue ? 3 : addSecondLaterIssue ? 2 : 1); index++)
            {
                var issueQuantity = varyLaterIssueQuantities && index == 1 ? 2m : 1m;
                var savedIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
                {
                    TrxDate = laterToday,
                    Lines = [new IvMiscIssueLineRequest
                    {
                        FromBalLocId = balId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                        FrLotNo = string.Empty, Quantity = issueQuantity, Uom = "EA", IClassCode = "RAW",
                        IStatus = "ACTIVE", UnitPrice = 3m
                    }]
                });
                Assert.True(savedIssue.Succeeded, savedIssue.ErrorMessage);
                var issued = await issue.PostAsync([savedIssue.BatchNo]);
                Assert.True(issued.Succeeded, issued.ErrorMessage);
                await using var db = await _factory.CreateDbContextAsync();
                var historyId = (await db.IvTrxHistories.SingleAsync(h => h.BatchNo == savedIssue.BatchNo)).Id;
                laterIssueHistoryIds.Add(historyId);
                var issueFact = await db.StockValuationFacts.SingleAsync(f => f.InventoryHistoryId == historyId);
                Assert.Equal(-issueQuantity, issueFact.SignedQty);
                Assert.True(issueFact.CostAmount > 0m);
                if (index == 0)
                {
                    laterIssueHistoryId = historyId;
                    originalIssueCost = issueFact.CostAmount;
                }
                baseQuantity -= issueQuantity;
                baseValue -= issueFact.CostAmount;
            }
        }
        IvMiscReceiptSaveRequest ReceiptDraft(decimal quantity, decimal unitCost) => new()
        {
            TrxDate = today.AddDays(-1), RefNo = "AUTO",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = quantity,
                UnitPrice = unitCost, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ"
            }]
        };
        var saved = await receipt.SaveNewAsync(ReceiptDraft(5m, receiptUnitCost));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var postedQuantity = baseQuantity + 5m;
        var expectedPostedValue = supportedPostedValue ?? baseValue + 5m * receiptUnitCost;
        if (tamperLaterReceipt is not null)
        {
            await using (var damaged = await _factory.CreateDbContextAsync())
            {
                var historyId = tamperLaterReceipt.StartsWith("misc", StringComparison.Ordinal)
                    ? laterMiscHistoryId : laterGoodsHistoryId;
                Assert.NotNull(historyId);
                if (tamperLaterReceipt.EndsWith("owner", StringComparison.Ordinal))
                {
                    var unrelatedOwner = await damaged.StockPostings.Where(p => p.CommandType == "OPENING_SEED")
                        .Select(p => p.Id).SingleAsync();
                    Assert.Equal(1, await damaged.StockValuationFacts.Where(f => f.InventoryHistoryId == historyId)
                        .ExecuteUpdateAsync(update => update.SetProperty(f => f.StockPostingId, unrelatedOwner)
                            .SetProperty(f => f.PostingLineNo, 998)));
                }
                else if (tamperLaterReceipt.EndsWith("unit", StringComparison.Ordinal))
                    Assert.Equal(1, await damaged.StockValuationFacts.Where(f => f.InventoryHistoryId == historyId)
                        .ExecuteUpdateAsync(update => update.SetProperty(f => f.UnitCost, f => f.UnitCost + 1m)));
                else
                    Assert.Equal(1, await damaged.StockValuationFacts.Where(f => f.InventoryHistoryId == historyId)
                        .ExecuteUpdateAsync(update => update.SetProperty(f => f.SourceDocumentNo, "INVALID")));
            }
            var refused = await receipt.PostAsync([saved.BatchNo]);
            Assert.False(refused.Succeeded, "A damaged later receipt was accepted.");
            await using var unchanged = await _factory.CreateDbContextAsync();
            var state = await unchanged.StockCostStates.SingleAsync();
            Assert.Equal((baseQuantity, baseValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(baseQuantity, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches.SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus);
            await AssertLaterPurchaseOrdersAsync(unchanged, 0m);
            Assert.Empty(await unchanged.StockReplayEffects.Where(e => e.EffectKind == StockReplayEffectTypes.SalesReversalValue).ToArrayAsync());
            return;
        }
        if (overlapIssueValueAdjustment)
        {
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var issue = await db.IvTrxHistories.SingleAsync(h => h.Id == laterIssueHistoryId);
                var first = new StockValuationFact
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = issue.LedgerEpochId!.Value,
                    StockPostingId = issue.StockPostingId!.Value, PostingLineNo = 900, SourceLineId = "TEST-OVERLAP",
                    SourceDocumentType = "TEST_VALUE", SourceDocumentId = "TEST", SourceDocumentNo = "TEST",
                    EffectiveAt = issue.TrxDtTime.AddMinutes(-1), BusinessDate = issue.TrxDtTime.Date,
                    PeriodKey = issue.TrxDtTime.ToString("yyyy-MM"), ItemCode = "A100", BaseUom = "EA",
                    MovementCode = "TEST_VALUE", Direction = 1, BaseQty = 0m, CostMethod = StockCostMethods.MovingAverage,
                    CostAmount = 1m, BaseCostAmount = 1m, ValuationSource = StockValuationSources.MovingAverage,
                    ValuationStatus = StockValuationStatuses.Valued, CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
                };
                db.StockValuationFacts.Add(first);
                await db.SaveChangesAsync();
                db.StockValuationFacts.Add(new StockValuationFact
                {
                    CompanyCode = first.CompanyCode, BranchCode = first.BranchCode, LedgerEpochId = first.LedgerEpochId,
                    StockPostingId = first.StockPostingId, PostingLineNo = 901, SourceLineId = first.SourceLineId,
                    SourceDocumentType = first.SourceDocumentType, SourceDocumentId = first.SourceDocumentId,
                    SourceDocumentNo = first.SourceDocumentNo, EffectiveAt = issue.TrxDtTime.AddMinutes(1),
                    BusinessDate = issue.TrxDtTime.Date, PeriodKey = first.PeriodKey, ItemCode = first.ItemCode,
                    BaseUom = first.BaseUom, MovementCode = "TEST_VALUE_REVERSAL", Direction = -1, BaseQty = 0m,
                    CostMethod = first.CostMethod, CostAmount = first.CostAmount, BaseCostAmount = first.BaseCostAmount,
                    ValuationSource = StockValuationSources.OriginalReversal, ValuationStatus = StockValuationStatuses.Reversed,
                    OriginalValuationFactId = first.Id, ReversesValuationFactId = first.Id,
                    CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
                });
                await db.SaveChangesAsync();
            }
            var refused = await receipt.PostAsync([saved.BatchNo]);
            Assert.False(refused.Succeeded, "A reversed value adjustment overlapping the issue requires replay.");
            await using var unchanged = await _factory.CreateDbContextAsync();
            var state = await unchanged.StockCostStates.SingleAsync();
            Assert.Equal((baseQuantity, baseValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(baseQuantity, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches.SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus);
            Assert.Empty(await unchanged.StockReplayEffects.Where(e => e.EffectKind == StockReplayEffectTypes.SalesReversalValue).ToArrayAsync());
            return;
        }
        if (tamperIssueOwner || tamperIssueSource || tamperLastIssueOwner)
        {
            await using (var damaged = await _factory.CreateDbContextAsync())
            {
                if (tamperIssueOwner || tamperLastIssueOwner)
                {
                    var unrelatedOwner = await damaged.StockPostings.Where(p => p.CommandType == "OPENING_SEED")
                        .Select(p => p.Id).SingleAsync();
                    var targetIssueId = tamperLastIssueOwner ? laterIssueHistoryIds[^1] : laterIssueHistoryId;
                    Assert.Equal(1, await damaged.StockValuationFacts.Where(f => f.InventoryHistoryId == targetIssueId)
                        .ExecuteUpdateAsync(update => update.SetProperty(f => f.StockPostingId, unrelatedOwner)
                            .SetProperty(f => f.PostingLineNo, 999)));
                }
                else
                    Assert.Equal(1, await damaged.StockValuationFacts.Where(f => f.InventoryHistoryId == laterIssueHistoryId)
                        .ExecuteUpdateAsync(update => update.SetProperty(f => f.SourceDocumentNo, "INVALID")));
            }
            var refused = await receipt.PostAsync([saved.BatchNo]);
            Assert.False(refused.Succeeded, "The receipt ignored a foreign issue valuation owner.");
            await using var unchanged = await _factory.CreateDbContextAsync();
            var state = await unchanged.StockCostStates.SingleAsync();
            Assert.Equal((baseQuantity, baseValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(baseQuantity, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches.SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus);
            Assert.Empty(await unchanged.StockReplayEffects.Where(e => e.EffectKind == StockReplayEffectTypes.SalesReversalValue).ToArrayAsync());
            return;
        }
        if (markLaterGoodsInvoiced)
        {
            await using (var db = await _factory.CreateDbContextAsync())
                Assert.Equal(1, await db.PoOrderDetails.Where(d => d.PoNo == "PO-LATER")
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.InvoicedQty, 1m)));
            var refused = await receipt.PostAsync([saved.BatchNo]);
            Assert.False(refused.Succeeded, "An invoiced later goods receipt needs procurement replay.");
            await AssertStateAsync(baseQuantity, baseValue);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches.SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus);
            Assert.Empty(await unchanged.StockReplayEffects.Where(e => e.EffectKind == "SALES_REVERSAL_VALUE").ToArrayAsync());
            return;
        }
        if (addLaterIssue && supportedIssueCost is null)
        {
            var refused = await receipt.PostAsync([saved.BatchNo]);
            Assert.False(refused.Succeeded, "A later stock issue requires combined replay.");
            await AssertStateAsync(baseQuantity, baseValue);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches.SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus);
            Assert.Empty(await unchanged.StockReplayEffects.Where(e => e.EffectKind == "SALES_REVERSAL_VALUE").ToArrayAsync());
            return;
        }
        if (injectSqlFailure)
        {
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] ADD CONSTRAINT [TestRejectLateSaleCorrection] "
                    + "CHECK ([MovementCode] <> N'SALES_REVERSAL_REPLAY_VALUE')");
            try
            {
                var failed = await receipt.PostAsync([saved.BatchNo]);
                Assert.False(failed.Succeeded);
                await AssertUnchangedAfterFailureAsync(baseQuantity, baseValue, IvBatchStatuses.New, expectReceiptRoot: false);
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] DROP CONSTRAINT [TestRejectLateSaleCorrection]");
            }
        }
        if (barrier is not null && injectSqlFailure)
        {
            barrier.Arm();
            var pendingPost = receipt.PostAsync([saved.BatchNo]);
            try
            {
                var reached = await Task.WhenAny(barrier.Reached, pendingPost, Task.Delay(TimeSpan.FromSeconds(30)));
                Assert.True(reached == barrier.Reached, "The receipt did not reach its lock checkpoint.");
                // A service draft edit now serializes with posting via the branch lock, so the
                // stale-plan guard is exercised with a direct cost change that bypasses it.
                await using var editor = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await editor.IvTrxBatchDetails
                    .Where(d => d.BatchNo == saved.BatchNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.UnitPrice, receiptUnitCost + 1m)));
            }
            finally
            {
                barrier.Release();
            }
            Assert.False((await pendingPost).Succeeded, "A changed receipt was posted after replay planning.");
            await AssertUnchangedAfterFailureAsync(baseQuantity, baseValue, IvBatchStatuses.New, expectReceiptRoot: false);
            await using (var restore = await _factory.CreateDbContextAsync())
                Assert.Equal(1, await restore.IvTrxBatchDetails
                    .Where(d => d.BatchNo == saved.BatchNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.UnitPrice, receiptUnitCost)));
        }
        if (barrier is not null && injectSqlFailure && addLaterGoodsReceipt)
        {
            barrier.Arm();
            var pendingPost = receipt.PostAsync([saved.BatchNo]);
            try
            {
                var reached = await Task.WhenAny(barrier.Reached, pendingPost, Task.Delay(TimeSpan.FromSeconds(30)));
                Assert.True(reached == barrier.Reached, "The receipt did not reach its purchase evidence checkpoint.");
                await using var editor = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await editor.PoOrderDetails.Where(d => d.PoNo == "PO-LATER")
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.InvoicedQty, 1m)));
            }
            finally
            {
                barrier.Release();
            }
            try
            {
                Assert.False((await pendingPost).Succeeded, "Changed purchase settlement was ignored after replay planning.");
                await using var unchanged = await _factory.CreateDbContextAsync();
                var state = await unchanged.StockCostStates.SingleAsync();
                Assert.Equal((baseQuantity, baseValue), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(baseQuantity, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches.SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus);
                await AssertLaterPurchaseOrdersAsync(unchanged, 1m);
                Assert.Empty(await unchanged.StockReplayEffects.Where(e => e.EffectKind == "SALES_REVERSAL_VALUE").ToArrayAsync());
            }
            finally
            {
                await using var editor = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await editor.PoOrderDetails.Where(d => d.PoNo == "PO-LATER")
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.InvoicedQty, 0m)));
            }
            await AssertUnchangedAfterFailureAsync(baseQuantity, baseValue, IvBatchStatuses.New, expectReceiptRoot: false);

            barrier.Arm();
            var pendingWithBusyPurchaseOrder = receipt.PostAsync([saved.BatchNo]);
            try
            {
                var reached = await Task.WhenAny(barrier.Reached, pendingWithBusyPurchaseOrder, Task.Delay(TimeSpan.FromSeconds(30)));
                Assert.True(reached == barrier.Reached, "The receipt did not reach its purchase lock checkpoint.");
                await using var locker = await _factory.CreateDbContextAsync();
                await using var purchaseLock = await locker.Database.BeginTransactionAsync();
                var busyPo = addSecondLaterGoodsReceipt ? "PO-LATER2" : "PO-LATER";
                var locked = await locker.PoOrders.FromSqlInterpolated($@"SELECT * FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK)
                    WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND PONo = {busyPo} AND PORelNo = {1}")
                    .AsNoTracking().SingleAsync();
                Assert.Equal(busyPo, locked.PoNo);
                barrier.Release();
                var completed = await Task.WhenAny(pendingWithBusyPurchaseOrder, Task.Delay(TimeSpan.FromSeconds(5)));
                Assert.True(completed == pendingWithBusyPurchaseOrder,
                    "The receipt waited for a locked purchase order while holding the stock lock.");
                var busy = await pendingWithBusyPurchaseOrder;
                Assert.False(busy.Succeeded);
                Assert.Contains("Retry", busy.ErrorMessage ?? string.Empty);
                await purchaseLock.RollbackAsync();
            }
            finally
            {
                barrier.Release();
            }
            await AssertUnchangedAfterFailureAsync(baseQuantity, baseValue, IvBatchStatuses.New, expectReceiptRoot: false);
        }
        var posted = barrier is null
            ? await PostReceiptAsync()
            : await RunContendedReceiptAsync(barrier, receipt, saved.BatchNo, today, rollback: false);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await AssertStateAsync(postedQuantity, expectedPostedValue);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var values = await db.StockValuationFacts.Where(f =>
                    f.MovementCode == StockValuationMovementClassifier.ReversedSaleReplayValue)
                .OrderBy(f => f.EffectiveAt).ToArrayAsync();
            Assert.Equal(2, values.Length);
            Assert.Equal((saleCorrection, -saleCorrection), (values[0].SignedValue, values[1].SignedValue));
            var originalSale = await db.StockValuationFacts.SingleAsync(f => f.Id == values[0].OriginalValuationFactId);
            Assert.Equal(correctedSaleCost, originalSale.CostAmount - values[0].SignedValue);
            Assert.Equal("PRIMARY", (await db.StockPostings.SingleAsync(p => p.Id == values[0].StockPostingId)).PostingRole);
        }

        if (tamperIssueBeforeRollback)
        {
            await using (var damaged = await _factory.CreateDbContextAsync())
            {
                var effectId = await damaged.StockReplayEffects.Where(e => e.EffectKind == StockReplayEffectTypes.WacIssueReplacement)
                    .OrderByDescending(e => e.Id).Select(e => e.Id).FirstAsync();
                Assert.Equal(1, await damaged.StockReplayEffects.Where(e => e.Id == effectId).ExecuteDeleteAsync());
            }
            var refused = await receipt.RollbackAsync([saved.BatchNo]);
            Assert.False(refused.Succeeded, "Rollback ignored missing issue correction evidence.");
            await using var unchanged = await _factory.CreateDbContextAsync();
            var state = await unchanged.StockCostStates.SingleAsync();
            Assert.Equal((postedQuantity, expectedPostedValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(postedQuantity, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches.SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus);
            Assert.Empty(await unchanged.StockReplayEffects.Where(e => e.EffectKind == StockReplayEffectTypes.SalesReversalValueUndo).ToArrayAsync());
            return;
        }

        if (injectSqlFailure)
        {
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] ADD CONSTRAINT [TestRejectLateSaleUndo] "
                    + "CHECK ([MovementCode] <> N'SALES_REVERSAL_REPLAY_VALUE_REVERSAL')");
            try
            {
                var failed = await receipt.RollbackAsync([saved.BatchNo]);
                Assert.False(failed.Succeeded);
                await AssertUnchangedAfterFailureAsync(postedQuantity, expectedPostedValue,
                    IvBatchStatuses.Posted, expectReceiptRoot: true);
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] DROP CONSTRAINT [TestRejectLateSaleUndo]");
            }
        }

        var crossedSale = await invoice.PostAsync([savedInvoice.InvNo!]);
        Assert.False(crossedSale.Succeeded, "A sale crossed an earlier cancellation without historical replay.");
        if (!addLaterReceipt && !addLaterIssue)
            Assert.Contains("reversed-sale cost correction", crossedSale.ErrorMessage ?? string.Empty);
        await AssertStateAsync(postedQuantity, expectedPostedValue);

        if (testQaHold)
        {
            long holdId;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var balance = await db.IvBalLocs.SingleAsync(b => b.Id == balId);
                db.QaPolicies.Add(new QaPolicy
                {
                    CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                    PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
                });
                var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = baseQuantity + 1m };
                var qaCase = new QaCase
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-LATE-RECEIPT-HOLD",
                    CaseDate = today, Status = QaCaseStatuses.Approved, SourceType = QaSourceTypes.InventoryStock,
                    CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [line]
                };
                var hold = new QaPhysicalHold
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line, BalLocId = balId,
                    ItemCode = balance.ICode, WarehouseCode = balance.WhCode, LocationCode = balance.LocCode,
                    LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus, ReservedBaseQty = baseQuantity + 1m,
                    Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold,
                    CreatedAtUtc = DateTime.UtcNow
                };
                qaCase.PhysicalHolds.Add(hold);
                db.QaCases.Add(qaCase);
                await db.SaveChangesAsync();
                holdId = hold.Uid;
            }
            var qaReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, today,
                enableBackdatedReplay: true, qaPhysical: new QaPhysicalHoldAuthorizationService());
            var blocked = await qaReceipt.RollbackAsync([saved.BatchNo]);
            Assert.False(blocked.Succeeded, "Receipt rollback ignored an active QA stock hold.");
            Assert.Contains("Quality holds", blocked.ErrorMessage ?? string.Empty);
            await AssertStateAsync(postedQuantity, expectedPostedValue);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus);
            Assert.Empty(await unchanged.StockReplayEffects.Where(e => e.EffectKind == "SALES_REVERSAL_VALUE_UNDO").ToArrayAsync());
            Assert.Equal(1, await unchanged.QaPhysicalHolds.Where(h => h.Uid == holdId)
                .ExecuteUpdateAsync(update => update.SetProperty(h => h.Status, QaLogicalHoldStatuses.Released)
                    .SetProperty(h => h.ReleasedAtUtc, DateTime.UtcNow)));
        }

        for (var iteration = 0; iteration < 2; iteration++)
        {
            var rollback = barrier is not null && iteration == 0
                ? await RunContendedReceiptAsync(barrier, receipt, saved.BatchNo, today, rollback: true)
                : await RollbackReceiptAsync();
            Assert.True(rollback.Succeeded, rollback.ErrorMessage);
            await AssertStateAsync(baseQuantity, baseValue);
            if (iteration == 0)
            {
                var crossedAfterRollback = await invoice.PostAsync([savedInvoice.InvNo!]);
                Assert.False(crossedAfterRollback.Succeeded, "A sale crossed an earlier correction after receipt rollback.");
                if (!addLaterReceipt && !addLaterIssue)
                    Assert.Contains("reversed-sale cost correction", crossedAfterRollback.ErrorMessage ?? string.Empty);
                if (testChangedReceipt)
                {
                    foreach (var changed in new[] { (Quantity: 6m, UnitCost: receiptUnitCost),
                                 (Quantity: 5m, UnitCost: receiptUnitCost + 1m) })
                    {
                        var edited = await receipt.UpdateAsync(saved.BatchNo, ReceiptDraft(changed.Quantity, changed.UnitCost));
                        Assert.True(edited.Succeeded, edited.ErrorMessage);
                        var refused = await receipt.PostAsync([saved.BatchNo]);
                        Assert.False(refused.Succeeded, "A changed receipt crossed an earlier correction.");
                        Assert.Contains("quantity or cost changed", refused.ErrorMessage ?? string.Empty);
                        await AssertStateAsync(baseQuantity, baseValue);
                    }
                    var restored = await receipt.UpdateAsync(saved.BatchNo, ReceiptDraft(5m, receiptUnitCost));
                    Assert.True(restored.Succeeded, restored.ErrorMessage);
                }
            }
            var repost = barrier is not null && iteration == 0
                ? await RunContendedReceiptAsync(barrier, receipt, saved.BatchNo, today, rollback: false)
                : await PostReceiptAsync();
            Assert.True(repost.Succeeded, repost.ErrorMessage);
            await AssertStateAsync(postedQuantity, expectedPostedValue);
        }
        var finalRollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.True(finalRollback.Succeeded, finalRollback.ErrorMessage);
        await AssertStateAsync(baseQuantity, baseValue);

        if (tamperEvidence)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var id = await db.StockReplayEffects.Where(e => e.EffectKind == "SALES_REVERSAL_VALUE_UNDO")
                .Select(e => e.Id).FirstAsync();
            Assert.Equal(1, await db.StockReplayEffects.Where(e => e.Id == id).ExecuteDeleteAsync());
            var firstDay = new DateTime(today.Year, today.Month, 1);
            Assert.Equal("Cannot close: a reversed sale has incomplete cost correction evidence.",
                await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", firstDay,
                    firstDay.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
        }
        if (tamperIssueEvidence is not null)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var effect = await db.StockReplayEffects.Where(e => e.EffectKind == StockReplayEffectTypes.WacIssueReplacement)
                .OrderByDescending(e => e.Id).FirstAsync();
            if (tamperIssueEvidence == "effect")
                Assert.Equal(1, await db.StockReplayEffects.Where(e => e.Id == effect.Id).ExecuteDeleteAsync());
            else if (tamperIssueEvidence == "value")
                Assert.Equal(1, await db.StockValuationFacts.Where(f => f.Id == effect.AffectedEntityId)
                    .ExecuteUpdateAsync(update => update.SetProperty(f => f.CostAmount, f => f.CostAmount + 1m)));
            else if (tamperIssueEvidence == "source")
                Assert.Equal(1, await db.StockValuationFacts.Where(f => f.Id == effect.OriginalEntityId)
                    .ExecuteUpdateAsync(update => update.SetProperty(f => f.SourceDocumentNo, "INVALID")));
            else
                Assert.Fail("Unknown issue evidence damage.");
            var firstDay = new DateTime(today.Year, today.Month, 1);
            Assert.Equal("Cannot close: a reversed sale has incomplete cost correction evidence.",
                await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", firstDay,
                    firstDay.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
        }

        async Task<(bool Succeeded, string? ErrorMessage)> PostReceiptAsync()
        {
            var result = await receipt.PostAsync([saved.BatchNo]);
            return (result.Succeeded, result.ErrorMessage);
        }

        async Task<(bool Succeeded, string? ErrorMessage)> RollbackReceiptAsync()
        {
            var result = await receipt.RollbackAsync([saved.BatchNo]);
            return (result.Succeeded, result.ErrorMessage);
        }

        async Task AssertUnchangedAfterFailureAsync(decimal quantity, decimal value, string status, bool expectReceiptRoot)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((quantity, value), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(quantity, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            if (laterIssueHistoryIds.Count != 0 && supportedIssueCost is decimal correctedIssueCost)
            {
                var histories = await db.IvTrxHistories.Where(h => laterIssueHistoryIds.Contains(h.Id)).ToArrayAsync();
                var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", histories);
                Assert.Equal(laterIssueHistoryIds.Count, histories.Length);
                foreach (var history in histories)
                    Assert.Equal((quantity == postedQuantity ? correctedIssueCost : originalIssueCost) * history.FrStdQty,
                        Assert.Single(active[history.Id]).CostAmount);
            }
            Assert.Equal(status, (await db.IvTrxBatches.SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus);
            if (addLaterGoodsReceipt)
                await AssertLaterPurchaseOrdersAsync(db, 0m);
            var roots = await db.StockPostings.Where(p => p.SourceDocumentType == IvTrxTypes.MiscellaneousReceipt
                && p.SourceDocumentNo == saved.BatchNo.ToString()).ToArrayAsync();
            Assert.Equal(expectReceiptRoot ? 1 : 0, roots.Length);
            Assert.Equal(expectReceiptRoot ? 2 : 0,
                await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE"));
            Assert.Empty(await db.StockReplayEffects.Where(e => e.EffectKind == "SALES_REVERSAL_VALUE_UNDO").ToArrayAsync());
            await db.Database.OpenConnectionAsync();
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }

        async Task AssertStateAsync(decimal quantity, decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((quantity, value), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(quantity, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            if (laterIssueHistoryIds.Count != 0 && supportedIssueCost is decimal correctedIssueCost)
            {
                var histories = await db.IvTrxHistories.Where(h => laterIssueHistoryIds.Contains(h.Id)).ToArrayAsync();
                var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", histories);
                Assert.Equal(laterIssueHistoryIds.Count, histories.Length);
                foreach (var history in histories)
                    Assert.Equal((quantity == postedQuantity ? correctedIssueCost : originalIssueCost) * history.FrStdQty,
                        Assert.Single(active[history.Id]).CostAmount);
            }
            if (addLaterGoodsReceipt)
                await AssertLaterPurchaseOrdersAsync(db, markLaterGoodsInvoiced ? 1m : 0m);
            var firstDay = new DateTime(today.Year, today.Month, 1);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", firstDay,
                firstDay.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            var snapshot = Assert.Single(db.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()).Entity;
            var line = Assert.Single(snapshot.Lines);
            Assert.Equal((quantity, value), (line.ClosingQty, line.ClosingValue));
        }

        async Task AssertLaterPurchaseOrdersAsync(AppDbContext db, decimal firstInvoiced)
        {
            var orders = await db.PoOrderDetails.OrderBy(d => d.PoNo).ToArrayAsync();
            Assert.Equal(addSecondLaterGoodsReceipt ? 2 : 1, orders.Length);
            Assert.Equal(("PO-LATER", 4m, firstInvoiced), (orders[0].PoNo, orders[0].RecvQty, orders[0].InvoicedQty));
            if (addSecondLaterGoodsReceipt)
                Assert.Equal(("PO-LATER2", 2m, 0m), (orders[1].PoNo, orders[1].RecvQty, orders[1].InvoicedQty));
        }
    }

    [Theory]
    [InlineData(10, 19, 7)]
    [InlineData(1, 10, -2)]
    public Task Receipt_reposts_and_rolls_back_again_after_reversed_sale_correction(
        decimal receiptUnitCost, decimal saleCost, decimal saleCorrection) =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(repeatReceiptCycle: true,
            receiptUnitCost: receiptUnitCost, expectedSaleCost: saleCost, expectedSaleCorrection: saleCorrection);

    [Theory]
    [InlineData(10, 19, 7)]
    [InlineData(1, 10, -2)]
    public Task Receipt_and_reversed_sale_at_same_time_remain_blocked_atomically(
        decimal receiptUnitCost, decimal saleCost, decimal saleCorrection) =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(sameTimeReceipt: true,
            receiptUnitCost: receiptUnitCost, expectedSaleCost: saleCost, expectedSaleCorrection: saleCorrection);

    [Theory]
    [InlineData(10, 19, 7)]
    [InlineData(1, 10, -2)]
    public Task Receipt_first_rollback_reprices_canceled_sale_and_later_issue(
        decimal receiptUnitCost, decimal saleCost, decimal saleCorrection) =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(receiptUnitCost: receiptUnitCost,
            expectedSaleCost: saleCost, expectedSaleCorrection: saleCorrection, addLaterIssue: true);

    [Theory]
    [InlineData(10, 19, 7)]
    [InlineData(1, 10, -2)]
    public Task Receipt_first_rollback_reprices_canceled_sale_and_multiple_later_issues(
        decimal receiptUnitCost, decimal saleCost, decimal saleCorrection) =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(receiptUnitCost: receiptUnitCost,
            expectedSaleCost: saleCost, expectedSaleCorrection: saleCorrection, addLaterIssue: true,
            addSecondLaterIssue: true);

    [Theory]
    [InlineData(10, 19, 7)]
    [InlineData(1, 10, -2)]
    public Task Receipt_first_rollback_reprices_canceled_sale_and_three_later_issues(
        decimal receiptUnitCost, decimal saleCost, decimal saleCorrection) =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(receiptUnitCost: receiptUnitCost,
            expectedSaleCost: saleCost, expectedSaleCorrection: saleCorrection, addLaterIssue: true,
            addThirdLaterIssue: true);

    [Theory]
    [InlineData(10, 19, 7)]
    [InlineData(1, 10, -2)]
    public Task Receipt_first_rollback_reprices_canceled_sale_and_unequal_later_issues(
        decimal receiptUnitCost, decimal saleCost, decimal saleCorrection) =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(receiptUnitCost: receiptUnitCost,
            expectedSaleCost: saleCost, expectedSaleCorrection: saleCorrection, addLaterIssue: true,
            addSecondLaterIssue: true, varyLaterIssueQuantities: true);

    [Fact]
    public Task Receipt_first_rollback_with_multiple_issues_respects_qa_hold() =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(addLaterIssue: true, addSecondLaterIssue: true,
            testQaHold: true);

    [Fact]
    public Task Receipt_first_rollback_with_multiple_issues_rejects_negative_stock() =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(addLaterIssue: true, addSecondLaterIssue: true,
            testInsufficientStock: true);

    [Fact]
    public Task Receipt_first_repost_with_multiple_issues_rejects_missing_audit_evidence() =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(addLaterIssue: true, addSecondLaterIssue: true,
            tamperIssueBeforeRepost: true);

    [Fact]
    public Task Receipt_first_rollback_with_later_issue_respects_qa_hold() =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(addLaterIssue: true, testQaHold: true);

    [Fact]
    public Task Receipt_first_repost_with_later_issue_rejects_missing_audit_evidence() =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(addLaterIssue: true, tamperIssueBeforeRepost: true);

    [Fact]
    public Task Receipt_first_rollback_with_mixed_receipts_and_issues_rejects_damaged_receipt() =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(addLaterIssue: true, addSecondLaterIssue: true,
            addLaterFixedReceipt: true, damageLaterReceipt: true, mixedPostedIssueCost: 4.391304m,
            mixedRemovedIssueCost: 2.833333m);

    [Theory]
    [InlineData(10, 19, 7, 4.391304, 2.833333)]
    [InlineData(1, 10, -2, 2.434783, 2.833333)]
    public Task Receipt_first_rollback_reprices_canceled_sale_and_mixed_receipts_and_issues(
        decimal receiptUnitCost, decimal saleCost, decimal saleCorrection,
        decimal issueCost, decimal removedIssueCost) =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(receiptUnitCost: receiptUnitCost,
            expectedSaleCost: saleCost, expectedSaleCorrection: saleCorrection, addLaterIssue: true,
            addSecondLaterIssue: true, addLaterFixedReceipt: true,
            mixedPostedIssueCost: issueCost, mixedRemovedIssueCost: removedIssueCost);

    [Theory]
    [InlineData(10, 19, 7, 4.75, 4.375, 91.875, 3, 2.823529, 45.176471)]
    [InlineData(1, 10, -2, 2.5, 2.431818, 51.068182, 3, 2.823529, 45.176471)]
    public Task Receipt_first_rollback_reprices_issues_around_a_later_receipt(
        decimal receiptUnitCost, decimal saleCost, decimal saleCorrection,
        decimal firstIssueCost, decimal secondIssueCost, decimal postedValue,
        decimal firstRemovedCost, decimal secondRemovedCost, decimal removedValue) =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(receiptUnitCost: receiptUnitCost,
            expectedSaleCost: saleCost, expectedSaleCorrection: saleCorrection, addLaterIssue: true,
            addSecondLaterIssue: true, addLaterFixedReceipt: true, interleaveLaterReceipt: true,
            mixedPostedIssueCost: firstIssueCost, secondMixedPostedIssueCost: secondIssueCost,
            mixedRemovedIssueCost: firstRemovedCost, secondMixedRemovedIssueCost: secondRemovedCost,
            mixedPostedValue: postedValue, mixedRemovedValue: removedValue);

    [Fact]
    public Task Receipt_first_rollback_with_mixed_receipts_and_issues_respects_qa_hold() =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(addLaterIssue: true, addSecondLaterIssue: true,
            addLaterFixedReceipt: true, testQaHold: true, mixedPostedIssueCost: 4.391304m,
            mixedRemovedIssueCost: 2.833333m);

    [Fact]
    public Task Receipt_repost_correction_blocks_close_when_undo_evidence_is_missing() =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(repeatReceiptCycle: true, tamperEvidence: "undo-effect");

    [Theory]
    [InlineData(6, 10)]
    [InlineData(5, 11)]
    public Task Receipt_repost_rejects_changed_quantity_or_cost(decimal quantity, decimal unitCost) =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(changedReceiptQuantity: quantity,
            changedReceiptUnitCost: unitCost);

    [Fact]
    public Task Receipt_repost_rejects_damaged_receipt_reversal_history() =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(tamperReceiptHistory: true);

    [Fact]
    public Task Receipt_repost_cycle_respects_active_qa_stock_hold() =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(repeatReceiptCycle: true, testQaHold: true);

    [Theory]
    [InlineData("effect")]
    [InlineData("currency")]
    [InlineData("source-unit")]
    public Task Receipt_reversed_sale_correction_blocks_close_when_evidence_is_invalid(string tamperEvidence) =>
        ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(tamperEvidence: tamperEvidence);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_receipt_rollback_reprices_reversed_sale_once_and_is_atomic()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(barrier, injectSqlFailure: true);
        await AssertSqlReceiptPostedAndRolledBackOnceAsync();
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_receipt_repost_reverses_sale_correction_once_and_is_atomic()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(barrier, injectSqlFailure: true, repeatReceiptCycle: true);
        await using var db = await _factory.CreateDbContextAsync();
        var receipt = await db.IvTrxBatches.SingleAsync(b => b.TrxType == IvTrxTypes.MiscellaneousReceipt);
        var id = receipt.Id.ToString();
        var roots = await db.StockPostings.Where(p => p.SourceModule == "INVENTORY"
            && p.SourceDocumentType == IvTrxTypes.MiscellaneousReceipt && p.SourceDocumentId == id).ToArrayAsync();
        Assert.Equal(3, roots.Count(p => p.PostingRole == "PRIMARY" && p.SealedAtUtc != null));
        Assert.Equal(3, roots.Count(p => p.PostingRole == "REVERSAL" && p.SealedAtUtc != null));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE"));
        Assert.Equal(4, await db.StockReplayEffects.CountAsync(e => e.EffectKind == "SALES_REVERSAL_VALUE_UNDO"));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_same_time_receipt_and_reversed_sale_remain_blocked_atomically()
    {
        await PrepareSqlReceiptFixtureAsync();
        await ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(sameTimeReceipt: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_receipt_first_rollback_reprices_canceled_sale_and_later_issue_atomically()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(barrier, injectSqlFailure: true, addLaterIssue: true);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(3, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.WacIssueReversal));
        Assert.Equal(3, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.WacIssueReplacement));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_receipt_first_rollback_reprices_canceled_sale_and_multiple_later_issues_atomically()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(barrier, injectSqlFailure: true,
            addLaterIssue: true, addSecondLaterIssue: true, varyLaterIssueQuantities: true);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.WacIssueReversal));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.WacIssueReplacement));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_receipt_first_rollback_reprices_issues_around_later_receipt_atomically()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(barrier, injectSqlFailure: true,
            addLaterIssue: true, addSecondLaterIssue: true, addLaterFixedReceipt: true, interleaveLaterReceipt: true,
            mixedPostedIssueCost: 4.75m, secondMixedPostedIssueCost: 4.375m, mixedPostedValue: 91.875m,
            mixedRemovedIssueCost: 3m, secondMixedRemovedIssueCost: 2.823529m, mixedRemovedValue: 45.176471m);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.WacIssueReversal));
        Assert.Equal(6, await db.StockReplayEffects.CountAsync(e => e.EffectKind == StockReplayEffectTypes.WacIssueReplacement));
    }

    private async Task ExerciseReceiptRollbackAfterIsolatedReversedSaleAsync(
        IvMultiWacReceiptSqlServerTests.ReceiptBatchLockBarrier? barrier = null,
        bool injectSqlFailure = false, string? tamperEvidence = null, bool repeatReceiptCycle = false,
        decimal? changedReceiptQuantity = null, decimal? changedReceiptUnitCost = null,
        bool tamperReceiptHistory = false, bool testQaHold = false, bool addLaterIssue = false,
        bool tamperIssueBeforeRepost = false, bool addLaterFixedReceipt = false, bool addSecondLaterIssue = false,
        bool addThirdLaterIssue = false, bool varyLaterIssueQuantities = false, bool testInsufficientStock = false,
        bool damageLaterReceipt = false, decimal? mixedPostedIssueCost = null, decimal? mixedRemovedIssueCost = null,
        bool interleaveLaterReceipt = false, decimal? secondMixedPostedIssueCost = null,
        decimal? secondMixedRemovedIssueCost = null, decimal? mixedPostedValue = null, decimal? mixedRemovedValue = null,
        decimal receiptUnitCost = 10m, decimal expectedSaleCost = 19m, decimal expectedSaleCorrection = 7m,
        bool sameTimeReceipt = false)
    {
        var today = ReplayTestDate();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        }
        var balId = await SeedBalLocAsync(15m, today.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 3m);
            var epoch = await db.StockLedgerEpochs.SingleAsync(e => e.CompanyCode == "DEMO" && e.BranchCode == "HQ"
                && e.Status == StockLedgerEpochStatuses.Active);
            var openingAt = today.AddDays(-5);
            db.StockPostingBranchSequences.Add(new StockPostingBranchSequence
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LastSequence = 1,
                UpdatedAtUtc = DateTime.UtcNow, RowVersion = [1]
            });
            var opening = new StockPosting
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id, PostingSequence = 1,
                RequestId = Guid.NewGuid(), CommandType = "OPENING_SEED", RequestFingerprint = new string('B', 64),
                SourceModule = "INVENTORY", SourceDocumentType = "OPENING", SourceDocumentId = "OPEN-A100",
                SourceDocumentNo = "OPEN-A100", DocumentRevision = 1, PostingRole = "PRIMARY",
                SourceSnapshotJson = "{}", SourceSnapshotHash = new string('C', 64),
                EffectiveAt = openingAt, BusinessDate = openingAt, PeriodKey = openingAt.ToString("yyyy-MM"),
                PostedAtUtc = DateTime.UtcNow, PostedBy = "TEST", SealedAtUtc = DateTime.UtcNow
            };
            db.StockPostings.Add(opening);
            await db.SaveChangesAsync();
            db.StockValuationFacts.Add(new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id, StockPostingId = opening.Id,
                PostingLineNo = 1, SourceLineId = "1", SourceDocumentType = "OPENING",
                SourceDocumentId = "OPEN-A100", SourceDocumentNo = "OPEN-A100", SourceDocumentLine = "1",
                EffectiveAt = openingAt, BusinessDate = openingAt, PeriodKey = openingAt.ToString("yyyy-MM"),
                ItemCode = "A100", BaseUom = "EA", MovementCode = "RECEIPT_IN", Direction = 1,
                BaseQty = 15m, CostMethod = StockCostMethods.MovingAverage, UnitCost = 3m,
                CostAmount = 45m, BaseCostAmount = 45m, BaseCurrency = "MYR",
                ValuationSource = StockValuationSources.OpeningApproved, ValuationStatus = StockValuationStatuses.Valued,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, today, enableBackdatedReplay: true);
        var savedReceipt = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = sameTimeReceipt ? today : today.AddDays(-1), RefNo = "AUTO",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 5m,
                UnitPrice = receiptUnitCost, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(savedReceipt.Succeeded, savedReceipt.ErrorMessage);
        var postedReceipt = await receipt.PostAsync([savedReceipt.BatchNo]);
        Assert.True(postedReceipt.Succeeded, postedReceipt.ErrorMessage);

        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true), currentDate: new FixedCurrentDateService(today));
        invoice.TestHookStockRollbackEffectiveAt = today.AddHours(12);
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m, date: today));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        Assert.True((await invoice.PostAsync([savedInvoice.InvNo!])).Succeeded);
        var saleRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
        Assert.True(saleRollback.Succeeded, saleRollback.ErrorMessage);

        if (sameTimeReceipt)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var receiptHistory = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == savedReceipt.BatchNo
                && h.TrxType == IvTrxTypes.MiscellaneousReceipt && h.EntryRole == "ORIGINAL");
            var saleHistory = await db.IvTrxHistories.SingleAsync(h => h.InvNo == savedInvoice.InvNo
                && h.TrxType == IvTrxTypes.SalesOut && h.EntryRole == "ORIGINAL");
            var owners = await db.StockPostings.Where(p => p.Id == receiptHistory.StockPostingId
                || p.Id == saleHistory.StockPostingId).ToDictionaryAsync(p => p.Id);
            Assert.Equal(receiptHistory.TrxDtTime, saleHistory.TrxDtTime);
            Assert.True(owners[receiptHistory.StockPostingId!.Value].PostingSequence
                < owners[saleHistory.StockPostingId!.Value].PostingSequence);
            var state = await db.StockCostStates.SingleAsync();
            var before = (state.OnHandBaseQty, state.InventoryValue,
                (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty,
                await db.StockValuationFacts.CountAsync(), await db.StockPostings.CountAsync(),
                await db.StockReplayRuns.CountAsync(), await db.StockReplayEffects.CountAsync());
            var refused = await receipt.RollbackAsync([savedReceipt.BatchNo]);
            Assert.False(refused.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            var current = await unchanged.StockCostStates.SingleAsync();
            Assert.Equal(before, (current.OnHandBaseQty, current.InventoryValue,
                (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty,
                await unchanged.StockValuationFacts.CountAsync(), await unchanged.StockPostings.CountAsync(),
                await unchanged.StockReplayRuns.CountAsync(), await unchanged.StockReplayEffects.CountAsync()));
            Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
            var first = new DateTime(today.Year, today.Month, 1);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(unchanged, "DEMO", "HQ", first,
                first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            if (unchanged.Database.IsSqlServer())
            {
                await unchanged.Database.OpenConnectionAsync();
                await using var command = unchanged.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
            }
            return;
        }

        if (addLaterIssue)
        {
            var issueDate = today.AddDays(1);
            int? laterFixedHistoryId = null;
            async Task PostLaterFixedReceiptAsync()
            {
                var laterReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, issueDate, enableBackdatedReplay: true);
                var savedLater = await laterReceipt.SaveNewAsync(new IvMiscReceiptSaveRequest
                {
                    TrxDate = issueDate, RefNo = "AUTO",
                    Lines = [new IvMiscReceiptLineRequest
                    {
                        ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 3m,
                        UnitPrice = 2m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                        IStatus = "ACTIVE", Reason = "ADJ"
                    }]
                });
                Assert.True(savedLater.Succeeded, savedLater.ErrorMessage);
                var laterPosted = await laterReceipt.PostAsync([savedLater.BatchNo]);
                Assert.True(laterPosted.Succeeded, laterPosted.ErrorMessage);
                await using var db = await _factory.CreateDbContextAsync();
                laterFixedHistoryId = await db.IvTrxHistories.Where(h => h.BatchNo == savedLater.BatchNo)
                    .Select(h => h.Id).SingleAsync();
            }
            if (addLaterFixedReceipt && !interleaveLaterReceipt)
                await PostLaterFixedReceiptAsync();
            var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, issueDate, enableBackdatedReplay: true);
            var issueHistoryIds = new List<int>();
            var issueCount = addThirdLaterIssue ? 3 : addSecondLaterIssue ? 2 : 1;
            var issueQuantityTotal = 0m;
            for (var i = 0; i < issueCount; i++)
            {
                if (addLaterFixedReceipt && interleaveLaterReceipt && i == 1)
                    await PostLaterFixedReceiptAsync();
                var issueQuantity = testInsufficientStock ? 8m : varyLaterIssueQuantities && i == 1 ? 2m : 1m;
                var savedIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
                {
                    TrxDate = issueDate,
                    Lines = [new IvMiscIssueLineRequest
                    {
                        FromBalLocId = balId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                        FrLotNo = string.Empty, Quantity = issueQuantity, Uom = "EA", IClassCode = "RAW",
                        IStatus = "ACTIVE", UnitPrice = 3m
                    }]
                });
                Assert.True(savedIssue.Succeeded, savedIssue.ErrorMessage);
                var issued = await issue.PostAsync([savedIssue.BatchNo]);
                Assert.True(issued.Succeeded, issued.ErrorMessage);
                await using var db = await _factory.CreateDbContextAsync();
                issueHistoryIds.Add(await db.IvTrxHistories.Where(h => h.BatchNo == savedIssue.BatchNo)
                    .Select(h => h.Id).SingleAsync());
                issueQuantityTotal += issueQuantity;
            }

            var laterReceiptQty = addLaterFixedReceipt ? 3m : 0m;
            var laterReceiptValue = addLaterFixedReceipt ? 6m : 0m;
            var originalIssueCost = addLaterFixedReceipt
                ? mixedPostedIssueCost ?? throw new InvalidOperationException("Mixed issue cost is required.")
                : expectedSaleCost / 4m;
            var removedIssueCost = addLaterFixedReceipt
                ? mixedRemovedIssueCost ?? throw new InvalidOperationException("Removed mixed issue cost is required.")
                : 3m;
            var postedQuantity = 20m + laterReceiptQty - issueQuantityTotal;
            var removedQuantity = 15m + laterReceiptQty - issueQuantityTotal;
            var postedValue = mixedPostedValue ?? 45m + 5m * receiptUnitCost + laterReceiptValue - issueQuantityTotal * originalIssueCost;
            var removedValue = mixedRemovedValue ?? 45m + laterReceiptValue - issueQuantityTotal * removedIssueCost;
            if (damageLaterReceipt)
            {
                await using (var damaged = await _factory.CreateDbContextAsync())
                    Assert.Equal(1, await damaged.StockValuationFacts.Where(f => f.InventoryHistoryId == laterFixedHistoryId)
                        .ExecuteUpdateAsync(update => update.SetProperty(f => f.SourceDocumentNo, "INVALID")));
                var blocked = await receipt.RollbackAsync([savedReceipt.BatchNo]);
                Assert.False(blocked.Succeeded, "A damaged later receipt was accepted.");
                await using var unchanged = await _factory.CreateDbContextAsync();
                var state = await unchanged.StockCostStates.SingleAsync();
                Assert.Equal((postedQuantity, postedValue), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(postedQuantity, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                    .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
                Assert.Empty(await unchanged.StockReplayEffects.Where(e =>
                    e.EffectKind == StockReplayEffectTypes.WacIssueReplacement).ToArrayAsync());
                return;
            }

            await AssertIssueStateAsync(postedQuantity, postedValue, originalIssueCost, IvBatchStatuses.Posted);
            if (testInsufficientStock)
            {
                var blocked = await receipt.RollbackAsync([savedReceipt.BatchNo]);
                Assert.False(blocked.Succeeded, "Receipt rollback allowed the historical stock balance to become negative.");
                await AssertIssueStateAsync(postedQuantity, postedValue, originalIssueCost, IvBatchStatuses.Posted);
                await using var unchanged = await _factory.CreateDbContextAsync();
                Assert.Empty(await unchanged.StockReplayEffects.Where(e =>
                    e.EffectKind == StockReplayEffectTypes.WacIssueReplacement).ToArrayAsync());
                return;
            }
            if (testQaHold)
            {
                long holdId;
                await using (var db = await _factory.CreateDbContextAsync())
                {
                    var balance = await db.IvBalLocs.SingleAsync(b => b.Id == balId);
                    db.QaPolicies.Add(new QaPolicy
                    {
                        CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                        PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
                    });
                    var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = removedQuantity + 1m };
                    var qaCase = new QaCase
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-RECEIPT-FIRST",
                        CaseDate = today, Status = QaCaseStatuses.Approved, SourceType = QaSourceTypes.InventoryStock,
                        CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [line]
                    };
                    var hold = new QaPhysicalHold
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line, BalLocId = balId,
                        ItemCode = balance.ICode, WarehouseCode = balance.WhCode, LocationCode = balance.LocCode,
                        LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus, ReservedBaseQty = removedQuantity + 1m,
                        Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold,
                        CreatedAtUtc = DateTime.UtcNow
                    };
                    qaCase.PhysicalHolds.Add(hold);
                    db.QaCases.Add(qaCase);
                    await db.SaveChangesAsync();
                    holdId = hold.Uid;
                }
                var qaReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, today,
                    enableBackdatedReplay: true, qaPhysical: new QaPhysicalHoldAuthorizationService());
                var blocked = await qaReceipt.RollbackAsync([savedReceipt.BatchNo]);
                Assert.False(blocked.Succeeded, "Receipt rollback ignored an active QA stock hold.");
                Assert.Contains("Quality holds", blocked.ErrorMessage ?? string.Empty);
                await AssertIssueStateAsync(postedQuantity, postedValue, originalIssueCost, IvBatchStatuses.Posted);
                await using var release = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await release.QaPhysicalHolds.Where(h => h.Uid == holdId)
                    .ExecuteUpdateAsync(update => update.SetProperty(h => h.Status, QaLogicalHoldStatuses.Released)
                        .SetProperty(h => h.ReleasedAtUtc, DateTime.UtcNow)));
            }
            if (injectSqlFailure)
                await AssertFailureIsAtomicAsync(rollback: true);
            for (var iteration = 0; iteration < 2; iteration++)
            {
                var rollback = barrier is not null && iteration == 0
                    ? await RunContendedReceiptAsync(barrier, receipt, savedReceipt.BatchNo, today, rollback: true)
                    : await RollbackAsync();
                Assert.True(rollback.Succeeded, rollback.ErrorMessage);
                await AssertIssueStateAsync(removedQuantity, removedValue, removedIssueCost, IvBatchStatuses.New);
                if (tamperIssueBeforeRepost)
                {
                    await using var db = await _factory.CreateDbContextAsync();
                    var damagedEffect = await db.StockReplayEffects.Where(e =>
                        e.EffectKind == StockReplayEffectTypes.WacIssueReplacement)
                        .OrderByDescending(e => e.Id).Select(e => e.Id).FirstAsync();
                    Assert.Equal(1, await db.StockReplayEffects.Where(e => e.Id == damagedEffect).ExecuteDeleteAsync());
                    Assert.False((await PostAsync()).Succeeded, "A receipt was reposted with missing issue evidence.");
                    var state = await db.StockCostStates.AsNoTracking().SingleAsync();
                    Assert.Equal((removedQuantity, removedValue), (state.OnHandBaseQty, state.InventoryValue));
                    Assert.Equal(removedQuantity, (await db.IvBalLocs.AsNoTracking().SingleAsync(b => b.Id == balId)).StdQty);
                    Assert.Equal(IvBatchStatuses.New, (await db.IvTrxBatches.AsNoTracking()
                        .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
                    var closeStart = new DateTime(today.Year, today.Month, 1);
                    Assert.Equal("Cannot close: a reversed sale has incomplete cost correction evidence.",
                        await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", closeStart,
                            closeStart.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                    return;
                }
                if (iteration == 0 && injectSqlFailure)
                    await AssertFailureIsAtomicAsync(rollback: false);
                if (iteration == 0)
                {
                    var repost = barrier is not null
                        ? await RunContendedReceiptAsync(barrier, receipt, savedReceipt.BatchNo, today, rollback: false)
                        : await PostAsync();
                    Assert.True(repost.Succeeded, repost.ErrorMessage);
                    await AssertIssueStateAsync(postedQuantity, postedValue, originalIssueCost, IvBatchStatuses.Posted);
                }
            }
            return;

            async Task<(bool Succeeded, string? ErrorMessage)> RollbackAsync()
            {
                var result = await receipt.RollbackAsync([savedReceipt.BatchNo]);
                return (result.Succeeded, result.ErrorMessage);
            }

            async Task<(bool Succeeded, string? ErrorMessage)> PostAsync()
            {
                var result = await receipt.PostAsync([savedReceipt.BatchNo]);
                return (result.Succeeded, result.ErrorMessage);
            }

            async Task AssertIssueStateAsync(decimal quantity, decimal value, decimal issueCost, string status)
            {
                await using var db = await _factory.CreateDbContextAsync();
                var state = await db.StockCostStates.SingleAsync();
                Assert.Equal((quantity, value), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(quantity, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(status, (await db.IvTrxBatches.SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
                var histories = await db.IvTrxHistories.Where(h => issueHistoryIds.Contains(h.Id)).ToArrayAsync();
                var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", histories);
                Assert.Equal(issueCount, histories.Length);
                for (var index = 0; index < issueHistoryIds.Count; index++)
                {
                    var history = histories.Single(h => h.Id == issueHistoryIds[index]);
                    var expectedCost = index == 1
                        ? status == IvBatchStatuses.Posted ? secondMixedPostedIssueCost ?? issueCost : secondMixedRemovedIssueCost ?? issueCost
                        : issueCost;
                    Assert.Equal(expectedCost * history.FrStdQty, Assert.Single(active[history.Id]).CostAmount);
                }
                var sale = await db.StockValuationFacts.SingleAsync(f =>
                    f.SourceDocumentType == "SA_INVOICE" && f.MovementCode == "SALE_OUT");
                var saleValues = await db.StockValuationFacts.Where(f => f.OriginalValuationFactId == sale.Id
                    && (f.MovementCode == StockValuationMovementClassifier.ReversedSaleReplayValue
                        || f.MovementCode == StockValuationMovementClassifier.ReversedSaleReplayValueUndo)).ToArrayAsync();
                Assert.Equal(expectedSaleCost, sale.CostAmount);
                Assert.Equal(status == IvBatchStatuses.New ? expectedSaleCost - expectedSaleCorrection : expectedSaleCost,
                    sale.CostAmount - saleValues.Sum(f => f.SignedValue));
                var firstDay = new DateTime(today.Year, today.Month, 1);
                Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", firstDay,
                    firstDay.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                var snapshot = Assert.Single(db.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()).Entity;
                var line = Assert.Single(snapshot.Lines);
                Assert.Equal((quantity, value), (line.ClosingQty, line.ClosingValue));
            }

            async Task AssertFailureIsAtomicAsync(bool rollback)
            {
                var rejectedMovement = rollback ? "SALES_REVERSAL_REPLAY_VALUE" : "SALES_REVERSAL_REPLAY_VALUE_REVERSAL";
                await using (var db = await _factory.CreateDbContextAsync())
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] ADD CONSTRAINT [TestRejectReceiptFirstSale] "
                        + $"CHECK ([MovementCode] <> N'{rejectedMovement}')");
                try
                {
                    var failed = rollback ? await RollbackAsync() : await PostAsync();
                    Assert.False(failed.Succeeded);
                    await AssertIssueStateAsync(rollback ? postedQuantity : removedQuantity, rollback ? postedValue : removedValue,
                        rollback ? originalIssueCost : removedIssueCost, rollback ? IvBatchStatuses.Posted : IvBatchStatuses.New);
                    await using var db = await _factory.CreateDbContextAsync();
                    await db.Database.OpenConnectionAsync();
                    await using var command = db.Database.GetDbConnection().CreateCommand();
                    command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                    Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
                }
                finally
                {
                    await using var db = await _factory.CreateDbContextAsync();
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] DROP CONSTRAINT [TestRejectReceiptFirstSale]");
                }
            }
        }

        await using (var before = await _factory.CreateDbContextAsync())
        {
            var state = await before.StockCostStates.SingleAsync();
            Assert.Equal((20m, 45m + 5m * receiptUnitCost), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(expectedSaleCost, (await before.StockValuationFacts.SingleAsync(f =>
                f.SourceDocumentType == "SA_INVOICE" && f.MovementCode == "SALE_OUT")).CostAmount);
        }
        if (injectSqlFailure)
        {
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] ADD CONSTRAINT [TestRejectSaleCorrection] "
                    + "CHECK ([MovementCode] <> N'SALES_REVERSAL_REPLAY_VALUE')");
            try
            {
                var failed = await receipt.RollbackAsync([savedReceipt.BatchNo]);
                Assert.False(failed.Succeeded);
                await using var unchanged = await _factory.CreateDbContextAsync();
                var state = await unchanged.StockCostStates.SingleAsync();
                Assert.Equal((20m, 45m + 5m * receiptUnitCost), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(20m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                    .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
                Assert.False(await unchanged.StockPostings.AnyAsync(p => p.SourceDocumentType == IvTrxTypes.MiscellaneousReceipt
                    && p.SourceDocumentNo == savedReceipt.BatchNo.ToString() && p.PostingRole == "REVERSAL"));
                Assert.Empty(await unchanged.StockReplayEffects.Where(e =>
                    e.EffectKind == "SALES_REVERSAL_VALUE").ToArrayAsync());
                await unchanged.Database.OpenConnectionAsync();
                await using var command = unchanged.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] DROP CONSTRAINT [TestRejectSaleCorrection]");
            }
        }
        (bool Succeeded, string? ErrorMessage) rolledBack;
        if (barrier is null)
        {
            var result = await receipt.RollbackAsync([savedReceipt.BatchNo]);
            rolledBack = (result.Succeeded, result.ErrorMessage);
        }
        else
            rolledBack = await RunContendedReceiptAsync(barrier, receipt, savedReceipt.BatchNo, today, rollback: true);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await using var after = await _factory.CreateDbContextAsync();
        var finalState = await after.StockCostStates.SingleAsync();
        Assert.Equal((15m, 45m), (finalState.OnHandBaseQty, finalState.InventoryValue));
        Assert.Equal(15m, (await after.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(IvBatchStatuses.New, (await after.IvTrxBatches
            .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
        var corrections = await after.StockValuationFacts.Where(f =>
            f.MovementCode == "SALES_REVERSAL_REPLAY_VALUE").OrderBy(f => f.EffectiveAt).ToArrayAsync();
        Assert.Equal(2, corrections.Length);
        Assert.Equal((0m, expectedSaleCorrection), (corrections[0].SignedQty, corrections[0].SignedValue));
        Assert.Equal((0m, -expectedSaleCorrection), (corrections[1].SignedQty, corrections[1].SignedValue));
        Assert.All(corrections, f => Assert.NotNull(f.OriginalValuationFactId));
        Assert.Equal(2, await after.StockReplayEffects.CountAsync(e =>
            e.EffectKind == "SALES_REVERSAL_VALUE"));
        Assert.True(await StockValuationSnapshotBuilder.ValidateReversedSaleCorrectionsAsync(after,
            "DEMO", "HQ", [corrections[0].StockPostingId], CancellationToken.None));
        var firstDay = new DateTime(today.Year, today.Month, 1);
        Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(after, "DEMO", "HQ", firstDay,
            firstDay.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
        var snapshot = Assert.Single(after.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()).Entity;
        var snapshotLine = Assert.Single(snapshot.Lines);
        Assert.Equal((15m, 45m), (snapshotLine.ClosingQty, snapshotLine.ClosingValue));
        var cogs = await new StockValuationQueryService(_factory, InventoryTenantTestHelper.CreateTenantContext())
            .GetInvoiceCogsAsync(savedInvoice.InvNo!);
        Assert.False(cogs.IsFullyResolved, "A canceled sale must not be reported as active COGS.");
        Assert.Equal(0m, cogs.TotalCogs);
        var diagnostic = await new CostingDiagnosticService(_factory, InventoryTenantTestHelper.CreateTenantContext(), Access().Object)
            .ProveInvoiceCogsAsync(savedInvoice.InvNo!);
        Assert.False(diagnostic.IsFullyProven, "A canceled sale must not pass the COGS diagnostic.");
        Assert.Equal(0m, Assert.Single(diagnostic.Lines).Cogs);
        if (tamperReceiptHistory)
        {
            await using var damage = await _factory.CreateDbContextAsync();
            var historyId = await damage.IvTrxHistories.Where(h => h.BatchNo == savedReceipt.BatchNo
                && h.TrxType == IvTrxTypes.MiscellaneousReceipt && h.EntryRole == "REVERSAL")
                .Select(h => h.Id).SingleAsync();
            Assert.Equal(1, await damage.IvTrxHistories.Where(h => h.Id == historyId)
                .ExecuteUpdateAsync(update => update.SetProperty(h => h.FrStdQty, 4m)));
            try
            {
                Assert.False((await receipt.PostAsync([savedReceipt.BatchNo])).Succeeded,
                    "The receipt was reposted with a damaged physical reversal.");
            }
            finally
            {
                Assert.Equal(1, await damage.IvTrxHistories.Where(h => h.Id == historyId)
                    .ExecuteUpdateAsync(update => update.SetProperty(h => h.FrStdQty, 5m)));
            }
        }
        if (changedReceiptQuantity is decimal changedQuantity && changedReceiptUnitCost is decimal changedCost)
        {
            var edited = await receipt.UpdateAsync(savedReceipt.BatchNo, new IvMiscReceiptSaveRequest
            {
                TrxDate = today.AddDays(-1), RefNo = "AUTO",
                Lines = [new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = changedQuantity,
                    UnitPrice = changedCost, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = "ADJ"
                }]
            });
            Assert.True(edited.Succeeded, edited.ErrorMessage);
            var changedPost = await receipt.PostAsync([savedReceipt.BatchNo]);
            Assert.False(changedPost.Succeeded, "A changed receipt bypassed the sale-correction replay.");
        }
        if (repeatReceiptCycle)
        {
            if (injectSqlFailure)
            {
                await using (var db = await _factory.CreateDbContextAsync())
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] ADD CONSTRAINT [TestRejectSaleUndo] "
                        + "CHECK ([MovementCode] <> N'SALES_REVERSAL_REPLAY_VALUE_REVERSAL')");
                try
                {
                    Assert.False((await receipt.PostAsync([savedReceipt.BatchNo])).Succeeded);
                    await using var unchanged = await _factory.CreateDbContextAsync();
                    var state = await unchanged.StockCostStates.SingleAsync();
                    Assert.Equal((15m, 45m), (state.OnHandBaseQty, state.InventoryValue));
                    Assert.Equal(15m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                    Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                        .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
                    Assert.Empty(await unchanged.StockReplayEffects.Where(e =>
                        e.EffectKind == "SALES_REVERSAL_VALUE_UNDO").ToArrayAsync());
                    await unchanged.Database.OpenConnectionAsync();
                    await using var command = unchanged.Database.GetDbConnection().CreateCommand();
                    command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                    Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
                }
                finally
                {
                    await using var db = await _factory.CreateDbContextAsync();
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE [StockValuationFact] DROP CONSTRAINT [TestRejectSaleUndo]");
                }
            }
            if (barrier is not null && injectSqlFailure)
            {
                barrier.Arm();
                var pendingPost = receipt.PostAsync([savedReceipt.BatchNo]);
                try
                {
                    var reached = await Task.WhenAny(barrier.Reached, pendingPost, Task.Delay(TimeSpan.FromSeconds(30)));
                    Assert.True(reached == barrier.Reached, "The receipt did not reach its lock checkpoint.");
                    // A service draft edit now serializes with posting via the branch lock, so the
                    // stale-plan guard is exercised with a direct cost change that bypasses it.
                    await using var editor = await _factory.CreateDbContextAsync();
                    Assert.Equal(1, await editor.IvTrxBatchDetails
                        .Where(d => d.BatchNo == savedReceipt.BatchNo)
                        .ExecuteUpdateAsync(update => update.SetProperty(d => d.UnitPrice, receiptUnitCost + 1m)));
                }
                finally
                {
                    barrier.Release();
                }
                Assert.False((await pendingPost).Succeeded, "A changed draft was posted after replay planning.");
                await using (var unchanged = await _factory.CreateDbContextAsync())
                {
                    var state = await unchanged.StockCostStates.SingleAsync();
                    Assert.Equal((15m, 45m), (state.OnHandBaseQty, state.InventoryValue));
                    Assert.Empty(await unchanged.StockReplayEffects.Where(e =>
                        e.EffectKind == "SALES_REVERSAL_VALUE_UNDO").ToArrayAsync());
                }
                await using (var restore = await _factory.CreateDbContextAsync())
                    Assert.Equal(1, await restore.IvTrxBatchDetails
                        .Where(d => d.BatchNo == savedReceipt.BatchNo)
                        .ExecuteUpdateAsync(update => update.SetProperty(d => d.UnitPrice, receiptUnitCost)));
            }
            for (var iteration = 0; iteration < 2; iteration++)
            {
                var posted = barrier is not null && iteration == 0
                    ? await RunContendedReceiptAsync(barrier, receipt, savedReceipt.BatchNo, today, rollback: false)
                    : await PostReceiptForCycleAsync();
                Assert.True(posted.Succeeded, posted.ErrorMessage);
                await using (var reposted = await _factory.CreateDbContextAsync())
                {
                    var state = await reposted.StockCostStates.SingleAsync();
                    Assert.Equal((20m, 45m + 5m * receiptUnitCost), (state.OnHandBaseQty, state.InventoryValue));
                    Assert.Equal(20m, (await reposted.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                    Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(reposted, "DEMO", "HQ", firstDay,
                        firstDay.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                    var line = Assert.Single(Assert.Single(reposted.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()).Entity.Lines);
                    Assert.Equal((20m, 45m + 5m * receiptUnitCost), (line.ClosingQty, line.ClosingValue));
                }
                if (iteration == 0)
                {
                    var crossedSale = await invoice.PostAsync([savedInvoice.InvNo!]);
                    Assert.False(crossedSale.Succeeded, "A sale crossed the earlier cancellation without historical replay.");
                    Assert.Contains("reversed-sale cost correction", crossedSale.ErrorMessage ?? string.Empty);
                    await using var unchangedSale = await _factory.CreateDbContextAsync();
                    var state = await unchangedSale.StockCostStates.SingleAsync();
                    Assert.Equal((20m, 45m + 5m * receiptUnitCost), (state.OnHandBaseQty, state.InventoryValue));
                    Assert.Equal(20m, (await unchangedSale.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                    var activeReceipt = await unchangedSale.IvTrxHistories.SingleAsync(h =>
                        h.BatchNo == savedReceipt.BatchNo && h.EntryRole == "ORIGINAL"
                        && !unchangedSale.IvTrxHistories.Any(r => r.ReversesHistoryId == h.Id));
                    var owner = await unchangedSale.StockPostings.SingleAsync(p => p.Id == activeReceipt.StockPostingId);
                    var key = new StockReplayEventKey(owner.EffectiveAt, StockReplayEventKey.OrdinaryClass,
                        owner.PostingSequence, $"H{activeReceipt.Id:D10}", 0);
                    var refusedTail = await Assert.ThrowsAsync<StockLedgerException>(() =>
                        StockReplayWacFinancialTailReader.ReadLaterAsync(unchangedSale, "DEMO", "HQ", "A100", key));
                    Assert.Contains("reversed-sale cost correction", refusedTail.Error.Message);
                }
                if (testQaHold && iteration == 0)
                {
                    long holdId;
                    await using (var qaDb = await _factory.CreateDbContextAsync())
                    {
                        var balance = await qaDb.IvBalLocs.SingleAsync(b => b.Id == balId);
                        qaDb.QaPolicies.Add(new QaPolicy
                        {
                            CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                            PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
                        });
                        var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 16m };
                        var qaCase = new QaCase
                        {
                            CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-REPOST-HOLD",
                            CaseDate = today, Status = QaCaseStatuses.Approved, SourceType = QaSourceTypes.InventoryStock,
                            CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [line]
                        };
                        var hold = new QaPhysicalHold
                        {
                            CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line, BalLocId = balId,
                            ItemCode = balance.ICode, WarehouseCode = balance.WhCode, LocationCode = balance.LocCode,
                            LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus, ReservedBaseQty = 16m,
                            Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold,
                            CreatedAtUtc = DateTime.UtcNow
                        };
                        qaCase.PhysicalHolds.Add(hold);
                        qaDb.QaCases.Add(qaCase);
                        await qaDb.SaveChangesAsync();
                        holdId = hold.Uid;
                    }
                    var qaReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, today,
                        enableBackdatedReplay: true, qaPhysical: new QaPhysicalHoldAuthorizationService());
                    var blocked = await qaReceipt.RollbackAsync([savedReceipt.BatchNo]);
                    Assert.False(blocked.Succeeded, "Receipt rollback ignored an active QA stock hold.");
                    Assert.Contains("Quality holds", blocked.ErrorMessage ?? string.Empty);
                    await using (var unchanged = await _factory.CreateDbContextAsync())
                    {
                        var state = await unchanged.StockCostStates.SingleAsync();
                        Assert.Equal((20m, 45m + 5m * receiptUnitCost), (state.OnHandBaseQty, state.InventoryValue));
                        Assert.Equal(20m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                        Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                            .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
                        Assert.Equal(2, await unchanged.StockReplayEffects.CountAsync(e =>
                            e.EffectKind == "SALES_REVERSAL_VALUE_UNDO"));
                        Assert.Equal(1, await unchanged.QaPhysicalHolds.Where(h => h.Uid == holdId)
                            .ExecuteUpdateAsync(update => update.SetProperty(h => h.Status, QaLogicalHoldStatuses.Released)
                                .SetProperty(h => h.ReleasedAtUtc, DateTime.UtcNow)));
                    }
                }
                var rerollback = barrier is not null && iteration == 0
                    ? await RunContendedReceiptAsync(barrier, receipt, savedReceipt.BatchNo, today, rollback: true)
                    : await RollbackReceiptForCycleAsync();
                Assert.True(rerollback.Succeeded, rerollback.ErrorMessage);
                await using var restored = await _factory.CreateDbContextAsync();
                Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(restored, "DEMO", "HQ", firstDay,
                    firstDay.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                var restoredLine = Assert.Single(Assert.Single(restored.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()).Entity.Lines);
                Assert.Equal((15m, 45m), (restoredLine.ClosingQty, restoredLine.ClosingValue));
            }

            async Task<(bool Succeeded, string? ErrorMessage)> PostReceiptForCycleAsync()
            {
                var result = await receipt.PostAsync([savedReceipt.BatchNo]);
                return (result.Succeeded, result.ErrorMessage);
            }

            async Task<(bool Succeeded, string? ErrorMessage)> RollbackReceiptForCycleAsync()
            {
                var result = await receipt.RollbackAsync([savedReceipt.BatchNo]);
                return (result.Succeeded, result.ErrorMessage);
            }
        }
        var invoiceRepost = await invoice.PostAsync([savedInvoice.InvNo!]);
        Assert.False(invoiceRepost.Succeeded, "The invoice was reposted across an unresolved historical correction.");
        // A different stock-writing module can reach the shared valuation
        // service without using the receipt or sales entry-point guards.
        var otherCommand = new StockPostingCommand
        {
            RequestId = Guid.NewGuid(), CommandType = "TEST_OTHER_STOCK_WRITER",
            SourceModule = "INVENTORY", SourceDocumentType = "TEST_OTHER",
            SourceDocumentId = "OTHER", SourceDocumentNo = "OTHER", DocumentRevision = 1,
            PostingRole = "PRIMARY", EffectiveAt = today.AddDays(-1),
            Evidence = StockPostingFingerprint.Create(new { type = "other-stock-writer" }, new { today })
        };
        var otherResult = await InventoryLedgerTestFixture.CreateCoordinator(_factory).ExecuteAsync(
            otherCommand, (context, _) =>
            {
                var history = new IvTrxHistory
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = -999, TrxLineNo = 1,
                    TrxType = IvTrxTypes.MiscellaneousIssue, BatchStatus = IvBatchStatuses.Posted,
                    ICode = "A100", IStatus = "ACTIVE", FromBalLocId = balId,
                    FrWarehouse = "MAIN", FrLocation = "BIN1", FrStdQty = 1m, FrStdUom = "EA",
                    CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
                };
                new IvInventoryHistoryWriter().StampGeneration(context, [history], 1);
                context.Db.IvTrxHistories.Add(history);
                return Task.FromResult(0);
            });
        Assert.False(otherResult.Succeeded, "Another stock writer crossed an unresolved sale correction.");
        Assert.Contains("reversed-sale cost correction", otherResult.Error?.Message ?? string.Empty);
        var valueResult = await InventoryLedgerTestFixture.CreateCoordinator(_factory).ExecuteAsync(
            otherCommand with { RequestId = Guid.NewGuid(), CommandType = "TEST_VALUE_WRITER",
                SourceDocumentType = "TEST_VALUE", SourceDocumentId = "VALUE", SourceDocumentNo = "VALUE" },
            async (context, ct) =>
            {
                await new StockValueAdjustmentWriter().AppendAsync(context,
                    [new StockValueAdjustmentRequest(1, 0, "A100", "EA", 1m, 1,
                        "TEST_VALUE", StockValuationSources.MovingAverage)], ct);
                return 0;
            });
        Assert.False(valueResult.Succeeded, "A value adjustment crossed an unresolved sale correction.");
        Assert.Contains("reversed-sale cost correction", valueResult.Error?.Message ?? string.Empty);

        // A new event at the cancellation's exact time follows its original
        // owner sequence. It and its own reversal must remain usable.
        var afterCommand = otherCommand with
        {
            RequestId = Guid.NewGuid(), CommandType = "TEST_LATER_VALUE",
            SourceDocumentType = "TEST_LATER_VALUE", SourceDocumentId = "LATER", SourceDocumentNo = "LATER",
            EffectiveAt = corrections[1].EffectiveAt
        };
        var coordinator = InventoryLedgerTestFixture.CreateCoordinator(_factory);
        var afterResult = await coordinator.ExecuteAsync(afterCommand, async (context, ct) =>
        {
            await new StockValueAdjustmentWriter().AppendAsync(context,
                [new StockValueAdjustmentRequest(1, 0, "A100", "EA", 1m, 1,
                    "ADJUST_IN", StockValuationSources.MovingAverage)], ct);
            return 0;
        });
        Assert.True(afterResult.Succeeded, afterResult.Error?.Message);
        long laterValueId;
        await using (var valueDb = await _factory.CreateDbContextAsync())
            laterValueId = await valueDb.StockValuationFacts.Where(f => f.StockPostingId == afterResult.StockPostingId)
                .Select(f => f.Id).SingleAsync();
        var afterReverse = await coordinator.ExecuteAsync(afterCommand with
        {
            RequestId = Guid.NewGuid(), CommandType = "TEST_LATER_VALUE_REVERSAL",
            PostingRole = "REVERSAL", ReversesPostingId = afterResult.StockPostingId
        }, async (context, ct) =>
        {
            await new StockValueAdjustmentWriter().AppendAsync(context,
                [new StockValueAdjustmentRequest(1, 0, "A100", "EA", 1m, -1,
                    "ADJUST_IN_REVERSAL", StockValuationSources.OriginalReversal,
                    OriginalValuationFactId: laterValueId, ReversesValuationFactId: laterValueId)], ct);
            return 0;
        });
        Assert.True(afterReverse.Succeeded, afterReverse.Error?.Message);
        await using (var unchanged = await _factory.CreateDbContextAsync())
        {
            var state = await unchanged.StockCostStates.SingleAsync();
            Assert.Equal((15m, 45m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(15m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
            Assert.Equal(SaInvoiceStatuses.New, (await unchanged.SaInvoices
                .SingleAsync(i => i.InvNo == savedInvoice.InvNo)).Status);
        }
        // The inquiry must not treat a value-only leg as a shipment if a
        // posted invoice has no active outbound generation.
        await using (var reportSetup = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(1, await reportSetup.SaInvoices.Where(i => i.InvNo == savedInvoice.InvNo)
                .ExecuteUpdateAsync(update => update.SetProperty(i => i.Status, SaInvoiceStatuses.Posted)));
            try
            {
                var report = await new SalesGrossProfitInquiryService(_factory, InventoryTenantTestHelper.CreateTenantContext())
                    .SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo });
                var row = Assert.Single(report.Rows);
                Assert.False(row.CogsResolved);
                Assert.Null(row.Cogs);
            }
            finally
            {
                await reportSetup.SaInvoices.Where(i => i.InvNo == savedInvoice.InvNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(i => i.Status, SaInvoiceStatuses.New));
            }
        }
        if (tamperEvidence is not null)
        {
            await using var corrupt = await _factory.CreateDbContextAsync();
            if (tamperEvidence == "effect")
                Assert.Equal(1, await corrupt.StockReplayEffects.Where(e => e.EffectKind == "SALES_REVERSAL_VALUE"
                    && e.AffectedEntityId == corrections[0].Id).ExecuteDeleteAsync());
            else if (tamperEvidence == "undo-effect")
            {
                var id = await corrupt.StockReplayEffects.Where(e => e.EffectKind == "SALES_REVERSAL_VALUE_UNDO")
                    .Select(e => e.Id).FirstAsync();
                Assert.Equal(1, await corrupt.StockReplayEffects.Where(e => e.Id == id).ExecuteDeleteAsync());
            }
            else if (tamperEvidence == "currency")
                Assert.Equal(1, await corrupt.StockValuationFacts.Where(f => f.Id == corrections[0].Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(f => f.TransactionCurrency, "USD")));
            else if (tamperEvidence == "source-unit")
                Assert.Equal(1, await corrupt.StockValuationFacts.Where(f => f.Id == corrections[0].OriginalValuationFactId)
                    .ExecuteUpdateAsync(update => update.SetProperty(f => f.UnitCost, f => f.UnitCost + 1m)));
            else
                throw new InvalidOperationException("Unknown correction evidence tamper.");
            Assert.True(await InventoryValuationService.HasBlockingReversedSaleCorrectionsAsync(
                corrupt, "DEMO", "HQ", ["A100"], corrections[1].EffectiveAt, long.MaxValue, CancellationToken.None));
            var refused = await StockValuationSnapshotBuilder.AppendAsync(corrupt, "DEMO", "HQ", firstDay,
                firstDay.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None);
            Assert.Equal("Cannot close: a reversed sale has incomplete cost correction evidence.", refused);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Backdated_goods_receipt_with_reversed_sale_requires_unchanged_sale_cost(bool receiptFirst, bool changesCost)
    {
        var today = ReplayTestDate();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        }
        var balId = await SeedBalLocAsync(15m, today.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 3m);
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST", PoRelNo = 1,
                PoDate = today.AddDays(-2), Status = "NEW", VendCode = "SUP01", CurCode = "MYR", RowVersion = [1],
                Details = [new PoOrderDetail
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST", PoRelNo = 1,
                    Line = 1, ICode = "A100", PoQty = 10m, PoPurQty = 10m, PoUnitPrice = changesCost ? 10m : 3m,
                    NetAmount = changesCost ? 100m : 30m, PurchaseUom = "EA", StdUom = "EA", PackSz = 1m,
                    CurCode = "MYR", ToWarehouse = "MAIN"
                }]
            });
            await db.SaveChangesAsync();
        }
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true), currentDate: new FixedCurrentDateService(today));
        invoice.TestHookStockRollbackEffectiveAt = today.AddHours(12);
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m, date: today));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        Assert.True((await invoice.PostAsync([savedInvoice.InvNo!])).Succeeded);

        var goods = new IvGoodsReceiptService(_factory, InventoryTenantTestHelper.CreateTenantContext(),
            Access().Object, new RunningNumberService(), new FixedCurrentDateService(today),
            new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(),
            InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var saved = await goods.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = today.AddDays(-1),
            Lines = [new IvGoodsReceiptLineRequest
            {
                PoNo = "PO-TEST", PoRelNo = 1, PoLineNo = 1,
                ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 5m
            }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        if (receiptFirst)
        {
            var posted = await goods.PostAsync([saved.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        var saleRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
        Assert.True(saleRollback.Succeeded, saleRollback.ErrorMessage);
        (decimal Quantity, decimal Value, decimal Physical, decimal Received, string Status, int Postings) before;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync();
            before = (state.OnHandBaseQty, state.InventoryValue,
                (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty,
                (await db.PoOrderDetails.SingleAsync()).RecvQty,
                (await db.IvTrxBatches.SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus,
                await db.StockPostings.CountAsync());
        }
        var receiptResult = receiptFirst ? await goods.RollbackAsync([saved.BatchNo]) : await goods.PostAsync([saved.BatchNo]);
        if (!changesCost)
        {
            Assert.True(receiptResult.Succeeded, receiptResult.ErrorMessage);
            if (!receiptFirst)
            {
                await using (var posted = await _factory.CreateDbContextAsync())
                {
                    var state = await posted.StockCostStates.SingleAsync();
                    Assert.Equal((20m, 60m), (state.OnHandBaseQty, state.InventoryValue));
                    Assert.Equal(5m, (await posted.PoOrderDetails.SingleAsync()).RecvQty);
                }
                var rolledBack = await goods.RollbackAsync([saved.BatchNo]);
                Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
            }
            await using var restored = await _factory.CreateDbContextAsync();
            var finalState = await restored.StockCostStates.SingleAsync();
            Assert.Equal((15m, 45m), (finalState.OnHandBaseQty, finalState.InventoryValue));
            Assert.Equal(15m, (await restored.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(0m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(IvBatchStatuses.New, (await restored.IvTrxBatches
                .SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus);
            return;
        }
        Assert.False(receiptResult.Succeeded);
        await using var unchanged = await _factory.CreateDbContextAsync();
        var unchangedState = await unchanged.StockCostStates.SingleAsync();
        Assert.Equal(before, (unchangedState.OnHandBaseQty, unchangedState.InventoryValue,
            (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty,
            (await unchanged.PoOrderDetails.SingleAsync()).RecvQty,
            (await unchanged.IvTrxBatches.SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus,
            await unchanged.StockPostings.CountAsync()));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_goods_receipt_with_neutral_reversed_sale_posts_and_rolls_back()
    {
        await PrepareSqlReceiptFixtureAsync();
        await Backdated_goods_receipt_with_reversed_sale_requires_unchanged_sale_cost(false, false);
        await using var db = await _factory.CreateDbContextAsync();
        var receipt = await db.IvTrxBatches.SingleAsync(b => b.TrxType == IvTrxTypes.GoodsReceive);
        Assert.Equal(1, receipt.PostedCount);
        Assert.Equal(1, receipt.RollbackCount);
        var roots = await db.StockPostings.Where(p => p.SourceDocumentType == IvTrxTypes.GoodsReceive
            && p.SourceDocumentNo == receipt.BatchNo.ToString()).ToArrayAsync();
        Assert.Equal(2, roots.Length);
        Assert.Single(roots, p => p.PostingRole == "PRIMARY" && p.SealedAtUtc != null);
        Assert.Single(roots, p => p.PostingRole == "REVERSAL" && p.SealedAtUtc != null);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_receipt_with_reversed_sale_and_later_issue()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseReversedSaleWithLaterIssueAsync(false, false, false, false, barrier);
        await AssertSqlReceiptPostedAndRolledBackOnceAsync();
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_reversed_sale_rejects_changed_invoice()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseReversedSaleWithLaterIssueAsync(false, false, false, false, barrier, editAfterPlanning: true);
        await AssertSqlReceiptPostedAndRolledBackOnceAsync();
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_backdated_reversed_sale_does_not_wait_for_invoice_lock()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseReversedSaleWithLaterIssueAsync(false, false, false, false, barrier, invoiceLockHeld: true);
        await AssertSqlReceiptPostedAndRolledBackOnceAsync();
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_singleline_receipt_with_reversed_sale_waits_safely()
    {
        var barrier = await PrepareSqlReceiptFixtureAsync();
        await ExerciseReversedSaleWithLaterIssueAsync(false, false, false, false, barrier,
            invoiceLockHeld: true, singleLine: true);
        await AssertSqlReceiptPostedAndRolledBackOnceAsync();
    }

    private async Task ExerciseReversedSaleWithLaterIssueAsync(
        bool postReceiptFirst, bool changesSaleCost, bool damageReversal, bool insufficientDuringSale,
        IvMultiWacReceiptSqlServerTests.ReceiptBatchLockBarrier? contentionBarrier = null,
        bool editAfterPlanning = false, bool invoiceLockHeld = false, bool singleLine = false,
        bool noLaterIssue = false, bool replayEnabled = true, bool saleBeforeReceipt = false,
        bool overlappingValueAdjustment = false)
    {
        var today = ReplayTestDate();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        }
        var openingQty = insufficientDuringSale ? 4m : 15m;
        var balId = await SeedBalLocAsync(openingQty, today.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", openingQty, 3m);
        }
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true), currentDate: new FixedCurrentDateService(today));
        invoice.TestHookStockRollbackEffectiveAt = today.AddHours(12);
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m,
            date: saleBeforeReceipt ? today.AddDays(-1) : today));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        Assert.True((await invoice.PostAsync([savedInvoice.InvNo!])).Succeeded);

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, today, enableBackdatedReplay: replayEnabled);
        IvMiscReceiptLineRequest ReceiptLine(decimal quantity) => new()
        {
            ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = quantity,
            UnitPrice = changesSaleCost ? 10m : 3m, PriceConfirmed = true,
            Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
        };
        var savedReceipt = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = saleBeforeReceipt ? today : today.AddDays(-1), RefNo = "AUTO",
            Lines = singleLine ? [ReceiptLine(5m)] : [ReceiptLine(2m), ReceiptLine(3m)]
        });
        Assert.True(savedReceipt.Succeeded, savedReceipt.ErrorMessage);
        var checkedStaleEdit = false;
        var checkedBusyInvoice = false;
        async Task<(bool Succeeded, string? ErrorMessage)> RunReceiptAsync(bool rollback)
        {
            if (contentionBarrier is not null)
            {
                if (invoiceLockHeld && !rollback && !checkedBusyInvoice)
                {
                    checkedBusyInvoice = true;
                    contentionBarrier.Arm();
                    var pending = receipt.PostAsync([savedReceipt.BatchNo]);
                    try
                    {
                        var reached = await Task.WhenAny(contentionBarrier.Reached, pending,
                            Task.Delay(TimeSpan.FromSeconds(30)));
                        if (reached == pending)
                            Assert.Fail($"The receipt ended before the lock checkpoint: {(await pending).ErrorMessage}");
                        Assert.True(reached == contentionBarrier.Reached, "The receipt lock checkpoint was not reached.");
                        await using var locker = await _factory.CreateDbContextAsync();
                        await using var lockTransaction = await locker.Database.BeginTransactionAsync();
                        var lockedInvoice = await locker.SaInvoices.FromSqlInterpolated($@"SELECT * FROM dbo.SaInvoice WITH (UPDLOCK, HOLDLOCK)
                            WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND InvNo = {savedInvoice.InvNo}")
                            .AsNoTracking().SingleAsync();
                        Assert.Equal(savedInvoice.InvNo, lockedInvoice.InvNo);
                        contentionBarrier.Release();
                        var completed = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(5)));
                        Assert.True(completed == pending, "The receipt waited for a locked invoice while holding the stock lock.");
                        var busy = await pending;
                        Assert.False(busy.Succeeded);
                        Assert.Contains("Retry", busy.ErrorMessage);
                        await lockTransaction.RollbackAsync();
                    }
                    finally
                    {
                        contentionBarrier.Release();
                    }
                    await using var unchanged = await _factory.CreateDbContextAsync();
                    Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                        .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
                    var state = await unchanged.StockCostStates.SingleAsync();
                    Assert.Equal((13m, 39m), (state.OnHandBaseQty, state.InventoryValue));
                    Assert.Equal(13m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                    Assert.False(await unchanged.StockPostings.AnyAsync(p => p.SourceDocumentType == IvTrxTypes.MiscellaneousReceipt
                        && p.SourceDocumentNo == savedReceipt.BatchNo.ToString()));
                }
                if (editAfterPlanning && !rollback && !checkedStaleEdit)
                {
                    checkedStaleEdit = true;
                    contentionBarrier.Arm();
                    var pending = receipt.PostAsync([savedReceipt.BatchNo]);
                    try
                    {
                        var reached = await Task.WhenAny(contentionBarrier.Reached, pending,
                            Task.Delay(TimeSpan.FromSeconds(30)));
                        if (reached == pending)
                            Assert.Fail($"The receipt ended before the edit checkpoint: {(await pending).ErrorMessage}");
                        Assert.True(reached == contentionBarrier.Reached, "The receipt edit checkpoint was not reached.");
                        await using var edit = await _factory.CreateDbContextAsync();
                        Assert.Equal(1, await edit.SaInvoiceDetails.Where(d => d.InvNo == savedInvoice.InvNo)
                            .ExecuteUpdateAsync(update => update.SetProperty(d => d.StdQty, 5m)));
                    }
                    finally
                    {
                        contentionBarrier.Release();
                    }
                    var stale = await pending;
                    Assert.False(stale.Succeeded);
                    await using (var unchanged = await _factory.CreateDbContextAsync())
                    {
                        Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                            .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
                        var state = await unchanged.StockCostStates.SingleAsync();
                        Assert.Equal((13m, 39m), (state.OnHandBaseQty, state.InventoryValue));
                        Assert.Equal(13m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                        Assert.False(await unchanged.StockPostings.AnyAsync(p => p.SourceDocumentType == IvTrxTypes.MiscellaneousReceipt
                            && p.SourceDocumentNo == savedReceipt.BatchNo.ToString()));
                        Assert.Equal(1, await unchanged.SaInvoiceDetails.Where(d => d.InvNo == savedInvoice.InvNo)
                            .ExecuteUpdateAsync(update => update.SetProperty(d => d.StdQty, 4m)));
                    }
                }
                return await RunContendedReceiptAsync(contentionBarrier, receipt, savedReceipt.BatchNo, today, rollback);
            }
            var result = rollback ? await receipt.RollbackAsync([savedReceipt.BatchNo]) : await receipt.PostAsync([savedReceipt.BatchNo]);
            return (result.Succeeded, result.ErrorMessage);
        }
        if (postReceiptFirst)
        {
            var posted = await RunReceiptAsync(rollback: false);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        var saleRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
        Assert.True(saleRollback.Succeeded, saleRollback.ErrorMessage);
        if (overlappingValueAdjustment)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var sale = await db.IvTrxHistories.SingleAsync(h => h.InvNo == savedInvoice.InvNo && h.EntryRole == "ORIGINAL");
            var reversal = await db.IvTrxHistories.SingleAsync(h => h.ReversesHistoryId == sale.Id);
            var original = new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = sale.LedgerEpochId!.Value,
                StockPostingId = sale.StockPostingId!.Value, PostingLineNo = 999, SourceLineId = "TEST",
                SourceDocumentType = "PO_INVOICE", SourceDocumentId = "TEST", SourceDocumentNo = "TEST",
                EffectiveAt = today.AddDays(-1).AddHours(1), BusinessDate = today.AddDays(-1),
                PeriodKey = today.ToString("yyyyMM"), ItemCode = "A100", BaseUom = "EA",
                MovementCode = "PURCHASE_ADJUSTMENT", Direction = 1, BaseQty = 0m,
                CostMethod = StockCostMethods.MovingAverage, CostAmount = 1m, BaseCostAmount = 1m,
                ValuationSource = StockValuationSources.PurchasePriceVariance,
                ValuationStatus = StockValuationStatuses.Valued, CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            };
            db.StockValuationFacts.Add(original);
            await db.SaveChangesAsync();
            db.StockValuationFacts.Add(new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = sale.LedgerEpochId.Value,
                StockPostingId = reversal.StockPostingId!.Value, PostingLineNo = 999, SourceLineId = "TEST",
                SourceDocumentType = "PO_INVOICE", SourceDocumentId = "TEST", SourceDocumentNo = "TEST",
                EffectiveAt = today, BusinessDate = today, PeriodKey = today.ToString("yyyyMM"),
                ItemCode = "A100", BaseUom = "EA", MovementCode = "PURCHASE_ADJUSTMENT_REVERSAL",
                Direction = -1, BaseQty = 0m, CostMethod = StockCostMethods.MovingAverage,
                CostAmount = 1m, BaseCostAmount = 1m, ValuationSource = StockValuationSources.OriginalReversal,
                ValuationStatus = StockValuationStatuses.Reversed, ReversesValuationFactId = original.Id,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, today,
            enableBackdatedReplay: true);
        int? issueBatchNo = null;
        if (!noLaterIssue)
        {
            var savedIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = today,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = balId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    FrLotNo = string.Empty, Quantity = 2m, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", UnitPrice = 3m
                }]
            });
            Assert.True(savedIssue.Succeeded, savedIssue.ErrorMessage);
            issueBatchNo = savedIssue.BatchNo;
            var postedIssue = await issue.PostAsync([savedIssue.BatchNo]);
            Assert.True(postedIssue.Succeeded, postedIssue.ErrorMessage);
        }
        var quantityAfterIssue = openingQty - (noLaterIssue ? 0m : 2m);
        if (damageReversal)
        {
            await using var corrupt = await _factory.CreateDbContextAsync();
            var reversal = await corrupt.StockValuationFacts.AsNoTracking().SingleAsync(f => f.SourceDocumentType == "SA_INVOICE"
                && f.ReversesValuationFactId != null && f.StockPosting!.PostingRole == "REVERSAL");
            await corrupt.StockValuationFacts.Where(f => f.Id == reversal.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(f => f.CostAmount, reversal.CostAmount + 1m));
        }
        var supportedLateRepricing = changesSaleCost && !postReceiptFirst && singleLine && noLaterIssue
            && !damageReversal && !insufficientDuringSale && replayEnabled && !saleBeforeReceipt && !overlappingValueAdjustment;
        var shouldReject = changesSaleCost && !supportedLateRepricing || damageReversal || insufficientDuringSale || !replayEnabled
            || saleBeforeReceipt || overlappingValueAdjustment;
        if (!postReceiptFirst)
        {
            var posted = await RunReceiptAsync(rollback: false);
            if (shouldReject)
            {
                Assert.False(posted.Succeeded);
                await using var unchanged = await _factory.CreateDbContextAsync();
                Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches.SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
                Assert.Equal((quantityAfterIssue, quantityAfterIssue * 3m), ((await unchanged.StockCostStates.SingleAsync()).OnHandBaseQty,
                    (await unchanged.StockCostStates.SingleAsync()).InventoryValue));
                Assert.Equal(quantityAfterIssue, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.False(await unchanged.StockPostings.AnyAsync(p => p.SourceDocumentType == IvTrxTypes.MiscellaneousReceipt
                    && p.SourceDocumentNo == savedReceipt.BatchNo.ToString()));
                return;
            }
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        if (!shouldReject)
        {
            await using var posted = await _factory.CreateDbContextAsync();
            var state = await posted.StockCostStates.SingleAsync();
            Assert.Equal((quantityAfterIssue + 5m, quantityAfterIssue * 3m + (supportedLateRepricing ? 50m : 15m)),
                (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(quantityAfterIssue + 5m, (await posted.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            if (issueBatchNo is int issuedBatch)
            {
                var issueHistory = await posted.IvTrxHistories.SingleAsync(h => h.BatchNo == issuedBatch && h.EntryRole == "ORIGINAL");
                var issueFacts = await StockReplayValuationGenerationResolver.ResolveAsync(posted, "DEMO", "HQ", [issueHistory]);
                Assert.Equal(6m, Assert.Single(issueFacts[issueHistory.Id]).CostAmount);
            }
        }
        var rolledBackReceipt = await RunReceiptAsync(rollback: true);
        if (shouldReject)
        {
            Assert.False(rolledBackReceipt.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches.SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
            var state = await unchanged.StockCostStates.SingleAsync();
            Assert.Equal(insufficientDuringSale ? (7m, 21m) : changesSaleCost
                    ? noLaterIssue ? (20m, 95m) : (18m, 85.5m)
                    : (quantityAfterIssue + 5m, (quantityAfterIssue + 5m) * 3m),
                (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(quantityAfterIssue + 5m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.False(await unchanged.StockPostings.AnyAsync(p => p.SourceDocumentType == IvTrxTypes.MiscellaneousReceipt
                && p.SourceDocumentNo == savedReceipt.BatchNo.ToString() && p.PostingRole == "REVERSAL"));
            return;
        }
        Assert.True(rolledBackReceipt.Succeeded, rolledBackReceipt.ErrorMessage);
        await using (var restored = await _factory.CreateDbContextAsync())
        {
            var state = await restored.StockCostStates.SingleAsync();
            Assert.Equal((quantityAfterIssue, quantityAfterIssue * 3m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(quantityAfterIssue, (await restored.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        }
        if (issueBatchNo is int batchToRollBack)
        {
            var issueRollback = await issue.RollbackAsync([batchToRollBack]);
            Assert.True(issueRollback.Succeeded, issueRollback.ErrorMessage);
        }
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(45m, (await final.StockCostStates.SingleAsync()).InventoryValue);
    }

    private async Task ExerciseBackdatedWacReceiptBeforeInvoiceAsync(
        bool rollbackInvoiceFirst, int dependencyStage, int receiptShape, bool secondInvoice = false)
    {
        var balId = await SeedBalLocAsync(15m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 3m);
            if (receiptShape == 2)
            {
                db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ",
                    WarehouseCode = "MAIN", LocCode = "BIN2", IsActive = true });
                db.IvBalLocs.Add(new IvBalLoc { CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                    WhCode = "MAIN", LocCode = "BIN2", LotNo = "", IStatus = "ACTIVE", StdQty = 0m,
                    StdUom = "EA", TransDate = FixedToday.AddDays(-5) });
                await db.SaveChangesAsync();
            }
            if (receiptShape is 3 or 4)
            {
                db.IvStockMasters.Add(new IvStockMaster { CompanyCode = "DEMO", ICode = "B100", IDesc = "Second item",
                    IClassCode = "RAW", StdUom = "EA", StockControl = true, IsActive = true });
                db.IvBalLocs.Add(new IvBalLoc { CompanyCode = "DEMO", BranchCode = "HQ", ICode = "B100",
                    WhCode = "MAIN", LocCode = "BIN1", LotNo = "", IStatus = "ACTIVE", StdQty = 10m,
                    StdUom = "EA", TransDate = FixedToday.AddDays(-5) });
                await db.SaveChangesAsync();
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "B100", 10m, 4m);
            }
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true));
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        var postedInvoice = await invoice.PostAsync([savedInvoice.InvNo!]);
        Assert.True(postedInvoice.Succeeded, postedInvoice.ErrorMessage);
        string? secondInvoiceNo = null;
        if (secondInvoice)
        {
            var savedSecond = await invoice.SaveNewAsync(Request(qty: 2m, price: 10m));
            Assert.True(savedSecond.Succeeded, savedSecond.ErrorMessage);
            secondInvoiceNo = savedSecond.InvNo!;
            Assert.True((await ShipAsync(invoice, secondInvoiceNo)).Succeeded);
            var postedSecond = await invoice.PostAsync([secondInvoiceNo]);
            Assert.True(postedSecond.Succeeded, postedSecond.ErrorMessage);
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(
            _factory, FixedToday, enableBackdatedReplay: true);
        IvMiscReceiptLineRequest ReceiptLine(string item, string location, decimal quantity, decimal cost) => new()
        {
            ICode = item, ToWarehouse = "MAIN", ToLocation = location, Quantity = quantity,
            UnitPrice = cost, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
        };
        IReadOnlyList<IvMiscReceiptLineRequest> receiptLines = receiptShape switch
        {
            0 => [ReceiptLine("A100", "BIN1", 5m, 10m)],
            1 => [ReceiptLine("A100", "BIN1", 2m, 10m), ReceiptLine("A100", "BIN1", 3m, 10m)],
            2 => [ReceiptLine("A100", "BIN1", 2m, 10m), ReceiptLine("A100", "BIN2", 3m, 10m)],
            3 => [ReceiptLine("A100", "BIN1", 5m, 10m), ReceiptLine("B100", "BIN1", 1m, 4m)],
            _ => [ReceiptLine("A100", "BIN1", 2m, 10m), ReceiptLine("A100", "BIN1", 3m, 10m),
                ReceiptLine("B100", "BIN1", 1m, 4m)]
        };
        var savedReceipt = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
            { TrxDate = FixedToday.AddDays(-1), RefNo = "AUTO", Lines = receiptLines });
        Assert.True(savedReceipt.Succeeded, savedReceipt.ErrorMessage);

        async Task AddReturnAllocationAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var history = await db.IvTrxHistories.SingleAsync(h =>
                h.TrxType == IvTrxTypes.SalesOut && h.EntryRole == "ORIGINAL");
            var fact = Assert.Single((await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [history]))[history.Id]);
            db.SalesReturnCostAllocations.Add(new SalesReturnCostAllocation
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                ReturnDocumentType = "SA_CDN", ReturnDocumentNo = "CN-TEST",
                ReturnDocumentLine = 1, OriginalValuationFactId = fact.Id,
                OriginalOwnerType = "SA_INVOICE", OriginalOwnerDocumentNo = savedInvoice.InvNo!,
                OriginalOwnerDocumentLine = "1", ReturnedBaseQty = 1m,
                ReturnedCostAmount = 3m, StockPostingId = fact.StockPostingId,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }
        async Task AddCreditNoteAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            db.SaCdns.Add(new SaCdn
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = "CN-TEST",
                DocDate = FixedToday, Status = CdnStatuses.Posted,
                Type = CdnTypes.CreditNote, CustCode = "CUST01", InvNo = savedInvoice.InvNo
            });
            await db.SaveChangesAsync();
        }
        async Task<(IvStockReturnService Service, int BatchNo)> PostStockReturnAsync(decimal expectedCost)
        {
            var service = InventoryLedgerTestFixture.CreateStockReturn(_factory, FixedToday);
            var savedReturn = await service.SaveNewAsync(new IvStockReturnSaveRequest
            {
                TrxDate = FixedToday,
                Lines = [new IvStockReturnLineRequest
                {
                    SourceInvNo = savedInvoice.InvNo!, SourceInvoiceLine = 1,
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = 1m, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = IvReturnReasons.Return
                }]
            });
            Assert.True(savedReturn.Succeeded, savedReturn.ErrorMessage);
            var postedReturn = await service.PostAsync([savedReturn.BatchNo]);
            Assert.True(postedReturn.Succeeded, postedReturn.ErrorMessage);
            await using var db = await _factory.CreateDbContextAsync();
            var allocation = await db.SalesReturnCostAllocations.SingleAsync(a =>
                a.ReversesAllocationId == null);
            Assert.Equal(expectedCost, allocation.ReturnedCostAmount);
            return (service, savedReturn.BatchNo);
        }
        if (dependencyStage == 7)
        {
            var returned = await PostStockReturnAsync(3m);
            var rollbackReturn = await returned.Service.RollbackAsync([returned.BatchNo]);
            Assert.True(rollbackReturn.Succeeded, rollbackReturn.ErrorMessage);
        }
        if (dependencyStage is 1 or 3 or 5)
        {
            if (dependencyStage == 1)
                await AddReturnAllocationAsync();
            else if (dependencyStage == 3)
                await AddCreditNoteAsync();
            else
            {
                await using var db = await _factory.CreateDbContextAsync();
                (await db.SaInvoiceDetails.SingleAsync()).StdQty = 5m;
                await db.SaveChangesAsync();
            }
            var rejected = await receipt.PostAsync([savedReceipt.BatchNo]);
            Assert.False(rejected.Succeeded);
            Assert.Contains(dependencyStage == 1 ? "return allocation" : "invoice line",
                rejected.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(11m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(33m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
            return;
        }
        var postedReceipt = await receipt.PostAsync([savedReceipt.BatchNo]);
        Assert.True(postedReceipt.Succeeded, postedReceipt.ErrorMessage);
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
        var row = Assert.Single((await inquiry.SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
        Assert.True(row.CogsResolved);
        Assert.Equal("SA_INVOICE", row.CogsOwnerType);
        Assert.Equal(19m, row.Cogs);
        Assert.Equal(21m, row.GrossProfit);
        if (secondInvoiceNo is not null)
        {
            var secondRow = Assert.Single((await inquiry.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = secondInvoiceNo })).Rows);
            Assert.True(secondRow.CogsResolved);
            Assert.Equal(9.5m, secondRow.Cogs);
        }
        if (receiptShape is 3 or 4)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var other = await db.StockCostStates.SingleAsync(s => s.ItemCode == "B100");
            Assert.Equal((11m, 44m), (other.OnHandBaseQty, other.InventoryValue));
        }

        if (dependencyStage == 6)
        {
            var returned = await PostStockReturnAsync(4.75m);
            var blocked = await receipt.RollbackAsync([savedReceipt.BatchNo]);
            Assert.False(blocked.Succeeded);
            var rollbackReturn = await returned.Service.RollbackAsync([returned.BatchNo]);
            Assert.True(rollbackReturn.Succeeded, rollbackReturn.ErrorMessage);
            await using var db = await _factory.CreateDbContextAsync();
            var reversal = await db.SalesReturnCostAllocations.AsNoTracking().SingleAsync(a =>
                a.ReversesAllocationId != null);
            var cost = reversal.ReturnedCostAmount;
            await db.SalesReturnCostAllocations.Where(a => a.Id == reversal.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(a => a.ReturnedCostAmount,
                    cost + 1m));
            var corrupt = await receipt.RollbackAsync([savedReceipt.BatchNo]);
            Assert.False(corrupt.Succeeded);
            Assert.Contains("return allocation", corrupt.ErrorMessage,
                StringComparison.OrdinalIgnoreCase);
            await db.SalesReturnCostAllocations.Where(a => a.Id == reversal.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(a => a.ReturnedCostAmount,
                    cost));
        }

        if (dependencyStage is 2 or 4)
        {
            if (dependencyStage == 2)
                await AddReturnAllocationAsync();
            else
                await AddCreditNoteAsync();
            var rejected = await receipt.RollbackAsync([savedReceipt.BatchNo]);
            Assert.False(rejected.Succeeded);
            Assert.Contains(dependencyStage == 2 ? "return allocation" : "credit/debit note",
                rejected.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(receiptShape == 2 ? 13m : 16m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(76m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
            return;
        }
        if (rollbackInvoiceFirst)
        {
            var invoiceRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
            await using var afterInvoice = await _factory.CreateDbContextAsync();
            Assert.Equal(receiptShape == 2 ? 17m : 20m,
                (await afterInvoice.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(95m, (await afterInvoice.StockCostStates.SingleAsync(s => s.ItemCode == "A100")).InventoryValue);
            if (dependencyStage == 8)
            {
                var reversal = await afterInvoice.StockValuationFacts.AsNoTracking()
                    .SingleAsync(f => f.SourceDocumentType == "SA_INVOICE"
                        && f.ReversesValuationFactId != null
                        && f.StockPosting!.PostingRole == "REVERSAL");
                await afterInvoice.StockValuationFacts.Where(f => f.Id == reversal.Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(f => f.CostAmount,
                        reversal.CostAmount + 1m));
                var rejected = await receipt.RollbackAsync([savedReceipt.BatchNo]);
                Assert.False(rejected.Succeeded);
                await using (var unchanged = await _factory.CreateDbContextAsync())
                {
                    Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                        .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
                    Assert.Equal(95m, (await unchanged.StockCostStates.SingleAsync(s => s.ItemCode == "A100")).InventoryValue);
                    Assert.Equal(receiptShape == 2 ? 17m : 20m,
                        (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                }
                await afterInvoice.StockValuationFacts.Where(f => f.Id == reversal.Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(f => f.CostAmount,
                        reversal.CostAmount));
            }
            var blocked = await receipt.RollbackAsync([savedReceipt.BatchNo]);
            Assert.False(blocked.Succeeded);
            await using var afterBlockedReceipt = await _factory.CreateDbContextAsync();
            Assert.Equal(IvBatchStatuses.Posted, (await afterBlockedReceipt.IvTrxBatches
                .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
            var state = await afterBlockedReceipt.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((20m, 95m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(receiptShape == 2 ? 17m : 20m,
                (await afterBlockedReceipt.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(19m, (await afterBlockedReceipt.StockValuationFacts.SingleAsync(f =>
                f.SourceDocumentType == "SA_INVOICE" && f.MovementCode == "SALE_OUT_REVERSAL"
                && f.StockPosting!.PostingRole == "REVERSAL")).CostAmount);
            return;
        }
        var receiptRollback = await receipt.RollbackAsync([savedReceipt.BatchNo]);
        Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
        if (!rollbackInvoiceFirst)
        {
            var restored = Assert.Single((await inquiry.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
            Assert.True(restored.CogsResolved);
            Assert.Equal(12m, restored.Cogs);
            if (secondInvoiceNo is not null)
            {
                var secondRestored = Assert.Single((await inquiry.SearchAsync(
                    new SalesGrossProfitInquiryQuery { InvoiceNo = secondInvoiceNo })).Rows);
                Assert.True(secondRestored.CogsResolved);
                Assert.Equal(6m, secondRestored.Cogs);
                var secondRollback = await invoice.RollbackAsync([secondInvoiceNo]);
                Assert.True(secondRollback.Succeeded, secondRollback.ErrorMessage);
            }
            var invoiceRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
            Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        }
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(45m, (await final.StockCostStates.SingleAsync(s => s.ItemCode == "A100")).InventoryValue);
        if (receiptShape == 2)
            Assert.Equal(0m, (await final.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.LocCode == "BIN2")).StdQty);
        if (receiptShape is 3 or 4)
        {
            var other = await final.StockCostStates.SingleAsync(s => s.ItemCode == "B100");
            Assert.Equal((10m, 40m), (other.OnHandBaseQty, other.InventoryValue));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Backdated_goods_receipt_before_direct_invoice_restores_po(int costMethod)
    {
        var standard = costMethod == 1;
        var fifo = costMethod == 2;
        var balId = await SeedBalLocAsync(fifo ? 0m : 15m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            if (standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 6.5m);
                await InventoryLedgerTestFixture.SeedCostStateAsync(
                    db, "A100", 15m, 6.5m, StockCostMethods.Standard);
            }
            else if (fifo)
            {
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedCostStateAsync(
                    db, "A100", 0m, 0m, StockCostMethods.Fifo);
            }
            else
            {
                await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 3m);
            }
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST",
                PoRelNo = 1, PoDate = FixedToday.AddDays(-2), Status = "NEW",
                VendCode = "SUP01", CurCode = "MYR", RowVersion = [1],
                Details = [new PoOrderDetail
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-TEST",
                    PoRelNo = 1, Line = 1, ICode = "A100", PoQty = 10m,
                    PoPurQty = 10m, PoUnitPrice = 10m, NetAmount = 100m,
                    PurchaseUom = "EA", StdUom = "EA", PackSz = 1m,
                    CurCode = "MYR", ToWarehouse = "MAIN"
                }]
            });
            await db.SaveChangesAsync();
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        IvMiscReceiptService? laterReceipt = null;
        var laterBatchNo = 0;
        if (fifo)
        {
            laterReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(
                _factory, FixedToday, enableBackdatedReplay: true);
            var later = await laterReceipt.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = FixedToday, RefNo = "AUTO",
                Lines = [new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = 15m, UnitPrice = 4m, PriceConfirmed = true,
                    Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
                }]
            });
            Assert.True(later.Succeeded, later.ErrorMessage);
            Assert.True((await laterReceipt.PostAsync([later.BatchNo])).Succeeded);
            laterBatchNo = later.BatchNo;
        }
        var invoice = CreateSut(posting: InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory, enableBackdatedReplay: true));
        var savedInvoice = await invoice.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        Assert.True((await ShipAsync(invoice, savedInvoice.InvNo!)).Succeeded);
        Assert.True((await invoice.PostAsync([savedInvoice.InvNo!])).Succeeded);

        var gr = new IvGoodsReceiptService(_factory, tenant, Access().Object,
            new RunningNumberService(), new FixedCurrentDateService(FixedToday),
            new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(),
            InventoryLedgerTestFixture.CreateInventoryPosting(_factory,
                enableBackdatedReplay: true),
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var saved = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = FixedToday.AddDays(-1),
            Lines = [new IvGoodsReceiptLineRequest
            {
                PoNo = "PO-TEST", PoRelNo = 1, PoLineNo = 1,
                ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = fifo ? 2m : 5m
            }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await gr.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
        var row = Assert.Single((await inquiry.SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
        Assert.Equal(fifo ? 28m : standard ? 26m : 19m, row.Cogs);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(fifo ? 2m : 5m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(fifo ? 52m : standard ? 104m : 76m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
        }

        var grRollback = await gr.RollbackAsync([saved.BatchNo]);
        Assert.True(grRollback.Succeeded, grRollback.ErrorMessage);
        var restored = Assert.Single((await inquiry.SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = savedInvoice.InvNo })).Rows);
        Assert.Equal(fifo ? 16m : standard ? 26m : 12m, restored.Cogs);
        var invoiceRollback = await invoice.RollbackAsync([savedInvoice.InvNo!]);
        Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        if (laterReceipt is not null)
        {
            var laterRollback = await laterReceipt.RollbackAsync([laterBatchNo]);
            Assert.True(laterRollback.Succeeded, laterRollback.ErrorMessage);
        }
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(0m, (await final.PoOrderDetails.SingleAsync()).RecvQty);
        Assert.Equal(fifo ? 0m : 15m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(fifo ? 0m : standard ? 97.5m : 45m,
            (await final.StockCostStates.SingleAsync()).InventoryValue);
    }

    private async Task<int> SeedBalLocAsync(
        decimal qty,
        DateTime? transDate = null,
        string lot = "",
        string? locationCode = "SITE")
    {
        await using var db = await _factory.CreateDbContextAsync();
        var bal = new IvBalLoc
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            ICode = "A100",
            WhCode = "MAIN",
            LocCode = "BIN1",
            LotNo = lot,
            IStatus = "ACTIVE",
            StdQty = qty,
            StdUom = "EA",
            TransDate = transDate ?? FixedToday,
            LocationCode = locationCode
        };
        db.IvBalLocs.Add(bal);
        await db.SaveChangesAsync();
        return bal.Id;
    }

    private static SaInvoiceSaveRequest Request(
        decimal qty,
        decimal price,
        string cust = "CUST01",
        DateTime? date = null,
        string? currency = null,
        string? iCode = "A100") =>
        new()
        {
            InvDate = date ?? FixedToday,
            CustCode = cust,
            Currency = currency ?? (string.Equals(cust, "CUSTUSD", StringComparison.OrdinalIgnoreCase) ? "USD" : "MYR"),
            PayCode = "NET30",
            SalesmanCode = "SM1",
            Lines = [Line(iCode ?? "A100", qty, price)]
        };

    private static SaInvoiceLineRequest Line(string iCode, decimal qty, decimal price, bool inclusive = false) =>
        new()
        {
            ICode = iCode,
            Qty = qty,
            UnitPrice = price,
            FrWarehouse = "MAIN",
            IsInclusive = inclusive
        };

    /// <summary>
    /// Phase 2: the e-Invoice structural edit lock. The UI disables the fields, but the service layer is
    /// the authority - another API or background process must not be able to change the payload under a
    /// submission.
    /// </summary>
    [Fact]
    public async Task Update_and_delete_are_refused_while_the_einvoice_status_is_locked()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        // A submission accepted by MyInvois freezes the payload. RowVersion is seeded as well: SQLite
        // never generates a rowversion for us, and the update path needs a usable token to reach the
        // lock check at all.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE SaInvoice SET IrbmStatus = 'VALID', RowVersion = randomblob(8)");
        }

        var probe = await sut.GetAsync(save.InvNo!);
        Assert.NotEmpty(probe.Document!.RowVersion);

        var update = await UpdateDocAsync(sut, save.InvNo!, Request(qty: 2m, price: 10m));
        Assert.False(update.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.BusinessRule, update.ErrorKind);
        Assert.Contains("e-Invoice status", update.ErrorMessage);

        // Delete rejects an absent token before it gets to the lock, so the token has to be real here too.
        var delete = await sut.DeleteAsync(
            [new SaInvoiceKeyedRequest { InvNo = save.InvNo!, RowVersion = probe.Document.RowVersion }]);
        Assert.False(delete.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.BusinessRule, delete.ErrorKind);
        Assert.Contains("e-Invoice status", delete.ErrorMessage);

        // Nothing changed, and the lock survives the failed attempts.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var invoice = await db.SaInvoices.Include(x => x.Details).SingleAsync();
            Assert.Equal(1m, invoice.Details.Single().Qty);
            Assert.Equal(EInvoiceStatuses.Valid, invoice.IrbmStatus);
        }
    }

    [Theory]
    [InlineData("A100", "SVC1")]
    [InlineData("SVC1", "A100")]
    [InlineData("PACK1", "A100")]
    public async Task F1_DoLinkedInvoice_RejectsMismatchedItem_BeforeAnySideEffect(
        string doItem,
        string submittedItem)
    {
        const string doNo = "DO-F1-MISMATCH";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaDos.Add(new SaDo
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DoNo = doNo,
                DoDate = FixedToday,
                Status = SaDoStatuses.Posted,
                CustCode = "CUST01",
                Currency = "MYR",
                CurrRate = 1m,
                LocationCode = "SITE",
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                Details =
                [
                    new SaDoDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        DoNo = doNo,
                        Line = 1,
                        SoNo = string.Empty,
                        ICode = doItem,
                        IDesc = "DO Item",
                        Qty = 5m,
                        StdQty = 5m,
                        StdPsize = 1m,
                        StdUom = "EA",
                        SellingUom = "EA",
                        UnitPrice = 10m,
                        FrWarehouse = "MAIN",
                        StockControl = !string.Equals(doItem, "SVC1", StringComparison.OrdinalIgnoreCase)
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    LinkDo = true,
                    DoNo = doNo,
                    DoLine = 1,
                    ICode = submittedItem,
                    Qty = 2m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN"
                }
            ]
        });

        Assert.False(save.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.Validation, save.ErrorKind);
        Assert.True(save.ValidationErrors.TryGetValue("Lines[0].ICode", out var message));
        Assert.Equal("This item differs from the selected SO/DO line. Remove and reselect the source line.", message);

        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await verify.SaInvoices.CountAsync());
        Assert.Equal(0, await verify.SaDocApplications.CountAsync());
        Assert.Equal(0, await verify.IvTrxBatches.CountAsync());
    }

    [Fact]
    public async Task F1_DoLinkedInvoice_RejectsUpstreamSoDoItemMismatch()
    {
        const string soNo = "SO-F1-UPSTREAM";
        const string doNo = "DO-F1-UPSTREAM";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaSos.Add(new SaSo
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                SoNo = soNo,
                CustRel = 1,
                IsCurrent = true,
                LastCustRel = 1,
                SoDate = FixedToday,
                Status = SaSoStatuses.New,
                CustCode = "CUST01",
                Currency = "MYR",
                CurrRate = 1m,
                PayCode = "NET30",
                LocationCode = "SITE",
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                Details =
                [
                    new SaSoDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        SoNo = soNo,
                        Line = 1,
                        CustRel = 1,
                        ICode = "PACK1",
                        IDesc = "Packed",
                        OrderQty = 5m,
                        BalanceQty = 5m,
                        StdQty = 60m,
                        StdPsize = 12m,
                        StdUom = "EA",
                        SellingUom = "BOX",
                        UnitPrice = 10m,
                        Warehouse = "MAIN",
                        StockControl = true
                    }
                ]
            });
            db.SaDos.Add(new SaDo
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DoNo = doNo,
                DoDate = FixedToday,
                Status = SaDoStatuses.Posted,
                CustCode = "CUST01",
                Currency = "MYR",
                CurrRate = 1m,
                LocationCode = "SITE",
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                Details =
                [
                    new SaDoDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        DoNo = doNo,
                        Line = 1,
                        SoNo = soNo,
                        SoLine = 1,
                        CustRel = 1,
                        ICode = "A100",
                        IDesc = "Corrupted DO Item",
                        Qty = 2m,
                        StdQty = 2m,
                        StdPsize = 1m,
                        StdUom = "EA",
                        SellingUom = "EA",
                        UnitPrice = 10m,
                        FrWarehouse = "MAIN",
                        StockControl = true
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        var save = await CreateSut().SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    LinkDo = true,
                    DoNo = doNo,
                    DoLine = 1,
                    SoNo = soNo,
                    SoLine = 1,
                    CustRel = 1,
                    ICode = "A100",
                    Qty = 2m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN"
                }
            ]
        });

        Assert.False(save.Succeeded);
        Assert.True(save.ValidationErrors.TryGetValue("Lines[0].ICode", out var message));
        Assert.Equal("This item differs from the selected SO/DO line. Remove and reselect the source line.", message);
    }

    [Theory]
    [InlineData("A100", "SVC1")]
    [InlineData("SVC1", "A100")]
    [InlineData("PACK1", "A100")]
    public async Task F1_SoLinkedInvoice_RejectsMismatchedItem_BeforeAnyStockSideEffect(
        string soItem,
        string submittedItem)
    {
        const string soNo = "SO-INV-F1-MISMATCH";
        await SeedBalLocAsync(50m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SaSos.Add(new SaSo
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                SoNo = soNo,
                CustRel = 1,
                IsCurrent = true,
                LastCustRel = 1,
                SoDate = FixedToday,
                Status = SaSoStatuses.New,
                CustCode = "CUST01",
                Currency = "MYR",
                CurrRate = 1m,
                PayCode = "NET30",
                LocationCode = "SITE",
                RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                Details =
                [
                    new SaSoDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        SoNo = soNo,
                        Line = 1,
                        CustRel = 1,
                        ICode = soItem,
                        IDesc = "SO Item",
                        OrderQty = 5m,
                        BalanceQty = 5m,
                        StdQty = 5m,
                        StdPsize = 1m,
                        StdUom = "EA",
                        SellingUom = "EA",
                        UnitPrice = 10m,
                        Warehouse = "MAIN",
                        StockControl = !string.Equals(soItem, "SVC1", StringComparison.OrdinalIgnoreCase)
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        var save = await CreateSut().SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    SoNo = soNo,
                    SoLine = 1,
                    CustRel = 1,
                    ICode = submittedItem,
                    Qty = 2m,
                    UnitPrice = 10m,
                    FrWarehouse = "MAIN"
                }
            ]
        });

        Assert.False(save.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.Validation, save.ErrorKind);
        Assert.True(save.ValidationErrors.TryGetValue("Lines[0].ICode", out var message));
        Assert.Equal("This item differs from the selected SO/DO line. Remove and reselect the source line.", message);

        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await verify.SaInvoices.CountAsync());
        Assert.Equal(0, await verify.SaDocApplications.CountAsync());
        Assert.Equal(0, await verify.IvTrxBatches.CountAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F2_LinkedInvoice_EnforcesCommercialTerms_AndServerAuthoritativePriceOverride(bool linkDo)
    {
        var soNo = linkDo ? "SO-F2-DO" : "SO-F2-DIRECT";
        var doNo = "DO-F2-GOV";
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (linkDo)
            {
                db.SaDos.Add(new SaDo
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    DoNo = doNo,
                    DoDate = FixedToday,
                    Status = SaDoStatuses.Posted,
                    CustCode = "CUST01",
                    Currency = "MYR",
                    CurrRate = 1m,
                    LocationCode = "SITE",
                    RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                    Details =
                    [
                        new SaDoDetail
                        {
                            CompanyCode = "DEMO",
                            BranchCode = "HQ",
                            DoNo = doNo,
                            Line = 1,
                            SoNo = string.Empty,
                            ICode = "SVC1",
                            IDesc = "Service",
                            Qty = 10m,
                            StdQty = 10m,
                            StdPsize = 1m,
                            StdUom = "EA",
                            SellingUom = "EA",
                            UnitPrice = 10m,
                            OriginalUnitPrice = 12m,
                            OverrideReason = "DO-UPSTREAM",
                            ItemDiscount = 10m,
                            ItemDiscount2 = 5m,
                            IsInclusive = true,
                            TaxGroup = "SR",
                            OrderType = "STD",
                            FrWarehouse = "MAIN",
                            StockControl = false
                        }
                    ]
                });
            }
            else
            {
                db.SaSos.Add(new SaSo
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    SoNo = soNo,
                    CustRel = 1,
                    IsCurrent = true,
                    LastCustRel = 1,
                    SoDate = FixedToday,
                    Status = SaSoStatuses.New,
                    CustCode = "CUST01",
                    Currency = "MYR",
                    CurrRate = 1m,
                    PayCode = "NET30",
                    LocationCode = "SITE",
                    RowVersion = [1, 0, 0, 0, 0, 0, 0, 0],
                    Details =
                    [
                        new SaSoDetail
                        {
                            CompanyCode = "DEMO",
                            BranchCode = "HQ",
                            SoNo = soNo,
                            Line = 1,
                            CustRel = 1,
                            ICode = "SVC1",
                            IDesc = "Service",
                            OrderQty = 10m,
                            BalanceQty = 10m,
                            StdQty = 10m,
                            StdPsize = 1m,
                            StdUom = "EA",
                            SellingUom = "EA",
                            UnitPrice = 10m,
                            OriginalUnitPrice = 12m,
                            OverrideReason = "SO-UPSTREAM",
                            ItemDiscount = 10m,
                            ItemDiscount2 = 5m,
                            IsInclusive = true,
                            TaxGroup = "SR",
                            OrderType = "STD",
                            Warehouse = "MAIN",
                            StockControl = false
                        }
                    ]
                });
            }

            await db.SaveChangesAsync();
        }

        SaInvoiceLineRequest ValidLine(decimal qty = 2m) => new()
        {
            LinkDo = linkDo,
            DoNo = linkDo ? doNo : null,
            DoLine = linkDo ? (short)1 : null,
            SoNo = linkDo ? null : soNo,
            SoLine = linkDo ? null : (short)1,
            CustRel = linkDo ? null : (short)1,
            ICode = "SVC1",
            Qty = qty,
            UnitPrice = 10m,
            ItemDiscount = 10m,
            ItemDiscount2 = 5m,
            IsInclusive = true,
            TaxGrCode = "SR",
            OrderType = "STD",
            FrWarehouse = "MAIN"
        };

        SaInvoiceSaveRequest Wrap(SaInvoiceLineRequest line) => new()
        {
            InvDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            TaxGrCode = "SR",
            Lines = [line]
        };

        var numbering = new FakeDocumentNumberingService();
        var sutNoOverride = CreateSut(numbering: numbering, access: DenyPermission(PermissionCodes.PriceOverride));
        var sutWithOverride = CreateSut(numbering: numbering);

        // 1. Tampered UnitPrice with OriginalUnitPrice = null and no PRICE_OVERRIDE -> PermissionRequiredMessage on UnitPrice
        var tamperedNoPerm = ValidLine();
        tamperedNoPerm.UnitPrice = 8m;
        tamperedNoPerm.OriginalUnitPrice = null;
        var resNoPerm = await sutNoOverride.SaveNewAsync(Wrap(tamperedNoPerm));
        Assert.False(resNoPerm.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.Validation, resNoPerm.ErrorKind);
        Assert.True(resNoPerm.ValidationErrors.TryGetValue("UnitPrice", out var permErr1));
        Assert.Equal(SaPriceOverridePolicy.PermissionRequiredMessage, permErr1);

        // 2. Tampered UnitPrice with forged OriginalUnitPrice == UnitPrice and no PRICE_OVERRIDE -> PermissionRequiredMessage on UnitPrice
        var forgedNoPerm = ValidLine();
        forgedNoPerm.UnitPrice = 8m;
        forgedNoPerm.OriginalUnitPrice = 8m;
        var resForgedNoPerm = await sutNoOverride.SaveNewAsync(Wrap(forgedNoPerm));
        Assert.False(resForgedNoPerm.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.Validation, resForgedNoPerm.ErrorKind);
        Assert.True(resForgedNoPerm.ValidationErrors.TryGetValue("UnitPrice", out var permErr2));
        Assert.Equal(SaPriceOverridePolicy.PermissionRequiredMessage, permErr2);

        // 3. Tampered UnitPrice WITH PRICE_OVERRIDE but missing OverrideReason -> ReasonRequiredMessage on UnitPrice
        var tamperedNoReason = ValidLine();
        tamperedNoReason.UnitPrice = 8m;
        tamperedNoReason.OriginalUnitPrice = null;
        var resNoReason = await sutWithOverride.SaveNewAsync(Wrap(tamperedNoReason));
        Assert.False(resNoReason.Succeeded);
        Assert.Equal(SaInvoiceErrorKind.Validation, resNoReason.ErrorKind);
        Assert.True(resNoReason.ValidationErrors.TryGetValue("UnitPrice", out var reasonErr));
        Assert.Equal(SaPriceOverridePolicy.ReasonRequiredMessage, reasonErr);

        // 4. Tampered commercial terms (discount, inclusive, tax, orderType) rejected even WITH PRICE_OVERRIDE
        var tamperedDisc = ValidLine();
        tamperedDisc.ItemDiscount2 = 0m;
        var resDisc = await sutWithOverride.SaveNewAsync(Wrap(tamperedDisc));
        Assert.False(resDisc.Succeeded);
        Assert.True(resDisc.ValidationErrors.ContainsKey("Lines[0].ItemDiscount"));

        var tamperedInc = ValidLine();
        tamperedInc.IsInclusive = false;
        var resInc = await sutWithOverride.SaveNewAsync(Wrap(tamperedInc));
        Assert.False(resInc.Succeeded);
        Assert.True(resInc.ValidationErrors.ContainsKey("Lines[0].IsInclusive"));

        var tamperedTax = ValidLine();
        tamperedTax.TaxGrCode = "ZR";
        var resTax = await sutWithOverride.SaveNewAsync(Wrap(tamperedTax));
        Assert.False(resTax.Succeeded);
        Assert.True(resTax.ValidationErrors.ContainsKey("Lines[0].TaxGrCode"));

        var tamperedOrderType = ValidLine();
        tamperedOrderType.OrderType = "EXP";
        var resOrderType = await sutWithOverride.SaveNewAsync(Wrap(tamperedOrderType));
        Assert.False(resOrderType.Succeeded);
        Assert.True(resOrderType.ValidationErrors.ContainsKey("Lines[0].OrderType"));

        // 5. Unchanged inherited source price succeeds WITHOUT PRICE_OVERRIDE and stores OriginalUnitPrice = null
        var okUnchanged = await sutNoOverride.SaveNewAsync(Wrap(ValidLine(2m)));
        Assert.True(okUnchanged.Succeeded, okUnchanged.ErrorMessage);
        var unchangedLine = Assert.Single(okUnchanged.Document!.Lines);
        Assert.Equal(10m, unchangedLine.UnitPrice);
        Assert.Null(unchangedLine.OriginalUnitPrice);
        Assert.Null(unchangedLine.OverrideReason);
        Assert.Equal("STD", unchangedLine.OrderType);

        // 6. Authorized override on linked Invoice succeeds WITH PRICE_OVERRIDE + OverrideReason,
        // and server records true source.UnitPrice (10m) even if client sent OriginalUnitPrice = null or forged 8m.
        var authorizedOverride = ValidLine(3m);
        authorizedOverride.UnitPrice = 8m;
        authorizedOverride.OriginalUnitPrice = null;
        authorizedOverride.OverrideReason = "INV-SPECIAL";
        var okOverridden = await sutWithOverride.SaveNewAsync(Wrap(authorizedOverride));
        Assert.True(okOverridden.Succeeded, okOverridden.ErrorMessage);
        var overriddenLine = Assert.Single(okOverridden.Document!.Lines);
        Assert.Equal(8m, overriddenLine.UnitPrice);
        Assert.Equal(10m, overriddenLine.OriginalUnitPrice);
        Assert.Equal("INV-SPECIAL", overriddenLine.OverrideReason);

        // 7. Subsequent Qty edit on that existing NEW draft preserves the prior authorized override
        // without re-demanding PRICE_OVERRIDE when UnitPrice is unchanged from the saved draft (8m).
        var editExisting = ValidLine(4m);
        editExisting.UnitPrice = 8m;
        editExisting.OriginalUnitPrice = 10m;
        editExisting.OverrideReason = "INV-SPECIAL";
        var editReq = Wrap(editExisting);
        editReq.RowVersion = okOverridden.Document.RowVersion;
        var updated = await sutNoOverride.UpdateAsync(okOverridden.InvNo!, editReq);
        Assert.True(updated.Succeeded, updated.ErrorMessage);
        var updatedLine = Assert.Single(updated.Document!.Lines);
        Assert.Equal(4m, updatedLine.Qty);
        Assert.Equal(8m, updatedLine.UnitPrice);
        Assert.Equal(10m, updatedLine.OriginalUnitPrice);
        Assert.Equal("INV-SPECIAL", updatedLine.OverrideReason);
    }

    private async Task<SaInvoiceOperationResult> ShipAsync(
        SaInvoiceService sut,
        string invNo,
        bool overwriteExisting = false,
        byte[]? rowVersion = null)
    {
        var token = rowVersion;
        if (token is null || token.Length == 0)
        {
            var current = await sut.GetAsync(invNo);
            Assert.True(current.Succeeded, current.ErrorMessage);
            token = current.Document!.RowVersion;
        }

        return await sut.AddShipmentAsync(invNo, overwriteExisting, token);
    }

    private async Task<SaInvoiceOperationResult> UpdateDocAsync(
        SaInvoiceService sut,
        string invNo,
        SaInvoiceSaveRequest request)
    {
        if (request.RowVersion is null || request.RowVersion.Length == 0)
        {
            var current = await sut.GetAsync(invNo);
            Assert.True(current.Succeeded, current.ErrorMessage);
            request.RowVersion = current.Document!.RowVersion;
        }

        return await sut.UpdateAsync(invNo, request);
    }

    private SaInvoiceService CreateSut(
        IvInventoryPostingService? posting = null,
        string location = "SITE",
        IDocumentNumberingService? numbering = null,
        IInventoryTenantContext? tenant = null,
        ICurrentDateService? currentDate = null,
        Mock<IAccessRightService>? access = null)
    {
        tenant ??= InventoryTenantTestHelper.CreateTenantContext(location: location);
        var postingRepo = new IvStockPostingRepository();
        var salesOrders = new SaSoRepository();
        var docApplication = new SaDocApplicationService(salesOrders, new SaDoRepository());
        return new(
            _factory,
            tenant,
            (access ?? Access()).Object,
            new RunningNumberService(),
            numbering ?? new FakeDocumentNumberingService(),
            currentDate ?? new FixedCurrentDateService(FixedToday),
            new SaInvoiceRepository(),
            new SaCustRepository(_factory),
            new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(),
            postingRepo,
            posting ?? CreatePosting(),
            new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
            salesOrders,
            docApplication,
            new SaCustLookupService(_factory, tenant),
            NullLogger<SaInvoiceService>.Instance);
    }

    private IvInventoryPostingService CreatePosting() =>
        new(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(),
            Access().Object,
            new IvStockPostingRepository(),
            new IvStockCommonRepository(_factory),
            new PoOrderRepository(),
            NullLogger<IvInventoryPostingService>.Instance,
            currentDate: new FixedCurrentDateService(DateTime.MaxValue.Date),
            approval: TestDisabledProcurementApprovalGuard.Instance);

    private static Mock<IAccessRightService> Access()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return access;
    }

    private static Mock<IAccessRightService> DenyPermission(string permission)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(
                It.IsAny<string>(),
                It.Is<string>(p => string.Equals(p, permission, StringComparison.OrdinalIgnoreCase)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        access.Setup(x => x.CanAsync(
                It.IsAny<string>(),
                It.Is<string>(p => !string.Equals(p, permission, StringComparison.OrdinalIgnoreCase)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return access;
    }

    private IIvInventoryLookupService CreateInventoryLookups(string company = "DEMO", string branch = "HQ")
    {
        var current = new Mock<ICurrentUserService>();
        current.SetupGet(x => x.IsAuthenticated).Returns(true);
        current.SetupGet(x => x.CompanyCode).Returns(company);
        current.SetupGet(x => x.BranchCode).Returns(branch);
        return new IvInventoryLookupService(
            current.Object,
            new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory),
            _factory);
    }
}
