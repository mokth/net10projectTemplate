using ErpWeb.Core.Production;
using ErpWeb.Core.Menus;
using ErpWeb.Core.Planning;
using ErpWeb.Model.Data;
using ErpWeb.Model.Entities.Planning;
using ErpWeb.Model.Entities.Production;
using ErpWeb.Tests.Production.Transaction;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ErpWeb.Tests.Planning.Transaction;

public sealed partial class ProductionWorkOrderSqlServerConcurrencyTests
{
    [Fact]
    public async Task Move_remaining_saves_one_destination_reservation_under_sql_server_locks()
    {
        var cs = TryResolveScratch();
        if (cs is null) return;

        await using var host = await Host.CreateAsync(cs);
        var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var machineA = $"A{suffix}";
        var machineB = $"B{suffix}";
        await host.EnableMachineRouteAsync(machineA, machineB);
        var draftRequest = host.DraftRequest();
        draftRequest.PlannedQty = 100m;
        var released = await host.CreateService().CreateAndReleaseAsync(draftRequest);
        Assert.True(released.Succeeded, released.Message);
        var competing = await host.SeedHierarchyAsync(includeMachine: true, includeOperationLabour: false);
        var requested = new DateTime(2026, 10, 2, 10, 0, 0);
        DateTime competingCompletion;
        MachineScheduleAdvancedRequest request;
        (int Revision, string? Hash, decimal MachineRate, decimal PlannedCost, decimal CostPerUnit) frozen;
        var operationId = Assert.Single(released.Data!.Operations).Uid;
        await using (var setup = await host.Factory.CreateDbContextAsync())
        {
            var material = await setup.ProductionWorkOrderMaterials.SingleAsync(x => x.WorkOrderOperationId == operationId);
            var operation = await setup.ProductionWorkOrderOperations.SingleAsync(x => x.Uid == operationId);
            setup.PrMachines.AddRange(
                new PrMachine { CompCode = Company, BranchCode = Branch, ProcessCd = operation.OperationCode, MachineCd = machineA, Active = true },
                new PrMachine { CompCode = Company, BranchCode = Branch, ProcessCd = operation.OperationCode, MachineCd = machineB, Active = true });
            var shiftCode = $"S{suffix}";
            setup.PrShifts.Add(new PrShift { CompCode = Company, ShiftCd = shiftCode,
                StartTm = requested.Date.AddHours(8), EndTm = requested.Date.AddHours(17) });
            setup.PrShiftGroups.Add(new PrShiftGroup { CompCode = Company, ShfGrpCd = shiftCode, ShiftCd = shiftCode });
            foreach (var machine in new[] { machineA, machineB })
            {
                for (var day = requested.Date.AddDays(-3); day <= requested.Date.AddDays(21); day = day.AddDays(1))
                {
                    var closed = day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
                    setup.PrShiftCalendars.Add(new PrShiftCalendar { CompCode = Company, MachineCode = machine,
                        Dt = day, DateCd = closed ? "O" : "W", ShfGrpCd = closed ? null : shiftCode });
                }
            }
            var pool = new ProductionBalLot
            {
                CompanyCode = Company, BranchCode = Branch, Kind = ProductionBalLotKinds.MaterialIn,
                WorkOrderId = released.Data.Uid, WorkOrderNo = released.Data.WorkOrderNo, WorkOrderMaterialId = material.Uid,
                ItemCode = material.ComponentCode, Qty = material.RequiredQty, BaseQty = material.RequiredBaseQty,
                Uom = material.RequiredUom ?? "PCS", BaseUom = material.BaseUom ?? "PCS",
                ConversionFactorToBase = material.ConversionFactorToBase, WarehouseCode = material.WarehouseCode ?? "WH01",
                LocationCode = material.LocationCode ?? "SITE", LotNo = "MOVE-INPUT",
                TotalCost = material.RequiredBaseQty * 2m, AverageUnitCost = 2m, LastMovementDate = requested.Date.AddDays(-2)
            };
            setup.ProductionBalLots.Add(pool);
            await setup.SaveChangesAsync();
            await ProductionLedgerTestFixture.SeedVerifiedPoolAsync(setup, pool);
            await ProductionLedgerTestFixture.SeedActiveEpochAsync(setup, company: Company, branch: Branch);
        }
        var outputs = ProductionLedgerTestFixture.CreateProductionOutputService(host.Factory,
            startingSequence: Random.Shared.Next(10_000, 900_000), businessDate: requested.Date.AddDays(3));
        var firstRun = await outputs.CreateAsync(new ProductionOutputCreateRequest
        {
            WorkOrderOperationId = operationId, CreateRequestId = Guid.NewGuid().ToString("N"),
            ProductionDate = requested.Date.AddDays(-1).AddHours(9), GoodQty = 30m, ActualMachineCode = machineA
        });
        Assert.True(firstRun.Succeeded, firstRun.Message);
        var firstPosted = await outputs.PostAsync(firstRun.Data!.Uid);
        Assert.True(firstPosted.Succeeded, firstPosted.Message);
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            var order = await db.ProductionWorkOrders.Include(x => x.Operations).ThenInclude(x => x.Machines)
                .SingleAsync(x => x.WorkOrderNo == released.Data!.WorkOrderNo);
            var operation = Assert.Single(order.Operations);
            var source = Assert.Single(operation.Machines, x => x.IsSelected);
            var destination = Assert.Single(operation.Machines, x => x.MachineCode == machineB);
            Assert.Equal(ProductionWorkOrderStatuses.InProgress, order.Status);
            Assert.Equal(70m, operation.RemainingQty);
            frozen = (order.SnapshotRevision, order.SnapshotHash, source.MachineRatePerHour,
                source.PlannedCostAmount, source.CostPerOutputUnit);
            request = new MachineScheduleAdvancedRequest
            {
                WorkOrderId = order.Uid, OperationId = operation.Uid, WorkOrderMachineId = source.Uid,
                MachineCode = machineA, DestinationMachineId = destination.Uid,
                ExpectedWorkOrderRowVersion = order.RowVersion, ExpectedWorkOrderScheduleRevision = order.ScheduleRevision,
                ExpectedMachineRowVersion = source.RowVersion, ExpectedMachineScheduleRevision = source.ScheduleRevision,
                ExpectedDestinationRowVersion = destination.RowVersion, ExpectedDestinationScheduleRevision = destination.ScheduleRevision,
                RequestedStart = requested, IncludeRestartSetup = false, Reason = "Move the remaining work"
            };
            var other = await db.ProductionWorkOrders.Include(x => x.Operations).ThenInclude(x => x.Machines)
                .SingleAsync(x => x.Uid == competing.WorkOrderId);
            other.BranchCode = "SOUTH";
            other.Status = ProductionWorkOrderStatuses.Released;
            var otherOperation = Assert.Single(other.Operations);
            var otherMachine = Assert.Single(otherOperation.Machines);
            otherMachine.MachineCode = machineB;
            otherMachine.CycleSeconds = 60m;
            var otherAllocation = await SeedPrototypeBookingAsync(db, other, otherOperation, otherMachine,
                requested, 10m, requested.AddHours(-1));
            competingCompletion = otherAllocation.EndDateTime;
        }

        var disabled = await host.CreateAdvancedPlanningService().PreviewMoveRemainingAsync(request);
        Assert.True(disabled.Succeeded, disabled.Message);
        Assert.False(disabled.Data!.CanCommit);
        var hiddenCosts = host.CreateService(canViewCost: false);
        var hiddenOrder = await hiddenCosts.GetAsync(released.Data.WorkOrderNo);
        Assert.True(hiddenOrder.Succeeded, hiddenOrder.Message);
        Assert.All(Assert.Single(hiddenOrder.Data!.Operations).Machines, machine => Assert.Equal(0m, machine.MachineRatePerHour));
        var hiddenCandidates = await hiddenCosts.GetEligibleMachinesAsync(released.Data.WorkOrderNo, operationId);
        Assert.True(hiddenCandidates.Succeeded, hiddenCandidates.Message);
        Assert.All(hiddenCandidates.Data!, machine => Assert.Equal(0m, machine.MachineRatePerHour));
        var calendars = new ProductionCalendarScheduleDataLoader(host.Factory);
        MachineScheduleAdvancedPlanningService MoveService() => host.CreateAdvancedPlanningService(moveRemainingEnabled: true, calendars);
        var service = MoveService();
        var destinations = await service.GetMoveDestinationsAsync(request.WorkOrderId, request.OperationId, request.WorkOrderMachineId);
        Assert.True(destinations.Succeeded, destinations.Message);
        Assert.Equal(machineB, Assert.Single(destinations.Data!).MachineCode);
        var preview = await service.PreviewMoveRemainingAsync(request);
        Assert.True(preview.Succeeded, preview.Message);
        Assert.True(preview.Data!.CanCommit, string.Join(Environment.NewLine, preview.Data.Blockers));
        Assert.Equal(machineB, preview.Data.DestinationMachineCode);
        Assert.Equal(70m, preview.Data.ScheduledQty);
        Assert.Equal(competingCompletion, preview.Data.ProposedStart);
        Assert.Equal(competingCompletion.AddMinutes(70), preview.Data.ProposedCompletion);
        Assert.NotEmpty(preview.Data.CurrentIntervals);

        await using (var split = await host.Factory.CreateDbContextAsync())
        {
            var segment = await split.ProductionMachineScheduleSegments.SingleAsync(x => x.WorkOrderMachineId == request.WorkOrderMachineId);
            var originalKind = segment.SegmentKind;
            segment.SegmentKind = ProductionMachineScheduleSegmentKinds.ManualSplit;
            await split.SaveChangesAsync();
            var splitPreview = await service.PreviewMoveRemainingAsync(request);
            Assert.False(splitPreview.Data?.CanCommit ?? false);
            Assert.Contains("split schedule", splitPreview.Message ?? string.Join(Environment.NewLine, splitPreview.Data?.Blockers ?? []));
            segment.SegmentKind = originalKind;
            await split.SaveChangesAsync();
        }

        await SetAcceptancePinAsync(host, request.WorkOrderMachineId, pinned: true);
        var pinned = await service.CommitMoveRemainingAsync(request with { PreviewToken = preview.Data.PreviewToken });
        Assert.False(pinned.Succeeded);
        Assert.Contains("pin", pinned.Message, StringComparison.OrdinalIgnoreCase);
        await SetAcceptancePinAsync(host, request.WorkOrderMachineId, pinned: false);
        preview = await service.PreviewMoveRemainingAsync(request);
        Assert.True(preview.Data?.CanCommit, string.Join(Environment.NewLine, preview.Data?.Blockers ?? []));

        var maintenance = new PrMachineMaintenanceService(host.Factory,
            InventoryTenantTestHelper.CreateTenantContext(branch: Branch, location: "SITE"),
            new PlanningMasterAccess(ProductionLedgerTestFixture.Allow(MenuCodes.PlanningMachineMaintenance)),
            NullLogger<PrMachineMaintenanceService>.Instance);
        var downtimeEnd = competingCompletion.AddMinutes(10);
        var downtime = await maintenance.CreateAsync(new PrMacMaintenance
        {
            MacCode = machineB, MType = PrMaintenanceTypes.Breakdown, Status = PrMaintenanceStatuses.Open,
            Description = "Acceptance downtime", TrxDate = competingCompletion.Date,
            StartDateTime = competingCompletion, EndDateTime = downtimeEnd
        });
        Assert.True(downtime.Succeeded, downtime.Message);
        var staleDowntime = await service.CommitMoveRemainingAsync(request with { PreviewToken = preview.Data!.PreviewToken });
        Assert.False(staleDowntime.Succeeded);
        preview = await service.PreviewMoveRemainingAsync(request);
        Assert.True(preview.Data?.CanCommit, string.Join(Environment.NewLine, preview.Data?.Blockers ?? []));
        Assert.Equal(downtimeEnd, preview.Data!.ProposedStart);

        var reviewed = request with { PreviewToken = preview.Data.PreviewToken };
        var interrupted = MoveService();
        interrupted.OnPersistStageAsync = stage => stage == "AfterAllocations"
            ? Task.FromException(new InvalidOperationException("Test allocation failure")) : Task.CompletedTask;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => interrupted.CommitMoveRemainingAsync(reviewed));
        Assert.Equal("Test allocation failure", failure.Message);
        await using (var unchanged = await host.Factory.CreateDbContextAsync())
        {
            Assert.Null(await unchanged.ProductionWorkOrderOperations.Where(x => x.Uid == request.OperationId)
                .Select(x => x.RemainingScheduleMachineId).SingleAsync());
            Assert.Equal(request.WorkOrderMachineId, await unchanged.ProductionMachineScheduleSegmentSets
                .Where(x => x.WorkOrderId == request.WorkOrderId && x.IsCurrent).Select(x => x.WorkOrderMachineId).SingleAsync());
        }

        MachineScheduleAdvancedRequest southRequest;
        await using (var southDb = await host.Factory.CreateDbContextAsync())
        {
            var southOrder = await southDb.ProductionWorkOrders.Include(x => x.Operations).ThenInclude(x => x.Machines)
                .SingleAsync(x => x.Uid == competing.WorkOrderId);
            var southOperation = Assert.Single(southOrder.Operations);
            var southMachine = Assert.Single(southOperation.Machines);
            southRequest = new()
            {
                WorkOrderId = southOrder.Uid, OperationId = southOperation.Uid,
                WorkOrderMachineId = southMachine.Uid, MachineCode = machineB,
                ExpectedWorkOrderRowVersion = southOrder.RowVersion, ExpectedWorkOrderScheduleRevision = southOrder.ScheduleRevision,
                ExpectedMachineRowVersion = southMachine.RowVersion, ExpectedMachineScheduleRevision = southMachine.ScheduleRevision,
                RequestedStart = downtimeEnd, Reason = "Schedule the branch's released order on the shared machine"
            };
        }
        var southScheduler = host.CreateAdvancedPlanningService(calendars: calendars, branch: "SOUTH");
        var southPreview = await southScheduler.PreviewInsertAsync(southRequest);
        Assert.True(southPreview.Data?.CanCommit, southPreview.Message ?? string.Join(Environment.NewLine, southPreview.Data?.Blockers ?? []));
        var bookingStaged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commitBooking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        southScheduler.OnPersistStageAsync = stage =>
        {
            if (stage != "AfterAllocations") return Task.CompletedTask;
            bookingStaged.TrySetResult();
            return commitBooking.Task;
        };
        var southBooking = southScheduler.CommitInsertAsync(southRequest with { PreviewToken = southPreview.Data!.PreviewToken });
        try
        {
            var firstFinished = await Task.WhenAny(bookingStaged.Task, southBooking).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(firstFinished == bookingStaged.Task, southBooking.IsCompletedSuccessfully ? southBooking.Result.Message : "Branch booking did not reach the save point.");
            var overlappingMove = service.CommitMoveRemainingAsync(reviewed);
            commitBooking.TrySetResult();
            Assert.True((await southBooking).Succeeded, southBooking.Result.Message);
            Assert.False((await overlappingMove).Succeeded);
        }
        finally
        {
            commitBooking.TrySetResult();
        }

        request = request with { RequestedStart = downtimeEnd };
        preview = await service.PreviewMoveRemainingAsync(request);
        Assert.True(preview.Data?.CanCommit, preview.Message ?? string.Join(Environment.NewLine, preview.Data?.Blockers ?? []));
        Assert.Equal(southPreview.Data.ProposedCompletion, preview.Data!.ProposedStart);
        reviewed = request with { PreviewToken = preview.Data.PreviewToken };
        var results = await Task.WhenAll(
            service.CommitMoveRemainingAsync(reviewed),
            MoveService().CommitMoveRemainingAsync(reviewed));
        Assert.Single(results, result => result.Succeeded);
        Assert.Single(results, result => !result.Succeeded);

        await using var verify = await host.Factory.CreateDbContextAsync();
        var saved = await verify.ProductionWorkOrders.Include(x => x.Operations).ThenInclude(x => x.Machines)
            .SingleAsync(x => x.Uid == request.WorkOrderId);
        var savedOperation = Assert.Single(saved.Operations);
        var costingMachine = Assert.Single(savedOperation.Machines, x => x.IsSelected);
        Assert.Equal(request.WorkOrderMachineId, costingMachine.Uid);
        Assert.Equal(request.DestinationMachineId, savedOperation.RemainingScheduleMachineId);
        Assert.Equal(frozen, (saved.SnapshotRevision, saved.SnapshotHash, costingMachine.MachineRatePerHour,
            costingMachine.PlannedCostAmount, costingMachine.CostPerOutputUnit));
        var set = await verify.ProductionMachineScheduleSegmentSets.SingleAsync(x => x.WorkOrderId == saved.Uid && x.IsCurrent);
        Assert.Equal(request.DestinationMachineId, set.WorkOrderMachineId);
        Assert.Equal(ProductionMachineScheduleSegmentSetModes.RemainingOnly, set.Mode);
        Assert.Equal(70m, set.PlannedQtyBasis);
        var allocation = await verify.ProductionMachineScheduleAllocations.SingleAsync(x => x.WorkOrderId == saved.Uid);
        Assert.Equal(set.WorkOrderMachineId, allocation.WorkOrderMachineId);
        Assert.True(await verify.ProductionMachineScheduleAllocationSegments.AnyAsync(x => x.AllocationId == allocation.Uid));
        Assert.True(await verify.ProductionMachineScheduleSegments.AnyAsync(x => x.WorkOrderMachineId == costingMachine.Uid
            && x.SegmentStatus == ProductionMachineScheduleSegmentStatuses.Superseded));
        var capacity = await new ProductionMachineCapacityService(host.Factory).LoadAsync(verify, Company, [machineA, machineB]);
        Assert.False(capacity.HasBlockers, string.Join(Environment.NewLine, capacity.Blockers));
        Assert.Empty(capacity.GetOccupied(machineA));
        Assert.Equal(2, capacity.GetOccupied(machineB).Count);

        var scheduledMachine = savedOperation.GetSchedulingMachine()!;
        var returnRequest = reviewed with
        {
            WorkOrderMachineId = scheduledMachine.Uid, MachineCode = machineB,
            ExpectedWorkOrderRowVersion = saved.RowVersion, ExpectedWorkOrderScheduleRevision = saved.ScheduleRevision,
            ExpectedMachineRowVersion = scheduledMachine.RowVersion, ExpectedMachineScheduleRevision = scheduledMachine.ScheduleRevision,
            DestinationMachineId = costingMachine.Uid, ExpectedDestinationRowVersion = costingMachine.RowVersion,
            ExpectedDestinationScheduleRevision = costingMachine.ScheduleRevision,
            RequestedStart = new DateTime(2026, 10, 5, 7, 0, 0), PreviewToken = null
        };
        var returnPreview = await service.PreviewMoveRemainingAsync(returnRequest);
        Assert.True(returnPreview.Succeeded, returnPreview.Message);
        Assert.True(returnPreview.Data!.CanCommit, string.Join(Environment.NewLine, returnPreview.Data.Blockers));
        Assert.Equal(new DateTime(2026, 10, 5, 8, 0, 0), returnPreview.Data.ProposedStart);
        var returned = await service.CommitMoveRemainingAsync(returnRequest with { PreviewToken = returnPreview.Data.PreviewToken });
        Assert.True(returned.Succeeded, returned.Message);
        var reset = await verify.ProductionWorkOrderOperations.AsNoTracking().SingleAsync(x => x.Uid == request.OperationId);
        Assert.Null(reset.RemainingScheduleMachineId);
        var finalCapacity = await new ProductionMachineCapacityService(host.Factory).LoadAsync(verify, Company, [machineA, machineB]);
        Assert.False(finalCapacity.HasBlockers, string.Join(Environment.NewLine, finalCapacity.Blockers));
        Assert.Single(finalCapacity.GetOccupied(machineA));
        Assert.Single(finalCapacity.GetOccupied(machineB));

        var board = await host.CreatePlannerService().GetBoardAsync(new MachineSchedulePlannerQuery
        {
            WindowStart = requested.Date.AddDays(-1), WindowEnd = requested.Date.AddDays(10), WorkOrderNo = saved.WorkOrderNo
        });
        Assert.True(board.Succeeded, board.Message);
        var current = Assert.Single(board.Data!.Jobs);
        var reviewedAgain = request with
        {
            ExpectedWorkOrderRowVersion = current.WorkOrderRowVersion, ExpectedWorkOrderScheduleRevision = current.ScheduleRevision,
            ExpectedMachineRowVersion = current.MachineRowVersion, ExpectedMachineScheduleRevision = current.MachineScheduleRevision,
            ExpectedDestinationRowVersion = scheduledMachine.RowVersion, ExpectedDestinationScheduleRevision = scheduledMachine.ScheduleRevision,
            RequestedStart = new DateTime(2026, 10, 5, 13, 0, 0)
        };
        var beforeReversal = await service.PreviewMoveRemainingAsync(reviewedAgain);
        Assert.True(beforeReversal.Succeeded, beforeReversal.Message);
        Assert.True(beforeReversal.Data!.CanCommit, string.Join(Environment.NewLine, beforeReversal.Data.Blockers));

        var laterRun = await outputs.CreateAsync(new ProductionOutputCreateRequest
        {
            WorkOrderOperationId = operationId, CreateRequestId = Guid.NewGuid().ToString("N"),
            ProductionDate = requested.Date.AddHours(9), GoodQty = 1m, ActualMachineCode = machineA
        });
        Assert.True(laterRun.Succeeded, laterRun.Message);
        var laterPost = outputs.PostAsync(laterRun.Data!.Uid);
        var concurrentMove = service.CommitMoveRemainingAsync(reviewedAgain with { PreviewToken = beforeReversal.Data.PreviewToken });
        await Task.WhenAll(laterPost, concurrentMove);
        Assert.True(laterPost.Result.Succeeded, laterPost.Result.Message);
        Assert.False(concurrentMove.Result.Succeeded);
        var undoLater = await outputs.RollbackAsync(new ProductionOutputRollbackRequest
        {
            OutputId = laterRun.Data.Uid, PostingRequestId = Guid.NewGuid().ToString("N"), Reason = "Restore the earlier output basis"
        });
        Assert.True(undoLater.Succeeded, undoLater.Message);
        var removeLaterDraft = await outputs.DeleteAsync(undoLater.Data!.Uid);
        Assert.True(removeLaterDraft.Succeeded, removeLaterDraft.Message);

        var restored = await verify.ProductionWorkOrders.AsNoTracking().SingleAsync(x => x.Uid == request.WorkOrderId);
        reviewedAgain = reviewedAgain with { ExpectedWorkOrderRowVersion = restored.RowVersion };
        beforeReversal = await service.PreviewMoveRemainingAsync(reviewedAgain);
        Assert.True(beforeReversal.Data?.CanCommit, beforeReversal.Message ?? string.Join(Environment.NewLine, beforeReversal.Data?.Blockers ?? []));
        var reversalTask = outputs.RollbackAsync(new ProductionOutputRollbackRequest
        {
            OutputId = firstRun.Data.Uid, PostingRequestId = Guid.NewGuid().ToString("N"), Reason = "Correct completed quantity"
        });
        var retryMove = service.CommitMoveRemainingAsync(reviewedAgain with { PreviewToken = beforeReversal.Data.PreviewToken });
        await Task.WhenAll(reversalTask, retryMove);
        Assert.True(reversalTask.Result.Succeeded, reversalTask.Result.Message);
        var afterReversal = await host.CreatePlannerService().GetBoardAsync(new MachineSchedulePlannerQuery
        {
            WindowStart = requested.Date.AddDays(-1), WindowEnd = requested.Date.AddDays(10), WorkOrderNo = saved.WorkOrderNo
        });
        Assert.True(afterReversal.Succeeded, afterReversal.Message);
        var replanJob = Assert.Single(afterReversal.Data!.Jobs);
        Assert.Equal(100m, replanJob.RemainingQuantity);
        Assert.Equal(70m, replanJob.FuturePlannedQty);
        Assert.True(replanJob.NeedsRemainingReplan);
        Assert.Equal(retryMove.Result.Succeeded ? machineB : machineA, replanJob.MachineCode);

        var removeFirstDraft = await outputs.DeleteAsync(reversalTask.Result.Data!.Uid);
        Assert.True(removeFirstDraft.Succeeded, removeFirstDraft.Message);
        var replanRequest = new MachineScheduleAdvancedRequest
        {
            WorkOrderId = replanJob.WorkOrderId, OperationId = replanJob.OperationId,
            WorkOrderMachineId = replanJob.WorkOrderMachineId, MachineCode = replanJob.MachineCode,
            ExpectedWorkOrderRowVersion = replanJob.WorkOrderRowVersion, ExpectedWorkOrderScheduleRevision = replanJob.ScheduleRevision,
            ExpectedMachineRowVersion = replanJob.MachineRowVersion, ExpectedMachineScheduleRevision = replanJob.MachineScheduleRevision,
            RequestedStart = new DateTime(2026, 10, 6, 8, 0, 0), Reason = "Replan the reversed production quantity"
        };
        var replan = await service.PreviewReplanRemainingAsync(replanRequest);
        Assert.True(replan.Data?.CanCommit, replan.Message ?? string.Join(Environment.NewLine, replan.Data?.Blockers ?? []));
        Assert.Equal(100m, replan.Data!.ScheduledQty);
        var replanCommit = await service.CommitReplanRemainingAsync(replanRequest with { PreviewToken = replan.Data.PreviewToken });
        Assert.True(replanCommit.Succeeded, replanCommit.Message);

        var completedRun = await outputs.CreateAsync(new ProductionOutputCreateRequest
        {
            WorkOrderOperationId = operationId, CreateRequestId = Guid.NewGuid().ToString("N"),
            ProductionDate = requested.Date.AddDays(3), GoodQty = 100m, ActualMachineCode = machineA
        });
        Assert.True(completedRun.Succeeded, completedRun.Message);
        var completedPost = await outputs.PostAsync(completedRun.Data!.Uid);
        Assert.True(completedPost.Succeeded, completedPost.Message);
        var noRemainder = await service.GetMoveDestinationsAsync(replanJob.WorkOrderId, operationId, replanJob.WorkOrderMachineId);
        Assert.False(noRemainder.Succeeded);
        Assert.Contains("remaining work", noRemainder.Message);
    }

    private static async Task SetAcceptancePinAsync(Host host, long machineId, bool pinned)
    {
        await using var db = await host.Factory.CreateDbContextAsync();
        var segment = await db.ProductionMachineScheduleSegments.SingleAsync(x => x.WorkOrderMachineId == machineId);
        segment.PinPolicy = pinned ? ProductionMachineSchedulePinPolicies.UserWindow : ProductionMachineSchedulePinPolicies.Auto;
        segment.PinSlotKey = pinned ? Guid.NewGuid() : null;
        segment.RequestedWindowStartDateTime = pinned ? segment.PlannedStartDateTime : null;
        segment.RequestedWindowEndDateTime = pinned ? segment.PlannedCompletionDateTime : null;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Remaining_schedule_reference_preserves_costing_and_physical_capacity()
    {
        var cs = TryResolveScratch();
        if (cs is null) return;

        await using var host = await Host.CreateAsync(cs);
        var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var machineA = $"A{suffix}";
        var machineB = $"B{suffix}";
        await host.EnableMachineRouteAsync(machineA, machineB);
        var released = await host.CreateService().CreateAndReleaseAsync(host.DraftRequest());
        Assert.True(released.Succeeded, released.Message);
        var otherGraph = await host.SeedHierarchyAsync(includeMachine: true, includeOperationLabour: false);
        var deleteGraph = await host.SeedHierarchyAsync(includeMachine: true, includeOperationLabour: true);

        await using var db = await host.Factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();

        var order = await db.ProductionWorkOrders.Include(x => x.Operations).ThenInclude(x => x.Machines)
            .SingleAsync(x => x.WorkOrderNo == released.Data!.WorkOrderNo);
        var operation = Assert.Single(order.Operations);
        var selected = Assert.Single(operation.Machines, x => x.IsSelected);
        var destination = Assert.Single(operation.Machines, x => x.MachineCode == machineB);
        Assert.Equal(machineA, selected.MachineCode);
        Assert.Equal(120m, selected.MachineRatePerHour);
        Assert.Equal(240m, destination.MachineRatePerHour);
        var snapshot = (order.SnapshotRevision, order.SnapshotHash, selected.Uid,
            selected.MachineRatePerHour, selected.PlannedCostAmount, selected.CostPerOutputUnit);

        var schedulingMachines = db.ProductionWorkOrderMachines.EffectiveSchedulingMachines();
        var capacity = new ProductionMachineCapacityService(host.Factory);
        Assert.Equal(selected.Uid, await schedulingMachines.Where(x => x.OperationId == operation.Uid)
            .Select(x => x.Uid).SingleAsync());
        var baseline = await capacity.LoadAsync(db, Company, [machineA, machineB]);
        Assert.False(baseline.HasBlockers, string.Join(Environment.NewLine, baseline.Blockers));
        Assert.NotEmpty(baseline.GetOccupied(machineA));
        Assert.Empty(baseline.GetOccupied(machineB));

        var originalSet = await db.ProductionMachineScheduleSegmentSets
            .SingleAsync(x => x.WorkOrderMachineId == selected.Uid && x.IsCurrent);
        var originalSegments = await db.ProductionMachineScheduleSegments
            .Where(x => x.SegmentSetId == originalSet.Uid).ToListAsync();
        var originalAllocation = await db.ProductionMachineScheduleAllocations
            .Where(x => x.WorkOrderMachineId == selected.Uid).ToListAsync();
        Assert.NotEmpty(originalSegments);
        Assert.NotEmpty(originalAllocation);

        var otherOrder = await db.ProductionWorkOrders.Include(x => x.Operations).ThenInclude(x => x.Machines)
            .SingleAsync(x => x.Uid == otherGraph.WorkOrderId);
        var otherOperation = Assert.Single(otherOrder.Operations);
        var otherMachine = Assert.Single(otherOperation.Machines);
        var invalidOwner = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE dbo.PrWorkOrderOperation SET RemainingScheduleMachineID = {otherMachine.Uid}
            WHERE UID = {operation.Uid};
            """));
        Assert.Equal(547, invalidOwner.Number);

        var starts = new DateTime(2026, 10, 2, 10, 0, 0);
        var now = starts.AddHours(-2);
        operation.GoodQty = 3m;
        operation.RemainingQty = operation.PlannedOutputQty - operation.GoodQty;
        order.Status = ProductionWorkOrderStatuses.InProgress;
        MachineScheduleSegmentPersistence.SupersedeSets([originalSet], "TEST", now);
        MachineScheduleSegmentPersistence.Supersede(originalSegments, "TEST", now, "SQL prototype");
        await MachineScheduleSegmentPersistence.RemoveAllocationLinksAsync(db, originalAllocation, default);
        await db.SaveChangesAsync();
        db.ProductionMachineScheduleAllocations.RemoveRange(originalAllocation);
        await db.SaveChangesAsync();

        var movedAllocation = await SeedPrototypeBookingAsync(db, order, operation, destination,
            starts, operation.RemainingQty, now, originalSegments[0].Uid);
        operation.RemainingScheduleMachineId = destination.Uid;

        otherOrder.BranchCode = "SOUTH";
        otherOrder.Status = ProductionWorkOrderStatuses.Released;
        otherMachine.MachineCode = machineB;
        otherMachine.CycleSeconds = destination.CycleSeconds;
        var otherAllocation = await SeedPrototypeBookingAsync(db, otherOrder, otherOperation, otherMachine,
            movedAllocation.EndDateTime, otherOperation.PlannedOutputQty, now);

        var moved = await capacity.LoadAsync(db, Company, [machineB]);
        Assert.False(moved.HasBlockers, string.Join(Environment.NewLine, moved.Blockers));
        Assert.Equal(2, moved.PositiveRowCount);
        Assert.Equal(new[]
        {
            new TimeInterval(movedAllocation.StartDateTime, movedAllocation.EndDateTime),
            new TimeInterval(otherAllocation.StartDateTime, otherAllocation.EndDateTime)
        }, moved.GetOccupied(machineB));
        var oldMachine = await capacity.LoadAsync(db, Company, [machineA]);
        Assert.False(oldMachine.HasBlockers, string.Join(Environment.NewLine, oldMachine.Blockers));
        Assert.Empty(oldMachine.GetOccupied(machineA));

        var jobs = schedulingMachines.Where(x => x.MachineCode == machineB
                && x.Operation!.WorkOrder!.CompanyCode == Company
                && x.Operation.WorkOrder.BranchCode == Branch)
            .Join(db.ProductionMachineScheduleSegmentSets.Where(x => x.IsCurrent),
                machine => machine.Uid, set => set.WorkOrderMachineId,
                (machine, set) => new { machine.Uid, set.Mode, set.PlannedQtyBasis });
        var visibleJob = await jobs.SingleAsync();
        Assert.Equal(destination.Uid, visibleJob.Uid);
        Assert.Equal(ProductionMachineScheduleSegmentSetModes.RemainingOnly, visibleJob.Mode);
        Assert.Equal(operation.RemainingQty, visibleJob.PlannedQtyBasis);
        Assert.False(await db.ProductionMachineScheduleSegmentSets.Where(x => x.Uid == originalSet.Uid)
            .Select(x => x.IsCurrent).SingleAsync());
        Assert.All(await db.ProductionMachineScheduleSegments.Where(x => x.SegmentSetId == originalSet.Uid)
            .ToListAsync(), segment => Assert.Equal(ProductionMachineScheduleSegmentStatuses.Superseded, segment.SegmentStatus));

        db.ChangeTracker.Clear();
        var frozen = await db.ProductionWorkOrderMachines.Where(x => x.OperationId == operation.Uid && x.IsSelected)
            .Select(x => new { Order = x.Operation!.WorkOrder!, Machine = x }).SingleAsync();
        Assert.Equal(snapshot, (frozen.Order.SnapshotRevision, frozen.Order.SnapshotHash, frozen.Machine.Uid,
            frozen.Machine.MachineRatePerHour, frozen.Machine.PlannedCostAmount, frozen.Machine.CostPerOutputUnit));

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE dbo.PrWorkOrderOperation SET RemainingScheduleMachineID = {deleteGraph.MachineId}
            WHERE UID = {deleteGraph.OperationId};
            """);
        var referencedMachine = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM dbo.PrWorkOrderMachine WHERE UID = {deleteGraph.MachineId};
            """));
        Assert.Equal(547, referencedMachine.Number);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE dbo.PrWorkOrderOperation SET RemainingScheduleMachineID = NULL
            WHERE UID = {deleteGraph.OperationId};
            """);
        Assert.Equal(deleteGraph.MachineId, await schedulingMachines.Where(x => x.OperationId == deleteGraph.OperationId)
            .Select(x => x.Uid).SingleAsync());
        // The established delete path explicitly removes operation-owned labour before cascading.
        Assert.Equal(1, await db.ProductionWorkOrderLabours.Where(x => x.OperationId == deleteGraph.OperationId)
            .ExecuteDeleteAsync());
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM dbo.PrWorkOrderRouteStep WHERE UID = {deleteGraph.RouteStepId};
            """);
        Assert.False(await db.ProductionWorkOrderOperations.AnyAsync(x => x.Uid == deleteGraph.OperationId));
        Assert.False(await db.ProductionWorkOrderMachines.AnyAsync(x => x.Uid == deleteGraph.MachineId));

        await transaction.RollbackAsync();
    }

    private static async Task<ProductionMachineScheduleAllocation> SeedPrototypeBookingAsync(
        AppDbContext db,
        ProductionWorkOrder order,
        ProductionWorkOrderOperation operation,
        ProductionWorkOrderMachine machine,
        DateTime start,
        decimal quantity,
        DateTime now,
        long? sourceSegmentId = null)
    {
        machine.ConversionSeconds = quantity * machine.CycleSeconds;
        machine.PlannedRunMinutes = machine.ConversionSeconds / 60m;
        machine.PlannedStartDateTime = operation.PlannedStartDateTime = start;
        var end = start.AddSeconds((double)machine.ConversionSeconds);
        machine.PlannedCompletionDateTime = operation.PlannedCompletionDateTime = end;
        machine.ScheduleSourceHash = operation.ScheduleSourceHash = new string('b', 64);
        machine.ScheduleRevision++;

        var mode = sourceSegmentId.HasValue
            ? ProductionMachineScheduleSegmentSetModes.RemainingOnly
            : ProductionMachineScheduleSegmentSetModes.FullPlan;
        var set = MachineScheduleSegmentPersistence.BuildCurrentSet(order, operation, machine, mode,
            ProductionMachineSchedulePlanningStates.Scheduled, quantity, "SQL prototype", "TEST", now, db);
        db.ProductionMachineScheduleSegmentSets.Add(set);
        await db.SaveChangesAsync();
        var segment = MachineScheduleSegmentPersistence.BuildOriginalSegment(order, operation, machine, "TEST", now, db);
        segment.SegmentSetId = set.Uid;
        segment.PlannedOutputQty = quantity;
        segment.SourceSegmentId = sourceSegmentId;
        if (sourceSegmentId.HasValue) segment.SegmentKind = ProductionMachineScheduleSegmentKinds.RemainingReplan;
        db.ProductionMachineScheduleSegments.Add(segment);
        await db.SaveChangesAsync();
        var allocation = new ProductionMachineScheduleAllocation
        {
            CompanyCode = order.CompanyCode,
            BranchCode = order.BranchCode,
            WorkOrderId = order.Uid,
            WorkOrderOperationId = operation.Uid,
            WorkOrderMachineId = machine.Uid,
            MachineCode = machine.MachineCode,
            MachineScheduleSegmentId = segment.Uid,
            ScheduleRevision = machine.ScheduleRevision,
            ScheduleSourceHash = machine.ScheduleSourceHash,
            StartDateTime = start,
            EndDateTime = end,
            FragmentNo = 1,
            CreatedBy = "TEST",
            CreatedDate = now
        };
        db.ProductionMachineScheduleAllocations.Add(allocation);
        await db.SaveChangesAsync();
        MachineScheduleSegmentPersistence.AddAllocationLink(db, allocation, segment, "TEST", now);
        await db.SaveChangesAsync();
        return allocation;
    }
}
