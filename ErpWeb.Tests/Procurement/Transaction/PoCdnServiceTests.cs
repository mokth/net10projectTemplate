using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Model.Repositories.Purchase;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ErpWeb.Tests.Inventory.Transaction;
using PoCdnStatuses = ErpWeb.Core.Purchase.PoCdnStatuses;

using ErpWeb.Tests.Procurement.Transaction;
namespace ErpWeb.Tests.Procurement.Transaction;
/// <summary>Issues PCN/PDN document numbers; anything else gets PINV so invoice seeding works too.</summary>
internal sealed class FakePoCdnDocumentNumberingService : IDocumentNumberingService
{
    private int _pcn;
    private int _pdn;
    private int _other;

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

        var mod = (module ?? string.Empty).Trim().ToUpperInvariant();
        if (mod == "PCN")
        {
            var n = Interlocked.Increment(ref _pcn);
            return Task.FromResult(new DocumentNumberResult($"PCN{documentDate:yy}{documentDate:MM}-{n:D4}", "PCN"));
        }

        if (mod == "PDN")
        {
            var n = Interlocked.Increment(ref _pdn);
            return Task.FromResult(new DocumentNumberResult($"PDN{documentDate:yy}{documentDate:MM}-{n:D4}", "PDN"));
        }

        var o = Interlocked.Increment(ref _other);
        return Task.FromResult(new DocumentNumberResult($"PINV{documentDate:yy}{documentDate:MM}-{o:D4}", "PINV"));
    }
}

[Trait(TestCategories.Name, TestCategories.Purchase)]
[Trait(TestCategories.Name, TestCategories.PurchaseCdn)]
public class PoCdnServiceTests : IAsyncLifetime
{
    private static readonly DateTime FixedToday = new(2026, 9, 2);

    private readonly SqliteConnection _connection;
    private IDbContextFactory<AppDbContext> _factory;
    private readonly FakePoCdnDocumentNumberingService _numbering = new();

    public PoCdnServiceTests()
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
            CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", IsActive = true
        });
        db.IvLocations.Add(new IvLocation
        {
            CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "MAIN", LocCode = "BIN1", IsActive = true
        });
        db.IvStatuses.Add(new IvStatus { CompanyCode = "DEMO", IStatus = "ACTIVE", IsActive = true });

        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "MYR", IsActive = true });
        db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "USD", IsActive = true });
        db.SaCurrRates.Add(new SaCurrRate
        {
            CurrCode = "USD",
            StartDate = new DateTime(2026, 1, 1),
            EndDate = new DateTime(2026, 12, 31),
            HomeCurPerUnit = 4.5,
            Status = true
        });

        db.SaPaymentTerms.Add(new SaPaymentTerm
        {
            CompanyCode = "DEMO", PayCode = "NET30", PayDesc = "Net 30", Days = 30, IsActive = true
        });
        db.SaTaxGroups.Add(new SaTaxGroup
        {
            CompanyCode = "DEMO", TaxGrCode = "SR", TaxGrDesc = "Standard", Percentage = 6m, TaxGlCode = "GLTAX"
        });

        // Vendors: one healthy, one suspended, one inactive, one alternate.
        db.PoSuppliers.Add(new PoSupplier
        {
            CompanyCode = "DEMO", SuppCode = "VEND01", SuppName = "Alpha Supplier",
            Currency = "MYR", PayCode = "NET30", TaxGrCode = "SR",
            Address1 = "A1", City = "City", State = "State", PostalCode = "50000",
            Country = "MY", Tel = "011", Fax = "011", IsActive = true, Suspend = false
        });
        db.PoSuppliers.Add(new PoSupplier
        {
            CompanyCode = "DEMO", SuppCode = "VENDSUS", SuppName = "Suspended Supplier",
            Currency = "MYR", IsActive = true, Suspend = true
        });
        db.PoSuppliers.Add(new PoSupplier
        {
            CompanyCode = "DEMO", SuppCode = "VENDINACT", SuppName = "Inactive Supplier",
            Currency = "MYR", IsActive = false
        });
        db.PoSuppliers.Add(new PoSupplier
        {
            CompanyCode = "DEMO", SuppCode = "VEND02", SuppName = "Beta Supplier",
            Currency = "MYR", IsActive = true, Suspend = false
        });

        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO", ICode = "ITEM1", IDesc = "Stock item",
            IType = "STOCK", StdUom = "EA", PurUom = "EA",
            StockControl = true, LotControl = false, IsActive = true,
            PurStdPackSize = 1m, PurchasePrice = 100m,
            PurchaseGlCode = "GLITEM1", PurchaseTaxGroup = "SR"
        });

        // A posted purchase invoice with one line: 10 units at 100 = 1000.
        var invoice = new PoInvoice
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            DocNo = "PINV01",
            DocDate = new DateTime(2026, 8, 1),
            Status = "POSTED",
            Type = "INV",
            VendorCode = "VEND01",
            VendorName = "Alpha Supplier",
            Currency = "MYR",
            CurrRate = 1m,
            GrossAmnt = 1000m,
            Taxes = 60m,
            TotAmnt = 1060m,
            RowVersion = [1, 0, 0, 0, 0, 0, 0, 0]
        };
        invoice.Details.Add(new PoInvoiceDetail
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            DocNo = "PINV01",
            Line = 1,
            ICode = "ITEM1",
            IDesc = "Stock item",
            Qty = 10m,
            UnitPrice = 100m,
            StdQty = 10m,
            StdCustPsize = 1m,
            StdUom = "EA",
            Amount = 1060m,
            NetAmount = 1000m,
            TaxAmt = 60m,
            TaxGroup = "SR",
            IsInclusive = false,
            ItemGlCode = "GLITEM1",
            PoNo = "PO1",
            PoRelNo = 1,
            PoLineNo = 1
        });
        db.PoInvoices.Add(invoice);

        // The PO line behind the invoice, fully received and not yet returned.
        var order = new PoOrder
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            PoNo = "PO1",
            PoRelNo = 1,
            Status = "RECEIVED",
            VendCode = "VEND01",
            PoDate = new DateTime(2026, 7, 1)
        };
        order.Details.Add(new PoOrderDetail
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            PoNo = "PO1",
            PoRelNo = 1,
            Line = 1,
            ICode = "ITEM1",
            PoPurQty = 10m,
            PoQty = 10m,
            PackSz = 1m,
            StdUom = "EA",
            RecvQty = 10m,
            ReturnQty = 0m
        });
        db.PoOrders.Add(order);

        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    // ─────────────────────────── Harness ───────────────────────────

    private PoCdnService CreateSut(Mock<IAccessRightService>? access = null, string? missingCostService = null)
    {
        access ??= AlwaysAllowed();
        var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "MAIN");
        var postingRepo = new IvStockPostingRepository();
        var common = new IvStockCommonRepository(_factory);
        var configured = missingCostService is not null && missingCostService != "all";
        var branchLock = configured ? new BranchStockTransactionLock() : null;
        var coordinator = configured
            ? new StockPostingCoordinator(_factory, tenant, branchLock!, new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService())
            : null;
        return new PoCdnService(
            _factory,
            tenant,
            access.Object,
            _numbering,
            new RunningNumberService(),
            new FixedCurrentDateService(FixedToday),
            new PoCdnRepository(),
            new PoInvoiceRepository(),
            postingRepo,
            new IvStockMasterRepository(_factory),
            common,
            new IvInventoryPostingService(
                _factory, tenant, access.Object, new IvStockPostingRepository(),
                common, new PoOrderRepository(), NullLogger<IvInventoryPostingService>.Instance,
                currentDate: new FixedCurrentDateService(DateTime.MaxValue.Date),
            approval: TestDisabledProcurementApprovalGuard.Instance),
            NullLogger<PoCdnService>.Instance,
            stockCoordinator: missingCostService == "coordinator" ? null : coordinator,
            costPostingCommands: configured && missingCostService != "commands" ? new PurchaseCostPostingCommandFactory() : null,
            costAdjustments: configured && missingCostService != "adjustments" ? new PurchaseCostAdjustmentPostingService(coordinator!, new StockValueAdjustmentWriter()) : null,
            cdnCostAdjustments: configured && missingCostService != "cdn" ? new PurchaseCdnCostAdjustmentService() : null,
            branchStockLock: branchLock);
    }

    private static Mock<IAccessRightService> AlwaysAllowed()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return access;
    }

    private static Mock<IAccessRightService> DenyingInternalAdjustment()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        access.Setup(x => x.CanAsync(
                It.IsAny<string>(), PermissionCodes.InternalAdjustment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        return access;
    }

    /// <summary>A minimal valid CN save request against PINV01, reason PRICE_ADJUSTMENT.</summary>
    private static PoCdnSaveRequest CNRequest(
        decimal qty = 1m,
        decimal unitPrice = 100m,
        string? supplierDocNo = "SUP-CN-1",
        DateTime? supplierDocDate = null,
        string vendorCode = "VEND01",
        string? invNo = "PINV01",
        string reasonCode = "PRICE_ADJUSTMENT",
        string? remarks = null,
        string? externalDocNo = null,
        bool returnStock = false,
        bool isStockReturn = false,
        short? invLineNo = 1,
        string? taxGroup = "SR") => new()
    {
        Type = "CN",
        DocDate = FixedToday,
        VendorCode = vendorCode,
        InvNo = invNo,
        ReturnStock = returnStock,
        Currency = "MYR",
        ReasonCode = reasonCode,
        SupplierDocNo = supplierDocNo,
        SupplierDocDate = supplierDocDate ?? new DateTime(2026, 8, 20),
        Remarks = remarks,
        ExternalDocNo = externalDocNo,
        TaxGrCode = taxGroup,
        Lines =
        [
            new PoCdnLineRequest
            {
                InvLineNo = invLineNo,
                IsStockReturn = isStockReturn,
                ICode = "ITEM1",
                Qty = qty,
                UnitPrice = unitPrice,
                IsInclusive = false,
                TaxGroup = taxGroup,
                FromBalLocId = isStockReturn ? 1 : null,
                PoNo = isStockReturn ? "PO1" : null,
                PoRelNo = isStockReturn ? (short)1 : null,
                PoLineNo = isStockReturn ? (short)1 : null,
                FrWarehouse = isStockReturn ? "MAIN" : null,
                LocCode = isStockReturn ? "BIN1" : null,
                IStatus = isStockReturn ? "ACTIVE" : null,
                StdCustPSize = 1m
            }
        ]
    };

    private async Task<PoCdn?> LoadAsync(string docNo)
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.PoCdns.Include(x => x.Details)
            .FirstOrDefaultAsync(x => x.DocNo == docNo);
    }

    // ─────────────────────────── Save: invoice target (C4) ───────────────────────────

    public static IEnumerable<object[]> MissingFinancialCostingScenarios()
    {
        foreach (var debit in new[] { false, true })
        foreach (var rollback in new[] { false, true })
        foreach (var missing in new[] { "all", "coordinator", "commands", "adjustments", "cdn" })
            yield return [debit, rollback, missing];
    }

    [Theory]
    [MemberData(nameof(MissingFinancialCostingScenarios))]
    public async Task Active_ledger_refuses_financial_purchase_note_without_costing_services(bool debit, bool rollback, string missing)
    {
        var sut = CreateSut();
        var request = debit ? CNRequest(reasonCode: "FREIGHT_ADJUSTMENT", supplierDocNo: "SUP-DN-1") : CNRequest();
        if (debit)
        {
            request.Type = "DN";
            request.InvNo = null;
            request.Lines![0].InvLineNo = null;
        }
        var save = await sut.SaveNewAsync(request);
        Assert.True(save.Succeeded, save.ErrorMessage);
        var saved = (await LoadAsync(save.DocNo!))!;
        if (rollback)
        {
            var post = await sut.PostAsync([new PoCdnKeyedRequest { DocNo = saved.DocNo, RowVersion = saved.RowVersion }]);
            Assert.True(post.Succeeded, post.ErrorMessage);
            saved = (await LoadAsync(save.DocNo!))!;
        }
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
        sut = CreateSut(missingCostService: missing);
        var key = new PoCdnKeyedRequest { DocNo = saved.DocNo, RowVersion = saved.RowVersion };
        var result = rollback ? await sut.RollbackAsync([key]) : await sut.PostAsync([key]);
        Assert.False(result.Succeeded);
        Assert.Contains("cost", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        var note = await verify.PoCdns.SingleAsync(x => x.DocNo == saved.DocNo);
        Assert.Equal(rollback ? "POSTED" : "NEW", note.Status);
        Assert.Null(note.VrBatchNo);
        Assert.Equal(0m, (await verify.PoOrderDetails.SingleAsync(d => d.PoNo == "PO1")).ReturnQty);
        Assert.Empty(await verify.StockPostings.ToListAsync());
        Assert.Empty(await verify.StockValuationFacts.ToListAsync());
    }

    [Fact]
    public async Task Active_ledger_refuses_stock_return_rollback_when_vendor_return_evidence_is_missing()
    {
        var sut = CreateSut();
        var save = await sut.SaveNewAsync(CNRequest());
        Assert.True(save.Succeeded, save.ErrorMessage);
        var note = (await LoadAsync(save.DocNo!))!;
        var post = await sut.PostAsync([new PoCdnKeyedRequest { DocNo = note.DocNo, RowVersion = note.RowVersion }]);
        Assert.True(post.Succeeded, post.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.PoCdns.Where(n => n.DocNo == save.DocNo).ExecuteUpdateAsync(u => u.SetProperty(n => n.ReturnStock, true));
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
        }
        note = (await LoadAsync(save.DocNo!))!;
        var result = await sut.RollbackAsync([new PoCdnKeyedRequest { DocNo = note.DocNo, RowVersion = note.RowVersion }]);
        Assert.False(result.Succeeded);
        Assert.Contains("vendor return", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal("POSTED", (await verify.PoCdns.SingleAsync(n => n.DocNo == save.DocNo)).Status);
        Assert.Equal(0m, (await verify.PoOrderDetails.SingleAsync(d => d.PoNo == "PO1")).ReturnQty);
        Assert.Empty(await verify.StockPostings.ToListAsync());
    }


    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Closed_period_financial_purchase_note_refuses_rollback(bool debit, bool configuredCoordinator)
    {
        var sut = CreateSut(missingCostService: configuredCoordinator ? "none" : null);
        var request = CNRequest(reasonCode: debit ? "FREIGHT_ADJUSTMENT" : "PRICE_ADJUSTMENT");
        if (debit)
        {
            request.Type = "DN";
            request.InvNo = null;
            request.Lines![0].InvLineNo = null;
        }
        var saved = await sut.SaveNewAsync(request);
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        async Task<PoCdnKeyedRequest> KeyAsync()
        {
            var current = (await LoadAsync(saved.DocNo!))!;
            return new PoCdnKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
        }
        var posted = await sut.PostAsync([await KeyAsync()]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "MAIN");
        var access = AlwaysAllowed();
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var from = new DateTime(2026, 9, 1);
        async Task CloseAsync()
        {
            var result = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = from, PeriodTo = from.AddMonths(1).AddDays(-1) });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        async Task ReopenAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == from);
            var result = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify purchase note rollback" });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        async Task AssertStateAsync(string status)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var note = await db.PoCdns.SingleAsync(x => x.DocNo == saved.DocNo);
            Assert.Equal(status, note.Status);
            Assert.Null(note.VrBatchNo);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO1")).ReturnQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
            Assert.Empty(await db.StockValuationFacts.ToListAsync());
        }
        await CloseAsync();
        var blocked = await sut.RollbackAsync([await KeyAsync()]);
        Assert.False(blocked.Succeeded);
        Assert.Contains("closed", blocked.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await AssertStateAsync(PoCdnStatuses.Posted);
        await ReopenAsync();
        var rolledBack = await sut.RollbackAsync([await KeyAsync()]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await AssertStateAsync(PoCdnStatuses.New);
        var reposted = await sut.PostAsync([await KeyAsync()]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await CloseAsync();
        var blockedAgain = await sut.RollbackAsync([await KeyAsync()]);
        Assert.False(blockedAgain.Succeeded);
        Assert.Contains("closed", blockedAgain.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await AssertStateAsync(PoCdnStatuses.Posted);
    }


    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Inactive_purchase_note_with_primary_ledger_evidence_refuses_rollback(bool configuredCoordinator, bool sealedPosting)
    {
        var legacy = CreateSut();
        var saved = await legacy.SaveNewAsync(CNRequest());
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var note = (await LoadAsync(saved.DocNo!))!;
        Assert.True((await legacy.PostAsync([new PoCdnKeyedRequest { DocNo = note.DocNo, RowVersion = note.RowVersion }])).Succeeded);
        note = (await LoadAsync(saved.DocNo!))!;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            var epoch = await db.StockLedgerEpochs.SingleAsync();
            epoch.Status = "RETIRED";
            db.StockPostings.Add(new ErpWeb.Model.Entities.StockLedger.StockPosting
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epoch.Id, PostingSequence = 1,
                RequestId = Guid.NewGuid(), CommandType = "PO_CDN_TEST", RequestFingerprint = new string('A', 64),
                SourceModule = "PROCUREMENT", SourceDocumentType = "PO_CDN", SourceDocumentId = note.DocNo,
                SourceDocumentNo = note.DocNo, DocumentRevision = note.CostingRevision, PostingRole = "PRIMARY",
                SourceSnapshotJson = "{}", SourceSnapshotHash = new string('B', 64), EffectiveAt = FixedToday,
                BusinessDate = FixedToday, PeriodKey = "2026-09", PostedAtUtc = DateTime.UtcNow, PostedBy = "TEST",
                SealedAtUtc = sealedPosting ? DateTime.UtcNow : null
            });
            await db.SaveChangesAsync();
        }
        var sut = CreateSut(missingCostService: configuredCoordinator ? "none" : null);
        var blocked = await sut.RollbackAsync([new PoCdnKeyedRequest { DocNo = note.DocNo, RowVersion = note.RowVersion }]);
        Assert.False(blocked.Succeeded);
        Assert.Contains("ledger evidence", blocked.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(PoCdnStatuses.Posted, (await verify.PoCdns.SingleAsync(x => x.DocNo == note.DocNo)).Status);
        Assert.Equal(1, await verify.StockPostings.CountAsync());
        Assert.Equal(0m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == "PO1")).ReturnQty);
    }

    [Fact]
    public async Task Active_purchase_note_without_primary_ledger_evidence_refuses_rollback()
    {
        var sut = CreateSut(missingCostService: "none");
        var saved = await sut.SaveNewAsync(CNRequest());
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var note = (await LoadAsync(saved.DocNo!))!;
        Assert.True((await sut.PostAsync([new PoCdnKeyedRequest { DocNo = note.DocNo, RowVersion = note.RowVersion }])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
        note = (await LoadAsync(saved.DocNo!))!;
        var blocked = await sut.RollbackAsync([new PoCdnKeyedRequest { DocNo = note.DocNo, RowVersion = note.RowVersion }]);
        Assert.False(blocked.Succeeded);
        Assert.Contains("No sealed", blocked.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(PoCdnStatuses.Posted, (await verify.PoCdns.SingleAsync(x => x.DocNo == note.DocNo)).Status);
        Assert.Empty(await verify.StockPostings.ToListAsync());
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_financial_purchase_note_post_waits_for_period_close()
    {
        await PrepareScratchAsync();
        await ExercisePurchaseNoteCloseRaceAsync(rollback: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_financial_purchase_note_rollback_waits_for_period_close()
    {
        await PrepareScratchAsync();
        await ExercisePurchaseNoteCloseRaceAsync(rollback: true);
    }

    private async Task ExercisePurchaseNoteCloseRaceAsync(bool rollback)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "MAIN");
        var access = AlwaysAllowed();
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var from = new DateTime(2026, 9, 1);
        async Task CloseAsync()
        {
            var result = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = from, PeriodTo = from.AddMonths(1).AddDays(-1) });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        async Task ReopenAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == from);
            var result = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify purchase note close race" });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        foreach (var configured in new[] { false, true })
        foreach (var debit in new[] { false, true })
        {
            var sut = CreateSut(missingCostService: configured ? "none" : null);
            var request = CNRequest(reasonCode: debit ? "FREIGHT_ADJUSTMENT" : "PRICE_ADJUSTMENT",
                supplierDocNo: Guid.NewGuid().ToString("N")[..12]);
            if (debit)
            {
                request.Type = "DN";
                request.InvNo = null;
                request.Lines![0].InvLineNo = null;
            }
            var saved = await sut.SaveNewAsync(request);
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            async Task<PoCdnKeyedRequest> KeyAsync()
            {
                var current = (await LoadAsync(saved.DocNo!))!;
                return new PoCdnKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
            }
            if (rollback)
            {
                var posted = await sut.PostAsync([await KeyAsync()]);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
            }
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeTask = Task.Run(async () =>
            {
                using var observer = BranchStockTransactionLock.Observe(_ =>
                {
                    acquired.TrySetResult();
                    if (!release.Task.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The purchase note close test was not released.");
                });
                await CloseAsync();
            });
            Task<PoCdnOperationResult>? operation = null;
            var waited = false;
            var sourcesFree = true;
            try
            {
                await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
                var key = await KeyAsync();
                operation = rollback ? sut.RollbackAsync([key]) : sut.PostAsync([key]);
                await Task.Delay(500);
                waited = !operation.IsCompleted;
                if (waited)
                {
                    await using var probe = await _factory.CreateDbContextAsync();
                    await using var probeTx = await probe.Database.BeginTransactionAsync();
                    await using var command = probe.Database.GetDbConnection().CreateCommand();
                    command.Transaction = probe.Database.CurrentTransaction!.GetDbTransaction();
                    var no = command.CreateParameter(); no.ParameterName = "@no"; no.Value = saved.DocNo!; command.Parameters.Add(no);
                    var reference = command.CreateParameter(); reference.ParameterName = "@ref"; reference.Value = PoCdnSpRefs.ToVrRefNo(saved.DocNo!); command.Parameters.Add(reference);
                    try
                    {
                        foreach (var sql in new[]
                        {
                            "SELECT DocNo FROM dbo.PoCdn WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE CompanyCode='DEMO' AND BranchCode='HQ' AND DocNo=@no",
                            "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE CompanyCode='DEMO' AND BranchCode='HQ' AND DocNo='PINV01'",
                            "SELECT Id FROM dbo.IvTrxBatch WITH (UPDLOCK,HOLDLOCK,NOWAIT,INDEX(IX_IvTrxBatch_Company_Branch_TrxType_RefNo)) WHERE CompanyCode='DEMO' AND BranchCode='HQ' AND TrxType='VR' AND RefNo=@ref"
                        })
                        {
                            command.CommandText = sql;
                            await command.ExecuteScalarAsync();
                        }
                    }
                    catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 1222)
                    {
                        sourcesFree = false;
                    }
                    finally { await probeTx.RollbackAsync(); }
                }
            }
            finally { release.TrySetResult(); }
            await closeTask.WaitAsync(TimeSpan.FromSeconds(45));
            Assert.NotNull(operation);
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(45));
            Assert.True(waited, $"Purchase note must wait for close (configured={configured}, debit={debit}, rollback={rollback}). Result: {result.ErrorMessage}");
            Assert.True(sourcesFree, "A purchase note waiting for close must not hold purchase or return-batch sources.");
            Assert.False(result.Succeeded);
            Assert.Contains("closed", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(rollback ? PoCdnStatuses.Posted : PoCdnStatuses.New,
                    (await db.PoCdns.SingleAsync(x => x.DocNo == saved.DocNo)).Status);
                Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO1")).ReturnQty);
                Assert.Empty(await db.StockPostings.ToListAsync());
            }
            await ReopenAsync();
            if (!rollback)
            {
                var posted = await sut.PostAsync([await KeyAsync()]);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
            }
            var rolledBack = await sut.RollbackAsync([await KeyAsync()]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
            var reposted = await sut.PostAsync([await KeyAsync()]);
            Assert.True(reposted.Succeeded, reposted.ErrorMessage);
            await CloseAsync();
            var blocked = await sut.RollbackAsync([await KeyAsync()]);
            Assert.False(blocked.Succeeded);
            Assert.Contains("closed", blocked.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await ReopenAsync();
        }
    }


    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_financial_purchase_note_busy_sources_and_failure_are_atomic()
    {
        await PrepareScratchAsync();
        var sut = CreateSut(missingCostService: "none");
        var saved = await sut.SaveNewAsync(CNRequest());
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        async Task<PoCdnKeyedRequest> KeyAsync()
        {
            var note = (await LoadAsync(saved.DocNo!))!;
            return new PoCdnKeyedRequest { DocNo = note.DocNo, RowVersion = note.RowVersion };
        }
        async Task AssertStateAsync(string status)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(status, (await db.PoCdns.SingleAsync(x => x.DocNo == saved.DocNo)).Status);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO1")).ReturnQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
            Assert.Empty(await db.StockValuationFacts.ToListAsync());
        }
        async Task AssertBusyAsync(string sql, bool rollback = false)
        {
            await using var holder = await _factory.CreateDbContextAsync();
            await using var tx = await holder.Database.BeginTransactionAsync();
            await using var command = holder.Database.GetDbConnection().CreateCommand();
            command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = sql;
            var no = command.CreateParameter(); no.ParameterName = "@no"; no.Value = saved.DocNo!; command.Parameters.Add(no);
            var reference = command.CreateParameter(); reference.ParameterName = "@ref"; reference.Value = PoCdnSpRefs.ToVrRefNo(saved.DocNo!); command.Parameters.Add(reference);
            await command.ExecuteNonQueryAsync();
            var key = await KeyAsync();
            var operation = rollback ? sut.RollbackAsync([key]) : sut.PostAsync([key]);
            var returnedWhileHeld = false;
            try { returnedWhileHeld = await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(3))) == operation; }
            finally { await tx.RollbackAsync(); }
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(returnedWhileHeld, "Busy purchase or epoch evidence must be refused without waiting under the branch lock.");
            Assert.False(result.Succeeded);
            Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        }
        await AssertBusyAsync("SELECT DocNo FROM dbo.PoCdn WITH (UPDLOCK,HOLDLOCK) WHERE CompanyCode='DEMO' AND BranchCode='HQ' AND DocNo=@no");
        await AssertBusyAsync("SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK,HOLDLOCK) WHERE CompanyCode='DEMO' AND BranchCode='HQ' AND DocNo='PINV01'");
        await AssertBusyAsync("SELECT Id FROM dbo.IvTrxBatch WITH (UPDLOCK,HOLDLOCK,INDEX(IX_IvTrxBatch_Company_Branch_TrxType_RefNo)) WHERE CompanyCode='DEMO' AND BranchCode='HQ' AND TrxType='VR' AND RefNo=@ref");
        await AssertStateAsync(PoCdnStatuses.New);
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
        await AssertBusyAsync("UPDATE dbo.StockLedgerEpoch SET ActivatedBy=ActivatedBy WHERE CompanyCode='DEMO' AND BranchCode='HQ' AND Status='ACTIVE'");
        await AssertStateAsync(PoCdnStatuses.New);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.StockLedgerEpochs.Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ")
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "RETIRED"));

        async Task RejectStatusWriteAsync(bool posting)
        {
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var safeNo = saved.DocNo!.Replace("'", "''", StringComparison.Ordinal);
                var status = posting ? PoCdnStatuses.Posted : PoCdnStatuses.New;
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE dbo.PoCdn WITH NOCHECK ADD CONSTRAINT TestRejectPurchaseNote CHECK (DocNo <> N'{safeNo}' OR Status <> N'{status}')");
            }
            try
            {
                var result = posting ? await sut.PostAsync([await KeyAsync()]) : await sut.RollbackAsync([await KeyAsync()]);
                Assert.False(result.Succeeded);
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE dbo.PoCdn DROP CONSTRAINT TestRejectPurchaseNote");
            }
            await AssertStateAsync(posting ? PoCdnStatuses.New : PoCdnStatuses.Posted);
        }
        await RejectStatusWriteAsync(posting: true);
        var postKey = await KeyAsync();
        var posts = await Task.WhenAll(sut.PostAsync([postKey]), sut.PostAsync([postKey])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, x => x.Succeeded);
        Assert.Single(posts, x => !x.Succeeded);
        await AssertStateAsync(PoCdnStatuses.Posted);
        await AssertBusyAsync("SELECT DocNo FROM dbo.PoCdn WITH (UPDLOCK,HOLDLOCK) WHERE CompanyCode='DEMO' AND BranchCode='HQ' AND DocNo=@no", rollback: true);
        await AssertBusyAsync("SELECT Id FROM dbo.IvTrxBatch WITH (UPDLOCK,HOLDLOCK,INDEX(IX_IvTrxBatch_Company_Branch_TrxType_RefNo)) WHERE CompanyCode='DEMO' AND BranchCode='HQ' AND TrxType='VR' AND RefNo=@ref", rollback: true);
        await AssertStateAsync(PoCdnStatuses.Posted);
        await RejectStatusWriteAsync(posting: false);
        var rollbackKey = await KeyAsync();
        var rollbacks = await Task.WhenAll(sut.RollbackAsync([rollbackKey]), sut.RollbackAsync([rollbackKey])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, x => x.Succeeded);
        Assert.Single(rollbacks, x => !x.Succeeded);
        await AssertStateAsync(PoCdnStatuses.New);
    }

    private async Task PrepareScratchAsync()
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
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString).Options;
        _factory = new TestDbContextFactory(options);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();
        await InitializeAsync();
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_active_ledger_missing_financial_cdn_costing_refuses_atomically()
    {
        await PrepareScratchAsync();
        var sut = CreateSut();
        async Task<string> SaveAsync(bool debit, bool post)
        {
            var supplierNo = Guid.NewGuid().ToString("N")[..12];
            var request = debit ? CNRequest(reasonCode: "FREIGHT_ADJUSTMENT", supplierDocNo: supplierNo) : CNRequest(supplierDocNo: supplierNo);
            if (debit)
            {
                request.Type = "DN";
                request.InvNo = null;
                request.Lines![0].InvLineNo = null;
            }
            var saved = await sut.SaveNewAsync(request);
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            if (post)
            {
                var note = (await LoadAsync(saved.DocNo!))!;
                var result = await sut.PostAsync([new PoCdnKeyedRequest { DocNo = note.DocNo, RowVersion = note.RowVersion }]);
                Assert.True(result.Succeeded, result.ErrorMessage);
            }
            return saved.DocNo!;
        }
        var cnDraft = await SaveAsync(debit: false, post: false);
        var cnPosted = await SaveAsync(debit: false, post: true);
        var dnDraft = await SaveAsync(debit: true, post: false);
        var dnPosted = await SaveAsync(debit: true, post: true);
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
        async Task<PoCdnKeyedRequest> KeyAsync(string docNo)
        {
            var note = (await LoadAsync(docNo))!;
            return new PoCdnKeyedRequest { DocNo = docNo, RowVersion = note.RowVersion };
        }
        async Task AssertStateAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var statuses = await db.PoCdns.AsNoTracking().ToDictionaryAsync(n => n.DocNo, n => n.Status);
            Assert.Equal("NEW", statuses[cnDraft]);
            Assert.Equal("POSTED", statuses[cnPosted]);
            Assert.Equal("NEW", statuses[dnDraft]);
            Assert.Equal("POSTED", statuses[dnPosted]);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO1")).ReturnQty);
            Assert.Empty(await db.StockPostings.ToListAsync());
            Assert.Empty(await db.StockValuationFacts.ToListAsync());
        }
        foreach (var (docNo, rollback) in new[] { (cnDraft, false), (cnPosted, true), (dnDraft, false), (dnPosted, true) })
        {
            var key = await KeyAsync(docNo);
            var result = rollback ? await sut.RollbackAsync([key]) : await sut.PostAsync([key]);
            Assert.False(result.Succeeded);
            Assert.Contains("costing services", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await AssertStateAsync();
        }
        await using (var db = await _factory.CreateDbContextAsync())
            await db.PoCdns.Where(n => n.DocNo == cnPosted).ExecuteUpdateAsync(u => u.SetProperty(n => n.ReturnStock, true));
        try
        {
            var orphan = await sut.RollbackAsync([await KeyAsync(cnPosted)]);
            Assert.False(orphan.Succeeded);
            Assert.Contains("vendor return", orphan.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.PoCdns.Where(n => n.DocNo == cnPosted).ExecuteUpdateAsync(u => u.SetProperty(n => n.ReturnStock, false));
        }
        await AssertStateAsync();
        var busyKey = await KeyAsync(dnDraft);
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
        var duplicateKey = await KeyAsync(dnDraft);
        var duplicates = await Task.WhenAll(sut.PostAsync([duplicateKey]), sut.PostAsync([duplicateKey])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.All(duplicates, x => Assert.False(x.Succeeded));
        await AssertStateAsync();

        // When the legacy note gets the epoch range first, activation must wait
        // until that note has either committed or rolled back.
        await using (var db = await _factory.CreateDbContextAsync())
            await db.StockLedgerEpochs.Where(e => e.CompanyCode == "DEMO" && e.BranchCode == "HQ")
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.Status, "RETIRED"));
        var checkedEpoch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var resume = new ManualResetEventSlim())
        {
            sut.TestHookAfterLegacyCostingCheck = () =>
            {
                checkedEpoch.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The legacy costing check was not released.");
            };
            var key = await KeyAsync(dnDraft);
            var legacyPost = Task.Run(() => sut.PostAsync([key]));
            Task? activation = null;
            var waited = false;
            try
            {
                await checkedEpoch.Task.WaitAsync(TimeSpan.FromSeconds(20));
                activation = Task.Run(async () =>
                {
                    await using var db = await _factory.CreateDbContextAsync();
                    activationStarted.TrySetResult();
                    await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
                });
                await activationStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await Task.Delay(500);
                waited = !activation.IsCompleted;
            }
            finally { resume.Set(); }
            try
            {
                var posted = await legacyPost.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(posted.Succeeded, posted.ErrorMessage);
                Assert.NotNull(activation);
                await activation.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(waited, "Ledger activation must wait for the legacy note transaction.");
            }
            finally { sut.TestHookAfterLegacyCostingCheck = null; }
        }
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal("POSTED", (await final.PoCdns.SingleAsync(n => n.DocNo == dnDraft)).Status);
        Assert.Equal(1, await final.StockLedgerEpochs.CountAsync(e => e.CompanyCode == "DEMO" && e.BranchCode == "HQ" && e.Status == "ACTIVE"));
        Assert.Empty(await final.StockPostings.ToListAsync());
    }

    [Fact]
    public async Task Credit_note_against_a_posted_invoice_saves_as_new()
    {
        var sut = CreateSut();

        var result = await sut.SaveNewAsync(CNRequest(qty: 2m));

        Assert.True(result.Succeeded, result.ErrorMessage);
        var saved = await LoadAsync(result.DocNo!);
        Assert.NotNull(saved);
        Assert.Equal("NEW", saved!.Status);
        Assert.Equal("PCN2609-0001", saved.DocNo);
        // 2 x 100 net + 6% tax = 212.
        Assert.Equal(212m, saved.TotAmnt);
        Assert.Equal(200m, saved.GrossAmnt);
        Assert.Equal(12m, saved.Taxes);
        Assert.Equal(1, saved.Details.Count);
        Assert.Equal((short)1, saved.Details.First().InvLineNo!.Value);
    }

    [Fact]
    public async Task Future_purchase_credit_note_stays_draft_until_business_date()
    {
        var sut = CreateSut();
        var request = CNRequest();
        request.DocDate = FixedToday.AddDays(1);

        var save = await sut.SaveNewAsync(request);
        Assert.True(save.Succeeded, save.ErrorMessage);
        var saved = await LoadAsync(save.DocNo!);
        var post = await sut.PostAsync([new PoCdnKeyedRequest
        {
            DocNo = saved!.DocNo,
            RowVersion = saved.RowVersion
        }]);

        Assert.False(post.Succeeded);
        Assert.Contains("business date", post.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("NEW", (await LoadAsync(saved.DocNo))!.Status);
    }

    [Fact]
    public async Task Credit_note_without_an_invoice_is_rejected()
    {
        var sut = CreateSut();

        var result = await sut.SaveNewAsync(CNRequest(invNo: null, invLineNo: null, taxGroup: "SR"));

        Assert.False(result.Succeeded);
        Assert.Contains("requires a referenced purchase invoice", result.ErrorMessage);
    }

    [Fact]
    public async Task Credit_note_against_an_unposted_invoice_is_rejected()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv = await db.PoInvoices.FirstAsync(x => x.DocNo == "PINV01");
            inv.Status = "NEW";
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var result = await sut.SaveNewAsync(CNRequest());

        Assert.False(result.Succeeded);
        Assert.Contains("must be POSTED", result.ErrorMessage);
    }

    [Fact]
    public async Task Credit_note_against_an_invoice_of_another_vendor_is_rejected()
    {
        var sut = CreateSut();

        var result = await sut.SaveNewAsync(CNRequest(vendorCode: "VEND02"));

        Assert.False(result.Succeeded);
        Assert.Contains("different vendor", result.ErrorMessage);
    }

    // ─────────────────────────── Save: supplier document (C2/C14/C16) ───────────────────────────

    [Fact]
    public async Task Duplicate_supplier_document_is_rejected()
    {
        var sut = CreateSut();
        var first = await sut.SaveNewAsync(CNRequest(supplierDocNo: "SUP-DUP"));
        Assert.True(first.Succeeded, first.ErrorMessage);

        var second = await sut.SaveNewAsync(CNRequest(supplierDocNo: "SUP-DUP"));

        Assert.False(second.Succeeded);
        Assert.Contains("is already recorded on", second.ErrorMessage);
    }

    [Fact]
    public async Task The_same_supplier_document_for_another_vendor_is_allowed()
    {
        var sut = CreateSut();
        Assert.True((await sut.SaveNewAsync(CNRequest(supplierDocNo: "SUP-X"))).Succeeded);

        var other = await sut.SaveNewAsync(CNRequest(supplierDocNo: "SUP-X", vendorCode: "VEND02"));

        // VEND02 has no posted invoice, so this must fail on the invoice rule — not on the
        // supplier-document rule, which is per-vendor.
        Assert.False(other.Succeeded);
        Assert.DoesNotContain("already recorded", other.ErrorMessage);
    }

    [Fact]
    public async Task Supplier_document_date_is_required_when_a_number_is_entered()
    {
        var sut = CreateSut();
        var request = CNRequest(supplierDocNo: "SUP-NODATE");
        request.SupplierDocDate = null;

        var result = await sut.SaveNewAsync(request);

        Assert.False(result.Succeeded);
        Assert.Contains("Supplier document date is required", result.ErrorMessage);
    }

    [Fact]
    public async Task External_document_must_not_repeat_the_supplier_document()
    {
        var sut = CreateSut();

        var result = await sut.SaveNewAsync(
            CNRequest(supplierDocNo: "SUP-SAME", externalDocNo: "SUP-SAME"));

        Assert.False(result.Succeeded);
        Assert.Contains("must not repeat the supplier document number", result.ErrorMessage);
    }

    // ─────────────────────────── Save: vendor controls (C13/C15) ───────────────────────────

    [Fact]
    public async Task A_suspended_vendor_blocks_save()
    {
        var sut = CreateSut();

        var result = await sut.SaveNewAsync(CNRequest(vendorCode: "VENDSUS"));

        Assert.False(result.Succeeded);
        Assert.Contains("is suspended", result.ErrorMessage);
    }

    [Fact]
    public async Task An_inactive_vendor_blocks_save()
    {
        var sut = CreateSut();

        var result = await sut.SaveNewAsync(CNRequest(vendorCode: "VENDINACT"));

        Assert.False(result.Succeeded);
        Assert.Contains("is inactive", result.ErrorMessage);
    }

    [Fact]
    public async Task Vendor_defaults_flag_a_suspended_vendor_as_blocked_for_save()
    {
        var sut = CreateSut();

        var result = await sut.GetVendorDefaultsAsync("VENDSUS", FixedToday);

        Assert.True(result.Succeeded);
        Assert.True(result.VendorDefaults!.Suspended);
        Assert.True(result.VendorDefaults.BlockedForSave);
    }

    // ─────────────────────────── Save: reason code + internal adjustment (C9/C44) ───────────────────────────

    [Fact]
    public async Task A_debit_note_reason_from_the_credit_note_taxonomy_is_rejected()
    {
        var sut = CreateSut();
        var request = CNRequest(reasonCode: "RETURN");
        request.Type = "DN";
        request.InvNo = null;
        request.Lines![0].InvLineNo = null;

        var result = await sut.SaveNewAsync(request);

        Assert.False(result.Succeeded);
        Assert.Contains("not valid for a DN", result.ErrorMessage);
    }

    [Fact]
    public async Task Internal_adjustment_requires_its_own_permission()
    {
        var sut = CreateSut(DenyingInternalAdjustment());

        var result = await sut.SaveNewAsync(
            CNRequest(supplierDocNo: null, reasonCode: "INTERNAL_ADJUSTMENT", remarks: "Reason"));

        Assert.False(result.Succeeded);
        Assert.Contains("not authorized to use INTERNAL_ADJUSTMENT", result.ErrorMessage);
    }

    [Fact]
    public async Task Internal_adjustment_requires_remarks()
    {
        var sut = CreateSut();

        var result = await sut.SaveNewAsync(
            CNRequest(supplierDocNo: null, reasonCode: "INTERNAL_ADJUSTMENT", remarks: null));

        Assert.False(result.Succeeded);
        Assert.Contains("Remarks are required for an internal adjustment", result.ErrorMessage);
    }

    [Fact]
    public async Task Internal_adjustment_saves_with_a_blank_supplier_document()
    {
        var sut = CreateSut();

        var result = await sut.SaveNewAsync(
            CNRequest(supplierDocNo: null, reasonCode: "INTERNAL_ADJUSTMENT", remarks: "Management adjustment"));

        Assert.True(result.Succeeded, result.ErrorMessage);
        var saved = await LoadAsync(result.DocNo!);
        Assert.Null(saved!.SupplierDocNo);
    }

    [Fact]
    public async Task A_blank_supplier_document_is_rejected_for_a_normal_reason()
    {
        var sut = CreateSut();

        var result = await sut.SaveNewAsync(CNRequest(supplierDocNo: null));

        Assert.False(result.Succeeded);
        Assert.Contains("Supplier document number is required", result.ErrorMessage);
    }

    [Fact]
    public async Task An_unknown_reason_code_is_rejected()
    {
        var sut = CreateSut();

        var result = await sut.SaveNewAsync(CNRequest(reasonCode: "NOT_A_REASON"));

        Assert.False(result.Succeeded);
        Assert.Contains("not valid for a CN", result.ErrorMessage);
    }

    // ─────────────────────────── Save: line contract (C30/C46/C38) ───────────────────────────

    [Fact]
    public async Task A_zero_unit_price_on_a_normal_line_is_rejected()
    {
        var sut = CreateSut();

        var result = await sut.SaveNewAsync(CNRequest(unitPrice: 0m));

        Assert.False(result.Succeeded);
        Assert.Contains("unit price must be greater than zero", result.ErrorMessage);
    }

    [Fact]
    public async Task A_line_without_a_resolvable_item_is_rejected()
    {
        var sut = CreateSut();
        var request = CNRequest();
        request.Lines![0].ICode = "MISSING";
        request.Lines[0].InvLineNo = null;

        var result = await sut.SaveNewAsync(request);

        Assert.False(result.Succeeded);
        Assert.Contains("was not found", result.ErrorMessage);
    }

    // ─────────────────────────── Save: source-line ceilings (C34) ───────────────────────────

    [Fact]
    public async Task A_quantity_line_beyond_the_invoice_line_is_rejected()
    {
        var sut = CreateSut();

        // Invoice line 1 is 10 units; reason RETURN is quantity-capped, so 11 must fail.
        var result = await sut.SaveNewAsync(CNRequest(qty: 11m, reasonCode: "RETURN"));

        Assert.False(result.Succeeded);
        Assert.Contains("exceeds the invoice line remaining", result.ErrorMessage);
    }

    [Fact]
    public async Task A_quantity_line_exactly_at_the_invoice_line_is_accepted()
    {
        var sut = CreateSut();

        var result = await sut.SaveNewAsync(CNRequest(qty: 10m, reasonCode: "RETURN"));

        Assert.True(result.Succeeded, result.ErrorMessage);
    }

    [Fact]
    public async Task Source_line_consumption_by_another_credit_note_reduces_the_ceiling()
    {
        var sut = CreateSut();
        var first = await sut.SaveNewAsync(CNRequest(qty: 7m, reasonCode: "RETURN", supplierDocNo: "SUP-A"));
        Assert.True(first.Succeeded, first.ErrorMessage);

        // 7 already consumed of 10 → only 3 remain.
        var second = await sut.SaveNewAsync(CNRequest(qty: 4m, reasonCode: "RETURN", supplierDocNo: "SUP-B"));
        Assert.False(second.Succeeded);
        Assert.Contains("exceeds the invoice line remaining", second.ErrorMessage);

        var fits = await sut.SaveNewAsync(CNRequest(qty: 3m, reasonCode: "RETURN", supplierDocNo: "SUP-C"));
        Assert.True(fits.Succeeded, fits.ErrorMessage);
    }

    // ─────────────────────────── Save: reservation (C3) ───────────────────────────

    [Fact]
    public async Task A_credit_note_beyond_the_remaining_line_value_is_rejected()
    {
        var sut = CreateSut();
        var first = await sut.SaveNewAsync(CNRequest(qty: 6m, unitPrice: 100m));
        Assert.True(first.Succeeded, first.ErrorMessage);

        // PRICE_ADJUSTMENT is value-capped (C34). Line 1 nets 1000; the first CN consumed 600,
        // so the second is refused by the *source-line* ceiling. That gate is deliberately more
        // specific than the document-level reservation and reports first.
        var second = await sut.SaveNewAsync(CNRequest(qty: 6m, unitPrice: 100m, supplierDocNo: "SUP-CN-2"));

        Assert.False(second.Succeeded);
        Assert.Contains("source-line value", second.ErrorMessage);
    }

    [Fact]
    public async Task Deleting_a_draft_releases_the_reservation()
    {
        var sut = CreateSut();
        var first = await sut.SaveNewAsync(CNRequest(qty: 6m));
        Assert.True(first.Succeeded, first.ErrorMessage);

        var saved = await LoadAsync(first.DocNo!);
        var deleted = await sut.DeleteAsync([new PoCdnKeyedRequest
        {
            DocNo = first.DocNo!,
            RowVersion = saved!.RowVersion
        }]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);

        var second = await sut.SaveNewAsync(CNRequest(qty: 6m, supplierDocNo: "SUP-CN-2"));
        Assert.True(second.Succeeded, second.ErrorMessage);
    }

    // ─────────────────────────── Currency (C18) ──────────────────────────────

    [Fact]
    public async Task A_foreign_currency_with_no_rate_window_fails_closed()
    {
        var sut = CreateSut();

        var result = await sut.ResolveCurrencyRateAsync("GBP", FixedToday);

        Assert.False(result.Succeeded);
        Assert.Contains("No currency rate for GBP", result.ErrorMessage);
    }

    [Fact]
    public async Task A_credit_note_rejects_a_currency_that_differs_from_the_invoice()
    {
        var sut = CreateSut();
        var request = CNRequest();
        request.Currency = "USD";

        // C18: the invoice currency governs. Reject the conflict rather than silently overriding,
        // so the operator is told their choice was discarded.
        var result = await sut.SaveNewAsync(request);

        Assert.False(result.Succeeded);
        Assert.Contains("does not match the currency MYR of invoice PINV01", result.ErrorMessage);
    }

    [Fact]
    public async Task A_credit_note_with_a_blank_currency_inherits_the_invoice_currency()
    {
        var sut = CreateSut();
        var request = CNRequest();
        request.Currency = null;

        var result = await sut.SaveNewAsync(request);

        Assert.True(result.Succeeded, result.ErrorMessage);
        var saved = await LoadAsync(result.DocNo!);
        Assert.Equal("MYR", saved!.Currency);
    }

    // ─────────────────────────── Lifecycle (C21/C39) ───────────────────────────

    [Fact]
    public async Task A_posted_document_cannot_be_edited()
    {
        var sut = CreateSut();
        var saved = await LoadAsync((await sut.SaveNewAsync(CNRequest())).DocNo!);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var doc = await db.PoCdns.FirstAsync(x => x.DocNo == saved!.DocNo);
            doc.Status = "POSTED";
            await db.SaveChangesAsync();
        }

        var reread = await LoadAsync(saved!.DocNo);
        var updateRequest = CNRequest(qty: 2m);
        updateRequest.RowVersion = reread!.RowVersion;
        var result = await sut.UpdateAsync(saved.DocNo, updateRequest);

        Assert.False(result.Succeeded);
        Assert.Contains("Only NEW documents can be edited", result.ErrorMessage);
    }

    [Fact]
    public async Task Posting_a_value_only_credit_note_sets_posted_without_a_vendor_return()
    {
        var sut = CreateSut();
        var saved = await LoadAsync((await sut.SaveNewAsync(CNRequest())).DocNo!);

        var result = await sut.PostAsync([new PoCdnKeyedRequest
        {
            DocNo = saved!.DocNo,
            RowVersion = saved.RowVersion
        }]);

        Assert.True(result.Succeeded, result.ErrorMessage);
        var posted = await LoadAsync(saved.DocNo);
        Assert.Equal("POSTED", posted!.Status);
        Assert.Null(posted.VrBatchNo);
        Assert.NotNull(posted.PostedDate);
    }

    [Fact]
    public async Task Posting_a_debit_note_with_no_invoice_is_allowed()
    {
        var sut = CreateSut();
        var request = CNRequest(reasonCode: "FREIGHT_ADJUSTMENT", supplierDocNo: "SUP-DN-1");
        request.Type = "DN";
        request.InvNo = null;
        request.Lines![0].InvLineNo = null;

        var save = await sut.SaveNewAsync(request);
        Assert.True(save.Succeeded, save.ErrorMessage);

        var saved = await LoadAsync(save.DocNo!);
        var post = await sut.PostAsync([new PoCdnKeyedRequest
        {
            DocNo = saved!.DocNo,
            RowVersion = saved.RowVersion
        }]);

        Assert.True(post.Succeeded, post.ErrorMessage);
        Assert.Equal("POSTED", (await LoadAsync(saved.DocNo))!.Status);
    }

    [Fact]
    public async Task Rollback_returns_the_document_to_new_and_keeps_the_reservation()
    {
        var sut = CreateSut();
        var saved = await LoadAsync((await sut.SaveNewAsync(CNRequest(qty: 6m))).DocNo!);
        await sut.PostAsync([new PoCdnKeyedRequest { DocNo = saved!.DocNo, RowVersion = saved.RowVersion }]);

        var posted = await LoadAsync(saved.DocNo);
        var rollback = await sut.RollbackAsync([new PoCdnKeyedRequest
        {
            DocNo = posted!.DocNo,
            RowVersion = posted.RowVersion
        }]);

        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        Assert.Equal("NEW", (await LoadAsync(posted.DocNo))!.Status);

        // C39: the rolled-back draft still consumes the invoice, so a second 6 cannot be added.
        var second = await sut.SaveNewAsync(CNRequest(qty: 6m, supplierDocNo: "SUP-CN-9"));
        Assert.False(second.Succeeded);
    }

    [Fact]
    public async Task Posting_an_already_posted_document_is_rejected()
    {
        var sut = CreateSut();
        var saved = await LoadAsync((await sut.SaveNewAsync(CNRequest())).DocNo!);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var doc = await db.PoCdns.FirstAsync(x => x.DocNo == saved!.DocNo);
            doc.Status = "POSTED";
            await db.SaveChangesAsync();
        }

        var reread = await LoadAsync(saved!.DocNo);
        var result = await sut.PostAsync([new PoCdnKeyedRequest
        {
            DocNo = saved.DocNo,
            RowVersion = reread!.RowVersion
        }]);

        Assert.False(result.Succeeded);
        Assert.Contains("Only NEW documents can be posted", result.ErrorMessage);
    }

    // ─────────────────────────── Invoice picker / copy (C5/C24/C34) ───────────────────────────

    [Fact]
    public async Task Invoice_lines_report_the_remaining_after_other_credit_notes()
    {
        var sut = CreateSut();
        var first = await sut.SaveNewAsync(CNRequest(qty: 4m, reasonCode: "RETURN"));
        Assert.True(first.Succeeded, first.ErrorMessage);

        var result = await sut.GetInvoiceLinesAsync("PINV01", null);

        Assert.True(result.Succeeded);
        var line = Assert.Single(result.InvoiceLinePickerRows);
        Assert.Equal(10m, line.StdQty);
        Assert.Equal(6m, line.RemainingStdQty);
    }

    [Fact]
    public async Task Copy_from_invoice_produces_a_purchase_credit_note_not_a_quantity_correction()
    {
        var sut = CreateSut();

        var result = await sut.CopyFromInvoiceAsync("PINV01");

        Assert.True(result.Succeeded, result.ErrorMessage);
        var doc = result.Document!;
        Assert.Equal("CN", doc.Type);
        Assert.Equal("PINV01", doc.InvNo);
        Assert.False(doc.ReturnStock);
        Assert.Equal("VEND01", doc.VendorCode);
        Assert.All(doc.Lines, l => Assert.NotNull(l.InvLineNo));
    }

    [Fact]
    public async Task Copy_from_invoice_rejects_an_unposted_invoice()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv = await db.PoInvoices.FirstAsync(x => x.DocNo == "PINV01");
            inv.Status = "NEW";
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var result = await sut.CopyFromInvoiceAsync("PINV01");

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task Typed_search_requires_family_access_and_a_vendor()
    {
        var denied = AlwaysAllowed();
        denied.Setup(x => x.CanAsync(
                MenuCodes.PurchaseCreditNote, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var sut = CreateSut(denied);

        var unauthorized = await sut.SearchPostedInvoicesAsync("CN", "VEND01", null);
        Assert.False(unauthorized.Succeeded);
        Assert.Equal(PoCdnErrorKind.Authorization, unauthorized.ErrorKind);

        var allowed = CreateSut();
        var missingVendor = await allowed.SearchPostedInvoicesAsync("CN", "  ", null);
        Assert.False(missingVendor.Succeeded);

        var rows = await allowed.SearchPostedInvoicesAsync("DN", "VEND01", null);
        Assert.True(rows.Succeeded, rows.ErrorMessage);
        var found = Assert.Single(rows.InvoicePickerRows);
        Assert.Equal("PINV01", found.InvNo);
        Assert.Equal("MYR", found.Currency);
    }

    [Fact]
    public async Task Typed_search_finds_internal_and_supplier_invoice_numbers_and_rejects_other_vendors()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv = await db.PoInvoices.FirstAsync(x => x.DocNo == "PINV01");
            inv.InvNo = "SUP-INV-77";
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var byInternal = await sut.SearchPostedInvoicesAsync("CN", "VEND01", "PINV01");
        Assert.True(byInternal.Succeeded);
        Assert.Equal("PINV01", Assert.Single(byInternal.InvoicePickerRows).InvNo);
        Assert.Equal("SUP-INV-77", byInternal.InvoicePickerRows[0].SupplierInvNo);

        var bySupplier = await sut.SearchPostedInvoicesAsync("CN", "VEND01", "SUP-INV-77");
        Assert.True(bySupplier.Succeeded);
        Assert.Equal("PINV01", Assert.Single(bySupplier.InvoicePickerRows).InvNo);

        var otherVendor = await sut.SearchPostedInvoicesAsync("CN", "VEND02", "PINV01");
        Assert.True(otherVendor.Succeeded);
        Assert.Empty(otherVendor.InvoicePickerRows);
    }

    [Fact]
    public async Task Typed_search_returns_at_most_fifty_newest_and_search_finds_the_older_invoice()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            for (var i = 1; i <= 51; i++)
            {
                db.PoInvoices.Add(new PoInvoice
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    DocNo = $"PINV{i:D3}-EXTRA",
                    DocDate = new DateTime(2026, 1, 1).AddDays(i),
                    Status = "POSTED",
                    Type = "INV",
                    VendorCode = "VEND02",
                    VendorName = "Beta Supplier",
                    Currency = "MYR",
                    TotAmnt = i,
                    RowVersion = [1]
                });
            }

            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var page = await sut.SearchPostedInvoicesAsync("CN", "VEND02", null);
        Assert.True(page.Succeeded, page.ErrorMessage);
        Assert.Equal(50, page.InvoicePickerRows.Count);
        Assert.DoesNotContain(page.InvoicePickerRows, r => r.InvNo == "PINV001-EXTRA");

        var older = await sut.SearchPostedInvoicesAsync("CN", "VEND02", "PINV001-EXTRA");
        Assert.Equal("PINV001-EXTRA", Assert.Single(older.InvoicePickerRows).InvNo);
    }

    [Fact]
    public async Task Exact_header_resolver_bootstraps_without_vendor_and_rejects_unposted_or_wrong_vendor()
    {
        var sut = CreateSut();
        var ok = await sut.GetPostedInvoiceSourceAsync("CN", "PINV01", null);
        Assert.True(ok.Succeeded, ok.ErrorMessage);
        Assert.Equal("PINV01", ok.PostedInvoiceSource!.InvNo);
        Assert.Equal("VEND01", ok.PostedInvoiceSource.VendorCode);
        Assert.Equal("MYR", ok.PostedInvoiceSource.Currency);

        var wrongVendor = await sut.GetPostedInvoiceSourceAsync("CN", "PINV01", "VEND02");
        Assert.False(wrongVendor.Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var inv = await db.PoInvoices.FirstAsync(x => x.DocNo == "PINV01");
            inv.Status = "NEW";
            await db.SaveChangesAsync();
        }

        var unposted = await sut.GetPostedInvoiceSourceAsync("DN", "PINV01", null);
        Assert.False(unposted.Succeeded);
        Assert.Equal(PoCdnErrorKind.NotFound, unposted.ErrorKind);
    }

    [Fact]
    public async Task Typed_invoice_lines_require_vendor_and_reject_forged_exclude_documents()
    {
        var sut = CreateSut();
        var missingVendor = await sut.GetInvoiceLinesAsync("CN", "PINV01", null, " ");
        Assert.False(missingVendor.Succeeded);

        var wrongVendor = await sut.GetInvoiceLinesAsync("CN", "PINV01", null, "VEND02");
        Assert.False(wrongVendor.Succeeded);

        var dnExclude = await sut.GetInvoiceLinesAsync("DN", "PINV01", "PCN-FORGED", "VEND01");
        Assert.False(dnExclude.Succeeded);

        var forged = await sut.GetInvoiceLinesAsync("CN", "PINV01", "PCN-FORGED", "VEND01");
        Assert.False(forged.Succeeded);

        var first = await sut.SaveNewAsync(CNRequest(qty: 4m, reasonCode: "RETURN"));
        Assert.True(first.Succeeded, first.ErrorMessage);

        var counted = await sut.GetInvoiceLinesAsync("CN", "PINV01", null, "VEND01");
        Assert.True(counted.Succeeded, counted.ErrorMessage);
        Assert.Equal(6m, Assert.Single(counted.InvoiceLinePickerRows).RemainingStdQty);

        var lines = await sut.GetInvoiceLinesAsync("CN", "PINV01", first.DocNo, "VEND01");
        Assert.True(lines.Succeeded, lines.ErrorMessage);
        var row = Assert.Single(lines.InvoiceLinePickerRows);
        Assert.Equal((short)1, row.Line);
        Assert.Equal(10m, row.StdQty);
        Assert.Equal(10m, row.RemainingStdQty);
        Assert.Equal("PO1", row.PoNo);
        Assert.Null(row.UnsupportedSourceFields);
    }

    [Fact]
    public async Task Typed_invoice_lines_flag_unrepresentable_item_discount_levels()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.Set<PoInvoiceDetail>().FirstAsync(x => x.DocNo == "PINV01" && x.Line == 1);
            line.ItemDiscount2 = 5m;
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var result = await sut.GetInvoiceLinesAsync("CN", "PINV01", null, "VEND01");
        Assert.True(result.Succeeded, result.ErrorMessage);
        var row = Assert.Single(result.InvoiceLinePickerRows);
        Assert.Equal(5m, row.ItemDiscount2);
        Assert.Contains("ItemDiscount2", row.UnsupportedSourceFields);
    }

    [Fact]
    public async Task Typed_invoice_lines_do_not_treat_leftover_discount_amount_as_unrepresentable()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.Set<PoInvoiceDetail>().FirstAsync(x => x.DocNo == "PINV01" && x.Line == 1);
            line.Discount = 12m;
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var result = await sut.GetInvoiceLinesAsync("CN", "PINV01", null, "VEND01");
        Assert.True(result.Succeeded, result.ErrorMessage);
        var row = Assert.Single(result.InvoiceLinePickerRows);
        Assert.Equal(12m, row.Discount);
        Assert.Null(row.UnsupportedSourceFields);
    }

    [Fact]
    public async Task Typed_header_and_search_reject_quantity_corrections_and_supplier_numbers_as_doc_no()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PoInvoices.Add(new PoInvoice
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DocNo = "QCN01",
                DocDate = new DateTime(2026, 8, 2),
                Status = "POSTED",
                Type = "CN",
                VendorCode = "VEND01",
                VendorName = "Alpha Supplier",
                Currency = "MYR",
                TotAmnt = 10m,
                InvNo = "PINV01",
                RowVersion = [1]
            });
            var inv = await db.PoInvoices.FirstAsync(x => x.DocNo == "PINV01");
            inv.InvNo = "SUP-INV-99";
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var correction = await sut.GetPostedInvoiceSourceAsync("CN", "QCN01", null);
        Assert.False(correction.Succeeded);
        Assert.Equal(PoCdnErrorKind.NotFound, correction.ErrorKind);

        var supplierAsDoc = await sut.GetPostedInvoiceSourceAsync("CN", "SUP-INV-99", null);
        Assert.False(supplierAsDoc.Succeeded);
        Assert.Equal(PoCdnErrorKind.NotFound, supplierAsDoc.ErrorKind);

        var search = await sut.SearchPostedInvoicesAsync("DN", "VEND01", "QCN01");
        Assert.True(search.Succeeded, search.ErrorMessage);
        Assert.Empty(search.InvoicePickerRows);
    }

    [Fact]
    public async Task Typed_search_dn_access_is_independent_of_credit_note_access()
    {
        var access = AlwaysAllowed();
        access.Setup(x => x.CanAsync(
                MenuCodes.PurchaseDebitNote, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var sut = CreateSut(access);

        var deniedDn = await sut.SearchPostedInvoicesAsync("DN", "VEND01", null);
        Assert.False(deniedDn.Succeeded);
        Assert.Equal(PoCdnErrorKind.Authorization, deniedDn.ErrorKind);

        var allowedCn = await sut.SearchPostedInvoicesAsync("CN", "VEND01", null);
        Assert.True(allowedCn.Succeeded, allowedCn.ErrorMessage);
        Assert.Equal("PINV01", Assert.Single(allowedCn.InvoicePickerRows).InvNo);
    }

    [Fact]
    public async Task Legacy_untyped_line_read_still_reports_remaining_after_other_credit_notes()
    {
        var sut = CreateSut();
        var first = await sut.SaveNewAsync(CNRequest(qty: 4m, reasonCode: "RETURN"));
        Assert.True(first.Succeeded, first.ErrorMessage);

        var result = await sut.GetInvoiceLinesAsync("PINV01", null);
        Assert.True(result.Succeeded);
        Assert.Equal(6m, Assert.Single(result.InvoiceLinePickerRows).RemainingStdQty);
    }

    // ─────────────────────────── Reservation reporting ───────────────────────────

    [Fact]
    public async Task The_reservation_summary_separates_drafts_from_posted_notes()
    {
        var sut = CreateSut();
        var posted = await LoadAsync((await sut.SaveNewAsync(CNRequest(qty: 3m))).DocNo!);
        await sut.PostAsync([new PoCdnKeyedRequest { DocNo = posted!.DocNo, RowVersion = posted.RowVersion }]);
        await sut.SaveNewAsync(CNRequest(qty: 2m, supplierDocNo: "SUP-CN-DRAFT"));

        var result = await sut.GetInvoiceReservationsAsync("PINV01", null);

        Assert.True(result.Succeeded);
        var summary = result.Reservations!;
        Assert.Equal(1060m, summary.InvoiceTotal);
        // Totals are tax-inclusive so they compare like-for-like with the invoice total:
        // 3 x 100 + 6% = 318, 2 x 100 + 6% = 212.
        Assert.Equal(318m, summary.PostedCnTotal);
        Assert.Equal(212m, summary.DraftCnTotal);
        Assert.Equal(530m, summary.Remaining);
        Assert.False(summary.OverReserved);
        Assert.Contains(summary.Rows, r => r.IsDraft);
    }
}
