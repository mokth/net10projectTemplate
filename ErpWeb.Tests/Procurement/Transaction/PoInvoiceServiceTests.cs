using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Model.Repositories.Purchase;
using ErpWeb.Tests.Inventory.Transaction;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace ErpWeb.Tests.Procurement.Transaction;
internal sealed class FakePoInvoiceDocumentNumberingService : IDocumentNumberingService
{
    private int _seq;

    public int IssuedCount => _seq;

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

        if (!string.Equals(module, PoInvoiceLimits.NumberingModule, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unexpected module '{module}'.");
        }

        var n = Interlocked.Increment(ref _seq);
        return Task.FromResult(new DocumentNumberResult($"PINV{documentDate:yy}{documentDate:MM}-{n:D4}", "PINV"));
    }
}

[Trait(TestCategories.Name, TestCategories.Purchase)]
[Trait(TestCategories.Name, TestCategories.PurchaseOrder)]
public class PoOrderCalcPriceToleranceTests
{
    [Fact]
    public void ValidatePriceTolerance_exact_at_tolerance_accepted()
    {
        Assert.True(PoOrderCalc.ValidatePriceTolerance(100m, 105m, 5m, 6, out _));
    }

    [Fact]
    public void ValidatePriceTolerance_over_tolerance_rejected()
    {
        Assert.False(PoOrderCalc.ValidatePriceTolerance(100m, 106m, 5m, 6, out var err));
        Assert.Contains("varies", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidatePriceTolerance_zero_po_requires_zero_inv()
    {
        Assert.True(PoOrderCalc.ValidatePriceTolerance(0m, 0m, 0m, 6, out _));
        Assert.False(PoOrderCalc.ValidatePriceTolerance(0m, 1m, 100m, 6, out _));
    }

    [Fact]
    public void RecalculateFinClosed_sets_and_clears_with_exact_match()
    {
        var po = new PoOrder
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            PoNo = "PO1",
            PoRelNo = 0,
            Status = PoOrderStatuses.Received,
            FinClosed = false
        };
        var line = new PoOrderDetail
        {
            PoPurQty = 100m,
            RecvQty = 100m,
            ReturnQty = 0m,
            BalanceQty = 0m,
            OverRecvQty = 0m,
            InvoicedQty = 100m
        };

        PoOrderCalc.RecalculateFinClosed(po, [line], "user", DateTime.UtcNow);
        Assert.True(po.FinClosed);
        Assert.NotNull(po.FinClosedOn);
        Assert.Equal("user", po.FinClosedBy);

        line.InvoicedQty = 90m;
        PoOrderCalc.RecalculateFinClosed(po, [line], "user", DateTime.UtcNow);
        Assert.False(po.FinClosed);
        Assert.Null(po.FinClosedOn);
        Assert.Null(po.FinClosedBy);
    }
}

[Trait(TestCategories.Name, TestCategories.Purchase)]
[Trait(TestCategories.Name, TestCategories.PurchaseInvoice)]
public class PoInvoiceServiceTests : IAsyncLifetime
{
    private static readonly DateTime FixedToday = new(2026, 9, 12);

    private readonly SqliteConnection _connection;
    private IDbContextFactory<AppDbContext> _factory;

    public PoInvoiceServiceTests()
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
            CompanyCode = "DEMO", CompanyName = "Demo Company", CurrencyCode = "MYR", IsActive = true
        });
        db.IvWarehouses.Add(new IvWarehouse
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            WarehouseCode = "MAIN",
            IsActive = true
        });
        db.MsUoms.Add(new MsUom { CompanyCode = "DEMO", UomCode = "EA", IsActive = true });
        db.IvClasses.Add(new IvClass { CompanyCode = "DEMO", IClassCode = "RAW", IsActive = true });
        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "MYR", CurrDesc = "Ringgit", IsActive = true });
        db.SaTaxGroups.Add(new SaTaxGroup
        {
            CompanyCode = "DEMO",
            TaxGrCode = "SR",
            TaxGrDesc = "Standard",
            Percentage = 0m,
            TaxGlCode = "GLTAX"
        });
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "A100",
            IDesc = "Stock A",
            IClassCode = "RAW",
            StdUom = "EA",
            PurUom = "EA",
            PurStdPackSize = 1m,
            PurchasePrice = 10m,
            PurchaseGlCode = "GLPUR",
            PurchaseTaxGroup = "SR",
            IsActive = true,
            DefWarehouse = "MAIN",
            RowVersion = Guid.NewGuid().ToByteArray()
        });
        db.PoSuppliers.Add(new PoSupplier
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            SuppCode = "SUP01",
            SuppName = "Alpha Supplier",
            Currency = "MYR",
            GlCode = "AP001",
            Country = "MY",
            IsActive = true,
            RowVersion = Guid.NewGuid().ToByteArray()
        });
        db.PoVendorByItems.Add(new PoVendorByItem
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Vendor = "SUP01",
            ICode = "A100",
            PurUom = "EA",
            UnitPrice = 10m,
            Tolerance = 10m,
            PriceTolerance = 5m,
            OrdLevel = 0m,
            Status = "A",
            RowVersion = Guid.NewGuid().ToByteArray()
        });
        await db.SaveChangesAsync();
        await SeedPoAsync(db, ordered: 100m, recv: 100m, returned: 0m, invoiced: 0m);
    }

    public Task DisposeAsync()
    {
        _connection.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Save_and_Post_full_invoice_sets_FinClosed()
    {
        var numbering = new FakePoInvoiceDocumentNumberingService();
        var sut = CreateSut(numbering);
        var save = await sut.SaveNewAsync(InvRequest(qty: 100m, price: 10m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.Equal(1, numbering.IssuedCount);
        Assert.Equal(PoInvoiceStatuses.New, save.Document!.Status);

        var post = await sut.PostAsync(
        [
            new PoInvoiceKeyedRequest { DocNo = save.DocNo!, RowVersion = save.Document.RowVersion }
        ]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var po = await db.PoOrders.Include(x => x.Details)
            .FirstAsync(x => x.PoNo == "PO-TEST");
        Assert.Equal(100m, po.Details.Single().InvoicedQty);
        Assert.True(po.FinClosed);
        Assert.NotNull(po.FinClosedBy);
    }

    public static IEnumerable<object[]> MissingCostingScenarios()
    {
        foreach (var scenario in new[] { "invoice-post", "invoice-rollback", "credit-post", "credit-rollback" })
        foreach (var missing in new[] { "all", "coordinator", "commands", "adjustments", "settlements" })
            yield return [scenario, missing];
    }

    [Theory]
    [MemberData(nameof(MissingCostingScenarios))]
    public async Task Active_ledger_refuses_purchase_post_or_rollback_without_costing_services(string scenario, string missing)
    {
        var sut = CreateSut();
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var isCredit = scenario.StartsWith("credit", StringComparison.Ordinal);
        var isRollback = scenario.EndsWith("rollback", StringComparison.Ordinal);
        if (isCredit || isRollback)
        {
            var posted = await sut.PostAsync([Keyed(invoice)]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        var targetNo = invoice.DocNo!;
        if (isCredit)
        {
            var credit = await sut.SaveNewAsync(CnRequest(invoice.DocNo!, qty: 10m, price: 10m));
            Assert.True(credit.Succeeded, credit.ErrorMessage);
            if (isRollback)
            {
                var posted = await sut.PostAsync([Keyed(credit)]);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
            }
            targetNo = credit.DocNo!;
        }
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
        sut = CreateSut(configuredCoordinator: missing != "all", missingCostService: missing);
        var current = (await sut.GetAsync(targetNo)).Document!;
        var key = new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
        var result = isRollback ? await sut.RollbackAsync([key]) : await sut.PostAsync([key]);
        Assert.False(result.Succeeded);
        Assert.Contains("cost", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(isRollback ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
            (await verify.PoInvoices.SingleAsync(i => i.DocNo == targetNo)).Status);
        Assert.Equal(isCredit ? (isRollback ? 30m : 40m) : (isRollback ? 40m : 0m),
            (await verify.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
        Assert.Empty(await verify.StockPostings.ToListAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Closed_period_purchase_invoice_post_refuses_then_reopens_and_reposts(bool configuredCoordinator, bool multiLine)
    {
        var sut = CreateSut(configuredCoordinator: configuredCoordinator);
        var request = InvRequest(qty: multiLine ? 20m : 40m, price: 10m);
        if (multiLine)
            request.Lines = [request.Lines!.Single(), InvRequest(qty: 20m, price: 10m).Lines!.Single()];
        var invoice = await sut.SaveNewAsync(request);
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: "DEMO", branch: "HQ", location: "MAIN", userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = new DateTime(2026, 9, 1), PeriodTo = new DateTime(2026, 9, 30) });
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        var blocked = await sut.PostAsync([Keyed(invoice)]);
        Assert.False(blocked.Succeeded);
        Assert.Contains("closed", blocked.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(i => i.DocNo == invoice.DocNo)).Status);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
        }
        var list = await close.ListAsync();
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == new DateTime(2026, 9, 1));
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify purchase posting" });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        var posted = await sut.PostAsync([Keyed(invoice)]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var current = (await sut.GetAsync(invoice.DocNo!)).Document!;
        var rollback = await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion }]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        current = (await sut.GetAsync(invoice.DocNo!)).Document!;
        var repost = await sut.PostAsync([new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion }]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(PoInvoiceStatuses.Posted, (await verify.PoInvoices.SingleAsync(i => i.DocNo == invoice.DocNo)).Status);
        Assert.Equal(40m, (await verify.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
        Assert.Empty(await verify.StockPostings.ToListAsync());
    }

    [Fact]
    public async Task Multi_line_purchase_invoice_cannot_exceed_received_quantity_across_lines()
    {
        var sut = CreateSut();
        var request = InvRequest(qty: 60m, price: 10m);
        request.Lines = [request.Lines!.Single(), InvRequest(qty: 60m, price: 10m).Lines!.Single()];
        var invoice = await sut.SaveNewAsync(request);
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var result = await sut.PostAsync([Keyed(invoice)]);
        Assert.False(result.Succeeded);
        Assert.Contains("invoiceable", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(i => i.DocNo == invoice.DocNo)).Status);
        Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
        Assert.Empty(await db.StockPostings.ToListAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Closed_period_legacy_purchase_credit_post_refuses_then_reopens_and_reposts(bool configuredCoordinator, bool multiLine)
    {
        var sut = CreateSut(configuredCoordinator: configuredCoordinator);
        var invoiceRequest = InvRequest(qty: multiLine ? 20m : 40m, price: 10m);
        if (multiLine)
            invoiceRequest.Lines = [invoiceRequest.Lines!.Single(), InvRequest(qty: 20m, price: 10m).Lines!.Single()];
        var invoice = await sut.SaveNewAsync(invoiceRequest);
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var invoicePost = await sut.PostAsync([Keyed(invoice)]);
        Assert.True(invoicePost.Succeeded, invoicePost.ErrorMessage);
        var creditRequest = CnRequest(invoice.DocNo!, qty: multiLine ? 7m : 10m, price: 10m);
        if (multiLine)
        {
            var second = CnRequest(invoice.DocNo!, qty: 3m, price: 10m).Lines!.Single();
            second.ReferencedInvoiceLineNo = 2;
            creditRequest.Lines = [creditRequest.Lines!.Single(), second];
        }
        var credit = await sut.SaveNewAsync(creditRequest);
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: "DEMO", branch: "HQ", location: "MAIN", userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = new DateTime(2026, 9, 1), PeriodTo = new DateTime(2026, 9, 30) });
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        var blocked = await sut.PostAsync([Keyed(credit)]);
        Assert.False(blocked.Succeeded);
        Assert.Contains("closed", blocked.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        async Task AssertStateAsync(bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await db.PoInvoices.SingleAsync(i => i.DocNo == credit.DocNo)).Status);
            Assert.Equal(posted ? 30m : 40m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
        }
        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var document = (await sut.GetAsync(credit.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = document.DocNo, RowVersion = document.RowVersion };
        }
        await AssertStateAsync(false);
        var list = await close.ListAsync();
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == new DateTime(2026, 9, 1));
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify purchase credit" });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        var post = await sut.PostAsync([await KeyAsync()]);
        Assert.True(post.Succeeded, post.ErrorMessage);
        await AssertStateAsync(true);
        var rollback = await sut.RollbackAsync([await KeyAsync()]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await AssertStateAsync(false);
        var repost = await sut.PostAsync([await KeyAsync()]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await AssertStateAsync(true);
    }

    [Fact]
    public async Task Legacy_credit_cannot_overcredit_one_invoice_line_across_multiple_credit_lines()
    {
        var sut = CreateSut();
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 10m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(invoice)])).Succeeded);
        var other = await sut.SaveNewAsync(InvRequest(qty: 10m, price: 10m, supplierInvNo: "SUP-INV-2"));
        Assert.True(other.Succeeded, other.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(other)])).Succeeded);
        var request = CnRequest(invoice.DocNo!, qty: 6m, price: 10m);
        request.Lines = [request.Lines!.Single(), CnRequest(invoice.DocNo!, qty: 6m, price: 10m).Lines!.Single()];
        var credit = await sut.SaveNewAsync(request);
        Assert.True(credit.Succeeded, credit.ErrorMessage);

        var post = await sut.PostAsync([Keyed(credit)]);
        Assert.False(post.Succeeded);
        Assert.Contains("remaining on invoice", post.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(PoInvoiceStatuses.New, (await verify.PoInvoices.SingleAsync(x => x.DocNo == credit.DocNo)).Status);
            Assert.Equal(20m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Empty(await verify.StockPostings.ToListAsync());
        }
        var validRequest = CnRequest(invoice.DocNo!, qty: 4m, price: 10m);
        validRequest.Lines = [validRequest.Lines!.Single(), CnRequest(invoice.DocNo!, qty: 6m, price: 10m).Lines!.Single()];
        var valid = await sut.SaveNewAsync(validRequest);
        Assert.True(valid.Succeeded, valid.ErrorMessage);
        var validPost = await sut.PostAsync([Keyed(valid)]);
        Assert.True(validPost.Succeeded, validPost.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(10m, (await final.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Closed_period_purchase_invoice_and_legacy_credit_refuse_rollback(bool creditNote, bool configuredCoordinator)
    {
        var sut = CreateSut(configuredCoordinator: configuredCoordinator);
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var post = await sut.PostAsync([Keyed(invoice)]);
        Assert.True(post.Succeeded, post.ErrorMessage);
        var targetNo = invoice.DocNo!;
        if (creditNote)
        {
            var credit = await sut.SaveNewAsync(CnRequest(invoice.DocNo!, qty: 10m, price: 10m));
            Assert.True(credit.Succeeded, credit.ErrorMessage);
            var creditPost = await sut.PostAsync([Keyed(credit)]);
            Assert.True(creditPost.Succeeded, creditPost.ErrorMessage);
            targetNo = credit.DocNo!;
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: "DEMO", branch: "HQ", location: "MAIN", userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var september = new DateTime(2026, 9, 1);
        async Task CloseAsync()
        {
            var result = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = september, PeriodTo = september.AddMonths(1).AddDays(-1) });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        async Task ReopenAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == september);
            var reopened = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify purchase rollback" });
            Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        }
        await CloseAsync();
        var current = (await sut.GetAsync(targetNo)).Document!;
        var blocked = await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = targetNo, RowVersion = current.RowVersion }]);
        Assert.False(blocked.Succeeded);
        Assert.Contains("closed", blocked.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(PoInvoiceStatuses.Posted, (await db.PoInvoices.SingleAsync(i => i.DocNo == targetNo)).Status);
            var line = await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST");
            Assert.Equal(creditNote ? 30m : 40m, line.InvoicedQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
        }
        await ReopenAsync();
        current = (await sut.GetAsync(targetNo)).Document!;
        var rolledBack = await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = targetNo, RowVersion = current.RowVersion }]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(i => i.DocNo == targetNo)).Status);
            Assert.Equal(creditNote ? 40m : 0m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
        }
        if (creditNote)
        {
            await CloseAsync();
            var postedInvoice = (await sut.GetAsync(invoice.DocNo!)).Document!;
            var blockedInvoice = await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = postedInvoice.DocNo, RowVersion = postedInvoice.RowVersion }]);
            Assert.False(blockedInvoice.Succeeded);
            Assert.Contains("closed", blockedInvoice.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(PoInvoiceStatuses.Posted, (await db.PoInvoices.SingleAsync(i => i.DocNo == invoice.DocNo)).Status);
                Assert.Equal(40m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
            }
            await ReopenAsync();
            postedInvoice = (await sut.GetAsync(invoice.DocNo!)).Document!;
            var invoiceRollback = await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = postedInvoice.DocNo, RowVersion = postedInvoice.RowVersion }]);
            Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
            await using var verify = await _factory.CreateDbContextAsync();
            Assert.Equal(0m, (await verify.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
        }
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_closed_period_legacy_purchase_invoice_and_credit_refuse_rollback()
    {
        await PrepareScratchAsync();
        await Closed_period_purchase_invoice_and_legacy_credit_refuse_rollback(creditNote: true, configuredCoordinator: true);
    }

    private async Task PrepareScratchAsync(params SaveChangesInterceptor[] interceptors)
    {
        var connectionString = Environment.GetEnvironmentVariable(IvMultiWacReceiptSqlServerTests.ConnectionEnvironment)
            ?? throw new InvalidOperationException("An isolated SQL Server connection is required.");
        var connectionInfo = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
        if (!System.Text.RegularExpressions.Regex.IsMatch(connectionInfo.InitialCatalog,
                @"\ACodex_ReplayNeutral_Test_[0-9a-f]{12}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new InvalidOperationException("A dedicated, randomly named scratch database is required.");
        await using (var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sys.tables";
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) != 0)
                throw new InvalidOperationException("The scratch database must be empty.");
        }
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString);
        if (interceptors.Length > 0)
            options.AddInterceptors(interceptors);
        _factory = new TestDbContextFactory(options.Options);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();
        await InitializeAsync();
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_purchase_invoice_rechecks_order_identity_and_rolls_back_failure()
    {
        var failure = new FailAfterInvoicePostSave();
        await PrepareScratchAsync(failure);
        await using (var db = await _factory.CreateDbContextAsync())
            await SeedPoAsync(db, ordered: 100m, recv: 100m, returned: 0m, invoiced: 0m, poNo: "PO-SECOND");
        var sut = CreateSut(configuredCoordinator: true);
        var request = InvRequest(qty: 10m, price: 10m);
        var second = InvRequest(qty: 10m, price: 10m).Lines!.Single();
        second.PoNo = "PO-SECOND";
        request.Lines = [request.Lines!.Single(), second];
        var draft = await sut.SaveNewAsync(request);
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        async Task AssertStateAsync(bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await db.PoInvoices.SingleAsync(x => x.DocNo == draft.DocNo)).Status);
            var lines = await db.PoOrderDetails.Where(x => x.PoNo == "PO-TEST" || x.PoNo == "PO-SECOND").ToListAsync();
            Assert.Equal(2, lines.Count);
            Assert.All(lines, x => Assert.Equal(posted ? 10m : 0m, x.InvoicedQty));
            Assert.Empty(await db.StockPostings.ToListAsync());
            Assert.Empty(await db.StockValuationFacts.ToListAsync());
        }
        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var current = (await sut.GetAsync(draft.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
        }

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var resume = new ManualResetEventSlim())
        {
            sut.TestHookAfterSingleLinePostPreflight = () =>
            {
                reached.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The purchase invoice test was not released.");
            };
            var posting = Task.Run(async () => await sut.PostAsync([Keyed(draft)]));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await db.PoOrderDetails.Where(x => x.PoNo == "PO-SECOND")
                    .ExecuteUpdateAsync(x => x.SetProperty(d => d.PackSz, 2m)));
            }
            finally { resume.Set(); }
            var rejected = await posting.WaitAsync(TimeSpan.FromSeconds(30));
            sut.TestHookAfterSingleLinePostPreflight = null;
            Assert.False(rejected.Succeeded);
            Assert.Contains("Purchase Order", rejected.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        await AssertStateAsync(posted: false);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.PoOrderDetails.Where(x => x.PoNo == "PO-SECOND")
                .ExecuteUpdateAsync(x => x.SetProperty(d => d.PackSz, 1m));

        failure.Arm();
        var failed = await sut.PostAsync([await KeyAsync()]);
        Assert.False(failed.Succeeded);
        Assert.True(failure.Triggered, "The injected save failure must be exercised.");
        await AssertStateAsync(posted: false);
        Assert.True((await sut.PostAsync([await KeyAsync()])).Succeeded);
        await AssertStateAsync(posted: true);
        Assert.False((await sut.PostAsync([await KeyAsync()])).Succeeded);
        await AssertStateAsync(posted: true);
        Assert.True((await sut.RollbackAsync([await KeyAsync()])).Succeeded);
        await AssertStateAsync(posted: false);
        Assert.True((await sut.PostAsync([await KeyAsync()])).Succeeded);
        await AssertStateAsync(posted: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_legacy_purchase_credit_rechecks_invoice_currency_and_rolls_back_failure()
    {
        var failure = new FailAfterInvoicePostSave();
        await PrepareScratchAsync(failure);
        await SeedUsdRateAsync();
        var sut = CreateSut(configuredCoordinator: true);
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(invoice)])).Succeeded);
        var credit = await sut.SaveNewAsync(CnRequest(invoice.DocNo!, qty: 10m, price: 10m));
        Assert.True(credit.Succeeded, credit.ErrorMessage);

        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var current = (await sut.GetAsync(credit.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
        }
        async Task AssertStateAsync(bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await db.PoInvoices.SingleAsync(x => x.DocNo == credit.DocNo)).Status);
            Assert.Equal(posted ? 30m : 40m,
                (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
            Assert.Empty(await db.StockValuationFacts.ToListAsync());
        }

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var resume = new ManualResetEventSlim())
        {
            sut.TestHookAfterSingleLinePostPreflight = () =>
            {
                reached.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The purchase credit test was not released.");
            };
            var posting = Task.Run(async () => await sut.PostAsync([Keyed(credit)]));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await db.PoInvoices.Where(x => x.DocNo == invoice.DocNo)
                    .ExecuteUpdateAsync(x => x.SetProperty(d => d.Currency, "USD")));
            }
            finally { resume.Set(); }
            try
            {
                var rejected = await posting.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(rejected.Succeeded);
                Assert.Contains("currency", rejected.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
            finally { sut.TestHookAfterSingleLinePostPreflight = null; }
        }
        await AssertStateAsync(posted: false);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.PoInvoices.Where(x => x.DocNo == invoice.DocNo)
                .ExecuteUpdateAsync(x => x.SetProperty(d => d.Currency, "MYR"));

        failure.Arm();
        var failed = await sut.PostAsync([await KeyAsync()]);
        Assert.False(failed.Succeeded);
        Assert.True(failure.Triggered, "The injected save failure must be exercised.");
        await AssertStateAsync(posted: false);
        var key = await KeyAsync();
        var duplicates = await Task.WhenAll(sut.PostAsync([key]), sut.PostAsync([key])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(duplicates, x => x.Succeeded);
        Assert.Single(duplicates, x => !x.Succeeded);
        await AssertStateAsync(posted: true);
        Assert.True((await sut.RollbackAsync([await KeyAsync()])).Succeeded);
        await AssertStateAsync(posted: false);
        Assert.True((await sut.PostAsync([await KeyAsync()])).Succeeded);
        await AssertStateAsync(posted: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_purchase_invoice_rechecks_and_locks_fallback_currency()
    {
        var failure = new FailAfterInvoicePostSave();
        await PrepareScratchAsync(failure);
        await SeedUsdRateAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await db.PoOrders.Where(x => x.PoNo == "PO-TEST").ExecuteUpdateAsync(x => x.SetProperty(d => d.CurCode, (string?)null));
        var sut = CreateSut(configuredCoordinator: true);
        var draft = await sut.SaveNewAsync(InvRequest(qty: 10m, price: 10m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var current = (await sut.GetAsync(draft.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
        }
        async Task AssertStateAsync(bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await db.PoInvoices.SingleAsync(x => x.DocNo == draft.DocNo)).Status);
            Assert.Equal(posted ? 10m : 0m,
                (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
            Assert.Empty(await db.StockValuationFacts.ToListAsync());
        }

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var resume = new ManualResetEventSlim())
        {
            sut.TestHookAfterSingleLinePostPreflight = () =>
            {
                reached.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The purchase currency test was not released.");
            };
            var posting = Task.Run(async () => await sut.PostAsync([Keyed(draft)]));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await db.Companies.Where(x => x.CompanyCode == "DEMO")
                    .ExecuteUpdateAsync(x => x.SetProperty(d => d.CurrencyCode, "USD")));
            }
            finally { resume.Set(); }
            try
            {
                var rejected = await posting.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(rejected.Succeeded);
                Assert.Contains("currency", rejected.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
            finally { sut.TestHookAfterSingleLinePostPreflight = null; }
        }
        await AssertStateAsync(posted: false);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Companies.Where(x => x.CompanyCode == "DEMO")
                .ExecuteUpdateAsync(x => x.SetProperty(d => d.CurrencyCode, "MYR"));

        // An occupied company row must fail without waiting while the branch lock is held.
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var transaction = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlRawAsync("UPDATE dbo.Company SET CurrencyCode = CurrencyCode WHERE CompanyCode = 'DEMO'");
            try
            {
                var rejected = await sut.PostAsync([await KeyAsync()]).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.False(rejected.Succeeded);
                Assert.Contains("busy", rejected.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
            finally { await transaction.RollbackAsync(); }
        }
        await AssertStateAsync(posted: false);
        failure.Arm();
        Assert.False((await sut.PostAsync([await KeyAsync()])).Succeeded);
        Assert.True(failure.Triggered);
        await AssertStateAsync(posted: false);
        var key = await KeyAsync();
        var duplicates = await Task.WhenAll(sut.PostAsync([key]), sut.PostAsync([key])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(duplicates, x => x.Succeeded);
        Assert.Single(duplicates, x => !x.Succeeded);
        await AssertStateAsync(posted: true);
        Assert.True((await sut.RollbackAsync([await KeyAsync()])).Succeeded);
        await AssertStateAsync(posted: false);
        Assert.True((await sut.PostAsync([await KeyAsync()])).Succeeded);
        await AssertStateAsync(posted: true);
    }

    private sealed class FailAfterInvoicePostSave : SaveChangesInterceptor
    {
        private int _armed;
        private int _failAfterSave;
        public bool Triggered { get; private set; }
        public void Arm() => Interlocked.Exchange(ref _armed, 1);
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _armed) == 1 && eventData.Context!.ChangeTracker.Entries<PoInvoice>()
                .Any(x => x.State == EntityState.Modified && x.Entity.Status == PoInvoiceStatuses.Posted)
                && Interlocked.Exchange(ref _armed, 0) == 1)
                Interlocked.Exchange(ref _failAfterSave, 1);
            return ValueTask.FromResult(result);
        }
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _failAfterSave, 0) == 1)
            {
                Triggered = true;
                throw new InvalidOperationException("Injected purchase invoice save failure");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class PauseBeforeInvoicePostSave : SaveChangesInterceptor
    {
        private int _armed;
        private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ManualResetEventSlim _release = new(initialState: true);
        public Task Reached => _reached.Task;
        public void Arm()
        {
            _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new(initialState: false);
            Interlocked.Exchange(ref _armed, 1);
        }
        public void Release() => _release.Set();
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _armed) == 1 && eventData.Context!.ChangeTracker.Entries<PoInvoice>()
                .Any(x => x.State == EntityState.Modified && x.Entity.Status == PoInvoiceStatuses.Posted)
                && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _reached.TrySetResult();
                if (!_release.Wait(TimeSpan.FromSeconds(30), cancellationToken))
                    throw new TimeoutException("The purchase invoice FX barrier was not released.");
            }
            return ValueTask.FromResult(result);
        }
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_purchase_invoice_drafts_serialize_with_po_edits_and_failure()
    {
        var failure = new FailAfterInvoiceDraftSave();
        var barrier = new PauseBeforeInvoiceDraftSave();
        await PrepareScratchAsync(failure, barrier);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m, StockCostMethods.MovingAverage);
            db.PoSuppliers.Add(new PoSupplier
            {
                CompanyCode = "DEMO", BranchCode = "HQ", SuppCode = "SUP02",
                SuppName = "Beta Supplier", Currency = "MYR", GlCode = "AP002",
                Country = "MY", IsActive = true, RowVersion = Guid.NewGuid().ToByteArray()
            });
            await db.SaveChangesAsync();
        }

        var poService = CreatePoOrderSut();
        var created = await poService.SaveNewAsync(TwoLineOrderRequest());
        Assert.True(created.Succeeded, created.ErrorMessage);
        var poNo = created.PoNo!;
        await PostGoodsReceiptOnLineAsync(poNo, poRelNo: 1, poLineNo: 2, qty: 4m);

        var invService = CreateSut(configuredCoordinator: true);
        var invReq = InvRequest(qty: 4m, price: 10m, supplierInvNo: "SUP-RACE-1", poNo: poNo, currency: "MYR", poRelNo: 1);
        invReq.Lines![0].PoLineNo = 2;

        // Injected save failure on draft creation rolls back atomically; retry succeeds.
        failure.Arm();
        var failedDraft = await invService.SaveNewAsync(invReq);
        Assert.False(failedDraft.Succeeded);
        Assert.True(failure.Triggered);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Empty(await db.PoInvoices.Where(x => x.InvNo == "SUP-RACE-1").ToListAsync());

        // Concurrent PO edit trying to mutate line 2 must wait while invoice draft saves, then be refused.
        barrier.Arm();
        var savingDraft = invService.SaveNewAsync(invReq);
        Task<PoOrderOperationResult>? poEdit = null;
        var poEditWaited = false;
        try
        {
            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(25));
            var currentPo = (await poService.GetAsync(poNo)).Document!;
            var mutateReq = TwoLineOrderRequest(rowVersion: currentPo.RowVersion);
            mutateReq.Lines[1].Line = 2;
            mutateReq.Lines[1].PackSz = 2m;
            mutateReq.Lines[0].Line = 1;
            poEdit = Task.Run(() => poService.UpdateAsync(poNo, mutateReq));
            await Task.Delay(TimeSpan.FromSeconds(3));
            poEditWaited = !poEdit.IsCompleted;
        }
        finally { barrier.Release(); }
        var savedDraft = await savingDraft.WaitAsync(TimeSpan.FromSeconds(30));
        var editResult = await poEdit!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(poEditWaited, "PO edit must wait for competing invoice draft save holding PO revision-set lock.");
        Assert.True(savedDraft.Succeeded, savedDraft.ErrorMessage);
        Assert.False(editResult.Succeeded, "PO edit must refuse mutating a line referenced by the saved invoice draft.");

        // Same serialization on invoice draft update: PO edit waits and is refused.
        var updateReq = InvRequest(qty: 3m, price: 10m, supplierInvNo: "SUP-RACE-1", poNo: poNo, currency: "MYR", poRelNo: 1);
        updateReq.Lines![0].PoLineNo = 2;
        updateReq.RowVersion = (await invService.GetAsync(savedDraft.DocNo!)).Document!.RowVersion;
        barrier.Arm();
        var updatingDraft = invService.UpdateAsync(savedDraft.DocNo!, updateReq);
        Task<PoOrderOperationResult>? poEdit2 = null;
        var poEdit2Waited = false;
        try
        {
            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(25));
            var currentPo = (await poService.GetAsync(poNo)).Document!;
            var mutateReq = TwoLineOrderRequest(rowVersion: currentPo.RowVersion);
            mutateReq.Lines[0].Line = 1;
            mutateReq.Lines[1].Line = 2;
            mutateReq.Lines[1].PackSz = 3m;
            poEdit2 = Task.Run(() => poService.UpdateAsync(poNo, mutateReq));
            await Task.Delay(TimeSpan.FromSeconds(3));
            poEdit2Waited = !poEdit2.IsCompleted;
        }
        finally { barrier.Release(); }
        var updatedDraft = await updatingDraft.WaitAsync(TimeSpan.FromSeconds(30));
        var edit2Result = await poEdit2!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(poEdit2Waited, "PO edit must wait for competing invoice draft update holding PO revision-set lock.");
        Assert.True(updatedDraft.Succeeded, updatedDraft.ErrorMessage);
        Assert.False(edit2Result.Succeeded);

        // Post invoice and verify stock/PO reconciliation.
        var posted = await invService.PostAsync([Keyed(updatedDraft)]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == poNo && x.Line == 2)).InvoicedQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((4m, 40m), (state.OnHandBaseQty, state.InventoryValue));
        }
    }

    private sealed class FailAfterInvoiceDraftSave : SaveChangesInterceptor
    {
        private int _armed;
        private int _failAfterSave;
        public bool Triggered { get; private set; }
        public void Arm() => Interlocked.Exchange(ref _armed, 1);
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _armed) == 1 && eventData.Context!.ChangeTracker.Entries<PoInvoice>()
                .Any(x => x.State == EntityState.Added)
                && Interlocked.Exchange(ref _armed, 0) == 1)
                Interlocked.Exchange(ref _failAfterSave, 1);
            return ValueTask.FromResult(result);
        }
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _failAfterSave, 0) == 1)
            {
                Triggered = true;
                throw new InvalidOperationException("Injected purchase invoice draft save failure");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class PauseBeforeInvoiceDraftSave : SaveChangesInterceptor
    {
        private int _armed;
        private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ManualResetEventSlim _release = new(initialState: true);
        public Task Reached => _reached.Task;
        public void Arm()
        {
            _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new(initialState: false);
            Interlocked.Exchange(ref _armed, 1);
        }
        public void Release() => _release.Set();
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _armed) == 1 && eventData.Context!.ChangeTracker.Entries<PoInvoice>()
                .Any(x => x.State is EntityState.Added or EntityState.Modified)
                && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _reached.TrySetResult();
                if (!_release.Wait(TimeSpan.FromSeconds(30), cancellationToken))
                    throw new TimeoutException("The purchase invoice draft barrier was not released.");
            }
            return ValueTask.FromResult(result);
        }
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_purchase_invoice_rechecks_and_locks_approved_exchange_rate()
    {
        var failure = new FailAfterInvoicePostSave();
        var barrier = new PauseBeforeInvoicePostSave();
        await PrepareScratchAsync(failure, barrier);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m, StockCostMethods.MovingAverage);
            db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "USD", IsActive = true });
            db.SaCurrRates.Add(new SaCurrRate
            {
                CurrCode = "USD", StartDate = FixedToday.AddDays(-1), EndDate = FixedToday.AddDays(1),
                HomeCurPerUnit = 4d, Status = true
            });
            await db.SaveChangesAsync();
            await SeedPoAsync(db, ordered: 10m, recv: 0m, returned: 0m, invoiced: 0m, poNo: "PO-USD-SQL", currency: "USD", poRelNo: 1);
        }

        await PostUsdGoodsReceiptAsync("PO-USD-SQL", 4m, poRelNo: 1);
        var sut = CreateSut(configuredCoordinator: true);
        var request = InvRequest(qty: 4m, price: 10m, poNo: "PO-USD-SQL", currency: "USD", poRelNo: 1);
        var draft = await sut.SaveNewAsync(request);
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        Assert.Equal(4m, draft.Document!.CurrRate);

        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var current = (await sut.GetAsync(draft.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
        }
        async Task AssertStateAsync(bool posted, decimal expectedInvoiced, decimal expectedValue)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await db.PoInvoices.SingleAsync(x => x.DocNo == draft.DocNo)).Status);
            Assert.Equal(expectedInvoiced, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-USD-SQL")).InvoicedQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((4m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
        }

        // Busy company row must fail fast without waiting while branch/source locks are held.
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var transaction = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlRawAsync("UPDATE dbo.Company SET CurrencyCode = CurrencyCode WHERE CompanyCode = 'DEMO'");
            try
            {
                var busy = await sut.PostAsync([await KeyAsync()]).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.False(busy.Succeeded);
                Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
            finally { await transaction.RollbackAsync(); }
        }
        await AssertStateAsync(posted: false, expectedInvoiced: 0m, expectedValue: 160m);

        // Busy rate row must fail fast without waiting; after commit, the stale rate is refused.
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var transaction = await holder.Database.BeginTransactionAsync())
        {
            await holder.SaCurrRates.Where(x => x.CurrCode == "USD")
                .ExecuteUpdateAsync(x => x.SetProperty(d => d.HomeCurPerUnit, 5d));
            var busy = await sut.PostAsync([await KeyAsync()]).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await transaction.CommitAsync();
        }
        await AssertStateAsync(posted: false, expectedInvoiced: 0m, expectedValue: 160m);

        var stale = await sut.PostAsync([await KeyAsync()]);
        Assert.False(stale.Succeeded);
        Assert.Contains("exchange rate", stale.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await AssertStateAsync(posted: false, expectedInvoiced: 0m, expectedValue: 160m);

        var refreshReq = InvRequest(qty: 4m, price: 10m, poNo: "PO-USD-SQL", currency: "USD", poRelNo: 1);
        refreshReq.RowVersion = (await sut.GetAsync(draft.DocNo!)).Document!.RowVersion;
        var refreshed = await sut.UpdateAsync(draft.DocNo!, refreshReq);
        Assert.True(refreshed.Succeeded, refreshed.ErrorMessage);
        Assert.Equal(5m, refreshed.Document!.CurrRate);

        // Injected save failure rolls back atomically.
        failure.Arm();
        Assert.False((await sut.PostAsync([await KeyAsync()])).Succeeded);
        Assert.True(failure.Triggered);
        await AssertStateAsync(posted: false, expectedInvoiced: 0m, expectedValue: 160m);

        // Concurrent rate UPDATE and INSERT must wait while invoice posting holds the rate range.
        barrier.Arm();
        var posting = sut.PostAsync([await KeyAsync()]);
        Task? update = null;
        Task? insert = null;
        bool updateWaited = false, insertWaited = false;
        try
        {
            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(25));
            update = Task.Run(async () =>
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.SaCurrRates.Where(x => x.CurrCode == "USD" && x.StartDate == FixedToday.AddDays(-1))
                    .ExecuteUpdateAsync(x => x.SetProperty(d => d.HomeCurPerUnit, 6d));
            });
            insert = Task.Run(async () =>
            {
                await using var db = await _factory.CreateDbContextAsync();
                db.SaCurrRates.Add(new SaCurrRate
                {
                    CurrCode = "USD", StartDate = FixedToday,
                    EndDate = FixedToday.AddDays(1), HomeCurPerUnit = 7d, Status = true
                });
                await db.SaveChangesAsync();
            });
            await Task.Delay(TimeSpan.FromSeconds(3));
            updateWaited = !update.IsCompleted;
            insertWaited = !insert.IsCompleted;
        }
        finally { barrier.Release(); }
        var posted = await posting.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.WhenAll(update!, insert!).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(updateWaited, "An approved rate update must wait for purchase invoice posting.");
        Assert.True(insertWaited, "A new rate window must wait for purchase invoice posting.");
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await AssertStateAsync(posted: true, expectedInvoiced: 4m, expectedValue: 200m);

        // Rollback succeeds despite the newer approved rate (7.0).
        Assert.True((await sut.RollbackAsync([await KeyAsync()])).Succeeded);
        await AssertStateAsync(posted: false, expectedInvoiced: 0m, expectedValue: 160m);

        // Reposting with stale rate 5.0 is refused; refreshing to 7.0 allows exactly one concurrent post.
        Assert.False((await sut.PostAsync([await KeyAsync()])).Succeeded);
        var refresh2 = InvRequest(qty: 4m, price: 10m, poNo: "PO-USD-SQL", currency: "USD", poRelNo: 1);
        refresh2.RowVersion = (await sut.GetAsync(draft.DocNo!)).Document!.RowVersion;
        Assert.True((await sut.UpdateAsync(draft.DocNo!, refresh2)).Succeeded);
        var repostKey = await KeyAsync();
        var duplicates = await Task.WhenAll(sut.PostAsync([repostKey]), sut.PostAsync([repostKey]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(duplicates, x => x.Succeeded);
        Assert.Single(duplicates, x => !x.Succeeded);
        await AssertStateAsync(posted: true, expectedInvoiced: 4m, expectedValue: 280m);

        // Fractional 7-decimal rate (4.1234567 -> stored as decimal(18,6) = 4.123457 on SQL Server) posts cleanly.
        Assert.True((await sut.RollbackAsync([await KeyAsync()])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.SaCurrRates.Where(x => x.CurrCode == "USD" && x.StartDate == FixedToday)
                .ExecuteUpdateAsync(x => x.SetProperty(d => d.HomeCurPerUnit, 4.1234567d));
        }
        var refreshFractional = InvRequest(qty: 4m, price: 10m, poNo: "PO-USD-SQL", currency: "USD", poRelNo: 1);
        refreshFractional.RowVersion = (await sut.GetAsync(draft.DocNo!)).Document!.RowVersion;
        var updatedFractional = await sut.UpdateAsync(draft.DocNo!, refreshFractional);
        Assert.True(updatedFractional.Succeeded, updatedFractional.ErrorMessage);
        var postedFractional = await sut.PostAsync([await KeyAsync()]);
        Assert.True(postedFractional.Succeeded, postedFractional.ErrorMessage);
        await AssertStateAsync(posted: true, expectedInvoiced: 4m, expectedValue: 164.93828m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_active_ledger_missing_purchase_costing_refuses_atomically()
    {
        await PrepareScratchAsync();
        var sut = CreateSut();
        var pendingInvoice = await sut.SaveNewAsync(InvRequest(qty: 10m, price: 10m));
        Assert.True(pendingInvoice.Succeeded, pendingInvoice.ErrorMessage);
        var postedInvoice = await sut.SaveNewAsync(InvRequest(qty: 20m, price: 10m));
        Assert.True(postedInvoice.Succeeded, postedInvoice.ErrorMessage);
        var firstPost = await sut.PostAsync([Keyed(postedInvoice)]);
        Assert.True(firstPost.Succeeded, firstPost.ErrorMessage);
        var creditSource = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(creditSource.Succeeded, creditSource.ErrorMessage);
        var secondPost = await sut.PostAsync([Keyed(creditSource)]);
        Assert.True(secondPost.Succeeded, secondPost.ErrorMessage);
        var pendingCredit = await sut.SaveNewAsync(CnRequest(creditSource.DocNo!, qty: 5m, price: 10m));
        Assert.True(pendingCredit.Succeeded, pendingCredit.ErrorMessage);
        var postedCredit = await sut.SaveNewAsync(CnRequest(creditSource.DocNo!, qty: 10m, price: 10m));
        Assert.True(postedCredit.Succeeded, postedCredit.ErrorMessage);
        var creditPost = await sut.PostAsync([Keyed(postedCredit)]);
        Assert.True(creditPost.Succeeded, creditPost.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);

        async Task<PoInvoiceKeyedRequest> KeyAsync(string docNo)
        {
            var document = (await sut.GetAsync(docNo)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = document.DocNo, RowVersion = document.RowVersion };
        }
        async Task AssertStateAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var statuses = await db.PoInvoices.AsNoTracking().ToDictionaryAsync(x => x.DocNo, x => x.Status);
            Assert.Equal(PoInvoiceStatuses.New, statuses[pendingInvoice.DocNo!]);
            Assert.Equal(PoInvoiceStatuses.Posted, statuses[postedInvoice.DocNo!]);
            Assert.Equal(PoInvoiceStatuses.Posted, statuses[creditSource.DocNo!]);
            Assert.Equal(PoInvoiceStatuses.New, statuses[pendingCredit.DocNo!]);
            Assert.Equal(PoInvoiceStatuses.Posted, statuses[postedCredit.DocNo!]);
            Assert.Equal(50m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
            Assert.Empty(await db.StockValuationFacts.ToListAsync());
            Assert.Empty(await db.PurchaseReceiptCostSettlements.ToListAsync());
        }
        async Task AssertRefusedAsync(string docNo, bool rollback)
        {
            var key = await KeyAsync(docNo);
            var result = rollback ? await sut.RollbackAsync([key]) : await sut.PostAsync([key]);
            Assert.False(result.Succeeded);
            Assert.Contains("costing services", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await AssertStateAsync();
        }
        await AssertRefusedAsync(pendingInvoice.DocNo!, rollback: false);
        await AssertRefusedAsync(postedInvoice.DocNo!, rollback: true);
        await AssertRefusedAsync(pendingCredit.DocNo!, rollback: false);
        await AssertRefusedAsync(postedCredit.DocNo!, rollback: true);

        // Do not wait on the active-epoch row while holding purchase records.
        var busyKey = await KeyAsync(pendingCredit.DocNo!);
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var transaction = await holder.Database.BeginTransactionAsync())
        {
            await using var command = holder.Database.GetDbConnection().CreateCommand();
            command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = "SELECT Id FROM dbo.StockLedgerEpoch WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_StockLedgerEpoch_ActiveBranch)) WHERE CompanyCode = 'DEMO' AND BranchCode = 'HQ' AND Status = N'ACTIVE'";
            Assert.NotNull(await command.ExecuteScalarAsync());
            var operation = sut.PostAsync([busyKey]);
            var returnedWhileLocked = false;
            try { returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
            finally { await transaction.RollbackAsync(); }
            var busy = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returnedWhileLocked, "Busy epoch evidence must be refused without waiting.");
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        }
        await AssertStateAsync();

        // Activation after a credit-note preflight must be observed before it commits.
        await using (var db = await _factory.CreateDbContextAsync())
            await db.StockLedgerEpochs.Where(e => e.CompanyCode == "DEMO" && e.BranchCode == "HQ")
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.Status, "RETIRED"));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var resume = new ManualResetEventSlim())
        {
            sut.TestHookAfterSingleLinePostPreflight = () =>
            {
                reached.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The costing activation test was not released.");
            };
            var key = await KeyAsync(pendingCredit.DocNo!);
            var operation = Task.Run(() => sut.PostAsync([key]));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            }
            finally { resume.Set(); }
            try
            {
                var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(result.Succeeded);
                Assert.Contains("changed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            }
            finally { sut.TestHookAfterSingleLinePostPreflight = null; }
        }
        await AssertStateAsync();
        var duplicateKey = await KeyAsync(pendingInvoice.DocNo!);
        var duplicates = await Task.WhenAll(sut.PostAsync([duplicateKey]), sut.PostAsync([duplicateKey])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.All(duplicates, x => Assert.False(x.Succeeded));
        await AssertStateAsync();
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_legacy_invoice_credit_post_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseLegacyInvoiceCreditCloseRaceAsync(rollback: false, configuredCoordinator: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_legacy_invoice_credit_rollback_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseLegacyInvoiceCreditCloseRaceAsync(rollback: true, configuredCoordinator: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_configured_legacy_credit_post_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseLegacyInvoiceCreditCloseRaceAsync(rollback: false, configuredCoordinator: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_configured_legacy_credit_rollback_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseLegacyInvoiceCreditCloseRaceAsync(rollback: true, configuredCoordinator: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_multi_line_legacy_credit_post_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseLegacyInvoiceCreditCloseRaceAsync(rollback: false, configuredCoordinator: false, multiLine: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_multi_line_legacy_credit_rollback_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseLegacyInvoiceCreditCloseRaceAsync(rollback: true, configuredCoordinator: false, multiLine: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_configured_multi_line_credit_post_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseLegacyInvoiceCreditCloseRaceAsync(rollback: false, configuredCoordinator: true, multiLine: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_configured_multi_line_credit_rollback_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseLegacyInvoiceCreditCloseRaceAsync(rollback: true, configuredCoordinator: true, multiLine: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_legacy_credit_without_invoice_line_rollback_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseLegacyInvoiceCreditCloseRaceAsync(rollback: true, configuredCoordinator: false, missingReference: true);
    }

    private async Task ExerciseLegacyInvoiceCreditCloseRaceAsync(bool rollback, bool configuredCoordinator, bool multiLine = false, bool missingReference = false)
    {
        var sut = CreateSut(configuredCoordinator: configuredCoordinator);
        var invoiceRequest = InvRequest(qty: multiLine ? 20m : 40m, price: 10m);
        if (multiLine)
            invoiceRequest.Lines = [invoiceRequest.Lines!.Single(), InvRequest(qty: 20m, price: 10m).Lines!.Single()];
        var invoice = await sut.SaveNewAsync(invoiceRequest);
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(invoice)])).Succeeded);
        var creditRequest = CnRequest(invoice.DocNo!, qty: multiLine ? 7m : 10m, price: 10m);
        if (multiLine)
        {
            var second = CnRequest(invoice.DocNo!, qty: 3m, price: 10m).Lines!.Single();
            second.ReferencedInvoiceLineNo = 2;
            creditRequest.Lines = [creditRequest.Lines!.Single(), second];
        }
        var credit = await sut.SaveNewAsync(creditRequest);
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        if (rollback)
            Assert.True((await sut.PostAsync([Keyed(credit)])).Succeeded);
        if (missingReference)
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.PoInvoiceDetails.Where(d => d.DocNo == credit.DocNo)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.ReferencedInvoiceLineNo, (short?)null));
        }
        var document = (await sut.GetAsync(credit.DocNo!)).Document!;
        var key = new PoInvoiceKeyedRequest { DocNo = document.DocNo, RowVersion = document.RowVersion };
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: "DEMO", branch: "HQ", location: "MAIN", userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeTask = Task.Run(async () =>
        {
            using var observer = BranchStockTransactionLock.Observe(_ =>
            {
                acquired.TrySetResult();
                if (!release.Task.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The purchase credit close test was not released.");
            });
            return await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = new DateTime(2026, 9, 1), PeriodTo = new DateTime(2026, 9, 30) });
        });
        Task<PoInvoiceOperationResult>? operation = null;
        var waited = false;
        try
        {
            await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
            operation = rollback ? sut.RollbackAsync([key]) : sut.PostAsync([key]);
            await Task.Delay(500);
            waited = !operation.IsCompleted;
        }
        finally { release.TrySetResult(); }
        var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        Assert.NotNull(operation);
        var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(waited, $"Purchase credit must wait for month-end close. Success: {result.Succeeded}; error: {result.ErrorMessage}");
        Assert.False(result.Succeeded);
        Assert.Contains("closed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        async Task AssertStateAsync(bool posted)
        {
            await using var verify = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await verify.PoInvoices.SingleAsync(i => i.DocNo == credit.DocNo)).Status);
            Assert.Equal(posted ? 30m : 40m, (await verify.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Equal(PoInvoiceStatuses.Posted, (await verify.PoInvoices.SingleAsync(i => i.DocNo == invoice.DocNo)).Status);
            Assert.Empty(await verify.StockPostings.ToListAsync());
        }
        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var value = (await sut.GetAsync(credit.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = value.DocNo, RowVersion = value.RowVersion };
        }
        await AssertStateAsync(rollback);
        var list = await close.ListAsync();
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == new DateTime(2026, 9, 1));
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify purchase credit" });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        if (!rollback)
        {
            var posted = await sut.PostAsync([await KeyAsync()]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        await AssertStateAsync(true);
        var rolledBack = await sut.RollbackAsync([await KeyAsync()]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await AssertStateAsync(false);
        if (missingReference)
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.PoInvoiceDetails.Where(d => d.DocNo == credit.DocNo)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.ReferencedInvoiceLineNo, (short?)1));
        }
        var reposted = await sut.PostAsync([await KeyAsync()]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await AssertStateAsync(true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_legacy_invoice_credit_lock_safety_and_atomicity()
    {
        await PrepareScratchAsync();
        await ExerciseLegacyInvoiceCreditLockSafetyAsync(multiLine: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_multi_line_legacy_credit_lock_safety_and_atomicity()
    {
        await PrepareScratchAsync();
        await ExerciseLegacyInvoiceCreditLockSafetyAsync(multiLine: true);
    }

    private async Task ExerciseLegacyInvoiceCreditLockSafetyAsync(bool multiLine)
    {
        if (multiLine)
        {
            await using var db = await _factory.CreateDbContextAsync();
            await SeedPoAsync(db, ordered: 100m, recv: 100m, returned: 0m, invoiced: 0m, poNo: "PO-SECOND");
        }
        var sut = CreateSut(configuredCoordinator: true);
        var invoiceRequest = InvRequest(qty: multiLine ? 20m : 40m, price: 10m);
        if (multiLine)
        {
            var second = InvRequest(qty: 20m, price: 10m).Lines!.Single();
            second.PoNo = "PO-SECOND";
            invoiceRequest.Lines = [invoiceRequest.Lines!.Single(), second];
        }
        var invoice = await sut.SaveNewAsync(invoiceRequest);
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(invoice)])).Succeeded);
        var creditRequest = CnRequest(invoice.DocNo!, qty: multiLine ? 7m : 10m, price: 10m);
        if (multiLine)
        {
            var second = CnRequest(invoice.DocNo!, qty: 3m, price: 10m).Lines!.Single();
            second.PoNo = "PO-SECOND";
            second.ReferencedInvoiceLineNo = 2;
            creditRequest.Lines = [creditRequest.Lines!.Single(), second];
        }
        var credit = await sut.SaveNewAsync(creditRequest);
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        var sibling = await sut.SaveNewAsync(CnRequest(invoice.DocNo!, qty: 5m, price: 10m));
        Assert.True(sibling.Succeeded, sibling.ErrorMessage);

        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var document = (await sut.GetAsync(credit.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = document.DocNo, RowVersion = document.RowVersion };
        }
        async Task AssertStateAsync(bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await db.PoInvoices.SingleAsync(i => i.DocNo == credit.DocNo)).Status);
            Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(i => i.DocNo == sibling.DocNo)).Status);
            Assert.Equal(PoInvoiceStatuses.Posted, (await db.PoInvoices.SingleAsync(i => i.DocNo == invoice.DocNo)).Status);
            Assert.Equal(multiLine ? (posted ? 13m : 20m) : (posted ? 30m : 40m),
                (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
            if (multiLine)
                Assert.Equal(posted ? 17m : 20m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-SECOND")).InvoicedQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
        }
        async Task<PoInvoiceOperationResult> ChangeAsync(bool posting) => posting
            ? await sut.PostAsync([await KeyAsync()]) : await sut.RollbackAsync([await KeyAsync()]);

        foreach (var posting in new[] { true, false })
        {
            await AssertStateAsync(!posting);
            var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observedLock = new Mock<IBranchStockTransactionLock>();
            observedLock.Setup(x => x.AcquireAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (AppDbContext db, string company, string branch, CancellationToken ct) =>
                {
                    requested.TrySetResult();
                    await new BranchStockTransactionLock().AcquireAsync(db, company, branch, ct);
                });
            var observedSut = CreateSut(configuredCoordinator: true, branchLockOverride: observedLock.Object);
            var key = await KeyAsync();
            await using (var holder = await _factory.CreateDbContextAsync())
            await using (var transaction = await holder.Database.BeginTransactionAsync())
            {
                await new BranchStockTransactionLock().AcquireAsync(holder, "DEMO", "HQ");
                var waiting = posting ? observedSut.PostAsync([key]) : observedSut.RollbackAsync([key]);
                try
                {
                    await requested.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    Assert.False(waiting.IsCompleted);
                    await using var probe = await _factory.CreateDbContextAsync();
                    await using var probeTransaction = await probe.Database.BeginTransactionAsync();
                    await using var command = probe.Database.GetDbConnection().CreateCommand();
                    command.Transaction = probe.Database.CurrentTransaction!.GetDbTransaction();
                    foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", invoice.DocNo!), ("@credit", credit.DocNo!) })
                    {
                        var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
                    }
                    foreach (var sql in new[]
                    {
                        "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@credit",
                        "SELECT Line FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@credit",
                        "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@invoice",
                        "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo='PO-TEST' AND PORelNo=0"
                    }.Concat(multiLine ? new[] { "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo='PO-SECOND' AND PORelNo=0" } : Array.Empty<string>()))
                    {
                        command.CommandText = sql;
                        Assert.NotNull(await command.ExecuteScalarAsync());
                    }
                    await probeTransaction.RollbackAsync();
                }
                finally { await transaction.RollbackAsync(); }
                var result = await waiting.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(result.Succeeded, result.ErrorMessage);
            }
            await AssertStateAsync(posting);
            var restore = await ChangeAsync(!posting);
            Assert.True(restore.Succeeded, restore.ErrorMessage);
            await AssertStateAsync(!posting);

            async Task AssertBusyAsync(string source)
            {
                var currentKey = await KeyAsync();
                await using var holder = await _factory.CreateDbContextAsync();
                await using var transaction = await holder.Database.BeginTransactionAsync();
                await using var command = holder.Database.GetDbConnection().CreateCommand();
                command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
                command.CommandText = source switch
                {
                    "credit" => "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@credit",
                    "credit-detail" => "SELECT Line FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@credit",
                    "invoice" => "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@invoice",
                    "invoice-detail" => "SELECT Line FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@invoice",
                    "order" => "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo='PO-TEST' AND PORelNo=0",
                    "order-detail" => "SELECT Line FROM dbo.PODetail WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo='PO-TEST' AND PORelNo=0",
                    "second-order" => "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo='PO-SECOND' AND PORelNo=0",
                    "second-order-detail" => "SELECT Line FROM dbo.PODetail WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo='PO-SECOND' AND PORelNo=0",
                    "credit-range" => "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, INDEX(IX_POInvoice_Company_Branch_InvNo)) WHERE CompanyCode=@company AND BranchCode=@branch AND InvNo=@invoice",
                    "sibling-detail" => "SELECT Line FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@sibling",
                    "vendor-item" => "SELECT ID FROM dbo.POVendorByItem WITH (UPDLOCK, HOLDLOCK, INDEX(IX_POVendorByItem_Company_ICode_Vendor)) WHERE CompanyCode=@company AND ICode='A100' AND Vendor='SUP01'",
                    "epoch-range" => "SELECT Id FROM dbo.StockLedgerEpoch WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_StockLedgerEpoch_ActiveBranch)) WHERE CompanyCode=@company AND BranchCode=@branch AND Status=N'ACTIVE'",
                    _ => throw new ArgumentOutOfRangeException(nameof(source))
                };
                foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", invoice.DocNo!), ("@credit", credit.DocNo!), ("@sibling", sibling.DocNo!) })
                {
                    var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
                }
                var found = await command.ExecuteScalarAsync();
                if (source != "epoch-range") Assert.NotNull(found);
                var operation = posting ? sut.PostAsync([currentKey]) : sut.RollbackAsync([currentKey]);
                var returned = false;
                try { returned = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
                finally { await transaction.RollbackAsync(); }
                var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(returned, $"A busy {source} must be refused without waiting.");
                Assert.False(result.Succeeded);
                Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
                await AssertStateAsync(!posting);
            }
            foreach (var source in new[] { "credit", "credit-detail", "invoice", "invoice-detail", "order", "order-detail", "credit-range", "sibling-detail", "epoch-range" })
                await AssertBusyAsync(source);
            if (multiLine)
            {
                await AssertBusyAsync("second-order");
                await AssertBusyAsync("second-order-detail");
            }
            if (posting) await AssertBusyAsync("vendor-item");

            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var resume = new ManualResetEventSlim())
            {
                Action hook = () =>
                {
                    reached.TrySetResult();
                    if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The purchase credit test was not released.");
                };
                if (posting) sut.TestHookAfterSingleLinePostPreflight = hook;
                else sut.TestHookAfterSingleLineRollbackPreflight = hook;
                var stale = Task.Run(() => ChangeAsync(posting));
                try
                {
                    await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    await using var db = await _factory.CreateDbContextAsync();
                    Assert.Equal(1, await db.PoInvoiceDetails.Where(d => d.DocNo == credit.DocNo && d.Line == (multiLine ? 2 : 1))
                        .ExecuteUpdateAsync(u => u.SetProperty(d => d.PoNo, "PO-CHANGED")));
                }
                finally { resume.Set(); }
                try
                {
                    var result = await stale.WaitAsync(TimeSpan.FromSeconds(30));
                    Assert.False(result.Succeeded);
                    Assert.Contains("changed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
                }
                finally
                {
                    sut.TestHookAfterSingleLinePostPreflight = null;
                    sut.TestHookAfterSingleLineRollbackPreflight = null;
                    await using var db = await _factory.CreateDbContextAsync();
                    var originalPo = multiLine ? "PO-SECOND" : "PO-TEST";
                    await db.PoInvoiceDetails.Where(d => d.DocNo == credit.DocNo && d.Line == (multiLine ? 2 : 1))
                        .ExecuteUpdateAsync(u => u.SetProperty(d => d.PoNo, originalPo));
                }
            }
            await AssertStateAsync(!posting);

            if (multiLine)
            {
                var epochReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var resumeEpoch = new ManualResetEventSlim();
                Action epochHook = () =>
                {
                    epochReached.TrySetResult();
                    if (!resumeEpoch.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The credit costing-state test was not released.");
                };
                if (posting) sut.TestHookAfterSingleLinePostPreflight = epochHook;
                else sut.TestHookAfterSingleLineRollbackPreflight = epochHook;
                var staleEpoch = Task.Run(() => ChangeAsync(posting));
                try
                {
                    await epochReached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    await using var db = await _factory.CreateDbContextAsync();
                    await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
                }
                finally { resumeEpoch.Set(); }
                try
                {
                    var result = await staleEpoch.WaitAsync(TimeSpan.FromSeconds(30));
                    Assert.False(result.Succeeded);
                    Assert.Contains("changed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
                }
                finally
                {
                    sut.TestHookAfterSingleLinePostPreflight = null;
                    sut.TestHookAfterSingleLineRollbackPreflight = null;
                    await using var db = await _factory.CreateDbContextAsync();
                    await db.StockLedgerEpochs.Where(e => e.CompanyCode == "DEMO" && e.BranchCode == "HQ").ExecuteDeleteAsync();
                }
                await AssertStateAsync(!posting);
            }

            var safeDocNo = credit.DocNo!.Replace("'", "''", StringComparison.Ordinal);
            var blockedStatus = posting ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New;
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [POInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectLegacyCredit] CHECK ([DocNo] <> N'{safeDocNo}' OR [Status] <> N'{blockedStatus}')");
            try { Assert.False((await ChangeAsync(posting)).Succeeded); }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [POInvoice] DROP CONSTRAINT [TestRejectLegacyCredit]");
            }
            await AssertStateAsync(!posting);
            var duplicateKey = await KeyAsync();
            var duplicates = await Task.WhenAll(
                posting ? sut.PostAsync([duplicateKey]) : sut.RollbackAsync([duplicateKey]),
                posting ? sut.PostAsync([duplicateKey]) : sut.RollbackAsync([duplicateKey]))
                .WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(duplicates, x => x.Succeeded);
            Assert.Single(duplicates, x => !x.Succeeded);
            await AssertStateAsync(posting);
        }
        var repost = await ChangeAsync(true);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await AssertStateAsync(true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_active_purchase_invoice_does_not_hold_sources_while_waiting_for_branch()
    {
        await PrepareScratchAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
        }
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedLock = new Mock<IBranchStockTransactionLock>();
        observedLock.Setup(x => x.AcquireAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (AppDbContext db, string company, string branch, CancellationToken ct) =>
            {
                requested.TrySetResult();
                await new BranchStockTransactionLock().AcquireAsync(db, company, branch, ct);
            });
        var sut = CreateSut(configuredCoordinator: true, branchLockOverride: observedLock.Object);
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var sourcesAvailable = false;
        Task<PoInvoiceOperationResult>? posting = null;
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var transaction = await holder.Database.BeginTransactionAsync())
        {
            await new BranchStockTransactionLock().AcquireAsync(holder, "DEMO", "HQ");
            try
            {
                posting = sut.PostAsync([Keyed(invoice)]);
                await requested.Task.WaitAsync(TimeSpan.FromSeconds(20));
                Assert.False(posting.IsCompleted);
                await using var probe = await _factory.CreateDbContextAsync();
                await using var probeTransaction = await probe.Database.BeginTransactionAsync();
                await using var command = probe.Database.GetDbConnection().CreateCommand();
                command.Transaction = probe.Database.CurrentTransaction!.GetDbTransaction();
                command.CommandText = "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @invoice; SELECT PONo FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode = @company AND BranchCode = @branch AND PONo = 'PO-TEST' AND PORelNo = 0";
                foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", invoice.DocNo!) })
                {
                    var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
                }
                try
                {
                    await using var reader = await command.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.True(await reader.NextResultAsync());
                    Assert.True(await reader.ReadAsync());
                    sourcesAvailable = true;
                }
                catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 1222) { }
                await probeTransaction.RollbackAsync();
            }
            finally { await transaction.RollbackAsync(); }
        }
        Assert.NotNull(posting);
        var result = await posting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(result.Succeeded); // This fixture intentionally has no GR valuation evidence.
        Assert.True(sourcesAvailable, "An active-ledger invoice waiting for the branch lock must not hold its invoice or PO rows.");

        async Task AssertUnchangedAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(i => i.DocNo == invoice.DocNo)).Status);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
        }
        await AssertUnchangedAsync();

        // Force a close to win the branch lock after the invoice draft was created.
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: "DEMO", branch: "HQ", location: "MAIN", userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var closeAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeTask = Task.Run(async () =>
        {
            using var observer = BranchStockTransactionLock.Observe(_ =>
            {
                closeAcquired.TrySetResult();
                if (!releaseClose.Task.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The active purchase close test was not released.");
            });
            return await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = new DateTime(2026, 9, 1), PeriodTo = new DateTime(2026, 9, 30) });
        });
        Task<PoInvoiceOperationResult>? closeRacePost = null;
        try
        {
            await closeAcquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
            closeRacePost = sut.PostAsync([Keyed(invoice)]);
            await Task.Delay(500);
            Assert.False(closeRacePost.IsCompleted);
        }
        finally { releaseClose.TrySetResult(); }
        var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        Assert.NotNull(closeRacePost);
        var closedPost = await closeRacePost.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(closedPost.Succeeded);
        Assert.Contains("closed", closedPost.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await AssertUnchangedAsync();
        var list = await close.ListAsync();
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == new DateTime(2026, 9, 1));
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify active purchase posting" });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);

        async Task AssertBusyAsync(string source)
        {
            await using var holder = await _factory.CreateDbContextAsync();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await using var command = holder.Database.GetDbConnection().CreateCommand();
            command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = source switch
            {
                "invoice" => "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @invoice",
                "invoice-detail" => "SELECT Line FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @invoice",
                "order" => "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND PONo = 'PO-TEST' AND PORelNo = 0",
                "order-detail" => "SELECT Line FROM dbo.PODetail WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND PONo = 'PO-TEST' AND PORelNo = 0",
                "vendor-item" => "SELECT ID FROM dbo.POVendorByItem WITH (UPDLOCK, HOLDLOCK, INDEX(IX_POVendorByItem_Company_ICode_Vendor)) WHERE CompanyCode = @company AND ICode = 'A100' AND Vendor = 'SUP01'",
                "epoch" => "SELECT Id FROM dbo.StockLedgerEpoch WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_StockLedgerEpoch_ActiveBranch)) WHERE CompanyCode = @company AND BranchCode = @branch AND Status = N'ACTIVE'",
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", invoice.DocNo!) })
            {
                var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
            }
            Assert.NotNull(await command.ExecuteScalarAsync());
            var operation = sut.PostAsync([Keyed(invoice)]);
            var returnedWhileLocked = false;
            try { returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
            finally { await transaction.RollbackAsync(); }
            var busy = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returnedWhileLocked, $"The busy {source} must be refused without waiting.");
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await AssertUnchangedAsync();
        }
        foreach (var source in new[] { "invoice", "invoice-detail", "order", "order-detail", "vendor-item", "epoch" })
            await AssertBusyAsync(source);

        // Replacing the active epoch while the invoice waits invalidates its plan.
        var planned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var resume = new ManualResetEventSlim())
        {
            sut.TestHookAfterSingleLinePostPreflight = () =>
            {
                planned.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The active purchase epoch test was not released.");
            };
            var stale = Task.Run(() => sut.PostAsync([Keyed(invoice)]));
            try
            {
                await planned.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                await db.StockLedgerEpochs.Where(e => e.CompanyCode == "DEMO" && e.BranchCode == "HQ" && e.Status == "ACTIVE")
                    .ExecuteUpdateAsync(u => u.SetProperty(e => e.Status, "RETIRED"));
                await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            }
            finally { resume.Set(); }
            try
            {
                var staleResult = await stale.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(staleResult.Succeeded);
                Assert.Contains("changed", staleResult.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            }
            finally { sut.TestHookAfterSingleLinePostPreflight = null; }
        }
        await AssertUnchangedAsync();
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_legacy_purchase_invoice_post_waits_for_period_close()
    {
        await PrepareScratchAsync();
        await ExerciseSingleLinePurchaseInvoicePostCloseRaceAsync(configuredCoordinator: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_legacy_purchase_invoice_post_without_coordinator_waits_for_period_close()
    {
        await PrepareScratchAsync();
        await ExerciseSingleLinePurchaseInvoicePostCloseRaceAsync(configuredCoordinator: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_multi_line_purchase_invoice_post_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseMultiLinePurchaseInvoiceCloseRaceAsync(rollback: false, configuredCoordinator: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_multi_line_purchase_invoice_rollback_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseMultiLinePurchaseInvoiceCloseRaceAsync(rollback: true, configuredCoordinator: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_configured_multi_line_purchase_invoice_post_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseMultiLinePurchaseInvoiceCloseRaceAsync(rollback: false, configuredCoordinator: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_configured_multi_line_purchase_invoice_rollback_waits_for_close()
    {
        await PrepareScratchAsync();
        await ExerciseMultiLinePurchaseInvoiceCloseRaceAsync(rollback: true, configuredCoordinator: true);
    }

    private async Task ExerciseMultiLinePurchaseInvoiceCloseRaceAsync(bool rollback, bool configuredCoordinator)
    {
        await using (var db = await _factory.CreateDbContextAsync())
            await SeedPoAsync(db, ordered: 100m, recv: 100m, returned: 0m, invoiced: 0m, poNo: "PO-SECOND");
        var sut = CreateSut(configuredCoordinator: configuredCoordinator);
        var request = InvRequest(qty: 20m, price: 10m);
        var second = InvRequest(qty: 20m, price: 10m).Lines!.Single();
        second.PoNo = "PO-SECOND";
        request.Lines = [request.Lines!.Single(), second];
        var invoice = await sut.SaveNewAsync(request);
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        if (rollback)
        {
            var posted = await sut.PostAsync([Keyed(invoice)]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var current = (await sut.GetAsync(invoice.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
        }
        async Task AssertStateAsync(bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await db.PoInvoices.SingleAsync(x => x.DocNo == invoice.DocNo)).Status);
            Assert.Equal(posted ? 20m : 0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Equal(posted ? 20m : 0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-SECOND")).InvoicedQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: "DEMO", branch: "HQ", location: "MAIN", userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeTask = Task.Run(async () =>
        {
            using var observer = BranchStockTransactionLock.Observe(_ =>
            {
                acquired.TrySetResult();
                if (!release.Task.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The invoice close test was not released.");
            });
            return await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = new DateTime(2026, 9, 1), PeriodTo = new DateTime(2026, 9, 30) });
        });
        Task<PoInvoiceOperationResult>? operation = null;
        var waited = false;
        try
        {
            await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var key = await KeyAsync();
            operation = rollback ? sut.RollbackAsync([key]) : sut.PostAsync([key]);
            await Task.Delay(500);
            waited = !operation.IsCompleted;
        }
        finally { release.TrySetResult(); }
        var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        Assert.NotNull(operation);
        var blocked = await operation.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(waited, $"Multi-line invoice must wait for close. Success: {blocked.Succeeded}; error: {blocked.ErrorMessage}");
        Assert.False(blocked.Succeeded);
        Assert.Contains("closed", blocked.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await AssertStateAsync(rollback);
        var list = await close.ListAsync();
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == new DateTime(2026, 9, 1));
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify purchase invoice" });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        if (!rollback)
        {
            var posted = await sut.PostAsync([await KeyAsync()]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        await AssertStateAsync(true);
        var rolledBack = await sut.RollbackAsync([await KeyAsync()]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await AssertStateAsync(false);
        var reposted = await sut.PostAsync([await KeyAsync()]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await AssertStateAsync(true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_multi_line_purchase_invoice_lock_safety_and_atomicity()
    {
        await PrepareScratchAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await SeedPoAsync(db, ordered: 100m, recv: 100m, returned: 0m, invoiced: 0m, poNo: "PO-SECOND");
        var sut = CreateSut(configuredCoordinator: true);
        var request = InvRequest(qty: 20m, price: 10m);
        var second = InvRequest(qty: 20m, price: 10m).Lines!.Single();
        second.PoNo = "PO-SECOND";
        request.Lines = [request.Lines!.Single(), second];
        var invoice = await sut.SaveNewAsync(request);
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);

        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var current = (await sut.GetAsync(invoice.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
        }
        async Task AssertStateAsync(bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await db.PoInvoices.SingleAsync(x => x.DocNo == invoice.DocNo)).Status);
            Assert.Equal(posted ? 20m : 0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Equal(posted ? 20m : 0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-SECOND")).InvoicedQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
        }
        async Task<PoInvoiceOperationResult> ChangeAsync(bool posting) => posting
            ? await sut.PostAsync([await KeyAsync()]) : await sut.RollbackAsync([await KeyAsync()]);

        foreach (var posting in new[] { true, false })
        {
            await AssertStateAsync(!posting);
            var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observedLock = new Mock<IBranchStockTransactionLock>();
            observedLock.Setup(x => x.AcquireAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (AppDbContext db, string company, string branch, CancellationToken ct) =>
                {
                    requested.TrySetResult();
                    await new BranchStockTransactionLock().AcquireAsync(db, company, branch, ct);
                });
            var observedSut = CreateSut(configuredCoordinator: true, branchLockOverride: observedLock.Object);
            var key = await KeyAsync();
            await using (var holder = await _factory.CreateDbContextAsync())
            await using (var transaction = await holder.Database.BeginTransactionAsync())
            {
                await new BranchStockTransactionLock().AcquireAsync(holder, "DEMO", "HQ");
                var waiting = posting ? observedSut.PostAsync([key]) : observedSut.RollbackAsync([key]);
                try
                {
                    await requested.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    Assert.False(waiting.IsCompleted);
                    await using var probe = await _factory.CreateDbContextAsync();
                    await using var probeTransaction = await probe.Database.BeginTransactionAsync();
                    await using var command = probe.Database.GetDbConnection().CreateCommand();
                    command.Transaction = probe.Database.CurrentTransaction!.GetDbTransaction();
                    foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", invoice.DocNo!) })
                    {
                        var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
                    }
                    foreach (var sql in new[]
                    {
                        "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@invoice",
                        "SELECT Line FROM dbo.POInvoiceDetail WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@invoice",
                        "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo='PO-TEST' AND PORelNo=0",
                        "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo='PO-SECOND' AND PORelNo=0"
                    })
                    {
                        command.CommandText = sql;
                        Assert.NotNull(await command.ExecuteScalarAsync());
                    }
                    await probeTransaction.RollbackAsync();
                }
                finally { await transaction.RollbackAsync(); }
                var result = await waiting.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(result.Succeeded, result.ErrorMessage);
            }
            await AssertStateAsync(posting);
            var restore = await ChangeAsync(!posting);
            Assert.True(restore.Succeeded, restore.ErrorMessage);
            await AssertStateAsync(!posting);

            async Task AssertBusyAsync(string source)
            {
                var currentKey = await KeyAsync();
                await using var holder = await _factory.CreateDbContextAsync();
                await using var transaction = await holder.Database.BeginTransactionAsync();
                await using var command = holder.Database.GetDbConnection().CreateCommand();
                command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
                command.CommandText = source switch
                {
                    "invoice" => "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK,HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@invoice",
                    "invoice-detail" => "SELECT Line FROM dbo.POInvoiceDetail WITH (UPDLOCK,HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@invoice",
                    "order" => "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK,HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo='PO-TEST' AND PORelNo=0",
                    "order-detail" => "SELECT Line FROM dbo.PODetail WITH (UPDLOCK,HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo='PO-TEST' AND PORelNo=0",
                    "second-order" => "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK,HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo='PO-SECOND' AND PORelNo=0",
                    "second-order-detail" => "SELECT Line FROM dbo.PODetail WITH (UPDLOCK,HOLDLOCK) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo='PO-SECOND' AND PORelNo=0",
                    "invoice-reference" => "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK,HOLDLOCK,INDEX(IX_POInvoice_Company_Branch_InvNo)) WHERE CompanyCode=@company AND BranchCode=@branch AND InvNo=@invoice",
                    "credit-reference" => "SELECT DocNo FROM dbo.PoCdn WITH (UPDLOCK,HOLDLOCK,INDEX(IX_PoCdn_Company_Branch_InvNo)) WHERE CompanyCode=@company AND BranchCode=@branch AND InvNo=@invoice",
                    "vendor-item" => "SELECT ID FROM dbo.POVendorByItem WITH (UPDLOCK,HOLDLOCK,INDEX(IX_POVendorByItem_Company_ICode_Vendor)) WHERE CompanyCode=@company AND ICode='A100' AND Vendor='SUP01'",
                    "epoch-range" => "SELECT Id FROM dbo.StockLedgerEpoch WITH (UPDLOCK,HOLDLOCK,INDEX(UQ_StockLedgerEpoch_ActiveBranch)) WHERE CompanyCode=@company AND BranchCode=@branch AND Status=N'ACTIVE'",
                    _ => throw new ArgumentOutOfRangeException(nameof(source))
                };
                foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", invoice.DocNo!) })
                {
                    var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
                }
                var found = await command.ExecuteScalarAsync();
                if (source is not ("epoch-range" or "invoice-reference" or "credit-reference")) Assert.NotNull(found);
                var operation = posting ? sut.PostAsync([currentKey]) : sut.RollbackAsync([currentKey]);
                var returned = false;
                try { returned = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
                finally { await transaction.RollbackAsync(); }
                var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(returned, $"A busy {source} must be refused without waiting.");
                Assert.False(result.Succeeded);
                Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
                await AssertStateAsync(!posting);
            }
            foreach (var source in new[] { "invoice", "invoice-detail", "order", "order-detail", "second-order", "second-order-detail", "epoch-range" })
                await AssertBusyAsync(source);
            if (posting) await AssertBusyAsync("vendor-item");
            else
            {
                await AssertBusyAsync("invoice-reference");
                await AssertBusyAsync("credit-reference");
            }

            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var resume = new ManualResetEventSlim())
            {
                Action hook = () =>
                {
                    reached.TrySetResult();
                    if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The invoice source test was not released.");
                };
                if (posting) sut.TestHookAfterSingleLinePostPreflight = hook;
                else sut.TestHookAfterSingleLineRollbackPreflight = hook;
                var stale = Task.Run(() => ChangeAsync(posting));
                try
                {
                    await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    await using var db = await _factory.CreateDbContextAsync();
                    Assert.Equal(1, await db.PoInvoiceDetails.Where(d => d.DocNo == invoice.DocNo && d.Line == 2)
                        .ExecuteUpdateAsync(u => u.SetProperty(d => d.PoNo, "PO-CHANGED")));
                }
                finally { resume.Set(); }
                try
                {
                    var result = await stale.WaitAsync(TimeSpan.FromSeconds(30));
                    Assert.False(result.Succeeded);
                    Assert.Contains("changed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
                }
                finally
                {
                    sut.TestHookAfterSingleLinePostPreflight = null;
                    sut.TestHookAfterSingleLineRollbackPreflight = null;
                    await using var db = await _factory.CreateDbContextAsync();
                    await db.PoInvoiceDetails.Where(d => d.DocNo == invoice.DocNo && d.Line == 2)
                        .ExecuteUpdateAsync(u => u.SetProperty(d => d.PoNo, "PO-SECOND"));
                }
            }
            await AssertStateAsync(!posting);
            var epochReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var resume = new ManualResetEventSlim())
            {
                Action hook = () =>
                {
                    epochReached.TrySetResult();
                    if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The invoice costing-state test was not released.");
                };
                if (posting) sut.TestHookAfterSingleLinePostPreflight = hook;
                else sut.TestHookAfterSingleLineRollbackPreflight = hook;
                var stale = Task.Run(() => ChangeAsync(posting));
                try
                {
                    await epochReached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    await using var db = await _factory.CreateDbContextAsync();
                    await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
                }
                finally { resume.Set(); }
                try
                {
                    var result = await stale.WaitAsync(TimeSpan.FromSeconds(30));
                    Assert.False(result.Succeeded);
                    Assert.Contains("changed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
                }
                finally
                {
                    sut.TestHookAfterSingleLinePostPreflight = null;
                    sut.TestHookAfterSingleLineRollbackPreflight = null;
                    await using var db = await _factory.CreateDbContextAsync();
                    await db.StockLedgerEpochs.Where(e => e.CompanyCode == "DEMO" && e.BranchCode == "HQ").ExecuteDeleteAsync();
                }
            }
            await AssertStateAsync(!posting);
            var safeDocNo = invoice.DocNo!.Replace("'", "''", StringComparison.Ordinal);
            var blockedStatus = posting ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New;
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [POInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectMultiInvoice] CHECK ([DocNo] <> N'{safeDocNo}' OR [Status] <> N'{blockedStatus}')");
            try { Assert.False((await ChangeAsync(posting)).Succeeded); }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [POInvoice] DROP CONSTRAINT [TestRejectMultiInvoice]");
            }
            await AssertStateAsync(!posting);
            var duplicateKey = await KeyAsync();
            var duplicates = await Task.WhenAll(
                posting ? sut.PostAsync([duplicateKey]) : sut.RollbackAsync([duplicateKey]),
                posting ? sut.PostAsync([duplicateKey]) : sut.RollbackAsync([duplicateKey]))
                .WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(duplicates, x => x.Succeeded);
            Assert.Single(duplicates, x => !x.Succeeded);
            await AssertStateAsync(posting);
        }
    }

    private async Task ExerciseSingleLinePurchaseInvoicePostCloseRaceAsync(bool configuredCoordinator)
    {
        var sut = CreateSut(configuredCoordinator: configuredCoordinator);
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: "DEMO", branch: "HQ", location: "MAIN", userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeTask = Task.Run(async () =>
        {
            using var observe = BranchStockTransactionLock.Observe(_ =>
            {
                acquired.TrySetResult();
                if (!release.Task.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The purchase posting close test was not released.");
            });
            return await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = new DateTime(2026, 9, 1), PeriodTo = new DateTime(2026, 9, 30) });
        });
        Task<PoInvoiceOperationResult>? posting = null;
        var waited = false;
        try
        {
            await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
            posting = sut.PostAsync([Keyed(invoice)]);
            await Task.Delay(500);
            waited = !posting.IsCompleted;
        }
        finally { release.TrySetResult(); }
        var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        Assert.NotNull(posting);
        var result = await posting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(waited, $"Purchase posting must wait for month-end close. Success: {result.Succeeded}; error: {result.ErrorMessage}");
        Assert.False(result.Succeeded);
        Assert.Contains("closed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        async Task AssertStateAsync(bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await db.PoInvoices.SingleAsync(i => i.DocNo == invoice.DocNo)).Status);
            Assert.Equal(posted ? 40m : 0m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
        }
        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var document = (await sut.GetAsync(invoice.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = document.DocNo, RowVersion = document.RowVersion };
        }
        await AssertStateAsync(false);
        var list = await close.ListAsync();
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == new DateTime(2026, 9, 1));
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify purchase posting" });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);

        // Posting waiting on the branch lock must not already hold the invoice or PO.
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var transaction = await holder.Database.BeginTransactionAsync())
        {
            await new BranchStockTransactionLock().AcquireAsync(holder, "DEMO", "HQ");
            var waiting = sut.PostAsync([await KeyAsync()]);
            var waitedForBranch = false;
            try
            {
                await Task.Delay(500);
                waitedForBranch = !waiting.IsCompleted;
                await using var probe = await _factory.CreateDbContextAsync();
                await using var probeTransaction = await probe.Database.BeginTransactionAsync();
                await using var command = probe.Database.GetDbConnection().CreateCommand();
                command.Transaction = probe.Database.CurrentTransaction!.GetDbTransaction();
                command.CommandText = "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @invoice; SELECT PONo FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode = @company AND BranchCode = @branch AND PONo = 'PO-TEST' AND PORelNo = 0";
                foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", invoice.DocNo!) })
                {
                    var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
                }
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(await reader.NextResultAsync());
                Assert.True(await reader.ReadAsync());
                await reader.DisposeAsync();
                await probeTransaction.RollbackAsync();
            }
            finally { await transaction.RollbackAsync(); }
            var branchResult = await waiting.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(waitedForBranch);
            Assert.True(branchResult.Succeeded, branchResult.ErrorMessage);
        }
        await AssertStateAsync(true);
        var rolledBack = await sut.RollbackAsync([await KeyAsync()]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await AssertStateAsync(false);

        async Task AssertBusyAsync(string source)
        {
            var key = await KeyAsync();
            await using var holder = await _factory.CreateDbContextAsync();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await using var command = holder.Database.GetDbConnection().CreateCommand();
            command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = source switch
            {
                "invoice" => "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @invoice",
                "invoice-detail" => "SELECT Line FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @invoice",
                "order" => "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND PONo = 'PO-TEST' AND PORelNo = 0",
                "order-detail" => "SELECT Line FROM dbo.PODetail WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND PONo = 'PO-TEST' AND PORelNo = 0",
                "vendor-item" => "SELECT ID FROM dbo.POVendorByItem WITH (UPDLOCK, HOLDLOCK, INDEX(IX_POVendorByItem_Company_ICode_Vendor)) WHERE CompanyCode = @company AND ICode = 'A100' AND Vendor = 'SUP01'",
                "epoch-range" => "SELECT Id FROM dbo.StockLedgerEpoch WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_StockLedgerEpoch_ActiveBranch)) WHERE CompanyCode = @company AND BranchCode = @branch AND Status = N'ACTIVE'",
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", invoice.DocNo!) })
            {
                var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
            }
            var found = await command.ExecuteScalarAsync();
            if (source != "epoch-range") Assert.NotNull(found);
            var operation = sut.PostAsync([key]);
            var returnedWhileLocked = false;
            try { returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
            finally { await transaction.RollbackAsync(); }
            var busy = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returnedWhileLocked, $"The busy {source} must be refused without waiting.");
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await AssertStateAsync(false);
        }
        foreach (var source in new[] { "invoice", "invoice-detail", "order", "order-detail", "vendor-item", "epoch-range" })
            await AssertBusyAsync(source);

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var resume = new ManualResetEventSlim())
        {
            sut.TestHookAfterSingleLinePostPreflight = () =>
            {
                reached.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The purchase posting source-change test was not released.");
            };
            var key = await KeyAsync();
            var stale = Task.Run(() => sut.PostAsync([key]));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await db.PoInvoiceDetails.Where(d => d.DocNo == invoice.DocNo)
                    .ExecuteUpdateAsync(u => u.SetProperty(d => d.PoNo, "PO-CHANGED")));
            }
            finally { resume.Set(); }
            try
            {
                var staleResult = await stale.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(staleResult.Succeeded);
                Assert.Contains("changed", staleResult.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                sut.TestHookAfterSingleLinePostPreflight = null;
                await using var db = await _factory.CreateDbContextAsync();
                await db.PoInvoiceDetails.Where(d => d.DocNo == invoice.DocNo)
                    .ExecuteUpdateAsync(u => u.SetProperty(d => d.PoNo, "PO-TEST"));
            }
        }
        await AssertStateAsync(false);
        var epochReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var epochResume = new ManualResetEventSlim())
        {
            sut.TestHookAfterSingleLinePostPreflight = () =>
            {
                epochReached.TrySetResult();
                if (!epochResume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The purchase costing-state test was not released.");
            };
            var key = await KeyAsync();
            var stale = Task.Run(() => sut.PostAsync([key]));
            try
            {
                await epochReached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                db.StockLedgerEpochs.Add(new ErpWeb.Model.Entities.StockLedger.StockLedgerEpoch
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = new DateTime(2026, 1, 1),
                    Status = "ACTIVE", MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('a', 64)
                });
                await db.SaveChangesAsync();
            }
            finally { epochResume.Set(); }
            try
            {
                var staleResult = await stale.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(staleResult.Succeeded);
                Assert.Contains("changed", staleResult.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                sut.TestHookAfterSingleLinePostPreflight = null;
                await using var db = await _factory.CreateDbContextAsync();
                await db.StockLedgerEpochs.Where(e => e.CompanyCode == "DEMO" && e.BranchCode == "HQ").ExecuteDeleteAsync();
            }
        }
        await AssertStateAsync(false);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE [POInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectPurchasePost] CHECK ([Status] <> N'POSTED')");
        try
        {
            var failed = await sut.PostAsync([await KeyAsync()]);
            Assert.False(failed.Succeeded);
        }
        finally
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE [POInvoice] DROP CONSTRAINT [TestRejectPurchasePost]");
        }
        await AssertStateAsync(false);
        var duplicateKey = await KeyAsync();
        var duplicates = await Task.WhenAll(sut.PostAsync([duplicateKey]), sut.PostAsync([duplicateKey])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(duplicates, x => x.Succeeded);
        Assert.Single(duplicates, x => !x.Succeeded);
        await AssertStateAsync(true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_legacy_purchase_invoice_rollback_waits_for_period_close()
    {
        await PrepareScratchAsync();
        await ExerciseSingleLinePurchaseInvoiceCloseRaceAsync(configuredCoordinator: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_legacy_purchase_invoice_without_coordinator_waits_for_period_close()
    {
        await PrepareScratchAsync();
        await ExerciseSingleLinePurchaseInvoiceCloseRaceAsync(configuredCoordinator: false);
    }

    private async Task ExerciseSingleLinePurchaseInvoiceCloseRaceAsync(bool configuredCoordinator)
    {
        var sut = CreateSut(configuredCoordinator: configuredCoordinator);
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var posted = await sut.PostAsync([Keyed(invoice)]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var current = (await sut.GetAsync(invoice.DocNo!)).Document!;
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: "DEMO", branch: "HQ", location: "MAIN", userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeTask = Task.Run(async () =>
        {
            using var observe = BranchStockTransactionLock.Observe(_ =>
            {
                acquired.TrySetResult();
                if (!release.Task.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The purchase close test was not released.");
            });
            return await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = new DateTime(2026, 9, 1), PeriodTo = new DateTime(2026, 9, 30) });
        });
        Task<PoInvoiceOperationResult>? rollback = null;
        var waited = false;
        try
        {
            await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
            rollback = sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion }]);
            await Task.Delay(500);
            waited = !rollback.IsCompleted;
        }
        finally { release.TrySetResult(); }
        var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        Assert.NotNull(rollback);
        var result = await rollback.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(waited, $"Purchase rollback must wait for month-end close. Success: {result.Succeeded}; error: {result.ErrorMessage}");
        Assert.False(result.Succeeded);
        Assert.Contains("closed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        async Task AssertStateAsync(bool isPosted)
        {
            await using var verify = await _factory.CreateDbContextAsync();
            Assert.Equal(isPosted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await verify.PoInvoices.SingleAsync(i => i.DocNo == invoice.DocNo)).Status);
            Assert.Equal(isPosted ? 40m : 0m, (await verify.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Empty(await verify.StockPostings.ToListAsync());
        }
        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var document = (await sut.GetAsync(invoice.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = document.DocNo, RowVersion = document.RowVersion };
        }
        await AssertStateAsync(true);
        var list = await close.ListAsync();
        Assert.True(list.Succeeded, list.ErrorMessage);
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == new DateTime(2026, 9, 1));
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify purchase rollback" });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);

        // A rollback waiting for the branch lock must not hold the invoice or PO rows.
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var transaction = await holder.Database.BeginTransactionAsync())
        {
            await new BranchStockTransactionLock().AcquireAsync(holder, "DEMO", "HQ");
            var waiting = sut.RollbackAsync([await KeyAsync()]);
            var waitedForBranch = false;
            try
            {
                await Task.Delay(500);
                waitedForBranch = !waiting.IsCompleted;
                await using var probe = await _factory.CreateDbContextAsync();
                await using var probeTransaction = await probe.Database.BeginTransactionAsync();
                await using var command = probe.Database.GetDbConnection().CreateCommand();
                command.Transaction = probe.Database.CurrentTransaction!.GetDbTransaction();
                command.CommandText = "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @invoice; SELECT PONo FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode = @company AND BranchCode = @branch AND PONo = 'PO-TEST' AND PORelNo = 0";
                foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", invoice.DocNo!) })
                {
                    var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
                }
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(await reader.NextResultAsync());
                Assert.True(await reader.ReadAsync());
                await reader.DisposeAsync();
                await probeTransaction.RollbackAsync();
            }
            finally { await transaction.RollbackAsync(); }
            var branchResult = await waiting.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(waitedForBranch);
            Assert.True(branchResult.Succeeded, branchResult.ErrorMessage);
        }
        await AssertStateAsync(false);
        var reposted = await sut.PostAsync([await KeyAsync()]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await AssertStateAsync(true);

        async Task AssertBusyAsync(string source)
        {
            await using var holder = await _factory.CreateDbContextAsync();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await using var command = holder.Database.GetDbConnection().CreateCommand();
            command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = source switch
            {
                "invoice" => "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @invoice",
                "invoice-detail" => "SELECT Line FROM dbo.POInvoiceDetail WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @invoice",
                "order" => "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND PONo = 'PO-TEST' AND PORelNo = 0",
                "order-detail" => "SELECT Line FROM dbo.PODetail WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND PONo = 'PO-TEST' AND PORelNo = 0",
                "invoice-reference" => "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, INDEX(IX_POInvoice_Company_Branch_InvNo)) WHERE CompanyCode = @company AND BranchCode = @branch AND InvNo = @invoice",
                "credit-reference" => "SELECT DocNo FROM dbo.PoCdn WITH (UPDLOCK, HOLDLOCK, INDEX(IX_PoCdn_Company_Branch_InvNo)) WHERE CompanyCode = @company AND BranchCode = @branch AND InvNo = @invoice",
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", invoice.DocNo!) })
            {
                var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
            }
            var found = await command.ExecuteScalarAsync();
            if (source is "invoice" or "invoice-detail" or "order" or "order-detail") Assert.NotNull(found);
            var operation = sut.RollbackAsync([await KeyAsync()]);
            var returnedWhileLocked = false;
            try { returnedWhileLocked = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(10))) == operation; }
            finally { await transaction.RollbackAsync(); }
            var busy = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returnedWhileLocked, $"The busy {source} must be refused without waiting.");
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await AssertStateAsync(true);
        }
        await AssertBusyAsync("invoice");
        await AssertBusyAsync("invoice-detail");
        await AssertBusyAsync("order");
        await AssertBusyAsync("order-detail");
        await AssertBusyAsync("invoice-reference");
        await AssertBusyAsync("credit-reference");

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var resume = new ManualResetEventSlim())
        {
            sut.TestHookAfterSingleLineRollbackPreflight = () =>
            {
                reached.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The purchase source-change test was not released.");
            };
            var stale = Task.Run(async () => await sut.RollbackAsync([await KeyAsync()]));
            try
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var db = await _factory.CreateDbContextAsync();
                Assert.Equal(1, await db.PoInvoiceDetails.Where(d => d.DocNo == invoice.DocNo)
                    .ExecuteUpdateAsync(u => u.SetProperty(d => d.PoNo, "PO-CHANGED")));
            }
            finally { resume.Set(); }
            try
            {
                var staleResult = await stale.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(staleResult.Succeeded);
                Assert.Contains("changed", staleResult.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                sut.TestHookAfterSingleLineRollbackPreflight = null;
                await using var db = await _factory.CreateDbContextAsync();
                await db.PoInvoiceDetails.Where(d => d.DocNo == invoice.DocNo)
                    .ExecuteUpdateAsync(u => u.SetProperty(d => d.PoNo, "PO-TEST"));
            }
        }
        await AssertStateAsync(true);

        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE [POInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectPurchaseRollback] CHECK ([Status] <> N'NEW')");
        try
        {
            var failed = await sut.RollbackAsync([await KeyAsync()]);
            Assert.False(failed.Succeeded);
        }
        finally
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE [POInvoice] DROP CONSTRAINT [TestRejectPurchaseRollback]");
        }
        await AssertStateAsync(true);
        var key = await KeyAsync();
        var duplicates = await Task.WhenAll(sut.RollbackAsync([key]), sut.RollbackAsync([key])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(duplicates, x => x.Succeeded);
        Assert.Single(duplicates, x => !x.Succeeded);
        await AssertStateAsync(false);
    }

    [Fact]
    public async Task Later_period_legacy_purchase_credit_can_roll_back_without_reopening_invoice_month()
    {
        var sut = CreateSut(today: new DateTime(2026, 10, 15));
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var invoicePost = await sut.PostAsync([Keyed(invoice)]);
        Assert.True(invoicePost.Succeeded, invoicePost.ErrorMessage);
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: "DEMO", branch: "HQ", location: "MAIN", userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = new DateTime(2026, 9, 1), PeriodTo = new DateTime(2026, 9, 30) });
        Assert.True(closed.Succeeded, closed.ErrorMessage);

        var request = CnRequest(invoice.DocNo!, qty: 10m, price: 10m);
        request.DocDate = new DateTime(2026, 10, 5);
        var credit = await sut.SaveNewAsync(request);
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        var posted = await sut.PostAsync([Keyed(credit)]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var current = (await sut.GetAsync(credit.DocNo!)).Document!;
        var rolledBack = await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion }]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(40m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Equal(PoInvoiceStatuses.Posted, (await db.PoInvoices.SingleAsync(i => i.DocNo == invoice.DocNo)).Status);
            Assert.Equal(IvPeriodCloseStatuses.Closed, (await db.IvPeriodCloseHdrs.SingleAsync()).Status);
        }
        current = (await sut.GetAsync(credit.DocNo!)).Document!;
        var reposted = await sut.PostAsync([new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion }]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(30m, (await verify.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-TEST")).InvoicedQty);
        Assert.Equal(IvPeriodCloseStatuses.Closed, (await verify.IvPeriodCloseHdrs.SingleAsync()).Status);
        Assert.Empty(await verify.StockPostings.ToListAsync());
    }

    [Fact]
    public async Task Future_purchase_invoice_stays_draft_until_business_date()
    {
        var sut = CreateSut();
        var request = InvRequest(qty: 10m, price: 10m);
        request.DocDate = FixedToday.AddDays(1);

        var save = await sut.SaveNewAsync(request);
        Assert.True(save.Succeeded, save.ErrorMessage);

        var post = await sut.PostAsync([Keyed(save)]);
        Assert.False(post.Succeeded);
        Assert.Contains("business date", post.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(PoInvoiceStatuses.New,
            (await db.PoInvoices.SingleAsync(x => x.DocNo == save.DocNo)).Status);
    }

    [Fact]
    public async Task Invoice_above_net_received_rejected()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(InvRequest(qty: 101m, price: 10m));
        Assert.False(save.Succeeded);
        Assert.Contains("invoiceable", string.Join(" ", save.ValidationErrors.Values), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Purchase_invoice_draft_rejects_economically_inconsistent_currency_price(bool update)
    {
        await SeedUsdRateAsync();
        var sut = CreateSut();
        PoInvoiceOperationResult? existing = null;
        if (update)
        {
            existing = await sut.SaveNewAsync(InvRequest(qty: 10m, price: 10m));
            Assert.True(existing.Succeeded, existing.ErrorMessage);
        }
        var request = InvRequest(qty: 10m, price: 10m);
        request.Currency = "USD"; // USD 10 is MYR 40, not the PO's MYR 10.
        if (update) request.RowVersion = existing!.Document!.RowVersion;
        var result = update ? await sut.UpdateAsync(existing!.DocNo!, request) : await sut.SaveNewAsync(request);
        Assert.False(result.Succeeded);
        Assert.Contains("currency", string.Join(" ", result.ValidationErrors.Values), StringComparison.OrdinalIgnoreCase);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(update ? 1 : 0, await db.PoInvoices.CountAsync());
        if (update) Assert.Equal("MYR", (await db.PoInvoices.SingleAsync()).Currency);
        Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
    }

    [Theory]
    [InlineData("line")]
    [InlineData("header")]
    public async Task Purchase_invoice_post_rechecks_changed_order_currency_before_quantity(string changed)
    {
        await SeedUsdRateAsync();
        var sut = CreateSut();
        var draft = await sut.SaveNewAsync(InvRequest(qty: 10m, price: 10m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (changed == "line") (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).CurCode = "USD";
            else (await db.PoOrders.SingleAsync(x => x.PoNo == "PO-TEST")).CurCode = "USD";
            await db.SaveChangesAsync();
        }
        var result = await sut.PostAsync([Keyed(draft)]);
        Assert.False(result.Succeeded);
        Assert.Contains("currency", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(0m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
        Assert.Equal(PoInvoiceStatuses.New, (await verify.PoInvoices.SingleAsync(x => x.DocNo == draft.DocNo)).Status);
        Assert.Empty(await verify.StockValuationFacts.ToListAsync());
    }

    [Fact]
    public async Task Purchase_invoice_rejects_changed_currency_on_second_order_atomically()
    {
        await SeedUsdRateAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await SeedPoAsync(db, ordered: 100m, recv: 100m, returned: 0m, invoiced: 0m, poNo: "PO-SECOND");
        var sut = CreateSut();
        var request = InvRequest(qty: 10m, price: 10m);
        var second = InvRequest(qty: 10m, price: 10m).Lines!.Single();
        second.PoNo = "PO-SECOND";
        request.Lines = [request.Lines!.Single(), second];
        var draft = await sut.SaveNewAsync(request);
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-SECOND")).CurCode = "USD";
            await db.SaveChangesAsync();
        }
        Assert.False((await sut.PostAsync([Keyed(draft)])).Succeeded);
        await using var verify = await _factory.CreateDbContextAsync();
        var lines = await verify.PoOrderDetails.Where(x => x.PoNo == "PO-TEST" || x.PoNo == "PO-SECOND").ToListAsync();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, x => Assert.Equal(0m, x.InvoicedQty));
        Assert.Equal(PoInvoiceStatuses.New, (await verify.PoInvoices.SingleAsync(x => x.DocNo == draft.DocNo)).Status);
    }

    [Fact]
    public async Task Purchase_invoice_accepts_matching_foreign_line_currency_and_reposts_with_credit()
    {
        await SeedUsdRateAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // Line currency takes precedence over the MYR PO header.
            (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).CurCode = " usd ";
            await db.SaveChangesAsync();
        }
        var sut = CreateSut();
        var request = InvRequest(qty: 40m, price: 10m);
        request.Currency = "USD";
        var invoice = await sut.SaveNewAsync(request);
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        Assert.Equal(4m, invoice.Document!.CurrRate);
        Assert.True((await sut.PostAsync([Keyed(invoice)])).Succeeded);
        var creditRequest = CnRequest(invoice.DocNo!, qty: 10m, price: 10m);
        creditRequest.Currency = "";
        var credit = await sut.SaveNewAsync(creditRequest);
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        Assert.Equal("USD", credit.Document!.Currency);
        Assert.True((await sut.PostAsync([Keyed(credit)])).Succeeded);
        var postedCredit = (await sut.GetAsync(credit.DocNo!)).Document!;
        Assert.True((await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = postedCredit.DocNo, RowVersion = postedCredit.RowVersion }])).Succeeded);
        var newCredit = (await sut.GetAsync(credit.DocNo!)).Document!;
        Assert.True((await sut.PostAsync([new PoInvoiceKeyedRequest { DocNo = newCredit.DocNo, RowVersion = newCredit.RowVersion }])).Succeeded);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(30m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
    }

    [Fact]
    public async Task Purchase_invoice_uses_company_currency_for_blank_legacy_po_and_allows_rollback_after_change()
    {
        await SeedUsdRateAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync(x => x.PoNo == "PO-TEST")).CurCode = null;
            (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).CurCode = null;
            await db.SaveChangesAsync();
        }
        var sut = CreateSut();
        var wrong = InvRequest(qty: 10m, price: 10m);
        wrong.Currency = "USD";
        Assert.False((await sut.SaveNewAsync(wrong)).Succeeded);
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 10m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(invoice)])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync(x => x.PoNo == "PO-TEST")).CurCode = "USD";
            await db.SaveChangesAsync();
        }
        var posted = (await sut.GetAsync(invoice.DocNo!)).Document!;
        Assert.True((await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = posted.DocNo, RowVersion = posted.RowVersion }])).Succeeded);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(0m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
    }

    [Fact]
    public async Task Legacy_purchase_credit_requires_referenced_invoice_currency_on_save()
    {
        await SeedUsdRateAsync();
        var sut = CreateSut();
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(invoice)])).Succeeded);
        var request = CnRequest(invoice.DocNo!, qty: 10m, price: 10m);
        request.Currency = "USD";
        var credit = await sut.SaveNewAsync(request);
        Assert.False(credit.Succeeded, "A legacy credit must not use a different currency from its invoice.");
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Single(await verify.PoInvoices.ToListAsync());
        Assert.Equal(40m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
    }

    [Fact]
    public async Task Legacy_purchase_credit_rechecks_referenced_invoice_currency_on_post()
    {
        await SeedUsdRateAsync();
        var sut = CreateSut();
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(invoice)])).Succeeded);
        var credit = await sut.SaveNewAsync(CnRequest(invoice.DocNo!, qty: 10m, price: 10m));
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var source = await db.PoInvoices.SingleAsync(x => x.DocNo == invoice.DocNo);
            source.Currency = "USD";
            source.CurrRate = 4m;
            await db.SaveChangesAsync();
        }
        var result = await sut.PostAsync([Keyed(credit)]);
        Assert.False(result.Succeeded, "A changed source invoice currency must block the credit atomically.");
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(40m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
        Assert.Equal(PoInvoiceStatuses.New, (await verify.PoInvoices.SingleAsync(x => x.DocNo == credit.DocNo)).Status);
    }

    [Fact]
    public async Task Legacy_purchase_credit_defaults_to_invoice_currency_and_reposts()
    {
        await SeedUsdRateAsync();
        var sut = CreateSut();
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(invoice)])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoSuppliers.SingleAsync(x => x.SuppCode == "SUP01")).Currency = "USD";
            await db.SaveChangesAsync();
        }
        var request = CnRequest(invoice.DocNo!, qty: 10m, price: 10m);
        request.Currency = "";
        var credit = await sut.SaveNewAsync(request);
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        Assert.Equal("MYR", credit.Document!.Currency);
        Assert.True((await sut.PostAsync([Keyed(credit)])).Succeeded);
        var posted = (await sut.GetAsync(credit.DocNo!)).Document!;
        Assert.True((await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = posted.DocNo, RowVersion = posted.RowVersion }])).Succeeded);
        var rolledBack = (await sut.GetAsync(credit.DocNo!)).Document!;
        Assert.True((await sut.PostAsync([new PoInvoiceKeyedRequest { DocNo = rolledBack.DocNo, RowVersion = rolledBack.RowVersion }])).Succeeded);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(30m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
    }

    [Fact]
    public async Task Legacy_purchase_credit_with_existing_currency_mismatch_can_roll_back()
    {
        await SeedUsdRateAsync();
        var sut = CreateSut();
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(invoice)])).Succeeded);
        var credit = await sut.SaveNewAsync(CnRequest(invoice.DocNo!, qty: 10m, price: 10m));
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(credit)])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoInvoices.SingleAsync(x => x.DocNo == invoice.DocNo)).Currency = "USD";
            await db.SaveChangesAsync();
        }
        var posted = (await sut.GetAsync(credit.DocNo!)).Document!;
        Assert.True((await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = posted.DocNo, RowVersion = posted.RowVersion }])).Succeeded);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(40m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
    }

    [Theory]
    [InlineData("rate", StockCostMethods.MovingAverage, 200)]
    [InlineData("inactive", StockCostMethods.MovingAverage, 200)]
    [InlineData("deleted", StockCostMethods.MovingAverage, 200)]
    [InlineData("base", StockCostMethods.MovingAverage, 200)]
    [InlineData("rate", StockCostMethods.Standard, 40)]
    [InlineData("rate", StockCostMethods.Fifo, 200)]
    public async Task Purchase_invoice_refuses_changed_approved_exchange_rate_until_refreshed(
        string change, string method, decimal expectedValue)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            if (method == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 10m, method);
            }
            else
            {
                if (method == StockCostMethods.Fifo) await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
                else await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m, method);
            }
            db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "USD", IsActive = true });
            db.SaCurrRates.Add(new SaCurrRate
            {
                CurrCode = "USD", StartDate = FixedToday.AddDays(-1), EndDate = FixedToday.AddDays(1),
                HomeCurPerUnit = 4d, Status = true
            });
            await db.SaveChangesAsync();
            await SeedPoAsync(db, ordered: 10m, recv: 0m, returned: 0m, invoiced: 0m, poNo: "PO-USD-FX", currency: "USD", poRelNo: 1);
        }

        await PostUsdGoodsReceiptAsync("PO-USD-FX", 4m, poRelNo: 1);
        var initialValue = method == StockCostMethods.Standard ? 40m : 160m;
        var sut = CreateSut(configuredCoordinator: true);
        var draft = await sut.SaveNewAsync(InvRequest(qty: 4m, price: 10m, poNo: "PO-USD-FX", currency: "USD", poRelNo: 1));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        Assert.Equal(4m, draft.Document!.CurrRate);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var rate = await db.SaCurrRates.SingleAsync(x => x.CurrCode == "USD");
            if (change == "rate") rate.HomeCurPerUnit = 5d;
            else if (change == "inactive") rate.Status = false;
            else if (change == "deleted") db.SaCurrRates.Remove(rate);
            else (await db.Companies.SingleAsync(x => x.CompanyCode == "DEMO")).CurrencyCode = "USD";
            await db.SaveChangesAsync();
        }

        var rejected = await sut.PostAsync([Keyed(draft)]);
        Assert.False(rejected.Succeeded, "A purchase invoice must not post an out-of-date exchange rate.");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(x => x.DocNo == draft.DocNo)).Status);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-USD-FX")).InvoicedQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((4m, initialValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Empty(await db.PurchaseReceiptCostSettlements.ToListAsync());
            if (method == StockCostMethods.Fifo)
            {
                var layer = await db.StockFifoLayers.SingleAsync(x => x.ItemCode == "A100");
                Assert.Equal((4m, 160m), (layer.RemainingQty, layer.RemainingValue));
            }

            (await db.Companies.SingleAsync(x => x.CompanyCode == "DEMO")).CurrencyCode = "MYR";
            var rate = await db.SaCurrRates.SingleOrDefaultAsync(x => x.CurrCode == "USD");
            if (rate is null)
                db.SaCurrRates.Add(new SaCurrRate
                {
                    CurrCode = "USD", StartDate = FixedToday.AddDays(-1),
                    EndDate = FixedToday.AddDays(1), HomeCurPerUnit = 5d, Status = true
                });
            else { rate.HomeCurPerUnit = 5d; rate.Status = true; }
            await db.SaveChangesAsync();
        }

        var refreshReq = InvRequest(qty: 4m, price: 10m, poNo: "PO-USD-FX", currency: "USD", poRelNo: 1);
        refreshReq.RowVersion = (await sut.GetAsync(draft.DocNo!)).Document!.RowVersion;
        var refreshed = await sut.UpdateAsync(draft.DocNo!, refreshReq);
        Assert.True(refreshed.Succeeded, refreshed.ErrorMessage);
        Assert.Equal(5m, refreshed.Document!.CurrRate);

        var posted = await sut.PostAsync([Keyed(refreshed)]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(4m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-USD-FX")).InvoicedQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((4m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            if (method == StockCostMethods.Fifo)
            {
                var layer = await db.StockFifoLayers.SingleAsync(x => x.ItemCode == "A100");
                Assert.Equal((4m, 200m), (layer.RemainingQty, layer.RemainingValue));
            }
            (await db.SaCurrRates.SingleAsync(x => x.CurrCode == "USD")).HomeCurPerUnit = 6d;
            await db.SaveChangesAsync();
        }

        // Later rate change must not block rollback; reposting requires refresh.
        var postedDoc = (await sut.GetAsync(draft.DocNo!)).Document!;
        Assert.True((await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = postedDoc.DocNo, RowVersion = postedDoc.RowVersion }])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-USD-FX")).InvoicedQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((4m, initialValue), (state.OnHandBaseQty, state.InventoryValue));
        }

        var rolledBackDoc = (await sut.GetAsync(draft.DocNo!)).Document!;
        Assert.False((await sut.PostAsync([new PoInvoiceKeyedRequest { DocNo = rolledBackDoc.DocNo, RowVersion = rolledBackDoc.RowVersion }])).Succeeded);
        var refresh2 = InvRequest(qty: 4m, price: 10m, poNo: "PO-USD-FX", currency: "USD", poRelNo: 1);
        refresh2.RowVersion = rolledBackDoc.RowVersion;
        Assert.True((await sut.UpdateAsync(draft.DocNo!, refresh2)).Succeeded);
        var refreshedDoc2 = (await sut.GetAsync(draft.DocNo!)).Document!;
        Assert.True((await sut.PostAsync([new PoInvoiceKeyedRequest { DocNo = refreshedDoc2.DocNo, RowVersion = refreshedDoc2.RowVersion }])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((4m, method == StockCostMethods.Standard ? 40m : 240m), (state.OnHandBaseQty, state.InventoryValue));
        }
    }

    [Fact]
    public async Task Legacy_purchase_credit_refuses_changed_approved_exchange_rate_until_refreshed()
    {
        await SeedUsdRateAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await SeedPoAsync(db, ordered: 100m, recv: 100m, returned: 0m, invoiced: 0m, poNo: "PO-USD-CN", currency: "USD");
        var sut = CreateSut();
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m, poNo: "PO-USD-CN", currency: "USD"));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(invoice)])).Succeeded);
        var creditReq = CnRequest(invoice.DocNo!, qty: 10m, price: 10m, poNo: "PO-USD-CN", currency: "USD");
        var credit = await sut.SaveNewAsync(creditReq);
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        Assert.Equal(4m, credit.Document!.CurrRate);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.SaCurrRates.SingleAsync(x => x.CurrCode == "USD")).HomeCurPerUnit = 5d;
            await db.SaveChangesAsync();
        }

        var rejected = await sut.PostAsync([Keyed(credit)]);
        Assert.False(rejected.Succeeded, "A legacy purchase credit must not post an out-of-date exchange rate.");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(x => x.DocNo == credit.DocNo)).Status);
            Assert.Equal(40m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-USD-CN")).InvoicedQty);
        }

        var refreshCredit = CnRequest(invoice.DocNo!, qty: 10m, price: 10m, poNo: "PO-USD-CN", currency: "USD");
        refreshCredit.RowVersion = (await sut.GetAsync(credit.DocNo!)).Document!.RowVersion;
        var refreshed = await sut.UpdateAsync(credit.DocNo!, refreshCredit);
        Assert.True(refreshed.Succeeded, refreshed.ErrorMessage);
        Assert.Equal(5m, refreshed.Document!.CurrRate);
        Assert.True((await sut.PostAsync([Keyed(refreshed)])).Succeeded);

        // Later rate change still allows rollback.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.SaCurrRates.SingleAsync(x => x.CurrCode == "USD")).HomeCurPerUnit = 6d;
            await db.SaveChangesAsync();
        }
        var postedCredit = (await sut.GetAsync(credit.DocNo!)).Document!;
        Assert.True((await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = postedCredit.DocNo, RowVersion = postedCredit.RowVersion }])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(40m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-USD-CN")).InvoicedQty);
    }

    [Theory]
    [InlineData("invoice")]
    [InlineData("cdn")]
    [InlineData("vr")]
    public async Task Purchase_order_refuses_delete_cancel_supplier_change_line_mutation_and_reuse_for_downstream_references(string referenceKind)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PoSuppliers.Add(new PoSupplier
            {
                CompanyCode = "DEMO", BranchCode = "HQ", SuppCode = "SUP02",
                SuppName = "Beta Supplier", Currency = "MYR", GlCode = "AP002",
                Country = "MY", IsActive = true, RowVersion = Guid.NewGuid().ToByteArray()
            });
            await db.SaveChangesAsync();
        }

        var poService = CreatePoOrderSut();
        var created = await poService.SaveNewAsync(TwoLineOrderRequest());
        Assert.True(created.Succeeded, created.ErrorMessage);
        var poNo = created.PoNo!;

        await SeedDownstreamPoReferenceAsync(poNo, poRelNo: 1, poLineNo: 2, referenceKind);

        var current = (await poService.GetAsync(poNo)).Document!;

        // 1. Delete PO must be refused.
        var deleted = await poService.DeleteAsync(new PoOrderKeyedRequest { PoNo = poNo, RowVersion = current.RowVersion });
        Assert.False(deleted.Succeeded, $"PO delete must be refused when a {referenceKind} references it.");

        // 2. Cancel PO must be refused.
        var cancelled = await poService.CancelAsync(new PoOrderKeyedRequest { PoNo = poNo, RowVersion = current.RowVersion });
        Assert.False(cancelled.Succeeded, $"PO cancel must be refused when a {referenceKind} references it.");

        // 3. Supplier change must be refused even with ClearLinesOnSupplierChange = true.
        var supChange = TwoLineOrderRequest(rowVersion: current.RowVersion);
        supChange.VendCode = "SUP02";
        supChange.ClearLinesOnSupplierChange = true;
        supChange.Lines = [new PoOrderLineDto
        {
            Line = 0, ICode = "A100", PoPurQty = 10m, PoQty = 10m,
            PurchaseUom = "EA", StdUom = "EA", PackSz = 1m, CurCode = "MYR",
            PoUnitPrice = 10m, TaxGroup = "SR", ToWarehouse = "MAIN"
        }];
        var supChanged = await poService.UpdateAsync(poNo, supChange);
        Assert.False(supChanged.Succeeded, $"PO supplier change must be refused when a {referenceKind} references it.");

        // 4. Deleting referenced line 2 must be refused.
        var deleteLine = TwoLineOrderRequest(rowVersion: current.RowVersion);
        deleteLine.Lines = [new PoOrderLineDto
        {
            Line = 1, ICode = "A100", PoPurQty = 10m, PoQty = 10m,
            PurchaseUom = "EA", StdUom = "EA", PackSz = 1m, CurCode = "MYR",
            PoUnitPrice = 10m, TaxGroup = "SR", ToWarehouse = "MAIN"
        }];
        var deletedLine = await poService.UpdateAsync(poNo, deleteLine);
        Assert.False(deletedLine.Succeeded, $"Deleting PO line 2 must be refused when a {referenceKind} references it.");

        // 5. Mutating pack size on referenced line 2 must be refused.
        var mutatePack = TwoLineOrderRequest(rowVersion: current.RowVersion);
        mutatePack.Lines[0].Line = 1;
        mutatePack.Lines[1].Line = 2;
        mutatePack.Lines[1].PackSz = 2m;
        var mutatedPack = await poService.UpdateAsync(poNo, mutatePack);
        Assert.False(mutatedPack.Succeeded, $"Changing pack size on PO line 2 must be refused when a {referenceKind} references it.");

        // 6. Retained reference to higher line number (line 5) must prevent line-number reuse on add.
        await SeedDownstreamPoReferenceAsync(poNo, poRelNo: 1, poLineNo: 5, referenceKind, suffix: "B");
        var addLine = TwoLineOrderRequest(rowVersion: current.RowVersion);
        addLine.Lines[0].Line = 1;
        addLine.Lines[1].Line = 2;
        addLine.Lines = [.. addLine.Lines, new PoOrderLineDto
        {
            Line = 0, ICode = "A100", PoPurQty = 5m, PoQty = 5m,
            PurchaseUom = "EA", StdUom = "EA", PackSz = 1m, CurCode = "MYR",
            PoUnitPrice = 10m, TaxGroup = "SR", ToWarehouse = "MAIN"
        }];
        var added = await poService.UpdateAsync(poNo, addLine);
        Assert.True(added.Succeeded, added.ErrorMessage);
        Assert.Contains(added.Document!.Lines, x => x.Line == 6);
        Assert.DoesNotContain(added.Document!.Lines, x => x.Line == 5);

        // 7. Incomplete reference (missing PoLineNo) must fail closed on structural edit.
        await SeedDownstreamPoReferenceAsync(poNo, poRelNo: 1, poLineNo: null, referenceKind, suffix: "INC");
        var afterAdd = (await poService.GetAsync(poNo)).Document!;
        var addAnother = TwoLineOrderRequest(rowVersion: afterAdd.RowVersion);
        addAnother.Lines = [.. afterAdd.Lines, new PoOrderLineDto
        {
            Line = 0, ICode = "A100", PoPurQty = 1m, PoQty = 1m,
            PurchaseUom = "EA", StdUom = "EA", PackSz = 1m, CurCode = "MYR",
            PoUnitPrice = 10m, TaxGroup = "SR", ToWarehouse = "MAIN"
        }];
        var incompleteRefused = await poService.UpdateAsync(poNo, addAnother);
        Assert.False(incompleteRefused.Succeeded, $"Incomplete {referenceKind} PO reference must fail closed.");
    }

    private PoOrderService CreatePoOrderSut()
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: "DEMO", branch: "HQ", location: "MAIN", userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var attach = new PoOrderAttachmentService(
            _factory, tenant, access.Object, new FixedCurrentDateService(FixedToday),
            Options.Create(new AttachmentStorageOptions { RootPath = Path.Combine(Path.GetTempPath(), "erp-po-ref-tests") }),
            Options.Create(new PoOrderOptions()), NullLogger<PoOrderAttachmentService>.Instance,
            TestDisabledProcurementApprovalGuard.Instance);
        return new PoOrderService(ErpWeb.Extensions.Abstractions.KnownEmptyExtensionValidationDispatcher.Instance,
            _factory, tenant, access.Object, new FakePoOrderDocumentNumberingService(),
            new FixedCurrentDateService(FixedToday), new PoOrderRepository(),
            Options.Create(new PoOrderOptions()), attach,
            NullLogger<PoOrderService>.Instance, TestDisabledProcurementApprovalGuard.Instance);
    }

    private static PoOrderSaveRequest TwoLineOrderRequest(byte[]? rowVersion = null) => new()
    {
        PoDate = FixedToday,
        VendCode = "SUP01",
        VendName = "Alpha Supplier",
        CurCode = "MYR",
        RowVersion = rowVersion,
        Lines =
        [
            new PoOrderLineDto
            {
                Line = 0, ICode = "A100", PoPurQty = 10m, PoQty = 10m,
                PurchaseUom = "EA", StdUom = "EA", PackSz = 1m, CurCode = "MYR",
                PoUnitPrice = 10m, TaxGroup = "SR", ToWarehouse = "MAIN"
            },
            new PoOrderLineDto
            {
                Line = 0, ICode = "A100", PoPurQty = 10m, PoQty = 10m,
                PurchaseUom = "EA", StdUom = "EA", PackSz = 1m, CurCode = "MYR",
                PoUnitPrice = 10m, TaxGroup = "SR", ToWarehouse = "MAIN"
            }
        ]
    };

    private async Task SeedDownstreamPoReferenceAsync(string poNo, short poRelNo, short? poLineNo, string kind, string suffix = "A")
    {
        await using var db = await _factory.CreateDbContextAsync();
        if (kind == "invoice")
        {
            var docNo = $"PINV-REF-{suffix}";
            var inv = new PoInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = docNo, DocDate = FixedToday,
                Status = PoInvoiceStatuses.New, Type = PoInvoiceTypes.Invoice, VendorCode = "SUP01",
                Currency = "MYR", CurrRate = 1m, RowVersion = Guid.NewGuid().ToByteArray()[..8]
            };
            inv.Details.Add(new PoInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = docNo, Line = 1,
                ICode = "A100", Qty = 1m, StdQty = 1m, StdCustPsize = 1m, SellingUom = "EA", StdUom = "EA",
                UnitPrice = 10m, Amount = 10m, NetAmount = 10m, PoNo = poNo, PoRelNo = poRelNo, PoLineNo = poLineNo
            });
            db.PoInvoices.Add(inv);
        }
        else if (kind == "cdn")
        {
            var docNo = $"PCN-REF-{suffix}";
            var cdn = new PoCdn
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = docNo, DocDate = FixedToday,
                Status = ErpWeb.Core.Purchase.PoCdnStatuses.New, Type = ErpWeb.Core.Purchase.PoCdnTypes.CreditNote, VendorCode = "SUP01",
                Currency = "MYR", CurrRate = 1m, RowVersion = Guid.NewGuid().ToByteArray()[..8]
            };
            cdn.Details.Add(new PoCdnDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = docNo, Line = 1,
                ICode = "A100", Qty = 1m, StdQty = 1m, StdCustPsize = 1m, SellingUom = "EA", StdUom = "EA",
                UnitPrice = 10m, Amount = 10m, NetAmount = 10m, PoNo = poNo, PoRelNo = poRelNo, PoLineNo = poLineNo
            });
            db.PoCdns.Add(cdn);
        }
        else
        {
            var batchNo = suffix == "A" ? 9001 : suffix == "B" ? 9002 : 9003;
            var batch = new IvTrxBatch
            {
                CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = batchNo, TrxDtTime = FixedToday,
                TrxType = IvTrxTypes.VendorReturn, BatchStatus = IvBatchStatuses.New
            };
            batch.Details.Add(new IvTrxBatchDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = batchNo, TrxLineNo = 1,
                DocumentRevision = 1, TrxType = IvTrxTypes.VendorReturn, ICode = "A100",
                FrStdQty = 1m, FrPurQty = 1m, PoNo = poNo, PoRelNo = poRelNo, PoLineNo = poLineNo
            });
            db.IvTrxBatches.Add(batch);
        }
        await db.SaveChangesAsync();
    }

    private async Task PostGoodsReceiptOnLineAsync(string poNo, short poRelNo, short poLineNo, decimal qty)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var item = await db.IvStockMasters.SingleAsync(x => x.CompanyCode == "DEMO" && x.ICode == "A100");
            item.StockControl = true;
            if (!await db.IvLocations.AnyAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.WarehouseCode == "MAIN" && x.LocCode == "BIN1"))
                db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true });
            if (!await db.IvStatuses.AnyAsync(x => x.CompanyCode == "DEMO" && x.IStatus == "ACTIVE"))
                db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "ACTIVE", IsActive = true });
            await db.SaveChangesAsync();
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: "DEMO", branch: "HQ", location: "MAIN", userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var postingRepo = new IvStockPostingRepository();
        var coordinator = new StockPostingCoordinator(
            _factory, tenant, new BranchStockTransactionLock(),
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = new IvInventoryPostingService(
            _factory, tenant, access.Object, postingRepo,
            new IvStockCommonRepository(_factory), new PoOrderRepository(),
            NullLogger<IvInventoryPostingService>.Instance,
            currentDate: new FixedCurrentDateService(FixedToday),
            historyWriter: new IvInventoryHistoryWriter(),
            coordinator: coordinator,
            approval: TestDisabledProcurementApprovalGuard.Instance);
        var receipt = new IvGoodsReceiptService(
            _factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(FixedToday),
            new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), postingRepo, posting,
            NullLogger<IvGoodsReceiptService>.Instance,
            approval: TestDisabledProcurementApprovalGuard.Instance);
        var gr = await receipt.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines = [new IvGoodsReceiptLineRequest { PoNo = poNo, PoRelNo = poRelNo, PoLineNo = poLineNo, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = qty }]
        });
        Assert.True(gr.Succeeded, gr.ErrorMessage);
        Assert.True((await receipt.PostAsync([gr.BatchNo])).Succeeded);
    }

    private async Task PostUsdGoodsReceiptAsync(string poNo, decimal qty, short poRelNo = 1)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var item = await db.IvStockMasters.SingleAsync(x => x.CompanyCode == "DEMO" && x.ICode == "A100");
            item.StockControl = true;
            if (!await db.IvLocations.AnyAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.WarehouseCode == "MAIN" && x.LocCode == "BIN1"))
                db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true });
            if (!await db.IvStatuses.AnyAsync(x => x.CompanyCode == "DEMO" && x.IStatus == "ACTIVE"))
                db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "ACTIVE", IsActive = true });
            await db.SaveChangesAsync();
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company: "DEMO", branch: "HQ", location: "MAIN", userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var postingRepo = new IvStockPostingRepository();
        var coordinator = new StockPostingCoordinator(
            _factory, tenant, new BranchStockTransactionLock(),
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = new IvInventoryPostingService(
            _factory, tenant, access.Object, postingRepo,
            new IvStockCommonRepository(_factory), new PoOrderRepository(),
            NullLogger<IvInventoryPostingService>.Instance,
            currentDate: new FixedCurrentDateService(FixedToday),
            historyWriter: new IvInventoryHistoryWriter(),
            coordinator: coordinator,
            approval: TestDisabledProcurementApprovalGuard.Instance);
        var receipt = new IvGoodsReceiptService(
            _factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(FixedToday),
            new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), postingRepo, posting,
            NullLogger<IvGoodsReceiptService>.Instance,
            approval: TestDisabledProcurementApprovalGuard.Instance);
        var gr = await receipt.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines = [new IvGoodsReceiptLineRequest
            {
                PoNo = poNo, PoRelNo = poRelNo, PoLineNo = 1,
                ToWarehouse = "MAIN", ToLocation = "BIN1",
                ToRecvQty = qty
            }]
        });
        Assert.True(gr.Succeeded, gr.ErrorMessage);
        var posted = await receipt.PostAsync([gr.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
    }

    private async Task SeedUsdRateAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "USD", IsActive = true });
        db.SaCurrRates.Add(new SaCurrRate
        {
            CurrCode = "USD", StartDate = FixedToday.AddDays(-1), EndDate = FixedToday.AddDays(1),
            HomeCurPerUnit = 4d, Status = true
        });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("vendor")]
    [InlineData("item")]
    [InlineData("pack")]
    [InlineData("standard-uom")]
    [InlineData("standard-quantity")]
    [InlineData("cancelled")]
    public async Task Purchase_invoice_post_refuses_changed_order_identity_and_conversion(string change)
    {
        var sut = CreateSut();
        var draft = await sut.SaveNewAsync(InvRequest(qty: 10m, price: 10m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // Model stale/legacy source evidence in this isolated fixture after the draft was saved.
            var order = await db.PoOrders.Include(x => x.Details).SingleAsync(x => x.PoNo == "PO-TEST");
            var line = order.Details.Single();
            var detail = await db.PoInvoiceDetails.SingleAsync(x => x.DocNo == draft.DocNo);
            switch (change)
            {
                case "vendor": order.VendCode = "SUP02"; break;
                case "item": line.ICode = "B200"; break;
                case "pack": line.PackSz = 2m; break;
                case "standard-uom": line.StdUom = "BOX"; break;
                case "standard-quantity": detail.StdQty = 20m; break;
                case "cancelled": order.Status = PoOrderStatuses.Cancelled; break;
            }
            await db.SaveChangesAsync();
        }

        var rejected = await sut.PostAsync([Keyed(draft)]);
        Assert.False(rejected.Succeeded, $"A changed {change} must prevent purchase invoice posting.");
        Assert.Contains("purchase order", rejected.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(x => x.DocNo == draft.DocNo)).Status);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
            Assert.Empty(await db.StockValuationFacts.ToListAsync());
            var order = await db.PoOrders.Include(x => x.Details).SingleAsync(x => x.PoNo == "PO-TEST");
            var line = order.Details.Single();
            var detail = await db.PoInvoiceDetails.SingleAsync(x => x.DocNo == draft.DocNo);
            order.VendCode = "SUP01";
            order.Status = PoOrderStatuses.Received;
            line.ICode = "A100";
            line.PackSz = 1m;
            line.StdUom = "EA";
            detail.StdQty = 10m;
            await db.SaveChangesAsync();
        }

        var posted = await sut.PostAsync([Keyed(draft)]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var current = (await sut.GetAsync(draft.DocNo!)).Document!;
        var rollback = await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion }]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        current = (await sut.GetAsync(draft.DocNo!)).Document!;
        var repost = await sut.PostAsync([new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion }]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(10m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
        Assert.Equal(PoInvoiceStatuses.Posted, (await verify.PoInvoices.SingleAsync(x => x.DocNo == draft.DocNo)).Status);
    }

    [Fact]
    public async Task Legacy_purchase_credit_post_refuses_changed_order_pack_and_preserves_invoice_quantity()
    {
        var sut = CreateSut();
        var invoice = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m));
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(invoice)])).Succeeded);
        var credit = await sut.SaveNewAsync(CnRequest(invoice.DocNo!, qty: 10m, price: 10m));
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).PackSz = 2m;
            await db.SaveChangesAsync();
        }
        var rejected = await sut.PostAsync([Keyed(credit)]);
        Assert.False(rejected.Succeeded);
        Assert.Contains("Purchase Order", rejected.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(40m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
            Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(x => x.DocNo == credit.DocNo)).Status);
            (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).PackSz = 1m;
            await db.SaveChangesAsync();
        }
        Assert.True((await sut.PostAsync([Keyed(credit)])).Succeeded);
        var current = (await sut.GetAsync(credit.DocNo!)).Document!;
        Assert.True((await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion }])).Succeeded);
        current = (await sut.GetAsync(credit.DocNo!)).Document!;
        Assert.True((await sut.PostAsync([new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion }])).Succeeded);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(30m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-TEST")).InvoicedQty);
    }

    [Fact]
    public async Task Price_over_tolerance_rejected_exact_at_tolerance_accepted()
    {
        var sut = CreateSut();
        var over = await sut.SaveNewAsync(InvRequest(qty: 10m, price: 10.60m));
        Assert.False(over.Succeeded);

        var ok = await sut.SaveNewAsync(InvRequest(qty: 10m, price: 10.50m));
        Assert.True(ok.Succeeded, ok.ErrorMessage);
    }

    [Fact]
    public async Task Invoice_UOM_mismatch_rejected()
    {
        var sut = CreateSut();
        var req = InvRequest(qty: 10m, price: 10m);
        req.Lines = [new PoInvoiceLineRequest
        {
            ICode = "A100",
            Qty = 10m,
            UnitPrice = 10m,
            SellingUom = "KG",
            PoNo = "PO-TEST",
            PoRelNo = 0,
            PoLineNo = 1,
            TaxGroup = "SR",
            ItemGlCode = "GLPUR"
        }];
        var save = await sut.SaveNewAsync(req);
        Assert.False(save.Succeeded);
    }

    [Fact]
    public async Task Invoice_before_GR_rejected()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.PoOrderDetails.FirstAsync(x => x.PoNo == "PO-TEST");
            line.RecvQty = 0m;
            line.BalanceQty = 100m;
            line.OverRecvQty = 0m;
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var save = await sut.SaveNewAsync(InvRequest(qty: 10m, price: 10m));
        Assert.False(save.Succeeded);
        Assert.Contains("receipt", string.Join(" ", save.ValidationErrors.Values), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Partial_then_balance_invoice_closes_FinClosed()
    {
        var sut = CreateSut();
        var first = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m, supplierInvNo: "S-1"));
        Assert.True(first.Succeeded, first.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(first)])).Succeeded);

        var second = await sut.SaveNewAsync(InvRequest(qty: 60m, price: 10m, supplierInvNo: "S-2"));
        Assert.True(second.Succeeded, second.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(second)])).Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        var po = await db.PoOrders.Include(x => x.Details).FirstAsync(x => x.PoNo == "PO-TEST");
        Assert.Equal(100m, po.Details.Single().InvoicedQty);
        Assert.True(po.FinClosed);
    }

    [Fact]
    public async Task CN_exceeding_INV_remaining_rejected_within_accepted()
    {
        var sut = CreateSut();
        var inv = await sut.SaveNewAsync(InvRequest(qty: 40m, price: 10m, supplierInvNo: "S-40"));
        Assert.True(inv.Succeeded, inv.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(inv)])).Succeeded);

        var over = await sut.SaveNewAsync(CnRequest(inv.DocNo!, qty: 41m, price: 10m));
        Assert.False(over.Succeeded);

        var ok = await sut.SaveNewAsync(CnRequest(inv.DocNo!, qty: 20m, price: 10m));
        Assert.True(ok.Succeeded, ok.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(ok)])).Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        var po = await db.PoOrders.Include(x => x.Details).FirstAsync(x => x.PoNo == "PO-TEST");
        Assert.Equal(20m, po.Details.Single().InvoicedQty);
        Assert.False(po.FinClosed);
    }

    [Fact]
    public async Task CN_rollback_restores_InvoicedQty_and_FinClosed()
    {
        var sut = CreateSut();
        var inv = await sut.SaveNewAsync(InvRequest(qty: 100m, price: 10m));
        Assert.True(inv.Succeeded, inv.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(inv)])).Succeeded);

        var cn = await sut.SaveNewAsync(CnRequest(inv.DocNo!, qty: 20m, price: 10m));
        Assert.True(cn.Succeeded, cn.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(cn)])).Succeeded);

        var cnDoc = (await sut.GetAsync(cn.DocNo!)).Document!;
        Assert.True((await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = cnDoc.DocNo, RowVersion = cnDoc.RowVersion }])).Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        var po = await db.PoOrders.Include(x => x.Details).FirstAsync(x => x.PoNo == "PO-TEST");
        Assert.Equal(100m, po.Details.Single().InvoicedQty);
        Assert.True(po.FinClosed);
    }

    [Fact]
    public async Task Cannot_rollback_INV_while_posted_CN_references_it()
    {
        var sut = CreateSut();
        var inv = await sut.SaveNewAsync(InvRequest(qty: 50m, price: 10m));
        Assert.True(inv.Succeeded, inv.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(inv)])).Succeeded);

        var cn = await sut.SaveNewAsync(CnRequest(inv.DocNo!, qty: 10m, price: 10m));
        Assert.True(cn.Succeeded, cn.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(cn)])).Succeeded);

        var invDoc = (await sut.GetAsync(inv.DocNo!)).Document!;
        var rb = await sut.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = invDoc.DocNo, RowVersion = invDoc.RowVersion }]);
        Assert.False(rb.Succeeded);
        Assert.Contains("credit notes", rb.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Double_post_does_not_change_qty()
    {
        var sut = CreateSut();
        var inv = await sut.SaveNewAsync(InvRequest(qty: 30m, price: 10m));
        Assert.True(inv.Succeeded, inv.ErrorMessage);
        var first = await sut.PostAsync([Keyed(inv)]);
        Assert.True(first.Succeeded, first.ErrorMessage);

        var posted = (await sut.GetAsync(inv.DocNo!)).Document!;
        var second = await sut.PostAsync([new PoInvoiceKeyedRequest { DocNo = posted.DocNo, RowVersion = posted.RowVersion }]);
        Assert.False(second.Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        var line = await db.PoOrderDetails.FirstAsync(x => x.PoNo == "PO-TEST");
        Assert.Equal(30m, line.InvoicedQty);
    }

    [Fact]
    public async Task VR_after_full_invoice_creates_OverInvoiced_CN_restores()
    {
        var sut = CreateSut();
        var inv = await sut.SaveNewAsync(InvRequest(qty: 100m, price: 10m));
        Assert.True(inv.Succeeded, inv.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(inv)])).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.PoOrderDetails.FirstAsync(x => x.PoNo == "PO-TEST");
            line.ReturnQty = 10m;
            PoOrderCalc.ApplyComputedQtyFields(line);
            var po = await db.PoOrders.Include(x => x.Details).FirstAsync(x => x.PoNo == "PO-TEST");
            PoOrderCalc.RecalculateFinClosed(po, po.Details, "user", DateTime.UtcNow);
            await db.SaveChangesAsync();
        }

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.PoOrderDetails.FirstAsync(x => x.PoNo == "PO-TEST");
            Assert.Equal(10m, PoOrderCalc.ComputeOverInvoiced(line.RecvQty, line.ReturnQty, line.InvoicedQty));
            var po = await db.PoOrders.FirstAsync(x => x.PoNo == "PO-TEST");
            Assert.False(po.FinClosed);
        }

        var cn = await sut.SaveNewAsync(CnRequest(inv.DocNo!, qty: 10m, price: 10m));
        Assert.True(cn.Succeeded, cn.ErrorMessage);
        Assert.True((await sut.PostAsync([Keyed(cn)])).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.PoOrderDetails.FirstAsync(x => x.PoNo == "PO-TEST");
            Assert.Equal(90m, line.InvoicedQty);
            Assert.Equal(0m, PoOrderCalc.ComputeOverInvoiced(line.RecvQty, line.ReturnQty, line.InvoicedQty));
            Assert.Equal(10m, line.BalanceQty);
            var po = await db.PoOrders.FirstAsync(x => x.PoNo == "PO-TEST");
            Assert.False(po.FinClosed);
        }
    }

    private static PoInvoiceKeyedRequest Keyed(PoInvoiceOperationResult result) =>
        new() { DocNo = result.DocNo!, RowVersion = result.Document!.RowVersion };

    private static PoInvoiceSaveRequest InvRequest(
        decimal qty,
        decimal price,
        string supplierInvNo = "SUP-INV-1",
        string poNo = "PO-TEST",
        string currency = "MYR",
        short poRelNo = 0) =>
        new()
        {
            Type = PoInvoiceTypes.Invoice,
            DocDate = FixedToday,
            VendorCode = "SUP01",
            InvNo = supplierInvNo,
            Currency = currency,
            CurrRate = 1m,
            Lines =
            [
                new PoInvoiceLineRequest
                {
                    ICode = "A100",
                    IDesc = "Stock A",
                    Qty = qty,
                    UnitPrice = price,
                    SellingUom = "EA",
                    PoNo = poNo,
                    PoRelNo = poRelNo,
                    PoLineNo = 1,
                    TaxGroup = "SR",
                    ItemGlCode = "GLPUR"
                }
            ]
        };

    private static PoInvoiceSaveRequest CnRequest(
        string invDocNo,
        decimal qty,
        decimal price,
        string poNo = "PO-TEST",
        string currency = "MYR") =>
        new()
        {
            Type = PoInvoiceTypes.CreditNote,
            DocDate = FixedToday,
            VendorCode = "SUP01",
            InvNo = invDocNo,
            Currency = currency,
            CurrRate = 1m,
            Lines =
            [
                new PoInvoiceLineRequest
                {
                    ICode = "A100",
                    IDesc = "Stock A",
                    Qty = qty,
                    UnitPrice = price,
                    SellingUom = "EA",
                    PoNo = poNo,
                    PoRelNo = 0,
                    PoLineNo = 1,
                    ReferencedInvoiceLineNo = 1,
                    TaxGroup = "SR",
                    ItemGlCode = "GLPUR"
                }
            ]
        };

    private static async Task SeedPoAsync(
        AppDbContext db,
        decimal ordered,
        decimal recv,
        decimal returned,
        decimal invoiced,
        string poNo = "PO-TEST",
        string currency = "MYR",
        short poRelNo = 0)
    {
        var po = new PoOrder
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            PoNo = poNo,
            PoRelNo = poRelNo,
            PoDate = FixedToday,
            VendCode = "SUP01",
            VendName = "Alpha Supplier",
            CurCode = currency,
            Status = recv > 0m ? PoOrderStatuses.Received : PoOrderStatuses.New,
            TaxGrpCode = "SR",
            LocationCode = "MAIN",
            CreatedDate = FixedToday,
            CreatedBy = "user",
            RowVersion = Guid.NewGuid().ToByteArray(),
            Details =
            [
                new PoOrderDetail
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    PoNo = poNo,
                    PoRelNo = poRelNo,
                    Line = 1,
                    ICode = "A100",
                    IDesc = "Stock A",
                    PoUnitPrice = 10m,
                    PoPurQty = ordered,
                    PoQty = ordered,
                    PackSz = 1m,
                    PurchaseUom = "EA",
                    StdUom = "EA",
                    RecvQty = recv,
                    ReturnQty = returned,
                    InvoicedQty = invoiced,
                    BalanceQty = PoOrderCalc.ComputeBalance(ordered, recv, returned),
                    OverRecvQty = PoOrderCalc.ComputeOverRecv(ordered, recv, returned),
                    NetAmount = ordered * 10m,
                    Amount = ordered * 10m,
                    TaxGroup = "SR",
                    ToWarehouse = "MAIN"
                }
            ]
        };
        db.PoOrders.Add(po);
        await db.SaveChangesAsync();
    }

    private PoInvoiceService CreateSut(FakePoInvoiceDocumentNumberingService? numbering = null, bool configuredCoordinator = false,
        DateTime? today = null, string? missingCostService = null, IBranchStockTransactionLock? branchLockOverride = null)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext(
            company: "DEMO",
            branch: "HQ",
            location: "MAIN",
            userId: "user");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(
                MenuCodes.PurchaseInvoice,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var branchLock = configuredCoordinator ? branchLockOverride ?? new BranchStockTransactionLock() : null;
        var coordinator = configuredCoordinator
            ? new StockPostingCoordinator(_factory, tenant, branchLock!, new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService())
            : null;
        return new PoInvoiceService(
            _factory,
            tenant,
            access.Object,
            numbering ?? new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(today ?? FixedToday),
            new PoInvoiceRepository(),
            new PoOrderRepository(),
            new PoCdnRepository(),
            Options.Create(new PoOrderOptions()),
            NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: missingCostService == "coordinator" ? null : coordinator,
            costPostingCommands: configuredCoordinator && missingCostService != "commands" ? new PurchaseCostPostingCommandFactory() : null,
            costAdjustments: configuredCoordinator && missingCostService != "adjustments" ? new PurchaseCostAdjustmentPostingService(coordinator!, new StockValueAdjustmentWriter()) : null,
            receiptSettlements: configuredCoordinator && missingCostService != "settlements" ? new PurchaseReceiptCostSettlementService() : null,
            branchStockLock: branchLock);
    }
}
