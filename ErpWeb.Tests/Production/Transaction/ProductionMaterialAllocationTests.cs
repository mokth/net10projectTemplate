using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Production;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Tests.Inventory.Transaction;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Model.Repositories.Purchase;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Data.Common;

namespace ErpWeb.Tests.Production.Transaction;
[Trait(TestCategories.Name, TestCategories.Production)]
public sealed class ProductionMaterialAllocationTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public ProductionMaterialAllocationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(new SqliteUnicodeLiteralInterceptor())
            .Options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
        ProductionLedgerTestFixture.SeedActiveEpochAsync(db).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Lot_control_uses_fefo_excludes_invalid_stock_and_splits_shortage()
    {
        var materialId = await SeedAsync(lotControl: true, location: null);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvLots.AddRange(
                Lot("A", new DateTime(2026, 10, 20)),
                Lot("B", new DateTime(2026, 10, 10)),
                Lot("EXPIRED", new DateTime(2026, 9, 30)),
                Lot("INACTIVE", new DateTime(2026, 10, 5), active: false));
            await db.SaveChangesAsync();
            var lots = await db.IvLots.ToDictionaryAsync(x => x.LotNo);
            db.IvBalLocs.AddRange(
                Balance(1, "A", 4m, new DateTime(2026, 9, 1), lots["A"].Id, "BIN-A", unitPrice: 8m),
                Balance(2, "B", 3m, new DateTime(2026, 9, 20), lots["B"].Id, "BIN-B", unitPrice: 9m),
                Balance(3, "EXPIRED", 99m, new DateTime(2026, 8, 1), lots["EXPIRED"].Id, "BIN-A"),
                Balance(4, "INACTIVE", 99m, new DateTime(2026, 8, 1), lots["INACTIVE"].Id, "BIN-A"),
                Balance(5, "B", 99m, new DateTime(2026, 8, 1), lots["B"].Id, "BIN-X", warehouse: "OTHER"));
            await db.SaveChangesAsync();
        }

        var result = await CreateSut(canViewCost: false).AutoAllocateAsync(new ProductionMaterialAllocationRequest
        {
            WorkOrderMaterialId = materialId,
            IssueDate = new DateTime(2026, 10, 1),
            RequestedQty = 10m
        });

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(10m, result.Data!.RequestedBaseQty);
        Assert.Equal(7m, result.Data.AllocatedBaseQty);
        Assert.Equal(3m, result.Data.ShortBaseQty);
        Assert.Equal(["B", "A"], result.Data.Allocations.Select(x => x.LotNo));
        Assert.All(result.Data.Allocations, x => Assert.Null(x.UnitPrice));
    }

    [Fact]
    public async Task Lot_without_expiry_falls_back_to_fifo_across_locations_and_cost_requires_permission()
    {
        var materialId = await SeedAsync(lotControl: true, location: "SITE");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvLots.AddRange(Lot("OLD", null), Lot("NEW", null));
            await db.SaveChangesAsync();
            var lots = await db.IvLots.ToDictionaryAsync(x => x.LotNo);
            db.IvBalLocs.AddRange(
                Balance(10, "NEW", 5m, new DateTime(2026, 9, 20), lots["NEW"].Id, "BIN-A", unitPrice: 12m),
                Balance(11, "OLD", 5m, new DateTime(2026, 9, 1), lots["OLD"].Id, "BIN-A", unitPrice: 7m),
                Balance(12, "OLD", 50m, new DateTime(2026, 8, 1), lots["OLD"].Id, "BIN-B", unitPrice: 1m));
            await db.SaveChangesAsync();
        }

        var result = await CreateSut(canViewCost: true).AutoAllocateAsync(new ProductionMaterialAllocationRequest
        {
            WorkOrderMaterialId = materialId,
            IssueDate = new DateTime(2026, 10, 1),
            RequestedQty = 6m
        });

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(["OLD"], result.Data!.Allocations.Select(x => x.LotNo));
        Assert.Equal(["BIN-B"], result.Data.Allocations.Select(x => x.Location));
        Assert.Equal([6m], result.Data.Allocations.Select(x => x.SuggestedBaseQty));
        Assert.Equal(1m, result.Data.Allocations[0].UnitPrice);
    }

    [Fact]
    public async Task Auto_allocate_subtracts_document_level_reserved_balance()
    {
        var materialId = await SeedAsync(lotControl: false, location: null);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(Balance(40, "", 100m, new DateTime(2026, 9, 1), null, "BIN-A"));
            await db.SaveChangesAsync();
        }

        var first = await CreateSut(canViewCost: false).AutoAllocateAsync(new ProductionMaterialAllocationRequest
        {
            WorkOrderMaterialId = materialId,
            IssueDate = new DateTime(2026, 10, 1),
            RequestedQty = 80m
        });
        Assert.True(first.Succeeded, first.Message);
        Assert.Equal(80m, first.Data!.AllocatedBaseQty);

        var reserved = first.Data.Allocations.ToDictionary(x => x.FromBalLocId, x => x.SuggestedBaseQty);
        var second = await CreateSut(canViewCost: false).AutoAllocateAsync(new ProductionMaterialAllocationRequest
        {
            WorkOrderMaterialId = materialId,
            IssueDate = new DateTime(2026, 10, 1),
            RequestedQty = 50m,
            ReservedBaseQtyByBalance = reserved
        });

        Assert.True(second.Succeeded, second.Message);
        Assert.Equal(20m, second.Data!.AllocatedBaseQty);
        Assert.Equal(30m, second.Data.ShortBaseQty);
    }

    [Fact]
    public async Task Other_open_ip_draft_reduces_candidate_availability_but_edit_excludes_its_own_reservation()
    {
        var materialId = await SeedAsync(lotControl: false, location: null);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(Balance(43, "", 10m, new DateTime(2026, 9, 1), null, "BIN-A"));
            await db.SaveChangesAsync();
        }

        var issueService = CreatePostingSut(CreateInventoryPosting());
        var draft = await issueService.CreateAsync(
            await CreateSaveRequestAsync(materialId, 43, basisQty: 5m, issueQty: 5m));
        Assert.True(draft.Succeeded, draft.Message);

        var allocation = CreateSut(canViewCost: false);
        var reserved = await allocation.GetStockCandidatesAsync(materialId, new DateTime(2026, 10, 1));
        Assert.True(reserved.Succeeded, reserved.Message);
        var candidate = Assert.Single(reserved.Data!, x => x.FromBalLocId == 43);
        Assert.Equal(10m, candidate.UsableBaseQty);
        Assert.Equal(5m, candidate.ReservedOtherDraftBaseQty);
        Assert.Equal(5m, candidate.AvailableToAllocateBaseQty);

        var edit = await allocation.GetStockCandidatesAsync(
            materialId, new DateTime(2026, 10, 1), excludeInventoryBatchNo: draft.Data!.BatchNo);
        Assert.True(edit.Succeeded, edit.Message);
        var editCandidate = Assert.Single(edit.Data!, x => x.FromBalLocId == 43);
        Assert.Equal(0m, editCandidate.ReservedOtherDraftBaseQty);
        Assert.Equal(10m, editCandidate.AvailableToAllocateBaseQty);
    }

    [Fact]
    public async Task Issue_post_rechecks_stock_taken_after_the_draft_was_saved()
    {
        var materialId = await SeedAsync(lotControl: false, location: "SITE");
        await using var db = await _factory.CreateDbContextAsync();
        var balance = Balance(43, "", 10m, new DateTime(2026, 9, 1), null, "BIN-A", unitPrice: 2m);
        db.IvBalLocs.Add(balance);
        await db.SaveChangesAsync();
        await InventoryLedgerTestFixture.SeedCostStateAsync(db, "RM001", 10m, 2m);

        var issues = CreatePostingSut(CreateInventoryPosting());
        var saved = await issues.CreateAsync(await CreateSaveRequestAsync(materialId, balance.Id, basisQty: 5m, issueQty: 5m));
        Assert.True(saved.Succeeded, saved.Message);

        balance.StdQty = 4m;
        await db.SaveChangesAsync();

        var posted = await issues.PostAsync([saved.Data!.BatchNo]);
        Assert.True(posted.Succeeded, posted.Message);
        var rejected = Assert.Single(posted.Data!.Batches);
        Assert.False(rejected.Succeeded);
        Assert.Contains("Insufficient current/as-of stock", rejected.Message, StringComparison.Ordinal);
        Assert.Equal(IvBatchStatuses.New, (await db.IvTrxBatches.SingleAsync()).BatchStatus);
        Assert.Empty(await db.ProductionMaterialMovements.ToListAsync());
        Assert.Empty(await db.StockPostings.ToListAsync());
    }

    [Fact]
    public async Task Draft_basis_is_cumulative_and_released_when_the_draft_is_deleted()
    {
        var materialId = await SeedAsync(lotControl: false, location: null);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(Balance(44, "", 20m, new DateTime(2026, 9, 1), null, "BIN-A"));
            await db.SaveChangesAsync();
        }

        var sut = CreatePostingSut(CreateInventoryPosting());
        var first = await sut.CreateAsync(
            await CreateSaveRequestAsync(materialId, 44, basisQty: 6m, issueQty: 1m));
        Assert.True(first.Succeeded, first.Message);

        var overPlan = await sut.CreateAsync(
            await CreateSaveRequestAsync(materialId, 44, basisQty: 5m, issueQty: 1m));
        Assert.False(overPlan.Succeeded);
        Assert.Contains("planning basis", overPlan.Message, StringComparison.OrdinalIgnoreCase);

        var deleted = await sut.DeleteAsync([first.Data!.BatchNo]);
        Assert.True(deleted.Succeeded, deleted.Message);
        Assert.Equal(1, deleted.Data!.SucceededCount);

        var released = await sut.CreateAsync(
            await CreateSaveRequestAsync(materialId, 44, basisQty: 5m, issueQty: 1m));
        Assert.True(released.Succeeded, released.Message);
    }

    [Fact]
    public async Task Over_standard_issue_requires_reason_on_draft_and_post()
    {
        var materialId = await SeedAsync(lotControl: false, location: null);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var material = await db.ProductionWorkOrderMaterials.SingleAsync(x => x.Uid == materialId);
            material.Tolerance = 10m;
            db.IvBalLocs.Add(Balance(45, "", 20m, new DateTime(2026, 9, 1), null, "BIN-A"));
            await db.SaveChangesAsync();
        }

        var sut = CreatePostingSut(CreateInventoryPosting());
        var withoutReason = await sut.CreateAsync(
            await CreateSaveRequestAsync(materialId, 45, basisQty: 10m, issueQty: 10.5m));
        Assert.False(withoutReason.Succeeded);
        Assert.Contains("Excess Issue Reason", withoutReason.Message, StringComparison.OrdinalIgnoreCase);

        var withReason = await sut.CreateAsync(await CreateSaveRequestAsync(
            materialId, 45, basisQty: 10m, issueQty: 10.5m, excessIssueReason: "Setup loss"));
        Assert.True(withReason.Succeeded, withReason.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.ProductionMaterialIssueLines.SingleAsync()).ExcessIssueReason = null;
            await db.SaveChangesAsync();
        }

        var post = await sut.PostAsync([withReason.Data!.BatchNo]);
        Assert.True(post.Succeeded, post.Message);
        Assert.Equal(1, post.Data!.FailedCount);
        Assert.Contains("Excess Issue Reason", post.Data.Batches[0].Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Reconciliation_reports_open_drafts_then_unused_issued_material()
    {
        var materialId = await SeedAsync(lotControl: false, location: null);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(Balance(46, "", 10m, new DateTime(2026, 9, 1), null, "BIN-A", unitPrice: 2m));
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "RM001", 10m, 2m);
        }

        var issueService = CreatePostingSut(CreateInventoryPosting());
        var draft = await issueService.CreateAsync(
            await CreateSaveRequestAsync(materialId, 46, basisQty: 4m, issueQty: 4m));
        Assert.True(draft.Succeeded, draft.Message);

        var reconciliation = new ProductionMaterialReconciliationService();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync();
            var openDraft = await reconciliation.ReconcileAsync(db, "DEMO", "HQ", order.Uid);
            Assert.False(openDraft.IsReconciled);
            Assert.Contains(openDraft.Findings, x => x.Code == "OPEN_IP_DRAFT" && x.InventoryBatchNo == draft.Data!.BatchNo);
        }

        var posted = await issueService.PostAsync([draft.Data!.BatchNo]);
        Assert.True(posted.Succeeded, posted.Message);
        Assert.Equal(1, posted.Data!.SucceededCount);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync();
            var unused = await reconciliation.ReconcileAsync(db, "DEMO", "HQ", order.Uid);
            var finding = Assert.Single(unused.Findings, x => x.Code == "UNUSED_ISSUED_MATERIAL");
            Assert.Equal("RM001", finding.ItemCode);
            Assert.Equal(4m, finding.RemainingBaseQty);
            Assert.Equal(draft.Data!.BatchNo, finding.InventoryBatchNo);
        }
    }

    [Fact]
    public async Task Bom_preview_rejects_zero_and_over_planned_and_scales_with_tolerance_max()
    {
        var materialId = await SeedAsync(lotControl: false, location: "SITE");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var material = await db.ProductionWorkOrderMaterials.SingleAsync(x => x.Uid == materialId);
            material.Tolerance = 5m;
            material.RequiredQty = 100m;
            db.IvBalLocs.Add(Balance(41, "", 200m, new DateTime(2026, 9, 1), null, "BIN-B"));
            await db.SaveChangesAsync();
            var operationId = material.WorkOrderOperationId!.Value;
            var access = Access(canViewCost: false);
            var allocation = new ProductionMaterialAllocationService(
                _factory, InventoryTenantTestHelper.CreateTenantContext(), access.Object,
                new FixedCurrentDateService(new DateTime(2026, 10, 1)));
            var sut = new ProductionMaterialIssueService(
                _factory, InventoryTenantTestHelper.CreateTenantContext(), access.Object,
                new FixedCurrentDateService(new DateTime(2026, 10, 1)), allocation);

            var zero = await sut.GetBomPreviewAsync(operationId, 0m, new DateTime(2026, 10, 1));
            Assert.False(zero.Succeeded);

            var over = await sut.GetBomPreviewAsync(operationId, 11m, new DateTime(2026, 10, 1));
            Assert.False(over.Succeeded);

            var ok = await sut.GetBomPreviewAsync(operationId, 2m, new DateTime(2026, 10, 1));
            Assert.True(ok.Succeeded, ok.Message);
            var line = Assert.Single(ok.Data!.Lines);
            Assert.Equal(20m, line.RequestedMaterialQty);
            Assert.Equal(21m, line.MaxIssueQty);
            Assert.Equal(20m, line.SuggestedIssueQty);
        }
    }

    [Fact]
    public async Task Future_issue_date_and_unsupported_execution_mode_are_blocked()
    {
        var materialId = await SeedAsync(lotControl: false, location: null);
        var sut = CreateSut(canViewCost: true);

        var future = await sut.GetStockCandidatesAsync(materialId, new DateTime(2026, 10, 2));
        Assert.False(future.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, future.ErrorCode);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var material = await db.ProductionWorkOrderMaterials.SingleAsync();
            material.IssueMethod = PrMaterialIssueMethods.Backflush;
            await db.SaveChangesAsync();
        }

        var blocked = await sut.GetStockCandidatesAsync(materialId, new DateTime(2026, 10, 1));
        Assert.False(blocked.Succeeded);
        Assert.Contains("manual", blocked.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Workspace_uses_movement_facts_and_live_eligible_availability()
    {
        var materialId = await SeedAsync(lotControl: false, location: "SITE");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var material = await db.ProductionWorkOrderMaterials.SingleAsync();
            db.IvBalLocs.AddRange(
                Balance(20, "", 6m, new DateTime(2026, 9, 1), null, "BIN-A"),
                Balance(21, "", 1m, new DateTime(2026, 9, 2), null, "BIN-B"));
            db.ProductionMaterialMovements.AddRange(
                Movement(material, 1, ProductionMaterialMovementTypes.Issue, 4m),
                Movement(material, 2, ProductionMaterialMovementTypes.IssueReversal, 1m),
                Movement(material, 3, ProductionMaterialMovementTypes.Return, 0.5m),
                Movement(material, 4, ProductionMaterialMovementTypes.Consume, 2m));
            await db.SaveChangesAsync();
        }

        var access = Access(canViewCost: false);
        var allocation = new ProductionMaterialAllocationService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(),
            access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 1)));
        var sut = new ProductionMaterialIssueService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(),
            access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 1)),
            allocation);

        var result = await sut.GetWorkspaceAsync("WO-1");

        Assert.True(result.Succeeded, result.Message);
        var line = Assert.Single(result.Data!.Materials);
        Assert.Equal(3m, line.IssuedQty);
        Assert.Equal(0.5m, line.ReturnedQty);
        Assert.Equal(2.5m, line.NetIssuedQty);
        Assert.Equal(7.5m, line.OutstandingQty);
        Assert.Equal(2m, line.ConsumedQty);
        Assert.Equal(7m, line.AvailableQty);
        Assert.Equal(0.5m, line.ShortageQty);
        Assert.True(line.CanManualIssue);
        Assert.Equal(new DateTime(2026, 10, 1), result.Data.IssueDate);
    }

    [Fact]
    public async Task Post_creates_inventory_and_production_facts_and_replay_is_idempotent()
    {
        var materialId = await SeedAsync(lotControl: false, location: "SITE");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(Balance(30, "", 10m, new DateTime(2026, 9, 1), null, "BIN-A", unitPrice: 2m));
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "RM001", 10m, 2m);
        }

        var request = await CreatePostRequestAsync(materialId, 30, issueQty: 4m);
        var sut = CreatePostingSut(CreateInventoryPosting(), DateTime.Today);

        var first = await sut.PostAsync(request);
        var replay = await sut.PostAsync(request);

        Assert.True(first.Succeeded, first.Message);
        Assert.True(replay.Succeeded, replay.Message);
        Assert.Equal(first.Data!.BatchNo, replay.Data!.BatchNo);
        Assert.Equal(ProductionWorkOrderStatuses.InProgress, first.Data.WorkOrderStatus);
        var postedMaterial = Assert.Single(first.Data.Materials);
        Assert.Equal(materialId, postedMaterial.WorkOrderMaterialId);
        Assert.Equal(4m, postedMaterial.IssuedQty);
        Assert.Equal(6m, postedMaterial.OutstandingQty);

        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(6m, (await verify.IvBalLocs.SingleAsync(x => x.Id == 30)).StdQty);
        Assert.Equal(IvBatchStatuses.Posted, (await verify.IvTrxBatches.SingleAsync()).BatchStatus);
        var history = Assert.Single(await verify.IvTrxHistories.ToListAsync());
        Assert.Equal("BIN-A", history.FrLocation);
        var movement = Assert.Single(await verify.ProductionMaterialMovements.ToListAsync());
        Assert.Equal(4m, movement.Qty);
        Assert.Equal(4m, movement.BaseQty);
        Assert.Equal("BIN-A", movement.LocationCode);
        Assert.Equal(2m, movement.UnitCost);
        Assert.Equal(8m, movement.TotalCost);
        Assert.Equal(4m, (await verify.ProductionWorkOrderMaterials.SingleAsync()).IssuedQty);
        Assert.Equal(ProductionWorkOrderStatuses.InProgress, (await verify.ProductionWorkOrders.SingleAsync()).Status);
        Assert.Equal(ProductionPostingLinkStatuses.Succeeded, (await verify.ProductionPostingLinks.SingleAsync()).Status);
        Assert.Single(await verify.ProductionAuditEvents.Where(x => x.EventType == ProductionAuditEventTypes.MaterialIssued).ToListAsync());

        var list = await sut.SearchAsync(new ProductionMaterialIssueListQuery { WorkOrderNo = "WO-1" });
        Assert.True(list.Succeeded, list.Message);
        var listRow = Assert.Single(list.Data!.Rows);
        Assert.Equal(first.Data.BatchNo, listRow.BatchNo);
        Assert.Equal(1, listRow.LineCount);

        var document = await sut.GetAsync(first.Data.BatchNo);
        Assert.True(document.Succeeded, document.Message);
        Assert.Equal("WO-1", document.Data!.WorkOrderNo);
        Assert.Equal(10m, document.Data.ProductionQtyThisIssue);
        var documentLine = Assert.Single(document.Data.Lines);
        Assert.Equal(4m, documentLine.IssueQty);
        Assert.Equal(2m, documentLine.UnitCost);

        var rollbackRequest = new ProductionMaterialIssueRollbackRequest
        {
            PostingRequestId = Guid.NewGuid().ToString("N"),
            InventoryBatchNo = first.Data.BatchNo,
            Reason = "Incorrect production issue"
        };
        var rollback = await sut.RollbackAsync(rollbackRequest);
        var rollbackReplay = await sut.RollbackAsync(rollbackRequest);

        Assert.True(rollback.Succeeded, rollback.Message);
        Assert.True(rollbackReplay.Succeeded, rollbackReplay.Message);
        Assert.Equal(rollback.Data!.RollbackOperationId, rollbackReplay.Data!.RollbackOperationId);
        Assert.Equal(0m, Assert.Single(rollback.Data.Materials).IssuedQty);

        verify.ChangeTracker.Clear();
        Assert.Equal(10m, (await verify.IvBalLocs.SingleAsync(x => x.Id == 30)).StdQty);
        Assert.Equal(IvBatchStatuses.New, (await verify.IvTrxBatches.SingleAsync()).BatchStatus);
        Assert.Equal(2, await verify.IvTrxHistories.CountAsync());
        var movements = await verify.ProductionMaterialMovements.OrderBy(x => x.Uid).ToListAsync();
        Assert.Equal(2, movements.Count);
        Assert.Equal(ProductionMaterialMovementTypes.Issue, movements[0].MovementType);
        Assert.Equal(ProductionMaterialMovementTypes.IssueReversal, movements[1].MovementType);
        Assert.Equal(movements[0].Uid, movements[1].OriginalMovementId);
        Assert.Equal(0m, (await verify.ProductionWorkOrderMaterials.SingleAsync()).IssuedQty);
        Assert.Equal(ProductionWorkOrderStatuses.InProgress, (await verify.ProductionWorkOrders.SingleAsync()).Status);
        var links = await verify.ProductionPostingLinks.OrderBy(x => x.Uid).ToListAsync();
        Assert.Equal(3, links.Count);
        var originalLink = Assert.Single(links, x =>
            x.CommandType == ProductionPostingCommandTypes.MaterialIssuePost
            && x.DocumentRevision == 1);
        var rollbackLink = Assert.Single(links, x =>
            x.CommandType == ProductionPostingCommandTypes.MaterialIssueRollback);
        var nextLink = Assert.Single(links, x =>
            x.CommandType == ProductionPostingCommandTypes.MaterialIssuePost
            && x.DocumentRevision == 2);
        Assert.Equal(ProductionPostingLinkStatuses.Succeeded, originalLink.Status);
        Assert.Equal(ProductionPostingLinkStatuses.Succeeded, rollbackLink.Status);
        Assert.Equal(originalLink.Uid, rollbackLink.OriginalPostingLinkId);
        Assert.Equal(ProductionPostingLinkStatuses.Draft, nextLink.Status);
        Assert.Single(await verify.ProductionAuditEvents.Where(x => x.EventType == ProductionAuditEventTypes.MaterialIssueRolledBack).ToListAsync());
    }

    [Fact]
    public async Task Rollback_then_edit_qty_and_repost_preserves_historical_batch_details()
    {
        var materialId = await SeedAsync(lotControl: false, location: null);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(Balance(33, "", 10m, new DateTime(2026, 9, 1), null, "BIN-A", unitPrice: 2m));
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "RM001", 10m, 2m);
        }

        var sut = CreatePostingSut(CreateInventoryPosting(), DateTime.Today);
        var posted = await sut.PostAsync(await CreatePostRequestAsync(materialId, 33, issueQty: 4m));
        Assert.True(posted.Succeeded, posted.Message);
        var batchNo = posted.Data!.BatchNo;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var originalDetailId = (await db.IvTrxBatchDetails.SingleAsync()).Id;
            Assert.True(await db.ProductionMaterialMovements.AnyAsync(x => x.InventoryBatchDetailId == originalDetailId));
        }

        var rollback = await sut.RollbackAsync(new ProductionMaterialIssueRollbackRequest
        {
            PostingRequestId = Guid.NewGuid().ToString("N"),
            InventoryBatchNo = batchNo,
            Reason = "Correct quantity"
        });
        Assert.True(rollback.Succeeded, rollback.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.AsNoTracking().SingleAsync();
            var operationId = await db.ProductionWorkOrderOperations.AsNoTracking()
                .Where(x => x.WorkOrderId == order.Uid).Select(x => x.Uid).SingleAsync();
            var detailIdBeforeEdit = (await db.IvTrxBatchDetails.SingleAsync()).Id;

            var update = await sut.UpdateAsync(batchNo, new ProductionMaterialIssueSaveRequest
            {
                WorkOrderNo = order.WorkOrderNo,
                WorkOrderOperationId = operationId,
                SnapshotRevision = order.SnapshotRevision,
                SnapshotHash = order.SnapshotHash,
                ProductionQtyThisIssue = 10m,
                TrxDateTime = DateTime.Today,
                RefNo = "AUTO",
                Remark = "Corrected after rollback",
                Lines =
                [
                    new ProductionMaterialIssueLineRequest
                    {
                        WorkOrderMaterialId = materialId,
                        IssueQty = 3m,
                        Allocations =
                        [
                            new ProductionMaterialIssueAllocationRequest { FromBalLocId = 33, BaseQty = 3m }
                        ]
                    }
                ]
            });
            Assert.True(update.Succeeded, update.Message);

            db.ChangeTracker.Clear();
            var historical = await db.IvTrxBatchDetails.SingleAsync(x => x.Id == detailIdBeforeEdit);
            var corrected = await db.IvTrxBatchDetails
                .OrderByDescending(x => x.DocumentRevision).FirstAsync();
            Assert.Equal(4m, historical.FrStdQty);
            Assert.NotEqual(detailIdBeforeEdit, corrected.Id);
            Assert.True(corrected.DocumentRevision > historical.DocumentRevision);
            Assert.Equal(3m, corrected.FrStdQty);
            Assert.Equal(3m, (await db.ProductionMaterialIssueLines.SingleAsync()).IssueQty);
        }

        var archived = await sut.DeleteAsync([batchNo]);
        Assert.True(archived.Succeeded);
        Assert.Equal(1, archived.Data!.SucceededCount);
        Assert.Equal(0, archived.Data.FailedCount);
        await using var afterArchive = await _factory.CreateDbContextAsync();
        Assert.NotNull((await afterArchive.IvTrxBatches.SingleAsync()).DeletedAtUtc);
        Assert.True(await afterArchive.IvTrxHistories.AnyAsync());
    }

    [Fact]
    public async Task Rollback_is_blocked_when_a_later_movement_depends_on_the_issue()
    {
        var materialId = await SeedAsync(lotControl: false, location: null);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(Balance(32, "", 10m, new DateTime(2026, 9, 1), null, "BIN-A", unitPrice: 2m));
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "RM001", 10m, 2m);
        }
        var sut = CreatePostingSut(CreateInventoryPosting());
        var posted = await sut.PostAsync(await CreatePostRequestAsync(materialId, 32, issueQty: 4m));
        Assert.True(posted.Succeeded, posted.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var issue = await db.ProductionMaterialMovements.SingleAsync();
            db.ProductionMaterialMovements.Add(new ProductionMaterialMovement
            {
                CompanyCode = issue.CompanyCode, BranchCode = issue.BranchCode,
                WorkOrderId = issue.WorkOrderId, WorkOrderMaterialId = issue.WorkOrderMaterialId,
                WorkOrderOperationId = issue.WorkOrderOperationId, MovementType = ProductionMaterialMovementTypes.Consume,
                MovementDate = issue.MovementDate.AddMinutes(1), ItemCode = issue.ItemCode,
                Qty = 1m, Uom = issue.Uom, BaseQty = 1m, BaseUom = issue.BaseUom,
                ConversionFactorToBase = issue.ConversionFactorToBase, WarehouseCode = issue.WarehouseCode,
                LocationCode = issue.LocationCode, LotNo = issue.LotNo, LotId = issue.LotId,
                FromBalLocId = issue.FromBalLocId, ItemStatus = issue.ItemStatus,
                InventoryBatchId = issue.InventoryBatchId, InventoryBatchNo = issue.InventoryBatchNo,
                InventoryBatchDetailId = issue.InventoryBatchDetailId, InventoryTrxLineNo = issue.InventoryTrxLineNo,
                UnitCost = issue.UnitCost, TotalCost = issue.UnitCost, PostingLinkId = issue.PostingLinkId,
                OriginalMovementId = issue.Uid, CreatedDate = issue.CreatedDate.AddMinutes(1), CreatedBy = "admin"
            });
            await db.SaveChangesAsync();
        }

        var result = await sut.RollbackAsync(new ProductionMaterialIssueRollbackRequest
        {
            PostingRequestId = Guid.NewGuid().ToString("N"), InventoryBatchNo = posted.Data!.BatchNo,
            Reason = "Should be blocked"
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, result.ErrorCode);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(6m, (await verify.IvBalLocs.SingleAsync(x => x.Id == 32)).StdQty);
        Assert.Equal(IvBatchStatuses.Posted, (await verify.IvTrxBatches.SingleAsync()).BatchStatus);
        Assert.DoesNotContain(await verify.ProductionMaterialMovements.ToListAsync(), x => x.MovementType == ProductionMaterialMovementTypes.IssueReversal);
    }

    [Fact]
    public async Task Issue_can_reverse_after_its_consume_has_been_reversed()
    {
        var materialId = await SeedAsync(lotControl: false, location: null);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(Balance(34, "", 10m, new DateTime(2026, 9, 1), null, "BIN-A", unitPrice: 2m));
            await db.SaveChangesAsync();
            await InventoryLedgerTestFixture.SeedCostStateAsync(db, "RM001", 10m, 2m);
        }
        var sut = CreatePostingSut(CreateInventoryPosting());
#pragma warning disable CS0618 // Compatibility adapter is intentional in this end-to-end regression.
        var posted = await sut.PostAsync(await CreatePostRequestAsync(materialId, 34, issueQty: 4m));
#pragma warning restore CS0618
        Assert.True(posted.Succeeded, posted.Message);

        long outputId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync();
            order.SnapshotHashVersion = ProductionSnapshotHashVersions.Current;
            var route = await db.ProductionWorkOrderRouteSteps.SingleAsync();
            route.StageSequence = 1;
            route.OutputItemCode = "FG001";
            route.OutputType = PrRouteOutputTypes.WipNonstock;
            route.YieldPercent = 100m;
            route.OutputUom = "KG";
            route.OutputBaseUom = "KG";
            route.OutputConversionFactorToBase = 1m;
            var operation = await db.ProductionWorkOrderOperations.SingleAsync();
            operation.ProcessSequence = 10;
            operation.PlannedInputUom = "KG";
            operation.PlannedOutputUom = "KG";
            operation.IsFinalOperation = true;
            operation.RemainingQty = operation.PlannedOutputQty;

            var token = Guid.NewGuid().ToString("N");
            var link = new ProductionPostingLink
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                CommandType = ProductionPostingCommandTypes.OutputPost,
                PostingRequestId = token,
                WorkOrderId = order.Uid,
                ProductionDocumentType = ProductionDocumentTypes.ProductionOutput,
                ProductionDocumentNo = "OUT-CHAIN",
                SnapshotRevision = order.SnapshotRevision,
                SnapshotHash = order.SnapshotHash,
                Status = ProductionPostingLinkStatuses.Draft,
                CreatedDate = new DateTime(2026, 10, 1),
                CreatedBy = "admin",
            };
            var output = new ProductionOutput
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DocumentNo = "OUT-CHAIN",
                WorkOrderId = order.Uid,
                RouteStepId = route.Uid,
                WorkOrderOperationId = operation.Uid,
                ProductionDate = new DateTime(2026, 10, 1, 8, 0, 0),
                GoodQty = 4m,
                OutputUom = "KG",
                OutputItemCode = "FG001",
                OutputType = PrRouteOutputTypes.WipNonstock,
                OutputLotNo = "CHAIN",
                SnapshotRevision = order.SnapshotRevision,
                SnapshotHash = order.SnapshotHash,
                CreateRequestId = token,
                CreateRequestFingerprint = new string('A', 64),
                CreatedDate = new DateTime(2026, 10, 1),
                CreatedBy = "admin",
                RowVersion = [1],
            };
            db.ProductionPostingLinks.Add(link);
            db.ProductionOutputs.Add(output);
            await db.SaveChangesAsync();
            link.ProductionDocumentLineId = output.Uid;
            await db.SaveChangesAsync();
            var material = await db.ProductionWorkOrderMaterials.SingleAsync();
            db.ProductionOutputMaterials.Add(new ProductionOutputMaterial
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                ProductionOutputId = output.Uid,
                WorkOrderMaterialId = material.Uid,
                ComponentCode = material.ComponentCode,
                RequiredUom = material.RequiredUom ?? "KG",
                SupplySource = material.SupplySource,
                IssueMethod = material.IssueMethod,
                WoBomRequiredQty = material.RequiredQty,
                ConversionFactorToBase = material.ConversionFactorToBase,
                BaseUom = material.BaseUom,
                StandardQty = 4m,
                ConsumeQty = 4m,
                CreatedDate = new DateTime(2026, 10, 1),
                CreatedBy = "admin",
                RowVersion = [1],
            });
            await db.SaveChangesAsync();
            outputId = output.Uid;
        }

        var outputAccess = Access(canViewCost: true);
        outputAccess.Setup(x => x.CanAsync(
                MenuCodes.PlanningDailyProduction,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var outputService = ProductionLedgerTestFixture.CreateProductionOutputService(
            _factory,
            access: outputAccess.Object);
        var consumed = await outputService.PostAsync(outputId);
        Assert.True(consumed.Succeeded, consumed.Message);
        var consumeReversed = await outputService.RollbackAsync(new ProductionOutputRollbackRequest
        {
            OutputId = outputId,
            PostingRequestId = Guid.NewGuid().ToString("N"),
            Reason = "Reverse consume before issue",
        });
        Assert.True(consumeReversed.Succeeded, consumeReversed.Message);

        var result = await sut.RollbackAsync(new ProductionMaterialIssueRollbackRequest
        {
            PostingRequestId = Guid.NewGuid().ToString("N"),
            InventoryBatchNo = posted.Data!.BatchNo,
            Reason = "Downstream consume was reversed",
        });

        Assert.True(result.Succeeded, result.Message);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(10m, (await verify.IvBalLocs.SingleAsync(x => x.Id == 34)).StdQty);
        Assert.Equal(0m, (await verify.ProductionWorkOrderMaterials.SingleAsync()).IssuedQty);
        var issueReversal = await verify.ProductionMaterialMovements.SingleAsync(
            x => x.MovementType == ProductionMaterialMovementTypes.IssueReversal);
        Assert.NotNull(issueReversal.OriginalMovementId);
        var balanceReversal = await verify.ProductionBalLotMovements.SingleAsync(
            x => x.MovementType == ProductionBalLotMovementTypes.IssueReversal);
        Assert.NotNull(balanceReversal.OriginalMovementId);
    }

    [Fact]
    public async Task Inventory_failure_rolls_back_batch_stock_link_and_production_changes()
    {
        var materialId = await SeedAsync(lotControl: false, location: null);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvBalLocs.Add(Balance(31, "", 10m, new DateTime(2026, 9, 1), null, "BIN-A", unitPrice: 2m));
            await db.SaveChangesAsync();
        }

        var inner = CreateInventoryPosting();
        var failedPosting = new Mock<IIvInventoryPostingService>();
        failedPosting
            .Setup(x => x.PostStockOutInTransactionAsync(
                It.IsAny<StockPostingContext>(),
                It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (
                StockPostingContext? context,
                AppDbContext db, string company, string branch, string user, int batchNo, string trxType, CancellationToken ct) =>
            {
                var staged = await inner.PostStockOutInTransactionAsync(context, db, company, branch, user, batchNo, trxType, ct);
                Assert.True(staged.Succeeded, staged.ErrorMessage);
                return IvInventoryPostingBatchResult.Fail(batchNo, "Forced failure after inventory changes were staged.");
            });
        failedPosting
            .Setup(x => x.BeginPostingInTransactionAsync(
                It.IsAny<AppDbContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockPostingBeginResult(false, false, null, null));

        var result = await CreatePostingSut(failedPosting.Object)
            .PostAsync(await CreatePostRequestAsync(materialId, 31, issueQty: 4m));

        Assert.False(result.Succeeded);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(10m, (await verify.IvBalLocs.SingleAsync(x => x.Id == 31)).StdQty);
        var savedBatch = await verify.IvTrxBatches.SingleAsync();
        Assert.Equal(IvBatchStatuses.New, savedBatch.BatchStatus);
        Assert.Empty(await verify.IvTrxHistories.ToListAsync());
        Assert.Empty(await verify.ProductionMaterialMovements.ToListAsync());
        Assert.Equal(ProductionPostingLinkStatuses.Draft, (await verify.ProductionPostingLinks.SingleAsync()).Status);
        Assert.Empty(await verify.ProductionAuditEvents.ToListAsync());
        Assert.Single(await verify.MsRunningNos.ToListAsync());
        Assert.Equal(0m, (await verify.ProductionWorkOrderMaterials.SingleAsync()).IssuedQty);
        Assert.Equal(ProductionWorkOrderStatuses.Released, (await verify.ProductionWorkOrders.SingleAsync()).Status);
    }

    private ProductionMaterialAllocationService CreateSut(bool canViewCost)
    {
        var access = Access(canViewCost);
        return new ProductionMaterialAllocationService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(),
            access.Object,
            new FixedCurrentDateService(new DateTime(2026, 10, 1)));
    }

    private ProductionMaterialIssueService CreatePostingSut(
        IIvInventoryPostingService posting, DateTime? businessDate = null)
    {
        var clock = new FixedCurrentDateService(businessDate ?? new DateTime(2026, 10, 1));
        var access = Access(canViewCost: true);
        access.Setup(x => x.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Add, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        access.Setup(x => x.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Edit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        access.Setup(x => x.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Post, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        access.Setup(x => x.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Rollback, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        access.Setup(x => x.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Delete, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var allocation = new ProductionMaterialAllocationService(
            _factory, tenant, access.Object, clock);
        return new ProductionMaterialIssueService(
            _factory, tenant, access.Object, clock,
            allocation, new RunningNumberService(), new IvStockPostingRepository(), posting);
    }

    private IIvInventoryPostingService CreateInventoryPosting() =>
        ProductionLedgerTestFixture.CreateInventoryPosting(_factory);

    private ProductionOutputService CreateOutputService() =>
        ProductionLedgerTestFixture.CreateProductionOutputService(
            _factory,
            access: Access(canViewCost: true).Object);

    private async Task<ProductionMaterialIssuePostRequest> CreatePostRequestAsync(
        long materialId,
        int balanceId,
        decimal issueQty)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var order = await db.ProductionWorkOrders.AsNoTracking().SingleAsync();
        return new ProductionMaterialIssuePostRequest
        {
            PostingRequestId = Guid.NewGuid().ToString("N"),
            WorkOrderNo = order.WorkOrderNo,
            SnapshotRevision = order.SnapshotRevision,
            SnapshotHash = order.SnapshotHash,
            ProductionQtyThisIssue = 10m,
            IssueDate = new DateTime(2026, 10, 1),
            Remark = "Production issue test",
            Lines =
            [
                new ProductionMaterialIssueLineRequest
                {
                    WorkOrderMaterialId = materialId,
                    IssueQty = issueQty,
                    Allocations =
                    [
                        new ProductionMaterialIssueAllocationRequest
                        {
                            FromBalLocId = balanceId,
                            BaseQty = issueQty
                        }
                    ]
                }
            ]
        };
    }

    private async Task<ProductionMaterialIssueSaveRequest> CreateSaveRequestAsync(
        long materialId,
        int balanceId,
        decimal basisQty,
        decimal issueQty,
        string? excessIssueReason = null)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var order = await db.ProductionWorkOrders.AsNoTracking().SingleAsync();
        var operationId = await db.ProductionWorkOrderOperations.AsNoTracking()
            .Where(x => x.WorkOrderId == order.Uid).Select(x => x.Uid).SingleAsync();
        return new ProductionMaterialIssueSaveRequest
        {
            WorkOrderNo = order.WorkOrderNo,
            WorkOrderOperationId = operationId,
            SnapshotRevision = order.SnapshotRevision,
            SnapshotHash = order.SnapshotHash,
            ProductionQtyThisIssue = basisQty,
            TrxDateTime = new DateTime(2026, 10, 1),
            RefNo = "AUTO",
            Lines =
            [
                new ProductionMaterialIssueLineRequest
                {
                    WorkOrderMaterialId = materialId,
                    IssueQty = issueQty,
                    ExcessIssueReason = excessIssueReason,
                    Allocations =
                    [
                        new ProductionMaterialIssueAllocationRequest
                        {
                            FromBalLocId = balanceId,
                            BaseQty = issueQty
                        }
                    ]
                }
            ]
        };
    }

    private static Mock<IAccessRightService> Access(bool canViewCost)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        access.Setup(x => x.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.ViewCost, It.IsAny<CancellationToken>()))
            .ReturnsAsync(canViewCost);
        return access;
    }

    private async Task<long> SeedAsync(bool lotControl, string? location)
    {
        await using var db = await _factory.CreateDbContextAsync();
        // This focused read-layer fixture does not need a Product Definition source graph; the
        // released Work Order snapshot is deliberately the only production input under test.
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO", ICode = "RM001", IDesc = "Raw material", StdUom = "KG",
            StockControl = true, LotControl = lotControl, IsActive = true, RowVersion = [1]
        });
        db.IvWarehouses.Add(new IvWarehouse
        {
            CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "WH01", IsActive = true, RowVersion = [1]
        });
        var order = new ProductionWorkOrder
        {
            CompanyCode = "DEMO", BranchCode = "HQ", WorkOrderNo = "WO-1", SnapshotHash = new string('A', 64),
            ProductCode = "FG001", Status = ProductionWorkOrderStatuses.Released,
            PlannedStartDateTime = new DateTime(2026, 10, 1), PlannedCompletionDateTime = new DateTime(2026, 10, 2),
            DefinitionEffectiveDate = new DateTime(2026, 10, 1),
            SnapshotFormatVersion = ProductionSnapshotFormatVersions.Current, IsLegacySnapshot = false, RowVersion = [1]
        };
        var route = new ProductionWorkOrderRouteStep
        {
            WorkOrder = order, WorkCentreCode = "WC", StageSequence = 1, OutputItemCode = "FG001", RowVersion = [1]
        };
        var operation = new ProductionWorkOrderOperation
        {
            WorkOrder = order, RouteStep = route, OperationCode = "OP", ProcessType = "MANUAL",
            ProcessSequence = 1, PlannedOutputQty = 10m, PlannedOutputUom = "KG", RowVersion = [1]
        };
        var material = new ProductionWorkOrderMaterial
        {
            WorkOrder = order, WorkOrderOperation = operation, ComponentCode = "RM001", MfgType = "BUY",
            BomPath = "RM001", IssueMethod = PrMaterialIssueMethods.Manual,
            SupplySource = PrMaterialSupplySources.Purchased, RequiredQty = 10m, RequiredUom = "KG",
            RequiredBaseQty = 10m, BaseUom = "KG", ConversionFactorToBase = 1m,
            WarehouseCode = "WH01", LocationCode = location, RowVersion = [1]
        };
        db.ProductionWorkOrderMaterials.Add(material);
        await db.SaveChangesAsync();
        return material.Uid;
    }

    private static IvLot Lot(string lotNo, DateTime? expiry, bool active = true) => new()
    {
        CompanyCode = "DEMO", ICode = "RM001", LotNo = lotNo, ExpiryDate = expiry, IsActive = active
    };

    private static IvBalLoc Balance(
        int id, string lotNo, decimal qty, DateTime date, int? lotId, string location,
        decimal unitPrice = 0m, string warehouse = "WH01") => new()
    {
        Id = id, CompanyCode = "DEMO", BranchCode = "HQ", ICode = "RM001", WhCode = warehouse,
        LocCode = location, LotNo = lotNo, LotId = lotId, IStatus = IvItemStatuses.Active,
        StdQty = qty, StdUom = "KG", TransDate = date, UnitPrice = unitPrice,
        PriceEvidence = ProductionLedgerTestFixture.TestPriceEvidence, RowVersion = [1]
    };

    private static ProductionMaterialMovement Movement(
        ProductionWorkOrderMaterial material,
        int line,
        string type,
        decimal qty) => new()
    {
        CompanyCode = "DEMO",
        BranchCode = "HQ",
        WorkOrderId = material.WorkOrderId,
        WorkOrderMaterialId = material.Uid,
        WorkOrderOperationId = material.WorkOrderOperationId!.Value,
        MovementType = type,
        MovementDate = new DateTime(2026, 10, 1),
        ItemCode = material.ComponentCode,
        Qty = qty,
        Uom = "KG",
        BaseQty = qty,
        BaseUom = "KG",
        ConversionFactorToBase = 1m,
        WarehouseCode = "WH01",
        LocationCode = "BIN-A",
        LotNo = "",
        FromBalLocId = 20,
        ItemStatus = IvItemStatuses.Active,
        InventoryBatchId = 1,
        InventoryBatchNo = 1,
        InventoryBatchDetailId = line,
        InventoryTrxLineNo = (short)line,
        UnitCost = 0m,
        TotalCost = 0m,
        PostingLinkId = line,
        CreatedDate = new DateTime(2026, 10, 1),
        CreatedBy = "admin"
    };

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync();
    }

    private sealed class SqliteUnicodeLiteralInterceptor : DbCommandInterceptor
    {
        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            command.CommandText = command.CommandText.Replace("N'", "'", StringComparison.Ordinal);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            command.CommandText = command.CommandText.Replace("N'", "'", StringComparison.Ordinal);
            return ValueTask.FromResult(result);
        }
    }
}
