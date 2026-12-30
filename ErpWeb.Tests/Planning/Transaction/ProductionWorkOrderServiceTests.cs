using ErpWeb.Core.Inventory;
using ErpWeb.Core.Lookups;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Numbering;
using ErpWeb.Core.Planning;
using ErpWeb.Core.Production;
using ErpWeb.Core.Sales;
using ErpWeb.Core.Services;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Inventory;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Model.Entities.Sales;
using ErpWeb.Model.Repositories.Inventory;
using ErpWeb.Tests.Production.Transaction;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ErpWeb.Tests.Planning.Transaction;
[Trait(TestCategories.Name, TestCategories.Planning)]
public sealed class ProductionWorkOrderServiceTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection;
    private readonly IDbContextFactory<AppDbContext> _factory;

    public ProductionWorkOrderServiceTests()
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
        db.IvStockMasters.AddRange(
            Stock("DEMO", "FG001", "Finished Good", "PCS", PrMfgTypes.Make),
            Stock("DEMO", "RM001", "Raw Material", "KG", PrMfgTypes.Buy));

        var header = new PrBomHdr
        {
            CompanyCode = "DEMO",
            ProdCode = "FG001",
            DefinitionCode = PrProductDefinitionCodes.Standard,
            DefinitionName = PrProductDefinitionCodes.StandardName,
            IsDefaultDefinition = true,
            Version = 3,
            Status = PrBomStatuses.Active,
            EffectiveFrom = new DateTime(2026, 1, 1),
            BaseQty = 5m,
            BaseUom = "PCS",
            BranchCode = "HQ",
            LocationCode = "SITE",
            RowVersion = [1]
        };
        header.Lines.Add(new PrDefBOM
        {
            CompanyCode = "DEMO",
            ProdCode = "FG001",
            ICode = "RM001",
            IName = "Raw Material",
            StdQty = 2m,
            StdUom = "KG",
            SeqNo = 1,
            ScrapPercent = 10m,
            Tolerance = 0.25m,
            Warehouse = "WH01",
            BranchCode = "HQ",
            LocationCode = "SITE",
            RowVersion = [1]
        });
        db.PrBomHdrs.Add(header);
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        _connection.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Process_preview_uses_active_bom_and_does_not_persist()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();

        var result = await sut.ProcessPreviewAsync(Request(10m));

        Assert.True(result.Succeeded, result.Message);
        var preview = Assert.IsType<ProductionWorkOrderPreview>(result.Data);
        Assert.Equal(3, preview.SourceBomVersion);
        Assert.Equal(5m, preview.BomBaseQty);
        Assert.Equal(64, preview.SnapshotHash.Length);
        var material = Assert.Single(preview.Materials);
        Assert.Equal("RM001", material.ComponentCode);
        Assert.Equal(3, material.SourceBomVersion);
        Assert.Equal(5m, material.BomOutputQty);
        Assert.Equal("PCS", material.BomOutputUom);
        Assert.Equal(0.88m, material.RequiredQty);
        Assert.Equal(0.25m, material.Tolerance);
        Assert.Single(preview.RouteSteps);
        Assert.Single(preview.Operations);
        Assert.Equal(new DateTime(2026, 10, 1), preview.ScheduleAnchorDateTime);
        Assert.Equal(ProductionSchedulingDirections.Forward, preview.SchedulingDirection);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.False(await db.ProductionWorkOrders.AnyAsync());
    }

    [Fact]
    public async Task Delivery_request_creation_uses_snapshot_pipeline_and_persists_one_demand_allocation()
    {
        await SeedManualCurrentRouteAsync();

        long deliveryRequestId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var so = new SaSo
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                SoNo = "SO-WO-DR-001",
                CustRel = 1,
                IsCurrent = true,
                LastCustRel = 1,
                SoDate = new DateTime(2026, 9, 1),
                Status = SaSoStatuses.New,
                FulfillmentStatus = "NONE",
                BillingStatus = "NONE",
                CustCode = "CUST01",
                CurrRate = 1m,
                RowVersion = [1]
            };
            so.Details.Add(new SaSoDetail
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                SoNo = so.SoNo,
                CustRel = 1,
                Line = 1,
                ICode = "FG001",
                IDesc = "Finished Good",
                StdQty = 10m,
                StdUom = "PCS",
                DeliveryDate = new DateTime(2026, 10, 1)
            });

            var request = new SaDeliveryRequest
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                DeliveryRequestNo = "DR-WO-001",
                ProductCode = "FG001",
                ProductDescription = "Finished Good",
                ProductionUom = "PCS",
                RequestedQty = 10m,
                RequiredDate = new DateTime(2026, 10, 1),
                DefinitionCode = PrProductDefinitionCodes.Standard,
                Status = SaDeliveryRequestStatuses.Released,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "admin",
                RowVersion = [1]
            };
            request.Sources.Add(new SaDeliveryRequestSource
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                SoNo = so.SoNo,
                CustRel = 1,
                SoLine = 1,
                ProductCode = "FG001",
                SourceUom = "PCS",
                ProductionUom = "PCS",
                SourceQty = 10m,
                AllocatedProductionQty = 10m,
                IsActive = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "admin"
            });

            db.SaSos.Add(so);
            db.SaDeliveryRequests.Add(request);
            await db.SaveChangesAsync();
            deliveryRequestId = request.Uid;
        }

        var result = await CreateSut().CreateDraftFromDeliveryRequestAsync(
            new ProductionWorkOrderDeliveryRequestRequest
            {
                DeliveryRequestId = deliveryRequestId,
                PlannedQty = 10m,
                PlannedStartDate = new DateTime(2026, 10, 1),
                PlannedCompletionDate = new DateTime(2026, 10, 3),
                SchedulingDirection = ProductionSchedulingDirections.Forward
            });

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(ProductionSourceTypes.DeliveryRequest, result.Data!.SourceType);
        Assert.Equal("DR-WO-001", result.Data.DeliveryRequestNo);
        Assert.Equal(10m, result.Data.DemandAllocatedQty);

        await using var check = await _factory.CreateDbContextAsync();
        var workOrder = await check.ProductionWorkOrders.SingleAsync();
        var allocation = await check.PrWorkOrderDemandAllocations.SingleAsync();
        Assert.Equal(workOrder.Uid, allocation.WorkOrderId);
        Assert.Equal(deliveryRequestId, allocation.DeliveryRequestId);
        Assert.True(allocation.IsActive);
        var auditTypes = await check.SaDeliveryRequestAuditEvents
            .Where(x => x.DeliveryRequestId == deliveryRequestId)
            .Select(x => x.EventType)
            .ToListAsync();
        Assert.Contains(SaDeliveryRequestAuditEventTypes.WorkOrderCreated, auditTypes);
        Assert.Contains(SaDeliveryRequestAuditEventTypes.AllocationChanged, auditTypes);
    }

    [Fact]
    public async Task Delivery_request_lookup_returns_only_reconciled_eligible_rows_with_source_summary()
    {
        var firstId = await SeedDeliveryRequestWithSourceAsync(
            "DR-WO-LOOKUP-001", "SO-WO-LOOKUP-001", "CUST-LOOKUP-001", requestedQty: 10m);
        var secondId = await SeedDeliveryRequestWithSourceAsync(
            "DR-WO-LOOKUP-002", "SO-WO-LOOKUP-002", "CUST-LOOKUP-002", requestedQty: 20m,
            status: SaDeliveryRequestStatuses.InProduction);
        var exhaustedId = await SeedDeliveryRequestAsync("DR-WO-LOOKUP-003", 30m);
        var facts = new Dictionary<long, SaDeliveryRequestFulfilmentFacts>
        {
            [firstId] = new()
            {
                DeliveryRequestId = firstId,
                ActiveWoAllocatedQty = 2m,
                ProductionUnplannedQty = 8m
            },
            [secondId] = new()
            {
                DeliveryRequestId = secondId,
                ActiveWoAllocatedQty = 20m,
                ProductionUnplannedQty = 0m
            },
            [exhaustedId] = new()
            {
                DeliveryRequestId = exhaustedId,
                ActiveWoAllocatedQty = 30m,
                ProductionUnplannedQty = 0m
            }
        };
        var fulfilment = new Mock<ISaDeliveryRequestFulfilmentService>();
        fulfilment.Setup(x => x.GetFactsBatchAsync(
                It.IsAny<IReadOnlyCollection<long>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(IvMasterOperationResult<IReadOnlyDictionary<long, SaDeliveryRequestFulfilmentFacts>>.Ok(facts));

        var result = await CreateSut(deliveryRequestFulfilment: fulfilment.Object)
            .SearchEligibleDeliveryRequestsAsync(new LargeLookupSearchRequest { Take = 20 });

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(1, result.TotalCount);
        var row = Assert.Single(result.Rows);
        Assert.Equal(firstId, row.DeliveryRequestId);
        Assert.Equal("DR-WO-LOOKUP-001", row.DeliveryRequestNo);
        Assert.Equal(2m, row.WoAllocatedQty);
        Assert.Equal(8m, row.ProductionUnplannedQty);
        Assert.Equal("SO-WO-LOOKUP-001", row.PrimarySoNo);
        Assert.Equal(1, row.ActiveSoCount);
        Assert.Equal("CUST-LOOKUP-001", row.PrimaryCustomerCode);
        Assert.Equal(1, row.ActiveCustomerCount);
    }

    [Fact]
    public async Task Delivery_request_preview_uses_fresh_reconciled_unplanned_quantity()
    {
        await SeedManualCurrentRouteAsync();
        var deliveryRequestId = await SeedDeliveryRequestAsync("DR-WO-PREVIEW-RECONCILED", 10m);
        var fulfilment = new Mock<ISaDeliveryRequestFulfilmentService>();
        fulfilment.Setup(x => x.ReconcileAsync(
                deliveryRequestId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(IvMasterOperationResult<SaDeliveryRequestFulfilmentFacts>.Ok(new()
            {
                DeliveryRequestId = deliveryRequestId,
                ProductionRequiredQty = 4m,
                ProductionUnplannedQty = 4m
            }));

        var result = await CreateSut(deliveryRequestFulfilment: fulfilment.Object)
            .PreviewFromDeliveryRequestAsync(DeliveryRequestRequest(deliveryRequestId, 4m));

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(4m, result.Data!.DeliveryRequestUnplannedQty);
        Assert.Equal(4m, result.Data.PlannedQty);
    }

    [Fact]
    public async Task Delivery_request_draft_resize_uses_outstanding_supply_formula()
    {
        await SeedManualCurrentRouteAsync();
        var deliveryRequestId = await SeedDeliveryRequestAsync("DR-WO-RESIZE-FACTS", 20m);
        var fulfilment = new Mock<ISaDeliveryRequestFulfilmentService>();
        fulfilment.Setup(x => x.ReconcileInTransactionAsync(
                It.IsAny<AppDbContext>(),
                deliveryRequestId,
                It.IsAny<InventoryTenantScope>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaDeliveryRequestFulfilmentFacts
            {
                DeliveryRequestId = deliveryRequestId,
                OutstandingWoSupplyQty = 7m,
                ProductionRequiredQty = 10m,
                ProductionUnplannedQty = 10m
            });

        var sut = CreateSut(deliveryRequestFulfilment: fulfilment.Object);
        var created = await sut.CreateDraftFromDeliveryRequestAsync(
            DeliveryRequestRequest(deliveryRequestId, 4m));
        Assert.True(created.Succeeded, created.Message);

        var resized = await sut.UpdateDraftHeaderAsync(new ProductionWorkOrderHeaderUpdate
        {
            WorkOrderNo = created.Data!.WorkOrderNo,
            PlannedQty = 8m,
            SchedulingDirection = created.Data.SchedulingDirection,
            ScheduleAnchorDateTime = created.Data.ScheduleAnchorDateTime,
            RowVersion = created.Data.RowVersion
        });

        Assert.False(resized.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, resized.ErrorCode);
        Assert.Contains("7.0000", resized.Message, StringComparison.Ordinal);
        await using var db = await _factory.CreateDbContextAsync();
        var allocation = await db.PrWorkOrderDemandAllocations.SingleAsync();
        Assert.Equal(4m, allocation.AllocatedQty);
    }

    [Fact]
    public async Task Delivery_request_release_revalidates_current_fulfilment_formula()
    {
        await SeedManualCurrentRouteAsync();
        var deliveryRequestId = await SeedDeliveryRequestAsync("DR-WO-RELEASE-FACTS", 20m);
        var reconcileCalls = 0;
        var fulfilment = new Mock<ISaDeliveryRequestFulfilmentService>();
        fulfilment.Setup(x => x.ReconcileInTransactionAsync(
                It.IsAny<AppDbContext>(),
                deliveryRequestId,
                It.IsAny<InventoryTenantScope>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var maxAllowed = Interlocked.Increment(ref reconcileCalls) == 1 ? 7m : 6m;
                return new SaDeliveryRequestFulfilmentFacts
                {
                    DeliveryRequestId = deliveryRequestId,
                    OutstandingWoSupplyQty = 10m,
                    ProductionRequiredQty = maxAllowed + 3m,
                    ProductionUnplannedQty = maxAllowed + 3m
                };
            });

        var sut = CreateSut(deliveryRequestFulfilment: fulfilment.Object);
        var created = await sut.CreateDraftFromDeliveryRequestAsync(
            DeliveryRequestRequest(deliveryRequestId, 7m));
        Assert.True(created.Succeeded, created.Message);

        var released = await sut.UpdateAndReleaseAsync(new ProductionWorkOrderUpdateAndReleaseRequest
        {
            WorkOrderNo = created.Data!.WorkOrderNo,
            PlannedQty = 7m,
            SchedulingDirection = created.Data.SchedulingDirection,
            ScheduleAnchorDateTime = created.Data.ScheduleAnchorDateTime,
            RowVersion = created.Data.RowVersion,
            SnapshotRevision = created.Data.SnapshotRevision,
            SnapshotHash = created.Data.SnapshotHash,
            SourceProductDefinitionRevisionId = created.Data.SourceProductDefinitionRevisionId
        });

        Assert.False(released.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, released.ErrorCode);
        Assert.Contains("6.0000", released.Message, StringComparison.Ordinal);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(
            ProductionWorkOrderStatuses.Draft,
            (await db.ProductionWorkOrders.SingleAsync()).Status);
    }

    [Fact]
    public async Task Delivery_request_work_order_release_fails_closed_when_relational_allocation_is_missing()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var deliveryRequestId = await SeedDeliveryRequestAsync("DR-WO-MISSING-RELEASE", 10m);
        var created = await sut.CreateDraftFromDeliveryRequestAsync(DeliveryRequestRequest(deliveryRequestId, 10m));
        Assert.True(created.Succeeded, created.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var allocation = await db.PrWorkOrderDemandAllocations.SingleAsync();
            db.PrWorkOrderDemandAllocations.Remove(allocation);
            await db.SaveChangesAsync();
        }

        var release = await sut.ReleaseAsync(created.Data!.WorkOrderNo, created.Data.RowVersion);

        Assert.False(release.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, release.ErrorCode);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(
            ProductionWorkOrderStatuses.Draft,
            (await check.ProductionWorkOrders.SingleAsync()).Status);
        Assert.Equal(
            SaDeliveryRequestStatuses.Released,
            (await check.SaDeliveryRequests.SingleAsync(x => x.Uid == deliveryRequestId)).Status);
    }

    [Fact]
    public async Task Delivery_request_work_order_cancellation_fails_closed_when_relational_allocation_is_missing()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var deliveryRequestId = await SeedDeliveryRequestAsync("DR-WO-MISSING-CANCEL", 10m);
        var created = await sut.CreateDraftFromDeliveryRequestAsync(DeliveryRequestRequest(deliveryRequestId, 10m));
        Assert.True(created.Succeeded, created.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var allocation = await db.PrWorkOrderDemandAllocations.SingleAsync();
            db.PrWorkOrderDemandAllocations.Remove(allocation);
            await db.SaveChangesAsync();
        }

        var cancel = await sut.CancelDraftAsync(
            created.Data!.WorkOrderNo,
            created.Data.RowVersion,
            "Corrupt demand bridge");

        Assert.False(cancel.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, cancel.ErrorCode);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(
            ProductionWorkOrderStatuses.Draft,
            (await check.ProductionWorkOrders.SingleAsync()).Status);
        Assert.Equal(
            SaDeliveryRequestStatuses.Released,
            (await check.SaDeliveryRequests.SingleAsync(x => x.Uid == deliveryRequestId)).Status);
    }

    [Fact]
    public async Task Reopening_last_delivery_request_work_order_restores_released_status_without_releasing_allocation()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var (deliveryRequestId, released) = await CreateReleasedDeliveryRequestAsync(
            sut, "DR-WO-REOPEN-LAST", requestedQty: 10m, plannedQty: 10m);

        var reopened = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Correct planned quantity"
        });

        Assert.True(reopened.Succeeded, reopened.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, reopened.Data!.Status);
        await using var check = await _factory.CreateDbContextAsync();
        var deliveryRequest = await check.SaDeliveryRequests.SingleAsync(x => x.Uid == deliveryRequestId);
        var allocation = await check.PrWorkOrderDemandAllocations.SingleAsync();
        Assert.Equal(SaDeliveryRequestStatuses.Released, deliveryRequest.Status);
        Assert.True(allocation.IsActive);
        Assert.Equal(0m, deliveryRequest.RequestedQty - allocation.AllocatedQty);
    }

    [Fact]
    public async Task Reopening_one_of_multiple_delivery_request_work_orders_keeps_in_production_status()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var (deliveryRequestId, first) = await CreateReleasedDeliveryRequestAsync(
            sut, "DR-WO-REOPEN-MULTI", requestedQty: 20m, plannedQty: 10m);
        var second = await CreateAndReleaseDeliveryRequestWorkOrderAsync(
            sut, deliveryRequestId, plannedQty: 10m);

        var reopened = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = first.WorkOrderNo,
            RowVersion = first.RowVersion,
            Reason = "Correct first Work Order"
        });

        Assert.True(reopened.Succeeded, reopened.Message);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(
            SaDeliveryRequestStatuses.InProduction,
            (await check.SaDeliveryRequests.SingleAsync(x => x.Uid == deliveryRequestId)).Status);
        Assert.Equal(2, await check.PrWorkOrderDemandAllocations.CountAsync(x => x.IsActive));
        Assert.Equal(ProductionWorkOrderStatuses.Released,
            (await check.ProductionWorkOrders.SingleAsync(x => x.Uid == second.Uid)).Status);
    }

    [Fact]
    public async Task Reconciliation_does_not_overwrite_cancelled_delivery_request_status()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var (deliveryRequestId, released) = await CreateReleasedDeliveryRequestAsync(
            sut, "DR-WO-CANCELLED", requestedQty: 10m, plannedQty: 10m);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var deliveryRequest = await db.SaDeliveryRequests
                .SingleAsync(x => x.Uid == deliveryRequestId);
            deliveryRequest.Status = SaDeliveryRequestStatuses.Cancelled;
            await db.SaveChangesAsync();
        }

        var reopened = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Verify cancelled status protection"
        });

        Assert.True(reopened.Succeeded, reopened.Message);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(
            SaDeliveryRequestStatuses.Cancelled,
            (await check.SaDeliveryRequests.SingleAsync(x => x.Uid == deliveryRequestId)).Status);
        Assert.True(await check.PrWorkOrderDemandAllocations
            .AnyAsync(x => x.DeliveryRequestId == deliveryRequestId && x.IsActive));
    }

    [Fact]
    public async Task Cancelling_last_delivery_request_work_order_allocation_restores_status_and_unplanned_quantity()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var deliveryRequestId = await SeedDeliveryRequestAsync("DR-WO-CANCEL-LAST", 10m);
        var created = await sut.CreateDraftFromDeliveryRequestAsync(DeliveryRequestRequest(deliveryRequestId, 10m));
        Assert.True(created.Succeeded, created.Message);

        var cancel = await sut.CancelDraftAsync(
            created.Data!.WorkOrderNo,
            created.Data.RowVersion,
            "No longer required");

        Assert.True(cancel.Succeeded, cancel.Message);
        await using var check = await _factory.CreateDbContextAsync();
        var deliveryRequest = await check.SaDeliveryRequests.SingleAsync(x => x.Uid == deliveryRequestId);
        var allocation = await check.PrWorkOrderDemandAllocations.SingleAsync();
        Assert.False(allocation.IsActive);
        Assert.Equal(SaDeliveryRequestStatuses.Released, deliveryRequest.Status);
        Assert.Equal(10m, deliveryRequest.RequestedQty
            - await check.PrWorkOrderDemandAllocations
                .Where(x => x.DeliveryRequestId == deliveryRequestId && x.IsActive)
                .SumAsync(x => x.AllocatedQty));
    }

    [Fact]
    public async Task Cancelling_one_delivery_request_work_order_keeps_status_when_another_is_production_active()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var (deliveryRequestId, first) = await CreateReleasedDeliveryRequestAsync(
            sut, "DR-WO-CANCEL-MULTI", requestedQty: 20m, plannedQty: 10m);
        var second = await CreateAndReleaseDeliveryRequestWorkOrderAsync(
            sut, deliveryRequestId, plannedQty: 10m);

        var reopened = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = first.WorkOrderNo,
            RowVersion = first.RowVersion,
            Reason = "Cancel first Work Order"
        });
        Assert.True(reopened.Succeeded, reopened.Message);

        var cancelled = await sut.CancelDraftAsync(
            reopened.Data!.WorkOrderNo,
            reopened.Data.RowVersion,
            "Cancel first Work Order");

        Assert.True(cancelled.Succeeded, cancelled.Message);
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Equal(
            SaDeliveryRequestStatuses.InProduction,
            (await check.SaDeliveryRequests.SingleAsync(x => x.Uid == deliveryRequestId)).Status);
        Assert.False(await check.PrWorkOrderDemandAllocations
            .AnyAsync(x => x.WorkOrderId == first.Uid && x.IsActive));
        Assert.True(await check.PrWorkOrderDemandAllocations
            .AnyAsync(x => x.WorkOrderId == second.Uid && x.IsActive));
    }

    [Fact]
    public async Task Preview_snapshots_routing_from_the_selected_bom_revision()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PrWorkCentres.Add(new PrWorkCentre
            {
                WrkCtrCd = "WC01", WrkCtrDes = "Mixing", CompCode = "DEMO"
            });
            db.PrProcesses.Add(new PrProcess
            {
                ProcessCd = "MIX", ProcessDes = "Mix", WorkCentre = "WC01", CompCode = "DEMO"
            });
            var header = await db.PrBomHdrs.SingleAsync(x => x.ProdCode == "FG001");
            var seededOperation = new PrBomOperation
            {
                CompanyCode = "DEMO",
                WorkCentreCode = "WC01",
                OutputItemCode = "FG001",
                CentralSequence = 10,
                OutputBaseQty = 5m,
                OutputUom = "PCS",
                OperationCode = "MIX",
                ProcessSequence = 10,
                IsFinalOperation = true,
                RowVersion = [1],
                Machines =
                [
                    new PrBomMachineOption
                    {
                        MachineCode = "MX01",
                        MachineDescription = "Mixer snapshot",
                        ResourceSequence = 10,
                        IsPrimary = true,
                        CycleSeconds = 30m,
                        SetupSeconds = 60m,
                        QueueSeconds = 30m,
                        ParallelMachineCount = 1,
                        RowVersion = [1],
                        Labours =
                        [
                            new PrBomLabourStandard
                            {
                                LabourCode = "LAB01",
                                LabourDescription = "Labour snapshot",
                                CostPerOutputUnit = 2m,
                                RowVersion = [1]
                            }
                        ]
                    }
                ]
            };
            header.RouteSteps.Add(new PrBomRouteStep
            {
                CompanyCode = "DEMO",
                WorkCentreCode = "WC01",
                StageSequence = 10,
                OutputItemCode = "FG001",
                OutputType = PrRouteOutputTypes.FinishedGoods,
                StandardOutputQty = 1m,
                OutputUom = "PCS",
                RowVersion = [1],
                Operations = { seededOperation }
            });
            header.Operations.Add(seededOperation);
            var material = await db.PrDefBOMs.SingleAsync(x => x.BomHdrId == header.Uid);
            material.Operation = seededOperation;
            await db.SaveChangesAsync();
        }

        var preview = await CreateSut().ProcessPreviewAsync(Request(10m));

        Assert.True(preview.Succeeded, preview.Message);
        var operation = Assert.Single(preview.Data!.Operations);
        Assert.Equal("WC01", operation.WorkCentreCode);
        Assert.Equal("MIX", operation.OperationCode);
        Assert.True(operation.IsFinalOperation);
        Assert.Equal(2m, operation.PlannedOutputQty);
        var machine = Assert.Single(operation.Machines);
        Assert.Equal(60m, machine.SetupSeconds);
        Assert.Equal(1m, machine.PlannedRunMinutes);
        Assert.Equal(30m, machine.QueueSeconds);
        var labour = Assert.Single(machine.Labours);
        Assert.Equal(2m, labour.Rate);
        Assert.Equal(4m, labour.PlannedAmount);
        Assert.Single(preview.Data.RouteSteps);
    }

    [Fact]
    public async Task Preview_and_create_use_the_same_current_snapshot_pipeline()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var request = Request(10m);

        var preview = await sut.ProcessPreviewAsync(request);
        var created = await sut.CreateDraftAsync(request);

        Assert.True(preview.Succeeded, preview.Message);
        Assert.True(created.Succeeded, created.Message);
        Assert.Equal(preview.Data!.SourceBomHdrId, created.Data!.SourceBomHdrId);
        Assert.Equal(preview.Data.SourceBomVersion, created.Data.SourceBomVersion);
        Assert.Equal(preview.Data.ScheduleAnchorDateTime, created.Data.ScheduleAnchorDateTime);
        Assert.Equal(preview.Data.PlannedStartDate, created.Data.PlannedStartDate);
        Assert.Equal(preview.Data.PlannedCompletionDate, created.Data.PlannedCompletionDate);
        Assert.Equal(preview.Data.SnapshotHash, created.Data.SnapshotHash);
        Assert.Equal(
            preview.Data.Materials.Select(x => (x.ComponentCode, x.RequiredQty)),
            created.Data.Materials.Select(x => (x.ComponentCode, x.RequiredQty)));
        Assert.Equal(
            preview.Data.Operations.Select(x => (x.OperationCode, x.PlannedStartDate, x.PlannedCompletionDate)),
            created.Data.Operations.Select(x => (x.OperationCode, x.PlannedStartDate, x.PlannedCompletionDate)));
    }

    [Fact]
    public async Task Refresh_definition_preserves_the_stored_planner_anchor()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var request = Request(10m);
        request.SchedulingDirection = ProductionSchedulingDirections.Backward;
        request.PlannedCompletionDate = new DateTime(2026, 10, 3, 14, 30, 0);
        var expectedAnchor = new DateTime(2026, 10, 4).AddTicks(-1);

        var created = await sut.CreateDraftAsync(request);
        Assert.True(created.Succeeded, created.Message);
        Assert.Equal(expectedAnchor, created.Data!.ScheduleAnchorDateTime);

        var preview = await sut.PreviewRefreshFromDefinitionAsync(created.Data.WorkOrderNo);
        Assert.True(preview.Succeeded, preview.Message);

        var refreshed = await sut.RefreshDraftFromDefinitionAsync(new ProductionWorkOrderRefreshConfirm
        {
            WorkOrderNo = created.Data.WorkOrderNo,
            RowVersion = preview.Data!.RowVersion,
            SourceProductDefinitionRevisionId = preview.Data.SourceProductDefinitionRevisionId ?? 0,
            DefinitionSourceHashVersion = preview.Data.DefinitionSourceHashVersion,
            DefinitionSourceHash = preview.Data.DefinitionSourceHash,
            Reason = "Refresh anchor regression"
        });

        Assert.True(refreshed.Succeeded, refreshed.Message);
        Assert.Equal(expectedAnchor, refreshed.Data!.ScheduleAnchorDateTime);
    }

    [Theory]
    [InlineData(ProductionSchedulingDirections.Forward, 0, 0, 0, 0)]
    [InlineData(ProductionSchedulingDirections.Backward, 23, 59, 59, 999)]
    public void Planner_date_anchor_is_a_direction_aware_neutral_boundary(
        string direction,
        int hour,
        int minute,
        int second,
        int millisecond)
    {
        var date = new DateTime(2026, 10, 3, 12, 34, 56);

        var anchor = ProductionSchedulingDirections.NormalizePlannerDateAnchor(date, direction);

        Assert.Equal(date.Date, anchor.Date);
        Assert.Equal(hour, anchor.Hour);
        Assert.Equal(minute, anchor.Minute);
        Assert.Equal(second, anchor.Second);
        Assert.Equal(millisecond, anchor.Millisecond);
        if (direction == ProductionSchedulingDirections.Backward)
        {
            Assert.Equal(9_999, anchor.Ticks % TimeSpan.TicksPerMillisecond);
        }
    }

    [Fact]
    public async Task Select_draft_machine_flips_selection_and_preserves_anchor()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PrWorkCentres.Add(new PrWorkCentre
            {
                WrkCtrCd = "WC01", WrkCtrDes = "Mixing", CompCode = "DEMO"
            });
            db.PrMachines.Add(new PrMachine { CompCode = "DEMO", ProcessCd = "MIX", MachineCd = "MX02", Active = true });
            var header = await db.PrBomHdrs.SingleAsync(x => x.ProdCode == "FG001");
            var seededOperation = new PrBomOperation
            {
                CompanyCode = "DEMO",
                WorkCentreCode = "WC01",
                OutputItemCode = "FG001",
                CentralSequence = 10,
                OutputBaseQty = 5m,
                OutputUom = "PCS",
                OperationCode = "MIX",
                ProcessSequence = 10,
                ProcessType = PrProcessTypes.Machine,
                IsFinalOperation = true,
                RowVersion = [1],
                Machines =
                [
                    new PrBomMachineOption
                    {
                        MachineCode = "MX01",
                        IsPrimary = true,
                        Priority = 1,
                        CycleSeconds = 30m,
                        OutputPerCycle = 1m,
                        ParallelMachineCount = 1,
                        RowVersion = [1]
                    },
                    new PrBomMachineOption
                    {
                        MachineCode = "MX02",
                        IsPrimary = false,
                        Priority = 2,
                        CycleSeconds = 45m,
                        OutputPerCycle = 1m,
                        ParallelMachineCount = 1,
                        RowVersion = [1]
                    }
                ]
            };
            header.RouteSteps.Add(new PrBomRouteStep
            {
                CompanyCode = "DEMO",
                WorkCentreCode = "WC01",
                StageSequence = 10,
                OutputItemCode = "FG001",
                OutputType = PrRouteOutputTypes.FinishedGoods,
                StandardOutputQty = 1m,
                OutputUom = "PCS",
                RowVersion = [1],
                Operations = { seededOperation }
            });
            header.Operations.Add(seededOperation);
            var material = await db.PrDefBOMs.SingleAsync(x => x.BomHdrId == header.Uid);
            material.Operation = seededOperation;
            await db.SaveChangesAsync();
        }

        var sut = CreateSut(deniedPermission: ProductionPermissionCodes.Release);
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        var operation = Assert.Single(created.Data!.Operations);
        Assert.Equal(2, operation.Machines.Count);
        var selected = Assert.Single(operation.Machines, m => m.IsSelected);
        Assert.Equal("MX01", selected.MachineCode);
        var alternate = Assert.Single(operation.Machines, m => !m.IsSelected);
        var anchor = created.Data.ScheduleAnchorDateTime;

        var switched = await sut.SelectDraftMachineAsync(new ProductionWorkOrderMachineSelectRequest
        {
            WorkOrderNo = created.Data.WorkOrderNo,
            RowVersion = created.Data.RowVersion,
            SnapshotRevision = created.Data.SnapshotRevision,
            SnapshotHash = created.Data.SnapshotHash,
            WorkOrderOperationId = alternate.WorkOrderOperationId,
            WorkOrderMachineId = alternate.Uid
        });

        Assert.True(switched.Succeeded, switched.Message);
        var after = Assert.Single(switched.Data!.Operations);
        Assert.Equal("MX02", Assert.Single(after.Machines, m => m.IsSelected).MachineCode);
        Assert.False(Assert.Single(after.Machines, m => m.MachineCode == "MX01").IsSelected);
        Assert.Equal(anchor, switched.Data.ScheduleAnchorDateTime);
        Assert.Equal(created.Data.SnapshotRevision + 1, switched.Data.SnapshotRevision);
        Assert.Contains(switched.Data.AuditEvents, e => e.EventType == ProductionAuditEventTypes.MachineSelected);

        var noop = await sut.SelectDraftMachineAsync(new ProductionWorkOrderMachineSelectRequest
        {
            WorkOrderNo = switched.Data.WorkOrderNo,
            RowVersion = switched.Data.RowVersion,
            SnapshotRevision = switched.Data.SnapshotRevision,
            SnapshotHash = switched.Data.SnapshotHash,
            WorkOrderOperationId = alternate.WorkOrderOperationId,
            WorkOrderMachineId = Assert.Single(after.Machines, m => m.IsSelected).Uid
        });
        Assert.True(noop.Succeeded, noop.Message);
        Assert.Equal(switched.Data.SnapshotRevision, noop.Data!.SnapshotRevision);
    }

    [Fact]
    public async Task Substitute_draft_material_uses_exact_source_revision_alternate()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var alternateItem = Stock("DEMO", "RM001A", "Alternate resin", "KG", PrMfgTypes.Buy);
            alternateItem.StockControl = true;
            alternateItem.DefWarehouse = "ALT-WH";
            db.IvStockMasters.Add(alternateItem);
            db.IvItemUomConversions.Add(new IvItemUomConversion
            {
                CompanyCode = "DEMO", ItemCode = "RM001A", FromUom = "BAG", ToUom = "KG", ToQty = 10m, RowVersion = [1]
            });
            db.IvWarehouses.Add(new IvWarehouse
            {
                CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "ALT-WH", RowVersion = [1]
            });
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "RM001A", WhCode = "ALT-WH", LocCode = "SITE",
                IStatus = IvItemStatuses.Active, StdQty = 120m, StdUom = "KG"
            });
            var header = await db.PrBomHdrs.SingleAsync(x => x.ProdCode == "FG001");
            var primary = await db.PrDefBOMs.SingleAsync(x => x.BomHdrId == header.Uid);
            primary.BomDefault = true;
            primary.AlternateGroupCode = "RESIN";
            await SeedManualCurrentRouteAsync(db, header);
            var operation = header.Operations.Single();
            primary.Operation = operation;
            db.PrDefBOMs.Add(new PrDefBOM
            {
                BomHdrId = header.Uid,
                CompanyCode = "DEMO",
                ProdCode = "FG001",
                ICode = "RM001A",
                IName = "Alternate resin",
                StdQty = 2.5m,
                StdUom = "BAG",
                SeqNo = 2,
                ScrapPercent = 5m,
                BomDefault = false,
                AlternateGroupCode = "RESIN",
                Operation = operation,
                BranchCode = "HQ",
                LocationCode = "SITE",
                RowVersion = [1]
            });
            await db.SaveChangesAsync();
        }

        var sut = CreateSut(deniedPermission: ProductionPermissionCodes.Release);
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        var material = Assert.Single(created.Data!.Materials);
        Assert.Equal("RM001", material.ComponentCode);
        Assert.Equal("RESIN", material.AlternateGroupCode);
        var anchor = created.Data.ScheduleAnchorDateTime;

        var alternates = await sut.GetDraftMaterialAlternatesAsync(created.Data.WorkOrderNo, material.Uid);
        Assert.True(alternates.Succeeded, alternates.Message);
        var candidate = Assert.Single(alternates.Data!);
        Assert.Equal("RM001A", candidate.ComponentCode);
        Assert.Equal(("ALT-WH", "BAG", (decimal?)12m),
            (candidate.WarehouseCode, candidate.StandardUom, candidate.CurrentAvailableQty));
        var newOrderAlternates = await sut.GetPreviewMaterialAlternatesAsync(material.SourceBomHdrId!.Value,
            material.ConsumingOperationCode!, material.SourceBomLineId, material.AlternateGroupCode, material.WarehouseCode);
        Assert.True(newOrderAlternates.Succeeded, newOrderAlternates.Message);
        Assert.Equal(12m, Assert.Single(newOrderAlternates.Data!).CurrentAvailableQty);

        var substituted = await sut.SubstituteDraftMaterialAsync(new ProductionWorkOrderMaterialSubstituteRequest
        {
            WorkOrderNo = created.Data.WorkOrderNo,
            RowVersion = created.Data.RowVersion,
            SnapshotRevision = created.Data.SnapshotRevision,
            SnapshotHash = created.Data.SnapshotHash,
            WorkOrderMaterialId = material.Uid,
            ReplacementSourceBomLineId = candidate.SourceBomLineId
        });

        Assert.True(substituted.Succeeded, substituted.Message);
        var replaced = Assert.Single(substituted.Data!.Materials);
        Assert.Equal("RM001A", replaced.ComponentCode);
        Assert.Equal("ALT-WH", replaced.WarehouseCode);
        Assert.Equal("RESIN", replaced.AlternateGroupCode);
        Assert.Equal(anchor, substituted.Data.ScheduleAnchorDateTime);
        Assert.Equal(created.Data.SnapshotRevision + 1, substituted.Data.SnapshotRevision);
        Assert.Contains(substituted.Data.AuditEvents, e => e.EventType == ProductionAuditEventTypes.MaterialSubstituted);
    }

    [Fact]
    public async Task Snapshot_excludes_non_default_bom_alternates()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvStockMasters.Add(Stock("DEMO", "RM001A", "Alternate resin", "KG", PrMfgTypes.Buy));
            var header = await db.PrBomHdrs.SingleAsync(x => x.ProdCode == "FG001");
            var primary = await db.PrDefBOMs.SingleAsync(x => x.BomHdrId == header.Uid);
            primary.BomDefault = true;
            primary.AlternateGroupCode = "RESIN";
            db.PrDefBOMs.Add(new PrDefBOM
            {
                BomHdrId = header.Uid,
                CompanyCode = "DEMO",
                ProdCode = "FG001",
                ICode = "RM001A",
                IName = "Alternate resin",
                StdQty = 2.5m,
                StdUom = "KG",
                SeqNo = 2,
                Warehouse = "WH01",
                BomDefault = false,
                AlternateGroupCode = "RESIN",
                BranchCode = "HQ",
                LocationCode = "SITE",
                RowVersion = [1]
            });
            await SeedManualCurrentRouteAsync(db, header);
            await db.SaveChangesAsync();
        }

        var preview = await CreateSut().ProcessPreviewAsync(Request(10m));
        Assert.True(preview.Succeeded, preview.Message);
        Assert.Equal("RM001", Assert.Single(preview.Data!.Materials).ComponentCode);
    }

    [Fact]
    public async Task Save_reload_and_master_change_preserve_snapshot()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));

        Assert.True(save.Succeeded, save.Message);
        Assert.Equal("WO00000001", save.Data!.WorkOrderNo);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, save.Data.Status);
        Assert.Equal(0.88m, Assert.Single(save.Data.Materials).RequiredQty);
        Assert.Equal(ProductionAuditEventTypes.Created, Assert.Single(save.Data.AuditEvents).EventType);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var source = await db.PrDefBOMs.SingleAsync(x => x.ICode == "RM001");
            source.StdQty = 99m;
            source.RowVersion = Guid.NewGuid().ToByteArray();
            await db.SaveChangesAsync();
        }

        var reload = await sut.GetAsync(save.Data.WorkOrderNo);
        Assert.True(reload.Succeeded, reload.Message);
        Assert.Equal(0.88m, Assert.Single(reload.Data!.Materials).RequiredQty);
        Assert.Equal(save.Data.SnapshotHash, reload.Data.SnapshotHash);
    }

    [Fact]
    public async Task Nested_phantom_material_keeps_its_own_bom_revision_and_line_snapshots()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.IvStockMasters.AddRange(
                Stock("DEMO", "PH001", "Current phantom", "BOX", PrMfgTypes.Phantom),
                Stock("DEMO", "RM002", "Current nested material", "EA", PrMfgTypes.Buy));

            var root = await db.PrBomHdrs.SingleAsync(x => x.ProdCode == "FG001");
            db.PrDefBOMs.Add(new PrDefBOM
            {
                BomHdrId = root.Uid,
                CompanyCode = "DEMO",
                ProdCode = "FG001",
                ICode = "PH001",
                IName = "Phantom snapshot",
                StdQty = 1m,
                StdUom = "BOX",
                SeqNo = 2,
                BomDefault = true,
                SupplySource = PrMaterialSupplySources.SeparateProductDefinition,
                ComponentDefinitionCode = PrProductDefinitionCodes.Standard,
                Warehouse = "WH01",
                BranchCode = "HQ",
                LocationCode = "SITE",
                RowVersion = [1]
            });

            var phantom = new PrBomHdr
            {
                CompanyCode = "DEMO",
                ProdCode = "PH001",
                DefinitionCode = PrProductDefinitionCodes.Standard,
                Version = 7,
                Status = PrBomStatuses.Active,
                EffectiveFrom = new DateTime(2026, 1, 1),
                BaseQty = 2m,
                BaseUom = "BOX",
                BranchCode = "HQ",
                LocationCode = "SITE",
                RowVersion = [1]
            };
            phantom.Lines.Add(new PrDefBOM
            {
                CompanyCode = "DEMO",
                ProdCode = "PH001",
                ICode = "RM002",
                IName = "Nested material snapshot",
                StdQty = 3m,
                StdUom = "L",
                SeqNo = 1,
                BomDefault = true,
                ScrapPercent = 5m,
                Tolerance = 0.1m,
                Warehouse = "WH02",
                BranchCode = "HQ",
                LocationCode = "BIN-A",
                RowVersion = [1]
            });
            db.PrBomHdrs.Add(phantom);
            await db.SaveChangesAsync();
        }

        await SeedManualCurrentRouteAsync();
        var workOrders = CreateSut();
        var save = await workOrders.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        // Format-3 WorkOrderSnapshotBuilder freezes the SEPARATE child definition identity on the
        // parent Work Order without merging the child BOM lines into the parent snapshot.
        var phantomLine = Assert.Single(save.Data!.Materials, x => x.ComponentCode == "PH001");
        Assert.Equal(PrMaterialSupplySources.SeparateProductDefinition, phantomLine.SupplySource);
        Assert.Equal(PrProductDefinitionCodes.Standard, phantomLine.ComponentDefinitionCode);
        Assert.Equal("Phantom snapshot", phantomLine.ComponentDescription);
        Assert.Equal("BOX", phantomLine.RequiredUom);
        Assert.Equal("WH01", phantomLine.WarehouseCode);
        Assert.Equal("SITE", phantomLine.LocationCode);
        Assert.Equal(0.40m, phantomLine.RequiredQty);
        Assert.DoesNotContain(save.Data.Materials, x => x.ComponentCode == "RM002");

        var productDefinitions = CreateProductDefinitionSut();
        var deleteCheck = await productDefinitions.CanDeleteAsync([new PrProductDefinitionKey { ProdCode = "PH001", DefinitionCode = PrProductDefinitionCodes.Standard }]);
        Assert.True(deleteCheck.Succeeded, deleteCheck.Message);
        Assert.False(deleteCheck.Data!.CanDelete);
    }

    [Fact]
    public async Task Release_freezes_snapshot_and_has_no_inventory_side_effect()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        var release = await sut.ReleaseAsync(save.Data!.WorkOrderNo, save.Data.RowVersion);

        Assert.True(release.Succeeded, release.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Released, release.Data!.Status);
        Assert.NotNull(release.Data.ReleasedDate);
        Assert.Contains(release.Data.AuditEvents, x => x.EventType == ProductionAuditEventTypes.Released);

        var editRequest = Request(12m);
        editRequest.WorkOrderNo = release.Data.WorkOrderNo;
        editRequest.RowVersion = release.Data.RowVersion;
        var edit = await sut.SaveDraftAsync(editRequest);
        Assert.False(edit.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, edit.ErrorCode);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.False(await db.IvTrxBatches.AnyAsync());
        Assert.False(await db.IvTrxHistories.AnyAsync());
    }

    [Fact]
    public async Task Draft_cancel_requires_reason_and_blocks_release()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        var noReason = await sut.CancelDraftAsync(save.Data!.WorkOrderNo, save.Data.RowVersion, " ");
        Assert.False(noReason.Succeeded);
        Assert.Contains("CancellationReason", noReason.ValidationErrors.Keys);

        var cancel = await sut.CancelDraftAsync(save.Data.WorkOrderNo, save.Data.RowVersion, "Demand withdrawn");
        Assert.True(cancel.Succeeded, cancel.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Cancelled, cancel.Data!.Status);
        Assert.Equal("Demand withdrawn", cancel.Data.CancellationReason);

        var release = await sut.ReleaseAsync(cancel.Data.WorkOrderNo, cancel.Data.RowVersion);
        Assert.False(release.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, release.ErrorCode);
    }

    [Fact]
    public async Task Virgin_draft_can_be_hard_deleted_and_returns_its_number()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        var deleted = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = save.Data!.WorkOrderNo,
            RowVersion = save.Data.RowVersion
        });

        Assert.True(deleted.Succeeded, deleted.Message);
        Assert.Equal(save.Data.WorkOrderNo, deleted.Data);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.False(await db.ProductionWorkOrders.AnyAsync(x => x.WorkOrderNo == save.Data.WorkOrderNo));
    }

    [Fact]
    public async Task Hard_delete_removes_the_complete_snapshot_graph_in_explicit_order()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        long workOrderId;
        long routeStepId;
        long operationId;
        long machineId;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders
                .Include(x => x.RouteSteps).ThenInclude(x => x.Operations)
                .Include(x => x.Operations)
                .SingleAsync(x => x.WorkOrderNo == save.Data!.WorkOrderNo);
            var operation = order.Operations.Single();
            var machine = new ProductionWorkOrderMachine
            {
                OperationId = operation.Uid,
                MachineCode = "MC01",
                Priority = 1,
                IsDefault = true,
                IsSelected = true,
                ParallelMachineCount = 1,
                CycleQuantityMode = ProductionMachineCycleQuantityModes.Discrete,
                OutputPerCycle = 1m
            };
            db.ProductionWorkOrderMachines.Add(machine);
            db.ProductionWorkOrderLabours.AddRange(
                new ProductionWorkOrderLabour
                {
                    OperationId = operation.Uid,
                    LabourCode = "OPLAB",
                    RateBasis = ProductionLabourRateBases.PerOutputUnit,
                    Rate = 1m,
                    ContributesToPlan = true,
                    PlannedAmount = 1m
                },
                new ProductionWorkOrderLabour
                {
                    Machine = machine,
                    LabourCode = "MACHLAB",
                    RateBasis = ProductionLabourRateBases.PerOutputUnit,
                    Rate = 1m,
                    ContributesToPlan = true,
                    PlannedAmount = 1m
                });
            db.ProductionWorkOrderResources.Add(new ProductionWorkOrderResource
            {
                OperationId = operation.Uid,
                SequenceNo = 1,
                ResourceType = "MACHINE",
                ResourceCode = "MC01"
            });
            await db.SaveChangesAsync();

            workOrderId = order.Uid;
            routeStepId = order.RouteSteps.Single().Uid;
            operationId = operation.Uid;
            machineId = machine.Uid;
        }

        var latest = await sut.GetAsync(save.Data!.WorkOrderNo);
        Assert.True(latest.Succeeded, latest.Message);
        var deleted = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = latest.Data!.WorkOrderNo,
            RowVersion = latest.Data.RowVersion
        });

        Assert.True(deleted.Succeeded, deleted.Message);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.False(await verify.ProductionWorkOrders.AnyAsync(x => x.Uid == workOrderId));
        Assert.False(await verify.ProductionWorkOrderRouteSteps.AnyAsync(x => x.Uid == routeStepId));
        Assert.False(await verify.ProductionWorkOrderOperations.AnyAsync(x => x.Uid == operationId));
        Assert.False(await verify.ProductionWorkOrderMaterials.AnyAsync(x => x.WorkOrderId == workOrderId));
        Assert.False(await verify.ProductionWorkOrderMachines.AnyAsync(x => x.Uid == machineId));
        Assert.False(await verify.ProductionWorkOrderLabours.AnyAsync(
            x => x.OperationId == operationId || x.MachineId == machineId));
        Assert.False(await verify.ProductionWorkOrderResources.AnyAsync(x => x.OperationId == operationId));
        Assert.False(await verify.ProductionAuditEvents.AnyAsync(x => x.WorkOrderId == workOrderId));
    }

    [Fact]
    public async Task Hard_delete_does_not_reuse_the_running_work_order_number()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var first = await sut.SaveDraftAsync(Request(10m));
        Assert.True(first.Succeeded, first.Message);

        var deleted = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = first.Data!.WorkOrderNo,
            RowVersion = first.Data.RowVersion
        });
        Assert.True(deleted.Succeeded, deleted.Message);

        var second = await sut.SaveDraftAsync(Request(10m));
        Assert.True(second.Succeeded, second.Message);
        Assert.Equal("WO00000002", second.Data!.WorkOrderNo);
        Assert.NotEqual(first.Data.WorkOrderNo, second.Data.WorkOrderNo);
    }

    [Fact]
    public async Task Hard_delete_requires_delete_permission_server_side()
    {
        await SeedManualCurrentRouteAsync();
        var creator = CreateSut();
        var save = await creator.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        var denied = CreateSut(deniedPermission: PermissionCodes.Delete);
        var result = await denied.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = save.Data!.WorkOrderNo,
            RowVersion = save.Data.RowVersion
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.AccessDenied, result.ErrorCode);
        var reload = await creator.GetAsync(save.Data.WorkOrderNo);
        Assert.True(reload.Succeeded, reload.Message);
    }

    [Fact]
    public async Task Hard_delete_rejects_a_stale_row_version_without_removing_children()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);
        var stale = save.Data!.RowVersion.ToArray();

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == save.Data.WorkOrderNo);
            order.Remark = "Changed by another user";
            order.RowVersion = Guid.NewGuid().ToByteArray();
            await db.SaveChangesAsync();
        }

        var result = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = save.Data.WorkOrderNo,
            RowVersion = stale
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, result.ErrorCode);
        var reload = await sut.GetAsync(save.Data.WorkOrderNo);
        Assert.True(reload.Succeeded, reload.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, reload.Data!.Status);
    }

    [Theory]
    [InlineData(ProductionWorkOrderStatuses.Released)]
    [InlineData(ProductionWorkOrderStatuses.InProgress)]
    [InlineData(ProductionWorkOrderStatuses.Completed)]
    [InlineData(ProductionWorkOrderStatuses.Closed)]
    [InlineData(ProductionWorkOrderStatuses.Cancelled)]
    public async Task Hard_delete_rejects_non_draft_statuses(string status)
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == save.Data!.WorkOrderNo);
            order.Status = status;
            order.RowVersion = Guid.NewGuid().ToByteArray();
            await db.SaveChangesAsync();
        }

        var latest = await sut.GetAsync(save.Data!.WorkOrderNo);
        Assert.True(latest.Succeeded, latest.Message);
        var result = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = latest.Data!.WorkOrderNo,
            RowVersion = latest.Data.RowVersion
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, result.ErrorCode);
        Assert.True((await sut.GetAsync(save.Data.WorkOrderNo)).Succeeded);
    }

    [Fact]
    public async Task Released_then_reopened_draft_cannot_be_hard_deleted()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var released = await CreateReleasedAsync(sut);

        var reopened = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Correct a customer quantity"
        });
        Assert.True(reopened.Succeeded, reopened.Message);

        var result = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = reopened.Data!.WorkOrderNo,
            RowVersion = reopened.Data.RowVersion
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, result.ErrorCode);
        Assert.Contains("previously released", result.Message, StringComparison.OrdinalIgnoreCase);
        var reload = await sut.GetAsync(reopened.Data.WorkOrderNo);
        Assert.True(reload.Succeeded, reload.Message);
        Assert.Contains(reload.Data!.AuditEvents, x => x.EventType == ProductionAuditEventTypes.Released);
        Assert.Contains(reload.Data.AuditEvents, x => x.EventType == ProductionAuditEventTypes.ReopenedForEdit);
    }

    [Theory]
    [InlineData("header")]
    [InlineData("operation")]
    [InlineData("material")]
    public async Task Hard_delete_blocks_nonzero_execution_projections(string projection)
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders
                .Include(x => x.Operations)
                .Include(x => x.Materials)
                .SingleAsync(x => x.WorkOrderNo == save.Data!.WorkOrderNo);
            switch (projection)
            {
                case "header":
                    order.GoodQty = 1m;
                    break;
                case "operation":
                    order.Operations.Single().ProcessedQty = 1m;
                    break;
                case "material":
                    order.Materials.Single().IssuedQty = 1m;
                    break;
            }

            await db.SaveChangesAsync();
        }

        var latest = await sut.GetAsync(save.Data!.WorkOrderNo);
        Assert.True(latest.Succeeded, latest.Message);
        var result = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = latest.Data!.WorkOrderNo,
            RowVersion = latest.Data.RowVersion
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, result.ErrorCode);
    }

    [Fact]
    public async Task Hard_delete_blocks_any_change_order_history()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == save.Data!.WorkOrderNo);
            db.ProductionChangeOrders.Add(new ProductionChangeOrder
            {
                WorkOrderId = order.Uid,
                CompanyCode = order.CompanyCode,
                BranchCode = order.BranchCode,
                ChangeOrderNo = "CO-DELETE-TEST",
                SourceSnapshotRevision = order.SnapshotRevision,
                ProposedSnapshotRevision = order.SnapshotRevision + 1,
                Status = ProductionChangeOrderStatuses.Rejected,
                Reason = "Historical delete blocker",
                RowVersion = Guid.NewGuid().ToByteArray()
            });
            await db.SaveChangesAsync();
        }

        var latest = await sut.GetAsync(save.Data!.WorkOrderNo);
        var result = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = latest.Data!.WorkOrderNo,
            RowVersion = latest.Data.RowVersion
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, result.ErrorCode);
    }

    [Theory]
    [InlineData(ProductionPostingLinkStatuses.Draft)]
    [InlineData(ProductionPostingLinkStatuses.Pending)]
    [InlineData(ProductionPostingLinkStatuses.Succeeded)]
    public async Task Hard_delete_blocks_posting_link_history(string status)
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);
        await SeedPostingLinkAsync(save.Data!.WorkOrderNo, status);

        var latest = await sut.GetAsync(save.Data.WorkOrderNo);
        var result = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = latest.Data!.WorkOrderNo,
            RowVersion = latest.Data.RowVersion
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, result.ErrorCode);
    }

    [Fact]
    public async Task Hard_delete_blocks_material_issue_line_history()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            var order = await db.ProductionWorkOrders
                .Include(x => x.Operations)
                .Include(x => x.Materials)
                .SingleAsync(x => x.WorkOrderNo == save.Data!.WorkOrderNo);
            db.ProductionMaterialIssueLines.Add(new ProductionMaterialIssueLine
            {
                CompanyCode = order.CompanyCode,
                BranchCode = order.BranchCode,
                PostingLinkId = 90001,
                InventoryBatchId = 90001,
                InventoryBatchDetailId = 90001,
                InventoryBatchNo = 90001,
                DocumentRevision = 1,
                InventoryTrxLineNo = 1,
                WorkOrderId = order.Uid,
                WorkOrderOperationId = order.Operations.Single().Uid,
                WorkOrderMaterialId = order.Materials.Single().Uid,
                IssueQty = 1m,
                BaseQty = 1m,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "tester"
            });
            await db.SaveChangesAsync();
        }

        var latest = await sut.GetAsync(save.Data!.WorkOrderNo);
        Assert.True(latest.Succeeded, latest.Message);
        var result = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = latest.Data!.WorkOrderNo,
            RowVersion = latest.Data.RowVersion
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, result.ErrorCode);
    }

    [Fact]
    public async Task Hard_delete_blocks_material_movement_history_even_when_reversed()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        await SeedIssueAndReversalMovementsAsync(save.Data!.WorkOrderNo);

        var latest = await sut.GetAsync(save.Data.WorkOrderNo);
        Assert.True(latest.Succeeded, latest.Message);
        var result = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = latest.Data!.WorkOrderNo,
            RowVersion = latest.Data.RowVersion
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, result.ErrorCode);
    }

    [Fact]
    public async Task Hard_delete_blocks_production_output_history()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders
                .Include(x => x.RouteSteps)
                .Include(x => x.Operations)
                .SingleAsync(x => x.WorkOrderNo == save.Data!.WorkOrderNo);
            db.ProductionOutputs.Add(new ProductionOutput
            {
                CompanyCode = order.CompanyCode,
                BranchCode = order.BranchCode,
                DocumentNo = "OUT-DELETE-TEST",
                Status = ProductionOutputStatuses.New,
                WorkOrderId = order.Uid,
                RouteStepId = order.RouteSteps.Single().Uid,
                WorkOrderOperationId = order.Operations.Single().Uid,
                ProductionDate = DateTime.UtcNow,
                GoodQty = 0m,
                ScrapQty = 0m,
                RejectQty = 0m,
                HoldQty = 0m,
                OutputUom = "PCS",
                OutputItemCode = "FG001",
                OutputLotNo = "",
                SnapshotRevision = order.SnapshotRevision,
                SnapshotHash = order.SnapshotHash,
                CreateRequestId = Guid.NewGuid().ToString("N"),
                CreateRequestFingerprint = new string('A', 64),
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "tester",
                RowVersion = [1]
            });
            await db.SaveChangesAsync();
        }

        var latest = await sut.GetAsync(save.Data!.WorkOrderNo);
        Assert.True(latest.Succeeded, latest.Message);
        var result = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = latest.Data!.WorkOrderNo,
            RowVersion = latest.Data.RowVersion
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, result.ErrorCode);
    }

    [Fact]
    public async Task Hard_delete_blocks_production_balance_lot_history()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == save.Data!.WorkOrderNo);
            db.ProductionBalLots.Add(new ProductionBalLot
            {
                CompanyCode = order.CompanyCode,
                BranchCode = order.BranchCode,
                Kind = "WIP",
                ItemCode = "FG001",
                Description = "Delete blocker",
                Qty = 1m,
                Uom = "PCS",
                BaseQty = 1m,
                BaseUom = "PCS",
                ConversionFactorToBase = 1m,
                TotalCost = 1m,
                AverageUnitCost = 1m,
                WorkOrderId = order.Uid,
                WorkOrderNo = order.WorkOrderNo,
                WarehouseCode = "WH01",
                LocationCode = "SITE",
                LotNo = "LOT-DELETE-TEST"
            });
            await db.SaveChangesAsync();
        }

        var latest = await sut.GetAsync(save.Data!.WorkOrderNo);
        Assert.True(latest.Succeeded, latest.Message);
        var result = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = latest.Data!.WorkOrderNo,
            RowVersion = latest.Data.RowVersion
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, result.ErrorCode);
    }

    [Fact]
    public async Task Hard_delete_blocks_production_balance_movement_history_without_direct_fk()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            var order = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == save.Data!.WorkOrderNo);
            db.ProductionBalLotMovements.Add(new ProductionBalLotMovement
            {
                ProductionBalLotId = 90002,
                MovementType = "PRODUCE",
                Qty = 1m,
                Uom = "PCS",
                BaseQty = 1m,
                BaseUom = "PCS",
                UnitCost = 1m,
                TotalCost = 1m,
                WorkOrderId = order.Uid,
                PostingLinkId = 90002,
                DocumentType = "TEST",
                DocumentNo = "BAL-DELETE-TEST",
                MovementDate = DateTime.UtcNow,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "tester"
            });
            await db.SaveChangesAsync();
        }

        var latest = await sut.GetAsync(save.Data!.WorkOrderNo);
        Assert.True(latest.Succeeded, latest.Message);
        var result = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = latest.Data!.WorkOrderNo,
            RowVersion = latest.Data.RowVersion
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, result.ErrorCode);
    }

    [Fact]
    public async Task Hard_delete_blocks_finished_good_lot_lineage()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            var order = await db.ProductionWorkOrders
                .Include(x => x.RouteSteps)
                .Include(x => x.Operations)
                .SingleAsync(x => x.WorkOrderNo == save.Data!.WorkOrderNo);
            db.ProductionFinishedGoodLotOriginRows.Add(new ProductionFinishedGoodLotOrigin
            {
                LotId = 90003,
                CompanyCode = order.CompanyCode,
                OriginatingBranch = order.BranchCode,
                WorkOrderId = order.Uid,
                RouteStepId = order.RouteSteps.Single().Uid,
                OperationId = order.Operations.Single().Uid,
                PhysicalLotNo = "FG-DELETE-TEST"
            });
            await db.SaveChangesAsync();
        }

        var latest = await sut.GetAsync(save.Data!.WorkOrderNo);
        Assert.True(latest.Succeeded, latest.Message);
        var result = await sut.DeleteDraftAsync(new ProductionWorkOrderDeleteRequest
        {
            WorkOrderNo = latest.Data!.WorkOrderNo,
            RowVersion = latest.Data.RowVersion
        });

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, result.ErrorCode);
    }

    [Fact]
    public async Task Stale_row_version_is_rejected()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);
        var staleToken = save.Data!.RowVersion.ToArray();

        var first = await sut.UpdateDraftHeaderAsync(new ProductionWorkOrderHeaderUpdate
        {
            WorkOrderNo = save.Data.WorkOrderNo,
            PlannedQty = 12m,
            SchedulingDirection = save.Data.SchedulingDirection,
            ScheduleAnchorDateTime = save.Data.ScheduleAnchorDateTime,
            RowVersion = staleToken
        });
        Assert.True(first.Succeeded, first.Message);

        var second = await sut.UpdateDraftHeaderAsync(new ProductionWorkOrderHeaderUpdate
        {
            WorkOrderNo = save.Data.WorkOrderNo,
            PlannedQty = 14m,
            SchedulingDirection = save.Data.SchedulingDirection,
            ScheduleAnchorDateTime = save.Data.ScheduleAnchorDateTime,
            RowVersion = staleToken
        });

        Assert.False(second.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, second.ErrorCode);
    }

    [Fact]
    public async Task Release_detects_snapshot_tampering_even_when_header_token_is_current()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var material = await db.ProductionWorkOrderMaterials.SingleAsync();
            material.RequiredQty = 999m;
            material.RowVersion = Guid.NewGuid().ToByteArray();
            await db.SaveChangesAsync();
        }

        var release = await sut.ReleaseAsync(save.Data!.WorkOrderNo, save.Data.RowVersion);
        Assert.False(release.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, release.ErrorCode);
        Assert.Contains("recomputed snapshot hash", release.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Release_detects_case_only_snapshot_text_tampering()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var save = await sut.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync();
            order.Remark = order.Remark!.ToUpperInvariant();
            await db.SaveChangesAsync();
        }

        var release = await sut.ReleaseAsync(save.Data!.WorkOrderNo, save.Data.RowVersion);
        Assert.False(release.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, release.ErrorCode);
        Assert.Contains("recomputed snapshot hash", release.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Branch_scope_cannot_read_another_branch_work_order()
    {
        await SeedManualCurrentRouteAsync();
        var hq = CreateSut(branch: "HQ");
        var save = await hq.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        var other = CreateSut(branch: "B02");
        var result = await other.GetAsync(save.Data!.WorkOrderNo);

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.NotFound, result.ErrorCode);
    }

    [Fact]
    public async Task Missing_action_permission_is_denied_server_side()
    {
        var sut = CreateSut(deniedPermission: PermissionCodes.Add);
        var result = await sut.SaveDraftAsync(Request(10m));

        Assert.False(result.Succeeded);
        Assert.Equal(IvMasterErrorCode.AccessDenied, result.ErrorCode);
    }

    [Fact]
    public async Task Save_normalizes_quantity_and_rejects_unimplemented_source_types()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var rounded = await sut.SaveDraftAsync(Request(1.23456m));
        Assert.True(rounded.Succeeded, rounded.Message);
        Assert.Equal(1.2346m, rounded.Data!.PlannedQty);

        var unsupported = Request(1m);
        unsupported.SourceType = ProductionSourceTypes.SalesOrder;
        var rejected = await sut.SaveDraftAsync(unsupported);

        Assert.False(rejected.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, rejected.ErrorCode);
        Assert.Contains("SourceType", rejected.ValidationErrors.Keys);
    }

    [Fact]
    public async Task Release_requires_approve_permission_server_side()
    {
        await SeedManualCurrentRouteAsync();
        var creator = CreateSut();
        var save = await creator.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        var withoutApproval = CreateSut(deniedPermission: PermissionCodes.Approve);
        var release = await withoutApproval.ReleaseAsync(save.Data!.WorkOrderNo, save.Data.RowVersion);

        Assert.False(release.Succeeded);
        Assert.Equal(IvMasterErrorCode.AccessDenied, release.ErrorCode);
    }

    [Fact]
    public async Task Create_header_update_and_release_use_the_version2_snapshot()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var header = await db.PrBomHdrs.Include(x => x.Lines).SingleAsync(x => x.ProdCode == "FG001");
            var operation = new PrBomOperation
            {
                CompanyCode = "DEMO",
                WorkCentreCode = "WC01",
                OutputItemCode = "FG001",
                CentralSequence = 10,
                OperationCode = "FIN",
                ProcessSequence = 10,
                ProcessType = PrProcessTypes.Manual,
                StandardDurationMinutes = 30m,
                IsFinalOperation = true,
                OutputBaseQty = 5m,
                OutputUom = "PCS",
                RowVersion = [1]
            };
            var step = new PrBomRouteStep
            {
                CompanyCode = "DEMO",
                WorkCentreCode = "WC01",
                StageSequence = 10,
                OutputItemCode = "FG001",
                OutputType = PrRouteOutputTypes.FinishedGoods,
                StandardOutputQty = 1m,
                OutputUom = "PCS",
                RowVersion = [1],
                Operations = { operation }
            };
            header.RouteSteps.Add(step);
            header.Operations.Add(operation);
            header.Lines.Single().Operation = operation;
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        var detail = created.Data!;
        Assert.Equal(ProductionSnapshotFormatVersions.Current, detail.SnapshotFormatVersion);
        Assert.False(detail.IsLegacySnapshot);
        var route = Assert.Single(detail.RouteSteps);
        Assert.Equal("FG001", route.OutputItemCode);
        Assert.NotNull(route.PlannedStartDateTime);
        var firstHash = detail.SnapshotHash;
        Assert.Equal(1, detail.SnapshotRevision);

        var updated = await sut.UpdateDraftHeaderAsync(new ProductionWorkOrderHeaderUpdate
        {
            WorkOrderNo = detail.WorkOrderNo,
            PlannedQty = detail.PlannedQty,
            SchedulingDirection = detail.SchedulingDirection,
            ScheduleAnchorDateTime = detail.ScheduleAnchorDateTime,
            Remark = "Remark only",
            RowVersion = detail.RowVersion
        });
        Assert.True(updated.Succeeded, updated.Message);
        Assert.Equal(2, updated.Data!.SnapshotRevision);
        Assert.NotEqual(firstHash, updated.Data.SnapshotHash);
        Assert.Equal(detail.PlannedQty, updated.Data.PlannedQty);

        var released = await sut.ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
        {
            WorkOrderNo = updated.Data.WorkOrderNo,
            RowVersion = updated.Data.RowVersion,
            SnapshotRevision = updated.Data.SnapshotRevision,
            SnapshotHash = updated.Data.SnapshotHash,
            SourceProductDefinitionRevisionId = updated.Data.SourceProductDefinitionRevisionId
        });
        Assert.True(released.Succeeded, released.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Released, released.Data!.Status);

        var refresh = await sut.PreviewRefreshFromDefinitionAsync(updated.Data.WorkOrderNo);
        Assert.False(refresh.Succeeded);
    }

    [Fact]
    public async Task Release_stays_blocked_when_the_feature_is_disabled()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var header = await db.PrBomHdrs.Include(x => x.Lines).SingleAsync(x => x.ProdCode == "FG001");
            var operation = new PrBomOperation
            {
                CompanyCode = "DEMO",
                WorkCentreCode = "WC01",
                OutputItemCode = "FG001",
                CentralSequence = 10,
                OperationCode = "FIN",
                ProcessSequence = 10,
                ProcessType = PrProcessTypes.Manual,
                StandardDurationMinutes = 30m,
                IsFinalOperation = true,
                OutputBaseQty = 5m,
                OutputUom = "PCS",
                RowVersion = [1]
            };
            var step = new PrBomRouteStep
            {
                CompanyCode = "DEMO",
                WorkCentreCode = "WC01",
                StageSequence = 10,
                OutputItemCode = "FG001",
                OutputType = PrRouteOutputTypes.FinishedGoods,
                StandardOutputQty = 1m,
                OutputUom = "PCS",
                RowVersion = [1],
                Operations = { operation }
            };
            header.RouteSteps.Add(step);
            header.Operations.Add(operation);
            header.Lines.Single().Operation = operation;
            await db.SaveChangesAsync();
        }

        var sut = CreateSut(releaseEnabled: false);
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);

        var released = await sut.ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
        {
            WorkOrderNo = created.Data!.WorkOrderNo,
            RowVersion = created.Data.RowVersion,
            SnapshotRevision = created.Data.SnapshotRevision,
            SnapshotHash = created.Data.SnapshotHash,
            SourceProductDefinitionRevisionId = created.Data.SourceProductDefinitionRevisionId
        });

        Assert.False(released.Succeeded);
        Assert.Contains(ProductionReadinessErrorCodes.ReleaseDisabled, released.Message, StringComparison.Ordinal);
        var reload = await sut.GetAsync(created.Data.WorkOrderNo);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, reload.Data!.Status);
    }

    [Fact]
    public async Task Create_and_release_builds_current_snapshot_and_releases()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var released = await sut.CreateAndReleaseAsync(Request(10m));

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

        await using var db = await _factory.CreateDbContextAsync();
        var stored = await db.ProductionWorkOrders.SingleAsync();
        Assert.Equal(ProductionSnapshotHashVersions.Current, stored.SnapshotHashVersion);
        Assert.False(await db.IvTrxBatches.AnyAsync());
        Assert.False(await db.IvTrxHistories.AnyAsync());
    }

    [Fact]
    public async Task Release_reserves_machine_capacity_and_rejects_an_overlapping_work_order()
    {
        await SeedMachineCurrentRouteAsync();
        var sut = CreateSut();

        var first = await sut.CreateAndReleaseAsync(Request(10m));
        Assert.True(first.Succeeded, first.Message);

        var secondDraft = await sut.CreateDraftAsync(Request(10m));
        Assert.True(secondDraft.Succeeded, secondDraft.Message);
        var secondRelease = await ReleaseCurrentAsync(sut, secondDraft.Data!);

        Assert.False(secondRelease.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, secondRelease.ErrorCode);
        Assert.Contains(ProductionReleaseErrorCodes.MachineCapacityStale, secondRelease.Message, StringComparison.Ordinal);

        await using var verify = await _factory.CreateDbContextAsync();
        var firstStored = await verify.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == first.Data!.WorkOrderNo);
        var secondStored = await verify.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == secondDraft.Data!.WorkOrderNo);
        var allocations = await verify.ProductionMachineScheduleAllocations.ToListAsync();
        Assert.Equal(ProductionWorkOrderStatuses.Released, firstStored.Status);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, secondStored.Status);
        Assert.Single(allocations.Where(x => x.WorkOrderId == firstStored.Uid));
        Assert.Empty(allocations.Where(x => x.WorkOrderId == secondStored.Uid));
    }

    [Fact]
    public async Task Release_persists_exactly_the_plan_the_draft_capacity_engine_validates()
    {
        // Plan §26: for the same saved Draft and the same capacity evidence, the canonical Draft
        // plan must equal the Release revalidation plan for start/completion, selected machine,
        // source hash and total consumed productive time.
        await SeedMachineCurrentRouteAsync();
        var sut = CreateSut();

        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        var draft = created.Data!;

        var scheduler = new WorkOrderScheduleCalculator(new AlwaysOpenWorkOrderCalendarProvider());
        var capacity = new ProductionMachineCapacityService(_factory);

        Dictionary<long, (DateTime? Start, DateTime? Completion, string? Hash)> savedPlacement;
        Dictionary<long, DateTime?> savedOperationStarts;
        Dictionary<string, List<TimeInterval>> previewConsumed;
        DateTime previewStart;
        DateTime previewCompletion;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var aggregate = await LoadAggregateForTestAsync(db, draft.WorkOrderNo);
            Assert.NotNull(aggregate);
            var selectedMachines = aggregate!.RouteSteps
                .SelectMany(step => step.Operations)
                .SelectMany(operation => operation.Machines)
                .Where(machine => machine.IsSelected)
                .ToList();
            var selectedMachine = Assert.Single(selectedMachines);
            var operation = aggregate.RouteSteps
                .SelectMany(step => step.Operations)
                .Single(x => x.Machines.Any(m => m.Uid == selectedMachine.Uid));

            savedPlacement = new Dictionary<long, (DateTime?, DateTime?, string?)>
            {
                [selectedMachine.Uid] =
                    (selectedMachine.PlannedStartDateTime, selectedMachine.PlannedCompletionDateTime,
                        selectedMachine.ScheduleSourceHash)
            };
            savedOperationStarts = new Dictionary<long, DateTime?>
            {
                [operation.Uid] = operation.PlannedStartDateTime
            };

            var provider = new PreviewMachineCapacityWindowProvider(
                capacity, "DEMO", excludedWorkOrderId: aggregate.Uid);
            var preview = await scheduler.ScheduleAsync(aggregate, provider);
            Assert.True(preview.Succeeded, preview.FailureMessage);

            previewStart = selectedMachine.PlannedStartDateTime!.Value;
            previewCompletion = selectedMachine.PlannedCompletionDateTime!.Value;
            previewConsumed = preview.ConsumedByOperation
                .GroupBy(pair => pair.Key.Machines.Single(m => m.IsSelected).MachineCode, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.SelectMany(pair => pair.Value).OrderBy(x => x.Start).ToList(),
                    StringComparer.Ordinal);

            // The saved Draft must already equal the engine's deterministic placement.
            Assert.Equal(
                (savedPlacement[selectedMachine.Uid].Start, savedPlacement[selectedMachine.Uid].Completion),
                (previewStart, previewCompletion));
            Assert.Equal(savedOperationStarts[operation.Uid], operation.PlannedStartDateTime);
        }

        var released = await ReleaseCurrentAsync(sut, draft);
        Assert.True(released.Succeeded, released.Message);

        await using (var verify = await _factory.CreateDbContextAsync())
        {
            var stored = await LoadAggregateForTestAsync(verify, draft.WorkOrderNo);
            Assert.NotNull(stored);
            var machine = stored!.RouteSteps
                .SelectMany(step => step.Operations)
                .SelectMany(operation => operation.Machines)
                .Single(x => x.IsSelected);

            Assert.Equal(previewStart, machine.PlannedStartDateTime);
            Assert.Equal(previewCompletion, machine.PlannedCompletionDateTime);
            Assert.Equal(savedPlacement[machine.Uid].Hash, machine.ScheduleSourceHash);

            var allocations = await verify.ProductionMachineScheduleAllocations
                .Where(x => x.WorkOrderId == stored.Uid)
                .OrderBy(x => x.MachineCode)
                .ThenBy(x => x.FragmentNo)
                .ToListAsync();
            Assert.NotEmpty(allocations);
            Assert.All(allocations, allocation =>
            {
                Assert.Equal("MC-CAPACITY", allocation.MachineCode);
                Assert.Equal(machine.ScheduleSourceHash, allocation.ScheduleSourceHash);
                Assert.True(allocation.EndDateTime > allocation.StartDateTime);
            });

            var allocationIntervals = allocations
                .Select(x => new TimeInterval(x.StartDateTime, x.EndDateTime))
                .OrderBy(x => x.Start)
                .ToList();
            var expected = previewConsumed["MC-CAPACITY"];
            Assert.Equal(expected, allocationIntervals);

            var expectedTicks = expected.Sum(interval => (interval.End - interval.Start).Ticks);
            var actualTicks = allocationIntervals.Sum(interval => (interval.End - interval.Start).Ticks);
            Assert.Equal(expectedTicks, actualTicks);
        }
    }

    [Fact]
    public async Task Release_after_capacity_changes_keeps_the_draft_and_writes_no_allocations()
    {
        // Plan §26: if capacity changed since the Draft was saved, Release must leave the Work
        // Order in Draft with no partial allocations and tell the user to recalculate.
        await SeedMachineCurrentRouteAsync();
        var sut = CreateSut();

        var blocker = await sut.CreateAndReleaseAsync(Request(10m));
        Assert.True(blocker.Succeeded, blocker.Message);

        var staleDraft = await sut.CreateDraftAsync(Request(10m));
        Assert.True(staleDraft.Succeeded, staleDraft.Message);

        // Free the machine, then allocate it again from another Work Order so the stale Draft's
        // saved placement cannot be reproduced under revalidation.
        var reopen = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = blocker.Data!.WorkOrderNo,
            RowVersion = blocker.Data.RowVersion,
            Reason = "simulate capacity change after stale draft"
        });
        Assert.True(reopen.Succeeded, reopen.Message);

        var replacement = await sut.CreateAndReleaseAsync(Request(10m));
        Assert.True(replacement.Succeeded, replacement.Message);

        var rejected = await ReleaseCurrentAsync(sut, staleDraft.Data!);
        Assert.False(rejected.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, rejected.ErrorCode);
        Assert.Contains(ProductionReleaseErrorCodes.MachineCapacityStale, rejected.Message, StringComparison.Ordinal);
        Assert.Contains("Recalculate", rejected.Message, StringComparison.OrdinalIgnoreCase);

        await using var verify = await _factory.CreateDbContextAsync();
        var staleOrder = await verify.ProductionWorkOrders
            .SingleAsync(x => x.WorkOrderNo == staleDraft.Data!.WorkOrderNo);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, staleOrder.Status);
        Assert.Empty(await verify.ProductionMachineScheduleAllocations
            .Where(x => x.WorkOrderId == staleOrder.Uid)
            .ToListAsync());
        Assert.Single(await verify.ProductionMachineScheduleAllocations
            .Where(x => x.WorkOrderId != staleOrder.Uid)
            .ToListAsync());
    }

    [Fact]
    public async Task Reopen_releases_machine_allocations_and_frees_capacity_for_another_work_order()
    {
        await SeedMachineCurrentRouteAsync();
        var sut = CreateSut();

        var first = await sut.CreateAndReleaseAsync(Request(10m));
        Assert.True(first.Succeeded, first.Message);

        long firstWorkOrderId;
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            firstWorkOrderId = await verify.ProductionWorkOrders
                .Where(x => x.WorkOrderNo == first.Data!.WorkOrderNo)
                .Select(x => x.Uid)
                .SingleAsync();
            Assert.NotEmpty(await verify.ProductionMachineScheduleAllocations
                .Where(x => x.WorkOrderId == firstWorkOrderId)
                .ToListAsync());
        }

        var reopen = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = first.Data!.WorkOrderNo,
            RowVersion = first.Data.RowVersion,
            Reason = "Free the machine for another order"
        });
        Assert.True(reopen.Succeeded, reopen.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, reopen.Data!.Status);

        await using (var verify = await _factory.CreateDbContextAsync())
        {
            Assert.Empty(await verify.ProductionMachineScheduleAllocations
                .Where(x => x.WorkOrderId == firstWorkOrderId)
                .ToListAsync());
        }

        var second = await sut.CreateAndReleaseAsync(Request(10m));
        Assert.True(second.Succeeded, second.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Released, second.Data!.Status);
    }

    [Fact]
    public async Task Save_draft_from_local_planner_date_can_release()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var request = Request(10m);
        request.PlannedStartDate = DateTime.SpecifyKind(new DateTime(2026, 10, 1), DateTimeKind.Local);
        request.PlannedCompletionDate = DateTime.SpecifyKind(new DateTime(2026, 10, 3), DateTimeKind.Local);

        var created = await sut.CreateDraftAsync(request);
        Assert.True(created.Succeeded, created.Message);

        var released = await ReleaseCurrentAsync(sut, created.Data!);
        Assert.True(released.Succeeded, released.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Released, released.Data!.Status);
    }

    [Fact]
    public async Task Create_and_release_failure_does_not_leave_draft()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut(readiness: new RejectingReadinessValidator());
        var released = await sut.CreateAndReleaseAsync(Request(10m));

        Assert.False(released.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, released.ErrorCode);
        Assert.Contains(ProductionReadinessErrorCodes.NoRoute, released.Message, StringComparison.Ordinal);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.False(await db.ProductionWorkOrders.AnyAsync());
    }

    [Fact]
    public async Task Create_and_release_rolls_back_when_release_feature_disabled()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut(releaseEnabled: false);
        var released = await sut.CreateAndReleaseAsync(Request(10m));

        Assert.False(released.Succeeded);
        Assert.Contains(ProductionReadinessErrorCodes.ReleaseDisabled, released.Message, StringComparison.Ordinal);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.False(await db.ProductionWorkOrders.AnyAsync());
    }

    [Fact]
    public async Task Create_and_release_requires_add_permission()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut(deniedPermission: PermissionCodes.Add);
        var released = await sut.CreateAndReleaseAsync(Request(10m));

        Assert.False(released.Succeeded);
        Assert.Equal(IvMasterErrorCode.AccessDenied, released.ErrorCode);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.False(await db.ProductionWorkOrders.AnyAsync());
    }

    [Fact]
    public async Task Create_and_release_requires_release_permission()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut(deniedPermission: PermissionCodes.Approve);
        var released = await sut.CreateAndReleaseAsync(Request(10m));

        Assert.False(released.Succeeded);
        Assert.Equal(IvMasterErrorCode.AccessDenied, released.ErrorCode);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.False(await db.ProductionWorkOrders.AnyAsync());
    }

    [Fact]
    public async Task Update_and_release_applies_qty_recalculation_then_releases()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        var before = created.Data!;
        var beforeQty = Assert.Single(before.Materials).RequiredQty;

        var released = await sut.UpdateAndReleaseAsync(UpdateAndRelease(before, plannedQty: 20m));

        Assert.True(released.Succeeded, released.Message);
        var detail = released.Data!;
        Assert.Equal(ProductionWorkOrderStatuses.Released, detail.Status);
        Assert.Equal(20m, detail.PlannedQty);
        var material = Assert.Single(detail.Materials);
        Assert.Equal(beforeQty * 2m, material.RequiredQty);
        Assert.True(detail.SnapshotRevision > before.SnapshotRevision);
        Assert.NotEqual(before.SnapshotHash, detail.SnapshotHash);
        Assert.NotNull(detail.RouteSteps.First().PlannedStartDateTime);
        Assert.Contains(detail.AuditEvents, x => x.EventType == ProductionAuditEventTypes.Released);
    }

    [Fact]
    public async Task Update_and_release_applies_header_change_then_releases()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);

        var released = await sut.UpdateAndReleaseAsync(UpdateAndRelease(created.Data!, remark: "Ship note"));

        Assert.True(released.Succeeded, released.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Released, released.Data!.Status);
        Assert.Equal("Ship note", released.Data.Remark);
        Assert.Equal(created.Data!.PlannedQty, released.Data.PlannedQty);
        Assert.Contains(released.Data.AuditEvents, x => x.EventType == ProductionAuditEventTypes.DraftUpdated);
        Assert.Contains(released.Data.AuditEvents, x => x.EventType == ProductionAuditEventTypes.Released);
    }

    [Fact]
    public async Task Update_and_release_rejects_stale_rowversion()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        var stale = created.Data!;

        var saved = await sut.UpdateDraftHeaderAsync(new ProductionWorkOrderHeaderUpdate
        {
            WorkOrderNo = stale.WorkOrderNo,
            PlannedQty = stale.PlannedQty,
            SchedulingDirection = stale.SchedulingDirection,
            ScheduleAnchorDateTime = stale.ScheduleAnchorDateTime,
            Remark = "Saved first",
            RowVersion = stale.RowVersion
        });
        Assert.True(saved.Succeeded, saved.Message);

        var raced = await sut.UpdateAndReleaseAsync(UpdateAndRelease(stale, remark: "Should not persist"));

        Assert.False(raced.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, raced.ErrorCode);
        var reload = await sut.GetAsync(stale.WorkOrderNo);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, reload.Data!.Status);
        Assert.Equal("Saved first", reload.Data.Remark);
        Assert.Equal(saved.Data!.SnapshotRevision, reload.Data.SnapshotRevision);
        Assert.Equal(saved.Data.SnapshotHash, reload.Data.SnapshotHash);
    }

    [Fact]
    public async Task Release_does_not_auto_refresh_changed_product_definition()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        var draft = created.Data!;
        var materialQty = Assert.Single(draft.Materials).RequiredQty;

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var header = await db.PrBomHdrs.Include(x => x.Lines).SingleAsync(x => x.ProdCode == "FG001");
            header.Version = 9;
            header.Lines.Single().StdQty = 50m;
            await db.SaveChangesAsync();
        }

        var released = await ReleaseCurrentAsync(sut, draft);
        Assert.True(released.Succeeded, released.Message);
        Assert.Equal(draft.SourceProductDefinitionRevisionId, released.Data!.SourceProductDefinitionRevisionId);
        Assert.Equal(draft.SourceBomVersion, released.Data.SourceBomVersion);
        Assert.Equal(draft.DefinitionSourceHash, released.Data.DefinitionSourceHash);
        Assert.Equal(draft.SnapshotHash, released.Data.SnapshotHash);
        Assert.Equal(materialQty, Assert.Single(released.Data.Materials).RequiredQty);
        Assert.DoesNotContain(released.Data.AuditEvents, x => x.EventType == ProductionAuditEventTypes.Refreshed);
    }

    [Fact]
    public async Task Update_header_rejects_corrupted_saved_snapshot()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        await TamperMaterialQtyAsync();

        var updated = await sut.UpdateDraftHeaderAsync(new ProductionWorkOrderHeaderUpdate
        {
            WorkOrderNo = created.Data!.WorkOrderNo,
            PlannedQty = created.Data.PlannedQty,
            SchedulingDirection = created.Data.SchedulingDirection,
            ScheduleAnchorDateTime = created.Data.ScheduleAnchorDateTime,
            Remark = "Should not repair the hash",
            RowVersion = created.Data.RowVersion
        });

        Assert.False(updated.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, updated.ErrorCode);
        Assert.Contains(ProductionReadinessErrorCodes.SnapshotHashInvalid, updated.Message, StringComparison.Ordinal);
        await AssertSnapshotUnchangedAsync(sut, created.Data);
    }

    [Fact]
    public async Task Update_and_release_rejects_corrupted_saved_snapshot()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        await TamperMaterialQtyAsync();

        var released = await sut.UpdateAndReleaseAsync(UpdateAndRelease(created.Data!, remark: "Should not release"));

        Assert.False(released.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, released.ErrorCode);
        Assert.Contains(ProductionReadinessErrorCodes.SnapshotHashInvalid, released.Message, StringComparison.Ordinal);
        await AssertSnapshotUnchangedAsync(sut, created.Data!);
    }

    [Fact]
    public async Task Legacy_snapshot_release_requires_explicit_refresh()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync();
            order.SnapshotFormatVersion = ProductionSnapshotFormatVersions.FullHierarchyV2;
            order.IsLegacySnapshot = true;
            await db.SaveChangesAsync();
        }

        var released = await sut.ReleaseAsync(created.Data!.WorkOrderNo, created.Data.RowVersion);
        Assert.False(released.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, released.ErrorCode);
        Assert.Contains(
            ProductionReadinessErrorCodes.LegacySnapshotRefreshRequired,
            released.Message,
            StringComparison.Ordinal);

        var reload = await sut.GetAsync(created.Data.WorkOrderNo);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, reload.Data!.Status);
        Assert.DoesNotContain(reload.Data.AuditEvents, x => x.EventType == ProductionAuditEventTypes.Released);
    }

    [Fact]
    public async Task Work_order_snapshot_blocks_product_definition_delete()
    {
        await SeedManualCurrentRouteAsync();
        var workOrders = CreateSut();
        var save = await workOrders.SaveDraftAsync(Request(10m));
        Assert.True(save.Succeeded, save.Message);

        var productDefinitions = CreateProductDefinitionSut();

        var check = await productDefinitions.CanDeleteAsync([new PrProductDefinitionKey { ProdCode = "FG001", DefinitionCode = PrProductDefinitionCodes.Standard }]);
        Assert.True(check.Succeeded, check.Message);
        Assert.False(check.Data!.CanDelete);
        Assert.Contains(check.Data.References, x => x.ReferenceType == "Production Work Order" && x.Count == 1);

        var delete = await productDefinitions.DeleteAsync([new PrProductDefinitionKey { ProdCode = "FG001", DefinitionCode = PrProductDefinitionCodes.Standard }]);
        Assert.False(delete.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, delete.ErrorCode);
    }

    [Fact]
    public async Task Reopen_for_edit_returns_clean_released_order_to_draft_with_complete_aggregate()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        var released = await ReleaseCurrentAsync(sut, created.Data!);
        Assert.True(released.Succeeded, released.Message);
        var before = released.Data!;
        Assert.True(before.RouteSteps.Count > 0);
        Assert.True(before.Materials.Count > 0);
        Assert.True(before.Operations.Count > 0);
        var snapshotRevision = before.SnapshotRevision;
        var snapshotHash = before.SnapshotHash;
        var definitionCode = before.SourceDefinitionCode;
        var scheduleAnchor = before.ScheduleAnchorDateTime;

        var reopen = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = before.WorkOrderNo,
            RowVersion = before.RowVersion,
            Reason = "  Customer changed required quantity  "
        });

        Assert.True(reopen.Succeeded, reopen.Message);
        var after = reopen.Data!;
        Assert.Equal(ProductionWorkOrderStatuses.Draft, after.Status);
        Assert.Null(after.ReleasedDate);
        Assert.Null(after.ReleasedBy);
        Assert.Equal(snapshotRevision + 1, after.SnapshotRevision);
        Assert.Equal(snapshotHash, after.SnapshotHash);
        Assert.Equal(definitionCode, after.SourceDefinitionCode);
        Assert.Equal(scheduleAnchor, after.ScheduleAnchorDateTime);
        Assert.Equal(before.RouteSteps.Count, after.RouteSteps.Count);
        Assert.Equal(before.Materials.Count, after.Materials.Count);
        Assert.Equal(before.Operations.Count, after.Operations.Count);
        Assert.Equal(before.SourceBomHdrId, after.SourceBomHdrId);
        Assert.Equal(before.SourceBomVersion, after.SourceBomVersion);
        Assert.Equal(before.SourceProductDefinitionRevisionId, after.SourceProductDefinitionRevisionId);
        var reopenAudit = Assert.Single(
            after.AuditEvents,
            x => x.EventType == ProductionAuditEventTypes.ReopenedForEdit);
        Assert.Equal("Customer changed required quantity", reopenAudit.Reason);
        Assert.Equal(ProductionWorkOrderStatuses.Released, reopenAudit.FromStatus);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, reopenAudit.ToStatus);
        Assert.Contains(after.AuditEvents, x => x.EventType == ProductionAuditEventTypes.Released);
    }

    [Fact]
    public async Task Reopen_for_edit_blocks_when_released_snapshot_facts_changed()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var released = await CreateReleasedAsync(sut);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == released.WorkOrderNo);
            order.PlannedQty += 1m;
            await db.SaveChangesAsync();
        }

        var reopened = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Changed manufacturing quantity"
        });

        Assert.False(reopened.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, reopened.ErrorCode);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(ProductionWorkOrderStatuses.Released,
            (await verify.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == released.WorkOrderNo)).Status);
    }

    [Fact]
    public async Task Reopen_for_edit_blocks_advanced_plan_before_removing_allocations()
    {
        await SeedMachineCurrentRouteAsync();
        var sut = CreateSut();
        var released = await CreateReleasedAsync(sut);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var machine = await db.ProductionWorkOrderMachines
                .Include(x => x.Operation).ThenInclude(x => x.WorkOrder)
                .FirstAsync(x => x.Operation!.WorkOrder!.WorkOrderNo == released.WorkOrderNo && x.IsSelected);
            db.ProductionMachineScheduleSegments.Add(new ProductionMachineScheduleSegment
            {
                CompanyCode = machine.Operation!.WorkOrder!.CompanyCode,
                BranchCode = machine.Operation.WorkOrder.BranchCode,
                WorkOrderId = machine.Operation.WorkOrder.Uid,
                WorkOrderOperationId = machine.OperationId,
                WorkOrderMachineId = machine.Uid,
                MachineCode = machine.MachineCode,
                SegmentSequence = 2,
                SegmentKind = ProductionMachineScheduleSegmentKinds.ManualSplit,
                PlannedOutputQty = 1m,
                PlannedStartDateTime = machine.PlannedStartDateTime!.Value,
                PlannedCompletionDateTime = machine.PlannedCompletionDateTime!.Value,
                MachineScheduleRevision = machine.ScheduleRevision,
                RowVersion = [1]
            });
            await db.SaveChangesAsync();
        }

        var reopened = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Attempt advanced reopen"
        });

        Assert.False(reopened.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, reopened.ErrorCode);
        Assert.Contains("Advanced-scheduled", reopened.Message, StringComparison.Ordinal);
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Equal(ProductionWorkOrderStatuses.Released,
            (await verify.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == released.WorkOrderNo)).Status);
        Assert.True(await verify.ProductionMachineScheduleAllocations
            .AnyAsync(x => x.WorkOrderId == released.Uid));
    }

    [Theory]
    [InlineData(ProductionWorkOrderStatuses.Draft)]
    [InlineData(ProductionWorkOrderStatuses.InProgress)]
    [InlineData(ProductionWorkOrderStatuses.Completed)]
    [InlineData(ProductionWorkOrderStatuses.Closed)]
    [InlineData(ProductionWorkOrderStatuses.Cancelled)]
    public async Task Reopen_for_edit_rejects_non_released_status(string status)
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == created.Data!.WorkOrderNo);
            order.Status = status;
            order.ReleasedDate = status == ProductionWorkOrderStatuses.Draft ? null : DateTime.UtcNow;
            order.ReleasedBy = status == ProductionWorkOrderStatuses.Draft ? null : "tester";
            order.RowVersion = Guid.NewGuid().ToByteArray();
            await db.SaveChangesAsync();
        }

        var latest = await sut.GetAsync(created.Data!.WorkOrderNo);
        Assert.True(latest.Succeeded, latest.Message);
        var reopen = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = latest.Data!.WorkOrderNo,
            RowVersion = latest.Data.RowVersion,
            Reason = "Force status matrix"
        });

        Assert.False(reopen.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, reopen.ErrorCode);
    }

    [Fact]
    public async Task Reopen_for_edit_requires_reason_and_enforces_max_length()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var released = await CreateReleasedAsync(sut);
        var blank = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "   "
        });
        Assert.False(blank.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, blank.ErrorCode);
        Assert.Contains("Reason", blank.ValidationErrors.Keys);

        var tooLong = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = new string('x', 501)
        });
        Assert.False(tooLong.Succeeded);
        Assert.Equal(IvMasterErrorCode.Validation, tooLong.ErrorCode);

        var accepted = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = new string('y', 500)
        });
        Assert.True(accepted.Succeeded, accepted.Message);
        Assert.Equal(500, accepted.Data!.AuditEvents
            .Single(x => x.EventType == ProductionAuditEventTypes.ReopenedForEdit)
            .Reason!.Length);
    }

    [Fact]
    public async Task Reopen_for_edit_requires_reopen_permission()
    {
        await SeedManualCurrentRouteAsync();
        var creator = CreateSut();
        var released = await CreateReleasedAsync(creator);
        var denied = CreateSut(deniedPermission: PermissionCodes.Reopen);

        var reopen = await denied.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Need reopen"
        });

        Assert.False(reopen.Succeeded);
        Assert.Equal(IvMasterErrorCode.AccessDenied, reopen.ErrorCode);
        var latest = await creator.GetAsync(released.WorkOrderNo);
        Assert.Equal(ProductionWorkOrderStatuses.Released, latest.Data!.Status);
    }

    [Fact]
    public async Task Reopen_for_edit_rejects_stale_row_version_before_in_use_blockers()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var released = await CreateReleasedAsync(sut);
        var staleToken = released.RowVersion.ToArray();

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == released.WorkOrderNo);
            order.Remark = "Changed by another user";
            order.GoodQty = 1m; // post-lock blocker — must not win over explicit RowVersion compare
            order.RowVersion = Guid.NewGuid().ToByteArray();
            await db.SaveChangesAsync();
        }

        var reopen = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = staleToken,
            Reason = "Stale token with blocker present"
        });

        Assert.False(reopen.Succeeded);
        Assert.Equal(IvMasterErrorCode.Concurrency, reopen.ErrorCode);
        Assert.DoesNotContain(
            await LoadAuditTypesAsync(released.WorkOrderNo),
            x => x == ProductionAuditEventTypes.ReopenedForEdit);
    }

    [Theory]
    [InlineData(ProductionPostingLinkStatuses.Draft)]
    [InlineData(ProductionPostingLinkStatuses.Pending)]
    [InlineData(ProductionPostingLinkStatuses.Succeeded)]
    [InlineData(ProductionPostingLinkStatuses.Reversed)]
    public async Task Reopen_for_edit_blocks_when_posting_link_has_execution_status(string linkStatus)
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var released = await CreateReleasedAsync(sut);
        await SeedPostingLinkAsync(released.WorkOrderNo, linkStatus);

        var reopen = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Blocked by posting link"
        });

        Assert.False(reopen.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, reopen.ErrorCode);
        Assert.Equal(ProductionWorkOrderStatuses.Released, (await sut.GetAsync(released.WorkOrderNo)).Data!.Status);
    }

    [Fact]
    public async Task Reopen_for_edit_blocks_when_any_material_movement_exists_including_net_zero_reversal()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var released = await CreateReleasedAsync(sut);
        await SeedIssueAndReversalMovementsAsync(released.WorkOrderNo);

        var reopen = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Net zero history"
        });

        Assert.False(reopen.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, reopen.ErrorCode);
    }

    [Theory]
    [InlineData(nameof(ProductionWorkOrderOperation.ProcessedQty))]
    [InlineData(nameof(ProductionWorkOrderOperation.InputQty))]
    [InlineData(nameof(ProductionWorkOrderOperation.GoodQty))]
    public async Task Reopen_for_edit_blocks_when_operation_execution_projection_is_nonzero(string field)
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var released = await CreateReleasedAsync(sut);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders
                .Include(x => x.Operations)
                .SingleAsync(x => x.WorkOrderNo == released.WorkOrderNo);
            var op = order.Operations.First();
            typeof(ProductionWorkOrderOperation).GetProperty(field)!.SetValue(op, 1m);
            await db.SaveChangesAsync();
        }

        var reopen = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Operation started"
        });
        Assert.False(reopen.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, reopen.ErrorCode);
    }

    [Fact]
    public async Task Reopen_for_edit_blocks_when_header_execution_projection_is_nonzero()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var released = await CreateReleasedAsync(sut);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == released.WorkOrderNo);
            order.GoodQty = 1m;
            await db.SaveChangesAsync();
        }

        var reopen = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Header output"
        });
        Assert.False(reopen.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, reopen.ErrorCode);
    }

    [Theory]
    [InlineData(nameof(ProductionWorkOrderMaterial.PickedQty))]
    [InlineData(nameof(ProductionWorkOrderMaterial.ReservedQty))]
    [InlineData(nameof(ProductionWorkOrderMaterial.IssuedQty))]
    public async Task Reopen_for_edit_blocks_when_material_execution_projection_is_nonzero(string field)
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var released = await CreateReleasedAsync(sut);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var material = await db.ProductionWorkOrderMaterials
                .FirstAsync(x => x.WorkOrder!.WorkOrderNo == released.WorkOrderNo);
            typeof(ProductionWorkOrderMaterial).GetProperty(field)!.SetValue(material, 1m);
            await db.SaveChangesAsync();
        }

        var reopen = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Material projection"
        });
        Assert.False(reopen.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, reopen.ErrorCode);
    }

    [Theory]
    [InlineData(ProductionChangeOrderStatuses.Draft, true)]
    [InlineData(ProductionChangeOrderStatuses.Requested, true)]
    [InlineData(ProductionChangeOrderStatuses.Approved, true)]
    [InlineData(ProductionChangeOrderStatuses.Applied, true)]
    [InlineData(ProductionChangeOrderStatuses.Rejected, false)]
    [InlineData(ProductionChangeOrderStatuses.Cancelled, false)]
    public async Task Reopen_for_edit_respects_change_order_status(string changeStatus, bool shouldBlock)
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var released = await CreateReleasedAsync(sut);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == released.WorkOrderNo);
            db.ProductionChangeOrders.Add(new ProductionChangeOrder
            {
                WorkOrderId = order.Uid,
                CompanyCode = order.CompanyCode,
                BranchCode = order.BranchCode,
                ChangeOrderNo = "CO-" + Guid.NewGuid().ToString("N")[..8],
                SourceSnapshotRevision = order.SnapshotRevision,
                ProposedSnapshotRevision = order.SnapshotRevision + 1,
                Status = changeStatus,
                Reason = "Test change order",
                RowVersion = Guid.NewGuid().ToByteArray()
            });
            await db.SaveChangesAsync();
        }

        var reopen = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Change order check"
        });

        if (shouldBlock)
        {
            Assert.False(reopen.Succeeded);
            Assert.Equal(IvMasterErrorCode.InUse, reopen.ErrorCode);
        }
        else
        {
            Assert.True(reopen.Succeeded, reopen.Message);
            Assert.Equal(ProductionWorkOrderStatuses.Draft, reopen.Data!.Status);
        }
    }

    [Fact]
    public async Task Reopen_for_edit_then_draft_edit_and_release_again()
    {
        await SeedManualCurrentRouteAsync();
        var sut = CreateSut();
        var released = await CreateReleasedAsync(sut);
        var beforeHash = released.SnapshotHash;
        var beforeRevision = released.SnapshotRevision;

        var reopen = await sut.ReopenForEditAsync(new ProductionWorkOrderReopenRequest
        {
            WorkOrderNo = released.WorkOrderNo,
            RowVersion = released.RowVersion,
            Reason = "Qty correction"
        });
        Assert.True(reopen.Succeeded, reopen.Message);
        Assert.Equal(beforeRevision + 1, reopen.Data!.SnapshotRevision);
        Assert.Equal(beforeHash, reopen.Data.SnapshotHash);

        var updated = await sut.UpdateDraftHeaderAsync(new ProductionWorkOrderHeaderUpdate
        {
            WorkOrderNo = reopen.Data.WorkOrderNo,
            PlannedQty = 12m,
            SchedulingDirection = reopen.Data.SchedulingDirection,
            ScheduleAnchorDateTime = reopen.Data.ScheduleAnchorDateTime,
            Remark = "Edited after reopen",
            RowVersion = reopen.Data.RowVersion
        });
        Assert.True(updated.Succeeded, updated.Message);
        Assert.True(updated.Data!.SnapshotRevision > beforeRevision);
        Assert.NotEqual(beforeHash, updated.Data.SnapshotHash);

        var releasedAgain = await ReleaseCurrentAsync(sut, updated.Data);
        Assert.True(releasedAgain.Succeeded, releasedAgain.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Released, releasedAgain.Data!.Status);
        Assert.Equal(2, releasedAgain.Data.AuditEvents.Count(x => x.EventType == ProductionAuditEventTypes.Released));
        Assert.Contains(releasedAgain.Data.AuditEvents, x => x.EventType == ProductionAuditEventTypes.ReopenedForEdit);
    }

    private async Task<ProductionWorkOrderDetail> CreateReleasedAsync(ProductionWorkOrderService sut)
    {
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        var released = await ReleaseCurrentAsync(sut, created.Data!);
        Assert.True(released.Succeeded, released.Message);
        return released.Data!;
    }

    private async Task<(long DeliveryRequestId, ProductionWorkOrderDetail WorkOrder)>
        CreateReleasedDeliveryRequestAsync(
            ProductionWorkOrderService sut,
            string deliveryRequestNo,
            decimal requestedQty,
            decimal plannedQty)
    {
        var deliveryRequestId = await SeedDeliveryRequestAsync(deliveryRequestNo, requestedQty);
        var workOrder = await CreateAndReleaseDeliveryRequestWorkOrderAsync(
            sut, deliveryRequestId, plannedQty);
        return (deliveryRequestId, workOrder);
    }

    private async Task<ProductionWorkOrderDetail> CreateAndReleaseDeliveryRequestWorkOrderAsync(
        ProductionWorkOrderService sut,
        long deliveryRequestId,
        decimal plannedQty)
    {
        var result = await sut.CreateAndReleaseFromDeliveryRequestAsync(
            DeliveryRequestRequest(deliveryRequestId, plannedQty));
        Assert.True(result.Succeeded, result.Message);
        return result.Data!;
    }

    private async Task<long> SeedDeliveryRequestAsync(
        string deliveryRequestNo,
        decimal requestedQty,
        string status = SaDeliveryRequestStatuses.Released)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var request = new SaDeliveryRequest
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            DeliveryRequestNo = deliveryRequestNo,
            ProductCode = "FG001",
            ProductDescription = "Finished Good",
            ProductionUom = "PCS",
            RequestedQty = requestedQty,
            RequiredDate = new DateTime(2026, 10, 1),
            DefinitionCode = PrProductDefinitionCodes.Standard,
            Status = status,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "admin",
            RowVersion = [1]
        };
        db.SaDeliveryRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Uid;
    }

    private async Task<long> SeedDeliveryRequestWithSourceAsync(
        string deliveryRequestNo,
        string soNo,
        string customerCode,
        decimal requestedQty,
        string status = SaDeliveryRequestStatuses.Released)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var so = new SaSo
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            SoNo = soNo,
            CustRel = 1,
            IsCurrent = true,
            LastCustRel = 1,
            SoDate = new DateTime(2026, 9, 1),
            Status = SaSoStatuses.New,
            FulfillmentStatus = "NONE",
            BillingStatus = "NONE",
            CustCode = customerCode,
            CurrRate = 1m,
            RowVersion = [1]
        };
        so.Details.Add(new SaSoDetail
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            SoNo = soNo,
            CustRel = 1,
            Line = 1,
            ICode = "FG001",
            IDesc = "Finished Good",
            StdQty = requestedQty,
            StdUom = "PCS",
            DeliveryDate = new DateTime(2026, 10, 1)
        });

        var request = new SaDeliveryRequest
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            DeliveryRequestNo = deliveryRequestNo,
            ProductCode = "FG001",
            ProductDescription = "Finished Good",
            ProductionUom = "PCS",
            RequestedQty = requestedQty,
            RequiredDate = new DateTime(2026, 10, 1),
            DefinitionCode = PrProductDefinitionCodes.Standard,
            Status = status,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "admin",
            RowVersion = [1]
        };
        request.Sources.Add(new SaDeliveryRequestSource
        {
            CompanyCode = "DEMO",
            BranchCode = "HQ",
            SoNo = soNo,
            CustRel = 1,
            SoLine = 1,
            ProductCode = "FG001",
            SourceUom = "PCS",
            ProductionUom = "PCS",
            SourceQty = requestedQty,
            AllocatedProductionQty = requestedQty,
            CustomerCode = customerCode,
            IsActive = true,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "admin"
        });

        db.SaSos.Add(so);
        db.SaDeliveryRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Uid;
    }

    private static ProductionWorkOrderDeliveryRequestRequest DeliveryRequestRequest(
        long deliveryRequestId,
        decimal plannedQty) => new()
        {
            DeliveryRequestId = deliveryRequestId,
            PlannedQty = plannedQty,
            PlannedStartDate = new DateTime(2026, 10, 1),
            PlannedCompletionDate = new DateTime(2026, 10, 3),
            SchedulingDirection = ProductionSchedulingDirections.Forward
        };

    private static Task<IvMasterOperationResult<ProductionWorkOrderDetail>> ReleaseCurrentAsync(
        ProductionWorkOrderService sut,
        ProductionWorkOrderDetail detail) =>
        sut.ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
        {
            WorkOrderNo = detail.WorkOrderNo,
            RowVersion = detail.RowVersion,
            SnapshotRevision = detail.SnapshotRevision,
            SnapshotHash = detail.SnapshotHash,
            SourceProductDefinitionRevisionId = detail.SourceProductDefinitionRevisionId
        });

    private async Task SeedPostingLinkAsync(string workOrderNo, string status)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var order = await db.ProductionWorkOrders.SingleAsync(x => x.WorkOrderNo == workOrderNo);
        db.ProductionPostingLinks.Add(new ProductionPostingLink
        {
            CompanyCode = order.CompanyCode,
            BranchCode = order.BranchCode,
            CommandType = ProductionPostingCommandTypes.MaterialIssuePost,
            PostingRequestId = Guid.NewGuid().ToString("N"),
            WorkOrderId = order.Uid,
            InventoryBatchNo = Random.Shared.Next(10000, 99999),
            SnapshotRevision = order.SnapshotRevision,
            SnapshotHash = order.SnapshotHash,
            Status = status,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester"
        });
        await db.SaveChangesAsync();
    }

    private async Task SeedIssueAndReversalMovementsAsync(string workOrderNo)
    {
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        var order = await db.ProductionWorkOrders
            .Include(x => x.Materials)
            .Include(x => x.Operations)
            .SingleAsync(x => x.WorkOrderNo == workOrderNo);
        var material = order.Materials.First();
        var operation = order.Operations.First();
        var link = new ProductionPostingLink
        {
            CompanyCode = order.CompanyCode,
            BranchCode = order.BranchCode,
            CommandType = ProductionPostingCommandTypes.MaterialIssuePost,
            PostingRequestId = Guid.NewGuid().ToString("N"),
            WorkOrderId = order.Uid,
            InventoryBatchNo = 88001,
            SnapshotRevision = order.SnapshotRevision,
            SnapshotHash = order.SnapshotHash,
            Status = ProductionPostingLinkStatuses.Failed,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester"
        };
        db.ProductionPostingLinks.Add(link);
        await db.SaveChangesAsync();

        var issue = new ProductionMaterialMovement
        {
            CompanyCode = order.CompanyCode,
            BranchCode = order.BranchCode,
            WorkOrderId = order.Uid,
            WorkOrderMaterialId = material.Uid,
            WorkOrderOperationId = operation.Uid,
            MovementType = ProductionMaterialMovementTypes.Issue,
            MovementDate = DateTime.UtcNow,
            ItemCode = material.ComponentCode,
            Qty = 100m,
            Uom = material.RequiredUom ?? "KG",
            BaseQty = 100m,
            BaseUom = material.BaseUom ?? "KG",
            ConversionFactorToBase = 1m,
            WarehouseCode = material.WarehouseCode ?? "WH01",
            LocationCode = material.LocationCode ?? "",
            LotNo = "",
            FromBalLocId = 1,
            ItemStatus = "A",
            InventoryBatchId = 1,
            InventoryBatchNo = 88001,
            InventoryBatchDetailId = 1,
            InventoryTrxLineNo = 1,
            UnitCost = 1m,
            TotalCost = 100m,
            PostingLinkId = link.Uid,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester"
        };
        db.ProductionMaterialMovements.Add(issue);
        await db.SaveChangesAsync();

        db.ProductionMaterialMovements.Add(new ProductionMaterialMovement
        {
            CompanyCode = issue.CompanyCode,
            BranchCode = issue.BranchCode,
            WorkOrderId = issue.WorkOrderId,
            WorkOrderMaterialId = issue.WorkOrderMaterialId,
            WorkOrderOperationId = issue.WorkOrderOperationId,
            MovementType = ProductionMaterialMovementTypes.IssueReversal,
            MovementDate = DateTime.UtcNow,
            ItemCode = issue.ItemCode,
            Qty = 100m,
            Uom = issue.Uom,
            BaseQty = 100m,
            BaseUom = issue.BaseUom,
            ConversionFactorToBase = 1m,
            WarehouseCode = issue.WarehouseCode,
            LocationCode = issue.LocationCode,
            LotNo = "",
            FromBalLocId = 1,
            ItemStatus = "A",
            InventoryBatchId = 1,
            InventoryBatchNo = 88001,
            InventoryBatchDetailId = 2,
            InventoryTrxLineNo = 2,
            UnitCost = 1m,
            TotalCost = 100m,
            PostingLinkId = link.Uid,
            OriginalMovementId = issue.Uid,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "tester"
        });
        await db.SaveChangesAsync();
    }

    private async Task<IReadOnlyList<string>> LoadAuditTypesAsync(string workOrderNo)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var orderId = await db.ProductionWorkOrders
            .Where(x => x.WorkOrderNo == workOrderNo)
            .Select(x => x.Uid)
            .SingleAsync();
        return await db.ProductionAuditEvents
            .Where(x => x.WorkOrderId == orderId)
            .Select(x => x.EventType)
            .ToListAsync();
    }

    private PrProductDefService CreateProductDefinitionSut()
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(
                MenuCodes.PlanningProductDef,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return new PrProductDefService(
            _factory,
            InventoryTenantTestHelper.CreateTenantContext(location: "SITE"),
            access.Object,
            new IvUomConversionService(_factory));
    }

    private static ProductionWorkOrderUpdateAndReleaseRequest UpdateAndRelease(
        ProductionWorkOrderDetail detail,
        decimal? plannedQty = null,
        string? remark = null) => new()
    {
        WorkOrderNo = detail.WorkOrderNo,
        PlannedQty = plannedQty ?? detail.PlannedQty,
        SchedulingDirection = detail.SchedulingDirection,
        ScheduleAnchorDateTime = detail.ScheduleAnchorDateTime,
        SourceReference = detail.SourceReference,
        Remark = remark ?? detail.Remark,
        RowVersion = detail.RowVersion,
        SnapshotRevision = detail.SnapshotRevision,
        SnapshotHash = detail.SnapshotHash,
        SourceProductDefinitionRevisionId = detail.SourceProductDefinitionRevisionId
    };

    private async Task TamperMaterialQtyAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        var material = await db.ProductionWorkOrderMaterials.SingleAsync();
        material.RequiredQty = 999m;
        material.RowVersion = Guid.NewGuid().ToByteArray();
        await db.SaveChangesAsync();
    }

    private async Task AssertSnapshotUnchangedAsync(ProductionWorkOrderService sut, ProductionWorkOrderDetail before)
    {
        var reload = await sut.GetAsync(before.WorkOrderNo);
        Assert.True(reload.Succeeded, reload.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Draft, reload.Data!.Status);
        Assert.Equal(before.SnapshotRevision, reload.Data.SnapshotRevision);
        Assert.Equal(before.SnapshotHash, reload.Data.SnapshotHash);
        Assert.Equal(before.Remark, reload.Data.Remark);
        Assert.DoesNotContain(reload.Data.AuditEvents, x => x.EventType == ProductionAuditEventTypes.Released);
        Assert.DoesNotContain(reload.Data.AuditEvents, x => x.EventType == ProductionAuditEventTypes.DraftUpdated);
    }

    private static async Task<ProductionWorkOrder?> LoadAggregateForTestAsync(
        AppDbContext db,
        string workOrderNo,
        bool tracking = false)
    {
        IQueryable<ProductionWorkOrder> query = db.ProductionWorkOrders
            .Include(x => x.Materials).ThenInclude(x => x.ProducingRouteStep)
            .Include(x => x.Materials).ThenInclude(x => x.WorkOrderOperation)
            .Include(x => x.Operations).ThenInclude(x => x.Resources)
            .Include(x => x.Operations).ThenInclude(x => x.Machines).ThenInclude(x => x.Labours)
            .Include(x => x.Operations).ThenInclude(x => x.Labours)
            .Include(x => x.Operations).ThenInclude(x => x.Materials)
            .Include(x => x.RouteSteps).ThenInclude(x => x.Operations).ThenInclude(x => x.Machines).ThenInclude(x => x.Labours)
            .Include(x => x.RouteSteps).ThenInclude(x => x.Operations).ThenInclude(x => x.Labours)
            .Include(x => x.RouteSteps).ThenInclude(x => x.Operations).ThenInclude(x => x.Materials)
            .AsSplitQuery()
            .Where(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.WorkOrderNo == workOrderNo);
        if (!tracking)
        {
            query = query.AsNoTracking();
        }

        return await query.SingleOrDefaultAsync();
    }

    private ProductionWorkOrderService CreateSut(
        string branch = "HQ",
        string? deniedPermission = null,
        bool releaseEnabled = true,
        IWorkOrderReadinessValidator? readiness = null,
        ISaDeliveryRequestFulfilmentService? deliveryRequestFulfilment = null,
        bool canViewMaterialIssue = false,
        ICurrentDateService? clock = null)
    {
        var access = new Mock<IAccessRightService>();
        access.Setup(x => x.CanAsync(
                MenuCodes.PlanningWorkOrder,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string permission, CancellationToken _) =>
                !string.Equals(permission, deniedPermission, StringComparison.OrdinalIgnoreCase));
        access.Setup(x => x.CanAsync(MenuCodes.PlanningMaterialIssue, PermissionCodes.Access, It.IsAny<CancellationToken>()))
            .ReturnsAsync(canViewMaterialIssue);

        var productAccess = new Mock<IAccessRightService>();
        productAccess.Setup(x => x.CanAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var tenant = InventoryTenantTestHelper.CreateTenantContext(branch: branch, location: "SITE");
        var explosion = new BomExplosionService(_factory, tenant, productAccess.Object);
        var uom = new IvUomConversionService(_factory);
        var quantities = new WorkOrderQuantityCalculator(uom);
        return new ProductionWorkOrderService(
            _factory,
            tenant,
            access.Object,
            new RunningNumberService(),
            explosion,
            new FakeProductionCalendarScheduleDataLoader(),
            new WorkOrderSnapshotBuilder(_factory, new ProductDefinitionSnapshotLoader(_factory), quantities),
            quantities,
            new WorkOrderScheduleCalculator(new AlwaysOpenWorkOrderCalendarProvider()),
            readiness ?? new WorkOrderReadinessValidator(),
            Microsoft.Extensions.Options.Options.Create(new ProductionWorkOrderOptions { ReleaseEnabled = releaseEnabled }),
            clock ?? new FixedCurrentDateService(new DateTime(2026, 10, 1, 12, 0, 0)),
            deliveryRequestFulfilment: deliveryRequestFulfilment);
    }

    private async Task SeedManualCurrentRouteAsync(AppDbContext? db = null, PrBomHdr? header = null)
    {
        var ownsContext = db is null;
        db ??= await _factory.CreateDbContextAsync();
        try
        {
            header ??= await db.PrBomHdrs
                .Include(x => x.Lines)
                .Include(x => x.RouteSteps)
                .Include(x => x.Operations)
                .SingleAsync(x => x.ProdCode == "FG001");
            if (header.RouteSteps.Count > 0)
            {
                return;
            }

            var operation = new PrBomOperation
            {
                CompanyCode = "DEMO",
                WorkCentreCode = "WC01",
                OutputItemCode = "FG001",
                CentralSequence = 10,
                OperationCode = "FIN",
                ProcessSequence = 10,
                ProcessType = PrProcessTypes.Manual,
                StandardDurationMinutes = 30m,
                IsFinalOperation = true,
                OutputBaseQty = 5m,
                OutputUom = "PCS",
                RowVersion = [1]
            };
            header.RouteSteps.Add(new PrBomRouteStep
            {
                CompanyCode = "DEMO",
                WorkCentreCode = "WC01",
                StageSequence = 10,
                OutputItemCode = "FG001",
                OutputType = PrRouteOutputTypes.FinishedGoods,
                StandardOutputQty = 1m,
                OutputUom = "PCS",
                RowVersion = [1],
                Operations = { operation }
            });
            header.Operations.Add(operation);
            foreach (var line in header.Lines.Where(l => l.Operation is null && l.OperationId is null))
            {
                line.Operation = operation;
            }

            await db.SaveChangesAsync();
        }
        finally
        {
            if (ownsContext)
            {
                await db.DisposeAsync();
            }
        }
    }

    private async Task SeedMachineCurrentRouteAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        var header = await db.PrBomHdrs
            .Include(x => x.Lines)
            .Include(x => x.RouteSteps)
            .Include(x => x.Operations)
            .SingleAsync(x => x.ProdCode == "FG001");

        var operation = new PrBomOperation
        {
            CompanyCode = "DEMO",
            WorkCentreCode = "WC01",
            OutputItemCode = "FG001",
            CentralSequence = 10,
            OutputBaseQty = 1m,
            OutputUom = "PCS",
            OperationCode = "MACHINE-OP",
            ProcessSequence = 10,
            ProcessType = PrProcessTypes.Machine,
            IsFinalOperation = true,
            RowVersion = [1],
            Machines =
            [
                new PrBomMachineOption
                {
                    MachineCode = "MC-CAPACITY",
                    MachineDescription = "Capacity test machine",
                    IsPrimary = true,
                    Priority = 1,
                    CycleSeconds = 30m,
                    OutputPerCycle = 1m,
                    ParallelMachineCount = 1,
                    RowVersion = [1]
                }
            ]
        };
        var step = new PrBomRouteStep
        {
            CompanyCode = "DEMO",
            WorkCentreCode = "WC01",
            StageSequence = 10,
            OutputItemCode = "FG001",
            OutputType = PrRouteOutputTypes.FinishedGoods,
            StandardOutputQty = 1m,
            OutputUom = "PCS",
            RowVersion = [1],
            Operations = { operation }
        };
        header.RouteSteps.Add(step);
        header.Operations.Add(operation);
        header.Lines.Single().Operation = operation;
        await db.SaveChangesAsync();
    }

    private static ProductionWorkOrderDraftRequest Request(decimal quantity) => new()
    {
        ProductCode = "FG001",
        PlannedQty = quantity,
        DefinitionCode = PrProductDefinitionCodes.Standard,
        PlannedStartDate = new DateTime(2026, 10, 1),
        PlannedCompletionDate = new DateTime(2026, 10, 3),
        SchedulingDirection = ProductionSchedulingDirections.Forward,
        SourceType = ProductionSourceTypes.Manual,
        Remark = "Phase 1 test"
    };

    private sealed class RejectingReadinessValidator : IWorkOrderReadinessValidator
    {
        public WorkOrderReadinessReport Validate(ProductionWorkOrder workOrder, WorkOrderReadinessContext context)
        {
            var report = new WorkOrderReadinessReport();
            report.Add(ProductionReadinessErrorCodes.NoRoute, "Forced readiness failure for atomic rollback.");
            return report;
        }
    }

    [Fact]
    public async Task Switch_machine_on_draft_adds_adhoc_same_process_machine_and_releases_cleanly()
    {
        await SeedMachineCurrentRouteAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PrMachines.Add(new PrMachine
            {
                CompCode = "DEMO",
                BranchCode = "HQ",
                LocCode = "SITE",
                MachineCd = "MC-BACKUP-B",
                MachineDes = "Backup Machine B",
                ProcessCd = "MACHINE-OP",
                Active = true,
                HourlyCost = 120m,
                StartupTime = 60,
                ConversionTime = 30,
                QueueTime = 0
            });
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        var op = Assert.Single(created.Data!.Operations);
        Assert.Equal("MC-CAPACITY", Assert.Single(op.Machines, m => m.IsSelected).MachineCode);

        var eligible = await sut.GetEligibleMachinesAsync(created.Data.WorkOrderNo, op.Uid);
        Assert.True(eligible.Succeeded, eligible.Message);
        Assert.Contains(eligible.Data!, c => c.MachineCode == "MC-CAPACITY" && c.IsInSetup && c.IsSelected);
        Assert.Contains(eligible.Data!, c => c.MachineCode == "MC-BACKUP-B" && !c.IsInSetup && !c.IsSelected);

        var switchRequest = new ProductionWorkOrderMachineSwitchRequest
        {
            WorkOrderNo = created.Data.WorkOrderNo,
            RowVersion = created.Data.RowVersion,
            SnapshotRevision = created.Data.SnapshotRevision,
            SnapshotHash = created.Data.SnapshotHash,
            WorkOrderOperationId = op.Uid,
            TargetMachineCode = "MC-BACKUP-B"
        };
        var denied = await CreateSut(deniedPermission: ProductionPermissionCodes.Release).SwitchMachineAsync(switchRequest);
        Assert.Equal(IvMasterErrorCode.AccessDenied, denied.ErrorCode);
        var missingReason = await sut.SwitchMachineAsync(switchRequest);
        Assert.Equal(IvMasterErrorCode.Validation, missingReason.ErrorCode);
        Assert.Contains("reason", missingReason.Message, StringComparison.OrdinalIgnoreCase);
        switchRequest.Reason = new string('x', 501);
        Assert.Equal(IvMasterErrorCode.Validation, (await sut.SwitchMachineAsync(switchRequest)).ErrorCode);
        switchRequest.Reason = "  Machine A breakdown  ";
        var switched = await sut.SwitchMachineAsync(switchRequest);
        Assert.True(switched.Succeeded, switched.Message);
        var opAfter = Assert.Single(switched.Data!.Operations);
        var selectedAfter = Assert.Single(opAfter.Machines, m => m.IsSelected);
        Assert.Equal("MC-BACKUP-B", selectedAfter.MachineCode);
        Assert.Equal(120m, selectedAfter.MachineRatePerHour);
        Assert.True(selectedAfter.PlannedCostAmount > 0m);
        Assert.Contains(switched.Data.AuditEvents, e => e.EventType == ProductionAuditEventTypes.MachineSelected && e.Reason == "Machine A breakdown");

        var released = await sut.ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
        {
            WorkOrderNo = switched.Data.WorkOrderNo,
            RowVersion = switched.Data.RowVersion,
            SnapshotRevision = switched.Data.SnapshotRevision,
            SnapshotHash = switched.Data.SnapshotHash,
            SourceProductDefinitionRevisionId = switched.Data.SourceProductDefinitionRevisionId
        });
        Assert.True(released.Succeeded, released.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Released, released.Data!.Status);
    }

    [Fact]
    public async Task Switch_machine_rejects_wrong_process_or_inactive_machine()
    {
        await SeedMachineCurrentRouteAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PrMachines.AddRange(
                new PrMachine
                {
                    CompCode = "DEMO",
                    MachineCd = "MC-WRONG-PROC",
                    MachineDes = "Wrong Process Machine",
                    ProcessCd = "OTHER-OP",
                    Active = true,
                    HourlyCost = 80m
                },
                new PrMachine
                {
                    CompCode = "DEMO",
                    MachineCd = "MC-INACTIVE",
                    MachineDes = "Inactive Machine",
                    ProcessCd = "MACHINE-OP",
                    Active = false,
                    HourlyCost = 80m
                });
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        var op = Assert.Single(created.Data!.Operations);

        var wrongProc = await sut.SwitchMachineAsync(new ProductionWorkOrderMachineSwitchRequest
        {
            WorkOrderNo = created.Data.WorkOrderNo,
            RowVersion = created.Data.RowVersion,
            SnapshotRevision = created.Data.SnapshotRevision,
            SnapshotHash = created.Data.SnapshotHash,
            WorkOrderOperationId = op.Uid,
            TargetMachineCode = "MC-WRONG-PROC"
        });
        Assert.False(wrongProc.Succeeded);
        Assert.Contains("process", wrongProc.Message, StringComparison.OrdinalIgnoreCase);

        var inactive = await sut.SwitchMachineAsync(new ProductionWorkOrderMachineSwitchRequest
        {
            WorkOrderNo = created.Data.WorkOrderNo,
            RowVersion = created.Data.RowVersion,
            SnapshotRevision = created.Data.SnapshotRevision,
            SnapshotHash = created.Data.SnapshotHash,
            WorkOrderOperationId = op.Uid,
            TargetMachineCode = "MC-INACTIVE"
        });
        Assert.False(inactive.Succeeded);
        Assert.Contains("inactive", inactive.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Frozen_machine_option_rechecks_master_on_both_draft_switch_paths()
    {
        await SeedMachineCurrentRouteAsync();
        await using var db = await _factory.CreateDbContextAsync();
        var master = new PrMachine
        {
            CompCode = "DEMO", BranchCode = "HQ", LocCode = "SITE", MachineCd = "MC-BACKUP",
            ProcessCd = "MACHINE-OP", Active = true
        };
        db.PrMachines.Add(master);
        var source = await db.PrBomOperations.Include(x => x.Machines).SingleAsync();
        source.Machines.Add(new PrBomMachineOption
        {
            MachineCode = master.MachineCd, Priority = 2, CycleSeconds = 45m,
            OutputPerCycle = 1m, ParallelMachineCount = 1, RowVersion = [1]
        });
        await db.SaveChangesAsync();

        var service = CreateSut();
        var draft = await service.CreateDraftAsync(Request(10m));
        Assert.True(draft.Succeeded, draft.Message);
        var order = draft.Data!;
        var operation = Assert.Single(order.Operations);
        var backup = Assert.Single(operation.Machines, x => x.MachineCode == master.MachineCd);
        var request = new ProductionWorkOrderMachineSwitchRequest
        {
            WorkOrderNo = order.WorkOrderNo,
            RowVersion = order.RowVersion,
            SnapshotRevision = order.SnapshotRevision,
            SnapshotHash = order.SnapshotHash,
            WorkOrderOperationId = operation.Uid,
            WorkOrderMachineId = backup.Uid,
            TargetMachineCode = "MC-CAPACITY"
        };
        var mismatch = await service.SwitchMachineAsync(request);
        Assert.False(mismatch.Succeeded);
        Assert.Contains("ID and code", mismatch.Message, StringComparison.OrdinalIgnoreCase);

        master.Active = false;
        await db.SaveChangesAsync();

        request.TargetMachineCode = master.MachineCd;
        var switched = await service.SwitchMachineAsync(request);
        Assert.False(switched.Succeeded);
        Assert.Contains("inactive", switched.Message, StringComparison.OrdinalIgnoreCase);
        var selected = await service.SelectDraftMachineAsync(new ProductionWorkOrderMachineSelectRequest
        {
            WorkOrderNo = order.WorkOrderNo,
            RowVersion = order.RowVersion,
            SnapshotRevision = order.SnapshotRevision,
            SnapshotHash = order.SnapshotHash,
            WorkOrderOperationId = operation.Uid,
            WorkOrderMachineId = backup.Uid
        });
        Assert.False(selected.Succeeded);
        Assert.Contains("inactive", selected.Message, StringComparison.OrdinalIgnoreCase);
        var options = await service.GetEligibleMachinesAsync(order.WorkOrderNo, operation.Uid);
        Assert.True(options.Succeeded, options.Message);
        Assert.DoesNotContain(options.Data!, x => x.MachineCode == backup.MachineCode);
        var reloaded = await service.GetAsync(order.WorkOrderNo);
        Assert.Equal(order.SnapshotRevision, reloaded.Data!.SnapshotRevision);
        Assert.Equal("MC-CAPACITY", Assert.Single(Assert.Single(reloaded.Data.Operations).Machines, x => x.IsSelected).MachineCode);
    }

    [Fact]
    public async Task Released_material_replacement_rejects_snapshot_mismatch_after_a_planner_move()
    {
        await SeedMachineCurrentRouteAsync();
        var workOrders = CreateSut();
        var released = await CreateReleasedAsync(workOrders);
        var operation = Assert.Single(released.Operations);
        var material = Assert.Single(released.Materials);
        var machine = Assert.Single(operation.Machines, x => x.IsSelected);

        var plannerAccess = new Mock<IAccessRightService>();
        plannerAccess.Setup(x => x.CanAsync(
                MenuCodes.PlanningMachineSchedulePlanner, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var readiness = new Mock<IMachineSchedulePlannerReadinessService>();
        readiness.Setup(x => x.GetReadinessAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MachineSchedulePlannerReadiness { IsWriteReady = true });
        var planner = new MachineScheduleRescheduleService(
            _factory, InventoryTenantTestHelper.CreateTenantContext(location: "SITE"),
            plannerAccess.Object, readiness.Object, new FakeProductionCalendarScheduleDataLoader(),
            new AlwaysOpenWorkOrderCalendarProvider());

        await using var db = await _factory.CreateDbContextAsync();
        // SQLite does not generate the machine row version required by the planner request.
        var storedMachine = await db.ProductionWorkOrderMachines.SingleAsync(x => x.Uid == machine.Uid);
        storedMachine.RowVersion = [1];
        await db.SaveChangesAsync();

        var before = await LoadAggregateForTestAsync(db, released.WorkOrderNo);
        Assert.NotNull(before);
        Assert.True(WorkOrderSnapshotHasher.MatchesStoredSnapshotHash(before));
        var beforeMachine = Assert.Single(Assert.Single(before.Operations).Machines);

        MachineScheduleRescheduleRequest MoveRequest(string? token = null) => new()
        {
            WorkOrderId = released.Uid,
            OperationId = operation.Uid,
            WorkOrderMachineId = machine.Uid,
            MachineCode = machine.MachineCode,
            RequestedStart = before.PlannedStartDateTime.AddHours(2),
            ExpectedWorkOrderScheduleRevision = before.ScheduleRevision,
            ExpectedWorkOrderRowVersion = before.RowVersion,
            ExpectedMachineScheduleRevision = beforeMachine.ScheduleRevision,
            ExpectedMachineRowVersion = beforeMachine.RowVersion,
            Reason = "Move the existing machine booking",
            PreviewToken = token
        };

        var preview = await planner.PreviewRescheduleAsync(MoveRequest());
        Assert.True(preview.Succeeded, preview.Message);
        Assert.True(preview.Data!.CanCommit, string.Join(" ", preview.Data.Blockers));
        var moved = await planner.CommitRescheduleAsync(MoveRequest(preview.Data.PreviewToken));
        Assert.True(moved.Succeeded, moved.Message);

        var afterMove = await LoadAggregateForTestAsync(db, released.WorkOrderNo);
        Assert.NotNull(afterMove);
        Assert.Equal(before.ScheduleRevision + 1, afterMove.ScheduleRevision);
        Assert.Equal(before.SnapshotRevision, afterMove.SnapshotRevision);
        Assert.Equal(before.SnapshotHash, afterMove.SnapshotHash);
        Assert.NotEqual(before.PlannedStartDateTime, afterMove.PlannedStartDateTime);

        var replacement = await workOrders.ReplaceMaterialAsync(new ProductionWorkOrderMaterialReplaceRequest
        {
            WorkOrderNo = afterMove.WorkOrderNo,
            RowVersion = afterMove.RowVersion,
            SnapshotRevision = afterMove.SnapshotRevision,
            SnapshotHash = afterMove.SnapshotHash,
            WorkOrderMaterialId = material.Uid,
            ReplacementComponentCode = "RM001",
            Reason = "Verify snapshot integrity after a schedule move"
        });
        Assert.False(replacement.Succeeded);
        Assert.Contains(ProductionReadinessErrorCodes.SnapshotHashInvalid, replacement.Message, StringComparison.Ordinal);

        var afterRejection = await LoadAggregateForTestAsync(db, released.WorkOrderNo);
        Assert.NotNull(afterRejection);
        Assert.Equal(afterMove.Status, afterRejection.Status);
        Assert.Equal(afterMove.ScheduleRevision, afterRejection.ScheduleRevision);
        Assert.Equal(afterMove.SnapshotRevision, afterRejection.SnapshotRevision);
        Assert.Equal(afterMove.SnapshotHash, afterRejection.SnapshotHash);
        Assert.Equal(afterMove.PlannedStartDateTime, afterRejection.PlannedStartDateTime);
        Assert.Equal(material.ComponentCode, Assert.Single(afterRejection.Materials).ComponentCode);
        Assert.Empty(await db.ProductionMaterialMovements.ToListAsync());
        Assert.Empty(await db.StockPostings.ToListAsync());
    }

    [Fact]
    public async Task Switch_machine_on_released_work_order_moves_capacity_allocations_and_blocks_after_output()
    {
        await SeedMachineCurrentRouteAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var header = await db.PrBomHdrs.Include(x => x.RouteSteps).ThenInclude(x => x.Operations)
                .SingleAsync(x => x.ProdCode == "FG001");
            var step = Assert.Single(header.RouteSteps);
            Assert.Single(step.Operations).IsFinalOperation = false;
            var followUp = new PrBomOperation
            {
                CompanyCode = "DEMO", WorkCentreCode = "WC01", OutputItemCode = "FG001", OutputBaseQty = 1m,
                OutputUom = "PCS", CentralSequence = 20, ProcessSequence = 20, OperationCode = "PACK-OP",
                ProcessType = PrProcessTypes.Machine, IsFinalOperation = true, RowVersion = [1],
                Machines = [new PrBomMachineOption
                {
                    MachineCode = "MC-PACK", IsPrimary = true, Priority = 1, CycleSeconds = 30m,
                    OutputPerCycle = 1m, ParallelMachineCount = 1, RowVersion = [1]
                }]
            };
            step.Operations.Add(followUp);
            header.Operations.Add(followUp);
            db.PrMachines.Add(new PrMachine
            {
                CompCode = "DEMO",
                BranchCode = "HQ",
                LocCode = "SITE",
                MachineCd = "MC-RELEASE-B",
                MachineDes = "Released Backup B",
                ProcessCd = "MACHINE-OP",
                Active = true,
                HourlyCost = 90m
            });
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var released = await sut.CreateAndReleaseAsync(Request(10m));
        Assert.True(released.Succeeded, released.Message);
        var op = Assert.Single(released.Data!.Operations, x => x.OperationCode == "MACHINE-OP");
        var loaded = await sut.GetAsync(released.Data.WorkOrderNo);
        Assert.True(loaded.Succeeded, loaded.Message);
        Assert.True(loaded.Data!.Operations.Single(x => x.Uid == op.Uid).CanRecordRun);
        Assert.False(loaded.Data.Operations.Single(x => x.OperationCode == "PACK-OP").CanRecordRun);

        var switchRequest = new ProductionWorkOrderMachineSwitchRequest
        {
            WorkOrderNo = released.Data.WorkOrderNo,
            RowVersion = released.Data.RowVersion,
            SnapshotRevision = released.Data.SnapshotRevision,
            SnapshotHash = released.Data.SnapshotHash,
            WorkOrderOperationId = op.Uid,
            TargetMachineCode = "MC-RELEASE-B",
            CycleSeconds = 60m,
            Reason = "Machine A issue after release"
        };
        var preview = await sut.PreviewReleasedMachineSwitchAsync(switchRequest);
        Assert.True(preview.Succeeded, preview.Message);
        var proposal = Assert.Single(preview.Data!.Steps, x => x.OperationId == op.Uid);
        var laterStep = Assert.Single(preview.Data.Steps, x => x.OperationCode == "PACK-OP");
        Assert.True(laterStep.Proposed.Start > laterStep.Current.Start);
        Assert.Equal("MC-PACK", laterStep.Proposed.MachineCode);
        Assert.Equal("MC-CAPACITY", proposal.Current.MachineCode);
        Assert.Equal("MC-RELEASE-B", proposal.Proposed.MachineCode);
        Assert.NotEmpty(proposal.Proposed.Capacity);
        var missingReview = await sut.SwitchMachineAsync(switchRequest);
        Assert.Equal(IvMasterErrorCode.Validation, missingReview.ErrorCode);

        var competing = Request(10m);
        competing.MachineOverrides = [new()
        {
            OperationCode = "MACHINE-OP", TargetMachineCode = "MC-RELEASE-B", CycleSeconds = 60m,
            Reason = "Schedule the other work order on this machine"
        }];
        var occupied = await sut.CreateAndReleaseAsync(competing);
        Assert.True(occupied.Succeeded, occupied.Message);
        switchRequest.ReviewedSchedule = preview.Data.ReviewToken;
        var stale = await sut.SwitchMachineAsync(switchRequest);
        Assert.Equal(IvMasterErrorCode.Concurrency, stale.ErrorCode);
        Assert.Contains("schedule changed", stale.Message, StringComparison.OrdinalIgnoreCase);
        await using (var verify = await _factory.CreateDbContextAsync())
        {
            var unchanged = await verify.ProductionWorkOrders.SingleAsync(x => x.Uid == released.Data.Uid);
            Assert.Equal(released.Data.RowVersion, unchanged.RowVersion);
            Assert.Equal(released.Data.SnapshotHash, unchanged.SnapshotHash);
            var allocations = await verify.ProductionMachineScheduleAllocations
                .Where(x => x.WorkOrderId == unchanged.Uid && x.WorkOrderOperationId == op.Uid)
                .OrderBy(x => x.StartDateTime).ToListAsync();
            Assert.All(allocations, x => Assert.Equal("MC-CAPACITY", x.MachineCode));
            Assert.Equal(proposal.Current.Capacity, allocations.Select(x => new TimeInterval(x.StartDateTime, x.EndDateTime)));
        }

        var refreshed = await sut.PreviewReleasedMachineSwitchAsync(switchRequest);
        Assert.True(refreshed.Succeeded, refreshed.Message);
        Assert.NotEqual(preview.Data.ReviewToken, refreshed.Data!.ReviewToken);
        Assert.True(refreshed.Data.ProposedOrderWindow.End > preview.Data.ProposedOrderWindow.End);
        switchRequest.ReviewedSchedule = refreshed.Data.ReviewToken;
        var switched = await sut.SwitchMachineAsync(switchRequest);
        Assert.True(switched.Succeeded, switched.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Released, switched.Data!.Status);
        Assert.Equal("MC-RELEASE-B", Assert.Single(switched.Data.Operations.Single(x => x.Uid == op.Uid).Machines, m => m.IsSelected).MachineCode);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var allocations = await db.ProductionMachineScheduleAllocations
                .Where(x => x.WorkOrderId == switched.Data.Uid)
                .ToListAsync();
            Assert.NotEmpty(allocations);
            foreach (var row in refreshed.Data.Steps)
            {
                var stepAllocations = allocations.Where(x => x.WorkOrderOperationId == row.OperationId)
                    .OrderBy(x => x.StartDateTime).ToList();
                Assert.All(stepAllocations, a => Assert.Equal(row.Proposed.MachineCode, a.MachineCode));
                Assert.Equal(row.Proposed.Capacity, stepAllocations.Select(x => new TimeInterval(x.StartDateTime, x.EndDateTime)));
            }

            // Record a Daily Production output to verify subsequent switch is blocked fail-closed.
            var routeStepId = await db.ProductionWorkOrderRouteSteps
                .Where(x => x.WorkOrderId == switched.Data.Uid)
                .Select(x => x.Uid)
                .FirstAsync();
            db.ProductionOutputs.Add(new ProductionOutput
            {
                DocumentNo = "DP-BLOCK-01",
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                WorkOrderId = switched.Data.Uid,
                RouteStepId = routeStepId,
                WorkOrderOperationId = op.Uid,
                ProductionDate = new DateTime(2026, 10, 1),
                Status = ProductionOutputStatuses.New,
                GoodQty = 1m,
                OutputUom = "PCS",
                OutputItemCode = "FG001",
                OutputLotNo = "LOT-01",
                SnapshotRevision = switched.Data.SnapshotRevision,
                SnapshotHash = switched.Data.SnapshotHash,
                CreateRequestId = "req-block-1",
                CreateRequestFingerprint = "fp-block-1",
                CreatedBy = "tester",
                CreatedDate = DateTime.UtcNow,
                RowVersion = [1]
            });
            await db.SaveChangesAsync();
        }

        var blocked = await sut.SwitchMachineAsync(new ProductionWorkOrderMachineSwitchRequest
        {
            WorkOrderNo = switched.Data.WorkOrderNo,
            RowVersion = switched.Data.RowVersion,
            SnapshotRevision = switched.Data.SnapshotRevision,
            SnapshotHash = switched.Data.SnapshotHash,
            WorkOrderOperationId = op.Uid,
            TargetMachineCode = "MC-CAPACITY"
        });
        Assert.False(blocked.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, blocked.ErrorCode);
    }

    [Fact]
    public async Task Replace_material_on_draft_supports_adhoc_stock_item_and_blocks_inactive_or_duplicate()
    {
        await SeedMachineCurrentRouteAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var activeReplacement = Stock("DEMO", "RM-SUB-99", "Replacement Stock Item", "KG", PrMfgTypes.Buy);
            activeReplacement.StockControl = true;
            var inactiveReplacement = Stock("DEMO", "RM-DEAD", "Discontinued Item", "KG", PrMfgTypes.Buy);
            inactiveReplacement.IsActive = false;
            inactiveReplacement.StockControl = true;
            db.IvStockMasters.AddRange(activeReplacement, inactiveReplacement);
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        var material = Assert.Single(created.Data!.Materials);
        Assert.Equal("RM001", material.ComponentCode);

        var blockedInactive = await sut.ReplaceMaterialAsync(new ProductionWorkOrderMaterialReplaceRequest
        {
            WorkOrderNo = created.Data.WorkOrderNo,
            RowVersion = created.Data.RowVersion,
            SnapshotRevision = created.Data.SnapshotRevision,
            SnapshotHash = created.Data.SnapshotHash,
            WorkOrderMaterialId = material.Uid,
            ReplacementComponentCode = "RM-DEAD",
            ComponentQtyPerParent = 2m
        });
        Assert.False(blockedInactive.Succeeded);

        var replaceRequest = new ProductionWorkOrderMaterialReplaceRequest
        {
            WorkOrderNo = created.Data.WorkOrderNo,
            RowVersion = created.Data.RowVersion,
            SnapshotRevision = created.Data.SnapshotRevision,
            SnapshotHash = created.Data.SnapshotHash,
            WorkOrderMaterialId = material.Uid,
            ReplacementComponentCode = "RM-SUB-99",
            ComponentQtyPerParent = 3m,
            Reason = "RM001 short of stock"
        };
        var denied = await CreateSut(deniedPermission: ProductionPermissionCodes.Release).ReplaceMaterialAsync(replaceRequest);
        Assert.Equal(IvMasterErrorCode.AccessDenied, denied.ErrorCode);
        var replaced = await sut.ReplaceMaterialAsync(replaceRequest);
        Assert.True(replaced.Succeeded, replaced.Message);
        var matAfter = Assert.Single(replaced.Data!.Materials);
        Assert.Equal("RM-SUB-99", matAfter.ComponentCode);
        Assert.Equal("Replacement Stock Item", matAfter.ComponentDescription);
        Assert.Equal(3m, matAfter.ComponentQtyPerParent);
        Assert.Null(matAfter.SourceBomLineId);
        Assert.Null(matAfter.AlternateGroupCode);
        Assert.Contains(replaced.Data.AuditEvents, e => e.EventType == ProductionAuditEventTypes.MaterialSubstituted && e.Reason == "RM001 short of stock");

        var released = await sut.ReleaseCurrentAsync(new ProductionWorkOrderReleaseRequest
        {
            WorkOrderNo = replaced.Data.WorkOrderNo,
            RowVersion = replaced.Data.RowVersion,
            SnapshotRevision = replaced.Data.SnapshotRevision,
            SnapshotHash = replaced.Data.SnapshotHash,
            SourceProductDefinitionRevisionId = replaced.Data.SourceProductDefinitionRevisionId
        });
        Assert.True(released.Succeeded, released.Message);
    }

    [Fact]
    public async Task Replace_material_on_released_work_order_succeeds_before_issue_and_blocks_after_movement()
    {
        await SeedMachineCurrentRouteAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var replacement = Stock("DEMO", "RM-REL-SUB", "Released Replacement Item", "KG", PrMfgTypes.Buy);
            replacement.StockControl = true;
            var replacement2 = Stock("DEMO", "RM-REL-SUB2", "Second Replacement", "KG", PrMfgTypes.Buy);
            replacement2.StockControl = true;
            db.IvStockMasters.AddRange(replacement, replacement2);
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var released = await sut.CreateAndReleaseAsync(Request(10m));
        Assert.True(released.Succeeded, released.Message);
        var material = Assert.Single(released.Data!.Materials);

        var replaceRequest = new ProductionWorkOrderMaterialReplaceRequest
        {
            WorkOrderNo = released.Data.WorkOrderNo,
            RowVersion = released.Data.RowVersion,
            SnapshotRevision = released.Data.SnapshotRevision,
            SnapshotHash = released.Data.SnapshotHash,
            WorkOrderMaterialId = material.Uid,
            ReplacementComponentCode = "RM-REL-SUB",
            ComponentQtyPerParent = 2m
        };
        Assert.Contains("reason", (await sut.ReplaceMaterialAsync(replaceRequest)).Message, StringComparison.OrdinalIgnoreCase);
        replaceRequest.Reason = "  Released material unavailable  ";
        var replaced = await sut.ReplaceMaterialAsync(replaceRequest);
        Assert.True(replaced.Succeeded, replaced.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Released, replaced.Data!.Status);
        Assert.Equal("RM-REL-SUB", Assert.Single(replaced.Data.Materials).ComponentCode);
        Assert.Contains(replaced.Data.AuditEvents, x => x.Reason == "Released material unavailable");

        // Once a movement exists for this material, replacement must fail closed.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var link = new ProductionPostingLink
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                WorkOrderId = replaced.Data.Uid,
                ProductionDocumentType = ProductionDocumentTypes.MaterialIssue,
                CommandType = ProductionPostingCommandTypes.MaterialIssuePost,
                PostingRequestId = "req-mi-001",
                Status = ProductionPostingLinkStatuses.Succeeded,
                CreatedBy = "tester",
                CreatedDate = DateTime.UtcNow
            };
            db.ProductionPostingLinks.Add(link);
            await db.SaveChangesAsync();

            db.ProductionMaterialMovements.Add(new ProductionMaterialMovement
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                WorkOrderId = replaced.Data.Uid,
                WorkOrderMaterialId = material.Uid,
                WorkOrderOperationId = material.WorkOrderOperationId!.Value,
                MovementType = ProductionMaterialMovementTypes.Issue,
                ItemCode = "RM-REL-SUB",
                Qty = 1m,
                BaseQty = 1m,
                Uom = "KG",
                BaseUom = "KG",
                ConversionFactorToBase = 1m,
                WarehouseCode = "WH01",
                LocationCode = "BIN1",
                LotNo = string.Empty,
                ItemStatus = IvItemStatuses.Active,
                MovementDate = new DateTime(2026, 10, 1),
                PostingLinkId = link.Uid,
                CreatedBy = "tester",
                CreatedDate = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var blocked = await sut.ReplaceMaterialAsync(new ProductionWorkOrderMaterialReplaceRequest
        {
            WorkOrderNo = replaced.Data.WorkOrderNo,
            RowVersion = replaced.Data.RowVersion,
            SnapshotRevision = replaced.Data.SnapshotRevision,
            SnapshotHash = replaced.Data.SnapshotHash,
            WorkOrderMaterialId = material.Uid,
            ReplacementComponentCode = "RM-REL-SUB2"
        });
        Assert.False(blocked.Succeeded);
        Assert.Equal(IvMasterErrorCode.InUse, blocked.ErrorCode);
    }

    [Fact]
    public async Task Released_quick_edits_leave_an_issue_draft_usable_across_the_whole_order()
    {
        await SeedMachineCurrentRouteAsync();
        await using var db = await _factory.CreateDbContextAsync();
        var bom = await db.PrBomHdrs.Include(x => x.Operations).SingleAsync(x => x.ProdCode == "FG001");
        bom.Lines.Add(new PrDefBOM
        {
            CompanyCode = "DEMO", ProdCode = "FG001", ICode = "RM002", StdQty = 2m, StdUom = "KG",
            SeqNo = 2, Operation = Assert.Single(bom.Operations), Warehouse = "WH01", BranchCode = "HQ", RowVersion = [1]
        });
        var master = await db.IvStockMasters.SingleAsync(x => x.ICode == "RM001");
        master.StockControl = true;
        var replacement = Stock("DEMO", "RM-REPLACE", "Replacement", "KG", PrMfgTypes.Buy);
        replacement.StockControl = true;
        db.IvStockMasters.AddRange(Stock("DEMO", "RM002", "Other material", "KG", PrMfgTypes.Buy), replacement);
        db.IvWarehouses.Add(new IvWarehouse
        {
            CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "WH01", IsActive = true, RowVersion = [1]
        });
        db.PrMachines.Add(new PrMachine
        {
            CompCode = "DEMO", BranchCode = "HQ", LocCode = "SITE", MachineCd = "MC-ISSUE-B",
            ProcessCd = "MACHINE-OP", Active = true
        });
        var balance = new IvBalLoc
        {
            CompanyCode = "DEMO", BranchCode = "HQ", ICode = "RM001", WhCode = "WH01", LocCode = "SITE",
            LotNo = string.Empty, IStatus = IvItemStatuses.Active, StdQty = 120m, StdUom = "KG",
            TransDate = new DateTime(2026, 9, 1)
        };
        db.IvBalLocs.Add(balance);
        await db.SaveChangesAsync();

        var workOrders = CreateSut(canViewMaterialIssue: true);
        var order = await CreateReleasedAsync(workOrders);
        var issuedMaterial = Assert.Single(order.Materials, x => x.ComponentCode == "RM001");
        var otherMaterial = Assert.Single(order.Materials, x => x.ComponentCode == "RM002");
        var operation = Assert.Single(order.Operations);
        var date = new DateTime(2026, 10, 1);
        var clock = new FixedCurrentDateService(date);
        var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "SITE");
        var access = ProductionLedgerTestFixture.Allow(MenuCodes.PlanningMaterialIssue);
        var issues = new ProductionMaterialIssueService(_factory, tenant, access, clock,
            new ProductionMaterialAllocationService(_factory, tenant, access, clock), new RunningNumberService(),
            new IvStockPostingRepository(), ProductionLedgerTestFixture.CreateInventoryPosting(_factory));
        var issueRequest = new ProductionMaterialIssueSaveRequest
        {
            WorkOrderNo = order.WorkOrderNo,
            WorkOrderOperationId = operation.Uid,
            SnapshotRevision = order.SnapshotRevision,
            SnapshotHash = order.SnapshotHash,
            ProductionQtyThisIssue = operation.PlannedOutputQty,
            TrxDateTime = date,
            RefNo = "AUTO",
            Lines =
            [
                new ProductionMaterialIssueLineRequest
                {
                    WorkOrderMaterialId = issuedMaterial.Uid,
                    IssueQty = issuedMaterial.RequiredQty,
                    Allocations = [new ProductionMaterialIssueAllocationRequest { FromBalLocId = balance.Id, BaseQty = issuedMaterial.RequiredBaseQty }]
                }
            ]
        };
        var created = await issues.CreateAsync(issueRequest);
        Assert.True(created.Succeeded, created.Message);
        var batchNo = created.Data!.BatchNo;
        var switched = await workOrders.SwitchMachineAsync(new ProductionWorkOrderMachineSwitchRequest
        {
            WorkOrderNo = order.WorkOrderNo, RowVersion = order.RowVersion,
            SnapshotRevision = order.SnapshotRevision, SnapshotHash = order.SnapshotHash,
            WorkOrderOperationId = operation.Uid, TargetMachineCode = "MC-ISSUE-B", Reason = "Backup machine"
        });
        var request = new ProductionWorkOrderMaterialReplaceRequest
        {
            WorkOrderNo = order.WorkOrderNo, RowVersion = order.RowVersion,
            SnapshotRevision = order.SnapshotRevision, SnapshotHash = order.SnapshotHash,
            WorkOrderMaterialId = otherMaterial.Uid, ReplacementComponentCode = "RM-REPLACE", Reason = "Shortage on another line"
        };
        var replaced = await workOrders.ReplaceMaterialAsync(request);
        var restricted = await CreateSut().ReplaceMaterialAsync(request);
        foreach (var blocked in new[] { switched, replaced, restricted })
        {
            Assert.False(blocked.Succeeded);
            Assert.Equal(IvMasterErrorCode.InUse, blocked.ErrorCode);
            Assert.Contains("Material Issue draft", blocked.Message, StringComparison.Ordinal);
        }
        Assert.Contains($"draft {batchNo}", switched.Message, StringComparison.Ordinal);
        Assert.Contains($"draft {batchNo}", replaced.Message, StringComparison.Ordinal);
        Assert.DoesNotContain($"draft {batchNo}", restricted.Message, StringComparison.Ordinal);

        var updated = await issues.UpdateAsync(batchNo, issueRequest);
        Assert.True(updated.Succeeded, updated.Message);
        var unchanged = await workOrders.GetAsync(order.WorkOrderNo);
        Assert.True(unchanged.Succeeded, unchanged.Message);
        Assert.Equal(order.SnapshotRevision, unchanged.Data!.SnapshotRevision);
        Assert.Equal(order.SnapshotHash, unchanged.Data.SnapshotHash);
        Assert.Contains(unchanged.Data.Materials, x => x.Uid == otherMaterial.Uid && x.ComponentCode == "RM002");
        Assert.Equal("MC-CAPACITY", Assert.Single(Assert.Single(unchanged.Data.Operations).Machines, x => x.IsSelected).MachineCode);
        Assert.Empty(await db.ProductionMaterialMovements.ToListAsync());
        Assert.Empty(await db.StockPostings.ToListAsync());
    }

    [Fact]
    public async Task Work_order_preview_rejects_unknown_or_conflicting_legacy_override_targets()
    {
        await SeedMachineCurrentRouteAsync();
        var service = CreateSut();
        var request = Request(10m);
        request.MachineOverrides =
        [
            new() { OperationCode = "MISSING-OPERATION", TargetMachineCode = "MC-CAPACITY" }
        ];
        var missingOperation = await service.ProcessPreviewAsync(request);
        Assert.False(missingOperation.Succeeded);
        Assert.Contains("source operation", missingOperation.Message, StringComparison.OrdinalIgnoreCase);

        request.MachineOverrides = [];
        request.MaterialOverrides =
        [
            new()
            {
                ConsumingOperationCode = "MACHINE-OP",
                MaterialSequence = 999,
                OriginalComponentCode = "RM001",
                ReplacementComponentCode = "RM001"
            }
        ];
        var conflictingLine = await service.ProcessPreviewAsync(request);
        Assert.False(conflictingLine.Succeeded);
        Assert.Contains("source material line", conflictingLine.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Initial_overrides_use_exact_sources_across_repeated_processes_and_replacements(bool deliveryRequest)
    {
        await SeedMachineCurrentRouteAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var header = await db.PrBomHdrs.Include(x => x.RouteSteps).ThenInclude(x => x.Operations)
                .Include(x => x.Lines).SingleAsync(x => x.ProdCode == "FG001");
            var step = Assert.Single(header.RouteSteps);
            var first = Assert.Single(step.Operations);
            first.IsFinalOperation = false;
            var second = new PrBomOperation
            {
                CompanyCode = "DEMO", WorkCentreCode = "WC01", OutputItemCode = "FG001",
                CentralSequence = 20, OutputBaseQty = 1m, OutputUom = "PCS", OperationCode = first.OperationCode,
                ProcessSequence = 20, ProcessType = PrProcessTypes.Machine, IsFinalOperation = true, RowVersion = [1],
                Machines =
                [
                    new PrBomMachineOption
                    {
                        MachineCode = "MC-SECOND", IsPrimary = true, Priority = 1, CycleSeconds = 30m,
                        OutputPerCycle = 1m, ParallelMachineCount = 1, RowVersion = [1]
                    }
                ]
            };
            step.Operations.Add(second);
            header.Operations.Add(second);
            header.Lines.Add(new PrDefBOM
            {
                CompanyCode = "DEMO", ProdCode = "FG001", ICode = "RM-SECOND", StdQty = 2m, StdUom = "KG",
                SeqNo = 2, Operation = second, Warehouse = "WH01", BranchCode = "HQ", LocationCode = "SITE", RowVersion = [1]
            });
            foreach (var code in new[] { "RM-SECOND", "RM-CHOICE-A", "RM-CHOICE-B" })
            {
                var stock = Stock("DEMO", code, code, "KG", PrMfgTypes.Buy);
                stock.StockControl = true;
                db.IvStockMasters.Add(stock);
            }
            var originalStock = await db.IvStockMasters.SingleAsync(x => x.ICode == "RM001");
            originalStock.StockControl = true;
            db.IvWarehouses.Add(new IvWarehouse
            {
                CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "WH01", RowVersion = [1]
            });
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO", BranchCode = "HQ", ICode = "RM001", WhCode = "WH01", LocCode = "SITE",
                IStatus = IvItemStatuses.Active, StdQty = 3m, StdUom = "KG"
            });
            db.PrMachines.Add(new PrMachine
            {
                CompCode = "DEMO", MachineCd = "MC-SECOND-B", ProcessCd = first.OperationCode, Active = true
            });
            await db.SaveChangesAsync();
        }

        var service = CreateSut();
        var manual = Request(10m);
        var fromDeliveryRequest = deliveryRequest
            ? DeliveryRequestRequest(await SeedDeliveryRequestAsync("DR-OVERRIDE-SOURCE", 20m), 10m)
            : null;
        Task<IvMasterOperationResult<ProductionWorkOrderPreview>> PreviewAsync() => fromDeliveryRequest is not null
            ? service.PreviewFromDeliveryRequestAsync(fromDeliveryRequest)
            : service.ProcessPreviewAsync(manual);
        void SetChoices(ProductionWorkOrderInitialMachineOverride machine, params ProductionWorkOrderInitialMaterialOverride[] materials)
        {
            manual.MachineOverrides = [machine];
            manual.MaterialOverrides = materials;
            if (fromDeliveryRequest is not null)
            {
                fromDeliveryRequest.MachineOverrides = manual.MachineOverrides;
                fromDeliveryRequest.MaterialOverrides = materials;
            }
        }

        var initial = await PreviewAsync();
        Assert.True(initial.Succeeded, initial.Message);
        var sourceOperation = initial.Data!.Operations.Single(x => x.ProcessSequence == 20);
        var sourceMaterial = initial.Data.Materials.Single(x => x.ComponentCode == "RM-SECOND");
        Assert.NotNull(sourceOperation.OverrideSource);
        Assert.NotNull(sourceMaterial.OverrideSource);
        Assert.Equal(sourceOperation.OverrideSource, sourceMaterial.OverrideSource.Operation);
        Assert.NotNull(sourceMaterial.OverrideSource.SourceBomLineId);

        SetChoices(new() { OperationCode = sourceOperation.OperationCode, TargetMachineCode = "MC-SECOND-B" });
        Assert.False((await PreviewAsync()).Succeeded);

        var machine = new ProductionWorkOrderInitialMachineOverride
        {
            Source = sourceOperation.OverrideSource, TargetMachineCode = "MC-SECOND-B", Reason = "  Backup machine  "
        };
        var replacement = new ProductionWorkOrderInitialMaterialOverride
        {
            Source = sourceMaterial.OverrideSource, ReplacementComponentCode = "RM001", ComponentQtyPerParent = 2m,
            Reason = "  Material shortage  "
        };
        SetChoices(machine, replacement, replacement);
        Assert.False((await PreviewAsync()).Succeeded);

        SetChoices(machine, new ProductionWorkOrderInitialMaterialOverride
        {
            Source = sourceMaterial.OverrideSource with { SourceBomHdrId = long.MaxValue },
            ReplacementComponentCode = "RM-CHOICE-A"
        });
        Assert.False((await PreviewAsync()).Succeeded);

        SetChoices(machine, replacement);
        var shared = await PreviewAsync();
        Assert.True(shared.Succeeded, shared.Message);
        Assert.Equal(2, shared.Data!.Materials.Count);
        Assert.All(shared.Data.Materials, row =>
        {
            Assert.Equal("RM001", row.ComponentCode);
            Assert.Equal(3m, row.CurrentAvailableQty);
            Assert.True(row.SharesAvailableStock);
        });

        replacement.ReplacementComponentCode = "RM-CHOICE-A";
        SetChoices(machine, replacement);
        var changed = await PreviewAsync();
        Assert.True(changed.Succeeded, changed.Message);
        var changedLine = changed.Data!.Materials.Single(x => x.ComponentCode == "RM-CHOICE-A");
        Assert.Null(changedLine.SourceBomLineId);
        Assert.Equal(sourceMaterial.OverrideSource, changedLine.OverrideSource);
        Assert.Equal(sourceOperation.OverrideSource,
            changed.Data.Operations.Single(x => x.ProcessSequence == 20).Machines.Single(x => x.IsSelected).OverrideSource);

        replacement.Source = changedLine.OverrideSource;
        replacement.ReplacementComponentCode = "RM-CHOICE-B";
        var changedAgain = await PreviewAsync();
        Assert.True(changedAgain.Succeeded, changedAgain.Message);
        Assert.Equal(sourceMaterial.OverrideSource,
            changedAgain.Data!.Materials.Single(x => x.ComponentCode == "RM-CHOICE-B").OverrideSource);

        var saved = fromDeliveryRequest is not null
            ? await service.CreateAndReleaseFromDeliveryRequestAsync(fromDeliveryRequest)
            : await service.CreateDraftAsync(manual);
        Assert.True(saved.Succeeded, saved.Message);
        var reloaded = await service.GetAsync(saved.Data!.WorkOrderNo);
        Assert.True(reloaded.Succeeded, reloaded.Message);
        Assert.Equal(new[] { "RM001", "RM-CHOICE-B" }, reloaded.Data!.Materials.Select(x => x.ComponentCode));
        Assert.Equal("MC-CAPACITY", reloaded.Data.Operations.Single(x => x.ProcessSequence == 10).Machines.Single(x => x.IsSelected).MachineCode);
        Assert.Equal("MC-SECOND-B", reloaded.Data.Operations.Single(x => x.ProcessSequence == 20).Machines.Single(x => x.IsSelected).MachineCode);
        await using var verify = await _factory.CreateDbContextAsync();
        var audit = await verify.ProductionAuditEvents.SingleAsync(x =>
            x.WorkOrderId == saved.Data.Uid && x.EventType == ProductionAuditEventTypes.Created);
        using var details = System.Text.Json.JsonDocument.Parse(audit.DetailsJson!);
        var recordedMachine = Assert.Single(details.RootElement.GetProperty("MachineOverrides").EnumerateArray());
        var recordedMaterial = Assert.Single(details.RootElement.GetProperty("MaterialOverrides").EnumerateArray());
        Assert.Equal("MC-SECOND-B", recordedMachine.GetProperty("TargetMachineCode").GetString());
        Assert.Equal("RM-CHOICE-B", recordedMaterial.GetProperty("ReplacementComponentCode").GetString());
        Assert.Equal("Backup machine", recordedMachine.GetProperty("Reason").GetString());
        Assert.Equal("Material shortage", recordedMaterial.GetProperty("Reason").GetString());
        Assert.Empty(await verify.ProductionMaterialMovements.ToListAsync());
        Assert.Empty(await verify.StockPostings.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Initial_off_list_material_requires_approval_and_reason_in_preview_and_create(bool deliveryRequest)
    {
        await SeedMachineCurrentRouteAsync();
        await using var db = await _factory.CreateDbContextAsync();
        var item = Stock("DEMO", "RM-APPROVAL", "Stock substitute", "KG", PrMfgTypes.Buy);
        item.StockControl = true;
        db.IvStockMasters.Add(item);
        await db.SaveChangesAsync();

        var manual = Request(10m);
        var delivery = deliveryRequest
            ? DeliveryRequestRequest(await SeedDeliveryRequestAsync("DR-APPROVAL-TEST", 20m), 10m)
            : null;
        Task<IvMasterOperationResult<ProductionWorkOrderPreview>> PreviewAsync(ProductionWorkOrderService service) => delivery is null
            ? service.ProcessPreviewAsync(manual) : service.PreviewFromDeliveryRequestAsync(delivery);
        Task<IvMasterOperationResult<ProductionWorkOrderDetail>> CreateAsync(ProductionWorkOrderService service) => delivery is null
            ? service.CreateDraftAsync(manual) : service.CreateDraftFromDeliveryRequestAsync(delivery);
        Task<IvMasterOperationResult<ProductionWorkOrderDetail>> ReleaseAsync(ProductionWorkOrderService service) => delivery is null
            ? service.CreateAndReleaseAsync(manual) : service.CreateAndReleaseFromDeliveryRequestAsync(delivery);

        var approver = CreateSut();
        var initial = await PreviewAsync(approver);
        Assert.True(initial.Succeeded, initial.Message);
        var choice = new ProductionWorkOrderInitialMaterialOverride
        {
            Source = Assert.Single(initial.Data!.Materials).OverrideSource,
            ReplacementComponentCode = item.ICode,
            Reason = "  "
        };
        manual.MaterialOverrides = [choice];
        if (delivery is not null) delivery.MaterialOverrides = [choice];

        var preview = await PreviewAsync(approver);
        Assert.Equal(IvMasterErrorCode.Validation, preview.ErrorCode);
        Assert.Contains("reason", preview.Message, StringComparison.OrdinalIgnoreCase);
        var directRelease = await ReleaseAsync(approver);
        Assert.Equal(IvMasterErrorCode.Validation, directRelease.ErrorCode);
        Assert.Contains("reason", directRelease.Message, StringComparison.OrdinalIgnoreCase);

        choice.Reason = "  Approved alternate is unavailable  ";
        var editor = CreateSut(deniedPermission: ProductionPermissionCodes.Release);
        Assert.Equal(IvMasterErrorCode.AccessDenied, (await PreviewAsync(editor)).ErrorCode);
        Assert.Equal(IvMasterErrorCode.AccessDenied, (await CreateAsync(editor)).ErrorCode);
        Assert.Empty(await db.ProductionWorkOrders.ToListAsync());

        var released = await ReleaseAsync(approver);
        Assert.True(released.Succeeded, released.Message);
        Assert.Equal(item.ICode, Assert.Single(released.Data!.Materials).ComponentCode);
        Assert.Empty(await db.StockPostings.ToListAsync());
    }

    [Fact]
    public async Task Create_draft_applies_initial_machine_and_material_overrides_in_one_step()
    {
        await SeedMachineCurrentRouteAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.PrMachines.Add(new PrMachine
            {
                CompCode = "DEMO",
                MachineCd = "MC-NEW-B",
                MachineDes = "Machine B on Create",
                ProcessCd = "MACHINE-OP",
                Active = true,
                HourlyCost = 75m
            });
            var rep = Stock("DEMO", "RM-NEW-SUB", "Replacement on Create", "KG", PrMfgTypes.Buy);
            rep.StockControl = true;
            db.IvStockMasters.Add(rep);
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var req = Request(10m);
        req.MachineOverrides =
        [
            new ProductionWorkOrderInitialMachineOverride
            {
                OperationCode = "MACHINE-OP",
                TargetMachineCode = "MC-NEW-B",
                Reason = "Backup machine"
            }
        ];
        req.MaterialOverrides =
        [
            new ProductionWorkOrderInitialMaterialOverride
            {
                ConsumingOperationCode = "MACHINE-OP",
                OriginalComponentCode = "RM001",
                ReplacementComponentCode = "RM-NEW-SUB",
                ComponentQtyPerParent = 4m,
                Reason = "Material shortage"
            }
        ];

        var preview = await sut.ProcessPreviewAsync(req);
        Assert.True(preview.Succeeded, preview.Message);
        Assert.Equal("MC-NEW-B", Assert.Single(Assert.Single(preview.Data!.Operations).Machines, m => m.IsSelected).MachineCode);
        Assert.Equal("RM-NEW-SUB", Assert.Single(preview.Data.Materials).ComponentCode);

        var created = await sut.CreateAndReleaseAsync(req);
        Assert.True(created.Succeeded, created.Message);
        Assert.Equal(ProductionWorkOrderStatuses.Released, created.Data!.Status);
        Assert.Equal("MC-NEW-B", Assert.Single(Assert.Single(created.Data.Operations).Machines, m => m.IsSelected).MachineCode);
        Assert.Equal("RM-NEW-SUB", Assert.Single(created.Data.Materials).ComponentCode);
    }

    [Fact]
    public async Task Get_and_preview_populate_live_current_available_stock_on_materials()
    {
        await SeedMachineCurrentRouteAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            if (!await db.IvWarehouses.AnyAsync(x => x.CompanyCode == "DEMO" && x.BranchCode == "HQ" && x.WarehouseCode == "WH01"))
            {
                db.IvWarehouses.Add(new IvWarehouse
                {
                    CompanyCode = "DEMO",
                    BranchCode = "HQ",
                    WarehouseCode = "WH01",
                    WarehouseDesc = "Main Warehouse",
                    IsActive = true,
                    RowVersion = [1]
                });
            }
            var rm = await db.IvStockMasters.SingleAsync(x => x.ICode == "RM001");
            rm.StockControl = true;
            db.IvBalLocs.Add(new IvBalLoc
            {
                CompanyCode = "DEMO",
                BranchCode = "HQ",
                ICode = "RM001",
                WhCode = "WH01",
                LocCode = "BIN1",
                LotNo = string.Empty,
                IStatus = IvItemStatuses.Active,
                StdQty = 12.5m,
                StdUom = "KG",
                TransDate = new DateTime(2026, 9, 1)
            });
            await db.SaveChangesAsync();
        }

        var sut = CreateSut();
        var preview = await sut.ProcessPreviewAsync(Request(10m));
        Assert.True(preview.Succeeded, preview.Message);
        Assert.Equal(12.5m, Assert.Single(preview.Data!.Materials).CurrentAvailableQty);

        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);
        Assert.Equal(12.5m, Assert.Single(created.Data!.Materials).CurrentAvailableQty);

        var fetched = await sut.GetAsync(created.Data.WorkOrderNo);
        Assert.True(fetched.Succeeded, fetched.Message);
        Assert.Equal(12.5m, Assert.Single(fetched.Data!.Materials).CurrentAvailableQty);
    }

    [Fact]
    public async Task Stock_estimates_in_work_order_units_share_the_issue_cutoff_and_draft_reservations()
    {
        await SeedMachineCurrentRouteAsync();
        var asOf = new DateTime(2026, 10, 1, 0, 15, 0);
        var clock = new FixedCurrentDateService(asOf, asOf);
        var service = CreateSut(clock: clock);
        await using var db = await _factory.CreateDbContextAsync();
        var materialDefinition = await db.PrDefBOMs.SingleAsync();
        materialDefinition.StdQty = 5m;
        materialDefinition.StdUom = "BAG";
        materialDefinition.ScrapPercent = 0m;
        var item = await db.IvStockMasters.SingleAsync(x => x.ICode == "RM001");
        item.StockControl = true;
        item.LotControl = true;
        db.IvItemUomConversions.Add(new IvItemUomConversion
        {
            CompanyCode = "DEMO", ItemCode = "RM001", FromUom = "BAG", ToUom = "KG", ToQty = 10m, RowVersion = [1]
        });
        db.IvWarehouses.AddRange(
            new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "WH01", RowVersion = [1] },
            new IvWarehouse { CompanyCode = "DEMO", BranchCode = "HQ", WarehouseCode = "SUB", WarehouseType = "SUBCON", RowVersion = [1] },
            new IvWarehouse { CompanyCode = "DEMO", BranchCode = "OTHER", WarehouseCode = "WH01", RowVersion = [1] });
        var expiresToday = new IvLot { CompanyCode = "DEMO", ICode = "RM001", LotNo = "TODAY", ExpiryDate = asOf.Date };
        var expired = new IvLot { CompanyCode = "DEMO", ICode = "RM001", LotNo = "EXPIRED", ExpiryDate = asOf.Date.AddDays(-1) };
        db.IvLots.AddRange(expiresToday, expired);
        IvBalLoc Pile(IvLot lot, string bin, decimal qty, string branch = "HQ", string warehouse = "WH01", string unit = "KG") => new()
        {
            CompanyCode = "DEMO", BranchCode = branch, ICode = "RM001", WhCode = warehouse, LocCode = bin,
            Lot = lot, LotNo = lot.LotNo, IStatus = IvItemStatuses.Active, StdQty = qty, StdUom = unit,
            TransDate = asOf.Date.AddDays(-7)
        };
        var usable = Pile(expiresToday, "SITE", 120m);
        db.IvBalLocs.AddRange(usable, Pile(expired, "EXPIRED", 50m), Pile(expiresToday, "OTHER", 200m, branch: "OTHER"),
            Pile(expiresToday, "SUB", 500m, warehouse: "SUB"), Pile(expiresToday, "WRONG-UOM", 700m, unit: "PCS"));
        await db.SaveChangesAsync();
        db.IvTrxHistories.Add(new IvTrxHistory
        {
            CompanyCode = "DEMO", BranchCode = "HQ", ICode = "RM001", TrxDtTime = asOf.AddHours(1),
            ToBalLocId = usable.Id, ToStdQty = 20m, ToStdUom = "KG", BatchNo = 99
        });
        await db.SaveChangesAsync();

        var order = await CreateReleasedAsync(service);
        var line = Assert.Single(order.Materials);
        Assert.Equal(("BAG", 2m, 20m), (line.RequiredUom, line.RequiredQty, line.RequiredBaseQty));
        var preview = await service.ProcessPreviewAsync(Request(10m));
        Assert.True(preview.Succeeded, preview.Message);
        Assert.Equal(10m, Assert.Single(preview.Data!.Materials).CurrentAvailableQty);

        var tenant = InventoryTenantTestHelper.CreateTenantContext(location: "SITE");
        var access = ProductionLedgerTestFixture.Allow(MenuCodes.PlanningMaterialIssue);
        var issues = new ProductionMaterialIssueService(_factory, tenant, access, clock,
            new ProductionMaterialAllocationService(_factory, tenant, access, clock), new RunningNumberService(),
            new IvStockPostingRepository(), ProductionLedgerTestFixture.CreateInventoryPosting(_factory));
        var operation = Assert.Single(order.Operations);
        var issue = await issues.CreateAsync(new ProductionMaterialIssueSaveRequest
        {
            WorkOrderNo = order.WorkOrderNo, WorkOrderOperationId = operation.Uid,
            SnapshotRevision = order.SnapshotRevision, SnapshotHash = order.SnapshotHash,
            ProductionQtyThisIssue = operation.PlannedOutputQty, TrxDateTime = asOf, RefNo = "AUTO",
            Lines = [new()
            {
                WorkOrderMaterialId = line.Uid, IssueQty = 2m,
                Allocations = [new() { FromBalLocId = usable.Id, BaseQty = 20m }]
            }]
        });
        Assert.True(issue.Succeeded, issue.Message);

        var persisted = await service.GetAsync(order.WorkOrderNo);
        Assert.True(persisted.Succeeded, persisted.Message);
        var estimate = Assert.Single(persisted.Data!.Materials);
        Assert.Equal(8m, estimate.CurrentAvailableQty);
        Assert.Equal(asOf, estimate.StockAvailabilityAsOf);
        Assert.Equal(2m, estimate.OpenRequirementQty);

        var deliveryRequestId = await SeedDeliveryRequestAsync("DR-STOCK-ESTIMATE", 20m);
        var deliveryPreview = await service.PreviewFromDeliveryRequestAsync(DeliveryRequestRequest(deliveryRequestId, 10m));
        Assert.True(deliveryPreview.Succeeded, deliveryPreview.Message);
        Assert.Equal(8m, Assert.Single(deliveryPreview.Data!.Materials).CurrentAvailableQty);

        var stockChoice = await service.GetReplacementStockEstimateAsync("RM001", "BAG", "WH01");
        Assert.True(stockChoice.Succeeded, stockChoice.Message);
        Assert.Equal(new ProductionWorkOrderStockEstimate("WH01", "BAG", 8m, asOf), stockChoice.Data);
        Assert.Equal(80m, (await service.GetReplacementStockEstimateAsync("RM001", "KG", "WH01")).Data!.AvailableQty);
        Assert.Null((await service.GetReplacementStockEstimateAsync("RM001", "PCS", "WH01")).Data!.AvailableQty);
        Assert.Null((await service.GetReplacementStockEstimateAsync("RM001", "BAG", "UNKNOWN")).Data!.AvailableQty);
        Assert.Equal(0m, (await service.GetReplacementStockEstimateAsync("RM001", "BAG", "SUB")).Data!.AvailableQty);
        Assert.Equal(20m, (await CreateSut(branch: "OTHER", clock: clock)
            .GetReplacementStockEstimateAsync("RM001", "BAG", "WH01")).Data!.AvailableQty);
        var nextDay = asOf.AddDays(1);
        Assert.Equal(0m, (await CreateSut(clock: new FixedCurrentDateService(nextDay, nextDay))
            .GetReplacementStockEstimateAsync("RM001", "BAG", "WH01")).Data!.AvailableQty);

        Assert.Empty(await db.ProductionMaterialMovements.ToListAsync());
        Assert.Empty(await db.StockPostings.ToListAsync());
    }

    [Fact]
    public async Task Refresh_draft_allows_optional_reason_with_default_audit_message()
    {
        await SeedMachineCurrentRouteAsync();
        var sut = CreateSut();
        var created = await sut.CreateDraftAsync(Request(10m));
        Assert.True(created.Succeeded, created.Message);

        var preview = await sut.PreviewRefreshFromDefinitionAsync(created.Data!.WorkOrderNo);
        Assert.True(preview.Succeeded, preview.Message);

        var refreshed = await sut.RefreshDraftFromDefinitionAsync(new ProductionWorkOrderRefreshConfirm
        {
            WorkOrderNo = created.Data.WorkOrderNo,
            RowVersion = preview.Data!.RowVersion,
            SourceProductDefinitionRevisionId = preview.Data.SourceProductDefinitionRevisionId ?? 0,
            DefinitionSourceHashVersion = preview.Data.DefinitionSourceHashVersion,
            DefinitionSourceHash = preview.Data.DefinitionSourceHash,
            Reason = "   "
        });
        Assert.True(refreshed.Succeeded, refreshed.Message);
        Assert.Contains(refreshed.Data!.AuditEvents, e =>
            e.EventType == ProductionAuditEventTypes.Refreshed
            && !string.IsNullOrWhiteSpace(e.Reason));
    }

    private static IvStockMaster Stock(
        string company,
        string code,
        string description,
        string uom,
        string mfgType) => new()
    {
        CompanyCode = company,
        ICode = code,
        IDesc = description,
        StdUom = uom,
        DefWarehouse = "WH01",
        MfgType = mfgType,
        IsActive = true,
        RowVersion = [1]
    };
}

