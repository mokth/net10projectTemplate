using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Core.StockLedger.Costing;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.CustomerProfile;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities;
using ErpWeb.Model.Entities.Purchase;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Model.Repositories.Purchase;
using ErpWeb.Model.Repositories.Sales;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ErpWeb.Tests.Infrastructure.Helpers;
using ErpWeb.Tests.Procurement.Transaction;
using System.Data.Common;

namespace ErpWeb.Tests.Inventory.Transaction;
[Trait(TestCategories.Name, TestCategories.Inventory)]
[Trait(TestCategories.Name, TestCategories.InventoryGoodsReceipt)]
public class IvGoodsReceiptServiceTests : IAsyncLifetime
{
    private static readonly DateTime FixedToday = new(2026, 9, 12);
    private static readonly DateTime CloseToday = new(2026, 10, 15);
    private static readonly DateTime SepFrom = new(2026, 9, 1);
    private static readonly DateTime SepTo = new(2026, 9, 30);

    private readonly SqliteConnection _connection;
    private IDbContextFactory<AppDbContext> _factory;
    private readonly FakePoOrderDocumentNumberingService _poNumbering = new();

    public IvGoodsReceiptServiceTests()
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
        db.SaTaxGroups.Add(new SaTaxGroup
        {
            CompanyCode = "DEMO",
            TaxGrCode = "SR",
            Percentage = 6m,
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
            PurchasePrice = 25m,
            PurchaseTaxGroup = "SR",
            StockControl = true,
            LotControl = false,
            IsActive = true,
            DefWarehouse = "MAIN"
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
        db.PoVendorByItems.Add(new PoVendorByItem
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Vendor = "SUP01",
            ICode = "A100",
            PurUom = "EA",
            UnitPrice = 25m,
            Tolerance = 5m,
            OrdLevel = 0m,
            Status = "A",
            RowVersion = Guid.NewGuid().ToByteArray()
        });

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Sealed_receipt_retry_returns_sealed_success_without_reclaiming_qa_grant()
    {
        await EnsureActiveStockLedgerAsync();
        await using (AppDbContext db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        }
        int claims = 0;
        Mock<IQaReceiptAuthorization> qa = new Mock<IQaReceiptAuthorization>();
        qa.Setup((IQaReceiptAuthorization x) => x.ClaimGoodsReceiptAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IvTrxBatch>(), It.IsAny<IReadOnlyList<IvTrxBatchDetail>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => (++claims == 1) ? null : "Simulated exhausted QA grant.");
        (string PoNo, short PoRelNo, short PoLineNo) po = await CreatePoAsync(30m, "MAIN", "A100", 10m);
        IvGoodsReceiptServiceTests ivGoodsReceiptServiceTests = this;
        IQaReceiptAuthorization qaReceipt = qa.Object;
        IvGoodsReceiptService receipt = ivGoodsReceiptServiceTests.CreateGrSut(withLedger: true, null, enableBackdatedReplay: false, null, null, null, qaReceipt);
        IvGoodsReceiptOperationResult draft = await receipt.SaveNewAsync(GrRequest(po, 10m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        IvGoodsReceiptOperationResult first = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(first.Succeeded, first.ErrorMessage);
        IvGoodsReceiptOperationResult retry = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(retry.Succeeded, retry.ErrorMessage);
        Assert.Equal(1, claims);
        await using AppDbContext verify = await _factory.CreateDbContextAsync();
        IvTrxBatch batch = await verify.IvTrxBatches.SingleAsync((IvTrxBatch x) => x.BatchNo == draft.BatchNo);
        StockCostState state = await verify.StockCostStates.SingleAsync((StockCostState x) => x.ItemCode == "A100");
        Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        Assert.Equal(10m, (await verify.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(10m, (await verify.PoOrderDetails.SingleAsync((PoOrderDetail x) => x.PoNo == po.PoNo)).RecvQty);
        Assert.Equal(1, batch.PostedCount);
        Assert.Single(await verify.IvTrxHistories.Where((IvTrxHistory x) => x.BatchNo == draft.BatchNo).ToListAsync());
        Assert.Single(await verify.StockPostings.Where((StockPosting x) => x.SourceModule == "INVENTORY" && x.SourceDocumentType == "GR" && x.SourceDocumentId == batch.Id.ToString()).ToListAsync());
    }

    [Fact]
    public async Task Sealed_receipt_retry_after_fully_receiving_po_returns_sealed_success()
    {
        await EnsureActiveStockLedgerAsync();
        await using (AppDbContext db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        }
        (string PoNo, short PoRelNo, short PoLineNo) po = await CreatePoAsync(10m, "MAIN", "A100", 10m);
        IvGoodsReceiptServiceTests ivGoodsReceiptServiceTests = this;
        IQaReceiptAuthorization qaReceipt = new QaReceiptAuthorizationService();
        IvGoodsReceiptService receipt = ivGoodsReceiptServiceTests.CreateGrSut(withLedger: true, null, enableBackdatedReplay: false, null, null, null, qaReceipt);
        IvGoodsReceiptOperationResult draft = await receipt.SaveNewAsync(GrRequest(po, 10m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        IvGoodsReceiptOperationResult first = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(first.Succeeded, first.ErrorMessage);
        IvGoodsReceiptOperationResult retry = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(retry.Succeeded, retry.ErrorMessage);
        await using AppDbContext verify = await _factory.CreateDbContextAsync();
        IvTrxBatch batch = await verify.IvTrxBatches.SingleAsync((IvTrxBatch x) => x.BatchNo == draft.BatchNo);
        StockCostState state = await verify.StockCostStates.SingleAsync((StockCostState x) => x.ItemCode == "A100");
        Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        Assert.Equal(10m, (await verify.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(10m, (await verify.PoOrderDetails.SingleAsync((PoOrderDetail x) => x.PoNo == po.PoNo)).RecvQty);
        Assert.Equal(1, batch.PostedCount);
        Assert.Empty(await verify.QaReceiptAllocations.ToListAsync());
        Assert.Single(await verify.IvTrxHistories.Where((IvTrxHistory x) => x.BatchNo == draft.BatchNo).ToListAsync());
        Assert.Single(await verify.StockPostings.Where((StockPosting x) => x.SourceModule == "INVENTORY" && x.SourceDocumentType == "GR" && x.SourceDocumentId == batch.Id.ToString()).ToListAsync());
    }

    [Fact]
    public async Task Sealed_receipt_retry_refuses_changed_stock_quantity_snapshot()
    {
        await EnsureActiveStockLedgerAsync();
        await using (AppDbContext db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        }
        (string PoNo, short PoRelNo, short PoLineNo) po = await CreatePoAsync(30m, "MAIN", "A100", 10m);
        IvGoodsReceiptServiceTests ivGoodsReceiptServiceTests = this;
        IQaReceiptAuthorization qaReceipt = new QaReceiptAuthorizationService();
        IvGoodsReceiptService receipt = ivGoodsReceiptServiceTests.CreateGrSut(withLedger: true, null, enableBackdatedReplay: false, null, null, null, qaReceipt);
        IvGoodsReceiptOperationResult draft = await receipt.SaveNewAsync(GrRequest(po, 10m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        IvGoodsReceiptOperationResult first = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(first.Succeeded, first.ErrorMessage);
        await using (AppDbContext tamper = await _factory.CreateDbContextAsync())
        {
            (await tamper.IvTrxBatchDetails.SingleAsync((IvTrxBatchDetail x) => x.BatchNo == draft.BatchNo)).ToStdQty = 9m;
            await tamper.SaveChangesAsync();
        }
        IvGoodsReceiptOperationResult retry = await receipt.PostAsync([draft.BatchNo]);
        Assert.False(retry.Succeeded);
        Assert.Contains("different semantic input", retry.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using AppDbContext verify = await _factory.CreateDbContextAsync();
        IvTrxBatch batch = await verify.IvTrxBatches.SingleAsync((IvTrxBatch x) => x.BatchNo == draft.BatchNo);
        StockCostState state = await verify.StockCostStates.SingleAsync((StockCostState x) => x.ItemCode == "A100");
        Assert.Equal(9m, (await verify.IvTrxBatchDetails.SingleAsync((IvTrxBatchDetail x) => x.BatchNo == draft.BatchNo)).ToStdQty);
        Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
        Assert.Equal(10m, (await verify.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(10m, (await verify.PoOrderDetails.SingleAsync((PoOrderDetail x) => x.PoNo == po.PoNo)).RecvQty);
        Assert.Equal(1, batch.PostedCount);
        Assert.Single(await verify.IvTrxHistories.Where((IvTrxHistory x) => x.BatchNo == draft.BatchNo).ToListAsync());
        Assert.Single(await verify.StockPostings.Where((StockPosting x) => x.SourceModule == "INVENTORY" && x.SourceDocumentType == "GR" && x.SourceDocumentId == batch.Id.ToString()).ToListAsync());
    }

    [Fact]
    public async Task Goods_receipt_rollback_preserves_another_receipts_qa_allocation_and_existing_audit()
    {
        await EnsureActiveStockLedgerAsync();
        await using (AppDbContext db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        }
        (string PoNo, short PoRelNo, short PoLineNo) po = await CreatePoAsync(30m, "MAIN", "A100", 10m);
        IvGoodsReceiptServiceTests ivGoodsReceiptServiceTests = this;
        IQaReceiptAuthorization qaReceipt = new QaReceiptAuthorizationService();
        IvGoodsReceiptService receipt = ivGoodsReceiptServiceTests.CreateGrSut(withLedger: true, null, enableBackdatedReplay: false, null, null, null, qaReceipt);
        IvGoodsReceiptOperationResult first = await receipt.SaveNewAsync(GrRequest(po, 4m));
        Assert.True(first.Succeeded, first.ErrorMessage);
        Assert.True((await receipt.PostAsync([first.BatchNo])).Succeeded);
        IvGoodsReceiptOperationResult second = await receipt.SaveNewAsync(GrRequest(po, 6m));
        Assert.True(second.Succeeded, second.ErrorMessage);
        Assert.True((await receipt.PostAsync([second.BatchNo])).Succeeded);
        long originalAuditId;
        await using (AppDbContext db2 = await _factory.CreateDbContextAsync())
        {
            IvTrxBatchDetail firstDetail = await db2.IvTrxBatchDetails.SingleAsync((IvTrxBatchDetail x) => x.BatchNo == first.BatchNo);
            IvTrxBatchDetail secondDetail = await db2.IvTrxBatchDetails.SingleAsync((IvTrxBatchDetail x) => x.BatchNo == second.BatchNo);
            Guid deliveryId = Guid.NewGuid();
            QaCaseLine line = new QaCaseLine
            {
                LineNo = 1,
                ItemCode = "A100",
                Uom = "EA",
                Qty = 10m
            };
            QaCase qa = new QaCase
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CaseNo = "QA-PARTIAL-RESTORE",
                CaseDate = FixedToday,
                Status = "CLOSED",
                SourceType = "INCOMING_PRE_GRN",
                DeliveryInstanceId = deliveryId,
                PoNo = po.PoNo,
                PoRelNo = po.PoRelNo,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST",
                Lines = new List<QaCaseLine>(1) { line }
            };
            QaAuditEvent audit = new QaAuditEvent
            {
                Case = qa,
                EventType = "APPROVED",
                AtUtc = DateTime.UtcNow,
                ByUser = "TEST",
                Payload = "Original inspection approval"
            };
            QaReceiptGrant grant = new QaReceiptGrant
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CaseLine = line,
                DeliveryInstanceId = deliveryId,
                LineKey = 1,
                PoNo = po.PoNo,
                PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo,
                ItemCode = "A100",
                Uom = "EA",
                AcceptedQty = 10m,
                Status = "OPEN",
                ApprovedAtUtc = DateTime.UtcNow
            };
            grant.Allocations.Add(new QaReceiptAllocation
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = first.BatchNo,
                BatchDetailId = firstDetail.Id,
                DocumentRevision = firstDetail.DocumentRevision,
                Qty = 4m,
                Status = "POSTED",
                PostedAtUtc = DateTime.UtcNow
            });
            grant.Allocations.Add(new QaReceiptAllocation
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = second.BatchNo,
                BatchDetailId = secondDetail.Id,
                DocumentRevision = secondDetail.DocumentRevision,
                Qty = 6m,
                Status = "POSTED",
                PostedAtUtc = DateTime.UtcNow
            });
            qa.Grants.Add(grant);
            db2.QaCases.Add(qa);
            db2.QaAuditEvents.Add(audit);
            await db2.SaveChangesAsync();
            originalAuditId = audit.Uid;
        }
        IvGoodsReceiptOperationResult rollback = await receipt.RollbackAsync([second.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using AppDbContext verify = await _factory.CreateDbContextAsync();
        List<QaReceiptAllocation> allocations = await verify.QaReceiptAllocations.OrderBy((QaReceiptAllocation x) => x.BatchNo).ToListAsync();
        Assert.Equal(2, allocations.Count);
        QaReceiptAllocation preserved = Assert.Single(allocations, (QaReceiptAllocation x) => x.BatchNo == first.BatchNo);
        Assert.Equal<(decimal, string)>((4m, "POSTED"), (preserved.Qty, preserved.Status));
        Assert.Null(preserved.ReversedAtUtc);
        QaReceiptAllocation reversed = Assert.Single(allocations, (QaReceiptAllocation x) => x.BatchNo == second.BatchNo);
        Assert.Equal<(decimal, string)>((6m, "REVERSED"), (reversed.Qty, reversed.Status));
        Assert.NotNull(reversed.ReversedAtUtc);
        List<QaAuditEvent> auditEvents = await verify.QaAuditEvents.OrderBy((QaAuditEvent x) => x.Uid).ToListAsync();
        Assert.Equal(2, auditEvents.Count);
        Assert.Contains(auditEvents, (QaAuditEvent x) => x.Uid == originalAuditId && x.Payload == "Original inspection approval");
        Assert.Single(auditEvents, (QaAuditEvent x) => x.EventType == "REOPENED_FOR_REISSUE");
        Assert.Equal("APPROVED", (await verify.QaCases.SingleAsync()).Status);
        decimal expected = 4m;
        Assert.Equal(expected, (await verify.PoOrderDetails.SingleAsync((PoOrderDetail x) => x.PoNo == po.PoNo)).RecvQty);
        decimal expected2 = 4m;
        Assert.Equal(expected2, (await verify.IvBalLocs.SingleAsync()).StdQty);
        StockCostState state = await verify.StockCostStates.SingleAsync((StockCostState x) => x.ItemCode == "A100");
        Assert.Equal((4m, 40m), (state.OnHandBaseQty, state.InventoryValue));
        Assert.Equal("POSTED", (await verify.IvTrxBatches.SingleAsync((IvTrxBatch x) => x.BatchNo == first.BatchNo)).BatchStatus);
        Assert.Equal("NEW", (await verify.IvTrxBatches.SingleAsync((IvTrxBatch x) => x.BatchNo == second.BatchNo)).BatchStatus);
    }

    [Fact]
    public async Task Cycle_guarded_goods_receipt_rollback_refuses_stale_cycle_after_repost()
    {
        await EnsureActiveStockLedgerAsync();
        await using (AppDbContext db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        }
        (string PoNo, short PoRelNo, short PoLineNo) po = await CreatePoAsync(30m, "MAIN", "A100", 10m);
        IQaReceiptAuthorization qaReceipt = new QaReceiptAuthorizationService();
        IvGoodsReceiptService receipt = CreateGrSut(withLedger: true, null, enableBackdatedReplay: false, null, null, null, qaReceipt);
        IvGoodsReceiptOperationResult draft = await receipt.SaveNewAsync(GrRequest(po, 10m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        Assert.True((await receipt.PostAsync([draft.BatchNo])).Succeeded);
        var cycle1Doc = await receipt.GetAsync(draft.BatchNo);
        Assert.True(cycle1Doc.Succeeded, cycle1Doc.ErrorMessage);
        int firstRevision = cycle1Doc.Document!.DocumentRevision;
        Guid? firstOpId = cycle1Doc.Document.PostingOperationId;
        Assert.NotNull(firstOpId);
        long grantId;
        await using (AppDbContext db2 = await _factory.CreateDbContextAsync())
        {
            IvTrxBatchDetail detail = await db2.IvTrxBatchDetails.SingleAsync((IvTrxBatchDetail x) => x.BatchNo == draft.BatchNo);
            Guid deliveryId = Guid.NewGuid();
            QaCaseLine line = new QaCaseLine
            {
                LineNo = 1,
                ItemCode = "A100",
                Uom = "EA",
                Qty = 10m
            };
            QaCase qa = new QaCase
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CaseNo = "QA-REPOST-CYCLE",
                CaseDate = FixedToday,
                Status = "CLOSED",
                SourceType = "INCOMING_PRE_GRN",
                DeliveryInstanceId = deliveryId,
                PoNo = po.PoNo,
                PoRelNo = po.PoRelNo,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST",
                Lines = new List<QaCaseLine>(1) { line }
            };
            QaReceiptGrant grant = new QaReceiptGrant
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CaseLine = line,
                DeliveryInstanceId = deliveryId,
                LineKey = 1,
                PoNo = po.PoNo,
                PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo,
                ItemCode = "A100",
                Uom = "EA",
                AcceptedQty = 10m,
                Status = "OPEN",
                ApprovedAtUtc = DateTime.UtcNow
            };
            grant.Allocations.Add(new QaReceiptAllocation
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = draft.BatchNo,
                BatchDetailId = detail.Id,
                DocumentRevision = firstRevision,
                Qty = 10m,
                Status = "POSTED",
                PostedAtUtc = DateTime.UtcNow
            });
            qa.Grants.Add(grant);
            db2.QaCases.Add(qa);
            await db2.SaveChangesAsync();
            grantId = grant.Uid;
        }
        Assert.True((await receipt.RollbackAsync([new IvGoodsReceiptRollbackTarget(draft.BatchNo, firstRevision, firstOpId)])).Succeeded);
        Assert.True((await receipt.PostAsync([draft.BatchNo])).Succeeded);
        var cycle2Doc = await receipt.GetAsync(draft.BatchNo);
        Assert.True(cycle2Doc.Succeeded, cycle2Doc.ErrorMessage);
        int repostRevision = cycle2Doc.Document!.DocumentRevision;
        Assert.True(repostRevision > firstRevision);
        await using (AppDbContext db3 = await _factory.CreateDbContextAsync())
        {
            IvTrxBatchDetail detail2 = await db3.IvTrxBatchDetails.SingleAsync((IvTrxBatchDetail x) => x.BatchNo == draft.BatchNo);
            db3.QaReceiptAllocations.Add(new QaReceiptAllocation
            {
                GrantId = grantId,
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = draft.BatchNo,
                BatchDetailId = detail2.Id,
                DocumentRevision = repostRevision,
                Qty = 10m,
                Status = "POSTED",
                PostedAtUtc = DateTime.UtcNow
            });
            await db3.SaveChangesAsync();
        }
        IvGoodsReceiptOperationResult staleCycleRollback = await receipt.RollbackAsync([
            new IvGoodsReceiptRollbackTarget(draft.BatchNo, firstRevision, firstOpId)]);
        Assert.False(staleCycleRollback.Succeeded);
        Assert.Contains("reposted", staleCycleRollback.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        await using (AppDbContext stillPosted = await _factory.CreateDbContextAsync())
        {
            var allocations = await stillPosted.QaReceiptAllocations.OrderBy(x => x.DocumentRevision).ToListAsync();
            Assert.Equal(2, allocations.Count);
            Assert.Equal("REVERSED", allocations[0].Status);
            Assert.Equal("POSTED", allocations[1].Status);
            Assert.Equal(10m, (await stillPosted.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty);
            Assert.Equal(10m, (await stillPosted.IvBalLocs.SingleAsync()).StdQty);
            var state = await stillPosted.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((10m, 100m), (state.OnHandBaseQty, state.InventoryValue));
            var batch = await stillPosted.IvTrxBatches.SingleAsync(x => x.BatchNo == draft.BatchNo);
            Assert.Equal("POSTED", batch.BatchStatus);
            Assert.Equal(1, batch.RollbackCount);
        }

        IvGoodsReceiptOperationResult currentCycleRollback = await receipt.RollbackAsync([
            new IvGoodsReceiptRollbackTarget(draft.BatchNo, repostRevision, cycle2Doc.Document.PostingOperationId)]);
        Assert.True(currentCycleRollback.Succeeded, currentCycleRollback.ErrorMessage);
        await using AppDbContext verify = await _factory.CreateDbContextAsync();
        var afterAll = await verify.QaReceiptAllocations.OrderBy(x => x.DocumentRevision).ToListAsync();
        Assert.Equal(2, afterAll.Count);
        Assert.All(afterAll, x => Assert.Equal("REVERSED", x.Status));
        Assert.Equal(0m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty);
        Assert.Equal(0m, (await verify.IvBalLocs.SingleAsync()).StdQty);
        StockCostState finalState = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
        Assert.Equal((0m, 0m), (finalState.OnHandBaseQty, finalState.InventoryValue));
        IvTrxBatch finalBatch = await verify.IvTrxBatches.SingleAsync(x => x.BatchNo == draft.BatchNo);
        Assert.Equal("NEW", finalBatch.BatchStatus);
        Assert.Equal(2, finalBatch.RollbackCount);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task Partial_goods_receipts_with_fractional_pack_size_accumulate_expected_base_rounding_difference()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.MsUoms.AddRange(
                new MsUom { CompanyCode = "DEMO", UomCode = "DRUM", IsActive = true },
                new MsUom { CompanyCode = "DEMO", UomCode = "TON", IsActive = true });
            db.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = "DEMO",
                ICode = "CHEM1",
                IDesc = "Chemical Drum",
                IClassCode = "RAW",
                StdUom = "TON",
                PurUom = "DRUM",
                PurStdPackSize = 0.3333m,
                PurchasePrice = 100m,
                PurchaseTaxGroup = "SR",
                StockControl = true,
                LotControl = false,
                IsActive = true,
                DefWarehouse = "MAIN"
            });
            db.PoVendorByItems.Add(new PoVendorByItem
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                Vendor = "SUP01",
                ICode = "CHEM1",
                PurUom = "DRUM",
                UnitPrice = 100m,
                Tolerance = 0m,
                OrdLevel = 0m,
                Status = "A",
                RowVersion = Guid.NewGuid().ToByteArray()
            });
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "CHEM1", 0m, 0m);
            await db.SaveChangesAsync();
        }

        var poSut = CreatePoSut();
        var poSave = await poSut.SaveNewAsync(new PoOrderSaveRequest
        {
            PoDate = FixedToday,
            VendCode = "SUP01",
            VendName = "Alpha Supplier",
            CurCode = "MYR",
            Lines =
            [
                new PoOrderLineDto
                {
                    ICode = "CHEM1",
                    PoPurQty = 1m,
                    PoQty = 0.3333m,
                    PoUnitPrice = 100m,
                    PurchaseUom = "DRUM",
                    StdUom = "TON",
                    PackSz = 0.3333m,
                    CurCode = "MYR",
                    TaxGroup = "SR",
                    ToWarehouse = "MAIN"
                }
            ]
        });
        Assert.True(poSave.Succeeded, poSave.ErrorMessage);
        var po = (PoNo: poSave.PoNo!, poSave.Document!.PoRelNo, poSave.Document.Lines[0].Line);

        var receipt = CreateGrSut(withLedger: true);
        var firstDraft = await receipt.SaveNewAsync(GrRequest(po, 0.5m));
        Assert.True(firstDraft.Succeeded, firstDraft.ErrorMessage);
        var firstPost = await receipt.PostAsync([firstDraft.BatchNo]);
        Assert.True(firstPost.Succeeded, firstPost.ErrorMessage);

        var secondDraft = await receipt.SaveNewAsync(GrRequest(po, 0.5m));
        Assert.True(secondDraft.Succeeded, secondDraft.ErrorMessage);
        var secondPost = await receipt.PostAsync([secondDraft.BatchNo]);
        Assert.True(secondPost.Succeeded, secondPost.ErrorMessage);

        await using var verify = await _factory.CreateDbContextAsync();
        var poLine = await verify.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo && x.Line == po.Line);
        var bal = await verify.IvBalLocs.SingleAsync(x => x.ICode == "CHEM1");
        var details = await verify.IvTrxBatchDetails
            .Where(x => x.ICode == "CHEM1")
            .OrderBy(x => x.BatchNo)
            .ToListAsync();

        // Each 0.5 DRUM partial rounds to 0.1667 TON; two partials total 0.3334 TON vs aggregate 0.3333 TON (+0.0001).
        Assert.Equal(2, details.Count);
        Assert.All(details, d =>
        {
            Assert.Equal(0.5m, d.ToPurQty);
            Assert.Equal(0.1667m, d.ToStdQty);
        });
        Assert.Equal(1.0m, poLine.RecvQty);
        Assert.Equal(0m, poLine.BalanceQty);
        Assert.Equal(0.3334m, bal.StdQty);
        var aggregateBase = PoOrderCalc.ComputeStdQty(details.Sum(d => d.ToPurQty ?? 0m), poLine.PackSz);
        Assert.Equal(0.3333m, aggregateBase);
        Assert.Equal(0.0001m, IvQty.Round(bal.StdQty - aggregateBase));

        // A genuine 0.0001 DRUM overclaim beyond the PO line is rejected.
        var overclaim = await receipt.SaveNewAsync(GrRequest(po, 0.0001m));
        Assert.False(overclaim.Succeeded);
    }

    [Fact]
    public async Task Backdated_mr_replay_preserves_existing_goods_receipt_qa_allocation_and_audit_under_policy_drift()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        }

        var day1 = new DateTime(2026, 10, 1);
        var day2 = new DateTime(2026, 10, 2);
        var po = await CreatePoAsync(qty: 10m, warehouse: "MAIN", iCode: "A100", unitPrice: 12m);
        var grSut = CreateGrSut(withLedger: true, postingToday: day2, enableBackdatedReplay: true, qaReceipt: new QaReceiptAuthorizationService());
        var grBatchNo = await PostGrAsync(grSut, po, day2, 6m);

        long grantId;
        int auditCountBefore;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var grDetail = await db.IvTrxBatchDetails.SingleAsync(x => x.BatchNo == grBatchNo);
            var qaCase = new QaCase
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CaseNo = "QC-REPLAY-DRIFT",
                CaseDate = day2,
                Status = QaCaseStatuses.Approved,
                SourceType = QaSourceTypes.IncomingPreGrn,
                PoNo = po.PoNo,
                PoRelNo = po.PoRelNo,
                DeliveryInstanceId = Guid.NewGuid(),
                EligibilityNote = QaEligibilityNotes.IncomingPreGrn,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "tester"
            };
            var qaLine = new QaCaseLine
            {
                Case = qaCase,
                LineNo = 1,
                ItemCode = "A100",
                Uom = "EA",
                Qty = 6m,
                PoNo = po.PoNo,
                PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo
            };
            qaCase.Lines.Add(qaLine);
            qaCase.AuditEvents.Add(new QaAuditEvent
            {
                Case = qaCase,
                EventType = QaAuditEvents.Approved,
                AtUtc = DateTime.UtcNow,
                ByUser = "approver",
                Payload = "Approved before policy drift"
            });
            var grant = new QaReceiptGrant
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                Case = qaCase,
                CaseLine = qaLine,
                DeliveryInstanceId = qaCase.DeliveryInstanceId.Value,
                LineKey = 1,
                PoNo = po.PoNo,
                PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo,
                ItemCode = "A100",
                Uom = "EA",
                AcceptedQty = 6m,
                Status = QaReceiptGrantStatuses.Open,
                ApprovedAtUtc = DateTime.UtcNow
            };
            grant.Allocations.Add(new QaReceiptAllocation
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                Qty = 6m,
                Status = QaReceiptAllocationStatuses.Posted,
                BatchNo = grBatchNo,
                BatchDetailId = grDetail.Id,
                DocumentRevision = grDetail.DocumentRevision,
                PostedAtUtc = DateTime.UtcNow
            });
            qaCase.Grants.Add(grant);
            db.QaCases.Add(qaCase);

            // Policy drift: enable IncomingInspectionEnabled AFTER the historical GRN was posted.
            db.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = "DEMO",
                Version = 1,
                Enabled = true,
                IncomingInspectionEnabled = true,
                IsPublished = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "admin"
            });
            await db.SaveChangesAsync();
            grantId = grant.Uid;
            auditCountBefore = await db.QaAuditEvents.CountAsync();
        }

        // Now create and post a backdated MR on Day 1 that replays the Day 2 GRN's WAC valuation tail.
        var mrService = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, day2, enableBackdatedReplay: true);
        var mrDraft = await mrService.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day1,
            RefNo = "MR-BACKDATED",
            Lines =
            [
                new IvMiscReceiptLineRequest
                {
                    ICode = "A100",
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    Quantity = 10m,
                    UnitPrice = 10m,
                    PriceConfirmed = true,
                    Uom = "EA",
                    IClassCode = "RAW",
                    IStatus = IvItemStatuses.Active,
                    Reason = "ADJ"
                }
            ]
        });
        Assert.True(mrDraft.Succeeded, mrDraft.ErrorMessage);

        var postingService = InventoryLedgerTestFixture.CreateInventoryPosting(
            _factory,
            enableBackdatedReplay: true,
            qaReceipt: new QaReceiptAuthorizationService());
        var mrPost = await postingService.PostAsync(IvTrxTypes.MiscellaneousReceipt, [mrDraft.BatchNo]);
        Assert.True(mrPost.Succeeded, mrPost.ErrorMessage);

        await using var after = await _factory.CreateDbContextAsync();
        var state = await after.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
        Assert.Equal((16m, 172m), (state.OnHandBaseQty, state.InventoryValue));
        var alloc = Assert.Single(await after.QaReceiptAllocations.Where(x => x.GrantId == grantId).ToListAsync());
        Assert.Equal(QaReceiptAllocationStatuses.Posted, alloc.Status);
        Assert.Equal(6m, alloc.Qty);
        Assert.Equal(auditCountBefore, await after.QaAuditEvents.CountAsync());
    }

    [Fact]
    public async Task Goods_receipt_can_post_lines_from_two_purchase_orders()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        }
        var firstPo = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        var secondPo = await CreatePoAsync(qty: 10m, unitPrice: 15m);
        var receipt = CreateGrSut(withLedger: true);
        var saved = await receipt.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            RefNo = "DELIVERY-1",
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = firstPo.PoNo, PoRelNo = firstPo.PoRelNo, PoLineNo = firstPo.PoLineNo,
                    ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 4m
                },
                new IvGoodsReceiptLineRequest
                {
                    PoNo = secondPo.PoNo, PoRelNo = secondPo.PoRelNo, PoLineNo = secondPo.PoLineNo,
                    ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 5m
                }
            ]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await receipt.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(4m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == firstPo.PoNo)).RecvQty);
        Assert.Equal(5m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == secondPo.PoNo)).RecvQty);
        Assert.Equal(9m, await verify.IvBalLocs.SumAsync(x => x.StdQty));
        var cost = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
        Assert.Equal((9m, 115m), (cost.OnHandBaseQty, cost.InventoryValue));
    }

    [Theory]
    [InlineData("rate", StockCostMethods.MovingAverage, 200)]
    [InlineData("inactive", StockCostMethods.MovingAverage, 200)]
    [InlineData("deleted", StockCostMethods.MovingAverage, 200)]
    [InlineData("base", StockCostMethods.MovingAverage, 200)]
    [InlineData("rate", StockCostMethods.Standard, 40)]
    [InlineData("rate", StockCostMethods.Fifo, 200)]
    public async Task Current_goods_receipt_refuses_changed_approved_exchange_rate_until_refreshed(
        string change, string method, decimal expectedValue)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (method == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 10m, method);
            }
            else
            {
                if (method == StockCostMethods.Fifo) await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m, method);
            }
            db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "USD", IsActive = true });
            db.SaCurrRates.Add(new SaCurrRate
            {
                CurrCode = "USD", StartDate = FixedToday.AddDays(-1), EndDate = FixedToday.AddDays(1),
                HomeCurPerUnit = 4d, Status = true
            });
            await db.SaveChangesAsync();
        }
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m, currency: "USD");
        var receipt = CreateGrSut(withLedger: true);
        var draft = await receipt.SaveNewAsync(GrRequest(po, 4m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var rate = await db.SaCurrRates.SingleAsync(x => x.CurrCode == "USD");
            if (change == "rate") rate.HomeCurPerUnit = 5d;
            else if (change == "inactive") rate.Status = false;
            else if (change == "deleted") db.SaCurrRates.Remove(rate);
            else (await db.Companies.SingleAsync(x => x.CompanyCode == "DEMO")).CurrencyCode = "USD";
            await db.SaveChangesAsync();
        }
        var rejected = await receipt.PostAsync([draft.BatchNo]);
        Assert.False(rejected.Succeeded, "A receipt must not post an out-of-date exchange rate.");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((0m, 0m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Empty(await db.IvTrxHistories.Where(x => x.BatchNo == draft.BatchNo).ToListAsync());
            (await db.Companies.SingleAsync(x => x.CompanyCode == "DEMO")).CurrencyCode = "MYR";
            var rate = await db.SaCurrRates.SingleOrDefaultAsync(x => x.CurrCode == "USD");
            if (rate is null)
                db.SaCurrRates.Add(new SaCurrRate { CurrCode = "USD", StartDate = FixedToday.AddDays(-1),
                    EndDate = FixedToday.AddDays(1), HomeCurPerUnit = 5d, Status = true });
            else { rate.HomeCurPerUnit = 5d; rate.Status = true; }
            await db.SaveChangesAsync();
        }
        var refreshed = await receipt.UpdateAsync(draft.BatchNo, GrRequest(po, 4m));
        Assert.True(refreshed.Succeeded, refreshed.ErrorMessage);
        var posted = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((4m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(x => x.ItemCode == "A100").ToListAsync();
                Assert.Equal((4m, expectedValue), (layers.Sum(x => x.RemainingQty), layers.Sum(x => x.RemainingValue)));
            }
            (await db.SaCurrRates.SingleAsync(x => x.CurrCode == "USD")).HomeCurPerUnit = 6d;
            await db.SaveChangesAsync();
        }
        Assert.True((await receipt.PostAsync([draft.BatchNo])).Succeeded);
        Assert.True((await receipt.RollbackAsync([draft.BatchNo])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((0m, 0m), (state.OnHandBaseQty, state.InventoryValue));
        }
        Assert.False((await receipt.PostAsync([draft.BatchNo])).Succeeded);
    }

    [Fact]
    public async Task Current_goods_receipt_accepts_fractional_po_unit_cost()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        var request = TwoLineReceiptReferenceOrder();
        request.Lines[1].PoPurQty = 3m;
        request.Lines[1].PoQty = 3m;
        request.Lines[1].ItemDiscount = 1m;
        request.Lines[1].DiscountType = "AMOUNT";
        var order = await CreatePoSut().SaveNewAsync(request);
        Assert.True(order.Succeeded, order.ErrorMessage);
        var receipt = CreateGrSut(withLedger: true);
        var draft = await receipt.SaveNewAsync(GrRequest((order.PoNo!, order.Document!.PoRelNo, 2), 1m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(9.666667m, (await verify.IvTrxBatchDetails.SingleAsync(x => x.BatchNo == draft.BatchNo)).CostPrice);
        var state = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
        Assert.Equal((1m, 9.666667m), (state.OnHandBaseQty, state.InventoryValue));
    }

    [Fact]
    public async Task Posted_goods_receipt_retry_survives_later_po_price_change()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        var orders = CreatePoSut();
        var order = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        Assert.True(order.Succeeded, order.ErrorMessage);
        var receipt = CreateGrSut(withLedger: true);
        var draft = await receipt.SaveNewAsync(GrRequest((order.PoNo!, order.Document!.PoRelNo, 2), 4m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        Assert.True((await receipt.PostAsync([draft.BatchNo])).Succeeded);
        var current = (await orders.GetAsync(order.PoNo!)).Document!;
        current.Lines.Single(x => x.Line == 2).PoUnitPrice = 20m;
        var edited = await orders.UpdateAsync(order.PoNo!, new PoOrderSaveRequest
        {
            PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR",
            RowVersion = current.RowVersion, Lines = current.Lines
        });
        Assert.True(edited.Succeeded, edited.ErrorMessage);
        var retry = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(retry.Succeeded, retry.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        var state = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
        Assert.Equal((4m, 40m), (state.OnHandBaseQty, state.InventoryValue));
        Assert.Equal(1, (await verify.IvTrxBatches.SingleAsync(x => x.BatchNo == draft.BatchNo)).PostedCount);
    }

    [Theory]
    [InlineData("price", 80, StockCostMethods.MovingAverage)]
    [InlineData("discount", 36, StockCostMethods.MovingAverage)]
    [InlineData("currency", 160, StockCostMethods.MovingAverage)]
    [InlineData("price", 40, StockCostMethods.Standard)]
    [InlineData("price", 80, StockCostMethods.Fifo)]
    public async Task Current_goods_receipt_refuses_changed_po_cost_until_draft_is_refreshed(string change, decimal expectedValue, string method)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (method == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 10m, method);
            }
            else
            {
                if (method == StockCostMethods.Fifo) await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m, method);
            }
            db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "USD", IsActive = true });
            db.SaCurrRates.Add(new SaCurrRate
            {
                CurrCode = "USD", StartDate = FixedToday.AddDays(-1), EndDate = FixedToday.AddDays(1),
                HomeCurPerUnit = 4d, Status = true
            });
            await db.SaveChangesAsync();
        }
        var orders = CreatePoSut();
        var order = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        Assert.True(order.Succeeded, order.ErrorMessage);
        var poKey = (order.PoNo!, order.Document!.PoRelNo, (short)2);
        var receipt = CreateGrSut(withLedger: true);
        var draft = await receipt.SaveNewAsync(GrRequest(poKey, 4m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        var current = (await orders.GetAsync(order.PoNo!)).Document!;
        var changed = current.Lines.Single(x => x.Line == 2);
        if (change == "price") changed.PoUnitPrice = 20m;
        else if (change == "discount") { changed.ItemDiscount = 10m; changed.DiscountType = "%"; }
        else changed.CurCode = "USD";
        var edited = await orders.UpdateAsync(order.PoNo!, new PoOrderSaveRequest
        {
            PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR",
            RowVersion = current.RowVersion, Lines = current.Lines
        });
        Assert.True(edited.Succeeded, edited.ErrorMessage);

        var rejected = await receipt.PostAsync([draft.BatchNo]);
        Assert.False(rejected.Succeeded, "A changed PO cost must not silently post the old receipt valuation.");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == order.PoNo && x.Line == 2)).RecvQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((0m, 0m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Empty(await db.IvTrxHistories.Where(x => x.BatchNo == draft.BatchNo).ToListAsync());
        }

        var refreshed = await receipt.UpdateAsync(draft.BatchNo, GrRequest(poKey, 4m));
        Assert.True(refreshed.Succeeded, refreshed.ErrorMessage);
        var posted = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((4m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(x => x.ItemCode == "A100").ToListAsync();
                Assert.Equal((4m, expectedValue), (layers.Sum(x => x.RemainingQty), layers.Sum(x => x.RemainingValue)));
            }
        }
        Assert.True((await receipt.RollbackAsync([draft.BatchNo])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((0m, 0m), (state.OnHandBaseQty, state.InventoryValue));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(x => x.ItemCode == "A100").ToListAsync();
                Assert.Equal((0m, 0m), (layers.Sum(x => x.RemainingQty), layers.Sum(x => x.RemainingValue)));
            }
        }
        Assert.True((await receipt.PostAsync([draft.BatchNo])).Succeeded);
        await using var final = await _factory.CreateDbContextAsync();
        var finalState = await final.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
        Assert.Equal((4m, expectedValue), (finalState.OnHandBaseQty, finalState.InventoryValue));
    }

    [Theory]
    [InlineData("delete-line")]
    [InlineData("change-pack")]
    [InlineData("delete-order")]
    public async Task Purchase_order_refuses_identity_change_with_draft_goods_receipt(string action)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        var orders = CreatePoSut();
        var order = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        Assert.True(order.Succeeded, order.ErrorMessage);
        var receipt = CreateGrSut(withLedger: true);
        var draft = await receipt.SaveNewAsync(GrRequest((order.PoNo!, order.Document!.PoRelNo, 2), 4m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var current = (await orders.GetAsync(order.PoNo!)).Document!;
        PoOrderOperationResult attempted;
        if (action == "delete-order")
        {
            attempted = await orders.DeleteAsync(new PoOrderKeyedRequest
            {
                PoNo = current.PoNo, PoRelNo = current.PoRelNo, RowVersion = current.RowVersion
            });
        }
        else
        {
            if (action == "change-pack") current.Lines[1].PackSz = 2m;
            attempted = await orders.UpdateAsync(order.PoNo!, new PoOrderSaveRequest
            {
                PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR",
                RowVersion = current.RowVersion,
                Lines = action == "delete-line" ? [current.Lines[0]] : current.Lines
            });
        }
        Assert.False(attempted.Succeeded, "A draft receipt must protect its PO line identity and conversion.");
        Assert.Contains("receipt", attempted.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.PoOrderDetails.SingleAsync(d => d.PoNo == order.PoNo && d.Line == 2);
            Assert.Equal((1m, 0m), (line.PackSz, line.RecvQty));
            var detail = await db.IvTrxBatchDetails.SingleAsync(d => d.BatchNo == draft.BatchNo);
            Assert.Equal(((short?)2, (decimal?)4m), (detail.PoLineNo, detail.ToStdQty));
        }
        var posted = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        var state = await verify.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
        Assert.Equal((4m, 40m), (state.OnHandBaseQty, state.InventoryValue));
        Assert.Equal(4m, (await verify.PoOrderDetails.SingleAsync(d => d.PoNo == order.PoNo && d.Line == 2)).RecvQty);
    }

    [Fact]
    public async Task Purchase_order_does_not_reuse_goods_receipt_history_line()
    {
        var orders = CreatePoSut();
        var order = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        Assert.True(order.Succeeded, order.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // Simulate a legacy orphan left by an earlier edit; only this isolated fixture is changed.
            var removed = await db.PoOrderDetails.SingleAsync(d => d.PoNo == order.PoNo && d.Line == 2);
            db.PoOrderDetails.Remove(removed);
            db.IvTrxHistories.Add(new IvTrxHistory
            {
                CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = 980001, TrxLineNo = 1,
                TrxDtTime = FixedToday, TrxType = IvTrxTypes.GoodsReceive, BatchStatus = IvBatchStatuses.Posted,
                ICode = "A100", PoNo = order.PoNo, PoRelNo = order.Document!.PoRelNo, PoLineNo = 2
            });
            await db.SaveChangesAsync();
        }
        var current = (await orders.GetAsync(order.PoNo!)).Document!;
        var added = TwoLineReceiptReferenceOrder().Lines[1];
        var edit = await orders.UpdateAsync(order.PoNo!, new PoOrderSaveRequest
        {
            PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR",
            RowVersion = current.RowVersion, Lines = [current.Lines[0], added]
        });
        Assert.True(edit.Succeeded, edit.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        var lines = await verify.PoOrderDetails.Where(d => d.PoNo == order.PoNo).OrderBy(d => d.Line).ToArrayAsync();
        Assert.Equal(new short[] { 1, 3 }, lines.Select(d => d.Line).ToArray());
        Assert.Equal((short?)2, (await verify.IvTrxHistories.SingleAsync()).PoLineNo);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Purchase_order_refuses_ambiguous_receipt_history_reference(bool missingRevision)
    {
        var orders = CreatePoSut();
        var order = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        Assert.True(order.Succeeded, order.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvTrxHistories.Add(new IvTrxHistory
            {
                CompanyCode = "DEMO", BranchCode = "HQ", BatchNo = 980002, TrxLineNo = 1,
                TrxDtTime = FixedToday, TrxType = IvTrxTypes.GoodsReceive, BatchStatus = IvBatchStatuses.Posted,
                ICode = "A100", PoNo = order.PoNo, PoRelNo = missingRevision ? null : order.Document!.PoRelNo,
                PoLineNo = missingRevision ? (short)2 : null
            });
            await db.SaveChangesAsync();
        }
        var current = (await orders.GetAsync(order.PoNo!)).Document!;
        var edit = await orders.UpdateAsync(order.PoNo!, new PoOrderSaveRequest
        {
            PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR",
            RowVersion = current.RowVersion, Lines = [current.Lines[0]]
        });
        Assert.False(edit.Succeeded);
        Assert.Contains("incomplete", edit.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(2, await verify.PoOrderDetails.CountAsync(x => x.PoNo == order.PoNo));
    }

    [Fact]
    public async Task Removing_true_draft_receipt_allows_po_line_removal()
    {
        var orders = CreatePoSut();
        var order = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        Assert.True(order.Succeeded, order.ErrorMessage);
        var receipts = CreateGrSut();
        var draft = await receipts.SaveNewAsync(GrRequest((order.PoNo!, order.Document!.PoRelNo, 2), 4m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var deleted = await receipts.DeleteAsync([draft.BatchNo]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        var current = (await orders.GetAsync(order.PoNo!)).Document!;
        var edit = await orders.UpdateAsync(order.PoNo!, new PoOrderSaveRequest
        {
            PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR",
            RowVersion = current.RowVersion, Lines = [current.Lines[0]]
        });
        Assert.True(edit.Succeeded, edit.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.PoOrderDetails.CountAsync(x => x.PoNo == order.PoNo));
        Assert.False(await verify.IvTrxBatchDetails.AnyAsync(x => x.BatchNo == draft.BatchNo));
    }

    [Fact]
    public async Task Non_stock_goods_receipt_draft_protects_po_line()
    {
        var orders = CreatePoSut();
        var order = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        Assert.True(order.Succeeded, order.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync(x => x.PoNo == order.PoNo)).OneTime = true;
            foreach (var line in await db.PoOrderDetails.Where(x => x.PoNo == order.PoNo).ToListAsync())
                line.OneTime = true;
            await db.SaveChangesAsync();
        }
        var receipt = CreateGrSut(withLedger: false);
        var request = GrRequest((order.PoNo!, order.Document!.PoRelNo, 2), 4m);
        request.TrxType = IvTrxTypes.NonStockGoodsReceive;
        var draft = await receipt.SaveNewAsync(request);
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var current = (await orders.GetAsync(order.PoNo!)).Document!;
        var edit = await orders.UpdateAsync(order.PoNo!, new PoOrderSaveRequest
        {
            PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR", OneTime = true,
            RowVersion = current.RowVersion, Lines = [current.Lines[0]]
        });
        Assert.False(edit.Succeeded);
        Assert.Contains("receipt", edit.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var posted = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(4m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == order.PoNo && x.Line == 2)).RecvQty);
    }

    private static PoOrderSaveRequest TwoLineReceiptReferenceOrder() => new()
    {
        PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR",
        Lines =
        [
            new PoOrderLineDto { ICode = "A100", PoPurQty = 10m, PoQty = 10m, PoUnitPrice = 20m,
                PurchaseUom = "EA", StdUom = "EA", PackSz = 1m, CurCode = "MYR", TaxGroup = "SR", ToWarehouse = "MAIN" },
            new PoOrderLineDto { ICode = "A100", PoPurQty = 10m, PoQty = 10m, PoUnitPrice = 10m,
                PurchaseUom = "EA", StdUom = "EA", PackSz = 1m, CurCode = "MYR", TaxGroup = "SR", ToWarehouse = "MAIN" }
        ]
    };

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Rolled_back_goods_receipt_keeps_po_line_identity_and_cost_reconciled(string method)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (method == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            else if (method == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 10m, method);
            }
            else
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        }
        var orders = CreatePoSut();
        var order = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        Assert.True(order.Succeeded, order.ErrorMessage);
        var receipt = CreateGrSut(withLedger: true);
        var draft = await receipt.SaveNewAsync(GrRequest((order.PoNo!, order.Document!.PoRelNo, 2), 4m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var rollback = await receipt.RollbackAsync([draft.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);

        var current = (await orders.GetAsync(order.PoNo!)).Document!;
        var remove = await orders.UpdateAsync(order.PoNo!, new PoOrderSaveRequest
        {
            PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR",
            RowVersion = current.RowVersion, Lines = [current.Lines[0]]
        });
        Assert.False(remove.Succeeded);
        Assert.Contains("receipt", remove.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.PoOrderDetails.SingleAsync(x => x.PoNo == order.PoNo && x.Line == 2);
            Assert.Equal(0m, line.RecvQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((0m, 0m), (state.OnHandBaseQty, state.InventoryValue));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(x => x.ItemCode == "A100").ToListAsync();
                Assert.Equal((0m, 0m), (layers.Sum(x => x.RemainingQty), layers.Sum(x => x.RemainingValue)));
            }
        }
        var repost = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await using var verify = await _factory.CreateDbContextAsync();
        var finalState = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
        Assert.Equal((4m, 40m), (finalState.OnHandBaseQty, finalState.InventoryValue));
        Assert.Equal(4m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == order.PoNo && x.Line == 2)).RecvQty);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_goods_receipt_drafts_serialize_with_po_identity_edits_and_failure()
    {
        var gate = new ReceiptDraftSaveGate();
        await PreparePurchaseReplaySqlFixtureAsync(saveFailure: gate);
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        var orders = CreatePoSut();
        var receipts = CreateGrSut(withLedger: true);

        async Task RaceAsync(bool updateDraft)
        {
            var order = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
            Assert.True(order.Succeeded, order.ErrorMessage);
            IvGoodsReceiptOperationResult? initial = null;
            if (updateDraft)
            {
                initial = await receipts.SaveNewAsync(GrRequest((order.PoNo!, order.Document!.PoRelNo, 1), 4m));
                Assert.True(initial.Succeeded, initial.ErrorMessage);
            }
            var current = (await orders.GetAsync(order.PoNo!)).Document!;
            gate.ArmPause();
            var request = GrRequest((order.PoNo!, order.Document!.PoRelNo, 2), 4m);
            var receiptTask = updateDraft ? receipts.UpdateAsync(initial!.BatchNo, request) : receipts.SaveNewAsync(request);
            Task<PoOrderOperationResult>? editTask = null;
            bool editWaited = false;
            try
            {
                await gate.Reached.WaitAsync(TimeSpan.FromSeconds(25));
                editTask = orders.UpdateAsync(order.PoNo!, new PoOrderSaveRequest
                {
                    PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR",
                    RowVersion = current.RowVersion, Lines = [current.Lines[0]]
                });
                editWaited = await Task.WhenAny(editTask, Task.Delay(TimeSpan.FromSeconds(3))) != editTask;
            }
            finally { gate.Release(); }
            var saved = await receiptTask.WaitAsync(TimeSpan.FromSeconds(30));
            var edit = await editTask!.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(editWaited, "The PO edit must wait for the receipt draft's PO lock.");
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            Assert.False(edit.Succeeded);
            Assert.Contains("receipt", edit.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            var post = await receipts.PostAsync([saved.BatchNo]);
            Assert.True(post.Succeeded, post.ErrorMessage);
            await using var verify = await _factory.CreateDbContextAsync();
            Assert.Equal(4m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == order.PoNo && x.Line == 2)).RecvQty);
            Assert.Equal((short?)2, (await verify.IvTrxBatchDetails.SingleAsync(x => x.BatchNo == saved.BatchNo)).PoLineNo);
        }

        await RaceAsync(updateDraft: false);
        await RaceAsync(updateDraft: true);
        var last = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        Assert.True(last.Succeeded, last.ErrorMessage);
        var failedRequest = GrRequest((last.PoNo!, last.Document!.PoRelNo, 2), 4m);
        gate.ArmFailure();
        await Assert.ThrowsAsync<InvalidOperationException>(() => receipts.SaveNewAsync(failedRequest));
        Assert.True(gate.FailureTriggered);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.False(await db.IvTrxBatchDetails.AnyAsync(x => x.PoNo == last.PoNo));
        var retry = await receipts.SaveNewAsync(failedRequest);
        Assert.True(retry.Succeeded, retry.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        var state = await final.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
        Assert.Equal((8m, 80m), (state.OnHandBaseQty, state.InventoryValue));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_goods_receipt_drafts_serialize_with_period_close()
    {
        var barrier = new CloseReconciliationBarrier();
        var failure = new FailReceiptInsertInterceptor();
        await PreparePurchaseReplaySqlFixtureAsync(saveFailure: failure, commandInterceptor: barrier);
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);

        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        var receipts = CreateGrSut(withLedger: true);
        await PostGrAsync(receipts, po, new DateTime(2026, 9, 5), 2m);
        var future = await receipts.SaveNewAsync(GrRequest(po, 2m, trxDate: new DateTime(2026, 10, 5)));
        Assert.True(future.Succeeded, future.ErrorMessage);

        var close = CreatePeriodCloseService(CloseToday);
        barrier.Arm();
        var closeTask = close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Task<IvGoodsReceiptOperationResult>? createTask = null;
        Task<IvGoodsReceiptOperationResult>? updateTask = null;
        var bothWaited = false;
        try
        {
            // Reached after close has checked for NEW batches while holding its branch lock.
            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(30));
            createTask = receipts.SaveNewAsync(GrRequest(po, 2m, trxDate: new DateTime(2026, 9, 6)));
            updateTask = receipts.UpdateAsync(future.BatchNo, GrRequest(po, 2m, trxDate: new DateTime(2026, 9, 7)));
            await Task.Delay(1000);
            bothWaited = !createTask.IsCompleted && !updateTask.IsCompleted;
            if (bothWaited)
            {
                // Waiting requests must not hold the PO row, the receipt row, or the branch batch number.
                await using var probe = await _factory.CreateDbContextAsync();
                await using var probeTx = await probe.Database.BeginTransactionAsync();
                await probe.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT [PoNo] FROM dbo.[PoOrder] WITH (UPDLOCK, ROWLOCK, NOWAIT) WHERE [CompanyCode] = N'DEMO' AND [BranchCode] = N'HQ' AND [PoNo] = {po.PoNo}");
                await probe.Database.ExecuteSqlRawAsync(
                    "SELECT [LastNo] FROM dbo.[MsRunningNo] WITH (UPDLOCK, ROWLOCK, NOWAIT) WHERE [CompanyCode] = N'DEMO' AND [DocKey] = N'IV_BATCH'");
                await probe.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT [BatchNo] FROM dbo.[IvTrxBatch] WITH (UPDLOCK, ROWLOCK, NOWAIT) WHERE [CompanyCode] = N'DEMO' AND [BranchCode] = N'HQ' AND [BatchNo] = {future.BatchNo}");
                await probeTx.RollbackAsync();
            }
        }
        finally
        {
            barrier.Release();
        }

        var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(30));
        var created = await createTask!.WaitAsync(TimeSpan.FromSeconds(30));
        var updated = await updateTask!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var stranded = await db.IvTrxBatches.AsNoTracking()
                .Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ"
                    && x.BatchStatus == IvBatchStatuses.New && x.TrxDtTime >= SepFrom && x.TrxDtTime < SepTo.AddDays(1))
                .Select(x => x.BatchNo).ToArrayAsync();
            Assert.True(stranded.Length == 0, $"Close committed with NEW batches dated in the closed period: {string.Join(", ", stranded)}.");
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((2m, 20m), (state.OnHandBaseQty, state.InventoryValue));
        }
        Assert.True(bothWaited, "Goods receipt create and update must wait for the close transaction's branch lock.");
        Assert.False(created.Succeeded);
        Assert.False(updated.Succeeded);
        Assert.Contains("closed", created.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("closed", updated.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await ExerciseGrDraftReopenAsync(close, receipts, po, future.BatchNo, failure);
    }

    [Fact]
    public async Task Goods_receipt_drafts_respect_close_and_reopen_post_rollback_repost()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);

        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        var receipts = CreateGrSut(withLedger: true);
        await PostGrAsync(receipts, po, new DateTime(2026, 9, 5), 2m);
        var future = await receipts.SaveNewAsync(GrRequest(po, 2m, trxDate: new DateTime(2026, 10, 5)));
        Assert.True(future.Succeeded, future.ErrorMessage);

        var close = CreatePeriodCloseService(CloseToday);
        var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(closed.Succeeded, closed.ErrorMessage);
        var created = await receipts.SaveNewAsync(GrRequest(po, 2m, trxDate: new DateTime(2026, 9, 6)));
        var updated = await receipts.UpdateAsync(future.BatchNo, GrRequest(po, 2m, trxDate: new DateTime(2026, 9, 7)));
        Assert.False(created.Succeeded);
        Assert.False(updated.Succeeded);
        Assert.Contains("closed", created.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("closed", updated.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await ExerciseGrDraftReopenAsync(close, receipts, po, future.BatchNo, null);
    }

    private async Task ExerciseGrDraftReopenAsync(
        IvPeriodCloseService close, IvGoodsReceiptService receipts,
        (string PoNo, short PoRelNo, short PoLineNo) po, int futureBatchNo,
        FailReceiptInsertInterceptor? failure)
    {
        var list = await close.ListAsync();
        Assert.True(list.Succeeded, list.ErrorMessage);
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == SepFrom);
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest
        {
            Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Correct receipt drafts"
        });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);

        if (failure is not null)
        {
            int priorNumber;
            int priorBatches;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                priorNumber = await db.MsRunningNos.Where(x => x.CompanyCode == "DEMO" && x.DocKey == RunningNumberKeys.IvBatch)
                    .Select(x => x.LastNo).SingleAsync();
                priorBatches = await db.IvTrxBatches.CountAsync();
            }
            failure.Arm();
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => receipts.SaveNewAsync(GrRequest(po, 2m, trxDate: new DateTime(2026, 9, 6))));
            await using var verifyDb = await _factory.CreateDbContextAsync();
            Assert.Equal(priorNumber, await verifyDb.MsRunningNos.Where(x => x.CompanyCode == "DEMO" && x.DocKey == RunningNumberKeys.IvBatch)
                .Select(x => x.LastNo).SingleAsync());
            Assert.Equal(priorBatches, await verifyDb.IvTrxBatches.CountAsync());
            var state = await verifyDb.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((2m, 20m), (state.OnHandBaseQty, state.InventoryValue));
        }

        var created = await receipts.SaveNewAsync(GrRequest(po, 2m, trxDate: new DateTime(2026, 9, 6)));
        Assert.True(created.Succeeded, created.ErrorMessage);
        // Replay is off: same-day receipts can be reversed and reposted without crossing a later day.
        var updated = await receipts.UpdateAsync(futureBatchNo, GrRequest(po, 2m, trxDate: new DateTime(2026, 9, 6)));
        Assert.True(updated.Succeeded, updated.ErrorMessage);
        foreach (var no in new[] { created.BatchNo, futureBatchNo })
        {
            var posted = await receipts.PostAsync([no]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        foreach (var no in new[] { futureBatchNo, created.BatchNo })
        {
            var rolledBack = await receipts.RollbackAsync([no]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((2m, 20m), (state.OnHandBaseQty, state.InventoryValue));
        }
        foreach (var no in new[] { created.BatchNo, futureBatchNo })
        {
            var reposted = await receipts.PostAsync([no]);
            Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        }
        var reclosed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = SepFrom, PeriodTo = SepTo });
        Assert.True(reclosed.Succeeded, reclosed.ErrorMessage);
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            var state = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((6m, 60m), (state.OnHandBaseQty, state.InventoryValue));
            var snapshot = await verify.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .Where(h => h.PeriodKey == "2026-09").OrderByDescending(h => h.Revision).FirstAsync();
            var line = Assert.Single(snapshot.Lines, l => l.ItemCode == "A100");
            Assert.Equal((6m, 60m), (line.ClosingQty, line.ClosingValue));
        }
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_goods_receipt_edit_cannot_change_po_during_posting()
    {
        var barrier = await PreparePurchaseReplaySqlFixtureAsync();
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        var orders = CreatePoSut();
        var original = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        var other = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        Assert.True(original.Succeeded, original.ErrorMessage);
        Assert.True(other.Succeeded, other.ErrorMessage);
        var receipts = CreateGrSut(withLedger: true);
        var draft = await receipts.SaveNewAsync(GrRequest((original.PoNo!, original.Document!.PoRelNo, 2), 4m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        barrier.Arm();
        var posting = receipts.PostAsync([draft.BatchNo]);
        Task<IvGoodsReceiptOperationResult>? editing = null;
        bool editWaited = false;
        try
        {
            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(25));
            editing = receipts.UpdateAsync(draft.BatchNo, GrRequest((other.PoNo!, other.Document!.PoRelNo, 2), 4m));
            editWaited = await Task.WhenAny(editing, Task.Delay(TimeSpan.FromSeconds(3))) != editing;
        }
        finally { barrier.Release(); }
        var post = await posting.WaitAsync(TimeSpan.FromSeconds(30));
        var edit = await editing!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(editWaited, "Receipt editing must wait until posting releases the branch lock.");
        Assert.True(post.Succeeded, post.ErrorMessage);
        Assert.False(edit.Succeeded);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(4m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == original.PoNo && x.Line == 2)).RecvQty);
        Assert.Equal(0m, (await verify.PoOrderDetails.SingleAsync(x => x.PoNo == other.PoNo && x.Line == 2)).RecvQty);
        Assert.Equal(original.PoNo, (await verify.IvTrxBatchDetails.SingleAsync(x => x.BatchNo == draft.BatchNo)).PoNo);
        var state = await verify.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
        Assert.Equal((4m, 40m), (state.OnHandBaseQty, state.InventoryValue));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_goods_receipt_rechecks_and_locks_approved_exchange_rate()
    {
        var failure = new ReceiptDraftSaveGate();
        var barrier = await PreparePurchaseReplaySqlFixtureAsync(saveFailure: failure);
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
            db.SaCurrencies.Add(new SaCurrency { CompanyCode = "DEMO", CurrCode = "USD", IsActive = true });
            db.SaCurrRates.Add(new SaCurrRate { CurrCode = "USD", StartDate = FixedToday.AddDays(-1),
                EndDate = FixedToday.AddDays(1), HomeCurPerUnit = 4d, Status = true });
            await db.SaveChangesAsync();
        }
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m, currency: "USD");
        var receipt = CreateGrSut(withLedger: true);
        var draft = await receipt.SaveNewAsync(GrRequest(po, 4m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        async Task AssertStateAsync(decimal qty, decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((qty, value), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(qty, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty);
        }

        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var transaction = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlRawAsync("UPDATE dbo.Company SET CurrencyCode = CurrencyCode WHERE CompanyCode = 'DEMO'");
            try
            {
                var busy = await receipt.PostAsync([draft.BatchNo]).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.False(busy.Succeeded);
                Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
            finally { await transaction.RollbackAsync(); }
        }
        await AssertStateAsync(0m, 0m);
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var transaction = await holder.Database.BeginTransactionAsync())
        {
            await holder.SaCurrRates.Where(x => x.CurrCode == "USD")
                .ExecuteUpdateAsync(x => x.SetProperty(d => d.HomeCurPerUnit, 5d));
            var busy = await receipt.PostAsync([draft.BatchNo]).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(busy.Succeeded);
            Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await transaction.CommitAsync();
        }
        await AssertStateAsync(0m, 0m);
        var stale = await receipt.PostAsync([draft.BatchNo]);
        Assert.False(stale.Succeeded);
        Assert.Contains("exchange rate", stale.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await AssertStateAsync(0m, 0m);
        Assert.True((await receipt.UpdateAsync(draft.BatchNo, GrRequest(po, 4m))).Succeeded);

        failure.ArmFailure();
        Assert.False((await receipt.PostAsync([draft.BatchNo])).Succeeded);
        Assert.True(failure.FailureTriggered);
        await AssertStateAsync(0m, 0m);

        barrier.Arm();
        var posting = receipt.PostAsync([draft.BatchNo]);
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
                db.SaCurrRates.Add(new SaCurrRate { CurrCode = "USD", StartDate = FixedToday,
                    EndDate = FixedToday.AddDays(1), HomeCurPerUnit = 7d, Status = true });
                await db.SaveChangesAsync();
            });
            await Task.Delay(TimeSpan.FromSeconds(3));
            updateWaited = !update.IsCompleted;
            insertWaited = !insert.IsCompleted;
        }
        finally { barrier.Release(); }
        var posted = await posting.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.WhenAll(update!, insert!).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(updateWaited, "The approved rate update must wait for receipt posting.");
        Assert.True(insertWaited, "A new rate window must wait for receipt posting.");
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await AssertStateAsync(4m, 200m);
        Assert.True((await receipt.PostAsync([draft.BatchNo])).Succeeded);
        Assert.True((await receipt.RollbackAsync([draft.BatchNo])).Succeeded);
        await AssertStateAsync(0m, 0m);
        Assert.False((await receipt.PostAsync([draft.BatchNo])).Succeeded);
        Assert.True((await receipt.UpdateAsync(draft.BatchNo, GrRequest(po, 4m))).Succeeded);
        var duplicates = await Task.WhenAll(receipt.PostAsync([draft.BatchNo]), receipt.PostAsync([draft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Contains(duplicates, x => x.Succeeded);
        await AssertStateAsync(4m, 280m);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(2, (await final.IvTrxBatches.SingleAsync(x => x.BatchNo == draft.BatchNo)).PostedCount);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_goods_receipt_rechecks_po_cost_and_serializes_with_edits()
    {
        var failure = new ReceiptDraftSaveGate();
        var barrier = await PreparePurchaseReplaySqlFixtureAsync(saveFailure: failure);
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        var orders = CreatePoSut();
        var order = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        Assert.True(order.Succeeded, order.ErrorMessage);
        var key = (order.PoNo!, order.Document!.PoRelNo, (short)2);
        var receipts = CreateGrSut(withLedger: true);
        var draft = await receipts.SaveNewAsync(GrRequest(key, 4m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        async Task<PoOrderOperationResult> ChangePriceAsync(PoOrderDocument current, decimal price)
        {
            current.Lines.Single(x => x.Line == 2).PoUnitPrice = price;
            return await orders.UpdateAsync(order.PoNo!, new PoOrderSaveRequest
            {
                PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR",
                RowVersion = current.RowVersion, Lines = current.Lines
            });
        }
        async Task AssertStateAsync(decimal qty, decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((qty, value), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(qty, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == order.PoNo && x.Line == 2)).RecvQty);
        }

        var current = (await orders.GetAsync(order.PoNo!)).Document!;
        var changed = await ChangePriceAsync(current, 20m);
        Assert.True(changed.Succeeded, changed.ErrorMessage);
        var stale = await receipts.PostAsync([draft.BatchNo]);
        Assert.False(stale.Succeeded);
        Assert.Contains("goods receipt", stale.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await AssertStateAsync(0m, 0m);
        var refreshed = await receipts.UpdateAsync(draft.BatchNo, GrRequest(key, 4m));
        Assert.True(refreshed.Succeeded, refreshed.ErrorMessage);

        failure.ArmFailure();
        var failed = await receipts.PostAsync([draft.BatchNo]);
        Assert.False(failed.Succeeded);
        Assert.True(failure.FailureTriggered);
        await AssertStateAsync(0m, 0m);

        var beforePost = (await orders.GetAsync(order.PoNo!)).Document!;
        barrier.Arm();
        var posting = receipts.PostAsync([draft.BatchNo]);
        Task<PoOrderOperationResult>? editing = null;
        bool waited = false;
        try
        {
            await barrier.Reached.WaitAsync(TimeSpan.FromSeconds(25));
            editing = ChangePriceAsync(beforePost, 30m);
            waited = await Task.WhenAny(editing, Task.Delay(TimeSpan.FromSeconds(3))) != editing;
        }
        finally { barrier.Release(); }
        var posted = await posting.WaitAsync(TimeSpan.FromSeconds(30));
        var edit = await editing!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(waited, "The PO edit must wait for the receipt's locked posting transaction.");
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        Assert.False(edit.Succeeded, "The competing edit must refresh the PO after receipt posting.");
        await AssertStateAsync(4m, 80m);
        current = (await orders.GetAsync(order.PoNo!)).Document!;
        changed = await ChangePriceAsync(current, 30m);
        Assert.True(changed.Succeeded, changed.ErrorMessage);
        Assert.True((await receipts.PostAsync([draft.BatchNo])).Succeeded);
        await AssertStateAsync(4m, 80m);
        Assert.True((await receipts.RollbackAsync([draft.BatchNo])).Succeeded);
        await AssertStateAsync(0m, 0m);
        Assert.False((await receipts.PostAsync([draft.BatchNo])).Succeeded);
        await AssertStateAsync(0m, 0m);
        Assert.True((await receipts.UpdateAsync(draft.BatchNo, GrRequest(key, 4m))).Succeeded);
        var duplicates = await Task.WhenAll(receipts.PostAsync([draft.BatchNo]), receipts.PostAsync([draft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Contains(duplicates, x => x.Succeeded);
        await AssertStateAsync(4m, 120m);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(2, (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == draft.BatchNo)).PostedCount);

        // Legacy PO lines with no explicit currency use the locked company currency.
        var legacy = await orders.SaveNewAsync(TwoLineReceiptReferenceOrder());
        Assert.True(legacy.Succeeded, legacy.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.PoOrders.Where(x => x.PoNo == legacy.PoNo)
                .ExecuteUpdateAsync(x => x.SetProperty(d => d.CurCode, (string?)null));
            await db.PoOrderDetails.Where(x => x.PoNo == legacy.PoNo && x.Line == 2)
                .ExecuteUpdateAsync(x => x.SetProperty(d => d.CurCode, (string?)null));
        }
        var legacyReceipt = await receipts.SaveNewAsync(GrRequest((legacy.PoNo!, legacy.Document!.PoRelNo, 2), 4m));
        Assert.True(legacyReceipt.Succeeded, legacyReceipt.ErrorMessage);
        await using (var holder = await _factory.CreateDbContextAsync())
        await using (var transaction = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlRawAsync("UPDATE dbo.Company SET CurrencyCode = CurrencyCode WHERE CompanyCode = 'DEMO'");
            try
            {
                var busy = await receipts.PostAsync([legacyReceipt.BatchNo]).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.False(busy.Succeeded);
                Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
            finally { await transaction.RollbackAsync(); }
        }
        await AssertStateAsync(4m, 120m);
        Assert.True((await receipts.PostAsync([legacyReceipt.BatchNo])).Succeeded);
        await using var final = await _factory.CreateDbContextAsync();
        var finalState = await final.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
        Assert.Equal((8m, 160m), (finalState.OnHandBaseQty, finalState.InventoryValue));
        Assert.Equal(4m, (await final.PoOrderDetails.SingleAsync(x => x.PoNo == legacy.PoNo && x.Line == 2)).RecvQty);

        // SQL stores the six-decimal draft calculation in a four-decimal cost column.
        var fractionalOrder = TwoLineReceiptReferenceOrder();
        fractionalOrder.Lines[1].PoPurQty = 3m;
        fractionalOrder.Lines[1].PoQty = 3m;
        fractionalOrder.Lines[1].ItemDiscount = 1m;
        fractionalOrder.Lines[1].DiscountType = "AMOUNT";
        var fractional = await orders.SaveNewAsync(fractionalOrder);
        Assert.True(fractional.Succeeded, fractional.ErrorMessage);
        var fractionalReceipt = await receipts.SaveNewAsync(GrRequest((fractional.PoNo!, fractional.Document!.PoRelNo, 2), 1m));
        Assert.True(fractionalReceipt.Succeeded, fractionalReceipt.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(9.6667m, (await db.IvTrxBatchDetails.SingleAsync(x => x.BatchNo == fractionalReceipt.BatchNo)).CostPrice);
        var fractionalPost = await receipts.PostAsync([fractionalReceipt.BatchNo]);
        Assert.True(fractionalPost.Succeeded, fractionalPost.ErrorMessage);
        await using var fractionalState = await _factory.CreateDbContextAsync();
        var afterFraction = await fractionalState.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
        Assert.Equal((9m, 169.6667m), (afterFraction.OnHandBaseQty, afterFraction.InventoryValue));
    }

    private sealed class ReceiptDraftSaveGate : SaveChangesInterceptor
    {
        private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pause;
        private int _fail;
        private int _failAfterSave;
        public Task Reached => _reached.Task;
        public bool FailureTriggered { get; private set; }
        public void ArmPause()
        {
            _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _pause, 1);
        }
        public void Release() => _release.TrySetResult();
        public void ArmFailure() => Interlocked.Exchange(ref _fail, 1);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var isReceipt = eventData.Context!.ChangeTracker.Entries<IvTrxBatch>().Any(x =>
                (x.State == EntityState.Added || x.State == EntityState.Modified) && x.Entity.TrxType == IvTrxTypes.GoodsReceive);
            if (isReceipt && Interlocked.Exchange(ref _pause, 0) == 1)
            {
                _reached.TrySetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            }
            if (isReceipt && Interlocked.Exchange(ref _fail, 0) == 1)
                Interlocked.Exchange(ref _failAfterSave, 1);
            return result;
        }
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _failAfterSave, 0) == 1)
            {
                FailureTriggered = true;
                throw new InvalidOperationException("Injected receipt draft save failure");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailReceiptInsertInterceptor : SaveChangesInterceptor
    {
        private int _armed;
        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<IvTrxBatch>().Any(e => e.State == EntityState.Added)
                && Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
                throw new InvalidOperationException("Injected receipt draft insert failure");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CloseReconciliationBarrier : DbCommandInterceptor
    {
        private int _armed;
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Reached => _reached.Task;
        public void Arm() => Interlocked.Exchange(ref _armed, 1);
        public void Release() => _release.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM [IvBalLoc]", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
            {
                _reached.TrySetResult();
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Received_po_line_identity_survives_reordered_edit(string method)
        => await ExercisePoLineIdentityAsync(method, failure: null);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_po_line_identity_survives_concurrent_receipt_and_failure()
    {
        var failure = new FailAfterPoLineSave();
        await PreparePurchaseReplaySqlFixtureAsync(saveFailure: failure);
        await ExercisePoLineIdentityAsync(StockCostMethods.MovingAverage, failure);
    }

    private sealed class FailAfterPoLineSave : SaveChangesInterceptor
    {
        private int _armed;
        public bool Triggered { get; private set; }
        public void Arm() => Interlocked.Exchange(ref _armed, 1);
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Triggered = true;
                throw new InvalidOperationException("Injected PO update save failure");
            }
            return ValueTask.FromResult(result);
        }
    }

    private async Task ExercisePoLineIdentityAsync(string method, FailAfterPoLineSave? failure)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (method == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            else if (method == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 10m, method);
            }
            else
                await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m);
        }
        var orders = CreatePoSut();
        PoOrderSaveRequest NewOrder() => new()
        {
            PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR",
            Lines =
            [
                new PoOrderLineDto { ICode = "A100", PoPurQty = 10m, PoQty = 10m, PoUnitPrice = 10m,
                    PurchaseUom = "EA", StdUom = "EA", PackSz = 1m, CurCode = "MYR", TaxGroup = "SR", ToWarehouse = "MAIN" },
                new PoOrderLineDto { ICode = "A100", PoPurQty = 10m, PoQty = 10m, PoUnitPrice = 20m,
                    PurchaseUom = "EA", StdUom = "EA", PackSz = 1m, CurCode = "MYR", TaxGroup = "SR", ToWarehouse = "MAIN" }
            ]
        };
        PoOrderSaveRequest Reorder(PoOrderDocument document) => new()
        {
            PoDate = FixedToday, VendCode = "SUP01", VendName = "Alpha Supplier", CurCode = "MYR",
            RowVersion = document.RowVersion, Lines = [document.Lines[1], document.Lines[0]]
        };
        var order = await orders.SaveNewAsync(NewOrder());
        Assert.True(order.Succeeded, order.ErrorMessage);
        var poNo = order.PoNo!;
        var receipt = CreateGrSut(withLedger: true);
        var saved = await receipt.SaveNewAsync(GrRequest((poNo, order.Document!.PoRelNo, 1), recvQty: 4m));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await receipt.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);

        var invoices = CreatePiSut();
        var invoice = await invoices.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = FixedToday, VendorCode = "SUP01",
            InvNo = "SUP-PO-LINE", Currency = "MYR", CurrRate = 1m, PriceTolerance = 100m,
            Lines = [new PoInvoiceLineRequest
            {
                ICode = "A100", IDesc = "Stock A", Qty = 2m, UnitPrice = 10m,
                SellingUom = "EA", PoNo = poNo, PoRelNo = order.Document.PoRelNo,
                PoLineNo = 1, TaxGroup = "SR", ItemGlCode = "GLPUR"
            }]
        });
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var invoicePost = await invoices.PostAsync([new PoInvoiceKeyedRequest
        {
            DocNo = invoice.DocNo!, RowVersion = invoice.Document!.RowVersion
        }]);
        Assert.True(invoicePost.Succeeded, invoicePost.ErrorMessage);

        async Task AssertStateAsync(decimal invoiced)
        {
            await using var verify = await _factory.CreateDbContextAsync();
            var lines = await verify.PoOrderDetails.Where(x => x.PoNo == poNo).OrderBy(x => x.Line).ToArrayAsync();
            Assert.Equal((1, 10m, 4m, invoiced), ((int)lines[0].Line, lines[0].PoUnitPrice, lines[0].RecvQty, lines[0].InvoicedQty));
            Assert.Equal((2, 20m, 0m, 0m), ((int)lines[1].Line, lines[1].PoUnitPrice, lines[1].RecvQty, lines[1].InvoicedQty));
            Assert.Equal((short?)1, (await verify.IvTrxBatchDetails.SingleAsync(d => d.BatchNo == saved.BatchNo)).PoLineNo);
            Assert.Equal((short?)1, (await verify.PoInvoiceDetails.SingleAsync(d => d.DocNo == invoice.DocNo)).PoLineNo);
            var state = await verify.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((4m, 40m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(4m, await verify.IvBalLocs.Where(b => b.ICode == "A100").SumAsync(b => b.StdQty));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await verify.StockFifoLayers.Where(l => l.ItemCode == "A100").ToListAsync();
                Assert.Equal((4m, 40m), (layers.Sum(l => l.RemainingQty), layers.Sum(l => l.RemainingValue)));
            }
        }

        var current = (await orders.GetAsync(poNo)).Document!;
        var edit = await orders.UpdateAsync(poNo, Reorder(current));
        Assert.True(edit.Succeeded, edit.ErrorMessage);
        await AssertStateAsync(invoiced: 2m);

        if (failure is not null)
        {
            failure.Arm();
            var rejected = await orders.UpdateAsync(poNo, Reorder((await orders.GetAsync(poNo)).Document!));
            Assert.False(rejected.Succeeded);
            Assert.True(failure.Triggered, "The injected PO save failure must be exercised.");
            await AssertStateAsync(invoiced: 2m);
        }

        async Task<PoInvoiceKeyedRequest> InvoiceKeyAsync()
        {
            var document = (await invoices.GetAsync(invoice.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = document.DocNo, RowVersion = document.RowVersion };
        }
        var invoiceRollback = await invoices.RollbackAsync([await InvoiceKeyAsync()]);
        Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        await AssertStateAsync(invoiced: 0m);
        var invoiceRepost = await invoices.PostAsync([await InvoiceKeyAsync()]);
        Assert.True(invoiceRepost.Succeeded, invoiceRepost.ErrorMessage);
        await AssertStateAsync(invoiced: 2m);
        var blockedReceiptRollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.False(blockedReceiptRollback.Succeeded);
        await AssertStateAsync(invoiced: 2m);

        if (failure is not null)
        {
            var second = await orders.SaveNewAsync(NewOrder());
            Assert.True(second.Succeeded, second.ErrorMessage);
            var competingReceipt = await receipt.SaveNewAsync(GrRequest((second.PoNo!, second.Document!.PoRelNo, 1), 4m));
            Assert.True(competingReceipt.Succeeded, competingReceipt.ErrorMessage);
            var secondCurrent = (await orders.GetAsync(second.PoNo!)).Document!;
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var receiptTask = Task.Run(async () =>
            {
                using var observe = BranchStockTransactionLock.Observe(_ =>
                {
                    acquired.TrySetResult();
                    if (!release.Task.Wait(TimeSpan.FromSeconds(30)))
                        throw new TimeoutException("The PO/receipt test was not released.");
                });
                return await receipt.PostAsync([competingReceipt.BatchNo]);
            });
            Task<PoOrderOperationResult>? editTask = null;
            var editCompleted = false;
            try
            {
                await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
                editTask = orders.UpdateAsync(second.PoNo!, Reorder(secondCurrent));
                editCompleted = await Task.WhenAny(editTask, Task.Delay(TimeSpan.FromSeconds(10))) == editTask;
            }
            finally { release.TrySetResult(); }
            var competingPost = await receiptTask.WaitAsync(TimeSpan.FromSeconds(30));
            var competingEdit = await editTask!.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(editCompleted, "PO edit must not wait for the branch lock held by the receipt.");
            Assert.True(competingEdit.Succeeded, competingEdit.ErrorMessage);
            Assert.True(competingPost.Succeeded, competingPost.ErrorMessage);
            await using var verify = await _factory.CreateDbContextAsync();
            var secondLines = await verify.PoOrderDetails.Where(x => x.PoNo == second.PoNo).OrderBy(x => x.Line).ToArrayAsync();
            Assert.Equal((1, 10m, 4m), ((int)secondLines[0].Line, secondLines[0].PoUnitPrice, secondLines[0].RecvQty));
            Assert.Equal((2, 20m, 0m), ((int)secondLines[1].Line, secondLines[1].PoUnitPrice, secondLines[1].RecvQty));
            Assert.Equal((short?)1, (await verify.IvTrxBatchDetails.SingleAsync(d => d.BatchNo == competingReceipt.BatchNo)).PoLineNo);
            var state = await verify.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((8m, 80m), (state.OnHandBaseQty, state.InventoryValue));
        }
    }

    [Fact]
    public async Task Purchase_cost_inquiry_provisional_estimate_respects_pack_and_currency()
    {
        async Task AddInvoiceAsync(string suffix, string currency)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var order = new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = $"PO-{suffix}", PoRelNo = 1,
                PoDate = FixedToday, Status = "OPEN", VendCode = "SUP01", CurCode = currency
            };
            order.Details.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = order.PoNo, PoRelNo = 1, Line = 1,
                ICode = "A100", PoQty = 20m, PoPurQty = 2m, PoUnitPrice = 50m,
                PackSz = 10m, PurchaseUom = "BOX", StdUom = "EA", CurCode = currency
            });
            var invoice = new PoInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = $"PI-{suffix}", DocDate = FixedToday,
                Type = PoInvoiceTypes.Invoice, Status = PoInvoiceStatuses.Posted, VendorCode = "SUP01",
                Currency = currency, CurrRate = 1m
            };
            invoice.Details.Add(new PoInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", DocNo = invoice.DocNo, Line = 1,
                ICode = "A100", Qty = 2m, StdQty = 20m, StdUom = "EA",
                PoNo = order.PoNo, PoRelNo = 1, PoLineNo = 1
            });
            db.PoOrders.Add(order);
            db.PoInvoices.Add(invoice);
            await db.SaveChangesAsync();
        }

        await AddInvoiceAsync("PACK", "MYR");
        var inquiry = new PurchaseCostInquiryService(_factory, InventoryTenantTestHelper.CreateTenantContext());
        var page = await inquiry.SearchAsync(new PurchaseCostInquiryQuery());
        Assert.Equal(100m, Assert.Single(page.Rows).PoProvisionalCost);
        Assert.Equal(100m, page.Totals.PoProvisionalCost);
        Assert.Equal("MYR", page.Totals.PoProvisionalCurrencyCode);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-PACK")).PackSz = 0m;
            await db.SaveChangesAsync();
        }
        var missingPack = await inquiry.SearchAsync(new PurchaseCostInquiryQuery());
        Assert.Null(Assert.Single(missingPack.Rows).PoProvisionalCost);
        Assert.Null((object?)missingPack.Totals.PoProvisionalCost);
        Assert.Null(missingPack.Totals.PoProvisionalCurrencyCode);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-PACK");
            line.PackSz = 10m;
            line.PurchaseUom = null;
            await db.SaveChangesAsync();
        }
        var missingUnit = await inquiry.SearchAsync(new PurchaseCostInquiryQuery());
        Assert.Null(Assert.Single(missingUnit.Rows).PoProvisionalCost);
        Assert.Null(missingUnit.Totals.PoProvisionalCost);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-PACK");
            line.PackSz = 0m;
            line.PurchaseUom = "EA";
            line.PoPurQty = 20m;
            await db.SaveChangesAsync();
        }
        var sameUnit = await inquiry.SearchAsync(new PurchaseCostInquiryQuery());
        Assert.Equal(1000m, Assert.Single(sameUnit.Rows).PoProvisionalCost);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-PACK");
            line.PackSz = 10m;
            line.PurchaseUom = "BOX";
            line.PoPurQty = 2m;
            await db.SaveChangesAsync();
        }
        await AddInvoiceAsync("USD", "USD");
        var mixed = await inquiry.SearchAsync(new PurchaseCostInquiryQuery());
        Assert.Equal(2, mixed.Rows.Count);
        Assert.All(mixed.Rows, x => Assert.Equal(100m, x.PoProvisionalCost));
        Assert.Null((object?)mixed.Totals.PoProvisionalCost);
        Assert.Null(mixed.Totals.PoProvisionalCurrencyCode);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrderDetails.SingleAsync(x => x.PoNo == "PO-USD")).CurCode = "MYR";
            (await db.PoOrders.SingleAsync(x => x.PoNo == "PO-USD")).CurCode = "MYR";
            (await db.PoInvoices.SingleAsync(x => x.DocNo == "PI-USD")).Currency = "MYR";
            await db.SaveChangesAsync();
        }
        var sameCurrency = await inquiry.SearchAsync(new PurchaseCostInquiryQuery());
        Assert.Equal(200m, sameCurrency.Totals.PoProvisionalCost);
        Assert.Equal("MYR", sameCurrency.Totals.PoProvisionalCurrencyCode);
    }

    [Fact]
    public async Task Purchase_cost_inquiry_excludes_archived_invoices_unsealed_evidence_and_ambiguous_epochs() =>
        await AssertPurchaseCostInquirySafeguardsAsync();

    private async Task AssertPurchaseCostInquirySafeguardsAsync()
    {
        const string vendor = "SUP-SAFE";
        const string poNo = "PO-SAFE";
        long activeEpochId;
        long retiredEpochId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            activeEpochId = await db.StockLedgerEpochs.AsNoTracking()
                .Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ"
                    && x.Status == StockLedgerEpochStatuses.Active)
                .Select(x => x.Id)
                .SingleAsync();
            var order = new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = poNo, PoRelNo = 1,
                VendCode = vendor, CurCode = "MYR", Status = "APPROVED"
            };
            order.Details.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = poNo, PoRelNo = 1, Line = 1,
                ICode = "A100", PoQty = 15m, PoPurQty = 15m, PoUnitPrice = 10m,
                PackSz = 1m, PurchaseUom = "EA", StdUom = "EA", CurCode = "MYR"
            });
            db.PoOrders.Add(order);

            PoInvoice NewInvoice(string docNo, DateTime? deletedAtUtc = null)
            {
                var inv = new PoInvoice
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", DocNo = docNo, DocDate = FixedToday,
                    Type = PoInvoiceTypes.Invoice, Status = PoInvoiceStatuses.Posted, VendorCode = vendor,
                    Currency = "MYR", CurrRate = 1m, DeletedAtUtc = deletedAtUtc
                };
                inv.Details.Add(new PoInvoiceDetail
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", DocNo = docNo, Line = 1,
                    ICode = "A100", Qty = 5m, StdQty = 5m, StdUom = "EA",
                    PoNo = poNo, PoRelNo = 1, PoLineNo = 1
                });
                return inv;
            }
            db.PoInvoices.AddRange(
                NewInvoice("PI-SAFE-ACT"),
                NewInvoice("PI-SAFE-ARC", deletedAtUtc: DateTime.UtcNow),
                NewInvoice("PI-SAFE-UNS"));

            var seq = (await db.StockPostings.AsNoTracking()
                .Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ")
                .MaxAsync(x => (long?)x.PostingSequence) ?? 0L) + 100L;
            var now = DateTime.UtcNow;

            StockPosting NewPosting(string docNo, long epochId, bool isSealed) => new()
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = epochId,
                PostingSequence = ++seq, RequestId = Guid.NewGuid(), CommandType = "PO_INVOICE",
                RequestFingerprint = new string('A', 64), SourceModule = "PROCUREMENT",
                SourceDocumentType = "PO_INVOICE", SourceDocumentId = docNo, SourceDocumentNo = docNo,
                DocumentRevision = 1, PostingRole = "PRIMARY", SourceSnapshotJson = "{}",
                SourceSnapshotHash = new string('B', 64), EffectiveAt = FixedToday, BusinessDate = FixedToday,
                PeriodKey = FixedToday.ToString("yyyy-MM"), PostedAtUtc = now, PostedBy = "tester",
                SealedAtUtc = isSealed ? now : null
            };

            var grPost = NewPosting("GR-SAFE", activeEpochId, isSealed: true);
            var sealedPiPost = NewPosting("PI-SAFE-ACT", activeEpochId, isSealed: true);
            var unsealedPiPost = NewPosting("PI-SAFE-UNS", activeEpochId, isSealed: false);
            db.StockPostings.AddRange(grPost, sealedPiPost, unsealedPiPost);
            await db.SaveChangesAsync();

            var grFact = new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = activeEpochId,
                StockPostingId = grPost.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                SourceDocumentType = "GR", SourceDocumentId = "GR-SAFE", SourceDocumentNo = "GR-SAFE",
                EffectiveAt = FixedToday, BusinessDate = FixedToday, PeriodKey = FixedToday.ToString("yyyy-MM"),
                ItemCode = "A100", BaseUom = "EA", MovementCode = "GR", Direction = 1, BaseQty = 15m,
                CostMethod = StockCostMethods.MovingAverage, UnitCost = 10m, CostAmount = 150m, BaseCostAmount = 150m,
                ValuationSource = StockValuationSources.MovingAverage, ValuationStatus = StockValuationStatuses.Valued,
                CreatedAtUtc = now, CreatedBy = "tester"
            };
            db.StockValuationFacts.Add(grFact);
            await db.SaveChangesAsync();

            PurchaseReceiptCostSettlement NewSettlement(string docNo, long postId) => new()
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PiDocNo = docNo, PiLineNo = 1, PiCostingRevision = 1,
                PoNo = poNo, PoRelNo = 1, PoLineNo = 1, ItemCode = "A100",
                ReceiptValuationFactId = grFact.Id, SettledBaseQty = 5m,
                ReceiptCommercialUnitCost = 10m, ReceiptCommercialBaseAmount = 50m,
                ReceiptValuationUnitCost = 10m, ReceiptValuationBaseAmount = 50m,
                AllocatedActualBaseAmount = 60m, CommercialVarianceAmount = 10m, ValuationVarianceAmount = 10m,
                StockPostingId = postId, CreatedAtUtc = now, CreatedBy = "tester"
            };
            PurchaseCostAdjustment NewAdjustment(string docNo, long postId) => new()
            {
                CompanyCode = "DEMO", BranchCode = "HQ", AdjustmentType = "PRICE_VARIANCE",
                SourceDocumentType = "PO_INVOICE", SourceDocumentNo = docNo, SourceDocumentLine = 1,
                SourceCostingRevision = 1, PoNo = poNo, PoRelNo = 1, PoLineNo = 1, ItemCode = "A100",
                CostMethod = StockCostMethods.MovingAverage, BaseQty = 5m,
                ActualBaseAmount = 60m, ReferenceBaseAmount = 50m,
                TotalAdjustmentAmount = 10m, InventoryAdjustmentAmount = 10m, ConsumedVarianceAmount = 0m,
                StockPostingId = postId, CreatedAtUtc = now, CreatedBy = "tester"
            };
            db.PurchaseReceiptCostSettlements.AddRange(
                NewSettlement("PI-SAFE-ACT", sealedPiPost.Id),
                NewSettlement("PI-SAFE-UNS", unsealedPiPost.Id));
            db.PurchaseCostAdjustments.AddRange(
                NewAdjustment("PI-SAFE-ACT", sealedPiPost.Id),
                NewAdjustment("PI-SAFE-UNS", unsealedPiPost.Id));

            // Empty retired epoch must NOT block healthy active valuation.
            var retired = new StockLedgerEpoch
            {
                CompanyCode = "DEMO", BranchCode = "HQ", EffectiveFrom = FixedToday.AddMonths(-1),
                Version = 2, Status = StockLedgerEpochStatuses.Retired,
                MigrationBatchId = Guid.NewGuid(), ReconciliationManifestHash = new string('E', 64)
            };
            db.StockLedgerEpochs.Add(retired);
            await db.SaveChangesAsync();
            retiredEpochId = retired.Id;
        }

        var inquiry = new PurchaseCostInquiryService(_factory, InventoryTenantTestHelper.CreateTenantContext());
        var baseline = await inquiry.SearchAsync(new PurchaseCostInquiryQuery { VendorCode = vendor });
        Assert.Equal(2, baseline.Rows.Count);
        Assert.DoesNotContain(baseline.Rows, x => x.PiDocNo == "PI-SAFE-ARC");
        var activeRow = Assert.Single(baseline.Rows, x => x.PiDocNo == "PI-SAFE-ACT");
        Assert.Equal(("VALUED", 5m, 50m, 60m, 10m, 10m, StockCostMethods.MovingAverage),
            (activeRow.ValuationStatus, activeRow.SettledBaseQty, activeRow.GrReceiptCost,
                activeRow.PiActualCost, activeRow.PiVariance, activeRow.InventoryCapitalizedVariance, activeRow.CostMethod));
        var unsealedRow = Assert.Single(baseline.Rows, x => x.PiDocNo == "PI-SAFE-UNS");
        Assert.Equal(("UNRESOLVED", 0m, 0m, 0m, 0m, 0m, string.Empty),
            (unsealedRow.ValuationStatus, unsealedRow.SettledBaseQty, unsealedRow.GrReceiptCost,
                unsealedRow.PiActualCost, unsealedRow.PiVariance, unsealedRow.InventoryCapitalizedVariance, unsealedRow.CostMethod));

        // Seed a sealed valuation fact in the retired epoch -> cross-epoch ambiguity must make lines UNRESOLVED.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var seq = (await db.StockPostings.AsNoTracking()
                .Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ")
                .MaxAsync(x => (long?)x.PostingSequence) ?? 0L) + 1L;
            var now = DateTime.UtcNow;
            var retiredPost = new StockPosting
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = retiredEpochId,
                PostingSequence = seq, RequestId = Guid.NewGuid(), CommandType = "MR",
                RequestFingerprint = new string('C', 64), SourceModule = "INVENTORY",
                SourceDocumentType = "MR", SourceDocumentId = "RET-1", SourceDocumentNo = "RET-1",
                DocumentRevision = 1, PostingRole = "PRIMARY", SourceSnapshotJson = "{}",
                SourceSnapshotHash = new string('D', 64), EffectiveAt = FixedToday, BusinessDate = FixedToday,
                PeriodKey = FixedToday.ToString("yyyy-MM"), PostedAtUtc = now, PostedBy = "tester", SealedAtUtc = now
            };
            db.StockPostings.Add(retiredPost);
            await db.SaveChangesAsync();
            db.StockValuationFacts.Add(new StockValuationFact
            {
                CompanyCode = "DEMO", BranchCode = "HQ", LedgerEpochId = retiredEpochId,
                StockPostingId = retiredPost.Id, PostingLineNo = 1, SplitOrdinal = 0, SourceLineId = "1",
                SourceDocumentType = "MR", SourceDocumentId = "RET-1", SourceDocumentNo = "RET-1",
                EffectiveAt = FixedToday, BusinessDate = FixedToday, PeriodKey = FixedToday.ToString("yyyy-MM"),
                ItemCode = "A100", BaseUom = "EA", MovementCode = "MR", Direction = 1, BaseQty = 1m,
                CostMethod = StockCostMethods.MovingAverage, UnitCost = 10m, CostAmount = 10m, BaseCostAmount = 10m,
                ValuationSource = StockValuationSources.MovingAverage, ValuationStatus = StockValuationStatuses.Valued,
                CreatedAtUtc = now, CreatedBy = "tester"
            });
            await db.SaveChangesAsync();
        }

        var crossEpoch = await inquiry.SearchAsync(new PurchaseCostInquiryQuery { VendorCode = vendor });
        Assert.Equal(2, crossEpoch.Rows.Count);
        Assert.All(crossEpoch.Rows, r => Assert.Equal(("UNRESOLVED", 0m, 0m, 0m, 0m, 0m, string.Empty),
            (r.ValuationStatus, r.SettledBaseQty, r.GrReceiptCost, r.PiActualCost, r.PiVariance, r.InventoryCapitalizedVariance, r.CostMethod)));
        Assert.Equal((0, 2), (crossEpoch.Totals.ResolvedLineCount, crossEpoch.Totals.UnresolvedLineCount));
        Assert.Empty((await inquiry.SearchAsync(new PurchaseCostInquiryQuery { VendorCode = vendor, IncludeUnresolvedRows = false })).Rows);

        // Retire the active epoch too (0 active epochs remain while sealed facts exist) -> still UNRESOLVED.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.StockLedgerEpochs.Where(x => x.Id == activeEpochId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, StockLedgerEpochStatuses.Retired));
        }
        var noActive = await inquiry.SearchAsync(new PurchaseCostInquiryQuery { VendorCode = vendor });
        Assert.Equal((0, 2), (noActive.Totals.ResolvedLineCount, noActive.Totals.UnresolvedLineCount));
        Assert.All(noActive.Rows, r => Assert.Equal("UNRESOLVED", r.ValuationStatus));
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_purchase_cost_estimate_respects_pack_and_currency()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await Purchase_cost_inquiry_provisional_estimate_respects_pack_and_currency();
        await AssertPurchaseCostInquirySafeguardsAsync();
    }

    [Fact]
    public async Task SaveNew_draft_does_not_change_PoOrderDetail_RecvQty()
    {
        var po = await CreatePoAsync(qty: 10m);
        var sut = CreateGrSut();
        var save = await sut.SaveNewAsync(GrRequest(po, recvQty: 4m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var detail = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
        Assert.Equal(0m, detail.RecvQty);
        Assert.Equal(10m, detail.BalanceQty);
        Assert.Equal(PoOrderStatuses.New, (await db.PoOrders.SingleAsync(x => x.PoNo == po.PoNo)).Status);
        var receiptLine = await db.IvTrxBatchDetails.SingleAsync(x => x.BatchNo == save.BatchNo);
        Assert.Equal("MYR", receiptLine.Currency);
        Assert.Equal(25m, receiptLine.CostPrice);
        Assert.Equal(25m, receiptLine.BaseUnitPrices);
        Assert.StartsWith("PO_PROVISIONAL|", receiptLine.PriceEvidence);
    }

    [Fact]
    public async Task SaveNew_future_dated_gr_and_edit_keep_po_and_stock_unposted()
    {
        var po = await CreatePoAsync(qty: 10m);
        var sut = CreateGrSut();
        var request = GrRequest(po, recvQty: 4m);
        request.TrxDate = FixedToday.AddDays(1);

        var saved = await sut.SaveNewAsync(request);
        Assert.True(saved.Succeeded, saved.ErrorMessage);

        request.TrxDate = FixedToday.AddDays(2);
        var updated = await sut.UpdateAsync(saved.BatchNo, request);
        Assert.True(updated.Succeeded, updated.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var batch = await db.IvTrxBatches.SingleAsync(x => x.BatchNo == saved.BatchNo);
        Assert.Equal(IvBatchStatuses.New, batch.BatchStatus);
        Assert.Equal(FixedToday.AddDays(2), batch.TrxDtTime);
        var detail = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
        Assert.Equal(0m, detail.RecvQty);
        Assert.Equal(10m, detail.BalanceQty);
        Assert.Empty(await db.IvBalLocs.ToListAsync());
        Assert.Empty(await db.IvTrxHistories.ToListAsync());
        Assert.Empty(await db.StockPostings.ToListAsync());
        Assert.Empty(await db.StockValuationFacts.ToListAsync());
        Assert.Empty(await db.StockFifoLayers.ToListAsync());
    }

    [Fact]
    public async Task Post_future_dated_gr_is_blocked_and_po_quantity_stays_unposted()
    {
        var po = await CreatePoAsync(qty: 10m);
        var sut = CreateGrSut(postingToday: FixedToday);
        var request = GrRequest(po, recvQty: 4m);
        request.TrxDate = FixedToday.AddDays(1);
        var saved = await sut.SaveNewAsync(request);
        Assert.True(saved.Succeeded, saved.ErrorMessage);

        request.TrxDate = FixedToday.AddDays(2);
        var updated = await sut.UpdateAsync(saved.BatchNo, request);
        Assert.True(updated.Succeeded, updated.ErrorMessage);

        var post = await sut.PostAsync([saved.BatchNo]);
        Assert.False(post.Succeeded);
        Assert.Contains("cannot be posted until", post.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        await using var db = await _factory.CreateDbContextAsync();
        var batch = await db.IvTrxBatches.SingleAsync(x => x.BatchNo == saved.BatchNo);
        Assert.Equal(IvBatchStatuses.New, batch.BatchStatus);
        Assert.Null(batch.PostedDate);
        Assert.Equal(0, await db.PoOrderDetails.Where(x => x.PoNo == po.PoNo).Select(x => x.RecvQty).SingleAsync());
        Assert.Empty(await db.IvBalLocs.ToListAsync());
        Assert.Empty(await db.IvTrxHistories.ToListAsync());
        Assert.Empty(await db.StockPostings.ToListAsync());
        Assert.Empty(await db.StockValuationFacts.ToListAsync());
        Assert.Empty(await db.StockFifoLayers.ToListAsync());

        var postOnDate = await CreateGrSut(postingToday: FixedToday.AddDays(2)).PostAsync([saved.BatchNo]);
        Assert.True(postOnDate.Succeeded, postOnDate.ErrorMessage);
        await using var postedDb = await _factory.CreateDbContextAsync();
        Assert.Equal(4m, await postedDb.PoOrderDetails.Where(x => x.PoNo == po.PoNo).Select(x => x.RecvQty).SingleAsync());
        Assert.Equal(IvBatchStatuses.Posted,
            (await postedDb.IvTrxBatches.SingleAsync(x => x.BatchNo == saved.BatchNo)).BatchStatus);
        Assert.Single(await postedDb.IvTrxHistories.ToListAsync());
    }

    [Fact]
    public async Task Save_and_post_future_dated_ng_keeps_po_unposted_until_effective_date()
    {
        var po = await CreatePoAsync(qty: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.PoOrders.SingleAsync(x => x.PoNo == po.PoNo);
            var line = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
            order.OneTime = true;
            line.OneTime = true;
            await db.SaveChangesAsync();
        }

        var sut = CreateGrSut(postingToday: FixedToday);
        var request = GrRequest(po, recvQty: 4m);
        request.TrxType = IvTrxTypes.NonStockGoodsReceive;
        request.TrxDate = FixedToday.AddDays(1);
        var saved = await sut.SaveNewAsync(request);
        Assert.True(saved.Succeeded, saved.ErrorMessage);

        request.TrxDate = FixedToday.AddDays(2);
        var updated = await sut.UpdateAsync(saved.BatchNo, request);
        Assert.True(updated.Succeeded, updated.ErrorMessage);

        var post = await sut.PostAsync([saved.BatchNo]);
        Assert.False(post.Succeeded);
        Assert.Contains("cannot be posted until", post.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        await using var verify = await _factory.CreateDbContextAsync();
        var batch = await verify.IvTrxBatches.SingleAsync(x => x.BatchNo == saved.BatchNo);
        Assert.Equal(IvBatchStatuses.New, batch.BatchStatus);
        Assert.Equal(FixedToday.AddDays(2), batch.TrxDtTime);
        Assert.Null(batch.PostedDate);
        Assert.Equal(0, await verify.PoOrderDetails.Where(x => x.PoNo == po.PoNo).Select(x => x.RecvQty).SingleAsync());
        Assert.Empty(await verify.IvTrxHistories.ToListAsync());
        Assert.Empty(await verify.StockPostings.ToListAsync());
        Assert.Empty(await verify.StockValuationFacts.ToListAsync());
        Assert.Empty(await verify.StockFifoLayers.ToListAsync());
    }

    [Fact]
    public async Task Post_updates_RecvQty_and_status()
    {
        var po = await CreatePoAsync(qty: 10m);
        var sut = CreateGrSut();
        var save = await sut.SaveNewAsync(GrRequest(po, recvQty: 4m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        var post = await sut.PostAsync([save.BatchNo]);
        Assert.True(post.Succeeded, post.ErrorMessage);
        Assert.Equal(1, post.SucceededCount);

        await using var db = await _factory.CreateDbContextAsync();
        var detail = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
        Assert.Equal(4m, detail.RecvQty);
        Assert.Equal(6m, detail.BalanceQty);
        Assert.Equal(PoOrderStatuses.Received, (await db.PoOrders.SingleAsync(x => x.PoNo == po.PoNo)).Status);
        Assert.Equal(IvBatchStatuses.Posted, (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == save.BatchNo)).BatchStatus);
    }

    [Fact]
    public async Task Double_post_forbidden()
    {
        var po = await CreatePoAsync(qty: 10m);
        var sut = CreateGrSut();
        var save = await sut.SaveNewAsync(GrRequest(po, recvQty: 2m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await sut.PostAsync([save.BatchNo])).Succeeded);

        var second = await sut.PostAsync([save.BatchNo]);
        Assert.False(second.Succeeded);
        Assert.Equal(0, second.SucceededCount);
        Assert.Equal(1, second.FailedCount);
    }

    [Fact]
    public async Task Rollback_returns_batch_to_NEW_and_reverses_RecvQty()
    {
        var po = await CreatePoAsync(qty: 10m);
        var sut = CreateGrSut();
        var save = await sut.SaveNewAsync(GrRequest(po, recvQty: 3m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await sut.PostAsync([save.BatchNo])).Succeeded);

        var rollback = await sut.RollbackAsync([save.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);

        await using var db = await _factory.CreateDbContextAsync();
        var detail = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
        Assert.Equal(0m, detail.RecvQty);
        Assert.Equal(10m, detail.BalanceQty);
        Assert.Equal(PoOrderStatuses.New, (await db.PoOrders.SingleAsync(x => x.PoNo == po.PoNo)).Status);
        Assert.Equal(IvBatchStatuses.New, (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == save.BatchNo)).BatchStatus);
    }

    [Fact]
    public async Task Rollback_rejects_changed_purchase_quantity_before_stock_or_po_write()
    {
        await EnsureActiveStockLedgerAsync();
        var po = await CreatePoAsync(qty: 10m, unitPrice: 3.50m);
        var sut = CreateGrSut(withLedger: true);
        var save = await sut.SaveNewAsync(GrRequest(po, recvQty: 3m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await sut.PostAsync([save.BatchNo])).Succeeded);

        await using (var tamper = await _factory.CreateDbContextAsync())
        {
            var line = await tamper.IvTrxBatchDetails.SingleAsync(d =>
                d.BatchNo == save.BatchNo);
            line.ToPurQty = 1m;
            await tamper.SaveChangesAsync();
        }
        var rejected = await sut.RollbackAsync([save.BatchNo]);
        Assert.False(rejected.Succeeded);
        Assert.Contains("changed before rollback",
            rejected.ErrorMessage ?? string.Empty);
        await using (var unchanged = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(3m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(3m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(IvBatchStatuses.Posted,
                (await unchanged.IvTrxBatches.SingleAsync(b =>
                    b.BatchNo == save.BatchNo)).BatchStatus);
            var line = await unchanged.IvTrxBatchDetails.SingleAsync(d =>
                d.BatchNo == save.BatchNo);
            line.ToPurQty = 3m;
            await unchanged.SaveChangesAsync();
        }
        var rollback = await sut.RollbackAsync([save.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(0m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(0m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);
    }

    [Fact]
    public async Task Backdated_wac_gr_checks_approval_reprices_later_issue_and_restores_po_on_rollback()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotNo = string.Empty,
                IStatus = "ACTIVE", StdQty = 15m, StdUom = "EA",
                TransDate = FixedToday.AddDays(-5)
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                "A100", 15m, 3m);
        }
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.PoOrders.SingleAsync(p => p.PoNo == po.PoNo);
            order.PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var pileId = await ReadPileIdAsync();
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var later = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = string.Empty, Quantity = 4m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
            }]
        });
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await issue.PostAsync([later.BatchNo])).Succeeded);

        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var request = GrRequest(po, recvQty: 5m);
        request.TrxDate = FixedToday.AddDays(-2);
        var saved = await receipt.SaveNewAsync(request);
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        await using (var tamper = await _factory.CreateDbContextAsync())
        {
            var line = await tamper.IvTrxBatchDetails.SingleAsync(d =>
                d.BatchNo == saved.BatchNo);
            line.BaseUnitPrices = 99m;
            await tamper.SaveChangesAsync();
        }
        var rejectedCost = await receipt.PostAsync([saved.BatchNo]);
        Assert.False(rejectedCost.Succeeded);
        await using (var unchanged = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(0m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(11m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
            var line = await unchanged.IvTrxBatchDetails.SingleAsync(d =>
                d.BatchNo == saved.BatchNo);
            line.BaseUnitPrices = 10m;
            await unchanged.SaveChangesAsync();
        }

        var approval = new Mock<IProcurementApprovalGuard>();
        approval.Setup(x => x.LockPublishedPolicyAsync(
                It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        approval.Setup(x => x.LockInstancesAsync(
                It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IEnumerable<(string DocNo, short DocRev)>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        approval.Setup(x => x.AssertPoReceivableAsync(
                It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<short>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Pending approval");
        var unapprovedReceipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true, approval: approval.Object);
        var rejectedApproval = await unapprovedReceipt.PostAsync([saved.BatchNo]);
        Assert.False(rejectedApproval.Succeeded);
        Assert.Contains("needs approval", rejectedApproval.ErrorMessage ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
        approval.Verify(x => x.AssertPoReceivableAsync(
            It.IsAny<AppDbContext>(), "DEMO", "HQ", po.PoNo,
            It.IsAny<short>(), It.IsAny<CancellationToken>()), Times.Once);
        await using (var unchanged = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(0m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(11m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(33m, (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(IvBatchStatuses.New, (await unchanged.IvTrxBatches
                .SingleAsync(b => b.BatchNo == saved.BatchNo)).BatchStatus);
            Assert.Empty(await unchanged.IvTrxHistories
                .Where(h => h.BatchNo == saved.BatchNo).ToListAsync());
        }

        var posted = await receipt.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal(16m, state.OnHandBaseQty);
            Assert.Equal(76m, state.InventoryValue);
            Assert.Equal(16m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            var laterHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == later.BatchNo && h.EntryRole == "ORIGINAL");
            var active = await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [laterHistory]);
            Assert.Equal(19m, active[laterHistory.Id].Sum(f => f.CostAmount));
        }
        await using (var invoiced = await _factory.CreateDbContextAsync())
        {
            var line = await invoiced.PoOrderDetails.SingleAsync();
            line.InvoicedQty = 1m;
            await invoiced.SaveChangesAsync();
        }
        var rejectedRollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.False(rejectedRollback.Succeeded);
        await using (var unchanged = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(5m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(16m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
            var line = await unchanged.PoOrderDetails.SingleAsync();
            line.InvoicedQty = 0m;
            await unchanged.SaveChangesAsync();
        }
        var extraIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = string.Empty, Quantity = 12m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
            }]
        });
        Assert.True(extraIssue.Succeeded, extraIssue.ErrorMessage);
        Assert.True((await issue.PostAsync([extraIssue.BatchNo])).Succeeded);
        var rejectedShortage = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.False(rejectedShortage.Succeeded);
        await using (var unchanged = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(5m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(4m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
        }
        Assert.True((await issue.RollbackAsync([extraIssue.BatchNo])).Succeeded);
        var rollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(11m, (await restored.StockCostStates.SingleAsync()).OnHandBaseQty);
        Assert.Equal(33m, (await restored.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(11m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(0m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);
        var laterRollback = await issue.RollbackAsync([later.BatchNo]);
        Assert.True(laterRollback.Succeeded, laterRollback.ErrorMessage);
        await using var afterIssueRollback = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await afterIssueRollback.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(45m,
            (await afterIssueRollback.StockCostStates.SingleAsync()).InventoryValue);
        var postAfterIssueRollback = await receipt.PostAsync([saved.BatchNo]);
        Assert.True(postAfterIssueRollback.Succeeded,
            postAfterIssueRollback.ErrorMessage);
        var rollbackAfterIssueRollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.True(rollbackAfterIssueRollback.Succeeded,
            rollbackAfterIssueRollback.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(45m, (await final.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(0m, (await final.PoOrderDetails.SingleAsync()).RecvQty);
    }

    private async Task<int> ReadPileIdAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.IvBalLocs.Select(b => b.Id).SingleAsync();
    }

    [Fact]
    public async Task Backdated_wac_gr_preserves_existing_lot_through_post_and_rollback()
    {
        await EnsureActiveStockLedgerAsync();
        int pileId;
        int lotId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var master = await db.IvStockMasters.SingleAsync(m => m.ICode == "A100");
            master.LotControl = true;
            master.ExpiryControl = IvExpiryControlModes.None;
            var lot = new IvLot
            {
                CompanyCode = "DEMO", ICode = "A100", LotNo = "LOT-1",
                ReceiptDate = FixedToday.AddDays(-10), IsActive = true
            };
            db.IvLots.Add(lot);
            await db.SaveChangesAsync();
            lotId = lot.Id;
            var pile = new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotId = lotId,
                LotNo = lot.LotNo, IStatus = "ACTIVE", StdQty = 15m,
                StdUom = "EA", TransDate = FixedToday.AddDays(-5)
            };
            db.IvBalLocs.Add(pile);
            await db.SaveChangesAsync();
            pileId = pile.Id;
            await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                "A100", 15m, 3m);
        }
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.PoOrders.SingleAsync(p => p.PoNo == po.PoNo);
            order.PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var later = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = "LOT-1", Quantity = 4m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
            }]
        });
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await issue.PostAsync([later.BatchNo])).Succeeded);

        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var saved = await receipt.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday.AddDays(-2),
            Lines = [new IvGoodsReceiptLineRequest
            {
                PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo, ToWarehouse = "MAIN",
                ToLocation = "BIN1", ToLotNo = "LOT-1", ToRecvQty = 5m
            }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await receipt.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(16m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(76m, (await db.StockCostStates.SingleAsync()).InventoryValue);
            var receiptHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == saved.BatchNo && h.EntryRole == "ORIGINAL");
            Assert.Equal(lotId, receiptHistory.ToLotId);
            var receiptFact = await db.StockValuationFacts.SingleAsync(f =>
                f.InventoryHistoryId == receiptHistory.Id && f.Direction == 1);
            Assert.Equal(lotId, receiptFact.LotId);
            var laterHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == later.BatchNo && h.EntryRole == "ORIGINAL");
            var activeIssue = await StockReplayValuationGenerationResolver
                .ResolveAsync(db, "DEMO", "HQ", [laterHistory]);
            Assert.Equal(19m, activeIssue[laterHistory.Id].Sum(f => f.CostAmount));
            Assert.All(activeIssue[laterHistory.Id], f => Assert.Equal(lotId, f.LotId));
        }
        var rollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(11m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(lotId, (await restored.IvBalLocs.SingleAsync()).LotId);
        Assert.Equal(0m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);
        Assert.Equal(33m, (await restored.StockCostStates.SingleAsync()).InventoryValue);
        var restoredIssue = await restored.IvTrxHistories.SingleAsync(h =>
            h.BatchNo == later.BatchNo && h.EntryRole == "ORIGINAL");
        var restoredIssueFacts = await StockReplayValuationGenerationResolver
            .ResolveAsync(restored, "DEMO", "HQ", [restoredIssue]);
        Assert.Equal(12m, restoredIssueFacts[restoredIssue.Id]
            .Sum(f => f.CostAmount));
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage, false, 65, 15, 15, 0, 0)]
    [InlineData(StockCostMethods.MovingAverage, true, 56.875, 10, 15, 8.125, 5)]
    [InlineData(StockCostMethods.Fifo, false, 65, 15, 15, 0, 0)]
    [InlineData(StockCostMethods.Fifo, true, 55, 10, 15, 10, 5)]
    [InlineData(StockCostMethods.Standard, false, 52, 19.5, 19.5, 0, 0)]
    [InlineData(StockCostMethods.Standard, true, 45.5, 13, 19.5, 6.5, 6.5)]
    public async Task Backdated_gr_posts_before_the_receipt_that_created_its_lot(
        string costMethod, bool laterIssue, decimal postedValue,
        decimal restoredValue, decimal laterReceiptValue,
        decimal postedIssueValue, decimal restoredIssueValue)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var master = await db.IvStockMasters.SingleAsync(m => m.ICode == "A100");
            master.LotControl = true;
            master.ExpiryControl = IvExpiryControlModes.None;
            if (costMethod == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            else if (costMethod == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db,
                    "A100", 6.5m);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                    "A100", 0m, 6.5m, StockCostMethods.Standard);
            }
            else
                await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                    "A100", 0m, 0m);
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(
            _factory, FixedToday, enableBackdatedReplay: true);
        var later = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN",
                ToLocation = "BIN1", ToLotNo = "LOT-1",
                Quantity = 3m, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", UnitPrice = 5m,
                PriceConfirmed = true,
                CostEvidenceType = InventoryCostEvidenceTypes.ManualApproved,
                CostOverrideReason = "Approved receipt cost",
                ExpiryDate = FixedToday.AddDays(30),
                Reason = "FOUND"
            }]
        });
        Assert.True(later.Succeeded, later.ErrorMessage);
        var laterPost = await receipt.PostAsync([later.BatchNo]);
        Assert.True(laterPost.Succeeded, laterPost.ErrorMessage);
        int lotId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(3m, (await db.IvBalLocs.SingleAsync()).StdQty);
            lotId = (await db.IvLots.SingleAsync()).Id;
        }
        int? issueBatchNo = null;
        if (laterIssue)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var pileId = (await db.IvBalLocs.SingleAsync()).Id;
            var issue = InventoryLedgerTestFixture.CreateMiscIssue(
                _factory, FixedToday, enableBackdatedReplay: true);
            var issued = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100",
                    FrWarehouse = "MAIN", FrLocation = "BIN1",
                    FrLotNo = "LOT-1", Quantity = 1m, Uom = "EA",
                    IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 5m
                }]
            });
            Assert.True(issued.Succeeded, issued.ErrorMessage);
            Assert.True((await issue.PostAsync([issued.BatchNo])).Succeeded);
            issueBatchNo = issued.BatchNo;
        }
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var goodsReceipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var saved = await goodsReceipt.SaveNewAsync(
            new IvGoodsReceiptSaveRequest
            {
                TrxType = IvTrxTypes.GoodsReceive,
                TrxDate = FixedToday.AddDays(-2),
                Lines = [new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo, ToWarehouse = "MAIN",
                    ToLocation = "BIN1", ToLotNo = "LOT-1",
                    ExpiryDate = FixedToday.AddDays(30),
                    ToRecvQty = 5m
                }]
            });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await goodsReceipt.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(laterIssue ? 7m : 8m,
                (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(lotId, (await db.IvBalLocs.SingleAsync()).LotId);
            Assert.Equal(postedValue,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            var history = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == saved.BatchNo && h.EntryRole == "ORIGINAL");
            Assert.Equal(lotId, history.ToLotId);
            var laterHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == later.BatchNo && h.EntryRole == "ORIGINAL");
            Assert.Equal(lotId, laterHistory.ToLotId);
            var activeLater = await StockReplayValuationGenerationResolver
                .ResolveAsync(db, "DEMO", "HQ", [laterHistory]);
            Assert.Equal(laterReceiptValue,
                activeLater[laterHistory.Id].Sum(f => f.CostAmount));
            Assert.All(activeLater[laterHistory.Id], f =>
                Assert.Equal(lotId, f.LotId));
            if (issueBatchNo is int postedIssueBatch)
            {
                var issueHistory = await db.IvTrxHistories.SingleAsync(h =>
                    h.BatchNo == postedIssueBatch && h.EntryRole == "ORIGINAL");
                var activeIssue = await StockReplayValuationGenerationResolver
                    .ResolveAsync(db, "DEMO", "HQ", [issueHistory]);
                Assert.Equal(postedIssueValue,
                    activeIssue[issueHistory.Id].Sum(f => f.CostAmount));
                Assert.All(activeIssue[issueHistory.Id], f =>
                    Assert.Equal(lotId, f.LotId));
            }
        }
        var rollback = await goodsReceipt.RollbackAsync([saved.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(laterIssue ? 2m : 3m,
            (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(lotId, (await restored.IvBalLocs.SingleAsync()).LotId);
        Assert.Equal(restoredValue,
            (await restored.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(0m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);
        var restoredLater = await restored.IvTrxHistories.SingleAsync(h =>
            h.BatchNo == later.BatchNo && h.EntryRole == "ORIGINAL");
        Assert.Equal(lotId, restoredLater.ToLotId);
        var restoredFacts = await StockReplayValuationGenerationResolver
            .ResolveAsync(restored, "DEMO", "HQ", [restoredLater]);
        Assert.Equal(laterReceiptValue,
            restoredFacts[restoredLater.Id].Sum(f => f.CostAmount));
        Assert.All(restoredFacts[restoredLater.Id], f =>
            Assert.Equal(lotId, f.LotId));
        if (issueBatchNo is int restoredIssueBatch)
        {
            var issueHistory = await restored.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == restoredIssueBatch && h.EntryRole == "ORIGINAL");
            var activeIssue = await StockReplayValuationGenerationResolver
                .ResolveAsync(restored, "DEMO", "HQ", [issueHistory]);
            Assert.Equal(restoredIssueValue,
                activeIssue[issueHistory.Id].Sum(f => f.CostAmount));
            Assert.All(activeIssue[issueHistory.Id], f =>
                Assert.Equal(lotId, f.LotId));
        }
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Fifo)]
    [InlineData(StockCostMethods.Standard)]
    public async Task Backdated_gr_rollback_refuses_later_same_lot_issue_that_needs_its_stock(
        string costMethod)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var master = await db.IvStockMasters.SingleAsync(m => m.ICode == "A100");
            master.LotControl = true;
            master.ExpiryControl = IvExpiryControlModes.None;
            if (costMethod == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            else if (costMethod == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db,
                    "A100", 6.5m);
                await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                    "A100", 0m, 6.5m, StockCostMethods.Standard);
            }
            else
                await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                    "A100", 0m, 0m);
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(
            _factory, FixedToday, enableBackdatedReplay: true);
        var later = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN",
                ToLocation = "BIN1", ToLotNo = "LOT-1",
                Quantity = 3m, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", UnitPrice = 5m,
                PriceConfirmed = true,
                CostEvidenceType = InventoryCostEvidenceTypes.ManualApproved,
                CostOverrideReason = "Approved receipt cost",
                ExpiryDate = FixedToday.AddDays(30),
                Reason = "FOUND"
            }]
        });
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await receipt.PostAsync([later.BatchNo])).Succeeded);
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var goodsReceipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var request = GrRequest(po, recvQty: 5m, lotNo: "LOT-1");
        request.TrxDate = FixedToday.AddDays(-2);
        var earlier = await goodsReceipt.SaveNewAsync(request);
        Assert.True(earlier.Succeeded, earlier.ErrorMessage);
        Assert.True((await goodsReceipt.PostAsync([earlier.BatchNo])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = (await db.IvBalLocs.SingleAsync()).Id;
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var issued = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = "LOT-1", Quantity = 4m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 5m
            }]
        });
        Assert.True(issued.Succeeded, issued.ErrorMessage);
        Assert.True((await issue.PostAsync([issued.BatchNo])).Succeeded);

        var rejected = await goodsReceipt.RollbackAsync([earlier.BatchNo]);
        Assert.False(rejected.Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(4m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(IvBatchStatuses.Posted,
                (await db.IvTrxBatches.SingleAsync(b =>
                    b.BatchNo == earlier.BatchNo)).BatchStatus);
            Assert.Equal(IvBatchStatuses.Posted,
                (await db.IvTrxBatches.SingleAsync(b =>
                    b.BatchNo == issued.BatchNo)).BatchStatus);
        }

        Assert.True((await issue.RollbackAsync([issued.BatchNo])).Succeeded);
        if (costMethod == StockCostMethods.Fifo)
        {
            decimal exactCost;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var reversalHistory = await db.IvTrxHistories.SingleAsync(h =>
                    h.BatchNo == issued.BatchNo && h.EntryRole == "REVERSAL");
                var reversalFact = await db.StockValuationFacts.AsNoTracking().SingleAsync(f =>
                    f.InventoryHistoryId == reversalHistory.Id
                    && f.ReversesValuationFactId != null);
                exactCost = reversalFact.CostAmount;
                await db.StockValuationFacts.Where(f => f.Id == reversalFact.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.CostAmount,
                        exactCost + 1m));
            }
            var corruptPair = await goodsReceipt.RollbackAsync([earlier.BatchNo]);
            Assert.False(corruptPair.Succeeded);
            Assert.Contains("FIFO",
                corruptPair.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
                var reversalHistory = await db.IvTrxHistories.SingleAsync(h =>
                    h.BatchNo == issued.BatchNo && h.EntryRole == "REVERSAL");
                var reversalFact = await db.StockValuationFacts.AsNoTracking().SingleAsync(f =>
                    f.InventoryHistoryId == reversalHistory.Id
                    && f.ReversesValuationFactId != null);
                await db.StockValuationFacts.Where(f => f.Id == reversalFact.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.CostAmount,
                        exactCost));
            }
        }
        var restored = await goodsReceipt.RollbackAsync([earlier.BatchNo]);
        Assert.True(restored.Succeeded, restored.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(3m, (await final.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(0m, (await final.PoOrderDetails.SingleAsync()).RecvQty);
    }

    [Theory]
    [InlineData(StockCostMethods.Fifo, 60, 28, 45, 27)]
    [InlineData(StockCostMethods.Standard, 78, 45.5, 52, 52)]
    public async Task Backdated_gr_preserves_existing_lot_with_fifo_or_standard(
        string costMethod, decimal postedValue, decimal restoredValue,
        decimal postedIssueValue, decimal restoredIssueValue)
    {
        await EnsureActiveStockLedgerAsync();
        int pileId;
        int lotId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var master = await db.IvStockMasters.SingleAsync(m => m.ICode == "A100");
            master.LotControl = true;
            master.ExpiryControl = IvExpiryControlModes.None;
            if (costMethod == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            else
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db,
                    "A100", 6.5m);
            }
            var lot = new IvLot
            {
                CompanyCode = "DEMO", ICode = "A100", LotNo = "LOT-1",
                ReceiptDate = FixedToday.AddDays(-10), IsActive = true
            };
            db.IvLots.Add(lot);
            await db.SaveChangesAsync();
            lotId = lot.Id;
            var pile = new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotId = lotId,
                LotNo = lot.LotNo, IStatus = "ACTIVE", StdQty = 15m,
                StdUom = "EA", TransDate = FixedToday.AddDays(-5)
            };
            db.IvBalLocs.Add(pile);
            await db.SaveChangesAsync();
            pileId = pile.Id;
            if (costMethod == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, "A100",
                [
                    new FifoLayerSeed(5m, 3m, new DateTime(2026, 2, 1)),
                    new FifoLayerSeed(10m, 4m, FixedToday.AddDays(-1))
                ]);
            else
                await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                    "A100", 15m, 6.5m, StockCostMethods.Standard);
        }
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var later = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = "LOT-1", Quantity = 8m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
            }]
        });
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await issue.PostAsync([later.BatchNo])).Succeeded);

        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var saved = await receipt.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday.AddDays(-2),
            Lines = [new IvGoodsReceiptLineRequest
            {
                PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo, ToWarehouse = "MAIN",
                ToLocation = "BIN1", ToLotNo = "LOT-1", ToRecvQty = 5m
            }]
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await receipt.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(12m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(postedValue,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
            var receiptHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == saved.BatchNo && h.EntryRole == "ORIGINAL");
            Assert.Equal(lotId, receiptHistory.ToLotId);
            var receiptFact = await db.StockValuationFacts.SingleAsync(f =>
                f.InventoryHistoryId == receiptHistory.Id && f.Direction == 1);
            Assert.Equal(lotId, receiptFact.LotId);
            var laterHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == later.BatchNo && h.EntryRole == "ORIGINAL");
            var activeIssue = await StockReplayValuationGenerationResolver
                .ResolveAsync(db, "DEMO", "HQ", [laterHistory]);
            Assert.Equal(postedIssueValue,
                activeIssue[laterHistory.Id].Sum(f => f.CostAmount));
        }
        var rollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(7m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(lotId, (await restored.IvBalLocs.SingleAsync()).LotId);
        Assert.Equal(0m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);
        Assert.Equal(restoredValue,
            (await restored.StockCostStates.SingleAsync()).InventoryValue);
        var restoredIssue = await restored.IvTrxHistories.SingleAsync(h =>
            h.BatchNo == later.BatchNo && h.EntryRole == "ORIGINAL");
        var restoredFacts = await StockReplayValuationGenerationResolver
            .ResolveAsync(restored, "DEMO", "HQ", [restoredIssue]);
        Assert.Equal(restoredIssueValue,
            restoredFacts[restoredIssue.Id].Sum(f => f.CostAmount));
    }

    [Fact]
    public async Task Backdated_standard_gr_posts_and_rolls_back_with_po_quantity()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotNo = string.Empty,
                IStatus = "ACTIVE", StdQty = 15m, StdUom = "EA",
                TransDate = FixedToday.AddDays(-5)
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db,
                "A100", 6.5m);
            await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                "A100", 15m, 6.5m, StockCostMethods.Standard);
        }
        var pileId = await ReadPileIdAsync();
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var later = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = string.Empty, Quantity = 4m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 6.5m
            }]
        });
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await issue.PostAsync([later.BatchNo])).Succeeded);

        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var request = GrRequest(po, recvQty: 5m);
        request.TrxDate = FixedToday.AddDays(-2);
        var saved = await receipt.SaveNewAsync(request);
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        await using (var tamper = await _factory.CreateDbContextAsync())
        {
            (await tamper.IvTrxBatchDetails.SingleAsync(d =>
                d.BatchNo == saved.BatchNo)).BaseUnitPrices = 99m;
            await tamper.SaveChangesAsync();
        }
        var rejectedCost = await receipt.PostAsync([saved.BatchNo]);
        Assert.False(rejectedCost.Succeeded);
        await using (var unchanged = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(11m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(0m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
            (await unchanged.IvTrxBatchDetails.SingleAsync(d =>
                d.BatchNo == saved.BatchNo)).BaseUnitPrices = 10m;
            await unchanged.SaveChangesAsync();
        }
        var posted = await receipt.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(16m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(16m, (await db.StockCostStates.SingleAsync()).OnHandBaseQty);
            Assert.Equal(104m, (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            var history = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == saved.BatchNo && h.EntryRole == "ORIGINAL");
            Assert.Equal(IvTrxTypes.GoodsReceive, history.TrxType);
            var active = await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [history]);
            Assert.Equal(32.5m, Assert.Single(active[history.Id]).CostAmount);
        }
        await using (var invoiced = await _factory.CreateDbContextAsync())
        {
            (await invoiced.PoOrderDetails.SingleAsync()).InvoicedQty = 1m;
            await invoiced.SaveChangesAsync();
        }
        var rejectedRollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.False(rejectedRollback.Succeeded);
        await using (var unchanged = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(16m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(5m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
            (await unchanged.PoOrderDetails.SingleAsync()).InvoicedQty = 0m;
            await unchanged.SaveChangesAsync();
        }
        var extraIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = string.Empty, Quantity = 12m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 6.5m
            }]
        });
        Assert.True(extraIssue.Succeeded, extraIssue.ErrorMessage);
        Assert.True((await issue.PostAsync([extraIssue.BatchNo])).Succeeded);
        var rejectedShortage = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.False(rejectedShortage.Succeeded);
        await using (var unchanged = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(4m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(5m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
        }
        Assert.True((await issue.RollbackAsync([extraIssue.BatchNo])).Succeeded);
        var rollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(11m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(71.5m, (await restored.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(0m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);
    }

    [Fact]
    public async Task Backdated_standard_gr_keeps_later_uninvoiced_gr_value_and_po_quantity()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db,
                "A100", 6.5m);
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotNo = string.Empty,
                IStatus = "ACTIVE", StdQty = 15m, StdUom = "EA",
                TransDate = FixedToday.AddDays(-5)
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                "A100", 15m, 6.5m, StockCostMethods.Standard);
        }
        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var laterPo = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        var laterGr = await receipt.SaveNewAsync(GrRequest(laterPo, recvQty: 3m));
        Assert.True(laterGr.Succeeded, laterGr.ErrorMessage);
        Assert.True((await receipt.PostAsync([laterGr.BatchNo])).Succeeded);
        var pileId = await ReadPileIdAsync();
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var laterMi = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = string.Empty, Quantity = 4m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 6.5m
            }]
        });
        Assert.True(laterMi.Succeeded, laterMi.ErrorMessage);
        Assert.True((await issue.PostAsync([laterMi.BatchNo])).Succeeded);

        var earlierPo = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync(p =>
                p.PoNo == earlierPo.PoNo)).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var request = GrRequest(earlierPo, recvQty: 5m);
        request.TrxDate = FixedToday.AddDays(-2);
        var earlierGr = await receipt.SaveNewAsync(request);
        Assert.True(earlierGr.Succeeded, earlierGr.ErrorMessage);
        var posted = await receipt.PostAsync([earlierGr.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(19m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(123.5m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync(p =>
                p.PoNo == earlierPo.PoNo)).RecvQty);
            Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync(p =>
                p.PoNo == laterPo.PoNo)).RecvQty);
            var laterHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == laterGr.BatchNo && h.EntryRole == "ORIGINAL");
            var facts = await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [laterHistory]);
            Assert.Equal(19.5m, Assert.Single(facts[laterHistory.Id]).CostAmount);
        }
        var rollback = await receipt.RollbackAsync([earlierGr.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(14m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(91m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync(p =>
                p.PoNo == earlierPo.PoNo)).RecvQty);
            Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync(p =>
                p.PoNo == laterPo.PoNo)).RecvQty);
            (await db.PoOrderDetails.SingleAsync(p =>
                p.PoNo == laterPo.PoNo)).InvoicedQty = 1m;
            await db.SaveChangesAsync();
        }
        var blocked = await receipt.PostAsync([earlierGr.BatchNo]);
        Assert.False(blocked.Succeeded);
        await using var unchanged = await _factory.CreateDbContextAsync();
        Assert.Equal(14m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(0m, (await unchanged.PoOrderDetails.SingleAsync(p =>
            p.PoNo == earlierPo.PoNo)).RecvQty);
        (await unchanged.PoOrderDetails.SingleAsync(p =>
            p.PoNo == laterPo.PoNo)).InvoicedQty = 0m;
        var settledHistory = await unchanged.IvTrxHistories.SingleAsync(h =>
            h.BatchNo == laterGr.BatchNo && h.EntryRole == "ORIGINAL");
        var laterFact = await unchanged.StockValuationFacts.SingleAsync(f =>
            f.InventoryHistoryId == settledHistory.Id
            && f.ReversesValuationFactId == null);
        await unchanged.StockValuationFacts.Where(f => f.Id == laterFact.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.SourceDocumentType,
                IvTrxTypes.MiscellaneousReceipt));
        var blockedProvenance = await receipt.PostAsync([earlierGr.BatchNo]);
        Assert.False(blockedProvenance.Succeeded);
        Assert.Contains("later", blockedProvenance.ErrorMessage,
            StringComparison.OrdinalIgnoreCase);
        await unchanged.StockValuationFacts.Where(f => f.Id == laterFact.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.SourceDocumentType,
                IvTrxTypes.GoodsReceive));
        unchanged.PurchaseReceiptCostSettlements.Add(
            new PurchaseReceiptCostSettlement
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                PiDocNo = "PI-STANDARD-LATER", PiLineNo = 1,
                PoNo = laterPo.PoNo, PoRelNo = laterPo.PoRelNo,
                PoLineNo = laterPo.PoLineNo, ItemCode = "A100",
                ReceiptValuationFactId = laterFact.Id,
                ReceiptInventoryHistoryId = settledHistory.Id,
                ReceiptBatchNo = laterGr.BatchNo,
                SettledBaseQty = 1m,
                StockPostingId = laterFact.StockPostingId,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
        await unchanged.SaveChangesAsync();
        var blockedSettlement = await receipt.PostAsync([earlierGr.BatchNo]);
        Assert.False(blockedSettlement.Succeeded);
        await using var unchangedAfterFailure = await _factory.CreateDbContextAsync();
        Assert.Equal(14m, (await unchangedAfterFailure.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(0m, (await unchangedAfterFailure.PoOrderDetails.SingleAsync(p =>
            p.PoNo == earlierPo.PoNo)).RecvQty);
    }

    [Fact]
    public async Task Backdated_fifo_gr_reprices_later_issue_and_restores_po_on_rollback()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotNo = string.Empty,
                IStatus = "ACTIVE", StdQty = 15m, StdUom = "EA",
                TransDate = FixedToday.AddDays(-1)
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, "A100",
            [
                new FifoLayerSeed(5m, 3m, new DateTime(2026, 2, 1)),
                new FifoLayerSeed(10m, 4m, FixedToday.AddDays(-1))
            ]);
        }
        var pileId = await ReadPileIdAsync();
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var later = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = string.Empty, Quantity = 8m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 999m
            }]
        });
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await issue.PostAsync([later.BatchNo])).Succeeded);

        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var request = GrRequest(po, recvQty: 5m);
        request.TrxDate = FixedToday.AddDays(-2);
        var saved = await receipt.SaveNewAsync(request);
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        await using (var tamper = await _factory.CreateDbContextAsync())
        {
            (await tamper.IvTrxBatchDetails.SingleAsync(d =>
                d.BatchNo == saved.BatchNo)).BaseUnitPrices = 99m;
            await tamper.SaveChangesAsync();
        }
        var rejectedCost = await receipt.PostAsync([saved.BatchNo]);
        Assert.False(rejectedCost.Succeeded);
        await using (var unchanged = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(7m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(0m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
            (await unchanged.IvTrxBatchDetails.SingleAsync(d =>
                d.BatchNo == saved.BatchNo)).BaseUnitPrices = 10m;
            await unchanged.SaveChangesAsync();
        }
        var posted = await receipt.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(12m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(60m, (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            var laterHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == later.BatchNo && h.EntryRole == "ORIGINAL");
            var active = await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [laterHistory]);
            Assert.Equal(45m, active[laterHistory.Id].Sum(f => f.CostAmount));
        }
        await using (var invoiced = await _factory.CreateDbContextAsync())
        {
            (await invoiced.PoOrderDetails.SingleAsync()).InvoicedQty = 1m;
            await invoiced.SaveChangesAsync();
        }
        var rejectedRollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.False(rejectedRollback.Succeeded);
        await using (var unchanged = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(12m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(5m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
            (await unchanged.PoOrderDetails.SingleAsync()).InvoicedQty = 0m;
            await unchanged.SaveChangesAsync();
        }
        var rollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using (var restored = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(7m, (await restored.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(28m, (await restored.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(0m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);
        }
        var repost = await receipt.PostAsync([saved.BatchNo]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await using (var replayed = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(12m, (await replayed.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(60m, (await replayed.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(5m, (await replayed.PoOrderDetails.SingleAsync()).RecvQty);
        }
        var secondRollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.True(secondRollback.Succeeded, secondRollback.ErrorMessage);
        await using var restoredAgain = await _factory.CreateDbContextAsync();
        Assert.Equal(7m, (await restoredAgain.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(28m, (await restoredAgain.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(0m, (await restoredAgain.PoOrderDetails.SingleAsync()).RecvQty);
        var laterRollback = await issue.RollbackAsync([later.BatchNo]);
        Assert.True(laterRollback.Succeeded, laterRollback.ErrorMessage);
        await using var afterIssueRollback = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await afterIssueRollback.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(55m,
            (await afterIssueRollback.StockCostStates.SingleAsync()).InventoryValue);
        var postAfterIssueRollback = await receipt.PostAsync([saved.BatchNo]);
        Assert.True(postAfterIssueRollback.Succeeded,
            postAfterIssueRollback.ErrorMessage);
        var rollbackAfterIssueRollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.True(rollbackAfterIssueRollback.Succeeded,
            rollbackAfterIssueRollback.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(15m, (await final.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(55m, (await final.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(0m, (await final.PoOrderDetails.SingleAsync()).RecvQty);
    }

    [Fact]
    public async Task Backdated_fifo_gr_keeps_later_uninvoiced_gr_and_reprices_issue()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotNo = string.Empty,
                IStatus = "ACTIVE", StdQty = 15m, StdUom = "EA",
                TransDate = FixedToday.AddDays(-1)
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, "A100",
            [
                new FifoLayerSeed(5m, 3m, new DateTime(2026, 2, 1)),
                new FifoLayerSeed(10m, 4m, FixedToday.AddDays(-1))
            ]);
        }
        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var laterPo = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        var laterGr = await receipt.SaveNewAsync(GrRequest(laterPo, recvQty: 3m));
        Assert.True(laterGr.Succeeded, laterGr.ErrorMessage);
        Assert.True((await receipt.PostAsync([laterGr.BatchNo])).Succeeded);
        var pileId = await ReadPileIdAsync();
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var laterMi = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = string.Empty, Quantity = 8m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 999m
            }]
        });
        Assert.True(laterMi.Succeeded, laterMi.ErrorMessage);
        Assert.True((await issue.PostAsync([laterMi.BatchNo])).Succeeded);

        var earlierPo = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync(p =>
                p.PoNo == earlierPo.PoNo)).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var request = GrRequest(earlierPo, recvQty: 5m);
        request.TrxDate = FixedToday.AddDays(-2);
        var earlierGr = await receipt.SaveNewAsync(request);
        Assert.True(earlierGr.Succeeded, earlierGr.ErrorMessage);
        var posted = await receipt.PostAsync([earlierGr.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(15m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(90m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync(p =>
                p.PoNo == earlierPo.PoNo)).RecvQty);
            Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync(p =>
                p.PoNo == laterPo.PoNo)).RecvQty);
            var laterHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == laterGr.BatchNo && h.EntryRole == "ORIGINAL");
            var laterFacts = await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [laterHistory]);
            Assert.Equal(30m, Assert.Single(laterFacts[laterHistory.Id]).CostAmount);
            var issueHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == laterMi.BatchNo && h.EntryRole == "ORIGINAL");
            var issueFacts = await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [issueHistory]);
            Assert.Equal(45m, issueFacts[issueHistory.Id].Sum(f => f.CostAmount));
        }
        var rollback = await receipt.RollbackAsync([earlierGr.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(10m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(58m,
            (await restored.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(0m, (await restored.PoOrderDetails.SingleAsync(p =>
            p.PoNo == earlierPo.PoNo)).RecvQty);
        Assert.Equal(3m, (await restored.PoOrderDetails.SingleAsync(p =>
            p.PoNo == laterPo.PoNo)).RecvQty);
        (await restored.PoOrderDetails.SingleAsync(p =>
            p.PoNo == laterPo.PoNo)).InvoicedQty = 1m;
        await restored.SaveChangesAsync();
        var blockedInvoice = await receipt.PostAsync([earlierGr.BatchNo]);
        Assert.False(blockedInvoice.Succeeded);
        (await restored.PoOrderDetails.SingleAsync(p =>
            p.PoNo == laterPo.PoNo)).InvoicedQty = 0m;
        var settledHistory = await restored.IvTrxHistories.SingleAsync(h =>
            h.BatchNo == laterGr.BatchNo && h.EntryRole == "ORIGINAL");
        var laterFact = await restored.StockValuationFacts.SingleAsync(f =>
            f.InventoryHistoryId == settledHistory.Id
            && f.ReversesValuationFactId == null);
        await restored.StockValuationFacts.Where(f => f.Id == laterFact.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.SourceDocumentType,
                IvTrxTypes.MiscellaneousReceipt));
        var blockedProvenance = await receipt.PostAsync([earlierGr.BatchNo]);
        Assert.False(blockedProvenance.Succeeded);
        Assert.Contains("receipt", blockedProvenance.ErrorMessage,
            StringComparison.OrdinalIgnoreCase);
        await restored.StockValuationFacts.Where(f => f.Id == laterFact.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.SourceDocumentType,
                IvTrxTypes.GoodsReceive));
        restored.PurchaseReceiptCostSettlements.Add(
            new PurchaseReceiptCostSettlement
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                PiDocNo = "PI-FIFO-LATER", PiLineNo = 1,
                PoNo = laterPo.PoNo, PoRelNo = laterPo.PoRelNo,
                PoLineNo = laterPo.PoLineNo, ItemCode = "A100",
                ReceiptValuationFactId = laterFact.Id,
                ReceiptInventoryHistoryId = settledHistory.Id,
                ReceiptBatchNo = laterGr.BatchNo,
                SettledBaseQty = 1m,
                StockPostingId = laterFact.StockPostingId,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
        await restored.SaveChangesAsync();
        var blockedSettlement = await receipt.PostAsync([earlierGr.BatchNo]);
        Assert.False(blockedSettlement.Succeeded);
        await using var unchanged = await _factory.CreateDbContextAsync();
        Assert.Equal(10m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(0m, (await unchanged.PoOrderDetails.SingleAsync(p =>
            p.PoNo == earlierPo.PoNo)).RecvQty);
    }

    [Fact]
    public async Task Backdated_wac_gr_keeps_later_uninvoiced_gr_value_and_reprices_issue()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotNo = string.Empty,
                IStatus = "ACTIVE", StdQty = 15m, StdUom = "EA",
                TransDate = FixedToday.AddDays(-5)
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                "A100", 15m, 3m);
        }
        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var laterPo = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        var laterGr = await receipt.SaveNewAsync(GrRequest(laterPo, recvQty: 3m));
        Assert.True(laterGr.Succeeded, laterGr.ErrorMessage);
        Assert.True((await receipt.PostAsync([laterGr.BatchNo])).Succeeded);
        var pileId = await ReadPileIdAsync();
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var laterMi = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = string.Empty, Quantity = 4m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
            }]
        });
        Assert.True(laterMi.Succeeded, laterMi.ErrorMessage);
        Assert.True((await issue.PostAsync([laterMi.BatchNo])).Succeeded);
        decimal priorValue;
        decimal priorIssueValue;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            priorValue = (await db.StockCostStates.SingleAsync()).InventoryValue;
            var issueHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == laterMi.BatchNo && h.EntryRole == "ORIGINAL");
            var active = await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [issueHistory]);
            priorIssueValue = active[issueHistory.Id].Sum(f => f.CostAmount);
        }

        var earlierPo = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var po = await db.PoOrders.SingleAsync(p => p.PoNo == earlierPo.PoNo);
            po.PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var earlierRequest = GrRequest(earlierPo, recvQty: 5m);
        earlierRequest.TrxDate = FixedToday.AddDays(-2);
        var earlierGr = await receipt.SaveNewAsync(earlierRequest);
        Assert.True(earlierGr.Succeeded, earlierGr.ErrorMessage);
        var posted = await receipt.PostAsync([earlierGr.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(19m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync(p =>
                p.PoNo == earlierPo.PoNo)).RecvQty);
            Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync(p =>
                p.PoNo == laterPo.PoNo)).RecvQty);
            var laterGrHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == laterGr.BatchNo && h.EntryRole == "ORIGINAL");
            var laterFacts = await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [laterGrHistory]);
            Assert.Equal(30m, laterFacts[laterGrHistory.Id].Sum(f => f.CostAmount));
            var issueHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == laterMi.BatchNo && h.EntryRole == "ORIGINAL");
            var active = await StockReplayValuationGenerationResolver.ResolveAsync(
                db, "DEMO", "HQ", [issueHistory]);
            Assert.True(active[issueHistory.Id].Sum(f => f.CostAmount)
                > priorIssueValue);
        }
        var rollback = await receipt.RollbackAsync([earlierGr.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(14m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(priorValue,
            (await restored.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(0m, (await restored.PoOrderDetails.SingleAsync(p =>
            p.PoNo == earlierPo.PoNo)).RecvQty);
        Assert.Equal(3m, (await restored.PoOrderDetails.SingleAsync(p =>
            p.PoNo == laterPo.PoNo)).RecvQty);
        var laterPoLine = await restored.PoOrderDetails.SingleAsync(p =>
            p.PoNo == laterPo.PoNo);
        laterPoLine.InvoicedQty = 1m;
        await restored.SaveChangesAsync();
        var rejectedInvoiceQty = await receipt.PostAsync([earlierGr.BatchNo]);
        Assert.False(rejectedInvoiceQty.Succeeded);
        Assert.Contains("procurement replay",
            rejectedInvoiceQty.ErrorMessage ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
        laterPoLine.InvoicedQty = 0m;
        await restored.SaveChangesAsync();
        var laterHistory = await restored.IvTrxHistories.SingleAsync(h =>
            h.BatchNo == laterGr.BatchNo && h.EntryRole == "ORIGINAL");
        var laterFact = await restored.StockValuationFacts.SingleAsync(f =>
            f.InventoryHistoryId == laterHistory.Id
            && f.ReversesValuationFactId == null);
        restored.PurchaseReceiptCostSettlements.Add(new PurchaseReceiptCostSettlement
        {
            CompanyCode = "DEMO", BranchCode = "HQ",
            PiDocNo = "PI-LATER", PiLineNo = 1,
            PoNo = laterPo.PoNo, PoRelNo = laterPo.PoRelNo,
            PoLineNo = laterPo.PoLineNo, ItemCode = "A100",
            ReceiptValuationFactId = laterFact.Id,
            ReceiptInventoryHistoryId = laterHistory.Id,
            ReceiptBatchNo = laterGr.BatchNo,
            SettledBaseQty = 1m,
            StockPostingId = laterFact.StockPostingId,
            CreatedAtUtc = DateTime.UtcNow,
            CreatedBy = "TEST"
        });
        await restored.SaveChangesAsync();
        var rejectedSettlement = await receipt.PostAsync([earlierGr.BatchNo]);
        Assert.False(rejectedSettlement.Succeeded);
        Assert.Contains("procurement settlement",
            rejectedSettlement.ErrorMessage ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(14m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(0m, (await restored.PoOrderDetails.SingleAsync(p =>
            p.PoNo == earlierPo.PoNo)).RecvQty);
    }

    [Fact]
    public async Task Backdated_wac_gr_uses_approved_historical_foreign_currency_rate()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotNo = string.Empty,
                IStatus = "ACTIVE", StdQty = 15m, StdUom = "EA",
                TransDate = FixedToday.AddDays(-5)
            });
            db.SaCurrencies.Add(new SaCurrency
            {
                CompanyCode = "DEMO", CurrCode = "USD", IsActive = true
            });
            db.SaCurrRates.Add(new SaCurrRate
            {
                CurrCode = "USD", StartDate = FixedToday.AddDays(-10),
                EndDate = FixedToday.AddDays(10),
                HomeCurPerUnit = 2.5d, Status = true
            });
            (await db.PoSuppliers.SingleAsync()).Currency = "USD";
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                "A100", 15m, 3m);
        }
        var pileId = await ReadPileIdAsync();
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var later = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = string.Empty, Quantity = 4m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
            }]
        });
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await issue.PostAsync([later.BatchNo])).Succeeded);
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m,
            currency: "USD");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var request = GrRequest(po, recvQty: 5m);
        request.TrxDate = FixedToday.AddDays(-2);
        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        IvGoodsReceiptOperationResult saved;
        var priorCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture =
                new System.Globalization.CultureInfo("fr-FR");
            saved = await receipt.SaveNewAsync(request);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = priorCulture;
        }
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var line = await db.IvTrxBatchDetails.SingleAsync(d =>
                d.BatchNo == saved.BatchNo);
            Assert.Equal("USD", line.Currency);
            Assert.Equal(25m, line.BaseUnitPrices);
            Assert.EndsWith("RATE=2.5", line.PriceEvidence);
            var rate = await db.SaCurrRates.SingleAsync();
            rate.HomeCurPerUnit = 3d;
            await db.SaveChangesAsync();
        }
        var rejectedRate = await receipt.PostAsync([saved.BatchNo]);
        Assert.False(rejectedRate.Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(11m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            (await db.SaCurrRates.SingleAsync()).HomeCurPerUnit = 2.5d;
            await db.SaveChangesAsync();
        }
        var posted = await receipt.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(16m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(136m, (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
        }
        var rollback = await receipt.RollbackAsync([saved.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(11m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(33m, (await restored.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(0m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);
    }

    [Fact]
    public async Task Pi_allocation_sees_only_its_current_unsealed_gr_replay_root()
    {
        await EnsureActiveStockLedgerAsync();
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        var receipt = CreateGrSut(withLedger: true);
        var first = await receipt.SaveNewAsync(GrRequest(po, recvQty: 4m));
        Assert.True(first.Succeeded, first.ErrorMessage);
        Assert.True((await receipt.PostAsync([first.BatchNo])).Succeeded);
        var second = await receipt.SaveNewAsync(GrRequest(po, recvQty: 3m));
        Assert.True(second.Succeeded, second.ErrorMessage);
        Assert.True((await receipt.PostAsync([second.BatchNo])).Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        var postings = await db.StockPostings
            .Where(p => p.SourceDocumentType == IvTrxTypes.GoodsReceive
                && p.PostingRole == "PRIMARY")
            .OrderBy(p => p.PostingSequence).ToArrayAsync();
        Assert.Equal(2, postings.Length);
        foreach (var posting in postings)
            posting.SealedAtUtc = null;
        await db.SaveChangesAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        var epoch = await db.StockLedgerEpochs.SingleAsync();
        var root = new StockPostingContext(db, epoch, postings[0], "TEST");
        var service = new PurchaseReceiptCostSettlementService();

        PoInvoice Invoice(decimal qty) => new()
        {
            CompanyCode = "DEMO", BranchCode = "HQ", DocNo = "PI-REPLAY",
            Type = PoInvoiceTypes.Invoice, DocDate = FixedToday,
            CurrRate = 1m,
            Details = [new PoInvoiceDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                DocNo = "PI-REPLAY", Line = 1, ICode = "A100",
                StdQty = qty, NetAmount = qty * 10m,
                PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo
            }]
        };

        var defaultResult = await service.AllocateInvoiceAsync(db,
            Invoice(4m), StockCostMethods.MovingAverage,
            postings[0].Id, "TEST");
        Assert.False(defaultResult.Succeeded);
        var tooMuch = await service.AllocateInvoiceAsync(db,
            Invoice(5m), StockCostMethods.MovingAverage,
            postings[0].Id, "TEST", replayRoot: root);
        Assert.False(tooMuch.Succeeded);
        db.ChangeTracker.Clear();
        var ownRoot = await service.AllocateInvoiceAsync(db,
            Invoice(4m), StockCostMethods.MovingAverage,
            postings[0].Id, "TEST", replayRoot: root);
        Assert.True(ownRoot.Succeeded, ownRoot.Error);
        var settlement = Assert.Single(ownRoot.Settlements);
        Assert.Equal(first.BatchNo, settlement.ReceiptBatchNo);
        Assert.Equal(4m, settlement.SettledBaseQty);
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task Backdated_fifo_gr_remaps_zero_variance_pi_on_post_and_rollback()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotNo = string.Empty,
                IStatus = "ACTIVE", StdQty = 15m, StdUom = "EA",
                TransDate = FixedToday.AddDays(-5)
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, "A100",
            [
                new FifoLayerSeed(5m, 3m, new DateTime(2026, 2, 1)),
                new FifoLayerSeed(10m, 4m, FixedToday.AddDays(-1))
            ]);
        }
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var later = await receipt.SaveNewAsync(GrRequest(po, recvQty: 3m));
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await receipt.PostAsync([later.BatchNo])).Succeeded);
        long laterFactId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var laterFact = await db.StockValuationFacts.SingleAsync(f =>
                f.SourceDocumentType == IvTrxTypes.GoodsReceive);
            laterFactId = laterFact.Id;
            Assert.Equal(30m, laterFact.CostAmount);
            (await db.PoOrderDetails.SingleAsync()).InvoicedQty = 3m;
            var invoice = new PoInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                DocNo = "PI-FIFO-GR", Type = PoInvoiceTypes.Invoice,
                Status = PoInvoiceStatuses.Posted, VendorCode = "VEND",
                DocDate = FixedToday, CurrRate = 1m,
                Details =
                [
                    new PoInvoiceDetail
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ",
                        DocNo = "PI-FIFO-GR", Line = 1,
                        ICode = "A100", Qty = 3m, StdQty = 3m,
                        NetAmount = 30m, PoNo = po.PoNo,
                        PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo
                    }
                ]
            };
            db.PoInvoices.Add(invoice);
            db.PurchaseReceiptCostSettlements.Add(
                new PurchaseReceiptCostSettlement
                {
                    CompanyCode = "DEMO", BranchCode = "HQ",
                    PiDocNo = invoice.DocNo, PiLineNo = 1,
                    PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo, ItemCode = "A100",
                    ReceiptValuationFactId = laterFact.Id,
                    ReceiptInventoryHistoryId = laterFact.InventoryHistoryId,
                    ReceiptBatchNo = later.BatchNo,
                    SettledBaseQty = 3m,
                    ReceiptCommercialUnitCost = 10m,
                    ReceiptCommercialBaseAmount = 30m,
                    ReceiptValuationUnitCost = 10m,
                    ReceiptValuationBaseAmount = 30m,
                    AllocatedActualBaseAmount = 30m,
                    StockPostingId = laterFact.StockPostingId,
                    CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
                });
            db.PurchaseCostAdjustments.Add(new PurchaseCostAdjustment
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                AdjustmentType = "PURCHASE_PRICE_VARIANCE",
                SourceDocumentType = "PO_INVOICE",
                SourceDocumentNo = invoice.DocNo,
                SourceDocumentLine = 1,
                PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo, ItemCode = "A100",
                CostMethod = StockCostMethods.Fifo,
                BaseQty = 3m, ActualBaseAmount = 30m,
                ReferenceBaseAmount = 30m,
                CommercialReferenceAmount = 30m,
                StockPostingId = laterFact.StockPostingId,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }
        var pileId = await ReadPileIdAsync();
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var laterIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = string.Empty, Quantity = 8m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 999m
            }]
        });
        Assert.True(laterIssue.Succeeded, laterIssue.ErrorMessage);
        Assert.True((await issue.PostAsync([laterIssue.BatchNo])).Succeeded);
        var request = GrRequest(po, recvQty: 5m);
        request.TrxDate = FixedToday.AddDays(-2);
        var earlier = await receipt.SaveNewAsync(request);
        Assert.True(earlier.Succeeded, earlier.ErrorMessage);
        var posted = await receipt.PostAsync([earlier.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(15m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(90m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(8m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            var issueHistory = await db.IvTrxHistories.SingleAsync(h =>
                h.BatchNo == laterIssue.BatchNo && h.EntryRole == "ORIGINAL");
            var repricedIssue = await StockReplayValuationGenerationResolver
                .ResolveAsync(db, "DEMO", "HQ", [issueHistory]);
            Assert.Equal(45m,
                repricedIssue[issueHistory.Id].Sum(f => f.CostAmount));
            var active = await db.PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == "PI-FIFO-GR"
                    && s.ReversesSettlementId == null
                    && !db.PurchaseReceiptCostSettlements.Any(r =>
                        r.ReversesSettlementId == s.Id)).SingleAsync();
            Assert.NotEqual(laterFactId, active.ReceiptValuationFactId);
            var activeAdjustment = await db.PurchaseCostAdjustments.AsNoTracking()
                .Where(a => a.SourceDocumentNo == "PI-FIFO-GR"
                    && a.ReversesAdjustmentId == null
                    && !db.PurchaseCostAdjustments.Any(r =>
                        r.ReversesAdjustmentId == a.Id)).SingleAsync();
            Assert.Equal(StockCostMethods.Fifo,
                activeAdjustment.CostMethod);
        }
        var rollback = await receipt.RollbackAsync([earlier.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(10m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(58m,
            (await restored.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(3m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);
        var restoredIssueHistory = await restored.IvTrxHistories.SingleAsync(h =>
            h.BatchNo == laterIssue.BatchNo && h.EntryRole == "ORIGINAL");
        var restoredIssue = await StockReplayValuationGenerationResolver
            .ResolveAsync(restored, "DEMO", "HQ", [restoredIssueHistory]);
        Assert.Equal(27m,
            restoredIssue[restoredIssueHistory.Id].Sum(f => f.CostAmount));
        var activeRestored = await restored.PurchaseReceiptCostSettlements
            .AsNoTracking().Where(s => s.PiDocNo == "PI-FIFO-GR"
                && s.ReversesSettlementId == null
                && !restored.PurchaseReceiptCostSettlements.Any(r =>
                    r.ReversesSettlementId == s.Id)).SingleAsync();
        Assert.Equal(laterFactId, activeRestored.ReceiptValuationFactId);
        var restoredAdjustment = await restored.PurchaseCostAdjustments
            .AsNoTracking().Where(a => a.SourceDocumentNo == "PI-FIFO-GR"
                && a.ReversesAdjustmentId == null
                && !restored.PurchaseCostAdjustments.Any(r =>
                    r.ReversesAdjustmentId == a.Id)).SingleAsync();
        Assert.Equal(StockCostMethods.Fifo,
            restoredAdjustment.CostMethod);
        await restored.PoInvoiceDetails
            .Where(d => d.DocNo == "PI-FIFO-GR" && d.Line == 1)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.NetAmount, 33m));
        var rejectedVariance = await receipt.PostAsync([earlier.BatchNo]);
        Assert.False(rejectedVariance.Succeeded);
        Assert.Contains("variance", rejectedVariance.ErrorMessage,
            StringComparison.OrdinalIgnoreCase);
        await using var unchanged = await _factory.CreateDbContextAsync();
        Assert.Equal(10m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(58m,
            (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(3m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(11)]
    public Task Backdated_fifo_gr_remaps_fully_consumed_pi_variance(int invoiceUnitPrice) =>
        ExerciseFifoConsumedGrInvoiceAsync(invoiceUnitPrice, sql: false);

    [Theory]
    [InlineData(9)]
    [InlineData(11)]
    public Task Backdated_fifo_gr_consumed_pi_can_rollback_invoice_first(int invoiceUnitPrice) =>
        ExerciseFifoConsumedGrInvoiceAsync(invoiceUnitPrice, sql: false, invoiceFirst: true);

    [Theory]
    [InlineData("partial-consumption")]
    [InlineData("disabled")]
    [InlineData("draft-note")]
    [InlineData("later-receipt")]
    [InlineData("post-invoice-issue")]
    [InlineData("lot-control")]
    [InlineData("cross-month")]
    [InlineData("changed-invoice-date")]
    [InlineData("changed-invoice-amount")]
    [InlineData("incoming-frozen")]
    public Task Backdated_fifo_gr_consumed_pi_rejects_unsupported_shapes(string scenario) =>
        ExerciseFifoConsumedGrInvoiceAsync(11, sql: false, scenario);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_fifo_gr_remaps_fully_consumed_pi_variance_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseFifoConsumedGrInvoiceAsync(11, sql: true);
    }

    private async Task ExerciseFifoConsumedGrInvoiceAsync(int invoiceUnitPrice, bool sql,
        string? scenario = null, bool invoiceFirst = false)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            if (scenario == "lot-control")
            {
                var master = await db.IvStockMasters.SingleAsync(m => m.ICode == "A100");
                master.LotControl = true;
                master.ExpiryControl = IvExpiryControlModes.None;
                db.IvLots.Add(new IvLot
                {
                    CompanyCode = "DEMO", ICode = "A100", LotNo = "LOT-1",
                    ReceiptDate = FixedToday.AddDays(-6), IsActive = true
                });
                await db.SaveChangesAsync();
            }
        }

        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).PoDate = scenario == "cross-month"
                ? new DateTime(FixedToday.Year, FixedToday.Month, 1).AddDays(-5)
                : FixedToday.AddDays(-5);
            await db.SaveChangesAsync();
        }
        var goods = CreateGrSut(withLedger: true, enableBackdatedReplay: scenario != "disabled",
            qaPhysical: new QaPhysicalHoldAuthorizationService(),
            qaReceipt: new QaReceiptAuthorizationService());
        var laterRequest = GrRequest(po, recvQty: 3m, lotNo: scenario == "lot-control" ? "LOT-1" : null);
        laterRequest.TrxDate = FixedToday.AddDays(-3);
        var later = await goods.SaveNewAsync(laterRequest);
        Assert.True(later.Succeeded, later.ErrorMessage);
        var laterPost = await goods.PostAsync([later.BatchNo]);
        Assert.True(laterPost.Succeeded, laterPost.ErrorMessage);
        var pileId = await ReadPileIdAsync();
        var issues = InventoryLedgerTestFixture.CreateMiscIssue(_factory, FixedToday,
            enableBackdatedReplay: true);
        var issue = await issues.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday.AddDays(-2),
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = scenario == "lot-control" ? "LOT-1" : string.Empty,
                Quantity = scenario == "partial-consumption" ? 2m : 3m, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(issue.Succeeded, issue.ErrorMessage);
        var issuePost = await issues.PostAsync([issue.BatchNo]);
        Assert.True(issuePost.Succeeded, issuePost.ErrorMessage);

        var invoices = CreatePiSut(enableBackdatedReplay: true);
        var invoice = await invoices.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = FixedToday.AddDays(-1),
            VendorCode = "SUP01", InvNo = "SUP-FIFO-CONSUMED", Currency = "MYR", CurrRate = 1m,
            PriceTolerance = 100m,
            Lines = [new PoInvoiceLineRequest
            {
                ICode = "A100", IDesc = "Stock A", Qty = 3m, UnitPrice = invoiceUnitPrice,
                SellingUom = "EA", PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo, TaxGroup = "SR", ItemGlCode = "GLPUR"
            }]
        });
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var piDocNo = invoice.DocNo!;
        var piPost = await invoices.PostAsync([new PoInvoiceKeyedRequest
            { DocNo = piDocNo, RowVersion = invoice.Document!.RowVersion }]);
        Assert.True(piPost.Succeeded, piPost.ErrorMessage);
        if (scenario == "changed-invoice-date")
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.PoInvoices.Where(i => i.DocNo == piDocNo)
                .ExecuteUpdateAsync(u => u.SetProperty(i => i.DocDate, FixedToday));
        }
        if (scenario == "changed-invoice-amount")
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.PoInvoiceDetails.Where(d => d.DocNo == piDocNo)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.NetAmount, d => d.NetAmount + 1m));
        }
        if (scenario == "incoming-frozen")
        {
            await using var db = await _factory.CreateDbContextAsync();
            db.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                IncomingInspectionEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }
        if (scenario == "draft-note")
        {
            var credit = await invoices.SaveNewAsync(new PoInvoiceSaveRequest
            {
                Type = PoInvoiceTypes.CreditNote, DocDate = FixedToday,
                VendorCode = "SUP01", InvNo = piDocNo, Currency = "MYR", CurrRate = 1m,
                PriceTolerance = 100m,
                Lines = [new PoInvoiceLineRequest
                {
                    ICode = "A100", IDesc = "Stock A", Qty = 1m, UnitPrice = invoiceUnitPrice,
                    SellingUom = "EA", PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo, ReferencedInvoiceLineNo = 1,
                    TaxGroup = "SR", ItemGlCode = "GLPUR"
                }]
            });
            Assert.True(credit.Succeeded, credit.ErrorMessage);
        }
        if (scenario is "later-receipt" or "post-invoice-issue")
        {
            var misc = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
            var extra = await misc.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = FixedToday, RefNo = "FIFO-PI-EXTRA",
                Lines = [new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                    Quantity = 1m, UnitPrice = 10m, PriceConfirmed = true,
                    Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
                }]
            });
            Assert.True(extra.Succeeded, extra.ErrorMessage);
            var extraPost = await misc.PostAsync([extra.BatchNo]);
            Assert.True(extraPost.Succeeded, extraPost.ErrorMessage);
            if (scenario == "post-invoice-issue")
            {
                var afterInvoice = await issues.SaveNewAsync(new IvMiscIssueSaveRequest
                {
                    TrxDate = FixedToday,
                    Lines = [new IvMiscIssueLineRequest
                    {
                        FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                        FrLotNo = string.Empty, Quantity = 1m, Uom = "EA", IClassCode = "RAW",
                        IStatus = "ACTIVE", UnitPrice = 10m
                    }]
                });
                Assert.True(afterInvoice.Succeeded, afterInvoice.ErrorMessage);
                var afterPost = await issues.PostAsync([afterInvoice.BatchNo]);
                Assert.True(afterPost.Succeeded, afterPost.ErrorMessage);
            }
        }
        var earlierRequest = GrRequest(po, recvQty: 3m, lotNo: scenario == "lot-control" ? "LOT-1" : null);
        earlierRequest.TrxDate = scenario == "cross-month"
            ? new DateTime(FixedToday.Year, FixedToday.Month, 1).AddDays(-1)
            : FixedToday.AddDays(-4);
        var earlier = await goods.SaveNewAsync(earlierRequest);
        Assert.True(earlier.Succeeded, earlier.ErrorMessage);

        async Task<(int Roots, int Facts, int Settlements, int Adjustments, int Layers, int Uses,
            decimal Qty, decimal Value, decimal Received, decimal Invoiced, string Status)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.AsNoTracking().SingleAsync();
            var poLine = await db.PoOrderDetails.AsNoTracking().SingleAsync();
            return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.PurchaseReceiptCostSettlements.CountAsync(), await db.PurchaseCostAdjustments.CountAsync(),
                await db.StockFifoLayers.CountAsync(), await db.StockFifoLayerConsumptions.CountAsync(),
                state.OnHandBaseQty, state.InventoryValue, poLine.RecvQty, poLine.InvoicedQty,
                (await db.IvTrxBatches.SingleAsync(b => b.BatchNo == earlier.BatchNo)).BatchStatus);
        }

        if (scenario is not null)
        {
            var before = await SnapshotAsync();
            var refused = await goods.PostAsync([earlier.BatchNo]);
            Assert.False(refused.Succeeded, $"Unsupported scenario {scenario} was accepted.");
            Assert.Equal(before, await SnapshotAsync());
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(PoInvoiceStatuses.Posted, (await db.PoInvoices.SingleAsync(i => i.DocNo == piDocNo)).Status);
            return;
        }

        async Task AssertStateAsync(bool inserted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.AsNoTracking().SingleAsync();
            var line = await db.PoOrderDetails.AsNoTracking().SingleAsync();
            var settlement = await db.PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo && s.ReversesSettlementId == null
                    && !db.PurchaseReceiptCostSettlements.Any(r => r.ReversesSettlementId == s.Id))
                .SingleAsync();
            var adjustment = await db.PurchaseCostAdjustments.AsNoTracking()
                .Where(a => a.SourceDocumentNo == piDocNo && a.ReversesAdjustmentId == null
                    && !db.PurchaseCostAdjustments.Any(r => r.ReversesAdjustmentId == a.Id))
                .SingleAsync();
            var history = await db.IvTrxHistories.AsNoTracking().SingleAsync(h =>
                h.BatchNo == (inserted ? earlier.BatchNo : later.BatchNo)
                && h.EntryRole == "ORIGINAL" && !db.IvTrxHistories.Any(r => r.ReversesHistoryId == h.Id));
            Assert.Equal(history.Id, settlement.ReceiptInventoryHistoryId);
            Assert.Equal((3m * (invoiceUnitPrice - 10m), 0m, 3m * (invoiceUnitPrice - 10m)),
                (adjustment.TotalAdjustmentAmount, adjustment.InventoryAdjustmentAmount, adjustment.ConsumedVarianceAmount));
            Assert.Null(adjustment.InventoryAdjustmentFactId);
            Assert.Equal((inserted ? 3m : 0m, inserted ? 30m : 0m),
                (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(inserted ? 3m : 0m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal((inserted ? 6m : 3m, 3m), (line.RecvQty, line.InvoicedQty));
            var snapshot = await StockReplayFifoActiveLayerReader.ReadAsync(db, "DEMO", "HQ", "A100");
            var settledLayer = snapshot.Layers.Single(l => l.OriginFactId == settlement.ReceiptValuationFactId);
            Assert.Equal((0m, 0m), (settledLayer.RemainingQuantity, settledLayer.RemainingValue));
            var consumption = Assert.Single(snapshot.ActiveConsumptions);
            Assert.Equal((settledLayer.LayerId, 3m, 30m), (consumption.LayerId, consumption.Quantity, consumption.Value));
            var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            var close = Assert.Single(db.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()).Entity;
            var closeLine = Assert.Single(close.Lines);
            Assert.Equal((state.OnHandBaseQty, state.InventoryValue), (closeLine.ClosingQty, closeLine.ClosingValue));
        }

        async Task AssertInvoiceBusyAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            await using var db = await _factory.CreateDbContextAsync();
            await using var tx = await db.Database.BeginTransactionAsync();
            const string company = "DEMO";
            const string branch = "HQ";
            var locked = await db.PoInvoices.FromSqlInterpolated($@"
                SELECT * FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK)
                WHERE CompanyCode = {company} AND BranchCode = {branch} AND DocNo = {piDocNo}")
                .AsNoTracking().ToArrayAsync();
            Assert.Single(locked);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = rollback ? await goods.RollbackAsync([earlier.BatchNo])
                : await goods.PostAsync([earlier.BatchNo]);
            Assert.False(result.Succeeded);
            Assert.Contains("busy", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "The GR replay waited on the busy invoice.");
            await tx.RollbackAsync();
            Assert.Equal(before, await SnapshotAsync());
        }

        async Task AssertSealFailureAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            const string constraint = "TestRejectFifoGrPiSeal";
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'GR' OR [SealedAtUtc] IS NULL)");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = rollback ? await goods.RollbackAsync([earlier.BatchNo])
                        : await goods.PostAsync([earlier.BatchNo]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "An injected seal failure must abort the FIFO GR replay.");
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

        async Task SeedIncomingAllocationAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var batch = await db.IvTrxBatches.SingleAsync(b => b.BatchNo == earlier.BatchNo);
            var detail = await db.IvTrxBatchDetails.SingleAsync(d => d.BatchId == batch.Id);
            var delivery = Guid.NewGuid();
            var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 3m };
            var qa = new QaCase
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-FIFO-PI-IN",
                CaseDate = FixedToday, Status = QaCaseStatuses.Closed,
                SourceType = QaSourceTypes.IncomingPreGrn, DeliveryInstanceId = delivery,
                PoNo = detail.PoNo, PoRelNo = detail.PoRelNo, EligibilityNote = QaEligibilityNotes.IncomingGrant,
                CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [line]
            };
            var grant = new QaReceiptGrant
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line, DeliveryInstanceId = delivery,
                LineKey = 1, PoNo = detail.PoNo, PoRelNo = detail.PoRelNo, PoLineNo = detail.PoLineNo,
                ItemCode = "A100", Uom = "EA", AcceptedQty = 3m, Status = QaReceiptGrantStatuses.Open,
                ApprovedAtUtc = DateTime.UtcNow
            };
            grant.Allocations.Add(new QaReceiptAllocation
            {
                CompanyCode = "DEMO", BranchCode = "HQ", Qty = 3m,
                Status = QaReceiptAllocationStatuses.Posted, BatchNo = earlier.BatchNo,
                BatchDetailId = detail.Id, DocumentRevision = detail.DocumentRevision, PostedAtUtc = DateTime.UtcNow
            });
            qa.Grants.Add(grant);
            db.QaCases.Add(qa);
            await db.SaveChangesAsync();
        }

        async Task AssertIncomingAllocationAsync(bool reversed)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var allocation = await db.QaReceiptAllocations.AsNoTracking().SingleAsync();
            var qa = await db.QaCases.AsNoTracking().SingleAsync(c => c.CaseNo == "QA-FIFO-PI-IN");
            Assert.Equal(reversed ? QaReceiptAllocationStatuses.Reversed : QaReceiptAllocationStatuses.Posted,
                allocation.Status);
            Assert.Equal(reversed, allocation.ReversedAtUtc is not null);
            Assert.Equal(reversed ? QaCaseStatuses.Approved : QaCaseStatuses.Closed, qa.Status);
        }

        async Task AssertQaHoldBlocksRollbackAsync()
        {
            long holdId;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                db.QaPolicies.Add(new QaPolicy
                {
                    CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                    PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
                });
                var pile = await db.IvBalLocs.SingleAsync();
                var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 1m };
                var qa = new QaCase
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-FIFO-GR-PI",
                    CaseDate = FixedToday, Status = QaCaseStatuses.Approved,
                    SourceType = QaSourceTypes.InventoryStock, CreatedDate = DateTime.UtcNow,
                    CreatedBy = "TEST", Lines = [line]
                };
                var hold = new QaPhysicalHold
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line, BalLocId = pile.Id,
                    ItemCode = pile.ICode, WarehouseCode = pile.WhCode, LocationCode = pile.LocCode,
                    LotNo = pile.LotNo ?? string.Empty, ItemStatus = pile.IStatus, ReservedBaseQty = 1m,
                    Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold,
                    CreatedAtUtc = DateTime.UtcNow
                };
                qa.PhysicalHolds.Add(hold);
                db.QaCases.Add(qa);
                await db.SaveChangesAsync();
                holdId = hold.Uid;
            }
            var before = await SnapshotAsync();
            var blocked = await goods.RollbackAsync([earlier.BatchNo]);
            Assert.False(blocked.Succeeded);
            Assert.Contains("Quality holds", blocked.ErrorMessage ?? string.Empty);
            Assert.Equal(before, await SnapshotAsync());
            await AssertIncomingAllocationAsync(reversed: false);
            await using var release = await _factory.CreateDbContextAsync();
            var holdRow = await release.QaPhysicalHolds.SingleAsync(h => h.Uid == holdId);
            Assert.Equal((QaLogicalHoldStatuses.Active, 1m), (holdRow.Status, holdRow.ReservedBaseQty));
            holdRow.Status = QaLogicalHoldStatuses.Released;
            holdRow.ReleasedAtUtc = DateTime.UtcNow;
            await release.SaveChangesAsync();
        }

        await AssertStateAsync(inserted: false);
        if (sql)
        {
            await AssertInvoiceBusyAsync(rollback: false);
            await AssertSealFailureAsync(rollback: false);
        }
        for (var cycle = 0; cycle < 2; cycle++)
        {
            if (sql && cycle == 0)
            {
                var posts = await Task.WhenAll(goods.PostAsync([earlier.BatchNo]), goods.PostAsync([earlier.BatchNo]))
                    .WaitAsync(TimeSpan.FromSeconds(45));
                Assert.Contains(posts, x => x.Succeeded);
            }
            else
            {
                var posted = await goods.PostAsync([earlier.BatchNo]);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
            }
            await AssertStateAsync(inserted: true);
            if (sql && cycle == 0)
            {
                await using var db = await _factory.CreateDbContextAsync();
                var batch = await db.IvTrxBatches.SingleAsync(b => b.BatchNo == earlier.BatchNo);
                var documentNo = earlier.BatchNo.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal((1, 0), (batch.PostedCount, batch.RollbackCount));
                Assert.Equal(1, await db.StockPostings.CountAsync(p => p.CompanyCode == "DEMO"
                    && p.BranchCode == "HQ" && p.SourceDocumentType == IvTrxTypes.GoodsReceive
                    && p.SourceDocumentNo == documentNo && p.PostingRole == "PRIMARY" && p.SealedAtUtc != null));
            }
            if (cycle == 0)
            {
                await SeedIncomingAllocationAsync();
                await AssertQaHoldBlocksRollbackAsync();
                if (sql)
                {
                    await AssertInvoiceBusyAsync(rollback: true);
                    await AssertSealFailureAsync(rollback: true);
                    await AssertIncomingAllocationAsync(reversed: false);
                }
            }
            if (sql && cycle == 0)
            {
                var rollbacks = await Task.WhenAll(goods.RollbackAsync([earlier.BatchNo]), goods.RollbackAsync([earlier.BatchNo]))
                    .WaitAsync(TimeSpan.FromSeconds(45));
                Assert.Contains(rollbacks, x => x.Succeeded);
            }
            else
            {
                var rollback = await goods.RollbackAsync([earlier.BatchNo]);
                Assert.True(rollback.Succeeded, rollback.ErrorMessage);
            }
            await AssertStateAsync(inserted: false);
            if (sql && cycle == 0)
            {
                await using var db = await _factory.CreateDbContextAsync();
                var batch = await db.IvTrxBatches.SingleAsync(b => b.BatchNo == earlier.BatchNo);
                var documentNo = earlier.BatchNo.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal((1, 1), (batch.PostedCount, batch.RollbackCount));
                Assert.Equal(1, await db.StockPostings.CountAsync(p => p.CompanyCode == "DEMO"
                    && p.BranchCode == "HQ" && p.SourceDocumentType == IvTrxTypes.GoodsReceive
                    && p.SourceDocumentNo == documentNo && p.PostingRole == "REVERSAL" && p.SealedAtUtc != null));
            }
            if (cycle == 0)
                await AssertIncomingAllocationAsync(reversed: true);
        }

        var currentInvoice = (await invoices.GetAsync(piDocNo)).Document!;
        var invoiceRollback = await invoices.RollbackAsync([new PoInvoiceKeyedRequest
            { DocNo = piDocNo, RowVersion = currentInvoice.RowVersion }]);
        Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            Assert.Equal(0m, SignedPiSettlementQty(await db.PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo).ToArrayAsync()));
        }
        var draftInvoice = (await invoices.GetAsync(piDocNo)).Document!;
        var invoiceRepost = await invoices.PostAsync([new PoInvoiceKeyedRequest
            { DocNo = piDocNo, RowVersion = draftInvoice.RowVersion }]);
        Assert.True(invoiceRepost.Succeeded, invoiceRepost.ErrorMessage);
        await AssertStateAsync(inserted: false);
        if (sql || invoiceFirst)
        {
            var grPost = await goods.PostAsync([earlier.BatchNo]);
            Assert.True(grPost.Succeeded, grPost.ErrorMessage);
            await AssertStateAsync(inserted: true);
            var postedInvoice = (await invoices.GetAsync(piDocNo)).Document!;
            var invoiceFirstRollback = await invoices.RollbackAsync([new PoInvoiceKeyedRequest
                { DocNo = piDocNo, RowVersion = postedInvoice.RowVersion }]);
            Assert.True(invoiceFirstRollback.Succeeded, invoiceFirstRollback.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal((6m, 0m), ((await db.PoOrderDetails.SingleAsync()).RecvQty,
                    (await db.PoOrderDetails.SingleAsync()).InvoicedQty));
                Assert.Equal(0m, SignedPiSettlementQty(await db.PurchaseReceiptCostSettlements.AsNoTracking()
                    .Where(s => s.PiDocNo == piDocNo).ToArrayAsync()));
            }
            var grRollback = await goods.RollbackAsync([earlier.BatchNo]);
            Assert.True(grRollback.Succeeded, grRollback.ErrorMessage);
            var currentDraft = (await invoices.GetAsync(piDocNo)).Document!;
            var finalRepost = await invoices.PostAsync([new PoInvoiceKeyedRequest
                { DocNo = piDocNo, RowVersion = currentDraft.RowVersion }]);
            Assert.True(finalRepost.Succeeded, finalRepost.ErrorMessage);
            await AssertStateAsync(inserted: false);
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(11)]
    public Task Backdated_standard_gr_remaps_posted_pi_variance_across_cost_revisions(
        int invoiceUnitPrice) => ExerciseStandardGrInvoiceVarianceAsync(invoiceUnitPrice, sql: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Backdated_standard_gr_refuses_inconsistent_pi_settlement_adjustment(bool rollback) =>
        ExerciseStandardGrInvoiceVarianceAsync(11, sql: false,
            damageStandardEvidence: true, damageOnRollback: rollback);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_standard_gr_remaps_posted_pi_variance_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseStandardGrInvoiceVarianceAsync(11, sql: true);
    }

    private async Task ExerciseStandardGrInvoiceVarianceAsync(int invoiceUnitPrice, bool sql,
        bool damageStandardEvidence = false, bool damageOnRollback = false)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 5m);
            (await db.ItemStandardCostRevisions.SingleAsync()).EffectiveTo = FixedToday.AddDays(-1);
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 7m,
                effectiveFrom: FixedToday.AddDays(-1));
        }

        var openingService = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var opening = await openingService.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-5), RefNo = "STD-GR-PI-OPENING",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1",
                Quantity = 15m, UnitPrice = 5m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(opening.Succeeded, opening.ErrorMessage);
        var openingPost = await openingService.PostAsync([opening.BatchNo]);
        Assert.True(openingPost.Succeeded, openingPost.ErrorMessage);

        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var goods = CreateGrSut(withLedger: true, enableBackdatedReplay: true,
            qaPhysical: new QaPhysicalHoldAuthorizationService(),
            qaReceipt: new QaReceiptAuthorizationService());
        var later = await goods.SaveNewAsync(GrRequest(po, recvQty: 3m));
        Assert.True(later.Succeeded, later.ErrorMessage);
        var laterPost = await goods.PostAsync([later.BatchNo]);
        Assert.True(laterPost.Succeeded, laterPost.ErrorMessage);

        var invoices = CreatePiSut(enableBackdatedReplay: true);
        var invoice = await invoices.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = FixedToday,
            VendorCode = "SUP01", InvNo = "SUP-STD-REVISION", Currency = "MYR", CurrRate = 1m,
            PriceTolerance = 100m,
            Lines = [new PoInvoiceLineRequest
            {
                ICode = "A100", IDesc = "Stock A", Qty = 3m,
                UnitPrice = invoiceUnitPrice, SellingUom = "EA", PoNo = po.PoNo,
                PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo,
                TaxGroup = "SR", ItemGlCode = "GLPUR"
            }]
        });
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var piDocNo = invoice.DocNo!;
        var piPost = await invoices.PostAsync([new PoInvoiceKeyedRequest
            { DocNo = piDocNo, RowVersion = invoice.Document!.RowVersion }]);
        Assert.True(piPost.Succeeded, piPost.ErrorMessage);

        var request = GrRequest(po, recvQty: 5m);
        request.TrxDate = FixedToday.AddDays(-2);
        var earlier = await goods.SaveNewAsync(request);
        Assert.True(earlier.Succeeded, earlier.ErrorMessage);

        async Task AssertStateAsync(bool inserted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.AsNoTracking().SingleAsync();
            var poLine = await db.PoOrderDetails.AsNoTracking().SingleAsync();
            var settlement = await db.PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo && s.ReversesSettlementId == null
                    && !db.PurchaseReceiptCostSettlements.Any(r => r.ReversesSettlementId == s.Id))
                .SingleAsync();
            var adjustment = await db.PurchaseCostAdjustments.AsNoTracking()
                .Where(a => a.SourceDocumentNo == piDocNo && a.ReversesAdjustmentId == null
                    && !db.PurchaseCostAdjustments.Any(r => r.ReversesAdjustmentId == a.Id))
                .SingleAsync();
            var receiptHistory = await db.IvTrxHistories.AsNoTracking().SingleAsync(h =>
                h.BatchNo == (inserted ? earlier.BatchNo : later.BatchNo)
                && h.EntryRole == "ORIGINAL" && !db.IvTrxHistories.Any(r => r.ReversesHistoryId == h.Id));
            var expectedReference = inserted ? 15m : 21m;
            var expectedVariance = 3m * invoiceUnitPrice - expectedReference;
            Assert.Equal(inserted ? 23m : 18m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal((inserted ? 23m : 18m, inserted ? 121m : 96m),
                (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal((inserted ? 8m : 3m, 3m), (poLine.RecvQty, poLine.InvoicedQty));
            Assert.Equal(receiptHistory.Id, settlement.ReceiptInventoryHistoryId);
            Assert.Equal((3m, expectedReference, 3m * invoiceUnitPrice),
                (settlement.SettledBaseQty, settlement.ReceiptValuationBaseAmount,
                    settlement.AllocatedActualBaseAmount));
            Assert.Equal((expectedVariance, 0m, expectedVariance),
                (adjustment.TotalAdjustmentAmount, adjustment.InventoryAdjustmentAmount,
                    adjustment.ConsumedVarianceAmount));
            Assert.Equal(PoInvoiceStatuses.Posted,
                (await db.PoInvoices.SingleAsync(i => i.DocNo == piDocNo)).Status);
            var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            var snapshot = Assert.Single(db.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()).Entity;
            var snapshotLine = Assert.Single(snapshot.Lines);
            Assert.Equal((state.OnHandBaseQty, state.InventoryValue),
                (snapshotLine.ClosingQty, snapshotLine.ClosingValue));
            var asOf = new StockValuationQueryService(_factory,
                InventoryTenantTestHelper.CreateTenantContext(location: "MAIN"));
            var beforeLaterGr = Assert.Single(await asOf.GetAsOfAsync(FixedToday.AddDays(-2)));
            Assert.Equal((inserted ? 20m : 15m, inserted ? 100m : 75m),
                (beforeLaterGr.BaseQty, beforeLaterGr.InventoryValue));
        }

        async Task<(int Postings, int Facts, int Settlements, int Adjustments, decimal Qty,
            decimal Value, decimal Received, decimal Invoiced, string Status)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.AsNoTracking().SingleAsync();
            var line = await db.PoOrderDetails.AsNoTracking().SingleAsync();
            return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.PurchaseReceiptCostSettlements.CountAsync(), await db.PurchaseCostAdjustments.CountAsync(),
                state.OnHandBaseQty, state.InventoryValue, line.RecvQty, line.InvoicedQty,
                (await db.IvTrxBatches.SingleAsync(b => b.BatchNo == earlier.BatchNo)).BatchStatus);
        }

        async Task AssertSealFailureAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            const string constraint = "TestRejectStdGrPiSeal";
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'GR' OR [SealedAtUtc] IS NULL)");
            try
            {
                var success = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = rollback ? await goods.RollbackAsync([earlier.BatchNo])
                        : await goods.PostAsync([earlier.BatchNo]);
                    success = result.Succeeded;
                });
                Assert.True(error is not null || !success);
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

        async Task AssertDamagedEvidenceIsRefusedAsync(bool rollback)
        {
            await using (var db = await _factory.CreateDbContextAsync())
            {
                // Simulate corrupt legacy evidence while keeping its own PPV arithmetic balanced.
                var changed = await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentNo == piDocNo
                    && a.ReversesAdjustmentId == null
                    && !db.PurchaseCostAdjustments.Any(r => r.ReversesAdjustmentId == a.Id))
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(a => a.ReferenceBaseAmount, a => a.ReferenceBaseAmount - 1m)
                        .SetProperty(a => a.TotalAdjustmentAmount, a => a.TotalAdjustmentAmount + 1m)
                        .SetProperty(a => a.ConsumedVarianceAmount, a => a.ConsumedVarianceAmount + 1m));
                Assert.Equal(1, changed);
            }
            var before = await SnapshotAsync();
            var refused = rollback ? await goods.RollbackAsync([earlier.BatchNo])
                : await goods.PostAsync([earlier.BatchNo]);
            Assert.False(refused.Succeeded);
            Assert.Contains("settlement", refused.ErrorMessage ?? string.Empty,
                StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, await SnapshotAsync());
        }

        await AssertStateAsync(inserted: false);
        if (damageStandardEvidence && !damageOnRollback)
        {
            await AssertDamagedEvidenceIsRefusedAsync(rollback: false);
            return;
        }
        if (sql)
            await AssertSealFailureAsync(rollback: false);
        if (sql)
        {
            var posts = await Task.WhenAll(goods.PostAsync([earlier.BatchNo]), goods.PostAsync([earlier.BatchNo]))
                .WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(posts, x => x.Succeeded);
            Assert.Single(posts, x => !x.Succeeded);
        }
        else
        {
            var posted = await goods.PostAsync([earlier.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        await AssertStateAsync(inserted: true);
        if (damageStandardEvidence && damageOnRollback)
        {
            await AssertDamagedEvidenceIsRefusedAsync(rollback: true);
            return;
        }

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var batch = await db.IvTrxBatches.SingleAsync(b => b.BatchNo == earlier.BatchNo);
            var detail = await db.IvTrxBatchDetails.SingleAsync(d => d.BatchId == batch.Id);
            var delivery = Guid.NewGuid();
            var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 5m };
            var qa = new QaCase
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-STD-GR-PI-IN",
                CaseDate = FixedToday, Status = QaCaseStatuses.Closed,
                SourceType = QaSourceTypes.IncomingPreGrn, DeliveryInstanceId = delivery,
                PoNo = detail.PoNo, PoRelNo = detail.PoRelNo,
                EligibilityNote = QaEligibilityNotes.IncomingGrant,
                CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [line]
            };
            var grant = new QaReceiptGrant
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line,
                DeliveryInstanceId = delivery, LineKey = 1, PoNo = detail.PoNo,
                PoRelNo = detail.PoRelNo, PoLineNo = detail.PoLineNo, ItemCode = "A100",
                Uom = "EA", AcceptedQty = 5m, Status = QaReceiptGrantStatuses.Open,
                ApprovedAtUtc = DateTime.UtcNow
            };
            grant.Allocations.Add(new QaReceiptAllocation
            {
                CompanyCode = "DEMO", BranchCode = "HQ", Qty = 5m,
                Status = QaReceiptAllocationStatuses.Posted, BatchNo = earlier.BatchNo,
                BatchDetailId = detail.Id, DocumentRevision = detail.DocumentRevision,
                PostedAtUtc = DateTime.UtcNow
            });
            qa.Grants.Add(grant);
            db.QaCases.Add(qa);
            await db.SaveChangesAsync();
        }

        async Task AssertIncomingAllocationAsync(bool reversed)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var allocation = await db.QaReceiptAllocations.AsNoTracking().SingleAsync();
            var qa = await db.QaCases.AsNoTracking().SingleAsync(c => c.CaseNo == "QA-STD-GR-PI-IN");
            Assert.Equal(reversed ? QaReceiptAllocationStatuses.Reversed : QaReceiptAllocationStatuses.Posted,
                allocation.Status);
            Assert.Equal(reversed, allocation.ReversedAtUtc is not null);
            Assert.Equal(reversed ? QaCaseStatuses.Approved : QaCaseStatuses.Closed, qa.Status);
        }

        long holdId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
            });
            var pile = await db.IvBalLocs.SingleAsync();
            var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 19m };
            var qa = new QaCase
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-STD-GR-PI",
                CaseDate = FixedToday, Status = QaCaseStatuses.Approved,
                SourceType = QaSourceTypes.InventoryStock, CreatedDate = DateTime.UtcNow,
                CreatedBy = "TEST", Lines = [line]
            };
            var hold = new QaPhysicalHold
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line, BalLocId = pile.Id,
                ItemCode = pile.ICode, WarehouseCode = pile.WhCode, LocationCode = pile.LocCode,
                LotNo = pile.LotNo ?? string.Empty, ItemStatus = pile.IStatus, ReservedBaseQty = 19m,
                Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold,
                CreatedAtUtc = DateTime.UtcNow
            };
            qa.PhysicalHolds.Add(hold);
            db.QaCases.Add(qa);
            await db.SaveChangesAsync();
            holdId = hold.Uid;
        }
        var beforeHold = await SnapshotAsync();
        var held = await goods.RollbackAsync([earlier.BatchNo]);
        Assert.False(held.Succeeded);
        Assert.Contains("Quality holds", held.ErrorMessage ?? string.Empty);
        Assert.Equal(beforeHold, await SnapshotAsync());
        await AssertStateAsync(inserted: true);
        await AssertIncomingAllocationAsync(reversed: false);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var hold = await db.QaPhysicalHolds.SingleAsync(h => h.Uid == holdId);
            Assert.Equal((QaLogicalHoldStatuses.Active, 19m), (hold.Status, hold.ReservedBaseQty));
            hold.Status = QaLogicalHoldStatuses.Released;
            hold.ReleasedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        if (sql)
        {
            await AssertSealFailureAsync(rollback: true);
            await AssertIncomingAllocationAsync(reversed: false);
        }
        if (sql)
        {
            var rollbacks = await Task.WhenAll(goods.RollbackAsync([earlier.BatchNo]), goods.RollbackAsync([earlier.BatchNo]))
                .WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(rollbacks, x => x.Succeeded);
            Assert.Single(rollbacks, x => !x.Succeeded);
        }
        else
        {
            var rollback = await goods.RollbackAsync([earlier.BatchNo]);
            Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        }
        await AssertStateAsync(inserted: false);
        await AssertIncomingAllocationAsync(reversed: true);
        var repost = await goods.PostAsync([earlier.BatchNo]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await AssertStateAsync(inserted: true);
        var rerollback = await goods.RollbackAsync([earlier.BatchNo]);
        Assert.True(rerollback.Succeeded, rerollback.ErrorMessage);
        await AssertStateAsync(inserted: false);

        await using (var db = await _factory.CreateDbContextAsync())
            await db.PoInvoiceDetails.Where(d => d.DocNo == piDocNo)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.NetAmount, 3m * invoiceUnitPrice + 1m));
        var beforeChangedInvoice = await SnapshotAsync();
        var rejected = await goods.PostAsync([earlier.BatchNo]);
        Assert.False(rejected.Succeeded);
        Assert.Equal(beforeChangedInvoice, await SnapshotAsync());
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.PoInvoiceDetails.Where(d => d.DocNo == piDocNo)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.NetAmount, 3m * invoiceUnitPrice));
            (await db.QaPolicies.SingleAsync()).IncomingInspectionEnabled = true;
            await db.SaveChangesAsync();
        }
        var beforeIncomingGate = await SnapshotAsync();
        var blockedIncoming = await goods.PostAsync([earlier.BatchNo]);
        Assert.False(blockedIncoming.Succeeded);
        Assert.Contains("approved incoming quality inspection delivery", blockedIncoming.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeIncomingGate, await SnapshotAsync());
        await AssertIncomingAllocationAsync(reversed: true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task Backdated_standard_gr_remaps_pi_on_post_and_rollback(
        int purchaseVariance)
    {
        var invoiceAmount = 19.5m + purchaseVariance;
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db,
                "A100", 6.5m);
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotNo = string.Empty,
                IStatus = "ACTIVE", StdQty = 15m, StdUom = "EA",
                TransDate = FixedToday.AddDays(-5)
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                "A100", 15m, 6.5m, StockCostMethods.Standard);
        }
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var later = await receipt.SaveNewAsync(GrRequest(po, recvQty: 3m));
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await receipt.PostAsync([later.BatchNo])).Succeeded);
        long laterFactId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var laterFact = await db.StockValuationFacts.SingleAsync(f =>
                f.SourceDocumentType == IvTrxTypes.GoodsReceive);
            laterFactId = laterFact.Id;
            Assert.Equal(19.5m, laterFact.CostAmount);
            (await db.PoOrderDetails.SingleAsync()).InvoicedQty = 3m;
            var invoice = new PoInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                DocNo = "PI-STANDARD-GR", Type = PoInvoiceTypes.Invoice,
                Status = PoInvoiceStatuses.Posted, VendorCode = "VEND",
                DocDate = FixedToday, CurrRate = 1m,
                Details =
                [
                    new PoInvoiceDetail
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ",
                        DocNo = "PI-STANDARD-GR", Line = 1,
                        ICode = "A100", Qty = 3m, StdQty = 3m,
                        NetAmount = invoiceAmount, PoNo = po.PoNo,
                        PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo
                    }
                ]
            };
            db.PoInvoices.Add(invoice);
            db.PurchaseReceiptCostSettlements.Add(
                new PurchaseReceiptCostSettlement
                {
                    CompanyCode = "DEMO", BranchCode = "HQ",
                    PiDocNo = invoice.DocNo, PiLineNo = 1,
                    PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo, ItemCode = "A100",
                    ReceiptValuationFactId = laterFact.Id,
                    ReceiptInventoryHistoryId = laterFact.InventoryHistoryId,
                    ReceiptBatchNo = later.BatchNo,
                    SettledBaseQty = 3m,
                    ReceiptCommercialUnitCost = 10m,
                    ReceiptCommercialBaseAmount = 30m,
                    ReceiptValuationUnitCost = 6.5m,
                    ReceiptValuationBaseAmount = 19.5m,
                    AllocatedActualBaseAmount = invoiceAmount,
                    CommercialVarianceAmount = invoiceAmount - 30m,
                    ValuationVarianceAmount = purchaseVariance,
                    StockPostingId = laterFact.StockPostingId,
                    CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
                });
            db.PurchaseCostAdjustments.Add(new PurchaseCostAdjustment
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                AdjustmentType = "PURCHASE_PRICE_VARIANCE",
                SourceDocumentType = "PO_INVOICE",
                SourceDocumentNo = invoice.DocNo,
                SourceDocumentLine = 1,
                PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo, ItemCode = "A100",
                CostMethod = StockCostMethods.Standard,
                BaseQty = 3m, ActualBaseAmount = invoiceAmount,
                ReferenceBaseAmount = 19.5m,
                CommercialReferenceAmount = 30m,
                TotalAdjustmentAmount = purchaseVariance,
                ConsumedVarianceAmount = purchaseVariance,
                StockPostingId = laterFact.StockPostingId,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }
        var request = GrRequest(po, recvQty: 5m);
        request.TrxDate = FixedToday.AddDays(-2);
        var earlier = await receipt.SaveNewAsync(request);
        Assert.True(earlier.Succeeded, earlier.ErrorMessage);
        var posted = await receipt.PostAsync([earlier.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(23m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(149.5m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(8m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            var active = await db.PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == "PI-STANDARD-GR"
                    && s.ReversesSettlementId == null
                    && !db.PurchaseReceiptCostSettlements.Any(r =>
                        r.ReversesSettlementId == s.Id)).SingleAsync();
            Assert.NotEqual(laterFactId, active.ReceiptValuationFactId);
            Assert.Equal(19.5m, active.ReceiptValuationBaseAmount);
            Assert.Equal(30m, active.ReceiptCommercialBaseAmount);
            Assert.Equal(invoiceAmount, active.AllocatedActualBaseAmount);
            var activeAdjustment = await db.PurchaseCostAdjustments.AsNoTracking()
                .Where(a => a.SourceDocumentNo == "PI-STANDARD-GR"
                    && a.ReversesAdjustmentId == null
                    && !db.PurchaseCostAdjustments.Any(r =>
                        r.ReversesAdjustmentId == a.Id)).SingleAsync();
            Assert.Equal(purchaseVariance,
                activeAdjustment.TotalAdjustmentAmount);
            Assert.Equal(0m,
                activeAdjustment.InventoryAdjustmentAmount);
            Assert.Equal(purchaseVariance,
                activeAdjustment.ConsumedVarianceAmount);
        }
        var rollback = await receipt.RollbackAsync([earlier.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(18m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(117m,
            (await restored.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(3m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);
        var activeRestored = await restored.PurchaseReceiptCostSettlements
            .AsNoTracking().Where(s => s.PiDocNo == "PI-STANDARD-GR"
                && s.ReversesSettlementId == null
                && !restored.PurchaseReceiptCostSettlements.Any(r =>
                    r.ReversesSettlementId == s.Id)).SingleAsync();
        Assert.Equal(laterFactId, activeRestored.ReceiptValuationFactId);
        Assert.Equal(invoiceAmount, activeRestored.AllocatedActualBaseAmount);
        var restoredAdjustment = await restored.PurchaseCostAdjustments
            .AsNoTracking().Where(a => a.SourceDocumentNo == "PI-STANDARD-GR"
                && a.ReversesAdjustmentId == null
                && !restored.PurchaseCostAdjustments.Any(r =>
                    r.ReversesAdjustmentId == a.Id)).SingleAsync();
        Assert.Equal(purchaseVariance,
            restoredAdjustment.TotalAdjustmentAmount);
        Assert.Equal(0m,
            restoredAdjustment.InventoryAdjustmentAmount);
        await restored.PoInvoiceDetails
            .Where(d => d.DocNo == "PI-STANDARD-GR" && d.Line == 1)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.NetAmount,
                invoiceAmount + 3m));
        var rejectedVariance = await receipt.PostAsync([earlier.BatchNo]);
        Assert.False(rejectedVariance.Succeeded);
        Assert.Contains("variance", rejectedVariance.ErrorMessage,
            StringComparison.OrdinalIgnoreCase);
        await using var unchanged = await _factory.CreateDbContextAsync();
        Assert.Equal(18m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(117m,
            (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(3m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
    }

    [Theory]
    [InlineData(10, 5.434783, 119.565217)]
    [InlineData(1, 3.478261, 76.521739)]
    public Task Backdated_wac_misc_receipt_replays_after_value_neutral_purchase_invoice(
        decimal receiptUnitCost, decimal repricedIssueCost, decimal repricedValue) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(receiptUnitCost, repricedIssueCost, repricedValue);

    [Theory]
    [InlineData(11, 5.565217, 122.434783)]
    [InlineData(9, 5.304348, 116.695652)]
    public Task Backdated_wac_misc_receipt_replays_fully_capitalized_invoice_variance(
        decimal invoiceUnitPrice, decimal repricedIssueCost, decimal repricedValue) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, repricedIssueCost, repricedValue,
            invoiceUnitPrice: invoiceUnitPrice, allowFullyCapitalizedVariance: true, rollbackInvoiceFirst: true);

    [Fact]
    public Task Backdated_wac_misc_receipt_replays_issue_before_same_day_invoice_variance() =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 5.584783m, 106.110868m,
            invoiceUnitPrice: 11m, allowFullyCapitalizedVariance: true, priorIssueQuantity: 3m);

    [Fact]
    public Task Backdated_purchase_invoice_price_variance_rejects_later_active_issue() =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedInvoicePosting: true);

    [Theory]
    [InlineData(true, true, 11)]
    [InlineData(true, true, 9)]
    [InlineData(false, true, 11)]
    [InlineData(false, false, 11)]
    public Task Backdated_purchase_invoice_with_later_issue_uses_historical_consumed_variance(
        bool enabled, bool consumedBeforeInvoice, decimal invoicePrice) =>
        ExerciseHistoricalConsumedInvoiceAsync(enabled, consumedBeforeInvoice, invoicePrice);

    [Fact]
    public Task Backdated_consumed_invoice_rejects_change_after_planning() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, true, 11m, changeAfterPlanning: true);

    [Fact]
    public Task Backdated_consumed_invoice_rejects_cost_policy_change_in_later_tail() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, true, 11m, changeCostPolicy: true);

    [Fact]
    public Task Backdated_consumed_invoice_rejects_receipt_with_inconsistent_time() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, true, 11m, changeReceiptTime: true);

    [Fact]
    public Task Backdated_consumed_invoice_rejects_damaged_receipt_cost() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, true, 11m, changeReceiptCost: true);

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Backdated_purchase_invoice_reprices_later_issue_and_rollback(decimal invoicePrice) =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, invoicePrice, expectIssueReplay: true);

    [Theory]
    [InlineData(StockCostMethods.MovingAverage, 12, false)]
    [InlineData(StockCostMethods.Standard, 12, false)]
    [InlineData(StockCostMethods.Fifo, 12, false)]
    [InlineData(StockCostMethods.Fifo, 8, false)]
    [InlineData(StockCostMethods.Fifo, 12, true)]
    [InlineData(StockCostMethods.Fifo, 8, true)]
    public Task Active_multi_line_legacy_credit_reconciles_close_and_rollback(string method, decimal invoicePrice, bool fullCredit) =>
        ExerciseActiveMultiLineLegacyCreditAsync(method, forceCloseRace: false, rollbackAtClose: false, invoicePrice: invoicePrice, fullCredit: fullCredit);

    [Fact]
    public async Task Fifo_partial_legacy_credit_reconciles_partly_consumed_receipt()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.StockCostPolicyRevisions.SingleAsync()).CostMethod = StockCostMethods.Fifo;
            await db.SaveChangesAsync();
        }
        var po = await CreatePoAsync(qty: 5m, unitPrice: 10m);
        var goods = CreateGrSut(withLedger: true);
        var receipt = await goods.SaveNewAsync(GrRequest(po, recvQty: 5m));
        Assert.True(receipt.Succeeded, receipt.ErrorMessage);
        var received = await goods.PostAsync([receipt.BatchNo]);
        Assert.True(received.Succeeded, received.ErrorMessage);
        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = (await db.IvBalLocs.SingleAsync()).Id;
        var issueDate = FixedToday.AddDays(1);
        var issues = InventoryLedgerTestFixture.CreateMiscIssue(_factory, issueDate);
        var issue = await issues.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = issueDate,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(issue.Succeeded, issue.ErrorMessage);
        var issued = await issues.PostAsync([issue.BatchNo]);
        Assert.True(issued.Succeeded, issued.ErrorMessage);
        var invoiceDate = FixedToday.AddDays(2);
        var invoices = CreatePiSut(postingToday: invoiceDate);
        var invoice = await invoices.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = invoiceDate, VendorCode = "SUP01",
            InvNo = "PARTIAL-FIFO-INV", Currency = "MYR", CurrRate = 1m, PriceTolerance = 25m,
            Lines = [new PoInvoiceLineRequest
            {
                ICode = "A100", Qty = 5m, UnitPrice = 12m, SellingUom = "EA", PoNo = po.PoNo,
                PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo, TaxGroup = "SR", ItemGlCode = "GLPUR"
            }]
        });
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var invoiced = await invoices.PostAsync([new PoInvoiceKeyedRequest { DocNo = invoice.DocNo!, RowVersion = invoice.Document!.RowVersion }]);
        Assert.True(invoiced.Succeeded, invoiced.ErrorMessage);
        var credit = await invoices.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.CreditNote, DocDate = invoiceDate, VendorCode = "SUP01",
            InvNo = invoice.DocNo, Currency = "MYR", CurrRate = 1m, PriceTolerance = 25m,
            Lines = [new PoInvoiceLineRequest
            {
                ICode = "A100", Qty = 2m, UnitPrice = 12m, SellingUom = "EA", PoNo = po.PoNo,
                PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo, ReferencedInvoiceLineNo = 1,
                TaxGroup = "SR", ItemGlCode = "GLPUR"
            }]
        });
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var current = (await invoices.GetAsync(credit.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
        }
        async Task AssertStateAsync(bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var expectedValue = posted ? 33.6m : 36m;
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((3m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "A100").ToArrayAsync();
            Assert.Equal((3m, expectedValue), (layers.Sum(l => l.RemainingQty), layers.Sum(l => l.RemainingValue)));
            Assert.Equal(3m, (await db.IvBalLocs.SingleAsync(b => b.Id == pileId)).StdQty);
            Assert.Equal(posted ? 3m : 5m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == po.PoNo)).InvoicedQty);
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issue.BatchNo && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(20m, active.Sum(f => f.CostAmount));
            if (posted)
            {
                var adjustment = await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentType == "PO_INVOICE_CN"
                        && a.SourceDocumentNo == credit.DocNo).OrderByDescending(a => a.Id).FirstAsync();
                Assert.Equal((-4m, -2.4m, -1.6m),
                    (adjustment.TotalAdjustmentAmount, adjustment.InventoryAdjustmentAmount, adjustment.ConsumedVarianceAmount));
            }
        }
        await AssertStateAsync(false);
        int postingsBefore;
        int factsBefore;
        long adjustmentId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            postingsBefore = await db.StockPostings.CountAsync();
            factsBefore = await db.StockValuationFacts.CountAsync();
            adjustmentId = await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentType == "PO_INVOICE"
                    && a.SourceDocumentNo == invoice.DocNo && a.ReversesAdjustmentId == null)
                .Select(a => a.Id).SingleAsync();
            await db.PurchaseCostAdjustments.Where(a => a.Id == adjustmentId)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.BaseQty, 4m));
        }
        try
        {
            var refused = await invoices.PostAsync([await KeyAsync()]);
            Assert.False(refused.Succeeded);
            Assert.Contains("does not match", refused.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            await using var db = await _factory.CreateDbContextAsync();
            Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(i => i.DocNo == credit.DocNo)).Status);
            Assert.Equal(postingsBefore, await db.StockPostings.CountAsync());
            Assert.Equal(factsBefore, await db.StockValuationFacts.CountAsync());
            Assert.Equal(5m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == po.PoNo)).InvoicedQty);
        }
        finally
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.PurchaseCostAdjustments.Where(a => a.Id == adjustmentId)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.BaseQty, 5m));
        }
        await AssertStateAsync(false);
        var posted = await invoices.PostAsync([await KeyAsync()]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await AssertStateAsync(true);
        var rollback = await invoices.RollbackAsync([await KeyAsync()]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await AssertStateAsync(false);
        var repost = await invoices.PostAsync([await KeyAsync()]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await AssertStateAsync(true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_active_wac_multi_line_legacy_credit_post_waits_for_close()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseActiveMultiLineLegacyCreditAsync(StockCostMethods.MovingAverage, forceCloseRace: true, rollbackAtClose: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_active_wac_multi_line_legacy_credit_rollback_waits_for_close()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseActiveMultiLineLegacyCreditAsync(StockCostMethods.MovingAverage, forceCloseRace: true, rollbackAtClose: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_active_standard_multi_line_legacy_credit_post_waits_for_close()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseActiveMultiLineLegacyCreditAsync(StockCostMethods.Standard, forceCloseRace: true, rollbackAtClose: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_active_standard_multi_line_legacy_credit_rollback_waits_for_close()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseActiveMultiLineLegacyCreditAsync(StockCostMethods.Standard, forceCloseRace: true, rollbackAtClose: true, invoicePrice: 8m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_active_fifo_multi_line_legacy_credit_post_waits_for_close()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseActiveMultiLineLegacyCreditAsync(StockCostMethods.Fifo, forceCloseRace: true, rollbackAtClose: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_active_fifo_multi_line_legacy_credit_rollback_waits_for_close()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseActiveMultiLineLegacyCreditAsync(StockCostMethods.Fifo, forceCloseRace: true, rollbackAtClose: true, invoicePrice: 8m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_fifo_partial_legacy_credit_reconciles_partly_consumed_receipt()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await Fifo_partial_legacy_credit_reconciles_partly_consumed_receipt();
    }

    private async Task ExerciseActiveMultiLineLegacyCreditAsync(string method, bool forceCloseRace, bool rollbackAtClose,
        decimal invoicePrice = 12m, bool fullCredit = false)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.StockCostPolicyRevisions.SingleAsync()).CostMethod = method;
            if (method == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            await db.SaveChangesAsync();
        }
        var firstPo = await CreatePoAsync(qty: 5m, unitPrice: 10m);
        var secondPo = await CreatePoAsync(qty: 5m, unitPrice: 10m);
        var goods = CreateGrSut(withLedger: true);
        foreach (var po in new[] { firstPo, secondPo })
        {
            var receipt = await goods.SaveNewAsync(GrRequest(po, recvQty: 5m));
            Assert.True(receipt.Succeeded, receipt.ErrorMessage);
            var received = await goods.PostAsync([receipt.BatchNo]);
            Assert.True(received.Succeeded, received.ErrorMessage);
        }
        var invoices = CreatePiSut();
        var invoice = await invoices.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = FixedToday, VendorCode = "SUP01",
            InvNo = "MULTI-CREDIT-INV", Currency = "MYR", CurrRate = 1m, PriceTolerance = 25m,
            Lines = new[] { firstPo, secondPo }.Select(po => new PoInvoiceLineRequest
            {
                ICode = "A100", IDesc = "Stock A", Qty = 5m, UnitPrice = invoicePrice, SellingUom = "EA",
                PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo, TaxGroup = "SR", ItemGlCode = "GLPUR"
            }).ToArray()
        });
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var invoicePost = await invoices.PostAsync([new PoInvoiceKeyedRequest { DocNo = invoice.DocNo!, RowVersion = invoice.Document!.RowVersion }]);
        Assert.True(invoicePost.Succeeded, invoicePost.ErrorMessage);
        var credit = await invoices.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.CreditNote, DocDate = FixedToday, VendorCode = "SUP01",
            InvNo = invoice.DocNo, Currency = "MYR", CurrRate = 1m, PriceTolerance = 25m,
            Lines = new[] { firstPo, secondPo }.Select((po, index) => new PoInvoiceLineRequest
            {
                ICode = "A100", IDesc = "Stock A", Qty = fullCredit ? 5m : index == 0 ? 2m : 3m, UnitPrice = invoicePrice,
                SellingUom = "EA", PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo,
                ReferencedInvoiceLineNo = (short)(index + 1), TaxGroup = "SR", ItemGlCode = "GLPUR"
            }).ToArray()
        });
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        async Task<PoInvoiceKeyedRequest> CreditKeyAsync()
        {
            var current = (await invoices.GetAsync(credit.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
        }
        async Task AssertStateAsync(bool posted, int expectedPostings)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            var creditedQty = fullCredit ? 10m : 5m;
            var expectedValue = method == StockCostMethods.Standard ? 100m
                : 100m + (invoicePrice - 10m) * (posted ? 10m - creditedQty : 10m);
            Assert.Equal(10m, state.OnHandBaseQty);
            Assert.Equal(expectedValue, state.InventoryValue);
            Assert.Equal(10m, (await db.IvBalLocs.Where(x => x.ICode == "A100").ToArrayAsync()).Sum(x => x.StdQty));
            Assert.Equal(posted ? fullCredit ? 0m : 3m : 5m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == firstPo.PoNo)).InvoicedQty);
            Assert.Equal(posted ? fullCredit ? 0m : 2m : 5m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == secondPo.PoNo)).InvoicedQty);
            Assert.Equal(posted ? 10m - creditedQty : 10m, SignedPiSettlementQty(await db.PurchaseReceiptCostSettlements.ToArrayAsync()));
            Assert.Equal(posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await db.PoInvoices.SingleAsync(i => i.DocNo == credit.DocNo)).Status);
            var postings = await db.StockPostings.Where(p => p.SourceDocumentType == "PO_INVOICE_CN" && p.SourceDocumentId == credit.DocNo).ToArrayAsync();
            Assert.Equal(expectedPostings, postings.Length);
            Assert.All(postings, p => Assert.NotNull(p.SealedAtUtc));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "A100").ToArrayAsync();
                Assert.Equal(10m, layers.Sum(l => l.RemainingQty));
                Assert.Equal(expectedValue, layers.Sum(l => l.RemainingValue));
            }
            if (method == StockCostMethods.Standard)
            {
                var adjustments = await db.PurchaseCostAdjustments.Where(a => a.ItemCode == "A100").ToArrayAsync();
                Assert.Equal((invoicePrice - 10m) * (posted ? 10m - creditedQty : 10m), adjustments.Sum(a => a.ConsumedVarianceAmount));
                Assert.Equal(0m, adjustments.Sum(a => a.InventoryAdjustmentAmount));
            }
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var from = new DateTime(2026, 9, 1);
        var to = new DateTime(2026, 9, 30);
        var initiallyPosted = !forceCloseRace || rollbackAtClose;
        if (initiallyPosted)
        {
            var posted = await invoices.PostAsync([await CreditKeyAsync()]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        await AssertStateAsync(initiallyPosted, initiallyPosted ? 1 : 0);
        if (forceCloseRace)
        {
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeTask = Task.Run(async () =>
            {
                using var observer = BranchStockTransactionLock.Observe(_ =>
                {
                    acquired.TrySetResult();
                    if (!release.Task.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The active credit close test was not released.");
                });
                return await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = from, PeriodTo = to });
            });
            Task<PoInvoiceOperationResult>? operation = null;
            var waited = false;
            try
            {
                await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
                var key = await CreditKeyAsync();
                operation = rollbackAtClose ? invoices.RollbackAsync([key]) : invoices.PostAsync([key]);
                await Task.Delay(500);
                waited = !operation.IsCompleted;
            }
            finally { release.TrySetResult(); }
            var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(45));
            Assert.True(closed.Succeeded, closed.ErrorMessage);
            Assert.NotNull(operation);
            var refused = await operation.WaitAsync(TimeSpan.FromSeconds(45));
            Assert.True(waited, "The active credit operation must wait for close.");
            Assert.False(refused.Succeeded);
            Assert.Contains("closed", refused.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = from, PeriodTo = to });
            Assert.True(closed.Succeeded, closed.ErrorMessage);
            var refused = await invoices.RollbackAsync([await CreditKeyAsync()]);
            Assert.False(refused.Succeeded);
            Assert.Contains("closed", refused.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        }
        await AssertStateAsync(initiallyPosted, initiallyPosted ? 1 : 0);
        async Task AssertSnapshotAsync(int revision, bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var snapshot = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            var line = Assert.Single(snapshot.Lines, l => l.ItemCode == "A100");
            Assert.Equal(10m, line.ClosingQty);
            var creditedQty = fullCredit ? 10m : 5m;
            Assert.Equal(method == StockCostMethods.Standard ? 100m
                : 100m + (invoicePrice - 10m) * (posted ? 10m - creditedQty : 10m), line.ClosingValue);
        }
        await AssertSnapshotAsync(1, initiallyPosted);
        var list = await close.ListAsync();
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == from);
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify purchase credit" });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        if (!initiallyPosted)
        {
            var posted = await invoices.PostAsync([await CreditKeyAsync()]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
        }
        await AssertStateAsync(true, 1);
        var rolledBack = await invoices.RollbackAsync([await CreditKeyAsync()]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await AssertStateAsync(false, 2);
        var reposted = await invoices.PostAsync([await CreditKeyAsync()]);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await AssertStateAsync(true, 3);
        var reclosed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = from, PeriodTo = to });
        Assert.True(reclosed.Succeeded, reclosed.ErrorMessage);
        await AssertSnapshotAsync(1, initiallyPosted);
        await AssertSnapshotAsync(2, posted: true);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public Task Active_multi_line_purchase_invoice_reconciles_close_and_rollback(string method) =>
        ExerciseActiveMultiLinePurchaseInvoiceAsync(method, forceCloseRace: false, rollbackAtClose: false);

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Backdated_multi_line_purchase_invoice_with_later_issue_remains_blocked(string method)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.StockCostPolicyRevisions.SingleAsync()).CostMethod = method;
            await db.SaveChangesAsync();
        }
        var firstPo = await CreatePoAsync(qty: 5m, unitPrice: 10m);
        var secondPo = await CreatePoAsync(qty: 5m, unitPrice: 10m);
        var goods = CreateGrSut(withLedger: true);
        foreach (var po in new[] { firstPo, secondPo })
        {
            var receipt = await goods.SaveNewAsync(GrRequest(po, recvQty: 5m));
            Assert.True(receipt.Succeeded, receipt.ErrorMessage);
            var received = await goods.PostAsync([receipt.BatchNo]);
            Assert.True(received.Succeeded, received.ErrorMessage);
        }
        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = (await db.IvBalLocs.SingleAsync(b => b.ICode == "A100")).Id;
        var issueDate = FixedToday.AddDays(2);
        var issues = InventoryLedgerTestFixture.CreateMiscIssue(_factory, issueDate);
        var issue = await issues.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = issueDate,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(issue.Succeeded, issue.ErrorMessage);
        var issued = await issues.PostAsync([issue.BatchNo]);
        Assert.True(issued.Succeeded, issued.ErrorMessage);
        var invoices = CreatePiSut(enableBackdatedReplay: true, postingToday: issueDate);
        var invoice = await invoices.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = FixedToday.AddDays(1), VendorCode = "SUP01",
            InvNo = "MULTI-PI-REPLAY-REFUSAL", Currency = "MYR", CurrRate = 1m, PriceTolerance = 25m,
            Lines = new[] { firstPo, secondPo }.Select(po => new PoInvoiceLineRequest
            {
                ICode = "A100", Qty = 5m, UnitPrice = 12m, SellingUom = "EA", PoNo = po.PoNo,
                PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo, TaxGroup = "SR", ItemGlCode = "GLPUR"
            }).ToArray()
        });
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        int postingsBefore;
        int factsBefore;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            postingsBefore = await db.StockPostings.CountAsync();
            factsBefore = await db.StockValuationFacts.CountAsync();
        }
        var result = await invoices.PostAsync([new PoInvoiceKeyedRequest { DocNo = invoice.DocNo!, RowVersion = invoice.Document!.RowVersion }]);
        Assert.False(result.Succeeded);
        Assert.Contains("later stock costing", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(PoInvoiceStatuses.New, (await verify.PoInvoices.SingleAsync(i => i.DocNo == invoice.DocNo)).Status);
        Assert.Equal(0m, (await verify.PoOrderDetails.SingleAsync(d => d.PoNo == firstPo.PoNo)).InvoicedQty);
        Assert.Equal(0m, (await verify.PoOrderDetails.SingleAsync(d => d.PoNo == secondPo.PoNo)).InvoicedQty);
        var state = await verify.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
        Assert.Equal((8m, 80m), (state.OnHandBaseQty, state.InventoryValue));
        Assert.Equal(8m, (await verify.IvBalLocs.SingleAsync(b => b.Id == pileId)).StdQty);
        Assert.Equal(postingsBefore, await verify.StockPostings.CountAsync());
        Assert.Equal(factsBefore, await verify.StockValuationFacts.CountAsync());
        Assert.Empty(await verify.PurchaseReceiptCostSettlements.ToArrayAsync());
        if (method == StockCostMethods.Fifo)
        {
            var layers = await verify.StockFifoLayers.Where(l => l.ItemCode == "A100").ToArrayAsync();
            Assert.Equal((8m, 80m), (layers.Sum(l => l.RemainingQty), layers.Sum(l => l.RemainingValue)));
        }
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_fifo_backdated_multi_line_purchase_invoice_with_later_issue_remains_blocked()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await Backdated_multi_line_purchase_invoice_with_later_issue_remains_blocked(StockCostMethods.Fifo);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_active_wac_multi_line_purchase_invoice_post_waits_for_close()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseActiveMultiLinePurchaseInvoiceAsync(StockCostMethods.MovingAverage, forceCloseRace: true, rollbackAtClose: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_active_wac_multi_line_purchase_invoice_rollback_waits_for_close()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseActiveMultiLinePurchaseInvoiceAsync(StockCostMethods.MovingAverage, forceCloseRace: true, rollbackAtClose: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_active_standard_multi_line_purchase_invoice_post_waits_for_close()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseActiveMultiLinePurchaseInvoiceAsync(StockCostMethods.Standard, forceCloseRace: true, rollbackAtClose: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_active_standard_multi_line_purchase_invoice_rollback_waits_for_close()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseActiveMultiLinePurchaseInvoiceAsync(StockCostMethods.Standard, forceCloseRace: true, rollbackAtClose: true, invoicePrice: 8m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_active_fifo_multi_line_purchase_invoice_post_waits_for_close()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseActiveMultiLinePurchaseInvoiceAsync(StockCostMethods.Fifo, forceCloseRace: true, rollbackAtClose: false);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_active_fifo_multi_line_purchase_invoice_rollback_waits_for_close()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseActiveMultiLinePurchaseInvoiceAsync(StockCostMethods.Fifo, forceCloseRace: true, rollbackAtClose: true, invoicePrice: 8m);
    }

    private async Task ExerciseActiveMultiLinePurchaseInvoiceAsync(string method, bool forceCloseRace,
        bool rollbackAtClose, decimal invoicePrice = 12m)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.StockCostPolicyRevisions.SingleAsync()).CostMethod = method;
            if (method == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            await db.SaveChangesAsync();
        }
        var firstPo = await CreatePoAsync(qty: 5m, unitPrice: 10m);
        var secondPo = await CreatePoAsync(qty: 5m, unitPrice: 10m);
        var goods = CreateGrSut(withLedger: true);
        foreach (var po in new[] { firstPo, secondPo })
        {
            var receipt = await goods.SaveNewAsync(GrRequest(po, recvQty: 5m));
            Assert.True(receipt.Succeeded, receipt.ErrorMessage);
            var received = await goods.PostAsync([receipt.BatchNo]);
            Assert.True(received.Succeeded, received.ErrorMessage);
        }
        long holdId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var balance = await db.IvBalLocs.SingleAsync(b => b.ICode == "A100");
            db.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
            });
            var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 1m };
            var qa = new QaCase
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-MULTI-PI-CLOSE",
                CaseDate = FixedToday, Status = QaCaseStatuses.Approved, SourceType = QaSourceTypes.InventoryStock,
                CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [line]
            };
            var hold = new QaPhysicalHold
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line, BalLocId = balance.Id,
                ItemCode = balance.ICode, WarehouseCode = balance.WhCode, LocationCode = balance.LocCode,
                LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus, ReservedBaseQty = 1m,
                Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold, CreatedAtUtc = DateTime.UtcNow
            };
            qa.PhysicalHolds.Add(hold);
            db.QaCases.Add(qa);
            await db.SaveChangesAsync();
            holdId = hold.Uid;
        }
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedLock = new Mock<IBranchStockTransactionLock>();
        observedLock.Setup(x => x.AcquireAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (AppDbContext db, string company, string branch, CancellationToken ct) =>
            {
                requested.TrySetResult();
                await new BranchStockTransactionLock().AcquireAsync(db, company, branch, ct);
            });
        var invoices = CreatePiSut(testLock: observedLock.Object);
        var invoice = await invoices.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = FixedToday, VendorCode = "SUP01",
            InvNo = "MULTI-PI-CLOSE", Currency = "MYR", CurrRate = 1m, PriceTolerance = 25m,
            Lines = new[] { firstPo, secondPo }.Select(po => new PoInvoiceLineRequest
            {
                ICode = "A100", IDesc = "Stock A", Qty = 5m, UnitPrice = invoicePrice, SellingUom = "EA",
                PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo, TaxGroup = "SR", ItemGlCode = "GLPUR"
            }).ToArray()
        });
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        async Task<PoInvoiceKeyedRequest> KeyAsync()
        {
            var current = (await invoices.GetAsync(invoice.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = current.DocNo, RowVersion = current.RowVersion };
        }
        async Task AssertStateAsync(bool posted, int expectedPostings)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var expectedValue = method == StockCostMethods.Standard || !posted ? 100m : invoicePrice * 10m;
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((10m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(10m, (await db.IvBalLocs.Where(x => x.ICode == "A100").ToArrayAsync()).Sum(x => x.StdQty));
            var hold = await db.QaPhysicalHolds.SingleAsync(h => h.Uid == holdId);
            Assert.Equal((QaLogicalHoldStatuses.Active, 1m), (hold.Status, hold.ReservedBaseQty));
            Assert.Null(hold.ReleasedAtUtc);
            Assert.Equal(posted ? 5m : 0m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == firstPo.PoNo)).InvoicedQty);
            Assert.Equal(posted ? 5m : 0m, (await db.PoOrderDetails.SingleAsync(d => d.PoNo == secondPo.PoNo)).InvoicedQty);
            Assert.Equal(posted ? 10m : 0m, SignedPiSettlementQty(await db.PurchaseReceiptCostSettlements.ToArrayAsync()));
            Assert.Equal(posted ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New,
                (await db.PoInvoices.SingleAsync(i => i.DocNo == invoice.DocNo)).Status);
            var postings = await db.StockPostings.Where(p => p.SourceDocumentType == "PO_INVOICE" && p.SourceDocumentId == invoice.DocNo).ToArrayAsync();
            Assert.Equal(expectedPostings, postings.Length);
            Assert.All(postings, p => Assert.NotNull(p.SealedAtUtc));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "A100").ToArrayAsync();
                Assert.Equal((10m, expectedValue), (layers.Sum(l => l.RemainingQty), layers.Sum(l => l.RemainingValue)));
            }
            if (method == StockCostMethods.Standard)
            {
                var adjustments = await db.PurchaseCostAdjustments.Where(a => a.ItemCode == "A100").ToArrayAsync();
                Assert.Equal(posted ? (invoicePrice - 10m) * 10m : 0m, adjustments.Sum(a => a.ConsumedVarianceAmount));
                Assert.Equal(0m, adjustments.Sum(a => a.InventoryAdjustmentAmount));
            }
        }
        async Task ChangeAsync(bool posting, bool duplicate)
        {
            var key = await KeyAsync();
            if (!duplicate)
            {
                var result = posting ? await invoices.PostAsync([key]) : await invoices.RollbackAsync([key]);
                Assert.True(result.Succeeded, result.ErrorMessage);
                return;
            }
            var results = await Task.WhenAll(
                posting ? invoices.PostAsync([key]) : invoices.RollbackAsync([key]),
                posting ? invoices.PostAsync([key]) : invoices.RollbackAsync([key])).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(results, x => x.Succeeded);
            Assert.Single(results, x => !x.Succeeded);
        }
        async Task RejectStatusWriteAsync(bool posting, int expectedPostings)
        {
            await using (var db = await _factory.CreateDbContextAsync())
            {
                if (!db.Database.IsSqlServer()) return;
                var safeDocNo = invoice.DocNo!.Replace("'", "''", StringComparison.Ordinal);
                var status = posting ? PoInvoiceStatuses.Posted : PoInvoiceStatuses.New;
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [POInvoice] WITH NOCHECK ADD CONSTRAINT [TestRejectActiveMultiInvoice] CHECK ([DocNo] <> N'{safeDocNo}' OR [Status] <> N'{status}')");
            }
            try
            {
                var key = await KeyAsync();
                var result = posting ? await invoices.PostAsync([key]) : await invoices.RollbackAsync([key]);
                Assert.False(result.Succeeded);
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE [POInvoice] DROP CONSTRAINT [TestRejectActiveMultiInvoice]");
            }
            await AssertStateAsync(!posting, expectedPostings);
        }
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object), NullLogger<IvPeriodCloseService>.Instance);
        var from = new DateTime(2026, 9, 1);
        var to = new DateTime(2026, 9, 30);
        var initiallyPosted = forceCloseRace && rollbackAtClose;
        if (initiallyPosted) await ChangeAsync(posting: true, duplicate: false);
        await AssertStateAsync(initiallyPosted, initiallyPosted ? 1 : 0);
        if (forceCloseRace)
        {
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeTask = Task.Run(async () =>
            {
                using var observer = BranchStockTransactionLock.Observe(_ =>
                {
                    acquired.TrySetResult();
                    if (!release.Task.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The active invoice close test was not released.");
                });
                return await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = from, PeriodTo = to });
            });
            Task<PoInvoiceOperationResult>? operation = null;
            try
            {
                await acquired.Task.WaitAsync(TimeSpan.FromSeconds(20));
                var key = await KeyAsync();
                requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                operation = rollbackAtClose ? invoices.RollbackAsync([key]) : invoices.PostAsync([key]);
                await requested.Task.WaitAsync(TimeSpan.FromSeconds(20));
                Assert.False(operation.IsCompleted);
                await using var probe = await _factory.CreateDbContextAsync();
                await using var probeTransaction = await probe.Database.BeginTransactionAsync();
                await using var command = probe.Database.GetDbConnection().CreateCommand();
                command.Transaction = probe.Database.CurrentTransaction!.GetDbTransaction();
                foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@invoice", invoice.DocNo!), ("@first", firstPo.PoNo), ("@second", secondPo.PoNo) })
                {
                    var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter);
                }
                foreach (var sql in new[]
                {
                    "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE CompanyCode=@company AND BranchCode=@branch AND DocNo=@invoice",
                    "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo=@first",
                    "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK,HOLDLOCK,NOWAIT) WHERE CompanyCode=@company AND BranchCode=@branch AND PONo=@second"
                })
                {
                    command.CommandText = sql;
                    Assert.NotNull(await command.ExecuteScalarAsync());
                }
                await probeTransaction.RollbackAsync();
            }
            finally { release.TrySetResult(); }
            var closed = await closeTask.WaitAsync(TimeSpan.FromSeconds(45));
            Assert.True(closed.Succeeded, closed.ErrorMessage);
            Assert.NotNull(operation);
            var refused = await operation.WaitAsync(TimeSpan.FromSeconds(45));
            Assert.False(refused.Succeeded);
            Assert.Contains("closed", refused.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            var closed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = from, PeriodTo = to });
            Assert.True(closed.Succeeded, closed.ErrorMessage);
            var refused = await invoices.PostAsync([await KeyAsync()]);
            Assert.False(refused.Succeeded);
            Assert.Contains("closed", refused.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        }
        await AssertStateAsync(initiallyPosted, initiallyPosted ? 1 : 0);
        async Task AssertSnapshotAsync(int revision, bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var snapshot = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            var line = Assert.Single(snapshot.Lines, l => l.ItemCode == "A100");
            Assert.Equal(10m, line.ClosingQty);
            Assert.Equal(method == StockCostMethods.Standard || !posted ? 100m : invoicePrice * 10m, line.ClosingValue);
        }
        await AssertSnapshotAsync(1, initiallyPosted);
        var list = await close.ListAsync();
        var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == from);
        var reopened = await close.ReopenAsync(new IvPeriodCloseRequest { Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify multi-line purchase invoice" });
        Assert.True(reopened.Succeeded, reopened.ErrorMessage);
        if (!initiallyPosted)
        {
            if (forceCloseRace) await RejectStatusWriteAsync(posting: true, expectedPostings: 0);
            await ChangeAsync(posting: true, duplicate: forceCloseRace);
        }
        await AssertStateAsync(true, 1);
        if (forceCloseRace) await RejectStatusWriteAsync(posting: false, expectedPostings: 1);
        await ChangeAsync(posting: false, duplicate: forceCloseRace);
        await AssertStateAsync(false, 2);
        await ChangeAsync(posting: true, duplicate: forceCloseRace);
        await AssertStateAsync(true, 3);
        var reclosed = await close.CloseAsync(new IvPeriodCloseRequest { PeriodFrom = from, PeriodTo = to });
        Assert.True(reclosed.Succeeded, reclosed.ErrorMessage);
        await AssertSnapshotAsync(1, initiallyPosted);
        await AssertSnapshotAsync(2, posted: true);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage, 12)]
    [InlineData(StockCostMethods.MovingAverage, 8)]
    [InlineData(StockCostMethods.Standard, 12)]
    [InlineData(StockCostMethods.Standard, 8)]
    [InlineData(StockCostMethods.Fifo, 12)]
    [InlineData(StockCostMethods.Fifo, 8)]
    public async Task Period_close_reopen_backdated_purchase_invoice_reconciles_variance_and_rollback(string method, decimal invoicePrice)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var seed = await _factory.CreateDbContextAsync())
        {
            (await seed.StockCostPolicyRevisions.SingleAsync()).CostMethod = method;
            if (method == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(seed, "A100", 10m);
            await seed.SaveChangesAsync();
        }
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        var goods = CreateGrSut(withLedger: true, enableBackdatedReplay: true);
        var receipt = await goods.SaveNewAsync(GrRequest(po, recvQty: 10m));
        Assert.True(receipt.Succeeded, receipt.ErrorMessage);
        var received = await goods.PostAsync([receipt.BatchNo]);
        Assert.True(received.Succeeded, received.ErrorMessage);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = (await db.IvBalLocs.SingleAsync()).Id;
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, FixedToday.AddDays(1), enableBackdatedReplay: true);
        var savedIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday.AddDays(1),
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(savedIssue.Succeeded, savedIssue.ErrorMessage);
        var issued = await issue.PostAsync([savedIssue.BatchNo]);
        Assert.True(issued.Succeeded, issued.ErrorMessage);

        long holdId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var balance = await db.IvBalLocs.SingleAsync(b => b.Id == pileId);
            db.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
            });
            var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 1m };
            var qa = new QaCase
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-ACTIVE-PI-CLOSE",
                CaseDate = FixedToday, Status = QaCaseStatuses.Approved, SourceType = QaSourceTypes.InventoryStock,
                CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [line]
            };
            var hold = new QaPhysicalHold
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line, BalLocId = pileId,
                ItemCode = balance.ICode, WarehouseCode = balance.WhCode, LocationCode = balance.LocCode,
                LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus, ReservedBaseQty = 1m,
                Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold, CreatedAtUtc = DateTime.UtcNow
            };
            qa.PhysicalHolds.Add(hold);
            db.QaCases.Add(qa);
            await db.SaveChangesAsync();
            holdId = hold.Uid;
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object),
            NullLogger<IvPeriodCloseService>.Instance);
        var from = new DateTime(2026, 9, 1);
        var to = new DateTime(2026, 9, 30);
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
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify purchase invoice variance replay"
            });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        async Task AssertSnapshotAsync(int revision, decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var physical = await db.StockPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            Assert.Equal(8m, Assert.Single(physical.Lines, l => l.LedgerArea == "INVENTORY" && l.ItemCode == "A100").BaseQty);
            var valuation = await db.StockValuationPeriodSnapshotHdrs.Include(h => h.Lines)
                .SingleAsync(h => h.PeriodKey == "2026-09" && h.Revision == revision);
            var line = Assert.Single(valuation.Lines, l => l.ItemCode == "A100");
            Assert.Equal(method, line.CostMethod);
            Assert.Equal(8m, line.ClosingQty);
            Assert.Equal(value, line.ClosingValue);
            if (revision == 2 && method != StockCostMethods.Standard)
                Assert.NotEqual(0m, line.AdjustmentValue);
            var latestRevision = await db.StockValuationPeriodSnapshotHdrs.Where(h => h.PeriodKey == "2026-09")
                .MaxAsync(h => h.Revision);
            if (revision == latestRevision)
            {
                var closeId = await db.IvPeriodCloseHdrs.Where(h => h.PeriodFrom == from).Select(h => h.Id).SingleAsync();
                var report = (await close.GetAsync(closeId)).Document!.Header;
                Assert.True(report.HasAuthoritativeValuation);
                Assert.Equal((line.OpeningValue, line.InValue, line.OutValue, line.AdjustmentValue, line.ClosingValue),
                    (report.TotalOpeningValue, report.TotalInValue, report.TotalOutValue,
                        report.TotalAdjustmentValue, report.TotalClosingValue));
                Assert.Equal(report.TotalClosingValue, report.TotalOpeningValue + report.TotalInValue
                    + report.TotalAdjustmentValue - report.TotalOutValue);
            }
        }
        async Task AssertCurrentAsync(decimal value, decimal issueCost, decimal invoicedQty)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal(8m, state.OnHandBaseQty);
            Assert.Equal(value, state.InventoryValue);
            Assert.Equal(8m, (await db.IvBalLocs.SingleAsync(b => b.Id == pileId)).StdQty);
            var hold = await db.QaPhysicalHolds.SingleAsync(h => h.Uid == holdId);
            Assert.Equal(QaLogicalHoldStatuses.Active, hold.Status);
            Assert.Equal(1m, hold.ReservedBaseQty);
            Assert.Null(hold.ReleasedAtUtc);
            var orderLine = await db.PoOrderDetails.SingleAsync(d => d.PoNo == po.PoNo);
            Assert.Equal(10m, orderLine.RecvQty);
            Assert.Equal(invoicedQty, orderLine.InvoicedQty);
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == savedIssue.BatchNo && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(issueCost, active.Sum(f => f.CostAmount));
            var settlements = await db.PurchaseReceiptCostSettlements.ToArrayAsync();
            Assert.Equal(invoicedQty, SignedPiSettlementQty(settlements));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "A100").ToArrayAsync();
                Assert.Equal(8m, layers.Sum(l => l.RemainingQty));
                Assert.Equal(value, layers.Sum(l => l.RemainingValue));
            }
            if (method == StockCostMethods.Standard)
            {
                var adjustments = await db.PurchaseCostAdjustments.Where(a => a.ItemCode == "A100").ToArrayAsync();
                Assert.Equal(invoicedQty == 0m ? 0m : (invoicePrice - 10m) * 10m,
                    adjustments.Sum(a => a.ConsumedVarianceAmount));
                Assert.Equal(0m, adjustments.Sum(a => a.InventoryAdjustmentAmount));
            }
        }

        await CloseAsync();
        await AssertSnapshotAsync(1, 80m);
        await AssertCurrentAsync(80m, 20m, 0m);
        await ReopenAsync();
        var pi = CreatePiSut(enableBackdatedReplay: true, postingToday: FixedToday.AddDays(1));
        var draft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = FixedToday, VendorCode = "SUP01",
            InvNo = "PERIOD-PI", Currency = "MYR", CurrRate = 1m, PriceTolerance = 25m,
            Lines = [new PoInvoiceLineRequest
            {
                ICode = "A100", IDesc = "Stock A", Qty = 10m, UnitPrice = invoicePrice,
                SellingUom = "EA", PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo, TaxGroup = "SR", ItemGlCode = "GLPUR"
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        var posted = await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = draft.DocNo!, RowVersion = draft.Document!.RowVersion }]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await CloseAsync();
        var revisedUnitCost = method == StockCostMethods.Standard ? 10m : invoicePrice;
        await AssertSnapshotAsync(2, 8m * revisedUnitCost);
        await AssertCurrentAsync(8m * revisedUnitCost, 2m * revisedUnitCost, 10m);
        var current = (await pi.GetAsync(draft.DocNo!)).Document!;
        var blocked = await pi.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = draft.DocNo!, RowVersion = current.RowVersion }]);
        Assert.False(blocked.Succeeded);
        await AssertCurrentAsync(8m * revisedUnitCost, 2m * revisedUnitCost, 10m);

        await ReopenAsync();
        current = (await pi.GetAsync(draft.DocNo!)).Document!;
        var rollback = await pi.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = draft.DocNo!, RowVersion = current.RowVersion }]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await CloseAsync();
        await AssertSnapshotAsync(1, 80m);
        await AssertSnapshotAsync(2, 8m * revisedUnitCost);
        await AssertSnapshotAsync(3, 80m);
        await AssertCurrentAsync(80m, 20m, 0m);

        await ReopenAsync();
        current = (await pi.GetAsync(draft.DocNo!)).Document!;
        var repost = await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = draft.DocNo!, RowVersion = current.RowVersion }]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await AssertCurrentAsync(8m * revisedUnitCost, 2m * revisedUnitCost, 10m);
        await CloseAsync();
        await AssertSnapshotAsync(4, 8m * revisedUnitCost);
    }

    [Fact]
    public Task Backdated_purchase_invoice_issue_replay_rejects_damaged_audit() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, expectIssueReplay: true, damageIssueAudit: true);

    [Fact]
    public Task Backdated_purchase_invoice_can_roll_back_after_later_issue_rollback() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, expectIssueReplay: true, rollbackIssueFirst: true);

    [Fact]
    public Task Purchase_invoice_posted_before_later_issue_reprices_issue_on_rollback() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, postInvoiceBeforeIssue: true);

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Backdated_purchase_invoice_reprices_fully_depleted_later_issue(decimal invoicePrice) =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, invoicePrice, expectIssueReplay: true, fullDepletion: true);

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Backdated_purchase_invoice_reprices_two_later_issues_and_rollback(decimal invoicePrice) =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, invoicePrice, twoLaterIssues: true);

    [Fact]
    public Task Purchase_invoice_posted_before_two_issues_reprices_both_on_rollback() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, postInvoiceBeforeIssue: true, twoLaterIssues: true);

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Backdated_purchase_invoice_reprices_ten_later_issues_and_rollback(decimal invoicePrice) =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, invoicePrice, tenLaterIssues: true);

    [Fact]
    public Task Purchase_invoice_posted_before_ten_issues_reprices_all_on_rollback() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, postInvoiceBeforeIssue: true, tenLaterIssues: true);

    [Fact]
    public Task Backdated_purchase_invoice_ten_issue_replay_rejects_damaged_later_audit() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, tenLaterIssues: true, damageIssueAudit: true);

    [Fact]
    public Task Backdated_purchase_invoice_replays_one_hundred_issues_and_rejects_more() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, hundredIssueBoundary: true);

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Backdated_purchase_invoice_reprices_issues_around_later_receipt(decimal invoicePrice) =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, invoicePrice, mixedLaterReceipt: true);

    [Fact]
    public Task Purchase_invoice_posted_before_mixed_tail_reprices_issues_on_rollback() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, postInvoiceBeforeIssue: true, mixedLaterReceipt: true);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_damaged_later_receipt_value() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterReceipt: true, damageLaterReceipt: true);

    [Fact]
    public Task Backdated_purchase_invoice_can_roll_back_after_later_receipt_is_removed() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterReceipt: true, receiptFirstRollback: true);

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Backdated_purchase_invoice_reprices_issues_around_later_goods_receipt(decimal invoicePrice) =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, invoicePrice, mixedLaterGoodsReceipt: true);

    [Fact]
    public Task Purchase_invoice_before_goods_receipt_reprices_issues_on_rollback() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, postInvoiceBeforeIssue: true, mixedLaterGoodsReceipt: true);

    [Fact]
    public Task Backdated_purchase_invoice_can_roll_back_after_later_goods_receipt_is_removed() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterGoodsReceipt: true, receiptFirstRollback: true);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_invoiced_later_goods_receipt() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterGoodsReceipt: true, laterGoodsInvoiced: true);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_damaged_later_goods_receipt() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterGoodsReceipt: true, damageLaterReceipt: true);

    [Fact]
    public Task Backdated_purchase_invoice_rejects_changed_later_goods_purchase_evidence() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterGoodsReceipt: true, changeLaterGoodsOrder: true);

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Backdated_purchase_invoice_replays_later_goods_on_same_order_line(decimal invoicePrice) =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, invoicePrice, mixedLaterGoodsReceipt: true, sameGoodsOrder: true);

    [Fact]
    public Task Backdated_purchase_invoice_rolls_back_after_same_order_goods_receipt() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterGoodsReceipt: true,
            sameGoodsOrder: true, receiptFirstRollback: true);

    [Fact]
    public Task Purchase_invoice_before_same_order_goods_receipt_reprices_issues_on_rollback() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, postInvoiceBeforeIssue: true,
            mixedLaterGoodsReceipt: true, sameGoodsOrder: true);

    [Fact]
    public Task Purchase_invoice_rejects_another_invoice_on_later_same_order_goods() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, postInvoiceBeforeIssue: true,
            mixedLaterGoodsReceipt: true, sameGoodsOrder: true, laterGoodsInvoiced: true);

    [Fact]
    public Task Backdated_purchase_invoice_before_later_goods_respects_disabled_replay() =>
        ExerciseHistoricalConsumedInvoiceAsync(false, false, 11m, mixedLaterGoodsReceipt: true);

    [Fact]
    public Task Same_order_goods_rollback_rejects_damaged_earlier_invoice() =>
        ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterGoodsReceipt: true,
            sameGoodsOrder: true, receiptFirstRollback: true, damagePriorInvoice: true);

    [Theory]
    [InlineData("post", 11)]
    [InlineData("rollback", 11)]
    [InlineData("post", 9)]
    [InlineData("rollback", 9)]
    [InlineData("neutral", 10)]
    public Task Backdated_purchase_credit_note_preserves_later_issue_cost(
        string scenario, decimal invoiceUnitPrice) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: invoiceUnitPrice, testBackdatedCreditNote: scenario);

    [Theory]
    [InlineData("cdn-post")]
    [InlineData("cdn-rollback")]
    public Task Purchase_credit_note_refuses_unreplayed_later_issue(string scenario) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: scenario);

    [Theory]
    [InlineData("CN")]
    [InlineData("DN")]
    public Task Purchase_credit_note_replays_later_issue_and_repeats_rollback(string type) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: type == "CN" ? "cdn-replay" : "cdn-replay-dn");

    [Theory]
    [InlineData(StockCostMethods.MovingAverage, false, false, false)]
    [InlineData(StockCostMethods.Standard, false, false, false)]
    [InlineData(StockCostMethods.Fifo, false, false, false)]
    [InlineData(StockCostMethods.MovingAverage, true, false, false)]
    [InlineData(StockCostMethods.Standard, true, false, false)]
    [InlineData(StockCostMethods.Fifo, true, false, false)]
    [InlineData(StockCostMethods.MovingAverage, true, true, false)]
    [InlineData(StockCostMethods.Standard, true, true, false)]
    [InlineData(StockCostMethods.Fifo, true, true, false)]
    [InlineData(StockCostMethods.MovingAverage, true, false, true)]
    [InlineData(StockCostMethods.Standard, true, false, true)]
    [InlineData(StockCostMethods.Fifo, true, false, true)]
    public async Task Period_close_reopen_purchase_credit_note_replay_reconciles_and_rolls_back(string method, bool stockReturn, bool chronological, bool withQa)
    {
        var day1 = FixedToday.AddDays(-5);
        var day2 = FixedToday.AddDays(-4);
        var day3 = FixedToday.AddDays(-3);
        var day4 = FixedToday.AddDays(-2);
        await EnsureActiveStockLedgerAsync();
        await using (var seed = await _factory.CreateDbContextAsync())
        {
            (await seed.StockCostPolicyRevisions.SingleAsync()).CostMethod = method;
            if (method == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(seed, "A100", 10m);
            await seed.SaveChangesAsync();
        }
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync(p => p.PoNo == po.PoNo)).PoDate = day1;
            await db.SaveChangesAsync();
        }
        var goods = CreateGrSut(withLedger: true, enableBackdatedReplay: true);
        var grRequest = GrRequest(po, recvQty: 10m);
        grRequest.TrxDate = day1;
        var gr = await goods.SaveNewAsync(grRequest);
        Assert.True(gr.Succeeded, gr.ErrorMessage);
        var received = await goods.PostAsync([gr.BatchNo]);
        Assert.True(received.Succeeded, received.ErrorMessage);

        var pi = CreatePiSut(enableBackdatedReplay: true);
        var invoice = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = day2, VendorCode = "SUP01", InvNo = "PERIOD-CN-PI",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest
            {
                PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo,
                ICode = "A100", IDesc = "Stock A", Qty = 10m, UnitPrice = 10m,
                SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR"
            }]
        });
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var invoicePosted = await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = invoice.DocNo!, RowVersion = invoice.Document!.RowVersion }]);
        Assert.True(invoicePosted.Succeeded, invoicePosted.ErrorMessage);

        if (stockReturn)
        {
            var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday, enableBackdatedReplay: true);
            var extra = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = day4,
                Lines = [new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                    UnitPrice = 20m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = "PERIOD_TEST"
                }]
            });
            Assert.True(extra.Succeeded, extra.ErrorMessage);
            var extraPosted = await mr.PostAsync([extra.BatchNo]);
            Assert.True(extraPosted.Succeeded, extraPosted.ErrorMessage);
        }
        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = (await db.IvBalLocs.SingleAsync()).Id;
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, FixedToday, enableBackdatedReplay: true);
        var mi = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = stockReturn ? 8m : 4m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(mi.Succeeded, mi.ErrorMessage);
        var issued = await issue.PostAsync([mi.BatchNo]);
        Assert.True(issued.Succeeded, issued.ErrorMessage);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true,
            qaPhysical: withQa ? new QaPhysicalHoldAuthorizationService() : null);
        var cdn = new PoCdnService(_factory, tenant, access.Object, new FakePoCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(FixedToday), new PoCdnRepository(),
            new PoInvoiceRepository(), new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), posting, NullLogger<PoCdnService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            cdnCostAdjustments: new PurchaseCdnCostAdjustmentService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object),
            NullLogger<IvPeriodCloseService>.Instance);
        var from = new DateTime(2026, 9, 1);
        var to = new DateTime(2026, 9, 30);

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
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Verify purchase credit note replay"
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
        long? qaHoldId = null;
        async Task AssertCurrentAsync(decimal qty, decimal value, decimal issueCost, decimal returned)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal(qty, state.OnHandBaseQty);
            Assert.Equal(value, state.InventoryValue);
            Assert.Equal(qty, (await db.IvBalLocs.SingleAsync(b => b.Id == pileId)).StdQty);
            var orderLine = await db.PoOrderDetails.SingleAsync(d => d.PoNo == po.PoNo);
            Assert.Equal(10m, orderLine.RecvQty);
            Assert.Equal(10m, orderLine.InvoicedQty);
            Assert.Equal(returned, orderLine.ReturnQty);
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == mi.BatchNo && h.EntryRole == "ORIGINAL");
            var active = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(issueCost, active.Sum(f => f.CostAmount));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "A100").ToListAsync();
                Assert.Equal(qty, layers.Sum(l => l.RemainingQty));
                Assert.Equal(value, layers.Sum(l => l.RemainingValue));
            }
            if (qaHoldId is long holdId)
            {
                var hold = await db.QaPhysicalHolds.SingleAsync(h => h.Uid == holdId);
                Assert.Equal((QaLogicalHoldStatuses.Active, 1m, pileId),
                    (hold.Status, hold.ReservedBaseQty, hold.BalLocId));
            }
        }

        var beforeQty = stockReturn ? 12m : 6m;
        var beforeValue = stockReturn ? method switch { StockCostMethods.MovingAverage => 180m, StockCostMethods.Standard => 120m, _ => 220m } : 60m;
        var beforeIssue = stockReturn ? method == StockCostMethods.MovingAverage ? 120m : 80m : 40m;
        var afterQty = stockReturn ? 8m : 6m;
        var afterValue = stockReturn ? method switch { StockCostMethods.MovingAverage => chronological ? 120m : 130m, StockCostMethods.Standard => 80m, _ => 160m } : method == StockCostMethods.Standard ? 60m : 54m;
        var afterIssue = stockReturn ? method switch { StockCostMethods.MovingAverage => chronological ? 120m : 130m, StockCostMethods.Standard => 80m, _ => chronological ? 80m : 100m } : method == StockCostMethods.Standard ? 40m : 36m;

        await CloseAsync();
        await AssertSnapshotAsync(1, beforeQty, beforeValue);
        await AssertCurrentAsync(beforeQty, beforeValue, beforeIssue, 0m);
        await ReopenAsync();
        var note = await cdn.SaveNewAsync(new PoCdnSaveRequest
        {
            Type = "CN", DocDate = chronological ? FixedToday : day3, VendorCode = "SUP01", InvNo = invoice.DocNo,
            ReturnStock = stockReturn, Currency = "MYR", ReasonCode = stockReturn ? "RETURN" : "PRICE_ADJUSTMENT",
            SupplierDocNo = "PERIOD-CN", SupplierDocDate = day3, TaxGrCode = "SR",
            Lines = [new PoCdnLineRequest
            {
                InvLineNo = 1, IsStockReturn = stockReturn, ICode = "A100", Qty = stockReturn ? 4m : 10m,
                UnitPrice = stockReturn ? 10m : 1m, StdCustPSize = 1m, TaxGroup = "SR", ItemGlCode = "GLPUR",
                PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo,
                FromBalLocId = stockReturn ? pileId : null, FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(note.Succeeded, note.ErrorMessage);
        async Task<PoCdnKeyedRequest> KeyAsync()
        {
            var document = (await cdn.GetAsync(note.DocNo!)).Document!;
            return new PoCdnKeyedRequest { DocNo = document.DocNo, RowVersion = document.RowVersion };
        }
        async Task AssertStandardFinancialVarianceAsync(decimal expected)
        {
            if (method != StockCostMethods.Standard || stockReturn)
                return;
            await using var db = await _factory.CreateDbContextAsync();
            var adjustments = await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentNo == note.DocNo).ToArrayAsync();
            Assert.Equal(0m, adjustments.Sum(a => a.InventoryAdjustmentAmount));
            Assert.Equal(expected, adjustments.Sum(a => a.ConsumedVarianceAmount));
        }
        async Task SetReturnedQtyAsync(decimal value)
        {
            await using var db = await _factory.CreateDbContextAsync();
            (await db.PoOrderDetails.SingleAsync(d => d.PoNo == po.PoNo)).ReturnQty = value;
            await db.SaveChangesAsync();
        }
        async Task<(decimal Qty, decimal Value, decimal? Physical, decimal Returned, int Facts, int Postings, int Histories, int Adjustments, string Status)> CaptureAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            return (state.OnHandBaseQty, state.InventoryValue,
                (await db.IvBalLocs.SingleAsync(b => b.Id == pileId)).StdQty,
                (await db.PoOrderDetails.SingleAsync(d => d.PoNo == po.PoNo)).ReturnQty,
                await db.StockValuationFacts.CountAsync(), await db.StockPostings.CountAsync(),
                await db.IvTrxHistories.CountAsync(), await db.PurchaseCostAdjustments.CountAsync(),
                (await db.PoCdns.SingleAsync(n => n.DocNo == note.DocNo)).Status);
        }
        if (stockReturn)
        {
            // A competing return can leave too little returnable PO quantity after the draft was saved.
            await SetReturnedQtyAsync(7m);
            var beforeRefusal = await CaptureAsync();
            var refused = await cdn.PostAsync([await KeyAsync()]);
            Assert.False(refused.Succeeded);
            Assert.Equal(beforeRefusal, await CaptureAsync());
            await SetReturnedQtyAsync(0m);
        }
        if (withQa)
        {
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var balance = await db.IvBalLocs.SingleAsync(b => b.Id == pileId);
                db.QaPolicies.Add(new QaPolicy
                {
                    CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                    PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
                });
                QaCase CreateHeldCase(string caseNo, decimal quantity)
                {
                    var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = quantity };
                    var qa = new QaCase
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = caseNo,
                        CaseDate = FixedToday, Status = QaCaseStatuses.Approved, SourceType = QaSourceTypes.InventoryStock,
                        CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [line]
                    };
                    qa.PhysicalHolds.Add(new QaPhysicalHold
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line, BalLocId = pileId,
                        ItemCode = balance.ICode, WarehouseCode = balance.WhCode, LocationCode = balance.LocCode,
                        LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus, ReservedBaseQty = quantity,
                        Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold, CreatedAtUtc = DateTime.UtcNow
                    });
                    return qa;
                }
                var blocker = CreateHeldCase("QA-PERIOD-BLOCK", 9m);
                var retained = CreateHeldCase("QA-PERIOD-RETAIN", 1m);
                db.QaCases.AddRange(blocker, retained);
                await db.SaveChangesAsync();
                qaHoldId = retained.PhysicalHolds.Single().Uid;
            }
            var beforeHoldRefusal = await CaptureAsync();
            var held = await cdn.PostAsync([await KeyAsync()]);
            Assert.False(held.Succeeded, "The return must not consume QA-held stock.");
            Assert.Equal(beforeHoldRefusal, await CaptureAsync());
            var cases = new QaCaseService(_factory, tenant, access.Object, new RunningNumberService(), branchLock,
                physicalHolds: new QaPhysicalHoldAuthorizationService());
            var blockingCase = await cases.GetAsync("QA-PERIOD-BLOCK");
            Assert.True(blockingCase.Succeeded, blockingCase.ErrorMessage);
            var released = await cases.ReleaseHoldAsync(new QaReviewCommand
            {
                CaseNo = blockingCase.Case!.CaseNo, RowVersion = blockingCase.Case.RowVersion
            });
            Assert.True(released.Succeeded, released.ErrorMessage);
            await using var verify = await _factory.CreateDbContextAsync();
            var remaining = await verify.QaPhysicalHolds.SingleAsync(h => h.Uid == qaHoldId);
            Assert.Equal((QaLogicalHoldStatuses.Active, 1m), (remaining.Status, remaining.ReservedBaseQty));
            var releasedHold = await verify.QaPhysicalHolds.SingleAsync(h => h.Case!.CaseNo == "QA-PERIOD-BLOCK");
            Assert.Equal(QaLogicalHoldStatuses.Released, releasedHold.Status);
        }
        var posted = await cdn.PostAsync([await KeyAsync()]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        await CloseAsync();
        await AssertSnapshotAsync(2, afterQty, afterValue);
        await AssertCurrentAsync(afterQty, afterValue, afterIssue, stockReturn ? 4m : 0m);
        await AssertStandardFinancialVarianceAsync(-10m);
        var blocked = await cdn.RollbackAsync([await KeyAsync()]);
        Assert.False(blocked.Succeeded);
        await AssertCurrentAsync(afterQty, afterValue, afterIssue, stockReturn ? 4m : 0m);

        await ReopenAsync();
        if (stockReturn)
        {
            // Inconsistent PO evidence must also refuse the inverse without restoring stock alone.
            await SetReturnedQtyAsync(0m);
            var beforeRefusal = await CaptureAsync();
            var refused = await cdn.RollbackAsync([await KeyAsync()]);
            Assert.False(refused.Succeeded);
            Assert.Equal(beforeRefusal, await CaptureAsync());
            await SetReturnedQtyAsync(4m);
        }
        var rollback = await cdn.RollbackAsync([await KeyAsync()]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await AssertCurrentAsync(beforeQty, beforeValue, beforeIssue, 0m);
        await AssertStandardFinancialVarianceAsync(0m);
        if (withQa)
        {
            var reposted = await cdn.PostAsync([await KeyAsync()]);
            Assert.True(reposted.Succeeded, reposted.ErrorMessage);
            await AssertCurrentAsync(afterQty, afterValue, afterIssue, 4m);
            var rerolled = await cdn.RollbackAsync([await KeyAsync()]);
            Assert.True(rerolled.Succeeded, rerolled.ErrorMessage);
            await AssertCurrentAsync(beforeQty, beforeValue, beforeIssue, 0m);
        }
        // The non-replay path records its reversal at the current business time. If that time
        // is after September, the reopened September snapshot must retain the original return;
        // current stock and the later reversal are reconciled at their own effective time.
        var reversalAfterPeriod = false;
        if (chronological)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var reversal = await db.StockPostings.SingleAsync(p => p.SourceDocumentType == IvTrxTypes.VendorReturn
                && p.PostingRole == "REVERSAL" && p.SealedAtUtc != null);
            reversalAfterPeriod = reversal.EffectiveAt.Date > to;
        }
        var deleted = await cdn.DeleteAsync([await KeyAsync()]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        await CloseAsync();
        await AssertSnapshotAsync(1, beforeQty, beforeValue);
        await AssertSnapshotAsync(2, afterQty, afterValue);
        await AssertSnapshotAsync(3, reversalAfterPeriod ? afterQty : beforeQty,
            reversalAfterPeriod ? afterValue : beforeValue);
        await AssertCurrentAsync(beforeQty, beforeValue, beforeIssue, 0m);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public async Task Closed_month_purchase_credit_preserves_original_snapshot_through_rollback(string method)
        => await ExerciseClosedMonthPurchaseCreditAsync(method, checkLockOrder: false);

    private async Task ExerciseClosedMonthPurchaseCreditAsync(string method, bool checkLockOrder)
    {
        var august = new DateTime(2026, 8, 1);
        var september = new DateTime(2026, 9, 1);
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.StockCostPolicyRevisions.SingleAsync()).CostMethod = method;
            if (method == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            await db.SaveChangesAsync();
        }

        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync(p => p.PoNo == po.PoNo)).PoDate = august;
            await db.SaveChangesAsync();
        }
        var goods = CreateGrSut(withLedger: true);
        var grRequest = GrRequest(po, recvQty: 10m);
        grRequest.TrxDate = august.AddDays(4);
        var receipt = await goods.SaveNewAsync(grRequest);
        Assert.True(receipt.Succeeded, receipt.ErrorMessage);
        var receiptPost = await goods.PostAsync([receipt.BatchNo]);
        Assert.True(receiptPost.Succeeded, receiptPost.ErrorMessage);

        var pi = CreatePiSut();
        var invoice = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = august.AddDays(5), VendorCode = "SUP01", InvNo = "CLOSED-PI",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest
            {
                PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo,
                ICode = "A100", IDesc = "Stock A", Qty = 10m, UnitPrice = 10m,
                SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR"
            }]
        });
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var invoicePost = await pi.PostAsync([new PoInvoiceKeyedRequest
        {
            DocNo = invoice.DocNo!, RowVersion = invoice.Document!.RowVersion
        }]);
        Assert.True(invoicePost.Succeeded, invoicePost.ErrorMessage);

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchProbe = new BranchLockProbe();
        IBranchStockTransactionLock branchLock = checkLockOrder ? branchProbe : new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var cdn = new PoCdnService(_factory, tenant, access.Object, new FakePoCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(FixedToday), new PoCdnRepository(),
            new PoInvoiceRepository(), new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), InventoryLedgerTestFixture.CreateInventoryPosting(_factory),
            NullLogger<PoCdnService>.Instance, stockCoordinator: coordinator,
            costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            cdnCostAdjustments: new PurchaseCdnCostAdjustmentService(), branchStockLock: branchLock);
        var close = new IvPeriodCloseService(_factory, tenant, access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 15)),
            new IvInventoryReconciliationService(_factory, tenant, access.Object),
            NullLogger<IvPeriodCloseService>.Instance);

        async Task CloseAsync(DateTime from)
        {
            var result = await close.CloseAsync(new IvPeriodCloseRequest
            {
                PeriodFrom = from, PeriodTo = from.AddMonths(1).AddDays(-1)
            });
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        async Task ReopenSeptemberAsync()
        {
            var list = await close.ListAsync();
            Assert.True(list.Succeeded, list.ErrorMessage);
            var header = Assert.Single(list.ListPage!.Headers, h => h.PeriodFrom == september);
            var result = await close.ReopenAsync(new IvPeriodCloseRequest
            {
                Id = header.Id, RowVersion = header.RowVersion, ReopenReason = "Correct purchase credit"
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
        Assert.Equal((10m, 100m, 10m), (original.Qty, original.Value, original.Physical));

        var note = await cdn.SaveNewAsync(new PoCdnSaveRequest
        {
            Type = "CN", DocDate = september.AddDays(9), VendorCode = "SUP01", InvNo = invoice.DocNo,
            ReturnStock = false, Currency = "MYR", ReasonCode = "PRICE_ADJUSTMENT",
            SupplierDocNo = "CLOSED-CN", SupplierDocDate = september.AddDays(9), TaxGrCode = "SR",
            Lines = [new PoCdnLineRequest
            {
                InvLineNo = 1, IsStockReturn = false, ICode = "A100", Qty = 10m,
                UnitPrice = 1m, StdCustPSize = 1m, TaxGroup = "SR", ItemGlCode = "GLPUR",
                PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo
            }]
        });
        Assert.True(note.Succeeded, note.ErrorMessage);
        async Task<PoCdnKeyedRequest> KeyAsync()
        {
            var document = (await cdn.GetAsync(note.DocNo!)).Document!;
            return new PoCdnKeyedRequest { DocNo = document.DocNo, RowVersion = document.RowVersion };
        }
        async Task AssertCurrentAsync(decimal value, decimal variance)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((10m, value), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(10m, (await db.IvBalLocs.SingleAsync()).StdQty);
            var line = await db.PoOrderDetails.SingleAsync(d => d.PoNo == po.PoNo);
            Assert.Equal((10m, 10m, 0m), (line.RecvQty, line.InvoicedQty, line.ReturnQty));
            var adjustments = await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentNo == note.DocNo).ToArrayAsync();
            Assert.Equal(variance, adjustments.Sum(a => a.ConsumedVarianceAmount));
            Assert.Equal(value - 100m, adjustments.Sum(a => a.InventoryAdjustmentAmount));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(l => l.ItemCode == "A100").ToListAsync();
                Assert.Equal((10m, value), (layers.Sum(l => l.RemainingQty), layers.Sum(l => l.RemainingValue)));
            }
            Assert.Equal(original, await SnapshotAsync("2026-08", 1));
        }
        async Task<(int Facts, int Postings, int Adjustments, int Histories, string Status)> CaptureAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            return (await db.StockValuationFacts.CountAsync(), await db.StockPostings.CountAsync(),
                await db.PurchaseCostAdjustments.CountAsync(), await db.IvTrxHistories.CountAsync(),
                (await db.PoCdns.SingleAsync(n => n.DocNo == note.DocNo)).Status);
        }

        async Task AssertBusyDocumentRefusesAsync(bool invoiceLocked, bool posting)
        {
            var before = await CaptureAsync();
            var key = await KeyAsync();
            await using var holder = await _factory.CreateDbContextAsync();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await using var command = holder.Database.GetDbConnection().CreateCommand();
            command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = invoiceLocked
                ? "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @document"
                : "SELECT DocNo FROM dbo.PoCdn WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @document";
            foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@document", invoiceLocked ? invoice.DocNo! : note.DocNo!) })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            Assert.NotNull(await command.ExecuteScalarAsync());
            var operation = posting ? cdn.PostAsync([key]) : cdn.RollbackAsync([key]);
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
            Assert.True(returnedWhileLocked, "A busy purchase document must be refused without waiting under the branch lock.");
            Assert.False(result.Succeeded);
            Assert.Contains("busy", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, await CaptureAsync());
        }

        async Task AssertSealFailureAtomicAsync(bool posting)
        {
            var before = await CaptureAsync();
            var key = await KeyAsync();
            const string constraint = "TestRejectFinancialCdnSeal";
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'PO_CDN' OR [SealedAtUtc] IS NULL)");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = posting ? await cdn.PostAsync([key]) : await cdn.RollbackAsync([key]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "A failed financial credit seal must abort the transaction.");
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] DROP CONSTRAINT [{constraint}]");
            }
            Assert.Equal(before, await CaptureAsync());
            await using var check = await _factory.CreateDbContextAsync();
            await check.Database.OpenConnectionAsync();
            await using var command = check.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }

        async Task<PoCdnOperationResult> WithBusyBranchAsync(Func<PoCdnKeyedRequest, Task<PoCdnOperationResult>> action)
        {
            var key = await KeyAsync();
            await using var holder = await _factory.CreateDbContextAsync();
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await new BranchStockTransactionLock().AcquireAsync(holder, "DEMO", "HQ");
            var attempted = branchProbe.Arm();
            var operation = action(key);
            var invoiceFree = false;
            var noteFree = false;
            try
            {
                await attempted.WaitAsync(TimeSpan.FromSeconds(20));
                async Task<bool> CanLockAsync(string table, string document)
                {
                    await using var command = holder.Database.GetDbConnection().CreateCommand();
                    command.Transaction = holder.Database.CurrentTransaction!.GetDbTransaction();
                    command.CommandText = table == "invoice"
                        ? "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @document"
                        : "SELECT DocNo FROM dbo.PoCdn WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @document";
                    foreach (var (name, value) in new[] { ("@company", "DEMO"), ("@branch", "HQ"), ("@document", document) })
                    {
                        var parameter = command.CreateParameter();
                        parameter.ParameterName = name;
                        parameter.Value = value;
                        command.Parameters.Add(parameter);
                    }
                    try { return await command.ExecuteScalarAsync() is not null; }
                    catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 1222) { return false; }
                }
                invoiceFree = await CanLockAsync("invoice", invoice.DocNo!);
                noteFree = await CanLockAsync("note", note.DocNo!);
            }
            finally
            {
                await transaction.RollbackAsync();
            }
            var result = await operation.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(invoiceFree, "A purchase credit waiting for the branch lock must not hold its invoice lock.");
            Assert.True(noteFree, "A purchase credit waiting for the branch lock must not hold its document lock.");
            return result;
        }
        if (checkLockOrder)
        {
            await AssertBusyDocumentRefusesAsync(invoiceLocked: true, posting: true);
            await AssertSealFailureAtomicAsync(posting: true);
            await AssertCurrentAsync(100m, 0m);
        }
        var posted = checkLockOrder
            ? await WithBusyBranchAsync(key => cdn.PostAsync([key]))
            : await cdn.PostAsync([await KeyAsync()]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        var creditedValue = method == StockCostMethods.Standard ? 100m : 90m;
        var creditedVariance = method == StockCostMethods.Standard ? -10m : 0m;
        await AssertCurrentAsync(creditedValue, creditedVariance);
        await CloseAsync(september);
        var creditedSnapshot = await SnapshotAsync("2026-09", 1);
        Assert.Equal((100m, creditedValue - 100m, 10m, creditedValue, 10m),
            (creditedSnapshot.Opening, creditedSnapshot.Adjustment, creditedSnapshot.Qty, creditedSnapshot.Value, creditedSnapshot.Physical));

        var beforeRefusal = await CaptureAsync();
        var refused = await cdn.RollbackAsync([await KeyAsync()]);
        Assert.False(refused.Succeeded);
        Assert.Equal(beforeRefusal, await CaptureAsync());
        await AssertCurrentAsync(creditedValue, creditedVariance);
        Assert.Equal(creditedSnapshot, await SnapshotAsync("2026-09", 1));

        await ReopenSeptemberAsync();
        if (checkLockOrder)
        {
            await AssertBusyDocumentRefusesAsync(invoiceLocked: false, posting: false);
            await AssertSealFailureAtomicAsync(posting: false);
            await AssertCurrentAsync(creditedValue, creditedVariance);
        }
        var rolledBack = checkLockOrder
            ? await WithBusyBranchAsync(key => cdn.RollbackAsync([key]))
            : await cdn.RollbackAsync([await KeyAsync()]);
        Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
        await AssertCurrentAsync(100m, 0m);
        if (checkLockOrder)
        {
            var key = await KeyAsync();
            var reposts = await Task.WhenAll(cdn.PostAsync([key]), cdn.PostAsync([key])).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(reposts, r => r.Succeeded);
            Assert.Single(reposts, r => !r.Succeeded);
        }
        else
        {
            var reposted = await cdn.PostAsync([await KeyAsync()]);
            Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        }
        await AssertCurrentAsync(creditedValue, creditedVariance);
        if (checkLockOrder)
        {
            var key = await KeyAsync();
            var rerolls = await Task.WhenAll(cdn.RollbackAsync([key]), cdn.RollbackAsync([key])).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Single(rerolls, r => r.Succeeded);
            Assert.Single(rerolls, r => !r.Succeeded);
        }
        else
        {
            var rerolled = await cdn.RollbackAsync([await KeyAsync()]);
            Assert.True(rerolled.Succeeded, rerolled.ErrorMessage);
        }
        await AssertCurrentAsync(100m, 0m);
        var deleted = await cdn.DeleteAsync([await KeyAsync()]);
        Assert.True(deleted.Succeeded, deleted.ErrorMessage);
        await CloseAsync(september);
        var finalSnapshot = await SnapshotAsync("2026-09", 2);
        Assert.Equal((100m, 0m, 10m, 100m, 10m),
            (finalSnapshot.Opening, finalSnapshot.Adjustment, finalSnapshot.Qty, finalSnapshot.Value, finalSnapshot.Physical));
        Assert.Equal(creditedSnapshot, await SnapshotAsync("2026-09", 1));
        await AssertCurrentAsync(100m, 0m);
    }

    private sealed class BranchLockProbe : IBranchStockTransactionLock
    {
        private readonly BranchStockTransactionLock _inner = new();
        private TaskCompletionSource? _attempt;

        public Task Arm()
        {
            var attempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _attempt, attempt);
            return attempt.Task;
        }

        public async Task AcquireAsync(AppDbContext db, string companyCode, string branchCode, CancellationToken cancellationToken = default)
        {
            Interlocked.Exchange(ref _attempt, null)?.TrySetResult();
            await _inner.AcquireAsync(db, companyCode, branchCode, cancellationToken);
        }
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_financial_purchase_credit_does_not_hold_documents_while_waiting_for_branch()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseClosedMonthPurchaseCreditAsync(StockCostMethods.MovingAverage, checkLockOrder: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_wac_closed_month_purchase_credit_preserves_original_snapshot_through_rollback()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await Closed_month_purchase_credit_preserves_original_snapshot_through_rollback(StockCostMethods.MovingAverage);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_standard_closed_month_purchase_credit_preserves_original_snapshot_through_rollback()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await Closed_month_purchase_credit_preserves_original_snapshot_through_rollback(StockCostMethods.Standard);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_fifo_closed_month_purchase_credit_preserves_original_snapshot_through_rollback()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await Closed_month_purchase_credit_preserves_original_snapshot_through_rollback(StockCostMethods.Fifo);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_qa_hold_purchase_return_close_reopen_and_rollback()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await Period_close_reopen_purchase_credit_note_replay_reconciles_and_rolls_back(
            StockCostMethods.MovingAverage, stockReturn: true, chronological: false, withQa: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_standard_qa_hold_purchase_return_close_reopen_and_rollback()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await Period_close_reopen_purchase_credit_note_replay_reconciles_and_rolls_back(
            StockCostMethods.Standard, stockReturn: true, chronological: false, withQa: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_fifo_qa_hold_purchase_return_close_reopen_and_rollback()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await Period_close_reopen_purchase_credit_note_replay_reconciles_and_rolls_back(
            StockCostMethods.Fifo, stockReturn: true, chronological: false, withQa: true);
    }

    [Theory]
    [InlineData("CN")]
    [InlineData("DN")]
    public Task Purchase_credit_note_replays_multiple_later_issues_and_repeats_rollback(string type) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: type == "CN" ? "cdn-replay" : "cdn-replay-dn",
            cdnReplayCase: "multiple");

    [Theory]
    [InlineData("CN", false)]
    [InlineData("DN", false)]
    [InlineData("CN", true)]
    [InlineData("DN", true)]
    public Task Purchase_credit_note_replays_partly_consumed_and_fully_later_issued_stock(
        string type, bool fullLaterDepletion) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: type == "CN" ? "cdn-replay" : "cdn-replay-dn",
            cdnReplayCase: fullLaterDepletion ? "partial-before-full-after" : "partial-before");

    [Theory]
    [InlineData("post")]
    [InlineData("rollback")]
    public Task Purchase_credit_note_and_later_issues_replay_after_a_canceled_issue(string operation) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay", cdnReplayCase: "canceled-" + operation);

    [Fact]
    public Task Purchase_credit_note_and_issue_rollback_share_business_date() =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay", cdnReplayCase: "canceled-sameday");

    [Theory]
    [InlineData("CN")]
    [InlineData("DN")]
    public Task Purchase_issue_rollback_replays_later_same_day_note(string type) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: type == "CN" ? "cdn-replay" : "cdn-replay-dn",
            cdnReplayCase: "canceled-later-note");

    [Theory]
    [InlineData("CN")]
    [InlineData("DN")]
    public Task Purchase_issue_rollback_replays_note_on_later_open_period_day(string type) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: type == "CN" ? "cdn-replay" : "cdn-replay-dn",
            cdnReplayCase: "canceled-later-nextday");

    [Theory]
    [InlineData("CN")]
    [InlineData("DN")]
    public Task Purchase_issue_rollback_reprices_partly_consumed_later_note_and_note_rolls_back_active_generation(string type) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: type == "CN" ? "cdn-replay" : "cdn-replay-dn",
            cdnReplayCase: "canceled-later-partial");

    [Theory]
    [InlineData("damaged")]
    [InlineData("consumed")]
    [InlineData("consumed-disabled")]
    public Task Purchase_issue_rollback_rejects_unproven_later_note(string reason) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay", cdnReplayCase: "canceled-later-" + reason);

    [Fact]
    public Task Purchase_credit_note_issue_rollback_rejects_damaged_earlier_note() =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay", cdnReplayCase: "canceled-damaged");

    [Theory]
    [InlineData("closed")]
    [InlineData("source")]
    [InlineData("stale")]
    [InlineData("extra")]
    [InlineData("audit")]
    [InlineData("settlement")]
    public Task Purchase_credit_note_replay_rejects_unproven_evidence(string refusal) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay", cdnReplayCase: refusal);

    [Fact]
    public Task Purchase_credit_note_replay_preserves_qa_hold() =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay", cdnReplayCase: "qa");

    [Theory]
    [InlineData("CN", "CN", 36, 54, 28, 42)]
    [InlineData("DN", "CN", 44, 66, 36, 54)]
    public async Task Multiple_financial_purchase_notes_replay_and_roll_back_in_either_order(
        string note1Type, string note2Type,
        decimal afterNote1IssueCost, decimal afterNote1FinalValue,
        decimal afterBothIssueCost, decimal afterBothFinalValue)
    {
        var day1 = FixedToday.AddDays(-5);
        var day2 = FixedToday.AddDays(-4);
        var day3 = FixedToday.AddDays(-3);
        var day4 = FixedToday.AddDays(-2);
        var day5 = FixedToday;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedMovingAveragePolicyAsync(db);
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-MULTI-CDN", PoRelNo = 1, PoDate = day1,
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-MULTI-CDN", PoRelNo = 1, Line = 1,
                ICode = "A100", IDesc = "Item A", OneTime = false, PoQty = 10m, PoPurQty = 10m,
                RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m, OverRecvQty = 0m, InvoicedQty = 0m,
                StdUom = "EA", PurchaseUom = "EA", PackSz = 1m, PoUnitPrice = 10m,
                Amount = 100m, NetAmount = 100m, CurCode = "MYR"
            });
            await db.SaveChangesAsync();
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var gr = new IvGoodsReceiptService(_factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(day5), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var grDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = day1, RefNo = "GR-MCDN",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-MULTI-CDN", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(grDraft.Succeeded, grDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([grDraft.BatchNo])).Succeeded);

        var pi = new PoInvoiceService(_factory, tenant, access.Object, new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(day5), new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var piDraft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = day2, VendorCode = "SUP01", InvNo = "SUP-PI-MCDN",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest { PoNo = "PO-MULTI-CDN", PoRelNo = 1, PoLineNo = 1, ICode = "A100", IDesc = "Item A", Qty = 10m, UnitPrice = 10m, SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR" }]
        });
        Assert.True(piDraft.Succeeded, piDraft.ErrorMessage);
        var piDoc = (await pi.GetAsync(piDraft.DocNo!)).Document!;
        Assert.True((await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = piDoc.DocNo, RowVersion = piDoc.RowVersion }])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100").Select(b => b.Id).SingleAsync();

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
        var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = day5,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 4m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
        Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);

        var cdn = new PoCdnService(_factory, tenant, access.Object, new FakePoCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(day5), new PoCdnRepository(),
            new PoInvoiceRepository(), new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), posting, NullLogger<PoCdnService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            cdnCostAdjustments: new PurchaseCdnCostAdjustmentService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());

        // Note 1 on day4 (unitAdj = 1 -> +-10), Note 2 on day3 (BEFORE Note 1, unitAdj = 2 -> -20)
        var note1Draft = await cdn.SaveNewAsync(new PoCdnSaveRequest
        {
            Type = note1Type, DocDate = day4, VendorCode = "SUP01", InvNo = piDoc.DocNo,
            ReturnStock = false, Currency = "MYR", ReasonCode = "PRICE_ADJUSTMENT",
            SupplierDocNo = "SUP-NOTE-1", SupplierDocDate = day4, TaxGrCode = "SR",
            Lines = [new PoCdnLineRequest { InvLineNo = 1, ICode = "A100", Qty = 10m, UnitPrice = 1m, ItemGlCode = "GLPUR" }]
        });
        Assert.True(note1Draft.Succeeded, note1Draft.ErrorMessage);

        var note2Draft = await cdn.SaveNewAsync(new PoCdnSaveRequest
        {
            Type = note2Type, DocDate = day3, VendorCode = "SUP01", InvNo = piDoc.DocNo,
            ReturnStock = false, Currency = "MYR", ReasonCode = "PRICE_ADJUSTMENT",
            SupplierDocNo = "SUP-NOTE-2", SupplierDocDate = day3, TaxGrCode = "SR",
            Lines = [new PoCdnLineRequest { InvLineNo = 1, ICode = "A100", Qty = 10m, UnitPrice = 2m, ItemGlCode = "GLPUR" }]
        });
        Assert.True(note2Draft.Succeeded, note2Draft.ErrorMessage);

        async Task<PoCdnKeyedRequest> KeyForAsync(string docNo)
        {
            var doc = (await cdn.GetAsync(docNo)).Document!;
            return new PoCdnKeyedRequest { DocNo = doc.DocNo, RowVersion = doc.RowVersion };
        }
        async Task AssertPoolAsync(decimal expectedIssueCost, decimal expectedFinalValue)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((6m, expectedFinalValue), (state.OnHandBaseQty, state.InventoryValue));
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == miDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var facts = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(expectedIssueCost, Assert.Single(facts).CostAmount);
        }

        // Post Note 1 (day4), then post Note 2 (day3, BEFORE Note 1!)
        var p1 = await cdn.PostAsync([await KeyForAsync(note1Draft.DocNo!)]);
        Assert.True(p1.Succeeded, p1.ErrorMessage);
        await AssertPoolAsync(afterNote1IssueCost, afterNote1FinalValue);

        var p2 = await cdn.PostAsync([await KeyForAsync(note2Draft.DocNo!)]);
        Assert.True(p2.Succeeded, p2.ErrorMessage);
        await AssertPoolAsync(afterBothIssueCost, afterBothFinalValue);

        // Roll back Note 2 FIRST (while later Note 1 stays active!)
        var r2 = await cdn.RollbackAsync([await KeyForAsync(note2Draft.DocNo!)]);
        Assert.True(r2.Succeeded, r2.ErrorMessage);
        await AssertPoolAsync(afterNote1IssueCost, afterNote1FinalValue);

        // Repost Note 2, then roll back Note 1 FIRST, then roll back Note 2
        var rp2 = await cdn.PostAsync([await KeyForAsync(note2Draft.DocNo!)]);
        Assert.True(rp2.Succeeded, rp2.ErrorMessage);
        await AssertPoolAsync(afterBothIssueCost, afterBothFinalValue);

        var r1 = await cdn.RollbackAsync([await KeyForAsync(note1Draft.DocNo!)]);
        Assert.True(r1.Succeeded, r1.ErrorMessage);
        await AssertPoolAsync(32m, 48m);

        var r2Again = await cdn.RollbackAsync([await KeyForAsync(note2Draft.DocNo!)]);
        Assert.True(r2Again.Succeeded, r2Again.ErrorMessage);
        await AssertPoolAsync(40m, 60m);
    }

    [Theory]
    [InlineData("CN", false, "MI")]
    [InlineData("DN", false, "MI")]
    [InlineData("CN", true, "MI")]
    [InlineData("DN", true, "MI")]
    [InlineData("CN", false, "SA_DO")]
    [InlineData("DN", false, "SC")]
    public async Task Fifo_backdated_purchase_note_replays_partial_and_full_later_issues_and_repeats_rollback(
        string cdnType, bool fullDepletion, string issueKind)
    {
        var day1 = FixedToday.AddDays(-5);
        var day2 = FixedToday.AddDays(-4);
        var day3 = FixedToday.AddDays(-3);
        var day5 = FixedToday;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-FIFO-CDN", PoRelNo = 1, PoDate = day1,
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-FIFO-CDN", PoRelNo = 1, Line = 1,
                ICode = "A100", IDesc = "Item A", OneTime = false, PoQty = 10m, PoPurQty = 10m,
                RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m, OverRecvQty = 0m, InvoicedQty = 0m,
                StdUom = "EA", PurchaseUom = "EA", PackSz = 1m, PoUnitPrice = 10m,
                Amount = 100m, NetAmount = 100m, CurCode = "MYR"
            });
            if (issueKind == "SA_DO")
            {
                var stockA100 = await db.IvStockMasters.SingleAsync(s => s.CompanyCode == "DEMO" && s.ICode == "A100");
                stockA100.SellingUom = "EA";
                stockA100.StdPackSize = 1m;
                stockA100.SellingGlCode ??= "GLSLS";
                if (!await db.IvMsCodes.AnyAsync(x => x.Code == "NET30" && x.CodeType == IvMsCodeTypes.PayCode))
                    db.IvMsCodes.Add(new IvMsCode { Code = "NET30", Name = "Net 30", CodeType = IvMsCodeTypes.PayCode });
                if (!await db.SaPaymentTerms.AnyAsync(x => x.CompanyCode == "DEMO" && x.PayCode == "NET30"))
                    db.SaPaymentTerms.Add(new SaPaymentTerm { CompanyCode = "DEMO", PayCode = "NET30", PayDesc = "Net 30", Days = 30, IsActive = true });
                if (!await db.SaSalesReps.AnyAsync(x => x.CompanyCode == "DEMO" && x.SrepCode == "SM1"))
                    db.SaSalesReps.Add(new SaSalesRep { CompanyCode = "DEMO", SrepCode = "SM1", SrepName = "Sales One", IsActive = true });
                db.SaCusts.Add(new SaCust
                {
                    CompanyCode = "DEMO", CustCode = "CUST01", CustName = "Customer 1",
                    Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1"
                });
            }
            await db.SaveChangesAsync();
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var gr = new IvGoodsReceiptService(_factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(day5), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var grDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = day1, RefNo = "GR-FIFO-CDN",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-FIFO-CDN", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(grDraft.Succeeded, grDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([grDraft.BatchNo])).Succeeded);

        var pi = new PoInvoiceService(_factory, tenant, access.Object, new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(day5), new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var piDraft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = day2, VendorCode = "SUP01", InvNo = "SUP-PI-FIFOCDN",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest { PoNo = "PO-FIFO-CDN", PoRelNo = 1, PoLineNo = 1, ICode = "A100", IDesc = "Item A", Qty = 10m, UnitPrice = 10m, SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR" }]
        });
        Assert.True(piDraft.Succeeded, piDraft.ErrorMessage);
        var piDoc = (await pi.GetAsync(piDraft.DocNo!)).Document!;
        Assert.True((await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = piDoc.DocNo, RowVersion = piDoc.RowVersion }])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100").Select(b => b.Id).SingleAsync();

        var issueQty = fullDepletion ? 10m : 4m;
        var issueBatchNo = 0;
        if (issueKind == "MI")
        {
            var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
            var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = day5,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = issueQty, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
                }]
            });
            Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
            Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);
            issueBatchNo = miDraft.BatchNo;
        }
        else if (issueKind == "SC")
        {
            var scrap = InventoryLedgerTestFixture.CreateScrap(_factory, day5, enableBackdatedReplay: true);
            var scDraft = await scrap.SaveNewAsync(new IvScrapSaveRequest
            {
                TrxDate = day5,
                Lines = [new IvScrapLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = issueQty, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m, Reason = IvScrapReasons.Damaged
                }]
            });
            Assert.True(scDraft.Succeeded, scDraft.ErrorMessage);
            Assert.True((await scrap.PostAsync([scDraft.BatchNo])).Succeeded);
            issueBatchNo = scDraft.BatchNo;
        }
        else if (issueKind == "SA_DO")
        {
            var doRepo = new SaDoRepository();
            var soRepo = new SaSoRepository();
            var postingRepo = new IvStockPostingRepository();
            var doService = new SaDoService(_factory, tenant, access.Object,
                new FakeDoDocumentNumberingService(), new FixedCurrentDateService(day5),
                doRepo, new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
                new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
                posting, new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
                soRepo, new SaDocApplicationService(soRepo, doRepo),
                new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
            var doDraft = await doService.SaveNewAsync(new SaDoSaveRequest
            {
                DoDate = day5, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
                Lines = [new SaDoLineRequest { ICode = "A100", Qty = issueQty, UnitPrice = 20m, FrWarehouse = "MAIN" }]
            });
            Assert.True(doDraft.Succeeded, doDraft.ErrorMessage);
            var doToken = (await doService.GetAsync(doDraft.DoNo!)).Document!.RowVersion;
            var doShip = await doService.AddShipmentAsync(doDraft.DoNo!, false, doToken);
            Assert.True(doShip.Succeeded, doShip.ErrorMessage);
            doToken = (await doService.GetAsync(doDraft.DoNo!)).Document!.RowVersion;
            Assert.True((await doService.PostAsync([new SaDoKeyedRequest { DoNo = doDraft.DoNo!, RowVersion = doToken }])).Succeeded);
            await using var db = await _factory.CreateDbContextAsync();
            issueBatchNo = await db.IvTrxHistories.Where(h => h.DoNo == doDraft.DoNo && h.TrxType == IvTrxTypes.SalesOut)
                .Select(h => h.BatchNo).SingleAsync();
        }

        var cdn = new PoCdnService(_factory, tenant, access.Object, new FakePoCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(day5), new PoCdnRepository(),
            new PoInvoiceRepository(), new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), posting, NullLogger<PoCdnService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            cdnCostAdjustments: new PurchaseCdnCostAdjustmentService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var cdnDraft = await cdn.SaveNewAsync(new PoCdnSaveRequest
        {
            Type = cdnType, DocDate = day3, VendorCode = "SUP01", InvNo = piDoc.DocNo,
            ReturnStock = false, Currency = "MYR", ReasonCode = "PRICE_ADJUSTMENT",
            SupplierDocNo = $"SUP-FIFO-{cdnType}-{(fullDepletion ? "FULL" : "PART")}-{issueKind}",
            SupplierDocDate = day3, TaxGrCode = "SR",
            Lines = [new PoCdnLineRequest { InvLineNo = 1, ICode = "A100", Qty = 10m, UnitPrice = 2m, ItemGlCode = "GLPUR" }]
        });
        Assert.True(cdnDraft.Succeeded, cdnDraft.ErrorMessage);

        async Task<PoCdnKeyedRequest> CdnKeyAsync()
        {
            var doc = (await cdn.GetAsync(cdnDraft.DocNo!)).Document!;
            return new PoCdnKeyedRequest { DocNo = doc.DocNo, RowVersion = doc.RowVersion };
        }

        var delta = cdnType == "CN" ? -20m : 20m;
        var remainingQty = 10m - issueQty;
        var revaluedLayerTotal = 100m + delta;
        var expectedRevaluedIssueCost = StockLedgerPrecision.Money(revaluedLayerTotal * issueQty / 10m);
        var expectedRevaluedRemaining = StockLedgerPrecision.Money(revaluedLayerTotal - expectedRevaluedIssueCost);
        var expectedOriginalIssueCost = StockLedgerPrecision.Money(100m * issueQty / 10m);
        var expectedOriginalRemaining = StockLedgerPrecision.Money(100m - expectedOriginalIssueCost);

        async Task AssertStateAsync(decimal issueCost, decimal remainingValue, decimal accumAdj)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((remainingQty, remainingValue), (state.OnHandBaseQty, state.InventoryValue));
            var layer = await db.StockFifoLayers.SingleAsync(l => l.ItemCode == "A100");
            Assert.Equal((remainingQty, remainingValue, accumAdj),
                (layer.RemainingQty, layer.RemainingValue, layer.AccumulatedAdjustment));
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueBatchNo && h.EntryRole == "ORIGINAL");
            var facts = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(issueCost, Assert.Single(facts).CostAmount);
        }

        for (var cycle = 0; cycle < 2; cycle++)
        {
            var post = await cdn.PostAsync([await CdnKeyAsync()]);
            Assert.True(post.Succeeded, post.ErrorMessage);
            await AssertStateAsync(expectedRevaluedIssueCost, expectedRevaluedRemaining, delta);

            var rollback = await cdn.RollbackAsync([await CdnKeyAsync()]);
            Assert.True(rollback.Succeeded, rollback.ErrorMessage);
            await AssertStateAsync(expectedOriginalIssueCost, expectedOriginalRemaining, 0m);
        }
    }

    [Theory]
    [InlineData(12, false, "MI", false)]
    [InlineData(8, false, "MI", false)]
    [InlineData(12, true, "MI", false)]
    [InlineData(8, true, "SC", false)]
    [InlineData(12, false, "SA_DO", false)]
    [InlineData(12, false, "MI", true)]
    public async Task Fifo_backdated_purchase_invoice_replays_later_issues_and_repeats_rollback(
        decimal invoiceUnitPrice, bool fullDepletion, string issueKind, bool postInvoiceBeforeIssue)
    {
        var day1 = FixedToday.AddDays(-5);
        var day2 = FixedToday.AddDays(-4);
        var day5 = FixedToday;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-FIFO-PI", PoRelNo = 1, PoDate = day1,
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-FIFO-PI", PoRelNo = 1, Line = 1,
                ICode = "A100", IDesc = "Item A", OneTime = false, PoQty = 10m, PoPurQty = 10m,
                RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m, OverRecvQty = 0m, InvoicedQty = 0m,
                StdUom = "EA", PurchaseUom = "EA", PackSz = 1m, PoUnitPrice = 10m,
                Amount = 100m, NetAmount = 100m, CurCode = "MYR"
            });
            if (issueKind == "SA_DO")
            {
                var stockA100 = await db.IvStockMasters.SingleAsync(s => s.CompanyCode == "DEMO" && s.ICode == "A100");
                stockA100.SellingUom = "EA";
                stockA100.StdPackSize = 1m;
                stockA100.SellingGlCode ??= "GLSLS";
                if (!await db.IvMsCodes.AnyAsync(x => x.Code == "NET30" && x.CodeType == IvMsCodeTypes.PayCode))
                    db.IvMsCodes.Add(new IvMsCode { Code = "NET30", Name = "Net 30", CodeType = IvMsCodeTypes.PayCode });
                if (!await db.SaPaymentTerms.AnyAsync(x => x.CompanyCode == "DEMO" && x.PayCode == "NET30"))
                    db.SaPaymentTerms.Add(new SaPaymentTerm { CompanyCode = "DEMO", PayCode = "NET30", PayDesc = "Net 30", Days = 30, IsActive = true });
                if (!await db.SaSalesReps.AnyAsync(x => x.CompanyCode == "DEMO" && x.SrepCode == "SM1"))
                    db.SaSalesReps.Add(new SaSalesRep { CompanyCode = "DEMO", SrepCode = "SM1", SrepName = "Sales One", IsActive = true });
                db.SaCusts.Add(new SaCust
                {
                    CompanyCode = "DEMO", CustCode = "CUST01", CustName = "Customer 1",
                    Currency = "MYR", PayCode = "NET30", SalesmanCode = "SM1"
                });
            }
            await db.SaveChangesAsync();
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var gr = new IvGoodsReceiptService(_factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(day5), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var grDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = day1, RefNo = "GR-FIFO-PI",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-FIFO-PI", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(grDraft.Succeeded, grDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([grDraft.BatchNo])).Succeeded);

        var pi = new PoInvoiceService(_factory, tenant, access.Object, new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(day5), new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var piDraft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = day2, VendorCode = "SUP01", InvNo = "SUP-PI-FIFO-RPL",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 50m,
            Lines = [new PoInvoiceLineRequest { PoNo = "PO-FIFO-PI", PoRelNo = 1, PoLineNo = 1, ICode = "A100", IDesc = "Item A", Qty = 10m, UnitPrice = invoiceUnitPrice, SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR" }]
        });
        Assert.True(piDraft.Succeeded, piDraft.ErrorMessage);

        async Task<PoInvoiceKeyedRequest> PiKeyAsync()
        {
            var doc = (await pi.GetAsync(piDraft.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = doc.DocNo, RowVersion = doc.RowVersion };
        }

        if (postInvoiceBeforeIssue)
        {
            var fastPost = await pi.PostAsync([await PiKeyAsync()]);
            Assert.True(fastPost.Succeeded, fastPost.ErrorMessage);
        }

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100").Select(b => b.Id).SingleAsync();

        var issueQty = fullDepletion ? 10m : 4m;
        var issueBatchNo = 0;
        if (issueKind == "MI")
        {
            var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
            var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = day5,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = issueQty, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
                }]
            });
            Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
            Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);
            issueBatchNo = miDraft.BatchNo;
        }
        else if (issueKind == "SC")
        {
            var scrap = InventoryLedgerTestFixture.CreateScrap(_factory, day5, enableBackdatedReplay: true);
            var scDraft = await scrap.SaveNewAsync(new IvScrapSaveRequest
            {
                TrxDate = day5,
                Lines = [new IvScrapLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = issueQty, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m, Reason = IvScrapReasons.Damaged
                }]
            });
            Assert.True(scDraft.Succeeded, scDraft.ErrorMessage);
            Assert.True((await scrap.PostAsync([scDraft.BatchNo])).Succeeded);
            issueBatchNo = scDraft.BatchNo;
        }
        else if (issueKind == "SA_DO")
        {
            var doRepo = new SaDoRepository();
            var soRepo = new SaSoRepository();
            var postingRepo = new IvStockPostingRepository();
            var doService = new SaDoService(_factory, tenant, access.Object,
                new FakeDoDocumentNumberingService(), new FixedCurrentDateService(day5),
                doRepo, new SaCustRepository(_factory), new IvStockMasterRepository(_factory),
                new IvStockCommonRepository(_factory), new IvStockTransactionRepository(), postingRepo,
                posting, new IvSpShipmentService(postingRepo, new IvStockTransactionRepository(), new RunningNumberService()),
                soRepo, new SaDocApplicationService(soRepo, doRepo),
                new SaCustLookupService(_factory, tenant), NullLogger<SaDoService>.Instance);
            var doDraft = await doService.SaveNewAsync(new SaDoSaveRequest
            {
                DoDate = day5, CustCode = "CUST01", Currency = "MYR", PayCode = "NET30", SalesRep = "SM1",
                Lines = [new SaDoLineRequest { ICode = "A100", Qty = issueQty, UnitPrice = 20m, FrWarehouse = "MAIN" }]
            });
            Assert.True(doDraft.Succeeded, doDraft.ErrorMessage);
            var doToken = (await doService.GetAsync(doDraft.DoNo!)).Document!.RowVersion;
            var doShip = await doService.AddShipmentAsync(doDraft.DoNo!, false, doToken);
            Assert.True(doShip.Succeeded, doShip.ErrorMessage);
            doToken = (await doService.GetAsync(doDraft.DoNo!)).Document!.RowVersion;
            Assert.True((await doService.PostAsync([new SaDoKeyedRequest { DoNo = doDraft.DoNo!, RowVersion = doToken }])).Succeeded);
            await using var db = await _factory.CreateDbContextAsync();
            issueBatchNo = await db.IvTrxHistories.Where(h => h.DoNo == doDraft.DoNo && h.TrxType == IvTrxTypes.SalesOut)
                .Select(h => h.BatchNo).SingleAsync();
        }

        var delta = StockLedgerPrecision.Money((invoiceUnitPrice - 10m) * 10m);
        var remainingQty = 10m - issueQty;
        var revaluedLayerTotal = 100m + delta;
        var expectedRevaluedIssueCost = StockLedgerPrecision.Money(revaluedLayerTotal * issueQty / 10m);
        var expectedRevaluedRemaining = StockLedgerPrecision.Money(revaluedLayerTotal - expectedRevaluedIssueCost);
        var expectedOriginalIssueCost = StockLedgerPrecision.Money(100m * issueQty / 10m);
        var expectedOriginalRemaining = StockLedgerPrecision.Money(100m - expectedOriginalIssueCost);

        async Task AssertStateAsync(decimal issueCost, decimal remainingValue, decimal accumAdj, decimal invoicedQty)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((remainingQty, remainingValue), (state.OnHandBaseQty, state.InventoryValue));
            var layer = await db.StockFifoLayers.SingleAsync(l => l.ItemCode == "A100");
            Assert.Equal((remainingQty, remainingValue, accumAdj),
                (layer.RemainingQty, layer.RemainingValue, layer.AccumulatedAdjustment));
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueBatchNo && h.EntryRole == "ORIGINAL");
            var facts = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]))[history.Id];
            Assert.Equal(issueCost, Assert.Single(facts).CostAmount);
            var poLine = await db.PoOrderDetails.SingleAsync(l => l.PoNo == "PO-FIFO-PI" && l.Line == 1);
            Assert.Equal(invoicedQty, poLine.InvoicedQty);
            var watermark = await db.StockPostingBranchSequences.Where(s => s.CompanyCode == "DEMO" && s.BranchCode == "HQ")
                .Select(s => s.LastSequence).SingleAsync();
            Assert.True(await StockReplayInvoiceIssueAudit.ValidateForSnapshotAsync(
                db, "DEMO", "HQ", new DateTime(day5.Year, day5.Month, 1).AddMonths(1), watermark, CancellationToken.None));
        }

        if (postInvoiceBeforeIssue)
        {
            await AssertStateAsync(expectedRevaluedIssueCost, expectedRevaluedRemaining, delta, 10m);
            var firstRollback = await pi.RollbackAsync([await PiKeyAsync()]);
            Assert.True(firstRollback.Succeeded, firstRollback.ErrorMessage);
            await AssertStateAsync(expectedOriginalIssueCost, expectedOriginalRemaining, 0m, 0m);
        }

        for (var cycle = 0; cycle < 2; cycle++)
        {
            var post = await pi.PostAsync([await PiKeyAsync()]);
            Assert.True(post.Succeeded, post.ErrorMessage);
            await AssertStateAsync(expectedRevaluedIssueCost, expectedRevaluedRemaining, delta, 10m);

            var rollback = await pi.RollbackAsync([await PiKeyAsync()]);
            Assert.True(rollback.Succeeded, rollback.ErrorMessage);
            await AssertStateAsync(expectedOriginalIssueCost, expectedOriginalRemaining, 0m, 0m);
        }
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("pre-invoice-consumption")]
    [InlineData("cross-month")]
    [InlineData("later-count")]
    [InlineData("rollback-disabled")]
    public async Task Fifo_backdated_purchase_invoice_rejects_disabled_or_unsupported_tail_atomically(string scenario)
    {
        var day1 = FixedToday.AddDays(-5);
        var day2 = FixedToday.AddDays(-4);
        var day3 = FixedToday.AddDays(-3);
        var day4 = FixedToday.AddDays(-2);
        var day5 = scenario == "cross-month" ? new DateTime(FixedToday.Year, FixedToday.Month, 1).AddMonths(1) : FixedToday;
        var replayEnabled = scenario is not ("disabled" or "rollback-disabled");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-FIFO-PI-BLK", PoRelNo = 1, PoDate = day1,
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-FIFO-PI-BLK", PoRelNo = 1, Line = 1,
                ICode = "A100", IDesc = "Item A", OneTime = false, PoQty = 10m, PoPurQty = 10m,
                RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m, OverRecvQty = 0m, InvoicedQty = 0m,
                StdUom = "EA", PurchaseUom = "EA", PackSz = 1m, PoUnitPrice = 10m,
                Amount = 100m, NetAmount = 100m, CurCode = "MYR"
            });
            await db.SaveChangesAsync();
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var gr = new IvGoodsReceiptService(_factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(day5), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var grDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = day1, RefNo = "GR-FIFO-PI-BLK",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-FIFO-PI-BLK", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(grDraft.Succeeded, grDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([grDraft.BatchNo])).Succeeded);

        var pi = new PoInvoiceService(_factory, tenant, access.Object, new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(day5), new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: replayEnabled
                ? new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build()
                : null);
        var piDocDate = scenario == "pre-invoice-consumption" ? day3 : day2;
        var piDraft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = piDocDate, VendorCode = "SUP01", InvNo = "SUP-PI-FIFOBLK2",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 50m,
            Lines = [new PoInvoiceLineRequest { PoNo = "PO-FIFO-PI-BLK", PoRelNo = 1, PoLineNo = 1, ICode = "A100", IDesc = "Item A", Qty = 10m, UnitPrice = 12m, SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR" }]
        });
        Assert.True(piDraft.Succeeded, piDraft.ErrorMessage);

        if (scenario == "rollback-disabled")
        {
            var docBefore = (await pi.GetAsync(piDraft.DocNo!)).Document!;
            Assert.True((await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = docBefore.DocNo, RowVersion = docBefore.RowVersion }])).Succeeded);
        }

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100").Select(b => b.Id).SingleAsync();

        if (scenario == "pre-invoice-consumption")
        {
            var earlyIssue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
            var earlyMi = await earlyIssue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = day2,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
                }]
            });
            Assert.True(earlyMi.Succeeded, earlyMi.ErrorMessage);
            Assert.True((await earlyIssue.PostAsync([earlyMi.BatchNo])).Succeeded);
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
                    Quantity = 4m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
                }]
            });
            Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
            Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);
        }

        async Task<(int Roots, int Facts, int Adjs, decimal Qty, decimal Value, decimal LayerValue, string Status)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            var layer = await db.StockFifoLayers.SingleAsync(l => l.ItemCode == "A100");
            return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.PurchaseCostAdjustments.CountAsync(), state.OnHandBaseQty, state.InventoryValue,
                layer.RemainingValue, (await db.PoInvoices.SingleAsync(i => i.DocNo == piDraft.DocNo)).Status);
        }

        var before = await SnapshotAsync();
        var doc = (await pi.GetAsync(piDraft.DocNo!)).Document!;
        var key = new PoInvoiceKeyedRequest { DocNo = doc.DocNo, RowVersion = doc.RowVersion };
        var result = scenario == "rollback-disabled"
            ? await pi.RollbackAsync([key])
            : await pi.PostAsync([key]);
        Assert.False(result.Succeeded, $"Scenario '{scenario}' should have refused FIFO PI replay.");
        Assert.Equal(before, await SnapshotAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fifo_purchase_note_blocks_pre_cdn_consumption_and_unreplayed_later_issue(bool preCdnConsumption)
    {
        var day1 = FixedToday.AddDays(-5);
        var day2 = FixedToday.AddDays(-4);
        var day3 = FixedToday.AddDays(-3);
        var day4 = FixedToday.AddDays(-2);
        var day5 = FixedToday;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-FIFO-BLOCK", PoRelNo = 1, PoDate = day1,
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-FIFO-BLOCK", PoRelNo = 1, Line = 1,
                ICode = "A100", IDesc = "Item A", OneTime = false, PoQty = 10m, PoPurQty = 10m,
                RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m, OverRecvQty = 0m, InvoicedQty = 0m,
                StdUom = "EA", PurchaseUom = "EA", PackSz = 1m, PoUnitPrice = 10m,
                Amount = 100m, NetAmount = 100m, CurCode = "MYR"
            });
            await db.SaveChangesAsync();
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: preCdnConsumption);
        var gr = new IvGoodsReceiptService(_factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(day5), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var grDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = day1, RefNo = "GR-FIFO-BLK",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-FIFO-BLOCK", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(grDraft.Succeeded, grDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([grDraft.BatchNo])).Succeeded);

        var pi = new PoInvoiceService(_factory, tenant, access.Object, new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(day5), new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "false" }).Build());
        var piDraft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = day2, VendorCode = "SUP01", InvNo = "SUP-PI-FIFOBLK",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest { PoNo = "PO-FIFO-BLOCK", PoRelNo = 1, PoLineNo = 1, ICode = "A100", IDesc = "Item A", Qty = 10m, UnitPrice = 10m, SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR" }]
        });
        Assert.True(piDraft.Succeeded, piDraft.ErrorMessage);
        var piDoc = (await pi.GetAsync(piDraft.DocNo!)).Document!;
        Assert.True((await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = piDoc.DocNo, RowVersion = piDoc.RowVersion }])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100").Select(b => b.Id).SingleAsync();

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: preCdnConsumption);
        if (preCdnConsumption)
        {
            var preMi = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = day3,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
                }]
            });
            Assert.True(preMi.Succeeded, preMi.ErrorMessage);
            Assert.True((await issue.PostAsync([preMi.BatchNo])).Succeeded);
        }
        var laterMi = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = day5,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(laterMi.Succeeded, laterMi.ErrorMessage);
        Assert.True((await issue.PostAsync([laterMi.BatchNo])).Succeeded);

        var cdn = new PoCdnService(_factory, tenant, access.Object, new FakePoCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(day5), new PoCdnRepository(),
            new PoInvoiceRepository(), new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), posting, NullLogger<PoCdnService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            cdnCostAdjustments: new PurchaseCdnCostAdjustmentService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = preCdnConsumption ? "true" : "false" }).Build());
        var cdnDraft = await cdn.SaveNewAsync(new PoCdnSaveRequest
        {
            Type = "CN", DocDate = day4, VendorCode = "SUP01", InvNo = piDoc.DocNo,
            ReturnStock = false, Currency = "MYR", ReasonCode = "PRICE_ADJUSTMENT",
            SupplierDocNo = "SUP-FIFO-BLK", SupplierDocDate = day4, TaxGrCode = "SR",
            Lines = [new PoCdnLineRequest { InvLineNo = 1, ICode = "A100", Qty = 10m, UnitPrice = 2m, ItemGlCode = "GLPUR" }]
        });
        Assert.True(cdnDraft.Succeeded, cdnDraft.ErrorMessage);
        var doc = (await cdn.GetAsync(cdnDraft.DocNo!)).Document!;
        var post = await cdn.PostAsync([new PoCdnKeyedRequest { DocNo = doc.DocNo, RowVersion = doc.RowVersion }]);
        Assert.False(post.Succeeded);
        Assert.Contains("later stock costing needs replay", post.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("CN", -20)]
    [InlineData("DN", 20)]
    public async Task Standard_cost_backdated_purchase_credit_note_posts_and_rolls_back_before_later_issue(
        string cdnType, decimal expectedPpv)
    {
        var day1 = FixedToday.AddDays(-5);
        var day2 = FixedToday.AddDays(-4);
        var day3 = FixedToday.AddDays(-3);
        var day5 = FixedToday;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-STD-CDN", PoRelNo = 1, PoDate = day1,
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-STD-CDN", PoRelNo = 1, Line = 1,
                ICode = "A100", IDesc = "Item A", OneTime = false, PoQty = 10m, PoPurQty = 10m,
                RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m, OverRecvQty = 0m, InvoicedQty = 0m,
                StdUom = "EA", PurchaseUom = "EA", PackSz = 1m, PoUnitPrice = 10m,
                Amount = 100m, NetAmount = 100m, CurCode = "MYR"
            });
            await db.SaveChangesAsync();
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var gr = new IvGoodsReceiptService(_factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(day5), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var grDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = day1, RefNo = "GR-STD-CDN",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-STD-CDN", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(grDraft.Succeeded, grDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([grDraft.BatchNo])).Succeeded);

        var pi = new PoInvoiceService(_factory, tenant, access.Object, new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(day5), new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var piDraft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = day2, VendorCode = "SUP01", InvNo = "SUP-PI-STDCDN",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest { PoNo = "PO-STD-CDN", PoRelNo = 1, PoLineNo = 1, ICode = "A100", IDesc = "Item A", Qty = 10m, UnitPrice = 10m, SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR" }]
        });
        Assert.True(piDraft.Succeeded, piDraft.ErrorMessage);
        var piDoc = (await pi.GetAsync(piDraft.DocNo!)).Document!;
        Assert.True((await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = piDoc.DocNo, RowVersion = piDoc.RowVersion }])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100").Select(b => b.Id).SingleAsync();

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
        var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = day5,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 4m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
        Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);

        var cdn = new PoCdnService(_factory, tenant, access.Object, new FakePoCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(day5), new PoCdnRepository(),
            new PoInvoiceRepository(), new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), posting, NullLogger<PoCdnService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            cdnCostAdjustments: new PurchaseCdnCostAdjustmentService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var cdnDraft = await cdn.SaveNewAsync(new PoCdnSaveRequest
        {
            Type = cdnType, DocDate = day3, VendorCode = "SUP01", InvNo = piDoc.DocNo,
            ReturnStock = false, Currency = "MYR", ReasonCode = "PRICE_ADJUSTMENT",
            SupplierDocNo = $"SUP-STD-{cdnType}", SupplierDocDate = day3, TaxGrCode = "SR",
            Lines = [new PoCdnLineRequest { InvLineNo = 1, ICode = "A100", Qty = 10m, UnitPrice = 2m, ItemGlCode = "GLPUR" }]
        });
        Assert.True(cdnDraft.Succeeded, cdnDraft.ErrorMessage);

        async Task<PoCdnKeyedRequest> CdnKeyAsync()
        {
            var doc = (await cdn.GetAsync(cdnDraft.DocNo!)).Document!;
            return new PoCdnKeyedRequest { DocNo = doc.DocNo, RowVersion = doc.RowVersion };
        }

        for (var cycle = 0; cycle < 2; cycle++)
        {
            var post = await cdn.PostAsync([await CdnKeyAsync()]);
            Assert.True(post.Succeeded, post.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                Assert.Equal((6m, 60m), (state.OnHandBaseQty, state.InventoryValue));
                var activeAdj = await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentNo == cdnDraft.DocNo && a.ReversesAdjustmentId == null)
                    .OrderByDescending(a => a.Id).FirstAsync();
                Assert.Equal((0m, expectedPpv), (activeAdj.InventoryAdjustmentAmount, activeAdj.ConsumedVarianceAmount));
            }
            var rollback = await cdn.RollbackAsync([await CdnKeyAsync()]);
            Assert.True(rollback.Succeeded, rollback.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                Assert.Equal((6m, 60m), (state.OnHandBaseQty, state.InventoryValue));
            }
        }
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage, 180, 120, 130, 130)]
    [InlineData(StockCostMethods.Standard, 120, 80, 80, 80)]
    [InlineData(StockCostMethods.Fifo, 220, 80, 160, 100)]
    public async Task Stock_returning_purchase_credit_note_replays_later_issue_and_repeats_rollback(
        string costMethod,
        decimal baselineValue,
        decimal baselineIssueCost,
        decimal postedValue,
        decimal postedIssueCost)
    {
        var day1 = FixedToday.AddDays(-5);
        var day2 = FixedToday.AddDays(-4);
        var day3 = FixedToday.AddDays(-3);
        var day4 = FixedToday.AddDays(-2);
        var day5 = FixedToday;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            db.StockCostPolicyRevisions.Add(new StockCostPolicyRevision
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CostMethod = costMethod,
                EffectiveFrom = new DateTime(2026, 1, 1), Status = StockCostPolicyStatuses.Active,
                ApprovedBy = "TEST", ApprovedAtUtc = DateTime.UtcNow, CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            if (costMethod == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-RET-CDN", PoRelNo = 1, PoDate = day1,
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-RET-CDN", PoRelNo = 1, Line = 1,
                ICode = "A100", IDesc = "Item A", OneTime = false, PoQty = 10m, PoPurQty = 10m,
                RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m, OverRecvQty = 0m, InvoicedQty = 0m,
                StdUom = "EA", PurchaseUom = "EA", PackSz = 1m, PoUnitPrice = 10m,
                Amount = 100m, NetAmount = 100m, CurCode = "MYR"
            });
            await db.SaveChangesAsync();
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var gr = new IvGoodsReceiptService(_factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(day5), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var grDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = day1, RefNo = "GR-RET-CDN",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-RET-CDN", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(grDraft.Succeeded, grDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([grDraft.BatchNo])).Succeeded);

        var pi = new PoInvoiceService(_factory, tenant, access.Object, new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(day5), new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var piDraft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = day2, VendorCode = "SUP01", InvNo = "SUP-PI-RETCDN",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest { PoNo = "PO-RET-CDN", PoRelNo = 1, PoLineNo = 1, ICode = "A100", IDesc = "Item A", Qty = 10m, UnitPrice = 10m, SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR" }]
        });
        Assert.True(piDraft.Succeeded, piDraft.ErrorMessage);
        var piDoc = (await pi.GetAsync(piDraft.DocNo!)).Document!;
        Assert.True((await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = piDoc.DocNo, RowVersion = piDoc.RowVersion }])).Succeeded);

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, day5, enableBackdatedReplay: true);
        var mrDraft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day4, RefNo = "MR-RET-CDN-HIGH",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 20m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(mrDraft.Succeeded, mrDraft.ErrorMessage);
        Assert.True((await mr.PostAsync([mrDraft.BatchNo])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100").Select(b => b.Id).SingleAsync();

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

        var cdn = new PoCdnService(_factory, tenant, access.Object, new FakePoCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(day5), new PoCdnRepository(),
            new PoInvoiceRepository(), new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), posting, NullLogger<PoCdnService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            cdnCostAdjustments: new PurchaseCdnCostAdjustmentService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var cdnDraft = await cdn.SaveNewAsync(new PoCdnSaveRequest
        {
            Type = "CN", DocDate = day3, VendorCode = "SUP01", InvNo = piDoc.DocNo,
            ReturnStock = true, Currency = "MYR", ReasonCode = "RETURN",
            SupplierDocNo = "SUP-CN-RET-01", SupplierDocDate = day3, TaxGrCode = "SR",
            Lines = [new PoCdnLineRequest
            {
                InvLineNo = 1, IsStockReturn = true, ICode = "A100", Qty = 4m, UnitPrice = 10m,
                StdCustPSize = 1m, TaxGroup = "SR", ItemGlCode = "GLPUR",
                PoNo = "PO-RET-CDN", PoRelNo = 1, PoLineNo = 1,
                FromBalLocId = pileId, FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(cdnDraft.Succeeded, cdnDraft.ErrorMessage);

        async Task<PoCdnKeyedRequest> CdnKeyAsync()
        {
            var doc = (await cdn.GetAsync(cdnDraft.DocNo!)).Document!;
            return new PoCdnKeyedRequest { DocNo = doc.DocNo, RowVersion = doc.RowVersion };
        }

        async Task AssertLedgerAsync(decimal expectedQty, decimal expectedValue, decimal expectedIssueCost, bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((expectedQty, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(expectedQty, (await db.IvBalLocs.SingleAsync(b => b.Id == pileId)).StdQty);
            var orderLine = await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-RET-CDN");
            Assert.Equal(10m, orderLine.RecvQty);
            Assert.Equal(10m, orderLine.InvoicedQty);
            Assert.Equal(posted ? 4m : 0m, orderLine.ReturnQty);
            if (costMethod == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.ToListAsync();
                Assert.Equal(expectedQty, StockLedgerPrecision.Quantity(layers.Sum(l => l.RemainingQty)));
                Assert.Equal(expectedValue, StockLedgerPrecision.Money(layers.Sum(l => l.RemainingValue)));
            }
            var miHist = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == miDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var miFacts = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [miHist]);
            Assert.Equal(expectedIssueCost, StockLedgerPrecision.Money(miFacts[miHist.Id].Sum(f => f.CostAmount)));
            var note = await db.PoCdns.SingleAsync(c => c.DocNo == cdnDraft.DocNo);
            Assert.Equal(posted ? "POSTED" : "NEW", note.Status);
            var adjs = await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentNo == cdnDraft.DocNo).ToListAsync();
            if (posted)
            {
                Assert.Contains(adjs, a => a.AdjustmentType == "PURCHASE_RETURN_VARIANCE" && a.ReversesAdjustmentId == null && a.InventoryAdjustmentAmount == 0m);
                Assert.Equal(-40m, StockLedgerPrecision.Money(adjs.Sum(a => a.TotalAdjustmentAmount)));
            }
            else
            {
                Assert.Equal(0m, StockLedgerPrecision.Money(adjs.Sum(a => a.TotalAdjustmentAmount)));
            }
        }

        var missingInventoryLedger = new Mock<IIvInventoryPostingService>();
        missingInventoryLedger.Setup(p => p.PrepareStockReturnCdnReplayInTransactionAsync(
                It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((default(StockReturnCdnReplayPlan?), default(DateTime?), default(string?)));
        missingInventoryLedger.Setup(p => p.BeginPostingInTransactionAsync(
                It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockPostingBeginResult(false, false, null, null));
        PoCdnService IncompleteCdn(string missing) => new(_factory, tenant, access.Object, new FakePoCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(day5), new PoCdnRepository(),
            new PoInvoiceRepository(), new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), missing == "inventory" ? missingInventoryLedger.Object : posting,
            NullLogger<PoCdnService>.Instance, stockCoordinator: coordinator,
            costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: missing == "adjustments" ? null : new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            cdnCostAdjustments: missing == "cdn" ? null : new PurchaseCdnCostAdjustmentService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        async Task<(int Postings, int Facts, int Histories, int Batches)> RecordCountsAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.IvTrxHistories.CountAsync(), await db.IvTrxBatches.CountAsync());
        }
        async Task AssertIncompleteRefusedAsync(bool rollback, bool posted)
        {
            foreach (var missing in new[] { "adjustments", "cdn", "inventory" })
            {
                var before = await RecordCountsAsync();
                var service = IncompleteCdn(missing);
                var result = rollback ? await service.RollbackAsync([await CdnKeyAsync()]) : await service.PostAsync([await CdnKeyAsync()]);
                Assert.False(result.Succeeded);
                Assert.Contains("cost", result.ErrorMessage ?? result.Posting.FirstOrDefault()?.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(before, await RecordCountsAsync());
                await AssertLedgerAsync(posted ? 8m : 12m, posted ? postedValue : baselineValue,
                    posted ? postedIssueCost : baselineIssueCost, posted);
            }
        }
        await AssertLedgerAsync(12m, baselineValue, baselineIssueCost, posted: false);
        await AssertIncompleteRefusedAsync(rollback: false, posted: false);
        for (var cycle = 0; cycle < 2; cycle++)
        {
            var post = await cdn.PostAsync([await CdnKeyAsync()]);
            Assert.True(post.Succeeded, post.ErrorMessage ?? post.Posting.FirstOrDefault()?.ErrorMessage);
            await AssertLedgerAsync(8m, postedValue, postedIssueCost, posted: true);

            if (cycle == 0)
                await AssertIncompleteRefusedAsync(rollback: true, posted: true);

            var rollback = await cdn.RollbackAsync([await CdnKeyAsync()]);
            Assert.True(rollback.Succeeded, rollback.ErrorMessage ?? rollback.Posting.FirstOrDefault()?.ErrorMessage);
            await AssertLedgerAsync(12m, baselineValue, baselineIssueCost, posted: false);
        }
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("cross-month")]
    [InlineData("shortage")]
    [InlineData("later-count")]
    [InlineData("qa-hold")]
    public async Task Stock_returning_purchase_credit_note_rejects_disabled_or_unsupported_tail_atomically(string scenario)
    {
        var day1 = FixedToday.AddDays(-5);
        var day2 = FixedToday.AddDays(-4);
        var day3 = FixedToday.AddDays(-3);
        var day4 = FixedToday.AddDays(-2);
        var day5 = scenario == "cross-month" ? new DateTime(FixedToday.Year, FixedToday.Month, 1).AddMonths(1) : FixedToday;
        var replayEnabled = scenario != "disabled";

        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-RET-GUARD", PoRelNo = 1, PoDate = day1,
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-RET-GUARD", PoRelNo = 1, Line = 1,
                ICode = "A100", IDesc = "Item A", OneTime = false, PoQty = 10m, PoPurQty = 10m,
                RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m, OverRecvQty = 0m, InvoicedQty = 0m,
                StdUom = "EA", PurchaseUom = "EA", PackSz = 1m, PoUnitPrice = 10m,
                Amount = 100m, NetAmount = 100m, CurCode = "MYR"
            });
            await db.SaveChangesAsync();
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: replayEnabled,
            qaPhysical: scenario == "qa-hold" ? new QaPhysicalHoldAuthorizationService() : null);
        var gr = new IvGoodsReceiptService(_factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(day5), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var grDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = day1, RefNo = "GR-RET-GUARD",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-RET-GUARD", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(grDraft.Succeeded, grDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([grDraft.BatchNo])).Succeeded);

        var pi = new PoInvoiceService(_factory, tenant, access.Object, new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(day5), new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var piDraft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = day2, VendorCode = "SUP01", InvNo = "SUP-PI-RETGRD",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest { PoNo = "PO-RET-GUARD", PoRelNo = 1, PoLineNo = 1, ICode = "A100", IDesc = "Item A", Qty = 10m, UnitPrice = 10m, SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR" }]
        });
        Assert.True(piDraft.Succeeded, piDraft.ErrorMessage);
        var piDoc = (await pi.GetAsync(piDraft.DocNo!)).Document!;
        Assert.True((await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = piDoc.DocNo, RowVersion = piDoc.RowVersion }])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100").Select(b => b.Id).SingleAsync();

        if (scenario == "shortage")
        {
            var earlyIssue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
            var earlyMi = await earlyIssue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = day2,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = 8m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
                }]
            });
            Assert.True(earlyMi.Succeeded, earlyMi.ErrorMessage);
            Assert.True((await earlyIssue.PostAsync([earlyMi.BatchNo])).Succeeded);

            var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, day5, enableBackdatedReplay: true);
            var mrDraft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
            {
                TrxDate = day4, RefNo = "MR-RET-LATER",
                Lines = [new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                    UnitPrice = 10m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
                }]
            });
            Assert.True(mrDraft.Succeeded, mrDraft.ErrorMessage);
            Assert.True((await mr.PostAsync([mrDraft.BatchNo])).Succeeded);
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
        else if (scenario != "shortage")
        {
            var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
            var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = day5,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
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
                CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-RET-CDN",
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

        var cdn = new PoCdnService(_factory, tenant, access.Object, new FakePoCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(day5), new PoCdnRepository(),
            new PoInvoiceRepository(), new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), posting, NullLogger<PoCdnService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            cdnCostAdjustments: new PurchaseCdnCostAdjustmentService(), branchStockLock: branchLock,
            configuration: replayEnabled
                ? new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build()
                : null);
        var cdnDraft = await cdn.SaveNewAsync(new PoCdnSaveRequest
        {
            Type = "CN", DocDate = day3, VendorCode = "SUP01", InvNo = piDoc.DocNo,
            ReturnStock = true, Currency = "MYR", ReasonCode = "RETURN",
            SupplierDocNo = "SUP-CN-GRD-01", SupplierDocDate = day3, TaxGrCode = "SR",
            Lines = [new PoCdnLineRequest
            {
                InvLineNo = 1, IsStockReturn = true, ICode = "A100", Qty = 4m, UnitPrice = 10m,
                StdCustPSize = 1m, TaxGroup = "SR", ItemGlCode = "GLPUR",
                PoNo = "PO-RET-GUARD", PoRelNo = 1, PoLineNo = 1,
                FromBalLocId = pileId, FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(cdnDraft.Succeeded, cdnDraft.ErrorMessage);

        async Task<(int Roots, int Facts, int Adjs, decimal Qty, decimal Value, string Status)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.PurchaseCostAdjustments.CountAsync(), state.OnHandBaseQty, state.InventoryValue,
                (await db.PoCdns.SingleAsync(c => c.DocNo == cdnDraft.DocNo)).Status);
        }

        var before = await SnapshotAsync();
        var doc = (await cdn.GetAsync(cdnDraft.DocNo!)).Document!;
        var result = await cdn.PostAsync([new PoCdnKeyedRequest { DocNo = doc.DocNo, RowVersion = doc.RowVersion }]);
        Assert.False(result.Succeeded, $"Scenario '{scenario}' should have refused backdated stock-returning CN.");
        Assert.Equal(before, await SnapshotAsync());
    }

    [Theory]
    [InlineData(8, -20)]
    [InlineData(12, 20)]
    public async Task Standard_cost_backdated_purchase_invoice_posts_and_rolls_back_before_later_issue(
        decimal invoiceUnitPrice, decimal expectedPpv)
    {
        var day1 = FixedToday.AddDays(-5);
        var day2 = FixedToday.AddDays(-4);
        var day5 = FixedToday;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-STD-PI", PoRelNo = 1, PoDate = day1,
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-STD-PI", PoRelNo = 1, Line = 1,
                ICode = "A100", IDesc = "Item A", OneTime = false, PoQty = 10m, PoPurQty = 10m,
                RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m, OverRecvQty = 0m, InvoicedQty = 0m,
                StdUom = "EA", PurchaseUom = "EA", PackSz = 1m, PoUnitPrice = 10m,
                Amount = 100m, NetAmount = 100m, CurCode = "MYR"
            });
            await db.SaveChangesAsync();
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var gr = new IvGoodsReceiptService(_factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(day5), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var grDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = day1, RefNo = "GR-STD-PI",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-STD-PI", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(grDraft.Succeeded, grDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([grDraft.BatchNo])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100").Select(b => b.Id).SingleAsync();

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
        var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = day5,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 4m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
        Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);

        var pi = new PoInvoiceService(_factory, tenant, access.Object, new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(day5), new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var piDraft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = day2, VendorCode = "SUP01", InvNo = "SUP-STD-PI",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 25m,
            Lines = [new PoInvoiceLineRequest { PoNo = "PO-STD-PI", PoRelNo = 1, PoLineNo = 1, ICode = "A100", IDesc = "Item A", Qty = 10m, UnitPrice = invoiceUnitPrice, SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR" }]
        });
        Assert.True(piDraft.Succeeded, piDraft.ErrorMessage);

        async Task<PoInvoiceKeyedRequest> PiKeyAsync()
        {
            var doc = (await pi.GetAsync(piDraft.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = doc.DocNo, RowVersion = doc.RowVersion };
        }

        for (var cycle = 0; cycle < 2; cycle++)
        {
            var post = await pi.PostAsync([await PiKeyAsync()]);
            Assert.True(post.Succeeded, post.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                Assert.Equal((6m, 60m), (state.OnHandBaseQty, state.InventoryValue));
                var activeAdj = await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentNo == piDraft.DocNo && a.ReversesAdjustmentId == null)
                    .OrderByDescending(a => a.Id).FirstAsync();
                Assert.Equal((0m, expectedPpv), (activeAdj.InventoryAdjustmentAmount, activeAdj.ConsumedVarianceAmount));
            }
            var rollback = await pi.RollbackAsync([await PiKeyAsync()]);
            Assert.True(rollback.Succeeded, rollback.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                Assert.Equal((6m, 60m), (state.OnHandBaseQty, state.InventoryValue));
            }
        }
    }

    [Fact]
    public Task Purchase_variance_can_roll_back_before_backdated_receipt_after_issue_rollback() =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 5.565217m, 122.434783m,
            invoiceUnitPrice: 11m, allowFullyCapitalizedVariance: true,
            rollbackInvoiceFirst: true, invoiceBeforeReceiptAfterIssue: true);

    [Theory]
    [InlineData("settlement")]
    [InlineData("adjustment")]
    [InlineData("invoice")]
    public Task Backdated_wac_misc_receipt_rejects_damaged_partial_purchase_variance(string damage) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m, invoiceUnitPrice: 11m,
            priorIssueQuantity: 16m, allowPartialVariance: true, damage: damage);

    [Theory]
    [InlineData(false, 11, 5.863353, 35.180119)]
    [InlineData(true, 11, 5.863353, 35.180119)]
    [InlineData(false, 9, 5.006210, 30.037262)]
    [InlineData(true, 9, 5.006210, 30.037262)]
    public Task Backdated_wac_misc_receipt_replays_partial_purchase_invoice_variance(
        bool invoiceFirst, decimal invoicePrice, decimal issueCost, decimal finalValue) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, issueCost, finalValue,
            invoiceUnitPrice: invoicePrice, priorIssueQuantity: 16m, allowPartialVariance: true,
            rollbackInvoiceFirst: invoiceFirst, invoiceBeforeReceiptAfterIssue: invoiceFirst);

    [Fact]
    public Task Backdated_wac_misc_receipt_rejects_damaged_purchase_replay_generation() =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 5.863353m, 35.180119m,
            invoiceUnitPrice: 11m, priorIssueQuantity: 16m, allowPartialVariance: true,
            damagePurchaseGeneration: true);

    [Fact]
    public Task Backdated_wac_lot_receipt_replays_partial_purchase_variance() =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 5.863353m, 35.180119m,
            invoiceUnitPrice: 11m, priorIssueQuantity: 16m, allowPartialVariance: true,
            rollbackInvoiceFirst: true, invoiceBeforeReceiptAfterIssue: true, lotControlled: true);

    [Theory]
    [InlineData(false, 11)]
    [InlineData(true, 11)]
    [InlineData(false, 9)]
    [InlineData(true, 9)]
    public Task Backdated_wac_receipt_replays_fully_consumed_purchase_variance(
        bool invoiceFirst, decimal invoicePrice) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: invoicePrice, priorIssueQuantity: 18m,
            rollbackInvoiceFirst: invoiceFirst, testZeroOriginalVariance: true);

    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public Task Fully_consumed_wac_invoice_reverses_its_zero_value_anchor(decimal invoicePrice) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: invoicePrice, priorIssueQuantity: 18m,
            testZeroOriginalVariance: true, testZeroInvoiceOnly: true);

    [Fact]
    public Task Backdated_wac_receipt_rejects_purchase_variance_without_original_stock_value() =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, priorIssueQuantity: 18m, testZeroOriginalVariance: true,
            testLegacyWithoutZeroAnchor: true);

    [Theory]
    [InlineData("settlement")]
    [InlineData("adjustment")]
    [InlineData("invoice")]
    [InlineData("invoice_order")]
    public Task Backdated_wac_misc_receipt_rejects_damaged_invoice_variance_evidence(string damage) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m, invoiceUnitPrice: 11m,
            allowFullyCapitalizedVariance: true, damage: damage);

    [Theory]
    [InlineData("settlement")]
    [InlineData("adjustment")]
    [InlineData("invoice")]
    public Task Backdated_wac_misc_receipt_rejects_damaged_purchase_evidence(string damage) =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m, damage: damage);

    [Fact]
    public Task Backdated_wac_misc_receipt_before_purchase_invoice_respects_qa_hold() =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 5.434783m, 119.565217m, testQaHold: true);

    [Fact]
    public Task Neutral_purchase_invoice_can_roll_back_before_backdated_receipt() =>
        ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 5.434783m, 119.565217m, rollbackInvoiceFirst: true);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_misc_receipt_before_neutral_purchase_invoice_is_atomic_and_avoids_busy_po()
    {
        var barrier = await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 5.434783m, 119.565217m,
            contentionBarrier: barrier, rollbackInvoiceFirst: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_misc_receipt_before_purchase_variance_is_atomic_and_avoids_busy_po()
    {
        var barrier = await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 5.565217m, 122.434783m,
            invoiceUnitPrice: 11m, contentionBarrier: barrier, rollbackInvoiceFirst: true,
            allowFullyCapitalizedVariance: true, testQaHold: true, invoiceBeforeReceiptAfterIssue: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_misc_receipt_replays_changed_purchase_variance_split_atomically()
    {
        var barrier = await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 5.863353m, 35.180119m,
            invoiceUnitPrice: 11m, priorIssueQuantity: 16m, allowPartialVariance: true,
            contentionBarrier: barrier, testQaHold: true, rollbackInvoiceFirst: true,
            invoiceBeforeReceiptAfterIssue: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_lot_receipt_replays_changed_purchase_variance_split()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 5.863353m, 35.180119m,
            invoiceUnitPrice: 11m, priorIssueQuantity: 16m, allowPartialVariance: true,
            testQaHold: true, rollbackInvoiceFirst: true, invoiceBeforeReceiptAfterIssue: true,
            lotControlled: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_receipt_replays_fully_consumed_purchase_variance()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, priorIssueQuantity: 18m,
            rollbackInvoiceFirst: true, testZeroOriginalVariance: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_wac_purchase_invoice_close_reopen_repost_reconciles()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await Period_close_reopen_backdated_purchase_invoice_reconciles_variance_and_rollback(StockCostMethods.MovingAverage, 12m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_standard_purchase_invoice_close_reopen_repost_reconciles()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await Period_close_reopen_backdated_purchase_invoice_reconciles_variance_and_rollback(StockCostMethods.Standard, 12m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_fifo_purchase_invoice_close_reopen_repost_reconciles()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await Period_close_reopen_backdated_purchase_invoice_reconciles_variance_and_rollback(StockCostMethods.Fifo, 12m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_consumed_invoice_posts_and_rolls_back_with_later_issue()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, true, 11m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_invoice_reprices_later_issue_and_rolls_back()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, expectIssueReplay: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_invoice_rolls_back_after_later_issue()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, expectIssueReplay: true, rollbackIssueFirst: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_invoice_posted_before_later_issue_reprices_issue_on_rollback()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, postInvoiceBeforeIssue: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_invoice_reprices_two_later_issues_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, twoLaterIssues: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_invoice_before_two_issues_reprices_rollback_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, postInvoiceBeforeIssue: true, twoLaterIssues: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_invoice_reprices_ten_issues_atomically()
    {
        var counter = new ReplayReadCounter();
        await PreparePurchaseReplaySqlFixtureAsync(counter);
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, tenLaterIssues: true, readCounter: counter);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_concurrent_backdated_invoice_with_ten_issues_posts_once()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, tenLaterIssues: true, concurrentIssuePost: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_invoice_replays_one_hundred_issues_and_rejects_more()
    {
        var counter = new ReplayReadCounter();
        await PreparePurchaseReplaySqlFixtureAsync(counter);
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, hundredIssueBoundary: true, readCounter: counter);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_invoice_reprices_issues_around_later_receipt_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterReceipt: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_invoice_rolls_back_after_later_receipt()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterReceipt: true, receiptFirstRollback: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_invoice_reprices_issues_around_later_goods_receipt_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterGoodsReceipt: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_invoice_rolls_back_after_later_goods_receipt()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterGoodsReceipt: true, receiptFirstRollback: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_invoice_reprices_later_goods_on_same_order_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterGoodsReceipt: true, sameGoodsOrder: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_same_order_goods_receipt_rolls_back_before_invoice_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 11m, mixedLaterGoodsReceipt: true,
            sameGoodsOrder: true, receiptFirstRollback: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_invoice_reprices_depleted_later_issue()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseHistoricalConsumedInvoiceAsync(true, false, 9m, expectIssueReplay: true, fullDepletion: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_purchase_invoice_variance_rejects_later_active_issue()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedInvoicePosting: true);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_purchase_credit_note_post_rejects_later_issue_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "post");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_backdated_purchase_credit_note_rollback_rejects_later_issue_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "rollback");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_purchase_cdn_post_rejects_unreplayed_later_issue()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-post");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_purchase_cdn_rollback_rejects_unreplayed_later_issue()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-rollback");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_purchase_cdn_replays_later_issue_and_repeats_rollback()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_partly_consumed_purchase_note_replays_later_issue()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay",
            cdnReplayCase: "partial-before-full-after");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_issue_rollback_reprices_partly_consumed_purchase_note()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay",
            cdnReplayCase: "canceled-later-partial");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_purchase_cdn_replays_multiple_later_issues_and_repeats_rollback()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay", cdnReplayCase: "multiple");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_purchase_cdn_and_issues_replay_after_a_canceled_issue()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay", cdnReplayCase: "canceled-rollback");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_purchase_cdn_and_issue_rollback_share_business_date()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay", cdnReplayCase: "canceled-sameday");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_issue_rollback_replays_later_same_day_credit_note()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay", cdnReplayCase: "canceled-later-note");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_issue_rollback_replays_credit_note_on_later_open_period_day()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay", cdnReplayCase: "canceled-later-nextday");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_issue_rollback_rejects_fully_consumed_later_note()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMiscReceiptBeforeInvoicedGoodsAsync(10m, 0m, 0m,
            invoiceUnitPrice: 11m, testBackdatedCreditNote: "cdn-replay", cdnReplayCase: "canceled-later-consumed-disabled");
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_current_day_zero_count_anchors_once_and_rolls_back_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await EnsureActiveStockLedgerAsync();
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var opening = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1), RefNo = "COUNT-OPENING",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 100m,
                UnitPrice = 2m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(opening.Succeeded, opening.ErrorMessage);
        var opened = await receipt.PostAsync([opening.BatchNo]);
        Assert.True(opened.Succeeded, opened.ErrorMessage);

        var count = InventoryLedgerTestFixture.CreateStockCount(_factory, FixedToday,
            enableBackdatedReplay: true);
        var saved = await count.SaveAsync(new IvStockCountSaveRequest
        {
            CountDate = FixedToday, WHCode = "MAIN", IncludeZeroQty = true
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.True((await count.GenerateAsync(saved.Id, discardCounts: false)).Succeeded);
        var document = await count.GetAsync(saved.CountNo!);
        var line = Assert.Single(document.Document!.Lines);
        Assert.True((await count.SaveCountsAsync(saved.Id,
            [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = 100m }], null)).Succeeded);

        async Task<(decimal Qty, decimal Value, decimal Balance, int Roots, int Facts, int Generations, int Bases, string Status)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            return (state.OnHandBaseQty, state.InventoryValue, (await db.IvBalLocs.SingleAsync()).StdQty,
                await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.StockCountReplayGenerations.CountAsync(), await db.StockCountCostBases.CountAsync(),
                (await db.IvStockCountHdrs.SingleAsync(h => h.Id == saved.Id)).Status);
        }
        var before = await SnapshotAsync();
        const string constraint = "TestRejectCurrentDayCountGeneration";
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockCountReplayGeneration] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SignedAdjustmentQty] <> 0)");
        try
        {
            IvStockCountOperationResult? result = null;
            var exception = await Record.ExceptionAsync(async () => { result = await count.PostAsync(saved.Id); });
            Assert.True(exception is not null || result is { Succeeded: false },
                "An injected database failure must prevent the count from posting.");
        }
        finally
        {
            await using var db = await _factory.CreateDbContextAsync();
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockCountReplayGeneration] DROP CONSTRAINT [{constraint}]");
        }
        Assert.Equal(before, await SnapshotAsync());
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.OpenConnectionAsync();
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }
        var attempts = await Task.WhenAll(count.PostAsync(saved.Id), count.PostAsync(saved.Id))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(attempts, x => x.Succeeded);
        Assert.Single(attempts, x => !x.Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var root = await db.StockPostings.SingleAsync(p => p.SourceDocumentType == "IV_STOCK_COUNT"
                && p.SourceDocumentId == saved.Id.ToString() && p.PostingRole == "PRIMARY");
            Assert.NotNull(root.SealedAtUtc);
            Assert.Equal(StockReplayEventKey.CountEndOfDay(FixedToday), root.EffectiveAt);
            var generation = await db.StockCountReplayGenerations.SingleAsync();
            Assert.Equal(root.Id, generation.AnchorPostingId);
            Assert.Equal(0m, generation.SignedAdjustmentQty);
            Assert.Null(generation.AdjustmentHistoryId);
            Assert.Equal(100m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(200m, (await db.StockCostStates.SingleAsync()).InventoryValue);
        }
        var rolled = await count.RollbackAsync(saved.Id, "recount");
        Assert.True(rolled.Succeeded, rolled.ErrorMessage);
        var reposted = await count.PostAsync(saved.Id);
        Assert.True(reposted.Succeeded, reposted.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var active = (await StockCountGenerationResolver.ResolveActiveAsync(db, "DEMO", "HQ", [line.Id]))[line.Id];
            Assert.False(active.IsRemoval);
            Assert.Equal(100m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(200m, (await db.StockCostStates.SingleAsync()).InventoryValue);
        }
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public Task SqlServer_issue_before_zero_count_posts_and_rolls_back_atomically() =>
        ExerciseIssueBeforeCountSqlAsync(100m, 10m);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public Task SqlServer_issue_before_variance_count_posts_and_rolls_back_atomically() =>
        ExerciseIssueBeforeCountSqlAsync(90m, 20m);

    private async Task ExerciseIssueBeforeCountSqlAsync(decimal countedQty, decimal issueQty)
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await EnsureActiveStockLedgerAsync();
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var opening = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1), RefNo = "COUNT-ISSUE-OPENING",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 100m,
                UnitPrice = 2m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(opening.Succeeded, opening.ErrorMessage);
        var opened = await receipt.PostAsync([opening.BatchNo]);
        Assert.True(opened.Succeeded, opened.ErrorMessage);
        var count = InventoryLedgerTestFixture.CreateStockCount(_factory, FixedToday, enableBackdatedReplay: true);
        var saved = await count.SaveAsync(new IvStockCountSaveRequest
        {
            CountDate = FixedToday, WHCode = "MAIN", IncludeZeroQty = true
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.True((await count.GenerateAsync(saved.Id, discardCounts: false)).Succeeded);
        var line = Assert.Single((await count.GetAsync(saved.CountNo!)).Document!.Lines);
        Assert.True((await count.SaveCountsAsync(saved.Id,
            [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = countedQty }], null)).Succeeded);
        var counted = await count.PostAsync(saved.Id);
        Assert.True(counted.Succeeded, counted.ErrorMessage);
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, FixedToday, enableBackdatedReplay: true);
        var draft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1).AddHours(12),
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = line.BalLocId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = issueQty, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 2m
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        async Task<(decimal Qty, decimal Value, decimal Balance, int Roots, int Histories, int Facts, int Generations, string Status)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            return (state.OnHandBaseQty, state.InventoryValue, (await db.IvBalLocs.SingleAsync()).StdQty,
                await db.StockPostings.CountAsync(), await db.IvTrxHistories.CountAsync(),
                await db.StockValuationFacts.CountAsync(), await db.StockCountReplayGenerations.CountAsync(),
                (await db.IvTrxBatches.SingleAsync(b => b.BatchNo == draft.BatchNo)).BatchStatus);
        }
        async Task AssertCountAsync(decimal adjustment)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var active = (await StockCountGenerationResolver.ResolveActiveAsync(db, "DEMO", "HQ", [line.Id]))[line.Id];
            Assert.Equal(adjustment, active.SignedAdjustmentQty);
            Assert.Equal(countedQty, (await db.IvStockCountLines.SingleAsync(l => l.Id == line.Id)).PhysicalQty);
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((countedQty, countedQty * 2m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(countedQty, (await db.IvBalLocs.SingleAsync()).StdQty);
        }
        async Task AssertBusyAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            await using (var holding = await _factory.CreateDbContextAsync())
            await using (var transaction = await holding.Database.BeginTransactionAsync())
            {
                var rows = await holding.IvStockCountHdrs.FromSqlInterpolated($@"SELECT * FROM dbo.IvStockCountHdr WITH (UPDLOCK, HOLDLOCK) WHERE ID = {saved.Id}").AsNoTracking().ToArrayAsync();
                Assert.Single(rows);
                var blocked = await (rollback ? issue.RollbackAsync([draft.BatchNo]) : issue.PostAsync([draft.BatchNo]))
                    .WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(blocked.Succeeded);
                Assert.Contains("busy", blocked.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await transaction.RollbackAsync();
            }
            Assert.Equal(before, await SnapshotAsync());
        }
        async Task AssertFailureAtomicAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            const string constraint = "TestRejectIssueCountCorrection";
            var oldAdjustment = countedQty - 100m;
            var rejectedQty = rollback ? oldAdjustment : oldAdjustment + issueQty;
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockCountReplayGeneration] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SignedAdjustmentQty] <> {rejectedQty})");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = rollback ? await issue.RollbackAsync([draft.BatchNo]) : await issue.PostAsync([draft.BatchNo]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "The injected count correction failure must abort the transaction.");
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockCountReplayGeneration] DROP CONSTRAINT [{constraint}]");
            }
            Assert.Equal(before, await SnapshotAsync());
            await using var check = await _factory.CreateDbContextAsync();
            await check.Database.OpenConnectionAsync();
            await using var command = check.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }

        await AssertBusyAsync(rollback: false);
        await AssertFailureAtomicAsync(rollback: false);
        var posts = await Task.WhenAll(issue.PostAsync([draft.BatchNo]), issue.PostAsync([draft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, x => x.Succeeded);
        Assert.Single(posts, x => !x.Succeeded);
        await AssertCountAsync(countedQty - 100m + issueQty);
        await AssertBusyAsync(rollback: true);
        await AssertFailureAtomicAsync(rollback: true);
        var rollbacks = await Task.WhenAll(issue.RollbackAsync([draft.BatchNo]), issue.RollbackAsync([draft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, x => x.Succeeded);
        Assert.Single(rollbacks, x => !x.Succeeded);
        await AssertCountAsync(countedQty - 100m);
        var repost = await issue.PostAsync([draft.BatchNo]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        var rerollback = await issue.RollbackAsync([draft.BatchNo]);
        Assert.True(rerollback.Succeeded, rerollback.ErrorMessage);
        await AssertCountAsync(countedQty - 100m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public Task SqlServer_receipt_before_variance_count_posts_and_rolls_back_atomically() =>
        ExerciseReceiptBeforeCountSqlAsync(110m, 20m);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public Task SqlServer_cost_changing_receipt_before_count_posts_and_rolls_back_atomically() =>
        ExerciseReceiptBeforeCountSqlAsync(110m, 20m, 3m, 238.333330m);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public Task SqlServer_receipt_before_count_reprices_later_issue_atomically() =>
        ExerciseReceiptBeforeCountSqlAsync(110m, 10m, 3m, 209.090910m,
            laterIssue: true, postIssueCost: 20.909090m);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_goods_receipt_before_count_reprices_later_issue_and_po_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await EnsureActiveStockLedgerAsync();
        var openingReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var opening = await openingReceipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-2), RefNo = "COUNT-GR-OPENING",
            Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN",
                ToLocation = "BIN1", Quantity = 100m, UnitPrice = 2m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ" }]
        });
        Assert.True(opening.Succeeded, opening.ErrorMessage);
        var opened = await openingReceipt.PostAsync([opening.BatchNo]);
        Assert.True(opened.Succeeded, opened.ErrorMessage);

        var count = InventoryLedgerTestFixture.CreateStockCount(_factory, FixedToday, enableBackdatedReplay: true);
        var savedCount = await count.SaveAsync(new IvStockCountSaveRequest
        {
            CountDate = FixedToday, WHCode = "MAIN", IncludeZeroQty = true
        });
        Assert.True(savedCount.Succeeded, savedCount.ErrorMessage);
        Assert.True((await count.GenerateAsync(savedCount.Id, discardCounts: false)).Succeeded);
        var line = Assert.Single((await count.GetAsync(savedCount.CountNo!)).Document!.Lines);
        Assert.True((await count.SaveCountsAsync(savedCount.Id,
            [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = 110m }], null)).Succeeded);
        var counted = await count.PostAsync(savedCount.Id);
        Assert.True(counted.Succeeded, counted.ErrorMessage);

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, FixedToday.AddDays(1));
        var issueDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday.AddDays(1),
            Lines = [new IvMiscIssueLineRequest { FromBalLocId = line.BalLocId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1", Quantity = 10m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 2m }]
        });
        Assert.True(issueDraft.Succeeded, issueDraft.ErrorMessage);
        var issuePost = await issue.PostAsync([issueDraft.BatchNo]);
        Assert.True(issuePost.Succeeded, issuePost.ErrorMessage);

        var po = await CreatePoAsync(qty: 50m, unitPrice: 3m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync(x => x.PoNo == po.PoNo && x.PoRelNo == po.PoRelNo)).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var goods = CreateGrSut(withLedger: true, postingToday: FixedToday.AddDays(1), enableBackdatedReplay: true);
        var request = GrRequest(po, recvQty: 10m);
        request.TrxDate = FixedToday.AddDays(-1);
        var draft = await goods.SaveNewAsync(request);
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        async Task AssertStateAsync(decimal expectedValue, decimal expectedIssueCost, decimal expectedCountAdjustment, decimal expectedRecvQty)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((100m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(100m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(expectedRecvQty, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty);
            var active = (await StockCountGenerationResolver.ResolveActiveAsync(db, "DEMO", "HQ", [line.Id]))[line.Id];
            Assert.Equal(expectedCountAdjustment, active.SignedAdjustmentQty);
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
            Assert.Equal(expectedIssueCost, facts[history.Id].Sum(f => f.CostAmount));
        }

        async Task AssertSealFailureAtomicAsync(bool rollback)
        {
            async Task<(int Roots, int Facts, int Generations, decimal Qty, decimal Value, decimal RecvQty, string Status)> SnapshotAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                    await db.StockCountReplayGenerations.CountAsync(), state.OnHandBaseQty, state.InventoryValue,
                    (await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty,
                    (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == draft.BatchNo)).BatchStatus);
            }
            var before = await SnapshotAsync();
            const string constraint = "TestRejectGoodsReceiptSeal";
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'GR' OR [SealedAtUtc] IS NULL)");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = rollback ? await goods.RollbackAsync([draft.BatchNo]) : await goods.PostAsync([draft.BatchNo]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "An injected seal failure must abort the whole GR replay.");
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

        await AssertSealFailureAtomicAsync(rollback: false);
        var posts = await Task.WhenAll(goods.PostAsync([draft.BatchNo]), goods.PostAsync([draft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, x => x.Succeeded);
        Assert.Single(posts, x => !x.Succeeded);
        await AssertStateAsync(209.090910m, 20.909090m, 0m, 10m);
        await AssertSealFailureAtomicAsync(rollback: true);
        var rollbacks = await Task.WhenAll(goods.RollbackAsync([draft.BatchNo]), goods.RollbackAsync([draft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, x => x.Succeeded);
        Assert.Single(rollbacks, x => !x.Succeeded);
        await AssertStateAsync(200m, 20m, 10m, 0m);
        var repost = await goods.PostAsync([draft.BatchNo]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        var rerollback = await goods.RollbackAsync([draft.BatchNo]);
        Assert.True(rerollback.Succeeded, rerollback.ErrorMessage);
        await AssertStateAsync(200m, 20m, 10m, 0m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_standard_goods_receipt_before_count_replays_later_issue_and_po_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var policy = await db.StockCostPolicyRevisions.SingleAsync();
            policy.CostMethod = StockCostMethods.Standard;
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 2m);
        }
        var openingReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var opening = await openingReceipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-2), RefNo = "STD-COUNT-GR-OPENING",
            Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN",
                ToLocation = "BIN1", Quantity = 100m, UnitPrice = 2m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ" }]
        });
        Assert.True(opening.Succeeded, opening.ErrorMessage);
        Assert.True((await openingReceipt.PostAsync([opening.BatchNo])).Succeeded);

        var count = InventoryLedgerTestFixture.CreateStockCount(_factory, FixedToday, enableBackdatedReplay: true);
        var savedCount = await count.SaveAsync(new IvStockCountSaveRequest
        {
            CountDate = FixedToday, WHCode = "MAIN", IncludeZeroQty = true
        });
        Assert.True(savedCount.Succeeded, savedCount.ErrorMessage);
        Assert.True((await count.GenerateAsync(savedCount.Id, discardCounts: false)).Succeeded);
        var line = Assert.Single((await count.GetAsync(savedCount.CountNo!)).Document!.Lines);
        Assert.True((await count.SaveCountsAsync(savedCount.Id,
            [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = 110m }], null)).Succeeded);
        Assert.True((await count.PostAsync(savedCount.Id)).Succeeded);

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, FixedToday.AddDays(1));
        var issueDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday.AddDays(1),
            Lines = [new IvMiscIssueLineRequest { FromBalLocId = line.BalLocId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1", Quantity = 10m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 2m }]
        });
        Assert.True(issueDraft.Succeeded, issueDraft.ErrorMessage);
        Assert.True((await issue.PostAsync([issueDraft.BatchNo])).Succeeded);

        var po = await CreatePoAsync(qty: 50m, unitPrice: 4m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync(x => x.PoNo == po.PoNo && x.PoRelNo == po.PoRelNo)).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var goods = CreateGrSut(withLedger: true, postingToday: FixedToday.AddDays(1), enableBackdatedReplay: true);
        var request = GrRequest(po, recvQty: 15m);
        request.TrxDate = FixedToday.AddDays(-1);
        var draft = await goods.SaveNewAsync(request);
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        async Task AssertStateAsync(decimal expectedValue, decimal expectedIssueCost, decimal expectedCountAdjustment, decimal expectedRecvQty)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((100m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(100m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(expectedRecvQty, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty);
            var active = (await StockCountGenerationResolver.ResolveActiveAsync(db, "DEMO", "HQ", [line.Id]))[line.Id];
            Assert.Equal(expectedCountAdjustment, active.SignedAdjustmentQty);
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
            Assert.Equal(expectedIssueCost, facts[history.Id].Sum(f => f.CostAmount));
        }

        async Task AssertSealFailureAtomicAsync(bool rollback)
        {
            async Task<(int Roots, int Facts, int Generations, decimal Qty, decimal Value, decimal RecvQty, string Status)> SnapshotAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                    await db.StockCountReplayGenerations.CountAsync(), state.OnHandBaseQty, state.InventoryValue,
                    (await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty,
                    (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == draft.BatchNo)).BatchStatus);
            }
            var before = await SnapshotAsync();
            const string constraint = "TestRejectStdGrCountSeal";
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'GR' OR [SealedAtUtc] IS NULL)");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = rollback ? await goods.RollbackAsync([draft.BatchNo]) : await goods.PostAsync([draft.BatchNo]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "An injected seal failure must abort the whole Standard GR count replay.");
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

        await AssertSealFailureAtomicAsync(rollback: false);
        var posts = await Task.WhenAll(goods.PostAsync([draft.BatchNo]), goods.PostAsync([draft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, x => x.Succeeded);
        Assert.Single(posts, x => !x.Succeeded);
        await AssertStateAsync(200m, 20m, -5m, 15m);
        await AssertSealFailureAtomicAsync(rollback: true);
        var rollbacks = await Task.WhenAll(goods.RollbackAsync([draft.BatchNo]), goods.RollbackAsync([draft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, x => x.Succeeded);
        Assert.Single(rollbacks, x => !x.Succeeded);
        await AssertStateAsync(200m, 20m, 10m, 0m);
        Assert.True((await goods.PostAsync([draft.BatchNo])).Succeeded);
        Assert.True((await goods.RollbackAsync([draft.BatchNo])).Succeeded);
        await AssertStateAsync(200m, 20m, 10m, 0m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_fifo_goods_receipt_before_count_reprices_later_issue_and_po_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var policy = await db.StockCostPolicyRevisions.SingleAsync();
            policy.CostMethod = StockCostMethods.Fifo;
            await db.SaveChangesAsync();
        }
        var openingReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var open1 = await openingReceipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-3), RefNo = "FIFO-COUNT-GR-OPEN1",
            Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN",
                ToLocation = "BIN1", Quantity = 50m, UnitPrice = 2m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ" }]
        });
        Assert.True(open1.Succeeded, open1.ErrorMessage);
        Assert.True((await openingReceipt.PostAsync([open1.BatchNo])).Succeeded);
        var open2 = await openingReceipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-2), RefNo = "FIFO-COUNT-GR-OPEN2",
            Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN",
                ToLocation = "BIN1", Quantity = 50m, UnitPrice = 3m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ" }]
        });
        Assert.True(open2.Succeeded, open2.ErrorMessage);
        Assert.True((await openingReceipt.PostAsync([open2.BatchNo])).Succeeded);

        var count = InventoryLedgerTestFixture.CreateStockCount(_factory, FixedToday, enableBackdatedReplay: true);
        var savedCount = await count.SaveAsync(new IvStockCountSaveRequest
        {
            CountDate = FixedToday, WHCode = "MAIN", IncludeZeroQty = true
        });
        Assert.True(savedCount.Succeeded, savedCount.ErrorMessage);
        Assert.True((await count.GenerateAsync(savedCount.Id, discardCounts: false)).Succeeded);
        var line = Assert.Single((await count.GetAsync(savedCount.CountNo!)).Document!.Lines);
        Assert.True((await count.SaveCountsAsync(savedCount.Id,
            [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = 110m }], null)).Succeeded);
        Assert.True((await count.PostAsync(savedCount.Id)).Succeeded);

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, FixedToday.AddDays(1));
        var issueDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday.AddDays(1),
            Lines = [new IvMiscIssueLineRequest { FromBalLocId = line.BalLocId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1", Quantity = 60m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 2m }]
        });
        Assert.True(issueDraft.Succeeded, issueDraft.ErrorMessage);
        Assert.True((await issue.PostAsync([issueDraft.BatchNo])).Succeeded);

        var po = await CreatePoAsync(qty: 50m, unitPrice: 4m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync(x => x.PoNo == po.PoNo && x.PoRelNo == po.PoRelNo)).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var goods = CreateGrSut(withLedger: true, postingToday: FixedToday.AddDays(1), enableBackdatedReplay: true);
        var request = GrRequest(po, recvQty: 25m);
        request.TrxDate = FixedToday.AddDays(-1);
        var draft = await goods.SaveNewAsync(request);
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        async Task AssertStateAsync(decimal expectedValue, decimal expectedIssueCost, decimal expectedCountAdjustment, decimal expectedRecvQty)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((50m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(50m, (await db.IvBalLocs.SingleAsync()).StdQty);
            var layers = await db.StockFifoLayers.ToListAsync();
            Assert.Equal(50m, StockLedgerPrecision.Quantity(layers.Sum(l => l.RemainingQty)));
            Assert.Equal(expectedValue, StockLedgerPrecision.Money(layers.Sum(l => l.RemainingValue)));
            Assert.Equal(expectedRecvQty, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty);
            var active = (await StockCountGenerationResolver.ResolveActiveAsync(db, "DEMO", "HQ", [line.Id]))[line.Id];
            Assert.Equal(expectedCountAdjustment, active.SignedAdjustmentQty);
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
            Assert.Equal(expectedIssueCost, StockLedgerPrecision.Money(facts[history.Id].Sum(f => f.CostAmount)));
        }

        async Task AssertSealFailureAtomicAsync(bool rollback)
        {
            async Task<(int Roots, int Facts, int Generations, decimal Qty, decimal Value, decimal RecvQty, string Status)> SnapshotAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                    await db.StockCountReplayGenerations.CountAsync(), state.OnHandBaseQty, state.InventoryValue,
                    (await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty,
                    (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == draft.BatchNo)).BatchStatus);
            }
            var before = await SnapshotAsync();
            const string constraint = "TestRejectFifoGrCountSeal";
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'GR' OR [SealedAtUtc] IS NULL)");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = rollback ? await goods.RollbackAsync([draft.BatchNo]) : await goods.PostAsync([draft.BatchNo]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "An injected seal failure must abort the whole FIFO GR count replay.");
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

        await AssertSealFailureAtomicAsync(rollback: false);
        var posts = await Task.WhenAll(goods.PostAsync([draft.BatchNo]), goods.PostAsync([draft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, x => x.Succeeded);
        Assert.Single(posts, x => !x.Succeeded);
        await AssertStateAsync(175m, 145m, -15m, 25m);
        await AssertSealFailureAtomicAsync(rollback: true);
        var rollbacks = await Task.WhenAll(goods.RollbackAsync([draft.BatchNo]), goods.RollbackAsync([draft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, x => x.Succeeded);
        Assert.Single(rollbacks, x => !x.Succeeded);
        await AssertStateAsync(145m, 130m, 10m, 0m);
        Assert.True((await goods.PostAsync([draft.BatchNo])).Succeeded);
        Assert.True((await goods.RollbackAsync([draft.BatchNo])).Succeeded);
        await AssertStateAsync(145m, 130m, 10m, 0m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, "SqlServer")]
    public async Task SqlServer_fifo_issue_before_count_reprices_later_issue_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var policy = await db.StockCostPolicyRevisions.SingleAsync();
            policy.CostMethod = StockCostMethods.Fifo;
            await db.SaveChangesAsync();
        }
        var openingReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var open1 = await openingReceipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-3), RefNo = "FIFO-ISS-CNT-OPEN1",
            Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN",
                ToLocation = "BIN1", Quantity = 50m, UnitPrice = 2m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ" }]
        });
        Assert.True(open1.Succeeded, open1.ErrorMessage);
        Assert.True((await openingReceipt.PostAsync([open1.BatchNo])).Succeeded);
        var open2 = await openingReceipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-2), RefNo = "FIFO-ISS-CNT-OPEN2",
            Lines = [new IvMiscReceiptLineRequest { ICode = "A100", ToWarehouse = "MAIN",
                ToLocation = "BIN1", Quantity = 50m, UnitPrice = 3m, PriceConfirmed = true,
                Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ" }]
        });
        Assert.True(open2.Succeeded, open2.ErrorMessage);
        Assert.True((await openingReceipt.PostAsync([open2.BatchNo])).Succeeded);

        var count = InventoryLedgerTestFixture.CreateStockCount(_factory, FixedToday, enableBackdatedReplay: true);
        var savedCount = await count.SaveAsync(new IvStockCountSaveRequest
        {
            CountDate = FixedToday, WHCode = "MAIN", IncludeZeroQty = true
        });
        Assert.True(savedCount.Succeeded, savedCount.ErrorMessage);
        Assert.True((await count.GenerateAsync(savedCount.Id, discardCounts: false)).Succeeded);
        var line = Assert.Single((await count.GetAsync(savedCount.CountNo!)).Document!.Lines);
        Assert.True((await count.SaveCountsAsync(savedCount.Id,
            [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = 90m }], null)).Succeeded);
        Assert.True((await count.PostAsync(savedCount.Id)).Succeeded);

        var issueSvc = InventoryLedgerTestFixture.CreateMiscIssue(_factory, FixedToday.AddDays(1), enableBackdatedReplay: true);
        var laterDraft = await issueSvc.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday.AddDays(1),
            Lines = [new IvMiscIssueLineRequest { FromBalLocId = line.BalLocId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1", Quantity = 45m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 2m }]
        });
        Assert.True(laterDraft.Succeeded, laterDraft.ErrorMessage);
        Assert.True((await issueSvc.PostAsync([laterDraft.BatchNo])).Succeeded);

        var earlierDraft = await issueSvc.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1),
            Lines = [new IvMiscIssueLineRequest { FromBalLocId = line.BalLocId, ICode = "A100",
                FrWarehouse = "MAIN", FrLocation = "BIN1", Quantity = 20m, Uom = "EA",
                IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 2m }]
        });
        Assert.True(earlierDraft.Succeeded, earlierDraft.ErrorMessage);

        async Task AssertStateAsync(decimal expectedValue, decimal expectedLaterIssueCost, decimal expectedCountAdjustment)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((45m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(45m, (await db.IvBalLocs.SingleAsync()).StdQty);
            var layers = await db.StockFifoLayers.ToListAsync();
            Assert.Equal(45m, StockLedgerPrecision.Quantity(layers.Sum(l => l.RemainingQty)));
            Assert.Equal(expectedValue, StockLedgerPrecision.Money(layers.Sum(l => l.RemainingValue)));
            var active = (await StockCountGenerationResolver.ResolveActiveAsync(db, "DEMO", "HQ", [line.Id]))[line.Id];
            Assert.Equal(expectedCountAdjustment, active.SignedAdjustmentQty);
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == laterDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
            Assert.Equal(expectedLaterIssueCost, StockLedgerPrecision.Money(facts[history.Id].Sum(f => f.CostAmount)));
        }

        async Task AssertSealFailureAtomicAsync(bool rollback)
        {
            async Task<(int Roots, int Facts, int Generations, decimal Qty, decimal Value, string Status)> SnapshotAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                    await db.StockCountReplayGenerations.CountAsync(), state.OnHandBaseQty, state.InventoryValue,
                    (await db.IvTrxBatches.SingleAsync(b => b.BatchNo == earlierDraft.BatchNo)).BatchStatus);
            }
            var before = await SnapshotAsync();
            const string constraint = "TestRejectFifoMiCountSeal";
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'MI' OR [SealedAtUtc] IS NULL)");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = rollback ? await issueSvc.RollbackAsync([earlierDraft.BatchNo]) : await issueSvc.PostAsync([earlierDraft.BatchNo]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "An injected seal failure must abort the whole FIFO MI count replay.");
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

        await AssertSealFailureAtomicAsync(rollback: false);
        var posts = await Task.WhenAll(issueSvc.PostAsync([earlierDraft.BatchNo]), issueSvc.PostAsync([earlierDraft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, x => x.Succeeded);
        Assert.Single(posts, x => !x.Succeeded);
        await AssertStateAsync(131.25m, 105m, 10m);
        await AssertSealFailureAtomicAsync(rollback: true);
        var rollbacks = await Task.WhenAll(issueSvc.RollbackAsync([earlierDraft.BatchNo]), issueSvc.RollbackAsync([earlierDraft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, x => x.Succeeded);
        Assert.Single(rollbacks, x => !x.Succeeded);
        await AssertStateAsync(135m, 95m, -10m);
        Assert.True((await issueSvc.PostAsync([earlierDraft.BatchNo])).Succeeded);
        Assert.True((await issueSvc.RollbackAsync([earlierDraft.BatchNo])).Succeeded);
        await AssertStateAsync(135m, 95m, -10m);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_stock_returning_purchase_credit_note_replays_later_issue_atomically() =>
        ExerciseSqlServerStockReturningPurchaseCreditNoteAsync(StockCostMethods.Fifo, 220m, 80m, 160m, 100m);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_wac_stock_returning_purchase_credit_note_replays_later_issue_atomically() =>
        ExerciseSqlServerStockReturningPurchaseCreditNoteAsync(StockCostMethods.MovingAverage, 180m, 120m, 130m, 130m);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_standard_stock_returning_purchase_credit_note_replays_later_issue_atomically() =>
        ExerciseSqlServerStockReturningPurchaseCreditNoteAsync(StockCostMethods.Standard, 120m, 80m, 80m, 80m);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_fifo_chronological_purchase_credit_stock_return_updates_po_atomically() =>
        ExerciseSqlServerStockReturningPurchaseCreditNoteAsync(StockCostMethods.Fifo, 220m, 80m, 160m, 80m, chronological: true);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_wac_chronological_purchase_credit_stock_return_updates_po_atomically() =>
        ExerciseSqlServerStockReturningPurchaseCreditNoteAsync(StockCostMethods.MovingAverage, 180m, 120m, 120m, 120m, chronological: true);

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public Task SqlServer_standard_chronological_purchase_credit_stock_return_updates_po_atomically() =>
        ExerciseSqlServerStockReturningPurchaseCreditNoteAsync(StockCostMethods.Standard, 120m, 80m, 80m, 80m, chronological: true);

    private async Task ExerciseSqlServerStockReturningPurchaseCreditNoteAsync(
        string costMethod, decimal baselineValue, decimal baselineIssueCost,
        decimal postedValue, decimal postedIssueCost, bool chronological = false)
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await EnsureActiveStockLedgerAsync();
        var day1 = FixedToday.AddDays(-5);
        var day2 = FixedToday.AddDays(-4);
        var day3 = FixedToday.AddDays(-3);
        var day4 = FixedToday.AddDays(-2);
        var day5 = FixedToday;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var policy = await db.StockCostPolicyRevisions.SingleAsync();
            policy.CostMethod = costMethod;
            if (costMethod == StockCostMethods.Standard)
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 10m);
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-RET-SQL", PoRelNo = 1, PoDate = day1,
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-RET-SQL", PoRelNo = 1, Line = 1,
                ICode = "A100", IDesc = "Item A", OneTime = false, PoQty = 10m, PoPurQty = 10m,
                RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m, OverRecvQty = 0m, InvoicedQty = 0m,
                StdUom = "EA", PurchaseUom = "EA", PackSz = 1m, PoUnitPrice = 10m,
                Amount = 100m, NetAmount = 100m, CurCode = "MYR"
            });
            await db.SaveChangesAsync();
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var gr = new IvGoodsReceiptService(_factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(day5), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var grDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = day1, RefNo = "GR-RET-SQL",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-RET-SQL", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(grDraft.Succeeded, grDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([grDraft.BatchNo])).Succeeded);

        var pi = new PoInvoiceService(_factory, tenant, access.Object, new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(day5), new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());
        var piDraft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = day2, VendorCode = "SUP01", InvNo = "SUP-PI-RETSQL",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest { PoNo = "PO-RET-SQL", PoRelNo = 1, PoLineNo = 1, ICode = "A100", IDesc = "Item A", Qty = 10m, UnitPrice = 10m, SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR" }]
        });
        Assert.True(piDraft.Succeeded, piDraft.ErrorMessage);
        var piDoc = (await pi.GetAsync(piDraft.DocNo!)).Document!;
        Assert.True((await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = piDoc.DocNo, RowVersion = piDoc.RowVersion }])).Succeeded);

        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, day5, enableBackdatedReplay: true);
        var mrDraft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = day4, RefNo = "MR-RET-SQL",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 10m,
                UnitPrice = 20m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(mrDraft.Succeeded, mrDraft.ErrorMessage);
        Assert.True((await mr.PostAsync([mrDraft.BatchNo])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100").Select(b => b.Id).SingleAsync();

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

        var missingInventoryLedger = new Mock<IIvInventoryPostingService>();
        missingInventoryLedger.Setup(p => p.PrepareStockReturnCdnReplayInTransactionAsync(
                It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((default(StockReturnCdnReplayPlan?), default(DateTime?), default(string?)));
        missingInventoryLedger.Setup(p => p.BeginPostingInTransactionAsync(
                It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockPostingBeginResult(false, false, null, null));
        PoCdnService CreateCdnService(string? missing = null) => new(_factory, tenant, access.Object, new FakePoCdnDocumentNumberingService(),
            new RunningNumberService(), new FixedCurrentDateService(day5), new PoCdnRepository(),
            new PoInvoiceRepository(), new IvStockPostingRepository(), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), missing == "inventory" ? missingInventoryLedger.Object : posting, NullLogger<PoCdnService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: missing == "adjustments" ? null : new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            cdnCostAdjustments: missing == "cdn" ? null : new PurchaseCdnCostAdjustmentService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());

        var cdn = CreateCdnService();
        var cdnDraft = await cdn.SaveNewAsync(new PoCdnSaveRequest
        {
            Type = "CN", DocDate = chronological ? day5 : day3, VendorCode = "SUP01", InvNo = piDoc.DocNo,
            ReturnStock = true, Currency = "MYR", ReasonCode = "RETURN",
            SupplierDocNo = "SUP-CN-SQL-01", SupplierDocDate = day3, TaxGrCode = "SR",
            Lines = [new PoCdnLineRequest
            {
                InvLineNo = 1, IsStockReturn = true, ICode = "A100", Qty = 4m, UnitPrice = 10m,
                StdCustPSize = 1m, TaxGroup = "SR", ItemGlCode = "GLPUR",
                PoNo = "PO-RET-SQL", PoRelNo = 1, PoLineNo = 1,
                FromBalLocId = pileId, FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
            }]
        });
        Assert.True(cdnDraft.Succeeded, cdnDraft.ErrorMessage);

        async Task<PoCdnKeyedRequest> CdnKeyAsync()
        {
            var doc = (await cdn.GetAsync(cdnDraft.DocNo!)).Document!;
            return new PoCdnKeyedRequest { DocNo = doc.DocNo, RowVersion = doc.RowVersion };
        }

        async Task AssertStateAsync(decimal expectedQty, decimal expectedValue, decimal expectedIssueCost, bool posted)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((expectedQty, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(expectedQty, (await db.IvBalLocs.SingleAsync(b => b.Id == pileId)).StdQty);
            if (costMethod == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.ToListAsync();
                Assert.Equal(expectedQty, StockLedgerPrecision.Quantity(layers.Sum(l => l.RemainingQty)));
                Assert.Equal(expectedValue, StockLedgerPrecision.Money(layers.Sum(l => l.RemainingValue)));
            }
            var miHist = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == miDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var miFacts = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [miHist]);
            Assert.Equal(expectedIssueCost, StockLedgerPrecision.Money(miFacts[miHist.Id].Sum(f => f.CostAmount)));
            var note = await db.PoCdns.SingleAsync(c => c.DocNo == cdnDraft.DocNo);
            Assert.Equal(posted ? "POSTED" : "NEW", note.Status);
            var adjs = await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentNo == cdnDraft.DocNo).ToListAsync();
            Assert.Equal(posted ? -40m : 0m, StockLedgerPrecision.Money(adjs.Sum(a => a.TotalAdjustmentAmount)));
            var orderLine = await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-RET-SQL");
            Assert.Equal(10m, orderLine.RecvQty);
            Assert.Equal(10m, orderLine.InvoicedQty);
            Assert.Equal(posted ? 4m : 0m, orderLine.ReturnQty);
        }

        async Task AssertSealFailureAtomicAsync(bool rollback)
        {
            async Task<(int Roots, int Facts, int Histories, int Adjs, decimal Qty, decimal Value, decimal? PileQty, decimal ReturnedQty, string Status)> SnapshotAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                    await db.IvTrxHistories.CountAsync(), await db.PurchaseCostAdjustments.CountAsync(),
                    state.OnHandBaseQty, state.InventoryValue,
                    (await db.IvBalLocs.SingleAsync(b => b.Id == pileId)).StdQty,
                    (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-RET-SQL")).ReturnQty,
                    (await db.PoCdns.SingleAsync(c => c.DocNo == cdnDraft.DocNo)).Status);
            }
            var before = await SnapshotAsync();
            var key = await CdnKeyAsync();
            const string constraint = "TestRejectStockReturnCdnSeal";
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'VR' OR [SealedAtUtc] IS NULL)");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = rollback ? await cdn.RollbackAsync([key]) : await cdn.PostAsync([key]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "An injected seal failure must abort the whole stock-returning CN replay.");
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

        async Task AssertMissingServiceRefusedAsync(bool rollback, bool posted)
        {
            foreach (var missing in new[] { "adjustments", "cdn", "inventory" })
            {
                await using var beforeDb = await _factory.CreateDbContextAsync();
                var before = (await beforeDb.StockPostings.CountAsync(), await beforeDb.StockValuationFacts.CountAsync(),
                    await beforeDb.IvTrxHistories.CountAsync(), await beforeDb.IvTrxBatches.CountAsync());
                var service = CreateCdnService(missing);
                var result = rollback ? await service.RollbackAsync([await CdnKeyAsync()]) : await service.PostAsync([await CdnKeyAsync()]);
                Assert.False(result.Succeeded);
                Assert.Contains("cost", result.ErrorMessage ?? result.Posting.FirstOrDefault()?.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await using var afterDb = await _factory.CreateDbContextAsync();
                Assert.Equal(before, (await afterDb.StockPostings.CountAsync(), await afterDb.StockValuationFacts.CountAsync(),
                    await afterDb.IvTrxHistories.CountAsync(), await afterDb.IvTrxBatches.CountAsync()));
                await AssertStateAsync(posted ? 8m : 12m, posted ? postedValue : baselineValue,
                    posted ? postedIssueCost : baselineIssueCost, posted);
            }
        }
        await AssertMissingServiceRefusedAsync(rollback: false, posted: false);
        await AssertSealFailureAtomicAsync(rollback: false);
        var key1 = await CdnKeyAsync();
        var posts = await Task.WhenAll(CreateCdnService().PostAsync([key1]), CreateCdnService().PostAsync([key1]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, x => x.Succeeded);
        Assert.Single(posts, x => !x.Succeeded);
        await AssertStateAsync(8m, postedValue, postedIssueCost, posted: true);

        await AssertMissingServiceRefusedAsync(rollback: true, posted: true);
        await AssertSealFailureAtomicAsync(rollback: true);
        var key2 = await CdnKeyAsync();
        var rollbacks = await Task.WhenAll(CreateCdnService().RollbackAsync([key2]), CreateCdnService().RollbackAsync([key2]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, x => x.Succeeded);
        Assert.Single(rollbacks, x => !x.Succeeded);
        await AssertStateAsync(12m, baselineValue, baselineIssueCost, posted: false);

        var repost = await cdn.PostAsync([await CdnKeyAsync()]);
        if (chronological)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var reversal = await db.StockPostings.SingleAsync(p => p.SourceDocumentType == IvTrxTypes.VendorReturn
                && p.PostingRole == "REVERSAL" && p.SealedAtUtc != null);
            if (reversal.EffectiveAt.Year != day5.Year || reversal.EffectiveAt.Month != day5.Month)
            {
                Assert.False(repost.Succeeded);
                Assert.Contains("later posted stock movement", repost.ErrorMessage ?? repost.Posting.FirstOrDefault()?.ErrorMessage ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase);
                await AssertStateAsync(12m, baselineValue, baselineIssueCost, posted: false);
                return;
            }
        }
        Assert.True(repost.Succeeded, repost.ErrorMessage ?? repost.Posting.FirstOrDefault()?.ErrorMessage);
        await AssertStateAsync(8m, postedValue, postedIssueCost, posted: true);
        Assert.True((await cdn.RollbackAsync([await CdnKeyAsync()])).Succeeded);
        await AssertStateAsync(12m, baselineValue, baselineIssueCost, posted: false);

        if (costMethod == StockCostMethods.MovingAverage && !chronological)
        {
            PoCdnSaveRequest OtherRequest(decimal quantity, string supplierDocNo) => new()
            {
                Type = "CN", DocDate = day3, VendorCode = "SUP01", InvNo = piDoc.DocNo,
                ReturnStock = true, Currency = "MYR", ReasonCode = "RETURN",
                SupplierDocNo = supplierDocNo, SupplierDocDate = day3, TaxGrCode = "SR",
                Lines = [new PoCdnLineRequest
                {
                    InvLineNo = 1, IsStockReturn = true, ICode = "A100", Qty = quantity, UnitPrice = 10m,
                    StdCustPSize = 1m, TaxGroup = "SR", ItemGlCode = "GLPUR",
                    PoNo = "PO-RET-SQL", PoRelNo = 1, PoLineNo = 1,
                    FromBalLocId = pileId, FrWarehouse = "MAIN", LocCode = "BIN1", IStatus = "ACTIVE"
                }]
            };
            int beforeDraftCount;
            await using (var db = await _factory.CreateDbContextAsync())
                beforeDraftCount = await db.PoCdns.CountAsync();
            var tooMuch = await cdn.SaveNewAsync(OtherRequest(7m, "SUP-CN-SQL-OVER"));
            Assert.False(tooMuch.Succeeded);
            Assert.Contains("exceeds", tooMuch.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await using (var db = await _factory.CreateDbContextAsync())
                Assert.Equal(beforeDraftCount, await db.PoCdns.CountAsync());
            await AssertStateAsync(12m, baselineValue, baselineIssueCost, posted: false);
            var other = await cdn.SaveNewAsync(OtherRequest(6m, "SUP-CN-SQL-02"));
            Assert.True(other.Succeeded, other.ErrorMessage);
            var otherDocument = (await cdn.GetAsync(other.DocNo!)).Document!;
            var otherKey = new PoCdnKeyedRequest { DocNo = otherDocument.DocNo, RowVersion = otherDocument.RowVersion };
            var firstKey = await CdnKeyAsync();
            var competing = await Task.WhenAll(CreateCdnService().PostAsync([firstKey]),
                CreateCdnService().PostAsync([otherKey])).WaitAsync(TimeSpan.FromSeconds(45));
            var successCount = competing.Count(x => x.Succeeded);
            Assert.InRange(successCount, 1, 2);
            List<string> postedNotes;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var notes = await db.PoCdns.Where(n => n.DocNo == cdnDraft.DocNo || n.DocNo == other.DocNo).ToArrayAsync();
                postedNotes = notes.Where(n => n.Status == "POSTED").Select(n => n.DocNo).ToList();
                Assert.Equal(successCount, postedNotes.Count);
                Assert.Equal(2 - successCount, notes.Count(n => n.Status == "NEW"));
                var returned = (await db.PoOrderDetails.SingleAsync(d => d.PoNo == "PO-RET-SQL")).ReturnQty;
                var expectedReturned = (postedNotes.Contains(cdnDraft.DocNo!) ? 4m : 0m)
                    + (postedNotes.Contains(other.DocNo!) ? 6m : 0m);
                Assert.Equal(expectedReturned, returned);
                Assert.InRange(returned, 0m, 10m);
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                Assert.Equal(12m - returned, state.OnHandBaseQty);
                Assert.Equal(state.OnHandBaseQty, (await db.IvBalLocs.SingleAsync(b => b.Id == pileId)).StdQty);
                var facts = await db.StockValuationFacts.Where(f => f.CompanyCode == "DEMO" && f.BranchCode == "HQ"
                    && f.ItemCode == "A100" && f.StockPosting!.SealedAtUtc != null).ToArrayAsync();
                Assert.Equal(state.OnHandBaseQty, StockLedgerPrecision.Quantity(facts.Sum(f => f.Direction * f.BaseQty)));
                Assert.Equal(state.InventoryValue, StockLedgerPrecision.Money(facts.Sum(f => f.Direction * f.CostAmount)));
            }
            while (postedNotes.Count > 0)
            {
                var remainingBefore = postedNotes.Count;
                foreach (var docNo in postedNotes.ToArray())
                {
                    var document = (await cdn.GetAsync(docNo)).Document!;
                    var result = await cdn.RollbackAsync([new PoCdnKeyedRequest { DocNo = docNo, RowVersion = document.RowVersion }]);
                    if (result.Succeeded)
                        postedNotes.Remove(docNo);
                }
                Assert.True(postedNotes.Count < remainingBefore, "The posted returns must be reversible in dependency order.");
            }
            await AssertStateAsync(12m, baselineValue, baselineIssueCost, posted: false);
            await using var restored = await _factory.CreateDbContextAsync();
            Assert.Equal("NEW", (await restored.PoCdns.SingleAsync(n => n.DocNo == other.DocNo)).Status);
        }
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_fifo_backdated_purchase_invoice_replays_later_issue_atomically()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await EnsureActiveStockLedgerAsync();
        var day1 = FixedToday.AddDays(-5);
        var day2 = FixedToday.AddDays(-4);
        var day5 = FixedToday;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var policy = await db.StockCostPolicyRevisions.SingleAsync();
            policy.CostMethod = StockCostMethods.Fifo;
            db.PoOrders.Add(new PoOrder
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-FIFO-PISQL", PoRelNo = 1, PoDate = day1,
                Status = PoOrderStatuses.New, VendCode = "SUP01", VendName = "Supplier",
                CurCode = "MYR", OneTime = false, FinClosed = false
            });
            db.PoOrderDetails.Add(new PoOrderDetail
            {
                CompanyCode = "DEMO", BranchCode = "HQ", PoNo = "PO-FIFO-PISQL", PoRelNo = 1, Line = 1,
                ICode = "A100", IDesc = "Item A", OneTime = false, PoQty = 10m, PoPurQty = 10m,
                RecvQty = 0m, ReturnQty = 0m, BalanceQty = 10m, OverRecvQty = 0m, InvoicedQty = 0m,
                StdUom = "EA", PurchaseUom = "EA", PackSz = 1m, PoUnitPrice = 10m,
                Amount = 100m, NetAmount = 100m, CurCode = "MYR"
            });
            await db.SaveChangesAsync();
        }

        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var posting = InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true);
        var gr = new IvGoodsReceiptService(_factory, tenant, access.Object, new RunningNumberService(),
            new FixedCurrentDateService(day5), new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(), new IvStockPostingRepository(), posting,
            NullLogger<IvGoodsReceiptService>.Instance, approval: TestDisabledProcurementApprovalGuard.Instance);
        var grDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive, TrxDate = day1, RefNo = "GR-FIFO-PISQL",
            Lines = [new IvGoodsReceiptLineRequest { PoNo = "PO-FIFO-PISQL", PoRelNo = 1, PoLineNo = 1, ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = 10m }]
        });
        Assert.True(grDraft.Succeeded, grDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([grDraft.BatchNo])).Succeeded);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = await db.IvBalLocs.Where(b => b.ICode == "A100").Select(b => b.Id).SingleAsync();

        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, day5, enableBackdatedReplay: true);
        var miDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = day5,
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                Quantity = 4m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 10m
            }]
        });
        Assert.True(miDraft.Succeeded, miDraft.ErrorMessage);
        Assert.True((await issue.PostAsync([miDraft.BatchNo])).Succeeded);

        PoInvoiceService CreatePiService() => new(_factory, tenant, access.Object, new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(day5), new PoInvoiceRepository(), new PoOrderRepository(), new PoCdnRepository(),
            Options.Create(new PoOrderOptions()), NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator, costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(), branchStockLock: branchLock,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build());

        var pi = CreatePiService();
        var piDraft = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = day2, VendorCode = "SUP01", InvNo = "SUP-PI-FIFOSQL",
            Currency = "MYR", CurrRate = 1m, PriceTolerance = 50m,
            Lines = [new PoInvoiceLineRequest { PoNo = "PO-FIFO-PISQL", PoRelNo = 1, PoLineNo = 1, ICode = "A100", IDesc = "Item A", Qty = 10m, UnitPrice = 12m, SellingUom = "EA", TaxGroup = "SR", ItemGlCode = "GLPUR" }]
        });
        Assert.True(piDraft.Succeeded, piDraft.ErrorMessage);

        async Task<PoInvoiceKeyedRequest> PiKeyAsync()
        {
            var doc = (await pi.GetAsync(piDraft.DocNo!)).Document!;
            return new PoInvoiceKeyedRequest { DocNo = doc.DocNo, RowVersion = doc.RowVersion };
        }

        async Task AssertStateAsync(decimal expectedValue, decimal expectedIssueCost, decimal expectedAccumAdj, decimal expectedInvoicedQty, string expectedStatus)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
            Assert.Equal((6m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            var layer = await db.StockFifoLayers.SingleAsync(l => l.ItemCode == "A100");
            Assert.Equal((6m, expectedValue, expectedAccumAdj), (layer.RemainingQty, layer.RemainingValue, layer.AccumulatedAdjustment));
            var miHist = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == miDraft.BatchNo && h.EntryRole == "ORIGINAL");
            var miFacts = (await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [miHist]))[miHist.Id];
            Assert.Equal(expectedIssueCost, Assert.Single(miFacts).CostAmount);
            Assert.Equal(expectedInvoicedQty, (await db.PoOrderDetails.SingleAsync(l => l.PoNo == "PO-FIFO-PISQL" && l.Line == 1)).InvoicedQty);
            Assert.Equal(expectedStatus, (await db.PoInvoices.SingleAsync(i => i.DocNo == piDraft.DocNo)).Status);
        }

        async Task AssertSealFailureAtomicAsync(bool rollback)
        {
            async Task<(int Roots, int Facts, int Adjs, decimal Qty, decimal Value, decimal LayerValue, string Status)> SnapshotAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var state = await db.StockCostStates.SingleAsync(s => s.ItemCode == "A100");
                var layer = await db.StockFifoLayers.SingleAsync(l => l.ItemCode == "A100");
                return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                    await db.PurchaseCostAdjustments.CountAsync(), state.OnHandBaseQty, state.InventoryValue,
                    layer.RemainingValue, (await db.PoInvoices.SingleAsync(i => i.DocNo == piDraft.DocNo)).Status);
            }
            var before = await SnapshotAsync();
            var key = await PiKeyAsync();
            const string constraint = "TestRejectFifoPiSeal";
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockPosting] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SourceDocumentType] <> N'PO_INVOICE' OR [SealedAtUtc] IS NULL)");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = rollback ? await pi.RollbackAsync([key]) : await pi.PostAsync([key]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "An injected seal failure must abort the whole FIFO PI replay.");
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

        await AssertSealFailureAtomicAsync(rollback: false);
        var key1 = await PiKeyAsync();
        var posts = await Task.WhenAll(CreatePiService().PostAsync([key1]), CreatePiService().PostAsync([key1]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, x => x.Succeeded);
        Assert.Single(posts, x => !x.Succeeded);
        await AssertStateAsync(72m, 48m, 20m, 10m, PoInvoiceStatuses.Posted);

        await AssertSealFailureAtomicAsync(rollback: true);
        var key2 = await PiKeyAsync();
        var rollbacks = await Task.WhenAll(CreatePiService().RollbackAsync([key2]), CreatePiService().RollbackAsync([key2]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, x => x.Succeeded);
        Assert.Single(rollbacks, x => !x.Succeeded);
        await AssertStateAsync(60m, 40m, 0m, 0m, PoInvoiceStatuses.New);

        Assert.True((await pi.PostAsync([await PiKeyAsync()])).Succeeded);
        await AssertStateAsync(72m, 48m, 20m, 10m, PoInvoiceStatuses.Posted);
        Assert.True((await pi.RollbackAsync([await PiKeyAsync()])).Succeeded);
        await AssertStateAsync(60m, 40m, 0m, 0m, PoInvoiceStatuses.New);
    }

    private async Task ExerciseReceiptBeforeCountSqlAsync(decimal countedQty, decimal receiptQty,
        decimal receiptUnitCost = 2m, decimal? postValue = null,
        bool laterIssue = false, decimal? postIssueCost = null)
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await EnsureActiveStockLedgerAsync();
        var openingReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var opening = await openingReceipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1), RefNo = "COUNT-RECEIPT-OPENING",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 100m,
                UnitPrice = 2m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(opening.Succeeded, opening.ErrorMessage);
        var opened = await openingReceipt.PostAsync([opening.BatchNo]);
        Assert.True(opened.Succeeded, opened.ErrorMessage);
        var count = InventoryLedgerTestFixture.CreateStockCount(_factory, FixedToday, enableBackdatedReplay: true);
        var saved = await count.SaveAsync(new IvStockCountSaveRequest
        {
            CountDate = FixedToday, WHCode = "MAIN", IncludeZeroQty = true
        });
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.True((await count.GenerateAsync(saved.Id, discardCounts: false)).Succeeded);
        var line = Assert.Single((await count.GetAsync(saved.CountNo!)).Document!.Lines);
        Assert.True((await count.SaveCountsAsync(saved.Id,
            [new IvStockCountLineCountRequest { BalLocId = line.BalLocId, PhysicalQty = countedQty }], null)).Succeeded);
        var counted = await count.PostAsync(saved.Id);
        Assert.True(counted.Succeeded, counted.ErrorMessage);
        int? issueBatch = null;
        if (laterIssue)
        {
            var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, FixedToday.AddDays(1));
            var issueDraft = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday.AddDays(1),
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = line.BalLocId, ICode = "A100", FrWarehouse = "MAIN",
                    FrLocation = "BIN1", Quantity = 10m, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", UnitPrice = 2m
                }]
            });
            Assert.True(issueDraft.Succeeded, issueDraft.ErrorMessage);
            var issuePost = await issue.PostAsync([issueDraft.BatchNo]);
            Assert.True(issuePost.Succeeded, issuePost.ErrorMessage);
            issueBatch = issueDraft.BatchNo;
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory,
            laterIssue ? FixedToday.AddDays(1) : FixedToday, enableBackdatedReplay: true);
        var draft = await receipt.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday.AddDays(-1).AddHours(12), RefNo = "COUNT-RECEIPT",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = receiptQty,
                UnitPrice = receiptUnitCost, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ"
            }]
        });
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        async Task<(decimal Qty, decimal Value, decimal Balance, int Roots, int Histories, int Facts, int Generations, string Status)> SnapshotAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            return (state.OnHandBaseQty, state.InventoryValue, (await db.IvBalLocs.SingleAsync()).StdQty,
                await db.StockPostings.CountAsync(), await db.IvTrxHistories.CountAsync(),
                await db.StockValuationFacts.CountAsync(), await db.StockCountReplayGenerations.CountAsync(),
                (await db.IvTrxBatches.SingleAsync(b => b.BatchNo == draft.BatchNo)).BatchStatus);
        }
        async Task AssertCountAsync(decimal adjustment, decimal expectedValue, decimal issueCost = 20m)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var active = (await StockCountGenerationResolver.ResolveActiveAsync(db, "DEMO", "HQ", [line.Id]))[line.Id];
            Assert.Equal(adjustment, active.SignedAdjustmentQty);
            Assert.Equal(countedQty, (await db.IvStockCountLines.SingleAsync(l => l.Id == line.Id)).PhysicalQty);
            var state = await db.StockCostStates.SingleAsync();
            var expectedQty = countedQty - (laterIssue ? 10m : 0m);
            Assert.Equal((expectedQty, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(expectedQty, (await db.IvBalLocs.SingleAsync()).StdQty);
            if (issueBatch is not null)
            {
                var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == issueBatch && h.EntryRole == "ORIGINAL");
                var facts = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
                Assert.Equal(issueCost, facts[history.Id].Sum(f => f.CostAmount));
            }
        }
        async Task AssertBusyAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            await using (var holding = await _factory.CreateDbContextAsync())
            await using (var transaction = await holding.Database.BeginTransactionAsync())
            {
                var rows = await holding.IvStockCountHdrs.FromSqlInterpolated($@"SELECT * FROM dbo.IvStockCountHdr WITH (UPDLOCK, HOLDLOCK) WHERE ID = {saved.Id}").AsNoTracking().ToArrayAsync();
                Assert.Single(rows);
                var blocked = await (rollback ? receipt.RollbackAsync([draft.BatchNo]) : receipt.PostAsync([draft.BatchNo]))
                    .WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(blocked.Succeeded);
                Assert.Contains("busy", blocked.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await transaction.RollbackAsync();
            }
            Assert.Equal(before, await SnapshotAsync());
        }
        async Task AssertFailureAtomicAsync(bool rollback)
        {
            var before = await SnapshotAsync();
            const string constraint = "TestRejectReceiptCountCorrection";
            var oldAdjustment = countedQty - 100m;
            var rejectedQty = rollback ? oldAdjustment : oldAdjustment - receiptQty;
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockCountReplayGeneration] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([SignedAdjustmentQty] <> {rejectedQty})");
            try
            {
                var succeeded = false;
                var error = await Record.ExceptionAsync(async () =>
                {
                    var result = rollback ? await receipt.RollbackAsync([draft.BatchNo]) : await receipt.PostAsync([draft.BatchNo]);
                    succeeded = result.Succeeded;
                });
                Assert.True(error is not null || !succeeded, "The injected count correction failure must abort the transaction.");
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockCountReplayGeneration] DROP CONSTRAINT [{constraint}]");
            }
            Assert.Equal(before, await SnapshotAsync());
            await using var check = await _factory.CreateDbContextAsync();
            await check.Database.OpenConnectionAsync();
            await using var command = check.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }

        await AssertBusyAsync(rollback: false);
        await AssertFailureAtomicAsync(rollback: false);
        var posts = await Task.WhenAll(receipt.PostAsync([draft.BatchNo]), receipt.PostAsync([draft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(posts, x => x.Succeeded);
        Assert.Single(posts, x => !x.Succeeded);
        await AssertCountAsync(countedQty - 100m - receiptQty, postValue ?? countedQty * 2m,
            postIssueCost ?? 20m);
        await AssertBusyAsync(rollback: true);
        await AssertFailureAtomicAsync(rollback: true);
        var rollbacks = await Task.WhenAll(receipt.RollbackAsync([draft.BatchNo]), receipt.RollbackAsync([draft.BatchNo]))
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Single(rollbacks, x => x.Succeeded);
        Assert.Single(rollbacks, x => !x.Succeeded);
        await AssertCountAsync(countedQty - 100m, (countedQty - (laterIssue ? 10m : 0m)) * 2m);
        var repost = await receipt.PostAsync([draft.BatchNo]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        var rerollback = await receipt.RollbackAsync([draft.BatchNo]);
        Assert.True(rerollback.Succeeded, rerollback.ErrorMessage);
        await AssertCountAsync(countedQty - 100m, (countedQty - (laterIssue ? 10m : 0m)) * 2m);
    }

    private async Task ExerciseHistoricalConsumedInvoiceAsync(bool enabled, bool consumedBeforeInvoice,
        decimal invoicePrice, bool changeAfterPlanning = false, bool changeCostPolicy = false,
        bool changeReceiptTime = false, bool changeReceiptCost = false, bool expectIssueReplay = false,
        bool damageIssueAudit = false, bool rollbackIssueFirst = false, bool fullDepletion = false,
        bool postInvoiceBeforeIssue = false, bool twoLaterIssues = false, bool tenLaterIssues = false,
        bool hundredIssueBoundary = false, ReplayReadCounter? readCounter = null, bool concurrentIssuePost = false,
        bool mixedLaterReceipt = false, bool damageLaterReceipt = false, bool receiptFirstRollback = false,
        bool mixedLaterGoodsReceipt = false, bool laterGoodsInvoiced = false, bool changeLaterGoodsOrder = false,
        bool sameGoodsOrder = false, bool damagePriorInvoice = false)
    {
        await EnsureActiveStockLedgerAsync();
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday.AddDays(1),
            enableBackdatedReplay: true);
        IvMiscReceiptSaveRequest ReceiptRequest(DateTime date, decimal quantity, decimal unitCost) => new()
        {
            TrxDate = date, RefNo = "AUTO",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = quantity,
                UnitPrice = unitCost, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ"
            }]
        };
        var opening = await receipt.SaveNewAsync(ReceiptRequest(FixedToday.AddDays(-5), 15m, 3m));
        Assert.True(opening.Succeeded, opening.ErrorMessage);
        var openingPost = await receipt.PostAsync([opening.BatchNo]);
        Assert.True(openingPost.Succeeded, openingPost.ErrorMessage);
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        var goods = CreateGrSut(withLedger: true, enableBackdatedReplay: true);
        var gr = await goods.SaveNewAsync(GrRequest(po, recvQty: 3m));
        Assert.True(gr.Succeeded, gr.ErrorMessage);
        var grPost = await goods.PostAsync([gr.BatchNo]);
        Assert.True(grPost.Succeeded, grPost.ErrorMessage);
        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = (await db.IvBalLocs.SingleAsync()).Id;
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, FixedToday.AddDays(1),
            enableBackdatedReplay: true);
        async Task<int> PostIssueAsync(DateTime date, decimal quantity)
        {
            var saved = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = date,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    FrLotNo = string.Empty, Quantity = quantity, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", UnitPrice = 3m
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            var posted = await issue.PostAsync([saved.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            return saved.BatchNo;
        }
        if (consumedBeforeInvoice)
            await PostIssueAsync(FixedToday, 18m);
        string? draftNo = null;
        string? laterGoodsPoNo = null;
        IBranchStockTransactionLock? testLock = null;
        if (changeAfterPlanning || changeLaterGoodsOrder)
        {
            var changed = false;
            var mock = new Mock<IBranchStockTransactionLock>();
            mock.Setup(x => x.AcquireAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async (AppDbContext lockedDb, string _, string _, CancellationToken ct) =>
                {
                    if (changed) return;
                    changed = true;
                    if (changeLaterGoodsOrder)
                        await lockedDb.PoOrderDetails.Where(d => d.PoNo == laterGoodsPoNo)
                            .ExecuteUpdateAsync(u => u.SetProperty(d => d.RecvQty, d => d.RecvQty + 1m), ct);
                    else
                        await lockedDb.PoInvoiceDetails.Where(d => d.DocNo == draftNo)
                            .ExecuteUpdateAsync(u => u.SetProperty(d => d.NetAmount, d => d.NetAmount + 1m), ct);
                });
            testLock = mock.Object;
        }
        var invoiceService = CreatePiSut(enabled, testLock, mixedLaterGoodsReceipt ? FixedToday.AddDays(1) : null);
        var savedInvoice = await invoiceService.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = FixedToday, VendorCode = "SUP01",
            InvNo = "SUP-CONSUMED-REPLAY", Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest
            {
                ICode = "A100", IDesc = "Stock A", Qty = 3m, UnitPrice = invoicePrice,
                SellingUom = "EA", PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo, TaxGroup = "SR", ItemGlCode = "GLPUR"
            }]
        });
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        draftNo = savedInvoice.DocNo;
        if (postInvoiceBeforeIssue)
        {
            var earlyPost = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = savedInvoice.Document!.RowVersion }]);
            Assert.True(earlyPost.Succeeded, earlyPost.ErrorMessage);
        }
        if (consumedBeforeInvoice)
        {
            var laterReceipt = await receipt.SaveNewAsync(ReceiptRequest(FixedToday.AddDays(1), 2m, 10m));
            Assert.True(laterReceipt.Succeeded, laterReceipt.ErrorMessage);
            var laterReceiptPost = await receipt.PostAsync([laterReceipt.BatchNo]);
            Assert.True(laterReceiptPost.Succeeded, laterReceiptPost.ErrorMessage);
        }
        var laterIssue = await PostIssueAsync(FixedToday.AddDays(1), fullDepletion ? 18m : 1m);
        if (mixedLaterReceipt || mixedLaterGoodsReceipt)
        {
            int laterReceiptBatch;
            if (mixedLaterGoodsReceipt)
            {
                var laterPo = sameGoodsOrder ? po : await CreatePoAsync(qty: 10m, unitPrice: 10m);
                laterGoodsPoNo = laterPo.PoNo;
                var request = GrRequest(laterPo, recvQty: 3m);
                request.TrxDate = FixedToday.AddDays(1);
                var laterGoods = await goods.SaveNewAsync(request);
                Assert.True(laterGoods.Succeeded, laterGoods.ErrorMessage);
                var goodsPost = await goods.PostAsync([laterGoods.BatchNo]);
                Assert.True(goodsPost.Succeeded, goodsPost.ErrorMessage);
                laterReceiptBatch = laterGoods.BatchNo;
                if (laterGoodsInvoiced)
                {
                    var laterInvoice = await invoiceService.SaveNewAsync(new PoInvoiceSaveRequest
                    {
                        Type = PoInvoiceTypes.Invoice, DocDate = FixedToday.AddDays(1), VendorCode = "SUP01",
                        InvNo = "SUP-LATER-GOODS", Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
                        Lines = [new PoInvoiceLineRequest
                        {
                            ICode = "A100", IDesc = "Stock A", Qty = 3m, UnitPrice = 10m,
                            SellingUom = "EA", PoNo = laterPo.PoNo, PoRelNo = laterPo.PoRelNo,
                            PoLineNo = laterPo.PoLineNo, TaxGroup = "SR", ItemGlCode = "GLPUR"
                        }]
                    });
                    Assert.True(laterInvoice.Succeeded, laterInvoice.ErrorMessage);
                    var laterPost = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                        { DocNo = laterInvoice.DocNo!, RowVersion = laterInvoice.Document!.RowVersion }]);
                    Assert.True(laterPost.Succeeded, laterPost.ErrorMessage);
                }
            }
            else
            {
                var laterReceipt = await receipt.SaveNewAsync(ReceiptRequest(FixedToday.AddDays(1), 3m, 10m));
                Assert.True(laterReceipt.Succeeded, laterReceipt.ErrorMessage);
                var receiptPost = await receipt.PostAsync([laterReceipt.BatchNo]);
                Assert.True(receiptPost.Succeeded, receiptPost.ErrorMessage);
                laterReceiptBatch = laterReceipt.BatchNo;
            }
            var secondIssue = await PostIssueAsync(FixedToday.AddDays(1), 2m);
            async Task<(decimal Quantity, decimal Value, decimal Balance, decimal Invoiced, string Status,
                decimal FirstIssue, decimal SecondIssue, long ReceiptFactId, decimal ReceiptCost,
                int Facts, int Postings, int Runs, int Effects, int Settlements, int Adjustments)> CaptureMixedStateAsync()
            {
                await using var check = await _factory.CreateDbContextAsync();
                var state = await check.StockCostStates.SingleAsync();
                var histories = await check.IvTrxHistories.Where(h =>
                    (h.BatchNo == laterIssue || h.BatchNo == secondIssue || h.BatchNo == laterReceiptBatch)
                    && h.EntryRole == "ORIGINAL").ToArrayAsync();
                Assert.Equal(3, histories.Length);
                var active = await StockReplayValuationGenerationResolver.ResolveAsync(check, "DEMO", "HQ", histories);
                var firstHistory = histories.Single(h => h.BatchNo == laterIssue);
                var secondHistory = histories.Single(h => h.BatchNo == secondIssue);
                var receiptHistory = histories.Single(h => h.BatchNo == laterReceiptBatch);
                var receiptFact = Assert.Single(active[receiptHistory.Id]);
                return (state.OnHandBaseQty, state.InventoryValue, (await check.IvBalLocs.SingleAsync()).StdQty,
                    (await check.PoOrderDetails.SingleAsync(p => p.PoNo == po.PoNo)).InvoicedQty,
                    (await check.PoInvoices.SingleAsync(i => i.DocNo == savedInvoice.DocNo)).Status,
                    Assert.Single(active[firstHistory.Id]).CostAmount, Assert.Single(active[secondHistory.Id]).CostAmount,
                    receiptFact.Id, receiptFact.CostAmount, await check.StockValuationFacts.CountAsync(),
                    await check.StockPostings.CountAsync(), await check.StockReplayRuns.CountAsync(),
                    await check.StockReplayEffects.CountAsync(), await check.PurchaseReceiptCostSettlements.CountAsync(),
                    await check.PurchaseCostAdjustments.CountAsync());
            }
            async Task AssertMixedStateAsync(decimal expectedValue, decimal firstCost, decimal secondCost, decimal invoiced, long receiptFactId)
            {
                var state = await CaptureMixedStateAsync();
                Assert.Equal((18m, expectedValue, 18m, invoiced, firstCost, secondCost, receiptFactId, 30m),
                    (state.Quantity, state.Value, state.Balance, state.Invoiced, state.FirstIssue,
                        state.SecondIssue, state.ReceiptFactId, state.ReceiptCost));
                await using var check = await _factory.CreateDbContextAsync();
                if (mixedLaterGoodsReceipt)
                {
                    var laterOrder = await check.PoOrderDetails.SingleAsync(p => p.PoNo == laterGoodsPoNo);
                    Assert.Equal((sameGoodsOrder ? 6m : 3m, sameGoodsOrder ? invoiced : 0m),
                        (laterOrder.RecvQty, laterOrder.InvoicedQty));
                }
                var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", first,
                    first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            }
            async Task InjectMixedFailureAsync(bool posting)
            {
                var beforeFailure = await CaptureMixedStateAsync();
                const string constraint = "TestRejectMixedInvoiceIssueReplay";
                var rejected = (posting ? 10.366666m : 10.083334m).ToString(System.Globalization.CultureInfo.InvariantCulture);
                await using (var db = await _factory.CreateDbContextAsync())
                    await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([MovementCode] <> N'ISSUE_OUT' OR [CostAmount] <> {rejected})");
                try
                {
                    var document = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
                    var key = new PoInvoiceKeyedRequest { DocNo = savedInvoice.DocNo!, RowVersion = document.RowVersion };
                    var result = posting ? await invoiceService.PostAsync([key]) : await invoiceService.RollbackAsync([key]);
                    Assert.False(result.Succeeded, "A failure after the later receipt must abort the invoice replay.");
                }
                finally
                {
                    await using var db = await _factory.CreateDbContextAsync();
                    await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] DROP CONSTRAINT [{constraint}]");
                }
                Assert.Equal(beforeFailure, await CaptureMixedStateAsync());
                await using var check = await _factory.CreateDbContextAsync();
                await check.Database.OpenConnectionAsync();
                await using var command = check.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
            }
            async Task AssertLaterGoodsOrderBusyAsync(bool posting)
            {
                var beforeBusy = await CaptureMixedStateAsync();
                await using var holding = await _factory.CreateDbContextAsync();
                await using var holdTransaction = await holding.Database.BeginTransactionAsync();
                var held = await holding.PoOrders.FromSqlInterpolated($@"SELECT * FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK)
                    WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND PONo = {laterGoodsPoNo}")
                    .AsNoTracking().ToArrayAsync();
                Assert.Single(held);
                var document = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
                var key = new PoInvoiceKeyedRequest { DocNo = savedInvoice.DocNo!, RowVersion = document.RowVersion };
                var result = await (posting ? invoiceService.PostAsync([key]) : invoiceService.RollbackAsync([key]))
                    .WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(result.Succeeded, "Replay must not wait for a busy later purchase order.");
                Assert.Contains("busy", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await holdTransaction.RollbackAsync();
                Assert.Equal(beforeBusy, await CaptureMixedStateAsync());
            }
            async Task AssertGoodsRollbackOrderBusyAsync()
            {
                var beforeBusy = await CaptureMixedStateAsync();
                await using var holding = await _factory.CreateDbContextAsync();
                await using var holdTransaction = await holding.Database.BeginTransactionAsync();
                var held = await holding.PoOrders.FromSqlInterpolated($@"SELECT * FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK)
                    WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND PONo = {laterGoodsPoNo}")
                    .AsNoTracking().ToArrayAsync();
                Assert.Single(held);
                var result = await goods.RollbackAsync([laterReceiptBatch]).WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(result.Succeeded, "Receipt rollback must not wait for the busy purchase order.");
                Assert.Contains("busy", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                await holdTransaction.RollbackAsync();
                Assert.Equal(beforeBusy, await CaptureMixedStateAsync());
            }
            async Task InjectGoodsRollbackFailureAsync()
            {
                var beforeFailure = await CaptureMixedStateAsync();
                const string constraint = "TestRejectSameOrderGoodsRollback";
                await using (var db = await _factory.CreateDbContextAsync())
                    await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([MovementCode] <> N'ISSUE_OUT' OR [CostAmount] <> 8.666666)");
                try
                {
                    var result = await goods.RollbackAsync([laterReceiptBatch]);
                    Assert.False(result.Succeeded, "A failure during receipt rollback must undo every stock change.");
                }
                finally
                {
                    await using var db = await _factory.CreateDbContextAsync();
                    await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] DROP CONSTRAINT [{constraint}]");
                }
                Assert.Equal(beforeFailure, await CaptureMixedStateAsync());
                await using var check = await _factory.CreateDbContextAsync();
                await check.Database.OpenConnectionAsync();
                await using var command = check.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
            }
            var beforeMixed = await CaptureMixedStateAsync();
            var expectedBefore = postInvoiceBeforeIssue
                ? (93.300001m, 4.333333m, 10.366666m, sameGoodsOrder && laterGoodsInvoiced ? 6m : 3m)
                : (90.749999m, 4.166667m, 10.083334m, 0m);
            Assert.Equal(expectedBefore, (beforeMixed.Value, beforeMixed.FirstIssue, beforeMixed.SecondIssue, beforeMixed.Invoiced));
            if (laterGoodsInvoiced || changeLaterGoodsOrder)
            {
                var current = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
                var key = new PoInvoiceKeyedRequest { DocNo = savedInvoice.DocNo!, RowVersion = current.RowVersion };
                var rejected = postInvoiceBeforeIssue
                    ? await invoiceService.RollbackAsync([key]) : await invoiceService.PostAsync([key]);
                Assert.False(rejected.Succeeded, "Unproven later purchase evidence must block invoice replay.");
                Assert.Equal(beforeMixed, await CaptureMixedStateAsync());
                return;
            }
            if (damageLaterReceipt)
            {
                await using (var check = await _factory.CreateDbContextAsync())
                    await check.StockValuationFacts.Where(f => f.Id == beforeMixed.ReceiptFactId)
                        .ExecuteUpdateAsync(u => u.SetProperty(f => f.BaseCostAmount, f => f.BaseCostAmount + 1m));
                var rejected = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                    { DocNo = savedInvoice.DocNo!, RowVersion = savedInvoice.Document!.RowVersion }]);
                Assert.False(rejected.Succeeded, "Damaged receipt valuation must block invoice replay.");
                Assert.Equal(beforeMixed, await CaptureMixedStateAsync());
                return;
            }
            if (!postInvoiceBeforeIssue)
            {
                await using (var db = await _factory.CreateDbContextAsync())
                    if (db.Database.IsSqlServer())
                    {
                        if (mixedLaterGoodsReceipt) await AssertLaterGoodsOrderBusyAsync(posting: true);
                        await InjectMixedFailureAsync(posting: true);
                    }
                var posted = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                    { DocNo = savedInvoice.DocNo!, RowVersion = savedInvoice.Document!.RowVersion }]);
                if (!enabled)
                {
                    Assert.False(posted.Succeeded, "The disabled replay must not post through the later receipt.");
                    Assert.Equal(beforeMixed, await CaptureMixedStateAsync());
                    return;
                }
                Assert.True(posted.Succeeded, posted.ErrorMessage);
            }
            await AssertMixedStateAsync(invoicePrice == 11m ? 93.300001m : 88.2m,
                invoicePrice == 11m ? 4.333333m : 4m, invoicePrice == 11m ? 10.366666m : 9.8m,
                3m, beforeMixed.ReceiptFactId);
            if (receiptFirstRollback)
            {
                if (mixedLaterGoodsReceipt)
                {
                    if (damagePriorInvoice)
                    {
                        await using (var db = await _factory.CreateDbContextAsync())
                            await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentNo == savedInvoice.DocNo)
                                .ExecuteUpdateAsync(u => u.SetProperty(a => a.TotalAdjustmentAmount,
                                    a => a.TotalAdjustmentAmount + 1m));
                        var damagedState = await CaptureMixedStateAsync();
                        var rejected = await goods.RollbackAsync([laterReceiptBatch]);
                        Assert.False(rejected.Succeeded, "Damaged earlier invoice evidence must block receipt rollback.");
                        Assert.Equal(damagedState, await CaptureMixedStateAsync());
                        return;
                    }
                    await using (var db = await _factory.CreateDbContextAsync())
                        if (sameGoodsOrder && db.Database.IsSqlServer())
                        {
                            await AssertGoodsRollbackOrderBusyAsync();
                            await InjectGoodsRollbackFailureAsync();
                        }
                    var removedGoods = await goods.RollbackAsync([laterReceiptBatch]);
                    Assert.True(removedGoods.Succeeded, removedGoods.ErrorMessage);
                }
                else
                {
                    var removedReceipt = await receipt.RollbackAsync([laterReceiptBatch]);
                    Assert.True(removedReceipt.Succeeded, removedReceipt.ErrorMessage);
                }
                async Task AssertRemainingIssuesAsync(decimal expectedValue, decimal firstCost, decimal secondCost, decimal invoiced)
                {
                    await using var check = await _factory.CreateDbContextAsync();
                    var state = await check.StockCostStates.SingleAsync();
                    Assert.Equal((15m, expectedValue, 15m, invoiced),
                        (state.OnHandBaseQty, state.InventoryValue, (await check.IvBalLocs.SingleAsync()).StdQty,
                            (await check.PoOrderDetails.SingleAsync(p => p.PoNo == po.PoNo)).InvoicedQty));
                    if (mixedLaterGoodsReceipt)
                        Assert.Equal(sameGoodsOrder ? 3m : 0m,
                            (await check.PoOrderDetails.SingleAsync(p => p.PoNo == laterGoodsPoNo)).RecvQty);
                    var histories = await check.IvTrxHistories.Where(h =>
                        (h.BatchNo == laterIssue || h.BatchNo == secondIssue) && h.EntryRole == "ORIGINAL").ToArrayAsync();
                    Assert.Equal(2, histories.Length);
                    var active = await StockReplayValuationGenerationResolver.ResolveAsync(check, "DEMO", "HQ", histories);
                    Assert.Equal(firstCost, Assert.Single(active[histories.Single(h => h.BatchNo == laterIssue).Id]).CostAmount);
                    Assert.Equal(secondCost, Assert.Single(active[histories.Single(h => h.BatchNo == secondIssue).Id]).CostAmount);
                    var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                    Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", first,
                        first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                }
                await AssertRemainingIssuesAsync(65.000001m, 4.333333m, 8.666666m, 3m);
                var current = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
                var invoiceRollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                    { DocNo = savedInvoice.DocNo!, RowVersion = current.RowVersion }]);
                Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
                await AssertRemainingIssuesAsync(62.499999m, 4.166667m, 8.333334m, 0m);
                return;
            }
            await using (var db = await _factory.CreateDbContextAsync())
                if (db.Database.IsSqlServer())
                {
                    if (mixedLaterGoodsReceipt) await AssertLaterGoodsOrderBusyAsync(posting: false);
                    await InjectMixedFailureAsync(posting: false);
                }
            var document = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var mixedRollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = document.RowVersion }]);
            Assert.True(mixedRollback.Succeeded, mixedRollback.ErrorMessage);
            await AssertMixedStateAsync(90.749999m, 4.166667m, 10.083334m, 0m, beforeMixed.ReceiptFactId);
            document = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var mixedRepost = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = document.RowVersion }]);
            Assert.True(mixedRepost.Succeeded, mixedRepost.ErrorMessage);
            await AssertMixedStateAsync(invoicePrice == 11m ? 93.300001m : 88.2m,
                invoicePrice == 11m ? 4.333333m : 4m, invoicePrice == 11m ? 10.366666m : 9.8m,
                3m, beforeMixed.ReceiptFactId);
            document = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var mixedRerollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = document.RowVersion }]);
            Assert.True(mixedRerollback.Succeeded, mixedRerollback.ErrorMessage);
            await AssertMixedStateAsync(90.749999m, 4.166667m, 10.083334m, 0m, beforeMixed.ReceiptFactId);
            return;
        }
        if (hundredIssueBoundary)
        {
            var batch = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday.AddDays(1),
                Lines = Enumerable.Range(0, 99).Select(_ => new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    FrLotNo = string.Empty, Quantity = 0.1m, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", UnitPrice = 3m
                }).ToArray()
            });
            Assert.True(batch.Succeeded, batch.ErrorMessage);
            var batchPost = await issue.PostAsync([batch.BatchNo]);
            Assert.True(batchPost.Succeeded, batchPost.ErrorMessage);
            async Task<(decimal Quantity, decimal Value, decimal Balance, decimal Invoiced, string Status,
                string Costs, int Facts, int Postings, int Runs, int Effects, int Settlements, int Adjustments)> CaptureBoundaryAsync()
            {
                await using var check = await _factory.CreateDbContextAsync();
                var state = await check.StockCostStates.SingleAsync();
                var histories = await check.IvTrxHistories.Where(h =>
                    (h.BatchNo == laterIssue || h.BatchNo == batch.BatchNo) && h.EntryRole == "ORIGINAL")
                    .OrderBy(h => h.Id).ToArrayAsync();
                Assert.Equal(100, histories.Length);
                var active = await StockReplayValuationGenerationResolver.ResolveAsync(check, "DEMO", "HQ", histories);
                var costs = histories.Select(h => Assert.Single(active[h.Id]).CostAmount);
                return (state.OnHandBaseQty, state.InventoryValue, (await check.IvBalLocs.SingleAsync()).StdQty,
                    (await check.PoOrderDetails.SingleAsync()).InvoicedQty,
                    (await check.PoInvoices.SingleAsync(i => i.DocNo == savedInvoice.DocNo)).Status,
                    string.Join("|", costs.Select(c => c.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture))),
                    await check.StockValuationFacts.CountAsync(), await check.StockPostings.CountAsync(),
                    await check.StockReplayRuns.CountAsync(), await check.StockReplayEffects.CountAsync(),
                    await check.PurchaseReceiptCostSettlements.CountAsync(), await check.PurchaseCostAdjustments.CountAsync());
            }
            var original = await CaptureBoundaryAsync();
            Assert.Equal((7.1m, 29.583318m, 7.1m, 0m),
                (original.Quantity, original.Value, original.Balance, original.Invoiced));
            readCounter?.Start();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var posted = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = savedInvoice.Document!.RowVersion }]);
            timer.Stop();
            var postReads = readCounter?.Stop();
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            if (readCounter is not null)
                Assert.InRange(postReads.GetValueOrDefault(), 1, 230);
            Console.WriteLine($"100-issue invoice post, including planning: {timer.ElapsedMilliseconds} ms, EF read commands: {postReads}");
            var corrected = await CaptureBoundaryAsync();
            Assert.Equal((7.1m, 30.766675m, 7.1m, 3m),
                (corrected.Quantity, corrected.Value, corrected.Balance, corrected.Invoiced));
            await using (var check = await _factory.CreateDbContextAsync())
            {
                var run = await check.StockReplayRuns.SingleAsync(r => r.RootDocumentId == savedInvoice.DocNo);
                Assert.Equal(100, run.AffectedHistoryCount);
                Assert.Equal(200, await check.StockReplayEffects.CountAsync(e => e.ReplayRunId == run.Id));
                var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", first,
                    first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            }
            var current = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            readCounter?.Start();
            timer.Restart();
            var rolledBack = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = current.RowVersion }]);
            timer.Stop();
            var rollbackReads = readCounter?.Stop();
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
            if (readCounter is not null)
                Assert.InRange(rollbackReads.GetValueOrDefault(), 1, 380);
            Console.WriteLine($"100-issue invoice rollback, including planning: {timer.ElapsedMilliseconds} ms, EF read commands: {rollbackReads}");
            var restored = await CaptureBoundaryAsync();
            Assert.Equal((original.Quantity, original.Value, original.Balance, original.Invoiced, original.Costs),
                (restored.Quantity, restored.Value, restored.Balance, restored.Invoiced, restored.Costs));
            await PostIssueAsync(FixedToday.AddDays(1), 0.1m);
            var beforeBlocked = await CaptureBoundaryAsync();
            current = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var blocked = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = current.RowVersion }]);
            Assert.False(blocked.Succeeded, "A tail larger than the supported limit must stay blocked.");
            Assert.Equal(beforeBlocked, await CaptureBoundaryAsync());
            return;
        }
        if (tenLaterIssues)
        {
            var batches = new List<int> { laterIssue };
            for (var i = 1; i < 9; i++)
                batches.Add(await PostIssueAsync(FixedToday.AddDays(1), 1m));
            batches.Add(await PostIssueAsync(FixedToday.AddDays(1), 2m));
            async Task<(decimal Quantity, decimal Value, decimal Balance, decimal Invoiced, string Status,
                string IssueCosts, int Facts, int Postings, int Runs, int Effects, int Settlements, int Adjustments)> CaptureManyIssueStateAsync()
            {
                await using var check = await _factory.CreateDbContextAsync();
                var state = await check.StockCostStates.SingleAsync();
                var histories = await check.IvTrxHistories.Where(h => batches.Contains(h.BatchNo)
                    && h.EntryRole == "ORIGINAL").ToArrayAsync();
                Assert.Equal(10, histories.Length);
                var active = await StockReplayValuationGenerationResolver.ResolveAsync(check, "DEMO", "HQ", histories);
                var costs = batches.Select(batch => Assert.Single(active[histories.Single(h => h.BatchNo == batch).Id]).CostAmount);
                return (state.OnHandBaseQty, state.InventoryValue, (await check.IvBalLocs.SingleAsync()).StdQty,
                    (await check.PoOrderDetails.SingleAsync()).InvoicedQty,
                    (await check.PoInvoices.SingleAsync(i => i.DocNo == savedInvoice.DocNo)).Status,
                    string.Join("|", costs.Select(c => c.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture))),
                    await check.StockValuationFacts.CountAsync(), await check.StockPostings.CountAsync(),
                    await check.StockReplayRuns.CountAsync(), await check.StockReplayEffects.CountAsync(),
                    await check.PurchaseReceiptCostSettlements.CountAsync(), await check.PurchaseCostAdjustments.CountAsync());
            }
            async Task AssertStateAsync(decimal expectedValue, string expectedCosts, decimal expectedInvoiced)
            {
                var state = await CaptureManyIssueStateAsync();
                Assert.Equal((7m, expectedValue, 7m, expectedInvoiced, expectedCosts),
                    (state.Quantity, state.Value, state.Balance, state.Invoiced, state.IssueCosts));
                await using var check = await _factory.CreateDbContextAsync();
                var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", first,
                    first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            }
            async Task InjectLastIssueFailureAsync(bool posting)
            {
                var beforeFailure = await CaptureManyIssueStateAsync();
                const string constraint = "TestRejectTenthInvoiceIssueReplay";
                var rejected = (posting ? 8.666666m : 8.333332m).ToString(System.Globalization.CultureInfo.InvariantCulture);
                await using (var db = await _factory.CreateDbContextAsync())
                    await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([MovementCode] <> N'ISSUE_OUT' OR [CostAmount] <> {rejected})");
                try
                {
                    var document = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
                    var key = new PoInvoiceKeyedRequest { DocNo = savedInvoice.DocNo!, RowVersion = document.RowVersion };
                    var result = posting ? await invoiceService.PostAsync([key]) : await invoiceService.RollbackAsync([key]);
                    Assert.False(result.Succeeded, "A failure on the last issue must abort the entire invoice replay.");
                }
                finally
                {
                    await using var db = await _factory.CreateDbContextAsync();
                    await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] DROP CONSTRAINT [{constraint}]");
                }
                Assert.Equal(beforeFailure, await CaptureManyIssueStateAsync());
                await using var check = await _factory.CreateDbContextAsync();
                await check.Database.OpenConnectionAsync();
                await using var command = check.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
            }
            const string originalCosts = "4.166667|4.166667|4.166667|4.166667|4.166667|4.166667|4.166667|4.166666|4.166667|8.333332";
            var postedCosts = invoicePrice == 11m
                ? "4.333333|4.333333|4.333333|4.333333|4.333333|4.333333|4.333334|4.333333|4.333334|8.666666"
                : "4.000000|4.000000|4.000000|4.000000|4.000000|4.000000|4.000000|4.000000|4.000000|8.000000";
            if (!postInvoiceBeforeIssue)
            {
                await using (var db = await _factory.CreateDbContextAsync())
                    if (db.Database.IsSqlServer()) await InjectLastIssueFailureAsync(posting: true);
                readCounter?.Start();
                var timer = System.Diagnostics.Stopwatch.StartNew();
                PoInvoiceOperationResult posted;
                if (concurrentIssuePost)
                {
                    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    async Task<PoInvoiceOperationResult> AttemptAsync()
                    {
                        await start.Task;
                        return await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                            { DocNo = savedInvoice.DocNo!, RowVersion = savedInvoice.Document!.RowVersion }]);
                    }
                    var attempts = new[] { AttemptAsync(), AttemptAsync() };
                    start.SetResult();
                    var completed = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(30));
                    posted = Assert.Single(completed.Where(r => r.Succeeded));
                    await using var check = await _factory.CreateDbContextAsync();
                    Assert.Equal(1, await check.StockPostings.CountAsync(p => p.SourceModule == "PROCUREMENT"
                        && p.SourceDocumentType == "PO_INVOICE" && p.SourceDocumentId == savedInvoice.DocNo
                        && p.PostingRole == "PRIMARY" && p.SealedAtUtc != null));
                    var replay = await check.StockReplayRuns.SingleAsync(r => r.RootDocumentId == savedInvoice.DocNo);
                    Assert.Equal(10, replay.AffectedHistoryCount);
                    Assert.Equal(20, await check.StockReplayEffects.CountAsync(e => e.ReplayRunId == replay.Id));
                }
                else
                    posted = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                        { DocNo = savedInvoice.DocNo!, RowVersion = savedInvoice.Document!.RowVersion }]);
                timer.Stop();
                var postReads = readCounter?.Stop();
                Assert.True(posted.Succeeded, posted.ErrorMessage);
                if (readCounter is not null)
                    Console.WriteLine($"10-issue invoice post, including planning: {timer.ElapsedMilliseconds} ms, EF read commands: {postReads}");
            }
            await AssertStateAsync(invoicePrice == 11m ? 30.333335m : 28m, postedCosts, 3m);
            if (damageIssueAudit)
            {
                var beforeDamage = await CaptureManyIssueStateAsync();
                long effectId;
                long? priorId;
                await using (var check = await _factory.CreateDbContextAsync())
                {
                    var effect = await check.StockReplayEffects.Where(e => e.EffectKind == "PO_INVOICE_ISSUE_REPRICE")
                        .OrderByDescending(e => e.Id).FirstAsync();
                    effectId = effect.Id;
                    priorId = effect.OriginalEntityId;
                    await check.StockReplayEffects.Where(e => e.Id == effectId)
                        .ExecuteUpdateAsync(u => u.SetProperty(e => e.OriginalEntityId, (long?)null));
                }
                try
                {
                    await using (var check = await _factory.CreateDbContextAsync())
                    {
                        var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                        var error = await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", first,
                            first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None);
                        Assert.Contains("invoice issue correction", error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                        Assert.Empty(check.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>());
                    }
                    var current = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
                    var rejected = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                        { DocNo = savedInvoice.DocNo!, RowVersion = current.RowVersion }]);
                    Assert.False(rejected.Succeeded, "Damaged later issue evidence must block invoice rollback.");
                    await using var statusCheck = await _factory.CreateDbContextAsync();
                    Assert.Equal(PoInvoiceStatuses.Posted, (await statusCheck.PoInvoices.SingleAsync(i => i.DocNo == savedInvoice.DocNo)).Status);
                    Assert.Equal(3m, (await statusCheck.PoOrderDetails.SingleAsync()).InvoicedQty);
                }
                finally
                {
                    await using var check = await _factory.CreateDbContextAsync();
                    await check.StockReplayEffects.Where(e => e.Id == effectId)
                        .ExecuteUpdateAsync(u => u.SetProperty(e => e.OriginalEntityId, priorId));
                }
                Assert.Equal(beforeDamage, await CaptureManyIssueStateAsync());
            }
            await using (var db = await _factory.CreateDbContextAsync())
                if (db.Database.IsSqlServer()) await InjectLastIssueFailureAsync(posting: false);
            var documentNow = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            readCounter?.Start();
            var rollbackTimer = System.Diagnostics.Stopwatch.StartNew();
            PoInvoiceOperationResult manyRollback;
            if (concurrentIssuePost)
            {
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task<PoInvoiceOperationResult> AttemptRollbackAsync()
                {
                    await start.Task;
                    return await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                        { DocNo = savedInvoice.DocNo!, RowVersion = documentNow.RowVersion }]);
                }
                var attempts = new[] { AttemptRollbackAsync(), AttemptRollbackAsync() };
                start.SetResult();
                var completed = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(30));
                manyRollback = Assert.Single(completed.Where(r => r.Succeeded));
                await using var check = await _factory.CreateDbContextAsync();
                var reversalRoot = await check.StockPostings.SingleAsync(p => p.SourceModule == "PROCUREMENT"
                    && p.SourceDocumentType == "PO_INVOICE" && p.SourceDocumentId == savedInvoice.DocNo
                    && p.PostingRole == "REVERSAL" && p.SealedAtUtc != null);
                var replay = await check.StockReplayRuns.SingleAsync(r => r.RootStockPostingId == reversalRoot.Id);
                Assert.Equal(10, replay.AffectedHistoryCount);
                Assert.Equal(20, await check.StockReplayEffects.CountAsync(e => e.ReplayRunId == replay.Id));
            }
            else
                manyRollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                    { DocNo = savedInvoice.DocNo!, RowVersion = documentNow.RowVersion }]);
            rollbackTimer.Stop();
            var rollbackReads = readCounter?.Stop();
            Assert.True(manyRollback.Succeeded, manyRollback.ErrorMessage);
            if (readCounter is not null)
                Console.WriteLine($"10-issue invoice rollback, including planning: {rollbackTimer.ElapsedMilliseconds} ms, EF read commands: {rollbackReads}");
            await AssertStateAsync(29.166666m, originalCosts, 0m);
            documentNow = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var manyRepost = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = documentNow.RowVersion }]);
            Assert.True(manyRepost.Succeeded, manyRepost.ErrorMessage);
            await AssertStateAsync(invoicePrice == 11m ? 30.333335m : 28m, postedCosts, 3m);
            documentNow = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var manyRerollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = documentNow.RowVersion }]);
            Assert.True(manyRerollback.Succeeded, manyRerollback.ErrorMessage);
            await AssertStateAsync(29.166666m, originalCosts, 0m);
            return;
        }
        if (twoLaterIssues)
        {
            var secondIssue = await PostIssueAsync(FixedToday.AddDays(1), 2m);
            async Task<(decimal Quantity, decimal Value, decimal Balance, decimal Invoiced, string Status,
                decimal FirstIssue, decimal SecondIssue, int Facts, int Postings, int Runs, int Effects,
                int Settlements, int Adjustments)> CaptureTwoIssueStateAsync()
            {
                await using var check = await _factory.CreateDbContextAsync();
                var state = await check.StockCostStates.SingleAsync();
                var histories = await check.IvTrxHistories.Where(h =>
                    (h.BatchNo == laterIssue || h.BatchNo == secondIssue) && h.EntryRole == "ORIGINAL").ToArrayAsync();
                Assert.Equal(2, histories.Length);
                var active = await StockReplayValuationGenerationResolver.ResolveAsync(check, "DEMO", "HQ", histories);
                var firstHistory = histories.Single(h => h.BatchNo == laterIssue);
                var secondHistory = histories.Single(h => h.BatchNo == secondIssue);
                return (state.OnHandBaseQty, state.InventoryValue, (await check.IvBalLocs.SingleAsync()).StdQty,
                    (await check.PoOrderDetails.SingleAsync()).InvoicedQty,
                    (await check.PoInvoices.SingleAsync(i => i.DocNo == savedInvoice.DocNo)).Status,
                    Assert.Single(active[firstHistory.Id]).CostAmount, Assert.Single(active[secondHistory.Id]).CostAmount,
                    await check.StockValuationFacts.CountAsync(), await check.StockPostings.CountAsync(),
                    await check.StockReplayRuns.CountAsync(), await check.StockReplayEffects.CountAsync(),
                    await check.PurchaseReceiptCostSettlements.CountAsync(), await check.PurchaseCostAdjustments.CountAsync());
            }
            async Task AssertTwoIssueStateAsync(decimal expectedValue, decimal firstCost, decimal secondCost, decimal expectedInvoiced)
            {
                var state = await CaptureTwoIssueStateAsync();
                Assert.Equal((15m, expectedValue, 15m, expectedInvoiced, firstCost, secondCost),
                    (state.Quantity, state.Value, state.Balance, state.Invoiced, state.FirstIssue, state.SecondIssue));
                await using var check = await _factory.CreateDbContextAsync();
                var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", first,
                    first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            }
            async Task InjectSecondIssueFailureAsync(bool posting)
            {
                var beforeFailure = await CaptureTwoIssueStateAsync();
                const string constraint = "TestRejectSecondInvoiceIssueReplay";
                var rejected = (posting ? 8.666666m : 8.333334m).ToString(System.Globalization.CultureInfo.InvariantCulture);
                await using (var db = await _factory.CreateDbContextAsync())
                    await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([MovementCode] <> N'ISSUE_OUT' OR [CostAmount] <> {rejected})");
                try
                {
                    var document = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
                    var key = new PoInvoiceKeyedRequest { DocNo = savedInvoice.DocNo!, RowVersion = document.RowVersion };
                    var result = posting ? await invoiceService.PostAsync([key]) : await invoiceService.RollbackAsync([key]);
                    Assert.False(result.Succeeded, "A failure on the second issue must abort the entire invoice replay.");
                }
                finally
                {
                    await using var db = await _factory.CreateDbContextAsync();
                    await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] DROP CONSTRAINT [{constraint}]");
                }
                Assert.Equal(beforeFailure, await CaptureTwoIssueStateAsync());
                await using var check = await _factory.CreateDbContextAsync();
                await check.Database.OpenConnectionAsync();
                await using var command = check.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
            }
            if (!postInvoiceBeforeIssue)
            {
                await using (var db = await _factory.CreateDbContextAsync())
                    if (db.Database.IsSqlServer()) await InjectSecondIssueFailureAsync(posting: true);
                var posted = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                    { DocNo = savedInvoice.DocNo!, RowVersion = savedInvoice.Document!.RowVersion }]);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
            }
            await AssertTwoIssueStateAsync(invoicePrice == 11m ? 65.000001m : 60m,
                invoicePrice == 11m ? 4.333333m : 4m, invoicePrice == 11m ? 8.666666m : 8m, 3m);
            await using (var db = await _factory.CreateDbContextAsync())
                if (db.Database.IsSqlServer()) await InjectSecondIssueFailureAsync(posting: false);
            var current = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var rolledBack = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = current.RowVersion }]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
            await AssertTwoIssueStateAsync(62.499999m, 4.166667m, 8.333334m, 0m);
            current = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var reposted = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = current.RowVersion }]);
            Assert.True(reposted.Succeeded, reposted.ErrorMessage);
            await AssertTwoIssueStateAsync(invoicePrice == 11m ? 65.000001m : 60m,
                invoicePrice == 11m ? 4.333333m : 4m, invoicePrice == 11m ? 8.666666m : 8m, 3m);
            current = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var rerolledBack = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = current.RowVersion }]);
            Assert.True(rerolledBack.Succeeded, rerolledBack.ErrorMessage);
            await AssertTwoIssueStateAsync(62.499999m, 4.166667m, 8.333334m, 0m);
            return;
        }
        if (postInvoiceBeforeIssue)
        {
            var current = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var rolledBack = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = current.RowVersion }]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((17m, 70.833333m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(17m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == laterIssue && h.EntryRole == "ORIGINAL");
            var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
            Assert.Equal(4.166667m, Assert.Single(active[history.Id]).CostAmount);
            var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            return;
        }
        if (changeReceiptTime || changeReceiptCost)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var grHistoryId = await db.IvTrxHistories.Where(h => h.BatchNo == gr.BatchNo)
                .Select(h => h.Id).SingleAsync();
            if (changeReceiptTime)
                await db.StockValuationFacts.Where(f => f.InventoryHistoryId == grHistoryId)
                    .ExecuteUpdateAsync(u => u.SetProperty(f => f.EffectiveAt, FixedToday.AddHours(1)));
            if (changeReceiptCost)
                await db.StockValuationFacts.Where(f => f.InventoryHistoryId == grHistoryId)
                    .ExecuteUpdateAsync(u => u.SetProperty(f => f.CostAmount, 31m)
                        .SetProperty(f => f.BaseCostAmount, 31m));
        }
        if (changeCostPolicy)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var policy = await db.StockCostPolicyRevisions.SingleAsync();
            policy.EffectiveTo = FixedToday.AddDays(1);
            db.StockCostPolicyRevisions.Add(new StockCostPolicyRevision
            {
                CompanyCode = "DEMO", BranchCode = "HQ", CostMethod = StockCostMethods.Standard,
                EffectiveFrom = FixedToday.AddDays(1), Status = StockCostPolicyStatuses.Active,
                ApprovedBy = "TEST", ApprovedAtUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }
        var before = await CaptureAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (enabled && (consumedBeforeInvoice || expectIssueReplay) && db.Database.IsSqlServer())
            {
                var connectionString = Environment.GetEnvironmentVariable(IvMultiWacReceiptSqlServerTests.ConnectionEnvironment)!;
                await using var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
                await connection.OpenAsync();
                await using var transaction = (Microsoft.Data.SqlClient.SqlTransaction)await connection.BeginTransactionAsync();
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND PONo = @po";
                command.Parameters.AddWithValue("@company", "DEMO");
                command.Parameters.AddWithValue("@branch", "HQ");
                command.Parameters.AddWithValue("@po", po.PoNo);
                Assert.NotNull(await command.ExecuteScalarAsync());
                try
                {
                    var busy = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                        { DocNo = savedInvoice.DocNo!, RowVersion = savedInvoice.Document!.RowVersion }])
                        .WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.False(busy.Succeeded);
                    Assert.Contains("busy", busy.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
                }
                finally
                {
                    await transaction.RollbackAsync();
                }
                Assert.Equal(before, await CaptureAsync());
            }
        }
        await using (var db = await _factory.CreateDbContextAsync())
            if (expectIssueReplay && db.Database.IsSqlServer())
                await InjectInvoiceFailureAsync(posting: true);
        var result = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
            { DocNo = savedInvoice.DocNo!, RowVersion = savedInvoice.Document!.RowVersion }]);
        if (!enabled || !consumedBeforeInvoice && !expectIssueReplay || changeAfterPlanning || changeCostPolicy || changeReceiptTime || changeReceiptCost)
        {
            Assert.False(result.Succeeded, "An unsupported historical invoice must remain blocked.");
            Assert.Equal(before, await CaptureAsync());
            return;
        }
        Assert.True(result.Succeeded, result.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync();
            var expectedValue = expectIssueReplay ? fullDepletion ? 0m : invoicePrice == 11m ? 73.666667m : 68m : before.Value;
            Assert.Equal((before.Quantity, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
            var adjustment = await db.PurchaseCostAdjustments.SingleAsync(a => a.SourceDocumentNo == savedInvoice.DocNo);
            var total = (invoicePrice - 10m) * 3m;
            Assert.Equal((expectIssueReplay ? total : 0m, expectIssueReplay ? 0m : total),
                (adjustment.InventoryAdjustmentAmount, adjustment.ConsumedVarianceAmount));
            var fact = await db.StockValuationFacts.SingleAsync(f => f.Id == adjustment.InventoryAdjustmentFactId);
            Assert.Equal(expectIssueReplay ? Math.Abs(total) : 0m, fact.CostAmount);
            if (expectIssueReplay)
            {
                var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == laterIssue && h.EntryRole == "ORIGINAL");
                var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
                var expectedIssue = fullDepletion ? invoicePrice == 11m ? 78m : 72m
                    : invoicePrice == 11m ? 4.333333m : 4m;
                Assert.Equal(expectedIssue, Assert.Single(active[history.Id]).CostAmount);
            }
            var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            var snapshot = Assert.Single(db.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()).Entity;
            var line = Assert.Single(snapshot.Lines);
            Assert.Equal((state.OnHandBaseQty, state.InventoryValue), (line.ClosingQty, line.ClosingValue));
        }
        if (damageIssueAudit)
        {
            long effectId;
            long? priorId;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var effect = await db.StockReplayEffects.FirstAsync(e => e.EffectKind == "PO_INVOICE_ISSUE_REPRICE");
                effectId = effect.Id;
                priorId = effect.OriginalEntityId;
                await db.StockReplayEffects.Where(e => e.Id == effectId)
                    .ExecuteUpdateAsync(u => u.SetProperty(e => e.OriginalEntityId, (long?)null));
            }
            try
            {
                await using (var db = await _factory.CreateDbContextAsync())
                {
                    var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                    var error = await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                        first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None);
                    Assert.Contains("invoice issue correction", error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                    Assert.Empty(db.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>());
                }
                var current = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
                var rejected = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                    { DocNo = savedInvoice.DocNo!, RowVersion = current.RowVersion }]);
                Assert.False(rejected.Succeeded, "Damaged issue replay evidence must block invoice rollback.");
                await using var check = await _factory.CreateDbContextAsync();
                Assert.Equal(PoInvoiceStatuses.Posted, (await check.PoInvoices.SingleAsync(i => i.DocNo == savedInvoice.DocNo)).Status);
                Assert.Equal(3m, (await check.PoOrderDetails.SingleAsync()).InvoicedQty);
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.StockReplayEffects.Where(e => e.Id == effectId)
                    .ExecuteUpdateAsync(u => u.SetProperty(e => e.OriginalEntityId, priorId));
            }
        }
        if (rollbackIssueFirst)
        {
            var issueRollback = await issue.RollbackAsync([laterIssue]);
            Assert.True(issueRollback.Succeeded, issueRollback.ErrorMessage);
            var currentInvoice = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var invoiceRollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = currentInvoice.RowVersion }]);
            Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((18m, 75m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(18m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            return;
        }
        await using (var db = await _factory.CreateDbContextAsync())
            if (expectIssueReplay && db.Database.IsSqlServer())
                await InjectInvoiceFailureAsync(posting: false);
        var invoice = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
        var rollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
            { DocNo = savedInvoice.DocNo!, RowVersion = invoice.RowVersion }]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        var after = await CaptureAsync();
        Assert.Equal((before.Quantity, before.Value, before.Balance, before.IssueValue, 0m),
            (after.Quantity, after.Value, after.Balance, after.IssueValue, after.Invoiced));
        if (expectIssueReplay)
        {
            invoice = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var repost = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = invoice.RowVersion }]);
            Assert.True(repost.Succeeded, repost.ErrorMessage);
            var replayed = await CaptureAsync();
            Assert.Equal((before.Quantity, fullDepletion ? 0m : invoicePrice == 11m ? 73.666667m : 68m,
                fullDepletion ? invoicePrice == 11m ? 78m : 72m : invoicePrice == 11m ? 4.333333m : 4m),
                (replayed.Quantity, replayed.Value, replayed.IssueValue));
            invoice = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
            var rerollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                { DocNo = savedInvoice.DocNo!, RowVersion = invoice.RowVersion }]);
            Assert.True(rerollback.Succeeded, rerollback.ErrorMessage);
            var restored = await CaptureAsync();
            Assert.Equal((before.Quantity, before.Value, before.Balance, before.IssueValue, 0m),
                (restored.Quantity, restored.Value, restored.Balance, restored.IssueValue, restored.Invoiced));
        }

        async Task InjectInvoiceFailureAsync(bool posting)
        {
            var snapshot = await CaptureAsync();
            const string constraint = "TestRejectInvoiceIssueReplay";
            var rejectedCost = (posting ? fullDepletion ? invoicePrice == 11m ? 78m : 72m
                    : invoicePrice == 11m ? 4.333333m : 4m : before.IssueValue)
                .ToString(System.Globalization.CultureInfo.InvariantCulture);
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([MovementCode] <> N'ISSUE_OUT' OR [CostAmount] <> {rejectedCost})");
            try
            {
                var document = (await invoiceService.GetAsync(savedInvoice.DocNo!)).Document!;
                var key = new PoInvoiceKeyedRequest { DocNo = savedInvoice.DocNo!, RowVersion = document.RowVersion };
                var rejected = posting ? await invoiceService.PostAsync([key]) : await invoiceService.RollbackAsync([key]);
                Assert.False(rejected.Succeeded, "A database failure must abort the entire invoice replay.");
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] DROP CONSTRAINT [{constraint}]");
            }
            Assert.Equal(snapshot, await CaptureAsync());
            await using var check = await _factory.CreateDbContextAsync();
            await check.Database.OpenConnectionAsync();
            await using var command = check.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }

        async Task<(decimal Quantity, decimal Value, decimal Balance, decimal IssueValue,
            decimal Invoiced, decimal InvoiceNet, string InvoiceStatus, int Postings, int Facts, int Settlements, int Adjustments)> CaptureAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == laterIssue && h.EntryRole == "ORIGINAL");
            var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
            return (state.OnHandBaseQty, state.InventoryValue, (await db.IvBalLocs.SingleAsync()).StdQty,
                Assert.Single(active[history.Id]).CostAmount, (await db.PoOrderDetails.SingleAsync()).InvoicedQty,
                (await db.PoInvoiceDetails.SingleAsync(d => d.DocNo == savedInvoice.DocNo)).NetAmount,
                (await db.PoInvoices.SingleAsync(i => i.DocNo == savedInvoice.DocNo)).Status,
                await db.StockPostings.CountAsync(),
                await db.StockValuationFacts.CountAsync(), await db.PurchaseReceiptCostSettlements.CountAsync(),
                await db.PurchaseCostAdjustments.CountAsync());
        }
    }

    private sealed class ReplayReadCounter : DbCommandInterceptor
    {
        private int _enabled;
        private int _reads;

        internal void Start()
        {
            Interlocked.Exchange(ref _reads, 0);
            Volatile.Write(ref _enabled, 1);
        }

        internal int Stop()
        {
            Volatile.Write(ref _enabled, 0);
            return Volatile.Read(ref _reads);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _enabled) == 1)
                Interlocked.Increment(ref _reads);
            return ValueTask.FromResult(result);
        }
    }

    private async Task<IvMultiWacReceiptSqlServerTests.ReceiptBatchLockBarrier> PreparePurchaseReplaySqlFixtureAsync(
        ReplayReadCounter? readCounter = null, SaveChangesInterceptor? saveFailure = null,
        DbCommandInterceptor? commandInterceptor = null)
    {
        var connectionString = Environment.GetEnvironmentVariable(IvMultiWacReceiptSqlServerTests.ConnectionEnvironment)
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
        if (readCounter is not null)
            options.AddInterceptors(readCounter);
        if (saveFailure is not null)
            options.AddInterceptors(saveFailure);
        if (commandInterceptor is not null)
            options.AddInterceptors(commandInterceptor);
        _factory = new TestDbContextFactory(options.Options);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();
        await InitializeAsync();
        return barrier;
    }

    private async Task ExerciseMiscReceiptBeforeInvoicedGoodsAsync(
        decimal receiptUnitCost, decimal repricedIssueCost, decimal repricedValue, decimal invoiceUnitPrice = 10m,
        string? damage = null, IvMultiWacReceiptSqlServerTests.ReceiptBatchLockBarrier? contentionBarrier = null,
        bool testQaHold = false, bool rollbackInvoiceFirst = false, bool allowFullyCapitalizedVariance = false,
        decimal priorIssueQuantity = 0m, bool testBackdatedInvoicePosting = false,
        bool invoiceBeforeReceiptAfterIssue = false, string? testBackdatedCreditNote = null,
        bool allowPartialVariance = false, bool damagePurchaseGeneration = false, bool lotControlled = false,
        bool testZeroOriginalVariance = false, bool testLegacyWithoutZeroAnchor = false,
        bool testZeroInvoiceOnly = false, string? cdnReplayCase = null)
    {
        await EnsureActiveStockLedgerAsync();
        if (lotControlled)
        {
            await using var setup = await _factory.CreateDbContextAsync();
            (await setup.IvStockMasters.SingleAsync(x => x.ICode == "A100")).LotControl = true;
            await setup.SaveChangesAsync();
        }
        var receipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday.AddDays(1),
            enableBackdatedReplay: true);
        IvMiscReceiptSaveRequest MiscRequest(DateTime date, decimal quantity, decimal unitCost) => new()
        {
            TrxDate = date, RefNo = "AUTO",
            Lines = [new IvMiscReceiptLineRequest
            {
                ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", ToLotNo = lotControlled ? "LOT-1" : null, Quantity = quantity,
                UnitPrice = unitCost, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", Reason = "ADJ", ExpiryDate = lotControlled ? FixedToday.AddYears(1) : null
            }]
        };
        var hasCanceledIssue = cdnReplayCase is "canceled-post" or "canceled-rollback" or "canceled-damaged"
            or "canceled-sameday" or "canceled-later-note" or "canceled-later-partial" or "canceled-later-damaged"
            or "canceled-later-consumed" or "canceled-later-consumed-disabled" or "canceled-later-nextday";
        var laterConsumedNote = cdnReplayCase is "canceled-later-consumed" or "canceled-later-consumed-disabled";
        var laterSupportedNote = cdnReplayCase is "canceled-later-note" or "canceled-later-nextday" or "canceled-later-partial";
        var opening = await receipt.SaveNewAsync(MiscRequest(FixedToday.AddDays(-5),
            hasCanceledIssue ? 3m : 15m, hasCanceledIssue ? 1m : 3m));
        Assert.True(opening.Succeeded, opening.ErrorMessage);
        var openingPost = await receipt.PostAsync([opening.BatchNo]);
        Assert.True(openingPost.Succeeded, openingPost.ErrorMessage);

        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        var goods = CreateGrSut(withLedger: true, enableBackdatedReplay: true);
        var later = await goods.SaveNewAsync(GrRequest(po, recvQty: 3m, lotNo: lotControlled ? "LOT-1" : null));
        Assert.True(later.Succeeded, later.ErrorMessage);
        var goodsPost = await goods.PostAsync([later.BatchNo]);
        Assert.True(goodsPost.Succeeded, goodsPost.ErrorMessage);

        int pileId;
        await using (var db = await _factory.CreateDbContextAsync())
            pileId = (await db.IvBalLocs.SingleAsync()).Id;
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(_factory, FixedToday.AddDays(1),
            enableBackdatedReplay: cdnReplayCase != "canceled-later-consumed-disabled");
        int? priorIssueBatchNo = null, priorIssueHistoryId = null;
        if (priorIssueQuantity > 0m)
        {
            var earlierIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday,
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    FrLotNo = lotControlled ? "LOT-1" : string.Empty, Quantity = priorIssueQuantity, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", UnitPrice = 3m
                }]
            });
            Assert.True(earlierIssue.Succeeded, earlierIssue.ErrorMessage);
            var issuedBeforeInvoice = await issue.PostAsync([earlierIssue.BatchNo]);
            Assert.True(issuedBeforeInvoice.Succeeded, issuedBeforeInvoice.ErrorMessage);
            priorIssueBatchNo = earlierIssue.BatchNo;
            await using var db = await _factory.CreateDbContextAsync();
            priorIssueHistoryId = await db.IvTrxHistories.Where(h => h.BatchNo == earlierIssue.BatchNo)
                .Select(h => h.Id).SingleAsync();
        }
        var invoiceService = CreatePiSut();
        var savedInvoice = await invoiceService.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice, DocDate = FixedToday, VendorCode = "SUP01",
            InvNo = "SUP-MR-REPLAY", Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
            Lines = [new PoInvoiceLineRequest
            {
                ICode = "A100", IDesc = "Stock A", Qty = 3m, UnitPrice = invoiceUnitPrice,
                SellingUom = "EA", PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo, TaxGroup = "SR", ItemGlCode = "GLPUR"
            }]
        });
        Assert.True(savedInvoice.Succeeded, savedInvoice.ErrorMessage);
        var piDocNo = savedInvoice.DocNo!;
        if (testBackdatedInvoicePosting)
        {
            var laterIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday.AddDays(1),
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    FrLotNo = lotControlled ? "LOT-1" : string.Empty, Quantity = 1m, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", UnitPrice = 3m
                }]
            });
            Assert.True(laterIssue.Succeeded, laterIssue.ErrorMessage);
            var issuePost = await issue.PostAsync([laterIssue.BatchNo]);
            Assert.True(issuePost.Succeeded, issuePost.ErrorMessage);
            var before = await EvidenceCountsAsync();
            var blocked = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
            {
                DocNo = piDocNo, RowVersion = savedInvoice.Document!.RowVersion
            }]);
            Assert.False(blocked.Succeeded, "A backdated PI must not leave a later issue at its old cost.");
            Assert.Equal(before, await EvidenceCountsAsync());
            long laterFactId;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var laterHistory = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == laterIssue.BatchNo);
                laterFactId = (await db.StockValuationFacts.SingleAsync(f => f.InventoryHistoryId == laterHistory.Id)).Id;
                var openingHistory = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == opening.BatchNo);
                var unrelatedFactId = (await db.StockValuationFacts.SingleAsync(f => f.InventoryHistoryId == openingHistory.Id)).Id;
                await db.StockValuationFacts.Where(f => f.Id == laterFactId)
                    .ExecuteUpdateAsync(update => update.SetProperty(f => f.ReversesValuationFactId, unrelatedFactId));
            }
            try
            {
                var damaged = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                {
                    DocNo = piDocNo, RowVersion = savedInvoice.Document!.RowVersion
                }]);
                Assert.False(damaged.Succeeded, "Damaged cost evidence must not hide an active stock issue.");
                Assert.Equal(before, await EvidenceCountsAsync());
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.StockValuationFacts.Where(f => f.Id == laterFactId)
                    .ExecuteUpdateAsync(update => update.SetProperty(f => f.ReversesValuationFactId, (long?)null));
            }
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var state = await db.StockCostStates.SingleAsync();
                Assert.Equal((17m, 70.833333m), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(17m, (await db.IvBalLocs.SingleAsync()).StdQty);
                Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
                Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(i => i.DocNo == piDocNo)).Status);
                Assert.Empty(await db.PurchaseReceiptCostSettlements.Where(s => s.PiDocNo == piDocNo).ToArrayAsync());
                Assert.Empty(await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentNo == piDocNo).ToArrayAsync());
            }
            var issueRollback = await issue.RollbackAsync([laterIssue.BatchNo]);
            Assert.True(issueRollback.Succeeded, issueRollback.ErrorMessage);
            var retryInvoice = (await invoiceService.GetAsync(piDocNo)).Document!;
            var posted = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
            {
                DocNo = piDocNo, RowVersion = retryInvoice.RowVersion
            }]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var state = await db.StockCostStates.SingleAsync();
                Assert.Equal((18m, 78m), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(3m, (await db.PurchaseCostAdjustments.SingleAsync(a => a.SourceDocumentNo == piDocNo)).InventoryAdjustmentAmount);
            }
            retryInvoice = (await invoiceService.GetAsync(piDocNo)).Document!;
            var postedRollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
            {
                DocNo = piDocNo, RowVersion = retryInvoice.RowVersion
            }]);
            Assert.True(postedRollback.Succeeded, postedRollback.ErrorMessage);
            var rolledBackGoods = await goods.RollbackAsync([later.BatchNo]);
            Assert.True(rolledBackGoods.Succeeded, rolledBackGoods.ErrorMessage);
            await using var final = await _factory.CreateDbContextAsync();
            var finalState = await final.StockCostStates.SingleAsync();
            Assert.Equal((15m, 45m), (finalState.OnHandBaseQty, finalState.InventoryValue));
            Assert.Equal(15m, (await final.IvBalLocs.SingleAsync()).StdQty);
            return;
        }
        var postedInvoice = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
        {
            DocNo = piDocNo, RowVersion = savedInvoice.Document!.RowVersion
        }]);
        Assert.True(postedInvoice.Succeeded, postedInvoice.ErrorMessage);

        if (testZeroOriginalVariance)
        {
            long anchorId;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var adjustment = await db.PurchaseCostAdjustments.SingleAsync(a => a.SourceDocumentNo == piDocNo);
                var total = (invoiceUnitPrice - 10m) * 3m;
                Assert.Equal((0m, total), (adjustment.InventoryAdjustmentAmount, adjustment.ConsumedVarianceAmount));
                anchorId = Assert.IsType<long>(adjustment.InventoryAdjustmentFactId);
                var anchor = await db.StockValuationFacts.SingleAsync(f => f.Id == anchorId);
                Assert.Equal((0m, Math.Sign(total)), (anchor.CostAmount, anchor.Direction));
                if (testLegacyWithoutZeroAnchor)
                {
                    var previousFactId = await db.StockValuationFacts.Where(f => f.InventoryHistoryId == priorIssueHistoryId)
                        .Select(f => f.Id).SingleAsync();
                    await db.StockCostStates.ExecuteUpdateAsync(u => u.SetProperty(s => s.LastValuationFactId, previousFactId));
                    await db.PurchaseCostAdjustments.Where(a => a.Id == adjustment.Id)
                        .ExecuteUpdateAsync(u => u.SetProperty(a => a.InventoryAdjustmentFactId, (long?)null));
                    await db.StockValuationFacts.Where(f => f.Id == anchorId).ExecuteDeleteAsync();
                }
            }
            var laterReceipt = await receipt.SaveNewAsync(MiscRequest(FixedToday.AddDays(1), 2m, 10m));
            Assert.True(laterReceipt.Succeeded, laterReceipt.ErrorMessage);
            var laterPost = await receipt.PostAsync([laterReceipt.BatchNo]);
            Assert.True(laterPost.Succeeded, laterPost.ErrorMessage);
            var laterIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday.AddDays(1),
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    FrLotNo = lotControlled ? "LOT-1" : string.Empty, Quantity = 1m, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", UnitPrice = 10m
                }]
            });
            Assert.True(laterIssue.Succeeded, laterIssue.ErrorMessage);
            var laterIssuePost = await issue.PostAsync([laterIssue.BatchNo]);
            Assert.True(laterIssuePost.Succeeded, laterIssuePost.ErrorMessage);
            var earlierReceipt = await receipt.SaveNewAsync(MiscRequest(FixedToday.AddDays(-2), 5m, 10m));
            Assert.True(earlierReceipt.Succeeded, earlierReceipt.ErrorMessage);
            if (testLegacyWithoutZeroAnchor)
            {
                var before = await EvidenceCountsAsync();
                var blocked = await receipt.PostAsync([earlierReceipt.BatchNo]);
                Assert.False(blocked.Succeeded, "A legacy variance with no original stock-value fact needs separate replay authority.");
                Assert.Equal(before, await EvidenceCountsAsync());
                await using var db = await _factory.CreateDbContextAsync();
                var state = await db.StockCostStates.SingleAsync();
                Assert.Equal((1m, 10m), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Null((await db.PurchaseCostAdjustments.SingleAsync(a => a.SourceDocumentNo == piDocNo)).InventoryAdjustmentFactId);
                return;
            }

            if (testZeroInvoiceOnly)
            {
                var zeroIssueRollback = await issue.RollbackAsync([laterIssue.BatchNo]);
                Assert.True(zeroIssueRollback.Succeeded, zeroIssueRollback.ErrorMessage);
                await using (var db = await _factory.CreateDbContextAsync())
                    await db.PurchaseCostAdjustments.Where(a => a.InventoryAdjustmentFactId == anchorId)
                        .ExecuteUpdateAsync(u => u.SetProperty(a => a.ItemCode, "DAMAGED"));
                try
                {
                    var before = await EvidenceCountsAsync();
                    var blocked = await receipt.RollbackAsync([laterReceipt.BatchNo]);
                    Assert.False(blocked.Succeeded, "A damaged earlier invoice must block the later receipt rollback.");
                    Assert.Equal(before, await EvidenceCountsAsync());
                }
                finally
                {
                    await using var db = await _factory.CreateDbContextAsync();
                    await db.PurchaseCostAdjustments.Where(a => a.InventoryAdjustmentFactId == anchorId)
                        .ExecuteUpdateAsync(u => u.SetProperty(a => a.ItemCode, "A100"));
                }
                var zeroReceiptRollback = await receipt.RollbackAsync([laterReceipt.BatchNo]);
                Assert.True(zeroReceiptRollback.Succeeded, zeroReceiptRollback.ErrorMessage);
                var document = (await invoiceService.GetAsync(piDocNo)).Document!;
                var reversed = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                    { DocNo = piDocNo, RowVersion = document.RowVersion }]);
                Assert.True(reversed.Succeeded, reversed.ErrorMessage);
                await using (var db = await _factory.CreateDbContextAsync())
                {
                    var undo = await db.StockValuationFacts.SingleAsync(f => f.ReversesValuationFactId == anchorId);
                    Assert.Equal((0m, -Math.Sign(invoiceUnitPrice - 10m)), (undo.CostAmount, undo.Direction));
                    var state = await db.StockCostStates.SingleAsync();
                    Assert.Equal((0m, 0m), (state.OnHandBaseQty, state.InventoryValue));
                    Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
                }
                var zeroPriorRollback = await issue.RollbackAsync([priorIssueBatchNo!.Value]);
                Assert.True(zeroPriorRollback.Succeeded, zeroPriorRollback.ErrorMessage);
                var zeroGrRollback = await goods.RollbackAsync([later.BatchNo]);
                Assert.True(zeroGrRollback.Succeeded, zeroGrRollback.ErrorMessage);
                return;
            }

            for (var iteration = 0; iteration < 2; iteration++)
            {
                var posted = await receipt.PostAsync([earlierReceipt.BatchNo]);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
                await AssertZeroVarianceStateAsync(true);
                var rolledBack = await receipt.RollbackAsync([earlierReceipt.BatchNo]);
                Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
                await AssertZeroVarianceStateAsync(false);
            }
            if (rollbackInvoiceFirst)
            {
                var posted = await receipt.PostAsync([earlierReceipt.BatchNo]);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
                await AssertZeroVarianceStateAsync(true);
                var document = (await invoiceService.GetAsync(piDocNo)).Document!;
                var blocked = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                    { DocNo = piDocNo, RowVersion = document.RowVersion }]);
                Assert.False(blocked.Succeeded, "Invoice rollback must not leave a later issue at its old cost.");
                await AssertZeroVarianceStateAsync(true);
            }
            var issueRollback = await issue.RollbackAsync([laterIssue.BatchNo]);
            Assert.True(issueRollback.Succeeded, issueRollback.ErrorMessage);
            var laterRollback = await receipt.RollbackAsync([laterReceipt.BatchNo]);
            Assert.True(laterRollback.Succeeded, laterRollback.ErrorMessage);
            var zeroInvoiceDocument = (await invoiceService.GetAsync(piDocNo)).Document!;
            var zeroInvoiceRollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                { DocNo = piDocNo, RowVersion = zeroInvoiceDocument.RowVersion }]);
            Assert.True(zeroInvoiceRollback.Succeeded, zeroInvoiceRollback.ErrorMessage);
            if (rollbackInvoiceFirst)
            {
                var receiptRollback = await receipt.RollbackAsync([earlierReceipt.BatchNo]);
                Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
            }
            var previousIssueRollback = await issue.RollbackAsync([priorIssueBatchNo!.Value]);
            Assert.True(previousIssueRollback.Succeeded, previousIssueRollback.ErrorMessage);
            var zeroGoodsRollback = await goods.RollbackAsync([later.BatchNo]);
            Assert.True(zeroGoodsRollback.Succeeded, zeroGoodsRollback.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var state = await db.StockCostStates.SingleAsync();
                Assert.Equal((15m, 45m), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(15m, (await db.IvBalLocs.SingleAsync()).StdQty);
                Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            }
            return;

            async Task AssertZeroVarianceStateAsync(bool posted)
            {
                await using var db = await _factory.CreateDbContextAsync();
                var total = (invoiceUnitPrice - 10m) * 3m;
                var expectedValue = posted ? invoiceUnitPrice == 11m ? 43.006205m : 37.863348m : 10m;
                var state = await db.StockCostStates.SingleAsync();
                Assert.Equal((posted ? 6m : 1m, expectedValue), (state.OnHandBaseQty, state.InventoryValue));
                Assert.Equal(state.OnHandBaseQty, (await db.IvBalLocs.SingleAsync()).StdQty);
                var adjustments = await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentNo == piDocNo).ToArrayAsync();
                var active = Assert.Single(adjustments.Where(a => adjustments.All(child => child.ReversesAdjustmentId != a.Id)));
                Assert.Equal((posted ? total : 0m, posted ? 0m : total),
                    (active.InventoryAdjustmentAmount, active.ConsumedVarianceAmount));
                Assert.Equal(active.InventoryAdjustmentAmount, adjustments.Sum(a => a.InventoryAdjustmentAmount));
                Assert.Equal(active.ConsumedVarianceAmount, adjustments.Sum(a => a.ConsumedVarianceAmount));
                var fact = await db.StockValuationFacts.SingleAsync(f => f.Id == active.InventoryAdjustmentFactId);
                Assert.Equal(active.InventoryAdjustmentAmount, fact.SignedValue);
                var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == laterIssue.BatchNo);
                var resolved = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
                var expectedCost = posted ? invoiceUnitPrice == 11m ? 7.167701m : 6.310558m : 10m;
                Assert.Equal(expectedCost, Assert.Single(resolved[history.Id]).CostAmount);
                Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
                var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                    first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                var snapshot = Assert.Single(db.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()).Entity;
                var line = Assert.Single(snapshot.Lines);
                Assert.Equal((state.OnHandBaseQty, state.InventoryValue), (line.ClosingQty, line.ClosingValue));
            }
        }

        if (testBackdatedCreditNote is "cdn-post" or "cdn-rollback" or "cdn-replay" or "cdn-replay-dn")
        {
            var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "MAIN");
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            IBranchStockTransactionLock branchLock = new BranchStockTransactionLock();
            // The stale lock mutates the invoice once, but only after the draft is saved:
            // the draft save itself now takes the branch lock, and the one-shot edit must
            // simulate a change between plan build and commit during POST, not during SAVE.
            var staleArmed = false;
            if (cdnReplayCase == "stale")
            {
                var actualLock = branchLock;
                var changed = false;
                var mock = new Mock<IBranchStockTransactionLock>();
                mock.Setup(x => x.AcquireAsync(It.IsAny<AppDbContext>(), It.IsAny<string>(),
                        It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .Returns(async (AppDbContext locked, string company, string branch, CancellationToken token) =>
                    {
                        await actualLock.AcquireAsync(locked, company, branch, token);
                        if (!staleArmed || changed) return;
                        changed = true;
                        await locked.PoInvoiceDetails.Where(d => d.DocNo == piDocNo)
                            .ExecuteUpdateAsync(u => u.SetProperty(d => d.NetAmount, d => d.NetAmount + 1m), token);
                    });
                branchLock = mock.Object;
            }
            var coordinator = new StockPostingCoordinator(_factory, tenant, branchLock,
                new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
            var postingRepo = new IvStockPostingRepository();
            var cdn = new PoCdnService(_factory, tenant, access.Object, new FakePoCdnDocumentNumberingService(),
                new RunningNumberService(), new FixedCurrentDateService(FixedToday.AddDays(1)),
                new PoCdnRepository(), new PoInvoiceRepository(), postingRepo,
                new IvStockMasterRepository(_factory), new IvStockCommonRepository(_factory),
                InventoryLedgerTestFixture.CreateInventoryPosting(_factory, enableBackdatedReplay: true),
                NullLogger<PoCdnService>.Instance, stockCoordinator: coordinator,
                costPostingCommands: new PurchaseCostPostingCommandFactory(),
                costAdjustments: new PurchaseCostAdjustmentPostingService(coordinator, new StockValueAdjustmentWriter()),
                cdnCostAdjustments: new PurchaseCdnCostAdjustmentService(), branchStockLock: branchLock,
                configuration: testBackdatedCreditNote is "cdn-replay" or "cdn-replay-dn"
                    ? new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                        { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build() : null);
            var partialConsumedReplay = cdnReplayCase is "partial-before" or "partial-before-full-after";
            var fullLaterDepletion = cdnReplayCase == "partial-before-full-after";
            if (partialConsumedReplay)
            {
                var priorNoteIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
                {
                    TrxDate = FixedToday,
                    Lines = [new IvMiscIssueLineRequest
                    {
                        FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                        Quantity = 16m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
                    }]
                });
                Assert.True(priorNoteIssue.Succeeded, priorNoteIssue.ErrorMessage);
                Assert.True((await issue.PostAsync([priorNoteIssue.BatchNo])).Succeeded);
            }
            var saved = await cdn.SaveNewAsync(new PoCdnSaveRequest
            {
                Type = testBackdatedCreditNote == "cdn-replay-dn" ? "DN" : "CN",
                DocDate = cdnReplayCase is "canceled-later-nextday" or "canceled-later-partial" ? FixedToday.AddDays(1) : FixedToday,
                VendorCode = "SUP01", InvNo = piDocNo,
                ReturnStock = false, Currency = "MYR", ReasonCode = "PRICE_ADJUSTMENT",
                SupplierDocNo = "SUP-CN-REPLAY", SupplierDocDate = FixedToday, TaxGrCode = "SR",
                Lines = [new PoCdnLineRequest
                {
                    InvLineNo = 1, ICode = "A100", Qty = cdnReplayCase == "canceled-later-partial" || laterConsumedNote || partialConsumedReplay ? 3m : 1m, UnitPrice = 1m,
                    TaxGroup = "SR", ItemGlCode = "GLPUR", StdCustPSize = 1m
                }]
            });
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            staleArmed = true;
            var noteNo = saved.DocNo!;
            async Task<PoCdnKeyedRequest> KeyAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var note = await db.PoCdns.SingleAsync(c => c.DocNo == noteNo);
                return new PoCdnKeyedRequest { DocNo = noteNo, RowVersion = note.RowVersion };
            }
            if (testBackdatedCreditNote == "cdn-rollback" || cdnReplayCase is "canceled-rollback" or "canceled-damaged" or "canceled-sameday")
            {
                var posted = await cdn.PostAsync([await KeyAsync()]);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
            }
            int? canceledIssueBatchNo = null;
            if (hasCanceledIssue)
            {
                var canceledIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
                {
                    TrxDate = cdnReplayCase is "canceled-sameday" or "canceled-later-partial" or "canceled-later-damaged" || laterConsumedNote || laterSupportedNote ? FixedToday : FixedToday.AddDays(1),
                    Lines = [new IvMiscIssueLineRequest
                    {
                        FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                        Quantity = 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
                    }]
                });
                Assert.True(canceledIssue.Succeeded, canceledIssue.ErrorMessage);
                var canceledPost = await issue.PostAsync([canceledIssue.BatchNo]);
                Assert.True(canceledPost.Succeeded, canceledPost.ErrorMessage);
                canceledIssueBatchNo = canceledIssue.BatchNo;
            }
            var laterIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = cdnReplayCase is "canceled-sameday" or "canceled-later-partial" or "canceled-later-damaged" || laterConsumedNote || laterSupportedNote ? FixedToday : FixedToday.AddDays(1),
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    Quantity = laterConsumedNote ? 4m : cdnReplayCase == "canceled-later-partial" || fullLaterDepletion ? 2m : 1m,
                    Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
                }]
            });
            Assert.True(laterIssue.Succeeded, laterIssue.ErrorMessage);
            Assert.True((await issue.PostAsync([laterIssue.BatchNo])).Succeeded);
            if (canceledIssueBatchNo is int canceledBatch)
            {
                var rollbackTarget = laterConsumedNote ? laterIssue.BatchNo : canceledBatch;
                async Task<(decimal Qty, decimal Value, decimal Balance, int Postings, int Facts, string Status)> IssueSnapshotAsync()
                {
                    await using var snapshotDb = await _factory.CreateDbContextAsync();
                    var state = await snapshotDb.StockCostStates.SingleAsync();
                    return (state.OnHandBaseQty, state.InventoryValue, (await snapshotDb.IvBalLocs.SingleAsync()).StdQty,
                        await snapshotDb.StockPostings.CountAsync(), await snapshotDb.StockValuationFacts.CountAsync(),
                        (await snapshotDb.IvTrxBatches.SingleAsync(b => b.BatchNo == rollbackTarget)).BatchStatus);
                }
                if (cdnReplayCase == "canceled-damaged")
                {
                    await using (var damageDb = await _factory.CreateDbContextAsync())
                        await damageDb.PurchaseReceiptCostSettlements.Where(s => s.PiDocNo == piDocNo)
                            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AllocatedActualBaseAmount,
                                s => s.AllocatedActualBaseAmount + 1m));
                    var damagedBefore = await IssueSnapshotAsync();
                    var refused = await issue.RollbackAsync([canceledBatch]);
                    Assert.False(refused.Succeeded);
                    Assert.Contains("evidence", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(damagedBefore, await IssueSnapshotAsync());
                    return;
                }
                if (cdnReplayCase is "canceled-later-partial" or "canceled-later-damaged" || laterConsumedNote || laterSupportedNote)
                {
                    var posted = await cdn.PostAsync([await KeyAsync()]);
                    Assert.True(posted.Succeeded, posted.ErrorMessage);
                    if (cdnReplayCase == "canceled-later-damaged")
                    {
                        await using var damageDb = await _factory.CreateDbContextAsync();
                        await damageDb.PurchaseReceiptCostSettlements.Where(s => s.PiDocNo == piDocNo)
                            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AllocatedActualBaseAmount,
                                s => s.AllocatedActualBaseAmount + 1m));
                    }
                    if (laterConsumedNote)
                    {
                        await using var check = await _factory.CreateDbContextAsync();
                        var adjustment = await check.PurchaseCostAdjustments.SingleAsync(a =>
                            a.SourceDocumentType == "PO_CDN" && a.ReversesAdjustmentId == null);
                        Assert.Null(adjustment.InventoryAdjustmentFactId);
                        Assert.NotEqual(0m, adjustment.ConsumedVarianceAmount);
                    }
                    var beforeLaterNote = await IssueSnapshotAsync();
                    bool isSqlServer;
                    await using (var provider = await _factory.CreateDbContextAsync())
                        isSqlServer = provider.Database.IsSqlServer();
                    IvMiscIssueOperationResult laterNoteIssueRollback;
                    if (laterSupportedNote && isSqlServer)
                    {
                        await using (var holding = await _factory.CreateDbContextAsync())
                        await using (var tx = await holding.Database.BeginTransactionAsync())
                        {
                            var held = await holding.PoCdns.FromSqlInterpolated($@"SELECT * FROM dbo.PoCdn WITH (UPDLOCK, HOLDLOCK)
                                WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND DocNo = {noteNo}")
                                .AsNoTracking().ToArrayAsync();
                            Assert.Single(held);
                            var busy = await issue.RollbackAsync([rollbackTarget]).WaitAsync(TimeSpan.FromSeconds(15));
                            Assert.False(busy.Succeeded);
                            Assert.Contains("busy", busy.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                            await tx.RollbackAsync();
                        }
                        Assert.Equal(beforeLaterNote, await IssueSnapshotAsync());
                        const string constraint = "TestRejectLaterNoteIssueRollback";
                        await using (var db = await _factory.CreateDbContextAsync())
                            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([ReversesValuationFactId] IS NULL)");
                        try
                        {
                            Assert.False((await issue.RollbackAsync([rollbackTarget])).Succeeded);
                        }
                        finally
                        {
                            await using var db = await _factory.CreateDbContextAsync();
                            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] DROP CONSTRAINT [{constraint}]");
                        }
                        Assert.Equal(beforeLaterNote, await IssueSnapshotAsync());
                        await using (var check = await _factory.CreateDbContextAsync())
                        {
                            await check.Database.OpenConnectionAsync();
                            await using var command = check.Database.GetDbConnection().CreateCommand();
                            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
                        }
                        var attempts = await Task.WhenAll(issue.RollbackAsync([rollbackTarget]), issue.RollbackAsync([rollbackTarget]))
                            .WaitAsync(TimeSpan.FromSeconds(45));
                        laterNoteIssueRollback = Assert.Single(attempts, a => a.Succeeded);
                        Assert.Single(attempts, a => !a.Succeeded);
                    }
                    else
                    {
                        laterNoteIssueRollback = await issue.RollbackAsync([rollbackTarget]);
                    }
                    if (!laterSupportedNote)
                    {
                        Assert.False(laterNoteIssueRollback.Succeeded, "An unproven later purchase note must block rollback.");
                        Assert.Equal(beforeLaterNote, await IssueSnapshotAsync());
                        return;
                    }
                    Assert.True(laterNoteIssueRollback.Succeeded, laterNoteIssueRollback.ErrorMessage);
                    var isPartialLaterNote = cdnReplayCase == "canceled-later-partial";
                    var expectedQty = isPartialLaterNote ? 4m : 5m;
                    var expectedBaseValue = isPartialLaterNote ? 24m : 30m;
                    var expectedValue = isPartialLaterNote
                        ? testBackdatedCreditNote == "cdn-replay" ? 21m : 27m
                        : testBackdatedCreditNote == "cdn-replay" ? 29m : 31m;
                    var expectedLaterIssueCost = isPartialLaterNote ? 12m : 6m;
                    var afterLaterNote = await IssueSnapshotAsync();
                    Assert.Equal((expectedQty, expectedValue, expectedQty), (afterLaterNote.Qty, afterLaterNote.Value, afterLaterNote.Balance));
                    await using (var check = await _factory.CreateDbContextAsync())
                    {
                        var history = await check.IvTrxHistories.SingleAsync(h => h.BatchNo == laterIssue.BatchNo
                            && h.EntryRole == "ORIGINAL");
                        var active = await StockReplayValuationGenerationResolver.ResolveAsync(check, "DEMO", "HQ", [history]);
                        Assert.Equal(expectedLaterIssueCost, Assert.Single(active[history.Id]).CostAmount);
                        Assert.Equal("POSTED", (await check.PoCdns.SingleAsync(c => c.DocNo == noteNo)).Status);
                        if (isPartialLaterNote)
                        {
                            var noteAdjustments = await check.PurchaseCostAdjustments
                                .Where(a => a.SourceDocumentType == "PO_CDN" && a.SourceDocumentNo == noteNo)
                                .OrderBy(a => a.Id)
                                .ToArrayAsync();
                            Assert.Equal(3, noteAdjustments.Length);
                            Assert.Equal(testBackdatedCreditNote == "cdn-replay" ? -3m : 3m, noteAdjustments[^1].InventoryAdjustmentAmount);
                            Assert.Equal(0m, noteAdjustments[^1].ConsumedVarianceAmount);
                        }
                        var month = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                        Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", month,
                            month.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                    }
                    var noteRollback = await cdn.RollbackAsync([await KeyAsync()]);
                    Assert.True(noteRollback.Succeeded, noteRollback.ErrorMessage);
                    var afterNoteRollback = await IssueSnapshotAsync();
                    Assert.Equal((expectedQty, expectedBaseValue, expectedQty), (afterNoteRollback.Qty, afterNoteRollback.Value, afterNoteRollback.Balance));
                    var noteRepost = await cdn.PostAsync([await KeyAsync()]);
                    Assert.True(noteRepost.Succeeded, noteRepost.ErrorMessage);
                    var afterNoteRepost = await IssueSnapshotAsync();
                    Assert.Equal((expectedQty, expectedValue, expectedQty), (afterNoteRepost.Qty, afterNoteRepost.Value, afterNoteRepost.Balance));
                    if (isPartialLaterNote)
                    {
                        var issueRepost = await issue.PostAsync([rollbackTarget]);
                        Assert.True(issueRepost.Succeeded, issueRepost.ErrorMessage);
                        var afterIssueRepost = await IssueSnapshotAsync();
                        Assert.Equal((beforeLaterNote.Qty, beforeLaterNote.Value, beforeLaterNote.Balance),
                            (afterIssueRepost.Qty, afterIssueRepost.Value, afterIssueRepost.Balance));
                        await using (var check = await _factory.CreateDbContextAsync())
                        {
                            var noteRev = (await check.PoCdns.SingleAsync(c => c.DocNo == noteNo)).CostingRevision;
                            var noteRows = await check.PurchaseCostAdjustments
                                .Where(a => a.SourceDocumentType == "PO_CDN" && a.SourceDocumentNo == noteNo
                                    && a.SourceCostingRevision == noteRev)
                                .OrderBy(a => a.Id)
                                .ToArrayAsync();
                            Assert.Equal(3, noteRows.Length);
                            var activeAdj = Assert.Single(noteRows, a => noteRows.All(r => r.ReversesAdjustmentId != a.Id));
                            var sign = testBackdatedCreditNote == "cdn-replay" ? -1m : 1m;
                            Assert.Equal((2m * sign, 1m * sign, 3m * sign),
                                (activeAdj.InventoryAdjustmentAmount, activeAdj.ConsumedVarianceAmount, activeAdj.TotalAdjustmentAmount));
                            var month = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", month,
                                month.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                        }
                        var finalNoteRollback = await cdn.RollbackAsync([await KeyAsync()]);
                        Assert.True(finalNoteRollback.Succeeded, finalNoteRollback.ErrorMessage);
                    }
                    return;
                }
                var canceledRollback = await issue.RollbackAsync([canceledBatch]);
                Assert.True(canceledRollback.Succeeded, canceledRollback.ErrorMessage);
            }
            int? secondIssueBatchNo = null;
            if (cdnReplayCase == "multiple")
            {
                var secondIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
                {
                    TrxDate = FixedToday.AddDays(1),
                    Lines = [new IvMiscIssueLineRequest
                    {
                        FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                        Quantity = 2m, Uom = "EA", IClassCode = "RAW", IStatus = "ACTIVE", UnitPrice = 3m
                    }]
                });
                Assert.True(secondIssue.Succeeded, secondIssue.ErrorMessage);
                var secondPost = await issue.PostAsync([secondIssue.BatchNo]);
                Assert.True(secondPost.Succeeded, secondPost.ErrorMessage);
                secondIssueBatchNo = secondIssue.BatchNo;
            }
            async Task<(decimal Qty, decimal Value, decimal Balance, string Status, int Postings, int Facts, int Adjustments)> EvidenceAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var state = await db.StockCostStates.SingleAsync();
                return (state.OnHandBaseQty, state.InventoryValue, (await db.IvBalLocs.SingleAsync()).StdQty,
                    (await db.PoCdns.SingleAsync(c => c.DocNo == noteNo)).Status,
                    await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                    await db.PurchaseCostAdjustments.CountAsync());
            }
            if (hasCanceledIssue)
            {
                async Task AssertCanceledStateAsync(decimal value, decimal issueCost, bool posted)
                {
                    var current = await EvidenceAsync();
                    Assert.Equal((5m, value, 5m, posted ? "POSTED" : "NEW"),
                        (current.Qty, current.Value, current.Balance, current.Status));
                    await using var check = await _factory.CreateDbContextAsync();
                    var history = await check.IvTrxHistories.SingleAsync(h => h.BatchNo == laterIssue.BatchNo
                        && h.EntryRole == "ORIGINAL");
                    var active = await StockReplayValuationGenerationResolver.ResolveAsync(check, "DEMO", "HQ", [history]);
                    Assert.Equal(issueCost, Assert.Single(active[history.Id]).CostAmount);
                    var canceled = await check.IvTrxHistories.SingleAsync(h => h.BatchNo == canceledIssueBatchNo
                        && h.EntryRole == "ORIGINAL");
                    Assert.Single(await check.IvTrxHistories.Where(h => h.ReversesHistoryId == canceled.Id).ToArrayAsync());
                    var month = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                    Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", month,
                        month.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                }
                if (cdnReplayCase == "canceled-post")
                {
                    await AssertCanceledStateAsync(30m, 6m, posted: false);
                    var posted = await cdn.PostAsync([await KeyAsync()]);
                    Assert.True(posted.Succeeded, posted.ErrorMessage);
                }
                await AssertCanceledStateAsync(29.166667m, 5.833333m, posted: true);
                for (var cycle = 0; cycle < 2; cycle++)
                {
                    var rollback = await cdn.RollbackAsync([await KeyAsync()]);
                    Assert.True(rollback.Succeeded, rollback.ErrorMessage);
                    await AssertCanceledStateAsync(30m, 6m, posted: false);
                    var repost = await cdn.PostAsync([await KeyAsync()]);
                    Assert.True(repost.Succeeded, repost.ErrorMessage);
                    await AssertCanceledStateAsync(cdnReplayCase == "canceled-sameday" ? 29m : 29.166667m,
                        cdnReplayCase == "canceled-sameday" ? 6m : 5.833333m, posted: true);
                }
                return;
            }
            if (testBackdatedCreditNote is "cdn-replay" or "cdn-replay-dn")
            {
                if (cdnReplayCase == "closed")
                {
                    await using var closed = await _factory.CreateDbContextAsync();
                    var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                    closed.IvPeriodCloseHdrs.Add(new IvPeriodCloseHdr
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", PeriodFrom = first,
                        PeriodTo = first.AddMonths(1).AddDays(-1), Status = IvPeriodCloseStatuses.Closed
                    });
                    await closed.SaveChangesAsync();
                }
                else if (cdnReplayCase == "source")
                {
                    await using var changed = await _factory.CreateDbContextAsync();
                    await changed.PoInvoiceDetails.Where(d => d.DocNo == piDocNo)
                        .ExecuteUpdateAsync(u => u.SetProperty(d => d.NetAmount, d => d.NetAmount + 1m));
                }
                else if (cdnReplayCase == "extra")
                {
                    var nextMonthReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(
                        _factory, FixedToday.AddMonths(1), enableBackdatedReplay: true);
                    var extra = await nextMonthReceipt.SaveNewAsync(MiscRequest(FixedToday.AddMonths(1), 1m, 10m));
                    Assert.True(extra.Succeeded, extra.ErrorMessage);
                    var extraPost = await nextMonthReceipt.PostAsync([extra.BatchNo]);
                    Assert.True(extraPost.Succeeded, extraPost.ErrorMessage);
                }
                if (cdnReplayCase is "closed" or "source" or "stale" or "extra")
                {
                    var refusalBefore = await EvidenceAsync();
                    var refused = await cdn.PostAsync([await KeyAsync()]);
                    Assert.False(refused.Succeeded);
                    if (cdnReplayCase == "closed")
                        Assert.Contains("closed", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                    if (cdnReplayCase == "stale")
                    {
                        Assert.Contains("changed", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                        await using var check = await _factory.CreateDbContextAsync();
                        Assert.Equal(33m, (await check.PoInvoiceDetails.SingleAsync(d => d.DocNo == piDocNo)).NetAmount);
                    }
                    Assert.Equal(refusalBefore, await EvidenceAsync());
                    return;
                }
                long? qaHoldId = null;
                if (cdnReplayCase == "qa")
                {
                    await using var qa = await _factory.CreateDbContextAsync();
                    var balance = await qa.IvBalLocs.SingleAsync(b => b.Id == pileId);
                    qa.QaPolicies.Add(new QaPolicy
                    {
                        CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                        PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
                    });
                    var qaLine = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = 17m };
                    var qaCase = new QaCase
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-CDN-REPLAY", CaseDate = FixedToday,
                        Status = QaCaseStatuses.Approved, SourceType = QaSourceTypes.InventoryStock,
                        CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [qaLine]
                    };
                    var hold = new QaPhysicalHold
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = qaLine, BalLocId = pileId,
                        ItemCode = balance.ICode, WarehouseCode = balance.WhCode, LocationCode = balance.LocCode,
                        LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus, ReservedBaseQty = 17m,
                        Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold, CreatedAtUtc = DateTime.UtcNow
                    };
                    qaCase.PhysicalHolds.Add(hold);
                    qa.QaCases.Add(qaCase);
                    await qa.SaveChangesAsync();
                    qaHoldId = hold.Uid;
                }
                async Task AssertReplayStateAsync(decimal value, decimal issueCost, bool posted)
                {
                    var state = await EvidenceAsync();
                    var expectedQty = partialConsumedReplay ? (fullLaterDepletion ? 0m : 1m) : secondIssueBatchNo.HasValue ? 15m : 17m;
                    Assert.Equal((expectedQty, value, expectedQty, posted ? "POSTED" : "NEW"),
                        (state.Qty, state.Value, state.Balance, state.Status));
                    await using var db = await _factory.CreateDbContextAsync();
                    if (partialConsumedReplay && posted)
                    {
                        var activeCdnAdj = await db.PurchaseCostAdjustments.Where(a =>
                            a.SourceDocumentType == "PO_CDN" && a.SourceDocumentNo == noteNo
                            && a.ReversesAdjustmentId == null
                            && !db.PurchaseCostAdjustments.Any(r => r.ReversesAdjustmentId == a.Id))
                            .SingleAsync();
                        var sign = testBackdatedCreditNote == "cdn-replay" ? -1m : 1m;
                        Assert.Equal((2m * sign, 1m * sign, 3m * sign),
                            (activeCdnAdj.InventoryAdjustmentAmount, activeCdnAdj.ConsumedVarianceAmount, activeCdnAdj.TotalAdjustmentAmount));
                    }
                    if (qaHoldId is long holdId)
                    {
                        var hold = await db.QaPhysicalHolds.SingleAsync(h => h.Uid == holdId);
                        Assert.Equal((QaLogicalHoldStatuses.Active, 17m, pileId),
                            (hold.Status, hold.ReservedBaseQty, hold.BalLocId));
                    }
                    var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == laterIssue.BatchNo
                        && h.EntryRole == "ORIGINAL");
                    var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
                    Assert.Equal(issueCost, Assert.Single(active[history.Id]).CostAmount);
                    if (secondIssueBatchNo is int secondBatch)
                    {
                        var second = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == secondBatch
                            && h.EntryRole == "ORIGINAL");
                        var secondActive = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [second]);
                        var secondCost = !posted ? 8.666666m
                            : testBackdatedCreditNote == "cdn-replay" ? 8.555556m : 8.777778m;
                        Assert.Equal(secondCost, Assert.Single(secondActive[second.Id]).CostAmount);
                    }
                    var month = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                    Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", month,
                        month.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                }
                var unpostedValue = partialConsumedReplay ? (fullLaterDepletion ? 0m : 4.333336m) : secondIssueBatchNo.HasValue ? 65.000001m : 73.666667m;
                var unpostedIssueCost = partialConsumedReplay ? (fullLaterDepletion ? 8.666672m : 4.333336m) : 4.333333m;
                await AssertReplayStateAsync(unpostedValue, unpostedIssueCost, posted: false);
                bool isSqlServer;
                await using (var provider = await _factory.CreateDbContextAsync())
                    isSqlServer = provider.Database.IsSqlServer();
                async Task<PoCdnOperationResult> ChangeCdnAsync(bool posting) => posting
                    ? await cdn.PostAsync([await KeyAsync()]) : await cdn.RollbackAsync([await KeyAsync()]);
                async Task AssertSqlContextClearedAsync()
                {
                    await using var check = await _factory.CreateDbContextAsync();
                    await check.Database.OpenConnectionAsync();
                    await using var command = check.Database.GetDbConnection().CreateCommand();
                    command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                    Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
                }
                async Task AssertSqlFailureAndBusyAsync(bool posting)
                {
                    var snapshot = await EvidenceAsync();
                    await using (var holding = await _factory.CreateDbContextAsync())
                    await using (var tx = await holding.Database.BeginTransactionAsync())
                    {
                        var held = await holding.PoCdns.FromSqlInterpolated($@"SELECT * FROM dbo.PoCdn WITH (UPDLOCK, HOLDLOCK)
                            WHERE CompanyCode = {"DEMO"} AND BranchCode = {"HQ"} AND DocNo = {noteNo}")
                            .AsNoTracking().ToArrayAsync();
                        Assert.Single(held);
                        var refused = await ChangeCdnAsync(posting).WaitAsync(TimeSpan.FromSeconds(15));
                        Assert.False(refused.Succeeded);
                        Assert.Contains("busy", refused.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                        await tx.RollbackAsync();
                    }
                    Assert.Equal(snapshot, await EvidenceAsync());
                    await AssertSqlContextClearedAsync();
                    const string constraint = "TestRejectCdnIssueReplay";
                    var postedIssueCost = partialConsumedReplay
                        ? fullLaterDepletion
                            ? testBackdatedCreditNote == "cdn-replay" ? 6.666672m : 10.666672m
                            : testBackdatedCreditNote == "cdn-replay" ? 3.333336m : 5.333336m
                        : testBackdatedCreditNote == "cdn-replay" ? 4.277778m : 4.388889m;
                    var rejected = (posting ? postedIssueCost : unpostedIssueCost)
                        .ToString(System.Globalization.CultureInfo.InvariantCulture);
                    await using (var db = await _factory.CreateDbContextAsync())
                        await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([MovementCode] <> N'ISSUE_OUT' OR [CostAmount] <> {rejected})");
                    try
                    {
                        Assert.False((await ChangeCdnAsync(posting)).Succeeded);
                    }
                    finally
                    {
                        await using var db = await _factory.CreateDbContextAsync();
                        await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] DROP CONSTRAINT [{constraint}]");
                    }
                    Assert.Equal(snapshot, await EvidenceAsync());
                    await AssertSqlContextClearedAsync();
                }
                for (var cycle = 0; cycle < 2; cycle++)
                {
                    if (isSqlServer && cycle == 0)
                    {
                        await AssertSqlFailureAndBusyAsync(posting: true);
                        var attempts = await Task.WhenAll(ChangeCdnAsync(true), ChangeCdnAsync(true))
                            .WaitAsync(TimeSpan.FromSeconds(45));
                        Assert.Single(attempts, a => a.Succeeded);
                        Assert.Single(attempts, a => !a.Succeeded);
                        await AssertSqlContextClearedAsync();
                    }
                    else
                    {
                        var posted = await ChangeCdnAsync(posting: true);
                        Assert.True(posted.Succeeded, $"Cycle {cycle}: {posted.ErrorMessage}");
                    }
                    var expectedValue = partialConsumedReplay
                        ? fullLaterDepletion ? 0m : testBackdatedCreditNote == "cdn-replay" ? 3.333336m : 5.333336m
                        : secondIssueBatchNo.HasValue
                            ? testBackdatedCreditNote == "cdn-replay" ? 64.166666m : 65.833333m
                            : testBackdatedCreditNote == "cdn-replay" ? 72.722222m : 74.611111m;
                    var expectedIssueCost = partialConsumedReplay
                        ? fullLaterDepletion
                            ? testBackdatedCreditNote == "cdn-replay" ? 6.666672m : 10.666672m
                            : testBackdatedCreditNote == "cdn-replay" ? 3.333336m : 5.333336m
                        : testBackdatedCreditNote == "cdn-replay" ? 4.277778m : 4.388889m;
                    await AssertReplayStateAsync(expectedValue, expectedIssueCost, posted: true);
                    if (cdnReplayCase is "audit" or "settlement")
                    {
                        await using (var damaged = await _factory.CreateDbContextAsync())
                        {
                            if (cdnReplayCase == "audit")
                            {
                                var effect = await damaged.StockReplayEffects.Where(e =>
                                    e.EffectKind == StockReplayInvoiceIssueAudit.CreditNoteEffectKind).Select(e => e.Id).FirstAsync();
                                await damaged.StockReplayEffects.Where(e => e.Id == effect)
                                    .ExecuteUpdateAsync(u => u.SetProperty(e => e.OriginalEntityId, (long?)null));
                            }
                            else
                                await damaged.PurchaseReceiptCostSettlements.Where(s => s.PiDocNo == piDocNo)
                                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.AllocatedActualBaseAmount,
                                        s => s.AllocatedActualBaseAmount + 1m));
                        }
                        var auditBefore = await EvidenceAsync();
                        Assert.False((await cdn.RollbackAsync([await KeyAsync()])).Succeeded);
                        Assert.Equal(auditBefore, await EvidenceAsync());
                        await using var check = await _factory.CreateDbContextAsync();
                        var month = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                        Assert.NotNull(await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", month,
                            month.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
                        return;
                    }
                    if (isSqlServer && cycle == 0)
                    {
                        await AssertSqlFailureAndBusyAsync(posting: false);
                        var attempts = await Task.WhenAll(ChangeCdnAsync(false), ChangeCdnAsync(false))
                            .WaitAsync(TimeSpan.FromSeconds(45));
                        Assert.Single(attempts, a => a.Succeeded);
                        Assert.Single(attempts, a => !a.Succeeded);
                        await AssertSqlContextClearedAsync();
                    }
                    else
                    {
                        var replayRollback = await ChangeCdnAsync(posting: false);
                        Assert.True(replayRollback.Succeeded, $"Cycle {cycle}: {replayRollback.ErrorMessage}");
                    }
                    await AssertReplayStateAsync(unpostedValue, unpostedIssueCost, posted: false);
                }
                return;
            }
            var before = await EvidenceAsync();
            var result = testBackdatedCreditNote == "cdn-post"
                ? await cdn.PostAsync([await KeyAsync()])
                : await cdn.RollbackAsync([await KeyAsync()]);
            Assert.False(result.Succeeded, "The credit note must not leave a later stock issue at its old cost.");
            Assert.Contains("later stock costing", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, await EvidenceAsync());
            await using (var check = await _factory.CreateDbContextAsync())
            {
                if (check.Database.IsSqlServer())
                {
                    await check.Database.OpenConnectionAsync();
                    await using var command = check.Database.GetDbConnection().CreateCommand();
                    command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                    Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
                }
            }
            var issueRollback = await issue.RollbackAsync([laterIssue.BatchNo]);
            Assert.True(issueRollback.Succeeded, issueRollback.ErrorMessage);
            if (testBackdatedCreditNote == "cdn-post")
            {
                var posted = await cdn.PostAsync([await KeyAsync()]);
                Assert.True(posted.Succeeded, posted.ErrorMessage);
            }
            var rolledBack = await cdn.RollbackAsync([await KeyAsync()]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
            var restored = await EvidenceAsync();
            Assert.Equal((18m, 78m, 18m, ErpWeb.Core.Purchase.PoCdnStatuses.New),
                (restored.Qty, restored.Value, restored.Balance, restored.Status));
            return;
        }

        if (testBackdatedCreditNote is not null)
        {
            var savedCredit = await invoiceService.SaveNewAsync(new PoInvoiceSaveRequest
            {
                Type = PoInvoiceTypes.CreditNote, DocDate = FixedToday, VendorCode = "SUP01",
                InvNo = piDocNo, Currency = "MYR", CurrRate = 1m, PriceTolerance = 20m,
                Lines = [new PoInvoiceLineRequest
                {
                    ICode = "A100", IDesc = "Stock A", Qty = 3m, UnitPrice = invoiceUnitPrice,
                    SellingUom = "EA", PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo, ReferencedInvoiceLineNo = 1,
                    TaxGroup = "SR", ItemGlCode = "GLPUR"
                }]
            });
            Assert.True(savedCredit.Succeeded, savedCredit.ErrorMessage);
            var creditNo = savedCredit.DocNo!;
            if (testBackdatedCreditNote == "rollback")
            {
                var postedCredit = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                {
                    DocNo = creditNo, RowVersion = savedCredit.Document!.RowVersion
                }]);
                Assert.True(postedCredit.Succeeded, postedCredit.ErrorMessage);
            }

            var laterIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
            {
                TrxDate = FixedToday.AddDays(1),
                Lines = [new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    FrLotNo = lotControlled ? "LOT-1" : string.Empty, Quantity = 1m, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", UnitPrice = 3m
                }]
            });
            Assert.True(laterIssue.Succeeded, laterIssue.ErrorMessage);
            var issuedAfterCreditDate = await issue.PostAsync([laterIssue.BatchNo]);
            Assert.True(issuedAfterCreditDate.Succeeded, issuedAfterCreditDate.ErrorMessage);

            var credit = (await invoiceService.GetAsync(creditNo)).Document!;
            var before = await CreditEvidenceAsync();
            var issueCostBefore = await ActiveIssueCostAsync();
            Assert.Equal(testBackdatedCreditNote == "rollback" || invoiceUnitPrice == 10m
                ? 4.166667m : invoiceUnitPrice == 11m ? 4.333333m : 4m, issueCostBefore);
            var action = testBackdatedCreditNote == "rollback"
                ? await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                    { DocNo = creditNo, RowVersion = credit.RowVersion }])
                : await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                    { DocNo = creditNo, RowVersion = credit.RowVersion }]);
            if (testBackdatedCreditNote == "neutral")
            {
                Assert.True(action.Succeeded, action.ErrorMessage);
                credit = (await invoiceService.GetAsync(creditNo)).Document!;
                var neutralRollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                    { DocNo = creditNo, RowVersion = credit.RowVersion }]);
                Assert.True(neutralRollback.Succeeded, neutralRollback.ErrorMessage);
                var after = await CreditEvidenceAsync();
                Assert.Equal((before.Quantity, before.Value, before.Balance, before.Invoiced),
                    (after.Quantity, after.Value, after.Balance, after.Invoiced));
            }
            else
            {
                Assert.False(action.Succeeded, "A price-affecting credit note must not leave a later issue at its old cost.");
                Assert.Equal(before, await CreditEvidenceAsync());
                await using var db = await _factory.CreateDbContextAsync();
                if (db.Database.IsSqlServer())
                {
                    await db.Database.OpenConnectionAsync();
                    await using var command = db.Database.GetDbConnection().CreateCommand();
                    command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
                    Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
                }
            }
            Assert.Equal(issueCostBefore, await ActiveIssueCostAsync());

            var issueRollback = await issue.RollbackAsync([laterIssue.BatchNo]);
            Assert.True(issueRollback.Succeeded, issueRollback.ErrorMessage);
            if (testBackdatedCreditNote == "post")
            {
                credit = (await invoiceService.GetAsync(creditNo)).Document!;
                var retry = await invoiceService.PostAsync([new PoInvoiceKeyedRequest
                    { DocNo = creditNo, RowVersion = credit.RowVersion }]);
                Assert.True(retry.Succeeded, retry.ErrorMessage);
            }
            if (testBackdatedCreditNote != "neutral")
            {
                credit = (await invoiceService.GetAsync(creditNo)).Document!;
                var retryRollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
                    { DocNo = creditNo, RowVersion = credit.RowVersion }]);
                Assert.True(retryRollback.Succeeded, retryRollback.ErrorMessage);
            }
            var restored = await CreditEvidenceAsync();
            Assert.Equal((18m, invoiceUnitPrice == 11m ? 78m : invoiceUnitPrice == 9m ? 72m : 75m, 18m, 3m),
                (restored.Quantity, restored.Value, restored.Balance, restored.Invoiced));
            Assert.Equal(PoInvoiceStatuses.New, restored.Status);
            return;

            async Task<decimal> ActiveIssueCostAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var history = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == laterIssue.BatchNo
                    && h.EntryRole == "ORIGINAL");
                var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
                return Assert.Single(active[history.Id]).CostAmount;
            }

            async Task<(decimal Quantity, decimal Value, decimal Balance, decimal Invoiced,
                string Status, int Postings, int Facts, int Settlements, int Adjustments)> CreditEvidenceAsync()
            {
                await using var db = await _factory.CreateDbContextAsync();
                var state = await db.StockCostStates.SingleAsync();
                return (state.OnHandBaseQty, state.InventoryValue, (await db.IvBalLocs.SingleAsync()).StdQty,
                    (await db.PoOrderDetails.SingleAsync()).InvoicedQty,
                    (await db.PoInvoices.SingleAsync(i => i.DocNo == creditNo)).Status,
                    await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                    await db.PurchaseReceiptCostSettlements.CountAsync(), await db.PurchaseCostAdjustments.CountAsync());
            }
        }

        long settlementId, adjustmentId;
        long? originalGoodsSequence = null;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            settlementId = (await db.PurchaseReceiptCostSettlements.SingleAsync(s => s.PiDocNo == piDocNo)).Id;
            adjustmentId = (await db.PurchaseCostAdjustments.SingleAsync(a => a.SourceDocumentNo == piDocNo)).Id;
            if (priorIssueQuantity == 16m)
            {
                var adjustment = await db.PurchaseCostAdjustments.SingleAsync(a => a.Id == adjustmentId);
                Assert.Equal(((invoiceUnitPrice - 10m) * 2m, invoiceUnitPrice - 10m),
                    (adjustment.InventoryAdjustmentAmount, adjustment.ConsumedVarianceAmount));
            }
        }
        var savedIssue = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday.AddDays(1),
            Lines = [new IvMiscIssueLineRequest
            {
                FromBalLocId = pileId, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                FrLotNo = lotControlled ? "LOT-1" : string.Empty, Quantity = 1m, Uom = "EA", IClassCode = "RAW",
                IStatus = "ACTIVE", UnitPrice = 3m
            }]
        });
        Assert.True(savedIssue.Succeeded, savedIssue.ErrorMessage);
        var issued = await issue.PostAsync([savedIssue.BatchNo]);
        Assert.True(issued.Succeeded, issued.ErrorMessage);
        int issueHistoryId;
        await using (var db = await _factory.CreateDbContextAsync())
            issueHistoryId = await db.IvTrxHistories.Where(h => h.BatchNo == savedIssue.BatchNo)
                .Select(h => h.Id).SingleAsync();

        var earlier = await receipt.SaveNewAsync(MiscRequest(FixedToday.AddDays(-2), 5m, receiptUnitCost));
        Assert.True(earlier.Succeeded, earlier.ErrorMessage);
        var initialValue = priorIssueQuantity == 16m ? invoiceUnitPrice == 9m ? 3.166664m : 5.166664m : priorIssueQuantity == 3m ? 61.133332m
            : invoiceUnitPrice == 10m ? 70.833333m : invoiceUnitPrice == 11m ? 73.666667m : 68m;
        var initialIssueCost = priorIssueQuantity == 16m ? invoiceUnitPrice == 9m ? 3.166664m : 5.166664m : priorIssueQuantity == 3m ? 4.366667m
            : invoiceUnitPrice == 10m ? 4.166667m : invoiceUnitPrice == 11m ? 4.333333m : 4m;
        var initialQuantity = 17m - priorIssueQuantity;
        var postedQuantity = 22m - priorIssueQuantity;
        if (invoiceUnitPrice != 10m && !allowFullyCapitalizedVariance && !allowPartialVariance)
        {
            var before = await EvidenceCountsAsync();
            var blocked = await receipt.PostAsync([earlier.BatchNo]);
            Assert.False(blocked.Succeeded, "A changed inventory/consumed split requires purchase-cost replay.");
            Assert.Equal(before, await EvidenceCountsAsync());
            await AssertStateAsync(initialQuantity, initialValue, initialIssueCost, IvBatchStatuses.New);
            return;
        }
        if (damage is not null)
        {
            await SetDamageAsync(true);
            var before = await EvidenceCountsAsync();
            var blocked = await receipt.PostAsync([earlier.BatchNo]);
            Assert.False(blocked.Succeeded, "Damaged purchase evidence must block replay.");
            Assert.Equal(before, await EvidenceCountsAsync());
            await SetDamageAsync(false);
            await AssertStateAsync(initialQuantity, initialValue, initialIssueCost, IvBatchStatuses.New);
            return;
        }
        if (contentionBarrier is not null)
        {
            await AssertChangedInvoiceIsRejectedAsync();
            await AssertBusyPurchaseDocumentDoesNotDeadlockAsync(invoice: false);
            await AssertBusyPurchaseDocumentDoesNotDeadlockAsync(invoice: true);
            await InjectFailureAsync(posting: true);
            await AssertStateAsync(initialQuantity, initialValue, initialIssueCost, IvBatchStatuses.New);
        }
        for (var i = 0; i < 2; i++)
        {
            var posted = await receipt.PostAsync([earlier.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            await AssertStateAsync(postedQuantity, repricedValue, repricedIssueCost, IvBatchStatuses.Posted);
            if (damagePurchaseGeneration && i == 0)
                await AssertDamagedPurchaseGenerationBlocksRollbackAsync();
            if (testQaHold && i == 0)
                await AssertQaHoldBlocksRollbackAsync();
            if (contentionBarrier is not null && i == 0)
            {
                await InjectFailureAsync(posting: false);
                await AssertStateAsync(postedQuantity, repricedValue, repricedIssueCost, IvBatchStatuses.Posted);
            }
            var rolledBack = await receipt.RollbackAsync([earlier.BatchNo]);
            Assert.True(rolledBack.Succeeded, rolledBack.ErrorMessage);
            await AssertStateAsync(initialQuantity, initialValue, initialIssueCost, IvBatchStatuses.New);
        }
        if (rollbackInvoiceFirst)
        {
            var posted = await receipt.PostAsync([earlier.BatchNo]);
            Assert.True(posted.Succeeded, posted.ErrorMessage);
            await AssertStateAsync(postedQuantity, repricedValue, repricedIssueCost, IvBatchStatuses.Posted);
        }
        if (allowFullyCapitalizedVariance || allowPartialVariance)
        {
            var originalInvoice = (await invoiceService.GetAsync(piDocNo)).Document!;
            var blocked = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
            {
                DocNo = piDocNo, RowVersion = originalInvoice.RowVersion
            }]);
            Assert.False(blocked.Succeeded, "Invoice rollback must not leave a later issue at its old cost.");
            await AssertStateAsync(rollbackInvoiceFirst ? postedQuantity : initialQuantity,
                rollbackInvoiceFirst ? repricedValue : initialValue,
                rollbackInvoiceFirst ? repricedIssueCost : initialIssueCost,
                rollbackInvoiceFirst ? IvBatchStatuses.Posted : IvBatchStatuses.New);
            if (rollbackInvoiceFirst && !invoiceBeforeReceiptAfterIssue)
            {
                var receiptRollback = await receipt.RollbackAsync([earlier.BatchNo]);
                Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
                await AssertStateAsync(initialQuantity, initialValue, initialIssueCost, IvBatchStatuses.New);
            }
            var issueRollbackBeforeInvoice = await issue.RollbackAsync([savedIssue.BatchNo]);
            Assert.True(issueRollbackBeforeInvoice.Succeeded, issueRollbackBeforeInvoice.ErrorMessage);
        }
        var invoiceDocument = (await invoiceService.GetAsync(piDocNo)).Document!;
        var invoiceRollback = await invoiceService.RollbackAsync([new PoInvoiceKeyedRequest
        {
            DocNo = piDocNo, RowVersion = invoiceDocument.RowVersion
        }]);
        Assert.True(invoiceRollback.Succeeded, invoiceRollback.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(i => i.DocNo == piDocNo)).Status);
        }
        if (rollbackInvoiceFirst && !allowFullyCapitalizedVariance && !allowPartialVariance)
        {
            await AssertAfterInvoiceRollbackAsync(22m, repricedValue, repricedIssueCost, IvBatchStatuses.Posted);
            var receiptRollback = await receipt.RollbackAsync([earlier.BatchNo]);
            Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
            await AssertAfterInvoiceRollbackAsync(17m, initialValue, initialIssueCost, IvBatchStatuses.New);
        }
        if (invoiceBeforeReceiptAfterIssue)
        {
            await AssertValueAfterInvoiceRollbackAsync(allowPartialVariance ? 7m : 23m,
                allowPartialVariance ? 38.043472m : 125m, IvBatchStatuses.Posted);
            var receiptRollback = await receipt.RollbackAsync([earlier.BatchNo]);
            Assert.True(receiptRollback.Succeeded, receiptRollback.ErrorMessage);
            await AssertValueAfterInvoiceRollbackAsync(allowPartialVariance ? 2m : 18m,
                allowPartialVariance ? 8.333328m : 75m, IvBatchStatuses.New);
        }
        if (!allowFullyCapitalizedVariance && !allowPartialVariance)
        {
            var issueRollback = await issue.RollbackAsync([savedIssue.BatchNo]);
            Assert.True(issueRollback.Succeeded, issueRollback.ErrorMessage);
        }
        if (priorIssueBatchNo is int priorBatch)
        {
            var priorRollback = await issue.RollbackAsync([priorBatch]);
            Assert.True(priorRollback.Succeeded, priorRollback.ErrorMessage);
        }
        var goodsRollback = await goods.RollbackAsync([later.BatchNo]);
        Assert.True(goodsRollback.Succeeded, goodsRollback.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((15m, 45m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(15m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
        }

        async Task AssertStateAsync(decimal quantity, decimal value, decimal issueCost, string receiptStatus)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((quantity, value), (state.OnHandBaseQty, state.InventoryValue));
            var balance = await db.IvBalLocs.SingleAsync();
            Assert.Equal(quantity, balance.StdQty);
            if (lotControlled)
            {
                Assert.NotNull(balance.LotId);
                Assert.Equal("LOT-1", balance.LotNo);
            }
            Assert.Equal(receiptStatus, (await db.IvTrxBatches.SingleAsync(b => b.BatchNo == earlier.BatchNo)).BatchStatus);
            var history = await db.IvTrxHistories.SingleAsync(h => h.Id == issueHistoryId);
            var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
            var issueFact = Assert.Single(active[history.Id]);
            Assert.Equal(issueCost, issueFact.CostAmount);
            if (lotControlled)
                Assert.Equal(balance.LotId, issueFact.LotId);
            if (priorIssueHistoryId is int priorId)
            {
                var prior = await db.IvTrxHistories.SingleAsync(h => h.Id == priorId);
                var priorActive = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [prior]);
                var expectedPriorCost = priorIssueQuantity == 16m
                    ? allowPartialVariance && receiptStatus == IvBatchStatuses.Posted ? 86.956528m : 66.666672m
                    : receiptStatus == IvBatchStatuses.Posted ? 16.304349m : 12.500001m;
                Assert.Equal(expectedPriorCost, Assert.Single(priorActive[prior.Id]).CostAmount);
            }
            Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            Assert.Equal(PoInvoiceStatuses.Posted, (await db.PoInvoices.SingleAsync(i => i.DocNo == piDocNo)).Status);
            Assert.Equal(settlementId, (await db.PurchaseReceiptCostSettlements.SingleAsync(s => s.PiDocNo == piDocNo)).Id);
            var adjustments = await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentNo == piDocNo).ToArrayAsync();
            Assert.Contains(adjustments, a => a.Id == adjustmentId);
            if (allowPartialVariance)
            {
                var activeAdjustment = Assert.Single(adjustments.Where(a =>
                    adjustments.All(child => child.ReversesAdjustmentId != a.Id)));
                var totalVariance = (invoiceUnitPrice - 10m) * 3m;
                var expectedInventory = (invoiceUnitPrice - 10m) * (receiptStatus == IvBatchStatuses.Posted ? 3m : 2m);
                Assert.Equal((expectedInventory, totalVariance - expectedInventory),
                    (activeAdjustment.InventoryAdjustmentAmount, activeAdjustment.ConsumedVarianceAmount));
                Assert.Equal(expectedInventory, adjustments.Sum(a => a.InventoryAdjustmentAmount));
                Assert.Equal(totalVariance - expectedInventory, adjustments.Sum(a => a.ConsumedVarianceAmount));
                var inquiry = new PurchaseCostInquiryService(_factory,
                    InventoryTenantTestHelper.CreateTenantContext(location: "MAIN"));
                var page = await inquiry.SearchAsync(new PurchaseCostInquiryQuery { PiDocNo = piDocNo });
                var report = Assert.Single(page.Rows);
                Assert.Equal((3m, expectedInventory, totalVariance - expectedInventory),
                    (report.SettledBaseQty, report.InventoryCapitalizedVariance, report.ConsumedVariance));
                Assert.Equal(30m, report.PoProvisionalCost);
                Assert.Equal(30m, page.Totals.PoProvisionalCost);
                Assert.Equal("MYR", page.Totals.PoProvisionalCurrencyCode);
                var invoiceDateFacts = await db.StockValuationFacts.AsNoTracking().Where(f =>
                    f.CompanyCode == "DEMO" && f.BranchCode == "HQ" && f.ItemCode == "A100"
                    && f.EffectiveAt <= FixedToday && f.StockPosting!.SealedAtUtc != null).ToArrayAsync();
                var posted = receiptStatus == IvBatchStatuses.Posted;
                Assert.Equal((posted ? 7m : 2m,
                    (posted ? 38.043472m : 8.333328m) + expectedInventory),
                    (invoiceDateFacts.Sum(f => f.SignedQty), invoiceDateFacts.Sum(f => f.SignedValue)));
            }
            else
                Assert.Single(adjustments);
            var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            var snapshot = Assert.Single(db.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()).Entity;
            var line = Assert.Single(snapshot.Lines);
            Assert.Equal((quantity, value), (line.ClosingQty, line.ClosingValue));
        }

        async Task AssertAfterInvoiceRollbackAsync(decimal quantity, decimal value, decimal issueCost, string receiptStatus)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((quantity, value), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(quantity, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(receiptStatus, (await db.IvTrxBatches.SingleAsync(b => b.BatchNo == earlier.BatchNo)).BatchStatus);
            Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(i => i.DocNo == piDocNo)).Status);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            var history = await db.IvTrxHistories.SingleAsync(h => h.Id == issueHistoryId);
            var active = await StockReplayValuationGenerationResolver.ResolveAsync(db, "DEMO", "HQ", [history]);
            Assert.Equal(issueCost, Assert.Single(active[history.Id]).CostAmount);
            Assert.Single(await db.PurchaseReceiptCostSettlements.Where(s => s.ReversesSettlementId == settlementId).ToArrayAsync());
            Assert.Single(await db.PurchaseCostAdjustments.Where(a => a.ReversesAdjustmentId == adjustmentId).ToArrayAsync());
            if (allowPartialVariance)
                Assert.Empty((await new PurchaseCostInquiryService(_factory,
                    InventoryTenantTestHelper.CreateTenantContext(location: "MAIN"))
                    .SearchAsync(new PurchaseCostInquiryQuery { PiDocNo = piDocNo })).Rows);
            var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            var snapshot = Assert.Single(db.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()).Entity;
            var line = Assert.Single(snapshot.Lines);
            Assert.Equal((quantity, value), (line.ClosingQty, line.ClosingValue));
        }

        async Task AssertValueAfterInvoiceRollbackAsync(decimal quantity, decimal value, string receiptStatus)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var state = await db.StockCostStates.SingleAsync();
            Assert.Equal((quantity, value), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Equal(quantity, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(receiptStatus, (await db.IvTrxBatches.SingleAsync(b => b.BatchNo == earlier.BatchNo)).BatchStatus);
            Assert.Equal(PoInvoiceStatuses.New, (await db.PoInvoices.SingleAsync(i => i.DocNo == piDocNo)).Status);
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            Assert.Single(await db.PurchaseReceiptCostSettlements.Where(s => s.ReversesSettlementId == settlementId).ToArrayAsync());
            Assert.Single(await db.PurchaseCostAdjustments.Where(a => a.ReversesAdjustmentId == adjustmentId).ToArrayAsync());
            if (allowPartialVariance)
                Assert.Empty((await new PurchaseCostInquiryService(_factory,
                    InventoryTenantTestHelper.CreateTenantContext(location: "MAIN"))
                    .SearchAsync(new PurchaseCostInquiryQuery { PiDocNo = piDocNo })).Rows);
            var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
            Assert.Null(await StockValuationSnapshotBuilder.AppendAsync(db, "DEMO", "HQ", first,
                first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None));
            var snapshot = Assert.Single(db.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>()).Entity;
            var line = Assert.Single(snapshot.Lines);
            Assert.Equal((quantity, value), (line.ClosingQty, line.ClosingValue));
        }

        async Task SetDamageAsync(bool active)
        {
            await using var db = await _factory.CreateDbContextAsync();
            if (damage == "settlement")
                await db.PurchaseReceiptCostSettlements.Where(s => s.Id == settlementId)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.CommercialVarianceAmount,
                        (invoiceUnitPrice - 10m) * 3m + (active ? 1m : 0m)));
            else if (damage == "adjustment")
                await db.PurchaseCostAdjustments.Where(a => a.Id == adjustmentId)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReferenceBaseAmount, active ? 31m : 30m));
            else if (damage == "invoice")
                await db.PoInvoiceDetails.Where(d => d.DocNo == piDocNo)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.NetAmount, invoiceUnitPrice * 3m + (active ? 1m : 0m)));
            else if (damage == "invoice_order")
            {
                var gr = await db.IvTrxHistories.SingleAsync(h => h.BatchNo == later.BatchNo);
                var owner = await db.StockPostings.SingleAsync(p => p.Id == gr.StockPostingId);
                if (active)
                    originalGoodsSequence = owner.PostingSequence;
                var sequence = active ? owner.PostingSequence + 1000 : originalGoodsSequence!.Value;
                await db.StockPostings.Where(p => p.Id == owner.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.PostingSequence, sequence));
            }
            else
                throw new InvalidOperationException("Unknown evidence mutation.");
        }

        async Task AssertQaHoldBlocksRollbackAsync()
        {
            long holdId;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var balance = await db.IvBalLocs.SingleAsync(b => b.Id == pileId);
                db.QaPolicies.Add(new QaPolicy
                {
                    CompanyCode = "DEMO", Version = 1, Enabled = true, IsPublished = true,
                    PhysicalHoldEnabled = true, CreatedDate = DateTime.UtcNow, CreatedBy = "TEST"
                });
                var holdQty = initialQuantity + 1m;
                var line = new QaCaseLine { LineNo = 1, ItemCode = "A100", Uom = "EA", Qty = holdQty };
                var qaCase = new QaCase
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", CaseNo = "QA-INVOICED-GR",
                    CaseDate = FixedToday, Status = QaCaseStatuses.Approved, SourceType = QaSourceTypes.InventoryStock,
                    CreatedDate = DateTime.UtcNow, CreatedBy = "TEST", Lines = [line]
                };
                var hold = new QaPhysicalHold
                {
                    CompanyCode = "DEMO", BranchCode = "HQ", CaseLine = line, BalLocId = pileId,
                    ItemCode = balance.ICode, WarehouseCode = balance.WhCode, LocationCode = balance.LocCode,
                    LotNo = balance.LotNo ?? string.Empty, ItemStatus = balance.IStatus, ReservedBaseQty = holdQty,
                    Status = QaLogicalHoldStatuses.Active, Cause = QaLogicalHoldCauses.KeepHold, CreatedAtUtc = DateTime.UtcNow
                };
                qaCase.PhysicalHolds.Add(hold);
                db.QaCases.Add(qaCase);
                await db.SaveChangesAsync();
                holdId = hold.Uid;
            }
            var qaReceipt = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday.AddDays(1),
                enableBackdatedReplay: true, qaPhysical: new QaPhysicalHoldAuthorizationService());
            var blocked = await qaReceipt.RollbackAsync([earlier.BatchNo]);
            Assert.False(blocked.Succeeded, "The receipt rollback ignored an active QA hold.");
            Assert.Contains("Quality holds", blocked.ErrorMessage ?? string.Empty);
            await AssertStateAsync(postedQuantity, repricedValue, repricedIssueCost, IvBatchStatuses.Posted);
            await using var unchanged = await _factory.CreateDbContextAsync();
            Assert.Equal(1, await unchanged.QaPhysicalHolds.Where(h => h.Uid == holdId)
                .ExecuteUpdateAsync(update => update.SetProperty(h => h.Status, QaLogicalHoldStatuses.Released)
                    .SetProperty(h => h.ReleasedAtUtc, DateTime.UtcNow)));
        }

        async Task AssertDamagedPurchaseGenerationBlocksRollbackAsync()
        {
            var before = await EvidenceCountsAsync();
            long effectId;
            long? originalId;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var activeAdjustmentId = await db.PurchaseCostAdjustments.Where(a => a.SourceDocumentNo == piDocNo
                    && a.ReversesAdjustmentId.HasValue && !db.PurchaseCostAdjustments.Any(child =>
                        child.ReversesAdjustmentId == a.Id)).Select(a => a.Id).SingleAsync();
                var effect = await db.StockReplayEffects.SingleAsync(e =>
                    e.EffectKind == StockReplayPurchaseVarianceGenerationReader.ReplacementEffect
                    && e.AffectedEntityType == StockReplayEffectTypes.PurchaseCostAdjustment
                    && e.AffectedEntityId == activeAdjustmentId);
                effectId = effect.Id;
                originalId = effect.OriginalEntityId;
                await db.StockReplayEffects.Where(e => e.Id == effectId)
                    .ExecuteUpdateAsync(update => update.SetProperty(e => e.OriginalEntityId, long.MaxValue));
            }
            try
            {
                var blocked = await receipt.RollbackAsync([earlier.BatchNo]);
                Assert.False(blocked.Succeeded, "Damaged purchase replay lineage must block receipt rollback.");
                Assert.Equal(before, await EvidenceCountsAsync());
                await using var check = await _factory.CreateDbContextAsync();
                var first = new DateTime(FixedToday.Year, FixedToday.Month, 1);
                var closeError = await StockValuationSnapshotBuilder.AppendAsync(check, "DEMO", "HQ", first,
                    first.AddMonths(1).AddDays(-1), "TEST", CancellationToken.None);
                Assert.Contains("purchase variance replay", closeError ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(check.ChangeTracker.Entries<StockValuationPeriodSnapshotHdr>());
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.StockReplayEffects.Where(e => e.Id == effectId)
                    .ExecuteUpdateAsync(update => update.SetProperty(e => e.OriginalEntityId, originalId));
            }
            await AssertStateAsync(postedQuantity, repricedValue, repricedIssueCost, IvBatchStatuses.Posted);
        }

        async Task AssertBusyPurchaseDocumentDoesNotDeadlockAsync(bool invoice)
        {
            var before = await EvidenceCountsAsync();
            contentionBarrier!.Arm();
            var postTask = receipt.PostAsync([earlier.BatchNo]);
            try
            {
                var reached = await Task.WhenAny(contentionBarrier.Reached, postTask, Task.Delay(TimeSpan.FromSeconds(30)));
                Assert.True(reached == contentionBarrier.Reached, "The receipt did not reach its locked checkpoint.");
                var connectionString = Environment.GetEnvironmentVariable(IvMultiWacReceiptSqlServerTests.ConnectionEnvironment)!;
                await using var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
                await connection.OpenAsync();
                await using var transaction = (Microsoft.Data.SqlClient.SqlTransaction)await connection.BeginTransactionAsync();
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = invoice
                    ? "SELECT DocNo FROM dbo.POInvoice WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND DocNo = @document"
                    : "SELECT PONo FROM dbo.POOrder WITH (UPDLOCK, HOLDLOCK) WHERE CompanyCode = @company AND BranchCode = @branch AND PONo = @document";
                command.Parameters.AddWithValue("@company", "DEMO");
                command.Parameters.AddWithValue("@branch", "HQ");
                command.Parameters.AddWithValue("@document", invoice ? piDocNo : po.PoNo);
                Assert.NotNull(await command.ExecuteScalarAsync());
                contentionBarrier.Release();
                var blocked = await postTask.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(blocked.Succeeded);
                Assert.Contains("busy", blocked.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
                await transaction.RollbackAsync();
            }
            finally
            {
                contentionBarrier.Release();
            }
            Assert.Equal(before, await EvidenceCountsAsync());
            await AssertStateAsync(initialQuantity, initialValue, initialIssueCost, IvBatchStatuses.New);
        }

        async Task AssertChangedInvoiceIsRejectedAsync()
        {
            var before = await EvidenceCountsAsync();
            contentionBarrier!.Arm();
            var postTask = receipt.PostAsync([earlier.BatchNo]);
            try
            {
                var reached = await Task.WhenAny(contentionBarrier.Reached, postTask, Task.Delay(TimeSpan.FromSeconds(30)));
                Assert.True(reached == contentionBarrier.Reached, "The receipt did not reach its locked checkpoint.");
                await using (var db = await _factory.CreateDbContextAsync())
                    await db.PoInvoiceDetails.Where(d => d.DocNo == piDocNo)
                        .ExecuteUpdateAsync(update => update.SetProperty(d => d.NetAmount, invoiceUnitPrice * 3m + 1m));
                contentionBarrier.Release();
                var rejected = await postTask.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(rejected.Succeeded, "A changed invoice must be rejected after planning.");
            }
            finally
            {
                contentionBarrier.Release();
                await using var db = await _factory.CreateDbContextAsync();
                await db.PoInvoiceDetails.Where(d => d.DocNo == piDocNo)
                    .ExecuteUpdateAsync(update => update.SetProperty(d => d.NetAmount, invoiceUnitPrice * 3m));
            }
            Assert.Equal(before, await EvidenceCountsAsync());
            await AssertStateAsync(initialQuantity, initialValue, initialIssueCost, IvBatchStatuses.New);
        }

        async Task InjectFailureAsync(bool posting)
        {
            var before = await EvidenceCountsAsync();
            const string constraint = "TestRejectNeutralInvoiceReplay";
            var rejectedCost = (posting ? repricedIssueCost : initialIssueCost)
                .ToString(System.Globalization.CultureInfo.InvariantCulture);
            await using (var db = await _factory.CreateDbContextAsync())
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] WITH NOCHECK ADD CONSTRAINT [{constraint}] CHECK ([MovementCode] <> N'ISSUE_OUT' OR [CostAmount] <> {rejectedCost})");
            try
            {
                var rejected = posting ? await receipt.PostAsync([earlier.BatchNo]) : await receipt.RollbackAsync([earlier.BatchNo]);
                Assert.False(rejected.Succeeded, "The injected database failure must abort the whole receipt.");
            }
            finally
            {
                await using var db = await _factory.CreateDbContextAsync();
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE [StockValuationFact] DROP CONSTRAINT [{constraint}]");
            }
            Assert.Equal(before, await EvidenceCountsAsync());
            await using var check = await _factory.CreateDbContextAsync();
            await check.Database.OpenConnectionAsync();
            await using var command = check.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT SESSION_CONTEXT(N'STOCK_LEDGER_V2_POSTING_ID')";
            Assert.True(await command.ExecuteScalarAsync() is null or DBNull);
        }

        async Task<(int Roots, int Facts, int Histories, int Effects, int Runs, int Settlements, int Adjustments)> EvidenceCountsAsync()
        {
            await using var db = await _factory.CreateDbContextAsync();
            return (await db.StockPostings.CountAsync(), await db.StockValuationFacts.CountAsync(),
                await db.IvTrxHistories.CountAsync(), await db.StockReplayEffects.CountAsync(),
                await db.StockReplayRuns.CountAsync(), await db.PurchaseReceiptCostSettlements.CountAsync(),
                await db.PurchaseCostAdjustments.CountAsync());
        }
    }

    [Fact]
    public async Task Backdated_wac_gr_remaps_zero_variance_pi_on_post_and_rollback()
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotNo = string.Empty,
                IStatus = "ACTIVE", StdQty = 15m, StdUom = "EA",
                TransDate = FixedToday.AddDays(-5)
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                "A100", 15m, 3m);
        }
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var later = await receipt.SaveNewAsync(GrRequest(po, recvQty: 3m));
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await receipt.PostAsync([later.BatchNo])).Succeeded);

        long laterFactId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var laterFact = await db.StockValuationFacts.SingleAsync(f =>
                f.SourceDocumentType == IvTrxTypes.GoodsReceive);
            laterFactId = laterFact.Id;
            (await db.PoOrderDetails.SingleAsync()).InvoicedQty = 3m;
            var invoice = new PoInvoice
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                DocNo = "PI-GR-REPLAY", Type = PoInvoiceTypes.Invoice,
                Status = PoInvoiceStatuses.Posted, VendorCode = "VEND",
                DocDate = FixedToday, CurrRate = 1m,
                Details =
                [
                    new PoInvoiceDetail
                    {
                        CompanyCode = "DEMO", BranchCode = "HQ",
                        DocNo = "PI-GR-REPLAY", Line = 1,
                        ICode = "A100", Qty = 3m, StdQty = 3m,
                        NetAmount = 30m, PoNo = po.PoNo,
                        PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo
                    }
                ]
            };
            db.PoInvoices.Add(invoice);
            db.PurchaseReceiptCostSettlements.Add(
                new PurchaseReceiptCostSettlement
                {
                    CompanyCode = "DEMO", BranchCode = "HQ",
                    PiDocNo = invoice.DocNo, PiLineNo = 1,
                    PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo, ItemCode = "A100",
                    ReceiptValuationFactId = laterFact.Id,
                    ReceiptInventoryHistoryId = laterFact.InventoryHistoryId,
                    ReceiptBatchNo = later.BatchNo,
                    SettledBaseQty = 3m,
                    ReceiptCommercialUnitCost = 10m,
                    ReceiptCommercialBaseAmount = 30m,
                    ReceiptValuationUnitCost = 10m,
                    ReceiptValuationBaseAmount = 30m,
                    AllocatedActualBaseAmount = 30m,
                    StockPostingId = laterFact.StockPostingId,
                    CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
                });
            db.PurchaseCostAdjustments.Add(new PurchaseCostAdjustment
            {
                CompanyCode = "DEMO", BranchCode = "HQ",
                AdjustmentType = "PURCHASE_PRICE_VARIANCE",
                SourceDocumentType = "PO_INVOICE",
                SourceDocumentNo = invoice.DocNo,
                SourceDocumentLine = 1,
                PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                PoLineNo = po.PoLineNo, ItemCode = "A100",
                CostMethod = StockCostMethods.MovingAverage,
                BaseQty = 3m, ActualBaseAmount = 30m,
                ReferenceBaseAmount = 30m,
                CommercialReferenceAmount = 30m,
                StockPostingId = laterFact.StockPostingId,
                CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
            });
            await db.SaveChangesAsync();
        }
        var request = GrRequest(po, recvQty: 5m);
        request.TrxDate = FixedToday.AddDays(-2);
        var earlier = await receipt.SaveNewAsync(request);
        Assert.True(earlier.Succeeded, earlier.ErrorMessage);
        var posted = await receipt.PostAsync([earlier.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);
        long earlierFactId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            earlierFactId = (await db.StockValuationFacts.SingleAsync(f =>
                f.SourceDocumentType == IvTrxTypes.GoodsReceive
                && f.SourceDocumentNo == earlier.BatchNo.ToString())).Id;
            Assert.Equal(23m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(125m,
                (await db.StockCostStates.SingleAsync()).InventoryValue);
            Assert.Equal(8m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            var active = await db.PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == "PI-GR-REPLAY"
                    && s.ReversesSettlementId == null
                    && !db.PurchaseReceiptCostSettlements.Any(r =>
                        r.ReversesSettlementId == s.Id))
                .SingleAsync();
            Assert.Equal(earlierFactId, active.ReceiptValuationFactId);
        }
        var rollback = await receipt.RollbackAsync([earlier.BatchNo]);
        Assert.True(rollback.Succeeded, rollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(18m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(75m,
            (await restored.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(3m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);
        Assert.Equal(3m, (await restored.PoOrderDetails.SingleAsync()).InvoicedQty);
        var activeRestored = await restored.PurchaseReceiptCostSettlements
            .AsNoTracking().Where(s => s.PiDocNo == "PI-GR-REPLAY"
                && s.ReversesSettlementId == null
                && !restored.PurchaseReceiptCostSettlements.Any(r =>
                    r.ReversesSettlementId == s.Id))
            .SingleAsync();
        Assert.Equal(laterFactId, activeRestored.ReceiptValuationFactId);

        await restored.PoInvoiceDetails
            .Where(d => d.DocNo == "PI-GR-REPLAY" && d.Line == 1)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.NetAmount, 33m));
        var rejectedVariance = await receipt.PostAsync([earlier.BatchNo]);
        Assert.False(rejectedVariance.Succeeded);
        Assert.Contains("variance", rejectedVariance.ErrorMessage,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(18m, (await restored.IvBalLocs.AsNoTracking()
            .SingleAsync()).StdQty);
        Assert.Equal(3m, (await restored.PoOrderDetails.AsNoTracking()
            .SingleAsync()).RecvQty);
        Assert.Equal(3m, (await restored.PoOrderDetails.AsNoTracking()
            .SingleAsync()).InvoicedQty);
        Assert.Equal(IvBatchStatuses.New,
            (await restored.IvTrxBatches.AsNoTracking().SingleAsync(b =>
                b.BatchNo == earlier.BatchNo)).BatchStatus);
        await restored.PoInvoiceDetails
            .Where(d => d.DocNo == "PI-GR-REPLAY" && d.Line == 1)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.NetAmount, 30m));
        restored.PoInvoices.Add(new PoInvoice
        {
            CompanyCode = "DEMO", BranchCode = "HQ",
            DocNo = "CN-GR-REPLAY", Type = PoInvoiceTypes.CreditNote,
            Status = PoInvoiceStatuses.New, VendorCode = "VEND",
            DocDate = FixedToday, InvNo = "PI-GR-REPLAY"
        });
        restored.PurchaseCostAdjustments.Add(new PurchaseCostAdjustment
        {
            CompanyCode = "DEMO", BranchCode = "HQ",
            AdjustmentType = "PURCHASE_CN_PRICE_ADJUSTMENT",
            SourceDocumentType = "PO_INVOICE_CN",
            SourceDocumentNo = "CN-GR-REPLAY",
            ItemCode = "A100", StockPostingId = activeRestored.StockPostingId,
            CreatedBy = "TEST", CreatedAtUtc = DateTime.UtcNow
        });
        await restored.SaveChangesAsync();
        Assert.True(await restored.PoInvoices.AsNoTracking().AnyAsync(i =>
            i.DocNo == "CN-GR-REPLAY"
            && i.Type == PoInvoiceTypes.CreditNote
            && i.Status == PoInvoiceStatuses.New
            && i.DeletedAtUtc == null
            && i.InvNo == "PI-GR-REPLAY"));
        var rejectedCreditNote = await receipt.PostAsync([earlier.BatchNo]);
        Assert.False(rejectedCreditNote.Succeeded);
        Assert.Contains("credit/debit note", rejectedCreditNote.ErrorMessage,
            StringComparison.OrdinalIgnoreCase);
        (await restored.PoInvoices.SingleAsync(i =>
            i.DocNo == "CN-GR-REPLAY")).DeletedAtUtc = DateTime.UtcNow;
        await restored.SaveChangesAsync();
        var rejectedArchivedCreditNote = await receipt.PostAsync(
            [earlier.BatchNo]);
        Assert.False(rejectedArchivedCreditNote.Succeeded);
        Assert.Contains("credit/debit note",
            rejectedArchivedCreditNote.ErrorMessage,
            StringComparison.OrdinalIgnoreCase);
        await using var unchanged = await _factory.CreateDbContextAsync();
        Assert.Equal(18m, (await unchanged.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(75m,
            (await unchanged.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(3m, (await unchanged.PoOrderDetails.SingleAsync()).RecvQty);
        Assert.Equal(laterFactId, (await unchanged.PurchaseReceiptCostSettlements
            .AsNoTracking().Where(s => s.PiDocNo == "PI-GR-REPLAY"
                && s.ReversesSettlementId == null
                && !unchanged.PurchaseReceiptCostSettlements.Any(r =>
                    r.ReversesSettlementId == s.Id))
            .SingleAsync()).ReceiptValuationFactId);
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage, false)]
    [InlineData(StockCostMethods.Fifo, false)]
    [InlineData(StockCostMethods.Standard, false)]
    [InlineData(StockCostMethods.MovingAverage, true)]
    [InlineData(StockCostMethods.Fifo, true)]
    [InlineData(StockCostMethods.Standard, true)]
    public async Task Posted_pi_rolls_back_after_backdated_gr_remap(
        string costMethod, bool lotControlled)
    {
        await EnsureActiveStockLedgerAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (costMethod == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            else if (costMethod == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db,
                    "A100", 6.5m);
            }
            int? lotId = null;
            if (lotControlled)
            {
                var master = await db.IvStockMasters.SingleAsync(m =>
                    m.ICode == "A100");
                master.LotControl = true;
                master.ExpiryControl = IvExpiryControlModes.None;
                var lot = new IvLot
                {
                    CompanyCode = "DEMO", ICode = "A100", LotNo = "LOT-1",
                    ReceiptDate = FixedToday.AddDays(-10), IsActive = true
                };
                db.IvLots.Add(lot);
                await db.SaveChangesAsync();
                lotId = lot.Id;
            }
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "A100",
                WhCode = "MAIN", LocCode = "BIN1", LotId = lotId,
                LotNo = lotControlled ? "LOT-1" : string.Empty,
                IStatus = "ACTIVE", StdQty = 15m, StdUom = "EA",
                TransDate = FixedToday.AddDays(-5)
            });
            await db.SaveChangesAsync();
            if (costMethod == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPoolAsync(db, "A100",
                [
                    new FifoLayerSeed(5m, 3m,
                        new DateTime(2026, 2, 1)),
                    new FifoLayerSeed(10m, 4m,
                        FixedToday.AddDays(-1))
                ]);
            else
                await InventoryLedgerTestFixture.SeedCostStateAsync(db,
                    "A100", 15m,
                    costMethod == StockCostMethods.Standard ? 6.5m : 3m,
                    costMethod);
        }
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync()).PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }
        var receipt = CreateGrSut(withLedger: true,
            enableBackdatedReplay: true);
        var later = await receipt.SaveNewAsync(GrRequest(po, recvQty: 3m,
            lotNo: lotControlled ? "LOT-1" : null));
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await receipt.PostAsync([later.BatchNo])).Succeeded);

        var invoiceService = CreatePiSut();
        var invoice = await invoiceService.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice,
            DocDate = FixedToday,
            VendorCode = "SUP01",
            InvNo = "SUP-REPLAY-1",
            Currency = "MYR",
            CurrRate = 1m,
            Lines =
            [
                new PoInvoiceLineRequest
                {
                    ICode = "A100", IDesc = "Stock A", Qty = 3m,
                    UnitPrice = 10m, SellingUom = "EA",
                    PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo, TaxGroup = "SR",
                    ItemGlCode = "GLPUR"
                }
            ]
        });
        Assert.True(invoice.Succeeded, invoice.ErrorMessage);
        var piDocNo = invoice.DocNo!;
        var piPost = await invoiceService.PostAsync(
            [new PoInvoiceKeyedRequest
            {
                DocNo = piDocNo,
                RowVersion = invoice.Document!.RowVersion
            }]);
        Assert.True(piPost.Succeeded, piPost.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var postedPi = await db.PoInvoices.AsNoTracking()
                .Include(i => i.Details).SingleAsync(i => i.DocNo == piDocNo);
            var settlement = await db.PurchaseReceiptCostSettlements
                .AsNoTracking().SingleAsync(s => s.PiDocNo == piDocNo);
            var laterHistory = await db.IvTrxHistories.AsNoTracking()
                .SingleAsync(h => h.BatchNo == later.BatchNo
                    && h.EntryRole == "ORIGINAL");
            Assert.Equal(postedPi.CostingRevision,
                settlement.PiCostingRevision);
            Assert.Equal(laterHistory.Id,
                settlement.ReceiptInventoryHistoryId);
            Assert.Equal(laterHistory.PoNo,
                postedPi.Details.Single().PoNo);
            Assert.Equal(laterHistory.PoRelNo,
                postedPi.Details.Single().PoRelNo);
            Assert.Equal(laterHistory.PoLineNo,
                postedPi.Details.Single().PoLineNo);
            if (lotControlled)
                Assert.Equal((await db.IvLots.SingleAsync()).Id,
                    laterHistory.ToLotId);
            Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            Assert.Equal(PoInvoiceStatuses.Posted, postedPi.Status);
        }

        var request = GrRequest(po, recvQty: 5m,
            lotNo: lotControlled ? "LOT-1" : null);
        request.TrxDate = FixedToday.AddDays(-2);
        var earlier = await receipt.SaveNewAsync(request);
        Assert.True(earlier.Succeeded, earlier.ErrorMessage);
        if (costMethod == StockCostMethods.MovingAverage && !lotControlled)
        {
            await using (var db = await _factory.CreateDbContextAsync())
            {
                (await db.PoInvoices.SingleAsync(i => i.DocNo == piDocNo))
                    .DeletedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync();
            }
            var archivedPi = await receipt.PostAsync([earlier.BatchNo]);
            Assert.False(archivedPi.Succeeded);
            Assert.Contains("one posted single-line invoice",
                archivedPi.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            await using var restoredInvoice = await _factory.CreateDbContextAsync();
            Assert.Equal(18m, (await restoredInvoice.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(3m, (await restoredInvoice.PoOrderDetails.SingleAsync()).RecvQty);
            (await restoredInvoice.PoInvoices.SingleAsync(i => i.DocNo == piDocNo))
                .DeletedAtUtc = null;
            await restoredInvoice.SaveChangesAsync();
        }
        var grPost = await receipt.PostAsync([earlier.BatchNo]);
        Assert.True(grPost.Succeeded, grPost.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var earlierFact = await db.StockValuationFacts.SingleAsync(f =>
                f.SourceDocumentType == IvTrxTypes.GoodsReceive
                && f.SourceDocumentNo == earlier.BatchNo.ToString());
            if (lotControlled)
                Assert.Equal((await db.IvLots.SingleAsync()).Id,
                    earlierFact.LotId);
            var active = await db.PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo
                    && s.ReversesSettlementId == null
                    && !db.PurchaseReceiptCostSettlements.Any(r =>
                        r.ReversesSettlementId == s.Id)).SingleAsync();
            Assert.Equal(earlierFact.Id, active.ReceiptValuationFactId);
            Assert.Equal(8m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
        }

        if (costMethod is StockCostMethods.MovingAverage
            or StockCostMethods.Fifo or StockCostMethods.Standard)
        {
            var fullCredit = await invoiceService.SaveNewAsync(new PoInvoiceSaveRequest
            {
                Type = PoInvoiceTypes.CreditNote,
                DocDate = FixedToday,
                VendorCode = "SUP01",
                InvNo = piDocNo,
                Currency = "MYR",
                CurrRate = 1m,
                Lines =
                [
                    new PoInvoiceLineRequest
                    {
                        ICode = "A100", IDesc = "Stock A", Qty = 3m,
                        UnitPrice = 10m, SellingUom = "EA",
                        PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                        PoLineNo = po.PoLineNo,
                        ReferencedInvoiceLineNo = 1,
                        TaxGroup = "SR", ItemGlCode = "GLPUR"
                    }
                ]
            });
            Assert.True(fullCredit.Succeeded, fullCredit.ErrorMessage);
            var fullCnNo = fullCredit.DocNo!;
            var fullCnPost = await invoiceService.PostAsync(
                [new PoInvoiceKeyedRequest
                {
                    DocNo = fullCnNo,
                    RowVersion = fullCredit.Document!.RowVersion
                }]);
            Assert.True(fullCnPost.Succeeded, fullCnPost.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
                Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            var extraRequest = GrRequest(po, recvQty: 1m,
                lotNo: lotControlled ? "LOT-1" : null);
            extraRequest.TrxDate = FixedToday.AddDays(-1);
            var extraReceipt = await receipt.SaveNewAsync(extraRequest);
            Assert.True(extraReceipt.Succeeded, extraReceipt.ErrorMessage);
            var zeroNetPost = await receipt.PostAsync([extraReceipt.BatchNo]);
            if (costMethod is StockCostMethods.MovingAverage
                or StockCostMethods.Fifo or StockCostMethods.Standard)
            {
                Assert.True(zeroNetPost.Succeeded, zeroNetPost.ErrorMessage);
                var extraRollback = await receipt.RollbackAsync(
                    [extraReceipt.BatchNo]);
                Assert.True(extraRollback.Succeeded,
                    extraRollback.ErrorMessage);
            }
            else
            {
                Assert.False(zeroNetPost.Succeeded);
                Assert.Contains("net invoice quantity is zero",
                    zeroNetPost.ErrorMessage,
                    StringComparison.OrdinalIgnoreCase);
            }
            var zeroNetRollback = await receipt.RollbackAsync([earlier.BatchNo]);
            if (costMethod is StockCostMethods.MovingAverage
                or StockCostMethods.Fifo or StockCostMethods.Standard)
            {
                Assert.True(zeroNetRollback.Succeeded,
                    zeroNetRollback.ErrorMessage);
                var zeroNetRepost = await receipt.PostAsync([earlier.BatchNo]);
                Assert.True(zeroNetRepost.Succeeded,
                    zeroNetRepost.ErrorMessage);
            }
            else
            {
                Assert.False(zeroNetRollback.Succeeded);
                Assert.Contains("net invoice quantity is zero",
                    zeroNetRollback.ErrorMessage,
                    StringComparison.OrdinalIgnoreCase);
            }
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(23m, (await db.IvBalLocs.SingleAsync()).StdQty);
                Assert.Equal(8m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
                if (costMethod == StockCostMethods.Standard)
                    Assert.Equal(149.5m,
                        (await db.StockCostStates.SingleAsync()).InventoryValue);
                Assert.Equal(IvBatchStatuses.New,
                    (await db.IvTrxBatches.SingleAsync(b =>
                        b.BatchNo == extraReceipt.BatchNo)).BatchStatus);
            }
            if (costMethod == StockCostMethods.MovingAverage && !lotControlled)
            {
                for (var generation = 0; generation < 2; generation++)
                {
                    var remove = await receipt.RollbackAsync([earlier.BatchNo]);
                    Assert.True(remove.Succeeded, remove.ErrorMessage);
                    var restore = await receipt.PostAsync([earlier.BatchNo]);
                    Assert.True(restore.Succeeded, restore.ErrorMessage);
                }
                var overLimit = await receipt.RollbackAsync([earlier.BatchNo]);
                Assert.False(overLimit.Succeeded);
                Assert.Contains("generation limit", overLimit.ErrorMessage,
                    StringComparison.OrdinalIgnoreCase);
                await using (var capDb = await _factory.CreateDbContextAsync())
                {
                    Assert.Equal(23m, (await capDb.IvBalLocs.SingleAsync()).StdQty);
                    Assert.Equal(8m,
                        (await capDb.PoOrderDetails.SingleAsync()).RecvQty);
                    Assert.Equal(16, await capDb.StockReplayEffects.AsNoTracking()
                        .CountAsync(x => x.EffectKind == StockReplayEffectTypes
                            .PurchaseCreditNoteCostReplacement));
                }
                await using (var archiveDb = await _factory.CreateDbContextAsync())
                {
                    (await archiveDb.PoInvoices.SingleAsync(i =>
                        i.DocNo == piDocNo)).DeletedAtUtc = DateTime.UtcNow;
                    await archiveDb.SaveChangesAsync();
                }
                var archivedZeroNetPost = await receipt.PostAsync(
                    [extraReceipt.BatchNo]);
                Assert.False(archivedZeroNetPost.Succeeded);
                Assert.Contains("one posted single-line invoice",
                    archivedZeroNetPost.ErrorMessage,
                    StringComparison.OrdinalIgnoreCase);
                var archivedZeroNetRollback = await receipt.RollbackAsync(
                    [earlier.BatchNo]);
                Assert.False(archivedZeroNetRollback.Succeeded);
                Assert.Contains("one posted single-line invoice",
                    archivedZeroNetRollback.ErrorMessage,
                    StringComparison.OrdinalIgnoreCase);
                await using var restoredPi = await _factory.CreateDbContextAsync();
                Assert.Equal(23m, (await restoredPi.IvBalLocs.SingleAsync()).StdQty);
                Assert.Equal(8m, (await restoredPi.PoOrderDetails.SingleAsync()).RecvQty);
                Assert.Equal(IvBatchStatuses.New,
                    (await restoredPi.IvTrxBatches.SingleAsync(b =>
                        b.BatchNo == extraReceipt.BatchNo)).BatchStatus);
                (await restoredPi.PoInvoices.SingleAsync(i =>
                    i.DocNo == piDocNo)).DeletedAtUtc = null;
                await restoredPi.SaveChangesAsync();
            }
            var postedFullCn = (await invoiceService.GetAsync(fullCnNo)).Document!;
            var fullCnRollback = await invoiceService.RollbackAsync(
                [new PoInvoiceKeyedRequest
                {
                    DocNo = fullCnNo,
                    RowVersion = postedFullCn.RowVersion
                }]);
            Assert.True(fullCnRollback.Succeeded, fullCnRollback.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
                Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
        }

        var credit = await invoiceService.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.CreditNote,
            DocDate = FixedToday,
            VendorCode = "SUP01",
            InvNo = piDocNo,
            Currency = "MYR",
            CurrRate = 1m,
            Lines =
            [
                new PoInvoiceLineRequest
                {
                    ICode = "A100", IDesc = "Stock A", Qty = 1m,
                    UnitPrice = 10m, SellingUom = "EA",
                    PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo,
                    ReferencedInvoiceLineNo = 1,
                    TaxGroup = "SR", ItemGlCode = "GLPUR"
                }
            ]
        });
        Assert.True(credit.Succeeded, credit.ErrorMessage);
        var cnDocNo = credit.DocNo!;
        if (costMethod == StockCostMethods.MovingAverage && !lotControlled)
        {
            await using var archiveDb = await _factory.CreateDbContextAsync();
            (await archiveDb.PoInvoices.SingleAsync(i => i.DocNo == cnDocNo))
                .DeletedAtUtc = DateTime.UtcNow;
            await archiveDb.SaveChangesAsync();
        }
        var grRollbackWithNewCn = await receipt.RollbackAsync(
            [earlier.BatchNo]);
        Assert.True(grRollbackWithNewCn.Succeeded,
            grRollbackWithNewCn.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(18m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(3m, SignedPiSettlementQty(await db
                .PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo).ToArrayAsync()));
        }
        var grRepostWithNewCn = await receipt.PostAsync(
            [earlier.BatchNo]);
        Assert.True(grRepostWithNewCn.Succeeded,
            grRepostWithNewCn.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(23m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(8m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(3m, SignedPiSettlementQty(await db
                .PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo).ToArrayAsync()));
        }
        if (costMethod == StockCostMethods.MovingAverage && !lotControlled)
        {
            await using var restoredDraft = await _factory.CreateDbContextAsync();
            (await restoredDraft.PoInvoices.SingleAsync(i => i.DocNo == cnDocNo))
                .DeletedAtUtc = null;
            await restoredDraft.SaveChangesAsync();
        }
        var currentCredit = (await invoiceService.GetAsync(cnDocNo)).Document!;
        var cnPost = await invoiceService.PostAsync(
            [new PoInvoiceKeyedRequest
            {
                DocNo = cnDocNo,
                RowVersion = currentCredit.RowVersion
            }]);
        Assert.True(cnPost.Succeeded, cnPost.ErrorMessage);
        if (costMethod == StockCostMethods.MovingAverage && !lotControlled)
            await AssertCreditNoteReplacementOwnerResolutionAsync(
                cnDocNo, earlier.BatchNo);
        string expectedRemovalPlanHash;
        long expectedRemovalWatermark;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var original = await db.IvTrxHistories.AsNoTracking()
                .SingleAsync(h => h.BatchNo == earlier.BatchNo
                    && h.EntryRole == "ORIGINAL"
                    && !db.IvTrxHistories.Any(r =>
                        r.ReversesHistoryId == h.Id));
            var owner = await db.StockPostings.AsNoTracking()
                .SingleAsync(p => p.Id == original.StockPostingId);
            var key = new StockReplayEventKey(original.TrxDtTime,
                StockReplayEventKey.OrdinaryClass, owner.PostingSequence,
                $"H{original.Id:D10}", 0);
            var physical = await StockReplayPhysicalPlanner.BuildRemovalAsync(
                db, "DEMO", "HQ", original.ToBalLocId!.Value,
                new StockReplayPhysicalEvent(original.Id, key,
                    original.ToStdQty!.Value));
            expectedRemovalWatermark = physical.BranchWatermark;
            expectedRemovalPlanHash = costMethod switch
            {
                StockCostMethods.MovingAverage =>
                    (await StockReplayWacRemovalPlanner.BuildAsync(db,
                        "DEMO", "HQ", original.ICode!, physical)).PlanHash,
                StockCostMethods.Fifo =>
                    (await StockReplayFifoRemovalPlanner.BuildAsync(db,
                        "DEMO", "HQ", original.ICode!, physical)).PlanHash,
                _ => physical.PlanHash
            };
        }
        var grRollbackWithPostedCn = await receipt.RollbackAsync(
            [earlier.BatchNo]);
        if (costMethod is StockCostMethods.MovingAverage
            or StockCostMethods.Fifo or StockCostMethods.Standard)
        {
            Assert.True(grRollbackWithPostedCn.Succeeded,
                grRollbackWithPostedCn.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(18m, (await db.IvBalLocs.SingleAsync()).StdQty);
                Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
                if (costMethod == StockCostMethods.Standard)
                    Assert.Equal(117m,
                        (await db.StockCostStates.SingleAsync()).InventoryValue);
                var cnOwnerId = await db.StockPostings.AsNoTracking()
                    .Where(p => p.SourceModule == "PROCUREMENT"
                        && p.SourceDocumentType == "PO_INVOICE_CN"
                        && p.SourceDocumentNo == cnDocNo
                        && p.PostingRole == "PRIMARY")
                    .Select(p => p.Id).SingleAsync();
                Assert.Equal(2, await db.StockReplayEffects.AsNoTracking()
                    .CountAsync(x => x.BusinessOwnerPostingId == cnOwnerId
                        && x.EffectKind == StockReplayEffectTypes
                            .PurchaseCreditNoteCostReplacement));
                var replayRunId = await db.StockReplayEffects.AsNoTracking()
                    .Where(x => x.BusinessOwnerPostingId == cnOwnerId
                        && x.EffectKind == StockReplayEffectTypes
                            .PurchaseCreditNoteCostReplacement)
                    .Select(x => x.ReplayRunId).Distinct().SingleAsync();
                var run = await db.StockReplayRuns.AsNoTracking()
                    .SingleAsync(r => r.Id == replayRunId);
                var root = await db.StockPostings.AsNoTracking()
                    .SingleAsync(p => p.Id == run.RootStockPostingId);
                Assert.Equal(expectedRemovalWatermark, run.PlanWatermark);
                if (costMethod == StockCostMethods.Standard)
                {
                    Assert.Equal(64, run.PlanHash.Length);
                    Assert.NotEqual(expectedRemovalPlanHash, run.PlanHash);
                }
                else
                    Assert.Equal(expectedRemovalPlanHash, run.PlanHash);
                Assert.Equal(run.PlanWatermark + 1, root.PostingSequence);
            }
            var grRepostWithPostedCn = await receipt.PostAsync(
                [earlier.BatchNo]);
            Assert.True(grRepostWithPostedCn.Succeeded,
                grRepostWithPostedCn.ErrorMessage);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(23m, (await db.IvBalLocs.SingleAsync()).StdQty);
                Assert.Equal(8m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
                if (costMethod == StockCostMethods.Standard)
                    Assert.Equal(149.5m,
                        (await db.StockCostStates.SingleAsync()).InventoryValue);
                var cnOwnerId = await db.StockPostings.AsNoTracking()
                    .Where(p => p.SourceModule == "PROCUREMENT"
                        && p.SourceDocumentType == "PO_INVOICE_CN"
                        && p.SourceDocumentNo == cnDocNo
                        && p.PostingRole == "PRIMARY")
                    .Select(p => p.Id).SingleAsync();
                Assert.Equal(4, await db.StockReplayEffects.AsNoTracking()
                    .CountAsync(x => x.BusinessOwnerPostingId == cnOwnerId
                        && x.EffectKind == StockReplayEffectTypes
                            .PurchaseCreditNoteCostReplacement));
            }
        }
        else
        {
            Assert.False(grRollbackWithPostedCn.Succeeded);
            Assert.Contains("credit/debit note",
                grRollbackWithPostedCn.ErrorMessage,
                StringComparison.OrdinalIgnoreCase);
        }
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(2m,
                (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            var postedPi = await db.PoInvoices.AsNoTracking()
                .Include(i => i.Details).SingleAsync(i => i.DocNo == piDocNo);
            var piPostingId = await db.StockPostings.AsNoTracking()
                .Where(p => p.SourceModule == "PROCUREMENT"
                    && p.SourceDocumentType == "PO_INVOICE"
                    && p.SourceDocumentNo == piDocNo
                    && p.PostingRole == "PRIMARY")
                .Select(p => p.Id).SingleAsync();
            var partial = await new PurchaseReceiptCostSettlementService()
                .ReverseInvoiceAsync(db, postedPi, piPostingId, "TEST");
            Assert.False(partial.Succeeded);
            Assert.Contains("partially reversed settlement",
                partial.Error, StringComparison.OrdinalIgnoreCase);
        }
        if (costMethod == StockCostMethods.MovingAverage && !lotControlled)
        {
            await using (var archiveDb = await _factory.CreateDbContextAsync())
            {
                (await archiveDb.PoInvoices.SingleAsync(i => i.DocNo == cnDocNo))
                    .DeletedAtUtc = DateTime.UtcNow;
                await archiveDb.SaveChangesAsync();
            }
            var archivedCnRollback = await receipt.RollbackAsync(
                [earlier.BatchNo]);
            Assert.False(archivedCnRollback.Succeeded);
            Assert.Contains("credit/debit note", archivedCnRollback.ErrorMessage,
                StringComparison.OrdinalIgnoreCase);
            var nextRequest = GrRequest(po, recvQty: 1m);
            nextRequest.TrxDate = FixedToday.AddDays(-1);
            var next = await receipt.SaveNewAsync(nextRequest);
            Assert.True(next.Succeeded, next.ErrorMessage);
            var archivedCnPost = await receipt.PostAsync([next.BatchNo]);
            Assert.False(archivedCnPost.Succeeded);
            Assert.Contains("credit/debit note", archivedCnPost.ErrorMessage,
                StringComparison.OrdinalIgnoreCase);
            await using (var verifyDb = await _factory.CreateDbContextAsync())
            {
                Assert.Equal(23m, (await verifyDb.IvBalLocs.SingleAsync()).StdQty);
                Assert.Equal(8m, (await verifyDb.PoOrderDetails.SingleAsync()).RecvQty);
                Assert.Equal(IvBatchStatuses.New,
                    (await verifyDb.IvTrxBatches.SingleAsync(b =>
                        b.BatchNo == next.BatchNo)).BatchStatus);
                (await verifyDb.PoInvoices.SingleAsync(i => i.DocNo == cnDocNo))
                    .DeletedAtUtc = null;
                await verifyDb.SaveChangesAsync();
            }
            await using var db = await _factory.CreateDbContextAsync();
            var postedNote = await db.PoInvoices.AsNoTracking()
                .Include(i => i.Details).SingleAsync(i => i.DocNo == cnDocNo);
            var cnPrimaryId = await db.StockPostings.AsNoTracking()
                .Where(p => p.SourceModule == "PROCUREMENT"
                    && p.SourceDocumentType == "PO_INVOICE_CN"
                    && p.SourceDocumentNo == cnDocNo
                    && p.PostingRole == "PRIMARY")
                .Select(p => p.Id).SingleAsync();
            var adjustment = await db.PurchaseCostAdjustments.AsNoTracking()
                .SingleAsync(a =>
                a.StockPostingId == cnPrimaryId
                && a.SourceDocumentType == "PO_INVOICE_CN");
            await db.PurchaseCostAdjustments.Where(a => a.Id == adjustment.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(a => a.BaseQty,
                    adjustment.BaseQty + 1m));
            var mismatched = await new PurchaseReceiptCostSettlementService()
                .RollbackCreditNoteAsync(db, postedNote,
                    cnPrimaryId, cnPrimaryId, "TEST");
            Assert.False(mismatched.Succeeded);
            Assert.Contains("active costing generation", mismatched.Error,
                StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            await db.PurchaseCostAdjustments.Where(a => a.Id == adjustment.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(a => a.BaseQty,
                    adjustment.BaseQty));
        }
        var postedCredit = (await invoiceService.GetAsync(cnDocNo)).Document!;
        var cnRollback = await invoiceService.RollbackAsync(
            [new PoInvoiceKeyedRequest
            {
                DocNo = cnDocNo,
                RowVersion = postedCredit.RowVersion
            }]);
        Assert.True(cnRollback.Succeeded, cnRollback.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(3m,
                (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            Assert.Equal(3m, SignedPiSettlementQty(await db
                .PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo).ToArrayAsync()));
            var rolledBackCredit = await db.PoInvoices.AsNoTracking()
                .Include(i => i.Details).SingleAsync(i => i.DocNo == cnDocNo);
            var cnPrimary = await db.StockPostings.AsNoTracking()
                .Where(p => p.SourceModule == "PROCUREMENT"
                    && p.SourceDocumentType == "PO_INVOICE_CN"
                    && p.SourceDocumentNo == cnDocNo
                    && p.PostingRole == "PRIMARY")
                .SingleAsync();
            rolledBackCredit.CostingRevision = cnPrimary.DocumentRevision;
            var stale = await new PurchaseReceiptCostSettlementService()
                .RollbackCreditNoteAsync(db, rolledBackCredit,
                    cnPrimary.Id, cnPrimary.Id, "TEST");
            Assert.False(stale.Succeeded);
            Assert.Contains("active costing generation", stale.Error,
                StringComparison.OrdinalIgnoreCase);
        }

        var grRollbackWithDraftCn = await receipt.RollbackAsync(
            [earlier.BatchNo]);
        Assert.True(grRollbackWithDraftCn.Succeeded,
            grRollbackWithDraftCn.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(18m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(3m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(3m, SignedPiSettlementQty(await db
                .PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo).ToArrayAsync()));
        }
        var grRepostWithDraftCn = await receipt.PostAsync(
            [earlier.BatchNo]);
        Assert.True(grRepostWithDraftCn.Succeeded,
            grRepostWithDraftCn.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(23m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(8m, (await db.PoOrderDetails.SingleAsync()).RecvQty);
            Assert.Equal(3m, SignedPiSettlementQty(await db
                .PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo).ToArrayAsync()));
        }

        var reopenedCredit = (await invoiceService.GetAsync(cnDocNo)).Document!;
        Assert.Equal(PoInvoiceStatuses.New, reopenedCredit.Status);
        var cnRepost = await invoiceService.PostAsync(
            [new PoInvoiceKeyedRequest
            {
                DocNo = cnDocNo,
                RowVersion = reopenedCredit.RowVersion
            }]);
        Assert.True(cnRepost.Succeeded, cnRepost.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(2m,
                (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            Assert.Equal(2m, SignedPiSettlementQty(await db
                .PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo).ToArrayAsync()));
        }
        var repostedCredit = (await invoiceService.GetAsync(cnDocNo)).Document!;
        var cnSecondRollback = await invoiceService.RollbackAsync(
            [new PoInvoiceKeyedRequest
            {
                DocNo = cnDocNo,
                RowVersion = repostedCredit.RowVersion
            }]);
        Assert.True(cnSecondRollback.Succeeded,
            cnSecondRollback.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(3m,
                (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            Assert.Equal(3m, SignedPiSettlementQty(await db
                .PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo).ToArrayAsync()));
        }

        var postedInvoice = (await invoiceService.GetAsync(piDocNo)).Document!;
        var piRollback = await invoiceService.RollbackAsync(
            [new PoInvoiceKeyedRequest
            {
                DocNo = piDocNo,
                RowVersion = postedInvoice.RowVersion
            }]);
        Assert.True(piRollback.Succeeded, piRollback.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(0m, (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            Assert.Equal(0m, SignedPiSettlementQty(await db
                .PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo).ToArrayAsync()));
            Assert.False(await db.PurchaseReceiptCostSettlements.AsNoTracking()
                .AnyAsync(s => s.PiDocNo == piDocNo
                    && s.ReversesSettlementId == null
                    && !db.PurchaseReceiptCostSettlements.Any(r =>
                        r.ReversesSettlementId == s.Id)));
            Assert.Equal(23m, (await db.IvBalLocs.SingleAsync()).StdQty);
            Assert.Equal(costMethod switch
                {
                    StockCostMethods.Fifo => 135m,
                    StockCostMethods.Standard => 149.5m,
                    _ => 125m
                },
                (await db.StockCostStates.SingleAsync()).InventoryValue);
        }
        var grRollback = await receipt.RollbackAsync([earlier.BatchNo]);
        Assert.True(grRollback.Succeeded, grRollback.ErrorMessage);
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Equal(18m, (await restored.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(costMethod switch
            {
                StockCostMethods.Fifo => 85m,
                StockCostMethods.Standard => 117m,
                _ => 75m
            },
            (await restored.StockCostStates.SingleAsync()).InventoryValue);
        Assert.Equal(3m, (await restored.PoOrderDetails.SingleAsync()).RecvQty);

        var reopenedInvoice = (await invoiceService.GetAsync(piDocNo)).Document!;
        Assert.Equal(PoInvoiceStatuses.New, reopenedInvoice.Status);
        var piRepost = await invoiceService.PostAsync(
            [new PoInvoiceKeyedRequest
            {
                DocNo = piDocNo,
                RowVersion = reopenedInvoice.RowVersion
            }]);
        Assert.True(piRepost.Succeeded, piRepost.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(3m,
                (await db.PoOrderDetails.SingleAsync()).InvoicedQty);
            Assert.Equal(3m, SignedPiSettlementQty(await db
                .PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo).ToArrayAsync()));
            var currentRevision = await db.PoInvoices.AsNoTracking()
                .Where(i => i.DocNo == piDocNo)
                .Select(i => i.CostingRevision).SingleAsync();
            var active = await db.PurchaseReceiptCostSettlements.AsNoTracking()
                .Where(s => s.PiDocNo == piDocNo
                    && s.PiCostingRevision == currentRevision
                    && s.ReversesSettlementId == null
                    && !db.PurchaseReceiptCostSettlements.Any(r =>
                        r.ReversesSettlementId == s.Id)).SingleAsync();
            Assert.Equal(later.BatchNo, active.ReceiptBatchNo);
        }
        var repostedInvoice = (await invoiceService.GetAsync(piDocNo)).Document!;
        var piSecondRollback = await invoiceService.RollbackAsync(
            [new PoInvoiceKeyedRequest
            {
                DocNo = piDocNo,
                RowVersion = repostedInvoice.RowVersion
            }]);
        Assert.True(piSecondRollback.Succeeded,
            piSecondRollback.ErrorMessage);
        await using var final = await _factory.CreateDbContextAsync();
        Assert.Equal(0m,
            (await final.PoOrderDetails.SingleAsync()).InvoicedQty);
        Assert.Equal(0m, SignedPiSettlementQty(await final
            .PurchaseReceiptCostSettlements.AsNoTracking()
            .Where(s => s.PiDocNo == piDocNo).ToArrayAsync()));
    }

    [Fact]
    public async Task Zero_variance_pi_remap_moves_active_allocation_to_earlier_gr_root()
    {
        await EnsureActiveStockLedgerAsync();
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        var receipt = CreateGrSut(withLedger: true);
        var earlier = await receipt.SaveNewAsync(GrRequest(po, recvQty: 4m));
        Assert.True(earlier.Succeeded, earlier.ErrorMessage);
        Assert.True((await receipt.PostAsync([earlier.BatchNo])).Succeeded);
        var later = await receipt.SaveNewAsync(GrRequest(po, recvQty: 3m));
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await receipt.PostAsync([later.BatchNo])).Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        var facts = await db.StockValuationFacts
            .Where(f => f.SourceDocumentType == IvTrxTypes.GoodsReceive)
            .OrderBy(f => f.StockPosting!.PostingSequence).ToArrayAsync();
        Assert.Equal(2, facts.Length);
        var invoice = new PoInvoice
        {
            CompanyCode = "DEMO", BranchCode = "HQ",
            DocNo = "PI-ZERO-REMAP", Type = PoInvoiceTypes.Invoice,
            Status = PoInvoiceStatuses.Posted, VendorCode = "VEND",
            DocDate = FixedToday, CurrRate = 1m,
            Details =
            [
                new PoInvoiceDetail
                {
                    CompanyCode = "DEMO", BranchCode = "HQ",
                    DocNo = "PI-ZERO-REMAP", Line = 1, ICode = "A100",
                    StdQty = 3m, NetAmount = 30m,
                    PoNo = po.PoNo, PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo
                }
            ]
        };
        db.PoInvoices.Add(invoice);
        var oldSettlement = new PurchaseReceiptCostSettlement
        {
            CompanyCode = "DEMO", BranchCode = "HQ",
            PiDocNo = invoice.DocNo, PiLineNo = 1,
            PoNo = po.PoNo, PoRelNo = po.PoRelNo,
            PoLineNo = po.PoLineNo, ItemCode = "A100",
            ReceiptValuationFactId = facts[1].Id,
            ReceiptInventoryHistoryId = facts[1].InventoryHistoryId,
            ReceiptBatchNo = later.BatchNo,
            SettledBaseQty = 3m,
            ReceiptCommercialUnitCost = 10m,
            ReceiptCommercialBaseAmount = 30m,
            ReceiptValuationUnitCost = 10m,
            ReceiptValuationBaseAmount = 30m,
            AllocatedActualBaseAmount = 30m,
            StockPostingId = facts[1].StockPostingId,
            CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
        };
        db.PurchaseReceiptCostSettlements.Add(oldSettlement);
        var oldAdjustment = new PurchaseCostAdjustment
        {
            CompanyCode = "DEMO", BranchCode = "HQ",
            AdjustmentType = "PURCHASE_PRICE_VARIANCE",
            SourceDocumentType = "PO_INVOICE",
            SourceDocumentNo = invoice.DocNo,
            SourceDocumentLine = 1,
            PoNo = po.PoNo, PoRelNo = po.PoRelNo,
            PoLineNo = po.PoLineNo, ItemCode = "A100",
            CostMethod = StockCostMethods.MovingAverage,
            BaseQty = 3m, ActualBaseAmount = 30m,
            ReferenceBaseAmount = 30m,
            CommercialReferenceAmount = 30m,
            StockPostingId = facts[1].StockPostingId,
            CreatedAtUtc = DateTime.UtcNow, CreatedBy = "TEST"
        };
        db.PurchaseCostAdjustments.Add(oldAdjustment);
        await db.SaveChangesAsync();

        await using var tx = await db.Database.BeginTransactionAsync();
        var posting = await db.StockPostings.SingleAsync(p =>
            p.Id == facts[0].StockPostingId);
        posting.SealedAtUtc = null;
        await db.SaveChangesAsync();
        var root = new StockPostingContext(db,
            await db.StockLedgerEpochs.SingleAsync(), posting, "TEST");
        var result = await new PurchaseReceiptCostSettlementService()
            .RemapValueNeutralInvoiceAsync(root, invoice,
                new PurchaseCostAdjustmentPostingService(null!,
                    new StockValueAdjustmentWriter()));
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(facts[0].Id,
            Assert.Single(result.Settlements).ReceiptValuationFactId);
        var settlements = await db.PurchaseReceiptCostSettlements.AsNoTracking()
            .Where(s => s.PiDocNo == invoice.DocNo).ToArrayAsync();
        Assert.Equal(3, settlements.Length);
        Assert.Contains(settlements, s =>
            s.ReversesSettlementId == oldSettlement.Id);
        var adjustments = await db.PurchaseCostAdjustments.AsNoTracking()
            .Where(a => a.SourceDocumentNo == invoice.DocNo).ToArrayAsync();
        Assert.Equal(3, adjustments.Length);
        Assert.Contains(adjustments, a =>
            a.ReversesAdjustmentId == oldAdjustment.Id);

        await db.PoInvoiceDetails
            .Where(d => d.CompanyCode == "DEMO"
                && d.BranchCode == "HQ"
                && d.DocNo == invoice.DocNo && d.Line == 1)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.NetAmount, 33m));
        await Assert.ThrowsAsync<StockLedgerException>(() =>
            new PurchaseReceiptCostSettlementService()
                .RemapValueNeutralInvoiceAsync(root, invoice,
                    new PurchaseCostAdjustmentPostingService(null!,
                        new StockValueAdjustmentWriter())));
        await tx.RollbackAsync();
        await using var restored = await _factory.CreateDbContextAsync();
        Assert.Single(await restored.PurchaseReceiptCostSettlements
            .Where(s => s.PiDocNo == invoice.DocNo).ToArrayAsync());
        Assert.Single(await restored.PurchaseCostAdjustments
            .Where(a => a.SourceDocumentNo == invoice.DocNo).ToArrayAsync());
        Assert.NotNull((await restored.StockPostings.SingleAsync(p =>
            p.Id == facts[0].StockPostingId)).SealedAtUtc);
    }

    [Fact]
    public async Task Pi_rollback_reverses_active_replacement_settlement_generation()
    {
        await EnsureActiveStockLedgerAsync();
        var po = await CreatePoAsync(qty: 10m, unitPrice: 10m);
        var receipt = CreateGrSut(withLedger: true);
        var saved = await receipt.SaveNewAsync(GrRequest(po, recvQty: 4m));
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        Assert.True((await receipt.PostAsync([saved.BatchNo])).Succeeded);

        await using var db = await _factory.CreateDbContextAsync();
        var fact = await db.StockValuationFacts.SingleAsync(f =>
            f.SourceDocumentType == IvTrxTypes.GoodsReceive);
        PurchaseReceiptCostSettlement Settlement(long? reversesId = null) => new()
        {
            CompanyCode = "DEMO", BranchCode = "HQ",
            PiDocNo = "PI-REMAP", PiLineNo = 1,
            PiCostingRevision = 0,
            PoNo = po.PoNo, PoRelNo = po.PoRelNo,
            PoLineNo = po.PoLineNo, ItemCode = "A100",
            ReceiptValuationFactId = fact.Id,
            ReceiptInventoryHistoryId = fact.InventoryHistoryId,
            ReceiptBatchNo = saved.BatchNo,
            SettledBaseQty = 2m,
            ReceiptCommercialUnitCost = 10m,
            ReceiptCommercialBaseAmount = 20m,
            ReceiptValuationUnitCost = 10m,
            ReceiptValuationBaseAmount = 20m,
            AllocatedActualBaseAmount = 20m,
            StockPostingId = fact.StockPostingId,
            ReversesSettlementId = reversesId,
            CreatedAtUtc = DateTime.UtcNow,
            CreatedBy = "TEST"
        };
        var original = Settlement();
        db.PurchaseReceiptCostSettlements.Add(original);
        await db.SaveChangesAsync();
        db.PurchaseReceiptCostSettlements.Add(Settlement(original.Id));
        var replacement = Settlement();
        db.PurchaseReceiptCostSettlements.Add(replacement);
        await db.SaveChangesAsync();

        var invoice = new PoInvoice
        {
            CompanyCode = "DEMO", BranchCode = "HQ",
            DocNo = "PI-REMAP", Type = PoInvoiceTypes.Invoice,
            CostingRevision = 0
        };
        var missingAdjustment = await new PurchaseReceiptCostSettlementService()
            .ReverseInvoiceAsync(db, invoice, fact.StockPostingId, "TEST");
        Assert.False(missingAdjustment.Succeeded);
        Assert.Contains("adjustment evidence", missingAdjustment.Error,
            StringComparison.OrdinalIgnoreCase);

        PurchaseCostAdjustment Adjustment(long? reversesId = null) => new()
        {
            CompanyCode = "DEMO", BranchCode = "HQ",
            AdjustmentType = "PURCHASE_PRICE_VARIANCE",
            SourceDocumentType = "PO_INVOICE",
            SourceDocumentNo = "PI-REMAP",
            SourceDocumentLine = 1,
            SourceCostingRevision = 0,
            PoNo = po.PoNo, PoRelNo = po.PoRelNo,
            PoLineNo = po.PoLineNo, ItemCode = "A100",
            CostMethod = StockCostMethods.MovingAverage,
            BaseQty = 2m, ActualBaseAmount = 20m,
            ReferenceBaseAmount = 20m,
            TotalAdjustmentAmount = 0m,
            InventoryAdjustmentAmount = 0m,
            ConsumedVarianceAmount = 0m,
            StockPostingId = fact.StockPostingId,
            ReversesAdjustmentId = reversesId,
            CreatedAtUtc = DateTime.UtcNow,
            CreatedBy = "TEST"
        };
        var originalAdjustment = Adjustment();
        db.PurchaseCostAdjustments.Add(originalAdjustment);
        await db.SaveChangesAsync();
        db.PurchaseCostAdjustments.Add(Adjustment(originalAdjustment.Id));
        var replacementAdjustment = Adjustment();
        db.PurchaseCostAdjustments.Add(replacementAdjustment);
        await db.SaveChangesAsync();

        await db.PurchaseCostAdjustments
            .Where(x => x.Id == replacementAdjustment.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.BaseQty, 1m));
        var mismatchedAdjustment = await new PurchaseReceiptCostSettlementService()
            .ReverseInvoiceAsync(db, invoice, fact.StockPostingId, "TEST");
        Assert.False(mismatchedAdjustment.Succeeded);
        Assert.Contains("adjustment evidence", mismatchedAdjustment.Error,
            StringComparison.OrdinalIgnoreCase);
        await db.PurchaseCostAdjustments
            .Where(x => x.Id == replacementAdjustment.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.BaseQty, 2m));

        invoice.Status = PoInvoiceStatuses.Posted;
        invoice.Details.Add(new PoInvoiceDetail
        {
            CompanyCode = "DEMO", BranchCode = "HQ",
            DocNo = invoice.DocNo, Line = 1, ICode = "A100",
            StdQty = 2m, NetAmount = 20m,
            PoNo = po.PoNo, PoRelNo = po.PoRelNo,
            PoLineNo = po.PoLineNo
        });
        var credit = new PoInvoice
        {
            CompanyCode = "DEMO", BranchCode = "HQ",
            DocNo = "CN-REMAP", Type = PoInvoiceTypes.CreditNote,
            InvNo = invoice.DocNo,
            Details =
            [
                new PoInvoiceDetail
                {
                    CompanyCode = "DEMO", BranchCode = "HQ",
                    DocNo = "CN-REMAP", Line = 1, ICode = "A100",
                    StdQty = 1m, ReferencedInvoiceLineNo = 1
                }
            ]
        };
        var creditReversal = await new PurchaseReceiptCostSettlementService()
            .ReverseCreditNoteAsync(db, credit, invoice,
                StockCostMethods.MovingAverage, fact.StockPostingId, "TEST");
        Assert.True(creditReversal.Succeeded, creditReversal.Error);
        Assert.Equal(replacement.Id,
            Assert.Single(creditReversal.Settlements).ReversesSettlementId);
        Assert.Equal(replacementAdjustment.Id,
            Assert.Single(creditReversal.Adjustments).ReversesAdjustmentId);
        db.ChangeTracker.Clear();

        var reversed = await new PurchaseReceiptCostSettlementService()
            .ReverseInvoiceAsync(db, invoice, fact.StockPostingId, "TEST");
        Assert.True(reversed.Succeeded, reversed.Error);
        var reversal = Assert.Single(reversed.Settlements);
        Assert.Equal(replacement.Id, reversal.ReversesSettlementId);
        Assert.NotEqual(original.Id, reversal.ReversesSettlementId);
        var adjustmentReversal = Assert.Single(reversed.Adjustments);
        Assert.Equal(replacementAdjustment.Id,
            adjustmentReversal.ReversesAdjustmentId);
        await db.SaveChangesAsync();
        var again = await new PurchaseReceiptCostSettlementService()
            .ReverseInvoiceAsync(db, invoice, fact.StockPostingId, "TEST");
        Assert.False(again.Succeeded);
    }

    [Fact]
    public async Task Ledger_post_rollback_repost_updates_status_and_RecvQty()
    {
        await EnsureActiveStockLedgerAsync();
        var po = await CreatePoAsync(qty: 10m, unitPrice: 3.50m);
        var sut = CreateGrSut(withLedger: true);
        var save = await sut.SaveNewAsync(GrRequest(po, recvQty: 4m));
        Assert.True(save.Succeeded, save.ErrorMessage);

        Assert.True((await sut.PostAsync([save.BatchNo])).Succeeded, "initial post");
        Assert.True((await sut.RollbackAsync([save.BatchNo])).Succeeded, "rollback");

        var repost = await sut.PostAsync([save.BatchNo]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        Assert.Equal(1, repost.SucceededCount);

        await using var db = await _factory.CreateDbContextAsync();
        var batch = await db.IvTrxBatches.SingleAsync(x => x.BatchNo == save.BatchNo);
        Assert.Equal(IvBatchStatuses.Posted, batch.BatchStatus);
        var detail = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
        Assert.Equal(4m, detail.RecvQty);
        Assert.Equal(6m, detail.BalanceQty);
        Assert.True(await db.IvTrxBatchDetails.AnyAsync(x => x.BatchId == batch.Id && x.DocumentRevision > 0));
    }

    [Theory]
    [InlineData(StockCostMethods.MovingAverage)]
    [InlineData(StockCostMethods.Standard)]
    [InlineData(StockCostMethods.Fifo)]
    public Task Multiline_gr_same_po_line_enforces_aggregate_po_tolerance_and_rollback_floors(string method) =>
        ExerciseMultilineGrAggregatePoLimitsAsync(method, runConcurrentRace: false);

    [Fact]
    public async Task Multiline_non_stock_gr_same_po_line_enforces_aggregate_po_tolerance_and_rollback_floors()
    {
        var po = await CreatePoAsync(qty: 10m, unitPrice: 25m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.PoOrders.SingleAsync(x => x.PoNo == po.PoNo);
            var line = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
            order.OneTime = true;
            line.OneTime = true;
            await db.SaveChangesAsync();
        }

        var gr = CreateGrSut(withLedger: false, postingToday: FixedToday);
        var overDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.NonStockGoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest { PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo, ToRecvQty = 6m },
                new IvGoodsReceiptLineRequest { PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo, ToRecvQty = 6m }
            ]
        });
        Assert.True(overDraft.Succeeded, overDraft.ErrorMessage);
        var overPost = await gr.PostAsync([overDraft.BatchNo]);
        Assert.False(overPost.Succeeded, "Two NG lines referencing one PO line must not exceed PO receive tolerance in aggregate.");
        Assert.Contains("exceeds allowed receive quantity", overPost.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var poLine = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
            Assert.Equal(0m, poLine.RecvQty);
            Assert.Equal(10m, poLine.BalanceQty);
            Assert.Equal(IvBatchStatuses.New, (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == overDraft.BatchNo)).BatchStatus);
        }

        var validDraft = await gr.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.NonStockGoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest { PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo, ToRecvQty = 5m },
                new IvGoodsReceiptLineRequest { PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo, ToRecvQty = 5m }
            ]
        });
        Assert.True(validDraft.Succeeded, validDraft.ErrorMessage);
        Assert.True((await gr.PostAsync([validDraft.BatchNo])).Succeeded);

        var pi = CreatePiSut(postingToday: FixedToday);
        var savedPi = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice,
            DocDate = FixedToday,
            VendorCode = "SUP01",
            InvNo = "SUP-NG-INV-1",
            Currency = "MYR",
            CurrRate = 1m,
            Lines =
            [
                new PoInvoiceLineRequest
                {
                    ICode = "A100", IDesc = "Stock A", Qty = 4m, UnitPrice = 25m, SellingUom = "EA",
                    PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo, TaxGroup = "SR", ItemGlCode = "GLPUR"
                }
            ]
        });
        Assert.True(savedPi.Succeeded, savedPi.ErrorMessage);
        Assert.True((await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = savedPi.DocNo!, RowVersion = savedPi.Document!.RowVersion }])).Succeeded);

        var blockedRollback = await gr.RollbackAsync([validDraft.BatchNo]);
        Assert.False(blockedRollback.Succeeded, "Two NG lines on one PO line must not roll back below invoiced quantity in aggregate.");
        Assert.Contains("below invoiced quantity", blockedRollback.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var poLine = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
            Assert.Equal(10m, poLine.RecvQty);
            Assert.Equal(4m, poLine.InvoicedQty);
            Assert.Equal(IvBatchStatuses.Posted, (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == validDraft.BatchNo)).BatchStatus);
        }

        var postedPi = (await pi.GetAsync(savedPi.DocNo!)).Document!;
        Assert.True((await pi.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = postedPi.DocNo, RowVersion = postedPi.RowVersion }])).Succeeded);
        Assert.True((await gr.RollbackAsync([validDraft.BatchNo])).Succeeded);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var poLine = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
            Assert.Equal(0m, poLine.RecvQty);
            Assert.Equal(10m, poLine.BalanceQty);
        }

        var repost = await gr.PostAsync([validDraft.BatchNo]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
            Assert.Equal(10m, (await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty);
    }

    [MultiWacReceiptSqlFact]
    [Trait(TestCategories.Name, TestCategories.SqlServer)]
    public async Task SqlServer_multiline_gr_same_po_line_enforces_aggregate_po_limits()
    {
        await PreparePurchaseReplaySqlFixtureAsync();
        await ExerciseMultilineGrAggregatePoLimitsAsync(StockCostMethods.MovingAverage, runConcurrentRace: true);
    }

    private async Task ExerciseMultilineGrAggregatePoLimitsAsync(string method, bool runConcurrentRace)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (!await db.IvLocations.AnyAsync(x =>
                    x.CompanyCode == "DEMO" && x.BranchCode == "HQ"
                    && x.WarehouseCode == "MAIN" && x.LocCode == "BIN2"))
            {
                db.IvLocations.Add(new IvLocation
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    WarehouseCode = "MAIN",
                    LocCode = "BIN2",
                    IsActive = true
                });
                await db.SaveChangesAsync();
            }

            await InventoryLedgerTestFixture.SeedActiveEpochAsync(db);
            if (method == StockCostMethods.Fifo)
                await InventoryLedgerTestFixture.SeedFifoPolicyAsync(db);
            else if (method == StockCostMethods.Standard)
            {
                await InventoryLedgerTestFixture.SeedStandardPolicyAsync(db);
                await InventoryLedgerTestFixture.SeedStandardCostAsync(db, "A100", 25m);
            }
            else
            {
                await EnsureActiveStockLedgerAsync();
            }
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 0m, method);
        }

        var po = await CreatePoAsync(qty: 10m, unitPrice: 25m);
        var gr = CreateGrSut(withLedger: true, postingToday: FixedToday);
        IvGoodsReceiptSaveRequest TwoLineGr(decimal qty1, decimal qty2) => new()
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo,
                    ToWarehouse = "MAIN", ToLocation = "BIN1", ToRecvQty = qty1
                },
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo,
                    ToWarehouse = "MAIN", ToLocation = "BIN2", ToRecvQty = qty2
                }
            ]
        };

        // 1. Two GR lines targeting the same PO line (6 + 6 = 12 > 10) must fail closed with zero mutation.
        var overDraft = await gr.SaveNewAsync(TwoLineGr(6m, 6m));
        Assert.True(overDraft.Succeeded, overDraft.ErrorMessage);
        var overPost = await gr.PostAsync([overDraft.BatchNo]);
        Assert.False(overPost.Succeeded, "Two GR lines on the same PO line must not exceed PO tolerance in aggregate.");
        Assert.Contains("exceeds allowed receive quantity", overPost.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var poLine = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
            Assert.Equal(0m, poLine.RecvQty);
            Assert.Equal(10m, poLine.BalanceQty);
            Assert.Equal(0m, poLine.OverRecvQty);
            Assert.Equal(IvBatchStatuses.New, (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == overDraft.BatchNo)).BatchStatus);
            Assert.Empty(await db.IvBalLocs.ToListAsync());
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((0m, 0m), (state.OnHandBaseQty, state.InventoryValue));
            Assert.Empty(await db.StockValuationFacts.ToListAsync());
            Assert.Empty(await db.StockFifoLayers.ToListAsync());
        }

        // 2. Valid 2-line GR (5 + 5 = 10) posts cleanly across BIN1 and BIN2.
        var validDraft = await gr.SaveNewAsync(TwoLineGr(5m, 5m));
        Assert.True(validDraft.Succeeded, validDraft.ErrorMessage);
        var validPost = await gr.PostAsync([validDraft.BatchNo]);
        Assert.True(validPost.Succeeded, validPost.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var poLine = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
            Assert.Equal(10m, poLine.RecvQty);
            Assert.Equal(0m, poLine.BalanceQty);
            var bins = await db.IvBalLocs.Where(x => x.ICode == "A100").OrderBy(x => x.LocCode).ToListAsync();
            Assert.Equal(new[] { ("BIN1", 5m), ("BIN2", 5m) }, bins.Select(x => (x.LocCode, x.StdQty)).ToArray());
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((10m, 250m), (state.OnHandBaseQty, state.InventoryValue));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(x => x.ItemCode == "A100").ToListAsync();
                Assert.Equal((10m, 250m), (layers.Sum(x => x.RemainingQty), layers.Sum(x => x.RemainingValue)));
            }
        }

        // 3. Posted Purchase Invoice for 4 units must block rolling back the 5+5 GR batch.
        var pi = CreatePiSut(postingToday: FixedToday);
        var savedPi = await pi.SaveNewAsync(new PoInvoiceSaveRequest
        {
            Type = PoInvoiceTypes.Invoice,
            DocDate = FixedToday,
            VendorCode = "SUP01",
            InvNo = $"SUP-GR-INV-{method}",
            Currency = "MYR",
            CurrRate = 1m,
            Lines =
            [
                new PoInvoiceLineRequest
                {
                    ICode = "A100", IDesc = "Stock A", Qty = 4m, UnitPrice = 25m, SellingUom = "EA",
                    PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo, TaxGroup = "SR", ItemGlCode = "GLPUR"
                }
            ]
        });
        Assert.True(savedPi.Succeeded, savedPi.ErrorMessage);
        var postedPi = await pi.PostAsync([new PoInvoiceKeyedRequest { DocNo = savedPi.DocNo!, RowVersion = savedPi.Document!.RowVersion }]);
        Assert.True(postedPi.Succeeded, postedPi.ErrorMessage);

        var blockedByPi = await gr.RollbackAsync([validDraft.BatchNo]);
        Assert.False(blockedByPi.Succeeded, "Two GR lines on the same PO line must not roll back below invoiced quantity in aggregate.");
        Assert.Contains("below invoiced quantity", blockedByPi.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var poLine = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
            Assert.Equal(10m, poLine.RecvQty);
            Assert.Equal(4m, poLine.InvoicedQty);
            Assert.Equal(IvBatchStatuses.Posted, (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == validDraft.BatchNo)).BatchStatus);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((10m, 250m), (state.OnHandBaseQty, state.InventoryValue));
        }

        var currentPi = (await pi.GetAsync(savedPi.DocNo!)).Document!;
        var piRollback = await pi.RollbackAsync([new PoInvoiceKeyedRequest { DocNo = currentPi.DocNo, RowVersion = currentPi.RowVersion }]);
        Assert.True(piRollback.Succeeded, piRollback.ErrorMessage);

        // 4. Posted Vendor Return for 4 units (with a 4-unit MR stock cushion in BIN1 so physical
        //    stock alone would not block rollback) must block rolling back the 5+5 GR batch.
        var mr = InventoryLedgerTestFixture.CreateMiscReceipt(_factory, FixedToday);
        var cushionDraft = await mr.SaveNewAsync(new IvMiscReceiptSaveRequest
        {
            TrxDate = FixedToday,
            Lines =
            [
                new IvMiscReceiptLineRequest
                {
                    ICode = "A100", ToWarehouse = "MAIN", ToLocation = "BIN1", Quantity = 4m,
                    UnitPrice = 25m, PriceConfirmed = true, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", Reason = "ADJ"
                }
            ]
        });
        Assert.True(cushionDraft.Succeeded, cushionDraft.ErrorMessage);
        Assert.True((await mr.PostAsync([cushionDraft.BatchNo])).Succeeded);

        int bin1Id;
        await using (var db = await _factory.CreateDbContextAsync())
            bin1Id = (await db.IvBalLocs.SingleAsync(x => x.ICode == "A100" && x.LocCode == "BIN1")).Id;

        var vrTenant = InventoryTenantTestHelper.CreateTenantContext(location: "MAIN");
        var vrAccess = GrAccess();
        vrAccess.Setup(x => x.CanAsync(MenuCodes.InventoryVendorReturn, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var vrPostingRepo = new IvStockPostingRepository();
        var vrCoordinator = new StockPostingCoordinator(
            _factory, vrTenant, new BranchStockTransactionLock(),
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(), new InventoryValuationService());
        var vrPosting = new IvInventoryPostingService(
            _factory, vrTenant, vrAccess.Object, vrPostingRepo,
            new IvStockCommonRepository(_factory), new PoOrderRepository(),
            NullLogger<IvInventoryPostingService>.Instance,
            currentDate: new FixedCurrentDateService(FixedToday),
            historyWriter: new IvInventoryHistoryWriter(),
            coordinator: vrCoordinator,
            approval: TestDisabledProcurementApprovalGuard.Instance);
        var vr = new IvVendorReturnService(
            _factory, vrTenant, vrAccess.Object, new RunningNumberService(),
            new FixedCurrentDateService(FixedToday), new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory), new IvStockTransactionRepository(),
            vrPostingRepo, vrPosting, NullLogger<IvVendorReturnService>.Instance);

        var vrDraft = await vr.SaveNewAsync(new IvVendorReturnSaveRequest
        {
            TrxDate = FixedToday,
            Lines =
            [
                new IvVendorReturnLineRequest
                {
                    FromBalLocId = bin1Id, ICode = "A100", FrWarehouse = "MAIN", FrLocation = "BIN1",
                    FrLotNo = string.Empty, Quantity = 4m, Uom = "EA", IClassCode = "RAW",
                    IStatus = "ACTIVE", UnitPrice = 25m, PoNo = po.PoNo, PoRelNo = po.PoRelNo, PoLineNo = po.PoLineNo
                }
            ]
        });
        Assert.True(vrDraft.Succeeded, vrDraft.ErrorMessage);
        var vrPost = await vr.PostAsync([vrDraft.BatchNo]);
        Assert.True(vrPost.Succeeded, vrPost.ErrorMessage);

        var blockedByVr = await gr.RollbackAsync([validDraft.BatchNo]);
        Assert.False(blockedByVr.Succeeded, "Two GR lines on the same PO line must not roll back below returned quantity in aggregate.");
        Assert.Contains("below returned quantity", blockedByVr.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var poLine = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
            Assert.Equal(10m, poLine.RecvQty);
            Assert.Equal(4m, poLine.ReturnQty);
            Assert.Equal(IvBatchStatuses.Posted, (await db.IvTrxBatches.SingleAsync(x => x.BatchNo == validDraft.BatchNo)).BatchStatus);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((10m, 250m), (state.OnHandBaseQty, state.InventoryValue));
        }

        // Undo VR and cushion MR, then verify clean 2-line GR rollback and repost.
        Assert.True((await vr.RollbackAsync([vrDraft.BatchNo])).Succeeded);
        Assert.True((await mr.RollbackAsync([cushionDraft.BatchNo])).Succeeded);
        var cleanRollback = await gr.RollbackAsync([validDraft.BatchNo]);
        Assert.True(cleanRollback.Succeeded, cleanRollback.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var poLine = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
            Assert.Equal(0m, poLine.RecvQty);
            Assert.Equal(10m, poLine.BalanceQty);
            Assert.Equal(0m, (await db.IvBalLocs.Where(x => x.ICode == "A100").ToListAsync()).Sum(x => x.StdQty));
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((0m, 0m), (state.OnHandBaseQty, state.InventoryValue));
            if (method == StockCostMethods.Fifo)
            {
                var layers = await db.StockFifoLayers.Where(x => x.ItemCode == "A100").ToListAsync();
                Assert.Equal((0m, 0m), (layers.Sum(x => x.RemainingQty), layers.Sum(x => x.RemainingValue)));
            }
        }

        if (runConcurrentRace)
        {
            // Two competing 2-line GR drafts (3 + 3 = 6 each on a 10-unit PO): only one may post.
            var raceDraft1 = await gr.SaveNewAsync(TwoLineGr(3m, 3m));
            var raceDraft2 = await gr.SaveNewAsync(TwoLineGr(3m, 3m));
            Assert.True(raceDraft1.Succeeded, raceDraft1.ErrorMessage);
            Assert.True(raceDraft2.Succeeded, raceDraft2.ErrorMessage);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var task1 = Task.Run(async () =>
            {
                await start.Task;
                return await CreateGrSut(withLedger: true, postingToday: FixedToday).PostAsync([raceDraft1.BatchNo]);
            });
            var task2 = Task.Run(async () =>
            {
                await start.Task;
                return await CreateGrSut(withLedger: true, postingToday: FixedToday).PostAsync([raceDraft2.BatchNo]);
            });
            start.SetResult();
            await Task.WhenAll(task1, task2);
            var r1 = await task1;
            var r2 = await task2;
            Assert.NotEqual(r1.Succeeded, r2.Succeeded);
            var winner = r1.Succeeded ? raceDraft1.BatchNo : raceDraft2.BatchNo;
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var poLine = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
                Assert.Equal(6m, poLine.RecvQty);
                Assert.Equal(4m, poLine.BalanceQty);
                Assert.Equal(6m, (await db.IvBalLocs.Where(x => x.ICode == "A100").ToListAsync()).Sum(x => x.StdQty));
                var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
                Assert.Equal((6m, 150m), (state.OnHandBaseQty, state.InventoryValue));
            }
            Assert.True((await gr.RollbackAsync([winner])).Succeeded);
        }

        var repost = await gr.PostAsync([validDraft.BatchNo]);
        Assert.True(repost.Succeeded, repost.ErrorMessage);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var poLine = await db.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo);
            Assert.Equal(10m, poLine.RecvQty);
            Assert.Equal(0m, poLine.BalanceQty);
            var state = await db.StockCostStates.SingleAsync(x => x.ItemCode == "A100");
            Assert.Equal((10m, 250m), (state.OnHandBaseQty, state.InventoryValue));
        }
    }

    [Fact]
    public async Task Double_rollback_forbidden()
    {
        var po = await CreatePoAsync(qty: 10m);
        var sut = CreateGrSut();
        var save = await sut.SaveNewAsync(GrRequest(po, recvQty: 2m));
        Assert.True(save.Succeeded, save.ErrorMessage);
        Assert.True((await sut.PostAsync([save.BatchNo])).Succeeded);
        Assert.True((await sut.RollbackAsync([save.BatchNo])).Succeeded);

        var second = await sut.RollbackAsync([save.BatchNo]);
        Assert.False(second.Succeeded);
        Assert.Equal(0, second.SucceededCount);
        Assert.Equal(1, second.FailedCount);
    }

    [Fact]
    public async Task Subcon_po_is_excluded_from_both_GRN_pickers_and_direct_save()
    {
        var po = await CreatePoAsync(qty: 10m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync(x => x.PoNo == po.PoNo)).PoType = PoOrderPurpose.Subcontracting;
            await db.SaveChangesAsync();
        }
        var sut = CreateGrSut();
        foreach (var type in new[] { IvTrxTypes.GoodsReceive, IvTrxTypes.NonStockGoodsReceive })
        {
            var rows = await sut.SearchPoLinesAsync(type, po.PoNo);
            Assert.True(rows.Succeeded, rows.ErrorMessage);
            Assert.Empty(rows.PoLines);
        }
        var saved = await sut.SaveNewAsync(GrRequest(po, 4m));
        Assert.False(saved.Succeeded);
        Assert.Contains(PoOrderPurpose.GoodsReceiptDenied, saved.ErrorMessage);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(0m, (await check.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty);
        Assert.Empty(await check.IvTrxBatches.ToListAsync());
    }

    [Fact]
    public async Task Stale_grn_draft_for_subcon_po_cannot_post()
    {
        var po = await CreatePoAsync(qty: 10m);
        var sut = CreateGrSut();
        var draft = await sut.SaveNewAsync(GrRequest(po, 4m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);
        // Simulate invalid legacy/direct DB reclassification: posting must independently reject.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.PoOrders.SingleAsync(x => x.PoNo == po.PoNo)).PoType = PoOrderPurpose.Subcontracting;
            await db.SaveChangesAsync();
        }
        var posted = await sut.PostAsync([draft.BatchNo]);
        Assert.False(posted.Succeeded);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(0m, (await check.PoOrderDetails.SingleAsync(x => x.PoNo == po.PoNo)).RecvQty);
        Assert.Empty(await check.IvBalLocs.ToListAsync());
    }

    [Fact]
    public async Task SearchPoLines_hides_unapproved_purchase_order()
    {
        var po = await CreatePoAsync(qty: 10m);
        var sut = CreateGrSut(approval: new HiddenPoApprovalGuard());

        var rows = await sut.SearchPoLinesAsync(IvTrxTypes.GoodsReceive, po.PoNo);

        Assert.True(rows.Succeeded, rows.ErrorMessage);
        Assert.Empty(rows.PoLines);
    }

    [Fact]
    public async Task Post_after_po_revise_does_not_write_RecvQty_or_stock()
    {
        var po = await CreatePoAsync(qty: 10m);
        var sut = CreateGrSut();
        var draft = await sut.SaveNewAsync(GrRequest(po, recvQty: 4m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        var poSut = CreatePoSut();
        var current = await poSut.GetAsync(po.PoNo);
        Assert.True(current.Succeeded, current.ErrorMessage);
        var reviseRequest = new PoOrderSaveRequest
        {
            PoDate = FixedToday,
            VendCode = "SUP01",
            VendName = "Alpha Supplier",
            CurCode = "MYR",
            RevisionReason = "Bump revision before GR post",
            RowVersion = current.Document!.RowVersion,
            Lines =
            [
                new PoOrderLineDto
                {
                    Line = current.Document.Lines[0].Line,
                    ICode = "A100",
                    PoPurQty = 10m,
                    PoQty = 10m,
                    PurchaseUom = "EA",
                    StdUom = "EA",
                    PackSz = 1m,
                    CurCode = "MYR",
                    TaxGroup = "SR",
                    ToWarehouse = "MAIN"
                }
            ]
        };
        var revised = await poSut.ReviseAsync(po.PoNo, reviseRequest);
        Assert.True(revised.Succeeded, revised.ErrorMessage);
        Assert.Equal(2, revised.Document!.PoRelNo);

        var posted = await sut.PostAsync([draft.BatchNo]);

        Assert.False(posted.Succeeded);
        Assert.Contains("revised", posted.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0m, await db.PoOrderDetails.Where(x => x.PoRelNo == 1).Select(x => x.RecvQty).SingleAsync());
        Assert.Equal(0m, await db.PoOrderDetails.Where(x => x.PoRelNo == 2).Select(x => x.RecvQty).SingleAsync());
        Assert.Empty(await db.IvBalLocs.ToListAsync());
        Assert.Equal(IvBatchStatuses.New, await db.IvTrxBatches
            .Where(x => x.BatchNo == draft.BatchNo)
            .Select(x => x.BatchStatus)
            .SingleAsync());
    }

    [Fact]
    public async Task SearchPoLines_subtracts_NEW_draft_ToPurQty()
    {
        var po = await CreatePoAsync(qty: 10m);
        var sut = CreateGrSut();

        var before = await sut.SearchPoLinesAsync(IvTrxTypes.GoodsReceive, po.PoNo);
        Assert.True(before.Succeeded, before.ErrorMessage);
        var beforeRow = Assert.Single(before.PoLines);
        Assert.Equal(10m, beforeRow.BalanceQty);
        Assert.Equal(0m, beforeRow.DraftQty);
        Assert.Equal(10m, beforeRow.AvailableQty);

        var draft = await sut.SaveNewAsync(GrRequest(po, recvQty: 4m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        var during = await sut.SearchPoLinesAsync(IvTrxTypes.GoodsReceive, po.PoNo);
        Assert.True(during.Succeeded, during.ErrorMessage);
        var duringRow = Assert.Single(during.PoLines);
        Assert.Equal(10m, duringRow.BalanceQty);
        Assert.Equal(4m, duringRow.DraftQty);
        Assert.Equal(6m, duringRow.AvailableQty);

        Assert.True((await sut.DeleteAsync([draft.BatchNo])).Succeeded);

        var after = await sut.SearchPoLinesAsync(IvTrxTypes.GoodsReceive, po.PoNo);
        Assert.True(after.Succeeded, after.ErrorMessage);
        var afterRow = Assert.Single(after.PoLines);
        Assert.Equal(0m, afterRow.DraftQty);
        Assert.Equal(10m, afterRow.AvailableQty);
    }

    [Fact]
    public async Task Post_with_stale_FrPurQty_validates_locked_balance()
    {
        var po = await CreatePoAsync(qty: 10m);
        var sut = CreateGrSut();

        var draft = await sut.SaveNewAsync(GrRequest(po, recvQty: 8m));
        Assert.True(draft.Succeeded, draft.ErrorMessage);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var batchDetail = await db.IvTrxBatchDetails.SingleAsync(x => x.BatchNo == draft.BatchNo);
            Assert.Equal(10m, batchDetail.FrPurQty);
        }

        var other = await sut.SaveNewAsync(GrRequest(po, recvQty: 3m));
        Assert.True(other.Succeeded, other.ErrorMessage);
        Assert.True((await sut.PostAsync([other.BatchNo])).Succeeded);

        var stalePost = await sut.PostAsync([draft.BatchNo]);
        Assert.False(stalePost.Succeeded);
        Assert.Equal(0, stalePost.SucceededCount);
        Assert.Equal(1, stalePost.FailedCount);
        Assert.Contains(stalePost.Posting!.Batches, b => !b.Succeeded && b.ErrorMessage!.Contains("exceeds allowed receive", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SaveNew_uses_po_warehouse_over_item_def_warehouse()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvWarehouses.Add(new IvWarehouse
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                WarehouseCode = "ALT",
                IsActive = true
            });
            db.IvLocations.Add(new IvLocation
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                WarehouseCode = "ALT",
                LocCode = "BINA",
                IsActive = true
            });
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "A100");
            item.DefWarehouse = "MAIN";
            item.DefLocation = "BIN1";
            await db.SaveChangesAsync();
        }

        var po = await CreatePoAsync(qty: 5m, warehouse: "ALT");
        var sut = CreateGrSut();
        var save = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo,
                    PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo,
                    ToLocation = "BINA",
                    ToRecvQty = 2m,
                    IStatus = IvItemStatuses.Active
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);

        var doc = await sut.GetAsync(save.BatchNo);
        Assert.True(doc.Succeeded, doc.ErrorMessage);
        var line = Assert.Single(doc.Document!.Lines);
        Assert.Equal("ALT", line.ToWarehouse);
        Assert.Equal("BINA", line.ToLocation);
    }

    [Fact]
    public async Task SaveNew_uses_item_def_warehouse_when_po_warehouse_blank()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "A100");
            item.DefWarehouse = "MAIN";
            item.DefLocation = "BIN1";
            await db.SaveChangesAsync();
        }

        var po = await CreatePoAsync(qty: 5m, warehouse: null);
        var sut = CreateGrSut();
        var save = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo,
                    PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo,
                    ToRecvQty = 1m,
                    IStatus = IvItemStatuses.Active
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var line = Assert.Single((await sut.GetAsync(save.BatchNo)).Document!.Lines);
        Assert.Equal("MAIN", line.ToWarehouse);
        Assert.Equal("BIN1", line.ToLocation);
    }

    [Fact]
    public async Task SaveNew_requires_warehouse_when_po_and_def_invalid()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "A100");
            item.DefWarehouse = "MISSING";
            item.DefLocation = null;
            await db.SaveChangesAsync();
        }

        var po = await CreatePoAsync(qty: 5m, warehouse: "GONE");
        var sut = CreateGrSut();
        var save = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo,
                    PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo,
                    ToRecvQty = 1m,
                    IStatus = IvItemStatuses.Active
                }
            ]
        });
        Assert.False(save.Succeeded);
        Assert.Contains("warehouse is required", save.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SaveNew_ignores_def_location_belonging_to_other_warehouse()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvWarehouses.Add(new IvWarehouse
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                WarehouseCode = "WHB",
                IsActive = true
            });
            db.IvLocations.Add(new IvLocation
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                WarehouseCode = "WHB",
                LocCode = "LOCB",
                IsActive = true
            });
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "A100");
            item.DefWarehouse = "MAIN";
            item.DefLocation = "LOCB";
            await db.SaveChangesAsync();
        }

        var po = await CreatePoAsync(qty: 5m, warehouse: "MAIN");
        var sut = CreateGrSut();
        var save = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo,
                    PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo,
                    ToRecvQty = 1m,
                    IStatus = IvItemStatuses.Active
                }
            ]
        });
        Assert.False(save.Succeeded);
        Assert.Contains("location is required", save.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SaveNew_allocates_blank_lot_and_preserves_manual_lot()
    {
        await EnsureLotItemAsync("LOT1");
        var po = await CreatePoForItemAsync("LOT1", qty: 10m);
        var sut = CreateGrSut();

        var save = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo,
                    PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToRecvQty = 2m,
                    IStatus = IvItemStatuses.Active,
                    ExpiryDate = FixedToday.AddDays(30)
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var autoLot = Assert.Single((await sut.GetAsync(save.BatchNo)).Document!.Lines).ToLotNo;
        Assert.Equal("260912001", autoLot);

        var po2 = await CreatePoForItemAsync("LOT1", qty: 5m);
        var manual = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po2.PoNo,
                    PoRelNo = po2.PoRelNo,
                    PoLineNo = po2.PoLineNo,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToLotNo = "SUP-LOT-9",
                    ToRecvQty = 1m,
                    IStatus = IvItemStatuses.Active,
                    ExpiryDate = FixedToday.AddDays(10)
                }
            ]
        });
        Assert.True(manual.Succeeded, manual.ErrorMessage);
        Assert.Equal("SUP-LOT-9", Assert.Single((await sut.GetAsync(manual.BatchNo)).Document!.Lines).ToLotNo);
    }

    [Fact]
    public async Task SaveNew_two_blank_lots_same_item_are_unique()
    {
        await EnsureLotItemAsync("LOT2");
        var poA = await CreatePoForItemAsync("LOT2", qty: 5m);
        var poB = await CreatePoForItemAsync("LOT2", qty: 5m);
        var sut = CreateGrSut();
        var save = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = poA.PoNo,
                    PoRelNo = poA.PoRelNo,
                    PoLineNo = poA.PoLineNo,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToRecvQty = 1m,
                    IStatus = IvItemStatuses.Active,
                    ExpiryDate = FixedToday.AddDays(5)
                },
                new IvGoodsReceiptLineRequest
                {
                    PoNo = poB.PoNo,
                    PoRelNo = poB.PoRelNo,
                    PoLineNo = poB.PoLineNo,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToRecvQty = 1m,
                    IStatus = IvItemStatuses.Active,
                    ExpiryDate = FixedToday.AddDays(5)
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var lots = (await sut.GetAsync(save.BatchNo)).Document!.Lines.Select(x => x.ToLotNo).ToList();
        Assert.Equal(2, lots.Count);
        Assert.Equal(2, lots.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains("260912001", lots);
        Assert.Contains("260912002", lots);
    }

    [Fact]
    public async Task AllocateLot_skips_existing_IvLot_and_NEW_drafts_including_NG()
    {
        await EnsureLotItemAsync("LOT3");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvLots.Add(new IvLot
            {
                CompanyCode = "DEMO",
                ICode = "LOT3",
                LotNo = "260912001",
                SourceType = IvTrxTypes.MiscellaneousReceipt,
                IsActive = true
            });
            db.IvTrxBatches.Add(new IvTrxBatch
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = 9001,
                TrxDtTime = FixedToday,
                TrxType = IvTrxTypes.NonStockGoodsReceive,
                BatchStatus = IvBatchStatuses.New,
                Details =
                [
                    new IvTrxBatchDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        BatchNo = 9001,
                        TrxLineNo = 1,
                        TrxType = IvTrxTypes.NonStockGoodsReceive,
                        ICode = "LOT3",
                        ToLotNo = "260912002"
                    }
                ]
            });
            db.IvTrxBatches.Add(new IvTrxBatch
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = 9002,
                TrxDtTime = FixedToday,
                TrxType = IvTrxTypes.MiscellaneousReceipt,
                BatchStatus = IvBatchStatuses.New,
                Details =
                [
                    new IvTrxBatchDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        BatchNo = 9002,
                        TrxLineNo = 1,
                        TrxType = IvTrxTypes.MiscellaneousReceipt,
                        ICode = "LOT3",
                        ToLotNo = "260912003"
                    }
                ]
            });
            db.IvTrxBatches.Add(new IvTrxBatch
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                BatchNo = 9003,
                TrxDtTime = FixedToday,
                TrxType = IvTrxTypes.GoodsReceive,
                BatchStatus = IvBatchStatuses.Posted,
                Details =
                [
                    new IvTrxBatchDetail
                    {
                        CompanyCode = "DEMO",
                        BranchCode = "HQ",
                        BatchNo = 9003,
                        TrxLineNo = 1,
                        TrxType = IvTrxTypes.GoodsReceive,
                        ICode = "LOT3",
                        ToLotNo = "260912004"
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        var sut = CreateGrSut();
        var allocate = await sut.AllocateLotAsync("LOT3");
        Assert.True(allocate.Succeeded, allocate.ErrorMessage);
        Assert.Equal("260912004", allocate.AllocatedLotNo);
    }

    [Fact]
    public async Task SaveNew_Lot_None_AllowsBlankExpiry()
    {
        await EnsureLotItemAsync("LOT4_NONE", IvExpiryControlModes.None);
        var po = await CreatePoForItemAsync("LOT4_NONE", qty: 3m);
        var sut = CreateGrSut();
        var save = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo,
                    PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToRecvQty = 1m,
                    IStatus = IvItemStatuses.Active
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        var line = Assert.Single((await sut.GetAsync(save.BatchNo)).Document!.Lines);
        Assert.False(string.IsNullOrWhiteSpace(line.ToLotNo));
        Assert.Null(line.ExpiryDate);
        Assert.Equal(IvExpiryControlModes.None, line.ExpiryControl);
    }

    [Fact]
    public async Task SaveNew_Lot_Optional_AllowsBlankExpiry()
    {
        await EnsureLotItemAsync("LOT4_OPTIONAL", IvExpiryControlModes.Optional);
        var po = await CreatePoForItemAsync("LOT4_OPTIONAL", qty: 3m);
        var sut = CreateGrSut();

        var save = await sut.SaveNewAsync(GrRequest(po, recvQty: 1m));

        Assert.True(save.Succeeded, save.ErrorMessage);
        var line = Assert.Single((await sut.GetAsync(save.BatchNo)).Document!.Lines);
        Assert.Null(line.ExpiryDate);
        Assert.Equal(IvExpiryControlModes.Optional, line.ExpiryControl);
    }

    [Fact]
    public async Task SaveNew_Lot_Optional_PersistsEnteredExpiry()
    {
        await EnsureLotItemAsync("LOT4_OPTIONAL_DATE", IvExpiryControlModes.Optional);
        var po = await CreatePoForItemAsync("LOT4_OPTIONAL_DATE", qty: 3m);
        var sut = CreateGrSut();
        var expiry = FixedToday.AddDays(10);

        var save = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo,
                    PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToRecvQty = 1m,
                    ExpiryDate = expiry,
                    IStatus = IvItemStatuses.Active
                }
            ]
        });

        Assert.True(save.Succeeded, save.ErrorMessage);
        var line = Assert.Single((await sut.GetAsync(save.BatchNo)).Document!.Lines);
        Assert.Equal(expiry, line.ExpiryDate);
        Assert.Equal(IvExpiryControlModes.Optional, line.ExpiryControl);
    }

    [Fact]
    public async Task SaveNew_Lot_Required_RejectsBlankExpiry()
    {
        await EnsureLotItemAsync("LOT4_REQUIRED", IvExpiryControlModes.Required);
        var po = await CreatePoForItemAsync("LOT4_REQUIRED", qty: 3m);
        var sut = CreateGrSut();

        var save = await sut.SaveNewAsync(GrRequest(po, recvQty: 1m));

        Assert.False(save.Succeeded);
        Assert.Contains("expiry date is required", save.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SaveNew_Lot_Required_AcceptsValidExpiry()
    {
        await EnsureLotItemAsync("LOT4_REQUIRED_DATE", IvExpiryControlModes.Required);
        var po = await CreatePoForItemAsync("LOT4_REQUIRED_DATE", qty: 3m);
        var sut = CreateGrSut();

        var save = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo,
                    PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToRecvQty = 1m,
                    ExpiryDate = FixedToday.AddDays(1),
                    IStatus = IvItemStatuses.Active
                }
            ]
        });

        Assert.True(save.Succeeded, save.ErrorMessage);
    }

    [Fact]
    public async Task SaveNew_EnteredExpiryBeforeTransactionDate_Fails()
    {
        await EnsureLotItemAsync("LOT4_BEFORE", IvExpiryControlModes.Optional);
        var po = await CreatePoForItemAsync("LOT4_BEFORE", qty: 3m);
        var sut = CreateGrSut();

        var save = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo,
                    PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToRecvQty = 1m,
                    ExpiryDate = FixedToday.AddDays(-1),
                    IStatus = IvItemStatuses.Active
                }
            ]
        });

        Assert.False(save.Succeeded);
        Assert.Contains("transaction date", save.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SaveNew_BackdatedReceipt_ExpiryAfterReceiptButBeforeToday_Succeeds()
    {
        await EnsureLotItemAsync("LOT4_BACKDATED", IvExpiryControlModes.Required);
        var po = await CreatePoForItemAsync("LOT4_BACKDATED", qty: 3m);
        var sut = CreateGrSut();
        var receiptDate = FixedToday.AddDays(-7);
        var expiry = FixedToday.AddDays(-2);

        var save = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = receiptDate,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo,
                    PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToRecvQty = 1m,
                    ExpiryDate = expiry,
                    IStatus = IvItemStatuses.Active
                }
            ]
        });

        Assert.True(save.Succeeded, save.ErrorMessage);
    }

    [Fact]
    public async Task SaveNew_rejects_blank_po_line()
    {
        var sut = CreateGrSut();
        var save = await sut.SaveNewAsync(new IvGoodsReceiptSaveRequest
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = "",
                    PoRelNo = 0,
                    PoLineNo = 0,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToRecvQty = 1m
                }
            ]
        });
        Assert.False(save.Succeeded);
        Assert.Contains("PO line is required", save.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SearchPoLines_includes_def_warehouse_and_location()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "A100");
            item.DefWarehouse = "MAIN";
            item.DefLocation = "BIN1";
            await db.SaveChangesAsync();
        }

        var po = await CreatePoAsync(qty: 2m);
        var sut = CreateGrSut();
        var rows = await sut.SearchPoLinesAsync(IvTrxTypes.GoodsReceive, po.PoNo);
        Assert.True(rows.Succeeded, rows.ErrorMessage);
        var row = Assert.Single(rows.PoLines);
        Assert.Equal("MAIN", row.DefWarehouse);
        Assert.Equal("BIN1", row.DefLocation);
    }

    [Fact]
    public async Task SearchPoLines_includes_expiry_control()
    {
        await EnsureLotItemAsync("LOT4_LOOKUP", IvExpiryControlModes.Optional);
        var po = await CreatePoForItemAsync("LOT4_LOOKUP", qty: 2m);
        var sut = CreateGrSut();

        var rows = await sut.SearchPoLinesAsync(IvTrxTypes.GoodsReceive, po.PoNo);

        Assert.True(rows.Succeeded, rows.ErrorMessage);
        var row = Assert.Single(rows.PoLines);
        Assert.True(row.LotControl);
        Assert.Equal(IvExpiryControlModes.Optional, row.ExpiryControl);
    }

    [Fact]
    public async Task SearchPoLines_includes_po_unit_price()
    {
        var po = await CreatePoAsync(qty: 2m, unitPrice: 3.50m);
        var sut = CreateGrSut();
        var rows = await sut.SearchPoLinesAsync(IvTrxTypes.GoodsReceive, po.PoNo);
        Assert.True(rows.Succeeded, rows.ErrorMessage);
        var row = Assert.Single(rows.PoLines);
        Assert.Equal(3.50m, row.UnitPrice);
    }

    private async Task EnsureLotItemAsync(
        string iCode,
        string expiryControl = IvExpiryControlModes.Required)
    {
        await using var db = await _factory.CreateDbContextAsync();
        if (await db.IvStockMasters.AnyAsync(x => x.CompanyCode == "DEMO" && x.ICode == iCode))
        {
            return;
        }

        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = iCode,
            IDesc = $"Lot item {iCode}",
            IClassCode = "RAW",
            StdUom = "EA",
            PurUom = "EA",
            PurStdPackSize = 1m,
            PurchasePrice = 10m,
            PurchaseTaxGroup = "SR",
            StockControl = true,
            LotControl = true,
            ExpiryControl = expiryControl,
            IsActive = true,
            DefWarehouse = "MAIN",
            DefLocation = "BIN1"
        });
        db.PoVendorByItems.Add(new PoVendorByItem
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Vendor = "SUP01",
            ICode = iCode,
            PurUom = "EA",
            UnitPrice = 10m,
            Tolerance = 5m,
            OrdLevel = 0m,
            Status = "A",
            RowVersion = Guid.NewGuid().ToByteArray()
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// The reported warehouse scenario: a goods receipt is rolled back while a later issue depends on
    /// it. The current balance is positive, but replaying the later issue at the receipt's original
    /// position would go negative, so the rollback must still fail. The technical ledger message is
    /// preserved for logs; the posting result gains an operator explanation that names no ledger term.
    /// </summary>
    [Fact]
    public async Task Replay_negative_grn_rollback_still_fails_and_gains_operator_message()
    {
        await EnsureActiveStockLedgerAsync();

        // Opening balance: 15 EA @ 3.00 in the single pile.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                ICode = "A100",
                WhCode = "MAIN",
                LocCode = "BIN1",
                LotNo = string.Empty,
                IStatus = "ACTIVE",
                StdQty = 15m,
                StdUom = "EA",
                TransDate = FixedToday.AddDays(-5)
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 15m, 3m);
        }

        var po = await CreatePoAsync(qty: 10m, unitPrice: 3m);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.PoOrders.SingleAsync(p => p.PoNo == po.PoNo);
            order.PoDate = FixedToday.AddDays(-3);
            await db.SaveChangesAsync();
        }

        var pileId = await ReadPileIdAsync();
        var evidenceReader = new CountingFailureEvidenceReader(new IvFailureEvidenceReader(_factory));
        var receipt = CreateGrSut(withLedger: true, enableBackdatedReplay: true,
            failureEvidence: evidenceReader);

        // Goods receipt dated earlier: balance 25.
        var grRequest = GrRequest(po, recvQty: 10m);
        grRequest.TrxDate = FixedToday.AddDays(-2);
        var saved = await receipt.SaveNewAsync(grRequest);
        Assert.True(saved.Succeeded, saved.ErrorMessage);
        var posted = await receipt.PostAsync([saved.BatchNo]);
        Assert.True(posted.Succeeded, posted.ErrorMessage);

        // Later issue of 20: balance 5, still positive today.
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var later = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines =
            [
                new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId,
                    ICode = "A100",
                    FrWarehouse = "MAIN",
                    FrLocation = "BIN1",
                    FrLotNo = string.Empty,
                    Quantity = 20m,
                    Uom = "EA",
                    IClassCode = "RAW",
                    IStatus = "ACTIVE",
                    UnitPrice = 3m
                }
            ]
        });
        Assert.True(later.Succeeded, later.ErrorMessage);
        var laterPosted = await issue.PostAsync([later.BatchNo]);
        Assert.True(laterPosted.Succeeded, laterPosted.ErrorMessage);

        decimal quantityBefore;
        decimal valueBefore;
        decimal poReceivedBefore;
        int historyBefore;
        int rollbackCountBefore;
        string statusBefore;
        await using (var snapshot = await _factory.CreateDbContextAsync())
        {
            quantityBefore = (await snapshot.IvBalLocs.SingleAsync()).StdQty;
            valueBefore = (await snapshot.StockCostStates.SingleAsync(s => s.ItemCode == "A100")).InventoryValue;
            poReceivedBefore = (await snapshot.PoOrderDetails.SingleAsync()).RecvQty;
            historyBefore = await snapshot.IvTrxHistories.CountAsync();
            var batch = await snapshot.IvTrxBatches.SingleAsync(b => b.BatchNo == saved.BatchNo);
            statusBefore = batch.BatchStatus;
            rollbackCountBefore = batch.RollbackCount;
        }
        Assert.Equal(5m, quantityBefore);
        // No explanation query ran for either successful posting.
        Assert.Equal(0, evidenceReader.Calls);

        var rollback = await receipt.RollbackAsync([saved.BatchNo]);

        Assert.False(rollback.Succeeded);

        // The original internal message is untouched, for logs and support.
        Assert.NotNull(rollback.ErrorMessage);
        Assert.Contains("negative", rollback.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("event", rollback.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // Operator text is added next to it; the technical text stays internal.
        Assert.NotNull(rollback.Posting);
        Assert.Equal(0, rollback.SucceededCount);
        Assert.Equal(1, rollback.FailedCount);
        var operatorError = Assert.Single(rollback.Posting!.OperatorErrors);
        Assert.Equal("INVENTORY.HISTORICAL_NEGATIVE_STOCK_REPLAYING", operatorError.PresentationCode);
        Assert.Equal($"Cannot roll back Goods Receipt {saved.BatchNo}.", operatorError.Title);
        Assert.Contains("historical", operatorError.Explanation, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(operatorError.NextStep));
        Assert.False(operatorError.MayRetryAfterRefresh);
        Assert.False(string.IsNullOrWhiteSpace(operatorError.ReferenceId));

        var operatorText = operatorError.ToOperatorText();
        foreach (var forbidden in new[] { "slice", "pile", "event", "replaying", "epoch", "lineage", "rowversion" })
        {
            Assert.DoesNotContain(forbidden, operatorText, StringComparison.OrdinalIgnoreCase);
        }

        // The explanation was proven from the history row of the earlier issue, not invented.
        Assert.Equal(1, evidenceReader.Calls);
        var affected = Assert.Single(operatorError.Details, d => d.Label == "Affected transaction");
        Assert.Equal($"Miscellaneous Issue {later.BatchNo}, dated {FixedToday:dd/MM/yyyy}", affected.Value);
        Assert.Contains($"on {FixedToday:dd/MM/yyyy}", operatorError.Explanation, StringComparison.Ordinal);
        Assert.StartsWith("A100", Assert.Single(operatorError.Details, d => d.Label == "Item").Value);

        // Business outcome and stored state are exactly as before this change.
        await using var after = await _factory.CreateDbContextAsync();
        Assert.Equal(quantityBefore, (await after.IvBalLocs.SingleAsync()).StdQty);
        Assert.Equal(valueBefore,
            (await after.StockCostStates.SingleAsync(s => s.ItemCode == "A100")).InventoryValue);
        Assert.Equal(poReceivedBefore, (await after.PoOrderDetails.SingleAsync()).RecvQty);
        Assert.Equal(historyBefore, await after.IvTrxHistories.CountAsync());
        var unchangedBatch = await after.IvTrxBatches.SingleAsync(b => b.BatchNo == saved.BatchNo);
        Assert.Equal(statusBefore, unchangedBatch.BatchStatus);
        Assert.Equal(rollbackCountBefore, unchangedBatch.RollbackCount);
    }

    [Fact]
    public async Task Replay_negative_rollback_caps_explanation_lookups_per_operation()
    {
        await EnsureActiveStockLedgerAsync();

        // Opening 0 EA: the four receipts below add stock that a later issue consumes entirely.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                ICode = "A100",
                WhCode = "MAIN",
                LocCode = "BIN1",
                LotNo = string.Empty,
                IStatus = "ACTIVE",
                StdQty = 0m,
                StdUom = "EA",
                TransDate = FixedToday.AddDays(-6)
            });
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "A100", 0m, 3m);
        }

        var pileId = await ReadPileIdAsync();
        var evidenceReader = new CountingFailureEvidenceReader(new IvFailureEvidenceReader(_factory));
        var receipt = CreateGrSut(withLedger: true, enableBackdatedReplay: true,
            failureEvidence: evidenceReader);

        var receipts = new List<int>();
        for (var day = 4; day >= 1; day--)
        {
            var po = await CreatePoAsync(qty: 5m, unitPrice: 3m);
            await using (var db = await _factory.CreateDbContextAsync())
            {
                var order = await db.PoOrders.SingleAsync(p => p.PoNo == po.PoNo);
                order.PoDate = FixedToday.AddDays(-day - 1);
                await db.SaveChangesAsync();
            }

            var request = GrRequest(po, recvQty: 5m);
            request.TrxDate = FixedToday.AddDays(-day);
            var saved = await receipt.SaveNewAsync(request);
            Assert.True(saved.Succeeded, saved.ErrorMessage);
            Assert.True((await receipt.PostAsync([saved.BatchNo])).Succeeded);
            receipts.Add(saved.BatchNo);
        }

        // Later issue of all 20: today's balance is 0, so removing any receipt leaves negative stock.
        var issue = InventoryLedgerTestFixture.CreateMiscIssue(
            _factory, FixedToday, enableBackdatedReplay: true);
        var later = await issue.SaveNewAsync(new IvMiscIssueSaveRequest
        {
            TrxDate = FixedToday,
            Lines =
            [
                new IvMiscIssueLineRequest
                {
                    FromBalLocId = pileId,
                    ICode = "A100",
                    FrWarehouse = "MAIN",
                    FrLocation = "BIN1",
                    FrLotNo = string.Empty,
                    Quantity = 20m,
                    Uom = "EA",
                    IClassCode = "RAW",
                    IStatus = "ACTIVE",
                    UnitPrice = 3m
                }
            ]
        });
        Assert.True(later.Succeeded, later.ErrorMessage);
        Assert.True((await issue.PostAsync([later.BatchNo])).Succeeded);
        Assert.Equal(0, evidenceReader.Calls);

        var rollback = await receipt.RollbackAsync(receipts);

        Assert.False(rollback.Succeeded);
        Assert.Equal(0, rollback.SucceededCount);
        Assert.Equal(4, rollback.FailedCount);
        // One lookup per refused batch, but never more than the per-operation cap.
        Assert.Equal(3, evidenceReader.Calls);

        var coded = rollback.Posting!.Batches.Select(x => x.OperatorError).ToArray();
        Assert.All(coded, error => Assert.NotNull(error));
        Assert.Equal(3, coded.Count(error => error!.Details.Any(d => d.Label == "Affected transaction")));
        Assert.DoesNotContain(coded[3]!.Details, d => d.Label == "Affected transaction");
        Assert.Contains("historical", coded[3]!.Explanation, StringComparison.OrdinalIgnoreCase);

        // Refusing all four changed nothing.
        await using var after = await _factory.CreateDbContextAsync();
        Assert.Equal(0m, (await after.IvBalLocs.SingleAsync()).StdQty);
    }

    private async Task<(string PoNo, short PoRelNo, short PoLineNo)> CreatePoForItemAsync(string iCode, decimal qty)
        => await CreatePoAsync(qty, warehouse: "MAIN", iCode: iCode);

    private async Task<(string PoNo, short PoRelNo, short PoLineNo)> CreatePoAsync(
        decimal qty,
        string? warehouse = "MAIN",
        string iCode = "A100",
        decimal unitPrice = 0m,
        string currency = "MYR")
    {
        var poSut = CreatePoSut();
        var save = await poSut.SaveNewAsync(new PoOrderSaveRequest
        {
            PoDate = FixedToday,
            VendCode = "SUP01",
            VendName = "Alpha Supplier",
            CurCode = currency,
            Lines =
            [
                new PoOrderLineDto
                {
                    ICode = iCode,
                    PoPurQty = qty,
                    PoQty = qty,
                    PoUnitPrice = unitPrice,
                    PurchaseUom = "EA",
                    StdUom = "EA",
                    PackSz = 1m,
                    CurCode = currency,
                    TaxGroup = "SR",
                    ToWarehouse = warehouse
                }
            ]
        });
        Assert.True(save.Succeeded, save.ErrorMessage);
        return (save.PoNo!, save.Document!.PoRelNo, save.Document.Lines[0].Line);
    }

    private static IvGoodsReceiptSaveRequest GrRequest(
        (string PoNo, short PoRelNo, short PoLineNo) po,
        decimal recvQty, string? lotNo = null, DateTime? trxDate = null) =>
        new()
        {
            TrxType = IvTrxTypes.GoodsReceive,
            TrxDate = trxDate ?? FixedToday,
            Lines =
            [
                new IvGoodsReceiptLineRequest
                {
                    PoNo = po.PoNo,
                    PoRelNo = po.PoRelNo,
                    PoLineNo = po.PoLineNo,
                    ToWarehouse = "MAIN",
                    ToLocation = "BIN1",
                    ToLotNo = lotNo,
                    ToRecvQty = recvQty
                }
            ]
        };

    private PoOrderService CreatePoSut()
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "MAIN");
        var attachRoot = Path.Combine(Path.GetTempPath(), "gr-po-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(attachRoot);
        var access = GrAccess();
        var attach = new PoOrderAttachmentService(
            _factory,
            tenant,
            access.Object,
            new FixedCurrentDateService(FixedToday),
            Options.Create(new AttachmentStorageOptions { RootPath = attachRoot }),
            Options.Create(new PoOrderOptions()),
            NullLogger<PoOrderAttachmentService>.Instance,
            TestDisabledProcurementApprovalGuard.Instance);

        return new PoOrderService(ErpWeb.Extensions.Abstractions.KnownEmptyExtensionValidationDispatcher.Instance,
            _factory,
            tenant,
            access.Object,
            _poNumbering,
            new FixedCurrentDateService(FixedToday),
            new PoOrderRepository(),
            Options.Create(new PoOrderOptions()),
            attach,
            NullLogger<PoOrderService>.Instance,
            TestDisabledProcurementApprovalGuard.Instance);
    }

    private IvGoodsReceiptService CreateGrSut(bool withLedger = false,
        DateTime? postingToday = null, bool enableBackdatedReplay = false,
        IIvFailureEvidenceReader? failureEvidence = null,
        IProcurementApprovalGuard? approval = null,
        IQaPhysicalHoldAuthorization? qaPhysical = null,
        IQaReceiptAuthorization? qaReceipt = null)
    {
        approval ??= TestDisabledProcurementApprovalGuard.Instance;
        var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "MAIN");
        var access = GrAccess();
        var postingRepo = new IvStockPostingRepository();
        IStockPostingCoordinator? coordinator = null;
        IIvInventoryHistoryWriter? historyWriter = null;
        if (withLedger)
        {
            historyWriter = new IvInventoryHistoryWriter();
            coordinator = new StockPostingCoordinator(
                _factory,
                tenant,
                new BranchStockTransactionLock(),
                new StockPeriodGuard(),
                new NoActiveStockFreezeGuard(),
                new InventoryValuationService());
        }

        var posting = new IvInventoryPostingService(
            _factory,
            tenant,
            access.Object,
            postingRepo,
            new IvStockCommonRepository(_factory),
            new PoOrderRepository(),
            NullLogger<IvInventoryPostingService>.Instance,
            currentDate: new FixedCurrentDateService(postingToday ?? DateTime.MaxValue.Date),
            historyWriter: historyWriter,
            coordinator: coordinator,
            configuration: enableBackdatedReplay
                ? new ConfigurationManager
                {
                    ["OpenPeriodBackdatedReplayEnabled"] = "true"
                }
                : null,
            purchaseCostAdjustments: withLedger && enableBackdatedReplay
                ? new PurchaseCostAdjustmentPostingService(coordinator!,
                    new StockValueAdjustmentWriter())
                : null,
            failureEvidence: failureEvidence,
            approval: approval,
            qaPhysical: qaPhysical,
            qaReceipt: qaReceipt);

        return new IvGoodsReceiptService(
            _factory,
            tenant,
            access.Object,
            new RunningNumberService(),
            new FixedCurrentDateService(FixedToday),
            new IvStockMasterRepository(_factory),
            new IvStockCommonRepository(_factory),
            new IvStockTransactionRepository(),
            postingRepo,
            posting,
            NullLogger<IvGoodsReceiptService>.Instance,
            approval: approval);
    }

    private async Task<int> PostGrAsync(
        IvGoodsReceiptService receipts,
        (string PoNo, short PoRelNo, short PoLineNo) po,
        DateTime date,
        decimal qty)
    {
        var save = await receipts.SaveNewAsync(GrRequest(po, qty, trxDate: date));
        Assert.True(save.Succeeded, save.ErrorMessage);
        var post = await receipts.PostAsync([save.BatchNo]);
        Assert.True(post.Succeeded, post.ErrorMessage);
        return save.BatchNo;
    }

    private IvPeriodCloseService CreatePeriodCloseService(DateTime today)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "MAIN");
        var reconciliation = new IvInventoryReconciliationService(_factory, tenant, access.Object);
        return new IvPeriodCloseService(
            _factory, tenant, access.Object,
            new FixedCurrentDateService(today), reconciliation,
            NullLogger<IvPeriodCloseService>.Instance);
    }

    private async Task AssertCreditNoteReplacementOwnerResolutionAsync(
        string cnDocNo, int grBatchNo)
    {
        await using var db = await _factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        var note = await db.PoInvoices.AsNoTracking().Include(i => i.Details)
            .SingleAsync(i => i.DocNo == cnDocNo);
        var owner = await db.StockPostings.AsNoTracking().SingleAsync(p =>
            p.SourceModule == "PROCUREMENT"
            && p.SourceDocumentType == "PO_INVOICE_CN"
            && p.SourceDocumentNo == cnDocNo
            && p.PostingRole == "PRIMARY");
        var oldSettlement = await db.PurchaseReceiptCostSettlements
            .AsNoTracking().SingleAsync(s => s.StockPostingId == owner.Id
                && s.ReversesSettlementId != null);
        var oldAdjustment = await db.PurchaseCostAdjustments
            .AsNoTracking().SingleAsync(a => a.StockPostingId == owner.Id
                && a.SourceDocumentType == "PO_INVOICE_CN"
                && a.ReversesAdjustmentId != null);
        var grOwner = await db.StockPostings.AsNoTracking().Where(p =>
            p.SourceModule == "INVENTORY"
            && p.SourceDocumentType == IvTrxTypes.GoodsReceive
            && p.SourceDocumentNo == grBatchNo.ToString()
            && p.PostingRole == "PRIMARY")
            .OrderByDescending(p => p.Id).FirstAsync();
        var replayRoot = (StockPosting)db.Entry(grOwner).CurrentValues.ToObject();
        replayRoot.Id = 0;
        replayRoot.RequestId = Guid.NewGuid();
        replayRoot.PostingSequence = await db.StockPostings.MaxAsync(p =>
            p.PostingSequence) + 1;
        replayRoot.PostingRole = "REVERSAL";
        replayRoot.ReversesPostingId = grOwner.Id;
        replayRoot.SealedAtUtc = DateTime.UtcNow;
        db.StockPostings.Add(replayRoot);
        await db.SaveChangesAsync();
        var run = new StockReplayRun
        {
            CompanyCode = note.CompanyCode,
            BranchCode = note.BranchCode,
            RootStockPostingId = replayRoot.Id,
            RootRequestId = replayRoot.RequestId,
            RootDocumentType = replayRoot.SourceDocumentType,
            RootDocumentId = replayRoot.SourceDocumentId,
            EarliestEffectiveAt = replayRoot.EffectiveAt,
            LatestEffectiveAt = replayRoot.EffectiveAt,
            PlanHash = new string('a', 64),
            CreatedAtUtc = DateTime.UtcNow,
            CreatedBy = "TEST"
        };
        db.StockReplayRuns.Add(run);
        await db.SaveChangesAsync();

        var oldSettlementReversal = (PurchaseReceiptCostSettlement)
            db.Entry(oldSettlement).CurrentValues.ToObject();
        oldSettlementReversal.Id = 0;
        oldSettlementReversal.StockPostingId = replayRoot.Id;
        oldSettlementReversal.ReversesSettlementId = oldSettlement.Id;
        db.PurchaseReceiptCostSettlements.Add(oldSettlementReversal);
        var oldAdjustmentReversal = (PurchaseCostAdjustment)
            db.Entry(oldAdjustment).CurrentValues.ToObject();
        oldAdjustmentReversal.Id = 0;
        oldAdjustmentReversal.StockPostingId = replayRoot.Id;
        oldAdjustmentReversal.ReversesAdjustmentId = oldAdjustment.Id;
        oldAdjustmentReversal.TotalAdjustmentAmount =
            -oldAdjustment.TotalAdjustmentAmount;
        oldAdjustmentReversal.InventoryAdjustmentAmount =
            -oldAdjustment.InventoryAdjustmentAmount;
        oldAdjustmentReversal.ConsumedVarianceAmount =
            -oldAdjustment.ConsumedVarianceAmount;
        db.PurchaseCostAdjustments.Add(oldAdjustmentReversal);
        await db.SaveChangesAsync();

        var oldPiSettlement = await db.PurchaseReceiptCostSettlements
            .AsNoTracking().SingleAsync(s =>
                s.Id == oldSettlement.ReversesSettlementId);
        var replacementPiSettlement = (PurchaseReceiptCostSettlement)
            db.Entry(oldPiSettlement).CurrentValues.ToObject();
        replacementPiSettlement.Id = 0;
        replacementPiSettlement.StockPostingId = replayRoot.Id;
        replacementPiSettlement.ReversesSettlementId = null;
        var oldPiAdjustment = await db.PurchaseCostAdjustments
            .AsNoTracking().SingleAsync(a =>
                a.Id == oldAdjustment.ReversesAdjustmentId);
        var replacementPiAdjustment = (PurchaseCostAdjustment)
            db.Entry(oldPiAdjustment).CurrentValues.ToObject();
        replacementPiAdjustment.Id = 0;
        replacementPiAdjustment.StockPostingId = replayRoot.Id;
        replacementPiAdjustment.ReversesAdjustmentId = null;
        db.PurchaseReceiptCostSettlements.Add(replacementPiSettlement);
        db.PurchaseCostAdjustments.Add(replacementPiAdjustment);
        await db.SaveChangesAsync();

        var replacementSettlement = (PurchaseReceiptCostSettlement)
            db.Entry(oldSettlement).CurrentValues.ToObject();
        replacementSettlement.Id = 0;
        replacementSettlement.StockPostingId = replayRoot.Id;
        replacementSettlement.ReversesSettlementId = replacementPiSettlement.Id;
        var replacementAdjustment = (PurchaseCostAdjustment)
            db.Entry(oldAdjustment).CurrentValues.ToObject();
        replacementAdjustment.Id = 0;
        replacementAdjustment.StockPostingId = replayRoot.Id;
        replacementAdjustment.ReversesAdjustmentId = replacementPiAdjustment.Id;
        db.PurchaseReceiptCostSettlements.Add(replacementSettlement);
        db.PurchaseCostAdjustments.Add(replacementAdjustment);
        await db.SaveChangesAsync();

        db.StockReplayEffects.Add(new StockReplayEffect
        {
            CompanyCode = note.CompanyCode,
            BranchCode = note.BranchCode,
            ReplayRunId = run.Id,
            RootStockPostingId = replayRoot.Id,
            BusinessOwnerPostingId = owner.Id,
            EffectKind = StockReplayEffectTypes.PurchaseCreditNoteCostReplacement,
            AffectedEntityType = StockReplayEffectTypes.PurchaseReceiptSettlement,
            AffectedEntityId = replacementSettlement.Id,
            OriginalEntityId = oldSettlement.Id,
            CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        var service = new PurchaseReceiptCostSettlementService();
        var incomplete = await service.RollbackCreditNoteAsync(db, note,
            owner.Id, replayRoot.Id, "TEST");
        Assert.False(incomplete.Succeeded);
        Assert.Contains("replay ownership", incomplete.Error,
            StringComparison.OrdinalIgnoreCase);

        db.StockReplayEffects.Add(new StockReplayEffect
        {
            CompanyCode = note.CompanyCode,
            BranchCode = note.BranchCode,
            ReplayRunId = run.Id,
            RootStockPostingId = replayRoot.Id,
            BusinessOwnerPostingId = owner.Id,
            EffectKind = StockReplayEffectTypes.PurchaseCreditNoteCostReplacement,
            AffectedEntityType = StockReplayEffectTypes.PurchaseCostAdjustment,
            AffectedEntityId = replacementAdjustment.Id,
            OriginalEntityId = oldAdjustment.Id,
            CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        var resolved = await service.RollbackCreditNoteAsync(db, note,
            owner.Id, replayRoot.Id, "TEST");
        Assert.True(resolved.Succeeded, resolved.Error);
        Assert.Equal(replacementSettlement.Id,
            Assert.Single(resolved.Settlements).ReversesSettlementId);
        Assert.Equal(replacementAdjustment.Id,
            Assert.Single(resolved.Adjustments).ReversesAdjustmentId);
        db.ChangeTracker.Clear();

        var secondRoot = (StockPosting)db.Entry(grOwner).CurrentValues.ToObject();
        secondRoot.Id = 0;
        secondRoot.RequestId = Guid.NewGuid();
        secondRoot.PostingSequence = await db.StockPostings.MaxAsync(p =>
            p.PostingSequence) + 1;
        secondRoot.PostingRole = "PRIMARY";
        secondRoot.DocumentRevision = grOwner.DocumentRevision + 100;
        secondRoot.ReversesPostingId = null;
        secondRoot.SealedAtUtc = DateTime.UtcNow;
        db.StockPostings.Add(secondRoot);
        await db.SaveChangesAsync();
        var secondRun = new StockReplayRun
        {
            CompanyCode = note.CompanyCode,
            BranchCode = note.BranchCode,
            RootStockPostingId = secondRoot.Id,
            RootRequestId = secondRoot.RequestId,
            RootDocumentType = secondRoot.SourceDocumentType,
            RootDocumentId = secondRoot.SourceDocumentId,
            EarliestEffectiveAt = secondRoot.EffectiveAt,
            LatestEffectiveAt = secondRoot.EffectiveAt,
            PlanHash = new string('b', 64),
            CreatedAtUtc = DateTime.UtcNow,
            CreatedBy = "TEST"
        };
        db.StockReplayRuns.Add(secondRun);
        await db.SaveChangesAsync();

        var secondSettlementReversal = (PurchaseReceiptCostSettlement)
            db.Entry(replacementSettlement).CurrentValues.ToObject();
        secondSettlementReversal.Id = 0;
        secondSettlementReversal.StockPostingId = secondRoot.Id;
        secondSettlementReversal.ReversesSettlementId = replacementSettlement.Id;
        var secondAdjustmentReversal = (PurchaseCostAdjustment)
            db.Entry(replacementAdjustment).CurrentValues.ToObject();
        secondAdjustmentReversal.Id = 0;
        secondAdjustmentReversal.StockPostingId = secondRoot.Id;
        secondAdjustmentReversal.ReversesAdjustmentId = replacementAdjustment.Id;
        secondAdjustmentReversal.TotalAdjustmentAmount =
            -replacementAdjustment.TotalAdjustmentAmount;
        secondAdjustmentReversal.InventoryAdjustmentAmount =
            -replacementAdjustment.InventoryAdjustmentAmount;
        secondAdjustmentReversal.ConsumedVarianceAmount =
            -replacementAdjustment.ConsumedVarianceAmount;
        db.PurchaseReceiptCostSettlements.Add(secondSettlementReversal);
        db.PurchaseCostAdjustments.Add(secondAdjustmentReversal);
        await db.SaveChangesAsync();

        var secondPiSettlement = (PurchaseReceiptCostSettlement)
            db.Entry(replacementPiSettlement).CurrentValues.ToObject();
        secondPiSettlement.Id = 0;
        secondPiSettlement.StockPostingId = secondRoot.Id;
        secondPiSettlement.ReversesSettlementId = null;
        var secondPiAdjustment = (PurchaseCostAdjustment)
            db.Entry(replacementPiAdjustment).CurrentValues.ToObject();
        secondPiAdjustment.Id = 0;
        secondPiAdjustment.StockPostingId = secondRoot.Id;
        secondPiAdjustment.ReversesAdjustmentId = null;
        db.PurchaseReceiptCostSettlements.Add(secondPiSettlement);
        db.PurchaseCostAdjustments.Add(secondPiAdjustment);
        await db.SaveChangesAsync();

        var secondSettlement = (PurchaseReceiptCostSettlement)
            db.Entry(replacementSettlement).CurrentValues.ToObject();
        secondSettlement.Id = 0;
        secondSettlement.StockPostingId = secondRoot.Id;
        secondSettlement.ReversesSettlementId = secondPiSettlement.Id;
        var secondAdjustment = (PurchaseCostAdjustment)
            db.Entry(replacementAdjustment).CurrentValues.ToObject();
        secondAdjustment.Id = 0;
        secondAdjustment.StockPostingId = secondRoot.Id;
        secondAdjustment.ReversesAdjustmentId = secondPiAdjustment.Id;
        db.PurchaseReceiptCostSettlements.Add(secondSettlement);
        db.PurchaseCostAdjustments.Add(secondAdjustment);
        await db.SaveChangesAsync();

        db.StockReplayEffects.AddRange(
            new StockReplayEffect
            {
                CompanyCode = note.CompanyCode,
                BranchCode = note.BranchCode,
                ReplayRunId = secondRun.Id,
                RootStockPostingId = secondRoot.Id,
                BusinessOwnerPostingId = owner.Id,
                EffectKind = StockReplayEffectTypes.PurchaseCreditNoteCostReplacement,
                AffectedEntityType = StockReplayEffectTypes.PurchaseReceiptSettlement,
                AffectedEntityId = secondSettlement.Id,
                OriginalEntityId = replacementSettlement.Id,
                CreatedAtUtc = DateTime.UtcNow
            },
            new StockReplayEffect
            {
                CompanyCode = note.CompanyCode,
                BranchCode = note.BranchCode,
                ReplayRunId = secondRun.Id,
                RootStockPostingId = secondRoot.Id,
                BusinessOwnerPostingId = owner.Id,
                EffectKind = StockReplayEffectTypes.PurchaseCreditNoteCostReplacement,
                AffectedEntityType = StockReplayEffectTypes.PurchaseCostAdjustment,
                AffectedEntityId = secondAdjustment.Id,
                OriginalEntityId = replacementAdjustment.Id,
                CreatedAtUtc = DateTime.UtcNow
            });
        await db.SaveChangesAsync();
        var repeated = await service.RollbackCreditNoteAsync(db, note,
            owner.Id, secondRoot.Id, "TEST");
        Assert.True(repeated.Succeeded, repeated.Error);
        Assert.Equal(secondSettlement.Id,
            Assert.Single(repeated.Settlements).ReversesSettlementId);
        Assert.Equal(secondAdjustment.Id,
            Assert.Single(repeated.Adjustments).ReversesAdjustmentId);
        await tx.RollbackAsync();
    }

    private PoInvoiceService CreatePiSut(bool enableBackdatedReplay = false, IBranchStockTransactionLock? testLock = null,
        DateTime? postingToday = null)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext(
            location: "MAIN");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(MenuCodes.PurchaseInvoice,
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var branchLock = testLock ?? new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(
            _factory, tenant, branchLock,
            new StockPeriodGuard(), new NoActiveStockFreezeGuard(),
            new InventoryValuationService());
        return new PoInvoiceService(
            _factory, tenant, access.Object,
            new FakePoInvoiceDocumentNumberingService(),
            new FixedCurrentDateService(postingToday ?? FixedToday),
            new PoInvoiceRepository(), new PoOrderRepository(),
            new PoCdnRepository(), Options.Create(new PoOrderOptions()),
            NullLogger<PoInvoiceService>.Instance,
            stockCoordinator: coordinator,
            costPostingCommands: new PurchaseCostPostingCommandFactory(),
            costAdjustments: new PurchaseCostAdjustmentPostingService(
                coordinator, new StockValueAdjustmentWriter()),
            receiptSettlements: new PurchaseReceiptCostSettlementService(),
            branchStockLock: branchLock,
            configuration: enableBackdatedReplay
                ? new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                    { ["OpenPeriodBackdatedReplayEnabled"] = "true" }).Build()
                : null);
    }

    private static decimal SignedPiSettlementQty(
        IReadOnlyCollection<PurchaseReceiptCostSettlement> rows)
    {
        var byId = rows.ToDictionary(x => x.Id);
        decimal total = 0m;
        foreach (var row in rows)
        {
            var sign = 1m;
            var parentId = row.ReversesSettlementId;
            var seen = new HashSet<long> { row.Id };
            while (parentId is long id && byId.TryGetValue(id, out var parent)
                && seen.Add(id))
            {
                sign = -sign;
                parentId = parent.ReversesSettlementId;
            }
            total += sign * row.SettledBaseQty;
        }
        return total;
    }

    private async Task EnsureActiveStockLedgerAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        if (!await db.StockLedgerEpochs.AnyAsync(x =>
                x.CompanyCode == "DEMO"
                && x.BranchCode == "HQ"
                && x.Status == StockLedgerEpochStatuses.Active))
        {
            db.StockLedgerEpochs.Add(new StockLedgerEpoch
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                EffectiveFrom = new DateTime(2026, 1, 1),
                Version = 2,
                Status = StockLedgerEpochStatuses.Active,
                MigrationBatchId = Guid.NewGuid(),
                ReconciliationManifestHash = new string('A', 64)
            });
        }

        if (!await db.StockCostPolicyRevisions.AnyAsync(x =>
                x.CompanyCode == "DEMO"
                && x.BranchCode == "HQ"
                && x.Status == StockCostPolicyStatuses.Active))
        {
            db.StockCostPolicyRevisions.Add(new StockCostPolicyRevision
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CostMethod = StockCostMethods.MovingAverage,
                EffectiveFrom = new DateTime(2026, 1, 1),
                Status = StockCostPolicyStatuses.Active,
                ApprovedBy = "TEST",
                ApprovedAtUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow,
                CreatedBy = "TEST"
            });
        }

        await db.SaveChangesAsync();
    }

    private static Mock<IAccessRightService> GrAccess()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(
                MenuCodes.PurchaseOrder,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        access.Setup(x => x.CanAsync(
                MenuCodes.InventoryGoodsReceipt,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return access;
    }

    private sealed class HiddenPoApprovalGuard : IProcurementApprovalGuard
    {
        private readonly IProcurementApprovalGuard _inner = TestDisabledProcurementApprovalGuard.Instance;

        public Task<bool> IsPoVisibleForGrAsync(
            AppDbContext db, string companyCode, string branchCode, string poNo, short poRelNo, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<string?> AssertPrConvertibleAsync(
            AppDbContext db, string companyCode, string branchCode, string prNo, CancellationToken cancellationToken = default) =>
            _inner.AssertPrConvertibleAsync(db, companyCode, branchCode, prNo, cancellationToken);

        public Task<string?> AssertPoReceivableAsync(
            AppDbContext db, string companyCode, string branchCode, string poNo, short poRelNo, CancellationToken cancellationToken = default) =>
            _inner.AssertPoReceivableAsync(db, companyCode, branchCode, poNo, poRelNo, cancellationToken);

        public Task<string?> AssertPoCloseableAsync(
            AppDbContext db, string companyCode, string branchCode, string poNo, short poRelNo, CancellationToken cancellationToken = default) =>
            _inner.AssertPoCloseableAsync(db, companyCode, branchCode, poNo, poRelNo, cancellationToken);

        public Task<string?> AssertDocumentMaterialEditAsync(
            AppDbContext db, string companyCode, string branchCode, string docType, string docNo, short docRev,
            string newFingerprint, CancellationToken cancellationToken = default) =>
            _inner.AssertDocumentMaterialEditAsync(db, companyCode, branchCode, docType, docNo, docRev, newFingerprint, cancellationToken);

        public Task<string?> AssertAttachmentMutationAsync(
            AppDbContext db, string companyCode, string branchCode, string docType, string docNo, short docRev,
            CancellationToken cancellationToken = default, bool deleting = false) =>
            _inner.AssertAttachmentMutationAsync(db, companyCode, branchCode, docType, docNo, docRev, cancellationToken, deleting);

        public Task<string?> ClosePendingOnDocumentCancelAsync(
            AppDbContext db, string companyCode, string branchCode, string docType, string docNo, short docRev,
            string actorUserId, CancellationToken cancellationToken = default) =>
            _inner.ClosePendingOnDocumentCancelAsync(db, companyCode, branchCode, docType, docNo, docRev, actorUserId, cancellationToken);

        public Task LockInstancesAsync(
            AppDbContext db, string companyCode, string branchCode, string docType,
            IEnumerable<(string DocNo, short DocRev)> keys, CancellationToken cancellationToken = default) =>
            _inner.LockInstancesAsync(db, companyCode, branchCode, docType, keys, cancellationToken);

        public Task<string?> LockPublishedPolicyAsync(
            AppDbContext db, string companyCode, string docType, CancellationToken cancellationToken = default) =>
            _inner.LockPublishedPolicyAsync(db, companyCode, docType, cancellationToken);

        public Task<bool> IsPrVisibleForPoAsync(
            AppDbContext db, string companyCode, string branchCode, string prNo, CancellationToken cancellationToken = default) =>
            _inner.IsPrVisibleForPoAsync(db, companyCode, branchCode, prNo, cancellationToken);

        public Task<string?> EvaluatePrConvertibleReadOnlyAsync(
            AppDbContext db, string companyCode, string branchCode, string prNo, CancellationToken cancellationToken = default) =>
            _inner.EvaluatePrConvertibleReadOnlyAsync(db, companyCode, branchCode, prNo, cancellationToken);

        public Task<IReadOnlySet<string>> FilterConvertiblePrNosReadOnlyAsync(
            AppDbContext db, string companyCode, string branchCode, IReadOnlyCollection<string> prNos,
            CancellationToken cancellationToken = default) =>
            _inner.FilterConvertiblePrNosReadOnlyAsync(db, companyCode, branchCode, prNos, cancellationToken);

        public Task<bool> CanReadDocumentAsync(
            AppDbContext db, string companyCode, string branchCode, string docType, string docNo, short docRev,
            string userId, CancellationToken cancellationToken = default) =>
            _inner.CanReadDocumentAsync(db, companyCode, branchCode, docType, docNo, docRev, userId, cancellationToken);
    }

    private sealed class FakeDoDocumentNumberingService : IDocumentNumberingService
    {
        private int _seq;
        public Task<DocumentNumberResult> NextAsync(
            AppDbContext db, string module, string extraPrefix, DateTime documentDate,
            DocumentNumberRequestMode requestMode, string currentDocNo, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref _seq);
            return Task.FromResult(new DocumentNumberResult($"DO{documentDate:yy}{documentDate:MM}-{n:D4}", "DO"));
        }
    }
}
