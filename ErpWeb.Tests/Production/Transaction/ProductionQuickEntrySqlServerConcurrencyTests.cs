using System.Text.RegularExpressions;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Production;
using ErpWeb.Core.Quality;
using ErpWeb.Core.Services;
using ErpWeb.Core.StockLedger;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.StockLedger;
using ErpWeb.Model.Repositories.Inventory;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;

namespace ErpWeb.Tests.Production.Transaction;

[Trait(TestCategories.Name, TestCategories.Production)]
[Trait(TestCategories.Name, TestCategories.SqlServer)]
public sealed class ProductionQuickEntrySqlServerConcurrencyTests
{
    private static bool RequireSqlServer =>
        string.Equals(
            Environment.GetEnvironmentVariable("ERPWEB_REQUIRE_SQLSERVER_TESTS"),
            "1",
            StringComparison.Ordinal);

    [Fact]
    public async Task SqlServer_quick_entry_ddl_script_is_idempotent()
    {
        var cs = TryResolveScratch();
        if (cs is null) return;

        await EnsureSchemaAsync(cs);
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        await ExecuteScriptAsync(conn, "scripts/create-production-quick-entry.sql");
        await ExecuteScriptAsync(conn, "scripts/create-production-quick-entry.sql");

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT COUNT(*)
FROM sys.tables
WHERE name IN (N'PrQuickEntryCreateIntent', N'PrQuickEntryBatch', N'PrQuickEntryAction', N'PrQuickEntryWorkingDraft');";
        Assert.Equal(4, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task SqlServer_actual_machine_revalidation_blocks_fresh_post_and_preserves_replay_and_rollback()
    {
        var cs = TryResolveScratch();
        if (cs is null) return;

        await EnsureSchemaAsync(cs);
        var company = UniqueCompany("QM");
        var factory = CreateFactory(cs);
        var now = new DateTime(2026, 10, 15, 9, 0, 0);
        var graph = await SeedSqlServerGraphAsync(factory, company, "HQ", $"WO-{company}", now);
        var machineCode = "MB" + company;
        await using var master = await factory.CreateDbContextAsync();
        var machine = new PrMachine { CompCode = company, MachineCd = machineCode, ProcessCd = "OP10", Active = true };
        master.PrMachines.Add(machine);
        await master.SaveChangesAsync();

        var output = CreateOutputService(factory, company, "HQ", now, new TestRunningNumberService());
        var create = MakeOutputRequest(graph.OperationId, Guid.NewGuid().ToString("N"), now, 5m, "LOT-MACHINE");
        create.Create.ActualMachineCode = machineCode;
        var saved = await output.CreateWithDurableIntentAsync(create);
        Assert.True(saved.Succeeded, saved.Message);
        var draft = saved.Data!.CurrentDocument!;
        var post = new ProductionOutputPostRequest(draft.Uid, draft.RowVersion, draft.DocumentRevision,
            ProductionOutputService.ComputeConfirmedContentFingerprint(draft));

        Task<IvMasterOperationResult<ProductionOutputDetail>> competingPost;
        await using (var masterEdit = await master.Database.BeginTransactionAsync())
        {
            machine.Active = false;
            await master.SaveChangesAsync();
            competingPost = output.PostAsync(post);
            await masterEdit.CommitAsync();
        }

        var blocked = await competingPost.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(blocked.Succeeded);
        Assert.Contains("inactive", blocked.Message, StringComparison.OrdinalIgnoreCase);
        var unchanged = (await output.GetAsync(draft.Uid)).Data!;
        Assert.Equal(ProductionOutputStatuses.New, unchanged.Status);
        Assert.Equal(draft.RowVersion, unchanged.RowVersion);
        Assert.False(await master.StockPostings.AnyAsync(x => x.CompanyCode == company));

        machine.Active = true;
        await master.SaveChangesAsync();
        var repeatedPosts = await Task.WhenAll(output.PostAsync(post), output.PostAsync(post)).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.All(repeatedPosts, x => Assert.True(x.Succeeded, x.Message));
        Assert.Equal(repeatedPosts[0].Data!.PostingId, repeatedPosts[1].Data!.PostingId);
        Assert.Equal(1, await master.StockPostings.CountAsync(x => x.CompanyCode == company));

        machine.Active = false;
        await master.SaveChangesAsync();
        var replay = await output.PostAsync(post);
        Assert.True(replay.Succeeded, replay.Message);
        var rollback = await output.RollbackAsync(new()
        {
            OutputId = draft.Uid, Reason = "Correct the recorded run", PostingRequestId = Guid.NewGuid().ToString("N")
        });
        Assert.True(rollback.Succeeded, rollback.Message);
        Assert.Equal(machineCode, rollback.Data!.ActualMachineCode);
    }

    [Fact]
    public async Task SqlServer_output_tokenized_create_is_atomic_on_fault_race_safe_and_survives_hard_delete()
    {
        var cs = TryResolveScratch();
        if (cs is null) return;

        await EnsureSchemaAsync(cs);
        var company = UniqueCompany("QO");
        var factory = CreateFactory(cs);
        var now = new DateTime(2026, 10, 15, 9, 0, 0);
        var numbers = new TestRunningNumberService();
        var graph = await SeedSqlServerGraphAsync(factory, company, "HQ", $"WO-{company}", now);

        // 1. Fault just before intent insert rolls back BOTH PrProductionOutput and PrQuickEntryCreateIntent atomically.
        var faultToken = Guid.NewGuid().ToString("N");
        var svc1 = CreateOutputService(factory, company, "HQ", now, numbers);
        try
        {
            ProductionOutputService.TestHookBeforeQuickCreateIntentInsert = () =>
                throw new InvalidOperationException("Simulated fault before intent insert.");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                svc1.CreateWithDurableIntentAsync(MakeOutputRequest(graph.OperationId, faultToken, now, 5m, "LOT-FAULT")));
        }
        finally
        {
            ProductionOutputService.TestHookBeforeQuickCreateIntentInsert = null;
        }

        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            Assert.Equal(0, await verifyDb.ProductionOutputs.CountAsync(x => x.CompanyCode == company));
            Assert.Equal(0, await verifyDb.ProductionQuickEntryCreateIntents.CountAsync(x => x.CompanyCode == company));
        }

        // 2. Two independently scoped service instances race with the exact same CreateRequestId.
        var raceToken = Guid.NewGuid().ToString("N");
        var raceSvcA = CreateOutputService(factory, company, "HQ", now, numbers);
        var raceSvcB = CreateOutputService(factory, company, "HQ", now, numbers);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t1 = Task.Run(async () =>
        {
            await gate.Task;
            return await raceSvcA.CreateWithDurableIntentAsync(MakeOutputRequest(graph.OperationId, raceToken, now, 10m, "LOT-RACE"));
        });
        var t2 = Task.Run(async () =>
        {
            await gate.Task;
            return await raceSvcB.CreateWithDurableIntentAsync(MakeOutputRequest(graph.OperationId, raceToken, now, 10m, "LOT-RACE"));
        });
        gate.SetResult();
        var results = await Task.WhenAll(t1, t2);
        Assert.All(results, r => Assert.True(r.Succeeded, r.Message));
        Assert.Equal(results[0].Data!.AuthoritativeDocumentId, results[1].Data!.AuthoritativeDocumentId);

        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            Assert.Equal(1, await verifyDb.ProductionOutputs.CountAsync(x => x.CompanyCode == company && x.CreateRequestId == raceToken));
            Assert.Equal(1, await verifyDb.ProductionQuickEntryCreateIntents.CountAsync(x => x.CompanyCode == company && x.CreateRequestId == raceToken));
        }

        // 3. Commit-then-lost-response followed by hard DeleteAsync, then exact retry MUST NOT recreate.
        var lostToken = Guid.NewGuid().ToString("N");
        var lostSvc = CreateOutputService(factory, company, "HQ", now, numbers);
        try
        {
            ProductionOutputService.TestHookAfterQuickCreateCommit = () =>
                throw new IOException("Simulated network disconnect after SQL commit.");
            await Assert.ThrowsAsync<IOException>(() =>
                lostSvc.CreateWithDurableIntentAsync(MakeOutputRequest(graph.OperationId, lostToken, now, 6m, "LOT-LOST")));
        }
        finally
        {
            ProductionOutputService.TestHookAfterQuickCreateCommit = null;
        }

        long committedId;
        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            var intent = await verifyDb.ProductionQuickEntryCreateIntents.SingleAsync(x => x.CompanyCode == company && x.CreateRequestId == lostToken);
            committedId = intent.AuthoritativeDocumentId;
        }

        var del = await lostSvc.DeleteAsync(committedId);
        Assert.True(del.Succeeded, del.Message);

        var retryAfterDelete = await lostSvc.CreateWithDurableIntentAsync(MakeOutputRequest(graph.OperationId, lostToken, now, 6m, "LOT-LOST"));
        Assert.True(retryAfterDelete.Succeeded, retryAfterDelete.Message);
        Assert.True(retryAfterDelete.Data!.WasReplay);
        Assert.True(retryAfterDelete.Data.WasDeletedAfterCommit);
        Assert.Null(retryAfterDelete.Data.CurrentDocument);
        Assert.Equal(committedId, retryAfterDelete.Data.AuthoritativeDocumentId);

        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            Assert.Equal(0, await verifyDb.ProductionOutputs.CountAsync(x => x.CompanyCode == company && x.CreateRequestId == lostToken));
            Assert.Equal(1, await verifyDb.ProductionQuickEntryCreateIntents.CountAsync(x => x.CompanyCode == company && x.CreateRequestId == lostToken));
        }
    }

    [Fact]
    public async Task SqlServer_output_material_only_update_advances_real_rowversion_and_guarded_post_blocks_stale_content()
    {
        var cs = TryResolveScratch();
        if (cs is null) return;

        await EnsureSchemaAsync(cs);
        var company = UniqueCompany("QU");
        var factory = CreateFactory(cs);
        var fixedClock = new DateTime(2026, 10, 15, 10, 30, 0);
        var numbers = new TestRunningNumberService();
        var graph = await SeedSqlServerGraphAsync(factory, company, "HQ", $"WO-{company}", fixedClock);

        var svc = CreateOutputService(factory, company, "HQ", fixedClock, numbers);
        var created = await svc.CreateWithDurableIntentAsync(MakeOutputRequest(graph.OperationId, Guid.NewGuid().ToString("N"), fixedClock, 10m, "LOT-RV"));
        Assert.True(created.Succeeded, created.Message);
        var doc = created.Data!.CurrentDocument!;
        Assert.Equal(8, doc.RowVersion.Length);
        var oldRv = doc.RowVersion.ToArray();
        var oldFp = ProductionOutputService.ComputeConfirmedContentFingerprint(doc);

        // Material-only update with the EXACT same clock timestamp on real SQL Server.
        var updated = await svc.UpdateAsync(new ProductionOutputUpdateRequest
        {
            OutputId = doc.Uid,
            RowVersion = oldRv,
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
        Assert.True(updated.Succeeded, updated.Message);
        Assert.Equal(8, updated.Data!.RowVersion.Length);
        Assert.False(oldRv.SequenceEqual(updated.Data.RowVersion));

        // Guarded post with stale RowVersion fails atomically without creating any StockPosting.
        var stalePost = await svc.PostAsync(new ProductionOutputPostRequest(doc.Uid, oldRv, doc.DocumentRevision, oldFp));
        Assert.False(stalePost.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, stalePost.ErrorCode);

        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            var live = await verifyDb.ProductionOutputs.SingleAsync(x => x.Uid == doc.Uid);
            Assert.Equal(ProductionOutputStatuses.New, live.Status);
            Assert.Equal(0, await verifyDb.StockPostings.CountAsync(x => x.CompanyCode == company));
        }

        // Guarded post with fresh RowVersion succeeds and creates exactly one sealed StockPosting.
        var freshFp = ProductionOutputService.ComputeConfirmedContentFingerprint(updated.Data);
        var posted = await svc.PostAsync(new ProductionOutputPostRequest(doc.Uid, updated.Data.RowVersion, updated.Data.DocumentRevision, freshFp));
        Assert.True(posted.Succeeded, posted.Message);
        Assert.Equal(ProductionOutputStatuses.Posted, posted.Data!.Status);

        // Retry after lost post response with matching content fingerprint reconciles cleanly; mismatched rejects.
        var reconciled = await svc.PostAsync(new ProductionOutputPostRequest(doc.Uid, updated.Data.RowVersion, updated.Data.DocumentRevision, freshFp));
        Assert.True(reconciled.Succeeded, reconciled.Message);

        var mismatched = await svc.PostAsync(new ProductionOutputPostRequest(doc.Uid, updated.Data.RowVersion, updated.Data.DocumentRevision, oldFp));
        Assert.False(mismatched.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, mismatched.ErrorCode);

        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            Assert.Equal(1, await verifyDb.StockPostings.CountAsync(x => x.CompanyCode == company && x.SealedAtUtc != null));
        }
    }

    [Fact]
    public async Task SqlServer_fg_tokenized_create_is_atomic_on_fault_race_safe_and_survives_hard_delete()
    {
        var cs = TryResolveScratch();
        if (cs is null) return;

        await EnsureSchemaAsync(cs);
        var company = UniqueCompany("QF");
        var factory = CreateFactory(cs);
        var now = new DateTime(2026, 10, 15, 11, 0, 0);
        var numbers = new TestRunningNumberService();
        var graph = await SeedSqlServerGraphAsync(factory, company, "HQ", $"WO-{company}", now);

        // Post one output to produce a real verified FG staging pool in SQL Server.
        var outSvc = CreateOutputService(factory, company, "HQ", now, numbers);
        var createdOut = await outSvc.CreateWithDurableIntentAsync(MakeOutputRequest(graph.OperationId, Guid.NewGuid().ToString("N"), now, 40m, "FG-SQL-LOT"));
        Assert.True(createdOut.Succeeded, createdOut.Message);
        var postedOut = await outSvc.PostAsync(createdOut.Data!.AuthoritativeDocumentId);
        Assert.True(postedOut.Succeeded, postedOut.Message);

        long fgLotId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            fgLotId = await db.ProductionBalLots.AsNoTracking()
                .Where(x => x.CompanyCode == company && x.BalanceStage == "FG_STAGING" && x.BaseQty > 0)
                .Select(x => x.Uid)
                .SingleAsync();
        }

        // 1. Fault just before intent insert rolls back BOTH PrFinishedGoodReceipt and PrQuickEntryCreateIntent atomically.
        var faultToken = Guid.NewGuid();
        var fgSvc1 = CreateFgService(factory, company, "HQ", now, numbers);
        try
        {
            ProductionFinishedGoodReceiptService.TestHookBeforeQuickCreateIntentInsert = () =>
                throw new InvalidOperationException("Simulated fault before FG intent insert.");
            var faultRes = await fgSvc1.SaveWithDurableIntentAsync(MakeFgRequest(graph.OrderId, fgLotId, faultToken, now.AddMinutes(5), 5m));
            Assert.False(faultRes.Succeeded);
        }
        finally
        {
            ProductionFinishedGoodReceiptService.TestHookBeforeQuickCreateIntentInsert = null;
        }

        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            Assert.Equal(0, await verifyDb.ProductionFinishedGoodReceiptRows.CountAsync(x => x.CompanyCode == company));
            Assert.Equal(0, await verifyDb.ProductionQuickEntryCreateIntents.CountAsync(x => x.CompanyCode == company && x.DocumentKind == ProductionQuickEntryDocumentKinds.FgReceipt));
        }

        // 2. Two independently scoped FG service instances race with the same CreateRequestId.
        var raceToken = Guid.NewGuid();
        var fgRaceA = CreateFgService(factory, company, "HQ", now, numbers);
        var fgRaceB = CreateFgService(factory, company, "HQ", now, numbers);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t1 = Task.Run(async () =>
        {
            await gate.Task;
            return await fgRaceA.SaveWithDurableIntentAsync(MakeFgRequest(graph.OrderId, fgLotId, raceToken, now.AddMinutes(5), 10m));
        });
        var t2 = Task.Run(async () =>
        {
            await gate.Task;
            return await fgRaceB.SaveWithDurableIntentAsync(MakeFgRequest(graph.OrderId, fgLotId, raceToken, now.AddMinutes(5), 10m));
        });
        gate.SetResult();
        var raceResults = await Task.WhenAll(t1, t2);
        Assert.All(raceResults, r => Assert.True(r.Succeeded, r.Message));
        Assert.Equal(raceResults[0].Data!.AuthoritativeDocumentId, raceResults[1].Data!.AuthoritativeDocumentId);

        var receiptId = raceResults[0].Data!.AuthoritativeDocumentId;
        var originalRv = raceResults[0].Data!.OriginalRowVersion;
        Assert.Equal(8, originalRv.Length);

        // 3. Hard-delete receipt, then exact retry MUST NOT recreate.
        var deleted = await fgSvc1.DeleteAsync(receiptId, originalRv);
        Assert.True(deleted.Succeeded, deleted.Message);

        var replayAfterDelete = await fgSvc1.SaveWithDurableIntentAsync(MakeFgRequest(graph.OrderId, fgLotId, raceToken, now.AddMinutes(5), 10m));
        Assert.True(replayAfterDelete.Succeeded, replayAfterDelete.Message);
        Assert.True(replayAfterDelete.Data!.WasReplay);
        Assert.True(replayAfterDelete.Data.WasDeletedAfterCommit);
        Assert.Null(replayAfterDelete.Data.CurrentDocument);
        Assert.Equal(receiptId, replayAfterDelete.Data.AuthoritativeDocumentId);

        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            Assert.Equal(0, await verifyDb.ProductionFinishedGoodReceiptRows.CountAsync(x => x.CompanyCode == company));
            Assert.Equal(1, await verifyDb.ProductionQuickEntryCreateIntents.CountAsync(x =>
                x.CompanyCode == company
                && x.DocumentKind == ProductionQuickEntryDocumentKinds.FgReceipt
                && x.CreateRequestId == raceToken.ToString("N")));
        }
    }

    private static ProductionOutputQuickCreateRequest MakeOutputRequest(
        long operationId, string token, DateTime date, decimal goodQty, string lotNo) => new()
    {
        Create = new ProductionOutputCreateRequest
        {
            WorkOrderOperationId = operationId,
            CreateRequestId = token,
            ProductionDate = date,
            GoodQty = goodQty,
            OutputLotNo = lotNo,
        }
    };

    private static FinishedGoodReceiptSaveRequest MakeFgRequest(
        long workOrderId, long sourceLotId, Guid token, DateTime date, decimal qty) => new()
    {
        Id = 0,
        WorkOrderId = workOrderId,
        EffectiveDate = date,
        CreateRequestId = token,
        Lines =
        [
            new FinishedGoodReceiptLineInput
            {
                ProductionBalLotId = sourceLotId,
                Quantity = qty,
                Warehouse = "FGWH",
                Location = "MAIN",
                LotNo = "FG-SQL-LOT"
            }
        ]
    };

    private static IDbContextFactory<AppDbContext> CreateFactory(string cs) =>
        new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(cs).Options);

    private static ProductionOutputService CreateOutputService(
        IDbContextFactory<AppDbContext> factory, string company, string branch, DateTime now, IRunningNumberService numbers)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company, branch, "TESTUSER");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var clock = new Mock<ICurrentDateService>();
        clock.SetupGet(x => x.Now).Returns(now);
        clock.SetupGet(x => x.Today).Returns(now.Date);
        var coordinator = new StockPostingCoordinator(factory, tenant, new BranchStockTransactionLock(), new StockPeriodGuard(), new NoActiveStockFreezeGuard());
        return new ProductionOutputService(factory, tenant, access.Object, clock.Object, numbers, coordinator);
    }

    private static ProductionFinishedGoodReceiptService CreateFgService(
        IDbContextFactory<AppDbContext> factory, string company, string branch, DateTime now, IRunningNumberService numbers)
    {
        var tenant = InventoryTenantTestHelper.CreateTenantContext(company, branch, "TESTUSER");
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var clock = new Mock<ICurrentDateService>();
        clock.SetupGet(x => x.Now).Returns(now);
        clock.SetupGet(x => x.Today).Returns(now.Date);
        var branchLock = new BranchStockTransactionLock();
        var coordinator = new StockPostingCoordinator(factory, tenant, branchLock, new StockPeriodGuard(), new NoActiveStockFreezeGuard());
        return new ProductionFinishedGoodReceiptService(
            factory, tenant, access.Object, clock.Object, numbers, branchLock, coordinator,
            new IvStockPostingRepository(), new ProductionStockWriter(new StockMovementRegistry()), new IvInventoryHistoryWriter());
    }

    private static async Task<(long OrderId, long OperationId, long MaterialId)> SeedSqlServerGraphAsync(
        IDbContextFactory<AppDbContext> factory, string company, string branch, string workOrderNo, DateTime now)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (!await db.StockLedgerEpochs.AnyAsync(x => x.CompanyCode == company && x.BranchCode == branch))
        {
            db.StockLedgerEpochs.Add(new StockLedgerEpoch
            {
                CompanyCode = company,
                BranchCode = branch,
                EffectiveFrom = now.AddDays(-10),
                Version = 2,
                Status = StockLedgerEpochStatuses.Active,
                MigrationBatchId = Guid.NewGuid(),
                ReconciliationManifestHash = new string('A', 64),
            });
        }
        if (!await db.IvWarehouses.AnyAsync(x => x.CompanyCode == company && x.BranchCode == branch && x.WarehouseCode == "FGWH"))
            db.IvWarehouses.Add(new IvWarehouse { CompanyCode = company, BranchCode = branch, WarehouseCode = "FGWH", WarehouseDesc = "FG Store", IsActive = true });
        if (!await db.IvLocations.AnyAsync(x => x.CompanyCode == company && x.BranchCode == branch && x.WarehouseCode == "FGWH" && x.LocCode == "MAIN"))
            db.IvLocations.Add(new IvLocation { CompanyCode = company, BranchCode = branch, WarehouseCode = "FGWH", LocCode = "MAIN", LocDesc = "Main", IsActive = true });
        if (!await db.IvStockMasters.AnyAsync(x => x.CompanyCode == company && x.ICode == "FG-ITEM"))
            db.IvStockMasters.Add(new IvStockMaster { CompanyCode = company, ICode = "FG-ITEM", IDesc = "Finished Cover", StdUom = "EA", IsActive = true, StockControl = true, LotControl = true });

        var bomHeader = new PrBomHdr
        {
            CompanyCode = company,
            ProdCode = "FG-ITEM",
            DefinitionCode = "STD",
            Version = 1,
            Status = PrBomStatuses.Draft,
            BaseQty = 1m,
            BaseUom = "EA",
            ValidationStatus = PrBomValidationStatuses.Unverified,
        };
        db.PrBomHdrs.Add(bomHeader);
        await db.SaveChangesAsync();

        var order = new ProductionWorkOrder
        {
            CompanyCode = company,
            BranchCode = branch,
            WorkOrderNo = workOrderNo,
            ProductCode = "FG-ITEM",
            ProductDescription = "Finished Cover",
            DefinitionEffectiveDate = now.Date,
            SourceDefinitionCode = bomHeader.DefinitionCode,
            SourceBomHdrId = bomHeader.Uid,
            SourceBomVersion = bomHeader.Version,
            BomBaseQty = 1m,
            BomBaseUom = "EA",
            PlannedQty = 100m,
            OutputUom = "EA",
            RemainingQty = 100m,
            PlannedStartDateTime = now,
            PlannedCompletionDateTime = now.AddHours(1),
            SchedulingDirection = ProductionSchedulingDirections.Forward,
            SourceType = ProductionSourceTypes.Manual,
            Status = ProductionWorkOrderStatuses.Released,
            SnapshotRevision = 1,
            SnapshotHashVersion = ProductionSnapshotHashVersions.RouteOutputContractV3,
            SnapshotHash = new string('C', 64),
            CreatedDate = now.AddDays(-1),
            CreatedBy = "TEST",
        };
        var route = new ProductionWorkOrderRouteStep
        {
            WorkOrder = order,
            StageSequence = 10,
            WorkCentreCode = "WC01",
            OutputItemCode = "FG-ITEM",
            OutputType = PrRouteOutputTypes.FinishedGoods,
            YieldPercent = 100m,
            OutputUom = "EA",
            OutputBaseUom = "EA",
            OutputConversionFactorToBase = 1m,
        };
        var op = new ProductionWorkOrderOperation
        {
            WorkOrder = order,
            RouteStep = route,
            OperationCode = "OP10",
            ProcessSequence = 10,
            ProcessType = "MACHINE",
            PlannedOutputQty = 100m,
            PlannedInputUom = "EA",
            PlannedOutputUom = "EA",
            IsFinalOperation = true,
            StandardDurationMinutes = 1m,
            RemainingQty = 100m,
        };
        route.Operations.Add(op);
        order.RouteSteps.Add(route);
        order.Operations.Add(op);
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
            RequiredQty = 100m,
            RequiredBaseQty = 100m,
            RequiredUom = "EA",
            BaseUom = "EA",
            ConversionFactorToBase = 1m,
            Tolerance = 20m,
        };
        db.ProductionWorkOrderMaterials.Add(material);
        await db.SaveChangesAsync();

        var matLot = new ProductionBalLot
        {
            CompanyCode = company,
            BranchCode = branch,
            Kind = ProductionBalLotKinds.MaterialIn,
            ItemCode = "RM-01",
            Qty = 200m,
            Uom = "EA",
            BaseQty = 200m,
            BaseUom = "EA",
            ConversionFactorToBase = 1m,
            TotalCost = 2000m,
            AverageUnitCost = 10m,
            WorkOrderId = order.Uid,
            WorkOrderNo = workOrderNo,
            WorkOrderMaterialId = material.Uid,
            WarehouseCode = "WH01",
            LocationCode = "BIN-A",
            LotNo = $"RM-{company}",
            LastMovementDate = now.AddDays(-1),
        };
        db.ProductionBalLots.Add(matLot);
        await db.SaveChangesAsync();
        await ProductionLedgerTestFixture.SeedVerifiedPoolAsync(db, matLot);
        return (order.Uid, op.Uid, material.Uid);
    }

    private static async Task EnsureSchemaAsync(string cs)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(cs).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        await ExecuteScriptAsync(conn, "scripts/create-production-quick-entry.sql");
    }

    private static async Task ExecuteScriptAsync(SqlConnection connection, string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        string? found = null;
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate)) { found = candidate; break; }
            directory = directory.Parent;
        }
        if (found is null) throw new FileNotFoundException($"Could not locate {relativePath}.");

        var text = await File.ReadAllTextAsync(found);
        foreach (var batch in Regex.Split(text, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            await using var cmd = connection.CreateCommand();
            cmd.CommandTimeout = 60;
            cmd.CommandText = batch;
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private static string UniqueCompany(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..5].ToUpperInvariant();

    private static string? TryResolveScratch()
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("../ErpWeb/appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
        var cs = config.GetConnectionString("SqlServerTestConnection");
        if (string.IsNullOrWhiteSpace(cs))
        {
            if (RequireSqlServer)
                Assert.Fail("Quick Entry SQL Server tests require ConnectionStrings__SqlServerTestConnection.");
            return null;
        }

        var builder = new SqlConnectionStringBuilder(cs);
        if (!builder.InitialCatalog.Contains("test", StringComparison.OrdinalIgnoreCase))
        {
            if (RequireSqlServer)
                Assert.Fail("Quick Entry SQL Server tests require a database name containing 'test'.");
            return null;
        }

        return cs;
    }

    private sealed class TestRunningNumberService : IRunningNumberService
    {
        private int _next = Random.Shared.Next(1000, 90000);
        public Task<int> PeekNextAsync(AppDbContext db, string companyCode, string docKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(_next + 1);
        public Task<int> GetNextAsync(AppDbContext db, string companyCode, string docKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(Interlocked.Increment(ref _next));
    }
}
