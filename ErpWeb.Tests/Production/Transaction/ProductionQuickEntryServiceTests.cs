using System.Data.Common;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Production;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using ErpWeb.Core.Settings;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Quality;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Tests.Inventory.Transaction;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;

namespace ErpWeb.Tests.Production.Transaction;

[Trait(TestCategories.Name, TestCategories.Production)]
public sealed class ProductionQuickEntryServiceTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly TestRunningNumberService _numbers = new();
    private DateTime _now = new(2026, 10, 15, 9, 0, 0);

    public ProductionQuickEntryServiceTests()
    {
        _connection.Open();
        _factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(new SqliteUnicodeLiteralInterceptor())
            .Options);

        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
        db.PrShifts.Add(new PrShift { CompCode = "DEMO", BranchCode = "HQ", ShiftCd = "DAY", ShiftDes = "Day Shift" });
        db.PrMachines.Add(new PrMachine { CompCode = "DEMO", BranchCode = "HQ", MachineCd = "MC1", ProcessCd = "OP10", MachineDes = "Machine 1", Active = true });
        db.PrOperators.Add(new PrOperator { CompanyCode = "DEMO", BranchCode = "HQ", Code = "OP1", Name = "Ahmad", Active = true });
        db.IvWarehouses.Add(new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "FGWH", WarehouseDesc = "FG Store", IsActive = true });
        db.IvLocations.Add(new IvLocation { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "FGWH", LocCode = "MAIN", LocDesc = "Main Bin", IsActive = true });
        db.IvStockMasters.Add(new IvStockMaster
        {
            CompanyCode = "DEMO",
            ICode = "FG-ITEM",
            IDesc = "Finished Cover",
            StdUom = "EA",
            IsActive = true,
            StockControl = true,
            LotControl = true,
            RowVersion = [1]
        });
        db.SaveChanges();
        ProductionLedgerTestFixture.SeedActiveEpochAsync(db).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Output_create_durable_intent_survives_hard_delete_and_blocks_payload_mismatch()
    {
        var graph = await SeedOutputGraphAsync("WO-DEL-1", finalFg: true);
        var outputs = CreateOutputService();
        var token = Guid.NewGuid().ToString("N");
        var req = new ProductionOutputQuickCreateRequest
        {
            Create = new ProductionOutputCreateRequest
            {
                WorkOrderOperationId = graph.OperationId,
                CreateRequestId = token,
                ProductionDate = _now,
                ShiftCode = "DAY",
                ActualMachineCode = "MC1",
                OperatorCode = "OP1",
                GoodQty = 10m,
                OutputLotNo = "LOT-A1",
            }
        };

        var created = await outputs.CreateWithDurableIntentAsync(req);
        Assert.True(created.Succeeded, created.Message);
        Assert.False(created.Data!.WasReplay);
        var originalId = created.Data.AuthoritativeDocumentId;
        var originalNo = created.Data.AuthoritativeDocumentNo;

        // Hard-delete the never-posted draft (wiping live UQ_PrProductionOutput_CreateRequest).
        var deleted = await outputs.DeleteAsync(originalId);
        Assert.True(deleted.Succeeded, deleted.Message);

        // Exact retry with the same CreateRequestId MUST NOT create a second document.
        var replay = await outputs.CreateWithDurableIntentAsync(req);
        Assert.True(replay.Succeeded, replay.Message);
        Assert.True(replay.Data!.WasReplay);
        Assert.True(replay.Data.WasDeletedAfterCommit);
        Assert.Null(replay.Data.CurrentDocument);
        Assert.Equal(originalId, replay.Data.AuthoritativeDocumentId);
        Assert.Equal(originalNo, replay.Data.AuthoritativeDocumentNo);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(0, await db.ProductionOutputs.CountAsync());
        Assert.Equal(1, await db.ProductionQuickEntryCreateIntents.CountAsync());

        // Same token with different payload is rejected with Concurrency.
        req.Create.GoodQty = 20m;
        var mismatch = await outputs.CreateWithDurableIntentAsync(req);
        Assert.False(mismatch.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, mismatch.ErrorCode);
    }

    [Fact]
    public async Task Output_material_only_update_advances_rowversion_and_guarded_post_rejects_stale_version_and_rollback_revision()
    {
        var graph = await SeedOutputGraphAsync("WO-GUARD-1", finalFg: true);
        var outputs = CreateOutputService();

        var created = await outputs.CreateWithDurableIntentAsync(new ProductionOutputQuickCreateRequest
        {
            Create = new ProductionOutputCreateRequest
            {
                WorkOrderOperationId = graph.OperationId,
                CreateRequestId = Guid.NewGuid().ToString("N"),
                ProductionDate = _now,
                GoodQty = 10m,
                OutputLotNo = "LOT-G1",
            }
        });
        Assert.True(created.Succeeded, created.Message);
        var doc = created.Data!.CurrentDocument!;
        var originalRv = doc.RowVersion.ToArray();
        var originalFingerprint = ProductionOutputService.ComputeConfirmedContentFingerprint(doc);

        // Material-only update with the EXACT same clock timestamp (_now unchanged).
        var edited = await outputs.UpdateAsync(new ProductionOutputUpdateRequest
        {
            OutputId = doc.Uid,
            RowVersion = originalRv,
            WorkOrderOperationId = graph.OperationId,
            CreateRequestId = doc.CreateRequestId,
            ProductionDate = doc.ProductionDate,
            GoodQty = doc.GoodQty,
            OutputLotNo = doc.OutputLotNo,
            Materials =
            [
                new ProductionOutputMaterialInput
                {
                    WorkOrderMaterialId = graph.MaterialId,
                    ConsumeQty = 11m,
                    VarianceReasonCode = ProductionMaterialVarianceReasonCodes.Yield,
                }
            ]
        });
        Assert.True(edited.Succeeded, edited.Message);
        Assert.False(originalRv.SequenceEqual(edited.Data!.RowVersion));

        // Guarded post with stale pre-edit RowVersion MUST fail atomically with Concurrency.
        var stalePost = await outputs.PostAsync(new ProductionOutputPostRequest(doc.Uid, originalRv, doc.DocumentRevision, originalFingerprint));
        Assert.False(stalePost.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, stalePost.ErrorCode);

        // Guarded post with fresh confirmed RowVersion succeeds.
        var freshFp = ProductionOutputService.ComputeConfirmedContentFingerprint(edited.Data);
        var posted = await outputs.PostAsync(new ProductionOutputPostRequest(doc.Uid, edited.Data.RowVersion, edited.Data.DocumentRevision, freshFp));
        Assert.True(posted.Succeeded, posted.Message);
        Assert.Equal(ProductionOutputStatuses.Posted, posted.Data!.Status);

        // Guarded post replay with exact matching content fingerprint reconciles cleanly.
        var reconciled = await outputs.PostAsync(new ProductionOutputPostRequest(doc.Uid, edited.Data.RowVersion, edited.Data.DocumentRevision, freshFp));
        Assert.True(reconciled.Succeeded, reconciled.Message);

        // Guarded post replay with mismatched content fingerprint is rejected.
        var mismatchedPost = await outputs.PostAsync(new ProductionOutputPostRequest(doc.Uid, edited.Data.RowVersion, edited.Data.DocumentRevision, originalFingerprint));
        Assert.False(mismatchedPost.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, mismatchedPost.ErrorCode);

        // Rollback advances DocumentRevision to 2; stale guarded post for revision 1 MUST fail.
        var rolledBack = await outputs.RollbackAsync(new ProductionOutputRollbackRequest
        {
            OutputId = doc.Uid,
            PostingRequestId = Guid.NewGuid().ToString("N"),
            Reason = "Test rollback"
        });
        Assert.True(rolledBack.Succeeded, rolledBack.Message);
        Assert.Equal(2, rolledBack.Data!.DocumentRevision);

        var repostStaleRev = await outputs.PostAsync(new ProductionOutputPostRequest(doc.Uid, edited.Data.RowVersion, 1, freshFp));
        Assert.False(repostStaleRev.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, repostStaleRev.ErrorCode);
    }

    [Fact]
    public async Task Daily_batch_save_and_post_supports_partial_success_blank_skip_dependency_stop_and_prepare_fg()
    {
        var g1 = await SeedOutputGraphAsync("WO-B1", finalFg: true, plannedQty: 50m);
        var g2 = await SeedOutputGraphAsync("WO-B2", finalFg: true, plannedQty: 50m);
        var sut = CreateQuickEntryService();

        var batch = await sut.ExecuteDailyOutputBatchAsync(new QuickEntryDailyBatchRequest
        {
            RequestedMode = ProductionQuickEntryModes.SaveAndPost,
            SessionEffectiveDate = _now,
            ShiftCode = "DAY",
            Rows =
            [
                // Valid row -> POSTED
                new QuickEntryDailyRowCommand
                {
                    WorkOrderOperationId = g1.OperationId,
                    ProductionDate = _now,
                    ShiftCode = "DAY",
                    ActualMachineCode = "MC1",
                    OperatorCode = "OP1",
                    GoodQty = 15m,
                    OutputLotNo = "LOT-B1",
                },
                // Blank untouched row -> ignored (no document created)
                new QuickEntryDailyRowCommand
                {
                    WorkOrderOperationId = g2.OperationId,
                    ProductionDate = _now,
                    GoodQty = 0m,
                },
                // Invalid over-remaining Good row on WO-B2 -> saved draft or post-blocked, independent WO-B1 stays posted!
                new QuickEntryDailyRowCommand
                {
                    WorkOrderOperationId = g2.OperationId,
                    ProductionDate = _now,
                    GoodQty = 999m,
                    OutputLotNo = "LOT-B2-OVER",
                }
            ]
        });

        Assert.True(batch.Succeeded, batch.Message);
        Assert.Equal(ProductionQuickEntryBatchStatuses.Partial, batch.Data!.Status);
        Assert.Equal(2, batch.Data.TotalActions); // Blank row excluded
        Assert.Equal(1, batch.Data.PostedCount);
        Assert.Equal(1, batch.Data.BlockedCount);
        Assert.Contains(g1.OrderId, batch.Data.PostedFinalFgWorkOrderIds);

        // Prepare FG shortcut queries real eligible sources without copying GoodQty or exposing cost.
        var preparedFg = await sut.PrepareFgSourcesForWorkOrdersAsync(batch.Data.PostedFinalFgWorkOrderIds);
        Assert.True(preparedFg.Succeeded, preparedFg.Message);
        Assert.Equal("Available final production lots for these WOs", preparedFg.Data!.HeadingLabel);
        var source = Assert.Single(preparedFg.Data.Sources);
        Assert.Equal(g1.OrderId, source.WorkOrderId);
        Assert.Equal(15m, source.AvailableQty);
        Assert.Equal("Source ready — verify receipt", source.ReadinessStatusLabel);
    }

    [Fact]
    public async Task Fg_quick_receipt_groups_by_wo_chunks_over_200_lines_enforces_handover_and_survives_hard_delete()
    {
        var g1 = await SeedOutputGraphAsync("WO-FG-1", finalFg: true, plannedQty: 500m);
        var g2 = await SeedOutputGraphAsync("WO-FG-2", finalFg: true, plannedQty: 500m);
        var sut = CreateQuickEntryService();

        // Post daily outputs to create verified FG staging lots.
        var daily = await sut.ExecuteDailyOutputBatchAsync(new QuickEntryDailyBatchRequest
        {
            RequestedMode = ProductionQuickEntryModes.SaveAndPost,
            SessionEffectiveDate = _now,
            Rows =
            [
                new QuickEntryDailyRowCommand { WorkOrderOperationId = g1.OperationId, ProductionDate = _now, GoodQty = 300m, OutputLotNo = "FG-LOT-1" },
                new QuickEntryDailyRowCommand { WorkOrderOperationId = g2.OperationId, ProductionDate = _now, GoodQty = 100m, OutputLotNo = "FG-LOT-2" },
            ]
        });
        Assert.True(daily.Succeeded, daily.Message);
        Assert.Equal(2, daily.Data!.PostedCount);

        var prep = await sut.PrepareFgSourcesForWorkOrdersAsync([g1.OrderId, g2.OrderId]);
        var lot1 = prep.Data!.Sources.Single(x => x.WorkOrderId == g1.OrderId);
        var lot2 = prep.Data.Sources.Single(x => x.WorkOrderId == g2.OrderId);

        // Posting without explicit OperatorConfirmedPhysicalHandover MUST be rejected.
        var unconfirmed = await sut.ExecuteFgReceiptBatchAsync(new QuickEntryFgBatchRequest
        {
            RequestedMode = ProductionQuickEntryModes.SaveAndPost,
            EffectiveDate = _now.AddMinutes(5),
            OperatorConfirmedPhysicalHandover = false,
            Lines =
            [
                new QuickEntryFgLineCommand { ProductionBalLotId = lot1.ProductionBalLotId, Quantity = 10m, Warehouse = "FGWH", Location = "MAIN" }
            ]
        });
        Assert.False(unconfirmed.Succeeded);
        Assert.Contains("physical handover", unconfirmed.Message, StringComparison.OrdinalIgnoreCase);

        // 205 lines for WO-FG-1 (1 qty each) + 1 line for WO-FG-2 => 3 separate single-WO receipts (200 + 5 + 1).
        var lines = Enumerable.Range(0, 205)
            .Select(_ => new QuickEntryFgLineCommand
            {
                ProductionBalLotId = lot1.ProductionBalLotId,
                Quantity = 1m,
                Warehouse = "FGWH",
                Location = "MAIN",
                LotNo = "FG-LOT-1"
            })
            .Concat(
            [
                new QuickEntryFgLineCommand
                {
                    ProductionBalLotId = lot2.ProductionBalLotId,
                    Quantity = 25m,
                    Warehouse = "FGWH",
                    Location = "MAIN",
                    LotNo = "FG-LOT-2"
                }
            ])
            .ToList();

        var fgBatch = await sut.ExecuteFgReceiptBatchAsync(new QuickEntryFgBatchRequest
        {
            RequestedMode = ProductionQuickEntryModes.SaveAndPost,
            EffectiveDate = _now.AddMinutes(10),
            OperatorConfirmedPhysicalHandover = true,
            Lines = lines
        });
        Assert.True(fgBatch.Succeeded, fgBatch.Message);
        Assert.Equal(3, fgBatch.Data!.TotalActions);
        var fgDiag = string.Join(" | ", fgBatch.Data.Actions.Select(a => $"{a.Status}:{a.LastError}"));
        Assert.True(fgBatch.Data.PostedCount == 3, $"Expected 3 posted FG receipts, got {fgBatch.Data.PostedCount}. Actions: {fgDiag}");
        Assert.Equal(0, fgBatch.Data.Actions[0].ChunkIndex);
        Assert.Equal(1, fgBatch.Data.Actions[1].ChunkIndex);

        // Tokenized FG create tombstone survives hard-delete and rejects mismatch.
        var fgSvc = CreateFgService();
        var token = Guid.NewGuid();
        var saveReq = new FinishedGoodReceiptSaveRequest
        {
            Id = 0,
            WorkOrderId = g2.OrderId,
            EffectiveDate = _now.AddMinutes(20),
            CreateRequestId = token,
            Lines =
            [
                new FinishedGoodReceiptLineInput { ProductionBalLotId = lot2.ProductionBalLotId, Quantity = 10m, Warehouse = "FGWH", Location = "MAIN", LotNo = "FG-LOT-2" }
            ]
        };
        var firstSave = await fgSvc.SaveWithDurableIntentAsync(saveReq);
        Assert.True(firstSave.Succeeded, firstSave.Message);
        var receiptId = firstSave.Data!.AuthoritativeDocumentId;
        var deleted = await fgSvc.DeleteAsync(receiptId, firstSave.Data.OriginalRowVersion);
        Assert.True(deleted.Succeeded, deleted.Message);

        var replayAfterDelete = await fgSvc.SaveWithDurableIntentAsync(saveReq);
        Assert.True(replayAfterDelete.Succeeded, replayAfterDelete.Message);
        Assert.True(replayAfterDelete.Data!.WasReplay);
        Assert.True(replayAfterDelete.Data.WasDeletedAfterCommit);
        Assert.Null(replayAfterDelete.Data.CurrentDocument);

        saveReq.Lines[0].Quantity = 12m;
        var mismatch = await fgSvc.SaveWithDurableIntentAsync(saveReq);
        Assert.False(mismatch.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, mismatch.ErrorCode);
    }

    [Fact]
    public async Task Feature_flag_permissions_working_draft_duplicate_warnings_and_qa_frozen_gate_are_enforced()
    {
        var graph = await SeedOutputGraphAsync("WO-SEC-1", finalFg: true);

        // 1. Feature flag OFF blocks execution.
        var disabled = CreateQuickEntryService(featureEnabled: false);
        var blockedRes = await disabled.ExecuteDailyOutputBatchAsync(new QuickEntryDailyBatchRequest
        {
            RequestedMode = ProductionQuickEntryModes.SaveOnly,
            SessionEffectiveDate = _now,
            Rows = [new QuickEntryDailyRowCommand { WorkOrderOperationId = graph.OperationId, ProductionDate = _now, GoodQty = 5m }]
        });
        Assert.False(blockedRes.Succeeded);
        Assert.Contains("not enabled", blockedRes.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Add without Post denies SaveAndPost server-side.
        var addOnly = CreateQuickEntryService(allowDailyPost: false);
        var postDenied = await addOnly.ExecuteDailyOutputBatchAsync(new QuickEntryDailyBatchRequest
        {
            RequestedMode = ProductionQuickEntryModes.SaveAndPost,
            SessionEffectiveDate = _now,
            Rows = [new QuickEntryDailyRowCommand { WorkOrderOperationId = graph.OperationId, ProductionDate = _now, GoodQty = 5m }]
        });
        Assert.False(postDenied.Succeeded);
        Assert.Equal(IvMasterErrorCode.AccessDenied, postDenied.ErrorCode);

        // 3. Working draft save -> load -> abandon works separately from dispatched intents.
        var sut = CreateQuickEntryService();
        var savedDraft = await sut.SaveWorkingDraftAsync(ProductionQuickEntryDocumentKinds.DailyOutput, "[{\"wo\":\"WO-SEC-1\"}]");
        Assert.True(savedDraft.Succeeded, savedDraft.Message);
        var loadedDraft = await sut.GetWorkingDraftAsync(ProductionQuickEntryDocumentKinds.DailyOutput);
        Assert.Equal("[{\"wo\":\"WO-SEC-1\"}]", loadedDraft.Data!.PayloadJson);
        Assert.True((await sut.AbandonWorkingDraftAsync(ProductionQuickEntryDocumentKinds.DailyOutput)).Succeeded);
        Assert.Null((await sut.GetWorkingDraftAsync(ProductionQuickEntryDocumentKinds.DailyOutput)).Data);

        // 4. Duplicate warning detects standard Daily Production NEW draft.
        var stdDraft = await CreateOutputService().CreateAsync(new ProductionOutputCreateRequest
        {
            WorkOrderOperationId = graph.OperationId,
            CreateRequestId = Guid.NewGuid().ToString("N"),
            ProductionDate = _now,
            GoodQty = 4m,
            OutputLotNo = "STD-LOT",
        });
        Assert.True(stdDraft.Succeeded, stdDraft.Message);
        var warnings = await sut.CheckDailyDuplicateWarningsAsync(
            [new QuickEntryDailyDuplicateCheckRow(Guid.NewGuid(), graph.OperationId, _now)]);
        Assert.True(warnings.Succeeded);
        Assert.Contains(warnings.Data!, w => w.ExistingOutputId == stdDraft.Data!.Uid);

        // 5. Frozen published QA policy surfaces in capabilities (record-only, no bypass).
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.QaPolicies.Add(new QaPolicy
            {
                CompanyCode = "DEMO",
                Version = 1,
                IsPublished = true,
                NonGoodEnabled = true,
                FinalFgInspectionEnabled = true,
                CreatedDate = _now,
                CreatedBy = "ADMIN",
                RowVersion = [1]
            });
            await db.SaveChangesAsync();
        }
        var caps = await sut.GetCapabilitiesAsync();
        Assert.True(caps.Succeeded);
        Assert.True(caps.Data!.DailyQaGateBlocked);
        Assert.True(caps.Data.FgQaGateBlocked);
        Assert.Equal(QaReadinessMessages.QuickEntryDailyRequiresStandard, caps.Data.DailyQaGateMessage);
        Assert.Equal(QaReadinessMessages.QuickEntryFgRequiresStandard, caps.Data.FgQaGateMessage);
    }

    [Fact]
    public async Task Quick_entry_and_standard_entry_produce_identical_quantities_materials_wip_and_valuation()
    {
        var stdGraph = await SeedOutputGraphAsync("WO-EQ-STD", finalFg: true, plannedQty: 100m);
        var qeGraph = await SeedOutputGraphAsync("WO-EQ-QE", finalFg: true, plannedQty: 100m);

        var stdSvc = CreateOutputService();
        var stdCreate = await stdSvc.CreateAsync(new ProductionOutputCreateRequest
        {
            WorkOrderOperationId = stdGraph.OperationId,
            CreateRequestId = Guid.NewGuid().ToString("N"),
            ProductionDate = _now,
            ShiftCode = "DAY",
            ActualMachineCode = "MC1",
            OperatorCode = "OP1",
            GoodQty = 25m,
            ScrapQty = 2m,
            OutputLotNo = "EQ-LOT",
        });
        Assert.True(stdCreate.Succeeded, stdCreate.Message);
        var stdPost = await stdSvc.PostAsync(stdCreate.Data!.Uid);
        Assert.True(stdPost.Succeeded, stdPost.Message);

        var qeSvc = CreateQuickEntryService();
        var qeBatch = await qeSvc.ExecuteDailyOutputBatchAsync(new QuickEntryDailyBatchRequest
        {
            RequestedMode = ProductionQuickEntryModes.SaveAndPost,
            SessionEffectiveDate = _now,
            ShiftCode = "DAY",
            Rows =
            [
                new QuickEntryDailyRowCommand
                {
                    WorkOrderOperationId = qeGraph.OperationId,
                    ProductionDate = _now,
                    ShiftCode = "DAY",
                    ActualMachineCode = "MC1",
                    OperatorCode = "OP1",
                    GoodQty = 25m,
                    ScrapQty = 2m,
                    OutputLotNo = "EQ-LOT",
                }
            ]
        });
        Assert.True(qeBatch.Succeeded, qeBatch.Message);
        var qeAction = Assert.Single(qeBatch.Data!.Actions);
        Assert.Equal(ProductionQuickEntryActionStatuses.Posted, qeAction.Status);

        await using var db = await _factory.CreateDbContextAsync();
        var stdOrder = await db.ProductionWorkOrders.AsNoTracking().SingleAsync(x => x.Uid == stdGraph.OrderId);
        var qeOrder = await db.ProductionWorkOrders.AsNoTracking().SingleAsync(x => x.Uid == qeGraph.OrderId);
        Assert.Equal(stdOrder.GoodQty, qeOrder.GoodQty);
        Assert.Equal(stdOrder.ScrapQty, qeOrder.ScrapQty);
        Assert.Equal(stdOrder.RemainingQty, qeOrder.RemainingQty);

        var stdPool = await db.ProductionBalLots.AsNoTracking()
            .SingleAsync(x => x.WorkOrderId == stdGraph.OrderId && x.BalanceStage == "FG_STAGING");
        var qePool = await db.ProductionBalLots.AsNoTracking()
            .SingleAsync(x => x.WorkOrderId == qeGraph.OrderId && x.BalanceStage == "FG_STAGING");
        Assert.Equal(stdPool.Qty, qePool.Qty);
        Assert.Equal(stdPool.BaseQty, qePool.BaseQty);
        Assert.Equal(stdPool.TotalCost, qePool.TotalCost);
        Assert.Equal(stdPool.AverageUnitCost, qePool.AverageUnitCost);

        var stdMat = await db.ProductionOutputMaterials.AsNoTracking()
            .Where(x => x.ProductionOutputId == stdCreate.Data.Uid).SingleAsync();
        var qeMat = await db.ProductionOutputMaterials.AsNoTracking()
            .Where(x => x.ProductionOutputId == qeAction.AuthoritativeDocumentId!.Value).SingleAsync();
        Assert.Equal(stdMat.StandardQty, qeMat.StandardQty);
        Assert.Equal(stdMat.ConsumeQty, qeMat.ConsumeQty);
        Assert.Equal(stdMat.VarianceQty, qeMat.VarianceQty);
    }

    [Fact]
    public async Task Actual_machine_can_change_after_issue_without_moving_capacity_or_recosting_output()
    {
        var graph = await SeedOutputGraphAsync("WO-ACTUAL-MACHINE", finalFg: true, seedMaterialPool: false);
        await using var db = await _factory.CreateDbContextAsync();
        var order = await db.ProductionWorkOrders.Include(x => x.Materials)
            .Include(x => x.RouteSteps).ThenInclude(x => x.Operations).ThenInclude(x => x.Machines)
            .SingleAsync(x => x.Uid == graph.OrderId);
        order.SnapshotHashVersion = ProductionSnapshotHashVersions.Current;
        order.SnapshotFormatVersion = ProductionSnapshotFormatVersions.Current;
        order.IsLegacySnapshot = false;
        var material = await db.ProductionWorkOrderMaterials.SingleAsync(x => x.Uid == graph.MaterialId);
        material.WarehouseCode = "FGWH";
        var plannedMachine = await db.ProductionWorkOrderMachines.SingleAsync(x => x.OperationId == graph.OperationId);
        plannedMachine.MachineRatePerHour = 120m;
        plannedMachine.CostPerOutputUnit = 2m;
        plannedMachine.PlannedCostAmount = 200m;
        order.SnapshotHash = WorkOrderSnapshotHasher.ComputeSnapshotHash(order);
        var actualB = new PrMachine { CompCode = "DEMO", MachineCd = "MC-B", ProcessCd = "OP10", Active = true, HourlyCost = 900m };
        db.PrMachines.AddRange(actualB, new PrMachine
        {
            CompCode = "DEMO", MachineCd = "MC-B", ProcessCd = "OTHER", Active = false
        });
        db.ProductionMachineScheduleAllocations.Add(new()
        {
            CompanyCode = "DEMO", BranchCode = "HQ", MachineCode = "MC1", WorkOrderId = graph.OrderId,
            WorkOrderOperationId = graph.OperationId, WorkOrderMachineId = plannedMachine.Uid,
            StartDateTime = _now, EndDateTime = _now.AddHours(1), FragmentNo = 1, CreatedBy = "TEST"
        });
        db.IvStockMasters.Add(new() { CompanyCode = "DEMO", ICode = "RM-01", StdUom = "EA", IsActive = true, StockControl = true });
        var stock = new IvBalLoc
        {
            CompanyCode = "DEMO", BranchCode = "HQ", ICode = "RM-01", WhCode = "FGWH", LocCode = "MAIN",
            IStatus = IvItemStatuses.Active, StdQty = 100m, StdUom = "EA", UnitPrice = 2m,
            PriceEvidence = ProductionLedgerTestFixture.TestPriceEvidence, TransDate = _now.AddDays(-1)
        };
        db.IvBalLocs.Add(stock);
        await db.SaveChangesAsync();
        await InventoryLedgerTestFixture.SeedCostStateAsync(db, "RM-01", 100m, 2m);
        var initialAllocation = await db.ProductionMachineScheduleAllocations.AsNoTracking().SingleAsync();

        var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "MAIN");
        var clock = new FixedCurrentDateService(_now.Date, _now);
        var issueAccess = ProductionLedgerTestFixture.Allow(MenuCodes.PlanningMaterialIssue);
        var issueService = new ProductionMaterialIssueService(_factory, tenant, issueAccess, clock,
            new ProductionMaterialAllocationService(_factory, tenant, issueAccess, clock), _numbers,
            new IvStockPostingRepository(), ProductionLedgerTestFixture.CreateInventoryPosting(_factory));
        var issue = await issueService.CreateAsync(new ProductionMaterialIssueSaveRequest
        {
            WorkOrderNo = order.WorkOrderNo, WorkOrderOperationId = graph.OperationId,
            SnapshotRevision = order.SnapshotRevision, SnapshotHash = order.SnapshotHash,
            ProductionQtyThisIssue = 100m, TrxDateTime = _now.AddMinutes(-30), RefNo = "AUTO",
            Lines = [new() { WorkOrderMaterialId = graph.MaterialId, IssueQty = 100m,
                Allocations = [new() { FromBalLocId = stock.Id, BaseQty = 100m }] }]
        });
        Assert.True(issue.Succeeded, issue.Message);
        var issued = await issueService.PostAsync([issue.Data!.BatchNo]);
        Assert.True(Assert.Single(issued.Data!.Batches).Succeeded, Assert.Single(issued.Data.Batches).Message);
        var started = await db.ProductionWorkOrders.AsNoTracking().SingleAsync();
        Assert.Equal((ProductionWorkOrderStatuses.InProgress, 0m), (started.Status, started.GoodQty));
        Assert.Equal(0m, (await db.IvBalLocs.AsNoTracking().Where(x => x.Id == stock.Id).ToListAsync()).Sum(x => x.StdQty));

        var outputs = CreateOutputService();
        var first = await outputs.CreateAsync(new()
        {
            WorkOrderOperationId = graph.OperationId, ProductionDate = _now.AddMinutes(-15),
            CreateRequestId = Guid.NewGuid().ToString("N"), ActualMachineCode = "MC1", GoodQty = 30m
        });
        Assert.True(first.Succeeded, first.Message);
        var firstPosted = await outputs.PostAsync(first.Data!.Uid);
        Assert.True(firstPosted.Succeeded, firstPosted.Message);

        var quickEntry = CreateQuickEntryService();
        Task<IvMasterOperationResult<QuickEntryBatchResult>> RunQuickEntryAsync(string mode, ProductionOutputDetail? draft = null) =>
            quickEntry.ExecuteDailyOutputBatchAsync(new QuickEntryDailyBatchRequest
            {
                RequestedMode = mode, SessionEffectiveDate = _now,
                Rows = [new() { WorkOrderOperationId = graph.OperationId, ProductionDate = _now, GoodQty = 70m,
                    ActualMachineCode = "MC-B", ExistingOutputId = draft?.Uid, ExpectedRowVersion = draft?.RowVersion,
                    ExpectedDocumentRevision = draft?.DocumentRevision }]
            });

        var saved = await RunQuickEntryAsync(ProductionQuickEntryModes.SaveOnly);
        Assert.True(saved.Succeeded, saved.Message);
        var action = Assert.Single(saved.Data!.Actions);
        Assert.Equal(ProductionQuickEntryActionStatuses.DraftSaved, action.Status);
        Assert.Equal(("MC1", "MC-B", "MC-B"), (action.PlannedMachineCode, action.ActualMachineCode, action.SavedActualMachineCode));
        var draft = (await outputs.GetAsync(action.AuthoritativeDocumentId!.Value)).Data!;
        var guarded = new ProductionOutputPostRequest(draft.Uid, draft.RowVersion, draft.DocumentRevision,
            ProductionOutputService.ComputeConfirmedContentFingerprint(draft));

        actualB.Active = false;
        await db.SaveChangesAsync();
        var blocked = await RunQuickEntryAsync(ProductionQuickEntryModes.PostOnly, draft);
        Assert.True(blocked.Succeeded, blocked.Message);
        Assert.Contains("inactive", Assert.Single(blocked.Data!.Actions).LastError, StringComparison.OrdinalIgnoreCase);
        var unchangedDraft = (await outputs.GetAsync(draft.Uid)).Data!;
        Assert.Equal(ProductionOutputStatuses.New, unchangedDraft.Status);
        Assert.Equal(draft.RowVersion, unchangedDraft.RowVersion);
        Assert.Null(unchangedDraft.PostingId);
        Assert.Equal(30m, (await db.ProductionWorkOrders.AsNoTracking().SingleAsync()).GoodQty);

        actualB.Active = true;
        await db.SaveChangesAsync();
        var posted = await RunQuickEntryAsync(ProductionQuickEntryModes.PostOnly, draft);
        Assert.True(posted.Succeeded, posted.Message);
        var postedAction = Assert.Single(posted.Data!.Actions);
        Assert.Equal(ProductionQuickEntryActionStatuses.Posted, postedAction.Status);
        Assert.Equal("MC-B", postedAction.ActualMachineCode);
        var history = await quickEntry.GetBatchAsync(posted.Data.BatchId);
        Assert.True(history.Succeeded, history.Message);
        Assert.Equal("MC-B", Assert.Single(history.Data!.Actions).ActualMachineCode);

        var costs = await db.ProductionConversionCostFacts.AsNoTracking().Where(x => x.WorkOrderMachineId != null)
            .OrderBy(x => x.BasisQty).ToListAsync();
        Assert.Equal(new[] { 60m, 140m }, costs.Select(x => x.CostAmount));
        Assert.All(costs, x => Assert.Equal(plannedMachine.Uid, x.WorkOrderMachineId));
        var completed = await db.ProductionWorkOrders.AsNoTracking().SingleAsync();
        Assert.Equal((100m, started.SnapshotRevision, started.SnapshotHash),
            (completed.GoodQty, completed.SnapshotRevision, completed.SnapshotHash));
        var produced = await db.ProductionBalLots.AsNoTracking()
            .Where(x => x.WorkOrderId == graph.OrderId && x.BalanceStage == "FG_STAGING").ToListAsync();
        Assert.Equal((100m, 400m), (produced.Sum(x => x.BaseQty), produced.Sum(x => x.TotalCost)));
        var capacity = await db.ProductionMachineScheduleAllocations.AsNoTracking().SingleAsync();
        Assert.Equal((initialAllocation.Uid, "MC1", initialAllocation.StartDateTime, initialAllocation.EndDateTime),
            (capacity.Uid, capacity.MachineCode, capacity.StartDateTime, capacity.EndDateTime));
        Assert.Equal(new[] { "MC1", "MC-B" }, await db.ProductionOutputs.AsNoTracking().OrderBy(x => x.Uid)
            .Select(x => x.ActualMachineCode).ToArrayAsync());

        actualB.Active = false;
        await db.SaveChangesAsync();
        var replay = await outputs.PostAsync(guarded);
        Assert.True(replay.Succeeded, replay.Message);
        Assert.True((await outputs.PostAsync(draft.Uid)).Succeeded);
        var rollback = await outputs.RollbackAsync(new()
        {
            OutputId = draft.Uid, PostingRequestId = Guid.NewGuid().ToString("N"), Reason = "Correct recorded run"
        });
        Assert.True(rollback.Succeeded, rollback.Message);
        Assert.Equal("MC-B", rollback.Data!.ActualMachineCode);
        Assert.Equal(30m, (await db.ProductionWorkOrders.AsNoTracking().SingleAsync()).GoodQty);
        Assert.Equal(initialAllocation.Uid, await db.ProductionMachineScheduleAllocations.Select(x => x.Uid).SingleAsync());
    }

    [Fact]
    public async Task DailyOutput_SaveOnly_Then_PostOnly_InSeparateBatch_SucceedsWithoutCreateTokenCollision()
    {
        var (woId, opId, _) = await SeedOutputGraphAsync("WO-POST-SEP", finalFg: true);
        var svc = CreateQuickEntryService();

        var clientKey = Guid.NewGuid();
        var createToken = Guid.NewGuid();

        var saveRes = await svc.ExecuteDailyOutputBatchAsync(new QuickEntryDailyBatchRequest
        {
            RequestedMode = ProductionQuickEntryModes.SaveOnly,
            SessionEffectiveDate = _now,
            Rows =
            [
                new QuickEntryDailyRowCommand
                {
                    ClientRowKey = clientKey,
                    CreateRequestId = createToken,
                    WorkOrderId = woId,
                    WorkOrderNo = "WO-POST-SEP",
                    WorkOrderOperationId = opId,
                    OperationCode = "OP10",
                    WorkCentreCode = "WC01",
                    StageSequence = 10,
                    ProcessSequence = 10,
                    ProductionDate = _now,
                    GoodQty = 5m,
                    OutputLotNo = "LOT-SEP-1",
                    UseStandardMaterials = true,
                }
            ]
        });

        Assert.True(saveRes.Succeeded, saveRes.Message);
        var savedAction = Assert.Single(saveRes.Data!.Actions);
        Assert.Equal(ProductionQuickEntryActionStatuses.DraftSaved, savedAction.Status);
        Assert.NotNull(savedAction.AuthoritativeDocumentId);
        Assert.NotNull(savedAction.CurrentRowVersion);

        // Follow-up PostOnly batch on the same UI row (reusing the same client CreateRequestId) must not collide.
        var postRes = await svc.ExecuteDailyOutputBatchAsync(new QuickEntryDailyBatchRequest
        {
            RequestedMode = ProductionQuickEntryModes.PostOnly,
            SessionEffectiveDate = _now,
            Rows =
            [
                new QuickEntryDailyRowCommand
                {
                    ClientRowKey = clientKey,
                    CreateRequestId = createToken,
                    WorkOrderId = woId,
                    WorkOrderNo = "WO-POST-SEP",
                    WorkOrderOperationId = opId,
                    OperationCode = "OP10",
                    WorkCentreCode = "WC01",
                    StageSequence = 10,
                    ProcessSequence = 10,
                    ProductionDate = _now,
                    GoodQty = 5m,
                    OutputLotNo = "LOT-SEP-1",
                    UseStandardMaterials = true,
                    ExistingOutputId = savedAction.AuthoritativeDocumentId,
                    ExpectedDocumentRevision = savedAction.CurrentDocumentRevision,
                    ExpectedRowVersion = savedAction.CurrentRowVersion,
                    EditedAfterSave = false,
                }
            ]
        });

        Assert.True(postRes.Succeeded, postRes.Message);
        Assert.Equal(1, postRes.Data!.PostedCount);
        Assert.Contains(woId, postRes.Data.PostedFinalFgWorkOrderIds);
        var postedAction = Assert.Single(postRes.Data.Actions);
        Assert.Equal(ProductionQuickEntryActionStatuses.Posted, postedAction.Status);
        Assert.Equal(savedAction.AuthoritativeDocumentNo, postedAction.AuthoritativeDocumentNo);
    }

    [Fact]
    public async Task DailyOutput_ResubmittingAlreadyTrackedCreateRequestId_FailsClosedWithActionableMessage()
    {
        var (woId, opId, _) = await SeedOutputGraphAsync("WO-DUP-TOK", finalFg: true);
        var svc = CreateQuickEntryService();

        var createToken = Guid.NewGuid();
        var firstRes = await svc.ExecuteDailyOutputBatchAsync(new QuickEntryDailyBatchRequest
        {
            RequestedMode = ProductionQuickEntryModes.SaveOnly,
            SessionEffectiveDate = _now,
            Rows =
            [
                new QuickEntryDailyRowCommand
                {
                    ClientRowKey = Guid.NewGuid(),
                    CreateRequestId = createToken,
                    WorkOrderId = woId,
                    WorkOrderNo = "WO-DUP-TOK",
                    WorkOrderOperationId = opId,
                    OperationCode = "OP10",
                    WorkCentreCode = "WC01",
                    StageSequence = 10,
                    ProcessSequence = 10,
                    ProductionDate = _now,
                    GoodQty = 3m,
                    OutputLotNo = "LOT-DUP-1",
                    UseStandardMaterials = true,
                }
            ]
        });
        Assert.True(firstRes.Succeeded, firstRes.Message);

        // Resubmitting a restored draft row with the same CreateRequestId (without ExistingOutputId)
        // must fail closed cleanly with an actionable message instead of throwing DbUpdateException.
        var duplicateRes = await svc.ExecuteDailyOutputBatchAsync(new QuickEntryDailyBatchRequest
        {
            RequestedMode = ProductionQuickEntryModes.SaveOnly,
            SessionEffectiveDate = _now,
            Rows =
            [
                new QuickEntryDailyRowCommand
                {
                    ClientRowKey = Guid.NewGuid(),
                    CreateRequestId = createToken,
                    WorkOrderId = woId,
                    WorkOrderNo = "WO-DUP-TOK",
                    WorkOrderOperationId = opId,
                    OperationCode = "OP10",
                    WorkCentreCode = "WC01",
                    StageSequence = 10,
                    ProcessSequence = 10,
                    ProductionDate = _now,
                    GoodQty = 3m,
                    OutputLotNo = "LOT-DUP-1",
                    UseStandardMaterials = true,
                }
            ]
        });

        Assert.False(duplicateRes.Succeeded);
        Assert.Contains($"Batch #{firstRes.Data!.BatchId}", duplicateRes.Message, StringComparison.OrdinalIgnoreCase);
    }

    private ProductionOutputService CreateOutputService(bool allowPost = true)
    {
        var access = BuildAccess(allowDailyPost: allowPost);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var clock = new Mock<ICurrentDateService>();
        clock.SetupGet(x => x.Now).Returns(() => _now);
        clock.SetupGet(x => x.Today).Returns(() => _now.Date);
        var coordinator = new StockPostingCoordinator(_factory, tenant, new BranchStockTransactionLock(), new StockPeriodGuard(), new NoActiveStockFreezeGuard());
        return new ProductionOutputService(
            _factory, tenant, access.Object, clock.Object, _numbers, coordinator,
            qaNonGood: new QaNonGoodAuthorizationService());
    }

    private ProductionFinishedGoodReceiptService CreateFgService(bool allowPost = true)
    {
        var access = BuildAccess(allowFgPost: allowPost);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var clock = new Mock<ICurrentDateService>();
        clock.SetupGet(x => x.Now).Returns(() => _now);
        clock.SetupGet(x => x.Today).Returns(() => _now.Date);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(
            _factory, tenant, branchLock, new StockPeriodGuard(), new NoActiveStockFreezeGuard(),
            new InventoryValuationService());
        var stockRepo = new IvStockPostingRepository();
        var prodWriter = new ProductionStockWriter(new StockMovementRegistry());
        var historyWriter = new IvInventoryHistoryWriter();
        return new ProductionFinishedGoodReceiptService(
            _factory, tenant, access.Object, clock.Object, _numbers, branchLock, coordinator,
            stockRepo, prodWriter, historyWriter, qaFg: new QaFgAuthorizationService());
    }

    private ProductionQuickEntryService CreateQuickEntryService(
        bool featureEnabled = true,
        bool allowDailyPost = true,
        bool allowFgPost = true)
    {
        var access = BuildAccess(allowDailyPost: allowDailyPost, allowFgPost: allowFgPost);
        var tenant = InventoryTenantTestHelper.CreateTenantContext();
        var clock = new Mock<ICurrentDateService>();
        clock.SetupGet(x => x.Now).Returns(() => _now);
        clock.SetupGet(x => x.Today).Returns(() => _now.Date);
        var settings = new Mock<IAppSettingService>();
        settings.Setup(x => x.GetFlagAsync(AppSettingModules.Production, AppSettingCatalogue.ProductionKeys.ProductionQuickEntryEnabled, It.IsAny<CancellationToken>()))
            .ReturnsAsync(featureEnabled);

        return new ProductionQuickEntryService(
            _factory,
            tenant,
            access.Object,
            clock.Object,
            CreateOutputService(allowDailyPost),
            CreateFgService(allowFgPost),
            settings.Object);
    }

    private static Mock<IAccessRightService> BuildAccess(bool allowDailyPost = true, bool allowFgPost = true)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string menu, string perm, CancellationToken _) =>
            {
                if (menu == MenuCodes.PlanningDailyProduction && perm == PermissionCodes.Post)
                    return allowDailyPost;
                if (menu == MenuCodes.PlanningFinishedGoodReceipt && perm == PermissionCodes.Post)
                    return allowFgPost;
                return true;
            });
        return access;
    }

    private async Task<(long OrderId, long OperationId, long MaterialId)> SeedOutputGraphAsync(
        string workOrderNo, bool finalFg, decimal plannedQty = 100m, bool seedMaterialPool = true)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var order = new ProductionWorkOrder
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            WorkOrderNo = workOrderNo,
            ProductCode = "FG-ITEM",
            ProductDescription = "Finished Cover",
            PlannedQty = plannedQty,
            OutputUom = "EA",
            RemainingQty = plannedQty,
            Status = ProductionWorkOrderStatuses.Released,
            SnapshotRevision = 1,
            SnapshotHashVersion = ProductionSnapshotHashVersions.RouteOutputContractV3,
            SnapshotHash = new string('B', 64),
            CreatedDate = _now.AddDays(-1),
            CreatedBy = "TEST",
            RowVersion = [1],
        };
        var route = new ProductionWorkOrderRouteStep
        {
            WorkOrder = order,
            StageSequence = 10,
            WorkCentreCode = "WC01",
            OutputItemCode = "FG-ITEM",
            OutputType = finalFg ? PrRouteOutputTypes.FinishedGoods : PrRouteOutputTypes.WipStocked,
            YieldPercent = 100m,
            OutputUom = "EA",
            OutputBaseUom = "EA",
            OutputConversionFactorToBase = 1m,
            RowVersion = [1],
        };
        var op = new ProductionWorkOrderOperation
        {
            WorkOrder = order,
            RouteStep = route,
            OperationCode = "OP10",
            ProcessSequence = 10,
            ProcessType = "MACHINE",
            PlannedOutputQty = plannedQty,
            PlannedInputUom = "EA",
            PlannedOutputUom = "EA",
            IsFinalOperation = true,
            StandardDurationMinutes = 1m,
            RemainingQty = plannedQty,
            RowVersion = [1],
        };
        op.Machines.Add(new ProductionWorkOrderMachine
        {
            Operation = op,
            MachineCode = "MC1",
            MachineDescription = "Machine 1",
            Priority = 1,
            IsSelected = true,
            RowVersion = [1],
        });
        route.Operations.Add(op);
        order.RouteSteps.Add(route);
        order.Operations.Add(op);

        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        db.ProductionWorkOrders.Add(order);
        await db.SaveChangesAsync();

        var material = new ProductionWorkOrderMaterial
        {
            WorkOrder = order,
            WorkOrderOperation = op,
            LineNo = 1,
            ComponentCode = "RM-01",
            IssueMethod = PrMaterialIssueMethods.Manual,
            SupplySource = PrMaterialSupplySources.Purchased,
            RequiredQty = plannedQty,
            RequiredBaseQty = plannedQty,
            RequiredUom = "EA",
            BaseUom = "EA",
            ConversionFactorToBase = 1m,
            Tolerance = 20m,
            RowVersion = [1],
        };
        db.ProductionWorkOrderMaterials.Add(material);
        await db.SaveChangesAsync();

        if (!seedMaterialPool)
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");
            return (order.Uid, op.Uid, material.Uid);
        }

        var matLot = new ProductionBalLot
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            Kind = ProductionBalLotKinds.MaterialIn,
            ItemCode = "RM-01",
            Qty = plannedQty * 2m,
            Uom = "EA",
            BaseQty = plannedQty * 2m,
            BaseUom = "EA",
            ConversionFactorToBase = 1m,
            TotalCost = plannedQty * 20m,
            AverageUnitCost = 10m,
            WorkOrderId = order.Uid,
            WorkOrderNo = workOrderNo,
            WorkOrderMaterialId = material.Uid,
            WarehouseCode = "WH01",
            LocationCode = "BIN-A",
            LotNo = $"RM-{workOrderNo}",
            LastMovementDate = _now.AddDays(-1),
            RowVersion = [1],
        };
        db.ProductionBalLots.Add(matLot);
        await db.SaveChangesAsync();
        await ProductionLedgerTestFixture.SeedVerifiedPoolAsync(db, matLot);
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");

        return (order.Uid, op.Uid, material.Uid);
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    private sealed class TestRunningNumberService : IRunningNumberService
    {
        private int _next;
        public Task<int> PeekNextAsync(AppDbContext db, string companyCode, string docKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(_next + 1);
        public Task<int> GetNextAsync(AppDbContext db, string companyCode, string docKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(Interlocked.Increment(ref _next));
    }

    private sealed class SqliteUnicodeLiteralInterceptor : DbCommandInterceptor
    {
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            command.CommandText = command.CommandText.Replace("N'", "'", StringComparison.Ordinal);
            return result;
        }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            command.CommandText = command.CommandText.Replace("N'", "'", StringComparison.Ordinal);
            return ValueTask.FromResult(result);
        }
    }
}
