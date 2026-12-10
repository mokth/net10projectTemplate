using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Model.Repositories.Purchase;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ErpWeb.Tests.Procurement.Transaction;

namespace ErpWeb.Tests.Inventory.Transaction;
/// <summary>
/// Business-logic posting/rollback tests (SQLite). Does not prove SQL Server UPDLOCK/HOLDLOCK.
/// </summary>
[Trait(TestCategories.Name, TestCategories.Inventory)]
[Trait(TestCategories.Name, TestCategories.InventoryPosting)]
public class IvInventoryPostingServiceTests : IAsyncLifetime
{
    private static readonly DateTime FixedToday = new(2026, 8, 26);

    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public IvInventoryPostingServiceTests()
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
            CompanyName = "Demo Company",
            CurrencyCode = "MYR",
            IsActive = true
        });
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
        db.IvStockMasters.AddRange(
            new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "A100",
                IDesc = "Stock item",
                IClassCode = "RAW",
                StdUom = "EA",
                StockControl = true,
                LotControl = false,
                IsActive = true
            },
            new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "LOT1",
                IDesc = "Lot item",
                IClassCode = "RAW",
                StdUom = "EA",
                StockControl = true,
                LotControl = true,
                ExpiryControl = IvExpiryControlModes.Required,
                IsActive = true
            },
            new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "NS01",
                IDesc = "Non-stock",
                IClassCode = "RAW",
                StdUom = "EA",
                StockControl = false,
                LotControl = false,
                IsActive = true
            });
        db.PoSuppliers.Add(new PoSupplier
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            SuppCode = "SUP01",
            SuppName = "Alpha Supplier",
            Currency = "MYR",
            GlCode = "AP001",
            IsActive = true,
            RowVersion = Guid.NewGuid().ToByteArray()
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task Post_stock_controlled_creates_bal_history_and_posts()
    {
        var mr = CreateMr();
        var save = await mr.SaveNewAsync(Request(100m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var post = await mr.PostAsync([save.BatchNo]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var batch = await db.IvTrxBatches.SingleAsync(x => x.BatchNo == save.BatchNo);
        Assert.Equal(IvBatchStatuses.Posted, batch.BatchStatus);
        Assert.NotNull(batch.PostedDate);
        Assert.Equal(1, batch.PostedCount);
        Assert.NotNull(batch.PostingOperationId);

        var bal = Assert.Single(await db.IvBalLocs.ToListAsync());
        Assert.Equal(100m, bal.StdQty);
        Assert.Equal("SITE", bal.LocationCode);
        Assert.Equal(1, await db.IvTrxHistories.CountAsync());
        await AssertInvariantAsync(db, bal.Id);
    }

    [Theory]
    [InlineData(IvTrxTypes.MiscellaneousReceipt, true)]
    [InlineData(IvTrxTypes.CustomerReturn, true)]
    [InlineData(IvTrxTypes.GoodsReceive, true)]
    [InlineData(IvTrxTypes.MiscellaneousIssue, true)]
    [InlineData(IvTrxTypes.Scrap, true)]
    [InlineData(IvTrxTypes.VendorReturn, true)]
    [InlineData(IvTrxTypes.StockAdjustment, true)]
    [InlineData(IvTrxTypes.IssueToProduction, false)]
    [InlineData(IvTrxTypes.SalesOut, false)]
    public async Task Locked_core_applies_future_date_gate_only_to_normal_inventory_types(
        string trxType,
        bool shouldBlockFuturePost)
    {
        const int batchNo = 9100;
        await using (var seed = await _factory.CreateDbContextAsync())
        {
            seed.IvTrxBatches.Add(new IvTrxBatch
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = batchNo,
                TrxDtTime = FixedToday.AddDays(1),
                TrxType = trxType,
                BatchStatus = IvBatchStatuses.New,
                RefNo = $"DATE-{trxType}"
            });
            await seed.SaveChangesAsync();
        }

        var posting = CreatePosting(FixedToday);
        await using var db = await _factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        Task<IvInventoryPostingBatchResult> postTask = trxType switch
        {
            IvTrxTypes.MiscellaneousReceipt or IvTrxTypes.CustomerReturn or IvTrxTypes.GoodsReceive
                or IvTrxTypes.ProductionStockReturn => posting.PostStockInInTransactionAsync(
                    db, "DEMO", "HQ", "tester", batchNo, trxType),
            IvTrxTypes.MiscellaneousIssue or IvTrxTypes.Scrap or IvTrxTypes.VendorReturn
                or IvTrxTypes.IssueToProduction or IvTrxTypes.SalesOut => posting.PostStockOutInTransactionAsync(
                    db, "DEMO", "HQ", "tester", batchNo, trxType),
            _ => posting.PostStockAdjustmentInTransactionAsync(
                db, "DEMO", "HQ", "tester", batchNo)
        };

        var result = await postTask;
        Assert.False(result.Succeeded);
        Assert.Equal(
            shouldBlockFuturePost,
            result.ErrorMessage?.Contains("cannot be posted until", StringComparison.OrdinalIgnoreCase));
        await tx.RollbackAsync();

        await using var verify = await _factory.CreateDbContextAsync();
        var batch = await verify.IvTrxBatches.SingleAsync(x => x.BatchNo == batchNo);
        Assert.Equal(IvBatchStatuses.New, batch.BatchStatus);
        Assert.Null(batch.PostedDate);
        Assert.Null(batch.PostedBy);
        Assert.Equal(0, batch.PostedCount);
        Assert.Null(batch.PostingOperationId);
        Assert.Empty(await verify.IvTrxHistories.ToListAsync());
        Assert.Empty(await verify.StockPostings.ToListAsync());
        Assert.Empty(await verify.StockValuationFacts.ToListAsync());
        Assert.Empty(await verify.StockFifoLayers.ToListAsync());
    }

    [Theory]
    [InlineData(IvTrxTypes.MiscellaneousReceipt, true)]
    [InlineData(IvTrxTypes.CustomerReturn, true)]
    [InlineData(IvTrxTypes.GoodsReceive, true)]
    [InlineData(IvTrxTypes.NonStockGoodsReceive, true)]
    [InlineData(IvTrxTypes.MiscellaneousIssue, true)]
    [InlineData(IvTrxTypes.Scrap, true)]
    [InlineData(IvTrxTypes.VendorReturn, true)]
    [InlineData(IvTrxTypes.StockTransfer, true)]
    [InlineData(IvTrxTypes.StockAdjustment, true)]
    [InlineData(IvTrxTypes.ProductionStockReturn, false)]
    [InlineData(IvTrxTypes.IssueToProduction, false)]
    [InlineData(IvTrxTypes.SalesOut, false)]
    public void Business_date_gate_is_scoped_to_normal_inventory_types(string trxType, bool expected)
    {
        Assert.Equal(expected, IvInventoryPostingService.RequiresInventoryBusinessDateGate(trxType));
    }

    [Fact]
    public async Task Post_revalidates_a_named_destination_bin_after_it_is_deactivated()
    {
        var mr = CreateMr();
        var save = await mr.SaveNewAsync(Request(10m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var location = await db.IvLocations.SingleAsync(x => x.LocCode == "BIN1");
            location.IsActive = false;
            await db.SaveChangesAsync();
        }

        var post = await mr.PostAsync([save.BatchNo]);
        Assert.False(post.Succeeded);
        Assert.Contains("inactive", post.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(IvBatchStatuses.New, await verify.IvTrxBatches
            .Where(x => x.BatchNo == save.BatchNo)
            .Select(x => x.BatchStatus)
            .SingleAsync());
        Assert.Empty(await verify.IvBalLocs.ToListAsync());
        Assert.Empty(await verify.IvTrxHistories.ToListAsync());
    }

    [Fact]
    public async Task Post_same_slice_lines_aggregate_to_one_bal_three_history()
    {
        var mr = CreateMr();
        var save = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday,
            VendCode = "SUP01",
            Lines =
            [
                Line("A100", 10m),
                Line("A100", 20m),
                Line("A100", 30m)
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);

        var post = await mr.PostAsync([save.BatchNo]);
        Assert.True(post.Succeeded, post.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var bal = Assert.Single(await db.IvBalLocs.ToListAsync());
        Assert.Equal(60m, bal.StdQty);
        Assert.Equal(3, await db.IvTrxHistories.CountAsync());
        await AssertInvariantAsync(db, bal.Id);
    }

    [Fact]
    public async Task Post_twice_fails_qty_unchanged()
    {
        var mr = CreateMr();
        var save = await mr.SaveNewAsync(Request(50m));
        Assert.True((await mr.PostAsync([save.BatchNo])).Succeeded);

        var second = await mr.PostAsync([save.BatchNo]);
        Assert.False(second.Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(50m, await db.IvBalLocs.Select(x => x.StdQty).SingleAsync());
        Assert.Equal(1, await db.IvTrxHistories.CountAsync());
    }

    [Fact]
    public async Task Rollback_restores_qty_deletes_history_returns_new()
    {
        var mr = CreateMr();
        var save = await mr.SaveNewAsync(Request(100m));
        Assert.True((await mr.PostAsync([save.BatchNo])).Succeeded);

        var rb = await mr.RollbackAsync([save.BatchNo]);
        Assert.True(rb.Succeeded, rb.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var batch = await db.IvTrxBatches.SingleAsync(x => x.BatchNo == save.BatchNo);
        Assert.Equal(IvBatchStatuses.New, batch.BatchStatus);
        Assert.Equal(1, batch.RollbackCount);
        Assert.NotNull(batch.RollbackOperationId);
        Assert.Equal(0m, await db.IvBalLocs.Select(x => x.StdQty).SingleAsync());
        Assert.Equal(0, await db.IvTrxHistories.CountAsync());
        var detail = await db.IvTrxBatchDetails.SingleAsync(x => x.BatchNo == save.BatchNo);
        Assert.Null(detail.ToBalLocId);
        Assert.Null(detail.ToLotId);
    }

    [Fact]
    public async Task Rollback_negative_fails_atomically()
    {
        var mr = CreateMr();
        var save = await mr.SaveNewAsync(Request(100m));
        Assert.True((await mr.PostAsync([save.BatchNo])).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var bal = await db.IvBalLocs.SingleAsync();
            bal.StdQty = 20m;
            await db.SaveChangesAsync();
        }

        var rb = await mr.RollbackAsync([save.BatchNo]);
        Assert.False(rb.Succeeded);
        Assert.Contains("negative", rb.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(IvBatchStatuses.Posted, await verify.IvTrxBatches.Select(x => x.BatchStatus).SingleAsync());
        Assert.Equal(20m, await verify.IvBalLocs.Select(x => x.StdQty).SingleAsync());
        Assert.Equal(1, await verify.IvTrxHistories.CountAsync());
        Assert.Equal(0, await verify.IvTrxBatches.Select(x => x.RollbackCount).SingleAsync());
    }

    [Fact]
    public async Task Partial_rollback_keeps_counts_ordering_and_plain_failures_untouched()
    {
        var mr = CreateMr();
        var first = await mr.SaveNewAsync(Request(10m));
        var second = await mr.SaveNewAsync(Request(100m));
        Assert.True((await mr.PostAsync([first.BatchNo, second.BatchNo])).Succeeded);

        // A missing batch fails with the pre-existing plain message; the two real batches still roll
        // back when selected last-first, which is the order the chronology guard permits. Aggregate
        // counts, ordering and the technical summary must be exactly as before.
        var rollback = await mr.RollbackAsync([second.BatchNo, first.BatchNo, 999_999]);

        Assert.False(rollback.Succeeded);
        Assert.Equal(2, rollback.SucceededCount);
        Assert.Equal(1, rollback.FailedCount);

        Assert.NotNull(rollback.Posting);
        var posting = rollback.Posting!;
        Assert.Equal([second.BatchNo, first.BatchNo, 999_999], posting.Batches.Select(x => x.BatchNo));
        Assert.True(posting.Batches[0].Succeeded);
        Assert.True(posting.Batches[1].Succeeded);
        Assert.False(posting.Batches[2].Succeeded);
        Assert.False(posting.HasOperatorErrors);
        Assert.Empty(posting.OperatorErrors);
        Assert.Contains("Rolled back 2 of 3", rollback.ErrorMessage, StringComparison.Ordinal);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0m, await db.IvBalLocs.Select(x => x.StdQty).SingleAsync());
        Assert.Equal(0, await db.IvTrxHistories.CountAsync());
    }

    [Fact]
    public async Task Posted_document_cannot_be_edited_or_deleted()
    {
        var mr = CreateMr();
        var save = await mr.SaveNewAsync(Request(10m));
        Assert.True((await mr.PostAsync([save.BatchNo])).Succeeded);

        var update = await mr.UpdateAsync(save.BatchNo, Request(99m));
        Assert.False(update.Succeeded);
        Assert.Contains("NEW", update.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var delete = await mr.DeleteAsync([save.BatchNo]);
        Assert.False(delete.Succeeded);
    }

    [Fact]
    public async Task Non_stock_writes_history_only()
    {
        var mr = CreateMr();
        var save = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday,
            VendCode = "SUP01",
            Lines = [Line("NS01", 5m)]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await mr.PostAsync([save.BatchNo])).Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await db.IvBalLocs.CountAsync());
        var hist = Assert.Single(await db.IvTrxHistories.ToListAsync());
        Assert.Null(hist.ToBalLocId);

        Assert.True((await mr.RollbackAsync([save.BatchNo])).Succeeded);
        Assert.Equal(0, await db.IvTrxHistories.CountAsync());
    }

    [Fact]
    public async Task Lot_controlled_creates_and_reuses_lot()
    {
        var mr = CreateMr();
        var req = new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday,
            VendCode = "SUP01",
            Lines =
            [
                new IvMiscReceiptLineRequest
                {
                    ICode = "LOT1",
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToLotNo = "L-001",
                    Quantity = 7m,
                    Uom = "EA",
                    IClassCode = "RAW",
                    IStatus = "ACTIVE",
                    UnitPrice = 3m,
                    PriceConfirmed = true,
                    ExpiryDate = FixedToday.AddDays(30),
                    Reason = "FOUND"
                }
            ]
        };
        var save1 = await mr.SaveNewAsync(req);
        Assert.True(save1.Succeeded, save1.ErrorMessage);
        var post1 = await mr.PostAsync([save1.BatchNo]);
        Assert.True(post1.Succeeded, post1.ErrorMessage);

        var save2 = await mr.SaveNewAsync(req);
        Assert.True(save2.Succeeded, save2.ErrorMessage);
        var post2 = await mr.PostAsync([save2.BatchNo]);
        Assert.True(post2.Succeeded, post2.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var lot = Assert.Single(await db.IvLots.ToListAsync());
        Assert.Equal("L-001", lot.LotNo);
        Assert.Equal(IvTrxTypes.MiscellaneousReceipt, lot.SourceType);
        Assert.Equal("SUP01", lot.SupplierCode);
        Assert.Equal(14m, await db.IvBalLocs.Select(x => x.StdQty).SingleAsync());
    }

    [Fact]
    public async Task PostGoodsReceipt_LotNone_BlankExpiry_Succeeds()
    {
        await SetLot1ExpiryControlAsync(IvExpiryControlModes.None);
        var batchNo = await CreateGoodsReceiptDraftAsync(expiry: null);

        var result = await CreatePosting().PostAsync(IvTrxTypes.GoodsReceive, [batchNo]);

        Assert.True(result.Succeeded, result.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        var lot = Assert.Single(await db.IvLots.ToListAsync());
        Assert.Null(lot.ExpiryDate);
        Assert.Equal(3m, await db.IvBalLocs.Select(x => x.StdQty).SingleAsync());
    }

    [Fact]
    public async Task PostGoodsReceipt_LotOptional_BlankExpiry_Succeeds()
    {
        await SetLot1ExpiryControlAsync(IvExpiryControlModes.Optional);
        var batchNo = await CreateGoodsReceiptDraftAsync(expiry: null);

        var result = await CreatePosting().PostAsync(IvTrxTypes.GoodsReceive, [batchNo]);

        Assert.True(result.Succeeded, result.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        var lot = Assert.Single(await db.IvLots.ToListAsync());
        Assert.Null(lot.ExpiryDate);
        Assert.Equal(3m, await db.IvBalLocs.Select(x => x.StdQty).SingleAsync());
    }

    [Fact]
    public async Task PostGoodsReceipt_LotRequired_BlankExpiry_FailsClosed()
    {
        await SetLot1ExpiryControlAsync(IvExpiryControlModes.Required);
        var batchNo = await CreateGoodsReceiptDraftAsync(expiry: null);

        var result = await CreatePosting().PostAsync(IvTrxTypes.GoodsReceive, [batchNo]);

        Assert.False(result.Succeeded);
        Assert.Contains("expiry date is required", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.IvLots.ToListAsync());
        Assert.Empty(await db.IvBalLocs.ToListAsync());
    }

    [Fact]
    public async Task PostGoodsReceipt_EnteredExpiryBeforeBatchDate_FailsClosed()
    {
        await SetLot1ExpiryControlAsync(IvExpiryControlModes.Optional);
        var batchNo = await CreateGoodsReceiptDraftAsync(expiry: FixedToday.AddDays(-1));

        var result = await CreatePosting().PostAsync(IvTrxTypes.GoodsReceive, [batchNo]);

        Assert.False(result.Succeeded);
        Assert.Contains("transaction date", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.IvLots.ToListAsync());
        Assert.Empty(await db.IvBalLocs.ToListAsync());
    }

    [Fact]
    public async Task RollbackGoodsReceipt_WithNullLotExpiry_Succeeds()
    {
        await SetLot1ExpiryControlAsync(IvExpiryControlModes.None);
        var batchNo = await CreateGoodsReceiptDraftAsync(expiry: null);
        var posting = CreatePosting();

        Assert.True((await posting.PostAsync(IvTrxTypes.GoodsReceive, [batchNo])).Succeeded);
        var rollback = await posting.RollbackAsync(IvTrxTypes.GoodsReceive, [batchNo]);

        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(IvBatchStatuses.New, await db.IvTrxBatches
            .Where(x => x.BatchNo == batchNo)
            .Select(x => x.BatchStatus)
            .SingleAsync());
        Assert.Equal(0m, await db.IvBalLocs.Select(x => x.StdQty).SingleAsync());
        Assert.Equal(0m, await db.PoOrderDetails.Select(x => x.RecvQty).SingleAsync());
        Assert.Empty(await db.IvTrxHistories.ToListAsync());
        Assert.Null((await db.IvLots.SingleAsync()).ExpiryDate);
    }

    [Fact]
    public void Posting_service_requires_approval_guard()
    {
        var ex = Assert.Throws<ArgumentNullException>(() =>
            new IvInventoryPostingService(
                _factory,
                InventoryTenantTestHelper.CreateTenantContext(),
                Access().Object,
                new IvStockPostingRepository(),
                new IvStockCommonRepository(_factory),
                new PoOrderRepository(),
                NullLogger<IvInventoryPostingService>.Instance,
                currentDate: new FixedCurrentDateService(DateTime.MaxValue.Date),
                approval: null));
        Assert.Equal("approval", ex.ParamName);
    }

    [Fact]
    public async Task PostGoodsReceipt_UnapprovedPo_FailsClosed()
    {
        await SetLot1ExpiryControlAsync(IvExpiryControlModes.None);
        var batchNo = await CreateGoodsReceiptDraftAsync(expiry: null);
        var guard = new RecordingProcurementApprovalGuard
        {
            ReceivableError = "This document is still waiting for approval."
        };

        var result = await CreatePosting(approval: guard).PostAsync(IvTrxTypes.GoodsReceive, [batchNo]);

        Assert.False(result.Succeeded);
        Assert.Contains(
            "Purchase Order PO-POST-7001 needs approval before this receipt can be posted.",
            result.ErrorMessage);
        Assert.Equal(1, guard.ReceivableCalls);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(IvBatchStatuses.New, await db.IvTrxBatches
            .Where(x => x.BatchNo == batchNo)
            .Select(x => x.BatchStatus)
            .SingleAsync());
        Assert.Equal(0m, await db.PoOrderDetails.Select(x => x.RecvQty).SingleAsync());
        Assert.Empty(await db.IvBalLocs.ToListAsync());
    }

    [Fact]
    public async Task PostGoodsReceipt_DisabledGuard_Succeeds()
    {
        await SetLot1ExpiryControlAsync(IvExpiryControlModes.None);
        var batchNo = await CreateGoodsReceiptDraftAsync(expiry: null);

        var result = await CreatePosting(approval: TestDisabledProcurementApprovalGuard.Instance)
            .PostAsync(IvTrxTypes.GoodsReceive, [batchNo]);

        Assert.True(result.Succeeded, result.ErrorMessage);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(IvBatchStatuses.Posted, await db.IvTrxBatches
            .Where(x => x.BatchNo == batchNo)
            .Select(x => x.BatchStatus)
            .SingleAsync());
        Assert.Equal(3m, await db.PoOrderDetails.Select(x => x.RecvQty).SingleAsync());
    }

    [Fact]
    public async Task RollbackGoodsReceipt_BlockingGuard_DoesNotCallReceivable()
    {
        await SetLot1ExpiryControlAsync(IvExpiryControlModes.None);
        var batchNo = await CreateGoodsReceiptDraftAsync(expiry: null);
        Assert.True((await CreatePosting().PostAsync(IvTrxTypes.GoodsReceive, [batchNo])).Succeeded);

        var guard = new RecordingProcurementApprovalGuard
        {
            ReceivableError = "This document is still waiting for approval."
        };
        var rollback = await CreatePosting(approval: guard).RollbackAsync(IvTrxTypes.GoodsReceive, [batchNo]);

        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        Assert.Equal(0, guard.ReceivableCalls);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0m, await db.PoOrderDetails.Select(x => x.RecvQty).SingleAsync());
    }

    [Fact]
    public async Task Max_selection_rejected()
    {
        var mr = CreateMr();
        var nos = Enumerable.Range(1, 11).ToList();
        var result = await mr.PostAsync(nos);
        Assert.False(result.Succeeded);
        Assert.Contains("10", result.ErrorMessage);
    }

    [Fact]
    public async Task Wrong_trx_type_rejected()
    {
        var posting = CreatePosting();
        var result = await posting.PostAsync("XX", [1]);
        Assert.False(result.Succeeded);
        Assert.Contains("not implemented", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Reconcile_flags_mismatch_and_does_not_autofix()
    {
        var mr = CreateMr();
        var save = await mr.SaveNewAsync(Request(10m));
        Assert.True((await mr.PostAsync([save.BatchNo])).Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var bal = await db.IvBalLocs.SingleAsync();
            bal.StdQty = 99m;
            await db.SaveChangesAsync();
        }

        var recon = CreateReconcile();
        var report = await recon.ReconcileAsync();
        Assert.True(report.Succeeded);
        Assert.Contains(report.Findings, x => x.Code == "MISMATCH");
        Assert.Equal("INVENTORY DATA INTEGRITY ERROR", report.Status);

        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(99m, await verify.IvBalLocs.Select(x => x.StdQty).SingleAsync());
    }

    [Fact]
    public async Task Reconcile_non_stock_null_fk_is_not_orphan()
    {
        var mr = CreateMr();
        var save = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday,
            VendCode = "SUP01",
            Lines = [Line("NS01", 3m)]
        });
        Assert.True((await mr.PostAsync([save.BatchNo])).Succeeded);

        var report = await CreateReconcile().ReconcileAsync();
        Assert.DoesNotContain(report.Findings, x => x.Code == "ORPHAN_HISTORY");
    }

    private static async Task AssertInvariantAsync(AppDbContext db, int balLocId)
    {
        var bal = await db.IvBalLocs.SingleAsync(x => x.Id == balLocId);
        var inbound = await db.IvTrxHistories
            .Where(x => x.ToBalLocId == balLocId)
            .SumAsync(x => x.ToStdQty ?? 0m);
        var outbound = await db.IvTrxHistories
            .Where(x => x.FromBalLocId == balLocId)
            .SumAsync(x => x.FrStdQty ?? 0m);
        Assert.Equal(IvQty.Round(bal.StdQty), IvQty.Round(inbound - outbound));
    }

    private static IvMiscReceiptSaveRequest Request(decimal qty) =>
        new()
        {
            TrxDate = FixedToday,
            VendCode = "SUP01",
            Lines = [Line("A100", qty)]
        };

    private static IvMiscReceiptLineRequest Line(string iCode, decimal qty) =>
        new()
        {
            ICode = iCode,
            ToWarehouse = "MAIN",
            ToLocation = "BIN1",
            Quantity = qty,
            Uom = "EA",
            IClassCode = "RAW",
            IStatus = "ACTIVE",
            UnitPrice = 1m,
            PriceConfirmed = true,
            Reason = "ADJ"
        };

    private async Task SetLot1ExpiryControlAsync(string expiryControl)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "LOT1");
        item.ExpiryControl = expiryControl;
        await db.SaveChangesAsync();
    }

    private async Task<int> CreateGoodsReceiptDraftAsync(DateTime? expiry)
    {
        const int batchNo = 7001;
        const string poNo = "PO-POST-7001";

        await using var db = await _factory.CreateDbContextAsync();
        db.PoOrders.Add(new PoOrder
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            PoNo = poNo,
            PoRelNo = 0,
            PoDate = FixedToday,
            VendCode = "SUP01",
            VendName = "Alpha Supplier",
            CurCode = "MYR",
            Status = PoOrderStatuses.New,
            RowVersion = Guid.NewGuid().ToByteArray(),
            Details =
            [
                new PoOrderDetail
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    PoNo = poNo,
                    PoRelNo = 0,
                    Line = 1,
                    ICode = "LOT1",
                    IDesc = "Lot item",
                    PoUnitPrice = 1m,
                    PoQty = 3m,
                    PoPurQty = 3m,
                    WtQty = 3m,
                    Amount = 3m,
                    NetAmount = 3m,
                    RecvQty = 0m,
                    ReturnQty = 0m,
                    BalanceQty = 3m,
                    OverRecvQty = 0m,
                    InvoicedQty = 0m,
                    PackSz = 1m,
                    StdUom = "EA",
                    PurchaseUom = "EA",
                    CurCode = "MYR",
                    ToWarehouse = "MAIN",
                    OneTime = false
                }
            ]
        });
        db.IvTrxBatches.Add(new IvTrxBatch
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            BatchNo = batchNo,
            TrxDtTime = FixedToday,
            TrxType = IvTrxTypes.GoodsReceive,
            BatchStatus = IvBatchStatuses.New,
            RefNo = "GR-POST-7001",
            VendCode = "SUP01",
            LocationCode = "SITE",
            Details =
            [
                new IvTrxBatchDetail
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    BatchNo = batchNo,
                    TrxLineNo = 1,
                    TrxType = IvTrxTypes.GoodsReceive,
                    ICode = "LOT1",
                    IDesc = "Lot item",
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToLotNo = "POST-LOT-1",
                    ToStdQty = 3m,
                    ToStdUom = "EA",
                    ToPurQty = 3m,
                    ToPurUom = "EA",
                    IStatus = "ACTIVE",
                    IClassCode = "RAW",
                    ExpiryDate = expiry,
                    PoNo = poNo,
                    PoRelNo = 0,
                    PoLineNo = 1,
                    UnitPrice = 1m,
                    CostPrice = 1m,
                    BaseUnitPrices = 1m,
                    PriceEvidence = $"PO_PROVISIONAL|PO={poNo}/0/1|CUR=MYR|RATE=1",
                    Currency = "MYR"
                }
            ]
        });
        await db.SaveChangesAsync();
        return batchNo;
    }

    private IvMiscReceiptService CreateMr(bool canPost = true, bool canRollback = true)
    {
        var access = Access(canPost, canRollback);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var postingRepo = new IvStockPostingRepository();
        var posting = new IvInventoryPostingService(
            _factory, tenant, access.Object, postingRepo,
            new IvStockCommonRepository(_factory),
            new PoOrderRepository(),
            NullLogger<IvInventoryPostingService>.Instance,
            currentDate: new FixedCurrentDateService(DateTime.MaxValue.Date),
            approval: TestDisabledProcurementApprovalGuard.Instance);

        return new IvMiscReceiptService(
            _factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(FixedToday),
            new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(),
            postingRepo, posting,
            new PoSupplierRepository(_factory),
            new IvUomConversionService(_factory),
            NullLogger<IvMiscReceiptService>.Instance);
    }

    private IvInventoryPostingService CreatePosting(
        DateTime? businessDate = null,
        IProcurementApprovalGuard? approval = null) =>
        new IvInventoryPostingService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(),
            Access().Object,
            new IvStockPostingRepository(),
            new IvStockCommonRepository(_factory),
            new PoOrderRepository(),
            NullLogger<IvInventoryPostingService>.Instance,
            currentDate: new FixedCurrentDateService(businessDate ?? DateTime.MaxValue.Date),
            approval: approval ?? TestDisabledProcurementApprovalGuard.Instance);

    private sealed class RecordingProcurementApprovalGuard : IProcurementApprovalGuard
    {
        public string? ReceivableError { get; init; }
        public int ReceivableCalls { get; private set; }

        public Task<string?> AssertPrConvertibleAsync(
            AppDbContext db, string companyCode, string branchCode, string prNo, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<string?> AssertPoReceivableAsync(
            AppDbContext db, string companyCode, string branchCode, string poNo, short poRelNo, CancellationToken cancellationToken = default)
        {
            ReceivableCalls++;
            return Task.FromResult(ReceivableError);
        }

        public Task<string?> AssertPoCloseableAsync(
            AppDbContext db, string companyCode, string branchCode, string poNo, short poRelNo, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<string?> AssertDocumentMaterialEditAsync(
            AppDbContext db, string companyCode, string branchCode, string docType, string docNo, short docRev,
            string newFingerprint, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<string?> AssertAttachmentMutationAsync(
            AppDbContext db, string companyCode, string branchCode, string docType, string docNo, short docRev,
            CancellationToken cancellationToken = default, bool deleting = false) =>
            Task.FromResult<string?>(null);

        public Task<string?> ClosePendingOnDocumentCancelAsync(
            AppDbContext db, string companyCode, string branchCode, string docType, string docNo, short docRev,
            string actorUserId, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task LockInstancesAsync(
            AppDbContext db, string companyCode, string branchCode, string docType,
            IEnumerable<(string DocNo, short DocRev)> keys, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<string?> LockPublishedPolicyAsync(
            AppDbContext db, string companyCode, string docType, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<bool> IsPrVisibleForPoAsync(
            AppDbContext db, string companyCode, string branchCode, string prNo, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<string?> EvaluatePrConvertibleReadOnlyAsync(
            AppDbContext db, string companyCode, string branchCode, string prNo, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<IReadOnlySet<string>> FilterConvertiblePrNosReadOnlyAsync(
            AppDbContext db, string companyCode, string branchCode, IReadOnlyCollection<string> prNos,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(
                prNos.ToHashSet(StringComparer.OrdinalIgnoreCase));

        public Task<bool> IsPoVisibleForGrAsync(
            AppDbContext db, string companyCode, string branchCode, string poNo, short poRelNo, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> CanReadDocumentAsync(
            AppDbContext db, string companyCode, string branchCode, string docType, string docNo, short docRev,
            string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private IIvInventoryReconciliationService CreateReconcile() =>
        new IvInventoryReconciliationService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(),
            Access().Object);

    private static Mock<IAccessRightService> Access(bool canPost = true, bool canRollback = true)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        access.Setup(x => x.CanAsync(MenuCodes.InventoryMiscReceipt, PermissionCodes.Post, It.IsAny<CancellationToken>()))
            .ReturnsAsync(canPost);
        access.Setup(x => x.CanAsync(MenuCodes.InventoryMiscReceipt, PermissionCodes.Rollback, It.IsAny<CancellationToken>()))
            .ReturnsAsync(canRollback);
        return access;
    }
}
