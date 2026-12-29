using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.Subcon;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Tests.Inventory.Transaction;
using ErpWeb.Tests.Procurement.Transaction;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Subcon;

[Trait(TestCategories.Name, TestCategories.Subcon)]
public sealed class SubconLiveCustodyPostingTests : IAsyncLifetime
{
    private static readonly DateTime Today = new(2026, 8, 26);

    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly Mock<IInventoryTenantContext> _tenant = new();
    private readonly Mock<IAccessRightService> _access = new();
    private readonly InventoryTenantScope _scope;

    public SubconLiveCustodyPostingTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _factory = InventoryLedgerTestFixture.CreateSqliteFactory(_connection);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();

        _scope = new InventoryTenantScope
        {
            CompanyCode = InventoryLedgerTestFixture.CompanyCode,
            BranchCode = InventoryLedgerTestFixture.BranchCode,
            LocationCode = InventoryLedgerTestFixture.BranchCode,
            UserId = "tester"
        };
        _tenant.Setup(x => x.TryCompanyScope()).Returns(_scope);
        _tenant.Setup(x => x.TryBranchScope()).Returns(_scope);
        _tenant.Setup(x => x.TryWriteScope()).Returns(_scope);
        GrantAll();
    }

    public async Task InitializeAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        await InventoryLedgerTestFixture.SeedCompanyAsync(db);
        await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);

        db.PoSuppliers.Add(new PoSupplier
        {
            CompanyCode = _scope.CompanyCode,
            BranchCode = _scope.BranchCode!,
            SuppCode = "SUP01",
            SuppName = "Subcon Coating Sdn Bhd",
            IsActive = true
        });
        db.IvWarehouses.AddRange(
            new IvWarehouse
            {
                CompanyCode = _scope.CompanyCode,
                BranchCode = _scope.BranchCode!,
                WarehouseCode = "MAIN",
                WarehouseDesc = "Main Store",
                WarehouseType = "NORMAL",
                IsActive = true,
                RowVersion = [1]
            },
            new IvWarehouse
            {
                CompanyCode = _scope.CompanyCode,
                BranchCode = _scope.BranchCode!,
                WarehouseCode = "SUBCON",
                WarehouseDesc = "Subcontractor Custody",
                WarehouseType = SubconCustodyConstants.CustodyWarehouseType,
                IsActive = true,
                RowVersion = [1]
            });
        db.IvLocations.AddRange(
            new IvLocation
            {
                CompanyCode = _scope.CompanyCode,
                BranchCode = _scope.BranchCode!,
                WarehouseCode = "MAIN",
                LocCode = "BIN1",
                LocDesc = "Main Bin 1",
                IsActive = true,
                RowVersion = [1]
            },
            new IvLocation
            {
                CompanyCode = _scope.CompanyCode,
                BranchCode = _scope.BranchCode!,
                WarehouseCode = "SUBCON",
                LocCode = "SUP01",
                LocDesc = "SUP01 Custody Bin",
                IsActive = true,
                RowVersion = [1]
            });
        db.MsUoms.AddRange(
            new MsUom { CompanyCode = _scope.CompanyCode, UomCode = "EA", UomDesc = "Each", IsActive = true },
            new MsUom { CompanyCode = _scope.CompanyCode, UomCode = "BOX", UomDesc = "Box of 10", IsActive = true });
        db.IvClasses.Add(new IvClass { CompanyCode = _scope.CompanyCode, IClassCode = "RAW", IsActive = true });
        db.IvStatuses.Add(new IvStatus { CompanyCode = _scope.CompanyCode, IStatus = "ACTIVE", IsActive = true });
        db.IvStockMasters.AddRange(
            new IvStockMaster
            {
                CompanyCode = _scope.CompanyCode,
                ICode = "A100",
                IDesc = "Steel Plate",
                IClassCode = "RAW",
                StdUom = "EA",
                StockControl = true,
                LotControl = false,
                DefWarehouse = "MAIN",
                DefLocation = "BIN1",
                IsActive = true,
                PurchasePrice = 5m
            },
            new IvStockMaster
            {
                CompanyCode = _scope.CompanyCode,
                ICode = "B200",
                IDesc = "Bolt Pack",
                IClassCode = "RAW",
                StdUom = "EA",
                StockControl = true,
                LotControl = false,
                DefWarehouse = "MAIN",
                DefLocation = "BIN1",
                IsActive = true,
                PurchasePrice = 2m
            });
        db.IvItemUomConversions.Add(new IvItemUomConversion
        {
            CompanyCode = _scope.CompanyCode,
            ItemCode = "A100",
            FromUom = "BOX",
            ToUom = "EA",
            FromQty = 1m,
            ToQty = 10m,
            RoundingScale = 4,
            RoundingMode = IvUomRoundingModes.AwayFromZero,
            IsActive = true,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "TEST"
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task Wave2_outstanding_separates_posted_receipts_and_drafts_and_preserves_purpose()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var sent = await svc.SaveDispatchDraftAsync(new()
        {
            TrxDate = Today, PromisedReturnDate = Today.AddDays(1), SupplierCode = "SUP01",
            Lines = [new() { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 20m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(sent.Succeeded, sent.ErrorMessage);
        var posted = await svc.PostDispatchAsync(new() { DocNo = sent.Dispatch!.DocNo, RowVersion = sent.Dispatch.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        async Task<SubconReceiptDto> Draft(decimal qty, string purpose)
        {
            var result = await svc.SaveReceiptDraftAsync(new()
            {
                TrxDate = Today, SupplierCode = "SUP01", ReceiptPurpose = purpose,
                Lines = [new() { LineNo = 1, DispatchDocNo = sent.Dispatch.DocNo, DispatchLineNo = 1, Qty = qty }]
            });
            Assert.True(result.Succeeded, result.ErrorMessage);
            return result.Receipt!;
        }
        var goods = await Draft(8m, SubconReceiptPurposes.Goods);
        var received = await svc.PostReceiptAsync(new() { DocNo = goods.DocNo, RowVersion = goods.RowVersion });
        Assert.True(received.Succeeded, received.ErrorMessage);
        Assert.Equal(SubconReceiptPurposes.Goods, received.Receipt!.ReceiptPurpose);
        var material = await Draft(3m, SubconReceiptPurposes.ReturnMaterial);
        var result = await svc.SearchOutstandingAsync(new() { Today = Today.AddDays(2), View = "Overdue", SearchText = material.DocNo });
        Assert.True(result.Succeeded, result.ErrorMessage);
        var row = Assert.Single(result.Outstanding!.Rows);
        Assert.False(row.HasException);
        Assert.Equal(20m, row.Sent);
        Assert.Equal(8m, row.PostedBack);
        Assert.Equal(12m, row.AtSupplier);
        Assert.Equal(3m, row.InDrafts);
        Assert.Equal(9m, row.CanReceiveNow);
        var due = await svc.SearchOutstandingAsync(new() { Today = Today.AddDays(1), View = "Due Today" });
        Assert.Single(due.Outstanding!.Rows);
        var next = await svc.SearchOutstandingAsync(new() { Today = Today.AddDays(2), Take = 1, Skip = 1 });
        Assert.Equal(1, next.Outstanding!.TotalCount);
        Assert.Empty(next.Outstanding.Rows);
        var rolled = await svc.RollbackReceiptAsync(new() { DocNo = received.Receipt.DocNo, RowVersion = received.Receipt.RowVersion });
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        Assert.Equal(SubconReceiptPurposes.Goods, rolled.Receipt!.ReceiptPurpose);
        var after = Assert.Single((await svc.SearchOutstandingAsync(new() { Today = Today })).Outstanding!.Rows);
        Assert.Equal(20m, after.AtSupplier);
        Assert.Equal(11m, after.InDrafts);
        Assert.Equal(9m, after.CanReceiveNow);
    }

    [Fact]
    public async Task Fractional_receipt_splits_close_exact_dispatch_residual_and_repost()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var conversion = await db.IvItemUomConversions.SingleAsync(c => c.ItemCode == "A100");
            conversion.FromQty = 3m;
            conversion.ToQty = 1m;
            await db.SaveChangesAsync();
        }
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var sent = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today, SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "BOX",
                Qty = 3m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(sent.Succeeded, sent.ErrorMessage);
        var dispatch = await svc.PostDispatchAsync(new SubconKeyCommand
            { DocNo = sent.Dispatch!.DocNo, RowVersion = sent.Dispatch.RowVersion });
        Assert.True(dispatch.Succeeded, dispatch.ErrorMessage);
        await AssertStockAndValueAsync(99m, 1m, 500m, "WAC");
        var expected = new[] { 0.3333m, 0.3334m, 0.3333m };
        var received = 0m;
        SubconReceiptDto? last = null;
        foreach (var baseQty in expected)
        {
            last = await PostSimpleReceiveBackAsync(svc, dispatch.Dispatch!, 1m, Today);
            Assert.Equal(baseQty, last.Lines.Single().BaseQty);
            received += baseQty;
            await AssertStockAndValueAsync(99m + received, 1m - received, 500m, "WAC");
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(received, (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty);
        }
        Assert.Equal(1m, received);
        var undone = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = last!.DocNo, RowVersion = last.RowVersion });
        Assert.True(undone.Succeeded, undone.ErrorMessage);
        await AssertStockAndValueAsync(99.6667m, 0.3333m, 500m, "WAC");
        var repost = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = undone.Receipt!.DocNo, RowVersion = undone.Receipt.RowVersion });
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        Assert.Equal(0.3333m, repost.Receipt!.Lines.Single().BaseQty);
        await AssertStockAndValueAsync(100m, 0m, 500m, "WAC");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Future_dated_subcon_draft_can_save_but_cannot_post(bool receiveBack)
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices(businessDate: Today);
        await EnableLiveCustodyPolicyAsync(svc);
        var date = Today.AddDays(1);
        SubconKeyCommand command;
        if (receiveBack)
        {
            var send = await PostSimpleDispatchAsync(svc, 20m);
            var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
            {
                TrxDate = date, SupplierCode = "SUP01",
                Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = send.DocNo, DispatchLineNo = 1, Qty = 10m }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            command = new SubconKeyCommand { DocNo = draft.Receipt!.DocNo, RowVersion = draft.Receipt.RowVersion };
        }
        else
        {
            var draft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
            {
                TrxDate = date, SupplierCode = "SUP01", Lines =
                [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 10m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            command = new SubconKeyCommand { DocNo = draft.Dispatch!.DocNo, RowVersion = draft.Dispatch.RowVersion };
        }
        async Task<(int Batches, int Histories, int Roots, int Facts, int Links, int Allocations)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            return (await db.IvTrxBatches.CountAsync(), await db.IvTrxHistories.CountAsync(),
                await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.SubconPostingLinks.CountAsync(), await db.SubconCustodyAllocations.CountAsync());
        }
        var before = await SnapshotAsync();
        var post = receiveBack ? await svc.PostReceiptAsync(command) : await svc.PostDispatchAsync(command);
        Assert.False(post.Succeeded);
        Assert.Contains("date", post.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await SnapshotAsync());
        await AssertStockAndValueAsync(receiveBack ? 80m : 100m, receiveBack ? 20m : 0m, 500m, "WAC");
        Assert.Equal(SubconStatuses.New, receiveBack
            ? (await svc.GetReceiptAsync(command.DocNo)).Receipt!.Status
            : (await svc.GetDispatchAsync(command.DocNo)).Dispatch!.Status);
    }

    [Fact]
    public async Task Unsupported_backdated_multi_line_send_out_is_refused_without_mutation()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC", openingDate: Today.AddDays(-10));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        await PostLaterIssueForSubconReplayAsync();
        var draft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today.AddDays(-5), SupplierCode = "SUP01", Lines =
            [
                new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 2m, WarehouseCode = "MAIN", LocationCode = "BIN1" },
                new SubconDispatchLineSaveCommand { LineNo = 2, ItemCode = "A100", Uom = "EA", Qty = 3m, WarehouseCode = "MAIN", LocationCode = "BIN1" }
            ]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        async Task<(int Roots, int Facts, int Batches, int Histories, int Allocations, int Links, decimal Qty, decimal Value)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var cost = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.IvTrxBatches.CountAsync(), await db.IvTrxHistories.CountAsync(),
                await db.SubconCustodyAllocations.CountAsync(), await db.SubconPostingLinks.CountAsync(),
                cost.OnHandBaseQty, cost.InventoryValue);
        }
        var before = await SnapshotAsync();
        var post = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = draft.Dispatch!.DocNo, RowVersion = draft.Dispatch.RowVersion });
        Assert.False(post.Succeeded);
        Assert.Contains("backdated", post.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await SnapshotAsync());
        Assert.Equal(SubconStatuses.New, (await svc.GetDispatchAsync(draft.Dispatch.DocNo)).Dispatch!.Status);
        await using var after = await _factory.CreateDbContextAsync();
        Assert.Equal(90m, (await after.IvBalLocs.SingleAsync(x => x.ICode == "A100" && x.WhCode == "MAIN")).StdQty);
        Assert.False(await after.IvBalLocs.AnyAsync(x => x.WhCode == "SUBCON"));
    }
    [Theory]
    [InlineData(false)] // S03: changed UOM master
    [InlineData(true)] // S16: latest-first receipt reversal and exact repost
    public async Task Receipt_uses_posted_dispatch_ratio_after_UOM_master_changes(bool verifyLatestFirstCorrection)
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var send = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today, SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand
            { LineNo = 1, ItemCode = "A100", Uom = "BOX", Qty = 7m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(send.Succeeded, send.ErrorMessage);
        var posted = await svc.PostDispatchAsync(new SubconKeyCommand
            { DocNo = send.Dispatch!.DocNo, RowVersion = send.Dispatch.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var conversion = await db.IvItemUomConversions.SingleAsync(x => x.ItemCode == "A100" && x.FromUom == "BOX");
            conversion.ToQty = 8m;
            await db.SaveChangesAsync();
        }

        var receipts = new List<SubconReceiptDto>();
        foreach (var (entered, expected) in new[] { (4m, 40m), (3m, 30m) })
        {
            var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
            {
                TrxDate = Today, SupplierCode = "SUP01", Lines =
                [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = posted.Dispatch!.DocNo, DispatchLineNo = 1, Qty = entered }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            var back = await svc.PostReceiptAsync(new SubconKeyCommand
                { DocNo = draft.Receipt!.DocNo, RowVersion = draft.Receipt.RowVersion });
            Assert.True(back.Succeeded, back.ErrorMessage);
            Assert.Equal(expected, back.Receipt!.Lines.Single().BaseQty);
            receipts.Add(back.Receipt!);
        }
        await AssertStockAndValueAsync(mainQty: 100m, subconQty: 0m, expectedValue: 500m, "WAC");
        if (!verifyLatestFirstCorrection) return;
        // S16 (approved scope revision): the unsupported earlier rollback must fail atomically.
        int roots, facts, links;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
            links = await db.SubconPostingLinks.CountAsync();
        }
        var refused = await svc.RollbackReceiptAsync(new SubconKeyCommand
            { DocNo = receipts[0].DocNo, RowVersion = receipts[0].RowVersion });
        Assert.False(refused.Succeeded);
        Assert.Contains("Backdated WAC replay cannot yet cross a subcontractor custody transfer.", refused.ErrorMessage!);
        Assert.Contains("latest-first", refused.ErrorMessage!);
        await AssertStockAndValueAsync(mainQty: 100m, subconQty: 0m, expectedValue: 500m, "WAC");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(roots, await db.StockPostings.CountAsync());
            Assert.Equal(facts, await db.StockValuationFacts.CountAsync());
            Assert.Equal(links, await db.SubconPostingLinks.CountAsync());
            foreach (var receipt in receipts)
                Assert.Equal(SubconStatuses.Posted, (await db.SubconReceipts.SingleAsync(r => r.DocNo == receipt.DocNo)).Status);
            Assert.Equal(70m, (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty);
        }

        // Latest-first correction uses existing reversal controls, never custom replay.
        var latest = await svc.RollbackReceiptAsync(new SubconKeyCommand
            { DocNo = receipts[1].DocNo, RowVersion = receipts[1].RowVersion });
        Assert.True(latest.Succeeded, latest.ErrorMessage);
        await AssertStockAndValueAsync(mainQty: 70m, subconQty: 30m, expectedValue: 500m, "WAC");
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(40m, (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty);

        var first = await svc.RollbackReceiptAsync(new SubconKeyCommand
            { DocNo = receipts[0].DocNo, RowVersion = receipts[0].RowVersion });
        Assert.True(first.Succeeded, first.ErrorMessage);
        await AssertStockAndValueAsync(mainQty: 30m, subconQty: 70m, expectedValue: 500m, "WAC");
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(0m, (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty);

        // Repost in original order; retain the sealed base quantities despite the changed UOM master.
        var repostedFirst = await svc.PostReceiptAsync(new SubconKeyCommand
            { DocNo = first.Receipt!.DocNo, RowVersion = first.Receipt.RowVersion });
        Assert.True(repostedFirst.Succeeded, repostedFirst.ErrorMessage);
        Assert.Equal(40m, repostedFirst.Receipt!.Lines.Single().BaseQty);
        await AssertStockAndValueAsync(mainQty: 70m, subconQty: 30m, expectedValue: 500m, "WAC");

        var repostedLatest = await svc.PostReceiptAsync(new SubconKeyCommand
            { DocNo = latest.Receipt!.DocNo, RowVersion = latest.Receipt.RowVersion });
        Assert.True(repostedLatest.Succeeded, repostedLatest.ErrorMessage);
        Assert.Equal(30m, repostedLatest.Receipt!.Lines.Single().BaseQty);
        await AssertStockAndValueAsync(mainQty: 100m, subconQty: 0m, expectedValue: 500m, "WAC");
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(70m, (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty);
    }
    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(20)]
    [InlineData(21)]
    public async Task Supplier_code_boundaries_and_implicit_bin_collision_are_enforced(int length)
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var code = new string('S', length);
        if (length <= 20)
        {
            await using var db = await _factory.CreateDbContextAsync();
            db.PoSuppliers.Add(new PoSupplier { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, SuppCode = code, SuppName = "Boundary supplier", IsActive = true });
            db.IvLocations.Add(new IvLocation { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, WarehouseCode = "SUBCON",
                LocCode = length == 10 ? code : "MAPPED", LocDesc = "Boundary custody bin", IsActive = true });
            await db.SaveChangesAsync();
        }
        var draft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today, SupplierCode = code,
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 10m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        if (length == 21)
        {
            Assert.False(draft.Succeeded);
            Assert.Equal(SubconMessages.SupplierCodeTooLong, draft.ErrorMessage);
            return;
        }
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var collision = await svc.SaveSupplierCustodyMapAsync(new SubconSupplierCustodyMapSaveCommand
            { SupplierCode = code, CustodyWarehouseCode = "SUBCON", CustodyLocationCode = "SUP01", IsActive = true });
        Assert.False(collision.Succeeded);
        var key = new SubconKeyCommand { DocNo = draft.Dispatch!.DocNo, RowVersion = draft.Dispatch.RowVersion };
        if (length > 10)
        {
            Assert.False((await svc.PostDispatchAsync(key)).Succeeded);
            var map = await svc.SaveSupplierCustodyMapAsync(new SubconSupplierCustodyMapSaveCommand
                { SupplierCode = code, CustodyWarehouseCode = "SUBCON", CustodyLocationCode = "MAPPED", IsActive = true });
            Assert.True(map.Succeeded, map.ErrorMessage);
        }
        var posted = await svc.PostDispatchAsync(key);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        Assert.Equal(length == 10 ? code : "MAPPED", posted.Dispatch!.Lines.Single().CustodyLocationCode);
        await AssertStockAndValueAsync(90m, 10m, 500m, "WAC", custodyLocation: length == 10 ? code : "MAPPED");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Processing_job_history_cannot_be_edited_or_deleted_and_cancel_is_atomic(bool legacyMissingReverseLink)
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        SubconJobSaveCommand JobCommand(string? jobNo = null, byte[]? jobVersion = null, byte[]? dispatchVersion = null, decimal qty = 20m) => new()
        {
            JobNo = jobNo, RowVersion = jobVersion, DispatchRowVersion = dispatchVersion,
            TrxDate = Today, JobKind = SubconJobKinds.Processing, Mode = SubconModes.Inventory, SupplierCode = "SUP01",
            Materials = [new SubconJobMaterialSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", RequiredQty = qty,
                SendNowQty = qty, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        };
        var created = await svc.SaveJobDraftAsync(JobCommand());
        Assert.True(created.Succeeded, created.ErrorMessage);
        var job = created.Job!;
        var draft = (await svc.GetDispatchAsync(job.PrimaryDispatchDocNo!)).Dispatch!;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var persistedJob = await db.SubconJobs.SingleAsync(j => j.JobNo == job.JobNo);
            var persistedDispatch = await db.SubconDispatches.SingleAsync(d => d.DocNo == draft.DocNo);
            Assert.Equal(persistedJob.Uid, persistedDispatch.JobId);
            Assert.Equal(persistedDispatch.DocNo, persistedJob.PrimaryDispatchDocNo);
        }
        Assert.False((await svc.DeleteDispatchDraftAsync(new SubconKeyCommand { DocNo = draft.DocNo, RowVersion = draft.RowVersion })).Succeeded);
        var posted = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = draft.DocNo, RowVersion = draft.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        Assert.False((await svc.SaveJobDraftAsync(JobCommand(job.JobNo, job.RowVersion, posted.Dispatch!.RowVersion, 10m))).Succeeded);
        var reversed = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = draft.DocNo, RowVersion = posted.Dispatch.RowVersion });
        Assert.True(reversed.Succeeded, reversed.ErrorMessage);
        Assert.False((await svc.SaveJobDraftAsync(JobCommand(job.JobNo, job.RowVersion, reversed.Dispatch!.RowVersion, 10m))).Succeeded);
        Assert.False((await svc.DeleteDispatchDraftAsync(new SubconKeyCommand { DocNo = draft.DocNo, RowVersion = reversed.Dispatch.RowVersion })).Succeeded);
        var cancel = new SubconCancelDraftCommand { DocKind = SubconPostingDocKinds.Dispatch, DocNo = draft.DocNo,
            RowVersion = reversed.Dispatch.RowVersion, ExpectedRevision = reversed.Dispatch.DocumentRevision, Reason = "Superseded job" };
        int roots, facts, links;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            roots = await db.StockPostings.CountAsync(); facts = await db.StockValuationFacts.CountAsync(); links = await db.SubconPostingLinks.CountAsync();
        }
        if (legacyMissingReverseLink)
        {
            // Simulate legacy ownership drift, not a repair. Cancellation must fail closed.
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var linked = await db.SubconDispatches.SingleAsync(d => d.DocNo == draft.DocNo);
                linked.JobId = null;
                await db.SaveChangesAsync();
            }
            var current = (await svc.GetDispatchAsync(draft.DocNo)).Dispatch!;
            var refused = await svc.CancelDraftAsync(new SubconCancelDraftCommand
            {
                DocKind = SubconPostingDocKinds.Dispatch, DocNo = current.DocNo,
                RowVersion = current.RowVersion, ExpectedRevision = current.DocumentRevision, Reason = "Legacy link drift"
            });
            Assert.False(refused.Succeeded);
            Assert.Contains("inconsistent", refused.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await AssertStockAndValueAsync(100m, 0m, 500m, "WAC");
            await using var after = await _factory.CreateDbContextAsync();
            var stored = await after.SubconDispatches.SingleAsync(d => d.DocNo == draft.DocNo);
            Assert.Equal(SubconStatuses.New, stored.Status);
            Assert.Null(stored.JobId);
            Assert.Null(stored.CancelledAtUtc);
            Assert.Equal(SubconStatuses.New, (await after.SubconJobs.SingleAsync(j => j.JobNo == job.JobNo)).Status);
            Assert.Equal(roots, await after.StockPostings.CountAsync());
            Assert.Equal(facts, await after.StockValuationFacts.CountAsync());
            Assert.Equal(links, await after.SubconPostingLinks.CountAsync());
            return;
        }
        var cancelled = await svc.CancelDraftAsync(cancel);
        Assert.True(cancelled.Succeeded, cancelled.ErrorMessage);
        Assert.Equal(SubconStatuses.Cancelled, cancelled.Dispatch!.Status);
        Assert.Equal("Superseded job", cancelled.Dispatch.CancelReason);
        Assert.NotNull(cancelled.Dispatch.CancelledAtUtc);
        var jobAfter = (await svc.GetJobAsync(job.JobNo)).Job!;
        Assert.Equal(SubconStatuses.Cancelled, jobAfter.Status);
        Assert.False((await svc.CancelDraftAsync(cancel)).Succeeded);
        Assert.False((await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = draft.DocNo, RowVersion = cancelled.Dispatch.RowVersion })).Succeeded);
        await AssertStockAndValueAsync(100m, 0m, 500m, "WAC");
        await using var end = await _factory.CreateDbContextAsync();
        Assert.Equal(roots, await end.StockPostings.CountAsync()); Assert.Equal(facts, await end.StockValuationFacts.CountAsync()); Assert.Equal(links, await end.SubconPostingLinks.CountAsync());
        Assert.False(await end.SubconCustodyAllocations.AnyAsync(a => a.IsActive));
    }

    [Fact]
    public async Task Planning_only_assembly_job_cannot_post_even_with_live_policy()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var job = await svc.SaveJobDraftAsync(new SubconJobSaveCommand
        {
            TrxDate = Today, JobKind = SubconJobKinds.Assembly, IsManualKit = true, Mode = SubconModes.Inventory, SupplierCode = "SUP01",
            TargetItemCode = "B200", TargetUom = "EA", TargetQty = 5m,
            Materials = [new SubconJobMaterialSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", RequiredQty = 20m,
                SendNowQty = 20m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(job.Succeeded, job.ErrorMessage);
        var draft = (await svc.GetDispatchAsync(job.Job!.PrimaryDispatchDocNo!)).Dispatch!;
        var denied = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = draft.DocNo, RowVersion = draft.RowVersion });
        Assert.False(denied.Succeeded);
        await AssertStockAndValueAsync(100m, 0m, 500m, "WAC");
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.SubconPostingLinks.ToListAsync());
        Assert.Empty(await db.SubconCustodyAllocations.ToListAsync());
        Assert.Equal(SubconStatuses.New, (await db.SubconDispatches.SingleAsync()).Status);
    }

    [Fact]
    public async Task Inactive_supplier_can_return_existing_custody_but_cannot_open_new_send_out()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await PostSimpleDispatchAsync(svc, qty: 20m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoSuppliers.SingleAsync(s => s.SuppCode == "SUP01")).IsActive = false;
            await db.SaveChangesAsync();
        }
        var newSend = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today, SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 5m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.False(newSend.Succeeded);
        Assert.Equal(SubconMessages.SupplierRequired, newSend.ErrorMessage);
        var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today, SupplierCode = "SUP01", Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo, DispatchLineNo = 1, Qty = 20m }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = draft.Receipt!.DocNo, RowVersion = draft.Receipt.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await AssertStockAndValueAsync(100m, 0m, 500m, "WAC");
        await using var end = await _factory.CreateDbContextAsync();
        Assert.Equal(20m, (await end.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty);
        Assert.Single(await end.SubconDispatches.ToListAsync());
    }

    [Theory]
    [InlineData(false)] // receipt history and allocation disagree
    [InlineData(true)] // receipt history and allocation agree, but contradict dispatched ratio
    public async Task Historical_receipt_drift_is_rejected_at_save_and_post_without_inventory_mutation(bool matchingWrongAllocation)
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await PostSimpleDispatchAsync(svc, qty: 20m);
        SubconReceiptSaveCommand Receipt(decimal qty) => new()
        {
            TrxDate = Today, SupplierCode = "SUP01", Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo, DispatchLineNo = 1, Qty = qty }]
        };
        var first = await svc.SaveReceiptDraftAsync(Receipt(5m));
        Assert.True(first.Succeeded, first.ErrorMessage);
        var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = first.Receipt!.DocNo, RowVersion = first.Receipt.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var second = await svc.SaveReceiptDraftAsync(Receipt(5m));
        Assert.True(second.Succeeded, second.ErrorMessage);
        int roots, facts, links, receipts;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // Synthetic historical corruption only. Never change posted records in an actual ERP database.
            var row = await db.SubconReceiptLines.SingleAsync(l => l.Receipt.DocNo == posted.Receipt!.DocNo);
            row.BaseQty = 4m;
            if (matchingWrongAllocation)
                (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty = 4m;
            await db.SaveChangesAsync();
            roots = await db.StockPostings.CountAsync(); facts = await db.StockValuationFacts.CountAsync();
            links = await db.SubconPostingLinks.CountAsync(); receipts = await db.SubconReceipts.CountAsync();
        }
        var save = await svc.SaveReceiptDraftAsync(Receipt(1m));
        Assert.False(save.Succeeded);
        Assert.Contains("inconsistent return quantities", save.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        var post = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = second.Receipt!.DocNo, RowVersion = second.Receipt.RowVersion });
        Assert.False(post.Succeeded);
        Assert.Contains("historical return quantities are inconsistent", post.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await AssertStockAndValueAsync(85m, 15m, 500m, "WAC");
        await using var end = await _factory.CreateDbContextAsync();
        Assert.Equal(roots, await end.StockPostings.CountAsync()); Assert.Equal(facts, await end.StockValuationFacts.CountAsync());
        Assert.Equal(links, await end.SubconPostingLinks.CountAsync()); Assert.Equal(receipts, await end.SubconReceipts.CountAsync());
        Assert.Equal(SubconStatuses.New, (await end.SubconReceipts.SingleAsync(r => r.DocNo == second.Receipt.DocNo)).Status);
        Assert.Equal(matchingWrongAllocation ? 4m : 5m, (await end.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty);
    }

    [Theory]
    [InlineData(false)] // receive-back post
    [InlineData(true)] // receive-back rollback
    public async Task Receipt_crash_after_link_write_unwinds_and_same_request_retries_once(bool reversal)
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, adapter) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await PostSimpleDispatchAsync(svc, qty: 20m);
        var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today, SupplierCode = "SUP01", Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo, DispatchLineNo = 1, Qty = 10m }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var receipt = draft.Receipt!;
        if (reversal)
        {
            var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = receipt.DocNo, RowVersion = receipt.RowVersion });
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            receipt = posted.Receipt!;
        }
        int roots, facts, links, batches, histories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            roots = await db.StockPostings.CountAsync(); facts = await db.StockValuationFacts.CountAsync(); links = await db.SubconPostingLinks.CountAsync();
            batches = await db.IvTrxBatches.CountAsync(); histories = await db.IvTrxHistories.CountAsync();
        }
        var key = new SubconKeyCommand { DocNo = receipt.DocNo, RowVersion = receipt.RowVersion, RequestId = Guid.NewGuid() };
        Task<SubconResult> Execute() => reversal ? svc.RollbackReceiptAsync(key) : svc.PostReceiptAsync(key);
        adapter.TestHookAfterSubconLinkWrite = () => throw new InvalidOperationException("Simulated receipt crash after link write");
        try { await Assert.ThrowsAsync<InvalidOperationException>(Execute); }
        finally { adapter.TestHookAfterSubconLinkWrite = null; }
        await AssertStockAndValueAsync(reversal ? 90m : 80m, reversal ? 10m : 20m, 500m, "WAC");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(roots, await db.StockPostings.CountAsync()); Assert.Equal(facts, await db.StockValuationFacts.CountAsync());
            Assert.Equal(links, await db.SubconPostingLinks.CountAsync()); Assert.Equal(batches, await db.IvTrxBatches.CountAsync()); Assert.Equal(histories, await db.IvTrxHistories.CountAsync());
            Assert.Equal(reversal ? SubconStatuses.Posted : SubconStatuses.New, (await db.SubconReceipts.SingleAsync(r => r.DocNo == receipt.DocNo)).Status);
            Assert.Equal(reversal ? 10m : 0m, (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty);
        }
        var retried = await Execute();
        Assert.True(retried.Succeeded, retried.ErrorMessage);
        var replay = await Execute();
        Assert.True(replay.Succeeded, replay.ErrorMessage);
        await AssertStockAndValueAsync(reversal ? 80m : 90m, reversal ? 20m : 10m, 500m, "WAC");
        await using var end = await _factory.CreateDbContextAsync();
        Assert.Equal(links + 1, await end.SubconPostingLinks.CountAsync());
        Assert.Equal(reversal ? 0m : 10m, (await end.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty);
    }

    [Fact]
    public async Task Cancel_requires_same_menu_access_and_cancel_reason_and_expected_revision()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await PostSimpleDispatchAsync(svc, qty: 20m);
        var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today, SupplierCode = "SUP01", Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo, DispatchLineNo = 1, Qty = 10m }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = draft.Receipt!.DocNo, RowVersion = draft.Receipt.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var rolled = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = posted.Receipt!.DocNo, RowVersion = posted.Receipt.RowVersion });
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        var receipt = rolled.Receipt!;
        SubconCancelDraftCommand Cmd(string reason = "Correct return", int? revision = null) => new()
        {
            DocKind = SubconPostingDocKinds.Receipt, DocNo = receipt.DocNo, RowVersion = receipt.RowVersion,
            ExpectedRevision = revision ?? receipt.DocumentRevision, Reason = reason
        };
        foreach (var permission in new[] { PermissionCodes.Access, PermissionCodes.Cancel })
        {
            GrantAll();
            _access.Setup(x => x.CanAsync(MenuCodes.SubconReceiveBack, permission, It.IsAny<CancellationToken>())).ReturnsAsync(false);
            var denied = await svc.CancelDraftAsync(Cmd());
            Assert.False(denied.Succeeded);
            Assert.Equal(SubconMessages.NotAuthorized, denied.ErrorMessage);
        }
        GrantAll();
        Assert.False((await svc.CancelDraftAsync(Cmd(" "))).Succeeded);
        Assert.False((await svc.CancelDraftAsync(Cmd(new string('x', 251)))).Succeeded);
        Assert.False((await svc.CancelDraftAsync(Cmd(revision: receipt.DocumentRevision + 1))).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var saved = await db.SubconReceipts.SingleAsync(r => r.DocNo == receipt.DocNo);
            Assert.Equal(SubconStatuses.New, saved.Status);
            Assert.Null(saved.CancelledAtUtc);
        }
        var cancelled = await svc.CancelDraftAsync(Cmd());
        Assert.True(cancelled.Succeeded, cancelled.ErrorMessage);
        Assert.Equal(SubconStatuses.Cancelled, cancelled.Receipt!.Status);
        Assert.Equal("Correct return", cancelled.Receipt.CancelReason);
        await AssertStockAndValueAsync(80m, 20m, 500m, "WAC");
    }

    [Fact]
    public async Task Latest_first_receipt_reversal_workflow_can_restore_dispatch_before_correction()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await PostSimpleDispatchAsync(svc, qty: 20m);
        var receipts = new List<SubconReceiptDto>();
        foreach (var qty in new[] { 8m, 12m })
        {
            var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
            {
                TrxDate = Today, SupplierCode = "SUP01", Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo, DispatchLineNo = 1, Qty = qty }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = draft.Receipt!.DocNo, RowVersion = draft.Receipt.RowVersion });
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            receipts.Add(posted.Receipt!);
        }
        await AssertStockAndValueAsync(100m, 0m, 500m, "WAC");
        foreach (var receipt in receipts.AsEnumerable().Reverse())
        {
            var reversed = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = receipt.DocNo, RowVersion = receipt.RowVersion });
            Assert.True(reversed.Succeeded, reversed.ErrorMessage);
            var cancelled = await svc.CancelDraftAsync(new SubconCancelDraftCommand { DocKind = SubconPostingDocKinds.Receipt,
                DocNo = receipt.DocNo, RowVersion = reversed.Receipt!.RowVersion, ExpectedRevision = reversed.Receipt.DocumentRevision, Reason = "Correct receipts in reverse order" });
            Assert.True(cancelled.Succeeded, cancelled.ErrorMessage);
        }
        await AssertStockAndValueAsync(80m, 20m, 500m, "WAC");
    }

    [Theory]
    [InlineData("WAC")]
    [InlineData("FIFO")]
    [InlineData("STANDARD")]
    public async Task SendOut_ReceiveBack_Rollback_Repost_conserves_qty_and_value_across_cost_methods(string method)
    {
        await SeedCostMethodAndOpeningStockAsync(method);
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);

        var expectedTotalValue = method == "FIFO" ? 680m : 500m;

        // 1. Save & Post Send-Out 70 EA (7 BOX -> 70 EA via UOM conversion!).
        var dispatchDraft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today,
            Mode = SubconModes.Inventory,
            SupplierCode = "SUP01",
            Lines =
            [
                new SubconDispatchLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "A100",
                    Uom = "BOX",
                    Qty = 7m,
                    WarehouseCode = "MAIN",
                    LocationCode = "BIN1"
                }
            ]
        });
        Assert.True(dispatchDraft.Succeeded, dispatchDraft.ErrorMessage);

        var postedDispatch = await svc.PostDispatchAsync(new SubconKeyCommand
        {
            DocNo = dispatchDraft.Dispatch!.DocNo,
            RowVersion = dispatchDraft.Dispatch.RowVersion,
            RequestId = Guid.NewGuid()
        });
        Assert.True(postedDispatch.Succeeded, postedDispatch.ErrorMessage);
        Assert.Equal(SubconStatuses.Posted, postedDispatch.Dispatch!.Status);
        Assert.NotNull(postedDispatch.Dispatch.PostedTrxBatchNo);

        await AssertStockAndValueAsync(mainQty: 30m, subconQty: 70m, expectedValue: expectedTotalValue, method);

        // Verify reconciliation reports 0 variance.
        var recon1 = await svc.GetCustodyReconciliationAsync("SUP01");
        Assert.True(recon1.Succeeded, recon1.ErrorMessage);
        var r1 = Assert.Single(recon1.Reconciliation!);
        Assert.Equal(70m, r1.AllocatedDispatchedBaseQty);
        Assert.Equal(70m, r1.AllocatedOutstandingBaseQty);
        Assert.Equal(70m, r1.PhysicalCustodyBaseQty);
        Assert.True(r1.IsReconciled);

        // 2. Save & Post Partial Receive-Back of 4 BOX (= 40 EA).
        var receiptDraft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today,
            SupplierCode = "SUP01",
            Lines =
            [
                new SubconReceiptLineSaveCommand
                {
                    LineNo = 1,
                    DispatchDocNo = postedDispatch.Dispatch.DocNo,
                    DispatchLineNo = 1,
                    Qty = 4m
                }
            ]
        });
        Assert.True(receiptDraft.Succeeded, receiptDraft.ErrorMessage);

        var postedReceipt = await svc.PostReceiptAsync(new SubconKeyCommand
        {
            DocNo = receiptDraft.Receipt!.DocNo,
            RowVersion = receiptDraft.Receipt.RowVersion,
            RequestId = Guid.NewGuid()
        });
        Assert.True(postedReceipt.Succeeded, postedReceipt.ErrorMessage);
        Assert.Equal(SubconStatuses.Posted, postedReceipt.Receipt!.Status);

        await AssertStockAndValueAsync(mainQty: 70m, subconQty: 30m, expectedValue: expectedTotalValue, method);

        // 3. T11: Rollback Send-Out MUST fail while Receive-Back is still posted.
        var blockedRollback = await svc.RollbackDispatchAsync(new SubconKeyCommand
        {
            DocNo = postedDispatch.Dispatch.DocNo,
            RowVersion = postedDispatch.Dispatch.RowVersion
        });
        Assert.False(blockedRollback.Succeeded);
        Assert.Contains(postedReceipt.Receipt.DocNo, blockedRollback.ErrorMessage!);

        // 4. Rollback Receive-Back first -> returns 40 EA back to SUP01 custody.
        var rolledReceipt = await svc.RollbackReceiptAsync(new SubconKeyCommand
        {
            DocNo = postedReceipt.Receipt.DocNo,
            RowVersion = postedReceipt.Receipt.RowVersion
        });
        Assert.True(rolledReceipt.Succeeded, rolledReceipt.ErrorMessage);
        Assert.Equal(SubconStatuses.New, rolledReceipt.Receipt!.Status);
        await AssertStockAndValueAsync(mainQty: 30m, subconQty: 70m, expectedValue: expectedTotalValue, method);

        // Delete draft receipt so dispatch has zero dependent receipts, then Rollback Send-Out.
        var deletedReceipt = await svc.DeleteReceiptDraftAsync(new SubconKeyCommand
            { DocNo = rolledReceipt.Receipt.DocNo, RowVersion = rolledReceipt.Receipt.RowVersion });
        Assert.False(deletedReceipt.Succeeded);
        var cancelledReceipt = await svc.CancelDraftAsync(new SubconCancelDraftCommand
        {
            DocKind = SubconPostingDocKinds.Receipt, DocNo = rolledReceipt.Receipt.DocNo,
            RowVersion = rolledReceipt.Receipt.RowVersion, ExpectedRevision = rolledReceipt.Receipt.DocumentRevision, Reason = "Correct reversed receipt"
        });
        Assert.True(cancelledReceipt.Succeeded, cancelledReceipt.ErrorMessage);
        Assert.Equal(SubconStatuses.Cancelled, cancelledReceipt.Receipt!.Status);

        var rolledDispatch = await svc.RollbackDispatchAsync(new SubconKeyCommand
        {
            DocNo = postedDispatch.Dispatch.DocNo,
            RowVersion = postedDispatch.Dispatch.RowVersion
        });
        Assert.True(rolledDispatch.Succeeded, rolledDispatch.ErrorMessage);
        Assert.Equal(SubconStatuses.New, rolledDispatch.Dispatch!.Status);
        Assert.Equal(1, rolledDispatch.Dispatch.DocumentRevision);
        await AssertStockAndValueAsync(mainQty: 100m, subconQty: 0m, expectedValue: expectedTotalValue, method);

        // 5. Repost Send-Out (new active generation, new TR batch).
        var reposted = await svc.PostDispatchAsync(new SubconKeyCommand
        {
            DocNo = rolledDispatch.Dispatch.DocNo,
            RowVersion = rolledDispatch.Dispatch.RowVersion,
            RequestId = Guid.NewGuid()
        });
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        Assert.Equal(SubconStatuses.Posted, reposted.Dispatch!.Status);
        Assert.NotEqual(postedDispatch.Dispatch.PostedTrxBatchNo, reposted.Dispatch.PostedTrxBatchNo);
        await AssertStockAndValueAsync(mainQty: 30m, subconQty: 70m, expectedValue: expectedTotalValue, method);
    }

    [Fact]
    public async Task Custody_stock_is_excluded_from_MI_TR_StockCount_and_OnHandLookup_and_Subcon_TR_cannot_be_tampered_directly()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, posting, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);

        var draft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today,
            Mode = SubconModes.Inventory,
            SupplierCode = "SUP01",
            Lines =
            [
                new SubconDispatchLineSaveCommand
                {
                    LineNo = 1,
                    ItemCode = "A100",
                    Uom = "EA",
                    Qty = 60m,
                    WarehouseCode = "MAIN",
                    LocationCode = "BIN1"
                }
            ]
        });
        var posted = await svc.PostDispatchAsync(new SubconKeyCommand
        {
            DocNo = draft.Dispatch!.DocNo,
            RowVersion = draft.Dispatch.RowVersion
        });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var subconBatchNo = posted.Dispatch!.PostedTrxBatchNo!.Value;
        var custodyBalLocId = posted.Dispatch.Lines[0].CustodyBalLocId!.Value;

        // 1. On-hand lookup excludes SUBCON warehouse.
        var commonRepo = new IvStockCommonRepository(_factory);
        var (onHandRows, totalOnHand) = await commonRepo.SearchOnHandPagedAsync(
            _scope.CompanyCode, _scope.BranchCode!, "A100", null, 0, 50);
        Assert.Equal(1, totalOnHand);
        Assert.Equal("MAIN", Assert.Single(onHandRows).WhCode);

        // 2. Stock Count candidate readers (legacy & V2) exclude SUBCON warehouse.
        var (countRows, _) = await commonRepo.ListStockCountCandidatesAsync(
            _scope.CompanyCode, _scope.BranchCode!, new IvStockCountScope(), 0, 50);
        Assert.DoesNotContain(countRows, r => r.WhCode == "SUBCON");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var (v2CountRows, _) = await StockReplayCountCandidateReader.ReadAsync(
                db, _scope.CompanyCode, _scope.BranchCode!, new IvStockCountScope(), Today, 0, 50);
            Assert.DoesNotContain(v2CountRows, r => r.Balance.WhCode == "SUBCON");
        }

        // 3. Direct MI against supplier custody balance MUST be rejected under lock!
        var miService = InventoryLedgerTestFixture.CreateMiscIssue(_factory, Today);
        var savedMi = await miService.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = Today,
            RefNo = "ILLEGAL-MI",
            Lines =
            [
                new IvMiscIssueLineRequest
                {
                    ICode = "A100",
                    FromBalLocId = custodyBalLocId,
                    FrWarehouse = "SUBCON",
                    FrLocation = "SUP01",
                    IStatus = "ACTIVE",
                    Quantity = 5m,
                    Uom = "EA"
                }
            ]
        });
        if (savedMi.Succeeded)
        {
            var postMi = await miService.PostAsync([savedMi.BatchNo]);
            Assert.False(postMi.Posting!.Succeeded);
            Assert.Contains("subcontractor custody", postMi.Posting.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        }

        // 4. Direct generic TR tampering with Subcon-owned TR batch MUST be rejected!
        var directRollback = await posting.RollbackAsync(IvTrxTypes.StockTransfer, [subconBatchNo]);
        Assert.False(directRollback.Succeeded);
        Assert.Contains("owned by a Subcontracting document", directRollback.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // 5. Manual generic TR into SUBCON warehouse MUST be rejected!
        var trService = new IvStockTransferService(
            _factory, _tenant.Object, _access.Object, new RunningNumberService(),
            new FixedCurrentDateService(Today),
            new IvStockMasterRepository(_factory), commonRepo,
            new IvStockTransactionRepository(), new IvStockPostingRepository(),
            posting, NullLogger<IvStockTransferService>.Instance);
        int mainBalId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            mainBalId = await db.IvBalLocs.Where(b => b.WhCode == "MAIN").Select(b => b.Id).SingleAsync();
        }
        var manualTr = await trService.SaveNewAsync(new IvStockTransferSaveRequest
        {
            TrxDate = Today,
            Lines =
            [
                new IvStockTransferLineRequest
                {
                    LineNo = 1,
                    ICode = "A100",
                    FromBalLocId = mainBalId,
                    FrWarehouse = "MAIN",
                    FrLocation = "BIN1",
                    ToWarehouse = "SUBCON",
                    ToLocation = "SUP01",
                    IStatus = "ACTIVE",
                    Quantity = 10m,
                    Uom = "EA"
                }
            ]
        });
        Assert.False(manualTr.Succeeded);
        Assert.Contains("subcontractor custody", manualTr.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Two_dispatches_sharing_supplier_custody_bin_cannot_cross_consume_allocations()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);

        var d1 = await PostSimpleDispatchAsync(svc, qty: 50m);
        var d2 = await PostSimpleDispatchAsync(svc, qty: 30m);

        // Physical SUBCON/SUP01 holds 80 EA, but d2 only owns 30 EA -> receiving 35 against d2 MUST fail!
        var overReceipt = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today,
            SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = d2.DocNo, DispatchLineNo = 1, Qty = 35m }]
        });
        Assert.False(overReceipt.Succeeded);

        // Partial receives 20 + 10 against d2 succeed; d1 still has 50 untouched.
        var r1 = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today,
            SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = d2.DocNo, DispatchLineNo = 1, Qty = 20m }]
        });
        Assert.True((await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = r1.Receipt!.DocNo, RowVersion = r1.Receipt.RowVersion })).Succeeded);

        var r2 = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today,
            SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = d2.DocNo, DispatchLineNo = 1, Qty = 10m }]
        });
        Assert.True((await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = r2.Receipt!.DocNo, RowVersion = r2.Receipt.RowVersion })).Succeeded);

        var recon = await svc.GetCustodyReconciliationAsync("SUP01");
        var row = Assert.Single(recon.Reconciliation!);
        Assert.Equal(80m, row.AllocatedDispatchedBaseQty);
        Assert.Equal(30m, row.AllocatedReturnedBaseQty);
        Assert.Equal(50m, row.AllocatedOutstandingBaseQty);
        Assert.Equal(50m, row.PhysicalCustodyBaseQty);
        Assert.True(row.IsReconciled);
        Assert.Equal(SubconStatuses.Posted, d1.Status);
    }

    [Fact]
    public async Task Multi_line_shortage_and_crash_after_link_write_roll_back_atomically_with_zero_mutation()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = _scope.CompanyCode,
                BranchCode = _scope.BranchCode!,
                ICode = "B200",
                WhCode = "MAIN",
                LocCode = "BIN1",
                LotNo = string.Empty,
                IStatus = "ACTIVE",
                StdQty = 5m,
                StdUom = "EA",
                TransDate = Today
            });
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "B200", 5m, 2m, StockCostMethods.MovingAverage);
            await db.SaveChangesAsync();
        }

        var (svc, _, adapter) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);

        // T02: Line 1 valid (A100 = 10), Line 2 short (B200 = 20 > 5) -> zero movement.
        var multiDraft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today,
            Mode = SubconModes.Inventory,
            SupplierCode = "SUP01",
            Lines =
            [
                new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 10m, WarehouseCode = "MAIN", LocationCode = "BIN1" },
                new SubconDispatchLineSaveCommand { LineNo = 2, ItemCode = "B200", Uom = "EA", Qty = 20m, WarehouseCode = "MAIN", LocationCode = "BIN1" }
            ]
        });
        Assert.True(multiDraft.Succeeded, multiDraft.ErrorMessage);
        var failedMulti = await svc.PostDispatchAsync(new SubconKeyCommand
        {
            DocNo = multiDraft.Dispatch!.DocNo,
            RowVersion = multiDraft.Dispatch.RowVersion
        });
        Assert.False(failedMulti.Succeeded);

        // T22: Crash injection after SubconPostingLink + SubconCustodyAllocation staged -> full rollback.
        var singleDraft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today,
            Mode = SubconModes.Inventory,
            SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 10m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        adapter.TestHookAfterSubconLinkWrite = () => throw new InvalidOperationException("Simulated SQL crash");
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.PostDispatchAsync(new SubconKeyCommand
        {
            DocNo = singleDraft.Dispatch!.DocNo,
            RowVersion = singleDraft.Dispatch.RowVersion
        }));
        adapter.TestHookAfterSubconLinkWrite = null;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(100m, await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync());
            Assert.Equal(0, await db.IvBalLocs.CountAsync(b => b.WhCode == "SUBCON"));
            Assert.Equal(0, await db.IvTrxBatches.CountAsync());
            Assert.Equal(0, await db.IvTrxHistories.CountAsync());
            Assert.Equal(0, await db.SubconPostingLinks.CountAsync());
            Assert.Equal(0, await db.SubconCustodyAllocations.CountAsync());
            Assert.Equal(SubconStatuses.New, await db.SubconDispatches.Where(d => d.DocNo == singleDraft.Dispatch!.DocNo).Select(d => d.Status).SingleAsync());
        }
    }

    [Fact]
    public async Task Backdated_send_out_before_later_issue_is_blocked_atomically()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC", openingDate: Today.AddDays(-10));
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);

        // Post an MI on Today first.
        var miService = InventoryLedgerTestFixture.CreateMiscIssue(_factory, Today);
        int mainBalId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            mainBalId = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN").Select(b => b.Id).SingleAsync();
        }

        var miSaved = await miService.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = Today,
            Lines =
            [
                new IvMiscIssueLineRequest
                {
                    ICode = "A100", FromBalLocId = mainBalId,
                    FrWarehouse = "MAIN", FrLocation = "BIN1", IStatus = "ACTIVE", Quantity = 10m, Uom = "EA"
                }
            ]
        });
        Assert.True(miSaved.Succeeded, miSaved.ErrorMessage);
        var miPosted = await miService.PostAsync([miSaved.BatchNo]);
        Assert.True(miPosted.Posting!.Succeeded, miPosted.Posting.ErrorMessage);

        // Now try to post a backdated Subcon Send-Out dated Today - 5 (RequiresReplay == true) -> MUST BLOCK!
        var backdatedDraft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today.AddDays(-5),
            Mode = SubconModes.Inventory,
            SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 20m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(backdatedDraft.Succeeded, backdatedDraft.ErrorMessage);

        var blocked = await svc.PostDispatchAsync(new SubconKeyCommand
        {
            DocNo = backdatedDraft.Dispatch!.DocNo,
            RowVersion = backdatedDraft.Dispatch.RowVersion
        });
        Assert.False(blocked.Succeeded);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(90m, await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync());
            Assert.Equal(0, await db.SubconPostingLinks.CountAsync());
            Assert.Equal(SubconStatuses.New, await db.SubconDispatches.Where(d => d.DocNo == backdatedDraft.Dispatch.DocNo).Select(d => d.Status).SingleAsync());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Backdated_wac_send_out_before_later_issue_posts_rolls_back_and_reposts(bool existingDestination)
    {
        await SeedCostMethodAndOpeningStockAsync("WAC", openingDate: Today.AddDays(-10));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        if (existingDestination)
        {
            // Create a real, empty custody pile before the later issue.
            var previous = await SaveAndPostDispatchAtAsync(svc, Today.AddDays(-8), 1m);
            var undone = await svc.RollbackDispatchAsync(new SubconKeyCommand
            {
                DocNo = previous.DocNo, RowVersion = previous.RowVersion
            });
            Assert.True(undone.Succeeded, undone.ErrorMessage);
        }
        var issueBatch = await PostLaterIssueForSubconReplayAsync();
        var draft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today.AddDays(-5), Mode = SubconModes.Inventory, SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA",
                Qty = 20m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var current = draft.Dispatch!;
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var posted = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = current.DocNo, RowVersion = current.RowVersion });
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            await AssertSubconReplayStateAsync(70m, 20m, issueBatch, 20m);
            var rolled = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = posted.Dispatch!.DocNo, RowVersion = posted.Dispatch.RowVersion });
            Assert.True(rolled.Succeeded, rolled.ErrorMessage);
            await AssertSubconReplayStateAsync(90m, 0m, issueBatch, 0m);
            current = rolled.Dispatch!;
        }
    }

    [Fact]
    public async Task Backdated_wac_receive_back_before_later_issue_posts_rolls_back_and_reposts()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC", openingDate: Today.AddDays(-10));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await SaveAndPostDispatchAtAsync(svc, Today.AddDays(-8), 20m);
        var issueBatch = await PostLaterIssueForSubconReplayAsync();
        var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today.AddDays(-5), SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo,
                DispatchLineNo = 1, Qty = 10m }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var current = draft.Receipt!;
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = current.DocNo, RowVersion = current.RowVersion });
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            await AssertSubconReplayStateAsync(80m, 10m, issueBatch, 10m);
            var rolled = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = posted.Receipt!.DocNo, RowVersion = posted.Receipt.RowVersion });
            Assert.True(rolled.Succeeded, rolled.ErrorMessage);
            await AssertSubconReplayStateAsync(70m, 20m, issueBatch, 20m);
            current = rolled.Receipt!;
        }
    }

    [Fact]
    public async Task Backdated_wac_receive_back_to_new_destination_posts_rolls_back_and_reposts()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC", openingDate: Today.AddDays(-10));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvLocations.Add(new IvLocation { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                WarehouseCode = "MAIN", LocCode = "BIN2", LocDesc = "Main Bin 2", IsActive = true, RowVersion = [1] });
            await db.SaveChangesAsync();
        }
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await SaveAndPostDispatchAtAsync(svc, Today.AddDays(-8), 20m);
        var issueBatch = await PostLaterIssueForSubconReplayAsync();
        var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today.AddDays(-5), SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo,
                DispatchLineNo = 1, Qty = 10m, ToWarehouseCode = "MAIN", ToLocationCode = "BIN2" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var current = draft.Receipt!;
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = current.DocNo, RowVersion = current.RowVersion });
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            await AssertStateAsync(10m, 10m);
            var rolled = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = posted.Receipt!.DocNo, RowVersion = posted.Receipt.RowVersion });
            Assert.True(rolled.Succeeded, rolled.ErrorMessage);
            await AssertStateAsync(0m, 20m);
            current = rolled.Receipt!;
        }

        async Task AssertStateAsync(decimal newLocationQty, decimal custodyQty)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(70m, (await db.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN" && b.LocCode == "BIN1")).StdQty);
            Assert.Equal(newLocationQty, (await db.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN" && b.LocCode == "BIN2")).StdQty);
            Assert.Equal(custodyQty, (await db.IvBalLocs.SingleAsync(b => b.WhCode == "SUBCON")).StdQty);
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((90m, 450m), (state.OnHandBaseQty, state.InventoryValue));
            var alloc = await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive);
            Assert.Equal(custodyQty, alloc.DispatchedBaseQty - alloc.ReturnedBaseQty);
            var issue = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueBatch && h.EntryRole == "ORIGINAL");
            var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, _scope.CompanyCode, _scope.BranchCode!, [issue]);
            Assert.Equal(50m, facts[issue.Id].Sum(f => f.CostAmount));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task Backdated_standard_subcon_transfer_before_later_issue_posts_rolls_back_and_reposts(
        bool receiveBack, bool existingDestination) =>
        ExerciseBackdatedSubconTransferAsync("STANDARD", receiveBack, existingDestination);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task Backdated_fifo_subcon_transfer_before_later_issue_posts_rolls_back_and_reposts(
        bool receiveBack, bool existingDestination) =>
        ExerciseBackdatedSubconTransferAsync("FIFO", receiveBack, existingDestination);

    [Fact]
    public Task Backdated_fifo_subcon_send_out_preserves_multiple_cost_layers() =>
        ExerciseBackdatedSubconTransferAsync("FIFO", false, false, sendQuantity: 50m);

    [Fact]
    public Task Backdated_fifo_subcon_receive_back_with_two_independent_issues_posts_rolls_back_and_reposts() =>
        ExerciseBackdatedSubconTransferAsync("FIFO", true, false, secondIndependentIssue: true);

    [Fact]
    public Task Backdated_fifo_subcon_receive_back_with_independent_issues_on_different_days_posts_and_rolls_back() =>
        ExerciseBackdatedSubconTransferAsync("FIFO", true, false, secondIndependentIssue: true,
            laterIssueDate: Today.AddDays(-1));

    [Fact]
    public Task Backdated_fifo_subcon_receive_back_with_cross_month_independent_issue_is_blocked_atomically() =>
        ExerciseBackdatedSubconTransferAsync("FIFO", true, false, expectBlocked: true,
            laterIssueDate: new DateTime(Today.Year, Today.Month, 1).AddMonths(1));

    [Fact]
    public Task Backdated_fifo_subcon_receive_back_with_closed_period_is_blocked_atomically() =>
        ExerciseBackdatedSubconTransferAsync("FIFO", true, false, expectBlocked: true, closePeriod: true);

    [Fact]
    public Task Backdated_fifo_subcon_receive_back_with_independent_zero_count_is_blocked_atomically() =>
        ExerciseBackdatedSubconTransferAsync("FIFO", true, false, expectBlocked: true, independentZeroCount: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task Backdated_fifo_subcon_receive_back_handles_independent_count_with_destination_issue(bool rollbackTransfer, bool rollbackCount) =>
        ExerciseSubconReceiveBackWithIndependentCountAsync("FIFO", rollbackTransfer, rollbackCount);

    [Theory]
    [InlineData("WAC", false, false)]
    [InlineData("WAC", true, false)]
    [InlineData("WAC", false, true)]
    [InlineData("WAC", true, true)]
    [InlineData("STANDARD", false, false)]
    [InlineData("STANDARD", true, false)]
    [InlineData("STANDARD", false, true)]
    [InlineData("STANDARD", true, true)]
    public Task Backdated_non_fifo_subcon_receive_back_handles_independent_count_with_destination_issue(
        string costMethod, bool rollbackTransfer, bool rollbackCount) =>
        ExerciseSubconReceiveBackWithIndependentCountAsync(costMethod, rollbackTransfer, rollbackCount);

    private async Task ExerciseSubconReceiveBackWithIndependentCountAsync(string costMethod, bool rollbackTransfer, bool rollbackCount)
    {
        await SeedCostMethodAndOpeningStockAsync(costMethod, openingDate: Today.AddDays(-10));
        int mainId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvWarehouses.Add(new IvWarehouse { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                WarehouseCode = "OTHER", WarehouseDesc = "Other warehouse", WarehouseType = "NORMAL", IsActive = true, RowVersion = [1] });
            db.IvLocations.Add(new IvLocation { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                WarehouseCode = "OTHER", LocCode = "BIN3", LocDesc = "Other bin", IsActive = true, RowVersion = [1] });
            await db.SaveChangesAsync();
            mainId = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN" && b.LocCode == "BIN1")
                .Select(b => b.Id).SingleAsync();
        }
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await SaveAndPostDispatchAtAsync(svc, Today.AddDays(-8), 20m);
        var transfer = InventoryLedgerTestFixture.CreateStockTransfer(_factory, Today.AddDays(-7));
        var transferDraft = await transfer.SaveNewAsync(new IvStockTransferSaveRequest
        {
            TrxDate = Today.AddDays(-7),
            Lines = [new IvStockTransferLineRequest { LineNo = 1, ICode = "A100", FromBalLocId = mainId,
                FrWarehouse = "MAIN", FrLocation = "BIN1", ToWarehouse = "OTHER", ToLocation = "BIN3",
                IStatus = "ACTIVE", Quantity = 20m, Uom = "EA" }]
        });
        Assert.True(transferDraft.Succeeded, transferDraft.ErrorMessage);
        var transferPost = await transfer.PostAsync([transferDraft.BatchNo]);
        Assert.True(transferPost.Succeeded, transferPost.ErrorMessage);
        var receipt = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today.AddDays(-5), SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo,
                DispatchLineNo = 1, Qty = 10m }]
        });
        Assert.True(receipt.Succeeded, receipt.ErrorMessage);
        var current = receipt.Receipt!;
        if (rollbackTransfer)
        {
            var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = current.DocNo, RowVersion = current.RowVersion });
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            current = posted.Receipt!;
        }
        await PostLaterIssueForSubconReplayAsync();
        await using (var pragma = _connection.CreateCommand())
        {
            // SQLite stores decimals as text, unlike the SQL Server CHECK expression.
            pragma.CommandText = "PRAGMA ignore_check_constraints = ON";
            await pragma.ExecuteNonQueryAsync();
            try
            {
                var count = InventoryLedgerTestFixture.CreateStockCount(_factory, Today, enableBackdatedReplay: true);
                var saved = await count.SaveAsync(new IvStockCountSaveRequest { CountDate = Today, WHCode = "OTHER", IncludeZeroQty = true });
                Assert.True(saved.Succeeded, saved.ErrorMessage);
                var generated = await count.GenerateAsync(saved.Id, discardCounts: false);
                Assert.True(generated.Succeeded, generated.ErrorMessage);
                var line = Assert.Single((await count.GetAsync(saved.CountNo!)).Document!.Lines);
                var counted = await count.SaveCountsAsync(saved.Id,
                    [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = 20m }], null);
                Assert.True(counted.Succeeded, counted.ErrorMessage);
                var posted = await count.PostAsync(saved.Id);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
                if (rollbackCount)
                {
                    var rolled = await count.RollbackAsync(saved.Id, "Recount");
                    Assert.True(rolled.Succeeded, rolled.ErrorMessage);
                }
            }
            finally
            {
                pragma.CommandText = "PRAGMA ignore_check_constraints = OFF";
                await pragma.ExecuteNonQueryAsync();
            }
        }
        async Task<(string Piles, decimal Qty, decimal Value, int Roots, int Facts, int Links, int Counts, decimal Returned, string Status)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var piles = await db.IvBalLocs.Where(b => b.ICode == "A100").OrderBy(b => b.Id)
                .Select(b => new { b.Id, b.StdQty }).ToArrayAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            return (string.Join(";", piles.Select(b => $"{b.Id}:{b.StdQty}")), state.OnHandBaseQty,
                state.InventoryValue, await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.SubconPostingLinks.CountAsync(), await db.StockCountReplayGenerations.CountAsync(),
                (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty,
                (await db.SubconReceipts.SingleAsync(r => r.DocNo == current.DocNo)).Status);
        }
        var before = await SnapshotAsync();
        var result = rollbackTransfer
            ? await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = current.DocNo, RowVersion = current.RowVersion })
            : await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = current.DocNo, RowVersion = current.RowVersion });
        if (!rollbackCount)
        {
            Assert.False(result.Succeeded);
            if (costMethod is "FIFO" or "WAC")
                Assert.Contains("count", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, await SnapshotAsync());
        }
        else
        {
            Assert.True(result.Succeeded, result.ErrorMessage);
            var after = await SnapshotAsync();
            Assert.Equal((90m, costMethod == "FIFO" ? 630m : 450m, rollbackTransfer ? 0m : 10m), (after.Qty, after.Value, after.Returned));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task Backdated_fifo_subcon_receive_back_with_issues_on_different_piles_posts_rolls_back_and_reposts(bool thirdPile, bool destinationIssue) =>
        ExerciseFifoSubconReceiveBackWithDifferentPilesAsync(thirdPile, destinationIssue, unsupportedDestinationReceipt: false);

    [Fact]
    public Task Backdated_fifo_subcon_receive_back_rejects_mixed_destination_receipt_and_independent_issues_atomically() =>
        ExerciseFifoSubconReceiveBackWithDifferentPilesAsync(thirdPile: false, destinationIssue: true, unsupportedDestinationReceipt: true);

    private async Task ExerciseFifoSubconReceiveBackWithDifferentPilesAsync(bool thirdPile, bool destinationIssue, bool unsupportedDestinationReceipt)
    {
        await SeedCostMethodAndOpeningStockAsync("FIFO", openingDate: Today.AddDays(-10));
        int mainId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvLocations.AddRange(
                new IvLocation { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, WarehouseCode = "MAIN",
                    LocCode = "BIN2", LocDesc = "Return bin", IsActive = true, RowVersion = [1] },
                new IvLocation { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, WarehouseCode = "MAIN",
                    LocCode = "BIN3", LocDesc = "Other bin", IsActive = true, RowVersion = [1] });
            if (thirdPile)
                db.IvLocations.Add(new IvLocation { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, WarehouseCode = "MAIN",
                    LocCode = "BIN4", LocDesc = "Third issue bin", IsActive = true, RowVersion = [1] });
            await db.SaveChangesAsync();
            mainId = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN" && b.LocCode == "BIN1")
                .Select(b => b.Id).SingleAsync();
        }
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await SaveAndPostDispatchAtAsync(svc, Today.AddDays(-8), 20m);
        var transfer = InventoryLedgerTestFixture.CreateStockTransfer(_factory, Today.AddDays(-7));
        async Task MoveToAsync(string location, decimal qty)
        {
            var draft = await transfer.SaveNewAsync(new IvStockTransferSaveRequest
            {
                TrxDate = Today.AddDays(-7),
                Lines = [new IvStockTransferLineRequest { LineNo = 1, ICode = "A100", FromBalLocId = mainId,
                    FrWarehouse = "MAIN", FrLocation = "BIN1", ToWarehouse = "MAIN", ToLocation = location,
                    IStatus = "ACTIVE", Quantity = qty, Uom = "EA" }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            var posted = await transfer.PostAsync([draft.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        await MoveToAsync("BIN3", 20m);
        if (thirdPile) await MoveToAsync("BIN4", 10m);
        if (destinationIssue) await MoveToAsync("BIN2", 20m);
        var firstIssue = await PostLaterIssueForSubconReplayAsync();
        async Task<int> PostIssueAtAsync(string location, decimal qty)
        {
            int pileId;
            await using (var db = await _factory.CreateDbContextAsync())
                pileId = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN" && b.LocCode == location)
                    .Select(b => b.Id).SingleAsync();
            var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, Today);
            var draft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = Today,
                Lines = [new IvMiscIssueLineRequest { ICode = "A100", FromBalLocId = pileId, FrWarehouse = "MAIN",
                    FrLocation = location, IStatus = "ACTIVE", Quantity = qty, Uom = "EA" }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            var posted = await issue.PostAsync([draft.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            return draft.BatchNo;
        }
        var secondIssue = await PostIssueAtAsync("BIN3", 10m);
        var thirdIssue = thirdPile ? await PostIssueAtAsync("BIN4", 5m) : (int?)null;
        var ownPileIssue = destinationIssue ? await PostIssueAtAsync("BIN2", 10m) : (int?)null;
        var receipt = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today.AddDays(-5), SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo, DispatchLineNo = 1,
                Qty = 10m, ToWarehouseCode = "MAIN", ToLocationCode = "BIN2" }]
        });
        Assert.True(receipt.Succeeded, receipt.ErrorMessage);
        if (unsupportedDestinationReceipt)
        {
            var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today);
            var mrDraft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = Today,
                Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN2",
                    Quantity = 5m, UnitPrice = 5m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = "ADJ" }]
            });
            Assert.True(mrDraft.Succeeded, mrDraft.ErrorMessage);
            var mrPosted = await mr.PostAsync([mrDraft.BatchNo]);
            Assert.True(mrPosted.Succeeded, mrPosted.ErrorMessage);
            async Task<(string Piles, decimal Qty, decimal Value, int Roots, int Facts, int Links, decimal Returned, string Status)> SnapshotAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var piles = await db.IvBalLocs.Where(b => b.ICode == "A100").OrderBy(b => b.Id)
                    .Select(b => new { b.Id, b.StdQty }).ToArrayAsync();
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                return (string.Join(";", piles.Select(b => $"{b.Id}:{b.StdQty}")), state.OnHandBaseQty,
                    state.InventoryValue, await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                    await db.SubconPostingLinks.CountAsync(), (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty,
                    (await db.SubconReceipts.SingleAsync(r => r.DocNo == receipt.Receipt!.DocNo)).Status);
            }
            var before = await SnapshotAsync();
            var blocked = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = receipt.Receipt!.DocNo, RowVersion = receipt.Receipt.RowVersion });
            Assert.False(blocked.Succeeded);
            Assert.Equal(before, await SnapshotAsync());
            return;
        }
        async Task AssertStateAsync(bool posted, int? transferBatch)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var piles = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN").ToArrayAsync();
            Assert.Equal((thirdPile ? 40m : 50m) - (destinationIssue ? 20m : 0m), piles.Single(b => b.LocCode == "BIN1").StdQty);
            Assert.Equal(10m, piles.Single(b => b.LocCode == "BIN3").StdQty);
            if (thirdPile) Assert.Equal(5m, piles.Single(b => b.LocCode == "BIN4").StdQty);
            Assert.Equal((posted ? 10m : 0m) + (destinationIssue ? 10m : 0m), piles.Single(b => b.LocCode == "BIN2").StdQty);
            Assert.Equal(posted ? 10m : 20m, (await db.IvBalLocs.SingleAsync(b => b.WhCode == "SUBCON")).StdQty);
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal(((thirdPile ? 75m : 80m) - (destinationIssue ? 10m : 0m),
                (thirdPile ? 555m : 580m) - (destinationIssue ? 50m : 0m)), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(posted ? 10m : 0m, (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty);
            int[] issueBatches = new int?[] { firstIssue, secondIssue, thirdIssue, ownPileIssue }
                .Where(b => b.HasValue).Select(b => b!.Value).ToArray();
            var histories = await db.IvTrxHistories.Where(h => issueBatches.Contains(h.BatchNo) && h.EntryRole == "ORIGINAL").ToArrayAsync();
            Assert.Equal(issueBatches.Length, histories.Length);
            var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, _scope.CompanyCode, _scope.BranchCode!, histories);
            foreach (var history in histories)
                Assert.Equal(history.BatchNo == thirdIssue ? 25m : 50m, active[history.Id].Sum(f => f.CostAmount));
            if (transferBatch is int batch)
            {
                var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == batch && h.EntryRole == "ORIGINAL");
                var facts = (await StockReplayValuationGenerationResolver.ResolveAsync(db, _scope.CompanyCode, _scope.BranchCode!, [history]))[history.Id];
                Assert.Equal(50m, facts.Where(f => f.Direction < 0).Sum(f => f.CostAmount));
                Assert.Equal(50m, facts.Where(f => f.Direction > 0).Sum(f => f.CostAmount));
            }
        }
        var current = receipt.Receipt!;
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = current.DocNo, RowVersion = current.RowVersion });
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            await AssertStateAsync(true, posted.Receipt!.PostedTrxBatchNo);
            var rolled = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = posted.Receipt.DocNo, RowVersion = posted.Receipt.RowVersion });
            Assert.True(rolled.Succeeded, rolled.ErrorMessage);
            await AssertStateAsync(false, null);
            current = rolled.Receipt!;
        }
    }

    private async Task ExerciseBackdatedSubconTransferAsync(
        string costMethod, bool receiveBack, bool existingDestination, decimal sendQuantity = 20m,
        bool expectBlocked = false, bool secondIndependentIssue = false, DateTime? laterIssueDate = null,
        bool closePeriod = false, bool independentZeroCount = false)
    {
        await SeedCostMethodAndOpeningStockAsync(costMethod, openingDate: Today.AddDays(-10));
        if (receiveBack && !existingDestination)
        {
            await using var db = await _factory.CreateDbContextAsync();
            db.IvLocations.Add(new IvLocation { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                WarehouseCode = "MAIN", LocCode = "BIN2", LocDesc = "Main Bin 2", IsActive = true, RowVersion = [1] });
            await db.SaveChangesAsync();
        }
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        SubconDispatchDto? previous = null;
        if (receiveBack || existingDestination)
        {
            previous = await SaveAndPostDispatchAtAsync(svc, Today.AddDays(-8), receiveBack ? 20m : 1m);
            if (!receiveBack)
            {
                var undone = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = previous.DocNo, RowVersion = previous.RowVersion });
                Assert.True(undone.Succeeded, undone.ErrorMessage);
            }
        }
        var issueBatch = await PostLaterIssueForSubconReplayAsync(laterIssueDate);
        var secondIssueBatch = secondIndependentIssue ? await PostLaterIssueForSubconReplayAsync() : (int?)null;
        if (independentZeroCount)
        {
            // SQLite stores decimals as text, unlike the SQL Server CHECK expression.
            // Existing count tests use this workaround only for their SQLite fixture.
            await using var pragma = _connection.CreateCommand();
            pragma.CommandText = "PRAGMA ignore_check_constraints = ON";
            await pragma.ExecuteNonQueryAsync();
            try
            {
                var count = InventoryLedgerTestFixture.CreateStockCount(_factory, Today, enableBackdatedReplay: true);
                var saved = await count.SaveAsync(new IvStockCountSaveRequest { CountDate = Today, WHCode = "MAIN", IncludeZeroQty = true });
                Assert.True(saved.Succeeded, saved.ErrorMessage);
                var generated = await count.GenerateAsync(saved.Id, discardCounts: false);
                Assert.True(generated.Succeeded, generated.ErrorMessage);
                var line = Assert.Single((await count.GetAsync(saved.CountNo!)).Document!.Lines);
                var counted = await count.SaveCountsAsync(saved.Id,
                    [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = 70m }], null);
                Assert.True(counted.Succeeded, counted.ErrorMessage);
                var posted = await count.PostAsync(saved.Id);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
            }
            finally
            {
                pragma.CommandText = "PRAGMA ignore_check_constraints = OFF";
                await pragma.ExecuteNonQueryAsync();
            }
        }
        SubconReceiptDto? receipt = null;
        SubconDispatchDto? dispatch = null;
        if (receiveBack)
        {
            var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
            {
                TrxDate = Today.AddDays(-5), SupplierCode = "SUP01",
                Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = previous!.DocNo,
                    DispatchLineNo = 1, Qty = 10m, ToWarehouseCode = existingDestination ? null : "MAIN",
                    ToLocationCode = existingDestination ? null : "BIN2" }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            receipt = draft.Receipt!;
        }
        else
        {
            var draft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
            {
                TrxDate = Today.AddDays(-5), Mode = SubconModes.Inventory, SupplierCode = "SUP01",
                Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA",
                    Qty = sendQuantity, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            dispatch = draft.Dispatch!;
        }
        if (closePeriod)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var first = new DateTime(Today.Year, Today.Month, 1);
            db.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                PeriodFrom = first, PeriodTo = first.AddMonths(1).AddDays(-1), Status = IvPeriodCloseStatuses.Closed });
            await db.SaveChangesAsync();
        }
        if (expectBlocked)
        {
            async Task<(int Roots, int Facts, int Links, int Allocations, int CountGenerations, int NewPiles, string Status)> SnapshotAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                    await db.SubconPostingLinks.CountAsync(), await db.SubconCustodyAllocations.CountAsync(),
                    await db.StockCountReplayGenerations.CountAsync(),
                    await db.IvBalLocs.CountAsync(b => b.WhCode == "MAIN" && b.LocCode == "BIN2"),
                    (await db.SubconReceipts.SingleAsync(r => r.DocNo == receipt!.DocNo)).Status);
            }
            var before = await SnapshotAsync();
            var blocked = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = receipt!.DocNo, RowVersion = receipt.RowVersion });
            Assert.False(blocked.Succeeded);
            Assert.Equal(before, await SnapshotAsync());
            await AssertStateAsync(secondIndependentIssue ? 60m : 70m, 20m, null);
            return;
        }
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var post = receiveBack
                ? await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = receipt!.DocNo, RowVersion = receipt.RowVersion })
                : await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = dispatch!.DocNo, RowVersion = dispatch.RowVersion });
            Assert.True(post.Succeeded, post.ErrorMessage);
            await AssertStateAsync(receiveBack ? secondIndependentIssue ? 70m : 80m : 90m - sendQuantity,
                receiveBack ? 10m : sendQuantity,
                receiveBack ? post.Receipt!.PostedTrxBatchNo : post.Dispatch!.PostedTrxBatchNo);
            var rolled = receiveBack
                ? await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = post.Receipt!.DocNo, RowVersion = post.Receipt.RowVersion })
                : await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = post.Dispatch!.DocNo, RowVersion = post.Dispatch.RowVersion });
            Assert.True(rolled.Succeeded, rolled.ErrorMessage);
            await AssertStateAsync(receiveBack ? secondIndependentIssue ? 60m : 70m : 90m,
                receiveBack ? 20m : 0m, null);
            if (receiveBack) receipt = rolled.Receipt!; else dispatch = rolled.Dispatch!;
        }

        async Task AssertStateAsync(decimal expectedMain, decimal expectedCustody, int? transferBatch)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var main = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN").Select(b => b.StdQty).ToArrayAsync();
            Assert.Equal(expectedMain, main.Sum());
            Assert.Equal(expectedCustody, await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "SUBCON").Select(b => b.StdQty).SingleAsync());
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((secondIndependentIssue ? 80m : 90m, costMethod == "FIFO" ? secondIndependentIssue ? 580m : 630m : 450m),
                (state.OnHandBaseQty, state.InventoryValue));
            if (costMethod == "FIFO")
                Assert.Equal(secondIndependentIssue ? 80m : 90m,
                    await db.StockFifoLayers.Where(l => l.ItemCode == "A100").SumAsync(l => l.RemainingQty));
            var allocations = await db.SubconCustodyAllocations.Where(a => a.IsActive).ToArrayAsync();
            Assert.Equal(expectedCustody, allocations.Sum(a => a.DispatchedBaseQty - a.ReturnedBaseQty));
            var issue = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueBatch && h.EntryRole == "ORIGINAL");
            var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, _scope.CompanyCode, _scope.BranchCode!, [issue]);
            Assert.Equal(50m, active[issue.Id].Sum(f => f.CostAmount));
            if (secondIssueBatch is int secondBatch)
            {
                var second = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == secondBatch && h.EntryRole == "ORIGINAL");
                var secondActive = await StockReplayValuationGenerationResolver.ResolveAsync(db, _scope.CompanyCode, _scope.BranchCode!, [second]);
                Assert.Equal(50m, secondActive[second.Id].Sum(f => f.CostAmount));
            }
            if (transferBatch is int batch)
            {
                var transfer = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == batch && h.EntryRole == "ORIGINAL");
                var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, _scope.CompanyCode, _scope.BranchCode!, [transfer]);
                var transferFacts = facts[transfer.Id];
                Assert.Equal(costMethod == "FIFO" && sendQuantity == 50m ? 3 : 2, transferFacts.Count);
                Assert.All(transferFacts, fact =>
                {
                    Assert.Equal(costMethod == "FIFO" ? StockCostMethods.Fifo : StockCostMethods.Standard, fact.CostMethod);
                });
                var amount = receiveBack ? 50m : costMethod == "FIFO" && sendQuantity == 50m ? 280m : 100m;
                Assert.Equal(amount, transferFacts.Where(f => f.Direction < 0).Sum(f => f.CostAmount));
                Assert.Equal(amount, transferFacts.Where(f => f.Direction > 0).Sum(f => f.CostAmount));
            }
        }
    }

    [Fact]
    public async Task Backdated_standard_subcon_transfer_uses_the_event_date_cost_revision()
    {
        await SeedCostMethodAndOpeningStockAsync("STANDARD", openingDate: Today.AddDays(-10));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.ItemStandardCostRevisions.SingleAsync()).EffectiveTo = Today;
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 8m, effectiveFrom: Today);
        }
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var issueBatch = await PostLaterIssueForSubconReplayAsync();
        var draft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today.AddDays(-5), Mode = SubconModes.Inventory, SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA",
                Qty = 20m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = draft.Dispatch!.DocNo, RowVersion = draft.Dispatch.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var issue = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueBatch && h.EntryRole == "ORIGINAL");
            var transfer = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == posted.Dispatch!.PostedTrxBatchNo && h.EntryRole == "ORIGINAL");
            var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, _scope.CompanyCode, _scope.BranchCode!, [issue, transfer]);
            Assert.Equal(80m, facts[issue.Id].Sum(f => f.CostAmount));
            Assert.Equal(2, facts[transfer.Id].Count);
            Assert.All(facts[transfer.Id], f => Assert.Equal(100m, f.CostAmount));
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((90m, 420m), (state.OnHandBaseQty, state.InventoryValue));
        }
        var rolled = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = posted.Dispatch!.DocNo, RowVersion = posted.Dispatch.RowVersion });
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(90m, (await check.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN")).StdQty);
        Assert.Equal(0m, (await check.IvBalLocs.SingleAsync(b => b.WhCode == "SUBCON")).StdQty);
        Assert.Equal(420m, (await check.StockCostStates.SingleAsync()).InventoryValue);
    }

    [Theory]
    [InlineData("WAC")]
    [InlineData("STANDARD")]
    [InlineData("FIFO")]
    public async Task Backdated_subcon_replay_respects_disabled_feature_atomically(string costMethod)
    {
        await SeedCostMethodAndOpeningStockAsync(costMethod, openingDate: Today.AddDays(-10));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: false);
        await EnableLiveCustodyPolicyAsync(svc);
        await PostLaterIssueForSubconReplayAsync();
        var draft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today.AddDays(-5), Mode = SubconModes.Inventory, SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA",
                Qty = 20m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        async Task<(int Roots, int Facts, int Links, int Allocations, decimal Main, decimal Value)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.SubconPostingLinks.CountAsync(), await db.SubconCustodyAllocations.CountAsync(),
                await db.IvBalLocs.Where(b => b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync(),
                (await db.StockCostStates.SingleAsync()).InventoryValue);
        }
        var before = await SnapshotAsync();
        var blocked = await svc.PostDispatchAsync(new SubconKeyCommand
        {
            DocNo = draft.Dispatch!.DocNo, RowVersion = draft.Dispatch.RowVersion
        });
        Assert.False(blocked.Succeeded);
        Assert.Equal(before, await SnapshotAsync());
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await check.IvBalLocs.CountAsync(b => b.WhCode == "SUBCON"));
        Assert.Equal(SubconStatuses.New, (await check.SubconDispatches.SingleAsync()).Status);
    }

    [Theory]
    [InlineData("WAC", false)]
    [InlineData("WAC", true)]
    [InlineData("STANDARD", false)]
    [InlineData("STANDARD", true)]
    [InlineData("FIFO", false)]
    [InlineData("FIFO", true)]
    public async Task Backdated_subcon_replay_refuses_closed_period_or_cross_month_tail_atomically(string costMethod, bool crossMonth)
    {
        await SeedCostMethodAndOpeningStockAsync(costMethod, openingDate: Today.AddDays(-10));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var later = crossMonth ? new DateTime(Today.Year, Today.Month, 1).AddMonths(1) : Today;
        await PostLaterIssueForSubconReplayAsync(later);
        var draft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today.AddDays(-5), Mode = SubconModes.Inventory, SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA",
                Qty = 20m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        if (!crossMonth)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var first = new DateTime(Today.Year, Today.Month, 1);
            db.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
            {
                CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                PeriodFrom = first, PeriodTo = first.AddMonths(1).AddDays(-1), Status = IvPeriodCloseStatuses.Closed
            });
            await db.SaveChangesAsync();
        }
        async Task<(int Roots, int Facts, int Links, int Allocations, decimal Main, decimal Value)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.SubconPostingLinks.CountAsync(), await db.SubconCustodyAllocations.CountAsync(),
                await db.IvBalLocs.Where(b => b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync(),
                (await db.StockCostStates.SingleAsync()).InventoryValue);
        }
        var before = await SnapshotAsync();
        var blocked = await svc.PostDispatchAsync(new SubconKeyCommand
        {
            DocNo = draft.Dispatch!.DocNo, RowVersion = draft.Dispatch.RowVersion
        });
        Assert.False(blocked.Succeeded);
        Assert.Equal(before, await SnapshotAsync());
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await check.IvBalLocs.CountAsync(b => b.WhCode == "SUBCON"));
        Assert.Equal(SubconStatuses.New, (await check.SubconDispatches.SingleAsync()).Status);
    }

    [Theory]
    [InlineData("WAC", false)]
    [InlineData("STANDARD", false)]
    [InlineData("FIFO", false)]
    [InlineData("FIFO", true)]
    public async Task Backdated_subcon_receive_back_rollback_respects_quality_holds(string costMethod, bool newDestination)
    {
        await SeedCostMethodAndOpeningStockAsync(costMethod, openingDate: Today.AddDays(-10));
        if (newDestination)
        {
            await using var db = await _factory.CreateDbContextAsync();
            db.IvLocations.Add(new IvLocation { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                WarehouseCode = "MAIN", LocCode = "BIN2", LocDesc = "Main Bin 2", IsActive = true, RowVersion = [1] });
            await db.SaveChangesAsync();
        }
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true, qaPhysical: new QaPhysicalHoldAuthorizationService());
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await SaveAndPostDispatchAtAsync(svc, Today.AddDays(-8), 20m);
        var issueBatch = await PostLaterIssueForSubconReplayAsync();
        var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today.AddDays(-5), SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo,
                DispatchLineNo = 1, Qty = 10m, ToWarehouseCode = newDestination ? "MAIN" : null,
                ToLocationCode = newDestination ? "BIN2" : null }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = draft.Receipt!.DocNo, RowVersion = draft.Receipt.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        int roots, facts, links;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var balance = await db.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN" && b.LocCode == (newDestination ? "BIN2" : "BIN1"));
            db.QaPolicies.Add(new QaPolicy { CompanyCode = _scope.CompanyCode, Version = 1, Enabled = true,
                IsPublished = true, PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "tester" });
            var line = new QaCaseLine { LineNo = 1, ItemCode = balance.ICode, Uom = "EA", Qty = newDestination ? 5m : 75m };
            var qaCase = new QaCase { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                CaseNo = "QA-SUBCON-REPLAY", CaseDate = Today, Status = QaCaseStatuses.Approved,
                SourceType = QaSourceTypes.InventoryStock, CreatedDate = DateTime.UtcNow, CreatedBy = "tester", Lines = [line] };
            qaCase.PhysicalHolds.Add(new QaPhysicalHold { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                CaseLine = line, BalLocId = balance.Id, ItemCode = balance.ICode, WarehouseCode = balance.WhCode,
                LocationCode = balance.LocCode, LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus,
                ReservedBaseQty = newDestination ? 5m : 75m, Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold,
                CreatedAtUtc = DateTime.UtcNow });
            db.QaCases.Add(qaCase);
            await db.SaveChangesAsync();
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
            links = await db.SubconPostingLinks.CountAsync();
        }
        var blocked = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = posted.Receipt!.DocNo, RowVersion = posted.Receipt.RowVersion });
        Assert.False(blocked.Succeeded);
        Assert.Contains("quality hold", blocked.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await AssertSubconReplayStateAsync(80m, 10m, issueBatch, 10m, costMethod == "FIFO" ? 630m : 450m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(roots, await db.StockPostings.CountAsync());
            Assert.Equal(facts, await db.StockValuationFacts.CountAsync());
            Assert.Equal(links, await db.SubconPostingLinks.CountAsync());
            if (newDestination)
                Assert.Equal(10m, (await db.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN" && b.LocCode == "BIN2")).StdQty);
            (await db.QaPhysicalHolds.SingleAsync()).ReservedBaseQty = newDestination ? 0m : 70m;
            await db.SaveChangesAsync();
        }
        var rolled = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = posted.Receipt.DocNo, RowVersion = posted.Receipt.RowVersion });
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        await AssertSubconReplayStateAsync(70m, 20m, issueBatch, 20m, costMethod == "FIFO" ? 630m : 450m);
        if (newDestination)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(0m, (await db.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN" && b.LocCode == "BIN2")).StdQty);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Receive_back_rollback_preserves_new_sales_or_delivery_request_reservation(bool deliveryRequest)
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await PostSimpleDispatchAsync(svc, qty: 20m);
        var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today, SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo, DispatchLineNo = 1, Qty = 10m }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = draft.Receipt!.DocNo, RowVersion = draft.Receipt.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        int roots, facts, links;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var balance = await db.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN" && b.LocCode == "BIN1");
            Assert.Equal(90m, balance.StdQty);
            if (deliveryRequest)
            {
                var so = new SaSo { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, SoNo = "S16-DR-SO",
                    SoDate = Today, Status = "NEW", CustCode = "CUST1" };
                db.SaSos.Add(so);
                db.SaSoDetails.Add(new SaSoDetail { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, SoNo = so.SoNo,
                    CustRel = 1, Line = 1, ICode = "A100", OrderQty = 85m, BalanceQty = 85m });
                var dr = new SaDeliveryRequest { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, DeliveryRequestNo = "S09-DR",
                    ProductCode = "A100", ProductionUom = "EA", RequestedQty = 85m, RequiredDate = Today,
                    WarehouseCode = "MAIN", Status = SaDeliveryRequestStatuses.Released };
                var source = new SaDeliveryRequestSource { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                    SoNo = so.SoNo, CustRel = 1, SoLine = 1, ProductCode = "A100", SourceUom = "EA", ProductionUom = "EA",
                    SourceQty = 85m, AllocatedProductionQty = 85m, DeliveryRequest = dr };
                dr.Sources.Add(source);
                dr.StockReservations.Add(new SaDeliveryRequestStockReservation { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                    DeliveryRequest = dr, DeliveryRequestSource = source, BalLocId = balance.Id, ReservedQty = 85m, IsActive = true });
                db.SaDeliveryRequests.Add(dr);
            }
            else
            {
                db.IvTrxBatches.Add(new IvTrxBatch
                {
                    CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, LocationCode = _scope.LocationCode,
                    BatchNo = 999001, TrxDtTime = Today, TrxType = IvTrxTypes.SalesOut, BatchStatus = IvBatchStatuses.New,
                    Details = [new IvTrxBatchDetail { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                        LocationCode = _scope.LocationCode, BatchNo = 999001, TrxLineNo = 1, TrxType = IvTrxTypes.SalesOut,
                        ICode = balance.ICode, FromBalLocId = balance.Id, FrStdQty = 85m, FrStdUom = "EA" }]
                });
            }
            await db.SaveChangesAsync();
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
            links = await db.SubconPostingLinks.CountAsync();
        }
        var rollback = new SubconKeyCommand { DocNo = posted.Receipt!.DocNo, RowVersion = posted.Receipt.RowVersion };
        var denied = await svc.RollbackReceiptAsync(rollback);
        Assert.False(denied.Succeeded);
        Assert.Contains("reserved", denied.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(90m, (await db.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN" && b.LocCode == "BIN1")).StdQty);
            Assert.Equal(roots, await db.StockPostings.CountAsync());
            Assert.Equal(facts, await db.StockValuationFacts.CountAsync());
            Assert.Equal(links, await db.SubconPostingLinks.CountAsync());
            if (deliveryRequest)
                (await db.SaDeliveryRequestStockReservations.SingleAsync()).ReservedQty = 80m;
            else
                (await db.IvTrxBatchDetails.SingleAsync(x => x.BatchNo == 999001)).FrStdQty = 80m;
            await db.SaveChangesAsync();
        }
        var rolledBack = await svc.RollbackReceiptAsync(rollback);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
    }

    [Fact]
    public async Task Backdated_subcon_send_out_rejects_historical_shortage_even_when_current_stock_is_sufficient()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC", openingDate: Today.AddDays(-10));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        await PostLaterIssueForSubconReplayAsync(qty: 90m);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today);
        var received = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = Today,
            Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = 100m, UnitPrice = 5m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ" }]
        });
        Assert.True(received.Succeeded, received.ErrorMessage);
        var postedReceipt = await receipt.PostAsync([received.BatchNo]);
        Assert.True(postedReceipt.Succeeded, postedReceipt.ErrorMessage);
        var draft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today.AddDays(-5), Mode = SubconModes.Inventory, SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA",
                Qty = 105m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        int roots, facts;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
        }
        var blocked = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = draft.Dispatch!.DocNo, RowVersion = draft.Dispatch.RowVersion });
        Assert.False(blocked.Succeeded);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(roots, await check.StockPostings.CountAsync());
        Assert.Equal(facts, await check.StockValuationFacts.CountAsync());
        Assert.Equal(0, await check.SubconPostingLinks.CountAsync());
        Assert.Equal(0, await check.SubconCustodyAllocations.CountAsync());
        Assert.Equal(0, await check.IvBalLocs.CountAsync(b => b.WhCode == "SUBCON"));
        Assert.Equal(110m, (await check.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN")).StdQty);
        Assert.Equal((110m, 550m), ((await check.StockCostStates.SingleAsync()).OnHandBaseQty,
            (await check.StockCostStates.SingleAsync()).InventoryValue));
    }

    [Fact]
    public async Task Backdated_subcon_send_out_uses_historical_wac_when_later_receipt_changes_the_average()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC", openingDate: Today.AddDays(-10));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today);
        var later = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = Today,
            Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = 100m, UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ" }]
        });
        Assert.True(later.Succeeded, later.ErrorMessage);
        var receiptPost = await receipt.PostAsync([later.BatchNo]);
        Assert.True(receiptPost.Succeeded, receiptPost.ErrorMessage);
        var issueBatch = await PostLaterIssueForSubconReplayAsync();
        var draft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today.AddDays(-5), Mode = SubconModes.Inventory, SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA",
                Qty = 20m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = draft.Dispatch!.DocNo, RowVersion = draft.Dispatch.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(170m, (await db.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN")).StdQty);
            Assert.Equal(20m, (await db.IvBalLocs.SingleAsync(b => b.WhCode == "SUBCON")).StdQty);
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((190m, 1425m), (state.OnHandBaseQty, state.InventoryValue));
            var transfer = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == posted.Dispatch!.PostedTrxBatchNo && h.EntryRole == "ORIGINAL");
            var issue = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueBatch && h.EntryRole == "ORIGINAL");
            var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, _scope.CompanyCode, _scope.BranchCode!, [transfer, issue]);
            Assert.Equal(2, facts[transfer.Id].Count);
            Assert.All(facts[transfer.Id], fact => Assert.Equal(100m, fact.CostAmount));
            Assert.Equal(75m, facts[issue.Id].Sum(f => f.CostAmount));
        }
        var rolled = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = posted.Dispatch!.DocNo, RowVersion = posted.Dispatch.RowVersion });
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(190m, (await check.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN")).StdQty);
        Assert.Equal(0m, (await check.IvBalLocs.SingleAsync(b => b.WhCode == "SUBCON")).StdQty);
        Assert.Equal(1425m, (await check.StockCostStates.SingleAsync()).InventoryValue);
    }

    [Fact]
    public async Task Backdated_subcon_rollback_refuses_a_closed_original_period_without_mutation()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC", openingDate: Today.AddDays(-10));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var issueBatch = await PostLaterIssueForSubconReplayAsync();
        var posted = await SaveAndPostDispatchAtAsync(svc, Today.AddDays(-5), 20m);
        int roots, facts, links;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var first = new DateTime(Today.Year, Today.Month, 1);
            db.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                PeriodFrom = first, PeriodTo = first.AddMonths(1).AddDays(-1), Status = IvPeriodCloseStatuses.Closed });
            await db.SaveChangesAsync();
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
            links = await db.SubconPostingLinks.CountAsync();
        }
        var blocked = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = posted.DocNo, RowVersion = posted.RowVersion });
        Assert.False(blocked.Succeeded);
        await AssertSubconReplayStateAsync(70m, 20m, issueBatch, 20m);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(roots, await check.StockPostings.CountAsync());
        Assert.Equal(facts, await check.StockValuationFacts.CountAsync());
        Assert.Equal(links, await check.SubconPostingLinks.CountAsync());
        Assert.Equal(SubconStatuses.Posted, (await check.SubconDispatches.SingleAsync()).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Backdated_subcon_rollback_rejects_changed_link_or_custody_allocation(bool changeLink)
    {
        await SeedCostMethodAndOpeningStockAsync("WAC", openingDate: Today.AddDays(-10));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var issueBatch = await PostLaterIssueForSubconReplayAsync();
        var posted = await SaveAndPostDispatchAtAsync(svc, Today.AddDays(-5), 20m);
        int roots, facts, links;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var link = await db.SubconPostingLinks.SingleAsync(l => l.IsActive);
            if (changeLink)
                link.StockPostingId = (await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueBatch && h.EntryRole == "ORIGINAL")).StockPostingId;
            else
                (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).DispatchedBaseQty = 19m;
            await db.SaveChangesAsync();
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
            links = await db.SubconPostingLinks.CountAsync();
        }
        var blocked = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = posted.DocNo, RowVersion = posted.RowVersion });
        Assert.False(blocked.Succeeded);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(roots, await check.StockPostings.CountAsync());
        Assert.Equal(facts, await check.StockValuationFacts.CountAsync());
        Assert.Equal(links, await check.SubconPostingLinks.CountAsync());
        Assert.Equal(70m, (await check.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN")).StdQty);
        Assert.Equal(20m, (await check.IvBalLocs.SingleAsync(b => b.WhCode == "SUBCON")).StdQty);
        Assert.Equal(450m, (await check.StockCostStates.SingleAsync()).InventoryValue);
        Assert.True((await check.SubconCustodyAllocations.SingleAsync()).IsActive);
        Assert.Equal(SubconStatuses.Posted, (await check.SubconDispatches.SingleAsync()).Status);
    }

    [Fact]
    public async Task Backdated_subcon_receive_back_rollback_rejects_changed_custody_allocation()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC", openingDate: Today.AddDays(-10));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await SaveAndPostDispatchAtAsync(svc, Today.AddDays(-8), 20m);
        await PostLaterIssueForSubconReplayAsync();
        var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today.AddDays(-5), SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo,
                DispatchLineNo = 1, Qty = 10m }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = draft.Receipt!.DocNo, RowVersion = draft.Receipt.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        int roots, facts, links;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var mainId = (await db.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN")).Id;
            (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).CustodyBalLocId = mainId;
            await db.SaveChangesAsync();
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
            links = await db.SubconPostingLinks.CountAsync();
        }
        var blocked = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = posted.Receipt!.DocNo, RowVersion = posted.Receipt.RowVersion });
        Assert.False(blocked.Succeeded);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(roots, await check.StockPostings.CountAsync());
        Assert.Equal(facts, await check.StockValuationFacts.CountAsync());
        Assert.Equal(links, await check.SubconPostingLinks.CountAsync());
        Assert.Equal(80m, (await check.IvBalLocs.SingleAsync(b => b.WhCode == "MAIN")).StdQty);
        Assert.Equal(10m, (await check.IvBalLocs.SingleAsync(b => b.WhCode == "SUBCON")).StdQty);
        Assert.Equal(450m, (await check.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(10m, (await check.SubconCustodyAllocations.SingleAsync()).ReturnedBaseQty);
        Assert.Equal(SubconStatuses.Posted, (await check.SubconReceipts.SingleAsync()).Status);
    }

    [Fact]
    public async Task Dual_permission_policy_gates_and_idempotent_RequestId_are_enforced()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();

        // Frozen capabilities stay blocked.
        Assert.False((await svc.SavePolicyAsync(new SubconPolicySaveCommand { LotReturnEnabled = true })).Succeeded);
        Assert.False((await svc.SavePolicyAsync(new SubconPolicySaveCommand { BomConversionEnabled = true })).Succeeded);
        Assert.False((await svc.SavePolicyAsync(new SubconPolicySaveCommand { ProductionWipEnabled = true })).Succeeded);
        Assert.False((await svc.SavePolicyAsync(new SubconPolicySaveCommand { FeeCapitalizationEnabled = true })).Succeeded);
        // Non-SUBCON warehouse rejected as custody warehouse.
        Assert.False((await svc.SavePolicyAsync(new SubconPolicySaveCommand
        {
            SubconEnabled = true,
            InventoryCustodyPostEnabled = true,
            DefaultCustodyWarehouseCode = "MAIN"
        })).Succeeded);

        await EnableLiveCustodyPolicyAsync(svc);

        var d1 = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today, Mode = SubconModes.Inventory, SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 10m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        var d2 = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today, Mode = SubconModes.Inventory, SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 10m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });

        // Deny INV_STOCK_TRANSFER.Post -> dual permission blocks Post!
        _access.Reset();
        _access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string menu, string perm, CancellationToken _) =>
                !(menu == MenuCodes.InventoryStockTransfer && perm == PermissionCodes.Post));
        var denied = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = d1.Dispatch!.DocNo, RowVersion = d1.Dispatch.RowVersion });
        Assert.False(denied.Succeeded);
        Assert.Equal(SubconMessages.NotAuthorized, denied.ErrorMessage);

        // Restore rights & test idempotent RequestId replay vs conflict.
        GrantAll();
        var reqId = Guid.NewGuid();
        var first = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = d1.Dispatch.DocNo, RowVersion = d1.Dispatch.RowVersion, RequestId = reqId });
        Assert.True(first.Succeeded, first.ErrorMessage);

        var retrySame = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = d1.Dispatch.DocNo, RowVersion = d1.Dispatch.RowVersion, RequestId = reqId });
        Assert.True(retrySame.Succeeded, retrySame.ErrorMessage);
        Assert.Equal(first.Dispatch!.PostedTrxBatchNo, retrySame.Dispatch!.PostedTrxBatchNo);

        var conflictDifferent = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = d2.Dispatch!.DocNo, RowVersion = d2.Dispatch.RowVersion, RequestId = reqId });
        Assert.False(conflictDifferent.Succeeded);
        Assert.Equal(SubconMessages.RequestIdConflict, conflictDifferent.ErrorMessage);
    }

    [Fact]
    public async Task H01_Warehouse_and_location_master_mutations_are_blocked_when_custody_stock_or_references_exist()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var refService = CreateInventoryRefService();

        var d1 = await PostSimpleDispatchAsync(svc, qty: 30m);

        // Fetch current RowVersions for SUBCON, MAIN, and SUBCON/SUP01.
        var subconWh = await refService.GetWarehouseAsync("SUBCON");
        Assert.True(subconWh.Succeeded, subconWh.Message);
        var mainWh = await refService.GetWarehouseAsync("MAIN");
        Assert.True(mainWh.Succeeded, mainWh.Message);
        var subconLoc = await refService.GetLocationAsync("SUBCON", "SUP01");
        Assert.True(subconLoc.Succeeded, subconLoc.Message);

        // 1. Demoting SUBCON -> NORMAL while stock/allocations/policy exist MUST fail.
        var demote = await refService.SaveWarehouseAsync(new IvWarehouseEditVm
        {
            Code = "SUBCON",
            Desc = subconWh.Data!.Desc,
            WarehouseType = "NORMAL",
            IsActive = true,
            RowVersion = subconWh.Data.RowVersion
        }, isNew: false);
        Assert.False(demote.Succeeded);
        Assert.Contains("subcontractor custody", demote.Message!, StringComparison.OrdinalIgnoreCase);

        // 2. Deactivating SUBCON via SaveWarehouseAsync MUST fail.
        var deactivateViaSave = await refService.SaveWarehouseAsync(new IvWarehouseEditVm
        {
            Code = "SUBCON",
            Desc = subconWh.Data.Desc,
            WarehouseType = SubconCustodyConstants.CustodyWarehouseType,
            IsActive = false,
            RowVersion = subconWh.Data.RowVersion
        }, isNew: false);
        Assert.False(deactivateViaSave.Succeeded);

        // 3. Deactivating SUBCON via SetWarehouseActiveAsync MUST fail.
        var deactivateViaToggle = await refService.SetWarehouseActiveAsync(
            [new IvMasterKeyToken { Code = "SUBCON", RowVersion = subconWh.Data.RowVersion ?? [] }],
            isActive: false);
        Assert.False(deactivateViaToggle.Succeeded);

        // 4. Promoting occupied MAIN (70 EA on hand) -> SUBCON MUST fail.
        var promoteOccupied = await refService.SaveWarehouseAsync(new IvWarehouseEditVm
        {
            Code = "MAIN",
            Desc = mainWh.Data!.Desc,
            WarehouseType = SubconCustodyConstants.CustodyWarehouseType,
            IsActive = true,
            RowVersion = mainWh.Data.RowVersion
        }, isNew: false);
        Assert.False(promoteOccupied.Succeeded);
        Assert.Contains("stock", promoteOccupied.Message!, StringComparison.OrdinalIgnoreCase);

        // 5. Deactivating SUBCON/SUP01 location via SaveLocationAsync & SetLocationActiveAsync MUST fail.
        var deactivateLocSave = await refService.SaveLocationAsync(new IvLocationEditVm
        {
            WarehouseCode = "SUBCON",
            Code = "SUP01",
            Desc = subconLoc.Data!.Desc,
            IsActive = false,
            RowVersion = subconLoc.Data.RowVersion
        }, isNew: false);
        Assert.False(deactivateLocSave.Succeeded);

        var deactivateLocToggle = await refService.SetLocationActiveAsync(
            [new IvMasterKeyToken { Code = "SUP01", ParentCode = "SUBCON", RowVersion = subconLoc.Data.RowVersion ?? [] }],
            isActive: false);
        Assert.False(deactivateLocToggle.Succeeded);

        // 6. After receiving all 30 EA back and clearing policy reference, demoting SUBCON -> NORMAL succeeds.
        var rDraft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today,
            SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = d1.DocNo, DispatchLineNo = 1, Qty = 30m }]
        });
        Assert.True(rDraft.Succeeded, rDraft.ErrorMessage);
        Assert.True((await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = rDraft.Receipt!.DocNo, RowVersion = rDraft.Receipt.RowVersion })).Succeeded);

        var curPolicy = await svc.GetPolicyAsync();
        var disablePolicy = await svc.SavePolicyAsync(new SubconPolicySaveCommand
        {
            SubconEnabled = false,
            InventoryModeEnabled = false,
            InventoryCustodyPostEnabled = false,
            DefaultCustodyWarehouseCode = null,
            RowVersion = curPolicy.Policy!.RowVersion
        });
        Assert.True(disablePolicy.Succeeded, disablePolicy.ErrorMessage);

        var subconAfter = await refService.GetWarehouseAsync("SUBCON");
        var demoteClean = await refService.SaveWarehouseAsync(new IvWarehouseEditVm
        {
            Code = "SUBCON",
            Desc = subconAfter.Data!.Desc,
            WarehouseType = "NORMAL",
            IsActive = true,
            RowVersion = subconAfter.Data.RowVersion
        }, isNew: false);
        Assert.True(demoteClean.Succeeded, demoteClean.Message);
    }

    [Fact]
    public async Task H02_Posting_and_rollback_fail_closed_when_V2_ledger_epoch_or_coordinator_is_inactive()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);

        var draft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today,
            Mode = SubconModes.Inventory,
            SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 10m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        // Sub-case A: transition StockLedgerEpoch out of ACTIVE -> Post MUST fail closed with zero mutations.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var epoch = await db.StockLedgerEpochs.SingleAsync();
            epoch.Status = StockLedgerEpochStatuses.Prepared;
            await db.SaveChangesAsync();
        }

        var blockedPost = await svc.PostDispatchAsync(new SubconKeyCommand
        {
            DocNo = draft.Dispatch!.DocNo,
            RowVersion = draft.Dispatch.RowVersion
        });
        Assert.False(blockedPost.Succeeded);
        Assert.Equal(SubconBlockedReasons.V2LedgerRequired, blockedPost.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(100m, await db.IvBalLocs.Where(b => b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync());
            Assert.Equal(0, await db.IvTrxBatches.CountAsync());
            Assert.Equal(0, await db.SubconPostingLinks.CountAsync());
            Assert.Equal(SubconStatuses.New, await db.SubconDispatches.Where(d => d.DocNo == draft.Dispatch.DocNo).Select(d => d.Status).SingleAsync());

            // Reactivate epoch so we can post and test Sub-case B (null coordinator on rollback).
            var epoch = await db.StockLedgerEpochs.SingleAsync();
            epoch.Status = StockLedgerEpochStatuses.Active;
            await db.SaveChangesAsync();
        }

        var posted = await svc.PostDispatchAsync(new SubconKeyCommand
        {
            DocNo = draft.Dispatch.DocNo,
            RowVersion = draft.Dispatch.RowVersion
        });
        Assert.True(posted.Succeeded, posted.ErrorMessage);

        // Sub-case B: posting service wired WITHOUT V2 coordinator -> Rollback MUST fail closed.
        var noCoordPosting = new IvInventoryPostingService(
            _factory, _tenant.Object, _access.Object,
            new IvStockPostingRepository(), new IvStockCommonRepository(_factory),
            new ErpWeb.Model.Repositories.Purchase.PoOrderRepository(), NullLogger<IvInventoryPostingService>.Instance,
            new FixedCurrentDateService(Today),
            historyWriter: null,
            coordinator: null,
            approval: ErpWeb.Tests.Procurement.Transaction.TestDisabledProcurementApprovalGuard.Instance);
        var noCoordAdapter = new SubconInventoryTransferAdapter(
            _factory, noCoordPosting, new RunningNumberService(), new IvUomConversionService(_factory), new InventorySoftReservationReader());
        var noCoordSvc = new SubconApplicationService(
            _factory, _tenant.Object, _access.Object, new RunningNumberService(), noCoordAdapter, new SubconBlockedProductionSourceAdapter());

        var blockedRollback = await noCoordSvc.RollbackDispatchAsync(new SubconKeyCommand
        {
            DocNo = posted.Dispatch!.DocNo,
            RowVersion = posted.Dispatch.RowVersion
        });
        Assert.False(blockedRollback.Succeeded);
        Assert.Equal(SubconBlockedReasons.V2LedgerRequired, blockedRollback.ErrorMessage);

        // The same refusal applies when the coordinator exists but the V2 history writer is missing.
        var coordinator = new StockPostingCoordinator(_factory, _tenant.Object, new BranchStockTransactionLock(),
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var noHistoryPosting = new IvInventoryPostingService(
            _factory, _tenant.Object, _access.Object,
            new IvStockPostingRepository(), new IvStockCommonRepository(_factory),
            new ErpWeb.Model.Repositories.Purchase.PoOrderRepository(), NullLogger<IvInventoryPostingService>.Instance,
            new FixedCurrentDateService(Today), historyWriter: null, coordinator: coordinator,
            approval: ErpWeb.Tests.Procurement.Transaction.TestDisabledProcurementApprovalGuard.Instance);
        var noHistoryAdapter = new SubconInventoryTransferAdapter(
            _factory, noHistoryPosting, new RunningNumberService(), new IvUomConversionService(_factory), new InventorySoftReservationReader());
        var noHistorySvc = new SubconApplicationService(
            _factory, _tenant.Object, _access.Object, new RunningNumberService(), noHistoryAdapter, new SubconBlockedProductionSourceAdapter());
        var noHistoryRollback = await noHistorySvc.RollbackDispatchAsync(new SubconKeyCommand
        {
            DocNo = posted.Dispatch.DocNo,
            RowVersion = posted.Dispatch.RowVersion
        });
        Assert.False(noHistoryRollback.Succeeded);
        Assert.Equal(SubconBlockedReasons.V2LedgerRequired, noHistoryRollback.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(SubconStatuses.Posted, await db.SubconDispatches.Where(d => d.DocNo == posted.Dispatch.DocNo).Select(d => d.Status).SingleAsync());
            Assert.Equal(10m, await db.IvBalLocs.Where(b => b.WhCode == "SUBCON" && b.LocCode == "SUP01").Select(b => b.StdQty).SingleAsync());
        }
    }

    [Fact]
    public async Task M01_Long_supplier_code_requires_explicit_map_prevents_bin_collision_and_blocks_remap_while_outstanding()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PoSuppliers.AddRange(
                new PoSupplier { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, SuppCode = "LONG_SUPPLIER_123456", SuppName = "Twenty Char Subcon", IsActive = true },
                new PoSupplier { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, SuppCode = "SUP02", SuppName = "Second Subcon", IsActive = true });
            db.IvWarehouses.Add(new IvWarehouse
            {
                CompanyCode = _scope.CompanyCode,
                BranchCode = _scope.BranchCode!,
                WarehouseCode = "SUBCON_EXTENDED_20CH",
                WarehouseDesc = "Extended 20-char Custody WH",
                WarehouseType = SubconCustodyConstants.CustodyWarehouseType,
                IsActive = true
            });
            db.IvLocations.AddRange(
                new IvLocation { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, WarehouseCode = "SUBCON_EXTENDED_20CH", LocCode = "LSUP01", LocDesc = "Long Supplier Bin 1", IsActive = true },
                new IvLocation { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, WarehouseCode = "SUBCON_EXTENDED_20CH", LocCode = "LSUP02", LocDesc = "Long Supplier Bin 2", IsActive = true });
            await db.SaveChangesAsync();
        }

        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);

        // 1. Unmapped 20-char supplier MUST fail closed (never truncate to 10 chars).
        var longDraft = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today,
            Mode = SubconModes.Inventory,
            SupplierCode = "LONG_SUPPLIER_123456",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 25m, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(longDraft.Succeeded, longDraft.ErrorMessage);

        var unmappedPost = await svc.PostDispatchAsync(new SubconKeyCommand
        {
            DocNo = longDraft.Dispatch!.DocNo,
            RowVersion = longDraft.Dispatch.RowVersion
        });
        Assert.False(unmappedPost.Succeeded);
        Assert.Contains("10-character", unmappedPost.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // 2. Map 20-char supplier to 20-char SUBCON warehouse + 10-char location -> succeeds.
        var map1 = await svc.SaveSupplierCustodyMapAsync(new SubconSupplierCustodyMapSaveCommand
        {
            SupplierCode = "LONG_SUPPLIER_123456",
            CustodyWarehouseCode = "SUBCON_EXTENDED_20CH",
            CustodyLocationCode = "LSUP01",
            IsActive = true
        });
        Assert.True(map1.Succeeded, map1.ErrorMessage);

        // 3. Mapping another supplier to the same active bin MUST fail with collision.
        var collision = await svc.SaveSupplierCustodyMapAsync(new SubconSupplierCustodyMapSaveCommand
        {
            SupplierCode = "SUP02",
            CustodyWarehouseCode = "SUBCON_EXTENDED_20CH",
            CustodyLocationCode = "LSUP01",
            IsActive = true
        });
        Assert.False(collision.Succeeded);
        Assert.Contains("already mapped", collision.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // 4. Posting Send-Out now routes into SUBCON_EXTENDED_20CH / LSUP01.
        var postedLong = await svc.PostDispatchAsync(new SubconKeyCommand
        {
            DocNo = longDraft.Dispatch.DocNo,
            RowVersion = longDraft.Dispatch.RowVersion
        });
        Assert.True(postedLong.Succeeded, postedLong.ErrorMessage);
        Assert.Equal("SUBCON_EXTENDED_20CH", postedLong.Dispatch!.Lines[0].CustodyWarehouseCode);
        Assert.Equal("LSUP01", postedLong.Dispatch.Lines[0].CustodyLocationCode);

        // 5. Remapping or deactivating while stock is outstanding MUST be blocked.
        var blockedRemap = await svc.SaveSupplierCustodyMapAsync(new SubconSupplierCustodyMapSaveCommand
        {
            SupplierCode = "LONG_SUPPLIER_123456",
            CustodyWarehouseCode = "SUBCON_EXTENDED_20CH",
            CustodyLocationCode = "LSUP02",
            IsActive = true,
            RowVersion = map1.SupplierCustodyMap!.RowVersion
        });
        Assert.False(blockedRemap.Succeeded);
        Assert.Equal(SubconMessages.SupplierCustodyRemapBlocked, blockedRemap.ErrorMessage);

        // 6. Receive back all 25 EA -> remapping now succeeds.
        var rDraft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today,
            SupplierCode = "LONG_SUPPLIER_123456",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = postedLong.Dispatch.DocNo, DispatchLineNo = 1, Qty = 25m }]
        });
        Assert.True(rDraft.Succeeded, rDraft.ErrorMessage);
        Assert.True((await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = rDraft.Receipt!.DocNo, RowVersion = rDraft.Receipt.RowVersion })).Succeeded);

        var allowedRemap = await svc.SaveSupplierCustodyMapAsync(new SubconSupplierCustodyMapSaveCommand
        {
            SupplierCode = "LONG_SUPPLIER_123456",
            CustodyWarehouseCode = "SUBCON_EXTENDED_20CH",
            CustodyLocationCode = "LSUP02",
            IsActive = true,
            RowVersion = map1.SupplierCustodyMap.RowVersion
        });
        Assert.True(allowedRemap.Succeeded, allowedRemap.ErrorMessage);
    }

    [Fact]
    public async Task M02_Rollback_dispatch_and_receipt_recover_idempotently_on_retry_with_same_RequestId()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);

        var d1 = await PostSimpleDispatchAsync(svc, qty: 20m);
        var d2 = await PostSimpleDispatchAsync(svc, qty: 10m);

        var r1Draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today,
            SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = d1.DocNo, DispatchLineNo = 1, Qty = 10m }]
        });
        var r1Posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = r1Draft.Receipt!.DocNo, RowVersion = r1Draft.Receipt.RowVersion });
        Assert.True(r1Posted.Succeeded, r1Posted.ErrorMessage);

        var r2Draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today,
            SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = d2.DocNo, DispatchLineNo = 1, Qty = 5m }]
        });
        var r2Posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = r2Draft.Receipt!.DocNo, RowVersion = r2Draft.Receipt.RowVersion });
        Assert.True(r2Posted.Succeeded, r2Posted.ErrorMessage);

        // 1. Roll back tail receipt r2 + timeout-after-commit retry with SAME RequestId & stale pre-rollback RowVersion.
        var revReceiptReqId = Guid.NewGuid();
        var rbR2 = await svc.RollbackReceiptAsync(new SubconKeyCommand
        {
            DocNo = r2Posted.Receipt!.DocNo,
            RowVersion = r2Posted.Receipt.RowVersion,
            RequestId = revReceiptReqId
        });
        Assert.True(rbR2.Succeeded, rbR2.ErrorMessage);
        Assert.Equal(SubconStatuses.New, rbR2.Receipt!.Status);
        Assert.Equal(1, rbR2.Receipt.DocumentRevision);

        var rbR2Retry = await svc.RollbackReceiptAsync(new SubconKeyCommand
        {
            DocNo = r2Posted.Receipt.DocNo,
            RowVersion = r2Posted.Receipt.RowVersion,
            RequestId = revReceiptReqId
        });
        Assert.True(rbR2Retry.Succeeded, rbR2Retry.ErrorMessage);
        Assert.Equal(SubconStatuses.New, rbR2Retry.Receipt!.Status);
        Assert.Equal(1, rbR2Retry.Receipt.DocumentRevision);

        // Reusing revReceiptReqId on a DIFFERENT receipt (r1) MUST fail with RequestIdConflict.
        var rbR1Conflict = await svc.RollbackReceiptAsync(new SubconKeyCommand
        {
            DocNo = r1Posted.Receipt!.DocNo,
            RowVersion = r1Posted.Receipt.RowVersion,
            RequestId = revReceiptReqId
        });
        Assert.False(rbR1Conflict.Succeeded);
        Assert.Equal(SubconMessages.RequestIdConflict, rbR1Conflict.ErrorMessage);

        // Roll back r1 (now tail!) and delete both receipt drafts so d2 is tail & unreferenced.
        var rbR1 = await svc.RollbackReceiptAsync(new SubconKeyCommand
        {
            DocNo = r1Posted.Receipt.DocNo,
            RowVersion = r1Posted.Receipt.RowVersion,
            RequestId = Guid.NewGuid()
        });
        Assert.True(rbR1.Succeeded, rbR1.ErrorMessage);
        Assert.False((await svc.DeleteReceiptDraftAsync(new SubconKeyCommand { DocNo = rbR2.Receipt.DocNo, RowVersion = rbR2.Receipt.RowVersion })).Succeeded);
        Assert.True((await svc.CancelDraftAsync(new SubconCancelDraftCommand
        {
            DocKind = SubconPostingDocKinds.Receipt, DocNo = rbR2.Receipt.DocNo,
            RowVersion = rbR2.Receipt.RowVersion, ExpectedRevision = rbR2.Receipt.DocumentRevision, Reason = "Correct reversed receipt"
        })).Succeeded);
        Assert.False((await svc.DeleteReceiptDraftAsync(new SubconKeyCommand { DocNo = rbR1.Receipt.DocNo, RowVersion = rbR1.Receipt.RowVersion })).Succeeded);
        Assert.True((await svc.CancelDraftAsync(new SubconCancelDraftCommand
        {
            DocKind = SubconPostingDocKinds.Receipt, DocNo = rbR1.Receipt.DocNo,
            RowVersion = rbR1.Receipt.RowVersion, ExpectedRevision = rbR1.Receipt.DocumentRevision, Reason = "Correct reversed receipt"
        })).Succeeded);

        // 2. Roll back tail dispatch d2 + timeout-after-commit retry with SAME RequestId & stale pre-rollback RowVersion.
        var revDispatchReqId = Guid.NewGuid();
        var rbD2 = await svc.RollbackDispatchAsync(new SubconKeyCommand
        {
            DocNo = d2.DocNo,
            RowVersion = d2.RowVersion,
            RequestId = revDispatchReqId
        });
        Assert.True(rbD2.Succeeded, rbD2.ErrorMessage);
        Assert.Equal(SubconStatuses.New, rbD2.Dispatch!.Status);
        Assert.Equal(1, rbD2.Dispatch.DocumentRevision);

        var rbD2Retry = await svc.RollbackDispatchAsync(new SubconKeyCommand
        {
            DocNo = d2.DocNo,
            RowVersion = d2.RowVersion,
            RequestId = revDispatchReqId
        });
        Assert.True(rbD2Retry.Succeeded, rbD2Retry.ErrorMessage);
        Assert.Equal(SubconStatuses.New, rbD2Retry.Dispatch!.Status);
        Assert.Equal(1, rbD2Retry.Dispatch.DocumentRevision);

        // Reusing revDispatchReqId on a DIFFERENT dispatch (d1) MUST fail with RequestIdConflict.
        var rbD1Conflict = await svc.RollbackDispatchAsync(new SubconKeyCommand
        {
            DocNo = d1.DocNo,
            RowVersion = d1.RowVersion,
            RequestId = revDispatchReqId
        });
        Assert.False(rbD1Conflict.Succeeded);
        Assert.Equal(SubconMessages.RequestIdConflict, rbD1Conflict.ErrorMessage);

        // Confirm exactly one REVERSAL link exists for r2 and one for d2 (no duplicates).
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(1, await db.SubconPostingLinks.CountAsync(x => x.DocNo == r2Posted.Receipt.DocNo && x.PostingRole == SubconPostingRoles.Reversal));
        Assert.Equal(1, await db.SubconPostingLinks.CountAsync(x => x.DocNo == d2.DocNo && x.PostingRole == SubconPostingRoles.Reversal));
    }

    [Fact]
    public async Task M03_Interleaved_multi_dispatch_FIFO_receipts_and_rollback_preserve_branch_pooled_FIFO_layers()
    {
        // Opening FIFO pool: Layer 1 = 40 @ 5.00 (200), Layer 2 = 60 @ 8.00 (480) => Total = 100 EA, Value = 680.00.
        await SeedCostMethodAndOpeningStockAsync("FIFO");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);

        var d1 = await PostSimpleDispatchAsync(svc, qty: 35m);
        var d2 = await PostSimpleDispatchAsync(svc, qty: 45m);

        // Interleaved partial return from d2 (15 EA), tail rollback & repost of d2's receipt, then return from d1 (20 EA).
        var rD2Draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today,
            SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = d2.DocNo, DispatchLineNo = 1, Qty = 15m }]
        });
        var rD2Posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = rD2Draft.Receipt!.DocNo, RowVersion = rD2Draft.Receipt.RowVersion });
        Assert.True(rD2Posted.Succeeded, rD2Posted.ErrorMessage);

        var rD2Rolled = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = rD2Posted.Receipt!.DocNo, RowVersion = rD2Posted.Receipt.RowVersion });
        Assert.True(rD2Rolled.Succeeded, rD2Rolled.ErrorMessage);

        var rD2Reposted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = rD2Rolled.Receipt!.DocNo, RowVersion = rD2Rolled.Receipt.RowVersion });
        Assert.True(rD2Reposted.Succeeded, rD2Reposted.ErrorMessage);

        var rD1Draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = Today,
            SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = d1.DocNo, DispatchLineNo = 1, Qty = 20m }]
        });
        var rD1Posted = await svc.PostReceiptAsync(new SubconKeyCommand { DocNo = rD1Draft.Receipt!.DocNo, RowVersion = rD1Draft.Receipt.RowVersion });
        Assert.True(rD1Posted.Succeeded, rD1Posted.ErrorMessage);

        // Non-tail rollback of rD2 while rD1 is posted AFTER it MUST be refused by V2 chronology guard.
        var nonTailBlocked = await svc.RollbackReceiptAsync(new SubconKeyCommand { DocNo = rD2Reposted.Receipt!.DocNo, RowVersion = rD2Reposted.Receipt.RowVersion });
        Assert.False(nonTailBlocked.Succeeded);

        // Verify exact stock split (MAIN = 55, SUBCON = 45), branch-pooled FIFO layers unchanged, and zero allocation variance.
        await AssertStockAndValueAsync(mainQty: 55m, subconQty: 45m, expectedValue: 680m, method: "FIFO");

        await using var db = await _factory.CreateDbContextAsync();
        var layers = await db.StockFifoLayers.AsNoTracking()
            .Where(l => l.CompanyCode == _scope.CompanyCode && l.BranchCode == _scope.BranchCode && l.ItemCode == "A100")
            .OrderBy(l => l.CurrentUnitCost)
            .ToListAsync();
        Assert.Equal(2, layers.Count);
        Assert.Equal(40m, layers[0].RemainingQty);
        Assert.Equal(5m, layers[0].CurrentUnitCost);
        Assert.Equal(60m, layers[1].RemainingQty);
        Assert.Equal(8m, layers[1].CurrentUnitCost);

        var recon = await svc.GetCustodyReconciliationAsync("SUP01");
        Assert.True(recon.Succeeded, recon.ErrorMessage);
        var row = Assert.Single(recon.Reconciliation!);
        Assert.Equal(80m, row.AllocatedDispatchedBaseQty);
        Assert.Equal(35m, row.AllocatedReturnedBaseQty);
        Assert.Equal(45m, row.AllocatedOutstandingBaseQty);
        Assert.Equal(45m, row.PhysicalCustodyBaseQty);
        Assert.True(row.IsReconciled);
    }

    [Fact]
    public async Task Backdated_MR_targeting_subcon_custody_warehouse_is_blocked_even_with_replay_enabled()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC", openingDate: Today.AddDays(-3));
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await PostSimpleDispatchAsync(svc, qty: 20m);

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today, enableBackdatedReplay: true);
        var draft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = Today.AddDays(-1),
            RefNo = "BAD-SUBCON-MR",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "SUBCON", ToLocation = "SUP01",
                Quantity = 5m, UnitPrice = 6m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        var posted = await mr.PostAsync([draft.BatchNo]);
        Assert.False(posted.Succeeded);
        Assert.Contains("custody", posted.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        await AssertStockAndValueAsync(mainQty: 80m, subconQty: 20m, expectedValue: 500m, method: "WAC");

        // Subcon dispatch remains cleanly rollback-able after the blocked MR.
        var rolled = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion });
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        await AssertStockAndValueAsync(mainQty: 100m, subconQty: 0m, expectedValue: 500m, method: "WAC");
    }

    [Theory]
    [InlineData("WAC")]
    [InlineData("STANDARD")]
    [InlineData("FIFO")]
    public async Task Receipt_before_count_does_not_cross_or_strand_later_subcon_dispatch(string method)
    {
        await SeedCostMethodAndOpeningStockAsync(method, openingDate: Today.AddDays(-3));
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var count = InventoryLedgerTestFixture.CreateStockCount(_factory, Today, enableBackdatedReplay: true);
        var savedCount = await count.SaveAsync(new IvStockCountSaveRequest
        {
            CountDate = Today.AddDays(-1), WHCode = "MAIN", IncludeZeroQty = true
        });
        Assert.True(savedCount.Succeeded, savedCount.ErrorMessage);
        Assert.True((await count.GenerateAsync(savedCount.Id, discardCounts: false)).Succeeded);
        var line = Assert.Single((await count.GetAsync(savedCount.CountNo!)).Document!.Lines);
        Assert.True((await count.SaveCountsAsync(savedCount.Id,
            [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = 90m }], null)).Succeeded);
        var counted = await count.PostAsync(savedCount.Id);
        Assert.True(counted.Succeeded, counted.ErrorMessage);
        var dispatch = await PostSimpleDispatchAsync(svc, qty: 20m);

        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today, enableBackdatedReplay: true);
        var draft = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = Today.AddDays(-2), RefNo = "COUNT-BEFORE-SUBCON",
            Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN",
                ToLocation = "BIN1", Quantity = 10m, UnitPrice = 8m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var blocked = await receipt.PostAsync([draft.BatchNo]);
        Assert.False(blocked.Succeeded);
        await AssertCountedStockAsync(mainQty: 70m, subconQty: 20m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(IvBatchStatuses.New, (await db.IvTrxBatches.SingleAsync(b => b.BatchNo == draft.BatchNo)).BatchStatus);
            var active = (await StockCountGenerationResolver.ResolveActiveAsync(db, "DEMO", "HQ", [line.Id]))[line.Id];
            Assert.Equal(-10m, active.SignedAdjustmentQty);
        }
        var rolled = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion });
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        await AssertCountedStockAsync(mainQty: 90m, subconQty: 0m);

        async Task AssertCountedStockAsync(decimal mainQty, decimal subconQty)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var main = await db.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.WhCode == "MAIN");
            var custody = await db.IvBalLocs.SingleOrDefaultAsync(b => b.ICode == "A100" && b.WhCode == "SUBCON");
            Assert.Equal(mainQty, main.StdQty);
            Assert.Equal(subconQty, custody?.StdQty ?? 0m);
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((90m, method == "FIFO" ? 630m : 450m), (state.OnHandBaseQty, state.InventoryValue));
        }
    }

    [Theory]
    [InlineData("WAC")]
    [InlineData("STANDARD")]
    public async Task Backdated_mr_before_subcon_preserves_cost_and_count_guard(string method)
    {
        await SeedCostMethodAndOpeningStockAsync(method, openingDate: Today.AddDays(-3));
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await PostSimpleDispatchAsync(svc, qty: 20m);

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today, enableBackdatedReplay: true);
        var draft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = Today.AddDays(-1),
            RefNo = "BACKDATED-BEFORE-SUBCON",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = 10m, UnitPrice = 8m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        var posted = await mr.PostAsync([draft.BatchNo]);
        if (method == "WAC")
        {
            Assert.False(posted.Succeeded);
            Assert.Contains("subcontractor custody transfer", posted.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            var rolledReceipt = await mr.RollbackAsync([draft.BatchNo]);
            Assert.True(rolledReceipt.Succeeded, rolledReceipt.ErrorMessage);
        }
        await AssertStockAndValueAsync(mainQty: 80m, subconQty: 20m, expectedValue: 500m, method: method);

        if (method == "WAC")
        {
            var count = InventoryLedgerTestFixture.CreateStockCount(_factory, Today, enableBackdatedReplay: true);
            var savedCount = await count.SaveAsync(new IvStockCountSaveRequest
            {
                CountDate = Today.AddDays(-1), WHCode = "MAIN", IncludeZeroQty = true
            });
            Assert.True(savedCount.Succeeded, savedCount.ErrorMessage);
            Assert.True((await count.GenerateAsync(savedCount.Id, discardCounts: false)).Succeeded);
            var line = Assert.Single((await count.GetAsync(savedCount.CountNo!)).Document!.Lines);
            Assert.True((await count.SaveCountsAsync(savedCount.Id,
                [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = 105m }], null)).Succeeded);

            var countPost = await count.PostAsync(savedCount.Id);
            Assert.False(countPost.Succeeded);
            Assert.Contains("subcontractor custody transfer", countPost.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await AssertStockAndValueAsync(mainQty: 80m, subconQty: 20m, expectedValue: 500m, method: "WAC");
        }

        // Subcon Send-Out rollback must NOT be stranded because no foreign replay repriced its TR.
        var rolled = await svc.RollbackDispatchAsync(new SubconKeyCommand { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion });
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        await AssertStockAndValueAsync(mainQty: 100m, subconQty: 0m, expectedValue: 500m, method: method);
    }

    [Theory]
    [InlineData("WAC", false, 5, 10)]
    [InlineData("STANDARD", false, 8, 10)]
    [InlineData("FIFO", false, 5, 10)]
    [InlineData("WAC", true, 5, 10)]
    [InlineData("STANDARD", true, 8, 10)]
    [InlineData("FIFO", true, 5, 10)]
    [InlineData("WAC", false, 5, 20)]
    [InlineData("STANDARD", true, 8, 20)]
    [InlineData("FIFO", false, 5, 20)]
    public async Task Backdated_receipt_before_neutral_subcon_receive_back_posts_rolls_back_and_reposts(
        string method, bool goodsReceipt, decimal receiptPrice, decimal returnQty)
    {
        var (svc, dispatch, gr, grBatchNo) = await CreateGrBeforeSubconAsync(method, receiptPrice,
            grDate: Today.AddDays(-2), dispatchDate: Today.AddDays(-3), openingDate: Today.AddDays(-10));
        var returned = await PostSimpleReceiveBackAsync(svc, dispatch, returnQty, Today.AddDays(-1));
        var returnBatch = Assert.IsType<int>(returned.PostedTrxBatchNo);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today, enableBackdatedReplay: true,
            qaPhysical: new QaPhysicalHoldAuthorizationService());
        var mrBatchNo = 0;
        if (!goodsReceipt)
        {
            var draft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = Today.AddDays(-2), RefNo = "RECEIPT-BEFORE-SUBCON-RETURN",
                Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = 10m, UnitPrice = receiptPrice, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = "ADJ" }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            mrBatchNo = draft.BatchNo;
        }
        async Task<(bool Succeeded, string? Error)> PostAsync()
        {
            if (goodsReceipt) { var r = await gr.PostAsync([grBatchNo]); return (r.Succeeded, r.ErrorMessage); }
            var r2 = await mr.PostAsync([mrBatchNo]); return (r2.Succeeded, r2.ErrorMessage);
        }
        async Task<(bool Succeeded, string? Error)> RollbackAsync()
        {
            if (goodsReceipt) { var r = await gr.RollbackAsync([grBatchNo]); return (r.Succeeded, r.ErrorMessage); }
            var r2 = await mr.RollbackAsync([mrBatchNo]); return (r2.Succeeded, r2.ErrorMessage);
        }
        async Task<(long Link, long Allocation, string Facts)> ReturnEvidenceAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var link = await db.SubconPostingLinks.SingleAsync(l => l.TrxBatchNo == returnBatch && l.IsActive);
            var alloc = await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive);
            Assert.Equal((20m, returnQty, 0m, 0m), (alloc.DispatchedBaseQty, alloc.ReturnedBaseQty,
                alloc.ConsumedBaseQty, alloc.ScrapBaseQty));
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == returnBatch && h.EntryRole == "ORIGINAL");
            var facts = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, _scope.CompanyCode, _scope.BranchCode!, [history]))[history.Id];
            Assert.Equal(2, facts.Count);
            Assert.All(facts, f => Assert.Equal(returnQty * 5m, f.CostAmount));
            return (link.Uid, alloc.Uid, string.Join("|", facts.OrderBy(f => f.Id)
                .Select(f => $"{f.Id}:{f.Direction}:{f.CostAmount}")));
        }
        async Task AssertStateAsync(decimal main, decimal custody, decimal total, decimal value, decimal received)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(main, await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync());
            Assert.Equal(custody, await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "SUBCON").Select(b => b.StdQty).SingleAsync());
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((total, value), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(received, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-SUBCON")).RecvQty);
        }
        var originalValue = method == "FIFO" ? 680m : 500m;
        var evidence = await ReturnEvidenceAsync();
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var posted = await PostAsync();
            Assert.True(posted.Succeeded, posted.Error);
            await AssertStateAsync(90m + returnQty, 20m - returnQty, 110m, originalValue + 50m, goodsReceipt ? 10m : 0m);
            Assert.Equal(evidence, await ReturnEvidenceAsync());
            if (cycle == 1) break;
            var rolled = await RollbackAsync();
            Assert.True(rolled.Succeeded, rolled.Error);
            await AssertStateAsync(80m + returnQty, 20m - returnQty, 100m, originalValue, 0m);
            Assert.Equal(evidence, await ReturnEvidenceAsync());
        }
        var returnRollback = await svc.RollbackReceiptAsync(new SubconKeyCommand
            { DocNo = returned.DocNo, RowVersion = returned.RowVersion });
        Assert.True(returnRollback.Succeeded, returnRollback.ErrorMessage);
        await AssertStateAsync(90m, 20m, 110m, originalValue + 50m, goodsReceipt ? 10m : 0m);
        var finalReceiptRollback = await RollbackAsync();
        Assert.True(finalReceiptRollback.Succeeded, finalReceiptRollback.Error);
        await AssertStateAsync(80m, 20m, 100m, originalValue, 0m);
        var deletedReturn = await svc.DeleteReceiptDraftAsync(new SubconKeyCommand
            { DocNo = returnRollback.Receipt!.DocNo, RowVersion = returnRollback.Receipt!.RowVersion });
        Assert.False(deletedReturn.Succeeded);
        var cancelledReceipt = await svc.CancelDraftAsync(new SubconCancelDraftCommand
        {
            DocKind = SubconPostingDocKinds.Receipt, DocNo = returnRollback.Receipt!.DocNo,
            RowVersion = returnRollback.Receipt!.RowVersion, ExpectedRevision = returnRollback.Receipt!.DocumentRevision, Reason = "Correct reversed receipt"
        });
        Assert.True(cancelledReceipt.Succeeded, cancelledReceipt.ErrorMessage);
        Assert.Equal(SubconStatuses.Cancelled, cancelledReceipt.Receipt!.Status);
        var dispatchRollback = await svc.RollbackDispatchAsync(new SubconKeyCommand
            { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion });
        Assert.True(dispatchRollback.Succeeded, dispatchRollback.ErrorMessage);
        await AssertStateAsync(100m, 0m, 100m, originalValue, 0m);
    }

    [Theory]
    [InlineData("WAC", "cost", false)]
    [InlineData("WAC", "allocation", false)]
    [InlineData("WAC", "dispatch-link", true)]
    [InlineData("WAC", "return-link", false)]
    [InlineData("WAC", "disabled", true)]
    [InlineData("STANDARD", "allocation", true)]
    [InlineData("STANDARD", "dispatch-link", false)]
    [InlineData("STANDARD", "return-link", true)]
    [InlineData("STANDARD", "disabled", false)]
    [InlineData("FIFO", "allocation", false)]
    [InlineData("FIFO", "dispatch-link", true)]
    [InlineData("FIFO", "return-link", false)]
    [InlineData("FIFO", "disabled", true)]
    [InlineData("WAC", "parent-fact", true)]
    [InlineData("STANDARD", "return-line", false)]
    [InlineData("FIFO", "multiple-returns", true)]
    public async Task Backdated_receipt_before_subcon_receive_back_rejects_unproven_evidence(
        string method, string damage, bool goodsReceipt)
    {
        var price = damage == "cost" ? 8m : method == "STANDARD" ? 8m : 5m;
        var (svc, dispatch, gr, grBatchNo) = await CreateGrBeforeSubconAsync(method, price,
            enableReplay: damage != "disabled", grDate: Today.AddDays(-2),
            dispatchDate: Today.AddDays(-3), openingDate: Today.AddDays(-10));
        var returned = await PostSimpleReceiveBackAsync(svc, dispatch, 10m, Today.AddDays(-1));
        if (damage == "multiple-returns")
            await PostSimpleReceiveBackAsync(svc, dispatch, 1m, Today);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today, enableBackdatedReplay: damage != "disabled");
        var batchNo = grBatchNo;
        if (!goodsReceipt)
        {
            var draft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = Today.AddDays(-2), RefNo = "REFUSE-BEFORE-SUBCON-RETURN",
                Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = 10m, UnitPrice = price, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = "ADJ" }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            batchNo = draft.BatchNo;
        }
        int roots, facts, histories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (damage == "allocation")
                (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty = 9m;
            if (damage == "dispatch-link" || damage == "return-link")
            {
                var batch = damage == "dispatch-link" ? dispatch.PostedTrxBatchNo : returned.PostedTrxBatchNo;
                (await db.SubconPostingLinks.SingleAsync(l => l.IsActive && l.TrxBatchNo == batch)).DocumentRevision++;
            }
            if (damage == "parent-fact")
            {
                var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == dispatch.PostedTrxBatchNo && h.EntryRole == "ORIGINAL");
                var factId = await db.StockValuationFacts.Where(f => f.InventoryHistoryId == history.Id).Select(f => f.Id).FirstAsync();
                await db.StockValuationFacts.Where(f => f.Id == factId)
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.SourceDocumentId, "DAMAGED"));
            }
            if (damage == "return-line")
                (await db.SubconReceiptLines.SingleAsync(l => l.Receipt.DocNo == returned.DocNo)).BaseQty = 9m;
            await db.SaveChangesAsync();
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
            histories = await db.IvTrxHistories.CountAsync();
        }
        var succeeded = goodsReceipt ? (await gr.PostAsync([batchNo])).Succeeded : (await mr.PostAsync([batchNo])).Succeeded;
        Assert.False(succeeded);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(roots, await check.StockPostings.CountAsync());
        Assert.Equal(facts, await check.StockValuationFacts.CountAsync());
        Assert.Equal(histories, await check.IvTrxHistories.CountAsync());
        Assert.Equal(damage == "multiple-returns" ? 91m : 90m,
            (await check.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.WhCode == "MAIN")).StdQty);
        Assert.Equal(damage == "multiple-returns" ? 9m : 10m,
            (await check.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.WhCode == "SUBCON")).StdQty);
        Assert.Equal(method == "FIFO" ? 680m : 500m, (await check.StockCostStates.SingleAsync(s => s.ItemCode == "A100")).InventoryValue);
        Assert.Equal(0m, (await check.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-SUBCON")).RecvQty);
    }

    [Theory]
    [InlineData("WAC", false, 5)]
    [InlineData("STANDARD", false, 8)]
    [InlineData("FIFO", false, 5)]
    [InlineData("WAC", true, 5)]
    [InlineData("STANDARD", true, 8)]
    [InlineData("FIFO", true, 5)]
    public async Task Backdated_receipt_before_subcon_receive_back_rollback_respects_quality_holds(
        string method, bool goodsReceipt, decimal receiptPrice)
    {
        var (svc, dispatch, gr, grBatchNo) = await CreateGrBeforeSubconAsync(method, receiptPrice,
            grDate: Today.AddDays(-2), dispatchDate: Today.AddDays(-3), openingDate: Today.AddDays(-10));
        await PostSimpleReceiveBackAsync(svc, dispatch, 10m, Today.AddDays(-1));
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today, enableBackdatedReplay: true,
            qaPhysical: new QaPhysicalHoldAuthorizationService());
        var batchNo = grBatchNo;
        if (!goodsReceipt)
        {
            var draft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = Today.AddDays(-2), RefNo = "QA-BEFORE-SUBCON-RETURN",
                Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = 10m, UnitPrice = receiptPrice, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = "ADJ" }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            batchNo = draft.BatchNo;
        }
        var posted = goodsReceipt ? (await gr.PostAsync([batchNo])).Succeeded : (await mr.PostAsync([batchNo])).Succeeded;
        Assert.True(posted);
        int roots, facts, histories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var balance = await db.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.WhCode == "MAIN");
            db.QaPolicies.Add(new QaPolicy { CompanyCode = _scope.CompanyCode, Version = 1, Enabled = true,
                IsPublished = true, PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "tester" });
            var line = new QaCaseLine { LineNo = 1, ItemCode = balance.ICode, Uom = "EA", Qty = 95m };
            var qaCase = new QaCase { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                CaseNo = "QA-SUBCON-RETURN", CaseDate = Today, Status = QaCaseStatuses.Approved,
                SourceType = QaSourceTypes.InventoryStock, CreatedDate = DateTime.UtcNow, CreatedBy = "tester", Lines = [line] };
            qaCase.PhysicalHolds.Add(new QaPhysicalHold { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                CaseLine = line, BalLocId = balance.Id, ItemCode = balance.ICode, WarehouseCode = balance.WhCode,
                LocationCode = balance.LocCode, LotNo = balance.LotNo, ItemStatus = balance.IStatus,
                ReservedBaseQty = 95m, Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold,
                CreatedAtUtc = DateTime.UtcNow });
            db.QaCases.Add(qaCase);
            await db.SaveChangesAsync();
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
            histories = await db.IvTrxHistories.CountAsync();
        }
        var rollback = goodsReceipt ? await gr.RollbackAsync([batchNo]) : null;
        var mrRollback = !goodsReceipt ? await mr.RollbackAsync([batchNo]) : null;
        Assert.False(goodsReceipt ? rollback!.Succeeded : mrRollback!.Succeeded);
        Assert.Contains("quality hold", (goodsReceipt ? rollback!.ErrorMessage : mrRollback!.ErrorMessage) ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(roots, await db.StockPostings.CountAsync());
            Assert.Equal(facts, await db.StockValuationFacts.CountAsync());
            Assert.Equal(histories, await db.IvTrxHistories.CountAsync());
            Assert.Equal(goodsReceipt ? 10m : 0m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-SUBCON")).RecvQty);
            Assert.Equal(10m, (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty);
            (await db.QaPhysicalHolds.SingleAsync()).ReservedBaseQty = 90m;
            await db.SaveChangesAsync();
        }
        var succeeded = goodsReceipt ? (await gr.RollbackAsync([batchNo])).Succeeded : (await mr.RollbackAsync([batchNo])).Succeeded;
        Assert.True(succeeded);
        await AssertStockAndValueAsync(90m, 10m, method == "FIFO" ? 680m : 500m, method);
    }

    [Theory]
    [InlineData("WAC", 5)]
    [InlineData("STANDARD", 8)]
    public async Task Backdated_mr_before_cost_neutral_subcon_dispatch_posts_rolls_back_and_reposts(string method, decimal receiptPrice)
    {
        await SeedCostMethodAndOpeningStockAsync(method, openingDate: Today.AddDays(-3));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await PostSimpleDispatchAsync(svc, qty: 20m);
        var transferBatchNo = Assert.IsType<int>(dispatch.PostedTrxBatchNo);

        async Task<(long LinkId, long AllocationId, string ActiveFacts)> CustodyEvidenceAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var link = await db.SubconPostingLinks.SingleAsync(l => l.TrxBatchNo == transferBatchNo && l.IsActive);
            var allocation = await db.SubconCustodyAllocations.SingleAsync(a => a.PostingLinkId == link.Uid && a.IsActive);
            Assert.Equal((20m, 0m, 0m, 0m), (allocation.DispatchedBaseQty, allocation.ReturnedBaseQty,
                allocation.ConsumedBaseQty, allocation.ScrapBaseQty));
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == transferBatchNo && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, _scope.CompanyCode, _scope.BranchCode!, [history]))[history.Id];
            Assert.Equal(2, active.Count);
            Assert.All(active, fact => Assert.Equal(100m, fact.CostAmount));
            return (link.Uid, allocation.Uid,
                string.Join("|", active.OrderBy(f => f.Id).Select(f => $"{f.Id}:{f.Direction}:{f.CostAmount}")));
        }

        async Task AssertStateAsync(decimal main, decimal custody, decimal total, decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(main, await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN")
                .Select(b => b.StdQty).SingleAsync());
            Assert.Equal(custody, await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "SUBCON")
                .Select(b => b.StdQty).SingleAsync());
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((total, value), (state.OnHandBaseQty, state.InventoryValue));
        }

        var evidence = await CustodyEvidenceAsync();
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today, enableBackdatedReplay: true);
        var draft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = Today.AddDays(-1), RefNo = "NEUTRAL-BEFORE-SUBCON",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = receiptPrice, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        for (var cycle = 0; cycle < 2; cycle++)
        {
            var posted = await mr.PostAsync([draft.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            await AssertStateAsync(90m, 20m, 110m, 550m);
            Assert.Equal(evidence, await CustodyEvidenceAsync());
            if (cycle == 1) break;
            var rolled = await mr.RollbackAsync([draft.BatchNo]);
            Assert.True(rolled.Succeeded, rolled.ErrorMessage);
            await AssertStateAsync(80m, 20m, 100m, 500m);
            Assert.Equal(evidence, await CustodyEvidenceAsync());
        }

        var dispatchRollback = await svc.RollbackDispatchAsync(
            new SubconKeyCommand { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion });
        Assert.True(dispatchRollback.Succeeded, dispatchRollback.ErrorMessage);
        await AssertStateAsync(110m, 0m, 110m, 550m);

        var finalReceiptRollback = await mr.RollbackAsync([draft.BatchNo]);
        Assert.True(finalReceiptRollback.Succeeded, finalReceiptRollback.ErrorMessage);
        await AssertStateAsync(100m, 0m, 100m, 500m);
    }

    [Theory]
    [InlineData("WAC", 5)]
    [InlineData("STANDARD", 8)]
    public async Task Backdated_gr_before_cost_neutral_subcon_dispatch_posts_rolls_back_and_reposts(string method, decimal purchasePrice)
    {
        var (svc, dispatch, gr, batchNo) = await CreateGrBeforeSubconAsync(method, purchasePrice);
        var transferBatchNo = Assert.IsType<int>(dispatch.PostedTrxBatchNo);

        async Task<(long LinkId, long AllocationId, string Facts)> CustodyEvidenceAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var link = await db.SubconPostingLinks.SingleAsync(l => l.TrxBatchNo == transferBatchNo && l.IsActive);
            var allocation = await db.SubconCustodyAllocations.SingleAsync(a => a.PostingLinkId == link.Uid && a.IsActive);
            Assert.Equal((20m, 0m, 0m, 0m), (allocation.DispatchedBaseQty, allocation.ReturnedBaseQty,
                allocation.ConsumedBaseQty, allocation.ScrapBaseQty));
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == transferBatchNo && h.EntryRole == "ORIGINAL");
            var facts = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, _scope.CompanyCode, _scope.BranchCode!, [history]))[history.Id];
            Assert.Equal(2, facts.Count);
            Assert.All(facts, fact => Assert.Equal(100m, fact.CostAmount));
            return (link.Uid, allocation.Uid, string.Join("|", facts.OrderBy(f => f.Id)
                .Select(f => $"{f.Id}:{f.Direction}:{f.CostAmount}")));
        }

        async Task AssertStateAsync(decimal main, decimal custody, decimal total, decimal value, decimal received)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(main, await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN")
                .Select(b => b.StdQty).SingleAsync());
            Assert.Equal(custody, await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "SUBCON")
                .Select(b => b.StdQty).SingleAsync());
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((total, value), (state.OnHandBaseQty, state.InventoryValue));
            var line = await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-SUBCON");
            Assert.Equal((received, 0m, 0m), (line.RecvQty, line.ReturnQty, line.InvoicedQty));
        }

        var evidence = await CustodyEvidenceAsync();
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var posted = await gr.PostAsync([batchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            await AssertStateAsync(90m, 20m, 110m, 550m, 10m);
            Assert.Equal(evidence, await CustodyEvidenceAsync());
            if (cycle == 1) break;
            var rolled = await gr.RollbackAsync([batchNo]);
            Assert.True(rolled.Succeeded, rolled.ErrorMessage);
            await AssertStateAsync(80m, 20m, 100m, 500m, 0m);
            Assert.Equal(evidence, await CustodyEvidenceAsync());
        }
        var dispatchRollback = await svc.RollbackDispatchAsync(
            new SubconKeyCommand { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion });
        Assert.True(dispatchRollback.Succeeded, dispatchRollback.ErrorMessage);
        await AssertStateAsync(110m, 0m, 110m, 550m, 10m);
        var finalReceiptRollback = await gr.RollbackAsync([batchNo]);
        Assert.True(finalReceiptRollback.Succeeded, finalReceiptRollback.ErrorMessage);
        await AssertStateAsync(100m, 0m, 100m, 500m, 0m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Backdated_fifo_receipt_before_unchanged_subcon_dispatch_preserves_layer_allocations(bool goodsReceipt)
    {
        var (svc, dispatch, gr, grBatchNo) = await CreateGrBeforeSubconAsync("FIFO", 5m, dispatchQty: 50m);
        var transferBatchNo = Assert.IsType<int>(dispatch.PostedTrxBatchNo);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today, enableBackdatedReplay: true,
            qaPhysical: new QaPhysicalHoldAuthorizationService());
        var mrBatchNo = 0;
        if (!goodsReceipt)
        {
            var draft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = Today.AddDays(-1), RefNo = "FIFO-BEFORE-SUBCON",
                Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = 10m, UnitPrice = 5m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = "ADJ" }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            mrBatchNo = draft.BatchNo;
        }
        async Task<(bool Succeeded, string? Error)> PostAsync()
        {
            if (goodsReceipt) { var r = await gr.PostAsync([grBatchNo]); return (r.Succeeded, r.ErrorMessage); }
            var result = await mr.PostAsync([mrBatchNo]); return (result.Succeeded, result.ErrorMessage);
        }
        async Task<(bool Succeeded, string? Error)> RollbackAsync()
        {
            if (goodsReceipt) { var r = await gr.RollbackAsync([grBatchNo]); return (r.Succeeded, r.ErrorMessage); }
            var result = await mr.RollbackAsync([mrBatchNo]); return (result.Succeeded, result.ErrorMessage);
        }
        async Task<(long Link, long Allocation, string Facts, string Layers)> CustodyEvidenceAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var link = await db.SubconPostingLinks.SingleAsync(l => l.TrxBatchNo == transferBatchNo && l.IsActive);
            var allocation = await db.SubconCustodyAllocations.SingleAsync(a => a.PostingLinkId == link.Uid && a.IsActive);
            Assert.Equal((50m, 0m, 0m, 0m), (allocation.DispatchedBaseQty, allocation.ReturnedBaseQty,
                allocation.ConsumedBaseQty, allocation.ScrapBaseQty));
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == transferBatchNo && h.EntryRole == "ORIGINAL");
            var facts = (await StockReplayValuationGenerationResolver.ResolveAsync(
                db, _scope.CompanyCode, _scope.BranchCode!, [history]))[history.Id];
            Assert.Equal(3, facts.Count);
            Assert.Equal(280m, facts.Where(f => f.Direction < 0).Sum(f => f.CostAmount));
            Assert.Equal(280m, facts.Single(f => f.Direction > 0).CostAmount);
            var snapshot = await StockReplayFifoActiveLayerReader.ReadAsync(db, _scope.CompanyCode, _scope.BranchCode!, "A100");
            var consumptions = snapshot.ActiveConsumptions.Where(c => c.IssueKey.LineIdentity == $"H{history.Id:D10}")
                .OrderBy(c => c.SplitOrdinal).ToArray();
            Assert.Equal(2, consumptions.Length);
            return (link.Uid, allocation.Uid,
                string.Join("|", facts.OrderBy(f => f.Id).Select(f => $"{f.Id}:{f.Direction}:{f.CostAmount}")),
                string.Join("|", consumptions.Select(c => $"{c.ConsumptionId}:{c.LayerId}:{c.Quantity}:{c.Value}")));
        }
        async Task AssertStateAsync(decimal main, decimal custody, decimal total, decimal value, decimal received)
        {
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(main, await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync());
            Assert.Equal(custody, await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "SUBCON").Select(b => b.StdQty).SingleAsync());
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((total, value), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(received, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-SUBCON")).RecvQty);
        }
        var evidence = await CustodyEvidenceAsync();
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var posted = await PostAsync();
            Assert.True(posted.Succeeded, posted.Error);
            await AssertStateAsync(60m, 50m, 110m, 730m, goodsReceipt ? 10m : 0m);
            Assert.Equal(evidence, await CustodyEvidenceAsync());
            if (cycle == 1) break;
            var rolled = await RollbackAsync();
            Assert.True(rolled.Succeeded, rolled.Error);
            await AssertStateAsync(50m, 50m, 100m, 680m, 0m);
            Assert.Equal(evidence, await CustodyEvidenceAsync());
        }
        var dispatchRollback = await svc.RollbackDispatchAsync(
            new SubconKeyCommand { DocNo = dispatch.DocNo, RowVersion = dispatch.RowVersion });
        Assert.True(dispatchRollback.Succeeded, dispatchRollback.ErrorMessage);
        await AssertStateAsync(110m, 0m, 110m, 730m, goodsReceipt ? 10m : 0m);
        var receiptRollback = await RollbackAsync();
        Assert.True(receiptRollback.Succeeded, receiptRollback.Error);
        await AssertStateAsync(100m, 0m, 100m, 680m, 0m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Backdated_fifo_receipt_rejects_changed_subcon_layers_even_when_cost_matches(bool goodsReceipt)
    {
        var receiptDate = Today.AddDays(-5);
        var (_, dispatch, gr, grBatchNo) = await CreateGrBeforeSubconAsync("FIFO", 8m,
            dispatchQty: 50m, grDate: receiptDate);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today, enableBackdatedReplay: true);
        var batchNo = grBatchNo;
        if (!goodsReceipt)
        {
            var draft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = receiptDate, RefNo = "FIFO-CHANGED-LAYER-SUBCON",
                Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = 10m, UnitPrice = 8m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = "ADJ" }]
            });
            Assert.True(draft.Succeeded, draft.ErrorMessage);
            batchNo = draft.BatchNo;
        }
        int roots, facts, histories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var batch = await db.IvTrxBatches.SingleAsync(b => b.BatchNo == batchNo);
            var pileId = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN").Select(b => b.Id).SingleAsync();
            var physical = await StockReplayInventoryCandidatePlanner.BuildSingleAsync(db, _scope.CompanyCode,
                _scope.BranchCode!, pileId, batch.TrxDtTime, 10m, CancellationToken.None);
            var plan = await StockReplayFifoInsertionPlanner.BuildMiscReceiptAsync(db, _scope.CompanyCode,
                _scope.BranchCode!, batchNo, physical, CancellationToken.None, goodsReceipt);
            var issue = Assert.Single(plan.Projection.Issues);
            Assert.Equal(280m, issue.PreviousConsumptions.Sum(c => c.Value));
            Assert.Equal(280m, issue.Value);
            Assert.NotEqual(issue.PreviousConsumptions.Select(c => c.LayerId).Order().ToArray(),
                issue.Allocations.Select(a => a.LayerId).Order().ToArray());
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
            histories = await db.IvTrxHistories.CountAsync();
        }
        var succeeded = goodsReceipt ? (await gr.PostAsync([batchNo])).Succeeded : (await mr.PostAsync([batchNo])).Succeeded;
        Assert.False(succeeded);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(roots, await check.StockPostings.CountAsync());
        Assert.Equal(facts, await check.StockValuationFacts.CountAsync());
        Assert.Equal(histories, await check.IvTrxHistories.CountAsync());
        Assert.Equal(0m, (await check.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-SUBCON")).RecvQty);
        Assert.Equal(680m, (await check.StockCostStates.SingleAsync(s => s.ItemCode == "A100")).InventoryValue);
        Assert.True(await check.SubconPostingLinks.AnyAsync(l => l.TrxBatchNo == dispatch.PostedTrxBatchNo && l.IsActive));
    }

    [Theory]
    [InlineData("WAC", "cost")]
    [InlineData("WAC", "allocation")]
    [InlineData("WAC", "disabled")]
    [InlineData("WAC", "settlement")]
    [InlineData("WAC", "invoice")]
    [InlineData("WAC", "incoming")]
    [InlineData("STANDARD", "allocation")]
    [InlineData("STANDARD", "disabled")]
    [InlineData("STANDARD", "settlement")]
    [InlineData("STANDARD", "invoice")]
    [InlineData("STANDARD", "incoming")]
    [InlineData("FIFO", "allocation")]
    [InlineData("FIFO", "disabled")]
    [InlineData("FIFO", "settlement")]
    [InlineData("FIFO", "invoice")]
    [InlineData("FIFO", "incoming")]
    public async Task Backdated_gr_before_subcon_rejects_unsupported_evidence_atomically(string method, string damage)
    {
        var (_, dispatch, gr, batchNo) = await CreateGrBeforeSubconAsync(
            method, damage == "cost" ? 8m : method == "WAC" ? 5m : 8m, enableReplay: damage != "disabled");
        var transferBatch = Assert.IsType<int>(dispatch.PostedTrxBatchNo);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (damage == "allocation")
                (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ConsumedBaseQty = 1m;
            if (damage == "settlement")
            {
                var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == transferBatch && h.EntryRole == "ORIGINAL");
                var fact = await db.StockValuationFacts.FirstAsync(f => f.InventoryHistoryId == history.Id);
                db.PurchaseReceiptCostSettlements.Add(new PurchaseReceiptCostSettlement
                {
                    CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                    PiDocNo = "PI-FOREIGN", PiLineNo = 1, PoNo = "PO-SUBCON", PoRelNo = 1,
                    PoLineNo = 1, ItemCode = "A100", ReceiptValuationFactId = fact.Id,
                    StockPostingId = fact.StockPostingId, SettledBaseQty = 1m, CreatedAtUtc = DateTime.UtcNow, CreatedBy = "tester"
                });
            }
            if (damage == "invoice")
                db.PoInvoices.Add(new PoInvoice
                {
                    CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!, DocNo = "PI-SUBCON",
                    Type = PoInvoiceTypes.Invoice, Status = PoInvoiceStatuses.Posted, VendorCode = "SUP01",
                    DocDate = Today, CurrRate = 1m,
                    Details = [new PoInvoiceDetail { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                        DocNo = "PI-SUBCON", Line = 1, ICode = "A100", Qty = 1m, StdQty = 1m,
                        PoNo = "PO-SUBCON", PoRelNo = 1, PoLineNo = 1 }]
                });
            if (damage == "incoming")
                db.QaPolicies.Add(new QaPolicy { CompanyCode = _scope.CompanyCode, Version = 1, Enabled = true,
                    IsPublished = true, IncomingInspectionEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "tester" });
            await db.SaveChangesAsync();
        }
        async Task<(decimal Main, decimal Custody, decimal Value, decimal Received, int Roots, int Facts, int Histories)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            return (await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN").Select(b => b.StdQty).SingleAsync(),
                await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "SUBCON").Select(b => b.StdQty).SingleAsync(),
                (await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100")).InventoryValue,
                (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-SUBCON")).RecvQty,
                await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(), await db.IvTrxHistories.CountAsync());
        }
        var before = await SnapshotAsync();
        var result = await gr.PostAsync([batchNo]);
        Assert.False(result.Succeeded);
        if (damage == "incoming")
            Assert.Contains("approved incoming quality inspection delivery", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await SnapshotAsync());
    }

    [Theory]
    [InlineData("WAC", 5)]
    [InlineData("STANDARD", 8)]
    [InlineData("FIFO", 5)]
    public async Task Backdated_gr_before_subcon_rollback_respects_quality_holds(string method, decimal purchasePrice)
    {
        var (_, _, gr, batchNo) = await CreateGrBeforeSubconAsync(method, purchasePrice);
        var posted = await gr.PostAsync([batchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        int roots, facts, histories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var balance = await db.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.WhCode == "MAIN");
            db.QaPolicies.Add(new QaPolicy { CompanyCode = _scope.CompanyCode, Version = 1, Enabled = true,
                IsPublished = true, PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "tester" });
            var line = new QaCaseLine { LineNo = 1, ItemCode = balance.ICode, Uom = "EA", Qty = 85m };
            var qaCase = new QaCase { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                CaseNo = "QA-SUBCON-GR", CaseDate = Today, Status = QaCaseStatuses.Approved,
                SourceType = QaSourceTypes.InventoryStock, CreatedDate = DateTime.UtcNow, CreatedBy = "tester", Lines = [line] };
            qaCase.PhysicalHolds.Add(new QaPhysicalHold { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                CaseLine = line, BalLocId = balance.Id, ItemCode = balance.ICode, WarehouseCode = balance.WhCode,
                LocationCode = balance.LocCode, LotNo = balance.LotNo, ItemStatus = balance.IStatus,
                ReservedBaseQty = 85m, Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold,
                CreatedAtUtc = DateTime.UtcNow });
            db.QaCases.Add(qaCase);
            var detail = await db.IvTrxBatchDetails.SingleAsync(d => d.BatchNo == batchNo);
            var incoming = new QaCase { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                CaseNo = "QA-SUBCON-INCOMING", CaseDate = Today, Status = QaCaseStatuses.Closed,
                SourceType = QaSourceTypes.IncomingPreGrn, DeliveryInstanceId = Guid.NewGuid(), PoNo = "PO-SUBCON",
                PoRelNo = 1, EligibilityNote = QaEligibilityNotes.IncomingGrant, CreatedDate = DateTime.UtcNow, CreatedBy = "tester" };
            var incomingLine = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 10m, PoLineNo = 1 };
            incoming.Lines.Add(incomingLine);
            var grant = new QaReceiptGrant { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                Case = incoming, CaseLine = incomingLine, DeliveryInstanceId = incoming.DeliveryInstanceId.Value,
                LineKey = 1, PoNo = "PO-SUBCON", PoRelNo = 1, PoLineNo = 1, ItemCode = "A100", Uom = "EA",
                AcceptedQty = 10m, Status = QaReceiptGrantStatuses.Open, ApprovedAtUtc = DateTime.UtcNow };
            grant.Allocations.Add(new QaReceiptAllocation { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                Qty = 10m, Status = QaReceiptAllocationStatuses.Posted, BatchNo = batchNo,
                BatchDetailId = detail.Id, PostedAtUtc = DateTime.UtcNow });
            incoming.Grants.Add(grant);
            db.QaCases.Add(incoming);
            await db.SaveChangesAsync();
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
            histories = await db.IvTrxHistories.CountAsync();
        }
        var refused = await gr.RollbackAsync([batchNo]);
        Assert.False(refused.Succeeded);
        Assert.Contains("quality hold", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(roots, await db.StockPostings.CountAsync());
            Assert.Equal(facts, await db.StockValuationFacts.CountAsync());
            Assert.Equal(histories, await db.IvTrxHistories.CountAsync());
            Assert.Equal(10m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-SUBCON")).RecvQty);
            Assert.Equal(90m, (await db.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.WhCode == "MAIN")).StdQty);
            Assert.Equal(QaReceiptAllocationStatuses.Posted, (await db.QaReceiptAllocations.SingleAsync()).Status);
            Assert.Equal(QaCaseStatuses.Closed, (await db.QaCases.SingleAsync(c => c.CaseNo == "QA-SUBCON-INCOMING")).Status);
            (await db.QaPhysicalHolds.SingleAsync()).ReservedBaseQty = 80m;
            await db.SaveChangesAsync();
        }
        var rolled = await gr.RollbackAsync([batchNo]);
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        await AssertStockAndValueAsync(80m, 20m, method == "FIFO" ? 680m : 500m, method);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(0m, (await check.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-SUBCON")).RecvQty);
        Assert.Equal(QaReceiptAllocationStatuses.Reversed, (await check.QaReceiptAllocations.SingleAsync()).Status);
        Assert.Equal(QaCaseStatuses.Approved, (await check.QaCases.SingleAsync(c => c.CaseNo == "QA-SUBCON-INCOMING")).Status);
    }

    [Theory]
    [InlineData("WAC", "allocation")]
    [InlineData("WAC", "link")]
    [InlineData("WAC", "disabled")]
    [InlineData("STANDARD", "allocation")]
    [InlineData("STANDARD", "link")]
    [InlineData("STANDARD", "disabled")]
    [InlineData("FIFO", "allocation")]
    [InlineData("FIFO", "link")]
    [InlineData("FIFO", "disabled")]
    public async Task Backdated_mr_before_subcon_rejects_changed_custody_evidence_atomically(string method, string damaged)
    {
        await SeedCostMethodAndOpeningStockAsync(method, openingDate: Today.AddDays(-3));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = await PostSimpleDispatchAsync(svc, qty: 20m);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today, enableBackdatedReplay: damaged != "disabled");
        var draft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = Today.AddDays(-1), RefNo = "DAMAGED-SUBCON-EVIDENCE",
            Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = 10m, UnitPrice = method == "WAC" ? 5m : 8m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        int roots, facts, histories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (damaged == "allocation")
                (await db.SubconCustodyAllocations.SingleAsync(a => a.IsActive)).ReturnedBaseQty = 1m;
            else if (damaged == "link")
                (await db.SubconPostingLinks.SingleAsync(l => l.TrxBatchNo == dispatch.PostedTrxBatchNo && l.IsActive))
                    .DocumentRevision++;
            await db.SaveChangesAsync();
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
            histories = await db.IvTrxHistories.CountAsync();
        }
        var post = await mr.PostAsync([draft.BatchNo]);
        Assert.False(post.Succeeded);
        if (damaged != "disabled" && method == "WAC")
            Assert.Contains("subcontractor custody transfer", post.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await AssertStockAndValueAsync(80m, 20m, method == "FIFO" ? 680m : 500m, method);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(roots, await check.StockPostings.CountAsync());
        Assert.Equal(facts, await check.StockValuationFacts.CountAsync());
        Assert.Equal(histories, await check.IvTrxHistories.CountAsync());
        Assert.Equal(IvBatchStatuses.New, (await check.IvTrxBatches.SingleAsync(b => b.BatchNo == draft.BatchNo)).BatchStatus);
    }

    [Theory]
    [InlineData("WAC", 5)]
    [InlineData("STANDARD", 8)]
    [InlineData("FIFO", 5)]
    public async Task Backdated_mr_before_subcon_rollback_respects_quality_holds(string method, decimal receiptPrice)
    {
        await SeedCostMethodAndOpeningStockAsync(method, openingDate: Today.AddDays(-3));
        var (svc, _, _) = CreateServices(enableBackdatedReplay: true);
        await EnableLiveCustodyPolicyAsync(svc);
        await PostSimpleDispatchAsync(svc, qty: 20m);
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, Today, enableBackdatedReplay: true,
            qaPhysical: new QaPhysicalHoldAuthorizationService());
        var draft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = Today.AddDays(-1), RefNo = "QA-SUBCON-RECEIPT",
            Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = 10m, UnitPrice = receiptPrice, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await mr.PostAsync([draft.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        int roots, facts, histories;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var balance = await db.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.WhCode == "MAIN");
            db.QaPolicies.Add(new QaPolicy { CompanyCode = _scope.CompanyCode, Version = 1, Enabled = true,
                IsPublished = true, PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "tester" });
            var line = new QaCaseLine { LineNo = 1, ItemCode = balance.ICode, Uom = "EA", Qty = 85m };
            var qaCase = new QaCase { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                CaseNo = "QA-SUBCON-MR", CaseDate = Today, Status = QaCaseStatuses.Approved,
                SourceType = QaSourceTypes.InventoryStock, CreatedDate = DateTime.UtcNow, CreatedBy = "tester", Lines = [line] };
            qaCase.PhysicalHolds.Add(new QaPhysicalHold { CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                CaseLine = line, BalLocId = balance.Id, ItemCode = balance.ICode, WarehouseCode = balance.WhCode,
                LocationCode = balance.LocCode, LotNo = balance.LotNo, ItemStatus = balance.IStatus,
                ReservedBaseQty = 85m, Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold,
                CreatedAtUtc = DateTime.UtcNow });
            db.QaCases.Add(qaCase);
            await db.SaveChangesAsync();
            roots = await db.StockPostings.CountAsync();
            facts = await db.StockValuationFacts.CountAsync();
            histories = await db.IvTrxHistories.CountAsync();
        }
        var refused = await mr.RollbackAsync([draft.BatchNo]);
        Assert.False(refused.Succeeded);
        Assert.Contains("quality hold", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(roots, await db.StockPostings.CountAsync());
            Assert.Equal(facts, await db.StockValuationFacts.CountAsync());
            Assert.Equal(histories, await db.IvTrxHistories.CountAsync());
            Assert.Equal(90m, (await db.IvBalLocs.SingleAsync(b => b.ICode == "A100" && b.WhCode == "MAIN")).StdQty);
            Assert.Equal(method == "FIFO" ? 730m : 550m, (await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100")).InventoryValue);
            (await db.QaPhysicalHolds.SingleAsync()).ReservedBaseQty = 80m;
            await db.SaveChangesAsync();
        }
        var rolled = await mr.RollbackAsync([draft.BatchNo]);
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        await AssertStockAndValueAsync(80m, 20m, method == "FIFO" ? 680m : 500m, method);
    }

    [Fact]
    public async Task Warehouse_and_location_delete_are_blocked_when_referenced_by_subcon_policy_or_map()
    {
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        var mapSave = await svc.SaveSupplierCustodyMapAsync(new SubconSupplierCustodyMapSaveCommand
        {
            SupplierCode = "SUP01",
            CustodyWarehouseCode = "SUBCON",
            CustodyLocationCode = "SUP01",
            IsActive = true
        });
        Assert.True(mapSave.Succeeded, mapSave.ErrorMessage);

        var refSvc = CreateInventoryRefService();
        byte[] whRv;
        byte[] locRv;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            whRv = (await db.IvWarehouses.AsNoTracking().SingleAsync(w => w.WarehouseCode == "SUBCON")).RowVersion;
            locRv = (await db.IvLocations.AsNoTracking().SingleAsync(l => l.WarehouseCode == "SUBCON" && l.LocCode == "SUP01")).RowVersion;
        }

        var delWh = await refSvc.DeleteWarehousesAsync([new IvMasterKeyToken { Code = "SUBCON", RowVersion = whRv }]);
        Assert.False(delWh.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, delWh.ErrorCode);

        var delLoc = await refSvc.DeleteLocationsAsync([new IvMasterKeyToken { ParentCode = "SUBCON", Code = "SUP01", RowVersion = locRv }]);
        Assert.False(delLoc.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, delLoc.ErrorCode);
    }

    [Fact]
    public async Task Sales_shipment_allocation_excludes_subcon_custody_warehouse()
    {
        await SeedCostMethodAndOpeningStockAsync("WAC");
        var (svc, _, _) = CreateServices();
        await EnableLiveCustodyPolicyAsync(svc);
        await PostSimpleDispatchAsync(svc, qty: 20m);

        var sp = new IvSpShipmentService(new IvStockPostingRepository(), new IvStockTransactionRepository(), new RunningNumberService());
        await using var db = await _factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        var result = await sp.CreateOrReplaceShipmentAsync(
            db,
            new IvSpCreateOrReplaceCommand
            {
                CompanyCode = _scope.CompanyCode,
                BranchCode = _scope.BranchCode!,
                LocationCode = _scope.LocationCode ?? "HQ",
                UserId = "TEST",
                DocumentNo = "DO-SUBCON-TEST",
                DocumentDate = Today,
                DoNo = "DO-SUBCON-TEST",
                OverwriteExisting = true,
                RequiredLines =
                [
                    new IvSpRequiredLine
                    {
                        Line = 1, ICode = "A100", IDesc = "Item A100",
                        FrWarehouse = "SUBCON", StdQty = 5m, StdUom = "EA",
                        UnitPrice = 10m, StockControl = true, LinkDo = false
                    }
                ]
            });
        await tx.RollbackAsync();
        Assert.True(result.HasIncompleteLines || !result.Succeeded);
        Assert.Empty(result.Lots);
        if (result.Lines.Count > 0)
            Assert.Equal(IvSpLineStatus.NoStock, Assert.Single(result.Lines).Status);
    }

    private async Task<(SubconApplicationService Service, SubconDispatchDto Dispatch, IvGoodsReceiptService Receipt, int BatchNo)>
        CreateGrBeforeSubconAsync(string method, decimal purchasePrice, bool enableReplay = true,
            decimal dispatchQty = 20m, DateTime? grDate = null, DateTime? dispatchDate = null, DateTime? openingDate = null)
    {
        await SeedCostMethodAndOpeningStockAsync(method, openingDate: openingDate ?? Today.AddDays(-3));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                PoNo = "PO-SUBCON", PoRelNo = 1, PoDate = Today.AddDays(-10),
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = _scope.CompanyCode, BranchCode = _scope.BranchCode!,
                PoNo = "PO-SUBCON", PoRelNo = 1, Line = 1, ICode = "A100", IDesc = "Item A",
                PoQty = 10m, PoPurQty = 10m, RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m,
                OverRecvQty = 0m, InvoicedQty = 0m, StdUom = "EA", PurchaseUom = "EA", PackSz = 1m,
                PoUnitPrice = purchasePrice, Amount = 10m * purchasePrice, NetAmount = 10m * purchasePrice, CurCode = "MYR"
            });
            await db.SaveChangesAsync();
        }
        var (svc, posting, _) = CreateServices(enableBackdatedReplay: enableReplay,
            qaPhysical: new QaPhysicalHoldAuthorizationService(), qaReceipt: new QaReceiptAuthorizationService());
        await EnableLiveCustodyPolicyAsync(svc);
        var dispatch = dispatchDate is null ? await PostSimpleDispatchAsync(svc, qty: dispatchQty)
            : await SaveAndPostDispatchAtAsync(svc, dispatchDate.Value, dispatchQty);
        var gr = new IvGoodsReceiptService(_factory, _tenant.Object, _access.Object, new RunningNumberService(),
            new FixedCurrentDateService(Today), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var draft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = grDate ?? Today.AddDays(-1), RefNo = "GR-BEFORE-SUBCON",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-SUBCON", PoRelNo = 1, PoLineNo = 1,
                ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        return (svc, dispatch, gr, draft.BatchNo);
    }

    private IvInventoryRefService CreateInventoryRefService()
    {
        var lookups = new Mock<ErpWeb.Core.Admin.IAdLookupService>();
        lookups.Setup(x => x.ValidateAssignmentAsync(
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return new IvInventoryRefService(
            _factory,
            _tenant.Object,
            _access.Object,
            new FixedCurrentDateService(Today),
            new IvStockCommonRepository(_factory),
            lookups.Object);
    }

    private (SubconApplicationService Service, IvInventoryPostingService Posting, SubconInventoryTransferAdapter Adapter) CreateServices(
        bool enableBackdatedReplay = false, IQaPhysicalHoldAuthorization? qaPhysical = null, IQaReceiptAuthorization? qaReceipt = null, DateTime? businessDate = null)
    {
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, _scope.CompanyCode, _scope.BranchCode!, _access.Object,
            enableBackdatedReplay: enableBackdatedReplay, qaPhysical: qaPhysical, qaReceipt: qaReceipt, businessDate: businessDate);
        var numbers = new RunningNumberService();
        var uom = new IvUomConversionService(_factory);
        var softRes = new InventorySoftReservationReader();
        var adapter = new SubconInventoryTransferAdapter(_factory, posting, numbers, uom, softRes);
        var svc = new SubconApplicationService(
            _factory, _tenant.Object, _access.Object, numbers, adapter, new SubconBlockedProductionSourceAdapter());
        return (svc, posting, adapter);
    }

    private async Task EnableLiveCustodyPolicyAsync(SubconApplicationService svc)
    {
        var policy = await svc.SavePolicyAsync(new SubconPolicySaveCommand
        {
            SubconEnabled = true,
            InventoryModeEnabled = true,
            InventoryCustodyPostEnabled = true,
            DefaultCustodyWarehouseCode = "SUBCON"
        });
        Assert.True(policy.Succeeded, policy.ErrorMessage);
    }

    private async Task<SubconDispatchDto> PostSimpleDispatchAsync(SubconApplicationService svc, decimal qty)
    {
        var saved = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = Today,
            Mode = SubconModes.Inventory,
            SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = qty, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = saved.Dispatch!.DocNo, RowVersion = saved.Dispatch.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        return posted.Dispatch!;
    }

    private static async Task<SubconReceiptDto> PostSimpleReceiveBackAsync(
        SubconApplicationService svc, SubconDispatchDto dispatch, decimal qty, DateTime date)
    {
        var draft = await svc.SaveReceiptDraftAsync(new SubconReceiptSaveCommand
        {
            TrxDate = date, SupplierCode = "SUP01",
            Lines = [new SubconReceiptLineSaveCommand { LineNo = 1, DispatchDocNo = dispatch.DocNo,
                DispatchLineNo = 1, Qty = qty }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await svc.PostReceiptAsync(new SubconKeyCommand
            { DocNo = draft.Receipt!.DocNo, RowVersion = draft.Receipt.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        return posted.Receipt!;
    }

    private async Task<SubconDispatchDto> SaveAndPostDispatchAtAsync(SubconApplicationService svc, DateTime date, decimal qty)
    {
        var saved = await svc.SaveDispatchDraftAsync(new SubconDispatchSaveCommand
        {
            TrxDate = date, Mode = SubconModes.Inventory, SupplierCode = "SUP01",
            Lines = [new SubconDispatchLineSaveCommand { LineNo = 1, ItemCode = "A100", Uom = "EA",
                Qty = qty, WarehouseCode = "MAIN", LocationCode = "BIN1" }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await svc.PostDispatchAsync(new SubconKeyCommand { DocNo = saved.Dispatch!.DocNo, RowVersion = saved.Dispatch.RowVersion });
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        return posted.Dispatch!;
    }

    private async Task<int> PostLaterIssueForSubconReplayAsync(DateTime? issueDate = null, decimal qty = 10m)
    {
        var date = issueDate ?? Today;
        int mainId;
        await using (var db = await _factory.CreateDbContextAsync())
            mainId = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN" && b.LocCode == "BIN1").Select(b => b.Id).SingleAsync();
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, date);
        var draft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = date,
            Lines = [new IvMiscIssueLineRequest { ICode = "A100", FromBalLocId = mainId,
                FrWarehouse = "MAIN", FrLocation = "BIN1", IStatus = "ACTIVE", Quantity = qty, Uom = "EA" }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await issue.PostAsync([draft.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        return draft.BatchNo;
    }

    private async Task AssertSubconReplayStateAsync(decimal mainQty, decimal custodyQty, int issueBatch, decimal outstanding, decimal expectedValue = 450m)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var main = await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "MAIN").Select(b => b.StdQty).ToArrayAsync();
        Assert.Equal(mainQty, main.Sum());
        Assert.Equal(custodyQty, await db.IvBalLocs.Where(b => b.ICode == "A100" && b.WhCode == "SUBCON").Select(b => b.StdQty).SingleAsync());
        var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
        Assert.Equal((90m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
        var allocations = await db.SubconCustodyAllocations.Where(a => a.IsActive).ToArrayAsync();
        Assert.Equal(outstanding, allocations.Sum(a => a.DispatchedBaseQty - a.ReturnedBaseQty - a.ConsumedBaseQty - a.ScrapBaseQty));
        var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueBatch && h.EntryRole == "ORIGINAL");
        var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, _scope.CompanyCode, _scope.BranchCode!, [history]);
        Assert.Equal(50m, facts[history.Id].Sum(f => f.CostAmount));
    }

    private async Task SeedCostMethodAndOpeningStockAsync(string method, DateTime? openingDate = null)
    {
        var dt = openingDate ?? Today.AddDays(-1);
        await using var db = await _factory.CreateDbContextAsync();
        db.IvBalLocs.Add(new IvBalLoc
        {
            CompanyCode = _scope.CompanyCode,
            BranchCode = _scope.BranchCode!,
            ICode = "A100",
            WhCode = "MAIN",
            LocCode = "BIN1",
            LotNo = string.Empty,
            IStatus = "ACTIVE",
            StdQty = 100m,
            StdUom = "EA",
            TransDate = dt,
            Cost = 5m,
            UnitPrice = 5m
        });
        await db.SaveChangesAsync();

        if (method == "WAC")
        {
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 100m, 5m, StockCostMethods.MovingAverage);
            await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(db, "A100", 100m, 5m, dt, StockCostMethods.MovingAverage);
        }
        else if (method == "FIFO")
        {
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, "A100",
            [
                new FifoLayerSeed(40m, 5m, dt.AddDays(-2)),
                new FifoLayerSeed(60m, 8m, dt.AddDays(-1))
            ]);
        }
        else
        {
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 5m);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 100m, 5m, StockCostMethods.Standard);
            await InventoryLedgerTestFixture.SeedOpeningValuationFactAsync(db, "A100", 100m, 5m, dt, StockCostMethods.Standard);
        }
    }

    private async Task AssertStockAndValueAsync(decimal mainQty, decimal subconQty, decimal expectedValue, string method, string custodyLocation = "SUP01")
    {
        await using var db = await _factory.CreateDbContextAsync();
        var main = await db.IvBalLocs.AsNoTracking()
            .Where(b => b.ICode == "A100" && b.WhCode == "MAIN" && b.LocCode == "BIN1")
            .Select(b => b.StdQty).SingleAsync();
        var subcon = await db.IvBalLocs.AsNoTracking()
            .Where(b => b.ICode == "A100" && b.WhCode == "SUBCON" && b.LocCode == custodyLocation)
            .Select(b => (decimal?)b.StdQty).SingleOrDefaultAsync() ?? 0m;
        Assert.Equal(mainQty, main);
        Assert.Equal(subconQty, subcon);
        Assert.Equal(100m, main + subcon);

        var costState = await db.StockCostStates.AsNoTracking()
            .SingleAsync(s => s.CompanyCode == _scope.CompanyCode && s.BranchCode == _scope.BranchCode && s.ItemCode == "A100");
        Assert.Equal(100m, costState.OnHandBaseQty);
        Assert.Equal(expectedValue, costState.InventoryValue);

        if (method == "FIFO")
        {
            var layerRemaining = await db.StockFifoLayers.AsNoTracking()
                .Where(l => l.CompanyCode == _scope.CompanyCode && l.BranchCode == _scope.BranchCode && l.ItemCode == "A100")
                .SumAsync(l => l.RemainingQty);
            Assert.Equal(100m, layerRemaining);
        }
    }

    private void GrantAll()
    {
        _access.Reset();
        _access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }
}
