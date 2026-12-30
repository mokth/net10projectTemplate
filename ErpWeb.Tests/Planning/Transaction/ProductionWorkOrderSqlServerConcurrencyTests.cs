using System.Data.Common;
using ErpWeb.Core.Inventory;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Planning;
using ErpWeb.Core.Production;
using ErpWeb.Core.Purchase;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Settings;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Tests.Production.Transaction;
using ErpWeb.Tests.Procurement.Transaction;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Repositories.Inventory;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ErpWeb.Tests.Planning.Transaction;
/// <summary>
/// Plan §12.3 — Work Order SQL Server fixture. Proves CHECK constraints, filtered indexes,
/// Option A1 labour delete paths, aggregate row-version concurrency, Release races, and the
/// company scheduling applock. Skipped unless <c>ConnectionStrings:SqlServerTestConnection</c>
/// names a scratch database containing "test". Set <c>ERPWEB_REQUIRE_SQLSERVER_TESTS=1</c> to
/// fail instead of silently skipping.
/// </summary>
[Trait(TestCategories.Name, TestCategories.Planning)]
[Trait(TestCategories.Name, TestCategories.SqlServer)]
public sealed partial class ProductionWorkOrderSqlServerConcurrencyTests
{
    private const string Company = "DEMO";
    private const string Branch = "HQ";

    private static string? ResolveScratchConnectionString()
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("../ErpWeb/appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

        var cs = config.GetConnectionString("SqlServerTestConnection");
        if (string.IsNullOrWhiteSpace(cs))
        {
            return null;
        }

        var database = ExtractDatabaseName(cs);
        if (database is null || !database.Contains("test", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return cs;
    }

    private static string? ExtractDatabaseName(string cs)
    {
        foreach (var part in cs.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            foreach (var key in (string[])["Database", "Initial Catalog"])
            {
                if (trimmed.StartsWith($"{key}=", StringComparison.OrdinalIgnoreCase))
                {
                    return trimmed[(key.Length + 1)..].Trim();
                }
            }
        }

        return null;
    }

    private static bool RequireSqlServer =>
        string.Equals(
            Environment.GetEnvironmentVariable("ERPWEB_REQUIRE_SQLSERVER_TESTS"), "1", StringComparison.Ordinal);

    private static string? TryResolveScratch()
    {
        var cs = ResolveScratchConnectionString();
        if (cs is null && RequireSqlServer)
        {
            Assert.Fail(
                "Work Order SQL Server suite requires ConnectionStrings__SqlServerTestConnection "
                + "pointing at a database whose name contains 'test'.");
        }

        return cs;
    }

    // ── Schema / CHECK / indexes ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task EnsureCreated_installs_checks_filtered_indexes_and_cascade_graph()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        await using var db = await host.Factory.CreateDbContextAsync();

        var checks = await db.Database.SqlQueryRaw<NameRow>("""
            SELECT name AS Value
            FROM sys.check_constraints
            WHERE parent_object_id = OBJECT_ID(N'dbo.PrWorkOrderLabour')
               OR parent_object_id = OBJECT_ID(N'dbo.PrWorkOrderMaterial')
               OR parent_object_id = OBJECT_ID(N'dbo.PrWorkOrderMachine')
            """).ToListAsync();
        Assert.Contains(checks, x => x.Value == "CK_PrWorkOrderLabour_ExclusiveOwner");
        Assert.Contains(checks, x => x.Value == "CK_PrWorkOrderMaterial_InternalWipProducer");

        var formatCheck = await db.Database.SqlQueryRaw<NameRow>("""
            SELECT definition AS Value
            FROM sys.check_constraints
            WHERE parent_object_id = OBJECT_ID(N'dbo.PrWorkOrder')
              AND name = N'CK_PrWorkOrder_SnapshotFormat'
            """).SingleAsync();
        Assert.Contains("3", formatCheck.Value, StringComparison.Ordinal);

        var indexes = await db.Database.SqlQueryRaw<NameRow>("""
            SELECT name AS Value
            FROM sys.indexes
            WHERE object_id IN (
                OBJECT_ID(N'dbo.PrWorkOrderRouteStep'),
                OBJECT_ID(N'dbo.PrWorkOrderOperation'),
                OBJECT_ID(N'dbo.PrWorkOrderMaterial'),
                OBJECT_ID(N'dbo.PrWorkOrderMachine'),
                OBJECT_ID(N'dbo.PrWorkOrderLabour'))
              AND name IS NOT NULL
            """).ToListAsync();
        Assert.Contains(indexes, x => x.Value == "UQ_PrWorkOrderRouteStep_Order_SourceKey");
        Assert.Contains(indexes, x => x.Value == "UQ_PrWorkOrderOperation_RouteStep_SourceKey");
        Assert.Contains(indexes, x => x.Value == "UQ_PrWorkOrderMaterial_Operation_SourceKey");
        Assert.Contains(indexes, x => x.Value == "UQ_PrWorkOrderMachine_Operation_SourceKey");
        Assert.Contains(indexes, x => x.Value == "UX_PrWorkOrderMachine_OneSelected");

        var labourFk = await db.Database.SqlQueryRaw<CascadeRow>("""
            SELECT fk.name AS Name, fk.delete_referential_action_desc AS DeleteAction
            FROM sys.foreign_keys fk
            WHERE fk.parent_object_id = OBJECT_ID(N'dbo.PrWorkOrderLabour')
            """).ToListAsync();
        Assert.Contains(labourFk, x =>
            x.Name.Contains("Machine", StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.DeleteAction, "CASCADE", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(labourFk, x =>
            x.Name.Contains("Operation", StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.DeleteAction, "NO_ACTION", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Exclusive_owner_check_rejects_labour_with_both_owners()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var graph = await host.SeedHierarchyAsync(includeMachine: true, includeOperationLabour: false);

        await using var db = await host.Factory.CreateDbContextAsync();
        db.ProductionWorkOrderLabours.Add(new ProductionWorkOrderLabour
        {
            MachineId = graph.MachineId,
            OperationId = graph.OperationId,
            LabourCode = "BAD",
            RateBasis = ProductionLabourRateBases.PerOutputUnit,
            ContributesToPlan = true
        });

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains("CK_PrWorkOrderLabour_ExclusiveOwner", RootMessage(ex), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Internal_wip_producer_check_accepts_and_rejects_correct_rows()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var graph = await host.SeedHierarchyAsync(includeMachine: false, includeOperationLabour: false);

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.ProductionWorkOrderMaterials.Add(ValidMaterial(graph, PrMaterialSupplySources.Purchased, producingRouteStepId: null));
            await db.SaveChangesAsync();
        }

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.ProductionWorkOrderMaterials.Add(ValidMaterial(
                graph, PrMaterialSupplySources.InternalRouteWip, producingRouteStepId: null));
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Contains("CK_PrWorkOrderMaterial_InternalWipProducer", RootMessage(ex), StringComparison.OrdinalIgnoreCase);
        }

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.ProductionWorkOrderMaterials.Add(ValidMaterial(
                graph, PrMaterialSupplySources.Purchased, producingRouteStepId: graph.RouteStepId));
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Contains("CK_PrWorkOrderMaterial_InternalWipProducer", RootMessage(ex), StringComparison.OrdinalIgnoreCase);
        }

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.ProductionWorkOrderMaterials.Add(ValidMaterial(
                graph, PrMaterialSupplySources.InternalRouteWip, producingRouteStepId: graph.RouteStepId));
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Filtered_one_selected_machine_index_rejects_a_second_selected_row()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var graph = await host.SeedHierarchyAsync(includeMachine: true, includeOperationLabour: false);

        await using var db = await host.Factory.CreateDbContextAsync();
        db.ProductionWorkOrderMachines.Add(new ProductionWorkOrderMachine
        {
            OperationId = graph.OperationId,
            MachineCode = "MC02",
            Priority = 2,
            IsSelected = true,
            IsDefault = false,
            ParallelMachineCount = 1,
            CycleQuantityMode = ProductionMachineCycleQuantityModes.Discrete,
            OutputPerCycle = 1m
        });

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.True(
            RootMessage(ex).Contains("UX_PrWorkOrderMachine_OneSelected", StringComparison.OrdinalIgnoreCase)
            || RootMessage(ex).Contains("unique", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Parallel_stage_sequences_and_duplicate_source_keys_behave_as_contracted()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var graph = await host.SeedHierarchyAsync(includeMachine: false, includeOperationLabour: false);
        var sharedKey = Guid.NewGuid();

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.ProductionWorkOrderRouteSteps.Add(new ProductionWorkOrderRouteStep
            {
                WorkOrderId = graph.WorkOrderId,
                StageSequence = graph.StageSequence,
                WorkCentreCode = "WC02",
                OutputItemCode = "WIP02",
                OutputBaseQty = 1m,
                PlannedQty = 10m,
                OutputUom = "PCS",
                SourceRouteStepKey = Guid.NewGuid()
            });
            await db.SaveChangesAsync();
        }

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            var original = await db.ProductionWorkOrderRouteSteps.SingleAsync(x => x.Uid == graph.RouteStepId);
            original.SourceRouteStepKey = sharedKey;
            await db.SaveChangesAsync();
        }

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.ProductionWorkOrderRouteSteps.Add(new ProductionWorkOrderRouteStep
            {
                WorkOrderId = graph.WorkOrderId,
                StageSequence = 99,
                WorkCentreCode = "WC99",
                OutputItemCode = "WIP99",
                OutputBaseQty = 1m,
                PlannedQty = 10m,
                OutputUom = "PCS",
                SourceRouteStepKey = sharedKey
            });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.True(
                RootMessage(ex).Contains("UQ_PrWorkOrderRouteStep_Order_SourceKey", StringComparison.OrdinalIgnoreCase)
                || RootMessage(ex).Contains("unique", StringComparison.OrdinalIgnoreCase));
        }
    }

    // ── Labour delete paths (Option A1) ────────────────────────────────────────────────────────

    [Fact]
    public async Task Operation_level_labour_blocks_operation_delete_until_removed_explicitly()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var graph = await host.SeedHierarchyAsync(includeMachine: false, includeOperationLabour: true);

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            var operation = await db.ProductionWorkOrderOperations.SingleAsync(x => x.Uid == graph.OperationId);
            db.ProductionWorkOrderOperations.Remove(operation);
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Contains("REFERENCE", RootMessage(ex), StringComparison.OrdinalIgnoreCase);
        }

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            var labour = await db.ProductionWorkOrderLabours.SingleAsync(x => x.OperationId == graph.OperationId);
            db.ProductionWorkOrderLabours.Remove(labour);
            await db.SaveChangesAsync();

            var operation = await db.ProductionWorkOrderOperations.SingleAsync(x => x.Uid == graph.OperationId);
            db.ProductionWorkOrderOperations.Remove(operation);
            await db.SaveChangesAsync();
        }

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            Assert.False(await db.ProductionWorkOrderOperations.AnyAsync(x => x.Uid == graph.OperationId));
            Assert.False(await db.ProductionWorkOrderLabours.AnyAsync(x => x.OperationId == graph.OperationId));
        }
    }

    [Fact]
    public async Task Machine_owned_labour_cascades_when_operation_is_deleted()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var graph = await host.SeedHierarchyAsync(includeMachine: true, includeOperationLabour: false);

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.ProductionWorkOrderLabours.Add(new ProductionWorkOrderLabour
            {
                MachineId = graph.MachineId,
                LabourCode = "MACHLAB",
                RateBasis = ProductionLabourRateBases.PerOutputUnit,
                Rate = 1m,
                ContributesToPlan = true,
                PlannedAmount = 1m
            });
            await db.SaveChangesAsync();

            var operation = await db.ProductionWorkOrderOperations
                .Include(x => x.Machines)
                .SingleAsync(x => x.Uid == graph.OperationId);
            db.ProductionWorkOrderOperations.Remove(operation);
            await db.SaveChangesAsync();
        }

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            Assert.False(await db.ProductionWorkOrderMachines.AnyAsync(x => x.Uid == graph.MachineId));
            Assert.False(await db.ProductionWorkOrderLabours.AnyAsync(x => x.MachineId == graph.MachineId));
        }
    }

    [Fact]
    public async Task Mixed_labour_ownership_cleans_up_when_operation_labour_is_deleted_first()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var graph = await host.SeedHierarchyAsync(includeMachine: true, includeOperationLabour: true);

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.ProductionWorkOrderLabours.Add(new ProductionWorkOrderLabour
            {
                MachineId = graph.MachineId,
                LabourCode = "MACHLAB",
                RateBasis = ProductionLabourRateBases.PerOutputUnit,
                Rate = 1m,
                ContributesToPlan = true,
                PlannedAmount = 1m
            });
            await db.SaveChangesAsync();

            var opLabour = await db.ProductionWorkOrderLabours.SingleAsync(x => x.OperationId == graph.OperationId);
            db.ProductionWorkOrderLabours.Remove(opLabour);
            await db.SaveChangesAsync();

            var operation = await db.ProductionWorkOrderOperations.SingleAsync(x => x.Uid == graph.OperationId);
            db.ProductionWorkOrderOperations.Remove(operation);
            await db.SaveChangesAsync();
        }

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            Assert.False(await db.ProductionWorkOrderOperations.AnyAsync(x => x.Uid == graph.OperationId));
            Assert.False(await db.ProductionWorkOrderMachines.AnyAsync(x => x.Uid == graph.MachineId));
            Assert.Equal(0, await db.ProductionWorkOrderLabours.CountAsync(x =>
                x.OperationId == graph.OperationId || x.MachineId == graph.MachineId));
        }
    }

    // ── Service concurrency / locks ────────────────────────────────────────────────────────────

    [Fact]
    public async Task CreateDraft_snapshot_hash_survives_sql_server_reload()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var created = await host.CreateDraftAsync();
        Assert.True(created.Succeeded, created.Message);
        var detail = created.Data!;

        await using var db = await host.Factory.CreateDbContextAsync();
        var entity = await db.ProductionWorkOrders
            .Include(x => x.Materials).ThenInclude(x => x.ProducingRouteStep)
            .Include(x => x.Materials).ThenInclude(x => x.WorkOrderOperation)
            .Include(x => x.Operations).ThenInclude(x => x.Machines).ThenInclude(x => x.Labours)
            .Include(x => x.Operations).ThenInclude(x => x.Labours)
            .Include(x => x.RouteSteps).ThenInclude(x => x.Operations).ThenInclude(x => x.Machines).ThenInclude(x => x.Labours)
            .Include(x => x.RouteSteps).ThenInclude(x => x.Operations).ThenInclude(x => x.Labours)
            .AsSplitQuery()
            .SingleAsync(x => x.WorkOrderNo == detail.WorkOrderNo);

        Assert.Equal(detail.SnapshotHash, entity.SnapshotHash);
        Assert.Equal(entity.SnapshotHash, WorkOrderSnapshotHasher.ComputeSnapshotHash(entity));
        Assert.All(entity.Materials, m => Assert.NotNull(m.WorkOrderOperation));
    }

    [Fact]
    public async Task New_current_snapshot_can_create_and_release_without_definition_refresh()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var released = await host.CreateService().CreateAndReleaseAsync(host.DraftRequest());
        Assert.True(released.Succeeded, released.Message);
        var detail = released.Data!;

        Assert.Equal(ProductionWorkOrderStatuses.Released, detail.Status);
        Assert.Equal(ProductionSnapshotFormatVersions.Current, detail.SnapshotFormatVersion);
        Assert.False(detail.IsLegacySnapshot);
        Assert.NotNull(detail.SourceProductDefinitionRevisionId);
        Assert.False(string.IsNullOrWhiteSpace(detail.DefinitionSourceHash));
        Assert.NotEmpty(detail.RouteSteps);
        Assert.NotEmpty(detail.Operations);
        Assert.NotEmpty(detail.Materials);
        Assert.NotNull(detail.ReleasedDate);
        Assert.Equal(1, detail.AuditEvents.Count(x => x.EventType == ProductionAuditEventTypes.Created));
        Assert.Equal(1, detail.AuditEvents.Count(x => x.EventType == ProductionAuditEventTypes.Released));
        Assert.DoesNotContain(detail.AuditEvents, x => x.EventType == ProductionAuditEventTypes.Refreshed);

        await using var db = await host.Factory.CreateDbContextAsync();
        var stored = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == detail.WorkOrderNo);
        Assert.Equal(ProductionSnapshotHashVersions.Current, stored.SnapshotHashVersion);
    }

    [Fact]
    public async Task Create_and_release_failure_does_not_leave_a_sql_server_work_order()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var released = await host.CreateService(releaseEnabled: false).CreateAndReleaseAsync(host.DraftRequest());
        Assert.False(released.Succeeded);
        Assert.Contains(ProductionReadinessErrorCodes.ReleaseDisabled, released.Message, StringComparison.Ordinal);

        await using var db = await host.Factory.CreateDbContextAsync();
        Assert.False(await db.ProductionWorkOrders.AnyAsync(x => x.ProductCode == host.ProductCode));
    }

    [Fact]
    public async Task Two_delivery_request_draft_creates_with_the_same_demand_leave_one_allocation()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var seeded = await host.SeedDeliveryRequestAsync();
        var gate = new ManualResetEventSlim(false);

        async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> CreateAsync()
        {
            gate.Wait();
            return await host.CreateService().CreateDraftFromDeliveryRequestAsync(
                new ProductionWorkOrderDeliveryRequestRequest
                {
                    DeliveryRequestId = seeded.DeliveryRequestId,
                    PlannedQty = 10m,
                    PlannedStartDate = new DateTime(2026, 10, 1),
                    PlannedCompletionDate = new DateTime(2026, 10, 3),
                    SchedulingDirection = ProductionSchedulingDirections.Forward,
                    DeliveryRequestRowVersion = seeded.RowVersion.ToArray()
                });
        }

        var taskA = Task.Run(CreateAsync);
        var taskB = Task.Run(CreateAsync);
        gate.Set();
        var results = await Task.WhenAll(taskA, taskB);

        var winners = results.Where(x => x.Succeeded).ToList();
        var losers = results.Where(x => !x.Succeeded).ToList();
        Assert.Single(winners);
        Assert.Single(losers);
        Assert.Equal(IvMasterErrorCode.Validation, losers[0].ErrorCode);

        await using var db = await host.Factory.CreateDbContextAsync();
        Assert.Single(await db.ProductionWorkOrders
            .Where(x => x.ProductCode == host.ProductCode)
            .ToListAsync());
        var allocations = await db.PrWorkOrderDemandAllocations
            .Where(x => x.DeliveryRequestId == seeded.DeliveryRequestId && x.IsActive)
            .ToListAsync();
        var allocation = Assert.Single(allocations);
        Assert.Equal(10m, allocation.AllocatedQty);
    }

    [Fact]
    public async Task Update_and_release_with_stale_tokens_never_partially_updates_or_releases()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var created = await host.CreateDraftAsync();
        Assert.True(created.Succeeded, created.Message);
        var detail = created.Data!;
        var staleVersion = detail.RowVersion.ToArray();
        staleVersion[0] ^= 0xFF;

        var raced = await host.CreateService().UpdateAndReleaseAsync(new ProductionWorkOrderUpdateAndReleaseRequest
        {
            WorkOrderNo = detail.WorkOrderNo,
            PlannedQty = detail.PlannedQty + 5m,
            SchedulingDirection = detail.SchedulingDirection,
            ScheduleAnchorDateTime = detail.ScheduleAnchorDateTime,
            Remark = "stale update and release",
            RowVersion = staleVersion,
            SnapshotRevision = detail.SnapshotRevision,
            SnapshotHash = detail.SnapshotHash,
            SourceProductDefinitionRevisionId = detail.SourceProductDefinitionRevisionId
        });

        Assert.False(raced.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, raced.ErrorCode);
        var reload = await host.CreateService().GetAsync(detail.WorkOrderNo);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, reload.Data!.Status);
        Assert.Equal(detail.PlannedQty, reload.Data.PlannedQty);
        Assert.Equal(detail.Remark, reload.Data.Remark);
        Assert.Equal(detail.SnapshotRevision, reload.Data.SnapshotRevision);
        Assert.Equal(detail.SnapshotHash, reload.Data.SnapshotHash);
    }

    [Fact]
    public async Task Two_releases_with_the_same_tokens_leave_exactly_one_released_order()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var created = await host.CreateDraftAsync();
        Assert.True(created.Succeeded, created.Message);
        var detail = created.Data!;
        var gate = new ManualResetEventSlim(false);

        async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> ReleaseAsync()
        {
            var sut = host.CreateService();
            gate.Wait();
            return await sut.ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
            {
                WorkOrderNo = detail.WorkOrderNo,
                RowVersion = detail.RowVersion,
                SnapshotRevision = detail.SnapshotRevision,
                SnapshotHash = detail.SnapshotHash,
                SourceProductDefinitionRevisionId = detail.SourceProductDefinitionRevisionId
            });
        }

        var taskA = Task.Run(ReleaseAsync);
        var taskB = Task.Run(ReleaseAsync);
        gate.Set();
        var results = await Task.WhenAll(taskA, taskB);

        var winners = results.Where(x => x.Succeeded).ToList();
        var losers = results.Where(x => !x.Succeeded).ToList();
        Assert.True(
            winners.Count == 1,
            "Expected one Release to succeed. Failures: "
            + string.Join(" | ", losers.Select(x => $"{x.ErrorCode}:{x.Message}")));
        Assert.Single(losers);
        var reload = await host.CreateService().GetAsync(detail.WorkOrderNo);
        Assert.Equal(ProductionWorkOrderStatuses.Released, reload.Data!.Status);
    }

    [Fact]
    public async Task Reopen_racing_new_material_issue_draft_lock_order_has_exclusive_outcome()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var created = await host.CreateDraftAsync();
        Assert.True(created.Succeeded, created.Message);
        var released = await host.CreateService().ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
        {
            WorkOrderNo = created.Data!.WorkOrderNo,
            RowVersion = created.Data.RowVersion,
            SnapshotRevision = created.Data.SnapshotRevision,
            SnapshotHash = created.Data.SnapshotHash,
            SourceProductDefinitionRevisionId = created.Data.SourceProductDefinitionRevisionId
        });
        Assert.True(released.Succeeded, released.Message);
        var detail = released.Data!;
        var gate = new ManualResetEventSlim(false);

        async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> ReopenAsync()
        {
            var sut = host.CreateService();
            gate.Wait();
            return await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
            {
                WorkOrderNo = detail.WorkOrderNo,
                RowVersion = detail.RowVersion,
                Reason = "SQL race reopen vs new MI draft"
            });
        }

        // Mirrors ProductionMaterialIssueService.Draft: lock Work Order first, then insert PostingLink.
        async Task<(bool Succeeded, string? Message)> SimulateNewMaterialIssueDraftAsync()
        {
            gate.Wait();
            await using var db = await host.Factory.CreateDbContextAsync();
            await using var tx = await db.Database.BeginTransactionAsync();
            try
            {
                var order = await db.ProductionWorkOrders
                    .FromSqlInterpolated($@"
                        SELECT *
                        FROM dbo.PrWorkOrder WITH (UPDLOCK, HOLDLOCK)
                        WHERE CompanyCode = {Company}
                          AND BranchCode = {Branch}
                          AND WorkOrderNo = {detail.WorkOrderNo}")
                    .SingleOrDefaultAsync();
                if (order is null)
                {
                    return (false, "Work Order was not found.");
                }

                if (order.Status is not (ProductionWorkOrderStatuses.Released or ProductionWorkOrderStatuses.InProgress))
                {
                    return (false, "Work Order status does not allow material issue.");
                }

                db.ProductionPostingLinks.Add(new ProductionPostingLink
                {
                    CompanyCode = order.CompanyCode,
                    BranchCode = order.BranchCode,
                    CommandType = ProductionPostingCommandTypes.MaterialIssuePost,
                    PostingRequestId = Guid.NewGuid().ToString("N"),
                    WorkOrderId = order.Uid,
                    InventoryBatchNo = Random.Shared.Next(200000, 299999),
                    SnapshotRevision = order.SnapshotRevision,
                    SnapshotHash = order.SnapshotHash,
                    Status = ProductionPostingLinkStatuses.Draft,
                    CreatedDate = DateTime.UtcNow,
                    CreatedBy = "race-mi"
                });
                await db.SaveChangesAsync();
                await tx.CommitAsync();
                return (true, null);
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync();
                return (false, ex.Message);
            }
        }

        var reopenTask = Task.Run(ReopenAsync);
        var miTask = Task.Run(SimulateNewMaterialIssueDraftAsync);
        gate.Set();
        await Task.WhenAll(reopenTask, miTask);

        var reopen = await reopenTask;
        var mi = await miTask;
        await using var verify = await host.Factory.CreateDbContextAsync();
        var order = await verify.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == detail.WorkOrderNo);
        var draftLinks = await verify.ProductionPostingLinks
            .Where(x => x.WorkOrderId == order.Uid && x.Status == ProductionPostingLinkStatuses.Draft)
            .ToListAsync();

        Assert.False(
            order.Status == ProductionWorkOrderStatuses.Draft && draftLinks.Count > 0,
            "Forbidden: Draft Work Order with an active Material Issue draft.");
        Assert.True(
            (reopen.Succeeded && !mi.Succeeded && order.Status == ProductionWorkOrderStatuses.Draft && draftLinks.Count == 0)
            || (!reopen.Succeeded
                && reopen.ErrorCode == IvMasterErrorCode.InUse
                && mi.Succeeded
                && order.Status == ProductionWorkOrderStatuses.Released
                && draftLinks.Count == 1),
            $"Unexpected race outcome. Reopen={reopen.ErrorCode}:{reopen.Message}; MI={(mi.Succeeded ? "ok" : mi.Message)}; Status={order.Status}; DraftLinks={draftLinks.Count}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Released_quick_edit_and_new_issue_draft_cannot_both_change_the_order(bool switchMachine)
    {
        var cs = TryResolveScratch();
        if (cs is null) return;

        await using var host = await Host.CreateAsync(cs);
        var machineCode = $"M{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
        var backupCode = $"B{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
        await host.EnableMachineRouteAsync(machineCode);
        var date = new DateTime(2026, 10, 1);
        int balanceId;
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            var componentCode = await db.PrDefBOMs.Where(x => x.BomHdrId == host.BomHdrId).Select(x => x.ICode).SingleAsync();
            var item = await db.IvStockMasters.SingleAsync(x => x.CompanyCode == Company && x.ICode == componentCode);
            item.StockControl = true;
            db.PrMachines.Add(new PrMachine { CompCode = Company, BranchCode = Branch, MachineCd = backupCode, ProcessCd = "FIN", Active = true });
            var balance = new IvBalLoc
            {
                CompanyCode = Company, BranchCode = Branch, ICode = componentCode, WhCode = "WH01", LocCode = "SITE",
                IStatus = IvItemStatuses.Active, StdQty = 120m, StdUom = "PCS", LotNo = string.Empty,
                TransDate = date.AddDays(-1)
            };
            db.IvBalLocs.Add(balance);
            await db.SaveChangesAsync();
            balanceId = balance.Id;
        }

        var workOrders = host.CreateService();
        var created = await workOrders.CreateAndReleaseAsync(host.DraftRequest());
        Assert.True(created.Succeeded, created.Message);
        var order = created.Data!;
        var operation = Assert.Single(order.Operations);
        var material = Assert.Single(order.Materials);
        var tenant = InventoryTenantTestHelper.CreateTenantContext(branch: Branch, location: "SITE");
        var clock = new FixedCurrentDateService(date);
        var access = ProductionLedgerTestFixture.Allow(MenuCodes.PlanningMaterialIssue);
        var issues = new ProductionMaterialIssueService(host.Factory, tenant, access, clock,
            new ProductionMaterialAllocationService(host.Factory, tenant, access, clock), new RunningNumberService(),
            new IvStockPostingRepository(), ProductionLedgerTestFixture.CreateInventoryPosting(host.Factory));
        var issueRequest = new ProductionMaterialIssueSaveRequest
        {
            WorkOrderNo = order.WorkOrderNo, WorkOrderOperationId = operation.Uid,
            SnapshotRevision = order.SnapshotRevision, SnapshotHash = order.SnapshotHash,
            ProductionQtyThisIssue = operation.PlannedOutputQty, TrxDateTime = date, RefNo = "AUTO",
            Lines =
            [
                new ProductionMaterialIssueLineRequest
                {
                    WorkOrderMaterialId = material.Uid,
                    IssueQty = material.RequiredQty,
                    Allocations = [new ProductionMaterialIssueAllocationRequest { FromBalLocId = balanceId, BaseQty = material.RequiredBaseQty }]
                }
            ]
        };
        var switchRequest = new ProductionWorkOrderMachineSwitchRequest
        {
            WorkOrderNo = order.WorkOrderNo, RowVersion = order.RowVersion, SnapshotRevision = order.SnapshotRevision,
            SnapshotHash = order.SnapshotHash, WorkOrderOperationId = operation.Uid, TargetMachineCode = backupCode,
            Reason = "Verify the issue and machine switch serialize"
        };
        var replaceRequest = new ProductionWorkOrderMaterialReplaceRequest
        {
            WorkOrderNo = order.WorkOrderNo, RowVersion = order.RowVersion, SnapshotRevision = order.SnapshotRevision,
            SnapshotHash = order.SnapshotHash, WorkOrderMaterialId = material.Uid,
            ReplacementComponentCode = material.ComponentCode, ComponentQtyPerParent = material.ComponentQtyPerParent + 1m,
            Reason = "Verify the issue and material replacement serialize"
        };
        if (switchMachine)
        {
            var preview = await workOrders.PreviewReleasedMachineSwitchAsync(switchRequest);
            Assert.True(preview.Succeeded, preview.Message);
            switchRequest.ReviewedSchedule = preview.Data!.ReviewToken;
        }

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var change = Task.Run(async () =>
        {
            await start.Task;
            return switchMachine ? await workOrders.SwitchMachineAsync(switchRequest) : await workOrders.ReplaceMaterialAsync(replaceRequest);
        });
        var save = Task.Run(async () => { await start.Task; return await issues.CreateAsync(issueRequest); });
        start.SetResult();
        await Task.WhenAll(change, save).WaitAsync(TimeSpan.FromSeconds(45));

        var changed = await change;
        var issue = await save;
        Assert.True(changed.Succeeded != issue.Succeeded,
            $"Exactly one command should succeed. Quick edit: {changed.Message}, issue: {issue.Message}");
        await using var verify = await host.Factory.CreateDbContextAsync();
        var live = await verify.ProductionWorkOrders.SingleAsync(x => x.Uid == order.Uid);
        var selectedMachine = await verify.ProductionWorkOrderMachines.SingleAsync(x => x.OperationId == operation.Uid && x.IsSelected);
        var liveMaterial = await verify.ProductionWorkOrderMaterials.SingleAsync(x => x.Uid == material.Uid);
        var draftLinks = await verify.ProductionPostingLinks.Where(x =>
            x.WorkOrderId == order.Uid && x.Status == ProductionPostingLinkStatuses.Draft).ToListAsync();
        if (issue.Succeeded)
        {
            Assert.Equal(IvMasterErrorCode.InUse, changed.ErrorCode);
            Assert.Equal(order.SnapshotRevision, live.SnapshotRevision);
            Assert.Equal(order.SnapshotHash, live.SnapshotHash);
            Assert.Equal(machineCode, selectedMachine.MachineCode);
            Assert.Equal(material.ComponentQtyPerParent, liveMaterial.ComponentQtyPerParent);
            Assert.Equal(live.SnapshotHash, Assert.Single(draftLinks).SnapshotHash);
        }
        else
        {
            Assert.Equal(IvMasterErrorCode.Concurrency, issue.ErrorCode);
            Assert.Equal(order.SnapshotRevision + 1, live.SnapshotRevision);
            Assert.Equal(switchMachine ? backupCode : machineCode, selectedMachine.MachineCode);
            Assert.Equal(switchMachine ? material.ComponentQtyPerParent : replaceRequest.ComponentQtyPerParent,
                liveMaterial.ComponentQtyPerParent);
            Assert.Empty(draftLinks);
        }
        Assert.Equal(ProductionWorkOrderStatuses.Released, live.Status);
        Assert.Equal(120m, (await verify.IvBalLocs.SingleAsync(x => x.Id == balanceId)).StdQty);
        Assert.False(await verify.ProductionMaterialMovements.AnyAsync(x => x.WorkOrderId == order.Uid));
    }

    [Fact]
    public async Task Released_material_replacement_does_not_redirect_a_competing_purchase_request()
    {
        var cs = TryResolveScratch();
        if (cs is null) return;

        await using var host = await Host.CreateAsync(cs);
        var replacement = $"RR{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.IvStockMasters.Add(new IvStockMaster
            {
                CompanyCode = Company, ICode = replacement, IDesc = "Replacement stock", StdUom = "PCS",
                StockControl = true, IsActive = true, MfgType = PrMfgTypes.Buy, DefWarehouse = "WH01"
            });
            await db.SaveChangesAsync();
        }
        var workOrders = host.CreateService();
        var released = await workOrders.CreateAndReleaseAsync(host.DraftRequest());
        Assert.True(released.Succeeded, released.Message);
        var order = released.Data!;
        var material = Assert.Single(order.Materials);

        var gate = new ProcurementWorkOrderLockGate();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(cs).AddInterceptors(gate).Options);
        var tenant = InventoryTenantTestHelper.CreateTenantContext(branch: Branch, location: "SITE");
        var clock = new FixedCurrentDateService(new DateTime(2026, 10, 1));
        var availability = new Mock<IProductionMaterialStockAvailabilityReader>(MockBehavior.Strict);
        var purchasing = new PoPrService(factory, tenant, ProductionLedgerTestFixture.Allow(MenuCodes.PurchaseRequisition),
            Mock.Of<IDocumentNumberingService>(), clock, new PoPrRepository(), Options.Create(new PoPrOptions()),
            Mock.Of<IPoPrAttachmentService>(), NullLogger<PoPrService>.Instance, TestDisabledProcurementApprovalGuard.Instance,
            materialAvailability: availability.Object);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var pr = purchasing.CreateFromWorkOrderMaterialAsync(new PoPrCreateFromWorkOrderMaterialRequest
        {
            WorkOrderMaterialId = material.Uid, RequestedBaseQty = material.RequiredBaseQty,
            ExpectedComponentCode = material.ComponentCode, ExpectedBaseUom = material.BaseUom
        }, deadline.Token);

        try
        {
            // Stop PR creation just before its parent lock. The replacement must be free to obtain
            // the material row while PR is waiting, then the PR must reject the stale shortage.
            await gate.WorkOrderLockRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var editDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var changed = await workOrders.ReplaceMaterialAsync(new ProductionWorkOrderMaterialReplaceRequest
            {
                WorkOrderNo = order.WorkOrderNo, RowVersion = order.RowVersion, SnapshotRevision = order.SnapshotRevision,
                SnapshotHash = order.SnapshotHash, WorkOrderMaterialId = material.Uid, ReplacementComponentCode = replacement,
                Reason = "Verify the material change wins before the PR lock"
            }, editDeadline.Token);
            Assert.True(changed.Succeeded, changed.Message);
        }
        finally
        {
            gate.Resume.TrySetResult();
        }

        var rejected = await pr;
        Assert.False(rejected.Succeeded);
        Assert.Equal(PoPrErrorKind.Concurrency, rejected.ErrorKind);
        Assert.Contains("Refresh the shortage", rejected.ErrorMessage, StringComparison.Ordinal);
        await using var verify = await host.Factory.CreateDbContextAsync();
        Assert.False(await verify.PoPrDetails.AnyAsync(x => x.WorkOrderMaterialId == material.Uid));
        Assert.Equal(replacement, (await verify.ProductionWorkOrderMaterials.SingleAsync(x => x.Uid == material.Uid)).ComponentCode);
    }

    private sealed class ProcurementWorkOrderLockGate : DbCommandInterceptor
    {
        public TaskCompletionSource WorkOrderLockRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("dbo.PrWorkOrder WITH (UPDLOCK,HOLDLOCK)", StringComparison.Ordinal))
            {
                WorkOrderLockRequested.TrySetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task Reopen_racing_existing_material_issue_draft_post_cannot_leave_draft_with_execution()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var created = await host.CreateDraftAsync();
        Assert.True(created.Succeeded, created.Message);
        var released = await host.CreateService().ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
        {
            WorkOrderNo = created.Data!.WorkOrderNo,
            RowVersion = created.Data.RowVersion,
            SnapshotRevision = created.Data.SnapshotRevision,
            SnapshotHash = created.Data.SnapshotHash,
            SourceProductDefinitionRevisionId = created.Data.SourceProductDefinitionRevisionId
        });
        Assert.True(released.Succeeded, released.Message);
        var detail = released.Data!;

        long linkId;
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == detail.WorkOrderNo);
            var link = new ProductionPostingLink
            {
                CompanyCode = order.CompanyCode,
                BranchCode = order.BranchCode,
                CommandType = ProductionPostingCommandTypes.MaterialIssuePost,
                PostingRequestId = Guid.NewGuid().ToString("N"),
                WorkOrderId = order.Uid,
                InventoryBatchNo = Random.Shared.Next(300000, 399999),
                SnapshotRevision = order.SnapshotRevision,
                SnapshotHash = order.SnapshotHash,
                Status = ProductionPostingLinkStatuses.Draft,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "seed-mi"
            };
            db.ProductionPostingLinks.Add(link);
            await db.SaveChangesAsync();
            linkId = link.Uid;
        }

        var gate = new ManualResetEventSlim(false);

        async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> ReopenAsync()
        {
            var sut = host.CreateService();
            gate.Wait();
            return await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
            {
                WorkOrderNo = detail.WorkOrderNo,
                RowVersion = detail.RowVersion,
                Reason = "SQL race reopen vs existing MI post"
            });
        }

        // Mirrors posting path dependency: lock existing PostingLink, then Work Order, then mutate.
        async Task<(bool Succeeded, string? Message)> SimulatePostExistingDraftAsync()
        {
            gate.Wait();
            await using var db = await host.Factory.CreateDbContextAsync();
            await using var tx = await db.Database.BeginTransactionAsync();
            try
            {
                var link = await db.ProductionPostingLinks
                    .FromSqlInterpolated($@"
                        SELECT *
                        FROM dbo.PrProductionPostingLink WITH (UPDLOCK, HOLDLOCK)
                        WHERE UID = {linkId}")
                    .SingleOrDefaultAsync();
                if (link is null || link.Status != ProductionPostingLinkStatuses.Draft)
                {
                    return (false, "Draft posting link was not available.");
                }

                var order = await db.ProductionWorkOrders
                    .FromSqlInterpolated($@"
                        SELECT *
                        FROM dbo.PrWorkOrder WITH (UPDLOCK, HOLDLOCK)
                        WHERE UID = {link.WorkOrderId}")
                    .SingleOrDefaultAsync();
                if (order is null)
                {
                    return (false, "Work Order was not found.");
                }

                if (order.Status == ProductionWorkOrderStatuses.Draft)
                {
                    return (false, "Work Order became Draft before post.");
                }

                link.Status = ProductionPostingLinkStatuses.Succeeded;
                link.CompletedDate = DateTime.UtcNow;
                order.Status = ProductionWorkOrderStatuses.InProgress;
                await db.SaveChangesAsync();
                await tx.CommitAsync();
                return (true, null);
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync();
                return (false, ex.Message);
            }
        }

        var reopenTask = Task.Run(ReopenAsync);
        var postTask = Task.Run(SimulatePostExistingDraftAsync);
        gate.Set();
        await Task.WhenAll(reopenTask, postTask);

        var reopen = await reopenTask;
        _ = await postTask;
        await using var verify = await host.Factory.CreateDbContextAsync();
        var latest = await verify.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == detail.WorkOrderNo);
        var linkStatus = await verify.ProductionPostingLinks
            .Where(x => x.Uid == linkId)
            .Select(x => x.Status)
            .SingleAsync();

        Assert.False(reopen.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, reopen.ErrorCode);
        Assert.NotEqual(ProductionWorkOrderStatuses.Draft, latest.Status);
        Assert.False(
            latest.Status == ProductionWorkOrderStatuses.Draft
            && linkStatus == ProductionPostingLinkStatuses.Succeeded,
            "Forbidden: Draft Work Order while material post succeeded.");
    }

    [Fact]
    public async Task Draft_header_update_racing_release_leaves_a_consistent_aggregate()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var created = await host.CreateDraftAsync();
        Assert.True(created.Succeeded, created.Message);
        var detail = created.Data!;
        var gate = new ManualResetEventSlim(false);

        async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> ReleaseAsync()
        {
            var sut = host.CreateService();
            gate.Wait();
            return await sut.ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
            {
                WorkOrderNo = detail.WorkOrderNo,
                RowVersion = detail.RowVersion,
                SnapshotRevision = detail.SnapshotRevision,
                SnapshotHash = detail.SnapshotHash,
                SourceProductDefinitionRevisionId = detail.SourceProductDefinitionRevisionId
            });
        }

        async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> UpdateAsync()
        {
            var sut = host.CreateService();
            gate.Wait();
            return await sut.UpdateDraftHeaderAsync(new ProductionWorkOrderHeaderUpdate
            {
                WorkOrderNo = detail.WorkOrderNo,
                PlannedQty = detail.PlannedQty,
                SchedulingDirection = detail.SchedulingDirection,
                ScheduleAnchorDateTime = detail.ScheduleAnchorDateTime,
                Remark = "race update",
                RowVersion = detail.RowVersion
            });
        }

        var releaseTask = Task.Run(ReleaseAsync);
        var updateTask = Task.Run(UpdateAsync);
        gate.Set();
        var results = await Task.WhenAll(releaseTask, updateTask);

        Assert.Equal(1, results.Count(x => x.Succeeded));
        Assert.Equal(1, results.Count(x => !x.Succeeded));

        var reload = await host.CreateService().GetAsync(detail.WorkOrderNo);
        Assert.True(reload.Succeeded, reload.Message);
        Assert.Contains(reload.Data!.Status, new[]
        {
            ProductionWorkOrderStatuses.Draft,
            ProductionWorkOrderStatuses.Released
        });
        if (reload.Data.Status == ProductionWorkOrderStatuses.Released)
        {
            Assert.Equal(detail.Remark, reload.Data.Remark);
        }
        else
        {
            Assert.Equal("race update", reload.Data.Remark);
        }
    }

    [Fact]
    public async Task Recalculate_advances_header_rowversion_exactly_once()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var created = await host.CreateDraftAsync();
        Assert.True(created.Succeeded, created.Message);
        var before = created.Data!;

        var recalculated = await host.CreateService().RecalculateDraftScheduleAsync(
            new ProductionWorkOrderRecalculateRequest
            {
                WorkOrderNo = before.WorkOrderNo,
                RowVersion = before.RowVersion,
                SnapshotRevision = before.SnapshotRevision,
                SnapshotHash = before.SnapshotHash
            });
        Assert.True(recalculated.Succeeded, recalculated.Message);
        Assert.False(before.RowVersion.SequenceEqual(recalculated.Data!.RowVersion));
        Assert.Equal(before.SnapshotRevision + 1, recalculated.Data.SnapshotRevision);

        var stale = await host.CreateService().RecalculateDraftScheduleAsync(
            new ProductionWorkOrderRecalculateRequest
            {
                WorkOrderNo = before.WorkOrderNo,
                RowVersion = before.RowVersion,
                SnapshotRevision = before.SnapshotRevision,
                SnapshotHash = before.SnapshotHash
            });
        Assert.False(stale.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, stale.ErrorCode);
    }

    [Fact]
    public async Task Exclusive_scheduling_lock_blocks_recalculate_with_source_busy()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var created = await host.CreateDraftAsync();
        Assert.True(created.Succeeded, created.Message);
        var detail = created.Data!;

        var previousTimeout = WorkOrderSchedulingLock.TimeoutMs;
        WorkOrderSchedulingLock.TimeoutMs = 1_000;
        try
        {
            await using var locker = await host.Factory.CreateDbContextAsync();
            await using var tx = await locker.Database.BeginTransactionAsync();
            await WorkOrderSchedulingLock.AcquireAsync(locker, Company, exclusive: true);

            var blocked = await host.CreateService().RecalculateDraftScheduleAsync(
                new ProductionWorkOrderRecalculateRequest
                {
                    WorkOrderNo = detail.WorkOrderNo,
                    RowVersion = detail.RowVersion,
                    SnapshotRevision = detail.SnapshotRevision,
                    SnapshotHash = detail.SnapshotHash
                });

            Assert.False(blocked.Succeeded);
            Assert.Contains(
                ProductionReadinessErrorCodes.SchedulingSourceBusy,
                blocked.Message,
                StringComparison.Ordinal);
            await tx.RollbackAsync();
        }
        finally
        {
            WorkOrderSchedulingLock.TimeoutMs = previousTimeout;
        }
    }

    [Fact]
    public async Task Failed_child_insert_rolls_back_the_aggregate()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var graph = await host.SeedHierarchyAsync(includeMachine: true, includeOperationLabour: false);

        await using var db = await host.Factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        db.ProductionWorkOrderMachines.Add(new ProductionWorkOrderMachine
        {
            OperationId = graph.OperationId,
            MachineCode = "MC-DUP",
            Priority = 2,
            IsSelected = true,
            ParallelMachineCount = 1,
            CycleQuantityMode = ProductionMachineCycleQuantityModes.Discrete,
            OutputPerCycle = 1m
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        await tx.RollbackAsync();

        await using var verify = await host.Factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.ProductionWorkOrderMachines.CountAsync(x => x.OperationId == graph.OperationId));
        Assert.True(await verify.ProductionWorkOrders.AnyAsync(x => x.Uid == graph.WorkOrderId));
    }

    [Fact]
    public async Task DeleteDraft_removes_a_sql_server_snapshot_graph_without_inventory_side_effects()
    {
        // Delete reuses the WorkOrder-first lifecycle lock used by Reopen and Material Issue.
        // A separate delete-vs-post race needs deterministic SQL transaction orchestration; the
        // existing race tests in this fixture cover that lock-order contract.
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        var graph = await host.SeedHierarchyAsync(includeMachine: true, includeOperationLabour: true);

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.ProductionWorkOrderMaterials.Add(
                ValidMaterial(graph, PrMaterialSupplySources.Purchased, producingRouteStepId: null));
            db.ProductionWorkOrderLabours.Add(new ProductionWorkOrderLabour
            {
                MachineId = graph.MachineId!.Value,
                LabourCode = "MACHLAB",
                RateBasis = ProductionLabourRateBases.PerOutputUnit,
                Rate = 1m,
                ContributesToPlan = true,
                PlannedAmount = 1m
            });
            db.ProductionWorkOrderResources.Add(new ProductionWorkOrderResource
            {
                OperationId = graph.OperationId,
                SequenceNo = 1,
                ResourceType = "MACHINE",
                ResourceCode = "MC01"
            });
            await db.SaveChangesAsync();
        }

        string workOrderNo;
        byte[] rowVersion;
        int inventoryBatchCount;
        int inventoryHistoryCount;
        int stockPostingCount;
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync(x => x.Uid == graph.WorkOrderId);
            workOrderNo = order.WorkOrderNo;
            rowVersion = order.RowVersion.ToArray();
            inventoryBatchCount = await db.IvTrxBatches.CountAsync();
            inventoryHistoryCount = await db.IvTrxHistories.CountAsync();
            stockPostingCount = await db.StockPostings.CountAsync();
        }

        var deleted = await host.CreateService().DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = workOrderNo,
            RowVersion = rowVersion
        });

        Assert.True(deleted.Succeeded, deleted.Message);
        Assert.Equal(workOrderNo, deleted.Data);

        await using var verify = await host.Factory.CreateDbContextAsync();
        Assert.False(await verify.ProductionWorkOrders.AnyAsync(x => x.Uid == graph.WorkOrderId));
        Assert.False(await verify.ProductionWorkOrderRouteSteps.AnyAsync(x => x.Uid == graph.RouteStepId));
        Assert.False(await verify.ProductionWorkOrderOperations.AnyAsync(x => x.Uid == graph.OperationId));
        Assert.False(await verify.ProductionWorkOrderMaterials.AnyAsync(x => x.WorkOrderId == graph.WorkOrderId));
        Assert.False(await verify.ProductionWorkOrderMachines.AnyAsync(x => x.Uid == graph.MachineId));
        Assert.False(await verify.ProductionWorkOrderLabours.AnyAsync(
            x => x.OperationId == graph.OperationId || x.MachineId == graph.MachineId));
        Assert.False(await verify.ProductionWorkOrderResources.AnyAsync(x => x.OperationId == graph.OperationId));
        Assert.False(await verify.ProductionAuditEvents.AnyAsync(x => x.WorkOrderId == graph.WorkOrderId));
        Assert.False(await verify.ProductionMaterialMovements.AnyAsync(x => x.WorkOrderId == graph.WorkOrderId));
        Assert.False(await verify.ProductionFinishedGoodLotOriginRows.AnyAsync(x => x.WorkOrderId == graph.WorkOrderId));
        Assert.Equal(inventoryBatchCount, await verify.IvTrxBatches.CountAsync());
        Assert.Equal(inventoryHistoryCount, await verify.IvTrxHistories.CountAsync());
        Assert.Equal(stockPostingCount, await verify.StockPostings.CountAsync());
    }

    // ── Machine capacity concurrency (plan §28) ───────────────────────────────────────────────

    [Fact]
    public async Task Concurrent_releases_on_the_same_machine_commit_no_overlapping_allocations()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        await host.EnableMachineRouteAsync("MC-RACE-RELEASE");

        var draftA = await host.CreateDraftAsync();
        var draftB = await host.CreateDraftAsync();
        Assert.True(draftA.Succeeded, draftA.Message);
        Assert.True(draftB.Succeeded, draftB.Message);

        var gate = new ManualResetEventSlim(false);
        async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> ReleaseAsync(ProductionWorkOrderDetail detail)
        {
            var sut = host.CreateService();
            gate.Wait();
            return await sut.ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
            {
                WorkOrderNo = detail.WorkOrderNo,
                RowVersion = detail.RowVersion,
                SnapshotRevision = detail.SnapshotRevision,
                SnapshotHash = detail.SnapshotHash,
                SourceProductDefinitionRevisionId = detail.SourceProductDefinitionRevisionId
            });
        }

        var taskA = Task.Run(() => ReleaseAsync(draftA.Data!));
        var taskB = Task.Run(() => ReleaseAsync(draftB.Data!));
        gate.Set();
        var results = await Task.WhenAll(taskA, taskB);

        // Both Drafts hold the same saved placement on one physical machine. The machine lock
        // serializes them; the loser revalidates under the winner's committed allocations and must
        // fail as MACHINE_CAPACITY_STALE rather than write a second overlapping reservation.
        var winner = results.SingleOrDefault(x => x.Succeeded);
        var loser = results.SingleOrDefault(x => !x.Succeeded);
        Assert.NotNull(winner);
        Assert.NotNull(loser);
        Assert.Equal(IvMasterErrorCode.Validation, loser.ErrorCode);
        Assert.Contains(ProductionReleaseErrorCodes.MachineCapacityStale, loser.Message, StringComparison.Ordinal);

        await AssertNoOverlappingActiveAllocationsAsync(host.Factory);
    }

    [Fact]
    public async Task Reopen_racing_release_into_freed_machine_capacity_leaves_a_consistent_state()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        await host.EnableMachineRouteAsync("MC-RACE-REOPEN");

        var first = await host.CreateService().CreateAndReleaseAsync(host.DraftRequest());
        Assert.True(first.Succeeded, first.Message);

        // Created after the first release: its saved placement conflicts with the live allocation.
        var secondDraft = await host.CreateDraftAsync();
        Assert.True(secondDraft.Succeeded, secondDraft.Message);

        var gate = new ManualResetEventSlim(false);

        async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> ReopenAsync()
        {
            var sut = host.CreateService();
            gate.Wait();
            return await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
            {
                WorkOrderNo = first.Data!.WorkOrderNo,
                RowVersion = first.Data.RowVersion,
                Reason = "release freed machine capacity race"
            });
        }

        async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> ReleaseSecondAsync()
        {
            var sut = host.CreateService();
            gate.Wait();
            return await sut.ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
            {
                WorkOrderNo = secondDraft.Data!.WorkOrderNo,
                RowVersion = secondDraft.Data.RowVersion,
                SnapshotRevision = secondDraft.Data.SnapshotRevision,
                SnapshotHash = secondDraft.Data.SnapshotHash,
                SourceProductDefinitionRevisionId = secondDraft.Data.SourceProductDefinitionRevisionId
            });
        }

        var reopenTask = Task.Run(ReopenAsync);
        var releaseTask = Task.Run(ReleaseSecondAsync);
        gate.Set();
        var reopen = await reopenTask;
        var released = await releaseTask;
        Assert.True(reopen.Succeeded, reopen.Message);

        await using var verify = await host.Factory.CreateDbContextAsync();
        var firstStored = await verify.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == first.Data!.WorkOrderNo);
        var secondStored = await verify.ProductionWorkOrders
            .SingleAsync(x => x.WorkOrderNo == secondDraft.Data!.WorkOrderNo);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, firstStored.Status);
        Assert.Empty(await verify.ProductionMachineScheduleAllocations
            .Where(x => x.WorkOrderId == firstStored.Uid)
            .ToListAsync());

        if (released.Succeeded)
        {
            Assert.Equal(ProductionWorkOrderStatuses.Released, secondStored.Status);
            Assert.NotEmpty(await verify.ProductionMachineScheduleAllocations
                .Where(x => x.WorkOrderId == secondStored.Uid)
                .ToListAsync());
        }
        else
        {
            Assert.Equal(IvMasterErrorCode.Validation, released.ErrorCode);
            Assert.Equal(ProductionWorkOrderStatuses.Draft, secondStored.Status);
            Assert.Empty(await verify.ProductionMachineScheduleAllocations
                .Where(x => x.WorkOrderId == secondStored.Uid)
                .ToListAsync());
        }

        await AssertNoOverlappingActiveAllocationsAsync(host.Factory);
    }

    [Fact]
    public async Task Release_racing_planner_reschedule_on_the_same_machine_stays_consistent()
    {
        var cs = TryResolveScratch();
        if (cs is null)
        {
            return;
        }

        await using var host = await Host.CreateAsync(cs);
        await host.EnableMachineRouteAsync("MC-RACE-RESCHEDULE");

        var first = await host.CreateService().CreateAndReleaseAsync(host.DraftRequest());
        Assert.True(first.Succeeded, first.Message);

        MachineScheduleRescheduleRequest request;
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders
                .Include(x => x.RouteSteps).ThenInclude(x => x.Operations).ThenInclude(x => x.Machines)
                .AsSplitQuery()
                .SingleAsync(x => x.WorkOrderNo == first.Data!.WorkOrderNo);
            var step = order.RouteSteps.Single();
            var operation = step.Operations.Single();
            var machine = operation.Machines.Single(x => x.IsSelected);
            request = new MachineScheduleRescheduleRequest
            {
                WorkOrderId = order.Uid,
                OperationId = operation.Uid,
                WorkOrderMachineId = machine.Uid,
                MachineCode = machine.MachineCode,
                RequestedStart = new DateTime(2026, 10, 5, 8, 0, 0),
                ExpectedWorkOrderScheduleRevision = order.ScheduleRevision,
                ExpectedWorkOrderRowVersion = order.RowVersion.ToArray(),
                ExpectedMachineScheduleRevision = machine.ScheduleRevision,
                ExpectedMachineRowVersion = machine.RowVersion.ToArray(),
                Reason = "race the release of a competing Work Order"
            };
        }

        var planner = host.CreateRescheduleService();
        var preview = await planner.PreviewRescheduleAsync(request);
        Assert.True(preview.Succeeded, preview.Message);
        Assert.True(
            preview.Data!.CanCommit,
            "Preview blockers: " + string.Join(" | ", preview.Data.Blockers));

        var commitRequest = new MachineScheduleRescheduleRequest
        {
            WorkOrderId = request.WorkOrderId,
            OperationId = request.OperationId,
            WorkOrderMachineId = request.WorkOrderMachineId,
            MachineCode = request.MachineCode,
            RequestedStart = request.RequestedStart,
            ExpectedWorkOrderScheduleRevision = request.ExpectedWorkOrderScheduleRevision,
            ExpectedWorkOrderRowVersion = request.ExpectedWorkOrderRowVersion,
            ExpectedMachineScheduleRevision = request.ExpectedMachineScheduleRevision,
            ExpectedMachineRowVersion = request.ExpectedMachineRowVersion,
            Reason = request.Reason,
            PreviewToken = preview.Data.PreviewToken
        };

        var secondDraft = await host.CreateDraftAsync();
        Assert.True(secondDraft.Succeeded, secondDraft.Message);

        var gate = new ManualResetEventSlim(false);
        async Task<IvMasterOperationResult<MachineScheduleRescheduleCommitResult>> CommitRescheduleAsync()
        {
            var service = host.CreateRescheduleService();
            gate.Wait();
            return await service.CommitRescheduleAsync(commitRequest);
        }

        async Task<IvMasterOperationResult<ProductionWorkOrderDetail>> ReleaseSecondAsync()
        {
            var sut = host.CreateService();
            gate.Wait();
            return await sut.ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
            {
                WorkOrderNo = secondDraft.Data!.WorkOrderNo,
                RowVersion = secondDraft.Data.RowVersion,
                SnapshotRevision = secondDraft.Data.SnapshotRevision,
                SnapshotHash = secondDraft.Data.SnapshotHash,
                SourceProductDefinitionRevisionId = secondDraft.Data.SourceProductDefinitionRevisionId
            });
        }

        var rescheduleTask = Task.Run(CommitRescheduleAsync);
        var releaseTask = Task.Run(ReleaseSecondAsync);
        gate.Set();
        var rescheduled = await rescheduleTask;
        var released = await releaseTask;

        // Whichever command wins the machine lock, the other must observe the committed evidence
        // and fail without writing a partial status/allocation mutation.
        Assert.True(rescheduled.Succeeded, rescheduled.Message);
        if (!released.Succeeded)
        {
            Assert.Equal(IvMasterErrorCode.Validation, released.ErrorCode);
        }

        await using var verify = await host.Factory.CreateDbContextAsync();
        var secondStored = await verify.ProductionWorkOrders
            .SingleAsync(x => x.WorkOrderNo == secondDraft.Data!.WorkOrderNo);
        Assert.Equal(
            released.Succeeded ? ProductionWorkOrderStatuses.Released : ProductionWorkOrderStatuses.Draft,
            secondStored.Status);

        await AssertNoOverlappingActiveAllocationsAsync(host.Factory);
    }

    [Fact]
    public async Task Concurrent_draft_commits_on_same_machine_serialize_and_reject_stale_loser()
    {
        var cs = TryResolveScratch();
        if (cs is null)
            return;

        await using var host = await Host.CreateAsync(cs);
        await host.EnableMachineRouteAsync("MC-DRAFT-RACE");

        var first = await host.CreateService().CreateAndReleaseAsync(host.DraftRequest());
        Assert.True(first.Succeeded, first.Message);

        var planner = host.CreatePlannerService();
        var boardResult = await planner.GetBoardAsync(new MachineSchedulePlannerQuery
        {
            WindowStart = new DateTime(2026, 10, 1),
            WindowEnd = new DateTime(2026, 10, 31)
        });
        Assert.True(boardResult.Succeeded, boardResult.Message);
        var job = Assert.Single(boardResult.Data!.Jobs, x => x.WorkOrderNo == first.Data!.WorkOrderNo);

        static MachineScheduleDraftRequest BuildDraftRequest(
            MachineSchedulePlannerBoard board,
            MachineSchedulePlannerJob target,
            DateTime requestedStart,
            string reason) => new()
        {
            BoardBaseFingerprint = board.BoardFingerprint,
            Commands =
            [
                new MachineScheduleDraftCommand
                {
                    Kind = MachineScheduleDraftCommandKind.Move,
                    WorkOrderId = target.WorkOrderId,
                    OperationId = target.OperationId,
                    WorkOrderMachineId = target.WorkOrderMachineId,
                    MachineCode = target.MachineCode,
                    WorkOrderNo = target.WorkOrderNo,
                    RequestedStart = requestedStart,
                    Reason = reason
                }
            ],
            ExpectedVersions =
            [
                new MachineScheduleDraftExpectedVersion
                {
                    WorkOrderId = target.WorkOrderId,
                    WorkOrderMachineId = target.WorkOrderMachineId,
                    ExpectedWorkOrderScheduleRevision = target.ScheduleRevision,
                    ExpectedWorkOrderRowVersion = target.WorkOrderRowVersion,
                    ExpectedMachineScheduleRevision = target.MachineScheduleRevision,
                    ExpectedMachineRowVersion = target.MachineRowVersion
                }
            ]
        };

        var reqA = BuildDraftRequest(boardResult.Data!, job, new DateTime(2026, 10, 5, 8, 0, 0), "Draft race A");
        var reqB = BuildDraftRequest(boardResult.Data!, job, new DateTime(2026, 10, 6, 8, 0, 0), "Draft race B");

        var advA = host.CreateAdvancedPlanningService();
        var advB = host.CreateAdvancedPlanningService();
        var prevA = await advA.PreviewDraftAsync(reqA);
        var prevB = await advB.PreviewDraftAsync(reqB);
        Assert.True(prevA.Succeeded && prevA.Data!.CanCommit, prevA.Message);
        Assert.True(prevB.Succeeded && prevB.Data!.CanCommit, prevB.Message);

        var gate = new ManualResetEventSlim(false);
        var taskA = Task.Run(async () =>
        {
            gate.Wait();
            return await host.CreateAdvancedPlanningService().CommitDraftAsync(
                reqA with { PreviewToken = prevA.Data.PreviewToken });
        });
        var taskB = Task.Run(async () =>
        {
            gate.Wait();
            return await host.CreateAdvancedPlanningService().CommitDraftAsync(
                reqB with { PreviewToken = prevB.Data.PreviewToken });
        });
        gate.Set();

        var results = await Task.WhenAll(taskA, taskB);
        var succeededCount = results.Count(x => x.Succeeded);
        Assert.Equal(1, succeededCount);
        var failed = Assert.Single(results, x => !x.Succeeded);
        Assert.Contains(failed.ErrorCode, new[] { IvMasterErrorCode.Concurrency, IvMasterErrorCode.Validation });

        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            var currentSets = await db.ProductionMachineScheduleSegmentSets
                .Where(x => x.WorkOrderMachineId == job.WorkOrderMachineId && x.IsCurrent)
                .CountAsync();
            Assert.True(currentSets <= 1, $"Expected at most one current segment set; found {currentSets}.");
        }
        await AssertNoOverlappingActiveAllocationsAsync(host.Factory);
    }

    [Fact]
    public async Task Draft_commit_racing_daily_production_post_serializes_cleanly()
    {
        var cs = TryResolveScratch();
        if (cs is null)
            return;

        await using var host = await Host.CreateAsync(cs);
        await host.EnableMachineRouteAsync("MC-DRAFT-DP-RACE");

        await using (var setupDb = await host.Factory.CreateDbContextAsync())
        {
            if (!await setupDb.IvWarehouses.AnyAsync(x => x.CompanyCode == Company && x.BranchCode == Branch && x.WarehouseCode == "WH01"))
            {
                setupDb.IvWarehouses.Add(new IvWarehouse
                {
                    CompanyCode = Company,
                    BranchCode = Branch,
                    WarehouseCode = "WH01",
                    WarehouseDesc = "Main",
                    IsActive = true
                });
                await setupDb.SaveChangesAsync();
            }
            await ProductionLedgerTestFixture.SeedActiveEpochAsync(setupDb, company: Company, branch: Branch);
        }

        var first = await host.CreateService().CreateAndReleaseAsync(host.DraftRequest());
        Assert.True(first.Succeeded, first.Message);

        // Seed a verified MATERIAL_IN production pool so Daily Production Post exercises
        // the real ProductionWorkOrderExecutionLock race instead of failing on zero balance.
        await using (var poolDb = await host.Factory.CreateDbContextAsync())
        {
            var woId = first.Data!.Uid;
            var woMaterials = await poolDb.ProductionWorkOrderMaterials
                .AsNoTracking()
                .Where(x => x.WorkOrderId == woId)
                .ToListAsync();
            foreach (var mat in woMaterials)
            {
                var balLot = new ProductionBalLot
                {
                    CompanyCode = Company,
                    BranchCode = Branch,
                    Kind = ProductionBalLotKinds.MaterialIn,
                    ItemCode = mat.ComponentCode,
                    Description = mat.ComponentDescription,
                    Qty = mat.RequiredQty,
                    Uom = mat.RequiredUom ?? "PCS",
                    BaseQty = mat.RequiredBaseQty,
                    BaseUom = mat.BaseUom ?? "PCS",
                    ConversionFactorToBase = mat.ConversionFactorToBase,
                    TotalCost = mat.RequiredBaseQty * 10m,
                    AverageUnitCost = 10m,
                    WorkOrderId = woId,
                    WorkOrderNo = first.Data.WorkOrderNo,
                    WorkOrderMaterialId = mat.Uid,
                    WarehouseCode = mat.WarehouseCode ?? "WH01",
                    LocationCode = mat.LocationCode ?? "SITE",
                    LotNo = "RACE-LOT-1",
                    LastMovementDate = new DateTime(2026, 9, 30)
                };
                poolDb.ProductionBalLots.Add(balLot);
                await poolDb.SaveChangesAsync();
                poolDb.ProductionPoolValuationRows.Add(new ProductionPoolValuation
                {
                    ProductionBalLotId = balLot.Uid,
                    Generation = 1,
                    Status = ProductionPoolValuationService.Verified,
                    TrackedBaseQty = balLot.BaseQty,
                    TrackedValue = balLot.TotalCost
                });
            }
            await poolDb.SaveChangesAsync();
        }

        var planner = host.CreatePlannerService();
        var boardResult = await planner.GetBoardAsync(new MachineSchedulePlannerQuery
        {
            WindowStart = new DateTime(2026, 10, 1),
            WindowEnd = new DateTime(2026, 10, 31)
        });
        Assert.True(boardResult.Succeeded, boardResult.Message);
        var job = Assert.Single(boardResult.Data!.Jobs, x => x.WorkOrderNo == first.Data!.WorkOrderNo);

        var draftReq = new MachineScheduleDraftRequest
        {
            BoardBaseFingerprint = boardResult.Data!.BoardFingerprint,
            Commands =
            [
                new MachineScheduleDraftCommand
                {
                    Kind = MachineScheduleDraftCommandKind.Move,
                    WorkOrderId = job.WorkOrderId,
                    OperationId = job.OperationId,
                    WorkOrderMachineId = job.WorkOrderMachineId,
                    MachineCode = job.MachineCode,
                    WorkOrderNo = job.WorkOrderNo,
                    RequestedStart = new DateTime(2026, 10, 7, 8, 0, 0),
                    Reason = "Race DP Post"
                }
            ],
            ExpectedVersions =
            [
                new MachineScheduleDraftExpectedVersion
                {
                    WorkOrderId = job.WorkOrderId,
                    WorkOrderMachineId = job.WorkOrderMachineId,
                    ExpectedWorkOrderScheduleRevision = job.ScheduleRevision,
                    ExpectedWorkOrderRowVersion = job.WorkOrderRowVersion,
                    ExpectedMachineScheduleRevision = job.MachineScheduleRevision,
                    ExpectedMachineRowVersion = job.MachineRowVersion
                }
            ]
        };

        var adv = host.CreateAdvancedPlanningService();
        var preview = await adv.PreviewDraftAsync(draftReq);
        Assert.True(preview.Succeeded && preview.Data!.CanCommit, preview.Message);

        var dailyProduction = ProductionLedgerTestFixture.CreateProductionOutputService(
            host.Factory, startingSequence: Random.Shared.Next(10_000, 900_000));
        var createDp = await dailyProduction.CreateAsync(new ProductionOutputCreateRequest
        {
            WorkOrderOperationId = job.OperationId,
            CreateRequestId = Guid.NewGuid().ToString("N"),
            ProductionDate = new DateTime(2026, 10, 1),
            GoodQty = 1m,
            OutputLotNo = "DP-DRAFT-RACE"
        });
        Assert.True(createDp.Succeeded, createDp.Message);

        var gate = new ManualResetEventSlim(false);
        var commitTask = Task.Run(async () =>
        {
            gate.Wait();
            return await host.CreateAdvancedPlanningService().CommitDraftAsync(
                draftReq with { PreviewToken = preview.Data.PreviewToken });
        });
        var postTask = Task.Run(async () =>
        {
            gate.Wait();
            return await dailyProduction.PostAsync(createDp.Data!.Uid);
        });
        gate.Set();

        await Task.WhenAll(commitTask, postTask);
        var postResult = await postTask;
        var commitResult = await commitTask;

        Assert.True(postResult.Succeeded, postResult.Message);
        if (!commitResult.Succeeded)
        {
            Assert.Contains(commitResult.ErrorCode, new[] { IvMasterErrorCode.Concurrency, IvMasterErrorCode.Validation });
        }

        await using (var verifyDb = await host.Factory.CreateDbContextAsync())
        {
            var wo = await verifyDb.ProductionWorkOrders.AsNoTracking().SingleAsync(x => x.Uid == first.Data!.Uid);
            Assert.Equal(1m, wo.GoodQty);
            Assert.Equal(9m, wo.RemainingQty);
            if (commitResult.Succeeded)
            {
                Assert.True(wo.ScheduleRevision >= 1, "A winning draft commit must persist its ScheduleRevision increment.");
            }
        }
        await AssertNoOverlappingActiveAllocationsAsync(host.Factory);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Plan §28 post-condition: no two committed active positive allocations may overlap on
    /// CompanyCode + MachineCode. Half-open adjacency is allowed.
    /// </summary>
    private static async Task AssertNoOverlappingActiveAllocationsAsync(IDbContextFactory<AppDbContext> factory)
    {
        await using var db = await factory.CreateDbContextAsync();
        var allocations = await db.ProductionMachineScheduleAllocations
            .AsNoTracking()
            .OrderBy(x => x.CompanyCode)
            .ThenBy(x => x.MachineCode)
            .ThenBy(x => x.StartDateTime)
            .ToListAsync();

        foreach (var group in allocations.GroupBy(x => (x.CompanyCode, Machine: x.MachineCode.Trim().ToUpperInvariant())))
        {
            var ordered = group.OrderBy(x => x.StartDateTime).ThenBy(x => x.EndDateTime).ToList();
            for (var i = 1; i < ordered.Count; i++)
            {
                Assert.True(
                    ordered[i].StartDateTime >= ordered[i - 1].EndDateTime,
                    $"Active allocations overlap on {group.Key.CompanyCode}/{group.Key.Machine}: "
                    + $"[{ordered[i - 1].StartDateTime:O}..{ordered[i - 1].EndDateTime:O}] and "
                    + $"[{ordered[i].StartDateTime:O}..{ordered[i].EndDateTime:O}].");
            }
        }
    }

    private static ProductionWorkOrderMaterial ValidMaterial(
        HierarchyIds graph,
        string supplySource,
        long? producingRouteStepId) => new()
    {
        WorkOrderId = graph.WorkOrderId,
        WorkOrderOperationId = graph.OperationId,
        LineNo = Random.Shared.Next(1, 1_000_000),
        BomPath = "/RM001",
        ComponentCode = "RM001",
        MfgType = PrMfgTypes.Buy,
        ComponentQtyPerParent = 1m,
        BomOutputQty = 1m,
        ScrapPercent = 0m,
        Tolerance = 0m,
        IssueMethod = PrMaterialIssueMethods.Manual,
        SupplySource = supplySource,
        RequiredQty = 1m,
        RequiredBaseQty = 1m,
        ConversionFactorToBase = 1m,
        ProducingRouteStepId = producingRouteStepId
    };

    private static string RootMessage(Exception ex)
    {
        var current = ex;
        while (current.InnerException is not null)
        {
            current = current.InnerException;
        }

        return current.Message;
    }

    private sealed class NameRow
    {
        public string Value { get; set; } = string.Empty;
    }

    private sealed class CascadeRow
    {
        public string Name { get; set; } = string.Empty;
        public string DeleteAction { get; set; } = string.Empty;
    }

    private sealed record HierarchyIds(
        long WorkOrderId,
        long RouteStepId,
        long OperationId,
        long? MachineId,
        int StageSequence);

    private sealed class Host : IAsyncDisposable
    {
        private Host(
            IDbContextFactory<AppDbContext> factory,
            string productCode,
            long bomHdrId)
        {
            Factory = factory;
            ProductCode = productCode;
            BomHdrId = bomHdrId;
        }

        public IDbContextFactory<AppDbContext> Factory { get; }
        public string ProductCode { get; }
        public long BomHdrId { get; }

        public static async Task<Host> CreateAsync(string connectionString)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connectionString).Options;
            IDbContextFactory<AppDbContext> factory = new TestDbContextFactory(options);

            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
            }

            var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var productCode = "WO" + suffix;
            var componentCode = "RM" + suffix;

            long bomHdrId;
            await using (var db = await factory.CreateDbContextAsync())
            {
                if (!await db.IvWarehouses.AnyAsync(x =>
                        x.CompanyCode == Company && x.BranchCode == Branch && x.WarehouseCode == "WH01"))
                {
                    db.IvWarehouses.Add(new IvWarehouse
                    {
                        CompanyCode = Company,
                        BranchCode = Branch,
                        WarehouseCode = "WH01",
                        WarehouseDesc = "Main",
                        IsActive = true
                    });
                }

                db.IvStockMasters.AddRange(
                    new IvStockMaster
                    {
                        CompanyCode = Company,
                        ICode = productCode,
                        IDesc = "WO SQL finished",
                        StdUom = "PCS",
                        MfgType = PrMfgTypes.Make,
                        DefWarehouse = "WH01",
                        IsActive = true
                    },
                    new IvStockMaster
                    {
                        CompanyCode = Company,
                        ICode = componentCode,
                        IDesc = "WO SQL component",
                        StdUom = "PCS",
                        MfgType = PrMfgTypes.Buy,
                        DefWarehouse = "WH01",
                        IsActive = true
                    });

                if (!await db.PrWorkCentres.AnyAsync(x => x.CompCode == Company && x.WrkCtrCd == "WC01"))
                {
                    db.PrWorkCentres.Add(new PrWorkCentre
                    {
                        CompCode = Company,
                        WrkCtrCd = "WC01",
                        WrkCtrDes = "Centre"
                    });
                }

                if (!await db.PrProcesses.AnyAsync(x => x.CompCode == Company && x.ProcessCd == "FIN"))
                {
                    db.PrProcesses.Add(new PrProcess
                    {
                        CompCode = Company,
                        ProcessCd = "FIN",
                        ProcessDes = "Finish",
                        WorkCentre = "WC01"
                    });
                }

                var operationKey = Guid.NewGuid();
                var header = new PrBomHdr
                {
                    CompanyCode = Company,
                    ProdCode = productCode,
                    DefinitionCode = PrProductDefinitionCodes.Standard,
                    DefinitionName = PrProductDefinitionCodes.StandardName,
                    IsDefaultDefinition = true,
                    Version = 1,
                    Status = PrBomStatuses.Active,
                    EffectiveFrom = new DateTime(2026, 1, 1),
                    BaseQty = 1m,
                    BaseUom = "PCS",
                    BranchCode = Branch,
                    LocationCode = "SITE"
                };
                var operation = new PrBomOperation
                {
                    CompanyCode = Company,
                    WorkCentreCode = "WC01",
                    OutputItemCode = productCode,
                    CentralSequence = 10,
                    OperationCode = "FIN",
                    ProcessSequence = 10,
                    ProcessType = PrProcessTypes.Manual,
                    StandardDurationMinutes = 30m,
                    IsFinalOperation = true,
                    OutputBaseQty = 1m,
                    OutputUom = "PCS",
                    OperationKey = operationKey
                };
                var step = new PrBomRouteStep
                {
                    CompanyCode = Company,
                    WorkCentreCode = "WC01",
                    StageSequence = 10,
                    OutputItemCode = productCode,
                    OutputType = PrRouteOutputTypes.FinishedGoods,
                    StandardOutputQty = 1m,
                    OutputUom = "PCS",
                    Operations = { operation }
                };
                header.RouteSteps.Add(step);
                header.Operations.Add(operation);
                header.Lines.Add(new PrDefBOM
                {
                    CompanyCode = Company,
                    ProdCode = productCode,
                    ICode = componentCode,
                    IName = "Component",
                    StdQty = 1m,
                    StdUom = "PCS",
                    SeqNo = 1,
                    Warehouse = "WH01",
                    BranchCode = Branch,
                    LocationCode = "SITE",
                    OperationKey = operationKey,
                    Operation = operation
                });
                db.PrBomHdrs.Add(header);
                await db.SaveChangesAsync();
                bomHdrId = header.Uid;
            }

            return new Host(factory, productCode, bomHdrId);
        }

        public ProductionWorkOrderDraftRequest DraftRequest() => new()
        {
            ProductCode = ProductCode,
            PlannedQty = 10m,
            DefinitionCode = PrProductDefinitionCodes.Standard,
            PlannedStartDate = new DateTime(2026, 10, 1, 8, 0, 0),
            PlannedCompletionDate = new DateTime(2026, 10, 3, 17, 0, 0),
            SchedulingDirection = ProductionSchedulingDirections.Forward,
            SourceType = ProductionSourceTypes.Manual,
            Remark = "SQL Server concurrency"
        };

        public async Task<(long DeliveryRequestId, byte[] RowVersion)> SeedDeliveryRequestAsync()
        {
            await using var db = await Factory.CreateDbContextAsync();
            var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var soNo = "SO-DR-" + suffix;
            var so = new SaSo
            {
                CompanyCode = Company,
                BranchCode = Branch,
                SoNo = soNo,
                CustRel = 1,
                IsCurrent = true,
                LastCustRel = 1,
                SoDate = new DateTime(2026, 9, 1),
                Status = SaSoStatuses.New,
                FulfillmentStatus = "NONE",
                BillingStatus = "NONE",
                CustCode = "CUST-" + suffix,
                CurrRate = 1m
            };
            so.Details.Add(new SaSoDetail
            {
                CompanyCode = Company,
                BranchCode = Branch,
                SoNo = soNo,
                CustRel = 1,
                Line = 1,
                ICode = ProductCode,
                IDesc = "WO SQL finished",
                StdQty = 10m,
                StdUom = "PCS",
                DeliveryDate = new DateTime(2026, 10, 1)
            });

            var request = new SaDeliveryRequest
            {
                CompanyCode = Company,
                BranchCode = Branch,
                DeliveryRequestNo = "DR-SQL-" + suffix,
                ProductCode = ProductCode,
                ProductDescription = "WO SQL finished",
                ProductionUom = "PCS",
                RequestedQty = 10m,
                RequiredDate = new DateTime(2026, 10, 1),
                DefinitionCode = PrProductDefinitionCodes.Standard,
                Status = SaDeliveryRequestStatuses.Released,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "sql-test"
            };
            request.Sources.Add(new SaDeliveryRequestSource
            {
                CompanyCode = Company,
                BranchCode = Branch,
                SoNo = soNo,
                CustRel = 1,
                SoLine = 1,
                ProductCode = ProductCode,
                SourceUom = "PCS",
                ProductionUom = "PCS",
                SourceQty = 10m,
                AllocatedProductionQty = 10m,
                CustomerCode = so.CustCode,
                IsActive = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "sql-test"
            });

            db.SaSos.Add(so);
            db.SaDeliveryRequests.Add(request);
            await db.SaveChangesAsync();
            return (request.Uid, request.RowVersion.ToArray());
        }

        public ProductionWorkOrderService CreateService(bool releaseEnabled = true, bool remainingMaterialEnabled = false,
            bool canViewCost = true)
        {
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(
                    MenuCodes.PlanningWorkOrder,
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            access.Setup(x => x.CanAsync(MenuCodes.PlanningWorkOrder, PermissionCodes.ViewCost, It.IsAny<CancellationToken>()))
                .ReturnsAsync(canViewCost);

            var productAccess = new Mock<IAccessRightService>();
            productAccess.Setup(x => x.CanAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

            var tenant = InventoryTenantTestHelper.CreateTenantContext(branch: Branch, location: "SITE");
            var explosion = new BomExplosionService(Factory, tenant, productAccess.Object);
            var uom = new IvUomConversionService(Factory);
            var quantities = new WorkOrderQuantityCalculator(uom);
            return new ProductionWorkOrderService(
                Factory,
                tenant,
                access.Object,
                new RunningNumberService(),
                explosion,
                new FakeProductionCalendarScheduleDataLoader(),
                new WorkOrderSnapshotBuilder(Factory, new ProductDefinitionSnapshotLoader(Factory), quantities),
                quantities,
                new WorkOrderScheduleCalculator(new AlwaysOpenWorkOrderCalendarProvider()),
                new WorkOrderReadinessValidator(),
                Options.Create(new ProductionWorkOrderOptions
                {
                    ReleaseEnabled = releaseEnabled, RemainingMaterialChangesEnabled = remainingMaterialEnabled
                }),
                new FixedCurrentDateService(new DateTime(2026, 10, 1), new DateTime(2026, 10, 1, 12, 0, 0)));
        }

        public Task<IvMasterOperationResult<ProductionWorkOrderDetail>> CreateDraftAsync() =>
            CreateService().CreateDraftAsync(DraftRequest());

        /// <summary>
        /// Converts the seeded definition's only operation into a machine operation with one
        /// positive-duration option, so Release must reserve physical capacity on that machine.
        /// </summary>
        public async Task EnableMachineRouteAsync(string machineCode, string? alternateMachineCode = null)
        {
            await using var db = await Factory.CreateDbContextAsync();
            var header = await db.PrBomHdrs
                .Include(x => x.RouteSteps).ThenInclude(x => x.Operations).ThenInclude(x => x.Machines)
                .AsSplitQuery()
                .SingleAsync(x => x.Uid == BomHdrId);
            var operation = header.RouteSteps.SelectMany(x => x.Operations).First();
            operation.ProcessType = PrProcessTypes.Machine;
            operation.StandardDurationMinutes = 0m;
            operation.Machines.Add(new PrBomMachineOption
            {
                MachineCode = machineCode,
                MachineDescription = "SQL capacity race machine",
                IsPrimary = true,
                Priority = 1,
                CycleSeconds = 30m,
                OutputPerCycle = 1m,
                MachineRatePerHour = alternateMachineCode is null ? 0m : 120m,
                ParallelMachineCount = 1,
                RowVersion = [1]
            });
            if (alternateMachineCode is not null)
            {
                operation.Machines.Add(new PrBomMachineOption
                {
                    MachineCode = alternateMachineCode,
                    MachineDescription = "SQL capacity alternate",
                    IsPrimary = false,
                    Priority = 2,
                    CycleSeconds = 60m,
                    OutputPerCycle = 1m,
                    MachineRatePerHour = 240m,
                    ParallelMachineCount = 1,
                    RowVersion = [1]
                });
            }
            await db.SaveChangesAsync();
        }

        public MachineScheduleRescheduleService CreateRescheduleService()
        {
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(
                    MenuCodes.PlanningMachineSchedulePlanner,
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

            var readiness = new Mock<IMachineSchedulePlannerReadinessService>();
            readiness.Setup(x => x.GetReadinessAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MachineSchedulePlannerReadiness { IsWriteReady = true });

            return new MachineScheduleRescheduleService(
                Factory,
                InventoryTenantTestHelper.CreateTenantContext(branch: Branch, location: "SITE"),
                access.Object,
                readiness.Object,
                new FakeProductionCalendarScheduleDataLoader(),
                new AlwaysOpenWorkOrderCalendarProvider());
        }

        public MachineSchedulePlannerService CreatePlannerService()
        {
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(
                    MenuCodes.PlanningMachineSchedulePlanner,
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var readiness = new Mock<IMachineSchedulePlannerReadinessService>();
            readiness.Setup(x => x.GetReadinessAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MachineSchedulePlannerReadiness
                {
                    IsWriteReady = true,
                    WriteSettingEnabled = true,
                    AllocationSchemaReady = true,
                    ActiveAllocationBackfillComplete = true
                });
            return new MachineSchedulePlannerService(
                Factory,
                InventoryTenantTestHelper.CreateTenantContext(branch: Branch, location: "SITE"),
                access.Object,
                readiness.Object);
        }

        public MachineScheduleAdvancedPlanningService CreateAdvancedPlanningService(bool moveRemainingEnabled = false,
            IProductionCalendarScheduleDataLoader? calendars = null, string branch = Branch)
        {
            var access = new Mock<IAccessRightService>();
            access.Setup(x => x.CanAsync(
                    MenuCodes.PlanningMachineSchedulePlanner,
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var settings = new Mock<IAppSettingService>();
            settings.Setup(x => x.GetFlagAsync(
                    AppSettingModules.Planning,
                    AppSettingCatalogue.PlanningKeys.MachineScheduleSegmentWriteEnabled,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            settings.Setup(x => x.GetFlagAsync(AppSettingModules.Planning,
                    AppSettingCatalogue.PlanningKeys.MachineScheduleMoveRemainingEnabled, It.IsAny<CancellationToken>()))
                .ReturnsAsync(moveRemainingEnabled);
            var readiness = new Mock<IMachineSchedulePlannerReadinessService>();
            readiness.Setup(x => x.GetReadinessAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MachineSchedulePlannerReadiness
                {
                    IsWriteReady = true,
                    WriteSettingEnabled = true,
                    AllocationSchemaReady = true,
                    ActiveAllocationBackfillComplete = true
                });
            return new MachineScheduleAdvancedPlanningService(
                Factory,
                InventoryTenantTestHelper.CreateTenantContext(branch: branch, location: "SITE"),
                access.Object,
                settings.Object,
                readiness.Object,
                calendars ?? new FakeProductionCalendarScheduleDataLoader(),
                new AlwaysOpenWorkOrderCalendarProvider(),
                new ProductionMachineCapacityService(Factory),
                new IvUomConversionService(Factory));
        }

        public async Task<HierarchyIds> SeedHierarchyAsync(bool includeMachine, bool includeOperationLabour)
        {
            await using var db = await Factory.CreateDbContextAsync();
            var order = new ProductionWorkOrder
            {
                CompanyCode = Company,
                BranchCode = Branch,
                LocationCode = "SITE",
                WorkOrderNo = "WO-SQL-" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(),
                SnapshotRevision = 1,
                SnapshotHash = new string('a', 64),
                DefinitionEffectiveDate = new DateTime(2026, 9, 28),
                ProductCode = ProductCode,
                OutputUom = "PCS",
                SourceBomHdrId = BomHdrId,
                SourceBomVersion = 1,
                BomBaseQty = 1m,
                BomBaseUom = "PCS",
                PlannedQty = 10m,
                RemainingQty = 10m,
                PlannedStartDateTime = new DateTime(2026, 10, 1, 8, 0, 0),
                PlannedCompletionDateTime = new DateTime(2026, 10, 1, 17, 0, 0),
                SchedulingDirection = ProductionSchedulingDirections.Forward,
                Status = ProductionWorkOrderStatuses.Draft,
                SourceType = ProductionSourceTypes.Manual,
                SnapshotFormatVersion = ProductionSnapshotFormatVersions.Current,
                SnapshotHashVersion = ProductionSnapshotHashVersions.Current,
                IsLegacySnapshot = false,
                ScheduleAnchorDateTime = new DateTime(2026, 10, 1, 8, 0, 0)
            };

            var step = new ProductionWorkOrderRouteStep
            {
                StageSequence = 10,
                WorkCentreCode = "WC01",
                OutputItemCode = ProductCode,
                OutputBaseQty = 1m,
                PlannedQty = 10m,
                OutputUom = "PCS",
                SourceRouteStepKey = Guid.NewGuid()
            };
            var operation = new ProductionWorkOrderOperation
            {
                SequenceNo = 10,
                ProcessSequence = 10,
                ProcessType = includeMachine ? PrProcessTypes.Machine : PrProcessTypes.Manual,
                OperationCode = "FIN",
                StandardDurationMinutes = includeMachine ? 0m : 30m,
                IsFinalOperation = true,
                PlannedQty = 10m,
                PlannedOutputQty = 10m,
                PlannedOutputUom = "PCS",
                SourceOperationKey = Guid.NewGuid()
            };
            step.Operations.Add(operation);
            order.RouteSteps.Add(step);
            order.Operations.Add(operation);

            ProductionWorkOrderMachine? machine = null;
            if (includeMachine)
            {
                machine = new ProductionWorkOrderMachine
                {
                    MachineCode = "MC01",
                    Priority = 1,
                    IsDefault = true,
                    IsSelected = true,
                    ParallelMachineCount = 1,
                    CycleQuantityMode = ProductionMachineCycleQuantityModes.Discrete,
                    OutputPerCycle = 1m,
                    SourceMachineKey = Guid.NewGuid()
                };
                operation.Machines.Add(machine);
            }

            if (includeOperationLabour)
            {
                operation.Labours.Add(new ProductionWorkOrderLabour
                {
                    LabourCode = "OPLAB",
                    RateBasis = ProductionLabourRateBases.PerOutputUnit,
                    Rate = 1m,
                    ContributesToPlan = true,
                    PlannedAmount = 1m,
                    SourceLabourKey = Guid.NewGuid()
                });
            }

            db.ProductionWorkOrders.Add(order);
            await db.SaveChangesAsync();

            return new HierarchyIds(
                order.Uid,
                step.Uid,
                operation.Uid,
                machine?.Uid,
                step.StageSequence);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
