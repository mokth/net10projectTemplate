using ErpWeb.Core.Admin;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Security;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.Subcon;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Entities.Subcon;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Tests.Inventory.Transaction;
using ErpWeb.Tests.Procurement.Transaction;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Subcon;

[Collection("SubconSqlServer")]
[Trait(TestCategories.Name, TestCategories.Subcon)]
[Trait(TestCategories.Name, TestCategories.SqlServer)]
public sealed class SubconSqlServerConcurrencyTests : IAsyncLifetime
{
    private const string TestConnectionKey = "SqlServerTestConnection";
    private static readonly DateTime Today = new(2026, 8, 26);

    private string? _connectionString;
    private string? _sqlSetupFailure;
    private IDbContextFactory<AppDbContext>? _factory;
    private string _company = string.Empty;
    private const string Branch = "HQ";

    private static bool RequireSqlServer =>
        string.Equals(
            Environment.GetEnvironmentVariable("ERPWEB_REQUIRE_SQLSERVER_TESTS"),
            "1",
            StringComparison.Ordinal);

    public async Task InitializeAsync()
    {
        _connectionString = GetSqlServerConnectionString();
        if (_connectionString is null)
        {
            _sqlSetupFailure = "ConnectionStrings__SqlServerTestConnection is not configured in the test process.";
            return;
        }
        if (!IsScratchDatabase(_connectionString))
        {
            _sqlSetupFailure = "The connection string is invalid or its explicitly named database does not contain 'test'. Use only a disposable test catalog.";
            return;
        }
        _sqlSetupFailure = ProbeSqlServerConnection(_connectionString);
        if (_sqlSetupFailure is not null)
        {
            return;
        }

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(_connectionString)
            .Options;
        _factory = new SqlServerTestDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();

        // The scratch catalog retains inventory/ledger evidence across test runs. Never reuse a prior tenant.
        for (var attempt = 0; attempt < 128; attempt++)
        {
            var candidate = "SC" + Guid.NewGuid().ToString("N")[..3].ToUpperInvariant();
            if (!await db.Companies.AnyAsync(c => c.CompanyCode == candidate))
            {
                _company = candidate;
                break;
            }
        }
        if (_company.Length == 0)
            throw new InvalidOperationException("Could not allocate a fresh Subcon test company; use a new disposable catalog.");

        await InventoryLedgerTestFixture.SeedCompanyAsync(db, _company);
        await InventoryLedgerTestFixture.SeedActiveEpochAsync(db, _company, Branch);

        db.PoSuppliers.Add(new PoSupplier
        {
            CompanyCode = _company,
            BranchCode = Branch,
            SuppCode = "SUP01",
            SuppName = "Subcon Vendor",
            IsActive = true
        });
        db.IvWarehouses.AddRange(
            new IvWarehouse
            {
                CompanyCode = _company,
                BranchCode = Branch,
                WarehouseCode = "MAIN",
                WarehouseDesc = "Main Store",
                WarehouseType = "NORMAL",
                IsActive = true
            },
            new IvWarehouse
            {
                CompanyCode = _company,
                BranchCode = Branch,
                WarehouseCode = "SUBCON",
                WarehouseDesc = "Subcontractor Custody",
                WarehouseType = SubconCustodyConstants.CustodyWarehouseType,
                IsActive = true
            });
        db.IvLocations.AddRange(
            new IvLocation
            {
                CompanyCode = _company,
                BranchCode = Branch,
                WarehouseCode = "MAIN",
                LocCode = "BIN1",
                LocDesc = "Bin 1",
                IsActive = true
            },
            new IvLocation
            {
                CompanyCode = _company,
                BranchCode = Branch,
                WarehouseCode = "SUBCON",
                LocCode = "SUP01",
                LocDesc = "SUP01 Custody Bin",
                IsActive = true
            });
        db.MsUoms.Add(new MsUom
        {
            CompanyCode = _company,
            UomCode = "PCS",
            UomDesc = "Pieces",
            IsActive = true
        });
        db.IvClasses.Add(new IvClass { CompanyCode = _company, IClassCode = "RAW", IsActive = true });
        db.IvStatuses.Add(new IvStatus { CompanyCode = _company, IStatus = "ACTIVE", IsActive = true });
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = _company,
            ICode = "RM1",
            IDesc = "Metal plate",
            IClassCode = "RAW",
            StdUom = "PCS",
            StockControl = true,
            LotControl = false,
            DefWarehouse = "MAIN",
            DefLocation = "BIN1",
            IsActive = true,
            PurchasePrice = 5m
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        if (_factory is null || _company.Length == 0)
        {
            return;
        }

        await using var db = await _factory.CreateDbContextAsync();
        var allocs = await db.SubconCustodyAllocations.Where(x => x.CompanyCode == _company).ToListAsync();
        db.SubconCustodyAllocations.RemoveRange(allocs);
        var links = await db.SubconPostingLinks.Where(x => x.CompanyCode == _company).ToListAsync();
        db.SubconPostingLinks.RemoveRange(links);
        var maps = await db.SubconSupplierCustodyMaps.Where(x => x.CompanyCode == _company).ToListAsync();
        db.SubconSupplierCustodyMaps.RemoveRange(maps);
        var policies = await db.SubconPolicies.Where(x => x.CompanyCode == _company).ToListAsync();
        db.SubconPolicies.RemoveRange(policies);

        var receipts = await db.SubconReceipts.Include(x => x.Lines)
            .Where(x => x.CompanyCode == _company)
            .ToListAsync();
        db.SubconReceiptLines.RemoveRange(receipts.SelectMany(x => x.Lines));
        db.SubconReceipts.RemoveRange(receipts);

        var dispatches = await db.SubconDispatches.Include(x => x.Lines)
            .Where(x => x.CompanyCode == _company)
            .ToListAsync();
        db.SubconDispatchLines.RemoveRange(dispatches.SelectMany(x => x.Lines));
        db.SubconDispatches.RemoveRange(dispatches);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Subcon_po_reference_sql_post_partial_receive_and_rollback_preserve_commercial_balance()
    {
        if (SkipWithoutSqlServer()) return;
        await SeedOpeningStockWacAsync(100m, 5m);
        await SeedSubconPoAsync();
        var (svc, _) = CreateLiveService();
        await EnableLivePolicyAsync(svc);
        var pick = Assert.Single((await svc.SearchPoLinesAsync("PO-SERVICE")).PoLines!.Rows);
        Assert.Equal((short)1, pick.PoRelNo);
        var draft = await svc.SaveDispatchDraftAsync(LinkedPoDispatch());
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var sent = await svc.PostDispatchAsync(new() { DocNo = draft.Dispatch!.DocNo, RowVersion = draft.Dispatch.RowVersion });
        Assert.True(sent.Succeeded, sent.ErrorMessage);
        var rec = await svc.SaveReceiptDraftAsync(new()
        {
            TrxDate = Today, SupplierCode = "SUP01", ReceiptPurpose = SubconReceiptPurposes.Goods,
            Lines = [new() { LineNo = 1, DispatchDocNo = sent.Dispatch!.DocNo, DispatchLineNo = 1, Qty = 3m }]
        });
        Assert.True(rec.Succeeded, rec.ErrorMessage);
        Assert.Equal("PO-SERVICE", Assert.Single(rec.Receipt!.Lines).PoReference);
        var posted = await svc.PostReceiptAsync(new() { DocNo = rec.Receipt.DocNo, RowVersion = rec.Receipt.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var rollback = await svc.RollbackReceiptAsync(new() { DocNo = posted.Receipt!.DocNo, RowVersion = posted.Receipt.RowVersion });
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var db = await _factory!.CreateDbContextAsync();
        Assert.Equal(10m, await db.IvBalLocs.Where(x => x.CompanyCode == _company && x.WhCode == "SUBCON").SumAsync(x => x.StdQty));
        Assert.Equal(90m, await db.IvBalLocs.Where(x => x.CompanyCode == _company && x.WhCode == "MAIN").SumAsync(x => x.StdQty));
        var poLine = await db.PoOrderDetails.SingleAsync(x => x.CompanyCode == _company && x.PoNo == "PO-SERVICE");
        Assert.Equal(0m, poLine.RecvQty);
        Assert.Equal(0m, poLine.InvoicedQty);
    }

    [Fact]
    public async Task Subcon_po_link_waiting_for_revision_lock_rechecks_PO_status()
    {
        if (SkipWithoutSqlServer()) return;
        await SeedSubconPoAsync();
        var svc = CreateDraftService();
        await using var db = await _factory!.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        Assert.Null(await PurchaseOrderRevisionSetLock.AcquireAsync(db, _company, Branch, "PO-SERVICE"));
        var closing = await db.PoOrders.SingleAsync(x => x.CompanyCode == _company && x.PoNo == "PO-SERVICE");
        closing.Status = PoOrderStatuses.Cancelled;
        await db.SaveChangesAsync();
        var pending = svc.SaveDispatchDraftAsync(LinkedPoDispatch());
        await Task.Delay(150);
        Assert.False(pending.IsCompleted);
        await tx.CommitAsync();
        var rejected = await pending;
        Assert.False(rejected.Succeeded);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.False(await final.SubconDispatches.AnyAsync(x => x.CompanyCode == _company));
    }

    private async Task SeedSubconPoAsync()
    {
        await using var db = await _factory!.CreateDbContextAsync();
        db.PoOrders.Add(new PoOrder
        {
            CompanyCode = _company, BranchCode = Branch, PoNo = "PO-SERVICE", PoRelNo = 1,
            PoType = PoOrderPurpose.Subcontracting, PoDate = Today.AddDays(-1), Status = PoOrderStatuses.New,
            VendCode = "SUP01", VendName = "Subcon Vendor", CurCode = "MYR",
            Details = [new PoOrderDetail
            {
                CompanyCode = _company, BranchCode = Branch, PoNo = "PO-SERVICE", PoRelNo = 1, Line = 1,
                ICode = "PROCESS", IDesc = "Processing", PoQty = 20m, PoPurQty = 20m, BalanceQty = 20m,
                StdUom = "PCS", PurchaseUom = "PCS", PackSz = 1m, CurCode = "MYR"
            }]
        });
        await db.SaveChangesAsync();
    }

    private static SubconDispatchSaveCommand LinkedPoDispatch() => new()
    {
        TrxDate = Today, Mode = SubconModes.Inventory, SupplierCode = "SUP01",
        PoNo = "PO-SERVICE", PoRelNo = 1, PoLineNo = 1,
        Lines = [new() { LineNo = 1, ItemCode = "RM1", Qty = 10m, WarehouseCode = "MAIN", LocationCode = "BIN1", Uom = "PCS" }]
    };

    [Fact]
    public async Task Wave2_sql_outstanding_purpose_partial_draft_and_rollback()
    {
        if (SkipWithoutSqlServer()) return;
        await SeedOpeningStockWacAsync(100m, 5m);
        var (svc, _) = CreateLiveService();
        await EnableLivePolicyAsync(svc);
        var dispatch = await PostDispatchAsync(svc, 20m);
        async Task<SubconReceiptDto> Draft(decimal qty, string purpose)
        {
            var result = await svc.SaveReceiptDraftAsync(new()
            {
                TrxDate = Today, SupplierCode = "SUP01", ReceiptPurpose = purpose,
                Lines = [new() { LineNo = 1, DispatchDocNo = dispatch.DocNo, DispatchLineNo = 1, Qty = qty }]
            });
            Assert.True(result.Succeeded, result.ErrorMessage);
            return result.Receipt!;
        }
        var goods = await Draft(8m, SubconReceiptPurposes.Goods);
        var posted = await svc.PostReceiptAsync(new() { DocNo = goods.DocNo, RowVersion = goods.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        Assert.Equal(SubconReceiptPurposes.Goods, posted.Receipt!.ReceiptPurpose);
        var material = await Draft(3m, SubconReceiptPurposes.ReturnMaterial);
        var result = await svc.SearchOutstandingAsync(new() { Today = Today, SearchText = material.DocNo });
        Assert.True(result.Succeeded, result.ErrorMessage);
        var row = Assert.Single(result.Outstanding!.Rows);
        Assert.False(row.HasException);
        Assert.Equal(20m, row.Sent);
        Assert.Equal(8m, row.PostedBack);
        Assert.Equal(12m, row.AtSupplier);
        Assert.Equal(3m, row.InDrafts);
        Assert.Equal(9m, row.CanReceiveNow);
        await using (var db = await _factory!.CreateDbContextAsync())
        {
            Assert.Equal(12m, await db.IvBalLocs.Where(x => x.CompanyCode == _company && x.WhCode == "SUBCON").SumAsync(x => x.StdQty));
        }
        var returnList = await svc.SearchAsync(new() { Kind = SubconListKinds.Receipt, ReceiptPurpose = SubconReceiptPurposes.ReturnMaterial });
        Assert.Equal(material.DocNo, Assert.Single(returnList.ListPage!.Rows).DocNo);
        var rollback = await svc.RollbackReceiptAsync(new() { DocNo = posted.Receipt.DocNo, RowVersion = posted.Receipt.RowVersion });
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        Assert.Equal(SubconReceiptPurposes.Goods, rollback.Receipt!.ReceiptPurpose);
        var after = Assert.Single((await svc.SearchOutstandingAsync(new() { Today = Today })).Outstanding!.Rows);
        Assert.Equal(20m, after.AtSupplier);
        Assert.Equal(11m, after.InDrafts);
        Assert.Equal(9m, after.CanReceiveNow);
    }

    [Theory]
    [InlineData("MI")]
    [InlineData("ADJ_OUT")]
    [InlineData("ADJ_IN")]
    [InlineData("TR")]
    public async Task Fractional_shared_inventory_post_rollback_repost_preserves_stock_and_cost(string movement)
    {
        if (SkipWithoutSqlServer()) return;
        const decimal qty = 0.6667m;
        const decimal price = 5m;
        await SeedOpeningStockWacAsync(100m, price);
        int mainId;
        await using (var db = await _factory!.CreateDbContextAsync())
        {
            mainId = await db.IvBalLocs.Where(x => x.CompanyCode == _company && x.WhCode == "MAIN").Select(x => x.Id).SingleAsync();
            if (movement == "TR")
            {
                db.IvWarehouses.Add(new IvWarehouse
                {
                    CompanyCode = _company, BranchCode = Branch, WarehouseCode = "OTHER",
                    WarehouseDesc = "Other warehouse", WarehouseType = "NORMAL", IsActive = true
                });
                db.IvLocations.Add(new IvLocation
                {
                    CompanyCode = _company, BranchCode = Branch, WarehouseCode = "OTHER",
                    LocCode = "BIN3", LocDesc = "Other bin", IsActive = true
                });
                await db.SaveChangesAsync();
            }
        }

        async Task AssertStateAsync(int batchNo, bool posted)
        {
            var expectedMain = !posted ? 100m : movement == "ADJ_IN" ? 100m + qty : 100m - qty;
            var expectedOther = posted && movement == "TR" ? qty : 0m;
            await using var db = await _factory!.CreateDbContextAsync();
            Assert.Equal(expectedMain, await db.IvBalLocs.Where(x => x.CompanyCode == _company && x.WhCode == "MAIN").Select(x => x.StdQty).SingleAsync());
            Assert.Equal(expectedOther, await db.IvBalLocs.Where(x => x.CompanyCode == _company && x.WhCode == "OTHER").Select(x => (decimal?)x.StdQty).SingleOrDefaultAsync() ?? 0m);
            var state = await db.StockCostStates.SingleAsync(x => x.CompanyCode == _company && x.ItemCode == "RM1");
            Assert.Equal(expectedMain + expectedOther, state.OnHandBaseQty);
            Assert.Equal((expectedMain + expectedOther) * price, state.InventoryValue);
            Assert.Equal(posted ? IvBatchStatuses.Posted : IvBatchStatuses.New,
                await db.IvTrxBatches.Where(x => x.CompanyCode == _company && x.BatchNo == batchNo).Select(x => x.BatchStatus).SingleAsync());
        }

        int batch;
        Func<Task> post;
        Func<Task> rollback;
        if (movement == "MI")
        {
            var service = InventoryLedgerTestFixture.CreateMiscIssue(_factory!, Today, _company, Branch);
            var saved = await service.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = Today, Lines = [new IvMiscIssueLineRequest
                {
                    ICode = "RM1", FromBalLocId = mainId, FrWarehouse = "MAIN", FrLocation = "BIN1",
                    IStatus = "ACTIVE", Quantity = qty, Uom = "PCS"
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            batch = saved.BatchNo;
            post = async () => { var result = await service.PostAsync([batch]); Assert.True(result.Succeeded, result.ErrorMessage); };
            rollback = async () => { var result = await service.RollbackAsync([batch]); Assert.True(result.Succeeded, result.ErrorMessage); };
        }
        else if (movement == "TR")
        {
            var service = InventoryLedgerTestFixture.CreateStockTransfer(_factory!, Today, _company, Branch);
            var saved = await service.SaveNewAsync(new IvStockTransferSaveRequest
            {
                TrxDate = Today, Lines = [new IvStockTransferLineRequest
                {
                    LineNo = 1, ICode = "RM1", FromBalLocId = mainId, FrWarehouse = "MAIN", FrLocation = "BIN1",
                    ToWarehouse = "OTHER", ToLocation = "BIN3", IStatus = "ACTIVE", Quantity = qty, Uom = "PCS"
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            batch = saved.BatchNo;
            post = async () => { var result = await service.PostAsync([batch]); Assert.True(result.Succeeded, result.ErrorMessage); };
            rollback = async () => { var result = await service.RollbackAsync([batch]); Assert.True(result.Succeeded, result.ErrorMessage); };
        }
        else
        {
            var service = InventoryLedgerTestFixture.CreateStockAdjustment(_factory!, Today, _company, Branch);
            var saved = await service.SaveNewAsync(new IvStockAdjustmentSaveRequest
            {
                TrxDate = Today, Lines = [new IvStockAdjustmentLineRequest
                {
                    BalLocId = mainId, ICode = "RM1", Warehouse = "MAIN", Location = "BIN1", LotNo = string.Empty,
                    AdjustQty = movement == "ADJ_IN" ? qty : -qty, Uom = "PCS", IClassCode = "RAW",
                    IStatus = "ACTIVE", UnitPrice = price,
                    Reason = movement == "ADJ_IN" ? IvAdjustmentReasons.Found : IvAdjustmentReasons.Shrinkage
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            batch = saved.BatchNo;
            post = async () => { var result = await service.PostAsync([batch]); Assert.True(result.Succeeded, result.ErrorMessage); };
            rollback = async () => { var result = await service.RollbackAsync([batch]); Assert.True(result.Succeeded, result.ErrorMessage); };
        }

        await AssertStateAsync(batch, posted: false);
        await post();
        await AssertStateAsync(batch, posted: true);
        await rollback();
        await AssertStateAsync(batch, posted: false);
        await post();
        await AssertStateAsync(batch, posted: true);
        await rollback();
        await AssertStateAsync(batch, posted: false);
    }

    [Fact]
    public async Task Fractional_atomic_decrement_guard_uses_same_exact_quantity_as_update()
    {
        if (SkipWithoutSqlServer()) return;
        await SeedOpeningStockWacAsync(0.3333m, 5m);
        await using var db = await _factory!.CreateDbContextAsync();
        var balId = await db.IvBalLocs.Where(x => x.CompanyCode == _company && x.WhCode == "MAIN").Select(x => x.Id).SingleAsync();
        var repo = new IvStockPostingRepository();
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            // A request larger by 0.0001 must fail; it must not round down and pass.
            Assert.Equal(0, await repo.DecreaseBalLocQtyAsync(db, balId, _company, Branch, 0.3334m, Today));
            Assert.Equal(0.3333m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
            Assert.Equal(1, await repo.DecreaseBalLocQtyAsync(db, balId, _company, Branch, 0.3333m, Today));
            Assert.Equal(0m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
            Assert.Equal(1, await repo.IncreaseBalLocQtyAsync(db, balId, _company, Branch, 0.3333m, Today));
            Assert.Equal(0.3333m, await db.IvBalLocs.Where(x => x.Id == balId).Select(x => x.StdQty).SingleAsync());
        }
        finally
        {
            // This is a repository-only guard probe, not a posted stock transaction.
            await tx.RollbackAsync();
        }
    }

    [Fact]
    public async Task Fractional_historical_uom_latest_first_correction_preserves_sql_decimal_and_rowversion()
    {
        if (SkipWithoutSqlServer()) return;
        await SeedOpeningStockWacAsync(100m, 5m);
        await using (var db = await _factory!.CreateDbContextAsync())
        {
            db.MsUoms.Add(new MsUom { CompanyCode = _company, UomCode = "BOX", UomDesc = "Fractional box", IsActive = true });
            db.IvItemUomConversions.Add(new IvItemUomConversion
            {
                CompanyCode = _company, ItemCode = "RM1", FromUom = "BOX", ToUom = "PCS",
                FromQty = 3m, ToQty = 1m, RoundingScale = 4, RoundingMode = IvUomRoundingModes.AwayFromZero,
                IsActive = true, CreatedDate = DateTime.UtcNow, CreatedBy = "tester"
            });
            await db.SaveChangesAsync();
        }
        var (svc, _) = CreateLiveService(enableBackdatedReplay: true);
        await EnableLivePolicyAsync(svc);
        var saved = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today, SupplierCode = "SUP01", Lines =
            [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "RM1", Uom = "BOX", Qty = 3m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var send = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = saved.Dispatch!.DocNo, RowVersion = saved.Dispatch.RowVersion });
        Assert.True(send.Succeeded, send.ErrorMessage);
        await using (var db = await _factory!.CreateDbContextAsync())
        {
            (await db.IvItemUomConversions.SingleAsync(x => x.CompanyCode == _company)).ToQty = 2m;
            await db.SaveChangesAsync();
        }
        async Task AssertStateAsync(decimal main, decimal custody, decimal returned)
        {
            await using var db = await _factory!.CreateDbContextAsync();
            Assert.Equal(main, await db.IvBalLocs.Where(x => x.CompanyCode == _company && x.WhCode == "MAIN").Select(x => x.StdQty).SingleAsync());
            Assert.Equal(custody, await db.IvBalLocs.Where(x => x.CompanyCode == _company && x.WhCode == "SUBCON").Select(x => x.StdQty).SingleAsync());
            var state = await db.StockCostStates.SingleAsync(x => x.CompanyCode == _company && x.ItemCode == "RM1");
            Assert.Equal(100m, state.OnHandBaseQty);
            Assert.Equal(500m, state.InventoryValue);
            Assert.Equal(returned, (await db.SubconCustodyAllocations.SingleAsync(x => x.CompanyCode == _company && x.IsActive)).ReturnedBaseQty);
        }
        await AssertStateAsync(99m, 1m, 0m);
        var first = await PostReceiveBackAsync(svc, send.Dispatch!, 1m, Today);
        Assert.Equal(0.3333m, first.Lines.Single().BaseQty);
        await AssertStateAsync(99.3333m, 0.6667m, 0.3333m);
        var last = await PostReceiveBackAsync(svc, send.Dispatch!, 2m, Today);
        Assert.Equal(0.6667m, last.Lines.Single().BaseQty);
        await AssertStateAsync(100m, 0m, 1m);

        var refused = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = first.DocNo, RowVersion = first.RowVersion });
        Assert.False(refused.Succeeded);
        Assert.Contains("latest-first", refused.ErrorMessage!);
        await AssertStateAsync(100m, 0m, 1m);

        var undoLast = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = last.DocNo, RowVersion = last.RowVersion });
        Assert.True(undoLast.Succeeded, undoLast.ErrorMessage);
        await AssertStateAsync(99.3333m, 0.6667m, 0.3333m);
        var undoFirst = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = first.DocNo, RowVersion = first.RowVersion });
        Assert.True(undoFirst.Succeeded, undoFirst.ErrorMessage);
        await AssertStateAsync(99m, 1m, 0m);
        var againFirst = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = first.DocNo, RowVersion = undoFirst.Receipt!.RowVersion });
        Assert.True(againFirst.Succeeded, againFirst.ErrorMessage);
        Assert.Equal(0.3333m, againFirst.Receipt!.Lines.Single().BaseQty);
        var againLast = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = last.DocNo, RowVersion = undoLast.Receipt!.RowVersion });
        Assert.True(againLast.Succeeded, againLast.ErrorMessage);
        Assert.Equal(0.6667m, againLast.Receipt!.Lines.Single().BaseQty);
        await AssertStateAsync(100m, 0m, 1m);
    }
    [Fact]
    public async Task Concurrent_receipt_saves_against_same_dispatch_line_cannot_over_allocate()
    {
        if (SkipWithoutSqlServer())
        {
            return;
        }

        var seedSvc = CreateDraftService();
        var dispatch = await seedSvc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today,
            Mode = SubconModes.Inventory,
            SupplierCode = "SUP01",
            Lines =
            [
                new SubconDispatchLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "RM1",
                    Qty = 5m,
                    WarehouseCode = "MAIN",
                    LocationCode = "BIN1",
                    Uom = "PCS"
                }
            ]
        });
        Assert.True(dispatch.Succeeded, dispatch.ErrorMessage);

        var svc1 = CreateDraftService();
        var svc2 = CreateDraftService();
        var cmd1 = new SubconReceiptSaveCommand
        {
            TrxDate = Today,
            SupplierCode = "SUP01",
            Lines =
            [
                new SubconReceiptLineSaveCommand
                {
                    LineNo = 1,
                    DispatchDocNo = dispatch.Dispatch!.DocNo,
                    DispatchLineNo = 1,
                    Qty = 3m
                }
            ]
        };
        var cmd2 = new SubconReceiptSaveCommand
        {
            TrxDate = Today,
            SupplierCode = "SUP01",
            Lines =
            [
                new SubconReceiptLineSaveCommand
                {
                    LineNo = 1,
                    DispatchDocNo = dispatch.Dispatch.DocNo,
                    DispatchLineNo = 1,
                    Qty = 3m
                }
            ]
        };

        var results = await RunSimultaneouslyAsync(
            () => svc1.SaveReceiptDraftAsync(cmd1),
            () => svc2.SaveReceiptDraftAsync(cmd2));

        Assert.Equal(1, results.Count(r => r.Succeeded));
        Assert.Equal(1, results.Count(r => !r.Succeeded));

        await using var db = await _factory!.CreateDbContextAsync();
        var totalAllocated = await db.SubconReceiptLines
            .Where(l => l.Dispatch.CompanyCode == _company && l.Dispatch.DocNo == dispatch.Dispatch.DocNo)
            .SumAsync(l => (decimal?)l.Qty) ?? 0m;
        Assert.Equal(3m, totalAllocated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Policy_disable_racing_custody_creation_or_reopening_allows_only_one_winner(bool reopenReceipt)
    {
        if (SkipWithoutSqlServer()) return;
        await SeedOpeningStockWacAsync(openingQty: 10m, unitCost: 10m);
        var (setupSvc, _) = CreateLiveService();
        await EnableLivePolicyAsync(setupSvc);
        var dispatch = await SaveDispatchDraftAsync(setupSvc, qty: 10m);
        SubconReceiptDto? receipt = null;
        if (reopenReceipt)
        {
            var sent = await setupSvc.PostDispatchAsync(new SubconKeyCommand { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion });
            Assert.True(sent.Succeeded, sent.ErrorMessage);
            var draft = await SaveReceiptDraftAsync(setupSvc, dispatch.DocNo, qty: 10m);
            var received = await setupSvc.PostReceiptAsync(new SubconKeyCommand { DocNo = draft.DocNo, RowVersion = draft.RowVersion });
            Assert.True(received.Succeeded, received.ErrorMessage);
            receipt = received.Receipt!;
        }
        var policy = (await setupSvc.GetPolicyAsync()).Policy!;
        var (postingSvc, _) = CreateLiveService();
        var (settingsSvc, _) = CreateLiveService();
        var results = await RunSimultaneouslyAsync(
            () => reopenReceipt
                ? postingSvc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = receipt!.DocNo, RowVersion = receipt.RowVersion, RequestId = Guid.NewGuid() })
                : postingSvc.PostDispatchAsync(new SubconKeyCommand { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion, RequestId = Guid.NewGuid() }),
            () => settingsSvc.SavePolicyAsync(new SubconPolicySaveCommand { RowVersion = policy.RowVersion, SubconEnabled = false }));
        Assert.Equal(1, results.Count(r => r.Succeeded));
        await using var db = await _factory!.CreateDbContextAsync();
        var physical = await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "SUBCON")
            .SumAsync(b => (decimal?)b.StdQty) ?? 0m;
        var outstanding = await db.SubconCustodyAllocations.Where(a => a.CompanyCode == _company && a.IsActive)
            .SumAsync(a => (decimal?)(a.DispatchedBaseQty - a.ReturnedBaseQty - a.ConsumedBaseQty - a.ScrapBaseQty)) ?? 0m;
        var published = await db.SubconPolicies.SingleAsync(p => p.CompanyCode == _company && p.IsPublished);
        Assert.Equal(results[0].Succeeded ? 10m : 0m, physical);
        Assert.Equal(physical, outstanding);
        Assert.Equal(results[0].Succeeded, published.InventoryCustodyPostEnabled);
    }

    [Fact]
    public async Task Concurrent_processing_job_edit_vs_send_out_post_allows_only_one_winner()
    {
        if (SkipWithoutSqlServer()) return;
        await SeedOpeningStockWacAsync(openingQty: 10m, unitCost: 10m);
        var (setup, _) = CreateLiveService();
        await EnableLivePolicyAsync(setup);
        SubconJobSaveCommand Command(decimal qty, string? jobNo = null, byte[]? jobVersion = null, byte[]? dispatchVersion = null) => new()
        {
            JobNo = jobNo, RowVersion = jobVersion, DispatchRowVersion = dispatchVersion, TrxDate = Today,
            JobKind = SubconJobKinds.Processing, Mode = SubconModes.Inventory, SupplierCode = "SUP01",
            Materials = [new SubconJobMaterialSaveCommand { LineNo = 1, ItemCode = "RM1", Uom = "PCS", RequiredQty = qty,
                SendNowQty = qty, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        };
        var created = await setup.SaveJobDraftAsync(Command(5m));
        Assert.True(created.Succeeded, created.ErrorMessage);
        var job = created.Job!;
        var dispatch = (await setup.GetDispatchAsync(job.PrimaryDispatchDocNo!)).Dispatch!;
        var (editor, _) = CreateLiveService();
        var (poster, _) = CreateLiveService();
        var results = await RunSimultaneouslyAsync(
            () => editor.SaveJobDraftAsync(Command(7m, job.JobNo, job.RowVersion, dispatch.RowVersion)),
            () => poster.PostDispatchAsync(new SubconKeyCommand { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion, RequestId = Guid.NewGuid() }));
        Assert.Equal(1, results.Count(r => r.Succeeded));
        await using var db = await _factory!.CreateDbContextAsync();
        var savedJob = await db.SubconJobs.Include(j => j.Materials).SingleAsync(j => j.CompanyCode == _company && j.JobNo == job.JobNo);
        var savedDispatch = await db.SubconDispatches.Include(d => d.Lines).SingleAsync(d => d.CompanyCode == _company && d.DocNo == dispatch.DocNo);
        Assert.Equal(savedJob.Uid, savedDispatch.JobId);
        Assert.Equal(savedDispatch.DocNo, savedJob.PrimaryDispatchDocNo);
        Assert.Equal(results[0].Succeeded ? 7m : 5m, savedDispatch.Lines.Single().Qty);
        Assert.Equal(savedDispatch.Lines.Single().Qty, savedJob.Materials.Single().SendNowQty);
        Assert.Equal(results[1].Succeeded ? SubconStatuses.Posted : SubconStatuses.New, savedDispatch.Status);
        var physical = await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "SUBCON").SumAsync(b => (decimal?)b.StdQty) ?? 0m;
        Assert.Equal(results[1].Succeeded ? 5m : 0m, physical);
        Assert.Equal(results[1].Succeeded ? 1 : 0, await db.SubconCustodyAllocations.CountAsync(a => a.CompanyCode == _company && a.IsActive));
    }

    [Fact]
    public async Task H03_Competing_send_outs_for_last_5_units_allow_only_one_winner_on_SqlServer()
    {
        if (SkipWithoutSqlServer()) return;

        await SeedOpeningStockWacAsync(openingQty: 5m, unitCost: 10m);
        var (setupSvc, _) = CreateLiveService();
        await EnableLivePolicyAsync(setupSvc);

        var d1 = await SaveDispatchDraftAsync(setupSvc, qty: 5m);
        var d2 = await SaveDispatchDraftAsync(setupSvc, qty: 5m);

        var (svc1, _) = CreateLiveService();
        var (svc2, _) = CreateLiveService();

        var results = await RunSimultaneouslyAsync(
            () => svc1.PostDispatchAsync(new SubconKeyCommand { DocNo = d1.DocNo, RowVersion = d1.RowVersion, RequestId = Guid.NewGuid() }),
            () => svc2.PostDispatchAsync(new SubconKeyCommand { DocNo = d2.DocNo, RowVersion = d2.RowVersion, RequestId = Guid.NewGuid() }));

        Assert.Equal(1, results.Count(r => r.Succeeded));
        Assert.Equal(1, results.Count(r => !r.Succeeded));

        await using var db = await _factory!.CreateDbContextAsync();
        Assert.Equal(0m, await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync());
        Assert.Equal(5m, await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "SUBCON" && b.LocCode == "SUP01").Select(b => b.StdQty).SingleAsync());
        var cost = await db.StockCostStates.SingleAsync(x => x.CompanyCode == _company && x.BranchCode == Branch && x.ItemCode == "RM1");
        Assert.Equal(5m, cost.OnHandBaseQty);
        Assert.Equal(50m, cost.InventoryValue);
        Assert.Equal(1, await db.SubconCustodyAllocations.CountAsync(x => x.CompanyCode == _company && x.IsActive));
    }

    [Fact]
    public async Task H03_Competing_receive_backs_for_last_5_units_allow_only_one_winner_on_SqlServer()
    {
        if (SkipWithoutSqlServer()) return;

        await SeedOpeningStockWacAsync(openingQty: 10m, unitCost: 10m);
        var (setupSvc, _) = CreateLiveService();
        await EnableLivePolicyAsync(setupSvc);

        var d1 = await PostDispatchAsync(setupSvc, qty: 10m);

        // First partial return of 5 EA already posted -> only 5 EA remain in custody.
        var r0 = await SaveReceiptDraftAsync(setupSvc, d1.DocNo, qty: 5m);
        Assert.True((await setupSvc.PostReceiptAsync(new SubconKeyCommand { DocNo = r0.DocNo, RowVersion = r0.RowVersion })).Succeeded);

        // Two receipts drafted for 3 EA each (bypassing draft guard via direct seed of 2 drafts of 5 EA to race PostReceiptAsync directly).
        // Draft 1 = 3 EA, Draft 2 = 2 EA would sum to 5; to force a Post-time race over the remaining 5 EA, seed two NEW receipts each asking for 5 EA.
        var (r1Doc, r1Rv, r2Doc, r2Rv) = await SeedCompetingReceiptDraftsAsync(d1.DocNo, qtyEach: 5m);

        var (svc1, _) = CreateLiveService();
        var (svc2, _) = CreateLiveService();
        var results = await RunSimultaneouslyAsync(
            () => svc1.PostReceiptAsync(new SubconKeyCommand { DocNo = r1Doc, RowVersion = r1Rv, RequestId = Guid.NewGuid() }),
            () => svc2.PostReceiptAsync(new SubconKeyCommand { DocNo = r2Doc, RowVersion = r2Rv, RequestId = Guid.NewGuid() }));

        Assert.Equal(1, results.Count(r => r.Succeeded));
        Assert.Equal(1, results.Count(r => !r.Succeeded));

        await using var db = await _factory!.CreateDbContextAsync();
        Assert.Equal(10m, await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync());
        Assert.Equal(0m, await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "SUBCON" && b.LocCode == "SUP01").Select(b => b.StdQty).SingleAsync());
        var alloc = await db.SubconCustodyAllocations.SingleAsync(x => x.CompanyCode == _company && x.IsActive);
        Assert.Equal(10m, alloc.ReturnedBaseQty);
    }

    [Fact]
    public async Task H03_Concurrent_receive_back_post_vs_send_out_rollback_preserves_consistency_on_SqlServer()
    {
        if (SkipWithoutSqlServer()) return;

        await SeedOpeningStockWacAsync(openingQty: 10m, unitCost: 10m);
        var (setupSvc, _) = CreateLiveService();
        await EnableLivePolicyAsync(setupSvc);

        var d1 = await PostDispatchAsync(setupSvc, qty: 10m);
        var r1 = await SaveReceiptDraftAsync(setupSvc, d1.DocNo, qty: 4m);

        var (svc1, _) = CreateLiveService();
        var (svc2, _) = CreateLiveService();
        var results = await RunSimultaneouslyAsync(
            () => svc1.PostReceiptAsync(new SubconKeyCommand { DocNo = r1.DocNo, RowVersion = r1.RowVersion, RequestId = Guid.NewGuid() }),
            () => svc2.RollbackDispatchAsync(new SubconKeyCommand { DocNo = d1.DocNo, RowVersion = d1.RowVersion, RequestId = Guid.NewGuid() }));

        // Rollback MUST lose because dependent draft/posted receipt exists; receipt post MUST win!
        Assert.True(results[0].Succeeded, results[0].ErrorMessage);
        Assert.False(results[1].Succeeded);

        var recon = await setupSvc.GetCustodyReconciliationAsync("SUP01");
        Assert.True(recon.Succeeded, recon.ErrorMessage);
        var row = Assert.Single(recon.Reconciliation!);
        Assert.Equal(6m, row.AllocatedOutstandingBaseQty);
        Assert.Equal(6m, row.PhysicalCustodyBaseQty);
        Assert.True(row.IsReconciled);
    }

    [Fact]
    public async Task H03_Concurrent_MI_post_vs_subcon_send_out_post_on_same_source_balance_allows_only_one_winner()
    {
        if (SkipWithoutSqlServer()) return;

        await SeedOpeningStockWacAsync(openingQty: 5m, unitCost: 10m);
        var (setupSvc, _) = CreateLiveService();
        await EnableLivePolicyAsync(setupSvc);

        var d1 = await SaveDispatchDraftAsync(setupSvc, qty: 5m);
        int mainBalId;
        await using (var db = await _factory!.CreateDbContextAsync())
        {
            mainBalId = await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN").Select(b => b.Id).SingleAsync();
        }

        var miService = InventoryLedgerTestFixture.CreateMiscIssue(_factory!, Today, _company, Branch);
        var miDraft = await miService.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = Today,
            RefNo = "RACE-MI",
            Lines =
            [
                new IvMiscIssueLineRequest
                {
                    ICode = "RM1",
                    FromBalLocId = mainBalId,
                    FrWarehouse = "MAIN",
                    FrLocation = "BIN1",
                    IStatus = "ACTIVE",
                    Quantity = 5m,
                    Uom = "PCS"
                }
            ]
        });
        Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);

        var (subconSvc, _) = CreateLiveService();
        var miPostSvc = InventoryLedgerTestFixture.CreateMiscIssue(_factory!, Today, _company, Branch);

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tSubcon = Task.Run(async () =>
        {
            await barrier.Task;
            var res = await subconSvc.PostDispatchAsync(new SubconKeyCommand { DocNo = d1.DocNo, RowVersion = d1.RowVersion, RequestId = Guid.NewGuid() });
            return res.Succeeded;
        });
        var tMi = Task.Run(async () =>
        {
            await barrier.Task;
            var res = await miPostSvc.PostAsync([miDraft.BatchNo]);
            return res.Posting?.Succeeded == true;
        });
        barrier.SetResult();
        var outcomes = await Task.WhenAll(tSubcon, tMi);

        Assert.Equal(1, outcomes.Count(x => x));
        Assert.Equal(1, outcomes.Count(x => !x));

        await using (var db = await _factory!.CreateDbContextAsync())
        {
            var mainQty = await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync();
            Assert.Equal(0m, mainQty);
            var subconQty = await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "SUBCON").Select(b => (decimal?)b.StdQty).SingleOrDefaultAsync() ?? 0m;
            if (outcomes[0])
                Assert.Equal(5m, subconQty);
            else
                Assert.Equal(0m, subconQty);
        }
    }

    [Fact]
    public async Task H03_Concurrent_warehouse_demotion_vs_subcon_send_out_post_cannot_corrupt_custody()
    {
        if (SkipWithoutSqlServer()) return;

        await SeedOpeningStockWacAsync(openingQty: 10m, unitCost: 10m);
        var (setupSvc, _) = CreateLiveService();
        await EnableLivePolicyAsync(setupSvc);

        var d1 = await SaveDispatchDraftAsync(setupSvc, qty: 6m);
        var refSvc = CreateInventoryRefService();
        var subconWh = await refSvc.GetWarehouseAsync("SUBCON");
        Assert.True(subconWh.Succeeded, subconWh.Message);

        var (subconSvc, _) = CreateLiveService();
        var refSvc2 = CreateInventoryRefService();

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tPost = Task.Run(async () =>
        {
            await barrier.Task;
            return await subconSvc.PostDispatchAsync(new SubconKeyCommand { DocNo = d1.DocNo, RowVersion = d1.RowVersion, RequestId = Guid.NewGuid() });
        });
        var tDemote = Task.Run(async () =>
        {
            await barrier.Task;
            return await refSvc2.SaveWarehouseAsync(new IvWarehouseEditVm
            {
                Code = "SUBCON",
                Desc = subconWh.Data!.Desc,
                WarehouseType = "NORMAL",
                IsActive = true,
                RowVersion = subconWh.Data.RowVersion
            }, isNew: false);
        });
        barrier.SetResult();
        var postRes = await tPost;
        var demoteRes = await tDemote;

        // Because SUBCON is referenced by active SubconPolicy (and/or receives stock), demotion MUST fail while post succeeds!
        Assert.True(postRes.Succeeded, postRes.ErrorMessage);
        Assert.False(demoteRes.Succeeded);

        await using var db = await _factory!.CreateDbContextAsync();
        var whType = await db.IvWarehouses
            .Where(w => w.CompanyCode == _company && w.BranchCode == Branch && w.WarehouseCode == "SUBCON")
            .Select(w => w.WarehouseType)
            .SingleAsync();
        Assert.Equal(SubconCustodyConstants.CustodyWarehouseType, whType);
    }

    [Theory]
    [InlineData("stock")]
    [InlineData("history")]
    [InlineData("link")]
    public async Task H03_Crash_injection_rolls_back_atomically_and_clears_SESSION_CONTEXT_on_pooled_connection(string checkpoint)
    {
        if (SkipWithoutSqlServer()) return;

        await SeedOpeningStockWacAsync(openingQty: 10m, unitCost: 10m);
        void Crash() => throw new InvalidOperationException("Simulated SQL Server crash at " + checkpoint);
        var (svc, adapter) = CreateLiveService(configurePosting: posting =>
        {
            if (checkpoint == "stock") posting.TestHookAfterTrStockUpdate = Crash;
            if (checkpoint == "history") posting.TestHookAfterTrHistory = Crash;
        });
        await EnableLivePolicyAsync(svc);
        var d1 = await SaveDispatchDraftAsync(svc, qty: 6m);
        int roots, facts, histories, batches;
        await using (var before = await _factory!.CreateDbContextAsync())
        {
            roots = await before.StockPostings.CountAsync(x => x.CompanyCode == _company);
            facts = await before.StockValuationFacts.CountAsync(x => x.CompanyCode == _company);
            histories = await before.IvTrxHistories.CountAsync(x => x.CompanyCode == _company);
            batches = await before.IvTrxBatches.CountAsync(x => x.CompanyCode == _company);
        }
        if (checkpoint == "link") adapter.TestHookAfterSubconLinkWrite = Crash;
        var requestId = Guid.NewGuid();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.PostDispatchAsync(new SubconKeyCommand { DocNo = d1.DocNo, RowVersion = d1.RowVersion, RequestId = requestId }));
        Assert.Contains(checkpoint, failure.Message);

        await using var db = await _factory!.CreateDbContextAsync();
        Assert.Equal(10m, await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync());
        Assert.Equal(0, await db.IvBalLocs.CountAsync(b => b.CompanyCode == _company && b.WhCode == "SUBCON"));
        Assert.Equal(0, await db.SubconPostingLinks.CountAsync(x => x.CompanyCode == _company));
        Assert.Equal(0, await db.SubconCustodyAllocations.CountAsync(x => x.CompanyCode == _company));
        Assert.Equal(SubconStatuses.New, await db.SubconDispatches.Where(x => x.CompanyCode == _company && x.DocNo == d1.DocNo).Select(x => x.Status).SingleAsync());

        Assert.Equal(roots, await db.StockPostings.CountAsync(x => x.CompanyCode == _company));
        Assert.Equal(facts, await db.StockValuationFacts.CountAsync(x => x.CompanyCode == _company));
        Assert.Equal(histories, await db.IvTrxHistories.CountAsync(x => x.CompanyCode == _company));
        Assert.Equal(batches, await db.IvTrxBatches.CountAsync(x => x.CompanyCode == _company));
        var cost = await db.StockCostStates.SingleAsync(x => x.CompanyCode == _company && x.ItemCode == "RM1");
        Assert.Equal(10m, cost.OnHandBaseQty);
        Assert.Equal(100m, cost.InventoryValue);
        // Verify SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID') is NULL on a connection drawn from the SQL Server pool.
        await using var sqlConn = new SqlConnection(_connectionString);
        await sqlConn.OpenAsync();
        await using var cmd = sqlConn.CreateCommand();
        cmd.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
        var ctxVal = await cmd.ExecuteScalarAsync();
        Assert.True(ctxVal is null or DBNull, $"Expected NULL SESSION_CONTEXT after abort/rollback, got '{ctxVal}'.");
        // Retry through a fresh service, with the same request and untouched row version.
        var (retry, _) = CreateLiveService();
        var result = await retry.PostDispatchAsync(new SubconKeyCommand
            { DocNo = d1.DocNo, RowVersion = d1.RowVersion, RequestId = requestId });
        Assert.True(result.Succeeded, result.ErrorMessage);
        await using var verified = await _factory!.CreateDbContextAsync();
        Assert.Equal(4m, await verified.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync());
        Assert.Equal(6m, await verified.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "SUBCON").Select(b => b.StdQty).SingleAsync());
        Assert.Equal(1, await verified.SubconPostingLinks.CountAsync(x => x.CompanyCode == _company));
        Assert.Equal(1, await verified.SubconCustodyAllocations.CountAsync(x => x.CompanyCode == _company && x.IsActive));
    }

    [Fact]
    public async Task H03_Rollback_timeout_after_commit_retry_with_same_RequestId_is_idempotent_on_SqlServer()
    {
        if (SkipWithoutSqlServer()) return;

        await SeedOpeningStockWacAsync(openingQty: 10m, unitCost: 10m);
        var (svc, _) = CreateLiveService();
        await EnableLivePolicyAsync(svc);

        var d1 = await PostDispatchAsync(svc, qty: 6m);
        var revReqId = Guid.NewGuid();

        var rb1 = await svc.RollbackDispatchAsync(new SubconKeyCommand
        {
            DocNo = d1.DocNo,
            RowVersion = d1.RowVersion,
            RequestId = revReqId
        });
        Assert.True(rb1.Succeeded, rb1.ErrorMessage);
        Assert.Equal(SubconStatuses.New, rb1.Dispatch!.Status);
        Assert.Equal(1, rb1.Dispatch.DocumentRevision);

        // Retry with the exact same RequestId and stale pre-rollback RowVersion on a fresh service/connection.
        var (svcRetry, _) = CreateLiveService();
        var rb2 = await svcRetry.RollbackDispatchAsync(new SubconKeyCommand
        {
            DocNo = d1.DocNo,
            RowVersion = d1.RowVersion,
            RequestId = revReqId
        });
        Assert.True(rb2.Succeeded, rb2.ErrorMessage);
        Assert.Equal(SubconStatuses.New, rb2.Dispatch!.Status);
        Assert.Equal(1, rb2.Dispatch.DocumentRevision);

        await using var db = await _factory!.CreateDbContextAsync();
        Assert.Equal(1, await db.SubconPostingLinks.CountAsync(x => x.CompanyCode == _company && x.DocNo == d1.DocNo && x.PostingRole == SubconPostingRoles.Reversal));
        Assert.Equal(10m, await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task Backdated_wac_custody_transfer_replay_is_atomic_and_serializes_duplicates(bool receiveBack, bool existingDestination) =>
        ExerciseBackdatedCustodyReplayAsync(StockCostMethods.MovingAverage, receiveBack, existingDestination);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task Backdated_standard_custody_transfer_replay_is_atomic_and_serializes_duplicates(bool receiveBack, bool existingDestination) =>
        ExerciseBackdatedCustodyReplayAsync(StockCostMethods.Standard, receiveBack, existingDestination);

    [Theory]
    [InlineData(StockCostMethods.Fifo, false, false)]
    [InlineData(StockCostMethods.Fifo, true, false)]
    [InlineData(StockCostMethods.Fifo, false, true)]
    [InlineData(StockCostMethods.Fifo, true, true)]
    [InlineData(StockCostMethods.MovingAverage, false, false)]
    [InlineData(StockCostMethods.MovingAverage, true, false)]
    [InlineData(StockCostMethods.MovingAverage, false, true)]
    [InlineData(StockCostMethods.MovingAverage, true, true)]
    [InlineData(StockCostMethods.Standard, false, false)]
    [InlineData(StockCostMethods.Standard, true, false)]
    [InlineData(StockCostMethods.Standard, false, true)]
    [InlineData(StockCostMethods.Standard, true, true)]
    public async Task Subcon_custody_replay_handles_independent_count_with_destination_issue(string costMethod, bool rollbackTransfer, bool rollbackCount)
    {
        if (SkipWithoutSqlServer()) return;
        await SeedOpeningStockWacAsync(100m, 5m, Today.AddDays(-10), costMethod);
        var (svc, _) = CreateLiveService(enableBackdatedReplay: true);
        await EnableLivePolicyAsync(svc);
        var dispatch = await PostDispatchAsync(svc, 20m, Today.AddDays(-8));
        int mainId;
        await using (var db = await _factory!.CreateDbContextAsync())
        {
            db.IvWarehouses.Add(new IvWarehouse { CompanyCode = _company, BranchCode = Branch, WarehouseCode = "OTHER",
                WarehouseDesc = "Other warehouse", WarehouseType = "NORMAL", IsActive = true });
            db.IvLocations.Add(new IvLocation { CompanyCode = _company, BranchCode = Branch, WarehouseCode = "OTHER",
                LocCode = "BIN3", LocDesc = "Other bin", IsActive = true });
            await db.SaveChangesAsync();
            mainId = await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN" && b.LocCode == "BIN1")
                .Select(b => b.Id).SingleAsync();
        }
        var transfer = InventoryLedgerTestFixture.CreateStockTransfer(_factory!, Today.AddDays(-7), _company, Branch);
        var transferDraft = await transfer.SaveNewAsync(new IvStockTransferSaveRequest
        {
            TrxDate = Today.AddDays(-7),
            Lines = [new IvStockTransferLineRequest { LineNo = 1, ICode = "RM1", FromBalLocId = mainId,
                FrWarehouse = "MAIN", FrLocation = "BIN1", ToWarehouse = "OTHER", ToLocation = "BIN3",
                IStatus = "ACTIVE", Quantity = 20m, Uom = "PCS" }]
        });
        Assert.True(transferDraft.Succeeded, transferDraft.ErrorMessage);
        var transferPost = await transfer.PostAsync([transferDraft.BatchNo]);
        Assert.True(transferPost.Succeeded, transferPost.ErrorMessage);
        var receipt = await SaveReceiptDraftAsync(svc, dispatch.DocNo, 10m, Today.AddDays(-5));
        if (rollbackTransfer)
        {
            var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = receipt.DocNo, RowVersion = receipt.RowVersion });
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            receipt = posted.Receipt!;
        }
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory!, Today, _company, Branch);
        var issueDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = Today,
            Lines = [new IvMiscIssueLineRequest { ICode = "RM1", FromBalLocId = mainId, FrWarehouse = "MAIN",
                FrLocation = "BIN1", IStatus = "ACTIVE", Quantity = 10m, Uom = "PCS" }]
        });
        Assert.True(issueDraft.Succeeded, issueDraft.ErrorMessage);
        var issuePost = await issue.PostAsync([issueDraft.BatchNo]);
        Assert.True(issuePost.Succeeded, issuePost.ErrorMessage);
        var count = InventoryLedgerTestFixture.CreateStockCount(_factory!, Today, _company, Branch, enableBackdatedReplay: true);
        var saved = await count.SaveAsync(new IvStockCountSaveRequest { CountDate = Today, WHCode = "OTHER", IncludeZeroQty = true });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var generated = await count.GenerateAsync(saved.Id, discardCounts: false);
        Assert.True(generated.Succeeded, generated.ErrorMessage);
        var line = Assert.Single((await count.GetAsync(saved.CountNo!)).Document!.Lines);
        var counted = await count.SaveCountsAsync(saved.Id,
            [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = 20m }], null);
        Assert.True(counted.Succeeded, counted.ErrorMessage);
        var countPost = await count.PostAsync(saved.Id);
        Assert.True(countPost.Succeeded, countPost.ErrorMessage);
        if (rollbackCount)
        {
            var rolled = await count.RollbackAsync(saved.Id, "Recount");
            Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        }
        async Task<(string Piles, decimal Qty, decimal Value, int Roots, int Facts, int Links, int Counts, decimal Returned, string Status)> SnapshotAsync()
        {
            await using var db = await _factory!.CreateDbContextAsync();
            var piles = await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.ICode == "RM1").OrderBy(b => b.Id)
                .Select(b => new { b.Id, b.StdQty }).ToArrayAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.CompanyCode == _company && s.ItemCode == "RM1");
            return (string.Join(";", piles.Select(b => $"{b.Id}:{b.StdQty}")), state.OnHandBaseQty, state.InventoryValue,
                await db.StockPostings.CountAsync(p => p.CompanyCode == _company),
                await db.StockValuationFacts.CountAsync(f => f.CompanyCode == _company),
                await db.SubconPostingLinks.CountAsync(l => l.CompanyCode == _company),
                await db.StockCountReplayGenerations.CountAsync(g => g.CompanyCode == _company),
                (await db.SubconCustodyAllocations.SingleAsync(a => a.CompanyCode == _company && a.IsActive)).ReturnedBaseQty,
                (await db.SubconReceipts.SingleAsync(r => r.CompanyCode == _company && r.DocNo == receipt.DocNo)).Status);
        }
        var before = await SnapshotAsync();
        var result = rollbackTransfer
            ? await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = receipt.DocNo, RowVersion = receipt.RowVersion })
            : await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = receipt.DocNo, RowVersion = receipt.RowVersion });
        if (!rollbackCount)
        {
            Assert.False(result.Succeeded);
            if (costMethod is StockCostMethods.Fifo or StockCostMethods.MovingAverage)
                Assert.Contains("count", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, await SnapshotAsync());
        }
        else
        {
            Assert.True(result.Succeeded, result.ErrorMessage);
            var after = await SnapshotAsync();
            Assert.Equal((90m, costMethod == StockCostMethods.Fifo ? 630m : 450m, rollbackTransfer ? 0m : 10m),
                (after.Qty, after.Value, after.Returned));
        }
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, true, true)]
    public Task Backdated_fifo_custody_transfer_replay_is_atomic_and_serializes_duplicates(bool receiveBack, bool existingDestination, bool twoIssues, bool differentPiles) =>
        ExerciseBackdatedCustodyReplayAsync(StockCostMethods.Fifo, receiveBack, existingDestination, twoIssues, differentPiles);

    [Fact]
    public async Task Fifo_backdated_new_destination_receive_back_races_another_issue_without_lost_stock()
    {
        if (SkipWithoutSqlServer()) return;
        await SeedOpeningStockWacAsync(100m, 5m, Today.AddDays(-10), StockCostMethods.Fifo);
        var (svc, _) = CreateLiveService(enableBackdatedReplay: true);
        await EnableLivePolicyAsync(svc);
        var dispatch = await PostDispatchAsync(svc, 20m, Today.AddDays(-8));
        int mainId;
        await using (var db = await _factory!.CreateDbContextAsync())
        {
            mainId = await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN")
                .Select(b => b.Id).SingleAsync();
            db.IvLocations.Add(new IvLocation { CompanyCode = _company, BranchCode = Branch, WarehouseCode = "MAIN",
                LocCode = "BIN2", LocDesc = "Bin 2", IsActive = true });
            await db.SaveChangesAsync();
        }
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory!, Today, _company, Branch);
        async Task<int> SaveIssueAsync(decimal qty)
        {
            var saved = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = Today,
                Lines = [new IvMiscIssueLineRequest { ICode = "RM1", FromBalLocId = mainId,
                    FrWarehouse = "MAIN", FrLocation = "BIN1", IStatus = "ACTIVE", Quantity = qty, Uom = "PCS" }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            return saved.BatchNo;
        }
        var firstIssue = await SaveIssueAsync(35m);
        var firstPosted = await issue.PostAsync([firstIssue]);
        Assert.True(firstPosted.Succeeded, firstPosted.ErrorMessage);
        var secondIssue = await SaveIssueAsync(10m);
        var receipt = await SaveReceiptDraftAsync(svc, dispatch.DocNo, 10m, Today.AddDays(-5), "BIN2");
        SubconResult? receiptResult = null;
        var outcome = await RunSimultaneouslyAsync(
            async () =>
            {
                receiptResult = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = receipt.DocNo, RowVersion = receipt.RowVersion });
                return receiptResult.Succeeded;
            },
            async () => (await issue.PostAsync([secondIssue])).Succeeded).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(outcome[0], receiptResult?.ErrorMessage);
        Assert.True(outcome[1]);
        Assert.NotNull(receiptResult);

        await using (var db = await _factory!.CreateDbContextAsync())
        {
            var main = await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN")
                .Select(b => b.StdQty).ToArrayAsync();
            var custody = await db.IvBalLocs.SingleAsync(b => b.CompanyCode == _company && b.WhCode == "SUBCON");
            var state = await db.StockCostStates.SingleAsync(s => s.CompanyCode == _company && s.ItemCode == "RM1");
            Assert.Equal(45m, main.Sum());
            Assert.Equal(10m, custody.StdQty);
            Assert.Equal((55m, 440m), (state.OnHandBaseQty, state.InventoryValue));
            var layers = await db.StockFifoLayers.Where(l => l.CompanyCode == _company && l.ItemCode == "RM1").ToArrayAsync();
            Assert.Equal((55m, 440m), (layers.Sum(l => l.RemainingQty), layers.Sum(l => l.RemainingValue)));
            var allocation = await db.SubconCustodyAllocations.SingleAsync(a => a.CompanyCode == _company && a.IsActive);
            Assert.Equal(10m, allocation.ReturnedBaseQty);
            Assert.Equal(SubconStatuses.Posted,
                (await db.SubconReceipts.SingleAsync(r => r.CompanyCode == _company && r.DocNo == receipt.DocNo)).Status);
            var issues = await db.IvTrxHistories.Where(h => h.CompanyCode == _company && h.EntryRole == "ORIGINAL"
                && (h.BatchNo == firstIssue || h.BatchNo == secondIssue)).ToArrayAsync();
            Assert.Equal(2, issues.Length);
            var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, _company, Branch, issues);
            Assert.Equal(175m, facts[issues.Single(h => h.BatchNo == firstIssue).Id].Sum(f => f.CostAmount));
            var secondFacts = facts[issues.Single(h => h.BatchNo == secondIssue).Id];
            Assert.Equal(2, secondFacts.Count);
            Assert.Equal(65m, secondFacts.Sum(f => f.CostAmount));
        }
        var rolled = await svc.RollbackReceiptAsync(new SubconKeyCommand
            { DocNo = receipt.DocNo, RowVersion = receiptResult!.Receipt!.RowVersion });
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        await using var check = await _factory!.CreateDbContextAsync();
        Assert.Equal(0m, (await check.SubconCustodyAllocations.SingleAsync(a => a.CompanyCode == _company && a.IsActive)).ReturnedBaseQty);
        Assert.Equal(20m, (await check.IvBalLocs.SingleAsync(b => b.CompanyCode == _company && b.WhCode == "SUBCON")).StdQty);
        Assert.Equal(35m, (await check.IvBalLocs.SingleAsync(b => b.CompanyCode == _company && b.WhCode == "MAIN" && b.LocCode == "BIN1")).StdQty);
        Assert.Equal(0m, (await check.IvBalLocs.SingleAsync(b => b.CompanyCode == _company && b.WhCode == "MAIN" && b.LocCode == "BIN2")).StdQty);
        var after = await check.StockCostStates.SingleAsync(s => s.CompanyCode == _company && s.ItemCode == "RM1");
        Assert.Equal((55m, 440m), (after.OnHandBaseQty, after.InventoryValue));
        var afterIssues = await check.IvTrxHistories.Where(h => h.CompanyCode == _company && h.EntryRole == "ORIGINAL"
            && (h.BatchNo == firstIssue || h.BatchNo == secondIssue)).ToArrayAsync();
        var afterFacts = await StockReplayValuationGenerationResolver.ResolveAsync(check, _company, Branch, afterIssues);
        Assert.Equal(175m, afterFacts[afterIssues.Single(h => h.BatchNo == firstIssue).Id].Sum(f => f.CostAmount));
        Assert.Equal(65m, afterFacts[afterIssues.Single(h => h.BatchNo == secondIssue).Id].Sum(f => f.CostAmount));
    }

    [Fact]
    public Task Wac_receipt_before_neutral_subcon_dispatch_is_atomic_and_serializes_duplicates() =>
        ExerciseReceiptBeforeNeutralSubconDispatchAsync(StockCostMethods.MovingAverage, 5m);

    [Fact]
    public Task Wac_goods_receipt_before_neutral_subcon_dispatch_is_atomic_and_serializes_duplicates() =>
        ExerciseGoodsReceiptBeforeNeutralSubconDispatchAsync(StockCostMethods.MovingAverage, 5m);

    [Fact]
    public Task Standard_goods_receipt_before_neutral_subcon_dispatch_is_atomic_and_serializes_duplicates() =>
        ExerciseGoodsReceiptBeforeNeutralSubconDispatchAsync(StockCostMethods.Standard, 8m);

    [Fact]
    public Task Fifo_goods_receipt_before_neutral_subcon_dispatch_is_atomic_and_serializes_duplicates() =>
        ExerciseGoodsReceiptBeforeNeutralSubconDispatchAsync(StockCostMethods.Fifo, 5m);

    [Fact]
    public Task Wac_goods_receipt_before_neutral_subcon_receive_back_is_atomic_and_serializes_duplicates() =>
        ExerciseGoodsReceiptBeforeNeutralSubconDispatchAsync(StockCostMethods.MovingAverage, 5m, receiveBack: true);

    [Fact]
    public Task Standard_goods_receipt_before_neutral_subcon_receive_back_is_atomic_and_serializes_duplicates() =>
        ExerciseGoodsReceiptBeforeNeutralSubconDispatchAsync(StockCostMethods.Standard, 8m, receiveBack: true);

    [Fact]
    public Task Fifo_goods_receipt_before_neutral_subcon_receive_back_is_atomic_and_serializes_duplicates() =>
        ExerciseGoodsReceiptBeforeNeutralSubconDispatchAsync(StockCostMethods.Fifo, 5m, receiveBack: true);

    private async Task ExerciseGoodsReceiptBeforeNeutralSubconDispatchAsync(string costMethod, decimal purchasePrice, bool receiveBack = false)
    {
        if (SkipWithoutSqlServer()) return;
        var openingValue = costMethod == StockCostMethods.Fifo ? 680m : 500m;
        await SeedOpeningStockWacAsync(100m, 5m, Today.AddDays(-6), costMethod);
        await using (var db = await _factory!.CreateDbContextAsync())
        {
            db.PoOrders.Add(new PoOrder { CompanyCode = _company, BranchCode = Branch, PoNo = "PO-SUBCON-GR",
                PoRelNo = 1, PoDate = Today.AddDays(-5), Status = PoOrderStatuses.New, VendCode = "SUP01",
                VendName = "Supplier", CurCode = "MYR", FinClosed = false });
            db.PoOrderDetails.Add(new PoOrderDetail { CompanyCode = _company, BranchCode = Branch,
                PoNo = "PO-SUBCON-GR", PoRelNo = 1, Line = 1, ICode = "RM1", IDesc = "Metal plate",
                PoQty = 10m, PoPurQty = 10m, BalanceQty = 10m, StdUom = "PCS", PurchaseUom = "PCS", PackSz = 1m,
                PoUnitPrice = purchasePrice, Amount = 10m * purchasePrice, NetAmount = 10m * purchasePrice, CurCode = "MYR" });
            await db.SaveChangesAsync();
        }
        var (svc, _) = CreateLiveService(enableBackdatedReplay: true);
        await EnableLivePolicyAsync(svc);
        var dispatch = await PostDispatchAsync(svc, 20m, Today.AddDays(receiveBack ? -3 : -1));
        var returned = receiveBack ? await PostReceiveBackAsync(svc, dispatch, 10m, Today.AddDays(-1)) : null;
        var transferBatch = Assert.IsType<int>(receiveBack ? returned!.PostedTrxBatchNo : dispatch.PostedTrxBatchNo);
        IvGoodsReceiptService Receipt(Func<bool, Task>? afterPlan = null)
        {
            var tenant = InventoryTenantTestHelper.CreateTenantContext(company: _company, branch: Branch);
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory!, _company, Branch, access.Object,
                enableBackdatedReplay: true);
            posting.TestHookAfterNeutralSubconPlan = afterPlan;
            return new IvGoodsReceiptService(_factory!, tenant, access.Object, new RunningNumberService(),
                new FixedCurrentDateService(Today), new IvStockMasterRepository(_factory!), new IvStockCommonRepository(_factory!),
                new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
                NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        }
        var draft = await Receipt().SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = Today.AddDays(-2), RefNo = "SQL-GR-BEFORE-SUBCON",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-SUBCON-GR", PoRelNo = 1, PoLineNo = 1,
                ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        async Task<(decimal Main, decimal Custody, decimal Qty, decimal Value, decimal Received,
            int Roots, int Facts, int Histories, long LinkId, long AllocationId, string TransferFacts, string Status)> SnapshotAsync()
        {
            await using var db = await _factory!.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.CompanyCode == _company && s.ItemCode == "RM1");
            var link = await db.SubconPostingLinks.SingleAsync(l => l.CompanyCode == _company && l.TrxBatchNo == transferBatch && l.IsActive);
            var allocation = await db.SubconCustodyAllocations.SingleAsync(a => a.CompanyCode == _company && a.IsActive);
            Assert.Equal((20m, receiveBack ? 10m : 0m, 0m, 0m), (allocation.DispatchedBaseQty, allocation.ReturnedBaseQty,
                allocation.ConsumedBaseQty, allocation.ScrapBaseQty));
            var history = await db.IvTrxHistories.SingleAsync(h => h.CompanyCode == _company && h.BatchNo == transferBatch && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(db, _company, Branch, [history]))[history.Id];
            Assert.Equal(2, active.Count);
            Assert.All(active, fact => Assert.Equal(receiveBack ? 50m : 100m, fact.CostAmount));
            var layerEvidence = string.Empty;
            if (costMethod == StockCostMethods.Fifo)
            {
                var fifo = await StockReplayFifoActiveLayerReader.ReadAsync(db, _company, Branch, "RM1");
                var consumption = Assert.Single(fifo.ActiveConsumptions.Where(c => c.IssueKey.LineIdentity == $"H{history.Id:D10}"));
                Assert.Equal((receiveBack ? 10m : 20m, receiveBack ? 50m : 100m), (consumption.Quantity, consumption.Value));
                layerEvidence = $"|{consumption.ConsumptionId}:{consumption.LayerId}:{consumption.Quantity}:{consumption.Value}";
            }
            return (await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync(),
                await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "SUBCON").Select(b => b.StdQty).SingleAsync(),
                state.OnHandBaseQty, state.InventoryValue,
                (await db.PoOrderDetails.SingleAsync(d => d.CompanyCode == _company && d.PoNo == "PO-SUBCON-GR")).RecvQty,
                await db.StockPostings.CountAsync(p => p.CompanyCode == _company),
                await db.StockValuationFacts.CountAsync(f => f.CompanyCode == _company),
                await db.IvTrxHistories.CountAsync(h => h.CompanyCode == _company), link.Uid, allocation.Uid,
                string.Join("|", active.OrderBy(f => f.Id).Select(f => $"{f.Id}:{f.Direction}:{f.CostAmount}")) + layerEvidence,
                (await db.IvTrxBatches.SingleAsync(b => b.CompanyCode == _company && b.BatchNo == draft.BatchNo)).BatchStatus);
        }
        async Task AssertSessionClearedAsync()
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }
        async Task AssertFailureAtomicAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            const string constraint = "TestRejectNeutralSubconGrSeal";
            await using (var db = await _factory!.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'GR' OR [SealedAtUtc] IS NULL)");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () => succeeded = rollback
                    ? (await Receipt().RollbackAsync([draft.BatchNo])).Succeeded
                    : (await Receipt().PostAsync([draft.BatchNo])).Succeeded);
                Assert.True(error is not null || !succeeded, "An injected seal failure must abort the goods receipt replay.");
            }
            finally
            {
                await using var db = await _factory!.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] DROP CONSTRAINT [{constraint}]");
            }
            Assert.Equal(before, await SnapshotAsync());
            await AssertSessionClearedAsync();
        }
        async Task AssertChangedEvidenceAtomicAsync(bool rollback, bool parentDispatch = false)
        {
            var before = await SnapshotAsync();
            long linkId = before.LinkId;
            if (parentDispatch)
            {
                await using var db = await _factory!.CreateDbContextAsync();
                linkId = await db.SubconPostingLinks.Where(l => l.CompanyCode == _company
                    && l.TrxBatchNo == dispatch.PostedTrxBatchNo && l.IsActive).Select(l => l.Uid).SingleAsync();
            }
            var called = false;
            async Task ChangeLinkAsync(bool isRollback)
            {
                Assert.Equal(rollback, isRollback);
                called = true;
                await using var db = await _factory!.CreateDbContextAsync();
                (await db.SubconPostingLinks.SingleAsync(l => l.Uid == linkId)).DocumentRevision++;
                await db.SaveChangesAsync();
            }
            var changed = Receipt(ChangeLinkAsync);
            var result = rollback ? await changed.RollbackAsync([draft.BatchNo]) : await changed.PostAsync([draft.BatchNo]);
            Assert.True(called);
            Assert.False(result.Succeeded);
            Assert.Equal(before, await SnapshotAsync());
            await using (var db = await _factory!.CreateDbContextAsync())
            {
                (await db.SubconPostingLinks.SingleAsync(l => l.Uid == linkId)).DocumentRevision--;
                await db.SaveChangesAsync();
            }
            await AssertSessionClearedAsync();
        }
        async Task AssertChangedPurchaseAtomicAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            var called = false;
            async Task ChangePurchaseAsync(bool isRollback)
            {
                Assert.Equal(rollback, isRollback);
                called = true;
                await using var db = await _factory!.CreateDbContextAsync();
                (await db.PoOrderDetails.SingleAsync(d => d.CompanyCode == _company && d.PoNo == "PO-SUBCON-GR")).InvoicedQty = 1m;
                await db.SaveChangesAsync();
            }
            var changed = Receipt(ChangePurchaseAsync);
            var result = rollback ? await changed.RollbackAsync([draft.BatchNo]) : await changed.PostAsync([draft.BatchNo]);
            Assert.True(called);
            Assert.False(result.Succeeded);
            Assert.Equal(before, await SnapshotAsync());
            await using (var db = await _factory!.CreateDbContextAsync())
            {
                (await db.PoOrderDetails.SingleAsync(d => d.CompanyCode == _company && d.PoNo == "PO-SUBCON-GR")).InvoicedQty = 0m;
                await db.SaveChangesAsync();
            }
            await AssertSessionClearedAsync();
        }
        var initial = await SnapshotAsync();
        long dispatchId;
        await using (var db = await _factory!.CreateDbContextAsync())
            dispatchId = await db.SubconDispatches.Where(d => d.CompanyCode == _company && d.DocNo == dispatch.DocNo)
                .Select(d => d.Uid).SingleAsync();
        await using (var connection = new SqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = (SqlTransaction)transaction;
            command.CommandText = "SELECT UID FROM dbo.SubconDispatch WITH (UPDLOCK, HOLDLOCK, INDEX(1)) WHERE UID = @id";
            command.Parameters.AddWithValue("@id", dispatchId);
            Assert.NotNull(await command.ExecuteScalarAsync());
            var busy = await Receipt().PostAsync([draft.BatchNo]).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await transaction.RollbackAsync();
        }
        Assert.Equal(initial, await SnapshotAsync());
        if (receiveBack)
        {
            long returnId;
            await using (var db = await _factory!.CreateDbContextAsync())
                returnId = await db.SubconReceipts.Where(r => r.CompanyCode == _company && r.DocNo == returned!.DocNo)
                    .Select(r => r.Uid).SingleAsync();
            await using (var connection = new SqlConnection(_connectionString))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await using var command = connection.CreateCommand();
                command.Transaction = (SqlTransaction)transaction;
                command.CommandText = "SELECT UID FROM dbo.SubconReceipt WITH (UPDLOCK, HOLDLOCK, INDEX(1)) WHERE UID = @id";
                command.Parameters.AddWithValue("@id", returnId);
                Assert.NotNull(await command.ExecuteScalarAsync());
                var busy = await Receipt().PostAsync([draft.BatchNo]).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.False(busy.Succeeded);
                Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await transaction.RollbackAsync();
            }
            Assert.Equal(initial, await SnapshotAsync());
            await AssertSessionClearedAsync();
        }
        await AssertChangedEvidenceAtomicAsync(rollback: false);
        if (receiveBack) await AssertChangedEvidenceAtomicAsync(rollback: false, parentDispatch: true);
        await AssertChangedPurchaseAtomicAsync(rollback: false);
        await AssertFailureAtomicAsync(rollback: false);
        var posts = await RunSimultaneouslyAsync(() => Receipt().PostAsync([draft.BatchNo]),
            () => Receipt().PostAsync([draft.BatchNo])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, r => r.Succeeded);
        Assert.Single(posts, r => !r.Succeeded);
        var posted = await SnapshotAsync();
        Assert.Equal((receiveBack ? 100m : 90m, receiveBack ? 10m : 20m, 110m, openingValue + 50m, 10m, IvBatchStatuses.Posted),
            (posted.Main, posted.Custody, posted.Qty, posted.Value, posted.Received, posted.Status));
        Assert.Equal((initial.LinkId, initial.AllocationId, initial.TransferFacts), (posted.LinkId, posted.AllocationId, posted.TransferFacts));
        await AssertChangedEvidenceAtomicAsync(rollback: true);
        if (receiveBack) await AssertChangedEvidenceAtomicAsync(rollback: true, parentDispatch: true);
        await AssertChangedPurchaseAtomicAsync(rollback: true);
        await AssertFailureAtomicAsync(rollback: true);
        var rollbacks = await RunSimultaneouslyAsync(() => Receipt().RollbackAsync([draft.BatchNo]),
            () => Receipt().RollbackAsync([draft.BatchNo])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, r => r.Succeeded);
        Assert.Single(rollbacks, r => !r.Succeeded);
        var rolled = await SnapshotAsync();
        Assert.Equal((receiveBack ? 90m : 80m, receiveBack ? 10m : 20m, 100m, openingValue, 0m, IvBatchStatuses.New),
            (rolled.Main, rolled.Custody, rolled.Qty, rolled.Value, rolled.Received, rolled.Status));
        Assert.Equal((initial.LinkId, initial.AllocationId, initial.TransferFacts), (rolled.LinkId, rolled.AllocationId, rolled.TransferFacts));
        var repost = await Receipt().PostAsync([draft.BatchNo]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        if (receiveBack)
        {
            var returnRollback = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = returned!.DocNo, RowVersion = returned.RowVersion });
            Assert.True(returnRollback.Succeeded, returnRollback.ErrorMessage);
            var receiptRollback = await Receipt().RollbackAsync([draft.BatchNo]);
            Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
            var delete = await svc.DeleteReceiptDraftAsync(new SubconKeyCommand
                { DocNo = returnRollback.Receipt!.DocNo, RowVersion = returnRollback.Receipt!.RowVersion });
            Assert.False(delete.Succeeded);
            var cancelledReceipt = await svc.CancelDraftAsync(new SubconCancelDraftCommand
            {
                DocKind = SubconPostingDocKinds.Receipt, DocNo = returnRollback.Receipt!.DocNo,
                RowVersion = returnRollback.Receipt!.RowVersion, ExpectedRevision = returnRollback.Receipt!.DocumentRevision, Reason = "Correct reversed receipt"
            });
            Assert.True(cancelledReceipt.Succeeded, cancelledReceipt.ErrorMessage);
            Assert.Equal(SubconStatuses.Cancelled, cancelledReceipt.Receipt!.Status);
        }
        var dispatchRollback = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion });
        Assert.True(dispatchRollback.Succeeded, dispatchRollback.ErrorMessage);
        if (!receiveBack)
        {
            var finalReceiptRollback = await Receipt().RollbackAsync([draft.BatchNo]);
            Assert.True(finalReceiptRollback.Succeeded, finalReceiptRollback.ErrorMessage);
        }
        await using var final = await _factory!.CreateDbContextAsync();
        Assert.Equal(0m, (await final.PoOrderDetails.SingleAsync(d => d.CompanyCode == _company && d.PoNo == "PO-SUBCON-GR")).RecvQty);
        var finalState = await final.StockCostStates.SingleAsync(s => s.CompanyCode == _company && s.ItemCode == "RM1");
        Assert.Equal((100m, openingValue), (finalState.OnHandBaseQty, finalState.InventoryValue));
        await AssertSessionClearedAsync();
    }

    [Fact]
    public Task Standard_receipt_before_neutral_subcon_dispatch_is_atomic_and_serializes_duplicates() =>
        ExerciseReceiptBeforeNeutralSubconDispatchAsync(StockCostMethods.Standard, 8m);

    [Fact]
    public Task Fifo_receipt_before_neutral_subcon_dispatch_is_atomic_and_serializes_duplicates() =>
        ExerciseReceiptBeforeNeutralSubconDispatchAsync(StockCostMethods.Fifo, 5m);

    [Fact]
    public Task Wac_receipt_before_neutral_subcon_receive_back_is_atomic_and_serializes_duplicates() =>
        ExerciseReceiptBeforeNeutralSubconDispatchAsync(StockCostMethods.MovingAverage, 5m, receiveBack: true);

    [Fact]
    public Task Standard_receipt_before_neutral_subcon_receive_back_is_atomic_and_serializes_duplicates() =>
        ExerciseReceiptBeforeNeutralSubconDispatchAsync(StockCostMethods.Standard, 8m, receiveBack: true);

    [Fact]
    public Task Fifo_receipt_before_neutral_subcon_receive_back_is_atomic_and_serializes_duplicates() =>
        ExerciseReceiptBeforeNeutralSubconDispatchAsync(StockCostMethods.Fifo, 5m, receiveBack: true);

    private async Task ExerciseReceiptBeforeNeutralSubconDispatchAsync(string costMethod, decimal receiptPrice, bool receiveBack = false)
    {
        if (SkipWithoutSqlServer()) return;
        var openingValue = costMethod == StockCostMethods.Fifo ? 680m : 500m;
        await SeedOpeningStockWacAsync(100m, 5m, Today.AddDays(-6), costMethod);
        var (svc, _) = CreateLiveService(enableBackdatedReplay: true);
        await EnableLivePolicyAsync(svc);
        var dispatch = await PostDispatchAsync(svc, 20m, Today.AddDays(receiveBack ? -3 : -1));
        var returned = receiveBack ? await PostReceiveBackAsync(svc, dispatch, 10m, Today.AddDays(-1)) : null;
        var transferBatch = Assert.IsType<int>(receiveBack ? returned!.PostedTrxBatchNo : dispatch.PostedTrxBatchNo);
        IvMiscReceiptService Receipt(Func<bool, Task>? afterPlan = null) => InventoryLedgerTestFixture.CreateMiscReceipt(
            _factory!, Today, _company, Branch, enableBackdatedReplay: true,
            configurePosting: posting => posting.TestHookAfterNeutralSubconPlan = afterPlan);
        var mr = Receipt();
        var draft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = Today.AddDays(-2), RefNo = "SQL-NEUTRAL-SUBCON",
            Lines = [new IvMiscReceiptLineRequest { ICode = "RM1", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = 10m, UnitPrice = receiptPrice, PriceConfirmed = true, Uom = "PCS", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        async Task<(decimal Main, decimal Custody, decimal Qty, decimal Value, int Roots, int Facts, int Histories,
            long LinkId, long AllocationId, string TransferFacts, string ReceiptStatus)> SnapshotAsync()
        {
            await using var db = await _factory!.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.CompanyCode == _company && s.ItemCode == "RM1");
            var link = await db.SubconPostingLinks.SingleAsync(l => l.CompanyCode == _company
                && l.TrxBatchNo == transferBatch && l.IsActive);
            var allocation = await db.SubconCustodyAllocations.SingleAsync(a => a.CompanyCode == _company && a.IsActive);
            Assert.Equal((20m, receiveBack ? 10m : 0m, 0m, 0m), (allocation.DispatchedBaseQty, allocation.ReturnedBaseQty,
                allocation.ConsumedBaseQty, allocation.ScrapBaseQty));
            var history = await db.IvTrxHistories.SingleAsync(h => h.CompanyCode == _company
                && h.BatchNo == transferBatch && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(db, _company, Branch, [history]))[history.Id];
            Assert.Equal(2, active.Count);
            Assert.All(active, f => Assert.Equal(receiveBack ? 50m : 100m, f.CostAmount));
            var layerEvidence = string.Empty;
            if (costMethod == StockCostMethods.Fifo)
            {
                var fifo = await StockReplayFifoActiveLayerReader.ReadAsync(db, _company, Branch, "RM1");
                var consumption = Assert.Single(fifo.ActiveConsumptions.Where(c => c.IssueKey.LineIdentity == $"H{history.Id:D10}"));
                Assert.Equal((receiveBack ? 10m : 20m, receiveBack ? 50m : 100m), (consumption.Quantity, consumption.Value));
                layerEvidence = $"|{consumption.ConsumptionId}:{consumption.LayerId}:{consumption.Quantity}:{consumption.Value}";
            }
            return (await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN")
                    .Select(b => b.StdQty).SingleAsync(),
                await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "SUBCON")
                    .Select(b => b.StdQty).SingleAsync(), state.OnHandBaseQty, state.InventoryValue,
                await db.StockPostings.CountAsync(p => p.CompanyCode == _company),
                await db.StockValuationFacts.CountAsync(f => f.CompanyCode == _company),
                await db.IvTrxHistories.CountAsync(h => h.CompanyCode == _company), link.Uid, allocation.Uid,
                string.Join("|", active.OrderBy(f => f.Id).Select(f => $"{f.Id}:{f.Direction}:{f.CostAmount}")) + layerEvidence,
                (await db.IvTrxBatches.SingleAsync(b => b.CompanyCode == _company && b.BatchNo == draft.BatchNo)).BatchStatus);
        }
        async Task AssertSessionClearedAsync()
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }
        async Task AssertSealFailureAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            const string constraint = "TestRejectNeutralSubconMrSeal";
            await using (var db = await _factory!.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'MR' OR [SealedAtUtc] IS NULL)");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () => succeeded = rollback
                    ? (await Receipt().RollbackAsync([draft.BatchNo])).Succeeded
                    : (await Receipt().PostAsync([draft.BatchNo])).Succeeded);
                Assert.True(error is not null || !succeeded, "An injected seal failure must abort the receipt replay.");
            }
            finally
            {
                await using var db = await _factory!.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] DROP CONSTRAINT [{constraint}]");
            }
            Assert.Equal(before, await SnapshotAsync());
            await AssertSessionClearedAsync();
        }
        async Task AssertStaleEvidenceAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            var hookRan = false;
            async Task ChangeLinkAsync(bool isRollback)
            {
                Assert.Equal(rollback, isRollback);
                hookRan = true;
                await using var db = await _factory!.CreateDbContextAsync();
                var link = await db.SubconPostingLinks.SingleAsync(l => l.Uid == before.LinkId);
                link.DocumentRevision++;
                await db.SaveChangesAsync();
            }
            var changed = Receipt(ChangeLinkAsync);
            var result = rollback ? await changed.RollbackAsync([draft.BatchNo]) : await changed.PostAsync([draft.BatchNo]);
            Assert.True(hookRan);
            Assert.False(result.Succeeded);
            Assert.Contains("subcontract transfer changed", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, await SnapshotAsync());
            await using (var db = await _factory!.CreateDbContextAsync())
            {
                var link = await db.SubconPostingLinks.SingleAsync(l => l.Uid == before.LinkId);
                link.DocumentRevision--;
                await db.SaveChangesAsync();
            }
            await AssertSessionClearedAsync();
        }
        async Task AssertStaleFifoLayerAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            var called = false;
            async Task TouchLayerAsync(bool isRollback)
            {
                Assert.Equal(rollback, isRollback);
                called = true;
                await using var db = await _factory!.CreateDbContextAsync();
                var layerId = await db.StockFifoLayers.Where(l => l.CompanyCode == _company && l.ItemCode == "RM1")
                    .OrderBy(l => l.Id).Select(l => l.Id).FirstAsync();
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.StockFifoLayer SET CurrentUnitCost = CurrentUnitCost WHERE Id = {layerId}");
            }
            var changed = Receipt(TouchLayerAsync);
            var result = rollback ? await changed.RollbackAsync([draft.BatchNo]) : await changed.PostAsync([draft.BatchNo]);
            Assert.True(called);
            Assert.False(result.Succeeded);
            Assert.Equal(before, await SnapshotAsync());
            await AssertSessionClearedAsync();
        }
        async Task AssertStaleParentDispatchAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            var called = false;
            async Task ChangeParentAsync(bool isRollback)
            {
                Assert.Equal(rollback, isRollback);
                called = true;
                await using var db = await _factory!.CreateDbContextAsync();
                (await db.SubconPostingLinks.SingleAsync(l => l.CompanyCode == _company
                    && l.TrxBatchNo == dispatch.PostedTrxBatchNo && l.IsActive)).DocumentRevision++;
                await db.SaveChangesAsync();
            }
            var changed = Receipt(ChangeParentAsync);
            var result = rollback ? await changed.RollbackAsync([draft.BatchNo]) : await changed.PostAsync([draft.BatchNo]);
            Assert.True(called);
            Assert.False(result.Succeeded);
            Assert.Equal(before, await SnapshotAsync());
            await using (var db = await _factory!.CreateDbContextAsync())
            {
                (await db.SubconPostingLinks.SingleAsync(l => l.CompanyCode == _company
                    && l.TrxBatchNo == dispatch.PostedTrxBatchNo && l.IsActive)).DocumentRevision--;
                await db.SaveChangesAsync();
            }
            await AssertSessionClearedAsync();
        }
        void AssertState((decimal Main, decimal Custody, decimal Qty, decimal Value, int Roots, int Facts, int Histories,
            long LinkId, long AllocationId, string TransferFacts, string ReceiptStatus) state,
            decimal main, decimal qty, decimal value, string status,
            (long LinkId, long AllocationId, string TransferFacts) evidence)
        {
            Assert.Equal((main, receiveBack ? 10m : 20m, qty, value, status),
                (state.Main, state.Custody, state.Qty, state.Value, state.ReceiptStatus));
            Assert.Equal(evidence, (state.LinkId, state.AllocationId, state.TransferFacts));
        }

        var initial = await SnapshotAsync();
        var evidence = (initial.LinkId, initial.AllocationId, initial.TransferFacts);
        long dispatchId;
        await using (var lookup = await _factory!.CreateDbContextAsync())
            dispatchId = await lookup.SubconDispatches.Where(d => d.CompanyCode == _company
                && d.BranchCode == Branch && d.DocNo == dispatch.DocNo).Select(d => d.Uid).SingleAsync();
        await using (var connection = new SqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = (SqlTransaction)transaction;
            command.CommandText = "SELECT UID FROM dbo.SubconDispatch WITH (UPDLOCK, HOLDLOCK, INDEX(1)) WHERE UID = @dispatchId AND CompanyCode = @company AND BranchCode = @branch";
            command.Parameters.AddWithValue("@company", _company);
            command.Parameters.AddWithValue("@branch", Branch);
            command.Parameters.AddWithValue("@dispatchId", dispatchId);
            Assert.NotNull(await command.ExecuteScalarAsync());
            var busy = await Receipt().PostAsync([draft.BatchNo]).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await transaction.RollbackAsync();
        }
        Assert.Equal(initial, await SnapshotAsync());
        await AssertSessionClearedAsync();
        if (receiveBack)
        {
            long returnId;
            await using (var lookup = await _factory!.CreateDbContextAsync())
                returnId = await lookup.SubconReceipts.Where(r => r.CompanyCode == _company && r.DocNo == returned!.DocNo)
                    .Select(r => r.Uid).SingleAsync();
            await using (var connection = new SqlConnection(_connectionString))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await using var command = connection.CreateCommand();
                command.Transaction = (SqlTransaction)transaction;
                command.CommandText = "SELECT UID FROM dbo.SubconReceipt WITH (UPDLOCK, HOLDLOCK, INDEX(1)) WHERE UID = @id";
                command.Parameters.AddWithValue("@id", returnId);
                Assert.NotNull(await command.ExecuteScalarAsync());
                var busy = await Receipt().PostAsync([draft.BatchNo]).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.False(busy.Succeeded);
                Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await transaction.RollbackAsync();
            }
            Assert.Equal(initial, await SnapshotAsync());
            await AssertSessionClearedAsync();
        }
        if (costMethod == StockCostMethods.Standard)
        {
            long revisionId, policyId;
            await using (var lookup = await _factory!.CreateDbContextAsync())
            {
                revisionId = await lookup.ItemStandardCostRevisions.Where(r => r.CompanyCode == _company
                    && r.BranchCode == Branch && r.ItemCode == "RM1").Select(r => r.Id).SingleAsync();
                policyId = await lookup.StockCostPolicyRevisions.Where(r => r.CompanyCode == _company
                    && r.BranchCode == Branch).Select(r => r.Id).SingleAsync();
            }
            foreach (var (table, id) in new[] { ("ItemStandardCostRevision", revisionId), ("StockCostPolicyRevision", policyId) })
            {
                await using (var connection = new SqlConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await using var transaction = await connection.BeginTransactionAsync();
                    await using var command = connection.CreateCommand();
                    command.Transaction = (SqlTransaction)transaction;
                    command.CommandText = table == "ItemStandardCostRevision"
                        ? "SELECT Id FROM dbo.ItemStandardCostRevision WITH (UPDLOCK, HOLDLOCK, INDEX(1)) WHERE Id = @id"
                        : "SELECT Id FROM dbo.StockCostPolicyRevision WITH (UPDLOCK, HOLDLOCK, INDEX(1)) WHERE Id = @id";
                    command.Parameters.AddWithValue("@id", id);
                    Assert.NotNull(await command.ExecuteScalarAsync());
                    var busy = await Receipt().PostAsync([draft.BatchNo]).WaitAsync(TimeSpan.FromSeconds(20));
                    Assert.False(busy.Succeeded);
                    Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                    await transaction.RollbackAsync();
                }
                Assert.Equal(initial, await SnapshotAsync());
                await AssertSessionClearedAsync();
            }
        }
        if (costMethod == StockCostMethods.Fifo)
        {
            long layerId, consumptionId, policyId, stateId;
            await using (var lookup = await _factory!.CreateDbContextAsync())
            {
                layerId = await lookup.StockFifoLayers.Where(l => l.CompanyCode == _company && l.ItemCode == "RM1")
                    .OrderBy(l => l.Id).Select(l => l.Id).FirstAsync();
                consumptionId = await lookup.StockFifoLayerConsumptions.Where(c => c.CompanyCode == _company)
                    .Select(c => c.Id).FirstAsync();
                policyId = await lookup.StockCostPolicyRevisions.Where(p => p.CompanyCode == _company && p.BranchCode == Branch)
                    .Select(p => p.Id).SingleAsync();
                stateId = await lookup.StockCostStates.Where(s => s.CompanyCode == _company && s.ItemCode == "RM1")
                    .Select(s => s.Id).SingleAsync();
            }
            foreach (var (table, id) in new[] { ("StockFifoLayer", layerId), ("StockFifoLayerConsumption", consumptionId),
                ("StockCostPolicyRevision", policyId), ("StockCostState", stateId) })
            {
                await using (var connection = new SqlConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await using var transaction = await connection.BeginTransactionAsync();
                    await using var command = connection.CreateCommand();
                    command.Transaction = (SqlTransaction)transaction;
                    command.CommandText = table switch
                    {
                        "StockFifoLayer" => "SELECT Id FROM dbo.StockFifoLayer WITH (UPDLOCK, HOLDLOCK, INDEX(1)) WHERE Id = @id",
                        "StockFifoLayerConsumption" => "SELECT Id FROM dbo.StockFifoLayerConsumption WITH (UPDLOCK, HOLDLOCK, INDEX(1)) WHERE Id = @id",
                        "StockCostPolicyRevision" => "SELECT Id FROM dbo.StockCostPolicyRevision WITH (UPDLOCK, HOLDLOCK, INDEX(1)) WHERE Id = @id",
                        _ => "SELECT Id FROM dbo.StockCostState WITH (UPDLOCK, HOLDLOCK, INDEX(1)) WHERE Id = @id"
                    };
                    command.Parameters.AddWithValue("@id", id);
                    Assert.NotNull(await command.ExecuteScalarAsync());
                    var busy = await Receipt().PostAsync([draft.BatchNo]).WaitAsync(TimeSpan.FromSeconds(20));
                    Assert.False(busy.Succeeded);
                    Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                    await transaction.RollbackAsync();
                }
                Assert.Equal(initial, await SnapshotAsync());
                await AssertSessionClearedAsync();
            }
        }
        await AssertStaleEvidenceAsync(rollback: false);
        if (receiveBack) await AssertStaleParentDispatchAsync(rollback: false);
        if (costMethod == StockCostMethods.Fifo) await AssertStaleFifoLayerAsync(rollback: false);
        await AssertSealFailureAsync(rollback: false);
        var posts = await RunSimultaneouslyAsync(() => Receipt().PostAsync([draft.BatchNo]),
            () => Receipt().PostAsync([draft.BatchNo])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, result => result.Succeeded);
        Assert.Single(posts, result => !result.Succeeded);
        AssertState(await SnapshotAsync(), receiveBack ? 100m : 90m, 110m, openingValue + 50m, IvBatchStatuses.Posted, evidence);

        await AssertStaleEvidenceAsync(rollback: true);
        if (receiveBack) await AssertStaleParentDispatchAsync(rollback: true);
        if (costMethod == StockCostMethods.Fifo) await AssertStaleFifoLayerAsync(rollback: true);
        await AssertSealFailureAsync(rollback: true);
        var rollbacks = await RunSimultaneouslyAsync(() => Receipt().RollbackAsync([draft.BatchNo]),
            () => Receipt().RollbackAsync([draft.BatchNo])).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, result => result.Succeeded);
        Assert.Single(rollbacks, result => !result.Succeeded);
        AssertState(await SnapshotAsync(), receiveBack ? 90m : 80m, 100m, openingValue, IvBatchStatuses.New, evidence);
        Assert.True((await Receipt().PostAsync([draft.BatchNo])).Succeeded);
        AssertState(await SnapshotAsync(), receiveBack ? 100m : 90m, 110m, openingValue + 50m, IvBatchStatuses.Posted, evidence);
        await AssertSessionClearedAsync();

        if (receiveBack)
        {
            var returnRollback = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = returned!.DocNo, RowVersion = returned.RowVersion });
            Assert.True(returnRollback.Succeeded, returnRollback.ErrorMessage);
            var receiptRollback = await Receipt().RollbackAsync([draft.BatchNo]);
            Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
            var delete = await svc.DeleteReceiptDraftAsync(new SubconKeyCommand
                { DocNo = returnRollback.Receipt!.DocNo, RowVersion = returnRollback.Receipt!.RowVersion });
            Assert.False(delete.Succeeded);
            var cancelledReceipt = await svc.CancelDraftAsync(new SubconCancelDraftCommand
            {
                DocKind = SubconPostingDocKinds.Receipt, DocNo = returnRollback.Receipt!.DocNo,
                RowVersion = returnRollback.Receipt!.RowVersion, ExpectedRevision = returnRollback.Receipt!.DocumentRevision, Reason = "Correct reversed receipt"
            });
            Assert.True(cancelledReceipt.Succeeded, cancelledReceipt.ErrorMessage);
            Assert.Equal(SubconStatuses.Cancelled, cancelledReceipt.Receipt!.Status);
            var parentRollback = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion });
            Assert.True(parentRollback.Succeeded, parentRollback.ErrorMessage);
            await using var end = await _factory!.CreateDbContextAsync();
            Assert.Equal(100m, (await end.IvBalLocs.SingleAsync(b => b.CompanyCode == _company && b.WhCode == "MAIN")).StdQty);
            Assert.Equal(0m, (await end.IvBalLocs.SingleAsync(b => b.CompanyCode == _company && b.WhCode == "SUBCON")).StdQty);
            var endState = await end.StockCostStates.SingleAsync(s => s.CompanyCode == _company && s.ItemCode == "RM1");
            Assert.Equal((100m, openingValue), (endState.OnHandBaseQty, endState.InventoryValue));
            return;
        }
        var dispatchRollback = await svc.RollbackDispatchAsync(
            new SubconKeyCommand { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion });
        Assert.True(dispatchRollback.Succeeded, dispatchRollback.ErrorMessage);
        await using var final = await _factory!.CreateDbContextAsync();
        Assert.Equal(110m, (await final.IvBalLocs.SingleAsync(b => b.CompanyCode == _company && b.WhCode == "MAIN")).StdQty);
        Assert.Equal(0m, (await final.IvBalLocs.SingleAsync(b => b.CompanyCode == _company && b.WhCode == "SUBCON")).StdQty);
        var finalState = await final.StockCostStates.SingleAsync(s => s.CompanyCode == _company && s.ItemCode == "RM1");
        Assert.Equal((110m, openingValue + 50m), (finalState.OnHandBaseQty, finalState.InventoryValue));
        var finalReceiptRollback = await Receipt().RollbackAsync([draft.BatchNo]);
        Assert.True(finalReceiptRollback.Succeeded, finalReceiptRollback.ErrorMessage);
        await using var restored = await _factory!.CreateDbContextAsync();
        Assert.Equal(100m, (await restored.IvBalLocs.SingleAsync(b => b.CompanyCode == _company && b.WhCode == "MAIN")).StdQty);
        Assert.Equal(0m, (await restored.IvBalLocs.SingleAsync(b => b.CompanyCode == _company && b.WhCode == "SUBCON")).StdQty);
        var restoredState = await restored.StockCostStates.SingleAsync(s => s.CompanyCode == _company && s.ItemCode == "RM1");
        Assert.Equal((100m, openingValue), (restoredState.OnHandBaseQty, restoredState.InventoryValue));
    }

    private async Task ExerciseBackdatedCustodyReplayAsync(string costMethod, bool receiveBack, bool existingDestination,
        bool twoIssues = false, bool differentPiles = false)
    {
        if (SkipWithoutSqlServer()) return;
        await SeedOpeningStockWacAsync(100m, 5m, Today.AddDays(-10), costMethod);
        var (svc, adapter) = CreateLiveService(enableBackdatedReplay: true);
        await EnableLivePolicyAsync(svc);
        var previous = receiveBack || existingDestination
            ? await PostDispatchAsync(svc, receiveBack ? 20m : 1m, Today.AddDays(-8)) : null;
        if (!receiveBack && previous is not null)
        {
            var undone = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = previous.DocNo, RowVersion = previous.RowVersion });
            Assert.True(undone.Succeeded, undone.ErrorMessage);
        }
        int mainId;
        await using (var db = await _factory!.CreateDbContextAsync())
            mainId = await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN").Select(b => b.Id).SingleAsync();
        var secondPileId = mainId;
        if (differentPiles)
        {
            await using (var db = await _factory!.CreateDbContextAsync())
            {
                db.IvLocations.Add(new IvLocation { CompanyCode = _company, BranchCode = Branch, WarehouseCode = "MAIN",
                    LocCode = "BIN3", LocDesc = "Other issue bin", IsActive = true });
                await db.SaveChangesAsync();
            }
            var transfer = InventoryLedgerTestFixture.CreateStockTransfer(_factory!, Today.AddDays(-7), _company, Branch);
            var transferDraft = await transfer.SaveNewAsync(new IvStockTransferSaveRequest
            {
                TrxDate = Today.AddDays(-7),
                Lines = [new IvStockTransferLineRequest { LineNo = 1, ICode = "RM1", FromBalLocId = mainId,
                    FrWarehouse = "MAIN", FrLocation = "BIN1", ToWarehouse = "MAIN", ToLocation = "BIN3",
                    IStatus = "ACTIVE", Quantity = 20m, Uom = "PCS" }]
            });
            Assert.True(transferDraft.Succeeded, transferDraft.ErrorMessage);
            var transferPost = await transfer.PostAsync([transferDraft.BatchNo]);
            Assert.True(transferPost.Succeeded, transferPost.ErrorMessage);
            await using var lookupDb = await _factory!.CreateDbContextAsync();
            secondPileId = await lookupDb.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "MAIN" && b.LocCode == "BIN3")
                .Select(b => b.Id).SingleAsync();
        }
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory!, Today, _company, Branch);
        var issueDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = twoIssues ? Today.AddDays(-1) : Today,
            Lines = [new IvMiscIssueLineRequest { ICode = "RM1", FromBalLocId = mainId,
                FrWarehouse = "MAIN", FrLocation = "BIN1", IStatus = "ACTIVE", Quantity = twoIssues ? 30m : 10m, Uom = "PCS" }]
        });
        Assert.True(issueDraft.Succeeded, issueDraft.ErrorMessage);
        var issuePost = await issue.PostAsync([issueDraft.BatchNo]);
        Assert.True(issuePost.Succeeded, issuePost.ErrorMessage);
        int? secondIssueBatch = null;
        if (twoIssues)
        {
            var second = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = Today,
                Lines = [new IvMiscIssueLineRequest { ICode = "RM1", FromBalLocId = secondPileId,
                    FrWarehouse = "MAIN", FrLocation = differentPiles ? "BIN3" : "BIN1", IStatus = "ACTIVE", Quantity = 20m, Uom = "PCS" }]
            });
            Assert.True(second.Succeeded, second.ErrorMessage);
            var secondPost = await issue.PostAsync([second.BatchNo]);
            Assert.True(secondPost.Succeeded, secondPost.ErrorMessage);
            secondIssueBatch = second.BatchNo;
        }

        if (receiveBack && !existingDestination)
        {
            await using var db = await _factory!.CreateDbContextAsync();
            db.IvLocations.Add(new IvLocation { CompanyCode = _company, BranchCode = Branch, WarehouseCode = "MAIN",
                LocCode = "BIN2", LocDesc = "Bin 2", IsActive = true });
            await db.SaveChangesAsync();
        }
        var sendQuantity = costMethod == StockCostMethods.Fifo ? 50m : 20m;
        var receipt = receiveBack ? await SaveReceiptDraftAsync(svc, previous!.DocNo, 10m, Today.AddDays(-5),
            existingDestination ? null : "BIN2") : null;
        var dispatch = !receiveBack ? await SaveDispatchDraftAsync(svc, sendQuantity, Today.AddDays(-5)) : null;
        var docNo = receiveBack ? receipt!.DocNo : dispatch!.DocNo;
        var draftVersion = receiveBack ? receipt!.RowVersion : dispatch!.RowVersion;

        async Task<(decimal Main, decimal Custody, decimal Qty, decimal Value, int MainPiles, int CustodyPiles, int Roots, int Facts, string MainBalances, string Links, string Allocations, string Status)> SnapshotAsync()
        {
            await using var db = await _factory!.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.CompanyCode == _company && s.ItemCode == "RM1");
            var mainPiles = await db.IvBalLocs.AsNoTracking().Where(b => b.CompanyCode == _company && b.WhCode == "MAIN")
                .OrderBy(b => b.Id).Select(b => new { b.Id, b.LocCode, b.StdQty }).ToArrayAsync();
            var links = await db.SubconPostingLinks.AsNoTracking().Where(l => l.CompanyCode == _company)
                .OrderBy(l => l.Uid).Select(l => new { l.Uid, l.IsActive, l.ReversedByLinkId, l.StockPostingId, l.TrxBatchId }).ToArrayAsync();
            var allocations = await db.SubconCustodyAllocations.AsNoTracking().Where(a => a.CompanyCode == _company)
                .OrderBy(a => a.Uid).Select(a => new { a.Uid, a.IsActive, a.PostingLinkId, a.CustodyBalLocId,
                    a.DispatchedBaseQty, a.ReturnedBaseQty, a.ConsumedBaseQty, a.ScrapBaseQty }).ToArrayAsync();
            return (mainPiles.Sum(b => b.StdQty),
                await db.IvBalLocs.Where(b => b.CompanyCode == _company && b.WhCode == "SUBCON").Select(b => (decimal?)b.StdQty).SingleOrDefaultAsync() ?? 0m,
                state.OnHandBaseQty, state.InventoryValue,
                mainPiles.Length,
                await db.IvBalLocs.CountAsync(b => b.CompanyCode == _company && b.WhCode == "SUBCON"),
                await db.StockPostings.CountAsync(p => p.CompanyCode == _company),
                await db.StockValuationFacts.CountAsync(f => f.CompanyCode == _company),
                string.Join(";", mainPiles.Select(b => $"{b.Id}:{b.LocCode}:{b.StdQty}")),
                string.Join(";", links.Select(l => $"{l.Uid}:{l.IsActive}:{l.ReversedByLinkId}:{l.StockPostingId}:{l.TrxBatchId}")),
                string.Join(";", allocations.Select(a => $"{a.Uid}:{a.IsActive}:{a.PostingLinkId}:{a.CustodyBalLocId}:{a.DispatchedBaseQty}:{a.ReturnedBaseQty}:{a.ConsumedBaseQty}:{a.ScrapBaseQty}")),
                receiveBack ? await db.SubconReceipts.Where(r => r.CompanyCode == _company && r.DocNo == docNo).Select(r => r.Status).SingleAsync()
                    : await db.SubconDispatches.Where(d => d.CompanyCode == _company && d.DocNo == docNo).Select(d => d.Status).SingleAsync());
        }
        async Task AssertStateAsync(decimal main, decimal custody, decimal outstanding, int? transferBatch = null)
        {
            await using var db = await _factory!.CreateDbContextAsync();
            var snapshot = await SnapshotAsync();
            Assert.Equal((main, custody, twoIssues ? 50m : 90m, twoIssues ? 400m : costMethod == StockCostMethods.Fifo ? 630m : 450m),
                (snapshot.Main, snapshot.Custody, snapshot.Qty, snapshot.Value));
            if (costMethod == StockCostMethods.Fifo)
                Assert.Equal(twoIssues ? 50m : 90m, await db.StockFifoLayers.Where(l => l.CompanyCode == _company && l.ItemCode == "RM1").SumAsync(l => l.RemainingQty));
            if (receiveBack && !existingDestination)
                Assert.Equal(main == (twoIssues ? 40m : 80m) ? 10m : 0m, await db.IvBalLocs.Where(b => b.CompanyCode == _company
                    && b.WhCode == "MAIN" && b.LocCode == "BIN2").Select(b => b.StdQty).SingleAsync());
            if (differentPiles)
            {
                Assert.Equal(!receiveBack || existingDestination ? main : 30m,
                    (await db.IvBalLocs.SingleAsync(b => b.CompanyCode == _company && b.WhCode == "MAIN" && b.LocCode == "BIN1")).StdQty);
                Assert.Equal(0m, (await db.IvBalLocs.SingleAsync(b => b.CompanyCode == _company && b.WhCode == "MAIN" && b.LocCode == "BIN3")).StdQty);
            }
            var allocations = await db.SubconCustodyAllocations.Where(a => a.CompanyCode == _company && a.IsActive).ToArrayAsync();
            Assert.Equal(outstanding, allocations.Sum(a => a.DispatchedBaseQty - a.ReturnedBaseQty - a.ConsumedBaseQty - a.ScrapBaseQty));
            var history = await db.IvTrxHistories.SingleAsync(h => h.CompanyCode == _company && h.BatchNo == issueDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, _company, Branch, [history]);
            Assert.Equal(twoIssues ? 150m : 50m, facts[history.Id].Sum(f => f.CostAmount));
            if (secondIssueBatch is int secondBatch)
            {
                var secondHistory = await db.IvTrxHistories.SingleAsync(h => h.CompanyCode == _company && h.BatchNo == secondBatch && h.EntryRole == "ORIGINAL");
                var secondFacts = (await StockReplayValuationGenerationResolver.ResolveAsync(db, _company, Branch, [secondHistory]))[secondHistory.Id];
                Assert.Equal(2, secondFacts.Count);
                Assert.Equal(130m, secondFacts.Sum(f => f.CostAmount));
            }
            if (transferBatch is int batch)
            {
                var transfer = await db.IvTrxHistories.SingleAsync(h => h.CompanyCode == _company && h.BatchNo == batch && h.EntryRole == "ORIGINAL");
                var transferFacts = await StockReplayValuationGenerationResolver.ResolveAsync(db, _company, Branch, [transfer]);
                var activeTransfer = transferFacts[transfer.Id];
                Assert.Equal(costMethod == StockCostMethods.Fifo && !receiveBack ? 3 : 2, activeTransfer.Count);
                Assert.All(activeTransfer, fact =>
                {
                    Assert.Equal(costMethod, fact.CostMethod);
                });
                var amount = receiveBack ? 50m : costMethod == StockCostMethods.Fifo ? 280m : 100m;
                Assert.Equal(amount, activeTransfer.Where(f => f.Direction < 0).Sum(f => f.CostAmount));
                Assert.Equal(amount, activeTransfer.Where(f => f.Direction > 0).Sum(f => f.CostAmount));
            }
        }
        async Task AssertSessionClearedAsync()
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }
        Task<SubconResult> PostAsync(SubconApplicationService service, SubconKeyCommand command) =>
            receiveBack ? service.PostReceiptAsync(command) : service.PostDispatchAsync(command);
        Task<SubconResult> RollbackAsync(SubconApplicationService service, SubconKeyCommand command) =>
            receiveBack ? service.RollbackReceiptAsync(command) : service.RollbackDispatchAsync(command);

        var postRequest = Guid.NewGuid();
        var beforePost = await SnapshotAsync();
        adapter.TestHookAfterSubconLinkWrite = () => throw new InvalidOperationException("Replay failure before seal");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => PostAsync(svc,
                new SubconKeyCommand { DocNo = docNo, RowVersion = draftVersion, RequestId = postRequest }));
        }
        finally { adapter.TestHookAfterSubconLinkWrite = null; }
        Assert.Equal(beforePost, await SnapshotAsync());
        await AssertSessionClearedAsync();

        var (svc1, _) = CreateLiveService(true);
        var (svc2, _) = CreateLiveService(true);
        var posts = await RunSimultaneouslyAsync(
            () => PostAsync(svc1, new SubconKeyCommand { DocNo = docNo, RowVersion = draftVersion, RequestId = postRequest }),
            () => PostAsync(svc2, new SubconKeyCommand { DocNo = docNo, RowVersion = draftVersion, RequestId = Guid.NewGuid() }))
            .WaitAsync(TimeSpan.FromSeconds(45));
        var winner = Assert.Single(posts, r => r.Succeeded);
        Assert.Single(posts, r => !r.Succeeded);
        await AssertStateAsync(receiveBack ? twoIssues ? 40m : 80m : (twoIssues ? 50m : 90m) - sendQuantity, receiveBack ? 10m : sendQuantity,
            receiveBack ? 10m : sendQuantity,
            receiveBack ? winner.Receipt!.PostedTrxBatchNo : winner.Dispatch!.PostedTrxBatchNo);
        var postedVersion = receiveBack ? winner.Receipt!.RowVersion : winner.Dispatch!.RowVersion;
        var rollbackRequest = Guid.NewGuid();
        var beforeRollback = await SnapshotAsync();
        adapter.TestHookAfterSubconLinkWrite = () => throw new InvalidOperationException("Replay reversal failure before seal");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => RollbackAsync(svc,
                new SubconKeyCommand { DocNo = docNo, RowVersion = postedVersion, RequestId = rollbackRequest }));
        }
        finally { adapter.TestHookAfterSubconLinkWrite = null; }
        Assert.Equal(beforeRollback, await SnapshotAsync());
        await AssertSessionClearedAsync();

        var rollbacks = await RunSimultaneouslyAsync(
            () => RollbackAsync(svc1, new SubconKeyCommand { DocNo = docNo, RowVersion = postedVersion, RequestId = rollbackRequest }),
            () => RollbackAsync(svc2, new SubconKeyCommand { DocNo = docNo, RowVersion = postedVersion, RequestId = Guid.NewGuid() }))
            .WaitAsync(TimeSpan.FromSeconds(45));
        var rolled = Assert.Single(rollbacks, r => r.Succeeded);
        Assert.Single(rollbacks, r => !r.Succeeded);
        await AssertStateAsync(receiveBack ? twoIssues ? 30m : 70m : twoIssues ? 50m : 90m, receiveBack ? 20m : 0m, receiveBack ? 20m : 0m);
        var rolledVersion = receiveBack ? rolled.Receipt!.RowVersion : rolled.Dispatch!.RowVersion;
        var reposted = await PostAsync(svc, new SubconKeyCommand { DocNo = docNo, RowVersion = rolledVersion });
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        var repostedVersion = receiveBack ? reposted.Receipt!.RowVersion : reposted.Dispatch!.RowVersion;
        var rerolled = await RollbackAsync(svc, new SubconKeyCommand { DocNo = docNo, RowVersion = repostedVersion });
        Assert.True(rerolled.Succeeded, rerolled.ErrorMessage);
        await AssertStateAsync(receiveBack ? twoIssues ? 30m : 70m : twoIssues ? 50m : 90m, receiveBack ? 20m : 0m, receiveBack ? 20m : 0m);
        await AssertSessionClearedAsync();
    }

    private async Task SeedOpeningStockWacAsync(decimal openingQty, decimal unitCost, DateTime? openingDate = null,
        string costMethod = StockCostMethods.MovingAverage)
    {
        var date = openingDate ?? Today.AddDays(-1);
        await using var db = await _factory!.CreateDbContextAsync();
        db.IvBalLocs.Add(new IvBalLoc
        {
            CompanyCode = _company,
            BranchCode = Branch,
            ICode = "RM1",
            WhCode = "MAIN",
            LocCode = "BIN1",
            LotNo = string.Empty,
            IStatus = "ACTIVE",
            StdQty = openingQty,
            StdUom = "PCS",
            TransDate = date,
            Cost = unitCost,
            UnitPrice = unitCost
        });
        await db.SaveChangesAsync();
        if (costMethod == StockCostMethods.Fifo)
        {
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db, _company, Branch);
            await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, "RM1",
                [new FifoLayerSeed(40m, 5m, date.AddDays(-2)), new FifoLayerSeed(60m, 8m, date.AddDays(-1))], _company, Branch, "PCS");
            return;
        }
        if (costMethod == StockCostMethods.Standard)
        {
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db, _company, Branch);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "RM1", unitCost, _company, Branch);
        }
        else
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db, _company, Branch);
        await InventoryLedgerTestFixture.SeedCostStateAsync(db, "RM1", openingQty, unitCost, costMethod, _company, Branch);
        await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(db, "RM1", openingQty, unitCost, date, costMethod, _company, Branch);
    }

    private async Task EnableLivePolicyAsync(SubconApplicationService svc)
    {
        var res = await svc.SavePolicyAsync(new SubconPolicySaveCommand
        {
            SubconEnabled = true,
            InventoryModeEnabled = true,
            InventoryCustodyPostEnabled = true,
            DefaultCustodyWarehouseCode = "SUBCON"
        });
        Assert.True(res.Succeeded, res.ErrorMessage);
    }

    private async Task<SubconDispatchDto> SaveDispatchDraftAsync(SubconApplicationService svc, decimal qty, DateTime? date = null)
    {
        var saved = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = date ?? Today,
            Mode = SubconModes.Inventory,
            SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "RM1", Qty = qty, WarehouseCode = "MAIN", LocationCode = "BIN1", Uom = "PCS" }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        return saved.Dispatch!;
    }

    private async Task<SubconDispatchDto> PostDispatchAsync(SubconApplicationService svc, decimal qty, DateTime? date = null)
    {
        var draft = await SaveDispatchDraftAsync(svc, qty, date);
        var posted = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = draft.DocNo, RowVersion = draft.RowVersion, RequestId = Guid.NewGuid() });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        return posted.Dispatch!;
    }

    private async Task<SubconReceiptDto> PostReceiveBackAsync(
        SubconApplicationService svc, SubconDispatchDto dispatch, decimal qty, DateTime date)
    {
        var draft = await SaveReceiptDraftAsync(svc, dispatch.DocNo, qty, date);
        var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = draft.DocNo, RowVersion = draft.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        return posted.Receipt!;
    }

    private async Task<SubconReceiptDto> SaveReceiptDraftAsync(SubconApplicationService svc, string dispatchDocNo, decimal qty,
        DateTime? date = null, string? toLocation = null)
    {
        var saved = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = date ?? Today,
            SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatchDocNo, DispatchLineNo = 1, Qty = qty,
                ToWarehouseCode = toLocation is null ? null : "MAIN", ToLocationCode = toLocation }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        return saved.Receipt!;
    }

    private async Task<(string R1Doc, byte[] R1Rv, string R2Doc, byte[] R2Rv)> SeedCompetingReceiptDraftsAsync(string dispatchDocNo, decimal qtyEach)
    {
        await using var db = await _factory!.CreateDbContextAsync();
        var dispatch = await db.SubconDispatches.Include(x => x.Lines)
            .SingleAsync(x => x.CompanyCode == _company && x.BranchCode == Branch && x.DocNo == dispatchDocNo);
        var dLine = dispatch.Lines.Single();

        var r1 = new SubconReceipt
        {
            CompanyCode = _company,
            BranchCode = Branch,
            DocNo = $"SR-{Guid.NewGuid():N}"[..15],
            TrxDate = Today,
            Status = SubconStatuses.New,
            SupplierCode = "SUP01",
            SupplierName = "Subcon Vendor",
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester",
            Lines = [new SubconReceiptLine { LineNo = 1, DispatchId = dispatch.Uid, DispatchLineId = dLine.Uid, Qty = qtyEach, Uom = "PCS" }]
        };
        var r2 = new SubconReceipt
        {
            CompanyCode = _company,
            BranchCode = Branch,
            DocNo = $"SR-{Guid.NewGuid():N}"[..15],
            TrxDate = Today,
            Status = SubconStatuses.New,
            SupplierCode = "SUP01",
            SupplierName = "Subcon Vendor",
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester",
            Lines = [new SubconReceiptLine { LineNo = 1, DispatchId = dispatch.Uid, DispatchLineId = dLine.Uid, Qty = qtyEach, Uom = "PCS" }]
        };
        db.SubconReceipts.AddRange(r1, r2);
        await db.SaveChangesAsync();
        return (r1.DocNo, r1.RowVersion, r2.DocNo, r2.RowVersion);
    }

    private static async Task<T[]> RunSimultaneouslyAsync<T>(Func<Task<T>> first, Func<Task<T>> second)
    {
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t1 = Task.Run(async () =>
        {
            await barrier.Task;
            return await first();
        });
        var t2 = Task.Run(async () =>
        {
            await barrier.Task;
            return await second();
        });
        barrier.SetResult();
        return await Task.WhenAll(t1, t2);
    }

    private (Mock<IInventoryTenantContext> Tenant, Mock<IAccessRightService> Access) CreateTenantAndAccess()
    {
        var scope = new InventoryTenantScope
        {
            CompanyCode = _company,
            BranchCode = Branch,
            LocationCode = Branch,
            UserId = "tester"
        };
        var tenant = new Mock<IInventoryTenantContext>();
        tenant.Setup(x => x.TryCompanyScope()).Returns(scope);
        tenant.Setup(x => x.TryBranchScope()).Returns(scope);
        tenant.Setup(x => x.TryWriteScope()).Returns(scope);

        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return (tenant, access);
    }

    private SubconApplicationService CreateDraftService()
    {
        var (tenant, access) = CreateTenantAndAccess();
        return new SubconApplicationService(
            _factory!,
            tenant.Object,
            access.Object,
            new RunningNumberService(),
            new SubconBlockedInventorySourceAdapter(),
            new SubconBlockedProductionSourceAdapter(), DisabledProcurementApprovalGuard.Instance);
    }

    private (SubconApplicationService Service, SubconInventoryTransferAdapter Adapter) CreateLiveService(bool enableBackdatedReplay = false, Action<IvInventoryPostingService>? configurePosting = null)
    {
        var (tenant, access) = CreateTenantAndAccess();
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory!, _company, Branch, access.Object,
            enableBackdatedReplay: enableBackdatedReplay);
        configurePosting?.Invoke(posting);
        var numbers = new RunningNumberService();
        var adapter = new SubconInventoryTransferAdapter(
            _factory!, posting, numbers, new IvUomConversionService(_factory!), new InventorySoftReservationReader(), DisabledProcurementApprovalGuard.Instance);
        var svc = new SubconApplicationService(
            _factory!, tenant.Object, access.Object, numbers, adapter, new SubconBlockedProductionSourceAdapter(), DisabledProcurementApprovalGuard.Instance);
        return (svc, adapter);
    }

    private IvInventoryRefService CreateInventoryRefService()
    {
        var (tenant, access) = CreateTenantAndAccess();
        var lookups = new Mock<IAdLookupService>();
        lookups.Setup(x => x.ValidateAssignmentAsync(
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return new IvInventoryRefService(
            _factory!,
            tenant.Object,
            access.Object,
            new FixedCurrentDateService(Today),
            new IvStockCommonRepository(_factory!),
            lookups.Object);
    }

    private bool SkipWithoutSqlServer()
    {
        if (_factory is not null)
        {
            return false;
        }

        if (RequireSqlServer)
        {
            Assert.Fail("ERPWEB_REQUIRE_SQLSERVER_TESTS=1: SQL Server prerequisite failed. " + (_sqlSetupFailure ?? "No disposable test connection became available."));
        }

        return true;
    }

    private sealed class SqlServerTestDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    private static string? GetSqlServerConnectionString()
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("../ErpWeb/appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
        var cs = config.GetConnectionString(TestConnectionKey);
        return string.IsNullOrWhiteSpace(cs) ? null : cs;
    }

    private static bool IsScratchDatabase(string connectionString)
    {
        try
        {
            var name = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
            return name.Contains("test", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    // Read-only diagnostic before EF initializes any schema. Never log the connection string or credentials.
    private static string? ProbeSqlServerConnection(string connectionString)
    {
        try
        {
            var expected = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
            using var connection = new SqlConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT DB_NAME()";
            var actual = command.ExecuteScalar() as string;
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase) ||
                actual is null || !actual.Contains("test", StringComparison.OrdinalIgnoreCase))
                return "Connected database does not match the explicitly named disposable test catalog.";
            return null;
        }
        catch (SqlException ex)
        {
            var guidance = ex.Number switch
            {
                4060 or 911 => "The named test catalog does not exist or the login cannot access it. Confirm it in SSMS.",
                18456 or 18452 => "SQL Server rejected the login. Confirm the authentication settings and test catalog access.",
                -2 or 2 or 26 or 40 or 53 or 258 or 11001 or 10060 or 10061 =>
                    "The SQL instance is unreachable or the connection timed out. Verify the instance name and that its service is running.",
                _ => "Verify the same connection in SSMS or sqlcmd; inspect the SQL Server error number."
            };
            return $"SQL connection failed (SQL error {ex.Number}, state {ex.State}). {guidance}";
        }
        catch (Exception ex)
        {
            return $"SQL connection could not be opened ({ex.GetType().Name}). Verify the connection setting and disposable catalog.";
        }
    }
}

[CollectionDefinition("SubconSqlServer", DisableParallelization = true)]
public sealed class SubconSqlServerCollectionDefinition;
