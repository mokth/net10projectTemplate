using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.CustomerProfile;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Model.Repositories.Sales;
using ErpWeb.Tests.Inventory.Transaction;
using ErpWeb.Tests.Procurement.Transaction;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Sales.Transaction;
/// <summary>
/// Issues DO numbers for the "DO" module (DO{yy}{MM}-{seq:D4} / prefix "DO").
/// Falls through to the INV pattern for any other module, so these tests can share the
/// same instance if both invoice and DO operations are needed in one test.
/// </summary>
internal sealed class FakeDoDocumentNumberingService : IDocumentNumberingService
{
    private int _invSeq;
    private int _doSeq;

    public Task<DocumentNumberResult> NextAsync(
        AppDbContext db,
        string module,
        string extraPrefix,
        DateTime documentDate,
        DocumentNumberRequestMode requestMode,
        string currentDocNo,
        CancellationToken ct)
    {
        if (requestMode == DocumentNumberRequestMode.Edit
            && !string.Equals(currentDocNo, "AUTO", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(currentDocNo))
        {
            return Task.FromResult(new DocumentNumberResult(currentDocNo.Trim(), null));
        }

        if (string.Equals(module, "DO", StringComparison.OrdinalIgnoreCase))
        {
            var n = Interlocked.Increment(ref _doSeq);
            var doc = $"DO{documentDate:yy}{documentDate:MM}-{n:D4}";
            return Task.FromResult(new DocumentNumberResult(doc, "DO"));
        }
        else
        {
            var n = Interlocked.Increment(ref _invSeq);
            var doc = $"INV{documentDate:yy}{documentDate:MM}-{n:D4}";
            return Task.FromResult(new DocumentNumberResult(doc, "INV"));
        }
    }
}

[Trait(TestCategories.Name, TestCategories.Sales)]
[Trait(TestCategories.Name, TestCategories.SalesDo)]
public class SaDoServiceTests : IAsyncLifetime
{
    private static readonly DateTime FixedToday = new(2026, 9, 2);

    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public SaDoServiceTests()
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
        db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
        db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "ACTIVE", IsActive = true });
        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "MYR", IsActive = true });
        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "USD", IsActive = true });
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
        db.SaTaxGroups.Add(new SaTaxGroup
        {
            CompanyCode = "DEMO",
            TaxGrCode = "SR",
            TaxGrDesc = "Standard",
            Percentage = 6m,
            TaxGlCode = "GLTAX"
        });
        db.SaTaxGroups.Add(new SaTaxGroup
        {
            CompanyCode = "DEMO",
            TaxGrCode = "ZR",
            TaxGrDesc = "Zero",
            Percentage = 0m,
            TaxGlCode = "GLTAX0"
        });
        db.SaCurrRates.Add(new SaCurrRate
        {
            CurrCode = "USD",
            StartDate = new DateTime(2026, 1, 1),
            EndDate = new DateTime(2026, 12, 31),
            HomeCurPerUnit = 4.5,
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
        // Basic customer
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
            Country = "MY",
            InvName = "Alpha",
            InvAddress1 = "INV ADDR 1",
            InvCity = "INV CITY",
            InvPostalCode = "50000",
            InvCountry = "MY",
            ShipAddress1 = "SHIP ADDR 1",
            ShipCity = "SHIP CITY",
            IsActive = true,
            RowVersion = [1, 0, 0, 0, 0, 0, 0, 0]
        });
        // Customer with InvoicePrefix — must be ignored by DO numbering
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUST02",
            CustName = "Beta",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLAR02",
            InvoicePrefix = "ACME",
            Country = "MY",
            InvName = "Beta",
            InvAddress1 = "BETA ADDR",
            InvCity = "BETA CITY",
            InvPostalCode = "50001",
            InvCountry = "MY",
            IsActive = true,
            RowVersion = [2, 0, 0, 0, 0, 0, 0, 0]
        });
        // Customer with AppInvoice=true, AppShip=true → use main address
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUSTAPP",
            CustName = "Apply Main",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLARAPP",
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
        db.SaCustAdds.AddRange(
            new SaCustAdd
            {
                CompanyCode = "DEMO",
                CustCode = "CUSTAPP",
                Line = 1,
                AddName = "Warehouse A",
                DeliverTo = "WH-A",
                Address1 = "SHIPTO A1",
                City = "Ship City A",
                Country = "MY"
            });
        // Customer with AppInvoice=false, AppShip=false
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUSTSPEC",
            CustName = "Special Addr",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLARSPEC",
            AppInvoice = false,
            AppShip = false,
            Address1 = "MAIN IGNORE",
            Country = "MY",
            InvName = "Bill To Spec",
            InvAddress1 = "SPEC BILL 1",
            InvCity = "SPEC BILL CITY",
            InvPostalCode = "50003",
            InvCountry = "MY",
            ShipName = "Ship To Spec",
            ShipAddress1 = "SPEC SHIP 1",
            ShipCity = "SPEC SHIP CITY",
            IsActive = true,
            RowVersion = [4, 0, 0, 0, 0, 0, 0, 0]
        });
        // Taxable customer
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "DEMO",
            CustCode = "CUSTTAX",
            CustName = "Taxable Co",
            Currency = "MYR",
            PayCode = "NET30",
            SalesmanCode = "SM1",
            GlCode = "GLARTAX",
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
        // Other-company customer — must not be accessible from DEMO context
        db.SaCusts.Add(new SaCust
        {
            CompanyCode = "OTHER",
            CustCode = "CUST01",
            CustName = "Other Co Cust",
            Currency = "MYR",
            PayCode = "NET30",
            GlCode = "GLAROTH",
            Country = "SG",
            IsActive = true,
            RowVersion = [9, 0, 0, 0, 0, 0, 0, 0]
        });

        // Project master — DO saves validate a new/changed ProjId against this.
        db.MsProjects.Add(new MsProject
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            ProjCode = "PRJ1",
            ProjName = "Round-trip project",
            Status = MsProjectStatus.Active,
            RowVersion = [1, 0, 0, 0, 0, 0, 0, 0]
        });

        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(new object[] { 80, true })]
    [InlineData(new object[] { 81, false })]
    public async Task Delivery_order_post_respects_twenty_unit_quality_hold(decimal quantity, bool allowed)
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
                CaseNo = "QA-DELIVERY-ORDER",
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
        SaDoService service = CreateSut("SITE", null, null, null, new FixedCurrentDateService(today), withLedger: true, new QaPhysicalHoldAuthorizationService());
        SaDoOperationResult saved = await service.SaveNewAsync(Request(quantity, 20m, "CUST01", today));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        SaDoOperationResult shipment = await ShipAsync(service, saved.DoNo);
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
        SaDoOperationResult post = await service.PostAsync([Keyed(saved.DoNo, GetRowVersion(saved.DoNo))]);
        Assert.Equal(allowed, post.Succeeded);
        await using AppDbContext verify = await _factory.CreateDbContextAsync();
        StockCostState state = await verify.StockCostStates.SingleAsync((StockCostState x) => x.ItemCode == "A100");
        QaPhysicalHold hold = await verify.QaPhysicalHolds.SingleAsync();
        Assert.Equal<(string, decimal)>(("ACTIVE", 20m), (hold.Status, hold.ReservedBaseQty));
        if (allowed)
        {
            Assert.Equal("POSTED", (await verify.SaDos.SingleAsync()).Status);
            decimal expected = 20m;
            Assert.Equal(expected, (await verify.IvBalLocs.SingleAsync((IvBalLoc x) => x.Id == balId)).StdQty);
            Assert.Equal((20m, 200m), (state.OnHandBaseQty, state.InventoryValue));
            return;
        }
        string error = post.ErrorMessage ?? post.Posting.FirstOrDefault()?.ErrorMessage ?? string.Empty;
        Assert.Contains("Quality holds", error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("NEW", (await verify.SaDos.SingleAsync()).Status);
        decimal expected2 = 100m;
        Assert.Equal(expected2, (await verify.IvBalLocs.SingleAsync((IvBalLoc x) => x.Id == balId)).StdQty);
        Assert.Equal((100m, 1000m), (state.OnHandBaseQty, state.InventoryValue));
        int expected3 = postingsBefore;
        Assert.Equal(expected3, await verify.StockPostings.CountAsync());
        int expected4 = factsBefore;
        Assert.Equal(expected4, await verify.StockValuationFacts.CountAsync());
        int expected5 = historiesBefore;
        Assert.Equal(expected5, await verify.IvTrxHistories.CountAsync());
        IvTrxBatch batch = await verify.IvTrxBatches.Include((IvTrxBatch x) => x.Details).SingleAsync((IvTrxBatch x) => x.TrxType == "SP" && x.RefNo == SaDoSpRefs.ToRefNo(saved.DoNo));
        Assert.Equal("NEW", batch.BatchStatus);
        Assert.Equal(quantity, Assert.Single(batch.Details).FrStdQty);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    // ───────────────────────────────────────────────────────
    // 1. SaveNew issues DO numbers; customer prefix ignored
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task SaveNew_issues_DO_numbers_and_stamps_tenant()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 2m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        // DO number format: DO{yy}{MM}-{seq}
        Assert.Equal("DO2609-0001", save.DoNo);
        Assert.Equal(SaDoStatuses.New, save.Document!.Status);

        await using var db = await _factory.CreateDbContextAsync();
        var do_ = await db.SaDos.Include(x => x.Details).SingleAsync();
        Assert.Equal("DO2609-0001", do_.DoNo);
        Assert.Equal("DEMO", do_.CompanyCode);
        Assert.Equal("HQ", do_.BranchCode);
        Assert.Equal(20m, do_.TotAmnt);
        Assert.Equal(SaDoStatuses.New, do_.Status);
        // Detail also stamped
        Assert.Equal("DEMO", do_.Details.Single().CompanyCode);
        Assert.Equal("HQ", do_.Details.Single().BranchCode);
    }

    [Fact]
    public async Task SaveNew_round_trips_Ref1_and_ProjId_with_TruncateOptional_contract()
    {
        var sut = CreateSut();
        var overRef = new string('R', 60);

        var save = await sut.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesRep = "SM1",
            Ref1 = "  ABC  ",
            ProjId = "  PRJ1  ",
            Lines = [Line("A100", 1m, 10m)]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal("ABC", save.Document!.Ref1);
        Assert.Equal("PRJ1", save.Document.ProjId);

        var get = await sut.GetAsync(save.DoNo!);
        Assert.True(get.Succeeded, get.ErrorMessage);
        Assert.Equal("ABC", get.Document!.Ref1);
        Assert.Equal("PRJ1", get.Document.ProjId);

        var emptySave = await sut.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesRep = "SM1",
            Ref1 = "   ",
            ProjId = "",
            Lines = [Line("A100", 1m, 10m)]
        });
        Assert.True(emptySave.Succeeded, emptySave.ErrorMessage);
        Assert.Null(emptySave.Document!.Ref1);
        Assert.Null(emptySave.Document.ProjId);

        var longSave = await sut.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesRep = "SM1",
            Ref1 = overRef,
            // A project code is now validated against the master, so the >20-char truncation case
            // can no longer reach the save path — a valid code is used to prove the round trip.
            ProjId = "PRJ1",
            Lines = [Line("A100", 1m, 10m)]
        });
        Assert.True(longSave.Succeeded, longSave.ErrorMessage);
        Assert.Equal(overRef[..50], longSave.Document!.Ref1);
        Assert.Equal("PRJ1", longSave.Document.ProjId);
    }

    [Fact]
    public async Task SaveNew_rejects_Project_not_in_master()
    {
        // New/changed ProjId must exist and be active in MsProject (legacy-aware rule).
        var sut = CreateSut();

        var save = await sut.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesRep = "SM1",
            ProjId = "NO-SUCH-PROJECT",
            Lines = [Line("A100", 1m, 10m)]
        });

        Assert.False(save.Succeeded);
        Assert.True(save.ValidationErrors.ContainsKey("ProjId"), "expected a ProjId validation error");
    }

    [Fact]
    public async Task SaveNew_ignores_customer_invoice_prefix()
    {
        var sut = CreateSut();
        // CUST02 has InvoicePrefix = "ACME" — must be ignored for DO
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, cust: "CUST02"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal("DO2609-0001", save.DoNo);
        // Prefix stored from numbering table, not customer
        Assert.Equal("DO", save.Document!.Prefix);
    }

    // ───────────────────────────────────────────────────────
    // 2. IDOR: other-company DoNo → not found
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task IDOR_other_company_DoNo_Get_returns_not_found()
    {
        var demo = CreateSut();
        var save = await demo.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var other = CreateSut(tenant: InventoryTenantTestHelper.CreateTenantContext(company: "OTHER"));
        var get = await other.GetAsync(save.DoNo!);
        Assert.False(get.Succeeded);
        Assert.Equal(SaDoErrorKind.NotFound, get.ErrorKind);
    }

    [Fact]
    public async Task IDOR_other_company_DoNo_Post_returns_not_found()
    {
        var demo = CreateSut();
        var save = await demo.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var other = CreateSut(tenant: InventoryTenantTestHelper.CreateTenantContext(company: "OTHER"));
        var post = await other.PostAsync([Keyed(save.DoNo!, save.Document!.RowVersion)]);
        Assert.False(post.Succeeded);
        Assert.Contains("not found", post.Posting[0].ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IDOR_other_company_DoNo_ForceClose_returns_not_found()
    {
        // Create + post in DEMO
        var demo = CreateSut();
        var save = await demo.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await demo.PostAsync([Keyed(save.DoNo!, save.Document!.RowVersion)])).Succeeded);
        var posted = await demo.GetAsync(save.DoNo!);

        var other = CreateSut(tenant: InventoryTenantTestHelper.CreateTenantContext(company: "OTHER"));
        var fc = await other.ForceCloseAsync([Keyed(save.DoNo!, posted.Document!.RowVersion)]);
        Assert.False(fc.Succeeded);
        Assert.Contains("not found", fc.Posting[0].ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IDOR_other_company_DoNo_Delete_returns_not_found()
    {
        var demo = CreateSut();
        var save = await demo.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var other = CreateSut(tenant: InventoryTenantTestHelper.CreateTenantContext(company: "OTHER"));
        var del = await other.DeleteAsync([Keyed(save.DoNo!, save.Document!.RowVersion)]);
        Assert.False(del.Succeeded);
        Assert.Contains("not found", del.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // ───────────────────────────────────────────────────────
    // 3. AppInvoice/AppShip defaults on GetCustomerDefaultsAsync
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task GetCustomerDefaults_AppInvoice_AppShip_true_uses_main_address()
    {
        var sut = CreateSut();
        var result = await sut.GetCustomerDefaultsAsync("CUSTAPP", FixedToday);
        Assert.True(result.Succeeded, result.ErrorMessage);
        var def = result.CustomerDefaults!;
        // AppInvoice=true → main address for billing
        Assert.Equal("Apply Main", def.InvName);
        Assert.Equal("MAIN BILL 1", def.InvAddress1);
        // AppShip=true → main address for shipping
        Assert.Equal("Apply Main", def.ShipName);
        Assert.Equal("MAIN BILL 1", def.ShipAddress1);
        // Ship-to addresses scoped to company
        Assert.Single(def.ShipToAddresses);
        Assert.Equal("WH-A", def.ShipToAddresses[0].DeliverTo);
    }

    [Fact]
    public async Task GetCustomerDefaults_AppInvoice_AppShip_false_uses_dedicated_address()
    {
        var sut = CreateSut();
        var result = await sut.GetCustomerDefaultsAsync("CUSTSPEC", FixedToday);
        Assert.True(result.Succeeded, result.ErrorMessage);
        var def = result.CustomerDefaults!;
        Assert.Equal("Bill To Spec", def.InvName);
        Assert.Equal("SPEC BILL 1", def.InvAddress1);
        Assert.Equal("Ship To Spec", def.ShipName);
        Assert.Equal("SPEC SHIP 1", def.ShipAddress1);
    }

    // ───────────────────────────────────────────────────────
    // 4. Post without e-invoice/AR gates (service-only DO)
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task Post_service_only_DO_posts_without_shipment()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 50m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        // No shipment added — service item has StockControl=false
        var post = await sut.PostAsync([Keyed(save.DoNo!, save.Document!.RowVersion)]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(SaDoStatuses.Posted, (await db.SaDos.SingleAsync()).Status);
        // No SP batch created
        Assert.Equal(0, await db.IvTrxBatches.CountAsync(x => x.TrxType == IvTrxTypes.SalesOut));
    }

    // ───────────────────────────────────────────────────────
    // 5. POST_NO_LINES: header with zero details fails post
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task Post_no_lines_fails_POST_NO_LINES()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        // Manually delete details to simulate empty header
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var details = db.SaDoDetails.Where(x => x.DoNo == save.DoNo);
            db.SaDoDetails.RemoveRange(details);
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([Keyed(save.DoNo!, save.Document!.RowVersion)]);
        Assert.False(post.Succeeded);
        Assert.Equal(SaDoPostReasonCodes.NoLines, post.Posting[0].ReasonCode);
    }

    // ───────────────────────────────────────────────────────
    // 6. RefNo namespace: DO SP uses "DO/{doNo}" — does not collide with invoice bare InvNo
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task RefNo_DO_SP_uses_DO_prefix_and_does_not_collide_with_invoice_refno()
    {
        var numbering = new FakeDoDocumentNumberingService();
        var sut = CreateSut(numbering: numbering);
        await SeedBalLocAsync(100m);

        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.DoNo!)).Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        var batch = await db.IvTrxBatches.SingleAsync(x => x.TrxType == IvTrxTypes.SalesOut);
        // RefNo must be "DO/{doNo}", not bare doNo
        Assert.Equal(SaDoSpRefs.ToRefNo(save.DoNo!), batch.RefNo);
        Assert.StartsWith("DO/", batch.RefNo, StringComparison.OrdinalIgnoreCase);

        // A synthetic invoice batch with RefNo = doNo (bare) should NOT be found by DO logic
        db.IvTrxBatches.Add(new IvTrxBatch
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = batch.BatchNo + 100,
            TrxDtTime = FixedToday,
            TrxType = IvTrxTypes.SalesOut,
            BatchStatus = IvBatchStatuses.New,
            RefNo = save.DoNo!, // bare DoNo — must NOT collide
            LocationCode = "SITE",
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "admin"
        });
        await db.SaveChangesAsync();

        // GetAsync still works fine — finds by prefixed RefNo
        var get = await sut.GetAsync(save.DoNo!);
        Assert.True(get.Succeeded, get.ErrorMessage);
        Assert.Equal(SaDoSpRefs.ToRefNo(save.DoNo!), get.Document!.SpBatchNo.HasValue
            ? $"DO/{save.DoNo}"
            : string.Empty);
    }

    // ───────────────────────────────────────────────────────
    // 7. Rollback: stock restored; SP kept NEW
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task Rollback_restores_stock_and_SP_reverts_to_NEW()
    {
        var balId = await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 30m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.DoNo!)).Succeeded);

        var post = await sut.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(70m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
            Assert.Equal(SaDoStatuses.Posted, (await db.SaDos.SingleAsync()).Status);
            Assert.Equal(IvBatchStatuses.Posted,
                (await db.IvTrxBatches.SingleAsync(x => x.TrxType == IvTrxTypes.SalesOut)).BatchStatus);
        }

        var rollback = await sut.RollbackAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(100m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
            Assert.Equal(SaDoStatuses.New, (await db.SaDos.SingleAsync()).Status);
            // SP batch is KEPT (not deleted) but reverted to NEW
            var batch = await db.IvTrxBatches.SingleAsync(x => x.TrxType == IvTrxTypes.SalesOut);
            Assert.Equal(IvBatchStatuses.New, batch.BatchStatus);
            // History records cleared
            Assert.Equal(0, await db.IvTrxHistories.CountAsync());
        }
    }

    private async Task<(SaInvoiceService Service, string InvoiceNo)> PostLinkedInvoiceAsync(
        string doNo, decimal qty = 4m, IDocumentNumberingService? numbering = null)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.SaCusts.SingleAsync(c => c.CompanyCode == "DEMO"
                && c.CustCode == "CUST01")).InvTel = "12345678";
            await db.SaveChangesAsync();
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var postingRepo = new IvStockPostingRepository();
        var salesOrders = new SaSoRepository();
        var invoice = new SaInvoiceService(_factory, tenant, Access().Object,
            new RunningNumberService(), numbering ?? new FakeDoDocumentNumberingService(),
            new FixedCurrentDateService(FixedToday), new SaInvoiceRepository(),
            new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), new IvStockTransactionRepository(),
            postingRepo, InventoryLedgerTestFixture.CreateInventoryPosting(_factory,
                enableBackdatedReplay: true),
            new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(),
                new RunningNumberService()), salesOrders,
            new SaDocApplicationService(salesOrders, new SaDoRepository()),
            new SaCustLookupService(_factory, tenant),
            NullLogger<SaInvoiceService>.Instance);
        var savedInvoice = await invoice.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday, CustCode = "CUST01", Currency = "MYR",
            PayCode = "NET30", SalesmanCode = "SM1",
            Lines = [new SaInvoiceLineRequest
            {
                ICode = "A100", Qty = qty, UnitPrice = 10m,
                FrWarehouse = "MAIN", LinkDo = true, DoNo = doNo, DoLine = 1
            }]
        });
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        var postedInvoice = await invoice.PostAsync([savedInvoice.InvNo!]);
        Assert.True(postedInvoice.Succeeded, postedInvoice.ErrorMessage);
        return (invoice, savedInvoice.InvNo!);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Period_close_reopen_receipt_before_billed_delivery_reconciles_cogs_and_rollback(string method)
    {
        await using (var seed = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(seed);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(seed);
            await InventoryLedgerTestFixture.SeedCostPolicyAsync(seed, method);
            if (method == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(seed, "A100", 7m);
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday, enableBackdatedReplay: true);
        async Task<int> PostReceiptAsync(DateTime date, decimal price)
        {
            var saved = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = date,
                Lines = [new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                    UnitPrice = price, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = "PERIOD_TEST"
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            var posted = await receipt.PostAsync([saved.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            return saved.BatchNo;
        }

        await PostReceiptAsync(new DateTime(2026, 9, 2), 10m);
        var delivery = CreateSut(withLedger: true);
        var savedDo = await delivery.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedDo.Succeeded, savedDo.ErrorMessage);
        var shipped = await ShipAsync(delivery, savedDo.DoNo!);
        Assert.True(shipped.Succeeded, shipped.ErrorMessage);
        var postedDo = await delivery.PostAsync([Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
        Assert.True(postedDo.Succeeded, postedDo.ErrorMessage);
        var invoice = await PostLinkedInvoiceAsync(savedDo.DoNo!);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = Access().Object;
        var close = new IvPeriodCloseService(_factory, tenant, access,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access),
            NullLogger<IvPeriodCloseService>.Instance);
        var from = new DateTime(2026, 9, 1);
        var to = new DateTime(2026, 9, 30);
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);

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
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify Sales COGS replay"
            });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }

        async Task AssertSnapshotAsync(int revision, decimal qty, decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var physical = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            Assert.Equal(qty, Assert.Single(physical.Lines, l => l.LedgerArea == "INVENTORY" && l.ItemCode == "A100").BaseQty);
            var valuation = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            var line = Assert.Single(valuation.Lines, l => l.ItemCode == "A100");
            Assert.Equal(method, line.CostMethod);
            Assert.Equal(qty, line.ClosingQty);
            Assert.Equal(value, line.ClosingValue);
        }

        async Task AssertCurrentAsync(decimal qty, decimal value, decimal cogs)
        {
            var row = Assert.Single((await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = invoice.InvoiceNo })).Rows);
            Assert.True(row.CogsResolved);
            Assert.Equal(40m, row.NetSales);
            Assert.Equal(cogs, row.Cogs);
            Assert.Equal(40m - cogs, row.GrossProfit);
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal(qty, state.OnHandBaseQty);
            Assert.Equal(value, state.InventoryValue);
            Assert.Equal(qty, await db.IvBalLocs.Where(b => b.ICode == "A100").SumAsync(b => b.StdQty));
            var history = await db.IvTrxHistories.SingleAsync(h => h.TrxType == IvTrxTypes.SalesOut && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(cogs, active.Sum(f => f.CostAmount));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "A100").ToListAsync();
                Assert.Equal(qty, layers.Sum(l => l.RemainingQty));
                Assert.Equal(value, layers.Sum(l => l.RemainingValue));
            }
        }

        var initialValue = method == StockCostMethods.Standard ? 42m : 60m;
        var initialCogs = method == StockCostMethods.Standard ? 28m : 40m;
        var replayValue = method switch { StockCostMethods.MovingAverage => 240m, StockCostMethods.Standard => 112m, _ => 220m };
        var replayCogs = method switch { StockCostMethods.MovingAverage => 60m, StockCostMethods.Standard => 28m, _ => 80m };

        await CloseAsync();
        await AssertSnapshotAsync(1, 6m, initialValue);
        await AssertCurrentAsync(6m, initialValue, initialCogs);
        await ReopenAsync();
        var lateBatch = await PostReceiptAsync(new DateTime(2026, 9, 1, 8, 0, 0), 20m);
        await CloseAsync();
        await AssertSnapshotAsync(2, 16m, replayValue);
        await AssertCurrentAsync(16m, replayValue, replayCogs);
        var blocked = await receipt.RollbackAsync([lateBatch]);
        Assert.False(blocked.Succeeded);
        await AssertCurrentAsync(16m, replayValue, replayCogs);

        await ReopenAsync();
        var rolledBack = await receipt.RollbackAsync([lateBatch]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        var deleted = await receipt.DeleteAsync([lateBatch]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        await CloseAsync();
        await AssertSnapshotAsync(1, 6m, initialValue);
        await AssertSnapshotAsync(2, 16m, replayValue);
        await AssertSnapshotAsync(3, 6m, initialValue);
        await AssertCurrentAsync(6m, initialValue, initialCogs);
    }

    [Theory]
    [InlineData(false, false, false, false, false, false, false, false, false)]
    [InlineData(true, false, false, false, false, false, false, false, false)]
    [InlineData(false, true, false, false, false, false, false, false, false)]
    [InlineData(false, false, true, false, false, false, false, false, false)]
    [InlineData(true, false, true, false, false, false, false, false, false)]
    [InlineData(false, false, false, true, false, false, false, false, false)]
    [InlineData(true, false, false, true, false, false, false, false, false)]
    [InlineData(false, true, false, true, false, false, false, false, false)]
    [InlineData(false, false, true, true, false, false, false, false, false)]
    [InlineData(true, false, true, true, false, false, false, false, false)]
    [InlineData(false, false, false, false, true, false, false, false, false)]
    [InlineData(true, false, false, false, true, false, false, false, false)]
    [InlineData(false, false, true, false, true, false, false, false, false)]
    [InlineData(true, false, true, false, true, false, false, false, false)]
    [InlineData(false, true, false, false, true, false, false, false, false)]
    [InlineData(false, false, false, false, true, true, false, false, false)]
    [InlineData(true, false, false, false, true, true, false, false, false)]
    [InlineData(false, false, true, false, true, true, false, false, false)]
    [InlineData(true, false, true, false, true, true, false, false, false)]
    [InlineData(false, false, false, false, true, true, true, false, false)]
    [InlineData(true, false, true, false, true, true, true, false, false)]
    [InlineData(false, false, false, false, true, true, true, true, false)]
    [InlineData(true, false, true, false, true, true, true, true, false)]
    [InlineData(false, false, false, false, true, true, true, true, true)]
    [InlineData(true, false, true, false, true, true, true, true, true)]
    public async Task Backdated_receipt_preserves_return_on_invoiced_delivery(
        bool goodsReceipt, bool damageInvoiceApplication, bool noteFirst, bool wac, bool fifo,
        bool fifoRepriced, bool consumeReturn, bool splitSale, bool returnSpansLayers)
    {
        var balId = await SeedBalLocAsync(fifoRepriced ? 0m : 15m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            if (fifo)
            {
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
                if (fifoRepriced)
                    await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m, StockCostMethods.Fifo);
                else
                    await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, "A100",
                        [new FifoLayerSeed(15m, 3m, FixedToday.AddDays(-5))]);
            }
            else if (wac)
            {
                await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 3m);
            }
            else
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 6.5m);
                await InventoryLedgerTestFixture.SeedCostStateAsync(
                    db, "A100", 15m, 6.5m, StockCostMethods.Standard);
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
        if (fifoRepriced)
        {
            var newerReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(
                _factory, FixedToday, enableBackdatedReplay: true);
            var savedNewer = await newerReceipt.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = FixedToday, RefNo = "AUTO",
                Lines = [new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = splitSale ? 2m : 15m, UnitPrice = 3m, PriceConfirmed = true,
                    Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
                }]
            });
            Assert.True(savedNewer.Succeeded, savedNewer.ErrorMessage);
            var postedNewer = await newerReceipt.PostAsync([savedNewer.BatchNo]);
            Assert.True(postedNewer.Succeeded, postedNewer.ErrorMessage);
            if (splitSale)
            {
                var secondNewer = await newerReceipt.SaveNewAsync(new IvMiscReceiptSaveRequest
                {
                    TrxDate = FixedToday, RefNo = "AUTO",
                    Lines = [new IvMiscReceiptLineRequest
                    {
                        ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                        Quantity = 13m, UnitPrice = 4m, PriceConfirmed = true,
                        Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
                    }]
                });
                Assert.True(secondNewer.Succeeded, secondNewer.ErrorMessage);
                var postedSecond = await newerReceipt.PostAsync([secondNewer.BatchNo]);
                Assert.True(postedSecond.Succeeded, postedSecond.ErrorMessage);
            }
        }
        var delivery = CreateSut(withLedger: true);
        var savedDo = await delivery.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedDo.Succeeded, savedDo.ErrorMessage);
        Assert.True((await ShipAsync(delivery, savedDo.DoNo!)).Succeeded);
        var postedDo = await delivery.PostAsync([
            Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
        Assert.True(postedDo.Succeeded, postedDo.ErrorMessage);
        var invoice = await PostLinkedInvoiceAsync(savedDo.DoNo!);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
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
            InvNo = invoice.InvoiceNo, SalesmanCode = "SM1", ReturnStock = true,
            Lines = [new SaCdnLineRequest
            {
                ICode = "A100", Qty = returnSpansLayers ? 3m : 1m, UnitPrice = 10m, SourceInvLine = 1,
                CostPrice = wac ? 3m : 0m,
                FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(savedNote.Succeeded, savedNote.ErrorMessage);
        var postedNote = await note.PostAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = savedNote.Document!.RowVersion
        }]);
        Assert.True(postedNote.Succeeded, postedNote.ErrorMessage);
        IvMiscIssueService? laterIssue = null;
        var laterIssueBatchNo = 0;
        if (consumeReturn)
        {
            laterIssue = InventoryLedgerTestFixture.CreateMiscIssue(
                _factory, FixedToday, enableBackdatedReplay: true);
            var savedIssue = await laterIssue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = balId, ICode = "A100", FrWarehouse = "MAIN",
                    FrLocation = "BIN1", FrLotNo = string.Empty, Quantity = 12m,
                    Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
                }]
            });
            Assert.True(savedIssue.Succeeded, savedIssue.ErrorMessage);
            laterIssueBatchNo = savedIssue.BatchNo;
            var postedIssue = await laterIssue.PostAsync([laterIssueBatchNo]);
            Assert.True(postedIssue.Succeeded, postedIssue.ErrorMessage);
        }
        if (damageInvoiceApplication)
        {
            await using var db = await _factory.CreateDbContextAsync();
            (await db.SaDocApplications.SingleAsync()).AppliedQty = 3m;
            await db.SaveChangesAsync();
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
        var postedReceipt = await PostReceiptAsync();
        if (damageInvoiceApplication)
        {
            Assert.False(postedReceipt.Succeeded);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(12m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(wac || fifo ? 36m : 78m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == receiptBatchNo)).BatchStatus);
            return;
        }
        Assert.True(postedReceipt.Succeeded, postedReceipt.ErrorMessage);
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
        var row = Assert.Single((await inquiry.SearchAsync(
            new SalesGrossProfitInquiryQuery { InvoiceNo = invoice.InvoiceNo })).Rows);
        Assert.True(row.CogsResolved);
        Assert.Equal("SA_DO", row.CogsOwnerType);
        Assert.Equal(returnSpansLayers ? 10m : fifoRepriced ? 30m : fifo ? 9m : wac ? 14.25m : 19.5m, row.Cogs);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(returnSpansLayers ? 7m : consumeReturn ? 5m : 17m,
                (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(returnSpansLayers ? 46m : consumeReturn ? splitSale ? 26m : 22m
                    : fifoRepriced ? 65m : fifo ? 86m : wac ? 80.75m : 110.5m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
            var activeAllocation = await db.SalesReturnCostAllocations.AsNoTracking()
                .SingleAsync(a => a.ReversesAllocationId == null
                    && !db.SalesReturnCostAllocations.Any(r => r.ReversesAllocationId == a.Id));
            Assert.Equal("SA_DO", activeAllocation.OriginalOwnerType);
            if (fifoRepriced)
            {
                Assert.Equal(returnSpansLayers ? 30m : 10m, activeAllocation.ReturnedCostAmount);
                var returnLayer = await db.StockFifoLayers.SingleAsync(l =>
                    l.OriginValuationFactId == activeAllocation.ReturnValuationFactId);
                Assert.Equal(returnSpansLayers ? 20m : 7m, returnLayer.AccumulatedAdjustment);
                Assert.Equal(returnSpansLayers ? 30m : 10m, returnLayer.RemainingValue);
                if (consumeReturn)
                {
                    var history = await db.IvTrxHistories.SingleAsync(h =>
                        h.BatchNo == laterIssueBatchNo && h.EntryRole == "ORIGINAL");
                    var active = (await StockReplayValuationGenerationResolver.ResolveAsync(
                        db, "DEMO", "HQ", [history]))[history.Id];
                    Assert.Equal(splitSale ? 52m : 43m, active.Sum(f => f.CostAmount));
                }
            }
            if (wac)
            {
                var activeReturn = await db.StockValuationFacts.SingleAsync(f =>
                    f.Id == activeAllocation.ReturnValuationFactId);
                Assert.Equal(3m, activeReturn.TransactionCostAmount);
                Assert.Equal(1.58333333m, activeReturn.ExchangeRate);
            }
        }
        var currentNote = await note.GetAsync(savedNote.DocNo!);
        async Task RollbackNoteAsync()
        {
            var noteRollback = await note.RollbackAsync([new SaCdnKeyedRequest
            {
                DocNo = savedNote.DocNo!, RowVersion = currentNote.Document!.RowVersion
            }]);
            Assert.True(noteRollback.Succeeded, noteRollback.ErrorMessage);
        }
        if (noteFirst)
        {
            await RollbackNoteAsync();
            if (laterIssue is not null)
            {
                var issueRollback = await laterIssue.RollbackAsync([laterIssueBatchNo]);
                Assert.True(issueRollback.Succeeded, issueRollback.ErrorMessage);
            }
        }
        var receiptRollback = await RollbackReceiptAsync();
        Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
        if (!noteFirst)
        {
            if (laterIssue is not null)
            {
                var issueRollback = await laterIssue.RollbackAsync([laterIssueBatchNo]);
                Assert.True(issueRollback.Succeeded, issueRollback.ErrorMessage);
            }
            await RollbackNoteAsync();
        }
        currentNote = await note.GetAsync(savedNote.DocNo!);
        var deleted = await note.DeleteAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = currentNote.Document!.RowVersion
        }]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        var invoiceRollback = await invoice.Service.RollbackAsync([invoice.InvoiceNo]);
        Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        var doRollback = await delivery.RollbackAsync([
            Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
        Assert.True(doRollback.Succeeded, doRollback.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(splitSale ? 58m : wac || fifo ? 45m : 97.5m,
            (await final.StockCostStates.SingleAsync()).InventoryValue);
        if (goodsReceipt)
            Assert.Equal(0m, (await final.PoOrderDetails.SingleAsync()).RecvQty);
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    [InlineData(true, false, 1)]
    [InlineData(true, false, 2)]
    [InlineData(false, false, 3)]
    public async Task Backdated_fifo_receipt_reprices_delivery_and_rolls_back(
        bool billed, bool rollbackDeliveryFirst, int dependency)
    {
        var balId = await SeedBalLocAsync(2m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, "A100",
                [new FifoLayerSeed(2m, 3m, FixedToday.AddDays(-5))]);
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(
            _factory, FixedToday, enableBackdatedReplay: true);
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
        var laterReceipt = await receipt.SaveNewAsync(ReceiptRequest(FixedToday, 13m, 4m));
        Assert.True(laterReceipt.Succeeded, laterReceipt.ErrorMessage);
        Assert.True((await receipt.PostAsync([laterReceipt.BatchNo])).Succeeded);
        var delivery = CreateSut(withLedger: true);
        var savedDo = await delivery.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedDo.Succeeded, savedDo.ErrorMessage);
        Assert.True((await ShipAsync(delivery, savedDo.DoNo!)).Succeeded);
        var postedDo = await delivery.PostAsync([
            Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
        Assert.True(postedDo.Succeeded, postedDo.ErrorMessage);
        var invoice = billed ? await PostLinkedInvoiceAsync(savedDo.DoNo!,
                dependency == 1 ? 2m : 4m) :
            ((SaInvoiceService Service, string InvoiceNo)?)null;
        if (dependency == 2)
        {
            await using var db = await _factory.CreateDbContextAsync();
            db.SaCdns.Add(new SaCdn
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = "CN-TEST",
                DocDate = FixedToday, Status = ErpWeb.Core.Sales.SaCdnStatuses.Posted,
                Type = ErpWeb.Core.Sales.SaCdnTypes.CreditNote, CustCode = "CUST01",
                InvNo = invoice!.Value.InvoiceNo
            });
            await db.SaveChangesAsync();
        }
        var historical = await receipt.SaveNewAsync(ReceiptRequest(FixedToday.AddDays(-1), 5m, 10m));
        Assert.True(historical.Succeeded, historical.ErrorMessage);
        var posted = await receipt.PostAsync([historical.BatchNo]);
        if (dependency == 2)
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
        if (dependency == 3)
            invoice = await PostLinkedInvoiceAsync(savedDo.DoNo!);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var history = await db.IvTrxHistories.SingleAsync(h =>
                h.TrxType == IvTrxTypes.SalesOut && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(26m, active.Sum(f => f.CostAmount));
            Assert.All(active, fact => Assert.Equal("SA_DO", fact.SourceDocumentType));
            Assert.Equal(16m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(82m, (await db.StockCostStates.SingleAsync()).InventoryValue);
        }
        if (invoice is not null)
        {
            var inquiry = new SalesGrossProfitInquiryService(
                _factory, InventoryTenantTestHelper.CreateTenantContext());
            var row = Assert.Single((await inquiry.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = invoice.Value.InvoiceNo })).Rows);
            Assert.True(row.CogsResolved);
            Assert.Equal(dependency == 1 ? 13m : 26m, row.Cogs);
        }
        if (!rollbackDeliveryFirst)
        {
            var receiptRollback = await receipt.RollbackAsync([historical.BatchNo]);
            Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
        }
        if (invoice is not null)
        {
            var invoiceRollback = await invoice.Value.Service.RollbackAsync([invoice.Value.InvoiceNo]);
            Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        }
        var doRollback = await delivery.RollbackAsync([
            Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
        Assert.True(doRollback.Succeeded, doRollback.ErrorMessage);
        if (rollbackDeliveryFirst)
        {
            var receiptRollback = await receipt.RollbackAsync([historical.BatchNo]);
            Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
        }
        var laterRollback = await receipt.RollbackAsync([laterReceipt.BatchNo]);
        Assert.True(laterRollback.Succeeded, laterRollback.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(2m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        Assert.Equal(6m, (await final.StockCostStates.SingleAsync()).InventoryValue);
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    [InlineData(true, false, 1)]
    [InlineData(true, false, 2)]
    public async Task Backdated_standard_receipt_before_delivery_can_be_rolled_back(
        bool billed, bool rollbackDeliveryFirst, int unsupported)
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
        var delivery = CreateSut(withLedger: true);
        var savedDo = await delivery.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedDo.Succeeded, savedDo.ErrorMessage);
        Assert.True((await ShipAsync(delivery, savedDo.DoNo!)).Succeeded);
        var postedDo = await delivery.PostAsync([
            Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
        Assert.True(postedDo.Succeeded, postedDo.ErrorMessage);
        var invoice = billed ? await PostLinkedInvoiceAsync(savedDo.DoNo!,
                unsupported == 1 ? 2m : 4m) :
            ((SaInvoiceService Service, string InvoiceNo)?)null;
        if (unsupported == 2)
        {
            await using var db = await _factory.CreateDbContextAsync();
            (await db.SaDocApplications.SingleAsync()).AppliedQty = 3m;
            await db.SaveChangesAsync();
        }

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(
            _factory, FixedToday, enableBackdatedReplay: true);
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
        var postedReceipt = await receipt.PostAsync([savedReceipt.BatchNo]);
        if (unsupported == 2)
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
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var history = await db.IvTrxHistories.SingleAsync(h =>
                h.TrxType == IvTrxTypes.SalesOut && h.EntryRole == "ORIGINAL");
            var facts = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(26m, facts.Sum(f => f.CostAmount));
            Assert.Equal(16m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(104m, (await db.StockCostStates.SingleAsync()).InventoryValue);
        }
        if (invoice is not null)
        {
            var inquiry = new SalesGrossProfitInquiryService(
                _factory, InventoryTenantTestHelper.CreateTenantContext());
            var row = Assert.Single((await inquiry.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = invoice.Value.InvoiceNo })).Rows);
            Assert.True(row.CogsResolved);
            Assert.Equal(unsupported == 1 ? 13m : 26m, row.Cogs);
        }
        if (!rollbackDeliveryFirst)
        {
            var receiptRollback = await receipt.RollbackAsync([savedReceipt.BatchNo]);
            Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
        }
        if (invoice is not null)
        {
            var invoiceRollback = await invoice.Value.Service.RollbackAsync([invoice.Value.InvoiceNo]);
            Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        }
        var doRollback = await delivery.RollbackAsync([
            Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
        Assert.True(doRollback.Succeeded, doRollback.ErrorMessage);
        if (rollbackDeliveryFirst)
        {
            var receiptRollback = await receipt.RollbackAsync([savedReceipt.BatchNo]);
            Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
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
    [InlineData(false, 8)]
    [InlineData(false, 9)]
    [InlineData(false, 10)]
    [InlineData(false, 11)]
    [InlineData(false, 12)]
    [InlineData(false, 13)]
    public Task Backdated_wac_receipt_reprices_do_and_both_can_roll_back(
        bool rollbackDoFirst, int returnAllocationStage) =>
        ExerciseBackdatedWacReceiptBeforeDoAsync(rollbackDoFirst, returnAllocationStage, receiptShape: 0);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    [InlineData(5, 1)]
    [InlineData(5, 2)]
    [InlineData(6, 1)]
    [InlineData(6, 2)]
    public Task Backdated_multiline_wac_receipt_reprices_do_and_both_can_roll_back(
        int returnAllocationStage, int receiptShape) =>
        ExerciseBackdatedWacReceiptBeforeDoAsync(false, returnAllocationStage, receiptShape);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public Task Backdated_multiline_wac_receipt_rolls_back_after_do(int receiptShape) =>
        ExerciseBackdatedWacReceiptBeforeDoAsync(true, 0, receiptShape);

    private async Task ExerciseBackdatedWacReceiptBeforeDoAsync(
        bool rollbackDoFirst, int returnAllocationStage, int receiptShape)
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
        }
        var delivery = CreateSut(withLedger: true);
        var savedDo = await delivery.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedDo.Succeeded, savedDo.ErrorMessage);
        Assert.True((await ShipAsync(delivery, savedDo.DoNo!)).Succeeded);
        var postedDo = await delivery.PostAsync([
            Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
        Assert.True(postedDo.Succeeded, postedDo.ErrorMessage);

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(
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
        var savedReceipt = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1), RefNo = "AUTO",
            Lines = receiptLines
        });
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
                ReturnDocumentLine = 1, ReturnCostingRevision = 0,
                OriginalValuationFactId = fact.Id, OriginalOwnerType = "SA_DO",
                OriginalOwnerDocumentNo = savedDo.DoNo!, OriginalOwnerDocumentLine = "1",
                ReturnedBaseQty = 1m, ReturnedCostAmount = 3m,
                StockPostingId = fact.StockPostingId,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }
        async Task AddCreditNoteAsync(string invoiceNo)
        {
            await using var db = await _factory.CreateDbContextAsync();
            db.SaCdns.Add(new SaCdn
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = "CN-TEST",
                DocDate = FixedToday, Status = ErpWeb.Core.Sales.SaCdnStatuses.Posted,
                Type = ErpWeb.Core.Sales.SaCdnTypes.CreditNote, CustCode = "CUST01",
                InvNo = invoiceNo
            });
            await db.SaveChangesAsync();
        }
        (SaInvoiceService Service, string InvoiceNo)? linkedInvoice = null;
        if (returnAllocationStage is 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13)
            linkedInvoice = await PostLinkedInvoiceAsync(savedDo.DoNo!,
                returnAllocationStage == 6 ? 2m : 4m);
        if (returnAllocationStage == 3)
        {
            await using (var db = await _factory.CreateDbContextAsync())
            {
                (await db.SaDoDetails.SingleAsync()).InvNo = "INV-TEST";
                await db.SaveChangesAsync();
            }
        }
        if (returnAllocationStage is 1 or 3 or 7 or 8 or 9)
        {
            if (returnAllocationStage is 1 or 8)
                await AddReturnAllocationAsync();
            if (returnAllocationStage == 7)
                await AddCreditNoteAsync(linkedInvoice!.Value.InvoiceNo);
            if (returnAllocationStage == 9)
            {
                await using var db = await _factory.CreateDbContextAsync();
                (await db.SaDocApplications.SingleAsync()).AppliedQty = 3m;
                await db.SaveChangesAsync();
            }
            var rejected = await receipt.PostAsync([savedReceipt.BatchNo]);
            Assert.False(rejected.Succeeded);
            var expectedError = returnAllocationStage switch
            {
                1 or 8 => "return allocation",
                3 => "line is billed",
                _ => "linked invoice or credit/debit note"
            };
            Assert.Contains(expectedError,
                rejected.ErrorMessage,
                StringComparison.OrdinalIgnoreCase);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(11m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(33m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
            return;
        }
        var postedReceipt = await receipt.PostAsync([savedReceipt.BatchNo]);
        Assert.True(postedReceipt.Succeeded, postedReceipt.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var history = await db.IvTrxHistories.SingleAsync(h =>
                h.TrxType == IvTrxTypes.SalesOut && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(19m, active.Sum(f => f.CostAmount));
            Assert.All(active, f => Assert.Equal("SA_DO", f.SourceDocumentType));
            Assert.Equal(receiptShape == 2 ? 13m : 16m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(76m, (await db.StockCostStates.SingleAsync()).InventoryValue);
        }

        if (returnAllocationStage is 2 or 11 or 12)
        {
            if (returnAllocationStage == 12)
                await AddCreditNoteAsync(linkedInvoice!.Value.InvoiceNo);
            else
                await AddReturnAllocationAsync();
            var rejected = await receipt.RollbackAsync([savedReceipt.BatchNo]);
            Assert.False(rejected.Succeeded);
            Assert.Contains(returnAllocationStage == 12 ? "credit/debit note" : "return allocation", rejected.ErrorMessage,
                StringComparison.OrdinalIgnoreCase);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(receiptShape == 2 ? 13m : 16m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(76m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
            return;
        }
        if (returnAllocationStage is 4 or 5 or 6 or 10 or 13)
        {
            linkedInvoice ??= await PostLinkedInvoiceAsync(savedDo.DoNo!);
            var tenant = InventoryTenantTestHelper.CreateTenantContext();
            var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
            var row = Assert.Single((await inquiry.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = linkedInvoice.Value.InvoiceNo })).Rows);
            Assert.True(row.CogsResolved);
            Assert.Equal(returnAllocationStage == 6 ? 9.5m : 19m, row.Cogs);
            Assert.Equal("SA_DO", row.CogsOwnerType);
            if (returnAllocationStage == 13)
            {
                var stockReturn = InventoryLedgerTestFixture.CreateStockReturn(_factory, FixedToday);
                var savedReturn = await stockReturn.SaveNewAsync(new IvStockReturnSaveRequest
                {
                    TrxDate = FixedToday,
                    Lines = [new IvStockReturnLineRequest
                    {
                        SourceInvNo = linkedInvoice.Value.InvoiceNo, SourceInvoiceLine = 1,
                        ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                        Quantity = 1m, Uom = "EA", IClassCode = "RAW",
                        IStatus = "ACTIVE", Reason = IvReturnReasons.Return
                    }]
                });
                Assert.True(savedReturn.Succeeded, savedReturn.ErrorMessage);
                var postedReturn = await stockReturn.PostAsync([savedReturn.BatchNo]);
                Assert.True(postedReturn.Succeeded, postedReturn.ErrorMessage);
                await using (var db = await _factory.CreateDbContextAsync())
                    Assert.Equal(4.75m, (await db.SalesReturnCostAllocations
                        .SingleAsync(a => a.ReversesAllocationId == null)).ReturnedCostAmount);
                var returned = await stockReturn.RollbackAsync([savedReturn.BatchNo]);
                Assert.True(returned.Succeeded, returned.ErrorMessage);
            }
            if (returnAllocationStage != 10)
            {
                var billedReceiptRollback = await receipt.RollbackAsync([savedReceipt.BatchNo]);
                Assert.True(billedReceiptRollback.Succeeded, billedReceiptRollback.ErrorMessage);
                var restored = Assert.Single((await inquiry.SearchAsync(
                    new SalesGrossProfitInquiryQuery { InvoiceNo = linkedInvoice.Value.InvoiceNo })).Rows);
                Assert.Equal(returnAllocationStage == 6 ? 6m : 12m, restored.Cogs);
            }
            var invoiceRollback = await linkedInvoice.Value.Service.RollbackAsync(
                [linkedInvoice.Value.InvoiceNo]);
            Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
            var doRollback = await delivery.RollbackAsync([
                Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
            Assert.True(doRollback.Succeeded, doRollback.ErrorMessage);
            if (returnAllocationStage == 10)
            {
                var billedReceiptRollback = await receipt.RollbackAsync([savedReceipt.BatchNo]);
                Assert.False(billedReceiptRollback.Succeeded);
                await using var unchanged = await _factory.CreateDbContextAsync();
                Assert.Equal(IvBatchStatuses.Posted, (await unchanged.IvTrxBatches
                    .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
                var state = await unchanged.StockCostStates.SingleAsync();
                Assert.Equal((20m, 95m), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(20m, (await unchanged.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(19m, (await unchanged.StockValuationFacts.SingleAsync(f =>
                    f.SourceDocumentType == "SA_DO" && f.MovementCode == "SALE_OUT_REVERSAL"
                    && f.StockPosting!.PostingRole == "REVERSAL")).CostAmount);
                return;
            }
            await using var finalBilled = await _factory.CreateDbContextAsync();
            Assert.Equal(1, await finalBilled.IvTrxHistories.CountAsync(h =>
                h.TrxType == IvTrxTypes.SalesOut && h.EntryRole == "ORIGINAL"));
            Assert.Equal(15m, (await finalBilled.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            if (receiptShape == 2)
                Assert.Equal(0m, (await finalBilled.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.LocCode == "BIN2")).StdQty);
            Assert.Equal(45m, (await finalBilled.StockCostStates.SingleAsync()).InventoryValue);
            return;
        }

        if (rollbackDoFirst)
        {
            var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, FixedToday,
                enableBackdatedReplay: true);
            var laterIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = balId, ICode = "A100", FrWarehouse = "MAIN",
                    FrLocation = "BIN1", FrLotNo = string.Empty, Quantity = 1m,
                    Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
                }]
            });
            Assert.True(laterIssue.Succeeded, laterIssue.ErrorMessage);
            Assert.True((await issue.PostAsync([laterIssue.BatchNo])).Succeeded);
            var rejectedDo = await delivery.RollbackAsync([
                Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
            Assert.False(rejectedDo.Succeeded);
            await using (var unchanged = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(SaDoStatuses.Posted,
                    (await unchanged.SaDos.SingleAsync()).Status);
                Assert.Equal(receiptShape == 2 ? 12m : 15m, (await unchanged.IvBalLocs.SingleAsync(b =>
                    b.Id == balId)).StdQty);
                Assert.Equal(71.25m,
                    (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            }
            Assert.True((await issue.RollbackAsync([laterIssue.BatchNo])).Succeeded);
            var doRollbackFirst = await delivery.RollbackAsync([
                Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
            Assert.True(doRollbackFirst.Succeeded, doRollbackFirst.ErrorMessage);
            await using var afterDo = await _factory.CreateDbContextAsync();
            Assert.Equal(receiptShape == 2 ? 17m : 20m, (await afterDo.IvBalLocs.SingleAsync(b =>
                b.Id == balId)).StdQty);
            Assert.Equal(95m, (await afterDo.StockCostStates.SingleAsync()).InventoryValue);
            var reversal = await afterDo.StockValuationFacts.AsNoTracking()
                .SingleAsync(f => f.SourceDocumentType == "SA_DO"
                    && f.ReversesValuationFactId != null
                    && f.StockPosting!.PostingRole == "REVERSAL");
            await afterDo.StockValuationFacts.Where(f => f.Id == reversal.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(f => f.CostAmount,
                    reversal.CostAmount + 1m));
            var corruptRollback = await receipt.RollbackAsync([savedReceipt.BatchNo]);
            Assert.False(corruptRollback.Succeeded);
            Assert.Contains("later cost", corruptRollback.ErrorMessage,
                StringComparison.OrdinalIgnoreCase);
            await afterDo.StockValuationFacts.Where(f => f.Id == reversal.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(f => f.CostAmount,
                    reversal.CostAmount));
            var blocked = await receipt.RollbackAsync([savedReceipt.BatchNo]);
            Assert.False(blocked.Succeeded);
            await using var afterBlockedReceipt = await _factory.CreateDbContextAsync();
            Assert.Equal(IvBatchStatuses.Posted, (await afterBlockedReceipt.IvTrxBatches
                .SingleAsync(b => b.BatchNo == savedReceipt.BatchNo)).BatchStatus);
            var state = await afterBlockedReceipt.StockCostStates.SingleAsync();
            Assert.Equal((20m, 95m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(receiptShape == 2 ? 17m : 20m,
                (await afterBlockedReceipt.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
            Assert.Equal(19m, (await afterBlockedReceipt.StockValuationFacts.SingleAsync(f =>
                f.SourceDocumentType == "SA_DO" && f.MovementCode == "SALE_OUT_REVERSAL"
                && f.StockPosting!.PostingRole == "REVERSAL")).CostAmount);
            return;
        }
        var receiptRollback = await receipt.RollbackAsync([savedReceipt.BatchNo]);
        Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
        if (!rollbackDoFirst)
        {
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var history = await db.IvTrxHistories.SingleAsync(h =>
                    h.TrxType == IvTrxTypes.SalesOut && h.EntryRole == "ORIGINAL");
                var active = (await StockReplayValuationGenerationResolver.ResolveAsync(
                    db, "DEMO", "HQ", [history]))[history.Id];
                Assert.Equal(12m, active.Sum(f => f.CostAmount));
                Assert.Equal(11m, (await db.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
                Assert.Equal(33m, (await db.StockCostStates.SingleAsync()).InventoryValue);
            }
            var doRollback = await delivery.RollbackAsync([
                Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
            Assert.True(doRollback.Succeeded, doRollback.ErrorMessage);
        }
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync(b => b.Id == balId)).StdQty);
        if (receiptShape == 2)
            Assert.Equal(0m, (await final.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.LocCode == "BIN2")).StdQty);
        Assert.Equal(45m, (await final.StockCostStates.SingleAsync()).InventoryValue);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task Backdated_goods_receipt_before_do_restores_po_on_rollback(
        bool billed, int costMethod)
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
        var delivery = CreateSut(withLedger: true);
        var savedDo = await delivery.SaveNewAsync(Request(qty: 4m, price: 10m));
        Assert.True(savedDo.Succeeded, savedDo.ErrorMessage);
        Assert.True((await ShipAsync(delivery, savedDo.DoNo!)).Succeeded);
        var postedDo = await delivery.PostAsync([
            Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
        Assert.True(postedDo.Succeeded, postedDo.ErrorMessage);
        var linkedInvoice = billed ? await PostLinkedInvoiceAsync(savedDo.DoNo!) :
            ((SaInvoiceService Service, string InvoiceNo)?)null;

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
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
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var history = await db.IvTrxHistories.SingleAsync(h =>
                h.TrxType == IvTrxTypes.SalesOut && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(fifo ? 28m : standard ? 26m : 19m, active.Sum(f => f.CostAmount));
            Assert.Equal(fifo ? 2m : 5m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(fifo ? 52m : standard ? 104m : 76m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
        }
        if (linkedInvoice is not null)
        {
            var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
            var repriced = Assert.Single((await inquiry.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = linkedInvoice.Value.InvoiceNo })).Rows);
            Assert.True(repriced.CogsResolved);
            Assert.Equal(fifo ? 28m : standard ? 26m : 19m, repriced.Cogs);
        }
        var grRollback = await gr.RollbackAsync([saved.BatchNo]);
        Assert.True(grRollback.Succeeded, grRollback.ErrorMessage);
        if (linkedInvoice is not null)
        {
            var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
            var restored = Assert.Single((await inquiry.SearchAsync(
                new SalesGrossProfitInquiryQuery { InvoiceNo = linkedInvoice.Value.InvoiceNo })).Rows);
            Assert.True(restored.CogsResolved);
            Assert.Equal(fifo ? 16m : standard ? 26m : 12m, restored.Cogs);
            var invoiceRollback = await linkedInvoice.Value.Service.RollbackAsync(
                [linkedInvoice.Value.InvoiceNo]);
            Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        }
        var doRollback = await delivery.RollbackAsync([
            Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))]);
        Assert.True(doRollback.Succeeded, doRollback.ErrorMessage);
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

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Fifo)]
    [InlineData(StockCostMethods.Standard)]
    public async Task Backdated_receipt_reprices_partially_billed_do_across_two_invoices_without_double_counting_cogs(
        string method)
    {
        var fifo = method == StockCostMethods.Fifo;
        var standard = method == StockCostMethods.Standard;
        var balId = await SeedBalLocAsync(fifo ? 0m : 15m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            if (standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 6.5m);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 6.5m, StockCostMethods.Standard);
                await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(
                    db, "A100", 15m, 6.5m, FixedToday.AddDays(-20), StockCostMethods.Standard);
            }
            else if (fifo)
            {
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m, StockCostMethods.Fifo);
            }
            else
            {
                await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 3m);
                await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(
                    db, "A100", 15m, 3m, FixedToday.AddDays(-20), StockCostMethods.MovingAverage);
            }
            await db.SaveChangesAsync();
        }

        if (fifo)
        {
            var openingMr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday, enableBackdatedReplay: true);
            var openSave = await openingMr.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = FixedToday, RefNo = "AUTO",
                Lines = [new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = 15m, UnitPrice = 4m, PriceConfirmed = true,
                    Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
                }]
            });
            Assert.True(openSave.Succeeded, openSave.ErrorMessage);
            Assert.True((await openingMr.PostAsync([openSave.BatchNo])).Succeeded);
        }

        // Ship 10 EA on one DO, then bill it partially across 2 invoices (4 EA + 6 EA)
        var delivery = CreateSut(withLedger: true);
        var savedDo = await delivery.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True(savedDo.Succeeded, savedDo.ErrorMessage);
        Assert.True((await ShipAsync(delivery, savedDo.DoNo!)).Succeeded);
        Assert.True((await delivery.PostAsync([Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))])).Succeeded);

        var invNumbering = new FakeDoDocumentNumberingService();
        var inv1 = await PostLinkedInvoiceAsync(savedDo.DoNo!, qty: 4m, numbering: invNumbering);
        var inv2 = await PostLinkedInvoiceAsync(savedDo.DoNo!, qty: 6m, numbering: invNumbering);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);

        // Before backdated receipt: INV1 gets 40% of DO COGS, INV2 gets 60% of DO COGS (no double counting!)
        var initialRows = (await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { ItemCode = "A100" })).Rows;
        Assert.Equal(2, initialRows.Count);
        var initialDoCost = fifo ? 40m : standard ? 65m : 30m;
        var initialRow1 = initialRows.Single(r => r.Invoice == inv1.InvoiceNo);
        var initialRow2 = initialRows.Single(r => r.Invoice == inv2.InvoiceNo);
        Assert.Equal(decimal.Round(initialDoCost * 0.4m, 6), initialRow1.Cogs);
        Assert.Equal(decimal.Round(initialDoCost * 0.6m, 6), initialRow2.Cogs);
        Assert.Equal(initialDoCost, initialRow1.Cogs + initialRow2.Cogs);

        // Backdated MR at higher cost (5 EA @ 11m for WAC/Standard, 5 EA @ 10m for FIFO) reprices DO
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday, enableBackdatedReplay: true);
        var backdated = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1), RefNo = "AUTO",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = 5m, UnitPrice = fifo ? 10m : 11m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(backdated.Succeeded, backdated.ErrorMessage);
        var postedMr = await mr.PostAsync([backdated.BatchNo]);
        Assert.True(postedMr.Succeeded, postedMr.ErrorMessage);

        // Expected repriced DO COGS:
        // WAC: (15*3 + 5*11)/20 = 100/20 = 5m/EA -> 10 EA = 50m (INV1 = 20m, INV2 = 30m)
        // FIFO: 5 EA @ 10m + 5 EA @ 4m = 70m (INV1 = 28m, INV2 = 42m)
        // Standard: 10 EA @ 6.5m = 65m (INV1 = 26m, INV2 = 39m)
        var repricedDoCost = fifo ? 70m : standard ? 65m : 50m;
        var repricedRows = (await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { ItemCode = "A100" })).Rows;
        Assert.Equal(2, repricedRows.Count);
        var rep1 = repricedRows.Single(r => r.Invoice == inv1.InvoiceNo);
        var rep2 = repricedRows.Single(r => r.Invoice == inv2.InvoiceNo);
        Assert.Equal(decimal.Round(repricedDoCost * 0.4m, 6), rep1.Cogs);
        Assert.Equal(decimal.Round(repricedDoCost * 0.6m, 6), rep2.Cogs);
        Assert.Equal(repricedDoCost, rep1.Cogs + rep2.Cogs);

        var valuationQuery = new StockValuationQueryService(_factory, tenant);
        var q1 = await valuationQuery.GetInvoiceCogsAsync(inv1.InvoiceNo);
        var q2 = await valuationQuery.GetInvoiceCogsAsync(inv2.InvoiceNo);
        Assert.Equal(decimal.Round(repricedDoCost * 0.4m, 6), q1.TotalCogs);
        Assert.Equal(decimal.Round(repricedDoCost * 0.6m, 6), q2.TotalCogs);
        Assert.Equal(repricedDoCost, q1.TotalCogs + q2.TotalCogs);

        // Rollback MR restores exact original DO COGS and both partial invoices' gross profit
        var rolled = await mr.RollbackAsync([backdated.BatchNo]);
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        var restoredRows = (await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { ItemCode = "A100" })).Rows;
        var res1 = restoredRows.Single(r => r.Invoice == inv1.InvoiceNo);
        var res2 = restoredRows.Single(r => r.Invoice == inv2.InvoiceNo);
        Assert.Equal(decimal.Round(initialDoCost * 0.4m, 6), res1.Cogs);
        Assert.Equal(decimal.Round(initialDoCost * 0.6m, 6), res2.Cogs);
        Assert.Equal(initialDoCost, res1.Cogs + res2.Cogs);
    }

    [Fact]
    public async Task Partially_billed_do_sales_return_attributes_cogs_reduction_only_to_returned_invoice()
    {
        await SeedBalLocAsync(15m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 3m);
            await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(
                db, "A100", 15m, 3m, FixedToday.AddDays(-20), StockCostMethods.MovingAverage);
            await db.SaveChangesAsync();
        }

        // Ship 10 EA on one DO @ 3m/EA (total COGS = 30m), then bill across INV-1 (4 EA) and INV-2 (6 EA).
        var delivery = CreateSut(withLedger: true);
        var savedDo = await delivery.SaveNewAsync(Request(qty: 10m, price: 10m));
        Assert.True(savedDo.Succeeded, savedDo.ErrorMessage);
        Assert.True((await ShipAsync(delivery, savedDo.DoNo!)).Succeeded);
        Assert.True((await delivery.PostAsync([Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))])).Succeeded);

        var invNumbering = new FakeDoDocumentNumberingService();
        var inv1 = await PostLinkedInvoiceAsync(savedDo.DoNo!, qty: 4m, numbering: invNumbering);
        var inv2 = await PostLinkedInvoiceAsync(savedDo.DoNo!, qty: 6m, numbering: invNumbering);

        // Return 2 EA with stock via SA_CDN against INV-1 only (returned cost = 6m).
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var note = new SaCdnService(_factory, tenant, Access().Object,
            new FakeCdnDocumentNumberingService(), new RunningNumberService(),
            new FixedCurrentDateService(FixedToday), new SaCdnRepository(),
            new SaInvoiceRepository(), new IvStockPostingRepository(),
            new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
            NullLogger<SaCdnService>.Instance);
        var savedNote = await note.SaveNewAsync(new SaCdnSaveRequest
        {
            Type = "CN", DocDate = FixedToday, CustCode = "CUST01", Currency = "MYR",
            InvNo = inv1.InvoiceNo, SalesmanCode = "SM1", ReturnStock = true,
            Lines = [new SaCdnLineRequest
            {
                ICode = "A100", Qty = 2m, UnitPrice = 10m, SourceInvLine = 1,
                CostPrice = 3m, FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(savedNote.Succeeded, savedNote.ErrorMessage);
        var postedNote = await note.PostAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = savedNote.Document!.RowVersion
        }]);
        Assert.True(postedNote.Succeeded, postedNote.ErrorMessage);

        // Verify the return allocation is persisted as SA_CDN and reduces ONLY INV-1 COGS (12 - 6 = 6m),
        // leaving INV-2 COGS untouched at 18m.
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            var alloc = await verify.SalesReturnCostAllocations.AsNoTracking().SingleAsync();
            Assert.Equal("SA_CDN", alloc.ReturnDocumentType);
            Assert.Equal(6m, alloc.ReturnedCostAmount);
        }

        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
        var rows = (await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { ItemCode = "A100" })).Rows;
        Assert.Equal(2, rows.Count);
        var row1 = rows.Single(r => r.Invoice == inv1.InvoiceNo);
        var row2 = rows.Single(r => r.Invoice == inv2.InvoiceNo);
        Assert.Equal(6m, row1.Cogs);
        Assert.Equal(18m, row2.Cogs);
        Assert.Equal(24m, row1.Cogs + row2.Cogs);
        Assert.True(row1.RevenueResolved);
        Assert.True(row2.RevenueResolved);
        Assert.Equal(20m, row1.NetSales);
        Assert.Equal(60m, row2.NetSales);
        Assert.Equal(14m, row1.GrossProfit);
        Assert.Equal(42m, row2.GrossProfit);

        // Invoice cost remains gross; only the matched return reduces the profit inquiry's cost.
        var valuation = new StockValuationQueryService(_factory, tenant);
        var gross1 = await valuation.GetInvoiceCogsAsync(inv1.InvoiceNo);
        var gross2 = await valuation.GetInvoiceCogsAsync(inv2.InvoiceNo);
        Assert.True(gross1.IsFullyResolved);
        Assert.True(gross2.IsFullyResolved);
        Assert.Equal(12m, gross1.TotalCogs);
        Assert.Equal(18m, gross2.TotalCogs);

        var currentNote = await note.GetAsync(savedNote.DocNo!);
        var rolledBack = await note.RollbackAsync([new SaCdnKeyedRequest
        {
            DocNo = savedNote.DocNo!, RowVersion = currentNote.Document!.RowVersion
        }]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        var afterRollback = (await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { ItemCode = "A100" })).Rows;
        Assert.Equal(12m, afterRollback.Single(r => r.Invoice == inv1.InvoiceNo).Cogs);
        Assert.Equal(18m, afterRollback.Single(r => r.Invoice == inv2.InvoiceNo).Cogs);
        Assert.Equal(12m, (await valuation.GetInvoiceCogsAsync(inv1.InvoiceNo)).TotalCogs);
    }

    [Fact]
    public async Task Backdated_wac_receipt_reprices_multiline_do_and_mixed_direct_linked_invoice()
    {
        var balA = await SeedBalLocAsync(15m, FixedToday.AddDays(-5));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCompanyAsync(db);
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 3m);
            await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(
                db, "A100", 15m, 3m, FixedToday.AddDays(-20), StockCostMethods.MovingAverage);
            db.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = "DEMO", ICode = "B200", IDesc = "Item B",
                IClassCode = "RAW", StdUom = "EA", SellingUom = "EA",
                StdPackSize = 1m, IsActive = true, StockControl = true
            });
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "B200",
                WhCode = "MAIN", LocCode = "BIN1", LotNo = string.Empty,
                IStatus = "ACTIVE", StdQty = 10m, StdUom = "EA",
                UnitPrice = 5m, TransDate = FixedToday.AddDays(-5)
            });
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "B200", 10m, 5m);
            await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(
                db, "B200", 10m, 5m, FixedToday.AddDays(-20), StockCostMethods.MovingAverage);
            (await db.SaCusts.SingleAsync(c => c.CompanyCode == "DEMO" && c.CustCode == "CUST01")).InvTel = "12345678";
            await db.SaveChangesAsync();
        }

        // Multi-line DO: line 1 = A100 (4 EA), line 2 = B200 (3 EA)
        var delivery = CreateSut(withLedger: true);
        var savedDo = await delivery.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday, CustCode = "CUST01", Currency = "MYR",
            PayCode = "NET30", SalesRep = "SM1",
            Lines =
            [
                new SaDoLineRequest { ICode = "A100", Qty = 4m, UnitPrice = 20m, FrWarehouse = "MAIN" },
                new SaDoLineRequest { ICode = "B200", Qty = 3m, UnitPrice = 15m, FrWarehouse = "MAIN" }
            ]
        });
        Assert.True(savedDo.Succeeded, savedDo.ErrorMessage);
        Assert.True((await ShipAsync(delivery, savedDo.DoNo!)).Succeeded);
        Assert.True((await delivery.PostAsync([Keyed(savedDo.DoNo!, GetRowVersion(savedDo.DoNo!))])).Succeeded);

        // Mixed invoice: line 1 = LinkDo (DO line 1: 4 EA A100), line 2 = direct sale (2 EA A100)
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var postingRepo = new IvStockPostingRepository();
        var salesOrders = new SaSoRepository();
        var invService = new SaInvoiceService(_factory, tenant, Access().Object,
            new RunningNumberService(), new FakeDoDocumentNumberingService(),
            new FixedCurrentDateService(FixedToday), new SaInvoiceRepository(),
            new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), new IvStockTransactionRepository(),
            postingRepo, InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
            new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
            salesOrders, new SaDocApplicationService(salesOrders, new SaDoRepository()),
            new SaCustLookupService(_factory, tenant), NullLogger<SaInvoiceService>.Instance);
        var savedInv = await invService.SaveNewAsync(new SaInvoiceSaveRequest
        {
            InvDate = FixedToday, CustCode = "CUST01", Currency = "MYR",
            PayCode = "NET30", SalesmanCode = "SM1",
            Lines =
            [
                new SaInvoiceLineRequest
                {
                    ICode = "A100", Qty = 4m, UnitPrice = 20m, FrWarehouse = "MAIN",
                    LinkDo = true, DoNo = savedDo.DoNo, DoLine = 1
                },
                new SaInvoiceLineRequest
                {
                    ICode = "A100", Qty = 2m, UnitPrice = 20m, FrWarehouse = "MAIN",
                    LinkDo = false
                }
            ]
        });
        Assert.True(savedInv.Succeeded, savedInv.ErrorMessage);
        var invRowVersion = (await invService.GetAsync(savedInv.InvNo!)).Document!.RowVersion;
        Assert.True((await invService.AddShipmentAsync(savedInv.InvNo!, false, invRowVersion)).Succeeded);
        var postedInv = await invService.PostAsync([savedInv.InvNo!]);
        Assert.True(postedInv.Succeeded, postedInv.ErrorMessage);

        // Backdated MR on A100: 5 EA @ 11m -> WAC becomes (45 + 55)/20 = 5m/EA
        // Reprices BOTH DO line 1 (4 EA -> 20m) AND mixed invoice direct line 2 (2 EA -> 10m), leaving B200 untouched!
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday, enableBackdatedReplay: true);
        var backdated = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1), RefNo = "AUTO",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = 5m, UnitPrice = 11m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(backdated.Succeeded, backdated.ErrorMessage);
        var postedMr = await mr.PostAsync([backdated.BatchNo]);
        Assert.True(postedMr.Succeeded, postedMr.ErrorMessage);

        var inquiry = new SalesGrossProfitInquiryService(_factory, tenant);
        var rows = (await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = savedInv.InvNo })).Rows;
        Assert.Equal(2, rows.Count);
        var linkedRow = rows.Single(r => r.InvoiceLine == 1);
        var directRow = rows.Single(r => r.InvoiceLine == 2);
        Assert.Equal("SA_DO", linkedRow.CogsOwnerType);
        Assert.Equal("SA_INVOICE", directRow.CogsOwnerType);
        Assert.Equal(20m, linkedRow.Cogs);
        Assert.Equal(10m, directRow.Cogs);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(14m, (await db.IvBalLocs.SingleAsync(b => b.Id == balA)).StdQty);
            Assert.Equal(70m, (await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100")).InventoryValue);
            Assert.Equal(35m, (await db.StockCostStates.SingleAsync(s => s.ItemCode == "B200")).InventoryValue);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(
                db, "DEMO", "HQ", new DateTime(FixedToday.Year, FixedToday.Month, 1),
                FixedToday, "TEST", CancellationToken.None));
        }

        // Rollback MR restores both lines to 3m/EA (12m + 6m)
        var rolled = await mr.RollbackAsync([backdated.BatchNo]);
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        var restored = (await inquiry.SearchAsync(new SalesGrossProfitInquiryQuery { InvoiceNo = savedInv.InvNo })).Rows;
        Assert.Equal(12m, restored.Single(r => r.InvoiceLine == 1).Cogs);
        Assert.Equal(6m, restored.Single(r => r.InvoiceLine == 2).Cogs);
    }

    // ───────────────────────────────────────────────────────
    // 8. ForceClose: POSTED→CLOSED; SP retained + stamped; balances UNCHANGED
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task ForceClose_refuses_closed_period_and_preserves_posted_shipment_until_reopened()
    {
        var balId = await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 20m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.DoNo!)).Succeeded);
        Assert.True((await sut.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))])).Succeeded);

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

        var blocked = await sut.ForceCloseAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.False(blocked.Succeeded, "A delivery order in a closed period must not be force-closed.");
        Assert.Contains("closed", blocked.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(SaDoStatuses.Posted, (await db.SaDos.SingleAsync()).Status);
            var batch = await db.IvTrxBatches.SingleAsync(x =>
                x.TrxType == IvTrxTypes.SalesOut && x.RefNo == SaDoSpRefs.ToRefNo(save.DoNo!));
            Assert.Equal(IvBatchStatuses.Posted, batch.BatchStatus);
            Assert.Null(batch.ForceCloseDate);
            Assert.Equal(80m, (await db.IvBalLocs.SingleAsync(x => x.Id == balId)).StdQty);
            (await db.IvPeriodCloseHdrs.SingleAsync()).Status = IvPeriodCloseStatuses.Reopened;
            await db.SaveChangesAsync();
        }

        var closed = await sut.ForceCloseAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        var repeat = await sut.ForceCloseAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.False(repeat.Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(SaDoStatuses.Closed, (await db.SaDos.SingleAsync()).Status);
            Assert.NotNull((await db.IvTrxBatches.SingleAsync(x =>
                x.TrxType == IvTrxTypes.SalesOut && x.RefNo == SaDoSpRefs.ToRefNo(save.DoNo!))).ForceCloseDate);
            Assert.Equal(80m, (await db.IvBalLocs.SingleAsync(x => x.Id == balId)).StdQty);
        }
    }

    [Fact]
    public async Task ForceClose_POSTED_to_CLOSED_SP_retained_and_stamped()
    {
        var balId = await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 20m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.DoNo!)).Succeeded);

        var post = await sut.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        // Balance was reduced after post
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(80m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
        }

        var fc = await sut.ForceCloseAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.True(fc.Succeeded, fc.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(SaDoStatuses.Closed, (await db.SaDos.SingleAsync()).Status);

            // R4: the SP batch is RETAINED and stamped — status stays POSTED, ForceCloseDate is the tombstone.
            var doRef = SaDoSpRefs.ToRefNo(save.DoNo!);
            var batch = await db.IvTrxBatches.SingleAsync(x =>
                x.TrxType == IvTrxTypes.SalesOut && x.RefNo == doRef);
            Assert.Equal(IvBatchStatuses.Posted, batch.BatchStatus);
            Assert.NotNull(batch.ForceCloseDate);
            Assert.Equal(SaDoService.ForceCloseReason, batch.ForceCloseReason);
            Assert.False(string.IsNullOrWhiteSpace(batch.ForceCloseBy));
            Assert.NotEmpty(await db.IvTrxBatchDetails.Where(x => x.BatchId == batch.Id).ToListAsync());

            // Balance is NOT restored — physical shipment already occurred
            Assert.Equal(80m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
        }
    }

    [Fact]
    public async Task ForceClose_guards_reject_batch_mutation()
    {
        await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 20m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.DoNo!)).Succeeded);
        Assert.True((await sut.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))])).Succeeded);
        Assert.True((await sut.ForceCloseAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))])).Succeeded);

        // Repeat force-close fails deterministically (DO is CLOSED, not POSTED).
        var repeat = await sut.ForceCloseAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.False(repeat.Succeeded);

        // Rollback must not reverse the retained batch.
        var rollback = await sut.RollbackAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.False(rollback.Succeeded);

        var doRef = SaDoSpRefs.ToRefNo(save.DoNo!);

        // Shipment layer refuses to rebuild the retained batch.
        var shipments = new IvSpShipmentService(
            new IvStockPostingRepository(), new IvStockTransactionRepository(), new RunningNumberService());
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var rebuild = await shipments.CreateOrReplaceShipmentAsync(
                db,
                new IvSpCreateOrReplaceCommand
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    LocationCode = "SITE",
                    UserId = "admin",
                    DocumentNo = doRef,
                    DocumentDate = FixedToday,
                    RequiredLines =
                    [
                        new IvSpRequiredLine
                        {
                            Line = 1, ICode = "A100", StdQty = 1m, StdUom = "EA",
                            FrWarehouse = "MAIN", StockControl = true
                        }
                    ]
                });
            Assert.False(rebuild.Succeeded);
            Assert.Contains("force-close", rebuild.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        // Inventory rollback refuses the retained batch.
        var posting = CreatePosting();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var batch = await db.IvTrxBatches.SingleAsync(x =>
                x.TrxType == IvTrxTypes.SalesOut && x.RefNo == doRef);
            var rb = await posting.RollBackStockOutInTransactionAsync(
                db, "DEMO", "HQ", "admin", batch.BatchNo, IvTrxTypes.SalesOut);
            Assert.False(rb.Succeeded);
        }
    }

    // ───────────────────────────────────────────────────────
    // R7: DO header totals follow the invoice convention
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task Do_header_totals_follow_invoice_convention()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesRep = "SM1",
            Lines =
            [
                new SaDoLineRequest
                {
                    ICode = "A100", Qty = 2m, UnitPrice = 100m,
                    FrWarehouse = "MAIN", TaxGrCode = "SR"
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);

        var doc = save.Document!;
        Assert.Equal(200m, doc.GrossAmnt);   // ex-tax, matching INVOICE/CN/SO
        Assert.Equal(12m, doc.Taxes);        // 6%
        Assert.Equal(212m, doc.TotAmnt);     // Gross + Tax, not the bare net
        Assert.Equal(doc.GrossAmnt + doc.Taxes, doc.TotAmnt);
    }

    // ───────────────────────────────────────────────────────
    // 9. Authorization: POST denied, CLOSE denied
    // ───────────────────────────────────────────────────────    [Fact]
    public async Task Post_denied_authz_fails()
    {
        var sut = CreateSut(access: DenyPermission(PermissionCodes.Post));
        var save = await CreateSut().SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded);

        var post = await sut.PostAsync([Keyed(save.DoNo!, save.Document!.RowVersion)]);
        Assert.False(post.Succeeded);
        Assert.Contains("authorized", post.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Close_denied_authz_fails()
    {
        var sut = CreateSut(access: DenyPermission(PermissionCodes.Close));
        var fc = await sut.ForceCloseAsync([Keyed("DO2609-0001", [1, 2, 3, 4, 5, 6, 7, 8])]);
        Assert.False(fc.Succeeded);
        Assert.Contains("authorized", fc.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // ───────────────────────────────────────────────────────
    // 10. CLOSED cannot edit/delete/post/rollback
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task CLOSED_DO_cannot_be_edited()
    {
        var sut = CreateSut();
        var doNo = await CreatePostedClosedDo(sut);
        var rv = GetRowVersion(doNo);

        var update = await sut.UpdateAsync(doNo, Request(qty: 2m, price: 10m, iCode: "SVC1", rowVersion: rv));
        Assert.False(update.Succeeded);
        Assert.Equal(SaDoErrorKind.BusinessRule, update.ErrorKind);
    }

    [Fact]
    public async Task CLOSED_DO_cannot_be_deleted()
    {
        var sut = CreateSut();
        var doNo = await CreatePostedClosedDo(sut);
        var rv = GetRowVersion(doNo);

        var del = await sut.DeleteAsync([Keyed(doNo, rv)]);
        Assert.False(del.Succeeded);
        Assert.Contains("not NEW", del.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CLOSED_DO_cannot_be_posted()
    {
        var sut = CreateSut();
        var doNo = await CreatePostedClosedDo(sut);
        var rv = GetRowVersion(doNo);

        var post = await sut.PostAsync([Keyed(doNo, rv)]);
        Assert.False(post.Succeeded);
        // CLOSED is not NEW → Concurrency reason code
        Assert.Equal(SaDoPostReasonCodes.Concurrency, post.Posting[0].ReasonCode);
    }

    [Fact]
    public async Task CLOSED_DO_cannot_be_rolled_back()
    {
        var sut = CreateSut();
        var doNo = await CreatePostedClosedDo(sut);
        var rv = GetRowVersion(doNo);

        var rb = await sut.RollbackAsync([Keyed(doNo, rv)]);
        Assert.False(rb.Succeeded);
        Assert.Contains("POSTED", rb.Posting[0].ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // ───────────────────────────────────────────────────────
    // 11. MaxPostSelection = 3: 4th rejected
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task MaxPostSelection_4th_item_rejected()
    {
        var sut = CreateSut();
        var a = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        var b = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        var c = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        var d = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));

        var four = await sut.PostAsync([
            Keyed(a.DoNo!, a.Document!.RowVersion),
            Keyed(b.DoNo!, b.Document!.RowVersion),
            Keyed(c.DoNo!, c.Document!.RowVersion),
            Keyed(d.DoNo!, d.Document!.RowVersion)]);
        Assert.False(four.Succeeded);
        Assert.Contains($"at most {SaDoLimits.MaxPostSelection}", four.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MaxPostSelection_3_posts_and_stops_on_first_failure()
    {
        await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var a = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        var b = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        var c = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        // Only ship the first
        Assert.True((await ShipAsync(sut, a.DoNo!)).Succeeded);

        var three = await sut.PostAsync([
            Keyed(a.DoNo!, GetRowVersion(a.DoNo!)),
            Keyed(b.DoNo!, GetRowVersion(b.DoNo!)),
            Keyed(c.DoNo!, GetRowVersion(c.DoNo!))]);
        Assert.False(three.Succeeded);
        Assert.Equal(3, three.Posting.Count);
        Assert.Equal("Posted", three.Posting[0].Outcome);
        Assert.StartsWith("Failed:", three.Posting[1].Outcome, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Not attempted", three.Posting[2].Outcome);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(SaDoStatuses.Posted, (await db.SaDos.SingleAsync(x => x.DoNo == a.DoNo)).Status);
        Assert.Equal(SaDoStatuses.New, (await db.SaDos.SingleAsync(x => x.DoNo == b.DoNo)).Status);
        Assert.Equal(SaDoStatuses.New, (await db.SaDos.SingleAsync(x => x.DoNo == c.DoNo)).Status);
    }

    // ───────────────────────────────────────────────────────
    // 12. SoNo persists "" not null
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task SoNo_persists_empty_string_not_null()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var detail = await db.SaDoDetails.SingleAsync();
        // Standalone DO — SoNo must be "" (empty string), not null
        Assert.Equal(string.Empty, detail.SoNo);
    }

    // ───────────────────────────────────────────────────────
    // 13. Create stamps CompanyCode/BranchCode
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task Create_stamps_CompanyCode_and_BranchCode()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 2m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var do_ = await db.SaDos.Include(x => x.Details).SingleAsync();
        Assert.Equal("DEMO", do_.CompanyCode);
        Assert.Equal("HQ", do_.BranchCode);
        Assert.All(do_.Details, d =>
        {
            Assert.Equal("DEMO", d.CompanyCode);
            Assert.Equal("HQ", d.BranchCode);
        });
    }

    // ───────────────────────────────────────────────────────
    // 14. Stale RowVersion on Update/ForceClose fails concurrency
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task Stale_RowVersion_on_Update_fails_concurrency()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var staleRv = new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 };
        var req = Request(qty: 2m, price: 10m, iCode: "SVC1", rowVersion: staleRv);
        var update = await sut.UpdateAsync(save.DoNo!, req);
        Assert.False(update.Succeeded);
        Assert.Equal(SaDoErrorKind.Concurrency, update.ErrorKind);
    }

    [Fact]
    public async Task Stale_RowVersion_on_ForceClose_fails_concurrency()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(save.DoNo!, save.Document!.RowVersion)])).Succeeded);

        var staleRv = new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 };
        var fc = await sut.ForceCloseAsync([Keyed(save.DoNo!, staleRv)]);
        Assert.False(fc.Succeeded);
        Assert.Equal(SaDoPostReasonCodes.Concurrency, fc.Posting[0].ReasonCode);
    }

    // ───────────────────────────────────────────────────────
    // 15. Idempotency guards
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task Post_already_POSTED_fails_concurrency()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var first = await sut.PostAsync([Keyed(save.DoNo!, save.Document!.RowVersion)]);
        Assert.True(first.Succeeded, first.ErrorMessage);

        // Second attempt with any RowVersion — DO is POSTED, not NEW
        var second = await sut.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.False(second.Succeeded);
        Assert.Equal(SaDoPostReasonCodes.Concurrency, second.Posting[0].ReasonCode);
    }

    [Fact]
    public async Task ForceClose_already_CLOSED_fails()
    {
        var sut = CreateSut();
        var doNo = await CreatePostedClosedDo(sut);
        var rv = GetRowVersion(doNo);

        var second = await sut.ForceCloseAsync([Keyed(doNo, rv)]);
        Assert.False(second.Succeeded);
        Assert.Contains("POSTED", second.Posting[0].ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Rollback_on_NEW_fails()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var rb = await sut.RollbackAsync([Keyed(save.DoNo!, save.Document!.RowVersion)]);
        Assert.False(rb.Succeeded);
        Assert.Contains("POSTED", rb.Posting[0].ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // ───────────────────────────────────────────────────────
    // 16. List paging: Take clamped; SearchPaged header-only
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task Search_paged_Take_clamped_to_MaxPageSize()
    {
        var sut = CreateSut();
        for (var i = 0; i < 3; i++)
        {
            Assert.True((await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"))).Succeeded);
        }

        // Take = 999 should be clamped to SaDoRepository.MaxPageSize
        var result = await sut.SearchAsync(new SaDoListQuery { Take = 999 });
        Assert.True(result.Succeeded, result.ErrorMessage);
        // All 3 rows fit within the cap anyway, total count = 3
        Assert.Equal(3, result.ListPage!.TotalCount);
        Assert.Equal(3, result.ListPage.Rows.Count);

        // Take = 1 should return only 1 row
        var one = await sut.SearchAsync(new SaDoListQuery { Take = 1 });
        Assert.True(one.Succeeded);
        Assert.Equal(3, one.ListPage!.TotalCount);
        Assert.Single(one.ListPage.Rows);
    }

    [Fact]
    public async Task Search_paged_rows_do_not_contain_line_details()
    {
        var sut = CreateSut();
        Assert.True((await sut.SaveNewAsync(Request(qty: 2m, price: 10m))).Succeeded);

        var result = await sut.SearchAsync(new SaDoListQuery());
        Assert.True(result.Succeeded);
        var row = Assert.Single(result.ListPage!.Rows);
        // LineCount comes from a separate GROUP BY — verify it's populated
        Assert.Equal(1, row.LineCount);
    }

    // ───────────────────────────────────────────────────────
    // Additional: full end-to-end create → ship → post → rollback
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task End_to_end_create_ship_post_rollback()
    {
        var balId = await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 30m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var ship = await ShipAsync(sut, save.DoNo!);
        Assert.True(ship.Succeeded, ship.ErrorMessage);
        Assert.True(ship.Document!.Shipment.Count > 0);

        var post = await sut.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(70m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
            Assert.Equal(SaDoStatuses.Posted, (await db.SaDos.SingleAsync()).Status);
            Assert.Equal(1, await db.IvTrxHistories.CountAsync());
        }

        var rollback = await sut.RollbackAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(100m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
            Assert.Equal(SaDoStatuses.New, (await db.SaDos.SingleAsync()).Status);
            Assert.Equal(0, await db.IvTrxHistories.CountAsync());
        }
    }

    [Fact]
    public async Task AddShipment_fifo_order_repeatable()
    {
        var older = await SeedBalLocAsync(40m, transDate: new DateTime(2026, 8, 1), lot: "L1");
        var newer = await SeedBalLocAsync(40m, transDate: new DateTime(2026, 8, 15), lot: "L2");
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 50m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var ship = await ShipAsync(sut, save.DoNo!);
        Assert.True(ship.Succeeded, ship.ErrorMessage);
        Assert.Equal(2, ship.Document!.Shipment.Count);
        Assert.Equal(older, ship.Document.Shipment[0].FromBalLocId);
        Assert.Equal(40m, ship.Document.Shipment[0].FrStdQty);
        Assert.Equal(newer, ship.Document.Shipment[1].FromBalLocId);
        Assert.Equal(10m, ship.Document.Shipment[1].FrStdQty);

        // Repeatable — same result
        var ship2 = await ShipAsync(sut, save.DoNo!, overwriteExisting: true);
        Assert.True(ship2.Succeeded, ship2.ErrorMessage);
        Assert.Equal(
            ship.Document.Shipment.Select(x => x.FromBalLocId).ToArray(),
            ship2.Document!.Shipment.Select(x => x.FromBalLocId).ToArray());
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
    public async Task Customer_change_wipes_shipment()
    {
        await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.DoNo!)).Succeeded);

        var update = await UpdateDocAsync(sut, save.DoNo!, Request(qty: 5m, price: 10m, cust: "CUST02"));
        Assert.True(update.Succeeded, update.ErrorMessage);
        Assert.Equal("BETA", update.Document!.CustName);
        Assert.Empty(update.Document.Shipment);
    }

    [Fact]
    public async Task Post_requires_shipment_for_stock_items()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m)); // A100 = stock item
        Assert.True(save.Succeeded, save.ErrorMessage);
        // No shipment

        var post = await sut.PostAsync([Keyed(save.DoNo!, save.Document!.RowVersion)]);
        Assert.False(post.Succeeded);
        Assert.Equal(SaDoPostReasonCodes.SpMissing, post.Posting[0].ReasonCode);
    }

    [Fact]
    public async Task Save_stock_NeedsShipment_true_until_shipment_added()
    {
        await SeedBalLocAsync(100m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m)); // A100 stock
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True(save.Document!.NeedsShipment);

        var ship = await ShipAsync(sut, save.DoNo!);
        Assert.True(ship.Succeeded, ship.ErrorMessage);
        Assert.False(ship.Document!.NeedsShipment);

        var get = await sut.GetAsync(save.DoNo!);
        Assert.True(get.Succeeded, get.ErrorMessage);
        Assert.False(get.Document!.NeedsShipment);
    }

    [Fact]
    public async Task Save_service_line_NeedsShipment_false()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.False(save.Document!.NeedsShipment);
    }

    [Fact]
    public async Task Save_blank_billing_still_succeeds()
    {
        var sut = CreateSut();
        var req = Request(qty: 1m, price: 10m, iCode: "SVC1");
        req.InvName = null;
        req.InvAddress1 = null;
        req.InvCountry = null;
        var save = await sut.SaveNewAsync(req);
        Assert.True(save.Succeeded, save.ErrorMessage);
    }

    [Fact]
    public async Task Save_stock_warehouse_missing_fails()
    {
        var sut = CreateSut();
        var req = new SaDoSaveRequest
        {
            DoDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            Lines =
            [
                new SaDoLineRequest
                {
                    ICode = "A100",
                    Qty = 1m,
                    UnitPrice = 10m,
                    FrWarehouse = ""
                }
            ]
        };
        // Empty warehouse must not fall back to master/default list.
        var save = await sut.SaveNewAsync(req);
        Assert.False(save.Succeeded);
        Assert.Contains(save.ValidationErrors.Keys, k => k.Contains("FrWarehouse", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Delete_new_DO_removes_record()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var del = await sut.DeleteAsync([Keyed(save.DoNo!, save.Document!.RowVersion)]);
        Assert.True(del.Succeeded, del.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await db.SaDos.CountAsync());
    }

    [Fact]
    public async Task Delete_posted_DO_fails()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(save.DoNo!, save.Document!.RowVersion)])).Succeeded);
        var rv = GetRowVersion(save.DoNo!);

        var del = await sut.DeleteAsync([Keyed(save.DoNo!, rv)]);
        Assert.False(del.Succeeded);
        Assert.Contains("not NEW", del.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // ───────────────────────────────────────────────────────
    // Stale RowVersion on remaining mutations
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task Stale_RowVersion_on_Post_fails_concurrency()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var stale = (byte[])save.Document!.RowVersion.Clone();

        // Bump RowVersion via a no-op update with current token
        var bump = await UpdateDocAsync(sut, save.DoNo!, Request(qty: 1m, price: 11m, iCode: "SVC1"));
        Assert.True(bump.Succeeded, bump.ErrorMessage);

        var post = await sut.PostAsync([Keyed(save.DoNo!, stale)]);
        Assert.False(post.Succeeded);
        Assert.Equal(SaDoPostReasonCodes.Concurrency, post.Posting[0].ReasonCode);
    }

    [Fact]
    public async Task Stale_RowVersion_on_AddShipment_fails_concurrency()
    {
        await SeedBalLocAsync(50m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var stale = (byte[])save.Document!.RowVersion.Clone();

        var bump = await UpdateDocAsync(sut, save.DoNo!, Request(qty: 5m, price: 11m));
        Assert.True(bump.Succeeded, bump.ErrorMessage);

        var ship = await sut.AddShipmentAsync(save.DoNo!, overwriteExisting: false, stale);
        Assert.False(ship.Succeeded);
        Assert.Equal(SaDoErrorKind.Concurrency, ship.ErrorKind);
    }

    [Fact]
    public async Task Stale_RowVersion_on_Delete_fails_concurrency()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var stale = (byte[])save.Document!.RowVersion.Clone();

        var bump = await UpdateDocAsync(sut, save.DoNo!, Request(qty: 1m, price: 12m, iCode: "SVC1"));
        Assert.True(bump.Succeeded, bump.ErrorMessage);

        var del = await sut.DeleteAsync([Keyed(save.DoNo!, stale)]);
        Assert.False(del.Succeeded);
        Assert.Equal(SaDoErrorKind.Concurrency, del.ErrorKind);
    }

    // ───────────────────────────────────────────────────────
    // Race simulations (sequential winner/loser on SQLite)
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task Race_Post_then_ForceClose_with_stale_token_fails()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var prePostRv = GetRowVersion(save.DoNo!);

        var post = await sut.PostAsync([Keyed(save.DoNo!, prePostRv)]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        // Loser: ForceClose with pre-post token
        var fc = await sut.ForceCloseAsync([Keyed(save.DoNo!, prePostRv)]);
        Assert.False(fc.Succeeded);
        Assert.Equal(SaDoPostReasonCodes.Concurrency, fc.Posting[0].ReasonCode);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(SaDoStatuses.Posted, (await db.SaDos.SingleAsync(x => x.DoNo == save.DoNo)).Status);
    }

    [Fact]
    public async Task Race_ForceClose_then_Rollback_fails_status()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))])).Succeeded);

        var rv = GetRowVersion(save.DoNo!);
        Assert.True((await sut.ForceCloseAsync([Keyed(save.DoNo!, rv)])).Succeeded);

        var rb = await sut.RollbackAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.False(rb.Succeeded);
        Assert.Contains("POSTED", rb.Posting[0].ErrorMessage, StringComparison.OrdinalIgnoreCase);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(SaDoStatuses.Closed, (await db.SaDos.SingleAsync(x => x.DoNo == save.DoNo)).Status);
        Assert.Equal(0, await db.IvTrxBatches.CountAsync(x => x.TrxType == IvTrxTypes.SalesOut));
    }

    [Fact]
    public async Task Race_Update_then_Post_with_stale_token_fails()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var stale = GetRowVersion(save.DoNo!);

        Assert.True((await UpdateDocAsync(sut, save.DoNo!, Request(qty: 2m, price: 10m, iCode: "SVC1"))).Succeeded);

        var post = await sut.PostAsync([Keyed(save.DoNo!, stale)]);
        Assert.False(post.Succeeded);
        Assert.Equal(SaDoPostReasonCodes.Concurrency, post.Posting[0].ReasonCode);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(SaDoStatuses.New, (await db.SaDos.SingleAsync(x => x.DoNo == save.DoNo)).Status);
    }

    [Fact]
    public async Task Race_Shipment_then_Post_with_stale_token_fails()
    {
        await SeedBalLocAsync(50m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var stale = GetRowVersion(save.DoNo!);

        Assert.True((await ShipAsync(sut, save.DoNo!)).Succeeded);

        var post = await sut.PostAsync([Keyed(save.DoNo!, stale)]);
        Assert.False(post.Succeeded);
        Assert.Equal(SaDoPostReasonCodes.Concurrency, post.Posting[0].ReasonCode);
    }

    [Fact]
    public async Task Race_Delete_then_Post_not_found()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var rv = GetRowVersion(save.DoNo!);

        Assert.True((await sut.DeleteAsync([Keyed(save.DoNo!, rv)])).Succeeded);

        var post = await sut.PostAsync([Keyed(save.DoNo!, rv)]);
        Assert.False(post.Succeeded);
        Assert.Contains("not found", post.Posting[0].ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // ───────────────────────────────────────────────────────
    // SP scope: Company+Branch+DO/ prefix only
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task ForceClose_does_not_delete_wrong_company_SP()
    {
        await SeedBalLocAsync(50m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.DoNo!)).Succeeded);
        Assert.True((await sut.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))])).Succeeded);

        var doRef = SaDoSpRefs.ToRefNo(save.DoNo!);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvTrxBatches.Add(new IvTrxBatch
            {
                CompanyCode = "OTHER",
                BranchCode = "HQ",
                BatchNo = 9001,
                TrxDtTime = FixedToday,
                TrxType = IvTrxTypes.SalesOut,
                BatchStatus = IvBatchStatuses.Posted,
                RefNo = doRef,
                LocationCode = "SITE",
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "admin"
            });
            await db.SaveChangesAsync();
        }

        Assert.True((await sut.ForceCloseAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))])).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            // The other-company row must be untouched (never stamped).
            var other = await db.IvTrxBatches.SingleAsync(x =>
                x.CompanyCode == "OTHER" && x.RefNo == doRef && x.TrxType == IvTrxTypes.SalesOut);
            Assert.Null(other.ForceCloseDate);

            // R4: the DEMO/HQ batch is retained (not deleted) and stamped.
            var mine = await db.IvTrxBatches.SingleAsync(x =>
                x.CompanyCode == "DEMO" && x.RefNo == doRef && x.TrxType == IvTrxTypes.SalesOut);
            Assert.NotNull(mine.ForceCloseDate);
        }
    }

    [Fact]
    public async Task ForceClose_does_not_delete_wrong_branch_SP()
    {
        await SeedBalLocAsync(50m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.DoNo!)).Succeeded);
        Assert.True((await sut.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))])).Succeeded);

        var doRef = SaDoSpRefs.ToRefNo(save.DoNo!);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvTrxBatches.Add(new IvTrxBatch
            {
                CompanyCode = "DEMO",
                BranchCode = "BR2",
                BatchNo = 9002,
                TrxDtTime = FixedToday,
                TrxType = IvTrxTypes.SalesOut,
                BatchStatus = IvBatchStatuses.Posted,
                RefNo = doRef,
                LocationCode = "SITE",
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "admin"
            });
            await db.SaveChangesAsync();
        }

        Assert.True((await sut.ForceCloseAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))])).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.True(await db.IvTrxBatches.AnyAsync(x =>
                x.BranchCode == "BR2" && x.RefNo == doRef && x.TrxType == IvTrxTypes.SalesOut));
        }
    }

    [Fact]
    public async Task ForceClose_does_not_match_bare_DoNo_or_invoice_RefNo()
    {
        await SeedBalLocAsync(50m);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await ShipAsync(sut, save.DoNo!)).Succeeded);
        Assert.True((await sut.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))])).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            // Accidental bare-DoNo SP + invoice-style bare InvNo-looking SP must survive ForceClose
            db.IvTrxBatches.AddRange(
                new IvTrxBatch
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    BatchNo = 9101,
                    TrxDtTime = FixedToday,
                    TrxType = IvTrxTypes.SalesOut,
                    BatchStatus = IvBatchStatuses.Posted,
                    RefNo = save.DoNo!, // bare — not DO/{doNo}
                    LocationCode = "SITE",
                    CreatedDate = DateTime.UtcNow,
                    CreatedBy = "admin"
                },
                new IvTrxBatch
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    BatchNo = 9102,
                    TrxDtTime = FixedToday,
                    TrxType = IvTrxTypes.SalesOut,
                    BatchStatus = IvBatchStatuses.Posted,
                    RefNo = "INV2609-0001",
                    LocationCode = "SITE",
                    CreatedDate = DateTime.UtcNow,
                    CreatedBy = "admin"
                });
            await db.SaveChangesAsync();
        }

        Assert.True((await sut.ForceCloseAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))])).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.True(await db.IvTrxBatches.AnyAsync(x => x.BatchNo == 9101 && x.RefNo == save.DoNo));
            Assert.True(await db.IvTrxBatches.AnyAsync(x => x.BatchNo == 9102 && x.RefNo == "INV2609-0001"));
            // R4: the matching DO/{doNo} batch is retained and stamped; the bare/INV rows are untouched.
            var matching = await db.IvTrxBatches.SingleAsync(x =>
                x.RefNo == SaDoSpRefs.ToRefNo(save.DoNo!) && x.CompanyCode == "DEMO" && x.BranchCode == "HQ");
            Assert.NotNull(matching.ForceCloseDate);
            Assert.Null((await db.IvTrxBatches.SingleAsync(x => x.BatchNo == 9101)).ForceCloseDate);
            Assert.Null((await db.IvTrxBatches.SingleAsync(x => x.BatchNo == 9102)).ForceCloseDate);
        }
    }

    // ───────────────────────────────────────────────────────
    // Large list paging (TotalCount > page)
    // ───────────────────────────────────────────────────────

    [Fact]
    public async Task LargeDoList_IsPaged()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            for (var i = 1; i <= 105; i++)
            {
                db.SaDos.Add(new SaDo
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    DoNo = $"DOSEED-{i:D4}",
                    DoDate = FixedToday.AddDays(-(i % 30)),
                    Status = SaDoStatuses.New,
                    CustCode = "CUST01",
                    CustName = "Customer 01",
                    Currency = "MYR",
                    CurrRate = 1m,
                    TotAmnt = i,
                    LocationCode = "SITE",
                    CreatedDate = DateTime.UtcNow,
                    CreatedBy = "admin",
                    RowVersion = Guid.NewGuid().ToByteArray()
                });
            }

            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var page = await sut.SearchAsync(new SaDoListQuery { Take = 999 });
        Assert.True(page.Succeeded, page.ErrorMessage);
        Assert.Equal(105, page.ListPage!.TotalCount);
        Assert.Equal(SaDoRepository.MaxPageSize, page.ListPage.Rows.Count);
        Assert.True(page.ListPage.TotalCount > page.ListPage.Rows.Count);
    }

    [Fact]
    public async Task Future_stock_DO_can_be_saved_edited_and_shipped_but_post_is_side_effect_free()
    {
        var futureStockDate = FixedToday.AddDays(1);
        var futureDoDate = FixedToday.AddDays(2);
        var balId = await SeedBalLocAsync(10m, transDate: futureStockDate);
        var sut = CreateSut();

        var save = await sut.SaveNewAsync(Request(qty: 5m, price: 10m, date: futureDoDate));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var edit = await UpdateDocAsync(
            sut,
            save.DoNo!,
            Request(qty: 5m, price: 11m, date: futureDoDate));
        Assert.True(edit.Succeeded, edit.ErrorMessage);

        var shipment = await ShipAsync(sut, save.DoNo!);
        Assert.True(shipment.Succeeded, shipment.ErrorMessage);

        var post = await sut.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.False(post.Succeeded);
        Assert.Contains("Transaction date", post.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("business date", post.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(SaDoStatuses.New, (await db.SaDos.SingleAsync(x => x.DoNo == save.DoNo)).Status);
        Assert.Equal(10m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
        var batch = await db.IvTrxBatches.SingleAsync(x => x.RefNo == SaDoSpRefs.ToRefNo(save.DoNo!));
        Assert.Equal(IvBatchStatuses.New, batch.BatchStatus);
        Assert.Equal(0, await db.IvTrxHistories.CountAsync());
    }

    [Fact]
    public async Task Future_non_stock_DO_is_rejected_and_becomes_postable_when_business_date_catches_up()
    {
        var futureDate = FixedToday.AddDays(1);
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1", date: futureDate));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var blocked = await sut.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.False(blocked.Succeeded);
        Assert.Contains("Transaction date", blocked.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SaDoStatuses.New, (await sut.GetAsync(save.DoNo!)).Document!.Status);

        var caughtUp = CreateSut(currentDate: new FixedCurrentDateService(futureDate));
        var posted = await caughtUp.PostAsync([Keyed(save.DoNo!, GetRowVersion(save.DoNo!))]);
        Assert.True(posted.Succeeded, posted.Posting.Single().ErrorMessage);
        Assert.Equal(SaDoStatuses.Posted, (await caughtUp.GetAsync(save.DoNo!)).Document!.Status);
    }

    [Fact]
    public async Task Future_DO_with_stale_rowversion_returns_concurrency_error_first()
    {
        var sut = CreateSut();
        var futureDate = FixedToday.AddDays(1);
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1", date: futureDate));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var edit = await UpdateDocAsync(
            sut,
            save.DoNo!,
            Request(qty: 2m, price: 10m, iCode: "SVC1", date: futureDate));
        Assert.True(edit.Succeeded, edit.ErrorMessage);

        var post = await sut.PostAsync([Keyed(save.DoNo!, save.Document!.RowVersion)]);
        Assert.False(post.Succeeded);
        Assert.Equal(SaDoPostReasonCodes.Concurrency, post.Posting.Single().ReasonCode);
        Assert.Contains("changed by another user", post.Posting.Single().ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Future_DO_bulk_post_preserves_stop_on_first_failure()
    {
        var sut = CreateSut();
        var validFirst = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        var future = await sut.SaveNewAsync(Request(
            qty: 1m, price: 10m, iCode: "SVC1", date: FixedToday.AddDays(1)));
        var validLast = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(validFirst.Succeeded, validFirst.ErrorMessage);
        Assert.True(future.Succeeded, future.ErrorMessage);
        Assert.True(validLast.Succeeded, validLast.ErrorMessage);

        var result = await sut.PostAsync([
            Keyed(validFirst.DoNo!, GetRowVersion(validFirst.DoNo!)),
            Keyed(future.DoNo!, GetRowVersion(future.DoNo!)),
            Keyed(validLast.DoNo!, GetRowVersion(validLast.DoNo!))]);

        Assert.False(result.Succeeded);
        Assert.Equal("Posted", result.Posting[0].Outcome);
        Assert.StartsWith("Failed:", result.Posting[1].Outcome, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Not attempted", result.Posting[2].Outcome);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(SaDoStatuses.Posted, (await db.SaDos.SingleAsync(x => x.DoNo == validFirst.DoNo)).Status);
        Assert.Equal(SaDoStatuses.New, (await db.SaDos.SingleAsync(x => x.DoNo == future.DoNo)).Status);
        Assert.Equal(SaDoStatuses.New, (await db.SaDos.SingleAsync(x => x.DoNo == validLast.DoNo)).Status);
    }

    // ───────────────────────────────────────────────────────
    // Helper: create a POSTED→CLOSED DO
    // ───────────────────────────────────────────────────────

    private async Task<string> CreatePostedClosedDo(SaDoService sut)
    {
        var save = await sut.SaveNewAsync(Request(qty: 1m, price: 10m, iCode: "SVC1"));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var posted = await sut.PostAsync([Keyed(save.DoNo!, save.Document!.RowVersion)]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var rv = GetRowVersion(save.DoNo!);
        var fc = await sut.ForceCloseAsync([Keyed(save.DoNo!, rv)]);
        Assert.True(fc.Succeeded, fc.ErrorMessage);
        return save.DoNo!;
    }

    private byte[] GetRowVersion(string doNo)
    {
        using var db = _factory.CreateDbContext();
        var do_ = db.SaDos.AsNoTracking().Single(x => x.DoNo == doNo);
        return do_.RowVersion ?? [];
    }

    // ───────────────────────────────────────────────────────
    // Seed helpers
    // ───────────────────────────────────────────────────────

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

    /// <summary>
    /// Phase 2: the delivery order must persist the pricing provenance it was given. SaDo has ONE
    /// write site — its update path does RemoveRange + Clear and re-adds through AddDetails — so a
    /// round trip here covers both create and edit.
    /// </summary>
    [Fact]
    public async Task PricingProvenance_RoundTripsThroughSaveAndReload()
    {
        var sut = CreateSut();

        var save = await sut.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesRep = "SM1",
            Lines = [Line("A100", 2m, 10m, pricingSource: "CUSTOMER_ITEM", pricingRef: "MOQ=100")]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);

        var get = await sut.GetAsync(save.DoNo!);
        Assert.True(get.Succeeded, get.ErrorMessage);

        var line = get.Document!.Lines[0];
        Assert.Equal("CUSTOMER_ITEM", line.PricingSource);
        Assert.Equal("MOQ=100", line.PricingRef);
        Assert.Equal(10m, line.UnitPrice);
    }

    /// <summary>A line written with no provenance keeps NULL, which means "not recorded".</summary>
    [Fact]
    public async Task PricingProvenance_IsNullWhenTheCallerSuppliesNone()
    {
        var sut = CreateSut();

        var save = await sut.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesRep = "SM1",
            Lines = [Line("A100", 2m, 10m)]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);

        var get = await sut.GetAsync(save.DoNo!);
        Assert.True(get.Succeeded, get.ErrorMessage);

        Assert.Null(get.Document!.Lines[0].PricingSource);
        Assert.Null(get.Document.Lines[0].PricingRef);
    }

    [Fact]
    public async Task Billable_lines_project_source_commercial_slots_per_do()
    {
        var sut = CreateSut();
        var first = await sut.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesRep = "SM1",
            Lines =
            [
                new SaDoLineRequest
                {
                    ICode = "SVC1",
                    Qty = 40m,
                    UnitPrice = 10m,
                    ItemDiscount = 10m,
                    ItemDiscount2 = 5m,
                    ItemDiscount3 = 1m,
                    ItemDiscount4 = 2m,
                    ItemDiscount5 = 3m,
                    ItemDiscount6 = 4m,
                    IsInclusive = true,
                    TaxGrCode = "SR",
                    OrderType = "STD",
                    OriginalUnitPrice = 12m,
                    OverrideReason = "promo"
                }
            ]
        });
        Assert.True(first.Succeeded, first.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(first.DoNo!, first.Document!.RowVersion)])).Succeeded);

        var second = await sut.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesRep = "SM1",
            Lines =
            [
                new SaDoLineRequest
                {
                    ICode = "SVC1",
                    Qty = 15m,
                    UnitPrice = 12m,
                    ItemDiscAmount = 1m,
                    ItemDiscAmount1 = 2m,
                    TaxGrCode = "ZR",
                    OrderType = "EXP"
                }
            ]
        });
        Assert.True(second.Succeeded, second.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(second.DoNo!, second.Document!.RowVersion)])).Succeeded);

        var billable = await sut.GetBillableLinesAsync("CUST01", "MYR");
        Assert.True(billable.Succeeded, billable.ErrorMessage);
        var a = Assert.Single(billable.BillableLines, x => x.DoNo == first.DoNo);
        var b = Assert.Single(billable.BillableLines, x => x.DoNo == second.DoNo);

        Assert.Equal(10m, a.UnitPrice);
        Assert.Equal(10m, a.ItemDiscount);
        Assert.Equal(5m, a.ItemDiscount2);
        Assert.Equal(1m, a.ItemDiscount3);
        Assert.Equal(2m, a.ItemDiscount4);
        Assert.Equal(3m, a.ItemDiscount5);
        Assert.Equal(4m, a.ItemDiscount6);
        Assert.Equal(0m, a.ItemDiscAmount);
        Assert.Equal(0m, a.ItemDiscAmount1);
        Assert.True(a.IsInclusive);
        Assert.Equal("SR", a.TaxGroup);
        Assert.Equal("STD", a.OrderType);
        Assert.Equal(12m, a.OriginalUnitPrice);
        Assert.Equal("promo", a.OverrideReason);

        Assert.Equal(12m, b.UnitPrice);
        Assert.Equal(0m, b.ItemDiscount);
        Assert.Equal(1m, b.ItemDiscAmount);
        Assert.Equal(2m, b.ItemDiscAmount1);
        Assert.Equal("ZR", b.TaxGroup);
        Assert.Equal("EXP", b.OrderType);
        Assert.NotEqual(a.UnitPrice, b.UnitPrice);
        Assert.NotEqual(a.ItemDiscount, b.ItemDiscount);
    }

    [Theory]
    [InlineData("A100", "SVC1")]
    [InlineData("SVC1", "A100")]
    [InlineData("PACK1", "A100")]
    public async Task F1_SoLinkedDo_RejectsMismatchedItem_BeforeAnyStockSideEffect(
        string soItem,
        string submittedItem)
    {
        const string soNo = "SO-F1-MISMATCH";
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

        var sut = CreateSut();
        var save = await sut.SaveNewAsync(new SaDoSaveRequest
        {
            DoDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesRep = "SM1",
            Lines =
            [
                new SaDoLineRequest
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
        Assert.Equal(SaDoErrorKind.Validation, save.ErrorKind);
        Assert.True(save.ValidationErrors.TryGetValue("Lines[0].ICode", out var message));
        Assert.Equal("This item differs from the selected SO/DO line. Remove and reselect the source line.", message);

        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await verify.SaDos.CountAsync());
        Assert.Equal(0, await verify.SaDocApplications.CountAsync());
        Assert.Equal(0, await verify.IvTrxBatches.CountAsync());
    }

    [Fact]
    public async Task F2_SoLinkedDo_EnforcesCommercialTerms_AndAllowsInheritedOverrideWithoutPermission()
    {
        const string soNo = "SO-F2-GOV";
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
                        OverrideReason = "SO-APPROVED",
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
            await db.SaveChangesAsync();
        }

        SaDoLineRequest ValidLine(decimal qty = 2m) => new()
        {
            SoNo = soNo,
            SoLine = 1,
            CustRel = 1,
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

        SaDoSaveRequest Wrap(SaDoLineRequest line) => new()
        {
            DoDate = FixedToday,
            CustCode = "CUST01",
            Currency = "MYR",
            PayCode = "NET30",
            SalesRep = "SM1",
            TaxGrCode = "SR",
            Lines = [line]
        };

        var sutNoOverride = CreateSut(access: DenyPermission(PermissionCodes.PriceOverride));

        // 1. Tampered UnitPrice with OriginalUnitPrice = null -> rejected by SaPriceOverridePolicy on UnitPrice
        var tamperedPrice = ValidLine();
        tamperedPrice.UnitPrice = 8m;
        tamperedPrice.OriginalUnitPrice = null;
        var resPrice = await sutNoOverride.SaveNewAsync(Wrap(tamperedPrice));
        Assert.False(resPrice.Succeeded);
        Assert.True(resPrice.ValidationErrors.TryGetValue("UnitPrice", out var priceErr1));
        Assert.Equal(SaPriceOverridePolicy.PermissionRequiredMessage, priceErr1);

        // 2. Tampered UnitPrice with forged OriginalUnitPrice == UnitPrice -> rejected by SaPriceOverridePolicy on UnitPrice
        var forgedPrice = ValidLine();
        forgedPrice.UnitPrice = 8m;
        forgedPrice.OriginalUnitPrice = 8m;
        var resForged = await CreateSut().SaveNewAsync(Wrap(forgedPrice));
        Assert.False(resForged.Succeeded);
        Assert.True(resForged.ValidationErrors.TryGetValue("UnitPrice", out var priceErr2));
        Assert.Equal(SaPriceOverridePolicy.ReasonRequiredMessage, priceErr2);

        // 3. Tampered discount -> rejected on Lines[0].ItemDiscount
        var tamperedDisc = ValidLine();
        tamperedDisc.ItemDiscount2 = 0m;
        var resDisc = await CreateSut().SaveNewAsync(Wrap(tamperedDisc));
        Assert.False(resDisc.Succeeded);
        Assert.True(resDisc.ValidationErrors.ContainsKey("Lines[0].ItemDiscount"));

        // 4. Tampered IsInclusive -> rejected on Lines[0].IsInclusive
        var tamperedInc = ValidLine();
        tamperedInc.IsInclusive = false;
        var resInc = await CreateSut().SaveNewAsync(Wrap(tamperedInc));
        Assert.False(resInc.Succeeded);
        Assert.True(resInc.ValidationErrors.ContainsKey("Lines[0].IsInclusive"));

        // 5. Tampered TaxGrCode -> rejected on Lines[0].TaxGrCode
        var tamperedTax = ValidLine();
        tamperedTax.TaxGrCode = "ZR";
        var resTax = await CreateSut().SaveNewAsync(Wrap(tamperedTax));
        Assert.False(resTax.Succeeded);
        Assert.True(resTax.ValidationErrors.ContainsKey("Lines[0].TaxGrCode"));

        // 6. Tampered OrderType -> rejected on Lines[0].OrderType
        var tamperedOrderType = ValidLine();
        tamperedOrderType.OrderType = "EXP";
        var resOrderType = await CreateSut().SaveNewAsync(Wrap(tamperedOrderType));
        Assert.False(resOrderType.Succeeded);
        Assert.True(resOrderType.ValidationErrors.ContainsKey("Lines[0].OrderType"));

        // 7. Unchanged inherited SO override succeeds WITHOUT PRICE_OVERRIDE and keeps OriginalUnitPrice = null
        var ok = await sutNoOverride.SaveNewAsync(Wrap(ValidLine(3m)));
        Assert.True(ok.Succeeded, ok.ErrorMessage);
        var savedLine = Assert.Single(ok.Document!.Lines);
        Assert.Equal(10m, savedLine.UnitPrice);
        Assert.Null(savedLine.OriginalUnitPrice);
        Assert.Null(savedLine.OverrideReason);
        Assert.Equal(10m, savedLine.ItemDiscount);
        Assert.Equal(5m, savedLine.ItemDiscount2);
        Assert.True(savedLine.IsInclusive);
        Assert.Equal("SR", savedLine.TaxGroup);
        Assert.Equal("STD", savedLine.OrderType);

        // 8. Updating Qty on the existing NEW draft succeeds without PRICE_OVERRIDE
        var updateReq = Wrap(ValidLine(4m));
        updateReq.RowVersion = ok.Document.RowVersion;
        var updated = await sutNoOverride.UpdateAsync(ok.DoNo!, updateReq);
        Assert.True(updated.Succeeded, updated.ErrorMessage);
        Assert.Equal(4m, Assert.Single(updated.Document!.Lines).Qty);
    }

    private static SaDoSaveRequest Request(
        decimal qty,
        decimal price,
        string cust = "CUST01",
        DateTime? date = null,
        string? currency = null,
        string? iCode = "A100",
        byte[]? rowVersion = null) =>
        new()
        {
            DoDate = date ?? FixedToday,
            CustCode = cust,
            Currency = currency ?? "MYR",
            PayCode = "NET30",
            SalesRep = "SM1",
            RowVersion = rowVersion,
            Lines = [Line(iCode ?? "A100", qty, price)]
        };

    private static SaDoLineRequest Line(
        string iCode,
        decimal qty,
        decimal price,
        string? pricingSource = null,
        string? pricingRef = null) =>
        new()
        {
            ICode = iCode,
            Qty = qty,
            UnitPrice = price,
            FrWarehouse = "MAIN",
            PricingSource = pricingSource,
            PricingRef = pricingRef
        };

    private static SaDoKeyedRequest Keyed(string doNo, byte[] rowVersion) =>
        new() { DoNo = doNo, RowVersion = rowVersion };

    private async Task<SaDoOperationResult> ShipAsync(
        SaDoService sut,
        string doNo,
        bool overwriteExisting = false,
        byte[]? rowVersion = null)
    {
        var token = rowVersion;
        if (token is null || token.Length == 0)
        {
            token = GetRowVersion(doNo);
        }

        return await sut.AddShipmentAsync(doNo, overwriteExisting, token);
    }

    private async Task<SaDoOperationResult> UpdateDocAsync(
        SaDoService sut,
        string doNo,
        SaDoSaveRequest request)
    {
        if (request.RowVersion is null || request.RowVersion.Length == 0)
        {
            request.RowVersion = GetRowVersion(doNo);
        }

        return await sut.UpdateAsync(doNo, request);
    }

    // ───────────────────────────────────────────────────────
    // SUT factory
    // ───────────────────────────────────────────────────────

    private SaDoService CreateSut(
        string location = "SITE",
        IDocumentNumberingService? numbering = null,
        IInventoryTenantContext? tenant = null,
        Mock<IAccessRightService>? access = null,
        ICurrentDateService? currentDate = null,
        bool withLedger = false,
        IQaPhysicalHoldAuthorization? qaPhysical = null)
    {
        tenant ??= InventoryTenantTestHelper.CreateTenantContext(location: location);
        var postingRepo = new IvStockPostingRepository();
        var accessObj = (access ?? Access()).Object;
        var salesOrders = new SaSoRepository();
        var docApplication = new SaDocApplicationService(salesOrders, new SaDoRepository());
        return new SaDoService(
            _factory,
            tenant,
            accessObj,
            numbering ?? new FakeDoDocumentNumberingService(),
            currentDate ?? new FixedCurrentDateService(FixedToday),
            new SaDoRepository(),
            new SaCustRepository(_factory),
            new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(),
            postingRepo,
            withLedger
                ? InventoryLedgerTestFixture.CreateInventoryPosting(_factory,
                    enableBackdatedReplay: true, qaPhysical: qaPhysical)
                : CreatePosting(),
            new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
            salesOrders,
            docApplication,
            new SaCustLookupService(_factory, tenant),
            NullLogger<SaDoService>.Instance);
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
}
